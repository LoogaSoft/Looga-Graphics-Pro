using System.Collections.Generic;
using NUnit.Framework;
using UnityEngine;

namespace LoogaSoft.VirtualGeometry.Tests
{
    // Rigid-part assemblies (stage F L2, as Unreal Nanite assemblies): the part finder (VgRigidParts) and the build
    // (VgMeshBuilder.BuildAssembly with rigid parts).
    public sealed class VgRigidAssemblyTests
    {
        internal const float Tolerance = 1e-4f;
        private const int LeafCopies = 12;
        private const int CardCopies = 5;

        #region Tests
        [Test]
        public void FinderPlacesTheCopies()
        {
            VgMeshSource source = MakeSource(out int plainTriangles);
            VgAssemblySource assembly = VgRigidParts.Find(source, Tolerance);
            Assert.That(assembly, Is.Not.Null, "parts");
            Assert.That(assembly.RigidParts.Count, Is.EqualTo(2), "a curved leaf part and a flat card part");
            Assert.That(assembly.Instances.Count, Is.EqualTo(LeafCopies + CardCopies), "instances");

            var used = new bool[source.Indices.Length / 3];
            foreach (VgPartInstance instance in assembly.Instances)
            {
                VgRigidPart part = assembly.RigidParts[instance.Part];
                Assert.That(instance.SourceTriangles.Length, Is.EqualTo(part.Indices.Length / 3), "triangles");
                for (int triangle = 0; triangle < instance.SourceTriangles.Length; triangle++)
                {
                    int sourceTriangle = instance.SourceTriangles[triangle];
                    used[sourceTriangle] = true;
                    for (int corner = 0; corner < 3; corner++)
                    {
                        int partVertex = part.Indices[triangle * 3 + corner];
                        int vertex = source.Indices[sourceTriangle * 3 + corner];
                        Vector3 placed = instance.Transform.MultiplyPoint3x4(part.Positions[partVertex]);
                        Assert.That(Vector3.Distance(placed, source.Positions[vertex]), Is.LessThanOrEqualTo(Tolerance),
                            "placed position");
                        Vector3 normal = instance.Transform.inverse.transpose.MultiplyVector(part.Normals[partVertex]);
                        Assert.That(Vector3.Angle(normal, source.Normals[vertex]),
                            Is.LessThanOrEqualTo(VgRigidParts.NormalTolerance), "placed normal");
                        Assert.That((Vector2)part.Uvs[0][partVertex], Is.EqualTo((Vector2)source.Uvs[0][vertex]), "UV0");
                        Assert.That(instance.Uvs[1], Is.EqualTo(source.Uvs[1][vertex]), "UV1 instance constant");
                        Assert.That(instance.Color, Is.EqualTo(source.Colors[vertex]), "colour instance constant");
                    }
                }
                Assert.That(part.ConstantColor && part.ConstantUvs[1] && !part.ConstantUvs[0], Is.True, "channel modes");
                Assert.That(instance.Transform.determinant, Is.GreaterThan(0f), "no mirror");
            }
            int plain = 0;
            foreach (bool triangle in used)
            {
                if (!triangle) plain++;
            }
            Assert.That(plain, Is.EqualTo(plainTriangles), "the rock, the mirrored leaf and the changed leaf stay plain");
        }

        [Test]
        public void RigidBuildDecodesToTheSource()
        {
            VgMeshSource source = MakeSource(out int plainTriangles);
            VgAssemblySource assembly = VgRigidParts.Find(source, Tolerance);
            VgMeshData mesh = VgMeshBuilder.BuildAssembly(assembly, VgMeshSettings.Default);
            VgAssemblyData data = mesh.Assembly;
            Assert.That(data.IsRigid, Is.True, "rigid");
            Assert.That(data.Parts.Length, Is.EqualTo(2), "parts stored once");
            Assert.That(data.CardCount, Is.EqualTo(LeafCopies + CardCopies), "instances");
            Assert.That(data.PartConstants[0], Is.EqualTo(1 | 4), "colour and UV1 are instance constants");

            // Each part keeps its own triangles once (not once for each instance).
            for (int part = 0; part < data.Parts.Length; part++)
            {
                int levelZero = 0;
                foreach (VgCluster cluster in data.Parts[part].Clusters)
                {
                    if (cluster.LevelIndex == 0) levelZero += (int)cluster.TriangleCount;
                }
                Assert.That(levelZero, Is.EqualTo(assembly.RigidParts[part].Indices.Length / 3), $"part {part} triangles");
            }

            // Each instance places the root of its part onto its source piece (within the grids and the tolerance).
            for (int index = 0; index < data.CardCount; index++)
            {
                VgPartInstance instance = assembly.Instances[index];
                var transform = Matrix4x4.identity;
                transform.SetRow(0, data.InstanceTransforms[index * 3]);
                transform.SetRow(1, data.InstanceTransforms[index * 3 + 1]);
                transform.SetRow(2, data.InstanceTransforms[index * 3 + 2]);
                var piece = new List<Vector3>();
                foreach (int triangle in instance.SourceTriangles)
                {
                    for (int corner = 0; corner < 3; corner++)
                    {
                        piece.Add(source.Positions[source.Indices[triangle * 3 + corner]]);
                    }
                }
                VgMeshData part = data.Parts[data.CardParts[index]];
                float limit = Tolerance + data.CardScales[index] * part.PositionStep + mesh.PositionStep;
                int decoded = 0;
                foreach (VgCluster cluster in part.Clusters)
                {
                    if (cluster.ParentError < VgCluster.RootParentError || cluster.LevelIndex != 0) continue;

                    for (int local = 0; local < cluster.VertexCount; local++)
                    {
                        Vector3 placed = transform.MultiplyPoint3x4(VgMeshDecoder.Position(part, cluster, local));
                        float nearest = float.MaxValue;
                        foreach (Vector3 point in piece)
                        {
                            nearest = Mathf.Min(nearest, Vector3.Distance(point, placed));
                        }
                        Assert.That(nearest, Is.LessThanOrEqualTo(limit), $"instance {index}: placed vertex");
                        decoded++;
                    }
                }
                Assert.That(decoded, Is.GreaterThan(0), $"instance {index}: root vertices");
            }

            // One reference cluster for each instance (no geometry); the plain triangles keep their level 0 clusters.
            int references = 0;
            int plain = 0;
            int levelZeroTriangles = 0;
            int rootTriangles = 0;
            foreach (VgCluster cluster in mesh.Clusters)
            {
                if (cluster.IsCardReference && cluster.Card >= 0)
                {
                    references++;
                    continue;
                }
                if (cluster.LevelIndex == 0) plain += (int)cluster.TriangleCount;
                if (cluster.LevelIndex == 0) levelZeroTriangles += (int)cluster.TriangleCount;
                if (cluster.ParentError >= VgCluster.RootParentError) rootTriangles += (int)cluster.TriangleCount;
            }
            Assert.That(references, Is.EqualTo(LeafCopies + CardCopies), "reference clusters");
            Assert.That(plain, Is.EqualTo(plainTriangles), "plain triangles");
            int placedTriangles = LeafCopies * assembly.RigidParts[0].Indices.Length / 3 +
                CardCopies * assembly.RigidParts[1].Indices.Length / 3;
            Assert.That(rootTriangles, Is.LessThan(levelZeroTriangles + placedTriangles), "levels above the parts");
            Assert.That(VgMeshBuilder.BuildAssembly(VgRigidParts.Find(source, Tolerance), VgMeshSettings.Default)
                .SourceHash, Is.EqualTo(mesh.SourceHash), "deterministic");
        }

        [Test]
        public void MeshWithoutRepeatsHasNoParts()
        {
            ClusterDagTests.MakeNoisyRock(3, out Vector3[] positions, out Vector3[] normals, out int[] indices);
            var source = new VgMeshSource { Positions = positions, Indices = indices };
            Assert.That(VgRigidParts.Find(source, Tolerance), Is.Null);
        }
        #endregion

        #region Meshes
        // A rock (unique), LeafCopies curved leaves placed by rotation, scale for each axis and translation (colour and UV1
        // constant on each leaf, UV0 per vertex), one mirrored leaf, one leaf with a vertex moved by 1 mm, and CardCopies
        // flat cards (two triangles, scaled in their plane). plainTriangles: the rock and the two leaves that no part
        // places.
        private static VgMeshSource MakeSource(out int plainTriangles)
        {
            var positions = new List<Vector3>();
            var normals = new List<Vector4>();
            var colors = new List<Color32>();
            var uv0 = new List<Vector4>();
            var uv1 = new List<Vector4>();
            var indices = new List<int>();
            ClusterDagTests.MakeNoisyRock(1, out Vector3[] rockPositions, out Vector3[] rockNormals, out int[] rockIndices);
            for (int vertex = 0; vertex < rockPositions.Length; vertex++)
            {
                positions.Add(rockPositions[vertex] * 0.1f + new Vector3(0f, -3f, 0f));
                normals.Add(rockNormals[vertex]);
                colors.Add(new Color32(10, 20, 30, 255));
                uv0.Add(Vector4.zero);
                uv1.Add(Vector4.zero);
            }
            indices.AddRange(rockIndices);
            plainTriangles = rockIndices.Length / 3;

            var random = new System.Random(5);
            MakeLeaf(out Vector3[] leafPositions, out Vector3[] leafNormals, out Vector4[] leafUvs, out int[] leafIndices);
            for (int copy = 0; copy < LeafCopies + 2; copy++)
            {
                Vector3 scale = new Vector3(Range(random, 0.6f, 1.6f), Range(random, 0.6f, 1.6f), Range(random, 0.6f, 1.6f));
                if (copy == LeafCopies) scale.x = -scale.x;
                Matrix4x4 transform = Matrix4x4.TRS(new Vector3(Range(random, -3f, 3f), Range(random, 0f, 4f),
                    Range(random, -3f, 3f)), Quaternion.Euler(Range(random, 0f, 360f), Range(random, 0f, 360f),
                    Range(random, 0f, 360f)), scale);
                var color = new Color32((byte)random.Next(256), (byte)random.Next(256), (byte)random.Next(256), 255);
                var pivot = new Vector4(Range(random, 0f, 64f), Range(random, 0f, 1f), 0f, 0f);
                int first = positions.Count;
                for (int vertex = 0; vertex < leafPositions.Length; vertex++)
                {
                    Vector3 position = transform.MultiplyPoint3x4(leafPositions[vertex]);
                    // The last leaf: one vertex moved by 1 mm.
                    if (copy == LeafCopies + 1 && vertex == 5) position += new Vector3(0.001f, 0f, 0f);
                    positions.Add(position);
                    Vector3 normal = transform.inverse.transpose.MultiplyVector(leafNormals[vertex]).normalized;
                    normals.Add(new Vector4(normal.x, normal.y, normal.z, 0f));
                    colors.Add(color);
                    uv0.Add(leafUvs[vertex]);
                    uv1.Add(pivot);
                }
                // A mirror reverses the winding of the copy, as a mirrored source piece would show it.
                for (int corner = 0; corner < leafIndices.Length; corner += 3)
                {
                    bool mirrored = copy == LeafCopies;
                    indices.Add(first + leafIndices[corner]);
                    indices.Add(first + leafIndices[corner + (mirrored ? 2 : 1)]);
                    indices.Add(first + leafIndices[corner + (mirrored ? 1 : 2)]);
                }
            }
            plainTriangles += 2 * leafIndices.Length / 3;

            for (int copy = 0; copy < CardCopies; copy++)
            {
                Matrix4x4 transform = Matrix4x4.TRS(new Vector3(Range(random, -3f, 3f), Range(random, 0f, 4f),
                    Range(random, -3f, 3f)), Quaternion.Euler(Range(random, 0f, 360f), Range(random, 0f, 360f),
                    Range(random, 0f, 360f)), new Vector3(Range(random, 0.5f, 2f), Range(random, 0.5f, 2f), 1f));
                var color = new Color32((byte)random.Next(256), 0, 0, 255);
                var pivot = new Vector4(copy, 0f, 0f, 0f);
                int first = positions.Count;
                Vector3[] corners = { new(0f, 0f, 0f), new(0.3f, 0f, 0f), new(0.3f, 0.2f, 0f), new(0f, 0.2f, 0f) };
                Vector3 normal = transform.inverse.transpose.MultiplyVector(Vector3.forward).normalized;
                for (int corner = 0; corner < 4; corner++)
                {
                    positions.Add(transform.MultiplyPoint3x4(corners[corner]));
                    normals.Add(new Vector4(normal.x, normal.y, normal.z, 0f));
                    colors.Add(color);
                    uv0.Add(new Vector4(corner == 1 || corner == 2 ? 1f : 0f, corner >= 2 ? 1f : 0f, 0f, 0f));
                    uv1.Add(pivot);
                }
                indices.AddRange(new[] { first, first + 2, first + 1, first, first + 3, first + 2 });
            }

            var source = new VgMeshSource
            {
                Positions = positions.ToArray(),
                Normals = normals.ToArray(),
                Colors = colors.ToArray(),
                Indices = indices.ToArray()
            };
            source.Uvs[0] = uv0.ToArray();
            source.Uvs[1] = uv1.ToArray();
            source.UvComponents[0] = 2;
            source.UvComponents[1] = 2;
            return source;
        }

        // A curved leaf of 6 x 3 quads in its own frame (about 0.2 m long), with exact surface normals.
        private static void MakeLeaf(out Vector3[] positions, out Vector3[] normals, out Vector4[] uvs, out int[] indices)
        {
            const int Columns = 6;
            const int Rows = 3;
            const float Length = 0.2f;
            positions = new Vector3[(Columns + 1) * (Rows + 1)];
            normals = new Vector3[positions.Length];
            uvs = new Vector4[positions.Length];
            for (int row = 0; row <= Rows; row++)
            {
                for (int column = 0; column <= Columns; column++)
                {
                    float u = (float)column / Columns * 2f - 1f;
                    float v = (float)row / Rows * 2f - 1f;
                    float width = 0.4f * Mathf.Sqrt(Mathf.Max(0.05f, 1f - u * u));
                    float x = u * 0.5f * Length;
                    float z = v * 0.5f * width * Length;
                    // Height y = a x^2 + b z^2, so the normal is (-2 a x, 1, -2 b z).
                    const float A = 3f;
                    const float B = 5f;
                    int vertex = row * (Columns + 1) + column;
                    positions[vertex] = new Vector3(x, A * x * x + B * z * z, z);
                    normals[vertex] = new Vector3(-2f * A * x, 1f, -2f * B * z).normalized;
                    uvs[vertex] = new Vector4((u + 1f) * 0.5f, (v + 1f) * 0.5f, 0f, 0f);
                }
            }
            var triangles = new List<int>();
            for (int row = 0; row < Rows; row++)
            {
                for (int column = 0; column < Columns; column++)
                {
                    int corner = row * (Columns + 1) + column;
                    triangles.AddRange(new[] { corner, corner + Columns + 1, corner + 1, corner + 1, corner + Columns + 1,
                        corner + Columns + 2 });
                }
            }
            indices = triangles.ToArray();
        }

        private static float Range(System.Random random, float low, float high)
        {
            return low + (float)random.NextDouble() * (high - low);
        }
        #endregion
    }
}
