#ifndef LOOGA_FOLIAGE_COMMON_INCLUDED
#define LOOGA_FOLIAGE_COMMON_INCLUDED
// Shared vertex data and surface contract of the Looga foliage shaders.
// The input file (LoogaFoliageCore.hlsl, LoogaBarkInput.hlsl or an adapter) declares the material CBUFFER, includes
// VegetationDeformation.hlsl and this file, and then defines the two surface functions:
//   LoogaFoliageSurface LoogaFoliageGetSurface(FoliageVaryings input)  - samples the material and clips alpha.
//   half3 LoogaFoliageGetProfileColor(VaryingsProfile input)           - subsurface color, with any alpha clip.
// Optional defines before the input file:
//   LOOGA_FOLIAGE_RVT_GROUND  - blend the runtime virtual texture ground into the surface (LoogaFoliageGround).
//   LOOGA_FOLIAGE_METALLIC_F0 - forward lighting derives F0 from metallic, unless _SPECULAR_SETUP is on.
//   LOOGA_FOLIAGE_GUST_TINT   - the vertex stage writes the field gust to windGust for a tint in the surface.
//   LOOGA_FOLIAGE_VERTEX_COLOR - the vertex stage writes the mesh vertex color to vertexColor for the surface.
//   LOOGA_FOLIAGE_WIND_MASK(color, positionOS) - converts a vendor vertex color layout to the Looga wind mask.
//   LOOGA_FOLIAGE_CANOPY_DEPTH - the vertex stage writes the canopy depth, and the lit passes apply canopy depth
//     shading (LoogaFoliageCanopyShade) and the crown normals (LoogaFoliageCrownNormal). The input file must declare
//     _CanopyDepth, _CanopyShape, _CanopyCrown, _CanopyCrownSize, _CrownNormals and _CrownNormalsBaked.
//   LOOGA_FOLIAGE_CANOPY_VERTEX_DEPTH(color) - converts a vendor vertex color to the canopy depth (vertex source).
//   LOOGA_FOLIAGE_EMISSION(surface, input, bakedGI) - light that the lit passes add without lighting, for example the
//     subsurface emission of a vendor shader. The default adds nothing.
//   LOOGA_FOLIAGE_GRADE - the vertex stages write the region grade shade of the plant (VegetationGrade.hlsl) to
//     gradeShade. The input file declares _RegionGrade (0 off, 1 on) and applies VegetationGradeColor to its colors.
//   LOOGA_FOLIAGE_LEAF_VARIATION - the vertex stage writes two smooth noise values of the rest position to
//     leafVariation, and the surface function can call LoogaFoliageVaryLeaf. Clumps of leaves in one crown then take
//     slightly other hues, saturations and values. The input file declares _LeafVariation (hue shift in degrees,
//     saturation share, value share, clump size in meters). Zero shares keep the color.
//   LOOGA_FOLIAGE_COLOR_VARIATION - the vertex stage writes LoogaFoliageColorVariation(positionWS) to colorVariation.
//     The input file declares that function before it includes this file.
//   LOOGA_FOLIAGE_DOTS_DECLARED - the input file declares the DOTS instanced properties itself, including the
//     canopy crown properties. This file then declares none.
//   LOOGA_FOLIAGE_SUBSURFACE_COLOR(input) - the subsurface color of the forward backlight, from FoliageVaryings.
//     The default is _SubsurfaceColor. The thin leaf model does not use it.
//   LOOGA_FOLIAGE_VG_RESOLVE - the pass is the virtual geometry resolve (LoogaFoliageVgResolvePass.hlsl). Define it
//     in the pass before the input file. The surface functions then sample with LOOGA_FOLIAGE_SAMPLE, clip with
//     LOOGA_FOLIAGE_CLIP and take LOOGA_FOLIAGE_ODD_NEGATIVE_SCALE (LoogaFoliageSampling.hlsl), as the input files do.
//   LOOGA_FOLIAGE_THIN_LEAF - the shader is a leaf shader. The backlighting is then the thin leaf transmission
//     (EvaluateLoogaLeafTransmission): the leaf color times the transmission strength, transmitted through the side of
//     the leaf that faces away from the camera, with a forward scattering lobe, and the sky light behind the leaf.
//     The subsurface color, scatter width, ambient scatter, shadow softness, rim and distortion are not used, and the
//     leaf never takes the screen-space subsurface blur. Define it in the shader before the input file.
// The input file also declares the covering properties (VegetationCovering.hlsl). The _LOOGA_COVERING keyword turns
// the covering layers on.

#include "LoogaFoliageSampling.hlsl"
#ifndef LOOGA_FOLIAGE_WIND_MASK
#define LOOGA_FOLIAGE_WIND_MASK(color, positionOS) (color)
#endif
// Moves a vertex for the wind. The input file can replace it, for example with the SpeedTree wind and LOD transition.
// The attributes are FoliageAttributes or AttributesProfile. Previous true gives the position of the previous frame.
#ifndef LOOGA_FOLIAGE_SUBSURFACE_COLOR
#define LOOGA_FOLIAGE_SUBSURFACE_COLOR(input) _SubsurfaceColor.rgb
#endif
#ifndef LOOGA_FOLIAGE_EMISSION
#define LOOGA_FOLIAGE_EMISSION(surface, input, bakedGI) half3(0.0h, 0.0h, 0.0h)
#endif
// With the wind skeleton (_LOOGA_WIND_SKELETON), the vertex finds its skeleton element through UV channel 1.
#if defined(_LOOGA_WIND_SKELETON) && !defined(LOOGA_FOLIAGE_SPEEDTREE) && !defined(LOOGA_FOLIAGE_DEFORM)
#define LOOGA_FOLIAGE_SKELETON 1
#define LOOGA_FOLIAGE_DEFORM(input, previous) \
    VegetationSkeletonDeform(input.positionOS.xyz, input.staticLightmapUV, previous)
#endif
#ifndef LOOGA_FOLIAGE_DEFORM
#define LOOGA_FOLIAGE_DEFORM(input, previous) \
    VegetationDeform(input.positionOS.xyz, LOOGA_FOLIAGE_WIND_MASK(input.color, input.positionOS.xyz), previous)
#endif
// LOOGA_FOLIAGE_SPEEDTREE: the meshes store SpeedTree wind and LOD data in four float4 UV sets and have no lightmap UVs.
#if defined(LOOGA_FOLIAGE_SPEEDTREE)
#define LOOGA_FOLIAGE_STATIC_LIGHTMAP_UV(input) float2(0.0, 0.0)
#define LOOGA_FOLIAGE_DYNAMIC_LIGHTMAP_UV(input) float2(0.0, 0.0)
#else
#define LOOGA_FOLIAGE_STATIC_LIGHTMAP_UV(input) input.staticLightmapUV
#define LOOGA_FOLIAGE_DYNAMIC_LIGHTMAP_UV(input) input.dynamicLightmapUV
#endif

struct FoliageAttributes
{
    UNITY_VERTEX_INPUT_INSTANCE_ID
    float4 positionOS   : POSITION;
    float3 normalOS     : NORMAL;
    float4 tangentOS    : TANGENT;
#if defined(LOOGA_FOLIAGE_SPEEDTREE)
    float4 uv           : TEXCOORD0;
    float4 texcoord1    : TEXCOORD1;
    float4 texcoord2    : TEXCOORD2;
    float4 texcoord3    : TEXCOORD3;
#else
    float2 uv           : TEXCOORD0;
    float2 staticLightmapUV : TEXCOORD1;
    float2 dynamicLightmapUV : TEXCOORD2;
#if defined(LOOGA_FOLIAGE_CANOPY_DEPTH)
    float3 crownNormalOS : TEXCOORD3; // Baked crown normal times shell weight (LoogaCrownNormalBaker), or zero
#endif
#endif
    float4 color        : COLOR; // Wind masks. Looga layout: RGB stiffness, A leaf phase.
};

struct FoliageVaryings
{
    UNITY_VERTEX_INPUT_INSTANCE_ID
    float4 positionCS   : SV_POSITION;
    float2 uv           : TEXCOORD0;
    float3 normalWS     : TEXCOORD1;
    float4 tangentWS    : TEXCOORD3;
    float3 positionWS   : TEXCOORD4;
    float  windGust     : TEXCOORD5; // Gust front strength for LOOGA_FOLIAGE_GUST_TINT
    DECLARE_LIGHTMAP_OR_SH(staticLightmapUV, vertexSH, 6);
    float2 dynamicLightmapUV : TEXCOORD7;
    float4 probeOcclusion : TEXCOORD8;
#if defined(LOOGA_FOLIAGE_VERTEX_COLOR)
    float4 vertexColor  : TEXCOORD9;
#endif
#if defined(LOOGA_FOLIAGE_CANOPY_DEPTH)
    float  canopyDepth  : TEXCOORD10; // Sky visibility in the crown: 0 core, 1 outer shell
    float3 crownNormalWS : TEXCOORD11; // Outward crown direction. The length is the shell weight.
#endif
#if defined(LOOGA_FOLIAGE_GRADE)
    nointerpolation float gradeShade : TEXCOORD12; // Region grade shade, or -1 for none
#endif
#if defined(LOOGA_FOLIAGE_LEAF_VARIATION)
    float2 leafVariation : TEXCOORD13; // Clump noise from -1 to 1: X value and saturation, Y hue
#endif
#if defined(LOOGA_FOLIAGE_COLOR_VARIATION)
    float3 colorVariation : TEXCOORD14; // Hue, saturation and value offsets
#endif
};

struct AttributesProfile
{
    UNITY_VERTEX_INPUT_INSTANCE_ID
    float4 positionOS : POSITION;
#if defined(LOOGA_FOLIAGE_SPEEDTREE)
    float3 normalOS : NORMAL;
    float4 uv : TEXCOORD0;
    float4 texcoord1 : TEXCOORD1;
    float4 texcoord2 : TEXCOORD2;
    float4 texcoord3 : TEXCOORD3;
#else
    float2 uv : TEXCOORD0;
#if defined(LOOGA_FOLIAGE_SKELETON)
    float2 staticLightmapUV : TEXCOORD1; // Wind skeleton element (VegetationDeformation.hlsl)
#endif
#endif
    float4 color : COLOR;
};

struct VaryingsProfile
{
    UNITY_VERTEX_INPUT_INSTANCE_ID
    float4 positionCS : SV_POSITION;
    float2 uv : TEXCOORD0;
    float3 positionWS : TEXCOORD1;
#if defined(LOOGA_FOLIAGE_GRADE)
    nointerpolation float gradeShade : TEXCOORD2; // Region grade shade, or -1 for none
#endif
};

#if defined(UNITY_DOTS_INSTANCING_ENABLED) && !defined(LOOGA_FOLIAGE_DOTS_DECLARED) && \
    (defined(LOOGA_FOLIAGE_CANOPY_DEPTH) || defined(LOOGA_FOLIAGE_GRADE))
// Looga Instancing sets the crown of each tree part from its submesh bounds, and writes the placement data of
// InstanceSet placements (LoogaInstanceAppearance = Data) that the region grade reads. Other renderers use the
// material values.
UNITY_DOTS_INSTANCING_START(MaterialPropertyMetadata)
#if defined(LOOGA_FOLIAGE_CANOPY_DEPTH)
    UNITY_DOTS_INSTANCED_PROP(float4, _CanopyCrown)
    UNITY_DOTS_INSTANCED_PROP(float4, _CanopyCrownSize)
#endif
#if defined(LOOGA_FOLIAGE_GRADE)
    UNITY_DOTS_INSTANCED_PROP(float4, _LoogaInstanceData)
#endif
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
#if defined(LOOGA_FOLIAGE_GRADE)
// The wind (VegetationDeformation.hlsl, included before this file) keeps the material value: InstanceSet data X is 0.
#define _LoogaInstanceData UNITY_ACCESS_DOTS_INSTANCED_PROP_WITH_DEFAULT(float4, _LoogaInstanceData)
#endif
#endif

#if defined(LOOGA_FOLIAGE_GRADE)
#include "VegetationGrade.hlsl"

// Returns the region grade shade of this plant, or -1. Looga Instancing placement data (_LoogaInstanceData Y group
// plus random, ZW root XZ) keeps all parts of a plant on one shade. Other renderers use the object pivot.
float LoogaFoliageGradeShadeAt(float4 data, float3 pivotWS)
{
    if (_RegionGrade < 0.5) return -1;
    if (data.y > 0) return VegetationGradeShade(data.zw, data.y);
    return VegetationGradeShade(pivotWS.xz, VegetationGradeHash(pivotWS));
}

float LoogaFoliageGradeShade()
{
    return LoogaFoliageGradeShadeAt(_LoogaInstanceData, TransformObjectToWorld(float3(0, 0, 0)));
}
#endif

#if defined(LOOGA_FOLIAGE_CANOPY_DEPTH)
#ifndef LOOGA_FOLIAGE_CANOPY_VERTEX_DEPTH
#define LOOGA_FOLIAGE_CANOPY_VERTEX_DEPTH(color) dot(color, float4(_CanopyShape.w < 0.5, \
    abs(_CanopyShape.w - 1.0) < 0.5, abs(_CanopyShape.w - 2.0) < 0.5, _CanopyShape.w > 2.5))
#endif

// Returns the sky visibility of a vertex in the crown: 0 in the core, 1 on the outer shell.
// _CanopyDepth.w selects the source. 0: the rest position in an ellipsoid crown. _CanopyCrown xyz is the center and
// w the horizontal radius, _CanopyCrownSize.x the vertical radius, all in object space. The depth rises from 0 at
// the core size (_CanopyShape.x, a fraction of the radius) to 1 on the shell. The underside shade (_CanopyShape.y)
// darkens the lower half, because the upper leaves cover it from the sky.
// 1: the vertex color (default: the _CanopyShape.w channel, 0 to 3).
float LoogaFoliageCanopyDepth(float4 color, float3 positionOS)
{
    if (_CanopyDepth.w > 0.5)
    {
        return saturate(LOOGA_FOLIAGE_CANOPY_VERTEX_DEPTH(color));
    }
    float3 radii = max(float3(_CanopyCrown.w, _CanopyCrownSize.x, _CanopyCrown.w), 0.001);
    float3 offset = (positionOS - _CanopyCrown.xyz) / radii;
    float core = saturate(_CanopyShape.x);
    float radial = saturate((length(offset) - core) / max(1.0 - core, 0.001));
    float height = saturate(offset.y * 0.5 + 0.5);
    return radial * lerp(1.0, height, saturate(_CanopyShape.y));
}

// Returns the outward direction of the crown at a rest position, in world space.
// With _CrownNormalsBaked, the mesh UV channel 3 holds the crown normal (LoogaCrownNormalBaker). It follows the real
// crown shape and holds the shell weight in its length. Otherwise the direction points away from the base of the crown
// ellipsoid (the center lowered by the half height), so the leaves lean toward the sky and the sun. The shell weight
// still comes from the center.
// The length is the shell weight: 0 in the inner third of the crown, 1 near the shell.
// Near the center the outward direction changes quickly between leaves, so inner leaves keep their own normals.
// worldToObject: the inverse object matrix, which takes the normals to world space (as TransformObjectToWorldNormal).
float3 LoogaFoliageCrownNormalAt(float3 positionOS, float3 bakedOS, float3x3 worldToObject)
{
    float3 normalWS;
    if (_CrownNormalsBaked > 0.5)
    {
        float baked = length(bakedOS);
        normalWS = baked > 0.001 ? SafeNormalize(mul(bakedOS, worldToObject)) * saturate(baked) : 0;
    }
    else
    {
        float3 radii = max(float3(_CanopyCrown.w, _CanopyCrownSize.x, _CanopyCrown.w), 0.001);
        float3 offset = (positionOS - _CanopyCrown.xyz) / radii;
        float shell = smoothstep(0.35, 0.85, length(offset));
        float3 direction = offset + float3(0.0, 1.0, 0.0);
        normalWS = SafeNormalize(mul(direction / radii, worldToObject)) * shell;
    }
    return normalWS;
}

float3 LoogaFoliageCrownNormalWS(float3 positionOS, float3 bakedOS)
{
    return LoogaFoliageCrownNormalAt(positionOS, bakedOS, (float3x3)GetWorldToObjectMatrix());
}
#endif

#if defined(LOOGA_FOLIAGE_LEAF_VARIATION)
#include "Packages/com.unity.render-pipelines.core/ShaderLibrary/Color.hlsl"

float LoogaFoliageLeafHash(float3 cell)
{
    cell = frac(cell * 0.1031);
    cell += dot(cell, cell.yzx + 33.33);
    return frac((cell.x + cell.y) * cell.z);
}

// Smooth value noise from 0 to 1.
float LoogaFoliageLeafNoise(float3 position)
{
    float3 cell = floor(position);
    float3 f = position - cell;
    f = f * f * (3.0 - 2.0 * f);
    return lerp(lerp(lerp(LoogaFoliageLeafHash(cell), LoogaFoliageLeafHash(cell + float3(1, 0, 0)), f.x),
                     lerp(LoogaFoliageLeafHash(cell + float3(0, 1, 0)), LoogaFoliageLeafHash(cell + float3(1, 1, 0)), f.x),
                     f.y),
                lerp(lerp(LoogaFoliageLeafHash(cell + float3(0, 0, 1)), LoogaFoliageLeafHash(cell + float3(1, 0, 1)), f.x),
                     lerp(LoogaFoliageLeafHash(cell + float3(0, 1, 1)), LoogaFoliageLeafHash(cell + 1.0), f.x), f.y),
                f.z);
}

// Two clump noise values from -1 to 1 at a rest position, so the wind does not move the pattern. The plant pivot
// (world position of the object origin) offsets the pattern, so copies of one prefab differ.
float2 LoogaFoliageLeafVariationAt(float3 positionOS, float3 pivot)
{
    float3 p = positionOS / max(_LeafVariation.w, 0.1) + frac(pivot * 0.01731) * 97.0;
    float value = LoogaFoliageLeafNoise(p) * 0.65 + LoogaFoliageLeafNoise(p * 2.7 + 17.3) * 0.35;
    float hue = LoogaFoliageLeafNoise(p * 0.8 + 43.1) * 0.65 + LoogaFoliageLeafNoise(p * 2.3 + 71.9) * 0.35;
    // The sum of two octaves rarely reaches its ends, so the range is stretched.
    return clamp(float2(value, hue) * 3.0 - 1.5, -1.0, 1.0);
}

float2 LoogaFoliageLeafVariation(float3 positionOS)
{
    return LoogaFoliageLeafVariationAt(positionOS, TransformObjectToWorld(float3(0, 0, 0)));
}

// Moves a linear leaf color by the clump noise: value and saturation by X, hue by Y.
half3 LoogaFoliageVaryLeaf(half3 albedo, float2 variation)
{
    if (all(_LeafVariation.xyz == 0.0)) return albedo;
    float3 hsv = RgbToHsv(LinearToSRGB(saturate((float3)albedo)));
    hsv.x = frac(hsv.x + _LeafVariation.x / 360.0 * variation.y);
    hsv.y = saturate(hsv.y * (1.0 + _LeafVariation.y * (0.6 * variation.y - 0.4 * variation.x)));
    hsv.z = saturate(hsv.z * (1.0 + _LeafVariation.z * variation.x));
    return (half3)SRGBToLinear(HsvToRgb(hsv));
}
#endif

// Material values that the shared passes light. The surface function fills every field.
struct LoogaFoliageSurface
{
    half3 albedo;
    half3 normalTS;
    half metallic;
    half3 specularF0;
    half occlusion;
    half smoothness;
    half transmission; // Backlight strength: 0 = solid, larger = more light through the surface
};

FoliageVaryings LoogaFoliageVertex(FoliageAttributes input)
{
    UNITY_SETUP_INSTANCE_ID(input);
    FoliageVaryings output = (FoliageVaryings)0;
    UNITY_TRANSFER_INSTANCE_ID(input, output);
#if defined(LOOGA_FOLIAGE_CANOPY_DEPTH)
    // The rest position keeps the crown depth stable while the wind moves the leaves.
    output.canopyDepth = LoogaFoliageCanopyDepth(input.color, input.positionOS.xyz);
#if defined(LOOGA_FOLIAGE_SPEEDTREE)
    output.crownNormalWS = LoogaFoliageCrownNormalWS(input.positionOS.xyz, float3(0, 0, 0));
#else
    output.crownNormalWS = LoogaFoliageCrownNormalWS(input.positionOS.xyz, input.crownNormalOS);
#endif
#endif
#if defined(LOOGA_FOLIAGE_LEAF_VARIATION)
    output.leafVariation = LoogaFoliageLeafVariation(input.positionOS.xyz);
#endif
#if defined(LOOGA_FOLIAGE_SKELETON)
    // The skeleton also turns the normal and the tangent.
    float3 skeletonTangent = input.tangentOS.xyz;
    VegetationSkeletonDeformFrame(input.positionOS.xyz, input.normalOS, skeletonTangent, input.staticLightmapUV);
    input.tangentOS.xyz = skeletonTangent;
#else
    input.positionOS.xyz = LOOGA_FOLIAGE_DEFORM(input, false);
#endif
    output.positionWS = TransformObjectToWorld(input.positionOS.xyz);
#if defined(LOOGA_FOLIAGE_VERTEX_COLOR)
    output.vertexColor = input.color;
#endif
#if defined(LOOGA_FOLIAGE_GUST_TINT)
    output.windGust = VegetationPivotGust();
#endif
#if defined(LOOGA_FOLIAGE_GRADE)
    output.gradeShade = LoogaFoliageGradeShade();
#endif
#if defined(LOOGA_FOLIAGE_COLOR_VARIATION)
    output.colorVariation = LoogaFoliageColorVariation(output.positionWS);
#endif

    VertexPositionInputs vertexInput = GetVertexPositionInputs(input.positionOS.xyz);
    VertexNormalInputs normalInput = GetVertexNormalInputs(input.normalOS, input.tangentOS);

    output.positionCS = vertexInput.positionCS;
    output.uv = input.uv.xy;
    output.normalWS = normalInput.normalWS;
    output.tangentWS = float4(normalInput.tangentWS, input.tangentOS.w);
    OUTPUT_LIGHTMAP_UV(LOOGA_FOLIAGE_STATIC_LIGHTMAP_UV(input), unity_LightmapST, output.staticLightmapUV);
#if defined(DYNAMICLIGHTMAP_ON)
    output.dynamicLightmapUV = LOOGA_FOLIAGE_DYNAMIC_LIGHTMAP_UV(input) * unity_DynamicLightmapST.xy +
        unity_DynamicLightmapST.zw;
#else
    output.dynamicLightmapUV = 0.0;
#endif
    OUTPUT_SH4(output.positionWS, output.normalWS.xyz, GetWorldSpaceNormalizeViewDir(output.positionWS), output.vertexSH, output.probeOcclusion);
    return output;
}

#include "VegetationCovering.hlsl"

// Blends the covering layers of the Vegetation Covering Field into the surface. The passes call it after the surface
// function and before the normal leaves tangent space. Only the visible side of a leaf can be covered.
void LoogaFoliageCover(inout LoogaFoliageSurface surface, FoliageVaryings input, bool isFrontFace)
{
#if defined(_LOOGA_COVERING)
    half3 faceNormalWS = normalize(input.normalWS) * (isFrontFace ? 1.0h : -1.0h);
#if defined(LOOGA_FOLIAGE_GRADE)
    float gradeShade = input.gradeShade;
#else
    float gradeShade = -1;
#endif
    VegetationCoverApply(surface.albedo, surface.normalTS, surface.metallic, surface.occlusion, surface.smoothness,
        surface.transmission, input.positionWS, faceNormalWS, input.uv, gradeShade);
#endif
}

// Canopy depth shading. The outer leaves of a crown cover the inner leaves from the sky.
// _CanopyDepth: x amount (0 = off), y unused, z core transmission.
// The depth darkens only the indirect light. The shadows of the crown already darken the direct light, so a second
// direct darkening would remove the sun and the transmission twice and leave only the sky light in the crown.
// The transmission fades to the core transmission in the core.
void LoogaFoliageCanopyShade(inout LoogaFoliageSurface surface, FoliageVaryings input)
{
#if defined(LOOGA_FOLIAGE_CANOPY_DEPTH)
    half depth = saturate(input.canopyDepth);
    half amount = saturate(_CanopyDepth.x);
    surface.occlusion *= lerp(1.0h, depth, amount);
    surface.transmission *= lerp(1.0h, lerp(saturate(_CanopyDepth.z), 1.0h, depth), amount);
#endif
}

// Converts the surface normal to world space. Back faces flip when Backface Normals is Flip.
half3 LoogaFoliageNormalWS(FoliageVaryings input, half3 normalTS, bool isFrontFace)
{
    half sign = input.tangentWS.w * LOOGA_FOLIAGE_ODD_NEGATIVE_SCALE;
    half3 bitangentWS = cross(input.normalWS, input.tangentWS.xyz) * sign;
    half3 normalWS = TransformTangentToWorld(normalTS, half3x3(input.tangentWS.xyz, bitangentWS, input.normalWS));
    normalWS = NormalizeNormalPerPixel(normalWS);
    return (!isFrontFace && _BackfaceNormalMode > 0.5) ? -normalWS : normalWS;
}

// Returns the normal of the leaf face that the camera sees, with the normal map and without crown normals. The thin
// leaf transmission needs the true side of the leaf, whatever the Backface Normals mode.
half3 LoogaFoliageVisibleNormalWS(FoliageVaryings input, half3 normalTS, bool isFrontFace)
{
    half sign = input.tangentWS.w * LOOGA_FOLIAGE_ODD_NEGATIVE_SCALE;
    half3 bitangentWS = cross(input.normalWS, input.tangentWS.xyz) * sign;
    half3 normalWS = TransformTangentToWorld(normalTS, half3x3(input.tangentWS.xyz, bitangentWS, input.normalWS));
    normalWS = NormalizeNormalPerPixel(normalWS);
    return isFrontFace ? normalWS : -normalWS;
}

// Crown normals. _CrownNormals blends the leaf normal toward the outward direction of the crown ellipsoid.
// Parallel leaf cards then shade as one rounded crown. A broad highlight replaces the flat sheen of the cards.
// 0 keeps the leaf normals. 1 gives the crown direction only on the crown shell. The shell weight fades it inward.
// A leaf normal that points into the crown can cancel the crown direction in the blend. The small extra share of the
// crown direction keeps the result stable. Otherwise the short normal shades as a dark speck.
half3 LoogaFoliageCrownNormal(half3 normalWS, FoliageVaryings input)
{
#if defined(LOOGA_FOLIAGE_CANOPY_DEPTH)
    half amount = saturate(_CrownNormals) * saturate(length(input.crownNormalWS));
    if (amount > 0.001h)
    {
        half3 crownNormalWS = SafeNormalize(input.crownNormalWS);
        normalWS = SafeNormalize(lerp(normalWS, crownNormalWS, amount) + crownNormalWS * (0.05h * amount));
    }
#endif
    return normalWS;
}
#endif
