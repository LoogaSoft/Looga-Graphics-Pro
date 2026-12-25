// Adapted from the surface cache of Unity's Core Render Pipeline package (com.unity.render-pipelines.core 17.7),
// Unity Companion License. See Third Party Notices.md.
#ifndef LOOGA_GI_REQUESTS
#define LOOGA_GI_REQUESTS

struct PatchAllocationRequest
{
    float3 position;
    float3 normal;
};

static const uint PatchAllocationRequestMax = 1024;

#endif
