using System.Collections.Generic;
using UnityEngine;

namespace LoogaSoft.Atmosphere
{
    /// <summary>
    /// Physical settings for a directional light (the Unreal directional light settings).
    /// The component sets the Unity light intensity from lux. With Atmosphere Sun Light on, it also sets the light
    /// colour to the sun colour after the atmosphere, and the sky uses this light as its sun.
    /// It writes the Light only when a value changes.
    /// </summary>
    [ExecuteAlways]
    [DisallowMultipleComponent]
    [RequireComponent(typeof(Light))]
    [AddComponentMenu("LoogaSoft/Atmosphere/Looga Directional Light")]
    public sealed class LoogaDirectionalLight : MonoBehaviour
    {
        // A change below this value in a light channel is not written, so the scene does not change for noise.
        private const float WriteTolerance = 1e-5f;

        private static readonly List<LoogaDirectionalLight> Instances = new List<LoogaDirectionalLight>();

        [Header("Light")]
        [Tooltip("Illuminance in lux. With Atmosphere Sun Light on, this is the value at the top of the atmosphere. " +
                 "Clear sunlight is about 120000 lux.")]
        [Min(0f)]
        [SerializeField] private float _illuminance = 120000f;

        [Tooltip("Tint of the light. The colour temperature of the Light component also applies.")]
        [ColorUsage(false, false)]
        [SerializeField] private Color _color = Color.white;

        [Header("Atmosphere")]
        [Tooltip("The sky uses this light as its sun, and the light colour includes the atmosphere transmittance.")]
        [SerializeField] private bool _atmosphereSunLight = true;

        [Tooltip("Angular diameter of the sun in degrees. It sets the size of the sun disk. 0.5357 = Earth.")]
        [Range(0.05f, 5f)]
        [SerializeField] private float _sourceAngle = 0.5357f;

        [Tooltip("Multiplies the sun disk luminance. 1 = physically based, 0 = no disk.")]
        [Min(0f)]
        [SerializeField] private float _sunDiskScale = 1f;

        [Tooltip("Multiplies the light that this sun scatters in the volumetric fog. 0 = no light shafts.")]
        [Min(0f)]
        [SerializeField] private float _volumetricScatteringIntensity = 1f;

        [Header("Light Shafts")]
        [Tooltip("Darkens the fog and haze in-scattering where objects block this sun, blurred toward the sun " +
            "(Unreal Light Shaft Occlusion).")]
        [SerializeField] private bool _lightShaftOcclusion;

        [Tooltip("Fog brightness where the occlusion is full. 1 = no darkening.")]
        [Range(0f, 1f)]
        [SerializeField] private float _occlusionMaskDarkness = 0.05f;

        [Tooltip("Distance in m: everything closer than this occludes the light shafts. Pixels in its far half bloom.")]
        [Min(1f)]
        [SerializeField] private float _occlusionDepthRange = 1000f;

        [Tooltip("Blurs the bright sky and far objects around this sun toward it and adds them to the image: rays " +
            "around distant silhouettes (Unreal Light Shaft Bloom).")]
        [SerializeField] private bool _lightShaftBloom;

        [Tooltip("Multiplies the light shaft bloom.")]
        [Range(0f, 10f)]
        [SerializeField] private float _bloomScale = 0.2f;

        [Tooltip("Only colour brighter than this, in Unity light units, makes light shafts.")]
        [Min(0f)]
        [SerializeField] private float _bloomThreshold;

        [Tooltip("Brighter colour is scaled down to this before the blur, so the sun disk does not saturate the shafts.")]
        [Min(0f)]
        [SerializeField] private float _bloomMaxBrightness = 100f;

        [Tooltip("Multiplies the light shaft bloom colour.")]
        [ColorUsage(false, false)]
        [SerializeField] private Color _bloomTint = Color.white;

        [Tooltip("Shows the light shaft bloom only as far as the haze (height fog and aerial perspective) is between " +
            "the camera and each pixel: clear air near the camera shows no shafts. Off = Unreal (the bloom covers " +
            "near objects too).")]
        [SerializeField] private bool _bloomFollowsHaze = true;

        private static readonly LoogaSkySunSettings NoSky = new LoogaSkySunSettings();

        private Light _light;
        private Quaternion _lastRotation;
        private int _lastAtmosphereVersion = -1;

        /// <summary>
        /// The light that the sky uses as its sun: the last enabled light with Atmosphere Sun Light on.
        /// </summary>
        public static LoogaDirectionalLight ActiveSun
        {
            get
            {
                for (int index = Instances.Count - 1; index >= 0; index--)
                {
                    if (Instances[index]._atmosphereSunLight) return Instances[index];
                }

                return null;
            }
        }

        public Light Light => _light != null ? _light : _light = GetComponent<Light>();
        public float SourceAngle => Sky.sourceAngle.Or(_sourceAngle);
        public float SunDiskScale => Sky.sunDiskScale.Or(_sunDiskScale);
        public float VolumetricScatteringIntensity => _volumetricScatteringIntensity;
        public bool LightShaftOcclusion => _lightShaftOcclusion;
        public float OcclusionMaskDarkness => _occlusionMaskDarkness;
        public float OcclusionDepthRange => _occlusionDepthRange;
        public bool LightShaftBloom => _lightShaftBloom;
        public float BloomScale => Sky.lightShaftStrength.Or(_bloomScale);
        public float BloomThreshold => _bloomThreshold;
        public float BloomMaxBrightness => _bloomMaxBrightness;
        public Color BloomTint => _bloomTint;
        public bool BloomFollowsHaze => _bloomFollowsHaze;

        // The sky profile sets only the atmosphere sun. Other directional lights keep their own values.
        private LoogaSkySunSettings Sky => ActiveSun == this ? LoogaSkyState.Current.Sun : NoSky;
        // An eclipse dims the sunlight and the sky with it.
        private float Illuminance => Sky.illuminance.Or(_illuminance) * (ActiveSun == this ? LoogaSkyState.Current.SunVisibility : 1f);
        private Color Tint => Sky.color.Or(_color);

        /// <summary>
        /// Direction toward the sun in world space.
        /// </summary>
        public Vector3 DirectionToSun => -transform.forward;

        #region Built-in
        private void OnEnable()
        {
            Instances.Remove(this);
            Instances.Add(this);
            LoogaSkyAtmosphere.Changed += OnAtmosphereChanged;
            ApplyToLight();
        }

        private void OnDisable()
        {
            Instances.Remove(this);
            LoogaSkyAtmosphere.Changed -= OnAtmosphereChanged;
        }

        private void OnValidate()
        {
            if (isActiveAndEnabled)
            {
                ApplyToLight();
            }
        }

        private void Update()
        {
            if (transform.rotation != _lastRotation || LoogaSkyAtmosphere.GlobalVersion != _lastAtmosphereVersion)
            {
                ApplyToLight();
            }
        }
        #endregion

        #region Light
        /// <summary>
        /// Returns the light colour at the top of the atmosphere in Unity light units: lux, tint and temperature.
        /// </summary>
        public Vector3 GetIlluminanceAtTop()
        {
            Color color = Tint.linear;
            Light light = Light;
            if (light != null && light.useColorTemperature)
            {
                color *= Mathf.CorrelatedColorTemperatureToRGB(light.colorTemperature);
            }

            float intensity = Illuminance * LoogaAtmosphereMath.LuxToUnityIntensity;
            return new Vector3(color.r, color.g, color.b) * intensity;
        }

        private void OnAtmosphereChanged()
        {
            ApplyToLight();
        }

        /// <summary>Copies the values of this component into profile settings.</summary>
        internal void CopyTo(LoogaSkySunSettings settings)
        {
            settings.illuminance.Set(_illuminance);
            settings.color.Set(_color);
            settings.sourceAngle.Set(_sourceAngle);
            settings.sunDiskScale.Set(_sunDiskScale);
            settings.lightShaftStrength.Set(_bloomScale);
        }

        /// <summary>Updates the colour and the intensity of the light from the settings, the direction and the sky.</summary>
        internal void ApplyToLight()
        {
            Light light = Light;
            if (light == null) return;

            _lastRotation = transform.rotation;
            _lastAtmosphereVersion = LoogaSkyAtmosphere.GlobalVersion;

            Vector3 transmittance = Vector3.one;
            LoogaSkyAtmosphere atmosphere = LoogaSkyAtmosphere.Active;
            if (_atmosphereSunLight && atmosphere != null)
            {
                transmittance = atmosphere.GetTransmittanceAtGround(DirectionToSun);
            }

            Color tint = Tint.linear;
            Color linearColor = new Color(tint.r * transmittance.x, tint.g * transmittance.y, tint.b * transmittance.z);
            Color color = linearColor.gamma;
            float intensity = Illuminance * LoogaAtmosphereMath.LuxToUnityIntensity;

            if (Mathf.Abs(light.intensity - intensity) > WriteTolerance * Mathf.Max(1f, intensity))
            {
                light.intensity = intensity;
            }

            Color current = light.color;
            if (Mathf.Abs(current.r - color.r) > WriteTolerance || Mathf.Abs(current.g - color.g) > WriteTolerance ||
                Mathf.Abs(current.b - color.b) > WriteTolerance)
            {
                light.color = color;
            }
        }
        #endregion
    }
}
