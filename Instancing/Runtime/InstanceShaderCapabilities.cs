using System;
using UnityEngine;
using UnityEngine.Rendering;

namespace LoogaSoft.Instancing
{
    /// <summary>Actual URP pass coverage, inspected before instance ownership.</summary>
    [Flags]
    [UnityEngine.Scripting.APIUpdating.MovedFrom(true, "LoogaSoft.Terrain.Instances", "LoogaSoft.Terrain.Instances", "InstanceShaderCapabilities")]
    public enum InstanceShaderCapabilities
    {
        None = 0, Surface = 1, Depth = 2, DepthNormals = 4, Shadow = 8, Motion = 16, Deferred = 32,
        /// <summary>Looga Shadows page writes (the LoogaShadowPages pass, LoogaShadowPageWrite.hlsl).</summary>
        ShadowPages = 64
    }

    /// <summary>Shader diagnostics without a shader-name allow-list.</summary>
    [UnityEngine.Scripting.APIUpdating.MovedFrom(true, "LoogaSoft.Terrain.Instances", "LoogaSoft.Terrain.Instances", "InstanceShaderInspection")]
    public static class InstanceShaderInspection
    {
        /// <summary>Read LightMode tags from the shader's active subshader.</summary>
        public static InstanceShaderCapabilities Inspect(Material material)
        {
            if (!material) return InstanceShaderCapabilities.None;
            var result = InstanceShaderCapabilities.None;
            int subshader = FindUrpSubshader(material.shader);
            if (subshader < 0) return result;
            for (int i = 0; i < material.shader.GetPassCountInSubshader(subshader); i++)
            {
                string mode = material.shader.FindPassTagValue(subshader, i, new ShaderTagId("LightMode")).name;
                if (!material.GetShaderPassEnabled(mode))
                {
                    continue;
                }
                switch (mode.ToLowerInvariant())
                {
                    case "": case "universalforward": case "universalforwardonly": case "srpdefaultunlit": result |= InstanceShaderCapabilities.Surface; break;
                    case "universalgbuffer": result |= InstanceShaderCapabilities.Surface | InstanceShaderCapabilities.Deferred; break;
                    case "depthonly": result |= InstanceShaderCapabilities.Depth; break;
                    case "depthnormals": case "depthnormalsonly": result |= InstanceShaderCapabilities.DepthNormals; break;
                    case "shadowcaster": result |= InstanceShaderCapabilities.Shadow; break;
                    case "motionvectors": result |= InstanceShaderCapabilities.Motion; break;
                    case "loogashadowpages": result |= InstanceShaderCapabilities.ShadowPages; break;
                }
            }
            return result;
        }
        /// <summary>Check standard DOTS variants and the caller's required passes. This does not change the material.</summary>
        /// <remarks>Editor checks include custom draw passes. Player checks cannot detect variants removed during a build.</remarks>
        public static bool TryValidate(Material material, InstanceShaderCapabilities required, out string reason)
        {
            if (!material || !material.shader || !material.shader.isSupported)
            {
                reason = "The material needs a supported shader.";
                return false;
            }
            if (material.renderQueue > 2500)
            {
                reason = "Transparent instance sorting is not supported.";
                return false;
            }
#if UNITY_EDITOR
            if (UnityEditor.ShaderUtil.ShaderHasError(material.shader))
            {
                reason = "The shader has compiler errors. Keep the source renderer native and resolve the shader diagnostics before conversion.";
                return false;
            }
#endif
            var missing = required & ~Inspect(material);
            if (missing != InstanceShaderCapabilities.None)
            {
                reason = "Missing enabled passes: " + missing;
                return false;
            }
            Shader shader = material.shader;
            if (!shader.keywordSpace.FindKeyword("DOTS_INSTANCING_ON").isValid)
            {
                reason = "The shader has no DOTS_INSTANCING_ON variant.";
                return false;
            }
#if UNITY_EDITOR
            var data = UnityEditor.ShaderUtil.GetShaderData(shader);
            int subshader = FindUrpSubshader(shader);
            if (subshader < 0)
            {
                reason = "The shader has no URP subshader.";
                return false;
            }
            for (int i = 0; i < material.shader.GetPassCountInSubshader(subshader); i++)
            {
                string mode = shader.FindPassTagValue(subshader, i, new ShaderTagId("LightMode")).name;
                string lower = mode.ToLowerInvariant();
                // Virtual geometry draws its passes (resolve, masked rasters) with its own data. The instance renderer
                // never draws them.
                if (!material.GetShaderPassEnabled(mode) || lower == "meta" || lower == "sceneselectionpass" ||
                    lower == "picking" || lower == "universal2d" || lower == "xrmotionvectors" ||
                    InstancePrototype.IsVirtualGeometryPass(mode))
                {
                    continue;
                }
                // GetPassKeywords emits "Snippet not found" for UsePass. Inspect Unity's resolved compiler declarations.
                if (!DeclaresDotsInstancing(data.GetSubshader(subshader).GetPass(i).SourceCode))
                {
                    reason = "Pass '" + mode + "' has no DOTS_INSTANCING_ON variant.";
                    return false;
                }
            }
#endif
            reason = null;
            return true;
        }

        /// <summary>
        /// Reads a subshader tag of the material. Material.GetTag reads only the active subshader.
        /// No URP subshader is active before the render pipeline exists, for example while the editor loads the scene
        /// at launch. Then this method reads the tag from the URP subshader.
        /// </summary>
        /// <returns>The tag value, or an empty string.</returns>
        public static string GetTag(Material material, string tag)
        {
            if (!material || !material.shader) return string.Empty;
            string value = material.GetTag(tag, false, string.Empty);
            if (value.Length > 0) return value;
            int subshader = FindUrpSubshader(material.shader);
            return subshader < 0 ? string.Empty : material.shader.FindSubshaderTagValue(subshader, new ShaderTagId(tag)).name;
        }

        /// <summary>
        /// True when the material's shader can move vertices over time (wind, interaction or displacement), so a
        /// cached shadow of it would not follow the motion. Deforming: a Looga deformation or displacement tag, or a
        /// shader property whose name contains "wind" (vendor wind shaders have no Looga tag). A false "deforming"
        /// result only keeps a caster dynamic.
        /// </summary>
        public static bool CanDeform(Material material)
        {
            if (!material || !material.shader) return false;
            if (GetTag(material, "LoogaInstanceDeformation").Length > 0 ||
                GetTag(material, "LoogaInstanceDisplacement").Length > 0) return true;
            Shader shader = material.shader;
            for (int i = 0; i < shader.GetPropertyCount(); i++)
            {
                if (shader.GetPropertyName(i).IndexOf("wind", StringComparison.OrdinalIgnoreCase) >= 0) return true;
            }
            return false;
        }

        // Unity 6.3 declares the keyword as 1. Unity 6.7 declares a keyword type flag, for example (1 << 0).
        private static bool DeclaresDotsInstancing(string source)
        {
            const string declaration = "#define DOTS_INSTANCING_ON_KEYWORD_DECLARED ";
            int index = source.IndexOf(declaration, StringComparison.Ordinal);
            if (index < 0) return false;
            int start = index + declaration.Length;
            int end = source.IndexOf('\n', start);
            string value = (end < 0 ? source.Substring(start) : source.Substring(start, end - start)).Trim();
            return value.Length > 0 && value != "0";
        }

        private static int FindUrpSubshader(Shader shader)
        {
            for (int i = 0; i < shader.subshaderCount; i++)
            {
                if (shader.FindSubshaderTagValue(i, new ShaderTagId("RenderPipeline")).name == "UniversalPipeline") return i;
            }
            return -1;
        }
    }
}
