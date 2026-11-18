using System.Collections.Generic;
using UnityEditor;
using UnityEditor.Build;
using UnityEditor.Build.Reporting;
using UnityEngine;
using UnityEngine.Rendering;
using UnityEngine.Rendering.Universal;

namespace LoogaSoft.Shadows.Editor
{
    /// <summary>
    /// Stops a player build that would have no Looga Shadows. Looga Shadows publishes the main-light shadow through
    /// URP's screen-space contract (_MAIN_LIGHT_SHADOWS_SCREEN). URP's build stripping removes those shader variants
    /// unless the renderer has an active URP Screen Space Shadows feature. Below Looga Shadows that feature draws
    /// nothing: Looga Shadows turns URP's main-light shadows off before it runs.
    /// </summary>
    internal sealed class LoogaShadowBuildValidator : IPreprocessBuildWithReport
    {
        // URP's feature is internal, so it is identified by its type name.
        private const string UrpScreenSpaceShadowsType = "UnityEngine.Rendering.Universal.ScreenSpaceShadows";

        public int callbackOrder => 0;

        public void OnPreprocessBuild(BuildReport report)
        {
            var problems = new List<string>();
            foreach (UniversalRenderPipelineAsset asset in GetBuildPipelineAssets())
            {
                // URP combines the shader features of all renderers of a pipeline asset, so one renderer with an
                // active Screen Space Shadows feature keeps the variants for all of them.
                bool usesLoogaShadows = false;
                bool keepsScreenSpaceShadows = false;
                foreach (UniversalRendererData rendererData in GetRenderers(asset))
                {
                    int shadows = FindActiveFeature(rendererData, feature => feature is LoogaShadowRendererFeature);
                    int screenSpaceShadows = FindActiveFeature(
                        rendererData,
                        feature => feature.GetType().FullName == UrpScreenSpaceShadowsType);
                    usesLoogaShadows |= shadows >= 0;
                    keepsScreenSpaceShadows |= screenSpaceShadows >= 0;
                    if (shadows >= 0 && screenSpaceShadows >= 0 && screenSpaceShadows < shadows)
                    {
                        Debug.LogWarning(
                            "[Looga Shadows] " + AssetDatabase.GetAssetPath(rendererData) + ": move URP's Screen " +
                            "Space Shadows below Looga Shadows. Above it, URP draws its own screen-space shadow pass " +
                            "every frame, which Looga Shadows then replaces.",
                            rendererData);
                    }
                }

                if (usesLoogaShadows && !keepsScreenSpaceShadows)
                {
                    problems.Add(AssetDatabase.GetAssetPath(asset) + ": add URP's Screen Space Shadows renderer " +
                        "feature below Looga Shadows on one of its renderers.");
                }
            }

            if (problems.Count > 0)
            {
                throw new BuildFailedException(
                    "Looga Shadows would render no shadows in this build: URP strips the screen-space shadow " +
                    "shader variants (_MAIN_LIGHT_SHADOWS_SCREEN) when no renderer of a pipeline asset has an active " +
                    "Screen Space Shadows feature. " + string.Join(" ", problems));
            }
        }

        private static int FindActiveFeature(
            UniversalRendererData rendererData,
            System.Predicate<ScriptableRendererFeature> match)
        {
            List<ScriptableRendererFeature> features = rendererData.rendererFeatures;
            for (int index = 0; index < features.Count; index++)
            {
                if (features[index] != null && features[index].isActive && match(features[index]))
                    return index;
            }

            return -1;
        }

        // The pipeline assets of the default render pipeline and of every quality level.
        private static IEnumerable<UniversalRenderPipelineAsset> GetBuildPipelineAssets()
        {
            var assets = new HashSet<UniversalRenderPipelineAsset>();
            if (GraphicsSettings.defaultRenderPipeline is UniversalRenderPipelineAsset defaultAsset)
                assets.Add(defaultAsset);
            for (int level = 0; level < QualitySettings.count; level++)
            {
                if (QualitySettings.GetRenderPipelineAssetAt(level) is UniversalRenderPipelineAsset asset)
                    assets.Add(asset);
            }

            return assets;
        }

        private static IEnumerable<UniversalRendererData> GetRenderers(UniversalRenderPipelineAsset asset)
        {
            SerializedProperty list = new SerializedObject(asset).FindProperty("m_RendererDataList");
            for (int index = 0; list != null && index < list.arraySize; index++)
            {
                if (list.GetArrayElementAtIndex(index).objectReferenceValue is UniversalRendererData data)
                    yield return data;
            }
        }
    }
}
