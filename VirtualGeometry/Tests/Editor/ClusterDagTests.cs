using System.Collections.Generic;
using NUnit.Framework;
using UnityEngine;

namespace LoogaSoft.VirtualGeometry.Tests
{
    public sealed class ClusterDagTests
    {
        private const float PixelsPerUnit = 1000f;

        #region Tests
        [Test]
        public void OpenGridBuildsCrackFreeCuts()
        {
            MakeGrid(64, false, out Vector3[] positions, out Vector3[] normals, out int[] indices);
            ClusterDag dag = ClusterDagBuilder.Build(positions, normals, indices, ClusterDagSettings.Default);
            Validate(dag, positions, indices);
        }

        [Test]
        public void ClosedSphereBuildsCrackFreeCuts()
        {
            MakeIcosphere(4, out Vector3[] positions, out Vector3[] normals, out int[] indices);
            ClusterDag dag = ClusterDagBuilder.Build(positions, normals, indices, ClusterDagSettings.Default);
            Validate(dag, positions, indices);
        }

        [Test]
        public void ClosedMeshesBuildOneRoot()
        {
            // As Nanite: a far instance draws one cluster. The clusters of a group that does not simplify try again in
            // the next level instead of staying roots.
            MakeIcosphere(4, out Vector3[] spherePositions, out Vector3[] sphereNormals, out int[] sphereIndices);
            ClusterDag sphere = ClusterDagBuilder.Build(spherePositions, sphereNormals, sphereIndices,
                ClusterDagSettings.Default);
            Assert.That(CountRoots(sphere), Is.EqualTo(1), "sphere roots");
            MakeNoisyRock(5, out Vector3[] rockPositions, out Vector3[] rockNormals, out int[] rockIndices);
            ClusterDag rock = ClusterDagBuilder.Build(rockPositions, rockNormals, rockIndices,
                ClusterDagSettings.Default);
            Assert.That(CountRoots(rock), Is.EqualTo(1), "rock roots");
            Validate(rock, rockPositions, rockIndices);
        }

        [Test]
        public void AttributeSeamStaysClosed()
        {
            MakeGrid(48, true, out Vector3[] positions, out Vector3[] normals, out int[] indices);
            ClusterDag dag = ClusterDagBuilder.Build(positions, normals, indices, ClusterDagSettings.Default);
            Validate(dag, positions, indices);
        }

        [Test]
        public void FarViewDrawsFewTriangles()
        {
            MakeGrid(64, false, out Vector3[] positions, out Vector3[] normals, out int[] indices);
            ClusterDag dag = ClusterDagBuilder.Build(positions, normals, indices, ClusterDagSettings.Default);
            Assert.That(dag.LevelCount, Is.GreaterThanOrEqualTo(4), "levels");

            int near = SelectedTriangles(dag, new Vector3(0f, 0.5f, 0f), 1f);
            int far = SelectedTriangles(dag, new Vector3(0f, 2000f, 0f), 1f);
            Assert.That(near, Is.GreaterThan(dag.SourceTriangles / 2), "near view keeps detail");
            Assert.That(far, Is.LessThan(dag.SourceTriangles / 10), "far view drops detail");
        }

        [Test]
        public void NoisyRockBuildsCrackFreeCuts()
        {
            MakeNoisyRock(5, out Vector3[] positions, out Vector3[] normals, out int[] indices);
            ClusterDag dag = ClusterDagBuilder.Build(positions, normals, indices, ClusterDagSettings.Default);
            Validate(dag, positions, indices);
        }

        [Test]
        public void SeparatePiecesBuildCrackFreeCuts()
        {
            MakePieces(6, out Vector3[] positions, out Vector3[] normals, out int[] indices);
            ClusterDag dag = ClusterDagBuilder.Build(positions, normals, indices, ClusterDagSettings.Default);
            // Far views draw each small piece with few coarse triangles, so the cut keeps less area (60 %).
            Validate(dag, positions, indices, 0.5f);
        }

        [Test]
        public void BuildIsDeterministic()
        {
            MakeNoisyRock(4, out Vector3[] positions, out Vector3[] normals, out int[] indices);
            ClusterDag first = ClusterDagBuilder.Build(positions, normals, indices, ClusterDagSettings.Default);
            ClusterDag second = ClusterDagBuilder.Build(positions, normals, indices, ClusterDagSettings.Default);
            Assert.That(second.Indices, Is.EqualTo(first.Indices), "indices");
            Assert.That(second.Clusters.Length, Is.EqualTo(first.Clusters.Length), "cluster count");
            for (int index = 0; index < first.Clusters.Length; index++)
            {
                Assert.That(second.Clusters[index], Is.EqualTo(first.Clusters[index]), $"cluster {index}");
            }
            Assert.That(second.Groups, Is.EqualTo(first.Groups), "groups");
        }

        [Test]
        public void BoxesHoldClusterTriangles()
        {
            MakeNoisyRock(4, out Vector3[] positions, out Vector3[] normals, out int[] indices);
            ClusterDag dag = ClusterDagBuilder.Build(positions, normals, indices, ClusterDagSettings.Default);
            foreach (Cluster cluster in dag.Clusters)
            {
                Bounds box = cluster.Box;
                for (int index = cluster.IndexStart; index < cluster.IndexStart + cluster.TriangleCount * 3; index++)
                {
                    Vector3 point = positions[dag.Indices[index]];
                    Assert.That(box.SqrDistance(point), Is.LessThanOrEqualTo(1e-10f), "box holds the vertex");
                    Assert.That(Vector3.Distance(point, cluster.Bounds),
                        Is.LessThanOrEqualTo(cluster.Bounds.w * 1.0001f + 1e-5f), "sphere holds the vertex");
                }
                Assert.That(Vector3.Distance(box.center, cluster.Bounds), Is.LessThanOrEqualTo(1e-4f),
                    "the sphere center is the box center");
            }
        }

        [Test]
        public void MatchesReferenceBuilder()
        {
            MakeGrid(64, false, out Vector3[] gridPositions, out Vector3[] gridNormals, out int[] gridIndices);
            CompareWithReference("grid", gridPositions, gridNormals, gridIndices);
            MakeIcosphere(4, out Vector3[] spherePositions, out Vector3[] sphereNormals, out int[] sphereIndices);
            // A perfect icosphere has many exact ties. Burst and Mono round them differently, so the cuts differ more.
            CompareWithReference("sphere", spherePositions, sphereNormals, sphereIndices, 0.08f);
            MakeNoisyRock(5, out Vector3[] rockPositions, out Vector3[] rockNormals, out int[] rockIndices);
            CompareWithReference("rock", rockPositions, rockNormals, rockIndices);
            MakePieces(6, out Vector3[] piecePositions, out Vector3[] pieceNormals, out int[] pieceIndices);
            CompareWithReference("pieces", piecePositions, pieceNormals, pieceIndices);
        }

        [Test]
        [Category("Performance")]
        public void LargeMeshBuildsFast()
        {
            // The first build compiles the Burst jobs.
            MakeGrid(16, false, out Vector3[] warmPositions, out Vector3[] warmNormals, out int[] warmIndices);
            ClusterDagBuilder.Build(warmPositions, warmNormals, warmIndices, ClusterDagSettings.Default);

            MakeNoisyRock(5, out Vector3[] rockPositions, out Vector3[] rockNormals, out int[] rockIndices);
            var watch = System.Diagnostics.Stopwatch.StartNew();
            ClusterDag rock = ClusterDagBuilder.Build(rockPositions, rockNormals, rockIndices,
                ClusterDagSettings.Default);
            double rockSeconds = watch.Elapsed.TotalSeconds;

            MakeGrid(708, false, out Vector3[] positions, out Vector3[] normals, out int[] indices);
            watch.Restart();
            ClusterDag dag = ClusterDagBuilder.Build(positions, normals, indices, ClusterDagSettings.Default);
            double seconds = watch.Elapsed.TotalSeconds;
            Debug.Log($"[VG build] rock {rock.SourceTriangles} triangles {rockSeconds:F3} s, " +
                $"{rock.Clusters.Length} clusters; grid {dag.SourceTriangles} triangles {seconds:F3} s, " +
                $"{dag.Clusters.Length} clusters, {dag.LevelCount} levels");
            Assert.That(rockSeconds, Is.LessThan(0.3), "rock build time");
            Assert.That(seconds, Is.LessThan(5.0), "1 M triangle build time");
        }
        #endregion

        #region Parity
        // The Burst builder and the managed builder must give the same quality: level count, cluster count, roots and
        // the triangles of the reference cuts. Both call the same meshoptimizer plugin (stage M), so this compares the
        // Burst weld, partitioner, locks and result checks. Meshes without exact ties give equal hierarchies.
        private static void CompareWithReference(string name, Vector3[] positions, Vector3[] normals, int[] indices,
            float tolerance = 0.02f)
        {
            ClusterDag dag = ClusterDagBuilder.Build(positions, normals, indices, ClusterDagSettings.Default);
            ClusterDag reference = ReferenceClusterDagBuilder.Build(positions, normals, indices,
                ClusterDagSettings.Default);
            int roots = CountRoots(dag);
            int referenceRoots = CountRoots(reference);
            long cutTriangles = 0;
            long referenceCutTriangles = 0;
            foreach ((Vector3 viewPosition, float pixelLimit) in ReferenceViews(positions))
            {
                cutTriangles += SelectedTriangles(dag, viewPosition, pixelLimit);
                referenceCutTriangles += SelectedTriangles(reference, viewPosition, pixelLimit);
            }
            Debug.Log($"[VG parity] {name}: levels {dag.LevelCount}/{reference.LevelCount}, clusters " +
                $"{dag.Clusters.Length}/{reference.Clusters.Length}, roots {roots}/{referenceRoots}, cut triangles " +
                $"{cutTriangles}/{referenceCutTriangles} (Burst/reference)");
            Assert.That(dag.LevelCount, Is.InRange(reference.LevelCount - 1, reference.LevelCount + 1),
                $"{name}: levels");
            Assert.That(dag.Clusters.Length,
                Is.InRange(reference.Clusters.Length * (1f - tolerance), reference.Clusters.Length * (1f + tolerance)),
                $"{name}: clusters");
            Assert.That(roots, Is.LessThanOrEqualTo(referenceRoots * (1f + tolerance) + 4), $"{name}: roots");
            Assert.That(cutTriangles,
                Is.InRange(referenceCutTriangles * (1.0 - tolerance), referenceCutTriangles * (1.0 + tolerance)),
                $"{name}: cut triangles");
        }

        private static int CountRoots(ClusterDag dag)
        {
            int roots = 0;
            foreach (Cluster cluster in dag.Clusters)
            {
                if (float.IsPositiveInfinity(cluster.ParentError))
                {
                    roots++;
                }
            }
            return roots;
        }

        // 60 random views around the mesh (0.2 to 60 times the mesh size away) with pixel limits of 1, 4 and 16.
        private static IEnumerable<(Vector3, float)> ReferenceViews(Vector3[] positions)
        {
            var bounds = new Bounds(positions[0], Vector3.zero);
            foreach (Vector3 position in positions)
            {
                bounds.Encapsulate(position);
            }
            var random = new System.Random(11);
            for (int view = 0; view < 60; view++)
            {
                Vector3 direction = new Vector3((float)random.NextDouble() - 0.5f, (float)random.NextDouble() - 0.5f,
                    (float)random.NextDouble() - 0.5f).normalized;
                float distance = bounds.extents.magnitude * Mathf.Pow(10f, (float)random.NextDouble() * 2.5f - 0.7f);
                yield return (bounds.center + direction * distance, new[] { 1f, 4f, 16f }[view % 3]);
            }
        }
        #endregion

        #region Validation
        private static void Validate(ClusterDag dag, Vector3[] positions, int[] indices, float smallestArea = 0.7f)
        {
            var classes = new Dictionary<Vector3, int>();
            var classOf = new int[positions.Length];
            for (int vertex = 0; vertex < positions.Length; vertex++)
            {
                if (!classes.TryGetValue(positions[vertex], out int positionClass))
                {
                    classes.Add(positions[vertex], positionClass = classes.Count);
                }
                classOf[vertex] = positionClass;
            }

            // Level 0 holds every source triangle once, and every cluster respects the size limit.
            var source = new HashSet<(int, int, int)>();
            for (int corner = 0; corner < indices.Length; corner += 3)
            {
                source.Add(Key(indices[corner], indices[corner + 1], indices[corner + 2]));
            }
            int levelZero = 0;
            foreach (Cluster cluster in dag.Clusters)
            {
                Assert.That(cluster.TriangleCount, Is.InRange(1, ClusterDagSettings.Default.ClusterTriangles));
                if (cluster.Level != 0) continue;

                for (int triangle = 0; triangle < cluster.TriangleCount; triangle++)
                {
                    int start = cluster.IndexStart + triangle * 3;
                    Assert.That(source.Remove(Key(dag.Indices[start], dag.Indices[start + 1], dag.Indices[start + 2])),
                        Is.True, "level 0 triangle is a source triangle and appears once");
                    levelZero++;
                }
            }
            Assert.That(source.Count, Is.Zero, "every source triangle is in level 0");
            Assert.That(levelZero, Is.EqualTo(indices.Length / 3));
            Assert.That(dag.LevelCount, Is.GreaterThanOrEqualTo(3), "levels");

            // Errors and error spheres grow toward the root.
            foreach (Cluster cluster in dag.Clusters)
            {
                Assert.That(cluster.LodError, Is.LessThanOrEqualTo(cluster.ParentError), "error is monotonic");
                if (float.IsPositiveInfinity(cluster.ParentError)) continue;

                float reach = Vector3.Distance(cluster.LodBounds, cluster.ParentBounds) + cluster.LodBounds.w;
                Assert.That(reach, Is.LessThanOrEqualTo(cluster.ParentBounds.w * 1.0001f + 1e-5f),
                    "parent sphere holds the cluster sphere");
            }

            // Every cut has the open edges of the source and no other: no cracks, no overlap.
            Dictionary<(int, int), int> sourceEdges = EdgeCounts(indices, 0, indices.Length, classOf);
            float sourceArea = Area(positions, indices, 0, indices.Length);
            int cuts = 0;
            int view = 0;
            foreach ((Vector3 viewPosition, float pixelLimit) in ReferenceViews(positions))
            {
                view++;
                var selected = new List<int>();
                ClusterDagSelection.Select(dag, viewPosition, PixelsPerUnit, pixelLimit, selected);
                var cut = new List<int>();
                foreach (int cluster in selected)
                {
                    Cluster item = dag.Clusters[cluster];
                    for (int index = item.IndexStart; index < item.IndexStart + item.TriangleCount * 3; index++)
                    {
                        cut.Add(dag.Indices[index]);
                    }
                }
                Dictionary<(int, int), int> cutEdges = EdgeCounts(cut.ToArray(), 0, cut.Count, classOf);
                foreach (KeyValuePair<(int, int), int> edge in cutEdges)
                {
                    sourceEdges.TryGetValue(edge.Key, out int sourceCount);
                    bool open = edge.Value == 1;
                    Assert.That(edge.Value, Is.LessThanOrEqualTo(2), $"view {view}: edge used more than twice");
                    if (open) Assert.That(sourceCount, Is.EqualTo(1), $"view {view}: crack at edge {edge.Key}");
                }
                foreach (KeyValuePair<(int, int), int> edge in sourceEdges)
                {
                    if (edge.Value != 1) continue;

                    Assert.That(cutEdges.TryGetValue(edge.Key, out int count) && count == 1, Is.True,
                        $"view {view}: source border edge {edge.Key} kept");
                }
                float area = Area(positions, cut.ToArray(), 0, cut.Count);
                // Coarse levels lose some area (a coarse sphere is a smaller polyhedron). More area means overlap.
                Assert.That(area, Is.InRange(sourceArea * smallestArea, sourceArea * 1.05f), $"view {view}: area");
                cuts++;
            }
            Assert.That(cuts, Is.EqualTo(60));
        }

        private static int SelectedTriangles(ClusterDag dag, Vector3 viewPosition, float pixelLimit)
        {
            var selected = new List<int>();
            ClusterDagSelection.Select(dag, viewPosition, PixelsPerUnit, pixelLimit, selected);
            int triangles = 0;
            foreach (int cluster in selected)
            {
                triangles += dag.Clusters[cluster].TriangleCount;
            }
            return triangles;
        }

        private static (int, int, int) Key(int a, int b, int c)
        {
            // Rotation keeps the winding.
            if (a <= b && a <= c) return (a, b, c);
            return b <= c ? (b, c, a) : (c, a, b);
        }

        private static Dictionary<(int, int), int> EdgeCounts(int[] indices, int start, int end, int[] classOf)
        {
            var counts = new Dictionary<(int, int), int>();
            for (int corner = start; corner < end; corner += 3)
            {
                for (int edge = 0; edge < 3; edge++)
                {
                    int a = classOf[indices[corner + edge]];
                    int b = classOf[indices[corner + (edge + 1) % 3]];
                    (int, int) key = a < b ? (a, b) : (b, a);
                    counts[key] = counts.TryGetValue(key, out int count) ? count + 1 : 1;
                }
            }
            return counts;
        }

        private static float Area(Vector3[] positions, int[] indices, int start, int end)
        {
            float area = 0f;
            for (int corner = start; corner < end; corner += 3)
            {
                area += 0.5f * Vector3.Cross(positions[indices[corner + 1]] - positions[indices[corner]],
                    positions[indices[corner + 2]] - positions[indices[corner]]).magnitude;
            }
            return area;
        }
        #endregion

        #region Meshes
        // A height-noise grid of 2 x n x n triangles, 1 unit per cell, open border. With a seam, the vertices of the
        // middle column exist twice (same position, other normal); the left and right triangles use different copies.
        internal static void MakeGrid(int n, bool seam, out Vector3[] positions, out Vector3[] normals,
            out int[] indices)
        {
            var points = new List<Vector3>();
            var pointNormals = new List<Vector3>();
            var column = new int[n + 1, n + 1];
            var seamCopy = new int[n + 1];
            for (int z = 0; z <= n; z++)
            for (int x = 0; x <= n; x++)
            {
                float height = 1.5f * Mathf.PerlinNoise(x * 0.11f, z * 0.13f) + 0.4f * Mathf.PerlinNoise(x * 0.5f, z * 0.45f);
                column[x, z] = points.Count;
                points.Add(new Vector3(x - n * 0.5f, height, z - n * 0.5f));
                pointNormals.Add(Vector3.up);
                if (seam && x == n / 2)
                {
                    seamCopy[z] = points.Count;
                    points.Add(points[points.Count - 1]);
                    pointNormals.Add(new Vector3(0.7f, 0.7f, 0f));
                }
            }
            var triangles = new List<int>();
            for (int z = 0; z < n; z++)
            for (int x = 0; x < n; x++)
            {
                // Cells right of the seam use the second copy of the seam vertices.
                int Vertex(int vx, int vz) => seam && vx == n / 2 && x >= n / 2 ? seamCopy[vz] : column[vx, vz];
                int a = Vertex(x, z), b = Vertex(x + 1, z), c = Vertex(x, z + 1), d = Vertex(x + 1, z + 1);
                triangles.AddRange(new[] { a, c, b, b, c, d });
            }
            positions = points.ToArray();
            normals = pointNormals.ToArray();
            indices = triangles.ToArray();
        }

        internal static void MakeIcosphere(int subdivisions, out Vector3[] positions, out Vector3[] normals,
            out int[] indices)
        {
            float t = (1f + Mathf.Sqrt(5f)) / 2f;
            var points = new List<Vector3>
            {
                new(-1, t, 0), new(1, t, 0), new(-1, -t, 0), new(1, -t, 0), new(0, -1, t), new(0, 1, t),
                new(0, -1, -t), new(0, 1, -t), new(t, 0, -1), new(t, 0, 1), new(-t, 0, -1), new(-t, 0, 1)
            };
            for (int index = 0; index < points.Count; index++)
            {
                points[index] = points[index].normalized * 10f;
            }
            var triangles = new List<int>
            {
                0, 11, 5, 0, 5, 1, 0, 1, 7, 0, 7, 10, 0, 10, 11, 1, 5, 9, 5, 11, 4, 11, 10, 2, 10, 7, 6, 7, 1, 8,
                3, 9, 4, 3, 4, 2, 3, 2, 6, 3, 6, 8, 3, 8, 9, 4, 9, 5, 2, 4, 11, 6, 2, 10, 8, 6, 7, 9, 8, 1
            };
            for (int level = 0; level < subdivisions; level++)
            {
                var middle = new Dictionary<long, int>();
                int Middle(int a, int b)
                {
                    long key = a < b ? (long)a << 32 | (uint)b : (long)b << 32 | (uint)a;
                    if (middle.TryGetValue(key, out int found)) return found;

                    points.Add(((points[a] + points[b]) * 0.5f).normalized * 10f);
                    middle.Add(key, points.Count - 1);
                    return points.Count - 1;
                }
                var next = new List<int>();
                for (int corner = 0; corner < triangles.Count; corner += 3)
                {
                    int a = triangles[corner], b = triangles[corner + 1], c = triangles[corner + 2];
                    int ab = Middle(a, b), bc = Middle(b, c), ca = Middle(c, a);
                    next.AddRange(new[] { a, ab, ca, b, bc, ab, c, ca, bc, ab, bc, ca });
                }
                triangles = next;
            }
            positions = points.ToArray();
            normals = new Vector3[positions.Length];
            for (int index = 0; index < positions.Length; index++)
            {
                normals[index] = positions[index].normalized;
            }
            indices = triangles.ToArray();
        }

        // An icosphere with radial noise at two scales, like a rock.
        internal static void MakeNoisyRock(int subdivisions, out Vector3[] positions, out Vector3[] normals,
            out int[] indices)
        {
            MakeIcosphere(subdivisions, out positions, out normals, out indices);
            for (int index = 0; index < positions.Length; index++)
            {
                Vector3 direction = positions[index].normalized;
                float noise = Mathf.PerlinNoise(direction.x * 2.1f + 3f, direction.z * 2.3f + direction.y * 1.7f + 5f) +
                    0.3f * Mathf.PerlinNoise(direction.x * 9f + direction.y * 4f + 11f, direction.z * 8f + 7f);
                positions[index] = direction * (10f * (0.75f + 0.5f * noise));
            }
        }

        // Separate small rocks in a row, so groups must take clusters of other pieces.
        internal static void MakePieces(int count, out Vector3[] positions, out Vector3[] normals, out int[] indices)
        {
            MakeNoisyRock(3, out Vector3[] piecePositions, out Vector3[] pieceNormals, out int[] pieceIndices);
            var points = new List<Vector3>();
            var pointNormals = new List<Vector3>();
            var triangles = new List<int>();
            for (int piece = 0; piece < count; piece++)
            {
                int start = points.Count;
                var offset = new Vector3(piece * 25f, 0f, (piece % 2) * 7f);
                foreach (Vector3 point in piecePositions)
                {
                    points.Add(point + offset);
                }
                pointNormals.AddRange(pieceNormals);
                foreach (int index in pieceIndices)
                {
                    triangles.Add(start + index);
                }
            }
            positions = points.ToArray();
            normals = pointNormals.ToArray();
            indices = triangles.ToArray();
        }
        #endregion
    }
}
