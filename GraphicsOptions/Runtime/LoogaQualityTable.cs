using System;
using System.Collections.Generic;
using UnityEngine;

namespace LoogaSoft.GraphicsOptions
{
    /// <summary>
    /// The project's own level of an option for each quality level, and the quality at the start of the game. An option without an entry
    /// keeps the levels of its package. The asset is in a Resources folder with the name <see cref="ResourceName"/>; the Graphics Options window makes and edits it.
    /// </summary>
    public sealed class LoogaQualityTable : ScriptableObject
    {
        public const string ResourceName = "Looga Quality Table";

        private static readonly int s_levelCount = Enum.GetValues(typeof(LoogaQualityLevel)).Length;

        // The level names for each LoogaQualityLevel, so a new level in an option does not move the choices. An empty name: the level of the package.
        [Serializable]
        private sealed class Entry
        {
            public string OptionId;
            public string[] Levels = new string[s_levelCount];
        }

        // A name, so a new quality level does not move the choice. Empty: no start quality.
        [SerializeField] private string _startQuality = string.Empty;
        [SerializeField] private List<Entry> _entries = new();

        /// <summary>
        /// The quality of the project before a player chooses one. It is then the only place for these settings: the same settings in the
        /// renderer asset and in the scenes do nothing, and the editor locks them. Null: the renderer asset and the scenes give the settings.
        /// </summary>
        public LoogaQualityLevel? StartQuality
        {
            get => Enum.TryParse(_startQuality, out LoogaQualityLevel level) && Enum.IsDefined(typeof(LoogaQualityLevel), level) ? level : null;
            set => _startQuality = value?.ToString() ?? string.Empty;
        }

        /// <summary>The level of an option for a quality level.</summary>
        public int GetLevel(LoogaGraphicsOption option, LoogaQualityLevel quality)
        {
            int level = FindLevel(option, quality);
            return level >= 0 ? level : option.GetDefaultLevel(quality);
        }

        /// <summary>True when the table replaces the level of the package.</summary>
        public bool Replaces(LoogaGraphicsOption option, LoogaQualityLevel quality)
        {
            return FindLevel(option, quality) >= 0;
        }

        /// <summary>Sets the level of an option for a quality level. The level of the package removes the entry.</summary>
        public void SetLevel(LoogaGraphicsOption option, LoogaQualityLevel quality, int level)
        {
            if (option.Group == null) throw new ArgumentException("A developer option has no quality levels.", nameof(option));
            if (level < 0 || level >= option.Levels.Count) throw new ArgumentOutOfRangeException(nameof(level));

            Entry entry = _entries.Find(item => item.OptionId == option.Id);
            if (entry == null)
            {
                entry = new Entry { OptionId = option.Id };
                _entries.Add(entry);
            }
            if (entry.Levels.Length != s_levelCount)
            {
                Array.Resize(ref entry.Levels, s_levelCount);
            }
            entry.Levels[(int)quality] = level == option.GetDefaultLevel(quality) ? string.Empty : option.Levels[level];
            if (Array.TrueForAll(entry.Levels, string.IsNullOrEmpty)) _entries.Remove(entry);
        }

        private int FindLevel(LoogaGraphicsOption option, LoogaQualityLevel quality)
        {
            Entry entry = _entries.Find(item => item.OptionId == option.Id);
            if (entry == null || (int)quality >= entry.Levels.Length || string.IsNullOrEmpty(entry.Levels[(int)quality])) return -1;

            return option.FindLevel(entry.Levels[(int)quality]);
        }
    }
}
