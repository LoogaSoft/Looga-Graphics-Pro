#ifndef LOOGA_VG_SHADOW_POSE_INCLUDED
#define LOOGA_VG_SHADOW_POSE_INCLUDED

// Looga virtual geometry: the pose in which a wind instance casts its shadow (VgWind.RestShadows). Include after
// LoogaVgData.hlsl.
// Near the camera a tree casts in the pose of its leaves, and its shadow draws each frame. Past the shadow pose distance it
// casts in its rest pose, so the shadow stays in the cached pages. Between the two the pose goes from one to the other. The
// leaves sway at every distance: each pixel takes the shadow at the place where it is in the shadow pose
// (VgShadowPoseOffset), so the leaves and the shadow of their tree always match.

// xyz: the camera of the wind palette, w: the shadow pose distance in meters (0: off, every instance casts as it draws).
// Set per camera by VgWind.Record.
float4 _VgWindShadowPose;
// The distance in meters within which the shadow of a range slot moves, when it is shorter than the wind distance of the
// ranges (0: the shadow moves as far as the plant). Set per camera by VgWind.Record.
float _VgWindPlantShadowDistance;
// How far the shadows of all plants are on the way to the rest pose while the camera moves fast (VgShadowHold): 0 the pose
// of the leaves, 1 the rest pose. Set per camera by VgWind.Record.
float _VgWindShadowHeld;

// The part of the distance in which the shadow goes from the pose of the leaves to the rest pose.
#define VG_SHADOW_POSE_FADE_SHARE 0.3

// The share of the wind motion in the shadow pose: 1 the pose of the leaves, 0 the rest pose. Only an instance of the shadow
// dynamic set moves (VgWind.UpdateDynamic takes the same distance, from the pivot). The slots of a range have their own
// distance (VgWindShadowFade).
float VgShadowPoseShare(VgInstanceRecord instance, uint instanceSlot)
{
    if ((instance.flags & VG_WIND) == 0u) return 1.0;

    float motion = 1.0 - _VgWindShadowHeld;
    if (_VgWindShadowPose.w <= 0.0 || instanceSlot >= VG_RANGE_BASE) return motion;
    if ((instance.flags & VG_WIND_DYNAMIC) == 0u) return 0.0;

    float3 pivot = float3(instance.objectToWorld._m03, instance.objectToWorld._m13, instance.objectToWorld._m23);
    float end = _VgWindShadowPose.w;
    return motion * saturate((end - distance(pivot, _VgWindShadowPose.xyz)) / (end * VG_SHADOW_POSE_FADE_SHARE));
}

// Places a voxel brick in the shadow pose (VgWindPlaceBrick with a share of the move). wind: inactive for a share of 0.
void VgShadowPlaceBrick(VgWindCluster wind, VgClusterRecord cluster, VgBrick brick, float share, inout VgInstanceRecord instance)
{
    float4x4 move;
    [branch]
    if (VgWindBrickMove(wind, cluster, brick, move))
    {
        float4x4 rest = float4x4(1.0, 0.0, 0.0, 0.0, 0.0, 1.0, 0.0, 0.0, 0.0, 0.0, 1.0, 0.0, 0.0, 0.0, 0.0, 1.0);
        // The turns are small: the inverse of a rigid move is close enough for the ray through the brick.
        VgApplyBrickMove(share >= 1.0 ? move : rest + (move - rest) * share, instance);
    }
}

#if defined(LOOGA_VG_RESOLVE_INCLUDED)
// The share of the wind motion in the shadow of a range slot. The casters scale the wind strength of the slot by the same
// value (VgWindShadowFade), and VgShadowPoseShare gives them the part of the hold.
float VgRangeShadowPoseShare(VgInstanceRecord instance)
{
    float motion = 1.0 - _VgWindShadowHeld;
    if (_VgWindPlantShadowDistance <= 0.0) return motion;

    float3 pivot = float3(instance.objectToWorld._m03, instance.objectToWorld._m13, instance.objectToWorld._m23);
    float end = _VgWindPlantShadowDistance;
    return motion * saturate((end - distance(pivot, _VgWindShadowPose.xyz)) / (end * VG_SHADOW_POSE_FADE_SHARE));
}

// The way from a resolved pixel to its place in the shadow pose, in world meters.
float3 VgShadowPoseOffset(VgResolvePixel p)
{
    float3 offset = 0.0;
    float share = p.instanceSlot >= VG_RANGE_BASE ? VgRangeShadowPoseShare(p.instance) :
        VgShadowPoseShare(p.instance, p.instanceSlot);
    [branch]
    if (share < 1.0 && VgWindReach(p.instance.flags, p.instanceSlot) > 0.0)
    {
        [branch]
        if (VgResolveIsBrick(p))
        {
            // The matrices of the pixel hold the move of its brick.
            float3 restOS = mul(p.instance.worldToObject, float4(p.positionWS, 1.0)).xyz;
            offset = mul(VgLoadInstance(p.instanceSlot).objectToWorld, float4(restOS, 1.0)).xyz - p.positionWS;
        }
        else
        {
            float3 restOS = VgLoadPositionOS(p, p.locals.x) * p.weights.x + VgLoadPositionOS(p, p.locals.y) * p.weights.y +
                VgLoadPositionOS(p, p.locals.z) * p.weights.z;
            float3 movedOS = p.cornerOS0 * p.weights.x + p.cornerOS1 * p.weights.y + p.cornerOS2 * p.weights.z;
            offset = mul((float3x3)p.instance.objectToWorld, restOS - movedOS);
        }
        offset *= 1.0 - share;
    }
    return offset;
}
#endif

#endif
