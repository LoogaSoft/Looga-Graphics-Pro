using System.Collections.Generic;
using UnityEngine;

namespace LoogaSoft.VirtualGeometry.Tests
{
    /// <summary>
    /// Splits triangles into clusters and clusters into groups. Both grow regions over shared class edges, so clusters
    /// and groups are compact and connected where the surface is. Seeds follow a Morton order of the centroids.
    /// </summary>
    internal static class ReferenceClusterPartitioner
    {
        /// <summary>Splits triangles into clusters of at most the given triangle count.</summary>
        /// <returns>Triangle numbers of each cluster.</returns>
        public static List<List<int>> Clusters(IReadOnlyList<int> indices, ReferenceClusterWeld weld, int maxTriangles)
        {
            int triangleCount = indices.Count / 3;
            var centroids = new Vector3[triangleCount];
            for (int triangle = 0; triangle < triangleCount; triangle++)
            {
                centroids[triangle] = weld.Centroid(indices, triangle);
            }
            var edgeTriangles = new Dictionary<long, List<int>>(indices.Count);
            for (int triangle = 0; triangle < triangleCount; triangle++)
            {
                foreach (long key in TriangleEdges(indices, weld, triangle))
                {
                    if (!edgeTriangles.TryGetValue(key, out List<int> list))
                    {
                        edgeTriangles.Add(key, list = new List<int>(2));
                    }
                    list.Add(triangle);
                }
            }

            int[] order = MortonOrder(centroids);
            var assigned = new bool[triangleCount];
            var inFrontier = new bool[triangleCount];
            var clusters = new List<List<int>>();
            var frontier = new List<int>();
            int seedCursor = 0;
            while (true)
            {
                while (seedCursor < order.Length && assigned[order[seedCursor]]) seedCursor++;
                if (seedCursor >= order.Length) break;

                var cluster = new List<int>(maxTriangles);
                Vector3 sum = Vector3.zero;
                frontier.Clear();
                frontier.Add(order[seedCursor]);
                inFrontier[order[seedCursor]] = true;
                while (cluster.Count < maxTriangles)
                {
                    // A connected region that ends early (a small separate piece) continues with the next unassigned
                    // triangle in Morton order when it is near. Small pieces then share clusters instead of staying
                    // as tiny clusters, which cannot simplify because all their classes are on a locked border.
                    if (frontier.Count == 0 && !AddNearSeed(order, ref seedCursor, assigned, inFrontier, frontier,
                        centroids, cluster, sum)) break;

                    // The frontier triangle nearest to the cluster centroid keeps the cluster compact.
                    Vector3 center = cluster.Count == 0 ? centroids[frontier[0]] : sum / cluster.Count;
                    int best = 0;
                    float bestDistance = float.MaxValue;
                    for (int index = 0; index < frontier.Count; index++)
                    {
                        float distance = (centroids[frontier[index]] - center).sqrMagnitude;
                        if (distance < bestDistance)
                        {
                            bestDistance = distance;
                            best = index;
                        }
                    }
                    int triangle = frontier[best];
                    frontier[best] = frontier[frontier.Count - 1];
                    frontier.RemoveAt(frontier.Count - 1);
                    inFrontier[triangle] = false;
                    assigned[triangle] = true;
                    cluster.Add(triangle);
                    sum += centroids[triangle];
                    foreach (long key in TriangleEdges(indices, weld, triangle))
                    {
                        foreach (int neighbor in edgeTriangles[key])
                        {
                            if (assigned[neighbor] || inFrontier[neighbor]) continue;

                            inFrontier[neighbor] = true;
                            frontier.Add(neighbor);
                        }
                    }
                }
                foreach (int triangle in frontier)
                {
                    inFrontier[triangle] = false;
                }
                clusters.Add(cluster);
            }
            MergeSmallClusters(clusters, indices, weld, edgeTriangles, maxTriangles, triangleCount);
            return clusters;
        }

        // Adds the next unassigned triangle in Morton order to the frontier when it is within three cluster radii of the
        // cluster center (or the cluster is still small).
        private static bool AddNearSeed(int[] order, ref int seedCursor, bool[] assigned, bool[] inFrontier,
            List<int> frontier, Vector3[] centroids, List<int> cluster, Vector3 sum)
        {
            while (seedCursor < order.Length && assigned[order[seedCursor]]) seedCursor++;
            if (seedCursor >= order.Length) return false;

            int candidate = order[seedCursor];
            Vector3 center = sum / cluster.Count;
            float radius = 0f;
            foreach (int triangle in cluster)
            {
                radius = Mathf.Max(radius, (centroids[triangle] - center).sqrMagnitude);
            }
            float limit = 9f * Mathf.Max(radius, 1e-8f);
            if ((centroids[candidate] - center).sqrMagnitude > limit && cluster.Count >= 16) return false;

            inFrontier[candidate] = true;
            frontier.Add(candidate);
            return true;
        }

        // Region growth leaves small remnants between full clusters. A remnant joins the neighbor cluster with the
        // most shared edges that still has room, so fewer tiny clusters stay unsimplified.
        private static void MergeSmallClusters(List<List<int>> clusters, IReadOnlyList<int> indices, ReferenceClusterWeld weld,
            Dictionary<long, List<int>> edgeTriangles, int maxTriangles, int triangleCount)
        {
            var clusterOf = new int[triangleCount];
            for (int cluster = 0; cluster < clusters.Count; cluster++)
            {
                foreach (int triangle in clusters[cluster])
                {
                    clusterOf[triangle] = cluster;
                }
            }
            var weights = new Dictionary<int, int>();
            for (int cluster = 0; cluster < clusters.Count; cluster++)
            {
                if (clusters[cluster].Count == 0 || clusters[cluster].Count >= maxTriangles / 4) continue;

                weights.Clear();
                foreach (int triangle in clusters[cluster])
                {
                    foreach (long key in TriangleEdges(indices, weld, triangle))
                    {
                        foreach (int neighbor in edgeTriangles[key])
                        {
                            int other = clusterOf[neighbor];
                            if (other == cluster) continue;

                            weights[other] = weights.TryGetValue(other, out int weight) ? weight + 1 : 1;
                        }
                    }
                }
                int best = -1;
                int bestWeight = 0;
                foreach (KeyValuePair<int, int> pair in weights)
                {
                    if (clusters[pair.Key].Count + clusters[cluster].Count > maxTriangles || pair.Value <= bestWeight) continue;

                    best = pair.Key;
                    bestWeight = pair.Value;
                }
                if (best < 0) continue;

                foreach (int triangle in clusters[cluster])
                {
                    clusters[best].Add(triangle);
                    clusterOf[triangle] = best;
                }
                clusters[cluster].Clear();
            }
            clusters.RemoveAll(cluster => cluster.Count == 0);
        }

        /// <summary>
        /// Groups clusters by shared edges. A group takes the neighbor with the most shared edges until it is full.
        /// </summary>
        /// <param name="clusterIndices">The source vertex indices of each cluster.</param>
        /// <param name="weld">The position classes.</param>
        /// <param name="groupSize">Most clusters in one group.</param>
        /// <returns>Cluster numbers of each group.</returns>
        public static List<List<int>> Groups(IReadOnlyList<List<int>> clusterIndices, ReferenceClusterWeld weld, int groupSize)
        {
            int clusterCount = clusterIndices.Count;
            var edgeClusters = new Dictionary<long, List<int>>();
            var centers = new Vector3[clusterCount];
            for (int cluster = 0; cluster < clusterCount; cluster++)
            {
                List<int> indices = clusterIndices[cluster];
                Vector3 sum = Vector3.zero;
                for (int triangle = 0; triangle < indices.Count / 3; triangle++)
                {
                    sum += weld.Centroid(indices, triangle);
                    foreach (long key in TriangleEdges(indices, weld, triangle))
                    {
                        if (!edgeClusters.TryGetValue(key, out List<int> list))
                        {
                            edgeClusters.Add(key, list = new List<int>(2));
                        }
                        if (!list.Contains(cluster)) list.Add(cluster);
                    }
                }
                centers[cluster] = sum / Mathf.Max(1, indices.Count / 3);
            }
            var shared = new Dictionary<int, int>[clusterCount];
            for (int cluster = 0; cluster < clusterCount; cluster++)
            {
                shared[cluster] = new Dictionary<int, int>();
            }
            foreach (List<int> list in edgeClusters.Values)
            {
                for (int a = 0; a < list.Count; a++)
                for (int b = 0; b < list.Count; b++)
                {
                    if (a == b) continue;

                    Dictionary<int, int> weights = shared[list[a]];
                    weights[list[b]] = weights.TryGetValue(list[b], out int weight) ? weight + 1 : 1;
                }
            }

            int[] order = MortonOrder(centers);
            var assigned = new bool[clusterCount];
            var groups = new List<List<int>>();
            var weightsToGroup = new Dictionary<int, int>();
            foreach (int seed in order)
            {
                if (assigned[seed]) continue;

                var group = new List<int> { seed };
                assigned[seed] = true;
                weightsToGroup.Clear();
                AddWeights(weightsToGroup, shared[seed], assigned);
                while (group.Count < groupSize)
                {
                    // Clusters of separate pieces share no edges: the group then takes the nearest unassigned cluster.
                    if (weightsToGroup.Count == 0)
                    {
                        int nearest = NearestUnassigned(centers, assigned, centers[seed]);
                        if (nearest < 0) break;

                        weightsToGroup[nearest] = 0;
                    }
                    int best = -1;
                    int bestWeight = 0;
                    float bestDistance = float.MaxValue;
                    foreach (KeyValuePair<int, int> pair in weightsToGroup)
                    {
                        float distance = (centers[pair.Key] - centers[seed]).sqrMagnitude;
                        if (pair.Value > bestWeight || (pair.Value == bestWeight && distance < bestDistance))
                        {
                            best = pair.Key;
                            bestWeight = pair.Value;
                            bestDistance = distance;
                        }
                    }
                    weightsToGroup.Remove(best);
                    assigned[best] = true;
                    group.Add(best);
                    AddWeights(weightsToGroup, shared[best], assigned);
                }
                groups.Add(group);
            }
            MergeSmallGroups(groups, shared, groupSize);
            return groups;
        }

        // A group of one or two clusters has most of its classes on the locked border and hardly simplifies. Such a
        // group joins the neighbor group with the most shared edges, up to one and a half times the group size.
        private static void MergeSmallGroups(List<List<int>> groups, Dictionary<int, int>[] shared, int groupSize)
        {
            int smallSize = Mathf.Max(2, groupSize / 2);
            int largestSize = groupSize + groupSize / 2;
            var groupOf = new int[shared.Length];
            for (int group = 0; group < groups.Count; group++)
            {
                foreach (int cluster in groups[group])
                {
                    groupOf[cluster] = group;
                }
            }
            var weights = new Dictionary<int, int>();
            for (int group = 0; group < groups.Count; group++)
            {
                if (groups[group].Count == 0 || groups[group].Count >= smallSize) continue;

                weights.Clear();
                foreach (int cluster in groups[group])
                {
                    foreach (KeyValuePair<int, int> pair in shared[cluster])
                    {
                        int other = groupOf[pair.Key];
                        if (other == group) continue;

                        weights[other] = weights.TryGetValue(other, out int weight) ? weight + pair.Value : pair.Value;
                    }
                }
                int best = -1;
                int bestWeight = 0;
                foreach (KeyValuePair<int, int> pair in weights)
                {
                    if (groups[pair.Key].Count + groups[group].Count > largestSize || pair.Value <= bestWeight) continue;

                    best = pair.Key;
                    bestWeight = pair.Value;
                }
                if (best < 0) continue;

                foreach (int cluster in groups[group])
                {
                    groups[best].Add(cluster);
                    groupOf[cluster] = best;
                }
                groups[group].Clear();
            }
            groups.RemoveAll(group => group.Count == 0);
        }

        private static int NearestUnassigned(Vector3[] centers, bool[] assigned, Vector3 point)
        {
            int nearest = -1;
            float nearestDistance = float.MaxValue;
            for (int index = 0; index < centers.Length; index++)
            {
                if (assigned[index]) continue;

                float distance = (centers[index] - point).sqrMagnitude;
                if (distance < nearestDistance)
                {
                    nearestDistance = distance;
                    nearest = index;
                }
            }
            return nearest;
        }

        private static void AddWeights(Dictionary<int, int> target, Dictionary<int, int> source, bool[] assigned)
        {
            foreach (KeyValuePair<int, int> pair in source)
            {
                if (assigned[pair.Key]) continue;

                target[pair.Key] = target.TryGetValue(pair.Key, out int weight) ? weight + pair.Value : pair.Value;
            }
        }

        private static IEnumerable<long> TriangleEdges(IReadOnlyList<int> indices, ReferenceClusterWeld weld, int triangle)
        {
            int a = weld.ClassOf[indices[triangle * 3]];
            int b = weld.ClassOf[indices[triangle * 3 + 1]];
            int c = weld.ClassOf[indices[triangle * 3 + 2]];
            yield return ReferenceClusterWeld.EdgeKey(a, b);
            yield return ReferenceClusterWeld.EdgeKey(b, c);
            yield return ReferenceClusterWeld.EdgeKey(c, a);
        }

        // Indices sorted by a 30-bit Morton code of the points in their bounding box.
        private static int[] MortonOrder(Vector3[] points)
        {
            var order = new int[points.Length];
            if (points.Length == 0) return order;

            var box = new Bounds(points[0], Vector3.zero);
            foreach (Vector3 point in points)
            {
                box.Encapsulate(point);
            }
            Vector3 size = Vector3.Max(box.size, Vector3.one * 1e-6f);
            var keys = new ulong[points.Length];
            for (int index = 0; index < points.Length; index++)
            {
                Vector3 local = points[index] - box.min;
                keys[index] = Morton((uint)(1023f * local.x / size.x), (uint)(1023f * local.y / size.y),
                    (uint)(1023f * local.z / size.z));
                order[index] = index;
            }
            System.Array.Sort(keys, order);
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
    }
}
