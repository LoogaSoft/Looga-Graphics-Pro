#ifndef LOOGA_SEEDMESH_INPUT_INCLUDED
#define LOOGA_SEEDMESH_INPUT_INCLUDED
// Material input of the SeedMesh adapters LoogaSoft/Foliage/SeedMesh and LoogaSoft/Bark/SeedMesh.
// The adapters read the SeedMesh texture set and vertex colors. The shared Looga foliage passes light them.
// SeedMesh vertex colors: R main bend, G flutter, B bark blend (not used), A vertex occlusion.
// SeedMesh mask map: R metallic (not used by the SeedMesh graphs), G occlusion, B thickness, A smoothness.
#define LOOGA_FOLIAGE_VERTEX_COLOR 1
#define LOOGA_FOLIAGE_WIND_MASK(color, positionOS) LoogaSeedMeshWindMask(color, positionOS)
// The SeedMesh graphs sway each vertex by a world gradient noise. _WindNoise gives the same sway (VegetationDeformation.hlsl).
#define LOOGA_VEGETATION_WIND_NOISE 1
// The foliage adapter defines LOOGA_FOLIAGE_CANOPY_DEPTH before this file. With the vertex color source, the SeedMesh
// vertex occlusion is the canopy depth, and the canopy depth shading applies it in place of the vertex occlusion term.
#define LOOGA_FOLIAGE_CANOPY_VERTEX_DEPTH(color) LoogaSeedMeshVertexOcclusion(color)
// Region grades (VegetationGrade.hlsl) recolor the base map, the base color, the subsurface color and the covering.
// The base map and the base color are graded separately, like baked texture copies with graded material colors.
#define LOOGA_FOLIAGE_GRADE 1
#define LOOGA_FOLIAGE_SUBSURFACE_COLOR(input) VegetationGradeSubsurface(LoogaSeedMeshBacklightColor(input.uv), \
    input.gradeShade)

#include "Packages/com.unity.render-pipelines.universal/ShaderLibrary/Core.hlsl"
#include "Packages/com.unity.render-pipelines.universal/ShaderLibrary/LODCrossFade.hlsl"
#include "Packages/com.unity.render-pipelines.universal/ShaderLibrary/Lighting.hlsl"
#include "Packages/com.loogasoft.loogagraphicspro/Includes/LoogaModelParameters.hlsl"
#include "Packages/com.loogasoft.loogagraphicspro/Includes/LoogaScatteringPacking.hlsl"

TEXTURE2D(_BaseMap);            SAMPLER(sampler_BaseMap);
TEXTURE2D(_BumpMap);            SAMPLER(sampler_BumpMap);
TEXTURE2D(_MaskMap);
TEXTURE2D(_TransmissionMap);
LOOGA_DECLARE_MODEL_PARAMETER_TEXTURES;

CBUFFER_START(UnityPerMaterial)
    float4 _BaseColor;
    float _AlphaClip;
    float _Cutoff;
    float _BumpScale;
    float _BackfaceNormalMode;
    float _SmoothnessOffset;
    float _Wetness;
    float _OcclusionOffset;
    float _VertexOcclusionMode;
    float _VertexOcclusionChannel;
    float4 _VertexOcclusionRemap;
    float _VertexOcclusionOffset;
    float _ThicknessOffset;
    float _SolidTransmission;
    float _SolidTransmissionValue;
    float4 _SubsurfaceColor;
    float _AmbientScatterStrength;
    float _ScatterWidth;
    float _TransmissionStrength;
    float _TransmissionShadowSoftness;
    float _BacklightRimPower;
    float _BacklightDistortion;
    // Both SeedMesh adapters must declare it as a property (BatchRendererGroup). The bark adapter keeps it at 0.
    float _SubsurfaceFromLeaf;

    // Looga vegetation wind contract (VegetationDeformation.hlsl)
    float4 _WindParams;
    float4 _WindDirection;
    float _WindTime;
    float4 _BranchWind;
    float4 _LeafWind;
    float _VertexWindMask;
    float4 _WindNoise;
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
    // Canopy depth contract (LoogaFoliageCommon.hlsl)
    float4 _CanopyDepth;
    float4 _CanopyShape;
    float4 _CanopyCrown;
    float4 _CanopyCrownSize;
    float _CrownNormals;
    float _CrownNormalsBaked;
    // Region grade contract (LoogaFoliageCommon.hlsl)
    float _RegionGrade;
    // Blend of the albedo toward its luminance after the grade. 1 keeps the color.
    float _Saturation;
    // Leaf variation contract (LoogaFoliageCommon.hlsl): hue degrees, saturation share, value share, clump size (m)
    float4 _LeafVariation;
    LOOGA_MODEL_PARAMETER_CBUFFER_FIELDS;
CBUFFER_END

// The backlight color before the region grade. _SubsurfaceFromLeaf moves it toward the leaf color: the leaf texture
// scaled so that its brightest channel equals the brightest channel of _SubsurfaceColor (as the SpeedTree 8 adapter).
half3 LoogaSeedMeshBacklightColor(float2 uv)
{
    half3 color = _SubsurfaceColor.rgb;
    UNITY_BRANCH if (_SubsurfaceFromLeaf > 0.0)
    {
        half3 leaf = SAMPLE_TEXTURE2D(_BaseMap, sampler_BaseMap, uv).rgb * _BaseColor.rgb;
        half3 leafColor = leaf / max(max(leaf.r, max(leaf.g, leaf.b)), 0.001h) * max(color.r, max(color.g, color.b));
        color = lerp(color, leafColor, saturate(_SubsurfaceFromLeaf));
    }
    return color;
}

#if defined(UNITY_DOTS_INSTANCING_ENABLED)
// The only metadata block of the adapters. Looga Instancing fits the crown to each tree part (canopy depth) and
// writes the placement data of InstanceSet placements (LoogaInstanceAppearance = Data).
UNITY_DOTS_INSTANCING_START(MaterialPropertyMetadata)
#if defined(LOOGA_FOLIAGE_CANOPY_DEPTH)
    UNITY_DOTS_INSTANCED_PROP(float4, _CanopyCrown)
    UNITY_DOTS_INSTANCED_PROP(float4, _CanopyCrownSize)
#endif
    UNITY_DOTS_INSTANCED_PROP(float4, _LoogaInstanceData)
UNITY_DOTS_INSTANCING_END(MaterialPropertyMetadata)
#if defined(LOOGA_FOLIAGE_CANOPY_DEPTH)
// Looga Instancing writes the crown once for each batch, without the per-instance bit. The URP read with a default
// returns the material value for such metadata, so this read loads the batch value when the metadata is set.
#ifndef LOOGA_DOTS_BATCH_PROP_WITH_DEFAULT
#define LOOGA_DOTS_BATCH_PROP_WITH_DEFAULT(type, var) (UNITY_DOTS_INSTANCED_METADATA_NAME(type, var) != 0u ? \
    LoadDOTSInstancedData_##type(UNITY_DOTS_INSTANCED_METADATA_NAME(type, var)) : (var))
#endif
#define _CanopyCrown LOOGA_DOTS_BATCH_PROP_WITH_DEFAULT(float4, _CanopyCrown)
#define _CanopyCrownSize LOOGA_DOTS_BATCH_PROP_WITH_DEFAULT(float4, _CanopyCrownSize)
#endif
#define _LoogaInstanceData UNITY_ACCESS_DOTS_INSTANCED_PROP_WITH_DEFAULT(float4, _LoogaInstanceData)
#define LOOGA_FOLIAGE_DOTS_DECLARED 1
#endif

// Converts the SeedMesh vertex colors to the Looga wind mask: R trunk, G branch, B leaf, A leaf phase.
// The SeedMesh main bend drives the trunk and branch terms. The flutter drives the leaf term.
// The SeedMesh bend offset grows with the square of R, so the trunk term uses R squared.
// SeedMesh has no phase channel, so a smooth wave over the object position gives the leaf phase.
float4 LoogaSeedMeshWindMask(float4 color, float3 positionOS)
{
    float phase = 0.5 + 0.5 * sin(dot(positionOS, float3(1.7, 1.1, 1.3)));
    return float4(color.r * color.r, color.r, color.g, phase);
}

// The vertex term of the SeedMesh occlusion. Mode 0: SeedMesh_Foliage and SeedMesh_Tree_Bark remap the channel.
// Mode 1: Basic_vegetation, which uses the red vertex channel and no remap.
float LoogaSeedMeshVertexOcclusion(float4 color)
{
    float vertex = _VertexOcclusionChannel > 0.5 ? color.r : color.a;
    if (_VertexOcclusionMode < 0.5)
    {
        vertex = saturate(lerp(_VertexOcclusionRemap.x, _VertexOcclusionRemap.y, vertex * 0.5 + 0.5));
    }
    return vertex - _VertexOcclusionOffset;
}

#include "VegetationDeformation.hlsl"
#include "LoogaFoliageCommon.hlsl"

// Indirect occlusion with the SeedMesh formulas. When the canopy depth is on with the vertex color source, the canopy
// depth shading applies the vertex term, so the surface keeps only the mask term. Mode 1 (Basic_vegetation) then
// subtracts the offset first.
half LoogaSeedMeshOcclusion(half4 mask, half4 color)
{
#if defined(LOOGA_FOLIAGE_CANOPY_DEPTH)
    if (_CanopyDepth.x > 0.0 && _CanopyDepth.w > 0.5)
    {
        return saturate(mask.g - _OcclusionOffset);
    }
#endif
    half vertex = LoogaSeedMeshVertexOcclusion(color);
    if (_VertexOcclusionMode > 0.5)
    {
        return saturate(vertex * mask.g - _OcclusionOffset);
    }
    return saturate(vertex * (mask.g - _OcclusionOffset));
}

LoogaFoliageSurface LoogaFoliageGetSurface(FoliageVaryings input)
{
    half4 albedo = SAMPLE_TEXTURE2D(_BaseMap, sampler_BaseMap, input.uv);
    if (_AlphaClip > 0.5) clip(albedo.a - _Cutoff);
    half4 mask = SAMPLE_TEXTURE2D(_MaskMap, sampler_BaseMap, input.uv);

    LoogaFoliageSurface surface;
    surface.albedo = VegetationGradeColor(albedo.rgb, input.gradeShade) *
        VegetationGradeColor(_BaseColor.rgb, input.gradeShade);
    surface.albedo = lerp(dot(surface.albedo, half3(0.2126h, 0.7152h, 0.0722h)), surface.albedo, (half)_Saturation);
#if defined(LOOGA_FOLIAGE_LEAF_VARIATION)
    surface.albedo = LoogaFoliageVaryLeaf(surface.albedo, input.leafVariation);
#endif
    surface.normalTS = UnpackNormalScale(SAMPLE_TEXTURE2D(_BumpMap, sampler_BumpMap, input.uv), _BumpScale);
    surface.metallic = 0.0h;
    surface.specularF0 = kDielectricSpec.rgb;
    surface.occlusion = LoogaSeedMeshOcclusion(mask, input.vertexColor);
    surface.smoothness = saturate(mask.a - _SmoothnessOffset + _Wetness);
#if defined(_USE_BACKLIGHTING)
    // SeedMesh: the transmission map (or the solid value) masks the light that the thin parts let through.
    half transmissionMask = lerp(SAMPLE_TEXTURE2D(_TransmissionMap, sampler_BaseMap, input.uv).r,
        _SolidTransmissionValue, _SolidTransmission);
    half thickness = saturate(mask.b - _ThicknessOffset);
    surface.transmission = transmissionMask * (1.0h - thickness) * _TransmissionStrength;
#else
    surface.transmission = 0.0h;
#endif
    return surface;
}

half3 LoogaFoliageGetProfileColor(VaryingsProfile input)
{
    half alpha = SAMPLE_TEXTURE2D(_BaseMap, sampler_BaseMap, input.uv).a;
    if (_AlphaClip > 0.5) clip(alpha - _Cutoff);
    return VegetationGradeSubsurface(LoogaSeedMeshBacklightColor(input.uv), input.gradeShade);
}
#endif
