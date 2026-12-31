using System;
using LoogaSoft.Instancing;
using UnityEngine;
using static LoogaSoft.Lighting.VegetationCoveringField;

namespace LoogaSoft.Lighting
{
    /// <summary>
    /// World covering layers for Looga foliage, for example moss or snow. A region mask decides where each layer grows.
    /// Materials opt in with their Covering option and scale each layer. The feature does not change materials.
    /// </summary>
    public sealed class VegetationCovering : WorldFeature<VegetationCovering>
    {
        private static readonly Vector4[] _values = new Vector4[LayerCount * 6];
        private static readonly int _layersId = Shader.PropertyToID("_LoogaCoverLayers");
        private static readonly int _regionRectId = Shader.PropertyToID("_LoogaCoverRegionRect");
        private static readonly int _regionId = Shader.PropertyToID("_LoogaCoverRegion");
        private static readonly int[] _colorIds = { Shader.PropertyToID("_LoogaCoverColor0"), Shader.PropertyToID("_LoogaCoverColor1") };
        private static readonly int[] _normalIds = { Shader.PropertyToID("_LoogaCoverNormal0"), Shader.PropertyToID("_LoogaCoverNormal1") };
        private static readonly int[] _maskIds = { Shader.PropertyToID("_LoogaCoverMask0"), Shader.PropertyToID("_LoogaCoverMask1") };
        private static readonly int[] _heightIds = { Shader.PropertyToID("_LoogaCoverHeight0"), Shader.PropertyToID("_LoogaCoverHeight1") };

        // A region mask that a tool keeps up to date in memory. It replaces the saved mask and is not saved.
        private Texture2D _liveRegionMask;

        /// <summary>The settings. A change applies in the next update.</summary>
        public VegetationCoveringSettings Settings { get; set; } = new();

        /// <summary>
        /// Use an in-memory region mask over the same world rectangle in place of the saved mask, for example a mask that
        /// an editor tool updates after each terrain edit. The live mask is not saved. Null returns to the saved mask.
        /// </summary>
        public void SetLiveRegionMask(Texture2D mask)
        {
            _liveRegionMask = mask;
            Update();
        }

        #region Feature
        protected override void OnStop()
        {
            Clear();
        }

        protected override void Publish()
        {
            for (int i = 0; i < LayerCount; i++)
            {
                Layer layer = Settings.Layers != null && i < Settings.Layers.Length ? Settings.Layers[i] : null;
                Write(i, layer);
                Shader.SetGlobalTexture(_colorIds[i], layer?.Color ? layer.Color : Texture2D.whiteTexture);
                Shader.SetGlobalTexture(_normalIds[i], layer?.Normal ? layer.Normal : Texture2D.normalTexture);
                Shader.SetGlobalTexture(_maskIds[i], layer?.Mask ? layer.Mask : Texture2D.whiteTexture);
                Shader.SetGlobalTexture(_heightIds[i], layer?.Height ? layer.Height : Texture2D.grayTexture);
            }
            Shader.SetGlobalVectorArray(_layersId, _values);
            Texture2D mask = _liveRegionMask ? _liveRegionMask : Settings.RegionMask;
            Rect area = Settings.RegionArea;
            bool regions = mask && area.width > 0 && area.height > 0;
            Shader.SetGlobalVector(_regionRectId, regions
                ? new Vector4(area.x, area.y, 1 / area.width, 1 / area.height)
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
            ForgetCurrent();
            Clear();
        }
        #endregion
    }
}
