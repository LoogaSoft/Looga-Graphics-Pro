#ifndef LOOGA_SHADOW_PAGE_WRITE_INCLUDED
#define LOOGA_SHADOW_PAGE_WRITE_INCLUDED

// Looga Shadows page writes (stage D2): a shadow caster pass with the LightMode "LoogaShadowPages" writes its depth
// straight into the physical shadow pages, instead of a depth target that is then copied into the pages.
// Every level draws over one tile (viewport of one tile at the origin), so SV_Position.xy is the level tile texel, as in
// the hardware raster of the same draw. Only the page lookup selects the pages.
//
// The level comes from the instance (stage D2 step 4f2): a merged visible list holds the casters of several levels, with
// the level in bits 20 to 23 of each entry. UNITY_SETUP_INSTANCE_ID takes the level out of the entry. The vertex
// function then gets the level's clip position and shadow bias from TransformWorldToHClip, ApplyShadowBias and
// _ShadowBias. Other lists hold one level (_LoogaPageWriteLevel).
//
// A pass that adopts it: copy the shader's ShadowCaster pass, set
//     Name "LoogaShadowPages"  Tags { "LightMode"="LoogaShadowPages" }  ZWrite Off  ZTest Always  ColorMask 0
// keep the vertex function, the cull mode and the keywords, and use a fragment that calls UNITY_SETUP_INSTANCE_ID (or
// LoogaPageWriteSetLevel with a flat varying of LoogaPageWriteLevel), then LoogaShadowPageWriteBias (derivatives), then the
// shader's own clips, then LoogaShadowPageWrite. An alpha test with much overlap uses LoogaShadowPageWriteBegin and
// LoogaShadowPageWriteEnd around it instead.
// Include this file after Core.hlsl and before the vertex function: it redefines the macros above.

#include "Packages/com.unity.render-pipelines.universal/ShaderLibrary/Shadows.hlsl"
#include "Packages/com.loogasoft.loogagraphicspro/Shadows/Runtime/Shaders/LoogaShadowPageRects.hlsl"

// The physical page pool: the stored depth of each texel as the bits of a positive float (R32_UInt).
RWTexture2D<uint> _LoogaPageWritePool : register(u1);
// Per table slot (LoogaPageSlot): the pool texel of the page's first texel (x | y << 16), or 0xFFFFFFFF for a page that takes
// no writes.
StructuredBuffer<uint> _LoogaPageWriteLookup;
#define LOOGA_PAGE_WRITE_LEVELS LOOGA_SHADOW_LEVEL_CAPACITY

// Per level: the view projection, and xy = the shadow bias of the casters, zw = the global level texel of level tile texel
// (0, 0) (whole numbers in floats, exact below 2^24). Global constants: a constant buffer of its own cost 0.05 to 0.17 ms more
// GPU time (Kubera World, Direct3D 12).
float4x4 _LoogaPageWriteViewProjections[LOOGA_PAGE_WRITE_LEVELS];
float4 _LoogaPageWriteLevelValues[LOOGA_PAGE_WRITE_LEVELS];
// The level of all casters of the list, and 1 when the list's entries hold their levels.
int _LoogaPageWriteLevel;
int _LoogaPageWriteLevelBits;
// The hardware depth bias of the hardware raster: x = constant, y = slope-scaled (SetGlobalDepthBias).
float2 _LoogaPageWriteDepthBias;

#define LOOGA_PAGE_WRITE_PAGE_TEXELS LOOGA_PAGE_TEXELS
#define LOOGA_PAGE_WRITE_TABLE LOOGA_PAGE_TABLE_SIZE
#define LOOGA_PAGE_WRITE_NO_PAGE 0xFFFFFFFFu
#define LOOGA_PAGE_WRITE_LEVEL_SHIFT 20
#define LOOGA_PAGE_WRITE_LEVEL_MASK 15u

// The level of this vertex or pixel.
static uint LoogaPageWriteLevel;

void LoogaPageWriteSetLevel(uint level)
{
    LoogaPageWriteLevel = level;
}

#undef UNITY_SETUP_INSTANCE_ID
#if defined(UNITY_DOTS_INSTANCING_ENABLED)
// Takes the level out of the instance index. Before anything loads instance data.
void LoogaPageWriteTakeLevel()
{
    LoogaPageWriteLevel = (uint)_LoogaPageWriteLevel;
    if (_LoogaPageWriteLevelBits != 0)
    {
        LoogaPageWriteLevel = (unity_SampledDOTSInstanceIndex >> LOOGA_PAGE_WRITE_LEVEL_SHIFT) & LOOGA_PAGE_WRITE_LEVEL_MASK;
        unity_SampledDOTSInstanceIndex &= ~(LOOGA_PAGE_WRITE_LEVEL_MASK << LOOGA_PAGE_WRITE_LEVEL_SHIFT);
    }
}

// As UnityInstancing.hlsl, with the level.
#define UNITY_SETUP_INSTANCE_ID(input) {\
    DEFAULT_UNITY_SETUP_INSTANCE_ID(input);\
    SetupDOTSVisibleInstancingData();\
    LoogaPageWriteTakeLevel();\
    UNITY_SETUP_DOTS_MATERIAL_PROPERTY_CACHES();\
    UNITY_SETUP_DOTS_SH_COEFFS;\
    UNITY_SETUP_DOTS_RENDER_BOUNDS; }
#else
#define UNITY_SETUP_INSTANCE_ID(input) {\
    DEFAULT_UNITY_SETUP_INSTANCE_ID(input);\
    LoogaPageWriteSetLevel((uint)_LoogaPageWriteLevel); }
#endif

float4 LoogaPageWriteShadowBias()
{
    return float4(_LoogaPageWriteLevelValues[LoogaPageWriteLevel].xy, 0.0, 0.0);
}

float4 LoogaPageWriteWorldToHClip(float3 positionWS)
{
    // A constant buffer array compiles to the operations of UNITY_MATRIX_VP in their order, so a page has the raster of a
    // ShadowCaster draw of the same level (a structured buffer does not). At a few kilometers from the origin, another
    // order moves edges of the fine levels by a tenth of a texel.
    return mul(_LoogaPageWriteViewProjections[LoogaPageWriteLevel], float4(positionWS, 1.0));
}

// As ApplyShadowBias of Shadows.hlsl, with the level's bias.
float3 LoogaPageWriteApplyShadowBias(float3 positionWS, float3 normalWS, float3 lightDirection)
{
    float4 bias = LoogaPageWriteShadowBias();
    float invNdotL = 1.0 - saturate(dot(lightDirection, normalWS));
    float scale = invNdotL * bias.y;
    positionWS = lightDirection * bias.xxx + positionWS;
    positionWS = normalWS * scale.xxx + positionWS;
    return positionWS;
}

#define TransformWorldToHClip LoogaPageWriteWorldToHClip
#define ApplyShadowBias LoogaPageWriteApplyShadowBias
#define _ShadowBias LoogaPageWriteShadowBias()

// The global level texel of a pixel.
int2 LoogaPageWriteGlobalTexel(float4 positionCS)
{
    return (int2)positionCS.xy + (int2)_LoogaPageWriteLevelValues[LoogaPageWriteLevel].zw;
}

// The depth bias that the hardware raster adds (D3D, float depth): constant x 2^(exponent of the depth - 23) plus
// slope-scaled x the largest depth slope per texel. The pixel shader input has no bias. Call this before any clip or
// early return: it uses screen-space derivatives.
float LoogaShadowPageWriteBias(float depth)
{
    float slope = max(abs(ddx(depth)), abs(ddy(depth)));
    // The exponent bits of the depth are 2^exponent of the depth; 2^-23 = 1.1920929e-7.
    return _LoogaPageWriteDepthBias.x * asfloat(asuint(depth) & 0x7F800000u) * 1.1920929e-7 +
        _LoogaPageWriteDepthBias.y * slope;
}

// Writes the biased depth of this pixel into its page, when the page has a physical page. The nearer caster wins.
void LoogaShadowPageWrite(float4 positionCS, float bias)
{
    int2 globalTexel = LoogaPageWriteGlobalTexel(positionCS);
    // Arithmetic shift: floor division for negative global texels too. The level tile has at most 64 pages per axis, so no
    // two of its pages share an entry.
    uint entry = _LoogaPageWriteLookup[LoogaPageSlot(LoogaPageWriteLevel, globalTexel >> LOOGA_PAGE_TEXEL_SHIFT)];
    if (entry == LOOGA_PAGE_WRITE_NO_PAGE)
        return;

    uint2 texel = uint2(entry & 0xFFFFu, entry >> 16) + (uint2)(globalTexel & (LOOGA_PAGE_WRITE_PAGE_TEXELS - 1));
#if UNITY_REVERSED_Z
    // Reversed Z: the bias moves the caster away from the light (a smaller depth); a larger depth is nearer.
    InterlockedMax(_LoogaPageWritePool[texel], asuint(max(positionCS.z - bias, 0.0)));
#else
    InterlockedMin(_LoogaPageWritePool[texel], asuint(min(positionCS.z + bias, 1.0)));
#endif
}

// The page write of a shader with an alpha test, in two parts. Begin comes first (derivatives): it finds the page and reads
// the stored depth, and returns false when the page takes no writes or a nearer caster is already stored. Discard the pixel
// then, before its texture work: foliage overlaps 8 to 16 times, so most of its pixels are hidden. The read can be old, but
// stored depths only come nearer, so it never drops a visible pixel. Other clips (LOD cross fade) come before Begin, the
// alpha test after it, then End writes the depth.
bool LoogaShadowPageWriteBegin(float4 positionCS, out uint2 texel, out uint depth)
{
    float bias = LoogaShadowPageWriteBias(positionCS.z);
    int2 globalTexel = LoogaPageWriteGlobalTexel(positionCS);
    uint entry = _LoogaPageWriteLookup[LoogaPageSlot(LoogaPageWriteLevel, globalTexel >> LOOGA_PAGE_TEXEL_SHIFT)];
    texel = uint2(entry & 0xFFFFu, entry >> 16) + (uint2)(globalTexel & (LOOGA_PAGE_WRITE_PAGE_TEXELS - 1));
    bool visible = false;
#if UNITY_REVERSED_Z
    depth = asuint(max(positionCS.z - bias, 0.0));
    [branch]
    if (entry != LOOGA_PAGE_WRITE_NO_PAGE)
        visible = _LoogaPageWritePool[texel] < depth;
#else
    depth = asuint(min(positionCS.z + bias, 1.0));
    [branch]
    if (entry != LOOGA_PAGE_WRITE_NO_PAGE)
        visible = _LoogaPageWritePool[texel] > depth;
#endif
    return visible;
}

void LoogaShadowPageWriteEnd(uint2 texel, uint depth)
{
#if UNITY_REVERSED_Z
    InterlockedMax(_LoogaPageWritePool[texel], depth);
#else
    InterlockedMin(_LoogaPageWritePool[texel], depth);
#endif
}

// The page write of a shader that finds its depth with a ray, in parts: Find, then Hidden with the nearest depth that the ray
// can find, then the ray, then LoogaShadowPageWriteEnd with LoogaShadowPageDepth.
// The pool texel of a pixel. False when its page takes no writes.
bool LoogaShadowPageFind(float4 positionCS, out uint2 texel)
{
    int2 globalTexel = LoogaPageWriteGlobalTexel(positionCS);
    uint entry = _LoogaPageWriteLookup[LoogaPageSlot(LoogaPageWriteLevel, globalTexel >> LOOGA_PAGE_TEXEL_SHIFT)];
    texel = uint2(entry & 0xFFFFu, entry >> 16) + (uint2)(globalTexel & (LOOGA_PAGE_WRITE_PAGE_TEXELS - 1));
    return entry != LOOGA_PAGE_WRITE_NO_PAGE;
}

// The constant part of LoogaShadowPageWriteBias, for a depth without a slope.
float LoogaShadowPageConstantBias(float depth)
{
    return _LoogaPageWriteDepthBias.x * asfloat(asuint(depth) & 0x7F800000u) * 1.1920929e-7;
}

// The stored form of a depth with its bias.
uint LoogaShadowPageDepth(float depth, float bias)
{
#if UNITY_REVERSED_Z
    return asuint(max(depth - bias, 0.0));
#else
    return asuint(min(depth + bias, 1.0));
#endif
}

// True when the stored caster of a texel is at least as near as a depth. The bias counts only when it moves the depth nearer,
// so no visible texel is hidden. The read can be old, but stored depths only come nearer.
bool LoogaShadowPageHidden(uint2 texel, float nearestDepth, float bias)
{
    uint nearest = LoogaShadowPageDepth(nearestDepth, min(bias, 0.0));
#if UNITY_REVERSED_Z
    return _LoogaPageWritePool[texel] >= nearest;
#else
    return _LoogaPageWritePool[texel] <= nearest;
#endif
}

#endif
