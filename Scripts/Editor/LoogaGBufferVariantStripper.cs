using System.Collections.Generic;
using System.Linq;
using UnityEditor.Build;
using UnityEditor.Rendering;
using UnityEngine;
using UnityEngine.Rendering;
using UnityEngine.Rendering.Universal;

namespace LoogaSoft.Lighting.Editor
{
    /// <summary>
    /// Removes the G-buffer variants of a player build for a state that URP never has in this project: without native
    /// render passes (Unity 6.7 and newer always enable the keyword), and with the other G-buffer normal format than the
    /// renderers use. The second rule also covers compute shaders that write the G-buffer.
    /// </summary>
    internal sealed class LoogaGBufferVariantStripper : IPreprocessShaders, IPreprocessComputeShaders
    {
        private const string RenderPassKeyword = "_RENDER_PASS_ENABLED";
        private const string NormalsKeyword = "_GBUFFER_NORMALS_OCT";

        private static readonly ShaderTagId LightModeTag = new("LightMode");
        private static readonly HashSet<string> LightModes = new() { "UniversalGBuffer", "VgResolve", "VgShadeCopy" };

        // After URP's stripping, which removes the variants with the render pass keyword when no renderer needs them.
        public int callbackOrder => 100;

        public void OnProcessShader(Shader shader, ShaderSnippetData snippet, IList<ShaderCompilerData> data)
        {
#if UNITY_6000_7_OR_NEWER
            if (data.Count < 2 || !LightModes.Contains(shader.FindPassTagValue((int)snippet.pass.SubshaderIndex,
                (int)snippet.pass.PassIndex, LightModeTag).name))
            {
                return;
            }
            KeepState(data, RenderPassKeyword, true);
#endif
        }

        public void OnProcessComputeShader(ComputeShader shader, string kernelName, IList<ShaderCompilerData> data)
        {
            bool[] accurate = Renderers().Select(renderer => renderer.accurateGbufferNormals).Distinct().ToArray();
            if (accurate.Length == 1) KeepState(data, NormalsKeyword, accurate[0]);
        }

        // Removes the variants with the other state of the keyword. No variant goes when none has the wanted state.
        private static void KeepState(IList<ShaderCompilerData> data, string keyword, bool enabled)
        {
            if (!data.Any(variant => HasKeyword(variant, keyword) == enabled)) return;

            for (int i = data.Count - 1; i >= 0; i--)
            {
                if (HasKeyword(data[i], keyword) != enabled) data.RemoveAt(i);
            }
        }

        private static bool HasKeyword(in ShaderCompilerData variant, string name)
        {
            foreach (ShaderKeyword keyword in variant.shaderKeywordSet.GetShaderKeywords())
            {
                if (keyword.name == name) return true;
            }
            return false;
        }

        private static IEnumerable<UniversalRendererData> Renderers()
        {
            var assets = new HashSet<RenderPipelineAsset> { GraphicsSettings.defaultRenderPipeline };
            for (int level = 0; level < QualitySettings.count; level++)
            {
                assets.Add(QualitySettings.GetRenderPipelineAssetAt(level));
            }
            return assets.OfType<UniversalRenderPipelineAsset>().SelectMany(asset => asset.rendererDataList.ToArray())
                .OfType<UniversalRendererData>();
        }
    }
}
