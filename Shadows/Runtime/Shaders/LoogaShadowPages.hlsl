// Virtual shadow pages of the Looga Shadows clipmap levels (phase 1a: marking and a coverage check).
// Pages lie on a fixed light-space grid of LOOGA_PAGE_TEXELS texels per level. The texel-snapped level window moves
// over this grid, so a page keeps its global coordinates while the camera moves. A level keeps its marks in a
// toroidal table of LOOGA_PAGE_TABLE_SIZE x LOOGA_PAGE_TABLE_SIZE bits: one word per table row, one bit per column.
#ifndef LOOGA_SHADOW_PAGES_INCLUDED
#define LOOGA_SHADOW_PAGES_INCLUDED

#define LOOGA_PAGE_TEXELS 128
#define LOOGA_PAGE_TEXEL_SHIFT 7
// A physical page in the pool holds one more column and row (the apron): the first column and row of the next pages.
#define LOOGA_PAGE_STRIDE (LOOGA_PAGE_TEXELS + 1)
#define LOOGA_PAGE_TABLE_SIZE 32
#define LOOGA_PAGE_LEVEL_WORDS 32
// The most clipmap levels (LoogaShadowPageStatistics.LevelCount). Per-level arrays have this length; a frame uses
// _LoogaClipmapCount of them.
#ifndef LOOGA_SHADOW_LEVEL_CAPACITY
#define LOOGA_SHADOW_LEVEL_CAPACITY 10
#endif
#define LOOGA_PAGE_LEVEL_COUNT LOOGA_SHADOW_LEVEL_CAPACITY
#include "Packages/com.loogasoft.loogagraphicspro/Shadows/Runtime/Shaders/LoogaShadowPageRects.hlsl"

// xy: global texel of the level's local texel (0, 0). The values are whole numbers. z: 1 when the level has pages this
// frame (a level without pages draws all its casters into its atlas tile, for example in the frame of a level jump).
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

// A page table entry is 0 for no physical page. Otherwise it holds the pool texel of the physical page's first texel
// (bits 0 to 13: x, bits 14 to 27: y) and the level difference + 1 (bits 28 to 31). The resolve then needs no row and
// column math per tap. D3D12 textures have at most 16384 texels per side, so 14 bits hold every pool texel.
// Level difference 0: the page is on the entry's level. A propagated entry (stage C2 step 6d1, doubling levels) has a
// difference d > 0: the page is the ancestor page on level + d, the nearest coarser level that has a page there.
#define LOOGA_PAGE_ENTRY_ORIGIN_MASK 0x3FFFu
#define LOOGA_PAGE_ENTRY_LEVEL_SHIFT 28u

uint LoogaEncodePageEntry(uint2 poolOrigin)
{
    return (1u << LOOGA_PAGE_ENTRY_LEVEL_SHIFT) | (poolOrigin.y << 14) | poolOrigin.x;
}

uint2 LoogaPageEntryOrigin(uint entry)
{
    return uint2(entry & LOOGA_PAGE_ENTRY_ORIGIN_MASK, (entry >> 14) & LOOGA_PAGE_ENTRY_ORIGIN_MASK);
}

// The level difference of a non-zero entry.
int LoogaPageEntryLevelDifference(uint entry)
{
    return (int)(entry >> LOOGA_PAGE_ENTRY_LEVEL_SHIFT) - 1;
}

// The entry of a finer level levelDifference levels below the entry's level: the same page, a larger difference.
uint LoogaPropagatePageEntry(uint entry, int levelDifference)
{
    uint difference = (uint)(LoogaPageEntryLevelDifference(entry) + levelDifference);
    return (entry & ((1u << LOOGA_PAGE_ENTRY_LEVEL_SHIFT) - 1u)) | ((difference + 1u) << LOOGA_PAGE_ENTRY_LEVEL_SHIFT);
}

// The table index of a global page of a level (toroidal, row-major).
uint LoogaPageTableIndex(int level, int2 globalPage)
{
    return (uint)level * LOOGA_PAGE_TABLE_SIZE * LOOGA_PAGE_TABLE_SIZE +
        ((uint)globalPage.y & (LOOGA_PAGE_TABLE_SIZE - 1)) * LOOGA_PAGE_TABLE_SIZE +
        ((uint)globalPage.x & (LOOGA_PAGE_TABLE_SIZE - 1));
}

#if defined(_LOOGA_PAGE_CHECK)
// 0: no check (no marks this frame). 1: a tap that reads an unmarked page returns lit. 2: it returns shadowed.
// 3: as 2, with the minimum marks (control of the check). 5: a tap on a paged level that finds no physical page
// returns shadowed instead of the next coarser level (receiver-driven allocation check). 6: a tap whose fallback chain
// ends on a paged level without a physical page returns shadowed (hole check).
int _LoogaPageCheckMode;
#define LOOGA_PAGE_CHECK_UNALLOCATED 5
#define LOOGA_PAGE_CHECK_HOLES 6
#endif

// _LOOGA_SHADOW_PAGES_PROPAGATED: pages whose empty entries mean that no level has a page there (propagated entries,
// doubling levels). Those taps have no fallback loop, which would hold registers in every tap.
#if defined(_LOOGA_SHADOW_PAGES_PROPAGATED) && !defined(_LOOGA_SHADOW_PAGES)
#define _LOOGA_SHADOW_PAGES
#endif

#if defined(_LOOGA_SHADOW_PAGES)
// Page table: per level 32 x 32 entries in toroidal order (row-major), see LoogaEncodePageEntry.
StructuredBuffer<uint> _LoogaPageTable;
// Physical pages: square grid of 129 x 129 texel pages (128 x 128 and the apron), stored shadow depth as R32 uint
// bits, so GPU casters can write them with InterlockedMax (positive floats order like their bits). Integer textures
// have no comparison sampling: a bilinear comparison tap reads its four texels with one Gather (or four loads) and
// weights the comparisons as the hardware filter of the atlas does.
Texture2D<uint> _LoogaPagePool;
// The Gather needs a plain sampler (point, clamp). A shader near its sampler limit can name one that it has
// (LOOGA_PAGE_POOL_SAMPLER), or define LOOGA_PAGE_POOL_LOADS to read the texels with loads and use no sampler. It can
// also name its own comparison of the atlas for levels without pages (LoogaTransparentShadowPages.hlsl uses URP's).
#if !defined(LOOGA_PAGE_POOL_LOADS) && !defined(LOOGA_PAGE_POOL_SAMPLER)
SAMPLER(sampler_LoogaPagePoolPointClamp);
#define LOOGA_PAGE_POOL_SAMPLER sampler_LoogaPagePoolPointClamp
#endif
#ifndef LOOGA_PAGE_ATLAS_COMPARISON
#define LOOGA_PAGE_ATLAS_COMPARISON(coord3) \
    SAMPLE_TEXTURE2D_SHADOW(_LoogaVirtualShadowAtlas, sampler_LoogaVirtualShadowAtlas, coord3)
#endif
// x: physical pages per pool row, yz: one over the pool width and height in texels (the pool is not square).
float4 _LoogaPagePoolData;
// Per level, the next coarser level for a page without a physical page (receiver-driven allocation): x = texel size
// over the next level's texel size, zw = offset of the next level's local texels, y = depth offset to the next level
// (added to a depth of this level). x = 0: the level has no fallback (a level without pages reads the atlas tile); then
// y = 1 when there is no atlas tile to read (a scratch frame): a texel without a page has no blocker.
// Each level window lies inside the next level's window, so the next level holds every place of the finer level.
// With propagated entries (stage C2 step 6d1) every level has x = 0 and y = 1: an empty entry has no page on any level.
float4 _LoogaPageFallback[LOOGA_PAGE_LEVEL_COUNT];
// Per level, x: the depth row w of the level's shadow transform. Levels share the light rotation and depth range, so a
// depth of level l is a depth of level m minus (x of m - x of l).
float4 _LoogaPageDepthRows[LOOGA_PAGE_LEVEL_COUNT];

// The table entry (0: no physical page) of a texel of a level's atlas tile, and the texel's global light-space texel.
// The resolve keeps its taps inside the level's tile, so the tile need not be found or clamped per tap.
uint LoogaPageEntry(int2 atlasTexel, int level, out int2 globalTexel)
{
    int tileResolution = (int)_LoogaVirtualShadowAtlasSize.z;
    int2 tileOrigin = int2(level & 1, level >> 1) * tileResolution;
    globalTexel = atlasTexel - tileOrigin + (int2)_LoogaPageOrigins[level].xy;
    return _LoogaPageTable[LoogaPageTableIndex(level, LoogaGlobalPage(globalTexel))];
}

// Pool texel of a global texel on a physical page.
int2 LoogaPhysicalTexel(uint entry, int2 globalTexel)
{
    return (int2)LoogaPageEntryOrigin(entry) + (globalTexel & (LOOGA_PAGE_TEXELS - 1));
}

// The depth to add to a comparison depth of a level for a page levelDifference levels coarser.
float LoogaPageDepthOffset(int level, int levelDifference)
{
    return _LoogaPageDepthRows[level + levelDifference].x - _LoogaPageDepthRows[level].x;
}

// A continuous atlas texel position of a level (texel corners at whole numbers) on the next coarser level.
float2 LoogaNextLevelTexelPosition(float2 texelPosition, int level)
{
    float tileResolution = _LoogaVirtualShadowAtlasSize.z;
    float4 fallback = _LoogaPageFallback[level];
    int nextLevel = level + 1;
    float2 localTexel = texelPosition - float2(level & 1, level >> 1) * tileResolution;
    return localTexel * fallback.x + fallback.zw + float2(nextLevel & 1, nextLevel >> 1) * tileResolution;
}

#if defined(_LOOGA_PAGE_CHECK)
#define LOOGA_PAGE_CHECK_SHOWS_UNALLOCATED (_LoogaPageCheckMode == LOOGA_PAGE_CHECK_UNALLOCATED)
#define LOOGA_PAGE_CHECK_SHOWS_HOLES(level) (_LoogaPageCheckMode == LOOGA_PAGE_CHECK_HOLES && _LoogaPageOrigins[level].z > 0.0)
#else
#define LOOGA_PAGE_CHECK_SHOWS_UNALLOCATED false
#define LOOGA_PAGE_CHECK_SHOWS_HOLES(level) false
#endif

#if defined(_LOOGA_SHADOW_PAGES_PROPAGATED)
// No level has a page: no blocker (the hole check: a blocker at the near plane).
float LoogaLoadFallbackDepth(int2 atlasTexel, int level)
{
    return LOOGA_PAGE_CHECK_SHOWS_HOLES(level) ? 1.0 - UNITY_RAW_FAR_CLIP_VALUE : UNITY_RAW_FAR_CLIP_VALUE;
}
#else
// Stored depth of a texel whose page has no physical page: the next coarser level with a page, as a depth of the
// first level. A level without a fallback reads the atlas tile. No page at all gives the far plane (no blocker).
float LoogaLoadFallbackDepth(int2 atlasTexel, int level)
{
    float depth = UNITY_RAW_FAR_CLIP_VALUE;
    float depthOffset = 0.0;
    float2 texelPosition = atlasTexel + 0.5;
    bool done = false;
    [loop]
    for (int step = 0; step < LOOGA_PAGE_LEVEL_COUNT && !done; step++)
    {
        float4 fallback = _LoogaPageFallback[level];
        if (fallback.x <= 0.0)
        {
            // LOOGA_PAGE_NO_ATLAS: the includer draws into the atlas (the transparent fallback), so it cannot read it.
        #if defined(LOOGA_PAGE_NO_ATLAS)
            depth = UNITY_RAW_FAR_CLIP_VALUE;
        #else
            depth = fallback.y > 0.0
                ? UNITY_RAW_FAR_CLIP_VALUE
                : LOAD_TEXTURE2D_LOD(_LoogaVirtualShadowDepthAtlas, (int2)floor(texelPosition), 0).r - depthOffset;
        #endif
            // The hole check: a blocker at the near plane.
            if (LOOGA_PAGE_CHECK_SHOWS_HOLES(level))
                depth = 1.0 - UNITY_RAW_FAR_CLIP_VALUE;
            done = true;
        }
        else if (LOOGA_PAGE_CHECK_SHOWS_UNALLOCATED)
        {
            // The check: a blocker at the near plane.
            depth = 1.0 - UNITY_RAW_FAR_CLIP_VALUE;
            done = true;
        }
        else
        {
            texelPosition = LoogaNextLevelTexelPosition(texelPosition, level);
            depthOffset += fallback.y;
            level++;
            int2 globalTexel = 0;
            uint entry = LoogaPageEntry((int2)floor(texelPosition), level, globalTexel);
            if (entry != 0u)
            {
                depth = asfloat(_LoogaPagePool.Load(int3(LoogaPhysicalTexel(entry, globalTexel), 0))) - depthOffset;
                done = true;
            }
        }
    }

    return depth;
}
#endif

// Stored depth of an atlas texel, read through the page table: the page holds all casters (a static page, or the
// dynamic page that merged it with the level's other casters). A page without a physical page reads the next coarser
// level; a level without pages reads the atlas tile.
// The reads have one exit: FXC reports an early return inside an unrolled filter loop as a potentially
// uninitialized variable.
float LoogaLoadPagedDepth(int2 atlasTexel, int level)
{
    int2 globalTexel = 0;
    uint entry = LoogaPageEntry(atlasTexel, level, globalTexel);
    float depth;
    if (entry == 0u)
    {
        depth = LoogaLoadFallbackDepth(atlasTexel, level);
    }
    else
    {
        int levelDifference = LoogaPageEntryLevelDifference(entry);
        if (levelDifference == 0)
        {
            depth = asfloat(_LoogaPagePool.Load(int3(LoogaPhysicalTexel(entry, globalTexel), 0)));
        }
        else if (LOOGA_PAGE_CHECK_SHOWS_UNALLOCATED)
        {
            // The check: a blocker at the near plane.
            depth = 1.0 - UNITY_RAW_FAR_CLIP_VALUE;
        }
        else
        {
            // A propagated entry: the texel of the ancestor page holds the coarser texel at globalTexel >> d.
            int2 coarserTexel = globalTexel >> levelDifference;
            depth = asfloat(_LoogaPagePool.Load(int3(LoogaPhysicalTexel(entry, coarserTexel), 0))) -
                LoogaPageDepthOffset(level, levelDifference);
        }
    }
    return depth;
}

// 1 when a receiver at the comparison depth is lit by a texel of stored depth, as the comparison sampler of the
// atlas: a strict test (reversed Z: a larger depth is nearer to the light). An equal depth is in shadow; the
// same-frame page check measured this (D1 step 1: with >= some pixels changed by 0.25).
float LoogaPageCompare(float comparisonDepth, float storedDepth)
{
#if UNITY_REVERSED_Z
    return comparisonDepth > storedDepth ? 1.0 : 0.0;
#else
    return comparisonDepth < storedDepth ? 1.0 : 0.0;
#endif
}

// Bilinear comparison of the 2 x 2 pool texels from firstTexel at the fraction (texel units) of the tap.
float LoogaPagePoolComparison(int2 firstTexel, float2 fraction, float comparisonDepth)
{
#if defined(LOOGA_PAGE_POOL_LOADS)
    float4 stored = float4(
        asfloat(_LoogaPagePool.Load(int3(firstTexel + int2(0, 1), 0))),
        asfloat(_LoogaPagePool.Load(int3(firstTexel + int2(1, 1), 0))),
        asfloat(_LoogaPagePool.Load(int3(firstTexel + int2(1, 0), 0))),
        asfloat(_LoogaPagePool.Load(int3(firstTexel, 0))));
#else
    // The middle of the four texels: Gather returns (x: +y, y: +x +y, z: +x, w: first texel).
    float4 stored = asfloat(_LoogaPagePool.GatherRed(LOOGA_PAGE_POOL_SAMPLER, (firstTexel + 1.0) * _LoogaPagePoolData.yz));
#endif
    float4 lit = float4(
        LoogaPageCompare(comparisonDepth, stored.x),
        LoogaPageCompare(comparisonDepth, stored.y),
        LoogaPageCompare(comparisonDepth, stored.z),
        LoogaPageCompare(comparisonDepth, stored.w));
    float bottom = lerp(lit.w, lit.z, fraction.x);
    float top = lerp(lit.x, lit.y, fraction.x);
    return lerp(bottom, top, fraction.y);
}

// Point sample of the stored depth at an atlas UV of a level's tile (the texel that a point sampler selects).
float LoogaSamplePagedRawDepth(float2 atlasUv, int level)
{
    return LoogaLoadPagedDepth((int2)floor(atlasUv * _LoogaVirtualShadowAtlasSize.x), level);
}

// Bilinear comparison of a tap through a propagated entry (level difference d > 0). globalTexel and fraction are the
// tap's first texel and fraction on its own level. The coarser level's first texel is the global texel >> d or the
// texel before it. The texel before it can be on the neighbour of the ancestor page (U-C29 = B): that neighbour's own
// entry gives the exact result when the neighbour has a page on the same level. Otherwise the tap clamps into the
// ancestor page on that axis.
float LoogaSamplePropagatedComparison(uint entry, int2 globalTexel, float2 fraction, float comparisonDepth, int level,
    int levelDifference)
{
    int2 ancestorTexel = globalTexel >> levelDifference;
    // The tap's continuous position on the coarser level, relative to ancestorTexel, minus half a texel (-0.5 to 0.5).
    float2 position = ((globalTexel & ((1 << levelDifference) - 1)) + fraction + 0.5) *
        exp2(-(float)levelDifference) - 0.5;
    float2 firstOffset = floor(position);
    fraction = position - firstOffset;
    int2 coarserTexel = ancestorTexel + (int2)firstOffset;
    int2 ancestorPage = LoogaGlobalPage(ancestorTexel);
    bool2 outside = LoogaGlobalPage(coarserTexel) != ancestorPage;
    if (any(outside))
    {
        uint neighbour = _LoogaPageTable[LoogaPageTableIndex(level + levelDifference, LoogaGlobalPage(coarserTexel))];
        if (neighbour != 0u && LoogaPageEntryLevelDifference(neighbour) == 0)
        {
            entry = neighbour;
        }
        else
        {
            // No vector ternary: HLSL 2021 (DXC) does not allow it.
            int2 clamped = (int2)outside;
            coarserTexel += clamped * (ancestorTexel - coarserTexel);
            fraction *= 1.0 - (float2)clamped;
        }
    }

    return LoogaPagePoolComparison(
        LoogaPhysicalTexel(entry, coarserTexel),
        fraction,
        comparisonDepth + LoogaPageDepthOffset(level, levelDifference));
}

// Bilinear depth comparison at an atlas UV through the page table of a level. False when the page has no physical
// page on any level that the entry can point at.
bool LoogaTryPagedComparison(float2 atlasUv, float comparisonDepth, int level, out float attenuation)
{
    float2 texelPosition = atlasUv * _LoogaVirtualShadowAtlasSize.x - 0.5;
    int2 firstTexel = (int2)floor(texelPosition);
    int2 globalTexel = 0;
    uint entry = LoogaPageEntry(firstTexel, level, globalTexel);
    attenuation = 1.0;
    if (entry != 0u)
    {
        int levelDifference = LoogaPageEntryLevelDifference(entry);
        if (levelDifference == 0)
        {
            attenuation = LoogaPagePoolComparison(
                LoogaPhysicalTexel(entry, globalTexel),
                texelPosition - firstTexel,
                comparisonDepth);
        }
        else if (LOOGA_PAGE_CHECK_SHOWS_UNALLOCATED)
        {
            // The check: the tap's own page has no physical page.
            attenuation = 0.0;
        }
        else
        {
            attenuation = LoogaSamplePropagatedComparison(
                entry, globalTexel, texelPosition - firstTexel, comparisonDepth, level, levelDifference);
        }
    }
    return entry != 0u;
}

#if defined(_LOOGA_SHADOW_PAGES_PROPAGATED)
float LoogaSampleFallbackComparison(float2 atlasUv, float comparisonDepth, int level)
{
    return LOOGA_PAGE_CHECK_SHOWS_HOLES(level) ? 0.0 : 1.0;
}
#else
// The comparison of a tap whose page has no physical page: the next coarser level with a page. A level without a
// fallback uses the hardware comparison of the atlas (lit in a scratch frame). No page at all is lit.
float LoogaSampleFallbackComparison(float2 atlasUv, float comparisonDepth, int level)
{
    float attenuation = 1.0;
    bool done = false;
    [loop]
    for (int step = 0; step < LOOGA_PAGE_LEVEL_COUNT && !done; step++)
    {
        float4 fallback = _LoogaPageFallback[level];
        if (fallback.x <= 0.0)
        {
            if (LOOGA_PAGE_CHECK_SHOWS_HOLES(level))
                attenuation = 0.0;
            else
                attenuation = fallback.y > 0.0 ? 1.0 : LOOGA_PAGE_ATLAS_COMPARISON(float3(atlasUv, comparisonDepth));
            done = true;
        }
        else if (LOOGA_PAGE_CHECK_SHOWS_UNALLOCATED)
        {
            attenuation = 0.0;
            done = true;
        }
        else
        {
            atlasUv = LoogaNextLevelTexelPosition(atlasUv * _LoogaVirtualShadowAtlasSize.x, level) *
                _LoogaVirtualShadowAtlasSize.y;
            comparisonDepth += fallback.y;
            level++;
            done = LoogaTryPagedComparison(atlasUv, comparisonDepth, level, attenuation);
        }
    }

    return attenuation;
}
#endif

// Bilinear depth comparison at an atlas UV: one table lookup and one Gather of the pool give the atlas result. The
// second texel of a tap at a page border is in the apron of the page. A page without a physical page reads the next
// coarser level; a level without pages uses the hardware comparison of the atlas.
float LoogaSamplePagedComparison(float2 atlasUv, float comparisonDepth, int level)
{
    float attenuation;
    if (!LoogaTryPagedComparison(atlasUv, comparisonDepth, level, attenuation))
        attenuation = LoogaSampleFallbackComparison(atlasUv, comparisonDepth, level);
    return attenuation;
}
#endif

#if defined(_LOOGA_PAGE_CHECK)
// Marks of the pages that the resolve reads, at word level * 32 + table row.
StructuredBuffer<uint> _LoogaPageMarks;

// The minimum marks follow the resolve marks (LoogaShadowPageMark.compute).
#define LOOGA_PAGE_MINIMUM_MARKS_OFFSET (LOOGA_PAGE_LEVEL_COUNT * LOOGA_PAGE_LEVEL_WORDS)

bool LoogaPageCheckShadowsUnmarked()
{
    return _LoogaPageCheckMode >= 2;
}

bool LoogaIsAtlasTexelMarked(int2 atlasTexel)
{
    // Modes 0 and 5 do not check the marks.
    if (_LoogaPageCheckMode == 0 || _LoogaPageCheckMode > 3)
        return true;

    int tileResolution = (int)_LoogaVirtualShadowAtlasSize.z;
    // Levels 4 and up lie on the virtual tile grid below the atlas (2 tiles per row, LoogaTileOrigin).
    int2 tile = clamp(atlasTexel / tileResolution, 0, int2(1, (LOOGA_PAGE_LEVEL_COUNT - 1) / 2));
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
