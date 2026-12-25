using System;
using System.Linq;
using NUnit.Framework;
using UnityEditor;
using UnityEngine;
using Object = UnityEngine.Object;

namespace LoogaSoft.VirtualGeometry.Tests
{
    public sealed class VgResolveDecodeTests
    {
        internal const string TestShaderPath =
            "Packages/com.loogasoft.loogagraphicspro/VirtualGeometry/Tests/Editor/LoogaVgDecodeTest.compute";
        // Unorm8 and octahedral values come from a division (and a normalization) on both sides. A GPU division is not
        // correctly rounded, so these can differ by a few units in the last place. The other encodings must be exact.
        private const float RoundingTolerance = 1e-6f;

        #region Tests
        [Test]
        public void GpuAttributesAndTrianglesMatchTheDecoder()
        {
            var shader = AssetDatabase.LoadAssetAtPath<ComputeShader>(TestShaderPath);
            Assert.That(shader, Is.Not.Null, "test compute shader");
            VgMeshSettings settings = VgMeshSettings.Default;
            settings.NormalBits = 12;
            settings.Uv0Encoding = VgAttributeEncoding.Fixed;
            settings.Uv2Encoding = VgAttributeEncoding.Unorm8;
            settings.Uv3Encoding = VgAttributeEncoding.Float;
            VgMeshData data = VgMeshBuilder.Build(MakeSource(), settings);
            Assert.That(data.Fields.Length, Is.EqualTo(7), "all channels");

            var materials = new[] { new Material(Shader.Find(VgSceneTests.TestShaderName)),
                new Material(Shader.Find(VgSceneTests.TestShaderName)) };
            try
            {
                using var scene = new VgScene { ChangeSink = null };
                scene.Add(new VgInstance { Mesh = data, LocalToWorld = Matrix4x4.identity, Materials = materials });
                scene.Flush();
                int meshSlot = scene.GetMeshSlot(data);
                CheckAttributes(shader, scene, data, meshSlot);
                CheckTriangleInputs(shader, scene, data, meshSlot);
                CheckTriangles(shader, scene, data, meshSlot);
            }
            finally
            {
                Array.ForEach(materials, Object.DestroyImmediate);
            }
        }

        // A mesh that joins the scene after the first flush (a new prefab or a script reload in a running editor) lies
        // after the meshes of the first flush, and a later pool growth copies it. The pool has only its row view (no
        // raw target: Unity truncates the structured view of a raw and structured buffer from 1 GiB), and the late mesh
        // decodes as the CPU decoder after its upload and after the copy.
        [Test]
        public void LateMeshDecodesAfterPoolGrowth()
        {
            var shader = AssetDatabase.LoadAssetAtPath<ComputeShader>(TestShaderPath);
            Assert.That(shader, Is.Not.Null, "test compute shader");
            VgMeshSettings settings = VgMeshSettings.Default;
            settings.Uv3Encoding = VgAttributeEncoding.Float;
            VgMeshData data = VgMeshBuilder.Build(MakeSource(), settings);

            var materials = new[] { new Material(Shader.Find(VgSceneTests.TestShaderName)),
                new Material(Shader.Find(VgSceneTests.TestShaderName)) };
            try
            {
                using var scene = new VgScene { ChangeSink = null };
                scene.Add(new VgInstance
                {
                    Mesh = VgSceneTests.MakeMesh(3, 1f),
                    LocalToWorld = Matrix4x4.identity,
                    Materials = new[] { materials[0] }
                });
                scene.Flush();
                Assert.That(scene.MeshData.target & GraphicsBuffer.Target.Raw, Is.EqualTo((GraphicsBuffer.Target)0),
                    "the pool has no raw view");

                scene.Add(new VgInstance { Mesh = data, LocalToWorld = Matrix4x4.identity, Materials = materials });
                scene.Flush();
                int meshSlot = scene.GetMeshSlot(data);
                Assert.That(scene.GetMeshOffset(data), Is.GreaterThan(0), "the late mesh lies after the first mesh");
                CheckAttributes(shader, scene, data, meshSlot);
                CheckTriangleInputs(shader, scene, data, meshSlot);
                CheckTriangles(shader, scene, data, meshSlot);

                int pool = scene.MeshPoolWords;
                for (int index = 0; scene.MeshPoolWords == pool; index++)
                {
                    Assert.That(index, Is.LessThan(200), "the pool did not grow");
                    scene.Add(new VgInstance
                    {
                        Mesh = VgSceneTests.MakeMesh(4, 1f + index * 0.01f),
                        LocalToWorld = Matrix4x4.identity,
                        Materials = new[] { materials[0] }
                    });
                    scene.Flush();
                }
                Assert.That(scene.MeshData.target & GraphicsBuffer.Target.Raw, Is.EqualTo((GraphicsBuffer.Target)0),
                    "the grown pool has no raw view");
                CheckAttributes(shader, scene, data, meshSlot);
                CheckTriangleInputs(shader, scene, data, meshSlot);
                CheckTriangles(shader, scene, data, meshSlot);
            }
            finally
            {
                Array.ForEach(materials, Object.DestroyImmediate);
            }
        }

        // A crown of cards with every vertex channel and two materials, built with voxel bricks: the voxel attributes
        // decode as cluster vertices, and every voxel index of every brick (occupancy, rank, values) matches the CPU.
        [Test]
        public void GpuBricksMatchTheDecoder()
        {
            var shader = AssetDatabase.LoadAssetAtPath<ComputeShader>(TestShaderPath);
            VgMeshSettings settings = VgMeshSettings.Default;
            settings.VoxelBricks = true;
            VgMeshData data = VgMeshBuilder.Build(MakeCrownSource(), settings);
            Assert.That(data.HasBricks, Is.True, "bricks");

            var materials = new[] { new Material(Shader.Find(VgSceneTests.TestShaderName)),
                new Material(Shader.Find(VgSceneTests.TestShaderName)) };
            try
            {
                using var scene = new VgScene { ChangeSink = null };
                scene.Add(new VgInstance { Mesh = data, LocalToWorld = Matrix4x4.identity, Materials = materials });
                scene.Flush();
                int meshSlot = scene.GetMeshSlot(data);
                CheckAttributes(shader, scene, data, meshSlot);
                CheckTriangleInputs(shader, scene, data, meshSlot);
                CheckBricks(shader, scene, data, meshSlot);
            }
            finally
            {
                Array.ForEach(materials, Object.DestroyImmediate);
            }
        }

        [Test]
        public void VertexInputsFollowTheMeshDrawRules()
        {
            // The mesh-draw values of missing and partial channels, measured in Unity 6.3 (Direct3D 12) with a mesh
            // renderer: a missing UV channel reads the nearest lower UV channel, a channel with fewer components has
            // w = 1, a missing color is white, a missing normal (0, 0, 1, 0), a missing normal w 1 with a normal.
            var shader = AssetDatabase.LoadAssetAtPath<ComputeShader>(TestShaderPath);
            Assert.That(shader, Is.Not.Null, "test compute shader");

            // Normal (no w) and UV1 with two components only.
            VgMeshSource sparse = VgMeshTests.MakeRockSource(3, 1f);
            sparse.Colors = null;
            sparse.HasNormalW = false;
            sparse.Uvs[2] = null;
            VgMeshData sparseData = VgMeshBuilder.Build(sparse, VgMeshSettings.Default);
            CheckVertexInputs(shader, sparseData, (channel, local, cluster, clusterIndex) =>
            {
                VgMeshDecoder.TryGetAttribute(sparseData, cluster, clusterIndex, local, VgVertexChannel.Uv1, out Vector4 uv1);
                VgMeshDecoder.TryGetAttribute(sparseData, cluster, clusterIndex, local, VgVertexChannel.Normal,
                    out Vector4 normal);
                Assert.That(uv1.w, Is.EqualTo(1f), "two-component UV w");
                Assert.That(normal.w, Is.EqualTo(1f), "normal w");
                return channel switch
                {
                    VgVertexChannel.Normal => normal,
                    VgVertexChannel.NormalW => new Vector4(1f, 0f, 0f, 1f),
                    VgVertexChannel.Color => Vector4.one,
                    VgVertexChannel.Uv0 => Vector4.zero,
                    _ => uv1
                };
            });

            // No normal, a color, and UV2 with four components only.
            VgMeshSource noNormal = VgMeshTests.MakeRockSource(3, 1f);
            noNormal.Normals = null;
            noNormal.HasNormalW = false;
            noNormal.Uvs[1] = null;
            VgMeshData noNormalData = VgMeshBuilder.Build(noNormal, VgMeshSettings.Default);
            CheckVertexInputs(shader, noNormalData, (channel, local, cluster, clusterIndex) =>
            {
                VgMeshDecoder.TryGetAttribute(noNormalData, cluster, clusterIndex, local, VgVertexChannel.Uv2,
                    out Vector4 uv2);
                VgMeshDecoder.TryGetAttribute(noNormalData, cluster, clusterIndex, local, VgVertexChannel.Color,
                    out Vector4 color);
                return channel switch
                {
                    VgVertexChannel.Normal => new Vector4(0f, 0f, 1f, 0f),
                    VgVertexChannel.NormalW => Vector4.zero,
                    VgVertexChannel.Color => color,
                    VgVertexChannel.Uv0 or VgVertexChannel.Uv1 => Vector4.zero,
                    _ => uv2
                };
            });
        }
        #endregion

        #region Checks
        private delegate Vector4 ExpectedInput(VgVertexChannel channel, int local, VgCluster cluster, int clusterIndex);

        // Each channel: the GPU vertex input against VgMeshDecoder.VertexInput, and that against the expected rule.
        private static void CheckVertexInputs(ComputeShader shader, VgMeshData data, ExpectedInput expected)
        {
            var materials = new[] { new Material(Shader.Find(VgSceneTests.TestShaderName)) };
            try
            {
                using var scene = new VgScene { ChangeSink = null };
                scene.Add(new VgInstance { Mesh = data, LocalToWorld = Matrix4x4.identity, Materials = materials });
                scene.Flush();
                int meshSlot = scene.GetMeshSlot(data);
                CheckTriangleInputs(shader, scene, data, meshSlot);
                int clusters = data.Clusters.Length;
                var bases = new uint[clusters];
                int vertices = 0;
                for (int cluster = 0; cluster < clusters; cluster++)
                {
                    bases[cluster] = (uint)vertices;
                    vertices += (int)data.Clusters[cluster].VertexCount;
                }
                int kernel = shader.FindKernel("VgDecodeVertexInputs");
                using var baseBuffer = new GraphicsBuffer(GraphicsBuffer.Target.Structured, clusters, 4);
                using var output = new GraphicsBuffer(GraphicsBuffer.Target.Structured, vertices, 16);
                baseBuffer.SetData(bases);
                Bind(shader, kernel, scene, meshSlot);
                shader.SetBuffer(kernel, "_VgTestBase", baseBuffer);
                shader.SetBuffer(kernel, "_VgTestAttributes", output);
                var values = new Vector4[vertices];
                foreach (VgVertexChannel channel in Enum.GetValues(typeof(VgVertexChannel)))
                {
                    shader.SetInt("_VgTestChannel", (int)channel);
                    shader.Dispatch(kernel, clusters, 1, 1);
                    output.GetData(values);
                    for (int cluster = 0; cluster < clusters; cluster++)
                    {
                        VgCluster record = data.Clusters[cluster];
                        for (int local = 0; local < record.VertexCount; local++)
                        {
                            Vector4 reference = VgMeshDecoder.VertexInput(data, record, cluster, local, channel);
                            Assert.That(reference, Is.EqualTo(expected(channel, local, record, cluster)),
                                $"{channel}: rule, cluster {cluster} vertex {local}");
                            Vector4 actual = values[bases[cluster] + local];
                            Assert.That((actual - reference).magnitude, Is.LessThanOrEqualTo(RoundingTolerance * 4f),
                                $"{channel}: GPU, cluster {cluster} vertex {local}");
                        }
                    }
                }
            }
            finally
            {
                Array.ForEach(materials, Object.DestroyImmediate);
            }
        }

        private static void CheckAttributes(ComputeShader shader, VgScene scene, VgMeshData data, int meshSlot)
        {
            int clusters = data.Clusters.Length;
            var bases = new uint[clusters];
            int vertices = 0;
            for (int cluster = 0; cluster < clusters; cluster++)
            {
                bases[cluster] = (uint)vertices;
                vertices += (int)data.Clusters[cluster].VertexCount;
            }

            int kernel = shader.FindKernel("VgDecodeAttributes");
            using var baseBuffer = new GraphicsBuffer(GraphicsBuffer.Target.Structured, clusters, 4);
            using var output = new GraphicsBuffer(GraphicsBuffer.Target.Structured, vertices, 16);
            using var found = new GraphicsBuffer(GraphicsBuffer.Target.Structured, clusters, 4);
            baseBuffer.SetData(bases);
            Bind(shader, kernel, scene, meshSlot);
            shader.SetBuffer(kernel, "_VgTestBase", baseBuffer);
            shader.SetBuffer(kernel, "_VgTestAttributes", output);
            shader.SetBuffer(kernel, "_VgTestFound", found);

            var values = new Vector4[vertices];
            var foundFlags = new uint[clusters];
            foreach (VgVertexChannel channel in Enum.GetValues(typeof(VgVertexChannel)))
            {
                shader.SetInt("_VgTestChannel", (int)channel);
                shader.Dispatch(kernel, clusters, 1, 1);
                output.GetData(values);
                found.GetData(foundFlags);
                VgAttributeEncoding encoding = Array.Find(data.Fields, field => field.Channel == channel).Encoding;
                bool rounded = encoding is VgAttributeEncoding.Unorm8 or VgAttributeEncoding.Octahedral;
                int mismatches = 0;
                float largestError = 0f;
                for (int cluster = 0; cluster < clusters; cluster++)
                {
                    VgCluster record = data.Clusters[cluster];
                    for (int local = 0; local < record.VertexCount; local++)
                    {
                        bool exists = VgMeshDecoder.TryGetAttribute(data, record, cluster, local, channel,
                            out Vector4 expected);
                        Assert.That(foundFlags[cluster] != 0, Is.EqualTo(exists), $"{channel} found");
                        Vector4 actual = values[bases[cluster] + local];
                        float error = 0f;
                        for (int component = 0; component < 4; component++)
                        {
                            bool equal = BitConverter.SingleToInt32Bits(actual[component]) ==
                                BitConverter.SingleToInt32Bits(expected[component]);
                            if (equal) continue;

                            // A value with exact decoding must have the same bits.
                            float difference = Mathf.Abs(actual[component] - expected[component]);
                            error = Mathf.Max(error, rounded ? difference : float.PositiveInfinity);
                        }
                        largestError = Mathf.Max(largestError, error);
                        if (error > RoundingTolerance) mismatches++;
                    }
                }
                Assert.That(mismatches, Is.Zero, $"{channel} ({encoding}): largest error {largestError}");
            }
        }

        // VgReadTriangleInputs (all channels in one pass) against the single channel reads (VgDecodeVertexInputs): each
        // channel alone and with all others, at each corner, and with three equal corners.
        private static void CheckTriangleInputs(ComputeShader shader, VgScene scene, VgMeshData data, int meshSlot)
        {
            int clusters = data.Clusters.Length;
            var bases = new uint[clusters];
            int vertices = 0;
            for (int cluster = 0; cluster < clusters; cluster++)
            {
                bases[cluster] = (uint)vertices;
                vertices += (int)data.Clusters[cluster].VertexCount;
            }
            int single = shader.FindKernel("VgDecodeVertexInputs");
            int triangle = shader.FindKernel("VgDecodeTriangleInputs");
            using var baseBuffer = new GraphicsBuffer(GraphicsBuffer.Target.Structured, clusters, 4);
            using var output = new GraphicsBuffer(GraphicsBuffer.Target.Structured, vertices, 16);
            using var found = new GraphicsBuffer(GraphicsBuffer.Target.Structured, clusters, 4);
            baseBuffer.SetData(bases);
            foreach (int kernel in new[] { single, triangle })
            {
                Bind(shader, kernel, scene, meshSlot);
                shader.SetBuffer(kernel, "_VgTestBase", baseBuffer);
                shader.SetBuffer(kernel, "_VgTestAttributes", output);
                shader.SetBuffer(kernel, "_VgTestFound", found);
            }
            var expected = new Vector4[vertices];
            var actual = new Vector4[vertices];
            var foundBits = new uint[clusters];
            foreach (VgVertexChannel channel in Enum.GetValues(typeof(VgVertexChannel)))
            {
                if (channel == VgVertexChannel.NormalW) continue;

                shader.SetInt("_VgTestChannel", (int)channel);
                shader.Dispatch(single, clusters, 1, 1);
                output.GetData(expected);
                bool exists = Array.Exists(data.Fields, field => field.Channel == channel || (channel >= VgVertexChannel.Uv0 &&
                    field.Channel >= VgVertexChannel.Uv0 && field.Channel < channel));
                // The resolve tells a mesh without normals by a zero normal.
                if (channel == VgVertexChannel.Normal && !exists) Array.Clear(expected, 0, vertices);
                foreach (int needed in new[] { 1 << (int)channel, 0x7F })
                {
                    for (int corner = 0; corner < 4; corner++)
                    {
                        shader.SetInt("_VgTestNeeded", needed);
                        shader.SetInt("_VgTestCorner", corner);
                        shader.Dispatch(triangle, clusters, 1, 1);
                        output.GetData(actual);
                        found.GetData(foundBits);
                        for (int vertex = 0; vertex < vertices; vertex++)
                        {
                            Assert.That((actual[vertex] - expected[vertex]).magnitude,
                                Is.LessThanOrEqualTo(RoundingTolerance),
                                $"{channel} of channels {needed:X}, corner {corner}, vertex {vertex}: {actual[vertex]} " +
                                $"against {expected[vertex]}");
                        }
                        Assert.That(foundBits.All(bits => ((bits >> (int)channel) & 1u) != 0u == exists), Is.True,
                            $"{channel} of channels {needed:X}: found");
                    }
                }
            }
        }

        private static void CheckTriangles(ComputeShader shader, VgScene scene, VgMeshData data, int meshSlot)
        {
            int clusters = data.Clusters.Length;
            var bases = new uint[clusters];
            int triangles = 0;
            for (int cluster = 0; cluster < clusters; cluster++)
            {
                bases[cluster] = (uint)triangles;
                triangles += (int)data.Clusters[cluster].TriangleCount;
            }

            int kernel = shader.FindKernel("VgDecodeTriangles");
            using var baseBuffer = new GraphicsBuffer(GraphicsBuffer.Target.Structured, clusters, 4);
            using var output = new GraphicsBuffer(GraphicsBuffer.Target.Structured, triangles, 16);
            baseBuffer.SetData(bases);
            Bind(shader, kernel, scene, meshSlot);
            shader.SetBuffer(kernel, "_VgTestBase", baseBuffer);
            shader.SetBuffer(kernel, "_VgTestTriangles", output);
            shader.Dispatch(kernel, clusters, 1, 1);
            var values = new uint[triangles * 4];
            output.GetData(values);

            var materialsSeen = new bool[2];
            for (int cluster = 0; cluster < clusters; cluster++)
            {
                VgCluster record = data.Clusters[cluster];
                for (int triangle = 0; triangle < record.TriangleCount; triangle++)
                {
                    VgMeshDecoder.Triangle(data, record, triangle, out int a, out int b, out int c, out int material);
                    int entry = (int)(bases[cluster] + triangle) * 4;
                    Assert.That(new[] { values[entry], values[entry + 1], values[entry + 2], values[entry + 3] },
                        Is.EqualTo(new[] { (uint)a, (uint)b, (uint)c, (uint)material }),
                        $"cluster {cluster} triangle {triangle}");
                    materialsSeen[material] = true;
                }
            }
            Assert.That(materialsSeen, Is.All.True, "both material slots");
        }

        private static void CheckBricks(ComputeShader shader, VgScene scene, VgMeshData data, int meshSlot)
        {
            int clusters = data.Clusters.Length;
            int entries = clusters * VgMeshData.MaximumClusterBricks * VgMeshData.BrickVoxels;
            int kernel = shader.FindKernel("VgDecodeBricks");
            using var voxels = new GraphicsBuffer(GraphicsBuffer.Target.Structured, entries, 16);
            using var values = new GraphicsBuffer(GraphicsBuffer.Target.Structured, entries, 16);
            using var origins = new GraphicsBuffer(GraphicsBuffer.Target.Structured,
                clusters * VgMeshData.MaximumClusterBricks, 16);
            voxels.SetData(new uint[entries * 4]);
            Bind(shader, kernel, scene, meshSlot);
            shader.SetBuffer(kernel, "_VgTestVoxels", voxels);
            shader.SetBuffer(kernel, "_VgTestAttributes", values);
            shader.SetBuffer(kernel, "_VgTestBrickOrigins", origins);
            shader.Dispatch(kernel, clusters, 1, 1);
            var gpuVoxels = new uint[entries * 4];
            var gpuValues = new Vector4[entries];
            var gpuOrigins = new Vector4[clusters * VgMeshData.MaximumClusterBricks];
            voxels.GetData(gpuVoxels);
            values.GetData(gpuValues);
            origins.GetData(gpuOrigins);

            int bricks = 0;
            int occupied = 0;
            var slots = new bool[2];
            for (int cluster = 0; cluster < clusters; cluster++)
            {
                VgCluster record = data.Clusters[cluster];
                if (!record.IsBrick) continue;

                float edge = data.PositionStep * record.VoxelSteps;
                for (int slot = 0; slot < record.BrickCount * VgMeshData.BrickVoxels; slot++)
                {
                    int brick = slot / VgMeshData.BrickVoxels;
                    int index = slot % VgMeshData.BrickVoxels;
                    if (index == 0)
                    {
                        bricks++;
                        // The brick origin: the first voxel of the brick on the decoder grid.
                        Vector3 origin = VgMeshDecoder.VoxelBounds(data, record, VgMeshDecoder.BrickCorner(data, record,
                            brick)).min;
                        Vector3 gpuOrigin = gpuOrigins[cluster * VgMeshData.MaximumClusterBricks + brick];
                        Assert.That(Vector3.Distance(gpuOrigin, origin), Is.LessThan(1e-4f),
                            $"cluster {cluster} brick {brick}: origin {gpuOrigin} against {origin}");
                    }
                    int entry = (cluster * VgMeshData.MaximumClusterBricks + brick) * VgMeshData.BrickVoxels + index;
                    const int Size = VgMeshData.BrickSize;
                    var coordinates = VgMeshDecoder.BrickCorner(data, record, brick) +
                        new Vector3Int(index % Size, index / Size % Size, index / (Size * Size));
                    string where = $"cluster {cluster} brick {brick} voxel {index}";
                    Assert.That(gpuVoxels[entry * 4 + 2], Is.EqualTo((uint)index), where + ": index");
                    Assert.That(gpuVoxels[entry * 4 + 3], Is.EqualTo((uint)record.BrickCount), where + ": brick count");
                    // Brick windows can overlap (as Unreal Nanite): a voxel of another brick is empty in this brick.
                    long header = record.TriangleStart + (long)brick * VgMeshData.BrickHeaderWords;
                    long firstRank = data.Triangles[header + 1];
                    long endRank = brick + 1 < record.BrickCount ?
                        data.Triangles[header + VgMeshData.BrickHeaderWords + 1] : record.VertexCount;
                    if (!VgMeshDecoder.TryGetVoxelRank(data, record, coordinates, out int rank) || rank < firstRank ||
                        rank >= endRank)
                    {
                        Assert.That(gpuVoxels[entry * 4], Is.EqualTo(0xFFFFFFFFu), where + ": empty");
                        continue;
                    }
                    occupied++;
                    VgMeshDecoder.Voxel(data, record, rank, out float density, out int material);
                    VgMeshDecoder.VoxelShape(data, record, rank, out float agreement, out float uvSpread);
                    Assert.That(gpuVoxels[entry * 4], Is.EqualTo((uint)rank), where + ": rank");
                    Assert.That(gpuVoxels[entry * 4 + 1], Is.EqualTo((uint)material), where + ": material");
                    Vector4 gpu = gpuValues[entry];
                    Assert.That(gpu.x, Is.EqualTo(density).Within(density * 1e-5f + RoundingTolerance), where + ": density");
                    Assert.That(gpu.y, Is.EqualTo(agreement).Within(RoundingTolerance), where + ": agreement");
                    Assert.That(gpu.z, Is.EqualTo(uvSpread).Within(uvSpread * 1e-5f + 1e-12f), where + ": UV spread");
                    Assert.That(gpu.w, Is.EqualTo(edge), where + ": edge");
                    slots[material] = true;
                }
            }
            Assert.That(bricks, Is.GreaterThan(0), "bricks");
            Assert.That(data.Clusters.Max(cluster => cluster.IsBrick ? cluster.BrickCount : 0), Is.GreaterThan(1),
                "a voxel cluster with several bricks");
            Assert.That(occupied, Is.GreaterThan(0), "occupied voxels");
            Assert.That(slots, Is.All.True, "voxels of both material slots");
        }

        private static void Bind(ComputeShader shader, int kernel, VgScene scene, int meshSlot)
        {
            shader.SetBuffer(kernel, "_VgMeshRows", scene.MeshData);
            shader.SetBuffer(kernel, "_VgMeshTableRows", scene.MeshTable);
            shader.SetInt("_VgTestMeshSlot", meshSlot);
        }
        #endregion

        #region Sources
        // The rock source of VgMeshTests (normal with w, color, UV1 with two and UV2 with four components) plus UV0 and
        // UV3, and two material slots, so that every channel and every encoding is in the mesh.
        private static VgMeshSource MakeSource()
        {
            VgMeshSource source = VgMeshTests.MakeRockSource(4, 1f);
            int count = source.Positions.Length;
            source.Uvs[0] = new Vector4[count];
            source.Uvs[3] = new Vector4[count];
            source.UvComponents[0] = 2;
            source.UvComponents[3] = 3;
            var random = new System.Random(11);
            for (int vertex = 0; vertex < count; vertex++)
            {
                source.Uvs[0][vertex] = new Vector4((float)random.NextDouble() * 8f - 4f, (float)random.NextDouble(), 0f,
                    0f);
                source.Uvs[3][vertex] = new Vector4((float)random.NextDouble() * 1000f - 500f,
                    (float)random.NextDouble() * 1e-3f, -(float)random.NextDouble(), 0f);
            }
            int triangles = source.Indices.Length / 3;
            source.MaterialCount = 2;
            source.TriangleMaterials = new int[triangles];
            for (int triangle = 0; triangle < triangles; triangle++)
            {
                source.TriangleMaterials[triangle] = source.Positions[source.Indices[triangle * 3]].x > 0f ? 1 : 0;
            }
            return source;
        }

        // The crown of VgBrickDagTests with a colour, UV0 and two material slots (cards alternate).
        private static VgMeshSource MakeCrownSource()
        {
            VgBrickDagTests.MakeCrown(out Vector3[] positions, out Vector3[] normals, out Vector4[] uvs, out int[] indices);
            int count = positions.Length;
            var source = new VgMeshSource
            {
                Positions = positions,
                Normals = Array.ConvertAll(normals, normal => new Vector4(normal.x, normal.y, normal.z, 1f)),
                HasNormalW = true,
                Colors = new Color32[count],
                Indices = indices,
                MaterialCount = 2,
                TriangleMaterials = new int[indices.Length / 3]
            };
            for (int vertex = 0; vertex < count; vertex++)
            {
                source.Colors[vertex] = new Color32((byte)(vertex * 7), (byte)(vertex * 13), (byte)(vertex * 29), 255);
            }
            source.Uvs[0] = uvs;
            source.UvComponents[0] = 2;
            for (int triangle = 0; triangle < source.TriangleMaterials.Length; triangle++)
            {
                source.TriangleMaterials[triangle] = triangle / 2 % 2;
            }
            return source;
        }
        #endregion
    }
}
