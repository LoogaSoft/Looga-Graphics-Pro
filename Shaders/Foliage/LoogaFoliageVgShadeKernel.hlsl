#ifndef LOOGA_FOLIAGE_VG_SHADE_KERNEL_INCLUDED
#define LOOGA_FOLIAGE_VG_SHADE_KERNEL_INCLUDED
// Compute shading of one material bin of a Looga foliage shader (VgComputeShading): one 8 x 8 group for each tile of the
// bin (LoogaVgClassify.compute), one thread for each pixel. As Unreal 5.4 shades Nanite materials in compute for each
// shading bin, the pixel runs the same material as the resolve pixel pass (LoogaFoliageVgShade). The values go to the
// shade target, and the VgShadeCopy pass of the material writes them into the G-buffer (LoogaFoliageVgShadeTarget.hlsl).
// The copy pass tests the depth, so a pixel that a mesh hides is shaded here but not written.
// Include it after LoogaFoliageVgShade.hlsl, in a compute shader with #pragma kernel VgShadeTiles.
#include "LoogaFoliageVgShadeTarget.hlsl"

// xy = target size in pixels, z = tiles across.
uint4 _VgShadeSize;

[numthreads(8, 8, 1)]
void VgShadeTiles(uint3 group : SV_GroupID, uint3 thread : SV_GroupThreadID)
{
    // A bin that did not fit the tile list dispatches one group for each screen tile (VgClassifyPrefix).
    uint start = _VgBinData.Load((256u + _VgResolveBin) * 4u);
    uint packed = start == 0xFFFFFFFFu ? (group.x % _VgShadeSize.z) | ((group.x / _VgShadeSize.z) << 16) :
        _VgBinTiles.Load((start + group.x) * 4u);
    uint2 id = uint2(packed & 0xFFFFu, packed >> 16) * VG_TILE_SIZE + thread.xy;
    if (any(id >= _VgShadeSize.xy)) return;

    float2 pixel = float2(id) + 0.5;
    VgResolvePixel p;
    if (!VgLoadResolvePixel(pixel, p)) return;

    LoogaVgShadeStore(id, LoogaFoliageVgShade(p, pixel));
}

#endif
