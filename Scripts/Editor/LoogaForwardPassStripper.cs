using System.Collections.Generic;
using System.IO;
using System.Text.RegularExpressions;
using UnityEditor;
using UnityEditor.Build;
using UnityEditor.Build.Reporting;
using UnityEditor.Rendering;
using UnityEngine;
using UnityEngine.Rendering;
using UnityEngine.Rendering.Universal;

namespace LoogaSoft.Lighting.Editor
{
    /// <summary>
    /// Removes the UniversalForward passes that a deferred build never draws. URP draws UniversalForward only for
    /// transparent objects when the renderer is Deferred or Deferred+, but it keeps the variants of opaque materials.
    /// A forward variant holds every Looga lighting model and takes 80 to 100 seconds to compile.
    /// </summary>
    /// <remarks>
    /// A shader takes part with the SubShader tag "LoogaForwardPass" = "TransparentOnly". Its UniversalForward pass is
    /// removed when all these are true: every renderer of every pipeline asset of the build is Deferred or Deferred+, the
    /// SubShader has a UniversalGBuffer pass, the shader's queue is opaque and no material asset of the project has a
    /// transparent queue with the shader. A material that becomes transparent only at run time needs the pass: turn off
    /// "Strip Opaque Forward Passes" (Project Settings > LoogaSoft > Lighting).
    /// </remarks>
    internal sealed class LoogaForwardPassStripper : IPreprocessShaders, IPreprocessBuildWithReport,
        IPostprocessBuildWithReport
    {
        private const string ForwardLightMode = "UniversalForward";
        private const string GBufferLightMode = "UniversalGBuffer";
        private const string TransparentOnly = "TransparentOnly";

        private static readonly ShaderTagId LightModeTag = new("LightMode");
        private static readonly ShaderTagId ForwardPassTag = new("LoogaForwardPass");
        // A material document in a text asset (class 21), its shader and its queue.
        private static readonly Regex MaterialShader = new(@"m_Shader: \{fileID: -?\d+, guid: (\w+)", RegexOptions.Compiled);
        private static readonly Regex MaterialQueue = new(@"m_CustomRenderQueue: (-?\d+)", RegexOptions.Compiled);

        private static bool? s_AllDeferred;
        private static HashSet<string> s_TransparentShaders;
        private static readonly Dictionary<(Shader Shader, int SubShader), bool> s_Strips = new();
        private static long s_RemovedVariants;
        private static readonly HashSet<string> s_RemovedShaders = new();

        // Before URP's stripping, so that it does not process these variants.
        public int callbackOrder => -100;

        public void OnPreprocessBuild(BuildReport report)
        {
            s_AllDeferred = null;
            s_TransparentShaders = null;
            s_Strips.Clear();
            s_RemovedVariants = 0;
            s_RemovedShaders.Clear();
        }

        public void OnProcessShader(Shader shader, ShaderSnippetData snippet, IList<ShaderCompilerData> data)
        {
            if (!LoogaLightingVariantProfile.instance.StripOpaqueForwardPasses || data.Count == 0 ||
                shader.FindPassTagValue((int)snippet.pass.SubshaderIndex, (int)snippet.pass.PassIndex, LightModeTag).name !=
                ForwardLightMode ||
                !Strips(shader, (int)snippet.pass.SubshaderIndex))
            {
                return;
            }

            s_RemovedVariants += data.Count;
            s_RemovedShaders.Add(shader.name);
            data.Clear();
        }

        public void OnPostprocessBuild(BuildReport report)
        {
            if (s_RemovedVariants > 0 && LoogaLightingVariantProfile.instance.LogBuildReport)
            {
                Debug.Log("[Looga Lighting] Removed " + s_RemovedVariants.ToString("N0") +
                    " forward variants of opaque materials (all renderers are deferred): " +
                    string.Join(", ", s_RemovedShaders) + ".");
            }
        }

        private static bool Strips(Shader shader, int subshader)
        {
            if (!s_Strips.TryGetValue((shader, subshader), out bool strips))
            {
                strips = shader.FindSubshaderTagValue(subshader, ForwardPassTag).name == TransparentOnly &&
                    shader.renderQueue <= (int)RenderQueue.GeometryLast && HasGBufferPass(shader, subshader) &&
                    (s_AllDeferred ??= AllRenderersDeferred()) && !HasTransparentMaterial(shader);
                s_Strips[(shader, subshader)] = strips;
            }

            return strips;
        }

        private static bool HasGBufferPass(Shader shader, int subshader)
        {
            for (int pass = 0; pass < shader.GetPassCountInSubshader(subshader); pass++)
            {
                if (shader.FindPassTagValue(subshader, pass, LightModeTag).name == GBufferLightMode)
                    return true;
            }

            return false;
        }

        // True when every renderer of the default pipeline and of all quality levels is Deferred or Deferred+.
        private static bool AllRenderersDeferred()
        {
            bool any = false;
            var assets = new HashSet<RenderPipelineAsset> { GraphicsSettings.defaultRenderPipeline };
            for (int level = 0; level < QualitySettings.count; level++)
            {
                assets.Add(QualitySettings.GetRenderPipelineAssetAt(level));
            }

            foreach (RenderPipelineAsset asset in assets)
            {
                if (asset == null)
                    continue;
                if (asset is not UniversalRenderPipelineAsset universal)
                    return false;

                foreach (ScriptableRendererData data in universal.rendererDataList)
                {
                    if (data == null)
                        continue;
                    if (data is not UniversalRendererData renderer ||
                        renderer.renderingMode != RenderingMode.Deferred &&
                        renderer.renderingMode != RenderingMode.DeferredPlus)
                        return false;

                    any = true;
                }
            }

            return any;
        }

        // True when a material asset with the shader has a transparent queue.
        private static bool HasTransparentMaterial(Shader shader)
        {
            string path = AssetDatabase.GetAssetPath(shader);
            return string.IsNullOrEmpty(path) ||
                (s_TransparentShaders ??= FindTransparentShaders()).Contains(AssetDatabase.AssetPathToGUID(path));
        }

        // The shader GUIDs of all material assets with a transparent queue, from the text of the assets: loading the
        // materials of a large project would also load their textures. Material documents inside other assets count.
        private static HashSet<string> FindTransparentShaders()
        {
            var shaders = new HashSet<string>();
            foreach (string guid in AssetDatabase.FindAssets("t:Material"))
            {
                string path = AssetDatabase.GUIDToAssetPath(guid);
                string extension = Path.GetExtension(path);
                if (extension is ".mat" or ".asset" or ".prefab" && File.Exists(path))
                {
                    string text = File.ReadAllText(path);
                    if (text.StartsWith("%YAML"))
                    {
                        AddTransparentShaders(text, shaders);
                        continue;
                    }
                }

                // Binary assets and imported models.
                foreach (Object item in AssetDatabase.LoadAllAssetsAtPath(path))
                {
                    if (item is Material material && material.shader != null &&
                        material.renderQueue > (int)RenderQueue.GeometryLast)
                    {
                        shaders.Add(AssetDatabase.AssetPathToGUID(AssetDatabase.GetAssetPath(material.shader)));
                    }
                }
            }

            return shaders;
        }

        internal static void AddTransparentShaders(string yaml, HashSet<string> shaders)
        {
            foreach (string document in yaml.Split("--- !u!"))
            {
                if (!document.StartsWith("21 "))
                    continue;

                Match shader = MaterialShader.Match(document);
                Match queue = MaterialQueue.Match(document);
                if (shader.Success && queue.Success &&
                    int.Parse(queue.Groups[1].Value) > (int)RenderQueue.GeometryLast)
                {
                    shaders.Add(shader.Groups[1].Value);
                }
            }
        }
    }
}
