using LoogaSoft.PostProcessing;
using NUnit.Framework;
using UnityEngine;
using UnityEngine.Experimental.Rendering;
using UnityEngine.Rendering;

namespace LoogaSoft.Lighting.Tests
{
    /// <summary>
    /// Checks LoogaExposure.compute against the Unreal histogram eye adaptation math. The parameter layout is the one
    /// that LoogaExposure.compute documents.
    /// </summary>
    public sealed class LoogaExposureTests
    {
        private const int BucketCount = 64;
        private const float NitsPerSceneUnit = 1.2f * 8192f;
        private const float HistogramMin = -10f;
        private const float HistogramMax = 20f;
        private const float MiddleGrey = 0.18f;
        private const float TransitionDistance = 1.5f;

        private ComputeShader _compute;
        private GraphicsBuffer _histogram;
        private GraphicsBuffer _exposure;

        [SetUp]
        public void SetUp()
        {
            if (!SystemInfo.supportsComputeShaders) Assert.Ignore("Compute shaders are not supported.");
            _compute = LoogaBloomFFTTests.LoadComputeShader("LoogaExposure");
            _histogram = new GraphicsBuffer(GraphicsBuffer.Target.Structured, BucketCount, sizeof(uint));
            _exposure = new GraphicsBuffer(GraphicsBuffer.Target.Structured, 1, 4 * sizeof(float));
            _histogram.SetData(new uint[BucketCount]);
        }

        [TearDown]
        public void TearDown()
        {
            _histogram?.Release();
            _exposure?.Release();
        }

        [Test]
        public void UniformImageMetersItsLuminance()
        {
            // Bucket 42 of 64 over EV100 -10..20 is exactly 2^10 cd/m2.
            const float nits = 1024f;
            var source = new RenderTexture(64, 32, 0, GraphicsFormat.R16G16B16A16_SFloat) { enableRandomWrite = false };
            source.Create();
            var pixels = new Color[64 * 32];
            float value = nits / NitsPerSceneUnit;
            for (int index = 0; index < pixels.Length; index++) pixels[index] = new Color(value, value, value, 1f);
            var upload = new Texture2D(64, 32, GraphicsFormat.R16G16B16A16_SFloat, TextureCreationFlags.None);
            upload.SetPixels(pixels);
            upload.Apply();
            Graphics.Blit(upload, source);
            _exposure.SetData(new[] { new Vector4(1f, 1f, 0f, 1f) });

            try
            {
                SetParameters(deltaTime: 0f, forceTarget: true, compensationStops: 1f, manual: 0f);
                int histogram = _compute.FindKernel("Histogram");
                _compute.SetTexture(histogram, "_Source", source);
                _compute.SetBuffer(histogram, "_HistogramBuffer", _histogram);
                _compute.SetVector("_SourceSize", new Vector4(64, 32, 32, 16));
                _compute.Dispatch(histogram, 2, 1, 1);
                Vector4 result = RunAdapt();

                // Unreal: the average maps to 0.18 x 2^compensation, so the multiplier is
                // cd/m2 per unit x compensation / (average / 0.18).
                float expected = NitsPerSceneUnit * 2f / (nits / MiddleGrey);
                Assert.That(result.z, Is.EqualTo(nits).Within(nits * 0.02f));
                Assert.That(result.x, Is.EqualTo(expected).Within(expected * 0.02f));
                Assert.That(result.y, Is.EqualTo(result.x).Within(expected * 1e-4f));
            }
            finally
            {
                // Blit leaves the target active.
                if (RenderTexture.active == source) RenderTexture.active = null;
                source.Release();
                Object.DestroyImmediate(source);
                Object.DestroyImmediate(upload);
            }
        }

        [Test]
        public void TrimmedAverageIgnoresTheBrightestTenPercent()
        {
            // 80 % at bucket 21 (2^0 cd/m2), 20 % at bucket 63 (2^20): the top 10 % goes, half of bucket 63 stays.
            var buckets = new uint[BucketCount];
            buckets[21] = 8000;
            buckets[63] = 2000;
            _histogram.SetData(buckets);
            _exposure.SetData(new[] { new Vector4(1f, 1f, 0f, 1f) });
            SetParameters(deltaTime: 0f, forceTarget: true, compensationStops: 0f, manual: 0f);
            Vector4 result = RunAdapt();

            // Low 10 % removes 1000 from bucket 21, high 90 % keeps 9000 - 1000 = 8000: 7000 at 2^0, 1000 at 2^20.
            float expectedLog = (7000f * 0f + 1000f * 20f) / 8000f;
            Assert.That(Mathf.Log(result.z, 2f), Is.EqualTo(expectedLog).Within(1e-3f));
        }

        [Test]
        public void AdaptationMovesLinearlyFarFromTheTarget()
        {
            // Previous average 2^10 cd/m2; metered average 2^20 (clamped to the Max EV100 white point): far above,
            // so the step is linear at 3 stops / s.
            float previousWhite = 1024f / MiddleGrey;
            SetBucketAt(20f);
            _exposure.SetData(new[] { new Vector4(NitsPerSceneUnit / previousWhite, 0f, 0f, 1f) });
            SetParameters(deltaTime: 0.1f, forceTarget: false, compensationStops: 0f, manual: 0f);
            Vector4 result = RunAdapt();

            float white = NitsPerSceneUnit / result.x;
            Assert.That(Mathf.Log(white / previousWhite, 2f), Is.EqualTo(0.3f).Within(1e-3f));
        }

        [Test]
        public void AdaptationIsExponentialNearTheTarget()
        {
            // One stop down at 1 stop / s: exponential, as Unreal ExponentialAdaption.
            float previousWhite = 2048f / MiddleGrey;
            SetBucketAt(10f);
            _exposure.SetData(new[] { new Vector4(NitsPerSceneUnit / previousWhite, 0f, 0f, 1f) });
            const float deltaTime = 0.05f;
            SetParameters(deltaTime, forceTarget: false, compensationStops: 0f, manual: 0f);
            Vector4 result = RunAdapt();

            float slope = Slope(1f);
            float expectedLog = -1f * (1f - Mathf.Pow(2f, -deltaTime * 1f)) * slope;
            float white = NitsPerSceneUnit / result.x;
            Assert.That(Mathf.Log(white / previousWhite, 2f), Is.EqualTo(expectedLog).Within(1e-4f));
        }

        [Test]
        public void ManualModeWritesTheManualMultiplier()
        {
            SetBucketAt(10f);
            _exposure.SetData(new[] { new Vector4(1f, 1f, 0f, 1f) });
            SetParameters(deltaTime: 0.1f, forceTarget: false, compensationStops: 1f, manual: 0.5f);
            Vector4 result = RunAdapt();
            Assert.That(result.x, Is.EqualTo(0.5f));
        }

        private void SetBucketAt(float logLuminance)
        {
            var buckets = new uint[BucketCount];
            int bucket = Mathf.RoundToInt((logLuminance - HistogramMin) / (HistogramMax - HistogramMin) * (BucketCount - 1));
            Assert.That((logLuminance - HistogramMin) / (HistogramMax - HistogramMin) * (BucketCount - 1),
                Is.EqualTo(bucket).Within(1e-4f), "The test luminance must sit on a bucket.");
            buckets[bucket] = 1024;
            _histogram.SetData(buckets);
        }

        private Vector4 RunAdapt()
        {
            int adapt = _compute.FindKernel("Adapt");
            _compute.SetBuffer(adapt, "_HistogramBuffer", _histogram);
            _compute.SetBuffer(adapt, "_ExposureBuffer", _exposure);
            _compute.Dispatch(adapt, 1, 1, 1);
            var result = new Vector4[1];
            _exposure.GetData(result);
            var cleared = new uint[BucketCount];
            _histogram.GetData(cleared);
            Assert.That(cleared, Is.All.Zero, "Adapt must clear the histogram.");
            return result[0];
        }

        private void SetParameters(float deltaTime, bool forceTarget, float compensationStops, float manual)
        {
            float scale = 1f / (HistogramMax - HistogramMin);
            _compute.SetVector("_Params0", new Vector4(NitsPerSceneUnit, scale, -HistogramMin * scale,
                Mathf.Pow(2f, HistogramMin)));
            _compute.SetVector("_Params1", new Vector4(0.1f, 0.9f, Mathf.Pow(2f, -10f) * MiddleGrey,
                Mathf.Pow(2f, 20f) * MiddleGrey));
            _compute.SetVector("_Params2", new Vector4(3f, 1f, Slope(3f), Slope(1f)));
            _compute.SetVector("_Params3", new Vector4(deltaTime, forceTarget ? 1f : 0f, TransitionDistance,
                Mathf.Pow(2f, compensationStops)));
            _compute.SetVector("_Params4", new Vector4(manual > 0f ? 1f : 0f, manual, 0f, 0f));
            _compute.SetVectorArray("_CompensationCurve", new Vector4[BucketCount / 4]);
            _compute.SetVector("_CurveRange", new Vector4(-10f, 20f, 0f, 0f));
        }

        // Unreal ExponentialUpM / DownM with kFrameTimeEps = 1 / 60.
        private static float Slope(float speed)
        {
            const float frameTime = 1f / 60f;
            return frameTime / ((1f - Mathf.Pow(2f, -frameTime * speed)) * (TransitionDistance / speed));
        }
    }
}
