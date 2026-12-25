#if UNITY_EDITOR
using System;
using System.Collections.Generic;
using UnityEditor;
#if UNITY_6000_5_OR_NEWER
using UnityEngine.UIElements;
#endif

namespace LoogaSoft.Instancing
{
    /// <summary>
    /// Extra IMGUI settings in the camera settings window of the Scene view (the camera button of its toolbar). From Unity
    /// 6.5 the window uses UI Toolkit and takes one function that creates the extra settings: this class sets that function
    /// once and draws all callbacks in it, after the settings of a function that was set before. Before Unity 6.5 the window
    /// calls each IMGUI callback.
    /// </summary>
    public static class LoogaSceneViewSettings
    {
#if UNITY_6000_5_OR_NEWER
        private static readonly List<Action<SceneView>> s_Draws = new();
        private static Func<SceneView, VisualElement> s_Earlier;
        private static bool s_Installed;
#endif

        /// <summary>Adds a callback that draws settings with EditorGUILayout. A second add of the same callback does nothing.</summary>
        public static void Add(Action<SceneView> draw)
        {
#if UNITY_6000_5_OR_NEWER
            if (!s_Draws.Contains(draw)) s_Draws.Add(draw);
            if (s_Installed) return;
            s_Installed = true;
            s_Earlier = SceneViewCameraWindow.createAdditionalSettingsGUI;
            SceneViewCameraWindow.createAdditionalSettingsGUI = Create;
#else
            SceneViewCameraWindow.additionalSettingsGui -= draw;
            SceneViewCameraWindow.additionalSettingsGui += draw;
#endif
        }

#if UNITY_6000_5_OR_NEWER
        private static VisualElement Create(SceneView sceneView)
        {
            var root = new VisualElement();
            VisualElement earlier = s_Earlier?.Invoke(sceneView);
            if (earlier != null) root.Add(earlier);
            root.Add(new IMGUIContainer(() =>
            {
                foreach (Action<SceneView> draw in s_Draws) draw(sceneView);
            }));
            return root;
        }
#endif
    }
}
#endif
