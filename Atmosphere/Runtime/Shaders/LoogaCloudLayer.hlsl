#ifndef LOOGA_CLOUD_LAYER_INCLUDED
#define LOOGA_CLOUD_LAYER_INCLUDED

// 2D cloud layer (HDRP Cloud Layer method): a tileable cloud map on a shell at a fixed altitude.
// The sun light crosses an assumed cloud thickness (self-shadow), and the camera sees the cloud through the
// atmosphere. Luminance values are for a sun illuminance of 1, as the sky view LUT.
// It needs LoogaAtmosphereCommon.hlsl.

// x = altitude above the ground in km, y = 1 / tile size in km, z = coverage, w = edge softness.
float4 _LoogaCloudLayerShape;
// x = detail strength, y = detail tiles for each map tile, z = opacity, w = horizon fade (sine of the view elevation).
float4 _LoogaCloudLayerDetail;
// x = thickness in km, y = extinction per km at full density, z = sun samples, w = albedo.
float4 _LoogaCloudLayerLighting;
// x = multiple scattering scale, y = forward phase g, z = 1 when the layer is on, w = map size in texels.
float4 _LoogaCloudLayerLighting2;
// rgb = tint, a = unused.
float4 _LoogaCloudLayerTint;
// xy = wind offset in km (wrapped to the tile), zw = camera world position x and z in km.
float4 _LoogaCloudLayerOffset;

TEXTURE2D(_LoogaCloudLayerMap);
SAMPLER(sampler_LoogaCloudLayerMap_linear_repeat);

#define LOOGA_CLOUD_LAYER_MAX_STEPS 16.0

bool IsLoogaCloudLayerEnabled()
{
    return _LoogaCloudLayerLighting2.z > 0.5;
}

// Map UV of a point on the cloud shell. positionKm is relative to the point below the camera.
float2 GetLoogaCloudLayerUv(float2 positionKm)
{
    return (positionKm + _LoogaCloudLayerOffset.zw + _LoogaCloudLayerOffset.xy) * _LoogaCloudLayerShape.y;
}

float GetLoogaCloudLayerDensity(float2 uv, float lod)
{
    float4 map = SAMPLE_TEXTURE2D_LOD(_LoogaCloudLayerMap, sampler_LoogaCloudLayerMap_linear_repeat, uv, lod);
    float detail = SAMPLE_TEXTURE2D_LOD(_LoogaCloudLayerMap, sampler_LoogaCloudLayerMap_linear_repeat,
        uv * _LoogaCloudLayerDetail.y, lod + log2(_LoogaCloudLayerDetail.y)).g;

    // The detail erodes the low density edges (Schneider 2015 remap).
    float erosion = _LoogaCloudLayerDetail.x * (1.0 - detail);
    float shape = saturate((map.r - erosion) / max(1.0 - erosion, 1e-3));
    return saturate((shape - (1.0 - _LoogaCloudLayerShape.z)) / _LoogaCloudLayerShape.w);
}

// Flat estimate of the map UV for a view direction. The sky shader takes its derivatives for the mip level,
// outside of any branch on the direction.
float2 GetLoogaCloudLayerUvEstimate(float3 direction, float viewHeight)
{
    float heightToLayer = max(LOOGA_ATMOSPHERE_BOTTOM + _LoogaCloudLayerShape.x - viewHeight, 0.01);
    float2 positionKm = direction.xz / max(direction.y, 0.02) * heightToLayer;
    return GetLoogaCloudLayerUv(positionKm);
}

// Mip level of the cloud map for a texel that spans texelAngle radians (sky light capture, no derivatives).
float GetLoogaCloudLayerLodForAngle(float3 direction, float viewHeight, float texelAngle)
{
    float heightToLayer = max(LOOGA_ATMOSPHERE_BOTTOM + _LoogaCloudLayerShape.x - viewHeight, 0.01);
    float sinElevation = max(direction.y, 0.02);
    // The footprint grows with the distance and once more with the grazing angle.
    float footprintKm = texelAngle * heightToLayer / (sinElevation * sinElevation);
    return max(0.0, log2(max(footprintKm * _LoogaCloudLayerShape.y * _LoogaCloudLayerLighting2.w, 1e-6)));
}

// Opacity of the cloud layer in one direction. The stars behind the layer use it.
float GetLoogaCloudLayerOpacity(float3 direction, float viewHeight, float lod)
{
    float fade = saturate(direction.y / _LoogaCloudLayerDetail.w);
    float3 origin = float3(0.0, viewHeight, 0.0);
    float t = LoogaRaySphereNearest(origin, direction, LOOGA_ATMOSPHERE_BOTTOM + _LoogaCloudLayerShape.x);
    if (fade <= 0.0 || t <= 0.0) return 0.0;

    float density = GetLoogaCloudLayerDensity(GetLoogaCloudLayerUv((origin + t * direction).xz), lod);
    float opticalDepth = density * _LoogaCloudLayerLighting.y * _LoogaCloudLayerLighting.x / max(direction.y, 0.05);
    return (1.0 - exp(-opticalDepth)) * _LoogaCloudLayerDetail.z * fade;
}

// Blends the cloud layer over the sky colour. color holds the sky and the sun disk.
// sky holds the sky alone, in the same unit as color. sunIntensity converts luminance to that unit.
void ApplyLoogaCloudLayer(inout float3 color, float3 sky, float3 direction, float viewHeight, float3 sunIntensity,
    float lod)
{
    float fade = saturate(direction.y / _LoogaCloudLayerDetail.w);
    if (fade <= 0.0) return;

    float3 origin = float3(0.0, viewHeight, 0.0);
    float layerRadius = LOOGA_ATMOSPHERE_BOTTOM + _LoogaCloudLayerShape.x;
    float t = LoogaRaySphereNearest(origin, direction, layerRadius);
    if (t <= 0.0) return;

    float3 hit = origin + t * direction;
    float2 uv = GetLoogaCloudLayerUv(hit.xz);
    float density = GetLoogaCloudLayerDensity(uv, lod);
    if (density <= 0.0) return;

    float thickness = _LoogaCloudLayerLighting.x;
    float extinction = _LoogaCloudLayerLighting.y;
    float3 sunDirection = _LoogaAtmosphereSunDirection.xyz;

    // Self-shadow: march toward the sun through the assumed thickness.
    float sunHeight = max(sunDirection.y, 0.1);
    float steps = clamp(_LoogaCloudLayerLighting.z, 1.0, LOOGA_CLOUD_LAYER_MAX_STEPS);
    float stepKm = thickness / steps;
    float2 sunOffsetUv = sunDirection.xz / sunHeight * stepKm * _LoogaCloudLayerShape.y;
    float sunOpticalDepth = 0.0;
    for (float stepIndex = 0.5; stepIndex < steps; stepIndex += 1.0)
    {
        sunOpticalDepth += GetLoogaCloudLayerDensity(uv + sunOffsetUv * stepIndex, lod + 1.0);
    }
    sunOpticalDepth *= extinction * stepKm / sunHeight;
    float cloudSunTransmittance = exp(-sunOpticalDepth);

    // Sun light that reaches the cloud through the atmosphere.
    float3 up = hit / length(hit);
    float sunZenithCos = dot(up, sunDirection);
    float planetShadow = LoogaRaySphereNearest(hit, sunDirection, LOOGA_ATMOSPHERE_BOTTOM) >= 0.0 ? 0.0 : 1.0;
    float3 atmosphereTransmittance = planetShadow * SampleLoogaAtmosphereTransmittance(length(hit), sunZenithCos);

    // Dual-lobe phase: forward silver lining and a weak back lobe.
    float cosTheta = dot(direction, sunDirection);
    float phase = 0.75 * PhaseLoogaHenyeyGreenstein(cosTheta, _LoogaCloudLayerLighting2.y) +
        0.25 * PhaseLoogaHenyeyGreenstein(cosTheta, -0.3);
    // Multiple scattering approximation: isotropic light inside the cloud, larger in the lit part.
    float multiple = _LoogaCloudLayerLighting2.x * (0.5 + 0.5 * cloudSunTransmittance) / (4.0 * PI);
    // Sky light on the cloud: the zenith sky luminance as the ambient.
    float3 ambient = SampleLoogaAtmosphereSkyView(viewHeight, float3(0.0, 1.0, 0.0));

    float albedo = _LoogaCloudLayerLighting.w;
    float3 cloudLuminance = albedo * (atmosphereTransmittance * (phase * cloudSunTransmittance + multiple) + ambient);
    float3 cloud = PI * sunIntensity * cloudLuminance * _LoogaCloudLayerTint.rgb;

    // Atmosphere between the camera and the cloud: the cloud fades into the sky with distance.
    float3 toTop = SampleLoogaAtmosphereTransmittance(viewHeight, direction.y);
    float3 hitToTop = SampleLoogaAtmosphereTransmittance(length(hit), dot(up, direction));
    float3 viewTransmittance = saturate(toTop / max(hitToTop, 1e-4));

    float viewOpticalDepth = density * extinction * thickness / max(direction.y, 0.05);
    float opacity = (1.0 - exp(-viewOpticalDepth)) * _LoogaCloudLayerDetail.z * fade;
    float3 seen = cloud * viewTransmittance + sky * (1.0 - viewTransmittance);
    color = color * (1.0 - opacity) + seen * opacity;
}

#endif
