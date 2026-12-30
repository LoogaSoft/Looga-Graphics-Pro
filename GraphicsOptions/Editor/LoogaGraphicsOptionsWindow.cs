using System;
using System.Collections.Generic;
using System.Linq;
using UnityEditor;
using UnityEditor.UIElements;
using UnityEngine;
using UnityEngine.Rendering;
using UnityEngine.UIElements;

namespace LoogaSoft.GraphicsOptions.Editor
{
    /// <summary>
    /// Shows the graphics settings as a game options menu: an overall quality, the settings for players below their headings, and the GPU
    /// time of the Game view before and after a change. The developer options are last. A second tab shows the quality table. The choices
    /// are temporary and change no project settings.
    /// </summary>
    internal sealed class LoogaGraphicsOptionsWindow : EditorWindow
    {
        private const string CustomChoice = "Custom";
        private const string ChangedMark = " *";
        private const string MeasureAfterChangeKey = "LoogaSoft.GraphicsOptions.MeasureAfterChange";
        private const string DeveloperKey = "LoogaSoft.GraphicsOptions.Developer";

        private readonly GameViewGpuTimer _timer = new();
        private TabView _tabs;
        private Tab _tableTab;
        private bool _openTable;
        private VisualElement _overall;
        private VisualElement _playerOptions;
        private VisualElement _developerOptions;
        private VisualElement _table;
        private UnityEditor.Editor _tableEditor;
        private string _developerFilter = string.Empty;
        private Label _gpuTime;
        private Label _gpuTimeDetail;
        private Button _measure;

        [MenuItem("Window/LoogaSoft/Graphics Options")]
        private static void Open()
        {
            var window = GetWindow<LoogaGraphicsOptionsWindow>();
            window.Show();
        }

        /// <summary>Opens the window at the quality table, the place of the settings that the editor locks in other inspectors.</summary>
        internal static void OpenQualityTable()
        {
            var window = GetWindow<LoogaGraphicsOptionsWindow>();
            window.Show();
            window._openTable = true;
            window.ShowTable();
        }

        // A new window goes to the tab of the last time before its first layout, so the table opens after it.
        private void ShowTable()
        {
            if (!_openTable || _tabs == null || float.IsNaN(_tabs.layout.width)) return;

            _openTable = false;
            _tabs.activeTab = _tableTab;
        }

        #region Built-in
        private void OnEnable()
        {
            titleContent = new GUIContent("Graphics Options", EditorGUIUtility.IconContent("d_SettingsIcon").image);
            minSize = new Vector2(290f, 180f);
            LoogaGraphicsOptions.Changed += OnOptionsChanged;
            _timer.Changed += UpdateGpuTime;
            // The pipeline starts DLSS, so the upscalers of this computer are only known then.
            RenderPipelineManager.activeRenderPipelineCreated += Rebuild;
        }

        private void OnDisable()
        {
            LoogaGraphicsOptions.Changed -= OnOptionsChanged;
            _timer.Changed -= UpdateGpuTime;
            RenderPipelineManager.activeRenderPipelineCreated -= Rebuild;
            _timer.Dispose();
            DestroyImmediate(_tableEditor);
        }

        private void CreateGUI()
        {
            _tabs = new TabView { viewDataKey = "LoogaSoft.GraphicsOptions.Tabs" };
            Fill(_tabs);
            Fill(_tabs.contentContainer);
            _tabs.Add(CreateTab("Settings", CreateSettings()));
            _table = new ScrollView();
            _tableTab = CreateTab("Quality Table", _table);
            _tabs.Add(_tableTab);
            _tabs.RegisterCallback<GeometryChangedEvent>(_ => ShowTable());
            rootVisualElement.Add(_tabs);
            RebuildTable();
            Rebuild();
            UpdateGpuTime();
        }
        #endregion

        #region Layout
        private static Tab CreateTab(string name, VisualElement content)
        {
            var tab = new Tab(name) { viewDataKey = name };
            Fill(tab);
            Fill(tab.contentContainer);
            Fill(content);
            content.style.marginLeft = 8f;
            content.style.marginRight = 8f;
            content.style.marginTop = 8f;
            tab.Add(content);
            return tab;
        }

        // Takes the free height, so only the list inside scrolls.
        private static void Fill(VisualElement element)
        {
            element.style.flexGrow = 1f;
            element.style.flexShrink = 1f;
            element.style.flexBasis = 0f;
            element.style.minHeight = 0f;
        }

        private VisualElement CreateSettings()
        {
            var area = new VisualElement();
            _overall = new VisualElement();
            _overall.style.flexShrink = 0f;
            area.Add(_overall);
            area.Add(CreateNote("* Changed: not the project setting. Changes are temporary and do not go into the project or a build."));

            var list = new ScrollView();
            Fill(list);
            _playerOptions = new VisualElement();
            list.Add(_playerOptions);
            list.Add(CreateDeveloperArea());
            area.Add(list);
            area.Add(CreateMeasurement());
            return area;
        }

        private VisualElement CreateDeveloperArea()
        {
            var foldout = new Foldout { text = "Developer", value = SessionState.GetBool(DeveloperKey, false) };
            foldout.style.marginTop = 16f;
            foldout.RegisterValueChangedCallback(change => SessionState.SetBool(DeveloperKey, change.newValue));
            foldout.Add(CreateNote("For tuning and comparisons. Players do not see these."));
            var search = new ToolbarSearchField { value = _developerFilter };
            search.style.width = StyleKeyword.Auto;
            search.RegisterValueChangedCallback(change =>
            {
                _developerFilter = change.newValue;
                RebuildDeveloperOptions();
            });
            foldout.Add(search);
            _developerOptions = new VisualElement();
            foldout.Add(_developerOptions);
            return foldout;
        }

        private VisualElement CreateMeasurement()
        {
            var area = new VisualElement();
            area.style.flexShrink = 0f;
            area.style.marginTop = 6f;
            area.style.marginBottom = 8f;
            _gpuTime = new Label();
            _gpuTime.style.fontSize = 14f;
            _gpuTime.style.unityFontStyleAndWeight = FontStyle.Bold;
            _gpuTimeDetail = CreateNote(string.Empty);
            var automatic = new Toggle
            {
                text = "Measure after each change",
                value = EditorPrefs.GetBool(MeasureAfterChangeKey, true),
                tooltip = "Renders the Game view for a short time after each change."
            };
            automatic.RegisterValueChangedCallback(change => EditorPrefs.SetBool(MeasureAfterChangeKey, change.newValue));
            var buttons = new VisualElement();
            buttons.style.flexDirection = FlexDirection.Row;
            _measure = new Button(_timer.Start) { text = "Measure Game View" };
            buttons.Add(_measure);
            buttons.Add(new Button(LoogaGraphicsOptions.UseProjectSettings)
            {
                text = "Reset All", tooltip = "Back to the project settings, also for the developer options."
            });
            area.Add(_gpuTime);
            area.Add(_gpuTimeDetail);
            area.Add(automatic);
            area.Add(buttons);
            return area;
        }

        private static Label CreateNote(string text)
        {
            var note = new Label(text);
            note.style.whiteSpace = WhiteSpace.Normal;
            note.style.opacity = 0.6f;
            note.style.marginTop = 2f;
            note.style.marginBottom = 4f;
            note.style.flexShrink = 0f;
            return note;
        }

        private static Label CreateHeader(string text, string tooltip = null)
        {
            var header = new Label(text) { tooltip = tooltip };
            header.style.unityFontStyleAndWeight = FontStyle.Bold;
            header.style.marginTop = 10f;
            header.style.marginBottom = 2f;
            header.style.paddingBottom = 2f;
            header.style.borderBottomWidth = 1f;
            header.style.borderBottomColor = new Color(0.5f, 0.5f, 0.5f, 0.4f);
            return header;
        }
        #endregion

        private void OnOptionsChanged()
        {
            Rebuild();
            if (_measure != null && EditorPrefs.GetBool(MeasureAfterChangeKey, true))
            {
                _timer.Start();
            }
        }

        private void Rebuild()
        {
            if (_playerOptions == null) return;

            _overall.Clear();
            _overall.Add(CreateOverallRow());
            _playerOptions.Clear();
            foreach (LoogaQualityGroup group in LoogaGraphicsOptions.Groups)
            {
                List<VisualElement> rows = LoogaGraphicsOptions.GetPlayerOptions(group).Select(CreateOptionRow).ToList();
                if (LoogaGraphicsOptions.ShowsLevel(group)) rows.Insert(0, CreateGroupRow(group));
                AddSection(_playerOptions, CreateHeader(group.Name, group.Description), rows);
            }
            foreach (IGrouping<string, LoogaGraphicsOption> category in LoogaGraphicsOptions.GetOtherPlayerOptions().GroupBy(option => option.Category))
            {
                AddSection(_playerOptions, CreateHeader(category.Key), category.Select(CreateOptionRow).ToList());
            }
            RebuildDeveloperOptions();
        }

        private static void AddSection(VisualElement parent, VisualElement header, List<VisualElement> rows)
        {
            if (rows.Count == 0) return;

            parent.Add(header);
            rows.ForEach(parent.Add);
        }

        private void RebuildDeveloperOptions()
        {
            _developerOptions.Clear();
            AddDeveloperPart("Picture", "These change how the picture looks.", false);
            AddDeveloperPart("Speed Only", "These change the speed or the memory. The picture is the same.", true);
            if (_developerOptions.childCount == 0) _developerOptions.Add(CreateNote("No setting has this name."));
        }

        private void AddDeveloperPart(string name, string note, bool keepsPicture)
        {
            List<IGrouping<string, LoogaGraphicsOption>> topics = LoogaGraphicsOptions.Options
                .Where(option => !option.IsForPlayers && option.KeepsPicture == keepsPicture && MatchesFilter(option))
                .GroupBy(option => option.Category).OrderBy(topic => topic.Key).ToList();
            if (topics.Count == 0) return;

            var title = new Label(name);
            title.style.fontSize = 14f;
            title.style.unityFontStyleAndWeight = FontStyle.Bold;
            title.style.marginTop = 14f;
            _developerOptions.Add(title);
            _developerOptions.Add(CreateNote(note));
            foreach (IGrouping<string, LoogaGraphicsOption> topic in topics)
            {
                AddSection(_developerOptions, CreateHeader(topic.Key), topic.Select(CreateOptionRow).ToList());
            }
        }

        private bool MatchesFilter(LoogaGraphicsOption option)
        {
            string filter = _developerFilter.Trim();
            return option.Name.Contains(filter, StringComparison.OrdinalIgnoreCase) || option.Category.Contains(filter, StringComparison.OrdinalIgnoreCase);
        }

        #region Rows
        private static VisualElement CreateOverallRow()
        {
            LoogaQualityLevel? shown = LoogaGraphicsOptions.TryGetOverallQuality(out LoogaQualityLevel level) ? level : null;
            LoogaQualityLevel? project = LoogaGraphicsOptions.TryGetProjectQuality(out level) ? level : null;
            DropdownField row = CreateQualityRow("Overall Quality", "Sets all settings with a quality. Choices without one stay, for example the upscaler " +
                "and the developer options.", (LoogaQualityLevel[])Enum.GetValues(typeof(LoogaQualityLevel)), shown, project,
                LoogaGraphicsOptions.Options.Any(option => option.Group != null && option.IsAvailable && option.IsChanged),
                LoogaGraphicsOptions.SetOverallQuality);
            row.labelElement.style.unityFontStyleAndWeight = FontStyle.Bold;
            return row;
        }

        private static VisualElement CreateGroupRow(LoogaQualityGroup group)
        {
            LoogaQualityLevel? shown = LoogaGraphicsOptions.TryFindQuality(group, option => option.ShownLevel, out LoogaQualityLevel level)
                ? group.GetNearest(level) : null;
            LoogaQualityLevel? project = LoogaGraphicsOptions.TryFindQuality(group, option => option.ProjectSettingLevel, out level)
                ? group.GetNearest(level) : null;
            return CreateQualityRow(group.Name + " Quality", group.Description, group.Levels, shown, project,
                LoogaGraphicsOptions.Options.Any(option => option.Group == group && option.IsAvailable && option.IsChanged),
                quality => LoogaGraphicsOptions.SetQuality(group, quality));
        }

        // No level: the settings are not the same as one quality.
        private static DropdownField CreateQualityRow(string name, string tooltip, IReadOnlyList<LoogaQualityLevel> levels, LoogaQualityLevel? shown,
            LoogaQualityLevel? project, bool isChanged, Action<LoogaQualityLevel?> apply)
        {
            List<string> choices = levels.Select(level => level.ToString()).ToList();
            if (shown == null || project == null) choices.Add(CustomChoice);
            string projectChoice = project?.ToString() ?? CustomChoice;
            return CreateRow(name, tooltip, choices, shown?.ToString() ?? CustomChoice, projectChoice, isChanged, choice =>
            {
                if (choice == projectChoice) apply(null);
                else if (Enum.TryParse(choice, out LoogaQualityLevel level)) apply(level);
            });
        }

        private static VisualElement CreateOptionRow(LoogaGraphicsOption option)
        {
            int shown = option.ShownLevel;
            int project = option.ProjectSettingLevel;
            List<string> choices = Enumerable.Range(0, option.Levels.Count)
                .Where(level => level == shown || level == project || option.IsLevelAvailable(level)).Select(level => option.Levels[level]).ToList();
            DropdownField row = CreateRow(option.Name, option.Tooltip, choices, option.Levels[shown], option.Levels[project], option.IsChanged,
                choice => LoogaGraphicsOptions.ChooseLevel(option, option.FindLevel(choice)));
            if (!option.IsAvailable)
            {
                row.tooltip = "This graphics card does not support this setting.\n" + option.Tooltip;
                row.SetEnabled(false);
            }
            return row;
        }

        private static DropdownField CreateRow(string name, string tooltip, List<string> choices, string shown, string project, bool isChanged,
            Action<string> choose)
        {
            var row = new DropdownField(name, choices, choices.IndexOf(shown), choice => isChanged ? choice + ChangedMark : choice,
                choice => choice == project ? choice + "  (project setting)" : choice) { tooltip = tooltip };
            row.style.marginTop = 3f;
            // Half of the width for all names, so the dropdowns are in one line.
            row.labelElement.style.width = Length.Percent(50f);
            row.labelElement.style.minWidth = 0f;
            row.labelElement.style.overflow = Overflow.Hidden;
            row.labelElement.style.textOverflow = TextOverflow.Ellipsis;
            row.RegisterValueChangedCallback(change => choose(change.newValue));
            return row;
        }
        #endregion

        private void RebuildTable()
        {
            _table.Clear();
            DestroyImmediate(_tableEditor);
            LoogaQualityTable table = LoogaGraphicsOptions.Table;
            if (table == null)
            {
                _table.Add(CreateNote("This project has no quality table, so the quality levels are those of the packages. Make a table to change them."));
                _table.Add(new Button(() =>
                {
                    LoogaQualityTableEditor.CreateTable();
                    RebuildTable();
                }) { text = "Create Quality Table" });
                return;
            }
            _tableEditor = UnityEditor.Editor.CreateEditor(table);
            _table.Add(new IMGUIContainer(DrawTable));
        }

        private void DrawTable()
        {
            if (_tableEditor != null && _tableEditor.target != null)
            {
                _tableEditor.OnInspectorGUI();
                return;
            }
            // The asset was deleted.
            rootVisualElement.schedule.Execute(RebuildTable);
        }

        private void UpdateGpuTime()
        {
            if (_gpuTime == null) return;

            _measure.SetEnabled(!_timer.IsRunning);
            if (_timer.IsRunning)
            {
                _gpuTime.text = "Measuring...";
                return;
            }

            bool hasTime = _timer.Milliseconds > 0.0;
            _gpuTime.text = hasTime ? $"GPU {_timer.Milliseconds:F1} ms ({1000.0 / _timer.Milliseconds:F0} fps)" : "GPU time not measured";
            string change = hasTime && _timer.PreviousMilliseconds > 0.0 ?
                $"Before: {_timer.PreviousMilliseconds:F1} ms ({_timer.Milliseconds - _timer.PreviousMilliseconds:+0.0;-0.0;0.0} ms). " :
                string.Empty;
            _gpuTimeDetail.text = _timer.Problem.Length > 0 ? _timer.Problem :
                hasTime ? change + "Game view at " + _timer.CameraDescription + ". Use it to compare; a build is faster." :
                "Measure the Game view to compare choices.";
        }
    }
}
