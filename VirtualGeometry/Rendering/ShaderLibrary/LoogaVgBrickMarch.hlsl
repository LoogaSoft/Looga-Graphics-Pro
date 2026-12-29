#ifndef LOOGA_VG_BRICK_MARCH_INCLUDED
#define LOOGA_VG_BRICK_MARCH_INCLUDED

// Looga virtual geometry: the ray march through one voxel brick (VgIsBrick), shared by the camera brick raster
// (LoogaVgRaster.compute VgRasterBricks) and the brick shadow casters (LoogaVgShadowBricks.hlsl). Include
// LoogaVgData.hlsl first.
//
// The march runs through one brick of a voxel cluster (VgLoadBrick). The ray is in grid units of the brick (one unit =
// one voxel, origin at voxel (0, 0, 0) of the brick). It enters the bounds of the occupied voxels of the 4^3 grid, then
// a DDA visits at most VG_BRICK_MAX_STEPS voxels and stops in the first occupied voxel. As Unreal Nanite (UE 5.8
// NaniteRasterizer.usf ProcessBrickPixel, a fixed-function voxel bin for every material), each occupied voxel is solid:
// the material does not cut voxels, also not the alpha of a masked material. A solid canopy occludes what is behind it.

// The most voxels on a ray through the 4^3 grid (3 x 4).
#define VG_BRICK_MAX_STEPS 12u

// The way of a ray through the bounds of the occupied voxels of a brick (VgEnterBrick).
struct VgBrickSpan
{
    float3 lowVoxel;
    float3 highVoxel;
    float3 inverse;
    float enter;
    float leave;
};

// The part of the ray P(t) = start + t * direction (grid units of the brick, t >= 0) in the bounds of the occupied voxels
// (VgMaskBounds, as the brick bounds of Unreal Nanite). False when the ray passes them. No voxel is nearer than enter.
bool VgEnterBounds(float3 lowVoxel, float3 highVoxel, float3 start, float3 direction, out VgBrickSpan span)
{
    float3 inverse = 1.0 / (abs(direction) > 1e-12 ? direction : (direction >= 0.0 ? 1e-12 : -1e-12));
    float3 a = (lowVoxel - start) * inverse;
    float3 b = (highVoxel - start) * inverse;
    float enter = max(max(max(min(a.x, b.x), min(a.y, b.y)), min(a.z, b.z)), 0.0);
    float leave = min(min(max(a.x, b.x), max(a.y, b.y)), max(a.z, b.z));
    span.lowVoxel = lowVoxel;
    span.highVoxel = highVoxel;
    span.inverse = inverse;
    span.enter = enter;
    span.leave = leave;
    return leave > enter;
}

// VgEnterBounds for a brick.
bool VgEnterBrick(VgBrick brick, float3 start, float3 direction, out VgBrickSpan span)
{
    float3 lowVoxel;
    float3 highVoxel;
    VgMaskBounds(brick.mask, lowVoxel, highVoxel);
    return VgEnterBounds(lowVoxel, highVoxel, start, direction, span);
}

// Marches the ray through the span of VgEnterBrick. True when it stops in an occupied voxel: hitT is the ray entry into
// that voxel, hitVoxel its voxel index in the brick.
bool VgMarchSpan(VgBrick brick, float3 start, float3 direction, VgBrickSpan span, out float hitT, out uint hitVoxel)
{
    hitT = 0.0;
    hitVoxel = 0u;
    float3 lowVoxel = span.lowVoxel;
    float3 highVoxel = span.highVoxel;
    float3 inverse = span.inverse;
    float enter = span.enter;
    float leave = span.leave;
    // DDA from the entry voxel.
    float3 entryPoint = start + direction * enter;
    int3 voxel = clamp((int3)floor(entryPoint), (int3)lowVoxel, (int3)highVoxel - 1);
    int3 stepVoxel = int3(direction.x >= 0.0 ? 1 : -1, direction.y >= 0.0 ? 1 : -1, direction.z >= 0.0 ? 1 : -1);
    float3 nextBoundary = (float3)voxel + (float3)max(stepVoxel, 0);
    float3 tMax = (nextBoundary - start) * inverse;
    float3 tDelta = abs(inverse);
    float t = enter;
    [loop]
    for (uint stepIndex = 0u; stepIndex < VG_BRICK_MAX_STEPS; stepIndex++)
    {
        if (any(voxel < 0) || any(voxel >= (int)VG_BRICK_SIZE) || t >= leave) break;

        uint voxelIndex = VgVoxelIndex((uint3)voxel);
        if (VgMaskOccupied(brick.mask, voxelIndex))
        {
            hitT = t;
            hitVoxel = voxelIndex;
            return true;
        }
        // Step to the next voxel on the axis of the nearest boundary.
        t = min(min(tMax.x, tMax.y), min(tMax.z, leave));
        if (tMax.x <= tMax.y && tMax.x <= tMax.z)
        {
            voxel.x += stepVoxel.x;
            tMax.x += tDelta.x;
        }
        else if (tMax.y <= tMax.z)
        {
            voxel.y += stepVoxel.y;
            tMax.y += tDelta.y;
        }
        else
        {
            voxel.z += stepVoxel.z;
            tMax.z += tDelta.z;
        }
    }
    return false;
}

// Marches the ray P(t) = start + t * direction (grid units of the brick, t >= 0) through a brick (VgEnterBrick, VgMarchSpan).
bool VgMarchBrick(VgBrick brick, float3 start, float3 direction, out float hitT, out uint hitVoxel)
{
    hitT = 0.0;
    hitVoxel = 0u;
    VgBrickSpan span;
    if (!VgEnterBrick(brick, start, direction, span)) return false;

    return VgMarchSpan(brick, start, direction, span, hitT, hitVoxel);
}

#endif
