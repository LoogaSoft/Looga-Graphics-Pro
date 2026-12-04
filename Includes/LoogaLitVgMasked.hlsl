#ifndef LOOGA_LIT_VG_MASKED_INCLUDED
#define LOOGA_LIT_VG_MASKED_INCLUDED

// The masked passes of LoogaSoft/Lit on virtual geometry (alpha clipping; VgScene.IsMasked reads _AlphaClip through the
// shader tag VgMaskedProperty). They clip the same pixels as the mesh passes: base map alpha times the base color alpha
// against _Cutoff (LoogaStaticClip, LoogaStaticMeshPasses.hlsl). Define LOOGA_LIT_VG_SHADOW for the shadow caster pass,
// and also LOOGA_LIT_VG_SHADOW_PAGES for the shadow page pass (VgShadowPagesMasked: include LoogaShadowPageWrite.hlsl
// first, Looga Shadows binds the pages). Rules: LoogaVgVisibility.hlsl.

TEXTURE2D(_BaseMap); SAMPLER(sampler_BaseMap);

struct LitMaskedVaryings
{
    float4 positionCS : SV_POSITION;
    nointerpolation uint id : TEXCOORD0;
    float2 uv : TEXCOORD1;
};

LitMaskedVaryings LitMaskedVertex(uint vertexId : SV_VertexID, uint instanceId : SV_InstanceID)
{
#if defined(LOOGA_LIT_VG_SHADOW_PAGES)
    LoogaPageWriteSetLevel((uint)_LoogaPageWriteLevel);
#endif
#if defined(LOOGA_LIT_VG_SHADOW)
    VgMaskedCorner c = VgLoadMaskedShadowCorner(vertexId, instanceId);
#else
    VgMaskedCorner c = VgLoadMaskedCorner(vertexId, instanceId);
#endif
    LitMaskedVaryings output;
    output.positionCS = c.positionCS;
    output.id = c.id;
    output.uv = TRANSFORM_TEX(VgMaskedVertexInput(c, VG_CHANNEL_UV0).xy, _BaseMap);
    return output;
}

// An opaque material (alpha clipping off) in an instance with a masked material keeps all its pixels.
void LitMaskedClip(LitMaskedVaryings input)
{
    if (_AlphaClip > 0.5) clip(SAMPLE_TEXTURE2D(_BaseMap, sampler_BaseMap, input.uv).a * _BaseColor.a - _Cutoff);
}

#if defined(LOOGA_LIT_VG_SHADOW_PAGES)
// As the LoogaShadowPages pass: the bias before the clip (derivatives).
half4 LitMaskedFragment(LitMaskedVaryings input) : SV_Target
{
    LoogaPageWriteSetLevel((uint)_LoogaPageWriteLevel);
    float bias = LoogaShadowPageWriteBias(input.positionCS.z);
    LitMaskedClip(input);
    LoogaShadowPageWrite(input.positionCS, bias);
    return 0;
}
#elif defined(LOOGA_LIT_VG_SHADOW)
half4 LitMaskedFragment(LitMaskedVaryings input) : SV_Target
{
    LitMaskedClip(input);
    return 0;
}
#else
uint2 LitMaskedFragment(LitMaskedVaryings input) : SV_Target
{
    LitMaskedClip(input);
    return VgMaskedVisibilityOutput(input.id, input.positionCS);
}
#endif

#endif
