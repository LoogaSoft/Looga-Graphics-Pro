using System;
using System.Collections.Generic;
using Unity.Burst;
using Unity.Mathematics;
using UnityEngine;

namespace LoogaSoft.Instancing
{
    /// <summary>Cost limits for region, cell, cluster, instance, and Hi-Z work.</summary>
    [Serializable]
    public struct InstanceHierarchySettings
    {
        [Range(2, 32)] public int RegionCells;
        [Min(1)] public int SharedSelectionInstances;
        [Min(1)] public int ClusterSelectionInstances;
        [Min(1)] public int OcclusionInstances;
        // A smaller population also uses Hi-Z when its instances have this many LOD0 triangles in all (expensive meshes
        // such as trees). 0 turns the triangle rule off.
        [Min(0)] public int OcclusionTriangles;

        /// <summary>
        /// The <see cref="OcclusionTriangles"/> of <see cref="Default"/>. Set it before the renderers start, for example
        /// 0 for a benchmark with the instance rule only. Renderers that exist keep their settings.
        /// </summary>
        public static int DefaultOcclusionTriangles { get; set; } = 1000000;

        public static InstanceHierarchySettings Default => new InstanceHierarchySettings
        {
            RegionCells = 8,
            SharedSelectionInstances = 256,
            ClusterSelectionInstances = 2048,
            OcclusionInstances = 8192,
            OcclusionTriangles = DefaultOcclusionTriangles
        };

        internal void Validate()
        {
            if (RegionCells < 2 || RegionCells > 32 || SharedSelectionInstances < 1 ||
                ClusterSelectionInstances < SharedSelectionInstances ||
                OcclusionInstances < ClusterSelectionInstances)
            {
                throw new ArgumentOutOfRangeException(nameof(InstanceHierarchySettings));
            }
        }
    }

    /// <summary>One camera decision. It contains no per-frame managed storage.</summary>
    public readonly struct InstanceHierarchyDecision
    {
        public bool Visible { get; }
        public InstanceVisibilityMode VisibilityMode { get; }
        public bool UseOcclusion { get; }
        public int RegionsTested { get; }
        public int RegionsVisible { get; }
        public int CellsTested { get; }
        public int CellsVisible { get; }
        public int CandidateInstances { get; }

        internal InstanceHierarchyDecision(bool visible, InstanceVisibilityMode mode, bool occlusion,
            int regionsTested, int regionsVisible, int cellsTested, int cellsVisible, int instances)
        {
            Visible = visible;
            VisibilityMode = mode;
            UseOcclusion = occlusion;
            RegionsTested = regionsTested;
            RegionsVisible = regionsVisible;
            CellsTested = cellsTested;
            CellsVisible = cellsVisible;
            CandidateInstances = instances;
        }
    }

    /// <summary>Immutable region and cell hierarchy for one renderer source revision.</summary>
    public sealed class InstanceWorldHierarchy
    {
        private readonly Region[] _regions;
        private readonly Cell[] _cells;
        private readonly InstanceHierarchySettings _settings;

        private readonly struct Cell
        {
            internal readonly Bounds Bounds;
            internal readonly int Count;
            internal Cell(Bounds bounds, int count) { Bounds = bounds; Count = count; }
        }

        private readonly struct Region
        {
            internal readonly Bounds Bounds;
            internal readonly int Begin;
            internal readonly int Count;
            internal readonly int Instances;
            internal Region(Bounds bounds, int begin, int count, int instances)
            {
                Bounds = bounds; Begin = begin; Count = count; Instances = instances;
            }
        }

        private InstanceWorldHierarchy(Region[] regions, Cell[] cells, InstanceHierarchySettings settings)
        {
            _regions = regions;
            _cells = cells;
            _settings = settings;
        }

        public int RegionCount => _regions.Length;
        public int CellCount => _cells.Length;

        /// <summary>Build after a source upload completes. Compatible prototypes remain super-batched by the renderer.</summary>
        public static InstanceWorldHierarchy Build(string sourceId, InstanceHierarchySettings settings)
        {
            settings.Validate();
            // The scratch collections stay between builds: a renderer builds again each time its instances change, and
            // new collections in each build made garbage while terrain details streamed (main thread only).
            ScratchSource.Clear();
            ScratchCells.Clear();
            ScratchGroups.Clear();
            InstanceWorldCells.CopySource(sourceId, ScratchSource);
            foreach (var item in ScratchSource)
            {
                if (item.Residency != InstanceCellResidencyState.Resident) continue;
                ScratchCells.TryGetValue(item.Cell, out int count);
                ScratchCells[item.Cell] = checked(count + item.InstanceCount);
            }
            foreach (var pair in ScratchCells)
            {
                var key = (pair.Key.Kind, FloorDiv(pair.Key.X, settings.RegionCells),
                    FloorDiv(pair.Key.Z, settings.RegionCells));
                if (!ScratchGroups.TryGetValue(key, out var list))
                {
                    list = ScratchLists.Count > 0 ? ScratchLists.Pop() : new List<(InstanceWorldCellId, int)>();
                    ScratchGroups.Add(key, list);
                }
                list.Add((pair.Key, pair.Value));
            }
            var outputCells = new Cell[ScratchCells.Count];
            var outputRegions = new Region[ScratchGroups.Count];
            int cellCount = 0;
            int regionCount = 0;
            foreach (var group in ScratchGroups)
            {
                int begin = cellCount;
                int instances = 0;
                Bounds bounds = default;
                bool hasBounds = false;
                foreach (var item in group.Value)
                {
                    Bounds cellBounds = InstanceWorldCells.GetBounds(item.id);
                    outputCells[cellCount++] = new Cell(cellBounds, item.count);
                    instances = checked(instances + item.count);
                    if (!hasBounds) { bounds = cellBounds; hasBounds = true; }
                    else bounds.Encapsulate(cellBounds);
                }
                outputRegions[regionCount++] = new Region(bounds, begin, cellCount - begin, instances);
                group.Value.Clear();
                ScratchLists.Push(group.Value);
            }
            ScratchGroups.Clear();
            ScratchSource.Clear();
            return new InstanceWorldHierarchy(outputRegions, outputCells, settings);
        }

        private static readonly List<InstanceWorldSourceCellRecord> ScratchSource = new();
        private static readonly Dictionary<InstanceWorldCellId, int> ScratchCells = new();
        private static readonly Dictionary<(InstanceWorldContentKind kind, int x, int z),
            List<(InstanceWorldCellId id, int count)>> ScratchGroups = new();
        private static readonly Stack<List<(InstanceWorldCellId id, int count)>> ScratchLists = new();

        /// <summary>Reject coarse bounds first and select the cheapest safe fine path.</summary>
        public InstanceHierarchyDecision Evaluate(Vector4[] planes, int planeCount, Vector3 camera,
            float maximumDistance, bool occlusionAvailable, InstanceVisibilityMode requested)
        {
            return Evaluate(planes, planeCount, camera, maximumDistance, occlusionAvailable, requested, 0);
        }

        /// <summary>Include transformed instance bounds beyond placement positions in coarse visibility.</summary>
        public InstanceHierarchyDecision Evaluate(Vector4[] planes, int planeCount, Vector3 camera,
            float maximumDistance, bool occlusionAvailable, InstanceVisibilityMode requested,
            float boundsPadding)
        {
            int visibleRegions = 0, testedCells = 0, visibleCells = 0, candidates = 0;
            float maximumDistanceSquared = float.IsPositiveInfinity(maximumDistance) ? float.PositiveInfinity : maximumDistance * maximumDistance;
            foreach (Region region in _regions)
            {
                if (!Visible(region.Bounds, planes, planeCount, camera, maximumDistanceSquared, boundsPadding)) continue;
                visibleRegions++;
                for (int index = region.Begin; index < region.Begin + region.Count; index++)
                {
                    Cell cell = _cells[index];
                    testedCells++;
                    if (!Visible(cell.Bounds, planes, planeCount, camera, maximumDistanceSquared, boundsPadding)) continue;
                    visibleCells++;
                    candidates = checked(candidates + cell.Count);
                }
            }
            InstanceVisibilityMode mode = ChooseVisibility(candidates, requested);
            bool occlusion = occlusionAvailable && ShouldUseOcclusion(candidates);
            return new InstanceHierarchyDecision(candidates > 0, mode, occlusion, _regions.Length,
                visibleRegions, testedCells, visibleCells, candidates);
        }

        /// <summary>
        /// Evaluates the views of one cull (for example one view for each shadow split) in one pass. Returns the
        /// decision of the view with the most candidates, the first such view on a tie. The result is equal to one
        /// Evaluate call for each view: each region and cell gets one distance test, then the plane test of each view.
        /// </summary>
        /// <param name="views">For each view: x = the first plane, y = the plane count.</param>
        internal unsafe InstanceHierarchyDecision EvaluateViews(Vector4[] planes, Vector4[] views, int viewCount,
            Vector3 camera, float maximumDistance, bool occlusionAvailable, InstanceVisibilityMode requested,
            float boundsPadding)
        {
            if (viewCount < 1 || viewCount > ViewsKernel.MaximumViews)
            {
                throw new ArgumentOutOfRangeException(nameof(viewCount));
            }
            // For each view: visible regions, tested cells, visible cells, candidates.
            int* counts = stackalloc int[viewCount * 4];
            for (int index = 0; index < viewCount * 4; index++) counts[index] = 0;
            float maximumDistanceSquared = float.IsPositiveInfinity(maximumDistance) ? float.PositiveInfinity :
                maximumDistance * maximumDistance;
            float3 eye = camera;
            fixed (Region* regions = _regions)
            fixed (Cell* cells = _cells)
            fixed (Vector4* planeData = planes)
            fixed (Vector4* viewData = views)
            {
                ViewsKernel.Execute(regions, _regions.Length, cells, (float4*)planeData, (float4*)viewData, viewCount,
                    &eye, maximumDistanceSquared, Mathf.Max(0, boundsPadding), counts);
            }
            int chosen = 0;
            for (int view = 1; view < viewCount; view++)
            {
                if (counts[view * 4 + 3] > counts[chosen * 4 + 3]) chosen = view;
            }
            int candidates = counts[chosen * 4 + 3];
            InstanceVisibilityMode mode = ChooseVisibility(candidates, requested);
            bool occlusion = occlusionAvailable && ShouldUseOcclusion(candidates);
            return new InstanceHierarchyDecision(candidates > 0, mode, occlusion, _regions.Length,
                counts[chosen * 4], counts[chosen * 4 + 1], counts[chosen * 4 + 2], candidates);
        }

        /// <summary>Select fine visibility work for one prototype population.</summary>
        public InstanceVisibilityMode ChooseVisibility(int candidates, InstanceVisibilityMode requested)
        {
            if (candidates < _settings.SharedSelectionInstances) return InstanceVisibilityMode.Direct;
            if (candidates < _settings.ClusterSelectionInstances) return InstanceVisibilityMode.Shared;
            return requested < InstanceVisibilityMode.Hierarchical ?
                InstanceVisibilityMode.CachedHierarchy : requested;
        }

        /// <summary>True when a population is large enough to amortize temporal Hi-Z.</summary>
        public bool ShouldUseOcclusion(int candidates) => candidates >= _settings.OcclusionInstances;

        /// <summary>
        /// True when a population has enough instances, or enough LOD0 triangles over all its instances, to amortize
        /// temporal Hi-Z (see <see cref="InstanceHierarchySettings.OcclusionTriangles"/>).
        /// </summary>
        /// <param name="instances">The instances of the population.</param>
        /// <param name="instanceTriangles">The LOD0 triangles of one instance.</param>
        public bool ShouldUseOcclusion(int instances, int instanceTriangles)
        {
            return ShouldUseOcclusion(instances) || _settings.OcclusionTriangles > 0 &&
                (long)instances * instanceTriangles >= _settings.OcclusionTriangles;
        }

        private static bool Visible(Bounds bounds, Vector4[] planes, int count, Vector3 camera,
            float maximumDistanceSquared, float boundsPadding)
        {
            bounds.Expand(2 * Mathf.Max(0, boundsPadding));
            Vector3 nearest = bounds.ClosestPoint(camera);
            if ((nearest - camera).sqrMagnitude > maximumDistanceSquared) return false;
            Vector3 center = bounds.center;
            Vector3 extents = bounds.extents;
            for (int i = 0; i < count; i++)
            {
                Vector4 plane = planes[i];
                float radius = Mathf.Abs(plane.x) * extents.x + Mathf.Abs(plane.y) * extents.y + Mathf.Abs(plane.z) * extents.z;
                if (plane.x * center.x + plane.y * center.y + plane.z * center.z + plane.w + radius < 0) return false;
            }
            return true;
        }

        // The region and cell walk of EvaluateViews. The tests repeat Visible in the same order of operations.
        [BurstCompile]
        private static class ViewsKernel
        {
            internal const int MaximumViews = 64;

            [BurstCompile(FloatMode = FloatMode.Strict, FloatPrecision = FloatPrecision.Standard)]
            internal static unsafe void Execute(Region* regions, int regionCount, Cell* cells, float4* planes,
                float4* views, int viewCount, float3* camera, float maximumDistanceSquared, float padding, int* counts)
            {
                for (int regionIndex = 0; regionIndex < regionCount; regionIndex++)
                {
                    Region region = regions[regionIndex];
                    if (!InRange(region.Bounds, *camera, maximumDistanceSquared, padding, out float3 center,
                        out float3 extents)) continue;
                    ulong visible = 0;
                    for (int view = 0; view < viewCount; view++)
                    {
                        if (!InsidePlanes(center, extents, planes + (int)views[view].x, (int)views[view].y)) continue;
                        visible |= 1ul << view;
                        counts[view * 4]++;
                    }
                    if (visible == 0) continue;
                    for (int index = region.Begin; index < region.Begin + region.Count; index++)
                    {
                        Cell cell = cells[index];
                        bool inRange = InRange(cell.Bounds, *camera, maximumDistanceSquared, padding, out center,
                            out extents);
                        for (int view = 0; view < viewCount; view++)
                        {
                            if ((visible >> view & 1ul) == 0) continue;
                            counts[view * 4 + 1]++;
                            if (!inRange ||
                                !InsidePlanes(center, extents, planes + (int)views[view].x, (int)views[view].y)) continue;
                            counts[view * 4 + 2]++;
                            counts[view * 4 + 3] += cell.Count;
                        }
                    }
                }
            }

            // Bounds.Expand(2 x padding) and the distance of Bounds.ClosestPoint.
            private static bool InRange(Bounds bounds, float3 camera, float maximumDistanceSquared, float padding,
                out float3 center, out float3 extents)
            {
                center = bounds.center;
                extents = (float3)bounds.extents + 2 * padding * 0.5f;
                float3 offset = math.clamp(camera, center - extents, center + extents) - camera;
                return !(offset.x * offset.x + offset.y * offset.y + offset.z * offset.z > maximumDistanceSquared);
            }

            private static unsafe bool InsidePlanes(float3 center, float3 extents, float4* planes, int count)
            {
                for (int i = 0; i < count; i++)
                {
                    float4 plane = planes[i];
                    float radius = math.abs(plane.x) * extents.x + math.abs(plane.y) * extents.y +
                        math.abs(plane.z) * extents.z;
                    if (plane.x * center.x + plane.y * center.y + plane.z * center.z + plane.w + radius < 0) return false;
                }
                return true;
            }
        }

        private static int FloorDiv(int value, int divisor)
        {
            int quotient = value / divisor;
            return value < 0 && value % divisor != 0 ? quotient - 1 : quotient;
        }
    }
}
