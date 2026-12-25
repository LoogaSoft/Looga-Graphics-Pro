#ifndef LOOGA_VOLUMETRIC_CLOUDS_INCLUDED
#define LOOGA_VOLUMETRIC_CLOUDS_INCLUDED

// Shape, light and ray march of the volumetric clouds (LoogaSkyCloudsRenderer).
// Methods: Schneider 2015 and 2017 (shape), Hillaire 2016 (integration, two-lobe phase, light octaves).
// Distances are in km. The planet centre is the origin, +y is up, the camera is on the y axis.

#include "Packages/com.loogasoft.loogagraphicspro/Atmosphere/Runtime/Shaders/LoogaAtmosphereCommon.hlsl"

// x = unevenness of the bases in km, yzw = unused.
float4 _CloudBase;
// x = cloud base, y = height of the highest normal cloud above the base, z = coverage, w = extinction per km.
float4 _CloudLayer;
// x = 1 / shape tile, y = 1 / detail tile, z = detail strength, w = 1 / weather tile.
float4 _CloudShape;
// xy = tower centre in the world, z = trunk radius, w = top altitude. Radius 0 = no tower.
float4 _CloudTower;
// xy = wind offset, zw = wind direction.
float4 _CloudWind;
// xy = camera world x and z, z = camera distance from the planet centre, w = frame number for the noise.
float4 _CloudCamera;
// x = forward phase g, y = sky light scale, z = light octave gain, w = light octave reach.
float4 _CloudLight;
// x = altitude of the high clouds, y = streak strength, z = dot strength, w = 1 / high cloud tile.
float4 _CloudHigh;
// Line with fewer normal clouds in the world: xy = start, zw = end.
float4 _CloudClearLine;
// x = strength, y = radius at the end of the line.
float4 _CloudClearSize;
// x = width of the shadow map in km, y = size of a texel in km, z = 1 when the map holds data.
float4 _CloudShadowMap;
// x = angle of one texel in radians, y = step length (1 = normal).
float4 _CloudTrace;

TEXTURE3D(_CloudShapeNoise);
TEXTURE3D(_CloudDetailNoise);
TEXTURE2D(_CloudWeatherMap);
TEXTURE2D(_CloudHighMap);
// The sunlight below the clouds (kernel Shadow).
TEXTURE2D(_CloudSunMap);
SAMPLER(sampler_LoogaClouds_trilinear_repeat);

#define CLOUD_MAX_STEPS 256u
#define CLOUD_LIGHT_STEPS 6u
#define CLOUD_SHADOW_STEPS 24u
#define CLOUD_LOWEST_SUN 0.08
#define CLOUD_EDGE_GAIN 4.0
// The thin edge of a cloud starts higher than its middle by this part of the unevenness.
#define CLOUD_EDGE_LIFT 0.35
// Weather map mip that shows how much cloud is around a place: about 1 km at a 28 km pattern.
#define CLOUD_SIZE_MIP 4.5
// Height of the layer with all possible base heights.
#define CLOUD_LAYER_HEIGHT (_CloudLayer.y + (1.0 + CLOUD_EDGE_LIFT) * _CloudBase.x)
#define CLOUD_FINE_DISTANCE 8.0
#define CLOUD_MAX_DISTANCE 140.0
#define CLOUD_FADE_DISTANCE 90.0
#define CLOUD_SHAPE_SIZE 128.0
#define CLOUD_DETAIL_SIZE 64.0
#define CLOUD_HIGH_SIZE 1024.0

float CloudRemap(float value, float low, float high)
{
    return saturate((value - low) / max(high - low, 1e-4));
}

// Part of the cloud amount that stays in the clear view to a landmark. The edge is wide: clouds shrink as they come in.
float GetCloudClearView(float2 world)
{
    float2 along = _CloudClearLine.zw - _CloudClearLine.xy;
    float2 offset = world - _CloudClearLine.xy;
    float part = saturate(dot(offset, along) / max(dot(along, along), 1e-4));
    float radius = max(_CloudClearSize.y * lerp(0.4, 1.0, part), 0.01);
    return 1.0 - _CloudClearSize.x * smoothstep(1.6, 0.3, length(offset - along * part) / radius);
}

// Coverage of the storm tower at one point: a trunk that widens to a flat top, pushed along the wind.
float GetCloudTowerCoverage(float2 positionXz, float altitude, out float flatTop)
{
    float height = (altitude - _CloudLayer.x) / max(_CloudTower.w - _CloudLayer.x, 0.1);
    flatTop = smoothstep(0.62, 0.9, height);
    float radius = _CloudTower.z * (lerp(1.15, 0.8, saturate(height * 1.6)) + 1.7 * flatTop * flatTop);
    float2 offset = positionXz - _CloudTower.xy - _CloudWind.zw * _CloudTower.z * 1.1 * flatTop;
    // Longer along the wind than across it.
    float along = dot(offset, _CloudWind.zw);
    float across = dot(offset, float2(-_CloudWind.w, _CloudWind.z));
    float distance01 = length(float2(along / (1.0 + 0.35 * flatTop), across)) / max(radius, 0.01);
    float ends = smoothstep(0.0, 0.03, height) * smoothstep(1.0, 0.94, height);
    return saturate((1.0 - distance01) * lerp(2.2, 3.0, flatTop)) * ends;
}

// Cloud density from 0 to 1. footprintKm = size of one sample, for the mip level. near = 1 adds the finest edges.
// detailed = false leaves out the erosion of the edges (it is never less dense than the full version).
float GetCloudDensity(float3 position, float footprintKm, float near, bool detailed)
{
    float altitude = length(position) - LOOGA_ATMOSPHERE_BOTTOM;
    float above = altitude - _CloudLayer.x;
    if (above <= 0.0) return 0.0;

    float2 world = position.xz + _CloudCamera.xy;
    float flatTop = 0.0;
    float tower = 0.0;
    if (_CloudTower.z > 0.0) tower = GetCloudTowerCoverage(world, altitude, flatTop);

    float coverage = 0.0;
    float height = 1.0;
    if (above < CLOUD_LAYER_HEIGHT)
    {
        float2 weatherUv = (world + _CloudWind.xy) * _CloudShape.w;
        float3 weather = SAMPLE_TEXTURE2D_LOD(_CloudWeatherMap, sampler_LoogaClouds_trilinear_repeat, weatherUv, 0.0).xyz;
        float around = SAMPLE_TEXTURE2D_LOD(_CloudWeatherMap, sampler_LoogaClouds_trilinear_repeat, weatherUv, CLOUD_SIZE_MIP).x;
        float amount = _CloudLayer.z;
        if (_CloudClearSize.x > 0.0) amount *= GetCloudClearView(world);
        // The same rise to the middle of a cloud for each amount: the clouds in the clear view become low, not thin pillars.
        coverage = saturate(CloudRemap(weather.x, 1.0 - amount, 1.0 - amount + _CloudLayer.z) * 1.5);
        // Only a large cloud has much cloud around its middle. A small cloud stays low, so it does not become a pillar.
        float size = min(coverage, saturate(CloudRemap(around, 1.0 - amount, 1.0 - amount + _CloudLayer.z) * 1.5));
        // Each cloud has its own base height, and its thin edge starts higher than its middle. So no common plane cuts them.
        float edge = 1.0 - coverage;
        float lift = _CloudBase.x * (weather.z + CLOUD_EDGE_LIFT * edge * edge);
        // Middles of large clouds reach higher than edges and small clouds, so clouds get a round top.
        float top = _CloudLayer.y * lerp(0.2, 1.0, weather.y) * lerp(0.12, 1.0, size * size);
        top = max(top, 0.05);
        height = saturate((above - lift) / top);
        // The slow start at the base lets the noise shape the underside.
        float start = min(lerp(0.1, 0.25, saturate(_CloudBase.x * 2.0)), 0.5 * top);
        // Small clouds are flat, large ones are domes. Without this, the edge of a tall cloud leaves thin pillars.
        coverage *= saturate((above - lift) / start) * (1.0 - height * height);
    }

    float total = max(coverage, tower);
    if (total <= 0.02) return 0.0;

    float lod = log2(max(footprintKm * _CloudShape.x * CLOUD_SHAPE_SIZE, 1.0));
    float3 shapePosition = float3(world.x + _CloudWind.x, altitude, world.y + _CloudWind.y);
    // The storm tower is larger, so its billows are larger too.
    float scale = tower > coverage ? 0.55 : 1.0;
    float shape = SAMPLE_TEXTURE3D_LOD(_CloudShapeNoise, sampler_LoogaClouds_trilinear_repeat, shapePosition * _CloudShape.x * scale, lod).r;
    float density = CloudRemap(shape, 1.0 - total, 1.0) * sqrt(total);
    if (!detailed || density <= 0.0) return density;

    float detailLod = log2(max(footprintKm * _CloudShape.y * CLOUD_DETAIL_SIZE, 1.0));
    float detail = SAMPLE_TEXTURE3D_LOD(_CloudDetailNoise, sampler_LoogaClouds_trilinear_repeat, shapePosition * _CloudShape.y, detailLod).r;
    if (near > 0.0)
    {
        float fine = SAMPLE_TEXTURE3D_LOD(_CloudDetailNoise, sampler_LoogaClouds_trilinear_repeat,
            shapePosition.zxy * _CloudShape.y * 4.3, detailLod + 2.1).r;
        detail = lerp(detail, detail * 0.65 + fine * 0.35, near);
    }
    // Torn wisps at the base and on the flat top, round billows elsewhere.
    float billows = saturate(height * 6.0);
    if (tower > coverage) billows = saturate(above * 2.0) * (1.0 - flatTop);
    float erosion = lerp(detail, 1.0 - detail, billows);
    // Firm edges: the density rises fast behind the edge.
    return saturate(CloudRemap(density, erosion * _CloudShape.z, 1.0) * CLOUD_EDGE_GAIN);
}

float GetCloudPhase(float cosTheta, float scale)
{
    return lerp(PhaseLoogaHenyeyGreenstein(cosTheta, -0.25 * scale), PhaseLoogaHenyeyGreenstein(cosTheta, _CloudLight.x * scale), 0.7);
}

// Optical depth from a point toward the sun.
float GetCloudSunDepth(float3 position, float3 sunDirection, float footprintKm)
{
    float depth = 0.0;
    float stepKm = 0.035;
    float t = 0.0;
    [loop]
    for (uint index = 0u; index < CLOUD_LIGHT_STEPS; index++)
    {
        depth += GetCloudDensity(position + sunDirection * (t + 0.5 * stepKm), footprintKm, 0.0, index < 2u) * stepKm;
        t += stepKm;
        stepKm *= 2.1;
    }
    return depth * _CloudLayer.w;
}

// Sunlight that reaches a height through the atmosphere, for a sun illuminance of 1.
float3 GetCloudSunTransmittance(float3 position, float3 sunDirection)
{
    float radius = length(position);
    float sunCos = dot(position, sunDirection) / radius;
    float horizonCos = -sqrt(max(0.0, 1.0 - LOOGA_ATMOSPHERE_BOTTOM * LOOGA_ATMOSPHERE_BOTTOM / (radius * radius)));
    return SampleLoogaAtmosphereTransmittance(radius, max(sunCos, horizonCos)) * smoothstep(-0.004, 0.004, sunCos - horizonCos);
}

// Way along the sun direction for each km of height. A very low sun would need an endless map.
float2 GetCloudSunSlope()
{
    return _LoogaAtmosphereSunDirection.xz / max(_LoogaAtmosphereSunDirection.y, CLOUD_LOWEST_SUN);
}

// Part of the sunlight at a point below the clouds, from the shadow map. 1 outside of the map.
float GetCloudSunOnAir(float3 position)
{
    float altitude = length(position) - LOOGA_ATMOSPHERE_BOTTOM;
    // Each point goes along the sun direction to the plane of the map. The map is centred on the plane point of the camera.
    float2 fromCentre = position.xz + GetCloudSunSlope() * (_CloudCamera.z - LOOGA_ATMOSPHERE_BOTTOM - altitude);
    float2 plane = position.xz + GetCloudSunSlope() * (_CloudLayer.x - altitude);
    float visible = SAMPLE_TEXTURE2D_LOD(_CloudSunMap, sampler_LoogaClouds_trilinear_repeat,
        (plane + _CloudCamera.xy + _CloudWind.xy) / _CloudShadowMap.x, 0.0).r;
    float2 edge = abs(fromCentre) / _CloudShadowMap.x;
    return lerp(1.0, visible, saturate((0.48 - max(edge.x, edge.y)) * 12.0));
}

// Light of the air in front of a cloud. sky = the sky in this direction. The bright glow around the sun comes from air in
// the sun. Air in the shadow of a cloud has only the light of the sky beside the sun.
float3 GetCloudFrontAir(float3 sky, float3 direction, float distanceKm)
{
    float3 sunDirection = _LoogaAtmosphereSunDirection.xyz;
    float3 light = sky;
    [branch]
    if (_CloudShadowMap.z > 0.5 && dot(direction, sunDirection) > 0.2)
    {
        float2 beside = normalize(float2(sunDirection.z, -sunDirection.x) + 1e-5) * length(direction.xz);
        float3 shaded = min(sky, SampleLoogaAtmosphereSkyView(_CloudCamera.z, float3(beside.x, direction.y, beside.y)));
        float3 origin = float3(0.0, _CloudCamera.z, 0.0);
        float visible = (GetCloudSunOnAir(origin + direction * distanceKm * 0.15) +
            GetCloudSunOnAir(origin + direction * distanceKm * 0.45) +
            GetCloudSunOnAir(origin + direction * distanceKm * 0.75)) / 3.0;
        light = lerp(shaded, sky, visible);
    }
    return light;
}

// Blends light behind the air between the camera and the cloud. light is premultiplied with the opacity.
float3 ApplyCloudAir(float3 light, float opacity, float3 sky, float3 direction, float distanceKm)
{
    float3 hit = float3(0.0, _CloudCamera.z, 0.0) + direction * distanceKm;
    float3 toTop = SampleLoogaAtmosphereTransmittance(_CloudCamera.z, direction.y);
    float3 hitToTop = SampleLoogaAtmosphereTransmittance(length(hit), dot(normalize(hit), direction));
    float3 air = saturate(toTop / max(hitToTop, 1e-4));
    return light * air + sky * (1.0 - air) * opacity;
}

// Light of the high clouds in one direction, premultiplied, a = opacity. They are thin: one sample is enough.
float4 GetHighClouds(float3 direction, float3 sky, float3 sunDirection)
{
    float3 origin = float3(0.0, _CloudCamera.z, 0.0);
    float t = LoogaRaySphereNearest(origin, direction, LOOGA_ATMOSPHERE_BOTTOM + _CloudHigh.x);
    if (t <= 0.0 || _CloudHigh.y + _CloudHigh.z <= 0.0) return 0.0;

    float3 hit = origin + t * direction;
    float2 world = hit.xz + _CloudCamera.xy + _CloudWind.xy * 1.6;
    float2 uv = float2(dot(world, _CloudWind.zw), dot(world, float2(-_CloudWind.w, _CloudWind.z))) * _CloudHigh.w;
    float slope = max(direction.y, 0.03);
    float lod = max(0.0, log2(t * _CloudTrace.x / slope * _CloudHigh.w * CLOUD_HIGH_SIZE) - 0.5);
    float2 high = SAMPLE_TEXTURE2D_LOD(_CloudHighMap, sampler_LoogaClouds_trilinear_repeat, uv, lod).xy;
    float depth = high.x * _CloudHigh.y + high.y * _CloudHigh.z;
    float opacity = (1.0 - exp(-depth)) * saturate(direction.y * 12.0);
    float3 sun = GetCloudSunTransmittance(hit, sunDirection);
    float cosTheta = dot(direction, sunDirection);
    // Thin ice clouds: strong glow toward the sun, and light from many bounces from all sides.
    float phase = 0.5 * PhaseLoogaHenyeyGreenstein(cosTheta, 0.7) + 1.0 / (4.0 * PI);
    float3 ambient = SampleLoogaAtmosphereSkyView(_CloudCamera.z, float3(0.0, 1.0, 0.0));
    float3 light = (sun * phase + ambient) * opacity;
    return float4(ApplyCloudAir(light, opacity, sky, direction, t), opacity);
}

// Part of a ray in the bounding cylinder of the tower, in km. Returns false when the ray does not meet the cylinder.
bool GetCloudTowerSpan(float3 origin, float3 direction, out float towerStart, out float towerEnd)
{
    towerStart = 0.0;
    towerEnd = 0.0;
    if (_CloudTower.z <= 0.0) return false;

    float2 flat = direction.xz;
    float2 toTower = _CloudTower.xy + _CloudWind.zw * _CloudTower.z - _CloudCamera.xy;
    float a = max(dot(flat, flat), 1e-5);
    float b = dot(flat, toTower);
    float reach = _CloudTower.z * 5.5;
    float discriminant = b * b - a * (dot(toTower, toTower) - reach * reach);
    if (discriminant <= 0.0) return false;

    towerEnd = min((b + sqrt(discriminant)) / a, LoogaRaySphereNearest(origin, direction, LOOGA_ATMOSPHERE_BOTTOM + _CloudTower.w));
    towerStart = (b - sqrt(discriminant)) / a;
    return true;
}

// Distance in km from the camera to the first place where a ray can meet a cloud. 0 in the clouds.
// CLOUD_MAX_DISTANCE when the ray meets the ground first: then the ray shows no clouds.
float GetCloudEntryKm(float3 direction)
{
    float3 origin = float3(0.0, _CloudCamera.z, 0.0);
    if (LoogaRaySphereNearest(origin, direction, LOOGA_ATMOSPHERE_BOTTOM) >= 0.0) return CLOUD_MAX_DISTANCE;

    float baseRadius = LOOGA_ATMOSPHERE_BOTTOM + _CloudLayer.x;
    float entry = _CloudCamera.z < baseRadius ? LoogaRaySphereNearest(origin, direction, baseRadius) : 0.0;
    float towerStart;
    float towerEnd;
    if (GetCloudTowerSpan(origin, direction, towerStart, towerEnd) && towerEnd > max(towerStart, 0.0))
    {
        entry = min(entry, max(towerStart, 0.0));
    }
    return entry;
}

// Light of all clouds in one direction in Unity light units, a = part of the background that stays visible.
// cloudDistance = mean distance of what is visible, in km.
float4 TraceClouds(float3 direction, float jitter, out float cloudDistance)
{
    cloudDistance = CLOUD_MAX_DISTANCE;
    float3 origin = float3(0.0, _CloudCamera.z, 0.0);
    if (LoogaRaySphereNearest(origin, direction, LOOGA_ATMOSPHERE_BOTTOM) >= 0.0) return float4(0.0, 0.0, 0.0, 1.0);

    float3 sunDirection = _LoogaAtmosphereSunDirection.xyz;
    float baseRadius = LOOGA_ATMOSPHERE_BOTTOM + _CloudLayer.x;
    float topRadius = baseRadius + CLOUD_LAYER_HEIGHT;
    float start = _CloudCamera.z < baseRadius ? LoogaRaySphereNearest(origin, direction, baseRadius) : 0.0;
    float end = LoogaRaySphereNearest(origin, direction, topRadius);
    if (_CloudCamera.z > topRadius) end = 0.0;
    float normalEnd = end;
    float towerStart = 0.0;
    float towerEnd;
    // The tower is higher than the normal clouds: march on when the ray meets its bounding cylinder.
    if (GetCloudTowerSpan(origin, direction, towerStart, towerEnd) && towerEnd > max(towerStart, 0.0))
    {
        end = max(end, towerEnd);
    }
    end = min(end, CLOUD_MAX_DISTANCE);

    // Sky light on the clouds: from above, and from the horizon and the ground below.
    float3 zenith = SampleLoogaAtmosphereSkyView(_CloudCamera.z, float3(0.0, 1.0, 0.0));
    float3 sideA = SampleLoogaAtmosphereSkyView(_CloudCamera.z, normalize(float3(direction.x, 0.25, direction.z)));
    float3 sideB = SampleLoogaAtmosphereSkyView(_CloudCamera.z, normalize(float3(-direction.x, 0.25, -direction.z)));
    float3 skyAbove = (zenith * 0.5 + (sideA + sideB) * 0.25) * _CloudLight.y;
    // The ground throws sunlight back to the cloud bases.
    float3 groundSun = SampleLoogaAtmosphereTransmittance(LOOGA_ATMOSPHERE_BOTTOM + 0.01, sunDirection.y) * saturate(sunDirection.y);
    float3 groundLight = _LoogaAtmosphereGroundAlbedo.rgb * (groundSun / PI + zenith);
    float3 skyBelow = ((sideA + sideB) * 0.15 + groundLight * 0.6) * _CloudLight.y;

    float cosTheta = dot(direction, sunDirection);
    float3 phases = float3(GetCloudPhase(cosTheta, 1.0), GetCloudPhase(cosTheta, 0.5), GetCloudPhase(cosTheta, 0.25));

    float3 light = 0.0;
    float visible = 1.0;
    float weightedDistance = 0.0;
    float weight = 0.0;
    float t = start;
    bool fine = false;
    uint empty = 0u;
    bool first = true;
    [loop]
    for (uint index = 0u; index < CLOUD_MAX_STEPS; index++)
    {
        float stepKm = max(0.045, 0.0055 * t) * _CloudTrace.y;
        float coarseKm = stepKm * 2.0;
        if (first) t += coarseKm * jitter;
        first = false;
        // Nothing is between the normal clouds and the storm tower.
        if (t > normalEnd && t < towerStart)
        {
            t = towerStart + coarseKm * jitter;
            fine = false;
        }
        if (t >= end || visible < 0.01) break;

        float3 position = origin + direction * t;
        if (!fine)
        {
            if (GetCloudDensity(position, t * _CloudTrace.x, 0.0, false) > 0.0)
            {
                fine = true;
                empty = 0u;
                t = max(start, t - coarseKm + stepKm);
            }
            else
            {
                t += coarseKm;
            }
            continue;
        }

        float density = GetCloudDensity(position, t * _CloudTrace.x, saturate(2.0 - t / CLOUD_FINE_DISTANCE), true);
        if (density > 0.0)
        {
            empty = 0u;
            float extinction = density * _CloudLayer.w * saturate((CLOUD_MAX_DISTANCE - t) / (CLOUD_MAX_DISTANCE - CLOUD_FADE_DISTANCE));
            float sunDepth = GetCloudSunDepth(position, sunDirection, t * _CloudTrace.x);
            // Light octaves: each next one goes deeper into the cloud, is weaker and comes from all sides.
            float gain = _CloudLight.z;
            float reach = _CloudLight.w;
            float scattered = phases.x * exp(-sunDepth) + gain * phases.y * exp(-sunDepth * reach) +
                gain * gain * phases.z * exp(-sunDepth * reach * reach);
            float altitude = length(position) - LOOGA_ATMOSPHERE_BOTTOM - _CloudLayer.x;
            // The inside of a cloud gets less sky light than its edge.
            float open = lerp(1.0, 0.45, saturate(density * 1.5));
            float3 sky = lerp(skyBelow, skyAbove, saturate(altitude / max(_CloudLayer.y, 0.1) + 0.15)) * open;
            float3 source = GetCloudSunTransmittance(position, sunDirection) * scattered + sky;
            float through = exp(-extinction * stepKm);
            float added = visible * (1.0 - through);
            light += added * source;
            weightedDistance += added * t;
            weight += added;
            visible *= through;
        }
        else
        {
            empty++;
            if (empty > 5u) fine = false;
        }
        t += stepKm;
    }

    visible = visible < 0.015 ? 0.0 : visible;
    float3 skyColor = SampleLoogaAtmosphereSkyView(_CloudCamera.z, direction);
    float opacity = 1.0 - visible;
    if (weight > 1e-4)
    {
        cloudDistance = weightedDistance / weight;
        light = ApplyCloudAir(light, opacity, GetCloudFrontAir(skyColor, direction, cloudDistance), direction, cloudDistance);
    }
    else
    {
        light = 0.0;
    }

    float4 high = GetHighClouds(direction, skyColor, sunDirection);
    light += visible * high.rgb;
    visible *= 1.0 - high.a;
    float3 unit = PI * _LoogaAtmosphereSunIlluminance.rgb * _LoogaAtmosphereSkyLuminanceFactor.rgb;
    return float4(min(light * unit, 60000.0), visible);
}

// Interleaved gradient noise (Jimenez 2014). The golden ratio spreads the values of one texel evenly over its updates.
// cycle = frames between two updates of the same texel.
float GetCloudJitter(float2 texel, float cycle)
{
    float update = fmod(floor(_CloudCamera.w / cycle), 64.0);
    return frac(52.9829189 * frac(dot(texel, float2(0.06711056, 0.00583715))) + 0.61803399 * update);
}

// Part of the sunlight that comes through the normal clouds and the storm tower to one point below them.
float GetCloudSunVisibility(float3 position, float3 sunDirection, float footprintKm)
{
    float slope = max(sunDirection.y, CLOUD_LOWEST_SUN);
    float endAltitude = max(_CloudLayer.x + CLOUD_LAYER_HEIGHT, _CloudTower.z > 0.0 ? _CloudTower.w : 0.0);
    float lengthKm = min((endAltitude - _CloudLayer.x) / slope, 30.0);
    float stepKm = lengthKm / CLOUD_SHADOW_STEPS;
    float depth = 0.0;
    [loop]
    for (uint index = 0u; index < CLOUD_SHADOW_STEPS; index++)
    {
        depth += GetCloudDensity(position + sunDirection * ((float(index) + 0.5) * stepKm), footprintKm, 0.0, false);
    }
    // The fine erosion is not in this density, and some light scatters through. So the cloud counts as half as dense.
    return exp(-0.5 * depth * stepKm * _CloudLayer.w);
}

#endif
