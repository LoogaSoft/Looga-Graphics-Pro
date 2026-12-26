// The virtual geometry material of the Looga foliage shaders: the G-buffer values of one virtual geometry pixel
// (LoogaFoliageVgShade). The resolve pixel pass (LoogaFoliageVgResolvePass.hlsl) and the compute shading of a bin
// (LoogaFoliageVgShadeKernel.hlsl) use it. Include it after #define LOOGA_FOLIAGE_VG_RESOLVE 1 and the foliage input file.
//
// For each virtual geometry pixel it rebuilds the values that LoogaFoliageVertex gives a mesh pixel and runs the body of
// the G-buffer pass (LoogaFoliageGBuffer). The vertex values (canopy depth, crown direction, leaf variation, color
// variation) are computed at the three corners and interpolated as the mesh path does. Differences from the mesh path:
// - The tangent frame comes from the triangle (VgResolveTriangleTangent; virtual geometry stores no tangents).
// - Probes sample per pixel, and there are no lightmaps and no LOD cross-fade.
// - The canopy crown is the material value: virtual geometry has no per-part crown of Looga Instancing (Looga Instancing
//   keeps materials that need it on meshes).
// - The per-instance data (_LoogaInstanceData of the region grade) is the instance custom data (VgInstance.CustomData).
// - The per-instance effector values (LOOGA_FOLIAGE_EFFECTORS) come from the property block of the instance
//   (VgScene.SetInstanceProperties) instead of DOTS instancing.
// - No wind: Looga Instancing keeps deforming prototypes on meshes.
// - The ground blend (LoogaFoliageGround) measures the root height from the pivot of the virtual geometry instance.
// - A thin leaf writes the GBuffer1 G mark instead of the SSSSProfile marker (LoogaFoliageGBuffer.hlsl).
// - A voxel brick pixel (VgResolveIsBrick) is one voxel: its corner values are the voxel values, its normal the leaf
//   axis toward the viewer, and its direct light takes the normal spread of the voxel (the step 2 voxel rule: the
//   aligned share of the leaves takes the light of the axis, the rest the mean light of two-sided leaves in all
//   directions, (1 + V.L) / 4; the deferred pass lights the axis, so the albedo of the direct light takes the ratio).
//   A closed one-sided surface (LOOGA_FOLIAGE_VG_CLOSED_SURFACE, bark) shows only its faces toward the viewer: the rest
//   takes the mean light of a Lambert sphere at the phase angle a between V and L, 2 / (3 pi) (sin a + (pi - a) cos a).
#ifndef LOOGA_FOLIAGE_VG_SHADE_INCLUDED
#define LOOGA_FOLIAGE_VG_SHADE_INCLUDED

#define LOOGA_DISABLE_MODEL_REFLECTIONS 1
#define LOOGA_DYNAMIC_MATERIAL_OPTIONS 1
#include "Packages/com.loogasoft.loogagraphicspro/Includes/LoogaLightingHelpers.hlsl"
#include "LoogaFoliageGBuffer.hlsl"
#include "Packages/com.loogasoft.loogagraphicspro/VirtualGeometry/Rendering/ShaderLibrary/LoogaVgResolve.hlsl"

// The values that LoogaFoliageVertex gives one corner of the triangle.
struct LoogaFoliageVgCorner
{
    float canopyDepth;
    float3 crownNormalWS;
    float2 leafVariation;
    float3 colorVariation;
    float4 color;
};

// True when the material reads baked crown normals (UV3).
bool LoogaFoliageVgReadsCrown()
{
#if defined(LOOGA_FOLIAGE_CANOPY_DEPTH)
    return _CrownNormals > 0.0 && _CrownNormalsBaked > 0.5;
#else
    return false;
#endif
}

// Call it before VgLoadResolvePixel: the vertex channels of the foliage shaders.
void LoogaFoliageVgSelectChannels()
{
    VgResolveChannels = VG_CHANNEL_BIT(VG_CHANNEL_NORMAL) | VG_CHANNEL_BIT(VG_CHANNEL_COLOR) |
        VG_CHANNEL_BIT(VG_CHANNEL_UV0) | (LoogaFoliageVgReadsCrown() ? VG_CHANNEL_BIT(VG_CHANNEL_UV3) : 0u);
}

LoogaFoliageVgCorner LoogaFoliageVgLoadCorner(VgResolvePixel p, float3 positionOS, float3 positionWS, float3 pivotWS,
    float4 color, float3 crownOS)
{
    LoogaFoliageVgCorner corner = (LoogaFoliageVgCorner)0;
    corner.color = color;
#if defined(LOOGA_FOLIAGE_CANOPY_DEPTH)
    corner.canopyDepth = LoogaFoliageCanopyDepth(corner.color, positionOS);
    // The crown direction only counts with crown normals (LoogaFoliageCrownNormal).
    UNITY_BRANCH if (_CrownNormals > 0.0)
    {
        float3 bakedOS = _CrownNormalsBaked > 0.5 ? crownOS : float3(0.0, 0.0, 0.0);
        corner.crownNormalWS = LoogaFoliageCrownNormalAt(positionOS, bakedOS, (float3x3)p.instance.worldToObject);
    }
#endif
#if defined(LOOGA_FOLIAGE_LEAF_VARIATION)
    // The values only count with a leaf variation or a hue spread.
    [branch]
    if (any(_LeafVariation.xyz != 0.0) || _HueShift.w != 0.0)
    {
        corner.leafVariation = LoogaFoliageLeafVariationAt(positionOS, pivotWS);
    }
#endif
#if defined(LOOGA_FOLIAGE_COLOR_VARIATION)
    corner.colorVariation = LoogaFoliageColorVariation(positionWS);
#endif
    return corner;
}

// A triangle under this size in pixels takes the corner values of its nearest corner. The corner values (canopy depth,
// crown direction, leaf and color variation) change little over so few pixels, and they cost three noise lookups.
#define LOOGA_FOLIAGE_SMALL_TRIANGLE 8.0

// True when one pixel step changes a weight by more than 1 / size: the triangle is smaller than that in one direction.
bool LoogaFoliageVgIsSmall(VgResolvePixel p)
{
    float3 change = abs(p.weightsDx) + abs(p.weightsDy);
    return max(change.x, max(change.y, change.z)) * LOOGA_FOLIAGE_SMALL_TRIANGLE > 1.0;
}

// The G-buffer values of one virtual geometry pixel (VgLoadResolvePixel returned true). pixel: the pixel center.
LoogaGBufferOutput LoogaFoliageVgShade(VgResolvePixel p, float2 pixel)
{
#if defined(LOOGA_FOLIAGE_EFFECTORS)
    LoogaFoliageLoadVgEffectors(p.instanceSlot, p.materialSlot);
#endif
    float depth = p.depth;
    VgAttribute uv = VgResolveInput(p, VG_CHANNEL_UV0);
    VgAttribute normal = VgResolveNormal(p);
    float3 pivotWS = p.instance.objectToWorld._m03_m13_m23;

    // The values of the three corners, interpolated as the mesh varyings.
    // A brick pixel has one voxel as all three corners (weights 1, 0, 0): its corner values are computed once.
    // So are those of the nearest corner of a small triangle.
    bool oneCorner = VgResolveIsBrick(p) || LoogaFoliageVgIsSmall(p);
    float3 firstOS = p.cornerOS0;
    float3 firstWS = p.cornerWS0;
    float4 firstColor = p.inputs.color.corner0;
    float3 firstCrown = p.inputs.uv3.corner0.xyz;
    if (oneCorner && p.weights.y > p.weights.x && p.weights.y >= p.weights.z)
    {
        firstOS = p.cornerOS1;
        firstWS = p.cornerWS1;
        firstColor = p.inputs.color.corner1;
        firstCrown = p.inputs.uv3.corner1.xyz;
    }
    else if (oneCorner && p.weights.z > p.weights.x)
    {
        firstOS = p.cornerOS2;
        firstWS = p.cornerWS2;
        firstColor = p.inputs.color.corner2;
        firstCrown = p.inputs.uv3.corner2.xyz;
    }
    LoogaFoliageVgCorner c0 = LoogaFoliageVgLoadCorner(p, firstOS, firstWS, pivotWS, firstColor, firstCrown);
    LoogaFoliageVgCorner c1 = c0;
    LoogaFoliageVgCorner c2 = c0;
    [branch]
    if (!oneCorner)
    {
        c1 = LoogaFoliageVgLoadCorner(p, p.cornerOS1, p.cornerWS1, pivotWS, p.inputs.color.corner1,
            p.inputs.uv3.corner1.xyz);
        c2 = LoogaFoliageVgLoadCorner(p, p.cornerOS2, p.cornerWS2, pivotWS, p.inputs.color.corner2,
            p.inputs.uv3.corner2.xyz);
    }
    float3 w = p.weights;

    FoliageVaryings input = (FoliageVaryings)0;
    input.positionCS = float4(pixel.xy, depth, 1.0);
    input.positionWS = p.positionWS;
    input.uv = uv.value.xy;
    input.normalWS = normal.value.xyz;
    input.tangentWS = VgResolveTriangleTangent(p, input.normalWS);
#if defined(LOOGA_FOLIAGE_VERTEX_COLOR)
    input.vertexColor = c0.color * w.x + c1.color * w.y + c2.color * w.z;
#endif
#if defined(LOOGA_FOLIAGE_CANOPY_DEPTH)
    input.canopyDepth = c0.canopyDepth * w.x + c1.canopyDepth * w.y + c2.canopyDepth * w.z;
    input.crownNormalWS = c0.crownNormalWS * w.x + c1.crownNormalWS * w.y + c2.crownNormalWS * w.z;
#endif
#if defined(LOOGA_FOLIAGE_GRADE)
    input.gradeShade = LoogaFoliageGradeShadeAt(VgResolveCustomData(p), pivotWS);
#endif
#if defined(LOOGA_FOLIAGE_LEAF_VARIATION)
    input.leafVariation = c0.leafVariation * w.x + c1.leafVariation * w.y + c2.leafVariation * w.z;
#endif
#if defined(LOOGA_FOLIAGE_COLOR_VARIATION)
    input.colorVariation = c0.colorVariation * w.x + c1.colorVariation * w.y + c2.colorVariation * w.z;
#endif
    OUTPUT_SH4(p.positionWS, input.normalWS, GetWorldSpaceNormalizeViewDir(p.positionWS), input.vertexSH,
        input.probeOcclusion);

    // The pixel steps that replace the screen derivatives of the mesh pass.
    LoogaFoliageUvDx = uv.dx.xy;
    LoogaFoliageUvDy = uv.dy.xy;
    // As LoogaSpecularAntiAliasRoughness: the change of the normalized vertex normal over one pixel step.
    float3 unitNormal = normalize(normal.value.xyz);
    float3 normalDx = normalize(normal.value.xyz + normal.dx.xyz) - unitNormal;
    float3 normalDy = normalize(normal.value.xyz + normal.dy.xyz) - unitNormal;
    LoogaFoliageNormalVariance = dot(normalDx, normalDx) + dot(normalDy, normalDy);
    VgVoxel voxel = VgResolveVoxel(p);
    if (VgResolveIsBrick(p))
    {
        // Leaves in many directions widen the specular lobe as a rough surface.
        LoogaFoliageNormalVariance = max(LoogaFoliageNormalVariance, 1.0 - voxel.agreement);
    }

#if defined(LOOGA_FOLIAGE_RVT_GROUND)
    LoogaFoliageGroundPivotY = pivotWS.y;
#endif
    LoogaGBufferOutput output = LoogaFoliageGBuffer(input, VgResolveFrontFace(p));
    if (VgResolveIsBrick(p))
    {
        // Normal spread of the voxel (header): the direct light of the axis, scaled to the light of the leaf spread.
        float3 viewWS = GetWorldSpaceNormalizeViewDir(p.positionWS);
        float3 lightWS = _MainLightPosition.xyz;
        half aligned = (half)voxel.agreement;
        half axisLight = (half)saturate(dot(unitNormal, lightWS));
        float phaseCosine = clamp(dot(viewWS, lightWS), -1.0, 1.0);
#if defined(LOOGA_FOLIAGE_VG_CLOSED_SURFACE)
        float phase = acos(phaseCosine);
        half allLight = (half)(2.0 / (3.0 * PI) * (sin(phase) + (PI - phase) * phaseCosine));
#else
        half allLight = (half)(0.25 * (1.0 + phaseCosine));
#endif
        half spreadLight = aligned * axisLight + (1.0h - aligned) * allLight;
        // The margin: with both lights 0, the rounding can make spreadLight a little negative, and the ratio then took all color.
        output.GBuffer0.rgb *= axisLight > max(spreadLight, 1e-3h) ? spreadLight / axisLight : 1.0h;
    }
    return output;
}

#endif
