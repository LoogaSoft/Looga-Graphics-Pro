// Looga virtual geometry with 64-bit atomics: the hardware visibility raster into the visibility buffer, and the depth
// of the software raster into the depth buffer. The software raster (LoogaVgRaster.compute) writes the same buffer, so
// no visibility render texture and no merge draw are necessary. VgCameraRenderer uses this shader only when the GPU
// supports it. A separate shader keeps the main shader valid on GPUs without 64-bit atomics.
Shader "Hidden/Looga/Virtual Geometry Atomic"
{
    SubShader
    {
        Tags { "RenderPipeline" = "UniversalPipeline" }

        HLSLINCLUDE
        #pragma target 4.5
        #pragma use_dxc
        #pragma require int64bufferatomics
        #include "Packages/com.unity.render-pipelines.universal/ShaderLibrary/Core.hlsl"
        #include "Packages/com.loogasoft.loogagraphicspro/VirtualGeometry/Rendering/ShaderLibrary/LoogaVgData.hlsl"

        ByteAddressBuffer _VgVisible;
        // The pixels in one row of the visibility buffer.
        uint _VgRasterWidth;
        ENDHLSL

        // Hardware visibility raster (LoogaVgVisibility.hlsl). Each fragment that passes the early depth test writes
        // InterlockedMax64(depth << 32 | id) into the visibility buffer (reversed Z: a larger depth is nearer), as the
        // software raster does. The depth buffer keeps the hardware depth for the depth test.
        Pass
        {
            Name "VgVisibilityAtomic"
            ZWrite On
            ZTest LEqual
            ColorMask 0
            Cull Back

            HLSLPROGRAM
            #pragma vertex VgVisibilityVertex
            #pragma fragment VgVisibilityAtomicFragment
            // Plant fade Dissolve (LoogaVgPlantFade.hlsl, VgCameraRenderer.PlantFade).
            #pragma multi_compile _ VG_PLANT_DISSOLVE
            #define VG_POSITION_INTERPOLATION noperspective centroid

            #include "Packages/com.loogasoft.loogagraphicspro/VirtualGeometry/Rendering/ShaderLibrary/LoogaVgVisibility.hlsl"

            // One 64-bit value for each pixel: low word = id, high word = depth bits. VgCameraRenderer binds it with
            // SetRandomWriteTarget(1).
            RWStructuredBuffer<uint64_t> _VgVisibilityTarget : register(u1);

        #if defined(VG_PLANT_DISSOLVE)
            // Dissolve: a left out pixel must not write its depth (early depth would write it before the shader leaves
            // it out, and hide what is behind). It writes the far depth instead, which never passes the depth test, so
            // the depth buffer keeps its value. The conservative depth output keeps the early depth test (the output is
            // never nearer than the interpolated depth; reversed Z: never larger).
            void VgVisibilityAtomicFragment(VgVisibilityVaryings input, out float depth : SV_DepthLessEqual)
            {
                uint2 pixel = (uint2)input.positionCS.xy;
                if (input.fade < 1.0 && VgPlantDissolveSkip(pixel, input.fade))
                {
                    depth = 0.0;
                    return;
                }
                depth = input.positionCS.z;
                uint64_t packed = ((uint64_t)asuint(input.positionCS.z) << 32) | (uint64_t)input.id;
                InterlockedMax(_VgVisibilityTarget[pixel.y * _VgRasterWidth + pixel.x], packed);
            }
        #else
            [earlydepthstencil]
            void VgVisibilityAtomicFragment(VgVisibilityVaryings input)
            {
                uint2 pixel = (uint2)input.positionCS.xy;
                uint64_t packed = ((uint64_t)asuint(input.positionCS.z) << 32) | (uint64_t)input.id;
                InterlockedMax(_VgVisibilityTarget[pixel.y * _VgRasterWidth + pixel.x], packed);
            }
        #endif
            ENDHLSL
        }

        // Writes the depth of the visibility buffer into the depth buffer where the software raster is nearer than the
        // hardware raster. The Hi-Z pyramid, the post pass and the later URP passes read that depth.
        Pass
        {
            Name "VgDepthEmit"
            ZWrite On
            ZTest LEqual
            ColorMask 0
            Cull Off

            HLSLPROGRAM
            #pragma vertex VgFullScreenVertex
            #pragma fragment VgDepthEmitFragment

            StructuredBuffer<uint2> _VgRasterTarget;

            float4 VgFullScreenVertex(uint vertexId : SV_VertexID) : SV_POSITION
            {
                return GetFullScreenTriangleVertexPosition(vertexId);
            }

            float VgDepthEmitFragment(float4 pixel : SV_POSITION) : SV_Depth
            {
                uint2 packed = _VgRasterTarget[(uint)pixel.y * _VgRasterWidth + (uint)pixel.x];
                if (packed.y == 0u) discard;

                return asfloat(packed.y);
            }
            ENDHLSL
        }
    }
}
