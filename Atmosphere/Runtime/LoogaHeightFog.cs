using System.Collections.Generic;
using UnityEngine;

namespace LoogaSoft.Atmosphere
{
    /// <summary>
    /// Exponential height fog (the Unreal Exponential Height Fog). Two exponential layers with an analytic line
    /// integral. With an active <see cref="LoogaSkyAtmosphere"/> the sky lights the fog and the sun adds a glow
    /// toward its direction, so the fog colour follows the sky and the sun.
    /// The fog height is the height of this transform. The settings use the Unreal values and units.
    /// </summary>
    [ExecuteAlways]
    [DisallowMultipleComponent]
    [AddComponentMenu("LoogaSoft/Atmosphere/Looga Height Fog")]
    public sealed class LoogaHeightFog : MonoBehaviour
    {
        private static readonly List<LoogaHeightFog> Instances = new List<LoogaHeightFog>();

        [Header("Density")]
        [Tooltip("Fog density at the fog height (Unreal scale: x 1/1000 per cm). 0.02 = Unreal default.")]
        [Range(0f, 10f)]
        [SerializeField] private float _fogDensity = 0.02f;

        [Tooltip("How fast the density drops with height (Unreal scale: x 1/1000 per cm). Larger = thinner layer.")]
        [Range(0.001f, 2f)]
        [SerializeField] private float _fogHeightFalloff = 0.2f;

        [Tooltip("Density of an optional second layer.")]
        [Range(0f, 10f)]
        [SerializeField] private float _secondFogDensity;

        [Range(0.001f, 2f)]
        [SerializeField] private float _secondFogHeightFalloff = 0.2f;

        [Tooltip("Height of the second layer relative to this transform, in m.")]
        [SerializeField] private float _secondFogHeightOffset;

        [Header("Color")]
        [Tooltip("Fog luminance added to the sky light in the fog, in cd/m2. Black = only the sky lights the fog.")]
        [ColorUsage(false, true)]
        [SerializeField] private Color _fogInscatteringLuminance = Color.black;

        [Tooltip("Multiplies the sky light in the fog. White = physically based.")]
        [ColorUsage(false, true)]
        [SerializeField] private Color _skyAtmosphereAmbientContributionColorScale = Color.white;

        [Header("Sun Glow")]
        [Tooltip("Width of the glow toward the sun. Larger = tighter glow.")]
        [Range(2f, 64f)]
        [SerializeField] private float _directionalInscatteringExponent = 4f;

        [Tooltip("Distance in m before the sun glow starts.")]
        [Min(0f)]
        [SerializeField] private float _directionalInscatteringStartDistance = 100f;

        [Tooltip("Luminance added to the sun glow, in cd/m2.")]
        [ColorUsage(false, true)]
        [SerializeField] private Color _directionalInscatteringLuminance = Color.black;

        [Header("Inscattering Texture")]
        [Tooltip("Cubemap for the fog colour, so that far, dense fog matches the sky. A sharp mip far away, a blurred " +
            "mip near the camera. It replaces the fog luminance and turns off the sun glow. Values in Unity light units.")]
        [SerializeField] private Cubemap _inscatteringColorCubemap;

        [Tooltip("Angle in degrees to turn the cubemap around the up axis.")]
        [Range(0f, 360f)]
        [SerializeField] private float _inscatteringColorCubemapAngle;

        [Tooltip("Multiplies the cubemap colour.")]
        [ColorUsage(false, true)]
        [SerializeField] private Color _inscatteringTextureTint = Color.white;

        [Tooltip("Distance in m at which the fog uses the sharpest cubemap mip.")]
        [Min(0f)]
        [SerializeField] private float _fullyDirectionalInscatteringColorDistance = 1000f;

        [Tooltip("Distance in m at which the fog uses the most blurred cubemap mip.")]
        [Min(0f)]
        [SerializeField] private float _nonDirectionalInscatteringColorDistance = 10f;

        [Tooltip("How much the real-time sky light capture colours the fog, by view direction (Unreal Sky Light Capture " +
            "In-Scattering). 1 = the fog colour is the captured sky. It needs a Looga Sky Light with Real Time Capture.")]
        [Range(0f, 1f)]
        [SerializeField] private float _skyLightCaptureInscatteringStrength;

        [Tooltip("Roughness of the sky light reflection mip that the fog samples. Larger = softer colour change.")]
        [Range(0f, 1f)]
        [SerializeField] private float _skyLightCaptureInscatteringRoughness = 0.15f;

        [Tooltip("Distance in m at which the fog has the full colour of the sky behind it. Nearer fog takes more of the mean " +
            "light around, so the horizon does not show in the mist in front of a wall. 0 = the sky colour at each distance.")]
        [Min(0f)]
        [SerializeField] private float _skyLightCaptureFullDistance = 10000f;

        [Header("Volumetric Fog")]
        [Tooltip("Froxel volumetric fog near the camera: shadowed light shafts in the height fog medium (Unreal " +
            "Volumetric Fog). The height fog covers the distance beyond it.")]
        [SerializeField] private bool _volumetricFog;

        [Tooltip("Forward scattering of the volumetric fog. 0 = even in all directions, near 1 = strong shafts toward " +
            "the sun.")]
        [Range(-0.9f, 0.9f)]
        [SerializeField] private float _volumetricFogScatteringDistribution = 0.2f;

        [Tooltip("Colour of the light that the volumetric fog scatters. White = all of it.")]
        [ColorUsage(false, false)]
        [SerializeField] private Color _volumetricFogAlbedo = Color.white;

        [Tooltip("Light that the volumetric fog emits, in Unity light units for each unit of extinction.")]
        [ColorUsage(false, true)]
        [SerializeField] private Color _volumetricFogEmissive = Color.black;

        [Tooltip("Multiplies the volumetric fog density. 1 = the height fog density.")]
        [Min(0f)]
        [SerializeField] private float _volumetricFogExtinctionScale = 1f;

        [Tooltip("Distance in m from the camera that the volumetric fog covers. Shorter = sharper shafts.")]
        [Min(1f)]
        [SerializeField] private float _volumetricFogDistance = 60f;

        [Tooltip("Distance in m from the camera at which the volumetric fog starts.")]
        [Min(0f)]
        [SerializeField] private float _volumetricFogStartDistance;

        [Tooltip("Distance in m over which the volumetric fog fades in after its start. 0 = no fade.")]
        [Min(0f)]
        [SerializeField] private float _volumetricFogNearFadeInDistance;

        [Header("Range")]
        [Tooltip("Upper limit of the fog opacity. 1 = the fog can hide objects completely.")]
        [Range(0f, 1f)]
        [SerializeField] private float _fogMaxOpacity = 1f;

        [Tooltip("Distance in m before the fog starts.")]
        [Min(0f)]
        [SerializeField] private float _startDistance;

        [Tooltip("Distance in m beyond which objects get no fog. 0 = no limit.")]
        [Min(0f)]
        [SerializeField] private float _fogCutoffDistance;

        /// <summary>
        /// The fog that renders. It is the last enabled fog.
        /// </summary>
        public static LoogaHeightFog Active => Instances.Count > 0 ? Instances[Instances.Count - 1] : null;

        private static LoogaSkyFogSettings Sky => LoogaSkyState.Current.Fog;

        public float FogHeight => transform.position.y;
        public float FogDensity => Sky.fogDensity.Or(_fogDensity);
        public float FogHeightFalloff => Sky.fogHeightFalloff.Or(_fogHeightFalloff);
        public float SecondFogDensity => _secondFogDensity;
        public float SecondFogHeightFalloff => _secondFogHeightFalloff;
        public float SecondFogHeight => transform.position.y + _secondFogHeightOffset;
        public Color FogInscatteringLuminance => Sky.inscatteringLuminance.Or(_fogInscatteringLuminance);
        public Color SkyAtmosphereAmbientContributionColorScale =>
            Sky.ambientColorScale.Or(_skyAtmosphereAmbientContributionColorScale);
        public float DirectionalInscatteringExponent => _directionalInscatteringExponent;
        public float DirectionalInscatteringStartDistance => _directionalInscatteringStartDistance;
        public Color DirectionalInscatteringLuminance => _directionalInscatteringLuminance;
        public float FogMaxOpacity => Sky.fogMaxOpacity.Or(_fogMaxOpacity);
        public float StartDistance => Sky.startDistance.Or(_startDistance);
        public float FogCutoffDistance => _fogCutoffDistance;
        public Cubemap InscatteringColorCubemap => _inscatteringColorCubemap;
        public float InscatteringColorCubemapAngle => _inscatteringColorCubemapAngle;
        public Color InscatteringTextureTint => _inscatteringTextureTint;
        public float FullyDirectionalInscatteringColorDistance => _fullyDirectionalInscatteringColorDistance;
        public float NonDirectionalInscatteringColorDistance =>
            Mathf.Min(_nonDirectionalInscatteringColorDistance, _fullyDirectionalInscatteringColorDistance);
        public float SkyLightCaptureInscatteringStrength => _skyLightCaptureInscatteringStrength;
        public float SkyLightCaptureInscatteringRoughness => _skyLightCaptureInscatteringRoughness;
        public float SkyLightCaptureFullDistance => _skyLightCaptureFullDistance;
        public bool VolumetricFog => _volumetricFog;
        public float VolumetricFogScatteringDistribution => _volumetricFogScatteringDistribution;
        public Color VolumetricFogAlbedo => _volumetricFogAlbedo;
        public Color VolumetricFogEmissive => _volumetricFogEmissive;
        public float VolumetricFogExtinctionScale => _volumetricFogExtinctionScale;
        public float VolumetricFogDistance => Mathf.Max(_volumetricFogDistance, _volumetricFogStartDistance + 1f);
        public float VolumetricFogStartDistance => _volumetricFogStartDistance;
        public float VolumetricFogNearFadeInDistance => _volumetricFogNearFadeInDistance;

        #region Built-in
        private void OnEnable()
        {
            Instances.Remove(this);
            Instances.Add(this);
        }

        private void OnDisable()
        {
            Instances.Remove(this);
        }
        #endregion

        /// <summary>Copies the values of this component into profile settings.</summary>
        internal void CopyTo(LoogaSkyFogSettings settings)
        {
            settings.fogDensity.Set(_fogDensity);
            settings.fogHeightFalloff.Set(_fogHeightFalloff);
            settings.startDistance.Set(_startDistance);
            settings.fogMaxOpacity.Set(_fogMaxOpacity);
            settings.ambientColorScale.Set(_skyAtmosphereAmbientContributionColorScale);
            settings.inscatteringLuminance.Set(_fogInscatteringLuminance);
        }
    }
}
