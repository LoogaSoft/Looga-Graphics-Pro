#ifndef LOOGA_SHADOW_DENOISE_INCLUDED
#define LOOGA_SHADOW_DENOISE_INCLUDED

// The bilateral denoise of the screen-space shadow resolve in compute (LoogaShadowDenoise.compute, LoogaShadowDenoiseWide.compute).
// One dispatch gives the result of the horizontal and the vertical pass of FragDenoise (LoogaScreenSpaceShadowResolve.shader). A
// group reads the depth, the normal and the shadow of its tile and of the tile border into groupshared memory one time. The two
// passes then read their samples from groupshared memory. The pixel passes read each depth five times in each pass.
// Only the pixels near the screen edge can differ: there the pixel passes clamp the UV of a sample, not its pixel.
// Before the include, define LOOGA_DENOISE_MAX_BORDER: the widest tile border of the kernels, two samples on each side.
// A smaller border keeps the groupshared memory small, so more groups run at the same time.

#include "Packages/com.unity.render-pipelines.universal/ShaderLibrary/Core.hlsl"
#include "Packages/com.unity.render-pipelines.core/ShaderLibrary/DynamicScalingClamping.hlsl"

// The filter file needs a penumbra texture. The denoise does not read it.
TEXTURE2D_X(_LoogaPenumbraTexture);
float4 _LoogaPenumbraTexture_TexelSize;
#define LOOGA_PENUMBRA_TEXTURE _LoogaPenumbraTexture
#define LOOGA_PENUMBRA_TEXEL_SIZE _LoogaPenumbraTexture_TexelSize
#include "Packages/com.loogasoft.loogagraphicspro/Shadows/Runtime/Shaders/LoogaScreenSpaceShadowFilter.hlsl"

// R: visibility, G: penumbra width, B: eye depth of the blocker search (0 in the filter result).
Texture2D<float4> _LoogaDenoiseSource;
RWTexture2D<float2> _LoogaDenoiseFineTarget;
RWTexture2D<float4> _LoogaDenoiseBlockerTarget;
// xy: the size of the source and the target in pixels, zw: one over the size.
float4 _LoogaDenoiseSize;

#define LOOGA_DENOISE_TILE 16
#define LOOGA_DENOISE_MAX_REGION (LOOGA_DENOISE_TILE + 2 * LOOGA_DENOISE_MAX_BORDER)
#define LOOGA_DENOISE_THREADS (LOOGA_DENOISE_TILE * LOOGA_DENOISE_TILE)

// The visibility and the penumbra width as two halves. The source and the texture between the pixel passes hold halves too.
groupshared uint gs_Shadow[LOOGA_DENOISE_MAX_REGION * LOOGA_DENOISE_MAX_REGION];
// The device depth (the position follows from it, LoogaScreenPosition) and the normal in 11, 11 and 10 bits: small values, so
// more groups run at the same time.
groupshared float gs_Depth[LOOGA_DENOISE_MAX_REGION * LOOGA_DENOISE_MAX_REGION];
groupshared uint gs_Normal[LOOGA_DENOISE_MAX_REGION * LOOGA_DENOISE_MAX_REGION];
// The horizontal results of the tile columns in all rows of the region, as halves.
groupshared uint gs_Horizontal[LOOGA_DENOISE_TILE * LOOGA_DENOISE_MAX_REGION];
groupshared uint gs_Varies;

uint LoogaPackShadow(float2 shadow)
{
    return f32tof16(shadow.x) | (f32tof16(shadow.y) << 16);
}

float2 LoogaUnpackShadow(uint packed)
{
    return float2(f16tof32(packed & 0xFFFFu), f16tof32(packed >> 16));
}

uint LoogaPackNormal(float3 normal)
{
    uint3 packed = (uint3)round(saturate(normal * 0.5 + 0.5) * float3(2047.0, 2047.0, 1023.0));
    return packed.x | (packed.y << 11) | (packed.z << 22);
}

float3 LoogaUnpackNormal(uint packed)
{
    return float3(packed & 2047u, (packed >> 11) & 2047u, packed >> 22) * float3(2.0 / 2047.0, 2.0 / 2047.0, 2.0 / 1023.0) - 1.0;
}

// One pass of FragDenoise at a pixel of the region. The five samples lie step entries apart in the region arrays.
// pixel, pixelStep: the pixel and the way to the next sample in pixels of the source. tileMean: the weights of LoogaFilterShadow results (one 4 x 4 pixel tile).
float2 LoogaDenoisePixel(LoogaScreenBasis basis, float2 sampleShadows[5], uint center, int step, int2 pixel, int2 pixelStep,
    bool tileMean)
{
    float2 centerShadow = sampleShadows[2];
    float centerDepth = gs_Depth[center];
    if (LoogaIsSky(centerDepth)) return centerShadow;

    float highestPenumbra = centerShadow.y;
    bool uniformShadow = true;
    [unroll]
    for (int tap = 0; tap < 5; tap++)
    {
        highestPenumbra = max(highestPenumbra, sampleShadows[tap].y);
        uniformShadow = uniformShadow && all(sampleShadows[tap] == centerShadow);
    }

    // Equal samples give the center again: most pixels are fully lit or far from a penumbra.
    if (uniformShadow) return centerShadow;

    // One pixel of the source at the center depth.
    float centerScale = rcp(centerDepth * basis.w.x + basis.w.y);
    float receiverFootprint = basis.footprint * centerScale;
    // A penumbra below the footprint has no denoise strength.
    if (highestPenumbra <= receiverFootprint * 1.5) return centerShadow;

    float3 centerNormal = LoogaUnpackNormal(gs_Normal[center]);
    // The distance of a sample along the normal of the center, from LoogaScreenPosition: only its scale and depth change.
    float alongCenter = dot(basis.origin + pixel.x * basis.right + pixel.y * basis.up, centerNormal);
    float alongStep = dot(pixelStep.x * basis.right + pixelStep.y * basis.up, centerNormal);
    float alongDepth = dot(basis.depthAxis, centerNormal);
    float centerHeight = (alongCenter + centerDepth * alongDepth) * centerScale;
    float stride = pixelStep.x + pixelStep.y;
    float visibility = 0.0;
    float penumbra = 0.0;
    float maximumPenumbra = centerShadow.y;
    float totalWeight = 0.0;
    [unroll]
    for (int sampleIndex = -2; sampleIndex <= 2; sampleIndex++)
    {
        uint sampleEntry = (uint)((int)center + sampleIndex * step);
        float sampleDepth = gs_Depth[sampleEntry];
        if (LoogaIsSky(sampleDepth))
            continue;

        float sampleHeight = (alongCenter + sampleIndex * alongStep + sampleDepth * alongDepth) /
            (sampleDepth * basis.w.x + basis.w.y);
        float planeDistance = abs(sampleHeight - centerHeight);
        float pixelDistance = abs((float)sampleIndex) * stride;
        float planeTolerance = max(0.002, receiverFootprint * (1.5 + pixelDistance));
        float planeWeight = 1.0 - smoothstep(planeTolerance, planeTolerance * 3.0, planeDistance);
        float normalWeight = smoothstep(0.5, 0.95, dot(centerNormal, LoogaUnpackNormal(gs_Normal[sampleEntry])));
        // The tile mean: the two outer samples have the same place in the 4 x 4 tile and take half a weight each.
        float spatialWeight = tileMean
            ? (abs(sampleIndex) == 2 ? 0.5 : 1.0)
            : exp2(-0.5 * sampleIndex * sampleIndex);
        float sampleWeight = spatialWeight * planeWeight * normalWeight;
        float2 sampleShadow = sampleShadows[sampleIndex + 2];
        maximumPenumbra = max(maximumPenumbra, sampleShadow.y);
        visibility += sampleShadow.x * sampleWeight;
        penumbra += sampleShadow.y * sampleWeight;
        totalWeight += sampleWeight;
    }

    float denoiseStrength = smoothstep(receiverFootprint * 1.5, receiverFootprint * 6.0, maximumPenumbra);
    float inverseWeight = rcp(max(totalWeight, 0.0001));
    return float2(
        lerp(centerShadow.x, visibility * inverseWeight, denoiseStrength),
        lerp(centerShadow.y, penumbra * inverseWeight, denoiseStrength));
}

// The UV of a pixel center of the source, as the full-screen blit gives it.
float2 LoogaDenoiseUv(int2 pixel)
{
    return (pixel + 0.5) * _LoogaDenoiseSize.zw;
}

// Denoises one tile: the horizontal pass, then the vertical pass. stride: the pixels between two samples, at most
// LOOGA_DENOISE_MAX_BORDER / 2. Returns false when the thread has no pixel to write.
bool LoogaDenoiseTile(uint2 group, uint thread, uint stride, bool tileMean, out uint2 pixel, out float2 shadow)
{
    uint border = 2u * stride;
    uint region = LOOGA_DENOISE_TILE + 2u * border;
    int2 size = (int2)_LoogaDenoiseSize.xy;
    int2 regionOrigin = (int2)(group * LOOGA_DENOISE_TILE) - (int)border;
    uint2 tilePixel = uint2(thread % LOOGA_DENOISE_TILE, thread / LOOGA_DENOISE_TILE);
    pixel = group * LOOGA_DENOISE_TILE + tilePixel;
    uint tileEntry = (tilePixel.y + border) * region + tilePixel.x + border;
    uint entryCount = region * region;

    if (thread == 0u)
        gs_Varies = 0u;
    uint entry;
    [loop]
    for (entry = thread; entry < entryCount; entry += LOOGA_DENOISE_THREADS)
    {
        int2 samplePixel = clamp(regionOrigin + (int2)uint2(entry % region, entry / region), 0, size - 1);
        gs_Shadow[entry] = LoogaPackShadow(_LoogaDenoiseSource.Load(int3(samplePixel, 0)).rg);
    }

    GroupMemoryBarrierWithGroupSync();

    // Each pass returns the center when all its samples are equal. In a region with one shadow value, both passes return
    // the source.
    uint firstShadow = gs_Shadow[0];
    [loop]
    for (entry = thread; entry < entryCount; entry += LOOGA_DENOISE_THREADS)
    {
        if (gs_Shadow[entry] != firstShadow)
            gs_Varies = 1u;
    }

    GroupMemoryBarrierWithGroupSync();

    shadow = LoogaUnpackShadow(gs_Shadow[tileEntry]);
    bool inside = all((int2)pixel < size);
    if (gs_Varies == 0u) return inside;

    [loop]
    for (entry = thread; entry < entryCount; entry += LOOGA_DENOISE_THREADS)
    {
        int2 samplePixel = clamp(regionOrigin + (int2)uint2(entry % region, entry / region), 0, size - 1);
        float2 uv = LoogaDenoiseUv(samplePixel);
        float deviceDepth = SampleLoogaShadowDepth(uv);
        gs_Depth[entry] = deviceDepth;
        // The compute kernels do not take the normal from the depth, so they need no position.
        gs_Normal[entry] = LoogaPackNormal(LoogaIsSky(deviceDepth) ? float3(0.0, 1.0, 0.0) : LoogaResolveSurfaceNormal(uv, 0.0));
    }

    GroupMemoryBarrierWithGroupSync();

    LoogaScreenBasis basis = LoogaGetScreenBasis(_LoogaDenoiseSize.zw);
    // The horizontal pass for the tile columns in all rows of the region.
    uint horizontalCount = LOOGA_DENOISE_TILE * region;
    [loop]
    for (entry = thread; entry < horizontalCount; entry += LOOGA_DENOISE_THREADS)
    {
        uint center = (entry / LOOGA_DENOISE_TILE) * region + entry % LOOGA_DENOISE_TILE + border;
        float2 sampleShadows[5];
        [unroll]
        for (int tap = 0; tap < 5; tap++)
            sampleShadows[tap] = LoogaUnpackShadow(gs_Shadow[(uint)((int)center + (tap - 2) * (int)stride)]);
        gs_Horizontal[entry] = LoogaPackShadow(LoogaDenoisePixel(basis, sampleShadows, center, (int)stride,
            regionOrigin + int2(entry % LOOGA_DENOISE_TILE + border, entry / LOOGA_DENOISE_TILE), int2(stride, 0), tileMean));
    }

    GroupMemoryBarrierWithGroupSync();

    // The vertical pass for the tile pixel of this thread.
    uint horizontalEntry = (tilePixel.y + border) * LOOGA_DENOISE_TILE + tilePixel.x;
    float2 verticalShadows[5];
    [unroll]
    for (int tap = 0; tap < 5; tap++)
    {
        verticalShadows[tap] = LoogaUnpackShadow(
            gs_Horizontal[(uint)((int)horizontalEntry + (tap - 2) * (int)(stride * LOOGA_DENOISE_TILE))]);
    }
    shadow = LoogaDenoisePixel(basis, verticalShadows, tileEntry, (int)(stride * region), (int2)pixel, int2(0, stride), tileMean);
    return inside;
}

#endif
