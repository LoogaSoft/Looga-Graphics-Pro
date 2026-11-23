#ifndef LOOGA_VG_SHADOW_CASTER_INCLUDED
#define LOOGA_VG_SHADOW_CASTER_INCLUDED

// Looga virtual geometry: the caster position of the Looga Shadows views (VgShadowCaster). Include the URP Core.hlsl,
// LoogaVgData.hlsl, declare ByteAddressBuffer _VgVisible, then include this file. Looga Shadows sets the view, the
// caster bias (_ShadowBias), the light direction and the hardware depth bias.

#include "Packages/com.unity.render-pipelines.universal/ShaderLibrary/Shadows.hlsl"
#include "Packages/com.loogasoft.loogagraphicspro/VirtualGeometry/Rendering/ShaderLibrary/LoogaVgVisibility.hlsl"

float3 _LightDirection;

// The clip position of a caster corner. The bias is ApplyShadowBias of URP, except that a surface turned away from the
// light gets no normal inset (NdotL already darkens it). With VG_SHADOW_ALONG_LIGHT the vertex moves along the light
// only: split normals on hard edges then keep the copies of an edge together.
float4 VgShadowCasterClip(VgInstanceRecord instance, VgClusterRecord cluster, uint clusterId, uint local,
    float3 positionWS)
{
    float3 lightDirectionWS = _LightDirection;
    float3 biased;
    if ((instance.flags & VG_SHADOW_ALONG_LIGHT) != 0u)
    {
        biased = positionWS + lightDirectionWS * (_ShadowBias.x + 0.5 * _ShadowBias.y);
    }
    else
    {
        // The world normal as TransformObjectToWorldNormal gives it (inverse transpose, normalized). A mesh without
        // normals gets no normal inset.
        VgMeshEntry mesh = VgLoadMesh(instance.mesh);
        uint clusterIndex = clusterId - mesh.clusterStart / VG_CLUSTER_WORDS;
        VgAttributeLayout layout = VgFindAttribute(instance.mesh, mesh, clusterIndex, VG_CHANNEL_NORMAL);
        float3 normalOS = VgReadAttribute(cluster, layout, local).xyz;
        float3 normalWS = SafeNormalize(mul(normalOS, (float3x3)instance.worldToObject));
        float facing = dot(lightDirectionWS, normalWS);
        float inset = facing > 0.0 ? (1.0 - facing) * _ShadowBias.y : 0.0;
        biased = positionWS + lightDirectionWS * _ShadowBias.x + normalWS * inset;
    }
    return ApplyShadowClamping(TransformWorldToHClip(biased));
}

// The corner of a masked shadow caster draw (pass "VgShadowCasterMasked", rules in LoogaVgVisibility.hlsl).
VgMaskedCorner VgLoadMaskedShadowCorner(uint vertexId, uint instanceId)
{
    VgMaskedCorner c = VgLoadMaskedCornerWS(vertexId, instanceId);
    c.positionCS = VgShadowCasterClip(c.instance, c.cluster, c.clusterId, c.local, c.positionWS);
    return c;
}

#endif
