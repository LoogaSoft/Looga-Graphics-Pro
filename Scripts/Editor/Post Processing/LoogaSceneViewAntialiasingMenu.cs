using System.Linq;
using UnityEditor;
using UnityEngine;
using UnityEngine.Rendering;
using UnityEngine.Rendering.Universal;

namespace LoogaSoft.PostProcessing.Editor
{
    /// <summary>
    /// Adds the Scene view anti-aliasing settings to the Scene Camera menu of each Scene view.
    /// The settings are per user and apply to all Scene views.
    /// </summary>
    [InitializeOnLoad]
    internal static class LoogaSceneViewAntialiasingMenu
    {
        private static readonly GUIContent HeaderLabel = new("Rendering (Looga)");
        private static readonly GUIContent ModeLabel = new("Anti-aliasing",
            "Post-process anti-aliasing of the Scene view. URP renders the Scene view without anti-aliasing. " +
            "This setting is per user and applies to all Scene views.");
        private static readonly GUIContent QualityLabel = new("Quality", "SMAA quality. High gives the smoothest edges.");
        private static readonly GUIContent MsaaLabel = new("MSAA (Experimental)",
            "Multisample anti-aliasing of the Scene view. Only Forward and Forward+ renderers support MSAA.");

        private static readonly GUIContent[] ModeOptions = { new("Off"), new("FXAA"), new("SMAA"), new("TAA") };
        private static readonly int[] ModeValues =
        {
            (int)AntialiasingMode.None,
            (int)AntialiasingMode.FastApproximateAntialiasing,
            (int)AntialiasingMode.SubpixelMorphologicalAntiAliasing,
            (int)AntialiasingMode.TemporalAntiAliasing
        };
        private static readonly GUIContent[] MsaaOptions = { new("Off"), new("2x"), new("4x"), new("8x") };
        private static readonly int[] MsaaValues = { 1, 2, 4, 8 };

        static LoogaSceneViewAntialiasingMenu()
        {
            LoogaSoft.Instancing.LoogaSceneViewSettings.Add(DrawSettings);
        }

        private static void DrawSettings(SceneView sceneView)
        {
            if (GraphicsSettings.currentRenderPipeline is not UniversalRenderPipelineAsset asset) return;

            EditorGUILayout.LabelField(HeaderLabel, EditorStyles.boldLabel);
            EditorGUI.BeginChangeCheck();

            AntialiasingMode mode = (AntialiasingMode)EditorGUILayout.IntPopup(ModeLabel,
                (int)LoogaSceneViewAntialiasing.Mode, ModeOptions, ModeValues);
            AntialiasingQuality quality = LoogaSceneViewAntialiasing.Quality;
            if (mode == AntialiasingMode.SubpixelMorphologicalAntiAliasing)
            {
                EditorGUI.indentLevel++;
                quality = (AntialiasingQuality)EditorGUILayout.EnumPopup(QualityLabel, quality);
                EditorGUI.indentLevel--;
            }

            bool supportsMsaa = LoogaSceneViewAntialiasing.SupportsMsaa(asset.scriptableRenderer);
            int msaaSamples;
            using (new EditorGUI.DisabledScope(!supportsMsaa))
            {
                msaaSamples = EditorGUILayout.IntPopup(MsaaLabel, supportsMsaa ? LoogaSceneViewAntialiasing.MsaaSamples : 1,
                    MsaaOptions, MsaaValues);
            }

            if (EditorGUI.EndChangeCheck())
            {
                LoogaSceneViewAntialiasing.Mode = mode;
                LoogaSceneViewAntialiasing.Quality = quality;
                if (supportsMsaa)
                {
                    LoogaSceneViewAntialiasing.MsaaSamples = msaaSamples;
                }
                SceneView.RepaintAll();
            }

            DrawNotes(sceneView, asset, mode, supportsMsaa);
        }

        private static void DrawNotes(SceneView sceneView, UniversalRenderPipelineAsset asset, AntialiasingMode mode,
            bool supportsMsaa)
        {
            if (!HasActiveFeature(asset))
            {
                DrawNote("Add the Looga Post Processing feature to the default URP renderer. " +
                         "The feature applies these settings.");
                return;
            }
            if (!supportsMsaa)
            {
                DrawNote("The default renderer uses deferred rendering. Deferred rendering does not support MSAA.");
            }
            if (mode != AntialiasingMode.None && !sceneView.sceneViewState.showImageEffects)
            {
                DrawNote("Anti-aliasing runs in post-processing. Turn on Post Processing in the Scene view effects menu.");
            }
            if (mode == AntialiasingMode.TemporalAntiAliasing)
            {
                DrawNote("TAA is the Looga temporal pass, as in the Game view. Objects that you move have no motion, so they can " +
                         "smear for a moment.");
            }
        }

        private static void DrawNote(string text)
        {
            EditorGUILayout.LabelField(text, EditorStyles.wordWrappedMiniLabel);
        }

        // Scene view cameras always use the default renderer of the active URP asset.
        private static bool HasActiveFeature(UniversalRenderPipelineAsset asset)
        {
            SerializedProperty defaultIndex = new SerializedObject(asset).FindProperty("m_DefaultRendererIndex");
            int index = defaultIndex != null ? defaultIndex.intValue : 0;
            if (index < 0 || index >= asset.rendererDataList.Length) return false;

            ScriptableRendererData data = asset.rendererDataList[index];
            return data != null && data.rendererFeatures.Any(feature =>
                feature is LoogaPostProcessingFeature && feature.isActive);
        }
    }
}
