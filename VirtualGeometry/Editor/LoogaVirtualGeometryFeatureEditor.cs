using UnityEditor;

namespace LoogaSoft.VirtualGeometry.Editor
{
    /// <summary>
    /// The inspector of <see cref="LoogaVirtualGeometryFeature"/>: the settings, then the support report (what virtual
    /// geometry can use on this device and in this renderer, and the path that it takes).
    /// </summary>
    [CustomEditor(typeof(LoogaVirtualGeometryFeature))]
    public sealed class LoogaVirtualGeometryFeatureEditor : UnityEditor.Editor
    {
        public override void OnInspectorGUI()
        {
            DrawDefaultInspector();
            var feature = (LoogaVirtualGeometryFeature)target;
            VgSupportReport report = feature.Support ?? VgSupport.Get(feature.Renderer,
                VgSupport.FindRendererData(feature));
            EditorGUILayout.Space();
            EditorGUILayout.HelpBox(report.ToString(), !report.Draws ? MessageType.Warning :
                string.IsNullOrEmpty(report.Missing) ? MessageType.Info : MessageType.Warning);
        }
    }
}
