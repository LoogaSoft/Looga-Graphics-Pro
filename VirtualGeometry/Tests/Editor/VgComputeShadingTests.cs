using System;
using NUnit.Framework;
using UnityEditor;
using UnityEngine;
using Object = UnityEngine.Object;

namespace LoogaSoft.VirtualGeometry.Tests
{
    // Compute shading of the virtual geometry material bins (VgComputeShading): the material contract and the packing of
    // the shade target (LoogaFoliageVgShadeTarget.hlsl).
    public sealed class VgComputeShadingTests
    {
        private const string PackShaderPath =
            "Packages/com.loogasoft.loogagraphicspro/VirtualGeometry/Tests/Editor/LoogaVgShadePackTest.compute";

        #region Tests
        [TestCase("LoogaSoft/Foliage")]
        [TestCase("LoogaSoft/Bark")]
        public void FoliageShadersHaveASupportedComputeForm(string shaderName)
        {
            var material = new Material(Shader.Find(shaderName));
            try
            {
                string path = material.GetTag(VgComputeShading.ShadeComputeTag, false, string.Empty);
                var compute = Resources.Load<ComputeShader>(path);
                Assert.That(compute, Is.Not.Null, "compute shader " + path);
                Assert.That(compute.HasKernel("VgShadeTiles"), Is.True, "kernel");
                Assert.That(compute.IsSupported(compute.FindKernel("VgShadeTiles")), Is.True, "supported");
                Assert.That(material.FindPass(VgMaterials.ShadeCopyPassName), Is.GreaterThanOrEqualTo(0), "copy pass");
                VgComputeShading.ReadOptionalTextures(
                    material.GetTag(VgComputeShading.OptionalTexturesTag, false, string.Empty), out int[] flat,
                    out int[] volumes);
                Assert.That(flat.Length, Is.GreaterThan(0), "optional 2D globals");
                Assert.That(volumes.Length, Is.GreaterThan(0), "optional 3D globals");
            }
            finally
            {
                Object.DestroyImmediate(material);
            }
        }

        [Test]
        public void OptionalTexturesTagKeepsOnlyKnownDimensions()
        {
            VgComputeShading.ReadOptionalTextures("_A:2D  _B:3D bad _C:4D :2D", out int[] flat, out int[] volumes);
            Assert.That(flat, Is.EqualTo(new[] { Shader.PropertyToID("_A") }));
            Assert.That(volumes, Is.EqualTo(new[] { Shader.PropertyToID("_B") }));
        }

        // The copy pass must write the values of the resolve pass: GBuffer0 within one sRGB 8-bit step, GBuffer1 within
        // one 8-bit step, GBuffer2 within one signed 8-bit step (no _GBUFFER_NORMALS_OCT), GBuffer3 as halves.
        [Test]
        public void PackingKeepsTheGBufferValues()
        {
            var shader = AssetDatabase.LoadAssetAtPath<ComputeShader>(PackShaderPath);
            Assert.That(shader, Is.Not.Null, "test compute shader");
            Vector4[] input =
            {
                new(0f, 0f, 0f, 0f), new(0f, 0f, 0f, 0f), new(-1f, 1f, 0f, 0f), new(0f, 0f, 0f, 0f),
                new(1f, 1f, 1f, 1f), new(1f, 1f, 1f, 1f), new(0.577f, -0.577f, 0.577f, 1f), new(12.5f, 0.001f, 3f, 1f),
                new(0.5f, 0.25f, 0.002f, 0.3333f), new(0.04f, 0.5f, 0.75f, 0.2f), new(-0.004f, 0.3f, -0.9f, 0.5f),
                new(100f, 0.5f, 7f, 0.25f),
                new(0.18f, 0.9f, 0.04f, 1f), new(0.9f, 0.1f, 0.6f, 0.01f), new(0.25f, -0.25f, 0.93f, 0.75f),
                new(0.0004f, 2000f, 0.03f, 0.6f)
            };
            int cases = input.Length / 4;
            var output = new Vector4[input.Length];
            using (var inputBuffer = new GraphicsBuffer(GraphicsBuffer.Target.Structured, input.Length, 16))
            using (var outputBuffer = new GraphicsBuffer(GraphicsBuffer.Target.Structured, input.Length, 16))
            {
                inputBuffer.SetData(input);
                int kernel = shader.FindKernel("PackRoundTrip");
                shader.SetBuffer(kernel, "_PackInput", inputBuffer);
                shader.SetBuffer(kernel, "_PackOutput", outputBuffer);
                shader.SetInt("_PackCount", cases);
                shader.Dispatch(kernel, 1, 1, 1);
                outputBuffer.GetData(output);
            }
            for (int index = 0; index < cases; index++)
            {
                Vector4 albedo = input[index * 4];
                Vector4 result = output[index * 4];
                for (int channel = 0; channel < 3; channel++)
                {
                    Assert.That(LinearToSrgb(result[channel]), Is.EqualTo(LinearToSrgb(albedo[channel])).Within(0.6f / 255f),
                        $"case {index} GBuffer0 channel {channel}");
                }
                Assert.That(result.w, Is.EqualTo(albedo.w).Within(0.6f / 255f), $"case {index} GBuffer0 alpha");
                AssertClose(input[index * 4 + 1], output[index * 4 + 1], 0.6f / 255f, $"case {index} GBuffer1");
                AssertClose(input[index * 4 + 2], output[index * 4 + 2], 0.6f / 127f, $"case {index} GBuffer2");
                for (int channel = 0; channel < 4; channel++)
                {
                    float value = input[index * 4 + 3][channel];
                    Assert.That(output[index * 4 + 3][channel], Is.EqualTo(value).Within(Math.Abs(value) / 1024f + 1e-6f),
                        $"case {index} GBuffer3 channel {channel}");
                }
            }
        }
        #endregion

        #region Helpers
        private static void AssertClose(Vector4 expected, Vector4 actual, float tolerance, string message)
        {
            for (int channel = 0; channel < 4; channel++)
            {
                Assert.That(actual[channel], Is.EqualTo(expected[channel]).Within(tolerance), message + " channel " + channel);
            }
        }

        // The sRGB transfer function of the G-buffer albedo target.
        private static float LinearToSrgb(float value)
        {
            value = Mathf.Clamp01(value);
            return value <= 0.0031308f ? value * 12.92f : 1.055f * Mathf.Pow(value, 1f / 2.4f) - 0.055f;
        }
        #endregion
    }
}
