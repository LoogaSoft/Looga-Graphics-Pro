// The materials of LoogaSoft/Foliage for a shading job of many materials (LoogaVgManyMaterials.hlsl). Include it after the constant buffer
// UnityPerMaterial. Each value has three lines, in the order of LoogaFoliageMaterialFields.hlsl: VgManyMaterialsTests checks that none is missing.
struct LoogaVgMaterial
{
#include "LoogaFoliageMaterialFields.hlsl"
};

#if defined(LOOGA_VG_STORE_MATERIAL)
#include "Packages/com.loogasoft.loogagraphicspro/VirtualGeometry/Rendering/ShaderLibrary/LoogaVgMaterialRow.hlsl"
// The values of the material that is bound (LoogaFoliageVgMaterialRow.compute).
void LoogaVgPutBoundMaterial()
{
    LoogaVgPut(_BaseColor);
    LoogaVgPut(_Saturation);
    LoogaVgPut(_HueShift);
    LoogaVgPut(_BaseMapDesaturation);
    LoogaVgPut(_AlphaClip);
    LoogaVgPut(_Cutoff);
    LoogaVgPut(_BumpScale);
    LoogaVgPut(_BackfaceNormalMode);
    LoogaVgPut(_Smoothness);
    LoogaVgPut(_SubsurfaceColor);
    LoogaVgPut(_AmbientScatterStrength);
    LoogaVgPut(_ScatterWidth);
    LoogaVgPut(_TransmissionStrength);
    LoogaVgPut(_BacklightRimPower);
    LoogaVgPut(_BacklightDistortion);
    LoogaVgPut(_TransmissionShadowSoftness);
    LoogaVgPut(_RvtGroundParams);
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
    LoogaVgPut(_CanopyDepth);
    LoogaVgPut(_CanopyShape);
    LoogaVgPut(_CanopyCrown);
    LoogaVgPut(_CanopyCrownSize);
    LoogaVgPut(_CrownNormals);
    LoogaVgPut(_CrownNormalsBaked);
    LoogaVgPut(_RegionGrade);
    LoogaVgPut(_LeafVariation);
    LoogaVgPut(_GlowColor);
    LoogaVgPut(_GlowParams);
    LoogaVgPut(_GlowAlbedoTint);
    LoogaVgPut(_FuzzyShading);
    LoogaVgPut(_GlobalGridScale);
    LoogaVgPut(_GlobalHueVar);
    LoogaVgPut(_GlobalSatVar);
    LoogaVgPut(_GlobalLumVar);
    LoogaVgPut(_LocalNoiseScale);
    LoogaVgPut(_LocalNoiseType);
    LoogaVgPut(_LocalHueVar);
    LoogaVgPut(_LocalSatVar);
    LoogaVgPut(_LocalLumVar);
    LoogaVgPut(_WindTint);
    LoogaVgPut(_WindTintStrength);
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
    return _BaseMap.Load(int3(0, 0, 0)).x + _BumpMap.Load(int3(0, 0, 0)).x;
}

#include "Packages/com.loogasoft.loogagraphicspro/VirtualGeometry/Rendering/ShaderLibrary/LoogaVgManyMaterials.hlsl"
LOOGA_VG_MATERIAL_VALUE(float4, _BaseColor)
LOOGA_VG_MATERIAL_VALUE(float, _Saturation)
LOOGA_VG_MATERIAL_VALUE(float4, _HueShift)
LOOGA_VG_MATERIAL_VALUE(float, _BaseMapDesaturation)
LOOGA_VG_MATERIAL_VALUE(float, _AlphaClip)
LOOGA_VG_MATERIAL_VALUE(float, _Cutoff)
LOOGA_VG_MATERIAL_VALUE(float, _BumpScale)
LOOGA_VG_MATERIAL_VALUE(float, _BackfaceNormalMode)
LOOGA_VG_MATERIAL_VALUE(float, _Smoothness)
LOOGA_VG_MATERIAL_VALUE(float4, _SubsurfaceColor)
LOOGA_VG_MATERIAL_VALUE(float, _AmbientScatterStrength)
LOOGA_VG_MATERIAL_VALUE(float, _ScatterWidth)
LOOGA_VG_MATERIAL_VALUE(float, _TransmissionStrength)
LOOGA_VG_MATERIAL_VALUE(float, _BacklightRimPower)
LOOGA_VG_MATERIAL_VALUE(float, _BacklightDistortion)
LOOGA_VG_MATERIAL_VALUE(float, _TransmissionShadowSoftness)
LOOGA_VG_MATERIAL_VALUE(float4, _RvtGroundParams)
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
LOOGA_VG_MATERIAL_VALUE(float4, _CanopyDepth)
LOOGA_VG_MATERIAL_VALUE(float4, _CanopyShape)
LOOGA_VG_MATERIAL_VALUE(float4, _CanopyCrown)
LOOGA_VG_MATERIAL_VALUE(float4, _CanopyCrownSize)
LOOGA_VG_MATERIAL_VALUE(float, _CrownNormals)
LOOGA_VG_MATERIAL_VALUE(float, _CrownNormalsBaked)
LOOGA_VG_MATERIAL_VALUE(float, _RegionGrade)
LOOGA_VG_MATERIAL_VALUE(float4, _LeafVariation)
LOOGA_VG_MATERIAL_VALUE(float4, _GlowColor)
LOOGA_VG_MATERIAL_VALUE(float4, _GlowParams)
LOOGA_VG_MATERIAL_VALUE(float, _GlowAlbedoTint)
LOOGA_VG_MATERIAL_VALUE(float4, _FuzzyShading)
LOOGA_VG_MATERIAL_VALUE(float, _GlobalGridScale)
LOOGA_VG_MATERIAL_VALUE(float2, _GlobalHueVar)
LOOGA_VG_MATERIAL_VALUE(float2, _GlobalSatVar)
LOOGA_VG_MATERIAL_VALUE(float2, _GlobalLumVar)
LOOGA_VG_MATERIAL_VALUE(float, _LocalNoiseScale)
LOOGA_VG_MATERIAL_VALUE(int, _LocalNoiseType)
LOOGA_VG_MATERIAL_VALUE(float2, _LocalHueVar)
LOOGA_VG_MATERIAL_VALUE(float2, _LocalSatVar)
LOOGA_VG_MATERIAL_VALUE(float2, _LocalLumVar)
LOOGA_VG_MATERIAL_VALUE(float4, _WindTint)
LOOGA_VG_MATERIAL_VALUE(float, _WindTintStrength)
LOOGA_VG_MATERIAL_VALUE(float, _OrenNayarSigma)
LOOGA_VG_MATERIAL_VALUE(float, _MinnaertK)
LOOGA_VG_MATERIAL_VALUE(float, _OverwatchWrap)
LOOGA_VG_MATERIAL_VALUE(float, _ArkaneBandCount)
LOOGA_VG_MATERIAL_VALUE(float, _ArkaneBandFeather)
LOOGA_VG_MATERIAL_VALUE(float, _MinnaertIndirectSpecularModel)
LOOGA_VG_MATERIAL_VALUE(float, _OrenNayarIndirectSpecularModel)

#define _BaseColor LoogaVgMaterial_BaseColor()
#define _Saturation LoogaVgMaterial_Saturation()
#define _HueShift LoogaVgMaterial_HueShift()
#define _BaseMapDesaturation LoogaVgMaterial_BaseMapDesaturation()
#define _AlphaClip LoogaVgMaterial_AlphaClip()
#define _Cutoff LoogaVgMaterial_Cutoff()
#define _BumpScale LoogaVgMaterial_BumpScale()
#define _BackfaceNormalMode LoogaVgMaterial_BackfaceNormalMode()
#define _Smoothness LoogaVgMaterial_Smoothness()
#define _SubsurfaceColor LoogaVgMaterial_SubsurfaceColor()
#define _AmbientScatterStrength LoogaVgMaterial_AmbientScatterStrength()
#define _ScatterWidth LoogaVgMaterial_ScatterWidth()
#define _TransmissionStrength LoogaVgMaterial_TransmissionStrength()
#define _BacklightRimPower LoogaVgMaterial_BacklightRimPower()
#define _BacklightDistortion LoogaVgMaterial_BacklightDistortion()
#define _TransmissionShadowSoftness LoogaVgMaterial_TransmissionShadowSoftness()
#define _RvtGroundParams LoogaVgMaterial_RvtGroundParams()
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
#define _CanopyDepth LoogaVgMaterial_CanopyDepth()
#define _CanopyShape LoogaVgMaterial_CanopyShape()
#define _CanopyCrown LoogaVgMaterial_CanopyCrown()
#define _CanopyCrownSize LoogaVgMaterial_CanopyCrownSize()
#define _CrownNormals LoogaVgMaterial_CrownNormals()
#define _CrownNormalsBaked LoogaVgMaterial_CrownNormalsBaked()
#define _RegionGrade LoogaVgMaterial_RegionGrade()
#define _LeafVariation LoogaVgMaterial_LeafVariation()
#define _GlowColor LoogaVgMaterial_GlowColor()
#define _GlowParams LoogaVgMaterial_GlowParams()
#define _GlowAlbedoTint LoogaVgMaterial_GlowAlbedoTint()
#define _FuzzyShading LoogaVgMaterial_FuzzyShading()
#define _GlobalGridScale LoogaVgMaterial_GlobalGridScale()
#define _GlobalHueVar LoogaVgMaterial_GlobalHueVar()
#define _GlobalSatVar LoogaVgMaterial_GlobalSatVar()
#define _GlobalLumVar LoogaVgMaterial_GlobalLumVar()
#define _LocalNoiseScale LoogaVgMaterial_LocalNoiseScale()
#define _LocalNoiseType LoogaVgMaterial_LocalNoiseType()
#define _LocalHueVar LoogaVgMaterial_LocalHueVar()
#define _LocalSatVar LoogaVgMaterial_LocalSatVar()
#define _LocalLumVar LoogaVgMaterial_LocalLumVar()
#define _WindTint LoogaVgMaterial_WindTint()
#define _WindTintStrength LoogaVgMaterial_WindTintStrength()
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
#define _ThicknessMap LoogaVgMaterialTexture(2u)
#define _MaskMap LoogaVgMaterialTexture(3u)
#define _GlowMap LoogaVgMaterialTexture(4u)
#endif
