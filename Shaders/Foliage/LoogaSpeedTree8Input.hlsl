#ifndef LOOGA_SPEEDTREE8_INPUT_INCLUDED
#define LOOGA_SPEEDTREE8_INPUT_INCLUDED
// Material input of the SpeedTree 8 adapter LoogaSoft/Foliage/SpeedTree8: leaves, trunks and ivy of SpeedTree 8 trees.
// The vertex stage keeps the SpeedTree path of the URP SpeedTree 8 shaders: the LOD transition, the camera-facing
// leaves and the engine SpeedTree wind. Looga Instancing supplies the wind to each batch (SpeedTreeMaterialProfile).
// The shared Looga foliage passes light the surface.
// SpeedTree vertex color R is the ambient occlusion. When the canopy depth is on with the vertex source, the canopy
// depth shading applies it in place of the vertex term of the indirect occlusion.
// The backlighting is the thin leaf transmission of the Looga foliage (LOOGA_FOLIAGE_THIN_LEAF). The SpeedTree 8 graphs
// add their subsurface as emission. That emission lit the leaves a second time, also in shadow, so it is not used:
// _SpeedTreeSubsurface and its color and indirect values stay as properties only for existing materials.
#define LOOGA_FOLIAGE_SPEEDTREE 1
#define LOOGA_FOLIAGE_VERTEX_COLOR 1
#define LOOGA_FOLIAGE_METALLIC_F0 1
#define LOOGA_FOLIAGE_DEFORM(input, previous) LoogaSpeedTree8Deform(input.positionOS.xyz, input.normalOS, input.uv, \
    input.texcoord1, input.texcoord2, input.texcoord3, previous)

#include "Packages/com.unity.render-pipelines.universal/ShaderLibrary/Core.hlsl"
#include "Packages/com.unity.render-pipelines.universal/ShaderLibrary/LODCrossFade.hlsl"
#include "Packages/com.unity.render-pipelines.universal/ShaderLibrary/Lighting.hlsl"
#include "Packages/com.unity.shadergraph/ShaderGraphLibrary/Nature/SpeedTree8Wind.hlsl"
#include "Packages/com.loogasoft.loogagraphicspro/Includes/LoogaModelParameters.hlsl"
#include "Packages/com.loogasoft.loogagraphicspro/Includes/LoogaScatteringPacking.hlsl"

TEXTURE2D(_BaseMap);            SAMPLER(sampler_BaseMap);
TEXTURE2D(_BumpMap);            SAMPLER(sampler_BumpMap);
TEXTURE2D(_ExtraMap);
LOOGA_DECLARE_MODEL_PARAMETER_TEXTURES;

CBUFFER_START(UnityPerMaterial)
    float4 _BaseColor;
    float _AlphaClip;
    float _Cutoff;
    float _BumpScale;
    float _BackfaceNormalMode;
    float _ExtraMapEnabled;
    float _Glossiness;
    float _Metallic;
    float _WindQuality;
    float _SpeedTreeSubsurface;
    float4 _SpeedTreeSubsurfaceColor;
    float _SpeedTreeSubsurfaceIndirect;
    float4 _SubsurfaceColor;
    float _AmbientScatterStrength;
    float _ScatterWidth;
    float _TransmissionStrength;
    float _TransmissionShadowSoftness;
    float _BacklightRimPower;
    float _BacklightDistortion;
    float _SubsurfaceFromLeaf;
    // Covering contract (VegetationCovering.hlsl)
    float4 _CoveringStrength;
    float4 _CoveringTint0;
    float4 _CoveringTint1;
    // Canopy depth contract (LoogaFoliageCommon.hlsl)
    float4 _CanopyDepth;
    float4 _CanopyShape;
    float4 _CanopyCrown;
    float4 _CanopyCrownSize;
    float _CrownNormals;
    // Leaf variation contract (LoogaFoliageCommon.hlsl): hue degrees, saturation share, value share, clump size (m)
    float4 _LeafVariation;
    float _CrownNormalsBaked;
    LOOGA_MODEL_PARAMETER_CBUFFER_FIELDS;
CBUFFER_END

// The SpeedTree 8 vertex path: the LOD transition toward the next LOD position (uv2) when the LOD does not cross-fade,
// the camera-facing leaves, then the SpeedTree wind of the material wind quality. Previous true uses the wind history.
float3 LoogaSpeedTree8Deform(float3 positionOS, float3 normalOS, float4 uv0, float4 uv1, float4 uv2, float4 uv3,
    bool previous)
{
    float3 position = positionOS;
    UNITY_BRANCH if (unity_LODFade.w <= 1.0)
    {
        position = lerp(position, uv2.xyz, unity_LODFade.x);
    }
    SpeedTree8LeafFacing_float(position, uv1, uv2, uv3, position);
    return SpeedTreeWind(position, normalOS, uv0, uv1, uv2, uv3, (int)_WindQuality, false, previous);
}

// The backlight color. _SubsurfaceFromLeaf moves it toward the leaf color: the leaf texture scaled so that its
// brightest channel equals the brightest channel of _SubsurfaceColor. The light that passes through a leaf then has
// the hue of that leaf, and the brightness of the subsurface color stays.
half3 LoogaSpeedTree8BacklightColor(float2 uv)
{
    half3 color = _SubsurfaceColor.rgb;
    UNITY_BRANCH if (_SubsurfaceFromLeaf > 0.0)
    {
        half3 leaf = SAMPLE_TEXTURE2D(_BaseMap, sampler_BaseMap, uv).rgb * _BaseColor.rgb;
        half3 leafColor = leaf / max(max(leaf.r, max(leaf.g, leaf.b)), 0.001h) * max(color.r, max(color.g, color.b));
        color = lerp(color, leafColor, saturate(_SubsurfaceFromLeaf));
    }
    return color;
}
#define LOOGA_FOLIAGE_SUBSURFACE_COLOR(input) LoogaSpeedTree8BacklightColor(input.uv)

#include "LoogaFoliageCommon.hlsl"

LoogaFoliageSurface LoogaFoliageGetSurface(FoliageVaryings input)
{
    half4 albedo = SAMPLE_TEXTURE2D(_BaseMap, sampler_BaseMap, input.uv) * _BaseColor;
    if (_AlphaClip > 0.5) clip(albedo.a - _Cutoff);
    // SpeedTree extra map: R smoothness, G metallic, B occlusion. The material values scale the map.
    half4 extra = _ExtraMapEnabled > 0.5 ? SAMPLE_TEXTURE2D(_ExtraMap, sampler_BaseMap, input.uv) : half4(1, 1, 1, 1);

    LoogaFoliageSurface surface;
    surface.albedo = albedo.rgb;
#if defined(LOOGA_FOLIAGE_LEAF_VARIATION)
    surface.albedo = LoogaFoliageVaryLeaf(surface.albedo, input.leafVariation);
#endif
    surface.normalTS = UnpackNormalScale(SAMPLE_TEXTURE2D(_BumpMap, sampler_BumpMap, input.uv), _BumpScale);
    surface.metallic = extra.g * _Metallic;
    surface.specularF0 = kDielectricSpec.rgb;
    surface.smoothness = extra.r * _Glossiness;
    surface.occlusion = extra.b;
    if (_CanopyDepth.x <= 0.0 || _CanopyDepth.w < 0.5)
    {
        surface.occlusion *= input.vertexColor.r;
    }
#if defined(_USE_BACKLIGHTING)
    surface.transmission = _TransmissionStrength;
#else
    surface.transmission = 0.0h;
#endif
    return surface;
}

half3 LoogaFoliageGetProfileColor(VaryingsProfile input)
{
    half alpha = SAMPLE_TEXTURE2D(_BaseMap, sampler_BaseMap, input.uv).a * _BaseColor.a;
    if (_AlphaClip > 0.5) clip(alpha - _Cutoff);
    return LoogaSpeedTree8BacklightColor(input.uv);
}
#endif
