using System.Collections.Generic;
using NUnit.Framework;
using Unity.Collections;
using Unity.Jobs;
using Unity.Mathematics;
using UnityEngine;
using UnityEngine.Experimental.Rendering;
using UnityEngine.Rendering;

namespace LoogaSoft.Instancing.Tests
{
    public sealed class CanopySkyOcclusionTests
    {
        private readonly List<Object> _objects = new List<Object>();

        [TearDown]
        public void TearDown()
        {
            foreach (Object target in _objects)
            {
                if (target is RenderTexture texture) texture.Release();
                if (target) Object.DestroyImmediate(target);
            }
            _objects.Clear();
        }

        [Test]
        public void ConesCoverTheUpperHemisphereWithUnitWeight()
        {
            float sum = 0f;
            foreach (Vector4 cone in CanopyCones.Directions)
            {
                sum += cone.w;
                Assert.That(new Vector3(cone.x, cone.y, cone.z).magnitude, Is.EqualTo(1f).Within(1e-5f));
                Assert.That(cone.y, Is.GreaterThan(0f));
            }
            Assert.That(sum, Is.EqualTo(1f).Within(1e-5f));
            // Unreal cone half angle: each cone covers 1 / 9 of the hemisphere solid angle.
            Assert.That(1f - Mathf.Cos(CanopyCones.HalfAngle), Is.EqualTo(1f / 9f).Within(1e-6f));
        }

        [Test]
        public void TwoSidedCardHoldsAQuarterOfItsTwoSidedArea()
        {
            CanopyProfile profile = BuildCard(0f, null);
            // A 2 x 2 m card has 8 square meters on its two sides. The mean projected area is 2 square meters.
            Assert.That(ExtinctionVolume(profile, 0), Is.EqualTo(2f).Within(0.02f));
            Assert.That(profile.SurfaceArea, Is.EqualTo(4f).Within(0.04f));
        }

        [Test]
        public void OneSidedCardCountsOneSide()
        {
            CanopyProfile profile = BuildCard(2f, null);
            Assert.That(ExtinctionVolume(profile, 0), Is.EqualTo(1f).Within(0.01f));
        }

        [Test]
        public void AlphaCoverageRemovesClippedArea()
        {
            // Left half transparent, right half opaque: half of the card stays.
            var texture = new Texture2D(64, 64, TextureFormat.RGBA32, false);
            _objects.Add(texture);
            var pixels = new Color32[64 * 64];
            for (int i = 0; i < pixels.Length; i++)
            {
                pixels[i] = new Color32(255, 255, 255, (byte)(i % 64 < 32 ? 0 : 255));
            }
            texture.SetPixels32(pixels);
            texture.Apply();
            CanopyProfile profile = BuildCard(0f, texture);
            // Each card triangle takes 64 coverage samples, so one card has a few percent of noise. Trees average it out.
            Assert.That(ExtinctionVolume(profile, 0), Is.EqualTo(1f).Within(0.06f));
        }

        [Test]
        public void AlphaMapKeepsItsOrientation()
        {
            // Bottom rows opaque, top rows transparent. The card maps to the bottom half of the texture only.
            var texture = new Texture2D(64, 64, TextureFormat.RGBA32, false);
            _objects.Add(texture);
            var pixels = new Color32[64 * 64];
            for (int i = 0; i < pixels.Length; i++)
            {
                pixels[i] = new Color32(255, 255, 255, (byte)(i / 64 < 32 ? 255 : 0));
            }
            texture.SetPixels32(pixels);
            texture.Apply();
            CanopyProfile profile = BuildCard(0f, texture, 0.5f);
            Assert.That(ExtinctionVolume(profile, 0), Is.EqualTo(2f).Within(0.05f));
        }

        [Test]
        public void MipLevelsKeepTheExtinctionVolume()
        {
            CanopyProfile profile = BuildCard(0f, null);
            float level0 = ExtinctionVolume(profile, 0);
            for (int level = 1; level < profile.Levels; level++)
            {
                Assert.That(ExtinctionVolume(profile, level), Is.EqualTo(level0).Within(level0 * 1e-4f));
            }
        }

        [Test]
        public void WindReachKeepsTheProfileKey()
        {
            Shader shader = Shader.Find("LoogaSoft/Foliage");
            if (!shader) Assert.Ignore("The LoogaSoft/Foliage shader is not in the project.");

            var mesh = new Mesh
            {
                vertices = new[] { Vector3.zero, new Vector3(0f, 10f, 0f), new Vector3(2f, 10f, 2f) }, triangles = new[] { 0, 1, 2 }
            };
            mesh.RecalculateBounds();
            mesh.RecalculateNormals();
            _objects.Add(mesh);
            var material = new Material(shader);
            _objects.Add(material);
            material.EnableKeyword("_LOOGA_WIND_SKELETON");
            GameObject source = UnityEditor.EditorUtility.CreateGameObjectWithHideFlags("Windy tree", HideFlags.HideAndDontSave);
            _objects.Add(source);
            source.AddComponent<MeshFilter>().sharedMesh = mesh;
            source.AddComponent<MeshRenderer>().sharedMaterial = material;

            material.SetVector("_WindSkeletonGrid", new Vector4(1f, 1f, 1f, 2f));
            InstancePrototype calm = InstancePrototype.CompileUncached(source, null, InstanceShaderCapabilities.Surface);
            material.SetVector("_WindSkeletonGrid", new Vector4(1f, 1f, 1f, 8f));
            InstancePrototype windy = InstancePrototype.CompileUncached(source, null, InstanceShaderCapabilities.Surface);

            Assert.That(windy.Bounds.size.y, Is.GreaterThan(calm.Bounds.size.y), "the draw bounds hold the wind reach");
            Assert.That(CanopyProfileBuilder.GetKey(windy), Is.EqualTo(CanopyProfileBuilder.GetKey(calm)));
            Assert.That(CanopyProfileBuilder.RestBounds(windy).size.y, Is.EqualTo(10f).Within(1e-3f));
        }

        [Test]
        public void MovedPlacementReportsBothAreas()
        {
            using var oldRead = new PlacementRead(new[] { At(0f, 0f), At(50f, 0f) }, null);
            using var newRead = new PlacementRead(new[] { At(0f, 0f), At(50f, 40f) }, oldRead);

            Assert.That(newRead.Changed.Length, Is.EqualTo(2));
            Assert.That(newRead.Changed[0].center, Is.EqualTo(new Vector2(50f, 0f)));
            Assert.That(newRead.Changed[1].center, Is.EqualTo(new Vector2(50f, 40f)));
        }

        [Test]
        public void EqualPlacementsKeepTheirNumber()
        {
            using var oldRead = new PlacementRead(new[] { At(0f, 0f), At(0f, 0f) }, null);
            using var same = new PlacementRead(new[] { At(0f, 0f), At(0f, 0f) }, oldRead);
            using var fewer = new PlacementRead(new[] { At(0f, 0f) }, oldRead);

            Assert.That(same.Changed.Length, Is.EqualTo(0));
            Assert.That(fewer.Changed.Length, Is.EqualTo(1));
        }

        [Test]
        public void QueryListsEachOverlappingPlacementOnce()
        {
            // The second placement lies over four cells of the index.
            using var read = new PlacementRead(new[] { At(-100f, 5f), At(32f, 32f), At(40f, 40f) }, null);
            using var blocks = new NativeArray<Rect>(new[]
            {
                new Rect(0f, 0f, 64f, 64f), new Rect(-104f, 0f, 8f, 8f), new Rect(300f, 300f, 8f, 8f)
            }, Allocator.TempJob);
            using var result = new NativeList<int>(Allocator.TempJob);
            using var ranges = new NativeArray<int2>(blocks.Length, Allocator.TempJob);
            using var overflow = new NativeReference<bool>(Allocator.TempJob);
            new CanopySourceJobs.QueryJob
            {
                Blocks = blocks, Footprints = read.Footprints, Buckets = read.Buckets, Entries = read.Entries.AsArray(),
                Maximum = 2, Result = result, Ranges = ranges, Overflow = overflow
            }.Run();

            Assert.That(ranges.ToArray(), Is.EqualTo(new[] { new int2(0, 2), new int2(2, 1), new int2(3, 0) }));
            Assert.That(result.AsArray().ToArray(), Is.EqualTo(new[] { 1, 2, 0 }));
            Assert.That(overflow.Value, Is.False);
        }

        [Test]
        public void EmptyFieldSeesTheWholeSky()
        {
            float visibility = TraceUniformSlab(0f, 0, 0);
            Assert.That(visibility, Is.EqualTo(1f).Within(1f / 255f));
        }

        [Test]
        public void UniformCanopyFollowsBeerLambert()
        {
            // Extinction 0.02 / m in every near layer. Mips of a uniform column are exact, so each cone keeps
            // exp(-extinction x path). The field ends at layer 31.5 (47.25 m). Cones start 0.75 m from the cell.
            const float extinction = 0.02f;
            const float cellHeight = 0.75f;
            const float top = 31.5f * 1.5f;
            float expected = 0f;
            foreach (Vector4 cone in CanopyCones.Directions)
            {
                float end = Mathf.Min(60f, (top - cellHeight) / cone.y);
                expected += cone.w * Mathf.Exp(-extinction * (end - 0.75f));
            }
            float visibility = TraceUniformSlab(extinction, 0, CanopySkyVisibility.Layers);
            Assert.That(visibility, Is.EqualTo(expected).Within(0.015f));
        }

        #region Helpers
        private static float4x4 At(float x, float z) => float4x4.Translate(new float3(x, 0f, z));

        // One read of placements of a profile with a box of 4 m.
        private sealed unsafe class PlacementRead : System.IDisposable
        {
            public NativeArray<CanopySourceJobs.Footprint> Footprints;
            public NativeHashSet<ulong> Hashes;
            public NativeHashMap<int2, int2> Buckets;
            public NativeList<int> Entries;
            public NativeList<Rect> Changed;

            public PlacementRead(float4x4[] transforms, PlacementRead old)
            {
                Footprints = new NativeArray<CanopySourceJobs.Footprint>(transforms.Length, Allocator.TempJob);
                Hashes = new NativeHashSet<ulong>(transforms.Length, Allocator.TempJob);
                Buckets = new NativeHashMap<int2, int2>(8, Allocator.TempJob);
                Entries = new NativeList<int>(Allocator.TempJob);
                Changed = new NativeList<Rect>(Allocator.TempJob);
                using var placements = new NativeArray<CanopySourceJobs.Placement>(transforms.Length, Allocator.TempJob);
                using var instances = new NativeArray<CanopySourceJobs.InstanceGpu>(transforms.Length, Allocator.TempJob);
                using var profiles = new NativeArray<CanopySourceJobs.ProfileBox>(
                    new[] { new CanopySourceJobs.ProfileBox { Extents = 2f } }, Allocator.TempJob);
                fixed (float4x4* start = transforms)
                {
                    NativeArray<CanopySourceJobs.Placement> target = placements;
                    for (int i = 0; i < transforms.Length; i++)
                    {
                        target[i] = new CanopySourceJobs.Placement { Transform = start + i };
                    }
                    new CanopySourceJobs.CreateJob
                    {
                        Placements = placements, Profiles = profiles, Instances = instances, Footprints = Footprints
                    }.Run(transforms.Length);
                }
                new CanopySourceJobs.IndexJob { Footprints = Footprints, Buckets = Buckets, Entries = Entries }.Run();
                using var none = new NativeHashSet<ulong>(1, Allocator.TempJob);
                using var empty = new NativeArray<CanopySourceJobs.Footprint>(0, Allocator.TempJob);
                new CanopySourceJobs.CompareJob
                {
                    Footprints = Footprints, Hashes = Hashes, OldFootprints = old?.Footprints ?? empty,
                    OldHashes = old?.Hashes ?? none, HasOld = old != null, ChangedAreas = Changed
                }.Run();
            }

            public void Dispose()
            {
                Footprints.Dispose();
                Hashes.Dispose();
                Buckets.Dispose();
                Entries.Dispose();
                Changed.Dispose();
            }
        }

        private CanopyProfile BuildCard(float cull, Texture2D alpha, float uvHeight = 1f)
        {
            var mesh = new Mesh
            {
                vertices = new[]
                {
                    new Vector3(-1f, 1f, -1f), new Vector3(1f, 1f, -1f), new Vector3(1f, 1f, 1f), new Vector3(-1f, 1f, 1f)
                },
                uv = new[]
                {
                    new Vector2(0f, 0f), new Vector2(1f, 0f), new Vector2(1f, uvHeight), new Vector2(0f, uvHeight)
                },
                triangles = new[] { 0, 2, 1, 0, 3, 2 }
            };
            // A second point keeps the bounds tall, as a tree is.
            mesh.bounds = new Bounds(new Vector3(0f, 2f, 0f), new Vector3(2f, 4f, 2f));
            _objects.Add(mesh);
            var material = new Material(Shader.Find("Universal Render Pipeline/Lit"));
            _objects.Add(material);
            material.SetFloat("_Cull", cull);
            if (alpha)
            {
                material.SetFloat("_AlphaClip", 1f);
                material.EnableKeyword("_ALPHATEST_ON");
                material.SetFloat("_Cutoff", 0.5f);
                material.SetTexture("_BaseMap", alpha);
            }

            // Hidden and not saved, so the open scene does not change.
            GameObject source = UnityEditor.EditorUtility.CreateGameObjectWithHideFlags("Canopy card",
                HideFlags.HideAndDontSave);
            _objects.Add(source);
            source.AddComponent<MeshFilter>().sharedMesh = mesh;
            source.AddComponent<MeshRenderer>().sharedMaterial = material;
            InstancePrototype prototype = InstancePrototype.FromPrefab(source);
            CanopyProfile profile = CanopyProfileBuilder.Build(prototype,
                new Dictionary<Material, CanopyProfileBuilder.AlphaMap>(), out string failure);
            Assert.That(profile, Is.Not.Null, failure);
            return profile;
        }

        // Sum of extinction x voxel volume: the mean projected area of the surfaces in the profile.
        private static float ExtinctionVolume(CanopyProfile profile, int level)
        {
            Vector3Int size = CanopyProfile.LevelSize(profile.Size, level);
            int offset = profile.LevelOffset(level);
            float cell = profile.Cell * Mathf.Pow(2f, level);
            double sum = 0;
            for (int i = 0; i < size.x * size.y * size.z; i++)
            {
                sum += profile.Extinction[offset + i];
            }
            return (float)(sum * cell * cell * cell);
        }

        // Runs the visibility kernel for one near tile over a horizontally uniform extinction between two layers.
        private float TraceUniformSlab(float extinction, int firstLayer, int endLayer)
        {
            const int resolution = CanopySkyVisibility.Resolution;
            const int layers = CanopySkyVisibility.Layers;
            ComputeShader shader = Resources.Load<ComputeShader>("LoogaCanopyOcclusion");
            Assert.That(shader, Is.Not.Null);
            int kernel = shader.FindKernel("Visibility");

            var near = new Texture3D(resolution, layers, resolution, GraphicsFormat.R16_SFloat,
                TextureCreationFlags.MipChain, CanopySkyVisibility.MaxMip + 1) { wrapMode = TextureWrapMode.Repeat };
            var far = new Texture3D(resolution, layers, resolution, GraphicsFormat.R16_SFloat,
                TextureCreationFlags.MipChain, CanopySkyVisibility.MaxMip + 1) { wrapMode = TextureWrapMode.Repeat };
            _objects.Add(near);
            _objects.Add(far);
            var column = new float[layers];
            for (int y = firstLayer; y < endLayer; y++)
            {
                column[y] = extinction;
            }
            for (int mip = 0; mip <= CanopySkyVisibility.MaxMip; mip++)
            {
                int size = resolution >> mip;
                int height = layers >> mip;
                var nearData = new ushort[size * height * size];
                var farData = new ushort[size * height * size];
                for (int z = 0; z < size; z++)
                for (int y = 0; y < height; y++)
                for (int x = 0; x < size; x++)
                {
                    // The mip of a horizontally uniform field is the mean over 2^mip layers.
                    float sum = 0f;
                    for (int k = 0; k < (1 << mip); k++)
                    {
                        sum += column[y * (1 << mip) + k];
                    }
                    nearData[x + size * (y + height * z)] = Mathf.FloatToHalf(sum / (1 << mip));
                    farData[x + size * (y + height * z)] = Mathf.FloatToHalf(0f);
                }
                near.SetPixelData(nearData, mip);
                far.SetPixelData(farData, mip);
            }
            near.Apply(false);
            far.Apply(false);

            var ground = new Texture2D(resolution, resolution, TextureFormat.RFloat, false, true);
            _objects.Add(ground);
            ground.SetPixelData(new float[resolution * resolution], 0);
            ground.Apply(false);
            var output = new RenderTexture(new RenderTextureDescriptor(resolution, layers, GraphicsFormat.R8_UNorm,
                GraphicsFormat.None)
            {
                dimension = TextureDimension.Tex3D,
                volumeDepth = resolution,
                enableRandomWrite = true
            });
            output.Create();
            _objects.Add(output);

            using var jobs = new GraphicsBuffer(GraphicsBuffer.Target.Structured, 1, 16);
            jobs.SetData(new[] { 0, 0, 0, 0 });
            shader.SetBuffer(kernel, "_Jobs", jobs);
            shader.SetVector("_LevelParams", new Vector4(2f, 1.5f));
            shader.SetVector("_Level0", new Vector4(2f, 1.5f, -resolution / 2, -resolution / 2));
            shader.SetVector("_Level1", new Vector4(8f, 8f, -resolution / 2, -resolution / 2));
            shader.SetVectorArray("_ConeDirections", CanopyCones.Directions);
            shader.SetVector("_TraceParams", new Vector4(60f, Mathf.Tan(CanopyCones.HalfAngle), 0.75f, 0f));
            shader.SetTexture(kernel, "_GroundTexture", ground);
            shader.SetTexture(kernel, "_Ground0", ground);
            shader.SetTexture(kernel, "_Ground1", ground);
            shader.SetTexture(kernel, "_Density0", near);
            shader.SetTexture(kernel, "_Density1", far);
            shader.SetTexture(kernel, "_VisibilityOut", output);
            shader.Dispatch(kernel, 4, 4, layers / 4);

            AsyncGPUReadbackRequest request = AsyncGPUReadback.Request(output, 0, 8, 1, 0, 1, 8, 1);
            request.WaitForCompletion();
            Assert.That(request.hasError, Is.False);
            return request.GetData<byte>()[0] / 255f;
        }
        #endregion
    }
}
