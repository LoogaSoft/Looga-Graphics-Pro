using NUnit.Framework;
using UnityEngine;
using UnityEngine.Rendering;

namespace LoogaSoft.Atmosphere.Tests
{
    /// <summary>
    /// Checks the volumetric fog grid and kernels against closed forms for a uniform medium.
    /// </summary>
    public sealed class LoogaVolumetricFogTests
    {
        private const int GridXY = 8;
        private const int GridZ = 32;
        private const float Near = 0.3f;
        private const float Far = 60f;

        private ComputeShader _compute;

        [SetUp]
        public void SetUp()
        {
            _compute = Resources.Load<ComputeShader>("LoogaVolumetricFog");
        }

        [Test]
        public void GridZParamsPutFirstAndLastSliceAtNearAndFar()
        {
            Vector3 zParams = LoogaVolumetricFogRenderer.GetGridZParams(Near, 0f, Far, 128);
            Assert.That(Slice(zParams, Near + 0.095f), Is.EqualTo(0f).Within(1e-3f), "slice at the near offset");
            Assert.That(Slice(zParams, Far), Is.EqualTo(128f).Within(1e-3f), "slice at the far distance");
            Assert.That(Depth(zParams, 64f), Is.GreaterThan(Near).And.LessThan(Far), "middle slice depth");
            Assert.That(Depth(zParams, Slice(zParams, 17f)), Is.EqualTo(17f).Within(1e-3f), "depth and slice invert");
        }

        [Test]
        public void FinalIntegrationMatchesUniformMedium()
        {
            var luminance = new Vector3(1f, 0.8f, 0.6f);
            const float extinction = 0.05f;
            Vector3 zParams = LoogaVolumetricFogRenderer.GetGridZParams(Near, 0f, Far, GridZ);
            var input = new Texture3D(GridXY, GridXY, GridZ, TextureFormat.RGBAFloat, false);
            var fill = new Color[GridXY * GridXY * GridZ];
            for (int index = 0; index < fill.Length; index++)
            {
                fill[index] = new Color(luminance.x * extinction, luminance.y * extinction, luminance.z * extinction,
                    extinction);
            }

            input.SetPixels(fill);
            input.Apply();
            RenderTexture output = CreateVolume();
            try
            {
                int kernel = _compute.FindKernel("FinalIntegration");
                using var cmd = new CommandBuffer { name = "Looga volumetric fog integration test" };
                SetGrid(cmd, zParams);
                cmd.SetComputeTextureParam(_compute, kernel, "_LoogaVfLightScattering", input);
                cmd.SetComputeTextureParam(_compute, kernel, "_LoogaVfIntegratedOutput", output);
                cmd.DispatchCompute(_compute, kernel, 1, 1, 1);
                Graphics.ExecuteCommandBuffer(cmd);
                Color[] texels = Read(output);

                // Centre column: the march starts on the slice 0 boundary and ends in each slice centre.
                int x = 4, y = 4;
                Vector3 start = CellPosition(zParams, new Vector3(x + 0.5f, y + 0.5f, 0f));
                for (int z = 0; z < GridZ; z += 5)
                {
                    float distance = Vector3.Distance(start, CellPosition(zParams, new Vector3(x + 0.5f, y + 0.5f, z + 0.5f)));
                    float transmittance = Mathf.Exp(-extinction * distance);
                    Color actual = texels[(z * GridXY + y) * GridXY + x];
                    Assert.That(actual.a, Is.EqualTo(transmittance).Within(2e-3f), $"transmittance slice {z}");
                    Assert.That(actual.r, Is.EqualTo(luminance.x * (1f - transmittance)).Within(2e-3f), $"light r slice {z}");
                    Assert.That(actual.b, Is.EqualTo(luminance.z * (1f - transmittance)).Within(2e-3f), $"light b slice {z}");
                }
            }
            finally
            {
                Object.DestroyImmediate(input);
                output.Release();
                Object.DestroyImmediate(output);
            }
        }

        [Test]
        public void LightScatteringOfUniformSkyIsSkyTimesScattering()
        {
            const float density = 0.004f;
            var sky = new Vector3(0.3f, 0.4f, 0.6f);
            var albedo = new Vector3(0.9f, 0.8f, 0.7f);
            Vector3 zParams = LoogaVolumetricFogRenderer.GetGridZParams(Near, 0f, Far, GridZ);
            RenderTexture output = CreateVolume();
            RenderTexture history = CreateVolume();
            var volumes = new GraphicsBuffer(GraphicsBuffer.Target.Structured, 1, 80);
            try
            {
                int kernel = _compute.FindKernel("LightScattering");
                using var cmd = new CommandBuffer { name = "Looga volumetric fog scattering test" };
                cmd.SetComputeVectorParam(_compute, "_LoogaLocalFogVolumeParams", Vector4.zero);
                cmd.SetComputeBufferParam(_compute, kernel, "_LoogaLocalFogVolumes", volumes);
                SetGrid(cmd, zParams);
                cmd.SetComputeMatrixParam(_compute, "_LoogaVfPrevViewProjection", Matrix4x4.identity);
                cmd.SetComputeVectorParam(_compute, "_LoogaVfJitter", new Vector4(0.5f, 0.5f, 0.5f, 0f));
                cmd.SetComputeVectorArrayParam(_compute, "_LoogaVfSuperJitter",
                    new[] { new Vector4(0.5f, 0.5f, 0.5f, 0f), new Vector4(0.2f, 0.7f, 0.3f, 0f),
                        new Vector4(0.8f, 0.1f, 0.6f, 0f), new Vector4(0.4f, 0.9f, 0.9f, 0f) });
                // Uniform density (no falloff), extinction factor 0.5 (Unreal).
                cmd.SetComputeVectorParam(_compute, "_LoogaVfHeightFog", new Vector4(density, 0f, 0f, 0.5f));
                cmd.SetComputeVectorParam(_compute, "_LoogaVfHeightFog2", Vector4.zero);
                cmd.SetComputeVectorParam(_compute, "_LoogaVfAlbedo", new Vector4(albedo.x, albedo.y, albedo.z, 0f));
                cmd.SetComputeVectorParam(_compute, "_LoogaVfEmissive", Vector4.zero);
                cmd.SetComputeVectorParam(_compute, "_LoogaVfSun", Vector4.zero);
                cmd.SetComputeVectorParam(_compute, "_LoogaVfSkyR", new Vector4(0f, 0f, 0f, sky.x));
                cmd.SetComputeVectorParam(_compute, "_LoogaVfSkyG", new Vector4(0f, 0f, 0f, sky.y));
                cmd.SetComputeVectorParam(_compute, "_LoogaVfSkyB", new Vector4(0f, 0f, 0f, sky.z));
                cmd.SetComputeTextureParam(_compute, kernel, "_LoogaVfHistory", history);
                cmd.SetComputeTextureParam(_compute, kernel, "_LoogaVfLightScatteringOutput", output);
                cmd.DispatchCompute(_compute, kernel, GridXY / 4, GridXY / 4, GridZ / 4);
                Graphics.ExecuteCommandBuffer(cmd);
                Color[] texels = Read(output);

                float extinction = density * 0.5f;
                foreach (int index in new[] { 0, 777, texels.Length - 1 })
                {
                    Color actual = texels[index];
                    Assert.That(actual.a, Is.EqualTo(extinction).Within(1e-5f), $"extinction texel {index}");
                    Assert.That(actual.r, Is.EqualTo(sky.x * albedo.x * extinction).Within(1e-5f), $"r texel {index}");
                    Assert.That(actual.b, Is.EqualTo(sky.z * albedo.z * extinction).Within(1e-5f), $"b texel {index}");
                }
            }
            finally
            {
                volumes.Release();
                output.Release();
                history.Release();
                Object.DestroyImmediate(output);
                Object.DestroyImmediate(history);
            }
        }

        [Test]
        public void LocalFogVolumeTransmittanceMatchesNumericIntegration()
        {
            ComputeShader test = Resources.Load<ComputeShader>("LoogaLocalFogVolumeTest");
            const float radius = 7.5f;
            // Radial 0.3 per m, height 0.2 per m with falloff 2 per radius and offset -0.2 radii, up = +y.
            var volume = new[]
            {
                new Vector4(0f, 0f, 0f, radius), new Vector4(0f, 1f, 0f, 0f), new Vector4(0.3f, 0.2f, 2f, -0.2f),
                new Vector4(1f, 1f, 1f, 0.2f), Vector4.zero
            };
            Vector4[] rays =
            {
                // Segments inside the sphere: the caller clips the rays to the sphere (as the fog pass does).
                new Vector4(-0.9f, 0.1f, 0f, 1.8f), new Vector4(1f, 0f, 0f, 0f),
                new Vector4(-0.5f, -0.5f, 0.3f, 0.8f), new Vector4(1f, 0.2f, 0f, 0f),
                new Vector4(0.2f, 0.3f, -0.8f, 1.4f), new Vector4(0f, 0f, 1f, 0f),
                new Vector4(0f, -0.9f, 0f, 1.7f), new Vector4(0f, 1f, 0f, 0f)
            };
            int rayCount = rays.Length / 2;
            using var volumeBuffer = new GraphicsBuffer(GraphicsBuffer.Target.Structured, 1, 80);
            using var rayBuffer = new GraphicsBuffer(GraphicsBuffer.Target.Structured, rays.Length, 16);
            using var resultBuffer = new GraphicsBuffer(GraphicsBuffer.Target.Structured, rayCount, 4);
            volumeBuffer.SetData(volume);
            rayBuffer.SetData(rays);
            int kernel = test.FindKernel("EvaluateTransmittance");
            test.SetBuffer(kernel, "_LoogaLocalFogVolumes", volumeBuffer);
            test.SetBuffer(kernel, "_LoogaTestRays", rayBuffer);
            test.SetBuffer(kernel, "_LoogaTestResult", resultBuffer);
            test.SetInt("_LoogaTestRayCount", rayCount);
            test.Dispatch(kernel, 1, 1, 1);
            var actual = new float[rayCount];
            resultBuffer.GetData(actual);

            for (int ray = 0; ray < rayCount; ray++)
            {
                Vector3 start = rays[ray * 2];
                Vector3 direction = ((Vector3)rays[ray * 2 + 1]).normalized;
                float length = rays[ray * 2].w;
                // Unreal densities in unit space: radial 0.75 x D x (1 - d^2) inside the sphere, height D x
                // exp(-falloff (y - offset)) inside the sphere; the coverages combine; the depth scales by the radius.
                const int steps = 20000;
                double radialDepth = 0.0, heightDepth = 0.0;
                for (int step = 0; step < steps; step++)
                {
                    Vector3 position = start + direction * (length * (step + 0.5f) / steps);
                    float distanceSquared = position.sqrMagnitude;
                    if (distanceSquared >= 1f) continue;
                    radialDepth += 0.75 * 0.3 * (1.0 - distanceSquared);
                    heightDepth += 0.2 * System.Math.Exp(-2.0 * (position.y + 0.2));
                }

                radialDepth *= length / steps;
                heightDepth *= length / steps;
                double combined = 1.0 - (1.0 - System.Math.Exp(-radialDepth)) * (1.0 - System.Math.Exp(-heightDepth));
                float expected = (float)System.Math.Pow(combined, radius);
                Assert.That(actual[ray], Is.EqualTo(expected).Within(2e-3f + 0.01f * expected), $"ray {ray}");
            }
        }

        #region Helpers
        private static float Slice(Vector3 zParams, float depth)
        {
            return Mathf.Log(depth * zParams.x + zParams.y, 2f) * zParams.z;
        }

        private static float Depth(Vector3 zParams, float slice)
        {
            return (Mathf.Pow(2f, slice / zParams.z) - zParams.y) / zParams.x;
        }

        // Camera at the origin looking along +z, a 90 degree square view: corner vectors reach view depth 1.
        private static Vector3 CellPosition(Vector3 zParams, Vector3 gridPosition)
        {
            float u = gridPosition.x / GridXY, v = gridPosition.y / GridXY;
            var corner = new Vector3(u * 2f - 1f, v * 2f - 1f, 1f);
            return corner * Depth(zParams, Mathf.Max(gridPosition.z, 0f));
        }

        private void SetGrid(CommandBuffer cmd, Vector3 zParams)
        {
            cmd.SetComputeVectorParam(_compute, "_LoogaVfCorner0", new Vector4(-1f, -1f, 1f, 0f));
            cmd.SetComputeVectorParam(_compute, "_LoogaVfCorner1", new Vector4(1f, -1f, 1f, 0f));
            cmd.SetComputeVectorParam(_compute, "_LoogaVfCorner2", new Vector4(-1f, 1f, 1f, 0f));
            cmd.SetComputeVectorParam(_compute, "_LoogaVfCorner3", new Vector4(1f, 1f, 1f, 0f));
            cmd.SetComputeVectorParam(_compute, "_LoogaVfCamera", new Vector4(0f, 0f, 0f, 1f));
            cmd.SetComputeVectorParam(_compute, "_LoogaVfGridSize", new Vector4(GridXY, GridXY, GridZ, 1f / GridZ));
            cmd.SetComputeVectorParam(_compute, "_LoogaVfGridUvScale", new Vector4(1f, 1f, 0f, 0f));
            cmd.SetComputeVectorParam(_compute, "_LoogaVfGridZParams", new Vector4(zParams.x, zParams.y, zParams.z, 1e8f));
        }

        private static RenderTexture CreateVolume()
        {
            var volume = new RenderTexture(GridXY, GridXY, 0, RenderTextureFormat.ARGBFloat)
            {
                dimension = TextureDimension.Tex3D,
                volumeDepth = GridZ,
                enableRandomWrite = true,
                hideFlags = HideFlags.HideAndDontSave
            };
            volume.Create();
            return volume;
        }

        private static Color[] Read(RenderTexture volume)
        {
            AsyncGPUReadbackRequest request = AsyncGPUReadback.Request(volume, 0, 0, GridXY, 0, GridXY, 0, GridZ,
                TextureFormat.RGBAFloat);
            request.WaitForCompletion();
            Assert.That(request.hasError, Is.False, "GPU readback failed");
            var texels = new Color[GridXY * GridXY * GridZ];
            for (int slice = 0; slice < request.layerCount; slice++)
            {
                Unity.Collections.NativeArray<Color>.Copy(request.GetData<Color>(slice), 0, texels,
                    slice * GridXY * GridXY, GridXY * GridXY);
            }

            return texels;
        }
        #endregion
    }
}
