using UnityEngine;

namespace LoogaSoft.VirtualGeometry
{
    /// <summary>
    /// Keeps the shadows of swaying plants still while one camera moves fast (VgCameraRenderer.HoldShadowsWhenFast). The plants keep
    /// swaying, and each pixel takes the shadow of its place in the rest pose (LoogaVgShadowPose.hlsl). So a plant that comes near a fast
    /// camera redraws no stored shadow.
    /// <para>
    /// The start has three steps. First the shadows move to the rest pose (<see cref="Motion"/>). Then the state waits. Then the plants go
    /// into the stored shadows, patch by patch (<see cref="Moving"/>). A shadow has the same shape in both places at that moment. The
    /// end takes the same steps back, and each step can turn around.
    /// </para>
    /// </summary>
    internal sealed class VgShadowHold
    {
        /// <summary>The seconds in which the shadows go to the rest pose, or back to the pose of the leaves.</summary>
        internal const float FadeSeconds = 0.3f;
        /// <summary>The seconds between the two other steps: the stored shadows of the last patch need some frames.</summary>
        internal const float WaitSeconds = 0.15f;
        /// <summary>The seconds in which all patches go into the stored shadows, or out of them.</summary>
        internal const float SpreadSeconds = 0.4f;
        // The speed is the way over this time, so an uneven frame does not change the state.
        internal const float WindowSeconds = 0.1f;
        // The windows in a row that start and end the fast state. One jump of the camera is in one window only.
        private const int FastWindows = 2;
        private const int SlowWindows = 3;
        // The fast state ends below this share of the speed that starts it.
        internal const float LeaveShare = 0.75f;
        // A faster step in one frame is a camera cut, in meters per second.
        internal const float CutSpeed = 1000f;
        // A long frame does not skip a step.
        private const float MaximumStep = 0.05f;
        private const float TotalSeconds = FadeSeconds + WaitSeconds + SpreadSeconds;

        private bool _hasPosition;
        private Vector3 _position;
        private double _time;
        private float _way;
        private float _wayTime;
        private int _windows;
        // Seconds in the three steps: 0 the shadows sway, TotalSeconds they all stand still in the stored shadows.
        private float _progress;

        /// <summary>True while the camera moves fast.</summary>
        public bool IsFast { get; private set; }

        /// <summary>The camera speed of the last window, in meters per second.</summary>
        public float Speed { get; private set; }

        /// <summary>The share of the wind motion in the shadows: 1 the pose of the leaves, 0 the rest pose.</summary>
        public float Motion => Mathf.SmoothStep(1f, 0f, _progress / FadeSeconds);

        /// <summary>The share of the patches whose shadows can draw each frame. Below 1 only while <see cref="Motion"/> is 0.</summary>
        public float Moving => _progress >= TotalSeconds ? 0f :
            1f - Mathf.Clamp01((_progress - FadeSeconds - WaitSeconds) / SpreadSeconds);

        /// <summary>Takes the camera position of a frame.</summary>
        /// <param name="position">The world position of the camera.</param>
        /// <param name="time">The unscaled time in seconds. A second call with the same time changes nothing.</param>
        /// <param name="enabled">False: the shadows go back to the pose of the leaves at any speed.</param>
        /// <param name="fastSpeed">The camera speed that starts the hold, in meters per second.</param>
        public void Update(Vector3 position, double time, bool enabled, float fastSpeed)
        {
            float elapsed = (float)(time - _time);
            if (_hasPosition && elapsed <= 0f) return;

            if (_hasPosition)
            {
                MeasureSpeed((position - _position).magnitude, elapsed, fastSpeed);
                float step = Mathf.Min(elapsed, MaximumStep);
                _progress = Mathf.Clamp(_progress + (enabled && IsFast ? step : -step), 0f, TotalSeconds);
            }
            _hasPosition = true;
            _position = position;
            _time = time;
        }

        /// <summary>Lets the shadows sway at once. For a camera that cannot give a pixel the shadow of its rest pose.</summary>
        public void Reset()
        {
            _hasPosition = false;
            _way = 0f;
            _wayTime = 0f;
            _windows = 0;
            _progress = 0f;
            IsFast = false;
            Speed = 0f;
        }

        private void MeasureSpeed(float distance, float elapsed, float fastSpeed)
        {
            if (distance > CutSpeed * elapsed) return;

            _way += distance;
            _wayTime += elapsed;
            if (_wayTime < WindowSeconds) return;

            Speed = _way / _wayTime;
            _way = 0f;
            _wayTime = 0f;
            bool changes = IsFast ? Speed < fastSpeed * LeaveShare : Speed >= fastSpeed;
            _windows = changes ? _windows + 1 : 0;
            if (_windows < (IsFast ? SlowWindows : FastWindows)) return;

            IsFast = !IsFast;
            _windows = 0;
        }
    }
}
