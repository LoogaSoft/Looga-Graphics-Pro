#ifndef LOOGA_VG_VISIBILITY_INCLUDED
#define LOOGA_VG_VISIBILITY_INCLUDED

// Looga virtual geometry: the vertex function of the hardware visibility raster. One draw instance for each visible
// cluster of the list _VgList. The pixel id is ((list entry + 1) << 7 | triangle). Include the URP Core.hlsl and
// LoogaVgData.hlsl first, and declare ByteAddressBuffer _VgVisible.

#include "Packages/com.loogasoft.loogagraphicspro/VirtualGeometry/Rendering/ShaderLibrary/LoogaVgPlantFade.hlsl"

uint _VgList;

// The viewer of the camera view for VgFacesAway: the eye position, or the view direction of an orthographic camera.
float4 VgCameraViewer()
{
    return unity_OrthoParams.w > 0.5 ? float4(UNITY_MATRIX_V[2].xyz, 0.0) : float4(_WorldSpaceCameraPos, 1.0);
}

// A shader with a conservative depth output (SV_DepthLessEqual) sets it to "noperspective centroid": DXC needs that.
#ifndef VG_POSITION_INTERPOLATION
#define VG_POSITION_INTERPOLATION
#endif

struct VgVisibilityVaryings
{
    VG_POSITION_INTERPOLATION float4 positionCS : SV_POSITION;
    nointerpolation uint id : TEXCOORD0;
#if defined(VG_PLANT_DISSOLVE)
    // The plant fade amount of the instance (LoogaVgPlantFade.hlsl), from the first vertex of the triangle.
    nointerpolation float fade : TEXCOORD1;
#endif
};

// The vertex pre-pass (LoogaVgCull.compute VgDeformVertices, VgView.Deform.cs): the moved object-space position and normal of
// each vertex of the wind clusters of the lists of a camera pass are in _VgDeformed from the first vertex in _VgDeformBase
// (one word for each visible list entry; VG_NO_DEFORM: none). With _VgDeformEnabled 1 the hardware bins read them, so the
// three draws of a vertex do not each move it with the wind again; the resolve reads them with _VgDeformResolve 1.
ByteAddressBuffer _VgDeformed;
ByteAddressBuffer _VgDeformBase;
uint _VgDeformEnabled;
uint _VgDeformResolve;
#define VG_NO_DEFORM 0xFFFFFFFFu
#define VG_DEFORM_HEADER_BYTES 16u
#define VG_DEFORM_VERTEX_BYTES 12u
#define VG_DEFORM_STEPS 2097151.0

// The pre-pass entry of a visible list entry: x = the first vertex of its cluster (VG_NO_DEFORM: none), y = the range of its
// positions (float bits).
uint2 VgDeformEntry(uint entry)
{
    return _VgDeformBase.Load2(entry * 8u);
}

// The moved object-space position of a vertex: 21 bits on each axis in the cube of half size range around the cluster box
// center (LoogaVgCull.compute VgDeformPack).
float3 VgDeformedPosition(uint2 deform, float3 center, uint local)
{
    uint2 words = _VgDeformed.Load2(VG_DEFORM_HEADER_BYTES + (deform.x + local) * VG_DEFORM_VERTEX_BYTES);
    uint3 codes = uint3(words.x & 0x1FFFFFu, words.x >> 21 | (words.y & 0x3FFu) << 11, words.y >> 10);
    return center + ((float3)codes / VG_DEFORM_STEPS - 0.5) * (2.0 * asfloat(deform.y));
}

// The moved object-space normal of a vertex (unit length).
float3 VgDeformedNormal(uint2 deform, uint local)
{
    uint codes = _VgDeformed.Load(VG_DEFORM_HEADER_BYTES + (deform.x + local) * VG_DEFORM_VERTEX_BYTES + 8u);
    return VgOctahedralDecode(uint2(codes & 0xFFFFu, codes >> 16), 16);
}

VgVisibilityVaryings VgVisibilityVertex(uint vertexId : SV_VertexID, uint instanceId : SV_InstanceID)
{
    uint entry = VgListStart(_VgList) + instanceId;
    uint3 visible = _VgVisible.Load3(VgEntryAddress(entry));
    VgInstanceRecord instance = VgLoadInstance(visible.x);
    VgApplyPlantGrow(instance, visible.x);
    VgClusterRecord cluster = VgLoadCluster(visible.y);
    VgApplyCard(instance, visible.z);
    uint2 deform = _VgDeformEnabled != 0u ? VgDeformEntry(entry) : uint2(VG_NO_DEFORM, 0u);
    uint clusterTriangle = vertexId / 3u;
    uint corner = vertexId % 3u;
    // A mirrored instance turns its triangles over: swap two corners to keep the front faces.
    if ((instance.flags & VG_MIRRORED) != 0u && corner != 0u)
    {
        corner = 3u - corner;
    }
    // Corners past the triangle count collapse onto one point (no area, nothing drawn).
    if (clusterTriangle >= cluster.triangleCount)
    {
        clusterTriangle = 0u;
        corner = 0u;
    }
    uint3 locals = VgClusterTriangle(cluster, clusterTriangle);
    float3 positionWS;
    [branch]
    if (deform.x != VG_NO_DEFORM)
    {
        // The two-sided test takes the corners as the raster draws them (moved by the wind), so a triangle that the wind
        // turns over still draws.
        [branch]
        if ((instance.flags & VG_TWO_SIDED) != 0u && corner != 0u)
        {
            float3 corner0 = mul(instance.objectToWorld, float4(VgDeformedPosition(deform, cluster.boxCenter, locals.x), 1.0)).xyz;
            float3 corner1 = mul(instance.objectToWorld, float4(VgDeformedPosition(deform, cluster.boxCenter, locals.y), 1.0)).xyz;
            float3 corner2 = mul(instance.objectToWorld, float4(VgDeformedPosition(deform, cluster.boxCenter, locals.z), 1.0)).xyz;
            if (VgFacesAwayWS(corner0, corner1, corner2, instance.flags, VgCameraViewer()))
            {
                corner = 3u - corner;
            }
            positionWS = corner == 1u ? corner1 : corner2;
        }
        else
        {
            uint local = corner == 0u ? locals.x : corner == 1u ? locals.y : locals.z;
            positionWS = mul(instance.objectToWorld, float4(VgDeformedPosition(deform, cluster.boxCenter, local), 1.0)).xyz;
        }
    }
    else
    {
        corner = VgTwoSidedCorner(instance, cluster, locals, corner, VgCameraViewer());
        uint local = corner == 0u ? locals.x : corner == 1u ? locals.y : locals.z;
        float3 positionOS = VgWindPosition(VgWindLoadCluster(instance, visible.x, visible.y, visible.z), cluster, local,
            VgClusterPosition(cluster, local));
        positionWS = mul(instance.objectToWorld, float4(positionOS, 1.0)).xyz;
    }

    VgVisibilityVaryings output;
    output.positionCS = TransformWorldToHClip(positionWS);
    output.id = ((entry + 1u) << 7) | clusterTriangle;
#if defined(VG_PLANT_DISSOLVE)
    // The first vertex of a triangle gives the value (no interpolation): the others skip the work.
    output.fade = vertexId % 3u == 0u ? VgPlantFadeAmount(instance, visible.x) : 1.0;
#endif
    return output;
}

// Masked materials (VgScene.IsMasked). The renderer draws the masked list once for each masked material bin, with the
// pass "VgVisibilityMasked" of the material (and "VgShadowCasterMasked" in the shadow views, LoogaVgShadowCaster.hlsl).
// Rules for these passes:
// - Include the URP Core.hlsl and LoogaVgData.hlsl, declare ByteAddressBuffer _VgVisible, then include this file.
//   Render state: ZWrite On, ZTest LEqual, Cull Back (also for a two-sided material: the corners of a back face swap).
// - Vertex: call VgLoadMaskedCorner (or VgLoadMaskedShadowCorner) and pass on what the clip needs, for example the world
//   position and a vertex input from VgMaskedVertexInput. Output positionCS and, for the visibility, the id
//   (nointerpolation).
// - Fragment: clip() the pixels that the material cuts away, then return VgMaskedVisibilityOutput (visibility) or
//   nothing (shadow). Use the same clip as the mesh passes of the material, so both paths cut the same pixels.
// - Clip only while the masked switch of the material is on. An opaque material in an instance with a masked material
//   draws through these passes too (VgScene), and must keep all its pixels there.
// - The clusters of a masked instance always take the hardware raster.
// - Rigid assembly parts (VG_CARD_RIGID) draw here too, placed by their record (as Nanite parts draw with their
//   materials); VgMaskedVertexInput reads their own channels. Card parts take the opaque lists.
// The bin of this draw (a property of the draw).
uint _VgMaskedBin;
// Masked raster bins (VgView.RecordMaskedBins, LoogaVgCull.compute VgMaskedBin*): with _VgMaskedBinned, instance i of
// the draw is entry i of its record _VgMaskedBinRecord, which holds the masked list entries of the clusters of one size
// region with triangles of this bin. Without it (no bin pass), instance i is masked list entry i.
uint _VgMaskedBinned;
uint _VgMaskedBinRecord;
ByteAddressBuffer _VgMaskedBinData;
ByteAddressBuffer _VgMaskedBinEntries;

struct VgMaskedCorner
{
    float4 positionCS;
    float3 positionWS;
    // The visibility pixel id, for VgMaskedVisibilityOutput.
    uint id;
    uint instanceSlot;
    uint clusterId;
    // The record word + 1 of an assembly part cluster (VgLoadCard), else 0.
    uint card;
    // The cluster vertex of the corner.
    uint local;
    // The rest object-space position of the corner (positionWS has the wind).
    float3 restOS;
    VgInstanceRecord instance;
    VgClusterRecord cluster;
    VgWindCluster wind;
};

// The corner of a masked draw, as VgVisibilityVertex gives it, without positionCS. The corners of a triangle of
// another material bin collapse onto one point (no area, nothing drawn). viewer: see VgFacesAway.
VgMaskedCorner VgLoadMaskedCornerWS(uint vertexId, uint instanceId, float4 viewer)
{
    uint local = instanceId;
    [branch]
    if (_VgMaskedBinned != 0u)
    {
        uint first = _VgMaskedBinData.Load(_VgMaskedBinRecord * 16u + 4u);
        local = _VgMaskedBinEntries.Load((first + instanceId) * 4u);
    }
    uint entry = VgListStart(_VgList) + local;
    uint3 visible = _VgVisible.Load3(VgEntryAddress(entry));
    VgMaskedCorner c;
    c.instanceSlot = visible.x;
    c.clusterId = visible.y;
    c.card = visible.z;
    c.instance = VgLoadInstance(visible.x);
    c.cluster = VgLoadCluster(visible.y);
    // A rigid part: its record transform goes into the object to world matrix of this copy (VgApplyCard).
    VgApplyCard(c.instance, c.card);
    uint clusterTriangle = vertexId / 3u;
    uint corner = vertexId % 3u;
    if ((c.instance.flags & VG_MIRRORED) != 0u && corner != 0u)
    {
        corner = 3u - corner;
    }
    if (clusterTriangle >= c.cluster.triangleCount ||
        VgMaterialBin(c.instance.materialSet, VgTriangleMaterialSlot(visible.y, clusterTriangle)) != _VgMaskedBin)
    {
        clusterTriangle = 0u;
        corner = 0u;
    }
    uint3 locals = VgClusterTriangle(c.cluster, clusterTriangle);
    corner = VgTwoSidedCorner(c.instance, c.cluster, locals, corner, viewer);
    c.local = corner == 0u ? locals.x : corner == 1u ? locals.y : locals.z;
    c.wind = VgWindLoadCluster(c.instance, visible.x, visible.y, c.card);
    c.restOS = VgClusterPosition(c.cluster, c.local);
    c.positionWS = mul(c.instance.objectToWorld, float4(VgWindPosition(c.wind, c.cluster, c.local, c.restOS), 1.0)).xyz;
    c.positionCS = 0.0;
    c.id = ((entry + 1u) << 7) | clusterTriangle;
    return c;
}

// The corner of a masked visibility draw (camera view).
VgMaskedCorner VgLoadMaskedCorner(uint vertexId, uint instanceId)
{
    VgMaskedCorner c = VgLoadMaskedCornerWS(vertexId, instanceId, VgCameraViewer());
    c.positionCS = TransformWorldToHClip(c.positionWS);
    return c;
}

// A vertex input of the corner in object space, with the rules of VgResolveAttribute (what a mesh draw gives the
// vertex input; a missing channel gets its default).
float4 VgMaskedVertexInput(VgMaskedCorner c, uint channel)
{
    [branch]
    if (c.card != 0u)
    {
        return VgPartVertexInput(c.card, c.clusterId, c.cluster, channel, c.local);
    }
    VgMeshEntry mesh = VgLoadMesh(c.instance.mesh);
    uint clusterIndex = c.clusterId - mesh.clusterStart / VG_CLUSTER_WORDS;
    VgAttributeLayout layout = VgFindVertexInput(c.instance.mesh, mesh, clusterIndex, channel);
    return layout.found ? VgReadAttribute(c.cluster, layout, c.local) :
        VgMissingVertexInput(c.instance.mesh, mesh, clusterIndex, channel);
}

// The render target value of a masked visibility pixel that the material keeps.
uint2 VgMaskedVisibilityOutput(uint id, float4 positionCS)
{
    return uint2(id, asuint(positionCS.z));
}

#endif
