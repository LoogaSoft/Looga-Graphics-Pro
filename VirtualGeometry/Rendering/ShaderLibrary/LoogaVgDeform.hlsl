#ifndef LOOGA_VG_DEFORM_INCLUDED
#define LOOGA_VG_DEFORM_INCLUDED

// Looga virtual geometry: reads the moved vertices of the vertex pre-pass. Include LoogaVgData.hlsl first.

// The vertex pre-pass (LoogaVgCull.compute VgDeformVertices, VgView.Deform.cs): the moved object-space position and normal of
// each vertex of the wind clusters of the lists of a camera pass are in _VgDeformed from the first vertex in _VgDeformBase
// (one word for each visible list entry; VG_NO_DEFORM: none). With _VgDeformEnabled 1 the hardware bins read them, so the
// three draws of a vertex do not each move it with the wind again; the resolve reads them with _VgDeformResolve 1, the software
// raster with its own switch (LoogaVgRaster.compute).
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

#endif
