using System.Collections.Generic;
using System.Linq;
using UnityEditor;
using UnityEditor.SceneManagement;
using UnityEngine;
using UnityEngine.SceneManagement;
using UnityEngine.UIElements;

namespace LoogaSoft.Setup.Editor
{
    /// <summary>
    /// Shows what the installed Looga packages need in this project and in the open scene, with a button for each line and one
    /// for all of them.
    /// </summary>
    internal sealed class LoogaSetupWindow : EditorWindow
    {
        private const string GraphicsOptionsMenu = "Window/LoogaSoft/Graphics Options";
        private const float IconSize = 16f;

        private static readonly Dictionary<LoogaSetupSection, string> Headings = new()
        {
            [LoogaSetupSection.Project] = "Project",
            [LoogaSetupSection.Renderer] = "Renderer",
            [LoogaSetupSection.Scene] = "Scene"
        };

        private VisualElement _summary;
        private VisualElement _items;

        [MenuItem("Window/LoogaSoft/Setup")]
        internal static void Open()
        {
            GetWindow<LoogaSetupWindow>().Show();
        }

        #region Built-in
        private void OnEnable()
        {
            titleContent = new GUIContent("Looga Setup", EditorGUIUtility.IconContent("d_SettingsIcon").image);
            minSize = new Vector2(360f, 240f);
            EditorSceneManager.activeSceneChangedInEditMode += OnSceneChanged;
            Undo.undoRedoPerformed += Rebuild;
        }

        private void OnDisable()
        {
            EditorSceneManager.activeSceneChangedInEditMode -= OnSceneChanged;
            Undo.undoRedoPerformed -= Rebuild;
        }

        // The user changed something in another window.
        private void OnFocus()
        {
            Rebuild();
        }

        private void CreateGUI()
        {
            _summary = new VisualElement();
            _summary.style.flexShrink = 0f;
            _summary.style.marginLeft = _summary.style.marginRight = _summary.style.marginTop = 8f;
            _items = new ScrollView();
            _items.style.flexGrow = 1f;
            _items.style.marginLeft = _items.style.marginRight = 8f;
            rootVisualElement.Add(_summary);
            rootVisualElement.Add(_items);
            Rebuild();
        }
        #endregion

        private void OnSceneChanged(Scene previous, Scene next)
        {
            Rebuild();
        }

        private void Rebuild()
        {
            if (_items == null) return;

            var target = new LoogaSetupTarget();
            List<(LoogaSetupItem Item, LoogaSetupStatus Status)> rows = LoogaSetup.Items.Select(item => (item, item.Check(target))).ToList();
            _summary.Clear();
            _summary.Add(CreateSummary(rows));
            _items.Clear();
            foreach (IGrouping<LoogaSetupSection, (LoogaSetupItem Item, LoogaSetupStatus Status)> section in rows.GroupBy(row => row.Item.Section))
            {
                _items.Add(CreateHeader(section.Key, section.Count(row => row.Status.State == LoogaSetupState.Missing)));
                foreach ((LoogaSetupItem item, LoogaSetupStatus status) in section) _items.Add(CreateRow(item, status));
            }
        }

        #region Layout
        private VisualElement CreateSummary(List<(LoogaSetupItem Item, LoogaSetupStatus Status)> rows)
        {
            int missing = rows.Count(row => row.Status.State == LoogaSetupState.Missing);
            bool restart = rows.Any(row => row.Status.State == LoogaSetupState.Restart);
            int choices = rows.Count(row => row.Status.State == LoogaSetupState.Choice);
            var area = new VisualElement();
            var title = new Label(missing > 0 ? $"{missing} of {rows.Count} are not set up" :
                restart ? "Restart the editor to continue" : "Everything is set up");
            title.style.fontSize = 14f;
            title.style.unityFontStyleAndWeight = FontStyle.Bold;
            area.Add(title);
            area.Add(CreateNote(!LoogaSetup.CanDraw
                ? "Looga needs Direct3D 12. First set up the project and restart. Then set up the renderer and the scene."
                : choices > 0
                ? "Set Up All keeps your own choices. Lines with a circle change only with their own button."
                : "Set Up All changes only what is missing. It keeps the settings that you made."));

            var buttons = new VisualElement();
            buttons.style.flexDirection = FlexDirection.Row;
            if (missing == 0 && restart)
            {
                buttons.Add(new Button(RestartEditor) { text = "Restart" });
            }
            else
            {
                var all = new Button(() => ApplyAll()) { text = LoogaSetup.CanDraw ? "Set Up All..." : "Set Up Project..." };
                all.SetEnabled(missing > 0);
                buttons.Add(all);
            }
            buttons.Add(new Button(() => EditorApplication.ExecuteMenuItem(GraphicsOptionsMenu))
            {
                text = "Graphics Options", tooltip = "The quality levels and the settings for players."
            });
            area.Add(buttons);
            return area;
        }

        private VisualElement CreateHeader(LoogaSetupSection section, int missing)
        {
            var header = new VisualElement();
            header.style.flexDirection = FlexDirection.Row;
            header.style.justifyContent = Justify.SpaceBetween;
            header.style.alignItems = Align.Center;
            header.style.marginTop = 10f;
            header.style.minHeight = 22f;
            header.style.borderBottomWidth = 1f;
            header.style.borderBottomColor = new Color(0.5f, 0.5f, 0.5f, 0.4f);
            string scene = SceneManager.GetActiveScene().name;
            var name = new Label(section == LoogaSetupSection.Scene
                ? $"{Headings[section]}: {(string.IsNullOrEmpty(scene) ? "Untitled" : scene)}" : Headings[section]);
            name.style.unityFontStyleAndWeight = FontStyle.Bold;
            header.Add(name);
            if (missing > 0) header.Add(new Button(() => ApplyAll(section)) { text = $"Set Up {Headings[section]}..." });
            return header;
        }

        private VisualElement CreateRow(LoogaSetupItem item, LoogaSetupStatus status)
        {
            var row = new VisualElement { tooltip = item.Action + "." };
            row.style.flexDirection = FlexDirection.Row;
            row.style.alignItems = Align.Center;
            row.style.marginTop = 3f;
            row.style.marginBottom = 3f;

            var icon = new Image { image = EditorGUIUtility.IconContent(GetIcon(status.State)).image };
            icon.style.width = icon.style.height = IconSize;
            icon.style.flexShrink = 0f;
            icon.style.marginRight = 6f;
            row.Add(icon);

            var text = new VisualElement();
            text.style.flexGrow = 1f;
            text.style.flexShrink = 1f;
            text.style.flexBasis = 0f;
            text.Add(new Label(item.Name));
            Label note = CreateNote(status.Message);
            note.style.marginTop = note.style.marginBottom = 0f;
            text.Add(note);
            row.Add(text);

            Button button = CreateButton(item, status.State);
            if (button == null) return row;

            button.style.flexShrink = 0f;
            row.Add(button);
            return row;
        }

        private Button CreateButton(LoogaSetupItem item, LoogaSetupState state)
        {
            return state switch
            {
                LoogaSetupState.Missing => new Button(() => Apply(item)) { text = "Set Up", tooltip = item.Action + "." },
                LoogaSetupState.Choice => new Button(() => Apply(item)) { text = item.ChoiceButton, tooltip = item.Action + "." },
                LoogaSetupState.Restart => new Button(RestartEditor) { text = "Restart" },
                _ => null
            };
        }

        private static string GetIcon(LoogaSetupState state)
        {
            return state switch
            {
                LoogaSetupState.Done => "TestPassed",
                LoogaSetupState.Missing or LoogaSetupState.Restart => "console.warnicon.sml",
                LoogaSetupState.Choice => "TestNormal",
                _ => "TestIgnored"
            };
        }

        private static Label CreateNote(string text)
        {
            var note = new Label(text);
            note.style.whiteSpace = WhiteSpace.Normal;
            note.style.opacity = 0.6f;
            note.style.marginTop = 2f;
            note.style.marginBottom = 4f;
            return note;
        }
        #endregion

        #region Actions
        private void ApplyAll(params LoogaSetupSection[] sections)
        {
            string list = string.Join("\n", LoogaSetup.FindMissing(sections).Select(item => "- " + item.Action));
            if (!EditorUtility.DisplayDialog("Looga Setup", "This changes:\n\n" + list, "Set Up", "Cancel")) return;

            LoogaSetup.ApplyAll(sections);
            Rebuild();
            AskForRestart();
        }

        private void Apply(LoogaSetupItem item)
        {
            LoogaSetup.Apply(item);
            Rebuild();
            AskForRestart();
        }

        private static void AskForRestart()
        {
            var target = new LoogaSetupTarget();
            if (LoogaSetup.Items.All(item => item.Check(target).State != LoogaSetupState.Restart)) return;

            LoogaSetup.ShowAfterRestart();
            if (EditorUtility.DisplayDialog("Looga Setup", "The editor must restart to use Direct3D 12. After it, this window opens again for " +
                "the renderer and the scene.", "Restart", "Later")) RestartEditor();
        }

        private static void RestartEditor()
        {
            if (!EditorSceneManager.SaveCurrentModifiedScenesIfUserWantsTo()) return;

            LoogaSetup.ShowAfterRestart();
            AssetDatabase.SaveAssets();
            EditorApplication.OpenProject(System.IO.Directory.GetCurrentDirectory());
        }
        #endregion
    }
}
