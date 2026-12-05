#ifndef LOOGA_VG_SHADOW_BRICKS_INCLUDED
#define LOOGA_VG_SHADOW_BRICKS_INCLUDED

// Looga virtual geometry: the voxel brick casters of the Looga Shadows views (VgShadowCaster, passes VgShadowBricks and
// VgShadowPagesBricks). Include the URP Core.hlsl, LoogaVgData.hlsl, declare ByteAddressBuffer _VgVisible, (for the
// pages: LoogaShadowPageWrite.hlsl,) then include this file. Looga Shadows sets the view, the caster bias (_ShadowBias)
// and the light direction.
//
// One draw instance for each voxel cluster of the brick list _VgList, 36 vertices for each brick slot (up to
// VG_MAX_CLUSTER_BRICKS; slots past the brick count of the cluster collapse). The vertex function draws the faces of the
// brick box (VgBrickBox) that face the light (the others collapse, so a mirrored instance needs no other winding). Each texel then marches the
// light ray through the brick (VgMarchBrick, LoogaVgBrickMarch.hlsl). The caster depth is the ray entry into the solid
// voxel where it stops, moved along
// the light by the caster bias as VG_SHADOW_ALONG_LIGHT casters (a voxel has no surface normal). The pixel shader
// writes the depth, so the hardware depth bias does not apply: the page pass adds its constant part.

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

struct VgShadowBrickVaryings
{
    float4 positionCS : SV_POSITION;
    float3 positionWS : TEXCOORD0;
    nointerpolation uint entry : TEXCOORD1;
    nointerpolation uint brick : TEXCOORD2;
};

VgShadowBrickVaryings VgShadowBrickVertex(uint vertexId, uint instanceId)
{
    VgShadowBrickVaryings output = (VgShadowBrickVaryings)0;
    output.entry = instanceId;
    uint brickIndex = vertexId / VG_BOX_VERTICES;
    uint boxVertex = vertexId % VG_BOX_VERTICES;
    output.brick = brickIndex;
    uint2 visible = _VgVisible.Load2(VgEntryAddress(VgListStart(_VgList) + instanceId));
    VgInstanceRecord instance = VgLoadInstance(visible.x);
    VgClusterRecord cluster = VgLoadCluster(visible.y);
    // Brick slots past the cluster collapse onto one point (nothing drawn).
    if (!VgIsBrick(cluster) || brickIndex >= VgBrickCount(cluster))
    {
        output.positionCS = float4(0.0, 0.0, 0.0, 1.0);
        return output;
    }

    VgBrick brick = VgLoadBrick(cluster, brickIndex);
    // A brick of a wind instance moves rigidly with its bone.
    instance = VgWindBrickInstance(instance, visible.x, visible.y, cluster, brick);
    uint face = boxVertex / 6u;
    float3 faceNormalWS = mul(VgBoxFaceNormals[face], (float3x3)instance.worldToObject);
    // The faces turned away from the light collapse too.
    if (dot(faceNormalWS, _LightDirection) <= 0.0)
    {
        output.positionCS = float4(0.0, 0.0, 0.0, 1.0);
        return output;
    }

    float3 center;
    float3 extent;
    VgBrickBox(cluster, brick, center, extent);
    uint corner = VgBoxCorners[boxVertex];
    float3 side = float3(corner & 1u ? 1.0 : -1.0, corner & 2u ? 1.0 : -1.0, corner & 4u ? 1.0 : -1.0);
    float3 positionWS = mul(instance.objectToWorld, float4(center + extent * side, 1.0)).xyz;
    output.positionWS = positionWS;
    output.positionCS = ApplyShadowClamping(TransformWorldToHClip(positionWS));
    return output;
}

// The clip position of the caster at a texel of a brick face: false when the light ray passes the brick.
bool VgShadowBrickHit(VgShadowBrickVaryings input, out float4 positionCS)
{
    positionCS = 0.0;
    uint2 visible = _VgVisible.Load2(VgEntryAddress(VgListStart(_VgList) + input.entry));
    VgInstanceRecord instance = VgLoadInstance(visible.x);
    VgClusterRecord cluster = VgLoadCluster(visible.y);
    VgBrick brick = VgLoadBrick(cluster, input.brick);
    instance = VgWindBrickInstance(instance, visible.x, visible.y, cluster, brick);
    float edge = VgVoxelEdge(cluster);
    // The ray from the light side of the brick: the march clips it to the grid.
    float3 lightWS = _LightDirection;
    float3 startWS = input.positionWS + lightWS * edge;
    float3 start = (mul(instance.worldToObject, float4(startWS, 1.0)).xyz - brick.origin) / edge;
    float3 direction = mul((float3x3)instance.worldToObject, -lightWS) / edge;
    float t;
    uint voxelIndex;
    if (!VgMarchBrick(brick, start, direction, t, voxelIndex)) return false;

    float3 hitWS = startWS - lightWS * t;
    float3 biased = hitWS + lightWS * (_ShadowBias.x + 0.5 * _ShadowBias.y);
    positionCS = ApplyShadowClamping(TransformWorldToHClip(biased));
    return true;
}

#endif
