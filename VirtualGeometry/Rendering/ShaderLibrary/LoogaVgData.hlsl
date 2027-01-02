#ifndef LOOGA_VG_DATA_INCLUDED
#define LOOGA_VG_DATA_INCLUDED

// Looga virtual geometry: the GPU scene buffers of VgScene and the decoding of the compact cluster format of
// VgMeshData. VgMeshDecoder (C#) is the CPU reference of these functions. The scene buffers are read as 16-byte rows
// (StructuredBuffer<uint4>), so that a record row is one 128-bit load (a raw Load4 has no known alignment, so the driver
// can split it into four 32-bit loads: GPU profile 2026-11-19, memory-instruction throttle in the selection). The bit
// streams of the mesh pool are read as rows too (VgMeshWord, VgMeshWords2, VgMeshWords4): the pool has no raw view,
// because Unity gives a buffer with raw and structured targets a structured view of only (4 x size) mod 4 GiB bytes
// from a size of 1 GiB (Unity 6000.3, D3D12, measured 2026-12-10).

// Clusters (32 words each) and the bit-packed streams of all resident meshes.
StructuredBuffer<uint4> _VgMeshRows;
// VG_MESH_ENTRY_WORDS words for each mesh slot.
StructuredBuffer<uint4> _VgMeshTableRows;
// VG_INSTANCE_WORDS words for each instance slot.
StructuredBuffer<uint4> _VgInstanceRows;
// Instance ranges (VgScene.AddRange): GPU-written instances of the shared instance store (Looga Instancing
// InstanceStore), as Unreal GPU Scene ranges. A slot of VG_RANGE_BASE or more is a range slot. Its range entry gives
// the shared data, and the store gives its matrices and its slot state. The CPU keeps no record for it.
// VG_RANGE_ROWS rows for each range (VgScene.RangeWords): row 0 the instance tail (mesh slot, material set, flags,
// rendering layers); row 1 the byte addresses of the first object-to-world and world-to-object matrix, the first slot
// state and the first range slot (relative to VG_RANGE_BASE); row 2 the bounds center and the count; row 3 the bounds
// extents and the largest instance scale; row 4 the range wind (LoogaVgWind.hlsl VgRangeWind); row 5 the camera view
// rules (VgRangeView: distance, fade width, thinning start, far density; distance 0: no rules); row 6 x the density.
StructuredBuffer<uint4> _VgRanges;
// The range of each range slot (index slot - VG_RANGE_BASE).
StructuredBuffer<uint> _VgRangeOfSlot;
// The store: 3 x 4 matrices of 12 floats (four columns of three rows), and two words of slot state for each slot (bit 0
// of x: the instance is live).
ByteAddressBuffer _VgStoreData;
StructuredBuffer<uint2> _VgStoreSlots;

#define VG_INSTANCE_WORDS 32u
#define VG_MESH_ENTRY_WORDS 32u
#define VG_CLUSTER_WORDS 32u
// Rows (16 bytes) of one record.
#define VG_INSTANCE_ROWS 8u
#define VG_MESH_ENTRY_ROWS 8u
#define VG_CLUSTER_ROWS 8u
#define VG_DEAD_MESH 0xFFFFFFFFu
// The first range slot (VgScene.RangeSlotBase).
#define VG_RANGE_BASE 0x01000000u
#define VG_RANGE_ROWS 7u
// The bytes of one store matrix.
#define VG_STORE_MATRIX_BYTES 48u
#define VG_CAST_SHADOWS 1u
#define VG_MIRRORED 2u
// Shadow bias along the light only (VgInstance.ShadowBiasAlongLight).
#define VG_SHADOW_ALONG_LIGHT 4u
// The materials of the instance are masked (VgScene.MaskedFlag): its clusters go to the masked list of the pass.
#define VG_MASKED 8u
// The instance draws both faces (VgScene.TwoSidedFlag): the rasters keep the triangles that face away from the view.
#define VG_TWO_SIDED 16u
// The shadow normal bias of URP ApplyShadowBias (VgScene.UrpShadowBiasFlag): also a corner that faces away from the light
// gets the normal inset.
#define VG_SHADOW_URP_BIAS 32u
// Each masked material of the instance has a software alpha pass (VgScene.MaskedSoftwareFlag): its small clusters take
// the software raster of the camera views, with the alpha test of their material (LoogaVgRaster.compute).
#define VG_MASKED_SOFTWARE 64u

// The normal inset of a shadow caster corner (a negative distance along the normal). facing: dot of the light direction
// and the normal. The default leaves a corner that faces away from the light without inset (NdotL already darkens it,
// the rule of the Looga rock face casters); with VG_SHADOW_URP_BIAS it is the inset of URP ApplyShadowBias.
float VgShadowNormalInset(uint flags, float facing, float normalBias)
{
    return (flags & VG_SHADOW_URP_BIAS) != 0u ? (1.0 - saturate(facing)) * normalBias :
        (facing > 0.0 ? (1.0 - facing) * normalBias : 0.0);
}

struct VgInstanceRecord
{
    float4x4 objectToWorld;
    float4x4 worldToObject;
    uint mesh;
    uint materialSet;
    uint flags;
    uint renderingLayers;
};

struct VgMeshEntry
{
    uint clusterStart;
    uint clusterCount;
    uint positionBase;
    uint attributeBase;
    uint rangeBase;
    uint triangleBase;
    uint componentCount;
    uint rangeStride;
    float3 boxCenter;
    float positionStep;
    float3 boxExtent;
    // The vertex field count (bits 0 to 7 of mesh table word 15).
    uint fieldCount;
    float4 sphere;
    // The smallest LOD error of the voxel clusters (VgCluster.IsBrick), in object units: a cut below it has no voxel
    // cluster. VgScene.NoBrickError when the mesh has no voxel clusters; 0 in a zeroed row (no cut limit).
    float brickError;
    // Geometry streaming (mesh table word 31): the first pool word of the cluster states + 1, or 0 when all clusters of
    // the mesh are resident (VgClusterState).
    uint stateBase;
    // Geometry streaming (bits 8 to 31 of mesh table word 15): the first request stamp of the mesh + 1, or 0. A cluster
    // sends its request once in a frame (LoogaVgCull.compute RequestChildren).
    uint stampBase;
};

// The streaming state of a cluster of a streamed mesh (VgScene geometry streaming, one word for each cluster): bit 0 the
// cluster is resident (all pages of its group are), bit 1 it is a streaming leaf (the group it was made from is not
// resident: it draws also above the error limit, as Unreal NANITE_CLUSTER_FLAG_STREAMING_LEAF), bits 8 to 31 the pool
// slot + 1 of its page (0 for a root page, which is always resident).
#define VG_STATE_RESIDENT 1u
#define VG_STATE_STREAMING_LEAF 2u
#define VG_STATE_SLOT_SHIFT 8u

// The GPU copy of a VgCluster record (VgScene): self-contained, so the rasters need no mesh table entry. The position,
// attribute and triangle starts are absolute words in _VgMeshRows, and the last word (the group on the CPU) holds the
// grid step of the mesh.
struct VgClusterRecord
{
    float4 sphere;
    float4 lodSphere;
    float4 parentSphere;
    float3 boxCenter;
    float lodError;
    float3 boxExtent;
    float parentError;
    int3 gridMin;
    uint packing;
    uint positionStart;
    uint attributeStart;
    uint vertexCount;
    uint triangleStart;
    uint triangleCount;
    uint level;
    uint materialMask;
    float positionStep;
    // The longest triangle edge in object units, 0 when it is not known (VgCluster.LongestEdgeSteps).
    float longestEdge;
};

// The first row of the range entry of a range slot.
uint VgRangeRow(uint slot)
{
    return _VgRangeOfSlot[slot - VG_RANGE_BASE] * VG_RANGE_ROWS;
}

// A store matrix as a 4 x 4 matrix. The store keeps the columns: (m00 m10 m20 m01) (m11 m21 m02 m12) (m22 m03 m13 m23).
float4x4 VgLoadStoreMatrix(uint address)
{
    float4 a = asfloat(_VgStoreData.Load4(address));
    float4 b = asfloat(_VgStoreData.Load4(address + 16u));
    float4 c = asfloat(_VgStoreData.Load4(address + 32u));
    return float4x4(float4(a.x, a.w, b.z, c.y), float4(a.y, b.x, b.w, c.z), float4(a.z, b.y, c.x, c.w),
        float4(0.0, 0.0, 0.0, 1.0));
}

// The record of a range slot: the shared data of its range and the matrices of its store slot. The mirrored flag comes
// from the matrix, as the CPU sets it for an instance record.
VgInstanceRecord VgLoadRangeInstance(uint slot)
{
    uint row = VgRangeRow(slot);
    uint4 tail = _VgRanges[row];
    uint4 store = _VgRanges[row + 1u];
    uint offset = (slot - VG_RANGE_BASE - store.w) * VG_STORE_MATRIX_BYTES;
    VgInstanceRecord record;
    record.objectToWorld = VgLoadStoreMatrix(store.x + offset);
    record.worldToObject = VgLoadStoreMatrix(store.y + offset);
    record.mesh = tail.x;
    record.materialSet = tail.y;
    record.flags = tail.z | (determinant((float3x3)record.objectToWorld) < 0.0 ? VG_MIRRORED : 0u);
    record.renderingLayers = tail.w;
    return record;
}

VgInstanceRecord VgLoadInstance(uint slot)
{
    VgInstanceRecord record;
    [branch]
    if (slot >= VG_RANGE_BASE)
    {
        record = VgLoadRangeInstance(slot);
    }
    else
    {
        uint row = slot * VG_INSTANCE_ROWS;
        record.objectToWorld = float4x4(asfloat(_VgInstanceRows[row]), asfloat(_VgInstanceRows[row + 1u]),
            asfloat(_VgInstanceRows[row + 2u]), float4(0.0, 0.0, 0.0, 1.0));
        record.worldToObject = float4x4(asfloat(_VgInstanceRows[row + 3u]), asfloat(_VgInstanceRows[row + 4u]),
            asfloat(_VgInstanceRows[row + 5u]), float4(0.0, 0.0, 0.0, 1.0));
        uint4 tail = _VgInstanceRows[row + 6u];
        record.mesh = tail.x;
        record.materialSet = tail.y;
        record.flags = tail.z;
        record.renderingLayers = tail.w;
    }
    return record;
}

// The mesh slot of an instance only (the cull reads it before the whole record). A range slot past the count of its
// range, or with an inactive slot state, is dead.
uint VgInstanceMesh(uint slot)
{
    uint mesh;
    [branch]
    if (slot >= VG_RANGE_BASE)
    {
        uint row = VgRangeRow(slot);
        uint4 store = _VgRanges[row + 1u];
        uint local = slot - VG_RANGE_BASE - store.w;
        bool live = local < _VgRanges[row + 2u].w && (_VgStoreSlots[store.z + local].x & 1u) != 0u;
        mesh = live ? _VgRanges[row].x : VG_DEAD_MESH;
    }
    else
    {
        mesh = _VgInstanceRows[slot * VG_INSTANCE_ROWS + 6u].x;
    }
    return mesh;
}

// The custom data of an instance (VgInstance.CustomData). VgLoadInstance does not read it, so only its readers pay the
// load. Range slots have no custom data (0).
float4 VgInstanceCustomData(uint slot)
{
    float4 data = 0.0;
    [branch]
    if (slot < VG_RANGE_BASE)
    {
        data = asfloat(_VgInstanceRows[slot * VG_INSTANCE_ROWS + 7u]);
    }
    return data;
}

VgMeshEntry VgLoadMesh(uint slot)
{
    uint row = slot * VG_MESH_ENTRY_ROWS;
    uint4 row0 = _VgMeshTableRows[row];
    uint4 row1 = _VgMeshTableRows[row + 1u];
    uint4 row2 = _VgMeshTableRows[row + 2u];
    uint4 row3 = _VgMeshTableRows[row + 3u];
    VgMeshEntry mesh;
    mesh.clusterStart = row0.x;
    mesh.clusterCount = row0.y;
    mesh.positionBase = row0.z;
    mesh.attributeBase = row0.w;
    mesh.rangeBase = row1.x;
    mesh.triangleBase = row1.y;
    mesh.componentCount = row1.z;
    mesh.rangeStride = row1.w;
    mesh.boxCenter = asfloat(row2.xyz);
    mesh.positionStep = asfloat(row2.w);
    mesh.boxExtent = asfloat(row3.xyz);
    mesh.fieldCount = row3.w & 0xFFu;
    mesh.stampBase = row3.w >> 8;
    mesh.sphere = asfloat(_VgMeshTableRows[row + 4u]);
    // Rows 5 and 6 hold the vertex fields (VgFindAttribute).
    uint4 row7 = _VgMeshTableRows[row + 7u];
    mesh.brickError = asfloat(row7.x);
    mesh.stateBase = row7.w;
    return mesh;
}

// The first row of a cluster record in _VgMeshRows.
uint VgClusterRow(VgMeshEntry mesh, uint index)
{
    return mesh.clusterStart / 4u + index * VG_CLUSTER_ROWS;
}

// The global index of a cluster. VgScene starts each mesh range at a multiple of VG_CLUSTER_WORDS words. The visible
// and deferred cluster lists hold this index.
uint VgClusterId(VgMeshEntry mesh, uint index)
{
    return mesh.clusterStart / VG_CLUSTER_WORDS + index;
}

VgClusterRecord VgLoadCluster(uint clusterId)
{
    uint row = clusterId * VG_CLUSTER_ROWS;
    VgClusterRecord cluster;
    cluster.sphere = asfloat(_VgMeshRows[row]);
    cluster.lodSphere = asfloat(_VgMeshRows[row + 1u]);
    cluster.parentSphere = asfloat(_VgMeshRows[row + 2u]);
    uint4 row3 = _VgMeshRows[row + 3u];
    uint4 row4 = _VgMeshRows[row + 4u];
    uint4 row5 = _VgMeshRows[row + 5u];
    uint4 row6 = _VgMeshRows[row + 6u];
    uint4 row7 = _VgMeshRows[row + 7u];
    cluster.boxCenter = asfloat(row3.xyz);
    cluster.lodError = asfloat(row3.w);
    cluster.boxExtent = asfloat(row4.xyz);
    cluster.parentError = asfloat(row4.w);
    cluster.gridMin = asint(row5.xyz);
    cluster.packing = row5.w;
    cluster.positionStart = row6.x;
    cluster.attributeStart = row6.y;
    cluster.vertexCount = row6.z;
    cluster.triangleStart = row6.w;
    // Bits 0 to 7 the triangle count, bits 8 to 31 the longest edge in grid steps (VgCluster.TriangleWord).
    cluster.triangleCount = row7.x & 0xFFu;
    // Bits 0 to 7 the level, bits 8 to 31 the card index + 1 of an assembly card cluster (VgCluster.Level).
    cluster.level = row7.y;
    cluster.materialMask = row7.z;
    cluster.positionStep = asfloat(row7.w);
    cluster.longestEdge = (float)(row7.x >> 8) * cluster.positionStep;
    return cluster;
}

// Single fields of a cluster record from its first row (VgClusterRow). The selection reads them before it reads the
// whole record.
float4 VgClusterSphere(uint row)
{
    return asfloat(_VgMeshRows[row]);
}

float4 VgClusterLodSphere(uint row)
{
    return asfloat(_VgMeshRows[row + 1u]);
}

float4 VgClusterParentSphere(uint row)
{
    return asfloat(_VgMeshRows[row + 2u]);
}

float VgClusterLodError(uint row)
{
    return asfloat(_VgMeshRows[row + 3u].w);
}

float VgClusterParentError(uint row)
{
    return asfloat(_VgMeshRows[row + 4u].w);
}

// One word of the mesh pool.
uint VgMeshWord(uint word)
{
    return _VgMeshRows[word >> 2][word & 3u];
}

// Two consecutive words of the mesh pool from any word: a second row only when they cross a row end.
uint2 VgMeshWords2(uint word)
{
    uint row = word >> 2;
    uint lane = word & 3u;
    uint4 low = _VgMeshRows[row];
    if (lane == 3u)
    {
        return uint2(low.w, _VgMeshRows[row + 1u].x);
    }
    return uint2(low[lane], low[lane + 1u]);
}

// Four consecutive words of the mesh pool from any word: a second row when the first word is not at a row start.
uint4 VgMeshWords4(uint word)
{
    uint row = word >> 2;
    uint lane = word & 3u;
    uint4 low = _VgMeshRows[row];
    if (lane == 0u)
    {
        return low;
    }
    uint4 high = _VgMeshRows[row + 1u];
    if (lane == 1u)
    {
        return uint4(low.yzw, high.x);
    }
    if (lane == 2u)
    {
        return uint4(low.zw, high.xy);
    }
    return uint4(low.w, high.xyz);
}

// Reads count bits (0 to 32) at a bit offset from a word of the mesh pool.
uint VgReadBits(uint baseWord, uint bit, uint count)
{
    uint value = 0u;
    if (count != 0u)
    {
        uint word = baseWord + (bit >> 5);
        uint shift = bit & 31u;
        value = VgMeshWord(word) >> shift;
        if (shift + count > 32u)
        {
            value |= VgMeshWord(word + 1u) << (32u - shift);
        }
        value = count >= 32u ? value : value & ((1u << count) - 1u);
    }
    return value;
}

// Reads count bits (0 to 32) at a bit offset of a window of four words that one load read. The field must end in the
// window (bit + count <= 128).
uint VgWindowBits(uint4 window, uint bit, uint count)
{
    uint value = 0u;
    if (count != 0u)
    {
        uint index = bit >> 5;
        uint shift = bit & 31u;
        uint low = window[index];
        uint high = window[min(index + 1u, 3u)];
        // A shift of 32 is not defined, so a field at a word start uses the low word only.
        value = shift == 0u ? low : (low >> shift) | (high << (32u - shift));
        value = count >= 32u ? value : value & ((1u << count) - 1u);
    }
    return value;
}

// The object-space position of a cluster vertex: its grid point times the grid step of the mesh. One load reads the
// three fields (at most 3 x 24 bits after a shift of at most 31 bits).
float3 VgClusterPosition(VgClusterRecord cluster, uint local)
{
    uint3 bits = uint3(cluster.packing & 31u, (cluster.packing >> 5) & 31u, (cluster.packing >> 10) & 31u);
    uint bit = local * (bits.x + bits.y + bits.z);
    uint4 window = VgMeshWords4(cluster.positionStart + (bit >> 5));
    uint shift = bit & 31u;
    uint x = VgWindowBits(window, shift, bits.x);
    uint y = VgWindowBits(window, shift + bits.x, bits.y);
    uint z = VgWindowBits(window, shift + bits.x + bits.y, bits.z);
    return (float3)(cluster.gridMin + int3(x, y, z)) * cluster.positionStep;
}

// The three local vertex indices of a cluster triangle. One load reads them (at most 3 x 9 bits after a shift of at
// most 31 bits).
uint3 VgClusterTriangle(VgClusterRecord cluster, uint clusterTriangle)
{
    uint indexBits = (cluster.packing >> 15) & 15u;
    uint materialBits = (cluster.packing >> 19) & 7u;
    uint bit = clusterTriangle * (3u * indexBits + materialBits);
    uint4 window = uint4(VgMeshWords2(cluster.triangleStart + (bit >> 5)), 0u, 0u);
    uint shift = bit & 31u;
    return uint3(VgWindowBits(window, shift, indexBits), VgWindowBits(window, shift + indexBits, indexBits),
        VgWindowBits(window, shift + 2u * indexBits, indexBits));
}

// The material slot of a cluster triangle. A cluster with one material stores no material bits.
uint VgClusterTriangleMaterial(VgClusterRecord cluster, uint clusterTriangle)
{
    uint indexBits = (cluster.packing >> 15) & 15u;
    uint materialBits = (cluster.packing >> 19) & 7u;
    uint slot;
    if (materialBits == 0u)
    {
        slot = firstbitlow(cluster.materialMask);
    }
    else
    {
        uint bit = clusterTriangle * (3u * indexBits + materialBits) + 3u * indexBits;
        slot = VgReadBits(cluster.triangleStart, bit, materialBits);
    }
    return slot;
}

// The material slot of a cluster triangle from the three rows of the cluster record that hold the bit counts, the
// triangle start and the material mask (the tile classification and the resolve bin test read no other field).
uint VgTriangleMaterialSlot(uint clusterId, uint clusterTriangle)
{
    uint row = clusterId * VG_CLUSTER_ROWS;
    uint packing = _VgMeshRows[row + 5u].w;
    uint materialBits = (packing >> 19) & 7u;
    uint slot;
    if (materialBits == 0u)
    {
        slot = firstbitlow(_VgMeshRows[row + 7u].z);
    }
    else
    {
        uint indexBits = (packing >> 15) & 15u;
        uint bit = clusterTriangle * (3u * indexBits + materialBits) + 3u * indexBits;
        slot = VgReadBits(_VgMeshRows[row + 6u].w, bit, materialBits);
    }
    return slot;
}

// Voxel clusters (VgCluster.IsBrick, VgMeshData, as Unreal Nanite voxel clusters): a cluster without triangles that
// holds 1 to VG_MAX_CLUSTER_BRICKS bricks (packing bits 5 to 11 = count - 1) of 4 x 4 x 4 voxels, each voxel a whole
// number of grid steps on a side (the position start holds it, VgVoxelEdge). Its vertex count is the number of occupied voxels of all bricks; their
// attributes are cluster vertex attributes (VgReadAttribute with local = the voxel rank). From the triangle start:
// VG_BRICK_HEADER_WORDS words for each brick (its corner from the grid minimum in voxels: bits 0 to 9 x, 10 to 19 y, 20
// to 29 z; the rank of its first voxel; one 64-bit mask: bit i % 32 of word i / 32 for voxel index i = x + 4 y + 16 z), then
// one word for each occupied voxel, brick by brick in index order. VgMeshDecoder.BrickCorner, TryGetVoxelRank,
// VoxelCoordinates, Voxel and VoxelShape are the CPU reference. The CPU checks the headers against the voxel counts
// before upload (VgMeshData.FindDamage); the GPU still caps what it reads from them.
#define VG_BRICK_SIZE 4u
#define VG_BRICK_VOXELS 64u
#define VG_BRICK_MASK_WORDS 2u
#define VG_BRICK_HEADER_WORDS 4u
#define VG_MAX_CLUSTER_BRICKS 128u
#define VG_MAX_VOXEL_STEPS (1u << 20)

// The values of one occupied voxel (the voxel word).
struct VgVoxel
{
    // The source area in the voxel divided by the voxel edge squared (the raster draws every occupied voxel solid).
    float density;
    uint materialSlot;
    // 1 when all leaf normals of the voxel are on the axis of its normal, 0 for all directions.
    float agreement;
    // The area-weighted standard deviation of UV0 in the voxel (0 when at most 2^-16).
    float uvSpread;
};

bool VgIsBrick(VgClusterRecord cluster)
{
    return cluster.triangleCount == 0u && cluster.vertexCount > 0u;
}

// An assembly card reference (VgCluster.IsCardReference): a record without vertices and triangles. The card draws its
// part, placed by the card corners (VgMeshData.Assembly).
bool VgIsCardReference(VgClusterRecord cluster)
{
    return cluster.triangleCount == 0u && cluster.vertexCount == 0u;
}

// The card record of an assembly card (VgScene.WriteCardRecords): VG_CARD_RECORD_ROWS rows of four words in
// the mesh pool. The GPU copy of a card reference keeps the first word of its record in positionStart.
// Row 0: x = the mesh slot of the part (VG_DEAD_MESH: no part), y = the corner channels (bit 0 normals, bit 1 colours,
// bit 2 + n UV channel n). Row 1: corner 0 position, w = the card scale (VgAssemblyData.CardScales). Rows 2 and 3:
// edge 1 (corner 1 - corner 0) and edge 2 (corner 2 - corner 0). Row 4: the unit card normal. Rows 5 to 7: the corner
// normals. Row 8: the corner colours (xyz, RGBA8). Rows 9 + 3 * channel + corner: the corner values of UV channel 0 to 3.
// An instance record of a rigid assembly (VgScene.WriteRigidRecords, as an Unreal Nanite assembly instance) has the mode
// bit VG_CARD_RIGID in row 0.y and places its part by a 3 x 4 transform in rows 1 to 4, as the card map: row 1 the
// translation (w = the error scale, the largest stretch of the transform), rows 2 to 4 the x, y and z axis columns. The
// part keeps its own vertex channels. Row 0: y = the mode bit | the instance constants of the part (bit 0 colour, bit
// 1 + n UV channel n; VgAssemblyData.PartConstants), z = the colour constant (RGBA8). Rows VG_RIGID_CONSTANT_ROW and up:
// the UV constants, in channel order, as vertex inputs (w = 1 for a channel with fewer than four components). The
// resolve reads a rigid part with VgRigidVertexInput.
#define VG_CARD_RECORD_ROWS 21u
#define VG_CARD_NORMALS 1u
#define VG_CARD_COLORS 2u
#define VG_CARD_UV0 4u
#define VG_CARD_RIGID 0x80000000u
#define VG_RIGID_CONSTANT_ROW 5u

// A card record or a rigid instance record. edge1, edge2 and normal are the x, y and z axis columns of the transform.
struct VgCard
{
    uint partMesh;
    uint channels;
    float3 origin;
    float scale;
    float3 edge1;
    float3 edge2;
    float3 normal;
};

VgCard VgLoadCard(uint recordWord)
{
    uint row = recordWord / 4u;
    uint4 row0 = _VgMeshRows[row];
    float4 row1 = asfloat(_VgMeshRows[row + 1u]);
    VgCard card;
    card.partMesh = row0.x;
    card.channels = row0.y;
    card.origin = row1.xyz;
    card.scale = row1.w;
    card.edge1 = asfloat(_VgMeshRows[row + 2u].xyz);
    card.edge2 = asfloat(_VgMeshRows[row + 3u].xyz);
    card.normal = asfloat(_VgMeshRows[row + 4u].xyz);
    return card;
}

// The affine map from card space (x, y = the weights of corners 1 and 2, z along the card normal) to object space.
float4x4 VgCardToObject(VgCard card)
{
    return float4x4(card.edge1.x, card.edge2.x, card.normal.x, card.origin.x,
        card.edge1.y, card.edge2.y, card.normal.y, card.origin.y,
        card.edge1.z, card.edge2.z, card.normal.z, card.origin.z,
        0.0, 0.0, 0.0, 1.0);
}

// Places an assembly part cluster: the card transform of its visible entry (card = the card record word + 1, 0 = no
// card) goes into the object to world matrix of this instance copy. The world to object matrix stays the instance's:
// part normals come from the card corners in instance object space. A card map is never mirrored (its z axis is the
// unit card normal).
void VgApplyCard(inout VgInstanceRecord instance, uint card)
{
    [branch]
    if (card != 0u)
    {
        instance.objectToWorld = mul(instance.objectToWorld, VgCardToObject(VgLoadCard(card - 1u)));
    }
}

// The voxel edge of a brick in object space.
float VgVoxelEdge(VgClusterRecord cluster)
{
    // A voxel cluster keeps its voxel edge in grid steps in its position start (VgCluster.VoxelSteps).
    return cluster.positionStep * (float)clamp(cluster.positionStart, 1u, VG_MAX_VOXEL_STEPS);
}

// The bricks of a voxel cluster (1 to VG_MAX_CLUSTER_BRICKS).
uint VgBrickCount(VgClusterRecord cluster)
{
    return ((cluster.packing >> 5) & 127u) + 1u;
}

// One brick of a voxel cluster: the object-space corner of its voxel (0, 0, 0), the rank of its first voxel and its
// 64-bit occupancy mask (x = voxel indices 0 to 31, y = 32 to 63).
struct VgBrick
{
    float3 origin;
    uint firstRank;
    uint2 mask;
};

// A brick of a voxel cluster (one load of its header), the brick index capped to the brick count.
VgBrick VgLoadBrick(VgClusterRecord cluster, uint brick)
{
    brick = min(brick, VgBrickCount(cluster) - 1u);
    uint4 header = VgMeshWords4(cluster.triangleStart + brick * VG_BRICK_HEADER_WORDS);
    uint3 corner = uint3(header.x & 1023u, (header.x >> 10) & 1023u, (header.x >> 20) & 1023u);
    VgBrick result;
    result.origin = (float3)cluster.gridMin * cluster.positionStep + (float3)corner * VgVoxelEdge(cluster);
    result.firstRank = header.y;
    result.mask = header.zw;
    return result;
}

// The bounds of the occupied voxels of a brick mask in voxels (low 0 to 3, high 1 to 4), as the brick bounds of Unreal
// Nanite (UE 5.8 NaniteEncode.cpp BlockBounds). The voxel index is x + 4 (y + 4 z): 16 bits for each z plane. An empty
// mask gives an empty box at 0.
void VgMaskBounds(uint2 mask, out float3 low, out float3 high)
{
    uint zBits = ((mask.x & 0xFFFFu) != 0u ? 1u : 0u) | ((mask.x >> 16) != 0u ? 2u : 0u) |
        ((mask.y & 0xFFFFu) != 0u ? 4u : 0u) | ((mask.y >> 16) != 0u ? 8u : 0u);
    uint plane = (mask.x | (mask.x >> 16) | mask.y | (mask.y >> 16)) & 0xFFFFu;
    uint yBits = ((plane & 0xFu) != 0u ? 1u : 0u) | ((plane & 0xF0u) != 0u ? 2u : 0u) |
        ((plane & 0xF00u) != 0u ? 4u : 0u) | ((plane & 0xF000u) != 0u ? 8u : 0u);
    uint xBits = (plane | (plane >> 4) | (plane >> 8) | (plane >> 12)) & 0xFu;
    uint3 bits = uint3(xBits, yBits, zBits);
    low = zBits != 0u ? (float3)firstbitlow(bits) : 0.0;
    high = zBits != 0u ? (float3)firstbithigh(bits) + 1.0 : 0.0;
}

// The object-space box of a brick: the bounds of its occupied voxels, clipped to the box of the occupied voxels of its
// cluster.
void VgBrickBox(VgClusterRecord cluster, VgBrick brick, out float3 center, out float3 extent)
{
    float edge = VgVoxelEdge(cluster);
    float3 lowVoxel;
    float3 highVoxel;
    VgMaskBounds(brick.mask, lowVoxel, highVoxel);
    float3 low = max(brick.origin + lowVoxel * edge, cluster.boxCenter - cluster.boxExtent);
    float3 high = min(brick.origin + highVoxel * edge, cluster.boxCenter + cluster.boxExtent);
    high = max(high, low);
    center = (low + high) * 0.5;
    extent = (high - low) * 0.5;
}

// The voxel index of voxel coordinates (each 0 to 3).
uint VgVoxelIndex(uint3 voxel)
{
    return voxel.x + VG_BRICK_SIZE * (voxel.y + VG_BRICK_SIZE * voxel.z);
}

// True when the voxel of an index (0 to 63) is occupied.
bool VgMaskOccupied(uint2 mask, uint index)
{
    return (((index < 32u ? mask.x : mask.y) >> (index & 31u)) & 1u) != 0u;
}

// The rank of an occupied voxel (its local vertex): the set mask bits before its bit.
uint VgMaskRank(uint2 mask, uint index)
{
    index = min(index, VG_BRICK_VOXELS - 1u);
    uint below = (1u << (index & 31u)) - 1u;
    return index < 32u ? countbits(mask.x & below) : countbits(mask.x) + countbits(mask.y & below);
}

// The rank in its voxel cluster of an occupied voxel of a brick.
uint VgBrickRank(VgBrick brick, uint index)
{
    return brick.firstRank + VgMaskRank(brick.mask, index);
}

// The values of an occupied voxel from its rank in its voxel cluster.
VgVoxel VgLoadVoxel(VgClusterRecord cluster, uint rank)
{
    uint maximum = VgBrickCount(cluster) * VG_BRICK_VOXELS;
    rank = min(rank, max(min(cluster.vertexCount, maximum), 1u) - 1u);
    uint value = VgMeshWord(cluster.triangleStart + VgBrickCount(cluster) * VG_BRICK_HEADER_WORDS + rank);
    VgVoxel voxel;
    // Codes 1 to 255 = 2^-10 to 2^6 on a log scale (VgMeshData.DecodeVoxelDensity).
    voxel.density = exp2((float)(max(value & 255u, 1u) - 1u) * (16.0 / 254.0) - 10.0);
    voxel.materialSlot = (value >> 8) & 31u;
    voxel.agreement = (float)((value >> 13) & 255u) / 255.0;
    uint spread = (value >> 21) & 255u;
    voxel.uvSpread = spread == 0u ? 0.0 : exp2((float)spread / 8.0 - 16.0);
    return voxel;
}

// The layout of the visible lists (VgFrameBuffers): the triangle lists, then from list _VgFirstBrickList the brick
// lists. With _VgListLayout 1, each list has its own capacity (_VgListRanges); else each triangle list has _VgMaxVisible
// entries and each brick list _VgMaxBricks entries.
uint _VgMaxVisible;
uint _VgMaxBricks;
uint _VgFirstBrickList;
// Per list (two lists per vector: xy list 2n, zw list 2n + 1): the first entry and the capacity. The first entry of a
// triangle list is a global entry; the first entry of a brick list counts from _VgTriangleEntries. All values are below
// 2^24, so floats hold them exactly. _VgListLayout 0 (not set, for example while the C# side of a change still
// compiles) keeps the uniform layout.
#define VG_LIST_RANGE_VECTORS 6u
float4 _VgListRanges[VG_LIST_RANGE_VECTORS];
uint _VgListLayout;
uint _VgTriangleEntries;

// A layout without a first brick list (0: not set, for example while the C# side of a change still compiles) is one
// capacity for all lists, so the lists cannot overlap.
bool VgUniformLists()
{
    return _VgFirstBrickList == 0u;
}

// True when each list has its own capacity (_VgListRanges).
bool VgPerListLayout()
{
    return _VgListLayout != 0u && !VgUniformLists();
}

// The first entry and the capacity of a list in _VgListRanges.
uint2 VgListRange(uint list)
{
    float4 ranges = _VgListRanges[min(list >> 1, VG_LIST_RANGE_VECTORS - 1u)];
    return (uint2)((list & 1u) != 0u ? ranges.zw : ranges.xy);
}

// The global entry of the first entry of a list.
uint VgListStart(uint list)
{
    // One return: FXC warns "use of potentially uninitialized variable" for the early return in some callers (FarCensus).
    uint start;
    if (VgPerListLayout())
    {
        start = VgListRange(list).x;
        start = list < _VgFirstBrickList ? start : _VgTriangleEntries + start;
    }
    else
    {
        start = VgUniformLists() || list < _VgFirstBrickList ? list * _VgMaxVisible :
            _VgFirstBrickList * _VgMaxVisible + (list - _VgFirstBrickList) * _VgMaxBricks;
    }
    return start;
}

// The capacity of a list.
uint VgListCapacity(uint list)
{
    if (VgPerListLayout()) return VgListRange(list).y;

    return VgUniformLists() || list < _VgFirstBrickList ? _VgMaxVisible : _VgMaxBricks;
}

// The words of a visible list entry (VgFrameBuffers.TriangleEntryWords and BrickEntryWords). A triangle list entry is the
// instance slot, the VgClusterId and the card record word + 1 of an assembly part cluster (0 = no card, VgLoadCard). A
// brick list entry is the instance slot and the VgClusterId.
#define VG_TRIANGLE_ENTRY_WORDS 3u
#define VG_BRICK_ENTRY_WORDS 2u

// The entries of all triangle lists (the brick lists follow them).
uint VgTriangleEntries()
{
    return VgPerListLayout() ? _VgTriangleEntries : _VgFirstBrickList * _VgMaxVisible;
}

// The byte address of a global entry in the visible lists.
uint VgEntryAddress(uint entry)
{
    if (VgUniformLists()) return entry * VG_TRIANGLE_ENTRY_WORDS * 4u;

    uint triangleEntries = VgTriangleEntries();
    return entry < triangleEntries ? entry * VG_TRIANGLE_ENTRY_WORDS * 4u :
        (triangleEntries * VG_TRIANGLE_ENTRY_WORDS + (entry - triangleEntries) * VG_BRICK_ENTRY_WORDS) * 4u;
}

// The list of a global entry (debug views).
uint VgEntryList(uint entry)
{
    if (VgPerListLayout())
    {
        uint found = 0u;
        [loop]
        for (uint list = 0u; list < 2u * VG_LIST_RANGE_VECTORS; list++)
        {
            uint start = VgListStart(list);
            if (entry >= start && entry < start + VgListCapacity(list)) found = list;
        }
        return found;
    }
    if (VgUniformLists()) return entry / max(_VgMaxVisible, 1u);

    uint triangleEntries = _VgFirstBrickList * _VgMaxVisible;
    return entry < triangleEntries ? entry / max(_VgMaxVisible, 1u) :
        _VgFirstBrickList + (entry - triangleEntries) / max(_VgMaxBricks, 1u);
}

// The brick list of the main pass of a camera view (VgFrameBuffers.BrickList: 8 opaque and 2 masked lists before it);
// the post pass list follows. The resolve and the tile classification read camera views only.
#define VG_CAMERA_BRICK_LIST 10u

// True for the visibility id of a brick pixel (bit 31).
bool VgIsBrickId(uint id)
{
    return (id & 0x80000000u) != 0u;
}

// The visibility id of a brick pixel of a camera view: 0x80000000 | pass << 30 | (entry + 1) << 7 | brick, with the entry
// of the voxel cluster in the brick list of the pass (below VgFrameBuffers.MaximumBrickCapacity = 2^23 - 1) and the brick
// in the cluster. As Nanite keeps the visible cluster and its brick in its pixel id, the id keeps no voxel;
// VgBrickPixelVoxel finds the voxel.
uint VgBrickPixelId(uint rasterPass, uint entry, uint brick)
{
    return 0x80000000u | (min(rasterPass, 1u) << 30) | ((entry + 1u) << 7) | (brick & 127u);
}

// The global entry in the visible lists of a brick pixel id of a camera view.
uint VgBrickIdEntry(uint id)
{
    return VgListStart(VG_CAMERA_BRICK_LIST + ((id >> 30) & 1u)) + ((id & 0x3FFFFFFFu) >> 7) - 1u;
}

// The brick in its voxel cluster of a brick pixel id.
uint VgBrickIdBrick(uint id)
{
    return id & 127u;
}

// The jittered inverse view projection and the size (xy) of the raster that wrote the brick pixels (VgView).
float4x4 _VgBrickInverseViewProj;
float4 _VgBrickRasterSize;

// How far past the entry face of its voxel a brick pixel looks for the voxel, in voxels.
#define VG_BRICK_VOXEL_NUDGE 0.05

// The occupied voxel of a brick whose center is nearest to a point in grid units of the brick. A brick has at least one
// occupied voxel.
uint VgNearestOccupiedVoxel(uint2 mask, float3 position)
{
    uint nearest = mask.x != 0u ? firstbitlow(mask.x) : 32u + firstbitlow(mask.y);
    float nearestDistance = 3.0e38;
    [loop]
    for (uint word = 0u; word < VG_BRICK_MASK_WORDS; word++)
    {
        uint bits = word == 0u ? mask.x : mask.y;
        // Each step clears one bit: at most 32 steps.
        [loop]
        for (uint bitStep = 0u; bitStep < 32u && bits != 0u; bitStep++)
        {
            uint index = word * 32u + firstbitlow(bits);
            bits &= bits - 1u;
            float3 offset = float3(index % VG_BRICK_SIZE, (index / VG_BRICK_SIZE) % VG_BRICK_SIZE,
                index / (VG_BRICK_SIZE * VG_BRICK_SIZE)) + 0.5 - position;
            float squared = dot(offset, offset);
            if (squared < nearestDistance)
            {
                nearestDistance = squared;
                nearest = index;
            }
        }
    }
    return nearest;
}

// The voxel index in its brick of a brick pixel. The depth is where the pixel ray of the brick raster enters the solid
// voxel where it stops (VgMarchBrick), so the voxel is the first occupied voxel from a point a little past that entry.
// Near a voxel edge the point can fall into an empty neighbour: the search then follows the ray for at most 3 voxels.
// When that finds no occupied voxel (the point is off by more, for example on a grazing ray), the nearest occupied voxel
// is the voxel. The result is always occupied: an empty voxel has no values, and its rank is the rank of another voxel,
// or one past the last voxel of the cluster.
uint VgBrickPixelVoxel(VgInstanceRecord instance, VgClusterRecord cluster, VgBrick brick, uint2 pixel, float depth)
{
    float2 ndc = float2((pixel.x + 0.5) / _VgBrickRasterSize.x * 2.0 - 1.0,
        1.0 - (pixel.y + 0.5) / _VgBrickRasterSize.y * 2.0);
    float4 nearH = mul(_VgBrickInverseViewProj, float4(ndc, 1.0, 1.0));
    float4 hitH = mul(_VgBrickInverseViewProj, float4(ndc, depth, 1.0));
    float3 nearWS = nearH.xyz / nearH.w;
    float3 hitWS = hitH.xyz / hitH.w;
    // The ray in grid units of the brick (one unit = one voxel).
    float edge = VgVoxelEdge(cluster);
    float3 start = (mul(instance.worldToObject, float4(hitWS, 1.0)).xyz - brick.origin) / edge;
    float3 direction = mul((float3x3)instance.worldToObject, hitWS - nearWS);
    direction *= rsqrt(max(dot(direction, direction), 1e-20));
    float3 position = start + direction * VG_BRICK_VOXEL_NUDGE;
    int3 voxel = clamp((int3)floor(position), 0, (int)VG_BRICK_SIZE - 1);
    int3 stepVoxel = int3(direction.x >= 0.0 ? 1 : -1, direction.y >= 0.0 ? 1 : -1, direction.z >= 0.0 ? 1 : -1);
    float3 inverse = 1.0 / (abs(direction) > 1e-12 ? direction : (direction >= 0.0 ? 1e-12 : -1e-12));
    float3 tMax = ((float3)voxel + (float3)max(stepVoxel, 0) - position) * inverse;
    float3 tDelta = abs(inverse);
    uint2 mask = brick.mask;
    [loop]
    for (uint stepIndex = 0u; stepIndex < 3u; stepIndex++)
    {
        if (any(voxel < 0) || any(voxel >= (int)VG_BRICK_SIZE)) break;

        uint index = VgVoxelIndex((uint3)voxel);
        if (VgMaskOccupied(mask, index)) return index;

        if (tMax.x <= tMax.y && tMax.x <= tMax.z)
        {
            voxel.x += stepVoxel.x;
            tMax.x += tDelta.x;
        }
        else if (tMax.y <= tMax.z)
        {
            voxel.y += stepVoxel.y;
            tMax.y += tDelta.y;
        }
        else
        {
            voxel.z += stepVoxel.z;
            tMax.z += tDelta.z;
        }
    }
    return VgNearestOccupiedVoxel(mask, position);
}

// The object-space center of a voxel of a brick.
float3 VgVoxelCenter(VgClusterRecord cluster, VgBrick brick, uint voxelIndex)
{
    uint3 voxel = uint3(voxelIndex % VG_BRICK_SIZE, (voxelIndex / VG_BRICK_SIZE) % VG_BRICK_SIZE,
        voxelIndex / (VG_BRICK_SIZE * VG_BRICK_SIZE));
    return brick.origin + ((float3)voxel + 0.5) * VgVoxelEdge(cluster);
}

// The material bin of each material slot (VgScene.MaterialBins): VG_MATERIAL_SET_WORDS words for each material set,
// the last one the mask of its masked slots (VgScene.MaskedSlotsWord).
StructuredBuffer<uint> _VgMaterialBins;
#define VG_MATERIAL_SET_WORDS 33u
#define VG_MASKED_SLOTS_WORD 32u
#define VG_NO_BIN 0xFFFFFFFFu

uint VgMaterialBin(uint materialSet, uint slot)
{
    return _VgMaterialBins[materialSet * VG_MATERIAL_SET_WORDS + slot];
}

// The masked slots of a material set (bit n = slot n).
uint VgMaskedSlots(uint materialSet)
{
    return _VgMaterialBins[materialSet * VG_MATERIAL_SET_WORDS + VG_MASKED_SLOTS_WORD];
}

// The material set of an instance only (row 6, word y of the record).
uint VgInstanceMaterialSet(uint slot)
{
    uint materialSet;
    [branch]
    if (slot >= VG_RANGE_BASE)
    {
        materialSet = _VgRanges[VgRangeRow(slot)].y;
    }
    else
    {
        materialSet = _VgInstanceRows[slot * VG_INSTANCE_ROWS + 6u].y;
    }
    return materialSet;
}

// Vertex channels (VgVertexChannel) and attribute encodings (VgAttributeEncoding). The values must agree with the C#
// enums.
#define VG_CHANNEL_NORMAL 0u
#define VG_CHANNEL_NORMAL_W 1u
#define VG_CHANNEL_COLOR 2u
#define VG_CHANNEL_UV0 3u
#define VG_CHANNEL_UV1 4u
#define VG_CHANNEL_UV2 5u
#define VG_CHANNEL_UV3 6u
#define VG_ENCODING_OCTAHEDRAL 0u
#define VG_ENCODING_HALF 1u
#define VG_ENCODING_UNORM8 2u
#define VG_ENCODING_FLOAT 3u
#define VG_ENCODING_FIXED 4u
// The mesh entry holds at most this many vertex fields (words 20 to 27).
#define VG_MAX_FIELDS 8u
// The most clusters of one mesh. The CPU refuses larger meshes before upload; the GPU caps loop counts that it reads from
// mesh data to it, so damaged data cannot hang the GPU.
#define VG_MAX_MESH_CLUSTERS (1u << 20)

// Where the codes of one vertex channel are in the attribute stream of one cluster. VgFindAttribute makes it once for a
// cluster; VgReadAttribute then reads any vertex of that cluster with it.
struct VgAttributeLayout
{
    // False when the mesh has no such channel. VgReadAttribute then gives 0.
    bool found;
    uint encoding;
    // 2 for an octahedral normal, else the source components (1 to 4).
    uint codeCount;
    // Octahedral: the bits of each code. Fixed: the exponent of the step.
    int precision;
    // The bit offset of the first code inside the bits of one vertex.
    uint bitOffset;
    // The bits of all codes of the channel together.
    uint totalBits;
    // The minimum code and the bit count of each code in this cluster.
    uint4 minimum;
    uint4 bits;
};

// The sum of the four bytes of a word (each byte at most 32, so the sum fits one byte).
uint VgByteSum(uint word)
{
    return (word * 0x01010101u) >> 24;
}

// Finds a vertex channel in a cluster. clusterIndex is the index of the cluster in its mesh (cluster id minus the first
// cluster id of the mesh). The field list is in the mesh table entry, the per-cluster code ranges in the range stream.
// The field scan needs no loads; the bit offset of the channel sums whole bit count words (4 components per load).
VgAttributeLayout VgFindAttribute(uint meshSlot, VgMeshEntry mesh, uint clusterIndex, uint channel)
{
    VgAttributeLayout layout = (VgAttributeLayout)0;
    uint4 fieldsLow = _VgMeshTableRows[meshSlot * VG_MESH_ENTRY_ROWS + 5u];
    uint4 fieldsHigh = _VgMeshTableRows[meshSlot * VG_MESH_ENTRY_ROWS + 6u];
    // The scan keeps plain values in the loop: a break with struct writes in the loop body read wrong on the GPU (FXC).
    uint components = 0u;
    uint component = 0u;
    uint fieldWord = 0u;
    bool found = false;
    uint fieldCount = min(mesh.fieldCount, VG_MAX_FIELDS);
    for (uint field = 0u; field < fieldCount; field++)
    {
        // Both sides of a select are evaluated. An index outside a vector is undefined, and FXC then removes the loop, so
        // the index stays in 0 to 3.
        uint packed = (field < 4u ? fieldsLow : fieldsHigh)[field & 3u];
        bool match = !found && (packed & 255u) == channel;
        component = match ? components : component;
        fieldWord = match ? packed : fieldWord;
        found = found || match;
        uint encoding = (packed >> 8) & 255u;
        components += encoding == VG_ENCODING_OCTAHEDRAL ? 2u : (packed >> 16) & 255u;
    }
    if (found)
    {
        layout.found = true;
        layout.encoding = (fieldWord >> 8) & 255u;
        layout.codeCount = layout.encoding == VG_ENCODING_OCTAHEDRAL ? 2u : (fieldWord >> 16) & 255u;
        // The precision is a signed byte.
        layout.precision = (int)(fieldWord >> 24) - ((fieldWord >> 31) != 0u ? 256 : 0);

        uint rangeStart = mesh.rangeBase + clusterIndex * mesh.rangeStride;
        uint bitsBase = rangeStart + mesh.componentCount;
        uint word = component / 4u;
        for (uint full = 0u; full < word; full++)
        {
            layout.bitOffset += VgByteSum(VgMeshWord(bitsBase + full));
        }
        // The bit counts of the channel's codes: the bytes from the channel's first component, over at most two
        // words.
        uint2 countWords = VgMeshWords2(bitsBase + word);
        uint shift = component % 4u * 8u;
        layout.bitOffset += VgByteSum(countWords.x & ((1u << shift) - 1u));
        uint low = shift == 0u ? countWords.x : (countWords.x >> shift) | (countWords.y << (32u - shift));
        layout.bits = uint4(low & 255u, (low >> 8) & 255u, (low >> 16) & 255u, low >> 24);
        if (layout.codeCount < 4u)
        {
            layout.bits.w = 0u;
        }
        if (layout.codeCount < 3u)
        {
            layout.bits.z = 0u;
        }
        if (layout.codeCount < 2u)
        {
            layout.bits.y = 0u;
        }
        layout.totalBits = layout.bits.x + layout.bits.y + layout.bits.z + layout.bits.w;
        layout.minimum = VgMeshWords4(rangeStart + component);
    }
    return layout;
}

// The value of an octahedral normal code pair (VgMeshDecoder.OctahedralDecode).
float3 VgOctahedralDecode(uint2 codes, int bits)
{
    float largest = (float)((1u << (uint)bits) - 1u);
    float2 encoded = float2(codes) / largest * 2.0 - 1.0;
    float3 normal = float3(encoded, 1.0 - abs(encoded.x) - abs(encoded.y));
    float fold = saturate(-normal.z);
    normal.x += normal.x >= 0.0 ? -fold : fold;
    normal.y += normal.y >= 0.0 ? -fold : fold;
    return normalize(normal);
}

// Moves a 128-bit window right by 0 to 32 bits (the bits at the start leave the window, zero bits enter at the end).
// A shift count of 32 is 0 in hardware, so 0 and 32 take their own results.
uint4 VgShiftWindow(uint4 window, uint count)
{
    uint back = 32u - count;
    uint4 shifted = uint4((window.x >> count) | (window.y << back), (window.y >> count) | (window.z << back),
        (window.z >> count) | (window.w << back), window.w >> count);
    return count == 0u ? window : (count >= 32u ? uint4(window.yzw, 0u) : shifted);
}

// Takes the first `count` bits (0 to 32) of a window and moves the window on by them. Sequential takes need no
// dynamic vector index (the dynamic index of VgWindowBits compiles to select chains).
uint VgTakeBits(inout uint4 window, uint count)
{
    uint value = count >= 32u ? window.x : window.x & ((1u << count) - 1u);
    window = VgShiftWindow(window, count);
    return value;
}

// The values of the codes of a channel: one branch for the encoding, the components as a vector. Components past the
// code count are 0, and w is 1, as a mesh draw fills a vertex input with fewer components.
float4 VgDecodeCodes(uint4 codes, VgAttributeLayout layout)
{
    float4 value = 0.0;
    // An octahedral normal has two codes and three components.
    uint components = layout.codeCount;
    [branch]
    if (layout.encoding == VG_ENCODING_OCTAHEDRAL)
    {
        value.xyz = VgOctahedralDecode(codes.xy, layout.precision);
        components = 3u;
    }
    else if (layout.encoding == VG_ENCODING_UNORM8)
    {
        value = float4(codes) / 255.0;
    }
    else if (layout.encoding == VG_ENCODING_HALF)
    {
        // Ordered half bits: a set top bit marks a positive value.
        value = f16tof32((codes & 0x8000u) != 0u ? codes & 0x7FFFu : ~codes & 0xFFFFu);
    }
    else if (layout.encoding == VG_ENCODING_FIXED)
    {
        // The step 2^precision as exact float bits (precision -126 to 127), so the product is exact.
        value = float4(asint(codes ^ 0x80000000u)) * asfloat((uint)(layout.precision + 127) << 23);
    }
    else
    {
        value = asfloat((codes & 0x80000000u) != 0u ? codes & 0x7FFFFFFFu : ~codes);
    }
    return uint4(0u, 1u, 2u, 3u) < components ? value : float4(0.0, 0.0, 0.0, 1.0);
}

// The stream that a mesh draw reads for a vertex channel: the channel, or for a missing UV channel the nearest lower UV
// channel that the mesh has (as Unity binds it). found is false when the mesh has no such stream.
VgAttributeLayout VgFindVertexInput(uint meshSlot, VgMeshEntry mesh, uint clusterIndex, uint channel)
{
    VgAttributeLayout layout = VgFindAttribute(meshSlot, mesh, clusterIndex, channel);
    // Three explicit steps, not a loop: a loop with a constant channel below UV1 has no step, and FXC warns about it.
    if (!layout.found && channel >= VG_CHANNEL_UV0 + 3u)
    {
        layout = VgFindAttribute(meshSlot, mesh, clusterIndex, VG_CHANNEL_UV0 + 2u);
    }
    if (!layout.found && channel >= VG_CHANNEL_UV0 + 2u)
    {
        layout = VgFindAttribute(meshSlot, mesh, clusterIndex, VG_CHANNEL_UV0 + 1u);
    }
    if (!layout.found && channel >= VG_CHANNEL_UV0 + 1u)
    {
        layout = VgFindAttribute(meshSlot, mesh, clusterIndex, VG_CHANNEL_UV0);
    }
    return layout;
}

// The value that a mesh draw gives a vertex input with no stream (measured in Unity 6.3, Direct3D 12): white for the
// color, (0, 0, 1, 0) for the normal, 1 for the normal w when the mesh has a normal (the w of a three-component normal),
// else 0 for all components.
float4 VgMissingVertexInput(uint meshSlot, VgMeshEntry mesh, uint clusterIndex, uint channel)
{
    float4 value = 0.0;
    if (channel == VG_CHANNEL_COLOR)
    {
        value = 1.0;
    }
    else if (channel == VG_CHANNEL_NORMAL)
    {
        value = float4(0.0, 0.0, 1.0, 0.0);
    }
    else if (channel == VG_CHANNEL_NORMAL_W)
    {
        value = VgFindAttribute(meshSlot, mesh, clusterIndex, VG_CHANNEL_NORMAL).found ? float4(1.0, 0.0, 0.0, 1.0) : 0.0;
    }
    return value;
}

// The corner weights of a part vertex: its card-space position holds the weights of corners 1 and 2.
float3 VgCardWeights(float3 partPosition)
{
    return float3(1.0 - partPosition.x - partPosition.y, partPosition.x, partPosition.y);
}

// The three corner rows of a card channel from a record row, blended with the corner weights.
float4 VgCardBlend(uint recordWord, uint row, float3 weights)
{
    uint first = recordWord / 4u + row;
    return asfloat(_VgMeshRows[first]) * weights.x + asfloat(_VgMeshRows[first + 1u]) * weights.y +
        asfloat(_VgMeshRows[first + 2u]) * weights.z;
}

float4 VgCardColor(uint packed)
{
    return float4(packed & 255u, (packed >> 8) & 255u, (packed >> 16) & 255u, packed >> 24) / 255.0;
}

// The vertex input of a part vertex placed by a card, as a mesh draw of the assembly source gives it (VgFindVertexInput
// and VgMissingVertexInput): the card corner values blended with the vertex weights, the part UV as UV0 xy, a missing UV
// channel from the nearest lower UV channel of the card, and the defaults of a missing channel.
float4 VgCardVertexInput(uint recordWord, uint channels, uint channel, float3 weights, float2 partUv0)
{
    bool normals = (channels & VG_CARD_NORMALS) != 0u;
    float4 value = 0.0;
    [branch]
    if (channel == VG_CHANNEL_NORMAL)
    {
        float3 normal = VgCardBlend(recordWord, 5u, weights).xyz;
        value = normals ? float4(normal * rsqrt(max(dot(normal, normal), 1e-20)), 1.0) : float4(0.0, 0.0, 1.0, 0.0);
    }
    else if (channel == VG_CHANNEL_NORMAL_W)
    {
        value = normals ? float4(VgCardBlend(recordWord, 5u, weights).w, 0.0, 0.0, 1.0) : 0.0;
    }
    else if (channel == VG_CHANNEL_COLOR)
    {
        uint3 packed = _VgMeshRows[recordWord / 4u + 8u].xyz;
        value = (channels & VG_CARD_COLORS) == 0u ? 1.0 :
            VgCardColor(packed.x) * weights.x + VgCardColor(packed.y) * weights.y + VgCardColor(packed.z) * weights.z;
    }
    else if (channel >= VG_CHANNEL_UV0)
    {
        // Three explicit steps down to UV0, which a part always has.
        uint uv = min(channel - VG_CHANNEL_UV0, 3u);
        if (uv == 3u && (channels & (VG_CARD_UV0 << 3u)) == 0u) uv = 2u;
        if (uv == 2u && (channels & (VG_CARD_UV0 << 2u)) == 0u) uv = 1u;
        if (uv == 1u && (channels & (VG_CARD_UV0 << 1u)) == 0u) uv = 0u;
        float4 blend = VgCardBlend(recordWord, 9u + 3u * uv, weights);
        bool cardUv0 = (channels & VG_CARD_UV0) != 0u;
        value = uv > 0u ? blend : float4(partUv0, cardUv0 ? blend.zw : float2(0.0, 1.0));
    }
    return value;
}

// The object-space normal of a part vertex for the shadow bias: the card corner normals blended, or 0 without normals
// (a mesh without normals gets no normal inset).
float3 VgCardNormalOS(uint recordWord, uint channels, float3 partPosition)
{
    return (channels & VG_CARD_NORMALS) != 0u ?
        VgCardVertexInput(recordWord, channels, VG_CHANNEL_NORMAL, VgCardWeights(partPosition), 0.0).xyz : 0.0;
}

// The value of a vertex channel of a cluster vertex (VgMeshDecoder.TryGetAttribute). A normal is a unit vector, a
// color is 0 to 1 for each component. Components that the channel does not have are 0.
float4 VgReadAttribute(VgClusterRecord cluster, VgAttributeLayout layout, uint local)
{
    float4 value = 0.0;
    if (layout.found)
    {
        uint attributeBits = cluster.packing >> 22;
        uint bit = local * attributeBits + layout.bitOffset;
        uint shift = bit & 31u;
        uint4 codes;
        [branch]
        if (shift + layout.totalBits <= 128u)
        {
            // One load reads all codes of the channel; the codes then leave the front of the window one after
            // another.
            uint4 window = VgShiftWindow(VgMeshWords4(cluster.attributeStart + (bit >> 5)), shift);
            codes.x = VgTakeBits(window, layout.bits.x);
            codes.y = VgTakeBits(window, layout.bits.y);
            codes.z = VgTakeBits(window, layout.bits.z);
            codes.w = VgTakeBits(window, layout.bits.w);
        }
        else
        {
            [unroll]
            for (uint code = 0u; code < 4u; code++)
            {
                codes[code] = VgReadBits(cluster.attributeStart, bit, layout.bits[code]);
                bit += layout.bits[code];
            }
        }
        value = VgDecodeCodes(codes + layout.minimum, layout);
    }
    return value;
}

// The values of a vertex channel at the three corners of a triangle. A voxel brick has one voxel as all three.
struct VgCorners
{
    float4 corner0;
    float4 corner1;
    float4 corner2;
};

// The vertex channels of a triangle that VgReadTriangleInputs read.
struct VgTriangleInputs
{
    // The bits (VG_CHANNEL_BIT) of the channels with a value: of the mesh, or for a UV channel of a lower UV channel.
    uint found;
    // A mesh without normals gives 0 here.
    VgCorners normal;
    VgCorners color;
    VgCorners uv0;
    VgCorners uv1;
    VgCorners uv2;
    VgCorners uv3;
};

#define VG_CHANNEL_BIT(channel) (1u << (channel))

// The bits of the channels of a mesh, from its field list (no loads of mesh data).
uint VgMeshChannels(uint4 fieldsLow, uint4 fieldsHigh, uint fieldCount)
{
    uint4 field = uint4(0u, 1u, 2u, 3u);
    uint4 channels = (field < fieldCount ? 1u << (fieldsLow & 31u) : 0u) |
        (field + 4u < fieldCount ? 1u << (fieldsHigh & 31u) : 0u);
    return channels.x | channels.y | channels.z | channels.w;
}

VgTriangleInputs VgMissingTriangleInputs()
{
    VgTriangleInputs inputs = (VgTriangleInputs)0;
    inputs.color.corner0 = 1.0;
    inputs.color.corner1 = 1.0;
    inputs.color.corner2 = 1.0;
    return inputs;
}

// 32 bits of the mesh pool from any bit.
uint VgFetchBits(uint baseWord, uint bit)
{
    uint word = baseWord + (bit >> 5);
    uint shift = bit & 31u;
    uint low = VgMeshWord(word);
    uint high = VgMeshWord(word + 1u);
    return shift == 0u ? low : (low >> shift) | (high << (32u - shift));
}

// The low count bits (0 to 32) of a value.
uint VgLowBits(uint value, uint count)
{
    return count >= 32u ? value : value & ((1u << count) - 1u);
}

// The mesh and cluster data that all channels of VgReadTriangleInputs share.
struct VgInputReader
{
    uint4 fieldsLow;
    uint4 fieldsHigh;
    uint4 lowStarts;
    uint4 highStarts;
    uint present;
    uint rangeStart;
    uint bitsBase;
    uint attributeStart;
    uint3 vertexBits;
};

// Where a channel is in the bits of a vertex.
struct VgInputField
{
    bool found;
    // The channel word of the mesh table.
    uint packed;
    uint component;
    uint4 bits;
    uint bitOffset;
};

VgInputField VgFindInputField(VgInputReader reader, uint channel)
{
    // A missing UV channel is the nearest lower one.
    uint lower = channel >= VG_CHANNEL_UV0 ? VG_CHANNEL_BIT(channel + 1u) - VG_CHANNEL_BIT(VG_CHANNEL_UV0) :
        VG_CHANNEL_BIT(channel);
    uint sources = reader.present & lower;
    uint source = firstbithigh(sources);
    uint4 lowMatch = (reader.fieldsLow & 255u) == source;
    uint4 highMatch = (reader.fieldsHigh & 255u) == source;
    VgInputField field;
    field.found = sources != 0u;
    field.packed = dot(lowMatch, reader.fieldsLow) + dot(highMatch, reader.fieldsHigh);
    field.component = dot(lowMatch, reader.lowStarts) + dot(highMatch, reader.highStarts);
    // The bit counts: one byte for each component. The sum of the bytes before the component is the bit offset. At most 19
    // components come before UV3, so word is at most 4.
    uint word = field.component >> 2;
    uint shift = (field.component & 3u) * 8u;
    uint4 row = uint4(VgMeshWord(reader.bitsBase), VgMeshWord(reader.bitsBase + 1u), VgMeshWord(reader.bitsBase + 2u),
        VgMeshWord(reader.bitsBase + 3u));
    uint low = word < 4u ? row[word & 3u] : VgMeshWord(reader.bitsBase + word);
    uint high = word < 3u ? row[(word + 1u) & 3u] : VgMeshWord(reader.bitsBase + word + 1u);
    uint counts = shift == 0u ? low : (low >> shift) | (high << (32u - shift));
    field.bits = (counts >> uint4(0u, 8u, 16u, 24u)) & 255u;
    field.bitOffset = VgByteSum(low & ((1u << shift) - 1u));
    if (word > 0u) field.bitOffset += VgByteSum(row.x);
    if (word > 1u) field.bitOffset += VgByteSum(row.y);
    if (word > 2u) field.bitOffset += VgByteSum(row.z);
    if (word > 3u) field.bitOffset += VgByteSum(row.w);
    return field;
}

// A component of a UV channel: ordered half bits, or a fixed or a full float code.
float VgDecodeUvCode(uint code, uint encoding, float step)
{
    float value = f16tof32((code & 0x8000u) != 0u ? code & 0x7FFFu : ~code & 0xFFFFu);
    if (encoding == VG_ENCODING_FIXED) value = float(asint(code ^ 0x80000000u)) * step;
    if (encoding == VG_ENCODING_UNORM8) value = float(code) / 255.0;
    if (encoding == VG_ENCODING_FLOAT) value = asfloat((code & 0x80000000u) != 0u ? code & 0x7FFFFFFFu : ~code);
    return value;
}

// Reads the needed channels (VG_CHANNEL_BIT) of three vertices of a cluster. The values are those of VgFindVertexInput and
// VgReadAttribute (a missing UV channel is the nearest lower UV channel). The normal w channel is not part of it. Each
// channel has its own decoder, as each Nanite attribute has one format: VgMeshBuilder stores every normal as two octahedral
// codes and every color as four 8-bit codes, so only the UV channels test their encoding. The codes of a normal or of a
// color fit 32 bits. single: the three corners are one vertex (a voxel), so one vertex is read.
VgTriangleInputs VgReadTriangleInputs(uint meshSlot, VgMeshEntry mesh, uint clusterIndex, VgClusterRecord cluster,
    uint3 locals, uint needed, bool single)
{
    VgTriangleInputs inputs = VgMissingTriangleInputs();
    uint4 index = uint4(0u, 1u, 2u, 3u);
    uint fieldCount = min(mesh.fieldCount, VG_MAX_FIELDS);
    VgInputReader reader;
    // An unused field gets channel 255. The unused fields are after the used ones.
    uint4 fieldsLow = _VgMeshTableRows[meshSlot * VG_MESH_ENTRY_ROWS + 5u];
    uint4 fieldsHigh = _VgMeshTableRows[meshSlot * VG_MESH_ENTRY_ROWS + 6u];
    reader.present = VgMeshChannels(fieldsLow, fieldsHigh, fieldCount);
    reader.fieldsLow = index < fieldCount ? fieldsLow : 255u;
    reader.fieldsHigh = index + 4u < fieldCount ? fieldsHigh : 255u;
    uint4 lowCounts = ((reader.fieldsLow >> 8) & 255u) == VG_ENCODING_OCTAHEDRAL ? 2u : (reader.fieldsLow >> 16) & 255u;
    uint4 highCounts = ((reader.fieldsHigh >> 8) & 255u) == VG_ENCODING_OCTAHEDRAL ? 2u :
        (reader.fieldsHigh >> 16) & 255u;
    reader.lowStarts = uint4(0u, lowCounts.x, lowCounts.x + lowCounts.y, lowCounts.x + lowCounts.y + lowCounts.z);
    reader.highStarts = uint4(0u, highCounts.x, highCounts.x + highCounts.y,
        highCounts.x + highCounts.y + highCounts.z) + reader.lowStarts.w + lowCounts.w;
    reader.rangeStart = mesh.rangeBase + clusterIndex * mesh.rangeStride;
    reader.bitsBase = reader.rangeStart + mesh.componentCount;
    reader.attributeStart = cluster.attributeStart;
    reader.vertexBits = locals * (cluster.packing >> 22);
    uint corners = single ? 1u : 3u;

    [branch]
    if ((needed & VG_CHANNEL_BIT(VG_CHANNEL_NORMAL) & reader.present) != 0u)
    {
        VgInputField field = VgFindInputField(reader, VG_CHANNEL_NORMAL);
        uint2 minimum = uint2(VgMeshWord(reader.rangeStart + field.component),
            VgMeshWord(reader.rangeStart + field.component + 1u));
        float3 values[3];
        [unroll]
        for (uint corner = 0u; corner < 3u; corner++)
        {
            values[corner] = values[0];
            if (corner < corners)
            {
                uint codes = VgFetchBits(reader.attributeStart, reader.vertexBits[corner] + field.bitOffset);
                values[corner] = VgOctahedralDecode(minimum + uint2(VgLowBits(codes, field.bits.x),
                    VgLowBits(codes >> field.bits.x, field.bits.y)), (int)(field.packed >> 24));
            }
        }
        inputs.found |= VG_CHANNEL_BIT(VG_CHANNEL_NORMAL);
        inputs.normal.corner0 = float4(values[0], 1.0);
        inputs.normal.corner1 = float4(values[1], 1.0);
        inputs.normal.corner2 = float4(values[2], 1.0);
    }
    [branch]
    if ((needed & VG_CHANNEL_BIT(VG_CHANNEL_COLOR) & reader.present) != 0u)
    {
        VgInputField field = VgFindInputField(reader, VG_CHANNEL_COLOR);
        uint first = reader.rangeStart + field.component;
        uint4 minimum = uint4(VgMeshWord(first), VgMeshWord(first + 1u), VgMeshWord(first + 2u), VgMeshWord(first + 3u));
        uint4 starts = uint4(0u, field.bits.x, field.bits.x + field.bits.y, field.bits.x + field.bits.y + field.bits.z);
        float4 values[3];
        [unroll]
        for (uint corner = 0u; corner < 3u; corner++)
        {
            values[corner] = values[0];
            if (corner < corners)
            {
                uint codes = VgFetchBits(reader.attributeStart, reader.vertexBits[corner] + field.bitOffset);
                uint4 code = starts < 32u ? (codes >> starts) & ((1u << field.bits) - 1u) : 0u;
                values[corner] = float4(code + minimum) / 255.0;
            }
        }
        inputs.found |= VG_CHANNEL_BIT(VG_CHANNEL_COLOR);
        inputs.color.corner0 = values[0];
        inputs.color.corner1 = values[1];
        inputs.color.corner2 = values[2];
    }
    [unroll]
    for (uint channel = VG_CHANNEL_UV0; channel <= VG_CHANNEL_UV3; channel++)
    {
        [branch]
        if ((needed & VG_CHANNEL_BIT(channel)) != 0u)
        {
            VgInputField field = VgFindInputField(reader, channel);
            if (field.found)
            {
                uint encoding = (field.packed >> 8) & 255u;
                uint count = (field.packed >> 16) & 255u;
                int exponent = (int)(field.packed >> 24) - ((field.packed >> 31) != 0u ? 256 : 0);
                float step = asfloat((uint)(exponent + 127) << 23);
                uint first = reader.rangeStart + field.component;
                float4 values[3];
                values[0] = 0.0;
                [unroll]
                for (uint corner = 0u; corner < 3u; corner++)
                {
                    values[corner] = values[0];
                    if (corner < corners)
                    {
                        uint bit = reader.vertexBits[corner] + field.bitOffset;
                        float4 value = float4(0.0, 0.0, 0.0, 1.0);
                        [unroll]
                        for (uint part = 0u; part < 4u; part++)
                        {
                            if (part < count)
                            {
                                uint code = VgLowBits(VgFetchBits(reader.attributeStart, bit), field.bits[part]);
                                value[part] = VgDecodeUvCode(code + VgMeshWord(first + part), encoding, step);
                                bit += field.bits[part];
                            }
                        }
                        values[corner] = value;
                    }
                }
                inputs.found |= VG_CHANNEL_BIT(channel);
                VgCorners triple;
                triple.corner0 = values[0];
                triple.corner1 = values[1];
                triple.corner2 = values[2];
                if (channel == VG_CHANNEL_UV0) inputs.uv0 = triple;
                if (channel == VG_CHANNEL_UV1) inputs.uv1 = triple;
                if (channel == VG_CHANNEL_UV2) inputs.uv2 = triple;
                if (channel == VG_CHANNEL_UV3) inputs.uv3 = triple;
            }
        }
    }
    return inputs;
}

// True for an instance record of a rigid assembly (VG_CARD_RIGID).
bool VgIsRigidRecord(uint channels)
{
    return (channels & VG_CARD_RIGID) != 0u;
}

// A normal through the cofactor matrix of the 3 x 3 matrix with the axis columns x, y and z (the inverse transpose times
// the determinant). Not normalized.
float3 VgCofactorNormal(float3 x, float3 y, float3 z, float3 normal)
{
    return cross(y, z) * normal.x + cross(z, x) * normal.y + cross(x, y) * normal.z;
}

// A normal of a rigid part (part frame) in the object space of the instance: through the cofactor matrix of the record
// transform (the inverse transpose times the determinant, which is positive: a part transform is never mirrored). Not
// normalized.
float3 VgRigidNormalToObject(VgCard card, float3 normal)
{
    return VgCofactorNormal(card.edge1, card.edge2, card.normal, normal);
}

// The row of the instance constant of UV channel uv in a rigid instance record: one row for each UV constant of the
// part, in channel order, from VG_RIGID_CONSTANT_ROW. constants: the instance constants (row 0.y).
uint VgRigidConstantRow(uint recordWord, uint constants, uint uv)
{
    return recordWord / 4u + VG_RIGID_CONSTANT_ROW + countbits(constants & ((2u << uv) - 2u));
}

// The vertex input of a vertex of a rigid part cluster, as a mesh draw of the assembly source gives it
// (VgMeshDecoder.VertexInput), as Nanite assembly parts keep their own vertex attributes: the part normal through the
// record transform (normalized; the instance matrix follows in the caller), an instance constant of the part from the
// record (colour, UV channels), every other channel from the part vertex. A missing UV channel reads the nearest lower
// UV channel of the part or of the record; a missing channel gets the default of a mesh draw. recordWord: the record
// word; constants: row 0.y of the record; partToObject: VgCardToObject of the record; partMesh, mesh, clusterIndex and
// cluster: those of the part cluster.
float4 VgRigidVertexInput(uint recordWord, uint constants, float4x4 partToObject, uint partMesh, VgMeshEntry mesh,
    uint clusterIndex, VgClusterRecord cluster, uint channel, uint local)
{
    float4 value = 0.0;
    bool found = false;
    [branch]
    if (channel == VG_CHANNEL_COLOR && (constants & 1u) != 0u)
    {
        value = VgCardColor(_VgMeshRows[recordWord / 4u].z);
        found = true;
    }
    else if (channel < VG_CHANNEL_UV0)
    {
        VgAttributeLayout layout = VgFindAttribute(partMesh, mesh, clusterIndex, channel);
        if (layout.found)
        {
            value = VgReadAttribute(cluster, layout, local);
            if (channel == VG_CHANNEL_NORMAL)
            {
                float3 normal = VgCofactorNormal(partToObject._m00_m10_m20, partToObject._m01_m11_m21,
                    partToObject._m02_m12_m22, value.xyz);
                value.xyz = normal * rsqrt(max(dot(normal, normal), 1e-20));
            }
            found = true;
        }
    }
    else
    {
        // From the channel down to UV0: the first UV channel that the record or the part has.
        uint highest = min(channel - VG_CHANNEL_UV0, 3u);
        [unroll]
        for (uint step = 0u; step < 4u; step++)
        {
            uint uv = 3u - step;
            [branch]
            if (!found && uv <= highest)
            {
                if ((constants & (2u << uv)) != 0u)
                {
                    value = asfloat(_VgMeshRows[VgRigidConstantRow(recordWord, constants, uv)]);
                    found = true;
                }
                else
                {
                    VgAttributeLayout layout = VgFindAttribute(partMesh, mesh, clusterIndex, VG_CHANNEL_UV0 + uv);
                    if (layout.found)
                    {
                        value = VgReadAttribute(cluster, layout, local);
                        found = true;
                    }
                }
            }
        }
    }
    return found ? value : VgMissingVertexInput(partMesh, mesh, clusterIndex, channel);
}

// The vertex input of a vertex of an assembly part cluster in the object space of the instance, as the resolve gives
// it: for a card the corner values blended with the vertex weights (VgCardVertexInput), for a rigid part its own channels
// and the instance constants (VgRigidVertexInput). card: the record word + 1 of the visible entry (not 0); clusterId:
// the cluster id of the part cluster. The masked passes read their clip inputs with it.
float4 VgPartVertexInput(uint card, uint clusterId, VgClusterRecord cluster, uint channel, uint local)
{
    uint recordWord = card - 1u;
    VgCard record = VgLoadCard(recordWord);
    VgMeshEntry mesh = VgLoadMesh(record.partMesh);
    uint clusterIndex = clusterId - mesh.clusterStart / VG_CLUSTER_WORDS;
    float4 value;
    [branch]
    if (VgIsRigidRecord(record.channels))
    {
        value = VgRigidVertexInput(recordWord, record.channels, VgCardToObject(record), record.partMesh, mesh,
            clusterIndex, cluster, channel, local);
    }
    else
    {
        float2 uv0 = 0.0;
        if (channel >= VG_CHANNEL_UV0)
        {
            VgAttributeLayout layout = VgFindAttribute(record.partMesh, mesh, clusterIndex, VG_CHANNEL_UV0);
            uv0 = VgReadAttribute(cluster, layout, local).xy;
        }
        value = VgCardVertexInput(recordWord, record.channels, channel, VgCardWeights(VgClusterPosition(cluster, local)),
            uv0);
    }
    return value;
}

// The object-space normal of a vertex of an assembly part cluster for the shadow bias (0 without normals): the card
// corner normals blended, or the own normal of a rigid part through its transform. recordWord: the record word (the
// visible entry card - 1), clusterId: the cluster id of the part cluster.
float3 VgPartNormalOS(uint recordWord, uint clusterId, VgClusterRecord cluster, uint local)
{
    VgCard card = VgLoadCard(recordWord);
    float3 normal;
    [branch]
    if (VgIsRigidRecord(card.channels))
    {
        VgMeshEntry mesh = VgLoadMesh(card.partMesh);
        VgAttributeLayout layout = VgFindAttribute(card.partMesh, mesh, clusterId - mesh.clusterStart / VG_CLUSTER_WORDS,
            VG_CHANNEL_NORMAL);
        normal = VgRigidNormalToObject(card, VgReadAttribute(cluster, layout, local).xyz);
    }
    else
    {
        normal = VgCardNormalOS(recordWord, card.channels, VgClusterPosition(cluster, local));
    }
    return normal;
}

// The largest axis scale of a matrix (bounding spheres and errors grow with it).
float VgMaximumScale(float4x4 objectToWorld)
{
    float3 x = objectToWorld._m00_m10_m20;
    float3 y = objectToWorld._m01_m11_m21;
    float3 z = objectToWorld._m02_m12_m22;
    return sqrt(max(dot(x, x), max(dot(y, y), dot(z, z))));
}

// An indirect dispatch of one group for each list entry. A dispatch row has at most VG_MAX_GROUP_ROW groups, and all
// rows have the same width, so the last row has few empty groups (a full first row can leave almost a row empty).
#define VG_MAX_GROUP_ROW 65535u

uint3 VgDispatchGrid(uint count)
{
    uint rows = (count + VG_MAX_GROUP_ROW - 1u) / VG_MAX_GROUP_ROW;
    return uint3(rows == 0u ? 0u : (count + rows - 1u) / rows, rows, 1u);
}

// The list entry of a group of a VgDispatchGrid dispatch. It can be the count or more in the last row. rowWidth is the
// x group count of the dispatch: the kernel reads it from its own dispatch arguments, because an integer division in
// each thread costs about 9 % of the software raster (GPU profile 2026-11-19).
uint VgDispatchEntry(uint2 group, uint rowWidth)
{
    return group.y * rowWidth + group.x;
}

// (_VgMaxVisible is declared above with the brick id helpers.)
// The visible cluster lists of a view: VgListStart(list) + entry, two words each (instance slot, VgClusterId).
// The visibility id of a pixel is (list entry + 1) << 7 | cluster triangle (below 2^31, VgFrameBuffers caps the list
// entries to 2^24 - 1), or for a brick of a voxel cluster VgBrickPixelId (0x80000000 | pass << 30 | (entry in the brick
// list of the pass + 1) << 7 | brick; a brick list holds fewer than 2^23 entries); 0 means no virtual geometry.

// The visibility of the camera view (VgCameraRenderer): for each pixel the visibility id and the device depth bits.
// With 64-bit atomics both are in one buffer, one 64-bit value for each pixel (x = id, y = depth); without them in a
// render texture. _VgVisibilityFromBuffer selects the source, so the readers have one variant.
Texture2D<uint2> _VgVisibilityTexture;
StructuredBuffer<uint2> _VgVisibilityBuffer;
uint _VgVisibilityWidth;
uint _VgVisibilityFromBuffer;

// The visibility id (x, 0 = no virtual geometry) and the depth bits (y) of a pixel.
uint2 VgLoadVisibility(uint2 pixel)
{
    uint2 visibility;
    [branch]
    if (_VgVisibilityFromBuffer != 0u)
    {
        visibility = _VgVisibilityBuffer[pixel.y * _VgVisibilityWidth + pixel.x];
    }
    else
    {
        visibility = _VgVisibilityTexture.Load(int3(pixel, 0));
    }
    return visibility;
}

// True when a triangle (corners in world space, in their stored order) faces away from the viewer. The hardware rasters cull back faces, so a two-sided instance swaps
// two corners of such a triangle (VgTwoSidedCorner), which turns it to the viewer. viewer.w = 1: the world position of
// a perspective eye; viewer.w = 0: the world direction toward an orthographic viewer or a directional light. A front face
// winds clockwise as the viewer sees it; a mirrored instance turns its triangles over.
bool VgFacesAwayWS(float3 corner0, float3 corner1, float3 corner2, uint flags, float4 viewer)
{
    float3 normal = cross(corner1 - corner0, corner2 - corner0);
    if ((flags & VG_MIRRORED) != 0u) normal = -normal;
    float3 toViewer = viewer.w > 0.5 ? viewer.xyz - corner0 : viewer.xyz;
    return dot(normal, toViewer) < 0.0;
}

// VgFacesAwayWS for the cluster triangle with the local vertices locals (in their stored order).
bool VgFacesAway(VgInstanceRecord instance, VgClusterRecord cluster, uint3 locals, float4 viewer)
{
    return VgFacesAwayWS(mul(instance.objectToWorld, float4(VgClusterPosition(cluster, locals.x), 1.0)).xyz,
        mul(instance.objectToWorld, float4(VgClusterPosition(cluster, locals.y), 1.0)).xyz,
        mul(instance.objectToWorld, float4(VgClusterPosition(cluster, locals.z), 1.0)).xyz, instance.flags, viewer);
}

// The corner to draw for a hardware raster: corner 1 and 2 swap for a triangle of a two-sided instance that faces away
// from the viewer. corner is the corner after the swap of a mirrored instance.
uint VgTwoSidedCorner(VgInstanceRecord instance, VgClusterRecord cluster, uint3 locals, uint corner, float4 viewer)
{
    bool swap = false;
    [branch]
    if ((instance.flags & VG_TWO_SIDED) != 0u && corner != 0u)
    {
        swap = VgFacesAway(instance, cluster, locals, viewer);
    }
    return swap ? 3u - corner : corner;
}

// Skeleton wind as skinning (bone palette, VG_WIND).
#include "Packages/com.loogasoft.loogagraphicspro/VirtualGeometry/Rendering/ShaderLibrary/LoogaVgWind.hlsl"

// The material slot of a brick pixel (visible = instance slot, VgClusterId; brick = VgBrickIdBrick): the slot of its
// voxel. A brick of a wind instance is placed by its bone, as in the brick raster.
uint VgBrickPixelMaterialSlot(uint2 visible, uint brickIndex, uint2 pixel, float depth)
{
    VgClusterRecord cluster = VgLoadCluster(visible.y);
    VgBrick brick = VgLoadBrick(cluster, brickIndex);
    VgInstanceRecord instance = VgWindBrickInstance(VgLoadInstance(visible.x), visible.x, visible.y, cluster, brick);
    uint voxelIndex = VgBrickPixelVoxel(instance, cluster, brick, pixel, depth);
    return VgLoadVoxel(cluster, VgBrickRank(brick, voxelIndex)).materialSlot;
}

#endif
