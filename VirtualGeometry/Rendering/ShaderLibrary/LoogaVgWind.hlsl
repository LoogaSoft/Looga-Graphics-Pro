#ifndef LOOGA_VG_WIND_INCLUDED
#define LOOGA_VG_WIND_INCLUDED

// Looga virtual geometry: skeleton wind on virtual geometry (WIND_VG_PLAN.md, after Unreal Nanite skinning).
// LoogaVgData.hlsl includes this file. The materials of a wind instance (VG_WIND) carry a Looga wind skeleton
// (_LOOGA_WIND_SKELETON). Each vertex keeps its skeleton element in UV channel 1 (an index channel,
// VgMeshRule.GetBuildSettings): its bone. Each frame, before the rasters of a camera, LoogaVgWind.compute writes a bone
// palette for the wind instances that move (VgWind): the turn of each bone at this time (VegetationSkeletonJointAt, the
// function of the mesh wind shader, with the wind field of the instance). A position site loads the vertex bone and
// turns the vertex by each bone of its chain up to the root, with the vertex's own share of each turn, as the mesh wind
// shader does (VegetationSkeletonTurn): the same motion, from palette loads instead of the wind field and the trigonometry
// of each level. A bone level of detail drops the bones deeper than a cut level: their vertices start at their ancestor
// at the cut (VgWind, the 1 pixel rule).
#include "Packages/com.loogasoft.loogagraphicspro/Shaders/Foliage/VegetationSkeletonJoint.hlsl"

// The instance flag of a wind instance (VgScene.WindFlag).
#define VG_WIND 128u
// The instance flag of a wind instance in the shadow dynamic set (VgScene.WindDynamicFlag, VgWind.UpdateDynamic).
#define VG_WIND_DYNAMIC 256u
// A range that moves between the cached and the dynamic shadow casters (VgScene.ShadowBothFlag): the cached fills and the
// dynamic views both draw it, so it casts while the cached pages refill.
#define VG_SHADOW_BOTH 512u
// Rows of one palette entry (one bone): row 0 the turn axis and push angle, row 1 the side axis and swing angle. The
// first VG_WIND_HEADER_ENTRIES entries of an instance are its header: row 0 the interaction offset (xy, object space
// xz), row 1 the wind direction and row 2 the cross-wind direction (object space).
#define VG_WIND_ENTRY_ROWS 2u
#define VG_WIND_HEADER_ENTRIES 2u
// Rows of one bone of the rest skeleton: row 0 the pivot and the element length, row 1 the unit axis and the parent
// bone, row 2 the level, the phase and 1 for a root.
#define VG_WIND_REST_ROWS 3u
// Rows of one wind mesh (VgWind.MeshRows): row 0 (uint) the first map entry, the grid width and height and the bone
// count; row 1 (uint) the first rest bone and the bone counts at the cut levels 0 to 2; rows 2 to 6 (float) the material
// values _WindSkeletonAngle, _WindSkeletonFrequency, _WindSkeletonParams, _WindParams and (_WindDirection.xy,
// _WindTime, _InteractionParams.x); row 7 (float) the reach of the levels 0 to 3.
#define VG_WIND_MESH_ROWS 8u
#define VG_WIND_NO_BONE 0xFFFFu
#define VG_WIND_INACTIVE 0xFFFFFFFFu

// One entry for each instance slot: x the palette entry of its header (VG_WIND_INACTIVE: rest pose this frame), y the
// wind mesh, z the cut level (0 to 3), w (float) the largest move of a vertex this frame in object space meters (the
// bounds growth of VgWindReach). The palette pass writes it for the wind instances.
// Range wind (VgWind ranges, stage F 8c): the instances of a moving range share phase-slice palettes. For each wind mesh
// of a range, VG_WIND_SLICES slices hold the push and swing angle of each bone at strength 1, with the instance phase of
// the slice (slice q: q x VG_WIND_SLICE_STEP), slice-major. The slices cover three turns of the phase: the wave terms
// (phase x 1.73 and x 1.37, VegetationSkeletonJointAt) are almost periodic over three turns, so the blend from the last
// slice back to slice 0 stays close to the mesh motion. Each slot of a moving range has VG_WIND_STATE_ROWS state
// rows: row 0 the object space wind direction (xz), the wind strength and the slice coordinate (0 to VG_WIND_SLICES);
// row 1 the interaction offset (xy, object space xz) and (w, uint) the cut level, VG_WIND_INACTIVE for the rest pose.
#define VG_WIND_SLICES 48u
#define VG_WIND_SLICE_STEP (6.283185 / 16.0)
#define VG_WIND_STATE_ROWS 2u
#if defined(VG_WIND_WRITE)
RWStructuredBuffer<uint4> _VgWindInstances;
RWStructuredBuffer<float4> _VgWindPalette;
RWStructuredBuffer<float4> _VgWindRangeStates;
RWStructuredBuffer<float2> _VgWindSlices;
#else
StructuredBuffer<uint4> _VgWindInstances;
StructuredBuffer<float4> _VgWindPalette;
StructuredBuffer<float4> _VgWindRangeStates;
StructuredBuffer<float2> _VgWindSlices;
#endif
StructuredBuffer<uint4> _VgWindMeshes;
// For each skeleton element of a wind mesh: x bits 0 to 15 the bone of the element, bits 16 to 31 the bone at cut 2;
// y bits 0 to 15 the bone at cut 1, bits 16 to 31 the bone at cut 0 (VG_WIND_NO_BONE: the mesh does not use it).
StructuredBuffer<uint2> _VgWindMaps;
StructuredBuffer<float4> _VgWindRest;

// The bounds growth of a wind instance this frame, in object space meters: the culling grows the instance and cluster
// spheres and boxes by it, so moved vertices are not culled with their rest bounds (as Nanite's skinned cluster bounds,
// conservative: one value for the whole instance). 0 for an instance without wind and a rest pose instance. flags: the
// instance flags. instanceSlot: the instance slot (not a part record).
// The wind row of a range (row 4 of its entry, VgScene.SetRangeWind): x the wind mesh, y the state entry of its first
// slot (VG_WIND_STATE_ROWS rows for each slot; VG_WIND_INACTIVE: the range is at rest), z (float) the largest move of a
// vertex at the strongest wind in object space meters (the bounds growth), w the first slice entry of its wind mesh.
uint4 VgRangeWind(uint rangeRow)
{
    return _VgRanges[rangeRow + 4u];
}

float VgWindReach(uint flags, uint instanceSlot)
{
    // One exit (FXC X4000 with an early return): only wind instances load their state.
    float reach = 0.0;
    [branch]
    if ((flags & VG_WIND) != 0u)
    {
        [branch]
        if (instanceSlot >= VG_RANGE_BASE)
        {
            // A range slot: the growth of its moving range, one value for all slots.
            reach = asfloat(VgRangeWind(VgRangeRow(instanceSlot)).z);
        }
        else
        {
            uint4 state = _VgWindInstances[instanceSlot];
            reach = state.x == VG_WIND_INACTIVE ? 0.0 : asfloat(state.w);
        }
    }
    return reach;
}

// The wind of one cluster of an instance: what each vertex needs, found once for the cluster.
struct VgWindCluster
{
    bool active;
    // The first palette row of bone 0 of the instance.
    uint paletteRow;
    uint cut;
    uint mapStart;
    uint2 grid;
    uint mapCount;
    uint restStart;
    float bendShare;
    float power;
    float anchor;
    float windHeight;
    float windBase;
    float2 interaction;
    float3 wind;
    float3 across;
    VgAttributeLayout layout;
    // A range slot: the bones take the blend of two phase slices (sliceRow, nextSliceRow: the entries of bone 0) times
    // the strength, and the axes from the wind of the slot.
    bool slices;
    uint sliceRow;
    uint nextSliceRow;
    float blend;
    float strength;
};

// The values of a wind mesh that every vertex of a cluster needs. findLayout: false for a caller that reads UV1 itself
// (VgWindDeformAt); then layout stays empty.
void VgWindLoadMesh(inout VgWindCluster w, VgInstanceRecord instance, uint clusterId, uint windMesh, bool findLayout)
{
    uint meshRow = windMesh * VG_WIND_MESH_ROWS;
    uint4 row0 = _VgWindMeshes[meshRow];
    uint4 row1 = _VgWindMeshes[meshRow + 1u];
    float4 params = asfloat(_VgWindMeshes[meshRow + 4u]);
    float4 windParams = asfloat(_VgWindMeshes[meshRow + 5u]);
    if (findLayout)
    {
        VgMeshEntry mesh = VgLoadMesh(instance.mesh);
        w.layout = VgFindAttribute(instance.mesh, mesh, clusterId - mesh.clusterStart / VG_CLUSTER_WORDS,
            VG_CHANNEL_UV1);
        w.active = w.layout.found;
    }
    else
    {
        uint row = instance.mesh * VG_MESH_ENTRY_ROWS;
        uint channels = VgMeshChannels(_VgMeshTableRows[row + 5u], _VgMeshTableRows[row + 6u],
            min(_VgMeshTableRows[row + 3u].w & 0xFFu, VG_MAX_FIELDS));
        w.active = (channels & VG_CHANNEL_BIT(VG_CHANNEL_UV1)) != 0u;
    }
    w.mapStart = row0.x;
    w.grid = max(row0.yz, 1u);
    w.mapCount = row0.y * row0.z;
    w.restStart = row1.x;
    w.bendShare = params.x;
    w.power = params.z;
    w.anchor = params.w;
    w.windHeight = windParams.z;
    w.windBase = windParams.w;
}

// The wind of a cluster of an instance. Inactive for an instance without wind, a rest pose instance this frame and an
// assembly part (card != 0: wind meshes draw as plain meshes).
VgWindCluster VgWindLoadCluster(VgInstanceRecord instance, uint instanceSlot, uint clusterId, uint card,
    bool findLayout)
{
    VgWindCluster w = (VgWindCluster)0;
    [branch]
    if ((instance.flags & VG_WIND) != 0u && card == 0u)
    {
        [branch]
        if (instanceSlot >= VG_RANGE_BASE)
        {
            // A slot of a moving range: its state rows (VgWindRangeStates) and the slices of its wind mesh.
            uint rangeRow = VgRangeRow(instanceSlot);
            uint4 range = VgRangeWind(rangeRow);
            uint local = instanceSlot - VG_RANGE_BASE - _VgRanges[rangeRow + 1u].w;
            [branch]
            if (range.y != VG_WIND_INACTIVE)
            {
                uint stateRow = (range.y + local) * VG_WIND_STATE_ROWS;
                float4 state0 = _VgWindRangeStates[stateRow];
                float4 state1 = _VgWindRangeStates[stateRow + 1u];
                uint cut = asuint(state1.w);
                [branch]
                if (cut != VG_WIND_INACTIVE)
                {
                    VgWindLoadMesh(w, instance, clusterId, range.x, findLayout);
                    uint bones = _VgWindMeshes[range.x * VG_WIND_MESH_ROWS].w;
                    uint slice = min((uint)max(state0.w, 0.0), VG_WIND_SLICES - 1u);
                    w.slices = true;
                    w.blend = saturate(state0.w - (float)slice);
                    w.sliceRow = range.w + slice * bones;
                    w.nextSliceRow = range.w + ((slice + 1u) % VG_WIND_SLICES) * bones;
                    w.strength = state0.z;
                    w.cut = min(cut, 3u);
                    w.interaction = state1.xy;
                    w.wind = float3(state0.x, 0.0, state0.y);
                    w.across = float3(-state0.y, 0.0, state0.x);
                }
            }
        }
        else
        {
            uint4 state = _VgWindInstances[instanceSlot];
            [branch]
            if (state.x != VG_WIND_INACTIVE)
            {
                VgWindLoadMesh(w, instance, clusterId, state.y, findLayout);
                uint header = state.x * VG_WIND_ENTRY_ROWS;
                w.paletteRow = header + VG_WIND_HEADER_ENTRIES * VG_WIND_ENTRY_ROWS;
                w.cut = min(state.z, 3u);
                w.interaction = _VgWindPalette[header].xy;
                w.wind = _VgWindPalette[header + 1u].xyz;
                w.across = _VgWindPalette[header + 2u].xyz;
            }
        }
    }
    return w;
}

VgWindCluster VgWindLoadCluster(VgInstanceRecord instance, uint instanceSlot, uint clusterId, uint card)
{
    return VgWindLoadCluster(instance, instanceSlot, clusterId, card, true);
}

// The bone of a vertex at the cut of the instance from its UV1, or VG_WIND_NO_BONE.
uint VgWindBoneAt(VgWindCluster w, float2 uv)
{
    uint2 cell = (uint2)clamp(floor(float2(uv.x, 1.0 - uv.y) * (float2)w.grid), 0.0, (float2)(w.grid - 1u));
    uint element = cell.x + cell.y * w.grid.x;
    if (element >= w.mapCount) return VG_WIND_NO_BONE;

    uint2 map = _VgWindMaps[w.mapStart + element];
    return w.cut >= 3u ? map.x & 0xFFFFu : w.cut == 2u ? map.x >> 16 : w.cut == 1u ? map.y & 0xFFFFu : map.y >> 16;
}

// The bone of a cluster vertex (or voxel rank).
uint VgWindBone(VgWindCluster w, VgClusterRecord cluster, uint local)
{
    return VgWindBoneAt(w, VgReadAttribute(cluster, w.layout, local).xy);
}

// The joint of a bone: its rest pivot and axis with the turn of its palette entry, and its parent bone (itself for a
// root).
VegetationSkeletonJoint VgWindJoint(VgWindCluster w, uint bone, out uint parent)
{
    uint rest = (w.restStart + bone) * VG_WIND_REST_ROWS;
    float4 pivot = _VgWindRest[rest];
    float4 axis = _VgWindRest[rest + 1u];
    float4 info = _VgWindRest[rest + 2u];
    parent = (uint)axis.w;
    VegetationSkeletonJoint joint;
    joint.pivot = pivot.xyz;
    joint.axis = axis.xyz;
    joint.bendLength = pivot.w * w.bendShare;
    joint.root = info.z > 0.5;
    [branch]
    if (w.slices)
    {
        // Push and swing are linear in the strength and do not depend on the wind direction
        // (VegetationSkeletonJointAt): the slice blend times the strength, and the axes from the wind of the slot.
        float2 motion = lerp(_VgWindSlices[w.sliceRow + bone], _VgWindSlices[w.nextSliceRow + bone], w.blend) *
            w.strength;
        joint.push = motion.x;
        joint.swing = motion.y;
        VegetationSkeletonAxes(axis.xyz, w.wind, w.across, joint.turn, joint.side);
    }
    else
    {
        uint row = w.paletteRow + bone * VG_WIND_ENTRY_ROWS;
        float4 turn = _VgWindPalette[row];
        float4 side = _VgWindPalette[row + 1u];
        joint.turn = turn.xyz;
        joint.push = turn.w;
        joint.side = side.xyz;
        joint.swing = side.w;
    }
    return joint;
}

// The end of the move of a vertex after the bone turns: the anchor fade from the rest pose and the interaction offset.
void VgWindFinish(VgWindCluster w, float3 restPosition, float3 restNormal, inout float3 position, inout float3 normal)
{
    // Anchor: the skeleton motion fades in from the ground (object space y = 0) up to the anchor height.
    if (w.anchor > 0.0)
    {
        float anchor = smoothstep(0.0, w.anchor, restPosition.y);
        position = lerp(restPosition, position, anchor);
        normal = normalize(lerp(restNormal, normal, anchor));
    }
    float weight = saturate((position.y - w.windBase) / max(abs(w.windHeight), 0.001));
    position.xz += w.interaction * weight * weight;
}

// Moves the rest object-space position and normal of a cluster vertex with the bone palette of its instance, as the
// mesh wind shader moves the vertex (VegetationSkeletonBendAtTime): the turn of each bone from the vertex's bone up to the
// root, the anchor fade and the interaction offset. No change without wind.
// uv1: the UV1 of the vertex. Only for an active wind cluster.
void VgWindDeformAt(VgWindCluster w, float2 uv1, inout float3 position, inout float3 normal)
{
    uint bone = VgWindBoneAt(w, uv1);
    [branch]
    if (bone != VG_WIND_NO_BONE)
    {
        float3 restPosition = position;
        float3 restNormal = normal;
        float3 tangent = 0.0;
        // At most four levels, as the mesh shader. The fixed count stops a broken parent chain.
        [unroll]
        for (uint level = 0u; level < 4u; level++)
        {
            uint parent;
            VegetationSkeletonJoint joint = VgWindJoint(w, bone, parent);
            VegetationSkeletonTurn(joint, VegetationSkeletonAlong(joint, position, w.power), w.wind, w.across,
                position, normal, tangent);
            if (joint.root || parent >= bone) break;
            bone = parent;
        }
        VgWindFinish(w, restPosition, restNormal, position, normal);
    }
}

// The three corners of a triangle (the resolve), with the result of VgWindDeformAt for each corner. When the three
// corners take the same bone (most triangles of a cut, which are about one pixel), one walk of the bone chain loads each
// joint one time for all three corners (Kubera World 2026-12-19: -0.36 ms of the resolve at 4K). Each corner keeps its own
// turn, so the corners stay at the positions of the rasters. uvA to uvC: the UV1 of the corners.
void VgWindDeformTriangle(VgWindCluster w, float2 uvA, float2 uvB, float2 uvC, inout float3 positionA,
    inout float3 positionB, inout float3 positionC, inout float3 normalA, inout float3 normalB, inout float3 normalC)
{
    uint bone = VgWindBoneAt(w, uvA);
    [branch]
    if (bone != VgWindBoneAt(w, uvB) || bone != VgWindBoneAt(w, uvC) || bone == VG_WIND_NO_BONE)
    {
        VgWindDeformAt(w, uvA, positionA, normalA);
        VgWindDeformAt(w, uvB, positionB, normalB);
        VgWindDeformAt(w, uvC, positionC, normalC);
        return;
    }
    float3 restA = positionA;
    float3 restB = positionB;
    float3 restC = positionC;
    float3 restNormalA = normalA;
    float3 restNormalB = normalB;
    float3 restNormalC = normalC;
    float3 tangentA = 0.0;
    float3 tangentB = 0.0;
    float3 tangentC = 0.0;
    [unroll]
    for (uint level = 0u; level < 4u; level++)
    {
        uint parent;
        VegetationSkeletonJoint joint = VgWindJoint(w, bone, parent);
        VegetationSkeletonTurn(joint, VegetationSkeletonAlong(joint, positionA, w.power), w.wind, w.across, positionA,
            normalA, tangentA);
        VegetationSkeletonTurn(joint, VegetationSkeletonAlong(joint, positionB, w.power), w.wind, w.across, positionB,
            normalB, tangentB);
        VegetationSkeletonTurn(joint, VegetationSkeletonAlong(joint, positionC, w.power), w.wind, w.across, positionC,
            normalC, tangentC);
        if (joint.root || parent >= bone) break;
        bone = parent;
    }
    VgWindFinish(w, restA, restNormalA, positionA, normalA);
    VgWindFinish(w, restB, restNormalB, positionB, normalB);
    VgWindFinish(w, restC, restNormalC, positionC, normalC);
}

void VgWindDeform(VgWindCluster w, VgClusterRecord cluster, uint local, inout float3 position, inout float3 normal)
{
    [branch]
    if (w.active)
    {
        VgWindDeformAt(w, VgReadAttribute(cluster, w.layout, local).xy, position, normal);
    }
}

float3 VgWindPosition(VgWindCluster w, VgClusterRecord cluster, uint local, float3 position)
{
    float3 normal = 0.0;
    VgWindDeform(w, cluster, local, position, normal);
    return position;
}

// The rigid transform (3 x 4, object space) of a joint turn with a share, as a rotation around the pivot. The root
// turns here too: a brick moves rigidly.
float3x4 VgWindTurnTransform(VegetationSkeletonJoint joint, float along)
{
    float3 x = float3(1.0, 0.0, 0.0);
    float3 y = float3(0.0, 1.0, 0.0);
    float3 z = float3(0.0, 0.0, 1.0);
    float s, c;
    sincos(joint.push * along, s, c);
    x = VegetationRotate(x, joint.turn, s, c);
    y = VegetationRotate(y, joint.turn, s, c);
    z = VegetationRotate(z, joint.turn, s, c);
    sincos(joint.swing * along, s, c);
    x = VegetationRotate(x, joint.side, s, c);
    y = VegetationRotate(y, joint.side, s, c);
    z = VegetationRotate(z, joint.side, s, c);
    float3 t = joint.pivot - (x * joint.pivot.x + y * joint.pivot.y + z * joint.pivot.z);
    return float3x4(x.x, y.x, z.x, t.x, x.y, y.y, z.y, t.y, x.z, y.z, z.z, t.z);
}

// The centre of a voxel brick in object space: the point that the wind turns of the brick are taken at.
float3 VgBrickMoveCenter(VgClusterRecord cluster, VgBrick brick)
{
    return brick.origin + (float)VG_BRICK_SIZE * 0.5 * VgVoxelEdge(cluster);
}

// The rotation of a rigid transform as a unit quaternion with w >= 0.
float4 VgQuaternionFromRotation(float3x3 m)
{
    float4 q;
    float trace = m._m00 + m._m11 + m._m22;
    if (trace > 0.0)
    {
        float s = sqrt(trace + 1.0) * 2.0;
        q = float4((m._m21 - m._m12) / s, (m._m02 - m._m20) / s, (m._m10 - m._m01) / s, 0.25 * s);
    }
    else if (m._m00 > m._m11 && m._m00 > m._m22)
    {
        float s = sqrt(1.0 + m._m00 - m._m11 - m._m22) * 2.0;
        q = float4(0.25 * s, (m._m01 + m._m10) / s, (m._m02 + m._m20) / s, (m._m21 - m._m12) / s);
    }
    else if (m._m11 > m._m22)
    {
        float s = sqrt(1.0 + m._m11 - m._m00 - m._m22) * 2.0;
        q = float4((m._m01 + m._m10) / s, 0.25 * s, (m._m12 + m._m21) / s, (m._m02 - m._m20) / s);
    }
    else
    {
        float s = sqrt(1.0 + m._m22 - m._m00 - m._m11) * 2.0;
        q = float4((m._m02 + m._m20) / s, (m._m12 + m._m21) / s, 0.25 * s, (m._m10 - m._m01) / s);
    }
    q = normalize(q);
    return q.w < 0.0 ? -q : q;
}

float3x3 VgRotationFromQuaternion(float4 q)
{
    float3 q2 = q.xyz * 2.0;
    float xx = q.x * q2.x;
    float yy = q.y * q2.y;
    float zz = q.z * q2.z;
    float xy = q.x * q2.y;
    float xz = q.x * q2.z;
    float yz = q.y * q2.z;
    float wx = q.w * q2.x;
    float wy = q.w * q2.y;
    float wz = q.w * q2.z;
    return float3x3(1.0 - (yy + zz), xy - wz, xz + wy, xy + wz, 1.0 - (xx + zz), yz - wx, xz - wy, yz + wx,
        1.0 - (xx + yy));
}

// The packed move of a brick (16 bytes, VG_BRICK_PLACE_BYTES): x, y = the rotation quaternion (four signed 16-bit values),
// z, w = the shift of the brick centre (three 21-bit values over +-VG_BRICK_SHIFT_RANGE metres), and bit 31 of w = the
// brick moves. The shift of the centre keeps the rounding small where the voxels are: the rotation rounds by about 5e-5
// about the centre (0.03 mm at the corner of a 1.2 m brick), the shift by 0.03 mm.
#define VG_BRICK_SHIFT_RANGE 64.0
#define VG_BRICK_SHIFT_STEPS 2097151.0

// True when a packed move moves its brick (VgPackBrickMove).
bool VgBrickMoves(uint4 packed)
{
    return (packed.w >> 31) != 0u;
}

uint4 VgPackBrickMove(float4x4 move, float3 center)
{
    float4 q = VgQuaternionFromRotation((float3x3)move);
    uint4 code = (uint4)round(saturate(q * 0.5 + 0.5) * 65535.0);
    float3 shift = mul(move, float4(center, 1.0)).xyz - center;
    uint3 steps = (uint3)round(saturate(shift / (2.0 * VG_BRICK_SHIFT_RANGE) + 0.5) * VG_BRICK_SHIFT_STEPS);
    return uint4(code.x | (code.y << 16), code.z | (code.w << 16), steps.x | (steps.y << 21),
        (steps.y >> 11) | (steps.z << 10) | (1u << 31));
}

// The rigid transform of a packed move (the identity when the brick does not move).
float4x4 VgUnpackBrickMove(uint4 packed, float3 center)
{
    float4 move0 = float4(1.0, 0.0, 0.0, 0.0);
    float4 move1 = float4(0.0, 1.0, 0.0, 0.0);
    float4 move2 = float4(0.0, 0.0, 1.0, 0.0);
    [branch]
    if (VgBrickMoves(packed))
    {
        uint4 code = uint4(packed.x & 0xFFFFu, packed.x >> 16, packed.y & 0xFFFFu, packed.y >> 16);
        float3x3 rotation = VgRotationFromQuaternion(normalize((float4)code / 65535.0 * 2.0 - 1.0));
        uint3 steps = uint3(packed.z & 0x1FFFFFu, (packed.z >> 21) | ((packed.w & 0x3FFu) << 11),
            (packed.w >> 10) & 0x1FFFFFu);
        float3 shift = ((float3)steps / VG_BRICK_SHIFT_STEPS - 0.5) * (2.0 * VG_BRICK_SHIFT_RANGE);
        float3 offset = center + shift - mul(rotation, center);
        move0 = float4(rotation[0], offset.x);
        move1 = float4(rotation[1], offset.y);
        move2 = float4(rotation[2], offset.z);
    }
    return float4x4(move0, move1, move2, float4(0.0, 0.0, 0.0, 1.0));
}

// The rigid transform (object space) of a voxel brick of a wind instance: the brick moves rigidly with the bone of its
// first voxel (as Unreal Nanite, one bone per brick): the turns of its chain taken at the moving brick centre (exact
// there). False when the brick does not move: then move is the identity. The shadows place their bricks from it.
bool VgWindBrickMove(VgWindCluster w, VgClusterRecord cluster, VgBrick brick, out float4x4 move)
{
    move = float4x4(1.0, 0.0, 0.0, 0.0, 0.0, 1.0, 0.0, 0.0, 0.0, 0.0, 1.0, 0.0, 0.0, 0.0, 0.0, 1.0);
    bool moved = false;
    [branch]
    if (w.active)
    {
        uint bone = VgWindBone(w, cluster, brick.firstRank);
        [branch]
        if (bone != VG_WIND_NO_BONE)
        {
            float3 moving = VgBrickMoveCenter(cluster, brick);
            [unroll]
            for (uint level = 0u; level < 4u; level++)
            {
                uint parent;
                VegetationSkeletonJoint joint = VgWindJoint(w, bone, parent);
                float3x4 turn = VgWindTurnTransform(joint, VegetationSkeletonAlong(joint, moving, w.power));
                moving = mul(turn, float4(moving, 1.0));
                move = mul(float4x4(turn, float4(0.0, 0.0, 0.0, 1.0)), move);
                if (joint.root || parent >= bone) break;
                bone = parent;
            }
            float weight = saturate((moving.y - w.windBase) / max(abs(w.windHeight), 0.001));
            move._m03 += w.interaction.x * weight * weight;
            move._m23 += w.interaction.y * weight * weight;
            moved = true;
        }
    }
    return moved;
}

// The packed move of a brick of a camera view (VgWindBrickMove, VgPackBrickMove). Every camera path places the brick from
// it, so the camera brick raster, the tile classification and the resolve agree to the bit (LoogaVgRaster.compute,
// VgPlacedBrickInstance). VgBrickMoves is false when the brick does not move.
uint4 VgWindBrickMovePacked(VgWindCluster w, VgClusterRecord cluster, VgBrick brick)
{
    float4x4 move;
    uint4 packed = uint4(0u, 0u, 0u, 0u);
    [branch]
    if (VgWindBrickMove(w, cluster, brick, move))
    {
        packed = VgPackBrickMove(move, VgBrickMoveCenter(cluster, brick));
    }
    return packed;
}

// Puts the rigid transform of a brick (VgWindBrickMove) into both matrices of an instance copy.
void VgApplyBrickMove(float4x4 move, inout VgInstanceRecord instance)
{
    // The inverse of a rigid transform: the transposed rotation and the turned back translation.
    float3x3 rotation = transpose((float3x3)move);
    float3 back = -mul(rotation, float3(move._m03, move._m13, move._m23));
    float4x4 inverse = float4x4(rotation[0], back.x, rotation[1], back.y, rotation[2], back.z, 0.0, 0.0, 0.0, 1.0);
    instance.objectToWorld = mul(instance.objectToWorld, move);
    instance.worldToObject = mul(inverse, instance.worldToObject);
}

// Places a voxel brick of a wind instance (VgWindBrickMove). The transform goes into both matrices of this instance copy,
// so the brick raster, its rectangle and the resolve voxel search all use it.
void VgWindPlaceBrick(VgWindCluster w, VgClusterRecord cluster, VgBrick brick, inout VgInstanceRecord instance)
{
    float4x4 move;
    [branch]
    if (VgWindBrickMove(w, cluster, brick, move))
    {
        VgApplyBrickMove(move, instance);
    }
}

// A copy of an instance record with a voxel brick placed by the wind (VgWindPlaceBrick). The other instances return it
// unchanged.
VgInstanceRecord VgWindBrickInstance(VgInstanceRecord instance, uint instanceSlot, uint clusterId,
    VgClusterRecord cluster, VgBrick brick)
{
    VgWindPlaceBrick(VgWindLoadCluster(instance, instanceSlot, clusterId, 0u), cluster, brick, instance);
    return instance;
}

// VgWindBrickInstance for a brick of a camera view: the brick placed from its packed move (VgWindBrickMovePacked).
VgInstanceRecord VgCameraBrickInstance(VgInstanceRecord instance, uint instanceSlot, uint clusterId,
    VgClusterRecord cluster, VgBrick brick)
{
    uint4 packed = VgWindBrickMovePacked(VgWindLoadCluster(instance, instanceSlot, clusterId, 0u), cluster, brick);
    [branch]
    if (VgBrickMoves(packed))
    {
        VgApplyBrickMove(VgUnpackBrickMove(packed, VgBrickMoveCenter(cluster, brick)), instance);
    }
    return instance;
}

// The brick placements of the camera brick raster (VgView.BrickPlaces.cs, LoogaVgRaster.compute): the raster places each
// brick of a wind instance once (VgWindBrickMovePacked), and the classification and the resolve read the packed move
// instead of placing the brick again for each pixel. Bytes: a header (word 0 = the bricks that the frame asked for), then
// VG_BRICK_PLACE_BYTES for each brick (VgPackBrickMove). _VgBrickPlaceBase holds the first brick of the voxel cluster
// for each entry of the visible lists, or VG_NO_BRICK_PLACES. _VgBrickPlacesOn = 0: no placements this frame.
#define VG_BRICK_PLACE_HEADER_BYTES 16u
#define VG_BRICK_PLACE_BYTES 16u
#define VG_NO_BRICK_PLACES 0xFFFFFFFFu
ByteAddressBuffer _VgBrickPlaces;
ByteAddressBuffer _VgBrickPlaceBase;
uint _VgBrickPlacesOn;

// VgWindBrickInstance for a brick pixel of a camera view: entry = VgBrickIdEntry, brickIndex = VgBrickIdBrick. It reads the
// transform of the brick raster when there is one.
VgInstanceRecord VgPlacedBrickInstance(VgInstanceRecord instance, uint instanceSlot, uint clusterId,
    VgClusterRecord cluster, VgBrick brick, uint entry, uint brickIndex)
{
    uint first = VG_NO_BRICK_PLACES;
    [branch]
    if (_VgBrickPlacesOn != 0u)
    {
        first = _VgBrickPlaceBase.Load(entry * 4u);
    }
    [branch]
    if (first != VG_NO_BRICK_PLACES)
    {
        uint4 packed = _VgBrickPlaces.Load4(VG_BRICK_PLACE_HEADER_BYTES + (first + brickIndex) * VG_BRICK_PLACE_BYTES);
        [branch]
        if (VgBrickMoves(packed))
        {
            VgApplyBrickMove(VgUnpackBrickMove(packed, VgBrickMoveCenter(cluster, brick)), instance);
        }
    }
    else
    {
        instance = VgCameraBrickInstance(instance, instanceSlot, clusterId, cluster, brick);
    }
    return instance;
}

#endif
