#ifndef LOOGA_VEGETATION_DEFORMATION_INCLUDED
#define LOOGA_VEGETATION_DEFORMATION_INCLUDED
// Wind, interaction and ground deformation for materials with the LoogaInstanceDeformation = Vegetation tag.
// Include it after the URP surface input. The including shader declares these material properties:
// _WindParams, _WindDirection, _WindTime, _BranchWind, _LeafWind, _VertexWindMask, _InteractionParams, _GroundParams
// and _LoogaInstanceData. InstancePrototype reads the same properties to extend the instance bounds.
// Looga Instancing owns the ground data contract because Looga Terrain publishes it.
#include "VegetationWindField.hlsl"
#include "VegetationInteraction.hlsl"
#include "Packages/com.loogasoft.loogagraphicspro/Instancing/ShaderLibrary/VegetationGround.hlsl"

#if defined(LOOGA_VEGETATION_WIND_NOISE)
// The gradient noise of the Shader Graph Gradient Noise node, so ported vendor wind keeps its pattern.
float2 VegetationGradientDirection(float2 p)
{
    p = p % 289;
    float x = (34 * p.x + 1) * p.x % 289 + p.y;
    x = (34 * x + 1) * x % 289;
    x = frac(x / 41) * 2 - 1;
    return normalize(float2(x - floor(x + 0.5), abs(x) - 0.5));
}

// Returns the noise at uv x scale, from approximately 0 to 1.
float VegetationGradientNoise(float2 uv, float scale)
{
    float2 p = uv * scale;
    float2 ip = floor(p);
    float2 fp = frac(p);
    float d00 = dot(VegetationGradientDirection(ip), fp);
    float d01 = dot(VegetationGradientDirection(ip + float2(0, 1)), fp - float2(0, 1));
    float d10 = dot(VegetationGradientDirection(ip + float2(1, 0)), fp - float2(1, 0));
    float d11 = dot(VegetationGradientDirection(ip + float2(1, 1)), fp - float2(1, 1));
    fp = fp * fp * fp * (fp * (fp * 6 - 15) + 10);
    return lerp(lerp(d00, d01, fp.y), lerp(d10, d11, fp.y), fp.x) + 0.5;
}
#endif

// Displacement stays within the sum of the three material amplitudes.
// With LOOGA_VEGETATION_WIND_NOISE, the input file declares _WindNoise: x share of the world noise sway, y noise
// scale (cells per meter), z scroll speed (meters per second), w bias. The noise sway replaces the wave and the gust
// fronts by that share. Each vertex then sways by the noise at its world position, so gusts ripple through the crown.
float2 VegetationBendAtTime(inout float3 position, float4 mask, float time, float3 pivot, bool previous = false)
{
    VegetationGroundConform(position, pivot, previous);
    float height = max(abs(_WindParams.z), 0.001);
    float h = (position.y - _WindParams.w) / height;
    float weight = saturate(h);
    float phase = dot(pivot.xz, float2(0.173, 0.317)) + time * _WindParams.y + _LoogaInstanceData.x * 6.283185;
    float wave = sin(phase) * 0.7 + sin(phase * 1.73 + 1.1) * 0.3;
    float2 direction = _WindDirection.xy / max(length(_WindDirection.xy), 0.001);
    float strength, lean, baseStrength;
    direction = VegetationField(direction, pivot, time, previous, strength, lean, baseStrength);
    float sway = lean + (1 - lean) * wave;
#if defined(LOOGA_VEGETATION_WIND_NOISE)
    float noiseShare = saturate(_WindNoise.x);
    if (noiseShare > 0)
    {
        float3 restWS = mul(previous ? UNITY_PREV_MATRIX_M : UNITY_MATRIX_M, float4(position, 1)).xyz;
        float noise = VegetationGradientNoise(restWS.xz + time * _WindNoise.z, _WindNoise.y) - _WindNoise.w;
        sway = lerp(sway, noise, noiseShare);
        strength = lerp(strength, baseStrength, noiseShare);
    }
#endif
    float3 weights = strength * lerp(float3(1, 1, 1), saturate(mask.rgb), saturate(_VertexWindMask));
    float trunk = _WindParams.x * sway * weights.r;
    float branchPhase = phase * _BranchWind.y + h * _BranchWind.z;
    // Leaf phase: vertex alpha, height (_LeafWind.z) and, with _LeafWind.w (waves per meter), the object space rest
    // position. A mesh without a per-leaf alpha phase needs the position phase, else the whole crown flutters as one.
    float leafPhase = phase * _LeafWind.y + mask.a * 6.283185 + h * _LeafWind.z +
        dot(position, float3(0.61, 0.37, 0.71)) * _LeafWind.w * 6.283185;
    float branch = _BranchWind.x * sin(branchPhase) * weights.g;
    float leaf = _LeafWind.x * sin(leafPhase) * weights.b;
    float2 crossDirection = float2(-direction.y, direction.x);
    float2 bend = direction * (trunk + branch) + crossDirection * leaf + VegetationInteraction(pivot, previous);
    position.xz += bend * weight * weight;
    float2 derivative = h > 0 && h < 1 ? bend * (2 * weight / height) : float2(0, 0);
    derivative += direction * (_BranchWind.x * cos(branchPhase) * _BranchWind.z * weights.g * weight * weight / height);
    derivative += crossDirection * (_LeafWind.x * cos(leafPhase) * _LeafWind.z * weights.b * weight * weight / height);
    return derivative;
}

float2 VegetationBend(inout float3 position, float4 mask)
{
    float time = _WindTime >= 0 ? _WindTime : _Time.y;
    return VegetationBendAtTime(position, mask, time, TransformObjectToWorld(float3(0, 0, 0)));
}

// Returns the bent object-space position for the current or the previous frame.
// Motion vector passes call it twice with the same vertex.
float3 VegetationDeform(float3 position, float4 mask, bool previous)
{
    float time = _WindTime >= 0 ? _WindTime : (previous ? _LastTimeParameters.x : _Time.y);
    float4x4 model = previous ? UNITY_PREV_MATRIX_M : UNITY_MATRIX_M;
    VegetationBendAtTime(position, mask, time, mul(model, float4(0, 0, 0, 1)).xyz, previous);
    return position;
}

#if defined(_LOOGA_WIND_SKELETON)
// Wind skeleton: trunk, branch and leaf cluster elements that turn around their own pivots (keyword
// _LOOGA_WIND_SKELETON). _WindSkeleton is a float texture with one column for each element:
//   row 0: pivot (object space, meters) and parent index. A root is its own parent.
//   row 1: unit axis from the pivot along the element, and the element length (meters).
//   row 2: level (0 root to 3) and phase (0 to 1).
// A vertex finds its element through UV channel 1, at a texel center of a grid of _WindSkeletonGrid.xy cells with
// the first row at v = 1. This is the Pivot Painter 2 rule after the Unity import flipped V.
// The input file declares _WindSkeletonGrid (grid width, grid height, element count, reach in meters),
// _WindSkeletonAngle (maximum angle of levels 0 to 3 in radians), _WindSkeletonFrequency (sway frequency of levels
// 0 to 3, as a multiple of the speed _WindParams.y) and _WindSkeletonParams (x bend length as a share of the element
// length, y cross-wind share, z bend power, w anchor height in object space meters: the motion fades in from the
// ground up to this height, so roots that reach the ground stay on it; 0 is no anchor).
TEXTURE2D(_WindSkeleton);

uint VegetationSkeletonElement(float2 uv)
{
    float2 grid = max(_WindSkeletonGrid.xy, 1);
    uint2 cell = (uint2)clamp(floor(float2(uv.x, 1 - uv.y) * grid), 0, grid - 1);
    return cell.x + cell.y * (uint)grid.x;
}

// Rotates v around the unit axis k by the angle of sine s and cosine c (Rodrigues).
float3 VegetationRotate(float3 v, float3 k, float s, float c)
{
    return v * c + cross(k, v) * s + k * dot(k, v) * (1 - c);
}

// Bends an object space position, normal and tangent with the wind skeleton. Each element turns around its pivot,
// from the vertex's element up to the root, so a branch carries its leaf clusters and the trunk carries everything.
// The turn grows along the element (bend length and power), so an element bends instead of turning as a rigid stick.
// The root element bends like a trunk: a shear that grows with the height along its axis, at a constant distance from
// its pivot. Roots that spread at the base then stay on the ground.
void VegetationSkeletonBendAtTime(inout float3 position, inout float3 normal, inout float3 tangent, float2 uv,
    float time, float3 pivotWS, bool previous)
{
    VegetationGroundConform(position, pivotWS, previous);
    float3 restPosition = position;
    float3 restNormal = normal;
    float3 restTangent = tangent;
    float2 flow = _WindDirection.xy / max(length(_WindDirection.xy), 0.001);
    float strength, lean, baseStrength;
    flow = VegetationField(flow, pivotWS, time, previous, strength, lean, baseStrength);
    float3 wind = float3(flow.x, 0, flow.y);
    float3 across = float3(-flow.y, 0, flow.x);
    float instancePhase = dot(pivotWS.xz, float2(0.173, 0.317)) + _LoogaInstanceData.x * 6.283185;
    uint count = min((uint)_WindSkeletonGrid.z, 4096u);
    uint element = VegetationSkeletonElement(uv);
    // At most four levels. The fixed count stops a broken parent chain.
    [unroll]
    for (uint level = 0; level < 4; level++)
    {
        if (element >= count) break;
        float4 pivot = LOAD_TEXTURE2D_LOD(_WindSkeleton, uint2(element, 0), 0);
        float4 axis = LOAD_TEXTURE2D_LOD(_WindSkeleton, uint2(element, 1), 0);
        float4 info = LOAD_TEXTURE2D_LOD(_WindSkeleton, uint2(element, 2), 0);
        uint depth = min((uint)info.x, 3u);
        float angle = strength * _WindSkeletonAngle[depth];
        float phase = time * _WindParams.y * _WindSkeletonFrequency[depth] + info.y * 6.283185 + instancePhase;
        float wave = sin(phase) * 0.7 + sin(phase * 1.73 + 1.1) * 0.3;
        // Mostly downwind with a small swing back, plus a smaller cross-wind sway.
        float push = angle * (lean + (1 - lean) * (0.35 + 0.65 * wave));
        float swing = angle * _WindSkeletonParams.y * sin(phase * 1.37 + 2.3);
        float along = saturate(dot(position - pivot.xyz, axis.xyz) / max(axis.w * _WindSkeletonParams.x, 0.01));
        along = pow(along, max(_WindSkeletonParams.z, 0.01));
        // The turn moves the element tip toward the wind. An element along the wind droops around the cross axis.
        float3 turn = cross(axis.xyz, wind);
        float turnLength = length(turn);
        turn = turnLength > 0.05 ? turn / turnLength : cross(float3(0, 1, 0), wind);
        float3 side = cross(axis.xyz, across);
        float sideLength = length(side);
        side = sideLength > 0.05 ? side / sideLength : cross(float3(0, 1, 0), across);
        float3 offset = position - pivot.xyz;
        uint parent = (uint)pivot.w;
        if (parent == element)
        {
            float height = max(dot(offset, axis.xyz), 0);
            float3 moved = offset + (wind * push + across * swing) * height * along;
            position = pivot.xyz + moved * (length(offset) / max(length(moved), 0.0001));
        }
        float s, c;
        sincos(push * along, s, c);
        if (parent != element) position = pivot.xyz + VegetationRotate(offset, turn, s, c);
        normal = VegetationRotate(normal, turn, s, c);
        tangent = VegetationRotate(tangent, turn, s, c);
        sincos(swing * along, s, c);
        if (parent != element) position = pivot.xyz + VegetationRotate(position - pivot.xyz, side, s, c);
        normal = VegetationRotate(normal, side, s, c);
        tangent = VegetationRotate(tangent, side, s, c);
        if (parent == element) break;
        element = parent;
    }
    // Anchor: the skeleton motion fades in from the ground (object space y = 0) up to the anchor height.
    if (_WindSkeletonParams.w > 0)
    {
        float anchor = smoothstep(0, _WindSkeletonParams.w, restPosition.y);
        position = lerp(restPosition, position, anchor);
        normal = normalize(lerp(restNormal, normal, anchor));
        tangent = normalize(lerp(restTangent, tangent, anchor));
    }
    float weight = saturate((position.y - _WindParams.w) / max(abs(_WindParams.z), 0.001));
    position.xz += VegetationInteraction(pivotWS, previous) * weight * weight;
}

// Returns the skeleton-bent object space position for the current or the previous frame.
float3 VegetationSkeletonDeform(float3 position, float2 uv, bool previous)
{
    float time = _WindTime >= 0 ? _WindTime : (previous ? _LastTimeParameters.x : _Time.y);
    float4x4 model = previous ? UNITY_PREV_MATRIX_M : UNITY_MATRIX_M;
    float3 normal = float3(0, 1, 0);
    float3 tangent = float3(1, 0, 0);
    VegetationSkeletonBendAtTime(position, normal, tangent, uv, time, mul(model, float4(0, 0, 0, 1)).xyz, previous);
    return position;
}

// Bends the position, normal and tangent of the current frame.
void VegetationSkeletonDeformFrame(inout float3 position, inout float3 normal, inout float3 tangent, float2 uv)
{
    float time = _WindTime >= 0 ? _WindTime : _Time.y;
    VegetationSkeletonBendAtTime(position, normal, tangent, uv, time, TransformObjectToWorld(float3(0, 0, 0)), false);
}
#endif

// Returns the gust front strength at the object pivot, from 0 to 1. The value is 0 without a wind field.
float VegetationPivotGust()
{
    float2 flow;
    return VegetationGust(TransformObjectToWorld(float3(0, 0, 0)), _WindTime >= 0 ? _WindTime : _Time.y, flow);
}

void VegetationNormal(inout float3 normal, float2 derivative)
{
    normal.y -= dot(normal.xz, derivative);
    normal = normalize(normal);
}

void VegetationTangent(inout float4 tangent, float2 derivative)
{
    tangent.xz += derivative * tangent.y;
    tangent.xyz = normalize(tangent.xyz);
}

// Brightens and glosses the upper part of the plant while a gust front bends it, like the light bands that pass over
// a meadow. The front is the same one that VegetationBend uses. Sheen: brightness, gloss and view dependence, each 0 to
// 1. With full view dependence, the sheen shows only where the plants bend away from the camera. Zero values and a
// missing wind field change nothing. Call it in the fragment stage after the instance ID setup.
void VegetationGustSheen(float3 positionWS, float4 sheen, inout SurfaceData surface)
{
    if (sheen.x <= 0 && sheen.y <= 0) return;
    float2 flow;
    float time = _WindTime >= 0 ? _WindTime : _Time.y;
    float gust = VegetationGust(TransformObjectToWorld(float3(0, 0, 0)), time, flow);
    if (gust <= 0) return;
    float2 away = positionWS.xz - GetCameraPositionWS().xz;
    float facing = saturate(dot(flow, away / max(length(away), 0.001)));
    float height = saturate((TransformWorldToObject(positionWS).y - _WindParams.w) / max(abs(_WindParams.z), 0.001));
    float amount = gust * lerp(1, facing, saturate(sheen.z)) * smoothstep(0.15, 0.9, height);
    surface.albedo = lerp(surface.albedo, min(1, surface.albedo * 1.8 + 0.04), amount * saturate(sheen.x));
    surface.smoothness = lerp(surface.smoothness, max(surface.smoothness, 0.6), amount * saturate(sheen.y));
}
#endif
