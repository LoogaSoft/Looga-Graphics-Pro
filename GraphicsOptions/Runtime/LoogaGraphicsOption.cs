using System;
using System.Collections.Generic;

namespace LoogaSoft.GraphicsOptions
{
    /// <summary>
    /// One graphics value with named levels. An option of a <see cref="LoogaQualityGroup"/> has a level for each quality level and
    /// follows its group. An option without a group is only for developers. <see cref="Level"/> replaces the group for comparisons.
    /// </summary>
    public sealed class LoogaGraphicsOption
    {
        /// <summary>The level without an override: the group applies, or the project setting.</summary>
        public const int ProjectLevel = -1;

        private readonly Action<int> _apply;
        private readonly int[] _qualityLevels;
        private readonly Func<bool> _isAvailable;
        private Func<int, bool> _isLevelAvailable;
        private int? _projectLevel;
        private Func<int> _findProjectLevel;

        /// <summary>Creates a developer option. It does nothing until it is registered and gets a level.</summary>
        /// <param name="id">A stable name for saved choices.</param>
        /// <param name="category">The heading in the Graphics Options window, for example one of <see cref="LoogaDeveloperTopics"/>.</param>
        /// <param name="name">The name in the window.</param>
        /// <param name="tooltip">What the option changes.</param>
        /// <param name="levels">The level names, from fastest to best.</param>
        /// <param name="apply">Applies a level, or the project setting for <see cref="ProjectLevel"/>.</param>
        /// <param name="isAvailable">False: this computer cannot use the option. Null: every computer can.</param>
        public LoogaGraphicsOption(string id, string category, string name, string tooltip, IReadOnlyList<string> levels,
            Action<int> apply, Func<bool> isAvailable = null)
        {
            if (string.IsNullOrEmpty(id)) throw new ArgumentException("An option needs an id.", nameof(id));
            if (levels == null || levels.Count == 0) throw new ArgumentException("An option needs levels.", nameof(levels));

            Id = id;
            Category = category;
            Name = name;
            Tooltip = tooltip;
            Levels = levels;
            _apply = apply ?? throw new ArgumentNullException(nameof(apply));
            _isAvailable = isAvailable;
        }

        /// <summary>Creates an option of a quality group.</summary>
        /// <param name="id">A stable name for saved choices and the quality table.</param>
        /// <param name="group">The setting of the player that sets this option.</param>
        /// <param name="name">The name in the window.</param>
        /// <param name="tooltip">What the option changes.</param>
        /// <param name="levels">The level names, from fastest to best.</param>
        /// <param name="qualityLevels">The level for each of <see cref="LoogaQualityGroup.Levels"/>. The last one must be the same as the project setting.</param>
        /// <param name="apply">Applies a level, or the project setting for <see cref="ProjectLevel"/>.</param>
        /// <param name="isAvailable">False: this computer cannot use the option. Null: every computer can.</param>
        public LoogaGraphicsOption(string id, LoogaQualityGroup group, string name, string tooltip, IReadOnlyList<string> levels,
            int[] qualityLevels, Action<int> apply, Func<bool> isAvailable = null)
            : this(id, group?.Name, name, tooltip, levels, apply, isAvailable)
        {
            Group = group ?? throw new ArgumentNullException(nameof(group));
            if (qualityLevels == null || qualityLevels.Length != group.Levels.Count)
            {
                throw new ArgumentException("An option of a group needs one level for each level of the group.", nameof(qualityLevels));
            }
            if (Array.Exists(qualityLevels, level => level < 0 || level >= levels.Count))
            {
                throw new ArgumentOutOfRangeException(nameof(qualityLevels));
            }
            _qualityLevels = qualityLevels;
        }

        /// <summary>
        /// Makes this option a setting for players. A menu shows it with its own levels, and <see cref="LoogaGraphicsOptions.SaveChoices"/> saves it.
        /// </summary>
        /// <param name="isLevelAvailable">False: this computer cannot use the level. Null: it can use all levels.</param>
        public LoogaGraphicsOption ForPlayers(Func<int, bool> isLevelAvailable = null)
        {
            IsForPlayers = true;
            _isLevelAvailable = isLevelAvailable;
            return this;
        }

        /// <summary>
        /// Tells which level is the project setting, so a menu can show it. Without this it is the last level, or for an option of a group the
        /// level of the best quality.
        /// </summary>
        public LoogaGraphicsOption WithProjectLevel(int level)
        {
            _projectLevel = level;
            return this;
        }

        /// <inheritdoc cref="WithProjectLevel(int)"/>
        /// <param name="findLevel">Reads the level from the project, for example from a renderer feature.</param>
        public LoogaGraphicsOption WithProjectLevel(Func<int> findLevel)
        {
            _findProjectLevel = findLevel;
            return this;
        }

        /// <summary>Marks a developer option that changes only the speed or the memory. The picture is the same in all levels.</summary>
        public LoogaGraphicsOption WithSamePicture()
        {
            KeepsPicture = true;
            return this;
        }

        public string Id { get; }
        public string Category { get; }
        public string Name { get; }
        public string Tooltip { get; }
        public IReadOnlyList<string> Levels { get; }
        /// <summary>The setting of the player that sets this option, or null: a developer option, or a choice of the player without quality.</summary>
        public LoogaQualityGroup Group { get; }
        /// <summary>
        /// False when this computer cannot use the option, for example without ray tracing hardware. Its levels then change nothing.
        /// </summary>
        public bool IsAvailable => _isAvailable == null || _isAvailable();
        /// <summary>True when a menu shows this option itself (<see cref="ForPlayers"/>).</summary>
        public bool IsForPlayers { get; private set; }
        /// <summary>The level that replaces the group, or <see cref="ProjectLevel"/>.</summary>
        public int Level { get; private set; } = ProjectLevel;
        /// <summary>The level that applies now, or <see cref="ProjectLevel"/>: the project setting.</summary>
        public int ActiveLevel { get; private set; } = ProjectLevel;
        /// <summary>
        /// The level that is the same as the project setting: the level of <see cref="LoogaQualityTable.StartQuality"/>, or without a start
        /// quality the one of <see cref="WithProjectLevel(int)"/>.
        /// </summary>
        public int ProjectSettingLevel => TryGetStartLevel(LoogaGraphicsOptions.Table, out int level) ? level :
            _findProjectLevel?.Invoke() ?? DefaultLevel;
        /// <summary>True when the level without a start quality comes from the project, not from the code.</summary>
        internal bool ReadsProjectLevel => _findProjectLevel != null;
        /// <summary>The level that the code has without a choice.</summary>
        internal int DefaultLevel => _projectLevel ?? (Group != null ? _qualityLevels[_qualityLevels.Length - 1] : Levels.Count - 1);
        /// <summary>The level for a menu: the one that applies now, also when it comes from the project setting.</summary>
        public int ShownLevel => ActiveLevel != ProjectLevel ? ActiveLevel : ProjectSettingLevel;
        /// <summary>True when the level that applies now is not the project setting.</summary>
        public bool IsChanged => ShownLevel != ProjectSettingLevel;
        /// <summary>True for a developer option that changes only the speed or the memory (<see cref="WithSamePicture"/>).</summary>
        public bool KeepsPicture { get; private set; }

        /// <summary>False when this computer cannot use the level. A menu does not show it.</summary>
        public bool IsLevelAvailable(int level)
        {
            return _isLevelAvailable == null || _isLevelAvailable(level);
        }

        /// <summary>The level with the name, or <see cref="ProjectLevel"/>.</summary>
        public int FindLevel(string name)
        {
            for (int level = 0; level < Levels.Count; level++)
            {
                if (Levels[level] == name) return level;
            }
            return ProjectLevel;
        }

        /// <summary>The level that the package gives to a quality level. The quality table can replace it.</summary>
        public int GetDefaultLevel(LoogaQualityLevel quality)
        {
            return _qualityLevels != null ? _qualityLevels[Math.Max(Group.IndexOf(quality), 0)] : ProjectLevel;
        }

        // The level that applies without an override.
        internal int GetFollowedLevel(LoogaQualityTable table)
        {
            return Group?.Level is { } quality ? GetLevel(table, quality) : ProjectSettingLevel;
        }

        internal int GetLevel(LoogaQualityTable table, LoogaQualityLevel quality)
        {
            return table != null ? table.GetLevel(this, quality) : GetDefaultLevel(quality);
        }

        internal bool SetLevel(int level)
        {
            if (level < ProjectLevel || level >= Levels.Count) throw new ArgumentOutOfRangeException(nameof(level));
            if (level == Level) return false;

            Level = level;
            return true;
        }

        // Gives a level to the setting only. The settings check uses it, then applies ActiveLevel again.
        internal void Probe(int level)
        {
            _apply(level);
        }

        // True when the start quality of the table gives the project setting of this option.
        internal bool TryGetStartLevel(LoogaQualityTable table, out int level)
        {
            level = ProjectLevel;
            if (Group == null || table == null || table.StartQuality is not { } start) return false;

            level = GetLevel(table, Group.GetNearest(start));
            return true;
        }

        // The override wins, then the level of the group, then the start quality, then the project setting.
        internal void Refresh(LoogaQualityTable table)
        {
            int level = Level;
            if (level == ProjectLevel && Group?.Level is { } quality)
            {
                level = GetLevel(table, quality);
            }
            // The code already has its default level. An option that reads the project must not read it with a start quality.
            if (level == ProjectLevel && TryGetStartLevel(table, out int start) && (ReadsProjectLevel || start != DefaultLevel))
            {
                level = start;
            }
            if (level == ActiveLevel) return;

            _apply(level);
            ActiveLevel = level;
        }
    }
}
