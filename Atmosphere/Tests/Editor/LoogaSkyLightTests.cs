using System;
using NUnit.Framework;
using UnityEngine;
using UnityEngine.Experimental.Rendering;
using UnityEngine.Rendering;

namespace LoogaSoft.Atmosphere.Tests
{
    /// <summary>
    /// Checks the sky light kernels with test patterns: cube orientation, the Unity SH convention and the prefilter.
    /// </summary>
    public sealed class LoogaSkyLightTests
    {
        private const int Size = LoogaSkyLightCapture.CaptureSize;
        private const int Groups = Size / 8;

        private ComputeShader _compute;
        private RenderTexture _faces;
        private RenderTexture _cube;
        private GraphicsBuffer _partials;
        private GraphicsBuffer _output;
        private GraphicsBuffer _ground;

        [SetUp]
        public void SetUp()
        {
            _compute = Resources.Load<ComputeShader>("LoogaSkyLight");
            _faces = LoogaSkyLightCapture.CreateTexture("Test faces", TextureDimension.Tex2DArray);
            _cube = LoogaSkyLightCapture.CreateTexture("Test cube", TextureDimension.Cube);
            _partials = new GraphicsBuffer(GraphicsBuffer.Target.Structured, Groups * Groups * 6 * 9, 16);
            _output = new GraphicsBuffer(GraphicsBuffer.Target.Structured, 9, 16);
            _ground = new GraphicsBuffer(GraphicsBuffer.Target.Structured, 1, 16);
        }

        [TearDown]
        public void TearDown()
        {
            _faces.Release();
            UnityEngine.Object.DestroyImmediate(_faces);
            _cube.Release();
            UnityEngine.Object.DestroyImmediate(_cube);
            _partials.Dispose();
            _output.Dispose();
            _ground.Dispose();
        }

        [Test]
        public void CubeFacesMatchHardwareSampling()
        {
            Vector4[] sh = CaptureAndProject(1f);
            // Pattern r = x/2 + 1/2, g = y/2 + 1/2, b = z/2 + 1/2. The projection of x/2 onto 0.488603 x is
            // 0.5 x 0.488603 x 4 pi / 3 = 1.0233; of 1/2 onto 0.282095 it is 0.5 x 0.282095 x 4 pi = 1.7725.
            const float linear = 1.0233f;
            const float constant = 1.7725f;
            for (int channel = 0; channel < 3; channel++)
            {
                Assert.That(sh[0][channel], Is.EqualTo(constant).Within(0.02f), $"L00 channel {channel}");
            }

            // Unity order: 1 = y, 2 = z, 3 = x.
            Assert.That(sh[3].x, Is.EqualTo(linear).Within(0.02f), "x in red");
            Assert.That(sh[1].y, Is.EqualTo(linear).Within(0.02f), "y in green");
            Assert.That(sh[2].z, Is.EqualTo(linear).Within(0.02f), "z in blue");
            Assert.That(Mathf.Abs(sh[1].x) + Mathf.Abs(sh[2].x) + Mathf.Abs(sh[1].z) + Mathf.Abs(sh[3].z),
                Is.LessThan(0.02f), "cross terms");
        }

        [Test]
        public void UniformSkyGivesUnityAmbientOfOne()
        {
            SphericalHarmonicsL2 probe = ToProbe(CaptureAndProject(2f));
            Color[] results = new Color[3];
            probe.Evaluate(new[] { Vector3.up, Vector3.down, Vector3.right }, results);
            foreach (Color result in results)
            {
                Assert.That(result.g, Is.EqualTo(1f).Within(0.01f));
            }
        }

        [Test]
        public void UpperHemisphereSkyLightsUpFacesOnly()
        {
            SphericalHarmonicsL2 probe = ToProbe(CaptureAndProject(3f));
            Color[] results = new Color[3];
            probe.Evaluate(new[] { Vector3.up, Vector3.down, Vector3.forward }, results);
            // Exact: up 1, down 0, sideways 0.5. Second order SH ringing is a few percent.
            Assert.That(results[0].g, Is.EqualTo(1f).Within(0.05f), "up");
            Assert.That(results[1].g, Is.EqualTo(0f).Within(0.05f), "down");
            Assert.That(results[2].g, Is.EqualTo(0.5f).Within(0.03f), "sideways");
        }

        [Test]
        public void PrefilterKeepsUniformSky()
        {
            Capture(2f);
            int kernel = _compute.FindKernel("PrefilterSpecular");
            RenderTexture reflection = LoogaSkyLightCapture.CreateTexture("Test reflection", TextureDimension.Tex2DArray);
            try
            {
                using (var cmd = new CommandBuffer { name = "Looga sky light prefilter test" })
                {
                    cmd.SetComputeVectorParam(_compute, "_LoogaSkyLightParams", new Vector4(Size, 6360.05f, 0f, 2f));
                    cmd.SetComputeTextureParam(_compute, kernel, "_LoogaSkyLightCapture", _cube);
                    for (int mip = 1; mip < 8; mip++)
                    {
                        int size = Mathf.Max(1, Size >> mip);
                        cmd.SetComputeVectorParam(_compute, "_LoogaSkyLightPrefilterParams",
                            new Vector4(size, LoogaSkyLightCapture.GetRoughnessOfMip(mip), 64f, 8f));
                        cmd.SetComputeTextureParam(_compute, kernel, "_LoogaSkyLightCubeOutput", reflection, mip);
                        cmd.DispatchCompute(_compute, kernel, (size + 7) / 8, (size + 7) / 8, 6);
                    }

                    Graphics.ExecuteCommandBuffer(cmd);
                }

                for (int mip = 1; mip < 8; mip++)
                {
                    AsyncGPUReadbackRequest request = AsyncGPUReadback.Request(reflection, mip, 0, Mathf.Max(1, Size >> mip),
                        0, Mathf.Max(1, Size >> mip), 0, 6, TextureFormat.RGBAFloat);
                    request.WaitForCompletion();
                    for (int layer = 0; layer < 6; layer++)
                    {
                        foreach (Color texel in request.GetData<Color>(layer))
                        {
                            Assert.That(texel.g, Is.EqualTo(1f).Within(0.01f), $"mip {mip} face {layer}");
                        }
                    }
                }
            }
            finally
            {
                reflection.Release();
                UnityEngine.Object.DestroyImmediate(reflection);
            }
        }

        [Test]
        public void RoughnessOfMipFollowsUnityMapping()
        {
            Assert.That(LoogaSkyLightCapture.GetRoughnessOfMip(0), Is.EqualTo(0f).Within(1e-5f));
            Assert.That(LoogaSkyLightCapture.GetRoughnessOfMip(6), Is.EqualTo(1f).Within(1e-4f));
            for (int mip = 1; mip < 6; mip++)
            {
                float perceptual = Mathf.Sqrt(LoogaSkyLightCapture.GetRoughnessOfMip(mip));
                float unityMip = perceptual * (1.7f - 0.7f * perceptual) * 6f;
                Assert.That(unityMip, Is.EqualTo(mip).Within(1e-3f), $"mip {mip}");
            }
        }

        #region Helpers
        private void Capture(float pattern)
        {
            int kernel = _compute.FindKernel("CaptureSky");
            using var cmd = new CommandBuffer { name = "Looga sky light test capture" };
            cmd.SetComputeVectorParam(_compute, "_LoogaSkyLightParams", new Vector4(Size, 6360.05f, 0f, pattern));
            cmd.SetComputeBufferParam(_compute, kernel, "_LoogaSkyLightGroundIrradiance", _ground);
            cmd.SetComputeTextureParam(_compute, kernel, "_LoogaSkyLightCubeOutput", _faces, 0);
            cmd.SetComputeTextureParam(_compute, kernel, "_LoogaAtmosphereTransmittanceLut", Texture2D.blackTexture);
            cmd.SetComputeTextureParam(_compute, kernel, "_LoogaAtmosphereSkyViewLut", Texture2D.blackTexture);
            cmd.SetComputeTextureParam(_compute, kernel, "_LoogaCloudLayerMap", Texture2D.blackTexture);
            cmd.DispatchCompute(_compute, kernel, Groups, Groups, 6);
            for (int face = 0; face < 6; face++)
            {
                cmd.CopyTexture(_faces, face, 0, _cube, face, 0);
            }

            cmd.GenerateMips(_cube);
            Graphics.ExecuteCommandBuffer(cmd);
        }

        private Vector4[] CaptureAndProject(float pattern)
        {
            Capture(pattern);
            int project = _compute.FindKernel("ProjectSH");
            int reduce = _compute.FindKernel("ReduceSH");
            using (var cmd = new CommandBuffer { name = "Looga sky light test projection" })
            {
                cmd.SetComputeVectorParam(_compute, "_LoogaSkyLightParams", new Vector4(Size, 6360.05f, 0f, pattern));
                cmd.SetComputeTextureParam(_compute, project, "_LoogaSkyLightCapture", _cube);
                cmd.SetComputeBufferParam(_compute, project, "_LoogaSkyLightShPartials", _partials);
                cmd.DispatchCompute(_compute, project, Groups, Groups, 6);
                cmd.SetComputeBufferParam(_compute, reduce, "_LoogaSkyLightShPartialsInput", _partials);
                cmd.SetComputeBufferParam(_compute, reduce, "_LoogaSkyLightShOutput", _output);
                cmd.SetComputeIntParam(_compute, "_LoogaSkyLightShPartialCount", Groups * Groups * 6);
                cmd.DispatchCompute(_compute, reduce, 1, 1, 1);
                Graphics.ExecuteCommandBuffer(cmd);
            }

            var data = new Vector4[9];
            _output.GetData(data);
            return data;
        }

        private static SphericalHarmonicsL2 ToProbe(Vector4[] radiance)
        {
            using var native = new Unity.Collections.NativeArray<Vector4>(radiance, Unity.Collections.Allocator.Temp);
            return LoogaSkyLightCapture.ToUnityProbe(native);
        }
        #endregion
    }
}
