// The "VgShadeCopy" pass of the Looga foliage shaders: writes the G-buffer values of the compute shading
// (LoogaFoliageVgShadeKernel.hlsl) of one material bin into the G-buffer. Same draws and render state as the VgResolve
// pass (tile quads of the bin, ZTest Equal with the visibility depth, the stencil of the material), but no material
// work. Include it with #include_with_pragmas inside the pass. No include guard: pragmas must stay outside preprocessor
// conditions.
#pragma target 4.5
#pragma vertex VgResolveVertex
#pragma fragment LoogaFoliageVgShadeCopyFragment
#pragma multi_compile_fragment _ _RENDER_PASS_ENABLED
#pragma multi_compile_fragment _ _GBUFFER_NORMALS_OCT
#include "Packages/com.unity.render-pipelines.universal/ShaderLibrary/Core.hlsl"
#include "Packages/com.loogasoft.loogagraphicspro/Includes/LoogaLightingHelpers.hlsl"
#include "Packages/com.loogasoft.loogagraphicspro/VirtualGeometry/Rendering/ShaderLibrary/LoogaVgResolve.hlsl"
#include "LoogaFoliageVgShadeTarget.hlsl"

#ifndef LOOGA_FOLIAGE_VG_SHADE_COPY_PASS_INCLUDED
#define LOOGA_FOLIAGE_VG_SHADE_COPY_PASS_INCLUDED

LoogaGBufferOutput LoogaFoliageVgShadeCopyFragment(float4 pixel : SV_POSITION, out float depth : SV_Depth)
{
    // The tile classification gives the bin of each pixel (_VgPixelBins): 0 = no virtual geometry.
    uint2 id = (uint2)pixel.xy;
    uint binCode = _VgPixelBins.Load(int3(id, 0));
    if (binCode == 0u || (binCode & 511u) - 1u != _VgResolveBin) discard;

    depth = asfloat(VgLoadVisibility(id).y);
    LoogaGBufferOutput output = LoogaVgShadeLoad(id);
    // The compute shading supports no shadow mask and no rendering layers (VgComputeShading uses the resolve pass then).
    FillLoogaGBufferExtraOutputs(output, depth, half4(1.0h, 1.0h, 1.0h, 1.0h));
    return output;
}

#endif
