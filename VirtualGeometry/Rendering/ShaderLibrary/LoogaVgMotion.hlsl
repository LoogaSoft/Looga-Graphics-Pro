#ifndef LOOGA_VG_MOTION_INCLUDED
#define LOOGA_VG_MOTION_INCLUDED

// Looga virtual geometry: the motion vectors of wind instances, as Unreal Nanite writes velocity for moving materials. The
// wind turns are functions of the time, so LoogaVgWind.compute evaluates each bone also at the time of the last frame of
// the camera (_VgWindMotion). A pixel takes the bone of one corner of its triangle (or of its voxel brick) and goes back from its
// visible position: no corner positions are decoded. Include the URP Core.hlsl and LoogaVgData.hlsl first, and declare
// ByteAddressBuffer _VgVisible.

#include "Packages/com.loogasoft.loogagraphicspro/VirtualGeometry/Rendering/ShaderLibrary/LoogaVgPlantFade.hlsl"

// The push and swing angles at the time of the last frame: for each palette entry of the wind instances, and for each
// phase slice entry of the ranges at strength 1.
StructuredBuffer<float2> _VgWindPreviousTurns;
StructuredBuffer<float2> _VgWindPreviousSlices;

// The wind values of an instance at the time of the last frame.
struct VgWindPrevious
{
    // The wind strength of a range slot (a wind instance has it in its turns).
    float strength;
    // The interaction offset. A range slot has no place for it: it takes the offset of this frame.
    float2 interaction;
};

// The instance flags only (VgLoadInstance reads the matrices too).
uint VgInstanceFlags(uint slot)
{
    uint flags;
    [branch]
    if (slot >= VG_RANGE_BASE)
    {
        flags = _VgRanges[VgRangeRow(slot)].z;
    }
    else
    {
        flags = _VgInstanceRows[slot * VG_INSTANCE_ROWS + 6u].z;
    }
    return flags;
}

VgWindPrevious VgWindLoadPrevious(VgWindCluster w, uint instanceSlot)
{
    VgWindPrevious previous;
    [branch]
    if (w.slices)
    {
        uint rangeRow = VgRangeRow(instanceSlot);
        uint local = instanceSlot - VG_RANGE_BASE - _VgRanges[rangeRow + 1u].w;
        // State row 1 z: the strength at the time of the last frame (VgWindRangeStates).
        previous.strength = _VgWindRangeStates[(VgRangeWind(rangeRow).y + local) * VG_WIND_STATE_ROWS + 1u].z;
        previous.interaction = w.interaction;
    }
    else
    {
        previous.strength = 0.0;
        // Header row 0 zw (VgWindPalette).
        previous.interaction = _VgWindPalette[w.paletteRow - VG_WIND_HEADER_ENTRIES * VG_WIND_ENTRY_ROWS].zw;
    }
    return previous;
}

// The push and swing angles of a bone at the time of the last frame.
float2 VgWindPreviousTurn(VgWindCluster w, VgWindPrevious previous, uint bone)
{
    float2 turn;
    [branch]
    if (w.slices)
    {
        turn = lerp(_VgWindPreviousSlices[w.sliceRow + bone], _VgWindPreviousSlices[w.nextSliceRow + bone], w.blend) *
            previous.strength;
    }
    else
    {
        turn = _VgWindPreviousTurns[w.paletteRow / VG_WIND_ENTRY_ROWS + bone];
    }
    return turn;
}

// The position before the turn of a joint (VegetationSkeletonTurn backward). along: the share of the turn.
float3 VgWindUnturn(VegetationSkeletonJoint joint, float along, float3 wind, float3 across, float3 position)
{
    float3 offset = position - joint.pivot;
    [branch]
    if (joint.root)
    {
        float height = max(dot(offset, joint.axis), 0.0);
        float3 rest = offset - (wind * joint.push + across * joint.swing) * height * along;
        offset = rest * (length(offset) / max(length(rest), 0.0001));
    }
    else
    {
        float s, c;
        sincos(-joint.swing * along, s, c);
        offset = VegetationRotate(offset, joint.side, s, c);
        sincos(-joint.push * along, s, c);
        offset = VegetationRotate(offset, joint.turn, s, c);
    }
    return joint.pivot + offset;
}

// The object space way from a position of this frame, moved by the wind, to its position in the last frame. It goes back over the
// bone chain of the position, root first, then adds the change of each turn from the bone up to the root.
float3 VgWindMove(VgWindCluster w, VgWindPrevious previous, uint bone, float3 position)
{
    VegetationSkeletonJoint joints[4];
    float2 changes[4];
    float3 turned[4];
    float shares[4];
    uint count = 0u;
    uint current = bone;
    // At most four levels, as VgWindDeformAt.
    [unroll]
    for (uint level = 0u; level < 4u; level++)
    {
        joints[level] = (VegetationSkeletonJoint)0;
        changes[level] = 0.0;
        turned[level] = 0.0;
        shares[level] = 0.0;
        [branch]
        if (count == level && current != VG_WIND_NO_BONE)
        {
            uint parent;
            VegetationSkeletonJoint joint = VgWindJoint(w, current, parent);
            joints[level] = joint;
            changes[level] = VgWindPreviousTurn(w, previous, current) - float2(joint.push, joint.swing);
            count = level + 1u;
            current = joint.root || parent >= current ? VG_WIND_NO_BONE : parent;
        }
    }

    float weight = saturate((position.y - w.windBase) / max(abs(w.windHeight), 0.001));
    weight *= weight;
    float3 place = position;
    place.xz -= w.interaction * weight;
    [unroll]
    for (int back = 3; back >= 0; back--)
    {
        [branch]
        if ((uint)back < count)
        {
            turned[back] = place;
            shares[back] = VegetationSkeletonAlong(joints[back], place, w.power);
            place = VgWindUnturn(joints[back], shares[back], w.wind, w.across, place);
        }
    }

    float3 move = 0.0;
    [unroll]
    for (uint step = 0u; step < 4u; step++)
    {
        [branch]
        if (step < count)
        {
            float3 offset = turned[step] - joints[step].pivot;
            float share = shares[step];
            [branch]
            if (joints[step].root)
            {
                // The shear keeps the distance from the pivot: only the part across the offset counts.
                float3 shift = (w.wind * changes[step].x + w.across * changes[step].y) *
                    (max(dot(offset, joints[step].axis), 0.0) * share);
                float3 outward = offset / max(length(offset), 0.0001);
                move += shift - outward * dot(outward, shift);
            }
            else
            {
                // The angles are small: the turn of this frame moves the way so far, the change of the turn adds its arc.
                float3 turn = (joints[step].turn * joints[step].push + joints[step].side * joints[step].swing) * share;
                float3 change = (joints[step].turn * changes[step].x + joints[step].side * changes[step].y) * share;
                move += cross(turn, move) + cross(change, offset);
            }
        }
    }
    if (w.anchor > 0.0) move *= smoothstep(0.0, w.anchor, place.y);
    move.xz += (previous.interaction - w.interaction) * weight;
    return move;
}

// The motion vector from two clip positions without jitter, as CalcNdcMotionVectorFromCsPositions of URP. That function reads
// unity_MotionVectorsParams of the drawn renderer, which a full-screen draw does not set.
float2 VgMotionVector(float4 current, float4 previous)
{
    float2 motion = (current.xy / current.w - previous.xy / previous.w) * 0.5;
#if UNITY_UV_STARTS_AT_TOP
    motion.y = -motion.y;
#endif
    return motion;
}

// The motion vector of a pixel of a wind instance that moves. False for every other pixel: it keeps the camera motion that URP
// wrote. pixel: SV_POSITION.xy.
bool VgLoadMotion(float2 pixel, out float depth, out float2 motion)
{
    depth = 0.0;
    motion = 0.0;
    uint2 visibility = VgLoadVisibility((uint2)pixel);
    bool found = false;
    [branch]
    if (visibility.x != 0u)
    {
        bool brick = VgIsBrickId(visibility.x);
        uint3 visible = _VgVisible.Load3(VgEntryAddress(brick ? VgBrickIdEntry(visibility.x) : (visibility.x >> 7) - 1u));
        // The third word of a brick entry is no assembly card.
        uint card = brick ? 0u : visible.z;
        [branch]
        if (card == 0u && (VgInstanceFlags(visible.x) & VG_WIND) != 0u)
        {
            VgInstanceRecord instance = VgLoadInstance(visible.x);
            // The size of Grow for a triangle, as in the visibility raster (bricks keep the full size).
            if (!brick) VgApplyPlantGrow(instance, visible.x);
            VgWindCluster w = VgWindLoadCluster(instance, visible.x, visible.y, 0u, true);
            [branch]
            if (w.active)
            {
                VgClusterRecord cluster = VgLoadCluster(visible.y);
                uint local;
                [branch]
                if (brick)
                {
                    local = VgLoadBrick(cluster, VgBrickIdBrick(visibility.x)).firstRank;
                }
                else
                {
                    local = VgClusterTriangle(cluster, visibility.x & 127u).x;
                }
                uint bone = VgWindBone(w, cluster, local);
                [branch]
                if (bone != VG_WIND_NO_BONE)
                {
                    depth = asfloat(visibility.y);
                    float2 ndc = float2(pixel.x / _ScaledScreenParams.x * 2.0 - 1.0, 1.0 - pixel.y / _ScaledScreenParams.y * 2.0);
                    float4 world = mul(UNITY_MATRIX_I_VP, float4(ndc, depth, 1.0));
                    world /= world.w;
                    float3 positionOS = mul(instance.worldToObject, world).xyz;
                    float3 move = VgWindMove(w, VgWindLoadPrevious(w, visible.x), bone, positionOS);
                    float4 before = float4(world.xyz + mul((float3x3)instance.objectToWorld, move), 1.0);
                    motion = VgMotionVector(mul(_NonJitteredViewProjMatrix, world),
                        mul(_PrevViewProjMatrix, before));
                    found = true;
                }
            }
        }
    }
    return found;
}

#endif
