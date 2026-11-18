using System;
using UnityEngine;

namespace LoogaSoft.Lighting
{
    /// <summary>
    /// World covering layers for Looga foliage, for example moss or snow. A region mask decides where each layer grows.
    /// Materials opt in with their Covering option and scale each layer. This component does not change materials.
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

        // A region mask that a tool keeps up to date in memory. It replaces the saved mask and is not saved.
        private Texture2D _liveRegionMask;

        private static VegetationCoveringField _owner;
        private static readonly Vector4[] _values = new Vector4[LayerCount * 6];
        private static readonly int _layersId = Shader.PropertyToID("_LoogaCoverLayers");
        private static readonly int _regionRectId = Shader.PropertyToID("_LoogaCoverRegionRect");
        private static readonly int _regionId = Shader.PropertyToID("_LoogaCoverRegion");
        private static readonly int[] _colorIds = { Shader.PropertyToID("_LoogaCoverColor0"), Shader.PropertyToID("_LoogaCoverColor1") };
        private static readonly int[] _normalIds = { Shader.PropertyToID("_LoogaCoverNormal0"), Shader.PropertyToID("_LoogaCoverNormal1") };
        private static readonly int[] _maskIds = { Shader.PropertyToID("_LoogaCoverMask0"), Shader.PropertyToID("_LoogaCoverMask1") };
        private static readonly int[] _heightIds = { Shader.PropertyToID("_LoogaCoverHeight0"), Shader.PropertyToID("_LoogaCoverHeight1") };

        /// <summary>The layers, in shader order. Call <see cref="Publish"/> after a change from a script.</summary>
        public Layer[] Layers => _layers;

        #region Built-in
        private void OnEnable()
        {
            if (_owner && _owner != this)
            {
                Debug.LogError("Only one Looga vegetation covering field can be active.", this);
                return;
            }
            _owner = this;
            Publish();
        }

        private void OnDisable()
        {
            if (_owner != this) return;
            _owner = null;
            Clear();
        }

        private void OnValidate()
        {
            if (_layers == null || _layers.Length != LayerCount)
            {
                Array.Resize(ref _layers, LayerCount);
                for (int i = 0; i < LayerCount; i++)
                {
                    _layers[i] ??= new Layer();
                }
            }
            if (_owner == this) Publish();
        }

        private void LateUpdate()
        {
            // Another tool or a domain reload can reset the globals, so the owner sets them again each frame.
            if (!_owner) OnEnable();
            if (_owner == this) Publish();
        }
        #endregion

        #region Configuration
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
            if (_owner == this) Publish();
        }

        /// <summary>
        /// Use an in-memory region mask over the same world rectangle in place of the saved mask, for example a mask that
        /// an editor tool updates after each terrain edit. The live mask is not saved. Null returns to the saved mask.
        /// </summary>
        public void SetLiveRegionMask(Texture2D mask)
        {
            _liveRegionMask = mask;
            if (_owner == this)
            {
                Publish();
            }
        }

        /// <summary>The saved region mask.</summary>
        public Texture2D RegionMask => _regionMask;

        /// <summary>Send the current layers to the shaders.</summary>
        public void Publish()
        {
            for (int i = 0; i < LayerCount; i++)
            {
                Layer layer = _layers != null && i < _layers.Length ? _layers[i] : null;
                Write(i, layer);
                Shader.SetGlobalTexture(_colorIds[i], layer?.Color ? layer.Color : Texture2D.whiteTexture);
                Shader.SetGlobalTexture(_normalIds[i], layer?.Normal ? layer.Normal : Texture2D.normalTexture);
                Shader.SetGlobalTexture(_maskIds[i], layer?.Mask ? layer.Mask : Texture2D.whiteTexture);
                Shader.SetGlobalTexture(_heightIds[i], layer?.Height ? layer.Height : Texture2D.grayTexture);
            }
            Shader.SetGlobalVectorArray(_layersId, _values);
            Texture2D mask = _liveRegionMask ? _liveRegionMask : _regionMask;
            bool regions = mask && _regionArea.width > 0 && _regionArea.height > 0;
            Shader.SetGlobalVector(_regionRectId, regions
                ? new Vector4(_regionArea.x, _regionArea.y, 1 / _regionArea.width, 1 / _regionArea.height)
                : Vector4.zero);
            Shader.SetGlobalTexture(_regionId, regions ? mask : Texture2D.blackTexture);
        }
        #endregion

        #region Packing
        // The packing matches VegetationCovering.hlsl. Invalid values turn the layer off instead of reaching the GPU.
        private static void Write(int index, Layer layer)
        {
            int offset = index * 6;
            if (layer == null || !Valid(layer))
            {
                for (int i = 0; i < 6; i++) _values[offset + i] = Vector4.zero;
                return;
            }
            Vector3 direction = layer.Direction.sqrMagnitude > 0 ? layer.Direction.normalized : Vector3.up;
            float full = Mathf.Clamp(layer.AngleRange.x, 0, 180);
            float none = Mathf.Clamp(Mathf.Max(layer.AngleRange.y, full + 0.1f), 0, 180);
            _values[offset] = new Vector4(layer.Tint.r, layer.Tint.g, layer.Tint.b, Mathf.Clamp01(layer.Amount));
            _values[offset + 1] = new Vector4(direction.x, direction.y, direction.z, Mathf.Max(0.001f, layer.TextureScale));
            _values[offset + 2] = new Vector4(Mathf.Cos(full * Mathf.Deg2Rad), Mathf.Cos(none * Mathf.Deg2Rad),
                1 / Mathf.Max(0.01f, layer.NoiseScale), Mathf.Clamp01(layer.NoiseStrength));
            _values[offset + 3] = new Vector4(layer.HeightRange.x, layer.HeightRange.y, 1 / Mathf.Max(0.01f, layer.HeightFade),
                Mathf.Clamp01(layer.HeightDetail));
            _values[offset + 4] = layer.RegionWeights;
            _values[offset + 5] = new Vector4(Mathf.Clamp(layer.RegionBase, -1, 1), Mathf.Max(0, layer.SmoothnessScale),
                Mathf.Max(0, layer.NormalStrength), Mathf.Clamp01(layer.TransmissionBlock));
        }

        private static bool Valid(Layer layer)
        {
            return float.IsFinite(layer.Amount) && float.IsFinite(layer.TextureScale) && float.IsFinite(layer.NormalStrength) &&
                float.IsFinite(layer.SmoothnessScale) && float.IsFinite(layer.TransmissionBlock) &&
                Finite(layer.Direction) && Finite(layer.AngleRange) && Finite(layer.HeightRange) &&
                float.IsFinite(layer.HeightFade) && float.IsFinite(layer.NoiseScale) && float.IsFinite(layer.NoiseStrength) &&
                float.IsFinite(layer.HeightDetail) && Finite(layer.RegionWeights) && float.IsFinite(layer.RegionBase);
        }

        private static bool Finite(Vector2 value) => float.IsFinite(value.x) && float.IsFinite(value.y);
        private static bool Finite(Vector3 value) => float.IsFinite(value.x) && float.IsFinite(value.y) && float.IsFinite(value.z);
        private static bool Finite(Vector4 value) => Finite((Vector3)value) && float.IsFinite(value.w);

        // Zero amounts turn every layer off, so materials with Covering show their own surface.
        private static void Clear()
        {
            Array.Clear(_values, 0, _values.Length);
            Shader.SetGlobalVectorArray(_layersId, _values);
            Shader.SetGlobalVector(_regionRectId, Vector4.zero);
        }

        [RuntimeInitializeOnLoadMethod(RuntimeInitializeLoadType.SubsystemRegistration)]
        private static void ResetState()
        {
            _owner = null;
            Clear();
        }
        #endregion
    }
}
