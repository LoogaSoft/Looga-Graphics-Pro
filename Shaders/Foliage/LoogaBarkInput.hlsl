#ifndef LOOGA_BARK_INPUT_INCLUDED
#define LOOGA_BARK_INPUT_INCLUDED
// Material input of LoogaSoft/Bark: metallic, specular or packed mask workflows, no ground blend.
#define LOOGA_FOLIAGE_METALLIC_F0 1
#if defined(_LOOGA_BARK_LAYERS)
// The layer blend reads the vertex color: R second bark, A surface layer.
#define LOOGA_FOLIAGE_VERTEX_COLOR 1
#endif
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
            TEXTURE2D(_Layer2Map);
            TEXTURE2D(_Layer2BumpMap);
            TEXTURE2D(_Layer2MaskMap);
            TEXTURE2D(_SurfaceMaskMap);
            TEXTURE2D(_TopLayerMap);
            TEXTURE2D(_TopLayerNormalMap);
            LOOGA_DECLARE_MODEL_PARAMETER_TEXTURES;
CBUFFER_START(UnityPerMaterial)
                float4 _BaseColor;
                float _Saturation;
                float _RegionGrade;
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
                // Wind skeleton contract (VegetationDeformation.hlsl, _LOOGA_WIND_SKELETON)
                float4 _WindSkeletonGrid;
                float4 _WindSkeletonAngle;
                float4 _WindSkeletonFrequency;
                float4 _WindSkeletonParams;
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
                // Bark layers (_LOOGA_BARK_LAYERS)
                float4 _BarkLayer1UV;
                float4 _Layer2UV;
                float4 _LayerBlend;
                float4 _SurfaceLayerColor;
                float4 _SurfaceLayer;
                float4 _SurfaceMaskUV;
                float4 _TopLayerUV;
                float4 _TopLayerColor;
                float4 _TopLayerUp;
                float4 _TopLayerMask;
                LOOGA_MODEL_PARAMETER_CBUFFER_FIELDS;
            CBUFFER_END
#include "VegetationDeformation.hlsl"
#include "LoogaFoliageCommon.hlsl"

// The region grade recolors the base map and the tint separately, as the SeedMesh adapter does. The saturation
// applies after it.
half3 LoogaBarkColor(half3 texel, float gradeShade)
{
#if defined(LOOGA_FOLIAGE_GRADE)
    half3 color = VegetationGradeColor(texel, gradeShade) * VegetationGradeColor((half3)_BaseColor.rgb, gradeShade);
#else
    half3 color = texel * (half3)_BaseColor.rgb;
#endif
    return lerp(dot(color, half3(0.2126h, 0.7152h, 0.0722h)), color, (half)_Saturation);
}

#if defined(_LOOGA_BARK_LAYERS)
// Two tiled barks and a color surface layer, as the Unreal Scifi Jungle M_Tree_Trunk. Mask maps: G occlusion, B height,
// A smoothness. Vertex red with the layer 2 height moves to layer 2 (Unreal HeightLerp, contrast 0). The surface layer
// takes the high parts of the blended height where vertex red is low, scaled by vertex alpha, and the surface mask (B)
// holds it back. The top layer (moss) takes faces that look up (Unreal WorldAlignedBlend), held back by the surface mask
// to a power and, with a vertex alpha share, by vertex alpha. Its albedo alpha is the HeightLerp height.
LoogaFoliageSurface LoogaFoliageGetSurface(FoliageVaryings input)
{
    float2 uv1 = input.uv * _BarkLayer1UV.xy + _BarkLayer1UV.zw;
    float2 uv2 = input.uv * _Layer2UV.xy + _Layer2UV.zw;
    half4 albedo1 = LOOGA_FOLIAGE_SAMPLE(_BaseMap, sampler_BaseMap, uv1, _BarkLayer1UV.xy) * _BaseColor;
    if (_AlphaClip > 0.5) LOOGA_FOLIAGE_CLIP(albedo1.a - _Cutoff);
    half4 albedo2 = LOOGA_FOLIAGE_SAMPLE(_Layer2Map, sampler_BaseMap, uv2, _Layer2UV.xy);
    half4 mask1 = LOOGA_FOLIAGE_SAMPLE(_MaskMap, sampler_MaskMap, uv1, _BarkLayer1UV.xy);
    half4 mask2 = LOOGA_FOLIAGE_SAMPLE(_Layer2MaskMap, sampler_MaskMap, uv2, _Layer2UV.xy);
    half3 normal1 = UnpackNormalScale(LOOGA_FOLIAGE_SAMPLE(_BumpMap, sampler_BumpMap, uv1, _BarkLayer1UV.xy), _BumpScale);
    half3 normal2 = UnpackNormalScale(LOOGA_FOLIAGE_SAMPLE(_Layer2BumpMap, sampler_BumpMap, uv2, _Layer2UV.xy), _BumpScale);

    half4 vertexColor = (half4)saturate(input.vertexColor);
    half phase = saturate(pow(max(vertexColor.r * (half)_LayerBlend.x, 0.0h), (half)_LayerBlend.y));
    half height2 = saturate(pow(max(mask2.b * (half)_LayerBlend.z, 0.0h), (half)_LayerBlend.w));
    half blend = saturate(height2 - 1.0h + 2.0h * phase);
    half3 albedo = lerp(albedo1.rgb, albedo2.rgb, blend);
    half3 normalTS = normalize(lerp(normal1, normal2, blend));
    half4 mask = lerp(mask1, mask2, blend);

    half holdBack = saturate(LOOGA_FOLIAGE_SAMPLE(_SurfaceMaskMap, sampler_MaskMap, input.uv * _SurfaceMaskUV.xy,
        _SurfaceMaskUV.xy).b *
        (half)_SurfaceMaskUV.z);
    half surface = saturate(pow(max(mask.b * (half)_SurfaceLayer.x, 0.0h), (half)_SurfaceLayer.y) * (1.0h - holdBack) *
        (1.0h - vertexColor.r));
    surface *= lerp(1.0h, vertexColor.a, (half)_SurfaceLayer.z) * (half)_SurfaceLayerColor.a;
    albedo = lerp(albedo, (half3)_SurfaceLayerColor.rgb, surface);
    normalTS = normalize(lerp(normalTS, half3(0.0h, 0.0h, 1.0h), surface));
    half occlusion = lerp(mask.g, 1.0h, surface);
    half smoothness = lerp(mask.a, (half)_SurfaceLayer.w, surface);
    half metallic = mask.r * (1.0h - surface);

    [branch]
    if (_TopLayerColor.a > 0.0)
    {
        float2 topUV = input.uv * _TopLayerUV.xy + _TopLayerUV.zw;
        half4 top = LOOGA_FOLIAGE_SAMPLE(_TopLayerMap, sampler_BaseMap, topUV, _TopLayerUV.xy);
        half3 topNormal = UnpackNormalScale(LOOGA_FOLIAGE_SAMPLE(_TopLayerNormalMap, sampler_BumpMap, topUV, _TopLayerUV.xy),
            (half)_TopLayerMask.w);
        // The layer keeps the slope of the surface below it (whiteout blend), as the Unreal top layer does.
        topNormal = normalize(half3(normalTS.xy + topNormal.xy, normalTS.z * topNormal.z));
        float3 bitangentWS = input.tangentWS.w * LOOGA_FOLIAGE_ODD_NEGATIVE_SCALE * cross(input.normalWS, input.tangentWS.xyz);
        half3 pixelNormalWS = (half3)normalize(normalTS.x * input.tangentWS.xyz + normalTS.y * bitangentWS +
            normalTS.z * input.normalWS);
        half up = saturate(0.5h * (half)_TopLayerUp.x * pixelNormalWS.y + (half)_TopLayerUp.y);
        half hold = saturate(pow(max(holdBack, 0.0h), (half)_TopLayerMask.x));
        half phase = saturate(up - hold) * lerp(1.0h, 1.0h - vertexColor.a, (half)_TopLayerMask.y);
        half topHeight = saturate(pow(max(top.a, 0.0h), (half)_TopLayerUp.w) * (half)_TopLayerUp.z);
        half topAlpha = saturate(topHeight - 1.0h + 2.0h * phase) * (half)_TopLayerColor.a;
        albedo = lerp(albedo, top.rgb * (half3)_TopLayerColor.rgb, topAlpha);
        normalTS = normalize(lerp(normalTS, topNormal, topAlpha));
        occlusion = lerp(occlusion, 1.0h, topAlpha);
        smoothness = lerp(smoothness, (half)_TopLayerMask.z, topAlpha);
        metallic *= 1.0h - topAlpha;
    }

    // The layers carry the tint already, so the region grade recolors the blended color once.
#if defined(LOOGA_FOLIAGE_GRADE)
    albedo = VegetationGradeColor(albedo, input.gradeShade);
#endif
    albedo = lerp(dot(albedo, half3(0.2126h, 0.7152h, 0.0722h)), albedo, (half)_Saturation);
    LoogaFoliageSurface surfaceData;
    surfaceData.albedo = albedo;
    surfaceData.normalTS = normalTS;
    surfaceData.metallic = metallic;
    surfaceData.occlusion = occlusion;
    surfaceData.smoothness = smoothness * _BaseSmoothnessScale;
    surfaceData.specularF0 = kDielectricSpec.rgb;
#if defined(_USE_BACKLIGHTING)
    half thickness = LOOGA_FOLIAGE_SAMPLE(_ThicknessMap, sampler_BaseMap, uv1, _BarkLayer1UV.xy).r;
    surfaceData.transmission = (1.0 - thickness) * _TransmissionStrength;
#else
    surfaceData.transmission = 0.0;
#endif
    return surfaceData;
}
#else
LoogaFoliageSurface LoogaFoliageGetSurface(FoliageVaryings input)
{
    half4 texel = LOOGA_FOLIAGE_SAMPLE(_BaseMap, sampler_BaseMap, input.uv, 1.0);
    half4 albedo = texel * _BaseColor;
    if (_AlphaClip > 0.5) LOOGA_FOLIAGE_CLIP(albedo.a - _Cutoff);

    LoogaFoliageSurface surface;
#if defined(LOOGA_FOLIAGE_GRADE)
    surface.albedo = LoogaBarkColor(texel.rgb, input.gradeShade);
#else
    surface.albedo = LoogaBarkColor(texel.rgb, -1);
#endif
    surface.normalTS = UnpackNormalScale(LOOGA_FOLIAGE_SAMPLE(_BumpMap, sampler_BumpMap, input.uv, 1.0), _BumpScale);
    surface.metallic = 0.0;
    surface.occlusion = 1.0;
    surface.smoothness = 0.5;
    surface.specularF0 = kDielectricSpec.rgb;
#if defined(_SPECULAR_SETUP)
    half4 specGlossSample = LOOGA_FOLIAGE_SAMPLE(_SpecGlossMap, sampler_BaseMap, input.uv, 1.0);
    half4 occlusionSample = LOOGA_FOLIAGE_SAMPLE(_OcclusionMap, sampler_BaseMap, input.uv, 1.0);
    surface.specularF0 = specGlossSample.rgb * _SpecColor.rgb;
    surface.occlusion = lerp(1.0, occlusionSample.g, _OcclusionStrength);
    surface.smoothness = (_SmoothnessTextureChannel == 1.0) ? (albedo.a * _BaseSmoothnessScale) : (specGlossSample.a * _BaseSmoothnessScale);
#elif defined(_USE_MASK_MAP)
    half4 maskSample = LOOGA_FOLIAGE_SAMPLE(_MaskMap, sampler_MaskMap, input.uv, 1.0);
    surface.metallic = maskSample.r;
    surface.occlusion = maskSample.g;
    surface.smoothness = maskSample.a * _BaseSmoothnessScale;
#else
    half4 metallicSample = LOOGA_FOLIAGE_SAMPLE(_MetallicGlossMap, sampler_BaseMap, input.uv, 1.0);
    surface.metallic = metallicSample.r * _Metallic;
    half4 occlusionSample = LOOGA_FOLIAGE_SAMPLE(_OcclusionMap, sampler_BaseMap, input.uv, 1.0);
    surface.occlusion = lerp(1.0, occlusionSample.g, _OcclusionStrength);
    surface.smoothness = (_SmoothnessTextureChannel == 1.0) ? (albedo.a * _BaseSmoothnessScale) : (metallicSample.a * _BaseSmoothnessScale);
#endif
#if defined(_USE_BACKLIGHTING)
    half thickness = LOOGA_FOLIAGE_SAMPLE(_ThicknessMap, sampler_BaseMap, input.uv, 1.0).r;
    surface.transmission = (1.0 - thickness) * _TransmissionStrength;
#else
    surface.transmission = 0.0;
#endif
    return surface;
}
#endif

half3 LoogaFoliageGetProfileColor(VaryingsProfile input)
{
    return _SubsurfaceColor.rgb;
}
#endif
