using System;
using UnityEngine;

namespace LoogaSoft.Lighting
{
    /// <summary>
    /// The wind of a scene without a Looga Terrain. A Looga Terrain has the same settings. See <see cref="VegetationWind"/>.
    /// </summary>
    [ExecuteAlways]
    [UnityEngine.Scripting.APIUpdating.MovedFrom(true, "LoogaSoft.Instancing", "LoogaSoft.Instancing", "VegetationWindField")]
    public sealed class VegetationWindField : MonoBehaviour
    {
        /// <summary>A bounded local direction override. The transform supplies its position and forward direction.</summary>
        [Serializable]
        public struct Volume
        {
            public Transform Transform;
            [Min(0.01f)] public float Radius;
            [Range(0, 1)] public float Influence;
        }

        [SerializeField] private Vector3 _direction = Vector3.right;
        [SerializeField, Range(0, 1)] private float _strength = 1;
        [SerializeField, Range(0, 1)] private float _gustAmplitude = 0.25f;
        [SerializeField, Min(0)] private float _gustFrequency = 0.5f;
        [SerializeField, Min(1), Tooltip("Distance between gust fronts in meters. The fronts travel downwind at " +
            "Gust Frequency x Gust Wavelength / 2 pi meters per second.")]
        private float _gustWavelength = 24;
        [SerializeField, Range(0, 1), Tooltip("Part of the trunk amplitude that bends steadily downwind. The rest sways.")]
        private float _lean = 0.5f;
        [SerializeField, Min(1), Tooltip("Size of a gust patch in meters. Patches are wider across the wind than along it.")]
        private float _gustSize = 80;
        [SerializeField, Range(0, 1), Tooltip("Share of the ground in a gust at one time. 0 = an even train of gust " +
            "fronts everywhere, with no calm areas.")]
        private float _gustCoverage = 0.35f;
        [SerializeField, Range(0, 1), Tooltip("Strength of the wave bands that roll downwind inside a gust, at Gust " +
            "Wavelength. 0 = each gust bends the plants evenly.")]
        private float _gustWaves = 0.35f;
        [SerializeField] private Volume[] _volumes = Array.Empty<Volume>();
        private readonly VegetationWind _wind = new();

        #region Built-in
        private void OnEnable()
        {
            WriteSettings(_wind.Settings);
            _wind.Start(this);
        }

        private void OnDisable()
        {
            _wind.Stop();
        }

        private void LateUpdate()
        {
            Publish();
        }
        #endregion

        /// <summary>Writes the values of this component to other settings.</summary>
        public void WriteSettings(VegetationWindSettings settings)
        {
            settings.Direction = _direction;
            settings.Strength = _strength;
            settings.GustAmplitude = _gustAmplitude;
            settings.GustFrequency = _gustFrequency;
            settings.GustWavelength = _gustWavelength;
            settings.Lean = _lean;
            settings.GustSize = _gustSize;
            settings.GustCoverage = _gustCoverage;
            settings.GustWaves = _gustWaves;
            settings.Volumes = _volumes;
        }

        /// <summary>Takes the values of other settings.</summary>
        public void ReadSettings(VegetationWindSettings settings)
        {
            Configure(settings.Direction, settings.Strength, settings.GustAmplitude, settings.GustFrequency, settings.Volumes);
            ConfigureWaves(settings.GustWavelength, settings.Lean);
            _gustSize = settings.GustSize;
            _gustCoverage = settings.GustCoverage;
            _gustWaves = settings.GustWaves;
            Publish();
        }

        /// <summary>Set world direction and bounded gust controls. This does not change source materials.</summary>
        public void Configure(Vector3 direction, float strength, float gustAmplitude, float gustFrequency, Volume[] volumes = null)
        {
            if (!Finite(direction) || !float.IsFinite(strength) || !float.IsFinite(gustAmplitude) || !float.IsFinite(gustFrequency))
            {
                throw new ArgumentException("Wind parameters must be finite.");
            }
            if (volumes != null && volumes.Length > 8)
            {
                throw new ArgumentException("A wind field supports at most eight local volumes.");
            }
            if (volumes != null)
            {
                foreach (var volume in volumes)
                {
                    if (!float.IsFinite(volume.Radius) || volume.Radius <= 0 || !float.IsFinite(volume.Influence))
                    {
                        throw new ArgumentException("Wind volume radius and influence must be finite.");
                    }
                }
            }
            _direction = direction;
            _strength = Mathf.Clamp01(strength);
            _gustAmplitude = Mathf.Clamp01(gustAmplitude);
            _gustFrequency = Mathf.Max(0, gustFrequency);
            _volumes = volumes == null ? Array.Empty<Volume>() : (Volume[])volumes.Clone();
            Publish();
        }

        /// <summary>Set the distance between gust fronts in meters and the steady downwind part of the trunk bend.</summary>
        public void ConfigureWaves(float gustWavelength, float lean)
        {
            if (!float.IsFinite(gustWavelength) || !float.IsFinite(lean))
            {
                throw new ArgumentException("Wave parameters must be finite.");
            }
            _gustWavelength = Mathf.Max(1, gustWavelength);
            _lean = Mathf.Clamp01(lean);
            Publish();
        }

        private void Publish()
        {
            WriteSettings(_wind.Settings);
            _wind.Update();
        }

        private static bool Finite(Vector3 value) => float.IsFinite(value.x) && float.IsFinite(value.y) && float.IsFinite(value.z);
    }
}
