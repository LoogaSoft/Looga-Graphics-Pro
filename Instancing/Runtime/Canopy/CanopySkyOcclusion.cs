using UnityEngine;

namespace LoogaSoft.Instancing
{
    /// <summary>
    /// The canopy sky occlusion of a scene without a Looga Terrain. A Looga Terrain has the same settings. See
    /// <see cref="CanopySkyVisibility"/>.
    /// </summary>
    [ExecuteAlways]
    [DisallowMultipleComponent]
    public sealed class CanopySkyOcclusion : MonoBehaviour
    {
        [Header("Occlusion")]
        [Tooltip("Unreal Sky Light Min Occlusion. 0 = full canopy occlusion, 1 = no occlusion.")]
        [Range(0f, 1f)]
        [SerializeField] private float _minOcclusion;
        [Tooltip("Unreal Sky Light Occlusion Exponent. Above 1 darkens partly occluded areas more.")]
        [Range(0.25f, 4f)]
        [SerializeField] private float _occlusionExponent = 1f;

        [Tooltip("Unreal Sky Light Occlusion Max Distance in meters. Foliage farther away along a cone does not " +
                 "occlude. The default reaches the crowns of the tallest trees, so all canopies occlude the ground " +
                 "(USER decision). Unreal's distance field AO default is 10 m.")]
        [Range(2f, 300f)]
        [SerializeField] private float _occlusionMaxDistance = 250f;

        [Header("Update")]
        [Tooltip("Density and visibility tiles that each frame updates after the first build.")]
        [Range(1, 32)]
        [SerializeField] private int _tilesPerFrame = 4;
        [Tooltip("Optional observer. Empty = the main camera, or the Scene view camera when no main camera renders.")]
        [SerializeField] private Transform _observer;

        private readonly CanopySkyVisibility _field = new();

        /// <summary>The field that this component owns.</summary>
        public CanopySkyVisibility Field => _field;

        #region Built-in
        private void OnEnable()
        {
            WriteSettings(_field.Settings);
            _field.Start(this);
        }

        private void OnDisable()
        {
            _field.Stop();
        }

        private void LateUpdate()
        {
            WriteSettings(_field.Settings);
            _field.Update();
        }
        #endregion

        /// <summary>Writes the values of this component to other settings.</summary>
        public void WriteSettings(CanopySkySettings settings)
        {
            settings.MinOcclusion = _minOcclusion;
            settings.OcclusionExponent = _occlusionExponent;
            settings.OcclusionMaxDistance = _occlusionMaxDistance;
            settings.TilesPerFrame = _tilesPerFrame;
            settings.Observer = _observer;
        }
    }
}
