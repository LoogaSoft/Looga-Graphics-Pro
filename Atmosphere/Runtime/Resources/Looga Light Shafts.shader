// Screen-space light shafts of the atmosphere sun (the Unreal Light Shafts method, LightShaftShader.usf): a
// half-size mask or bloom image, three radial blurs toward the sun, then the bloom is added to the scene and the
// occlusion darkens the fog in-scattering. LoogaLightShaftsRenderer draws the passes with Blitter: _BlitTexture is
// the source. UVs are texture UVs; the sun position comes from the camera matrices, so a flipped target is fine.
Shader "Hidden/Looga/Light Shafts"
{
    HLSLINCLUDE
    #include "Packages/com.unity.render-pipelines.universal/ShaderLibrary/Core.hlsl"
    #include "Packages/com.unity.render-pipelines.universal/ShaderLibrary/DeclareDepthTexture.hlsl"
    #include "Packages/com.unity.render-pipelines.core/Runtime/Utilities/Blit.hlsl"
    #include "Packages/com.loogasoft.loogagraphicspro/Atmosphere/Runtime/Shaders/LoogaAtmosphereCommon.hlsl"
    #include "Packages/com.loogasoft.loogagraphicspro/Atmosphere/Runtime/Shaders/LoogaAtmosphereFog.hlsl"

    // x = 1 / occlusion depth range (m), y = bloom scale, z = 1, w = occlusion mask darkness.
    float4 _LoogaLightShaftParams;
    // rgb = bloom tint, a = bloom threshold.
    float4 _LoogaLightShaftTint;
    // xyz = world direction toward the sun, w = bloom max brightness.
    float4 _LoogaLightShaftSun;
    // xy = aspect ratio (1, width / height), zw = inverse aspect ratio.
    float4 _LoogaLightShaftAspect;
    // x = samples, y = first pass distance, z = pass index.
    float4 _LoogaLightShaftBlur;
    // xy = smallest UV, zw = largest UV of the half-size target (bilinear safe).
    float4 _LoogaLightShaftUvMinMax;
    // x = 1: the bloom shows only as far as the haze is between the camera and the pixel (not Unreal).
    float4 _LoogaLightShaftHaze;

    #define LOOGA_LIGHT_SHAFT_SAMPLES 12

    // Texture UV of the sun, divided by the aspect ratio (Unreal TextureSpaceBlurOrigin).
    float2 LoogaLightShaftOrigin()
    {
        float4 clip = mul(UNITY_MATRIX_VP, float4(_WorldSpaceCameraPos.xyz + _LoogaLightShaftSun.xyz * 1000.0, 1.0));
        float2 ndc = clip.xy / clip.w;
        #if UNITY_UV_STARTS_AT_TOP
            float2 uv = float2(ndc.x * 0.5 + 0.5, 0.5 - ndc.y * 0.5);
        #else
            float2 uv = ndc * 0.5 + 0.5;
        #endif
        return uv * _LoogaLightShaftAspect.zw;
    }

    // 1 at the screen edges, 0 in the centre.
    float LoogaLightShaftEdgeMask(float2 uv)
    {
        float edge = 1.0 - uv.x * (1.0 - uv.x) * uv.y * (1.0 - uv.y) * 8.0;
        return edge * edge * edge * edge;
    }

    float LoogaLightShaftDepth(float2 uv)
    {
        return LinearEyeDepth(SampleSceneDepth(uv), _ZBufferParams);
    }

    float4 FragDownsampleOcclusion(Varyings input) : SV_Target
    {
        float2 uv = input.texcoord;
        float occlusion = saturate(LoogaLightShaftDepth(uv) * _LoogaLightShaftParams.x);
        return float4(max(occlusion, LoogaLightShaftEdgeMask(uv)), 1.0, 1.0, 1.0);
    }

    float4 FragDownsampleBloom(Varyings input) : SV_Target
    {
        float2 uv = input.texcoord;
        float3 color = SAMPLE_TEXTURE2D_X_LOD(_BlitTexture, sampler_LinearClamp, uv, 0).rgb;
        // A pixel that is not a number or infinite blooms nothing. Else the radial blurs spread it along the line away
        // from the sun, and the bloom adds it to the scene as a row of black blocks.
        if (AnyIsNaN(color) || AnyIsInf(color)) color = 0.0;
        // Only light brighter than the threshold blooms; brighter than the maximum is scaled down to it.
        float luminance = max(dot(color, float3(0.3, 0.59, 0.11)), 6.10352e-5);
        float adjusted = clamp(luminance - _LoogaLightShaftTint.a, 0.0, _LoogaLightShaftSun.w);
        float3 bloom = _LoogaLightShaftParams.y * color / luminance * adjusted * 2.0;
        // Only pixels in the far half of the occlusion depth range bloom.
        float inverseRange = _LoogaLightShaftParams.x;
        float distanceMask = saturate((LoogaLightShaftDepth(uv) - 0.5 / inverseRange) * inverseRange);
        float originMask = 1.0 - saturate(length(LoogaLightShaftOrigin() - uv * _LoogaLightShaftAspect.zw) * 2.0);
        bloom *= _LoogaLightShaftTint.rgb * distanceMask * (1.0 - LoogaLightShaftEdgeMask(uv)) * originMask * originMask;
        return float4(bloom, 1.0);
    }

    float4 FragBlur(Varyings input) : SV_Target
    {
        float2 uv = input.texcoord;
        float2 origin = LoogaLightShaftOrigin();
        float2 correctedUv = uv * _LoogaLightShaftAspect.zw;
        // The blur distance grows exponentially with each pass, but never past the sun.
        float passScale = pow(0.4 * LOOGA_LIGHT_SHAFT_SAMPLES, _LoogaLightShaftBlur.z);
        float2 blurVector = (origin - correctedUv) * min(_LoogaLightShaftBlur.y * passScale, 1.0);
        float3 sum = 0.0;
        [unroll]
        for (int sampleIndex = 0; sampleIndex < LOOGA_LIGHT_SHAFT_SAMPLES; sampleIndex++)
        {
            float2 sampleUv = (correctedUv + blurVector * sampleIndex / (float)LOOGA_LIGHT_SHAFT_SAMPLES) *
                _LoogaLightShaftAspect.xy;
            sampleUv = clamp(sampleUv, _LoogaLightShaftUvMinMax.xy, _LoogaLightShaftUvMinMax.zw);
            sum += SAMPLE_TEXTURE2D_X_LOD(_BlitTexture, sampler_LinearClamp, sampleUv, 0).rgb;
        }
        return float4(sum / LOOGA_LIGHT_SHAFT_SAMPLES, 1.0);
    }

    float4 FragFinishOcclusion(Varyings input) : SV_Target
    {
        float2 uv = input.texcoord;
        float occlusion = SAMPLE_TEXTURE2D_X_LOD(_BlitTexture, sampler_LinearClamp, uv, 0).r;
        // The darkness sets what an occlusion of 0 gives. The occlusion fades out away from the sun.
        float finalOcclusion = lerp(_LoogaLightShaftParams.w, 1.0, occlusion * occlusion);
        float originMask = saturate(length(LoogaLightShaftOrigin() - uv * _LoogaLightShaftAspect.zw) * 0.2);
        return float4(lerp(finalOcclusion, 1.0, originMask), 1.0, 1.0, 1.0);
    }

    float4 FragApplyBloom(Varyings input) : SV_Target
    {
        float2 uv = clamp(input.texcoord, _LoogaLightShaftUvMinMax.xy, _LoogaLightShaftUvMinMax.zw);
        float3 bloom = SAMPLE_TEXTURE2D_X_LOD(_BlitTexture, sampler_LinearClamp, uv, 0).rgb;
        if (_LoogaLightShaftHaze.x > 0.5)
        {
            // The opacity of the haze in front of this pixel, as the fog pass computes it.
            float2 screenUv = input.positionCS.xy / _ScaledScreenParams.xy;
            float deviceDepth = SampleSceneDepth(screenUv);
            #if UNITY_REVERSED_Z
                bool sky = deviceDepth <= 0.0;
            #else
                bool sky = deviceDepth >= 1.0;
            #endif
            // A sky pixel looks through the whole atmosphere and its haze: the shafts stay. A surface gets the
            // opacity of the haze in front of it, so clear air near the camera shows none.
            if (!sky)
            {
                float3 positionWS = ComputeWorldSpacePosition(screenUv, deviceDepth, UNITY_MATRIX_I_VP);
                bloom *= 1.0 - GetLoogaAtmosphereFog(positionWS, true).a;
            }
        }
        return float4(bloom, 0.0);
    }
    ENDHLSL

    SubShader
    {
        Tags { "RenderPipeline" = "UniversalPipeline" }
        ZTest Always ZWrite Off Cull Off

        Pass
        {
            Name "Downsample Occlusion"
            Blend Off
            HLSLPROGRAM
            #pragma vertex Vert
            #pragma fragment FragDownsampleOcclusion
            ENDHLSL
        }

        Pass
        {
            Name "Downsample Bloom"
            Blend Off
            HLSLPROGRAM
            #pragma vertex Vert
            #pragma fragment FragDownsampleBloom
            ENDHLSL
        }

        Pass
        {
            Name "Blur"
            Blend Off
            HLSLPROGRAM
            #pragma vertex Vert
            #pragma fragment FragBlur
            ENDHLSL
        }

        Pass
        {
            Name "Finish Occlusion"
            Blend Off
            HLSLPROGRAM
            #pragma vertex Vert
            #pragma fragment FragFinishOcclusion
            ENDHLSL
        }

        Pass
        {
            Name "Apply Bloom"
            // Unreal: the light shaft bloom adds to the scene colour.
            Blend One One
            ColorMask RGB
            HLSLPROGRAM
            #pragma vertex Vert
            #pragma fragment FragApplyBloom
            ENDHLSL
        }
    }

    Fallback Off
}
