using UnityEditor;
using UnityEngine;

namespace LoogaSoft.Atmosphere.Editor
{
    /// <summary>
    /// Draws the Scene and Game views for a few frames after the sky changed in Edit mode. The ambient light comes back
    /// from the GPU some frames later, and the editor draws no frames by itself.
    /// </summary>
    [InitializeOnLoad]
    internal static class LoogaSkyEditorRefresh
    {
        private const int RefreshFrames = 8;

        private static int _framesLeft;

        static LoogaSkyEditorRefresh()
        {
            LoogaSky.Applied += OnSkyApplied;
        }

        private static void OnSkyApplied()
        {
            if (Application.isPlaying) return;

            if (_framesLeft <= 0)
            {
                EditorApplication.update += Refresh;
            }

            _framesLeft = RefreshFrames;
        }

        private static void Refresh()
        {
            _framesLeft--;
            if (_framesLeft <= 0)
            {
                EditorApplication.update -= Refresh;
            }

            EditorApplication.QueuePlayerLoopUpdate();
            SceneView.RepaintAll();
        }
    }
}
