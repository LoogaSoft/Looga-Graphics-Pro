#ifndef LOOGA_LIGHT_SWARM_SHADING
#define LOOGA_LIGHT_SWARM_SHADING

// The surface of a pixel and the light that one point light or spotlight gives it, as in the Looga lighting pass.

#include "Packages/com.loogasoft.loogagraphicspro/Includes/LoogaMasterLighting.hlsl"
#include "Packages/com.loogasoft.loogagraphicspro/Includes/LoogaLightSwarm.hlsl"
#include "Packages/com.loogasoft.loogagraphicspro/GlobalIllumination/ShaderLibrary/LoogaGiLeaf.hlsl"
#include "Packages/com.loogasoft.loogagraphicspro/LightSwarm/ShaderLibrary/LoogaLightSwarmScreen.hlsl"

Texture2D<float4> _SwarmGBuffer0;
Texture2D<float4> _SwarmGBuffer1;
// [0].x = the exposure of the last frame (LoogaExposurePass).
StructuredBuffer<float4> _SwarmExposure;
// A light below this brightness on the screen gets no sample. Unreal: r.MegaLights.MinSampleWeight.
float _SwarmMinimumLight;

struct SwarmSurface
{
    float3 position;
    float3 normal;
    float3 view;
    float NoV;
    float3 diffuse;
    // The part of the light that goes through a thin leaf. 0 = no leaf.
    float3 transmittance;
    float3 f0;
    float roughness;
    half4 modelParameters;
    bool receivesShadows;
};

// Keep in step with LoogaDeferredLightingFrag. The model parameters of single materials are not in the G-buffer.
SwarmSurface SwarmLoadSurface(uint2 pixel, float depth)
{
    const float4 gBuffer0 = _SwarmGBuffer0[pixel];
    const float4 gBuffer1 = _SwarmGBuffer1[pixel];
    const uint flags = UnpackGBufferMaterialFlags(gBuffer0.a);

    SwarmSurface surface;
    surface.position = SwarmPosition(pixel, depth);
    surface.normal = SwarmNormal(pixel);
    surface.view = SafeNormalize(_SwarmCameraPosition - surface.position);
    surface.NoV = saturate(dot(surface.normal, surface.view));
    surface.roughness = 1.0 - _SwarmGBuffer2[pixel].a;
    surface.modelParameters = GetDefaultLoogaModelParameters();
    surface.receivesShadows = (flags & kMaterialFlagReceiveShadowsOff) == 0u;
    float reflectivity;
    if ((flags & kMaterialFlagSpecularSetup) != 0u)
    {
        surface.f0 = gBuffer1.rgb;
        reflectivity = ReflectivitySpecular(half3(surface.f0));
    }
    else
    {
        reflectivity = gBuffer1.r;
        surface.f0 = lerp(kDielectricSpec.rgb, gBuffer0.rgb, saturate(MetallicFromReflectivity(half(reflectivity))));
    }
    surface.diffuse = gBuffer0.rgb * (1.0 - reflectivity);
    surface.transmittance = gBuffer0.rgb * GiLeafStrength(GiPackLeafMark(gBuffer0.a, gBuffer1.g));
    LoogaSetSpecularEnergyCompensation(surface.f0, surface.roughness, surface.NoV);
    if ((flags & kMaterialFlagSpecularHighlightsOff) != 0u)
        surface.f0 = 0.0;
    return surface;
}

// The light that arrives at a position, without a shadow.
float3 SwarmRadiance(SwarmLight light, float3 position, out float3 direction)
{
    const float3 offset = light.position - position;
    const float squared = max(dot(offset, offset), HALF_MIN);
    direction = offset * rsqrt(squared);
    float attenuation = LoogaUrpDistanceAttenuation(squared, light.range);
    const float spot = saturate(dot(light.spotDirection, direction) * light.spotScale + light.spotOffset);
    attenuation *= spot * spot;
    if (light.falloff.x > 0.5)
        attenuation = LoogaLightFalloff(attenuation, offset, light.range, light.falloff, light.curveA, light.curveB);
    return light.color * attenuation;
}

float3 SwarmModel(SwarmSurface surface, float3 diffuse, float3 direction, float3 radiance)
{
    return EvaluateGlobalLoogaLighting(diffuse, surface.f0, surface.roughness, surface.normal, 1.0, surface.view,
        surface.NoV, direction, radiance, surface.modelParameters);
}

// The specular light alone.
float3 SwarmShine(SwarmSurface surface, float3 direction, float3 radiance)
{
    return SwarmModel(surface, 0.0, direction, radiance);
}

// The whole light that leaves the surface to the camera. LoogaDeferredLightingFrag adds the ambient occlusion.
float3 SwarmLighting(SwarmSurface surface, float3 direction, float3 radiance)
{
    float3 lighting = SwarmModel(surface, surface.diffuse, direction, radiance);
    // The G-buffer keeps no leaf normal, so this uses the shading normal, as the lighting pass.
    [branch] if (any(surface.transmittance > 0.0))
    {
        lighting += EvaluateLoogaLeafTransmission(half3(surface.transmittance),
            LoogaLeafTransmissionGeometry(half3(surface.normal), half3(direction)), half3(surface.view), half3(direction),
            radiance);
    }
    return lighting;
}

// The brightness on the screen, about 1 for white.
float SwarmBrightness(float3 lighting)
{
    return max(Luminance(lighting), 0.0) * max(_SwarmExposure[0].x, 1e-6);
}

// Blends a light out before it has too little effect (SmoothFalloffMask of Unreal).
float SwarmFade(float brightness)
{
    const float ratio = _SwarmMinimumLight / max(brightness, 1e-12);
    const float squared = ratio * ratio;
    const float mask = saturate(1.0 - squared * squared);
    return mask * mask;
}

#endif
