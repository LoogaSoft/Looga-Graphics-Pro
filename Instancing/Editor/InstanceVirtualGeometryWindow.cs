using System.Collections.Generic;
using System.Linq;
using UnityEditor;
using UnityEngine;

namespace LoogaSoft.Instancing.Editor
{
    // Lists the live Looga Instancing prototypes with their virtual geometry route: virtual geometry or meshes, and the
    // reason for the meshes (as the Nanite view of Unreal lists fallback meshes).
    internal sealed class InstanceVirtualGeometryWindow : EditorWindow
    {
        private readonly List<InstanceVirtualGeometryRoute> _routes = new();
        private Vector2 _scroll;
        private bool _meshesOnly;
        private string _filter = string.Empty;

        [MenuItem("LoogaSoft/Graphics Pro/Virtual Geometry/Prototypes", priority = 23)]
        private static void Open()
        {
            GetWindow<InstanceVirtualGeometryWindow>("VG Prototypes").Collect();
        }

        #region Built-in
        private void OnFocus()
        {
            Collect();
        }

        private void OnGUI()
        {
            using (new EditorGUILayout.HorizontalScope(EditorStyles.toolbar))
            {
                if (GUILayout.Button("Refresh", EditorStyles.toolbarButton, GUILayout.Width(60f))) Collect();
                _meshesOnly = GUILayout.Toggle(_meshesOnly, "Meshes Only", EditorStyles.toolbarButton,
                    GUILayout.Width(90f));
                _filter = EditorGUILayout.TextField(_filter, EditorStyles.toolbarSearchField);
            }
            DrawSummary();
            DrawRoutes();
        }
        #endregion

        #region Draw
        private void DrawSummary()
        {
            int virtualPrototypes = _routes.Count(route => route.VirtualGeometry);
            int virtualInstances = _routes.Where(route => route.VirtualGeometry).Sum(route => route.Instances);
            EditorGUILayout.LabelField($"Virtual geometry: {virtualPrototypes} prototypes, {virtualInstances} " +
                $"instances. Meshes: {_routes.Count - virtualPrototypes} prototypes, " +
                $"{_routes.Where(route => !route.VirtualGeometry).Sum(route => route.Instances)} instances.",
                EditorStyles.boldLabel);
            foreach (IGrouping<string, InstanceVirtualGeometryRoute> group in _routes
                .Where(route => !route.VirtualGeometry).GroupBy(route => ReasonKind(route.Reason))
                .OrderByDescending(group => group.Count()))
            {
                EditorGUILayout.LabelField($"  {group.Count()} prototypes", group.Key, EditorStyles.miniLabel);
            }
        }

        private void DrawRoutes()
        {
            _scroll = EditorGUILayout.BeginScrollView(_scroll);
            foreach (InstanceVirtualGeometryRoute route in _routes)
            {
                if (_meshesOnly && route.VirtualGeometry) continue;
                if (_filter.Length > 0 && route.Name.IndexOf(_filter, System.StringComparison.OrdinalIgnoreCase) < 0 &&
                    (route.Reason ?? string.Empty).IndexOf(_filter, System.StringComparison.OrdinalIgnoreCase) < 0)
                {
                    continue;
                }
                using (new EditorGUILayout.HorizontalScope())
                {
                    string label = route.VirtualGeometry ? $"VG ({route.Parts})" : "Mesh";
                    GUILayout.Label(label, GUILayout.Width(56f));
                    if (GUILayout.Button(route.Name, EditorStyles.linkLabel, GUILayout.Width(220f)) && route.Source)
                    {
                        Selection.activeObject = route.Source;
                        EditorGUIUtility.PingObject(route.Source);
                    }
                    GUILayout.Label(route.Instances.ToString(), GUILayout.Width(56f));
                    GUILayout.Label(route.Reason ?? string.Empty, EditorStyles.wordWrappedMiniLabel);
                }
            }
            EditorGUILayout.EndScrollView();
        }
        #endregion

        #region Collect
        private void Collect()
        {
            _routes.Clear();
            foreach (InstanceRenderer renderer in InstanceOcclusion.Renderers)
            {
                renderer.GetVirtualGeometryRoutes(_routes);
            }
            _routes.Sort((a, b) => a.VirtualGeometry != b.VirtualGeometry ? (a.VirtualGeometry ? 1 : -1) :
                b.Instances.CompareTo(a.Instances));
            Repaint();
        }

        // The reason without the names in quotes and the numbers, so equal reasons group.
        private static string ReasonKind(string reason)
        {
            if (string.IsNullOrEmpty(reason)) return "(no reason)";

            string text = System.Text.RegularExpressions.Regex.Replace(reason, "'[^']*'", "'*'");
            return System.Text.RegularExpressions.Regex.Replace(text, "[0-9]+", "#");
        }
        #endregion
    }
}
