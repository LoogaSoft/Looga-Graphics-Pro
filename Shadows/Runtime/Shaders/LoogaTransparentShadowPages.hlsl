// Main light shadows of transparent receivers through the virtual shadow pages of Looga Shadows.
// With paged levels, the atlas tiles of those levels hold only the casters that were drawn this frame: the static
// casters are in the pages. URP's cascade path for transparent receivers reads only the atlas. Looga Shadows then
// either unwraps the level caches into the atlas (PagedTransparentFallback), or it enables the global keyword
// _LOOGA_TRANSPARENT_SHADOW_PAGES. A shader that includes this file and compiles that keyword reads the pages.
// LoogaTransparentMainLightShadow uses the filter taps and weights of URP's MainLightRealtimeShadow, with each
// comparison tap read through the page table. It takes the level of the opaque resolve (all levels), not URP's cascade.
// Include it after URP's Lighting.hlsl.
#ifndef LOOGA_TRANSPARENT_SHADOW_PAGES_INCLUDED
#define LOOGA_TRANSPARENT_SHADOW_PAGES_INCLUDED

#include "Packages/com.loogasoft.loogagraphicspro/Atmosphere/Runtime/Shaders/LoogaCloudShadow.hlsl"

#if defined(_LOOGA_TRANSPARENT_SHADOW_RAYS)
// The camera has no shadow pages, because Looga Sun Rays draws all its sun shadows.
#include "Packages/com.loogasoft.loogagraphicspro/Shadows/Runtime/Shaders/LoogaTransparentShadowRays.hlsl"
#endif

#if defined(_LOOGA_TRANSPARENT_SHADOW_PAGES)
// Globals that the Looga Shadows resolve sets for the frame: the level transforms and the level choice of the opaque
// resolve (all levels, stage C2 step 6e), and the atlas size.
#include "Packages/com.loogasoft.loogagraphicspro/Shadows/Runtime/Shaders/LoogaShadowClipmapLevels.hlsl"
TEXTURE2D_FLOAT(_LoogaVirtualShadowDepthAtlas);
// No sampler of its own: transparent shaders are often near the limit of 16. The pool taps use loads (no sampler),
// and URP's main light shadow texture (the Looga atlas) serves the levels without pages.
#define LOOGA_PAGE_POOL_LOADS
#define LOOGA_PAGE_ATLAS_COMPARISON(coord3) \
    SAMPLE_TEXTURE2D_SHADOW(_MainLightShadowmapTexture, sampler_LinearClampCompare, coord3)
#define _LOOGA_SHADOW_PAGES
#include "Packages/com.loogasoft.loogagraphicspro/Shadows/Runtime/Shaders/LoogaShadowPages.hlsl"

// One bilinear comparison tap of a level.
real LoogaTransparentShadowTap(float2 uv, float comparisonDepth, int level)
{
    return real(LoogaSamplePagedComparison(uv, comparisonDepth, level));
}

real LoogaTransparentShadowFilteredLow(float4 shadowCoord, ShadowSamplingData samplingData, int level)
{
    real4 attenuation4;
    attenuation4.x = LoogaTransparentShadowTap(shadowCoord.xy + samplingData.shadowOffset0.xy, shadowCoord.z, level);
    attenuation4.y = LoogaTransparentShadowTap(shadowCoord.xy + samplingData.shadowOffset0.zw, shadowCoord.z, level);
    attenuation4.z = LoogaTransparentShadowTap(shadowCoord.xy + samplingData.shadowOffset1.xy, shadowCoord.z, level);
    attenuation4.w = LoogaTransparentShadowTap(shadowCoord.xy + samplingData.shadowOffset1.zw, shadowCoord.z, level);
    return dot(attenuation4, real(0.25));
}

real LoogaTransparentShadowFilteredMedium(float4 shadowCoord, ShadowSamplingData samplingData, int level)
{
    float fetchesWeights[9];
    float2 fetchesUV[9];
    SampleShadow_ComputeSamples_Tent_Filter_5x5(float, samplingData.shadowmapSize, shadowCoord, fetchesWeights, fetchesUV);
    real attenuation = 0;
    [unroll]
    for (int tap = 0; tap < 9; tap++)
        attenuation += fetchesWeights[tap] * LoogaTransparentShadowTap(fetchesUV[tap], shadowCoord.z, level);
    return attenuation;
}

real LoogaTransparentShadowFilteredHigh(float4 shadowCoord, ShadowSamplingData samplingData, int level)
{
    float fetchesWeights[16];
    float2 fetchesUV[16];
    SampleShadow_ComputeSamples_Tent_Filter_7x7(float, samplingData.shadowmapSize, shadowCoord, fetchesWeights, fetchesUV);
    real attenuation = 0;
    [unroll]
    for (int tap = 0; tap < 16; tap++)
        attenuation += fetchesWeights[tap] * LoogaTransparentShadowTap(fetchesUV[tap], shadowCoord.z, level);
    return attenuation;
}

// One exit: FXC reports early returns around the filter loops as a potentially uninitialized variable.
real LoogaTransparentShadowFiltered(float4 shadowCoord, ShadowSamplingData samplingData, int level)
{
    real attenuation;
    if (samplingData.softShadowQuality == SOFT_SHADOW_QUALITY_LOW)
        attenuation = LoogaTransparentShadowFilteredLow(shadowCoord, samplingData, level);
    else if (samplingData.softShadowQuality == SOFT_SHADOW_QUALITY_MEDIUM)
        attenuation = LoogaTransparentShadowFilteredMedium(shadowCoord, samplingData, level);
    else
        attenuation = LoogaTransparentShadowFilteredHigh(shadowCoord, samplingData, level);
    return attenuation;
}
#endif

// The main light's realtime shadow attenuation at a world position (as URP's MainLightRealtimeShadow). Without the
// keyword it is URP's own function.
half LoogaTransparentMainLightPageShadow(float3 positionWS)
{
#if defined(_LOOGA_TRANSPARENT_SHADOW_RAYS)
    return LoogaSunRayAirShadow(positionWS);
#elif !defined(_LOOGA_TRANSPARENT_SHADOW_PAGES)
    return MainLightRealtimeShadow(TransformWorldToShadowCoord(positionWS));
#elif !defined(MAIN_LIGHT_CALCULATE_SHADOWS)
    return half(1.0);
#else
    // Stage C2 step 6e (U-C30 = A, U-C31 = A): the level of the opaque resolve (LoogaFindClipmap over all levels), one
    // level per sample. URP's cascades hold only levels 0 to 3: with doubling levels that is 64 m. URP's tap offsets
    // and weights stay valid, because every level has the atlas texel size.
    int level = LoogaFindClipmap(positionWS);
    float4 shadowCoord = 0.0;
    if (level >= 0)
        shadowCoord = float4(LoogaGetShadowCoordinate(positionWS, level).xyz, 0.0);
    #if defined(_MAIN_LIGHT_SHADOWS_CASCADE)
    // Diagnostics (PagedTransparentLevels off): URP's cascade, as before stage C2 step 6e. Index 4 is outside every
    // cascade.
    if (_LoogaShadowLevelOptions.y > 0.5)
    {
        int cascade = (int)ComputeCascadeIndex(positionWS);
        level = cascade < 4 ? cascade : -1;
        shadowCoord = float4(mul(_MainLightWorldToShadow[cascade], float4(positionWS, 1.0)).xyz, 0.0);
    }
    #endif
    half shadow = half(1.0);
    if (level >= 0 && !BEYOND_SHADOW_FAR(shadowCoord))
    {
        ShadowSamplingData samplingData = GetMainLightShadowSamplingData();
        half4 shadowParams = GetMainLightShadowParams();
        real attenuation;
        #if defined(_SHADOWS_SOFT_LOW)
        attenuation = LoogaTransparentShadowFilteredLow(shadowCoord, samplingData, level);
        #elif defined(_SHADOWS_SOFT_MEDIUM)
        attenuation = LoogaTransparentShadowFilteredMedium(shadowCoord, samplingData, level);
        #elif defined(_SHADOWS_SOFT_HIGH)
        attenuation = LoogaTransparentShadowFilteredHigh(shadowCoord, samplingData, level);
        #elif defined(_SHADOWS_SOFT)
        if (shadowParams.y > SOFT_SHADOW_QUALITY_OFF)
            attenuation = LoogaTransparentShadowFiltered(shadowCoord, samplingData, level);
        else
            attenuation = LoogaTransparentShadowTap(shadowCoord.xy, shadowCoord.z, level);
        #else
        attenuation = LoogaTransparentShadowTap(shadowCoord.xy, shadowCoord.z, level);
        #endif

        shadow = half(LerpWhiteTo(attenuation, shadowParams.x));
    }

    return shadow;
#endif
}

// The main light's shadow attenuation with the baked shadow and the shadow fade (as URP's MainLightShadow, which
// GetMainLight(shadowCoord, positionWS, shadowMask) uses).
half LoogaTransparentMainLightPageShadow(float3 positionWS, half4 shadowMask)
{
#if defined(_LOOGA_TRANSPARENT_SHADOW_RAYS)
    return LoogaSunRayAirShadow(positionWS);
#elif !defined(_LOOGA_TRANSPARENT_SHADOW_PAGES)
    return MainLightShadow(TransformWorldToShadowCoord(positionWS), positionWS, shadowMask, _MainLightOcclusionProbes);
#else
    half realtimeShadow = LoogaTransparentMainLightPageShadow(positionWS);
    #ifdef CALCULATE_BAKED_SHADOWS
    half bakedShadow = BakedShadow(shadowMask, _MainLightOcclusionProbes, GetMainLightShadowParams());
    #else
    half bakedShadow = half(1.0);
    #endif
    #ifdef MAIN_LIGHT_CALCULATE_SHADOWS
    half shadowFade = GetMainLightShadowFade(positionWS);
    #else
    half shadowFade = half(1.0);
    #endif
    return MixRealtimeAndBakedShadows(realtimeShadow, bakedShadow, shadowFade);
#endif
}

// The shadow of the world and of the volumetric clouds. Transparent shaders call these two functions.
half LoogaTransparentMainLightShadow(float3 positionWS)
{
    return LoogaTransparentMainLightPageShadow(positionWS) * GetLoogaCloudShadow(positionWS);
}

half LoogaTransparentMainLightShadow(float3 positionWS, half4 shadowMask)
{
    return LoogaTransparentMainLightPageShadow(positionWS, shadowMask) * GetLoogaCloudShadow(positionWS);
}

// The same for the nearest water surface of a pixel. With _LOOGA_TRANSPARENT_SHADOW_RAYS, such a surface has its own rays
// (LoogaSunRays.RecordSurface). screenUV: the place on the screen, 0 to 1.
half LoogaSurfaceMainLightShadow(float3 positionWS, float2 screenUV)
{
#if defined(_LOOGA_TRANSPARENT_SHADOW_RAYS)
    return LoogaSunRaySurfaceShadow(positionWS, screenUV) * GetLoogaCloudShadow(positionWS);
#else
    return LoogaTransparentMainLightShadow(positionWS);
#endif
}

#endif
