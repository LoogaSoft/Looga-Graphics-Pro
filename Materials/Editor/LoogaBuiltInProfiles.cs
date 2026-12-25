using System;
using UnityEngine;
using UnityEngine.Rendering;

namespace LoogaSoft.Materials.Editor
{
    /// <summary>
    /// Migration profiles for the URP shaders and the Shader Graph Lit convention. Each method creates the profile in
    /// memory. Save it with AssetDatabase.CreateAsset to edit it.
    /// </summary>
    public static class LoogaBuiltInProfiles
    {
        public const string LoogaLitShader = "LoogaSoft/Lit";
        public const string UrpLitShader = "Universal Render Pipeline/Lit";
        public const string UrpSimpleLitShader = "Universal Render Pipeline/Simple Lit";
        public const string UrpUnlitShader = "Universal Render Pipeline/Unlit";

        // Surface settings that URP Lit, Simple Lit, Unlit and Looga Lit share by name.
        private static readonly string[] SurfaceFloats = { "_Surface", "_Cull", "_AlphaClip", "_Cutoff" };

        /// <summary>URP Lit to Looga Lit: the same maps and values, by property.</summary>
        public static LoogaMaterialProfile UrpLit()
        {
            LoogaMaterialProfile profile = Create(UrpLitShader);
            AddTexture(profile, "_BaseMap", "_BaseMap");
            AddColor(profile, "_BaseColor", "_BaseColor");
            AddTexture(profile, "_BumpMap", "_BumpMap");
            AddFloat(profile, "_BumpScale", "_BumpScale");
            AddFloat(profile, "_WorkflowMode", "_WorkflowMode");
            AddFloat(profile, "_Metallic", "_Metallic");
            AddTexture(profile, "_MetallicGlossMap", "_MetallicGlossMap");
            AddColor(profile, "_SpecColor", "_SpecColor");
            AddTexture(profile, "_SpecGlossMap", "_SpecGlossMap");
            AddFloat(profile, "_Smoothness", "_BaseSmoothnessScale");
            AddFloat(profile, "_SmoothnessTextureChannel", "_SmoothnessTextureChannel");
            AddTexture(profile, "_OcclusionMap", "_OcclusionMap");
            AddFloat(profile, "_OcclusionStrength", "_OcclusionStrength");
            AddTexture(profile, "_EmissionMap", "_EmissionMap");
            AddColor(profile, "_EmissionColor", "_EmissionColor");
            AddFloat(profile, "_SpecularHighlights", "_SpecularHighlights");
            AddFloat(profile, "_EnvironmentReflections", "_EnvironmentReflections");
            AddFloat(profile, "_ReceiveShadows", "_ReceiveShadows");
            AddSurface(profile);
            profile.CopiedKeywords.Add("_EMISSION");
            return profile;
        }

        /// <summary>URP Simple Lit to Looga Lit (metallic workflow, metallic 0).</summary>
        public static LoogaMaterialProfile UrpSimpleLit()
        {
            LoogaMaterialProfile profile = Create(UrpSimpleLitShader);
            AddTexture(profile, "_BaseMap", "_BaseMap");
            AddColor(profile, "_BaseColor", "_BaseColor");
            AddTexture(profile, "_BumpMap", "_BumpMap");
            AddFloat(profile, "_Smoothness", "_BaseSmoothnessScale");
            AddTexture(profile, "_EmissionMap", "_EmissionMap");
            AddColor(profile, "_EmissionColor", "_EmissionColor");
            AddFloat(profile, "_ReceiveShadows", "_ReceiveShadows");
            AddSurface(profile);
            profile.Constants.Add(LoogaConstantRule.FloatValue("_WorkflowMode", 1f));
            profile.Constants.Add(LoogaConstantRule.FloatValue("_Metallic", 0f));
            profile.CopiedKeywords.Add("_EMISSION");
            return profile;
        }

        /// <summary>
        /// URP Unlit to Looga Lit with the same look: black base color, the unlit color as emission, no specular
        /// highlights and no reflections.
        /// </summary>
        public static LoogaMaterialProfile UrpUnlit()
        {
            LoogaMaterialProfile profile = Create(UrpUnlitShader);
            AddTexture(profile, "_BaseMap", "_EmissionMap");
            AddColor(profile, "_BaseColor", "_EmissionColor");
            AddSurface(profile);
            profile.Constants.Add(LoogaConstantRule.ColorValue("_BaseColor", Color.black));
            profile.Constants.Add(LoogaConstantRule.FloatValue("_Metallic", 0f));
            profile.Constants.Add(LoogaConstantRule.FloatValue("_BaseSmoothnessScale", 0f));
            profile.Constants.Add(LoogaConstantRule.FloatValue("_SpecularHighlights", 0f));
            profile.Constants.Add(LoogaConstantRule.FloatValue("_EnvironmentReflections", 0f));
            profile.Constants.Add(LoogaConstantRule.Keyword("_EMISSION", true));
            return profile;
        }

        /// <summary>
        /// A first profile for a Shader Graph material: the main texture, main color and normal map by their
        /// property flags, the URP surface settings by name, and smoothness and metallic by name. Review the dry-run
        /// report and add graph-specific rules before applying it.
        /// </summary>
        public static LoogaMaterialProfile Convention(Shader source)
        {
            LoogaMaterialProfile profile = LoogaMaterialProfile.Create(source, Shader.Find(LoogaLitShader));
            for (int i = 0; i < source.GetPropertyCount(); i++)
            {
                string name = source.GetPropertyName(i);
                ShaderPropertyFlags flags = source.GetPropertyFlags(i);
                ShaderPropertyType type = source.GetPropertyType(i);
                if ((flags & ShaderPropertyFlags.MainTexture) != 0)
                {
                    AddTexture(profile, name, "_BaseMap");
                }
                else if ((flags & ShaderPropertyFlags.MainColor) != 0)
                {
                    AddColor(profile, name, "_BaseColor");
                }
                else if ((flags & ShaderPropertyFlags.Normal) != 0 && type == ShaderPropertyType.Texture)
                {
                    AddTexture(profile, name, "_BumpMap");
                }
                else if (IsNumber(type) && Array.IndexOf(SurfaceFloats, name) >= 0)
                {
                    AddFloat(profile, name, name);
                }
                else if (IsNumber(type) && name.IndexOf("smooth", StringComparison.OrdinalIgnoreCase) >= 0 &&
                    !profile.Properties.Exists(rule => rule.Target == "_BaseSmoothnessScale"))
                {
                    AddFloat(profile, name, "_BaseSmoothnessScale");
                }
                else if (IsNumber(type) && name.IndexOf("metal", StringComparison.OrdinalIgnoreCase) >= 0 &&
                    !profile.Properties.Exists(rule => rule.Target == "_Metallic"))
                {
                    AddFloat(profile, name, "_Metallic");
                }
            }
            return profile;
        }

        #region Helpers
        private static LoogaMaterialProfile Create(string sourceShader)
        {
            return LoogaMaterialProfile.Create(Shader.Find(sourceShader), Shader.Find(LoogaLitShader));
        }

        private static void AddSurface(LoogaMaterialProfile profile)
        {
            foreach (string name in SurfaceFloats)
            {
                if (profile.SourceShader != null && profile.SourceShader.FindPropertyIndex(name) >= 0) AddFloat(profile, name, name);
            }
        }

        private static bool IsNumber(ShaderPropertyType type)
        {
            return type == ShaderPropertyType.Float || type == ShaderPropertyType.Range;
        }

        private static void AddTexture(LoogaMaterialProfile profile, string source, string target)
        {
            profile.Properties.Add(new LoogaPropertyRule(source, target, LoogaPropertyKind.Texture));
        }

        private static void AddColor(LoogaMaterialProfile profile, string source, string target)
        {
            profile.Properties.Add(new LoogaPropertyRule(source, target, LoogaPropertyKind.Color));
        }

        private static void AddFloat(LoogaMaterialProfile profile, string source, string target)
        {
            profile.Properties.Add(new LoogaPropertyRule(source, target, LoogaPropertyKind.Float));
        }
        #endregion
    }
}
