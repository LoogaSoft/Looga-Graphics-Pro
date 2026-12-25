using UnityEditor;
using UnityEngine;

namespace LoogaSoft.Lighting.Editor
{
    public class LoogaFoliageShaderGUI : LoogaShaderGUIBase
    {
        // The mask map keyword follows the texture.
        public override void ValidateMaterial(Material material)
        {
            base.ValidateMaterial(material);
            if (!material.HasProperty("_MaskMap")) return;
            if (material.GetTexture("_MaskMap") != null) material.EnableKeyword("_MASKMAP");
            else material.DisableKeyword("_MASKMAP");
        }

        public override void OnGUI(MaterialEditor materialEditor, MaterialProperty[] properties)
        {
            Styles();
            DrawLoogaSoftHeader();

            MaterialProperty baseMap = FindProperty("_BaseMap", properties);
            MaterialProperty baseColor = FindProperty("_BaseColor", properties, false);
            MaterialProperty saturation = FindProperty("_Saturation", properties, false);
            MaterialProperty hueShift = FindProperty("_HueShift", properties, false);
            MaterialProperty baseMapDesaturation = FindProperty("_BaseMapDesaturation", properties, false);
            MaterialProperty regionGrade = FindProperty("_RegionGrade", properties, false);
            MaterialProperty leafVariation = FindProperty("_LeafVariation", properties, false);
            MaterialProperty glowMap = FindProperty("_GlowMap", properties, false);
            MaterialProperty glowColor = FindProperty("_GlowColor", properties, false);
            MaterialProperty glowParams = FindProperty("_GlowParams", properties, false);
            MaterialProperty glowAlbedoTint = FindProperty("_GlowAlbedoTint", properties, false);
            MaterialProperty fuzzyShading = FindProperty("_FuzzyShading", properties, false);
            MaterialProperty cutoff = FindProperty("_Cutoff", properties);
            MaterialProperty normalMap = FindProperty("_BumpMap", properties);
            MaterialProperty normalScale = FindProperty("_BumpScale", properties);
            MaterialProperty smoothness = FindProperty("_Smoothness", properties);
            MaterialProperty maskMap = FindProperty("_MaskMap", properties, false);

            MaterialProperty globalScale = FindProperty("_GlobalGridScale", properties);
            MaterialProperty globalHue = FindProperty("_GlobalHueVar", properties);
            MaterialProperty globalSat = FindProperty("_GlobalSatVar", properties);
            MaterialProperty globalLum = FindProperty("_GlobalLumVar", properties);

            MaterialProperty localScale = FindProperty("_LocalNoiseScale", properties);
            MaterialProperty localType = FindProperty("_LocalNoiseType", properties);
            MaterialProperty localHue = FindProperty("_LocalHueVar", properties);
            MaterialProperty localSat = FindProperty("_LocalSatVar", properties);
            MaterialProperty localLum = FindProperty("_LocalLumVar", properties);

            MaterialProperty specHighlights = FindProperty("_SpecularHighlights", properties, false);
            MaterialProperty envReflections = FindProperty("_EnvironmentReflections", properties, false);

            DrawSurfaceOptionsSection(materialEditor, properties, "LoogaFoliage_SurfaceOptions");

            Section("Surface Inputs", "LoogaFoliage_SurfaceInputs", true, () =>
            {
                materialEditor.TexturePropertySingleLine(new GUIContent("Base Map (RGB) Alpha (A)"), baseMap,
                    baseColor);
                if (saturation != null) materialEditor.ShaderProperty(saturation, "Saturation");
                if (hueShift != null)
                {
                    materialEditor.ShaderProperty(hueShift, new GUIContent("Hue Shift",
                        "X: turn around the gray axis in radians. Y: share of the color before the turn that is added. " +
                        "Z: each axis component (0 = unit axis). W: extra turn of each plant in radians, times its " +
                        "variation (-1 to 1). (0, 0, 0, 0) keeps the color."));
                }
                if (baseMapDesaturation != null)
                {
                    materialEditor.ShaderProperty(baseMapDesaturation, new GUIContent("Base Map Desaturation",
                        "Desaturates the base map before the tint (Rec. 601 luma). Negative values add saturation."));
                }
                if (regionGrade != null)
                {
                    materialEditor.ShaderProperty(regionGrade, new GUIContent("Region Grade",
                        "Recolors the leaves with the shades of the Vegetation Grade Field."));
                }
                if (leafVariation != null)
                {
                    materialEditor.ShaderProperty(leafVariation, new GUIContent("Leaf Variation",
                        "Hue shift (degrees), saturation share, value share, clump size (m). Zero shares keep the " +
                        "color."));
                }
                materialEditor.ShaderProperty(cutoff, "Alpha Cutoff");
                EditorGUILayout.Space(2);
                materialEditor.TexturePropertySingleLine(new GUIContent("Normal Map"), normalMap, normalScale);
                EditorGUILayout.Space(2);
                materialEditor.ShaderProperty(smoothness, "Smoothness");
                if (maskMap != null)
                {
                    materialEditor.TexturePropertySingleLine(new GUIContent("Mask Map (G occlusion, A smoothness)",
                        "Smoothness multiplies the map smoothness."), maskMap);
                }
                EditorGUILayout.Space();
                materialEditor.TextureScaleOffsetProperty(baseMap);
            });

            DrawLightingModelInputsSection(materialEditor, properties, "LoogaFoliage_LightingModelInputs");

            DrawBacklightingSection(materialEditor, properties, "LoogaFoliage_Backlighting", thinLeaf: true);

            DrawCanopyDepthSection(materialEditor, properties, "LoogaFoliage_CanopyDepth");

            DrawVegetationWindSection(materialEditor, properties, "LoogaFoliage_ProceduralWind");

            DrawCoveringSection(materialEditor, properties, "LoogaFoliage_Covering");

            if (glowMap != null && glowColor != null && glowParams != null)
            {
                Section("Glow", "LoogaFoliage_Glow", false, () =>
                {
                    materialEditor.TexturePropertySingleLine(new GUIContent("Glow Map (R)",
                        "Emission mask. The HDR color sets the glow color."), glowMap, glowColor);
                    materialEditor.ShaderProperty(glowParams, new GUIContent("Glow",
                        "Intensity (0 is off), world noise scale (1/m), pulse speed, minimum share of the pulse."));
                    if (glowAlbedoTint != null)
                    {
                        materialEditor.ShaderProperty(glowAlbedoTint, new GUIContent("Tinted By Albedo",
                            "0 keeps the glow color. 1 multiplies the glow by the base map color (before the tint and grade)."));
                    }
                });
            }
            if (fuzzyShading != null)
            {
                Section("Fuzzy Shading", "LoogaFoliage_Fuzzy", false, () =>
                {
                    materialEditor.ShaderProperty(fuzzyShading, new GUIContent("Fuzzy Shading",
                        "X: weight at base map alpha 0. Y: weight at alpha 1. 0 is off. Darker facing surfaces and " +
                        "a lighter, less saturated rim, as velvet or fuzz."));
                });
            }

            Section("Global Color Variation", "LoogaFoliage_GlobalVar", true, () =>
            {
                materialEditor.ShaderProperty(globalScale, "Grid Scale");
                EditorGUILayout.Space(2);
                DrawMinMaxSlider(globalHue, "Hue Variation", -0.5f, 0.5f);
                DrawMinMaxSlider(globalSat, "Sat Variation", -1f, 1f);
                DrawMinMaxSlider(globalLum, "Lum Variation", -1f, 1f);
            });

            Section("Local Color Variation", "LoogaFoliage_LocalVar", true, () =>
            {
                materialEditor.ShaderProperty(localType, "Noise Type");
                materialEditor.ShaderProperty(localScale, "Noise Scale");
                EditorGUILayout.Space(2);
                DrawMinMaxSlider(localHue, "Hue Variation", -0.5f, 0.5f);
                DrawMinMaxSlider(localSat, "Sat Variation", -1f, 1f);
                DrawMinMaxSlider(localLum, "Lum Variation", -1f, 1f);
            });

            Section("Advanced Options", "LoogaFoliage_AdvancedOptions", false, () =>
            {
                if (specHighlights != null) materialEditor.ShaderProperty(specHighlights, "Specular Highlights");
                if (envReflections != null) materialEditor.ShaderProperty(envReflections, "Environment Reflections");
                materialEditor.EnableInstancingField();
                materialEditor.RenderQueueField();
            });
        }
    }
}
