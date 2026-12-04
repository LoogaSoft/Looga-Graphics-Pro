// The masked virtual geometry passes of the Looga foliage shaders (alpha clipping; VgScene.IsMasked reads _AlphaClip
// through the shader tag VgMaskedProperty). Include it with #include_with_pragmas inside the pass, after the foliage
// input file. No include guard: pragmas must stay outside preprocessor conditions. Rules: LoogaVgVisibility.hlsl.
// Before this file, define LOOGA_FOLIAGE_VG_SHADOW for the shadow caster pass (VgShadowCasterMasked), and also
// LOOGA_FOLIAGE_VG_SHADOW_PAGES for the shadow page pass (VgShadowPagesMasked; Looga Shadows binds the pages).
// The clips are the clips of the mesh passes: the visibility pass clips as the G-buffer surface (base map alpha, times
// the base color alpha on bark, at the first bark layer UV with _LOOGA_BARK_LAYERS); the shadow passes clip as the
// shadow caster pass (LoogaFoliageAuxClip: base map alpha at UV0, times the base color alpha on bark).
#pragma target 4.5
#pragma vertex LoogaFoliageVgMaskedVertex
#pragma fragment LoogaFoliageVgMaskedFragment

#if defined(LOOGA_FOLIAGE_VG_SHADOW_PAGES)
#include "Packages/com.loogasoft.loogagraphicspro/Shadows/Runtime/Shaders/LoogaShadowPageWrite.hlsl"
#endif
#include "Packages/com.loogasoft.loogagraphicspro/VirtualGeometry/Rendering/ShaderLibrary/LoogaVgData.hlsl"
ByteAddressBuffer _VgVisible;
#if defined(LOOGA_FOLIAGE_VG_SHADOW)
#include "Packages/com.loogasoft.loogagraphicspro/VirtualGeometry/Rendering/ShaderLibrary/LoogaVgShadowCaster.hlsl"
#else
#include "Packages/com.loogasoft.loogagraphicspro/VirtualGeometry/Rendering/ShaderLibrary/LoogaVgVisibility.hlsl"
#endif

#ifndef LOOGA_FOLIAGE_VG_MASKED_PASS_INCLUDED
#define LOOGA_FOLIAGE_VG_MASKED_PASS_INCLUDED

struct LoogaFoliageVgMaskedVaryings
{
    float4 positionCS : SV_POSITION;
    nointerpolation uint id : TEXCOORD0;
    float2 uv : TEXCOORD1;
};

LoogaFoliageVgMaskedVaryings LoogaFoliageVgMaskedVertex(uint vertexId : SV_VertexID, uint instanceId : SV_InstanceID)
{
#if defined(LOOGA_FOLIAGE_VG_SHADOW_PAGES)
    LoogaPageWriteSetLevel((uint)_LoogaPageWriteLevel);
#endif
#if defined(LOOGA_FOLIAGE_VG_SHADOW)
    VgMaskedCorner c = VgLoadMaskedShadowCorner(vertexId, instanceId);
#else
    VgMaskedCorner c = VgLoadMaskedCorner(vertexId, instanceId);
#endif
    LoogaFoliageVgMaskedVaryings output;
    output.positionCS = c.positionCS;
    output.id = c.id;
    output.uv = VgMaskedVertexInput(c, VG_CHANNEL_UV0).xy;
#if defined(_LOOGA_BARK_LAYERS) && !defined(LOOGA_FOLIAGE_VG_SHADOW)
    output.uv = output.uv * _BarkLayer1UV.xy + _BarkLayer1UV.zw;
#endif
    return output;
}

void LoogaFoliageVgMaskedClip(LoogaFoliageVgMaskedVaryings input)
{
    half alpha = SAMPLE_TEXTURE2D(_BaseMap, sampler_BaseMap, input.uv).a;
#if defined(LOOGA_BARK_GEOMETRY)
    alpha *= (half)_BaseColor.a;
#endif
    if (_AlphaClip > 0.5) clip(alpha - _Cutoff);
}

#if defined(LOOGA_FOLIAGE_VG_SHADOW_PAGES)
// As the LoogaShadowPages pass of Looga Lit: the bias before the clip (derivatives).
half4 LoogaFoliageVgMaskedFragment(LoogaFoliageVgMaskedVaryings input) : SV_Target
{
    LoogaPageWriteSetLevel((uint)_LoogaPageWriteLevel);
    float bias = LoogaShadowPageWriteBias(input.positionCS.z);
    LoogaFoliageVgMaskedClip(input);
    LoogaShadowPageWrite(input.positionCS, bias);
    return 0;
}
#elif defined(LOOGA_FOLIAGE_VG_SHADOW)
half4 LoogaFoliageVgMaskedFragment(LoogaFoliageVgMaskedVaryings input) : SV_Target
{
    LoogaFoliageVgMaskedClip(input);
    return 0;
}
#else
uint2 LoogaFoliageVgMaskedFragment(LoogaFoliageVgMaskedVaryings input) : SV_Target
{
    LoogaFoliageVgMaskedClip(input);
    return VgMaskedVisibilityOutput(input.id, input.positionCS);
}
#endif

#endif
