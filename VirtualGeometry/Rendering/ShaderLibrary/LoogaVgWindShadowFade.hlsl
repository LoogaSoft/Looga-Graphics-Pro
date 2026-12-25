#ifndef LOOGA_VG_WIND_SHADOW_FADE_INCLUDED
#define LOOGA_VG_WIND_SHADOW_FADE_INCLUDED

// Looga virtual geometry: the range wind of the shadow casters fades with distance. Include after LoogaVgData.hlsl.

// xyz: the camera of the shadow views, w: the wind shadow distance (VgWind.ShadowDistance; 0: no fade). Set per camera by
// VgShadowCaster.PrepareShadowViews.
float4 _VgWindShadowFade;

// The part of the wind shadow distance in which the shadow of a range slot goes from its full motion to its rest pose.
#define VG_WIND_SHADOW_FADE_SHARE 0.3

// A range joins and leaves the shadow dynamic set as a whole, by its bounds (VgWind.UpdateRanges). In the cached pages its
// instances keep the rest pose, in the dynamic pages they move. The motion of each slot's shadow fades with the distance of
// the slot from the camera and stops at the wind shadow distance, so all slots of a range are at rest when the range
// joins or leaves the set: the cached and the dynamic shadow are the same, and no group of shadows jumps.
void VgWindShadowFade(inout VgWindCluster w, VgInstanceRecord instance, uint instanceSlot)
{
    if (instanceSlot < VG_RANGE_BASE || !w.slices || _VgWindShadowFade.w <= 0.0) return;

    float3 position = float3(instance.objectToWorld[0].w, instance.objectToWorld[1].w, instance.objectToWorld[2].w);
    float fadeWidth = _VgWindShadowFade.w * VG_WIND_SHADOW_FADE_SHARE;
    float fade = 1.0 - saturate((distance(position, _VgWindShadowFade.xyz) - (_VgWindShadowFade.w - fadeWidth)) / fadeWidth);
    // Push and swing are linear in the strength (LoogaVgWind.hlsl): strength 0 is the rest pose.
    w.strength *= fade;
    w.interaction *= fade;
}

#endif
