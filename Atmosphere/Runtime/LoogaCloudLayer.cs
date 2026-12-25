using System;
using System.Collections.Generic;
using UnityEngine;

namespace LoogaSoft.Atmosphere
{
    /// <summary>
    /// A 2D cloud layer in the sky (the HDRP Cloud Layer method): a cloud map on a shell at a fixed altitude,
    /// lit by the sun through an assumed cloud thickness and seen through the atmosphere.
    /// It is a temporary sky element until the volumetric clouds of the atmosphere plan replace it.
    /// Without a cloud map, the layer uses a generated tileable Perlin-Worley map.
    /// </summary>
    [ExecuteAlways]
    [DisallowMultipleComponent]
    [AddComponentMenu("LoogaSoft/Atmosphere/Looga Cloud Layer")]
    public sealed class LoogaCloudLayer : MonoBehaviour
    {
        private static readonly List<LoogaCloudLayer> Instances = new List<LoogaCloudLayer>();

        [Header("Map")]
        [Tooltip("Optional tileable cloud map: R = density, G = detail. Empty = generated map.")]
        [SerializeField] private Texture2D _cloudMap;

        [Tooltip("Seed of the generated map. A different seed gives a different cloud pattern.")]
        [SerializeField] private int _seed = 1;

        [Header("Shape")]
        [Tooltip("Altitude of the cloud layer above the ground, in km.")]
        [Range(0.2f, 15f)]
        [SerializeField] private float _altitude = 2.5f;

        [Tooltip("Size of one map tile in km. Larger = larger cloud shapes.")]
        [Range(2f, 200f)]
        [SerializeField] private float _tileSize = 24f;

        [Tooltip("Fraction of the sky that clouds cover. 0 = clear, 1 = overcast.")]
        [Range(0f, 1f)]
        [SerializeField] private float _coverage = 0.45f;

        [Tooltip("Width of the cloud edge in map density. Small = hard edges.")]
        [Range(0.01f, 1f)]
        [SerializeField] private float _softness = 0.2f;

        [Tooltip("How much the detail channel erodes the cloud edges.")]
        [Range(0f, 1f)]
        [SerializeField] private float _detailStrength = 0.35f;

        [Tooltip("Detail tiles for each map tile. A whole number keeps the detail tileable.")]
        [Range(1, 16)]
        [SerializeField] private int _detailScale = 5;

        [Tooltip("Multiplies the cloud opacity. 0 = no clouds.")]
        [Range(0f, 1f)]
        [SerializeField] private float _opacity = 1f;

        [Header("Lighting")]
        [Tooltip("Assumed vertical thickness of the clouds in km. The sun light crosses it.")]
        [Range(0.05f, 5f)]
        [SerializeField] private float _thickness = 0.6f;

        [Tooltip("Extinction per km of a cloud at full density. Larger = darker cloud bases and more opaque clouds.")]
        [Range(0.1f, 50f)]
        [SerializeField] private float _densityPerKm = 8f;

        [Tooltip("Samples toward the sun for the cloud self-shadow.")]
        [Range(1, 16)]
        [SerializeField] private int _lightingSteps = 6;

        [Tooltip("Fraction of light that a cloud scatters. Water clouds are near 1.")]
        [Range(0f, 1f)]
        [SerializeField] private float _albedo = 0.9f;

        [Tooltip("Scales the approximate multiple scattering that lights the cloud from inside. 0 = single scattering.")]
        [Range(0f, 2f)]
        [SerializeField] private float _multipleScattering = 1f;

        [Tooltip("Forward scattering of the cloud phase. Larger = brighter silver lining toward the sun.")]
        [Range(0f, 0.95f)]
        [SerializeField] private float _forwardScattering = 0.6f;

        [ColorUsage(false, false)]
        [SerializeField] private Color _tint = Color.white;

        [Header("Motion")]
        [Tooltip("Wind speed at the cloud altitude in m/s.")]
        [Range(0f, 60f)]
        [SerializeField] private float _windSpeed = 8f;

        [Tooltip("Direction toward which the wind blows, in degrees from +x toward +z.")]
        [Range(0f, 360f)]
        [SerializeField] private float _windDirection = 45f;

        [Header("Horizon")]
        [Tooltip("The clouds fade out below this view elevation, as the sine of the angle. Hides map aliasing.")]
        [Range(0.005f, 0.3f)]
        [SerializeField] private float _horizonFade = 0.04f;

        private int _version;

        /// <summary>
        /// The cloud layer that the sky draws. It is the last enabled layer.
        /// </summary>
        public static LoogaCloudLayer Active => Instances.Count > 0 ? Instances[Instances.Count - 1] : null;

        public static event Action Changed;

        /// <summary>
        /// Changes when a setting that the generated map uses changes.
        /// </summary>
        public int MapVersion => _version;

        private static LoogaSkyCloudSettings Sky => LoogaSkyState.Current.Clouds;

        public Texture2D CloudMap => _cloudMap;
        public int Seed => _seed;
        public float Altitude => _altitude;
        public float TileSize => _tileSize;
        public float Coverage => Sky.coverage.Or(_coverage);
        public float Softness => Sky.softness.Or(_softness);
        public float DetailStrength => _detailStrength;
        public int DetailScale => _detailScale;
        public float Opacity => Sky.opacity.Or(_opacity);
        public float Thickness => _thickness;
        public float DensityPerKm => Sky.densityPerKm.Or(_densityPerKm);
        public int LightingSteps => _lightingSteps;
        public float Albedo => _albedo;
        public float MultipleScattering => _multipleScattering;
        public float ForwardScattering => _forwardScattering;
        public Color Tint => Sky.tint.Or(_tint);
        public float HorizonFade => _horizonFade;

        /// <summary>
        /// Wind velocity in km/s on the cloud plane (x, z).
        /// </summary>
        public Vector2 WindVelocity
        {
            get
            {
                float radians = _windDirection * Mathf.Deg2Rad;
                return new Vector2(Mathf.Cos(radians), Mathf.Sin(radians)) * (_windSpeed * 0.001f);
            }
        }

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
            NotifyChanged();
        }
        #endregion

        /// <summary>Copies the values of this component into profile settings.</summary>
        internal void CopyTo(LoogaSkyCloudSettings settings)
        {
            settings.coverage.Set(_coverage);
            settings.softness.Set(_softness);
            settings.opacity.Set(_opacity);
            settings.densityPerKm.Set(_densityPerKm);
            settings.tint.Set(_tint);
        }

        private void NotifyChanged()
        {
            _version++;
            Changed?.Invoke();
        }
    }
}
