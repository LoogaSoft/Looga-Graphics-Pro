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
    /// <see cref="VgMeshDecoder"/> is the CPU reference of the decoding.
    /// </remarks>
    [Serializable]
    public sealed class VgMeshData
    {
        /// <summary>The version of the data format. A reader refuses other versions.</summary>
        public const int FormatVersion = 1;

        /// <summary>Most material slots of one mesh.</summary>
        public const int MaximumMaterials = 32;

        /// <summary>Most vertices of one cluster (9-bit local indices).</summary>
        public const int MaximumClusterVertices = 512;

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
        public VgCluster[] Clusters;

        /// <summary>Bit-packed grid offsets of the cluster vertices.</summary>
        public uint[] Positions;

        /// <summary>Bit-packed attribute codes of the cluster vertices.</summary>
        public uint[] Attributes;

        /// <summary>The minimum code and the bits of each component, for each cluster.</summary>
        public uint[] AttributeRanges;

        /// <summary>Bit-packed triangles of the clusters.</summary>
        public uint[] Triangles;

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
        /// material counts, the stream lengths and finite bounds. Returns null when the data is safe to upload, else the
        /// first problem. Damaged data must not reach the GPU: a wrong count there can stall the GPU until the driver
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
                if (cluster.VertexCount < 1 || cluster.VertexCount > MaximumClusterVertices)
                    return $"cluster {index} has {cluster.VertexCount} vertices (1 to {MaximumClusterVertices})";
                if (cluster.TriangleCount < 1 || cluster.TriangleCount > MaximumClusterTriangles)
                    return $"cluster {index} has {cluster.TriangleCount} triangles (1 to {MaximumClusterTriangles})";
                if (!IsFinite(cluster.Sphere) || !IsFinite(cluster.BoxCenter) || !IsFinite(cluster.BoxExtent) ||
                    float.IsNaN(cluster.LodError) || float.IsNaN(cluster.ParentError))
                {
                    return $"cluster {index} has bounds or errors that are not finite";
                }
            }
            return null;
        }

        private static bool IsFinite(Vector4 value)
        {
            return float.IsFinite(value.x) && float.IsFinite(value.y) && float.IsFinite(value.z) && float.IsFinite(value.w);
        }

        private static bool IsFinite(Vector3 value)
        {
            return float.IsFinite(value.x) && float.IsFinite(value.y) && float.IsFinite(value.z);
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

        /// <summary>The number of triangles. At most <see cref="ClusterDagSettings.ClusterTriangles"/>.</summary>
        public uint TriangleCount;

        /// <summary>Level of the cluster. 0 is the source.</summary>
        public uint Level;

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
        Fixed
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
