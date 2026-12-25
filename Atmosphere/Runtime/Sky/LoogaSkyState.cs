using System.Collections.Generic;
using UnityEngine;

namespace LoogaSoft.Atmosphere
{
    /// <summary>
    /// The sky of this moment. The sky components read it before their own values. Without an active
    /// <see cref="LoogaSky"/> no value is set, so every component uses its own values.
    /// </summary>
    public sealed class LoogaSkyState
    {
        public static readonly LoogaSkyState Current = new LoogaSkyState();

        public readonly LoogaSkySunSettings Sun = new LoogaSkySunSettings();
        public readonly LoogaSkyAtmosphereSettings Atmosphere = new LoogaSkyAtmosphereSettings();
        public readonly LoogaSkyFogSettings Fog = new LoogaSkyFogSettings();
        public readonly LoogaSkyAmbientSettings Ambient = new LoogaSkyAmbientSettings();
        public readonly LoogaSkyCloudSettings Clouds = new LoogaSkyCloudSettings();
        public readonly LoogaSkyVolumetricCloudSettings VolumetricClouds = new LoogaSkyVolumetricCloudSettings();
        public readonly LoogaSkyStarSettings Stars = new LoogaSkyStarSettings();

        private readonly LoogaSkyOrbits _orbits = new LoogaSkyOrbits();

        /// <summary>The drawn sky bodies, from far to near.</summary>
        public IReadOnlyList<LoogaSkyBodyView> Bodies => _orbits.Views;

        /// <summary>Direction to the sun that the profile gives at this time.</summary>
        public Vector3 SunDirection => _orbits.SunDirection;

        /// <summary>Turns a star direction (orbit space) to world space.</summary>
        internal Matrix4x4 StarRotation => _orbits.StarRotation;

        /// <summary>The part of the sun disk that no body covers. 0 = total eclipse.</summary>
        public float SunVisibility { get; private set; } = 1f;

        /// <summary>Calculates the places of the bodies.</summary>
        internal void EvaluateBodies(LoogaSkyProfile profile, double day, float hour)
        {
            _orbits.Evaluate(profile, day, hour);
        }

        /// <summary>Calculates the eclipse for a sun direction. Returns true when it changed.</summary>
        internal bool EvaluateEclipse(Vector3 sunDirection, float sunAngularRadius)
        {
            float visibility = _orbits.GetSunVisibility(sunDirection, sunAngularRadius);
            bool changed = visibility != SunVisibility;
            SunVisibility = visibility;
            return changed;
        }

        /// <summary>
        /// Evaluates a profile at an hour. A null profile clears the state.
        /// Returns true when the sun or the atmosphere changed: the sun light and the lookup textures depend on them.
        /// </summary>
        internal bool Evaluate(LoogaSkyProfile profile, float hour)
        {
            LoogaSkyTimeKey from = null;
            LoogaSkyTimeKey to = null;
            float weight = 0f;
            if (profile != null) profile.GetKeys(hour, out from, out to, out weight);

            LoogaSkySettings settings = profile != null ? profile.BaseSettings : null;
            LoogaSkySettings a = from?.settings;
            LoogaSkySettings b = to?.settings;
            Fog.Evaluate(settings?.fog, a?.fog, b?.fog, weight);
            Ambient.Evaluate(settings?.ambient, a?.ambient, b?.ambient, weight);
            Clouds.Evaluate(settings?.clouds, a?.clouds, b?.clouds, weight);
            VolumetricClouds.Evaluate(settings?.volumetricClouds, a?.volumetricClouds, b?.volumetricClouds, weight);
            Stars.Evaluate(settings?.stars, a?.stars, b?.stars, weight);
            bool changed = Sun.Evaluate(settings?.sun, a?.sun, b?.sun, weight);
            changed |= Atmosphere.Evaluate(settings?.atmosphere, a?.atmosphere, b?.atmosphere, weight);
            return changed;
        }
    }
}
