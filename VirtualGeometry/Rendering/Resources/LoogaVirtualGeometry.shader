// Looga virtual geometry: the visibility raster of the selected clusters, the shadow caster of the Looga Shadows views,
// the copy of the visibility depth into the camera depth texture, and the debug views. VgCameraRenderer draws these
// passes.
Shader "Hidden/Looga/Virtual Geometry"
{
    SubShader
    {
        Tags { "RenderPipeline" = "UniversalPipeline" }

        HLSLINCLUDE
        #pragma target 4.5
        #include "Packages/com.unity.render-pipelines.universal/ShaderLibrary/Core.hlsl"
        #include "Packages/com.loogasoft.loogagraphicspro/VirtualGeometry/Rendering/ShaderLibrary/LoogaVgData.hlsl"

        ByteAddressBuffer _VgVisible;

        // A small integer hash for the debug colors.
        half3 VgHashColor(uint key)
        {
            uint hash = key * 747796405u + 2891336453u;
            hash = ((hash >> ((hash >> 28u) + 4u)) ^ hash) * 277803737u;
            hash = (hash >> 22u) ^ hash;
            return half3(hash & 255u, (hash >> 8) & 255u, (hash >> 16) & 255u) / 255.0h;
        }
        ENDHLSL

        // Visibility raster into a render texture (GPUs without 64-bit atomics, LoogaVgVisibility.hlsl): the color target
        // gets the pixel id and the depth bits, the depth target gets the depth. With 64-bit atomics the hardware raster
        // writes the visibility buffer instead (Hidden/Looga/Virtual Geometry Atomic).
        Pass
        {
            Name "VgVisibility"
            ZWrite On
            ZTest LEqual
            Cull Back

            HLSLPROGRAM
            #pragma vertex VgVisibilityVertex
            #pragma fragment VgVisibilityFragment
            // Plant fade Dissolve (LoogaVgPlantFade.hlsl, VgCameraRenderer.PlantFade).
            #pragma multi_compile _ VG_PLANT_DISSOLVE

            #include "Packages/com.loogasoft.loogagraphicspro/VirtualGeometry/Rendering/ShaderLibrary/LoogaVgVisibility.hlsl"

            uint2 VgVisibilityFragment(VgVisibilityVaryings input) : SV_Target
            {
            #if defined(VG_PLANT_DISSOLVE)
                if (input.fade < 1.0 && VgPlantDissolveSkip((uint2)input.positionCS.xy, input.fade)) discard;
            #endif
                return uint2(input.id, asuint(input.positionCS.z));
            }
            ENDHLSL
        }

        // Shadow caster of the Looga Shadows views (VgShadowCaster): one draw instance for each cluster of the list.
        // Looga Shadows sets the view, the caster bias (_ShadowBias), the light direction and the hardware depth bias.
        // The bias is ApplyShadowBias of URP, except that a surface turned away from the light gets no normal inset (NdotL
        // already darkens it). With VG_SHADOW_ALONG_LIGHT the vertex moves along the light only: split normals on hard
        // edges then keep the copies of an edge together.
        Pass
        {
            Name "VgShadowCaster"
            ZWrite On
            ZTest LEqual
            ColorMask 0
            Cull Back

            HLSLPROGRAM
            #pragma vertex VgShadowVertex
            #pragma fragment VgShadowFragment
            #include "Packages/com.loogasoft.loogagraphicspro/VirtualGeometry/Rendering/ShaderLibrary/LoogaVgShadowCaster.hlsl"

            struct VgShadowVaryings
            {
                float4 positionCS : SV_POSITION;
                // The shadow dissolve amount of the plant fade (LoogaVgPlantFade.hlsl VgShadowFadeAmount).
                nointerpolation float fade : TEXCOORD0;
            };

            VgShadowVaryings VgShadowVertex(uint vertexId : SV_VertexID, uint instanceId : SV_InstanceID)
            {
                VgShadowVaryings output;
                output.positionCS = VgShadowCasterCorner(vertexId, instanceId, output.fade);
                return output;
            }

            half4 VgShadowFragment(VgShadowVaryings input) : SV_Target
            {
                if (input.fade < 1.0 && VgShadowDissolveSkip((int2)input.positionCS.xy, input.fade)) discard;
                return 0;
            }
            ENDHLSL
        }

        // Shadow caster of the Looga Shadows static pages (VgShadowCaster.DrawShadowPages, stage V step 3): the corners of
        // VgShadowCaster with the page write transforms of LoogaShadowPageWrite.hlsl, which the scene casters' page writes
        // use too. Each pixel adds the bias of the hardware raster and writes its depth into its static page with an
        // atomic. Looga Shadows binds the pool, the page lookup and the levels; each draw sets _LoogaPageWriteLevel.
        Pass
        {
            Name "VgShadowPages"
            ZWrite Off
            ZTest Always
            ColorMask 0
            Cull Back

            HLSLPROGRAM
            #pragma vertex VgShadowPagesVertex
            #pragma fragment VgShadowPagesFragment
            #include "Packages/com.loogasoft.loogagraphicspro/Shadows/Runtime/Shaders/LoogaShadowPageWrite.hlsl"
            #include "Packages/com.loogasoft.loogagraphicspro/VirtualGeometry/Rendering/ShaderLibrary/LoogaVgShadowCaster.hlsl"

            struct VgShadowPagesVaryings
            {
                float4 positionCS : SV_POSITION;
                // The shadow dissolve amount of the plant fade (LoogaVgPlantFade.hlsl VgShadowFadeAmount).
                nointerpolation float fade : TEXCOORD0;
            };

            VgShadowPagesVaryings VgShadowPagesVertex(uint vertexId : SV_VertexID, uint instanceId : SV_InstanceID)
            {
                LoogaPageWriteSetLevel((uint)_LoogaPageWriteLevel);
                VgShadowPagesVaryings output;
                output.positionCS = VgShadowCasterCorner(vertexId, instanceId, output.fade);
                return output;
            }

            void VgShadowPagesFragment(VgShadowPagesVaryings input)
            {
                LoogaPageWriteSetLevel((uint)_LoogaPageWriteLevel);
                // The bias first: it uses screen-space derivatives.
                float bias = LoogaShadowPageWriteBias(input.positionCS.z);
                if (input.fade < 1.0 && VgShadowDissolveSkip(LoogaPageWriteGlobalTexel(input.positionCS), input.fade)) return;
                LoogaShadowPageWrite(input.positionCS, bias);
            }
            ENDHLSL
        }

        // Voxel brick casters of the Looga Shadows views (VgShadowCaster, LoogaVgShadowBricks.hlsl): one draw instance for
        // each brick of the brick list; each texel of the light-facing box faces marches the light ray through the brick
        // and writes the depth of the voxel where it stops. VgShadowCaster draws the list once (occupied voxels are solid,
        // as Unreal Nanite voxels).
        Pass
        {
            Name "VgShadowBricks"
            ZWrite On
            ZTest LEqual
            ColorMask 0
            // The indexed box draws one side (LoogaVgShadowBricks.hlsl _VgBrickIndexed): either side marches from
            // outside the brick grid on the light side, so the side does not change the caster depth.
            Cull Back

            HLSLPROGRAM
            #pragma vertex VgShadowBricksVertex
            #pragma fragment VgShadowBricksFragment
            #include "Packages/com.loogasoft.loogagraphicspro/VirtualGeometry/Rendering/ShaderLibrary/LoogaVgShadowBricks.hlsl"

            VgShadowBrickVaryings VgShadowBricksVertex(uint vertexId : SV_VertexID, uint instanceId : SV_InstanceID)
            {
                return VgShadowBrickVertex(vertexId, instanceId);
            }

            float VgShadowBricksFragment(VgShadowBrickVaryings input) : SV_Depth
            {
                float4 positionCS;
                if (input.fade < 1.0 && VgShadowDissolveSkip((int2)input.positionCS.xy, input.fade)) discard;
                if (!VgShadowBrickHit(input, positionCS)) discard;

                return positionCS.z / positionCS.w;
            }
            ENDHLSL
        }

        // Voxel brick casters of the Looga Shadows static pages (VgShadowCaster.DrawShadowPages): the casters of
        // VgShadowBricks with the page write transforms of LoogaShadowPageWrite.hlsl. The bias is the constant part of
        // the hardware depth bias (a voxel has no slope).
        Pass
        {
            Name "VgShadowPagesBricks"
            ZWrite Off
            ZTest Always
            ColorMask 0
            Cull Back

            HLSLPROGRAM
            #pragma vertex VgShadowPagesBricksVertex
            #pragma fragment VgShadowPagesBricksFragment
            #include "Packages/com.loogasoft.loogagraphicspro/Shadows/Runtime/Shaders/LoogaShadowPageWrite.hlsl"
            #include "Packages/com.loogasoft.loogagraphicspro/VirtualGeometry/Rendering/ShaderLibrary/LoogaVgShadowBricks.hlsl"

            VgShadowBrickVaryings VgShadowPagesBricksVertex(uint vertexId : SV_VertexID, uint instanceId : SV_InstanceID)
            {
                LoogaPageWriteSetLevel((uint)_LoogaPageWriteLevel);
                return VgShadowBrickVertex(vertexId, instanceId);
            }

            void VgShadowPagesBricksFragment(VgShadowBrickVaryings input)
            {
                LoogaPageWriteSetLevel((uint)_LoogaPageWriteLevel);
                if (input.fade < 1.0 && VgShadowDissolveSkip(LoogaPageWriteGlobalTexel(input.positionCS), input.fade)) return;
                VgShadowBrickWritePage(input);
            }
            ENDHLSL
        }

        // Shadow software raster merge (VgShadowCaster, LoogaVgShadowRaster.compute): one quad for each listed bin of the
        // view writes the depth of its block where a caster is, with the depth test against the hardware casters. Looga
        // Shadows sets the tile viewport; the depth bias is 0 during the merge (the depths already carry it).
        Pass
        {
            Name "VgShadowMerge"
            ZWrite On
            ZTest LEqual
            ColorMask 0
            Cull Off

            HLSLPROGRAM
            #pragma vertex VgShadowMergeVertex
            #pragma fragment VgShadowMergeFragment

            #define VG_SHADOW_BIN 32u
            #define VG_SHADOW_BLOCK_WORDS 1024u

            // The listed bins of all views: two words each (x | y << 16, block).
            ByteAddressBuffer _VgShadowBinList;
            ByteAddressBuffer _VgShadowPool;
            // xy = the tile origin in target pixels, z = the tile size, w = the first list word of the view.
            float4 _VgShadowMergeTile;

            struct VgShadowMergeVaryings
            {
                float4 positionCS : SV_POSITION;
                nointerpolation uint2 bin : TEXCOORD0;
            };

            // Corners (0, 0), (1, 0), (0, 1) and (1, 0), (1, 1), (0, 1). Clip y = +1 is texel row 0 (D3D viewport).
            VgShadowMergeVaryings VgShadowMergeVertex(uint vertexId : SV_VertexID, uint instanceId : SV_InstanceID)
            {
                uint2 item = _VgShadowBinList.Load2(((uint)_VgShadowMergeTile.w + instanceId * 2u) * 4u);
                uint corner = vertexId < 3u ? vertexId : vertexId - 2u;
                float2 offset = float2(corner == 1u || corner == 3u ? 1.0 : 0.0, corner >= 2u ? 1.0 : 0.0);
                float2 texel = (float2(item.x & 0xFFFFu, item.x >> 16) + offset) * VG_SHADOW_BIN;
                VgShadowMergeVaryings output;
                output.positionCS = float4(texel.x / _VgShadowMergeTile.z * 2.0 - 1.0,
                    1.0 - texel.y / _VgShadowMergeTile.z * 2.0, 0.5, 1.0);
                output.bin = item;
                return output;
            }

            float VgShadowMergeFragment(VgShadowMergeVaryings input) : SV_Depth
            {
                uint2 texel = (uint2)(input.positionCS.xy - _VgShadowMergeTile.xy);
                uint2 local = texel - uint2(input.bin.x & 0xFFFFu, input.bin.x >> 16) * VG_SHADOW_BIN;
                if (any(local >= VG_SHADOW_BIN)) discard;

                uint bits = _VgShadowPool.Load((input.bin.y * VG_SHADOW_BLOCK_WORDS + local.y * VG_SHADOW_BIN + local.x) * 4u);
                if (bits == 0u) discard;

                return asfloat(bits);
            }
            ENDHLSL
        }

        // Copies the visibility depth as a color value into a separate camera depth texture (written by the depth
        // prepass), which screen-space effects read. ZTest Equal against the depth attachment keeps only pixels where
        // the clusters are in front.
        Pass
        {
            Name "VgDepthCopy"
            ZWrite Off
            ZTest Equal
            ColorMask R
            Cull Off

            HLSLPROGRAM
            #pragma vertex VgFullScreenVertex
            #pragma fragment VgDepthCopyFragment

            float4 VgFullScreenVertex(uint vertexId : SV_VertexID) : SV_POSITION
            {
                return GetFullScreenTriangleVertexPosition(vertexId);
            }

            float VgDepthCopyFragment(float4 pixel : SV_POSITION, out float depth : SV_Depth) : SV_Target
            {
                uint2 visibility = VgLoadVisibility((uint2)pixel.xy);
                if (visibility.x == 0u) discard;

                depth = asfloat(visibility.y);
                return depth;
            }
            ENDHLSL
        }

        // Render texture mode: merges the software raster buffer (LoogaVgRaster.compute) into the visibility target and
        // the depth. The depth test keeps the nearer of the software and the hardware raster.
        Pass
        {
            Name "VgMerge"
            ZWrite On
            ZTest LEqual
            Cull Off

            HLSLPROGRAM
            #pragma vertex VgFullScreenVertex
            #pragma fragment VgMergeFragment

            // One 64-bit value for each pixel: x = id, y = device depth bits. Zero = empty.
            StructuredBuffer<uint2> _VgRasterTarget;
            uint _VgRasterWidth;

            float4 VgFullScreenVertex(uint vertexId : SV_VertexID) : SV_POSITION
            {
                return GetFullScreenTriangleVertexPosition(vertexId);
            }

            uint2 VgMergeFragment(float4 pixel : SV_POSITION, out float depth : SV_Depth) : SV_Target
            {
                uint2 packed = _VgRasterTarget[(uint)pixel.y * _VgRasterWidth + (uint)pixel.x];
                if (packed.y == 0u) discard;

                depth = asfloat(packed.y);
                return packed;
            }
            ENDHLSL
        }

        // Shared raster target (VgCameraRenderer.SharedRasterTarget): the start value of the visibility target before the
        // rasters, no id and the depth of the scene so far (for example a depth prepass). The software raster then keeps
        // only what is nearer.
        Pass
        {
            Name "VgSeedVisibility"
            ZWrite Off
            ZTest Always
            Cull Off

            HLSLPROGRAM
            #pragma vertex VgFullScreenVertex
            #pragma fragment VgSeedFragment

            Texture2D<float> _VgSeedDepth;

            float4 VgFullScreenVertex(uint vertexId : SV_VertexID) : SV_POSITION
            {
                return GetFullScreenTriangleVertexPosition(vertexId);
            }

            uint2 VgSeedFragment(float4 pixel : SV_POSITION) : SV_Target
            {
                return uint2(0u, asuint(_VgSeedDepth.Load(int3((int2)pixel.xy, 0))));
            }
            ENDHLSL
        }

        // Shared raster target: the software raster wrote the visibility target itself, so only its depth is missing.
        Pass
        {
            Name "VgSharedDepth"
            ZWrite On
            ZTest LEqual
            ColorMask 0
            Cull Off

            HLSLPROGRAM
            #pragma vertex VgFullScreenVertex
            #pragma fragment VgSharedDepthFragment

            Texture2D<uint2> _VgSharedVisibility;

            float4 VgFullScreenVertex(uint vertexId : SV_VertexID) : SV_POSITION
            {
                return GetFullScreenTriangleVertexPosition(vertexId);
            }

            float VgSharedDepthFragment(float4 pixel : SV_POSITION) : SV_Depth
            {
                uint2 visibility = _VgSharedVisibility.Load(int3((int2)pixel.xy, 0));
                if (visibility.x == 0u) discard;

                return asfloat(visibility.y);
            }
            ENDHLSL
        }

        // The motion vectors of the pixels of moving wind instances, over the camera motion that URP wrote (VgCameraRenderer
        // MotionPass). ZTest Equal with the visibility depth skips the pixels that later geometry covers.
        Pass
        {
            Name "VgMotion"
            ZWrite Off
            ZTest Equal
            Cull Off
            ColorMask RG

            HLSLPROGRAM
            #pragma vertex VgFullScreenVertex
            #pragma fragment VgMotionFragment
            #include "Packages/com.loogasoft.loogagraphicspro/VirtualGeometry/Rendering/ShaderLibrary/LoogaVgMotion.hlsl"

            float4 VgFullScreenVertex(uint vertexId : SV_VertexID) : SV_POSITION
            {
                return GetFullScreenTriangleVertexPosition(vertexId);
            }

            float4 VgMotionFragment(float4 pixel : SV_POSITION, out float depth : SV_Depth) : SV_Target
            {
                float2 motion;
                if (!VgLoadMotion(pixel.xy, depth, motion)) discard;

                return float4(motion, 0.0, 0.0);
            }
            ENDHLSL
        }

        // Lights of URP only (a camera without the Looga lighting pass). The Looga materials write both material bits of the
        // stencil (96), which the Looga lighting pass reads as a Looga surface. URP lights only Lit (32) or Simple Lit (64)
        // pixels. For mesh draws the G-buffer pass of URP sets Lit itself; this pass does it for the virtual geometry.
        Pass
        {
            Name "VgUrpLit"
            ZWrite Off
            ZTest Always
            Cull Off
            ColorMask 0
            Stencil
            {
                Ref 96
                ReadMask 96
                WriteMask 64
                Comp Equal
                Pass Zero
            }

            HLSLPROGRAM
            #pragma vertex VgFullScreenVertex
            #pragma fragment VgUrpLitFragment

            float4 VgFullScreenVertex(uint vertexId : SV_VertexID) : SV_POSITION
            {
                return GetFullScreenTriangleVertexPosition(vertexId);
            }

            void VgUrpLitFragment()
            {
            }
            ENDHLSL
        }

        // Debug views over the camera color: 1 cluster, 2 level, 3 instance, 4 triangle, 5 raster path (blue
        // software, orange hardware), 6 occlusion pass (green main pass, red post pass), 7 material bin. ZTest Equal with the
        // visibility depth shows only pixels where no later geometry covers the clusters.
        Pass
        {
            Name "VgDebug"
            ZWrite Off
            ZTest Equal
            Cull Off

            HLSLPROGRAM
            #pragma vertex VgFullScreenVertex
            #pragma fragment VgDebugFragment

            int _VgDebugView;

            float4 VgFullScreenVertex(uint vertexId : SV_VertexID) : SV_POSITION
            {
                return GetFullScreenTriangleVertexPosition(vertexId);
            }

            half4 VgDebugFragment(float4 pixel : SV_POSITION, out float depth : SV_Depth) : SV_Target
            {
                uint2 visibility = VgLoadVisibility((uint2)pixel.xy);
                if (visibility.x == 0u) discard;

                depth = asfloat(visibility.y);
                // Brick pixels (bit 31): one colour in every debug view until the views know bricks.
                if ((visibility.x & 0x80000000u) != 0u) return half4(0.75h, 0.2h, 0.9h, 1.0h);
                uint entry = (visibility.x >> 7) - 1u;
                uint clusterTriangle = visibility.x & 127u;
                uint2 visible = _VgVisible.Load2(VgEntryAddress(entry));
                uint key;
                if (_VgDebugView == 5)
                {
                    bool software = VgEntryList(entry) % 4u == 3u;
                    return software ? half4(0.15h, 0.35h, 0.95h, 1.0h) : half4(0.95h, 0.55h, 0.1h, 1.0h);
                }
                if (_VgDebugView == 6)
                {
                    bool post = VgEntryList(entry) >= 4u;
                    return post ? half4(0.9h, 0.1h, 0.1h, 1.0h) : half4(0.1h, 0.8h, 0.15h, 1.0h);
                }
                if (_VgDebugView == 7)
                {
                    uint bin = VgMaterialBin(VgInstanceMaterialSet(visible.x),
                        VgTriangleMaterialSlot(visible.y, clusterTriangle));
                    return half4(VgHashColor(bin * 2654435761u + 17u), 1.0h);
                }
                if (_VgDebugView == 2)
                {
                    key = (VgLoadCluster(visible.y).level & 255u) * 977u + 3u;
                }
                else
                {
                    // The colors use the cluster index in its mesh, not the global id.
                    uint index = visible.y - VgLoadMesh(VgInstanceMesh(visible.x)).clusterStart / VG_CLUSTER_WORDS;
                    key = _VgDebugView == 1 ? visible.x * 7919u + index : _VgDebugView == 3 ? visible.x :
                        index * 131u + clusterTriangle;
                }
                return half4(VgHashColor(key), 1.0h);
            }
            ENDHLSL
        }
    }
}
