using System.Collections.Generic;
using System.IO;
using System.Linq;
using UnityEditor;
using UnityEditor.Build;
using UnityEditor.Build.Reporting;
using UnityEditor.Rendering;
using UnityEngine;
using UnityEngine.Rendering;
using UnityEngine.Rendering.Universal;

namespace LoogaSoft.VirtualGeometry.Editor
{
    /// <summary>
    /// Removes the virtual geometry shader code that a player build does not use.
    /// </summary>
    /// <remarks>
    /// Without an active <see cref="LoogaVirtualGeometryFeature"/> on a URP renderer of the build: the material passes of the
    /// resolve contract and the masked rasters, the hidden virtual geometry shaders and the virtual geometry compute shaders
    /// (all in Resources folders, so a build always takes them).
    /// With the feature: the VgResolve pixel pass of the materials that shade in compute (one variant takes one to three
    /// minutes to compile), and the compute shading variants that no material of the project uses.
    /// Increase the callback version with each change of the rules: Unity else reuses the shaders of the last build.
    /// </remarks>
    [BuildCallbackVersion(5)]
    public sealed class VgShaderStripping : IPreprocessShaders, IPreprocessComputeShaders, IPreprocessBuildWithReport,
        IPostprocessBuildWithReport
    {
        // The compute shaders of the package (Resources), by asset name.
        private static readonly HashSet<string> ComputeShaders = new()
        {
            "LoogaVgCull", "LoogaVgRaster", "LoogaVgClassify", "LoogaVgScene", "LoogaVgShadowRaster"
        };

        // The shaders of VgComputeShading.ManyMaterials.cs. They need the plugin of LoogaBindlessTextures.
        private static readonly HashSet<string> ManyMaterialComputeShaders = new()
        {
            "LoogaFoliageVgShadeMany", "LoogaFoliageVgMaterialRow", "LoogaBarkVgShadeMany", "LoogaBarkVgMaterialRow"
        };

        private const string TextureListPlugin = "looga_bindless.dll";

        private static bool? s_FeatureUsed;
        private static bool? s_ShadesInCompute;
        private static bool? s_HasTextureList;
        private static VgShadeMaterials s_Materials;
        private static int s_RemovedPixelVariants;
        private static int s_RemovedComputeVariants;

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
            return ActiveFeatures().Any();
        }

        /// <summary>
        /// True when a variant of the VgResolve pass has a keyword that the compute form of its shader does not cover, so
        /// the build keeps it: a keyword of the unsupported lists, or the keyword of run-time material values (their
        /// owner can need the pixel pass, VgMaterialValues.RequirePixelPass).
        /// </summary>
        /// <param name="keywords">The keywords of the variant.</param>
        /// <param name="unsupportedTag">The value of the shader tag "VgShadeUnsupportedKeywords".</param>
        /// <param name="valuesTag">The value of the shader tag "VgShadeMaterialValuesKeyword".</param>
        public static bool NeedsPixelPass(IEnumerable<string> keywords, string unsupportedTag, string valuesTag)
        {
            string[] unsupported = (unsupportedTag ?? string.Empty).Split(' ');
            foreach (string keyword in keywords)
            {
                if (keyword == valuesTag || unsupported.Contains(keyword) ||
                    VgComputeShading.UnsupportedKeywords.Any(global => global.name == keyword))
                {
                    return true;
                }
            }
            return false;
        }

        /// <summary>
        /// True for the shader stage whose VgResolve variants a build can leave out: the pixel stage. The other stages do not
        /// have the pixel keywords, so their variants do not show if a material needs the pass. A pass that loses its vertex
        /// stage is not in the build, also when its pixel variants are.
        /// </summary>
        public static bool StripsStage(ShaderType stage)
        {
            return stage == ShaderType.Fragment;
        }

        /// <summary>Clears the state of the last build.</summary>
        public void OnPreprocessBuild(BuildReport report)
        {
            s_FeatureUsed = null;
            s_ShadesInCompute = null;
            s_HasTextureList = null;
            s_Materials = null;
            s_RemovedPixelVariants = 0;
            s_RemovedComputeVariants = 0;
        }

        /// <summary>Removes the virtual geometry passes and variants that the build does not use.</summary>
        public void OnProcessShader(Shader shader, ShaderSnippetData snippet, IList<ShaderCompilerData> data)
        {
            if (!IsVirtualGeometryPass(shader.name, snippet.passName)) return;

            s_FeatureUsed ??= AnyRendererUsesFeature();
            if (!s_FeatureUsed.Value)
            {
                data.Clear();
                return;
            }
            var subshader = (int)snippet.pass.SubshaderIndex;
            if (snippet.passName != VgScene.ResolvePassName || !StripsStage(snippet.shaderType) ||
                string.IsNullOrEmpty(Tag(shader, subshader, VgComputeShading.ShadeComputeTag)) ||
                !(s_ShadesInCompute ??= ShadesInCompute()))
            {
                return;
            }

            string unsupported = Tag(shader, subshader, VgComputeShading.UnsupportedKeywordsTag);
            string values = Tag(shader, subshader, VgComputeShading.MaterialValuesKeywordTag);
            for (int i = data.Count - 1; i >= 0; i--)
            {
                if (NeedsPixelPass(KeywordNames(data[i]), unsupported, values)) continue;

                data.RemoveAt(i);
                s_RemovedPixelVariants++;
            }
        }

        /// <summary>Removes the virtual geometry compute shaders and variants that the build does not use.</summary>
        public void OnProcessComputeShader(ComputeShader shader, string kernelName, IList<ShaderCompilerData> data)
        {
            bool many = ManyMaterialComputeShaders.Contains(shader.name);
            if (many && !(s_HasTextureList ??= HasTextureList()))
            {
                data.Clear();
                return;
            }

            bool shades = kernelName == VgComputeShading.KernelName;
            if (!shades && !many && !ComputeShaders.Contains(shader.name)) return;

            s_FeatureUsed ??= AnyRendererUsesFeature();
            if (!s_FeatureUsed.Value)
            {
                data.Clear();
                return;
            }
            if (!shades) return;

            s_Materials ??= new VgShadeMaterials();
            for (int i = data.Count - 1; i >= 0; i--)
            {
                if (s_Materials.Uses(shader, KeywordNames(data[i]))) continue;

                data.RemoveAt(i);
                s_RemovedComputeVariants++;
            }
        }

        /// <summary>Logs what the build left out.</summary>
        public void OnPostprocessBuild(BuildReport report)
        {
            if (s_RemovedPixelVariants + s_RemovedComputeVariants == 0) return;

            Debug.Log($"[Virtual Geometry] The build leaves out {s_RemovedPixelVariants} variants of the VgResolve pixel pass " +
                $"(their materials shade in compute) and {s_RemovedComputeVariants} compute shading variants without a material.");
        }

        private static IEnumerable<UniversalRendererData> Renderers()
        {
            var assets = new HashSet<RenderPipelineAsset> { GraphicsSettings.defaultRenderPipeline };
            for (int level = 0; level < QualitySettings.count; level++)
            {
                assets.Add(QualitySettings.GetRenderPipelineAssetAt(level));
            }
            foreach (RenderPipelineAsset asset in assets)
            {
                if (asset is not UniversalRenderPipelineAsset universal) continue;

                foreach (ScriptableRendererData data in universal.rendererDataList.ToArray())
                {
                    if (data is UniversalRendererData renderer) yield return renderer;
                }
            }
        }

        private static IEnumerable<LoogaVirtualGeometryFeature> ActiveFeatures()
        {
            return Renderers().SelectMany(renderer => renderer.rendererFeatures).OfType<LoogaVirtualGeometryFeature>()
                .Where(feature => feature.isActive);
        }

        // True when each feature of the build has compute shading on and the target uses only Direct3D 12, where the kernels
        // are proven to compile. Else a material can need its pixel pass.
        private static bool ShadesInCompute()
        {
            return ActiveFeatures().All(feature => feature.ComputeShading) &&
                PlayerSettings.GetGraphicsAPIs(EditorUserBuildSettings.activeBuildTarget)
                    .All(api => api == GraphicsDeviceType.Direct3D12);
        }

        // True when the build has the plugin of LoogaBindlessTextures and can use Direct3D 12.
        private static bool HasTextureList()
        {
            BuildTarget target = EditorUserBuildSettings.activeBuildTarget;
            return PlayerSettings.GetGraphicsAPIs(target).Contains(GraphicsDeviceType.Direct3D12) &&
                PluginImporter.GetImporters(target).Any(plugin => Path.GetFileName(plugin.assetPath) == TextureListPlugin);
        }

        private static string Tag(Shader shader, int subshader, string tag)
        {
            return shader.FindSubshaderTagValue(subshader, new ShaderTagId(tag)).name;
        }

        private static List<string> KeywordNames(ShaderCompilerData variant)
        {
            return variant.shaderKeywordSet.GetShaderKeywords().Select(keyword => keyword.name).ToList();
        }
    }
}
