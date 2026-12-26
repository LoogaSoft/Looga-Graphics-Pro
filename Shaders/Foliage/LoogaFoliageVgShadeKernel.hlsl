#ifndef LOOGA_FOLIAGE_VG_SHADE_KERNEL_INCLUDED
#define LOOGA_FOLIAGE_VG_SHADE_KERNEL_INCLUDED
// Compute shading of one material bin of a Looga foliage shader (VgComputeShading): one 8 x 8 group for each tile of the
// bin (LoogaVgClassify.compute), one thread for each pixel. As Unreal 5.4 shades Nanite materials in compute for each
// shading bin, the pixel runs the same material as the resolve pixel pass (LoogaFoliageVgShade). The values go to the
// shade target, and the VgShadeCopy pass of the material writes them into the G-buffer (LoogaFoliageVgShadeTarget.hlsl),
// or with direct writes into the G-buffer targets themselves.
// The copy pass tests the depth, so a pixel that a mesh hides is shaded here but not written.
// Include it after LoogaFoliageVgShade.hlsl, in a compute shader with #pragma kernel VgShadeTiles.
// Other materials use the same kernel (Looga Lit, the Looga Terrain rock face). Such a compute shader defines
// LOOGA_VG_SHADE_CHANNELS() and LOOGA_VG_SHADE(p, pixel) before it includes this file:
// - LOOGA_VG_SHADE_CHANNELS() selects the vertex channels of the material before VgLoadResolvePixel.
// - LOOGA_VG_SHADE(p, pixel) returns the G-buffer values (LoogaGBufferOutput) of a pixel that VgLoadResolvePixel loaded.
#include "LoogaFoliageVgShadeTarget.hlsl"

#ifndef LOOGA_VG_SHADE
    #define LOOGA_VG_SHADE_CHANNELS() LoogaFoliageVgSelectChannels()
    #define LOOGA_VG_SHADE(p, pixel) LoogaFoliageVgShade(p, pixel)
#endif

// xy = target size in pixels, z = tiles across, w = 1: a group takes 64 pixels of the pixel list of the bin
// (LoogaVgClassify.compute VgPixelList*), 0: a group takes one tile of the bin.
uint4 _VgShadeSize;
// The pixel count and the first pixel of each bin, and the pixels of all bins (x | y << 16).
ByteAddressBuffer _VgPixelListData;
ByteAddressBuffer _VgPixelList;
#if defined(LOOGA_VG_MANY_MATERIALS)
// The groups of the jobs of many materials (LoogaVgClassify.compute).
ByteAddressBuffer _VgGroupTable;
#endif

[numthreads(8, 8, 1)]
void VgShadeTiles(uint3 group : SV_GroupID, uint3 thread : SV_GroupThreadID)
{
    uint2 id;
#if defined(LOOGA_VG_MANY_MATERIALS)
    // _VgResolveBin is the job. All threads of the group have the same material.
    uint jobGroup = group.y * 1024u + group.x;
    if (jobGroup >= _VgGroupTable.Load((256u + _VgResolveBin) * 4u)) return;

    uint tableGroup = _VgGroupTable.Load(_VgResolveBin * 4u) + jobGroup;
    uint tableEntry = WaveReadLaneFirst(_VgGroupTable.Load((768u + tableGroup) * 4u));
    uint list = tableEntry & 255u;
    uint pixelBin = tableEntry >> 8 & 255u;
    uint entry = (tableGroup - _VgGroupTable.Load((512u + list) * 4u)) * 64u + thread.y * 8u + thread.x;
    if (entry >= _VgPixelListData.Load(list * 4u)) return;

    uint pixelWord = _VgPixelList.Load((_VgPixelListData.Load((256u + list) * 4u) + entry) * 4u);
    id = uint2(pixelWord & 0xFFFFu, pixelWord >> 16);
#else
    [branch]
    if (_VgShadeSize.w != 0u)
    {
        // 1024 groups in a row of the dispatch (VG_SHADE_GROUP_ROW). The last row can have empty groups.
        uint entry = (group.y * 1024u + group.x) * 64u + thread.y * 8u + thread.x;
        uint pixelWord = entry < _VgPixelListData.Load(_VgResolveBin * 4u) ?
            _VgPixelList.Load((_VgPixelListData.Load((256u + _VgResolveBin) * 4u) + entry) * 4u) : 0xFFFFFFFFu;
        id = uint2(pixelWord & 0xFFFFu, pixelWord >> 16);
    }
    else
    {
        // A bin that did not fit the tile list dispatches one group for each screen tile (VgClassifyPrefix).
        uint start = _VgBinData.Load((256u + _VgResolveBin) * 4u);
        uint packed = start == 0xFFFFFFFFu ? (group.x % _VgShadeSize.z) | ((group.x / _VgShadeSize.z) << 16) :
            _VgBinTiles.Load((start + group.x) * 4u);
        id = uint2(packed & 0xFFFFu, packed >> 16) * VG_TILE_SIZE + thread.xy;
    }
#endif
    if (any(id >= _VgShadeSize.xy)) return;

#if defined(LOOGA_VG_MANY_MATERIALS)
    LoogaVgSelectMaterial(tableEntry >> 16);
    #define LOOGA_VG_PIXEL_BIN pixelBin
#else
    #define LOOGA_VG_PIXEL_BIN _VgResolveBin
#endif
    float2 pixel = float2(id) + 0.5;
    LOOGA_VG_SHADE_CHANNELS();
    // A pixel of the pixel list is in this bin (VgLoadResolvePixel).
    VgResolveBinKnown = _VgShadeSize.w != 0u;
    VgResolvePixel p;
    if (!VgLoadResolvePixel(pixel, p)) return;

    LoogaVgShadeStore(id, LOOGA_VG_SHADE(p, pixel), p.depth, _VgShadeSize.xy, LOOGA_VG_PIXEL_BIN);
    LoogaVgShadeStorePose(id, p, _VgShadeSize.xy);
}

#endif
