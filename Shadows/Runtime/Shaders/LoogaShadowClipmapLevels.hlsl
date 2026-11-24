// Level choice of the Looga Shadows clipmap resolve. The screen-space resolve and the virtual shadow page marking
// both include this file, so the marked pages follow the same levels and handoffs as the resolve.
#ifndef LOOGA_SHADOW_CLIPMAP_LEVELS_INCLUDED
#define LOOGA_SHADOW_CLIPMAP_LEVELS_INCLUDED

// The most clipmap levels (LoogaShadowPageStatistics.LevelCount). Per-level arrays have this length; a frame uses
// _LoogaClipmapCount of them.
#ifndef LOOGA_SHADOW_LEVEL_CAPACITY
#define LOOGA_SHADOW_LEVEL_CAPACITY 10
#endif

float4x4 _LoogaWorldToShadow[LOOGA_SHADOW_LEVEL_CAPACITY];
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

        if (LoogaContainsPosition(LoogaGetShadowCoordinate(positionWS, level), level))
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
        float edgeDistance = LoogaClipmapEdgeDistance(shadowCoord, level);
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
                edgeDistance = min(edgeDistance, 0.5 - length(localUv - 0.5));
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

float LoogaClipmapFootprintBlend(
    int level,
    float penumbraWorld)
{
    float radius = _LoogaClipmapRadii[level].x;
    // Filtering happens after the blocker radius has been denoised, so
    // this handoff is stable and shared by every filter sample.
    return smoothstep(
        0.10,
        0.20,
        penumbraWorld / max(radius, 0.00001));
}

// x: 1 when the filter starts at the kernel level (LoogaKernelLevel), 0 when it starts at the receiver's level.
// z: 1 when the filter ends after its first taps when they agree (adaptive filter).
// y: diagnostics, 1 when transparent receivers take URP's cascade instead of LoogaFindClipmap (stage C2 step 6e).
float4 _LoogaShadowLevelOptions;

// A handoff weight at or above this value gives the next level the whole filter (the handoff chain continues).
#define LOOGA_FULL_HANDOFF 0.999

// Stage C2 step 6d2 (U-C28 = B): the filter level by kernel size. This is the finest level from level up whose
// footprint blend is below LOOGA_FULL_HANDOFF. With 2,048 texel tiles, that is the finest level whose kernel radius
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
