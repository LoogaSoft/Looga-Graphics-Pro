using System;
using UnityEngine;

namespace LoogaSoft.Lighting
{
    /// <summary>
    /// The coverings of a scene without a Looga Terrain, for example moss or snow. A Looga Terrain has the same settings.
    /// See <see cref="VegetationCovering"/>.
    /// </summary>
    [ExecuteAlways]
    public sealed class VegetationCoveringField : MonoBehaviour
    {
        /// <summary>The number of layers that the foliage shaders read.</summary>
        public const int LayerCount = 2;

        /// <summary>One covering, such as moss, snow, dust or ash.</summary>
        [Serializable]
        public sealed class Layer
        {
            [Tooltip("Name for the inspector only.")]
            public string Name = "Covering";
            [Range(0, 1), Tooltip("Zero turns the layer off.")]
            public float Amount;
            [Tooltip("RGB color. Leave empty for white.")]
            public Texture2D Color;
            [Tooltip("Tangent space normal map. Leave empty for a flat surface.")]
            public Texture2D Normal;
            [Tooltip("G occlusion, A smoothness (Unity mask map layout). Leave empty for no occlusion and full smoothness.")]
            public Texture2D Mask;
            [Tooltip("R height. Higher parts are covered first. Leave empty for a flat height.")]
            public Texture2D Height;
            public UnityEngine.Color Tint = UnityEngine.Color.white;
            [Min(0.001f), Tooltip("Repeats of the textures over the material UVs.")]
            public float TextureScale = 1;
            [Range(0, 2)] public float NormalStrength = 1;
            [Range(0, 2)] public float SmoothnessScale = 1;
            [Range(0, 1), Tooltip("Part of the light through leaves that the covering blocks.")]
            public float TransmissionBlock = 1;
            [Tooltip("World direction that the covering faces, such as up for snow and moss.")]
            public Vector3 Direction = Vector3.up;
            [Tooltip("Angle from the direction, in degrees. Surfaces inside X are fully exposed. Surfaces beyond Y are bare.")]
            public Vector2 AngleRange = new Vector2(30, 75);
            [Tooltip("World height band in meters, minimum and maximum.")]
            public Vector2 HeightRange = new Vector2(-10000, 10000);
            [Min(0.01f), Tooltip("Height distance in meters over which the band edges fade.")]
            public float HeightFade = 20;
            [Min(0.01f), Tooltip("Size of the world noise patches in meters.")]
            public float NoiseScale = 6;
            [Range(0, 1), Tooltip("How much the world noise breaks the covering into patches.")]
            public float NoiseStrength = 0.6f;
            [Range(0, 1), Tooltip("How much the height map moves the patch edges.")]
            public float HeightDetail = 0.5f;
            [Tooltip("Weight of each region mask channel (R, G, B, A). Negative weights remove the covering.")]
            public Vector4 RegionWeights = Vector4.zero;
            [Range(-1, 1), Tooltip("Weight added everywhere, also outside the region mask.")]
            public float RegionBase = 1;
        }

        [SerializeField, Tooltip("Up to four region weights over the world rectangle, one in each channel.")]
        private Texture2D _regionMask;
        [SerializeField, Tooltip("World XZ rectangle of the region mask: X, Z, width, depth.")]
        private Rect _regionArea = new Rect(0, 0, 1000, 1000);
        [SerializeField] private Layer[] _layers = { new Layer { Name = "Moss" }, new Layer { Name = "Snow" } };

        private readonly VegetationCovering _covering = new();

        /// <summary>The layers, in shader order. Call <see cref="Publish"/> after a change from a script.</summary>
        public Layer[] Layers => _layers;

        /// <summary>The saved region mask.</summary>
        public Texture2D RegionMask => _regionMask;

        #region Built-in
        private void OnEnable()
        {
            WriteSettings(_covering.Settings);
            _covering.Start(this);
        }

        private void OnDisable()
        {
            _covering.Stop();
        }

        private void OnValidate()
        {
            Publish();
        }

        private void LateUpdate()
        {
            Publish();
        }
        #endregion

        /// <summary>Writes the values of this component to other settings.</summary>
        public void WriteSettings(VegetationCoveringSettings settings)
        {
            settings.RegionMask = _regionMask;
            settings.RegionArea = _regionArea;
            settings.Layers = _layers;
            settings.Normalize();
            _layers = settings.Layers;
        }

        /// <summary>Set the region mask and its world XZ rectangle. A null mask leaves only the base weights.</summary>
        public void ConfigureRegions(Texture2D mask, Rect area)
        {
            if (!float.IsFinite(area.x) || !float.IsFinite(area.y) || !(area.width > 0) || !(area.height > 0) ||
                !float.IsFinite(area.width) || !float.IsFinite(area.height))
            {
                throw new ArgumentException("The region area must be finite with a positive size.", nameof(area));
            }
            _regionMask = mask;
            _regionArea = area;
            Publish();
        }

        /// <summary>Use an in-memory region mask. See <see cref="VegetationCovering.SetLiveRegionMask"/>.</summary>
        public void SetLiveRegionMask(Texture2D mask)
        {
            _covering.SetLiveRegionMask(mask);
        }

        /// <summary>Send the current layers to the shaders.</summary>
        public void Publish()
        {
            WriteSettings(_covering.Settings);
            _covering.Update();
        }
    }
}
