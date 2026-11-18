using System;
using System.Collections.Generic;
using UnityEngine;

namespace LoogaSoft.VirtualGeometry
{
    /// <summary>
    /// Quadric error simplification of one cluster group with half-edge collapses. A collapse moves one position class
    /// onto a neighbor class and keeps the existing vertices, so the result indexes the source vertex buffer. Locked
    /// classes never move: the group border stays equal to the neighbor groups.
    /// </summary>
    /// <remarks>
    /// The collapse cost adds an attribute term to the quadric error: the squared edge length times the normal change
    /// and the attribute change. Collapses across a crease or a color edge (for example a dark rock joint) then come
    /// last, so coarse levels keep those lines instead of smearing them.
    /// </remarks>
    internal static class ClusterSimplifier
    {
        private struct Candidate
        {
            public float Cost;
            public int From;
            public int To;
            public int FromVersion;
            public int ToVersion;
        }

        /// <summary>
        /// Simplifies the triangles in place to about the target count.
        /// </summary>
        /// <param name="indices">Source vertex indices, three for each triangle. Replaced by the result.</param>
        /// <param name="targetTriangles">The triangle count to stop at.</param>
        /// <param name="weld">The position classes of the source vertices.</param>
        /// <param name="normals">Source vertex normals. Pick the vertex of a class at a seam and weight the cost. Can be null.</param>
        /// <param name="attributes">Source vertex attributes (for example the color). Weight the cost. Can be null.</param>
        /// <param name="settings">Attribute weights and the sliver limit.</param>
        /// <param name="locked">Locked classes.</param>
        /// <returns>The square root of the largest quadric cost of a collapse. It orders collapses only.</returns>
        public static float Simplify(List<int> indices, int targetTriangles, ClusterWeld weld, Vector3[] normals,
            Vector4[] attributes, in ClusterDagSettings settings, HashSet<int> locked)
        {
            int triangleCount = indices.Count / 3;
            var localOf = new Dictionary<int, int>(indices.Count);
            var classes = new List<int>(indices.Count / 2);
            var corners = new int[indices.Count];
            for (int corner = 0; corner < indices.Count; corner++)
            {
                int positionClass = weld.ClassOf[indices[corner]];
                if (!localOf.TryGetValue(positionClass, out int local))
                {
                    local = classes.Count;
                    localOf.Add(positionClass, local);
                    classes.Add(positionClass);
                }
                corners[corner] = local;
            }
            var attributeCost = new AttributeCost(indices, corners, classes.Count, normals, attributes, settings);

            int count = classes.Count;
            var positions = new Vector3[count];
            var isLocked = new bool[count];
            var removed = new bool[count];
            var versions = new int[count];
            var incident = new List<int>[count];
            var quadrics = new double[count * 10];
            for (int local = 0; local < count; local++)
            {
                positions[local] = weld.Positions[classes[local]];
                isLocked[local] = locked.Contains(classes[local]);
                incident[local] = new List<int>(6);
            }

            var alive = new bool[triangleCount];
            int remaining = 0;
            for (int triangle = 0; triangle < triangleCount; triangle++)
            {
                int a = corners[triangle * 3];
                int b = corners[triangle * 3 + 1];
                int c = corners[triangle * 3 + 2];
                if (a == b || b == c || a == c) continue;

                alive[triangle] = true;
                remaining++;
                incident[a].Add(triangle);
                incident[b].Add(triangle);
                incident[c].Add(triangle);
                AddPlane(quadrics, positions[a], positions[b], positions[c], a, b, c);
            }

            var heap = new List<Candidate>(count * 6);
            var pushed = new HashSet<long>();
            for (int triangle = 0; triangle < triangleCount; triangle++)
            {
                if (!alive[triangle]) continue;

                for (int edge = 0; edge < 3; edge++)
                {
                    int a = corners[triangle * 3 + edge];
                    int b = corners[triangle * 3 + (edge + 1) % 3];
                    if (!pushed.Add(ClusterWeld.EdgeKey(a, b))) continue;

                    PushEdge(heap, quadrics, positions, isLocked, versions, attributeCost, a, b);
                }
            }

            float largestCost = 0f;
            var neighbors = new HashSet<int>();
            while (remaining > targetTriangles && heap.Count > 0)
            {
                Candidate candidate = Pop(heap);
                int from = candidate.From;
                int to = candidate.To;
                if (removed[from] || removed[to] || versions[from] != candidate.FromVersion ||
                    versions[to] != candidate.ToVersion) continue;
                if (!CanCollapse(from, to, corners, alive, incident, positions, isLocked, settings.SliverQuality)) continue;

                // Collapse: triangles on the edge disappear, the others move their corner to the target class.
                foreach (int triangle in incident[from])
                {
                    if (!alive[triangle]) continue;

                    int start = triangle * 3;
                    if (corners[start] == to || corners[start + 1] == to || corners[start + 2] == to)
                    {
                        alive[triangle] = false;
                        remaining--;
                        continue;
                    }
                    for (int corner = start; corner < start + 3; corner++)
                    {
                        if (corners[corner] != from) continue;

                        corners[corner] = to;
                        indices[corner] = MatchVertex(weld, classes[to], indices[corner], normals);
                    }
                    incident[to].Add(triangle);
                }
                removed[from] = true;
                for (int item = 0; item < 10; item++)
                {
                    quadrics[to * 10 + item] += quadrics[from * 10 + item];
                }
                largestCost = Mathf.Max(largestCost, candidate.Cost);
                versions[to]++;

                neighbors.Clear();
                foreach (int triangle in incident[to])
                {
                    if (!alive[triangle]) continue;

                    for (int corner = triangle * 3; corner < triangle * 3 + 3; corner++)
                    {
                        if (corners[corner] != to) neighbors.Add(corners[corner]);
                    }
                }
                foreach (int neighbor in neighbors)
                {
                    PushEdge(heap, quadrics, positions, isLocked, versions, attributeCost, to, neighbor);
                }
            }

            var result = new List<int>(remaining * 3);
            for (int triangle = 0; triangle < triangleCount; triangle++)
            {
                if (!alive[triangle]) continue;

                result.Add(indices[triangle * 3]);
                result.Add(indices[triangle * 3 + 1]);
                result.Add(indices[triangle * 3 + 2]);
            }
            indices.Clear();
            indices.AddRange(result);
            return Mathf.Sqrt(largestCost);
        }

        #region Collapse
        // A collapse is valid when the edge still exists, the link condition holds (the two classes share no neighbor
        // other than the third corners of the edge triangles, so the surface stays manifold), no new edge joins two
        // locked classes and no moved triangle turns over, becomes degenerate, becomes a sliver or repeats a triangle.
        // A new edge between two locked classes can bridge a hole (the place of a root cluster) or cut across a concave
        // group border into the neighbor group, and the cut then draws that area twice.
        private static bool CanCollapse(int from, int to, int[] corners, bool[] alive, List<int>[] incident,
            Vector3[] positions, bool[] isLocked, float sliverQuality)
        {
            var fromNeighbors = new HashSet<int>();
            var opposite = new HashSet<int>();
            foreach (int triangle in incident[from])
            {
                if (!alive[triangle]) continue;

                int start = triangle * 3;
                bool onEdge = corners[start] == to || corners[start + 1] == to || corners[start + 2] == to;
                for (int corner = start; corner < start + 3; corner++)
                {
                    int item = corners[corner];
                    if (item == from || item == to) continue;

                    fromNeighbors.Add(item);
                    if (onEdge) opposite.Add(item);
                }
                if (onEdge) continue;

                Vector3 a = positions[corners[start]];
                Vector3 b = positions[corners[start + 1]];
                Vector3 c = positions[corners[start + 2]];
                Vector3 before = Vector3.Cross(b - a, c - a);
                Vector3 moved = positions[to];
                if (corners[start] == from) a = moved;
                if (corners[start + 1] == from) b = moved;
                if (corners[start + 2] == from) c = moved;
                Vector3 after = Vector3.Cross(b - a, c - a);
                if (Vector3.Dot(before, after) <= 0f || after.sqrMagnitude <= before.sqrMagnitude * 1e-8f) return false;

                // Shape quality is 1 for an equilateral triangle and 0 for a needle. A collapse can keep a sliver that
                // the source had, but must not make a new one.
                float qualityAfter = Quality(after, a, b, c);
                if (qualityAfter < sliverQuality && qualityAfter < Quality(before, positions[corners[start]],
                    positions[corners[start + 1]], positions[corners[start + 2]])) return false;
            }
            if (opposite.Count == 0) return false;
            if (isLocked[to])
            {
                foreach (int neighbor in fromNeighbors)
                {
                    if (isLocked[neighbor] && !opposite.Contains(neighbor)) return false;
                }
            }

            // A moved triangle must not repeat a triangle of the target class (a flap, for example in a tetrahedron,
            // passes the link condition).
            var existing = new HashSet<long>();
            int shared = 0;
            foreach (int triangle in incident[to])
            {
                if (!alive[triangle]) continue;

                int start = triangle * 3;
                existing.Add(OtherPair(corners, start, to));
                for (int corner = start; corner < start + 3; corner++)
                {
                    int item = corners[corner];
                    if (item != to && item != from && fromNeighbors.Remove(item) && !opposite.Contains(item))
                    {
                        shared++;
                    }
                }
            }
            if (shared != 0) return false;

            foreach (int triangle in incident[from])
            {
                if (!alive[triangle]) continue;

                int start = triangle * 3;
                if (corners[start] == to || corners[start + 1] == to || corners[start + 2] == to) continue;
                if (existing.Contains(OtherPair(corners, start, from))) return false;
            }
            return true;
        }

        // The two corners of a triangle other than the given class, as an undirected key.
        private static long OtherPair(int[] corners, int start, int excluded)
        {
            int first = -1;
            int second = -1;
            for (int corner = start; corner < start + 3; corner++)
            {
                if (corners[corner] == excluded) continue;

                if (first < 0) first = corners[corner];
                else second = corners[corner];
            }
            return ClusterWeld.EdgeKey(first, second);
        }

        // 4 sqrt(3) times the area over the sum of the squared edges. The area is half the cross product length.
        private static float Quality(Vector3 cross, Vector3 a, Vector3 b, Vector3 c)
        {
            float edges = (b - a).sqrMagnitude + (c - b).sqrMagnitude + (a - c).sqrMagnitude;
            return edges <= 0f ? 0f : 3.4641016f * cross.magnitude / edges;
        }

        private static void PushEdge(List<Candidate> heap, double[] quadrics, Vector3[] positions, bool[] isLocked,
            int[] versions, AttributeCost attributeCost, int a, int b)
        {
            float lengthSquared = (positions[a] - positions[b]).sqrMagnitude;
            if (!isLocked[a])
            {
                Push(heap, Cost(quadrics, a, b, positions[b]) + attributeCost.Of(a, b, lengthSquared), a, b, versions);
            }
            if (!isLocked[b])
            {
                Push(heap, Cost(quadrics, a, b, positions[a]) + attributeCost.Of(b, a, lengthSquared), b, a, versions);
            }
        }

        // The attribute term of a collapse. Each class uses the attributes of its first vertex in the group.
        private readonly struct AttributeCost
        {
            private readonly Vector3[] _normals;
            private readonly Vector4[] _attributes;
            private readonly float _normalWeight;
            private readonly float _attributeWeight;

            public AttributeCost(List<int> indices, int[] corners, int classCount, Vector3[] normals,
                Vector4[] attributes, in ClusterDagSettings settings)
            {
                _normals = normals == null ? null : new Vector3[classCount];
                _attributes = attributes == null ? null : new Vector4[classCount];
                _normalWeight = settings.NormalWeight;
                _attributeWeight = settings.AttributeWeight;
                var seen = new bool[classCount];
                for (int corner = 0; corner < corners.Length; corner++)
                {
                    int local = corners[corner];
                    if (seen[local]) continue;

                    seen[local] = true;
                    if (_normals != null) _normals[local] = normals[indices[corner]];
                    if (_attributes != null) _attributes[local] = attributes[indices[corner]];
                }
            }

            public float Of(int from, int to, float lengthSquared)
            {
                float cost = 0f;
                if (_normals != null)
                {
                    cost += _normalWeight * 0.5f * (1f - Vector3.Dot(_normals[from], _normals[to]));
                }
                if (_attributes != null)
                {
                    cost += _attributeWeight * (_attributes[from] - _attributes[to]).sqrMagnitude;
                }
                return cost * lengthSquared;
            }
        }

        // The vertex of the target class with the normal closest to the moved vertex. Other attributes follow it.
        private static int MatchVertex(ClusterWeld weld, int positionClass, int vertex, Vector3[] normals)
        {
            int[] members = weld.Vertices[positionClass];
            if (members.Length == 1 || normals == null || vertex < 0) return members[0];

            int best = members[0];
            float bestDot = float.NegativeInfinity;
            foreach (int member in members)
            {
                float dot = Vector3.Dot(normals[vertex], normals[member]);
                if (dot > bestDot)
                {
                    bestDot = dot;
                    best = member;
                }
            }
            return best;
        }
        #endregion

        #region Quadrics
        private static void AddPlane(double[] quadrics, Vector3 a, Vector3 b, Vector3 c, int ia, int ib, int ic)
        {
            Vector3 normal = Vector3.Cross(b - a, c - a);
            double length = normal.magnitude;
            if (length <= 1e-12) return;

            double x = normal.x / length;
            double y = normal.y / length;
            double z = normal.z / length;
            double d = -(x * a.x + y * a.y + z * a.z);
            foreach (int target in new[] { ia, ib, ic })
            {
                int start = target * 10;
                quadrics[start] += x * x;
                quadrics[start + 1] += x * y;
                quadrics[start + 2] += x * z;
                quadrics[start + 3] += x * d;
                quadrics[start + 4] += y * y;
                quadrics[start + 5] += y * z;
                quadrics[start + 6] += y * d;
                quadrics[start + 7] += z * z;
                quadrics[start + 8] += z * d;
                quadrics[start + 9] += d * d;
            }
        }

        // The quadric error of both classes at the target position.
        private static float Cost(double[] quadrics, int a, int b, Vector3 position)
        {
            double x = position.x;
            double y = position.y;
            double z = position.z;
            double total = 0;
            foreach (int item in new[] { a, b })
            {
                int q = item * 10;
                total += quadrics[q] * x * x + 2 * quadrics[q + 1] * x * y + 2 * quadrics[q + 2] * x * z +
                    2 * quadrics[q + 3] * x + quadrics[q + 4] * y * y + 2 * quadrics[q + 5] * y * z +
                    2 * quadrics[q + 6] * y + quadrics[q + 7] * z * z + 2 * quadrics[q + 8] * z + quadrics[q + 9];
            }
            return (float)Math.Max(total, 0);
        }
        #endregion

        #region Heap
        private static void Push(List<Candidate> heap, float cost, int from, int to, int[] versions)
        {
            heap.Add(new Candidate { Cost = cost, From = from, To = to, FromVersion = versions[from],
                ToVersion = versions[to] });
            int index = heap.Count - 1;
            while (index > 0)
            {
                int parent = (index - 1) / 2;
                if (heap[parent].Cost <= heap[index].Cost) break;

                (heap[parent], heap[index]) = (heap[index], heap[parent]);
                index = parent;
            }
        }

        private static Candidate Pop(List<Candidate> heap)
        {
            Candidate top = heap[0];
            int last = heap.Count - 1;
            heap[0] = heap[last];
            heap.RemoveAt(last);
            int index = 0;
            while (true)
            {
                int left = index * 2 + 1;
                if (left >= heap.Count) break;

                int smallest = left + 1 < heap.Count && heap[left + 1].Cost < heap[left].Cost ? left + 1 : left;
                if (heap[index].Cost <= heap[smallest].Cost) break;

                (heap[index], heap[smallest]) = (heap[smallest], heap[index]);
                index = smallest;
            }
            return top;
        }
        #endregion
    }
}
