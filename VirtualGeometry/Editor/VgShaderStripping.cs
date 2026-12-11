using System.Collections.Generic;
using UnityEditor.Build;
using UnityEditor.Build.Reporting;
using UnityEditor.Rendering;
using UnityEngine;
using UnityEngine.Rendering;
using UnityEngine.Rendering.Universal;

namespace LoogaSoft.VirtualGeometry.Editor
{
    /// <summary>
    /// Removes the virtual geometry shader code from a player build when no URP renderer of the build has an active
    /// <see cref="LoogaVirtualGeometryFeature"/>: the material passes of the resolve contract and the masked rasters,
    /// the hidden virtual geometry shaders and the virtual geometry compute shaders (all in Resources folders, so a
    /// build always takes them).
    /// </summary>
    public sealed class VgShaderStripping : IPreprocessShaders, IPreprocessComputeShaders, IPreprocessBuildWithReport
    {
        // The compute shaders of the package (Resources), by asset name.
        private static readonly HashSet<string> ComputeShaders = new()
        {
            "LoogaVgCull", "LoogaVgRaster", "LoogaVgClassify", "LoogaVgScene", "LoogaVgShadowRaster"
        };

        private static bool? s_FeatureUsed;

        /// <summary>The order of the build callbacks.</summary>
        public int callbackOrder => 0;

        /// <summary>
        /// True when a build without the feature removes this shader pass: a virtual geometry pass of a material
        /// (resolve, masked visibility, masked shadow, compute shading copy) or a pass of a hidden virtual geometry shader.
        /// </summary>
        public static bool IsVirtualGeometryPass(string shaderName, string passName)
        {
            return passName == VgScene.ResolvePassName || passName == VgScene.MaskedVisibilityPassName ||
                passName == VgScene.MaskedShadowPassName || passName == VgMaterials.ShadeCopyPassName ||
                shaderName == "Hidden/Looga/Virtual Geometry" ||
                shaderName == "Hidden/Looga/Virtual Geometry Atomic";
        }

        /// <summary>
        /// True when a URP renderer of the default pipeline or of a quality level has an active feature.
        /// </summary>
        public static bool AnyRendererUsesFeature()
        {
            var assets = new List<RenderPipelineAsset> { GraphicsSettings.defaultRenderPipeline };
            for (int level = 0; level < QualitySettings.count; level++)
            {
                assets.Add(QualitySettings.GetRenderPipelineAssetAt(level));
            }
            foreach (RenderPipelineAsset asset in assets)
            {
                if (asset is not UniversalRenderPipelineAsset universal) continue;

                foreach (ScriptableRendererData data in universal.rendererDataList)
                {
                    if (data == null) continue;

                    foreach (ScriptableRendererFeature feature in data.rendererFeatures)
                    {
                        if (feature is LoogaVirtualGeometryFeature && feature.isActive) return true;
                    }
                }
            }
            return false;
        }

        /// <summary>Reads once for the build whether a renderer uses the feature.</summary>
        public void OnPreprocessBuild(BuildReport report)
        {
            s_FeatureUsed = AnyRendererUsesFeature();
        }

        /// <summary>Removes the virtual geometry passes when no renderer of the build uses the feature.</summary>
        public void OnProcessShader(Shader shader, ShaderSnippetData snippet, IList<ShaderCompilerData> data)
        {
            s_FeatureUsed ??= AnyRendererUsesFeature();
            if (s_FeatureUsed.Value || !IsVirtualGeometryPass(shader.name, snippet.passName)) return;

            data.Clear();
        }

        /// <summary>Removes the virtual geometry compute shaders when no renderer uses the feature.</summary>
        public void OnProcessComputeShader(ComputeShader shader, string kernelName, IList<ShaderCompilerData> data)
        {
            s_FeatureUsed ??= AnyRendererUsesFeature();
            if (s_FeatureUsed.Value || !ComputeShaders.Contains(shader.name)) return;

            data.Clear();
        }
    }
}
