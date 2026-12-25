using System.Collections.Generic;
using System.Diagnostics;
using UnityEngine;
using Debug = UnityEngine.Debug;
using Object = UnityEngine.Object;

namespace LoogaSoft.VirtualGeometry
{
    /// <summary>
    /// Warnings in the editor for virtual geometry materials that draw the slower VgResolve pixel pass although the compute
    /// shading is on (<see cref="VgComputeShading"/>). One warning for each material, and one for each shader when the reason
    /// applies to all its materials. The comparison switches and hidden shaders (tests, benchmarks) give no warning.
    /// </summary>
    internal static class VgPixelPassWarnings
    {
        private const string Title = "Looga virtual geometry: slow pixel pass instead of compute shading for ";

        private static readonly HashSet<Object> Reported = new();
        private static readonly HashSet<string> ReportedKeywords = new();

        /// <summary>Checks a material that does not shade in compute in this frame.</summary>
        [Conditional("UNITY_EDITOR")]
        public static void Check(VgComputeShading shading, Material material)
        {
            Shader shader = material.shader;
            if (Reported.Contains(material) || Reported.Contains(shader) || shader.name.StartsWith("Hidden/")) return;

            string reason = shading.PixelPassReason(material, out bool wholeShader);
            if (reason == null) return;

            Reported.Add(wholeShader ? shader : material);
            string subject = wholeShader ? $"all materials of the shader '{shader.name}' (for example '{material.name}')" :
                $"the material '{material.name}' ({shader.name})";
            Debug.LogWarning($"{Title}{subject}. Reason: {reason}.", material);
        }

        /// <summary>Checks the global keywords: one of them can turn the compute shading off for all materials.</summary>
        [Conditional("UNITY_EDITOR")]
        public static void CheckGlobalKeywords()
        {
            string keyword = VgComputeShading.EnabledUnsupportedKeyword;
            if (keyword == null || !ReportedKeywords.Add(keyword)) return;

            Debug.LogWarning($"{Title}all materials. Reason: a renderer feature or a lighting setting turns on the keyword " +
                $"{keyword}, which the compute shading does not have.");
        }
    }
}
