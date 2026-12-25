using System;
using System.Collections.Generic;
using UnityEngine;
using UnityEngine.Rendering;

namespace LoogaSoft.Atmosphere
{
    /// <summary>
    /// A named moment of the day. It changes only the values that are set in it. The other values stay at the base.
    /// </summary>
    [Serializable]
    public sealed class LoogaSkyTimeKey
    {
        public string name = "New Key";

        [Tooltip("Local time of day in hours. 12 = the highest sun.")]
        [Range(0f, 24f)]
        public float hour = 12f;

        public LoogaSkySettings settings = new LoogaSkySettings();

        [Tooltip("Optional post-processing for this time, for example the exposure range. It changes only values that the " +
            "base post-processing profile also overrides.")]
        public VolumeProfile postProcessing;
    }

    /// <summary>
    /// A sky for <see cref="LoogaSky"/>: the path of the sun, the base values of the sky modules and the changes over
    /// the day. The same profile, time and motion clock always give the same sky.
    /// </summary>
    [CreateAssetMenu(fileName = "Looga Sky Profile", menuName = "LoogaSoft/Atmosphere/Looga Sky Profile")]
    public sealed class LoogaSkyProfile : ScriptableObject
    {
        public const float HoursPerDay = 24f;

        [Tooltip("The time of day moves the sun. Off = the sun light keeps its own direction at every time.")]
        [SerializeField] private bool _sunFollowsTime = true;

        [Tooltip("Height of the sun above the horizon at 12:00, in degrees. An axis tilt of the observer changes it over the year.")]
        [Range(1f, 90f)]
        [SerializeField] private float _noonElevation = 55f;

        [Tooltip("Compass direction of the sun at 12:00, in degrees. 0 = north (+Z), 90 = east (+X), 180 = south.")]
        [Range(0f, 360f)]
        [SerializeField] private float _noonAzimuth = 180f;

        [SerializeField] private List<LoogaSkyBody> _bodies = new List<LoogaSkyBody>();

        // The body that the player stands on. 0 = no body: the sky has no orbits.
        [SerializeField] private int _observerId;

        [Tooltip("Number of stars. The list goes from bright to dim, so more stars add only dimmer ones.")]
        [Range(100, 50000)]
        [SerializeField] private int _starCount = 10000;

        [Tooltip("A different seed gives different stars.")]
        [SerializeField] private int _starSeed = 1;

        [Tooltip("Width of a star in degrees. Bright stars are up to 1.7 times as wide. A star is never drawn thinner than " +
            "about 1.6 pixels.")]
        [Range(0.01f, 0.5f)]
        [SerializeField] private float _starSize = 0.1f;

        [Tooltip("Optional own star band. Empty = a generated one.")]
        [SerializeField] private Cubemap _starBandTexture;

        [SerializeField] private LoogaSkyCloudField _cloudField = new LoogaSkyCloudField();

        [SerializeField] private LoogaSkySettings _baseSettings = new LoogaSkySettings();

        [Tooltip("Optional post-processing of this sky, for example the exposure range.")]
        [SerializeField] private VolumeProfile _basePostProcessing;

        [SerializeField] private List<LoogaSkyTimeKey> _timeKeys = new List<LoogaSkyTimeKey>();

        /// <summary>Raised when a value of any profile changes in the editor, or after <see cref="NotifyChanged"/>.</summary>
        public static event Action<LoogaSkyProfile> Changed;

        public bool SunFollowsTime
        {
            get => _sunFollowsTime;
            set => _sunFollowsTime = value;
        }

        public float NoonElevation => _noonElevation;
        public float NoonAzimuth => _noonAzimuth;

        /// <summary>The planets, moons, stations and other bodies of the sky.</summary>
        public IReadOnlyList<LoogaSkyBody> Bodies => _bodies;

        /// <summary>The id of the body that the player stands on, or 0.</summary>
        public int ObserverId
        {
            get => _observerId;
            set => _observerId = value;
        }

        public int StarCount => _starCount;
        public int StarSeed => _starSeed;

        /// <summary>Width of a star in degrees.</summary>
        public float StarSize
        {
            get => _starSize;
            set => _starSize = Mathf.Clamp(value, 0.01f, 0.5f);
        }

        public Cubemap StarBandTexture => _starBandTexture;

        /// <summary>Place, size and wind of the volumetric clouds.</summary>
        public LoogaSkyCloudField CloudField => _cloudField;

        public LoogaSkySettings BaseSettings => _baseSettings;
        public VolumeProfile BasePostProcessing => _basePostProcessing;

        /// <summary>The time keys. Their order in the list does not matter.</summary>
        public List<LoogaSkyTimeKey> TimeKeys => _timeKeys;

        #region Built-in
        private void OnValidate()
        {
            NotifyChanged();
        }
        #endregion

        /// <summary>Tells the sky that code changed this profile.</summary>
        public void NotifyChanged()
        {
            Changed?.Invoke(this);
        }

        #region Sun
        /// <summary>Sets the place of the sun at 12:00.</summary>
        public void SetNoonSun(float elevation, float azimuth)
        {
            _noonElevation = Mathf.Clamp(elevation, 1f, 90f);
            _noonAzimuth = Mathf.Repeat(azimuth, 360f);
        }

        /// <summary>Returns the unit direction of an elevation and a compass direction in degrees.</summary>
        public static Vector3 GetDirection(float elevation, float azimuth)
        {
            float elevationRadians = elevation * Mathf.Deg2Rad;
            float azimuthRadians = azimuth * Mathf.Deg2Rad;
            float horizontal = Mathf.Cos(elevationRadians);
            return new Vector3(Mathf.Sin(azimuthRadians) * horizontal, Mathf.Sin(elevationRadians),
                Mathf.Cos(azimuthRadians) * horizontal);
        }
        #endregion

        #region Bodies
        /// <summary>Adds a body and gives it an id.</summary>
        public LoogaSkyBody AddBody(string bodyName, LoogaSkyBodyLook look)
        {
            int id = 1;
            foreach (LoogaSkyBody other in _bodies)
            {
                id = Mathf.Max(id, other.id + 1);
            }

            var body = new LoogaSkyBody { name = bodyName, look = look, id = id };
            _bodies.Add(body);
            return body;
        }

        /// <summary>Removes a body. Bodies that orbit it then orbit its parent.</summary>
        public void RemoveBody(LoogaSkyBody body)
        {
            if (!_bodies.Remove(body)) return;

            foreach (LoogaSkyBody other in _bodies)
            {
                if (other.parentId == body.id)
                {
                    other.parentId = body.parentId;
                }
            }

            if (_observerId == body.id)
            {
                _observerId = 0;
            }
        }

        /// <summary>Returns the body with an id, or null.</summary>
        public LoogaSkyBody FindBody(int id)
        {
            if (id == LoogaSkyBody.NoParent) return null;

            for (int index = 0; index < _bodies.Count; index++)
            {
                if (_bodies[index] != null && _bodies[index].id == id) return _bodies[index];
            }

            return null;
        }
        #endregion

        #region Time Keys
        /// <summary>
        /// Finds the time keys before and after an hour. Both are null without keys. The day is a circle: after the
        /// last key comes the first key of the next day.
        /// </summary>
        public void GetKeys(float hour, out LoogaSkyTimeKey from, out LoogaSkyTimeKey to, out float weight)
        {
            from = null;
            to = null;
            weight = 0f;
            float smallestBefore = float.MaxValue;
            float smallestAfter = float.MaxValue;
            for (int index = 0; index < _timeKeys.Count; index++)
            {
                LoogaSkyTimeKey key = _timeKeys[index];
                if (key == null) continue;

                float before = Mathf.Repeat(hour - key.hour, HoursPerDay);
                if (before < smallestBefore)
                {
                    smallestBefore = before;
                    from = key;
                }

                // A key at this hour is the key before it. As the next key it is one full day away.
                float after = HoursPerDay - before;
                if (after < smallestAfter)
                {
                    smallestAfter = after;
                    to = key;
                }
            }

            if (from != null && from != to)
            {
                weight = smallestBefore / Mathf.Max(smallestBefore + smallestAfter, 1e-5f);
            }
        }
        #endregion
    }
}
