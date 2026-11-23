using System.Collections.Generic;
using UnityEditor;
using UnityEditor.Build;
using UnityEditor.Build.Reporting;
using UnityEditor.Rendering;
using UnityEngine;
using UnityEngine.Rendering;

namespace LoogaSoft.Lighting.Editor
{
    /// <summary>
    /// Keeps the forward variants (LoogaLightingModelKeywords.hlsl) of the lighting models that the renderers of the build
    /// use. Without a Looga Lighting feature in the build, all variants stay.
    /// </summary>
    internal sealed class LoogaLightingModelStripper : IPreprocessShaders, IPreprocessBuildWithReport
    {
        private static HashSet<LoogaLightingFeature.LightingModel> s_Models;

        public int callbackOrder => -90;

        public void OnPreprocessBuild(BuildReport report)
        {
            s_Models = null;
        }

        public void OnProcessShader(Shader shader, ShaderSnippetData snippet, IList<ShaderCompilerData> data)
        {
            if (data.Count == 0 || snippet.shaderType != ShaderType.Fragment ||
                LoogaLightingShaderVariantStripper.IsMasterDeferredShader(shader.name))
                return;

            LocalKeyword custom = shader.keywordSpace.FindKeyword(
                LoogaLightingFeature.GetLightingModelKeyword(LoogaLightingFeature.LightingModel.Custom));
            if (!custom.isValid || !ShaderUtil.PassHasKeyword(shader, snippet.pass, custom, snippet.shaderType,
                data[0].shaderCompilerPlatform))
                return;

            s_Models ??= LoogaMasterDeferredCompileProfile.GetReferencedModels();
            if (s_Models.Count == 0)
                return;

            for (int index = data.Count - 1; index >= 0; index--)
            {
                if (!s_Models.Contains(GetModel(shader, data[index])))
                    data.RemoveAt(index);
            }
        }

        private static LoogaLightingFeature.LightingModel GetModel(Shader shader, in ShaderCompilerData variant)
        {
            foreach (LoogaLightingFeature.LightingModel model in LoogaLightingFeature.KeywordModels)
            {
                LocalKeyword keyword = shader.keywordSpace.FindKeyword(LoogaLightingFeature.GetLightingModelKeyword(model));
                if (keyword.isValid && variant.shaderKeywordSet.IsEnabled(keyword))
                    return model;
            }

            return LoogaLightingFeature.LightingModel.DisneyBurley;
        }
    }
}
