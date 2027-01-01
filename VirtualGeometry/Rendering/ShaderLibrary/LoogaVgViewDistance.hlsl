#ifndef LOOGA_VG_VIEW_DISTANCE_INCLUDED
#define LOOGA_VG_VIEW_DISTANCE_INCLUDED

// Looga virtual geometry: the view and shadow distance of single instances (VgScene.ViewDistance.cs). Ranges have their own rules
// (LoogaVgPlantFade.hlsl).

// Instance flag: every camera is past the view or shadow distance, so the instance is not in the shadow pages
// (VgScene.ShadowFarFlag).
#define VG_SHADOW_FAR 1024u
// Instance flag: the shadow distance is shorter than the view distance (VgScene.ShadowDistanceFlag).
#define VG_SHADOW_DISTANCE 2048u

// The view distance of an instance in meters, 0 for no limit (VgScene.PackViewDistance).
float VgInstanceViewDistance(uint flags)
{
    uint code = flags >> 21;
    return code == 0u ? 0.0 : exp2((float)(code - 1u) / 128.0);
}

#endif
