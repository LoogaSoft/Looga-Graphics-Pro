#ifndef LOOGA_VG_SHADOW_BRICKS_INCLUDED
#define LOOGA_VG_SHADOW_BRICKS_INCLUDED

// Looga virtual geometry: the voxel brick casters of the Looga Shadows views (VgShadowCaster, passes VgShadowBricks and
// VgShadowPagesBricks). Include the URP Core.hlsl, LoogaVgData.hlsl, declare ByteAddressBuffer _VgVisible, (for the
// pages: LoogaShadowPageWrite.hlsl,) then include this file. Looga Shadows sets the view, the caster bias (_ShadowBias)
// and the light direction.
//
// One draw instance for each voxel cluster of the brick list _VgList, a box for each brick slot (up to
// VG_MAX_CLUSTER_BRICKS; slots past the brick count of the cluster collapse). The draw keeps the faces of the brick box
// (VgBrickBox) that face the light (_VgBrickIndexed: hardware culling of an indexed box). Each texel then marches the
// light ray through the brick (VgMarchBrick, LoogaVgBrickMarch.hlsl). The caster depth is the ray entry into the solid
// voxel where it stops, moved along
// the light by the caster bias as VG_SHADOW_ALONG_LIGHT casters (a voxel has no surface normal). The pixel shader
// writes the depth, so the hardware depth bias does not apply: the page pass adds its constant part.
//
// As Unreal Nanite (UE 5.8 NaniteRasterizer.usf ClusterTraceBricks: the ray and the skinning of a brick once, then only
// the DDA per pixel), the vertex function sets up the brick once: the ray start in grid units of the brick (affine, so
// it interpolates), the ray direction, the voxel edge and the occupancy mask. The pixel function loads no record and
// does not repeat the wind placement.

#include "Packages/com.unity.render-pipelines.universal/ShaderLibrary/Shadows.hlsl"
#include "Packages/com.loogasoft.loogagraphicspro/VirtualGeometry/Rendering/ShaderLibrary/LoogaVgVisibility.hlsl"
#include "Packages/com.loogasoft.loogagraphicspro/VirtualGeometry/Rendering/ShaderLibrary/LoogaVgBrickMarch.hlsl"
#include "Packages/com.loogasoft.loogagraphicspro/VirtualGeometry/Rendering/ShaderLibrary/LoogaVgShadowPose.hlsl"

float3 _LightDirection;

// The 12 triangles of a box: 6 faces of 2 triangles, corner index bits x = 1, y = 2, z = 4.
static const uint VgBoxCorners[36] =
{
    0u, 2u, 3u, 0u, 3u, 1u,     // -z
    4u, 5u, 7u, 4u, 7u, 6u,     // +z
    0u, 4u, 6u, 0u, 6u, 2u,     // -x
    1u, 3u, 7u, 1u, 7u, 5u,     // +x
    0u, 1u, 5u, 0u, 5u, 4u,     // -y
    2u, 6u, 7u, 2u, 7u, 3u      // +y
};
static const float3 VgBoxFaceNormals[6] =
{
    float3(0.0, 0.0, -1.0), float3(0.0, 0.0, 1.0), float3(-1.0, 0.0, 0.0), float3(1.0, 0.0, 0.0),
    float3(0.0, -1.0, 0.0), float3(0.0, 1.0, 0.0)
};
#define VG_BOX_VERTICES 36u
// The ray start distance in grid units: more than the 4^3 grid diagonal (6.93), so the start is outside the grid.
#define VG_BRICK_RAY_LEAD 8.0

struct VgShadowBrickVaryings
{
    float4 positionCS : SV_POSITION;
    float3 positionWS : TEXCOORD0;
    // The ray start of the texel in grid units of the brick: the box point moved one voxel edge toward the light.
    float3 gridStart : TEXCOORD1;
    // xyz = the ray direction (away from the light) in grid units of the brick for one world unit, w = the world
    // distance of the ray start ahead of the box point toward the light.
    nointerpolation float4 directionEdge : TEXCOORD2;
    nointerpolation uint2 mask : TEXCOORD3;
    // The shadow dissolve amount of the plant fade (LoogaVgPlantFade.hlsl VgShadowFadeAmount).
    nointerpolation float fade : TEXCOORD4;
};

// 1 = the indexed draw (VgShadowCaster.BrickIndices, VgBrickIndexedArgs): the vertex is a corner of a brick slot
// (brick slot x 8 + corner), shared by the 36 indices of its box, so the vertex function and its wind placement run about
// once for each corner. Hardware culling (Cull Back) draws one side of the box; the ray start outside the grid
// (VG_BRICK_RAY_LEAD) gives either side the same caster depth, so a mirrored instance or a view with the other winding
// needs no special case. 0 = one vertex for each box vertex (36
// for each brick slot) that collapses the faces turned away from the light: the draw of old scripts while a shader
// import and the script reload disagree.
// 2 = the grouped draw (VgExpandBrickGroups): each instance is one group of 8 brick slots of a voxel cluster, _VgBrickGroups
// holds its brick list entry << 4 | group, and the index buffer is the first 8 boxes of the indexed draw.
uint _VgBrickIndexed;
ByteAddressBuffer _VgBrickGroups;
uint _VgBrickGroupCapacity;
// The brick setups of a grouped draw (LoogaVgCull.compute VgStoreBrickSetup): 16 words for each brick slot of each
// group, the box of the brick as the wind placed it once and the ray of the light through it. A slot at or past the
// capacity places its corners here.
ByteAddressBuffer _VgBrickSetups;
uint _VgBrickSetupCapacity;

// The corner of a brick slot from its setup. False for a slot past the brick count of its cluster (nothing drawn).
bool VgLoadBrickSetup(uint record, float3 side, inout VgShadowBrickVaryings output)
{
    uint address = record * 64u;
    uint4 last = _VgBrickSetups.Load4(address + 48u);
    if (last.w == 0u) return false;

    uint4 first = _VgBrickSetups.Load4(address);
    uint4 axes = _VgBrickSetups.Load4(address + 16u);
    uint4 rest = _VgBrickSetups.Load4(address + 32u);
    float3 axisX = float3(f16tof32(axes.x), f16tof32(axes.x >> 16), f16tof32(axes.y));
    float3 axisY = float3(f16tof32(axes.y >> 16), f16tof32(axes.z), f16tof32(axes.z >> 16));
    float3 axisZ = float3(f16tof32(axes.w), f16tof32(axes.w >> 16), f16tof32(rest.x));
    float3 grid = float3(f16tof32(rest.z), f16tof32(rest.z >> 16), f16tof32(rest.w));
    float3 gridExtent = float3(f16tof32(last.x), f16tof32(last.x >> 16), f16tof32(last.y));
    float3 direction = float3(f16tof32(last.y >> 16), f16tof32(last.z), f16tof32(last.z >> 16));
    float3 positionWS = asfloat(first.xyz) + side.x * axisX + side.y * axisY + side.z * axisZ;
    output.positionWS = positionWS;
    output.positionCS = ApplyShadowClamping(TransformWorldToHClip(positionWS));
    output.gridStart = grid + side * gridExtent;
    output.directionEdge = float4(direction, f16tof32(rest.w >> 16));
    output.mask = uint2(first.w, rest.y);
    output.fade = f16tof32(rest.x >> 16);
    return true;
}

VgShadowBrickVaryings VgShadowBrickVertex(uint vertexId, uint instanceId)
{
    VgShadowBrickVaryings output = (VgShadowBrickVaryings)0;
    bool indexed = _VgBrickIndexed != 0u;
    uint brickIndex = indexed ? vertexId / 8u : vertexId / VG_BOX_VERTICES;
    uint boxVertex = vertexId % VG_BOX_VERTICES;
    uint entry = instanceId;
    [branch]
    if (_VgBrickIndexed == 2u)
    {
        // A group past the capacity of the group buffer draws nothing.
        if (instanceId >= _VgBrickGroupCapacity)
        {
            output.positionCS = float4(0.0, 0.0, 0.0, 1.0);
            return output;
        }
        // A slot with a setup of this frame (its group is under the group count, so VgExpandBrickSetups wrote it).
        uint record = instanceId * 8u + brickIndex;
        [branch]
        if (record < _VgBrickSetupCapacity)
        {
            uint setupCorner = vertexId % 8u;
            float3 setupSide = float3(setupCorner & 1u ? 1.0 : -1.0, setupCorner & 2u ? 1.0 : -1.0,
                setupCorner & 4u ? 1.0 : -1.0);
            if (!VgLoadBrickSetup(record, setupSide, output)) output.positionCS = float4(0.0, 0.0, 0.0, 1.0);
            return output;
        }
        uint group = _VgBrickGroups.Load(instanceId * 4u);
        entry = group >> 4;
        brickIndex += (group & 15u) * 8u;
    }
    uint2 visible = _VgVisible.Load2(VgEntryAddress(VgListStart(_VgList) + entry));
    VgClusterRecord cluster = VgLoadCluster(visible.y);
    // Brick slots past the cluster collapse onto one point (nothing drawn), before the instance load: most slots of a
    // cluster are empty.
    [branch]
    if (!VgIsBrick(cluster) || brickIndex >= VgBrickCount(cluster))
    {
        output.positionCS = float4(0.0, 0.0, 0.0, 1.0);
        return output;
    }

    VgInstanceRecord instance = VgLoadInstance(visible.x);
    VgBrick brick = VgLoadBrick(cluster, brickIndex);
    // A brick of a wind instance moves rigidly with its bone.
    float poseShare = VgShadowPoseShare(instance, visible.x);
    [branch]
    if (poseShare > 0.0)
    {
        VgShadowPlaceBrick(VgWindLoadCluster(instance, visible.x, visible.y, 0u), cluster, brick, poseShare, instance);
    }
    uint corner;
    [branch]
    if (indexed)
    {
        corner = vertexId % 8u;
    }
    else
    {
        uint face = boxVertex / 6u;
        float3 faceNormalWS = mul(VgBoxFaceNormals[face], (float3x3)instance.worldToObject);
        // The faces turned away from the light collapse too.
        if (dot(faceNormalWS, _LightDirection) <= 0.0)
        {
            output.positionCS = float4(0.0, 0.0, 0.0, 1.0);
            return output;
        }
        corner = VgBoxCorners[boxVertex];
    }

    float3 center;
    float3 extent;
    VgBrickBox(cluster, brick, center, extent);
    float3 side = float3(corner & 1u ? 1.0 : -1.0, corner & 2u ? 1.0 : -1.0, corner & 4u ? 1.0 : -1.0);
    float3 positionOS = center + extent * side;
    float3 positionWS = mul(instance.objectToWorld, float4(positionOS, 1.0)).xyz;
    output.positionWS = positionWS;
    output.positionCS = ApplyShadowClamping(TransformWorldToHClip(positionWS));
    // The ray starts outside the 4^3 grid on the light side (VG_BRICK_RAY_LEAD grid units back along the light from the
    // box point) and the march clips it to the grid: a face turned away from the light finds the same first voxel as the
    // face toward it, so the culling of the box faces (it depends on the view's winding) changes no caster depth.
    // lightOS: one voxel edge along the light in grid units.
    float edge = VgVoxelEdge(cluster);
    float3 lightOS = mul((float3x3)instance.worldToObject, _LightDirection);
    float lead = VG_BRICK_RAY_LEAD / max(length(lightOS), 1e-6);
    output.gridStart = (positionOS - brick.origin) / edge + lightOS * lead;
    output.directionEdge = float4(-lightOS / edge, edge * lead);
    output.mask = brick.mask;
    output.fade = VgShadowFadeAmount(VgLoadInstance(visible.x), visible.x);
    return output;
}

// The clip position of the caster at the distance t on the light ray of a texel, with the caster bias. t is a world distance
// along the light from the ray start (directionEdge.w ahead of the box point).
float4 VgShadowBrickClip(VgShadowBrickVaryings input, float t)
{
    float3 hitWS = input.positionWS + _LightDirection * (input.directionEdge.w - t);
    float3 biased = hitWS + _LightDirection * (_ShadowBias.x + 0.5 * _ShadowBias.y);
    return ApplyShadowClamping(TransformWorldToHClip(biased));
}

// The clip position of the caster at a texel of a brick face: false when the light ray passes the brick.
bool VgShadowBrickHit(VgShadowBrickVaryings input, out float4 positionCS)
{
    positionCS = 0.0;
    VgBrick brick = (VgBrick)0;
    brick.mask = input.mask;
    float t;
    uint voxelIndex;
    if (!VgMarchBrick(brick, input.gridStart, input.directionEdge.xyz, t, voxelIndex)) return false;

    positionCS = VgShadowBrickClip(input, t);
    return true;
}

#if defined(LOOGA_SHADOW_PAGE_WRITE_INCLUDED)
// 1: a texel whose stored caster is nearer than the box of the brick casts no ray (VgCameraRenderer.BrickDepthTest).
uint _VgShadowBrickDepthTest;

// Writes the caster at a texel of a brick face into its shadow page. The page comes first: a texel without a page casts no
// ray. As the early depth test of Unreal Nanite (NaniteWritePixel.ush EarlyDepthTest), a hidden texel casts none: bricks
// overlap many times.
void VgShadowBrickWritePage(VgShadowBrickVaryings input)
{
    uint2 texel;
    if (!LoogaShadowPageFind(input.positionCS, texel)) return;

    VgBrick brick = (VgBrick)0;
    brick.mask = input.mask;
    VgBrickSpan span;
    if (!VgEnterBrick(brick, input.gridStart, input.directionEdge.xyz, span)) return;

    if (_VgShadowBrickDepthTest != 0u)
    {
        float4 nearest = VgShadowBrickClip(input, span.enter);
        float nearestDepth = nearest.z / nearest.w;
        if (LoogaShadowPageHidden(texel, nearestDepth, LoogaShadowPageConstantBias(nearestDepth))) return;
    }
    float t;
    uint voxelIndex;
    if (!VgMarchSpan(brick, input.gridStart, input.directionEdge.xyz, span, t, voxelIndex)) return;

    float4 positionCS = VgShadowBrickClip(input, t);
    float depth = positionCS.z / positionCS.w;
    LoogaShadowPageWriteEnd(texel, LoogaShadowPageDepth(depth, LoogaShadowPageConstantBias(depth)));
}
#endif

#endif
