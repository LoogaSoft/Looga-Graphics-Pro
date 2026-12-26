#ifndef LOOGA_VG_RESOLVE_INCLUDED
#define LOOGA_VG_RESOLVE_INCLUDED

// Looga virtual geometry: the resolve contract. The visibility pass writes, for each pixel, the visible triangle and its
// depth. A material shader that virtual geometry draws has a pass with the tag "LightMode" = "VgResolve".
// VgCameraRenderer draws that pass after the G-buffer pass, and the pass writes the material into the G-buffer.
//
// Rules for a VgResolve pass:
// - Include the URP Core.hlsl (or Lighting.hlsl) before this file.
// - Render state: ZWrite Off, ZTest Equal (the camera depth holds the visibility depth), Cull Off, and the stencil of
//   the G-buffer contract of the material. Vertex function: VgResolveVertex.
// - Fragment: call VgLoadResolvePixel first and discard when it returns false. Write SV_Depth = VgResolvePixel.depth.
// - Do not discard or clip after that: the visibility depth is final, so a discarded pixel shows a hole, not the surface
//   behind it. Virtual geometry content is opaque.
// - Do not use screen derivatives (ddx, ddy, fwidth) or implicit-gradient texture samples. Neighbor pixels can belong
//   to other triangles, other instances or the sky. Use the analytic derivatives of VgResolvePixel (positionDx,
//   positionDy) and of VgAttribute (dx, dy) with SampleGrad.
// - Write every G-buffer target of the contract.
// - Voxel bricks (VgResolvePixel.isBrick): the pixel is one voxel. The three corners are the voxel (weights 1, 0, 0), so
//   VgResolveAttribute returns the voxel values; the position comes from the depth; the normal is the leaf axis of the
//   voxel turned to the viewer (a card has an axis, not a side); UV derivatives come from the voxel UV spread. Corner
//   positions: VgResolvePositionOS (bricks store no positions). VgResolveVoxel gives the coverage, agreement and spread.

// Assembly meshes: the code of their part pixels (VgResolvePixel.card) makes every pixel slower, also when no mesh has parts,
// because the shader needs more registers. A shader with the define VG_RESOLVE_ASSEMBLY_VARIANTS has that code only in the
// variant with the keyword LOOGA_VG_ASSEMBLIES (VgComputeShading sets it). Without the define the code is always there.
//
// Kinds: with LOOGA_VG_TRIANGLES or LOOGA_VG_VOXELS the shader takes only triangle or only voxel pixels, as the two shading
// shaders of Unreal Nanite. Such a shader has no live wind: it reads the corners of the vertex pre-pass or the brick moves of
// the brick raster, so its pixels must come from a frame where these stores hold everything (LoogaVgClassify.compute
// VgLoadPixelBin). A cluster or brick without a stored move is then at rest.

#include "Packages/com.loogasoft.loogagraphicspro/VirtualGeometry/Rendering/ShaderLibrary/LoogaVgData.hlsl"

// The visible cluster lists of the camera view (VgEntryAddress: instance slot, VgClusterId, card + 1). VgCameraRenderer binds them
// and the visibility (VgLoadVisibility, LoogaVgData.hlsl).
ByteAddressBuffer _VgVisible;
// VgCameraViewer.
#include "Packages/com.loogasoft.loogagraphicspro/VirtualGeometry/Rendering/ShaderLibrary/LoogaVgVisibility.hlsl"

// Material binning (VgCameraRenderer): VG_RESOLVE_FULL_SCREEN = one full-screen triangle, the only material bin;
// VG_RESOLVE_BIN_TEST = one full-screen triangle for each bin; VG_RESOLVE_TILES = one quad for each 8 x 8 pixel tile of
// the bin (LoogaVgClassify.compute). With a bin test, a pixel of another bin is skipped before its material work.
#define VG_RESOLVE_FULL_SCREEN 0
#define VG_RESOLVE_BIN_TEST 1
#define VG_RESOLVE_TILES 2
#define VG_TILE_SIZE 8u
int _VgResolveMode;
// The bin of this draw (a property of the draw).
uint _VgResolveBin;
// The tiles of all bins (x | y << 16), and the first tile of each bin.
ByteAddressBuffer _VgBinTiles;
ByteAddressBuffer _VgBinData;

// One full-screen triangle, or with tiles one quad (6 vertices) for each tile of the bin (one draw instance each).
float4 VgResolveVertex(uint vertexId : SV_VertexID, uint instanceId : SV_InstanceID) : SV_POSITION
{
    if (_VgResolveMode != VG_RESOLVE_TILES) return GetFullScreenTriangleVertexPosition(vertexId);

    // _VgBinData: the first tile of each bin from word 256 (VgView.BinStartWord). A bin that did not fit the tile list
    // draws one full-screen triangle (LoogaVgClassify.compute), and the pixel bin test selects its pixels.
    uint start = _VgBinData.Load((256u + _VgResolveBin) * 4u);
    if (start == 0xFFFFFFFFu) return GetFullScreenTriangleVertexPosition(vertexId);

    uint packed = _VgBinTiles.Load((start + instanceId) * 4u);
    // Triangles (0, 1, 2) and (3, 4, 5) over the corners (0, 0), (1, 0), (1, 1) and (0, 0), (1, 1), (0, 1).
    float2 corner = float2(vertexId == 1u || vertexId == 2u || vertexId == 4u,
        vertexId == 2u || vertexId == 4u || vertexId == 5u);
    float2 pixel = (float2(packed & 0xFFFFu, packed >> 16) + corner) * VG_TILE_SIZE;
    // Pixel row 0 is NDC y = 1 (Direct3D viewport), as in the visibility target.
    float2 ndc = float2(pixel.x / _ScaledScreenParams.x * 2.0 - 1.0, 1.0 - pixel.y / _ScaledScreenParams.y * 2.0);
    return float4(ndc, UNITY_NEAR_CLIP_VALUE, 1.0);
}

// The visible triangle of a pixel and the data to shade it.
struct VgResolvePixel
{
    // The entry in the visible lists and the triangle in the cluster (from the pixel id).
    uint visibleEntry;
    uint clusterTriangle;
    uint instanceSlot;
    uint clusterId;
    uint meshSlot;
    // The index of the cluster in its mesh.
    uint clusterIndex;
    VgInstanceRecord instance;
    VgClusterRecord cluster;
    VgMeshEntry mesh;
    // The local vertex indices of the three corners.
    uint3 locals;
    // The material slot of the triangle in the material set of the instance.
    uint materialSlot;
    // The device depth of the visibility raster.
    float depth;
    // The channels of VgResolveChannels at the three corners (VgResolveInput). The normals are moved by the wind.
    VgTriangleInputs inputs;
    // The object-space and world positions of the three corners, moved by the wind (a brick: the voxel center).
    float3 cornerOS0;
    float3 cornerOS1;
    float3 cornerOS2;
    float3 cornerWS0;
    float3 cornerWS1;
    float3 cornerWS2;
    // Perspective-correct barycentric weights at the pixel center, and their change for one pixel step to the right (Dx)
    // and one pixel step down (Dy) on the plane of the triangle.
    float3 weights;
    float3 weightsDx;
    float3 weightsDy;
    float3 positionWS;
    float3 positionDx;
    float3 positionDy;
    // An assembly part pixel: the record word + 1 (0 = no card), its channels (VgLoadCard: the corner channels of a card,
    // or the mode bit and the instance constants of a rigid part) and the map from part space to object space (identity
    // without a card). meshSlot, mesh and clusterIndex are then those of the part.
    uint card;
    uint cardChannels;
    float4x4 cardToObject;
    // A voxel brick pixel: its voxel index and values.
    bool isBrick;
    uint voxelIndex;
    // A brick pixel: the object-space center of its voxel.
    float3 voxelCenter;
    VgVoxel voxel;
    // The bone palette of a wind instance (VgWindLoadCluster): the corners move as in the rasters. A brick of a wind
    // instance is placed through the instance matrices instead (VgWindBrickInstance).
    VgWindCluster wind;
};

// The vertex channels (VG_CHANNEL_BIT) that the shader reads with VgResolveInput. VgLoadResolvePixel reads them all in one
// pass, and always the normal. A shader that needs other channels sets this before VgLoadResolvePixel.
static uint VgResolveChannels = VG_CHANNEL_BIT(VG_CHANNEL_NORMAL) | VG_CHANNEL_BIT(VG_CHANNEL_UV0);

// A value interpolated over the triangle, with its change for one pixel step to the right and down.
struct VgAttribute
{
    float4 value;
    float4 dx;
    float4 dy;
};

// Perspective-correct barycentric weights of a pixel and their change for one pixel step to the right and down, from
// the clip positions of the triangle (the method of The Forge visibility buffer). The steps lie on the plane of the
// triangle, as the helper lanes of a hardware raster quad extrapolate it. Pixel row 0 is NDC y = 1 (Direct3D viewport).
void VgBarycentricDerivatives(float4 clip0, float4 clip1, float4 clip2, float2 pixel, float2 screenSize,
    out float3 weights, out float3 weightsDx, out float3 weightsDy)
{
    float3 inverseW = rcp(float3(clip0.w, clip1.w, clip2.w));
    float2 ndc0 = clip0.xy * inverseW.x;
    float2 ndc1 = clip1.xy * inverseW.y;
    float2 ndc2 = clip2.xy * inverseW.z;
    float2 pixelNdc = float2(pixel.x / screenSize.x * 2.0 - 1.0, 1.0 - pixel.y / screenSize.y * 2.0);
    float area = determinant(float2x2(ndc2 - ndc1, ndc0 - ndc1));
    // A raster hit has a triangle with area. The limit only keeps a sliver free of infinite values.
    area = abs(area) > 1e-30 ? area : 1e-30;
    float inverseDeterminant = rcp(area);
    // The change of weight / w for one NDC unit in x and y.
    float3 slopeX = float3(ndc1.y - ndc2.y, ndc2.y - ndc0.y, ndc0.y - ndc1.y) * inverseDeterminant * inverseW;
    float3 slopeY = float3(ndc2.x - ndc1.x, ndc0.x - ndc2.x, ndc1.x - ndc0.x) * inverseDeterminant * inverseW;
    float sumX = dot(slopeX, 1.0);
    float sumY = dot(slopeY, 1.0);
    float2 delta = pixelNdc - ndc0;
    float interpolatedInverseW = inverseW.x + delta.x * sumX + delta.y * sumY;
    float3 weightsOverW = float3(inverseW.x, 0.0, 0.0) + delta.x * slopeX + delta.y * slopeY;
    weights = weightsOverW / interpolatedInverseW;
    // One pixel step: 2 / width NDC units to the right, -2 / height NDC units down.
    float2 step = float2(2.0 / screenSize.x, -2.0 / screenSize.y);
    weightsDx = (weightsOverW + slopeX * step.x) / (interpolatedInverseW + sumX * step.x) - weights;
    weightsDy = (weightsOverW + slopeY * step.y) / (interpolatedInverseW + sumY * step.y) - weights;
}

// Interpolates three corner values with the weights of the pixel and their steps.
VgAttribute VgInterpolate(VgResolvePixel p, float4 a, float4 b, float4 c)
{
    VgAttribute attribute;
    attribute.value = a * p.weights.x + b * p.weights.y + c * p.weights.z;
    attribute.dx = a * p.weightsDx.x + b * p.weightsDx.y + c * p.weightsDx.z;
    attribute.dy = a * p.weightsDy.x + b * p.weightsDy.y + c * p.weightsDy.z;
    return attribute;
}

// The world position at a pixel center and a device depth (the inverse of the camera view projection).
float3 VgScreenToWorld(float2 pixel, float depth)
{
    float2 ndc = float2(pixel.x / _ScaledScreenParams.x * 2.0 - 1.0, 1.0 - pixel.y / _ScaledScreenParams.y * 2.0);
    float4 world = mul(UNITY_MATRIX_I_VP, float4(ndc, depth, 1.0));
    return world.xyz / world.w;
}

// The object-space position of a cluster vertex at rest. An assembly part vertex is placed by its card.
float3 VgLoadPositionOS(VgResolvePixel p, uint local)
{
    float3 position = VgClusterPosition(p.cluster, local);
    return p.card != 0u ? mul(p.cardToObject, float4(position, 1.0)).xyz : position;
}

// The vertex input of a part vertex of an assembly pixel, in the object space of the instance: for a card the card
// corners blended with its weights (VgCardVertexInput), for a rigid part its own channels and the instance constants
// (VgRigidVertexInput).
float4 VgResolveCardInput(VgResolvePixel p, uint channel, uint local)
{
    float4 value;
    [branch]
    if (VgIsRigidRecord(p.cardChannels))
    {
        value = VgRigidVertexInput(p.card - 1u, p.cardChannels, p.cardToObject, p.meshSlot, p.mesh, p.clusterIndex,
            p.cluster, channel, local);
    }
    else
    {
        float2 uv0 = 0.0;
        if (channel >= VG_CHANNEL_UV0)
        {
            VgAttributeLayout layout = VgFindAttribute(p.meshSlot, p.mesh, p.clusterIndex, VG_CHANNEL_UV0);
            uv0 = VgReadAttribute(p.cluster, layout, local).xy;
        }
        value = VgCardVertexInput(p.card - 1u, p.cardChannels, channel,
            VgCardWeights(VgClusterPosition(p.cluster, local)), uv0);
    }
    return value;
}

// The needed channels of an assembly part pixel. One loop for all channels and corners keeps one copy of the code.
VgTriangleInputs VgReadCardInputs(VgResolvePixel p, uint needed)
{
    VgTriangleInputs inputs = VgMissingTriangleInputs();
    inputs.found = needed & ~VG_CHANNEL_BIT(VG_CHANNEL_NORMAL_W);
    [loop]
    for (uint read = 0u; read < 21u; read++)
    {
        uint channel = read / 3u;
        uint corner = read % 3u;
        [branch]
        if ((inputs.found & VG_CHANNEL_BIT(channel)) != 0u)
        {
            float4 value = VgResolveCardInput(p, channel, p.locals[corner]);
            VgCorners corners = inputs.uv3;
            if (channel == VG_CHANNEL_NORMAL) corners = inputs.normal;
            if (channel == VG_CHANNEL_COLOR) corners = inputs.color;
            if (channel == VG_CHANNEL_UV0) corners = inputs.uv0;
            if (channel == VG_CHANNEL_UV1) corners = inputs.uv1;
            if (channel == VG_CHANNEL_UV2) corners = inputs.uv2;
            if (corner == 0u) corners.corner0 = value;
            if (corner == 1u) corners.corner1 = value;
            if (corner == 2u) corners.corner2 = value;
            if (channel == VG_CHANNEL_NORMAL) inputs.normal = corners;
            if (channel == VG_CHANNEL_COLOR) inputs.color = corners;
            if (channel == VG_CHANNEL_UV0) inputs.uv0 = corners;
            if (channel == VG_CHANNEL_UV1) inputs.uv1 = corners;
            if (channel == VG_CHANNEL_UV2) inputs.uv2 = corners;
            if (channel == VG_CHANNEL_UV3) inputs.uv3 = corners;
        }
    }
    return inputs;
}

#if defined(LOOGA_VG_VOXELS)
// VgPlacedBrickInstance for a frame that stored all brick moves: a brick without one is at rest.
void VgApplyStoredBrickMove(VgClusterRecord cluster, VgBrick brick, uint entry, uint brickIndex,
    inout VgInstanceRecord instance)
{
    uint first = _VgBrickPlaceBase.Load(entry * 4u);
    [branch]
    if (first != VG_NO_BRICK_PLACES)
    {
        uint4 packed = _VgBrickPlaces.Load4(VG_BRICK_PLACE_HEADER_BYTES + (first + brickIndex) * VG_BRICK_PLACE_BYTES);
        [branch]
        if (VgBrickMoves(packed))
        {
            VgApplyBrickMove(VgUnpackBrickMove(packed, VgBrickMoveCenter(cluster, brick)), instance);
        }
    }
}
#endif

// A brick pixel (VgLoadResolvePixel): the voxel (from the pixel ray, VgBrickPixelVoxel) as all three corners, the
// position from the depth, its steps from the next pixels at the same depth. knownVoxel: voxel + 1 from the tile
// classification (_VgPixelBins), 0 = find it here; a known voxel also passed the bin test there.
bool VgLoadBrickPixel(float2 pixel, uint2 visibility, uint knownVoxel, inout VgResolvePixel p)
{
    p.isBrick = true;
    p.cardToObject = float4x4(1.0, 0.0, 0.0, 0.0, 0.0, 1.0, 0.0, 0.0, 0.0, 0.0, 1.0, 0.0, 0.0, 0.0, 0.0, 1.0);
    p.visibleEntry = VgBrickIdEntry(visibility.x);
    p.depth = asfloat(visibility.y);
    uint2 visible = _VgVisible.Load2(VgEntryAddress(p.visibleEntry));
    p.instanceSlot = visible.x;
    p.clusterId = visible.y;
    p.cluster = VgLoadCluster(p.clusterId);
    p.instance = VgLoadInstance(p.instanceSlot);
    VgBrick brick = VgLoadBrick(p.cluster, VgBrickIdBrick(visibility.x));
    // A brick of a wind instance moves rigidly with its bone (as in the brick raster).
#if defined(LOOGA_VG_VOXELS)
    VgApplyStoredBrickMove(p.cluster, brick, p.visibleEntry, VgBrickIdBrick(visibility.x), p.instance);
#else
    p.instance = VgPlacedBrickInstance(p.instance, p.instanceSlot, p.clusterId, p.cluster, brick, p.visibleEntry,
        VgBrickIdBrick(visibility.x));
#endif
    p.voxelIndex = knownVoxel != 0u ? min(knownVoxel - 1u, VG_BRICK_VOXELS - 1u) :
        VgBrickPixelVoxel(p.instance, p.cluster, brick, (uint2)pixel, p.depth);
    p.voxelCenter = VgVoxelCenter(p.cluster, brick, p.voxelIndex);
    uint rank = VgBrickRank(brick, p.voxelIndex);
    p.voxel = VgLoadVoxel(p.cluster, rank);
    p.materialSlot = p.voxel.materialSlot;
    if (knownVoxel == 0u && _VgResolveMode != VG_RESOLVE_FULL_SCREEN &&
        VgMaterialBin(VgInstanceMaterialSet(p.instanceSlot), p.materialSlot) != _VgResolveBin)
    {
        return false;
    }

    p.meshSlot = p.instance.mesh;
    p.mesh = VgLoadMesh(p.meshSlot);
    p.clusterIndex = p.clusterId - p.mesh.clusterStart / VG_CLUSTER_WORDS;
    p.locals = uint3(rank, rank, rank);
    p.inputs = VgReadTriangleInputs(p.meshSlot, p.mesh, p.clusterIndex, p.cluster, p.locals,
        VgResolveChannels | VG_CHANNEL_BIT(VG_CHANNEL_NORMAL), true);
    p.cornerOS0 = p.voxelCenter;
    p.cornerOS1 = p.voxelCenter;
    p.cornerOS2 = p.voxelCenter;
    p.cornerWS0 = mul(p.instance.objectToWorld, float4(p.voxelCenter, 1.0)).xyz;
    p.cornerWS1 = p.cornerWS0;
    p.cornerWS2 = p.cornerWS0;
    p.weights = float3(1.0, 0.0, 0.0);
    p.positionWS = VgScreenToWorld(pixel, p.depth);
    p.positionDx = VgScreenToWorld(pixel + float2(1.0, 0.0), p.depth) - p.positionWS;
    p.positionDy = VgScreenToWorld(pixel + float2(0.0, 1.0), p.depth) - p.positionWS;
    return true;
}

// The full records, corners, weights and world position of a triangle pixel whose ids VgLoadResolvePixel has set.
void VgLoadTrianglePixel(float2 pixel, inout VgResolvePixel p)
{
    p.instance = VgLoadInstance(p.instanceSlot);
    // The size of Grow, as in the visibility raster (LoogaVgPlantFade.hlsl).
    VgApplyPlantGrow(p.instance, p.instanceSlot);
    p.cluster = VgLoadCluster(p.clusterId);
    p.meshSlot = p.instance.mesh;
    p.cardToObject = float4x4(1.0, 0.0, 0.0, 0.0, 0.0, 1.0, 0.0, 0.0, 0.0, 0.0, 1.0, 0.0, 0.0, 0.0, 0.0, 1.0);
    [branch]
    if (p.card != 0u)
    {
        VgCard card = VgLoadCard(p.card - 1u);
        p.cardChannels = card.channels;
        p.cardToObject = VgCardToObject(card);
        p.meshSlot = card.partMesh;
    }
    p.mesh = VgLoadMesh(p.meshSlot);
    p.clusterIndex = p.clusterId - p.mesh.clusterStart / VG_CLUSTER_WORDS;
    p.locals = VgClusterTriangle(p.cluster, p.clusterTriangle);
    uint needed = VgResolveChannels | VG_CHANNEL_BIT(VG_CHANNEL_NORMAL);
    // The vertex pre-pass moved the corners of a wind cluster of this frame (LoogaVgVisibility.hlsl): the corners and normals
    // as the raster drew them, with no wind here. It takes only plain clusters (no card parts).
    uint2 deform = _VgDeformResolve != 0u && p.card == 0u ? VgDeformEntry(p.visibleEntry) : uint2(VG_NO_DEFORM, 0u);
    [branch]
    if (deform.x != VG_NO_DEFORM)
    {
        p.inputs = VgReadTriangleInputs(p.meshSlot, p.mesh, p.clusterIndex, p.cluster, p.locals, needed, false);
        p.cornerOS0 = VgDeformedPosition(deform, p.cluster.boxCenter, p.locals.x);
        p.cornerOS1 = VgDeformedPosition(deform, p.cluster.boxCenter, p.locals.y);
        p.cornerOS2 = VgDeformedPosition(deform, p.cluster.boxCenter, p.locals.z);
        [branch]
        if ((p.inputs.found & VG_CHANNEL_BIT(VG_CHANNEL_NORMAL)) != 0u)
        {
            p.inputs.normal.corner0.xyz = VgDeformedNormal(deform, p.locals.x);
            p.inputs.normal.corner1.xyz = VgDeformedNormal(deform, p.locals.y);
            p.inputs.normal.corner2.xyz = VgDeformedNormal(deform, p.locals.z);
        }
    }
    else
    {
#if !defined(LOOGA_VG_TRIANGLES)
        p.wind = VgWindLoadCluster(p.instance, p.instanceSlot, p.clusterId, p.card, false);
#endif
        [branch]
        if (p.card != 0u)
        {
            p.inputs = VgReadCardInputs(p, needed);
        }
        else
        {
            // The wind finds the bone of a vertex in UV1.
            p.inputs = VgReadTriangleInputs(p.meshSlot, p.mesh, p.clusterIndex, p.cluster, p.locals,
                p.wind.active ? needed | VG_CHANNEL_BIT(VG_CHANNEL_UV1) : needed, false);
        }

        // The weights do not depend on the corner order, so a mirrored instance needs no corner swap here.
        p.cornerOS0 = VgLoadPositionOS(p, p.locals.x);
        p.cornerOS1 = VgLoadPositionOS(p, p.locals.y);
        p.cornerOS2 = VgLoadPositionOS(p, p.locals.z);
        [branch]
        if (p.wind.active)
        {
            VgWindDeformTriangle(p.wind, p.inputs.uv1.corner0.xy, p.inputs.uv1.corner1.xy, p.inputs.uv1.corner2.xy,
                p.cornerOS0, p.cornerOS1, p.cornerOS2, p.inputs.normal.corner0.xyz, p.inputs.normal.corner1.xyz,
                p.inputs.normal.corner2.xyz);
        }
    }
    p.cornerWS0 = mul(p.instance.objectToWorld, float4(p.cornerOS0, 1.0)).xyz;
    p.cornerWS1 = mul(p.instance.objectToWorld, float4(p.cornerOS1, 1.0)).xyz;
    p.cornerWS2 = mul(p.instance.objectToWorld, float4(p.cornerOS2, 1.0)).xyz;
    // The same view-projection matrix (with the TAA jitter) as the visibility raster.
    VgBarycentricDerivatives(TransformWorldToHClip(p.cornerWS0), TransformWorldToHClip(p.cornerWS1),
        TransformWorldToHClip(p.cornerWS2), pixel, _ScaledScreenParams.xy, p.weights, p.weightsDx, p.weightsDy);
    VgAttribute position = VgInterpolate(p, float4(p.cornerWS0, 0.0), float4(p.cornerWS1, 0.0),
        float4(p.cornerWS2, 0.0));
    p.positionWS = position.value.xyz;
    p.positionDx = position.dx.xyz;
    p.positionDy = position.dy.xyz;
}

// Loads the visible triangle of a pixel and computes its weights and world position. False when no virtual geometry
// covers the pixel. pixel is SV_POSITION.xy (the pixel center).
// The bin of each pixel from the tile classification (VgView.PixelBins, LoogaVgClassify.compute): 0 = not known, else
// bits 0-8 = bin + 1 and bits 9-15 = voxel + 1 of a brick pixel (0 = none). _VgPixelBinsValid = 0: no classification
// this frame (a placeholder is bound), every pixel takes its own bin test. As Nanite shades each pixel once (shade
// binning), a bin draw skips the pixels of the other bins of its tiles before their record loads, and a brick pixel
// takes the voxel that the classification found.
Texture2D<uint> _VgPixelBins;
uint _VgPixelBinsValid;
// True when the caller knows that the pixel is in the bin _VgResolveBin (a pixel of the bin's pixel list,
// LoogaFoliageVgShadeKernel.hlsl). Then the pixel skips the bin tests, and its visibility and bin code load together: each
// test waited for the read before it.
static bool VgResolveBinKnown = false;

bool VgLoadResolvePixel(float2 pixel, out VgResolvePixel p)
{
    // One exit: FXC reports an early return as a possibly uninitialized value.
    p = (VgResolvePixel)0;
    bool loaded = false;
    bool otherBin = false;
    uint binCode = 0u;
    uint2 visibility = uint2(0u, 0u);
    bool known = VgResolveBinKnown;
    [branch]
    if (known)
    {
        binCode = _VgPixelBinsValid != 0u ? _VgPixelBins.Load(int3((int2)pixel, 0)) : 0u;
        visibility = VgLoadVisibility((uint2)pixel);
    }
    else
    {
        [branch]
        if (_VgResolveMode == VG_RESOLVE_TILES && _VgPixelBinsValid != 0u)
        {
            binCode = _VgPixelBins.Load(int3((int2)pixel, 0));
            otherBin = binCode != 0u && (binCode & 511u) - 1u != _VgResolveBin;
        }
        [branch]
        if (!otherBin)
        {
            visibility = VgLoadVisibility((uint2)pixel);
        }
    }
    // A small shader leaves out a pixel of the other kind. The pixel lists hold none.
#if defined(LOOGA_VG_VOXELS)
    [branch]
    if (visibility.x != 0u && VgIsBrickId(visibility.x))
    {
        loaded = VgLoadBrickPixel(pixel, visibility, binCode >> 9, p);
    }
    // A constant, so the compiler leaves out the triangle code of the functions below.
    p.isBrick = true;
#else
    #if defined(LOOGA_VG_TRIANGLES)
    if (VgIsBrickId(visibility.x)) visibility.x = 0u;
    #endif
    [branch]
    if (visibility.x != 0u)
    {
    #if !defined(LOOGA_VG_TRIANGLES)
        [branch]
        if (VgIsBrickId(visibility.x))
        {
            loaded = VgLoadBrickPixel(pixel, visibility, binCode >> 9, p);
        }
        else
    #endif
        {
            p.visibleEntry = (visibility.x >> 7) - 1u;
            p.clusterTriangle = visibility.x & 127u;
            p.depth = asfloat(visibility.y);
            uint3 visible = _VgVisible.Load3(VgEntryAddress(p.visibleEntry));
            p.instanceSlot = visible.x;
            p.clusterId = visible.y;
#if !defined(VG_RESOLVE_ASSEMBLY_VARIANTS) || defined(LOOGA_VG_ASSEMBLIES)
            p.card = visible.z;
#endif
            // A part cluster carries the slot of its part (VgMeshBuilder.BuildAssembly).
            p.materialSlot = VgTriangleMaterialSlot(p.clusterId, p.clusterTriangle);
            // Another bin shades this pixel: skip it before the full record loads.
            loaded = true;
            [branch]
            if (!known && _VgResolveMode != VG_RESOLVE_FULL_SCREEN)
            {
                loaded = VgMaterialBin(VgInstanceMaterialSet(p.instanceSlot), p.materialSlot) == _VgResolveBin;
            }
            [branch]
            if (loaded)
            {
                VgLoadTrianglePixel(pixel, p);
            }
        }
    }
#endif
    return loaded;
}

// A vertex channel of the triangle, interpolated at the pixel. The normal channel gives the object-space normal: use
// VgResolveNormalWS for the world normal. The value is what a mesh draw gives the vertex input, so both paths look the
// same: a missing UV channel reads the nearest lower UV channel, a channel with fewer components has w = 1, and a
// missing channel gets the default of VgMissingVertexInput (for example white for the color).
// It searches and reads the channel again: a shader that always needs a channel reads it with VgResolveInput.
VgAttribute VgResolveMeshAttribute(VgResolvePixel p, uint channel);

VgAttribute VgResolveAttribute(VgResolvePixel p, uint channel)
{
    VgAttribute attribute;
    [branch]
    if (p.card != 0u)
    {
        attribute = VgInterpolate(p, VgResolveCardInput(p, channel, p.locals.x),
            VgResolveCardInput(p, channel, p.locals.y), VgResolveCardInput(p, channel, p.locals.z));
    }
    else
    {
        attribute = VgResolveMeshAttribute(p, channel);
    }
    return attribute;
}

// The corner values of a channel of VgResolveChannels. channel: a constant, not the normal (VgResolveNormal).
VgCorners VgResolveInputCorners(VgResolvePixel p, uint channel)
{
    VgCorners corners = p.inputs.uv0;
    if (channel == VG_CHANNEL_COLOR) corners = p.inputs.color;
    if (channel == VG_CHANNEL_UV1) corners = p.inputs.uv1;
    if (channel == VG_CHANNEL_UV2) corners = p.inputs.uv2;
    if (channel == VG_CHANNEL_UV3) corners = p.inputs.uv3;
    return corners;
}

// VgResolveAttribute for a channel of VgResolveChannels, from the values that VgLoadResolvePixel read.
VgAttribute VgResolveInput(VgResolvePixel p, uint channel)
{
    VgCorners corners = VgResolveInputCorners(p, channel);
    VgAttribute attribute = (VgAttribute)0;
    attribute.value = corners.corner0;
    if ((p.inputs.found & VG_CHANNEL_BIT(channel)) != 0u)
    {
        attribute = VgInterpolate(p, corners.corner0, corners.corner1, corners.corner2);
        if (p.isBrick && channel >= VG_CHANNEL_UV0)
        {
            // The UV footprint of the voxel (VgResolveMeshAttribute).
            attribute.dx = float4(p.voxel.uvSpread, 0.0, 0.0, 0.0);
            attribute.dy = float4(0.0, p.voxel.uvSpread, 0.0, 0.0);
        }
    }
    return attribute;
}

// VgResolveAttribute of a cluster vertex or brick voxel (no card).
VgAttribute VgResolveMeshAttribute(VgResolvePixel p, uint channel)
{
    VgAttributeLayout layout = VgFindVertexInput(p.meshSlot, p.mesh, p.clusterIndex, channel);
    VgAttribute attribute = (VgAttribute)0;
    if (layout.found)
    {
        attribute = VgInterpolate(p, VgReadAttribute(p.cluster, layout, p.locals.x),
            VgReadAttribute(p.cluster, layout, p.locals.y), VgReadAttribute(p.cluster, layout, p.locals.z));
        if (p.isBrick && channel >= VG_CHANNEL_UV0)
        {
            // The UVs that one voxel covers (at most about one pixel): its UV spread, as a footprint on both axes.
            attribute.dx = float4(p.voxel.uvSpread, 0.0, 0.0, 0.0);
            attribute.dy = float4(0.0, p.voxel.uvSpread, 0.0, 0.0);
        }
    }
    else
    {
        attribute.value = VgMissingVertexInput(p.meshSlot, p.mesh, p.clusterIndex, channel);
    }
    return attribute;
}

// True for a voxel brick pixel, with its voxel values (coverage, material slot, agreement, UV spread).
bool VgResolveIsBrick(VgResolvePixel p)
{
    return p.isBrick;
}

VgVoxel VgResolveVoxel(VgResolvePixel p)
{
    return p.voxel;
}

// The leaf axis of a brick voxel in world space, turned to the viewer (a two-sided card has an axis, not a side).
float3 VgResolveBrickNormalWS(VgResolvePixel p)
{
    float3 axis = (p.inputs.found & VG_CHANNEL_BIT(VG_CHANNEL_NORMAL)) != 0u ?
        SafeNormalize(mul(p.inputs.normal.corner0.xyz, (float3x3)p.instance.worldToObject)) : float3(0.0, 1.0, 0.0);
    float3 toViewer = VgCameraViewer().w > 0.5 ? VgCameraViewer().xyz - p.positionWS : VgCameraViewer().xyz;
    return dot(axis, toViewer) >= 0.0 ? axis : -axis;
}

// True when the mesh of the pixel has the vertex channel. A rigid part has its own channels and its instance constants.
bool VgResolveHasAttribute(VgResolvePixel p, uint channel)
{
    if (p.card != 0u && VgIsRigidRecord(p.cardChannels))
    {
        bool constant = channel == VG_CHANNEL_COLOR ? (p.cardChannels & 1u) != 0u :
            channel >= VG_CHANNEL_UV0 && (p.cardChannels & (2u << min(channel - VG_CHANNEL_UV0, 3u))) != 0u;
        return constant || VgFindAttribute(p.meshSlot, p.mesh, p.clusterIndex, channel).found;
    }
    if (p.card != 0u)
    {
        return channel == VG_CHANNEL_NORMAL || channel == VG_CHANNEL_NORMAL_W ? (p.cardChannels & VG_CARD_NORMALS) != 0u :
            channel == VG_CHANNEL_COLOR ? (p.cardChannels & VG_CARD_COLORS) != 0u :
            channel == VG_CHANNEL_UV0 || (channel > VG_CHANNEL_UV0 &&
            (p.cardChannels & (VG_CARD_UV0 << (channel - VG_CHANNEL_UV0))) != 0u);
    }
    return VgFindAttribute(p.meshSlot, p.mesh, p.clusterIndex, channel).found;
}

// The per-instance custom data of the pixel's instance (VgInstance.CustomData, VgScene.SetCustomData). A mesh draw of
// the same material has no such value: give it the same data in another way (for example a property block).
float4 VgResolveCustomData(VgResolvePixel p)
{
    return VgInstanceCustomData(p.instanceSlot);
}

// True when the pixel shows the front face of its triangle (SV_IsFrontFace of a mesh draw). Only a two-sided instance
// shows back faces (VgScene.IsTwoSided).
bool VgResolveFrontFace(VgResolvePixel p)
{
    // A brick voxel normal already faces the viewer.
    return p.isBrick || (p.instance.flags & VG_TWO_SIDED) == 0u ||
        !VgFacesAwayWS(p.cornerWS0, p.cornerWS1, p.cornerWS2, p.instance.flags, VgCameraViewer());
}

// VgResolveNormalWS with its change for one pixel step to the right and down (for example for specular anti-aliasing,
// which a mesh pass computes from ddx and ddy of the normal).
VgAttribute VgResolveNormal(VgResolvePixel p)
{
    VgAttribute normal = (VgAttribute)0;
    if (p.isBrick)
    {
        normal.value = float4(VgResolveBrickNormalWS(p), 0.0);
    }
    else
    {
        float3x3 worldToObject = (float3x3)p.instance.worldToObject;
        float3 normal0 = SafeNormalize(mul(p.inputs.normal.corner0.xyz, worldToObject));
        float3 normal1 = SafeNormalize(mul(p.inputs.normal.corner1.xyz, worldToObject));
        float3 normal2 = SafeNormalize(mul(p.inputs.normal.corner2.xyz, worldToObject));
        normal = VgInterpolate(p, float4(normal0, 0.0), float4(normal1, 0.0), float4(normal2, 0.0));
    }
    return normal;
}

// A world tangent frame for normal maps from the triangle itself, as the implicit tangents of Nanite (virtual geometry
// stores no tangents): xyz is the direction in which u of the UV channel grows on the triangle, made orthogonal to the
// normal; w is the sign for the bitangent cross(normal, xyz) * w, which points where v grows. The sign is in world space,
// so a mirrored instance needs no extra sign. Inside a triangle the frame matches mesh tangents (MikkTSpace); at the
// triangle edges it changes, where mesh tangents interpolate. A triangle without UV area gets any orthogonal tangent.
float4 VgResolveTriangleTangent(VgResolvePixel p, float2 uv0, float2 uv1, float2 uv2, float3 normalWS)
{
    float3 edge1 = p.cornerWS1 - p.cornerWS0;
    float3 edge2 = p.cornerWS2 - p.cornerWS0;
    float2 step1 = uv1 - uv0;
    float2 step2 = uv2 - uv0;
    float determinant = step1.x * step2.y - step2.x * step1.y;
    // The position change per unit of u and of v, up to the positive factor 1 / |determinant|.
    float side = determinant < 0.0 ? -1.0 : 1.0;
    float3 alongU = (edge1 * step2.y - edge2 * step1.y) * side;
    float3 alongV = (edge2 * step1.x - edge1 * step2.x) * side;
    float3 normal = SafeNormalize(normalWS);
    float3 tangent = alongU - normal * dot(normal, alongU);
    if (abs(determinant) < 1e-12 || dot(tangent, tangent) < 1e-20)
    {
        tangent = cross(abs(normal.y) < 0.99 ? float3(0.0, 1.0, 0.0) : float3(1.0, 0.0, 0.0), normal);
        alongV = cross(normal, tangent);
    }
    tangent = normalize(tangent);
    return float4(tangent, dot(cross(normal, tangent), alongV) < 0.0 ? -1.0 : 1.0);
}

// VgResolveTriangleTangent with the UV0 that VgLoadResolvePixel read (VgResolveChannels).
float4 VgResolveTriangleTangent(VgResolvePixel p, float3 normalWS)
{
    return VgResolveTriangleTangent(p, p.inputs.uv0.corner0.xy, p.inputs.uv0.corner1.xy, p.inputs.uv0.corner2.xy,
        normalWS);
}

// The world normal at the pixel, as a mesh vertex shader and the interpolation give it: each corner normal goes to
// world space with the inverse transpose of the instance matrix (correct for scale and mirroring) and is normalized,
// then the weights interpolate them. The result is not normalized again.
float3 VgResolveNormalWS(VgResolvePixel p)
{
    float3 normal;
    if (p.isBrick)
    {
        normal = VgResolveBrickNormalWS(p);
    }
    else
    {
        float3x3 worldToObject = (float3x3)p.instance.worldToObject;
        float3 normal0 = SafeNormalize(mul(p.inputs.normal.corner0.xyz, worldToObject));
        float3 normal1 = SafeNormalize(mul(p.inputs.normal.corner1.xyz, worldToObject));
        float3 normal2 = SafeNormalize(mul(p.inputs.normal.corner2.xyz, worldToObject));
        normal = normal0 * p.weights.x + normal1 * p.weights.y + normal2 * p.weights.z;
    }
    return normal;
}

// A small integer hash for the debug colors.
half3 VgHashColor(uint key)
{
    uint hash = key * 747796405u + 2891336453u;
    hash = ((hash >> ((hash >> 28u) + 4u)) ^ hash) * 277803737u;
    hash = (hash >> 22u) ^ hash;
    return half3(hash & 255u, (hash >> 8) & 255u, (hash >> 16) & 255u) / 255.0h;
}

// The debug color of a pixel, with the same keys as the VgDebug pass of Hidden/Looga/Virtual Geometry: 1 cluster,
// 2 level, 3 instance, 4 triangle, 5 raster path (blue software, orange hardware), 6 occlusion pass (green main pass,
// red post pass).
half3 VgResolveDebugColor(VgResolvePixel p, int view)
{
    uint list = VgEntryList(p.visibleEntry);
    if (view == 5) return list % 4u == 3u ? half3(0.15h, 0.35h, 0.95h) : half3(0.95h, 0.55h, 0.1h);
    if (view == 6) return list >= 4u ? half3(0.9h, 0.1h, 0.1h) : half3(0.1h, 0.8h, 0.15h);

    uint key = view == 1 ? p.instanceSlot * 7919u + p.clusterIndex : view == 2 ? (p.cluster.level & 255u) * 977u + 3u :
        view == 3 ? p.instanceSlot : p.clusterIndex * 131u + p.clusterTriangle;
    return VgHashColor(key);
}

#endif
