using System;
using UnityEngine;

namespace LoogaSoft.VirtualGeometry
{
    /// <summary>
    /// A cluster hierarchy (directed acyclic graph) of one mesh. Level 0 holds the source triangles in clusters of at most
    /// <see cref="ClusterDagSettings.ClusterTriangles"/>. Each higher level holds simplified copies of groups of the
    /// clusters below. All levels index the source vertices: simplification removes vertices and adds none (with
    /// <see cref="ClusterCards"/>, card levels index the scaled card copies that the source holds after its vertices).
    /// </summary>
    /// <remarks>
    /// A view draws a cluster when its own error is small enough on screen and the error of its parent group is not
    /// (<see cref="ClusterDagSelection"/>). The clusters of one group share the parent values, and the clusters made
    /// from one group share their own values. So a group always switches as a whole, and its locked border edges stay
    /// equal on both sides: the cut has no cracks.
    /// </remarks>
    [Serializable]
    public sealed class ClusterDag
    {
        /// <summary>Vertex indices of all clusters. Three for each triangle.</summary>
        public int[] Indices;

        /// <summary>
        /// The material slot of each triangle in <see cref="Indices"/> (index / 3). Null when the build had no materials.
        /// A simplified triangle keeps the material of the source triangle that it came from.
        /// </summary>
        public int[] TriangleMaterials;

        /// <summary>All clusters, level 0 first.</summary>
        public Cluster[] Clusters;

        /// <summary>The groups that were simplified. A cluster refers to its group with <see cref="Cluster.Group"/>.</summary>
        public ClusterGroup[] Groups;

        /// <summary>The number of levels, level 0 included.</summary>
        public int LevelCount;

        /// <summary>The number of source triangles (level 0).</summary>
        public int SourceTriangles;
    }

    /// <summary>One cluster of a <see cref="ClusterDag"/>.</summary>
    [Serializable]
    public struct Cluster
    {
        /// <summary>First entry in <see cref="ClusterDag.Indices"/>.</summary>
        public int IndexStart;

        /// <summary>Number of triangles. At most <see cref="ClusterDagSettings.ClusterTriangles"/>.</summary>
        public int TriangleCount;

        /// <summary>Bounding sphere of the cluster triangles (xyz center, w radius), for culling.</summary>
        public Vector4 Bounds;

        /// <summary>Tight object-space box of the cluster triangles, for occlusion tests.</summary>
        public Bounds Box;

        /// <summary>
        /// Sphere of the geometric error of this cluster. Equal for all clusters made from the same group. Level 0
        /// clusters use their own bounds.
        /// </summary>
        public Vector4 LodBounds;

        /// <summary>Object-space error of this cluster against the source surface. 0 on level 0.</summary>
        public float LodError;

        /// <summary>Sphere of the parent group error. Equal for all clusters of the same group.</summary>
        public Vector4 ParentBounds;

        /// <summary>
        /// Object-space error of the simplified copy of the group of this cluster. Infinity when no coarser copy
        /// exists: the cluster is a root.
        /// </summary>
        public float ParentError;

        /// <summary>Level of the cluster. 0 is the source.</summary>
        public int Level;

        /// <summary>Index into <see cref="ClusterDag.Groups"/>, or -1 for a root cluster.</summary>
        public int Group;
    }

    /// <summary>One group of clusters that was simplified as a whole.</summary>
    [Serializable]
    public struct ClusterGroup
    {
        /// <summary>Level of the clusters in the group.</summary>
        public int Level;

        /// <summary>Error of the simplified copy. Never smaller than the errors of the clusters in the group.</summary>
        public float Error;

        /// <summary>Sphere that holds the error spheres of the clusters in the group.</summary>
        public Vector4 Bounds;

        /// <summary>The number of clusters in the group.</summary>
        public int ClusterCount;

        /// <summary>The first cluster made from the simplified copy.</summary>
        public int FirstChild;

        /// <summary>The number of clusters made from the simplified copy.</summary>
        public int ChildCount;
    }

    /// <summary>Settings of <see cref="ClusterDagBuilder"/>.</summary>
    [Serializable]
    public struct ClusterDagSettings
    {
        /// <summary>Most triangles in one cluster.</summary>
        public int ClusterTriangles;

        /// <summary>Clusters in one simplification group. Four clusters simplify to about two.</summary>
        public int GroupClusters;

        /// <summary>Share of the group triangles that the simplification keeps.</summary>
        public float GroupReduction;

        /// <summary>
        /// A group whose simplified copy keeps more than this share of its triangles does not simplify: its clusters go to
        /// the next level unchanged.
        /// </summary>
        public float MinimumProgress;

        /// <summary>Most levels, level 0 included.</summary>
        public int MaximumLevels;

        /// <summary>The default settings.</summary>
        public static ClusterDagSettings Default => new()
        {
            ClusterTriangles = 128,
            GroupClusters = 4,
            GroupReduction = 0.5f,
            MinimumProgress = 0.9f,
            MaximumLevels = 24
        };
    }
}
