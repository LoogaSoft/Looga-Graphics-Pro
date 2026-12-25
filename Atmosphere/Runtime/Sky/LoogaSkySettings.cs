using System;
using System.Collections.Generic;
using UnityEngine;

namespace LoogaSoft.Atmosphere
{
    /// <summary>
    /// The values of one sky module that can change over the day. Values that stay the same for a planet or a quality
    /// level are only on the scene component.
    /// </summary>
    [Serializable]
    public abstract class LoogaSkyModuleSettings
    {
        private LoogaSkyParameter[] _parameters;

        /// <summary>All values, in a fixed order.</summary>
        internal IReadOnlyList<LoogaSkyParameter> Parameters => _parameters ??= CollectParameters();

        protected abstract LoogaSkyParameter[] CollectParameters();

        /// <summary>
        /// Evaluates this module between two time keys. A key changes only values that the base sets: a value needs the
        /// base to come back to. Returns true when a value changed.
        /// </summary>
        internal bool Evaluate(LoogaSkyModuleSettings baseSettings, LoogaSkyModuleSettings from,
            LoogaSkyModuleSettings to, float weight)
        {
            bool changed = false;
            for (int index = 0; index < Parameters.Count; index++)
            {
                LoogaSkyParameter state = Parameters[index];
                LoogaSkyParameter baseValue = baseSettings?.Parameters[index];
                if (baseValue == null || !baseValue.IsSet)
                {
                    changed |= state.IsSet;
                    state.IsSet = false;
                    continue;
                }

                LoogaSkyParameter fromValue = from != null && from.Parameters[index].IsSet ? from.Parameters[index] : baseValue;
                LoogaSkyParameter toValue = to != null && to.Parameters[index].IsSet ? to.Parameters[index] : baseValue;
                changed |= state.SetBlend(fromValue, toValue, weight);
            }

            return changed;
        }
    }

    /// <summary>Sun light values (<see cref="LoogaDirectionalLight"/>).</summary>
    [Serializable]
    public sealed class LoogaSkySunSettings : LoogaSkyModuleSettings
    {
        [Tooltip("Sunlight at the top of the atmosphere in lux. The atmosphere dims and colours it. Earth = 120000.")]
        [LoogaSkyLimits(0f)]
        public LoogaSkyFloat illuminance = new LoogaSkyFloat(120000f);

        [Tooltip("Tint of the sunlight. White = only the atmosphere colours it.")]
        public LoogaSkyColor color = new LoogaSkyColor(Color.white);

        [Tooltip("Angular diameter of the sun in degrees. 0.5357 = Earth.")]
        [LoogaSkyLimits(0.05f, 5f)]
        public LoogaSkyFloat sourceAngle = new LoogaSkyFloat(0.5357f);

        [Tooltip("Multiplies the brightness of the sun disk. 1 = physically based, 0 = no disk.")]
        [LoogaSkyLimits(0f)]
        public LoogaSkyFloat sunDiskScale = new LoogaSkyFloat(1f);

        [Tooltip("Strength of the light shafts around far silhouettes.")]
        [LoogaSkyLimits(0f, 10f)]
        public LoogaSkyFloat lightShaftStrength = new LoogaSkyFloat(0.2f);

        protected override LoogaSkyParameter[] CollectParameters()
        {
            return new LoogaSkyParameter[] { illuminance, color, sourceAngle, sunDiskScale, lightShaftStrength };
        }
    }

    /// <summary>Atmosphere values (<see cref="LoogaSkyAtmosphere"/>).</summary>
    [Serializable]
    public sealed class LoogaSkyAtmosphereSettings : LoogaSkyModuleSettings
    {
        [Tooltip("Air scattering per km. It makes the sky blue. Earth = 0.0331.")]
        [LoogaSkyLimits(0f)]
        public LoogaSkyFloat rayleighScatteringScale = new LoogaSkyFloat(0.0331f);

        [Tooltip("Linear colour of the air scattering. It sets the colour of the sky.")]
        public LoogaSkyHdrColor rayleighScattering = new LoogaSkyHdrColor(new Color(0.175287f, 0.409607f, 1f));

        [Tooltip("Haze scattering per km. It whitens the horizon and makes the glow around the sun. Earth = 0.004.")]
        [LoogaSkyLimits(0f)]
        public LoogaSkyFloat mieScatteringScale = new LoogaSkyFloat(0.003996f);

        [Tooltip("Haze absorption per km. Earth = 0.000444.")]
        [LoogaSkyLimits(0f)]
        public LoogaSkyFloat mieAbsorptionScale = new LoogaSkyFloat(0.000444f);

        [Tooltip("Forward scattering of the haze. Near 1 = strong glow around the sun.")]
        [LoogaSkyLimits(0f, 0.999f)]
        public LoogaSkyFloat mieAnisotropy = new LoogaSkyFloat(0.8f);

        [Tooltip("Multiplies the light that scatters more than once. 1 = physically based.")]
        [LoogaSkyLimits(0f, 2f)]
        public LoogaSkyFloat multiScatteringFactor = new LoogaSkyFloat(1f);

        [Tooltip("Multiplies the sky brightness. White = physically based.")]
        public LoogaSkyHdrColor skyLuminanceFactor = new LoogaSkyHdrColor(Color.white);

        [Tooltip("Scales the distance haze of the atmosphere. 1 = physically based.")]
        [LoogaSkyLimits(0f, 10f)]
        public LoogaSkyFloat aerialPerspectiveViewDistanceScale = new LoogaSkyFloat(1f);

        protected override LoogaSkyParameter[] CollectParameters()
        {
            return new LoogaSkyParameter[]
            {
                rayleighScatteringScale, rayleighScattering, mieScatteringScale, mieAbsorptionScale, mieAnisotropy,
                multiScatteringFactor, skyLuminanceFactor, aerialPerspectiveViewDistanceScale
            };
        }
    }

    /// <summary>Height fog values (<see cref="LoogaHeightFog"/>).</summary>
    [Serializable]
    public sealed class LoogaSkyFogSettings : LoogaSkyModuleSettings
    {
        [Tooltip("Fog density at the fog height.")]
        [LoogaSkyLimits(0f, 10f)]
        public LoogaSkyFloat fogDensity = new LoogaSkyFloat(0.02f);

        [Tooltip("How fast the density drops with height. Larger = thinner layer.")]
        [LoogaSkyLimits(0.001f, 2f)]
        public LoogaSkyFloat fogHeightFalloff = new LoogaSkyFloat(0.2f);

        [Tooltip("Distance in m before the fog starts. The area around the player stays clear.")]
        [LoogaSkyLimits(0f)]
        public LoogaSkyFloat startDistance = new LoogaSkyFloat(0f);

        [Tooltip("Upper limit of the fog opacity.")]
        [LoogaSkyLimits(0f, 1f)]
        public LoogaSkyFloat fogMaxOpacity = new LoogaSkyFloat(1f);

        [Tooltip("Multiplies the sky light in the fog. White = physically based.")]
        public LoogaSkyHdrColor ambientColorScale = new LoogaSkyHdrColor(Color.white);

        [Tooltip("Light that the fog adds by itself, in cd/m2. Black = only the sky lights the fog.")]
        public LoogaSkyHdrColor inscatteringLuminance = new LoogaSkyHdrColor(Color.black);

        protected override LoogaSkyParameter[] CollectParameters()
        {
            return new LoogaSkyParameter[]
            {
                fogDensity, fogHeightFalloff, startDistance, fogMaxOpacity, ambientColorScale, inscatteringLuminance
            };
        }
    }

    /// <summary>Ambient light values (<see cref="LoogaSkyLight"/>).</summary>
    [Serializable]
    public sealed class LoogaSkyAmbientSettings : LoogaSkyModuleSettings
    {
        [Tooltip("Multiplies the ambient light and the sky reflection. 1 = physically based.")]
        [LoogaSkyLimits(0f)]
        public LoogaSkyFloat intensity = new LoogaSkyFloat(1f);

        [Tooltip("Ground colour that lights down-facing and shaded surfaces.")]
        public LoogaSkyColor groundAlbedo = new LoogaSkyColor(new Color(0.48f, 0.48f, 0.48f));

        protected override LoogaSkyParameter[] CollectParameters()
        {
            return new LoogaSkyParameter[] { intensity, groundAlbedo };
        }
    }

    /// <summary>
    /// Cloud values (<see cref="LoogaCloudLayer"/>). The wind is only on the component: a wind that changes over the day
    /// would make the clouds jump, because their position follows from wind x time.
    /// </summary>
    [Serializable]
    public sealed class LoogaSkyCloudSettings : LoogaSkyModuleSettings
    {
        [Tooltip("Part of the sky that clouds cover. 0 = clear, 1 = overcast.")]
        [LoogaSkyLimits(0f, 1f)]
        public LoogaSkyFloat coverage = new LoogaSkyFloat(0.45f);

        [Tooltip("Width of the cloud edge. Small = hard edges.")]
        [LoogaSkyLimits(0.01f, 1f)]
        public LoogaSkyFloat softness = new LoogaSkyFloat(0.2f);

        [Tooltip("Multiplies the cloud opacity. 0 = no clouds.")]
        [LoogaSkyLimits(0f, 1f)]
        public LoogaSkyFloat opacity = new LoogaSkyFloat(1f);

        [Tooltip("Light that a cloud blocks per km. Larger = darker cloud bases.")]
        [LoogaSkyLimits(0.1f, 50f)]
        public LoogaSkyFloat densityPerKm = new LoogaSkyFloat(8f);

        [Tooltip("Tint of the clouds.")]
        public LoogaSkyColor tint = new LoogaSkyColor(Color.white);

        protected override LoogaSkyParameter[] CollectParameters()
        {
            return new LoogaSkyParameter[] { coverage, softness, opacity, densityPerKm, tint };
        }
    }

    /// <summary>
    /// Volumetric cloud values. These clouds have no scene component: without a set cloud amount there are no clouds.
    /// <see cref="LoogaSkyCloudField"/> holds the values that are the same at every time of day.
    /// </summary>
    [Serializable]
    public sealed class LoogaSkyVolumetricCloudSettings : LoogaSkyModuleSettings
    {
        [Tooltip("Part of the sky that clouds cover. 0 = no low clouds, 1 = overcast. This value turns the clouds on.")]
        [LoogaSkyLimits(0f, 1f)]
        public LoogaSkyFloat amount = new LoogaSkyFloat(0.38f);

        [Tooltip("Height of the lowest cloud bases in km.")]
        [LoogaSkyLimits(0.3f, 6f)]
        public LoogaSkyFloat baseAltitude = new LoogaSkyFloat(2.3f);

        [Tooltip("Height of the tallest clouds above the base in km.")]
        [LoogaSkyLimits(0.2f, 6f)]
        public LoogaSkyFloat height = new LoogaSkyFloat(1.8f);

        [Tooltip("How much the cloud bases differ in height, in km. 0 = all clouds end on one flat plane.")]
        [LoogaSkyLimits(0f, 1.5f)]
        public LoogaSkyFloat baseUnevenness = new LoogaSkyFloat(0.5f);

        [Tooltip("How ragged the cloud edges are.")]
        [LoogaSkyLimits(0f, 0.9f)]
        public LoogaSkyFloat edgeDetail = new LoogaSkyFloat(0.5f);

        [Tooltip("Light that a cloud blocks per km. Larger = darker cloud bases and firmer edges.")]
        [LoogaSkyLimits(1f, 100f)]
        public LoogaSkyFloat densityPerKm = new LoogaSkyFloat(35f);

        [Tooltip("Multiplies the sky light on the clouds. Larger = brighter shaded sides.")]
        [LoogaSkyLimits(0f, 3f)]
        public LoogaSkyFloat skyLight = new LoogaSkyFloat(1f);

        [Tooltip("How dark the shadows of the clouds on the world are. 0 = no shadows.")]
        [LoogaSkyLimits(0f, 1f)]
        public LoogaSkyFloat shadowStrength = new LoogaSkyFloat(0.8f);

        [Tooltip("Strength of the long thin streaks high in the sky.")]
        [LoogaSkyLimits(0f, 3f)]
        public LoogaSkyFloat highStreaks = new LoogaSkyFloat(0.4f);

        [Tooltip("Strength of the small ripple clouds high in the sky.")]
        [LoogaSkyLimits(0f, 3f)]
        public LoogaSkyFloat highRipples = new LoogaSkyFloat(0f);

        protected override LoogaSkyParameter[] CollectParameters()
        {
            return new LoogaSkyParameter[]
            {
                amount, baseAltitude, height, baseUnevenness, edgeDetail, densityPerKm, skyLight, shadowStrength, highStreaks,
                highRipples
            };
        }
    }

    /// <summary>Star values. The stars have no scene component: without a set value there are no stars.</summary>
    [Serializable]
    public sealed class LoogaSkyStarSettings : LoogaSkyModuleSettings
    {
        [Tooltip("Light of the brightest star at night, in Unity light units.")]
        [LoogaSkyLimits(0f)]
        public LoogaSkyFloat brightness = new LoogaSkyFloat(0.2f);

        [Tooltip("How much the stars stand out from the day sky. 0 = no stars by day, as in reality. They fade near the sun " +
            "and the horizon.")]
        [LoogaSkyLimits(0f, 1f)]
        public LoogaSkyFloat daylightVisibility = new LoogaSkyFloat(0f);

        [Tooltip("How much the stars flicker. Low stars flicker more.")]
        [LoogaSkyLimits(0f, 1f)]
        public LoogaSkyFloat twinkle = new LoogaSkyFloat(0.3f);

        [Tooltip("0 = all stars are white, 1 = the colours of their temperature.")]
        [LoogaSkyLimits(0f, 1f)]
        public LoogaSkyFloat colorAmount = new LoogaSkyFloat(0.6f);

        [Tooltip("Light of the star band (the glow of a galaxy) at night, in Unity light units. 0 = no band.")]
        [LoogaSkyLimits(0f)]
        public LoogaSkyFloat bandBrightness = new LoogaSkyFloat(0.003f);

        protected override LoogaSkyParameter[] CollectParameters()
        {
            return new LoogaSkyParameter[] { brightness, daylightVisibility, twinkle, colorAmount, bandBrightness };
        }
    }

    /// <summary>
    /// The values of all sky modules: the base of a profile, the changes of a time key, or the result for one moment.
    /// </summary>
    [Serializable]
    public sealed class LoogaSkySettings
    {
        public LoogaSkySunSettings sun = new LoogaSkySunSettings();
        public LoogaSkyAtmosphereSettings atmosphere = new LoogaSkyAtmosphereSettings();
        public LoogaSkyFogSettings fog = new LoogaSkyFogSettings();
        public LoogaSkyAmbientSettings ambient = new LoogaSkyAmbientSettings();
        public LoogaSkyCloudSettings clouds = new LoogaSkyCloudSettings();
        public LoogaSkyVolumetricCloudSettings volumetricClouds = new LoogaSkyVolumetricCloudSettings();
        public LoogaSkyStarSettings stars = new LoogaSkyStarSettings();
    }
}
