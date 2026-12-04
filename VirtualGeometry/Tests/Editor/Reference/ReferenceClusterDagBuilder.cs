using System;
using System.Collections.Generic;
using UnityEngine;

namespace LoogaSoft.VirtualGeometry.Tests
{
    /// <summary>
    /// The managed builder of virtual geometry step 1. The parity tests compare the Burst builder with it.
    /// Builds a <see cref="ClusterDag"/> from triangles. Each level groups the clusters of the level below by shared
    /// edges, simplifies each group to about half with its border locked, and splits the result into new clusters.
    /// </summary>
    /// <remarks>
    /// Locked per level: classes that triangles of two groups share, and classes on the open edges of the level surface
    /// (the mesh border, non-manifold edges and the border of root clusters). So every edge that two drawn clusters
    /// share is equal on both sides, for any cut. The builder uses no UnityEditor API and runs in a player too.
    /// </remarks>
    internal static class ReferenceClusterDagBuilder
    {
        /// <summary>Builds the cluster hierarchy.</summary>
        /// <param name="positions">Source vertex positions in object space.</param>
        /// <param name="normals">Source vertex normals. Can be null. Not used by the simplification.</param>
        /// <param name="indices">Triangle indices into the source vertices.</param>
        /// <param name="settings">Cluster and group sizes.</param>
        public static ClusterDag Build(Vector3[] positions, Vector3[] normals, int[] indices, ClusterDagSettings settings)
        {
            return Build(positions, normals, null, indices, settings);
        }

        /// <summary>Builds the cluster hierarchy. The simplification keeps attribute edges longer.</summary>
        /// <param name="positions">Source vertex positions in object space.</param>
        /// <param name="normals">Source vertex normals. Can be null.</param>
        /// <param name="attributes">Source vertex attributes, for example the color. Can be null.</param>
        /// <param name="indices">Triangle indices into the source vertices.</param>
        /// <param name="settings">Cluster and group sizes, attribute weights.</param>
        public static ClusterDag Build(Vector3[] positions, Vector3[] normals, Vector4[] attributes, int[] indices,
            ClusterDagSettings settings)
        {
            if (positions == null) throw new ArgumentNullException(nameof(positions));
            if (indices == null || indices.Length % 3 != 0) throw new ArgumentException("Indices must be triangles.");

            var weld = new ReferenceClusterWeld(positions);
            var clusters = new List<Cluster>();
            var groups = new List<ClusterGroup>();
            var allIndices = new List<int>(indices.Length * 2);
            var clusterIndices = new List<List<int>>();

            var current = new List<int>();
            AddClusters(new List<int>(indices), 0, 0f, Vector4.zero, weld, settings, clusters, clusterIndices, current);
            int level = 0;
            while (current.Count > 1 && level + 1 < settings.MaximumLevels)
            {
                var levelIndices = new List<List<int>>(current.Count);
                foreach (int cluster in current)
                {
                    levelIndices.Add(clusterIndices[cluster]);
                }
                List<List<int>> levelGroups = ReferenceClusterPartitioner.Groups(levelIndices, weld, settings.GroupClusters);
                HashSet<int> locked = LockedClasses(levelIndices, levelGroups, weld);
                var next = new List<int>();
                bool progress = false;
                foreach (List<int> group in levelGroups)
                {
                    var merged = new List<int>();
                    float childError = 0f;
                    foreach (int member in group)
                    {
                        merged.AddRange(levelIndices[member]);
                        childError = Mathf.Max(childError, clusters[current[member]].LodError);
                    }
                    int sourceTriangles = merged.Count / 3;
                    var original = new List<int>(merged);
                    bool kept = ReferenceClusterSimplifier.Simplify(merged, Mathf.Max(1,
                        Mathf.RoundToInt(sourceTriangles * settings.GroupReduction)), weld, normals, attributes, locked);
                    // A group that hardly simplifies (most of it locked): its clusters try again in the next level.
                    if (!kept || merged.Count / 3 > sourceTriangles * settings.MinimumProgress)
                    {
                        foreach (int member in group)
                        {
                            next.Add(current[member]);
                        }
                        continue;
                    }

                    progress = true;

                    float error = Deviation(original, merged, weld);

                    var memberBounds = new List<Vector4>(group.Count);
                    foreach (int member in group)
                    {
                        memberBounds.Add(clusters[current[member]].LodBounds);
                    }
                    var groupData = new ClusterGroup
                    {
                        Level = level,
                        Error = Mathf.Max(error, childError),
                        Bounds = EnclosingSphere(memberBounds),
                        ClusterCount = group.Count,
                        FirstChild = clusters.Count
                    };
                    int groupIndex = groups.Count;
                    foreach (int member in group)
                    {
                        Cluster cluster = clusters[current[member]];
                        cluster.Group = groupIndex;
                        cluster.ParentError = groupData.Error;
                        cluster.ParentBounds = groupData.Bounds;
                        clusters[current[member]] = cluster;
                    }
                    int before = next.Count;
                    AddClusters(merged, level + 1, groupData.Error, groupData.Bounds, weld, settings, clusters,
                        clusterIndices, next);
                    groupData.ChildCount = next.Count - before;
                    groups.Add(groupData);
                }
                if (!progress) break;

                current = next;
                level++;
            }

            var dag = new ClusterDag
            {
                Clusters = clusters.ToArray(),
                Groups = groups.ToArray(),
                LevelCount = level + 1,
                SourceTriangles = indices.Length / 3
            };
            for (int index = 0; index < dag.Clusters.Length; index++)
            {
                ref Cluster cluster = ref dag.Clusters[index];
                cluster.IndexStart = allIndices.Count;
                allIndices.AddRange(clusterIndices[index]);
                if (cluster.Group < 0)
                {
                    cluster.ParentError = float.PositiveInfinity;
                    cluster.ParentBounds = cluster.LodBounds;
                }
            }
            dag.Indices = allIndices.ToArray();
            return dag;
        }

        // Splits triangles into clusters. Level 0 clusters measure their error on their own bounds.
        private static void AddClusters(List<int> indices, int level, float lodError, Vector4 lodBounds,
            ReferenceClusterWeld weld, ClusterDagSettings settings, List<Cluster> clusters, List<List<int>> clusterIndices,
            List<int> added)
        {
            foreach (List<int> triangles in ReferenceClusterPartitioner.Clusters(indices, weld, settings.ClusterTriangles))
            {
                var clusterIndexList = new List<int>(triangles.Count * 3);
                var points = new List<Vector3>(triangles.Count * 3);
                foreach (int triangle in triangles)
                {
                    for (int corner = 0; corner < 3; corner++)
                    {
                        int vertex = indices[triangle * 3 + corner];
                        clusterIndexList.Add(vertex);
                        points.Add(weld.Positions[weld.ClassOf[vertex]]);
                    }
                }
                Vector4 bounds = BoundingSphere(points);
                added.Add(clusters.Count);
                clusterIndices.Add(clusterIndexList);
                clusters.Add(new Cluster
                {
                    TriangleCount = triangles.Count,
                    Bounds = bounds,
                    LodBounds = level == 0 ? bounds : lodBounds,
                    LodError = lodError,
                    Level = level,
                    Group = -1
                });
            }
        }

        // Locked classes of one level: classes that two groups share, and classes on edges that do not have exactly
        // two triangles in the level surface (mesh border, non-manifold edges, the border of root clusters).
        private static HashSet<int> LockedClasses(List<List<int>> levelIndices, List<List<int>> groups, ReferenceClusterWeld weld)
        {
            var levelSurface = new List<int>();
            var groupOfClass = new Dictionary<int, int>();
            var locked = new HashSet<int>();
            for (int group = 0; group < groups.Count; group++)
            {
                foreach (int member in groups[group])
                {
                    List<int> indices = levelIndices[member];
                    levelSurface.AddRange(indices);
                    foreach (int vertex in indices)
                    {
                        int positionClass = weld.ClassOf[vertex];
                        if (!groupOfClass.TryGetValue(positionClass, out int owner))
                        {
                            groupOfClass.Add(positionClass, group);
                        }
                        else if (owner != group)
                        {
                            locked.Add(positionClass);
                        }
                    }
                }
            }
            foreach (KeyValuePair<long, int> edge in weld.EdgeCounts(levelSurface))
            {
                if (edge.Value == 2) continue;

                locked.Add((int)(edge.Key >> 32));
                locked.Add((int)(edge.Key & 0xffffffff));
            }
            return locked;
        }

        // The largest distance from a class of the group before simplification to the simplified triangles. It measures
        // the error against the level below; the group error also takes the largest error of its clusters.
        private static float Deviation(List<int> before, List<int> after, ReferenceClusterWeld weld)
        {
            var points = new HashSet<int>();
            foreach (int vertex in before)
            {
                points.Add(weld.ClassOf[vertex]);
            }
            float largest = 0f;
            foreach (int positionClass in points)
            {
                Vector3 point = weld.Positions[positionClass];
                float nearest = float.MaxValue;
                for (int corner = 0; corner < after.Count && nearest > 0f; corner += 3)
                {
                    nearest = Mathf.Min(nearest, PointTriangleDistanceSquared(point,
                        weld.Positions[weld.ClassOf[after[corner]]], weld.Positions[weld.ClassOf[after[corner + 1]]],
                        weld.Positions[weld.ClassOf[after[corner + 2]]]));
                }
                largest = Mathf.Max(largest, nearest);
            }
            return Mathf.Sqrt(largest);
        }

        // Squared distance from a point to a triangle (closest point by region, Ericson, Real-Time Collision Detection).
        private static float PointTriangleDistanceSquared(Vector3 p, Vector3 a, Vector3 b, Vector3 c)
        {
            Vector3 ab = b - a;
            Vector3 ac = c - a;
            Vector3 ap = p - a;
            float d1 = Vector3.Dot(ab, ap);
            float d2 = Vector3.Dot(ac, ap);
            if (d1 <= 0f && d2 <= 0f) return ap.sqrMagnitude;

            Vector3 bp = p - b;
            float d3 = Vector3.Dot(ab, bp);
            float d4 = Vector3.Dot(ac, bp);
            if (d3 >= 0f && d4 <= d3) return bp.sqrMagnitude;

            float vc = d1 * d4 - d3 * d2;
            if (vc <= 0f && d1 >= 0f && d3 <= 0f) return (p - (a + ab * (d1 / (d1 - d3)))).sqrMagnitude;

            Vector3 cp = p - c;
            float d5 = Vector3.Dot(ab, cp);
            float d6 = Vector3.Dot(ac, cp);
            if (d6 >= 0f && d5 <= d6) return cp.sqrMagnitude;

            float vb = d5 * d2 - d1 * d6;
            if (vb <= 0f && d2 >= 0f && d6 <= 0f) return (p - (a + ac * (d2 / (d2 - d6)))).sqrMagnitude;

            float va = d3 * d6 - d5 * d4;
            if (va <= 0f && d4 - d3 >= 0f && d5 - d6 >= 0f)
            {
                return (p - (b + (c - b) * ((d4 - d3) / (d4 - d3 + (d5 - d6))))).sqrMagnitude;
            }

            float denominator = 1f / (va + vb + vc);
            return (p - (a + ab * (vb * denominator) + ac * (vc * denominator))).sqrMagnitude;
        }

        #region Spheres
        private static Vector4 BoundingSphere(List<Vector3> points)
        {
            if (points.Count == 0) return Vector4.zero;

            var box = new Bounds(points[0], Vector3.zero);
            foreach (Vector3 point in points)
            {
                box.Encapsulate(point);
            }
            float radius = 0f;
            foreach (Vector3 point in points)
            {
                radius = Mathf.Max(radius, Vector3.Distance(point, box.center));
            }
            return new Vector4(box.center.x, box.center.y, box.center.z, radius);
        }

        // A sphere that holds all given spheres, so a parent error never projects smaller than a child error.
        private static Vector4 EnclosingSphere(List<Vector4> spheres)
        {
            var box = new Bounds(spheres[0], Vector3.one * (2f * spheres[0].w));
            foreach (Vector4 sphere in spheres)
            {
                box.Encapsulate(new Bounds(sphere, Vector3.one * (2f * sphere.w)));
            }
            float radius = 0f;
            foreach (Vector4 sphere in spheres)
            {
                radius = Mathf.Max(radius, Vector3.Distance(sphere, box.center) + sphere.w);
            }
            // A small margin keeps the containment exact under float rounding.
            return new Vector4(box.center.x, box.center.y, box.center.z, radius * 1.0001f + 1e-6f);
        }
        #endregion
    }
}
