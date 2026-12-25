#ifndef LOOGA_GI_LEAF
#define LOOGA_GI_LEAF

// The thin leaf mark of the global illumination. LoogaGiFlatNormals.compute reads it from the G-buffer (PackLoogaThinLeafStrength in
// LoogaLightingHelpers.hlsl) and stores it in the alpha of the flat normals, so each pass reads one texture.

#include "Packages/com.loogasoft.loogagraphicspro/Includes/LoogaScatteringPacking.hlsl"

// The part of the ambient occlusion that a leaf takes, as in Unreal. Keep in sync with LOOGA_GI_LEAF_OCCLUSION in LoogaLightingPass.hlsl.
#define GI_LEAF_OCCLUSION 0.7f

// The mark of a pixel from the alpha of GBuffer0 and the green of GBuffer1, 0 to 1. 0 = no leaf.
float GiPackLeafMark(float materialFlags, float specularGreen)
{
    // Keep in sync with LOOGA_MATERIAL_FLAG_MARKER (128) and kMaterialFlagSpecularSetup (8).
    const uint flags = uint(materialFlags * 255.0f + 0.5f);
    if ((flags & 136u) != 128u)
        return 0.0f;

    return float(uint(specularGreen * 255.0f + 0.5f) & 127u) / 127.0f;
}

// How much light goes through the leaf, relative to the light that its front reflects.
float GiLeafStrength(float mark)
{
    return mark * LOOGA_THIN_LEAF_STRENGTH_RANGE;
}

#endif
