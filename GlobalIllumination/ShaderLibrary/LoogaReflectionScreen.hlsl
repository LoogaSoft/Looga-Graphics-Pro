#ifndef LOOGA_REFLECTION_SCREEN
#define LOOGA_REFLECTION_SCREEN

// What the steps of the reflections of solid surfaces share (GiReflectionPass.cs). The steps follow the Lumen reflections of
// Unreal Engine 5.8.

#include "Packages/com.loogasoft.loogagraphicspro/LightSwarm/ShaderLibrary/LoogaLightSwarmHistory.hlsl"
#include "Packages/com.unity.render-pipelines.core/ShaderLibrary/Color.hlsl"
#include "Packages/com.loogasoft.loogagraphicspro/GlobalIllumination/ShaderLibrary/LoogaGiLeaf.hlsl"

// The side of a tile in pixels.
#define REFLECTION_TILE 8u
// The groups run in rows of this many tiles. Direct3D allows 65,535 groups on one axis, and a 4K picture has 129,600 tiles.
// Keep in sync with GiReflectionPass.
#define REFLECTION_ROW 256u
// Below this roughness, a pixel has one mirror ray (Unreal: 0.001 on the squared scale of its material).
#define REFLECTION_MIRROR 0.01
// The smooth steps start above this roughness. Unreal: 0.05.
#define REFLECTION_SMOOTH 0.05
// The smoothing works on a compressed light, so that one bright ray does not become a bright spot.
// Unreal: r.Lumen.Reflections.Denoiser.TonemapRange.
#define REFLECTION_RANGE 10.0

Texture2D<float4> _ReflectionGBuffer0;
Texture2D<float4> _ReflectionGBuffer1;
// x: the roughness limit, y: the limit of thin leaves, z: 1 / the length of the fade below the limit.
float4 _ReflectionRoughness;
// x, y: the distance from the camera where the reflections fade out, in meters.
float4 _ReflectionFade;
// The pixels of one ray on each axis: 1 or 2.
uint _ReflectionScale;
// x of element 0: the exposure of the last picture.
StructuredBuffer<float4> _ReflectionExposure;
// Tiles with reflections, 16 bits for each axis. The rest of the last row has tiles outside of the screen.
StructuredBuffer<uint> _ReflectionTiles;
// 1 for each tile with reflections. The other textures have old values in the tiles with 0.
Texture2D<float> _ReflectionTileMap;
Texture2D<float> _ReflectionLastTileMap;

float ReflectionRoughness(uint2 pixel)
{
    return 1.0 - _SwarmGBuffer2[pixel].a;
}

// How much of the reflection the rays give, 0 to 1. The rest is the sky reflection of the lighting pass.
float ReflectionShare(uint2 pixel, float depth)
{
    // Most pixels are too rough, and stop here after one read.
    const float roughness = ReflectionRoughness(pixel);
    if (roughness >= max(_ReflectionRoughness.x, _ReflectionRoughness.y) || !SwarmHasSurface(depth)) return 0.0;

    const float materialFlags = _ReflectionGBuffer0[pixel].a;
    const uint flags = uint(materialFlags * 255.0 + 0.5);
    // Keep in sync with LOOGA_MATERIAL_FLAG_MARKER (128) and LOOGA_MATERIAL_FLAG_ENVIRONMENT_REFLECTIONS_OFF (16).
    if ((flags & 144u) != 128u) return 0.0;

    const bool leaf = GiPackLeafMark(materialFlags, _ReflectionGBuffer1[pixel].g) > 0.0;
    const float limit = leaf ? _ReflectionRoughness.y : _ReflectionRoughness.x;
    const float share = saturate((limit - roughness) * _ReflectionRoughness.z);
    if (share <= 0.0) return 0.0;

    const float away = distance(SwarmPosition(pixel, depth), _SwarmCameraPosition);
    return share * (1.0 - smoothstep(_ReflectionFade.x, _ReflectionFade.y, away));
}

uint2 ReflectionRaySize()
{
    return (_SwarmScreenSize + _ReflectionScale - 1u) / _ReflectionScale;
}

// The pixel that a ray cell stands for.
uint2 ReflectionPixel(uint2 cell)
{
    return _ReflectionScale == 2u ? SwarmPixel(cell) : cell;
}

bool ReflectionIsInTile(uint2 pixel)
{
    return _ReflectionTileMap[pixel / REFLECTION_TILE] > 0.0;
}

uint2 ReflectionTile(uint2 group)
{
    const uint tile = _ReflectionTiles[group.y * REFLECTION_ROW + group.x];
    return uint2(tile & 0xFFFFu, tile >> 16);
}

float ReflectionExposure()
{
    return max(_ReflectionExposure[0].x, 1e-6);
}

float3 ReflectionCompress(float3 color)
{
    return color / (1.0 + Luminance(color) * ReflectionExposure() / REFLECTION_RANGE);
}

float3 ReflectionExpand(float3 color)
{
    return color / max(1.0 - Luminance(color) * ReflectionExposure() / REFLECTION_RANGE, 0.02);
}

// The GGX distribution for the squared roughness.
float ReflectionDistribution(float alpha, float NoH)
{
    const float a2 = alpha * alpha;
    const float d = (NoH * a2 - NoH) * NoH + 1.0;
    return a2 / max(PI * d * d, 1e-12);
}

// A point in a circle with a radius of 1. The points of one pixel cover the circle evenly.
float2 ReflectionDisk(uint index, float count, float2 turn)
{
    const float away = sqrt(frac((float(index) + 0.5) / count + turn.x));
    float2 direction;
    sincos((float(index) * 0.38196601 + turn.y) * TWO_PI, direction.y, direction.x);
    return direction * away;
}

#endif
