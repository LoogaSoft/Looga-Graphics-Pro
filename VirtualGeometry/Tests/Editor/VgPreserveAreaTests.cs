using System.Collections.Generic;
using NUnit.Framework;
using UnityEngine;

namespace LoogaSoft.VirtualGeometry.Tests
{
    // Leaf-area preserving card levels (VgMeshSettings.PreserveArea, ClusterCards).
    public sealed class VgPreserveAreaTests
    {
        #region Tests
        [Test]
        public void CardCloudKeepsItsAreaWhileTheCardsHalve()
        {
            MakeCardCloud(2048, out Vector3[] positions, out int[] indices);
            ClusterCards cards = ClusterCards.Find(positions, indices, null, 32, 4, out Vector3[] expanded);
            Assert.That(cards, Is.Not.Null, "cards");
            Assert.That(cards.Count, Is.EqualTo(2048), "card count");
            ClusterDag dag = ClusterDagBuilder.Build(expanded, null, null, indices, null, ClusterDagSettings.Default, cards);

            float sourceArea = CutArea(dag, expanded, 0f, out int sourceTriangles);
            Assert.That(sourceTriangles, Is.EqualTo(indices.Length / 3), "level 0 cut");
            int reducedCuts = 0;
            int fewest = sourceTriangles;
            foreach (float error in CutErrors(dag))
            {
                float area = CutArea(dag, expanded, error, out int triangles);
                fewest = Mathf.Min(fewest, triangles);
                if (triangles > sourceTriangles * 0.6f) continue;

                reducedCuts++;
                Assert.That(area / sourceArea, Is.InRange(0.95f, 1.08f), $"area of the cut at error {error}");
            }
            Assert.That(reducedCuts, Is.GreaterThanOrEqualTo(2), "cuts with fewer cards");
            Assert.That(fewest, Is.LessThanOrEqualTo(sourceTriangles / 8), "the coarsest cut draws few cards");
        }

        [Test]
        public void CardCloudWithoutCardsDoesNotReduce()
        {
            // The control: the same cloud without the card levels keeps almost all of its triangles. Meshoptimizer only:
            // the quadric simplifier (the default, as Unreal Nanite) also reduces separate pieces.
            MakeCardCloud(2048, out Vector3[] positions, out int[] indices);
            ClusterDagSettings settings = ClusterDagSettings.Default;
            settings.Simplifier = ClusterSimplifierKind.Meshoptimizer;
            ClusterDag dag = ClusterDagBuilder.Build(positions, null, null, indices, null, settings);
            int fewest = int.MaxValue;
            foreach (float error in CutErrors(dag))
            {
                CutArea(dag, positions, error, out int triangles);
                fewest = Mathf.Min(fewest, triangles);
            }
            Assert.That(fewest, Is.GreaterThan(indices.Length / 3 / 2), "separate cards do not simplify");
        }

        [Test]
        public void MeshWithoutCardsBuildsTheSameData()
        {
            VgMeshSource source = MakeGridSource(48);
            VgMeshSettings preserve = VgMeshSettings.Default;
            preserve.PreserveArea = true;
            Assert.That(ClusterCards.Find(source.Positions, source.Indices, null, 32, 4, out _), Is.Null, "no cards");

            VgMeshData plain = VgMeshBuilder.Build(source, VgMeshSettings.Default);
            VgMeshData withOption = VgMeshBuilder.Build(source, preserve);
            withOption.SourceHash = plain.SourceHash;
            Assert.That(VgMeshSerializer.Write(withOption), Is.EqualTo(VgMeshSerializer.Write(plain)));
        }

        [Test]
        public void CardMeshBuildsWithTheOption()
        {
            MakeCardCloud(512, out Vector3[] positions, out int[] indices);
            var source = new VgMeshSource { Positions = positions, Indices = indices };
            source.Normals = new Vector4[positions.Length];
            for (int vertex = 0; vertex < positions.Length; vertex++)
            {
                source.Normals[vertex] = new Vector4(0f, 1f, 0f, 0f);
            }
            // Meshoptimizer: its plain build keeps the separate cards, so the card levels add levels. The quadric
            // simplifier reduces separate pieces itself (CardCloudKeepsItsAreaWhileTheCardsHalve covers its card levels).
            VgMeshSettings plainSettings = VgMeshSettings.Default;
            plainSettings.Clusters.Simplifier = ClusterSimplifierKind.Meshoptimizer;
            VgMeshSettings settings = plainSettings;
            settings.PreserveArea = true;
            VgMeshData data = VgMeshBuilder.Build(source, settings);
            VgMeshData plain = VgMeshBuilder.Build(source, plainSettings);
            Assert.That(data.LevelCount, Is.GreaterThan(plain.LevelCount), "card levels");
            Assert.That(VgMeshBuilder.Build(source, settings).SourceHash, Is.EqualTo(data.SourceHash), "deterministic hash");
        }
        #endregion

        #region Helpers
        // Square cards of two triangles, 0.3 m wide, at random positions and orientations in a 6 m sphere.
        private static void MakeCardCloud(int count, out Vector3[] positions, out int[] indices)
        {
            var random = new System.Random(3);
            positions = new Vector3[count * 4];
            indices = new int[count * 6];
            for (int card = 0; card < count; card++)
            {
                Vector3 center;
                do
                {
                    center = new Vector3(Next(random), Next(random), Next(random)) * 6f;
                }
                while (center.sqrMagnitude > 36f);
                Quaternion rotation = Quaternion.Euler(Next(random) * 180f, Next(random) * 180f, Next(random) * 180f);
                Vector3 right = rotation * Vector3.right * 0.15f;
                Vector3 up = rotation * Vector3.up * 0.15f;
                int first = card * 4;
                positions[first] = center - right - up;
                positions[first + 1] = center + right - up;
                positions[first + 2] = center + right + up;
                positions[first + 3] = center - right + up;
                indices[card * 6] = first;
                indices[card * 6 + 1] = first + 2;
                indices[card * 6 + 2] = first + 1;
                indices[card * 6 + 3] = first;
                indices[card * 6 + 4] = first + 3;
                indices[card * 6 + 5] = first + 2;
            }
        }

        private static float Next(System.Random random)
        {
            return (float)random.NextDouble() * 2f - 1f;
        }

        // One connected grid of size x size quads.
        private static VgMeshSource MakeGridSource(int size)
        {
            var positions = new Vector3[(size + 1) * (size + 1)];
            var normals = new Vector4[positions.Length];
            for (int y = 0; y <= size; y++)
            {
                for (int x = 0; x <= size; x++)
                {
                    positions[y * (size + 1) + x] = new Vector3(x * 0.1f, Mathf.Sin(x * 0.3f) * Mathf.Cos(y * 0.2f) * 0.2f, y * 0.1f);
                    normals[y * (size + 1) + x] = new Vector4(0f, 1f, 0f, 0f);
                }
            }
            var indices = new List<int>();
            for (int y = 0; y < size; y++)
            {
                for (int x = 0; x < size; x++)
                {
                    int corner = y * (size + 1) + x;
                    indices.AddRange(new[] { corner, corner + size + 1, corner + 1, corner + 1, corner + size + 1, corner + size + 2 });
                }
            }
            return new VgMeshSource { Positions = positions, Normals = normals, Indices = indices.ToArray() };
        }

        // The errors at which a uniform cut changes: each cluster error, just above.
        private static List<float> CutErrors(ClusterDag dag)
        {
            var errors = new SortedSet<float>();
            foreach (Cluster cluster in dag.Clusters)
            {
                if (cluster.LodError > 0f) errors.Add(cluster.LodError * 1.0001f);
            }
            return new List<float>(errors);
        }

        // A uniform cut: the clusters whose own error is within the error and whose parent error is not. The positions
        // are the source positions; the new vertices of the build (quadric or Preserve Area levels) follow them.
        private static float CutArea(ClusterDag dag, Vector3[] sourcePositions, float error, out int triangles)
        {
            var positions = new Vector3[sourcePositions.Length + dag.ExtraVertexPositions.Length];
            sourcePositions.CopyTo(positions, 0);
            dag.ExtraVertexPositions.CopyTo(positions, sourcePositions.Length);
            float area = 0f;
            triangles = 0;
            foreach (Cluster cluster in dag.Clusters)
            {
                if (cluster.LodError > error || cluster.ParentError <= error) continue;

                triangles += cluster.TriangleCount;
                for (int triangle = 0; triangle < cluster.TriangleCount; triangle++)
                {
                    int corner = cluster.IndexStart + triangle * 3;
                    Vector3 a = positions[dag.Indices[corner]];
                    Vector3 b = positions[dag.Indices[corner + 1]];
                    Vector3 c = positions[dag.Indices[corner + 2]];
                    area += Vector3.Cross(b - a, c - a).magnitude * 0.5f;
                }
            }
            return area;
        }
        #endregion
    }
}
