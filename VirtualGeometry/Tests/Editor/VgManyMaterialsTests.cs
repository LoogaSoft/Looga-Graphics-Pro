using System;
using System.IO;
using System.Linq;
using System.Text.RegularExpressions;
using NUnit.Framework;
using UnityEngine;
using UnityEngine.Experimental.Rendering;
using Object = UnityEngine.Object;

namespace LoogaSoft.VirtualGeometry.Tests
{
    // The shading jobs of many materials (VgComputeShading.ManyMaterials.cs, LoogaVgManyMaterials.hlsl).
    public sealed class VgManyMaterialsTests
    {
        private const string Folder = "Packages/com.loogasoft.loogagraphicspro/";
        private const string Foliage = Folder + "Shaders/Foliage/";

        // A value without its line in the ManyMaterials file would come from the material whose samplers the job takes.
        [TestCase("Foliage")]
        [TestCase("Bark")]
        public void EachMaterialValueHasItsRowLines(string form)
        {
            string fields = Regex.Replace(Read($"{Foliage}Looga{form}MaterialFields.hlsl"), "//.*", "");
            string shared = Read(Folder + "Includes/LoogaModelParameters.hlsl");
            string sharedFields = Regex.Match(shared, @"#define LOOGA_MODEL_PARAMETER_CBUFFER_FIELDS(.*?)\n\s*\n", RegexOptions.Singleline).Groups[1].Value;
            fields = fields.Replace("LOOGA_MODEL_PARAMETER_CBUFFER_FIELDS", sharedFields);
            string[] names = Names(fields);
            string many = Read($"{Foliage}Looga{form}ManyMaterials.hlsl");
            string[] stored = Regex.Matches(many, @"LoogaVgPut\((\w+)\);").Select(match => match.Groups[1].Value).ToArray();
            string[] functions = Regex.Matches(many, @"LOOGA_VG_MATERIAL_VALUE\((\w+), (\w+)\)")
                .Select(match => $"{match.Groups[1].Value} {match.Groups[2].Value}").ToArray();
            string[] read = Regex.Matches(many, @"#define (\w+) LoogaVgMaterial(\w+)\(\)").Select(match =>
            {
                Assert.That(match.Groups[2].Value, Is.EqualTo(match.Groups[1].Value));
                return match.Groups[1].Value;
            }).ToArray();
            Assert.That(names, Has.Length.GreaterThan(30));
            Assert.That(stored, Is.EqualTo(names));
            Assert.That(functions, Is.EqualTo(Regex.Matches(fields, @"(float[234]?|int)\s+(_\w+)\s*;")
                .Select(match => $"{match.Groups[1].Value} {match.Groups[2].Value}").ToArray()));
            Assert.That(read, Is.EqualTo(names));
        }

        // The shader for many materials has the defines and keywords of the shader for one material.
        [TestCase("Foliage")]
        [TestCase("Bark")]
        public void TheShadersOfAFormHaveTheSameVariants(string form)
        {
            string[] own = { "LOOGA_VG_ASSEMBLIES", "_GBUFFER_NORMALS_OCT", "LOOGA_VG_TRIANGLES", "LOOGA_VG_MANY_MATERIALS" };
            Assert.That(Lines($"Looga{form}VgShadeMany.compute"), Is.EquivalentTo(Lines($"Looga{form}VgShade.compute")));
            return;

            string[] Lines(string file)
            {
                return Read(Foliage + "Resources/" + file).Split('\n').Select(line => line.Trim())
                    .Where(line => Regex.IsMatch(line, "^#(define|pragma (multi_compile|dynamic_branch))") && !own.Any(line.Contains)).ToArray();
            }
        }

        // The materials 0, 1, 2 and 4 are a group, and 3 is alone. Each shading group has the pixels of one material, and the jobs together
        // shade each pixel once. A frame that did not store all wind of a kind shades it with the full shader.
        [TestCase(100, 100, true, true)]
        [TestCase(50, 100, false, true)]
        [TestCase(100, 50, true, false)]
        [TestCase(0, 0, false, false)]
        public void EachShadingGroupHasOneMaterial(int vertexCapacity, int brickCapacity, bool verticesStored, bool bricksStored)
        {
            const int width = 531;
            const int height = 277;
            const int bins = 5;
            const int alone = 3;
            const int full = 0;
            const int triangles = 1;
            const int voxels = 2;
            var shader = Resources.Load<ComputeShader>("LoogaVgClassify");
            var random = new System.Random(11);
            var codes = new ushort[width * height];
            for (int index = 0; index < codes.Length; index++)
            {
                int bin = random.Next(bins + 1);
                int voxel = random.Next(2) == 0 ? 0 : random.Next(1, 65);
                codes[index] = (ushort)(bin == 0 ? 0 : bin | voxel << 9);
            }
            var upload = new Texture2D(width, height, GraphicsFormat.R16_UNorm, TextureCreationFlags.None);
            var texture = new RenderTexture(new RenderTextureDescriptor(width, height, GraphicsFormat.R16_UInt, 0));
            using var data = new GraphicsBuffer(GraphicsBuffer.Target.Raw, 768, 4);
            using var list = new GraphicsBuffer(GraphicsBuffer.Target.Raw, width * height, 4);
            using var dispatch = new GraphicsBuffer(GraphicsBuffer.Target.Raw, 768, 4);
            using var table = new GraphicsBuffer(GraphicsBuffer.Target.Raw, 1024 + width * height / 64 + 1, 4);
            // The frame asked for 80 vertices and 80 bricks.
            using var asked = new GraphicsBuffer(GraphicsBuffer.Target.Raw, 4, 4);
            try
            {
                asked.SetData(new uint[] { 80, 0, 0, 0 });
                upload.SetPixelData(codes, 0);
                upload.Apply(false);
                texture.Create();
                Graphics.CopyTexture(upload, texture);
                int across = (width + 7) / 8;
                int down = (height + 7) / 8;
                int[] lists = Enumerable.Range(0, 256).ToArray();
                int[] jobs = Enumerable.Range(0, 256).Select(number => number | number << 8).ToArray();
                for (int bin = 0; bin < bins; bin++)
                {
                    if (bin == alone) continue;

                    lists[bin] = 200 + bin | (30 + bin) << 8;
                    jobs[bin] = full | triangles << 8;
                    jobs[200 + bin] = full | voxels << 8 | 1 << 16;
                }
                shader.SetInts("_VgClassifyParameters", bins, 1, across, 1);
                shader.SetInts("_VgClassifySize", width, height, across * down, 0);
                shader.SetInts("_VgGroupLists", 1, 127 << 9, vertexCapacity, brickCapacity);
                shader.SetInts("_VgGroupListMap", lists);
                shader.SetInts("_VgGroupJobMap", jobs);
                foreach (string name in new[] { "VgPixelListClear", "VgPixelListCount", "VgPixelListPrefix", "VgPixelListScatter" })
                {
                    int kernel = shader.FindKernel(name);
                    bool tiles = name is "VgPixelListCount" or "VgPixelListScatter";
                    shader.SetBuffer(kernel, "_VgPixelListData", data);
                    if (tiles) shader.SetTexture(kernel, "_VgPixelBinsRead", texture);
                    if (name == "VgPixelListPrefix")
                    {
                        shader.SetBuffer(kernel, "_VgBinDispatch", dispatch);
                        shader.SetBuffer(kernel, "_VgDeformedCount", asked);
                        shader.SetBuffer(kernel, "_VgBrickPlacesCount", asked);
                    }
                    if (name == "VgPixelListScatter") shader.SetBuffer(kernel, "_VgPixelList", list);
                    if (name is "VgPixelListPrefix" or "VgPixelListScatter") shader.SetBuffer(kernel, "_VgGroupTable", table);
                    shader.Dispatch(kernel, tiles ? across : name == "VgPixelListClear" ? 4 : 1, tiles ? down : 1, 1);
                }
                var words = new uint[768];
                var pixels = new uint[width * height];
                var records = new uint[768];
                var groups = new uint[table.count];
                data.GetData(words);
                list.GetData(pixels);
                dispatch.GetData(records);
                table.GetData(groups);
                var seen = new int[codes.Length];
                int wrong = 0;
                // As LoogaFoliageVgShadeKernel.hlsl reads them.
                for (int job = 0; job < 256; job++)
                {
                    uint count = groups[256 + job];
                    Assert.That(records[job * 3] * records[job * 3 + 1], Is.GreaterThanOrEqualTo(count), "dispatch of job " + job);
                    for (uint group = groups[job]; group < groups[job] + count; group++)
                    {
                        uint number = groups[768 + group] & 255;
                        int bin = (int)(groups[768 + group] >> 8 & 255);
                        Assert.That((int)(groups[768 + group] >> 16), Is.EqualTo(bin == alone ? 0 : 30 + bin), "row of the material");
                        for (uint thread = 0; thread < 64; thread++)
                        {
                            uint entry = (group - groups[512 + number]) * 64 + thread;
                            if (entry >= words[number]) continue;

                            uint pixel = pixels[words[256 + number] + entry];
                            int place = (int)((pixel >> 16) * width + (pixel & 0xFFFF));
                            seen[place]++;
                            if ((codes[place] & 511) - 1 != bin || Expected(codes[place]) != job) wrong++;
                        }
                    }
                }
                Assert.That(wrong, Is.Zero, "pixels with a wrong material or in a wrong job");
                Assert.That(Enumerable.Range(0, codes.Length).Count(index => seen[index] != (codes[index] == 0 ? 0 : 1)), Is.Zero,
                    "pixels that do not shade once");
            }
            finally
            {
                shader.SetInts("_VgGroupLists", 0, 0, 0, 0);
                texture.Release();
                Object.DestroyImmediate(texture);
                Object.DestroyImmediate(upload);
            }

            int Expected(ushort code)
            {
                int bin = (code & 511) - 1;
                if (bin == alone) return alone;

                bool voxel = code >> 9 != 0;
                return voxel ? bricksStored ? voxels : full : verticesStored ? triangles : full;
            }
        }

        private static string[] Names(string fields)
        {
            return Regex.Matches(fields, @"(?:float[234]?|int)\s+(_\w+)\s*;").Select(match => match.Groups[1].Value).ToArray();
        }

        private static string Read(string path)
        {
            return File.ReadAllText(path).Replace("\r\n", "\n");
        }
    }
}
