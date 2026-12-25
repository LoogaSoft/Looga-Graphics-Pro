using System;
using System.Collections.Generic;
using UnityEngine;

namespace LoogaSoft.Atmosphere
{
    /// <summary>
    /// What moves the time of day.
    /// </summary>
    public enum LoogaSkyTimeMode
    {
        /// <summary>The time stays until code or the inspector changes it.</summary>
        Fixed = 0,

        /// <summary>The time runs by itself while the game runs.</summary>
        Running = 1
    }

    /// <summary>
    /// The sky of a scene: one profile and one time of day. It evaluates the profile and gives the result to the sky
    /// components (<see cref="LoogaSkyState"/>). It turns the sun light, but it writes no settings into the components.
    /// The sky depends only on the profile, the time of day and the motion clock. A networked game sends these values
    /// and calls <see cref="SetTime"/> and <see cref="SetMotionClock"/>, so all players see the same sky.
    /// </summary>
    [ExecuteAlways]
    [DisallowMultipleComponent]
    [DefaultExecutionOrder(-200)]
    [AddComponentMenu("LoogaSoft/Atmosphere/Looga Sky")]
    public sealed class LoogaSky : MonoBehaviour
    {
        // A smaller turn (in radians) is not written, so rounding does not redraw the cached shadows.
        // Quaternion.Angle is not used for this test: it returns 0 below about 0.16 degrees.
        private const float SunTurnTolerance = 1e-5f;

        private static readonly List<LoogaSky> Instances = new List<LoogaSky>();

        [Tooltip("The sky that this scene shows. Without a profile every sky component uses its own values.")]
        [SerializeField] private LoogaSkyProfile _profile;

        [SerializeField] private LoogaSkyTimeMode _timeMode = LoogaSkyTimeMode.Fixed;

        [Tooltip("Local time of day in hours. 12 = the highest sun.")]
        [Range(0f, 24f)]
        [SerializeField] private float _hour = 12f;

        [Tooltip("Day of the sky clock. It moves the orbits.")]
        [SerializeField] private int _day;

        [Tooltip("Real minutes for a full day of 24 hours (Running). A running sun redraws the shadows in every frame.")]
        [Min(0.1f)]
        [SerializeField] private float _minutesPerDay = 60f;

        [Tooltip("Priority of the post-processing that the profile sets, against other Volumes in the scene.")]
        [SerializeField] private float _postProcessingPriority = 100f;

        private readonly LoogaSkyPostProcessing _postProcessing = new LoogaSkyPostProcessing();
        private double _motionOffset;

        /// <summary>Raised after the sky changed. The editor draws a few frames then, so the new ambient light shows.</summary>
        internal static event Action Applied;

        /// <summary>The sky that renders. It is the last enabled sky.</summary>
        public static LoogaSky Active => Instances.Count > 0 ? Instances[Instances.Count - 1] : null;

        /// <summary>
        /// Seconds for everything that moves with the wind. It runs on when the time of day is fixed.
        /// </summary>
        public static double MotionTime => LocalClock + (Active != null ? Active._motionOffset : 0.0);

        public LoogaSkyProfile Profile
        {
            get => _profile;
            set
            {
                if (_profile == value) return;

                _profile = value;
                Apply();
            }
        }

        public LoogaSkyTimeMode TimeMode
        {
            get => _timeMode;
            set => _timeMode = value;
        }

        /// <summary>Local time of day in hours, from 0 to 24.</summary>
        public float Hour => _hour;

        /// <summary>Day of the sky clock.</summary>
        public int Day => _day;

        public float MinutesPerDay
        {
            get => _minutesPerDay;
            set => _minutesPerDay = Mathf.Max(0.1f, value);
        }

        public float PostProcessingPriority => _postProcessingPriority;

        private static double LocalClock => Application.isPlaying ? Time.timeAsDouble : Time.realtimeSinceStartupAsDouble;

        #region Built-in
        private void OnEnable()
        {
            Instances.Remove(this);
            Instances.Add(this);
            LoogaSkyProfile.Changed += OnProfileChanged;
            Apply();
        }

        private void OnDisable()
        {
            Instances.Remove(this);
            LoogaSkyProfile.Changed -= OnProfileChanged;
            _postProcessing.Dispose();
            if (Active != null)
            {
                Active.Apply();
            }
            else
            {
                LoogaSkyState.Current.Evaluate(null, 0f);
                LoogaSkyState.Current.EvaluateBodies(null, 0.0, 0f);
                LoogaSkyState.Current.EvaluateEclipse(Vector3.up, 0f);
                LoogaSkyAtmosphere.NotifySkyChanged();
            }
        }

        private void OnValidate()
        {
            if (isActiveAndEnabled)
            {
                Apply();
            }
        }

        private void Update()
        {
            if (_timeMode == LoogaSkyTimeMode.Running && Application.isPlaying)
            {
                SetTime(_hour + Time.deltaTime * LoogaSkyProfile.HoursPerDay / (_minutesPerDay * 60f));
            }
        }
        #endregion

        /// <summary>Sets the local time of day in hours. 12 = the highest sun. Values past 24 start a new day.</summary>
        public void SetTime(float hour)
        {
            // 24 stays 24, so the slider can reach its end.
            if (hour < 0f || hour > LoogaSkyProfile.HoursPerDay)
            {
                int days = Mathf.FloorToInt(hour / LoogaSkyProfile.HoursPerDay);
                _day += days;
                hour -= days * LoogaSkyProfile.HoursPerDay;
            }

            _hour = hour;
            Apply();
        }

        /// <summary>Sets the day, which moves the orbits, and the local time of day in hours.</summary>
        public void SetTime(int day, float hour)
        {
            _day = day;
            SetTime(hour);
        }

        /// <summary>
        /// Sets the clock for the wind, for example to the time of the server. It runs on from there.
        /// </summary>
        public void SetMotionClock(double seconds)
        {
            _motionOffset = seconds - LocalClock;
        }

        /// <summary>Evaluates the profile at the current time and updates the sky.</summary>
        public void Apply()
        {
            if (Active != this) return;

            bool lightChanged = LoogaSkyState.Current.Evaluate(_profile, _hour);
            LoogaSkyState.Current.EvaluateBodies(_profile, _day, _hour);
            LoogaDirectionalLight turnedSun = TurnSun();
            lightChanged |= EvaluateEclipse();
            // The sun light and the lookup textures update at once. The other components read the state when they render.
            if (lightChanged)
            {
                LoogaSkyAtmosphere.NotifySkyChanged();
            }
            else if (turnedSun != null)
            {
                turnedSun.ApplyToLight();
            }

            LoogaSkyTimeKey from = null;
            LoogaSkyTimeKey to = null;
            float weight = 0f;
            if (_profile != null) _profile.GetKeys(_hour, out from, out to, out weight);
            _postProcessing.Evaluate(this, _profile != null ? _profile.BasePostProcessing : null, from?.postProcessing,
                to?.postProcessing, weight);

            // A jump in time captures the ambient light at once. A running time uses the normal time-sliced capture.
            if (_timeMode != LoogaSkyTimeMode.Running && LoogaSkyLight.Active != null)
            {
                LoogaSkyLight.Active.RecaptureSky();
            }

            Applied?.Invoke();
        }

        /// <summary>
        /// Copies the values of the active sky components into a profile, with the sun at its place at 12:00.
        /// </summary>
        internal static void CaptureScene(LoogaSkyProfile profile)
        {
            LoogaSkySettings settings = profile.BaseSettings;
            LoogaDirectionalLight sun = LoogaDirectionalLight.ActiveSun;
            if (sun != null)
            {
                sun.CopyTo(settings.sun);
                Vector3 direction = sun.DirectionToSun;
                float elevation = Mathf.Asin(Mathf.Clamp(direction.y, -1f, 1f)) * Mathf.Rad2Deg;
                float azimuth = Mathf.Atan2(direction.x, direction.z) * Mathf.Rad2Deg;
                // Rounding removes the float noise of the direction. The change is below the sun turn tolerance.
                profile.SetNoonSun(RoundAngle(elevation), RoundAngle(azimuth));
            }

            if (LoogaSkyAtmosphere.Active != null) LoogaSkyAtmosphere.Active.CopyTo(settings.atmosphere);
            if (LoogaHeightFog.Active != null) LoogaHeightFog.Active.CopyTo(settings.fog);
            if (LoogaSkyLight.Active != null) LoogaSkyLight.Active.CopyTo(settings.ambient);
            if (LoogaCloudLayer.Active != null) LoogaCloudLayer.Active.CopyTo(settings.clouds);
        }

        private static bool EvaluateEclipse()
        {
            LoogaDirectionalLight sun = LoogaDirectionalLight.ActiveSun;
            if (sun == null) return false;

            return LoogaSkyState.Current.EvaluateEclipse(sun.DirectionToSun, 0.5f * sun.SourceAngle * Mathf.Deg2Rad);
        }

        private static float RoundAngle(float degrees)
        {
            return Mathf.Round(degrees * 10000f) / 10000f;
        }

        // Returns the sun light when it turned.
        private LoogaDirectionalLight TurnSun()
        {
            if (_profile == null || !_profile.SunFollowsTime) return null;

            LoogaDirectionalLight sun = LoogaDirectionalLight.ActiveSun;
            if (sun == null) return null;

            Vector3 toSun = LoogaSkyState.Current.SunDirection;
            float elevation = Mathf.Asin(Mathf.Clamp(toSun.y, -1f, 1f)) * Mathf.Rad2Deg;
            float azimuth = Mathf.Atan2(toSun.x, toSun.z) * Mathf.Rad2Deg;
            // The light shines away from the sun.
            Quaternion rotation = Quaternion.Euler(elevation, azimuth + 180f, 0f);
            Vector3 turn = rotation * Vector3.forward - sun.transform.forward;
            if (turn.sqrMagnitude <= SunTurnTolerance * SunTurnTolerance) return null;

            sun.transform.rotation = rotation;
            return sun;
        }

        private void OnProfileChanged(LoogaSkyProfile profile)
        {
            if (profile == _profile)
            {
                Apply();
            }
        }
    }
}
