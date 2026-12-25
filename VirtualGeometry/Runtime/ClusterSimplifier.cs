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
    /// positions and the attributes of <see cref="ClusterAttributeLayout"/> with the weights of Unreal Nanite (UE 5.8
    /// FCluster::SimplifyTriangles, USER 12-02): Nanite scales the positions so that the mean triangle of the group is
    /// 0.25 long and weights the normal 1, the color 0.0625 and each UV channel 1 / (128 x its mean UV triangle size);
    /// here the positions stay absolute, so each weight is 4 x the mean triangle size times the Nanite weight. The error
    /// that a group carries up holds the attribute error too. (Stage M step 3 had positions and the color only.) Not
    /// taken: the tangent weights and the forced seams of mirrored UVs. The native library ships for Windows x64 only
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

        // The attribute weights of Unreal Nanite against positions scaled to a mean triangle size of NaniteTriangleSize.
        private const float NaniteTriangleSize = 0.25f;
        private const float NaniteNormalWeight = 1f;
        private const float NaniteColorWeight = 0.0625f;
        private const float NaniteUvWeightScale = 1f / 128f;
        // The smallest mean UV triangle size (UE THRESH_UVS_ARE_SAME).
        private const float MinimumUvSize = 1f / 1024f;
        // meshoptimizer takes at most this many attributes.
        public const int MaximumAttributes = 32;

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

        [DllImport(Library, CallingConvention = CallingConvention.Cdecl)]
        private static extern unsafe ulong meshopt_simplify(uint* destination, uint* indices, ulong indexCount,
            float* positions, ulong vertexCount, ulong positionStride, ulong targetIndexCount, float targetError,
            uint options, float* resultError);

        [DllImport(Library, CallingConvention = CallingConvention.Cdecl)]
        private static extern unsafe ulong meshopt_simplifySloppy(uint* destination, uint* indices, ulong indexCount,
            float* positions, ulong vertexCount, ulong positionStride, byte* vertexLock, ulong targetIndexCount,
            float targetError, float* resultError);

        // meshopt_SimplifyPrune: components that the error reaches vanish.
        private const uint Prune = 1u << 3;

        /// <summary>
        /// Simplifies a whole mesh with no topology limits (no locked vertices, no strict topology): small pieces
        /// vanish (prune). With <paramref name="sloppy"/>, vertex clustering instead (it also closes holes and joins
        /// pieces). For the area-preserving levels of assembly parts (<see cref="VgPartLevels"/>). Returns the result
        /// triangles (indices into the same positions).
        /// </summary>
        public static unsafe int[] SimplifyFree(float3[] positions, int[] indices, int targetTriangles, bool sloppy)
        {
            var result = new int[indices.Length];
            int count;
            fixed (float3* points = positions)
            fixed (int* source = indices)
            fixed (int* destination = result)
            {
                count = SimplifyFree(points, positions.Length, source, indices.Length, targetTriangles, sloppy, destination);
            }
            Array.Resize(ref result, count);
            return result;
        }

        /// <summary>
        /// The same for a Burst job. The result has room for all source indices. Returns the number of result indices.
        /// The caller checks <see cref="IsSupported"/> before it starts the job.
        /// </summary>
        internal static unsafe int SimplifyFree(float3* positions, int positionCount, int* indices, int indexCount,
            int targetTriangles, bool sloppy, int* result)
        {
            ulong target = (ulong)math.max(1, targetTriangles) * 3;
            return sloppy ?
                (int)meshopt_simplifySloppy((uint*)result, (uint*)indices, (ulong)indexCount, (float*)positions,
                    (ulong)positionCount, (ulong)sizeof(float3), null, target, float.MaxValue, null) :
                (int)meshopt_simplify((uint*)result, (uint*)indices, (ulong)indexCount, (float*)positions,
                    (ulong)positionCount, (ulong)sizeof(float3), target, float.MaxValue, ErrorAbsolute | Prune, null);
        }

        // The Nanite attribute weights of a group (see the remarks): 4 x its mean triangle size x the Nanite weight; a UV
        // channel divides by 128 x its mean UV triangle size. Not scaled (the quadric simplifier): the Nanite weights.
        private static unsafe void AttributeWeights(in UnsafeList<int> indices, in ClusterWeldView weld,
            in NativeArray<float> attributes, in ClusterAttributeLayout layout, int stride, float* weights,
            bool scaled = true)
        {
            int triangles = indices.Length / 3;
            float area = 0f;
            float* uvArea = stackalloc float[ClusterAttributeLayout.MaximumUvChannels];
            for (int channel = 0; channel < ClusterAttributeLayout.MaximumUvChannels; channel++)
            {
                uvArea[channel] = 0f;
            }
            for (int corner = 0; corner + 2 < indices.Length; corner += 3)
            {
                int a = indices[corner];
                int b = indices[corner + 1];
                int c = indices[corner + 2];
                float3 pa = weld.Positions[weld.ClassOf[a]];
                area += 0.5f * math.length(math.cross(weld.Positions[weld.ClassOf[b]] - pa,
                    weld.Positions[weld.ClassOf[c]] - pa));
                for (int channel = 0; channel < layout.UvCount; channel++)
                {
                    int offset = layout.FirstUv + 2 * channel;
                    var uvA = new float2(attributes[a * layout.Stride + offset], attributes[a * layout.Stride + offset + 1]);
                    float2 edge1 = new float2(attributes[b * layout.Stride + offset],
                        attributes[b * layout.Stride + offset + 1]) - uvA;
                    float2 edge2 = new float2(attributes[c * layout.Stride + offset],
                        attributes[c * layout.Stride + offset + 1]) - uvA;
                    uvArea[channel] += 0.5f * math.abs(edge1.x * edge2.y - edge1.y * edge2.x);
                }
            }
            float scale = !scaled ? 1f : triangles > 0 ? math.sqrt(area / triangles) / NaniteTriangleSize : 0f;
            for (int attribute = 0; attribute < stride; attribute++)
            {
                weights[attribute] = 0f;
            }
            for (int axis = 0; axis < 3 && layout.Normal >= 0; axis++)
            {
                if (layout.Normal + axis < stride) weights[layout.Normal + axis] = NaniteNormalWeight * scale;
            }
            for (int axis = 0; axis < 4 && layout.Color >= 0; axis++)
            {
                if (layout.Color + axis < stride) weights[layout.Color + axis] = NaniteColorWeight * scale;
            }
            for (int channel = 0; channel < layout.UvCount; channel++)
            {
                float uvSize = math.max(triangles > 0 ? math.sqrt(uvArea[channel] / triangles) : 0f, MinimumUvSize);
                float weight = NaniteUvWeightScale / uvSize * scale;
                int offset = layout.FirstUv + 2 * channel;
                if (offset + 1 < stride)
                {
                    weights[offset] = weight;
                    weights[offset + 1] = weight;
                }
            }
        }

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
        /// <param name="attributes">
        /// Source vertex attributes, <paramref name="layout"/>.Stride for each vertex, or an empty array.
        /// </param>
        /// <param name="layout">Where the normal, the color and the UV channels are in each vertex of the attributes.</param>
        /// <param name="locked">One entry for each class. Not zero for a locked class.</param>
        /// <param name="levelEdges">The class edges of all clusters of the level, sorted, each key once.</param>
        /// <param name="simplifyMeshBorders">
        /// True: only the open edges between two locked classes (the group borders) must stay the same, so the mesh
        /// border (for example leaf outlines, whose classes the caller does not lock) can simplify.
        /// </param>
        /// <param name="materials">The material slot of each triangle. Replaced by the slots of the result.</param>
        /// <param name="prune">True: pieces of the group vanish when the error reaches them (Preserve Area).</param>
        /// <param name="errorLimit">The largest simplification error (absolute), where the simplification stops.</param>
        public static bool Simplify(ref UnsafeList<int> indices, int targetTriangles, in ClusterWeldView weld,
            in NativeArray<float> attributes, in ClusterAttributeLayout layout, in NativeArray<byte> locked,
            in NativeArray<long> levelEdges, bool simplifyMeshBorders, ref UnsafeList<int> materials, bool prune = false,
            float errorLimit = float.MaxValue)
        {
            return Simplify(ref indices, targetTriangles, weld, attributes, layout, locked, levelEdges,
                simplifyMeshBorders, ref materials, prune, errorLimit, true, out _);
        }

        /// <summary>
        /// Simplifies as <see cref="Simplify(ref UnsafeList{int}, int, in ClusterWeldView, in NativeArray{float},
        /// in ClusterAttributeLayout, in NativeArray{byte}, in NativeArray{long}, bool, ref UnsafeList{int}, bool,
        /// float)"/> and gives the error
        /// that meshoptimizer reports for the kept result (absolute, as its quadric error; a pruned piece adds its
        /// component error, about its radius). Without strict topology, holes can close: only for triangles that touch
        /// no locked class (the result checks still run).
        /// </summary>
        public static unsafe bool Simplify(ref UnsafeList<int> indices, int targetTriangles, in ClusterWeldView weld,
            in NativeArray<float> attributes, in ClusterAttributeLayout layout, in NativeArray<byte> locked,
            in NativeArray<long> levelEdges, bool simplifyMeshBorders, ref UnsafeList<int> materials, bool prune,
            float errorLimit, bool strictTopology, out float resultError)
        {
            resultError = 0f;
            int stride = attributes.Length > 0 ? math.min(layout.Stride, MaximumAttributes) : 0;
            int cornerCount = indices.Length;
            var inputEdges = new UnsafeList<long>(cornerCount + 1, Allocator.Persistent);
            var inputOpen = new UnsafeList<EdgeUse>(64, Allocator.Persistent);
            ClassEdges(indices, weld, ref inputEdges);
            OpenEdges(inputEdges, ref inputOpen);
            if (simplifyMeshBorders) KeepLockedEdges(ref inputOpen, locked);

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
                for (int attribute = 0; attribute < stride; attribute++)
                {
                    values.Add(attributes[vertex * layout.Stride + attribute]);
                }
                byte flag = locked[positionClass] != 0 ? VertexLock : (byte)0;
                if (materialBorder.Contains(positionClass))
                {
                    flag |= VertexProtect;
                }
                flags.Add(flag);
            }
            float* weights = stackalloc float[MaximumAttributes];
            if (stride > 0) AttributeWeights(indices, weld, attributes, layout, stride, weights);

            // The destination needs room for the whole input (meshoptimizer.h).
            var result = new UnsafeList<uint>(cornerCount, Allocator.Persistent);
            result.Resize(cornerCount);
            var outputEdges = new UnsafeList<long>(cornerCount + 1, Allocator.Persistent);
            var outputOpen = new UnsafeList<EdgeUse>(inputOpen.Length + 1, Allocator.Persistent);
            var failed = new UnsafeList<long>(16, Allocator.Persistent);
            bool kept = false;
            for (int attempt = 0; attempt < MaximumAttempts && !kept; attempt++)
            {
                float attemptError = 0f;
                int resultCount = (int)meshopt_simplifyWithAttributes(result.Ptr, localIndices.Ptr,
                    (ulong)cornerCount, (float*)positions.Ptr, (ulong)vertexCount, (ulong)sizeof(float3),
                    stride > 0 ? values.Ptr : null, (ulong)(stride * sizeof(float)), stride > 0 ? weights : null,
                    (ulong)stride, flags.Ptr, (ulong)(math.max(1, targetTriangles) * 3), errorLimit,
                    ErrorAbsolute | Permissive | (strictTopology ? StrictTopology : 0u) | (prune ? Prune : 0u),
                    &attemptError);
                resultError = attemptError;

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
                if (simplifyMeshBorders) KeepLockedEdges(ref outputOpen, locked);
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

        #region Quadric
        /// <summary>
        /// Simplifies with <see cref="ClusterQuadricSimplifier"/> (the Unreal Nanite method), with the same result checks
        /// and lock retries as <see cref="Simplify(ref UnsafeList{int}, int, in ClusterWeldView, in NativeArray{float},
        /// in ClusterAttributeLayout, in NativeArray{byte}, in NativeArray{long}, bool, ref UnsafeList{int}, bool,
        /// float)"/>. Moved positions become new classes and changed vertices become new vertices in the room of the
        /// group (block: vertex start, vertex count, class start, class count). The result indexes these new vertices.
        /// </summary>
        /// <param name="attributes">The attributes of all vertices. New vertices write theirs after the source vertices.</param>
        /// <param name="vertexOrigin">Gets the vertex that each new vertex comes from.</param>
        /// <param name="newVertices">The new vertices that the result uses.</param>
        /// <param name="newClasses">The new classes that the result uses.</param>
        /// <param name="resultError">The simplifier error of the last attempt (the largest collapse error).</param>
        /// <returns>False when no attempt keeps the group surface, or when the room of the group is too small.</returns>
        public static unsafe bool SimplifyQuadric(ref UnsafeList<int> indices, int targetTriangles, in ClusterWeldView weld,
            NativeArray<float> attributes, in ClusterAttributeLayout layout, in NativeArray<byte> locked,
            in NativeArray<long> levelEdges, bool simplifyMeshBorders, ref UnsafeList<int> materials, bool preserveArea,
            int4 block, NativeArray<int> vertexOrigin, out int newVertices, out int newClasses, out float resultError)
        {
            newVertices = 0;
            newClasses = 0;
            resultError = 0f;
            int stride = attributes.Length > 0 ? layout.Stride : 0;
            int cornerCount = indices.Length;
            var inputEdges = new UnsafeList<long>(cornerCount + 1, Allocator.Persistent);
            var inputOpen = new UnsafeList<EdgeUse>(64, Allocator.Persistent);
            ClassEdges(indices, weld, ref inputEdges);
            OpenEdges(inputEdges, ref inputOpen);
            if (simplifyMeshBorders) KeepLockedEdges(ref inputOpen, locked);

            // One local position for each class, one local vertex for each source vertex and material slot.
            var positionOf = new UnsafeHashMap<int, int>(cornerCount, Allocator.Persistent);
            var classOfPosition = new UnsafeList<int>(cornerCount, Allocator.Persistent);
            var localOf = new UnsafeHashMap<long, int>(cornerCount, Allocator.Persistent);
            var sourceOf = new UnsafeList<int>(cornerCount, Allocator.Persistent);
            var localPosition = new UnsafeList<int>(cornerCount, Allocator.Persistent);
            var localIndices = new UnsafeList<int>(cornerCount, Allocator.Persistent);
            var sourceMaterials = new UnsafeList<int>(cornerCount / 3 + 1, Allocator.Persistent);
            sourceMaterials.AddRange(materials);
            for (int corner = 0; corner < cornerCount; corner++)
            {
                int vertex = indices[corner];
                int positionClass = weld.ClassOf[vertex];
                if (!positionOf.TryGetValue(positionClass, out int position))
                {
                    position = classOfPosition.Length;
                    positionOf.Add(positionClass, position);
                    classOfPosition.Add(positionClass);
                }
                long key = (long)materials[corner / 3] << 32 | (uint)vertex;
                if (!localOf.TryGetValue(key, out int local))
                {
                    local = sourceOf.Length;
                    localOf.Add(key, local);
                    sourceOf.Add(vertex);
                    localPosition.Add(position);
                }
                localIndices.Add(local);
            }

            var settings = new ClusterQuadricSettings
            {
                Layout = layout,
                StrictTopology = true,
                PreserveArea = preserveArea
            };
            float* weights = stackalloc float[MaximumAttributes];
            int weighted = math.min(stride, MaximumAttributes);
            if (weighted > 0) AttributeWeights(indices, weld, attributes, layout, weighted, weights, false);
            for (int attribute = 0; attribute < stride; attribute++)
            {
                settings.Weights.Add(attribute < weighted ? weights[attribute] : 0f);
            }

            var retryLocked = new UnsafeHashSet<int>(16, Allocator.Persistent);
            var common = new UnsafeHashSet<int>(16, Allocator.Persistent);
            var outputEdges = new UnsafeList<long>(cornerCount + 1, Allocator.Persistent);
            var outputOpen = new UnsafeList<EdgeUse>(inputOpen.Length + 1, Allocator.Persistent);
            var failed = new UnsafeList<long>(16, Allocator.Persistent);
            var newClassOf = new UnsafeList<int>(classOfPosition.Length + 1, Allocator.Persistent);
            var newVertexOf = new UnsafeList<int>(sourceOf.Length + 1, Allocator.Persistent);
            bool kept = false;
            for (int attempt = 0; attempt < MaximumAttempts && !kept; attempt++)
            {
                var mesh = new ClusterQuadricMesh(classOfPosition.Length, sourceOf.Length, stride, cornerCount / 3,
                    Allocator.Persistent);
                for (int position = 0; position < classOfPosition.Length; position++)
                {
                    int positionClass = classOfPosition[position];
                    mesh.Positions.Add(weld.Positions[positionClass]);
                    bool fixedPosition = locked[positionClass] != 0 || retryLocked.Contains(positionClass);
                    mesh.Locked.Add((byte)(fixedPosition ? 1 : 0));
                }
                for (int local = 0; local < sourceOf.Length; local++)
                {
                    mesh.VertexPosition.Add(localPosition[local]);
                    mesh.VertexChanged.Add(0);
                    for (int attribute = 0; attribute < stride; attribute++)
                    {
                        mesh.Attributes.Add(attributes[sourceOf[local] * stride + attribute]);
                    }
                }
                mesh.Indices.AddRange(localIndices);
                mesh.Materials.AddRange(sourceMaterials);
                resultError = ClusterQuadricSimplifier.Simplify(ref mesh, targetTriangles, settings);

                bool room = AssignNew(mesh, classOfPosition, sourceOf, weld, attributes, stride, block, vertexOrigin,
                    ref newClassOf, ref newVertexOf, out newVertices, out newClasses);
                if (room)
                {
                    indices.Clear();
                    materials.Clear();
                    for (int corner = 0; corner < mesh.Indices.Length; corner++)
                    {
                        indices.Add(newVertexOf[mesh.Indices[corner]]);
                    }
                    materials.AddRange(mesh.Materials);

                    failed.Clear();
                    bool onlyFlaps = RemoveRepeats(ref indices, ref materials, weld, ref failed);
                    ClassEdges(indices, weld, ref outputEdges);
                    OpenEdges(outputEdges, ref outputOpen);
                    if (simplifyMeshBorders) KeepLockedEdges(ref outputOpen, locked);
                    bool sameOpen = SameOpenEdges(inputOpen, outputOpen);
                    if (onlyFlaps && sameOpen) failed.Clear();
                    AddCrossingEdges(outputEdges, inputEdges, levelEdges, ref failed);
                    kept = onlyFlaps && sameOpen && failed.Length == 0;
                }
                mesh.Dispose();
                if (!room) break;
                if (kept) break;

                // Lock the likely collapse sources of the failed edges and try again.
                common.Clear();
                CommonNeighbors(failed, inputEdges, ref common);
                bool changed = false;
                foreach (int positionClass in common)
                {
                    if (locked[positionClass] == 0 && retryLocked.Add(positionClass)) changed = true;
                }
                if (!changed) break;
            }
            if (!kept)
            {
                newVertices = 0;
                newClasses = 0;
            }

            newVertexOf.Dispose();
            newClassOf.Dispose();
            failed.Dispose();
            outputOpen.Dispose();
            outputEdges.Dispose();
            common.Dispose();
            retryLocked.Dispose();
            sourceMaterials.Dispose();
            localIndices.Dispose();
            localPosition.Dispose();
            sourceOf.Dispose();
            localOf.Dispose();
            classOfPosition.Dispose();
            positionOf.Dispose();
            inputOpen.Dispose();
            inputEdges.Dispose();
            return kept;
        }

        // Gives each position of the result its class (a new class in the room when it moved) and each local vertex of
        // the result its vertex (a new vertex in the room when it changed). False when the room is too small.
        private static bool AssignNew(in ClusterQuadricMesh mesh, in UnsafeList<int> classOfPosition,
            in UnsafeList<int> sourceOf, in ClusterWeldView weld, NativeArray<float> attributes, int stride, int4 block,
            NativeArray<int> vertexOrigin, ref UnsafeList<int> newClassOf, ref UnsafeList<int> newVertexOf,
            out int vertices, out int classes)
        {
            vertices = 0;
            classes = 0;
            // Copies of the weld arrays: they write to the same memory (the view fields are read-only).
            NativeArray<float3> classPositions = weld.Positions;
            NativeArray<int> classOf = weld.ClassOf;
            newClassOf.Clear();
            for (int position = 0; position < mesh.Positions.Length; position++)
            {
                newClassOf.Add(-1);
            }
            newVertexOf.Clear();
            for (int local = 0; local < sourceOf.Length; local++)
            {
                newVertexOf.Add(-1);
            }
            for (int corner = 0; corner < mesh.Indices.Length; corner++)
            {
                int local = mesh.Indices[corner];
                if (newVertexOf[local] >= 0) continue;

                int position = mesh.VertexPosition[local];
                int sourceClass = classOfPosition[position];
                if (newClassOf[position] < 0)
                {
                    if (math.all(mesh.Positions[position] == weld.Positions[sourceClass]))
                    {
                        newClassOf[position] = sourceClass;
                    }
                    else
                    {
                        if (classes >= block.w) return false;

                        int added = block.z + classes++;
                        classPositions[added] = mesh.Positions[position];
                        newClassOf[position] = added;
                    }
                }
                int positionClass = newClassOf[position];
                if (mesh.VertexChanged[local] == 0 && positionClass == weld.ClassOf[sourceOf[local]])
                {
                    newVertexOf[local] = sourceOf[local];
                    continue;
                }
                if (vertices >= block.y) return false;

                int vertex = block.x + vertices++;
                classOf[vertex] = positionClass;
                vertexOrigin[vertex] = sourceOf[local];
                for (int attribute = 0; attribute < stride; attribute++)
                {
                    attributes[vertex * stride + attribute] = mesh.Attributes[local * stride + attribute];
                }
                newVertexOf[local] = vertex;
            }
            return true;
        }
        #endregion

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

        // Keeps the open edges whose two classes are locked (the group borders), in key order.
        private static void KeepLockedEdges(ref UnsafeList<EdgeUse> open, in NativeArray<byte> locked)
        {
            int kept = 0;
            for (int index = 0; index < open.Length; index++)
            {
                long key = open[index].Key;
                if (locked[(int)(key >> 32)] == 0 || locked[(int)(key & 0xffffffff)] == 0) continue;

                open[kept++] = open[index];
            }
            open.Resize(kept);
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

            var common = new UnsafeHashSet<int>(16, Allocator.Persistent);
            CommonNeighbors(failed, inputEdges, ref common);
            bool changed = false;
            for (int local = 0; local < sourceOf.Length; local++)
            {
                if ((flags[local] & VertexLock) != 0 || !common.Contains(weld.ClassOf[sourceOf[local]])) continue;

                flags[local] |= VertexLock;
                changed = true;
            }
            common.Dispose();
            return changed;
        }

        // The classes that are input neighbors of both ends of a failed edge.
        private static void CommonNeighbors(in UnsafeList<long> failed, in UnsafeList<long> inputEdges,
            ref UnsafeHashSet<int> common)
        {
            var first = new UnsafeHashSet<int>(16, Allocator.Persistent);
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
            first.Dispose();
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
        internal static float PointTriangleDistanceSquared(float3 p, float3 a, float3 b, float3 c)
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

    /// <summary>
    /// Where the simplifier attributes of one vertex are (<see cref="ClusterSimplifier"/>): <see cref="Stride"/> floats
    /// for each vertex, the normal (3) at <see cref="Normal"/> and the color (4) at <see cref="Color"/> (-1 without), and
    /// <see cref="UvCount"/> UV channels of 2 from <see cref="FirstUv"/>.
    /// </summary>
    internal struct ClusterAttributeLayout
    {
        public const int MaximumUvChannels = 8;

        public int Stride;
        public int Normal;
        public int Color;
        public int FirstUv;
        public int UvCount;

        public static ClusterAttributeLayout None => new() { Normal = -1, Color = -1, FirstUv = -1 };
    }
}
