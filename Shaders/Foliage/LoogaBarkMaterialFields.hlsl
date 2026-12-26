// The material values of LoogaSoft/Bark (LoogaBarkInput.hlsl), for the constant buffer UnityPerMaterial and for the
// material rows of virtual geometry (LoogaVgManyMaterials.hlsl). No include guard: a file can take it twice.
// A new value also needs a line in the ManyMaterials file of the shader.
float4 _BaseColor;
float _Saturation;
float _RegionGrade;
float _AlphaClip;
float _Cutoff;
float _BumpScale;
float _BackfaceNormalMode;
float4 _SpecColor;
float _Metallic;
float _OcclusionStrength;
float _SmoothnessTextureChannel;
float _BaseSmoothnessScale;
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
float4 _SubsurfaceColor;
float _AmbientScatterStrength;
float _ScatterWidth;
float _TransmissionStrength;
float _TransmissionShadowSoftness;
float _BacklightRimPower;
float _BacklightDistortion;
// Bark layers (_LOOGA_BARK_LAYERS)
float4 _BarkLayer1UV;
float4 _Layer2UV;
float4 _LayerBlend;
float4 _SurfaceLayerColor;
float4 _SurfaceLayer;
float4 _SurfaceMaskUV;
float4 _TopLayerUV;
float4 _TopLayerColor;
float4 _TopLayerUp;
float4 _TopLayerMask;
LOOGA_MODEL_PARAMETER_CBUFFER_FIELDS;
