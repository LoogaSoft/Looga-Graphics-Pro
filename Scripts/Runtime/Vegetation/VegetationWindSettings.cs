using System;
using UnityEngine;

namespace LoogaSoft.Lighting
{
    /// <summary>The settings of <see cref="VegetationWind"/>.</summary>
    [Serializable]
    public sealed class VegetationWindSettings
    {
        [Tooltip("World direction of the wind.")]
        public Vector3 Direction = Vector3.right;
        [Range(0, 1), Tooltip("Strength of the whole wind. 0 = the plants stand still.")]
        public float Strength = 1;
        [Range(0, 1), Tooltip("Strength of the gusts. 0 = an even wind.")]
        public float GustAmplitude = 0.25f;
        [Min(0), Tooltip("Speed of the gusts and of the sway.")]
        public float GustFrequency = 0.5f;
        [Min(1), Tooltip("Distance between gust fronts in meters. The fronts travel downwind at Gust Frequency x Gust " +
            "Wavelength / 2 pi meters per second.")]
        public float GustWavelength = 24;
        [Range(0, 1), Tooltip("Part of the trunk amplitude that bends steadily downwind. The rest sways.")]
        public float Lean = 0.5f;
        [Min(1), Tooltip("Size of a gust patch in meters. Patches are wider across the wind than along it.")]
        public float GustSize = 80;
        [Range(0, 1), Tooltip("Share of the ground in a gust at one time. 0 = an even train of gust fronts everywhere, " +
            "with no calm areas.")]
        public float GustCoverage = 0.35f;
        [Range(0, 1), Tooltip("Strength of the wave bands that roll downwind inside a gust, at Gust Wavelength. 0 = each " +
            "gust bends the plants evenly.")]
        public float GustWaves = 0.35f;
        [Tooltip("Places with another wind direction, at most eight.")]
        public VegetationWindField.Volume[] Volumes = Array.Empty<VegetationWindField.Volume>();
    }
}
