using NUnit.Framework;
using Unity.Collections;
using UnityEngine;
using UnityEngine.Experimental.Rendering;
using UnityEngine.Rendering;

namespace LoogaSoft.Atmosphere.Tests
{
    /// <summary>
    /// Checks the volumetric clouds: the profile turns them on, all kernels work on this GPU, and the noise uses its full
    /// range. Noise in a narrow range makes one grey film in place of single clouds.
    /// </summary>
    public sealed class LoogaSkyCloudsTests
    {
        private static readonly string[] MarchKernels = { "March", "Resolve", "Shadow", "Capture", "Distance", "Occlusion" };
        private static readonly string[] NoiseKernels = { "Shape", "Detail", "Weather", "High" };

        private LoogaSkyProfile _profile;

        [SetUp]
        public void SetUp()
        {
            _profile = ScriptableObject.CreateInstance<LoogaSkyProfile>();
        }

        [TearDown]
        public void TearDown()
        {
            Object.DestroyImmediate(_profile);
        }

        [Test]
        public void NewProfileHasNoClouds()
        {
            var state = new LoogaSkyState();
            state.Evaluate(_profile, 12f);
            Assert.That(state.VolumetricClouds.amount.IsSet, Is.False);
        }

        [Test]
        public void TimeKeysBlendTheCloudAmount()
        {
            _profile.BaseSettings.volumetricClouds.amount.Set(0.2f);
            var storm = new LoogaSkyTimeKey { hour = 6f };
            storm.settings.volumetricClouds.amount.Set(0.8f);
            _profile.TimeKeys.Add(storm);
            _profile.TimeKeys.Add(new LoogaSkyTimeKey { hour = 12f });
            var state = new LoogaSkyState();
            state.Evaluate(_profile, 9f);
            Assert.That(state.VolumetricClouds.amount.Value, Is.EqualTo(0.5f).Within(1e-5f));
        }

        [Test]
        public void AllKernelsAreSupported()
        {
            if (!SystemInfo.supportsComputeShaders) Assert.Ignore("No compute shaders.");

            AssertSupported("LoogaVolumetricClouds", MarchKernels);
            AssertSupported("LoogaVolumetricCloudNoise", NoiseKernels);
            AssertSupported("LoogaSkyLight", new[] { "Haze" });
            Assert.That(Resources.Load<Shader>("Looga Volumetric Clouds").isSupported, Is.True);
        }

        [Test]
        public void NewCloudFieldHasNoClearView()
        {
            Assert.That(_profile.CloudField.clearViewStrength, Is.Zero);
        }

        [Test]
        public void FogShaderHasAPassWithClouds()
        {
            var material = new Material(Resources.Load<Shader>("Looga Atmosphere Fog"));
            try
            {
                Assert.That(material.FindPass("Atmosphere Fog"), Is.EqualTo(0));
                Assert.That(material.FindPass("Atmosphere Fog And Clouds"), Is.EqualTo(1));
            }
            finally
            {
                Object.DestroyImmediate(material);
            }
        }

        [TestCase(1)]
        [TestCase(7)]
        [TestCase(500)]
        public void CloudPlacesUseTheFullRange(int seed)
        {
            if (!SystemInfo.supportsComputeShaders) Assert.Ignore("No compute shaders.");

            const int size = 512;
            var noise = Resources.Load<ComputeShader>("LoogaVolumetricCloudNoise");
            var map = new RenderTexture(size, size, 0, GraphicsFormat.R8G8B8A8_UNorm) { enableRandomWrite = true };
            map.Create();
            try
            {
                int kernel = noise.FindKernel("Weather");
                noise.SetVector("_NoiseParams", new Vector4(size, seed, 0f, 0f));
                noise.SetTexture(kernel, "_MapOutput", map);
                noise.Dispatch(kernel, size / 8, size / 8, 1);
                AsyncGPUReadbackRequest request = AsyncGPUReadback.Request(map);
                request.WaitForCompletion();
                NativeArray<Color32> pixels = request.GetData<Color32>();
                int low = 0;
                int high = 0;
                foreach (Color32 pixel in pixels)
                {
                    if (pixel.r < 64) low++;
                    if (pixel.r > 191) high++;
                }

                // The cloud amount is the part of the sky with clouds only when both ends occur.
                Assert.That(low / (float)pixels.Length, Is.InRange(0.08f, 0.45f), "places without clouds");
                Assert.That(high / (float)pixels.Length, Is.InRange(0.08f, 0.45f), "places with thick clouds");
            }
            finally
            {
                map.Release();
                Object.DestroyImmediate(map);
            }
        }

        private static void AssertSupported(string resource, string[] kernels)
        {
            var compute = Resources.Load<ComputeShader>(resource);
            Assert.That(compute, Is.Not.Null, resource);
            foreach (string kernel in kernels)
            {
                Assert.That(compute.IsSupported(compute.FindKernel(kernel)), Is.True, $"{resource}.{kernel}");
            }
        }
    }
}
