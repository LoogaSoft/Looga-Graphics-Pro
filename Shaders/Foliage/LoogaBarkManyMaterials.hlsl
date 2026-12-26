// The materials of LoogaSoft/Bark for a shading job of many materials (LoogaVgManyMaterials.hlsl). Include it after the constant buffer
// UnityPerMaterial. Each value has three lines, in the order of LoogaBarkMaterialFields.hlsl: VgManyMaterialsTests checks that none is missing.
struct LoogaVgMaterial
{
#include "LoogaBarkMaterialFields.hlsl"
};

#if defined(LOOGA_VG_STORE_MATERIAL)
#include "Packages/com.loogasoft.loogagraphicspro/VirtualGeometry/Rendering/ShaderLibrary/LoogaVgMaterialRow.hlsl"
// The values of the material that is bound (LoogaBarkVgMaterialRow.compute).
void LoogaVgPutBoundMaterial()
{
    LoogaVgPut(_BaseColor);
    LoogaVgPut(_Saturation);
    LoogaVgPut(_RegionGrade);
    LoogaVgPut(_AlphaClip);
    LoogaVgPut(_Cutoff);
    LoogaVgPut(_BumpScale);
    LoogaVgPut(_BackfaceNormalMode);
    LoogaVgPut(_SpecColor);
    LoogaVgPut(_Metallic);
    LoogaVgPut(_OcclusionStrength);
    LoogaVgPut(_SmoothnessTextureChannel);
    LoogaVgPut(_BaseSmoothnessScale);
    LoogaVgPut(_WindParams);
    LoogaVgPut(_WindDirection);
    LoogaVgPut(_WindTime);
    LoogaVgPut(_BranchWind);
    LoogaVgPut(_LeafWind);
    LoogaVgPut(_VertexWindMask);
    LoogaVgPut(_InteractionParams);
    LoogaVgPut(_GroundParams);
    LoogaVgPut(_LoogaInstanceData);
    LoogaVgPut(_WindSkeletonGrid);
    LoogaVgPut(_WindSkeletonAngle);
    LoogaVgPut(_WindSkeletonFrequency);
    LoogaVgPut(_WindSkeletonParams);
    LoogaVgPut(_CoveringStrength);
    LoogaVgPut(_CoveringTint0);
    LoogaVgPut(_CoveringTint1);
    LoogaVgPut(_SubsurfaceColor);
    LoogaVgPut(_AmbientScatterStrength);
    LoogaVgPut(_ScatterWidth);
    LoogaVgPut(_TransmissionStrength);
    LoogaVgPut(_TransmissionShadowSoftness);
    LoogaVgPut(_BacklightRimPower);
    LoogaVgPut(_BacklightDistortion);
    LoogaVgPut(_BarkLayer1UV);
    LoogaVgPut(_Layer2UV);
    LoogaVgPut(_LayerBlend);
    LoogaVgPut(_SurfaceLayerColor);
    LoogaVgPut(_SurfaceLayer);
    LoogaVgPut(_SurfaceMaskUV);
    LoogaVgPut(_TopLayerUV);
    LoogaVgPut(_TopLayerColor);
    LoogaVgPut(_TopLayerUp);
    LoogaVgPut(_TopLayerMask);
    LoogaVgPut(_OrenNayarSigma);
    LoogaVgPut(_MinnaertK);
    LoogaVgPut(_OverwatchWrap);
    LoogaVgPut(_ArkaneBandCount);
    LoogaVgPut(_ArkaneBandFeather);
    LoogaVgPut(_MinnaertIndirectSpecularModel);
    LoogaVgPut(_OrenNayarIndirectSpecularModel);
}
#else
// Unity gives a sampler only to a shader that also reads its texture. LoogaVgSelectMaterial has this read in a branch that never runs.
float LoogaVgSamplerTextures()
{
    return _BaseMap.Load(int3(0, 0, 0)).x + _BumpMap.Load(int3(0, 0, 0)).x + _MaskMap.Load(int3(0, 0, 0)).x;
}

#include "Packages/com.loogasoft.loogagraphicspro/VirtualGeometry/Rendering/ShaderLibrary/LoogaVgManyMaterials.hlsl"
LOOGA_VG_MATERIAL_VALUE(float4, _BaseColor)
LOOGA_VG_MATERIAL_VALUE(float, _Saturation)
LOOGA_VG_MATERIAL_VALUE(float, _RegionGrade)
LOOGA_VG_MATERIAL_VALUE(float, _AlphaClip)
LOOGA_VG_MATERIAL_VALUE(float, _Cutoff)
LOOGA_VG_MATERIAL_VALUE(float, _BumpScale)
LOOGA_VG_MATERIAL_VALUE(float, _BackfaceNormalMode)
LOOGA_VG_MATERIAL_VALUE(float4, _SpecColor)
LOOGA_VG_MATERIAL_VALUE(float, _Metallic)
LOOGA_VG_MATERIAL_VALUE(float, _OcclusionStrength)
LOOGA_VG_MATERIAL_VALUE(float, _SmoothnessTextureChannel)
LOOGA_VG_MATERIAL_VALUE(float, _BaseSmoothnessScale)
LOOGA_VG_MATERIAL_VALUE(float4, _WindParams)
LOOGA_VG_MATERIAL_VALUE(float4, _WindDirection)
LOOGA_VG_MATERIAL_VALUE(float, _WindTime)
LOOGA_VG_MATERIAL_VALUE(float4, _BranchWind)
LOOGA_VG_MATERIAL_VALUE(float4, _LeafWind)
LOOGA_VG_MATERIAL_VALUE(float, _VertexWindMask)
LOOGA_VG_MATERIAL_VALUE(float4, _InteractionParams)
LOOGA_VG_MATERIAL_VALUE(float4, _GroundParams)
LOOGA_VG_MATERIAL_VALUE(float4, _LoogaInstanceData)
LOOGA_VG_MATERIAL_VALUE(float4, _WindSkeletonGrid)
LOOGA_VG_MATERIAL_VALUE(float4, _WindSkeletonAngle)
LOOGA_VG_MATERIAL_VALUE(float4, _WindSkeletonFrequency)
LOOGA_VG_MATERIAL_VALUE(float4, _WindSkeletonParams)
LOOGA_VG_MATERIAL_VALUE(float4, _CoveringStrength)
LOOGA_VG_MATERIAL_VALUE(float4, _CoveringTint0)
LOOGA_VG_MATERIAL_VALUE(float4, _CoveringTint1)
LOOGA_VG_MATERIAL_VALUE(float4, _SubsurfaceColor)
LOOGA_VG_MATERIAL_VALUE(float, _AmbientScatterStrength)
LOOGA_VG_MATERIAL_VALUE(float, _ScatterWidth)
LOOGA_VG_MATERIAL_VALUE(float, _TransmissionStrength)
LOOGA_VG_MATERIAL_VALUE(float, _TransmissionShadowSoftness)
LOOGA_VG_MATERIAL_VALUE(float, _BacklightRimPower)
LOOGA_VG_MATERIAL_VALUE(float, _BacklightDistortion)
LOOGA_VG_MATERIAL_VALUE(float4, _BarkLayer1UV)
LOOGA_VG_MATERIAL_VALUE(float4, _Layer2UV)
LOOGA_VG_MATERIAL_VALUE(float4, _LayerBlend)
LOOGA_VG_MATERIAL_VALUE(float4, _SurfaceLayerColor)
LOOGA_VG_MATERIAL_VALUE(float4, _SurfaceLayer)
LOOGA_VG_MATERIAL_VALUE(float4, _SurfaceMaskUV)
LOOGA_VG_MATERIAL_VALUE(float4, _TopLayerUV)
LOOGA_VG_MATERIAL_VALUE(float4, _TopLayerColor)
LOOGA_VG_MATERIAL_VALUE(float4, _TopLayerUp)
LOOGA_VG_MATERIAL_VALUE(float4, _TopLayerMask)
LOOGA_VG_MATERIAL_VALUE(float, _OrenNayarSigma)
LOOGA_VG_MATERIAL_VALUE(float, _MinnaertK)
LOOGA_VG_MATERIAL_VALUE(float, _OverwatchWrap)
LOOGA_VG_MATERIAL_VALUE(float, _ArkaneBandCount)
LOOGA_VG_MATERIAL_VALUE(float, _ArkaneBandFeather)
LOOGA_VG_MATERIAL_VALUE(float, _MinnaertIndirectSpecularModel)
LOOGA_VG_MATERIAL_VALUE(float, _OrenNayarIndirectSpecularModel)

#define _BaseColor LoogaVgMaterial_BaseColor()
#define _Saturation LoogaVgMaterial_Saturation()
#define _RegionGrade LoogaVgMaterial_RegionGrade()
#define _AlphaClip LoogaVgMaterial_AlphaClip()
#define _Cutoff LoogaVgMaterial_Cutoff()
#define _BumpScale LoogaVgMaterial_BumpScale()
#define _BackfaceNormalMode LoogaVgMaterial_BackfaceNormalMode()
#define _SpecColor LoogaVgMaterial_SpecColor()
#define _Metallic LoogaVgMaterial_Metallic()
#define _OcclusionStrength LoogaVgMaterial_OcclusionStrength()
#define _SmoothnessTextureChannel LoogaVgMaterial_SmoothnessTextureChannel()
#define _BaseSmoothnessScale LoogaVgMaterial_BaseSmoothnessScale()
#define _WindParams LoogaVgMaterial_WindParams()
#define _WindDirection LoogaVgMaterial_WindDirection()
#define _WindTime LoogaVgMaterial_WindTime()
#define _BranchWind LoogaVgMaterial_BranchWind()
#define _LeafWind LoogaVgMaterial_LeafWind()
#define _VertexWindMask LoogaVgMaterial_VertexWindMask()
#define _InteractionParams LoogaVgMaterial_InteractionParams()
#define _GroundParams LoogaVgMaterial_GroundParams()
#define _LoogaInstanceData LoogaVgMaterial_LoogaInstanceData()
#define _WindSkeletonGrid LoogaVgMaterial_WindSkeletonGrid()
#define _WindSkeletonAngle LoogaVgMaterial_WindSkeletonAngle()
#define _WindSkeletonFrequency LoogaVgMaterial_WindSkeletonFrequency()
#define _WindSkeletonParams LoogaVgMaterial_WindSkeletonParams()
#define _CoveringStrength LoogaVgMaterial_CoveringStrength()
#define _CoveringTint0 LoogaVgMaterial_CoveringTint0()
#define _CoveringTint1 LoogaVgMaterial_CoveringTint1()
#define _SubsurfaceColor LoogaVgMaterial_SubsurfaceColor()
#define _AmbientScatterStrength LoogaVgMaterial_AmbientScatterStrength()
#define _ScatterWidth LoogaVgMaterial_ScatterWidth()
#define _TransmissionStrength LoogaVgMaterial_TransmissionStrength()
#define _TransmissionShadowSoftness LoogaVgMaterial_TransmissionShadowSoftness()
#define _BacklightRimPower LoogaVgMaterial_BacklightRimPower()
#define _BacklightDistortion LoogaVgMaterial_BacklightDistortion()
#define _BarkLayer1UV LoogaVgMaterial_BarkLayer1UV()
#define _Layer2UV LoogaVgMaterial_Layer2UV()
#define _LayerBlend LoogaVgMaterial_LayerBlend()
#define _SurfaceLayerColor LoogaVgMaterial_SurfaceLayerColor()
#define _SurfaceLayer LoogaVgMaterial_SurfaceLayer()
#define _SurfaceMaskUV LoogaVgMaterial_SurfaceMaskUV()
#define _TopLayerUV LoogaVgMaterial_TopLayerUV()
#define _TopLayerColor LoogaVgMaterial_TopLayerColor()
#define _TopLayerUp LoogaVgMaterial_TopLayerUp()
#define _TopLayerMask LoogaVgMaterial_TopLayerMask()
#define _OrenNayarSigma LoogaVgMaterial_OrenNayarSigma()
#define _MinnaertK LoogaVgMaterial_MinnaertK()
#define _OverwatchWrap LoogaVgMaterial_OverwatchWrap()
#define _ArkaneBandCount LoogaVgMaterial_ArkaneBandCount()
#define _ArkaneBandFeather LoogaVgMaterial_ArkaneBandFeather()
#define _MinnaertIndirectSpecularModel LoogaVgMaterial_MinnaertIndirectSpecularModel()
#define _OrenNayarIndirectSpecularModel LoogaVgMaterial_OrenNayarIndirectSpecularModel()

// The textures. The declared ones stay for their samplers: all materials of a job have the same sampler settings. The numbers are the order
// in VgComputeShading.ManyMaterials.cs.
#define _BaseMap LoogaVgMaterialTexture(0u)
#define _BumpMap LoogaVgMaterialTexture(1u)
#define _MetallicGlossMap LoogaVgMaterialTexture(2u)
#define _SpecGlossMap LoogaVgMaterialTexture(3u)
#define _OcclusionMap LoogaVgMaterialTexture(4u)
#define _MaskMap LoogaVgMaterialTexture(5u)
#define _ThicknessMap LoogaVgMaterialTexture(6u)
#define _Layer2Map LoogaVgMaterialTexture(7u)
#define _Layer2BumpMap LoogaVgMaterialTexture(8u)
#define _Layer2MaskMap LoogaVgMaterialTexture(9u)
#define _SurfaceMaskMap LoogaVgMaterialTexture(10u)
#define _TopLayerMap LoogaVgMaterialTexture(11u)
#define _TopLayerNormalMap LoogaVgMaterialTexture(12u)
#endif
