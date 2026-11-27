#ifndef LOOGA_VG_DATA_INCLUDED
#define LOOGA_VG_DATA_INCLUDED

// Looga virtual geometry: the GPU scene buffers of VgScene and the decoding of the compact cluster format of
// VgMeshData. VgMeshDecoder (C#) is the CPU reference of these functions. Each scene buffer has two views of the same
// 32-bit words: 16-byte rows (StructuredBuffer<uint4>) for the records, so that a record row is one 128-bit load, and raw
// words (ByteAddressBuffer) for the bit streams. A raw load has no known alignment, so the driver can split a Load4 into
// four 32-bit loads (GPU profile 2026-11-19: memory-instruction throttle in the selection).

// Clusters (32 words each) and the bit-packed streams of all resident meshes.
ByteAddressBuffer _VgMeshData;
StructuredBuffer<uint4> _VgMeshRows;
// VG_MESH_ENTRY_WORDS words for each mesh slot.
StructuredBuffer<uint4> _VgMeshTableRows;
// VG_INSTANCE_WORDS words for each instance slot.
StructuredBuffer<uint4> _VgInstanceRows;

#define VG_INSTANCE_WORDS 32u
#define VG_MESH_ENTRY_WORDS 28u
#define VG_CLUSTER_WORDS 32u
// Rows (16 bytes) of one record.
#define VG_INSTANCE_ROWS 8u
#define VG_MESH_ENTRY_ROWS 7u
#define VG_CLUSTER_ROWS 8u
#define VG_DEAD_MESH 0xFFFFFFFFu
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
    uint fieldCount;
    float4 sphere;
};

// The GPU copy of a VgCluster record (VgScene): self-contained, so the rasters need no mesh table entry. The position,
// attribute and triangle starts are absolute words in _VgMeshData, and the last word (the group on the CPU) holds the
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
};

VgInstanceRecord VgLoadInstance(uint slot)
{
    uint row = slot * VG_INSTANCE_ROWS;
    VgInstanceRecord record;
    record.objectToWorld = float4x4(asfloat(_VgInstanceRows[row]), asfloat(_VgInstanceRows[row + 1u]),
        asfloat(_VgInstanceRows[row + 2u]), float4(0.0, 0.0, 0.0, 1.0));
    record.worldToObject = float4x4(asfloat(_VgInstanceRows[row + 3u]), asfloat(_VgInstanceRows[row + 4u]),
        asfloat(_VgInstanceRows[row + 5u]), float4(0.0, 0.0, 0.0, 1.0));
    uint4 tail = _VgInstanceRows[row + 6u];
    record.mesh = tail.x;
    record.materialSet = tail.y;
    record.flags = tail.z;
    record.renderingLayers = tail.w;
    return record;
}

// The mesh slot of an instance only (the cull reads it before the whole record).
uint VgInstanceMesh(uint slot)
{
    return _VgInstanceRows[slot * VG_INSTANCE_ROWS + 6u].x;
}

// The custom data of an instance (VgInstance.CustomData). VgLoadInstance does not read it, so only its readers pay the
// load.
float4 VgInstanceCustomData(uint slot)
{
    return asfloat(_VgInstanceRows[slot * VG_INSTANCE_ROWS + 7u]);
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
    mesh.fieldCount = row3.w;
    mesh.sphere = asfloat(_VgMeshTableRows[row + 4u]);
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
    cluster.triangleCount = row7.x;
    cluster.level = row7.y;
    cluster.materialMask = row7.z;
    cluster.positionStep = asfloat(row7.w);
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

// Reads count bits (0 to 32) at a bit offset from a word of _VgMeshData.
uint VgReadBits(uint baseWord, uint bit, uint count)
{
    uint value = 0u;
    if (count != 0u)
    {
        uint word = baseWord + (bit >> 5);
        uint shift = bit & 31u;
        value = _VgMeshData.Load(word * 4u) >> shift;
        if (shift + count > 32u)
        {
            value |= _VgMeshData.Load((word + 1u) * 4u) << (32u - shift);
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
    uint4 window = _VgMeshData.Load4((cluster.positionStart + (bit >> 5)) * 4u);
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
    uint4 window = uint4(_VgMeshData.Load2((cluster.triangleStart + (bit >> 5)) * 4u), 0u, 0u);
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

// The material bin of each material slot (VgScene.MaterialBins): VG_MATERIAL_SET_WORDS words for each material set.
StructuredBuffer<uint> _VgMaterialBins;
#define VG_MATERIAL_SET_WORDS 32u
#define VG_NO_BIN 0xFFFFFFFFu

uint VgMaterialBin(uint materialSet, uint slot)
{
    return _VgMaterialBins[materialSet * VG_MATERIAL_SET_WORDS + slot];
}

// The material set of an instance only (row 6, word y of the record).
uint VgInstanceMaterialSet(uint slot)
{
    return _VgInstanceRows[slot * VG_INSTANCE_ROWS + 6u].y;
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
            layout.bitOffset += VgByteSum(_VgMeshData.Load((bitsBase + full) * 4u));
        }
        // The bit counts of the channel's codes: the bytes from the channel's first component, over at most two
        // words.
        uint2 countWords = _VgMeshData.Load2((bitsBase + word) * 4u);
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
        layout.minimum = _VgMeshData.Load4((rangeStart + component) * 4u);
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
            uint4 window = VgShiftWindow(_VgMeshData.Load4((cluster.attributeStart + (bit >> 5)) * 4u), shift);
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

// The visible cluster lists of a view: list * _VgMaxVisible + entry, two words each (instance slot, VgClusterId).
// The visibility id of a pixel is (list entry + 1) << 7 | cluster triangle; 0 means no virtual geometry.
uint _VgMaxVisible;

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

#endif
