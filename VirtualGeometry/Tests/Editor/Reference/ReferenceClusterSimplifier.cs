using System;
using System.Collections.Generic;
using System.Runtime.InteropServices;
using UnityEngine;

namespace LoogaSoft.VirtualGeometry.Tests
{
    /// <summary>
    /// Managed reference of <see cref="ClusterSimplifier"/>: the same meshoptimizer call through a managed P/Invoke. The
    /// group input, the locks and the result mapping are independent of the Burst code, so the parity test checks the
    /// Burst weld, partitioner, locks and vertex mapping. Materials are not part of the reference builder.
    /// </summary>
    internal static class ReferenceClusterSimplifier
    {
        private const uint ErrorAbsolute = 1u << 2;
        private const uint Permissive = 1u << 5;
        private const uint StrictTopology = 1u << 28;
        private const byte VertexLock = 1;
        private const float ColorWeight = 1f;

        [DllImport("meshoptimizer_looga", CallingConvention = CallingConvention.Cdecl)]
        private static extern ulong meshopt_simplifyWithAttributes(uint[] destination, uint[] indices, ulong indexCount,
            float[] positions, ulong vertexCount, ulong positionStride, float[] attributes, ulong attributeStride,
            float[] attributeWeights, ulong attributeCount, byte[] vertexLock, ulong targetIndexCount, float targetError,
            uint options, float[] resultError);

        /// <summary>
        /// Simplifies the triangles in place to about the target count. False when the result does not keep the group
        /// surface (the edges that are not used by exactly two triangles change), after the removal of flaps.
        /// </summary>
        /// <param name="indices">Source vertex indices, three for each triangle. Replaced by the result.</param>
        /// <param name="targetTriangles">The triangle count to stop at.</param>
        /// <param name="weld">The position classes of the source vertices.</param>
        /// <param name="attributes">Source vertex attributes (the color). Can be null.</param>
        /// <param name="locked">Locked classes.</param>
        public static bool Simplify(List<int> indices, int targetTriangles, ReferenceClusterWeld weld,
            Vector4[] attributes, HashSet<int> locked)
        {
            Dictionary<long, int> inputEdges = OpenEdges(indices, weld);
            var localOf = new Dictionary<int, int>();
            var sources = new List<int>();
            var localIndices = new uint[indices.Count];
            for (int corner = 0; corner < indices.Count; corner++)
            {
                if (!localOf.TryGetValue(indices[corner], out int local))
                {
                    local = sources.Count;
                    localOf.Add(indices[corner], local);
                    sources.Add(indices[corner]);
                }
                localIndices[corner] = (uint)local;
            }

            int stride = attributes != null ? 4 : 0;
            var positions = new float[sources.Count * 3];
            var values = new List<float>(sources.Count * stride);
            var flags = new byte[sources.Count];
            for (int local = 0; local < sources.Count; local++)
            {
                int positionClass = weld.ClassOf[sources[local]];
                Vector3 position = weld.Positions[positionClass];
                positions[local * 3] = position.x;
                positions[local * 3 + 1] = position.y;
                positions[local * 3 + 2] = position.z;
                if (attributes != null)
                {
                    Vector4 color = attributes[sources[local]];
                    values.AddRange(new[] { color.x, color.y, color.z, color.w });
                }
                flags[local] = locked.Contains(positionClass) ? VertexLock : (byte)0;
            }
            var weights = new List<float>();
            if (attributes != null) weights.AddRange(new[] { ColorWeight, ColorWeight, ColorWeight, ColorWeight });

            var result = new uint[localIndices.Length];
            int count = (int)meshopt_simplifyWithAttributes(result, localIndices, (ulong)localIndices.Length, positions,
                (ulong)sources.Count, 12, stride > 0 ? values.ToArray() : null, (ulong)(stride * sizeof(float)),
                stride > 0 ? weights.ToArray() : null, (ulong)stride, flags, (ulong)(Mathf.Max(1, targetTriangles) * 3),
                float.MaxValue, ErrorAbsolute | Permissive | StrictTopology, null);
            indices.Clear();
            for (int corner = 0; corner < count; corner++)
            {
                indices.Add(sources[(int)result[corner]]);
            }

            // Flaps: two triangles on the same classes with opposite winding.
            var byClasses = new Dictionary<(int, int, int), List<int>>();
            for (int triangle = 0; triangle < indices.Count / 3; triangle++)
            {
                int[] sorted = { weld.ClassOf[indices[triangle * 3]], weld.ClassOf[indices[triangle * 3 + 1]],
                    weld.ClassOf[indices[triangle * 3 + 2]] };
                Array.Sort(sorted);
                var key = (sorted[0], sorted[1], sorted[2]);
                if (!byClasses.TryGetValue(key, out List<int> triangles)) byClasses.Add(key, triangles = new List<int>());
                triangles.Add(triangle);
            }
            var removed = new HashSet<int>();
            foreach (List<int> triangles in byClasses.Values)
            {
                if (triangles.Count == 1) continue;
                if (triangles.Count != 2 || Winding(indices, triangles[0], weld) == Winding(indices, triangles[1], weld))
                {
                    return false;
                }
                removed.UnionWith(triangles);
            }
            if (removed.Count > 0)
            {
                var kept = new List<int>(indices.Count);
                for (int triangle = 0; triangle < indices.Count / 3; triangle++)
                {
                    if (removed.Contains(triangle)) continue;
                    kept.AddRange(new[] { indices[triangle * 3], indices[triangle * 3 + 1], indices[triangle * 3 + 2] });
                }
                indices.Clear();
                indices.AddRange(kept);
            }

            Dictionary<long, int> outputEdges = OpenEdges(indices, weld);
            if (outputEdges.Count != inputEdges.Count) return false;
            foreach (KeyValuePair<long, int> edge in inputEdges)
            {
                if (!outputEdges.TryGetValue(edge.Key, out int uses) || uses != edge.Value) return false;
            }
            return true;
        }

        // True for one of the two windings of a triangle on its classes.
        private static bool Winding(List<int> indices, int triangle, ReferenceClusterWeld weld)
        {
            int a = weld.ClassOf[indices[triangle * 3]];
            int b = weld.ClassOf[indices[triangle * 3 + 1]];
            int c = weld.ClassOf[indices[triangle * 3 + 2]];
            return a < b ? (b < c || c < a) : (b < c && c < a);
        }

        // The class edges that are not used by exactly two triangles, with their use counts.
        private static Dictionary<long, int> OpenEdges(List<int> indices, ReferenceClusterWeld weld)
        {
            var open = new Dictionary<long, int>();
            foreach (KeyValuePair<long, int> edge in weld.EdgeCounts(indices))
            {
                if (edge.Value != 2) open.Add(edge.Key, edge.Value);
            }
            return open;
        }
    }
}
