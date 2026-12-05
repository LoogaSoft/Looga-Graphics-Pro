#ifndef LOOGA_VG_RASTER_COMMON_INCLUDED
#define LOOGA_VG_RASTER_COMMON_INCLUDED

// The fixed-point coverage rules of the virtual geometry software rasters (LoogaVgRaster.compute for the camera,
// LoogaVgShadowRaster.compute for the shadow views): vertices on the 1/256 pixel grid (8 subpixel bits), integer edge
// functions at pixel centers and the D3D top-left rule, as the hardware raster.

// The largest vertex list of a cluster (VgMeshData.MaximumClusterVertices, as Unreal Nanite). The software rasters keep
// the vertices of a cluster in group shared memory: 16 bytes for each vertex.
#define VG_CLUSTER_VERTICES 256u
// The largest software triangle in pixels on each axis. The selection caps the cluster rectangle at this size, so the
// fixed-point edge values (8 subpixel bits, relative to the triangle box) fit in 32 bits.
#define VG_SOFTWARE_MAX_PIXELS 64

// Twice the signed area of (a, b, p) on the fixed-point grid.
int EdgeFixed(int2 a, int2 b, int2 p)
{
    return (b.x - a.x) * (p.y - a.y) - (b.y - a.y) * (p.x - a.x);
}

// D3D top-left rule for an edge a -> b of a triangle whose inside has positive edge values (rows go down): a left edge
// goes up, a top edge is horizontal and goes right. A pixel center exactly on another edge is outside.
int EdgeBias(int2 a, int2 b)
{
    int2 delta = b - a;
    return delta.y < 0 || (delta.y == 0 && delta.x > 0) ? 0 : -1;
}

#endif
