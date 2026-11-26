using System;
using System.Collections.Generic;
using Unity.Burst;
using Unity.Collections;
using Unity.Collections.LowLevel.Unsafe;
using Unity.Jobs;
using Unity.Mathematics;
using UnityEngine;

namespace LoogaSoft.VirtualGeometry
{
    /// <summary>
    /// Builds a <see cref="ClusterDag"/> from triangles. Each level groups the clusters of the level below by shared
    /// edges, simplifies each group to about half with its border locked, and splits the result into new clusters.
    /// </summary>
    /// <remarks>
    /// Locked per level: classes that triangles of two groups share, and classes on the open edges of the level surface
    /// (the mesh border, non-manifold edges and the border of root clusters). So every edge that two drawn clusters
    /// share is equal on both sides, for any cut. Burst jobs do the work. The groups of one level simplify in parallel
    /// and write to their own output slots, so the result is the same for each run. The simplifier is meshoptimizer, a
    /// native library for Windows x64 only (<see cref="IsSupported"/>). The builder uses no UnityEditor API and runs in
    /// a Windows x64 player too.
    /// </remarks>
    public static class ClusterDagBuilder
    {
        /// <summary>
        /// True when this editor or player can build: Windows x64, where the native simplifier (meshoptimizer) ships.
        /// Data that a Windows editor built draws on every platform.
        /// </summary>
        public static bool IsSupported => ClusterSimplifier.IsSupported;

        /// <summary>The message of a build on a platform that cannot build.</summary>
        public const string UnsupportedMessage = "Virtual geometry builds need the meshoptimizer plugin of Looga " +
            "Graphics Pro (meshoptimizer_looga), which ships for Windows x64 editors and players only, or the plugin " +
            "did not load. Build the virtual geometry data in a Windows x64 editor.";

        /// <summary>Builds the cluster hierarchy.</summary>
        /// <param name="positions">Source vertex positions in object space.</param>
        /// <param name="normals">Source vertex normals. Can be null. Not used by the simplification (stage M: positions
        /// only gave the fewest triangles at the same look); kept for the callers.</param>
        /// <param name="indices">Triangle indices into the source vertices.</param>
        /// <param name="settings">Cluster and group sizes.</param>
        public static ClusterDag Build(Vector3[] positions, Vector3[] normals, int[] indices, ClusterDagSettings settings)
        {
            return Build(positions, normals, null, indices, settings);
        }

        /// <summary>Builds the cluster hierarchy. The simplification error includes the attributes.</summary>
        /// <param name="positions">Source vertex positions in object space.</param>
        /// <param name="normals">Source vertex normals. Can be null. Not used by the simplification.</param>
        /// <param name="attributes">Source vertex attributes, for example the color. Can be null.</param>
        /// <param name="indices">Triangle indices into the source vertices.</param>
        /// <param name="settings">Cluster and group sizes.</param>
        public static ClusterDag Build(Vector3[] positions, Vector3[] normals, Vector4[] attributes, int[] indices,
            ClusterDagSettings settings)
        {
            return Build(positions, normals, attributes, indices, null, settings);
        }

        /// <summary>Builds the cluster hierarchy and keeps the material slot of each triangle.</summary>
        /// <param name="positions">Source vertex positions in object space.</param>
        /// <param name="normals">Source vertex normals. Can be null. Not used by the simplification.</param>
        /// <param name="attributes">Source vertex attributes, for example the color. Can be null.</param>
        /// <param name="indices">Triangle indices into the source vertices.</param>
        /// <param name="triangleMaterials">The material slot of each triangle. Can be null.</param>
        /// <param name="settings">Cluster and group sizes.</param>
        /// <exception cref="PlatformNotSupportedException">Not a Windows x64 editor or player.</exception>
        public static ClusterDag Build(Vector3[] positions, Vector3[] normals, Vector4[] attributes, int[] indices,
            int[] triangleMaterials, ClusterDagSettings settings)
        {
            return Build(positions, normals, attributes, indices, triangleMaterials, settings, null);
        }

        /// <summary>
        /// Builds the cluster hierarchy with area-preserving card levels: a group of whole cards keeps the half of its
        /// cards with the lower ranks, drawn with the scaled copies of the next level (<see cref="ClusterCards"/>).
        /// </summary>
        /// <param name="positions">Vertex positions with the card copies (<see cref="ClusterCards.Find"/>).</param>
        /// <param name="normals">Vertex normals for the same vertices. Can be null. Not used by the simplification.</param>
        /// <param name="attributes">Vertex attributes for the same vertices, for example the color. Can be null.</param>
        /// <param name="indices">Triangle indices into the source vertices (not the copies).</param>
        /// <param name="triangleMaterials">The material slot of each triangle. Can be null.</param>
        /// <param name="settings">Cluster and group sizes.</param>
        /// <param name="cards">The cards of the mesh, or null for the build without card levels.</param>
        /// <exception cref="PlatformNotSupportedException">Not a Windows x64 editor or player.</exception>
        public static ClusterDag Build(Vector3[] positions, Vector3[] normals, Vector4[] attributes, int[] indices,
            int[] triangleMaterials, ClusterDagSettings settings, ClusterCards cards)
        {
            if (!IsSupported) throw new PlatformNotSupportedException(UnsupportedMessage);
            if (positions == null) throw new ArgumentNullException(nameof(positions));
            if (indices == null || indices.Length % 3 != 0) throw new ArgumentException("Indices must be triangles.");
            if (normals != null && normals.Length != positions.Length)
            {
                throw new ArgumentException("Normals must have one entry for each position.");
            }
            if (attributes != null && attributes.Length != positions.Length)
            {
                throw new ArgumentException("Attributes must have one entry for each position.");
            }
            foreach (int index in indices)
            {
                if ((uint)index >= (uint)positions.Length) throw new ArgumentException("An index is out of range.");
            }
            if (triangleMaterials != null && triangleMaterials.Length != indices.Length / 3)
            {
                throw new ArgumentException("Triangle materials must have one entry for each triangle.");
            }
            if (settings.ClusterTriangles < 1 || settings.GroupClusters < 1)
            {
                throw new ArgumentException("Cluster and group sizes must be at least 1.");
            }
            if (cards != null && cards.VertexSource.Length != positions.Length)
            {
                throw new ArgumentException("The cards must belong to these positions (ClusterCards.Find).");
            }

            var source = new SourceData(positions, attributes, indices, triangleMaterials);
            var cardData = new CardData(cards);
            try
            {
                return Build(source, cardData, settings);
            }
            finally
            {
                cardData.Dispose();
                source.Dispose();
            }
        }

        #region Build
        private static ClusterDag Build(in SourceData source, in CardData cards, in ClusterDagSettings settings)
        {
            int sourceTriangles = source.Indices.Length / 3;
            var clusters = new List<Cluster>();
            var groups = new List<ClusterGroup>();
            ClusterWeld weld = ClusterWeld.Create(source.Positions);
            var locked = new NativeArray<byte>(weld.Positions.Length, Allocator.Persistent);
            var groupOfClass = new NativeArray<int>(weld.Positions.Length, Allocator.Persistent);
            var dagIndices = new NativeList<int>(source.Indices.Length * 2, Allocator.Persistent);
            var dagMaterials = new NativeList<int>(sourceTriangles * 2, Allocator.Persistent);
            var output = new ClusterOutput(sourceTriangles);
            int level = 0;
            try
            {
                var current = new List<int>();
                var levelZero = new LevelZeroJob
                {
                    Indices = source.Indices,
                    Materials = source.Materials,
                    ClassOf = weld.ClassOf,
                    Positions = weld.Positions.AsArray(),
                    MemberStart = weld.MemberStart.AsArray(),
                    Members = weld.Members,
                    ClusterTriangles = settings.ClusterTriangles,
                    Output = output,
                    ClusterCount = new NativeArray<int>(1, Allocator.Persistent)
                };
                levelZero.Run();
                AddClusters(output, 0, 0, levelZero.ClusterCount[0], 0, 0f, Vector4.zero, dagIndices, dagMaterials,
                    clusters, current);
                levelZero.ClusterCount.Dispose();

                // Up to one root cluster, as Nanite: the clusters of a group that does not simplify go on to the next
                // level, where they join other groups with other locked borders. Only a level with no progress at all
                // ends the build with several roots.
                while (current.Count > 1 && level + 1 < settings.MaximumLevels)
                {
                    var next = new List<int>();
                    if (!BuildLevel(current, level, weld, source, cards, settings, locked, groupOfClass, dagIndices,
                        dagMaterials, clusters, groups, next))
                    {
                        break;
                    }

                    current = next;
                    level++;
                }
            }
            finally
            {
                output.Dispose();
                locked.Dispose();
                groupOfClass.Dispose();
                weld.Dispose();
            }

            var dag = new ClusterDag
            {
                Clusters = clusters.ToArray(),
                Groups = groups.ToArray(),
                LevelCount = level + 1,
                SourceTriangles = sourceTriangles,
                Indices = dagIndices.AsArray().ToArray(),
                TriangleMaterials = source.HasMaterials ? dagMaterials.AsArray().ToArray() : null
            };
            dagIndices.Dispose();
            dagMaterials.Dispose();
            for (int index = 0; index < dag.Clusters.Length; index++)
            {
                ref Cluster cluster = ref dag.Clusters[index];
                if (cluster.Group >= 0) continue;

                cluster.ParentError = float.PositiveInfinity;
                cluster.ParentBounds = cluster.LodBounds;
            }
            return dag;
        }

        // Groups the clusters of one level, simplifies the groups in parallel and adds the clusters of the next level. The
        // clusters of a group that does not simplify go to the next level unchanged. False when no group simplified.
        private static bool BuildLevel(List<int> current, int level, in ClusterWeld weld, in SourceData source,
            in CardData cards, in ClusterDagSettings settings, NativeArray<byte> locked, NativeArray<int> groupOfClass,
            NativeList<int> dagIndices, NativeList<int> dagMaterials, List<Cluster> clusters, List<ClusterGroup> groups,
            List<int> next)
        {
            var clusterIndexStart = new NativeArray<int>(current.Count, Allocator.Persistent);
            var clusterTriangleCount = new NativeArray<int>(current.Count, Allocator.Persistent);
            int levelTriangles = 0;
            for (int member = 0; member < current.Count; member++)
            {
                Cluster cluster = clusters[current[member]];
                clusterIndexStart[member] = cluster.IndexStart;
                clusterTriangleCount[member] = cluster.TriangleCount;
                levelTriangles += cluster.TriangleCount;
            }
            var groupMembers = new NativeList<int>(current.Count, Allocator.Persistent);
            var groupStart = new NativeList<int>(current.Count / math.max(1, settings.GroupClusters) + 2,
                Allocator.Persistent);
            new GroupJob
            {
                Indices = dagIndices.AsArray(),
                ClusterIndexStart = clusterIndexStart,
                ClusterTriangleCount = clusterTriangleCount,
                ClassOf = weld.ClassOf,
                Positions = weld.Positions.AsArray(),
                MemberStart = weld.MemberStart.AsArray(),
                Members = weld.Members,
                GroupSize = settings.GroupClusters,
                GroupMembers = groupMembers,
                GroupStart = groupStart
            }.Run();
            var levelEdges = new NativeList<long>(levelTriangles * 2 + 1, Allocator.Persistent);
            new LockJob
            {
                Indices = dagIndices.AsArray(),
                ClusterIndexStart = clusterIndexStart,
                ClusterTriangleCount = clusterTriangleCount,
                ClassOf = weld.ClassOf,
                GroupMembers = groupMembers.AsArray(),
                GroupStart = groupStart.AsArray(),
                GroupOfClass = groupOfClass,
                Locked = locked,
                LevelEdges = levelEdges
            }.Run();

            int groupCount = groupStart.Length - 1;
            var groupTriangleOffset = new NativeArray<int>(groupCount, Allocator.Persistent);
            int offset = 0;
            for (int group = 0; group < groupCount; group++)
            {
                groupTriangleOffset[group] = offset;
                for (int member = groupStart[group]; member < groupStart[group + 1]; member++)
                {
                    offset += clusterTriangleCount[groupMembers[member]];
                }
            }
            var output = new ClusterOutput(levelTriangles);
            var groupClusterCount = new NativeArray<int>(groupCount, Allocator.Persistent);
            var groupError = new NativeArray<float>(groupCount, Allocator.Persistent);
            new SimplifyJob
            {
                Indices = dagIndices.AsArray(),
                Materials = dagMaterials.AsArray(),
                ClusterIndexStart = clusterIndexStart,
                ClusterTriangleCount = clusterTriangleCount,
                GroupMembers = groupMembers.AsArray(),
                GroupStart = groupStart.AsArray(),
                GroupTriangleOffset = groupTriangleOffset,
                ClassOf = weld.ClassOf,
                Positions = weld.Positions.AsArray(),
                MemberStart = weld.MemberStart.AsArray(),
                Members = weld.Members,
                Attributes = source.Attributes,
                Locked = locked,
                LevelEdges = levelEdges.AsArray(),
                Settings = settings,
                Level = level,
                CardSource = cards.VertexSource,
                CardOfVertex = cards.CardOfVertex,
                CardLevelVertices = cards.LevelVertices,
                CardTriangleCount = cards.TriangleCount,
                CardCenters = cards.Centers,
                CardRanks = cards.Ranks,
                CardLevels = cards.Levels,
                CardSourceVertices = cards.SourceVertexCount,
                Output = output,
                GroupClusterCount = groupClusterCount,
                GroupError = groupError
            }.Schedule(groupCount, 1).Complete();

            var memberBounds = new List<Vector4>(settings.GroupClusters * 2);
            bool progress = false;
            for (int group = 0; group < groupCount; group++)
            {
                // A group that hardly simplifies (most of it locked): its clusters try again in the next level.
                if (groupClusterCount[group] < 0)
                {
                    for (int member = groupStart[group]; member < groupStart[group + 1]; member++)
                    {
                        next.Add(current[groupMembers[member]]);
                    }
                    continue;
                }

                progress = true;

                float childError = 0f;
                memberBounds.Clear();
                for (int member = groupStart[group]; member < groupStart[group + 1]; member++)
                {
                    Cluster cluster = clusters[current[groupMembers[member]]];
                    childError = Mathf.Max(childError, cluster.LodError);
                    memberBounds.Add(cluster.LodBounds);
                }
                var groupData = new ClusterGroup
                {
                    Level = level,
                    Error = Mathf.Max(groupError[group], childError),
                    Bounds = EnclosingSphere(memberBounds),
                    ClusterCount = groupStart[group + 1] - groupStart[group],
                    FirstChild = clusters.Count
                };
                int groupIndex = groups.Count;
                for (int member = groupStart[group]; member < groupStart[group + 1]; member++)
                {
                    int clusterIndex = current[groupMembers[member]];
                    Cluster cluster = clusters[clusterIndex];
                    cluster.Group = groupIndex;
                    cluster.ParentError = groupData.Error;
                    cluster.ParentBounds = groupData.Bounds;
                    clusters[clusterIndex] = cluster;
                }
                int before = next.Count;
                AddClusters(output, groupTriangleOffset[group], groupTriangleOffset[group], groupClusterCount[group],
                    level + 1, groupData.Error, groupData.Bounds, dagIndices, dagMaterials, clusters, next);
                groupData.ChildCount = next.Count - before;
                groups.Add(groupData);
            }

            levelEdges.Dispose();
            groupError.Dispose();
            groupClusterCount.Dispose();
            output.Dispose();
            groupTriangleOffset.Dispose();
            groupStart.Dispose();
            groupMembers.Dispose();
            clusterTriangleCount.Dispose();
            clusterIndexStart.Dispose();
            return progress;
        }

        // Adds the clusters that a job wrote at the given slots. Level 0 clusters measure their error on their own
        // bounds.
        private static void AddClusters(in ClusterOutput output, int clusterSlot, int triangleSlot, int count, int level,
            float lodError, Vector4 lodBounds, NativeList<int> dagIndices, NativeList<int> dagMaterials,
            List<Cluster> clusters, List<int> added)
        {
            int triangleCursor = triangleSlot;
            for (int item = 0; item < count; item++)
            {
                int slot = clusterSlot + item;
                int triangles = output.TriangleCount[slot];
                var bounds = (Vector4)output.Spheres[slot];
                var box = new Bounds();
                box.SetMinMax(output.BoxMin[slot], output.BoxMax[slot]);
                added.Add(clusters.Count);
                clusters.Add(new Cluster
                {
                    IndexStart = dagIndices.Length,
                    TriangleCount = triangles,
                    Bounds = bounds,
                    Box = box,
                    LodBounds = level == 0 ? bounds : lodBounds,
                    LodError = lodError,
                    Level = level,
                    Group = -1
                });
                dagIndices.AddRange(output.Indices.GetSubArray(triangleCursor * 3, triangles * 3));
                dagMaterials.AddRange(output.Materials.GetSubArray(triangleCursor, triangles));
                triangleCursor += triangles;
            }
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

        #region Data
        // Native copies of the source arrays. Missing attributes are an empty array.
        private readonly struct SourceData : IDisposable
        {
            public readonly NativeArray<float3> Positions;
            public readonly NativeArray<float4> Attributes;
            public readonly NativeArray<int> Indices;
            public readonly NativeArray<int> Materials;
            public readonly bool HasMaterials;

            public SourceData(Vector3[] positions, Vector4[] attributes, int[] indices,
                int[] materials)
            {
                Positions = new NativeArray<float3>(positions.Length, Allocator.Persistent);
                Positions.Reinterpret<Vector3>().CopyFrom(positions);
                Attributes = new NativeArray<float4>(attributes?.Length ?? 0, Allocator.Persistent);
                if (attributes != null)
                {
                    Attributes.Reinterpret<Vector4>().CopyFrom(attributes);
                }
                Indices = new NativeArray<int>(indices, Allocator.Persistent);
                HasMaterials = materials != null;
                Materials = HasMaterials ? new NativeArray<int>(materials, Allocator.Persistent) :
                    new NativeArray<int>(indices.Length / 3, Allocator.Persistent);
            }

            public void Dispose()
            {
                Positions.Dispose();
                Attributes.Dispose();
                Indices.Dispose();
                Materials.Dispose();
            }
        }

        // Native copies of the card arrays (ClusterCards). Empty arrays and 0 levels when the build has no cards.
        private readonly struct CardData : IDisposable
        {
            public readonly NativeArray<int> VertexSource;
            public readonly NativeArray<int> CardOfVertex;
            public readonly NativeArray<int> LevelVertices;
            public readonly NativeArray<int> TriangleCount;
            public readonly NativeArray<float3> Centers;
            public readonly NativeArray<float> Ranks;
            public readonly int Levels;
            public readonly int SourceVertexCount;

            public CardData(ClusterCards cards)
            {
                bool has = cards != null && cards.Count > 0;
                VertexSource = new NativeArray<int>(has ? cards.VertexSource : Array.Empty<int>(), Allocator.Persistent);
                CardOfVertex = new NativeArray<int>(has ? cards.CardOfVertex : Array.Empty<int>(), Allocator.Persistent);
                LevelVertices = new NativeArray<int>(has ? cards.LevelVertices : Array.Empty<int>(), Allocator.Persistent);
                TriangleCount = new NativeArray<int>(has ? cards.CardTriangleCount : Array.Empty<int>(),
                    Allocator.Persistent);
                Centers = new NativeArray<float3>(has ? cards.Count : 0, Allocator.Persistent);
                if (has) Centers.Reinterpret<Vector3>().CopyFrom(cards.CardCenters);
                Ranks = new NativeArray<float>(has ? cards.CardRanks : Array.Empty<float>(), Allocator.Persistent);
                Levels = has ? cards.Levels : 0;
                SourceVertexCount = has ? cards.SourceVertexCount : 0;
            }

            public void Dispose()
            {
                VertexSource.Dispose();
                CardOfVertex.Dispose();
                LevelVertices.Dispose();
                TriangleCount.Dispose();
                Centers.Dispose();
                Ranks.Dispose();
            }
        }

        // Clusters that a job wrote. A source of n triangles makes at most n clusters, so each group writes its
        // clusters and triangles at the slot of its first source triangle.
        private struct ClusterOutput : IDisposable
        {
            [NativeDisableParallelForRestriction] public NativeArray<int> Indices;
            [NativeDisableParallelForRestriction] public NativeArray<int> Materials;
            [NativeDisableParallelForRestriction] public NativeArray<int> TriangleCount;
            [NativeDisableParallelForRestriction] public NativeArray<float4> Spheres;
            [NativeDisableParallelForRestriction] public NativeArray<float3> BoxMin;
            [NativeDisableParallelForRestriction] public NativeArray<float3> BoxMax;

            public ClusterOutput(int triangles)
            {
                Indices = new NativeArray<int>(triangles * 3, Allocator.Persistent, NativeArrayOptions.UninitializedMemory);
                Materials = new NativeArray<int>(triangles, Allocator.Persistent, NativeArrayOptions.UninitializedMemory);
                TriangleCount = new NativeArray<int>(triangles, Allocator.Persistent,
                    NativeArrayOptions.UninitializedMemory);
                Spheres = new NativeArray<float4>(triangles, Allocator.Persistent, NativeArrayOptions.UninitializedMemory);
                BoxMin = new NativeArray<float3>(triangles, Allocator.Persistent, NativeArrayOptions.UninitializedMemory);
                BoxMax = new NativeArray<float3>(triangles, Allocator.Persistent, NativeArrayOptions.UninitializedMemory);
            }

            // Splits the triangles into clusters and writes them at the given slot. Returns the cluster count.
            public int Write(in UnsafeList<int> indices, in UnsafeList<int> materials, in ClusterWeldView weld,
                int maxTriangles, int slot)
            {
                var clusterTriangles = new UnsafeList<int>(indices.Length / 3 + 1, Allocator.Persistent);
                var clusterStart = new UnsafeList<int>(indices.Length / 3 / math.max(1, maxTriangles) + 8,
                    Allocator.Persistent);
                ClusterPartitioner.Clusters(indices, weld, maxTriangles, ref clusterTriangles, ref clusterStart);
                int count = clusterStart.Length - 1;
                int indexCursor = slot * 3;
                int triangleCursor = slot;
                for (int cluster = 0; cluster < count; cluster++)
                {
                    int first = clusterStart[cluster];
                    int end = clusterStart[cluster + 1];
                    float3 minimum = weld.Position(indices[clusterTriangles[first] * 3]);
                    float3 maximum = minimum;
                    for (int entry = first; entry < end; entry++)
                    {
                        int triangle = clusterTriangles[entry];
                        Materials[triangleCursor++] = materials[triangle];
                        for (int corner = 0; corner < 3; corner++)
                        {
                            int vertex = indices[triangle * 3 + corner];
                            Indices[indexCursor++] = vertex;
                            float3 point = weld.Position(vertex);
                            minimum = math.min(minimum, point);
                            maximum = math.max(maximum, point);
                        }
                    }
                    // The sphere center is the box center, as in UnityEngine.Bounds.
                    float3 center = minimum + (maximum - minimum) * 0.5f;
                    float radius = 0f;
                    for (int entry = first; entry < end; entry++)
                    {
                        int triangle = clusterTriangles[entry];
                        for (int corner = 0; corner < 3; corner++)
                        {
                            radius = math.max(radius, math.distance(weld.Position(indices[triangle * 3 + corner]),
                                center));
                        }
                    }
                    TriangleCount[slot + cluster] = end - first;
                    Spheres[slot + cluster] = new float4(center, radius);
                    BoxMin[slot + cluster] = minimum;
                    BoxMax[slot + cluster] = maximum;
                }
                clusterStart.Dispose();
                clusterTriangles.Dispose();
                return count;
            }

            public void Dispose()
            {
                Indices.Dispose();
                Materials.Dispose();
                TriangleCount.Dispose();
                Spheres.Dispose();
                BoxMin.Dispose();
                BoxMax.Dispose();
            }
        }
        #endregion

        #region Jobs
        [BurstCompile(CompileSynchronously = true)]
        private struct LevelZeroJob : IJob
        {
            [ReadOnly] public NativeArray<int> Indices;
            [ReadOnly] public NativeArray<int> Materials;
            [ReadOnly] public NativeArray<int> ClassOf;
            [ReadOnly] public NativeArray<float3> Positions;
            [ReadOnly] public NativeArray<int> MemberStart;
            [ReadOnly] public NativeArray<int> Members;
            public int ClusterTriangles;
            public ClusterOutput Output;
            public NativeArray<int> ClusterCount;

            public void Execute()
            {
                var weld = new ClusterWeldView(ClassOf, Positions, MemberStart, Members);
                var indices = new UnsafeList<int>(Indices.Length + 1, Allocator.Persistent);
                for (int index = 0; index < Indices.Length; index++)
                {
                    indices.Add(Indices[index]);
                }
                var materials = new UnsafeList<int>(Materials.Length + 1, Allocator.Persistent);
                for (int index = 0; index < Materials.Length; index++)
                {
                    materials.Add(Materials[index]);
                }
                ClusterCount[0] = Output.Write(indices, materials, weld, ClusterTriangles, 0);
                materials.Dispose();
                indices.Dispose();
            }
        }

        [BurstCompile(CompileSynchronously = true)]
        private struct GroupJob : IJob
        {
            [ReadOnly] public NativeArray<int> Indices;
            [ReadOnly] public NativeArray<int> ClusterIndexStart;
            [ReadOnly] public NativeArray<int> ClusterTriangleCount;
            [ReadOnly] public NativeArray<int> ClassOf;
            [ReadOnly] public NativeArray<float3> Positions;
            [ReadOnly] public NativeArray<int> MemberStart;
            [ReadOnly] public NativeArray<int> Members;
            public int GroupSize;
            public NativeList<int> GroupMembers;
            public NativeList<int> GroupStart;

            public void Execute()
            {
                var weld = new ClusterWeldView(ClassOf, Positions, MemberStart, Members);
                var members = new UnsafeList<int>(ClusterIndexStart.Length + 1, Allocator.Persistent);
                var starts = new UnsafeList<int>(ClusterIndexStart.Length / math.max(1, GroupSize) + 8,
                    Allocator.Persistent);
                ClusterPartitioner.Groups(Indices, ClusterIndexStart, ClusterTriangleCount, weld, GroupSize, ref members,
                    ref starts);
                for (int index = 0; index < members.Length; index++)
                {
                    GroupMembers.Add(members[index]);
                }
                for (int index = 0; index < starts.Length; index++)
                {
                    GroupStart.Add(starts[index]);
                }
                starts.Dispose();
                members.Dispose();
            }
        }

        // Locked classes of one level: classes that two groups share, and classes on edges that do not have exactly
        // two triangles in the level surface (mesh border, non-manifold edges, the border of root clusters). Also the
        // class edges of the level, sorted and each once, for the result check of the simplifier.
        [BurstCompile(CompileSynchronously = true)]
        private struct LockJob : IJob
        {
            [ReadOnly] public NativeArray<int> Indices;
            [ReadOnly] public NativeArray<int> ClusterIndexStart;
            [ReadOnly] public NativeArray<int> ClusterTriangleCount;
            [ReadOnly] public NativeArray<int> ClassOf;
            [ReadOnly] public NativeArray<int> GroupMembers;
            [ReadOnly] public NativeArray<int> GroupStart;
            public NativeArray<int> GroupOfClass;
            public NativeArray<byte> Locked;
            public NativeList<long> LevelEdges;

            public void Execute()
            {
                for (int positionClass = 0; positionClass < Locked.Length; positionClass++)
                {
                    GroupOfClass[positionClass] = -1;
                    Locked[positionClass] = 0;
                }
                int corners = 0;
                for (int group = 0; group < GroupStart.Length - 1; group++)
                {
                    for (int member = GroupStart[group]; member < GroupStart[group + 1]; member++)
                    {
                        int cluster = GroupMembers[member];
                        int start = ClusterIndexStart[cluster];
                        int end = start + ClusterTriangleCount[cluster] * 3;
                        corners += end - start;
                        for (int index = start; index < end; index++)
                        {
                            int positionClass = ClassOf[Indices[index]];
                            int owner = GroupOfClass[positionClass];
                            if (owner < 0)
                            {
                                GroupOfClass[positionClass] = group;
                            }
                            else if (owner != group)
                            {
                                Locked[positionClass] = 1;
                            }
                        }
                    }
                }

                var edges = new UnsafeList<long>(corners + 1, Allocator.Persistent);
                for (int cluster = 0; cluster < ClusterIndexStart.Length; cluster++)
                {
                    int start = ClusterIndexStart[cluster];
                    int end = start + ClusterTriangleCount[cluster] * 3;
                    for (int corner = start; corner < end; corner += 3)
                    {
                        for (int edge = 0; edge < 3; edge++)
                        {
                            edges.Add(ClusterWeld.EdgeKey(ClassOf[Indices[corner + edge]],
                                ClassOf[Indices[corner + (edge + 1) % 3]]));
                        }
                    }
                }
                edges.Sort();
                for (int start = 0; start < edges.Length;)
                {
                    int end = start + 1;
                    while (end < edges.Length && edges[end] == edges[start]) end++;
                    if (end - start != 2)
                    {
                        Locked[(int)(edges[start] >> 32)] = 1;
                        Locked[(int)(edges[start] & 0xffffffff)] = 1;
                    }
                    LevelEdges.Add(edges[start]);
                    start = end;
                }
                edges.Dispose();
            }
        }

        // Simplifies one group, measures its error and splits the result into clusters of the next level.
        [BurstCompile(CompileSynchronously = true)]
        private struct SimplifyJob : IJobParallelFor
        {
            [ReadOnly] public NativeArray<int> Indices;
            [ReadOnly] public NativeArray<int> Materials;
            [ReadOnly] public NativeArray<int> ClusterIndexStart;
            [ReadOnly] public NativeArray<int> ClusterTriangleCount;
            [ReadOnly] public NativeArray<int> GroupMembers;
            [ReadOnly] public NativeArray<int> GroupStart;
            [ReadOnly] public NativeArray<int> GroupTriangleOffset;
            [ReadOnly] public NativeArray<int> ClassOf;
            [ReadOnly] public NativeArray<float3> Positions;
            [ReadOnly] public NativeArray<int> MemberStart;
            [ReadOnly] public NativeArray<int> Members;
            [ReadOnly] public NativeArray<float4> Attributes;
            [ReadOnly] public NativeArray<byte> Locked;
            [ReadOnly] public NativeArray<long> LevelEdges;
            public ClusterDagSettings Settings;
            // The level of the groups, and the cards (ClusterCards; empty arrays and 0 levels without cards).
            public int Level;
            [ReadOnly] public NativeArray<int> CardSource;
            [ReadOnly] public NativeArray<int> CardOfVertex;
            [ReadOnly] public NativeArray<int> CardLevelVertices;
            [ReadOnly] public NativeArray<int> CardTriangleCount;
            [ReadOnly] public NativeArray<float3> CardCenters;
            [ReadOnly] public NativeArray<float> CardRanks;
            public int CardLevels;
            public int CardSourceVertices;
            public ClusterOutput Output;
            public NativeArray<int> GroupClusterCount;
            public NativeArray<float> GroupError;

            public void Execute(int group)
            {
                var weld = new ClusterWeldView(ClassOf, Positions, MemberStart, Members);
                var merged = new UnsafeList<int>(Settings.ClusterTriangles * Settings.GroupClusters * 6,
                    Allocator.Persistent);
                var mergedMaterials = new UnsafeList<int>(Settings.ClusterTriangles * Settings.GroupClusters * 2,
                    Allocator.Persistent);
                for (int member = GroupStart[group]; member < GroupStart[group + 1]; member++)
                {
                    int cluster = GroupMembers[member];
                    int start = ClusterIndexStart[cluster];
                    int end = start + ClusterTriangleCount[cluster] * 3;
                    for (int index = start; index < end; index++)
                    {
                        merged.Add(Indices[index]);
                    }
                    for (int triangle = start / 3; triangle < end / 3; triangle++)
                    {
                        mergedMaterials.Add(Materials[triangle]);
                    }
                }
                int sourceTriangles = merged.Length / 3;
                var original = new UnsafeList<int>(merged.Length + 1, Allocator.Persistent);
                original.AddRange(merged);
                if (Level < CardLevels && ReduceCards(ref merged, ref mergedMaterials, weld, out float cardError))
                {
                    if (merged.Length / 3 > sourceTriangles * Settings.MinimumProgress)
                    {
                        GroupClusterCount[group] = -1;
                    }
                    else
                    {
                        GroupError[group] = cardError;
                        GroupClusterCount[group] = Output.Write(merged, mergedMaterials, weld, Settings.ClusterTriangles,
                            GroupTriangleOffset[group]);
                    }
                    mergedMaterials.Dispose();
                    original.Dispose();
                    merged.Dispose();
                    return;
                }
                int target = math.max(1, (int)math.round(sourceTriangles * Settings.GroupReduction));
                bool kept = ClusterSimplifier.Simplify(ref merged, target, weld, Attributes, Locked, LevelEdges,
                    ref mergedMaterials);
                if (!kept || merged.Length / 3 > sourceTriangles * Settings.MinimumProgress)
                {
                    GroupClusterCount[group] = -1;
                }
                else
                {
                    GroupError[group] = ClusterSimplifier.Deviation(original, merged, weld);
                    GroupClusterCount[group] = Output.Write(merged, mergedMaterials, weld, Settings.ClusterTriangles,
                        GroupTriangleOffset[group]);
                }
                mergedMaterials.Dispose();
                original.Dispose();
                merged.Dispose();
            }

            // A group that is mostly whole cards: keeps the half of its whole cards with the lower ranks, written with
            // the scaled copies of the next level, and simplifies the other triangles as usual. The error is the mean
            // distance from a removed card to the nearest kept card (how far the leaf pattern moves), at least the
            // error of the other triangles. False when the group is not mostly whole cards (merged is unchanged).
            private bool ReduceCards(ref UnsafeList<int> merged, ref UnsafeList<int> materials, in ClusterWeldView weld,
                out float error)
            {
                error = 0f;
                int triangles = merged.Length / 3;
                var cards = new UnsafeList<int>(64, Allocator.Persistent);
                var counts = new UnsafeList<int>(64, Allocator.Persistent);
                var triangleCard = new UnsafeList<int>(triangles + 1, Allocator.Persistent);
                for (int triangle = 0; triangle < triangles; triangle++)
                {
                    int card = TriangleCard(merged, triangle);
                    triangleCard.Add(card);
                    if (card < 0) continue;

                    int slot = IndexOf(cards, card);
                    if (slot < 0)
                    {
                        cards.Add(card);
                        counts.Add(0);
                        slot = cards.Length - 1;
                    }
                    counts[slot] = counts[slot] + 1;
                }
                // Whole cards: all their triangles are in this group (a card on a group border stays as it is).
                var whole = new UnsafeList<int>(cards.Length + 1, Allocator.Persistent);
                int wholeTriangles = 0;
                for (int slot = 0; slot < cards.Length; slot++)
                {
                    if (counts[slot] != CardTriangleCount[cards[slot]]) continue;

                    whole.Add(cards[slot]);
                    wholeTriangles += counts[slot];
                }
                bool reduce = whole.Length >= 2 && wholeTriangles * 2 >= triangles;
                if (reduce)
                {
                    // Rank order (insertion sort: a group holds a few hundred cards at most).
                    for (int index = 1; index < whole.Length; index++)
                    {
                        int card = whole[index];
                        int other = index - 1;
                        while (other >= 0 && CardRanks[whole[other]] > CardRanks[card])
                        {
                            whole[other + 1] = whole[other];
                            other--;
                        }
                        whole[other + 1] = card;
                    }
                    int keep = (whole.Length + 1) / 2;
                    double distanceSum = 0.0;
                    for (int index = keep; index < whole.Length; index++)
                    {
                        float nearest = float.MaxValue;
                        for (int kept = 0; kept < keep; kept++)
                        {
                            nearest = math.min(nearest, math.distance(CardCenters[whole[index]], CardCenters[whole[kept]]));
                        }
                        distanceSum += nearest;
                    }
                    error = (float)(distanceSum / math.max(1, whole.Length - keep));

                    var output = new UnsafeList<int>(merged.Length + 1, Allocator.Persistent);
                    var outputMaterials = new UnsafeList<int>(triangles + 1, Allocator.Persistent);
                    var rest = new UnsafeList<int>(merged.Length + 1, Allocator.Persistent);
                    var restMaterials = new UnsafeList<int>(triangles + 1, Allocator.Persistent);
                    for (int triangle = 0; triangle < triangles; triangle++)
                    {
                        int card = triangleCard[triangle];
                        int position = card >= 0 ? IndexOf(whole, card) : -1;
                        if (position < 0)
                        {
                            for (int corner = 0; corner < 3; corner++)
                            {
                                rest.Add(merged[triangle * 3 + corner]);
                            }
                            restMaterials.Add(materials[triangle]);
                        }
                        else if (position < keep)
                        {
                            for (int corner = 0; corner < 3; corner++)
                            {
                                int source = CardSource[merged[triangle * 3 + corner]];
                                output.Add(CardLevelVertices[(Level + 1) * CardSourceVertices + source]);
                            }
                            outputMaterials.Add(materials[triangle]);
                        }
                    }
                    if (rest.Length > 0)
                    {
                        int restTriangles = rest.Length / 3;
                        var restOriginal = new UnsafeList<int>(rest.Length + 1, Allocator.Persistent);
                        restOriginal.AddRange(rest);
                        var restMaterialsOriginal = new UnsafeList<int>(restMaterials.Length + 1, Allocator.Persistent);
                        restMaterialsOriginal.AddRange(restMaterials);
                        int target = math.max(1, (int)math.round(restTriangles * Settings.GroupReduction));
                        bool simplified = ClusterSimplifier.Simplify(ref rest, target, weld, Attributes, Locked, LevelEdges,
                            ref restMaterials);
                        if (simplified && rest.Length / 3 < restTriangles)
                        {
                            error = math.max(error, ClusterSimplifier.Deviation(restOriginal, rest, weld));
                        }
                        else
                        {
                            rest.Clear();
                            rest.AddRange(restOriginal);
                            restMaterials.Clear();
                            restMaterials.AddRange(restMaterialsOriginal);
                        }
                        restMaterialsOriginal.Dispose();
                        restOriginal.Dispose();
                    }
                    output.AddRange(rest);
                    outputMaterials.AddRange(restMaterials);
                    merged.Clear();
                    merged.AddRange(output);
                    materials.Clear();
                    materials.AddRange(outputMaterials);
                    restMaterials.Dispose();
                    rest.Dispose();
                    outputMaterials.Dispose();
                    output.Dispose();
                }
                whole.Dispose();
                triangleCard.Dispose();
                counts.Dispose();
                cards.Dispose();
                return reduce;
            }

            // The card of a triangle whose three vertices are on one card, or -1.
            private int TriangleCard(in UnsafeList<int> indices, int triangle)
            {
                int card = CardOfVertex[indices[triangle * 3]];
                if (card < 0) return -1;

                return CardOfVertex[indices[triangle * 3 + 1]] == card && CardOfVertex[indices[triangle * 3 + 2]] == card ?
                    card : -1;
            }

            private static int IndexOf(in UnsafeList<int> list, int value)
            {
                for (int index = 0; index < list.Length; index++)
                {
                    if (list[index] == value) return index;
                }
                return -1;
            }
        }
        #endregion
    }
}
