using System;
using System.Collections.Generic;
using Unity.Mathematics;
using UnityEngine;

namespace LoogaSoft.VirtualGeometry
{
    /// <summary>
    /// The coarse levels of an assembly part above its cluster levels (USER U-F23, as the Unreal Nanite "Preserve Area"
    /// option for foliage). Each level halves the triangles of the level before with no topology limits: small pieces
    /// vanish, holes close and the card edges move. Then the outline moves out (or in) by one distance, so each level
    /// keeps the leaf area of the part.
    /// </summary>
    /// <remarks>
    /// Parts are flat: card space, z = 0 (<see cref="VgAssemblyPart"/>). The error of a level is the two-sided mean
    /// distance between its leaf shape and the source part (USER 12-02, closer to the Nanite quadric error with Preserve
    /// Area than the largest distance): the larger of the mean distance from the source to the level and from the level
    /// to the source, over the samples where the shapes differ (outside the other shape), so the error is the typical
    /// width of the change and an unchanged area does not dilute it (a filled gap of a few pixels must count, however
    /// small its share of the card). The samples are the centres of an even split of each triangle into parts of about
    /// the mean source triangle area, weighted by their area. A vanished piece counts with its distance to the nearest
    /// kept leaf, a closed hole with the distance to its rim. A level first simplifies by edge collapse with prune
    /// (meshoptimizer); when that makes no progress, by vertex clustering (sloppy), which also closes holes and joins
    /// pieces. The levels end when neither makes progress.
    /// </remarks>
    internal static class VgPartLevels
    {
        /// <summary>The levels of one part, finest first.</summary>
        public sealed class Result
        {
            /// <summary>The part positions (card space), the source vertices first, then the moved outline copies.</summary>
            public readonly List<Vector2> Positions = new();

            /// <summary>
            /// For each of the <see cref="Positions"/>: the source vertex that it was moved from (itself for a source
            /// vertex), so a moved vertex can take the source UV0 plus its offset.
            /// </summary>
            public readonly List<int> Origins = new();

            /// <summary>The triangles of each level (indices into <see cref="Positions"/>).</summary>
            public readonly List<int[]> Triangles = new();

            /// <summary>The error of each level against the source part (card space), never below the level before.</summary>
            public readonly List<float> Errors = new();
        }

        // The steps of the outline distance search (Newton steps on area = area + perimeter x distance).
        private const int GrowSteps = 4;

        /// <summary>Builds the coarse levels of a part.</summary>
        /// <param name="weights">The part vertices (card space).</param>
        /// <param name="indices">The part triangles.</param>
        /// <param name="settings">The reduction of a level and the smallest progress (as the cluster levels).</param>
        public static Result Build(Vector2[] weights, int[] indices, ClusterDagSettings settings)
        {
            var result = new Result();
            result.Positions.AddRange(weights);
            for (int vertex = 0; vertex < weights.Length; vertex++)
            {
                result.Origins.Add(vertex);
            }
            double sourceArea = Area(result.Positions, indices);
            if (sourceArea <= 0.0) return result;

            float sampleArea = (float)(sourceArea / (indices.Length / 3));
            float sourceRadius = Radius(result.Positions, indices);
            int[] current = indices;
            float error = 0f;
            while (current.Length > 3)
            {
                int count = current.Length / 3;
                int target = Math.Max(1, (int)Math.Round(count * settings.GroupReduction));
                float3[] points = Points(result.Positions);
                int[] level = Oriented(result.Positions, ClusterSimplifier.SimplifyFree(points, current, target,
                    false));
                if (level.Length / 3 > count * settings.MinimumProgress)
                {
                    level = Oriented(result.Positions, ClusterSimplifier.SimplifyFree(points, current, target,
                        true));
                }
                if (level.Length == 0 || level.Length / 3 > count * settings.MinimumProgress) break;

                level = Grow(result.Positions, result.Origins, level, sourceArea, sourceRadius);
                error = Mathf.Max(error, Mathf.Max(MeanDistance(result.Positions, indices, level, sampleArea),
                    MeanDistance(result.Positions, level, indices, sampleArea)));
                result.Triangles.Add(level);
                result.Errors.Add(error);
                current = level;
            }
            return result;
        }

        // The largest distance of a vertex of the triangles from their vertex mean.
        private static float Radius(List<Vector2> positions, int[] triangles)
        {
            var mean = Vector2.zero;
            foreach (int vertex in triangles)
            {
                mean += positions[vertex];
            }
            mean /= Math.Max(1, triangles.Length);
            float radius = 0f;
            foreach (int vertex in triangles)
            {
                radius = Mathf.Max(radius, (positions[vertex] - mean).magnitude);
            }
            return radius;
        }

        private static float3[] Points(List<Vector2> positions)
        {
            var points = new float3[positions.Count];
            for (int vertex = 0; vertex < points.Length; vertex++)
            {
                points[vertex] = new float3(positions[vertex].x, positions[vertex].y, 0f);
            }
            return points;
        }

        private static double SignedArea(List<Vector2> positions, int a, int b, int c)
        {
            Vector2 p0 = positions[a];
            Vector2 e1 = positions[b] - p0;
            Vector2 e2 = positions[c] - p0;
            return 0.5 * ((double)e1.x * e2.y - (double)e1.y * e2.x);
        }

        // The area of the triangles (overlaps count twice).
        private static double Area(List<Vector2> positions, int[] triangles)
        {
            double area = 0.0;
            for (int corner = 0; corner < triangles.Length; corner += 3)
            {
                area += Math.Abs(SignedArea(positions, triangles[corner], triangles[corner + 1], triangles[corner + 2]));
            }
            return area;
        }

        // The counterclockwise triangles, as the part (VgAssemblyPart). A degenerate triangle goes, and so does a
        // reversed one: vertex clustering can fold a triangle over its neighbours (they cover that area already), and it
        // would show its back face.
        private static int[] Oriented(List<Vector2> positions, int[] triangles)
        {
            var kept = new List<int>(triangles.Length);
            for (int corner = 0; corner < triangles.Length; corner += 3)
            {
                if (SignedArea(positions, triangles[corner], triangles[corner + 1], triangles[corner + 2]) <= 0.0) continue;

                kept.Add(triangles[corner]);
                kept.Add(triangles[corner + 1]);
                kept.Add(triangles[corner + 2]);
            }
            return kept.ToArray();
        }

        // Moves the outline (edges of one triangle) out along its normals by one distance, with mitred corners, until the
        // area of the triangles is the target. The moved vertices are new positions; returns the triangles with them.
        // The outline distance stays within the size of the source part (radius), so a level that lost most of its area
        // keeps a bounded shape instead of the full area.
        private static int[] Grow(List<Vector2> positions, List<int> origins, int[] triangles, double targetArea,
            float radius)
        {
            // Vertices of one position are one outline point.
            var pointOf = new Dictionary<Vector2, int>();
            var points = new List<Vector2>();
            var pointOrigin = new List<int>();
            var cornerPoint = new int[triangles.Length];
            for (int corner = 0; corner < triangles.Length; corner++)
            {
                Vector2 position = positions[triangles[corner]];
                if (!pointOf.TryGetValue(position, out int point))
                {
                    point = points.Count;
                    pointOf.Add(position, point);
                    points.Add(position);
                    pointOrigin.Add(origins[triangles[corner]]);
                }
                cornerPoint[corner] = point;
            }
            var edgeUses = new Dictionary<long, int>();
            for (int corner = 0; corner < triangles.Length; corner++)
            {
                long key = EdgeKey(cornerPoint[corner], cornerPoint[corner - corner % 3 + (corner + 1) % 3]);
                edgeUses[key] = edgeUses.TryGetValue(key, out int uses) ? uses + 1 : 1;
            }

            // The outward unit normals of the outline edges at each point (a point on two outline edges gets two).
            var first = new Vector2[points.Count];
            var second = new Vector2[points.Count];
            var normalCount = new int[points.Count];
            double perimeter = 0.0;
            for (int corner = 0; corner < triangles.Length; corner++)
            {
                int next = corner - corner % 3 + (corner + 1) % 3;
                int a = cornerPoint[corner];
                int b = cornerPoint[next];
                if (edgeUses[EdgeKey(a, b)] != 1) continue;

                Vector2 direction = points[b] - points[a];
                float length = direction.magnitude;
                if (length <= 0f) continue;

                // Counterclockwise triangles lie left of their edges: the outward normal is the right normal.
                int start = corner - corner % 3;
                double winding = SignedArea(positions, triangles[start], triangles[start + 1], triangles[start + 2]);
                var normal = new Vector2(direction.y, -direction.x) / length;
                if (winding < 0.0) normal = -normal;
                perimeter += length;
                AddNormal(a, normal, first, second, normalCount);
                AddNormal(b, normal, first, second, normalCount);
            }
            if (perimeter <= 0.0) return triangles;

            // The offset of each point for distance 1: the mitre of its two edge normals, at most 2 (a sharp corner).
            var offsets = new Vector2[points.Count];
            for (int point = 0; point < points.Count; point++)
            {
                if (normalCount[point] == 0) continue;

                Vector2 sum = normalCount[point] == 1 ? first[point] : first[point] + second[point];
                float denominator = normalCount[point] == 1 ? 1f : 1f + Vector2.Dot(first[point], second[point]);
                Vector2 mitre = denominator > 1e-6f ? sum / denominator : first[point];
                offsets[point] = Vector2.ClampMagnitude(mitre, 2f);
            }

            var moved = new List<Vector2>(points);
            double distance = 0.0;
            for (int step = 0; step < GrowSteps; step++)
            {
                for (int point = 0; point < points.Count; point++)
                {
                    moved[point] = points[point] + offsets[point] * (float)distance;
                }
                double area = 0.0;
                for (int corner = 0; corner < triangles.Length; corner += 3)
                {
                    area += Math.Abs(SignedArea(moved, cornerPoint[corner], cornerPoint[corner + 1], cornerPoint[corner + 2]));
                }
                distance = Math.Clamp(distance + (targetArea - area) / perimeter, -radius, radius);
            }
            for (int point = 0; point < points.Count; point++)
            {
                moved[point] = points[point] + offsets[point] * (float)distance;
            }

            // New positions for the moved outline points.
            var newIndex = new int[points.Count];
            for (int point = 0; point < points.Count; point++)
            {
                if (normalCount[point] == 0 || offsets[point] == Vector2.zero)
                {
                    newIndex[point] = -1;
                    continue;
                }
                newIndex[point] = positions.Count;
                positions.Add(moved[point]);
                origins.Add(pointOrigin[point]);
            }
            var grown = new int[triangles.Length];
            for (int corner = 0; corner < triangles.Length; corner++)
            {
                int point = cornerPoint[corner];
                grown[corner] = newIndex[point] >= 0 ? newIndex[point] : triangles[corner];
            }
            return Oriented(positions, grown);
        }

        private static void AddNormal(int point, Vector2 normal, Vector2[] first, Vector2[] second, int[] count)
        {
            if (count[point] == 0)
            {
                first[point] = normal;
            }
            else if (count[point] == 1)
            {
                second[point] = normal;
            }
            else
            {
                first[point] += normal;
            }
            count[point]++;
        }

        private static long EdgeKey(int a, int b)
        {
            return a < b ? (long)a << 32 | (uint)b : (long)b << 32 | (uint)a;
        }

        // The most splits of a triangle edge for the samples (a triangle gives at most this squared samples).
        private const int MaximumSplits = 32;

        // The area-weighted mean distance from one shape to the triangles of the other shape over the samples outside
        // them (0 when none is outside). Each triangle splits evenly into n x n parts of about sampleArea; the part
        // centres are the samples.
        private static float MeanDistance(List<Vector2> positions, int[] from, int[] to, float sampleArea)
        {
            double sum = 0.0;
            double weight = 0.0;
            for (int corner = 0; corner < from.Length; corner += 3)
            {
                float3 a = Point(positions, from[corner]);
                float3 b = Point(positions, from[corner + 1]);
                float3 c = Point(positions, from[corner + 2]);
                float area = 0.5f * math.length(math.cross(b - a, c - a));
                if (area <= 0f) continue;

                int splits = math.clamp((int)math.ceil(math.sqrt(area / sampleArea)), 1, MaximumSplits);
                float partArea = area / (splits * splits);
                float3 stepB = (b - a) / splits;
                float3 stepC = (c - a) / splits;
                for (int row = 0; row < splits; row++)
                {
                    for (int column = 0; column < splits - row; column++)
                    {
                        // The upright part and, when it exists, the inverted part next to it.
                        float3 corner0 = a + stepB * row + stepC * column;
                        AddSample(positions, corner0 + (stepB + stepC) / 3f, to, partArea, ref sum, ref weight);
                        if (column + row + 1 >= splits) continue;

                        AddSample(positions, corner0 + (stepB + stepC) * (2f / 3f), to, partArea, ref sum, ref weight);
                    }
                }
            }
            return weight > 0.0 ? (float)(sum / weight) : 0f;
        }

        // Adds a sample outside the triangles (its distance, weighted by its area).
        private static void AddSample(List<Vector2> positions, float3 point, int[] triangles, float area, ref double sum,
            ref double weight)
        {
            float distance = math.sqrt(Nearest(positions, point, triangles));
            if (distance <= 0f) return;

            sum += area * distance;
            weight += area;
        }

        // The squared distance from a point to the nearest triangle.
        private static float Nearest(List<Vector2> positions, float3 point, int[] triangles)
        {
            float nearest = float.MaxValue;
            for (int corner = 0; corner < triangles.Length && nearest > 0f; corner += 3)
            {
                nearest = math.min(nearest, ClusterSimplifier.PointTriangleDistanceSquared(point,
                    Point(positions, triangles[corner]), Point(positions, triangles[corner + 1]),
                    Point(positions, triangles[corner + 2])));
            }
            return nearest;
        }

        private static float3 Point(List<Vector2> positions, int vertex)
        {
            return new float3(positions[vertex].x, positions[vertex].y, 0f);
        }
    }
}
