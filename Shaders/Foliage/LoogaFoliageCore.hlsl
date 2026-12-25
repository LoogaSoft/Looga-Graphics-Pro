#ifndef LOOGA_FOLIAGE_CORE_INCLUDED
#define LOOGA_FOLIAGE_CORE_INCLUDED
// Material input of LoogaSoft/Foliage and LoogaSoft/Grass. Grass defines LOOGA_FOLIAGE_GUST_TINT first.
// Foliage also defines LOOGA_FOLIAGE_GRADE, LOOGA_FOLIAGE_LEAF_VARIATION and LOOGA_FOLIAGE_GLOW first.
// LOOGA_FOLIAGE_GLOW adds the glow map emission (LoogaFoliageGlow). The tint and the saturation apply to both shaders.
#define LOOGA_FOLIAGE_RVT_GROUND 1

#include "Packages/com.unity.render-pipelines.universal/ShaderLibrary/Core.hlsl"
#include "Packages/com.unity.render-pipelines.universal/ShaderLibrary/LODCrossFade.hlsl"
#include "Packages/com.unity.render-pipelines.universal/ShaderLibrary/Lighting.hlsl"
#include "LoogaNoise.hlsl"
#include "Packages/com.loogasoft.loogagraphicspro/Includes/LoogaRuntimeVirtualTexture.hlsl"
#include "Packages/com.loogasoft.loogagraphicspro/Includes/LoogaModelParameters.hlsl"
#include "Packages/com.loogasoft.loogagraphicspro/Includes/LoogaScatteringPacking.hlsl"
#include "LoogaFoliageSampling.hlsl"

// --- SHARED VARIABLES ---
TEXTURE2D(_BaseMap);    SAMPLER(sampler_BaseMap);
TEXTURE2D(_BumpMap);    SAMPLER(sampler_BumpMap);
TEXTURE2D(_ThicknessMap); // NEW: Shared Thickness Map
TEXTURE2D(_MaskMap);
#if defined(LOOGA_FOLIAGE_GLOW)
TEXTURE2D(_GlowMap);
#endif
LOOGA_DECLARE_MODEL_PARAMETER_TEXTURES;

CBUFFER_START(UnityPerMaterial)
    // Shared
    float4 _BaseColor;
    float _Saturation;
    // Hue shift (LoogaFoliageHueShift): x radians around the gray axis, y times the color before the turn added, z the
    // length of each axis component (0 = unit axis), w the spread in radians of each plant from x.
    float4 _HueShift;
    // Desaturation of the base map before the tint (Rec. 601 luma, as Unreal and Amplify desaturate nodes). 0 = none.
    float _BaseMapDesaturation;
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
    // Wind skeleton contract (VegetationDeformation.hlsl, _LOOGA_WIND_SKELETON)
    float4 _WindSkeletonGrid;
    float4 _WindSkeletonAngle;
    float4 _WindSkeletonFrequency;
    float4 _WindSkeletonParams;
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
    // Region grade and leaf variation contracts (LoogaFoliageCommon.hlsl). Foliage defines both. Grass does not.
    float _RegionGrade;
    float4 _LeafVariation;
    // Glow (LOOGA_FOLIAGE_GLOW): HDR color; intensity, world noise scale (1/m), pulse speed, minimum share
    float4 _GlowColor;
    float4 _GlowParams;
    // Glow tinted by albedo: 0 keeps the glow color, 1 multiplies the glow by the surface albedo.
    float _GlowAlbedoTint;
    // Fuzzy shading (LoogaFoliageFuzzy): the weight at base map alpha 0 and at alpha 1. Zero weights skip it.
    float4 _FuzzyShading;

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
    // A shader that reuses these material values can add its own fields (the voxel foliage shader).
#if defined(LOOGA_FOLIAGE_EXTRA_CBUFFER_FIELDS)
    LOOGA_FOLIAGE_EXTRA_CBUFFER_FIELDS
#endif
CBUFFER_END

#include "VegetationDeformation.hlsl"

// LOOGA_FOLIAGE_EFFECTORS (LoogaSoft/Foliage): the color grade and glow values are per-instance values for Looga
// Instancing material effectors ([LoogaEffectorTarget]). The list is the same as the shader tag VgInstanceProperties.
// The declaration comes after VegetationDeformation.hlsl, so the wind keeps the material value of _LoogaInstanceData.
#if defined(LOOGA_FOLIAGE_EFFECTORS) && defined(UNITY_DOTS_INSTANCING_ENABLED) && !defined(LOOGA_FOLIAGE_DOTS_DECLARED)
// Mesh passes: one DOTS instancing block with the canopy crown and region grade values of LoogaFoliageCommon.hlsl and
// the effector values, so LoogaFoliageCommon.hlsl declares none (LOOGA_FOLIAGE_DOTS_DECLARED).
UNITY_DOTS_INSTANCING_START(MaterialPropertyMetadata)
#if defined(LOOGA_FOLIAGE_CANOPY_DEPTH)
    UNITY_DOTS_INSTANCED_PROP(float4, _CanopyCrown)
    UNITY_DOTS_INSTANCED_PROP(float4, _CanopyCrownSize)
#endif
#if defined(LOOGA_FOLIAGE_GRADE)
    UNITY_DOTS_INSTANCED_PROP(float4, _LoogaInstanceData)
#endif
    UNITY_DOTS_INSTANCED_PROP(float4, _BaseColor)
    UNITY_DOTS_INSTANCED_PROP(float, _Saturation)
    UNITY_DOTS_INSTANCED_PROP(float4, _HueShift)
    UNITY_DOTS_INSTANCED_PROP(float4, _GlowColor)
    UNITY_DOTS_INSTANCED_PROP(float4, _GlowParams)
    UNITY_DOTS_INSTANCED_PROP(float, _GlowAlbedoTint)
    UNITY_DOTS_INSTANCED_PROP(float, _BaseMapDesaturation)
UNITY_DOTS_INSTANCING_END(MaterialPropertyMetadata)
#if defined(LOOGA_FOLIAGE_CANOPY_DEPTH)
// As LoogaFoliageCommon.hlsl: the crown is written once for each batch, without the per-instance bit.
#ifndef LOOGA_DOTS_BATCH_PROP_WITH_DEFAULT
#define LOOGA_DOTS_BATCH_PROP_WITH_DEFAULT(type, var) (UNITY_DOTS_INSTANCED_METADATA_NAME(type, var) != 0u ? \
    LoadDOTSInstancedData_##type(UNITY_DOTS_INSTANCED_METADATA_NAME(type, var)) : (var))
#endif
#define _CanopyCrown LOOGA_DOTS_BATCH_PROP_WITH_DEFAULT(float4, _CanopyCrown)
#define _CanopyCrownSize LOOGA_DOTS_BATCH_PROP_WITH_DEFAULT(float4, _CanopyCrownSize)
#endif
#if defined(LOOGA_FOLIAGE_GRADE)
#define _LoogaInstanceData UNITY_ACCESS_DOTS_INSTANCED_PROP_WITH_DEFAULT(float4, _LoogaInstanceData)
#endif
#define _BaseColor UNITY_ACCESS_DOTS_INSTANCED_PROP_WITH_DEFAULT(float4, _BaseColor)
#define _Saturation UNITY_ACCESS_DOTS_INSTANCED_PROP_WITH_DEFAULT(float, _Saturation)
#define _HueShift UNITY_ACCESS_DOTS_INSTANCED_PROP_WITH_DEFAULT(float4, _HueShift)
#define _GlowColor UNITY_ACCESS_DOTS_INSTANCED_PROP_WITH_DEFAULT(float4, _GlowColor)
#define _GlowParams UNITY_ACCESS_DOTS_INSTANCED_PROP_WITH_DEFAULT(float4, _GlowParams)
#define _GlowAlbedoTint UNITY_ACCESS_DOTS_INSTANCED_PROP_WITH_DEFAULT(float, _GlowAlbedoTint)
#define _BaseMapDesaturation UNITY_ACCESS_DOTS_INSTANCED_PROP_WITH_DEFAULT(float, _BaseMapDesaturation)
#define LOOGA_FOLIAGE_DOTS_DECLARED 1
#endif

#if defined(LOOGA_FOLIAGE_EFFECTORS) && defined(LOOGA_FOLIAGE_VG_RESOLVE)
// Virtual geometry has no DOTS instancing: the values come from the per-instance block of the instance
// (LoogaVgInstanceProperties.hlsl), in the order of the tag VgInstanceProperties. LoogaFoliageVgShade loads them for
// each pixel. An instance without a block keeps the material values.
#include "Packages/com.loogasoft.loogagraphicspro/VirtualGeometry/Rendering/ShaderLibrary/LoogaVgInstanceProperties.hlsl"
#define LOOGA_FOLIAGE_EFFECTOR_COUNT 7u
static bool LoogaFoliageVgHasEffectors;
static float4 LoogaFoliageVgEffectors[8];

void LoogaFoliageLoadVgEffectors(uint instanceSlot, uint materialSlot)
{
    // A block shorter than the property list leaves the other values at 0.
    [unroll]
    for (uint index = 0u; index < 8u; index++)
    {
        LoogaFoliageVgEffectors[index] = 0.0;
    }
    LoogaFoliageVgHasEffectors = VgLoadInstanceProperties(instanceSlot, materialSlot, LOOGA_FOLIAGE_EFFECTOR_COUNT,
        LoogaFoliageVgEffectors);
}

#define _BaseColor (LoogaFoliageVgHasEffectors ? LoogaFoliageVgEffectors[0] : _BaseColor)
#define _Saturation (LoogaFoliageVgHasEffectors ? LoogaFoliageVgEffectors[1].x : _Saturation)
#define _HueShift (LoogaFoliageVgHasEffectors ? LoogaFoliageVgEffectors[2] : _HueShift)
#define _GlowColor (LoogaFoliageVgHasEffectors ? LoogaFoliageVgEffectors[3] : _GlowColor)
#define _GlowParams (LoogaFoliageVgHasEffectors ? LoogaFoliageVgEffectors[4] : _GlowParams)
#define _GlowAlbedoTint (LoogaFoliageVgHasEffectors ? LoogaFoliageVgEffectors[5].x : _GlowAlbedoTint)
#define _BaseMapDesaturation (LoogaFoliageVgHasEffectors ? LoogaFoliageVgEffectors[6].x : _BaseMapDesaturation)
#endif

// The color turns around the gray axis by _HueShift.x radians (the axis-angle matrix of the Amplify RotateAroundAxis
// node: C v + (1 - C) a (a . v) + S (a x v)), and _HueShift.y times the color before the turn is added (the form of the
// Davis3D plant graphs). Each axis component is _HueShift.z (0 = unit axis, a true rotation). Each plant turns
// _HueShift.w times its variation (-1 to 1) more, as the per-instance random of the Davis3D graphs. An effector that sets
// _HueShift also sets the spread. (0, 0, 0, 0) keeps the color.
half3 LoogaFoliageHueShift(half3 color, half variation)
{
    float4 shift = _HueShift;
    half3 result = color;
    UNITY_BRANCH if (shift.x != 0.0 || shift.y != 0.0 || shift.w != 0.0)
    {
        float3 axis = (shift.z > 0.0 ? shift.z : 0.57735027).xxx;
        float3 value = (float3)color;
        float angle = shift.x + shift.w * variation;
        float s = sin(angle);
        float c = cos(angle);
        float3 turned = value * c + cross(axis, value) * s + axis * dot(axis, value) * (1.0 - c);
        result = (half3)max(turned + value * shift.y, 0.0);
    }
    return result;
}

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

#if defined(LOOGA_FOLIAGE_GLOW)
// Light that the glow map (R) gives off: the HDR glow color times the intensity. One slow world-space noise pulse,
// which drifts up with time, moves the glow between the minimum share and the full value. Intensity 0 skips it.
// _GlowAlbedoTint multiplies the glow by the base map color (before the tint and the grade), so the glow takes the color
// of the leaf texture, as the Davis3D plant graphs multiply the glow by the diffuse texture.
half3 LoogaFoliageGlow(float2 uv, float3 positionWS, half3 baseMapColor)
{
    half3 glow = half3(0.0h, 0.0h, 0.0h);
    UNITY_BRANCH if (_GlowParams.x > 0.0)
    {
        half mask = LOOGA_FOLIAGE_SAMPLE(_GlowMap, sampler_BaseMap, uv, 1.0).r;
        float pulse = ValueNoise3D(positionWS * _GlowParams.y - float3(0.0, _Time.y * _GlowParams.z, 0.0));
        glow = (half3)(_GlowColor.rgb * (_GlowParams.x * mask * lerp(saturate(_GlowParams.w), 1.0, pulse)));
        glow *= lerp(half3(1.0h, 1.0h, 1.0h), baseMapColor, (half)saturate(_GlowAlbedoTint));
    }
    return glow;
}
// The base map color of the pixel (LoogaFoliageGetSurface sets it before the lit passes read the emission).
static half3 LoogaFoliageBaseMapColor;
#define LOOGA_FOLIAGE_EMISSION(surface, input, bakedGI) LoogaFoliageGlow(input.uv, input.positionWS, LoogaFoliageBaseMapColor)
#endif

#include "LoogaFoliageCommon.hlsl"

#if defined(LOOGA_FOLIAGE_VG_RESOLVE)
// The pivot height of the virtual geometry instance: the resolve sets it for each pixel (LoogaFoliageVgResolvePass.hlsl),
// because virtual geometry has no object matrix.
static float LoogaFoliageGroundPivotY;
#define LOOGA_FOLIAGE_GROUND_PIVOT_Y LoogaFoliageGroundPivotY
#else
#define LOOGA_FOLIAGE_GROUND_PIVOT_Y UNITY_MATRIX_M._m13
#endif

void LoogaFoliageGround(float3 world, inout half3 albedo, inout half3 normal, inout half smoothness, inout half metallic,
    inout half occlusion)
{
    if (_RvtGroundParams.x <= 0 && _RvtGroundParams.y <= 0) return;
    LoogaRuntimeVirtualTextureSample ground = LoogaRvtSample(world);
#if defined(LOOGA_GROUND_CACHE)
    // Without a runtime virtual texture, the terrain surface cache (Looga Terrain virtual texture pages) gives the
    // ground material. The height above the instance pivot replaces the ground height, so the plant takes the ground
    // material at its root and keeps its own from the fade height up.
    UNITY_BRANCH
    if (ground.coverage <= 0.001 && _RvtGroundParams.x > 0)
    {
        float4 cachedColor;
        float4 cachedNormal;
        float4 cachedEmission;
        bool cachedWorldNormal;
        if (VegetationGroundCache(world.xz, cachedColor, cachedNormal, cachedEmission, cachedWorldNormal))
        {
            float pivotY = LOOGA_FOLIAGE_GROUND_PIVOT_Y;
            float rootProximity = saturate(1 - abs(world.y - pivotY - _RvtGroundParams.w) / max(_RvtGroundParams.z, 0.001));
            half blend = (half)(rootProximity * saturate(_RvtGroundParams.x));
            // The root takes the whole ground material with the color weight: the cache alphas hold the smoothness
            // (color), the occlusion (normal) and the metallic (emission), as VegetationGroundBlend reads them.
            albedo = lerp(albedo, (half3)cachedColor.rgb, blend);
            smoothness = lerp(smoothness, (half)cachedColor.a, blend);
            occlusion = lerp(occlusion, (half)cachedNormal.a, blend);
            metallic = lerp(metallic, (half)cachedEmission.a, blend);
            // The normal too: in shade the sky light depends only on the normal, so blades that face the bright
            // horizon were lighter than the ground under them, while the sun light matched. A tangent space cache
            // normal is read on a level ground frame (tangent x, bitangent z).
            half3 groundNormal = cachedWorldNormal ? (half3)cachedNormal.xyz : (half3)cachedNormal.xzy;
            if (dot(groundNormal, groundNormal) > 0.000001h)
                normal = normalize(lerp(normal, normalize(groundNormal), blend));
        }
        return;
    }
#endif
    float proximity = saturate(1 - abs(world.y - ground.height - _RvtGroundParams.w) / max(_RvtGroundParams.z, 0.001));
    float coverage = ground.coverage * ground.mask * proximity;
    float blend = coverage * saturate(_RvtGroundParams.x);
    albedo = lerp(albedo, ground.albedo, blend);
    smoothness = lerp(smoothness, ground.smoothness, blend);
    metallic = lerp(metallic, ground.metallic, blend);
    normal = normalize(lerp(normal, ground.normalWS, coverage * saturate(_RvtGroundParams.y)));
}

// The ground blend for passes without a lit surface (the auxiliary normal pass): the occlusion is not used.
void LoogaFoliageGround(float3 world, inout half3 albedo, inout half3 normal, inout half smoothness, inout half metallic)
{
    half occlusion = 1.0h;
    LoogaFoliageGround(world, albedo, normal, smoothness, metallic, occlusion);
}

// --- SHARED COLOR MATH ---
half3 GetVariedColor(half3 baseColor, float3 positionWS)
{
    return ApplyHSVVariation(baseColor, LoogaFoliageColorVariation(positionWS));
}

// Fuzzy shading, as the Unreal FuzzyShading material function: a surface that faces the camera gets darker, and a
// grazing surface turns to a half-desaturated rim. The weight goes from _FuzzyShading.x at base map alpha 0 to
// _FuzzyShading.y at alpha 1. The vertex normal is used, and both faces read the same, as on two-sided plants.
half3 LoogaFoliageFuzzy(half3 color, half alpha, float3 normalWS, float3 positionWS)
{
    half weight = (half)lerp(_FuzzyShading.x, _FuzzyShading.y, alpha);
    half3 result = color;
    UNITY_BRANCH if (weight > 0.0h)
    {
        half facing = (half)saturate(abs(dot(normalize(normalWS), GetWorldSpaceNormalizeViewDir(positionWS))));
        half rim = saturate(PositivePow(1.0h - facing, 6.0h) * 0.8h);
        half3 rimColor = lerp(color, dot(color, half3(0.299h, 0.587h, 0.114h)).xxx, 0.5h);
        half3 fuzzy = lerp((1.0h - facing * 0.8h) * color, rimColor, rim);
        result = lerp(color, fuzzy, weight);
    }
    return result;
}

// --- SURFACE (LoogaFoliageCommon.hlsl contract) ---
LoogaFoliageSurface LoogaFoliageGetSurface(FoliageVaryings input)
{
    half4 albedo = LOOGA_FOLIAGE_SAMPLE(_BaseMap, sampler_BaseMap, input.uv, 1.0);
    if (_AlphaClip > 0.5) LOOGA_FOLIAGE_CLIP(albedo.a - _Cutoff);
#if defined(LOOGA_FOLIAGE_GLOW)
    LoogaFoliageBaseMapColor = albedo.rgb;
#endif
    albedo.rgb = lerp(albedo.rgb, dot(albedo.rgb, half3(0.299h, 0.587h, 0.114h)).xxx, (half)_BaseMapDesaturation);

    LoogaFoliageSurface surface;
    // The region grade recolors the base map and the tint separately, as the SeedMesh adapter does.
#if defined(LOOGA_FOLIAGE_GRADE)
    half3 color = VegetationGradeColor(albedo.rgb, input.gradeShade) *
        VegetationGradeColor((half3)_BaseColor.rgb, input.gradeShade);
#else
    half3 color = albedo.rgb * (half3)_BaseColor.rgb;
#endif
    color = lerp(dot(color, half3(0.2126h, 0.7152h, 0.0722h)), color, (half)_Saturation);
#if defined(LOOGA_FOLIAGE_LEAF_VARIATION)
    color = LoogaFoliageHueShift(color, (half)input.leafVariation.y);
#else
    color = LoogaFoliageHueShift(color, 0.0h);
#endif
    color = LoogaFoliageFuzzy(color, albedo.a, input.normalWS, input.positionWS);
    surface.albedo = ApplyHSVVariation(color, input.colorVariation);
#if defined(LOOGA_FOLIAGE_LEAF_VARIATION)
    surface.albedo = LoogaFoliageVaryLeaf(surface.albedo, input.leafVariation);
#endif
#if defined(LOOGA_FOLIAGE_GUST_TINT)
    half3 windTintedColor = surface.albedo * _WindTint.rgb;
    surface.albedo = lerp(surface.albedo, windTintedColor, input.windGust * _WindTintStrength);
#endif
    surface.normalTS = UnpackNormalScale(LOOGA_FOLIAGE_SAMPLE(_BumpMap, sampler_BumpMap, input.uv, 1.0), _BumpScale);
    surface.metallic = 0.0h;
    surface.specularF0 = kDielectricSpec.rgb;
#if defined(_MASKMAP)
    // Mask map in the URP Lit layout: G occlusion, A smoothness. _Smoothness multiplies the map smoothness.
    half4 masks = LOOGA_FOLIAGE_SAMPLE(_MaskMap, sampler_BaseMap, input.uv, 1.0);
    surface.occlusion = masks.g;
    surface.smoothness = masks.a * _Smoothness;
#else
    surface.occlusion = 1.0h;
    surface.smoothness = _Smoothness;
#endif
#if defined(_USE_BACKLIGHTING)
    half thickness = LOOGA_FOLIAGE_SAMPLE(_ThicknessMap, sampler_BaseMap, input.uv, 1.0).r;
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
