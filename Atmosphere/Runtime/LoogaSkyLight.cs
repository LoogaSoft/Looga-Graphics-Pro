using System.Collections.Generic;
using UnityEngine;
using UnityEngine.Rendering;

namespace LoogaSoft.Atmosphere
{
    /// <summary>
    /// What the sky light capture shows below the horizon.
    /// </summary>
    public enum LoogaSkyLightLowerHemisphere
    {
        /// <summary>Black, as the Unreal Sky Light default. Down-facing surfaces then need GI.</summary>
        Black = 0,

        /// <summary>The ground lit by the sun and the sky, as the HDRP Physically Based Sky.</summary>
        LitGround = 1
    }

    /// <summary>
    /// Real-time sky light (the Unreal Sky Light with Real Time Capture): the sky of the active
    /// <see cref="LoogaSkyAtmosphere"/> becomes the scene ambient light (RenderSettings.ambientProbe) and the sky
    /// reflection. The sun disk is not captured: the sun light itself is the sun.
    /// The original ambient probe comes back when the component is disabled. The scene ambient intensity does not
    /// scale the captured sky: the sky light intensity is its only scale.
    /// </summary>
    [ExecuteAlways]
    [DisallowMultipleComponent]
    [AddComponentMenu("LoogaSoft/Atmosphere/Looga Sky Light")]
    public sealed class LoogaSkyLight : MonoBehaviour
    {
        private static readonly List<LoogaSkyLight> Instances = new List<LoogaSkyLight>();

        [Header("Capture")]
        [Tooltip("Captures the sky continuously. Off = the scene keeps its own ambient light and reflection.")]
        [SerializeField] private bool _realTimeCapture = true;

        [Tooltip("Frames between two captures. 1 = every frame.")]
        [Range(1, 60)]
        [SerializeField] private int _updateInterval = 1;

        [Tooltip("Frames between two captures while the sun, the atmosphere and the camera height do not change, for " +
                 "example at a fixed time of day. The clouds still move, so the light follows them at this interval.")]
        [Range(1, 240)]
        [SerializeField] private int _steadyInterval = 30;

        [Header("Light")]
        [Tooltip("Multiplies the ambient light and the sky reflection. 1 = physically based.")]
        [Min(0f)]
        [SerializeField] private float _intensity = 1f;

        [Tooltip("What the capture shows below the horizon. Lit Ground gives down-facing and shaded surfaces " +
                 "the light that the ground reflects.")]
        [SerializeField] private LoogaSkyLightLowerHemisphere _lowerHemisphere = LoogaSkyLightLowerHemisphere.LitGround;

        [Tooltip("Ground colour of the lit lower hemisphere. Use the mean albedo of the terrain.")]
        [ColorUsage(false, false)]
        [SerializeField] private Color _groundAlbedo = new Color(0.48f, 0.48f, 0.48f);

        [Tooltip("Multiplies the sky light that the volumetric fog scatters.")]
        [Min(0f)]
        [SerializeField] private float _volumetricScatteringIntensity = 1f;

        [Header("Quality")]
        [Tooltip("GGX samples for each texel of the roughest sky reflection mip. Sharper mips use fewer.")]
        [Range(8, 256)]
        [SerializeField] private int _reflectionSamples = 64;

        // The ambient probe of the scene before the first capture. It comes back on disable.
        [SerializeField, HideInInspector] private float[] _restoreProbe;

        private bool _recaptureRequested = true;

        /// <summary>
        /// The sky light that captures the sky. It is the last enabled sky light.
        /// </summary>
        public static LoogaSkyLight Active => Instances.Count > 0 ? Instances[Instances.Count - 1] : null;

        public bool RealTimeCapture => _realTimeCapture;
        public int UpdateInterval => Mathf.Max(1, _updateInterval);
        public int SteadyInterval => Mathf.Max(UpdateInterval, _steadyInterval);
        public float Intensity => LoogaSkyState.Current.Ambient.intensity.Or(_intensity);
        public float VolumetricScatteringIntensity => _volumetricScatteringIntensity;
        public LoogaSkyLightLowerHemisphere LowerHemisphere => _lowerHemisphere;
        public int ReflectionSamples => _reflectionSamples;

        /// <summary>
        /// Linear ground albedo of the lit lower hemisphere.
        /// </summary>
        public Vector3 GroundAlbedo
        {
            get
            {
                Color linear = LoogaSkyState.Current.Ambient.groundAlbedo.Or(_groundAlbedo).linear;
                return new Vector3(linear.r, linear.g, linear.b);
            }
        }

        #region Built-in
        private void OnEnable()
        {
            if (_restoreProbe == null || _restoreProbe.Length != 27)
            {
                // The getter returns the stored probe times the ambient intensity: store the stored value.
                _restoreProbe = ToArray(RenderSettings.ambientProbe * (1f / GetAmbientIntensityScale()));
            }

            Instances.Remove(this);
            Instances.Add(this);
        }

        private void OnValidate()
        {
            RecaptureSky();
        }

        private void OnDisable()
        {
            Instances.Remove(this);
            if (Instances.Count == 0 && _restoreProbe != null && _restoreProbe.Length == 27)
            {
                RenderSettings.ambientProbe = FromArray(_restoreProbe);
            }
        }
        #endregion

        #region Capture
        /// <summary>
        /// Captures the sky at the next render of a Game or Scene camera, also within the same frame and between
        /// update intervals (the Unreal Sky Light RecaptureSky).
        /// </summary>
        public void RecaptureSky()
        {
            _recaptureRequested = true;
        }

        internal bool ConsumeRecaptureRequest()
        {
            bool requested = _recaptureRequested;
            _recaptureRequested = false;
            return requested;
        }
        #endregion

        /// <summary>Copies the values of this component into profile settings.</summary>
        internal void CopyTo(LoogaSkyAmbientSettings settings)
        {
            settings.intensity.Set(_intensity);
            settings.groundAlbedo.Set(_groundAlbedo);
        }

        #region Probe
        /// <summary>
        /// Applies a captured probe as the scene ambient light, if this sky light is still the active one.
        /// </summary>
        internal void ApplyProbe(SphericalHarmonicsL2 probe)
        {
            if (Active != this || !_realTimeCapture) return;

            // Unity multiplies the stored probe by the scene ambient intensity. The sky light intensity is the only
            // scale of the captured sky, so the stored probe divides that factor out.
            RenderSettings.ambientProbe = probe * (Intensity / GetAmbientIntensityScale());
        }

        /// <summary>
        /// The factor that Unity applies to the stored ambient probe: the scene ambient intensity in linear space.
        /// </summary>
        private static float GetAmbientIntensityScale()
        {
            return Mathf.Max(Mathf.GammaToLinearSpace(RenderSettings.ambientIntensity), 1e-4f);
        }

        private static float[] ToArray(SphericalHarmonicsL2 probe)
        {
            var values = new float[27];
            for (int channel = 0; channel < 3; channel++)
            {
                for (int coefficient = 0; coefficient < 9; coefficient++)
                {
                    values[channel * 9 + coefficient] = probe[channel, coefficient];
                }
            }

            return values;
        }

        private static SphericalHarmonicsL2 FromArray(float[] values)
        {
            var probe = new SphericalHarmonicsL2();
            for (int channel = 0; channel < 3; channel++)
            {
                for (int coefficient = 0; coefficient < 9; coefficient++)
                {
                    probe[channel, coefficient] = values[channel * 9 + coefficient];
                }
            }

            return probe;
        }
        #endregion
    }
}
