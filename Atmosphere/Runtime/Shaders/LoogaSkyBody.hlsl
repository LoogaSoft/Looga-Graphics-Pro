#ifndef LOOGA_SKY_BODY_INCLUDED
#define LOOGA_SKY_BODY_INCLUDED

// The light of one sky body (planet with ring, flat picture, glowing arc) and its blend over the sky.
// A body is outside the atmosphere: the atmosphere dims its light, the sky in-scattering lies in front of it, and the
// cloud layer goes over it. Output unit: Unity light units, as the sky.

#include "Packages/com.loogasoft.loogagraphicspro/Atmosphere/Runtime/Shaders/LoogaSkyComposite.hlsl"

// xyz = direction of the centre, w = angular radius in radians.
float4 _LoogaSkyBodyCenter;
// xyz = north pole, w = limb darkening.
float4 _LoogaSkyBodyAxis;
// xyz = direction of the middle of the surface map, w = night light.
float4 _LoogaSkyBodyMeridian;
// xyz = direction to the star of the body, w = 1 when it is set (else the sun direction of the sky).
float4 _LoogaSkyBodyLight;
// rgb = linear tint, a = unused.
float4 _LoogaSkyBodyTint;
// rgb = linear rim colour x strength, a = unused.
float4 _LoogaSkyBodyRim;
// rgb = own light in Unity light units, a = unused.
float4 _LoogaSkyBodyGlow;
// x = ring inner edge, y = ring outer edge in planet radii (0 = no ring), z = 1 when the ring has a texture.
float4 _LoogaSkyBodyRing;
// Linear ring colour, a = opacity.
float4 _LoogaSkyBodyRingColor;
// x = half length of the arc in radians, y = half width in radians.
float4 _LoogaSkyBodyArc;

TEXTURE2D(_LoogaSkyBodySurface);
SAMPLER(sampler_LoogaSkyBodySurface);
TEXTURE2D(_LoogaSkyBodyRingTexture);
SAMPLER(sampler_LoogaSkyBodyRingTexture);

// 1 by day, 0 after sunset. Light on the dark side that is not real fades with the sky. Else the body looks as if it is in
// front of a dark sky.
float GetLoogaSkyBodyDaylight()
{
    return smoothstep(-0.05, 0.2, _LoogaAtmosphereSunDirection.y);
}

float GetLoogaSkyBodyNightLight()
{
    return _LoogaSkyBodyMeridian.w * GetLoogaSkyBodyDaylight();
}

float3 GetLoogaSkyBodyLightDirection()
{
    return _LoogaSkyBodyLight.w > 0.5 ? _LoogaSkyBodyLight.xyz : _LoogaAtmosphereSunDirection.xyz;
}

// Colour of the surface map at a unit surface normal. The longitude jumps at the back of the map, so the mip level comes
// from the copy of the longitude that does not jump here.
float3 SampleLoogaSkyBodySurface(float3 normal)
{
    float3 axis = _LoogaSkyBodyAxis.xyz;
    float3 meridian = _LoogaSkyBodyMeridian.xyz;
    float3 east = cross(meridian, axis);
    float u = atan2(dot(normal, east), dot(normal, meridian)) / (2.0 * PI) + 0.5;
    float v = asin(clamp(dot(normal, axis), -1.0, 1.0)) / PI + 0.5;
    float uShifted = frac(u + 0.5);
    float2 uGradient = float2(ddx(u), ddy(u));
    float2 uShiftedGradient = float2(ddx(uShifted), ddy(uShifted));
    if (dot(uShiftedGradient, uShiftedGradient) < dot(uGradient, uGradient)) uGradient = uShiftedGradient;
    return SAMPLE_TEXTURE2D_GRAD(_LoogaSkyBodySurface, sampler_LoogaSkyBodySurface, float2(u, v),
        float2(uGradient.x, ddx(v)), float2(uGradient.y, ddy(v))).rgb;
}

// Light of the planet disc. coverage = antialiased disc. hitDistance = distance to the surface in planet radii.
float3 GetLoogaSkyPlanetLight(float3 direction, float3 sunIntensity, out float coverage, out float hitDistance)
{
    float3 center = _LoogaSkyBodyCenter.xyz;
    float radius = _LoogaSkyBodyCenter.w;
    float cosAngle = dot(direction, center);
    float edge = max(fwidth(cosAngle), 1e-7);
    coverage = saturate((cosAngle - cos(radius)) / edge + 0.5);

    // Unit sphere at the distance where it fills the angular radius. Ray from the camera at the origin.
    float planetDistance = 1.0 / sin(radius);
    float along = planetDistance * cosAngle;
    // The distance of the ray from the centre. The cross product keeps its precision for small discs.
    float3 offset = cross(direction, center) * planetDistance;
    hitDistance = along - sqrt(max(1.0 - dot(offset, offset), 0.0));
    float3 normal = normalize(direction * hitDistance - center * planetDistance);
    float3 albedo = SampleLoogaSkyBodySurface(normal) * _LoogaSkyBodyTint.rgb;

    float sunCos = dot(normal, GetLoogaSkyBodyLightDirection());
    float viewCos = saturate(dot(normal, -direction));
    // A thick atmosphere softens the terminator and darkens the limb.
    float diffuse = saturate((sunCos + 0.08) / 1.08);
    float limb = lerp(1.0, pow(max(viewCos, 1e-3), 0.5), _LoogaSkyBodyAxis.w);
    // By day the rim goes far around the dark side, so the disc keeps its outline in the bright sky.
    float rim = pow(1.0 - viewCos, 4.0) * saturate(sunCos * 0.7 + lerp(0.2, 0.45, GetLoogaSkyBodyDaylight()));

    // Unity diffuse convention: albedo x sun intensity x cosine, as the lit ground of the sky.
    return sunIntensity * (albedo * (diffuse * limb + GetLoogaSkyBodyNightLight()) + _LoogaSkyBodyRim.rgb * rim) +
        _LoogaSkyBodyGlow.rgb;
}

// Light of the ring, premultiplied, a = opacity. The planet hides the ring behind it and throws its shadow on it.
float4 GetLoogaSkyRingLight(float3 direction, float3 sunIntensity, float coverage, float hitDistance)
{
    float3 axis = _LoogaSkyBodyAxis.xyz;
    float3 origin = -_LoogaSkyBodyCenter.xyz / sin(_LoogaSkyBodyCenter.w);
    float slope = dot(direction, axis);
    float along = -dot(origin, axis) / (abs(slope) > 1e-5 ? slope : 1e-5);
    float3 position = origin + direction * along;
    float radius = length(position);
    float inner = _LoogaSkyBodyRing.x;
    float outer = _LoogaSkyBodyRing.y;
    float position01 = (radius - inner) / max(outer - inner, 1e-3);
    float pixel = max(fwidth(position01), 1e-5);
    float4 ring = _LoogaSkyBodyRingColor;
    float4 map = SAMPLE_TEXTURE2D_GRAD(_LoogaSkyBodyRingTexture, sampler_LoogaSkyBodyRingTexture, float2(position01, 0.5),
        float2(ddx(position01), 0.0), float2(ddy(position01), 0.0));
    // Without a texture: a few soft bands.
    float bands = 0.65 + 0.35 * sin(position01 * 34.0) * sin(position01 * 11.0 + 1.0);
    ring = _LoogaSkyBodyRing.z > 0.5 ? ring * map : float4(ring.rgb, ring.a * lerp(0.65, bands, saturate(0.1 / pixel)));

    float alpha = ring.a * saturate(position01 / pixel + 0.5) * saturate((1.0 - position01) / pixel + 0.5);
    // Views along the ring plane hit it far outside. The pixel size has no limit there, so the soft edge must not count.
    if (along <= 0.0 || radius > outer * 1.2) alpha = 0.0;
    if (along > hitDistance) alpha *= 1.0 - coverage;

    // Shadow of the planet: the ring point is behind the planet, seen from the star.
    float3 light = GetLoogaSkyBodyLightDirection();
    float towardLight = dot(position, light);
    float fromAxis = length(position - towardLight * light);
    float shadow = towardLight < 0.0 ? smoothstep(0.97, 1.03, fromAxis) : 1.0;
    return float4(sunIntensity * ring.rgb * (0.5 * shadow + GetLoogaSkyBodyNightLight()), 1.0) * alpha;
}

// Puts the light of a body behind the atmosphere and the cloud layer. light is premultiplied with alpha.
// Blend: result + destination x (1 - alpha). The destination holds the sky, the sun disk and the farther bodies.
float4 ComposeLoogaSkyBody(float3 light, float alpha, float3 direction, float viewHeight, float cloudLod)
{
    float3 origin = float3(0.0, viewHeight, 0.0);
    if (alpha <= 0.0 || LoogaRaySphereNearest(origin, direction, LOOGA_ATMOSPHERE_BOTTOM) >= 0.0) return 0.0;

    float3 sunIntensity = _LoogaAtmosphereSunIlluminance.rgb;
    float3 sky = PI * sunIntensity * SampleLoogaAtmosphereSkyView(viewHeight, direction) *
        _LoogaAtmosphereSkyLuminanceFactor.rgb;
    float3 color = sky + light / alpha * SampleLoogaAtmosphereTransmittance(viewHeight, direction.y);
    if (IsLoogaCloudLayerEnabled())
    {
        ApplyLoogaCloudLayer(color, sky, direction, viewHeight, sunIntensity, cloudLod);
    }

    return float4(min(color, LOOGA_SKY_MAX_LUMINANCE), 1.0) * alpha;
}

// Planet with its ring in one view direction.
float4 GetLoogaSkyPlanet(float3 direction, float viewHeight, float cloudLod)
{
    float3 sunIntensity = _LoogaAtmosphereSunIlluminance.rgb;
    float coverage;
    float hitDistance;
    float3 planet = GetLoogaSkyPlanetLight(direction, sunIntensity, coverage, hitDistance);
    float4 result = float4(planet * coverage, coverage);
    if (_LoogaSkyBodyRing.y > 0.0)
    {
        // The ring in front covers the planet. The ring behind it already has the planet cut out.
        float4 ring = GetLoogaSkyRingLight(direction, sunIntensity, coverage, hitDistance);
        result = ring + result * (1.0 - ring.a);
    }

    return ComposeLoogaSkyBody(result.rgb, result.a, direction, viewHeight, cloudLod);
}

// Flat picture in one view direction. Its star lights it from the side that the light comes from.
float4 GetLoogaSkyFlat(float3 direction, float viewHeight, float cloudLod)
{
    float3 center = _LoogaSkyBodyCenter.xyz;
    float3 up = _LoogaSkyBodyAxis.xyz;
    float3 right = cross(up, center);
    float forward = max(dot(direction, center), 1e-4);
    float2 uv = float2(dot(direction, right), dot(direction, up)) / (forward * tan(_LoogaSkyBodyCenter.w)) * 0.5 + 0.5;
    float4 surface = SAMPLE_TEXTURE2D(_LoogaSkyBodySurface, sampler_LoogaSkyBodySurface, uv);
    float inside = dot(direction, center) > 0.0 && all(uv >= 0.0) && all(uv <= 1.0) ? 1.0 : 0.0;
    // Full light with the sun behind the viewer, only the night light with the sun behind the body.
    float lit = saturate(0.5 - 0.5 * dot(GetLoogaSkyBodyLightDirection(), center));
    float3 light = _LoogaAtmosphereSunIlluminance.rgb * _LoogaSkyBodyTint.rgb * (lit + GetLoogaSkyBodyNightLight()) +
        _LoogaSkyBodyGlow.rgb;
    float alpha = surface.a * inside;
    return ComposeLoogaSkyBody(surface.rgb * light * alpha, alpha, direction, viewHeight, cloudLod);
}

// Glowing line on a great circle in one view direction.
float4 GetLoogaSkyArc(float3 direction, float viewHeight, float cloudLod)
{
    float3 center = _LoogaSkyBodyCenter.xyz;
    float3 along = cross(_LoogaSkyBodyAxis.xyz, center);
    float across = asin(clamp(dot(direction, _LoogaSkyBodyAxis.xyz), -1.0, 1.0));
    float angle = atan2(dot(direction, along), dot(direction, center));
    // A line thinner than a pixel keeps the light that falls on the pixel.
    float pixel = max(fwidth(across), 1e-6);
    float width = _LoogaSkyBodyArc.y;
    float profile = saturate((width - abs(across)) / pixel + 0.5) * saturate(2.0 * width / pixel);
    float ends = saturate((_LoogaSkyBodyArc.x - abs(angle)) / 0.02);
    float alpha = profile * ends;
    return ComposeLoogaSkyBody(_LoogaSkyBodyGlow.rgb * alpha, alpha, direction, viewHeight, cloudLod);
}

#endif
