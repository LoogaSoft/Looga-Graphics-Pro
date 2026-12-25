using System;
using UnityEngine;

namespace LoogaSoft.VirtualGeometry
{
    /// <summary>
    /// A cluster hierarchy (directed acyclic graph) of one mesh. Level 0 holds the source triangles in clusters of at most
    /// <see cref="ClusterDagSettings.ClusterTriangles"/>. Each higher level holds simplified copies of groups of the
    /// clusters below. All levels index the source vertices: simplification removes vertices and adds none (with
    /// <see cref="ClusterCards"/>, card levels index the scaled card copies that the source holds after its vertices;
    /// with <see cref="ClusterPreserveArea"/>, levels also index the new vertices after the source vertices).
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

        /// <summary>
        /// The occupied voxels of all voxel bricks (<see cref="Bricks"/>), in voxel index order for each brick. Empty
        /// when the build made no bricks.
        /// </summary>
        public BrickVoxel[] Voxels;

        /// <summary>
        /// All voxel bricks. A voxel cluster (<see cref="Cluster.IsBrick"/>) holds the bricks from
        /// <see cref="Cluster.BrickStart"/>. Empty when the build made no bricks.
        /// </summary>
        public ClusterBrick[] Bricks;

        /// <summary>
        /// The mean vertex values of each voxel in <see cref="Voxels"/>: <see cref="VoxelChannels"/> values for each
        /// voxel, in the channel order of <see cref="ClusterBrickInput.VertexValues"/>.
        /// </summary>
        public Vector4[] VoxelValues;

        /// <summary>The values of one voxel in <see cref="VoxelValues"/>.</summary>
        public int VoxelChannels;

        /// <summary>
        /// The source vertex of each new vertex that a <see cref="ClusterPreserveArea"/> build or a
        /// <see cref="ClusterSimplifierKind.Quadric"/> build added. New vertex i has the index (source vertex count + i)
        /// in <see cref="Indices"/>. Empty when the build added no vertex.
        /// </summary>
        public int[] ExtraVertexOrigins = Array.Empty<int>();

        /// <summary>The position of each new vertex in <see cref="ExtraVertexOrigins"/>.</summary>
        public Vector3[] ExtraVertexPositions = Array.Empty<Vector3>();

        /// <summary>
        /// The attributes of each new vertex, <see cref="ExtraVertexAttributeStride"/> values each: the normal (3), the
        /// color (4) and each UV channel (2), for the inputs that the build had. Values that are not here (such as UV z
        /// and w) come from the source vertex.
        /// </summary>
        public float[] ExtraVertexAttributes = Array.Empty<float>();

        /// <summary>The values for each vertex in <see cref="ExtraVertexAttributes"/>.</summary>
        public int ExtraVertexAttributeStride;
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

        /// <summary>
        /// The levels that passed this cluster on unchanged because its group did not simplify (build state of
        /// ClusterDagBuilder: a group of such clusters takes voxels when they fit, so it cannot stay unsimplified).
        /// </summary>
        public int FailedLevels;

        /// <summary>First voxel of a voxel cluster in <see cref="ClusterDag.Voxels"/>.</summary>
        public int VoxelStart;

        /// <summary>The occupied voxels of all bricks of a voxel cluster. 0 for a cluster of triangles.</summary>
        public int VoxelCount;

        /// <summary>First brick of a voxel cluster in <see cref="ClusterDag.Bricks"/>.</summary>
        public int BrickStart;

        /// <summary>The bricks of a voxel cluster (1 to <see cref="VgMeshData.MaximumClusterBricks"/>).</summary>
        public int BrickCount;

        /// <summary>
        /// The corner of a voxel cluster: the smallest brick corner on each axis. A multiple of <see cref="VoxelEdge"/>.
        /// </summary>
        public Vector3 VoxelOrigin;

        /// <summary>The voxel edge of a voxel cluster (whole steps of the smallest edge). 0 for a cluster of triangles.</summary>
        public float VoxelEdge;

        /// <summary>
        /// True for a voxel cluster (as an Unreal Nanite voxel cluster): a cluster without triangles that holds up to
        /// <see cref="VgMeshData.MaximumClusterBricks"/> bricks of <see cref="VgMeshData.BrickSize"/> cubed voxels
        /// (<see cref="ClusterVoxelizer"/>), all of one voxel edge.
        /// </summary>
        public bool IsBrick => VoxelCount > 0;

        /// <summary>
        /// The card index + 1 of a level-0 cluster of an assembly card (<see cref="ClusterAssemblyInput"/>), 0 for any
        /// other cluster.
        /// </summary>
        public int AssemblyCard;
    }

    /// <summary>One voxel brick of a voxel cluster (<see cref="ClusterDag.Bricks"/>).</summary>
    [Serializable]
    public struct ClusterBrick
    {
        /// <summary>The corner of voxel (0, 0, 0) of the brick. A multiple of the voxel edge of its cluster.</summary>
        public Vector3 Origin;

        /// <summary>First voxel of the brick in <see cref="ClusterDag.Voxels"/>.</summary>
        public int VoxelStart;

        /// <summary>The occupied voxels of the brick (1 to <see cref="VgMeshData.BrickVoxels"/>).</summary>
        public int VoxelCount;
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

    /// <summary>
    /// The inputs of voxel brick parents (<see cref="ClusterDagBuilder"/>). With them, each group takes as its parent the
    /// simplified triangles or one voxel brick of its triangles, whichever has the smaller error, and bricks merge into
    /// coarser bricks. The voxel size follows the Unreal Nanite rule: 0.75 voxels for each group vertex at
    /// 0.75 x sqrt(area / voxels), at least the child error. The bricks hold geometry only: area, coverage, material slot
    /// and mean vertex values.
    /// </summary>
    public sealed class ClusterBrickInput
    {
        /// <summary>The smallest voxel edge, a power of two (for example the position grid step of the data).</summary>
        public float MinimumEdge;

        /// <summary>
        /// The vertex values that each voxel averages: <see cref="Channels"/> values for each vertex (vertex v from
        /// v * Channels), for the same vertices as the positions. Can be null when <see cref="Channels"/> is 0.
        /// </summary>
        public Vector4[] VertexValues;

        /// <summary>The values of one vertex in <see cref="VertexValues"/>.</summary>
        public int Channels;

        /// <summary>The number of material slots (1 to <see cref="VgMeshData.MaximumMaterials"/>).</summary>
        public int MaterialCount = 1;

        /// <summary>
        /// The material slots (one bit each) whose triangles never become voxels
        /// (<see cref="VgMeshSettings.SolidSlots"/>).
        /// </summary>
        public uint SolidSlots;

        /// <summary>
        /// The most bricks of a root voxel cluster (<see cref="VgMeshSettings.RootBricks"/>). 0: 32, as Unreal Nanite.
        /// </summary>
        public int RootBricks;
    }

    /// <summary>
    /// The cards of an assembly build (VgMeshBuilder.BuildAssembly). The triangles of each card make level-0 clusters
    /// of their own, which start at the error of the part root that they show, so a view can switch between the card
    /// and the finer levels of its part.
    /// </summary>
    public sealed class ClusterAssemblyInput
    {
        /// <summary>The card of each source triangle (index into the card arrays), or -1 for a plain triangle.</summary>
        public int[] TriangleCard;

        /// <summary>The object-space error of each card: the error of its part root under the card transform.</summary>
        public float[] CardError;

        /// <summary>The object-space sphere of the error of each card.</summary>
        public Vector4[] CardBounds;

        /// <summary>
        /// True to simplify the mesh border (edges of one triangle), for example the outlines of leaves. The borders
        /// between groups and the <see cref="LockedVertices"/> stay locked.
        /// </summary>
        public bool SimplifyMeshBorders;

        /// <summary>Vertices that no simplification moves (for example the card edges of a part), or null.</summary>
        public bool[] LockedVertices;

        /// <summary>
        /// When above 0, a single root cluster with more triangles keeps simplifying (one group of one cluster) while
        /// the simplification makes progress, so a part root becomes small enough to place on each card.
        /// </summary>
        public int RootTriangles;

        /// <summary>
        /// Coarser levels above the roots, finest first, or null (for example the area-preserving levels of an assembly
        /// part, <see cref="VgPartLevels"/>): the triangles of each level (indices into the positions, one material, the
        /// material of the first root triangle). Each level with fewer triangles than the roots becomes the parent of
        /// all roots, with the larger of its error (<see cref="RootLevelErrors"/>) and the root errors. With root levels (not empty),
        /// the build makes no cluster levels: level 0, then the root levels (one error measure above level 0).
        /// </summary>
        public int[][] RootLevels;

        /// <summary>The error of each of the <see cref="RootLevels"/>.</summary>
        public float[] RootLevelErrors;
    }

    /// <summary>
    /// Area-preserving cluster levels (as the Unreal Nanite "Preserve Area" option for foliage). Each group simplifies
    /// its mesh border too, and small pieces vanish when the error reaches them (prune). Then the open mesh border of
    /// the group moves out in the plane of each triangle until the group has its area again. The group borders stay
    /// locked, so cuts have no cracks.
    /// </summary>
    /// <remarks>
    /// Pieces that touch the group border cannot vanish. A group first simplifies by edge collapse alone. When that
    /// does not halve it, pieces can vanish up to the collapse error (at least its smallest piece), smallest first, so
    /// a large piece never vanishes in one step. Pieces that do not touch the group border simplify without the strict
    /// topology rule, so holes and open tube ends can close. The group error is the error that meshoptimizer reports (its quadric
    /// error, and for a vanished piece its component error, about its radius), as Nanite selects with the error of its
    /// simplifier. The border moves at most that error, and the group error adds the largest move. The moved border
    /// points are new vertices
    /// (<see cref="ClusterDag.ExtraVertexOrigins"/>). A group gets room for new vertices before it simplifies. When the
    /// room of the build is used up, a group simplifies without the border move.
    /// </remarks>
    public sealed class ClusterPreserveArea
    {
        /// <summary>
        /// The new vertices that the build can add, as a multiple of the source vertices. Each level moves only the
        /// border of its result and the levels halve, so 3 is enough for usual meshes. 0 gives no border move.
        /// </summary>
        public float VertexCapacity = 3f;
    }

    /// <summary>The group simplifier of a <see cref="ClusterDagBuilder"/> build.</summary>
    public enum ClusterSimplifierKind
    {
        /// <summary>Patched meshoptimizer: half-edge collapses, the group error is the largest distance.</summary>
        Meshoptimizer,

        /// <summary>
        /// The Nanite method (ClusterQuadricSimplifier): optimal positions and attributes, memoryless area-weighted
        /// quadrics, the group error is the largest collapse error. Moved positions become new vertices. The mesh border
        /// can simplify (only group borders are locked).
        /// </summary>
        Quadric
    }

    /// <summary>Settings of <see cref="ClusterDagBuilder"/>.</summary>
    [Serializable]
    public struct ClusterDagSettings
    {
        /// <summary>Most triangles in one cluster.</summary>
        public int ClusterTriangles;

        /// <summary>
        /// Clusters in one simplification group (the greedy grouping fills groups up to this count). The default 20 is
        /// the group size of Unreal Nanite: its METIS groups, limited to 8 to 32 clusters (UE 5.8 ClusterDAG.cpp
        /// MinGroupSize, MaxGroupSize), hold 18 to 23 clusters (median 20, measured on a dumped Nanite mesh). A group
        /// simplifies to about half its clusters.
        /// </summary>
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

        /// <summary>
        /// The group simplifier. The default (<see cref="Default"/>) is <see cref="ClusterSimplifierKind.Quadric"/>, the
        /// method of Unreal Nanite. <see cref="ClusterSimplifierKind.Meshoptimizer"/> is the earlier builder.
        /// </summary>
        public ClusterSimplifierKind Simplifier;

        /// <summary>The default settings.</summary>
        public static ClusterDagSettings Default => new()
        {
            ClusterTriangles = 128,
            GroupClusters = 20,
            GroupReduction = 0.5f,
            MinimumProgress = 0.9f,
            MaximumLevels = 24,
            Simplifier = ClusterSimplifierKind.Quadric
        };
    }
}
