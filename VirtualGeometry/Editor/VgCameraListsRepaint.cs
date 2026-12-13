using UnityEditor;
using UnityEditorInternal;

namespace LoogaSoft.VirtualGeometry.Editor
{
    /// <summary>
    /// Redraws the editor views when the virtual geometry camera lists grew after a frame that dropped clusters
    /// (<see cref="VgCameraRenderer.CameraListsGrew"/>). A Scene view draws only on demand, so without this the frame
    /// with missing clusters stays on screen until the next input.
    /// </summary>
    [InitializeOnLoad]
    internal static class VgCameraListsRepaint
    {
        static VgCameraListsRepaint()
        {
            VgCameraRenderer.CameraListsGrew += InternalEditorUtility.RepaintAllViews;
        }
    }
}
