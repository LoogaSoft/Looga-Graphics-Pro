using System;
using System.Collections.Generic;
using UnityEngine;

namespace LoogaSoft.GraphicsOptions
{
    /// <summary>
    /// The graphics settings of the game. A menu shows the <see cref="Groups"/> and an overall quality. Packages and the project register
    /// the options that the groups set, so a menu needs no change for a new option.
    /// </summary>
    public static class LoogaGraphicsOptions
    {
        private const string SavedChoicesKey = "LoogaSoft.GraphicsQuality";

        private static readonly List<LoogaGraphicsOption> s_options = new();
        private static readonly HashSet<string> s_developerSettings = new();
        private static LoogaQualityTable s_table;

        /// <summary>The registered options in order of registration.</summary>
        public static IReadOnlyList<LoogaGraphicsOption> Options => s_options;

        /// <summary>The settings for players in the order of a menu: the groups that have options.</summary>
        public static IEnumerable<LoogaQualityGroup> Groups
        {
            get
            {
                foreach (LoogaQualityGroup group in LoogaQualityGroup.All)
                {
                    if (s_options.Exists(option => option.Group == group)) yield return group;
                }
            }
        }

        /// <summary>The quality table of the project, or null: the levels of the packages apply.</summary>
        public static LoogaQualityTable Table
        {
            get
            {
                if (s_table == null) s_table = Resources.Load<LoogaQualityTable>(LoogaQualityTable.ResourceName);
                return s_table;
            }
        }

        /// <summary>Raised when an option is registered, or when a group or an option changes its level.</summary>
        public static event Action Changed;

        /// <summary>Adds an option. An option with the same id keeps its place: the second one is ignored.</summary>
        public static void Register(LoogaGraphicsOption option)
        {
            if (option == null) throw new ArgumentNullException(nameof(option));
            if (Find(option.Id) != null) return;

            s_options.Add(option);
            // The player can have a level for the group before a later package registers its options.
            if (option.Group?.Level != null) option.Refresh(Table);
            Changed?.Invoke();
        }

        /// <summary>The option with the id, or null.</summary>
        public static LoogaGraphicsOption Find(string id)
        {
            return s_options.Find(option => option.Id == id);
        }

        #region Quality
        /// <summary>
        /// Sets the level of one group. A level that the group does not offer becomes the nearest one
        /// (<see cref="LoogaQualityGroup.GetNearest"/>). Null: the project settings.
        /// </summary>
        public static void SetQuality(LoogaQualityGroup group, LoogaQualityLevel? level)
        {
            if (level != null) level = group.GetNearest(level.Value);
            if (group.Level == level) return;

            group.Level = level;
            Refresh();
        }

        /// <summary>Sets all groups to a level, or to the nearest one that they offer. Null: the project settings.</summary>
        public static void SetOverallQuality(LoogaQualityLevel? level)
        {
            foreach (LoogaQualityGroup group in LoogaQualityGroup.All)
            {
                group.Level = level != null ? group.GetNearest(level.Value) : null;
            }
            Refresh();
        }

        /// <summary>True when all groups of the menu have the levels of one overall quality. False: "Custom", or the project settings.</summary>
        public static bool TryGetOverallQuality(out LoogaQualityLevel level)
        {
            foreach (LoogaQualityLevel overall in Enum.GetValues(typeof(LoogaQualityLevel)))
            {
                level = overall;
                if (IsOverallQuality(overall)) return true;
            }
            level = default;
            return false;
        }

        private static bool IsOverallQuality(LoogaQualityLevel level)
        {
            foreach (LoogaQualityGroup group in Groups)
            {
                if (group.Level != group.GetNearest(level)) return false;
            }
            return s_options.Exists(option => option.Group != null);
        }

        /// <summary>Applies the levels again, for example after a change of the quality table.</summary>
        public static void Refresh()
        {
            LoogaQualityTable table = Table;
            foreach (LoogaGraphicsOption option in s_options)
            {
                option.Refresh(table);
            }
            Changed?.Invoke();
        }
        #endregion

        #region Developer
        /// <summary>The static settings without an option that are only for developers, as "Type.Property".</summary>
        public static IReadOnlyCollection<string> DeveloperSettings => s_developerSettings;

        /// <summary>
        /// Marks static settings that no option sets as developer settings. The editor warns about a graphics setting that is
        /// neither marked nor set by an option, so no feature stays without quality levels by accident.
        /// </summary>
        /// <param name="settings">The settings, as "Type.Property".</param>
        public static void MarkDeveloperSettings(params string[] settings)
        {
            s_developerSettings.UnionWith(settings);
        }

        /// <summary>Replaces the level of one option, or lets its group set it (<see cref="LoogaGraphicsOption.ProjectLevel"/>).</summary>
        public static void SetLevel(LoogaGraphicsOption option, int level)
        {
            if (!option.SetLevel(level)) return;

            option.Refresh(Table);
            Changed?.Invoke();
        }

        /// <summary>Removes the levels of all groups and options.</summary>
        public static void UseProjectSettings()
        {
            foreach (LoogaGraphicsOption option in s_options)
            {
                option.SetLevel(LoogaGraphicsOption.ProjectLevel);
            }
            SetOverallQuality(null);
        }
        #endregion

        #region Saved Choices
        /// <summary>Saves the level of each group for this player. A menu calls it when the player confirms.</summary>
        public static void SaveChoices()
        {
            var choices = new List<string>();
            foreach (LoogaQualityGroup group in LoogaQualityGroup.All)
            {
                if (group.Level != null) choices.Add(group.Id + "=" + group.Level);
            }
            PlayerPrefs.SetString(SavedChoicesKey, string.Join(";", choices));
            PlayerPrefs.Save();
        }

        /// <summary>
        /// Applies the saved levels. A group without a saved level gets the project settings. A build does this at its start.
        /// </summary>
        public static void LoadChoices()
        {
            string[] choices = PlayerPrefs.GetString(SavedChoicesKey, string.Empty).Split(';');
            foreach (LoogaQualityGroup group in LoogaQualityGroup.All)
            {
                string choice = Array.Find(choices, item => item.StartsWith(group.Id + "=", StringComparison.Ordinal));
                group.Level = choice != null && Enum.TryParse(choice.Substring(group.Id.Length + 1), out LoogaQualityLevel level) &&
                    Enum.IsDefined(typeof(LoogaQualityLevel), level)
                        ? group.GetNearest(level)
                        : null;
            }
            Refresh();
        }

#if !UNITY_EDITOR
        // The editor keeps the levels of the Graphics Options window. The packages register their options before this.
        [RuntimeInitializeOnLoadMethod(RuntimeInitializeLoadType.BeforeSceneLoad)]
        private static void LoadAtStart()
        {
            if (PlayerPrefs.HasKey(SavedChoicesKey)) LoadChoices();
        }
#endif
        #endregion
    }
}
