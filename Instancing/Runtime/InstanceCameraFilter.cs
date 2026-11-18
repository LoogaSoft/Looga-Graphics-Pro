using UnityEngine;

namespace LoogaSoft.Instancing
{
    /// <summary>
    /// Reduces the instances that the camera on this object draws, for example for a planar reflection camera.
    /// Only the camera views of this camera change. Shadow views and other cameras keep all instances.
    /// </summary>
    [AddComponentMenu("Looga/Instancing/Instance Camera Filter")]
    [DisallowMultipleComponent, RequireComponent(typeof(Camera))]
    public sealed class InstanceCameraFilter : MonoBehaviour
    {
        [Tooltip("Skips the populations with Decorative quality, for example terrain detail grass and plants.")]
        [SerializeField] private bool _skipDecorative = true;
        [Tooltip("Skips instances whose projected bound diameter is smaller than this many pixels. " +
                 "0 = only the minimum of the population quality.")]
        [SerializeField, Min(0f)] private float _minimumPixels = 16f;
        [Tooltip("Skips instances farther from the camera than this, in meters. 0 = the population view distance.")]
        [SerializeField, Min(0f)] private float _maximumDistance;

        /// <summary>True when the camera skips the populations with Decorative quality.</summary>
        public bool SkipDecorative
        {
            get => _skipDecorative;
            set => _skipDecorative = value;
        }

        /// <summary>Smallest projected bound diameter in pixels that the camera draws.</summary>
        public float MinimumPixels
        {
            get => _minimumPixels;
            set => _minimumPixels = Mathf.Max(0f, value);
        }

        /// <summary>Largest camera distance of the instances that the camera draws, in meters. 0 = no limit.</summary>
        public float MaximumDistance
        {
            get => _maximumDistance;
            set => _maximumDistance = Mathf.Max(0f, value);
        }
    }
}
