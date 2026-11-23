// The lighting model of a forward pass. Include it with #include_with_pragmas before LoogaMasterLighting.hlsl. Without it,
// each variant compiles all lighting models (a foliage forward variant: 22 s instead of 3 s).
// LoogaLightingFeature enables the keyword of its model. No keyword: Disney Burley, as in the deferred lighting. A player
// build keeps the models of its renderers only (LoogaLightingModelStripper).
// No include guard: pragmas must stay outside preprocessor conditions.
#pragma multi_compile_fragment _ _LOOGA_MODEL_SOURCE2 _LOOGA_MODEL_MINNAERT _LOOGA_MODEL_OVERWATCH _LOOGA_MODEL_OREN_NAYAR _LOOGA_MODEL_ARKANE _LOOGA_MODEL_CUSTOM

// The LOOGA_MODEL_ values of LoogaModelParameters.hlsl.
#if defined(_LOOGA_MODEL_SOURCE2)
    #define LOOGA_FIXED_LIGHTING_MODEL 1
#elif defined(_LOOGA_MODEL_MINNAERT)
    #define LOOGA_FIXED_LIGHTING_MODEL 3
#elif defined(_LOOGA_MODEL_OVERWATCH)
    #define LOOGA_FIXED_LIGHTING_MODEL 4
#elif defined(_LOOGA_MODEL_OREN_NAYAR)
    #define LOOGA_FIXED_LIGHTING_MODEL 5
#elif defined(_LOOGA_MODEL_ARKANE)
    #define LOOGA_FIXED_LIGHTING_MODEL 6
#elif defined(_LOOGA_MODEL_CUSTOM)
    #define LOOGA_FIXED_LIGHTING_MODEL 100
#else
    #define LOOGA_FIXED_LIGHTING_MODEL 0
#endif
