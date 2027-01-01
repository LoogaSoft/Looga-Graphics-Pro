using System;
using System.Collections.Generic;

namespace LoogaSoft.GraphicsOptions
{
    /// <summary>The quality levels of a group, from fastest to best. A group can offer only some of them.</summary>
    public enum LoogaQualityLevel
    {
        Low,
        Medium,
        High,
        Ultra
    }

    /// <summary>
    /// One quality setting that a player sees, for example Shadows. Its level sets all <see cref="LoogaGraphicsOption"/> of the group,
    /// as the scalability groups of Unreal. Set the level with <see cref="LoogaGraphicsOptions.SetQuality"/>. A group offers only levels
    /// with a clear difference: Low and High, or Low, Medium and High, or all four. Its best level is the look that the project is
    /// made for.
    /// </summary>
    public sealed class LoogaQualityGroup
    {
        private const LoogaQualityLevel Low = LoogaQualityLevel.Low;
        private const LoogaQualityLevel Medium = LoogaQualityLevel.Medium;
        private const LoogaQualityLevel High = LoogaQualityLevel.High;
        private const LoogaQualityLevel Ultra = LoogaQualityLevel.Ultra;

        public static readonly LoogaQualityGroup ViewDistance = new("view-distance", "View Distance",
            "How far away grass, small plants and small objects are visible.", Low, High);
        public static readonly LoogaQualityGroup Shadows = new("shadows", "Shadows",
            "How sharp and soft the sun shadows are, and whether tree shadows move in the wind.", Low, Medium, High);
        public static readonly LoogaQualityGroup Textures = new("textures", "Textures",
            "How sharp the surfaces of objects and plants look. Higher levels need more graphics memory.", Low, Medium, High);
        public static readonly LoogaQualityGroup Foliage = new("foliage", "Foliage",
            "How dense the grass is, and how far away trees move in the wind.", Low, Medium, High, Ultra);
        public static readonly LoogaQualityGroup Terrain = new("terrain", "Terrain",
            "Whether the stones and holes of the ground near the player have a real shape.", Low, High);
        public static readonly LoogaQualityGroup Upscaling = new("upscaling", "Upscaling",
            "Whether the game draws fewer pixels and makes the full picture from several frames. This is much faster and a little softer. " +
            "Players choose the upscaler and its mode.",
            Low, High);
        public static readonly LoogaQualityGroup AntiAliasing = new("anti-aliasing", "Anti-Aliasing",
            "How smooth and calm edges look.", Low, Medium, High, Ultra);
        public static readonly LoogaQualityGroup GlobalIllumination = new("global-illumination", "Global Illumination",
            "Whether light bounces into shaded places, and whether glowing things light what is around them.", Low, High);
        public static readonly LoogaQualityGroup Reflections = new("reflections", "Reflections",
            "Whether water and smooth surfaces show the trees, rocks and buildings around them, or only the sky.", Low, High);
        public static readonly LoogaQualityGroup Effects = new("effects", "Effects",
            "How detailed clouds, fog and particles are.", Low, High);
        public static readonly LoogaQualityGroup PostProcessing = new("post-processing", "Post Processing",
            "Soft shadows in corners and under leaves, and rays of light around trees in front of the sun.", Low, High);

        private static readonly LoogaQualityGroup[] s_all =
        {
            ViewDistance, Shadows, Textures, Foliage, Terrain, Upscaling, AntiAliasing, GlobalIllumination, Reflections,
            Effects, PostProcessing
        };

        private LoogaQualityGroup(string id, string name, string description, params LoogaQualityLevel[] levels)
        {
            Id = id;
            Name = name;
            Description = description;
            Levels = levels;
        }

        /// <summary>All groups in the order of a menu, also groups without options. A menu shows <see cref="LoogaGraphicsOptions.Groups"/>.</summary>
        public static IReadOnlyList<LoogaQualityGroup> All => s_all;

        /// <summary>A stable name for saved choices.</summary>
        public string Id { get; }
        /// <summary>The name in a menu.</summary>
        public string Name { get; }
        /// <summary>One sentence for players.</summary>
        public string Description { get; }
        /// <summary>The levels that the group offers, from fastest to best.</summary>
        public IReadOnlyList<LoogaQualityLevel> Levels { get; }
        /// <summary>The chosen level, or null: the project settings apply.</summary>
        public LoogaQualityLevel? Level { get; internal set; }

        /// <summary>The best offered level that is not above the given one, or the lowest offered level.</summary>
        public LoogaQualityLevel GetNearest(LoogaQualityLevel level)
        {
            return Levels[Math.Max(IndexOf(level), 0)];
        }

        // The place of the best offered level that is not above the given one, or -1.
        internal int IndexOf(LoogaQualityLevel level)
        {
            int index = -1;
            while (index + 1 < Levels.Count && Levels[index + 1] <= level) index++;
            return index;
        }
    }
}
