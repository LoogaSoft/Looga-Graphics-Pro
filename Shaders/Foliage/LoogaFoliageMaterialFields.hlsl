// The material values of LoogaSoft/Foliage and LoogaSoft/Grass (LoogaFoliageCore.hlsl), for the constant buffer UnityPerMaterial and for the
// material rows of virtual geometry (LoogaVgManyMaterials.hlsl). No include guard: a file can take it twice.
// A new value also needs a line in the ManyMaterials file of the shader.
// Shared
float4 _BaseColor;
float _Saturation;
// Hue shift (LoogaFoliageHueShift): x radians around the gray axis, y times the color before the turn added, z the
// length of each axis component (0 = unit axis), w the spread in radians of each plant from x.
float4 _HueShift;
// Desaturation of the base map before the tint (Rec. 601 luma, as Unreal and Amplify desaturate nodes). 0 = none.
float _BaseMapDesaturation;
float _AlphaClip;
float _Cutoff;
float _BumpScale;
float _BackfaceNormalMode;
float _Smoothness;
float4 _SubsurfaceColor;
float _AmbientScatterStrength;
float _ScatterWidth;
float _TransmissionStrength;
float _BacklightRimPower;
float _BacklightDistortion;
float _TransmissionShadowSoftness;
float4 _RvtGroundParams;

// Looga vegetation wind contract (VegetationDeformation.hlsl)
float4 _WindParams;
float4 _WindDirection;
float _WindTime;
float4 _BranchWind;
float4 _LeafWind;
float _VertexWindMask;
float4 _InteractionParams;
float4 _GroundParams;
float4 _LoogaInstanceData;
// Wind skeleton contract (VegetationDeformation.hlsl, _LOOGA_WIND_SKELETON)
float4 _WindSkeletonGrid;
float4 _WindSkeletonAngle;
float4 _WindSkeletonFrequency;
float4 _WindSkeletonParams;
// Covering contract (VegetationCovering.hlsl)
float4 _CoveringStrength;
float4 _CoveringTint0;
float4 _CoveringTint1;
// Canopy depth contract (LoogaFoliageCommon.hlsl). Foliage defines LOOGA_FOLIAGE_CANOPY_DEPTH. Grass does not.
float4 _CanopyDepth;
float4 _CanopyShape;
float4 _CanopyCrown;
float4 _CanopyCrownSize;
float _CrownNormals;
float _CrownNormalsBaked;
// Region grade and leaf variation contracts (LoogaFoliageCommon.hlsl). Foliage defines both. Grass does not.
float _RegionGrade;
float4 _LeafVariation;
// Glow (LOOGA_FOLIAGE_GLOW): HDR color; intensity, world noise scale (1/m), pulse speed, minimum share
float4 _GlowColor;
float4 _GlowParams;
// Glow tinted by albedo: 0 keeps the glow color, 1 multiplies the glow by the surface albedo.
float _GlowAlbedoTint;
// Fuzzy shading (LoogaFoliageFuzzy): the weight at base map alpha 0 and at alpha 1. Zero weights skip it.
float4 _FuzzyShading;

// Color Variation
float _GlobalGridScale;
float2 _GlobalHueVar;
float2 _GlobalSatVar;
float2 _GlobalLumVar;

float _LocalNoiseScale;
int _LocalNoiseType;
float2 _LocalHueVar;
float2 _LocalSatVar;
float2 _LocalLumVar;

// Grass Specific (Ignored by Foliage)
float4 _WindTint;
float _WindTintStrength;
LOOGA_MODEL_PARAMETER_CBUFFER_FIELDS;
// A shader that reuses these material values can add its own fields (the voxel foliage shader).
#if defined(LOOGA_FOLIAGE_EXTRA_CBUFFER_FIELDS)
LOOGA_FOLIAGE_EXTRA_CBUFFER_FIELDS
#endif
