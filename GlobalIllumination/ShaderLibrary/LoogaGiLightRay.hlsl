#ifndef LOOGA_GI_LIGHT_RAY
#define LOOGA_GI_LIGHT_RAY

// A shadow ray from a visible surface to a local light, against the ray scene. Include the ray scene and TraceRayInline first.

// The light source can be inside its own mesh, so the ray stops before it (GiPlacedLights in LoogaGiEstimate.compute).
#define GI_LIGHT_CLEARANCE 0.25

// The surface normal from the positions of the neighbour pixels, on the side of the camera. Each axis takes the nearer one.
float3 GiNormalFromNeighbours(float3 center, float3 right, float3 left, float3 up, float3 down, float3 cameraPosition)
{
    right -= center;
    left = center - left;
    up -= center;
    down = center - down;
    const float3 alongX = dot(right, right) < dot(left, left) ? right : left;
    const float3 alongY = dot(up, up) < dot(down, down) ? up : down;
    const float3 normal = SafeNormalize(cross(alongX, alongY));
    return dot(normal, cameraPosition - center) < 0.0 ? -normal : normal;
}

UnifiedRT::Hit GiTraceInline(UnifiedRT::RayTracingAccelStruct accel, UnifiedRT::Ray ray, uint flags)
{
    return UnifiedRT::TraceRayInline(0u, 0u, accel, 0xFFu, ray, UnifiedRT::kRayFlagForceOpaque | flags);
}

// proxyError is the largest distance between a surface and its simplified mesh.
bool GiLightReaches(UnifiedRT::RayTracingAccelStruct accel, float3 position, float3 normal, float3 lightPosition,
    float3 cameraPosition, float proxyError)
{
    const float3 offset = lightPosition - position;
    const float distance = length(offset);

    UnifiedRT::Ray ray;
    ray.direction = offset / max(distance, 0.001);
    // Light can come through a leaf from behind, so the ray starts on the side of the light.
    const float side = dot(normal, ray.direction) >= 0.0 ? 1.0 : -1.0;
    const float clearance = 0.01 + 0.0005 * length(position - cameraPosition);
    ray.origin = position + normal * (side * clearance);
    ray.tMin = 0.0;
    ray.tMax = max(distance - GI_LIGHT_CLEARANCE, 0.01);

    const UnifiedRT::Hit hit = GiTraceInline(accel, ray, UnifiedRT::kRayFlagNone);
    if (!hit.IsValid())
        return true;

    const GiSurface surface = GiLoadSurface(hit, ray);
    if (!surface.inside || hit.hitDistance >= proxyError)
        return false;

    // The pixel is below the simplified mesh of its own surface: the ray goes on from the outside of that mesh.
    ray.tMin = hit.hitDistance + clearance;
    return ray.tMin >= ray.tMax ||
        !GiTraceInline(accel, ray, UnifiedRT::kRayFlagAcceptFirstHitAndEndSearch).IsValid();
}

#endif
