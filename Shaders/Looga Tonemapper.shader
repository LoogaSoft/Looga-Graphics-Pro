Shader "Hidden/LoogaSoft/Tonemapper"
{
    Properties
    {
        _MainTex ("Source", 2D) = "white" {}
    }
    SubShader
    {
        Tags { "RenderType"="Opaque" "RenderPipeline" = "UniversalPipeline"}
        LOD 100
        ZWrite Off ZTest Always Blend Off Cull Off

        Pass
        {
            Name "LoogaTonemap"

            HLSLPROGRAM
            #pragma vertex Vert
            #pragma fragment Frag
            #pragma multi_compile_local_fragment _ _LOOGA_LOCAL_EXPOSURE
            // The combined pass (LoogaCombinedPost) adds the Standard bloom here.
            #pragma multi_compile_local_fragment _ _LOOGA_BLOOM
            // The exposure is a structured buffer.
            #pragma target 4.5
            
            #include "Packages/com.unity.render-pipelines.universal/ShaderLibrary/Core.hlsl"
            #include "Packages/com.unity.render-pipelines.core/Runtime/Utilities/Blit.hlsl"
            #include "Packages/com.unity.render-pipelines.core/ShaderLibrary/Color.hlsl"
            #include "Packages/com.unity.render-pipelines.core/ShaderLibrary/Random.hlsl"

            int _TonemapMode;
            // [0].x = exposure multiplier, manual or auto (LoogaExposurePass).
            StructuredBuffer<float4> _LoogaExposure;
            // 1 when no earlier pass applied the exposure (the bloom composite normally applies it before URP
            // post-processing).
            float _LoogaExposurePending;
            float _PostExposure;
            
            float _BlackPoint;
            float _WhitePoint;
            float _Contrast;
            float _Saturation;
            
            float _SigmoidCurve;
            float _ReinhardLimit;
            // 0: AgX Base, 1: AgX Punchy.
            float _AgXLook;

            // The vignette of the URP volume: rgb = color, w = x scale for a round shape.
            float4 _LoogaVignetteColor;
            // xy = center, z = intensity, w = smoothness. All 0 = no vignette.
            float4 _LoogaVignette;
            // The number of the noise pattern of the frame, 0 = no dithering.
            float _LoogaDither;

            static const float LOOGA_MIDDLE_GRAY = 0.18;

            #if defined(_LOOGA_BLOOM)
            // The bloom at half size with its intensity, before the exposure.
            TEXTURE2D(_LoogaBloomTexture);
            TEXTURE2D(_LoogaLensDirtTexture);
            SAMPLER(sampler_LoogaLensDirtTexture);
            // rgb = color of the bloom, a = lens dirt intensity.
            float4 _LoogaBloomTint;
            // Lens dirt UV scale and offset for a cover fit.
            float4 _LoogaLensDirtScaleOffset;

            float3 SampleBloom(float2 uv)
            {
                float3 bloom = SAMPLE_TEXTURE2D_LOD(_LoogaBloomTexture, sampler_LinearClamp, uv, 0).rgb * _LoogaBloomTint.rgb;
                UNITY_BRANCH
                if (_LoogaBloomTint.a > 0.0)
                {
                    float2 dirtUV = uv * _LoogaLensDirtScaleOffset.xy + _LoogaLensDirtScaleOffset.zw;
                    bloom *= 1.0 + SAMPLE_TEXTURE2D_LOD(_LoogaLensDirtTexture, sampler_LoogaLensDirtTexture, dirtUV, 0).rgb * _LoogaBloomTint.a;
                }
                return bloom;
            }
            #endif

            // ApplyVignette of URP.
            float3 LoogaVignette(float3 color, float2 uv)
            {
                float2 offset = abs(uv - _LoogaVignette.xy) * _LoogaVignette.z;
                offset.x *= _LoogaVignetteColor.w;
                float light = pow(saturate(1.0 - dot(offset, offset)), _LoogaVignette.w);
                return color * lerp(_LoogaVignetteColor.rgb, 1.0, light);
            }

            // Noise of one step of an 8-bit target with a triangular distribution, as ApplyDithering of URP, after the curve.
            float3 LoogaDither(float3 color, float2 pixel)
            {
                float noise = InterleavedGradientNoise(pixel, (int)_LoogaDither) * 2.0 - 1.0;
                noise = (noise < 0.0 ? -1.0 : 1.0) * (1.0 - sqrt(1.0 - abs(noise)));
                return SRGBToLinear(max(LinearToSRGB(color) + noise / 255.0, 0.0));
            }

            #if defined(_LOOGA_LOCAL_EXPOSURE)
            // Bilateral grid of normalized log luminance (sum, weight) per tile and bin, from LoogaLocalExposure.compute.
            TEXTURE3D(_LoogaLocalExposureGrid);
            // Plain blur of the tiles' mean normalized log luminance.
            TEXTURE2D(_LoogaLocalExposureBlurred);
            // x: log2 luminance at the centre of the bins, y: log2 pivot without the eye adaptation compensation,
            // z: half the log2 range of the bins, w: bin count.
            float4 _LoogaLocalExposureLuminance;
            // x: contrast above the pivot, y: contrast below it, z: detail contrast, w: blend toward the plain blur.
            float4 _LoogaLocalExposureParams;
            // xy: screen UV to grid UV.
            float4 _LoogaLocalExposureGridScale;
            // x: highlight threshold, y: shadow threshold (stops), z: highlight, w: shadow threshold strength.
            float4 _LoogaLocalExposureThresholds;

            // Unreal CalculateLogLocalExposure threshold: the part of the base offset within the threshold keeps its
            // contrast; only the part beyond it is scaled. A strength below 1 fades the threshold out over
            // 1 / (1 - strength) stops beyond it.
            float LoogaThresholdedBaseOffset(float baseOffset, float contrast)
            {
                bool above = baseOffset > 0.0;
                float threshold = above ? _LoogaLocalExposureThresholds.x : _LoogaLocalExposureThresholds.y;
                float strength = above ? _LoogaLocalExposureThresholds.z : _LoogaLocalExposureThresholds.w;
                float beyond = above ? max(0.0, baseOffset - threshold) : min(0.0, baseOffset + threshold);
                float fade = strength >= 0.999 ? 0.0 :
                    smoothstep(threshold, threshold + 1.0 / (1.0 - strength), abs(baseOffset));
                float kept = (baseOffset - beyond) * (1.0 - fade);
                return kept + (baseOffset - kept) * contrast;
            }

            // Local exposure (as in Unreal Engine). The grid gives each pixel the mean log luminance of nearby pixels
            // with a similar luminance, so the local base follows edges. The base's distance from the pivot is
            // scaled by the contrast above or below the pivot, and the pixel's detail around the base by the detail
            // contrast. The pivot is Unreal's middle gray: 0.18 x the eye adaptation compensation x 2^Middle Gray Bias.
            // A region that the exposure leaves below middle gray is lifted toward it, at once and per region.
            float3 ApplyLocalExposure(float3 color, float2 uv)
            {
                float center = _LoogaLocalExposureLuminance.x;
                float halfRange = _LoogaLocalExposureLuminance.z;
                float bins = _LoogaLocalExposureLuminance.w;
                float pivot = _LoogaLocalExposureLuminance.y + log2(max(_LoogaExposure[0].w, 1e-6));
                float logLuminance = log2(max(Luminance(color), 1e-6));
                float value = saturate((logLuminance - center + halfRange) / (2.0 * halfRange));

                float2 gridUv = uv * _LoogaLocalExposureGridScale.xy;
                float binUv = (value * (bins - 1.0) + 0.5) / bins;
                float2 cell = SAMPLE_TEXTURE3D_LOD(_LoogaLocalExposureGrid, sampler_LinearClamp, float3(gridUv, binUv), 0).rg;
                float blurredValue = SAMPLE_TEXTURE2D_LOD(_LoogaLocalExposureBlurred, sampler_LinearClamp, gridUv, 0).r;
                float bilateralValue = cell.y > 1e-4 ? cell.x / cell.y : blurredValue;
                float baseValue = lerp(bilateralValue, blurredValue, _LoogaLocalExposureParams.w);
                float baseLog = center + (baseValue * 2.0 - 1.0) * halfRange;

                float baseOffset = baseLog - pivot;
                float contrast = baseOffset > 0.0 ? _LoogaLocalExposureParams.x : _LoogaLocalExposureParams.y;
                float adjustedLog = pivot + LoogaThresholdedBaseOffset(baseOffset, contrast) +
                    (logLuminance - baseLog) * _LoogaLocalExposureParams.z;
                return color * exp2(adjustedLog - logLuminance);
            }
            #endif

            // AgX's fitted curve maps 18% gray to 18% after this input
            // compensation. It keeps mode changes exposure-neutral without
            // altering AgX's highlight and color behavior. The Punchy look
            // darkens the midtones, so it has its own compensation.
            static const float AGX_MIDDLE_GRAY_EXPOSURE = 0.8084177705;
            static const float AGX_PUNCHY_MIDDLE_GRAY_EXPOSURE = 1.4312709226;
            static const float PBR_NEUTRAL_MIDDLE_GRAY_EXPOSURE = 1.2222222222;

            // --- 0: AgX (Base Contrast, or Blender's Punchy look) ---
            float3 AgX(float3 color)
            {
                // These matrices are transposed from the GLSL reference so
                // mul(matrix, vector) has the same orientation in HLSL.
                const float3x3 agx_mat = float3x3(
                    0.842479062253094, 0.0784335999999992, 0.0792237451477643,
                    0.0423282422610123, 0.878468636469772, 0.0791661274605434,
                    0.0423756549057051, 0.0784336, 0.879142973793104
                );
                const float3x3 agx_mat_inv = float3x3(
                    1.19687900512017, -0.0980208811401368, -0.0990297440797205,
                    -0.0528968517574562, 1.15190312990417, -0.0989611768448433,
                    -0.0529716355144438, -0.0980434501171241, 1.15107367264116
                );

                const float minEv = -12.47393;
                const float maxEv = 4.026069;

                float3 val = max(mul(agx_mat, color), 1e-10);
                float3 x = saturate((log2(val) - minEv) / (maxEv - minEv));
                
                float3 x2 = x * x;
                float3 x4 = x2 * x2;
                float3 y = 15.5 * x4 * x2 - 40.14 * x4 * x + 31.96 * x4 - 6.868 * x2 * x + 0.4298 * x2 + 0.1191 * x - 0.00232;

                // Blender's Punchy look: power 1.35 and saturation 1.4 on the display-encoded curve.
                if (_AgXLook > 0.5)
                {
                    y = pow(max(y, 0.0), 1.35);
                    float yLuma = dot(y, float3(0.2126, 0.7152, 0.0722));
                    y = yLuma + 1.4 * (y - yLuma);
                }

                // The fitted curve is display encoded. Convert it back to
                // linear light before Unity writes to an sRGB target.
                float3 displayLinear = max(mul(agx_mat_inv, y), 0.0);
                return pow(displayLinear, 2.2);
            }

            // --- 1: Khronos PBR Neutral ---
            float3 KhronosPBRNeutral(float3 color)
            {
                const float startCompression = 0.8 - 0.04;
                const float desaturation = 0.15;

                float x = min(color.r, min(color.g, color.b));
                float offset = x < 0.08 ? x - 6.25 * x * x : 0.04;
                color -= offset;

                float peak = max(color.r, max(color.g, color.b));
                if (peak < startCompression) return color;

                float d = 1.0 - startCompression;
                float newPeak = 1.0 - d * d / (peak + d - startCompression);
                color *= newPeak / peak;

                float g = 1.0 - 1.0 / (desaturation * (peak - newPeak) + 1.0);
                return lerp(color, newPeak.xxx, g);
            }

            // --- 2: Sigmoid (generalized log-logistic, zero skew) ---
            float3 Sigmoid(float3 color)
            {
                float curveContrast = max(_SigmoidCurve, 0.01);
                float3 filmResponse = pow(max(color, 0.0), curveContrast);
                float pivotResponse = pow(LOOGA_MIDDLE_GRAY, curveContrast);
                float paperExposure = pivotResponse * (rcp(LOOGA_MIDDLE_GRAY) - 1.0);
                return filmResponse / (paperExposure + filmResponse);
            }

            // --- 3: Reinhard Extended ---
            float3 ReinhardExtended(float3 color)
            {
                float lum = Luminance(color);
                if (lum <= 1e-6)
                    return 0.0;

                float limit = max(_ReinhardLimit, 1e-3);
                float num = lum * (1.0 + (lum / (limit * limit)));
                float newLum = num / (1.0 + lum);
                return color * (newLum / lum);
            }

            // --- 4: Filmic ---
            // The filmic curve that Unreal Engine uses by default (FilmToneMap in TonemapCommon.usf) with its
            // default settings, in ACEScg primaries. The ACES glow and red modifier are left out. It maps 18% gray
            // to 18%, so it needs no exposure compensation.
            float3 Filmic(float3 color)
            {
                const float slope = 0.88;
                const float toe = 0.55;
                const float shoulder = 0.26;
                const float blackClip = 0.0;
                const float whiteClip = 0.04;

                const float toeScale = 1.0 + blackClip - toe;
                const float shoulderScale = 1.0 + whiteClip - shoulder;
                // With a toe below 0.8, 18% gray lies on the toe segment.
                const float bt = (LOOGA_MIDDLE_GRAY + blackClip) / toeScale - 1.0;
                const float toeMatch = log10(LOOGA_MIDDLE_GRAY) - 0.5 * log((1.0 + bt) / (1.0 - bt)) * (toeScale / slope);
                const float straightMatch = (1.0 - toe) / slope - toeMatch;
                const float shoulderMatch = shoulder / slope - straightMatch;

                float3 working = max(mul(sRGB_2_AP1, color), 0.0);
                working = lerp(dot(working, AP1_RGB2Y).xxx, working, 0.96);

                float3 logColor = log10(max(working, 1e-10));
                float3 straightColor = slope * (logColor + straightMatch);
                float3 toeColor = -blackClip + (2.0 * toeScale) / (1.0 + exp((-2.0 * slope / toeScale) * (logColor - toeMatch)));
                float3 shoulderColor = (1.0 + whiteClip) - (2.0 * shoulderScale) / (1.0 + exp((2.0 * slope / shoulderScale) * (logColor - shoulderMatch)));
                toeColor = logColor < toeMatch ? toeColor : straightColor;
                shoulderColor = logColor > shoulderMatch ? shoulderColor : straightColor;

                float3 t = saturate((logColor - toeMatch) / (shoulderMatch - toeMatch));
                t = shoulderMatch < toeMatch ? 1.0 - t : t;
                t = (3.0 - 2.0 * t) * t * t;
                float3 toneColor = lerp(toeColor, shoulderColor, t);
                toneColor = lerp(dot(toneColor, AP1_RGB2Y).xxx, toneColor, 0.93);

                return max(mul(AP1_2_sRGB, max(toneColor, 0.0)), 0.0);
            }

            float GetTonemapExposureCompensation()
            {
                if (_TonemapMode == 0)
                    return _AgXLook > 0.5 ? AGX_PUNCHY_MIDDLE_GRAY_EXPOSURE : AGX_MIDDLE_GRAY_EXPOSURE;

                if (_TonemapMode == 1)
                    return PBR_NEUTRAL_MIDDLE_GRAY_EXPOSURE;

                if (_TonemapMode == 3)
                {
                    // Solve extended Reinhard for the input that produces
                    // 18% output at the selected white point.
                    float limit = max(_ReinhardLimit, 1e-3);
                    float limitSquared = limit * limit;
                    float oneMinusGray = 1.0 - LOOGA_MIDDLE_GRAY;
                    float inputAtMiddleGray = 0.5 * limitSquared *
                        (-oneMinusGray + sqrt(oneMinusGray * oneMinusGray +
                        4.0 * LOOGA_MIDDLE_GRAY / limitSquared));
                    return inputAtMiddleGray / LOOGA_MIDDLE_GRAY;
                }

                // The sigmoid and filmic curves are anchored at middle gray.
                return 1.0;
            }

            half4 Frag(Varyings input) : SV_Target
            {
                UNITY_SETUP_STEREO_EYE_INDEX_POST_VERTEX(input);
                
                float4 source = SAMPLE_TEXTURE2D_X(_BlitTexture, sampler_LinearClamp, input.texcoord);
                // Without invalid values: max gives 0 for a value that is not a number.
                float3 color = min(max(source.rgb, 0.0), 65504.0);
                #if defined(_LOOGA_BLOOM)
                    color += SampleBloom(input.texcoord);
                #endif

                // 1. Exposure (when still pending), local exposure, and mode-neutral middle-gray calibration.
                color *= _LoogaExposurePending > 0.5 ? _LoogaExposure[0].x : 1.0;
                #if defined(_LOOGA_LOCAL_EXPOSURE)
                    color = ApplyLocalExposure(color, input.texcoord);
                #endif
                color = LoogaVignette(color, input.texcoord);
                color *= GetTonemapExposureCompensation();

                // 2. Tonemap curve.
                if (_TonemapMode == 0)      color = AgX(color);
                else if (_TonemapMode == 1) color = KhronosPBRNeutral(color);
                else if (_TonemapMode == 2) color = Sigmoid(color);
                else if (_TonemapMode == 3) color = ReinhardExtended(color);
                else if (_TonemapMode == 4) color = Filmic(color);

                // --- GLOBAL COLOR GRADING BLOCK ---
                
                // 3A. Levels (Black Point / White Point Mapping)
                // This remaps the lowest and highest values, effectively crushing or stretching the dynamic range.
                color = saturate((color - _BlackPoint) / (_WhitePoint - _BlackPoint + 1e-5));
                
                // 3B. Contrast (Power Curve)
                // Applied in linear display space to push midtones apart.
                color = pow(max(color, 0.0), _Contrast);
                
                // 3C. Saturation
                float lum = dot(color, float3(0.2126, 0.7152, 0.0722));
                color = lerp(lum.xxx, color, _Saturation);

                // 4. Post-exposure
                color *= _PostExposure;

                // 5. Dithering, last: the target of the final blit has 8 bits.
                UNITY_BRANCH
                if (_LoogaDither > 0.0)
                    color = LoogaDither(color, input.positionCS.xy);

                return half4(color, source.a);
            }
            ENDHLSL
        }
    }
}
