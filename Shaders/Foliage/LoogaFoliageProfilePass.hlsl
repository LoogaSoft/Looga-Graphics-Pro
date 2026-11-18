// Subsurface profile pass of the Looga foliage shaders. Include it with #include_with_pragmas inside the pass.
// The shader's HLSLINCLUDE block must include the foliage input file first (see LoogaFoliageCommon.hlsl).
// No include guard: pragmas must stay outside preprocessor conditions.
#pragma target 4.5
#pragma multi_compile_instancing
#pragma multi_compile _ LOD_FADE_CROSSFADE
#pragma vertex LoogaFoliageProfileVertex
#pragma fragment LoogaFoliageProfileFragment
#pragma shader_feature_local_fragment _USE_SSSS
#pragma shader_feature_local_fragment _USE_BACKLIGHTING

VaryingsProfile LoogaFoliageProfileVertex(AttributesProfile input)
{
    UNITY_SETUP_INSTANCE_ID(input);
    VaryingsProfile output = (VaryingsProfile)0;
    UNITY_TRANSFER_INSTANCE_ID(input, output);
    input.positionOS.xyz = LOOGA_FOLIAGE_DEFORM(input, false);
    output.positionWS = TransformObjectToWorld(input.positionOS.xyz);
    output.positionCS = TransformObjectToHClip(input.positionOS.xyz);
    output.uv = input.uv.xy;
#if defined(LOOGA_FOLIAGE_GRADE)
    output.gradeShade = LoogaFoliageGradeShade();
#endif
    return output;
}

struct LoogaFoliageProfileOutput
{
    half4 profile : SV_Target0;
    half4 profileExtra : SV_Target1;
};

LoogaFoliageProfileOutput LoogaFoliageProfileFragment(VaryingsProfile input)
{
    UNITY_SETUP_INSTANCE_ID(input);
#if defined(LOD_FADE_CROSSFADE)
    LODFadeCrossFade(input.positionCS);
#endif
#if !defined(_USE_SSSS) && !defined(_USE_BACKLIGHTING)
    discard;
#endif
    LoogaFoliageProfileOutput output;
#if defined(LOOGA_FOLIAGE_THIN_LEAF)
    // A thin leaf takes no screen-space blur. The marker selects the leaf transmission in the deferred pass. The
    // profile color stays black, so the general backlight never lights the leaf. The call clips the alpha.
    LoogaFoliageGetProfileColor(input);
    output.profile = 0.0h;
#if defined(_USE_BACKLIGHTING)
    half leafStrength = _TransmissionStrength;
#else
    half leafStrength = 0.0h;
#endif
    output.profileExtra = half4(saturate(leafStrength / LOOGA_THIN_LEAF_STRENGTH_RANGE), 0.0h, 0.0h,
        LOOGA_PROFILE_THIN_LEAF);
#else
    output.profile = half4(LoogaFoliageGetProfileColor(input), _ScatterWidth / 5.0);
#if defined(_USE_SSSS)
    const half diffusionEnabled = 1.0h;
#else
    const half diffusionEnabled = 0.0h;
#endif
    output.profileExtra = half4(_AmbientScatterStrength / 5.0,
        _TransmissionShadowSoftness,
        PackLoogaBacklightShape(_BacklightRimPower, _BacklightDistortion),
        diffusionEnabled);
#endif
    return output;
}
