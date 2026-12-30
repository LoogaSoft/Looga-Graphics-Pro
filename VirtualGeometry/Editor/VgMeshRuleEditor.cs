using UnityEditor;
using UnityEngine;

namespace LoogaSoft.VirtualGeometry.Editor
{
    // The project settings page of the virtual geometry rule and the override in the header of models and mesh assets.
    [InitializeOnLoad]
    internal static class VgMeshRuleEditor
    {
        private const string SettingsPath = "Project/LoogaSoft/Virtual Geometry";

        private static readonly GUIContent OverrideLabel = new("Virtual Geometry",
            "Project Rule: the rule of Project Settings > LoogaSoft > Virtual Geometry decides. Always: every static " +
            "mesh of this asset gets virtual geometry. Never: no mesh of this asset gets it.");

        private static (int Files, long Bytes) _cacheSize;

        static VgMeshRuleEditor()
        {
            UnityEditor.Editor.finishedDefaultHeaderGUI += DrawOverride;
        }

        #region Settings
        [SettingsProvider]
        private static SettingsProvider CreateProvider()
        {
            return new SettingsProvider(SettingsPath, SettingsScope.Project)
            {
                label = "Virtual Geometry",
                activateHandler = (_, _) => _cacheSize = VgMeshCache.Measure(),
                guiHandler = DrawSettings,
                keywords = new[] { "Looga", "Virtual", "Geometry", "Nanite", "Triangles", "Rule" }
            };
        }

        [MenuItem("LoogaSoft/Graphics Pro/Virtual Geometry/Project Rule", priority = 22)]
        private static void OpenSettings()
        {
            SettingsService.OpenProjectSettings(SettingsPath);
        }

        private static void DrawSettings(string searchContext)
        {
            VgMeshRule rule = VgMeshRule.instance;
            EditorGUILayout.Space(6f);
            EditorGUILayout.HelpBox("Static meshes with at least the minimum triangle count get virtual geometry " +
                "data. The data is built the first time a mesh is drawn with virtual geometry materials and is kept " +
                "in the Library folder. A player build puts the data of each scene into that scene.", MessageType.Info);

            EditorGUI.BeginChangeCheck();
            bool enabled = EditorGUILayout.Toggle(new GUIContent("Rule Enabled", "Off: only assets with the " +
                "override Always and .vgmesh files get virtual geometry."), rule.Enabled);
            int minimum = EditorGUILayout.DelayedIntField(new GUIContent("Minimum Triangles", "Meshes with fewer " +
                "triangles keep the mesh path. The override Always and foliage (leaf cards with opaque leaf geometry, " +
                "meshes with a wind skeleton) ignore this value."), rule.MinimumTriangles);
            bool coarse = EditorGUILayout.Toggle(new GUIContent("Coarse Plant Shapes", "Small plants with leaf cards (at " +
                "most 2 m) get simpler far versions. Distant grass then draws faster into the shadows. Loaded plants " +
                "change at once. The first change builds these meshes in the background."), rule.CoarsePlantShapes);
            if (EditorGUI.EndChangeCheck())
            {
                rule.Enabled = enabled;
                rule.MinimumTriangles = minimum;
                rule.CoarsePlantShapes = coarse;
                rule.SaveSettings();
                VgPlacedObjects.CheckAll();
            }

            EditorGUILayout.Space(8f);
            EditorGUILayout.LabelField("Cache", $"{_cacheSize.Files} meshes, " +
                $"{_cacheSize.Bytes / (1024f * 1024f):F1} MB in {VgMeshCache.Folder}");
            if (GUILayout.Button("Clear Cache", GUILayout.Width(120f)))
            {
                VgMeshCache.Clear();
                _cacheSize = VgMeshCache.Measure();
            }
        }
        #endregion

        #region Override
        private static void DrawOverride(UnityEditor.Editor editor)
        {
            if (editor.targets.Length != 1) return;

            string path = AssetDatabase.GetAssetPath(editor.target);
            if (string.IsNullOrEmpty(path)) return;

            AssetImporter importer = AssetImporter.GetAtPath(path);
            // A model shows the header of its importer. A mesh asset shows the header of its main mesh.
            bool model = importer is ModelImporter && editor.target == importer;
            bool meshAsset = editor.target is Mesh && AssetDatabase.IsMainAsset(editor.target);
            if (!model && !meshAsset) return;

            bool canStore = VgMeshRule.CanStoreOverride(importer);
            using (new EditorGUI.DisabledScope(!canStore))
            {
                EditorGUI.BeginChangeCheck();
                var value = (VgMeshOverride)EditorGUILayout.EnumPopup(OverrideLabel, VgMeshRule.GetOverride(importer));
                if (EditorGUI.EndChangeCheck() && VgMeshRule.TrySetOverride(importer, value))
                {
                    importer.SaveAndReimport();
                }
            }
            if (!canStore)
            {
                EditorGUILayout.HelpBox("The import user data of this asset belongs to another tool. The project rule " +
                    "applies.", MessageType.None);
            }
        }
        #endregion
    }
}
