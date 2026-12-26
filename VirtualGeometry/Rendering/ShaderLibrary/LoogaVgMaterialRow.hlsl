#ifndef LOOGA_VG_MATERIAL_ROW_INCLUDED
#define LOOGA_VG_MATERIAL_ROW_INCLUDED
// Writes the bound material to its row (LoogaVgManyMaterials.hlsl). The ManyMaterials file of the shader calls LoogaVgPut for each value, in
// the order of struct LoogaVgMaterial, so the row gets the layout that the struct has in a constant buffer.

RWByteAddressBuffer _LoogaVgMaterialsWrite;
// x = the block of 64 rows (65,536 bytes), y = the row in the block.
uint4 _LoogaVgMaterialRow;
// The numbers of the textures in the permanent texture list.
uint4 _LoogaVgMaterialMaps[4];

static uint LoogaVgPutOffset;
static uint LoogaVgPutStart;
static bool LoogaVgPutWrites;

// The place of a value of some bytes: a value never crosses a border of 16 bytes in a constant buffer.
uint LoogaVgPutPlace(uint bytes)
{
    if ((LoogaVgPutOffset & 15u) + bytes > 16u) LoogaVgPutOffset = (LoogaVgPutOffset + 15u) & ~15u;
    uint place = LoogaVgPutOffset;
    LoogaVgPutOffset += bytes;
    return LoogaVgPutStart + place;
}

void LoogaVgPut(float value)
{
    uint place = LoogaVgPutPlace(4u);
    if (LoogaVgPutWrites) _LoogaVgMaterialsWrite.Store(place, asuint(value));
}

void LoogaVgPut(int value)
{
    uint place = LoogaVgPutPlace(4u);
    if (LoogaVgPutWrites) _LoogaVgMaterialsWrite.Store(place, asuint(value));
}

void LoogaVgPut(float2 value)
{
    uint place = LoogaVgPutPlace(8u);
    if (LoogaVgPutWrites) _LoogaVgMaterialsWrite.Store2(place, asuint(value));
}

void LoogaVgPut(float3 value)
{
    uint place = LoogaVgPutPlace(12u);
    if (LoogaVgPutWrites) _LoogaVgMaterialsWrite.Store3(place, asuint(value));
}

void LoogaVgPut(float4 value)
{
    uint place = LoogaVgPutPlace(16u);
    if (LoogaVgPutWrites) _LoogaVgMaterialsWrite.Store4(place, asuint(value));
}

// The ManyMaterials file of the shader has it.
void LoogaVgPutBoundMaterial();

// struct LoogaVgMaterialEntry: the texture numbers, then the values.
void LoogaVgStoreMaterialRow()
{
    // The first pass only finds the size of a row.
    LoogaVgPutWrites = false;
    LoogaVgPutStart = 0u;
    LoogaVgPutOffset = 64u;
    LoogaVgPutBoundMaterial();
    uint bytes = (LoogaVgPutOffset + 15u) & ~15u;
    // 64 rows of 1,024 bytes fill a block. A larger row would write in the next block.
    if (bytes > 1024u) return;

    LoogaVgPutStart = _LoogaVgMaterialRow.x * 65536u + min(_LoogaVgMaterialRow.y, 63u) * bytes;
    [unroll]
    for (uint index = 0u; index < 4u; index++)
    {
        _LoogaVgMaterialsWrite.Store4(LoogaVgPutStart + index * 16u, _LoogaVgMaterialMaps[index]);
    }
    LoogaVgPutWrites = true;
    LoogaVgPutOffset = 64u;
    LoogaVgPutBoundMaterial();
}

#endif
