#ifndef LOOGA_LEAF_TRANSMISSION_INCLUDED
#define LOOGA_LEAF_TRANSMISSION_INCLUDED

// Thin leaf transmission of the Looga foliage, after the Unreal Engine Two Sided Foliage model and the Crysis
// vegetation shading. Light that falls on one side of a leaf leaves from the other side.
// This file holds only the model terms, so a vegetation shader outside the Looga foliage passes can write the same
// G-buffer data (see LoogaFoliageGBufferPass.hlsl and the thin leaf marker in LoogaScatteringPacking.hlsl).

#include "Packages/com.unity.render-pipelines.core/ShaderLibrary/Common.hlsl"
#include "Packages/com.unity.render-pipelines.core/ShaderLibrary/BSDF.hlsl"
#include "Packages/com.loogasoft.loogagraphicspro/Includes/LoogaScatteringPacking.hlsl"

// LoogaLightingFeature sets these values.
int _LoogaBacklightingEnabled;
float _LoogaBacklightingIntensity;

// Returns the geometry term of the visible face: a wrapped N.L of the reversed face normal. The face transmits the
// light that arrives from behind it. Wrap 0.5 softens the terminator and keeps the energy (McAuley 2011).
half LoogaLeafTransmissionGeometry(half3 visibleNormalWS, half3 lightDirWS)
{
    const half wrap = 0.5h;
    return saturate((-dot(visibleNormalWS, lightDirWS) + wrap) / ((1.0h + wrap) * (1.0h + wrap)));
}

// Returns the forward scattering of the light that passes through a leaf: a broad GGX lobe (roughness 0.6) around
// the direction away from the light. It is brightest when the camera looks toward the light. The lobe includes pi,
// so it has the scale of the Lambert term of the lighting models, which also omit 1/pi.
half LoogaLeafForwardScatter(half3 viewDirWS, half3 lightDirWS)
{
    return D_GGXNoPI(saturate(-dot(viewDirWS, lightDirWS)), 0.6h);
}

// Returns the light of one light that a thin leaf transmits toward the camera. transmittance is the leaf color
// times the transmission strength. geometry is LoogaLeafTransmissionGeometry. lightRadiance includes the shadow.
float3 EvaluateLoogaLeafTransmission(half3 transmittance, half geometry, half3 viewDirWS, half3 lightDirWS,
    float3 lightRadiance)
{
    if (_LoogaBacklightingEnabled == 0)
        return 0.0;

    return transmittance * geometry * LoogaLeafForwardScatter(viewDirWS, lightDirWS) * lightRadiance *
        max(_LoogaBacklightingIntensity, 0.0);
}

// Returns the sky and bounce light that a thin leaf transmits: the baked light behind the leaf (sampled with the
// reversed normal) times the transmittance and the occlusion. The backlighting intensity does not scale this term.
// It is an art control for the sun lobe, and a boost here made dense grass and crowns brighter than the sky allows.
half3 EvaluateLoogaLeafAmbientTransmission(half3 transmittance, half3 backBakedGI, half occlusion)
{
    if (_LoogaBacklightingEnabled == 0)
        return 0.0h;

    return transmittance * backBakedGI * occlusion;
}

#endif
