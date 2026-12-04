using System;
using System.Collections.Generic;
using UnityEngine;

namespace LoogaSoft.VirtualGeometry.Editor
{
    /// <summary>
    /// Triangulates a simple polygon with holes by ear clipping. Each hole joins the outer ring through a bridge to a
    /// visible outer vertex, then the joined ring is clipped. The triangles are counterclockwise.
    /// </summary>
    public static class VgPolygonTriangulator
    {
        private const float Epsilon = 1e-12f;

        /// <summary>
        /// Adds the triangles of a polygon: its points to <paramref name="points"/> and three indices into it for each
        /// triangle to <paramref name="triangles"/>. Returns the number of triangles.
        /// </summary>
        public static int Triangulate(IReadOnlyList<Vector2> outer, IReadOnlyList<List<Vector2>> holes,
            List<Vector2> points, List<int> triangles)
        {
            if (outer == null || outer.Count < 3) return 0;

            int first = points.Count;
            var ring = new List<int>();
            AddRing(outer, true, points, ring);
            var holeRings = new List<List<int>>();
            if (holes != null)
            {
                foreach (List<Vector2> hole in holes)
                {
                    if (hole == null || hole.Count < 3) continue;

                    var holeRing = new List<int>();
                    AddRing(hole, false, points, holeRing);
                    holeRings.Add(holeRing);
                }
            }
            // Join the holes from the rightmost one, so each bridge goes to the outer ring or to a joined hole.
            holeRings.Sort((a, b) => MaxX(points, b).CompareTo(MaxX(points, a)));
            for (int index = 0; index < holeRings.Count; index++)
            {
                Bridge(points, ring, holeRings, index);
            }
            int before = triangles.Count;
            ClipEars(points, ring, triangles);
            return (triangles.Count - before) / 3;
        }

        // Adds the points of a ring in the wanted direction (outer counterclockwise, hole clockwise).
        private static void AddRing(IReadOnlyList<Vector2> source, bool counterclockwise, List<Vector2> points,
            List<int> ring)
        {
            bool reverse = VgLeafOutline.SignedArea(source) > 0f != counterclockwise;
            for (int index = 0; index < source.Count; index++)
            {
                int sourceIndex = reverse ? source.Count - 1 - index : index;
                ring.Add(points.Count);
                points.Add(source[sourceIndex]);
            }
        }

        private static float MaxX(List<Vector2> points, List<int> ring)
        {
            float max = float.MinValue;
            foreach (int index in ring)
            {
                max = Math.Max(max, points[index].x);
            }
            return max;
        }

        // Joins a hole to the ring: from its rightmost vertex to the nearest ring vertex that a straight bridge reaches
        // without crossing an edge of the ring or of a hole.
        private static void Bridge(List<Vector2> points, List<int> ring, List<List<int>> holes, int holeIndex)
        {
            List<int> hole = holes[holeIndex];
            int start = 0;
            for (int index = 1; index < hole.Count; index++)
            {
                if (points[hole[index]].x > points[hole[start]].x) start = index;
            }
            Vector2 from = points[hole[start]];
            var candidates = new List<int>();
            for (int index = 0; index < ring.Count; index++)
            {
                candidates.Add(index);
            }
            candidates.Sort((a, b) => (points[ring[a]] - from).sqrMagnitude.CompareTo((points[ring[b]] - from).sqrMagnitude));
            int target = candidates.Count > 0 ? candidates[0] : -1;
            foreach (int candidate in candidates)
            {
                Vector2 to = points[ring[candidate]];
                if (!CrossesRing(points, ring, from, to) && !CrossesHoles(points, holes, holeIndex, from, to))
                {
                    target = candidate;
                    break;
                }
            }
            if (target < 0) return;

            // Ring: ..., target, hole from start around back to start, target, ...
            var joined = new List<int>(hole.Count + 2);
            for (int index = 0; index <= hole.Count; index++)
            {
                joined.Add(hole[(start + index) % hole.Count]);
            }
            joined.Add(ring[target]);
            ring.InsertRange(target + 1, joined);
        }

        private static bool CrossesRing(List<Vector2> points, List<int> ring, Vector2 from, Vector2 to)
        {
            for (int index = 0; index < ring.Count; index++)
            {
                if (SegmentsCross(from, to, points[ring[index]], points[ring[(index + 1) % ring.Count]])) return true;
            }
            return false;
        }

        // Holes not yet joined (including the one being joined) block a bridge.
        private static bool CrossesHoles(List<Vector2> points, List<List<int>> holes, int fromHole, Vector2 from,
            Vector2 to)
        {
            for (int holeIndex = fromHole; holeIndex < holes.Count; holeIndex++)
            {
                if (CrossesRing(points, holes[holeIndex], from, to)) return true;
            }
            return false;
        }

        // True when two segments cross at a point that is not an end point of both.
        private static bool SegmentsCross(Vector2 a, Vector2 b, Vector2 c, Vector2 d)
        {
            if (a == c || a == d || b == c || b == d) return false;

            float d1 = Cross(b - a, c - a);
            float d2 = Cross(b - a, d - a);
            float d3 = Cross(d - c, a - c);
            float d4 = Cross(d - c, b - c);
            return d1 * d2 < 0f && d3 * d4 < 0f;
        }

        // Ear clipping of a counterclockwise ring that can repeat points (the bridges).
        private static void ClipEars(List<Vector2> points, List<int> ring, List<int> triangles)
        {
            var remaining = new List<int>(ring);
            int cursor = 0;
            int failures = 0;
            // Each clip removes one vertex; the guard stops a ring that has no ear (bad input).
            while (remaining.Count > 3 && failures <= remaining.Count)
            {
                int count = remaining.Count;
                int previous = remaining[(cursor + count - 1) % count];
                int current = remaining[cursor % count];
                int next = remaining[(cursor + 1) % count];
                Vector2 a = points[previous];
                Vector2 b = points[current];
                Vector2 c = points[next];
                float turn = Cross(b - a, c - b);
                float scale = (b - a).magnitude * (c - b).magnitude;
                if (Mathf.Abs(turn) <= 1e-6f * scale + Epsilon)
                {
                    // A repeated vertex, a straight vertex or a zero-width spike: drop it without a triangle.
                    remaining.RemoveAt(cursor % count);
                    cursor = Math.Max(0, (cursor % count) - 1);
                    failures = 0;
                    continue;
                }
                if (turn > 0f && IsEar(points, remaining, previous, current, next, a, b, c))
                {
                    triangles.Add(previous);
                    triangles.Add(current);
                    triangles.Add(next);
                    remaining.RemoveAt(cursor % count);
                    cursor = Math.Max(0, (cursor % count) - 1);
                    failures = 0;
                    continue;
                }
                cursor = (cursor + 1) % count;
                failures++;
            }
            if (remaining.Count == 3 && Cross(points[remaining[1]] - points[remaining[0]],
                    points[remaining[2]] - points[remaining[1]]) > Epsilon)
            {
                triangles.Add(remaining[0]);
                triangles.Add(remaining[1]);
                triangles.Add(remaining[2]);
            }
        }

        // An ear has no other ring vertex inside or on it. Vertices at the same position as a corner (bridge copies)
        // do not count.
        private static bool IsEar(List<Vector2> points, List<int> ring, int previous, int current, int next, Vector2 a,
            Vector2 b, Vector2 c)
        {
            foreach (int index in ring)
            {
                if (index == previous || index == current || index == next) continue;

                Vector2 point = points[index];
                if (point == a || point == b || point == c) continue;
                if (Cross(b - a, point - a) >= 0f && Cross(c - b, point - b) >= 0f && Cross(a - c, point - c) >= 0f)
                {
                    return false;
                }
            }
            return true;
        }

        private static float Cross(Vector2 a, Vector2 b)
        {
            return a.x * b.y - a.y * b.x;
        }
    }
}
