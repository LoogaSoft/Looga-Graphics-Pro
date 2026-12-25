#ifndef LOOGA_VG_PLANT_FADE_INCLUDED
#define LOOGA_VG_PLANT_FADE_INCLUDED

// Looga virtual geometry: the plant fade of the range slots in camera views (VgCameraRenderer.PlantFade). Include after
// LoogaVgData.hlsl.
//
// The camera view rules of a range (VgRangeView, the rules of the Looga Instancing mesh path) thin the slots with
// distance by a stable fraction of each slot. Without a fade a slot appears and goes in one frame. The fade amount of a
// slot rises from 0 to 1 while the drawn share of the density passes its fraction, over VG_PLANT_FADE_WIDTH of the share:
// a slot fades in over about 10 m of camera distance. A few more slots draw than without a fade (those that are still
// fading in). Dissolve: a fading slot draws a part of its pixels (screen dither, which the
// temporal filter turns into a smooth fade). Grow: a fading slot scales about its origin.
//
// Shadow views (VgCameraRenderer.PlantShadowFade) use these rules from the camera of the views, as instance culling and
// dithered fades also apply to the shadow depth in Unreal. Edge (default): every slot casts, and the shadows end slot by
// slot over the view fade band at the shadow distance of the range (VgRangeView.ShadowDistance, else the view distance),
// not by whole ranges. Full: the shadows also thin with the plants. A fading slot leaves out a part of its shadow texels
// (a dither fixed in time: the cached shadow pages keep it). These ranges cast only into the finer shadow levels
// (LoogaVgCull.compute VgCullRanges), so the CPU refills only those pages under the ranges whose fade changes while the
// camera moves (VgScene.UpdatePlantShadowFade). Stored fade (VgCameraRenderer.StoredPlantShadowFade): a range holds the
// camera position of its fade (VgShadowFadeCamera), so its fading slots stay in the cached pages until the CPU moves it.

// xyz: the camera of the view, w: the mode (0 off, 1 dissolve, 2 grow). Shadow views do not read it.
float4 _VgPlantFade;
// x: the frame index of the dither, y: the smallest scale of Grow.
float4 _VgPlantFadeParameters;
// Shadow views: xyz the camera of the views, w the mode: 0 every slot of a casting range casts, 1 the shadows end slot by
// slot with a fade (VG_PLANT_SHADOW_EDGE), 2 they also thin with the plants (VG_PLANT_SHADOW_FULL).
float4 _VgPlantShadowFade;

#define VG_PLANT_FADE_OFF 0u
#define VG_PLANT_FADE_DISSOLVE 1u
#define VG_PLANT_FADE_GROW 2u
#define VG_PLANT_FADE_WIDTH 0.08
// The view kinds of VgRangeSlotRule.
#define VG_PLANT_CAMERA 0u
#define VG_PLANT_SHADOW_EDGE 1u
#define VG_PLANT_SHADOW_FULL 2u

uint VgPlantFadeMode()
{
    return (uint)(_VgPlantFade.w + 0.5);
}

uint VgPlantShadowMode()
{
    return (uint)(_VgPlantShadowFade.w + 0.5);
}

// The fade amount of a range slot for a camera at camera: 0 culled, 1 fully drawn. center, radius: the world sphere of
// the slot. mode VG_PLANT_FADE_OFF gives 0 or 1 (the rules without a fade). kind: VG_PLANT_CAMERA, or a shadow view
// whose slots end at the shadow distance of the range (else the view distance) over the view fade band (a quarter of
// that distance without one); VG_PLANT_SHADOW_EDGE keeps the thinned slots. Instance slots and ranges without camera
// rules: 1.
float VgRangeSlotRule(uint slot, float3 center, float radius, float3 camera, uint mode, uint kind)
{
    if (slot < VG_RANGE_BASE) return 1.0;

    uint row = VgRangeRow(slot);
    float4 view = asfloat(_VgRanges[row + 5u]);
    if (view.x <= 0.0) return 1.0;

    uint4 store = _VgRanges[row + 1u];
    float fraction = (float)(_VgStoreSlots[store.z + slot - VG_RANGE_BASE - store.w].y & 0x00FFFFFFu) / 16777216.0;
    // x: the density, y: the shadow distance (0: none).
    float2 rules = asfloat(_VgRanges[row + 6u].xy);
    float density = rules.x;
    float range = distance(center, camera);
    float edge = max(0.0, range - radius);
    if (range - radius > view.x) return 0.0;

    // The share of the density that draws at this distance: the thinning start (view.z) to the view distance falls to
    // the far density (view.w), and the view fade band (view.y) falls to zero.
    float share = 1.0;
    if (kind != VG_PLANT_SHADOW_EDGE)
    {
        if (view.z > 0.0)
        {
            float falloff = saturate((range - view.z) / max(view.x - view.z, 0.001));
            share = lerp(1.0, view.w, falloff);
        }
        if (view.y > 0.0)
        {
            share = min(share, saturate((view.x - edge) / view.y));
        }
    }
    if (kind != VG_PLANT_CAMERA)
    {
        float end = rules.y > 0.0 ? min(rules.y, view.x) : view.x;
        if (edge > end) return 0.0;
        float band = view.y > 0.0 ? min(view.y, end) : 0.25 * end;
        share = min(share, saturate((end - edge) / band));
    }
    if (fraction >= density) return 0.0;
    if (mode == VG_PLANT_FADE_OFF) return fraction < density * share ? 1.0 : 0.0;

    // The fraction of the slot within the density (0 to 1) against the share: a slot is whole while the share is above
    // its fraction by VG_PLANT_FADE_WIDTH, so every slot is whole where the thinning has not started (share 1).
    float position = fraction / max(density, 0.000001);
    return saturate((share * (1.0 + VG_PLANT_FADE_WIDTH) - position) / VG_PLANT_FADE_WIDTH);
}

// The fade amount of a range slot in a camera view.
float VgRangeSlotAmount(uint slot, float3 center, float radius, float3 camera)
{
    return VgRangeSlotRule(slot, center, radius, camera, VgPlantFadeMode(), VG_PLANT_CAMERA);
}

// The kind of a range with a stored shadow fade (row 6 w bits 16 to 31, VgScene.SplitStoredFade).
#define VG_SPLIT_KIND_STORED_FADE 3u

// The camera position of the shadow fade of a range: the stored position of the range (row 6 zw, three half floats from the
// bounds center), else the camera of the views.
float3 VgShadowFadeCamera(uint row)
{
    uint2 split = _VgRanges[row + 6u].zw;
    if ((split.y >> 16) != VG_SPLIT_KIND_STORED_FADE) return _VgPlantShadowFade.xyz;

    float3 offset = float3(f16tof32(split.x & 0xFFFFu), f16tof32(split.x >> 16), f16tof32(split.y & 0xFFFFu));
    return asfloat(_VgRanges[row + 2u].xyz) + offset;
}

// The fade amount of a slot in the shadow views (always the dissolve fade): 1 with mode 0.
float VgShadowSlotAmount(uint slot, float3 center, float radius)
{
    uint mode = VgPlantShadowMode();
    if (slot < VG_RANGE_BASE || mode == 0u) return 1.0;

    return VgRangeSlotRule(slot, center, radius, VgShadowFadeCamera(VgRangeRow(slot)), VG_PLANT_FADE_DISSOLVE,
        mode == 1u ? VG_PLANT_SHADOW_EDGE : VG_PLANT_SHADOW_FULL);
}

// The shadow dissolve amount of a slot that the shadow cull keeps (the sphere of its mesh at its instance scale): 1
// with mode 0.
float VgShadowFadeAmount(VgInstanceRecord instance, uint slot)
{
    if (slot < VG_RANGE_BASE || VgPlantShadowMode() == 0u) return 1.0;

    VgMeshEntry mesh = VgLoadMesh(instance.mesh);
    float scale = VgMaximumScale(instance.objectToWorld);
    float3 center = mul(instance.objectToWorld, float4(mesh.sphere.xyz, 1.0)).xyz;
    return VgShadowSlotAmount(slot, center, mesh.sphere.w * scale);
}

// True when the shadow fade leaves out this texel of a slot with this amount: interleaved gradient noise on the global
// texel of the shadow level, fixed in time, so a cached page and its refill agree.
bool VgShadowDissolveSkip(int2 texel, float amount)
{
    if (amount >= 1.0) return false;

    float2 position = (float2)((uint2)texel & 1023u);
    float noise = frac(52.9829189 * frac(dot(position, float2(0.06711056, 0.00583715))));
    return noise >= amount;
}

// The fade amount of a slot in the current camera view (the sphere of its mesh at its instance scale).
float VgPlantFadeAmount(VgInstanceRecord instance, uint slot)
{
    if (slot < VG_RANGE_BASE || VgPlantFadeMode() == VG_PLANT_FADE_OFF) return 1.0;

    VgMeshEntry mesh = VgLoadMesh(instance.mesh);
    float scale = VgMaximumScale(instance.objectToWorld);
    float3 center = mul(instance.objectToWorld, float4(mesh.sphere.xyz, 1.0)).xyz;
    return VgRangeSlotAmount(slot, center, mesh.sphere.w * scale, _VgPlantFade.xyz);
}

// Grow: a fading range slot scales about its origin, from the smallest scale (_VgPlantFadeParameters.y) to its full
// size. The camera passes of triangles call this after the instance load (visibility raster, software raster, resolve,
// motion); voxel bricks keep the full size in every pass (far plants, a few pixels). The cull keeps the full bounds.
void VgApplyPlantGrow(inout VgInstanceRecord instance, uint slot)
{
    if (slot < VG_RANGE_BASE || VgPlantFadeMode() != VG_PLANT_FADE_GROW) return;

    float amount = VgPlantFadeAmount(instance, slot);
    if (amount >= 1.0) return;

    float scale = lerp(_VgPlantFadeParameters.y, 1.0, amount);
    // objectToWorld * diag(scale): the three axis columns; the inverse: diag(1 / scale) * worldToObject.
    instance.objectToWorld[0].xyz *= scale;
    instance.objectToWorld[1].xyz *= scale;
    instance.objectToWorld[2].xyz *= scale;
    instance.worldToObject[0] /= scale;
    instance.worldToObject[1] /= scale;
    instance.worldToObject[2] /= scale;
}

// True when Dissolve leaves out this pixel of a slot with this fade amount: interleaved gradient noise, moved each frame.
bool VgPlantDissolveSkip(uint2 pixel, float amount)
{
    if (amount >= 1.0) return false;

    float2 position = (float2)pixel + 5.588238 * fmod(_VgPlantFadeParameters.x, 64.0);
    float noise = frac(52.9829189 * frac(dot(position, float2(0.06711056, 0.00583715))));
    return noise >= amount;
}

#endif
