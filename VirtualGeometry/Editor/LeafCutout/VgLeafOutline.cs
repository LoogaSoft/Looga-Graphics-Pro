using System;
using System.Collections.Generic;
using UnityEngine;

namespace LoogaSoft.VirtualGeometry.Editor
{
    /// <summary>A leaf outline in UV space: an outer ring (counterclockwise) and the rings of its holes (clockwise).</summary>
    public sealed class VgLeafPolygon
    {
        public readonly List<Vector2> Outer = new();
        public readonly List<List<Vector2>> Holes = new();
    }

    /// <summary>
    /// Traces the leaf outlines of an alpha-masked card triangle: the region where the texture alpha passes the cutoff,
    /// inside the UV triangle of the card. The outline is the iso line of the alpha at the cutoff between texel centers,
    /// as a bilinear sampler sees it. At the triangle edges the outline follows the edge, so two triangles of a card
    /// meet at their shared edge: an outline point near a triangle corner moves onto the corner and a point near an
    /// edge onto the edge, and an edge run keeps only its two end points. A fully covered shared edge then has the same
    /// two vertices (its corners) in both triangles, without the T-junctions that open as cracks (as Unreal Nanite
    /// needs watertight source geometry).
    /// </summary>
    public static class VgLeafOutline
    {
        // The edge term of the traced field, per texel of distance into the triangle. The outline follows the alpha
        // where the alpha term is smaller, and the triangle edge where the edge term is smaller.
        private const float EdgeTermPerTexel = 0.25f;

        // Outline points nearer than this to a triangle edge move onto the edge, in texels. The marching squares cut a
        // triangle corner by up to about one cell diagonal, so the points of that cut move onto the corner.
        private const float CardSnapTexels = 1.5f;

        // The most samples of one traced region (about 4096 x 4096 texels).
        private const int MaximumSamples = 1 << 24;

        /// <summary>
        /// The leaf outlines of a card triangle.
        /// </summary>
        /// <param name="mask">The alpha of the leaf texture.</param>
        /// <param name="cutoff">The alpha cutoff of the material.</param>
        /// <param name="tolerance">The largest distance of a simplified outline from the traced outline, in texels.</param>
        /// <param name="minimumArea">Outlines and holes with less area are dropped, in square texels.</param>
        public static List<VgLeafPolygon> Trace(VgLeafMask mask, float cutoff, Vector2 uv0, Vector2 uv1, Vector2 uv2,
            float tolerance, float minimumArea)
        {
            if (mask == null) return new List<VgLeafPolygon>();

            List<List<Vector2>> rings = TraceRings(mask, cutoff, uv0, uv1, uv2);
            Vector2 size = new(mask.Width, mask.Height);
            Vector2[] card = { uv0 * size - Vector2.one * 0.5f, uv1 * size - Vector2.one * 0.5f,
                uv2 * size - Vector2.one * 0.5f };
            return Polygons(rings, size, tolerance, minimumArea, card);
        }

        /// <summary>
        /// The traced outline rings of a card triangle in texel-center space (texel (i, j) at (i, j)), before
        /// simplification: counterclockwise outlines and clockwise holes. <see cref="Polygons"/> simplifies them.
        /// </summary>
        public static List<List<Vector2>> TraceRings(VgLeafMask mask, float cutoff, Vector2 uv0, Vector2 uv1,
            Vector2 uv2)
        {
            if (mask == null) return new List<List<Vector2>>();

            // Texel-center space: texel (i, j) has its center at (i, j).
            Vector2 size = new(mask.Width, mask.Height);
            Vector2 t0 = uv0 * size - Vector2.one * 0.5f;
            Vector2 t1 = uv1 * size - Vector2.one * 0.5f;
            Vector2 t2 = uv2 * size - Vector2.one * 0.5f;
            float twiceArea = Cross(t1 - t0, t2 - t0);
            if (Mathf.Abs(twiceArea) < 1e-3f) return new List<List<Vector2>>();

            int x0 = Mathf.FloorToInt(Mathf.Min(t0.x, Mathf.Min(t1.x, t2.x))) - 2;
            int y0 = Mathf.FloorToInt(Mathf.Min(t0.y, Mathf.Min(t1.y, t2.y))) - 2;
            int x1 = Mathf.CeilToInt(Mathf.Max(t0.x, Mathf.Max(t1.x, t2.x))) + 2;
            int y1 = Mathf.CeilToInt(Mathf.Max(t0.y, Mathf.Max(t1.y, t2.y))) + 2;
            int columns = x1 - x0 + 1;
            int rows = y1 - y0 + 1;
            if ((long)columns * rows > MaximumSamples) return new List<List<Vector2>>();

            float[] field = SampleField(mask, cutoff, t0, t1, t2, twiceArea > 0f, x0, y0, columns, rows);
            return TraceRings(field, columns, rows, x0, y0);
        }

        /// <summary>
        /// The leaf polygons in UV space from traced rings (<see cref="TraceRings"/>): simplified to the tolerance (in
        /// texels), without rings of less than the minimum area (in square texels), holes in their outlines.
        /// </summary>
        public static List<VgLeafPolygon> Polygons(List<List<Vector2>> rings, Vector2 size, float tolerance,
            float minimumArea)
        {
            return Polygons(rings, size, tolerance, minimumArea, null);
        }

        // The card is the triangle in texel-center space, or null: the outlines then keep their traced points.
        private static List<VgLeafPolygon> Polygons(List<List<Vector2>> rings, Vector2 size, float tolerance,
            float minimumArea, Vector2[] card)
        {
            var polygons = new List<VgLeafPolygon>();
            var outers = new List<(List<Vector2> Ring, float Area)>();
            var holes = new List<List<Vector2>>();
            foreach (List<Vector2> ring in rings)
            {
                List<Vector2> simplified = Simplify(ring, tolerance);
                if (simplified.Count < 3) continue;

                float area = SignedArea(simplified);
                // Holes stay inside: only the outlines reach the triangle edges.
                if (card != null && area > 0f)
                {
                    simplified = SnapToCard(simplified, card);
                    if (simplified.Count < 3) continue;

                    area = SignedArea(simplified);
                    if (area <= 0f) continue;
                }
                if (Mathf.Abs(area) < minimumArea) continue;

                if (area > 0f)
                {
                    outers.Add((simplified, area));
                }
                else
                {
                    holes.Add(simplified);
                }
            }
            var byOuter = new Dictionary<int, VgLeafPolygon>();
            for (int index = 0; index < outers.Count; index++)
            {
                byOuter[index] = new VgLeafPolygon();
                byOuter[index].Outer.AddRange(ToUv(outers[index].Ring, size));
            }
            foreach (List<Vector2> hole in holes)
            {
                int owner = SmallestContaining(outers, hole[0]);
                if (owner >= 0)
                {
                    byOuter[owner].Holes.Add(ToUv(hole, size));
                }
            }
            for (int index = 0; index < outers.Count; index++)
            {
                polygons.Add(byOuter[index]);
            }
            return polygons;
        }

        /// <summary>The signed area of a ring (positive when counterclockwise).</summary>
        public static float SignedArea(IReadOnlyList<Vector2> ring)
        {
            float area = 0f;
            for (int index = 0; index < ring.Count; index++)
            {
                Vector2 a = ring[index];
                Vector2 b = ring[(index + 1) % ring.Count];
                area += a.x * b.y - b.x * a.y;
            }
            return area * 0.5f;
        }

        /// <summary>The area of a UV triangle where the alpha passes the cutoff, in square texels (texel centers).</summary>
        public static int AlphaArea(VgLeafMask mask, float cutoff, Vector2 uv0, Vector2 uv1, Vector2 uv2)
        {
            Vector2 size = new(mask.Width, mask.Height);
            Vector2 t0 = uv0 * size - Vector2.one * 0.5f;
            Vector2 t1 = uv1 * size - Vector2.one * 0.5f;
            Vector2 t2 = uv2 * size - Vector2.one * 0.5f;
            float twiceArea = Cross(t1 - t0, t2 - t0);
            if (Mathf.Abs(twiceArea) < 1e-3f) return 0;

            int x0 = Mathf.FloorToInt(Mathf.Min(t0.x, Mathf.Min(t1.x, t2.x)));
            int y0 = Mathf.FloorToInt(Mathf.Min(t0.y, Mathf.Min(t1.y, t2.y)));
            int x1 = Mathf.CeilToInt(Mathf.Max(t0.x, Mathf.Max(t1.x, t2.x)));
            int y1 = Mathf.CeilToInt(Mathf.Max(t0.y, Mathf.Max(t1.y, t2.y)));
            int count = 0;
            for (int y = y0; y <= y1; y++)
            {
                for (int x = x0; x <= x1; x++)
                {
                    if (EdgeDistance(new Vector2(x, y), t0, t1, t2, twiceArea > 0f) >= 0f && mask.Alpha(x, y) >= cutoff)
                    {
                        count++;
                    }
                }
            }
            return count;
        }

        #region Field
        // The traced field at the texel centers of the region: min(alpha - cutoff, edge term). The border samples are
        // outside the triangle, so every outline is a closed ring.
        private static float[] SampleField(VgLeafMask mask, float cutoff, Vector2 t0, Vector2 t1, Vector2 t2,
            bool counterclockwise, int x0, int y0, int columns, int rows)
        {
            var field = new float[columns * rows];
            for (int row = 0; row < rows; row++)
            {
                for (int column = 0; column < columns; column++)
                {
                    var point = new Vector2(x0 + column, y0 + row);
                    float edge = EdgeDistance(point, t0, t1, t2, counterclockwise) * EdgeTermPerTexel;
                    float alpha = edge > -1f ? mask.Alpha(x0 + column, y0 + row) - cutoff : -1f;
                    float value = Mathf.Min(alpha, edge);
                    // A sample exactly on the iso line counts as outside, so each crossing is between two samples.
                    field[column + columns * row] = value == 0f ? -1e-6f : value;
                }
            }
            return field;
        }

        // The signed distance of a point into the triangle (positive inside), in texels.
        private static float EdgeDistance(Vector2 point, Vector2 t0, Vector2 t1, Vector2 t2, bool counterclockwise)
        {
            // The sign turns each edge side positive inside, then the nearest edge gives the distance.
            float sign = counterclockwise ? 1f : -1f;
            return Mathf.Min(EdgeSide(point, t0, t1) * sign,
                Mathf.Min(EdgeSide(point, t1, t2) * sign, EdgeSide(point, t2, t0) * sign));
        }

        private static float EdgeSide(Vector2 point, Vector2 a, Vector2 b)
        {
            Vector2 edge = b - a;
            float length = edge.magnitude;
            return length > 1e-6f ? Cross(edge, point - a) / length : 0f;
        }
        #endregion

        #region Rings
        // The cell edges, by corner: corners 0 (x, y), 1 (x + 1, y), 2 (x + 1, y + 1), 3 (x, y + 1); edges 0 bottom
        // (0-1), 1 right (1-2), 2 top (2-3), 3 left (3-0). Each pair of an inside-outside case cuts the cell.
        private static readonly int[][] CasePairs =
        {
            new int[0], new[] { 3, 0 }, new[] { 0, 1 }, new[] { 3, 1 }, new[] { 1, 2 }, null, new[] { 0, 2 },
            new[] { 3, 2 }, new[] { 2, 3 }, new[] { 0, 2 }, null, new[] { 1, 2 }, new[] { 3, 1 }, new[] { 0, 1 },
            new[] { 3, 0 }, new int[0]
        };

        // Marching squares: each crossing point gets an id from its cell edge, and each segment links two crossings
        // with the inside on its left. The links form closed rings: counterclockwise outlines and clockwise holes.
        private static List<List<Vector2>> TraceRings(float[] field, int columns, int rows, int x0, int y0)
        {
            var next = new Dictionary<int, int>();
            var points = new Dictionary<int, Vector2>();
            Span<float> values = stackalloc float[4];
            Span<int> pairs = stackalloc int[4];
            for (int y = 0; y < rows - 1; y++)
            {
                for (int x = 0; x < columns - 1; x++)
                {
                    values[0] = field[x + columns * y];
                    values[1] = field[x + 1 + columns * y];
                    values[2] = field[x + 1 + columns * (y + 1)];
                    values[3] = field[x + columns * (y + 1)];
                    int code = (values[0] > 0f ? 1 : 0) | (values[1] > 0f ? 2 : 0) | (values[2] > 0f ? 4 : 0) |
                        (values[3] > 0f ? 8 : 0);
                    int pairCount = CellPairs(code, values, pairs);
                    for (int pair = 0; pair < pairCount; pair += 2)
                    {
                        int a = EdgeId(x, y, pairs[pair], columns);
                        int b = EdgeId(x, y, pairs[pair + 1], columns);
                        Vector2 pointA = EdgePoint(x, y, pairs[pair], values, x0, y0);
                        Vector2 pointB = EdgePoint(x, y, pairs[pair + 1], values, x0, y0);
                        points[a] = pointA;
                        points[b] = pointB;
                        // Edge k goes from corner k to corner k + 1 (counterclockwise). The segment starts on the edge
                        // whose first corner is inside, so the inside is on its left.
                        if (values[pairs[pair]] > 0f)
                        {
                            next[a] = b;
                        }
                        else
                        {
                            next[b] = a;
                        }
                    }
                }
            }
            var rings = new List<List<Vector2>>();
            var visited = new HashSet<int>();
            foreach (int start in next.Keys)
            {
                if (visited.Contains(start)) continue;

                var ring = new List<Vector2>();
                int current = start;
                // A ring visits each crossing once, so the walk ends after at most all crossings.
                for (int step = 0; step <= next.Count; step++)
                {
                    if (!visited.Add(current)) break;

                    ring.Add(points[current]);
                    if (!next.TryGetValue(current, out current)) break;
                }
                if (ring.Count >= 3)
                {
                    rings.Add(ring);
                }
            }
            return rings;
        }

        // The edge pairs of a cell case; the saddle cases use the cell center to choose the pairs.
        private static int CellPairs(int code, ReadOnlySpan<float> values, Span<int> pairs)
        {
            if (code == 5 || code == 10)
            {
                bool centerInside = (values[0] + values[1] + values[2] + values[3]) * 0.25f > 0f;
                // Code 5: corners 0 and 2 inside. Connected through the center: cut corners 1 and 3, else 0 and 2.
                bool cutOdd = code == 5 ? centerInside : !centerInside;
                if (cutOdd)
                {
                    pairs[0] = 0; pairs[1] = 1; pairs[2] = 2; pairs[3] = 3;
                }
                else
                {
                    pairs[0] = 3; pairs[1] = 0; pairs[2] = 1; pairs[3] = 2;
                }
                return 4;
            }
            int[] casePairs = CasePairs[code];
            for (int index = 0; index < casePairs.Length; index++)
            {
                pairs[index] = casePairs[index];
            }
            return casePairs.Length;
        }

        // The id of a cell edge: horizontal edges even, vertical edges odd, from the lower or left sample.
        private static int EdgeId(int x, int y, int edge, int columns)
        {
            return edge switch
            {
                0 => (x + columns * y) * 2,
                2 => (x + columns * (y + 1)) * 2,
                3 => (x + columns * y) * 2 + 1,
                _ => (x + 1 + columns * y) * 2 + 1
            };
        }

        // The crossing point on a cell edge by linear interpolation of the field.
        private static Vector2 EdgePoint(int x, int y, int edge, ReadOnlySpan<float> values, int x0, int y0)
        {
            (int a, int b) = edge switch
            {
                0 => (0, 1),
                1 => (1, 2),
                2 => (3, 2),
                _ => (0, 3)
            };
            float t = values[a] / (values[a] - values[b]);
            Vector2 pointA = new(x0 + x + (a == 1 || a == 2 ? 1 : 0), y0 + y + (a >= 2 ? 1 : 0));
            Vector2 pointB = new(x0 + x + (b == 1 || b == 2 ? 1 : 0), y0 + y + (b >= 2 ? 1 : 0));
            return Vector2.Lerp(pointA, pointB, Mathf.Clamp01(t));
        }
        #endregion

        #region Card edges
        // Moves the points of an outline near a triangle corner onto the corner and the points near an edge onto the
        // edge, then removes the points inside an edge run (the run keeps its two end points). Edge k goes from corner k
        // to corner k + 1. Each point keeps a bit for each edge it lies on.
        private static List<Vector2> SnapToCard(List<Vector2> ring, Vector2[] card)
        {
            var points = new List<Vector2>(ring.Count);
            var edges = new List<int>(ring.Count);
            foreach (Vector2 point in ring)
            {
                int near = 0;
                for (int edge = 0; edge < 3; edge++)
                {
                    if (SegmentDistance(point, card[edge], card[(edge + 1) % 3]) <= CardSnapTexels) near |= 1 << edge;
                }
                Vector2 snapped = point;
                if (near == 7)
                {
                    // A triangle of a few texels: the nearest corner.
                    int corner = NearestCorner(point, card);
                    snapped = card[corner];
                    near = CornerEdges(corner);
                }
                else if (near == 3 || near == 6 || near == 5)
                {
                    // Edges 0 and 1 meet at corner 1, edges 1 and 2 at corner 2, edges 2 and 0 at corner 0.
                    int corner = near == 3 ? 1 : near == 6 ? 2 : 0;
                    snapped = card[corner];
                }
                else if (near != 0)
                {
                    int edge = near == 1 ? 0 : near == 2 ? 1 : 2;
                    snapped = OnSegment(point, card[edge], card[(edge + 1) % 3]);
                }
                // A point that moves onto the previous point joins it.
                if (points.Count > 0 && points[^1] == snapped)
                {
                    edges[^1] |= near;
                    continue;
                }
                points.Add(snapped);
                edges.Add(near);
            }
            while (points.Count > 1 && points[^1] == points[0])
            {
                edges[0] |= edges[^1];
                points.RemoveAt(points.Count - 1);
                edges.RemoveAt(edges.Count - 1);
            }
            // A point on one edge between two points on the same edge adds nothing but a T-junction.
            bool removed = true;
            while (removed && points.Count > 3)
            {
                removed = false;
                for (int index = 0; index < points.Count && points.Count > 3; index++)
                {
                    int edge = edges[index];
                    if (edge != 1 && edge != 2 && edge != 4) continue;

                    int previous = edges[(index + points.Count - 1) % points.Count];
                    int next = edges[(index + 1) % points.Count];
                    if ((previous & edge) == 0 || (next & edge) == 0) continue;

                    points.RemoveAt(index);
                    edges.RemoveAt(index);
                    index--;
                    removed = true;
                }
            }
            return points;
        }

        private static int NearestCorner(Vector2 point, Vector2[] card)
        {
            int nearest = 0;
            for (int corner = 1; corner < 3; corner++)
            {
                if ((point - card[corner]).sqrMagnitude < (point - card[nearest]).sqrMagnitude) nearest = corner;
            }
            return nearest;
        }

        // The bits of the two edges at a corner: corner k ends edge k - 1 and starts edge k.
        private static int CornerEdges(int corner)
        {
            return (1 << corner) | (1 << ((corner + 2) % 3));
        }

        private static Vector2 OnSegment(Vector2 point, Vector2 a, Vector2 b)
        {
            Vector2 segment = b - a;
            float lengthSquared = segment.sqrMagnitude;
            if (lengthSquared < 1e-12f) return a;

            return a + segment * Mathf.Clamp01(Vector2.Dot(point - a, segment) / lengthSquared);
        }
        #endregion

        #region Simplify
        // Douglas-Peucker on a closed ring: keeps the points that are more than the tolerance away from the simplified
        // line.
        private static List<Vector2> Simplify(List<Vector2> ring, float tolerance)
        {
            int count = ring.Count;
            if (count < 4 || tolerance <= 0f) return new List<Vector2>(ring);

            int far = 0;
            float farDistance = -1f;
            for (int index = 1; index < count; index++)
            {
                float distance = (ring[index] - ring[0]).sqrMagnitude;
                if (distance > farDistance)
                {
                    farDistance = distance;
                    far = index;
                }
            }
            var keep = new bool[count];
            keep[0] = true;
            keep[far] = true;
            var stack = new Stack<(int Start, int End)>();
            stack.Push((0, far));
            stack.Push((far, count));
            while (stack.Count > 0)
            {
                (int start, int end) = stack.Pop();
                Vector2 a = ring[start % count];
                Vector2 b = ring[end % count];
                int worst = -1;
                float worstDistance = tolerance;
                for (int index = start + 1; index < end; index++)
                {
                    float distance = SegmentDistance(ring[index % count], a, b);
                    if (distance > worstDistance)
                    {
                        worstDistance = distance;
                        worst = index;
                    }
                }
                if (worst < 0) continue;

                keep[worst % count] = true;
                stack.Push((start, worst));
                stack.Push((worst, end));
            }
            var simplified = new List<Vector2>();
            for (int index = 0; index < count; index++)
            {
                if (keep[index])
                {
                    simplified.Add(ring[index]);
                }
            }
            return simplified;
        }

        private static float SegmentDistance(Vector2 point, Vector2 a, Vector2 b)
        {
            Vector2 segment = b - a;
            float lengthSquared = segment.sqrMagnitude;
            if (lengthSquared < 1e-12f) return (point - a).magnitude;

            float t = Mathf.Clamp01(Vector2.Dot(point - a, segment) / lengthSquared);
            return (point - (a + segment * t)).magnitude;
        }
        #endregion

        #region Helpers
        private static float Cross(Vector2 a, Vector2 b)
        {
            return a.x * b.y - a.y * b.x;
        }

        private static List<Vector2> ToUv(List<Vector2> ring, Vector2 size)
        {
            var uv = new List<Vector2>(ring.Count);
            foreach (Vector2 point in ring)
            {
                uv.Add(new Vector2((point.x + 0.5f) / size.x, (point.y + 0.5f) / size.y));
            }
            return uv;
        }

        // The outer ring with the least area that contains the point, or -1.
        private static int SmallestContaining(List<(List<Vector2> Ring, float Area)> outers, Vector2 point)
        {
            int best = -1;
            float bestArea = float.MaxValue;
            for (int index = 0; index < outers.Count; index++)
            {
                if (outers[index].Area < bestArea && Contains(outers[index].Ring, point))
                {
                    best = index;
                    bestArea = outers[index].Area;
                }
            }
            return best;
        }

        /// <summary>True when a point is inside a ring (even-odd rule).</summary>
        public static bool Contains(IReadOnlyList<Vector2> ring, Vector2 point)
        {
            bool inside = false;
            for (int index = 0, previous = ring.Count - 1; index < ring.Count; previous = index++)
            {
                Vector2 a = ring[index];
                Vector2 b = ring[previous];
                if ((a.y > point.y) != (b.y > point.y) &&
                    point.x < (b.x - a.x) * (point.y - a.y) / (b.y - a.y) + a.x)
                {
                    inside = !inside;
                }
            }
            return inside;
        }
        #endregion
    }
}
