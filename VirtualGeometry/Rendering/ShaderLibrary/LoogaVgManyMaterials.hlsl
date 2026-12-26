#ifndef LOOGA_VG_MANY_MATERIALS_INCLUDED
#define LOOGA_VG_MANY_MATERIALS_INCLUDED
// One shading job for the pixels of many materials (VgComputeShading.ManyMaterials.cs), as the bindless shading of Unreal Nanite. All 64
// pixels of a shading group have one material (LoogaVgClassify.compute _VgGroupTable), so the group finds its values and textures once.
// - The values of each material are in a row of _LoogaVgMaterials. The table of the shading groups has the number of the row.
// - The textures are in the permanent texture list (LoogaBindlessTextures): the row has the number of each texture, _LoogaBindlessSlots the
//   place of each number, and the shader reads the descriptor heap at _LoogaBindlessBase + place.
// The material file defines the struct LoogaVgMaterial and the function LoogaVgSamplerTextures before it includes this file, and then a function and a macro for each value.
// Call LoogaVgSelectMaterial before the first use of a material value, with the same row in all threads of a group.

// The rows of a job: a constant buffer has at most 64 KB (VgComputeShading.ManyMaterials.cs RowsPerBlock).
#define LOOGA_VG_ROWS 64u
// The last place of the texture list (looga_bindless.cpp Places - 1).
#define LOOGA_VG_LAST_PLACE 16383u

// The texture numbers and the values of a material (LoogaVgMaterialRow.hlsl writes them).
struct LoogaVgMaterialEntry
{
    uint4 maps[4];
    LoogaVgMaterial values;
};

// A constant buffer, as the material values of Unreal: the GPU reads it faster than a byte address buffer.
cbuffer LoogaVgMaterialRows
{
    LoogaVgMaterialEntry _LoogaVgMaterials[LOOGA_VG_ROWS];
};
StructuredBuffer<uint> _LoogaBindlessSlots;
uint _LoogaBindlessBase;

static uint LoogaVgRow = 0u;

// row: the row of the material in the block of the job.
void LoogaVgSelectMaterial(uint row)
{
    // The list never starts at 0. See LoogaVgSamplerTextures.
    [branch]
    if (_LoogaBindlessBase == 0u) row = (uint)LoogaVgSamplerTextures();
    // One value for the group: the compiler and the driver then know that all threads read the same row and the same textures.
    LoogaVgRow = WaveReadLaneFirst(min(row, LOOGA_VG_ROWS - 1u));
}

// A function that reads one value: LoogaVgMaterial_BaseColor(). The macro _BaseColor then calls it. A macro with its own name in its text
// (row._BaseColor) is not possible: the preprocessor of Unity expands the name again inside other macros.
#define LOOGA_VG_MATERIAL_VALUE(type, name) type LoogaVgMaterial##name() { return _LoogaVgMaterials[LoogaVgRow].values.name; }

Texture2D<float4> LoogaVgMaterialTexture(uint map)
{
    uint number = _LoogaVgMaterials[LoogaVgRow].maps[map >> 2][map & 3u];
    uint place = min(_LoogaBindlessSlots[number], LOOGA_VG_LAST_PLACE);
    return ResourceDescriptorHeap[_LoogaBindlessBase + place];
}

#endif
