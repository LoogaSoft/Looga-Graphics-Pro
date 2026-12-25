#ifndef LOOGA_FOLIAGE_VG_SHADE_TARGET_INCLUDED
#define LOOGA_FOLIAGE_VG_SHADE_TARGET_INCLUDED
// The shade target of the virtual geometry compute shading (VgComputeShading): the compute kernel
// (LoogaFoliageVgShadeKernel.hlsl) writes the G-buffer values of each pixel, and the copy pass
// (LoogaFoliageVgShadeCopyPass.hlsl) writes them into the G-buffer. A compute shader cannot write the URP G-buffer
// targets (they have no random write access). The packing keeps the values of the G-buffer formats:
// - GBuffer0 (albedo, material flags; sRGB 8 bits): rgb sRGB-encoded 8 bits, a 8 bits.
// - GBuffer1 (specular, occlusion; 8 bits): 8 bits.
// - GBuffer2 (normal, smoothness): signed 8 bits, or unsigned 8 bits with _GBUFFER_NORMALS_OCT.
// - GBuffer3 (lighting, HDR): four halves.
// Include it after the URP Core.hlsl and LoogaLightingHelpers.hlsl.

#if defined(SHADER_STAGE_COMPUTE)
RWTexture2D<uint4> _VgShadeTarget;
RWTexture2D<uint> _VgShadeTargetLighting;
#else
Texture2D<uint4> _VgShadeTarget;
Texture2D<uint> _VgShadeTargetLighting;
#endif

uint LoogaVgShadePackUnorm(float4 value)
{
    uint4 bytes = (uint4)round(saturate(value) * 255.0);
    return bytes.x | (bytes.y << 8) | (bytes.z << 16) | (bytes.w << 24);
}

float4 LoogaVgShadeUnpackUnorm(uint packed)
{
    return float4(packed & 255u, (packed >> 8) & 255u, (packed >> 16) & 255u, packed >> 24) / 255.0;
}

uint LoogaVgShadePackSnorm(float4 value)
{
    uint4 bytes = (uint4)(int4)round(clamp(value, -1.0, 1.0) * 127.0) & 255u;
    return bytes.x | (bytes.y << 8) | (bytes.z << 16) | (bytes.w << 24);
}

float4 LoogaVgShadeUnpackSnorm(uint packed)
{
    // Sign extension of each byte.
    int4 bytes = asint(uint4(packed << 24, packed << 16, packed << 8, packed)) >> 24;
    return max(float4(bytes) / 127.0, -1.0);
}

uint LoogaVgShadePackNormal(float4 value)
{
#if defined(_GBUFFER_NORMALS_OCT)
    return LoogaVgShadePackUnorm(value);
#else
    return LoogaVgShadePackSnorm(value);
#endif
}

float4 LoogaVgShadeUnpackNormal(uint packed)
{
#if defined(_GBUFFER_NORMALS_OCT)
    return LoogaVgShadeUnpackUnorm(packed);
#else
    return LoogaVgShadeUnpackSnorm(packed);
#endif
}

// The G-buffer values of a pixel as the two words of the shade target: packed (GBuffer0, 1, 2, GBuffer3 rg) and
// lighting (GBuffer3 ba).
void LoogaVgShadePack(LoogaGBufferOutput output, out uint4 packed, out uint lighting)
{
    float4 albedo = float4(LinearToSRGB(saturate((float3)output.GBuffer0.rgb)), output.GBuffer0.a);
    uint4 halves = f32tof16((float4)output.GBuffer3);
    packed = uint4(LoogaVgShadePackUnorm(albedo), LoogaVgShadePackUnorm(output.GBuffer1),
        LoogaVgShadePackNormal(output.GBuffer2), halves.x | (halves.y << 16));
    lighting = halves.z | (halves.w << 16);
}

LoogaGBufferOutput LoogaVgShadeUnpack(uint4 packed, uint lighting)
{
    float4 albedo = LoogaVgShadeUnpackUnorm(packed.x);
    LoogaGBufferOutput output = (LoogaGBufferOutput)0;
    output.GBuffer0 = half4(SRGBToLinear(albedo.rgb), albedo.a);
    output.GBuffer1 = (half4)LoogaVgShadeUnpackUnorm(packed.y);
    output.GBuffer2 = (half4)LoogaVgShadeUnpackNormal(packed.z);
    output.GBuffer3 = (half4)f16tof32(uint4(packed.w & 0xFFFFu, packed.w >> 16, lighting & 0xFFFFu, lighting >> 16));
    return output;
}

#if defined(SHADER_STAGE_COMPUTE)
// The store needs the virtual geometry resolve (LoogaVgResolve.hlsl): the pack test shader has none.
#if defined(LOOGA_VG_RESOLVE_INCLUDED)
// Direct writes (VgCameraRenderer.DirectGBufferWrites, _VgShadeDirect = 1): the kernel writes the G-buffer targets
// themselves, as Unreal's compute materials, and no copy pass runs. VgCameraRenderer gives the targets random write
// access. GBuffer0 is an sRGB texture: its random write view stores the values as they are, so the kernel writes the sRGB
// encoding (as LoogaVgShadePack). A pixel writes only where the scene depth is its own visibility depth: a mesh of the
// G-buffer pass in front of it keeps its values (the copy pass tested ZTest Equal). The deferred stencil bits of the copy
// pass are not written: only the URP deferred lights read them, and the Looga lighting pass, which direct writes need,
// lights every pixel.
uint _VgShadeDirect;
RWTexture2D<float4> _VgGBuffer0;
RWTexture2D<float4> _VgGBuffer1;
RWTexture2D<float4> _VgGBuffer2;
RWTexture2D<float4> _VgGBuffer3;
Texture2D<float> _VgSceneDepth;
// The pixels that take the values of a neighbor (LoogaVgClassify.compute VgShareShading). _VgShadeShared = 0: none.
Texture2D<uint> _VgShadeBins;
uint _VgShadeShared;

// True when the G-buffer pass left the visibility depth at the pixel (no mesh in front).
bool LoogaVgShadeDepthMatches(uint2 pixel, float depth)
{
    return asuint(_VgSceneDepth.Load(int3(pixel, 0))) == asuint(depth);
}

void LoogaVgShadeWriteDirect(uint2 pixel, LoogaGBufferOutput output)
{
    _VgGBuffer0[pixel] = float4(LinearToSRGB(saturate((float3)output.GBuffer0.rgb)), output.GBuffer0.a);
    _VgGBuffer1[pixel] = (float4)output.GBuffer1;
    _VgGBuffer2[pixel] = (float4)output.GBuffer2;
    _VgGBuffer3[pixel] = (float4)output.GBuffer3;
}

// Stores the values of a shaded pixel. depth: its visibility depth. size: the target size. bin: its material bin.
void LoogaVgShadeStore(uint2 pixel, LoogaGBufferOutput output, float depth, uint2 size, uint bin)
{
    [branch]
    if (_VgShadeDirect == 0u)
    {
        uint4 packed;
        uint lighting;
        LoogaVgShadePack(output, packed, lighting);
        _VgShadeTarget[pixel] = packed;
        _VgShadeTargetLighting[pixel] = lighting;
        return;
    }

    if (LoogaVgShadeDepthMatches(pixel, depth)) LoogaVgShadeWriteDirect(pixel, output);
    [branch]
    if (_VgShadeShared == 0u) return;

    // The pixels of the 2 x 2 block that take the values of this pixel (LoogaVgClassify.compute VgShareShading, bits 12 to 15).
    uint takers = (_VgShadeBins.Load(int3(pixel, 0)) >> 12) & 15u;
    uint2 block = pixel & ~1u;
    [loop]
    while (takers != 0u)
    {
        uint corner = firstbitlow(takers);
        takers &= takers - 1u;
        uint2 neighbor = block + uint2(corner & 1u, corner >> 1);
        if (any(neighbor >= size)) continue;

        if (LoogaVgShadeDepthMatches(neighbor, asfloat(VgLoadVisibility(neighbor).y)))
        {
            LoogaVgShadeWriteDirect(neighbor, output);
        }
    }
}

// The way from the pixel to its place in the shadow pose, for the shadow lookup (LoogaShadowReceiverOffsets).
// _VgShadowPoseStore = 0: none (a placeholder is bound).
#include "Packages/com.loogasoft.loogagraphicspro/VirtualGeometry/Rendering/ShaderLibrary/LoogaVgShadowPose.hlsl"
#include "Packages/com.loogasoft.loogagraphicspro/Shadows/Runtime/Shaders/LoogaShadowReceiverOffset.hlsl"
RWTexture2D<uint> _VgShadowPoseOffsets;
uint _VgShadowPoseStore;

// After LoogaVgShadeStore, for the same pixels. The target is clear before the first bin.
void LoogaVgShadeStorePose(uint2 pixel, VgResolvePixel p, uint2 size)
{
    if (_VgShadowPoseStore == 0u || _VgShadeDirect == 0u) return;

    uint packed = LoogaPackReceiverOffset(VgShadowPoseOffset(p));
    [branch]
    if (packed != 0u)
    {
        if (LoogaVgShadeDepthMatches(pixel, p.depth)) _VgShadowPoseOffsets[pixel] = packed;
        uint takers = _VgShadeShared != 0u ? (_VgShadeBins.Load(int3(pixel, 0)) >> 12) & 15u : 0u;
        uint2 block = pixel & ~1u;
        [loop]
        while (takers != 0u)
        {
            uint corner = firstbitlow(takers);
            takers &= takers - 1u;
            uint2 neighbor = block + uint2(corner & 1u, corner >> 1);
            if (any(neighbor >= size)) continue;

            if (LoogaVgShadeDepthMatches(neighbor, asfloat(VgLoadVisibility(neighbor).y)))
            {
                _VgShadowPoseOffsets[neighbor] = packed;
            }
        }
    }
}
#endif
#else
LoogaGBufferOutput LoogaVgShadeLoad(uint2 pixel)
{
    return LoogaVgShadeUnpack(_VgShadeTarget.Load(int3(pixel, 0)), _VgShadeTargetLighting.Load(int3(pixel, 0)));
}
#endif

#endif
