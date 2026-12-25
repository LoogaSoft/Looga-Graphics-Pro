#ifndef LOOGA_CLOUD_PICTURE_INCLUDED
#define LOOGA_CLOUD_PICTURE_INCLUDED

// The finished picture of the volumetric clouds of one camera (LoogaSkyCloudsRenderer). It covers the whole screen, also
// where land hides the sky.

TEXTURE2D(_CloudPicture);
SAMPLER(sampler_CloudPicture_linear_clamp);
// Small and smooth over time: x = opacity of the clouds, y = opacity / mean distance in km.
TEXTURE2D(_CloudPictureDistance);
// xy = size of the picture, z = distance in km of the nearest possible cloud. Sky light capture: x = size of the target
// face, y = face.
float4 _CloudPictureSize;
// The camera without jitter and without the flip of the GPU: row 0 of the picture is at the bottom.
float4x4 _CloudViewProjection;

float2 GetCloudPictureUv(float3 direction)
{
    float4 clip = mul(_CloudViewProjection, float4(GetCameraPositionWS() + direction * 1000.0, 1.0));
    return clip.xy / clip.w * 0.5 + 0.5;
}

// Catmull-Rom filter with 5 bilinear reads (Jimenez 2016): sharper than bilinear when the picture is enlarged.
float4 SampleCloudPicture(float2 uv)
{
    float2 size = _CloudPictureSize.xy;
    float2 position = uv * size;
    float2 center = floor(position - 0.5) + 0.5;
    float2 f = position - center;
    float2 w0 = f * (-0.5 + f * (1.0 - 0.5 * f));
    float2 w1 = 1.0 + f * f * (-2.5 + 1.5 * f);
    float2 w2 = f * (0.5 + f * (2.0 - 1.5 * f));
    float2 w3 = f * f * (-0.5 + 0.5 * f);
    float2 w12 = w1 + w2;
    float2 uv0 = (center - 1.0) / size;
    float2 uv3 = (center + 2.0) / size;
    float2 uv12 = (center + w2 / w12) / size;
    float4 sum = SAMPLE_TEXTURE2D_LOD(_CloudPicture, sampler_CloudPicture_linear_clamp, uv12, 0.0) * (w12.x * w12.y);
    sum += SAMPLE_TEXTURE2D_LOD(_CloudPicture, sampler_CloudPicture_linear_clamp, float2(uv0.x, uv12.y), 0.0) * (w0.x * w12.y);
    sum += SAMPLE_TEXTURE2D_LOD(_CloudPicture, sampler_CloudPicture_linear_clamp, float2(uv3.x, uv12.y), 0.0) * (w3.x * w12.y);
    sum += SAMPLE_TEXTURE2D_LOD(_CloudPicture, sampler_CloudPicture_linear_clamp, float2(uv12.x, uv0.y), 0.0) * (w12.x * w0.y);
    sum += SAMPLE_TEXTURE2D_LOD(_CloudPicture, sampler_CloudPicture_linear_clamp, float2(uv12.x, uv3.y), 0.0) * (w12.x * w3.y);
    float total = w12.x * w12.y + (w0.x + w3.x) * w12.y + w12.x * (w0.y + w3.y);
    sum /= total;
    return float4(max(sum.rgb, 0.0), saturate(sum.a));
}

// The clouds between the camera and land at a distance: premultiplied light, a = part of the land that stays visible.
float4 GetCloudsInFront(float3 direction, float landKm)
{
    if (landKm < _CloudPictureSize.z) return float4(0.0, 0.0, 0.0, 1.0);

    float2 uv = GetCloudPictureUv(direction);
    float4 cloud = SampleCloudPicture(uv);
    if (cloud.a > 0.999) return float4(0.0, 0.0, 0.0, 1.0);

    float2 distance = SAMPLE_TEXTURE2D_LOD(_CloudPictureDistance, sampler_CloudPicture_linear_clamp, uv, 0.0).xy;
    // Land distance / cloud distance. A soft change: land that rises through a cloud has no hard line.
    float front = smoothstep(0.9, 1.15, landKm * distance.y / max(distance.x, 1e-3));
    return float4(cloud.rgb * front, lerp(1.0, cloud.a, front));
}

#endif
