using System;
using System.Collections.Generic;
using System.Linq;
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

        // The voxel rule of Unreal Nanite (UE 5.8 FClusterDAG::ReduceGroup): a group targets VoxelsPerVertex voxels for each
        // of its vertices, at the voxel size VoxelSizeScale x sqrt(area / target voxels), grown in 10 % steps until the
        // voxels fit. (USER 12-02 had twice the Nanite budget against power-of-two voxel sizes; voxel sizes are whole grid
        // steps since brick format 5, so the Nanite budget is back.)
        private const float VoxelsPerVertex = 0.75f;
        private const float VoxelSizeScale = 0.75f;

        /// <summary>The message of a build on a platform that cannot build.</summary>
        public const string UnsupportedMessage = "Virtual geometry builds need the meshoptimizer plugin of Looga " +
            "Graphics Pro (meshoptimizer_looga), which ships for Windows x64 editors and players only, or the plugin " +
            "did not load. Build the virtual geometry data in a Windows x64 editor.";

        /// <summary>Builds the cluster hierarchy.</summary>
        /// <param name="positions">Source vertex positions in object space.</param>
        /// <param name="normals">Source vertex normals. Can be null. In the simplification error.</param>
        /// <param name="indices">Triangle indices into the source vertices.</param>
        /// <param name="settings">Cluster and group sizes.</param>
        public static ClusterDag Build(Vector3[] positions, Vector3[] normals, int[] indices, ClusterDagSettings settings)
        {
            return Build(positions, normals, null, indices, settings);
        }

        /// <summary>Builds the cluster hierarchy. The simplification error includes the attributes.</summary>
        /// <param name="positions">Source vertex positions in object space.</param>
        /// <param name="normals">Source vertex normals. Can be null. In the simplification error.</param>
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
        /// <param name="normals">Source vertex normals. Can be null. In the simplification error.</param>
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
        /// <param name="normals">Vertex normals for the same vertices. Can be null. In the simplification error.</param>
        /// <param name="attributes">Vertex attributes for the same vertices, for example the color. Can be null.</param>
        /// <param name="indices">Triangle indices into the source vertices (not the copies).</param>
        /// <param name="triangleMaterials">The material slot of each triangle. Can be null.</param>
        /// <param name="settings">Cluster and group sizes.</param>
        /// <param name="cards">The cards of the mesh, or null for the build without card levels.</param>
        /// <exception cref="PlatformNotSupportedException">Not a Windows x64 editor or player.</exception>
        public static ClusterDag Build(Vector3[] positions, Vector3[] normals, Vector4[] attributes, int[] indices,
            int[] triangleMaterials, ClusterDagSettings settings, ClusterCards cards)
        {
            return Build(positions, normals, attributes, indices, triangleMaterials, settings, cards, null);
        }

        /// <summary>
        /// Builds the cluster hierarchy with voxel brick parents: each group takes as its parent the simplified
        /// triangles or one brick of its triangles (<see cref="ClusterVoxelizer"/>), whichever has the smaller error,
        /// and bricks merge into coarser bricks up to a root. The triangle error then includes the surface area that the
        /// simplification loses (as the square root of the lost area), so groups whose cards thin out take bricks.
        /// </summary>
        /// <param name="positions">Vertex positions (with the card copies when <paramref name="cards"/> is set).</param>
        /// <param name="normals">Vertex normals for the same vertices. Can be null. In the simplification error.</param>
        /// <param name="attributes">Vertex attributes for the same vertices, for example the color. Can be null.</param>
        /// <param name="indices">Triangle indices into the source vertices (not the copies).</param>
        /// <param name="triangleMaterials">The material slot of each triangle. Can be null.</param>
        /// <param name="settings">Cluster and group sizes.</param>
        /// <param name="cards">The cards of the mesh, or null for the build without card levels.</param>
        /// <param name="bricks">The brick inputs, or null for the build without bricks.</param>
        /// <param name="assembly">The assembly cards, or null for the build without assembly cards.</param>
        /// <param name="preserveArea">
        /// The area-preserving levels, or null for the build without them. Cannot be used with <paramref name="cards"/>.
        /// </param>
        /// <param name="uvs">
        /// UV channels for the same vertices (each null or one entry for each position; at most
        /// ClusterAttributeLayout.MaximumUvChannels), or null. In the simplification error, with the normals and the
        /// attributes (as Unreal Nanite).
        /// </param>
        /// <exception cref="PlatformNotSupportedException">Not a Windows x64 editor or player.</exception>
        public static ClusterDag Build(Vector3[] positions, Vector3[] normals, Vector4[] attributes, int[] indices,
            int[] triangleMaterials, ClusterDagSettings settings, ClusterCards cards, ClusterBrickInput bricks,
            ClusterAssemblyInput assembly = null, ClusterPreserveArea preserveArea = null, Vector2[][] uvs = null)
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
            if (uvs != null)
            {
                if (uvs.Length > ClusterAttributeLayout.MaximumUvChannels)
                {
                    throw new ArgumentException($"At most {ClusterAttributeLayout.MaximumUvChannels} UV channels.");
                }
                foreach (Vector2[] channel in uvs)
                {
                    if (channel != null && channel.Length != positions.Length)
                    {
                        throw new ArgumentException("A UV channel must have one entry for each position.");
                    }
                }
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
            if (bricks != null) CheckBricks(bricks, positions.Length, triangleMaterials);
            if (assembly != null) CheckAssembly(assembly, indices.Length / 3, positions.Length, cards);
            int extraVertices = preserveArea != null ? ExtraVertices(preserveArea, positions.Length, cards) :
                settings.Simplifier == ClusterSimplifierKind.Quadric ?
                    (int)Math.Ceiling(QuadricVertexCapacity * (double)positions.Length) : 0;

            var source = new SourceData(positions, normals, attributes, uvs, indices, triangleMaterials);
            var cardData = new CardData(cards);
            BrickData brickData = bricks != null ? new BrickData(bricks, positions.Length) : null;
            // The coverage rays of the voxels hit the source triangles (as the Nanite ray tracing scene of the leaves).
            Phase("ray scene");
            // Builds that add vertices (all plants) use the triangle normals there: the stored plants have this look.
            brickData?.BuildScene(source.Positions, source.Indices, source.Materials, source.HasMaterials,
                extraVertices == 0 ? normals : null);
            Phase("level 0");
            Cancellation.ThrowIfCancellationRequested();
            try
            {
                return Build(source, cardData, settings, brickData, assembly, preserveArea, positions.Length,
                    positions.Length + extraVertices);
            }
            finally
            {
                brickData?.Dispose();
                cardData.Dispose();
                source.Dispose();
            }
        }

        // The new vertices that a quadric build can add (ClusterSimplifierKind.Quadric), as a multiple of the source
        // vertices: each level adds at most about its unlocked vertices, and the levels halve.
        private const float QuadricVertexCapacity = 3f;

        // The room for new vertices of a Preserve Area build.
        private static int ExtraVertices(ClusterPreserveArea preserveArea, int vertexCount, ClusterCards cards)
        {
            if (cards != null) throw new ArgumentException("Preserve Area levels cannot be used with card levels.");
            float capacity = preserveArea.VertexCapacity;
            if (!(capacity >= 0f && capacity <= 16f))
            {
                throw new ArgumentException("The Preserve Area vertex capacity must be 0 to 16.");
            }
            double extra = Math.Ceiling(capacity * (double)vertexCount);
            if (extra + vertexCount > int.MaxValue / 8)
            {
                throw new ArgumentException("The Preserve Area vertex capacity is too large for this mesh.");
            }
            return (int)extra;
        }

        private static void CheckBricks(ClusterBrickInput bricks, int vertexCount, int[] triangleMaterials)
        {
            float edge = bricks.MinimumEdge;
            // A positive normal float with an empty mantissa is a power of two.
            if (!(edge > 0f) || float.IsInfinity(edge) || (math.asint(edge) & 0x007FFFFF) != 0)
            {
                throw new ArgumentException("The smallest voxel edge must be a positive power of two.");
            }
            if (bricks.Channels < 0 || (bricks.Channels > 0 &&
                (bricks.VertexValues == null || bricks.VertexValues.Length != (long)vertexCount * bricks.Channels)))
            {
                throw new ArgumentException("The voxel vertex values must have the channel count for each position.");
            }
            if (bricks.MaterialCount < 1 || bricks.MaterialCount > VgMeshData.MaximumMaterials)
            {
                throw new ArgumentException($"The brick material count must be 1 to {VgMeshData.MaximumMaterials}.");
            }
            if (triangleMaterials == null) return;

            foreach (int material in triangleMaterials)
            {
                if ((uint)material >= (uint)bricks.MaterialCount)
                {
                    throw new ArgumentException("A triangle material is outside the brick material count.");
                }
            }
        }

        private static void CheckAssembly(ClusterAssemblyInput assembly, int triangleCount, int vertexCount,
            ClusterCards cards)
        {
            if (assembly.LockedVertices != null && assembly.LockedVertices.Length != vertexCount)
            {
                throw new ArgumentException("The locked vertices must have one entry for each position.");
            }
            if (assembly.TriangleCard == null || assembly.TriangleCard.Length != triangleCount)
            {
                throw new ArgumentException("The assembly must give a card (or -1) for each triangle.");
            }
            int cardCount = assembly.CardError?.Length ?? 0;
            if (assembly.CardBounds == null || assembly.CardBounds.Length != cardCount)
            {
                throw new ArgumentException("The assembly must give an error and an error sphere for each card.");
            }
            foreach (int card in assembly.TriangleCard)
            {
                if (card < -1 || card >= cardCount) throw new ArgumentException("A triangle card is out of range.");
            }
            if (assembly.RootLevels == null) return;

            if (assembly.RootLevelErrors == null || assembly.RootLevelErrors.Length != assembly.RootLevels.Length)
            {
                throw new ArgumentException("The assembly must give an error for each root level.");
            }
            foreach (int[] rootLevel in assembly.RootLevels)
            {
                if (rootLevel == null || rootLevel.Length % 3 != 0)
                {
                    throw new ArgumentException("Root levels must be triangles.");
                }
                foreach (int index in rootLevel)
                {
                    if ((uint)index >= (uint)vertexCount) throw new ArgumentException("A root level index is out of range.");
                }
            }
        }

        #region Build
        private static ClusterDag Build(in SourceData source, in CardData cards, in ClusterDagSettings settings,
            BrickData bricks, ClusterAssemblyInput assembly, ClusterPreserveArea preserveArea, int sourceVertices,
            int vertexCapacity)
        {
            int sourceTriangles = source.Indices.Length / 3;
            var clusters = new List<Cluster>();
            var groups = new List<ClusterGroup>();
            ClusterWeld weld = ClusterWeld.Create(source.Positions, vertexCapacity);
            // Preserve Area and quadric builds: room for the new classes after the source classes, and for the new
            // vertices.
            bool quadric = settings.Simplifier == ClusterSimplifierKind.Quadric;
            AreaData area = preserveArea != null || quadric ?
                new AreaData(ref weld, sourceVertices, vertexCapacity,
                    preserveArea?.VertexCapacity ?? QuadricVertexCapacity) { PreserveArea = preserveArea != null } : null;
            if (area != null && bricks != null) bricks.VertexOrigin = area.VertexOrigin;
            var locked = new NativeArray<byte>(weld.Positions.Length, Allocator.Persistent);
            var openClasses = new NativeArray<byte>(weld.Positions.Length, Allocator.Persistent);
            var groupOfClass = new NativeArray<int>(weld.Positions.Length, Allocator.Persistent);
            // The classes that no simplification moves (assembly locked vertices).
            var fixedClasses = new NativeArray<byte>(weld.Positions.Length, Allocator.Persistent);
            if (assembly?.LockedVertices != null)
            {
                for (int vertex = 0; vertex < assembly.LockedVertices.Length; vertex++)
                {
                    if (assembly.LockedVertices[vertex]) fixedClasses[weld.ClassOf[vertex]] = 1;
                }
            }
            // Preserve Area simplifies the mesh border and moves it out again. The quadric simplifier locks only the group
            // borders, as Unreal Nanite (the mesh border has edge quadrics).
            bool simplifyMeshBorders = (assembly != null && assembly.SimplifyMeshBorders) || area != null;
            var dagIndices = new NativeList<int>(source.Indices.Length * 2, Allocator.Persistent);
            var dagMaterials = new NativeList<int>(sourceTriangles * 2, Allocator.Persistent);
            var output = new ClusterOutput(sourceTriangles);
            int level = 0;
            try
            {
                var current = new List<int>();
                if (assembly == null && settings.Simplifier == ClusterSimplifierKind.Quadric)
                {
                    // Quadric builds: the strict partition (as Nanite) with the bisections of each depth in parallel;
                    // the same clusters as LevelZeroJob (ClusterPartitioner.StrictClustersParallel).
                    LevelZeroParallel(source, weld, settings, output, dagIndices, dagMaterials, clusters, current);
                }
                else if (assembly == null)
                {
                    var levelZero = new LevelZeroJob
                    {
                        Indices = source.Indices,
                        Materials = source.Materials,
                        ClassOf = weld.ClassOf,
                        Positions = weld.Positions.AsArray(),
                        MemberStart = weld.MemberStart.AsArray(),
                        Members = weld.Members,
                        ClusterTriangles = settings.ClusterTriangles,
                        Strict = settings.Simplifier == ClusterSimplifierKind.Quadric,
                        Output = output,
                        ClusterCount = new NativeArray<int>(1, Allocator.Persistent)
                    };
                    levelZero.Run();
                    AddClusters(output, 0, 0, levelZero.ClusterCount[0], 0, 0f, Vector4.zero, dagIndices, dagMaterials,
                        clusters, current);
                    levelZero.ClusterCount.Dispose();
                }
                else
                {
                    AddAssemblyLevelZero(source, weld, settings, assembly, output, dagIndices, dagMaterials, clusters,
                        current);
                }

                // Up to one root cluster, as Nanite: the clusters of a group that does not simplify go on to the next
                // level, where they join other groups with other locked borders. Only a level with no progress at all
                // ends the build with several roots.
                int rootTriangles = assembly?.RootTriangles ?? 0;
                // Extra root voxel levels (quadric builds, not assembly parts): see RootClusterBricks.
                bool extraRootLevels = settings.Simplifier == ClusterSimplifierKind.Quadric && assembly == null;
                int rootBricks = bricks?.RootBricks ?? 0;
                while ((current.Count > 1 || rootTriangles > 0 && clusters[current[0]].TriangleCount > rootTriangles &&
                    !clusters[current[0]].IsBrick || extraRootLevels && RootClusterBricks(clusters, current, rootBricks) > 0) &&
                    level + 1 < settings.MaximumLevels)
                {
                    // Root levels replace the cluster levels: one error measure for all levels above level 0.
                    if (assembly?.RootLevels != null && assembly.RootLevels.Length > 0) break;

                    Cancellation.ThrowIfCancellationRequested();
                    Phase($"level {level + 1} ({current.Count} clusters" + (bricks == null ? ")" :
                        $"; voxels {bricks.Voxels.Length}/{bricks.Voxels.Capacity}, values {bricks.VoxelValues.Length}/" +
                        $"{bricks.VoxelValues.Capacity}, extras {bricks.ExtraCenters.Length}/{bricks.ExtraCenters.Capacity})"));
                    var next = new List<int>();
                    if (!BuildLevel(current, level, weld, source, cards, settings, bricks, locked, groupOfClass,
                        dagIndices, dagMaterials, clusters, groups, next, simplifyMeshBorders, fixedClasses, openClasses,
                        area, extraRootLevels ? RootClusterBricks(clusters, current, rootBricks) : 0))
                    {
                        // No group made a parent. With bricks, clusters that failed for the first time try once more: in
                        // the next level a group of clusters that failed before takes voxels (FailedBefore), as Unreal
                        // Nanite voxelizes a group that its triangles cannot reduce (FClusterDAG::ReduceGroup). A level
                        // where every cluster had failed before ends the build.
                        if (bricks == null || !HasFirstFailure(clusters, next)) break;
                    }

                    current = next;
                    level++;
                }
                if (assembly?.RootLevels != null)
                {
                    AddRootLevels(assembly, weld, settings, ref level, current, dagIndices, dagMaterials, clusters,
                        groups);
                }
                Phase("compact");
                area?.Compact(dagIndices, weld, source.Attributes, source.Layout.Stride);
            }
            finally
            {
                output.Dispose();
                area?.Dispose();
                openClasses.Dispose();
                locked.Dispose();
                groupOfClass.Dispose();
                fixedClasses.Dispose();
                weld.Dispose();
            }

            var dag = new ClusterDag
            {
                Clusters = clusters.ToArray(),
                Groups = groups.ToArray(),
                LevelCount = level + 1,
                SourceTriangles = sourceTriangles,
                Indices = dagIndices.AsArray().ToArray(),
                TriangleMaterials = source.HasMaterials ? dagMaterials.AsArray().ToArray() : null,
                Voxels = bricks != null ? bricks.Voxels.AsArray().ToArray() : Array.Empty<BrickVoxel>(),
                Bricks = bricks != null ? bricks.Bricks.ToArray() : Array.Empty<ClusterBrick>(),
                VoxelValues = bricks != null ? bricks.VoxelValues.AsArray().Reinterpret<Vector4>().ToArray() :
                    Array.Empty<Vector4>(),
                VoxelChannels = bricks?.Channels ?? 0
            };
            if (area != null)
            {
                dag.ExtraVertexOrigins = area.ExtraOrigins;
                dag.ExtraVertexPositions = area.ExtraPositions;
                dag.ExtraVertexAttributes = area.ExtraAttributes;
                dag.ExtraVertexAttributeStride = source.Layout.Stride;
            }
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

        // The root levels of an assembly (ClusterAssemblyInput.RootLevels): each level with fewer triangles than the
        // current roots becomes their parent group, written as clusters of the next level.
        private static void AddRootLevels(ClusterAssemblyInput assembly, in ClusterWeld weld,
            in ClusterDagSettings settings, ref int level, List<int> current, NativeList<int> dagIndices,
            NativeList<int> dagMaterials, List<Cluster> clusters, List<ClusterGroup> groups)
        {
            if (current.Count == 0) return;

            int material = dagMaterials[clusters[current[0]].IndexStart / 3];
            var view = new ClusterWeldView(weld.ClassOf, weld.Positions.AsArray(), weld.MemberStart.AsArray(),
                weld.Members);
            var bounds = new List<Vector4>();
            for (int rootLevel = 0; rootLevel < assembly.RootLevels.Length && level + 1 < settings.MaximumLevels;
                rootLevel++)
            {
                int[] triangles = assembly.RootLevels[rootLevel];
                int triangleCount = triangles.Length / 3;
                int rootTriangles = 0;
                float childError = 0f;
                bounds.Clear();
                foreach (int index in current)
                {
                    Cluster cluster = clusters[index];
                    if (cluster.IsBrick) return;

                    rootTriangles += cluster.TriangleCount;
                    childError = Mathf.Max(childError, cluster.LodError);
                    bounds.Add(cluster.LodBounds);
                }
                if (triangleCount == 0 || triangleCount >= rootTriangles) continue;

                var groupData = new ClusterGroup
                {
                    Level = level,
                    Error = Mathf.Max(childError, assembly.RootLevelErrors[rootLevel]),
                    Bounds = EnclosingSphere(bounds),
                    ClusterCount = current.Count,
                    FirstChild = clusters.Count
                };
                int groupIndex = groups.Count;
                foreach (int index in current)
                {
                    Cluster cluster = clusters[index];
                    cluster.Group = groupIndex;
                    cluster.ParentError = groupData.Error;
                    cluster.ParentBounds = groupData.Bounds;
                    clusters[index] = cluster;
                }
                var indices = new UnsafeList<int>(triangles.Length, Allocator.Persistent);
                var materials = new UnsafeList<int>(triangleCount, Allocator.Persistent);
                var output = new ClusterOutput(triangleCount);
                try
                {
                    foreach (int index in triangles)
                    {
                        indices.Add(index);
                    }
                    for (int triangle = 0; triangle < triangleCount; triangle++)
                    {
                        materials.Add(material);
                    }
                    int count = output.Write(indices, materials, view, settings.ClusterTriangles, 0);
                    current.Clear();
                    AddClusters(output, 0, 0, count, level + 1, groupData.Error, groupData.Bounds, dagIndices,
                        dagMaterials, clusters, current);
                }
                finally
                {
                    output.Dispose();
                    materials.Dispose();
                    indices.Dispose();
                }
                groupData.ChildCount = current.Count;
                groups.Add(groupData);
                level++;
            }
        }

        // Level 0 of an assembly: the plain triangles in clusters as usual, then the triangles of each card in clusters
        // of their own, with the card error, the card error sphere and the card index.
        private static void AddAssemblyLevelZero(in SourceData source, in ClusterWeld weld, in ClusterDagSettings settings,
            ClusterAssemblyInput assembly, in ClusterOutput output, NativeList<int> dagIndices,
            NativeList<int> dagMaterials, List<Cluster> clusters, List<int> current)
        {
            int triangleCount = source.Indices.Length / 3;
            int cardCount = assembly.CardError.Length;
            var cardTriangles = new List<int>[cardCount];
            var plainIndices = new NativeList<int>(source.Indices.Length, Allocator.Persistent);
            var plainMaterials = new NativeList<int>(triangleCount, Allocator.Persistent);
            for (int triangle = 0; triangle < triangleCount; triangle++)
            {
                int card = assembly.TriangleCard[triangle];
                if (card >= 0)
                {
                    (cardTriangles[card] ??= new List<int>()).Add(triangle);
                    continue;
                }
                plainIndices.Add(source.Indices[triangle * 3]);
                plainIndices.Add(source.Indices[triangle * 3 + 1]);
                plainIndices.Add(source.Indices[triangle * 3 + 2]);
                plainMaterials.Add(source.Materials[triangle]);
            }
            int plainTriangles = plainMaterials.Length;
            try
            {
                if (plainTriangles > 0)
                {
                    var levelZero = new LevelZeroJob
                    {
                        Indices = plainIndices.AsArray(),
                        Materials = plainMaterials.AsArray(),
                        ClassOf = weld.ClassOf,
                        Positions = weld.Positions.AsArray(),
                        MemberStart = weld.MemberStart.AsArray(),
                        Members = weld.Members,
                        ClusterTriangles = settings.ClusterTriangles,
                        Strict = settings.Simplifier == ClusterSimplifierKind.Quadric,
                        Output = output,
                        ClusterCount = new NativeArray<int>(1, Allocator.Persistent)
                    };
                    levelZero.Run();
                    AddClusters(output, 0, 0, levelZero.ClusterCount[0], 0, 0f, Vector4.zero, dagIndices, dagMaterials,
                        clusters, current);
                    levelZero.ClusterCount.Dispose();
                }
            }
            finally
            {
                plainIndices.Dispose();
                plainMaterials.Dispose();
            }

            var view = new ClusterWeldView(weld.ClassOf, weld.Positions.AsArray(), weld.MemberStart.AsArray(),
                weld.Members);
            // Output slots: the clusters and triangles of each card follow the plain ones (a write never makes more
            // clusters than triangles, so one slot serves both).
            int slot = plainTriangles;
            for (int card = 0; card < cardCount; card++)
            {
                List<int> triangles = cardTriangles[card];
                if (triangles == null) continue;

                var indices = new UnsafeList<int>(triangles.Count * 3, Allocator.Persistent);
                var materials = new UnsafeList<int>(triangles.Count, Allocator.Persistent);
                try
                {
                    foreach (int triangle in triangles)
                    {
                        indices.Add(source.Indices[triangle * 3]);
                        indices.Add(source.Indices[triangle * 3 + 1]);
                        indices.Add(source.Indices[triangle * 3 + 2]);
                        materials.Add(source.Materials[triangle]);
                    }
                    // One cluster for each card: the selection needs one reference with one parent for each card. Card
                    // clusters keep no geometry in the data, so their size has no limit.
                    output.WriteSingle(indices, materials, view, slot);
                    int first = clusters.Count;
                    AddClusters(output, slot, slot, 1, 0, 0f, Vector4.zero, dagIndices, dagMaterials, clusters,
                        current);
                    for (int index = first; index < clusters.Count; index++)
                    {
                        Cluster cluster = clusters[index];
                        cluster.LodError = assembly.CardError[card];
                        cluster.LodBounds = assembly.CardBounds[card];
                        cluster.AssemblyCard = card + 1;
                        clusters[index] = cluster;
                    }
                }
                finally
                {
                    materials.Dispose();
                    indices.Dispose();
                }
                slot += triangles.Count;
            }
        }

        // Groups the clusters of one level and adds the clusters of the next level: triangle groups simplify in parallel
        // (or take a brick, with bricks), bricks group by position and merge. The clusters of a group that does not
        // simplify go to the next level unchanged. False when no group made a parent.
        // The extra root voxel levels of Unreal Nanite (UE 5.8 FClusterDAG::ReduceMesh with ExtraVoxelLevels 2, the
        // setting of meshes that are not assembly parts): a level of one voxel cluster with more than 64 bricks reduces
        // it again into clusters of at most 64 bricks, then one with more than 32 bricks into clusters of at most 32. With
        // rootBricks (VgMeshSettings.RootBricks), the halving goes on to that count: 16, 8, 4, ... Nanite has no such levels.
        // The most bricks of each new cluster, or 0 when the level is not such a root.
        private static int RootClusterBricks(List<Cluster> clusters, List<int> current, int rootBricks)
        {
            if (current.Count != 1 || !clusters[current[0]].IsBrick) return 0;

            int bricks = clusters[current[0]].BrickCount;
            int smallest = rootBricks > 0 ? Math.Min(rootBricks, NaniteRootBricks) : NaniteRootBricks;
            int most = 2 * NaniteRootBricks;
            while (most >= bricks)
            {
                most /= 2;
            }
            return most >= smallest ? most : 0;
        }

        // The bricks of the last extra root voxel level of Unreal Nanite.
        private const int NaniteRootBricks = 32;

        private static bool BuildLevel(List<int> current, int level, in ClusterWeld weld, in SourceData source,
            in CardData cards, in ClusterDagSettings settings, BrickData bricks, NativeArray<byte> locked,
            NativeArray<int> groupOfClass, NativeList<int> dagIndices, NativeList<int> dagMaterials, List<Cluster> clusters,
            List<ClusterGroup> groups, List<int> next, bool simplifyMeshBorders, NativeArray<byte> fixedClasses,
            NativeArray<byte> openClasses, AreaData area, int rootClusterBricks)
        {
            var triangleClusters = new List<int>(current.Count);
            var brickClusters = new List<int>();
            foreach (int cluster in current)
            {
                (clusters[cluster].IsBrick ? brickClusters : triangleClusters).Add(cluster);
            }
            var pending = new List<PendingBrick>();
            bool quadric = settings.Simplifier == ClusterSimplifierKind.Quadric;
            bool progress = false;
            // As Unreal Nanite (UE 5.8 FClusterDAG::ReduceMesh), quadric builds: a level of at most NaniteMaxGroup
            // clusters is one group of all its clusters. With triangle and voxel clusters, the group voxelizes all of
            // them together (AddMixedGroup); with voxel clusters only, it is one voxel group (GroupBricks). A level of
            // triangle clusters only is one group already (the partition keeps NaniteMaxGroup clusters together).
            bool wholeLevel = quadric && bricks != null && current.Count >= 2 && current.Count <= NaniteMaxGroup;
            // Triangle clusters with solid slots (BrickData.SolidSlots) never become voxels: they simplify in triangle
            // groups of their own, and the other clusters of the level make the mixed group without them.
            var solidClusters = new List<int>();
            if (wholeLevel && bricks.SolidSlots != 0u && brickClusters.Count > 0)
            {
                for (int index = triangleClusters.Count - 1; index >= 0; index--)
                {
                    if (!HasSolidTriangle(clusters[triangleClusters[index]], dagMaterials, bricks.SolidSlots)) continue;

                    solidClusters.Add(triangleClusters[index]);
                    triangleClusters.RemoveAt(index);
                }
                solidClusters.Reverse();
            }
            if (solidClusters.Count > 0)
            {
                if (triangleClusters.Count > 0)
                {
                    AddMixedGroup(triangleClusters, brickClusters, clusters, dagIndices, source, bricks, pending);
                }
                else
                {
                    GroupBricks(brickClusters, clusters, groups, bricks, next, pending, quadric, rootClusterBricks,
                        true);
                }
                progress = BuildTriangleGroups(solidClusters, level, weld, source, cards, settings, bricks, locked,
                    groupOfClass, dagIndices, dagMaterials, clusters, groups, next, pending, simplifyMeshBorders,
                    fixedClasses, openClasses, area);
            }
            else if (wholeLevel && triangleClusters.Count > 0 && brickClusters.Count > 0)
            {
                AddMixedGroup(triangleClusters, brickClusters, clusters, dagIndices, source, bricks, pending);
            }
            else
            {
                progress = triangleClusters.Count > 0 && BuildTriangleGroups(triangleClusters, level, weld, source, cards,
                    settings, bricks, locked, groupOfClass, dagIndices, dagMaterials, clusters, groups, next, pending,
                    simplifyMeshBorders, fixedClasses, openClasses, area);
                GroupBricks(brickClusters, clusters, groups, bricks, next, pending, quadric, rootClusterBricks,
                    wholeLevel && triangleClusters.Count == 0);
            }
            bool added = pending.Count > 0 && AddBricks(pending, level, source, bricks, dagIndices, dagMaterials, clusters,
                groups, next);
            if (added)
            {
                progress = true;
            }
            return progress;
        }

        // The triangle groups of one level. With bricks, a group whose brick has the smaller error goes to the pending
        // bricks. True when a group simplified.
        private static bool BuildTriangleGroups(List<int> current, int level, in ClusterWeld weld, in SourceData source,
            in CardData cards, in ClusterDagSettings settings, BrickData bricks, NativeArray<byte> locked,
            NativeArray<int> groupOfClass, NativeList<int> dagIndices, NativeList<int> dagMaterials, List<Cluster> clusters,
            List<ClusterGroup> groups, List<int> next, List<PendingBrick> pending, bool simplifyMeshBorders,
            NativeArray<byte> fixedClasses, NativeArray<byte> openClasses, AreaData area)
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
            // The generating group of each cluster: clusters of one group share their LOD error and LOD sphere.
            var generatingGroup = new NativeArray<int>(current.Count, Allocator.Persistent);
            {
                var generators = new Dictionary<(float, Vector4), int>();
                for (int member = 0; member < current.Count; member++)
                {
                    Cluster cluster = clusters[current[member]];
                    if (cluster.Level == 0)
                    {
                        generatingGroup[member] = -1;
                        continue;
                    }
                    var key = (cluster.LodError, cluster.LodBounds);
                    if (!generators.TryGetValue(key, out int id)) generators.Add(key, id = generators.Count);
                    generatingGroup[member] = id;
                }
            }
            var groupMembers = new NativeList<int>(current.Count, Allocator.Persistent);
            var groupStart = new NativeList<int>(current.Count / math.max(1, settings.GroupClusters) + 2,
                Allocator.Persistent);
            // With solid slots, solid clusters and the others form separate groups (GroupJob.ClusterClass).
            bool classes = bricks != null && bricks.SolidSlots != 0u;
            var clusterClass = new NativeArray<int>(classes ? current.Count : 0, Allocator.Persistent);
            for (int member = 0; classes && member < current.Count; member++)
            {
                bool solid = HasSolidTriangle(clusters[current[member]], dagMaterials, bricks.SolidSlots);
                clusterClass[member] = solid ? 1 : 0;
            }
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
                GroupStart = groupStart,
                Strict = settings.Simplifier == ClusterSimplifierKind.Quadric,
                GeneratingGroup = generatingGroup,
                ClusterClass = clusterClass
            }.Run();
            generatingGroup.Dispose();
            clusterClass.Dispose();
            if (cards.LevelGeometry)
            {
                KeepCardsTogether(cards, dagIndices, clusterIndexStart, clusterTriangleCount, groupMembers, groupStart,
                    area != null ? area.VertexOrigin : default);
            }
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
                LevelEdges = levelEdges,
                SimplifyMeshBorders = simplifyMeshBorders,
                FixedClasses = fixedClasses,
                // The quadric simplifier locks as Unreal Nanite (Stage N 12-03, USER).
                NaniteLocks = settings.Simplifier == ClusterSimplifierKind.Quadric,
                OpenClasses = openClasses
            }.Run();
            int groupCount = groupStart.Length - 1;
            // Preserve Area: the room of each group for new vertices and classes (vertex start, vertex count, class
            // start, class count).
            var blocks = new NativeArray<int4>(area != null ? groupCount : 0, Allocator.Persistent);
            var groupNewVertices = new NativeArray<int>(groupCount, Allocator.Persistent);
            var groupNewClasses = new NativeArray<int>(groupCount, Allocator.Persistent);
            var vertexOrigin = area != null ? area.VertexOrigin : new NativeArray<int>(0, Allocator.Persistent);
            int vertexStart = area?.State[0] ?? 0;
            int classStart = area?.State[2] ?? 0;
            if (area != null)
            {
                new ReserveJob
                {
                    Indices = dagIndices.AsArray(),
                    ClusterIndexStart = clusterIndexStart,
                    ClusterTriangleCount = clusterTriangleCount,
                    GroupMembers = groupMembers.AsArray(),
                    GroupStart = groupStart.AsArray(),
                    ClassOf = weld.ClassOf,
                    Locked = locked,
                    OpenClasses = openClasses,
                    VertexStamp = area.VertexStamp,
                    ClassStamp = area.ClassStamp,
                    State = area.State,
                    Blocks = blocks,
                    AllClasses = settings.Simplifier == ClusterSimplifierKind.Quadric
                }.Run();
                source.Reserve(area.State[0]);
            }
            var groupTriangleOffset = new NativeArray<int>(groupCount, Allocator.Persistent);
            int offset = 0;
            var groupCards = new HashSet<int>();
            for (int group = 0; group < groupCount; group++)
            {
                groupTriangleOffset[group] = offset;
                groupCards.Clear();
                for (int member = groupStart[group]; member < groupStart[group + 1]; member++)
                {
                    int cluster = groupMembers[member];
                    offset += clusterTriangleCount[cluster];
                    if (cards.LevelGeometry)
                    {
                        offset += NextCardTriangles(cards, dagIndices, clusterIndexStart[cluster],
                            clusterTriangleCount[cluster], groupCards, vertexOrigin);
                    }
                }
            }
            // With card level shapes a group can write more triangles than it reads (a card stand-in grows into its next
            // shape), so each group has room for the next shape of each of its cards.
            var output = new ClusterOutput(offset);
            var groupClusterCount = new NativeArray<int>(groupCount, Allocator.Persistent);
            var groupError = new NativeArray<float>(groupCount, Allocator.Persistent);
            var groupArea = new NativeArray<float>(groupCount, Allocator.Persistent);
            var groupAreaLoss = new NativeArray<float>(groupCount, Allocator.Persistent);
            var groupProgressTriangles = new NativeArray<int>(groupCount, Allocator.Persistent);
            var groupMovedCards = new NativeArray<byte>(groupCount, Allocator.Persistent);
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
                Layout = source.Layout,
                Locked = locked,
                LevelEdges = levelEdges.AsArray(),
                SimplifyMeshBorders = simplifyMeshBorders,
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
                CardLevelGeometry = cards.LevelGeometry,
                CardLevelOfVertex = cards.LevelOfVertex,
                CardLevelStart = cards.LevelTriangleStart,
                CardLevelTriangles = cards.LevelTriangles,
                CardLevelHalves = cards.LevelHalves,
                CardLevelErrors = cards.LevelErrors,
                Output = output,
                GroupClusterCount = groupClusterCount,
                GroupError = groupError,
                MeasureArea = bricks != null,
                GroupArea = groupArea,
                GroupAreaLoss = groupAreaLoss,
                GroupProgressTriangles = groupProgressTriangles,
                GroupMovedCards = groupMovedCards,
                PreserveArea = area != null && area.PreserveArea,
                Blocks = blocks,
                VertexOrigin = vertexOrigin,
                GroupNewVertices = groupNewVertices,
                GroupNewClasses = groupNewClasses
            }.Schedule(groupCount, 1).Complete();
            if (area != null)
            {
                PlaceNewVertices(area, vertexStart, classStart, blocks, groupNewVertices, groupNewClasses, output,
                    groupTriangleOffset, groupClusterCount, weld, source);
            }
            else
            {
                vertexOrigin.Dispose();
            }
            blocks.Dispose();
            groupNewVertices.Dispose();
            groupNewClasses.Dispose();

            var groupVoxelEdge = new NativeArray<float>(groupCount, Allocator.Persistent);
            var groupVoxelCount = new NativeArray<int>(groupCount, Allocator.Persistent);
            // The voxel size that the decision compares with the triangle error (VoxelSizes).
            var groupVoxelSize = new NativeArray<float>(groupCount, Allocator.Persistent);
            if (bricks != null)
            {
                VoxelSizes(groupCount, groupStart, groupMembers, current, clusters, dagIndices, dagMaterials,
                    clusterIndexStart, clusterTriangleCount, groupClusterCount, groupError, groupArea, groupAreaLoss,
                    groupProgressTriangles, groupMovedCards, output, groupTriangleOffset, source, bricks,
                    settings.Simplifier == ClusterSimplifierKind.Quadric, groupVoxelEdge, groupVoxelCount,
                    groupVoxelSize);
            }
            var memberBounds = new List<Vector4>(settings.GroupClusters * 2);
            // The groups of this level that take bricks, by the voxel edge that they refine to: each class shares one set
            // of bricks, so the bricks of a crown fill up instead of each group tiling its own small box into sparse
            // bricks. The key is (edge class, group). Quadric builds voxelize each group alone, as Unreal Nanite
            // ReduceGroup (Stage N reference set, USER 12-03); other builds share the class (group -1).
            var brickClasses = new SortedDictionary<(int, int), LevelBrickClass>();
            bool progress = false;
            for (int group = 0; group < groupCount; group++)
            {
                float childError = 0f;
                memberBounds.Clear();
                var box = new Bounds();
                for (int member = groupStart[group]; member < groupStart[group + 1]; member++)
                {
                    Cluster cluster = clusters[current[groupMembers[member]]];
                    childError = Mathf.Max(childError, cluster.LodError);
                    memberBounds.Add(cluster.LodBounds);
                    if (member == groupStart[group]) box = cluster.Box;
                    else box.Encapsulate(cluster.Box);
                }
                bool simplified = groupClusterCount[group] >= 0;
                // The triangle parent error. With bricks it includes the lost surface area as the lost share times the
                // size of the group (square root of its area): the mean depth of the loss. 1 % of 4 m2 is 2 cm, half
                // of it 1 m, so small area changes of solid parts stay below their geometric error.
                // The quadric simplifier uses the Nanite rule without the area term (USER 12-02, Stage N): it simplifies
                // the mesh border and drops pieces, and the area term then decided most voxel groups (Nanite has none).
                float triangleError = TriangleError(simplified, groupError[group], childError,
                    bricks != null && settings.Simplifier != ClusterSimplifierKind.Quadric, groupArea[group],
                    groupAreaLoss[group]);
                // A group that does not simplify again (a member already passed a level unchanged) takes voxels when they
                // fit, so it cannot stay full triangles up to the root.
                if (!simplified && FailedBefore(clusters, current, groupMembers, groupStart[group], groupStart[group + 1]))
                {
                    triangleError = float.PositiveInfinity;
                }
                // The Nanite voxel rule (VoxelSizes): the group takes voxels when its voxel size is below its triangle
                // error (for a group that did not simplify, the error of its last attempt). A group that moved its cards to their
                // next card level keeps triangles (USER 12-02, bricks last).
                // Measurement tooling (RecordVoxelDecisions): the inputs and the result of each decision, and the share of
                // the group triangles with material slot 0.
                if (bricks != null && RecordVoxelDecisions != null)
                {
                    int groupTriangles = 0, clusterVertexSum = 0, firstMaterial = 0;
                    for (int member = groupStart[group]; member < groupStart[group + 1]; member++)
                    {
                        Cluster cluster = clusters[current[groupMembers[member]]];
                        groupTriangles += cluster.TriangleCount;
                        for (int triangle = cluster.IndexStart / 3; triangle < cluster.IndexStart / 3 + cluster.TriangleCount;
                            triangle++)
                        {
                            if (dagMaterials[triangle] == 0) firstMaterial++;
                        }
                        var unique = new HashSet<int>();
                        for (int index = cluster.IndexStart; index < cluster.IndexStart + cluster.TriangleCount * 3; index++)
                        {
                            unique.Add(dagIndices[index]);
                        }
                        clusterVertexSum += unique.Count;
                    }
                    RecordVoxelDecisions.Add(new[]
                    {
                        level, groupStart[group + 1] - groupStart[group], groupTriangles,
                        GroupVertices(dagIndices, clusters, current, groupMembers, groupStart[group], groupStart[group + 1]),
                        clusterVertexSum, groupArea[group], childError, groupError[group], simplified ? 1f : 0f,
                        triangleError, groupVoxelSize[group], groupVoxelCount[group],
                        groupVoxelSize[group] < triangleError ? 1f : 0f,
                        groupTriangles > 0 ? firstMaterial / (float)groupTriangles : 0f
                    });
                }
                // A group with a triangle of a solid slot keeps triangles (BrickData.SolidSlots).
                bool solidGroup = bricks != null && bricks.SolidSlots != 0u && GroupHasSolidTriangle(clusters, current,
                    groupMembers, groupStart[group], groupStart[group + 1], dagMaterials, bricks.SolidSlots);
                if (bricks != null && !solidGroup && groupVoxelSize[group] < triangleError)
                {
                    var members = new List<int>(groupStart[group + 1] - groupStart[group]);
                    for (int member = groupStart[group]; member < groupStart[group + 1]; member++)
                    {
                        members.Add(current[groupMembers[member]]);
                    }
                    // The voxel edge in grid steps (VoxelEdge makes edges whole steps).
                    int sizeClass = (int)math.round(groupVoxelEdge[group] / bricks.MinimumEdge);
                    var classKey = (sizeClass, settings.Simplifier == ClusterSimplifierKind.Quadric ? group : -1);
                    if (!brickClasses.TryGetValue(classKey, out LevelBrickClass brickClass))
                    {
                        brickClass = new LevelBrickClass { Box = box };
                        brickClasses.Add(classKey, brickClass);
                    }
                    brickClass.Members.AddRange(members);
                    brickClass.Bounds.AddRange(memberBounds);
                    brickClass.Box.Encapsulate(box);
                    brickClass.ChildError = Mathf.Max(brickClass.ChildError, childError);
                    brickClass.Voxels += groupVoxelCount[group];
                    continue;
                }

                // A group that hardly simplifies (most of it locked): its clusters try again in the next level.
                if (!simplified)
                {
                    for (int member = groupStart[group]; member < groupStart[group + 1]; member++)
                    {
                        int index = current[groupMembers[member]];
                        Cluster passed = clusters[index];
                        passed.FailedLevels++;
                        clusters[index] = passed;
                        next.Add(index);
                    }
                    continue;
                }

                progress = true;
                var groupData = new ClusterGroup
                {
                    Level = level,
                    Error = triangleError,
                    Bounds = GroupSphere(memberBounds, settings.Simplifier == ClusterSimplifierKind.Quadric),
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

            // One pending brick group for each class: its voxels refine to the class edge (at or below the triangle size
            // of each of its groups), its error is the largest of its member errors.
            foreach (KeyValuePair<(int, int), LevelBrickClass> entry in brickClasses)
            {
                LevelBrickClass brickClass = entry.Value;
                ClusterVoxelizer.Place(brickClass.Box.min, brickClass.Box.max, bricks.MinimumEdge, out float3 origin,
                    out float edge);
                float targetEdge = entry.Key.Item1 * bricks.MinimumEdge;
                pending.Add(new PendingBrick(brickClass.Members, false, origin, edge, brickClass.ChildError,
                    GroupSphere(brickClass.Bounds, settings.Simplifier == ClusterSimplifierKind.Quadric), brickClass.Box,
                    (int)Mathf.Min(int.MaxValue / 2, brickClass.Voxels), targetEdge));
            }
            groupVoxelSize.Dispose();
            groupVoxelCount.Dispose();
            groupVoxelEdge.Dispose();
            levelEdges.Dispose();
            groupArea.Dispose();
            groupAreaLoss.Dispose();
            groupProgressTriangles.Dispose();
            groupMovedCards.Dispose();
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

        // Preserve Area: moves the new vertices and classes of the level together and gives back the unused room
        // (a group reserves room for its whole open border and often uses less). Renumbers them in the group output.
        // Then gives each new vertex the position of its class and the attributes of the simplifier, so the next levels
        // read them as source vertices. The bricks read the values of the source vertex (VertexValueData).
        private static void PlaceNewVertices(AreaData area, int vertexStart, int classStart, NativeArray<int4> blocks,
            NativeArray<int> groupNewVertices, NativeArray<int> groupNewClasses, in ClusterOutput output,
            NativeArray<int> groupTriangleOffset, NativeArray<int> groupClusterCount, in ClusterWeld weld,
            in SourceData source)
        {
            NativeArray<int> classOf = weld.ClassOf;
            NativeArray<float3> classPositions = weld.Positions.AsArray();
            NativeArray<int> vertexOrigin = area.VertexOrigin;
            NativeArray<int> indices = output.Indices;
            NativeArray<float3> positions = source.Positions;
            NativeArray<float> attributes = source.Attributes;
            int stride = source.Layout.Stride;
            int nextVertex = vertexStart;
            int nextClass = classStart;
            for (int group = 0; group < blocks.Length; group++)
            {
                int4 block = blocks[group];
                int vertices = groupNewVertices[group];
                int classes = groupNewClasses[group];
                if (vertices == 0) continue;

                // The blocks follow in group order, so each move goes to a smaller or equal index.
                int vertexShift = block.x - nextVertex;
                int classShift = block.z - nextClass;
                for (int item = 0; item < classes; item++)
                {
                    classPositions[nextClass + item] = classPositions[block.z + item];
                }
                for (int item = 0; item < vertices; item++)
                {
                    int from = block.x + item;
                    int to = nextVertex + item;
                    // A quadric vertex can keep a class of the source (only its attributes changed).
                    int positionClass = classOf[from];
                    if (positionClass >= block.z && positionClass < block.z + classes) positionClass -= classShift;
                    int origin = vertexOrigin[from];
                    classOf[from] = -1;
                    classOf[to] = positionClass;
                    vertexOrigin[to] = origin;
                    positions[to] = classPositions[positionClass];
                    for (int attribute = 0; attribute < stride && attributes.Length > 0; attribute++)
                    {
                        attributes[to * stride + attribute] = attributes[from * stride + attribute];
                    }
                }
                if (vertexShift > 0)
                {
                    int triangles = 0;
                    for (int cluster = 0; cluster < groupClusterCount[group]; cluster++)
                    {
                        triangles += output.TriangleCount[groupTriangleOffset[group] + cluster];
                    }
                    int start = groupTriangleOffset[group] * 3;
                    for (int index = start; index < start + triangles * 3; index++)
                    {
                        int vertex = indices[index];
                        if (vertex >= block.x && vertex < block.x + vertices) indices[index] = vertex - vertexShift;
                    }
                }
                nextVertex += vertices;
                nextClass += classes;
            }
            area.State[0] = nextVertex;
            area.State[2] = nextClass;
        }

        // True when a cluster of the list passed a level unchanged for the first time (Cluster.FailedLevels 1).
        private static bool HasFirstFailure(List<Cluster> clusters, List<int> list)
        {
            foreach (int cluster in list)
            {
                if (clusters[cluster].FailedLevels == 1) return true;
            }
            return false;
        }

        // True when a material slot is solid (BrickData.SolidSlots: one bit for each slot).
        private static bool IsSolid(uint solidSlots, int material)
        {
            return material >= 0 && material < 32 && (solidSlots >> material & 1u) != 0u;
        }

        // True when a triangle cluster has a triangle of a solid slot.
        private static bool HasSolidTriangle(in Cluster cluster, NativeList<int> dagMaterials, uint solidSlots)
        {
            if (cluster.IsBrick || dagMaterials.Length == 0) return false;

            for (int triangle = cluster.IndexStart / 3; triangle < cluster.IndexStart / 3 + cluster.TriangleCount;
                triangle++)
            {
                if (IsSolid(solidSlots, dagMaterials[triangle])) return true;
            }
            return false;
        }

        // True when a member of a group has a triangle of a solid slot.
        private static bool GroupHasSolidTriangle(List<Cluster> clusters, List<int> current,
            NativeList<int> groupMembers, int start, int end, NativeList<int> dagMaterials, uint solidSlots)
        {
            for (int member = start; member < end; member++)
            {
                if (HasSolidTriangle(clusters[current[groupMembers[member]]], dagMaterials, solidSlots)) return true;
            }
            return false;
        }

        // True when a member of a group already passed a level unchanged (Cluster.FailedLevels).
        private static bool FailedBefore(List<Cluster> clusters, List<int> current, NativeList<int> groupMembers, int start,
            int end)
        {
            for (int member = start; member < end; member++)
            {
                if (clusters[current[groupMembers[member]]].FailedLevels > 0) return true;
            }
            return false;
        }

        // The triangle parent error of a group: its simplification error, at least the child error. A group that did not
        // simplify has the error of its last attempt (as Unreal Nanite, whose simplification always gives an error), so
        // voxels must still beat it; infinity when no attempt gave an error. With bricks it includes the lost surface
        // area as the lost share times the size of the group (square root of its area): the mean depth of the loss.
        private static float TriangleError(bool simplified, float groupError, float childError, bool bricks, float area,
            float areaLoss)
        {
            float error = simplified || groupError > 0f ? Mathf.Max(groupError, childError) : float.PositiveInfinity;
            if (bricks && simplified && area > 0f) error = Mathf.Max(error, areaLoss / Mathf.Sqrt(area));
            return error;
        }

        // The Nanite voxel rule (USER 12-02, UE 5.8 FClusterDAG::ReduceGroup): each group targets 0.75 voxels for each
        // vertex. Its voxel size starts at 0.75 x sqrt(area / target voxels), at least the child error (whole grid steps,
        // VoxelEdge), and grows by VoxelGrowth until its coverage fits the target (VoxelSizeJob, below the triangle
        // error). Groups that moved their cards to the next card level keep triangles (bricks come after the card
        // levels, USER 12-02). Writes the voxel edge (infinity: triangles) and the voxel count of each group.
        // naniteSizes (quadric builds): as UE 5.8 exactly - the target voxels count the vertices of each member cluster
        // (GroupNumVerts: a vertex on a cluster border counts in each cluster), the size starts unrounded and grows by
        // VoxelGrowth while it is below the triangle error, and the decision size is that unrounded size; the bricks use
        // it rounded to the nearest grid step. Else the decision size is the edge (whole grid steps).
        private static void VoxelSizes(int groupCount, NativeList<int> groupStart, NativeList<int> groupMembers,
            List<int> current, List<Cluster> clusters, NativeList<int> dagIndices, NativeList<int> dagMaterials,
            NativeArray<int> clusterIndexStart, NativeArray<int> clusterTriangleCount,
            NativeArray<int> groupClusterCount, NativeArray<float> groupError, NativeArray<float> groupArea,
            NativeArray<float> groupAreaLoss, NativeArray<int> groupProgressTriangles, NativeArray<byte> groupMovedCards,
            in ClusterOutput output, NativeArray<int> groupTriangleOffset, in SourceData source, BrickData bricks,
            bool naniteSizes, NativeArray<float> groupVoxelEdge, NativeArray<int> groupVoxelCount,
            NativeArray<float> groupVoxelSize)
        {
            var members = new NativeList<BrickMember>(groupMembers.Length, Allocator.Persistent);
            var memberStart = new NativeArray<int>(groupCount + 1, Allocator.Persistent);
            var startEdge = new NativeArray<float>(groupCount, Allocator.Persistent);
            var startSize = new NativeArray<float>(groupCount, Allocator.Persistent);
            var targetVoxels = new NativeArray<float>(groupCount, Allocator.Persistent);
            var errorLimit = new NativeArray<float>(groupCount, Allocator.Persistent);
            try
            {
                for (int group = 0; group < groupCount; group++)
                {
                    memberStart[group] = members.Length;
                    float childError = 0f;
                    int triangles = 0;
                    for (int member = groupStart[group]; member < groupStart[group + 1]; member++)
                    {
                        int cluster = groupMembers[member];
                        childError = Mathf.Max(childError, clusters[current[cluster]].LodError);
                        triangles += clusterTriangleCount[cluster];
                        members.Add(new BrickMember { Start = clusterIndexStart[cluster],
                            Count = clusterTriangleCount[cluster] });
                    }
                    bool simplified = groupClusterCount[group] >= 0;
                    errorLimit[group] = FailedBefore(clusters, current, groupMembers, groupStart[group],
                        groupStart[group + 1]) && !simplified ? float.PositiveInfinity :
                        TriangleError(simplified, groupError[group], childError, true, groupArea[group],
                            groupAreaLoss[group]);
                    // Card stand-ins (level 0 of card level shapes) draw their whole parts: the voxel target counts the
                    // vertices of the whole parts (the part triangles against the stand-in triangles).
                    float partShare = groupProgressTriangles[group] / (float)Mathf.Max(1, triangles);
                    int vertices = naniteSizes ?
                        ClusterVertexSum(dagIndices, clusters, current, groupMembers, groupStart[group], groupStart[group + 1]) :
                        GroupVertices(dagIndices, clusters, current, groupMembers, groupStart[group], groupStart[group + 1]);
                    targetVoxels[group] = Mathf.Max(1f, VoxelsPerVertex * vertices * partShare);
                    startEdge[group] = groupMovedCards[group] != 0 ? float.PositiveInfinity :
                        VoxelEdge(groupArea[group], targetVoxels[group], childError, bricks.MinimumEdge);
                    // The unrounded start size (UE: max(0.75 sqrt(area / target voxels), child error)); at least one grid
                    // step, the finest voxel edge of the bricks.
                    startSize[group] = groupMovedCards[group] != 0 || !(groupArea[group] > 0f) ? float.PositiveInfinity :
                        Mathf.Max(VoxelSizeScale * Mathf.Sqrt(groupArea[group] / targetVoxels[group]),
                            Mathf.Max(childError, bricks.MinimumEdge));
                }
                memberStart[groupCount] = members.Length;
                new VoxelSizeJob
                {
                    Members = members.AsArray(),
                    GroupMemberStart = memberStart,
                    Indices = dagIndices.AsArray(),
                    Materials = dagMaterials.AsArray(),
                    Positions = source.Positions,
                    VertexValues = new VertexValueData(bricks.VertexValues, bricks.VertexOrigin, bricks.SourceVertices),
                    Channels = bricks.Channels,
                    MaterialCount = bricks.MaterialCount,
                    StartEdge = startEdge,
                    StartSize = startSize,
                    NaniteSizes = naniteSizes,
                    Size = groupVoxelSize,
                    TargetVoxels = targetVoxels,
                    ErrorLimit = errorLimit,
                    Unit = bricks.MinimumEdge,
                    Scene = bricks.Scene,
                    Rays = bricks.Rays,
                    Edge = groupVoxelEdge,
                    Count = groupVoxelCount
                }.Schedule(groupCount, 1).Complete();
            }
            finally
            {
                errorLimit.Dispose();
                targetVoxels.Dispose();
                startSize.Dispose();
                startEdge.Dispose();
                memberStart.Dispose();
                members.Dispose();
            }
        }

        // The distinct vertices of the clusters of a group (members groupMembers[start] to before end).
        private static int GroupVertices(NativeList<int> dagIndices, List<Cluster> clusters, List<int> current,
            NativeList<int> groupMembers, int start, int end)
        {
            var vertices = new HashSet<int>();
            for (int member = start; member < end; member++)
            {
                Cluster cluster = clusters[current[groupMembers[member]]];
                for (int index = cluster.IndexStart; index < cluster.IndexStart + cluster.TriangleCount * 3; index++)
                {
                    vertices.Add(dagIndices[index]);
                }
            }
            return vertices.Count;
        }

        // The vertex count of the members of a group, each cluster on its own (UE 5.8 GroupNumVerts: a vertex on a
        // cluster border counts once in each cluster).
        private static int ClusterVertexSum(NativeList<int> dagIndices, List<Cluster> clusters, List<int> current,
            NativeList<int> groupMembers, int start, int end)
        {
            int sum = 0;
            var vertices = new HashSet<int>();
            for (int member = start; member < end; member++)
            {
                Cluster cluster = clusters[current[groupMembers[member]]];
                vertices.Clear();
                for (int index = cluster.IndexStart; index < cluster.IndexStart + cluster.TriangleCount * 3; index++)
                {
                    vertices.Add(dagIndices[index]);
                }
                sum += vertices.Count;
            }
            return sum;
        }

        // The start voxel size of a group (the Nanite rule, UE 5.8 ReduceGroup, which does not round to a power of two):
        // VoxelSizeScale x sqrt(area / target voxels), at least the child error and the smallest edge, rounded up to
        // whole grid steps. The voxel size searches grow it by VoxelGrowth (GrowEdge) until the coverage fits.
        private static float VoxelEdge(float area, float targetVoxels, float childError, float minimumEdge)
        {
            if (!(area > 0f)) return float.PositiveInfinity;

            float size = Mathf.Max(VoxelSizeScale * Mathf.Sqrt(area / targetVoxels), Mathf.Max(childError, minimumEdge));
            // Whole grid steps (the voxel grid of a brick stays on the position grid).
            return Mathf.Ceil(size / minimumEdge) * minimumEdge;
        }

        // With card level shapes: joins the groups that hold clusters of one card (a card shape larger than a cluster
        // spans several clusters), so each group holds whole cards and can move them to their next level.
        private static void KeepCardsTogether(in CardData cards, NativeList<int> dagIndices,
            NativeArray<int> clusterIndexStart, NativeArray<int> clusterTriangleCount, NativeList<int> groupMembers,
            NativeList<int> groupStart, NativeArray<int> vertexOrigin)
        {
            int groupCount = groupStart.Length - 1;
            var parent = new int[groupCount];
            for (int group = 0; group < groupCount; group++)
            {
                parent[group] = group;
            }
            var groupOfCard = new Dictionary<int, int>();
            bool joined = false;
            for (int group = 0; group < groupCount; group++)
            {
                for (int member = groupStart[group]; member < groupStart[group + 1]; member++)
                {
                    int cluster = groupMembers[member];
                    for (int triangle = 0; triangle < clusterTriangleCount[cluster]; triangle++)
                    {
                        int card = CardOf(cards.CardOfVertex, vertexOrigin,
                            dagIndices[clusterIndexStart[cluster] + triangle * 3]);
                        if (card < 0) continue;

                        if (!groupOfCard.TryGetValue(card, out int other))
                        {
                            groupOfCard.Add(card, group);
                            continue;
                        }
                        int a = RootGroup(parent, group);
                        int b = RootGroup(parent, other);
                        if (a == b) continue;

                        parent[Math.Max(a, b)] = Math.Min(a, b);
                        joined = true;
                    }
                }
            }
            if (!joined) return;

            // The joined groups in the order of their first group.
            var members = new List<int>[groupCount];
            for (int group = 0; group < groupCount; group++)
            {
                int root = RootGroup(parent, group);
                members[root] ??= new List<int>();
                for (int member = groupStart[group]; member < groupStart[group + 1]; member++)
                {
                    members[root].Add(groupMembers[member]);
                }
            }
            groupMembers.Clear();
            groupStart.Clear();
            for (int group = 0; group < groupCount; group++)
            {
                if (members[group] == null) continue;

                groupStart.Add(groupMembers.Length);
                foreach (int cluster in members[group])
                {
                    groupMembers.Add(cluster);
                }
            }
            groupStart.Add(groupMembers.Length);
        }

        // The most origin steps from a new vertex to a source vertex (one for each level at most).
        private const int MaximumOriginSteps = 64;

        // The source vertex of a vertex, for the card data, which covers the source vertices only: a new vertex of a
        // quadric or Preserve Area level gives its origin (VertexOrigin), which can be a new vertex of a finer level. A
        // simplification joins vertices only along edges, so a new vertex is on the card of its origin. -1 when the chain
        // does not reach a source vertex.
        private static int SourceVertexOf(int vertex, int sourceVertices, NativeArray<int> vertexOrigin)
        {
            for (int step = 0; step < MaximumOriginSteps && vertex >= sourceVertices; step++)
            {
                if (vertex >= vertexOrigin.Length) return -1;

                vertex = vertexOrigin[vertex];
            }
            return vertex >= 0 && vertex < sourceVertices ? vertex : -1;
        }

        // The card of a vertex (cardOfVertex covers the source vertices), or -1.
        private static int CardOf(NativeArray<int> cardOfVertex, NativeArray<int> vertexOrigin, int vertex)
        {
            int source = SourceVertexOf(vertex, cardOfVertex.Length, vertexOrigin);
            return source >= 0 ? cardOfVertex[source] : -1;
        }

        private static int RootGroup(int[] parent, int group)
        {
            while (parent[group] != group)
            {
                parent[group] = parent[parent[group]];
                group = parent[group];
            }
            return group;
        }

        // The triangles of the next level shapes of the cards of a cluster that the group has not counted yet (cards).
        private static int NextCardTriangles(in CardData cards, NativeList<int> dagIndices, int indexStart,
            int triangleCount, HashSet<int> counted, NativeArray<int> vertexOrigin)
        {
            int stride = cards.Levels + 1;
            int triangles = 0;
            for (int triangle = 0; triangle < triangleCount; triangle++)
            {
                int vertex = SourceVertexOf(dagIndices[indexStart + triangle * 3], cards.CardOfVertex.Length,
                    vertexOrigin);
                int card = vertex >= 0 ? cards.CardOfVertex[vertex] : -1;
                if (card < 0 || !counted.Add(card)) continue;

                int level = vertex < cards.LevelOfVertex.Length ? cards.LevelOfVertex[vertex] : -1;
                if (level < 0 || level >= cards.Levels) continue;

                int entry = card * stride + level + 1;
                triangles += (cards.LevelTriangleStart[entry + 1] - cards.LevelTriangleStart[entry]) / 3;
            }
            return triangles;
        }

        // The voxel clusters of one level group as Unreal Nanite voxel clusters (UE 5.8 FClusterDAG::GroupVoxelClusters,
        // USER 12-02): the clusters of one generating group start one group (so clusters of other errors stay apart); in
        // Morton order of their box centres, neighbours (up to VoxelGroupSearch places apart) merge in pairs with the
        // smallest merged box while a group has fewer than VoxelGroupMinimum clusters and the pair has at most
        // VoxelGroupMaximum. Each group then takes sparse parent bricks (BrickJob): the voxel edge starts at the largest
        // member error and edge (as Nanite, whose voxel clusters have no surface area), and grows in 10 % steps until the
        // kept voxels are at most VoxelGroupShare of the member voxels and the kept bricks at most the Nanite brick cap
        // (ceil(member bricks / 256) x 128: each level halves its bricks, BrickJob). The parent
        // bricks become voxel clusters of up to 128 bricks (ClusterRuns). A level with one voxel cluster passes it on (the
        // root, or a cluster that waits for the triangle groups), except a root with rootClusterBricks (RootClusterBricks):
        // it becomes one group whose parent clusters have at most that many bricks. oneGroup: all bricks are one group
        // (a whole level of at most NaniteMaxGroup voxel clusters, as Nanite ReduceMesh).
        private static void GroupBricks(List<int> bricks, List<Cluster> clusters, List<ClusterGroup> groups,
            BrickData brickData, List<int> next, List<PendingBrick> pending, bool ritter, int rootClusterBricks,
            bool oneGroup = false)
        {
            if (bricks.Count == 1 && rootClusterBricks > 0)
            {
                AddBrickGroup(new List<int>(bricks), clusters[bricks[0]].Box, clusters, brickData, pending, ritter,
                    rootClusterBricks);
                return;
            }
            if (oneGroup && bricks.Count >= 2)
            {
                Bounds whole = clusters[bricks[0]].Box;
                foreach (int brick in bricks)
                {
                    whole.Encapsulate(clusters[brick].Box);
                }
                AddBrickGroup(new List<int>(bricks), whole, clusters, brickData, pending, ritter,
                    VgMeshData.MaximumClusterBricks);
                return;
            }
            if (bricks.Count < 2)
            {
                next.AddRange(bricks);
                return;
            }

            Bounds all = clusters[bricks[0]].Box;
            foreach (int brick in bricks)
            {
                all.Encapsulate(clusters[brick].Box);
            }
            // The generating group of each brick (the group whose parent it is).
            var generating = new Dictionary<int, int>(bricks.Count);
            foreach (int brick in bricks)
            {
                generating[brick] = -1;
            }
            for (int group = 0; group < groups.Count; group++)
            {
                for (int child = groups[group].FirstChild; child < groups[group].FirstChild + groups[group].ChildCount;
                    child++)
                {
                    if (generating.ContainsKey(child)) generating[child] = group;
                }
            }

            // Seeds, as Nanite: the bricks of one generating group, in Morton order; a generating group with more than
            // VoxelGroupMaximum bricks splits into equal runs.
            float scale = 1023f / Mathf.Max(Mathf.Max(all.size.x, all.size.y), Mathf.Max(all.size.z, 1e-20f));
            var order = new List<(int Generating, uint Morton, int Cluster)>(bricks.Count);
            foreach (int brick in bricks)
            {
                order.Add((generating[brick], MortonCode(clusters[brick].Box.center, all.min, scale), brick));
            }
            order.Sort((a, b) => a.Generating != b.Generating ? a.Generating.CompareTo(b.Generating) :
                a.Morton != b.Morton ? a.Morton.CompareTo(b.Morton) : a.Cluster.CompareTo(b.Cluster));
            var seeds = new List<(uint Morton, List<int> Members, Bounds Box)>();
            for (int start = 0; start < order.Count;)
            {
                int end = start + 1;
                while (end < order.Count && order[end].Generating == order[start].Generating) end++;
                int runs = (end - start + VoxelGroupMaximum - 1) / VoxelGroupMaximum;
                for (int run = 0; run < runs; run++)
                {
                    int first = start + (end - start) * run / runs;
                    int last = start + (end - start) * (run + 1) / runs;
                    var members = new List<int>(last - first);
                    Bounds box = clusters[order[first].Cluster].Box;
                    for (int index = first; index < last; index++)
                    {
                        members.Add(order[index].Cluster);
                        box.Encapsulate(clusters[order[index].Cluster].Box);
                    }
                    seeds.Add((MortonCode(box.center, all.min, scale), members, box));
                }
                start = end;
            }
            seeds.Sort((a, b) => a.Morton != b.Morton ? a.Morton.CompareTo(b.Morton) : a.Members[0].CompareTo(b.Members[0]));

            var groupMembers = new List<List<int>>(seeds.Count);
            var groupBoxes = new List<Bounds>(seeds.Count);
            foreach ((uint _, List<int> members, Bounds box) in seeds)
            {
                groupMembers.Add(members);
                groupBoxes.Add(box);
            }
            MergeBrickGroups(groupMembers, groupBoxes);

            for (int group = 0; group < groupMembers.Count; group++)
            {
                AddBrickGroup(groupMembers[group], groupBoxes[group], clusters, brickData, pending, ritter,
                    VgMeshData.MaximumClusterBricks);
            }
        }

        // One group of voxel clusters as a pending brick task with parent clusters of at most clusterBricks bricks.
        private static void AddBrickGroup(List<int> members, Bounds box, List<Cluster> clusters, BrickData brickData,
            List<PendingBrick> pending, bool ritter, int clusterBricks)
        {
            var memberBounds = new List<Vector4>(members.Count);
            float childError = 0f;
            float largestEdge = 0f;
            int voxels = 0;
            foreach (int member in members)
            {
                Cluster cluster = clusters[member];
                memberBounds.Add(cluster.LodBounds);
                childError = Mathf.Max(childError, cluster.LodError);
                largestEdge = Mathf.Max(largestEdge, cluster.VoxelEdge);
                voxels += cluster.VoxelCount;
            }
            // As Nanite: a voxel cluster has no surface area (FCluster::Bound counts triangles), so the size starts at the
            // largest child error (ReduceGroup: max(0.75 sqrt(0 / target), child error)) and grows in 10 % steps until
            // the voxels fit (BrickJob).
            int target = Mathf.Max(1, (int)(voxels * VoxelGroupShare));
            float edge = Mathf.Max(Mathf.Ceil(childError / brickData.MinimumEdge - 1e-4f) * brickData.MinimumEdge,
                largestEdge);
            pending.Add(new PendingBrick(members, true, float3.zero, edge, childError, GroupSphere(memberBounds, ritter),
                box, target, edge, voxels, clusterBricks));
        }

        // One group of the triangle and voxel clusters of a whole level (quadric builds), as Unreal Nanite (UE 5.8
        // FClusterDAG::ReduceGroup for a group that is not all triangles): it does not simplify, it voxelizes all its
        // members together. Target voxels 0.75 x (the vertices of each triangle cluster + the member voxels); the size
        // starts at max(0.75 sqrt(triangle area / target voxels), largest child error) and grows in 10 % steps until
        // the kept voxels fit the target and the bricks fit ceil((triangles + member bricks) / 256) x 128 (BrickJob).
        // The members list has the triangle clusters first.
        private static void AddMixedGroup(List<int> triangleClusters, List<int> brickClusters, List<Cluster> clusters,
            NativeList<int> dagIndices, in SourceData source, BrickData brickData, List<PendingBrick> pending)
        {
            var members = new List<int>(triangleClusters.Count + brickClusters.Count);
            members.AddRange(triangleClusters);
            members.AddRange(brickClusters);
            var memberBounds = new List<Vector4>(members.Count);
            Bounds box = clusters[members[0]].Box;
            float childError = 0f;
            float largestEdge = 0f;
            float area = 0f;
            int vertices = 0, voxels = 0, elements = 0;
            var unique = new HashSet<int>();
            foreach (int member in members)
            {
                Cluster cluster = clusters[member];
                memberBounds.Add(cluster.LodBounds);
                box.Encapsulate(cluster.Box);
                childError = Mathf.Max(childError, cluster.LodError);
                if (cluster.IsBrick)
                {
                    largestEdge = Mathf.Max(largestEdge, cluster.VoxelEdge);
                    voxels += cluster.VoxelCount;
                    elements += cluster.BrickCount;
                    continue;
                }
                unique.Clear();
                for (int corner = cluster.IndexStart; corner < cluster.IndexStart + cluster.TriangleCount * 3; corner += 3)
                {
                    float3 a = source.Positions[dagIndices[corner]];
                    float3 b = source.Positions[dagIndices[corner + 1]];
                    float3 c = source.Positions[dagIndices[corner + 2]];
                    area += 0.5f * math.length(math.cross(b - a, c - a));
                    unique.Add(dagIndices[corner]);
                    unique.Add(dagIndices[corner + 1]);
                    unique.Add(dagIndices[corner + 2]);
                }
                vertices += unique.Count;
                elements += cluster.TriangleCount;
            }
            int target = Math.Max(1, (vertices + voxels) * 3 / 4);
            float size = Mathf.Max(VoxelSizeScale * Mathf.Sqrt(area / target), childError);
            float edge = Mathf.Max(Mathf.Ceil(size / brickData.MinimumEdge - 1e-4f) * brickData.MinimumEdge,
                Mathf.Max(largestEdge, brickData.MinimumEdge));
            const int clusterBricks = VgMeshData.MaximumClusterBricks;
            int brickCap = (elements + 2 * clusterBricks - 1) / (2 * clusterBricks) * clusterBricks;
            pending.Add(new PendingBrick(members, false, float3.zero, edge, childError, GroupSphere(memberBounds, true),
                box, target, edge, voxels, clusterBricks, triangleClusters.Count, brickCap));
        }

        // Merges the groups of GroupBricks (in Morton order) in passes: each group finds the neighbour with the smallest
        // merged box (half diagonal) among the pairs that may merge, and mutual pairs merge, until no pair may merge.
        private static void MergeBrickGroups(List<List<int>> members, List<Bounds> boxes)
        {
            var merge = new int[members.Count];
            while (members.Count > 1)
            {
                bool possible = false;
                for (int index = 0; index < members.Count; index++)
                {
                    float least = float.MaxValue;
                    merge[index] = -1;
                    int last = Mathf.Min(index + VoxelGroupSearch, members.Count - 1);
                    for (int neighbour = Mathf.Max(index - VoxelGroupSearch, 0); neighbour <= last; neighbour++)
                    {
                        if (neighbour == index) continue;

                        int count = members[index].Count + members[neighbour].Count;
                        bool tooSmall = members[index].Count < VoxelGroupMinimum ||
                            members[neighbour].Count < VoxelGroupMinimum;
                        if (!tooSmall || count > VoxelGroupMaximum) continue;

                        Bounds merged = boxes[index];
                        merged.Encapsulate(boxes[neighbour]);
                        float cost = merged.extents.magnitude;
                        if (cost < least)
                        {
                            least = cost;
                            merge[index] = neighbour;
                            possible = true;
                        }
                    }
                }
                if (!possible) return;

                var nextMembers = new List<List<int>>(members.Count);
                var nextBoxes = new List<Bounds>(members.Count);
                for (int index = 0; index < members.Count; index++)
                {
                    int other = merge[index];
                    bool mutual = other >= 0 && merge[other] == index;
                    if (mutual && other < index) continue;

                    if (mutual)
                    {
                        members[index].AddRange(members[other]);
                        Bounds box = boxes[index];
                        box.Encapsulate(boxes[other]);
                        boxes[index] = box;
                    }
                    nextMembers.Add(members[index]);
                    nextBoxes.Add(boxes[index]);
                }
                members.Clear();
                members.AddRange(nextMembers);
                boxes.Clear();
                boxes.AddRange(nextBoxes);
            }
        }

        // The 3D Morton code of a point in a box (10 bits on each axis; scale = 1023 / the largest box side).
        private static uint MortonCode(Vector3 point, Vector3 min, float scale)
        {
            Vector3 local = (point - min) * scale;
            return Morton((uint)Mathf.Max(local.x, 0f)) | Morton((uint)Mathf.Max(local.y, 0f)) << 1 |
                Morton((uint)Mathf.Max(local.z, 0f)) << 2;
        }

        // The bits of a 10-bit value spread to every third bit.
        private static uint Morton(uint value)
        {
            value = Math.Min(value, 1023u);
            value = (value | value << 16) & 0x030000FFu;
            value = (value | value << 8) & 0x0300F00Fu;
            value = (value | value << 4) & 0x030C30C3u;
            value = (value | value << 2) & 0x09249249u;
            return value;
        }

        // Voxelizes the pending groups in parallel and adds their bricks in order: the bricks of a group are the parent
        // clusters of the group. A group without area (degenerate triangles) gets no brick: its members go to the next
        // level.
        private static bool AddBricks(List<PendingBrick> pending, int level, in SourceData source, BrickData bricks,
            NativeList<int> dagIndices, NativeList<int> dagMaterials, List<Cluster> clusters, List<ClusterGroup> groups,
            List<int> next)
        {
            int channels = bricks.Channels;
            var tasks = new NativeArray<BrickTask>(pending.Count, Allocator.Persistent);
            var members = new NativeList<BrickMember>(pending.Count * 8, Allocator.Persistent);
            var taskExtras = new NativeList<float4>(64, Allocator.Persistent);
            var removed = new NativeQueue<RemovedVoxel>(Allocator.Persistent);
            int capacity = 0;
            for (int index = 0; index < pending.Count; index++)
            {
                PendingBrick brick = pending[index];
                // A task of triangles writes at most its budget of voxels, or one brick of the coarsest placement; a task
                // of bricks at most the voxels of its members.
                // A mixed task: up to its budget, or (when no step fits) up to the member voxels and its triangle voxels.
                int voxels = brick.FromBricks ? brick.MemberVoxels : Math.Max(VgMeshData.BrickVoxels, brick.Budget);
                if (brick.Mixed) voxels = Math.Max(voxels, brick.MemberVoxels + brick.Budget);
                int memberStart = members.Length;
                int extraStart = taskExtras.Length;
                if (brick.FromBricks || brick.Mixed)
                {
                    foreach (int member in brick.Members)
                    {
                        if (!bricks.ClusterExtras.TryGetValue(member, out int2 range)) continue;

                        for (int extra = range.x; extra < range.x + range.y; extra++)
                        {
                            taskExtras.Add(bricks.ExtraCenters[extra]);
                        }
                    }
                    // Each removed voxel can come back as a candidate.
                    voxels += taskExtras.Length - extraStart;
                }
                for (int position = 0; position < brick.Members.Count; position++)
                {
                    Cluster cluster = clusters[brick.Members[position]];
                    if (!brick.FromBricks && (!brick.Mixed || position < brick.TriangleMembers))
                    {
                        members.Add(new BrickMember { Start = cluster.IndexStart, Count = cluster.TriangleCount });
                        continue;
                    }
                    // A voxel cluster: one member for each of its bricks.
                    for (int part = cluster.BrickStart; part < cluster.BrickStart + cluster.BrickCount; part++)
                    {
                        ClusterBrick value = bricks.Bricks[part];
                        members.Add(new BrickMember { Start = value.VoxelStart, Count = value.VoxelCount,
                            Origin = value.Origin, Edge = cluster.VoxelEdge });
                    }
                }
                tasks[index] = new BrickTask
                {
                    MemberStart = memberStart,
                    MemberCount = members.Length - memberStart,
                    FromBricks = brick.FromBricks,
                    Origin = brick.Origin,
                    Edge = brick.Edge,
                    BoxMin = brick.Box.min,
                    BoxMax = brick.Box.max,
                    Budget = brick.Budget,
                    TargetEdge = brick.TargetEdge,
                    ClusterBricks = brick.ClusterBricks,
                    TriangleMembers = brick.TriangleMembers,
                    BrickCap = brick.BrickCap,
                    OutputStart = capacity,
                    OutputCapacity = voxels,
                    ExtraStart = extraStart,
                    ExtraCount = taskExtras.Length - extraStart
                };
                capacity += voxels;
            }
            var outVoxels = new NativeArray<BrickVoxel>(capacity, Allocator.Persistent, NativeArrayOptions.UninitializedMemory);
            var outValues = new NativeArray<float4>(capacity * math.max(1, channels), Allocator.Persistent,
                NativeArrayOptions.UninitializedMemory);
            var outBricks = new NativeArray<BrickHeader>(capacity, Allocator.Persistent,
                NativeArrayOptions.UninitializedMemory);
            var outBrickCount = new NativeArray<int>(pending.Count, Allocator.Persistent);
            var outMissed = new NativeArray<byte>(pending.Count, Allocator.Persistent);
            var roundTasks = new NativeList<int>(pending.Count, Allocator.Persistent);
            var misses = new NativeQueue<RayKey>(Allocator.Persistent);
            bool progress = false;
            try
            {
                // The ray samples of this level: the tasks run, the samples they missed are traced in parallel, and the
                // tasks that missed run again (RayCache). Each sample has its direct value, so the bricks are the same.
                // The tasks go in groups, because the samples of a whole level of a very large mesh need many gigabytes.
                // Large tasks first: a group waits for its slowest task, so tasks of a similar size go together.
                int[] order = Enumerable.Range(0, pending.Count).OrderByDescending(index => tasks[index].OutputCapacity)
                    .ToArray();
                for (int first = 0, end; first < pending.Count; first = end)
                {
                    end = BrickGroupEnd(tasks, order, first, out int groupVoxels);
                    roundTasks.Clear();
                    for (int position = first; position < end; position++)
                    {
                        roundTasks.Add(order[position]);
                    }
                    bricks.ClearSamples();
                    for (int round = 0; roundTasks.Length > 0; round++)
                    {
                        Cancellation.ThrowIfCancellationRequested();
                        if (round >= MaximumBrickRounds)
                        {
                            throw new InvalidOperationException("The brick tasks still miss ray samples after " +
                                MaximumBrickRounds + " rounds.");
                        }
                        Phase(round == 0 ? $"level {level + 1}: bricks ({first} of {pending.Count} tasks)" :
                            $"level {level + 1}: bricks, round {round + 1} ({roundTasks.Length} tasks)");
                        misses.Clear();
                        RunBrickRound(tasks, members, dagIndices, dagMaterials, source, bricks, channels, taskExtras,
                            removed, outVoxels, outValues, outBricks, outBrickCount, outMissed, roundTasks, misses);
                        if (misses.Count == 0) break;

                        Phase($"level {level + 1}: ray samples ({misses.Count} queries)");
                        TraceMissedSamples(bricks, misses);
                        // The tasks that missed run again, in the same order.
                        roundTasks.Clear();
                        for (int position = first; position < end; position++)
                        {
                            int index = order[position];
                            if (outMissed[index] == 0) continue;

                            outMissed[index] = 0;
                            roundTasks.Add(index);
                        }
                    }
                    Phase($"level {level + 1}: bricks end ({bricks.RaySamples.Count()} samples, {groupVoxels} voxels)");
                }
                bricks.ClearSamples();

                for (int index = 0; index < pending.Count; index++)
                {
                    if (outBrickCount[index] < 0)
                    {
                        throw new InvalidOperationException("The kept voxels of a brick task are more than its output " +
                            "capacity.");
                    }
                }
                // The removed voxels of each task, in a fixed order.
                var removedByTask = new List<float4>[pending.Count];
                while (removed.TryDequeue(out RemovedVoxel voxel))
                {
                    (removedByTask[voxel.Task] ??= new List<float4>()).Add(new float4(voxel.Centre, voxel.Edge));
                }
                foreach (List<float4> list in removedByTask)
                {
                    list?.Sort((a, b) => a.z != b.z ? a.z.CompareTo(b.z) : a.y != b.y ? a.y.CompareTo(b.y) :
                        a.x != b.x ? a.x.CompareTo(b.x) : a.w.CompareTo(b.w));
                }

                for (int index = 0; index < pending.Count; index++)
                {
                    PendingBrick brick = pending[index];
                    BrickTask task = tasks[index];
                    int brickCount = outBrickCount[index];
                    if (brickCount == 0)
                    {
                        next.AddRange(brick.Members);
                        continue;
                    }

                    progress = true;
                    // All bricks of a group have the same voxel edge: the group error.
                    float error = Mathf.Max(outBricks[task.OutputStart].Edge, brick.ChildError);
                    int groupIndex = groups.Count;
                    foreach (int member in brick.Members)
                    {
                        Cluster cluster = clusters[member];
                        cluster.Group = groupIndex;
                        cluster.ParentError = error;
                        cluster.ParentBounds = brick.Bounds;
                        clusters[member] = cluster;
                    }
                    int firstChild = clusters.Count;
                    foreach (List<int> run in ClusterRuns(outBricks, task.OutputStart, brickCount, task.ClusterBricks))
                    {
                        AddVoxelCluster(run, outBricks, outVoxels, outValues, task.OutputStart, channels, bricks,
                            brick.Bounds, error, level + 1, clusters, next);
                    }
                    if (removedByTask[index] != null)
                    {
                        bricks.ClusterExtras[firstChild] = new int2(bricks.ExtraCenters.Length, removedByTask[index].Count);
                        foreach (float4 centre in removedByTask[index])
                        {
                            bricks.ExtraCenters.Add(centre);
                        }
                    }
                    groups.Add(new ClusterGroup
                    {
                        Level = level,
                        Error = error,
                        Bounds = brick.Bounds,
                        ClusterCount = brick.Members.Count,
                        FirstChild = firstChild,
                        ChildCount = clusters.Count - firstChild
                    });
                }
            }
            finally
            {
                tasks.Dispose();
                taskExtras.Dispose();
                removed.Dispose();
                members.Dispose();
                outVoxels.Dispose();
                outValues.Dispose();
                outBricks.Dispose();
                outBrickCount.Dispose();
                outMissed.Dispose();
                roundTasks.Dispose();
                misses.Dispose();
            }
            return progress;
        }

        // At most this many rounds of brick tasks in one level (each round traces the samples that the last one missed).
        private const int MaximumBrickRounds = 64;

        // The brick tasks whose ray samples are in memory at the same time: at most this many tasks (enough for all
        // threads), and fewer when they write many voxels, because the samples follow the voxels.
        private const int MaximumGroupTasks = 32;
        private const int MaximumGroupVoxels = 1 << 18;

        // The end of the group of brick tasks that starts at a task (at least one task), and the voxels it can write.
        private static int BrickGroupEnd(NativeArray<BrickTask> tasks, int[] order, int first, out int voxels)
        {
            voxels = tasks[order[first]].OutputCapacity;
            int end = first + 1;
            while (end < tasks.Length && end - first < MaximumGroupTasks &&
                voxels + tasks[order[end]].OutputCapacity <= MaximumGroupVoxels)
            {
                voxels += tasks[order[end]].OutputCapacity;
                end++;
            }
            return end;
        }

        private static void RunBrickRound(NativeArray<BrickTask> tasks, NativeList<BrickMember> members,
            NativeList<int> dagIndices, NativeList<int> dagMaterials, in SourceData source, BrickData bricks,
            int channels, NativeList<float4> taskExtras, NativeQueue<RemovedVoxel> removed,
            NativeArray<BrickVoxel> outVoxels, NativeArray<float4> outValues, NativeArray<BrickHeader> outBricks,
            NativeArray<int> outBrickCount, NativeArray<byte> outMissed, NativeList<int> roundTasks,
            NativeQueue<RayKey> misses)
        {
            new BrickJob
            {
                Tasks = tasks,
                Members = members.AsArray(),
                Indices = dagIndices.AsArray(),
                Materials = dagMaterials.AsArray(),
                Positions = source.Positions,
                VertexValues = new VertexValueData(bricks.VertexValues, bricks.VertexOrigin, bricks.SourceVertices),
                Voxels = bricks.Voxels.AsArray(),
                VoxelValues = bricks.VoxelValues.AsArray(),
                Channels = channels,
                MaterialCount = bricks.MaterialCount,
                MinimumEdge = bricks.MinimumEdge,
                Scene = bricks.Scene,
                Rays = bricks.Rays,
                Extras = taskExtras.AsArray(),
                SourceIndices = source.Indices,
                SourceMaterials = source.Materials,
                OutRemoved = removed.AsParallelWriter(),
                OutVoxels = outVoxels,
                OutValues = outValues,
                OutBricks = outBricks,
                OutBrickCount = outBrickCount,
                Cache = new RayCache
                {
                    Enabled = true,
                    Samples = bricks.RaySamples,
                    Misses = misses.AsParallelWriter()
                },
                RoundTasks = roundTasks.AsArray(),
                OutMissed = outMissed
            }.Schedule(roundTasks.Length, 1).Complete();
        }

        // The most queued queries that one pass of TraceMissedSamples takes.
        private const int MaximumPassQueries = 1 << 20;

        // Traces the queued samples (each once) in parallel and adds them to the cache. The queue goes in passes, so the
        // copies of the queries stay small. The bookkeeping runs in Burst jobs: on the main thread, sorting out the
        // repeats and adding millions of samples cost more than the rays.
        private static void TraceMissedSamples(BrickData bricks, NativeQueue<RayKey> misses)
        {
            int passQueries = Math.Min(misses.Count, MaximumPassQueries);
            var queued = new NativeList<RayKey>(passQueries, Allocator.Persistent);
            var keys = new NativeList<RayKey>(passQueries, Allocator.Persistent);
            var seen = new NativeParallelHashSet<RayKey>(passQueries, Allocator.Persistent);
            try
            {
                while (!misses.IsEmpty())
                {
                    new TakeQueriesJob { Misses = misses, Count = passQueries, Queued = queued }.Run();
                    keys.Clear();
                    seen.Clear();
                    // Each query once, and only queries that the cache does not have. The order of the keys does not
                    // matter: each sample is stored under its key.
                    new UniqueMissesJob
                    {
                        Queued = queued.AsArray(),
                        Samples = bricks.RaySamples,
                        Seen = seen.AsParallelWriter(),
                        Keys = keys.AsParallelWriter()
                    }.Schedule(queued.Length, 256).Complete();
                    AddTracedSamples(bricks, keys.AsArray());
                }
            }
            finally
            {
                seen.Dispose();
                keys.Dispose();
                queued.Dispose();
            }
        }

        private static void AddTracedSamples(BrickData bricks, NativeArray<RayKey> keys)
        {
            var samples = new NativeArray<ClusterVoxelSample>(keys.Length, Allocator.Persistent);
            try
            {
                new RaySampleJob
                {
                    Keys = keys,
                    Scene = bricks.Scene,
                    Rays = bricks.Rays,
                    Samples = samples
                }.Schedule(keys.Length, 16).Complete();
                int needed = bricks.RaySamples.Count() + keys.Length;
                // Geometric growth: each growth rehashes every sample.
                if (bricks.RaySamples.Capacity < needed)
                {
                    bricks.RaySamples.Capacity = Math.Max(needed, bricks.RaySamples.Capacity / 2 * 3);
                }
                new AddSamplesJob
                {
                    Keys = keys,
                    Samples = samples,
                    Cache = bricks.RaySamples.AsParallelWriter()
                }.Schedule(keys.Length, 256).Complete();
            }
            finally
            {
                samples.Dispose();
            }
        }

        // Moves up to Count queries from the queue to the list.
        [BurstCompile(CompileSynchronously = true)]
        private struct TakeQueriesJob : IJob
        {
            public NativeQueue<RayKey> Misses;
            public int Count;
            public NativeList<RayKey> Queued;

            public void Execute()
            {
                Queued.Clear();
                while (Queued.Length < Count && Misses.TryDequeue(out RayKey key))
                {
                    Queued.AddNoResize(key);
                }
            }
        }

        // The queued queries, each once, without the ones that the cache has.
        [BurstCompile(CompileSynchronously = true)]
        private struct UniqueMissesJob : IJobParallelFor
        {
            [ReadOnly] public NativeArray<RayKey> Queued;
            [ReadOnly] public NativeParallelHashMap<RayKey, ClusterVoxelSample> Samples;
            public NativeParallelHashSet<RayKey>.ParallelWriter Seen;
            public NativeList<RayKey>.ParallelWriter Keys;

            public void Execute(int index)
            {
                RayKey key = Queued[index];
                if (!Samples.ContainsKey(key) && Seen.Add(key)) Keys.AddNoResize(key);
            }
        }

        [BurstCompile(CompileSynchronously = true)]
        private struct AddSamplesJob : IJobParallelFor
        {
            [ReadOnly] public NativeArray<RayKey> Keys;
            [ReadOnly] public NativeArray<ClusterVoxelSample> Samples;
            public NativeParallelHashMap<RayKey, ClusterVoxelSample>.ParallelWriter Cache;

            public void Execute(int index)
            {
                Cache.TryAdd(Keys[index], Samples[index]);
            }
        }

        // The direct value of each queued ray query (RayCache.Trace).
        [BurstCompile(CompileSynchronously = true)]
        private struct RaySampleJob : IJobParallelFor
        {
            [ReadOnly] public NativeArray<RayKey> Keys;
            public ClusterRayScene Scene;
            public ClusterCoverageRays Rays;
            public NativeArray<ClusterVoxelSample> Samples;

            public void Execute(int index)
            {
                var items = new NativeList<int>(64, Allocator.Temp);
                Samples[index] = RayCache.Trace(Scene, Rays, Keys[index], ref items);
                items.Dispose();
            }
        }

        // The bricks that one task wrote (slots first to first + count) as voxel clusters, as Nanite splits a voxelized
        // group into clusters of up to 128 bricks: in Morton order of the brick corners, runs of at most
        // clusterBricks (VgMeshData.MaximumClusterBricks or less) bricks whose corners lie within VgMeshData.MaximumBrickOffset voxels on each
        // axis. A run that breaks a limit splits into equal runs.
        private static List<List<int>> ClusterRuns(NativeArray<BrickHeader> headers, int first, int count,
            int clusterBricks)
        {
            float3 low = headers[first].Origin;
            for (int slot = first; slot < first + count; slot++)
            {
                low = math.min(low, headers[slot].Origin);
            }
            float size = headers[first].Edge;
            var tiles = new int3[count];
            var order = new List<(ulong Morton, int Slot)>(count);
            for (int slot = 0; slot < count; slot++)
            {
                tiles[slot] = (int3)math.round((headers[first + slot].Origin - low) / size);
                order.Add((Morton64(tiles[slot]), slot));
            }
            order.Sort((a, b) => a.Morton != b.Morton ? a.Morton.CompareTo(b.Morton) : a.Slot.CompareTo(b.Slot));
            var runs = new List<List<int>>();
            var all = new List<int>(count);
            foreach ((ulong _, int slot) in order)
            {
                all.Add(slot);
            }
            SplitRun(all, tiles, runs, clusterBricks);
            foreach (List<int> run in runs)
            {
                for (int index = 0; index < run.Count; index++)
                {
                    run[index] += first;
                }
            }
            return runs;
        }

        private static void SplitRun(List<int> run, int3[] tiles, List<List<int>> runs, int clusterBricks)
        {
            int3 low = tiles[run[0]];
            int3 high = low;
            foreach (int slot in run)
            {
                low = math.min(low, tiles[slot]);
                high = math.max(high, tiles[slot]);
            }
            if (run.Count <= clusterBricks && math.all(high - low <= VgMeshData.MaximumBrickOffset))
            {
                runs.Add(run);
                return;
            }
            int parts = Math.Max(2, (run.Count + clusterBricks - 1) / clusterBricks);
            for (int part = 0; part < parts; part++)
            {
                int start = run.Count * part / parts;
                int end = run.Count * (part + 1) / parts;
                SplitRun(run.GetRange(start, end - start), tiles, runs, clusterBricks);
            }
        }

        // Adds one voxel cluster of the bricks of a run (output slots): its bricks and voxels go to the brick data, its
        // corner is the smallest brick corner, its box the box of the occupied voxels.
        private static void AddVoxelCluster(List<int> run, NativeArray<BrickHeader> headers,
            NativeArray<BrickVoxel> outVoxels, NativeArray<float4> outValues, int outputStart, int channels,
            BrickData bricks, Vector4 lodBounds, float error, int level, List<Cluster> clusters, List<int> next)
        {
            const int Size = VgMeshData.BrickSize;
            int voxelStart = bricks.Voxels.Length;
            int brickStart = bricks.Bricks.Count;
            float3 corner = headers[run[0]].Origin;
            var box = new Bounds();
            foreach (int slot in run)
            {
                BrickHeader header = headers[slot];
                corner = math.min(corner, header.Origin);
                int3 low = Size;
                int3 high = -1;
                bricks.Bricks.Add(new ClusterBrick
                {
                    Origin = header.Origin,
                    VoxelStart = bricks.Voxels.Length,
                    VoxelCount = header.VoxelCount
                });
                for (int voxel = 0; voxel < header.VoxelCount; voxel++)
                {
                    BrickVoxel value = outVoxels[outputStart + header.VoxelStart + voxel];
                    bricks.Voxels.Add(value);
                    var cell = new int3(value.Index % Size, value.Index / Size % Size, value.Index / (Size * Size));
                    low = math.min(low, cell);
                    high = math.max(high, cell);
                }
                int valueStart = (outputStart + header.VoxelStart) * channels;
                for (int value = 0; value < header.VoxelCount * channels; value++)
                {
                    bricks.VoxelValues.Add(outValues[valueStart + value]);
                }
                var brickBox = new Bounds();
                brickBox.SetMinMax(header.Origin + (float3)low * header.Edge, header.Origin + (float3)(high + 1) *
                    header.Edge);
                if (slot == run[0]) box = brickBox;
                else box.Encapsulate(brickBox);
            }
            next.Add(clusters.Count);
            clusters.Add(new Cluster
            {
                IndexStart = 0,
                TriangleCount = 0,
                Bounds = new Vector4(box.center.x, box.center.y, box.center.z, box.extents.magnitude),
                Box = box,
                LodBounds = lodBounds,
                LodError = error,
                Level = level,
                Group = -1,
                VoxelStart = voxelStart,
                VoxelCount = bricks.Voxels.Length - voxelStart,
                BrickStart = brickStart,
                BrickCount = run.Count,
                VoxelOrigin = corner,
                VoxelEdge = headers[run[0]].Edge
            });
        }

        // The 3D Morton code of a tile (21 bits on each axis).
        private static ulong Morton64(int3 tile)
        {
            return Spread21((uint)math.clamp(tile.x, 0, (1 << 21) - 1)) |
                Spread21((uint)math.clamp(tile.y, 0, (1 << 21) - 1)) << 1 |
                Spread21((uint)math.clamp(tile.z, 0, (1 << 21) - 1)) << 2;
        }

        private static ulong Spread21(uint value)
        {
            ulong bits = value & 0x1FFFFFu;
            bits = (bits | bits << 32) & 0x1F00000000FFFFul;
            bits = (bits | bits << 16) & 0x1F0000FF0000FFul;
            bits = (bits | bits << 8) & 0x100F00F00F00F00Ful;
            bits = (bits | bits << 4) & 0x10C30C30C30C30C3ul;
            bits = (bits | bits << 2) & 0x1249249249249249ul;
            return bits;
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

        // A group sphere: Ritter's sphere of the member spheres (UE 5.8 FSphere3f from spheres, FClusterDAG::ReduceGroup)
        // for quadric builds, else the box-centre sphere (EnclosingSphere). Both hold all member spheres.
        private static Vector4 GroupSphere(List<Vector4> spheres, bool ritter)
        {
            return ritter ? RitterSphere(spheres) : EnclosingSphere(spheres);
        }

        // Ritter's bounding sphere of spheres (the published method, as UE FSphere3f from spheres): start with the two
        // member spheres that reach farthest apart on the axis with the largest such spread, then grow to each member
        // in turn. The radius is then set to just hold all members (with the margin of EnclosingSphere), so the
        // containment is exact under float rounding.
        private static Vector4 RitterSphere(List<Vector4> spheres)
        {
            int count = spheres.Count;
            var minimum = new int[3];
            var maximum = new int[3];
            for (int index = 0; index < count; index++)
            {
                for (int axis = 0; axis < 3; axis++)
                {
                    if (spheres[index][axis] - spheres[index].w < spheres[minimum[axis]][axis] - spheres[minimum[axis]].w)
                    {
                        minimum[axis] = index;
                    }
                    if (spheres[index][axis] + spheres[index].w > spheres[maximum[axis]][axis] + spheres[maximum[axis]].w)
                    {
                        maximum[axis] = index;
                    }
                }
            }
            int widest = 0;
            float widestSpread = -1f;
            for (int axis = 0; axis < 3; axis++)
            {
                Vector4 low = spheres[minimum[axis]];
                Vector4 high = spheres[maximum[axis]];
                float spread = Vector3.Distance(high, low) + low.w + high.w;
                if (spread > widestSpread)
                {
                    widestSpread = spread;
                    widest = axis;
                }
            }
            Vector4 sphere = MergeSpheres(spheres[minimum[widest]], spheres[maximum[widest]]);
            foreach (Vector4 member in spheres)
            {
                sphere = MergeSpheres(sphere, member);
            }
            float radius = 0f;
            foreach (Vector4 member in spheres)
            {
                radius = Mathf.Max(radius, Vector3.Distance(member, sphere) + member.w);
            }
            return new Vector4(sphere.x, sphere.y, sphere.z, radius * 1.0001f + 1e-6f);
        }

        // The smallest sphere that holds two spheres (one of them when it holds the other).
        private static Vector4 MergeSpheres(Vector4 a, Vector4 b)
        {
            Vector3 toB = (Vector3)b - (Vector3)a;
            float distance = toB.magnitude;
            if (distance + b.w <= a.w) return a;
            if (distance + a.w <= b.w) return b;

            float radius = 0.5f * (distance + a.w + b.w);
            Vector3 center = (Vector3)a + (distance > 1e-12f ? toB * ((radius - a.w) / distance) : Vector3.zero);
            return new Vector4(center.x, center.y, center.z, radius);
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
        // Native copies of the source arrays. The simplifier attributes of each vertex (Layout: the normal, the color and
        // the UV channels that exist) are one array; without any it is empty.
        private sealed class SourceData : IDisposable
        {
            public NativeArray<float3> Positions;
            public NativeArray<float> Attributes;
            public readonly ClusterAttributeLayout Layout;
            public readonly NativeArray<int> Indices;
            public readonly NativeArray<int> Materials;
            public readonly bool HasMaterials;

            public SourceData(Vector3[] positions, Vector3[] normals, Vector4[] colors, Vector2[][] uvs, int[] indices,
                int[] materials)
            {
                Positions = new NativeArray<float3>(positions.Length, Allocator.Persistent);
                Positions.Reinterpret<Vector3>().CopyFrom(positions);
                var layout = ClusterAttributeLayout.None;
                if (normals != null)
                {
                    layout.Normal = layout.Stride;
                    layout.Stride += 3;
                }
                if (colors != null)
                {
                    layout.Color = layout.Stride;
                    layout.Stride += 4;
                }
                int uvCount = 0;
                while (uvs != null && uvCount < uvs.Length && uvs[uvCount] != null) uvCount++;
                if (uvCount > 0)
                {
                    layout.FirstUv = layout.Stride;
                    layout.UvCount = uvCount;
                    layout.Stride += 2 * uvCount;
                }
                Layout = layout;
                Attributes = new NativeArray<float>(positions.Length * layout.Stride, Allocator.Persistent);
                for (int vertex = 0; vertex < positions.Length && layout.Stride > 0; vertex++)
                {
                    int start = vertex * layout.Stride;
                    if (layout.Normal >= 0)
                    {
                        Attributes[start + layout.Normal] = normals[vertex].x;
                        Attributes[start + layout.Normal + 1] = normals[vertex].y;
                        Attributes[start + layout.Normal + 2] = normals[vertex].z;
                    }
                    if (layout.Color >= 0)
                    {
                        Vector4 color = colors[vertex];
                        Attributes[start + layout.Color] = color.x;
                        Attributes[start + layout.Color + 1] = color.y;
                        Attributes[start + layout.Color + 2] = color.z;
                        Attributes[start + layout.Color + 3] = color.w;
                    }
                    for (int channel = 0; channel < uvCount; channel++)
                    {
                        Attributes[start + layout.FirstUv + 2 * channel] = uvs[channel][vertex].x;
                        Attributes[start + layout.FirstUv + 2 * channel + 1] = uvs[channel][vertex].y;
                    }
                }
                Indices = new NativeArray<int>(indices, Allocator.Persistent);
                HasMaterials = materials != null;
                Materials = HasMaterials ? new NativeArray<int>(materials, Allocator.Persistent) :
                    new NativeArray<int>(indices.Length / 3, Allocator.Persistent);
            }

            // Makes room for the new vertices of a level (quadric and Preserve Area builds) after the vertices so far. Each
            // level asks for the room that its groups can use: room for the whole build at the start is several times the
            // memory of the source.
            public void Reserve(int vertexCount)
            {
                if (vertexCount <= Positions.Length) return;

                Grow(ref Positions, vertexCount);
                Grow(ref Attributes, vertexCount * Layout.Stride);
            }

            private static void Grow<T>(ref NativeArray<T> array, int length) where T : struct
            {
                if (length <= array.Length) return;

                var grown = new NativeArray<T>(length, Allocator.Persistent);
                NativeArray<T>.Copy(array, grown, array.Length);
                array.Dispose();
                array = grown;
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
            // The card level shapes (ClusterCards.LevelTriangles); empty arrays when the cards have none.
            public readonly bool LevelGeometry;
            public readonly NativeArray<int> LevelOfVertex;
            public readonly NativeArray<int> LevelTriangleStart;
            public readonly NativeArray<int> LevelTriangles;
            public readonly NativeArray<byte> LevelHalves;
            public readonly NativeArray<float> LevelErrors;

            public CardData(ClusterCards cards)
            {
                LevelGeometry = cards != null && cards.Count > 0 && cards.LevelTriangles != null;
                LevelOfVertex = new NativeArray<int>(LevelGeometry ? cards.LevelOfVertex : Array.Empty<int>(),
                    Allocator.Persistent);
                LevelTriangleStart = new NativeArray<int>(LevelGeometry ? cards.LevelTriangleStart : Array.Empty<int>(),
                    Allocator.Persistent);
                LevelTriangles = new NativeArray<int>(LevelGeometry ? cards.LevelTriangles : Array.Empty<int>(),
                    Allocator.Persistent);
                LevelHalves = new NativeArray<byte>(LevelGeometry ? cards.LevelHalves.Length : 0, Allocator.Persistent);
                for (int index = 0; index < LevelHalves.Length; index++)
                {
                    LevelHalves[index] = cards.LevelHalves[index] ? (byte)1 : (byte)0;
                }
                LevelErrors = new NativeArray<float>(LevelGeometry ? cards.LevelErrors : Array.Empty<float>(),
                    Allocator.Persistent);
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
                LevelOfVertex.Dispose();
                LevelTriangleStart.Dispose();
                LevelTriangles.Dispose();
                LevelHalves.Dispose();
                LevelErrors.Dispose();
            }
        }

        // The brick inputs and the voxels that the bricks hold, in brick order.
        private sealed class BrickData : IDisposable
        {
            public readonly float MinimumEdge;
            public readonly int Channels;
            public readonly int MaterialCount;
            // The material slots whose triangles never become voxels (ClusterBrickInput.SolidSlots).
            public readonly uint SolidSlots;
            // The most bricks of a root voxel cluster, 0: as Nanite (ClusterBrickInput.RootBricks).
            public readonly int RootBricks;
            // The values of the source vertices, and the origin of the new vertices (AreaData.VertexOrigin, which owns it;
            // an empty array in a build without new vertices).
            public NativeArray<float4> VertexValues;
            public NativeArray<int> VertexOrigin;
            public readonly int SourceVertices;
            private readonly NativeArray<int> _noOrigin = new(0, Allocator.Persistent);
            public NativeList<BrickVoxel> Voxels;
            public NativeList<float4> VoxelValues;
            public readonly List<ClusterBrick> Bricks = new();
            // The source triangles for the voxel coverage rays, and the rays.
            public ClusterRayScene Scene;
            public ClusterCoverageRays Rays;
            // The ray samples of the brick tasks that are building (RayCache).
            public NativeParallelHashMap<RayKey, ClusterVoxelSample> RaySamples =
                new(FirstSamples, Allocator.Persistent);
            private const int FirstSamples = 1024;
            // A sample table with more room than this goes back to the system after its tasks.
            private const int MaximumKeptSamples = 1 << 18;
            // The voxels that the coverage pruning removed (xyz the centre, w the edge), kept as candidates of the coarser
            // levels (as the Nanite ExtraVoxels): the range of each voxel cluster that holds some (the first cluster of a
            // task).
            public NativeList<float4> ExtraCenters = new(1024, Allocator.Persistent);
            public readonly Dictionary<int, int2> ClusterExtras = new();

            // The triangles of solid slots (SolidSlots) become degenerate in the scene, so no ray hits them and the
            // scene keeps the triangle numbers of the source.
            public void BuildScene(NativeArray<float3> positions, NativeArray<int> indices, NativeArray<int> materials,
                bool hasMaterials, Vector3[] normals)
            {
                var normalArray = normals != null
                    ? new NativeArray<Vector3>(normals, Allocator.Persistent).Reinterpret<float3>()
                    : default;
                NativeArray<int> sceneIndices = indices;
                if (SolidSlots != 0u && hasMaterials)
                {
                    sceneIndices = new NativeArray<int>(indices, Allocator.Persistent);
                    for (int triangle = 0; triangle < indices.Length / 3; triangle++)
                    {
                        if (!IsSolid(SolidSlots, materials[triangle])) continue;

                        sceneIndices[triangle * 3 + 1] = sceneIndices[triangle * 3];
                        sceneIndices[triangle * 3 + 2] = sceneIndices[triangle * 3];
                    }
                }
                try
                {
                    Scene = ClusterRayScene.Build(positions, sceneIndices, normalArray, Allocator.Persistent);
                }
                finally
                {
                    if (normalArray.IsCreated) normalArray.Dispose();
                    if (sceneIndices != indices) sceneIndices.Dispose();
                }
                Rays = ClusterCoverageRays.Create(Allocator.Persistent);
            }

            public BrickData(ClusterBrickInput input, int sourceVertices)
            {
                SourceVertices = sourceVertices;
                VertexOrigin = _noOrigin;
                MinimumEdge = input.MinimumEdge;
                Channels = input.Channels;
                MaterialCount = input.MaterialCount;
                SolidSlots = input.SolidSlots;
                RootBricks = input.RootBricks;
                VertexValues = new NativeArray<float4>(input.Channels > 0 ? sourceVertices * input.Channels : 0,
                    Allocator.Persistent);
                if (input.Channels > 0)
                {
                    VertexValues.GetSubArray(0, input.VertexValues.Length).Reinterpret<Vector4>()
                        .CopyFrom(input.VertexValues);
                }
                Voxels = new NativeList<BrickVoxel>(1024, Allocator.Persistent);
                VoxelValues = new NativeList<float4>(1024 * Math.Max(1, input.Channels), Allocator.Persistent);
            }

            // Removes all ray samples, and gives the memory of a large table back.
            public void ClearSamples()
            {
                if (RaySamples.Capacity <= MaximumKeptSamples)
                {
                    RaySamples.Clear();
                    return;
                }
                RaySamples.Dispose();
                RaySamples = new NativeParallelHashMap<RayKey, ClusterVoxelSample>(FirstSamples, Allocator.Persistent);
            }

            public void Dispose()
            {
                VertexValues.Dispose();
                _noOrigin.Dispose();
                Voxels.Dispose();
                VoxelValues.Dispose();
                Scene.Dispose();
                Rays.Dispose();
                RaySamples.Dispose();
                ExtraCenters.Dispose();
            }
        }

        // The state of a Preserve Area build: the room for new vertices (after the source vertices) and new classes
        // (after the source classes), the source vertex of each new vertex, and at the end the new vertices that the
        // hierarchy uses (Compact).
        private sealed class AreaData : IDisposable
        {
            // Next vertex, vertex end, next class, class end, next stamp (ReserveJob).
            public NativeArray<int> State;
            public NativeArray<int> VertexOrigin;
            public NativeArray<int> VertexStamp;
            public NativeArray<int> ClassStamp;
            public int[] ExtraOrigins = Array.Empty<int>();
            public Vector3[] ExtraPositions = Array.Empty<Vector3>();
            public float[] ExtraAttributes = Array.Empty<float>();
            // True for a Preserve Area build (else a quadric build).
            public bool PreserveArea;
            private readonly int _sourceVertices;

            public AreaData(ref ClusterWeld weld, int sourceVertices, int vertexCapacity, float classCapacity)
            {
                _sourceVertices = sourceVertices;
                int sourceClasses = weld.Positions.Length;
                int extraClasses = (int)Math.Ceiling(classCapacity * (double)sourceClasses);
                weld.Positions.Resize(sourceClasses + extraClasses, NativeArrayOptions.ClearMemory);
                State = new NativeArray<int>(5, Allocator.Persistent);
                State[0] = sourceVertices;
                State[1] = vertexCapacity;
                State[2] = sourceClasses;
                State[3] = sourceClasses + extraClasses;
                VertexOrigin = new NativeArray<int>(vertexCapacity, Allocator.Persistent);
                VertexStamp = new NativeArray<int>(vertexCapacity, Allocator.Persistent);
                ClassStamp = new NativeArray<int>(sourceClasses + extraClasses, Allocator.Persistent);
            }

            // Keeps the new vertices that the hierarchy uses, in vertex order, directly after the source vertices, and
            // gives each its source vertex (a new vertex can come from a new vertex of a finer level).
            public void Compact(NativeList<int> dagIndices, in ClusterWeld weld, NativeArray<float> attributes, int stride)
            {
                var origins = new NativeList<int>(Allocator.Persistent);
                var positions = new NativeList<float3>(Allocator.Persistent);
                var extraAttributes = new NativeList<float>(Allocator.Persistent);
                try
                {
                    new CompactJob
                    {
                        Indices = dagIndices.AsArray(),
                        ClassOf = weld.ClassOf,
                        ClassPositions = weld.Positions.AsArray(),
                        VertexOrigin = VertexOrigin,
                        Attributes = attributes,
                        Stride = attributes.Length > 0 ? stride : 0,
                        SourceVertices = _sourceVertices,
                        VertexEnd = State[0],
                        Origins = origins,
                        Positions = positions,
                        ExtraAttributes = extraAttributes
                    }.Run();
                    ExtraOrigins = origins.AsArray().ToArray();
                    ExtraPositions = positions.AsArray().Reinterpret<Vector3>().ToArray();
                    ExtraAttributes = extraAttributes.AsArray().ToArray();
                }
                finally
                {
                    extraAttributes.Dispose();
                    positions.Dispose();
                    origins.Dispose();
                }
            }

            public void Dispose()
            {
                State.Dispose();
                VertexOrigin.Dispose();
                VertexStamp.Dispose();
                ClassStamp.Dispose();
            }
        }

        // A group that takes brick parents: its member clusters (triangle clusters, or bricks that merge), the
        // coarsest placement (one brick for the box), the largest child error, the parent error sphere, the box and the
        // voxel budget (a group of triangles takes finer voxels while it has at most this many).
        // The triangle groups of one level that share one set of bricks (BuildTriangleGroups; one group in quadric builds).
        private sealed class LevelBrickClass
        {
            public readonly List<int> Members = new();
            public readonly List<Vector4> Bounds = new();
            public Bounds Box;
            public float ChildError;
            // The target voxels of the member groups.
            public float Voxels;
        }

        private readonly struct PendingBrick
        {
            public readonly List<int> Members;
            public readonly bool FromBricks;
            public readonly float3 Origin;
            public readonly float Edge;
            public readonly float ChildError;
            public readonly Vector4 Bounds;
            public readonly Bounds Box;
            public readonly int Budget;
            // The voxel edge that the brick job refines to (it stops at or below it, or at the budget).
            public readonly float TargetEdge;
            // Bricks that merge: the voxels of the members (the parent voxels are at most as many).
            public readonly int MemberVoxels;
            // The most bricks of each parent voxel cluster (VgMeshData.MaximumClusterBricks; less for the extra root
            // voxel levels).
            public readonly int ClusterBricks;
            // A mixed group (AddMixedGroup): its first TriangleMembers members are triangle clusters, the rest voxel
            // clusters; BrickCap is its most bricks. 0 for other groups.
            public readonly int TriangleMembers;
            public readonly int BrickCap;
            public bool Mixed => TriangleMembers > 0;

            public PendingBrick(List<int> members, bool fromBricks, float3 origin, float edge, float childError,
                Vector4 bounds, Bounds box, int budget, float targetEdge, int memberVoxels = 0,
                int clusterBricks = VgMeshData.MaximumClusterBricks, int triangleMembers = 0, int brickCap = 0)
            {
                TriangleMembers = triangleMembers;
                BrickCap = brickCap;
                ClusterBricks = clusterBricks;
                MemberVoxels = memberVoxels;
                Members = members;
                FromBricks = fromBricks;
                Origin = origin;
                Edge = edge;
                ChildError = childError;
                Bounds = bounds;
                Box = box;
                Budget = budget;
                TargetEdge = targetEdge;
            }
        }

        private struct BrickTask
        {
            public int MemberStart;
            public int MemberCount;
            public bool FromBricks;
            public float3 Origin;
            public float Edge;
            public float3 BoxMin;
            public float3 BoxMax;
            public int Budget;
            public float TargetEdge;
            // The most bricks of each parent voxel cluster (PendingBrick.ClusterBricks).
            public int ClusterBricks;
            // A mixed group (PendingBrick.TriangleMembers > 0): its first TriangleMembers members are triangle clusters,
            // the others bricks of voxel clusters; at most BrickCap bricks.
            public int TriangleMembers;
            public int BrickCap;
            public int OutputStart;
            public int OutputCapacity;
            // Bricks that merge: the removed voxels of the members (centres in the task extras).
            public int ExtraStart;
            public int ExtraCount;
        }

        // A voxel that the coverage pruning of a task removed.
        private struct RemovedVoxel
        {
            public int Task;
            public float3 Centre;
            public float Edge;
        }

        // One brick that a task wrote: its placement and its voxels from the task output start.
        private struct BrickHeader
        {
            public float3 Origin;
            public float Edge;
            public int VoxelStart;
            public int VoxelCount;
        }

        // One member of a brick task: the triangles of a cluster (index start and triangle count), or the voxels of a
        // brick (voxel start, voxel count, origin and edge).
        private struct BrickMember
        {
            public int Start;
            public int Count;
            public float3 Origin;
            public float Edge;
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

            // Splits the triangles into clusters and writes them at the given slot. Returns the cluster count. Strict:
            // balanced clusters by recursive bisection (ClusterPartitioner.StrictClusters, the quadric simplifier).
            public int Write(in UnsafeList<int> indices, in UnsafeList<int> materials, in ClusterWeldView weld,
                int maxTriangles, int slot, bool strict = false)
            {
                var clusterTriangles = new UnsafeList<int>(indices.Length / 3 + 1, Allocator.Persistent);
                var clusterStart = new UnsafeList<int>(indices.Length / 3 / math.max(1, maxTriangles) + 8,
                    Allocator.Persistent);
                if (strict)
                {
                    ClusterPartitioner.StrictClusters(indices, materials, weld, maxTriangles, ref clusterTriangles,
                        ref clusterStart);
                }
                else
                {
                    ClusterPartitioner.Clusters(indices, weld, maxTriangles, ref clusterTriangles, ref clusterStart);
                }
                int count = WriteClusters(indices, materials, weld, clusterTriangles, clusterStart, slot, strict);
                clusterStart.Dispose();
                clusterTriangles.Dispose();
                return count;
            }

            // Ritter's bounding sphere center of the corner positions of clusterTriangles[first..end) (the published method,
            // as UE FSphere3f from points): start with the two extreme points on the axis with the largest spread, then
            // grow to each point outside. The caller sets the radius to the farthest corner.
            private static float3 RitterCenter(in UnsafeList<int> indices, in ClusterWeldView weld,
                in UnsafeList<int> clusterTriangles, int first, int end)
            {
                float3 firstPoint = weld.Position(indices[clusterTriangles[first] * 3]);
                float3 low = firstPoint, high = firstPoint;
                float3 lowPoint0 = firstPoint, lowPoint1 = firstPoint, lowPoint2 = firstPoint;
                float3 highPoint0 = firstPoint, highPoint1 = firstPoint, highPoint2 = firstPoint;
                for (int entry = first; entry < end; entry++)
                {
                    for (int corner = 0; corner < 3; corner++)
                    {
                        float3 point = weld.Position(indices[clusterTriangles[entry] * 3 + corner]);
                        if (point.x < low.x) { low.x = point.x; lowPoint0 = point; }
                        if (point.y < low.y) { low.y = point.y; lowPoint1 = point; }
                        if (point.z < low.z) { low.z = point.z; lowPoint2 = point; }
                        if (point.x > high.x) { high.x = point.x; highPoint0 = point; }
                        if (point.y > high.y) { high.y = point.y; highPoint1 = point; }
                        if (point.z > high.z) { high.z = point.z; highPoint2 = point; }
                    }
                }
                float3 a = lowPoint0, b = highPoint0;
                if (math.distancesq(highPoint1, lowPoint1) > math.distancesq(b, a))
                {
                    a = lowPoint1;
                    b = highPoint1;
                }
                if (math.distancesq(highPoint2, lowPoint2) > math.distancesq(b, a))
                {
                    a = lowPoint2;
                    b = highPoint2;
                }
                float3 center = 0.5f * (a + b);
                float radius = 0.5f * math.distance(a, b);
                for (int entry = first; entry < end; entry++)
                {
                    for (int corner = 0; corner < 3; corner++)
                    {
                        float3 point = weld.Position(indices[clusterTriangles[entry] * 3 + corner]);
                        float distance = math.distance(point, center);
                        if (distance <= radius) continue;

                        float t = 0.5f + 0.5f * (radius / distance);
                        center = point + (center - point) * t;
                        radius = 0.5f * (radius + distance);
                    }
                }
                return center;
            }

            // Writes all triangles as one cluster at the given slot (an assembly card, whose pieces can be far apart).
            public void WriteSingle(in UnsafeList<int> indices, in UnsafeList<int> materials, in ClusterWeldView weld,
                int slot)
            {
                int triangles = indices.Length / 3;
                var clusterTriangles = new UnsafeList<int>(triangles + 1, Allocator.Persistent);
                var clusterStart = new UnsafeList<int>(2, Allocator.Persistent);
                for (int triangle = 0; triangle < triangles; triangle++)
                {
                    clusterTriangles.Add(triangle);
                }
                clusterStart.Add(0);
                clusterStart.Add(triangles);
                WriteClusters(indices, materials, weld, clusterTriangles, clusterStart, slot);
                clusterStart.Dispose();
                clusterTriangles.Dispose();
            }

            // Writes the clusters of a partition (the triangles of cluster c are clusterTriangles[clusterStart[c]] to
            // before clusterStart[c + 1]). Returns the cluster count.
            // ritter: the cluster sphere is Ritter's sphere of the corner positions (UE 5.8 FCluster::Bound, quadric
            // builds), else the box-centre sphere.
            public int WriteClusters(in UnsafeList<int> indices, in UnsafeList<int> materials, in ClusterWeldView weld,
                in UnsafeList<int> clusterTriangles, in UnsafeList<int> clusterStart, int slot, bool ritter = false)
            {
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
                    // The sphere center is the box center, as in UnityEngine.Bounds, or Ritter's center.
                    float3 center = ritter ? RitterCenter(indices, weld, clusterTriangles, first, end) :
                        minimum + (maximum - minimum) * 0.5f;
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

        // Level 0 of a quadric build: the clusters of ClusterPartitioner.StrictClustersParallel, written as LevelZeroJob
        // writes them (Ritter spheres).
        private static void LevelZeroParallel(in SourceData source, in ClusterWeld weld, in ClusterDagSettings settings,
            in ClusterOutput output, NativeList<int> dagIndices, NativeList<int> dagMaterials, List<Cluster> clusters,
            List<int> current)
        {
            int triangles = source.Indices.Length / 3;
            var clusterTriangles = new UnsafeList<int>(triangles + 1, Allocator.Persistent);
            var clusterStart = new UnsafeList<int>(triangles / Math.Max(1, settings.ClusterTriangles) + 8,
                Allocator.Persistent);
            var count = new NativeArray<int>(1, Allocator.Persistent);
            try
            {
                var view = new ClusterWeldView(weld.ClassOf, weld.Positions.AsArray(), weld.MemberStart.AsArray(),
                    weld.Members);
                ClusterPartitioner.StrictClustersParallel(source.Indices, source.Materials, view,
                    settings.ClusterTriangles, ref clusterTriangles, ref clusterStart,
                    (depth, ranges) => Phase(depth < 0 ? "level 0: partition" :
                        $"level 0: partition depth {depth} ({ranges} ranges)"));
                Phase("level 0: clusters");
                new LevelZeroWriteJob
                {
                    Indices = source.Indices,
                    Materials = source.Materials,
                    ClassOf = weld.ClassOf,
                    Positions = weld.Positions.AsArray(),
                    MemberStart = weld.MemberStart.AsArray(),
                    Members = weld.Members,
                    ClusterTriangles = clusterTriangles,
                    ClusterStart = clusterStart,
                    Output = output,
                    ClusterCount = count
                }.Run();
                AddClusters(output, 0, 0, count[0], 0, 0f, Vector4.zero, dagIndices, dagMaterials, clusters, current);
            }
            finally
            {
                count.Dispose();
                clusterStart.Dispose();
                clusterTriangles.Dispose();
            }
        }

        #region Jobs
        // Writes the level 0 clusters of a parallel strict partition (the second half of ClusterOutput.Write).
        [BurstCompile(CompileSynchronously = true)]
        private struct LevelZeroWriteJob : IJob
        {
            [ReadOnly] public NativeArray<int> Indices;
            [ReadOnly] public NativeArray<int> Materials;
            [ReadOnly] public NativeArray<int> ClassOf;
            [ReadOnly] public NativeArray<float3> Positions;
            [ReadOnly] public NativeArray<int> MemberStart;
            [ReadOnly] public NativeArray<int> Members;
            public UnsafeList<int> ClusterTriangles;
            public UnsafeList<int> ClusterStart;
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
                ClusterCount[0] = Output.WriteClusters(indices, materials, weld, ClusterTriangles, ClusterStart, 0, true);
                materials.Dispose();
                indices.Dispose();
            }
        }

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
            // Quadric builds: balanced clusters (ClusterPartitioner.StrictClusters, as Nanite).
            public bool Strict;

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
                ClusterCount[0] = Output.Write(indices, materials, weld, ClusterTriangles, 0, Strict);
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
            // Quadric builds: groups by recursive bisection of the cluster graph (ClusterPartitioner.StrictGroups, as
            // Nanite, 8 to 32 clusters), with the generating group of each cluster (-1 on level 0).
            public bool Strict;
            [ReadOnly] public NativeArray<int> GeneratingGroup;
            // The class of each cluster (1 with a triangle of a solid slot, else 0), or empty: with classes, strict
            // groups hold clusters of one class (each class is partitioned alone; VgMeshSettings.SolidSlots).
            [ReadOnly] public NativeArray<int> ClusterClass;

            public void Execute()
            {
                var weld = new ClusterWeldView(ClassOf, Positions, MemberStart, Members);
                var members = new UnsafeList<int>(ClusterIndexStart.Length + 1, Allocator.Persistent);
                var starts = new UnsafeList<int>(ClusterIndexStart.Length / math.max(1, GroupSize) + 8,
                    Allocator.Persistent);
                if (Strict && ClusterClass.Length == ClusterIndexStart.Length)
                {
                    for (int cls = 0; cls < 2; cls++)
                    {
                        AddClassGroups(cls, weld, ref members, ref starts);
                    }
                    starts.Add(members.Length);
                }
                else if (Strict)
                {
                    ClusterPartitioner.StrictGroups(Indices, ClusterIndexStart, ClusterTriangleCount, weld,
                        GeneratingGroup, NaniteMinGroup, NaniteMaxGroup, ref members, ref starts);
                }
                else
                {
                    ClusterPartitioner.Groups(Indices, ClusterIndexStart, ClusterTriangleCount, weld, GroupSize,
                        ref members, ref starts);
                }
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

            // The strict groups of the clusters of one class, appended (group starts without the final total).
            private void AddClassGroups(int cls, in ClusterWeldView weld, ref UnsafeList<int> members,
                ref UnsafeList<int> starts)
            {
                int count = 0;
                for (int cluster = 0; cluster < ClusterClass.Length; cluster++)
                {
                    if (ClusterClass[cluster] == cls) count++;
                }
                if (count == 0) return;

                var map = new NativeArray<int>(count, Allocator.Temp);
                var indexStart = new NativeArray<int>(count, Allocator.Temp);
                var triangleCount = new NativeArray<int>(count, Allocator.Temp);
                var generating = new NativeArray<int>(count, Allocator.Temp);
                int next = 0;
                for (int cluster = 0; cluster < ClusterClass.Length; cluster++)
                {
                    if (ClusterClass[cluster] != cls) continue;

                    map[next] = cluster;
                    indexStart[next] = ClusterIndexStart[cluster];
                    triangleCount[next] = ClusterTriangleCount[cluster];
                    generating[next] = GeneratingGroup[cluster];
                    next++;
                }
                var classMembers = new UnsafeList<int>(count + 1, Allocator.Temp);
                var classStarts = new UnsafeList<int>(count / NaniteMinGroup + 8, Allocator.Temp);
                ClusterPartitioner.StrictGroups(Indices, indexStart, triangleCount, weld, generating, NaniteMinGroup,
                    NaniteMaxGroup, ref classMembers, ref classStarts);
                int offset = members.Length;
                for (int index = 0; index < classMembers.Length; index++)
                {
                    members.Add(map[classMembers[index]]);
                }
                // The last entry of the class starts is its total, not a group.
                for (int index = 0; index < classStarts.Length - 1; index++)
                {
                    starts.Add(offset + classStarts[index]);
                }
                classStarts.Dispose();
                classMembers.Dispose();
                generating.Dispose();
                triangleCount.Dispose();
                indexStart.Dispose();
                map.Dispose();
            }
        }

        // Locked classes of one level: classes that two groups share, and classes on edges that do not have exactly
        // two triangles in the level surface (mesh border, non-manifold edges, the border of root clusters); with
        // NaniteLocks (quadric builds), as Unreal Nanite instead. Also the class edges of the level, sorted and each
        // once, for the result check of the simplifier.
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
            // True: edges of one triangle (the mesh border) do not lock their classes. Fixed classes always lock.
            public bool SimplifyMeshBorders;
            [ReadOnly] public NativeArray<byte> FixedClasses;
            // Classes on edges of one triangle in the level surface (the mesh border).
            public NativeArray<byte> OpenClasses;
            // True (quadric builds): lock as Unreal Nanite (FCluster external edges): only the classes of edges that
            // triangles of two groups (or of a cluster outside the groups) use; no lock for a class that two groups
            // share without a shared edge, and none for an edge of more than two triangles inside one group.
            public bool NaniteLocks;

            private struct EdgeGroup : IComparable<EdgeGroup>
            {
                public long Key;
                public int Group;

                public int CompareTo(EdgeGroup other)
                {
                    if (Key != other.Key) return Key < other.Key ? -1 : 1;
                    return Group.CompareTo(other.Group);
                }
            }

            public void Execute()
            {
                for (int positionClass = 0; positionClass < Locked.Length; positionClass++)
                {
                    GroupOfClass[positionClass] = -1;
                    Locked[positionClass] = 0;
                    OpenClasses[positionClass] = 0;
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
                            else if (owner != group && !NaniteLocks)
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
                    if (end - start == 1)
                    {
                        OpenClasses[(int)(edges[start] >> 32)] = 1;
                        OpenClasses[(int)(edges[start] & 0xffffffff)] = 1;
                    }
                    if (!NaniteLocks && end - start != 2 && !(SimplifyMeshBorders && end - start == 1) ||
                        NaniteLocks && end - start == 1 && !SimplifyMeshBorders)
                    {
                        Locked[(int)(edges[start] >> 32)] = 1;
                        Locked[(int)(edges[start] & 0xffffffff)] = 1;
                    }
                    LevelEdges.Add(edges[start]);
                    start = end;
                }
                edges.Dispose();
                if (NaniteLocks) LockSharedEdges();
                for (int positionClass = 0; positionClass < Locked.Length; positionClass++)
                {
                    if (FixedClasses[positionClass] != 0) Locked[positionClass] = 1;
                }
            }

            // Locks both classes of each edge that triangles of two groups use (a cluster outside the groups counts as
            // a group of its own).
            private void LockSharedEdges()
            {
                var groupOfCluster = new UnsafeList<int>(ClusterIndexStart.Length + 1, Allocator.Persistent);
                for (int cluster = 0; cluster < ClusterIndexStart.Length; cluster++)
                {
                    groupOfCluster.Add(-1 - cluster);
                }
                for (int group = 0; group < GroupStart.Length - 1; group++)
                {
                    for (int member = GroupStart[group]; member < GroupStart[group + 1]; member++)
                    {
                        groupOfCluster[GroupMembers[member]] = group;
                    }
                }
                var entries = new UnsafeList<EdgeGroup>(Indices.Length + 1, Allocator.Persistent);
                for (int cluster = 0; cluster < ClusterIndexStart.Length; cluster++)
                {
                    int start = ClusterIndexStart[cluster];
                    int end = start + ClusterTriangleCount[cluster] * 3;
                    for (int corner = start; corner < end; corner += 3)
                    {
                        for (int edge = 0; edge < 3; edge++)
                        {
                            entries.Add(new EdgeGroup
                            {
                                Key = ClusterWeld.EdgeKey(ClassOf[Indices[corner + edge]],
                                    ClassOf[Indices[corner + (edge + 1) % 3]]),
                                Group = groupOfCluster[cluster]
                            });
                        }
                    }
                }
                entries.Sort();
                for (int start = 0; start < entries.Length;)
                {
                    int end = start + 1;
                    bool shared = false;
                    while (end < entries.Length && entries[end].Key == entries[start].Key)
                    {
                        shared |= entries[end].Group != entries[start].Group;
                        end++;
                    }
                    if (shared)
                    {
                        Locked[(int)(entries[start].Key >> 32)] = 1;
                        Locked[(int)(entries[start].Key & 0xffffffff)] = 1;
                    }
                    start = end;
                }
                entries.Dispose();
                groupOfCluster.Dispose();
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
            // Preserve Area writes the classes and class positions of its new vertices in the block of its group.
            [NativeDisableParallelForRestriction] public NativeArray<int> ClassOf;
            [NativeDisableParallelForRestriction] public NativeArray<float3> Positions;
            [ReadOnly] public NativeArray<int> MemberStart;
            [ReadOnly] public NativeArray<int> Members;
            // New vertices (Preserve Area, quadric) write their attributes after the source vertices.
            [NativeDisableParallelForRestriction] public NativeArray<float> Attributes;
            public ClusterAttributeLayout Layout;
            [ReadOnly] public NativeArray<byte> Locked;
            [ReadOnly] public NativeArray<long> LevelEdges;
            public bool SimplifyMeshBorders;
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
            // The card level shapes (ClusterCards.LevelTriangles; empty arrays when CardLevelGeometry is false).
            public bool CardLevelGeometry;
            [ReadOnly] public NativeArray<int> CardLevelOfVertex;
            [ReadOnly] public NativeArray<int> CardLevelStart;
            [ReadOnly] public NativeArray<int> CardLevelTriangles;
            [ReadOnly] public NativeArray<byte> CardLevelHalves;
            [ReadOnly] public NativeArray<float> CardLevelErrors;
            public ClusterOutput Output;
            public NativeArray<int> GroupClusterCount;
            public NativeArray<float> GroupError;
            // With bricks: the surface area that the simplified copy loses against the group.
            public bool MeasureArea;
            public NativeArray<float> GroupArea;
            public NativeArray<float> GroupAreaLoss;
            // The triangle count that the progress of each group compares against (the group triangles, or with card
            // stand-ins the triangles of their whole parts).
            public NativeArray<int> GroupProgressTriangles;
            // 1 when the group moved cards to their next card level (ReduceCardLevels) and simplified.
            public NativeArray<byte> GroupMovedCards;
            // Preserve Area (ClusterPreserveArea): prune, then move the open mesh border out until the group has its area
            // again. The room of each group (ReserveJob), the source vertex of each new vertex, and the new vertex and
            // class counts.
            public bool PreserveArea;
            [ReadOnly] public NativeArray<int4> Blocks;
            [NativeDisableParallelForRestriction] public NativeArray<int> VertexOrigin;
            public NativeArray<int> GroupNewVertices;
            public NativeArray<int> GroupNewClasses;

            // The area search steps, the area tolerance that ends it and the longest corner offset (a sharp corner).
            private const int GrowSteps = 8;
            private const float AreaTolerance = 1e-4f;
            private const float MaximumMitre = 2f;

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
                float originalArea = MeasureArea || PreserveArea ? Area(merged, weld) : 0f;
                if (MeasureArea) GroupArea[group] = originalArea;
                float cardError = 0f;
                int progressTriangles = sourceTriangles;
                GroupProgressTriangles[group] = sourceTriangles;
                bool reduced = CardLevelGeometry ?
                    ReduceCardLevels(ref merged, ref mergedMaterials, weld, out cardError, out progressTriangles) :
                    Level < CardLevels && ReduceCards(ref merged, ref mergedMaterials, weld, out cardError);
                if (reduced)
                {
                    GroupProgressTriangles[group] = progressTriangles;
                    // The room of the group in the output (BuildTriangleGroups sizes it for the next card shapes).
                    int room = (group + 1 < GroupTriangleOffset.Length ? GroupTriangleOffset[group + 1] :
                        Output.Materials.Length) - GroupTriangleOffset[group];
                    if (merged.Length / 3 > progressTriangles * Settings.MinimumProgress || merged.Length / 3 > room)
                    {
                        // Not simplified; the error of the attempt still counts for the voxel decision (TriangleError).
                        GroupClusterCount[group] = -1;
                        GroupError[group] = cardError;
                    }
                    else
                    {
                        GroupMovedCards[group] = CardLevelGeometry ? (byte)1 : (byte)0;
                        GroupError[group] = cardError;
                        if (MeasureArea) GroupAreaLoss[group] = math.max(0f, originalArea - Area(merged, weld));
                        GroupClusterCount[group] = CardLevelGeometry ?
                            WriteWholeCards(merged, mergedMaterials, weld, GroupTriangleOffset[group]) :
                            Output.Write(merged, mergedMaterials, weld, Settings.ClusterTriangles,
                                GroupTriangleOffset[group]);
                    }
                    mergedMaterials.Dispose();
                    original.Dispose();
                    merged.Dispose();
                    return;
                }
                bool quadric = Settings.Simplifier == ClusterSimplifierKind.Quadric;
                // The quadric simplifier aims at whole clusters, as Unreal Nanite (GetMaxParents, ReduceGroup): one
                // parent for each two full clusters, (ClusterTriangles - 2) triangles each, so the strict split gives
                // full clusters.
                int target = quadric ?
                    (sourceTriangles + 2 * Settings.ClusterTriangles - 1) / (2 * Settings.ClusterTriangles) *
                    math.max(1, Settings.ClusterTriangles - 2) :
                    math.max(1, (int)math.round(sourceTriangles * Settings.GroupReduction));
                float simplifyError = 0f;
                bool kept = quadric ? SimplifyQuadric(ref merged, ref mergedMaterials, weld, target, group,
                        out simplifyError) :
                    PreserveArea ? SimplifyPieces(ref merged, ref mergedMaterials, weld, out simplifyError) :
                    ClusterSimplifier.Simplify(ref merged, target, weld, Attributes, Layout, Locked, LevelEdges,
                        SimplifyMeshBorders, ref mergedMaterials);
                if (!kept || merged.Length / 3 > sourceTriangles * Settings.MinimumProgress)
                {
                    // Not simplified: the clusters go to the next level unchanged. The error of the last attempt (merged
                    // holds it, also when the result checks rejected it) is the triangle error of the voxel decision, as
                    // Unreal Nanite, whose simplification always gives an error (TriangleError).
                    GroupClusterCount[group] = -1;
                    GroupError[group] = PreserveArea || quadric ? simplifyError :
                        merged.Length > 0 ? ClusterSimplifier.Deviation(original, merged, weld) : 0f;
                }
                else
                {
                    // Preserve Area (USER 12-02, as Nanite) and the quadric simplifier: the error that the simplifier
                    // reports. Else the largest distance from the group before simplification to the result.
                    GroupError[group] = PreserveArea || quadric ? simplifyError :
                        ClusterSimplifier.Deviation(original, merged, weld);
                    // The moved border adds its largest move to the error. The quadric simplifier moves the border
                    // itself, as Nanite (PreserveSurfaceArea, no error added).
                    if (PreserveArea && !quadric)
                    {
                        GroupError[group] += Dilate(ref merged, original, originalArea, group, weld, GroupError[group]);
                    }
                    if (MeasureArea) GroupAreaLoss[group] = math.max(0f, originalArea - Area(merged, weld));
                    GroupClusterCount[group] = Output.Write(merged, mergedMaterials, weld, Settings.ClusterTriangles,
                        GroupTriangleOffset[group], quadric);
                }
                mergedMaterials.Dispose();
                original.Dispose();
                merged.Dispose();
            }

            // The quadric simplifier (ClusterSimplifierKind.Quadric). Its new vertices and classes go to the room of the
            // group (Blocks).
            private bool SimplifyQuadric(ref UnsafeList<int> merged, ref UnsafeList<int> materials, in ClusterWeldView weld,
                int target, int group, out float error)
            {
                bool kept = ClusterSimplifier.SimplifyQuadric(ref merged, target, weld, Attributes, Layout, Locked,
                    LevelEdges, SimplifyMeshBorders, ref materials, PreserveArea, Blocks[group], VertexOrigin,
                    out int vertices, out int classes, out error);
                if (kept)
                {
                    GroupNewVertices[group] = vertices;
                    GroupNewClasses[group] = classes;
                }
                return kept;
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
                        bool simplified = ClusterSimplifier.Simplify(ref rest, target, weld, Attributes, Layout, Locked, LevelEdges,
                            SimplifyMeshBorders, ref restMaterials);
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

            // Writes the triangles with each card whole in one cluster where it fits: runs of one card (or of plain
            // triangles) fill a cluster in order, and a run that does not fit starts the next cluster, so the next level
            // finds whole cards. A run larger than a cluster is split. Returns the cluster count.
            private int WriteWholeCards(in UnsafeList<int> merged, in UnsafeList<int> materials, in ClusterWeldView weld,
                int slot)
            {
                int triangles = merged.Length / 3;
                int largest = Settings.ClusterTriangles;
                var clusterTriangles = new UnsafeList<int>(triangles + 1, Allocator.Persistent);
                var clusterStart = new UnsafeList<int>(triangles / math.max(1, largest) + 8, Allocator.Persistent);
                clusterStart.Add(0);
                int filled = 0;
                for (int start = 0; start < triangles;)
                {
                    int card = VertexCard(merged[start * 3]);
                    int end = start + 1;
                    while (end < triangles && VertexCard(merged[end * 3]) == card) end++;
                    if (filled > 0 && filled + (end - start) > largest)
                    {
                        clusterStart.Add(clusterTriangles.Length);
                        filled = 0;
                    }
                    for (int triangle = start; triangle < end; triangle++)
                    {
                        if (filled == largest)
                        {
                            clusterStart.Add(clusterTriangles.Length);
                            filled = 0;
                        }
                        clusterTriangles.Add(triangle);
                        filled++;
                    }
                    start = end;
                }
                if (filled > 0)
                {
                    clusterStart.Add(clusterTriangles.Length);
                }
                int count = Output.WriteClusters(merged, materials, weld, clusterTriangles, clusterStart, slot);
                clusterStart.Dispose();
                clusterTriangles.Dispose();
                return count;
            }

            // A group that is mostly whole cards (ClusterCards.LevelTriangles) moves them to their next card level. Cards
            // whose next level is a coarser shape all go, with the shape error; while there are such cards, the halving
            // cards wait. Else the halving cards keep the half with the lower ranks; the error is the mean distance from a
            // removed card to the nearest kept card, at least the shape error. Cards that do not move stay; the other
            // triangles simplify as usual. False when no card moves or the group is not mostly whole cards (merged is
            // unchanged). Progress counts a
            // card on level 0 (a stand-in for the card reference, which draws its whole part) with its full triangle
            // count (ClusterCards.CardTriangleCount).
            private bool ReduceCardLevels(ref UnsafeList<int> merged, ref UnsafeList<int> materials,
                in ClusterWeldView weld, out float error, out int progressTriangles)
            {
                error = 0f;
                int triangles = merged.Length / 3;
                progressTriangles = triangles;
                int stride = CardLevels + 1;
                var cards = new UnsafeList<int>(64, Allocator.Persistent);
                var counts = new UnsafeList<int>(64, Allocator.Persistent);
                var levels = new UnsafeList<int>(64, Allocator.Persistent);
                var cardMaterials = new UnsafeList<int>(64, Allocator.Persistent);
                var triangleCard = new UnsafeList<int>(triangles + 1, Allocator.Persistent);
                for (int triangle = 0; triangle < triangles; triangle++)
                {
                    int card = TriangleCard(merged, triangle);
                    int slot = card >= 0 ? IndexOf(cards, card) : -1;
                    if (card >= 0 && slot < 0)
                    {
                        cards.Add(card);
                        counts.Add(0);
                        levels.Add(VertexCardLevel(merged[triangle * 3]));
                        cardMaterials.Add(materials[triangle]);
                        slot = cards.Length - 1;
                    }
                    triangleCard.Add(slot);
                    if (slot >= 0) counts[slot] = counts[slot] + 1;
                }
                // Moving cards: whole (all triangles of their level in this group) with a next level.
                var merging = new UnsafeList<int>(cards.Length + 1, Allocator.Persistent);
                var halving = new UnsafeList<int>(cards.Length + 1, Allocator.Persistent);
                int wholeTriangles = 0;
                for (int slot = 0; slot < cards.Length; slot++)
                {
                    int level = levels[slot];
                    if (level < 0 || level >= CardLevels) continue;

                    int entry = cards[slot] * stride + level;
                    bool whole = counts[slot] * 3 == CardLevelStart[entry + 1] - CardLevelStart[entry];
                    if (!whole) continue;

                    wholeTriangles += counts[slot];
                    if (CardLevelStart[entry + 2] <= CardLevelStart[entry + 1]) continue;

                    if (CardLevelHalves[entry + 1] != 0)
                    {
                        halving.Add(slot);
                    }
                    else
                    {
                        merging.Add(slot);
                    }
                }
                // While some cards still have a coarser shape, the halving cards wait: the error of the group then grows
                // with the shape errors before the card spacing of a halving level. A single halving card stays too.
                if (merging.Length > 0 || halving.Length == 1)
                {
                    halving.Clear();
                }
                bool reduce = (merging.Length > 0 || halving.Length > 0) && wholeTriangles * 2 >= triangles;
                if (reduce)
                {
                    for (int slot = 0; slot < cards.Length; slot++)
                    {
                        if (levels[slot] != 0) continue;

                        progressTriangles += math.max(0, CardTriangleCount[cards[slot]] - counts[slot]);
                    }
                    // Rank order of the halving cards (insertion sort: a group holds a few hundred cards at most).
                    for (int index = 1; index < halving.Length; index++)
                    {
                        int slot = halving[index];
                        int other = index - 1;
                        while (other >= 0 && CardRanks[cards[halving[other]]] > CardRanks[cards[slot]])
                        {
                            halving[other + 1] = halving[other];
                            other--;
                        }
                        halving[other + 1] = slot;
                    }
                    int keep = (halving.Length + 1) / 2;
                    if (halving.Length > 0)
                    {
                        double distanceSum = 0.0;
                        for (int index = keep; index < halving.Length; index++)
                        {
                            float nearest = float.MaxValue;
                            for (int kept = 0; kept < keep; kept++)
                            {
                                nearest = math.min(nearest, math.distance(CardCenters[cards[halving[index]]],
                                    CardCenters[cards[halving[kept]]]));
                            }
                            distanceSum += nearest;
                        }
                        error = (float)(distanceSum / math.max(1, halving.Length - keep));
                    }

                    var output = new UnsafeList<int>(merged.Length + 1, Allocator.Persistent);
                    var outputMaterials = new UnsafeList<int>(triangles + 1, Allocator.Persistent);
                    var rest = new UnsafeList<int>(merged.Length + 1, Allocator.Persistent);
                    var restMaterials = new UnsafeList<int>(triangles + 1, Allocator.Persistent);
                    // 0: stays, 1: moves to its next level, 2: removed.
                    var fate = new UnsafeList<byte>(cards.Length + 1, Allocator.Persistent);
                    fate.Resize(cards.Length, NativeArrayOptions.ClearMemory);
                    for (int index = 0; index < merging.Length; index++)
                    {
                        fate[merging[index]] = 1;
                    }
                    for (int index = 0; index < halving.Length; index++)
                    {
                        fate[halving[index]] = index < keep ? (byte)1 : (byte)2;
                    }
                    for (int slot = 0; slot < cards.Length; slot++)
                    {
                        if (fate[slot] != 1) continue;

                        int entry = cards[slot] * stride + levels[slot] + 1;
                        error = math.max(error, CardLevelErrors[entry]);
                        for (int index = CardLevelStart[entry]; index < CardLevelStart[entry + 1]; index += 3)
                        {
                            output.Add(CardLevelTriangles[index]);
                            output.Add(CardLevelTriangles[index + 1]);
                            output.Add(CardLevelTriangles[index + 2]);
                            outputMaterials.Add(cardMaterials[slot]);
                        }
                    }
                    for (int triangle = 0; triangle < triangles; triangle++)
                    {
                        int slot = triangleCard[triangle];
                        if (slot >= 0 && fate[slot] != 0) continue;

                        // Whole cards that stay keep their triangles; other triangles simplify as usual.
                        bool stays = slot >= 0 && counts[slot] * 3 == CardLevelStart[cards[slot] * stride + levels[slot] + 1] -
                            CardLevelStart[cards[slot] * stride + levels[slot]];
                        if (stays)
                        {
                            for (int corner = 0; corner < 3; corner++)
                            {
                                output.Add(merged[triangle * 3 + corner]);
                            }
                            outputMaterials.Add(materials[triangle]);
                            continue;
                        }
                        for (int corner = 0; corner < 3; corner++)
                        {
                            rest.Add(merged[triangle * 3 + corner]);
                        }
                        restMaterials.Add(materials[triangle]);
                    }
                    if (rest.Length > 0)
                    {
                        int restTriangles = rest.Length / 3;
                        var restOriginal = new UnsafeList<int>(rest.Length + 1, Allocator.Persistent);
                        restOriginal.AddRange(rest);
                        var restMaterialsOriginal = new UnsafeList<int>(restMaterials.Length + 1, Allocator.Persistent);
                        restMaterialsOriginal.AddRange(restMaterials);
                        int target = math.max(1, (int)math.round(restTriangles * Settings.GroupReduction));
                        bool simplified = ClusterSimplifier.Simplify(ref rest, target, weld, Attributes, Layout, Locked, LevelEdges,
                            SimplifyMeshBorders, ref restMaterials);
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
                    fate.Dispose();
                    restMaterials.Dispose();
                    rest.Dispose();
                    outputMaterials.Dispose();
                    output.Dispose();
                }
                halving.Dispose();
                merging.Dispose();
                triangleCard.Dispose();
                cardMaterials.Dispose();
                levels.Dispose();
                counts.Dispose();
                cards.Dispose();
                return reduce;
            }

            // Preserve Area: simplifies the pieces of the group (triangles connected by classes). A piece that touches a
            // locked class (the group border) cannot vanish: the neighbor group keeps its other part. So these pieces
            // simplify without prune, and the free pieces can vanish (SimplifyFree). Each part simplifies to the group
            // reduction. A part that does not simplify keeps its triangles. The error is the larger simplifier error of
            // the two parts. False when neither part simplified.
            private bool SimplifyPieces(ref UnsafeList<int> merged, ref UnsafeList<int> materials,
                in ClusterWeldView weld, out float error)
            {
                int triangles = merged.Length / 3;
                var trianglePiece = new UnsafeList<int>(triangles + 1, Allocator.Persistent);
                var pieceAnchored = new UnsafeList<byte>(triangles + 1, Allocator.Persistent);
                Pieces(merged, weld, ref trianglePiece, ref pieceAnchored);
                var anchored = new UnsafeList<int>(merged.Length + 1, Allocator.Persistent);
                var anchoredMaterials = new UnsafeList<int>(triangles + 1, Allocator.Persistent);
                var free = new UnsafeList<int>(merged.Length + 1, Allocator.Persistent);
                var freeMaterials = new UnsafeList<int>(triangles + 1, Allocator.Persistent);
                for (int triangle = 0; triangle < triangles; triangle++)
                {
                    if (pieceAnchored[trianglePiece[triangle]] != 0)
                    {
                        anchored.Add(merged[triangle * 3]);
                        anchored.Add(merged[triangle * 3 + 1]);
                        anchored.Add(merged[triangle * 3 + 2]);
                        anchoredMaterials.Add(materials[triangle]);
                    }
                    else
                    {
                        free.Add(merged[triangle * 3]);
                        free.Add(merged[triangle * 3 + 1]);
                        free.Add(merged[triangle * 3 + 2]);
                        freeMaterials.Add(materials[triangle]);
                    }
                }
                bool simplified = SimplifyPart(ref anchored, ref anchoredMaterials, weld, false, float.MaxValue, true,
                    out float anchoredError);
                simplified |= SimplifyFree(ref free, ref freeMaterials, weld, out float freeError);
                error = math.max(anchoredError, freeError);
                merged.Clear();
                merged.AddRange(anchored);
                merged.AddRange(free);
                materials.Clear();
                materials.AddRange(anchoredMaterials);
                materials.AddRange(freeMaterials);
                freeMaterials.Dispose();
                free.Dispose();
                anchoredMaterials.Dispose();
                anchored.Dispose();
                pieceAnchored.Dispose();
                trianglePiece.Dispose();
                return simplified;
            }

            // Simplifies the free pieces of a group (USER 12-02, bounded prune): first by edge collapse alone. When that
            // does not reach the group reduction, pieces can vanish up to the collapse error, at least the size of the
            // smallest piece, the smallest first (as the meshoptimizer prune within its error). A large piece never
            // vanishes in one step: a group that cannot reach the reduction regroups at the next level. Free pieces
            // touch no locked class, so they simplify without the strict topology patch (USER 12-02, as Nanite): holes
            // and open tube ends can close (a twig end shrinks to a point). The part keeps its triangles when it does not
            // simplify. The error is the simplifier error of the kept result. True when it simplified.
            private bool SimplifyFree(ref UnsafeList<int> indices, ref UnsafeList<int> materials, in ClusterWeldView weld,
                out float error)
            {
                error = 0f;
                int triangles = indices.Length / 3;
                if (triangles == 0) return false;

                var original = new UnsafeList<int>(indices.Length + 1, Allocator.Persistent);
                original.AddRange(indices);
                var originalMaterials = new UnsafeList<int>(materials.Length + 1, Allocator.Persistent);
                originalMaterials.AddRange(materials);
                int target = math.max(1, (int)math.round(triangles * Settings.GroupReduction));
                bool collapsed = SimplifyPart(ref indices, ref materials, weld, false, float.MaxValue, false, out error);
                if (indices.Length / 3 > target)
                {
                    float limit = math.max(error, SmallestPiece(original, weld));
                    var pruned = new UnsafeList<int>(original.Length + 1, Allocator.Persistent);
                    pruned.AddRange(original);
                    var prunedMaterials = new UnsafeList<int>(originalMaterials.Length + 1, Allocator.Persistent);
                    prunedMaterials.AddRange(originalMaterials);
                    if (SimplifyPart(ref pruned, ref prunedMaterials, weld, true, limit, false, out float prunedError) &&
                        pruned.Length < indices.Length)
                    {
                        error = prunedError;
                        indices.Clear();
                        indices.AddRange(pruned);
                        materials.Clear();
                        materials.AddRange(prunedMaterials);
                        collapsed = true;
                    }
                    prunedMaterials.Dispose();
                    pruned.Dispose();
                }
                originalMaterials.Dispose();
                original.Dispose();
                return collapsed;
            }

            // The size of the smallest piece of the triangles (half the diagonal of its box).
            private float SmallestPiece(in UnsafeList<int> indices, in ClusterWeldView weld)
            {
                int triangles = indices.Length / 3;
                var trianglePiece = new UnsafeList<int>(triangles + 1, Allocator.Persistent);
                var pieceAnchored = new UnsafeList<byte>(triangles + 1, Allocator.Persistent);
                Pieces(indices, weld, ref trianglePiece, ref pieceAnchored);
                var low = new UnsafeList<float3>(pieceAnchored.Length + 1, Allocator.Persistent);
                var high = new UnsafeList<float3>(pieceAnchored.Length + 1, Allocator.Persistent);
                low.Resize(pieceAnchored.Length);
                high.Resize(pieceAnchored.Length);
                for (int piece = 0; piece < pieceAnchored.Length; piece++)
                {
                    low[piece] = float.MaxValue;
                    high[piece] = float.MinValue;
                }
                for (int corner = 0; corner < indices.Length; corner++)
                {
                    int piece = trianglePiece[corner / 3];
                    float3 position = weld.Position(indices[corner]);
                    low[piece] = math.min(low[piece], position);
                    high[piece] = math.max(high[piece], position);
                }
                float smallest = float.MaxValue;
                for (int piece = 0; piece < pieceAnchored.Length; piece++)
                {
                    if (low[piece].x > high[piece].x) continue;

                    smallest = math.min(smallest, 0.5f * math.length(high[piece] - low[piece]));
                }
                high.Dispose();
                low.Dispose();
                pieceAnchored.Dispose();
                trianglePiece.Dispose();
                return smallest < float.MaxValue ? smallest : 0f;
            }

            // Simplifies one part of a group to the group reduction, with prune and an error limit when given. The part
            // keeps its triangles (error 0) when it does not simplify. True when it simplified.
            private bool SimplifyPart(ref UnsafeList<int> indices, ref UnsafeList<int> materials,
                in ClusterWeldView weld, bool prune, float errorLimit, bool strictTopology, out float error)
            {
                error = 0f;
                int triangles = indices.Length / 3;
                if (triangles == 0) return false;

                var keptIndices = new UnsafeList<int>(indices.Length + 1, Allocator.Persistent);
                keptIndices.AddRange(indices);
                var keptMaterials = new UnsafeList<int>(materials.Length + 1, Allocator.Persistent);
                keptMaterials.AddRange(materials);
                int target = math.max(1, (int)math.round(triangles * Settings.GroupReduction));
                bool simplified = ClusterSimplifier.Simplify(ref indices, target, weld, Attributes, Layout, Locked, LevelEdges,
                    SimplifyMeshBorders, ref materials, prune, errorLimit, strictTopology, out float resultError) &&
                    indices.Length / 3 < triangles;
                if (simplified) error = resultError;
                if (!simplified)
                {
                    indices.Clear();
                    indices.AddRange(keptIndices);
                    materials.Clear();
                    materials.AddRange(keptMaterials);
                }
                keptMaterials.Dispose();
                keptIndices.Dispose();
                return simplified;
            }

            // The pieces of the triangles (connected by classes), the piece of each triangle and for each piece 1 when
            // it touches a locked class.
            private void Pieces(in UnsafeList<int> indices, in ClusterWeldView weld, ref UnsafeList<int> trianglePiece,
                ref UnsafeList<byte> pieceAnchored)
            {
                var localOf = new UnsafeHashMap<int, int>(indices.Length + 1, Allocator.Persistent);
                var parent = new UnsafeList<int>(indices.Length + 1, Allocator.Persistent);
                var cornerLocal = new UnsafeList<int>(indices.Length + 1, Allocator.Persistent);
                for (int corner = 0; corner < indices.Length; corner++)
                {
                    int positionClass = weld.ClassOf[indices[corner]];
                    if (!localOf.TryGetValue(positionClass, out int local))
                    {
                        local = parent.Length;
                        localOf.Add(positionClass, local);
                        parent.Add(local);
                    }
                    cornerLocal.Add(local);
                }
                for (int corner = 0; corner < indices.Length; corner++)
                {
                    int a = Root(ref parent, cornerLocal[corner]);
                    int b = Root(ref parent, cornerLocal[NextCorner(corner)]);
                    if (a != b) parent[math.max(a, b)] = math.min(a, b);
                }
                // Piece ids: the root of each local class.
                pieceAnchored.Resize(parent.Length, NativeArrayOptions.ClearMemory);
                for (int corner = 0; corner < indices.Length; corner++)
                {
                    if (Locked[weld.ClassOf[indices[corner]]] != 0) pieceAnchored[Root(ref parent, cornerLocal[corner])] = 1;
                }
                trianglePiece.Clear();
                for (int corner = 0; corner < indices.Length; corner += 3)
                {
                    trianglePiece.Add(Root(ref parent, cornerLocal[corner]));
                }
                cornerLocal.Dispose();
                parent.Dispose();
                localOf.Dispose();
            }

            private static int Root(ref UnsafeList<int> parent, int value)
            {
                while (parent[value] != value)
                {
                    parent[value] = parent[parent[value]];
                    value = parent[value];
                }
                return value;
            }

            // Preserve Area: moves the open mesh border of the simplified group out until the group has the target area
            // again. Border points are the unlocked classes on edges of one triangle. Each point moves in the planes of
            // its border triangles, along the mitre of its edge normals, by one distance. Fixed-slope Newton steps on
            // the area (area = area + perimeter x distance) find the distance. No point moves farther than the
            // simplification error of the group (maximumMove, USER 12-02), so the move at most doubles the error. Moved
            // classes and their vertices become new classes and vertices in the block of the group, so attribute seams
            // stay seams. Returns the largest move, or 0 when nothing moves (no lost area, no open border or no room).
            private float Dilate(ref UnsafeList<int> indices, in UnsafeList<int> original, float targetArea, int group,
                in ClusterWeldView weld, float maximumMove)
            {
                int4 block = Blocks[group];
                if (block.y == 0 || block.w == 0 || indices.Length == 0) return 0f;
                if (!(targetArea - Area(indices, weld) > targetArea * AreaTolerance)) return 0f;

                int corners = indices.Length;
                var edgeUses = new UnsafeHashMap<long, int>(corners, Allocator.Persistent);
                for (int corner = 0; corner < corners; corner++)
                {
                    long key = ClusterWeld.EdgeKey(weld.ClassOf[indices[corner]], weld.ClassOf[indices[NextCorner(corner)]]);
                    edgeUses.TryGetValue(key, out int uses);
                    edgeUses[key] = uses + 1;
                }

                // The border points, the outward edge normals at each point and the perimeter that moves (an edge
                // with one moving end counts half).
                var pointOf = new UnsafeHashMap<int, int>(64, Allocator.Persistent);
                var pointClass = new UnsafeList<int>(64, Allocator.Persistent);
                var first = new UnsafeList<float3>(64, Allocator.Persistent);
                var second = new UnsafeList<float3>(64, Allocator.Persistent);
                var normalCount = new UnsafeList<int>(64, Allocator.Persistent);
                float perimeter = 0f;
                for (int corner = 0; corner < corners; corner++)
                {
                    int next = NextCorner(corner);
                    int a = weld.ClassOf[indices[corner]];
                    int b = weld.ClassOf[indices[next]];
                    edgeUses.TryGetValue(ClusterWeld.EdgeKey(a, b), out int uses);
                    if (uses != 1) continue;

                    bool moveA = Locked[a] == 0;
                    bool moveB = Locked[b] == 0;
                    if (!moveA && !moveB) continue;

                    float3 start = weld.Positions[a];
                    float3 edge = weld.Positions[b] - start;
                    float3 toThird = weld.Positions[weld.ClassOf[indices[NextCorner(next)]]] - start;
                    // In the triangle plane, at right angles to the edge, away from the third corner.
                    float3 outward = math.normalizesafe(math.cross(edge, math.cross(edge, toThird)));
                    float length = math.length(edge);
                    if (length <= 0f || math.all(outward == 0f)) continue;

                    if (math.dot(outward, toThird) > 0f) outward = -outward;
                    perimeter += length * ((moveA ? 0.5f : 0f) + (moveB ? 0.5f : 0f));
                    if (moveA) AddNormal(a, outward, ref pointOf, ref pointClass, ref first, ref second, ref normalCount);
                    if (moveB) AddNormal(b, outward, ref pointOf, ref pointClass, ref first, ref second, ref normalCount);
                }

                // The offset of each point for distance 1: the mitre of its two edge normals, at most MaximumMitre.
                int points = pointClass.Length;
                var offsets = new UnsafeList<float3>(points + 1, Allocator.Persistent);
                for (int point = 0; point < points; point++)
                {
                    float3 mitre = first[point];
                    if (normalCount[point] > 1)
                    {
                        float denominator = 1f + math.dot(first[point], second[point]);
                        if (denominator > 1e-6f) mitre = (first[point] + second[point]) / denominator;
                    }
                    float mitreLength = math.length(mitre);
                    offsets.Add(mitreLength > MaximumMitre ? mitre * (MaximumMitre / mitreLength) : mitre);
                }
                var cornerPoint = new UnsafeList<int>(corners, Allocator.Persistent);
                for (int corner = 0; corner < corners; corner++)
                {
                    cornerPoint.Add(pointOf.TryGetValue(weld.ClassOf[indices[corner]], out int point) ? point : -1);
                }

                float3 low = weld.Position(original[0]);
                float3 high = low;
                for (int corner = 1; corner < original.Length; corner++)
                {
                    low = math.min(low, weld.Position(original[corner]));
                    high = math.max(high, weld.Position(original[corner]));
                }
                float longestOffset = 0f;
                for (int point = 0; point < points; point++)
                {
                    longestOffset = math.max(longestOffset, math.length(offsets[point]));
                }
                float radius = 0.5f * math.length(high - low);
                if (longestOffset > 0f) radius = math.min(radius, maximumMove / longestOffset);
                float distance = 0f;
                for (int step = 0; step < GrowSteps && perimeter > 0f; step++)
                {
                    float grown = MovedArea(indices, cornerPoint, offsets, distance, weld);
                    if (math.abs(targetArea - grown) <= targetArea * AreaTolerance) break;

                    distance = math.clamp(distance + (targetArea - grown) / perimeter, 0f, radius);
                }

                // The moving points and their vertices must fit the room of the group.
                var newClassOf = new UnsafeList<int>(points + 1, Allocator.Persistent);
                int moving = 0;
                for (int point = 0; point < points; point++)
                {
                    bool moves = distance > 0f && math.any(offsets[point] != 0f);
                    newClassOf.Add(moves ? block.z + moving : -1);
                    if (moves) moving++;
                }
                var vertexOf = new UnsafeHashMap<int, int>(64, Allocator.Persistent);
                for (int corner = 0; corner < corners && moving > 0; corner++)
                {
                    int point = cornerPoint[corner];
                    if (point >= 0 && newClassOf[point] >= 0) vertexOf.TryAdd(indices[corner], vertexOf.Count);
                }
                float largest = 0f;
                if (moving > 0 && moving <= block.w && vertexOf.Count <= block.y)
                {
                    for (int point = 0; point < points; point++)
                    {
                        if (newClassOf[point] < 0) continue;

                        float3 move = offsets[point] * distance;
                        Positions[newClassOf[point]] = Positions[pointClass[point]] + move;
                        largest = math.max(largest, math.length(move));
                    }
                    vertexOf.Clear();
                    int nextVertex = block.x;
                    for (int corner = 0; corner < corners; corner++)
                    {
                        int point = cornerPoint[corner];
                        if (point < 0 || newClassOf[point] < 0) continue;

                        int vertex = indices[corner];
                        if (!vertexOf.TryGetValue(vertex, out int added))
                        {
                            added = nextVertex++;
                            vertexOf.Add(vertex, added);
                            ClassOf[added] = newClassOf[point];
                            VertexOrigin[added] = vertex;
                            for (int attribute = 0; attribute < Layout.Stride && Attributes.Length > 0; attribute++)
                            {
                                Attributes[added * Layout.Stride + attribute] = Attributes[vertex * Layout.Stride + attribute];
                            }
                        }
                        indices[corner] = added;
                    }
                    GroupNewVertices[group] = nextVertex - block.x;
                    GroupNewClasses[group] = moving;
                }

                vertexOf.Dispose();
                newClassOf.Dispose();
                cornerPoint.Dispose();
                offsets.Dispose();
                normalCount.Dispose();
                second.Dispose();
                first.Dispose();
                pointClass.Dispose();
                pointOf.Dispose();
                edgeUses.Dispose();
                return largest;
            }

            // Adds an outward edge normal to the border point of a class (a new point for a new class).
            private static void AddNormal(int positionClass, float3 normal, ref UnsafeHashMap<int, int> pointOf,
                ref UnsafeList<int> pointClass, ref UnsafeList<float3> first, ref UnsafeList<float3> second,
                ref UnsafeList<int> normalCount)
            {
                if (!pointOf.TryGetValue(positionClass, out int point))
                {
                    point = pointClass.Length;
                    pointOf.Add(positionClass, point);
                    pointClass.Add(positionClass);
                    first.Add(normal);
                    second.Add(float3.zero);
                    normalCount.Add(1);
                    return;
                }
                // A point on more than two border edges (two border loops touch) adds the others to the first normal.
                if (normalCount[point] == 1)
                {
                    second[point] = normal;
                }
                else
                {
                    first[point] = first[point] + normal;
                }
                normalCount[point] = normalCount[point] + 1;
            }

            // The area of the triangles with the border points moved by the distance.
            private static float MovedArea(in UnsafeList<int> indices, in UnsafeList<int> cornerPoint,
                in UnsafeList<float3> offsets, float distance, in ClusterWeldView weld)
            {
                float area = 0f;
                for (int corner = 0; corner + 2 < indices.Length; corner += 3)
                {
                    float3 a = MovedPosition(indices, cornerPoint, offsets, distance, weld, corner);
                    float3 b = MovedPosition(indices, cornerPoint, offsets, distance, weld, corner + 1);
                    float3 c = MovedPosition(indices, cornerPoint, offsets, distance, weld, corner + 2);
                    area += 0.5f * math.length(math.cross(b - a, c - a));
                }
                return area;
            }

            private static float3 MovedPosition(in UnsafeList<int> indices, in UnsafeList<int> cornerPoint,
                in UnsafeList<float3> offsets, float distance, in ClusterWeldView weld, int corner)
            {
                float3 position = weld.Position(indices[corner]);
                int point = cornerPoint[corner];
                return point >= 0 ? position + offsets[point] * distance : position;
            }

            // The next corner of the same triangle.
            private static int NextCorner(int corner)
            {
                return corner - corner % 3 + (corner + 1) % 3;
            }

            private static float Area(in UnsafeList<int> indices, in ClusterWeldView weld)
            {
                float area = 0f;
                for (int corner = 0; corner + 2 < indices.Length; corner += 3)
                {
                    float3 a = weld.Position(indices[corner]);
                    area += 0.5f * math.length(math.cross(weld.Position(indices[corner + 1]) - a,
                        weld.Position(indices[corner + 2]) - a));
                }
                return area;
            }

            // The card of a triangle whose three vertices are on one card, or -1.
            private int TriangleCard(in UnsafeList<int> indices, int triangle)
            {
                int card = VertexCard(indices[triangle * 3]);
                if (card < 0) return -1;

                return VertexCard(indices[triangle * 3 + 1]) == card && VertexCard(indices[triangle * 3 + 2]) == card ?
                    card : -1;
            }

            // The card of a vertex; a new vertex of a quadric or Preserve Area level takes the card of its origin.
            private int VertexCard(int vertex)
            {
                return CardOf(CardOfVertex, VertexOrigin, vertex);
            }

            // The card level of a vertex (CardLevelOfVertex), through its origin as VertexCard, or -1.
            private int VertexCardLevel(int vertex)
            {
                int source = SourceVertexOf(vertex, CardOfVertex.Length, VertexOrigin);
                return source >= 0 && source < CardLevelOfVertex.Length ? CardLevelOfVertex[source] : -1;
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

        // Preserve Area: the room of each group of a level for new vertices and classes. A group can move only the
        // unlocked classes on the mesh border of its input, so its room is the count of those classes and of their
        // vertices. Groups take their room in order. A group gets no room when the room of the build is used up.
        [BurstCompile(CompileSynchronously = true)]
        private struct ReserveJob : IJob
        {
            [ReadOnly] public NativeArray<int> Indices;
            [ReadOnly] public NativeArray<int> ClusterIndexStart;
            [ReadOnly] public NativeArray<int> ClusterTriangleCount;
            [ReadOnly] public NativeArray<int> GroupMembers;
            [ReadOnly] public NativeArray<int> GroupStart;
            [ReadOnly] public NativeArray<int> ClassOf;
            [ReadOnly] public NativeArray<byte> Locked;
            [ReadOnly] public NativeArray<byte> OpenClasses;
            // The stamps count each vertex and class once in a group (AreaData).
            public NativeArray<int> VertexStamp;
            public NativeArray<int> ClassStamp;
            public NativeArray<int> State;
            public NativeArray<int4> Blocks;
            // The quadric simplifier can move every unlocked class (Preserve Area moves only the open border).
            public bool AllClasses;

            public void Execute()
            {
                int nextVertex = State[0];
                int nextClass = State[2];
                int stamp = State[4];
                for (int group = 0; group < GroupStart.Length - 1; group++)
                {
                    stamp++;
                    int vertices = 0;
                    int classes = 0;
                    for (int member = GroupStart[group]; member < GroupStart[group + 1]; member++)
                    {
                        int cluster = GroupMembers[member];
                        int start = ClusterIndexStart[cluster];
                        int end = start + ClusterTriangleCount[cluster] * 3;
                        for (int index = start; index < end; index++)
                        {
                            int vertex = Indices[index];
                            int positionClass = ClassOf[vertex];
                            if (Locked[positionClass] != 0 || (!AllClasses && OpenClasses[positionClass] == 0)) continue;

                            if (VertexStamp[vertex] != stamp)
                            {
                                VertexStamp[vertex] = stamp;
                                vertices++;
                            }
                            if (ClassStamp[positionClass] != stamp)
                            {
                                ClassStamp[positionClass] = stamp;
                                classes++;
                            }
                        }
                    }
                    bool fits = vertices > 0 && nextVertex + vertices <= State[1] && nextClass + classes <= State[3];
                    Blocks[group] = fits ? new int4(nextVertex, vertices, nextClass, classes) : new int4(nextVertex, 0,
                        nextClass, 0);
                    if (!fits) continue;

                    nextVertex += vertices;
                    nextClass += classes;
                }
                State[0] = nextVertex;
                State[2] = nextClass;
                State[4] = stamp;
            }
        }

        // Preserve Area: keeps the new vertices that the hierarchy uses, in vertex order, and renumbers them directly
        // after the source vertices. Writes the source vertex (through the new vertices of finer levels) and the position
        // of each kept vertex.
        [BurstCompile(CompileSynchronously = true)]
        private struct CompactJob : IJob
        {
            public NativeArray<int> Indices;
            [ReadOnly] public NativeArray<int> ClassOf;
            [ReadOnly] public NativeArray<float3> ClassPositions;
            [ReadOnly] public NativeArray<int> VertexOrigin;
            [ReadOnly] public NativeArray<float> Attributes;
            public int Stride;
            public int SourceVertices;
            // The end of the vertices that groups reserved.
            public int VertexEnd;
            public NativeList<int> Origins;
            public NativeList<float3> Positions;
            public NativeList<float> ExtraAttributes;

            public void Execute()
            {
                int count = VertexEnd - SourceVertices;
                // The new index of each new vertex, -1 when no index uses it.
                var newIndex = new UnsafeList<int>(count + 1, Allocator.Persistent);
                var root = new UnsafeList<int>(count + 1, Allocator.Persistent);
                for (int vertex = 0; vertex < count; vertex++)
                {
                    newIndex.Add(-1);
                    // A new vertex comes from a vertex of an earlier block (a smaller index).
                    int origin = ClassOf[SourceVertices + vertex] >= 0 ? VertexOrigin[SourceVertices + vertex] : -1;
                    root.Add(origin >= SourceVertices ? root[origin - SourceVertices] : origin);
                }
                for (int index = 0; index < Indices.Length; index++)
                {
                    int vertex = Indices[index];
                    if (vertex >= SourceVertices) newIndex[vertex - SourceVertices] = 0;
                }
                for (int vertex = 0; vertex < count; vertex++)
                {
                    if (newIndex[vertex] < 0) continue;

                    newIndex[vertex] = SourceVertices + Origins.Length;
                    Origins.Add(root[vertex]);
                    Positions.Add(ClassPositions[ClassOf[SourceVertices + vertex]]);
                    for (int attribute = 0; attribute < Stride; attribute++)
                    {
                        ExtraAttributes.Add(Attributes[(SourceVertices + vertex) * Stride + attribute]);
                    }
                }
                for (int index = 0; index < Indices.Length; index++)
                {
                    int vertex = Indices[index];
                    if (vertex >= SourceVertices) Indices[index] = newIndex[vertex - SourceVertices];
                }
                root.Dispose();
                newIndex.Dispose();
            }
        }

        // Voxel groups (GroupBricks): 8 to 32 voxel clusters, as Nanite MinGroupSize and MaxGroupSize, merged with neighbours
        // up to 16 places apart in Morton order (as Nanite).
        private const int VoxelGroupMinimum = 8;
        private const int VoxelGroupMaximum = 32;
        private const int VoxelGroupSearch = 16;
        // The group sizes of Unreal Nanite (ClusterDAG.cpp MinGroupSize, MaxGroupSize) for quadric builds.
        private const int NaniteMinGroup = 8;
        private const int NaniteMaxGroup = 32;

        // Measurement tooling (editor only, for comparisons of builds with Unreal Nanite reference data). When not null,
        // each voxel decision of a brick build adds one row: level, clusters, triangles, unique group vertices, sum of the
        // cluster vertex counts, area, child error, group error, simplified (1 or 0), triangle error, voxel decision
        // size, voxel count, took voxels (1 or 0), share of the group triangles with material slot 0.
        public static List<float[]> RecordVoxelDecisions;

        /// <summary>
        /// Measurement tooling: called with the name of each build phase as it starts (setup, level 0, each level, the
        /// compaction, the encode of VgMeshBuilder), so a memory sampler can match its samples to the phases. Null when
        /// unused.
        /// </summary>
        public static Action<string> PhaseHook;

        /// <summary>
        /// The cancellation of the builds on this thread: a background build (VgMeshCache) sets it, and the build stops
        /// with an OperationCanceledException at the next level. The builds of other threads never see it.
        /// </summary>
        [ThreadStatic] internal static System.Threading.CancellationToken Cancellation;

        /// <summary>The phase report of the builds on this thread (a background build shows it as its progress).</summary>
        [ThreadStatic] internal static Action<string> ThreadPhase;

        // Reports a phase to the diagnostics hook and to the build of this thread.
        internal static void Phase(string phase)
        {
            PhaseHook?.Invoke(phase);
            ThreadPhase?.Invoke(phase);
        }

        // Measurement tooling: the METIS random seed of every partition (ClusterPartitioner.MetisSeedForTest), to
        // measure the spread of other equal-quality partitions. 0 keeps the METIS default.
        public static int MetisSeedForTest
        {
            get => ClusterPartitioner.MetisSeedForTest;
            set => ClusterPartitioner.MetisSeedForTest = value;
        }

        // The growth of a voxel edge in each step of a voxel size search (as Nanite: x1.1, so the voxels are about as
        // large as the error allows).
        private const float VoxelGrowth = 1.1f;
        // A voxel group takes at most this share of its member voxels (Nanite: 0.75 x the group vertices, which are the
        // voxels of voxel clusters).
        private const float VoxelGroupShare = 0.75f;

        // Occupied tiles of one count at most, and tile and triangle pairs at most, so a fine edge stays bounded.
        private const int MaximumTiles = 32768;
        private const int MaximumPairs = 1 << 22;
        // The steps of one voxel size search at most: x1.1 steps over 2^24 (as 24 doublings).
        private const int VoxelSearchSteps = 175;

        // The next voxel edge of a search: VoxelGrowth times larger, rounded up to whole grid steps (unit), at least one
        // step larger.
        private static float GrowEdge(float edge, float unit)
        {
            return math.max(math.ceil(edge * VoxelGrowth / unit), math.round(edge / unit) + 1f) * unit;
        }

        // One tile (a brick of BrickSize voxels on the grid of BrickSize voxel edges) and one triangle (its first corner)
        // that touches it. Sorted by tile (z, y, x), then corner, so the bricks have a fixed order.
        private struct TilePair : IComparable<TilePair>
        {
            public int3 Tile;
            public int Corner;

            public int CompareTo(TilePair other)
            {
                if (Tile.z != other.Tile.z) return Tile.z.CompareTo(other.Tile.z);
                if (Tile.y != other.Tile.y) return Tile.y.CompareTo(other.Tile.y);
                if (Tile.x != other.Tile.x) return Tile.x.CompareTo(other.Tile.x);
                return Corner.CompareTo(other.Corner);
            }
        }

        // The tiles that the triangles of the members touch at an edge (the tiles of each triangle box), sorted. Returns
        // the tile count, or int.MaxValue past MaximumTiles or MaximumPairs (pairs is then empty).
        private static int CollectTiles(NativeArray<BrickMember> members, int memberStart, int memberCount,
            NativeArray<int> indices, NativeArray<float3> positions, float edge, ref NativeList<TilePair> pairs)
        {
            pairs.Clear();
            float tile = edge * VgMeshData.BrickSize;
            for (int member = memberStart; member < memberStart + memberCount; member++)
            {
                BrickMember part = members[member];
                for (int triangle = 0; triangle < part.Count; triangle++)
                {
                    int corner = part.Start + triangle * 3;
                    float3 a = positions[indices[corner]];
                    float3 b = positions[indices[corner + 1]];
                    float3 c = positions[indices[corner + 2]];
                    var first = (int3)math.floor(math.min(a, math.min(b, c)) / tile);
                    var last = (int3)math.floor(math.max(a, math.max(b, c)) / tile);
                    int3 span = last - first + 1;
                    if ((long)span.x * span.y * span.z + pairs.Length > MaximumPairs)
                    {
                        pairs.Clear();
                        return int.MaxValue;
                    }
                    for (int z = first.z; z <= last.z; z++)
                    {
                        for (int y = first.y; y <= last.y; y++)
                        {
                            for (int x = first.x; x <= last.x; x++)
                            {
                                pairs.Add(new TilePair { Tile = new int3(x, y, z), Corner = corner });
                            }
                        }
                    }
                }
            }
            pairs.Sort();
            int tiles = 0;
            for (int index = 0; index < pairs.Length; index++)
            {
                if (index == 0 || math.any(pairs[index].Tile != pairs[index - 1].Tile)) tiles++;
            }
            if (tiles <= MaximumTiles) return tiles;

            pairs.Clear();
            return int.MaxValue;
        }

        // One member voxel of a group of bricks (its member and its index in the voxels) and the cell or tile of its parent
        // voxel. Sorted by tile (z, y, x), then voxel, so the bricks have a fixed order.
        private struct VoxelPair : IComparable<VoxelPair>
        {
            public int3 Tile;
            public int Member;
            public int Voxel;
            // The parent voxel; Expanded: the box of the member voxel overlaps it, but its centre is in another voxel.
            public int3 Cell;
            public bool Expanded;

            public int CompareTo(VoxelPair other)
            {
                if (Tile.z != other.Tile.z) return Tile.z.CompareTo(other.Tile.z);
                if (Tile.y != other.Tile.y) return Tile.y.CompareTo(other.Tile.y);
                if (Tile.x != other.Tile.x) return Tile.x.CompareTo(other.Tile.x);
                // Member voxels before removed voxels (Member -1) and box candidates, so these only fill an empty voxel.
                bool extra = Member < 0 || Expanded;
                bool otherExtra = other.Member < 0 || other.Expanded;
                if (extra != otherExtra) return extra ? 1 : -1;
                if (Voxel != other.Voxel) return Voxel.CompareTo(other.Voxel);
                if (Member != other.Member) return Member.CompareTo(other.Member);
                if (Cell.z != other.Cell.z) return Cell.z.CompareTo(other.Cell.z);
                if (Cell.y != other.Cell.y) return Cell.y.CompareTo(other.Cell.y);
                return Cell.x.CompareTo(other.Cell.x);
            }
        }

        // The vertex values of the bricks (ClusterBrickInput.VertexValues). Only the source vertices have values: a new
        // vertex of a quadric or Preserve Area level has the values of its source vertex (SourceVertexOf).
        private readonly struct VertexValueData
        {
            [ReadOnly] public readonly NativeArray<float4> Values;
            [ReadOnly] private readonly NativeArray<int> _origin;
            private readonly int _sourceVertices;

            public VertexValueData(NativeArray<float4> values, NativeArray<int> origin, int sourceVertices)
            {
                Values = values;
                _origin = origin;
                _sourceVertices = sourceVertices;
            }

            public int3 SourceOf(int3 vertices)
            {
                return new int3(SourceVertexOf(vertices.x, _sourceVertices, _origin),
                    SourceVertexOf(vertices.y, _sourceVertices, _origin),
                    SourceVertexOf(vertices.z, _sourceVertices, _origin));
            }
        }

        // Adds the triangles of one tile (pairs start to before end).
        private static void AddTilePairTriangles(ref ClusterVoxelizer voxelizer, NativeArray<float3> positions,
            in VertexValueData vertexValues, NativeArray<int> indices, NativeArray<int> materials,
            in NativeList<TilePair> pairs, int start, int end)
        {
            for (int index = start; index < end; index++)
            {
                int corner = pairs[index].Corner;
                var vertices = new int3(indices[corner], indices[corner + 1], indices[corner + 2]);
                voxelizer.AddTriangle(positions, vertexValues.Values, vertices, vertexValues.SourceOf(vertices),
                    materials[corner / 3]);
            }
        }

        // The voxels that the coverage pruning keeps for the triangles of the members at an edge (the tiles that they
        // touch): the coverage sum of the touched voxels, rounded up (as Nanite, whose pruning keeps that many solid
        // voxels). int.MaxValue past the tile limits. The count stops when it passes stopAt.
        private static int CountCovered(ref ClusterVoxelizer voxelizer, NativeArray<BrickMember> members,
            int memberStart, int memberCount, NativeArray<int> indices, NativeArray<int> materials,
            NativeArray<float3> positions, in VertexValueData vertexValues, float edge, int stopAt,
            in ClusterRayScene scene, in ClusterCoverageRays rays, in RayCache cache)
        {
            var pairs = new NativeList<TilePair>(1024, Allocator.Temp);
            int count = 0;
            if (CollectTiles(members, memberStart, memberCount, indices, positions, edge, ref pairs) == int.MaxValue)
            {
                count = int.MaxValue;
            }
            float coverage = 0f;
            for (int start = 0; start < pairs.Length && count <= stopAt;)
            {
                int end = start + 1;
                while (end < pairs.Length && math.all(pairs[end].Tile == pairs[start].Tile)) end++;
                voxelizer.Begin((float3)pairs[start].Tile * (edge * VgMeshData.BrickSize), edge);
                AddTilePairTriangles(ref voxelizer, positions, vertexValues, indices, materials, pairs, start, end);
                for (int voxel = 0; voxel < VgMeshData.BrickVoxels; voxel++)
                {
                    if (!voxelizer.Occupied(voxel)) continue;

                    float3 low = voxelizer.VoxelMin(voxel);
                    coverage += cache.Coverage(scene, rays, low, edge, (int3)math.round(low / edge),
                        ref voxelizer.RayItems, ref voxelizer.CacheMissed);
                }
                count = (int)math.ceil(coverage);
                start = end;
            }
            pairs.Dispose();
            return count;
        }

        // The Nanite voxel rule (USER 12-02, as UE 5.8 FClusterDAG::ReduceGroup, which voxelizes, counts and grows the
        // voxel size until the voxels fit): for each group, the smallest voxel edge from its start edge (doubling, the
        // brick grid) whose occupied voxels fit its target voxels while the edge stays below its error limit (the
        // triangle error). Infinity when no edge fits.
        [BurstCompile(CompileSynchronously = true)]
        private struct VoxelSizeJob : IJobParallelFor
        {
            [ReadOnly] public NativeArray<BrickMember> Members;
            // The first entry of each group in Members, and one more entry than groups.
            [ReadOnly] public NativeArray<int> GroupMemberStart;
            [ReadOnly] public NativeArray<int> Indices;
            [ReadOnly] public NativeArray<int> Materials;
            [ReadOnly] public NativeArray<float3> Positions;
            public VertexValueData VertexValues;
            public int Channels;
            public int MaterialCount;
            [ReadOnly] public NativeArray<float> StartEdge;
            // naniteSizes (VoxelSizes): the unrounded start size of each group, grown by VoxelGrowth.
            [ReadOnly] public NativeArray<float> StartSize;
            public bool NaniteSizes;
            [ReadOnly] public NativeArray<float> TargetVoxels;
            [ReadOnly] public NativeArray<float> ErrorLimit;
            // The grid step: voxel edges are whole steps.
            public float Unit;
            public ClusterRayScene Scene;
            public ClusterCoverageRays Rays;
            public NativeArray<float> Edge;
            public NativeArray<int> Count;
            // The decision size of each group: the unrounded size with NaniteSizes, else the edge.
            public NativeArray<float> Size;

            public void Execute(int group)
            {
                Edge[group] = float.PositiveInfinity;
                Count[group] = 0;
                Size[group] = float.PositiveInfinity;
                if (NaniteSizes)
                {
                    ExecuteNanite(group);
                    return;
                }
                float edge = StartEdge[group];
                if (!(edge < ErrorLimit[group])) return;

                var voxelizer = new ClusterVoxelizer(Channels, MaterialCount, Allocator.Temp);
                int target = (int)math.min(int.MaxValue / 2, TargetVoxels[group]);
                int start = GroupMemberStart[group];
                int count = GroupMemberStart[group + 1] - start;
                int steps = VoxelSearchSteps;
                for (int step = 0; step < steps && edge < ErrorLimit[group]; step++)
                {
                    int voxels = CountCovered(ref voxelizer, Members, start, count, Indices, Materials, Positions,
                        VertexValues, edge, target, Scene, Rays, default);
                    if (voxels <= target)
                    {
                        Edge[group] = edge;
                        Count[group] = voxels;
                        Size[group] = edge;
                        break;
                    }
                    edge = GrowEdge(edge, Unit);
                }
                voxelizer.Dispose();
            }

            // UE 5.8 ReduceGroup: while the size is below the triangle error, voxelize at it (here at the nearest grid
            // step; a step that repeats the last edge is not counted again) and keep it when the voxels fit, else grow
            // it by VoxelGrowth.
            private void ExecuteNanite(int group)
            {
                float size = StartSize[group];
                if (!(size < ErrorLimit[group])) return;

                var voxelizer = new ClusterVoxelizer(Channels, MaterialCount, Allocator.Temp);
                int target = (int)math.min(int.MaxValue / 2, TargetVoxels[group]);
                int start = GroupMemberStart[group];
                int count = GroupMemberStart[group + 1] - start;
                float previousEdge = 0f;
                for (int step = 0; step < VoxelSearchSteps && size < ErrorLimit[group]; step++)
                {
                    float edge = math.max(math.round(size / Unit), 1f) * Unit;
                    if (edge > previousEdge)
                    {
                        previousEdge = edge;
                        int voxels = CountCovered(ref voxelizer, Members, start, count, Indices, Materials, Positions,
                            VertexValues, edge, target, Scene, Rays, default);
                        if (voxels <= target)
                        {
                            Edge[group] = edge;
                            Count[group] = voxels;
                            Size[group] = size;
                            break;
                        }
                    }
                    size *= VoxelGrowth;
                }
                voxelizer.Dispose();
            }
        }

        // Voxelizes one pending group. Bricks that merge: from the start edge, the first doubling whose occupied voxels fit
        // the budget, with a brick for each tile that the member voxels touch (sparse, as Nanite). Triangles: the finest
        // power-of-two voxel edge (down to the target edge) whose occupied voxels stay within the budget, with a brick
        // for each tile that the triangles touch (sparse, as Nanite voxel bricks); the coarsest placement when no finer
        // edge fits. Writes the bricks and their voxels at the task output range.
        [BurstCompile(CompileSynchronously = true)]
        private struct BrickJob : IJobParallelFor
        {

            [ReadOnly] public NativeArray<BrickTask> Tasks;
            [ReadOnly] public NativeArray<BrickMember> Members;
            [ReadOnly] public NativeArray<int> Indices;
            [ReadOnly] public NativeArray<int> Materials;
            [ReadOnly] public NativeArray<float3> Positions;
            public VertexValueData VertexValues;
            [ReadOnly] public NativeArray<BrickVoxel> Voxels;
            [ReadOnly] public NativeArray<float4> VoxelValues;
            public int Channels;
            public int MaterialCount;
            public float MinimumEdge;
            public ClusterRayScene Scene;
            public ClusterCoverageRays Rays;
            // The removed voxels of the members of the tasks of bricks (BrickTask.ExtraStart), the source triangles
            // (the attributes of a candidate without member voxels) and the removed voxels of each task.
            [ReadOnly] public NativeArray<float4> Extras;
            [ReadOnly] public NativeArray<int> SourceIndices;
            [ReadOnly] public NativeArray<int> SourceMaterials;
            public NativeQueue<RemovedVoxel>.ParallelWriter OutRemoved;
            [NativeDisableParallelForRestriction] public NativeArray<BrickVoxel> OutVoxels;
            [NativeDisableParallelForRestriction] public NativeArray<float4> OutValues;
            [NativeDisableParallelForRestriction] public NativeArray<BrickHeader> OutBricks;
            [NativeDisableParallelForRestriction] public NativeArray<int> OutBrickCount;
            // The ray samples of the level (RayCache) and the tasks of this round: a task whose queries were not all in
            // the cache sets OutMissed and writes nothing.
            public RayCache Cache;
            [ReadOnly] public NativeArray<int> RoundTasks;
            [NativeDisableParallelForRestriction] public NativeArray<byte> OutMissed;

            public void Execute(int roundIndex)
            {
                int taskIndex = RoundTasks[roundIndex];
                BrickTask task = Tasks[taskIndex];
                var voxelizer = new ClusterVoxelizer(Channels, MaterialCount, Allocator.Temp);
                var collected = new CollectedVoxels(Channels);
                if (task.TriangleMembers > 0)
                {
                    ExecuteMixed(taskIndex, task, ref voxelizer, ref collected);
                }
                else if (task.FromBricks)
                {
                    var pairs = new NativeList<VoxelPair>(1024, Allocator.Temp);
                    float edge = task.Edge;
                    // Voxels on two sides of a grid plane never share a voxel: past the size of the box, a larger
                    // edge cannot remove them.
                    float span = math.cmax(task.BoxMax - task.BoxMin);
                    for (int step = 0; step < VoxelSearchSteps && edge < span; step++)
                    {
                        int covered = CountVoxelCoverage(ref voxelizer, task, edge, ref pairs);
                        // A missed sample stops the task at this decision (RayCache): the next round has it.
                        if (voxelizer.CacheMissed || covered <= task.Budget) break;

                        edge = GrowEdge(edge, MinimumEdge);
                    }
                    // The brick cap of Nanite (UE 5.8 ReduceGroup, GetMaxParents): at most ceil(member bricks / 256) x 128
                    // bricks, so each voxel level halves its bricks. The voxel count above is an estimate (the coverage
                    // sum); the bricks count only after the pruning, so the edge grows until the kept voxels fit.
                    int brickCap = (task.MemberCount + 2 * task.ClusterBricks - 1) / (2 * task.ClusterBricks) *
                        task.ClusterBricks;
                    for (int step = 0; !voxelizer.CacheMissed; step++)
                    {
                        CollectFromBricks(task, edge, ref voxelizer, ref collected, ref pairs);
                        if (voxelizer.CacheMissed) break;

                        PruneByCoverage(ref collected, Channels, (uint)taskIndex);
                        if (PackedBricks(collected) <= brickCap || step >= VoxelSearchSteps || edge >= span) break;

                        collected.Clear();
                        edge = GrowEdge(edge, MinimumEdge);
                    }
                    pairs.Dispose();
                }
                else
                {
                    // The voxel size search of the groups (VoxelSizeJob) already counted the coverage at the class edge,
                    // so the class starts there. Without a class edge: the finest edge from the coarsest placement whose
                    // coverage fits the budget.
                    float edge = task.Edge;
                    if (task.TargetEdge >= MinimumEdge && task.TargetEdge < task.Edge)
                    {
                        edge = task.TargetEdge;
                    }
                    else
                    {
                        while (edge > task.TargetEdge && edge * 0.5f >= MinimumEdge)
                        {
                            int covered = CountTiled(ref voxelizer, task, edge * 0.5f);
                            if (voxelizer.CacheMissed || covered > task.Budget) break;

                            edge *= 0.5f;
                        }
                    }
                    if (voxelizer.CacheMissed)
                    {
                        // The next round continues from this decision.
                    }
                    else if (edge == task.Edge)
                    {
                        voxelizer.Begin(task.Origin, task.Edge);
                        AddMemberTriangles(ref voxelizer, task);
                        Collect(ref voxelizer, ref collected);
                    }
                    else
                    {
                        var pairs = new NativeList<TilePair>(1024, Allocator.Temp);
                        TouchedTiles(task, edge, ref pairs);
                        for (int start = 0; start < pairs.Length;)
                        {
                            int end = start + 1;
                            while (end < pairs.Length && math.all(pairs[end].Tile == pairs[start].Tile)) end++;
                            voxelizer.Begin((float3)pairs[start].Tile * (edge * VgMeshData.BrickSize), edge);
                            AddTileTriangles(ref voxelizer, pairs, start, end);
                            Collect(ref voxelizer, ref collected);
                            start = end;
                        }
                        pairs.Dispose();
                    }
                }
                if (!task.FromBricks && task.TriangleMembers == 0) PruneByCoverage(ref collected, Channels, (uint)taskIndex);
                if (voxelizer.CacheMissed)
                {
                    OutMissed[taskIndex] = 1;
                    collected.Dispose();
                    voxelizer.Dispose();
                    return;
                }
                for (int item = 0; item < collected.Cells.Length; item++)
                {
                    if (collected.Kept[item]) continue;

                    OutRemoved.Enqueue(new RemovedVoxel
                    {
                        Task = taskIndex,
                        Centre = ((float3)collected.Cells[item] + 0.5f) * collected.Edge,
                        Edge = collected.Edge
                    });
                }
                OutBrickCount[taskIndex] = WriteCollected(task, collected);
                collected.Dispose();
                voxelizer.Dispose();
            }

            // A mixed group (AddMixedGroup): from the start edge, each step voxelizes the triangle members and the
            // voxel members together, prunes by coverage, and stops when the kept voxels fit the budget and the packed
            // bricks fit the brick cap (as Nanite ReduceGroup), else grows the edge by VoxelGrowth. A step whose tiles
            // pass the tile limits grows without a check.
            private void ExecuteMixed(int taskIndex, in BrickTask task, ref ClusterVoxelizer voxelizer,
                ref CollectedVoxels collected)
            {
                var tilePairs = new NativeList<TilePair>(1024, Allocator.Temp);
                var voxelPairs = new NativeList<VoxelPair>(1024, Allocator.Temp);
                // The voxel members (bricks) after the triangle members.
                BrickTask voxelTask = task;
                voxelTask.MemberStart = task.MemberStart + task.TriangleMembers;
                voxelTask.MemberCount = task.MemberCount - task.TriangleMembers;
                float edge = task.Edge;
                float span = math.cmax(task.BoxMax - task.BoxMin);
                for (int step = 0;; step++)
                {
                    collected.Clear();
                    bool collectedAll = CollectTiles(Members, task.MemberStart, task.TriangleMembers, Indices, Positions,
                        edge, ref tilePairs) != int.MaxValue;
                    if (collectedAll)
                    {
                        CollectVoxelPairs(voxelTask, edge, VgMeshData.BrickSize, ref voxelPairs);
                        CollectMixedTiles(edge, tilePairs, voxelPairs, ref voxelizer, ref collected);
                        if (voxelizer.CacheMissed) break;

                        PruneByCoverage(ref collected, Channels, (uint)taskIndex);
                        int kept = 0;
                        for (int item = 0; item < collected.Kept.Length; item++)
                        {
                            if (collected.Kept[item]) kept++;
                        }
                        if (kept <= task.Budget && PackedBricks(collected) <= task.BrickCap) break;
                    }
                    if (collectedAll && (step >= VoxelSearchSteps || edge >= span)) break;

                    edge = GrowEdge(edge, MinimumEdge);
                }
                voxelPairs.Dispose();
                tilePairs.Dispose();
            }

            // The tiles of a mixed step in order (z, y, x): for each tile, the triangles that touch it, then the member
            // voxels and the other candidates of its parent voxels.
            private void CollectMixedTiles(float edge, in NativeList<TilePair> tilePairs,
                in NativeList<VoxelPair> voxelPairs, ref ClusterVoxelizer voxelizer, ref CollectedVoxels collected)
            {
                int triangle = 0, voxel = 0;
                while (triangle < tilePairs.Length || voxel < voxelPairs.Length)
                {
                    int3 tile = triangle >= tilePairs.Length ? voxelPairs[voxel].Tile :
                        voxel >= voxelPairs.Length || TileBefore(tilePairs[triangle].Tile, voxelPairs[voxel].Tile) ?
                            tilePairs[triangle].Tile : voxelPairs[voxel].Tile;
                    voxelizer.Begin((float3)tile * (edge * VgMeshData.BrickSize), edge);
                    int triangleEnd = triangle;
                    while (triangleEnd < tilePairs.Length && math.all(tilePairs[triangleEnd].Tile == tile)) triangleEnd++;
                    AddTileTriangles(ref voxelizer, tilePairs, triangle, triangleEnd);
                    int voxelEnd = voxel;
                    while (voxelEnd < voxelPairs.Length && math.all(voxelPairs[voxelEnd].Tile == tile))
                    {
                        AddMemberVoxel(ref voxelizer, voxelPairs[voxelEnd]);
                        voxelEnd++;
                    }
                    Collect(ref voxelizer, ref collected);
                    triangle = triangleEnd;
                    voxel = voxelEnd;
                }
            }

            // True when tile a comes before tile b in the order of the pairs (z, y, x).
            private static bool TileBefore(int3 a, int3 b)
            {
                if (a.z != b.z) return a.z < b.z;
                if (a.y != b.y) return a.y < b.y;
                return a.x < b.x;
            }

            // The candidates of the parent voxels at an edge (member voxels, the boxes of the member voxels and the removed
            // voxels): one brick when the box fits one brick at the edge (its corner on the voxel grid), else a brick for
            // each tile.
            private void CollectFromBricks(in BrickTask task, float edge, ref ClusterVoxelizer voxelizer,
                ref CollectedVoxels collected, ref NativeList<VoxelPair> pairs)
            {
                ClusterVoxelizer.Place(task.BoxMin, task.BoxMax, edge, out float3 origin, out float placed);
                if (placed == edge)
                {
                    pairs.Clear();
                    voxelizer.Begin(origin, edge);
                    for (int member = task.MemberStart; member < task.MemberStart + task.MemberCount; member++)
                    {
                        BrickMember part = Members[member];
                        for (int voxel = part.Start; voxel < part.Start + part.Count; voxel++)
                        {
                            AddMemberVoxel(ref voxelizer, new VoxelPair { Member = member, Voxel = voxel });
                        }
                    }
                    for (int member = task.MemberStart; member < task.MemberStart + task.MemberCount; member++)
                    {
                        BrickMember part = Members[member];
                        for (int voxel = part.Start; voxel < part.Start + part.Count; voxel++)
                        {
                            AddBoxCandidates(ref voxelizer, VoxelCenter(part, voxel), part.Edge);
                        }
                    }
                    for (int extra = task.ExtraStart; extra < task.ExtraStart + task.ExtraCount; extra++)
                    {
                        AddBoxCandidates(ref voxelizer, Extras[extra].xyz, Extras[extra].w);
                    }
                    Collect(ref voxelizer, ref collected);
                    return;
                }
                CollectVoxelPairs(task, edge, VgMeshData.BrickSize, ref pairs);
                for (int start = 0; start < pairs.Length;)
                {
                    int end = start + 1;
                    while (end < pairs.Length && math.all(pairs[end].Tile == pairs[start].Tile)) end++;
                    voxelizer.Begin((float3)pairs[start].Tile * (edge * VgMeshData.BrickSize), edge);
                    for (int index = start; index < end; index++)
                    {
                        AddMemberVoxel(ref voxelizer, pairs[index]);
                    }
                    Collect(ref voxelizer, ref collected);
                    start = end;
                }
            }

            // The bricks of the kept voxels after the pruning (PackBricks).
            private static int PackedBricks(in CollectedVoxels collected)
            {
                var lows = new NativeList<int3>(16, Allocator.Temp);
                var starts = new NativeList<int>(16, Allocator.Temp);
                var items = new NativeList<int>(collected.Cells.Length, Allocator.Temp);
                int count = PackBricks(collected, ref lows, ref starts, ref items);
                items.Dispose();
                starts.Dispose();
                lows.Dispose();
                return count;
            }

            // Puts the kept voxels into bricks as Unreal Nanite does (UE 5.8 FCluster::VoxelsToBricks, method only): the
            // blocks of the voxel grid (cells with the same cell & ~3) with kept voxels, for each material, in the order
            // material, z, y, x. A brick starts at the smallest cell of the voxels left in its block on each axis and
            // takes all voxels left of that material in the 4 x 4 x 4 window from there. So a brick can start at any
            // voxel, and neighbor blocks share bricks. Writes the low cell of each brick, the first item of each brick
            // (one more entry for the end) and the kept items brick by brick, each brick in voxel index order. Returns
            // the bricks.
            private static int PackBricks(in CollectedVoxels collected, ref NativeList<int3> lows,
                ref NativeList<int> starts, ref NativeList<int> items)
            {
                const int Size = VgMeshData.BrickSize;
                lows.Clear();
                starts.Clear();
                items.Clear();
                var cells = new NativeHashMap<int3, int>(math.max(1, collected.Cells.Length), Allocator.Temp);
                var blocks = new NativeList<int4>(collected.Cells.Length, Allocator.Temp);
                for (int item = 0; item < collected.Cells.Length; item++)
                {
                    if (!collected.Kept[item]) continue;

                    int3 cell = collected.Cells[item];
                    cells.TryAdd(cell, item);
                    blocks.Add(new int4(cell & ~(Size - 1), collected.Voxels[item].Material));
                }
                blocks.Sort(new BlockOrder());
                for (int index = 0; index < blocks.Length; index++)
                {
                    if (index > 0 && math.all(blocks[index] == blocks[index - 1])) continue;

                    int3 block = blocks[index].xyz;
                    int material = blocks[index].w;
                    var low = new int3(int.MaxValue);
                    bool any = false;
                    for (int z = 0; z < Size; z++)
                    for (int y = 0; y < Size; y++)
                    for (int x = 0; x < Size; x++)
                    {
                        int3 cell = block + new int3(x, y, z);
                        if (!cells.TryGetValue(cell, out int item) || collected.Voxels[item].Material != material) continue;

                        low = math.min(low, cell);
                        any = true;
                    }
                    if (!any) continue;

                    lows.Add(low);
                    starts.Add(items.Length);
                    for (int z = 0; z < Size; z++)
                    for (int y = 0; y < Size; y++)
                    for (int x = 0; x < Size; x++)
                    {
                        int3 cell = low + new int3(x, y, z);
                        if (!cells.TryGetValue(cell, out int item) || collected.Voxels[item].Material != material) continue;

                        items.Add(item);
                        cells.Remove(cell);
                    }
                }
                starts.Add(items.Length);
                blocks.Dispose();
                cells.Dispose();
                return lows.Length;
            }

            // The order of the brick blocks of PackBricks: material (w), then z, y, x.
            private struct BlockOrder : IComparer<int4>
            {
                public int Compare(int4 a, int4 b)
                {
                    if (a.w != b.w) return a.w.CompareTo(b.w);
                    if (a.z != b.z) return a.z.CompareTo(b.z);
                    if (a.y != b.y) return a.y.CompareTo(b.y);
                    return a.x.CompareTo(b.x);
                }
            }

            // The voxels that the coverage pruning keeps for the group at an edge (the coverage sum of the touched
            // voxels, rounded up), or int.MaxValue past the tile limit.
            private int CountTiled(ref ClusterVoxelizer voxelizer, in BrickTask task, float edge)
            {
                return CountCovered(ref voxelizer, Members, task.MemberStart, task.MemberCount, Indices, Materials,
                    Positions, VertexValues, edge, task.Budget, Scene, Rays, Cache);
            }

            // The voxels that the coverage pruning keeps for the parent voxels of the member voxels at an edge: the
            // coverage sum of the parent voxels, rounded up.
            private int CountVoxelCoverage(ref ClusterVoxelizer voxelizer, in BrickTask task, float edge,
                ref NativeList<VoxelPair> pairs)
            {
                CollectVoxelPairs(task, edge, 1, ref pairs);
                float coverage = 0f;
                for (int index = 0; index < pairs.Length; index++)
                {
                    if (index > 0 && math.all(pairs[index].Tile == pairs[index - 1].Tile)) continue;

                    float3 low = (float3)pairs[index].Tile * edge;
                    coverage += Cache.Coverage(Scene, Rays, low, edge, pairs[index].Tile, ref voxelizer.RayItems,
                        ref voxelizer.CacheMissed);
                }
                return (int)math.ceil(coverage);
            }

            // Adds the occupied voxels of the current brick of the voxelizer with their coverage. Voxels that no
            // coverage ray hits go (as Nanite).
            private void Collect(ref ClusterVoxelizer voxelizer, ref CollectedVoxels collected)
            {
                int tile = collected.TileOrigins.Length;
                collected.TileOrigins.Add(voxelizer.Origin);
                collected.Edge = voxelizer.Edge;
                // The task's scratch lists (a Temp allocation for each brick stays until the job ends).
                NativeList<BrickVoxel> voxels = voxelizer.WrittenVoxels;
                NativeList<float4> values = voxelizer.WrittenValues;
                voxels.Clear();
                values.Clear();
                int count = voxelizer.Write(voxels, values);
                for (int item = 0; item < count; item++)
                {
                    BrickVoxel voxel = voxels[item];
                    collected.TotalArea += voxel.Area;
                    float3 low = voxelizer.VoxelMin(voxel.Index);
                    var cell = (int3)math.round(low / voxelizer.Edge);
                    ClusterVoxelSample sample = Cache.Sample(Scene, Rays, low, voxelizer.Edge, cell, ref voxelizer.RayItems,
                        ref voxelizer.CacheMissed);
                    if (!(sample.Coverage > 0f)) continue;

                    collected.Cells.Add(cell);
                    collected.Tiles.Add(tile);
                    collected.Voxels.Add(voxel);
                    collected.Coverage.Add(sample.Coverage);
                    collected.Ndf.Add(sample.Ndf);
                    for (int channel = 0; channel < Channels; channel++)
                    {
                        collected.Values.Add(values[item * Channels + channel]);
                    }
                }
            }

            // Writes the kept voxels in bricks (PackBricks) at the task output range. Kept voxels are solid
            // (SolidDensity). Returns the bricks, or -1 when the kept voxels do not fit the output range.
            private int WriteCollected(in BrickTask task, in CollectedVoxels collected)
            {
                // The kept voxels take the surface area of the removed ones in proportion to their own, so the bricks
                // keep the area of their members (the weights of the parent voxel values).
                float keptArea = 0f;
                for (int item = 0; item < collected.Voxels.Length; item++)
                {
                    if (collected.Kept[item]) keptArea += collected.Voxels[item].Area;
                }
                float areaScale = keptArea > 0f ? collected.TotalArea / keptArea : 1f;
                var lows = new NativeList<int3>(16, Allocator.Temp);
                var starts = new NativeList<int>(16, Allocator.Temp);
                var items = new NativeList<int>(collected.Cells.Length, Allocator.Temp);
                int bricks = PackBricks(collected, ref lows, ref starts, ref items);
                if (items.Length > task.OutputCapacity) bricks = -1;
                for (int brick = 0; brick < bricks; brick++)
                {
                    int first = starts[brick];
                    int3 low = lows[brick];
                    OutBricks[task.OutputStart + brick] = new BrickHeader
                    {
                        Origin = (float3)low * collected.Edge,
                        Edge = collected.Edge,
                        VoxelStart = first,
                        VoxelCount = starts[brick + 1] - first
                    };
                    for (int slot = first; slot < starts[brick + 1]; slot++)
                    {
                        int item = items[slot];
                        BrickVoxel voxel = collected.Voxels[item];
                        int3 cell = collected.Cells[item] - low;
                        voxel.Index = cell.x + VgMeshData.BrickSize * (cell.y + VgMeshData.BrickSize * cell.z);
                        voxel.Density = SolidDensity;
                        voxel.Area *= areaScale;
                        OutVoxels[task.OutputStart + slot] = voxel;
                        for (int channel = 0; channel < Channels; channel++)
                        {
                            OutValues[(task.OutputStart + slot) * Channels + channel] =
                                collected.Values[item * Channels + channel];
                        }
                    }
                }
                items.Dispose();
                starts.Dispose();
                lows.Dispose();
                return bricks;
            }

            private int TouchedTiles(in BrickTask task, float edge, ref NativeList<TilePair> pairs)
            {
                return CollectTiles(Members, task.MemberStart, task.MemberCount, Indices, Positions, edge, ref pairs);
            }

            private void AddTileTriangles(ref ClusterVoxelizer voxelizer, in NativeList<TilePair> pairs, int start,
                int end)
            {
                AddTilePairTriangles(ref voxelizer, Positions, VertexValues, Indices, Materials, pairs, start, end);
            }


            private void AddMemberTriangles(ref ClusterVoxelizer voxelizer, in BrickTask task)
            {
                for (int member = task.MemberStart; member < task.MemberStart + task.MemberCount; member++)
                {
                    BrickMember part = Members[member];
                    for (int triangle = 0; triangle < part.Count; triangle++)
                    {
                        int corner = part.Start + triangle * 3;
                        var vertices = new int3(Indices[corner], Indices[corner + 1], Indices[corner + 2]);
                        voxelizer.AddTriangle(Positions, VertexValues.Values, vertices, VertexValues.SourceOf(vertices),
                            Materials[corner / 3]);
                    }
                }
            }

            // The centre of a member voxel.
            private float3 VoxelCenter(in BrickMember part, int voxel)
            {
                const int Size = VgMeshData.BrickSize;
                int index = Voxels[voxel].Index;
                var cell = new int3(index % Size, index / Size % Size, index / (Size * Size));
                return part.Origin + ((float3)cell + 0.5f) * part.Edge;
            }

            // The parent voxels at an edge that the member voxels and the removed voxels touch, with their cell (cells = 1)
            // or tile (cells = BrickSize), sorted. Returns the number of different cells or tiles. As Nanite (UE 5.8
            // FCluster::Voxelize), each parent voxel that the box of a child voxel overlaps is a candidate (up to 8, as
            // the edges are not multiples of each other); the coverage rays decide which stay.
            private int CollectVoxelPairs(in BrickTask task, float edge, int cells, ref NativeList<VoxelPair> pairs)
            {
                pairs.Clear();
                for (int member = task.MemberStart; member < task.MemberStart + task.MemberCount; member++)
                {
                    BrickMember part = Members[member];
                    for (int voxel = part.Start; voxel < part.Start + part.Count; voxel++)
                    {
                        AddBoxPairs(VoxelCenter(part, voxel), part.Edge, edge, cells, member, voxel, ref pairs);
                    }
                }
                // Removed voxels of the members: candidates again (Member -1, Voxel = the index in Extras).
                for (int extra = task.ExtraStart; extra < task.ExtraStart + task.ExtraCount; extra++)
                {
                    AddBoxPairs(Extras[extra].xyz, Extras[extra].w, edge, cells, -1, extra, ref pairs);
                }
                pairs.Sort();
                int count = 0;
                for (int index = 0; index < pairs.Length; index++)
                {
                    if (index == 0 || math.any(pairs[index].Tile != pairs[index - 1].Tile)) count++;
                }
                return count;
            }

            // The pairs of the parent voxels that the box of a child voxel (centre, child edge) overlaps.
            private static void AddBoxPairs(float3 centre, float childEdge, float edge, int cells, int member, int voxel,
                ref NativeList<VoxelPair> pairs)
            {
                var own = (int3)math.floor(centre / edge);
                var low = (int3)math.floor((centre - 0.5f * childEdge) / edge);
                var high = (int3)math.floor((centre + 0.5f * childEdge) / edge);
                for (int z = low.z; z <= high.z; z++)
                {
                    for (int y = low.y; y <= high.y; y++)
                    {
                        for (int x = low.x; x <= high.x; x++)
                        {
                            var cell = new int3(x, y, z);
                            pairs.Add(new VoxelPair
                            {
                                Tile = (int3)math.floor((float3)cell / cells),
                                Member = member,
                                Voxel = voxel,
                                Cell = cell,
                                Expanded = member >= 0 && math.any(cell != own)
                            });
                        }
                    }
                }
            }

            // The parent voxels at the voxelizer edge that the box of a child voxel overlaps, as candidates without a
            // member voxel (AddExtraVoxel: only empty voxels, after the member voxels).
            private void AddBoxCandidates(ref ClusterVoxelizer voxelizer, float3 centre, float childEdge)
            {
                float edge = voxelizer.Edge;
                var low = (int3)math.floor((centre - 0.5f * childEdge) / edge);
                var high = (int3)math.floor((centre + 0.5f * childEdge) / edge);
                for (int z = low.z; z <= high.z; z++)
                {
                    for (int y = low.y; y <= high.y; y++)
                    {
                        for (int x = low.x; x <= high.x; x++)
                        {
                            AddExtraVoxel(ref voxelizer, ((float3)new int3(x, y, z) + 0.5f) * edge);
                        }
                    }
                }
            }

            private void AddMemberVoxel(ref ClusterVoxelizer voxelizer, in VoxelPair pair)
            {
                if (pair.Member < 0 || pair.Expanded)
                {
                    AddExtraVoxel(ref voxelizer, ((float3)pair.Cell + 0.5f) * voxelizer.Edge);
                    return;
                }
                BrickMember part = Members[pair.Member];
                BrickVoxel value = Voxels[pair.Voxel];
                voxelizer.AddPoint(VoxelCenter(part, pair.Voxel), value.Area, value.Material, VoxelValues,
                    pair.Voxel * Channels);
            }

            // A candidate without a member voxel (a removed voxel or the box of a member voxel in another voxel): when its
            // voxel has no member voxel, it takes the material and the values of the source triangle that a ray along x,
            // y or z through the voxel centre hits first (as Nanite TestCrosshair), else of the last hit of its coverage
            // rays (as Nanite FCluster::Voxelize), with a token surface (1e-4 of a voxel face: the voxel exists, but the
            // area of the bricks stays the area of the members). Without a hit, the voxel stays empty.
            private void AddExtraVoxel(ref ClusterVoxelizer voxelizer, float3 centre)
            {
                float3 local = (centre - voxelizer.Origin) / voxelizer.Edge;
                if (math.any(local < 0f) || math.any(local >= VgMeshData.BrickSize)) return;

                int voxel = voxelizer.VoxelAt(centre);
                if (voxelizer.Occupied(voxel)) return;

                float edge = voxelizer.Edge;
                float3 voxelCentre = voxelizer.VoxelMin(voxel) + 0.5f * edge;
                for (int axis = 0; axis < 4; axis++)
                {
                    int triangle;
                    float2 barycentric;
                    if (axis < 3)
                    {
                        bool missed = false;
                        if (!Cache.Crosshair(Scene, voxelCentre, edge, axis, out triangle, out barycentric, ref missed))
                        {
                            if (!missed) continue;

                            // A missed ray: the next round decides this voxel.
                            voxelizer.CacheMissed = true;
                            return;
                        }
                    }
                    else
                    {
                        float3 low = voxelizer.VoxelMin(voxel);
                        ClusterVoxelSample sample = Cache.Sample(Scene, Rays, low, edge, (int3)math.round(low / edge),
                            ref voxelizer.RayItems, ref voxelizer.CacheMissed);
                        if (sample.HitItem < 0) return;

                        triangle = Scene.Triangles[sample.HitItem];
                        barycentric = sample.Barycentric;
                    }

                    NativeArray<float4> values = voxelizer.PointValues;
                    int a = SourceIndices[triangle * 3];
                    int b = SourceIndices[triangle * 3 + 1];
                    int c = SourceIndices[triangle * 3 + 2];
                    float weightA = 1f - barycentric.x - barycentric.y;
                    for (int channel = 0; channel < Channels; channel++)
                    {
                        values[channel] = weightA * VertexValues.Values[a * Channels + channel] +
                            barycentric.x * VertexValues.Values[b * Channels + channel] +
                            barycentric.y * VertexValues.Values[c * Channels + channel];
                    }
                    voxelizer.AddPoint(voxelCentre, 1e-4f * edge * edge, SourceMaterials[triangle], values, 0);
                    return;
                }
            }
        }

        // The density of a kept voxel: solid (VgVoxelSolid: density x alpha share >= 1, so a voxel of a masked material
        // stays solid while half of its alpha taps pass).
        private const float SolidDensity = 2f;

        // The voxels of one brick task before the pruning: global cell, tile, voxel (index in its tile), coverage, values
        // (Channels for each voxel), the tile corners and the voxel edge.
        private struct CollectedVoxels : IDisposable
        {
            public NativeList<int3> Cells;
            public NativeList<int> Tiles;
            public NativeList<BrickVoxel> Voxels;
            public NativeList<float> Coverage;
            public NativeList<ClusterSggx> Ndf;
            public NativeList<float4> Values;
            public NativeList<float3> TileOrigins;
            public NativeList<bool> Kept;
            public float Edge;
            // The surface area of all touched voxels, the ones without coverage too.
            public float TotalArea;

            public CollectedVoxels(int channels)
            {
                Cells = new NativeList<int3>(256, Allocator.Temp);
                Tiles = new NativeList<int>(256, Allocator.Temp);
                Voxels = new NativeList<BrickVoxel>(256, Allocator.Temp);
                Coverage = new NativeList<float>(256, Allocator.Temp);
                Ndf = new NativeList<ClusterSggx>(256, Allocator.Temp);
                Values = new NativeList<float4>(256 * math.max(1, channels), Allocator.Temp);
                TileOrigins = new NativeList<float3>(16, Allocator.Temp);
                Kept = new NativeList<bool>(256, Allocator.Temp);
                Edge = 1f;
                TotalArea = 0f;
            }

            // Empties the lists for another edge.
            public void Clear()
            {
                Cells.Clear();
                Tiles.Clear();
                Voxels.Clear();
                Coverage.Clear();
                Ndf.Clear();
                Values.Clear();
                TileOrigins.Clear();
                Kept.Clear();
                Edge = 1f;
                TotalArea = 0f;
            }

            public void Dispose()
            {
                Cells.Dispose();
                Tiles.Dispose();
                Voxels.Dispose();
                Coverage.Dispose();
                Ndf.Dispose();
                Values.Dispose();
                TileOrigins.Dispose();
                Kept.Dispose();
            }
        }

        // The coverage pruning of Unreal Nanite (UE 5.8 FCluster::Voxelize, voxel opacity off): while more voxels remain
        // than the coverage sum at the start, the voxel with the lowest coverage goes. Its coverage spreads to its live 26
        // neighbours, weighted by the projected area of its SGGX towards each, as a union (a + b - a b: not above 1);
        // the SGGX blends, and a neighbour takes the values and the material of the removed voxel by a random choice
        // weighted by the two coverages. The kept voxels are solid. Seed: the random choices of one task.
        private static void PruneByCoverage(ref CollectedVoxels collected, int channels, uint seed)
        {
            int count = collected.Cells.Length;
            collected.Kept.Resize(count, NativeArrayOptions.ClearMemory);
            if (count == 0) return;

            float sum = 0f;
            var map = new NativeHashMap<int3, int>(count, Allocator.Temp);
            var heap = new NativeList<float2>(count * 2, Allocator.Temp);
            for (int item = 0; item < count; item++)
            {
                collected.Kept[item] = true;
                sum += collected.Coverage[item];
                map.TryAdd(collected.Cells[item], item);
                HeapPush(ref heap, new float2(collected.Coverage[item], item));
            }
            var random = Unity.Mathematics.Random.CreateFromIndex(seed);
            var neighbours = new NativeList<int>(26, Allocator.Temp);
            var weights = new NativeList<float>(26, Allocator.Temp);
            int alive = count;
            while (alive > sum && heap.Length > 0)
            {
                float2 top = HeapPop(ref heap);
                int item = (int)top.y;
                // Entries of removed voxels and older coverage values are stale.
                if (!collected.Kept[item] || top.x != collected.Coverage[item]) continue;

                collected.Kept[item] = false;
                alive--;
                float coverage = collected.Coverage[item];
                ClusterSggx ndf = collected.Ndf[item];
                int3 cell = collected.Cells[item];
                neighbours.Clear();
                weights.Clear();
                float total = 0f;
                for (int z = -1; z <= 1; z++)
                {
                    for (int y = -1; y <= 1; y++)
                    {
                        for (int x = -1; x <= 1; x++)
                        {
                            var offset = new int3(x, y, z);
                            if (math.all(offset == 0) || !map.TryGetValue(cell + offset, out int neighbour) ||
                                !collected.Kept[neighbour]) continue;

                            float weight = ndf.ProjectedArea(math.normalize((float3)offset));
                            if (!(weight > 0f)) continue;

                            neighbours.Add(neighbour);
                            weights.Add(weight);
                            total += weight;
                        }
                    }
                }
                for (int index = 0; index < neighbours.Length; index++)
                {
                    int neighbour = neighbours[index];
                    float share = weights[index] / total;
                    float source = coverage * share;
                    float target = collected.Coverage[neighbour];
                    // The average of the over and under cases.
                    float sourceBlend = 1f - 0.5f * target;
                    float targetBlend = 1f - 0.5f * source;
                    if (source * sourceBlend > (source * sourceBlend + target * targetBlend) * random.NextFloat())
                    {
                        BrickVoxel value = collected.Voxels[neighbour];
                        value.Material = collected.Voxels[item].Material;
                        collected.Voxels[neighbour] = value;
                        for (int channel = 0; channel < channels; channel++)
                        {
                            collected.Values[neighbour * channels + channel] = collected.Values[item * channels + channel];
                        }
                    }
                    sourceBlend *= share;
                    collected.Ndf[neighbour] = ndf * sourceBlend + collected.Ndf[neighbour] * targetBlend;
                    collected.Coverage[neighbour] = source + target - source * target;
                    HeapPush(ref heap, new float2(collected.Coverage[neighbour], neighbour));
                }
            }
            weights.Dispose();
            neighbours.Dispose();
            heap.Dispose();
            map.Dispose();
        }

        // A binary min-heap of (key, item) on a list.
        private static void HeapPush(ref NativeList<float2> heap, float2 value)
        {
            heap.Add(value);
            int index = heap.Length - 1;
            while (index > 0)
            {
                int parent = (index - 1) / 2;
                if (HeapLess(heap[parent], heap[index])) break;

                (heap[parent], heap[index]) = (heap[index], heap[parent]);
                index = parent;
            }
        }

        private static float2 HeapPop(ref NativeList<float2> heap)
        {
            float2 top = heap[0];
            int last = heap.Length - 1;
            heap[0] = heap[last];
            heap.RemoveAt(last);
            int index = 0;
            while (true)
            {
                int left = index * 2 + 1;
                int right = left + 1;
                int smallest = index;
                if (left < heap.Length && HeapLess(heap[left], heap[smallest])) smallest = left;
                if (right < heap.Length && HeapLess(heap[right], heap[smallest])) smallest = right;
                if (smallest == index) break;

                (heap[smallest], heap[index]) = (heap[index], heap[smallest]);
                index = smallest;
            }
            return top;
        }

        // Lower key first; equal keys by item, so the order is fixed.
        private static bool HeapLess(float2 a, float2 b)
        {
            return a.x < b.x || a.x == b.x && a.y < b.y;
        }

        #endregion
    }
}
