#ifndef LOOGA_FOLIAGE_CORE_INCLUDED
#define LOOGA_FOLIAGE_CORE_INCLUDED
// Material input of LoogaSoft/Foliage and LoogaSoft/Grass. Grass defines LOOGA_FOLIAGE_GUST_TINT first.
#define LOOGA_FOLIAGE_RVT_GROUND 1

#include "Packages/com.unity.render-pipelines.universal/ShaderLibrary/Core.hlsl"
#include "Packages/com.unity.render-pipelines.universal/ShaderLibrary/LODCrossFade.hlsl"
#include "Packages/com.unity.render-pipelines.universal/ShaderLibrary/Lighting.hlsl"
#include "LoogaNoise.hlsl"
#include "Packages/com.loogasoft.loogagraphicspro/Includes/LoogaRuntimeVirtualTexture.hlsl"
#include "Packages/com.loogasoft.loogagraphicspro/Includes/LoogaModelParameters.hlsl"
#include "Packages/com.loogasoft.loogagraphicspro/Includes/LoogaScatteringPacking.hlsl"

// --- SHARED VARIABLES ---
TEXTURE2D(_BaseMap);    SAMPLER(sampler_BaseMap);
TEXTURE2D(_BumpMap);    SAMPLER(sampler_BumpMap);
TEXTURE2D(_ThicknessMap); // NEW: Shared Thickness Map
LOOGA_DECLARE_MODEL_PARAMETER_TEXTURES;

CBUFFER_START(UnityPerMaterial)
    // Shared
    float _AlphaClip;
    float _Cutoff;
    float _BumpScale;
    float _BackfaceNormalMode;
    float _Smoothness;
    float4 _SubsurfaceColor;
    float _AmbientScatterStrength;
    float _ScatterWidth;
    float _TransmissionStrength;
    float _BacklightRimPower;
    float _BacklightDistortion;
    float _TransmissionShadowSoftness;
    float4 _RvtGroundParams;

    // Looga vegetation wind contract (VegetationDeformation.hlsl)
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
    // Canopy depth contract (LoogaFoliageCommon.hlsl). Foliage defines LOOGA_FOLIAGE_CANOPY_DEPTH. Grass does not.
    float4 _CanopyDepth;
    float4 _CanopyShape;
    float4 _CanopyCrown;
    float4 _CanopyCrownSize;
    float _CrownNormals;
    float _CrownNormalsBaked;

    // Color Variation
    float _GlobalGridScale;
    float2 _GlobalHueVar;
    float2 _GlobalSatVar;
    float2 _GlobalLumVar;

    float _LocalNoiseScale;
    int _LocalNoiseType;
    float2 _LocalHueVar;
    float2 _LocalSatVar;
    float2 _LocalLumVar;

    // Grass Specific (Ignored by Foliage)
    float4 _WindTint;
    float _WindTintStrength;
    LOOGA_MODEL_PARAMETER_CBUFFER_FIELDS;
CBUFFER_END

#include "VegetationDeformation.hlsl"

// Hue, saturation and value offsets of the color variation. They depend only on the position, so the vertex stage
// computes them (LOOGA_FOLIAGE_COLOR_VARIATION). The pixel stage applies them to the base map color.
#define LOOGA_FOLIAGE_COLOR_VARIATION 1

float3 LoogaFoliageColorVariation(float3 positionWS)
{
    float3 globalRandom = Hash33(floor(positionWS * _GlobalGridScale));
    float3 globalVar = float3(
        lerp(_GlobalHueVar.x, _GlobalHueVar.y, globalRandom.x),
        lerp(_GlobalSatVar.x, _GlobalSatVar.y, globalRandom.y),
        lerp(_GlobalLumVar.x, _GlobalLumVar.y, globalRandom.z)
    );

    float localNoise = GetLoogaNoise(positionWS, _LocalNoiseScale, _LocalNoiseType);
    float3 localVar = float3(
        lerp(_LocalHueVar.x, _LocalHueVar.y, localNoise),
        lerp(_LocalSatVar.x, _LocalSatVar.y, localNoise),
        lerp(_LocalLumVar.x, _LocalLumVar.y, localNoise)
    );
    return globalVar + localVar;
}

#include "LoogaFoliageCommon.hlsl"

void LoogaFoliageGround(float3 world, inout half3 albedo, inout half3 normal, inout half smoothness, inout half metallic)
{
    if (_RvtGroundParams.x <= 0 && _RvtGroundParams.y <= 0) return;
    LoogaRuntimeVirtualTextureSample ground = LoogaRvtSample(world);
    float proximity = saturate(1 - abs(world.y - ground.height - _RvtGroundParams.w) / max(_RvtGroundParams.z, 0.001));
    float coverage = ground.coverage * ground.mask * proximity;
    float blend = coverage * saturate(_RvtGroundParams.x);
    albedo = lerp(albedo, ground.albedo, blend);
    smoothness = lerp(smoothness, ground.smoothness, blend);
    metallic = lerp(metallic, ground.metallic, blend);
    normal = normalize(lerp(normal, ground.normalWS, coverage * saturate(_RvtGroundParams.y)));
}

// --- SHARED COLOR MATH ---
half3 GetVariedColor(half3 baseColor, float3 positionWS)
{
    return ApplyHSVVariation(baseColor, LoogaFoliageColorVariation(positionWS));
}

// --- SURFACE (LoogaFoliageCommon.hlsl contract) ---
LoogaFoliageSurface LoogaFoliageGetSurface(FoliageVaryings input)
{
    half4 albedo = SAMPLE_TEXTURE2D(_BaseMap, sampler_BaseMap, input.uv);
    if (_AlphaClip > 0.5) clip(albedo.a - _Cutoff);

    LoogaFoliageSurface surface;
    surface.albedo = ApplyHSVVariation(albedo.rgb, input.colorVariation);
#if defined(LOOGA_FOLIAGE_GUST_TINT)
    half3 windTintedColor = surface.albedo * _WindTint.rgb;
    surface.albedo = lerp(surface.albedo, windTintedColor, input.windGust * _WindTintStrength);
#endif
    surface.normalTS = UnpackNormalScale(SAMPLE_TEXTURE2D(_BumpMap, sampler_BumpMap, input.uv), _BumpScale);
    surface.metallic = 0.0h;
    surface.specularF0 = kDielectricSpec.rgb;
    surface.occlusion = 1.0h;
    surface.smoothness = _Smoothness;
#if defined(_USE_BACKLIGHTING)
    half thickness = SAMPLE_TEXTURE2D(_ThicknessMap, sampler_BaseMap, input.uv).r;
    surface.transmission = (1.0 - thickness) * _TransmissionStrength;
#else
    surface.transmission = 0.0h;
#endif
    return surface;
}

half3 LoogaFoliageGetProfileColor(VaryingsProfile input)
{
    half alpha = SAMPLE_TEXTURE2D(_BaseMap, sampler_BaseMap, input.uv).a;
    if (_AlphaClip > 0.5) clip(alpha - _Cutoff);
    return GetVariedColor(_SubsurfaceColor.rgb, input.positionWS);
}

#endif
