// Virtual shadow pages of the Looga Shadows clipmap levels (phase 1a: marking and a coverage check).
// Pages lie on a fixed light-space grid of LOOGA_PAGE_TEXELS texels per level. The texel-snapped level window moves
// over this grid, so a page keeps its global coordinates while the camera moves. A level keeps its marks in a
// toroidal table of LOOGA_PAGE_TABLE_SIZE x LOOGA_PAGE_TABLE_SIZE bits: one word per table row, one bit per column.
#ifndef LOOGA_SHADOW_PAGES_INCLUDED
#define LOOGA_SHADOW_PAGES_INCLUDED

#define LOOGA_PAGE_TEXELS 128
#define LOOGA_PAGE_TEXEL_SHIFT 7
#define LOOGA_PAGE_TABLE_SIZE 32
#define LOOGA_PAGE_LEVEL_WORDS 32
#define LOOGA_PAGE_LEVEL_COUNT 4

// xy: global texel of the level's local texel (0, 0). The values are whole numbers.
float4 _LoogaPageOrigins[LOOGA_PAGE_LEVEL_COUNT];

int2 LoogaGlobalTexel(int level, int2 localTexel)
{
    return localTexel + (int2)_LoogaPageOrigins[level].xy;
}

// Arithmetic shift, so negative texels go to the page below them.
int2 LoogaGlobalPage(int2 globalTexel)
{
    return globalTexel >> LOOGA_PAGE_TEXEL_SHIFT;
}

uint LoogaPageWord(int level, int2 globalPage)
{
    return (uint)level * LOOGA_PAGE_LEVEL_WORDS + ((uint)globalPage.y & (LOOGA_PAGE_TABLE_SIZE - 1));
}

uint LoogaPageBit(int2 globalPage)
{
    return 1u << ((uint)globalPage.x & (LOOGA_PAGE_TABLE_SIZE - 1));
}

// Bits of the columns firstColumn to firstColumn + count - 1 of a table row, with toroidal wrap. count < 32.
uint LoogaPageRowMask(int firstColumn, int count)
{
    uint ones = (1u << (uint)count) - 1u;
    uint shift = (uint)firstColumn & (LOOGA_PAGE_TABLE_SIZE - 1);
    return shift == 0u ? ones : (ones << shift) | (ones >> (LOOGA_PAGE_TABLE_SIZE - shift));
}

#if defined(_LOOGA_SHADOW_PAGES)
// Page table: per level 32 x 32 entries in toroidal order (row-major), the physical page index + 1, or 0.
StructuredBuffer<uint> _LoogaPageTable;
// Physical pages: square grid of 128 x 128 texel pages, stored shadow depth. R32 float, which comparison samplers
// support, so a tap inside one page filters in hardware like the atlas.
TEXTURE2D_FLOAT(_LoogaPagePool);
SAMPLER_CMP(sampler_LoogaPagePoolLinearClampCompare);
// x: physical pages per pool row, y: one over the pool size in texels.
float4 _LoogaPagePoolData;

#define LOOGA_PAGE_TABLE_LEVEL_ENTRIES (LOOGA_PAGE_TABLE_SIZE * LOOGA_PAGE_TABLE_SIZE)

// The table entry (physical page + 1, or 0 for a level without pages) of an atlas texel, and the texel's global
// light-space texel. Taps stay inside the level window, where every page of a paged level has a physical page.
uint LoogaPageEntry(int2 atlasTexel, out int2 globalTexel)
{
    int tileResolution = (int)_LoogaVirtualShadowAtlasSize.z;
    int2 tile = clamp(atlasTexel / tileResolution, 0, 1);
    int level = tile.x + tile.y * 2;
    int2 localTexel = clamp(atlasTexel - tile * tileResolution, 0, tileResolution - 1);
    globalTexel = LoogaGlobalTexel(level, localTexel);
    int2 globalPage = LoogaGlobalPage(globalTexel);
    return _LoogaPageTable[(uint)level * LOOGA_PAGE_TABLE_LEVEL_ENTRIES +
        ((uint)globalPage.y & (LOOGA_PAGE_TABLE_SIZE - 1)) * LOOGA_PAGE_TABLE_SIZE +
        ((uint)globalPage.x & (LOOGA_PAGE_TABLE_SIZE - 1))];
}

// Pool texel of a global texel on a physical page.
int2 LoogaPhysicalTexel(uint entry, int2 globalTexel)
{
    uint physicalPage = entry - 1u;
    uint poolPages = (uint)_LoogaPagePoolData.x;
    return int2(physicalPage % poolPages, physicalPage / poolPages) * LOOGA_PAGE_TEXELS +
        (globalTexel & (LOOGA_PAGE_TEXELS - 1));
}

// Stored depth of an atlas texel, read through the page table: the page holds all casters (a static page, or the
// dynamic page that merged it with the level's other casters). A level without pages reads the atlas tile.
float LoogaLoadPagedDepth(int2 atlasTexel)
{
    int2 globalTexel;
    uint entry = LoogaPageEntry(atlasTexel, globalTexel);
    if (entry == 0u)
        return LOAD_TEXTURE2D_LOD(_LoogaVirtualShadowDepthAtlas, atlasTexel, 0).r;

    return LOAD_TEXTURE2D_LOD(_LoogaPagePool, LoogaPhysicalTexel(entry, globalTexel), 0).r;
}

// Point sample of the stored depth at an atlas UV (the texel that a point sampler selects).
float LoogaSamplePagedRawDepth(float2 atlasUv)
{
    return LoogaLoadPagedDepth((int2)floor(atlasUv * _LoogaVirtualShadowAtlasSize.x));
}

// Bilinear depth comparison at an atlas UV. When the four texels lie on one page (127 of 128 rows and columns), one
// table lookup and one hardware comparison sample of the pool (or of the atlas, for a level without pages) give
// exactly the atlas result. At a page border, four texel comparisons with 8-bit bilinear weights emulate it.
float LoogaSamplePagedComparison(float2 atlasUv, float comparisonDepth)
{
    float2 texelPosition = atlasUv * _LoogaVirtualShadowAtlasSize.x - 0.5;
    int2 firstTexel = (int2)floor(texelPosition);
    int2 globalTexel;
    uint entry = LoogaPageEntry(firstTexel, globalTexel);
    if (entry == 0u)
    {
        return SAMPLE_TEXTURE2D_SHADOW(
            _LoogaVirtualShadowAtlas,
            sampler_LoogaVirtualShadowAtlas,
            float3(atlasUv, comparisonDepth));
    }

    if (all((globalTexel & (LOOGA_PAGE_TEXELS - 1)) != LOOGA_PAGE_TEXELS - 1))
    {
        float2 poolPosition = LoogaPhysicalTexel(entry, globalTexel) + 0.5 + (texelPosition - firstTexel);
        return SAMPLE_TEXTURE2D_SHADOW(
            _LoogaPagePool,
            sampler_LoogaPagePoolLinearClampCompare,
            float3(poolPosition * _LoogaPagePoolData.y, comparisonDepth));
    }

    // Hardware filtering keeps 8 fraction bits of the texel position.
    float2 weight = round((texelPosition - firstTexel) * 256.0) / 256.0;
    float4 stored = float4(
        LoogaLoadPagedDepth(firstTexel),
        LoogaLoadPagedDepth(firstTexel + int2(1, 0)),
        LoogaLoadPagedDepth(firstTexel + int2(0, 1)),
        LoogaLoadPagedDepth(firstTexel + int2(1, 1)));
    // The comparison sampler clamps the reference depth to the depth range.
    comparisonDepth = saturate(comparisonDepth);
#if UNITY_REVERSED_Z
    float4 lit = comparisonDepth >= stored ? 1.0 : 0.0;
#else
    float4 lit = comparisonDepth <= stored ? 1.0 : 0.0;
#endif
    return lerp(lerp(lit.x, lit.y, weight.x), lerp(lit.z, lit.w, weight.x), weight.y);
}
#endif

#if defined(_LOOGA_PAGE_CHECK)
// Marks of the pages that the resolve reads, at word level * 32 + table row.
StructuredBuffer<uint> _LoogaPageMarks;
// 0: no check (no marks this frame). 1: a tap that reads an unmarked page returns lit. 2: it returns shadowed.
// 3: as 2, with the minimum marks (control of the check).
int _LoogaPageCheckMode;

// The minimum marks follow the resolve marks (LoogaShadowPageMark.compute).
#define LOOGA_PAGE_MINIMUM_MARKS_OFFSET (LOOGA_PAGE_LEVEL_COUNT * LOOGA_PAGE_LEVEL_WORDS)

bool LoogaPageCheckShadowsUnmarked()
{
    return _LoogaPageCheckMode >= 2;
}

bool LoogaIsAtlasTexelMarked(int2 atlasTexel)
{
    if (_LoogaPageCheckMode == 0)
        return true;

    int tileResolution = (int)_LoogaVirtualShadowAtlasSize.z;
    int2 tile = clamp(atlasTexel / tileResolution, 0, 1);
    int level = tile.x + tile.y * 2;
    int2 localTexel = clamp(atlasTexel - tile * tileResolution, 0, tileResolution - 1);
    int2 globalPage = LoogaGlobalPage(LoogaGlobalTexel(level, localTexel));
    uint word = LoogaPageWord(level, globalPage) + (_LoogaPageCheckMode == 3 ? LOOGA_PAGE_MINIMUM_MARKS_OFFSET : 0u);
    return (_LoogaPageMarks[word] & LoogaPageBit(globalPage)) != 0u;
}

// True when a point sample at the atlas UV reads a marked page.
bool LoogaIsPointTapMarked(float2 atlasUv)
{
    return LoogaIsAtlasTexelMarked((int2)floor(atlasUv * _LoogaVirtualShadowAtlasSize.x));
}

// True when the four texels of a bilinear sample at the atlas UV are on marked pages.
bool LoogaIsBilinearTapMarked(float2 atlasUv)
{
    int2 firstTexel = (int2)floor(atlasUv * _LoogaVirtualShadowAtlasSize.x - 0.5);
    return LoogaIsAtlasTexelMarked(firstTexel) &&
        LoogaIsAtlasTexelMarked(firstTexel + int2(1, 0)) &&
        LoogaIsAtlasTexelMarked(firstTexel + int2(0, 1)) &&
        LoogaIsAtlasTexelMarked(firstTexel + int2(1, 1));
}
#endif

#endif
