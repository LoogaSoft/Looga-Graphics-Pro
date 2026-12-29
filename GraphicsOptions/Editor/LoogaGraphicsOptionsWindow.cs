using System;
using System.Collections.Generic;
using System.Linq;
using UnityEditor;
using UnityEngine;
using UnityEngine.UIElements;

namespace LoogaSoft.GraphicsOptions.Editor
{
    /// <summary>
    /// Shows the graphics settings as a game options menu: an overall quality, one level for each group and the GPU time of the Game
    /// view before and after a change. Each group shows its options below it, and the developer options are last. The choices are
    /// temporary and change no project settings.
    /// </summary>
    internal sealed class LoogaGraphicsOptionsWindow : EditorWindow
    {
        private const string ProjectChoice = "Project Setting";
        private const string CustomChoice = "Custom";
        private const string MeasureAfterChangeKey = "LoogaSoft.GraphicsOptions.MeasureAfterChange";
        private const string FoldoutKeyPrefix = "LoogaSoft.GraphicsOptions.Foldout.";
        private const float LabelWidth = 150f;

        private readonly GameViewGpuTimer _timer = new();
        private DropdownField _overall;
        private VisualElement _options;
        private Label _gpuTime;
        private Label _gpuTimeDetail;
        private Button _measure;

        [MenuItem("Window/LoogaSoft/Graphics Options")]
        private static void Open()
        {
            var window = GetWindow<LoogaGraphicsOptionsWindow>();
            window.Show();
        }

        #region Built-in
        private void OnEnable()
        {
            titleContent = new GUIContent("Graphics Options", EditorGUIUtility.IconContent("d_SettingsIcon").image);
            minSize = new Vector2(290f, 180f);
            LoogaGraphicsOptions.Changed += OnOptionsChanged;
            _timer.Changed += UpdateGpuTime;
        }

        private void OnDisable()
        {
            LoogaGraphicsOptions.Changed -= OnOptionsChanged;
            _timer.Changed -= UpdateGpuTime;
            _timer.Dispose();
        }

        private void CreateGUI()
        {
            rootVisualElement.style.paddingLeft = 8f;
            rootVisualElement.style.paddingRight = 8f;
            rootVisualElement.style.paddingTop = 8f;

            _overall = CreateQualityRow("Overall Quality", "Sets the level of all groups, or the nearest level that a group offers. Single options that you changed " +
                "stay as they are.", (LoogaQualityLevel[])Enum.GetValues(typeof(LoogaQualityLevel)),
                LoogaGraphicsOptions.SetOverallQuality);
            _overall.labelElement.style.unityFontStyleAndWeight = FontStyle.Bold;
            rootVisualElement.Add(_overall);

            _options = new ScrollView();
            _options.style.flexGrow = 1f;
            _options.style.marginTop = 6f;
            rootVisualElement.Add(_options);

            rootVisualElement.Add(CreateMeasurement());
            Rebuild();
            UpdateGpuTime();
        }
        #endregion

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
            _measure = new Button(_timer.Start) { text = "Measure Game View" };
            var automatic = new Toggle("Measure after each change")
            {
                value = EditorPrefs.GetBool(MeasureAfterChangeKey, true),
                tooltip = "Renders the Game view for a short time after each change."
            };
            automatic.labelElement.style.minWidth = LabelWidth;
            automatic.RegisterValueChangedCallback(change => EditorPrefs.SetBool(MeasureAfterChangeKey, change.newValue));
            area.Add(_gpuTime);
            area.Add(_gpuTimeDetail);
            area.Add(_measure);
            area.Add(automatic);
            var buttons = new VisualElement();
            buttons.style.flexDirection = FlexDirection.Row;
            buttons.Add(new Button(LoogaQualityTableEditor.OpenTable)
            {
                text = "Edit Quality Table", tooltip = "What each quality level sets."
            });
            buttons.Add(new Button(LoogaGraphicsOptions.UseProjectSettings)
            {
                text = "Reset All", tooltip = "Back to the project settings, also for the developer options."
            });
            area.Add(buttons);
            area.Add(CreateNote("Choices are temporary. They do not change the project settings or a build."));
            return area;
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
            if (_options == null) return;

            _overall.SetValueWithoutNotify(OverallChoice());
            _options.Clear();
            foreach (LoogaQualityGroup group in LoogaGraphicsOptions.Groups)
            {
                if (LoogaGraphicsOptions.ShowsLevel(group))
                {
                    DropdownField row = CreateQualityRow(group.Name, group.Description, group.Levels, level => LoogaGraphicsOptions.SetQuality(group, level));
                    row.SetValueWithoutNotify(group.Level?.ToString() ?? ProjectChoice);
                    row.style.marginTop = 6f;
                    _options.Add(row);
                    _options.Add(CreateFoldout("Details", group.Id,
                        LoogaGraphicsOptions.Options.Where(option => option.Group == group && !option.IsForPlayers)));
                }
                AddPlayerOptions(LoogaGraphicsOptions.GetPlayerOptions(group));
            }
            AddPlayerOptions(LoogaGraphicsOptions.GetOtherPlayerOptions());
            foreach (IGrouping<string, LoogaGraphicsOption> category in LoogaGraphicsOptions.Options
                .Where(option => option.Group == null && !option.IsForPlayers).GroupBy(option => option.Category).OrderBy(category => category.Key))
            {
                Foldout foldout = CreateFoldout(category.Key, category.Key, category);
                foldout.style.marginTop = 10f;
                _options.Add(foldout);
            }
        }

        private void AddPlayerOptions(IEnumerable<LoogaGraphicsOption> options)
        {
            foreach (LoogaGraphicsOption option in options)
            {
                DropdownField row = CreateOptionRow(option);
                row.style.marginTop = 6f;
                _options.Add(row);
            }
        }

        private static DropdownField CreateQualityRow(string name, string tooltip, IEnumerable<LoogaQualityLevel> levels,
            Action<LoogaQualityLevel?> apply)
        {
            List<string> choices = levels.Select(level => level.ToString()).Prepend(ProjectChoice).ToList();
            var row = new DropdownField(name, choices, 0) { tooltip = tooltip };
            row.labelElement.style.minWidth = LabelWidth;
            row.RegisterValueChangedCallback(change =>
                apply(Enum.TryParse(change.newValue, out LoogaQualityLevel level) ? level : null));
            return row;
        }

        private static Foldout CreateFoldout(string name, string id, IEnumerable<LoogaGraphicsOption> options)
        {
            var foldout = new Foldout { text = name, value = SessionState.GetBool(FoldoutKeyPrefix + id, false) };
            foldout.style.marginLeft = 12f;
            foldout.RegisterValueChangedCallback(change =>
            {
                // The rows in the foldout send their changes through it.
                if (change.target == foldout) SessionState.SetBool(FoldoutKeyPrefix + id, change.newValue);
            });
            foreach (LoogaGraphicsOption option in options)
            {
                foldout.Add(CreateOptionRow(option));
            }
            return foldout;
        }

        private static DropdownField CreateOptionRow(LoogaGraphicsOption option)
        {
            string automatic = option.Group == null && option.IsForPlayers ? "Automatic" : option.Group?.Level == null ? ProjectChoice :
                option.Level == LoogaGraphicsOption.ProjectLevel ? $"From Quality ({option.Levels[option.ActiveLevel]})" : "From Quality";
            // The first choice is no override.
            List<int> levels = Enumerable.Range(0, option.Levels.Count).Where(option.IsLevelAvailable).Prepend(LoogaGraphicsOption.ProjectLevel).ToList();
            List<string> choices = levels.ConvertAll(level => level == LoogaGraphicsOption.ProjectLevel ? automatic : option.Levels[level]);
            var row = new DropdownField(option.Name, choices, Math.Max(levels.IndexOf(option.Level), 0)) { tooltip = option.Tooltip };
            row.labelElement.style.minWidth = LabelWidth;
            if (!option.IsAvailable)
            {
                row.SetValueWithoutNotify("Not supported by this graphics card");
                row.SetEnabled(false);
                return row;
            }
            row.RegisterValueChangedCallback(_ => LoogaGraphicsOptions.SetLevel(option, levels[row.index]));
            return row;
        }

        private static string OverallChoice()
        {
            if (LoogaGraphicsOptions.TryGetOverallQuality(out LoogaQualityLevel level)) return level.ToString();

            return LoogaGraphicsOptions.Groups.All(group => group.Level == null) ? ProjectChoice : CustomChoice;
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
