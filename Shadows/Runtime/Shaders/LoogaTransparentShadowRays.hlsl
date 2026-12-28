// Main light shadows of transparent receivers from Looga Sun Rays (LoogaSunRayTransparents.compute), for a camera without shadow
// pages. The global keyword _LOOGA_TRANSPARENT_SHADOW_RAYS turns it on.
#ifndef LOOGA_TRANSPARENT_SHADOW_RAYS_INCLUDED
#define LOOGA_TRANSPARENT_SHADOW_RAYS_INCLUDED

// The part of the sun that the nearest water surface of the pixel sees. Half of the screen size.
TEXTURE2D(_LoogaSunRaySurface);
// x: the light of a cell, y: 1 = the cell counts. The levels lie one above the other.
TEXTURE3D(_LoogaSunRayAir);
// Keep in sync with LoogaSunRayTransparents.compute and SunRayTransparents.cs.
#define LOOGA_AIR_LEVELS 3
#define LOOGA_AIR_WIDTH 64.0
#define LOOGA_AIR_HEIGHT 32.0
// The cells at the edge of a level that blend into the next one.
#define LOOGA_AIR_BLEND 4.0
// xyz: the lowest corner, w: the size of a cell.
float4 _LoogaSunRayAirLevels[LOOGA_AIR_LEVELS];

float2 LoogaSampleSunRayAir(float3 cell, int level)
{
    float3 size = float3(LOOGA_AIR_WIDTH, LOOGA_AIR_HEIGHT, LOOGA_AIR_WIDTH);
    cell = clamp(cell, 0.5, size - 0.5);
    cell.y += level * LOOGA_AIR_HEIGHT;
    return SAMPLE_TEXTURE3D_LOD(_LoogaSunRayAir, sampler_LinearClamp, cell / (size * float3(1.0, LOOGA_AIR_LEVELS, 1.0)), 0).xy;
}

half LoogaApplySunRayFade(half shadow, float3 positionWS)
{
    shadow = lerp(half(1.0), shadow, half(GetMainLightShadowParams().x));
    return lerp(shadow, half(1.0), half(GetMainLightShadowFade(positionWS)));
}

// The shadow at a place in the air.
half LoogaSunRayAirShadow(float3 positionWS)
{
    float2 light = 0.0;
    float rest = 1.0;
    [unroll]
    for (int level = 0; level < LOOGA_AIR_LEVELS; level++)
    {
        float3 cell = (positionWS - _LoogaSunRayAirLevels[level].xyz) / _LoogaSunRayAirLevels[level].w;
        float3 toEdge = min(cell, float3(LOOGA_AIR_WIDTH, LOOGA_AIR_HEIGHT, LOOGA_AIR_WIDTH) - cell);
        float weight = rest * saturate(min(toEdge.x, min(toEdge.y, toEdge.z)) / LOOGA_AIR_BLEND);
        [branch]
        if (weight > 0.0) light += LoogaSampleSunRayAir(cell, level) * weight;
        rest -= weight;
    }
    // Beyond the last level all is in the sun. Between cells that do not count, all is dark.
    light += rest;
    return LoogaApplySunRayFade(half(light.x / max(light.y, 0.001)), positionWS);
}

// The shadow of a water surface at its place on the screen.
half LoogaSunRaySurfaceShadow(float3 positionWS, float2 screenUV)
{
    return LoogaApplySunRayFade(half(SAMPLE_TEXTURE2D_LOD(_LoogaSunRaySurface, sampler_LinearClamp, screenUV, 0).x), positionWS);
}

#endif
