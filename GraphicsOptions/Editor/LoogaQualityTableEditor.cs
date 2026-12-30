using System;
using System.IO;
using System.Linq;
using UnityEditor;
using UnityEngine;

namespace LoogaSoft.GraphicsOptions.Editor
{
    /// <summary>
    /// Shows the quality table as a grid: a row for each option of a group, a column for each quality level. The Graphics Options window has it
    /// in a tab.
    /// </summary>
    [CustomEditor(typeof(LoogaQualityTable))]
    internal sealed class LoogaQualityTableEditor : UnityEditor.Editor
    {
        private const float NameShare = 0.34f;
        private const float Gap = 3f;

        private static readonly LoogaQualityLevel[] s_levels = (LoogaQualityLevel[])Enum.GetValues(typeof(LoogaQualityLevel));
        private static readonly GUIContent s_startLabel = new("Start Quality", "The quality of the project before a player chooses one. It is " +
            "the \"project setting\" in the Settings tab.");
        private static readonly GUIContent[] s_startChoices = s_levels.Select(level => level.ToString()).Prepend("None (use the assets)")
            .Select(name => new GUIContent(name)).ToArray();
        private static GUIStyle s_replaced;

        /// <summary>Makes the quality table of the project in a folder that the user picks.</summary>
        internal static void CreateTable()
        {
            string folder = EditorUtility.SaveFolderPanel("Folder for the quality table (a Resources folder)", "Assets", "Resources");
            if (string.IsNullOrEmpty(folder)) return;

            string path = FileUtil.GetProjectRelativePath(folder);
            if (Path.GetFileName(path) != "Resources")
            {
                EditorUtility.DisplayDialog("Quality Table", "Choose a folder with the name Resources in this project.", "OK");
                return;
            }
            AssetDatabase.CreateAsset(CreateInstance<LoogaQualityTable>(), $"{path}/{LoogaQualityTable.ResourceName}.asset");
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
            DrawStartQuality();
            EditorGUILayout.Space();
            EditorGUILayout.LabelField("What each quality level sets, also in a build. This changes the project. Bold: not the default of the package.",
                EditorStyles.wordWrappedMiniLabel);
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

        private void DrawStartQuality()
        {
            var table = (LoogaQualityTable)target;
            int index = table.StartQuality is { } start ? (int)start + 1 : 0;
            int choice = EditorGUILayout.Popup(s_startLabel, index, s_startChoices);
            EditorGUILayout.LabelField(index == 0
                ? "The renderer asset and the scenes give the settings until a player chooses a quality."
                : "The game starts with this quality. The same settings in the renderer asset and in the scenes are locked.",
                EditorStyles.wordWrappedMiniLabel);
            if (choice == index) return;

            Undo.RecordObject(table, "Change Start Quality");
            table.StartQuality = choice == 0 ? null : s_levels[choice - 1];
            EditorUtility.SetDirty(table);
            LoogaGraphicsOptions.Refresh();
        }

        private static void DrawHeading(LoogaQualityGroup group)
        {
            EditorGUILayout.Space();
            Rect row = EditorGUILayout.GetControlRect();
            GUI.Label(GetNameRect(row), new GUIContent(group.Name, group.Description), EditorStyles.boldLabel);
            foreach (LoogaQualityLevel quality in group.Levels)
            {
                GUI.Label(GetLevelRect(row, group, quality), quality.ToString(), EditorStyles.miniLabel);
            }
            EditorGUI.DrawRect(new Rect(row.x, row.yMax, row.width, 1f), new Color(0.5f, 0.5f, 0.5f, 0.4f));
        }

        private void DrawOption(LoogaGraphicsOption option)
        {
            var table = (LoogaQualityTable)target;
            string[] levels = option.Levels.ToArray();
            Rect row = EditorGUILayout.GetControlRect();
            GUI.Label(GetNameRect(row), new GUIContent(option.Name, option.Tooltip));
            foreach (LoogaQualityLevel quality in option.Group.Levels)
            {
                int level = table.GetLevel(option, quality);
                GUIStyle style = table.Replaces(option, quality) ? s_replaced ??= CreateReplacedStyle() : EditorStyles.popup;
                int choice = EditorGUI.Popup(GetLevelRect(row, option.Group, quality), level, levels, style);
                if (choice == level) continue;

                Undo.RecordObject(table, "Change Quality Table");
                table.SetLevel(option, quality, choice);
                EditorUtility.SetDirty(table);
                LoogaGraphicsOptions.Refresh();
            }
        }

        private static Rect GetNameRect(Rect row)
        {
            return new Rect(row.x, row.y, row.width * NameShare - Gap, row.height);
        }

        // Each quality level has the same column in all groups. A level also covers the next columns that the group does not offer, because
        // the group uses it there.
        private static Rect GetLevelRect(Rect row, LoogaQualityGroup group, LoogaQualityLevel quality)
        {
            float width = row.width * (1f - NameShare) / s_levels.Length;
            int columns = s_levels.Count(level => group.GetNearest(level) == quality);
            return new Rect(row.x + row.width * NameShare + width * (int)quality, row.y, width * columns - Gap, row.height);
        }

        private static GUIStyle CreateReplacedStyle()
        {
            return new GUIStyle(EditorStyles.popup) { fontStyle = FontStyle.Bold };
        }
    }
}
