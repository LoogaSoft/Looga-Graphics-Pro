#ifndef LOOGA_GI_RAY_SCENE
#define LOOGA_GI_RAY_SCENE

// The hit data of the ray scene (GiRayScene.cs). A ray reads no texture: each triangle has one normal, one
// color and one emission.

// Keep in sync with GiRayScene.InstanceData.
struct GiInstance
{
    // The rows of the matrix that turns object normals to world space, in xyz.
    float3 normalRow0;
    uint triangleStart;
    float3 normalRow1;
    uint flags;
    float3 normalRow2;
    float padding;
};

struct GiSurface
{
    float3 position;
    // The normal on the side of the ray.
    float3 normal;
    float3 albedo;
    // The light that the surface gives off, as a radiance.
    float3 emission;
    // The surface is a leaf: both sides are valid, and a part of the light goes through.
    bool leaf;
    // The ray hit the back of a solid surface, so its origin is inside an object.
    bool inside;
};

#define GI_TRIANGLE_LEAF 1u

StructuredBuffer<GiInstance> _GiInstances;
// x = the octahedral normal in object space (2 x 16 bits), y = the square root of the albedo (3 x 8 bits) and the flags,
// z = the emission (3 x 8 bits) and its exponent (GiProxyData.Pack).
StructuredBuffer<uint3> _GiTriangles;

float3 GiUnpackNormal(uint packed)
{
    const float2 f = float2(packed & 0xFFFFu, packed >> 16) * (2.0 / 65535.0) - 1.0;
    float3 n = float3(f, 1.0 - abs(f.x) - abs(f.y));
    const float t = saturate(-n.z);
    n.x += n.x >= 0.0 ? -t : t;
    n.y += n.y >= 0.0 ? -t : t;
    return normalize(n);
}

float3 GiUnpackEmission(uint packed)
{
    const float3 bits = float3(packed & 255u, (packed >> 8) & 255u, (packed >> 16) & 255u);
    return packed == 0u ? 0.0 : bits * (exp2(float(packed >> 24) - 128.0) / 255.0);
}

GiSurface GiLoadSurface(UnifiedRT::Hit hit, UnifiedRT::Ray ray)
{
    const GiInstance instance = _GiInstances[hit.instanceID];
    const uint3 data = _GiTriangles[instance.triangleStart + hit.primitiveIndex];
    const float3 normalOS = GiUnpackNormal(data.x);
    const float3 root = float3(data.y & 255u, (data.y >> 8) & 255u, (data.y >> 16) & 255u) * (1.0 / 255.0);

    GiSurface surface;
    surface.position = ray.origin + ray.direction * hit.hitDistance;
    surface.normal = normalize(float3(dot(instance.normalRow0, normalOS), dot(instance.normalRow1, normalOS),
        dot(instance.normalRow2, normalOS)));
    surface.albedo = root * root;
    surface.emission = GiUnpackEmission(data.z);
    surface.leaf = ((data.y >> 24) & GI_TRIANGLE_LEAF) != 0u;
    const bool back = dot(ray.direction, surface.normal) > 0.0;
    surface.inside = back && !surface.leaf;
    surface.normal = back ? -surface.normal : surface.normal;
    return surface;
}

#endif
