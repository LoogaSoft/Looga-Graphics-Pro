# Shader Integration

Custom shaders can include the package helper:

```hlsl
#include "Packages/com.loogasoft.loogagraphicspro/Shadows/Runtime/Integration/LoogaShadows.hlsl"
```

Then sample the resolved main-light shadow using normalized screen coordinates:

```hlsl
half mainLightShadow = LoogaSampleMainLightShadow(screenUV);
```

The helper returns fully lit visibility when Looga Shadows is inactive. Looga Lighting can
use this contract without taking a C# assembly dependency on Looga Shadows.

## Shadow casters and virtual shadow pages

With virtual shadow pages, a caster whose shader has a pass with the LightMode `LoogaShadowPages` writes its depth
straight into the shadow pages. Looga Lit, the Looga foliage, bark, grass and rock shaders, impostors and the Looga
Terrain shadows have this pass.

A caster whose shader has only a `ShadowCaster` pass (URP Lit, Shader Graph and other third-party shaders) still casts
shadows. Looga Shadows draws it through its compatibility path: into a scratch target that it then copies into the
pages. This costs more GPU time for each such caster, so keep the compatibility path for a small part of the casters.

To list the casters on the compatibility path, use **LoogaSoft > Graphics Pro > Shadows > Caster Audit**. The report
gives each shader with its renderers, Looga Instancing instances and triangles (`LoogaShadowCasterAuditResult.CompatibilityCasters`).

To add the pass to a custom shader, copy its `ShadowCaster` pass and change it as follows:

```hlsl
Pass
{
    Name "LoogaShadowPages"
    Tags { "LightMode"="LoogaShadowPages" }
    ZWrite Off ZTest Always ColorMask 0
    HLSLPROGRAM
    // Keep the pragmas, keywords and cull mode of the ShadowCaster pass.
    // Include after Core.hlsl and before the vertex function: it redefines TransformWorldToHClip and the instance setup.
    #include "Packages/com.loogasoft.loogagraphicspro/Shadows/Runtime/Shaders/LoogaShadowPageWrite.hlsl"
    // Vertex: transform with TransformWorldToHClip (not TransformObjectToHClip), as the ShadowCaster pass does.
    half4 PageWriteFragment(Varyings input) : SV_Target
    {
        UNITY_SETUP_INSTANCE_ID(input);
        float bias = LoogaShadowPageWriteBias(input.positionCS.z);
        // The clips of the ShadowCaster pass (alpha test) go here.
        LoogaShadowPageWrite(input.positionCS, bias);
        return 0;
    }
    ENDHLSL
}
```

The comments at the start of `LoogaShadowPageWrite.hlsl` give the full contract (levels, alpha test with much overlap).
