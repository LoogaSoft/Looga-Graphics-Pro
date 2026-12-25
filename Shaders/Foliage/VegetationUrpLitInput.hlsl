#ifndef LOOGA_VEGETATION_URP_LIT_INPUT_INCLUDED
#define LOOGA_VEGETATION_URP_LIT_INPUT_INCLUDED

// Unity 6.7 (URP 17.7) Lit passes include LitInput.hlsl and read the material through accessor functions. A vegetation
// input file takes the place of LitInput.hlsl: include this file after its material properties and DOTS defines.
// The material keeps its own _Surface property (transparent when _Surface > 0, as before). Lit features that the
// vegetation material does not have give neutral values. Before Unity 6.7 this file is empty.
#if UNITY_VERSION >= 60070000
#define UNIVERSAL_LIT_INPUT_INCLUDED
#define _Surface _Surface
#include "Packages/com.unity.render-pipelines.universal/Shaders/Utils/SurfaceType.hlsl"

half4 GetBaseColor()            { return _BaseColor; }
half GetCutoff()                { return _Cutoff; }
half GetSmoothness()            { return _Smoothness; }
half GetBumpScale()             { return _BumpScale; }
float4 GetBaseMapST()           { return _BaseMap_ST; }
half4 SampleBaseMap(float2 uv)  { return SAMPLE_TEXTURE2D(_BaseMap, sampler_BaseMap, uv); }
half4 SampleBumpMap(float2 uv)  { return SAMPLE_TEXTURE2D(_BumpMap, sampler_BumpMap, uv); }

half4 GetSpecColor()                    { return 0; }
half4 GetEmissionColor()                { return 0; }
half GetMetallic()                      { return 0; }
half GetParallax()                      { return 0; }
half GetOcclusionStrength()             { return 1; }
half GetClearCoatMask()                 { return 0; }
half GetClearCoatSmoothness()           { return 0; }
half GetDetailAlbedoMapScale()          { return 0; }
half GetDetailNormalMapScale()          { return 0; }
float4 GetDetailAlbedoMapST()           { return float4(1, 1, 0, 0); }
half4 SampleEmissionMap(float2 uv)      { return 0; }
half4 SampleParallaxMap(float2 uv)      { return 0; }
half4 SampleOcclusionMap(float2 uv)     { return 1; }
half4 SampleDetailMask(float2 uv)       { return 0; }
half4 SampleDetailAlbedoMap(float2 uv)  { return half4(0.5, 0.5, 0.5, 1); }
half4 SampleDetailNormalMap(float2 uv)  { return half4(0.5, 0.5, 1, 1); }
half4 SampleMetallicGlossMap(float2 uv) { return 0; }
half4 SampleSpecGlossMap(float2 uv)     { return 0; }
half4 SampleClearCoatMap(float2 uv)     { return 0; }

#include "Packages/com.unity.render-pipelines.universal/Shaders/Utils/NormalMap.hlsl"
#include "Packages/com.unity.render-pipelines.universal/Shaders/Utils/DetailMap.hlsl"
#include "Packages/com.unity.render-pipelines.universal/Shaders/Utils/ParallaxMap.hlsl"
#endif

#endif
