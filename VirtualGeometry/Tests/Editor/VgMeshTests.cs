using System;
using System.Collections.Generic;
using System.IO;
using NUnit.Framework;
using UnityEditor;
using UnityEngine;
using UnityEngine.Rendering;
using Object = UnityEngine.Object;

namespace LoogaSoft.VirtualGeometry.Tests
{
    public sealed class VgMeshTests
    {
        #region Tests
        [Test]
        public void EncodedVerticesMatchTheSource()
        {
            VgMeshSource source = MakeRockSource(5, 1f);
            VgMeshSettings settings = VgMeshSettings.Default;
            settings.Uv2Encoding = VgAttributeEncoding.Unorm8;
            VgMeshData data = VgMeshBuilder.Build(source, settings);
            CheckVertices(data, source, settings);
        }

        [Test]
        public void PrecisionOptionsBoundTheError()
        {
            VgMeshSource source = MakeRockSource(4, 1f);
            VgMeshSettings settings = VgMeshSettings.Default;
            settings.NormalBits = 10;
            settings.Uv1Encoding = VgAttributeEncoding.Fixed;
            settings.Uv1Step = 1f / 1000f;
            VgMeshData data = VgMeshBuilder.Build(source, settings);
            Assert.That(data.Fields[0].Precision, Is.EqualTo(10), "normal bits");
            CheckVertices(data, source, settings);
            long fullBits = 0;
            long packedBits = 0;
            foreach (VgCluster cluster in VgMeshBuilder.Build(source, VgMeshSettings.Default).Clusters)
            {
                fullBits += cluster.VertexCount * (long)cluster.AttributeBits;
            }
            foreach (VgCluster cluster in data.Clusters)
            {
                packedBits += cluster.VertexCount * (long)cluster.AttributeBits;
            }
            Assert.That(packedBits, Is.LessThan(fullBits), "fewer attribute bits");
        }

        [Test]
        public void LargeMeshKeepsThePositionPrecision()
        {
            // The largest Kubera rock mesh is about 1,900 m across. One grid for the mesh keeps the default step.
            VgMeshSource source = MakeRockSource(4, 95f);
            VgMeshData data = VgMeshBuilder.Build(source, VgMeshSettings.Default);
            Assert.That(data.PositionStep, Is.EqualTo(1f / 2048f), "grid step");
            CheckVertices(data, source, VgMeshSettings.Default);
        }

        [Test]
        public void MaterialsSurviveSimplification()
        {
            // Each piece has its own material, so every simplified triangle must keep the material of its piece.
            ClusterDagTests.MakePieces(6, out Vector3[] positions, out Vector3[] normals, out int[] indices);
            int piecePositions = positions.Length / 6;
            var source = new VgMeshSource
            {
                Positions = positions,
                Normals = ToVector4(normals),
                Indices = indices,
                TriangleMaterials = new int[indices.Length / 3],
                MaterialCount = 3
            };
            for (int triangle = 0; triangle < indices.Length / 3; triangle++)
            {
                source.TriangleMaterials[triangle] = indices[triangle * 3] / piecePositions % 3;
            }
            VgMeshData data = VgMeshBuilder.Build(source, VgMeshSettings.Default);
            ClusterDag dag = BuildDag(source, VgMeshSettings.Default);
            int[] order = VgMeshBuilder.ClusterOrder(dag);
            int coarse = 0;
            for (int index = 0; index < data.Clusters.Length; index++)
            {
                VgCluster cluster = data.Clusters[index];
                for (int triangle = 0; triangle < cluster.TriangleCount; triangle++)
                {
                    VgMeshDecoder.Triangle(data, cluster, triangle, out _, out _, out _, out int material);
                    int vertex = dag.Indices[dag.Clusters[order[index]].IndexStart + triangle * 3];
                    // A new vertex of a quadric build belongs to the piece of its source vertex.
                    if (vertex >= positions.Length) vertex = dag.ExtraVertexOrigins[vertex - positions.Length];
                    Assert.That(material, Is.EqualTo(vertex / piecePositions % 3), $"cluster {index}: material");
                    Assert.That(cluster.MaterialMask & (1u << material), Is.Not.Zero, $"cluster {index}: mask");
                    coarse += cluster.Level > 0 ? 1 : 0;
                }
            }
            Assert.That(coarse, Is.GreaterThan(0), "simplified triangles");
        }

        [Test]
        public void LargeClustersSplitInHalvesAsNanite()
        {
            VgMeshSource source = MakeFlatSource(24);
            VgMeshData data = VgMeshBuilder.Build(source, VgMeshSettings.Default);
            // Each encoded cluster decodes to the split hierarchy, with at most MaximumClusterVertices vertices.
            CheckVertices(data, source, VgMeshSettings.Default);
            Assert.That(data.FindDamage(), Is.Null, "damage");

            ClusterDag whole = BuildWholeDag(source, VgMeshSettings.Default);
            ClusterDag split = BuildDag(source, VgMeshSettings.Default);
            Assert.That(split.Clusters.Length, Is.GreaterThan(whole.Clusters.Length), "split clusters");
            // Each cluster is itself or two halves in a row: the first and the second half of its triangles, with its
            // group, errors and error spheres.
            var first = new int[whole.Clusters.Length + 1];
            int cursor = 0;
            for (int index = 0; index < whole.Clusters.Length; index++)
            {
                first[index] = cursor;
                Cluster cluster = whole.Clusters[index];
                Cluster firstHalf = split.Clusters[cursor];
                Assert.That(firstHalf.IndexStart, Is.EqualTo(cluster.IndexStart), $"cluster {index}: start");
                int halves = firstHalf.TriangleCount == cluster.TriangleCount ? 1 : 2;
                for (int half = 0; half < halves; half++)
                {
                    Cluster part = split.Clusters[cursor + half];
                    Assert.That(part.Group, Is.EqualTo(cluster.Group), $"cluster {index}: group");
                    Assert.That(part.Level, Is.EqualTo(cluster.Level), $"cluster {index}: level");
                    Assert.That(part.LodError, Is.EqualTo(cluster.LodError), $"cluster {index}: error");
                    Assert.That(part.ParentError, Is.EqualTo(cluster.ParentError), $"cluster {index}: parent error");
                    Assert.That(part.LodBounds, Is.EqualTo(cluster.LodBounds), $"cluster {index}: error sphere");
                    Assert.That(part.ParentBounds, Is.EqualTo(cluster.ParentBounds), $"cluster {index}: parent sphere");
                }
                if (halves == 2)
                {
                    Cluster secondHalf = split.Clusters[cursor + 1];
                    Assert.That(firstHalf.TriangleCount, Is.EqualTo(cluster.TriangleCount / 2), $"cluster {index}: half");
                    Assert.That(secondHalf.IndexStart, Is.EqualTo(cluster.IndexStart + firstHalf.TriangleCount * 3),
                        $"cluster {index}: second start");
                    Assert.That(secondHalf.TriangleCount, Is.EqualTo(cluster.TriangleCount - firstHalf.TriangleCount),
                        $"cluster {index}: second half");
                }
                cursor += halves;
            }
            first[whole.Clusters.Length] = cursor;
            Assert.That(cursor, Is.EqualTo(split.Clusters.Length), "clusters");
            // The groups: the same groups, each child range over the halves of its children, each split member counted
            // twice.
            Assert.That(split.Groups.Length, Is.EqualTo(whole.Groups.Length), "groups");
            var members = new int[split.Groups.Length];
            foreach (Cluster cluster in split.Clusters)
            {
                if (cluster.Group >= 0) members[cluster.Group]++;
            }
            for (int group = 0; group < split.Groups.Length; group++)
            {
                ClusterGroup before = whole.Groups[group];
                ClusterGroup after = split.Groups[group];
                Assert.That(after.ClusterCount, Is.EqualTo(members[group]), $"group {group}: members");
                Assert.That(after.FirstChild, Is.EqualTo(first[before.FirstChild]), $"group {group}: first child");
                Assert.That(after.ChildCount,
                    Is.EqualTo(first[before.FirstChild + before.ChildCount] - first[before.FirstChild]),
                    $"group {group}: children");
            }
        }

        [Test]
        public void WindSkeletonElementsDecodeExactly()
        {
            // UV channel 1 holds the skeleton element of each vertex as a texel centre of a 2,407 x 1 grid (the Jungle
            // skeleton count, LoogaWindSkeletonBaker); the wind build settings decode every element exactly.
            const int elements = 2407;
            VgMeshSource source = MakeRockSource(4, 1f);
            var random = new System.Random(3);
            var elementOf = new int[source.Positions.Length];
            for (int vertex = 0; vertex < elementOf.Length; vertex++)
            {
                elementOf[vertex] = random.Next(elements);
                source.Uvs[1][vertex] = new Vector4((elementOf[vertex] + 0.5f) / elements, 0.5f, 0f, 0f);
            }
            VgMeshSettings settings = VgMeshRule.GetBuildSettings(false, new Vector2(elements, 1f));
            VgMeshData data = VgMeshBuilder.Build(source, settings);
            CheckVertices(data, source, settings);
            ClusterDag dag = BuildDag(source, settings);
            int[] order = VgMeshBuilder.ClusterOrder(dag);
            int checkedCorners = 0;
            for (int index = 0; index < data.Clusters.Length; index++)
            {
                VgCluster cluster = data.Clusters[index];
                Cluster dagCluster = dag.Clusters[order[index]];
                for (int triangle = 0; triangle < cluster.TriangleCount; triangle++)
                {
                    VgMeshDecoder.Triangle(data, cluster, triangle, out int a, out int b, out int c, out _);
                    for (int corner = 0; corner < 3; corner++)
                    {
                        int vertex = dag.Indices[dagCluster.IndexStart + triangle * 3 + corner];
                        if (vertex >= elementOf.Length) vertex = dag.ExtraVertexOrigins[vertex - elementOf.Length];
                        int local = corner == 0 ? a : corner == 1 ? b : c;
                        Assert.That(VgMeshDecoder.TryGetAttribute(data, cluster, index, local, VgVertexChannel.Uv1,
                            out Vector4 uv), "UV 1");
                        Assert.That(Mathf.FloorToInt(uv.x * elements), Is.EqualTo(elementOf[vertex]),
                            $"cluster {index}: element");
                        checkedCorners++;
                    }
                }
            }
            Assert.That(checkedCorners, Is.GreaterThan(0), "corners");
        }

        [Test]
        public void BuildIsDeterministic()
        {
            VgMeshSource source = MakeRockSource(4, 1f);
            byte[] first = VgMeshSerializer.Write(VgMeshBuilder.Build(source, VgMeshSettings.Default));
            byte[] second = VgMeshSerializer.Write(VgMeshBuilder.Build(source, VgMeshSettings.Default));
            Assert.That(second, Is.EqualTo(first));
        }

        [Test]
        public void SerializerRoundTripKeepsTheData()
        {
            VgMeshData data = VgMeshBuilder.Build(MakeRockSource(4, 1f), VgMeshSettings.Default);
            byte[] bytes = VgMeshSerializer.Write(data);
            VgMeshData read = VgMeshSerializer.Read(bytes);
            AssertEqual(read, data);
            Assert.That(VgMeshSerializer.Write(read), Is.EqualTo(bytes), "bytes of the read data");
        }

        [Test]
        public void ClustersKnowTheirLongestEdge()
        {
            VgMeshData data = VgMeshBuilder.Build(MakeRockSource(4, 1f), VgMeshSettings.Default);
            for (int index = 0; index < data.Clusters.Length; index++)
            {
                VgCluster cluster = data.Clusters[index];
                float longest = 0f;
                for (int triangle = 0; triangle < cluster.TriangleCount; triangle++)
                {
                    VgMeshDecoder.Triangle(data, cluster, triangle, out int a, out int b, out int c, out int _);
                    Vector3 cornerA = VgMeshDecoder.Position(data, cluster, a);
                    Vector3 cornerB = VgMeshDecoder.Position(data, cluster, b);
                    Vector3 cornerC = VgMeshDecoder.Position(data, cluster, c);
                    longest = Mathf.Max(longest, Vector3.Distance(cornerA, cornerB), Vector3.Distance(cornerB, cornerC),
                        Vector3.Distance(cornerC, cornerA));
                }
                Assert.That(cluster.LongestEdgeSteps * data.PositionStep, Is.InRange(longest * 0.99999f,
                    longest * 1.00001f + data.PositionStep), $"cluster {index}");
            }
        }

        [Test]
        public void OldDataGetsItsEdgesAtTheLoad()
        {
            VgMeshData data = VgMeshBuilder.Build(MakeRockSource(4, 1f), VgMeshSettings.Default);
            byte[] bytes = VgMeshSerializer.Write(data);
            for (int index = 0; index < data.Clusters.Length; index++)
            {
                data.Clusters[index].LongestEdgeSteps = 0;
            }
            byte[] old = VgMeshSerializer.Write(data);
            Assert.That(old, Is.Not.EqualTo(bytes), "data without edges");

            using var stream = new MemoryStream(old);
            using var reader = new BinaryReader(stream);
            VgMeshData read = VgMeshSerializer.Read(reader, out long oldClusters);
            Assert.That(VgMeshSerializer.Write(read), Is.EqualTo(bytes), "the load finds the edges");
            Assert.That(oldClusters, Is.GreaterThan(0), "the load reports old records");

            // The update of a stored file (VgMeshCache) changes only the records.
            VgMeshSerializer.WriteClusters(stream, oldClusters, read.Clusters);
            Assert.That(stream.ToArray(), Is.EqualTo(bytes), "the updated file");
            stream.Position = 0;
            VgMeshSerializer.Read(reader, out oldClusters);
            Assert.That(oldClusters, Is.EqualTo(-1), "the updated file is not old");
        }

        [Test]
        public void SerializerRejectsOtherData()
        {
            byte[] bytes = VgMeshSerializer.Write(VgMeshBuilder.Build(MakeRockSource(2, 1f), VgMeshSettings.Default));
            byte[] magic = (byte[])bytes.Clone();
            magic[0] ^= 0xFF;
            Assert.Throws<InvalidDataException>(() => VgMeshSerializer.Read(magic), "magic");
            byte[] version = (byte[])bytes.Clone();
            version[4] ^= 0x7F;
            Assert.Throws<InvalidDataException>(() => VgMeshSerializer.Read(version), "version");
            byte[] truncated = new byte[bytes.Length - 7];
            Array.Copy(bytes, truncated, truncated.Length);
            Assert.Throws<InvalidDataException>(() => VgMeshSerializer.Read(truncated), "truncated");
        }

        [Test]
        public void DamagedDataIsRefusedBeforeTheGpu()
        {
            VgMeshData data = VgMeshBuilder.Build(MakeRockSource(2, 1f), VgMeshSettings.Default);
            Assert.That(data.FindDamage(), Is.Null, "built data");
            byte[] bytes = VgMeshSerializer.Write(data);
            // Each damage would give the GPU a wrong count or bound.
            var damages = new Action<VgMeshData>[]
            {
                damaged => damaged.Clusters[0].VertexCount = 0,
                damaged => damaged.Clusters[0].VertexCount = VgMeshData.MaximumClusterVertices + 1,
                damaged => damaged.Clusters[0].TriangleCount = VgMeshData.MaximumClusterTriangles + 1,
                damaged => damaged.Clusters[0].Sphere = new Vector4(float.NaN, 0f, 0f, 1f),
                damaged => damaged.Sphere = new Vector4(0f, 0f, 0f, float.PositiveInfinity),
                damaged => damaged.MaterialCount = VgMeshData.MaximumMaterials + 1
            };
            for (int index = 0; index < damages.Length; index++)
            {
                VgMeshData damaged = VgMeshSerializer.Read(bytes);
                damages[index](damaged);
                Assert.That(damaged.FindDamage(), Is.Not.Null, "damage " + index);
                byte[] file = VgMeshSerializer.Write(damaged);
                Assert.Throws<InvalidDataException>(() => VgMeshSerializer.Read(file), "file with damage " + index);
            }
        }

        [Test]
        public void SourceHashFollowsSourceAndSettings()
        {
            VgMeshSource source = MakeRockSource(3, 1f);
            Hash128 hash = VgMeshBuilder.ComputeSourceHash(source, VgMeshSettings.Default);
            Assert.That(VgMeshBuilder.ComputeSourceHash(MakeRockSource(3, 1f), VgMeshSettings.Default),
                Is.EqualTo(hash), "same source");

            source.Positions[17] += new Vector3(0f, 1e-3f, 0f);
            Assert.That(VgMeshBuilder.ComputeSourceHash(source, VgMeshSettings.Default), Is.Not.EqualTo(hash),
                "moved vertex");

            VgMeshSettings settings = VgMeshSettings.Default;
            settings.PositionPrecision = 1f / 1024f;
            Assert.That(VgMeshBuilder.ComputeSourceHash(MakeRockSource(3, 1f), settings), Is.Not.EqualTo(hash),
                "other settings");
            Assert.That(VgMeshBuilder.Build(MakeRockSource(3, 1f), VgMeshSettings.Default).SourceHash,
                Is.EqualTo(hash), "data hash");
        }

        [Test]
        public void ConstantChannelsUseNoBits()
        {
            // Normal w is 1 on every vertex, so no cluster stores bits for it. The codes of the other channels use
            // fewer bits than their encodings (16 or 8), because each cluster keeps only its range.
            VgMeshSource source = MakeRockSource(4, 1f);
            for (int vertex = 0; vertex < source.Normals.Length; vertex++)
            {
                source.Normals[vertex].w = 1f;
            }
            VgMeshData data = VgMeshBuilder.Build(source, VgMeshSettings.Default);
            Assert.That(data.Fields.Length, Is.EqualTo(5), "fields");
            Assert.That(data.ComponentCount, Is.EqualTo(13), "components");
            long fullBits = 0;
            long packedBits = 0;
            for (int index = 0; index < data.Clusters.Length; index++)
            {
                int rangeStart = index * data.RangeStride;
                // Component 2 is normal w (after the two octahedral codes).
                int bits = (int)(data.AttributeRanges[rangeStart + data.ComponentCount] >> 16 & 255);
                Assert.That(bits, Is.Zero, $"cluster {index}: normal w bits");
                fullBits += data.Clusters[index].VertexCount * (2 * 16 + 16 + 4 * 8 + 2 * 16 + 4 * 16L);
                packedBits += data.Clusters[index].VertexCount * (long)data.Clusters[index].AttributeBits;
            }
            Debug.Log($"[VG format] attribute bits {packedBits / (double)fullBits:P1} of the encodings");
            Assert.That(packedBits, Is.LessThan(fullBits), "packed attributes");
            CheckVertices(data, source, VgMeshSettings.Default);
        }

        [Test]
        public void MeshSourceReadsNormalWAndSubMeshes()
        {
            var mesh = new Mesh();
            try
            {
                mesh.SetVertexBufferParams(4,
                    new VertexAttributeDescriptor(VertexAttribute.Position, VertexAttributeFormat.Float32, 3),
                    new VertexAttributeDescriptor(VertexAttribute.Normal, VertexAttributeFormat.Float16, 4),
                    new VertexAttributeDescriptor(VertexAttribute.Color, VertexAttributeFormat.UNorm8, 4));
                var vertices = new MeshVertex[]
                {
                    new(new Vector3(0f, 0f, 0f), 0f, new Color32(10, 20, 30, 40)),
                    new(new Vector3(1f, 0f, 0f), 0.25f, new Color32(50, 60, 70, 80)),
                    new(new Vector3(0f, 0f, 1f), 0.5f, new Color32(90, 100, 110, 120)),
                    new(new Vector3(1f, 0f, 1f), 1f, new Color32(130, 140, 150, 160))
                };
                mesh.SetVertexBufferData(vertices, 0, 0, vertices.Length);
                mesh.subMeshCount = 2;
                mesh.SetTriangles(new[] { 0, 2, 1 }, 0);
                mesh.SetTriangles(new[] { 1, 2, 3 }, 1);

                VgMeshSource source = VgMeshSource.FromMesh(mesh);
                Assert.That(source.HasNormalW, Is.True, "normal w");
                Assert.That(source.Normals[1].w, Is.EqualTo(0.25f), "normal w value");
                Assert.That(source.Normals[3].y, Is.EqualTo(1f), "normal y");
                Assert.That(source.Colors[2], Is.EqualTo(new Color32(90, 100, 110, 120)), "color");
                Assert.That(source.Indices, Is.EqualTo(new[] { 0, 2, 1, 1, 2, 3 }), "indices");
                Assert.That(source.TriangleMaterials, Is.EqualTo(new[] { 0, 1 }), "materials");
                Assert.That(source.MaterialCount, Is.EqualTo(2), "material count");
            }
            finally
            {
                Object.DestroyImmediate(mesh);
            }
        }

        [Test]
        public void AssetKeepsTheDataThroughSerialization()
        {
            VgMeshData data = VgMeshBuilder.Build(MakeRockSource(3, 1f), VgMeshSettings.Default);
            var asset = ScriptableObject.CreateInstance<VgMeshAsset>();
            var copy = ScriptableObject.CreateInstance<VgMeshAsset>();
            try
            {
                asset.SetData(data);
                EditorJsonUtility.FromJsonOverwrite(EditorJsonUtility.ToJson(asset), copy);
                Assert.That(copy.ByteCount, Is.EqualTo(asset.ByteCount), "bytes");
                AssertEqual(copy.Data, data);
            }
            finally
            {
                Object.DestroyImmediate(asset);
                Object.DestroyImmediate(copy);
            }
        }
        #endregion

        #region Checks
        // Every triangle corner decodes to its source vertex: the position on the grid, the attributes in their
        // encodings. A source vertex in several clusters decodes to the same position in each, so cuts do not crack.
        // The new vertices of a quadric build (ClusterDag.ExtraVertexOrigins) decode to their own values.
        private static void CheckVertices(VgMeshData data, VgMeshSource source, VgMeshSettings settings)
        {
            ClusterDag dag = BuildDag(source, settings);
            if (dag.ExtraVertexOrigins.Length > 0) source = VgMeshBuilder.AddExtraVertices(source, dag, settings);
            int[] order = VgMeshBuilder.ClusterOrder(dag);
            Assert.That(data.Clusters.Length, Is.EqualTo(dag.Clusters.Length), "clusters");
            float largestError = 0.5f * Mathf.Sqrt(3f) * data.PositionStep;
            var decoded = new Dictionary<int, Vector3>();
            for (int index = 0; index < data.Clusters.Length; index++)
            {
                VgCluster cluster = data.Clusters[index];
                Cluster dagCluster = dag.Clusters[order[index]];
                if (index > 0)
                {
                    Assert.That(cluster.ParentError, Is.LessThanOrEqualTo(data.Clusters[index - 1].ParentError),
                        $"cluster {index}: sorted by parent error");
                }
                Assert.That(cluster.TriangleCount, Is.EqualTo(dagCluster.TriangleCount), $"cluster {index}: triangles");
                Assert.That(cluster.VertexCount, Is.LessThanOrEqualTo(VgMeshData.MaximumClusterVertices));
                var box = new Bounds(cluster.BoxCenter, cluster.BoxExtent * 2f);
                for (int triangle = 0; triangle < cluster.TriangleCount; triangle++)
                {
                    VgMeshDecoder.Triangle(data, cluster, triangle, out int a, out int b, out int c, out int material);
                    int dagMaterial = dag.TriangleMaterials?[dagCluster.IndexStart / 3 + triangle] ?? 0;
                    Assert.That(material, Is.EqualTo(dagMaterial), $"cluster {index}: material");
                    for (int corner = 0; corner < 3; corner++)
                    {
                        int vertex = dag.Indices[dagCluster.IndexStart + triangle * 3 + corner];
                        int local = corner == 0 ? a : corner == 1 ? b : c;
                        Assert.That(local, Is.LessThan(cluster.VertexCount), $"cluster {index}: local index");
                        Vector3 position = VgMeshDecoder.Position(data, cluster, local);
                        Assert.That(Vector3.Distance(position, source.Positions[vertex]),
                            Is.LessThanOrEqualTo(largestError * 1.0001f), $"cluster {index}: position");
                        Assert.That(box.SqrDistance(position), Is.LessThanOrEqualTo(1e-10f), $"cluster {index}: box");
                        Assert.That(Vector3.Distance(position, cluster.Sphere), Is.LessThanOrEqualTo(cluster.Sphere.w),
                            $"cluster {index}: sphere");
                        if (decoded.TryGetValue(vertex, out Vector3 earlier))
                        {
                            Assert.That(position == earlier, Is.True, $"cluster {index}: shared vertex position");
                        }
                        else
                        {
                            decoded.Add(vertex, position);
                        }
                        CheckAttributes(data, cluster, index, local, source, settings, vertex);
                    }
                }
            }
        }

        private static void CheckAttributes(VgMeshData data, VgCluster cluster, int index, int local,
            VgMeshSource source, VgMeshSettings settings, int vertex)
        {
            Assert.That(VgMeshDecoder.TryGetAttribute(data, cluster, index, local, VgVertexChannel.Normal, out Vector4 normal),
                Is.True);
            Vector3 sourceNormal = ((Vector3)source.Normals[vertex]).normalized;
            // The largest octahedral error is about 0.9 degrees at 8 bits and halves with each bit (0.2 at 10 bits).
            float largestAngle = 0.95f * Mathf.Pow(2f, 8 - settings.NormalBits);
            Assert.That(Vector3.Angle(normal, sourceNormal), Is.LessThanOrEqualTo(Mathf.Max(largestAngle, 0.02f)),
                $"cluster {index}: normal");
            Assert.That(VgMeshDecoder.TryGetAttribute(data, cluster, index, local, VgVertexChannel.NormalW, out Vector4 w),
                Is.True);
            Assert.That(w.x, Is.EqualTo(Half(source.Normals[vertex].w)), $"cluster {index}: normal w");
            Assert.That(VgMeshDecoder.TryGetAttribute(data, cluster, index, local, VgVertexChannel.Color, out Vector4 color),
                Is.True);
            Assert.That(color, Is.EqualTo((Vector4)(Color)source.Colors[vertex]), $"cluster {index}: color");
            for (int channel = 0; channel < VgMeshSource.UvChannels; channel++)
            {
                var uvChannel = (VgVertexChannel)((int)VgVertexChannel.Uv0 + channel);
                bool found = VgMeshDecoder.TryGetAttribute(data, cluster, index, local, uvChannel, out Vector4 uv);
                Assert.That(found, Is.EqualTo(source.Uvs[channel] != null), $"UV {channel} present");
                if (!found) continue;

                for (int component = 0; component < source.UvComponents[channel]; component++)
                {
                    float value = source.Uvs[channel][vertex][component];
                    float expected = settings.UvEncoding(channel) switch
                    {
                        VgAttributeEncoding.Half => Half(value),
                        VgAttributeEncoding.Unorm8 => Mathf.Round(Mathf.Clamp01(value) * 255f) / 255f,
                        VgAttributeEncoding.Fixed => FixedValue(value, settings.UvStep(channel)),
                        VgAttributeEncoding.Index => FixedValue(value, settings.UvStep(channel)),
                        _ => value
                    };
                    Assert.That(uv[component], Is.EqualTo(expected), $"cluster {index}: UV {channel}");
                }
            }
        }

        private static void AssertEqual(VgMeshData actual, VgMeshData expected)
        {
            Assert.That(actual.SourceHash, Is.EqualTo(expected.SourceHash), "hash");
            Assert.That(actual.SourceTriangles, Is.EqualTo(expected.SourceTriangles), "triangles");
            Assert.That(actual.LevelCount, Is.EqualTo(expected.LevelCount), "levels");
            Assert.That(actual.MaterialCount, Is.EqualTo(expected.MaterialCount), "materials");
            Assert.That(actual.PositionStep, Is.EqualTo(expected.PositionStep), "step");
            Assert.That(actual.Bounds, Is.EqualTo(expected.Bounds), "bounds");
            Assert.That(actual.Sphere, Is.EqualTo(expected.Sphere), "sphere");
            Assert.That(actual.ComponentCount, Is.EqualTo(expected.ComponentCount), "components");
            Assert.That(actual.RangeStride, Is.EqualTo(expected.RangeStride), "range stride");
            Assert.That(actual.AttributeRanges, Is.EqualTo(expected.AttributeRanges), "ranges");
            Assert.That(actual.Fields, Is.EqualTo(expected.Fields), "fields");
            Assert.That(actual.Clusters, Is.EqualTo(expected.Clusters), "clusters");
            Assert.That(actual.Positions, Is.EqualTo(expected.Positions), "positions");
            Assert.That(actual.Attributes, Is.EqualTo(expected.Attributes), "attributes");
            Assert.That(actual.Triangles, Is.EqualTo(expected.Triangles), "triangle words");
        }
        #endregion

        #region Sources
        // A noisy rock with the Kubera rock face channels: a 4-component normal (w = show), colors, UV1 as a ground
        // offset in meters and UV2 as four 0 to 1 masks.
        internal static VgMeshSource MakeRockSource(int subdivisions, float scale)
        {
            ClusterDagTests.MakeNoisyRock(subdivisions, out Vector3[] positions, out Vector3[] normals, out int[] indices);
            int count = positions.Length;
            var source = new VgMeshSource
            {
                Positions = new Vector3[count],
                Normals = new Vector4[count],
                HasNormalW = true,
                Colors = new Color32[count],
                Indices = indices
            };
            source.Uvs[1] = new Vector4[count];
            source.Uvs[2] = new Vector4[count];
            source.UvComponents[1] = 2;
            source.UvComponents[2] = 4;
            var random = new System.Random(5);
            for (int vertex = 0; vertex < count; vertex++)
            {
                source.Positions[vertex] = positions[vertex] * scale;
                source.Normals[vertex] = new Vector4(normals[vertex].x, normals[vertex].y, normals[vertex].z,
                    vertex % 7 == 0 ? 0f : 1f);
                source.Colors[vertex] = new Color32((byte)random.Next(256), (byte)random.Next(256),
                    (byte)random.Next(256), (byte)random.Next(256));
                source.Uvs[1][vertex] = new Vector4((float)random.NextDouble() * 10f - 5f,
                    (float)random.NextDouble() * 4f - 2f, 0f, 0f);
                source.Uvs[2][vertex] = new Vector4((float)random.NextDouble(), (float)random.NextDouble(),
                    (float)random.NextDouble(), (float)random.NextDouble());
            }
            // Values that test the half rounding: subnormal halves, a tie, the largest half and values above it.
            float[] specials = { 1e-6f, -3e-5f, 6.1e-5f, 1f + 1f / 2048f, 65504f, 65520f, 1e6f, -0f };
            for (int index = 0; index < specials.Length; index++)
            {
                source.Uvs[1][index].x = specials[index];
            }
            return source;
        }

        // A flat-shaded grid: each triangle has its own three vertices with the face normal, so a cluster of 128
        // triangles has 384 vertices (above VgMeshData.MaximumClusterVertices). Normal w and colors as the rock source
        // (CheckAttributes reads them).
        private static VgMeshSource MakeFlatSource(int n)
        {
            ClusterDagTests.MakeGrid(n, false, out Vector3[] positions, out _, out int[] indices);
            var source = new VgMeshSource
            {
                Positions = new Vector3[indices.Length],
                Normals = new Vector4[indices.Length],
                HasNormalW = true,
                Colors = new Color32[indices.Length],
                Indices = new int[indices.Length]
            };
            for (int corner = 0; corner < indices.Length; corner++)
            {
                int first = corner - corner % 3;
                Vector3 normal = Vector3.Cross(positions[indices[first + 1]] - positions[indices[first]],
                    positions[indices[first + 2]] - positions[indices[first]]).normalized;
                source.Positions[corner] = positions[indices[corner]];
                source.Normals[corner] = new Vector4(normal.x, normal.y, normal.z, 1f);
                source.Colors[corner] = new Color32((byte)(corner * 7), (byte)(corner * 13), (byte)(corner * 29), 255);
                source.Indices[corner] = corner;
            }
            return source;
        }

        // The hierarchy that VgMeshBuilder builds for the source (the build is deterministic), with its large clusters
        // split as the builder splits them before the encode.
        private static ClusterDag BuildDag(VgMeshSource source, VgMeshSettings settings)
        {
            ClusterDag dag = BuildWholeDag(source, settings);
            VgMeshBuilder.SplitLargeClusters(dag, source.Positions,
                settings.Clusters.Simplifier == ClusterSimplifierKind.Quadric);
            return dag;
        }

        // The hierarchy before the split of large clusters.
        private static ClusterDag BuildWholeDag(VgMeshSource source, VgMeshSettings settings)
        {
            Vector3[] normals = null;
            if (source.Normals != null)
            {
                normals = Array.ConvertAll(source.Normals, normal => (Vector3)normal);
            }
            Vector4[] colors = null;
            if (source.Colors != null)
            {
                colors = Array.ConvertAll(source.Colors, color => (Vector4)(Color)color);
            }
            return ClusterDagBuilder.Build(source.Positions, normals, colors, source.Indices, source.TriangleMaterials,
                settings.Clusters, null, null, null, null, VgMeshBuilder.SimplifierUvs(source, settings));
        }

        // The nearest multiple of the power-of-two step (the builder rounds the step down to a power of two).
        private static float FixedValue(float value, float step)
        {
            float power = Mathf.Pow(2f, Mathf.FloorToInt(Mathf.Log(step, 2f)));
            return Mathf.Floor(value / power + 0.5f) * power;
        }

        private static Vector4[] ToVector4(Vector3[] vectors)
        {
            return Array.ConvertAll(vectors, vector => new Vector4(vector.x, vector.y, vector.z, 1f));
        }

        // The nearest 16-bit float, ties to the even value (IEEE and GPU rounding). Mathf.FloatToHalf rounds a tie away
        // from zero, so an odd result with an equally near lower neighbor becomes that neighbor.
        private static float Half(float value)
        {
            ushort half = Mathf.FloatToHalf(value);
            float rounded = Mathf.HalfToFloat(half);
            if ((half & 1) == 0 || float.IsInfinity(rounded)) return rounded;

            float lower = Mathf.HalfToFloat((ushort)(half - 1));
            return Math.Abs((double)lower - value) == Math.Abs((double)rounded - value) ? lower : rounded;
        }

        private readonly struct MeshVertex
        {
            private readonly Vector3 _position;
            private readonly ushort _normalX;
            private readonly ushort _normalY;
            private readonly ushort _normalZ;
            private readonly ushort _normalW;
            private readonly Color32 _color;

            public MeshVertex(Vector3 position, float show, Color32 color)
            {
                _position = position;
                _normalX = Mathf.FloatToHalf(0f);
                _normalY = Mathf.FloatToHalf(1f);
                _normalZ = Mathf.FloatToHalf(0f);
                _normalW = Mathf.FloatToHalf(show);
                _color = color;
            }
        }
        #endregion
    }
}
