using System.Collections.Generic;
using LoogaSoft.PostProcessing;
using LoogaSoft.Shadows;
using UnityEditor;
using UnityEngine;
using UnityEngine.Rendering.Universal;

namespace LoogaSoft.GraphicsOptions.Editor
{
    /// <summary>
    /// Shows in the inspector of the URP asset which of its settings Looga replaces. They are not read-only, because URP still uses them in
    /// some cases, for example for reflection probes.
    /// </summary>
    [InitializeOnLoad]
    internal static class PipelineAssetNote
    {
        static PipelineAssetNote()
        {
            UnityEditor.Editor.finishedDefaultHeaderGUI += Draw;
        }

        private static void Draw(UnityEditor.Editor editor)
        {
            if (editor.target is not UniversalRenderPipelineAsset pipeline) return;

            string note = Describe(pipeline);
            if (note.Length == 0) return;

            EditorGUILayout.HelpBox(note, MessageType.Info);
            if (GUILayout.Button("Open Graphics Options")) LoogaGraphicsOptionsWindow.OpenQualityTable();
        }

        /// <summary>The settings of the URP asset that Looga replaces, or an empty text.</summary>
        internal static string Describe(UniversalRenderPipelineAsset pipeline)
        {
            var lines = new List<string>();
            if (HasFeature<LoogaShadowRendererFeature>(pipeline))
            {
                lines.Add("Sun shadows: Looga Shadows draws them. Main Light Shadow Resolution and Cascade Count are only for reflection probes " +
                    "and previews. Max Distance is for these and for the other lights.");
            }
            if (LoogaUpscaling.Mode != LoogaUpscalingMode.Off && LoogaUpscaling.IsAvailable)
            {
                lines.Add("Upscaling: the Upscaling Mode of the Graphics Options is on. It replaces the upscaler, its quality mode and " +
                    "Render Scale. The values here are for Upscaling Mode Off.");
            }
            return lines.Count == 0 ? string.Empty : "Looga Graphics Pro replaces settings of this asset.\n" + string.Join("\n", lines);
        }

        private static bool HasFeature<T>(UniversalRenderPipelineAsset pipeline) where T : ScriptableRendererFeature
        {
            foreach (ScriptableRendererData renderer in pipeline.rendererDataList)
            {
                if (renderer != null && renderer.rendererFeatures.Exists(feature => feature is T { isActive: true })) return true;
            }
            return false;
        }
    }
}
