using System.Collections.Generic;
using UnityEngine;
using UnityEngine.Rendering;

namespace LoogaSoft.PostProcessing
{
    /// <summary>Bloom values that the compute kernels use for one frame.</summary>
    public readonly struct LoogaBloomSettings
    {
        public readonly float Threshold;
        public readonly float Knee;
        public readonly float Scatter;
        public readonly bool Standard;

        /// <param name="threshold">Brightness where the bloom starts, after the exposure. 0 = no threshold.</param>
        /// <param name="knee">Soft transition width as a part of the threshold.</param>
        /// <param name="scatter">Blend toward the wider levels during the upsample.</param>
        /// <param name="standard">True: the levels use the plain bilinear downsample of Unreal (Standard mode). False: the 13-tap
        /// filter with a Karis average.</param>
        public LoogaBloomSettings(float threshold, float knee, float scatter, bool standard = false)
        {
            Threshold = threshold;
            Knee = knee;
            Scatter = scatter;
            Standard = standard;
        }
    }

    /// <summary>
    /// Dispatches the bloom pyramid kernels of LoogaBloom.compute.
    /// Level 0 has half the source size. Each level has half the size of the previous level, rounded up.
    /// The result is in the first upsample target, or in level 0 when the pyramid has one level.
    /// The prefilter compares the brightness after the exposure (LoogaExposureData) with the threshold.
    /// </summary>
    public sealed class LoogaBloomKernels : System.IDisposable
    {
        public const int MaxLevels = 8;

        /// <summary>Levels of the Standard (Unreal) bloom: Unreal Bloom 1 to 6 on levels 0 to 5.</summary>
        public const int StandardLevelCount = 6;
        // Unreal 5.8 defaults: Bloom 1 to 6 size (percent of the level width) and tint, size scale 4.
        private static readonly float[] StandardSizes = { 0.3f, 1f, 2f, 10f, 30f, 64f };
        private static readonly float[] StandardTints = { 0.3465f, 0.138f, 0.1176f, 0.066f, 0.066f, 0.061f };
        private const float StandardSizeScale = 4f;
        // Unreal MAX_FILTER_COMPILE_TIME_SAMPLES (32): the largest tap radius is 31 texels.
        private const int MaxGaussianRadius = 31;
        // MAX_GAUSSIAN_TAPS of LoogaBloom.compute: two texels for each tap.
        internal const int MaxGaussianTaps = (MaxGaussianRadius + 1) / 2;
        // The smallest level must keep at least this many texels on its short side.
        private const int MinLevelSize = 2;
        private const int GroupSize = 8;

        private static readonly int SourceId = Shader.PropertyToID("_Source");
        private static readonly int HigherId = Shader.PropertyToID("_Higher");
        private static readonly int LowerId = Shader.PropertyToID("_Lower");
        private static readonly int DestinationId = Shader.PropertyToID("_Destination");
        private static readonly int SourceSizeId = Shader.PropertyToID("_SourceSize");
        private static readonly int DestinationSizeId = Shader.PropertyToID("_DestinationSize");
        private static readonly int LowerSizeId = Shader.PropertyToID("_LowerSize");
        private static readonly int ThresholdId = Shader.PropertyToID("_Threshold");
        private static readonly int ScatterId = Shader.PropertyToID("_Scatter");
        private static readonly int FirstLevelId = Shader.PropertyToID("_FirstLevel");
        private static readonly int GaussianId = Shader.PropertyToID("_Gaussian");
        private static readonly int GaussianTapsId = Shader.PropertyToID("_GaussianTaps");
        public static readonly int ExposureId = Shader.PropertyToID("_LoogaExposure");

        private readonly ComputeShader _shader;
        private readonly int _prefilterKernel;
        private readonly int _downsampleKernel;
        private readonly int _upsampleKernel;
        private readonly int _gaussianKernel;
        private readonly int _standardDownsampleKernel;
        private readonly Vector4[] _taps = new Vector4[MaxGaussianTaps];
        private GraphicsBuffer _neutralExposure;

        public LoogaBloomKernels(ComputeShader shader)
        {
            _shader = shader;
            _prefilterKernel = shader.FindKernel("Prefilter");
            _downsampleKernel = shader.FindKernel("Downsample");
            _upsampleKernel = shader.FindKernel("Upsample");
            _gaussianKernel = shader.FindKernel("GaussianBlur");
            _standardDownsampleKernel = shader.FindKernel("DownsampleStandard");
        }

        public ComputeShader Compute => _shader;

        /// <summary>An exposure buffer with a multiplier of 1, for dispatches without an exposure.</summary>
        public GraphicsBuffer NeutralExposure
        {
            get
            {
                if (_neutralExposure == null || !_neutralExposure.IsValid())
                {
                    _neutralExposure = new GraphicsBuffer(GraphicsBuffer.Target.Structured, 1, 4 * sizeof(float))
                    {
                        name = "Looga Bloom Neutral Exposure"
                    };
                    _neutralExposure.SetData(new[] { new Vector4(1f, 1f, 0f, 1f) });
                }
                return _neutralExposure;
            }
        }

        public void Dispose()
        {
            _neutralExposure?.Release();
            _neutralExposure = null;
        }

        /// <summary>Returns the number of pyramid levels for a source size.</summary>
        public static int GetLevelCount(int width, int height, int maxLevels)
        {
            int levels = 0;
            Vector2Int size = new Vector2Int(width, height);
            while (levels < Mathf.Min(maxLevels, MaxLevels))
            {
                size = Half(size);
                if (Mathf.Min(size.x, size.y) < MinLevelSize) break;
                levels++;
            }
            return levels;
        }

        /// <summary>Returns the size of a pyramid level. Level 0 has half the source size.</summary>
        public static Vector2Int GetLevelSize(int width, int height, int level)
        {
            Vector2Int size = new Vector2Int(width, height);
            for (int index = 0; index <= level; index++)
            {
                size = Half(size);
            }
            return size;
        }

        /// <summary>Records the prefilter, downsample and upsample dispatches.</summary>
        /// <param name="down">Level targets. The count must be at least the level count.</param>
        /// <param name="up">Upsample targets for levels 0 to levelCount - 2.</param>
        public void Dispatch(CommandBuffer commandBuffer, RenderTargetIdentifier source, Vector2Int sourceSize,
            IReadOnlyList<RenderTargetIdentifier> down, IReadOnlyList<RenderTargetIdentifier> up, int levelCount,
            in LoogaBloomSettings settings, GraphicsBuffer exposure = null)
        {
            DispatchDownsample(commandBuffer, source, sourceSize, down, levelCount, settings, exposure);
            DispatchUpsample(commandBuffer, sourceSize, down, up, levelCount, settings.Scatter);
        }

        /// <summary>Records the prefilter into level 0 and the downsample into levels 1 to levelCount - 1.</summary>
        /// <param name="exposure">The exposure buffer (LoogaExposureData). Null = a multiplier of 1.</param>
        public void DispatchDownsample(CommandBuffer commandBuffer, RenderTargetIdentifier source, Vector2Int sourceSize,
            IReadOnlyList<RenderTargetIdentifier> down, int levelCount, in LoogaBloomSettings settings,
            GraphicsBuffer exposure = null)
        {
            int prefilter = settings.Standard ? _standardDownsampleKernel : _prefilterKernel;
            int downsample = settings.Standard ? _standardDownsampleKernel : _downsampleKernel;
            commandBuffer.SetComputeBufferParam(_shader, prefilter, ExposureId, exposure ?? NeutralExposure);
            commandBuffer.SetComputeVectorParam(_shader, ThresholdId, ThresholdVector(settings));
            commandBuffer.SetComputeFloatParam(_shader, FirstLevelId, 1f);

            Vector2Int level0 = GetLevelSize(sourceSize.x, sourceSize.y, 0);
            SetSizes(commandBuffer, sourceSize, level0);
            commandBuffer.SetComputeTextureParam(_shader, prefilter, SourceId, source);
            commandBuffer.SetComputeTextureParam(_shader, prefilter, DestinationId, down[0]);
            DispatchFor(commandBuffer, prefilter, level0);
            commandBuffer.SetComputeFloatParam(_shader, FirstLevelId, 0f);

            for (int level = 1; level < levelCount; level++)
            {
                Vector2Int higher = GetLevelSize(sourceSize.x, sourceSize.y, level - 1);
                Vector2Int size = GetLevelSize(sourceSize.x, sourceSize.y, level);
                SetSizes(commandBuffer, higher, size);
                commandBuffer.SetComputeTextureParam(_shader, downsample, SourceId, down[level - 1]);
                commandBuffer.SetComputeTextureParam(_shader, downsample, DestinationId, down[level]);
                DispatchFor(commandBuffer, downsample, size);
            }
        }

        /// <summary>Records the upsample from the smallest level to level 0 into the upsample targets.</summary>
        public void DispatchUpsample(CommandBuffer commandBuffer, Vector2Int sourceSize,
            IReadOnlyList<RenderTargetIdentifier> down, IReadOnlyList<RenderTargetIdentifier> up, int levelCount,
            float scatter)
        {
            commandBuffer.SetComputeFloatParam(_shader, ScatterId, scatter);
            for (int level = levelCount - 2; level >= 0; level--)
            {
                Vector2Int size = GetLevelSize(sourceSize.x, sourceSize.y, level);
                Vector2Int lower = GetLevelSize(sourceSize.x, sourceSize.y, level + 1);
                RenderTargetIdentifier lowerTarget = level == levelCount - 2 ? down[level + 1] : up[level + 1];
                commandBuffer.SetComputeVectorParam(_shader, DestinationSizeId, SizeVector(size));
                commandBuffer.SetComputeVectorParam(_shader, LowerSizeId, SizeVector(lower));
                commandBuffer.SetComputeTextureParam(_shader, _upsampleKernel, HigherId, down[level]);
                commandBuffer.SetComputeTextureParam(_shader, _upsampleKernel, LowerId, lowerTarget);
                commandBuffer.SetComputeTextureParam(_shader, _upsampleKernel, DestinationId, up[level]);
                DispatchFor(commandBuffer, _upsampleKernel, size);
            }
        }

        /// <summary>
        /// Records the Standard (Unreal Gaussian) bloom: for each level from the smallest to level 0, a horizontal and
        /// a vertical Gaussian with the Unreal size and tint. The vertical pass adds the result of the smaller level.
        /// The result is in output[0], at level 0 size, with the bloom intensity already applied.
        /// </summary>
        /// <param name="down">Downsampled levels (with <see cref="LoogaBloomSettings.Standard"/>).</param>
        /// <param name="blur">Horizontal pass targets, one for each level.</param>
        /// <param name="output">Result targets, one for each level.</param>
        /// <param name="levelCount">Levels to use, at most <see cref="StandardLevelCount"/>.</param>
        /// <param name="intensity">Unreal Bloom Intensity (default 0.675).</param>
        /// <param name="sizeScale">Multiplies the Unreal size scale of 4.</param>
        public void DispatchStandard(CommandBuffer commandBuffer, Vector2Int sourceSize,
            IReadOnlyList<RenderTargetIdentifier> down, IReadOnlyList<RenderTargetIdentifier> blur,
            IReadOnlyList<RenderTargetIdentifier> output, int levelCount, float intensity, float sizeScale)
        {
            levelCount = Mathf.Min(levelCount, StandardLevelCount);
            for (int level = levelCount - 1; level >= 0; level--)
            {
                Vector2Int size = GetLevelSize(sourceSize.x, sourceSize.y, level);
                Vector2 radius = GetStandardRadius(size.x, level, sizeScale);
                // Unreal AddGaussianBloomPasses: tint x intensity / 6 (the stage count).
                float tint = StandardTints[level] * intensity / StandardLevelCount;
                SetSizes(commandBuffer, size, size);

                Vector2 taps = GetGaussianTaps(radius, 1f, _taps);
                commandBuffer.SetComputeVectorParam(_shader, GaussianId, new Vector4(taps.x, taps.y, 1f, 0f));
                commandBuffer.SetComputeVectorArrayParam(_shader, GaussianTapsId, _taps);
                commandBuffer.SetComputeTextureParam(_shader, _gaussianKernel, SourceId, down[level]);
                commandBuffer.SetComputeTextureParam(_shader, _gaussianKernel, LowerId, down[level]);
                commandBuffer.SetComputeTextureParam(_shader, _gaussianKernel, DestinationId, blur[level]);
                DispatchFor(commandBuffer, _gaussianKernel, size);

                bool addSmaller = level < levelCount - 1;
                taps = GetGaussianTaps(radius, tint, _taps);
                commandBuffer.SetComputeVectorParam(_shader, GaussianId, new Vector4(taps.x, taps.y, 0f, addSmaller ? 1f : 0f));
                commandBuffer.SetComputeVectorArrayParam(_shader, GaussianTapsId, _taps);
                commandBuffer.SetComputeTextureParam(_shader, _gaussianKernel, SourceId, blur[level]);
                commandBuffer.SetComputeTextureParam(_shader, _gaussianKernel, LowerId,
                    addSmaller ? output[level + 1] : blur[level]);
                commandBuffer.SetComputeTextureParam(_shader, _gaussianKernel, DestinationId, output[level]);
                DispatchFor(commandBuffer, _gaussianKernel, size);
            }
        }

        /// <summary>
        /// Unreal Gaussian blur radius of a Standard bloom level: level width x size x scale percent x 0.5. x = the
        /// clamped radius (the scale of the weight curve), y = the integer tap radius (at most 31).
        /// </summary>
        public static Vector2 GetStandardRadius(int levelWidth, int level, float sizeScale)
        {
            float radius = levelWidth * StandardSizes[level] * StandardSizeScale * sizeScale * 0.01f * 0.5f;
            float clamped = Mathf.Clamp(radius, 1e-4f, MaxGaussianRadius);
            return new Vector2(clamped, Mathf.Min(Mathf.CeilToInt(clamped), MaxGaussianRadius));
        }

        // The taps of the Unreal curve exp(-16.7 (distance / radius)^2). Each tap lies between two texels, so that one bilinear sample
        // gives both their weights. radius: GetStandardRadius. The sum of all weights is the scale. Returns x = the number of taps on
        // each side, y = the weight of the center texel.
        internal static Vector2 GetGaussianTaps(Vector2 radius, float scale, Vector4[] taps)
        {
            float Weight(int offset) => Mathf.Exp(-16.7f * offset * offset / (radius.x * radius.x));

            int texels = (int)radius.y;
            float sum = 1f;
            for (int offset = 1; offset <= texels; offset++) sum += 2f * Weight(offset);
            scale /= sum;
            int count = (texels + 1) / 2;
            for (int tap = 0; tap < count; tap++)
            {
                int near = 2 * tap + 1;
                float nearWeight = Weight(near);
                float farWeight = near < texels ? Weight(near + 1) : 0f;
                float weight = nearWeight + farWeight;
                taps[tap] = new Vector4(near + (weight > 0f ? farWeight / weight : 0f), weight * scale, 0f, 0f);
            }
            return new Vector2(count, scale);
        }

        /// <summary>Sum of the Standard tints of the levels, times intensity / 6: the share of the light in the bloom.</summary>
        public static float GetStandardGain(int levelCount, float intensity)
        {
            float sum = 0f;
            for (int level = 0; level < Mathf.Min(levelCount, StandardLevelCount); level++) sum += StandardTints[level];
            return sum * intensity / StandardLevelCount;
        }

        /// <summary>
        /// Returns the number of levels to downsample so that the last level is the smallest level that is not
        /// smaller than the target size. The FFT bloom samples that level.
        /// </summary>
        public static int GetLevelCountForTarget(int width, int height, Vector2Int target)
        {
            int levels = 1;
            while (levels < MaxLevels)
            {
                Vector2Int next = GetLevelSize(width, height, levels);
                if (next.x < target.x || next.y < target.y) break;
                levels++;
            }
            return levels;
        }

        /// <summary>
        /// Returns the threshold curve constants: threshold, threshold - knee, 2 * knee and 0.25 / knee.
        /// The prefilter and the composite use the same curve.
        /// </summary>
        public static Vector4 ThresholdVector(in LoogaBloomSettings settings)
        {
            float knee = settings.Threshold * settings.Knee;
            return new Vector4(settings.Threshold, settings.Threshold - knee, 2f * knee, knee > 0f ? 0.25f / knee : 0f);
        }

        private void SetSizes(CommandBuffer commandBuffer, Vector2Int source, Vector2Int destination)
        {
            commandBuffer.SetComputeVectorParam(_shader, SourceSizeId, SizeVector(source));
            commandBuffer.SetComputeVectorParam(_shader, DestinationSizeId, SizeVector(destination));
        }

        private void DispatchFor(CommandBuffer commandBuffer, int kernel, Vector2Int size)
        {
            commandBuffer.DispatchCompute(_shader, kernel, (size.x + GroupSize - 1) / GroupSize,
                (size.y + GroupSize - 1) / GroupSize, 1);
        }

        private static Vector2Int Half(Vector2Int size)
        {
            return new Vector2Int(Mathf.Max(1, (size.x + 1) / 2), Mathf.Max(1, (size.y + 1) / 2));
        }

        private static Vector4 SizeVector(Vector2Int size)
        {
            return new Vector4(size.x, size.y, 1f / size.x, 1f / size.y);
        }
    }
}
