#ifndef LOOGA_FOLIAGE_SAMPLING_INCLUDED
#define LOOGA_FOLIAGE_SAMPLING_INCLUDED
// Texture samples, alpha clip and tangent sign of the Looga foliage surface functions (LoogaFoliageCommon.hlsl).
// A mesh pass samples with the screen derivatives, clips and takes the tangent sign of the object matrix.
// The virtual geometry resolve (LOOGA_FOLIAGE_VG_RESOLVE, LoogaFoliageVgResolvePass.hlsl) has no screen derivatives and
// must not clip (LoogaVgResolve.hlsl rules): it samples with the UV0 steps of the pixel, times the UV scale of the
// sample, and its tangent sign is in world space already. The masked visibility pass clipped the pixels before.
// LOOGA_FOLIAGE_SAMPLE(texture, sampler, uv, uvScale): uvScale is the factor from UV0 to uv (float2 or float).

#if defined(LOOGA_FOLIAGE_VG_RESOLVE)
    static float2 LoogaFoliageUvDx;
    static float2 LoogaFoliageUvDy;
    // The change of the normalized vertex normal over one pixel step, for the specular anti-aliasing.
    static float LoogaFoliageNormalVariance;
    #define LOOGA_FOLIAGE_SAMPLE(textureName, samplerName, uv, uvScale) SAMPLE_TEXTURE2D_GRAD(textureName, \
        samplerName, uv, LoogaFoliageUvDx * (uvScale), LoogaFoliageUvDy * (uvScale))
    #define LOOGA_FOLIAGE_CLIP(value)
    #define LOOGA_FOLIAGE_ODD_NEGATIVE_SCALE 1.0
#else
    #define LOOGA_FOLIAGE_SAMPLE(textureName, samplerName, uv, uvScale) SAMPLE_TEXTURE2D(textureName, samplerName, uv)
    #define LOOGA_FOLIAGE_CLIP(value) clip(value)
    #define LOOGA_FOLIAGE_ODD_NEGATIVE_SCALE GetOddNegativeScale()
#endif

#endif
