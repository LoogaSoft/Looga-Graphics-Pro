using UnityEngine;

namespace LoogaSoft.Instancing
{
    /// <summary>
    /// The 9 sky cones of the canopy field (the Unreal distance field AO cone count). Each cone covers 1 / 9 of the
    /// upper hemisphere: one cone at the zenith and a ring of 8. Weights are the cosine-weighted share of each cone, so
    /// the visibility is the share of sky light that a surface facing up receives.
    /// </summary>
    internal static class CanopyCones
    {
        public const int Count = 9;

        /// <summary>Half angle of each cone: acos(1 - 1 / 9), as in Unreal.</summary>
        public static readonly float HalfAngle = Mathf.Acos(1f - 1f / Count);

        /// <summary>xyz = direction (world, y up), w = cosine weight. The weights add up to 1.</summary>
        public static readonly Vector4[] Directions = Build();

        private static Vector4[] Build()
        {
            var cones = new Vector4[Count];
            float capCos = Mathf.Cos(HalfAngle);
            float capSin2 = 1f - capCos * capCos;
            // Cosine-weighted share of a cap of polar angle a is sin^2(a). The ring takes the rest of the hemisphere.
            cones[0] = new Vector4(0f, 1f, 0f, capSin2);
            // Ring centre: the polar angle that halves the solid angle of the ring.
            float ringCos = 0.5f * capCos;
            float ringSin = Mathf.Sqrt(1f - ringCos * ringCos);
            float ringWeight = (1f - capSin2) / (Count - 1);
            for (int i = 1; i < Count; i++)
            {
                // The ring starts at 22.5 degrees so no cone follows a world axis.
                float azimuth = (i - 1 + 0.5f) * (2f * Mathf.PI / (Count - 1));
                cones[i] = new Vector4(ringSin * Mathf.Cos(azimuth), ringCos, ringSin * Mathf.Sin(azimuth), ringWeight);
            }
            return cones;
        }
    }
}
