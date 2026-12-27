#ifndef LOOGA_GI_HIT_LIGHT
#define LOOGA_GI_HIT_LIGHT

// The light at the hit of a ray: the sun and the lamps with a shadow ray, and the light that the patches store. The patch update
// (LoogaGiEstimate.compute) and the reflections (LoogaGiReflections.cs) use it. LoogaGiPass.BindHitLight sets the values.
// Include the unified ray tracing files of Unity (Bindings.hlsl and TraceRayInline.hlsl) and LoogaGiCommon.hlsl before this file, and
// define PATCH_UTIL_USE_RW_PATCH_IRRADIANCE_BUFFER.

#include "Packages/com.loogasoft.loogagraphicspro/GlobalIllumination/ShaderLibrary/LoogaGiPatches.hlsl"
#include "Packages/com.loogasoft.loogagraphicspro/GlobalIllumination/ShaderLibrary/LoogaGiRequests.hlsl"
#include "Packages/com.loogasoft.loogagraphicspro/GlobalIllumination/ShaderLibrary/LoogaGiRayScene.hlsl"

// Keep in sync with LoogaGiSystem.LightData.
struct GiLight
{
    float3 position;
    float range;
    // The light color times pi, as an irradiance at 1 m.
    float3 color;
    float spotScale;
    float3 direction;
    float spotOffset;
};

// Keep in sync with LoogaGiSystem.MaximumLights.
#define GI_MAX_LIGHTS 256u
// The part of the light that goes through a leaf.
#define GI_LEAF_TRANSMISSION 0.5

RWStructuredBuffer<SphericalHarmonics::RGBL1> _PatchIrradiances;
RWStructuredBuffer<PatchUtil::PatchStatisticsSet> _PatchStatistics;
RWStructuredBuffer<PatchAllocationRequest> _PatchAllocationRequests;
RWStructuredBuffer<uint> _PatchAllocationRequestCount;
StructuredBuffer<uint> _CellPatchIndices;
StructuredBuffer<int3> _VolumeCascadeOffsets;
StructuredBuffer<GiLight> _GiLights;
UNIFIED_RT_DECLARE_ACCEL_STRUCT(_GiAccel);

uint _FrameIdx;
uint _VolumeSpatialResolution;
uint _VolumeCascadeCount;
float _VolumeVoxelMinSize;
float3 _VolumeTargetPos;
uint _GiLightCount;
float _GiRayLength;
float3 _GiSunDirection;
float3 _GiSunIrradiance;
// The strength of the light from materials that glow.
float _GiEmissionScale;
// The ambient light as Unity SH rows (L0 and L1), for hits outside the volume.
float4 _GiAmbientR;
float4 _GiAmbientG;
float4 _GiAmbientB;

UnifiedRT::Hit GiTrace(uint thread, uint local, UnifiedRT::RayTracingAccelStruct accel, float3 origin, float3 direction,
    float length, bool any)
{
    UnifiedRT::Ray ray;
    ray.origin = origin;
    ray.direction = direction;
    ray.tMin = 0.0;
    ray.tMax = length;
    const uint flags = UnifiedRT::kRayFlagForceOpaque |
        (any ? UnifiedRT::kRayFlagAcceptFirstHitAndEndSearch : UnifiedRT::kRayFlagNone);
    return UnifiedRT::TraceRayInline(thread, local, accel, 0xFFu, ray, flags);
}

// A ray origin away from the surface. The far part of the world needs a larger offset than the near part.
float3 GiOrigin(float3 position, float3 normal)
{
    const float3 size = abs(position - _VolumeTargetPos);
    return position + normal * (0.01 + 0.0005 * max(size.x, max(size.y, size.z)));
}

// The part of an irradiance that a surface sends back to the ray. A leaf also passes light from its other side.
float GiFacing(GiSurface surface, float3 toLight)
{
    const float facing = dot(surface.normal, toLight);
    return facing > 0.0 ? facing : (surface.leaf ? -facing * GI_LEAF_TRANSMISSION : 0.0);
}

float3 GiSunLight(uint thread, uint local, UnifiedRT::RayTracingAccelStruct accel, GiSurface surface)
{
    const float facing = GiFacing(surface, _GiSunDirection);
    float3 light = 0.0;
    if (facing > 0.0 && any(_GiSunIrradiance > 0.0))
    {
        const float side = dot(surface.normal, _GiSunDirection) >= 0.0 ? 1.0 : -1.0;
        const float3 origin = GiOrigin(surface.position, surface.normal * side);
        if (!GiTrace(thread, local, accel, origin, _GiSunDirection, _GiRayLength, true).IsValid())
        {
            light = _GiSunIrradiance * facing;
        }
    }
    return light;
}

// The irradiance from one light, without a shadow.
float3 GiLightAt(GiLight light, GiSurface surface, out float3 toLight, out float distance)
{
    const float3 offset = light.position - surface.position;
    const float squared = max(dot(offset, offset), 0.0001);
    distance = sqrt(squared);
    toLight = offset / distance;
    const float ratio = squared / max(light.range * light.range, 0.0001);
    const float window = saturate(1.0 - ratio * ratio);
    const float spot = saturate(dot(light.direction, -toLight) * light.spotScale + light.spotOffset);
    return light.color * (window * window * spot * spot * GiFacing(surface, toLight) / max(squared, 0.01));
}

// One light for each hit. A light with more effect at the hit has a larger chance, so one shadow ray is sufficient.
float3 GiPlacedLights(uint thread, uint local, UnifiedRT::RayTracingAccelStruct accel, GiSurface surface, float random)
{
    float weightSum = 0.0;
    float chosenWeight = 0.0;
    float3 chosen = 0.0;
    float3 chosenDirection = float3(0.0, 1.0, 0.0);
    float chosenDistance = 0.0;
    const uint count = min(_GiLightCount, GI_MAX_LIGHTS);
    for (uint index = 0; index < count; index++)
    {
        float3 toLight;
        float distance;
        const float3 irradiance = GiLightAt(_GiLights[index], surface, toLight, distance);
        const float weight = Luminance(irradiance);
        if (weight <= 0.0)
            continue;

        weightSum += weight;
        const float chance = weight / weightSum;
        if (random < chance)
        {
            random /= chance;
            chosen = irradiance;
            chosenWeight = weight;
            chosenDirection = toLight;
            chosenDistance = distance;
        }
        else
        {
            random = (random - chance) / max(1.0 - chance, 1e-6);
        }
    }

    float3 light = 0.0;
    if (chosenWeight > 0.0)
    {
        const float side = dot(surface.normal, chosenDirection) >= 0.0 ? 1.0 : -1.0;
        const float3 origin = GiOrigin(surface.position, surface.normal * side);
        // The light source can be inside its lamp mesh, so the shadow ray stops before it.
        const float length = max(chosenDistance - 0.25, 0.01);
        if (!GiTrace(thread, local, accel, origin, chosenDirection, length, true).IsValid())
        {
            light = chosen * (weightSum / chosenWeight);
        }
    }
    return light;
}

PatchUtil::VolumeParamSet GiVolume()
{
    PatchUtil::VolumeParamSet volume;
    volume.spatialResolution = _VolumeSpatialResolution;
    volume.voxelMinSize = _VolumeVoxelMinSize;
    volume.targetPos = _VolumeTargetPos;
    volume.cascadeOffsets = _VolumeCascadeOffsets;
    volume.cascadeCount = _VolumeCascadeCount;
    volume.patchWarping = true;
    return volume;
}

// The stored light at a hit (the later bounces). A hit without a patch asks for one, so the next frames have the light of
// surfaces that the camera does not see.
float3 GiStoredLight(GiSurface surface, PatchUtil::VolumeParamSet volume, bool mayRequest)
{
    float3 light = 0.0;
    const PatchUtil::PatchIndexLookupResult result =
        PatchUtil::LookupPatchIndex(volume, _CellPatchIndices, surface.position, surface.normal);
    UNITY_BRANCH
    if (PatchUtil::HasValidPatchIndex(result))
    {
        const uint patch = PatchUtil::GetPatchIndex(result);
        light = max(0.0, SphericalHarmonics::Eval(_PatchIrradiances[patch], surface.normal));
        PatchUtil::PatchRequestState state = _PatchStatistics[patch].requestState;
        if (mayRequest && PatchUtil::GetRank(state) == 1u)
        {
            PatchUtil::SetHeartbeat(state, _FrameIdx);
            _PatchStatistics[patch].requestState = state;
        }
    }
    else if (result.patchIdxOrCode == PatchUtil::patchIndexLookupCodeOutsideVolume)
    {
        const float4 normal = float4(surface.normal, 1.0);
        light = max(0.0, float3(dot(_GiAmbientR, normal), dot(_GiAmbientG, normal), dot(_GiAmbientB, normal))) * PI;
    }
    else if (mayRequest)
    {
        uint request;
        InterlockedAdd(_PatchAllocationRequestCount[0], 1u, request);
        if (request < PatchAllocationRequestMax)
        {
            PatchAllocationRequest item;
            item.position = surface.position;
            item.normal = surface.normal;
            _PatchAllocationRequests[request] = item;
        }
    }
    return light;
}

// The light that a surface sends back along the ray. random: 0 to 1, for the choice of the lamp.
float3 GiHitRadiance(uint thread, uint local, UnifiedRT::RayTracingAccelStruct accel, GiSurface surface,
    PatchUtil::VolumeParamSet volume, bool mayRequest, float random)
{
    float3 light = GiSunLight(thread, local, accel, surface);
    if (_GiLightCount != 0u)
        light += GiPlacedLights(thread, local, accel, surface, random);
    light += GiStoredLight(surface, volume, mayRequest);
    return light * surface.albedo * INV_PI + surface.emission * _GiEmissionScale;
}

#endif
