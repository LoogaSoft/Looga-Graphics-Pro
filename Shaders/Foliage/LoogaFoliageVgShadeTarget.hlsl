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
void LoogaVgShadeStore(uint2 pixel, LoogaGBufferOutput output)
{
    uint4 packed;
    uint lighting;
    LoogaVgShadePack(output, packed, lighting);
    _VgShadeTarget[pixel] = packed;
    _VgShadeTargetLighting[pixel] = lighting;
}
#else
LoogaGBufferOutput LoogaVgShadeLoad(uint2 pixel)
{
    return LoogaVgShadeUnpack(_VgShadeTarget.Load(int3(pixel, 0)), _VgShadeTargetLighting.Load(int3(pixel, 0)));
}
#endif

#endif
