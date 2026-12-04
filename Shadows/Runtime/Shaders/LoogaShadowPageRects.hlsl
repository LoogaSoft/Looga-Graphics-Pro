// The texel rects of the pages to fill of a GPU-owned page table (LoogaShadowGpuPages.PageRects). This file has no other
// includes, so the compute shaders of other subsystems (virtual geometry) can use it. LoogaShadowPages.hlsl includes it.
#ifndef LOOGA_SHADOW_PAGE_RECTS_INCLUDED
#define LOOGA_SHADOW_PAGE_RECTS_INCLUDED

#ifndef LOOGA_PAGE_TEXELS
#define LOOGA_PAGE_TEXELS 128
#define LOOGA_PAGE_TEXEL_SHIFT 7
#define LOOGA_PAGE_TABLE_SIZE 32
#endif

// A page rect: x0 | y0 << 8 | x1 << 16 | y1 << 24 in page texels, end exclusive. 0 is an empty rect.
#define LOOGA_PAGE_WHOLE_RECT ((uint)LOOGA_PAGE_TEXELS << 16 | (uint)LOOGA_PAGE_TEXELS << 24)

// The table slot of a global page (the slots and PageRects of LoogaShadowGpuPages).
uint LoogaPageSlot(uint level, int2 globalPage)
{
    uint mask = LOOGA_PAGE_TABLE_SIZE - 1;
    return (level * LOOGA_PAGE_TABLE_SIZE + ((uint)globalPage.y & mask)) * LOOGA_PAGE_TABLE_SIZE + ((uint)globalPage.x & mask);
}

// True when the page texels first to last (inclusive; they can be outside the page) touch a page rect.
bool LoogaPageRectTouches(uint rect, int2 first, int2 last)
{
    int2 rectFirst = int2(rect & 0xFFu, (rect >> 8) & 0xFFu);
    int2 rectEnd = int2((rect >> 16) & 0xFFu, rect >> 24);
    return all(last >= rectFirst) && all(first < rectEnd);
}

#endif
