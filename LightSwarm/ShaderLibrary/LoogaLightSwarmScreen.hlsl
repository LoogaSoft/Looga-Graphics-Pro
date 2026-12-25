#ifndef LOOGA_LIGHT_SWARM_SCREEN
#define LOOGA_LIGHT_SWARM_SCREEN

// The screen, the light list and the packed samples of LightSwarm (LightSwarmPass.cs). The steps follow the MegaLights of
// Unreal Engine 5.8: pick a few lights for each pixel at half resolution, trace them, shade them at full resolution.

#include "Packages/com.unity.render-pipelines.core/ShaderLibrary/Macros.hlsl"
#include "Packages/com.unity.render-pipelines.core/ShaderLibrary/Common.hlsl"
#include "Packages/com.unity.render-pipelines.core/ShaderLibrary/Packing.hlsl"

// Keep in sync with LightSwarmPass.
#define SWARM_TILE_SIZE 64u
#define SWARM_SLICES 32u
#define SWARM_MAX_SAMPLES 4u
#define SWARM_MAX_LIGHTS 4096u

// Keep in sync with LightSwarmLights.LightData.
struct SwarmLight
{
    float3 position;
    float range;
    float3 color;
    float spotScale;
    // The direction to the light source, as URP stores it.
    float3 spotDirection;
    float spotOffset;
    // The falloff mode, the start of the range fade, the exponent and the source radius (LoogaLightAttenuation.cs).
    float4 falloff;
    float4 curveA;
    float4 curveB;
    uint flags;
    // A mixed number that stays with the light while its place in the list changes.
    uint id;
    // The brightness of the light in the last frame divided by the one of now. 0 = the light is new.
    float lastPower;
    uint padding;
};

#define SWARM_LIGHT_SHADOWS 1u
// The certainty of a pixel that no light reaches, and the highest one of a pixel with light, in a texture of 8 bits.
#define SWARM_NO_LIGHT 1.0
#define SWARM_FULL_CERTAINTY (254.0 / 255.0)
// Between the two values above.
#define SWARM_NO_LIGHT_LIMIT 0.998

struct SwarmSample
{
    uint light;
    float weight;
    // The sample needs no ray.
    bool lit;
    // False: the light did not reach this part of the screen in the last frame, so it had a small chance.
    bool expected;
    // The picks of this pixel that share the ray.
    uint picks;
};

StructuredBuffer<SwarmLight> _SwarmLights;
Texture2D<float> _SwarmDepth;
// The normal and the smoothness.
Texture2D<float4> _SwarmGBuffer2;
uint _SwarmOctahedralNormals;
float4x4 _SwarmClipToWorld;
float4x4 _SwarmWorldToView;
float3 _SwarmCameraPosition;
uint2 _SwarmScreenSize;
uint _SwarmLightCount;
uint _SwarmSampleCount;
uint _SwarmFrame;

bool SwarmHasSurface(float depth)
{
    #if UNITY_REVERSED_Z
        return depth > 0.0;
    #else
        return depth < 1.0;
    #endif
}

float2 SwarmUv(int2 pixel)
{
    return (float2(pixel) + 0.5) / float2(_SwarmScreenSize);
}

float3 SwarmPosition(int2 pixel, float depth)
{
    #if !UNITY_REVERSED_Z
        depth = lerp(UNITY_NEAR_CLIP_VALUE, 1.0, depth);
    #endif
    return ComputeWorldSpacePosition(SwarmUv(pixel), depth, _SwarmClipToWorld);
}

float SwarmViewDepth(float3 position)
{
    return max(-mul(_SwarmWorldToView, float4(position, 1.0)).z, 0.0);
}

float3 SwarmNormal(uint2 pixel)
{
    const half3 packed = (half3)_SwarmGBuffer2[pixel].rgb;
    half3 normal = packed;
    if (_SwarmOctahedralNormals != 0u)
        normal = half3(UnpackNormalOctQuadEncode(Unpack888ToFloat2(packed) * 2.0 - 1.0));
    return SafeNormalize(normal);
}

uint2 SwarmHalfSize()
{
    return (_SwarmScreenSize + 1u) / 2u;
}

// The full resolution pixel that a half resolution pixel stands for. The four pixels take turns.
uint2 SwarmPixel(uint2 halfPixel)
{
    const uint turn = (_SwarmFrame + halfPixel.x + 2u * halfPixel.y) & 3u;
    const uint2 offset = uint2(turn == 1u || turn == 2u ? 1u : 0u, turn == 1u || turn == 3u ? 1u : 0u);
    return min(halfPixel * 2u + offset, _SwarmScreenSize - 1u);
}

// A value from 0 to 1 for each pixel. The values of one pixel in consecutive frames cover the range evenly.
float SwarmNoise(uint2 pixel, float step)
{
    const float still = frac(52.9829189 * frac(dot(float2(pixel) + 0.5, float2(0.06711056, 0.00583715))));
    return min(frac(still + float(_SwarmFrame & 4095u) * step), 0.99999);
}

// Prepares a color for a texture with 11, 11 and 10 bits, which cuts the last digits off. A random part of one step keeps the
// mean over the frames.
float3 SwarmDither(float3 color, float random)
{
    color = min(max(color, 0.0), 64000.0);
    return color + asfloat(asuint(color) & 0x7F800000u) * float3(1.0 / 64.0, 1.0 / 64.0, 1.0 / 32.0) * random;
}

// 12 bits for the light, 2 bits for the picks, 1 bit for an expected light, 1 bit for a sample without a ray and 16 bits for
// the weight. 0 = no sample.
uint SwarmPack(SwarmSample swarmSample)
{
    return (f32tof16(min(swarmSample.weight, 65504.0)) << 16) | (swarmSample.lit ? 0x8000u : 0u) |
        (swarmSample.expected ? 0x4000u : 0u) | (((swarmSample.picks - 1u) & 3u) << 12) | (swarmSample.light & 0xFFFu);
}

SwarmSample SwarmUnpack(uint packed)
{
    SwarmSample swarmSample;
    swarmSample.light = packed & 0xFFFu;
    swarmSample.weight = f16tof32(packed >> 16);
    swarmSample.lit = (packed & 0x8000u) != 0u;
    swarmSample.expected = (packed & 0x4000u) != 0u;
    swarmSample.picks = ((packed >> 12) & 3u) + 1u;
    return swarmSample;
}

#endif
