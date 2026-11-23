using System;
using Unity.Collections;
using Unity.Collections.LowLevel.Unsafe;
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
