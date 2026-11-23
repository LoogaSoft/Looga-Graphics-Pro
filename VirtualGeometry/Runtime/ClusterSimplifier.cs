using System;
using System.Runtime.InteropServices;
using Unity.Collections;
using Unity.Collections.LowLevel.Unsafe;
using Unity.Mathematics;

namespace LoogaSoft.VirtualGeometry
{
    /// <summary>
    /// Simplifies one cluster group with meshoptimizer 1.3 (<c>meshopt_simplifyWithAttributes</c>, MIT license, see
    /// "Third Party Notices.md"), patched for strict group topology. The result indexes the source vertex buffer.
    /// Locked classes never move: the group border stays equal to the neighbor groups.
    /// </summary>
    /// <remarks>
    /// The group becomes a small vertex buffer: one vertex for each source vertex and material slot, at the position
    /// of its class, so vertices of one class have equal positions and meshoptimizer welds them. Vertices of one class
    /// with other attributes or other materials are attribute seams. The permissive mode can collapse across seams;
    /// classes at a material border are protected, so a material border stays a border. The error metric holds the
    /// positions and the color (weight 1), not the normals: the cut follows the geometric error that a group carries up,
    /// and positions only gave the fewest triangles at 1 px with no visible loss (stage M step 3, normal weights 0 to
    /// 0.5 measured). The native library ships for Windows x64 only
    /// (<see cref="IsSupported"/>). Burst calls it directly. All scratch lists use the persistent allocator and are
    /// disposed. Stock meshoptimizer checks a collapse for flips only. Then it can fold two triangles onto the same three
    /// vertices (a flap), and it can join two locked border vertices with a new edge that reaches across a concave group
    /// border, where the neighbor group covers the same spot again: a cut draws that area twice. The patch option
    /// <c>meshopt_SimplifyLoogaStrictTopology</c> rejects those collapses (the link condition, and our former rule: no
    /// new edge between two locked vertices). The result checks below stay as a safety net.
    /// </remarks>
    internal static class ClusterSimplifier
    {
        // The patched build has its own name, so it does not clash with a stock meshoptimizer plugin of another package.
        private const string Library = "meshoptimizer_looga";

        // meshopt_SimplifyErrorAbsolute, meshopt_SimplifyPermissive and the patch option
        // meshopt_SimplifyLoogaStrictTopology (meshoptimizer.h of the patched source).
        private const uint ErrorAbsolute = 1u << 2;
        private const uint Permissive = 1u << 5;
        private const uint StrictTopology = 1u << 28;

        // meshopt_SimplifyVertex_Lock and meshopt_SimplifyVertex_Protect.
        private const byte VertexLock = 1;
        private const byte VertexProtect = 2;

        // The color as the former simplifier weighted it against the geometry.
        private const float ColorWeight = 1f;

        // 0: not checked, 1: the library loads, -1: it does not.
        private static int s_Loadable;

        /// <summary>
        /// True when this process can load the native simplifier: a Windows x64 editor or player with the plugin.
        /// Elsewhere, <see cref="ClusterDagBuilder"/> cannot build. Data built in a Windows editor draws on every
        /// platform. A missing plugin must not reach the jobs: Burst then runs them without it and every group fails.
        /// </summary>
        public static bool IsSupported
        {
            get
            {
                if (!RuntimeInformation.IsOSPlatform(OSPlatform.Windows) ||
                    RuntimeInformation.ProcessArchitecture != Architecture.X64)
                {
                    return false;
                }
                if (s_Loadable == 0)
                {
                    s_Loadable = CanLoad() ? 1 : -1;
                }
                return s_Loadable > 0;
            }
        }

        // Simplifies one triangle (a real call, so the library and the entry point load).
        private static unsafe bool CanLoad()
        {
            float* positions = stackalloc float[9] { 0f, 0f, 0f, 1f, 0f, 0f, 0f, 1f, 0f };
            uint* triangle = stackalloc uint[3] { 0, 1, 2 };
            uint* result = stackalloc uint[3];
            try
            {
                return meshopt_simplifyWithAttributes(result, triangle, 3, positions, 3, 12, null, 0, null, 0, null, 3,
                    float.MaxValue, ErrorAbsolute, null) == 3;
            }
            catch (DllNotFoundException)
            {
                return false;
            }
            catch (EntryPointNotFoundException)
            {
                return false;
            }
        }

        // size_t is 64 bits on Windows x64, the only platform of the library.
        [DllImport(Library, CallingConvention = CallingConvention.Cdecl)]
        private static extern unsafe ulong meshopt_simplifyWithAttributes(uint* destination, uint* indices,
            ulong indexCount, float* positions, ulong vertexCount, ulong positionStride, float* attributes,
            ulong attributeStride, float* attributeWeights, ulong attributeCount, byte* vertexLock,
            ulong targetIndexCount, float targetError, uint options, float* resultError);

        // Attempts of one group. Each failed attempt locks more vertices.
        private const int MaximumAttempts = 4;

        /// <summary>
        /// Simplifies the triangles in place to about the target count. False when no attempt keeps the group surface;
        /// the group then does not simplify.
        /// </summary>
        /// <remarks>
        /// A result keeps the group surface when the edges that are not used by exactly two triangles (the group
        /// border, the mesh border and non-manifold edges) stay the same, and no new edge is an edge of another group of
        /// the level. Such an edge reaches across a concave group border, and a cut then draws that area twice. Flaps
        /// are removed first. After a failed attempt, the input vertices next to both ends of each failed edge are
        /// locked and the simplification runs again.
        /// </remarks>
        /// <param name="indices">Source vertex indices, three for each triangle. Replaced by the result.</param>
        /// <param name="targetTriangles">The triangle count to stop at.</param>
        /// <param name="weld">The position classes of the source vertices.</param>
        /// <param name="attributes">Source vertex attributes (the color), or an empty array.</param>
        /// <param name="locked">One entry for each class. Not zero for a locked class.</param>
        /// <param name="levelEdges">The class edges of all clusters of the level, sorted, each key once.</param>
        /// <param name="materials">The material slot of each triangle. Replaced by the slots of the result.</param>
        public static unsafe bool Simplify(ref UnsafeList<int> indices, int targetTriangles, in ClusterWeldView weld,
            in NativeArray<float4> attributes, in NativeArray<byte> locked, in NativeArray<long> levelEdges,
            ref UnsafeList<int> materials)
        {
            bool hasColors = attributes.Length > 0;
            int stride = hasColors ? 4 : 0;
            int cornerCount = indices.Length;
            var inputEdges = new UnsafeList<long>(cornerCount + 1, Allocator.Persistent);
            var inputOpen = new UnsafeList<EdgeUse>(64, Allocator.Persistent);
            ClassEdges(indices, weld, ref inputEdges);
            OpenEdges(inputEdges, ref inputOpen);

            // One local vertex for each source vertex and material slot.
            var localOf = new UnsafeHashMap<long, int>(cornerCount, Allocator.Persistent);
            var sourceOf = new UnsafeList<int>(cornerCount, Allocator.Persistent);
            var materialOf = new UnsafeList<int>(cornerCount, Allocator.Persistent);
            var localIndices = new UnsafeList<uint>(cornerCount, Allocator.Persistent);
            for (int corner = 0; corner < cornerCount; corner++)
            {
                int vertex = indices[corner];
                int material = materials[corner / 3];
                long key = (long)material << 32 | (uint)vertex;
                if (!localOf.TryGetValue(key, out int local))
                {
                    local = sourceOf.Length;
                    localOf.Add(key, local);
                    sourceOf.Add(vertex);
                    materialOf.Add(material);
                }
                localIndices.Add((uint)local);
            }

            // Classes with more than one material slot in the group lie on a material border.
            int vertexCount = sourceOf.Length;
            var classMaterial = new UnsafeHashMap<int, int>(vertexCount, Allocator.Persistent);
            var materialBorder = new UnsafeHashSet<int>(16, Allocator.Persistent);
            for (int local = 0; local < vertexCount; local++)
            {
                int positionClass = weld.ClassOf[sourceOf[local]];
                if (!classMaterial.TryGetValue(positionClass, out int material))
                {
                    classMaterial.Add(positionClass, materialOf[local]);
                }
                else if (material != materialOf[local])
                {
                    materialBorder.Add(positionClass);
                }
            }

            var positions = new UnsafeList<float3>(vertexCount, Allocator.Persistent);
            var values = new UnsafeList<float>(math.max(1, vertexCount * stride), Allocator.Persistent);
            var flags = new UnsafeList<byte>(vertexCount, Allocator.Persistent);
            for (int local = 0; local < vertexCount; local++)
            {
                int vertex = sourceOf[local];
                int positionClass = weld.ClassOf[vertex];
                positions.Add(weld.Positions[positionClass]);
                if (hasColors)
                {
                    float4 color = attributes[vertex];
                    values.Add(color.x);
                    values.Add(color.y);
                    values.Add(color.z);
                    values.Add(color.w);
                }
                byte flag = locked[positionClass] != 0 ? VertexLock : (byte)0;
                if (materialBorder.Contains(positionClass))
                {
                    flag |= VertexProtect;
                }
                flags.Add(flag);
            }
            float* weights = stackalloc float[4] { ColorWeight, ColorWeight, ColorWeight, ColorWeight };

            // The destination needs room for the whole input (meshoptimizer.h).
            var result = new UnsafeList<uint>(cornerCount, Allocator.Persistent);
            result.Resize(cornerCount);
            var outputEdges = new UnsafeList<long>(cornerCount + 1, Allocator.Persistent);
            var outputOpen = new UnsafeList<EdgeUse>(inputOpen.Length + 1, Allocator.Persistent);
            var failed = new UnsafeList<long>(16, Allocator.Persistent);
            bool kept = false;
            for (int attempt = 0; attempt < MaximumAttempts && !kept; attempt++)
            {
                int resultCount = (int)meshopt_simplifyWithAttributes(result.Ptr, localIndices.Ptr,
                    (ulong)cornerCount, (float*)positions.Ptr, (ulong)vertexCount, (ulong)sizeof(float3),
                    stride > 0 ? values.Ptr : null, (ulong)(stride * sizeof(float)), stride > 0 ? weights : null,
                    (ulong)stride, flags.Ptr, (ulong)(math.max(1, targetTriangles) * 3), float.MaxValue,
                    ErrorAbsolute | Permissive | StrictTopology, null);

                indices.Clear();
                materials.Clear();
                for (int corner = 0; corner < resultCount; corner += 3)
                {
                    uint a = result[corner];
                    uint b = result[corner + 1];
                    uint c = result[corner + 2];
                    indices.Add(sourceOf[(int)a]);
                    indices.Add(sourceOf[(int)b]);
                    indices.Add(sourceOf[(int)c]);
                    // Protected material borders keep the corners of a triangle in one slot. The majority decides if
                    // not.
                    int second = materialOf[(int)b];
                    materials.Add(second == materialOf[(int)c] ? second : materialOf[(int)a]);
                }

                failed.Clear();
                bool onlyFlaps = RemoveRepeats(ref indices, ref materials, weld, ref failed);
                ClassEdges(indices, weld, ref outputEdges);
                OpenEdges(outputEdges, ref outputOpen);
                bool sameOpen = SameOpenEdges(inputOpen, outputOpen);
                // Removed flaps are no failure when the surface is right without them.
                if (onlyFlaps && sameOpen)
                {
                    failed.Clear();
                }
                AddCrossingEdges(outputEdges, inputEdges, levelEdges, ref failed);
                kept = onlyFlaps && sameOpen && failed.Length == 0;
                if (!kept && !LockAround(failed, inputEdges, weld, sourceOf, ref flags)) break;
            }

            failed.Dispose();
            outputOpen.Dispose();
            outputEdges.Dispose();
            result.Dispose();
            flags.Dispose();
            values.Dispose();
            positions.Dispose();
            materialBorder.Dispose();
            classMaterial.Dispose();
            localIndices.Dispose();
            materialOf.Dispose();
            sourceOf.Dispose();
            localOf.Dispose();
            inputOpen.Dispose();
            inputEdges.Dispose();
            return kept;
        }

        #region Result Checks
        private struct EdgeUse
        {
            public long Key;
            public int Count;
        }

        // The classes of a triangle (the smallest first, then the other two in order) and its winding.
        private struct TriangleKey : IComparable<TriangleKey>
        {
            public int3 Classes;
            public bool Reversed;
            public int Triangle;

            public int CompareTo(TriangleKey other)
            {
                if (Classes.x != other.Classes.x) return Classes.x.CompareTo(other.Classes.x);
                if (Classes.y != other.Classes.y) return Classes.y.CompareTo(other.Classes.y);
                if (Classes.z != other.Classes.z) return Classes.z.CompareTo(other.Classes.z);
                return Triangle.CompareTo(other.Triangle);
            }
        }

        // The class edge of each triangle side, sorted (an edge of two triangles appears twice).
        private static void ClassEdges(in UnsafeList<int> indices, in ClusterWeldView weld, ref UnsafeList<long> edges)
        {
            edges.Clear();
            for (int corner = 0; corner < indices.Length; corner += 3)
            {
                for (int edge = 0; edge < 3; edge++)
                {
                    edges.Add(ClusterWeld.EdgeKey(weld.ClassOf[indices[corner + edge]],
                        weld.ClassOf[indices[corner + (edge + 1) % 3]]));
                }
            }
            edges.Sort();
        }

        // The edges that are not used by exactly two triangles, with their use counts, in key order.
        private static void OpenEdges(in UnsafeList<long> edges, ref UnsafeList<EdgeUse> open)
        {
            open.Clear();
            for (int start = 0; start < edges.Length;)
            {
                int end = start + 1;
                while (end < edges.Length && edges[end] == edges[start]) end++;
                if (end - start != 2)
                {
                    open.Add(new EdgeUse { Key = edges[start], Count = end - start });
                }
                start = end;
            }
        }

        private static bool SameOpenEdges(in UnsafeList<EdgeUse> input, in UnsafeList<EdgeUse> output)
        {
            if (input.Length != output.Length) return false;

            for (int index = 0; index < input.Length; index++)
            {
                if (input[index].Key != output[index].Key || input[index].Count != output[index].Count) return false;
            }
            return true;
        }

        // Adds the new output edges (not input edges) that the rest of the level has: the result reaches into a
        // neighbor group there. Both ends of such an edge are locked (a class of two groups).
        private static unsafe void AddCrossingEdges(in UnsafeList<long> output, in UnsafeList<long> input,
            in NativeArray<long> levelEdges, ref UnsafeList<long> failed)
        {
            for (int index = 0; index < output.Length; index++)
            {
                long key = output[index];
                if (index > 0 && output[index - 1] == key) continue;
                if (Contains(input.Ptr, input.Length, key)) continue;
                if (!Contains((long*)levelEdges.GetUnsafeReadOnlyPtr(), levelEdges.Length, key)) continue;

                failed.Add(key);
            }
        }

        private static unsafe bool Contains(long* sorted, int length, long key)
        {
            int low = 0;
            int high = length - 1;
            while (low <= high)
            {
                int middle = (low + high) >> 1;
                if (sorted[middle] == key) return true;

                if (sorted[middle] < key)
                {
                    low = middle + 1;
                }
                else
                {
                    high = middle - 1;
                }
            }
            return false;
        }

        // Locks the unlocked local vertices whose class is an input neighbor of both ends of a failed edge: they are
        // the likely collapse sources. False when no vertex changed, so another attempt gives the same result.
        private static bool LockAround(in UnsafeList<long> failed, in UnsafeList<long> inputEdges,
            in ClusterWeldView weld, in UnsafeList<int> sourceOf, ref UnsafeList<byte> flags)
        {
            if (failed.Length == 0) return false;

            var first = new UnsafeHashSet<int>(16, Allocator.Persistent);
            var common = new UnsafeHashSet<int>(16, Allocator.Persistent);
            for (int item = 0; item < failed.Length; item++)
            {
                int a = (int)(failed[item] >> 32);
                int b = (int)(failed[item] & 0xffffffff);
                first.Clear();
                for (int index = 0; index < inputEdges.Length; index++)
                {
                    int x = (int)(inputEdges[index] >> 32);
                    int y = (int)(inputEdges[index] & 0xffffffff);
                    if (x == a) first.Add(y);
                    else if (y == a) first.Add(x);
                }
                for (int index = 0; index < inputEdges.Length; index++)
                {
                    int x = (int)(inputEdges[index] >> 32);
                    int y = (int)(inputEdges[index] & 0xffffffff);
                    int other = x == b ? y : y == b ? x : -1;
                    if (other >= 0 && other != a && first.Contains(other)) common.Add(other);
                }
            }
            bool changed = false;
            for (int local = 0; local < sourceOf.Length; local++)
            {
                if ((flags[local] & VertexLock) != 0 || !common.Contains(weld.ClassOf[sourceOf[local]])) continue;

                flags[local] |= VertexLock;
                changed = true;
            }
            common.Dispose();
            first.Dispose();
            return changed;
        }

        // Removes pairs of triangles on the same three classes with opposite winding (flaps) and adds the edges of all
        // repeated triangles to the failed edges. False when other repeated triangles remain.
        private static bool RemoveRepeats(ref UnsafeList<int> indices, ref UnsafeList<int> materials,
            in ClusterWeldView weld, ref UnsafeList<long> failed)
        {
            int count = indices.Length / 3;
            var keys = new UnsafeList<TriangleKey>(count + 1, Allocator.Persistent);
            for (int triangle = 0; triangle < count; triangle++)
            {
                int a = weld.ClassOf[indices[triangle * 3]];
                int b = weld.ClassOf[indices[triangle * 3 + 1]];
                int c = weld.ClassOf[indices[triangle * 3 + 2]];
                // The rotation that starts at the smallest class keeps the winding.
                int3 rotated = a < b && a < c ? new int3(a, b, c) : b < c ? new int3(b, c, a) : new int3(c, a, b);
                keys.Add(new TriangleKey
                {
                    Classes = new int3(rotated.x, math.min(rotated.y, rotated.z), math.max(rotated.y, rotated.z)),
                    Reversed = rotated.y > rotated.z,
                    Triangle = triangle
                });
            }
            keys.Sort();
            var removed = new UnsafeList<bool>(count + 1, Allocator.Persistent);
            removed.Resize(count, NativeArrayOptions.ClearMemory);
            bool onlyFlaps = true;
            bool any = false;
            for (int start = 0; start < keys.Length;)
            {
                int end = start + 1;
                while (end < keys.Length && math.all(keys[end].Classes == keys[start].Classes)) end++;
                if (end - start > 1)
                {
                    int3 classes = keys[start].Classes;
                    failed.Add(ClusterWeld.EdgeKey(classes.x, classes.y));
                    failed.Add(ClusterWeld.EdgeKey(classes.y, classes.z));
                    failed.Add(ClusterWeld.EdgeKey(classes.z, classes.x));
                    if (end - start == 2 && keys[start].Reversed != keys[start + 1].Reversed)
                    {
                        removed[keys[start].Triangle] = true;
                        removed[keys[start + 1].Triangle] = true;
                        any = true;
                    }
                    else
                    {
                        onlyFlaps = false;
                    }
                }
                start = end;
            }
            if (any)
            {
                int kept = 0;
                for (int triangle = 0; triangle < count; triangle++)
                {
                    if (removed[triangle]) continue;

                    indices[kept * 3] = indices[triangle * 3];
                    indices[kept * 3 + 1] = indices[triangle * 3 + 1];
                    indices[kept * 3 + 2] = indices[triangle * 3 + 2];
                    materials[kept] = materials[triangle];
                    kept++;
                }
                indices.Length = kept * 3;
                materials.Length = kept;
            }
            removed.Dispose();
            keys.Dispose();
            return onlyFlaps;
        }
        #endregion

        /// <summary>
        /// The largest distance from a class of the group before simplification to the simplified triangles. It
        /// measures the error against the level below. The group error also takes the largest error of its clusters.
        /// </summary>
        public static float Deviation(in UnsafeList<int> before, in UnsafeList<int> after, in ClusterWeldView weld)
        {
            var points = new UnsafeList<int>(before.Length, Allocator.Persistent);
            for (int corner = 0; corner < before.Length; corner++)
            {
                points.Add(weld.ClassOf[before[corner]]);
            }
            points.Sort();
            float largest = 0f;
            for (int index = 0; index < points.Length; index++)
            {
                if (index > 0 && points[index] == points[index - 1]) continue;

                float3 point = weld.Positions[points[index]];
                float nearest = float.MaxValue;
                for (int corner = 0; corner < after.Length && nearest > 0f; corner += 3)
                {
                    nearest = math.min(nearest, PointTriangleDistanceSquared(point, weld.Position(after[corner]),
                        weld.Position(after[corner + 1]), weld.Position(after[corner + 2])));
                }
                largest = math.max(largest, nearest);
            }
            points.Dispose();
            return math.sqrt(largest);
        }

        // Squared distance from a point to a triangle (closest point by region, Ericson, Real-Time Collision Detection).
        private static float PointTriangleDistanceSquared(float3 p, float3 a, float3 b, float3 c)
        {
            float3 ab = b - a;
            float3 ac = c - a;
            float3 ap = p - a;
            float d1 = math.dot(ab, ap);
            float d2 = math.dot(ac, ap);
            if (d1 <= 0f && d2 <= 0f) return math.lengthsq(ap);

            float3 bp = p - b;
            float d3 = math.dot(ab, bp);
            float d4 = math.dot(ac, bp);
            if (d3 >= 0f && d4 <= d3) return math.lengthsq(bp);

            float vc = d1 * d4 - d3 * d2;
            if (vc <= 0f && d1 >= 0f && d3 <= 0f) return math.lengthsq(p - (a + ab * (d1 / (d1 - d3))));

            float3 cp = p - c;
            float d5 = math.dot(ab, cp);
            float d6 = math.dot(ac, cp);
            if (d6 >= 0f && d5 <= d6) return math.lengthsq(cp);

            float vb = d5 * d2 - d1 * d6;
            if (vb <= 0f && d2 >= 0f && d6 <= 0f) return math.lengthsq(p - (a + ac * (d2 / (d2 - d6))));

            float va = d3 * d6 - d5 * d4;
            if (va <= 0f && d4 - d3 >= 0f && d5 - d6 >= 0f)
            {
                return math.lengthsq(p - (b + (c - b) * ((d4 - d3) / (d4 - d3 + (d5 - d6)))));
            }

            float denominator = 1f / (va + vb + vc);
            return math.lengthsq(p - (a + ab * (vb * denominator) + ac * (vc * denominator)));
        }
    }
}
