using System;
using System.Runtime.CompilerServices;

namespace LoogaSoft.VirtualGeometry
{
    /// <summary>
    /// Finds the longest triangle edge of each cluster (<see cref="VgCluster.LongestEdgeSteps"/>). The camera selection uses
    /// it to choose the raster of a cluster, as Unreal Nanite uses the edge length of its clusters. Runs on any thread.
    /// </summary>
    internal static class VgClusterEdges
    {
        /// <summary>
        /// True when the data is older than the edge lengths and holds the vertices to find them. Paged data keeps its
        /// vertices in a page file.
        /// </summary>
        public static bool IsMissing(VgMeshData data)
        {
            if (data.Paged != null) return false;

            // The last cluster: a file that was updated only in part is then updated again.
            for (int index = data.Clusters.Length - 1; index >= 0; index--)
            {
                VgCluster cluster = data.Clusters[index];
                if (cluster.TriangleCount != 0) return cluster.LongestEdgeSteps == 0;
            }
            return false;
        }

        /// <summary>Writes the longest edge of each triangle cluster into its record.</summary>
        public static void Fill(VgMeshData data)
        {
            Span<int> positions = stackalloc int[VgMeshData.MaximumClusterVertices * 3];
            for (int index = 0; index < data.Clusters.Length; index++)
            {
                ref VgCluster cluster = ref data.Clusters[index];
                int triangles = (int)cluster.TriangleCount;
                int vertices = (int)cluster.VertexCount;
                if (triangles == 0 || vertices > VgMeshData.MaximumClusterVertices) continue;

                ReadPositions(data, cluster, vertices, positions);
                cluster.LongestEdgeSteps = LongestEdge(data, cluster, triangles, vertices, positions);
            }
        }

        // The grid positions of the vertices. The grid minimum does not change an edge.
        private static void ReadPositions(VgMeshData data, in VgCluster cluster, int vertices, Span<int> positions)
        {
            int bitsX = cluster.PositionBitsX;
            int bitsY = cluster.PositionBitsY;
            int bitsZ = cluster.PositionBitsZ;
            long bit = cluster.PositionStart * 32L;
            for (int component = 0; component < vertices * 3; component += 3)
            {
                positions[component] = (int)data.Positions.ReadBits(ref bit, bitsX);
                positions[component + 1] = (int)data.Positions.ReadBits(ref bit, bitsY);
                positions[component + 2] = (int)data.Positions.ReadBits(ref bit, bitsZ);
            }
        }

        // The longest edge in grid steps, rounded up. At least 1: 0 means that the length is not known.
        private static uint LongestEdge(VgMeshData data, in VgCluster cluster, int triangles, int vertices,
            ReadOnlySpan<int> positions)
        {
            int indexBits = cluster.IndexBits;
            int materialBits = cluster.MaterialBits;
            long bit = cluster.TriangleStart * 32L;
            double longest = 0.0;
            for (int triangle = 0; triangle < triangles; triangle++)
            {
                int a = (int)data.Triangles.ReadBits(ref bit, indexBits);
                int b = (int)data.Triangles.ReadBits(ref bit, indexBits);
                int c = (int)data.Triangles.ReadBits(ref bit, indexBits);
                bit += materialBits;
                // The rasters draw no triangle with a corner outside the vertices.
                if (Math.Max(a, Math.Max(b, c)) >= vertices) continue;

                longest = Math.Max(longest, SquaredLength(positions, a, b));
                longest = Math.Max(longest, SquaredLength(positions, b, c));
                longest = Math.Max(longest, SquaredLength(positions, c, a));
            }
            double steps = Math.Max(Math.Ceiling(Math.Sqrt(longest)), 1.0);
            return steps <= VgCluster.MaximumEdgeSteps ? (uint)steps : 0u;
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private static double SquaredLength(ReadOnlySpan<int> positions, int from, int to)
        {
            double x = positions[from * 3] - positions[to * 3];
            double y = positions[from * 3 + 1] - positions[to * 3 + 1];
            double z = positions[from * 3 + 2] - positions[to * 3 + 2];
            return x * x + y * y + z * z;
        }
    }
}
