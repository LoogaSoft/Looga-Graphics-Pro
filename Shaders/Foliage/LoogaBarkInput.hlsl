#ifndef LOOGA_BARK_INPUT_INCLUDED
#define LOOGA_BARK_INPUT_INCLUDED
// Material input of LoogaSoft/Bark: metallic, specular or packed mask workflows, no ground blend.
#define LOOGA_FOLIAGE_METALLIC_F0 1
#include "Packages/com.unity.render-pipelines.universal/ShaderLibrary/Core.hlsl"
#include "Packages/com.unity.render-pipelines.universal/ShaderLibrary/LODCrossFade.hlsl"
#include "Packages/com.unity.render-pipelines.universal/ShaderLibrary/Lighting.hlsl"
#include "Packages/com.loogasoft.loogagraphicspro/Includes/LoogaModelParameters.hlsl"
#include "Packages/com.loogasoft.loogagraphicspro/Includes/LoogaScatteringPacking.hlsl"
TEXTURE2D(_BaseMap);    SAMPLER(sampler_BaseMap);
            TEXTURE2D(_BumpMap);  SAMPLER(sampler_BumpMap);
            TEXTURE2D(_MetallicGlossMap);
            TEXTURE2D(_SpecGlossMap);
            TEXTURE2D(_OcclusionMap);
            TEXTURE2D(_MaskMap);    SAMPLER(sampler_MaskMap);
            TEXTURE2D(_ThicknessMap);
            LOOGA_DECLARE_MODEL_PARAMETER_TEXTURES;
CBUFFER_START(UnityPerMaterial)
                float4 _BaseColor;
                float _AlphaClip;
                float _Cutoff;
                float _BumpScale;
                float _BackfaceNormalMode;
                float4 _SpecColor;
                float _Metallic;
                float _OcclusionStrength;
                float _SmoothnessTextureChannel;
                float _BaseSmoothnessScale;
                float4 _WindParams;
                float4 _WindDirection;
                float _WindTime;
                float4 _BranchWind;
                float4 _LeafWind;
                float _VertexWindMask;
                float4 _InteractionParams;
                float4 _GroundParams;
                float4 _LoogaInstanceData;
                // Covering contract (VegetationCovering.hlsl)
                float4 _CoveringStrength;
                float4 _CoveringTint0;
                float4 _CoveringTint1;
                float4 _SubsurfaceColor;
                float _AmbientScatterStrength;
                float _ScatterWidth;
                float _TransmissionStrength;
                float _TransmissionShadowSoftness;
                float _BacklightRimPower;
                float _BacklightDistortion;
                LOOGA_MODEL_PARAMETER_CBUFFER_FIELDS;
            CBUFFER_END
#include "VegetationDeformation.hlsl"
#include "LoogaFoliageCommon.hlsl"

LoogaFoliageSurface LoogaFoliageGetSurface(FoliageVaryings input)
{
    half4 albedo = SAMPLE_TEXTURE2D(_BaseMap, sampler_BaseMap, input.uv) * _BaseColor;
    if (_AlphaClip > 0.5) clip(albedo.a - _Cutoff);

    LoogaFoliageSurface surface;
    surface.albedo = albedo.rgb;
    surface.normalTS = UnpackNormalScale(SAMPLE_TEXTURE2D(_BumpMap, sampler_BumpMap, input.uv), _BumpScale);
    surface.metallic = 0.0;
    surface.occlusion = 1.0;
    surface.smoothness = 0.5;
    surface.specularF0 = kDielectricSpec.rgb;
#if defined(_SPECULAR_SETUP)
    half4 specGlossSample = SAMPLE_TEXTURE2D(_SpecGlossMap, sampler_BaseMap, input.uv);
    half4 occlusionSample = SAMPLE_TEXTURE2D(_OcclusionMap, sampler_BaseMap, input.uv);
    surface.specularF0 = specGlossSample.rgb * _SpecColor.rgb;
    surface.occlusion = lerp(1.0, occlusionSample.g, _OcclusionStrength);
    surface.smoothness = (_SmoothnessTextureChannel == 1.0) ? (albedo.a * _BaseSmoothnessScale) : (specGlossSample.a * _BaseSmoothnessScale);
#elif defined(_USE_MASK_MAP)
    half4 maskSample = SAMPLE_TEXTURE2D(_MaskMap, sampler_MaskMap, input.uv);
    surface.metallic = maskSample.r;
    surface.occlusion = maskSample.g;
    surface.smoothness = maskSample.a * _BaseSmoothnessScale;
#else
    half4 metallicSample = SAMPLE_TEXTURE2D(_MetallicGlossMap, sampler_BaseMap, input.uv);
    surface.metallic = metallicSample.r * _Metallic;
    half4 occlusionSample = SAMPLE_TEXTURE2D(_OcclusionMap, sampler_BaseMap, input.uv);
    surface.occlusion = lerp(1.0, occlusionSample.g, _OcclusionStrength);
    surface.smoothness = (_SmoothnessTextureChannel == 1.0) ? (albedo.a * _BaseSmoothnessScale) : (metallicSample.a * _BaseSmoothnessScale);
#endif
#if defined(_USE_BACKLIGHTING)
    half thickness = SAMPLE_TEXTURE2D(_ThicknessMap, sampler_BaseMap, input.uv).r;
    surface.transmission = (1.0 - thickness) * _TransmissionStrength;
#else
    surface.transmission = 0.0;
#endif
    return surface;
}

half3 LoogaFoliageGetProfileColor(VaryingsProfile input)
{
    return _SubsurfaceColor.rgb;
}
#endif
