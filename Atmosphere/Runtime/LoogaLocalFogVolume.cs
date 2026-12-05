using System.Collections.Generic;
using UnityEngine;

namespace LoogaSoft.Atmosphere
{
    /// <summary>
    /// A local pocket of fog (the Unreal Local Fog Volume): a sphere with a radial density and a height density. The
    /// volumetric fog lights it with the shadowed sun near the camera (light shafts); further away it is evaluated
    /// analytically, without shadows. The sphere radius is 5 m times the largest scale axis of this transform. The
    /// height density follows the up axis of this transform. Densities are extinctions per m.
    /// </summary>
    [ExecuteAlways]
    [AddComponentMenu("LoogaSoft/Atmosphere/Looga Local Fog Volume")]
    public sealed class LoogaLocalFogVolume : MonoBehaviour
    {
        /// <summary>
        /// Radius in m of the sphere at scale 1 (Unreal 500 cm).
        /// </summary>
        public const float BaseRadius = 5f;

        private static readonly List<LoogaLocalFogVolume> Instances = new List<LoogaLocalFogVolume>();

        [Header("Radial Fog")]
        [Tooltip("Extinction per m at the centre. It falls to 0 at the sphere edge.")]
        [Min(0f)]
        [SerializeField] private float _radialFogDensity = 1f;

        [Header("Height Fog")]
        [Tooltip("Extinction per m at the height offset. It falls with height along the up axis of this transform.")]
        [Min(0f)]
        [SerializeField] private float _heightFogDensity = 1f;

        [Tooltip("How fast the height density falls (Unreal scale: x 0.01 per sphere radius). 1000 = 1/e every " +
            "tenth of the radius.")]
        [Min(1f)]
        [SerializeField] private float _heightFogFalloff = 1000f;

        [Tooltip("Height of the height density reference, in sphere radii from the centre.")]
        [Range(-2f, 2f)]
        [SerializeField] private float _heightFogOffset;

        [Header("Shading")]
        [Tooltip("Forward scattering beyond the volumetric fog range. 0 = even in all directions.")]
        [Range(0f, 0.999f)]
        [SerializeField] private float _scatteringDistribution = 0.2f;

        [Tooltip("Colour of the light that the fog scatters.")]
        [ColorUsage(false, false)]
        [SerializeField] private Color _albedo = Color.white;

        [Tooltip("Light that the fog emits for each unit of extinction, in Unity light units.")]
        [ColorUsage(false, true)]
        [SerializeField] private Color _emissive = Color.black;

        [Tooltip("Distance in m from the camera before this volume shows.")]
        [Min(0f)]
        [SerializeField] private float _startDistance;

        /// <summary>
        /// The enabled volumes.
        /// </summary>
        public static IReadOnlyList<LoogaLocalFogVolume> All => Instances;

        public float RadialFogDensity => _radialFogDensity;
        public float HeightFogDensity => _heightFogDensity;
        public float HeightFogFalloff => _heightFogFalloff;
        public float HeightFogOffset => _heightFogOffset;
        public float ScatteringDistribution => _scatteringDistribution;
        public Color Albedo => _albedo;
        public Color Emissive => _emissive;
        public float StartDistance => _startDistance;

        /// <summary>
        /// World radius of the sphere in m.
        /// </summary>
        public float Radius
        {
            get
            {
                Vector3 scale = transform.lossyScale;
                return BaseRadius * Mathf.Max(Mathf.Abs(scale.x), Mathf.Max(Mathf.Abs(scale.y), Mathf.Abs(scale.z)));
            }
        }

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

        private void OnDrawGizmosSelected()
        {
            Gizmos.color = new Color(0.8f, 0.85f, 0.9f, 0.6f);
            Gizmos.DrawWireSphere(transform.position, Radius);
        }
        #endregion
    }
}
