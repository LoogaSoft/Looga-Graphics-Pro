#ifndef LOOGA_LIT_INPUT_INCLUDED
#define LOOGA_LIT_INPUT_INCLUDED

// The material inputs of LoogaSoft/Lit: the UnityPerMaterial buffer of all its passes and of its virtual geometry
// compute shading (Resources/LoogaLitVgShade.compute). Keep the buffer in step with the shader properties.

#include "Packages/com.unity.render-pipelines.universal/ShaderLibrary/Core.hlsl"
#include "Packages/com.loogasoft.loogagraphicspro/Includes/LoogaModelParameters.hlsl"
#include "Packages/com.loogasoft.loogagraphicspro/Includes/LoogaImpastoCommon.hlsl"
CBUFFER_START(UnityPerMaterial)
    float4 _BaseColor;
    float _AlphaClip;
    float _Cutoff;
    float _BumpScale;
    float _BackfaceNormalMode;
    float4 _SpecColor;
    float _Metallic;
    float _OcclusionStrength;
    float _SmoothnessTextureChannel;
    float _BaseSmoothnessScale;
    float4 _EmissionColor;
    float4 _SubsurfaceColor;
    float _AmbientScatterStrength;
    float _ScatterWidth;
    float _TransmissionStrength;
    float _TransmissionShadowSoftness;
    float _BacklightRimPower;
    float _BacklightDistortion;
    LOOGA_MODEL_PARAMETER_CBUFFER_FIELDS;
    LOOGA_IMPASTO_CBUFFER_FIELDS;
    float _VertexCavityStrength;
    float4 _MossTint;
    float _MossAmount;
    float _MossStart;
    float _MossScale;
    float _MossTiling;
    float _MossHeightBlend;
    float _MossEdge;
    float _MossNormalStrength;
    float _MossSunAvoid;
    float4 _BaseMap_ST;
    float4 _BaseMap_TexelSize;
    float4 _BumpMap_TexelSize;
    float _RegionGrade;
    float4 _LoogaInstanceData;
CBUFFER_END
// Looga Instancing writes the placement data of each instance (region grade).
#if defined(UNITY_DOTS_INSTANCING_ENABLED)
UNITY_DOTS_INSTANCING_START(MaterialPropertyMetadata)
    UNITY_DOTS_INSTANCED_PROP(float4, _LoogaInstanceData)
UNITY_DOTS_INSTANCING_END(MaterialPropertyMetadata)
#define _LoogaInstanceData UNITY_ACCESS_DOTS_INSTANCED_PROP_WITH_DEFAULT(float4, _LoogaInstanceData)
#endif

#endif
