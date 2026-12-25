using System;
using UnityEngine;

namespace LoogaSoft.Atmosphere
{
    /// <summary>
    /// The volumetric cloud values that are the same at every time of day: where the clouds are and how they move. A wind
    /// that changes over the day would make the clouds jump, because their place follows from wind x time.
    /// </summary>
    [Serializable]
    public sealed class LoogaSkyCloudField
    {
        [Tooltip("A different seed gives other clouds.")]
        public int seed = 1;

        [Tooltip("Width of the cloud pattern in km. It repeats after this distance. Larger = larger clouds and wider gaps.")]
        [Range(5f, 100f)]
        public float patternSizeKm = 22f;

        [Tooltip("Compass direction that the clouds move to, in degrees. 0 = north (+Z), 90 = east (+X).")]
        [Range(0f, 360f)]
        public float windDirection = 60f;

        [Tooltip("Speed of the clouds in m/s.")]
        [Range(0f, 100f)]
        public float windSpeed = 12f;

        [Tooltip("Radius of the trunk of a storm cloud with a flat top, in km. 0 = no storm cloud.")]
        [Range(0f, 10f)]
        public float stormRadiusKm;

        [Tooltip("Place of the storm cloud in the world (x and z) in km. It does not move with the wind.")]
        public Vector2 stormPositionKm;

        [Tooltip("Height of the flat top in km.")]
        [Range(3f, 16f)]
        public float stormTopKm = 12f;

        [Tooltip("Makes the normal clouds fewer along a line in the world, so a landmark behind them stays visible. 0 = off, " +
            "1 = no normal clouds there.")]
        [Range(0f, 1f)]
        public float clearViewStrength;

        [Tooltip("Start of the line (world x and z) in km, near the player.")]
        public Vector2 clearViewFromKm;

        [Tooltip("End of the line (world x and z) in km, at the landmark.")]
        public Vector2 clearViewToKm;

        [Tooltip("Width at the landmark in km. The start has 40 % of it.")]
        [Range(1f, 50f)]
        public float clearViewWidthKm = 10f;
    }
}
