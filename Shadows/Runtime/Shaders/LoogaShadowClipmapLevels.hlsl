// Level choice of the Looga Shadows clipmap resolve. The screen-space resolve and the virtual shadow page marking
// both include this file, so the marked pages follow the same levels and handoffs as the resolve.
#ifndef LOOGA_SHADOW_CLIPMAP_LEVELS_INCLUDED
#define LOOGA_SHADOW_CLIPMAP_LEVELS_INCLUDED

// The level capacity.
#include "Packages/com.loogasoft.loogagraphicspro/Shadows/Runtime/Shaders/LoogaShadowPageRects.hlsl"

float4x4 _LoogaWorldToShadow[LOOGA_SHADOW_LEVEL_CAPACITY];
// x: the radius, y: the texel size, z: one over the texel size, w: the reach (LoogaReachEdgeDistance).
float4 _LoogaClipmapRadii[LOOGA_SHADOW_LEVEL_CAPACITY];
float4 _LoogaVirtualShadowAtlasSize;
float4 _LoogaSoftShadowData;
int _LoogaClipmapCount;

// Local tile units of the circular handoff from the finest level. The tile half-width is 0.5.
#define LOOGA_FINEST_LEVEL_BLEND 0.4

float2 LoogaTileOrigin(int level)
{
    return float2(level & 1, level >> 1) * 0.5;
}

float2 LoogaAtlasToLocalUv(float2 atlasUv, int level)
{
    return (atlasUv - LoogaTileOrigin(level)) * 2.0;
}

float2 LoogaLocalToAtlasUv(float2 localUv, int level)
{
    return LoogaTileOrigin(level) + localUv * 0.5;
}

// Distance from the nearest tile border in local [0, 1] tile units.
float LoogaClipmapEdgeDistance(float4 shadowCoord, int level)
{
    float2 localUv = LoogaAtlasToLocalUv(shadowCoord.xy, level);
    return min(
        min(localUv.x, localUv.y),
        min(1.0 - localUv.x, 1.0 - localUv.y));
}

// The same from the border of the reach: the part of the window in which the level serves receivers (LoogaShadowReach.cs). The
// border of a reach of 1 is the tile border. The last level has a reach of 1. Samples can go past the reach, up to the tile border.
float LoogaReachEdgeDistance(float4 shadowCoord, int level)
{
    return 0.5 - (0.5 - LoogaClipmapEdgeDistance(shadowCoord, level)) / _LoogaClipmapRadii[level].w;
}

float4 LoogaGetShadowCoordinate(float3 positionWS, int level)
{
    return mul(_LoogaWorldToShadow[level], float4(positionWS, 1.0));
}

bool LoogaContainsPosition(float4 shadowCoord, int level)
{
    float2 localUv = LoogaAtlasToLocalUv(shadowCoord.xy, level);
    float guard = _LoogaVirtualShadowAtlasSize.w * 1.5;
    return all(localUv >= guard) &&
        all(localUv <= 1.0 - guard) &&
        shadowCoord.z > 0.0 && shadowCoord.z < 1.0;
}

int LoogaFindClipmap(float3 positionWS)
{
    int found = -1;
    // A loop, not unrolled: the level capacity would copy the test into every caller that many times.
    [loop]
    for (int level = 0; level < LOOGA_SHADOW_LEVEL_CAPACITY; level++)
    {
        if (level >= _LoogaClipmapCount)
            break;

        float4 shadowCoord = LoogaGetShadowCoordinate(positionWS, level);
        if (LoogaContainsPosition(shadowCoord, level) &&
            LoogaReachEdgeDistance(shadowCoord, level) >= _LoogaVirtualShadowAtlasSize.w * 1.5)
        {
            found = level;
            break;
        }
    }

    return found;
}

float LoogaClipmapEdgeBlend(
    float4 shadowCoord,
    int level,
    float kernelWorld)
{
    float edgeBlend = 0.0;
    if (level + 1 < _LoogaClipmapCount)
    {
        float edgeDistance = LoogaReachEdgeDistance(shadowCoord, level);
        float radius = _LoogaClipmapRadii[level].x;
        // The blocker pass must use a position-only handoff (kernelWorld = 0).
        // Feeding its estimated penumbra back into level selection makes the
        // estimate and transition weight depend on one another, which
        // produces a camera-relative outline after denoising. Its search
        // shrinks at the border instead. The filter pass passes its
        // denoised penumbra so the PCSS kernel leaves before the border.
        float kernelMargin =
            kernelWorld / max(radius * 2.0, 0.00001);
        kernelMargin += _LoogaVirtualShadowAtlasSize.w * 1.5;
        edgeBlend = 1.0;
        if (kernelMargin < 0.5)
        {
            float blendWidth = max(_LoogaSoftShadowData.w, 0.0001);
            if (level == 0)
            {
                // Only the finest level resolves sub-texel casters such as grass, so its detail cannot
                // continue in the next level. Hand it off across a wide circle: the detail then fades
                // out with distance instead of ending along the square border.
                float2 localUv = LoogaAtlasToLocalUv(shadowCoord.xy, level);
                edgeDistance = min(edgeDistance, 0.5 - length(localUv - 0.5) / _LoogaClipmapRadii[level].w);
                blendWidth = max(blendWidth, LOOGA_FINEST_LEVEL_BLEND);
            }
            edgeBlend = 1.0 - smoothstep(
                kernelMargin,
                min(kernelMargin + blendWidth, 0.5),
                edgeDistance);
        }
    }
    return edgeBlend;
}

// x: 1 when the filter starts at the kernel level (LoogaKernelLevel), 0 when it starts at the receiver's level.
// z: 1 when the filter ends after its first taps when they agree (adaptive filter).
// y: diagnostics, 1 when transparent receivers take URP's cascade instead of LoogaFindClipmap (stage C2 step 6e).
// w: the part of a level's radius that limits its kernels (LoogaKernelRadius).
float4 _LoogaShadowLevelOptions;

// The radius that limits the kernels of a level. A kernel must not get too wide in texels: its samples then lie far apart
// in the page pool, and each receiver needs many pages. A doubling level uses the radius of 1,024 texels at any level
// resolution, so a level with more texels has the same kernels as a level with 2,048 texels of the same size.
float LoogaKernelRadius(int level)
{
    return _LoogaClipmapRadii[level].x * _LoogaShadowLevelOptions.w;
}

// The radius that limits the filter of a level (LoogaClipmapFootprintBlend: the filter leaves the level between 0.1 and 0.2 of
// it). With more than 2,048 texels for each level, the limit is a quarter: at most 51 texels. The filter has few taps, so a
// wider penumbra does not show the finer texels, and each receiver would need the pages around it up to the limit.
// LoogaShadowPageMarking.FilterRadiusScale has the same limit.
float LoogaFilterRadius(int level)
{
    return LoogaKernelRadius(level) * (_LoogaShadowLevelOptions.w < 1.0 ? 0.25 : 1.0);
}

// The level of the blocker search for a receiver on a level. The search looks far around the receiver with few samples, so it
// needs no fine texels: it takes the level that the receiver has with 2,048 texels for each level (one level coarser for
// 4,096 texels, two for 8,192), fewer with a shorter reach. The receiver's own level then needs only the pages of the filter.
int LoogaSearchLevel(int level)
{
    float coarser = -log2(_LoogaShadowLevelOptions.w) + log2(_LoogaClipmapRadii[level].w);
    return min(level + (int)round(max(coarser, 0.0)), _LoogaClipmapCount - 1);
}

float LoogaClipmapFootprintBlend(
    int level,
    float penumbraWorld)
{
    float radius = LoogaFilterRadius(level);
    // Filtering happens after the blocker radius has been denoised, so
    // this handoff is stable and shared by every filter sample.
    return smoothstep(
        0.10,
        0.20,
        penumbraWorld / max(radius, 0.00001));
}

// A handoff weight at or above this value gives the next level the whole filter (the handoff chain continues).
#define LOOGA_FULL_HANDOFF 0.999

// Stage C2 step 6d2 (U-C28 = B): the filter level by kernel size. This is the finest level from level up whose
// footprint blend is below LOOGA_FULL_HANDOFF. For doubling levels, that is the finest level whose kernel radius
// is below about 203 texels (the blend starts at 102 texels). The handoff chain gives the skipped levels a weight
// of at most 0.001, so the filter does not sample them.
int LoogaKernelLevel(int level, float penumbraWorld)
{
    if (_LoogaShadowLevelOptions.x > 0.5)
    {
        [loop]
        for (int step = 0; step < LOOGA_SHADOW_LEVEL_CAPACITY; step++)
        {
            if (level + 1 >= _LoogaClipmapCount ||
                LoogaClipmapFootprintBlend(level, penumbraWorld) < LOOGA_FULL_HANDOFF)
                break;

            level++;
        }
    }

    return level;
}

#endif
