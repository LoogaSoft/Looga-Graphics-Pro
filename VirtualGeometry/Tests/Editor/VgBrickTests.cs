using System;
using System.Collections.Generic;
using System.Linq;
using System.IO;
using NUnit.Framework;
using UnityEngine;

namespace LoogaSoft.VirtualGeometry.Tests
{
    // The voxel cluster format of VgMeshData (format version 6): serialization, the CPU decoding and the damage checks.
    public sealed class VgBrickTests
    {
        // The brick corners of the test voxel cluster, in voxels from its grid minimum: not on a 4-voxel grid (as Unreal
        // Nanite bricks).
        private static readonly Vector3Int[] BrickCorners = { new(0, 0, 0), new(5, 1, 8) };

        // Occupied voxels of the test voxel cluster (in voxels from its grid minimum), brick by brick, each brick in
        // voxel index order (x + 4 y + 16 z), with brick, density code and material slot.
        private static readonly (Vector3Int Voxel, int Brick, int Density, int Material)[] Voxels =
        {
            (new Vector3Int(0, 0, 0), 0, 255, 0),
            (new Vector3Int(3, 2, 0), 0, 17, 0),
            (new Vector3Int(1, 0, 1), 0, 128, 0),
            (new Vector3Int(5, 1, 8), 1, 1, 0),
            (new Vector3Int(7, 3, 11), 1, 200, 0)
        };

        // The voxel edge in grid steps: not a power of two.
        private const int VoxelSteps = 6;

        #region Tests
        [Test]
        public void BricksSurviveTheFileAndDecode()
        {
            VgMeshData data = WithBrick(out int brick);
            Assert.That(data.FindDamage(), Is.Null, "brick data");
            Assert.That(data.HasBricks, Is.True);

            byte[] bytes = VgMeshSerializer.Write(data);
            Assert.That(BitConverter.ToInt32(bytes, 4), Is.EqualTo(VgMeshData.BrickFormatVersion), "version");
            VgMeshData read = VgMeshSerializer.Read(bytes);
            Assert.That(read.Triangles, Is.EqualTo(data.Triangles), "voxel stream");
            Assert.That(read.Clusters[brick], Is.EqualTo(data.Clusters[brick]), "brick cluster");

            VgCluster cluster = read.Clusters[brick];
            Assert.That(cluster.IsBrick, Is.True);
            Assert.That(cluster.VoxelSteps, Is.EqualTo(VoxelSteps));
            for (int index = 0; index < Voxels.Length; index++)
            {
                (Vector3Int voxel, int _, int density, int material) = Voxels[index];
                Assert.That(VgMeshDecoder.TryGetVoxelRank(read, cluster, voxel, out int rank), Is.True, "voxel " + index);
                Assert.That(rank, Is.EqualTo(index), "rank " + index);
                Assert.That(VgMeshDecoder.VoxelCoordinates(read, cluster, rank), Is.EqualTo(voxel), "coordinates " + index);
                VgMeshDecoder.Voxel(read, cluster, rank, out float decodedDensity, out int decodedMaterial);
                Assert.That(decodedDensity, Is.EqualTo(VgMeshData.DecodeVoxelDensity((uint)density)), "density " + index);
                Assert.That(decodedMaterial, Is.EqualTo(material), "material " + index);
                Assert.That(VgMeshDecoder.TryGetAttribute(read, cluster, brick, rank, read.Fields[0].Channel,
                    out Vector4 attribute), Is.True, "attribute " + index);
                Assert.That(float.IsFinite(attribute.x), Is.True, "attribute value " + index);
            }
            Assert.That(VgMeshDecoder.TryGetVoxelRank(read, cluster, new Vector3Int(2, 2, 2), out _), Is.False, "empty");
            Assert.That(VgMeshDecoder.TryGetVoxelRank(read, cluster, new Vector3Int(4, 0, 0), out _), Is.False, "outside");
            Assert.That(cluster.BrickCount, Is.EqualTo(BrickCorners.Length), "bricks");
            Assert.That(VgMeshDecoder.BrickCorner(read, cluster, 1), Is.EqualTo(BrickCorners[1]),
                "brick corner");

            Bounds box = VgMeshDecoder.VoxelBounds(read, cluster, new Vector3Int(1, 0, 1));
            float edge = read.PositionStep * VoxelSteps;
            Assert.That(box.size.x, Is.EqualTo(edge), "voxel edge");
            Assert.That(box.min, Is.EqualTo((Vector3)cluster.GridMin * read.PositionStep + new Vector3(edge, 0f, edge)),
                "voxel corner");
        }

        [Test]
        public void DataWithoutBricksKeepsTheFirstFormat()
        {
            VgMeshData data = VgMeshBuilder.Build(VgMeshTests.MakeRockSource(2, 1f), VgMeshSettings.Default);
            Assert.That(data.HasBricks, Is.False);
            byte[] bytes = VgMeshSerializer.Write(data);
            Assert.That(BitConverter.ToInt32(bytes, 4), Is.EqualTo(VgMeshData.FormatVersion));
            Assert.That(VgMeshSerializer.Read(bytes).FindDamage(), Is.Null);
        }

        [Test]
        public void DamagedBricksAreRefusedBeforeTheGpu()
        {
            VgMeshData data = WithBrick(out int brick);
            byte[] bytes = VgMeshSerializer.Write(data);
            uint start = data.Clusters[brick].TriangleStart;
            long firstVoxel = data.Clusters[brick].VoxelWordStart;
            const int Second = VgMeshData.BrickHeaderWords;
            // Each damage would give the GPU a wrong voxel count, brick place, voxel size or material bin.
            var damages = new Action<VgMeshData>[]
            {
                damaged => damaged.Triangles[start + 2] |= 1u << 9,
                damaged => damaged.Clusters[brick].VertexCount++,
                damaged => damaged.Triangles[firstVoxel] &= ~255u,
                damaged => damaged.Triangles[firstVoxel] |= 31u << 8,
                damaged => damaged.Triangles[firstVoxel] |= 1u << 30,
                damaged => damaged.Clusters[brick].PositionStart = VgMeshData.MaximumVoxelSteps + 1,
                damaged => damaged.Clusters[brick].PositionStart = 0,
                damaged => damaged.Clusters[brick].Packing |= 1u,
                damaged => damaged.Clusters[brick].Packing |= 1u << 15,
                damaged => damaged.Clusters[brick].TriangleStart = (uint)damaged.Triangles.Length - 4,
                damaged => damaged.Triangles[start + Second] |= 1u << 30,
                damaged => damaged.Triangles[start + Second + 1]++,
                damaged => damaged.Clusters[brick].Packing = VgCluster.PackBrickBits(1, 0)
            };
            for (int index = 0; index < damages.Length; index++)
            {
                VgMeshData damaged = VgMeshSerializer.Read(bytes);
                damages[index](damaged);
                Assert.That(damaged.FindDamage(), Is.Not.Null, "damage " + index);
                byte[] file = VgMeshSerializer.Write(damaged);
                Assert.Throws<InvalidDataException>(() => VgMeshSerializer.Read(file), "file with damage " + index);
            }

            // A file of the first format cannot hold bricks.
            byte[] firstFormat = (byte[])bytes.Clone();
            BitConverter.GetBytes(VgMeshData.FormatVersion).CopyTo(firstFormat, 4);
            Assert.Throws<InvalidDataException>(() => VgMeshSerializer.Read(firstFormat), "bricks in format 1");
            byte[] newer = (byte[])bytes.Clone();
            BitConverter.GetBytes(VgMeshData.OpaqueLeafFormatVersion + 1).CopyTo(newer, 4);
            Assert.Throws<InvalidDataException>(() => VgMeshSerializer.Read(newer), "newer format");
            // Formats 2 to 4 held older brick layouts.
            for (int version = 2; version <= 4; version++)
            {
                byte[] older = (byte[])bytes.Clone();
                BitConverter.GetBytes(version).CopyTo(older, 4);
                Assert.Throws<InvalidDataException>(() => VgMeshSerializer.Read(older), "bricks of format " + version);
            }
        }
        [Test]
        public void OpaqueLeafSlotsRoundTripInTheirOwnFormat()
        {
            VgMeshData data = WithBrick(out int _);
            Assert.That(data.OpaqueLeafSlots, Is.EqualTo(0u));
            byte[] plain = VgMeshSerializer.Write(data);
            Assert.That(BitConverter.ToInt32(plain, 4), Is.EqualTo(VgMeshData.BrickFormatVersion), "no slots: brick format");

            data.OpaqueLeafSlots = 0b101u;
            byte[] bytes = VgMeshSerializer.Write(data);
            Assert.That(BitConverter.ToInt32(bytes, 4), Is.EqualTo(VgMeshData.OpaqueLeafFormatVersion), "version");
            VgMeshData read = VgMeshSerializer.Read(bytes);
            Assert.That(read.OpaqueLeafSlots, Is.EqualTo(0b101u));
            Assert.That(read.Clusters.Length, Is.EqualTo(data.Clusters.Length));
            Assert.That(read.PositionStep, Is.EqualTo(data.PositionStep));
            Assert.That(VgMeshSerializer.Read(plain).OpaqueLeafSlots, Is.EqualTo(0u));
        }

        [Test]
        public void TheBuildWritesBricksThatDecode()
        {
            VgBrickDagTests.MakeCrown(out Vector3[] positions, out Vector3[] normals, out Vector4[] uvs, out int[] indices);
            var source = new VgMeshSource { Positions = positions, Normals = new Vector4[positions.Length], Indices = indices };
            for (int vertex = 0; vertex < positions.Length; vertex++)
            {
                source.Normals[vertex] = normals[vertex];
            }
            source.Uvs[0] = uvs;
            source.UvComponents[0] = 2;
            VgMeshSettings settings = VgMeshSettings.Default;
            settings.VoxelBricks = true;
            Assert.That(VgMeshBuilder.ComputeSourceHash(source, settings),
                Is.Not.EqualTo(VgMeshBuilder.ComputeSourceHash(source, VgMeshSettings.Default)), "the switch is in the hash");

            VgMeshData data = VgMeshBuilder.Build(source, settings);
            Assert.That(data.FindDamage(), Is.Null, "damage");
            Assert.That(data.HasBricks, Is.True, "bricks");
            VgMeshData read = VgMeshSerializer.Read(VgMeshSerializer.Write(data));
            Assert.That(read.Triangles, Is.EqualTo(data.Triangles), "file");

            int bricks = 0;
            var agreements = new List<float>();
            var spreads = new List<float>();
            for (int index = 0; index < read.Clusters.Length; index++)
            {
                VgCluster cluster = read.Clusters[index];
                if (!cluster.IsBrick) continue;

                bricks++;
                // The decoded voxels fill the box of the cluster (the box of its occupied voxels).
                Bounds decoded = VgMeshDecoder.VoxelBounds(read, cluster, VgMeshDecoder.VoxelCoordinates(read, cluster, 0));
                for (int rank = 1; rank < cluster.VertexCount; rank++)
                {
                    decoded.Encapsulate(VgMeshDecoder.VoxelBounds(read, cluster,
                        VgMeshDecoder.VoxelCoordinates(read, cluster, rank)));
                }
                Assert.That(Vector3.Distance(decoded.min, cluster.BoxCenter - cluster.BoxExtent), Is.LessThan(1e-4f),
                    $"brick {index} decoded voxel minimum");
                Assert.That(Vector3.Distance(decoded.max, cluster.BoxCenter + cluster.BoxExtent), Is.LessThan(1e-4f),
                    $"brick {index} decoded voxel maximum");
                for (int rank = 0; rank < cluster.VertexCount; rank++)
                {
                    Vector3Int voxel = VgMeshDecoder.VoxelCoordinates(read, cluster, rank);
                    Assert.That(VgMeshDecoder.TryGetVoxelRank(read, cluster, voxel, out int again) && again == rank,
                        Is.True, $"brick {index} rank {rank}");
                    VgMeshDecoder.Voxel(read, cluster, rank, out float density, out int material);
                    Assert.That(density, Is.InRange(VgMeshData.DecodeVoxelDensity(1u), VgMeshData.DecodeVoxelDensity(255u)),
                        "density");
                    Assert.That(material, Is.EqualTo(0), "material");
                    Assert.That(VgMeshDecoder.TryGetAttribute(read, cluster, index, rank, VgVertexChannel.Normal,
                        out Vector4 normal), Is.True);
                    Assert.That(((Vector3)normal).magnitude, Is.EqualTo(1f).Within(1e-3f), "unit normal");
                    VgMeshDecoder.VoxelShape(read, cluster, rank, out float agreement, out float uvSpread);
                    Assert.That(agreement, Is.InRange(0f, 1f), "agreement");
                    Assert.That(uvSpread, Is.InRange(0f, 1f), "UV spread of 0-1 UVs");
                    agreements.Add(agreement);
                    spreads.Add(uvSpread);
                    Assert.That(VgMeshDecoder.TryGetAttribute(read, cluster, index, rank, VgVertexChannel.Uv0,
                        out Vector4 uv), Is.True);
                    Assert.That(uv.x, Is.InRange(0f, 1f), "uv x");
                    Assert.That(uv.y, Is.InRange(0f, 1f), "uv y");
                }
                Bounds box = new Bounds(cluster.BoxCenter, cluster.BoxExtent * 2f);
                Bounds first = VgMeshDecoder.VoxelBounds(read, cluster, VgMeshDecoder.VoxelCoordinates(read, cluster, 0));
                Assert.That(box.Contains(first.center), Is.True, $"brick {index}: box holds its voxels");
            }
            Assert.That(bricks, Is.GreaterThan(0));
            Assert.That(Array.FindAll(read.Clusters.AsSpan().ToArray(), cluster => cluster.ParentError >= VgCluster.RootParentError).Length,
                Is.EqualTo(1), "one root");
            // Random cards: voxels of one card agree fully and coarse voxels hold many directions; UVs spread inside a
            // card (0 to 1 over the card).
            Assert.That(agreements.Max(), Is.GreaterThan(0.9f), "a voxel of one card");
            Assert.That(agreements.Min(), Is.LessThan(0.5f), "a voxel of many directions");
            Assert.That(spreads.Max(), Is.GreaterThan(0.1f), "UV spread");
        }

        [Test]
        public void RootBricksIsInTheHashOnlyWhenSet()
        {
            VgMeshSource source = CrownWithTrunk();
            VgMeshSettings usual = VgMeshSettings.Default;
            usual.VoxelBricks = true;
            VgMeshSettings coarse = usual;
            coarse.RootBricks = 2;
            Assert.That(VgMeshBuilder.ComputeSourceHash(source, coarse),
                Is.Not.EqualTo(VgMeshBuilder.ComputeSourceHash(source, usual)), "with bricks");
            // Without voxel bricks the field has no effect: the data keeps its key.
            usual.VoxelBricks = coarse.VoxelBricks = false;
            Assert.That(VgMeshBuilder.ComputeSourceHash(source, coarse),
                Is.EqualTo(VgMeshBuilder.ComputeSourceHash(source, usual)), "without bricks");
        }

        [Test]
        public void SolidSlotsKeepTriangles()
        {
            VgMeshSource source = CrownWithTrunk();
            VgMeshSettings bricksOnly = VgMeshSettings.Default;
            bricksOnly.VoxelBricks = true;
            VgMeshSettings solid = bricksOnly;
            solid.SolidSlots = 1u;
            Assert.That(VgMeshBuilder.ComputeSourceHash(source, solid),
                Is.Not.EqualTo(VgMeshBuilder.ComputeSourceHash(source, bricksOnly)), "the solid slots are in the hash");

            // Without the rule the trunk becomes voxels too (the test sees the change).
            VgMeshData mixed = VgMeshBuilder.Build(source, bricksOnly);
            Assert.That(VoxelMaterials(mixed), Has.Member(0), "trunk voxels without solid slots");

            VgMeshData data = VgMeshBuilder.Build(source, solid);
            Assert.That(data.FindDamage(), Is.Null, "damage");
            Assert.That(data.HasBricks, Is.True, "the cards still take bricks");
            Assert.That(VoxelMaterials(data), Has.No.Member(0), "no trunk voxels");
            // The trunk triangles reach the roots: the coarsest cut still draws the trunk.
            bool rootTrunk = false;
            foreach (VgCluster cluster in data.Clusters)
            {
                if (cluster.IsBrick || cluster.ParentError < VgCluster.RootParentError) continue;

                for (int triangle = 0; triangle < cluster.TriangleCount && !rootTrunk; triangle++)
                {
                    VgMeshDecoder.Triangle(data, cluster, triangle, out _, out _, out _, out int material);
                    rootTrunk = material == 0;
                }
            }
            Assert.That(rootTrunk, Is.True, "trunk triangles in a root cluster");
        }

        [Test]
        public void OneFlatCardGivesItsAxisBothSides()
        {
            // 100 cards on one plane, each with a twin facing away: one axis, full agreement (n n^T counts a card the
            // same from both sides), the UV spread of 0-1 cards. Separate cards do not simplify, so the groups take
            // bricks.
            var positions = new List<Vector3>();
            var normals = new List<Vector4>();
            var uvs = new List<Vector4>();
            var indices = new List<int>();
            for (int card = 0; card < 100; card++)
            {
                var corner = new Vector3(card % 10, card / 10, 0f);
                for (int side = 0; side < 2; side++)
                {
                    int first = positions.Count;
                    for (int vertex = 0; vertex < 4; vertex++)
                    {
                        var uv = new Vector2(vertex == 1 || vertex == 2 ? 1f : 0f, vertex >= 2 ? 1f : 0f);
                        positions.Add(corner + (Vector3)(uv * 0.5f));
                        normals.Add(new Vector4(0f, 0f, side == 0 ? 1f : -1f, 1f));
                        uvs.Add(uv);
                    }
                    indices.AddRange(side == 0 ? new[] { first, first + 1, first + 2, first, first + 2, first + 3 } :
                        new[] { first, first + 2, first + 1, first, first + 3, first + 2 });
                }
            }
            var source = new VgMeshSource
            {
                Positions = positions.ToArray(),
                Normals = normals.ToArray(),
                Indices = indices.ToArray()
            };
            source.Uvs[0] = uvs.ToArray();
            source.UvComponents[0] = 2;
            VgMeshSettings settings = VgMeshSettings.Default;
            settings.VoxelBricks = true;
            VgMeshData data = VgMeshBuilder.Build(source, settings);
            Assert.That(data.FindDamage(), Is.Null);
            int index = Array.FindIndex(data.Clusters.AsSpan().ToArray(), cluster => cluster.IsBrick);
            Assert.That(index, Is.GreaterThanOrEqualTo(0), "a brick");
            VgCluster brick = data.Clusters[index];
            for (int rank = 0; rank < brick.VertexCount; rank++)
            {
                VgMeshDecoder.VoxelShape(data, brick, rank, out float agreement, out float uvSpread);
                Assert.That(agreement, Is.EqualTo(1f).Within(1f / 255f), "agreement " + rank);
                Assert.That(VgMeshDecoder.TryGetAttribute(data, brick, index, rank, VgVertexChannel.Normal,
                    out Vector4 normal), Is.True);
                Assert.That(Mathf.Abs(normal.z), Is.EqualTo(1f).Within(1e-3f), "axis " + rank);
                Assert.That(uvSpread, Is.GreaterThan(0f), "UV spread " + rank);
            }
        }

        [Test]
        public void UvSpreadCodesFollowTheLog()
        {
            Assert.That(VgMeshBuilder.UvSpreadCode(0f), Is.EqualTo(0));
            Assert.That(VgMeshBuilder.UvSpreadCode(1f / 65536f), Is.EqualTo(0));
            Assert.That(VgMeshBuilder.UvSpreadCode(1f), Is.EqualTo(128));
            Assert.That(VgMeshBuilder.UvSpreadCode(0.25f), Is.EqualTo(112));
            Assert.That(VgMeshBuilder.UvSpreadCode(1e9f), Is.EqualTo(255));
        }
        #endregion

        #region Helpers
        // Built rock data with one voxel cluster root of two bricks appended. The voxel attribute ranges take the minimum
        // codes of cluster 0 with 0 bits, so each voxel has the same attributes.
        // The cards of VgBrickDagTests.MakeCrown (slot 1) around a closed trunk (slot 0): a capped cylinder of radius
        // 0.25 through the crown, 48 sides and 64 rings.
        private static VgMeshSource CrownWithTrunk()
        {
            VgBrickDagTests.MakeCrown(out Vector3[] cardPositions, out Vector3[] cardNormals, out Vector4[] cardUvs,
                out int[] cardIndices);
            const int Sides = 48, Rings = 64;
            const float Radius = 0.25f, Bottom = -2f, Top = 2f;
            var positions = new List<Vector3>();
            var normals = new List<Vector4>();
            var uvs = new List<Vector4>();
            var indices = new List<int>();
            for (int ring = 0; ring <= Rings; ring++)
            {
                for (int side = 0; side <= Sides; side++)
                {
                    float angle = side * 2f * Mathf.PI / Sides;
                    var normal = new Vector3(Mathf.Cos(angle), 0f, Mathf.Sin(angle));
                    positions.Add(normal * Radius + Vector3.up * Mathf.Lerp(Bottom, Top, ring / (float)Rings));
                    normals.Add(normal);
                    uvs.Add(new Vector4(side / (float)Sides, ring / (float)Rings, 0f, 0f));
                }
            }
            for (int ring = 0; ring < Rings; ring++)
            {
                for (int side = 0; side < Sides; side++)
                {
                    int a = ring * (Sides + 1) + side, b = a + 1, c = a + Sides + 1, d = c + 1;
                    indices.AddRange(new[] { a, c, b, b, c, d });
                }
            }
            foreach ((float y, float facing) in new[] { (Bottom, -1f), (Top, 1f) })
            {
                int centre = positions.Count;
                positions.Add(Vector3.up * y);
                normals.Add(Vector3.up * facing);
                uvs.Add(new Vector4(0.5f, 0.5f, 0f, 0f));
                for (int side = 0; side < Sides; side++)
                {
                    float angle = side * 2f * Mathf.PI / Sides;
                    positions.Add(new Vector3(Mathf.Cos(angle) * Radius, y, Mathf.Sin(angle) * Radius));
                    normals.Add(Vector3.up * facing);
                    uvs.Add(new Vector4(0.5f + 0.5f * Mathf.Cos(angle), 0.5f + 0.5f * Mathf.Sin(angle), 0f, 0f));
                }
                for (int side = 0; side < Sides; side++)
                {
                    int first = centre + 1 + side, second = centre + 1 + (side + 1) % Sides;
                    indices.AddRange(facing > 0f ? new[] { centre, second, first } : new[] { centre, first, second });
                }
            }
            int trunkTriangles = indices.Count / 3;
            int trunkVertices = positions.Count;
            positions.AddRange(cardPositions);
            normals.AddRange(cardNormals.Select(normal => (Vector4)normal));
            uvs.AddRange(cardUvs);
            indices.AddRange(cardIndices.Select(index => index + trunkVertices));
            var materials = new int[indices.Count / 3];
            for (int triangle = trunkTriangles; triangle < materials.Length; triangle++)
            {
                materials[triangle] = 1;
            }
            var source = new VgMeshSource
            {
                Positions = positions.ToArray(),
                Normals = normals.ToArray(),
                Indices = indices.ToArray(),
                TriangleMaterials = materials,
                MaterialCount = 2
            };
            source.Uvs[0] = uvs.ToArray();
            source.UvComponents[0] = 2;
            return source;
        }

        // The material slots of all voxels of the data.
        private static HashSet<int> VoxelMaterials(VgMeshData data)
        {
            var materials = new HashSet<int>();
            foreach (VgCluster cluster in data.Clusters)
            {
                if (!cluster.IsBrick) continue;

                for (int rank = 0; rank < cluster.VertexCount; rank++)
                {
                    VgMeshDecoder.Voxel(data, cluster, rank, out _, out int material);
                    materials.Add(material);
                }
            }
            return materials;
        }

        private static VgMeshData WithBrick(out int brick)
        {
            VgMeshData data = VgMeshBuilder.Build(VgMeshTests.MakeRockSource(2, 1f), VgMeshSettings.Default);
            brick = data.Clusters.Length;

            const int Size = VgMeshData.BrickSize;
            var headers = new uint[BrickCorners.Length * VgMeshData.BrickHeaderWords];
            var words = new List<uint>();
            for (int slot = 0; slot < BrickCorners.Length; slot++)
            {
                Vector3Int corner = BrickCorners[slot];
                int header = slot * VgMeshData.BrickHeaderWords;
                headers[header] = (uint)(corner.x | corner.y << 10 | corner.z << 20);
                headers[header + 1] = (uint)words.Count;
                foreach ((Vector3Int voxel, int owner, int density, int material) in Voxels)
                {
                    if (owner != slot) continue;

                    Vector3Int cell = voxel - corner;
                    int index = cell.x + Size * (cell.y + Size * cell.z);
                    headers[header + 2 + index / 32] |= 1u << (index % 32);
                    words.Add((uint)density | (uint)material << 8);
                }
            }
            var triangles = new List<uint>(data.Triangles);
            uint start = (uint)triangles.Count;
            triangles.AddRange(headers);
            triangles.AddRange(words);
            data.Triangles = triangles.ToArray();

            var ranges = new uint[data.RangeStride];
            data.AttributeRanges.AsSpan(0, data.ComponentCount).CopyTo(ranges);
            var allRanges = new List<uint>(data.AttributeRanges);
            allRanges.AddRange(ranges);
            data.AttributeRanges = allRanges.ToArray();

            VgCluster root = data.Clusters[0];
            var cluster = new VgCluster
            {
                Sphere = root.Sphere,
                LodSphere = root.Sphere,
                ParentSphere = root.Sphere,
                BoxCenter = root.BoxCenter,
                BoxExtent = root.BoxExtent,
                LodError = 0.01f,
                ParentError = VgCluster.RootParentError,
                GridMin = root.GridMin,
                Packing = VgCluster.PackBrickBits(BrickCorners.Length, 0),
                PositionStart = VoxelSteps,
                VertexCount = (uint)Voxels.Length,
                TriangleStart = start,
                TriangleCount = 0,
                Level = (uint)data.LevelCount,
                MaterialMask = 1u,
                Group = -1
            };
            var clusters = new List<VgCluster>(data.Clusters) { cluster };
            data.Clusters = clusters.ToArray();
            return data;
        }
        #endregion
    }
}
