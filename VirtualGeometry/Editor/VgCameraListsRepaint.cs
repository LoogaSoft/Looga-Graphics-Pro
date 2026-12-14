using UnityEditor;
using UnityEditorInternal;

namespace LoogaSoft.VirtualGeometry.Editor
{
    /// <summary>
    /// Redraws the editor views when the virtual geometry camera lists grew after a frame that dropped clusters
    /// (<see cref="VgCameraRenderer.CameraListsGrew"/>), and after geometry streaming installed pages
    /// (<see cref="VgScene.GeometryStreamed"/>). A Scene view draws only on demand, so without this the frame with
    /// missing clusters or coarser streamed detail stays on screen until the next input.
    /// </summary>
    [InitializeOnLoad]
    internal static class VgCameraListsRepaint
    {
        static VgCameraListsRepaint()
        {
            VgCameraRenderer.CameraListsGrew += InternalEditorUtility.RepaintAllViews;
            // Only the Scene views: they draw on demand (the Game view and other windows need no redraw).
            VgScene.GeometryStreamed += SceneView.RepaintAll;
        }
    }
}
