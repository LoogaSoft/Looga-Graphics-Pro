// The layout of the virtual shadow page table and its page masks (LoogaShadowPageStatistics), and the texel rects of the
// pages to fill of a GPU-owned page table (LoogaShadowGpuPages.PageRects). This file has no other includes, so the compute
// shaders of other subsystems (instancing, terrain, virtual geometry) can use it. LoogaShadowPages.hlsl includes it.
#ifndef LOOGA_SHADOW_PAGE_RECTS_INCLUDED
#define LOOGA_SHADOW_PAGE_RECTS_INCLUDED

#define LOOGA_PAGE_TEXELS 128
#define LOOGA_PAGE_TEXEL_SHIFT 7
// The table of a level has 64 x 64 pages (toroidal), so a level has at most 8,192 x 8,192 texels.
#define LOOGA_PAGE_TABLE_SIZE 64
#define LOOGA_PAGE_TABLE_SHIFT 6
#define LOOGA_PAGE_TABLE_MASK (LOOGA_PAGE_TABLE_SIZE - 1)
// A page mask has one bit for each page: per level 64 rows of two words (columns 0 to 31, then 32 to 63).
#define LOOGA_PAGE_ROW_WORDS 2
#define LOOGA_PAGE_LEVEL_WORDS (LOOGA_PAGE_TABLE_SIZE * LOOGA_PAGE_ROW_WORDS)
// The most clipmap levels (LoogaShadowPageStatistics.LevelCount). Per-level arrays have this length; a frame uses
// _LoogaClipmapCount of them.
#define LOOGA_SHADOW_LEVEL_CAPACITY 10
// The masks of a GPU-owned page table: the pages that take dynamic casters, then (from this word) the pages to fill.
#define LOOGA_PAGE_FILL_WORD (LOOGA_SHADOW_LEVEL_CAPACITY * LOOGA_PAGE_LEVEL_WORDS)

// The first of the two mask words of a table row (a global page row).
uint LoogaPageRowWord(uint level, int globalRow)
{
    return level * LOOGA_PAGE_LEVEL_WORDS + ((uint)globalRow & LOOGA_PAGE_TABLE_MASK) * LOOGA_PAGE_ROW_WORDS;
}

// The mask word and the bit of a global page.
uint LoogaPageWord(uint level, int2 globalPage)
{
    return LoogaPageRowWord(level, globalPage.y) + (((uint)globalPage.x & LOOGA_PAGE_TABLE_MASK) >> 5);
}

uint LoogaPageBit(int2 globalPage)
{
    return 1u << ((uint)globalPage.x & 31u);
}

// The row with the bits 0 to count - 1.
uint2 LoogaPageLowBits(int count)
{
    return uint2(count >= 32 ? 0xFFFFFFFFu : (1u << (uint)max(count, 0)) - 1u,
        count >= 64 ? 0xFFFFFFFFu : (1u << (uint)max(count - 32, 0)) - 1u);
}

// Moves the bits of a row to higher columns, toroidal. shift can be negative.
uint2 LoogaRotatePageRow(uint2 row, int shift)
{
    uint bits = (uint)shift & LOOGA_PAGE_TABLE_MASK;
    row = bits >= 32u ? row.yx : row;
    bits &= 31u;
    return bits == 0u ? row : (row << bits) | (row.yx >> (32u - bits));
}

// The bits of the global columns firstColumn to firstColumn + count - 1 of a row.
uint2 LoogaPageRowMask(int firstColumn, int count)
{
    return LoogaRotatePageRow(LoogaPageLowBits(count), firstColumn);
}

// A page rect: x0 | y0 << 8 | x1 << 16 | y1 << 24 in page texels, end exclusive. 0 is an empty rect.
#define LOOGA_PAGE_WHOLE_RECT ((uint)LOOGA_PAGE_TEXELS << 16 | (uint)LOOGA_PAGE_TEXELS << 24)

// The depth bounds of the static pages (LoogaPagesBounds, LoogaShadowGpuPages.PageBounds): for each physical page the
// farthest depth from the light in tiles of 16 x 16 texels (8 x 8 tiles), then of 32, 64 and 128 texels. A caster that is
// farther from the light than the bounds of all its tiles changes no texel.
#define LOOGA_PAGE_BOUND_SHIFT 4
#define LOOGA_PAGE_BOUND_TILES 8
#define LOOGA_PAGE_BOUND_LAST_STEP 3
#define LOOGA_PAGE_BOUND_VALUES 85

// The value of a tile of a page. step: 0 (8 x 8 tiles) to 3 (one tile).
uint LoogaPageBoundIndex(uint page, uint step, uint2 tile)
{
    uint first = step == 0u ? 0u : step == 1u ? 64u : step == 2u ? 80u : 84u;
    return page * LOOGA_PAGE_BOUND_VALUES + first + tile.y * (LOOGA_PAGE_BOUND_TILES >> step) + tile.x;
}

// The table slot of a global page (the slots and PageRects of LoogaShadowGpuPages).
uint LoogaPageSlot(uint level, int2 globalPage)
{
    return (level * LOOGA_PAGE_TABLE_SIZE + ((uint)globalPage.y & LOOGA_PAGE_TABLE_MASK)) * LOOGA_PAGE_TABLE_SIZE +
        ((uint)globalPage.x & LOOGA_PAGE_TABLE_MASK);
}

// True when the page texels first to last (inclusive; they can be outside the page) touch a page rect.
bool LoogaPageRectTouches(uint rect, int2 first, int2 last)
{
    int2 rectFirst = int2(rect & 0xFFu, (rect >> 8) & 0xFFu);
    int2 rectEnd = int2((rect >> 16) & 0xFFu, rect >> 24);
    return all(last >= rectFirst) && all(first < rectEnd);
}

#endif
