using System;
using System.Collections.Generic;
using UnityEngine;

namespace LoogaSoft.Atmosphere
{
    /// <summary>
    /// The atmosphere coefficients in the units that the shaders use (per km, km).
    /// </summary>
    public struct LoogaAtmosphereParameters
    {
        public float BottomRadius;
        public float TopRadius;
        public float GroundHeight;
        public Vector3 RayleighScattering;
        public float RayleighDensityExpScale;
        public Vector3 MieScattering;
        public Vector3 MieExtinction;
        public float MieDensityExpScale;
        public float MieAnisotropy;
        public Vector3 Absorption;
        public float AbsorptionTipAltitude;
        public float AbsorptionWidth;
        public Vector3 GroundAlbedo;
        public float MultiScatteringFactor;
        public int TransmittanceSamples;
        public int MultipleScatteringSamples;
        public int SkySamplesMin;
        public int SkySamplesMax;
        public float SkyDistanceToMaxSamples;
    }

    /// <summary>
    /// Physically based sky and aerial perspective for one scene (Hillaire 2020, the Unreal Sky Atmosphere method).
    /// The defaults are the Unreal 5.8 defaults: an Earth-like atmosphere.
    /// The sun is the directional light that has a <see cref="LoogaDirectionalLight"/> with Atmosphere Sun Light on.
    /// </summary>
    [ExecuteAlways]
    [DisallowMultipleComponent]
    [AddComponentMenu("LoogaSoft/Atmosphere/Looga Sky Atmosphere")]
    public sealed class LoogaSkyAtmosphere : MonoBehaviour
    {
        private static readonly List<LoogaSkyAtmosphere> Instances = new List<LoogaSkyAtmosphere>();

        [Header("Planet")]
        [Tooltip("Planet radius in km. 6360 = Earth.")]
        [Min(1f)]
        [SerializeField] private float _bottomRadius = 6360f;

        [Tooltip("Height of the atmosphere above the ground, in km.")]
        [Min(0.1f)]
        [SerializeField] private float _atmosphereHeight = 60f;

        [Tooltip("World height of the planet surface, in m. The sky uses the camera height above this value.")]
        [SerializeField] private float _groundHeight;

        [Tooltip("Ground colour that the multiple scattering lookup uses. It is not drawn.")]
        [ColorUsage(false, false)]
        [SerializeField] private Color _groundAlbedo = new Color(170f / 255f, 170f / 255f, 170f / 255f);

        [Header("Rayleigh")]
        [Tooltip("Rayleigh scattering per km is Scale x Colour. Air molecules make the sky blue.")]
        [Min(0f)]
        [SerializeField] private float _rayleighScatteringScale = 0.0331f;

        [Tooltip("Linear colour of the Rayleigh scattering coefficients.")]
        [ColorUsage(false, true)]
        [SerializeField] private Color _rayleighScattering = new Color(0.175287f, 0.409607f, 1f);

        [Tooltip("Height in km at which the Rayleigh density drops to 1/e.")]
        [Min(0.01f)]
        [SerializeField] private float _rayleighExponentialDistribution = 8f;

        [Header("Mie")]
        [Tooltip("Mie scattering per km is Scale x Colour. Aerosols make haze and the glow around the sun.")]
        [Min(0f)]
        [SerializeField] private float _mieScatteringScale = 0.003996f;

        [ColorUsage(false, true)]
        [SerializeField] private Color _mieScattering = Color.white;

        [Tooltip("Mie absorption per km is Scale x Colour.")]
        [Min(0f)]
        [SerializeField] private float _mieAbsorptionScale = 0.000444f;

        [ColorUsage(false, true)]
        [SerializeField] private Color _mieAbsorption = Color.white;

        [Tooltip("Forward scattering of the Mie phase. 0 = even in all directions, near 1 = strong glow around the sun.")]
        [Range(0f, 0.999f)]
        [SerializeField] private float _mieAnisotropy = 0.8f;

        [Tooltip("Height in km at which the Mie density drops to 1/e.")]
        [Min(0.01f)]
        [SerializeField] private float _mieExponentialDistribution = 1.2f;

        [Header("Absorption")]
        [Tooltip("Ozone absorption per km is Scale x Colour. It keeps the sky blue at sunset.")]
        [Min(0f)]
        [SerializeField] private float _otherAbsorptionScale = 0.001881f;

        [ColorUsage(false, true)]
        [SerializeField] private Color _otherAbsorption = new Color(0.345561f, 1f, 0.045189f);

        [Tooltip("Altitude in km of the highest absorption density.")]
        [Min(0f)]
        [SerializeField] private float _absorptionTipAltitude = 25f;

        [Tooltip("Distance in km from the tip at which the absorption density reaches 0.")]
        [Min(0.01f)]
        [SerializeField] private float _absorptionWidth = 15f;

        [Header("Art Direction")]
        [Tooltip("Multiplies the multiple scattering. 1 = physically based.")]
        [Range(0f, 2f)]
        [SerializeField] private float _multiScatteringFactor = 1f;

        [Tooltip("Multiplies the sky luminance. White = physically based.")]
        [ColorUsage(false, true)]
        [SerializeField] private Color _skyLuminanceFactor = Color.white;

        [Header("Aerial Perspective")]
        [Tooltip("Distance in km from the camera at which the aerial perspective starts.")]
        [Min(0.001f)]
        [SerializeField] private float _aerialPerspectiveStartDepth = 0.1f;

        [Tooltip("Scales the distances of the aerial perspective. Larger = denser distance haze. 1 = physically based.")]
        [Range(0f, 10f)]
        [SerializeField] private float _aerialPerspectiveViewDistanceScale = 1f;

        [Tooltip("How much the sky and the sun light the height fog. 1 = physically based.")]
        [Range(0f, 1f)]
        [SerializeField] private float _heightFogContribution = 1f;

        [Header("Quality")]
        [Tooltip("Samples for each texel of the transmittance LUT and for the sun colour.")]
        [Range(4, 64)]
        [SerializeField] private int _transmittanceSamples = 10;

        [Tooltip("Samples on each of the two rays of the multiple scattering LUT.")]
        [Range(4, 64)]
        [SerializeField] private int _multipleScatteringSamples = 15;

        [Tooltip("Fewest samples of a sky ray. A sky ray gets more samples when it is longer.")]
        [Range(1, 64)]
        [SerializeField] private int _skySamplesMin = 4;

        [Tooltip("Most samples of a sky ray.")]
        [Range(4, 256)]
        [SerializeField] private int _skySamplesMax = 128;

        [Tooltip("Length of a sky ray in km at which the ray gets the most samples.")]
        [Min(1f)]
        [SerializeField] private float _skyDistanceToMaxSamples = 150f;

        private int _version;

        /// <summary>
        /// The atmosphere that renders the sky. It is the last enabled atmosphere.
        /// </summary>
        public static LoogaSkyAtmosphere Active => Instances.Count > 0 ? Instances[Instances.Count - 1] : null;

        /// <summary>
        /// Changes when a setting of any atmosphere changes, or when the active atmosphere changes.
        /// </summary>
        public static int GlobalVersion { get; private set; }

        /// <summary>
        /// Changes when a setting of this atmosphere changes.
        /// </summary>
        public int Version => _version;

        public static event Action Changed;

        #region Built-in
        private void OnEnable()
        {
            Instances.Remove(this);
            Instances.Add(this);
            NotifyChanged();
        }

        private void OnDisable()
        {
            Instances.Remove(this);
            NotifyChanged();
        }

        private void OnValidate()
        {
            _skySamplesMax = Mathf.Max(_skySamplesMax, _skySamplesMin);
            NotifyChanged();
        }
        #endregion

        #region Parameters
        /// <summary>
        /// Returns the atmosphere coefficients in shader units.
        /// </summary>
        public LoogaAtmosphereParameters GetParameters()
        {
            LoogaSkyAtmosphereSettings sky = LoogaSkyState.Current.Atmosphere;
            Color groundAlbedo = _groundAlbedo.linear;
            Vector3 mieScattering = ToVector(_mieScattering) * sky.mieScatteringScale.Or(_mieScatteringScale);
            Vector3 mieAbsorption = ToVector(_mieAbsorption) * sky.mieAbsorptionScale.Or(_mieAbsorptionScale);
            return new LoogaAtmosphereParameters
            {
                BottomRadius = _bottomRadius,
                TopRadius = _bottomRadius + Mathf.Max(0.1f, _atmosphereHeight),
                GroundHeight = _groundHeight,
                RayleighScattering = ToVector(sky.rayleighScattering.Or(_rayleighScattering)) *
                    sky.rayleighScatteringScale.Or(_rayleighScatteringScale),
                RayleighDensityExpScale = -1f / _rayleighExponentialDistribution,
                MieScattering = mieScattering,
                MieExtinction = mieScattering + mieAbsorption,
                MieDensityExpScale = -1f / _mieExponentialDistribution,
                MieAnisotropy = sky.mieAnisotropy.Or(_mieAnisotropy),
                Absorption = ToVector(_otherAbsorption) * _otherAbsorptionScale,
                AbsorptionTipAltitude = _absorptionTipAltitude,
                AbsorptionWidth = _absorptionWidth,
                GroundAlbedo = new Vector3(groundAlbedo.r, groundAlbedo.g, groundAlbedo.b),
                MultiScatteringFactor = sky.multiScatteringFactor.Or(_multiScatteringFactor),
                TransmittanceSamples = Mathf.Clamp(_transmittanceSamples, 1, LoogaAtmosphereMath.MaxSamples),
                MultipleScatteringSamples = Mathf.Clamp(_multipleScatteringSamples, 1, LoogaAtmosphereMath.MaxSamples),
                SkySamplesMin = Mathf.Clamp(_skySamplesMin, 1, LoogaAtmosphereMath.MaxSamples),
                SkySamplesMax = Mathf.Clamp(_skySamplesMax, 1, LoogaAtmosphereMath.MaxSamples),
                SkyDistanceToMaxSamples = Mathf.Max(1f, _skyDistanceToMaxSamples)
            };
        }

        public float AerialPerspectiveStartDepth => _aerialPerspectiveStartDepth;
        public float AerialPerspectiveViewDistanceScale =>
            LoogaSkyState.Current.Atmosphere.aerialPerspectiveViewDistanceScale.Or(_aerialPerspectiveViewDistanceScale);
        public float HeightFogContribution => _heightFogContribution;

        /// <summary>
        /// Multiplies the sky luminance (linear colour).
        /// </summary>
        public Vector3 SkyLuminanceFactor =>
            ToVector(LoogaSkyState.Current.Atmosphere.skyLuminanceFactor.Or(_skyLuminanceFactor));

        /// <summary>
        /// Returns the sun transmittance at ground level for a direction toward the sun.
        /// </summary>
        public Vector3 GetTransmittanceAtGround(Vector3 directionToSun)
        {
            return LoogaAtmosphereMath.GetTransmittanceAtGround(GetParameters(), directionToSun);
        }

        private static Vector3 ToVector(Color color)
        {
            return new Vector3(color.r, color.g, color.b);
        }
        #endregion

        #region Sky Profile
        /// <summary>Tells the atmosphere and its readers that the sky profile changed the sun or the atmosphere.</summary>
        internal static void NotifySkyChanged()
        {
            if (Active != null)
            {
                Active.NotifyChanged();
            }
            else
            {
                Changed?.Invoke();
            }
        }

        /// <summary>Copies the values of this component into profile settings.</summary>
        internal void CopyTo(LoogaSkyAtmosphereSettings settings)
        {
            settings.rayleighScatteringScale.Set(_rayleighScatteringScale);
            settings.rayleighScattering.Set(_rayleighScattering);
            settings.mieScatteringScale.Set(_mieScatteringScale);
            settings.mieAbsorptionScale.Set(_mieAbsorptionScale);
            settings.mieAnisotropy.Set(_mieAnisotropy);
            settings.multiScatteringFactor.Set(_multiScatteringFactor);
            settings.skyLuminanceFactor.Set(_skyLuminanceFactor);
            settings.aerialPerspectiveViewDistanceScale.Set(_aerialPerspectiveViewDistanceScale);
        }
        #endregion

        private void NotifyChanged()
        {
            _version++;
            GlobalVersion++;
            Changed?.Invoke();
        }
    }
}
