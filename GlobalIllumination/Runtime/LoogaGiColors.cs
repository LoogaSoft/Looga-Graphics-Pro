using System;
using UnityEngine;

namespace LoogaSoft.GlobalIllumination
{
    /// <summary>
    /// Colors for the global illumination from other systems. The rays read one color for each triangle. Without a provider
    /// a material gives its mean base map color, and a terrain the mean colors of its layers.
    /// </summary>
    public static class LoogaGiColors
    {
        /// <summary>The ground colors of one terrain, in rows from its minimum corner (x first).</summary>
        public sealed class Ground
        {
            public int Width;
            public int Height;
            /// <summary>Linear albedo. Null until the provider has the colors, which can be some frames later.</summary>
            public Color[] Albedo;
        }

        /// <summary>
        /// Gives the mean linear albedo of a material, or null for the default. For materials with their colors in texture
        /// arrays or in the terrain layers.
        /// </summary>
        public static Func<Material, Color?> MaterialColor { get; set; }

        /// <summary>Gives the ground colors of a terrain, or null for the default.</summary>
        public static Func<Terrain, Ground> GroundColors { get; set; }
    }
}
