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
};

// 1 = the indexed draw (VgShadowCaster.BrickIndices, VgBrickIndexedArgs): the vertex is a corner of a brick slot
// (brick slot x 8 + corner), shared by the 36 indices of its box, so the vertex function and its wind placement run about
// once for each corner. Hardware culling (Cull Back) draws one side of the box; the ray start outside the grid
// (VG_BRICK_RAY_LEAD) gives either side the same caster depth, so a mirrored instance or a view with the other winding
// needs no special case. 0 = one vertex for each box vertex (36
// for each brick slot) that collapses the faces turned away from the light: the draw of old scripts while a shader
// import and the script reload disagree.
uint _VgBrickIndexed;

VgShadowBrickVaryings VgShadowBrickVertex(uint vertexId, uint instanceId)
{
    VgShadowBrickVaryings output = (VgShadowBrickVaryings)0;
    bool indexed = _VgBrickIndexed != 0u;
    uint brickIndex = indexed ? vertexId / 8u : vertexId / VG_BOX_VERTICES;
    uint boxVertex = vertexId % VG_BOX_VERTICES;
    uint2 visible = _VgVisible.Load2(VgEntryAddress(VgListStart(_VgList) + instanceId));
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
    instance = VgWindBrickInstance(instance, visible.x, visible.y, cluster, brick);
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
    return output;
}

// The clip position of the caster at a texel of a brick face: false when the light ray passes the brick.
bool VgShadowBrickHit(VgShadowBrickVaryings input, out float4 positionCS)
{
    positionCS = 0.0;
    VgBrick brick = (VgBrick)0;
    brick.mask = input.mask;
    float lead = input.directionEdge.w;
    float3 lightWS = _LightDirection;
    float t;
    uint voxelIndex;
    if (!VgMarchBrick(brick, input.gridStart, input.directionEdge.xyz, t, voxelIndex)) return false;

    // The march parameter is a world distance along the light from the ray start (lead ahead of the box point).
    float3 hitWS = input.positionWS + lightWS * (lead - t);
    float3 biased = hitWS + lightWS * (_ShadowBias.x + 0.5 * _ShadowBias.y);
    positionCS = ApplyShadowClamping(TransformWorldToHClip(biased));
    return true;
}

#endif
