// Level choice of the Looga Shadows clipmap resolve. The screen-space resolve and the virtual shadow page marking
// both include this file, so the marked pages follow the same levels and handoffs as the resolve.
#ifndef LOOGA_SHADOW_CLIPMAP_LEVELS_INCLUDED
#define LOOGA_SHADOW_CLIPMAP_LEVELS_INCLUDED

float4x4 _LoogaWorldToShadow[4];
float4 _LoogaClipmapRadii[4];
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
    [unroll]
    for (int level = 0; level < 4; level++)
    {
        if (level >= _LoogaClipmapCount)
            break;

        if (LoogaContainsPosition(LoogaGetShadowCoordinate(positionWS, level), level))
            return level;
    }

    return -1;
}

float LoogaClipmapEdgeBlend(
    float4 shadowCoord,
    int level,
    float kernelWorld)
{
    if (level + 1 >= _LoogaClipmapCount)
        return 0.0;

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
    if (kernelMargin >= 0.5)
        return 1.0;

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
    float edgeBlend = 1.0 - smoothstep(
        kernelMargin,
        min(kernelMargin + blendWidth, 0.5),
        edgeDistance);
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

#endif
