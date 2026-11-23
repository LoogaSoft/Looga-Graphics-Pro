using UnityEditor;
using UnityEngine;

namespace LoogaSoft.Shadows.Editor
{
    /// <summary>
    /// Adds the Scene view Looga Shadows quality to the Scene Camera menu of each Scene view. The setting is per user
    /// and applies to all Scene views.
    /// </summary>
    [InitializeOnLoad]
    internal static class LoogaShadowSceneViewMenu
    {
        private static readonly GUIContent HeaderLabel = new("Shadows (Looga)");
        private static readonly GUIContent QualityLabel = new("Quality",
            "Looga Shadows tier of the Scene view. Same As Game shows the shadows of the game camera. A lower tier " +
            "uses fewer, coarser levels and a smaller page pool, so the editor renders faster and uses less memory. " +
            "This setting is per user and applies to all Scene views.");

        static LoogaShadowSceneViewMenu()
        {
            SceneViewCameraWindow.additionalSettingsGui -= DrawSettings;
            SceneViewCameraWindow.additionalSettingsGui += DrawSettings;
        }

        private static void DrawSettings(SceneView sceneView)
        {
            EditorGUILayout.LabelField(HeaderLabel, EditorStyles.boldLabel);
            EditorGUI.BeginChangeCheck();
            var quality = (LoogaShadowSceneViewQuality)EditorGUILayout.EnumPopup(QualityLabel,
                LoogaShadowSceneView.Quality);
            if (EditorGUI.EndChangeCheck())
            {
                LoogaShadowSceneView.Quality = quality;
                SceneView.RepaintAll();
            }
        }
    }
}
