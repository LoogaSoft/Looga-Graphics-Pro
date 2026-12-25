using System.IO;
using System.Linq;
using UnityEditor;
using UnityEngine;

namespace LoogaSoft.GraphicsOptions.Editor
{
    /// <summary>Shows the quality table as a grid: a row for each option of a group, a column for each quality level.</summary>
    [CustomEditor(typeof(LoogaQualityTable))]
    internal sealed class LoogaQualityTableEditor : UnityEditor.Editor
    {
        private const float NameWidth = 150f;
        private const float LevelWidth = 60f;

        /// <summary>Selects the quality table of the project. Without one, the user picks a place for a new table.</summary>
        internal static void OpenTable()
        {
            LoogaQualityTable table = LoogaGraphicsOptions.Table;
            if (table == null)
            {
                string folder = EditorUtility.SaveFolderPanel("Folder for the quality table (a Resources folder)", "Assets", "Resources");
                if (string.IsNullOrEmpty(folder)) return;

                string path = FileUtil.GetProjectRelativePath(folder);
                if (Path.GetFileName(path) != "Resources")
                {
                    EditorUtility.DisplayDialog("Quality Table", "Choose a folder with the name Resources in this project.", "OK");
                    return;
                }
                table = CreateInstance<LoogaQualityTable>();
                AssetDatabase.CreateAsset(table, $"{path}/{LoogaQualityTable.ResourceName}.asset");
            }
            Selection.activeObject = table;
            EditorGUIUtility.PingObject(table);
        }

        #region Built-in
        private void OnEnable()
        {
            Undo.undoRedoPerformed += LoogaGraphicsOptions.Refresh;
        }

        private void OnDisable()
        {
            Undo.undoRedoPerformed -= LoogaGraphicsOptions.Refresh;
        }

        public override void OnInspectorGUI()
        {
            EditorGUILayout.HelpBox("What each quality level sets. Bold values replace the default of the package. The best level is the look " +
                "of the project, so it should match the project settings.", MessageType.None);
            foreach (LoogaQualityGroup group in LoogaGraphicsOptions.Groups)
            {
                DrawHeading(group);
                foreach (LoogaGraphicsOption option in LoogaGraphicsOptions.Options.Where(option => option.Group == group))
                {
                    DrawOption(option);
                }
            }
        }
        #endregion

        private static void DrawHeading(LoogaQualityGroup group)
        {
            EditorGUILayout.Space();
            using (new EditorGUILayout.HorizontalScope())
            {
                GUILayout.Label(new GUIContent(group.Name, group.Description), EditorStyles.boldLabel, GUILayout.Width(NameWidth));
                foreach (LoogaQualityLevel quality in group.Levels)
                {
                    GUILayout.Label(quality.ToString(), EditorStyles.miniLabel, GUILayout.MinWidth(LevelWidth));
                }
            }
        }

        private void DrawOption(LoogaGraphicsOption option)
        {
            var table = (LoogaQualityTable)target;
            string[] levels = option.Levels.ToArray();
            using (new EditorGUILayout.HorizontalScope())
            {
                GUILayout.Label(new GUIContent(option.Name, option.Tooltip), GUILayout.Width(NameWidth));
                foreach (LoogaQualityLevel quality in option.Group.Levels)
                {
                    int level = table.GetLevel(option, quality);
                    GUIStyle style = table.Replaces(option, quality) ? s_replaced ??= CreateReplacedStyle() : EditorStyles.popup;
                    int choice = EditorGUILayout.Popup(level, levels, style, GUILayout.MinWidth(LevelWidth));
                    if (choice == level) continue;

                    Undo.RecordObject(table, "Change Quality Table");
                    table.SetLevel(option, quality, choice);
                    EditorUtility.SetDirty(table);
                    LoogaGraphicsOptions.Refresh();
                }
            }
        }

        private static GUIStyle s_replaced;

        private static GUIStyle CreateReplacedStyle()
        {
            return new GUIStyle(EditorStyles.popup) { fontStyle = FontStyle.Bold };
        }
    }
}
