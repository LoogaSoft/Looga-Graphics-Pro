using System;
using System.Collections.Generic;
using System.Linq;
using UnityEngine;
using UnityEngine.Rendering;
using UnityEngine.Rendering.Universal;

namespace LoogaSoft.GraphicsOptions
{
    /// <summary>
    /// The graphics settings of the game. A menu shows an overall quality and the <see cref="Groups"/>. Below each group it shows the options
    /// that players set themselves (<see cref="GetPlayerOptions"/>), then the <see cref="GetOtherPlayerOptions"/>. Packages and the project register the options, so a menu needs no change
    /// for a new option.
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

        /// <summary>
        /// The options that a menu shows below the heading of a group, for example the upscaler and its mode. An option that this computer
        /// cannot use is not in the list.
        /// </summary>
        public static IEnumerable<LoogaGraphicsOption> GetPlayerOptions(LoogaQualityGroup group)
        {
            foreach (LoogaGraphicsOption option in s_options)
            {
                if (option.IsForPlayers && option.Category == group.Name && option.IsAvailable) yield return option;
            }
        }

        /// <summary>The options for players that belong to no group, for example the input delay. A menu shows them after the groups.</summary>
        public static IEnumerable<LoogaGraphicsOption> GetOtherPlayerOptions()
        {
            foreach (LoogaGraphicsOption option in s_options)
            {
                if (option.IsForPlayers && option.IsAvailable && !LoogaQualityGroup.All.Any(group => group.Name == option.Category)) yield return option;
            }
        }

        /// <summary>False when players set all options of the group themselves. A menu then shows only these options, not the level of the group.</summary>
        public static bool ShowsLevel(LoogaQualityGroup group)
        {
            return s_options.Exists(option => option.Group == group && !option.IsForPlayers);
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
            // The player can have a level for the group before a later package registers its options. Else the start quality applies.
            if (option.Group != null) option.Refresh(Table);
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
        /// (<see cref="LoogaQualityGroup.GetNearest"/>). Null: the project settings. The options of the group for players follow it again.
        /// </summary>
        public static void SetQuality(LoogaQualityGroup group, LoogaQualityLevel? level)
        {
            if (level != null) level = group.GetNearest(level.Value);
            if (group.Level == level && !s_options.Exists(option => IsChosen(option, group))) return;

            ApplyQuality(group, level);
            Refresh();
        }

        /// <summary>
        /// Sets all groups to a level, or to the nearest one that they offer. Null: the project settings. A choice without quality, for example
        /// the upscaler, stays.
        /// </summary>
        public static void SetOverallQuality(LoogaQualityLevel? level)
        {
            foreach (LoogaQualityGroup group in LoogaQualityGroup.All)
            {
                ApplyQuality(group, level != null ? group.GetNearest(level.Value) : null);
            }
            Refresh();
        }

        private static void ApplyQuality(LoogaQualityGroup group, LoogaQualityLevel? level)
        {
            group.Level = level;
            foreach (LoogaGraphicsOption option in s_options)
            {
                if (IsChosen(option, group)) option.SetLevel(LoogaGraphicsOption.ProjectLevel);
            }
        }

        // True when the player gave the option a level of its own.
        private static bool IsChosen(LoogaGraphicsOption option, LoogaQualityGroup group)
        {
            return option.Group == group && option.IsForPlayers && option.Level != LoogaGraphicsOption.ProjectLevel;
        }

        /// <summary>
        /// The overall quality whose levels all apply now, also when they come from the project settings. False: "Custom".
        /// </summary>
        public static bool TryGetOverallQuality(out LoogaQualityLevel level)
        {
            return TryFindQuality(null, option => option.ShownLevel, out level);
        }

        /// <summary>The overall quality that is the same as the project settings. False: no quality is the same.</summary>
        public static bool TryGetProjectQuality(out LoogaQualityLevel level)
        {
            return TryFindQuality(null, option => option.ProjectSettingLevel, out level);
        }

        // The best quality whose levels are the same as the given levels. Null: for all groups.
        internal static bool TryFindQuality(LoogaQualityGroup group, Func<LoogaGraphicsOption, int> getLevel, out LoogaQualityLevel level)
        {
            LoogaQualityTable table = Table;
            List<LoogaGraphicsOption> options = s_options.FindAll(option => option.IsAvailable && option.Group != null &&
                (group == null || option.Group == group));
            for (level = LoogaQualityLevel.Ultra; level >= LoogaQualityLevel.Low; level--)
            {
                LoogaQualityLevel quality = level;
                if (options.TrueForAll(option => getLevel(option) == option.GetLevel(table, option.Group.GetNearest(quality)))) return options.Count > 0;
            }
            level = default;
            return false;
        }

        /// <summary>Applies the levels again, for example after a change of the quality table.</summary>
        public static void Refresh()
        {
            ApplyLevels();
            Changed?.Invoke();
        }

        // Applies the levels that do not apply yet.
        internal static void ApplyLevels()
        {
            LoogaQualityTable table = Table;
            foreach (LoogaGraphicsOption option in s_options)
            {
                option.Refresh(table);
            }
        }
        #endregion

        #region Options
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

        /// <summary>
        /// Sets the level that a person chose in a menu. The level that applies anyway, from the group or the project setting, removes the override.
        /// </summary>
        public static void ChooseLevel(LoogaGraphicsOption option, int level)
        {
            SetLevel(option, level == option.GetFollowedLevel(Table) ? LoogaGraphicsOption.ProjectLevel : level);
        }

        /// <summary>The renderer feature of the active render pipeline, or null. It holds the project setting of some options.</summary>
        public static T FindRendererFeature<T>() where T : ScriptableRendererFeature
        {
            if (GraphicsSettings.currentRenderPipeline is not UniversalRenderPipelineAsset pipeline) return null;

            foreach (ScriptableRendererData renderer in pipeline.rendererDataList)
            {
                if (renderer == null) continue;

                foreach (ScriptableRendererFeature feature in renderer.rendererFeatures)
                {
                    if (feature is T { isActive: true } found) return found;
                }
            }
            return null;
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
        /// <summary>Saves the level of each group and of each option for players. A menu calls it when the player confirms.</summary>
        public static void SaveChoices()
        {
            var choices = new List<string>();
            foreach (LoogaQualityGroup group in LoogaQualityGroup.All)
            {
                if (group.Level != null) choices.Add(group.Id + "=" + group.Level);
            }
            foreach (LoogaGraphicsOption option in s_options)
            {
                if (option.IsForPlayers && option.Level != LoogaGraphicsOption.ProjectLevel) choices.Add(option.Id + "=" + option.Levels[option.Level]);
            }
            PlayerPrefs.SetString(SavedChoicesKey, string.Join(";", choices));
            PlayerPrefs.Save();
        }

        /// <summary>
        /// Applies the saved levels. A group or an option without a saved level gets the project settings. A build does this at its start.
        /// </summary>
        public static void LoadChoices()
        {
            string[] choices = PlayerPrefs.GetString(SavedChoicesKey, string.Empty).Split(';');
            foreach (LoogaQualityGroup group in LoogaQualityGroup.All)
            {
                group.Level = Enum.TryParse(FindChoice(choices, group.Id), out LoogaQualityLevel level) &&
                    Enum.IsDefined(typeof(LoogaQualityLevel), level)
                        ? group.GetNearest(level)
                        : null;
            }
            foreach (LoogaGraphicsOption option in s_options)
            {
                if (option.IsForPlayers) option.SetLevel(option.FindLevel(FindChoice(choices, option.Id)));
            }
            Refresh();
        }

        private static string FindChoice(string[] choices, string id)
        {
            return Array.Find(choices, item => item.StartsWith(id + "=", StringComparison.Ordinal))?.Substring(id.Length + 1);
        }

#if !UNITY_EDITOR
        // The editor keeps the levels of the Graphics Options window. The packages register their options before this.
        [RuntimeInitializeOnLoadMethod(RuntimeInitializeLoadType.BeforeSceneLoad)]
        private static void LoadAtStart()
        {
            if (PlayerPrefs.HasKey(SavedChoicesKey)) LoadChoices();
            // The start quality, if the quality table could not load yet when the options registered.
            else ApplyLevels();
        }
#endif
        #endregion
    }
}
