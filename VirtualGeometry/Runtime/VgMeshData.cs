using System;
using System.Runtime.InteropServices;
using UnityEngine;

namespace LoogaSoft.VirtualGeometry
{
    /// <summary>
    /// The baked virtual geometry of one mesh: the cluster hierarchy in the compact GPU format. One grid of
    /// <see cref="PositionStep"/> holds all positions, so a vertex that two clusters share has the same position in
    /// both and cuts do not crack.
    /// </summary>
    /// <remarks>
    /// All streams are 32-bit words with bit-packed values. Each cluster stores only the bits that its value ranges
    /// need (<see cref="VgCluster.Packing"/>):
    /// <list type="bullet">
    /// <item><see cref="Positions"/>: from <see cref="VgCluster.PositionStart"/>, the grid offsets x, y, z of each
    /// cluster vertex from <see cref="VgCluster.GridMin"/>.</item>
    /// <item><see cref="Attributes"/>: from <see cref="VgCluster.AttributeStart"/>, the codes of all components of
    /// <see cref="Fields"/> for each cluster vertex. A code is stored as the offset from the cluster minimum in
    /// <see cref="AttributeRanges"/>.</item>
    /// <item><see cref="AttributeRanges"/>: <see cref="RangeStride"/> words per cluster: the minimum code of each
    /// component, then the bits of each component in 8-bit fields (four per word).</item>
    /// <item><see cref="Triangles"/>: from <see cref="VgCluster.TriangleStart"/>, three local vertex indices and the
    /// material slot of each triangle. A cluster with one material stores no material bits.</item>
    /// </list>
    /// A voxel cluster (<see cref="VgCluster.IsBrick"/>, format <see cref="BrickFormatVersion"/>, as an Unreal Nanite voxel
    /// cluster) is a cluster without triangles that holds 1 to <see cref="MaximumClusterBricks"/> bricks
    /// (<see cref="VgCluster.BrickCount"/>): grids of <see cref="BrickSize"/> cubed voxels, each voxel
    /// <see cref="VgCluster.VoxelSteps"/> grid steps on each side (any whole number, as the continuous voxel sizes of
    /// Unreal Nanite), all from <see cref="VgCluster.GridMin"/>. Its
    /// <see cref="VgCluster.VertexCount"/> is the number of occupied voxels of all its bricks, brick by brick, each brick
    /// in the order of the voxel index x + 4 y + 16 z. A voxel cluster stores no positions. <see cref="Attributes"/>
    /// holds the attribute codes of each occupied voxel as of a cluster vertex (the area-weighted mean of the source
    /// surface in the voxel). <see cref="Triangles"/> holds, from <see cref="VgCluster.TriangleStart"/>,
    /// <see cref="BrickHeaderWords"/> words for each brick: the brick corner from the grid minimum in voxels (bits 0 to
    /// 9 x, 10 to 19 y, 20 to 29 z, at most <see cref="MaximumBrickOffset"/>; any voxel, as the bricks of Unreal
    /// Nanite), the rank of its first voxel, and
    /// <see cref="BrickMaskWords"/> words with one bit for each voxel (bit i % 32 of word i / 32 for voxel index i);
    /// then one word for each occupied voxel: bits 0 to 7 the area density code (1 to
    /// 255 for 2^-10 to 2^6 on a log scale, <see cref="DecodeVoxelDensity"/>: the source area in the voxel divided by the voxel edge squared, without
    /// the material alpha; the renderer makes the voxel solid or empty from it), bits 8 to 12 the
    /// material slot, bits 13 to 20 the normal agreement (0 to 255 for 0 to 1: 1 when all leaf normals in the voxel are
    /// on the axis of its normal, 0 for all directions), bits 21 to 28 the UV0 spread (0 for at most 2^-16, else
    /// 2^(code / 8 - 16): the area-weighted standard deviation of UV0 in the voxel, for the texture mip), the other bits
    /// 0. The normal of a voxel is the main axis of its leaf normals (two-sided cards have an axis, not a side). The
    /// rank of a voxel (the first rank of its brick plus the set mask bits before its bit) gives its attribute codes and
    /// its voxel word. A brick holds geometry only: the renderer runs the material at the voxel
    /// attributes (as Unreal Nanite voxels), so a material change needs no build.
    /// <see cref="VgMeshDecoder"/> is the CPU reference of the decoding. The streams are in native memory (<see cref="VgWords"/>).
    /// </remarks>
    [Serializable]
    public sealed class VgMeshData
    {
        /// <summary>The version of the data format of data without voxel bricks.</summary>
        public const int FormatVersion = 1;

        /// <summary>
        /// The version of the data format of data with voxel bricks (<see cref="HasBricks"/>). A reader refuses other
        /// versions, and bricks in data of <see cref="FormatVersion"/>.
        /// </summary>
        // 2: bricks of 8 cubed voxels. 3: bricks of 4 cubed voxels (as Unreal Nanite). 4: voxel clusters of up to 128
        // bricks (as Unreal Nanite). 5: voxel edges of any whole number of grid steps (as Unreal Nanite). 6: brick
        // corners in voxels (a brick starts at any voxel, as Unreal Nanite).
        public const int BrickFormatVersion = 6;

        /// <summary>
        /// The version of the data format of data with opaque leaf slots (<see cref="OpaqueLeafSlots"/> not 0): the brick
        /// format with the slot mask after the material count. Data without opaque leaf slots keeps its older version.
        /// </summary>
        public const int OpaqueLeafFormatVersion = 7;

        /// <summary>
        /// The version of the data format of paged player data (<see cref="Paged"/> not null): the opaque leaf format with
        /// empty payload streams, then the <see cref="VgPagedPayload"/> block.
        /// </summary>
        public const int PagedFormatVersion = 8;

        /// <summary>The voxels on each side of a brick (as Unreal Nanite: one 64-bit occupancy mask).</summary>
        public const int BrickSize = 4;

        /// <summary>The voxels of a brick (<see cref="BrickSize"/> cubed).</summary>
        public const int BrickVoxels = BrickSize * BrickSize * BrickSize;

        /// <summary>The words of the occupancy mask of a brick in <see cref="Triangles"/>.</summary>
        public const int BrickMaskWords = BrickVoxels / 32;

        /// <summary>The words of each brick of a voxel cluster in <see cref="Triangles"/>: corner, first rank, mask.</summary>
        public const int BrickHeaderWords = 2 + BrickMaskWords;

        /// <summary>The most bricks of a voxel cluster (as the 128 bricks of an Unreal Nanite voxel cluster).</summary>
        public const int MaximumClusterBricks = 128;

        /// <summary>The largest brick corner of a voxel cluster from its grid minimum, in voxels on each axis.</summary>
        public const int MaximumBrickOffset = 1023;

        /// <summary>
        /// The largest <see cref="VgCluster.VoxelSteps"/>. A brick then spans 2^22 grid steps, so its grid points stay
        /// exact floats (as the cluster vertices).
        /// </summary>
        public const int MaximumVoxelSteps = 1 << 20;

        /// <summary>The smallest area density of a voxel word, 2^-10 (<see cref="EncodeVoxelDensity"/>).</summary>
        public const float MinimumVoxelDensity = 1f / 1024f;

        /// <summary>
        /// The largest area density of a voxel word, 2^6 (<see cref="EncodeVoxelDensity"/>). A crown voxel can hold many
        /// cards; the renderer multiplies the density by the projection and the leaf share of the alpha, so a low cap
        /// would leave holes.
        /// </summary>
        public const float MaximumVoxelDensity = 64f;

        // The log2 steps of the density codes: codes 1 to 255 cover 2^-10 to 2^6 (about 4.5 % for each step).
        private const float DensityCodeSteps = 254f / 16f;

        /// <summary>
        /// The 8-bit code (1 to 255) of a voxel area density: 1 + round((log2(density) + 10) * 254 / 16), clamped to
        /// <see cref="MinimumVoxelDensity"/> to <see cref="MaximumVoxelDensity"/> (the same relative step everywhere).
        /// </summary>
        public static uint EncodeVoxelDensity(float density)
        {
            float clamped = Mathf.Clamp(density, MinimumVoxelDensity, MaximumVoxelDensity);
            return (uint)Mathf.Clamp(1 + Mathf.RoundToInt((Mathf.Log(clamped, 2f) + 10f) * DensityCodeSteps), 1, 255);
        }

        /// <summary>The area density of a voxel density code (the low 8 bits of a voxel word).</summary>
        public static float DecodeVoxelDensity(uint code)
        {
            return Mathf.Pow(2f, (Mathf.Max(code & 255u, 1u) - 1u) / DensityCodeSteps - 10f);
        }

        /// <summary>Most material slots of one mesh.</summary>
        public const int MaximumMaterials = 32;

        /// <summary>
        /// Most vertices of one cluster of triangles, as Unreal Nanite (8-bit local indices). The software raster keeps
        /// the vertices of a cluster in group shared memory (VG_CLUSTER_VERTICES in LoogaVgRasterCommon.hlsl). The
        /// builder splits a larger cluster in two (VgMeshBuilder.SplitLargeClusters).
        /// </summary>
        public const int MaximumClusterVertices = 256;

        /// <summary>The most clusters of one mesh (VG_MAX_MESH_CLUSTERS in LoogaVgData.hlsl).</summary>
        public const int MaximumClusters = 1 << 20;

        /// <summary>The most triangles of one cluster: the largest hardware list of the renderer draws 128.</summary>
        public const int MaximumClusterTriangles = 128;

        /// <summary>The most vertex fields (VG_MAX_FIELDS in LoogaVgData.hlsl).</summary>
        public const int MaximumFields = 8;

        /// <summary>The hash of the source data and the build settings. Equal hashes give equal data.</summary>
        public Hash128 SourceHash;

        /// <summary>The number of source triangles (level 0).</summary>
        public int SourceTriangles;

        /// <summary>The number of levels, level 0 included.</summary>
        public int LevelCount;

        /// <summary>The number of material slots.</summary>
        public int MaterialCount;

        /// <summary>
        /// The material slots (one bit each) whose alpha-masked leaf cards were built as opaque leaf geometry (the leaf
        /// cutout, as Unreal Nanite foliage). The renderer draws these slots opaque, also with a masked material: the
        /// geometry already has the leaf shape. The mesh LODs keep the masked cards.
        /// </summary>
        public uint OpaqueLeafSlots;

        /// <summary>The grid step of all positions in object space. A power of two.</summary>
        public float PositionStep;

        /// <summary>Object-space box of all cluster vertices.</summary>
        public Bounds Bounds;

        /// <summary>Object-space sphere that holds every cluster sphere, error sphere and parent error sphere.</summary>
        public Vector4 Sphere;

        /// <summary>The vertex channels in <see cref="Attributes"/>, in the order of their components.</summary>
        public VgVertexField[] Fields;

        /// <summary>The number of components of all fields.</summary>
        public int ComponentCount;

        /// <summary>Words of one cluster in <see cref="AttributeRanges"/>.</summary>
        public int RangeStride;

        /// <summary>
        /// All clusters, sorted by parent error, largest first (roots first). A view can stop at the first cluster whose
        /// parent error projects to at most its pixel limit: no later cluster can be in the cut.
        /// <see cref="VgMeshBuilder.ClusterOrder"/> gives the hierarchy cluster of each entry.
        /// </summary>
        [NonSerialized] public VgClusters Clusters;

        /// <summary>Bit-packed grid offsets of the cluster vertices.</summary>
        [NonSerialized] public VgWords Positions;

        /// <summary>Bit-packed attribute codes of the cluster vertices.</summary>
        [NonSerialized] public VgWords Attributes;

        /// <summary>The minimum code and the bits of each component, for each cluster.</summary>
        [NonSerialized] public VgWords AttributeRanges;

        /// <summary>Bit-packed triangles of the clusters.</summary>
        [NonSerialized] public VgWords Triangles;

        /// <summary>
        /// The parts and cards of an assembly (<see cref="VgMeshBuilder.BuildAssembly"/>), or null for a plain mesh.
        /// The CPU data only: the renderer does not draw assemblies yet. Not saved: <see cref="VgMeshSerializer"/> does not
        /// write assemblies, and Unity serialization skips the type.
        /// </summary>
        [NonSerialized] public VgAssemblyData Assembly;

        /// <summary>
        /// The resident pages and the page file of player data whose streaming pages are in a file, or null. Paged data
        /// has empty payload streams (<see cref="Positions"/>, <see cref="Attributes"/>, <see cref="Triangles"/>).
        /// </summary>
        [NonSerialized] public VgPagedPayload Paged;

        // The cluster hierarchy that a thread built before the scene needs it (VgMeshCache), or null.
        [NonSerialized] private VgClusterHierarchy _hierarchy;

        internal void PrepareHierarchy()
        {
            if (Clusters != null && Clusters.Length > 0) _hierarchy = VgClusterHierarchy.Build(Clusters);
        }

        /// <summary>
        /// Returns the cluster hierarchy that a thread built with the load of the data, or null. The caller owns it: the data
        /// does not keep it.
        /// </summary>
        public VgClusterHierarchy TakeHierarchy()
        {
            VgClusterHierarchy hierarchy = _hierarchy;
            _hierarchy = null;
            return hierarchy;
        }

        /// <summary>True when a cluster is a voxel brick (<see cref="VgCluster.IsBrick"/>).</summary>
        public bool HasBricks
        {
            get
            {
                if (Clusters == null) return false;

                for (int index = 0; index < Clusters.Length; index++)
                {
                    if (Clusters[index].IsBrick) return true;
                }
                return false;
            }
        }

        /// <summary>The number of cluster vertices (a vertex on a cluster border is in each of its clusters).</summary>
        public long ClusterVertexCount
        {
            get
            {
                long count = 0;
                foreach (VgCluster cluster in Clusters)
                {
                    count += cluster.VertexCount;
                }
                return count;
            }
        }

        /// <summary>The GPU size of the cluster data and the streams, in bytes.</summary>
        public long ByteSize => (long)Clusters.Length * VgCluster.Stride +
            4L * (Positions.Length + Attributes.Length + AttributeRanges.Length + Triangles.Length);

        /// <summary>
        /// Checks the values that the GPU uses as counts and loop limits: the cluster, vertex, triangle, field and
        /// material counts, the stream lengths, finite bounds, and the masks and material slots of the voxel bricks.
        /// Returns null when the data is safe to upload, else the first problem. Damaged data must not reach the GPU: a wrong count there can stall the GPU until the driver
        /// resets it.
        /// </summary>
        public string FindDamage()
        {
            if (Clusters == null || Positions == null || Attributes == null || AttributeRanges == null || Triangles == null)
                return "a stream is missing";
            if (Clusters.Length < 1 || Clusters.Length > MaximumClusters)
                return $"{Clusters.Length} clusters (1 to {MaximumClusters})";
            if (MaterialCount < 1 || MaterialCount > MaximumMaterials)
                return $"{MaterialCount} materials (1 to {MaximumMaterials})";
            if (Fields == null || Fields.Length > MaximumFields) return $"{Fields?.Length} vertex fields (at most {MaximumFields})";
            if (RangeStride != RangeStrideOf(ComponentCount) || AttributeRanges.Length != (long)Clusters.Length * RangeStride)
                return "the attribute ranges do not match the clusters";
            if (!IsFinite(Sphere) || !IsFinite(Bounds.center) || !IsFinite(Bounds.extents)) return "bounds are not finite";

            for (int index = 0; index < Clusters.Length; index++)
            {
                VgCluster cluster = Clusters[index];
                if (cluster.IsCardReference)
                {
                    // A card reference of an assembly draws the part of its card.
                    if (Assembly == null || cluster.Card < 0 || cluster.Card >= Assembly.CardCount)
                        return $"cluster {index} has 0 vertices and no card of an assembly";
                }
                else if (cluster.VertexCount < 1 || cluster.VertexCount > MaximumClusterVertices && !cluster.IsBrick)
                    return $"cluster {index} has {cluster.VertexCount} vertices (1 to {MaximumClusterVertices})";
                if (cluster.IsBrick)
                {
                    string brickDamage = FindBrickDamage(cluster);
                    if (brickDamage != null) return $"brick {index} {brickDamage}";
                }
                else if (cluster.TriangleCount > MaximumClusterTriangles)
                {
                    return $"cluster {index} has {cluster.TriangleCount} triangles (1 to {MaximumClusterTriangles})";
                }
                if (!IsFinite(cluster.Sphere) || !IsFinite(cluster.BoxCenter) || !IsFinite(cluster.BoxExtent) ||
                    float.IsNaN(cluster.LodError) || float.IsNaN(cluster.ParentError))
                {
                    return $"cluster {index} has bounds or errors that are not finite";
                }
            }
            return null;
        }

        // The voxel size, the brick headers (corner, first rank, a mask with voxels) against the voxel count, and the
        // density and material slot of each voxel.
        private string FindBrickDamage(in VgCluster cluster)
        {
            if (cluster.VoxelSteps < 1 || cluster.VoxelSteps > MaximumVoxelSteps ||
                (cluster.Packing & VgCluster.BrickUnusedBits) != 0)
                return "has a damaged packing";
            int bricks = cluster.BrickCount;
            if (cluster.VertexCount > (long)bricks * BrickVoxels)
                return $"has {cluster.VertexCount} voxels (at most {bricks * BrickVoxels})";
            // The voxel words of paged data are in its pages: the build checked them in the full data.
            if (Paged != null) return null;

            long first = cluster.TriangleStart + (long)bricks * BrickHeaderWords;
            if (first + cluster.VertexCount > Triangles.Length) return "is outside the voxel stream";

            long occupied = 0;
            for (int brick = 0; brick < bricks; brick++)
            {
                long header = cluster.TriangleStart + (long)brick * BrickHeaderWords;
                if (Triangles[header] >> 30 != 0) return $"has a damaged corner of brick {brick}";
                if (Triangles[header + 1] != occupied) return $"has a damaged first rank of brick {brick}";
                int voxels = 0;
                for (int word = 0; word < BrickMaskWords; word++)
                {
                    voxels += CountBits(Triangles[header + 2 + word]);
                }
                if (voxels == 0) return $"has an empty brick {brick}";
                occupied += voxels;
            }
            if (occupied != cluster.VertexCount) return $"has {occupied} mask voxels and {cluster.VertexCount} voxels";

            for (long voxel = first; voxel < first + cluster.VertexCount; voxel++)
            {
                uint value = Triangles[voxel];
                if ((value & 255u) == 0 || value >> 29 != 0 || (int)(value >> 8 & 31) >= MaterialCount)
                    return $"has a damaged voxel {voxel - first}";
            }
            return null;
        }

        private static int CountBits(uint value)
        {
            int count = 0;
            for (; value != 0; value &= value - 1)
            {
                count++;
            }
            return count;
        }

        private static bool IsFinite(Vector4 value)
        {
            return float.IsFinite(value.x) && float.IsFinite(value.y) && float.IsFinite(value.z) && float.IsFinite(value.w);
        }

        private static bool IsFinite(Vector3 value)
        {
            return float.IsFinite(value.x) && float.IsFinite(value.y) && float.IsFinite(value.z);
        }

        /// <summary>A copy that shares the arrays and objects of this data.</summary>
        public VgMeshData ShallowCopy()
        {
            return (VgMeshData)MemberwiseClone();
        }

        /// <summary>The words of one cluster in <see cref="AttributeRanges"/> for a component count.</summary>
        public static int RangeStrideOf(int componentCount)
        {
            return componentCount + (componentCount + 3) / 4;
        }
    }

    /// <summary>
    /// One cluster in the GPU layout (128 bytes, 16-byte rows). A view draws the cluster when its own error projects
    /// to at most the pixel limit and its parent error projects to more (<see cref="ClusterDagSelection"/>).
    /// </summary>
    [Serializable]
    [StructLayout(LayoutKind.Sequential)]
    public struct VgCluster
    {
        /// <summary>The size of the struct in bytes.</summary>
        public const int Stride = 128;

        /// <summary>The parent error of a root cluster. It never projects under a pixel limit.</summary>
        public const float RootParentError = 1e30f;

        /// <summary>Culling sphere of the cluster vertices (xyz center, w radius), grown by one grid step.</summary>
        public Vector4 Sphere;

        /// <summary>Sphere of the error of this cluster. Equal for all clusters made from the same group.</summary>
        public Vector4 LodSphere;

        /// <summary>Sphere of the parent group error. Equal for all clusters of the same group.</summary>
        public Vector4 ParentSphere;

        /// <summary>Center of the tight box of the quantized cluster vertices.</summary>
        public Vector3 BoxCenter;

        /// <summary>Object-space error of this cluster against the source surface. 0 on level 0.</summary>
        public float LodError;

        /// <summary>Half size of the tight box of the quantized cluster vertices.</summary>
        public Vector3 BoxExtent;

        /// <summary>Object-space error of the parent group, or <see cref="RootParentError"/> for a root.</summary>
        public float ParentError;

        /// <summary>The grid point of position offset 0.</summary>
        public Vector3Int GridMin;

        /// <summary>
        /// Bit counts. Bits 0 to 14: position x, y and z (5 bits each). Bits 15 to 18: one local vertex index. Bits 19
        /// to 21: the material slot (0 when the cluster has one material). Bits 22 to 31: the attributes of one vertex.
        /// A voxel cluster: bits 5 to 11 the brick count - 1 (<see cref="BrickCount"/>), bits 22 to 31 the attributes of
        /// one voxel, the other bits 0.
        /// </summary>
        public uint Packing;

        /// <summary>First word of the cluster in <see cref="VgMeshData.Positions"/>.</summary>
        public uint PositionStart;

        /// <summary>First word of the cluster in <see cref="VgMeshData.Attributes"/>.</summary>
        public uint AttributeStart;

        /// <summary>The number of cluster vertices.</summary>
        public uint VertexCount;

        /// <summary>First word of the cluster in <see cref="VgMeshData.Triangles"/>.</summary>
        public uint TriangleStart;

        /// <summary>
        /// Bits 0 to 7: the number of triangles (<see cref="TriangleCount"/>). Bits 8 to 31: the longest triangle edge in
        /// grid steps (<see cref="LongestEdgeSteps"/>).
        /// </summary>
        public uint TriangleWord;

        /// <summary>The first bit of the longest edge in <see cref="TriangleWord"/>.</summary>
        public const int EdgeShift = 8;

        /// <summary>The longest edge that <see cref="TriangleWord"/> can hold, in grid steps.</summary>
        public const uint MaximumEdgeSteps = uint.MaxValue >> EdgeShift;

        /// <summary>The bits of the triangle count in <see cref="TriangleWord"/>.</summary>
        public const uint TriangleCountMask = (1u << EdgeShift) - 1u;

        /// <summary>
        /// The number of triangles. At most <see cref="ClusterDagSettings.ClusterTriangles"/>. 0 for a voxel brick.
        /// </summary>
        public uint TriangleCount
        {
            readonly get => TriangleWord & TriangleCountMask;
            set => TriangleWord = TriangleWord & ~TriangleCountMask | value & TriangleCountMask;
        }

        /// <summary>
        /// The longest edge of the triangles in grid steps, rounded up. 0 when the length is not known, for a voxel brick and
        /// for a card reference.
        /// </summary>
        public uint LongestEdgeSteps
        {
            readonly get => TriangleWord >> EdgeShift;
            set => TriangleWord = TriangleWord & TriangleCountMask | value << EdgeShift;
        }

        /// <summary>
        /// Bits 0 to 7: the level of the cluster (0 is the source). Bits 8 to 31: the card index + 1 of an assembly card
        /// cluster (<see cref="Card"/>), else 0.
        /// </summary>
        public uint Level;

        /// <summary>The first bit of the card in <see cref="Level"/>.</summary>
        public const int CardShift = 8;

        /// <summary>The level of the cluster (0 is the source).</summary>
        public int LevelIndex => (int)(Level & 255u);

        /// <summary>
        /// The card of an assembly card cluster (index into the cards of <see cref="VgMeshData.Assembly"/>), or -1. The
        /// cluster shows the part root of the card; the finer levels of the part are in its part data.
        /// </summary>
        public int Card => (int)(Level >> CardShift) - 1;

        /// <summary>Bit n is set when a triangle of the cluster uses material slot n.</summary>
        public uint MaterialMask;

        /// <summary>The group that this cluster belongs to, or -1 for a root cluster.</summary>
        public int Group;

        /// <summary>The bits of the x position code of a vertex.</summary>
        public int PositionBitsX => (int)(Packing & 31);
        /// <summary>The bits of the y position code of a vertex.</summary>
        public int PositionBitsY => (int)(Packing >> 5 & 31);
        /// <summary>The bits of the z position code of a vertex.</summary>
        public int PositionBitsZ => (int)(Packing >> 10 & 31);
        /// <summary>The bits of a cluster-local vertex index in the triangle stream.</summary>
        public int IndexBits => (int)(Packing >> 15 & 15);
        /// <summary>The bits of the material slot of a triangle (0 when the cluster has one material).</summary>
        public int MaterialBits => (int)(Packing >> 19 & 7);
        /// <summary>The bits of all attribute codes of one vertex.</summary>
        public int AttributeBits => (int)(Packing >> 22);

        // The Packing bits that a voxel cluster does not use (they are 0).
        internal const uint BrickUnusedBits = 0x003FF01Fu;

        /// <summary>
        /// True for a voxel brick: a cluster without triangles whose occupied voxels stand in for its vertices (see
        /// <see cref="VgMeshData"/>).
        /// </summary>
        public bool IsBrick => TriangleCount == 0 && VertexCount > 0;

        /// <summary>
        /// True for an assembly card reference (<see cref="Card"/>): a record without vertices and triangles. Its card
        /// draws the part of the card (<see cref="VgMeshData.Assembly"/>), placed by the card corners.
        /// </summary>
        public bool IsCardReference => TriangleCount == 0 && VertexCount == 0;

        /// <summary>
        /// The voxel edge of a voxel cluster in grid steps (1 to <see cref="VgMeshData.MaximumVoxelSteps"/>). A voxel
        /// cluster stores no positions: its <see cref="PositionStart"/> holds the edge.
        /// </summary>
        public int VoxelSteps => (int)PositionStart;

        /// <summary>The bricks of a voxel cluster (1 to <see cref="VgMeshData.MaximumClusterBricks"/>).</summary>
        public int BrickCount => (int)(Packing >> 5 & 127) + 1;

        /// <summary>The first word of the voxel words of a voxel cluster in <see cref="VgMeshData.Triangles"/>.</summary>
        public long VoxelWordStart => TriangleStart + (long)BrickCount * VgMeshData.BrickHeaderWords;

        /// <summary>Packs the <see cref="Packing"/> of a voxel cluster.</summary>
        public static uint PackBrickBits(int brickCount, int attribute)
        {
            return (uint)((brickCount - 1) << 5 | attribute << 22);
        }

        /// <summary>Packs the bit counts of <see cref="Packing"/>.</summary>
        public static uint PackBits(int positionX, int positionY, int positionZ, int index, int material, int attribute)
        {
            return (uint)(positionX | positionY << 5 | positionZ << 10 | index << 15 | material << 19 |
                attribute << 22);
        }
    }

    /// <summary>A vertex channel of <see cref="VgMeshData.Attributes"/>.</summary>
    public enum VgVertexChannel : byte
    {
        Normal,
        NormalW,
        Color,
        Uv0,
        Uv1,
        Uv2,
        Uv3
    }

    /// <summary>How the components of a vertex channel become integer codes.</summary>
    public enum VgAttributeEncoding : byte
    {
        /// <summary>Unit vector as two octahedral codes of <see cref="VgVertexField.Precision"/> bits. Normals only.</summary>
        Octahedral,

        /// <summary>The bits of the nearest 16-bit float, in an order that follows the value.</summary>
        Half,

        /// <summary>An 8-bit 0 to 1 value. Values outside 0 to 1 are clamped.</summary>
        Unorm8,

        /// <summary>The bits of the 32-bit float, in an order that follows the value.</summary>
        Float,

        /// <summary>
        /// The nearest multiple of a power-of-two step (2 to the power of <see cref="VgVertexField.Precision"/>). The
        /// error is at most half a step. Small ranges around zero pack better than <see cref="Half"/>.
        /// </summary>
        Fixed,

        /// <summary>
        /// A discrete value, such as the element of a wind skeleton (a texel centre, as a bone index): stored as
        /// <see cref="Fixed"/> (the vertex field says Fixed), but the simplifier neither weighs nor blends it, so a new
        /// vertex of a coarser level takes the value of its source vertex (as Unreal Nanite keeps bone influences).
        /// UV channels only (a build setting).
        /// </summary>
        Index
    }

    /// <summary>One vertex channel of <see cref="VgMeshData.Attributes"/>.</summary>
    [Serializable]
    public struct VgVertexField
    {
        /// <summary>The vertex channel of the field.</summary>
        public VgVertexChannel Channel;
        /// <summary>The encoding of the field.</summary>
        public VgAttributeEncoding Encoding;

        /// <summary>The number of source components (1 to 4).</summary>
        public byte Components;

        /// <summary>
        /// Octahedral: the bits of each code (8 to 16). Fixed: the exponent of the step (step = 2^Precision). Else 0.
        /// </summary>
        public sbyte Precision;

        /// <summary>The number of codes: 2 for an octahedral normal, else the source components.</summary>
        public int CodeCount => Encoding == VgAttributeEncoding.Octahedral ? 2 : Components;
    }
}
