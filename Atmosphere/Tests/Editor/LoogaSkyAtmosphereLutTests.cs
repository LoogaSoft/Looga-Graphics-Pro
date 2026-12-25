using System;
using NUnit.Framework;
using UnityEngine;
using UnityEngine.Rendering;

namespace LoogaSoft.Atmosphere.Tests
{
    /// <summary>
    /// Compares the GPU lookup textures with the CPU reference, and the sky with the Unreal 5.8 reference (plan L0).
    /// </summary>
    public sealed class LoogaSkyAtmosphereLutTests
    {
        private const float CameraHeight = 0.05f;

        // Unreal 5.8 Sky Atmosphere defaults, GI off, 1 lux sun, camera 50 m above the ground (L0 measurement).
        // Sky luminance per lux: zenith, then 5 deg above the horizon toward, away from and across the sun.
        private static readonly float[] UnrealElevations = { 20f, 45f, 70f };
        private static readonly float[,] UnrealSky =
        {
            { 0.00722f, 0.09386f, 0.05856f, 0.03804f },
            { 0.01273f, 0.07891f, 0.06921f, 0.05743f },
            { 0.01882f, 0.07434f, 0.07004f, 0.06810f }
        };
        // Luminance of the sun transmittance at the ground (up card minus shadowed up card).
        private static readonly float[] UnrealTransmittance = { 0.63634f, 0.80655f, 0.85198f };

        private GameObject _gameObject;
        private LoogaAtmosphereParameters _parameters;
        private ComputeShader _compute;

        [SetUp]
        public void SetUp()
        {
            // An active sky of the open scene must not change the values of the test atmosphere.
            LoogaSkyState.Current.Evaluate(null, 0f);
            _gameObject = new GameObject("Looga sky atmosphere test") { hideFlags = HideFlags.HideAndDontSave };
            _parameters = _gameObject.AddComponent<LoogaSkyAtmosphere>().GetParameters();
            _compute = Resources.Load<ComputeShader>("LoogaAtmosphereLuts");
        }

        [TearDown]
        public void TearDown()
        {
            UnityEngine.Object.DestroyImmediate(_gameObject);
            if (LoogaSky.Active != null) LoogaSky.Active.Apply();
        }

        [Test]
        public void TransmittanceLutMatchesCpuReference()
        {
            using GpuLuts luts = new GpuLuts(_compute, _parameters, SunDirection(45f), ViewHeight());
            Color[] texels = luts.Read(luts.Transmittance);
            int width = LoogaAtmosphereRendererFeature.TransmittanceLutWidth;
            int height = LoogaAtmosphereRendererFeature.TransmittanceLutHeight;

            for (int y = 0; y < height; y += 9)
            {
                for (int x = 0; x < width; x += 31)
                {
                    Vector2 uv = new Vector2((x + 0.5f) / width, (y + 0.5f) / height);
                    AtmosphereCpuReference.TransmittanceLutParams(_parameters, uv, out float radius, out float cosZenith);
                    Vector3 direction = new Vector3(Mathf.Sqrt(Mathf.Clamp01(1f - cosZenith * cosZenith)), cosZenith, 0f);
                    Vector3 expected = Exp(-LoogaAtmosphereMath.GetOpticalDepth(
                        _parameters, new Vector3(0f, radius, 0f), direction, _parameters.TransmittanceSamples));
                    AssertClose(texels[y * width + x], expected, 2e-3f, 0f, $"transmittance texel {x},{y}");
                }
            }
        }

        [Test]
        public void MultipleScatteringLutMatchesCpuReference()
        {
            using GpuLuts luts = new GpuLuts(_compute, _parameters, SunDirection(45f), ViewHeight());
            Color[] texels = luts.Read(luts.MultipleScattering);
            int size = LoogaAtmosphereRendererFeature.MultipleScatteringLutSize;

            for (int y = 0; y < size; y += 7)
            {
                for (int x = 0; x < size; x += 5)
                {
                    float sunZenithCos = (x + 0.5f) / size * 2f - 1f;
                    float radius = _parameters.BottomRadius +
                        (y + 0.5f) / size * (_parameters.TopRadius - _parameters.BottomRadius);
                    Vector3 expected = AtmosphereCpuReference.MultipleScattering(_parameters, radius, sunZenithCos);
                    // The GPU reads the transmittance from its LUT, the CPU integrates it: allow 3 %.
                    AssertClose(texels[y * size + x], expected, 1e-6f, 0.03f, $"multiple scattering texel {x},{y}");
                }
            }
        }

        [Test]
        public void SkyViewLutMatchesCpuReference()
        {
            Vector3 sun = SunDirection(45f);
            float viewHeight = ViewHeight();
            using GpuLuts luts = new GpuLuts(_compute, _parameters, sun, viewHeight);
            Color[] texels = luts.Read(luts.SkyView);
            int width = LoogaAtmosphereRendererFeature.SkyViewLutWidth;
            int height = LoogaAtmosphereRendererFeature.SkyViewLutHeight;
            AtmosphereCpuReference.MultipleScatteringTable table = new AtmosphereCpuReference.MultipleScatteringTable(
                _parameters);

            // Rows above the horizon only: below the horizon the sky is black by design.
            for (int y = 3; y < height / 2; y += 10)
            {
                for (int x = 5; x < width; x += 37)
                {
                    Vector2 uv = new Vector2((x + 0.5f) / width, (y + 0.5f) / height);
                    Vector3 direction = AtmosphereCpuReference.SkyViewDirection(_parameters, viewHeight, uv);
                    Vector3 expected = AtmosphereCpuReference.SkyLuminance(_parameters, table,
                        new Vector3(0f, viewHeight, 0f), direction, sun);
                    // The GPU reads both LUTs with bilinear filtering: allow 4 %.
                    AssertClose(texels[y * width + x], expected, 1e-6f, 0.04f, $"sky view texel {x},{y}");
                }
            }
        }

        [Test]
        public void SkyMatchesUnrealReference()
        {
            float viewHeight = ViewHeight();
            for (int index = 0; index < UnrealElevations.Length; index++)
            {
                Vector3 sun = SunDirection(UnrealElevations[index]);
                using GpuLuts luts = new GpuLuts(_compute, _parameters, sun, viewHeight);
                Color[] texels = luts.Read(luts.SkyView);
                float horizon = 5f * Mathf.Deg2Rad;
                Vector3[] views =
                {
                    Vector3.up,
                    new Vector3(Mathf.Cos(horizon), Mathf.Sin(horizon), 0f),
                    new Vector3(-Mathf.Cos(horizon), Mathf.Sin(horizon), 0f),
                    new Vector3(0f, Mathf.Sin(horizon), Mathf.Cos(horizon))
                };

                for (int view = 0; view < views.Length; view++)
                {
                    Vector2 uv = AtmosphereCpuReference.SkyViewUv(_parameters, viewHeight, views[view]);
                    Color sky = SampleBilinear(texels, LoogaAtmosphereRendererFeature.SkyViewLutWidth,
                        LoogaAtmosphereRendererFeature.SkyViewLutHeight, uv);
                    float expected = UnrealSky[index, view];
                    Assert.That(Luminance(sky), Is.EqualTo(expected).Within(0.1f * expected),
                        $"sky at elevation {UnrealElevations[index]}, view {view}");
                }

                Vector3 transmittance = LoogaAtmosphereMath.GetTransmittanceAtGround(_parameters, sun);
                float expectedTransmittance = UnrealTransmittance[index];
                Assert.That(Luminance(transmittance), Is.EqualTo(expectedTransmittance).Within(0.05f * expectedTransmittance),
                    $"sun transmittance at elevation {UnrealElevations[index]}");
            }
        }

        [Test]
        public void GeneratedCloudMapTilesWithoutSeams()
        {
            const int size = 512;
            ComputeShader compute = Resources.Load<ComputeShader>("LoogaCloudMap");
            RenderTexture map = new RenderTexture(size, size, 0, RenderTextureFormat.ARGBHalf)
            {
                enableRandomWrite = true,
                hideFlags = HideFlags.HideAndDontSave
            };
            map.Create();
            try
            {
                int kernel = compute.FindKernel("GenerateCloudMap");
                using (CommandBuffer cmd = new CommandBuffer { name = "Looga cloud map test" })
                {
                    cmd.SetComputeTextureParam(compute, kernel, LoogaAtmosphereShaderGlobals.CloudMapOutputId, map);
                    cmd.SetComputeVectorParam(compute, LoogaAtmosphereShaderGlobals.CloudMapParamsId,
                        new Vector4(size, 1f, 0f, 0f));
                    cmd.DispatchCompute(compute, kernel, size / 8, size / 8, 1);
                    Graphics.ExecuteCommandBuffer(cmd);
                }

                AsyncGPUReadbackRequest request = AsyncGPUReadback.Request(map, 0, TextureFormat.RGBAFloat);
                request.WaitForCompletion();
                Color[] texels = request.GetData<Color>().ToArray();

                // The step across the wrap seam must be like the step between neighbours inside the map.
                float seam = 0f;
                float inside = 0f;
                float minimum = 1f;
                float maximum = 0f;
                for (int row = 0; row < size; row++)
                {
                    seam += Mathf.Abs(texels[row * size].r - texels[row * size + size - 1].r);
                    seam += Mathf.Abs(texels[row].r - texels[(size - 1) * size + row].r);
                    inside += Mathf.Abs(texels[row * size + size / 2].r - texels[row * size + size / 2 - 1].r);
                    inside += Mathf.Abs(texels[(size / 2) * size + row].r - texels[(size / 2 - 1) * size + row].r);
                }

                foreach (Color texel in texels)
                {
                    minimum = Mathf.Min(minimum, texel.r);
                    maximum = Mathf.Max(maximum, texel.r);
                }

                Assert.That(seam, Is.LessThan(inside * 1.5f), "seam step vs inside step");
                Assert.That(maximum - minimum, Is.GreaterThan(0.5f), "density range");
            }
            finally
            {
                map.Release();
                UnityEngine.Object.DestroyImmediate(map);
            }
        }

        [Test]
        public void AerialPerspectiveMatchesCpuReference()
        {
            Vector3 sun = SunDirection(45f);
            float viewHeight = ViewHeight();
            Vector4[] corners =
            {
                new Vector4(-1f, -0.5f, 1f, 0f), new Vector4(1f, -0.5f, 1f, 0f),
                new Vector4(-1f, 0.5f, 1f, 0f), new Vector4(1f, 0.5f, 1f, 0f)
            };

            using GpuLuts luts = new GpuLuts(_compute, _parameters, sun, viewHeight);
            int size = LoogaAtmosphereRendererFeature.AerialPerspectiveSize;
            int slices = LoogaAtmosphereRendererFeature.AerialPerspectiveSlices;
            float sliceLength = LoogaAtmosphereRendererFeature.AerialPerspectiveDepthKm / slices;
            const float startDepth = 0.1f;
            float samplesPerSlice = LoogaAtmosphereRendererFeature.AerialPerspectiveSamplesPerSlice;
            Color[] texels = luts.ReadAerialPerspective(corners,
                new Vector4(slices, sliceLength, startDepth, samplesPerSlice), viewHeight);
            AtmosphereCpuReference.MultipleScatteringTable table = new AtmosphereCpuReference.MultipleScatteringTable(
                _parameters);

            for (int z = 0; z < slices; z += 5)
            {
                for (int y = 1; y < size; y += 15)
                {
                    for (int x = 3; x < size; x += 13)
                    {
                        Vector2 uv = new Vector2((x + 0.5f) / size, (y + 0.5f) / size);
                        Vector4 bottom = Vector4.Lerp(corners[0], corners[1], uv.x);
                        Vector4 top = Vector4.Lerp(corners[2], corners[3], uv.x);
                        Vector3 direction = ((Vector3)Vector4.Lerp(bottom, top, uv.y)).normalized;
                        float slice = (z + 0.5f) / slices;
                        float distance = slice * slice * slices * sliceLength;
                        Vector3 origin = new Vector3(0f, viewHeight, 0f) + startDepth * direction;
                        int samples = Mathf.Max(1, Mathf.RoundToInt((z + 1) * samplesPerSlice));
                        Vector3 expected = Mathf.PI * AtmosphereCpuReference.AerialPerspective(_parameters, table,
                            origin, direction, sun, samples, distance, out Vector3 transmittance);
                        Color actual = texels[(z * size + y) * size + x];
                        // The GPU reads both LUTs with bilinear filtering: allow 4 %.
                        AssertClose(actual, expected, 1e-6f, 0.04f, $"aerial perspective {x},{y},{z}");
                        float meanTransmittance = (transmittance.x + transmittance.y + transmittance.z) / 3f;
                        Assert.That(actual.a, Is.EqualTo(meanTransmittance).Within(2e-3f + 0.01f * meanTransmittance),
                            $"aerial perspective transmittance {x},{y},{z}");
                    }
                }
            }
        }

        [Test]
        public void DistantSkyLightMatchesCpuReference()
        {
            Vector3 sun = SunDirection(30f);
            float viewHeight = ViewHeight();
            const float altitude = LoogaAtmosphereRendererFeature.DistantSkyLightAltitudeKm;
            using GpuLuts luts = new GpuLuts(_compute, _parameters, sun, viewHeight);
            Vector4 actual = luts.ReadDistantSkyLight(altitude);
            AtmosphereCpuReference.MultipleScatteringTable table = new AtmosphereCpuReference.MultipleScatteringTable(
                _parameters);

            // The same 64 Fibonacci sphere directions as the kernel.
            Vector3 origin = new Vector3(0f, _parameters.BottomRadius + altitude, 0f);
            Vector3 sum = Vector3.zero;
            for (int index = 0; index < 64; index++)
            {
                float sample = index + 0.5f;
                float cosTheta = 1f - 2f * sample / 64f;
                float sinTheta = Mathf.Sqrt(Mathf.Clamp01(1f - cosTheta * cosTheta));
                float phi = sample * 2.39996323f;
                Vector3 direction = new Vector3(sinTheta * Mathf.Cos(phi), cosTheta, sinTheta * Mathf.Sin(phi));
                sum += AtmosphereCpuReference.IsotropicSkyLuminance(_parameters, table, origin, direction, sun, 10);
            }

            Vector3 expected = Mathf.PI * sum / 64f;
            AssertClose(new Color(actual.x, actual.y, actual.z), expected, 1e-6f, 0.04f, "distant sky light");
        }

        [Test]
        public void HeightFogTransmittanceMatchesNumericIntegration()
        {
            const float unit = LoogaAtmosphereMath.UnrealFogUnitToPerMeter;
            float density = 0.02f * unit;
            float falloff = 0.2f * unit;
            float secondDensity = 0.05f * unit;
            float secondFalloff = 0.05f * unit;
            const float fogHeight = 10f;
            const float secondFogHeight = 200f;
            const float cameraHeight = 50f;
            Vector3[] rays =
            {
                new Vector3(100f, 0f, 0f), new Vector3(3000f, 0f, 2000f), new Vector3(500f, -40f, 0f),
                new Vector3(2000f, 600f, 0f), new Vector3(0f, 0.001f, 8000f), new Vector3(200f, -49f, 300f)
            };

            foreach (Vector3 ray in rays)
            {
                float actual = LoogaAtmosphereMath.GetHeightFogTransmittance(density, falloff, fogHeight, secondDensity,
                    secondFalloff, secondFogHeight, cameraHeight, ray);

                // Midpoint rule. The Unreal line integral (1 - 2^-x) / x is ln 2 times the density integral, so the
                // Unreal transmittance is 2^-(ln 2 x integral of density).
                const int steps = 20000;
                float length = ray.magnitude;
                double integral = 0.0;
                for (int step = 0; step < steps; step++)
                {
                    float height = cameraHeight + ray.y * (step + 0.5f) / steps;
                    integral += density * Math.Pow(2.0, -falloff * (height - fogHeight)) +
                        secondDensity * Math.Pow(2.0, -secondFalloff * (height - secondFogHeight));
                }

                float expected = (float)Math.Pow(2.0, -Math.Log(2.0) * integral * length / steps);
                Assert.That(actual, Is.EqualTo(expected).Within(1e-4f + 1e-3f * expected), $"height fog along {ray}");
            }
        }

        #region Helpers
        private float ViewHeight()
        {
            return _parameters.BottomRadius + CameraHeight;
        }

        private static Vector3 SunDirection(float elevation)
        {
            float radians = elevation * Mathf.Deg2Rad;
            return new Vector3(Mathf.Cos(radians), Mathf.Sin(radians), 0f);
        }

        private static Vector3 Exp(Vector3 value)
        {
            return new Vector3(Mathf.Exp(value.x), Mathf.Exp(value.y), Mathf.Exp(value.z));
        }

        private static float Luminance(Color color)
        {
            return 0.2126f * color.r + 0.7152f * color.g + 0.0722f * color.b;
        }

        private static float Luminance(Vector3 color)
        {
            return 0.2126f * color.x + 0.7152f * color.y + 0.0722f * color.z;
        }

        private static void AssertClose(Color actual, Vector3 expected, float absolute, float relative, string label)
        {
            Assert.That(actual.r, Is.EqualTo(expected.x).Within(absolute + relative * Mathf.Abs(expected.x)), label + " r");
            Assert.That(actual.g, Is.EqualTo(expected.y).Within(absolute + relative * Mathf.Abs(expected.y)), label + " g");
            Assert.That(actual.b, Is.EqualTo(expected.z).Within(absolute + relative * Mathf.Abs(expected.z)), label + " b");
        }

        private static Color SampleBilinear(Color[] texels, int width, int height, Vector2 uv)
        {
            float x = Mathf.Clamp(uv.x * width - 0.5f, 0f, width - 1f);
            float y = Mathf.Clamp(uv.y * height - 0.5f, 0f, height - 1f);
            int x0 = Mathf.Min((int)x, width - 2);
            int y0 = Mathf.Min((int)y, height - 2);
            float fx = x - x0;
            float fy = y - y0;
            Color bottom = Color.Lerp(texels[y0 * width + x0], texels[y0 * width + x0 + 1], fx);
            Color top = Color.Lerp(texels[(y0 + 1) * width + x0], texels[(y0 + 1) * width + x0 + 1], fx);
            return Color.Lerp(bottom, top, fy);
        }
        #endregion

        /// <summary>
        /// Builds the three LUTs on the GPU with the same kernels as the renderer feature.
        /// </summary>
        private sealed class GpuLuts : IDisposable
        {
            public readonly RenderTexture Transmittance;
            public readonly RenderTexture MultipleScattering;
            public readonly RenderTexture SkyView;

            private readonly ComputeShader _compute;

            public GpuLuts(ComputeShader compute, LoogaAtmosphereParameters parameters, Vector3 sun, float viewHeight)
            {
                _compute = compute;
                Transmittance = Create(LoogaAtmosphereRendererFeature.TransmittanceLutWidth,
                    LoogaAtmosphereRendererFeature.TransmittanceLutHeight);
                MultipleScattering = Create(LoogaAtmosphereRendererFeature.MultipleScatteringLutSize,
                    LoogaAtmosphereRendererFeature.MultipleScatteringLutSize);
                SkyView = Create(LoogaAtmosphereRendererFeature.SkyViewLutWidth,
                    LoogaAtmosphereRendererFeature.SkyViewLutHeight);

                LoogaAtmosphereShaderGlobals.Set(parameters, Vector3.one);
                LoogaAtmosphereShaderGlobals.SetSun(sun, Vector3.one, 0.5357f, 1f);

                using CommandBuffer cmd = new CommandBuffer { name = "Looga atmosphere LUT test" };
                LoogaAtmosphereShaderGlobals.SetComputeParameters(cmd, compute);
                Dispatch(cmd, compute, "TransmittanceLut", Transmittance, viewHeight, false, false);
                Dispatch(cmd, compute, "MultipleScatteringLut", MultipleScattering, viewHeight, true, false);
                Dispatch(cmd, compute, "SkyViewLut", SkyView, viewHeight, true, true);
                Graphics.ExecuteCommandBuffer(cmd);
            }

            /// <summary>
            /// Builds the aerial perspective volume with the renderer feature kernel and reads it back.
            /// </summary>
            public Color[] ReadAerialPerspective(Vector4[] corners, Vector4 volumeParams, float viewHeight)
            {
                int size = LoogaAtmosphereRendererFeature.AerialPerspectiveSize;
                int slices = LoogaAtmosphereRendererFeature.AerialPerspectiveSlices;
                RenderTexture volume = new RenderTexture(size, size, 0, RenderTextureFormat.ARGBHalf)
                {
                    dimension = TextureDimension.Tex3D,
                    volumeDepth = slices,
                    enableRandomWrite = true,
                    hideFlags = HideFlags.HideAndDontSave
                };
                volume.Create();
                try
                {
                    int kernel = _compute.FindKernel("AerialPerspectiveLut");
                    using CommandBuffer cmd = new CommandBuffer { name = "Looga aerial perspective test" };
                    LoogaAtmosphereShaderGlobals.SetComputeParameters(cmd, _compute);
                    for (int corner = 0; corner < 4; corner++)
                    {
                        cmd.SetComputeVectorParam(_compute, LoogaAtmosphereFogGlobals.FrustumCornerIds[corner],
                            corners[corner]);
                    }

                    cmd.SetComputeVectorParam(_compute, LoogaAtmosphereFogGlobals.VolumeParamsId, volumeParams);
                    cmd.SetComputeVectorParam(_compute, LoogaAtmosphereFogGlobals.VolumeParams2Id,
                        new Vector4(1f, LoogaAtmosphereRendererFeature.DistantSkyLightAltitudeKm, 0f, 0f));
                    cmd.SetComputeVectorParam(_compute, LoogaAtmosphereShaderGlobals.OutputParamsId,
                        new Vector4(size, size, viewHeight, 0f));
                    cmd.SetComputeTextureParam(_compute, kernel, LoogaAtmosphereShaderGlobals.TransmittanceLutId,
                        Transmittance);
                    cmd.SetComputeTextureParam(_compute, kernel, LoogaAtmosphereShaderGlobals.MultipleScatteringLutId,
                        MultipleScattering);
                    cmd.SetComputeTextureParam(_compute, kernel, LoogaAtmosphereFogGlobals.VolumeOutputId, volume);
                    cmd.DispatchCompute(_compute, kernel, size / 4, size / 4, slices / 4);
                    Graphics.ExecuteCommandBuffer(cmd);

                    AsyncGPUReadbackRequest request = AsyncGPUReadback.Request(volume, 0, 0, size, 0, size, 0, slices,
                        TextureFormat.RGBAFloat);
                    request.WaitForCompletion();
                    Assert.That(request.hasError, Is.False, "GPU readback failed");
                    // A volume readback holds one array for each slice.
                    Color[] texels = new Color[size * size * slices];
                    for (int slice = 0; slice < request.layerCount; slice++)
                    {
                        Unity.Collections.NativeArray<Color>.Copy(request.GetData<Color>(slice), 0, texels,
                            slice * size * size, size * size);
                    }

                    return texels;
                }
                finally
                {
                    volume.Release();
                    UnityEngine.Object.DestroyImmediate(volume);
                }
            }

            /// <summary>
            /// Computes the distant sky light with the renderer feature kernel and reads it back.
            /// </summary>
            public Vector4 ReadDistantSkyLight(float altitudeKm)
            {
                using GraphicsBuffer buffer = new GraphicsBuffer(GraphicsBuffer.Target.Structured, 1, sizeof(float) * 4);
                int kernel = _compute.FindKernel("DistantSkyLight");
                using CommandBuffer cmd = new CommandBuffer { name = "Looga distant sky light test" };
                LoogaAtmosphereShaderGlobals.SetComputeParameters(cmd, _compute);
                cmd.SetComputeVectorParam(_compute, LoogaAtmosphereFogGlobals.VolumeParams2Id,
                    new Vector4(1f, altitudeKm, 0f, 0f));
                cmd.SetComputeTextureParam(_compute, kernel, LoogaAtmosphereShaderGlobals.TransmittanceLutId,
                    Transmittance);
                cmd.SetComputeTextureParam(_compute, kernel, LoogaAtmosphereShaderGlobals.MultipleScatteringLutId,
                    MultipleScattering);
                cmd.SetComputeBufferParam(_compute, kernel, LoogaAtmosphereFogGlobals.DistantSkyLightOutputId, buffer);
                cmd.DispatchCompute(_compute, kernel, 1, 1, 1);
                Graphics.ExecuteCommandBuffer(cmd);

                Vector4[] result = new Vector4[1];
                buffer.GetData(result);
                return result[0];
            }

            public Color[] Read(RenderTexture texture)
            {
                AsyncGPUReadbackRequest request = AsyncGPUReadback.Request(texture, 0, TextureFormat.RGBAFloat);
                request.WaitForCompletion();
                Assert.That(request.hasError, Is.False, "GPU readback failed");
                return request.GetData<Color>().ToArray();
            }

            public void Dispose()
            {
                Transmittance.Release();
                MultipleScattering.Release();
                SkyView.Release();
                UnityEngine.Object.DestroyImmediate(Transmittance);
                UnityEngine.Object.DestroyImmediate(MultipleScattering);
                UnityEngine.Object.DestroyImmediate(SkyView);
            }

            private void Dispatch(CommandBuffer cmd, ComputeShader compute, string kernelName, RenderTexture output,
                float viewHeight, bool readTransmittance, bool readMultipleScattering)
            {
                int kernel = compute.FindKernel(kernelName);
                if (readTransmittance)
                {
                    cmd.SetComputeTextureParam(compute, kernel, LoogaAtmosphereShaderGlobals.TransmittanceLutId,
                        Transmittance);
                }

                if (readMultipleScattering)
                {
                    cmd.SetComputeTextureParam(compute, kernel, LoogaAtmosphereShaderGlobals.MultipleScatteringLutId,
                        MultipleScattering);
                }

                cmd.SetComputeTextureParam(compute, kernel, LoogaAtmosphereShaderGlobals.OutputId, output);
                cmd.SetComputeVectorParam(compute, LoogaAtmosphereShaderGlobals.OutputParamsId,
                    new Vector4(output.width, output.height, viewHeight, 0f));
                cmd.DispatchCompute(compute, kernel, (output.width + 7) / 8, (output.height + 7) / 8, 1);
            }

            private static RenderTexture Create(int width, int height)
            {
                RenderTexture texture = new RenderTexture(width, height, 0, RenderTextureFormat.ARGBHalf)
                {
                    enableRandomWrite = true,
                    filterMode = FilterMode.Bilinear,
                    wrapMode = TextureWrapMode.Clamp,
                    hideFlags = HideFlags.HideAndDontSave
                };
                texture.Create();
                return texture;
            }
        }
    }
}
