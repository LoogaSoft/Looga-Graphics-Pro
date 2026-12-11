// Virtual geometry resolve of the Looga foliage shaders: their "VgResolve" pass (contract: LoogaVgResolve.hlsl).
// Include it with #include_with_pragmas inside the pass, after #define LOOGA_FOLIAGE_VG_RESOLVE 1 and the foliage input
// file. No include guard: pragmas must stay outside preprocessor conditions.
//
// For each virtual geometry pixel it rebuilds the values that LoogaFoliageVertex gives a mesh pixel and runs the body of
// the G-buffer pass (LoogaFoliageGBuffer). The vertex values (canopy depth, crown direction, leaf variation, color
// variation) are computed at the three corners and interpolated as the mesh path does. Differences from the mesh path:
// - The tangent frame comes from the triangle (VgResolveTriangleTangent; virtual geometry stores no tangents).
// - Probes sample per pixel, and there are no lightmaps and no LOD cross-fade.
// - The canopy crown is the material value: virtual geometry has no per-part crown of Looga Instancing (Looga Instancing
//   keeps materials that need it on meshes).
// - The per-instance data (_LoogaInstanceData of the region grade) is the instance custom data (VgInstance.CustomData).
// - No wind: Looga Instancing keeps deforming prototypes on meshes.
// - The ground blend (LoogaFoliageGround) measures the root height from the pivot of the virtual geometry instance.
// - A thin leaf writes the GBuffer1 G mark instead of the SSSSProfile marker (LoogaFoliageGBuffer.hlsl).
// - A voxel brick pixel (VgResolveIsBrick) is one voxel: its corner values are the voxel values, its normal the leaf
//   axis toward the viewer, and its direct light takes the normal spread of the voxel (the step 2 voxel rule: the
//   aligned share of the leaves takes the light of the axis, the rest the mean light of two-sided leaves in all
//   directions, (1 + V.L) / 4; the deferred pass lights the axis, so the albedo of the direct light takes the ratio).
//   A closed one-sided surface (LOOGA_FOLIAGE_VG_CLOSED_SURFACE, bark) shows only its faces toward the viewer: the rest
//   takes the mean light of a Lambert sphere at the phase angle a between V and L, 2 / (3 pi) (sin a + (pi - a) cos a).
#pragma target 4.5
#pragma vertex VgResolveVertex
#pragma fragment LoogaFoliageVgResolveFragment
#pragma shader_feature_local_fragment _USE_BACKLIGHTING
#pragma shader_feature_local_fragment _MASKMAP
#pragma shader_feature_local_fragment _ _LOOGA_COVERING
#pragma dynamic_branch_local_fragment _ _RECEIVE_SHADOWS_OFF
#pragma dynamic_branch_local_fragment _ _SPECULARHIGHLIGHTS_OFF
#pragma dynamic_branch_local_fragment _ _ENVIRONMENTREFLECTIONS_OFF
#pragma multi_compile_fragment _ _MAIN_LIGHT_SHADOWS _MAIN_LIGHT_SHADOWS_CASCADE _MAIN_LIGHT_SHADOWS_SCREEN
#pragma multi_compile_fragment _ EVALUATE_SH_MIXED EVALUATE_SH_VERTEX
#pragma multi_compile_fragment _ _SCREEN_SPACE_IRRADIANCE
#pragma multi_compile_fragment _ SHADOWS_SHADOWMASK
#pragma multi_compile_fragment _ _RENDER_PASS_ENABLED
#pragma multi_compile_fragment _ _GBUFFER_NORMALS_OCT
#pragma multi_compile_fragment _ _DBUFFER_MRT1 _DBUFFER_MRT2 _DBUFFER_MRT3
#include_with_pragmas "Packages/com.unity.render-pipelines.universal/ShaderLibrary/RenderingLayers.hlsl"
#include_with_pragmas "Packages/com.unity.render-pipelines.universal/ShaderLibrary/ProbeVolumeVariants.hlsl"
#pragma require cubearray
#define LOOGA_DISABLE_MODEL_REFLECTIONS 1
#define LOOGA_DYNAMIC_MATERIAL_OPTIONS 1
#include "Packages/com.loogasoft.loogagraphicspro/Includes/LoogaLightingHelpers.hlsl"
#include "LoogaFoliageGBuffer.hlsl"
#include "Packages/com.loogasoft.loogagraphicspro/VirtualGeometry/Rendering/ShaderLibrary/LoogaVgResolve.hlsl"

#ifndef LOOGA_FOLIAGE_VG_RESOLVE_PASS_INCLUDED
#define LOOGA_FOLIAGE_VG_RESOLVE_PASS_INCLUDED

// The values that LoogaFoliageVertex gives one corner of the triangle.
struct LoogaFoliageVgCorner
{
    float canopyDepth;
    float3 crownNormalWS;
    float2 leafVariation;
    float3 colorVariation;
    float4 color;
};

// A vertex input of one corner, with the rules of VgResolveAttribute (a missing channel gets its default).
float4 LoogaFoliageVgCornerInput(VgResolvePixel p, VgAttributeLayout layout, uint channel, uint local)
{
    float4 value;
    [branch]
    if (p.card != 0u)
    {
        value = VgResolveCardInput(p, channel, local);
    }
    else
    {
        value = layout.found ? VgReadAttribute(p.cluster, layout, local) :
            VgMissingVertexInput(p.meshSlot, p.mesh, p.clusterIndex, channel);
    }
    return value;
}

LoogaFoliageVgCorner LoogaFoliageVgLoadCorner(VgResolvePixel p, uint local, float3 positionWS, float3 pivotWS,
    VgAttributeLayout colorLayout, VgAttributeLayout crownLayout)
{
    LoogaFoliageVgCorner corner = (LoogaFoliageVgCorner)0;
    float3 positionOS = VgResolvePositionOS(p, local);
    corner.color = LoogaFoliageVgCornerInput(p, colorLayout, VG_CHANNEL_COLOR, local);
#if defined(LOOGA_FOLIAGE_CANOPY_DEPTH)
    corner.canopyDepth = LoogaFoliageCanopyDepth(corner.color, positionOS);
    // The crown direction only counts with crown normals (LoogaFoliageCrownNormal).
    UNITY_BRANCH if (_CrownNormals > 0.0)
    {
        float3 bakedOS = _CrownNormalsBaked > 0.5 ?
            LoogaFoliageVgCornerInput(p, crownLayout, VG_CHANNEL_UV3, local).xyz : float3(0.0, 0.0, 0.0);
        corner.crownNormalWS = LoogaFoliageCrownNormalAt(positionOS, bakedOS, (float3x3)p.instance.worldToObject);
    }
#endif
#if defined(LOOGA_FOLIAGE_LEAF_VARIATION)
    corner.leafVariation = LoogaFoliageLeafVariationAt(positionOS, pivotWS);
#endif
#if defined(LOOGA_FOLIAGE_COLOR_VARIATION)
    corner.colorVariation = LoogaFoliageColorVariation(positionWS);
#endif
    return corner;
}

LoogaGBufferOutput LoogaFoliageVgResolveFragment(float4 pixel : SV_POSITION, out float depth : SV_Depth)
{
    VgResolvePixel p;
    if (!VgLoadResolvePixel(pixel.xy, p)) discard;

    depth = p.depth;
    VgAttribute uv = VgResolveAttribute(p, VG_CHANNEL_UV0);
    VgAttribute normal = VgResolveNormal(p);
    float3 pivotWS = p.instance.objectToWorld._m03_m13_m23;

    // The values of the three corners, interpolated as the mesh varyings.
    VgAttributeLayout colorLayout = VgFindVertexInput(p.meshSlot, p.mesh, p.clusterIndex, VG_CHANNEL_COLOR);
    VgAttributeLayout crownLayout = VgFindVertexInput(p.meshSlot, p.mesh, p.clusterIndex, VG_CHANNEL_UV3);
    LoogaFoliageVgCorner c0 = LoogaFoliageVgLoadCorner(p, p.locals.x, p.cornerWS0, pivotWS, colorLayout, crownLayout);
    LoogaFoliageVgCorner c1 = LoogaFoliageVgLoadCorner(p, p.locals.y, p.cornerWS1, pivotWS, colorLayout, crownLayout);
    LoogaFoliageVgCorner c2 = LoogaFoliageVgLoadCorner(p, p.locals.z, p.cornerWS2, pivotWS, colorLayout, crownLayout);
    float3 w = p.weights;

    FoliageVaryings input = (FoliageVaryings)0;
    input.positionCS = float4(pixel.xy, depth, 1.0);
    input.positionWS = p.positionWS;
    input.uv = uv.value.xy;
    input.normalWS = normal.value.xyz;
    input.tangentWS = VgResolveTriangleTangent(p, VG_CHANNEL_UV0, input.normalWS);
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
        output.GBuffer0.rgb *= axisLight > spreadLight ? spreadLight / axisLight : 1.0h;
    }
    return output;
}

#endif
