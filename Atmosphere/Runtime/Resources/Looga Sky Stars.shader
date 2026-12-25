// Stars (pass 0), star band (pass 1) and star band for the sky light capture (pass 2) of LoogaSkyStarsRenderer.
// All of them add light behind the atmosphere and the cloud layer.
Shader "Hidden/Looga/Sky Stars"
{
    SubShader
    {
        Tags { "RenderPipeline" = "UniversalPipeline" }

        ZWrite Off
        Cull Off
        Blend One One, Zero One

        HLSLINCLUDE
        #pragma target 4.5
        #include "Packages/com.unity.render-pipelines.universal/ShaderLibrary/Core.hlsl"
        #include "Packages/com.loogasoft.loogagraphicspro/Atmosphere/Runtime/Shaders/LoogaSkyComposite.hlsl"
        #include "Packages/com.loogasoft.loogagraphicspro/Atmosphere/Runtime/Shaders/LoogaSkyCube.hlsl"

        // The sky bodies and the stars share the capture parameters: x = face, y = face size, z = camera height in km.
        float4 _LoogaSkyBodyCapture;
        // Orbit space to world space.
        float4x4 _LoogaSkyStarRotation;
        // x = light of the brightest star at night (Unity light units), y = daylight visibility (part of the sky brightness),
        // z = star size in radians, w = twinkle.
        float4 _LoogaSkyStarParams;
        // x = colour amount, y = band brightness (Unity light units), z = time in s.
        float4 _LoogaSkyStarParams2;

        // Transmittance from space to the camera: atmosphere, planet surface and cloud layer.
        float3 GetStarTransmittance(float3 direction, float viewHeight)
        {
            float3 origin = float3(0.0, viewHeight, 0.0);
            if (LoogaRaySphereNearest(origin, direction, LOOGA_ATMOSPHERE_BOTTOM) >= 0.0) return 0.0;

            float3 transmittance = SampleLoogaAtmosphereTransmittance(viewHeight, direction.y);
            return IsLoogaCloudLayerEnabled() ? transmittance * (1.0 - GetLoogaCloudLayerOpacity(direction, viewHeight, 0.0)) :
                transmittance;
        }
        ENDHLSL

        Pass
        {
            Name "Stars"
            HLSLPROGRAM
            #pragma vertex Vertex
            #pragma fragment Fragment

            // LoogaSkyStar in C#.
            struct Star
            {
                uint direction;
                uint brightnessAndPhase;
                uint color;
                float twinkleSpeed;
            };

            StructuredBuffer<Star> _LoogaSkyStars;

            // A star is at least this wide, so it does not flicker when the camera moves. Its light stays the same.
            #define LOOGA_STAR_MIN_PIXELS 1.6
            // The quad is this many times as wide as the star.
            #define LOOGA_STAR_QUAD_SCALE 1.25
            // At daylight visibility 1 the brightest star is this many times as bright as the zenith (LoogaSkyStarsRenderer).
            #define LOOGA_STAR_DAY_SCALE 5.0

            struct Varyings
            {
                float4 positionCS : SV_POSITION;
                nointerpolation float3 light : TEXCOORD0;
                float2 corner : TEXCOORD1;
                UNITY_VERTEX_OUTPUT_STEREO
            };

            float3 UnpackStarDirection(uint packed)
            {
                float2 octahedral = float2(packed & 0xffffu, packed >> 16) / 65535.0 * 2.0 - 1.0;
                float3 direction = float3(octahedral, 1.0 - abs(octahedral.x) - abs(octahedral.y));
                float fold = saturate(-direction.z);
                direction.x += direction.x >= 0.0 ? -fold : fold;
                direction.y += direction.y >= 0.0 ? -fold : fold;
                return normalize(direction);
            }

            static const float2 LoogaStarCorners[6] =
            {
                float2(-1, -1), float2(-1, 1), float2(1, 1), float2(-1, -1), float2(1, 1), float2(1, -1)
            };

            Varyings Vertex(uint vertexID : SV_VertexID)
            {
                Varyings output = (Varyings)0;
                UNITY_INITIALIZE_VERTEX_OUTPUT_STEREO(output);
                // A point outside of the view: the star does not draw.
                output.positionCS = float4(2.0, 2.0, UNITY_RAW_FAR_CLIP_VALUE, 1.0);

                Star star = _LoogaSkyStars[vertexID / 6u];
                float3 direction = mul((float3x3)_LoogaSkyStarRotation, UnpackStarDirection(star.direction));
                float4 positionCS = mul(UNITY_MATRIX_VP, float4(direction, 0.0));
                if (positionCS.w <= 0.0) return output;

                float viewHeight = GetLoogaAtmosphereViewHeight(_WorldSpaceCameraPos.y);
                float3 transmittance = GetStarTransmittance(direction, viewHeight);
                // By day a star has a part of the zenith brightness. The sky near the sun and the horizon is brighter than
                // the zenith, so the stars fade there as the eye expects.
                float3 zenith = PI * _LoogaAtmosphereSunIlluminance.rgb *
                    SampleLoogaAtmosphereSkyView(viewHeight, float3(0.0, 1.0, 0.0)) * _LoogaAtmosphereSkyLuminanceFactor.rgb;
                // The bright sky hides all but a few stars, so by day the dim ones count more (LoogaSkyStarField).
                float brightness = f16tof32(star.brightnessAndPhase);
                float strength = _LoogaSkyStarParams.x * brightness +
                    LOOGA_STAR_DAY_SCALE * _LoogaSkyStarParams.y * sqrt(brightness) * dot(zenith, float3(0.2126, 0.7152, 0.0722));

                float3 color = float3(star.color & 0xffu, (star.color >> 8) & 0xffu, (star.color >> 16) & 0xffu) / 255.0;
                color = lerp(1.0, color, _LoogaSkyStarParams2.x);
                // The air makes low stars twinkle more.
                float twinkle = _LoogaSkyStarParams.w * lerp(1.0, 0.35, saturate(direction.y));
                float phase = f16tof32(star.brightnessAndPhase >> 16);
                float wave = sin(_LoogaSkyStarParams2.z * star.twinkleSpeed + phase) *
                    sin(_LoogaSkyStarParams2.z * star.twinkleSpeed * 0.37 + phase * 3.0);
                float3 light = color * transmittance * (strength * (1.0 + twinkle * wave));
                if (max(light.r, max(light.g, light.b)) < 1e-6) return output;

                // Width in pixels. A star that is thinner than the minimum spreads its light over more pixels.
                float pixelAngle = 2.0 / (abs(UNITY_MATRIX_P._m11) * _ScaledScreenParams.y);
                // Bright stars look larger than dim ones.
                float width = _LoogaSkyStarParams.z * (0.7 + sqrt(brightness)) / pixelAngle;
                float drawnWidth = max(width, LOOGA_STAR_MIN_PIXELS);
                light *= Sq(width / drawnWidth);

                float2 corner = LoogaStarCorners[vertexID % 6u];
                // Clip space is 2 units wide.
                positionCS.xy += corner * (2.0 * LOOGA_STAR_QUAD_SCALE * drawnWidth) / _ScaledScreenParams.xy * positionCS.w;
                positionCS.z = UNITY_RAW_FAR_CLIP_VALUE * positionCS.w;
                output.positionCS = positionCS;
                output.light = light;
                output.corner = corner * LOOGA_STAR_QUAD_SCALE;
                return output;
            }

            float4 Fragment(Varyings input) : SV_Target
            {
                // A soft round point. The light is half as strong half a star width from the centre.
                float falloff = exp2(-4.0 * dot(input.corner, input.corner));
                return float4(input.light * falloff, 0.0);
            }
            ENDHLSL
        }

        Pass
        {
            Name "Band"
            HLSLPROGRAM
            #pragma vertex Vertex
            #pragma fragment Fragment

            TEXTURECUBE(_LoogaSkyStarBand);
            SAMPLER(sampler_LoogaSkyStarBand_linear_clamp);

            struct Varyings
            {
                float4 positionCS : SV_POSITION;
                float3 directionWS : TEXCOORD0;
                UNITY_VERTEX_OUTPUT_STEREO
            };

            Varyings Vertex(uint vertexID : SV_VertexID)
            {
                Varyings output = (Varyings)0;
                UNITY_INITIALIZE_VERTEX_OUTPUT_STEREO(output);
                output.positionCS = GetFullScreenTriangleVertexPosition(vertexID, UNITY_RAW_FAR_CLIP_VALUE);
                float4 far = mul(UNITY_MATRIX_I_VP, output.positionCS);
                output.directionWS = far.xyz / far.w - _WorldSpaceCameraPos;
                return output;
            }

            float4 Fragment(Varyings input) : SV_Target
            {
                UNITY_SETUP_STEREO_EYE_INDEX_POST_VERTEX(input);
                float3 direction = normalize(input.directionWS);
                float viewHeight = GetLoogaAtmosphereViewHeight(_WorldSpaceCameraPos.y);
                float3 band = SAMPLE_TEXTURECUBE_LOD(_LoogaSkyStarBand, sampler_LoogaSkyStarBand_linear_clamp,
                    mul(direction, (float3x3)_LoogaSkyStarRotation), 0.0).rgb;
                return float4(band * GetStarTransmittance(direction, viewHeight) * _LoogaSkyStarParams2.y, 0.0);
            }
            ENDHLSL
        }

        Pass
        {
            Name "Band Capture"
            ZTest Always
            HLSLPROGRAM
            #pragma vertex Vertex
            #pragma fragment Fragment

            TEXTURECUBE(_LoogaSkyStarBand);
            SAMPLER(sampler_LoogaSkyStarBand_linear_clamp);

            float4 Vertex(uint vertexID : SV_VertexID) : SV_POSITION
            {
                return GetFullScreenTriangleVertexPosition(vertexID);
            }

            float4 Fragment(float4 positionCS : SV_POSITION) : SV_Target
            {
                float3 direction = LoogaCubeTexelDirection(uint3(positionCS.xy, _LoogaSkyBodyCapture.x), _LoogaSkyBodyCapture.y);
                float3 band = SAMPLE_TEXTURECUBE_LOD(_LoogaSkyStarBand, sampler_LoogaSkyStarBand_linear_clamp,
                    mul(direction, (float3x3)_LoogaSkyStarRotation), 0.0).rgb;
                return float4(band * GetStarTransmittance(direction, _LoogaSkyBodyCapture.z) * _LoogaSkyStarParams2.y, 0.0);
            }
            ENDHLSL
        }
    }

    Fallback Off
}
