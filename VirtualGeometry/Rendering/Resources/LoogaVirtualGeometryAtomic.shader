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

            #include "Packages/com.loogasoft.loogagraphicspro/VirtualGeometry/Rendering/ShaderLibrary/LoogaVgVisibility.hlsl"

            // One 64-bit value for each pixel: low word = id, high word = depth bits. VgCameraRenderer binds it with
            // SetRandomWriteTarget(1).
            RWStructuredBuffer<uint64_t> _VgVisibilityTarget : register(u1);

            [earlydepthstencil]
            void VgVisibilityAtomicFragment(VgVisibilityVaryings input)
            {
                uint2 pixel = (uint2)input.positionCS.xy;
                uint64_t packed = ((uint64_t)asuint(input.positionCS.z) << 32) | (uint64_t)input.id;
                InterlockedMax(_VgVisibilityTarget[pixel.y * _VgRasterWidth + pixel.x], packed);
            }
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
