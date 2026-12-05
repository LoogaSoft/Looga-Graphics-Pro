using System.Collections.Generic;
using NUnit.Framework;
using UnityEngine;

namespace LoogaSoft.VirtualGeometry.Tests
{
    // Area-preserving cluster levels (ClusterPreserveArea, as Unreal Nanite "Preserve Area"): prune, then the open mesh
    // border of each group moves out until the group has its area again.
    public sealed class VgPreserveAreaDagTests
    {
        private const float PixelsPerUnit = 1000f;

        #region Tests
        [Test]
        public void GroupsKeepTheirArea()
        {
            MakeLeafCloud(400, 5, out Vector3[] positions, out _, out _, out int[] indices);
            ClusterDag dag = BuildDag(positions, indices, new ClusterPreserveArea());
            Vector3[] expanded = Expanded(positions, dag);
            int moved = 0;
            float worst = 0f;
            for (int group = 0; group < dag.Groups.Length; group++)
            {
                ClusterGroup data = dag.Groups[group];
                float before = 0f;
                for (int cluster = 0; cluster < dag.Clusters.Length; cluster++)
                {
                    if (dag.Clusters[cluster].Group == group) before += ClusterArea(dag, expanded, cluster);
                }
                float after = 0f;
                bool usesNew = false;
                for (int cluster = data.FirstChild; cluster < data.FirstChild + data.ChildCount; cluster++)
                {
                    after += ClusterArea(dag, expanded, cluster);
                    usesNew |= UsesNewVertices(dag, cluster, positions.Length);
                }
                if (!usesNew) continue;

                moved++;
                worst = Mathf.Max(worst, Mathf.Abs(after / before - 1f));
                Assert.That(after / before, Is.InRange(0.99f, 1.01f), $"group {group}: area kept");
            }
            Debug.Log($"[VG preserve area] {moved} of {dag.Groups.Length} groups moved their border, largest area " +
                $"change {worst:P2}, {dag.ExtraVertexOrigins.Length} new vertices for {positions.Length} source vertices");
            Assert.That(moved, Is.GreaterThanOrEqualTo(10), "groups that moved their border");
        }

        [Test]
        public void OpenLeafSheetBuildsCrackFreeCuts()
        {
            MakeLeafSheet(48, out Vector3[] positions, out int[] indices);
            ClusterDag dag = BuildDag(positions, indices, new ClusterPreserveArea());
            Assert.That(dag.ExtraVertexOrigins.Length, Is.GreaterThan(0), "new vertices");
            int fewest = ValidateCuts(dag, positions, indices, 0.85f, 1.1f);
            Assert.That(fewest, Is.LessThan(indices.Length / 3 / 10), "far views draw few triangles");
        }

        [Test]
        public void LeafCloudThinsAtTheSameArea()
        {
            MakeLeafCloud(600, 7, out Vector3[] positions, out _, out _, out int[] indices);
            ClusterDag dag = BuildDag(positions, indices, new ClusterPreserveArea());
            Vector3[] expanded = Expanded(positions, dag);
            int[] classOf = Classes(expanded);
            var sourceCut = new List<int>(indices);
            float sourceArea = Area(expanded, sourceCut);
            int sourceLeaves = Components(sourceCut, classOf);
            Assert.That(sourceLeaves, Is.EqualTo(600), "source leaves");

            int thinCuts = 0;
            int fewestLeaves = sourceLeaves;
            var report = new System.Text.StringBuilder();
            foreach (float error in CutErrors(dag))
            {
                List<int> cut = UniformCut(dag, error);
                int leaves = Components(cut, classOf);
                float share = Area(expanded, cut) / sourceArea;
                fewestLeaves = Mathf.Min(fewestLeaves, leaves);
                report.Append($" {leaves}:{share:F3}");
                Assert.That(share, Is.InRange(0.9f, 1.1f), $"cut at error {error}: area ({leaves} leaves)");
                if (leaves <= sourceLeaves / 2) thinCuts++;
            }
            Debug.Log($"[VG preserve area] leaf cloud cuts (leaves:area share):{report}");
            Assert.That(thinCuts, Is.GreaterThanOrEqualTo(1), "cuts with at most half of the leaves");
        }

        [Test]
        public void BuildIsDeterministic()
        {
            MakeLeafCloud(200, 11, out Vector3[] positions, out _, out _, out int[] indices);
            ClusterDag first = BuildDag(positions, indices, new ClusterPreserveArea());
            ClusterDag second = BuildDag(positions, indices, new ClusterPreserveArea());
            Assert.That(first.ExtraVertexOrigins.Length, Is.GreaterThan(0), "new vertices");
            Assert.That(second.Indices, Is.EqualTo(first.Indices), "indices");
            Assert.That(second.ExtraVertexOrigins, Is.EqualTo(first.ExtraVertexOrigins), "origins");
            Assert.That(second.ExtraVertexPositions, Is.EqualTo(first.ExtraVertexPositions), "positions");
            Assert.That(second.Clusters, Is.EqualTo(first.Clusters), "clusters");
            Assert.That(second.Groups, Is.EqualTo(first.Groups), "groups");
        }

        [Test]
        public void FullCapacityFallsBackToSimplification()
        {
            MakeLeafCloud(150, 17, out Vector3[] positions, out _, out _, out int[] indices);
            ClusterDag none = BuildDag(positions, indices, new ClusterPreserveArea { VertexCapacity = 0f });
            Assert.That(none.ExtraVertexOrigins.Length, Is.Zero, "no room: no new vertices");
            ValidateCuts(none, positions, indices, 0.2f, 1.1f);

            // Room for half of the new vertices of the full build: the first groups move their border, the groups
            // after them simplify without the move.
            ClusterDag full = BuildDag(positions, indices, new ClusterPreserveArea());
            int room = full.ExtraVertexOrigins.Length / 2;
            Assert.That(room, Is.GreaterThan(0), "new vertices of the full build");
            var small = new ClusterPreserveArea { VertexCapacity = (float)room / positions.Length };
            ClusterDag some = BuildDag(positions, indices, small);
            Assert.That(some.ExtraVertexOrigins.Length, Is.InRange(1, room + 1), "new vertices within the room");
            ValidateCuts(some, positions, indices, 0.2f, 1.1f);
        }

        [Test]
        public void MeshBuilderAppendsTheNewVertices()
        {
            MakeLeafCloud(200, 13, out Vector3[] positions, out Vector4[] normals, out Vector4[] uvs, out int[] indices);
            var source = new VgMeshSource { Positions = positions, Normals = normals, Indices = indices };
            source.Uvs[0] = uvs;
            source.UvComponents[0] = 2;
            var preserve = new ClusterPreserveArea();
            // Meshoptimizer: its new vertices take the attributes of their source vertices, and its hierarchy does not
            // depend on the attributes (QuadricMeshBuilderKeepsNewAttributes checks the quadric builder).
            VgMeshSettings settings = VgMeshSettings.Default;
            settings.Clusters.Simplifier = ClusterSimplifierKind.Meshoptimizer;
            VgMeshData data = VgMeshBuilder.Build(source, settings, preserve);
            Assert.That(data.SourceHash, Is.Not.EqualTo(VgMeshBuilder.Build(source, settings).SourceHash), "hash");

            ClusterDag dag = ClusterDagBuilder.Build(positions, null, null, indices, null, settings.Clusters, null, null,
                null, preserve);
            Assert.That(dag.ExtraVertexOrigins.Length, Is.GreaterThan(0), "new vertices");
            // The builder splits clusters above the vertex cap before the encode.
            VgMeshBuilder.SplitLargeClusters(dag, positions, false);
            Vector3[] expanded = Expanded(positions, dag);
            int[] order = VgMeshBuilder.ClusterOrder(dag);
            Assert.That(data.Clusters.Length, Is.EqualTo(dag.Clusters.Length), "clusters");
            float largestError = 0.5f * Mathf.Sqrt(3f) * data.PositionStep;
            int checkedNew = 0;
            for (int index = 0; index < data.Clusters.Length; index++)
            {
                VgCluster cluster = data.Clusters[index];
                Cluster dagCluster = dag.Clusters[order[index]];
                Assert.That(cluster.TriangleCount, Is.EqualTo(dagCluster.TriangleCount), $"cluster {index}: triangles");
                for (int triangle = 0; triangle < cluster.TriangleCount; triangle++)
                {
                    VgMeshDecoder.Triangle(data, cluster, triangle, out int a, out int b, out int c, out _);
                    for (int corner = 0; corner < 3; corner++)
                    {
                        int vertex = dag.Indices[dagCluster.IndexStart + triangle * 3 + corner];
                        int local = corner == 0 ? a : corner == 1 ? b : c;
                        Vector3 position = VgMeshDecoder.Position(data, cluster, local);
                        Assert.That(Vector3.Distance(position, expanded[vertex]),
                            Is.LessThanOrEqualTo(largestError * 1.0001f), $"cluster {index}: position");
                        if (vertex < positions.Length) continue;

                        // A new vertex takes the UV0 of its source vertex.
                        int origin = dag.ExtraVertexOrigins[vertex - positions.Length];
                        Assert.That(VgMeshDecoder.TryGetAttribute(data, cluster, index, local, VgVertexChannel.Uv0,
                            out Vector4 uv), Is.True, "UV0");
                        Assert.That(Vector2.Distance(uv, uvs[origin]), Is.LessThanOrEqualTo(1e-3f), "UV0 of the origin");
                        checkedNew++;
                    }
                }
            }
            Assert.That(checkedNew, Is.GreaterThan(0), "new vertices drawn");
        }
        #endregion

        #region Quadric
        // The quadric simplifier (ClusterSimplifierKind.Quadric, the Unreal Nanite method) on the same meshes: its moved
        // positions are new vertices, and the cuts must stay crack free.
        [Test]
        public void QuadricLeafSheetBuildsCrackFreeCuts()
        {
            MakeLeafSheet(48, out Vector3[] positions, out int[] indices);
            ClusterDag dag = BuildDag(positions, indices, null, true);
            Assert.That(dag.ExtraVertexOrigins.Length, Is.GreaterThan(0), "new vertices");
            Assert.That(dag.ExtraVertexAttributes.Length, Is.EqualTo(0), "no attributes without inputs");
            int fewest = ValidateCuts(dag, positions, indices, 0.8f, 1.1f);
            Assert.That(fewest, Is.LessThan(indices.Length / 3 / 10), "far views draw few triangles");
        }

        [Test]
        public void QuadricLeafCloudBuildsCrackFreeCuts()
        {
            MakeLeafCloud(400, 5, out Vector3[] positions, out _, out _, out int[] indices);
            ClusterDag plain = BuildDag(positions, indices, null, true);
            ValidateCuts(plain, positions, indices, 0.05f, 1.1f);
        }

        [Test]
        public void QuadricPreserveAreaBuildsCrackFreeCuts()
        {
            MakeLeafCloud(400, 5, out Vector3[] positions, out _, out _, out int[] indices);
            ClusterDag preserved = BuildDag(positions, indices, new ClusterPreserveArea(), true);
            ValidateCuts(preserved, positions, indices, 0.05f, 2f);
        }

        [Test]
        public void QuadricBuildIsDeterministic()
        {
            MakeLeafCloud(200, 11, out Vector3[] positions, out _, out _, out int[] indices);
            ClusterDag first = BuildDag(positions, indices, null, true);
            ClusterDag second = BuildDag(positions, indices, null, true);
            Assert.That(second.Indices, Is.EqualTo(first.Indices), "indices");
            Assert.That(second.ExtraVertexPositions, Is.EqualTo(first.ExtraVertexPositions), "positions");
            Assert.That(second.Clusters, Is.EqualTo(first.Clusters), "clusters");
        }

        [Test]
        public void QuadricMeshBuilderKeepsNewAttributes()
        {
            MakeLeafCloud(200, 13, out Vector3[] positions, out Vector4[] normals, out Vector4[] uvs, out int[] indices);
            ClusterDagSettings settings = ClusterDagSettings.Default;
            settings.Simplifier = ClusterSimplifierKind.Quadric;
            var vectors = new Vector3[normals.Length];
            for (int vertex = 0; vertex < normals.Length; vertex++)
            {
                vectors[vertex] = normals[vertex];
            }
            var uv = new Vector2[uvs.Length];
            for (int vertex = 0; vertex < uvs.Length; vertex++)
            {
                uv[vertex] = uvs[vertex];
            }
            ClusterDag dag = ClusterDagBuilder.Build(positions, vectors, null, indices, null, settings, null, null, null,
                null, new[] { uv });
            Assert.That(dag.ExtraVertexAttributeStride, Is.EqualTo(5), "normal and one UV channel");
            Assert.That(dag.ExtraVertexAttributes.Length, Is.EqualTo(dag.ExtraVertexOrigins.Length * 5), "values");
            for (int vertex = 0; vertex < dag.ExtraVertexOrigins.Length; vertex++)
            {
                var normal = new Vector3(dag.ExtraVertexAttributes[vertex * 5], dag.ExtraVertexAttributes[vertex * 5 + 1],
                    dag.ExtraVertexAttributes[vertex * 5 + 2]);
                Assert.That(normal.magnitude, Is.EqualTo(1f).Within(1e-3f), "unit normal");
            }
        }
        #endregion

        #region Validation
        private static ClusterDag BuildDag(Vector3[] positions, int[] indices, ClusterPreserveArea preserveArea,
            bool quadric = false)
        {
            ClusterDagSettings settings = ClusterDagSettings.Default;
            settings.Simplifier = quadric ? ClusterSimplifierKind.Quadric : ClusterSimplifierKind.Meshoptimizer;
            return ClusterDagBuilder.Build(positions, null, null, indices, null, settings, null, null, null, preserveArea);
        }

        // Checks 60 view cuts: level 0 is the source, no edge has more than two triangles, and each connected piece of a
        // cut is a disk (Euler characteristic 1, one border loop), as each source piece. A crack opens a hole (another
        // border loop). A cut has no more pieces than the source. The area stays in the given range. Returns the
        // fewest triangles of a cut.
        private static int ValidateCuts(ClusterDag dag, Vector3[] positions, int[] indices, float smallestArea,
            float largestArea)
        {
            int levelZero = 0;
            foreach (Cluster cluster in dag.Clusters)
            {
                if (cluster.Level == 0) levelZero += cluster.TriangleCount;
            }
            Assert.That(levelZero, Is.EqualTo(indices.Length / 3), "level 0 holds the source triangles");
            foreach (Cluster cluster in dag.Clusters)
            {
                Assert.That(cluster.LodError, Is.LessThanOrEqualTo(cluster.ParentError), "error is monotonic");
            }

            Vector3[] expanded = Expanded(positions, dag);
            int[] classOf = Classes(expanded);
            var source = new List<int>(indices);
            float sourceArea = Area(expanded, source);
            int sourcePieces = Components(source, classOf);
            int fewest = int.MaxValue;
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
                fewest = Mathf.Min(fewest, cut.Count / 3);
                CheckDisks(cut, classOf, $"view {view}");
                Assert.That(Components(cut, classOf), Is.LessThanOrEqualTo(sourcePieces), $"view {view}: pieces");
                float area = Area(expanded, cut);
                Assert.That(area, Is.InRange(sourceArea * smallestArea, sourceArea * largestArea), $"view {view}: area");
            }
            return fewest;
        }

        private static void CheckDisks(List<int> cut, int[] classOf, string name)
        {
            var edgeUses = new Dictionary<(int, int), int>();
            for (int corner = 0; corner < cut.Count; corner++)
            {
                (int, int) key = EdgeKey(classOf[cut[corner]], classOf[cut[NextCorner(corner)]]);
                edgeUses[key] = edgeUses.TryGetValue(key, out int uses) ? uses + 1 : 1;
            }
            var pieces = new UnionFind(classOf.Length);
            for (int corner = 0; corner < cut.Count; corner++)
            {
                pieces.Join(classOf[cut[corner]], classOf[cut[NextCorner(corner)]]);
            }
            // Per piece: classes, edges, triangles and border loops (pieces of the border edge graph).
            var vertices = new Dictionary<int, HashSet<int>>();
            var edges = new Dictionary<int, int>();
            var triangles = new Dictionary<int, int>();
            var loops = new UnionFind(classOf.Length);
            var borderClasses = new Dictionary<int, HashSet<int>>();
            for (int corner = 0; corner < cut.Count; corner++)
            {
                int piece = pieces.Root(classOf[cut[corner]]);
                if (!vertices.TryGetValue(piece, out HashSet<int> set)) vertices.Add(piece, set = new HashSet<int>());
                set.Add(classOf[cut[corner]]);
                if (corner % 3 == 0) triangles[piece] = triangles.TryGetValue(piece, out int count) ? count + 1 : 1;
            }
            foreach (KeyValuePair<(int, int), int> edge in edgeUses)
            {
                Assert.That(edge.Value, Is.LessThanOrEqualTo(2), $"{name}: edge used more than twice");
                int piece = pieces.Root(edge.Key.Item1);
                edges[piece] = edges.TryGetValue(piece, out int count) ? count + 1 : 1;
                if (edge.Value != 1) continue;

                loops.Join(edge.Key.Item1, edge.Key.Item2);
                if (!borderClasses.TryGetValue(piece, out HashSet<int> border))
                {
                    borderClasses.Add(piece, border = new HashSet<int>());
                }
                border.Add(edge.Key.Item1);
                border.Add(edge.Key.Item2);
            }
            foreach (KeyValuePair<int, HashSet<int>> piece in vertices)
            {
                int euler = piece.Value.Count - edges[piece.Key] + triangles[piece.Key];
                Assert.That(euler, Is.EqualTo(1), $"{name}: piece is a disk (Euler characteristic)");
                var loopRoots = new HashSet<int>();
                foreach (int border in borderClasses[piece.Key])
                {
                    loopRoots.Add(loops.Root(border));
                }
                Assert.That(loopRoots.Count, Is.EqualTo(1), $"{name}: one border loop (no crack); piece of " +
                    $"{triangles[piece.Key]} triangles, {piece.Value.Count} classes, {edges[piece.Key]} edges, " +
                    $"{borderClasses[piece.Key].Count} border classes");
            }
        }

        private static int Components(List<int> cut, int[] classOf)
        {
            var pieces = new UnionFind(classOf.Length);
            for (int corner = 0; corner < cut.Count; corner++)
            {
                pieces.Join(classOf[cut[corner]], classOf[cut[NextCorner(corner)]]);
            }
            var roots = new HashSet<int>();
            foreach (int vertex in cut)
            {
                roots.Add(pieces.Root(classOf[vertex]));
            }
            return roots.Count;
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

        // A uniform cut: the clusters whose own error is within the error and whose parent error is not.
        private static List<int> UniformCut(ClusterDag dag, float error)
        {
            var cut = new List<int>();
            foreach (Cluster cluster in dag.Clusters)
            {
                if (cluster.LodError > error || cluster.ParentError <= error) continue;

                for (int index = cluster.IndexStart; index < cluster.IndexStart + cluster.TriangleCount * 3; index++)
                {
                    cut.Add(dag.Indices[index]);
                }
            }
            return cut;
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

        private static Vector3[] Expanded(Vector3[] positions, ClusterDag dag)
        {
            var expanded = new Vector3[positions.Length + dag.ExtraVertexPositions.Length];
            positions.CopyTo(expanded, 0);
            dag.ExtraVertexPositions.CopyTo(expanded, positions.Length);
            return expanded;
        }

        private static int[] Classes(Vector3[] positions)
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
            return classOf;
        }

        private static bool UsesNewVertices(ClusterDag dag, int cluster, int sourceVertices)
        {
            Cluster item = dag.Clusters[cluster];
            for (int index = item.IndexStart; index < item.IndexStart + item.TriangleCount * 3; index++)
            {
                if (dag.Indices[index] >= sourceVertices) return true;
            }
            return false;
        }

        private static float ClusterArea(ClusterDag dag, Vector3[] positions, int cluster)
        {
            Cluster item = dag.Clusters[cluster];
            var triangles = new List<int>();
            for (int index = item.IndexStart; index < item.IndexStart + item.TriangleCount * 3; index++)
            {
                triangles.Add(dag.Indices[index]);
            }
            return Area(positions, triangles);
        }

        private static float Area(Vector3[] positions, List<int> triangles)
        {
            double area = 0.0;
            for (int corner = 0; corner + 2 < triangles.Count; corner += 3)
            {
                Vector3 a = positions[triangles[corner]];
                area += 0.5 * Vector3.Cross(positions[triangles[corner + 1]] - a, positions[triangles[corner + 2]] - a)
                    .magnitude;
            }
            return (float)area;
        }

        private static (int, int) EdgeKey(int a, int b)
        {
            return a < b ? (a, b) : (b, a);
        }

        private static int NextCorner(int corner)
        {
            return corner - corner % 3 + (corner + 1) % 3;
        }

        private sealed class UnionFind
        {
            private readonly int[] _parent;

            public UnionFind(int count)
            {
                _parent = new int[count];
                for (int index = 0; index < count; index++)
                {
                    _parent[index] = index;
                }
            }

            public int Root(int value)
            {
                while (_parent[value] != value)
                {
                    _parent[value] = _parent[_parent[value]];
                    value = _parent[value];
                }
                return value;
            }

            public void Join(int a, int b)
            {
                int rootA = Root(a);
                int rootB = Root(b);
                if (rootA != rootB) _parent[System.Math.Max(rootA, rootB)] = System.Math.Min(rootA, rootB);
            }
        }
        #endregion

        #region Meshes
        // One curved open sheet of n x n quads, 1 m wide: a large leaf.
        private static void MakeLeafSheet(int n, out Vector3[] positions, out int[] indices)
        {
            positions = new Vector3[(n + 1) * (n + 1)];
            for (int z = 0; z <= n; z++)
            {
                for (int x = 0; x <= n; x++)
                {
                    float u = (float)x / n;
                    float v = (float)z / n;
                    positions[z * (n + 1) + x] = new Vector3(u, 0.12f * Mathf.Sin(u * Mathf.PI) + 0.08f * v * v, v);
                }
            }
            var triangles = new List<int>();
            for (int z = 0; z < n; z++)
            {
                for (int x = 0; x < n; x++)
                {
                    int corner = z * (n + 1) + x;
                    triangles.AddRange(new[] { corner, corner + n + 1, corner + 1, corner + 1, corner + n + 1,
                        corner + n + 2 });
                }
            }
            indices = triangles.ToArray();
        }

        // Small curved leaves (6 x 3 quads, about 0.2 m long, pointed ends) at random positions and orientations in a
        // 2.5 m sphere. Each leaf is one piece with its own vertices.
        private static void MakeLeafCloud(int count, int seed, out Vector3[] positions, out Vector4[] normals,
            out Vector4[] uvs, out int[] indices)
        {
            const int Columns = 6;
            const int Rows = 3;
            var random = new System.Random(seed);
            var points = new List<Vector3>();
            var pointNormals = new List<Vector4>();
            var pointUvs = new List<Vector4>();
            var triangles = new List<int>();
            for (int leaf = 0; leaf < count; leaf++)
            {
                Vector3 center;
                do
                {
                    center = new Vector3(Next(random), Next(random), Next(random)) * 2.5f;
                }
                while (center.sqrMagnitude > 6.25f);
                Quaternion rotation = Quaternion.Euler(Next(random) * 180f, Next(random) * 180f, Next(random) * 180f);
                float length = 0.15f + 0.1f * (float)random.NextDouble();
                int first = points.Count;
                for (int row = 0; row <= Rows; row++)
                {
                    for (int column = 0; column <= Columns; column++)
                    {
                        float u = (float)column / Columns * 2f - 1f;
                        float v = (float)row / Rows * 2f - 1f;
                        // The width narrows to the tips. The tip columns keep a little width (no degenerate triangles).
                        float width = 0.4f * Mathf.Sqrt(Mathf.Max(0.05f, 1f - u * u));
                        var local = new Vector3(u * 0.5f, 0.15f * u * u + 0.05f * v * v, v * 0.5f * width) * length;
                        points.Add(center + rotation * local);
                        pointNormals.Add(rotation * Vector3.up);
                        pointUvs.Add(new Vector4((u + 1f) * 0.5f, (v + 1f) * 0.5f, 0f, 0f));
                    }
                }
                for (int row = 0; row < Rows; row++)
                {
                    for (int column = 0; column < Columns; column++)
                    {
                        int corner = first + row * (Columns + 1) + column;
                        triangles.AddRange(new[] { corner, corner + Columns + 1, corner + 1, corner + 1,
                            corner + Columns + 1, corner + Columns + 2 });
                    }
                }
            }
            positions = points.ToArray();
            normals = pointNormals.ToArray();
            uvs = pointUvs.ToArray();
            indices = triangles.ToArray();
        }

        private static float Next(System.Random random)
        {
            return (float)random.NextDouble() * 2f - 1f;
        }
        #endregion
    }
}
