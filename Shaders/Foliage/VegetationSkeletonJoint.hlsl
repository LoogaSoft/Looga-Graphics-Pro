#ifndef LOOGA_VEGETATION_SKELETON_JOINT_INCLUDED
#define LOOGA_VEGETATION_SKELETON_JOINT_INCLUDED
// One element of a Looga wind skeleton at one time (VegetationDeformation.hlsl, _LOOGA_WIND_SKELETON). The mesh vertex
// shader and the virtual geometry bone palette (LoogaVgWind.compute, LoogaVgWind.hlsl) use the same functions, so both
// paths move the same. The functions read no material property: the caller gives the material values.

// Rotates v around the unit axis k by the angle of sine s and cosine c (Rodrigues).
float3 VegetationRotate(float3 v, float3 k, float s, float c)
{
    return v * c + cross(k, v) * s + k * dot(k, v) * (1 - c);
}

// The turn of one element: around its pivot, push around the turn axis (toward the wind) and swing around the side
// axis (across the wind). The root element shears instead of turning its positions.
struct VegetationSkeletonJoint
{
    float3 pivot;
    float3 axis;
    // The length over which the turn grows from the pivot (element length x bend length share).
    float bendLength;
    bool root;
    float3 turn;
    float push;
    float3 side;
    float swing;
};

// The turn and side axes of an element: the turn moves the element tip toward the wind. An element along the wind
// droops around the cross axis. axis: the unit rest axis. wind, across: the object space wind and cross-wind directions.
void VegetationSkeletonAxes(float3 axis, float3 wind, float3 across, out float3 turnAxis, out float3 sideAxis)
{
    float3 turn = cross(axis, wind);
    float turnLength = length(turn);
    turnAxis = turnLength > 0.05 ? turn / turnLength : cross(float3(0, 1, 0), wind);
    float3 side = cross(axis, across);
    float sideLength = length(side);
    sideAxis = sideLength > 0.05 ? side / sideLength : cross(float3(0, 1, 0), across);
}

// The turn of an element at a time. pivot, axis and info are rows 0 to 2 of the skeleton texture (axis.w = the element
// length, info.x = the level, info.y = the phase). speed: _WindParams.y. instancePhase: from the pivot and the instance
// data. strength, lean, wind and across: the wind field at the pivot (object space wind and cross-wind directions).
// angles, frequency, params: _WindSkeletonAngle, _WindSkeletonFrequency, _WindSkeletonParams.
VegetationSkeletonJoint VegetationSkeletonJointAt(float4 pivot, float4 axis, float4 info, bool root, float time,
    float speed, float instancePhase, float strength, float lean, float3 wind, float3 across, float4 angles,
    float4 frequency, float4 params)
{
    VegetationSkeletonJoint joint;
    uint depth = min((uint)info.x, 3u);
    float angle = strength * angles[depth];
    float phase = time * speed * frequency[depth] + info.y * 6.283185 + instancePhase;
    float wave = sin(phase) * 0.7 + sin(phase * 1.73 + 1.1) * 0.3;
    // Mostly downwind with a small swing back, plus a smaller cross-wind sway.
    joint.push = angle * (lean + (1 - lean) * (0.35 + 0.65 * wave));
    joint.swing = angle * params.y * sin(phase * 1.37 + 2.3);
    VegetationSkeletonAxes(axis.xyz, wind, across, joint.turn, joint.side);
    joint.pivot = pivot.xyz;
    joint.axis = axis.xyz;
    joint.bendLength = axis.w * params.x;
    joint.root = root;
    return joint;
}

// The share of the turn at a position (0 at the pivot, 1 past the bend length), with the bend power.
float VegetationSkeletonAlong(VegetationSkeletonJoint joint, float3 position, float power)
{
    float along = saturate(dot(position - joint.pivot, joint.axis) / max(joint.bendLength, 0.01));
    return pow(along, max(power, 0.01));
}

// Turns a position, normal and tangent by the joint with a share of its turn (VegetationSkeletonAlong). The root
// element bends like a trunk: a shear that grows with the height along its axis, at a constant distance from its pivot,
// so roots that spread at the base stay on the ground.
void VegetationSkeletonTurn(VegetationSkeletonJoint joint, float along, float3 wind, float3 across,
    inout float3 position, inout float3 normal, inout float3 tangent)
{
    float3 offset = position - joint.pivot;
    if (joint.root)
    {
        float height = max(dot(offset, joint.axis), 0);
        float3 moved = offset + (wind * joint.push + across * joint.swing) * height * along;
        position = joint.pivot + moved * (length(offset) / max(length(moved), 0.0001));
    }
    float s, c;
    sincos(joint.push * along, s, c);
    if (!joint.root) position = joint.pivot + VegetationRotate(offset, joint.turn, s, c);
    normal = VegetationRotate(normal, joint.turn, s, c);
    tangent = VegetationRotate(tangent, joint.turn, s, c);
    sincos(joint.swing * along, s, c);
    if (!joint.root) position = joint.pivot + VegetationRotate(position - joint.pivot, joint.side, s, c);
    normal = VegetationRotate(normal, joint.side, s, c);
    tangent = VegetationRotate(tangent, joint.side, s, c);
}
#endif
