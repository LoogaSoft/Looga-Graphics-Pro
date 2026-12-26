using System;
using NUnit.Framework;
using UnityEditor;
using UnityEngine;
using UnityEngine.Experimental.Rendering;
using UnityEngine.Rendering;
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
        [TestCase("LoogaSoft/Lit")]
        public void ShadersHaveASupportedComputeForm(string shaderName)
        {
            var material = new Material(Shader.Find(shaderName));
            try
            {
                string path = material.GetTag(VgComputeShading.ShadeComputeTag, false, string.Empty);
                var compute = Resources.Load<ComputeShader>(path);
                Assert.That(compute, Is.Not.Null, "compute shader " + path);
                Assert.That(compute.HasKernel("VgShadeTiles"), Is.True, "kernel");
                Assert.That(compute.IsSupported(compute.FindKernel("VgShadeTiles")), Is.True, "supported");
                Assert.That(compute.keywordSpace.FindKeyword(VgComputeShading.AssembliesKeyword).isValid, Is.True,
                    "variant for assembly meshes");
                Assert.That(material.FindPass(VgMaterials.ShadeCopyPassName), Is.GreaterThanOrEqualTo(0), "copy pass");
                VgComputeShading.ReadOptionalTextures(
                    material.GetTag(VgComputeShading.OptionalTexturesTag, false, string.Empty), out int[] flat,
                    out int[] volumes, out _);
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
            VgComputeShading.ReadOptionalTextures("_A:2D  _B:3D bad _C:4D :2D _D:2DArray", out int[] flat,
                out int[] volumes, out int[] arrays);
            Assert.That(flat, Is.EqualTo(new[] { Shader.PropertyToID("_A") }));
            Assert.That(volumes, Is.EqualTo(new[] { Shader.PropertyToID("_B") }));
            Assert.That(arrays, Is.EqualTo(new[] { Shader.PropertyToID("_D") }));
        }

        [Test]
        public void MaterialValuesTagKeepsOnlyKnownTypes()
        {
            VgComputeShading.MaterialValue[] values =
                VgComputeShading.ReadMaterialValues("_A:2D  _B:Vector bad _C:3D _D:Float :2D");
            Assert.That(values.Length, Is.EqualTo(3));
            Assert.That(values[0].Id, Is.EqualTo(Shader.PropertyToID("_A")));
            Assert.That(values[0].Type, Is.EqualTo(VgComputeShading.MaterialValueType.Texture2D));
            Assert.That(values[1].Type, Is.EqualTo(VgComputeShading.MaterialValueType.Vector));
            Assert.That(values[2].Id, Is.EqualTo(Shader.PropertyToID("_D")));
            Assert.That(values[2].Type, Is.EqualTo(VgComputeShading.MaterialValueType.Float));
        }

        // The copy pass must write the values of the resolve pass: GBuffer0 within one sRGB 8-bit step, GBuffer1 within
        // one 8-bit step, GBuffer2 within one signed 8-bit step (no _GBUFFER_NORMALS_OCT), GBuffer3 as halves.
        [Test]
        public void OnlyAnOwnerSendsMaterialValuesToThePixelPass()
        {
            var material = new Material(Shader.Find("LoogaSoft/Lit"));
            try
            {
                Assert.That(VgMaterialValues.NeedsPixelPass(material, out _), Is.False, "no owner");
                VgMaterialValues.RequirePixelPass(material, "test");
                Assert.That(VgMaterialValues.NeedsPixelPass(material, out string reason), Is.True, "required");
                Assert.That(reason, Is.EqualTo("test"));
                Assert.That(VgMaterialValues.TryGet(material, out _), Is.False, "no block");
                VgMaterialValues.Set(material, new MaterialPropertyBlock());
                Assert.That(VgMaterialValues.NeedsPixelPass(material, out _), Is.False, "block");
                Assert.That(VgMaterialValues.TryGet(material, out _), Is.True, "block");
            }
            finally
            {
                VgMaterialValues.Remove(material);
                Object.DestroyImmediate(material);
            }
        }

        [Test]
        public void PixelPassReasonNamesTheUnsupportedKeyword()
        {
            var material = new Material(Shader.Find("LoogaSoft/Lit"));
            try
            {
                var shading = new VgComputeShading();
                Assert.That(shading.Shades(material, out _), Is.True, "compute");
                Assert.That(shading.PixelPassReason(material, out _), Is.Null, "compute");
                material.EnableKeyword("_USE_BACKLIGHTING");
                Assert.That(shading.Shades(material, out _), Is.False, "pixel pass");
                Assert.That(shading.PixelPassReason(material, out bool wholeShader), Does.Contain("_USE_BACKLIGHTING"));
                Assert.That(wholeShader, Is.False);
            }
            finally
            {
                Object.DestroyImmediate(material);
            }
        }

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

        // Packed shading: the pixel list of each bin holds each pixel of the bin once and no other pixel, and the dispatch
        // covers the list. The target is not a multiple of the tile size, and one bin needs more than one dispatch row.
        [TestCase(333, 211, 7)]
        [TestCase(1921, 1083, 3)]
        public void PixelListsHoldEachPixelOfABinOnce(int width, int height, int bins)
        {
            var shader = Resources.Load<ComputeShader>("LoogaVgClassify");
            var random = new System.Random(5);
            var codes = new ushort[width * height];
            for (int index = 0; index < codes.Length; index++)
            {
                // Bin 0 fills most pixels. 0 = no virtual geometry. The high bits are the voxel of a brick pixel.
                int bin = random.Next(3) > 0 ? 1 : random.Next(bins + 1);
                codes[index] = (ushort)(bin == 0 ? 0 : bin | (random.Next(65) << 9));
            }
            // A texture asset cannot have the integer format of the pixel bins, so the words go through R16_UNorm.
            var upload = new Texture2D(width, height, GraphicsFormat.R16_UNorm, TextureCreationFlags.None);
            var texture = new RenderTexture(new RenderTextureDescriptor(width, height, GraphicsFormat.R16_UInt, 0));
            using var data = new GraphicsBuffer(GraphicsBuffer.Target.Raw, 768, 4);
            using var list = new GraphicsBuffer(GraphicsBuffer.Target.Raw, width * height, 4);
            using var dispatch = new GraphicsBuffer(GraphicsBuffer.Target.Raw, 768, 4);
            using var table = new GraphicsBuffer(GraphicsBuffer.Target.Raw, 1, 4);
            try
            {
                upload.SetPixelData(codes, 0);
                upload.Apply(false);
                texture.Create();
                Graphics.CopyTexture(upload, texture);
                int across = (width + 7) / 8;
                int down = (height + 7) / 8;
                shader.SetInts("_VgClassifyParameters", bins, 1, across, 1);
                shader.SetInts("_VgClassifySize", width, height, across * down, 0);
                shader.SetInts("_VgGroupLists", 0, 0, 0, 0);
                foreach (string name in new[] { "VgPixelListClear", "VgPixelListCount", "VgPixelListPrefix", "VgPixelListScatter" })
                {
                    int kernel = shader.FindKernel(name);
                    shader.SetBuffer(kernel, "_VgPixelListData", data);
                    if (name is "VgPixelListCount" or "VgPixelListScatter")
                    {
                        shader.SetTexture(kernel, "_VgPixelBinsRead", texture);
                    }
                    if (name == "VgPixelListPrefix")
                    {
                        shader.SetBuffer(kernel, "_VgBinDispatch", dispatch);
                        shader.SetBuffer(kernel, "_VgDeformedCount", list);
                        shader.SetBuffer(kernel, "_VgBrickPlacesCount", list);
                    }
                    if (name is "VgPixelListPrefix" or "VgPixelListScatter") shader.SetBuffer(kernel, "_VgGroupTable", table);
                    if (name == "VgPixelListScatter") shader.SetBuffer(kernel, "_VgPixelList", list);
                    bool tiles = name is "VgPixelListCount" or "VgPixelListScatter";
                    shader.Dispatch(kernel, tiles ? across : name == "VgPixelListClear" ? 4 : 1, tiles ? down : 1, 1);
                }
                var words = new uint[768];
                var pixels = new uint[width * height];
                var groups = new uint[768];
                data.GetData(words);
                list.GetData(pixels);
                dispatch.GetData(groups);
                var seen = new bool[codes.Length];
                int wrong = 0;
                for (int bin = 0; bin < bins; bin++)
                {
                    int count = (int)words[bin];
                    Assert.That(count, Is.EqualTo(Array.FindAll(codes, code => (code & 511) == bin + 1).Length), "bin " + bin);
                    Assert.That(groups[bin * 3] * groups[bin * 3 + 1] * 64, Is.GreaterThanOrEqualTo(count), "groups " + bin);
                    Assert.That(groups[bin * 3], Is.LessThanOrEqualTo(1024), "row " + bin);
                    for (int entry = 0; entry < count; entry++)
                    {
                        uint pixel = pixels[words[256 + bin] + entry];
                        int index = (int)((pixel >> 16) * width + (pixel & 0xFFFF));
                        if (seen[index] || (codes[index] & 511) != bin + 1) wrong++;
                        seen[index] = true;
                    }
                }
                Assert.That(wrong, Is.Zero, "wrong or repeated pixels");
            }
            finally
            {
                texture.Release();
                Object.DestroyImmediate(texture);
                Object.DestroyImmediate(upload);
            }
        }

        // Shared shading: each pixel shades or points to a pixel of its 2 x 2 block that shades and has the same bin, instance and
        // about the same depth. No shading serves more pixels than allowed, and over frames each pixel shades.
        [TestCase(2)]
        [TestCase(4)]
        public void SharedPixelsPointToAShadedPixelOfTheirSurface(int pixelsPerShade)
        {
            const int width = 67;
            const int height = 45;
            const int clusters = 32;
            const float tolerance = 0.01f;
            var shader = Resources.Load<ComputeShader>("LoogaVgClassify");
            var random = new System.Random(7);
            var codes = new ushort[width * height];
            var visibility = new uint[width * height * 2];
            // The entries of the visible list (VG_TRIANGLE_ENTRY_WORDS): the instance, the cluster and no card. Two clusters of each
            // instance.
            const int words = 3;
            var entries = new uint[clusters * words];
            for (int entry = 0; entry < clusters; entry++)
            {
                entries[entry * words] = (uint)(entry / 2);
                entries[entry * words + 1] = (uint)entry;
            }
            for (int index = 0; index < codes.Length; index++)
            {
                int bin = random.Next(5) == 0 ? random.Next(3) : 1;
                int entry = random.Next(6) == 0 ? 5 : random.Next(2);
                codes[index] = (ushort)bin;
                visibility[index * 2] = bin == 0 ? 0u : (uint)((entry + 1) << 7);
                visibility[index * 2 + 1] = (uint)BitConverter.SingleToInt32Bits(random.Next(6) == 0 ? 0.6f : 0.5f);
            }
            var upload = new Texture2D(width, height, GraphicsFormat.R16_UNorm, TextureCreationFlags.None);
            var bins = new RenderTexture(new RenderTextureDescriptor(width, height, GraphicsFormat.R16_UInt, 0));
            var output = new RenderTexture(new RenderTextureDescriptor(width, height, GraphicsFormat.R16_UInt, 0) { enableRandomWrite = true });
            var noVisibility = new RenderTexture(new RenderTextureDescriptor(1, 1, GraphicsFormat.R32G32_UInt, 0));
            using var visible = new GraphicsBuffer(GraphicsBuffer.Target.Raw, entries.Length, 4);
            using var pixels = new GraphicsBuffer(GraphicsBuffer.Target.Structured, width * height, 8);
            try
            {
                upload.SetPixelData(codes, 0);
                upload.Apply(false);
                bins.Create();
                output.Create();
                noVisibility.Create();
                Graphics.CopyTexture(upload, bins);
                visible.SetData(entries);
                pixels.SetData(visibility);
                int kernel = shader.FindKernel("VgShareShading");
                shader.SetInts("_VgClassifySize", width, height, 0, 0);
                shader.SetInts("_VgGroupLists", 0, 0, 0, 0);
                shader.SetInt("_VgVisibilityFromBuffer", 1);
                shader.SetInt("_VgVisibilityWidth", width);
                shader.SetInt("_VgFirstBrickList", 0);
                shader.SetFloat("_VgShareDepth", tolerance);
                shader.SetBuffer(kernel, "_VgVisible", visible);
                shader.SetBuffer(kernel, "_VgVisibilityBuffer", pixels);
                shader.SetTexture(kernel, "_VgVisibilityTexture", noVisibility);
                shader.SetTexture(kernel, "_VgPixelBinsRead", bins);
                shader.SetTexture(kernel, "_VgShadeBins", output);
                var shaded = new bool[codes.Length];
                int shared = 0;
                for (int frame = 0; frame < 16; frame++)
                {
                    shader.SetInts("_VgShare", pixelsPerShade, frame, 1, 0);
                    shader.Dispatch(kernel, (width + 15) / 16, (height + 15) / 16, 1);
                    AsyncGPUReadbackRequest request = AsyncGPUReadback.Request(output);
                    request.WaitForCompletion();
                    ushort[] values = request.GetData<ushort>().ToArray();
                    var served = new int[codes.Length];
                    // The pixels that take the values of each pixel, as the bits 12 to 15 of its shade bin.
                    var takers = new int[codes.Length];
                    for (int index = 0; index < values.Length; index++)
                    {
                        int value = values[index];
                        if (codes[index] == 0)
                        {
                            Assert.That(value, Is.Zero, "no virtual geometry at " + index);
                            continue;
                        }
                        if ((value & 511) != 0)
                        {
                            Assert.That(value & 0xFFF, Is.EqualTo(codes[index]), "bin at " + index);
                            served[index]++;
                            shaded[index] = true;
                            continue;
                        }
                        int x = index % width ^ value >> 9 & 1;
                        int y = index / width ^ value >> 10 & 1;
                        int source = y * width + x;
                        Assert.That(source, Is.Not.EqualTo(index), "source at " + index);
                        Assert.That(values[source] & 511, Is.EqualTo(codes[index]), "the source shades the bin at " + index);
                        Assert.That(Instance(source), Is.EqualTo(Instance(index)), "instance at " + index);
                        Assert.That(visibility[source * 2 + 1], Is.EqualTo(visibility[index * 2 + 1]), "depth at " + index);
                        served[source]++;
                        takers[source] |= 1 << (12 + (index % width & 1) + 2 * (index / width & 1));
                        shared++;
                    }
                    for (int index = 0; index < values.Length; index++)
                    {
                        if ((values[index] & 511) != 0) Assert.That(values[index] & 0xF000, Is.EqualTo(takers[index]), "takers of " + index);
                    }
                    Assert.That(Mathf.Max(served), Is.LessThanOrEqualTo(pixelsPerShade), "pixels of one shading");
                }
                Assert.That(shared, Is.GreaterThan(0));
                for (int index = 0; index < codes.Length; index++)
                {
                    if (codes[index] != 0) Assert.That(shaded[index], Is.True, "never shaded at " + index);
                }
            }
            finally
            {
                foreach (RenderTexture texture in new[] { bins, output, noVisibility })
                {
                    texture.Release();
                    Object.DestroyImmediate(texture);
                }
                Object.DestroyImmediate(upload);
            }

            uint Instance(int index) => entries[((visibility[index * 2] >> 7) - 1u) * words];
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
