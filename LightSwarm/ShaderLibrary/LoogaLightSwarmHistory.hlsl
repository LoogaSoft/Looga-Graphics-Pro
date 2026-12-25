#ifndef LOOGA_LIGHT_SWARM_HISTORY
#define LOOGA_LIGHT_SWARM_HISTORY

// Where a surface was in the last frame, and the lights that reached that part of the screen (LightSwarmHistory.cs).

#include "Packages/com.loogasoft.loogagraphicspro/LightSwarm/ShaderLibrary/LoogaLightSwarmScreen.hlsl"

// Keep in sync with LightSwarmHistory. The side of a tile of seen lights, in pixels. Unreal: VISIBLE_LIGHT_HASH_TILE_SIZE.
#define SWARM_SEEN_TILE 8u
// Unreal: r.MegaLights.Temporal.HistoryDistanceThreshold.
#define SWARM_HISTORY_DISTANCE 0.03

// 0 = no history. All other values here are then not used.
uint _SwarmHasHistory;
// 1 = the motion vectors of URP. 0 = only the camera moves, for example in the Scene view.
uint _SwarmUsesMotion;
Texture2D<float2> _SwarmMotion;
// The matrices have no jitter, as the motion vectors.
float4x4 _SwarmStillViewProjection;
float4x4 _SwarmLastViewProjection;
float4x4 _SwarmLastWorldToView;
// The view depth and the number of frames in the history. A depth of 0 = no history.
Texture2D<float2> _SwarmLastSurface;
// 128 bits for each tile. Each light that reached the tile sets two of them.
StructuredBuffer<uint4> _SwarmLastSeen;
uint2 _SwarmSeenTiles;

// The place of a surface on the screen in the last frame, in pixels.
float2 SwarmLastPlace(uint2 pixel, float3 position)
{
    float2 motion;
    if (_SwarmUsesMotion != 0u)
        motion = _SwarmMotion[pixel];
    else
        motion = ComputeNormalizedDeviceCoordinates(position, _SwarmStillViewProjection) -
            ComputeNormalizedDeviceCoordinates(position, _SwarmLastViewProjection);
    return float2(pixel) + 0.5 - motion * float2(_SwarmScreenSize);
}

bool SwarmIsOnScreen(float2 place)
{
    return all(place >= 0.0) && all(place < float2(_SwarmScreenSize));
}

// The view depth in the last frame, for a surface that did not move.
float SwarmLastDepth(float3 position)
{
    return -mul(_SwarmLastWorldToView, float4(position, 1.0)).z;
}

// The largest depth difference of the same surface. A surface that the camera sees from the side gets more.
float SwarmDepthRange(float lastDepth, float3 position, float3 normal)
{
    const float facing = saturate(dot(normal, SafeNormalize(_SwarmCameraPosition - position)));
    return abs(lastDepth) * SWARM_HISTORY_DISTANCE / lerp(0.1, 1.0, facing);
}

bool SwarmIsSeen(uint4 seen, uint id)
{
    return ((seen[id & 3u] >> ((id >> 4) & 31u)) & 1u) != 0u && ((seen[(id >> 2) & 3u] >> ((id >> 9) & 31u)) & 1u) != 0u;
}

uint4 SwarmSeenBits(uint id)
{
    const uint4 word = uint4(0u, 1u, 2u, 3u);
    return (word == (id & 3u) ? 1u << ((id >> 4) & 31u) : 0u) | (word == ((id >> 2) & 3u) ? 1u << ((id >> 9) & 31u) : 0u);
}

// The lights that reached this place in the last frame. A random step to a tile beside it hides the edges of the tiles.
uint4 SwarmSeenLights(uint2 pixel, uint2 halfPixel, float3 position, float3 normal, out bool hasPlace)
{
    hasPlace = false;
    if (_SwarmHasHistory == 0u || any(_SwarmSeenTiles == 0u))
        return 0xFFFFFFFFu;

    const float2 place = SwarmLastPlace(pixel, position);
    if (SwarmIsOnScreen(place))
    {
        const float lastDepth = SwarmLastDepth(position);
        const float depth = _SwarmLastSurface[uint2(place)].x;
        hasPlace = depth > 0.0 && abs(depth - lastDepth) < SwarmDepthRange(lastDepth, position, normal);
    }
    const float2 random = float2(SwarmNoise(halfPixel + 11u, 0.75487767), SwarmNoise(halfPixel + 23u, 0.56984029));
    const float2 beside = clamp(place + (random - 0.5) * float(SWARM_SEEN_TILE), 0.0, float2(_SwarmScreenSize) - 1.0);
    const uint2 tile = min(uint2(beside) / SWARM_SEEN_TILE, _SwarmSeenTiles - 1u);
    return _SwarmLastSeen[tile.y * _SwarmSeenTiles.x + tile.x];
}

#endif
