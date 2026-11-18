using System.Collections.Generic;
using UnityEngine;

namespace LoogaSoft.VirtualGeometry
{
    /// <summary>
    /// The level-of-detail cut of a <see cref="ClusterDag"/>. This is the CPU reference of the GPU selection: a view
    /// draws a cluster when its own error projects to at most the pixel limit and its parent error projects to more.
    /// </summary>
    public static class ClusterDagSelection
    {
        /// <summary>
        /// The screen size of an object-space error, in pixels. The distance is measured to the nearest point of the
        /// error sphere, so a sphere that holds another sphere never projects smaller.
        /// </summary>
        /// <param name="error">Object-space error.</param>
        /// <param name="bounds">Error sphere in object space (xyz center, w radius).</param>
        /// <param name="viewPosition">View position in object space.</param>
        /// <param name="pixelsPerUnit">Pixels of one unit at a distance of one unit.</param>
        public static float ProjectedError(float error, Vector4 bounds, Vector3 viewPosition, float pixelsPerUnit)
        {
            if (float.IsPositiveInfinity(error)) return float.PositiveInfinity;
            if (error <= 0f) return 0f;

            float distance = Vector3.Distance(viewPosition, bounds) - bounds.w;
            return distance <= 1e-4f ? float.PositiveInfinity : error * pixelsPerUnit / distance;
        }

        /// <summary>True when the view draws this cluster.</summary>
        public static bool IsSelected(in Cluster cluster, Vector3 viewPosition, float pixelsPerUnit, float pixelLimit)
        {
            return ProjectedError(cluster.LodError, cluster.LodBounds, viewPosition, pixelsPerUnit) <= pixelLimit &&
                ProjectedError(cluster.ParentError, cluster.ParentBounds, viewPosition, pixelsPerUnit) > pixelLimit;
        }

        /// <summary>Adds the indices of all clusters that the view draws.</summary>
        public static void Select(ClusterDag dag, Vector3 viewPosition, float pixelsPerUnit, float pixelLimit,
            List<int> clusters)
        {
            for (int index = 0; index < dag.Clusters.Length; index++)
            {
                if (IsSelected(dag.Clusters[index], viewPosition, pixelsPerUnit, pixelLimit))
                {
                    clusters.Add(index);
                }
            }
        }
    }
}
