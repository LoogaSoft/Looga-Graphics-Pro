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

#include "Packages/com.loogasoft.loogagraphicspro/VirtualGeometry/Rendering/ShaderLibrary/LoogaVgData.hlsl"

// The visible cluster lists of the camera view (instance slot, VgClusterId for each entry). VgCameraRenderer binds them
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
    // The world positions of the three corners.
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
};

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

// Loads the visible triangle of a pixel and computes its weights and world position. False when no virtual geometry
// covers the pixel. pixel is SV_POSITION.xy (the pixel center).
bool VgLoadResolvePixel(float2 pixel, out VgResolvePixel p)
{
    p = (VgResolvePixel)0;
    uint2 visibility = VgLoadVisibility((uint2)pixel);
    if (visibility.x == 0u) return false;

    p.visibleEntry = (visibility.x >> 7) - 1u;
    p.clusterTriangle = visibility.x & 127u;
    p.depth = asfloat(visibility.y);
    uint2 visible = _VgVisible.Load2(p.visibleEntry * 8u);
    p.instanceSlot = visible.x;
    p.clusterId = visible.y;
    p.materialSlot = VgTriangleMaterialSlot(p.clusterId, p.clusterTriangle);
    // Another bin shades this pixel: skip it before the full record loads.
    if (_VgResolveMode != VG_RESOLVE_FULL_SCREEN &&
        VgMaterialBin(VgInstanceMaterialSet(p.instanceSlot), p.materialSlot) != _VgResolveBin)
    {
        return false;
    }

    p.instance = VgLoadInstance(p.instanceSlot);
    p.cluster = VgLoadCluster(p.clusterId);
    p.meshSlot = p.instance.mesh;
    p.mesh = VgLoadMesh(p.meshSlot);
    p.clusterIndex = p.clusterId - p.mesh.clusterStart / VG_CLUSTER_WORDS;
    p.locals = VgClusterTriangle(p.cluster, p.clusterTriangle);

    // The weights do not depend on the corner order, so a mirrored instance needs no corner swap here.
    p.cornerWS0 = mul(p.instance.objectToWorld, float4(VgClusterPosition(p.cluster, p.locals.x), 1.0)).xyz;
    p.cornerWS1 = mul(p.instance.objectToWorld, float4(VgClusterPosition(p.cluster, p.locals.y), 1.0)).xyz;
    p.cornerWS2 = mul(p.instance.objectToWorld, float4(VgClusterPosition(p.cluster, p.locals.z), 1.0)).xyz;
    // The same view-projection matrix (with the TAA jitter) as the visibility raster.
    VgBarycentricDerivatives(TransformWorldToHClip(p.cornerWS0), TransformWorldToHClip(p.cornerWS1),
        TransformWorldToHClip(p.cornerWS2), pixel, _ScaledScreenParams.xy, p.weights, p.weightsDx, p.weightsDy);
    VgAttribute position = VgInterpolate(p, float4(p.cornerWS0, 0.0), float4(p.cornerWS1, 0.0),
        float4(p.cornerWS2, 0.0));
    p.positionWS = position.value.xyz;
    p.positionDx = position.dx.xyz;
    p.positionDy = position.dy.xyz;
    return true;
}

// A vertex channel of the triangle, interpolated at the pixel. The normal channel gives the object-space normal: use
// VgResolveNormalWS for the world normal. The value is what a mesh draw gives the vertex input, so both paths look the
// same: a missing UV channel reads the nearest lower UV channel, a channel with fewer components has w = 1, and a
// missing channel gets the default of VgMissingVertexInput (for example white for the color).
VgAttribute VgResolveAttribute(VgResolvePixel p, uint channel)
{
    VgAttributeLayout layout = VgFindVertexInput(p.meshSlot, p.mesh, p.clusterIndex, channel);
    if (!layout.found)
    {
        VgAttribute missing = (VgAttribute)0;
        missing.value = VgMissingVertexInput(p.meshSlot, p.mesh, p.clusterIndex, channel);
        return missing;
    }
    return VgInterpolate(p, VgReadAttribute(p.cluster, layout, p.locals.x), VgReadAttribute(p.cluster, layout, p.locals.y),
        VgReadAttribute(p.cluster, layout, p.locals.z));
}

// True when the mesh of the pixel has the vertex channel.
bool VgResolveHasAttribute(VgResolvePixel p, uint channel)
{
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
    return (p.instance.flags & VG_TWO_SIDED) == 0u ||
        !VgFacesAwayWS(p.cornerWS0, p.cornerWS1, p.cornerWS2, p.instance.flags, VgCameraViewer());
}

// VgResolveNormalWS with its change for one pixel step to the right and down (for example for specular anti-aliasing,
// which a mesh pass computes from ddx and ddy of the normal).
VgAttribute VgResolveNormal(VgResolvePixel p)
{
    VgAttributeLayout layout = VgFindAttribute(p.meshSlot, p.mesh, p.clusterIndex, VG_CHANNEL_NORMAL);
    float3x3 worldToObject = (float3x3)p.instance.worldToObject;
    float3 normal0 = SafeNormalize(mul(VgReadAttribute(p.cluster, layout, p.locals.x).xyz, worldToObject));
    float3 normal1 = SafeNormalize(mul(VgReadAttribute(p.cluster, layout, p.locals.y).xyz, worldToObject));
    float3 normal2 = SafeNormalize(mul(VgReadAttribute(p.cluster, layout, p.locals.z).xyz, worldToObject));
    return VgInterpolate(p, float4(normal0, 0.0), float4(normal1, 0.0), float4(normal2, 0.0));
}

// A world tangent frame for normal maps from the triangle itself, as the implicit tangents of Nanite (virtual geometry
// stores no tangents): xyz is the direction in which u of the UV channel grows on the triangle, made orthogonal to the
// normal; w is the sign for the bitangent cross(normal, xyz) * w, which points where v grows. The sign is in world space,
// so a mirrored instance needs no extra sign. Inside a triangle the frame matches mesh tangents (MikkTSpace); at the
// triangle edges it changes, where mesh tangents interpolate. A triangle without UV area gets any orthogonal tangent.
float4 VgResolveTriangleTangent(VgResolvePixel p, uint uvChannel, float3 normalWS)
{
    float2 uv0 = 0.0;
    float2 uv1 = 0.0;
    float2 uv2 = 0.0;
    VgAttributeLayout layout = VgFindVertexInput(p.meshSlot, p.mesh, p.clusterIndex, uvChannel);
    if (layout.found)
    {
        uv0 = VgReadAttribute(p.cluster, layout, p.locals.x).xy;
        uv1 = VgReadAttribute(p.cluster, layout, p.locals.y).xy;
        uv2 = VgReadAttribute(p.cluster, layout, p.locals.z).xy;
    }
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

// The world normal at the pixel, as a mesh vertex shader and the interpolation give it: each corner normal goes to
// world space with the inverse transpose of the instance matrix (correct for scale and mirroring) and is normalized,
// then the weights interpolate them. The result is not normalized again.
float3 VgResolveNormalWS(VgResolvePixel p)
{
    VgAttributeLayout layout = VgFindAttribute(p.meshSlot, p.mesh, p.clusterIndex, VG_CHANNEL_NORMAL);
    float3x3 worldToObject = (float3x3)p.instance.worldToObject;
    float3 normal0 = SafeNormalize(mul(VgReadAttribute(p.cluster, layout, p.locals.x).xyz, worldToObject));
    float3 normal1 = SafeNormalize(mul(VgReadAttribute(p.cluster, layout, p.locals.y).xyz, worldToObject));
    float3 normal2 = SafeNormalize(mul(VgReadAttribute(p.cluster, layout, p.locals.z).xyz, worldToObject));
    return normal0 * p.weights.x + normal1 * p.weights.y + normal2 * p.weights.z;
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
    uint list = p.visibleEntry / _VgMaxVisible;
    if (view == 5) return list % 4u == 3u ? half3(0.15h, 0.35h, 0.95h) : half3(0.95h, 0.55h, 0.1h);
    if (view == 6) return list >= 4u ? half3(0.9h, 0.1h, 0.1h) : half3(0.1h, 0.8h, 0.15h);

    uint key = view == 1 ? p.instanceSlot * 7919u + p.clusterIndex : view == 2 ? p.cluster.level * 977u + 3u :
        view == 3 ? p.instanceSlot : p.clusterIndex * 131u + p.clusterTriangle;
    return VgHashColor(key);
}

#endif
