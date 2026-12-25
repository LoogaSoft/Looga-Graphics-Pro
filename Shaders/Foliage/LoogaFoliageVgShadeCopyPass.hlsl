// The "VgShadeCopy" pass of the Looga foliage shaders: writes the G-buffer values of the compute shading
// (LoogaFoliageVgShadeKernel.hlsl) of one material bin into the G-buffer. Same draws and render state as the VgResolve
// pass (tile quads of the bin, ZTest Equal with the visibility depth, the stencil of the material), but no material
// work. One draw can write all the bins that shade in compute (_VgResolveBin = VG_SHADE_COPY_ALL_BINS): each shader with
// this pass must have the same stencil in it. Include it with #include_with_pragmas inside the pass. No include guard: pragmas must stay outside preprocessor
// conditions.
#pragma target 4.5
#pragma vertex LoogaFoliageVgShadeCopyVertex
#pragma fragment LoogaFoliageVgShadeCopyFragment
#pragma multi_compile_fragment _ _RENDER_PASS_ENABLED
#pragma multi_compile_fragment _ _GBUFFER_NORMALS_OCT
#include "Packages/com.unity.render-pipelines.universal/ShaderLibrary/Core.hlsl"
#include "Packages/com.loogasoft.loogagraphicspro/Includes/LoogaLightingHelpers.hlsl"
#include "Packages/com.loogasoft.loogagraphicspro/VirtualGeometry/Rendering/ShaderLibrary/LoogaVgResolve.hlsl"
#include "LoogaFoliageVgShadeTarget.hlsl"

#ifndef LOOGA_FOLIAGE_VG_SHADE_COPY_PASS_INCLUDED
#define LOOGA_FOLIAGE_VG_SHADE_COPY_PASS_INCLUDED

// VgComputeShading.AllBins.
#define VG_SHADE_COPY_ALL_BINS 256u
// One bit for each bin that shades in compute, 16 bits in each float.
float4 _VgShadeCopyBins[4];
// The pixels that take the values of a neighbor (LoogaVgClassify.compute VgShareShading). _VgShadeShared = 0: none.
Texture2D<uint> _VgShadeBins;
uint _VgShadeShared;

// The pixel whose shading a pixel takes.
uint2 LoogaFoliageVgShadeSource(uint2 id)
{
    uint shadeBin = _VgShadeShared != 0u ? _VgShadeBins.Load(int3(id, 0)) : 1u;
    return (shadeBin & 511u) != 0u ? id : id ^ uint2((shadeBin >> 9) & 1u, (shadeBin >> 10) & 1u);
}

float4 LoogaFoliageVgShadeCopyVertex(uint vertexId : SV_VertexID, uint instanceId : SV_InstanceID) : SV_POSITION
{
    if (_VgResolveBin == VG_SHADE_COPY_ALL_BINS) return GetFullScreenTriangleVertexPosition(vertexId);
    return VgResolveVertex(vertexId, instanceId);
}

bool LoogaFoliageVgCopiesBin(uint bin)
{
    if (_VgResolveBin != VG_SHADE_COPY_ALL_BINS) return bin == _VgResolveBin;
    uint bits = (uint)_VgShadeCopyBins[bin >> 6][(bin >> 4) & 3u];
    return ((bits >> (bin & 15u)) & 1u) != 0u;
}

LoogaGBufferOutput LoogaFoliageVgShadeCopyFragment(float4 pixel : SV_POSITION, out float depth : SV_Depth)
{
    // The tile classification gives the bin of each pixel (_VgPixelBins): 0 = no virtual geometry.
    uint2 id = (uint2)pixel.xy;
    uint binCode = _VgPixelBins.Load(int3(id, 0));
    if (binCode == 0u || !LoogaFoliageVgCopiesBin((binCode & 511u) - 1u)) discard;

    depth = asfloat(VgLoadVisibility(id).y);
    LoogaGBufferOutput output = LoogaVgShadeLoad(LoogaFoliageVgShadeSource(id));
    // The compute shading supports no shadow mask and no rendering layers (VgComputeShading uses the resolve pass then).
    FillLoogaGBufferExtraOutputs(output, depth, half4(1.0h, 1.0h, 1.0h, 1.0h));
    return output;
}

#endif
