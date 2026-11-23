Shader "Hidden/LoogaSoft/Shadows/CasterCache"
{
    SubShader
    {
        Tags { "RenderPipeline" = "UniversalPipeline" "IgnoreProjector" = "True" }

        HLSLINCLUDE
        #include "Packages/com.unity.render-pipelines.universal/ShaderLibrary/Core.hlsl"

        // A cached level stores its static casters toroidally: level texel p lives at cache texel
        // (p + offset) mod resolution, so scrolling the level moves no stored texels.
        Texture2D<float> _LoogaShadowCasterCache;
        float4 _LoogaShadowCasterCacheOffset; // xy: wrap offset in texels, z: resolution. Whole numbers.
        // xy: texel of the level's first texel in the source (0 for a cache, the tile origin for an atlas copy).
        float4 _LoogaShadowCasterCacheTile;

        struct Varyings
        {
            float4 positionCS : SV_POSITION;
            float2 uv : TEXCOORD0;
        };

        // A triangle over the whole viewport, with texture coordinates that copy one render texture
        // onto another without flipping.
        Varyings Vert(uint vertexID : SV_VertexID)
        {
            Varyings output;
            output.positionCS = GetFullScreenTriangleVertexPosition(vertexID);
            output.uv = GetFullScreenTriangleTexCoord(vertexID);
            return output;
        }

        // Empties exposed cache texels before their casters are drawn.
        float FragClear(Varyings input) : SV_Depth
        {
            return UNITY_RAW_FAR_CLIP_VALUE;
        }

        // Writes the cached casters into a level's atlas tile, which then takes the moving casters.
        float FragUnwrap(Varyings input) : SV_Depth
        {
            uint resolution = (uint)round(_LoogaShadowCasterCacheOffset.z);
            uint2 levelTexel = min((uint2)floor(input.uv * resolution), resolution - 1u);
            uint2 cacheTexel = (levelTexel + (uint2)round(_LoogaShadowCasterCacheOffset.xy)) % resolution;
            return _LoogaShadowCasterCache.Load(int3(cacheTexel + (uint2)round(_LoogaShadowCasterCacheTile.xy), 0));
        }
        ENDHLSL

        Pass
        {
            Name "Clear"
            ZTest Always
            ZWrite On
            ColorMask 0
            Cull Off

            HLSLPROGRAM
            #pragma vertex Vert
            #pragma fragment FragClear
            ENDHLSL
        }

        Pass
        {
            Name "Unwrap"
            ZTest Always
            ZWrite On
            ColorMask 0
            Cull Off

            HLSLPROGRAM
            #pragma vertex Vert
            #pragma fragment FragUnwrap
            ENDHLSL
        }

        // Unwraps the cached casters under casters that the tile already holds: the nearer depth stays, as when the
        // casters are drawn over the unwrapped cache (the page check reference of the paged resolve, from an atlas copy
        // that holds the paged levels' static casters).
        Pass
        {
            Name "Unwrap Max"
            ZTest LEqual
            ZWrite On
            ColorMask 0
            Cull Off

            HLSLPROGRAM
            #pragma vertex Vert
            #pragma fragment FragUnwrap
            ENDHLSL
        }

        // Writes a paged level's pages into its atlas tile under the casters that the tile holds (the transparent
        // fallback of the paged resolve). The receiver-driven allocation leaves pages without a physical page; their
        // texels take the next coarser level with a page, as the resolve does. Needs the page globals of the frame.
        Pass
        {
            Name "Unwrap Pages"
            ZTest LEqual
            ZWrite On
            ColorMask 0
            Cull Off

            HLSLPROGRAM
            #pragma vertex Vert
            #pragma fragment FragUnwrapPages
            #define _LOOGA_SHADOW_PAGES
            #define LOOGA_PAGE_POOL_LOADS
            #define LOOGA_PAGE_NO_ATLAS
            #define LOOGA_PAGE_ATLAS_COMPARISON(coord3) 1.0
            #include "Packages/com.loogasoft.loogagraphicspro/Shadows/Runtime/Shaders/LoogaShadowClipmapLevels.hlsl"
            #include "Packages/com.loogasoft.loogagraphicspro/Shadows/Runtime/Shaders/LoogaShadowPages.hlsl"

            int _LoogaPageUnwrapLevel;

            float FragUnwrapPages(Varyings input) : SV_Depth
            {
                int level = _LoogaPageUnwrapLevel;
                int resolution = (int)round(_LoogaVirtualShadowAtlasSize.z);
                int2 levelTexel = min((int2)floor(input.uv * resolution), resolution - 1);
                int2 atlasTexel = int2(level & 1, level >> 1) * resolution + levelTexel;
                return LoogaLoadPagedDepth(atlasTexel, level);
            }
            ENDHLSL
        }
    }
}
