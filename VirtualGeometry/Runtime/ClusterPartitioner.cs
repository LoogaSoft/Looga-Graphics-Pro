using System;
using System.Collections.Generic;
using Unity.Burst;
using Unity.Collections;
using Unity.Collections.LowLevel.Unsafe;
using Unity.Jobs;
using Unity.Mathematics;

namespace LoogaSoft.VirtualGeometry
{
    /// <summary>
    /// Splits triangles into clusters and clusters into groups. Both grow regions over shared class edges, so clusters
    /// and groups are compact and connected where the surface is. Seeds follow a Morton order of the centroids.
    /// </summary>
    /// <remarks>
    /// Burst code: the methods use unsafe lists with the persistent allocator and dispose them. Ties sort by item
    /// number, so the result is the same for each run.
    /// </remarks>
    internal static class ClusterPartitioner
    {
        // One class edge of one item (a triangle or a cluster). Sorted by key, then item, then slot.
        private struct EdgeEntry : IComparable<EdgeEntry>
        {
            public long Key;
            public int Item;
            public int Slot;

            public int CompareTo(EdgeEntry other)
            {
                if (Key != other.Key) return Key < other.Key ? -1 : 1;
                if (Item != other.Item) return Item < other.Item ? -1 : 1;
                return Slot.CompareTo(other.Slot);
            }
        }

        // One shared edge of a graph item: Key = item << 32 | neighbor. Order = the place of the neighbor in the item's
        // row: the edge slot (0 to 2) of the item for triangles, as Unreal Nanite (ClusterDAG and FCluster::Split add the
        // adjacency of each triangle edge k = 0 to 2 in turn); 0 for clusters (the neighbor number order).
        private struct GraphPair : IComparable<GraphPair>
        {
            public long Key;
            public int Order;

            public int CompareTo(GraphPair other)
            {
                if (Key != other.Key) return Key < other.Key ? -1 : 1;
                return Order.CompareTo(other.Order);
            }
        }

        private struct OrderEntry : IComparable<OrderEntry>
        {
            public ulong Key;
            public int Item;

            public int CompareTo(OrderEntry other)
            {
                if (Key != other.Key) return Key < other.Key ? -1 : 1;
                return Item.CompareTo(other.Item);
            }
        }

        #region Clusters
        /// <summary>Splits triangles into clusters of at most the given triangle count.</summary>
        /// <param name="indices">Source vertex indices, three for each triangle.</param>
        /// <param name="weld">The position classes.</param>
        /// <param name="maxTriangles">Most triangles in one cluster.</param>
        /// <param name="clusterTriangles">Receives the triangle numbers in cluster order.</param>
        /// <param name="clusterStart">Receives the first entry of each cluster, and the total count at the end.</param>
        public static void Clusters(in UnsafeList<int> indices, in ClusterWeldView weld, int maxTriangles,
            ref UnsafeList<int> clusterTriangles, ref UnsafeList<int> clusterStart)
        {
            int triangleCount = indices.Length / 3;
            var centroids = new UnsafeList<float3>(triangleCount, Allocator.Persistent);
            for (int triangle = 0; triangle < triangleCount; triangle++)
            {
                centroids.Add(weld.Centroid(indices, triangle));
            }

            // Edge runs: the triangles on the edge of each triangle slot (3 for each triangle), in triangle order.
            var entries = new UnsafeList<EdgeEntry>(triangleCount * 3, Allocator.Persistent);
            for (int triangle = 0; triangle < triangleCount; triangle++)
            {
                for (int edge = 0; edge < 3; edge++)
                {
                    entries.Add(new EdgeEntry { Key = TriangleEdge(indices, weld, triangle, edge), Item = triangle,
                        Slot = triangle * 3 + edge });
                }
            }
            entries.Sort();
            var runs = new UnsafeList<int2>(triangleCount * 3, Allocator.Persistent);
            runs.Resize(triangleCount * 3);
            for (int start = 0; start < entries.Length;)
            {
                int end = start + 1;
                while (end < entries.Length && entries[end].Key == entries[start].Key) end++;
                for (int entry = start; entry < end; entry++)
                {
                    runs[entries[entry].Slot] = new int2(start, end - start);
                }
                start = end;
            }

            var order = MortonOrder(centroids);
            var assigned = new UnsafeList<bool>(triangleCount, Allocator.Persistent);
            var inFrontier = new UnsafeList<bool>(triangleCount, Allocator.Persistent);
            assigned.Resize(triangleCount, NativeArrayOptions.ClearMemory);
            inFrontier.Resize(triangleCount, NativeArrayOptions.ClearMemory);
            var clusters = new UnsafeList<UnsafeList<int>>(triangleCount / math.max(1, maxTriangles) + 8,
                Allocator.Persistent);
            var frontier = new UnsafeList<int>(256, Allocator.Persistent);
            int seedCursor = 0;
            while (true)
            {
                while (seedCursor < order.Length && assigned[order[seedCursor]]) seedCursor++;
                if (seedCursor >= order.Length) break;

                var cluster = new UnsafeList<int>(maxTriangles, Allocator.Persistent);
                float3 sum = float3.zero;
                frontier.Clear();
                frontier.Add(order[seedCursor]);
                inFrontier[order[seedCursor]] = true;
                while (cluster.Length < maxTriangles)
                {
                    // A connected region that ends early (a small separate piece) continues with the next unassigned
                    // triangle in Morton order when that triangle is near. Small pieces then share clusters.
                    if (frontier.Length == 0 && !AddNearSeed(order, ref seedCursor, assigned, inFrontier, ref frontier,
                        centroids, cluster, sum)) break;

                    // The frontier triangle nearest to the cluster centroid keeps the cluster compact.
                    float3 center = cluster.Length == 0 ? centroids[frontier[0]] : sum / cluster.Length;
                    int best = 0;
                    float bestDistance = float.MaxValue;
                    for (int index = 0; index < frontier.Length; index++)
                    {
                        float distance = math.lengthsq(centroids[frontier[index]] - center);
                        if (distance < bestDistance)
                        {
                            bestDistance = distance;
                            best = index;
                        }
                    }
                    int triangle = frontier[best];
                    frontier[best] = frontier[frontier.Length - 1];
                    frontier.Length--;
                    inFrontier[triangle] = false;
                    assigned[triangle] = true;
                    cluster.Add(triangle);
                    sum += centroids[triangle];
                    for (int edge = 0; edge < 3; edge++)
                    {
                        int2 run = runs[triangle * 3 + edge];
                        for (int entry = run.x; entry < run.x + run.y; entry++)
                        {
                            int neighbor = entries[entry].Item;
                            if (assigned[neighbor] || inFrontier[neighbor]) continue;

                            inFrontier[neighbor] = true;
                            frontier.Add(neighbor);
                        }
                    }
                }
                for (int index = 0; index < frontier.Length; index++)
                {
                    inFrontier[frontier[index]] = false;
                }
                clusters.Add(cluster);
            }
            MergeSmallClusters(ref clusters, entries, runs, maxTriangles, triangleCount);

            clusterTriangles.Clear();
            clusterStart.Clear();
            for (int cluster = 0; cluster < clusters.Length; cluster++)
            {
                if (clusters[cluster].Length == 0) continue;

                clusterStart.Add(clusterTriangles.Length);
                clusterTriangles.AddRange(clusters[cluster]);
            }
            clusterStart.Add(clusterTriangles.Length);

            DisposeAll(ref clusters);
            frontier.Dispose();
            inFrontier.Dispose();
            assigned.Dispose();
            order.Dispose();
            runs.Dispose();
            entries.Dispose();
            centroids.Dispose();
        }

        // Adds the next unassigned triangle in Morton order to the frontier when it is within three cluster radii of the
        // cluster center (or the cluster is still small).
        private static bool AddNearSeed(in UnsafeList<int> order, ref int seedCursor, in UnsafeList<bool> assigned,
            UnsafeList<bool> inFrontier, ref UnsafeList<int> frontier, in UnsafeList<float3> centroids,
            in UnsafeList<int> cluster, float3 sum)
        {
            while (seedCursor < order.Length && assigned[order[seedCursor]]) seedCursor++;
            if (seedCursor >= order.Length) return false;

            int candidate = order[seedCursor];
            float3 center = sum / cluster.Length;
            float radius = 0f;
            for (int index = 0; index < cluster.Length; index++)
            {
                radius = math.max(radius, math.lengthsq(centroids[cluster[index]] - center));
            }
            float limit = 9f * math.max(radius, 1e-8f);
            if (math.lengthsq(centroids[candidate] - center) > limit && cluster.Length >= 16) return false;

            inFrontier[candidate] = true;
            frontier.Add(candidate);
            return true;
        }

        // Region growth leaves small remnants between full clusters. A remnant joins the neighbor cluster with the
        // most shared edges that still has room, so fewer tiny clusters stay unsimplified.
        private static void MergeSmallClusters(ref UnsafeList<UnsafeList<int>> clusters, in UnsafeList<EdgeEntry> entries,
            in UnsafeList<int2> runs, int maxTriangles, int triangleCount)
        {
            var clusterOf = new UnsafeList<int>(triangleCount, Allocator.Persistent);
            clusterOf.Resize(triangleCount);
            for (int cluster = 0; cluster < clusters.Length; cluster++)
            {
                UnsafeList<int> members = clusters[cluster];
                for (int index = 0; index < members.Length; index++)
                {
                    clusterOf[members[index]] = cluster;
                }
            }
            var weights = new UnsafeList<int2>(16, Allocator.Persistent);
            for (int cluster = 0; cluster < clusters.Length; cluster++)
            {
                if (clusters[cluster].Length == 0 || clusters[cluster].Length >= maxTriangles / 4) continue;

                weights.Clear();
                UnsafeList<int> members = clusters[cluster];
                for (int index = 0; index < members.Length; index++)
                {
                    for (int edge = 0; edge < 3; edge++)
                    {
                        int2 run = runs[members[index] * 3 + edge];
                        for (int entry = run.x; entry < run.x + run.y; entry++)
                        {
                            int other = clusterOf[entries[entry].Item];
                            if (other == cluster) continue;

                            AddWeight(ref weights, other, 1);
                        }
                    }
                }
                int best = -1;
                int bestWeight = 0;
                for (int index = 0; index < weights.Length; index++)
                {
                    int2 pair = weights[index];
                    if (clusters[pair.x].Length + clusters[cluster].Length > maxTriangles || pair.y <= bestWeight) continue;

                    best = pair.x;
                    bestWeight = pair.y;
                }
                if (best < 0) continue;

                ref UnsafeList<int> target = ref clusters.ElementAt(best);
                for (int index = 0; index < members.Length; index++)
                {
                    target.Add(members[index]);
                    clusterOf[members[index]] = best;
                }
                clusters.ElementAt(cluster).Clear();
            }
            weights.Dispose();
            clusterOf.Dispose();
        }
        #endregion

        #region Strict Clusters
        // Edge weights of the strict partition (as Unreal Nanite FCluster::Split): a shared edge 4 x 65, a locality
        // link between separate pieces 1.
        private const int SharedEdgeWeight = 4 * 65;
        private const int LocalityWeight = 1;

        /// <summary>
        /// Splits triangles into balanced clusters by recursive bisection of the triangle graph (shared class edges, and
        /// locality links between separate pieces), as Unreal Nanite splits a simplified group (FGraphPartitioner
        /// PartitionStrict): each cut aims at whole parts of (maxTriangles - 2) triangles and keeps the cut edges few.
        /// Each cluster has at most maxTriangles triangles.
        /// </summary>
        /// <param name="indices">Source vertex indices, three for each triangle.</param>
        /// <param name="materials">The material of each triangle: locality links join only triangles of one material
        /// (FGraphPartitioner::BuildLocalityLinks with the material indices).</param>
        /// <param name="weld">The position classes.</param>
        /// <param name="maxTriangles">Most triangles in one cluster.</param>
        /// <param name="clusterTriangles">Receives the triangle numbers in cluster order.</param>
        /// <param name="clusterStart">Receives the first entry of each cluster, and the total count at the end.</param>
        public static void StrictClusters(in UnsafeList<int> indices, in UnsafeList<int> materials,
            in ClusterWeldView weld, int maxTriangles, ref UnsafeList<int> clusterTriangles,
            ref UnsafeList<int> clusterStart)
        {
            var graph = PartitionGraph.Triangles(indices, materials, weld, indices.Length / 3);
            // Nanite: minimum size maxTriangles - 4, target size the middle of the range.
            PartitionStrict(graph, math.max(1, maxTriangles - 4), maxTriangles, ref clusterTriangles, ref clusterStart);
            graph.Dispose();
        }

        /// <summary>
        /// Groups clusters by recursive bisection of the cluster graph, as Unreal Nanite (FClusterDAG::GroupTriangleClusters,
        /// FGraphPartitioner::PartitionStrict): groups of at most maxGroup clusters, cuts aim at (minGroup + maxGroup) / 2.
        /// A link weighs shared edges x 16 + 4, or x 12 + 4 between clusters of one generating group (siblings), so the
        /// group borders move between levels. Separate pieces get locality links.
        /// </summary>
        /// <param name="indices">Source vertex indices of all clusters.</param>
        /// <param name="clusterIndexStart">The first entry of each cluster in the indices.</param>
        /// <param name="clusterTriangleCount">The triangle count of each cluster.</param>
        /// <param name="weld">The position classes.</param>
        /// <param name="generatingGroup">The generating group of each cluster (equal for siblings), or -1.</param>
        /// <param name="minGroup">The smallest group size of the cut target.</param>
        /// <param name="maxGroup">Most clusters in one group.</param>
        /// <param name="groupMembers">Receives the cluster numbers in group order.</param>
        /// <param name="groupStart">Receives the first entry of each group, and the total count at the end.</param>
        public static void StrictGroups(in NativeArray<int> indices, in NativeArray<int> clusterIndexStart,
            in NativeArray<int> clusterTriangleCount, in ClusterWeldView weld, in NativeArray<int> generatingGroup,
            int minGroup, int maxGroup, ref UnsafeList<int> groupMembers, ref UnsafeList<int> groupStart)
        {
            var graph = PartitionGraph.Clusters(indices, clusterIndexStart, clusterTriangleCount, weld, generatingGroup);
            PartitionStrict(graph, minGroup, maxGroup, ref groupMembers, ref groupStart);
            graph.Dispose();
        }

        // Recursive bisection of the graph items into parts of at most maxSize items, as Unreal Nanite
        // (FGraphPartitioner::PartitionStrict and BisectGraph): PartitionMetis.
        private static void PartitionStrict(in PartitionGraph graph, int minSize, int maxSize,
            ref UnsafeList<int> members, ref UnsafeList<int> starts)
        {
            PartitionMetis(graph, minSize, maxSize, ref members, ref starts);
        }

        // The item graph of a strict partition (triangles or clusters): compressed rows of (neighbor, weight) and the
        // item centroids.
        private struct PartitionGraph : IDisposable
        {
            public UnsafeList<int> Start;
            public UnsafeList<int2> Links;
            public UnsafeList<float3> Centroids;
            // The items in the Morton order of FGraphPartitioner::BuildLocalityLinks: the node order of the METIS graph.
            public UnsafeList<int> Order;

            public static PartitionGraph Triangles(in UnsafeList<int> indices, in UnsafeList<int> materials,
                in ClusterWeldView weld, int count)
            {
                var centroids = new UnsafeList<float3>(count + 1, Allocator.Persistent);
                float3 low = float.MaxValue, high = float.MinValue;
                for (int triangle = 0; triangle < count; triangle++)
                {
                    centroids.Add(weld.Centroid(indices, triangle));
                    for (int corner = 0; corner < 3; corner++)
                    {
                        low = math.min(low, weld.Position(indices[triangle * 3 + corner]));
                        high = math.max(high, weld.Position(indices[triangle * 3 + corner]));
                    }
                }
                var entries = new UnsafeList<EdgeEntry>(count * 3 + 1, Allocator.Persistent);
                for (int triangle = 0; triangle < count; triangle++)
                {
                    for (int edge = 0; edge < 3; edge++)
                    {
                        entries.Add(new EdgeEntry { Key = TriangleEdge(indices, weld, triangle, edge), Item = triangle,
                            Slot = edge });
                    }
                }
                entries.Sort();
                // Pairs of both directions, one for each shared edge, in the edge slot order of the first item.
                var pairs = new UnsafeList<GraphPair>(count * 6 + 1, Allocator.Persistent);
                for (int start = 0; start < entries.Length;)
                {
                    int end = start + 1;
                    while (end < entries.Length && entries[end].Key == entries[start].Key) end++;
                    for (int a = start; a < end; a++)
                    {
                        for (int b = start; b < end; b++)
                        {
                            if (entries[a].Item != entries[b].Item)
                            {
                                pairs.Add(new GraphPair
                                {
                                    Key = (long)entries[a].Item << 32 | (uint)entries[b].Item,
                                    Order = entries[a].Slot
                                });
                            }
                        }
                    }
                    start = end;
                }
                entries.Dispose();
                var empty = new NativeArray<int>(0, Allocator.Temp);
                PartitionGraph graph = Build(centroids, ref pairs, SharedEdgeWeight, SharedEdgeWeight, 0, empty, materials,
                    low, high);
                empty.Dispose();
                return graph;
            }

            // As Unreal Nanite: the locality centres are the box centres of the clusters (UE GroupTriangleClusters
            // GetCenter), and an edge links two clusters only when they use it in opposite directions (UE
            // FindAdjacentClusters).
            public static PartitionGraph Clusters(in NativeArray<int> indices, in NativeArray<int> clusterIndexStart,
                in NativeArray<int> clusterTriangleCount, in ClusterWeldView weld, in NativeArray<int> generatingGroup)
            {
                int count = clusterIndexStart.Length;
                var centroids = new UnsafeList<float3>(count + 1, Allocator.Persistent);
                var entries = new UnsafeList<EdgeEntry>(count * 64 + 1, Allocator.Persistent);
                float3 allLow = float.MaxValue, allHigh = float.MinValue;
                for (int cluster = 0; cluster < count; cluster++)
                {
                    int start = clusterIndexStart[cluster];
                    int triangles = clusterTriangleCount[cluster];
                    float3 low = float.MaxValue, high = float.MinValue;
                    for (int triangle = 0; triangle < triangles; triangle++)
                    {
                        int corner = start + triangle * 3;
                        for (int edge = 0; edge < 3; edge++)
                        {
                            int from = weld.ClassOf[indices[corner + edge]];
                            int to = weld.ClassOf[indices[corner + (edge + 1) % 3]];
                            low = math.min(low, weld.Position(indices[corner + edge]));
                            high = math.max(high, weld.Position(indices[corner + edge]));
                            entries.Add(new EdgeEntry
                            {
                                Key = ClusterWeld.EdgeKey(from, to),
                                Item = cluster,
                                Slot = from > to ? 1 : 0
                            });
                        }
                    }
                    centroids.Add(triangles > 0 ? 0.5f * (low + high) : float3.zero);
                    allLow = math.min(allLow, low);
                    allHigh = math.max(allHigh, high);
                }
                entries.Sort();
                // Pairs of both directions, one for each distinct edge that two clusters share.
                var pairs = new UnsafeList<GraphPair>(count * 16 + 1, Allocator.Persistent);
                var onEdge = new UnsafeList<int>(8, Allocator.Persistent);
                for (int start = 0; start < entries.Length;)
                {
                    int end = start + 1;
                    while (end < entries.Length && entries[end].Key == entries[start].Key) end++;
                    onEdge.Clear();
                    for (int entry = start; entry < end; entry++)
                    {
                        // Cluster and direction.
                        int item = entries[entry].Item * 2 + entries[entry].Slot;
                        if (onEdge.Length == 0 || onEdge[onEdge.Length - 1] != item) onEdge.Add(item);
                    }
                    for (int a = 0; a < onEdge.Length; a++)
                    {
                        for (int b = 0; b < onEdge.Length; b++)
                        {
                            int first = onEdge[a] >> 1, second = onEdge[b] >> 1;
                            if (first == second) continue;
                            if ((onEdge[a] & 1) == (onEdge[b] & 1)) continue;
                            pairs.Add(new GraphPair { Key = (long)first << 32 | (uint)second });
                        }
                    }
                    start = end;
                }
                onEdge.Dispose();
                entries.Dispose();
                // FClusterDAG::GroupTriangleClusters: shared edges x 16 + 4, siblings x 12 + 4. No material rule for
                // the locality links of clusters (as Nanite).
                var noMaterials = new UnsafeList<int>(0, Allocator.Temp);
                PartitionGraph graph = Build(centroids, ref pairs, 16, 12, 4, generatingGroup, noMaterials, allLow,
                    allHigh);
                noMaterials.Dispose();
                return graph;
            }

            // Rows from the pairs (one entry for each shared edge) and locality links between separate pieces (items
            // next to each other in Morton order; only items of one material when materials is not empty). A row lists
            // its neighbors by their first pair order, then by number; the locality links come last (as
            // FGraphPartitioner::AddLocalityLinks after the adjacency). Takes the centroids and disposes the pairs.
            private static PartitionGraph Build(UnsafeList<float3> centroids, ref UnsafeList<GraphPair> pairs,
                int edgeWeight, int siblingWeight, int linkWeight, in NativeArray<int> siblings,
                in UnsafeList<int> materials, float3 boundsMin, float3 boundsMax)
            {
                int count = centroids.Length;
                pairs.Sort();
                var parent = new UnsafeList<int>(count + 1, Allocator.Persistent);
                for (int item = 0; item < count; item++)
                {
                    parent.Add(item);
                }
                for (int index = 0; index < pairs.Length; index++)
                {
                    Join(ref parent, (int)(pairs[index].Key >> 32), (int)(pairs[index].Key & 0xffffffff));
                }
                var order = BoundsMortonOrder(centroids, boundsMin, boundsMax);
                var localityLinks = LocalityLinks(centroids, materials, ref parent, order);

                var graph = new PartitionGraph
                {
                    Centroids = centroids,
                    Order = order,
                    Start = new UnsafeList<int>(count + 2, Allocator.Persistent),
                    Links = new UnsafeList<int2>(pairs.Length + localityLinks.Length + 1, Allocator.Persistent)
                };
                int pairCursor = 0;
                int localityCursor = 0;
                var rowOrder = new UnsafeList<int>(16, Allocator.Persistent);
                for (int item = 0; item < count; item++)
                {
                    int rowStart = graph.Links.Length;
                    graph.Start.Add(rowStart);
                    rowOrder.Clear();
                    while (pairCursor < pairs.Length && (int)(pairs[pairCursor].Key >> 32) == item)
                    {
                        long key = pairs[pairCursor].Key;
                        // The pairs of one neighbor are sorted by order: the first one places the neighbor.
                        int place = pairs[pairCursor].Order;
                        int shared = 0;
                        while (pairCursor < pairs.Length && pairs[pairCursor].Key == key)
                        {
                            shared++;
                            pairCursor++;
                        }
                        int other = (int)(key & 0xffffffff);
                        bool sibling = siblings.Length > 0 && siblings[item] >= 0 && siblings[item] == siblings[other];
                        var link = new int2(other, shared * (sibling ? siblingWeight : edgeWeight) + linkWeight);
                        // Insert by (place, neighbor); the neighbors arrive in number order. Rows are short.
                        int slot = rowOrder.Length;
                        graph.Links.Add(link);
                        rowOrder.Add(place);
                        while (slot > 0 && rowOrder[slot - 1] > place)
                        {
                            graph.Links[rowStart + slot] = graph.Links[rowStart + slot - 1];
                            rowOrder[slot] = rowOrder[slot - 1];
                            slot--;
                        }
                        graph.Links[rowStart + slot] = link;
                        rowOrder[slot] = place;
                    }
                    while (localityCursor < localityLinks.Length && (int)(localityLinks[localityCursor] >> 32) == item)
                    {
                        graph.Links.Add(new int2((int)(localityLinks[localityCursor] & 0xffffffff), LocalityWeight));
                        localityCursor++;
                    }
                }
                graph.Start.Add(graph.Links.Length);
                rowOrder.Dispose();
                localityLinks.Dispose();
                parent.Dispose();
                pairs.Dispose();
                return graph;
            }

            public void Dispose()
            {
                Start.Dispose();
                Links.Dispose();
                Centroids.Dispose();
                Order.Dispose();
            }
        }

        // Locality links (as FGraphPartitioner::BuildLocalityLinks): in Morton order, an item of a small piece (a run of
        // fewer than 128 items of one piece) looks up to 16 steps each way, past runs of its own piece, and links to the
        // 5 nearest items of other pieces, both ways. With materials (one for each item, or empty), an item of another
        // material is skipped as a run of the own piece is. The order: the items in Morton order (BoundsMortonOrder).
        // Sorted pairs, each once.
        private static UnsafeList<long> LocalityLinks(in UnsafeList<float3> centroids, in UnsafeList<int> materials,
            ref UnsafeList<int> parent, in UnsafeList<int> order)
        {
            bool byMaterial = materials.Length == centroids.Length;
            const int SmallRun = 128;
            const int Steps = 16;
            const int MaximumLinks = 5;
            int count = centroids.Length;
            var root = new UnsafeList<int>(count + 1, Allocator.Persistent);
            for (int index = 0; index < count; index++)
            {
                root.Add(Root(ref parent, order[index]));
            }
            // The run of equal pieces around each sorted position: begin and end (exclusive).
            var runs = new UnsafeList<int2>(count + 1, Allocator.Persistent);
            runs.Resize(count);
            for (int begin = 0; begin < count;)
            {
                int end = begin + 1;
                while (end < count && root[end] == root[begin]) end++;
                for (int index = begin; index < end; index++)
                {
                    runs[index] = new int2(begin, end);
                }
                begin = end;
            }
            var links = new UnsafeList<long>(count * 2 + 1, Allocator.Persistent);
            var closest = new FixedList64Bytes<int>();
            var distances = new FixedList64Bytes<float>();
            for (int index = 0; index < count; index++)
            {
                if (runs[index].y - runs[index].x >= SmallRun) continue;

                int item = order[index];
                float3 center = centroids[item];
                closest.Clear();
                distances.Clear();
                for (int direction = 0; direction < 2; direction++)
                {
                    int step = direction == 0 ? -1 : 1;
                    int adjacent = index;
                    for (int iteration = 0; iteration < Steps; iteration++)
                    {
                        if (adjacent + step < 0 || adjacent + step >= count) break;

                        adjacent += step;
                        int other = order[adjacent];
                        if (root[adjacent] == root[index] || (byMaterial && materials[other] != materials[item]))
                        {
                            // Skip past this run (the own piece, or a piece of another material).
                            adjacent = step > 0 ? runs[adjacent].y - 1 : runs[adjacent].x;
                            continue;
                        }
                        float distance = math.distancesq(center, centroids[other]);
                        // Insert into the sorted short list of the nearest items.
                        int slot = distances.Length;
                        while (slot > 0 && distances[slot - 1] > distance) slot--;
                        if (slot >= MaximumLinks) continue;

                        if (distances.Length < MaximumLinks)
                        {
                            distances.Add(0f);
                            closest.Add(0);
                        }
                        for (int move = distances.Length - 1; move > slot; move--)
                        {
                            distances[move] = distances[move - 1];
                            closest[move] = closest[move - 1];
                        }
                        distances[slot] = distance;
                        closest[slot] = other;
                    }
                }
                for (int link = 0; link < closest.Length; link++)
                {
                    links.Add((long)item << 32 | (uint)closest[link]);
                    links.Add((long)closest[link] << 32 | (uint)item);
                }
            }
            // Each pair once: sorted, then the repeats removed. A hash set of the pairs was slow: the hash of a long is
            // its high half XOR its low half, so the pairs of nearby items fall into the same few buckets.
            links.Sort();
            int kept = 0;
            for (int index = 0; index < links.Length; index++)
            {
                if (kept > 0 && links[kept - 1] == links[index]) continue;

                links[kept++] = links[index];
            }
            links.Resize(kept);
            runs.Dispose();
            root.Dispose();
            return links;
        }

        // The strict partition of Unreal Nanite (FGraphPartitioner::PartitionStrict and BisectGraph, method only): the graph
        // in Morton order (PartitionGraph.Order) is bisected with METIS (METIS_PartGraphRecursive into two parts) until
        // each part has at most maxSize items. For n = max(2, round(items / target)) target parts of target = (minSize +
        // maxSize) / 2 items, the part weights are floor(n / 2) / n and the rest; UFACTOR is 200 (each side up to 1.2 x its
        // weight) when n >= 128 or maxSize / minSize > 1, else 1; the other options are the METIS defaults. Each
        // bisection divides the range in place: items of the first side stay in place, items of the second side swap
        // with first-side items from the back. When both sides fit maxSize they become parts; else both sides are
        // bisected again, the first side first.
        private static unsafe void PartitionMetis(in PartitionGraph graph, int minSize, int maxSize,
            ref UnsafeList<int> members, ref UnsafeList<int> starts)
        {
            int count = graph.Centroids.Length;
            members.Clear();
            starts.Clear();
            var indexes = new UnsafeList<int>(count + 1, Allocator.Persistent);
            var sortedTo = new UnsafeList<int>(count + 1, Allocator.Persistent);
            sortedTo.Resize(count, NativeArrayOptions.ClearMemory);
            for (int position = 0; position < count; position++)
            {
                indexes.Add(graph.Order[position]);
                sortedTo[graph.Order[position]] = position;
            }
            // The root graph: rows in Morton order, links to Morton positions.
            var root = new MetisGraph(0, count, graph.Links.Length);
            for (int position = 0; position < count; position++)
            {
                root.Start.Add(root.Adjacency.Length);
                int item = indexes[position];
                for (int link = graph.Start[item]; link < graph.Start[item + 1]; link++)
                {
                    root.Adjacency.Add(sortedTo[graph.Links[link].x]);
                    root.Weights.Add(graph.Links[link].y);
                }
            }
            root.Start.Add(root.Adjacency.Length);
            var parts = new UnsafeList<int>(count + 1, Allocator.Persistent);
            parts.Resize(count, NativeArrayOptions.ClearMemory);
            var swappedWith = new UnsafeList<int>(count + 1, Allocator.Persistent);
            swappedWith.Resize(count, NativeArrayOptions.ClearMemory);
            var ranges = new UnsafeList<int2>(count / math.max(1, minSize) + 4, Allocator.Persistent);
            var stack = new UnsafeList<MetisGraph>(64, Allocator.Persistent);
            stack.Add(root);
            int target = math.max(1, (minSize + maxSize) / 2);
            int* options = stackalloc int[ClusterMetis.OptionCount];
            float* partWeights = stackalloc float[2];
            while (stack.Length > 0)
            {
                MetisGraph current = stack[stack.Length - 1];
                stack.RemoveAt(stack.Length - 1);
                if (current.Count <= maxSize)
                {
                    if (current.Count > 0) ranges.Add(new int2(current.Offset, current.Count));
                    current.Dispose();
                    continue;
                }
                int targetParts = math.max(2, (current.Count + target / 2) / target);
                partWeights[0] = (float)(targetParts / 2) / targetParts;
                partWeights[1] = 1f - partWeights[0];
                ClusterMetis.METIS_SetDefaultOptions(options);
                bool loose = targetParts >= LooseParts || maxSize / math.max(1, minSize) > 1;
                options[ClusterMetis.UfactorOption] = loose ? 200 : 1;
                if (s_MetisSeed.Data != 0) options[ClusterMetis.SeedOption] = s_MetisSeed.Data;
                int vertexCount = current.Count, constraintCount = 1, partCount = 2, edgeCut = 0;
                int result = ClusterMetis.METIS_PartGraphRecursive(&vertexCount, &constraintCount, current.Start.Ptr,
                    current.Adjacency.Ptr, null, null, current.Weights.Ptr, &partCount, partWeights, null, options,
                    &edgeCut, parts.Ptr + current.Offset);
                int sideOne = 0;
                for (int position = current.Offset; position < current.Offset + current.Count; position++)
                {
                    sideOne += parts[position] == 1 ? 1 : 0;
                }
                // A failed call or an empty side: halves in Morton order.
                if (result != ClusterMetis.Ok || sideOne == 0 || sideOne == current.Count)
                {
                    for (int position = 0; position < current.Count; position++)
                    {
                        parts[current.Offset + position] = position < current.Count / 2 ? 0 : 1;
                    }
                }
                int front = current.Offset;
                int back = current.Offset + current.Count - 1;
                while (front <= back)
                {
                    while (front <= back && parts[front] == 0)
                    {
                        swappedWith[front] = front;
                        front++;
                    }
                    while (front <= back && parts[back] == 1)
                    {
                        swappedWith[back] = back;
                        back--;
                    }
                    if (front < back)
                    {
                        (indexes[front], indexes[back]) = (indexes[back], indexes[front]);
                        swappedWith[front] = back;
                        swappedWith[back] = front;
                        front++;
                        back--;
                    }
                }
                int split = front;
                int firstCount = split - current.Offset;
                int secondCount = current.Offset + current.Count - split;
                if (firstCount <= maxSize && secondCount <= maxSize)
                {
                    ranges.Add(new int2(current.Offset, firstCount));
                    ranges.Add(new int2(split, secondCount));
                    current.Dispose();
                    continue;
                }
                var first = new MetisGraph(current.Offset, firstCount, current.Adjacency.Length / 2);
                var second = new MetisGraph(split, secondCount, current.Adjacency.Length / 2);
                for (int position = 0; position < current.Count; position++)
                {
                    if (position < firstCount) first.AddRow(current, swappedWith, position);
                    else second.AddRow(current, swappedWith, position);
                }
                first.Start.Add(first.Adjacency.Length);
                second.Start.Add(second.Adjacency.Length);
                current.Dispose();
                stack.Add(second);
                stack.Add(first);
            }
            for (int range = 0; range < ranges.Length; range++)
            {
                starts.Add(members.Length);
                for (int entry = ranges[range].x; entry < ranges[range].x + ranges[range].y; entry++)
                {
                    members.Add(indexes[entry]);
                }
            }
            starts.Add(members.Length);
            stack.Dispose();
            ranges.Dispose();
            swappedWith.Dispose();
            parts.Dispose();
            sortedTo.Dispose();
            indexes.Dispose();
        }

        // A METIS graph of one range of the Morton-ordered items (positions Offset to Offset + Count): compressed rows
        // (Start, Adjacency in range positions, Weights).
        private struct MetisGraph : IDisposable
        {
            public int Offset;
            public int Count;
            public UnsafeList<int> Start;
            public UnsafeList<int> Adjacency;
            public UnsafeList<int> Weights;

            public MetisGraph(int offset, int count, int links)
            {
                Offset = offset;
                Count = count;
                Start = new UnsafeList<int>(count + 2, Allocator.Persistent);
                Adjacency = new UnsafeList<int>(links + 1, Allocator.Persistent);
                Weights = new UnsafeList<int>(links + 1, Allocator.Persistent);
            }

            // Adds the row of the item now at a position of the parent range: its parent row (from the position it had
            // before the division), links to items of this range only.
            public void AddRow(in MetisGraph parent, in UnsafeList<int> swappedWith, int position)
            {
                Start.Add(Adjacency.Length);
                int original = swappedWith[parent.Offset + position] - parent.Offset;
                for (int link = parent.Start[original]; link < parent.Start[original + 1]; link++)
                {
                    int adjacent = swappedWith[parent.Offset + parent.Adjacency[link]] - Offset;
                    if (adjacent < 0 || adjacent >= Count) continue;

                    Adjacency.Add(adjacent);
                    Weights.Add(parent.Weights[link]);
                }
            }

            public void Dispose()
            {
                Start.Dispose();
                Adjacency.Dispose();
                Weights.Dispose();
            }
        }

        private static int Root(ref UnsafeList<int> parent, int item)
        {
            while (parent[item] != item)
            {
                parent[item] = parent[parent[item]];
                item = parent[item];
            }
            return item;
        }

        private static void Join(ref UnsafeList<int> parent, int a, int b)
        {
            int rootA = Root(ref parent, a);
            int rootB = Root(ref parent, b);
            if (rootA != rootB) parent[math.max(rootA, rootB)] = math.min(rootA, rootB);
        }

        // Loose cuts (FGraphPartitioner::BisectGraph): METIS UFACTOR 200 = each side at most 1.2 x its target weight,
        // used while a range aims at LooseParts or more parts or when the part size range is wide.
        private const int LooseParts = 128;

        // Measurement tooling: the METIS random seed of every partition (other equal-quality partitions, to measure the
        // spread of a build); 0 keeps the METIS default. A shared static, because Burst jobs read it.
        private struct MetisSeedKey
        {
        }

        private static readonly SharedStatic<int> s_MetisSeed = SharedStatic<int>.GetOrCreate<MetisSeedKey>();

        public static int MetisSeedForTest
        {
            get => s_MetisSeed.Data;
            set => s_MetisSeed.Data = value;
        }
        #endregion

        #region Parallel strict clusters
        // The outputs of the root setup of a parallel strict partition (see StrictClustersParallel).
        private struct PartitionRoot
        {
            public MetisGraph Graph;
            // The item numbers in partition order (Morton order, then swapped by the bisections).
            public UnsafeList<int> Indexes;
            public UnsafeList<int> Parts;
            public UnsafeList<int> SwappedWith;
        }

        /// <summary>
        /// <see cref="StrictClusters"/> with the bisections of each recursion depth in parallel (as Unreal Nanite
        /// FGraphPartitioner::PartitionStrict with threading). The partition is the same: each METIS call starts from its
        /// default seed and sees the same subgraph (each range is bisected on its own), and the finished ranges sort into
        /// the order of the sequential recursion (the first half of a range always comes first, so by range offset).
        /// Call from managed code: it schedules jobs (not from a job).
        /// </summary>
        /// <param name="onDepth">Reports each depth and its range count, or null.</param>
        internal static void StrictClustersParallel(NativeArray<int> indices, NativeArray<int> materials,
            in ClusterWeldView weld, int maxTriangles, ref UnsafeList<int> clusterTriangles,
            ref UnsafeList<int> clusterStart, Action<int, int> onDepth)
        {
            // Nanite: minimum size maxTriangles - 4, target size the middle of the range (as StrictClusters).
            int minSize = math.max(1, maxTriangles - 4);
            var root = new NativeReference<PartitionRoot>(Allocator.Persistent);
            var level = new NativeList<MetisGraph>(64, Allocator.Persistent);
            var leaves = new NativeList<int2>(indices.Length / 3 / math.max(1, minSize) + 4, Allocator.Persistent);
            try
            {
                new RootJob { Indices = indices, Materials = materials, Weld = weld, Root = root }.Run();
                onDepth?.Invoke(-1, 1);
                level.Add(root.Value.Graph);
                for (int depth = 0; level.Length > 0; depth++)
                {
                    ClusterDagBuilder.Cancellation.ThrowIfCancellationRequested();
                    onDepth?.Invoke(depth, level.Length);
                    var children = new NativeArray<MetisGraph>(level.Length * 2, Allocator.Persistent);
                    var finished = new NativeArray<int2>(level.Length * 2, Allocator.Persistent);
                    try
                    {
                        new BisectJob
                        {
                            Nodes = level.AsArray(),
                            Children = children,
                            Finished = finished,
                            Indexes = root.Value.Indexes,
                            Parts = root.Value.Parts,
                            SwappedWith = root.Value.SwappedWith,
                            MinSize = minSize,
                            MaxSize = maxTriangles
                        }.Schedule(level.Length, 1).Complete();
                        // The job disposed the graphs of this depth.
                        level.Clear();
                        for (int slot = 0; slot < children.Length; slot++)
                        {
                            if (children[slot].Start.IsCreated) level.Add(children[slot]);
                            if (finished[slot].y > 0) leaves.Add(finished[slot]);
                        }
                    }
                    finally
                    {
                        children.Dispose();
                        finished.Dispose();
                    }
                }
                leaves.Sort(new RangeOrder());
                UnsafeList<int> indexes = root.Value.Indexes;
                clusterTriangles.Clear();
                clusterStart.Clear();
                for (int range = 0; range < leaves.Length; range++)
                {
                    clusterStart.Add(clusterTriangles.Length);
                    for (int entry = leaves[range].x; entry < leaves[range].x + leaves[range].y; entry++)
                    {
                        clusterTriangles.Add(indexes[entry]);
                    }
                }
                clusterStart.Add(clusterTriangles.Length);
            }
            finally
            {
                // A cancelled partition leaves the graphs of the current depth.
                for (int node = 0; node < level.Length; node++)
                {
                    level[node].Dispose();
                }
                if (root.IsCreated && root.Value.Indexes.IsCreated)
                {
                    PartitionRoot value = root.Value;
                    value.Indexes.Dispose();
                    value.Parts.Dispose();
                    value.SwappedWith.Dispose();
                }
                leaves.Dispose();
                level.Dispose();
                root.Dispose();
            }
        }

        private struct RangeOrder : IComparer<int2>
        {
            public int Compare(int2 a, int2 b)
            {
                return a.x.CompareTo(b.x);
            }
        }

        // The triangle graph and the root METIS graph in Morton order (the setup of PartitionMetis).
        [BurstCompile(CompileSynchronously = true)]
        private struct RootJob : IJob
        {
            [ReadOnly] public NativeArray<int> Indices;
            [ReadOnly] public NativeArray<int> Materials;
            public ClusterWeldView Weld;
            public NativeReference<PartitionRoot> Root;

            public void Execute()
            {
                var indices = new UnsafeList<int>(Indices.Length + 1, Allocator.Persistent);
                for (int index = 0; index < Indices.Length; index++) indices.Add(Indices[index]);
                var materials = new UnsafeList<int>(Materials.Length + 1, Allocator.Persistent);
                for (int index = 0; index < Materials.Length; index++) materials.Add(Materials[index]);
                var graph = PartitionGraph.Triangles(indices, materials, Weld, indices.Length / 3);
                materials.Dispose();
                indices.Dispose();

                int count = graph.Centroids.Length;
                var result = new PartitionRoot
                {
                    Indexes = new UnsafeList<int>(count + 1, Allocator.Persistent),
                    Parts = new UnsafeList<int>(count + 1, Allocator.Persistent),
                    SwappedWith = new UnsafeList<int>(count + 1, Allocator.Persistent)
                };
                var sortedTo = new UnsafeList<int>(count + 1, Allocator.Persistent);
                sortedTo.Resize(count, NativeArrayOptions.ClearMemory);
                for (int position = 0; position < count; position++)
                {
                    result.Indexes.Add(graph.Order[position]);
                    sortedTo[graph.Order[position]] = position;
                }
                result.Graph = new MetisGraph(0, count, graph.Links.Length);
                for (int position = 0; position < count; position++)
                {
                    result.Graph.Start.Add(result.Graph.Adjacency.Length);
                    int item = result.Indexes[position];
                    for (int link = graph.Start[item]; link < graph.Start[item + 1]; link++)
                    {
                        result.Graph.Adjacency.Add(sortedTo[graph.Links[link].x]);
                        result.Graph.Weights.Add(graph.Links[link].y);
                    }
                }
                result.Graph.Start.Add(result.Graph.Adjacency.Length);
                result.Parts.Resize(count, NativeArrayOptions.ClearMemory);
                result.SwappedWith.Resize(count, NativeArrayOptions.ClearMemory);
                sortedTo.Dispose();
                graph.Dispose();
                Root.Value = result;
            }
        }

        // One bisection of each range of a depth (the loop body of PartitionMetis). Each range writes only its own
        // positions of Indexes, Parts and SwappedWith; slot 2 x node and 2 x node + 1 receive the child graphs or the
        // finished ranges (offset, count).
        [BurstCompile(CompileSynchronously = true)]
        private unsafe struct BisectJob : IJobParallelFor
        {
            [NativeDisableParallelForRestriction] public NativeArray<MetisGraph> Nodes;
            [NativeDisableParallelForRestriction] public NativeArray<MetisGraph> Children;
            [NativeDisableParallelForRestriction] public NativeArray<int2> Finished;
            public UnsafeList<int> Indexes;
            public UnsafeList<int> Parts;
            public UnsafeList<int> SwappedWith;
            public int MinSize;
            public int MaxSize;

            public void Execute(int node)
            {
                MetisGraph current = Nodes[node];
                int slot = node * 2;
                if (current.Count <= MaxSize)
                {
                    if (current.Count > 0) Finished[slot] = new int2(current.Offset, current.Count);
                    current.Dispose();
                    return;
                }
                int target = math.max(1, (MinSize + MaxSize) / 2);
                int targetParts = math.max(2, (current.Count + target / 2) / target);
                float* partWeights = stackalloc float[2];
                partWeights[0] = (float)(targetParts / 2) / targetParts;
                partWeights[1] = 1f - partWeights[0];
                int* options = stackalloc int[ClusterMetis.OptionCount];
                ClusterMetis.METIS_SetDefaultOptions(options);
                bool loose = targetParts >= LooseParts || MaxSize / math.max(1, MinSize) > 1;
                options[ClusterMetis.UfactorOption] = loose ? 200 : 1;
                if (s_MetisSeed.Data != 0) options[ClusterMetis.SeedOption] = s_MetisSeed.Data;
                int vertexCount = current.Count, constraintCount = 1, partCount = 2, edgeCut = 0;
                int result = ClusterMetis.METIS_PartGraphRecursive(&vertexCount, &constraintCount, current.Start.Ptr,
                    current.Adjacency.Ptr, null, null, current.Weights.Ptr, &partCount, partWeights, null, options,
                    &edgeCut, Parts.Ptr + current.Offset);
                int sideOne = 0;
                for (int position = current.Offset; position < current.Offset + current.Count; position++)
                {
                    sideOne += Parts[position] == 1 ? 1 : 0;
                }
                // A failed call or an empty side: halves in Morton order.
                if (result != ClusterMetis.Ok || sideOne == 0 || sideOne == current.Count)
                {
                    for (int position = 0; position < current.Count; position++)
                    {
                        Parts[current.Offset + position] = position < current.Count / 2 ? 0 : 1;
                    }
                }
                int front = current.Offset;
                int back = current.Offset + current.Count - 1;
                while (front <= back)
                {
                    while (front <= back && Parts[front] == 0)
                    {
                        SwappedWith[front] = front;
                        front++;
                    }
                    while (front <= back && Parts[back] == 1)
                    {
                        SwappedWith[back] = back;
                        back--;
                    }
                    if (front < back)
                    {
                        (Indexes[front], Indexes[back]) = (Indexes[back], Indexes[front]);
                        SwappedWith[front] = back;
                        SwappedWith[back] = front;
                        front++;
                        back--;
                    }
                }
                int split = front;
                int firstCount = split - current.Offset;
                int secondCount = current.Offset + current.Count - split;
                if (firstCount <= MaxSize && secondCount <= MaxSize)
                {
                    Finished[slot] = new int2(current.Offset, firstCount);
                    Finished[slot + 1] = new int2(split, secondCount);
                    current.Dispose();
                    return;
                }
                var first = new MetisGraph(current.Offset, firstCount, current.Adjacency.Length / 2);
                var second = new MetisGraph(split, secondCount, current.Adjacency.Length / 2);
                for (int position = 0; position < current.Count; position++)
                {
                    if (position < firstCount) first.AddRow(current, SwappedWith, position);
                    else second.AddRow(current, SwappedWith, position);
                }
                first.Start.Add(first.Adjacency.Length);
                second.Start.Add(second.Adjacency.Length);
                current.Dispose();
                Children[slot] = first;
                Children[slot + 1] = second;
            }
        }
        #endregion

        #region Groups
        /// <summary>
        /// Groups clusters by shared edges. A group takes the neighbor with the most shared edges until it is full.
        /// </summary>
        /// <param name="indices">Source vertex indices of all clusters.</param>
        /// <param name="clusterIndexStart">The first entry of each cluster in the indices.</param>
        /// <param name="clusterTriangleCount">The triangle count of each cluster.</param>
        /// <param name="weld">The position classes.</param>
        /// <param name="groupSize">Most clusters in one group.</param>
        /// <param name="groupMembers">Receives the cluster numbers in group order.</param>
        /// <param name="groupStart">Receives the first entry of each group, and the total count at the end.</param>
        public static void Groups(in NativeArray<int> indices, in NativeArray<int> clusterIndexStart,
            in NativeArray<int> clusterTriangleCount, in ClusterWeldView weld, int groupSize,
            ref UnsafeList<int> groupMembers, ref UnsafeList<int> groupStart)
        {
            int clusterCount = clusterIndexStart.Length;
            var centers = new UnsafeList<float3>(clusterCount, Allocator.Persistent);
            int totalTriangles = 0;
            for (int cluster = 0; cluster < clusterCount; cluster++)
            {
                totalTriangles += clusterTriangleCount[cluster];
            }
            var entries = new UnsafeList<EdgeEntry>(math.max(1, totalTriangles * 3), Allocator.Persistent);
            for (int cluster = 0; cluster < clusterCount; cluster++)
            {
                int start = clusterIndexStart[cluster];
                int triangles = clusterTriangleCount[cluster];
                float3 sum = float3.zero;
                for (int triangle = 0; triangle < triangles; triangle++)
                {
                    int corner = start + triangle * 3;
                    float3 a = weld.Position(indices[corner]);
                    float3 b = weld.Position(indices[corner + 1]);
                    float3 c = weld.Position(indices[corner + 2]);
                    sum += (a + b + c) / 3f;
                    for (int edge = 0; edge < 3; edge++)
                    {
                        long key = ClusterWeld.EdgeKey(weld.ClassOf[indices[corner + edge]],
                            weld.ClassOf[indices[corner + (edge + 1) % 3]]);
                        entries.Add(new EdgeEntry { Key = key, Item = cluster });
                    }
                }
                centers.Add(sum / math.max(1, triangles));
            }
            entries.Sort();

            // Shared edge counts of each cluster pair: one count for each distinct edge that both clusters use.
            var pairs = new UnsafeList<long>(clusterCount * 16, Allocator.Persistent);
            var onEdge = new UnsafeList<int>(8, Allocator.Persistent);
            for (int start = 0; start < entries.Length;)
            {
                int end = start + 1;
                while (end < entries.Length && entries[end].Key == entries[start].Key) end++;
                onEdge.Clear();
                for (int entry = start; entry < end; entry++)
                {
                    int cluster = entries[entry].Item;
                    if (onEdge.Length == 0 || onEdge[onEdge.Length - 1] != cluster)
                    {
                        onEdge.Add(cluster);
                    }
                }
                for (int a = 0; a < onEdge.Length; a++)
                {
                    for (int b = 0; b < onEdge.Length; b++)
                    {
                        if (a == b) continue;

                        pairs.Add((long)onEdge[a] << 32 | (uint)onEdge[b]);
                    }
                }
                start = end;
            }
            pairs.Sort();
            var sharedStart = new UnsafeList<int>(clusterCount + 1, Allocator.Persistent);
            var shared = new UnsafeList<int2>(pairs.Length, Allocator.Persistent);
            int pairCursor = 0;
            for (int cluster = 0; cluster < clusterCount; cluster++)
            {
                sharedStart.Add(shared.Length);
                while (pairCursor < pairs.Length && (int)(pairs[pairCursor] >> 32) == cluster)
                {
                    int other = (int)(pairs[pairCursor] & 0xffffffff);
                    int weight = 0;
                    while (pairCursor < pairs.Length && pairs[pairCursor] == ((long)cluster << 32 | (uint)other))
                    {
                        weight++;
                        pairCursor++;
                    }
                    shared.Add(new int2(other, weight));
                }
            }
            sharedStart.Add(shared.Length);

            var order = MortonOrder(centers);
            var assigned = new UnsafeList<bool>(clusterCount, Allocator.Persistent);
            assigned.Resize(clusterCount, NativeArrayOptions.ClearMemory);
            var groups = new UnsafeList<UnsafeList<int>>(clusterCount / math.max(1, groupSize) + 8, Allocator.Persistent);
            var weightsToGroup = new UnsafeList<int2>(32, Allocator.Persistent);
            for (int index = 0; index < order.Length; index++)
            {
                int seed = order[index];
                if (assigned[seed]) continue;

                var group = new UnsafeList<int>(groupSize + groupSize / 2, Allocator.Persistent);
                group.Add(seed);
                assigned[seed] = true;
                weightsToGroup.Clear();
                AddWeights(ref weightsToGroup, shared, sharedStart, seed, assigned);
                while (group.Length < groupSize)
                {
                    // Clusters of separate pieces share no edges: the group then takes the nearest unassigned cluster.
                    if (weightsToGroup.Length == 0)
                    {
                        int nearest = NearestUnassigned(centers, assigned, centers[seed]);
                        if (nearest < 0) break;

                        weightsToGroup.Add(new int2(nearest, 0));
                    }
                    int best = -1;
                    int bestIndex = -1;
                    int bestWeight = 0;
                    float bestDistance = float.MaxValue;
                    for (int candidate = 0; candidate < weightsToGroup.Length; candidate++)
                    {
                        int2 pair = weightsToGroup[candidate];
                        float distance = math.lengthsq(centers[pair.x] - centers[seed]);
                        if (pair.y > bestWeight || (pair.y == bestWeight && distance < bestDistance))
                        {
                            best = pair.x;
                            bestIndex = candidate;
                            bestWeight = pair.y;
                            bestDistance = distance;
                        }
                    }
                    weightsToGroup.RemoveAt(bestIndex);
                    assigned[best] = true;
                    group.Add(best);
                    AddWeights(ref weightsToGroup, shared, sharedStart, best, assigned);
                }
                groups.Add(group);
            }
            MergeSmallGroups(ref groups, shared, sharedStart, groupSize, clusterCount);

            groupMembers.Clear();
            groupStart.Clear();
            for (int group = 0; group < groups.Length; group++)
            {
                if (groups[group].Length == 0) continue;

                groupStart.Add(groupMembers.Length);
                groupMembers.AddRange(groups[group]);
            }
            groupStart.Add(groupMembers.Length);

            DisposeAll(ref groups);
            weightsToGroup.Dispose();
            assigned.Dispose();
            order.Dispose();
            shared.Dispose();
            sharedStart.Dispose();
            onEdge.Dispose();
            pairs.Dispose();
            entries.Dispose();
            centers.Dispose();
        }

        // A group of one or two clusters has most of its classes on the locked border and hardly simplifies. Such a
        // group joins the neighbor group with the most shared edges, up to one and a half times the group size.
        private static void MergeSmallGroups(ref UnsafeList<UnsafeList<int>> groups, in UnsafeList<int2> shared,
            in UnsafeList<int> sharedStart, int groupSize, int clusterCount)
        {
            int smallSize = math.max(2, groupSize / 2);
            int largestSize = groupSize + groupSize / 2;
            var groupOf = new UnsafeList<int>(clusterCount, Allocator.Persistent);
            groupOf.Resize(clusterCount);
            for (int group = 0; group < groups.Length; group++)
            {
                UnsafeList<int> members = groups[group];
                for (int index = 0; index < members.Length; index++)
                {
                    groupOf[members[index]] = group;
                }
            }
            var weights = new UnsafeList<int2>(16, Allocator.Persistent);
            for (int group = 0; group < groups.Length; group++)
            {
                if (groups[group].Length == 0 || groups[group].Length >= smallSize) continue;

                weights.Clear();
                UnsafeList<int> members = groups[group];
                for (int index = 0; index < members.Length; index++)
                {
                    int cluster = members[index];
                    for (int entry = sharedStart[cluster]; entry < sharedStart[cluster + 1]; entry++)
                    {
                        int other = groupOf[shared[entry].x];
                        if (other == group) continue;

                        AddWeight(ref weights, other, shared[entry].y);
                    }
                }
                int best = -1;
                int bestWeight = 0;
                for (int index = 0; index < weights.Length; index++)
                {
                    int2 pair = weights[index];
                    if (groups[pair.x].Length + groups[group].Length > largestSize || pair.y <= bestWeight) continue;

                    best = pair.x;
                    bestWeight = pair.y;
                }
                if (best < 0) continue;

                ref UnsafeList<int> target = ref groups.ElementAt(best);
                for (int index = 0; index < members.Length; index++)
                {
                    target.Add(members[index]);
                    groupOf[members[index]] = best;
                }
                groups.ElementAt(group).Clear();
            }
            weights.Dispose();
            groupOf.Dispose();
        }

        private static int NearestUnassigned(in UnsafeList<float3> centers, in UnsafeList<bool> assigned, float3 point)
        {
            int nearest = -1;
            float nearestDistance = float.MaxValue;
            for (int index = 0; index < centers.Length; index++)
            {
                if (assigned[index]) continue;

                float distance = math.lengthsq(centers[index] - point);
                if (distance < nearestDistance)
                {
                    nearestDistance = distance;
                    nearest = index;
                }
            }
            return nearest;
        }

        private static void AddWeights(ref UnsafeList<int2> target, in UnsafeList<int2> shared,
            in UnsafeList<int> sharedStart, int cluster, in UnsafeList<bool> assigned)
        {
            for (int entry = sharedStart[cluster]; entry < sharedStart[cluster + 1]; entry++)
            {
                if (assigned[shared[entry].x]) continue;

                AddWeight(ref target, shared[entry].x, shared[entry].y);
            }
        }
        #endregion

        #region Helpers
        // Adds a weight to an item in a small list of (item, weight). New items go to the end, so the list keeps the
        // order in which items were found.
        private static void AddWeight(ref UnsafeList<int2> weights, int item, int weight)
        {
            for (int index = 0; index < weights.Length; index++)
            {
                if (weights[index].x != item) continue;

                weights.ElementAt(index).y += weight;
                return;
            }
            weights.Add(new int2(item, weight));
        }

        private static long TriangleEdge(in UnsafeList<int> indices, in ClusterWeldView weld, int triangle, int edge)
        {
            return ClusterWeld.EdgeKey(weld.ClassOf[indices[triangle * 3 + edge]],
                weld.ClassOf[indices[triangle * 3 + (edge + 1) % 3]]);
        }

        // Item numbers sorted by a 30-bit Morton code of the points in their bounding box.
        // The Morton order of FGraphPartitioner::BuildLocalityLinks: each point relative to the bounds minimum, divided by
        // the largest bounds extent (one scale for all axes), 10 bits on each axis (truncated); equal codes keep the item
        // order.
        private static UnsafeList<int> BoundsMortonOrder(in UnsafeList<float3> points, float3 boundsMin, float3 boundsMax)
        {
            var order = new UnsafeList<int>(points.Length + 1, Allocator.Persistent);
            float extent = math.max(math.cmax(boundsMax - boundsMin), 1e-30f);
            var keys = new UnsafeList<OrderEntry>(points.Length + 1, Allocator.Persistent);
            for (int index = 0; index < points.Length; index++)
            {
                float3 local = (points[index] - boundsMin) / extent;
                keys.Add(new OrderEntry
                {
                    Key = Morton((uint)(local.x * 1023f), (uint)(local.y * 1023f), (uint)(local.z * 1023f)),
                    Item = index
                });
            }
            keys.Sort();
            for (int index = 0; index < keys.Length; index++)
            {
                order.Add(keys[index].Item);
            }
            keys.Dispose();
            return order;
        }

        private static UnsafeList<int> MortonOrder(in UnsafeList<float3> points)
        {
            var order = new UnsafeList<int>(points.Length, Allocator.Persistent);
            if (points.Length == 0) return order;

            float3 minimum = points[0];
            float3 maximum = points[0];
            for (int index = 0; index < points.Length; index++)
            {
                minimum = math.min(minimum, points[index]);
                maximum = math.max(maximum, points[index]);
            }
            float3 size = math.max(maximum - minimum, 1e-6f);
            var keys = new UnsafeList<OrderEntry>(points.Length, Allocator.Persistent);
            for (int index = 0; index < points.Length; index++)
            {
                float3 local = points[index] - minimum;
                keys.Add(new OrderEntry
                {
                    Key = Morton((uint)(1023f * local.x / size.x), (uint)(1023f * local.y / size.y),
                        (uint)(1023f * local.z / size.z)),
                    Item = index
                });
            }
            keys.Sort();
            for (int index = 0; index < keys.Length; index++)
            {
                order.Add(keys[index].Item);
            }
            keys.Dispose();
            return order;
        }

        private static ulong Morton(uint x, uint y, uint z)
        {
            ulong result = 0;
            for (int bit = 0; bit < 10; bit++)
            {
                result |= (ulong)((x >> bit) & 1) << (3 * bit) | (ulong)((y >> bit) & 1) << (3 * bit + 1) |
                    (ulong)((z >> bit) & 1) << (3 * bit + 2);
            }
            return result;
        }

        private static void DisposeAll(ref UnsafeList<UnsafeList<int>> lists)
        {
            for (int index = 0; index < lists.Length; index++)
            {
                lists.ElementAt(index).Dispose();
            }
            lists.Dispose();
        }
        #endregion
    }
}
