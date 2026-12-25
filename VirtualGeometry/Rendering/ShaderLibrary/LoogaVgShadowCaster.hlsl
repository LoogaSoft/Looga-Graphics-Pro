#ifndef LOOGA_VG_SHADOW_CASTER_INCLUDED
#define LOOGA_VG_SHADOW_CASTER_INCLUDED

// Looga virtual geometry: the caster position of the Looga Shadows views (VgShadowCaster). Include the URP Core.hlsl,
// LoogaVgData.hlsl, declare ByteAddressBuffer _VgVisible, then include this file. Looga Shadows sets the view, the
// caster bias (_ShadowBias), the light direction and the hardware depth bias.

#include "Packages/com.unity.render-pipelines.universal/ShaderLibrary/Shadows.hlsl"
#include "Packages/com.loogasoft.loogagraphicspro/VirtualGeometry/Rendering/ShaderLibrary/LoogaVgVisibility.hlsl"
#include "Packages/com.loogasoft.loogagraphicspro/VirtualGeometry/Rendering/ShaderLibrary/LoogaVgWindShadowFade.hlsl"
#include "Packages/com.loogasoft.loogagraphicspro/VirtualGeometry/Rendering/ShaderLibrary/LoogaVgShadowPose.hlsl"

float3 _LightDirection;

// The clip position of a caster corner. The bias is ApplyShadowBias of URP, except that by default a surface turned away
// from the light gets no normal inset (VgShadowNormalInset). With VG_SHADOW_ALONG_LIGHT the vertex moves along the light
// only: split normals on hard edges then keep the copies of an edge together.
// card: the record word + 1 of an assembly part cluster (its normals come from the card corners, or from a rigid part
// through its transform), else 0. positionOS: the rest position of the corner; wind: VgWindLoadCluster of the cluster
// (the bone palette moves the position and the normal).
float4 VgShadowCasterClip(VgInstanceRecord instance, VgClusterRecord cluster, uint clusterId, uint local,
    float3 positionOS, uint card, VgWindCluster wind, float poseShare)
{
    float3 restOS = positionOS;
    float3 lightDirectionWS = _LightDirection;
    float3 biased;
    bool alongLight = (instance.flags & VG_SHADOW_ALONG_LIGHT) != 0u;
    // The world normal as TransformObjectToWorldNormal gives it (inverse transpose, normalized). A mesh without normals
    // gets no normal inset.
    float3 normalOS = 0.0;
    [branch]
    if (!alongLight && card != 0u)
    {
        normalOS = VgPartNormalOS(card - 1u, clusterId, cluster, local);
    }
    else if (!alongLight)
    {
        VgMeshEntry mesh = VgLoadMesh(instance.mesh);
        uint clusterIndex = clusterId - mesh.clusterStart / VG_CLUSTER_WORDS;
        VgAttributeLayout layout = VgFindAttribute(instance.mesh, mesh, clusterIndex, VG_CHANNEL_NORMAL);
        normalOS = VgReadAttribute(cluster, layout, local).xyz;
    }
    [branch]
    if (poseShare > 0.0)
    {
        VgWindDeform(wind, cluster, local, positionOS, normalOS);
        // As VgShadowPoseOffset: a share of the way.
        if (poseShare < 1.0) positionOS = lerp(restOS, positionOS, poseShare);
    }
    float3 positionWS = mul(instance.objectToWorld, float4(positionOS, 1.0)).xyz;
    if (alongLight)
    {
        biased = positionWS + lightDirectionWS * (_ShadowBias.x + 0.5 * _ShadowBias.y);
    }
    else
    {
        float3 normalWS = SafeNormalize(mul(normalOS, (float3x3)instance.worldToObject));
        float inset = VgShadowNormalInset(instance.flags, dot(lightDirectionWS, normalWS), _ShadowBias.y);
        biased = positionWS + lightDirectionWS * _ShadowBias.x + normalWS * inset;
    }
    return ApplyShadowClamping(TransformWorldToHClip(biased));
}

// The clip position of a corner of a shadow caster draw: one draw instance for each cluster of the list _VgList, three
// vertices for each cluster triangle. fade: the shadow dissolve amount of the instance (VgShadowFadeAmount), set on the
// first corner of each triangle (the provoking vertex of a nointerpolation value), 1 on the others.
float4 VgShadowCasterCorner(uint vertexId, uint instanceId, out float fade)
{
    uint3 visible = _VgVisible.Load3(VgEntryAddress(VgListStart(_VgList) + instanceId));
    VgInstanceRecord instance = VgLoadInstance(visible.x);
    fade = vertexId % 3u == 0u ? VgShadowFadeAmount(instance, visible.x) : 1.0;
    VgClusterRecord cluster = VgLoadCluster(visible.y);
    VgApplyCard(instance, visible.z);
    uint clusterTriangle = vertexId / 3u;
    uint corner = vertexId % 3u;
    // A mirrored instance turns its triangles over: swap two corners to keep the front faces.
    if ((instance.flags & VG_MIRRORED) != 0u && corner != 0u)
    {
        corner = 3u - corner;
    }
    // Corners past the triangle count collapse onto one point (no area, nothing drawn).
    if (clusterTriangle >= cluster.triangleCount)
    {
        clusterTriangle = 0u;
        corner = 0u;
    }
    uint3 locals = VgClusterTriangle(cluster, clusterTriangle);
    // A two-sided caster casts with both faces (as a mesh shadow caster pass with Cull Off).
    corner = VgTwoSidedCorner(instance, cluster, locals, corner, float4(_LightDirection, 0.0));
    uint local = corner == 0u ? locals.x : corner == 1u ? locals.y : locals.z;
    VgWindCluster wind = VgWindLoadCluster(instance, visible.x, visible.y, visible.z);
    VgWindShadowFade(wind, instance, visible.x);
    return VgShadowCasterClip(instance, cluster, visible.y, local, VgClusterPosition(cluster, local), visible.z, wind,
        VgShadowPoseShare(instance, visible.x));
}

float4 VgShadowCasterCorner(uint vertexId, uint instanceId)
{
    float fade;
    return VgShadowCasterCorner(vertexId, instanceId, fade);
}

// The corner of a masked shadow caster draw (pass "VgShadowCasterMasked", rules in LoogaVgVisibility.hlsl).
VgMaskedCorner VgLoadMaskedShadowCorner(uint vertexId, uint instanceId)
{
    VgMaskedCorner c = VgLoadMaskedCornerWS(vertexId, instanceId, float4(_LightDirection, 0.0));
    // Masked lists hold rigid assembly parts (their normals come through the record), no card parts.
    c.positionCS = VgShadowCasterClip(c.instance, c.cluster, c.clusterId, c.local, c.restOS, c.card, c.wind,
        VgShadowPoseShare(c.instance, c.instanceSlot));
    return c;
}

#endif
