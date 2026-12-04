using System.Collections.Generic;
using NUnit.Framework;
using UnityEngine;

namespace LoogaSoft.VirtualGeometry.Tests
{
    public sealed class ClusterDagTests
    {
        private const float PixelsPerUnit = 1000f;

        #region Tests
        // The default builder (quadric, the Unreal Nanite method) and meshoptimizer must both give crack-free cuts.
        private static readonly ClusterSimplifierKind[] Kinds =
            { ClusterSimplifierKind.Quadric, ClusterSimplifierKind.Meshoptimizer };

        [Test]
        public void OpenGridBuildsCrackFreeCuts()
        {
            MakeGrid(64, false, out Vector3[] positions, out Vector3[] normals, out int[] indices);
            foreach (ClusterSimplifierKind kind in Kinds)
            {
                Validate(Build(positions, normals, indices, kind), positions, indices, kind);
            }
        }

        [Test]
        public void ClosedSphereBuildsCrackFreeCuts()
        {
            MakeIcosphere(4, out Vector3[] positions, out Vector3[] normals, out int[] indices);
            foreach (ClusterSimplifierKind kind in Kinds)
            {
                Validate(Build(positions, normals, indices, kind), positions, indices, kind);
            }
        }

        [Test]
        public void ClosedMeshesBuildOneRoot()
        {
            // As Nanite: a far instance draws one cluster. The clusters of a group that does not simplify try again in
            // the next level instead of staying roots.
            MakeIcosphere(4, out Vector3[] spherePositions, out Vector3[] sphereNormals, out int[] sphereIndices);
            MakeNoisyRock(5, out Vector3[] rockPositions, out Vector3[] rockNormals, out int[] rockIndices);
            foreach (ClusterSimplifierKind kind in Kinds)
            {
                ClusterDag sphere = Build(spherePositions, sphereNormals, sphereIndices, kind);
                Assert.That(CountRoots(sphere), Is.EqualTo(1), $"{kind}: sphere roots");
                ClusterDag rock = Build(rockPositions, rockNormals, rockIndices, kind);
                Assert.That(CountRoots(rock), Is.EqualTo(1), $"{kind}: rock roots");
                Validate(rock, rockPositions, rockIndices, kind);
            }
        }

        [Test]
        public void AttributeSeamStaysClosed()
        {
            MakeGrid(48, true, out Vector3[] positions, out Vector3[] normals, out int[] indices);
            foreach (ClusterSimplifierKind kind in Kinds)
            {
                Validate(Build(positions, normals, indices, kind), positions, indices, kind);
            }
        }

        [Test]
        public void FarViewDrawsFewTriangles()
        {
            MakeGrid(64, false, out Vector3[] positions, out Vector3[] normals, out int[] indices);
            foreach (ClusterSimplifierKind kind in Kinds)
            {
                ClusterDag dag = Build(positions, normals, indices, kind);
                Assert.That(dag.LevelCount, Is.GreaterThanOrEqualTo(4), $"{kind}: levels");

                int near = SelectedTriangles(dag, new Vector3(0f, 0.5f, 0f), 1f);
                int far = SelectedTriangles(dag, new Vector3(0f, 2000f, 0f), 1f);
                Assert.That(near, Is.GreaterThan(dag.SourceTriangles / 2), $"{kind}: near view keeps detail");
                Assert.That(far, Is.LessThan(dag.SourceTriangles / 10), $"{kind}: far view drops detail");
            }
        }

        [Test]
        public void NoisyRockBuildsCrackFreeCuts()
        {
            MakeNoisyRock(5, out Vector3[] positions, out Vector3[] normals, out int[] indices);
            foreach (ClusterSimplifierKind kind in Kinds)
            {
                Validate(Build(positions, normals, indices, kind), positions, indices, kind);
            }
        }

        [Test]
        public void SeparatePiecesBuildCrackFreeCuts()
        {
            MakePieces(6, out Vector3[] positions, out Vector3[] normals, out int[] indices);
            foreach (ClusterSimplifierKind kind in Kinds)
            {
                // Far views draw each small piece with few coarse triangles, so the cut keeps less area (60 %).
                Validate(Build(positions, normals, indices, kind), positions, indices, kind, 0.5f);
            }
        }

        [Test]
        public void BuildIsDeterministic()
        {
            MakeNoisyRock(4, out Vector3[] positions, out Vector3[] normals, out int[] indices);
            foreach (ClusterSimplifierKind kind in Kinds)
            {
                ClusterDag first = Build(positions, normals, indices, kind);
                ClusterDag second = Build(positions, normals, indices, kind);
                Assert.That(second.Indices, Is.EqualTo(first.Indices), $"{kind}: indices");
                Assert.That(second.ExtraVertexPositions, Is.EqualTo(first.ExtraVertexPositions), $"{kind}: positions");
                Assert.That(second.Clusters.Length, Is.EqualTo(first.Clusters.Length), $"{kind}: cluster count");
                for (int index = 0; index < first.Clusters.Length; index++)
                {
                    Assert.That(second.Clusters[index], Is.EqualTo(first.Clusters[index]), $"{kind}: cluster {index}");
                }
                Assert.That(second.Groups, Is.EqualTo(first.Groups), $"{kind}: groups");
            }
        }

        [Test]
        public void BoxesHoldClusterTriangles()
        {
            MakeNoisyRock(4, out Vector3[] positions, out Vector3[] normals, out int[] indices);
            foreach (ClusterSimplifierKind kind in Kinds)
            {
                ClusterDag dag = Build(positions, normals, indices, kind);
                Vector3[] expanded = Expanded(positions, dag);
                foreach (Cluster cluster in dag.Clusters)
                {
                    Bounds box = cluster.Box;
                    for (int index = cluster.IndexStart; index < cluster.IndexStart + cluster.TriangleCount * 3; index++)
                    {
                        Vector3 point = expanded[dag.Indices[index]];
                        Assert.That(box.SqrDistance(point), Is.LessThanOrEqualTo(1e-10f), $"{kind}: box holds the vertex");
                        Assert.That(Vector3.Distance(point, cluster.Bounds),
                            Is.LessThanOrEqualTo(cluster.Bounds.w * 1.0001f + 1e-5f), $"{kind}: sphere holds the vertex");
                    }
                    // Quadric builds use Ritter spheres (as Nanite); meshoptimizer builds the box-centre sphere.
                    if (kind != ClusterSimplifierKind.Meshoptimizer) continue;

                    Assert.That(Vector3.Distance(box.center, cluster.Bounds), Is.LessThanOrEqualTo(1e-4f),
                        "the sphere center is the box center");
                }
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
            // Budgets about 1.7 times the measured times (12-04: quadric rock 0.66 s, grid 12.0 s).
            BuildTimes(ClusterSimplifierKind.Meshoptimizer, 0.3, 5.0);
            BuildTimes(ClusterSimplifierKind.Quadric, 1.2, 20.0);
        }
        #endregion

        #region Builds
        private static ClusterDag Build(Vector3[] positions, Vector3[] normals, int[] indices, ClusterSimplifierKind kind)
        {
            ClusterDagSettings settings = ClusterDagSettings.Default;
            settings.Simplifier = kind;
            return ClusterDagBuilder.Build(positions, normals, indices, settings);
        }

        private static void BuildTimes(ClusterSimplifierKind kind, double rockBudget, double gridBudget)
        {
            // The first build compiles the Burst jobs.
            MakeGrid(16, false, out Vector3[] warmPositions, out Vector3[] warmNormals, out int[] warmIndices);
            Build(warmPositions, warmNormals, warmIndices, kind);

            MakeNoisyRock(5, out Vector3[] rockPositions, out Vector3[] rockNormals, out int[] rockIndices);
            var watch = System.Diagnostics.Stopwatch.StartNew();
            ClusterDag rock = Build(rockPositions, rockNormals, rockIndices, kind);
            double rockSeconds = watch.Elapsed.TotalSeconds;

            MakeGrid(708, false, out Vector3[] positions, out Vector3[] normals, out int[] indices);
            watch.Restart();
            ClusterDag dag = Build(positions, normals, indices, kind);
            double seconds = watch.Elapsed.TotalSeconds;
            Debug.Log($"[VG build] {kind}: rock {rock.SourceTriangles} triangles {rockSeconds:F3} s, " +
                $"{rock.Clusters.Length} clusters; grid {dag.SourceTriangles} triangles {seconds:F3} s, " +
                $"{dag.Clusters.Length} clusters, {dag.LevelCount} levels");
            Assert.That(rockSeconds, Is.LessThan(rockBudget), $"{kind}: rock build time");
            Assert.That(seconds, Is.LessThan(gridBudget), $"{kind}: 1 M triangle build time");
        }
        #endregion

        #region Parity
        // The Burst builder and the managed builder must give the same quality: level count, cluster count, roots and
        // the triangles of the reference cuts. Both call the same meshoptimizer plugin (stage M), so this compares the
        // Burst weld, partitioner, locks and result checks of meshoptimizer builds. Meshes without exact ties give
        // equal hierarchies.
        private static void CompareWithReference(string name, Vector3[] positions, Vector3[] normals, int[] indices,
            float tolerance = 0.02f)
        {
            ClusterDag dag = Build(positions, normals, indices, ClusterSimplifierKind.Meshoptimizer);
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
        // Quadric builds add new vertices (ClusterDag.ExtraVertexPositions) and simplify the mesh border (as Nanite), so
        // their cuts are checked by topology: each piece of a cut has the Euler characteristic and the border loop
        // count of a source piece (a crack opens another border loop). Meshoptimizer builds keep the source border, so
        // their cuts also keep each source border edge and have no other open edge.
        private static void Validate(ClusterDag dag, Vector3[] sourcePositions, int[] indices, ClusterSimplifierKind kind,
            float smallestArea = 0.7f)
        {
            Vector3[] positions = Expanded(sourcePositions, dag);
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
            bool keepsBorder = kind == ClusterSimplifierKind.Meshoptimizer;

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

            // Every cut has the open edges of the source and no other (meshoptimizer), and the topology of the source
            // pieces: no cracks, no overlap.
            Dictionary<(int, int), int> sourceEdges = EdgeCounts(indices, 0, indices.Length, classOf);
            float sourceArea = Area(positions, indices, 0, indices.Length);
            List<(int, int)> sourceShapes = PieceShapes(indices, classOf, classes.Count, "source");
            var shapes = new HashSet<(int, int)>(sourceShapes);
            int cuts = 0;
            int view = 0;
            foreach ((Vector3 viewPosition, float pixelLimit) in ReferenceViews(sourcePositions))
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
                List<(int, int)> cutShapes = PieceShapes(cut, classOf, classes.Count, $"{kind} view {view}");
                Assert.That(cutShapes.Count, Is.LessThanOrEqualTo(sourceShapes.Count), $"{kind} view {view}: pieces");
                foreach ((int, int) shape in cutShapes)
                {
                    Assert.That(shapes.Contains(shape), Is.True, $"{kind} view {view}: piece with Euler characteristic " +
                        $"{shape.Item1} and {shape.Item2} border loops (crack)");
                }
                if (keepsBorder)
                {
                    Dictionary<(int, int), int> cutEdges = EdgeCounts(cut.ToArray(), 0, cut.Count, classOf);
                    foreach (KeyValuePair<(int, int), int> edge in cutEdges)
                    {
                        sourceEdges.TryGetValue(edge.Key, out int sourceCount);
                        if (edge.Value == 1)
                        {
                            Assert.That(sourceCount, Is.EqualTo(1), $"view {view}: crack at edge {edge.Key}");
                        }
                    }
                    foreach (KeyValuePair<(int, int), int> edge in sourceEdges)
                    {
                        if (edge.Value != 1) continue;

                        Assert.That(cutEdges.TryGetValue(edge.Key, out int count) && count == 1, Is.True,
                            $"view {view}: source border edge {edge.Key} kept");
                    }
                }
                float area = Area(positions, cut.ToArray(), 0, cut.Count);
                // Coarse levels lose some area (a coarse sphere is a smaller polyhedron). More area means overlap.
                Assert.That(area, Is.InRange(sourceArea * smallestArea, sourceArea * 1.05f), $"{kind} view {view}: area");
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

        // The source positions and the new positions of a quadric build, in index order.
        private static Vector3[] Expanded(Vector3[] positions, ClusterDag dag)
        {
            var expanded = new Vector3[positions.Length + dag.ExtraVertexPositions.Length];
            positions.CopyTo(expanded, 0);
            dag.ExtraVertexPositions.CopyTo(expanded, positions.Length);
            return expanded;
        }

        // The shape of each connected piece of the triangles (by position class): its Euler characteristic (classes -
        // edges + triangles) and its border loops (pieces of the graph of edges with one triangle). No edge may have
        // more than two triangles.
        private static List<(int, int)> PieceShapes(IList<int> triangles, int[] classOf, int classCount, string name)
        {
            var edgeUses = new Dictionary<(int, int), int>();
            var pieces = new int[classCount];
            var loops = new int[classCount];
            for (int item = 0; item < classCount; item++)
            {
                pieces[item] = item;
                loops[item] = item;
            }
            for (int corner = 0; corner < triangles.Count; corner++)
            {
                int a = classOf[triangles[corner]];
                int b = classOf[triangles[corner - corner % 3 + (corner + 1) % 3]];
                (int, int) key = a < b ? (a, b) : (b, a);
                edgeUses[key] = edgeUses.TryGetValue(key, out int uses) ? uses + 1 : 1;
                Join(pieces, a, b);
            }
            var classesOf = new Dictionary<int, HashSet<int>>();
            var edgesOf = new Dictionary<int, int>();
            var trianglesOf = new Dictionary<int, int>();
            for (int corner = 0; corner < triangles.Count; corner++)
            {
                int item = classOf[triangles[corner]];
                int piece = Root(pieces, item);
                if (!classesOf.TryGetValue(piece, out HashSet<int> set)) classesOf.Add(piece, set = new HashSet<int>());
                set.Add(item);
                if (corner % 3 == 0) trianglesOf[piece] = trianglesOf.TryGetValue(piece, out int count) ? count + 1 : 1;
            }
            var borderClasses = new List<int>();
            foreach (KeyValuePair<(int, int), int> edge in edgeUses)
            {
                Assert.That(edge.Value, Is.LessThanOrEqualTo(2), $"{name}: edge used more than twice");
                int piece = Root(pieces, edge.Key.Item1);
                edgesOf[piece] = edgesOf.TryGetValue(piece, out int count) ? count + 1 : 1;
                if (edge.Value != 1) continue;

                Join(loops, edge.Key.Item1, edge.Key.Item2);
                borderClasses.Add(edge.Key.Item1);
            }
            var loopRoots = new Dictionary<int, HashSet<int>>();
            foreach (int item in borderClasses)
            {
                int piece = Root(pieces, item);
                if (!loopRoots.TryGetValue(piece, out HashSet<int> set)) loopRoots.Add(piece, set = new HashSet<int>());
                set.Add(Root(loops, item));
            }
            var shapes = new List<(int, int)>();
            foreach (KeyValuePair<int, HashSet<int>> piece in classesOf)
            {
                int euler = piece.Value.Count - edgesOf[piece.Key] + trianglesOf[piece.Key];
                shapes.Add((euler, loopRoots.TryGetValue(piece.Key, out HashSet<int> roots) ? roots.Count : 0));
            }
            return shapes;
        }

        private static int Root(int[] parent, int item)
        {
            while (parent[item] != item)
            {
                parent[item] = parent[parent[item]];
                item = parent[item];
            }
            return item;
        }

        private static void Join(int[] parent, int a, int b)
        {
            int rootA = Root(parent, a);
            int rootB = Root(parent, b);
            if (rootA != rootB) parent[Mathf.Max(rootA, rootB)] = Mathf.Min(rootA, rootB);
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
