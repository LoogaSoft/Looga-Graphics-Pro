#ifndef LOOGA_VEGETATION_COVERING_INCLUDED
#define LOOGA_VEGETATION_COVERING_INCLUDED
// Covering layers (for example moss or snow) that a Vegetation Covering Field publishes for the whole world.
// A material opts in with the _LOOGA_COVERING keyword and scales each layer with its own covering properties.
// Each layer uses six vectors of _LoogaCoverLayers:
//   0: tint RGB, amount                            3: height min, height max, 1 / height fade, height map detail
//   1: direction XYZ, texture scale                4: region mask channel weights
//   2: full cover cosine, no cover cosine,         5: region base weight, smoothness scale, normal strength,
//      1 / noise scale, noise strength                transmission block
// The region mask covers the world XZ rectangle in _LoogaCoverRegionRect (min X, min Z, 1 / width, 1 / depth).
#define LOOGA_COVER_LAYERS 2
// The covering noise patches use the wind field noise.
#include "VegetationWindField.hlsl"
// The layer samples go through LOOGA_FOLIAGE_SAMPLE (the virtual geometry resolve samples with UV steps).
#include "LoogaFoliageSampling.hlsl"

float4 _LoogaCoverLayers[LOOGA_COVER_LAYERS * 6];
float4 _LoogaCoverRegionRect;
TEXTURE2D(_LoogaCoverRegion);
TEXTURE2D(_LoogaCoverColor0);   TEXTURE2D(_LoogaCoverColor1);
TEXTURE2D(_LoogaCoverNormal0);  TEXTURE2D(_LoogaCoverNormal1);
TEXTURE2D(_LoogaCoverMask0);    TEXTURE2D(_LoogaCoverMask1);
TEXTURE2D(_LoogaCoverHeight0);  TEXTURE2D(_LoogaCoverHeight1);

// The including shader declares these material properties in UnityPerMaterial, before this file:
//   _CoveringStrength (layer 1 strength, layer 2 strength, edge sharpness, texture scale), _CoveringTint0, _CoveringTint1.
//   A tint multiplies the layer color. Its alpha blends toward a recolor: the tint times the brightest texture channel,
//   which replaces the hue of the texture and keeps its detail.
// Include it after VegetationDeformation.hlsl, which supplies the world noise.

struct VegetationCoverSample
{
    half3 color;
    half3 normalTS;
    half occlusion;
    half smoothness;
    half height;
};

// uvScale: the factor from the mesh UV0 to uv (LOOGA_FOLIAGE_SAMPLE, LoogaFoliageSampling.hlsl).
VegetationCoverSample VegetationCoverSampleLayer(int layer, float2 uv, float uvScale)
{
    VegetationCoverSample cover;
    half4 color, normal, mask, height;
    if (layer == 0)
    {
        color = LOOGA_FOLIAGE_SAMPLE(_LoogaCoverColor0, sampler_TrilinearRepeat, uv, uvScale);
        normal = LOOGA_FOLIAGE_SAMPLE(_LoogaCoverNormal0, sampler_TrilinearRepeat, uv, uvScale);
        mask = LOOGA_FOLIAGE_SAMPLE(_LoogaCoverMask0, sampler_TrilinearRepeat, uv, uvScale);
        height = LOOGA_FOLIAGE_SAMPLE(_LoogaCoverHeight0, sampler_TrilinearRepeat, uv, uvScale);
    }
    else
    {
        color = LOOGA_FOLIAGE_SAMPLE(_LoogaCoverColor1, sampler_TrilinearRepeat, uv, uvScale);
        normal = LOOGA_FOLIAGE_SAMPLE(_LoogaCoverNormal1, sampler_TrilinearRepeat, uv, uvScale);
        mask = LOOGA_FOLIAGE_SAMPLE(_LoogaCoverMask1, sampler_TrilinearRepeat, uv, uvScale);
        height = LOOGA_FOLIAGE_SAMPLE(_LoogaCoverHeight1, sampler_TrilinearRepeat, uv, uvScale);
    }
    float4 surface = _LoogaCoverLayers[layer * 6 + 5];
    cover.color = color.rgb;
    cover.normalTS = UnpackNormalScale(normal, surface.z);
    cover.occlusion = mask.g;
    cover.smoothness = saturate(mask.a * surface.y);
    cover.height = height.r;
    return cover;
}

// Region weight of a layer at a world position. Without a region mask, only the base weight applies.
half VegetationCoverRegion(int layer, float3 positionWS)
{
    float4 weights = _LoogaCoverLayers[layer * 6 + 4];
    float base = _LoogaCoverLayers[layer * 6 + 5].x;
    if (_LoogaCoverRegionRect.z <= 0) return saturate(base);
    float2 uv = saturate((positionWS.xz - _LoogaCoverRegionRect.xy) * _LoogaCoverRegionRect.zw);
    half4 region = SAMPLE_TEXTURE2D_LOD(_LoogaCoverRegion, sampler_LinearClamp, uv, 0);
    return saturate(base + dot(region, weights));
}

// Exposure of a surface to one layer before the patch breakup, from 0 to 1.
// faceNormalWS is the geometric normal of the visible side.
half VegetationCoverExposure(int layer, float3 positionWS, half3 faceNormalWS, half materialStrength)
{
    float4 tintAmount = _LoogaCoverLayers[layer * 6];
    float4 direction = _LoogaCoverLayers[layer * 6 + 1];
    float4 angle = _LoogaCoverLayers[layer * 6 + 2];
    float4 height = _LoogaCoverLayers[layer * 6 + 3];
    half facing = smoothstep(angle.y, angle.x, dot(faceNormalWS, direction.xyz));
    half band = saturate((positionWS.y - height.x) * height.z) * saturate((height.y - positionWS.y) * height.z);
    return saturate(tintAmount.a * materialStrength) * facing * band * VegetationCoverRegion(layer, positionWS);
}

// Breaks the exposure into patches with world noise and the layer height map, then hardens the patch edges.
// Full exposure covers everything and zero exposure covers nothing, for every sharpness of at least 1.
half VegetationCoverCoverage(int layer, half exposure, float3 positionWS, half coverHeight, half sharpness)
{
    float4 angle = _LoogaCoverLayers[layer * 6 + 2];
    float4 height = _LoogaCoverLayers[layer * 6 + 3];
    float2 noisePosition = positionWS.xz * angle.z;
    half noise = VegetationFieldNoise(noisePosition) * 0.65 + VegetationFieldNoise(noisePosition * 2.7 + 13.1) * 0.35;
    half breakup = saturate(lerp(0.5h, noise, angle.w) + (coverHeight - 0.5h) * height.w);
    return saturate((exposure * 2 - 1.5h + breakup) * max(sharpness, 1) + 0.5h);
}

// Blends the covering layers into a foliage surface. The surface normal must still be in tangent space.
// With VegetationGrade.hlsl included first, a grade shade of 0 or more recolors the covering like the plant.
void VegetationCoverApply(inout half3 albedo, inout half3 normalTS, inout half metallic, inout half occlusion,
    inout half smoothness, inout half transmission, float3 positionWS, half3 faceNormalWS, float2 uv,
    float gradeShade = -1)
{
    UNITY_UNROLL
    for (int layer = 0; layer < LOOGA_COVER_LAYERS; layer++)
    {
        half strength = layer == 0 ? _CoveringStrength.x : _CoveringStrength.y;
        if (strength <= 0 || _LoogaCoverLayers[layer * 6].a <= 0) continue;
        half exposure = VegetationCoverExposure(layer, positionWS, faceNormalWS, strength);
        if (exposure <= 0) continue;
        float4 direction = _LoogaCoverLayers[layer * 6 + 1];
        float uvScale = direction.w * _CoveringStrength.w;
        VegetationCoverSample cover = VegetationCoverSampleLayer(layer, uv * uvScale, uvScale);
        half coverage = VegetationCoverCoverage(layer, exposure, positionWS, cover.height, _CoveringStrength.z);
        half4 materialTint = layer == 0 ? _CoveringTint0 : _CoveringTint1;
        half brightest = max(cover.color.r, max(cover.color.g, cover.color.b));
        half3 color = lerp(cover.color, brightest.xxx, saturate(materialTint.a)) * materialTint.rgb *
            _LoogaCoverLayers[layer * 6].rgb;
#if defined(LOOGA_VEGETATION_GRADE_INCLUDED)
        color = VegetationGradeColor(color, gradeShade);
#endif
        albedo = lerp(albedo, color, coverage);
        normalTS = normalize(lerp(normalTS, cover.normalTS, coverage));
        metallic = lerp(metallic, 0, coverage);
        occlusion = lerp(occlusion, cover.occlusion, coverage);
        smoothness = lerp(smoothness, cover.smoothness, coverage);
        transmission *= 1 - coverage * _LoogaCoverLayers[layer * 6 + 5].w;
    }
}
#endif
