using System;
using System.Collections.Generic;
using System.Runtime.InteropServices;
using UnityEngine;
using UnityEngine.Rendering;

namespace LoogaSoft.Instancing
{
    // Renderer-wide culling passes. The population passes record about five dependent dispatches for each population
    // and view. Kubera World: 110 small populations in one renderer made about 1000 dispatches in each frame, and the
    // dispatch overhead was about 40 % of the culling time. These passes record one reset, select, LOD, cull and clamp
    // dispatch for all populations of a renderer and view. Populations that the passes cannot cull keep the population
    // kernels, but they use the renderer-wide arguments and lists of the view.
    public sealed partial class InstanceRenderer
    {
        /// <summary>
        /// True culls the populations of each renderer with renderer-wide passes: a fixed number of dispatches for each
        /// view. False keeps the population passes, for A/B measurements and as a fallback.
        /// </summary>
        public static bool BatchedCulling { get; set; } = true;

        /// <summary>
        /// True makes the renderer-wide path cull the parts of a cluster population (cached or built cluster bounds,
        /// for example GPU-resident terrain grass) only in the 64-slot clusters that its select finds visible: an
        /// indirect dispatch over a list of visible clusters instead of one thread for each slot. The mesh LOD history
        /// of a slot outside the listed clusters is not updated; the slot starts its next mesh LOD transition at its
        /// current level without a fade. False culls all slots, for A/B measurements.
        /// </summary>
        public static bool ClusterCulling { get; set; } = true;

        /// <summary>
        /// True keeps the arena populations that use temporal Hi-Z in the renderer-wide passes: the renderer-wide
        /// select tests their selected slots against the camera Hi-Z. False culls them with the population passes, for
        /// A/B measurements.
        /// </summary>
        public static bool BatchedOcclusion { get; set; } = true;

        // The bounds arena holds a copy of the bounds of each small CPU-storage population. The copy uses 48 bytes for
        // each slot, so large populations keep the population passes.
        private const int BatchedCapacityLimit = 16384;
        // Dispatch groups along x. A larger group count uses the y dimension.
        private const int MaximumDispatchGroups = 65535;

        private readonly int _batchReset;
        private readonly int _batchSelect;
        private readonly int _batchUpdateLod;
        private readonly int _batchCull;
        private readonly int _batchClamp;
        private readonly int _batchClearHistory;
        private readonly int _batchSelectOcclusion;
        private readonly int _resetClusterArguments;
        private readonly int _selectVisibilityList;
        private readonly int _selectVisibilityOcclusionList;
        private readonly int _cullList;
        private readonly int _cullGroupedList;
        // Bound as _InstanceData of the renderer-wide cull, which has no mesh LOD selection.
        private readonly GraphicsBuffer _noInstanceData;
        private GraphicsBuffer _batchBounds;
        // The cull selection of the arena, shared by all batch views (EnsureSelection).
        private GraphicsBuffer _batchSelection;
        private int _batchSlots;
        private long _batchArenaKey = long.MinValue;
        private readonly List<BatchView> _batchViews = new List<BatchView>();
        private readonly Dictionary<BatchPackedCullingViewID, BatchHistory> _batchHistories = new();
        private readonly List<BatchPackedCullingViewID> _expiredBatchHistories = new();
        // True when the last culling callback used the renderer-wide passes. The diagnostics then read the batch views.
        private bool _lastCullBatched;

        /// <summary>Test access: true when the last culling callback used the renderer-wide passes.</summary>
        internal bool LastCullBatched => _lastCullBatched;

        private bool HasBatchKernels => _batchReset >= 0 && _batchSelect >= 0 && _batchUpdateLod >= 0 &&
            _batchCull >= 0 && _batchClamp >= 0 && _batchClearHistory >= 0 && _clampVisible >= 0;

        private bool UseBatchedCulling => BatchedCulling && HasBatchKernels;

        private bool UseBatchedOcclusion => BatchedOcclusion && _batchSelectOcclusion >= 0;

        // True when a population of the last culling view used a visible cluster list.
        private bool _lastCullClusterLists;

        /// <summary>Test access: true when the last culling view used a visible cluster list.</summary>
        internal bool LastCullClusterLists => _lastCullClusterLists;

        private bool HasClusterKernels => _resetClusterArguments >= 0 && _selectVisibilityList >= 0 &&
            _selectVisibilityOcclusionList >= 0 && _cullList >= 0 && _cullGroupedList >= 0;

        private int FindOptionalKernel(string name)
        {
            return _shader.HasKernel(name) ? _shader.FindKernel(name) : -1;
        }

        // The per-view values of one population for the renderer-wide kernels. The layout matches BatchPopulation in
        // LoogaInstanceCulling.compute.
        [StructLayout(LayoutKind.Sequential)]
        private struct BatchPopulationData
        {
            internal Vector4 Lod;
            internal Vector4 Quality;
            internal Vector4 ViewFade;
            internal Vector4 Thresholds0;
            internal Vector4 Thresholds1;
            internal Vector4 FadeWidths0;
            internal Vector4 FadeWidths1;
            internal uint ArenaSlot;
            internal uint HighWater;
            internal uint ArgumentBase;
            internal uint Flags;
            internal uint LodCount;
            internal uint PercentageLods;
            internal uint BucketsPerPart;
            internal uint SplitBuckets;
            internal uint OutputSplits;
            internal uint SplitCount;
            internal uint SplitRuleBase;
            // The first caster box header of the population + 1 (0: none).
            internal uint CasterBoxes;
        }

        private const int BatchPopulationStride = 160;
        private const uint BatchCrossFade = 1;
        private const uint BatchAnimatedFade = 2;
        // Temporal Hi-Z. Bits 8-31 of the flags hold the sample weight of one instance (OcclusionWeight).
        private const uint BatchOcclusion = 4;

        private static uint BatchOcclusionFlags(int instanceTriangles)
        {
            return BatchOcclusion | Math.Min(OcclusionWeight(instanceTriangles), 0xffffffu) << 8;
        }

        // LOD transition histories of the arena populations for one culling view, with the cut state of each population.
        private sealed class BatchHistory
        {
            internal GraphicsBuffer Buffer;
            internal int LastFrame;
            internal int[] PopulationFrames;
            internal LODParameters[] Parameters;
            internal Vector3[] Forwards;
        }

        #region Arena
        // Lays out the bounds arena again after an arena population changed its storage. Each population uploads its
        // CPU copy of the bounds, and later uploads also write the arena.
        private void EnsureBatchArena()
        {
            long key = _populations.Count;
            int slots = 0;
            foreach (Population population in _populations)
            {
                bool member = IsArenaPopulation(population);
                long storage = member ? population.StorageVersion * 65537L + population.StorageCapacity : -1;
                key = unchecked(key * 31 + storage);
                if (member) slots += population.StorageCapacity;
            }
            if (key == _batchArenaKey) return;
            _batchArenaKey = key;
            int count = Math.Max(1, slots);
            if (_batchBounds == null || _batchBounds.count < count || _batchBounds.count > count * 2L + 1024)
            {
                _batchBounds?.Dispose();
                _batchBounds = new GraphicsBuffer(GraphicsBuffer.Target.Structured, count, 48);
            }
            // A much smaller arena gets a new selection at the next cull. Queued culls can still use the old one.
            if (_batchSelection != null && _batchSelection.count > count * 2L + 1024)
            {
                _retiredSelections.Add(_batchSelection);
                _batchSelection = null;
            }
            _batchSlots = slots;
            int next = 0;
            foreach (Population population in _populations)
            {
                if (!IsArenaPopulation(population))
                {
                    population.UseBatchBounds(null, -1);
                    continue;
                }
                population.UseBatchBounds(_batchBounds, next);
                next += population.StorageCapacity;
            }
            // Histories use the arena slot layout.
            foreach (BatchHistory history in _batchHistories.Values)
            {
                history.Buffer.Dispose();
            }
            _batchHistories.Clear();
        }

        // GPU-resident storage has no CPU copy of the bounds. Mesh LOD selection reads the instance data of each
        // population, so those populations also keep the population passes.
        private bool IsArenaPopulation(Population population)
        {
            return !_gpuResident && population.Buffer != null && population.StorageCapacity > 0 &&
                population.StorageCapacity <= BatchedCapacityLimit && !population.HasMeshLod;
        }

        private BatchView GetBatchView(int index)
        {
            while (_batchViews.Count <= index)
            {
                _batchViews.Add(new BatchView());
            }
            return _batchViews[index];
        }

        // The LOD history of the arena populations for one view. A population history is cut with the rules of
        // Population.GetHistory.
        private GraphicsBuffer GetBatchHistory(BatchPackedCullingViewID id, int populationIndex, Population population,
            LODParameters parameters, Vector3 forward, CommandBuffer cmd)
        {
            int frame = Time.frameCount;
            _expiredBatchHistories.Clear();
            foreach (var entry in _batchHistories)
            {
                if (frame - entry.Value.LastFrame > 120) _expiredBatchHistories.Add(entry.Key);
            }
            foreach (BatchPackedCullingViewID key in _expiredBatchHistories)
            {
                _batchHistories[key].Buffer.Dispose();
                _batchHistories.Remove(key);
            }
            if (!_batchHistories.TryGetValue(id, out BatchHistory history))
            {
                int slots = Math.Max(1, _batchSlots);
                history = new BatchHistory
                {
                    Buffer = new GraphicsBuffer(GraphicsBuffer.Target.Structured, slots, 8),
                    PopulationFrames = new int[_populations.Count],
                    Parameters = new LODParameters[_populations.Count],
                    Forwards = new Vector3[_populations.Count]
                };
                ClearBatchHistory(cmd, history.Buffer, 0, slots);
                _batchHistories.Add(id, history);
            }
            int last = history.PopulationFrames[populationIndex];
            LODParameters previous = history.Parameters[populationIndex];
            bool cut = last != 0 && (frame - last > 1 ||
                (parameters.cameraPosition - previous.cameraPosition).sqrMagnitude > 2500 ||
                parameters.isOrthographic != previous.isOrthographic ||
                Mathf.Abs(parameters.fieldOfView - previous.fieldOfView) > 0.1f ||
                Mathf.Abs(parameters.orthoSize - previous.orthoSize) > 0.1f ||
                Vector3.Dot(forward.normalized, history.Forwards[populationIndex].normalized) < 0.5f);
            if (cut)
            {
                ClearBatchHistory(cmd, history.Buffer, population.BatchBase, population.StorageCapacity);
            }
            history.PopulationFrames[populationIndex] = frame;
            history.Parameters[populationIndex] = parameters;
            history.Forwards[populationIndex] = forward;
            history.LastFrame = frame;
            return history.Buffer;
        }

        private void ClearBatchHistory(CommandBuffer cmd, GraphicsBuffer buffer, int first, int count)
        {
            cmd.SetComputeIntParam(_shader, CullIds.ClearBase, first);
            cmd.SetComputeIntParam(_shader, CullIds.ClearCount, count);
            cmd.SetComputeBufferParam(_shader, _batchClearHistory, CullIds.LodHistory, buffer);
            cmd.DispatchCompute(_shader, _batchClearHistory, (count + 63) / 64, 1, 1);
        }

        private long BatchBytes
        {
            get
            {
                long bytes = (_batchBounds == null ? 0 : _batchBounds.count * 48L) +
                    (_batchSelection == null ? 0 : _batchSelection.count * 16L);
                foreach (BatchView view in _batchViews)
                {
                    bytes += view.Bytes;
                }
                foreach (BatchHistory history in _batchHistories.Values)
                {
                    bytes += history.Buffer.count * 8L;
                }
                return bytes;
            }
        }

        // The frames without a draw after which a batch view releases its lists (as the camera views of virtual geometry).
        internal const int UnusedListFrames = 300;

        // Releases the lists of the views that culled nothing for UnusedListFrames frames. A load draws the plants and their
        // shadow maps with the engine until virtual geometry and the sun rays are ready. After that, no cull reaches these
        // views (Kubera World 2026-12-29: 80 MB). The next cull of a view makes its lists again.
        internal void ReleaseUnusedBatchLists(int frame)
        {
            int oldest = frame - UnusedListFrames;
            foreach (BatchView view in _batchViews)
            {
                if (view.HasLists && view.LastFrame < oldest) view.ReleaseLists();
            }
        }

        // Releases the views, histories and arena. The next renderer-wide cull creates them again.
        private void ReleaseBatchBuffers()
        {
            foreach (BatchView view in _batchViews)
            {
                view.Dispose();
            }
            _batchViews.Clear();
            foreach (BatchHistory history in _batchHistories.Values)
            {
                history.Buffer.Dispose();
            }
            _batchHistories.Clear();
            foreach (Population population in _populations)
            {
                population.UseBatchBounds(null, -1);
            }
            _batchBounds?.Dispose();
            _batchBounds = null;
            _batchSelection?.Dispose();
            _batchSelection = null;
            _batchSlots = 0;
            _batchArenaKey = long.MinValue;
            _lastCullBatched = false;
        }

        private void DisposeBatch()
        {
            ReleaseBatchBuffers();
            _noInstanceData.Dispose();
        }
        #endregion

        #region Passes
        // Plans the populations and splits that the view culls, lays out the view buffers for them and clears their
        // draw counts. CullViews then records the populations, and EndBatch records the renderer-wide passes.
        private BatchView BeginBatch(CommandBuffer cmd, BatchCullingContext context, bool shadow, bool splitOutput,
            int planeCount, int splitCount, in SplitClassification splits, bool measure, ref InstanceCullStats work)
        {
            EnsureBatchArena();
            EnsureDemandBuffer();
            BatchView view = GetBatchView(_viewCursor);
            view.Begin(_populations.Count);
            view.HasClusterLists = false;
            for (int index = 0; index < _populations.Count; index++)
            {
                Population population = _populations[index];
                if (population.Buffer == null || population.HighWater == 0 || population.ResidentCount == 0) continue;
                InstanceQualitySettings quality = population.Quality;
                if (shadow && quality.ShadowMode == InstanceShadowMode.Off) continue;
                if (FilteredOut(population, shadow)) continue;
                bool limitSplits = shadow && context.projectionType == BatchCullingProjectionType.Orthographic &&
                    quality.ShadowSplits > 0;
                int admittedSplits = limitSplits ? Mathf.Min(splitCount, quality.ShadowSplits) : splitCount;
                int visibleSplits = VisibleSplits(population, planeCount, splitCount, splitOutput);
                if (visibleSplits == 0) continue;
                population.MeshStorageFrame = Time.renderedFrameCount;
                int outputSplits = splitOutput ? admittedSplits : 0;
                view.LayoutSplits[index] = Mathf.Max(1, outputSplits);
                // A population draws nothing when the shadow cache holds it in each split that sees it. It keeps its
                // lists, so the frames that fill the cache again need no new layout.
                if ((visibleSplits & ~SkippedSplits(population, splits, outputSplits, splitCount, out _)) == 0) continue;
                view.PlannedSplits[index] = view.LayoutSplits[index];
                view.PlannedVisibleSplits[index] = visibleSplits;
            }
            view.Layout(_populations);
            int buckets = view.WriteSegments(_populations);
            if (buckets == 0) return view;
            view.LastFrame = Time.renderedFrameCount;
            if (measure) cmd.BeginSample(SectionSample(CullSection.Append, shadow));
            cmd.SetBufferData(view.Segments, view.SegmentData, 0, 0, view.SegmentCount * 4);
            cmd.SetComputeIntParam(_shader, CullIds.BucketCount, buckets);
            cmd.SetComputeIntParam(_shader, CullIds.BatchSegmentCount, view.SegmentCount);
            cmd.SetComputeBufferParam(_shader, _batchReset, CullIds.Arguments, view.Arguments);
            cmd.SetComputeBufferParam(_shader, _batchReset, CullIds.BatchSegments, view.Segments);
            cmd.DispatchCompute(_shader, _batchReset, (buckets + 63) / 64, 1, 1);
            work.Dispatches++;
            if (ClusterCulling && HasClusterKernels && view.LayoutClusters(_populations))
            {
                view.HasClusterLists = true;
                // The list culls compare the frame of the last mesh LOD history update with this frame.
                cmd.SetComputeIntParam(_shader, CullIds.HistoryFrame, Time.frameCount & 255);
                cmd.SetComputeIntParam(_shader, CullIds.ClearCount, _populations.Count);
                cmd.SetComputeBufferParam(_shader, _resetClusterArguments, CullIds.ClusterArguments,
                    view.ClusterArguments);
                cmd.DispatchCompute(_shader, _resetClusterArguments, (_populations.Count + 63) / 64, 1, 1);
                work.Dispatches++;
            }
            if (measure) cmd.EndSample(SectionSample(CullSection.Append, shadow));
            return view;
        }

        // Adds one population to the renderer-wide passes of the view: its table entry, split rules and dispatch groups.
        private void AddBatchPopulation(BatchView view, int populationIndex, Population population,
            in BatchPopulationData data, int outputSplits, bool mergePages, CommandBuffer cmd, BatchCullingContext context,
            LODParameters lod, Vector3 viewForward, ref InstanceCullStats work)
        {
            BatchPopulationData entry = data;
            entry.ArenaSlot = (uint)population.BatchBase;
            entry.ArgumentBase = (uint)view.ArgumentBase[populationIndex];
            entry.SplitRuleBase = (uint)view.RuleCount;
            int highWater = Math.Min(population.HighWater, population.StorageCapacity);
            entry.HighWater = (uint)highWater;
            for (int split = 0; split < outputSplits; split++)
            {
                view.AddRule(_splitRules[split]);
            }
            if (population.Prototype.AnimatedCrossFade)
            {
                view.History = GetBatchHistory(context.viewID, populationIndex, population, lod, viewForward, cmd);
                work.SlotsWalked += highWater;
            }
            int table = view.AddPopulation(entry);
            int chunks = (highWater + 63) / 64;
            for (int chunk = 0; chunk < chunks; chunk++)
            {
                view.AddSelectGroup((uint)table, (uint)(chunk * 64));
            }
            for (int partIndex = 0; partIndex < population.Prototype.PartCount; partIndex++)
            {
                InstancePrototype.Part part = population.Prototype.Parts[partIndex];
                uint lodAndFlip = (uint)part.Lod | (part.Local.determinant < 0 ? 1u << 16 : 0) |
                    (mergePages && part.HasShadowPages ? 1u << 17 : 0);
                for (int chunk = 0; chunk < chunks; chunk++)
                {
                    view.AddCullGroup((uint)table, (uint)partIndex, (uint)(chunk * 64), lodAndFlip);
                }
            }
            work.Batched++;
            work.SlotsWalked += highWater + (long)highWater * population.Prototype.PartCount;
        }

        // Records the renderer-wide select, LOD and cull passes, then the clamp of all culled populations.
        // visibility: the Hi-Z of the camera, read when the view has Hi-Z populations.
        private void EndBatch(BatchView view, CommandBuffer cmd, bool shadow, bool measure,
            in InstanceVisibilityContext visibility, Camera camera, ref InstanceCullStats work)
        {
            // Later population kernels of other renderers and tests expect population buffers and a separate mesh
            // LOD history pass.
            cmd.SetComputeIntParam(_shader, CullIds.ArgumentBase, 0);
            cmd.SetComputeIntParam(_shader, CullIds.UpdateMeshHistory, 0);
            if (view.TableCount > 0)
            {
                cmd.SetBufferData(view.Populations, view.TableData, 0, 0, view.TableCount);
                cmd.SetBufferData(view.SelectGroups, view.SelectGroupData, 0, 0, view.SelectGroupCount * 2);
                cmd.SetBufferData(view.CullGroups, view.CullGroupData, 0, 0, view.CullGroupCount * 4);
                if (view.RuleCount > 0) cmd.SetBufferData(view.Rules, view.RuleData, 0, 0, view.RuleCount);

                if (measure) cmd.BeginSample(SectionSample(CullSection.Select, shadow));
                bool occlusion = view.OcclusionPopulations > 0;
                bool sample = occlusion && visibility.Measure;
                int select = occlusion ? _batchSelectOcclusion : _batchSelect;
                if (occlusion)
                {
                    if (sample)
                    {
                        cmd.SetComputeBufferParam(_shader, _resetOcclusionStats, CullIds.OcclusionStatistics,
                            view.OcclusionStatistics);
                        cmd.DispatchCompute(_shader, _resetOcclusionStats, 1, 1, 1);
                        work.Dispatches++;
                    }
                    cmd.SetComputeIntParam(_shader, CullIds.MeasureOcclusion, sample ? 1 : 0);
                    cmd.SetComputeBufferParam(_shader, select, CullIds.OcclusionStatistics, view.OcclusionStatistics);
                    SetOcclusionInputs(cmd, select, visibility);
                }
                cmd.SetComputeIntParam(_shader, CullIds.BatchGroupCount, view.SelectGroupCount);
                cmd.SetComputeBufferParam(_shader, select, CullIds.Bounds, _batchBounds);
                GraphicsBuffer selection = EnsureSelection(ref _batchSelection, _batchSlots);
                cmd.SetComputeBufferParam(_shader, select, CullIds.Selection, selection);
                cmd.SetComputeBufferParam(_shader, select, CullIds.BatchPopulations, view.Populations);
                cmd.SetComputeBufferParam(_shader, select, CullIds.BatchSelectGroups, view.SelectGroups);
                // The selection keeps instances that only a cache split draws (InCacheSplit).
                cmd.SetComputeBufferParam(_shader, select, CullIds.BatchSplitRules, view.Rules);
                DispatchGroups(cmd, select, view.SelectGroupCount);
                if (measure) cmd.EndSample(SectionSample(CullSection.Select, shadow));
                work.Dispatches++;
                // The kernel weights the counts, so the report needs no population weight.
                if (sample) RequestOcclusionReport(cmd, view.OcclusionStatistics, camera, visibility.SampleId, 1);

                GraphicsBuffer history = view.History ?? _disabledHistory;
                if (view.History != null)
                {
                    cmd.SetComputeVectorParam(_shader, CullIds.TransitionTime, TransitionTime());
                    if (measure) cmd.BeginSample(SectionSample(CullSection.Lod, shadow));
                    cmd.SetComputeBufferParam(_shader, _batchUpdateLod, CullIds.Bounds, _batchBounds);
                    cmd.SetComputeBufferParam(_shader, _batchUpdateLod, CullIds.LodHistory, history);
                    cmd.SetComputeBufferParam(_shader, _batchUpdateLod, CullIds.BatchPopulations, view.Populations);
                    cmd.SetComputeBufferParam(_shader, _batchUpdateLod, CullIds.BatchSelectGroups, view.SelectGroups);
                    DispatchGroups(cmd, _batchUpdateLod, view.SelectGroupCount);
                    if (measure) cmd.EndSample(SectionSample(CullSection.Lod, shadow));
                    work.Dispatches++;
                }

                if (measure) cmd.BeginSample(SectionSample(CullSection.Append, shadow));
                cmd.SetComputeIntParam(_shader, CullIds.BatchGroupCount, view.CullGroupCount);
                cmd.SetComputeIntParam(_shader, CullIds.UseBucketRegions, 1);
                cmd.SetComputeBufferParam(_shader, _batchCull, CullIds.Bounds, _batchBounds);
                cmd.SetComputeBufferParam(_shader, _batchCull, CullIds.Selection, selection);
                cmd.SetComputeBufferParam(_shader, _batchCull, CullIds.LodHistory, history);
                cmd.SetComputeBufferParam(_shader, _batchCull, CullIds.MeshHistory, _disabledHistory);
                cmd.SetComputeBufferParam(_shader, _batchCull, CullIds.InstanceData, _noInstanceData);
                // The batch path has CPU storage of its own: no store block.
                cmd.SetComputeIntParam(_shader, CullIds.InstanceDataBase, 0);
                cmd.SetComputeIntParam(_shader, CullIds.SlotStateBase, 0);
                cmd.SetComputeBufferParam(_shader, _batchCull, CullIds.Arguments, view.Arguments);
                cmd.SetComputeBufferParam(_shader, _batchCull, CullIds.Visible, view.Visible);
                cmd.SetComputeBufferParam(_shader, _batchCull, CullIds.BucketRegions, view.Regions);
                cmd.SetComputeBufferParam(_shader, _batchCull, CullIds.BatchSplitRules, view.Rules);
                cmd.SetComputeBufferParam(_shader, _batchCull, CullIds.BatchPopulations, view.Populations);
                cmd.SetComputeBufferParam(_shader, _batchCull, CullIds.BatchCullGroups, view.CullGroups);
                SetPageMarks(cmd, _batchCull);
                DispatchGroups(cmd, _batchCull, view.CullGroupCount);
                if (measure) cmd.EndSample(SectionSample(CullSection.Append, shadow));
                work.Dispatches++;
            }
            if (view.BucketCount == 0) return;
            if (measure) cmd.BeginSample(SectionSample(CullSection.Clamp, shadow));
            cmd.SetComputeIntParam(_shader, CullIds.BucketCount, view.BucketCount);
            cmd.SetComputeIntParam(_shader, CullIds.BatchSegmentCount, view.SegmentCount);
            cmd.SetComputeIntParam(_shader, CullIds.UseBucketRegions, 1);
            cmd.SetComputeBufferParam(_shader, _batchClamp, CullIds.Arguments, view.Arguments);
            cmd.SetComputeBufferParam(_shader, _batchClamp, CullIds.BucketRegions, view.Regions);
            cmd.SetComputeBufferParam(_shader, _batchClamp, CullIds.BucketDemand, _bucketDemand);
            cmd.SetComputeBufferParam(_shader, _batchClamp, CullIds.BatchSegments, view.Segments);
            cmd.DispatchCompute(_shader, _batchClamp, (view.BucketCount + 63) / 64, 1, 1);
            if (measure) cmd.EndSample(SectionSample(CullSection.Clamp, shadow));
            work.Dispatches++;
        }

        private void DispatchGroups(CommandBuffer cmd, int kernel, int groups)
        {
            int x = Math.Min(groups, MaximumDispatchGroups);
            int y = (groups + MaximumDispatchGroups - 1) / MaximumDispatchGroups;
            cmd.DispatchCompute(_shader, kernel, x, y, 1);
        }

        // The packed transition history stores milliseconds modulo 2^22, so the time wraps at 4194.304 s.
        private static Vector4 TransitionTime()
        {
            return new Vector4((float)(Time.timeAsDouble % 4194.304),
                Mathf.Max(0.001f, LODGroup.crossFadeAnimationDuration), 0, 0);
        }
        #endregion

        #region Diagnostics
        // Adds the visible slots that a batch view drew for the latest evaluation of a camera.
        private void AddBatchVisible(int populationIndex, Population population, long evaluation, HashSet<uint> visible)
        {
            foreach (BatchView view in _batchViews)
            {
                if (!view.Drew(populationIndex, evaluation, population.SourceRevision)) continue;
                int first = view.ArgumentBase[populationIndex];
                var arguments = new uint[view.Arguments.count];
                view.Arguments.GetData(arguments);
                for (int bucket = 0; bucket < population.Prototype.PartCount * population.BucketsPerPart; bucket++)
                {
                    int argument = first + bucket;
                    int count = (int)Math.Min(arguments[argument * 5 + 1], (uint)view.ListSize(argument));
                    if (count == 0) continue;
                    var indices = new uint[count];
                    view.Visible.GetData(indices, 0, view.ListStart(argument), count);
                    bool packed = population.BucketsPerPart > 2 && bucket % population.BucketsPerPart >= 2;
                    foreach (uint index in indices)
                    {
                        uint slot = packed ? index & 0x00ffffffu : index;
                        // GPU-resident culling appends only active slots. The CPU has no per-slot state for them.
                        if (slot < (uint)population.HighWater &&
                            (_gpuResident || (population.Active[(int)slot] && population.Visible[(int)slot])))
                        {
                            visible.Add(slot);
                        }
                    }
                }
            }
        }

        /// <summary>
        /// Test access: the visible entries of each population bucket in one pooled view, sorted, in population and
        /// bucket order. Entries hold the slot and the packed fade. Each population starts with a header: its index
        /// and its split count. Only populations that the latest cull of the view cursor culled are read. This call
        /// stalls the GPU.
        /// </summary>
        internal List<uint[]> ReadVisibleListsForDiagnostics(int viewIndex)
        {
            CheckDisposed();
            var lists = new List<uint[]>();
            BatchView batch = _lastCullBatched && viewIndex >= 0 && viewIndex < _batchViews.Count ?
                _batchViews[viewIndex] : null;
            uint[] batchArguments = null;
            if (batch?.Arguments != null)
            {
                batchArguments = new uint[batch.Arguments.count];
                batch.Arguments.GetData(batchArguments);
            }
            for (int index = 0; index < _populations.Count; index++)
            {
                Population population = _populations[index];
                int splitBuckets = population.Prototype.PartCount * population.BucketsPerPart;
                if (_lastCullBatched)
                {
                    if (batch == null || batch.PopulationSplits[index] == 0) continue;
                    lists.Add(new[] { (uint)index, (uint)batch.PopulationSplits[index] });
                    int first = batch.ArgumentBase[index];
                    for (int bucket = 0; bucket < batch.PopulationSplits[index] * splitBuckets; bucket++)
                    {
                        int argument = first + bucket;
                        int count = (int)Math.Min(batchArguments[argument * 5 + 1], (uint)batch.ListSize(argument));
                        lists.Add(ReadSorted(batch.Visible, batch.ListStart(argument), count));
                    }
                    continue;
                }
                if (!population.TryGetView(viewIndex, out ViewBuffers view) ||
                    view.CullSequence != CursorCullSequence(viewIndex)) continue;
                lists.Add(new[] { (uint)index, (uint)view.OutputSplits });
                var arguments = new uint[view.UsedArgumentCount(population)];
                view.Arguments.GetData(arguments);
                for (int bucket = 0; bucket < arguments.Length / 5; bucket++)
                {
                    int count = (int)Math.Min(arguments[bucket * 5 + 1], (uint)view.ListSize(population, bucket));
                    lists.Add(ReadSorted(view.Visible, view.ListStart(population, bucket), count));
                }
            }
            return lists;
        }

        /// <summary>Test access: the buckets of one split of a population (parts x buckets per part).</summary>
        internal int GetBucketsPerSplitForDiagnostics(int prototype)
        {
            Population population = _populations[prototype];
            return population.Prototype.PartCount * population.BucketsPerPart;
        }

        // Counts the culling callbacks that record work, for each view cursor. In edit mode the frame count can stand
        // still over many renders, so a frame check finds population views of earlier culls of the cursor.
        private long _cullSequence;
        private readonly List<long> _cursorCullSequences = new List<long>();

        private void RecordCullSequence()
        {
            _cullSequence++;
            while (_cursorCullSequences.Count <= _viewCursor)
            {
                _cursorCullSequences.Add(0);
            }
            _cursorCullSequences[_viewCursor] = _cullSequence;
        }

        private long CursorCullSequence(int cursor)
        {
            return cursor >= 0 && cursor < _cursorCullSequences.Count ? _cursorCullSequences[cursor] : -1;
        }

        /// <summary>Test access: the count of culling callbacks that recorded work.</summary>
        internal long CullSequenceForDiagnostics => _cullSequence;

        /// <summary>Test access: the latest culling callback of a view cursor, or -1 when the cursor never culled.</summary>
        internal long CursorCullSequenceForDiagnostics(int cursor) => CursorCullSequence(cursor);

        private static uint[] ReadSorted(GraphicsBuffer buffer, int start, int count)
        {
            var entries = new uint[count];
            if (count > 0) buffer.GetData(entries, 0, start, count);
            Array.Sort(entries);
            return entries;
        }

        // Draw counts of one population in a batch view, or false when the view did not cull the population.
        private bool TryReadBatchCounts(BatchView view, int populationIndex, Population population, List<uint> counts)
        {
            int splits = view.PopulationSplits[populationIndex];
            if (splits == 0) return false;
            int first = view.ArgumentBase[populationIndex];
            int used = splits * population.Prototype.PartCount * population.BucketsPerPart;
            var arguments = new uint[used * 5];
            view.Arguments.GetData(arguments, 0, first * 5, used * 5);
            for (int i = 1; i < arguments.Length; i += 5)
            {
                counts.Add(arguments[i]);
            }
            return true;
        }
        #endregion

        // The renderer-wide buffers of one pooled culling view. Each population owns AllocatedSplits x buckets per
        // split arguments and lists from its first argument. The split count of a population only grows, like the
        // population views.
        private sealed class BatchView : IDisposable
        {
            internal GraphicsBuffer Arguments;
            internal GraphicsBuffer Regions;
            internal GraphicsBuffer Visible;
            internal GraphicsBuffer Populations;
            internal GraphicsBuffer Rules;
            internal GraphicsBuffer SelectGroups;
            internal GraphicsBuffer CullGroups;
            internal GraphicsBuffer Segments;
            // Visible cluster lists of the populations outside the arena: three dispatch argument uints for each
            // population, and the first list entry of each population (-1 for arena populations).
            internal GraphicsBuffer ClusterArguments;
            internal GraphicsBuffer ClusterList;
            internal int[] ClusterBase = Array.Empty<int>();
            internal bool HasClusterLists;
            // The Hi-Z populations of the view and their weighted sample counts (candidates, visible).
            internal int OcclusionPopulations;
            internal readonly GraphicsBuffer OcclusionStatistics = new GraphicsBuffer(GraphicsBuffer.Target.Raw, 2, 4);
            internal int[] ArgumentBase = Array.Empty<int>();
            // The splits that each population culls in this frame, and the splits that it needs lists for.
            internal int[] PlannedSplits = Array.Empty<int>();
            internal int[] LayoutSplits = Array.Empty<int>();
            internal int[] PlannedVisibleSplits = Array.Empty<int>();
            // Diagnostics: the latest cull of each population in this view.
            internal int[] PopulationSplits = Array.Empty<int>();
            internal int[] PopulationFrames = Array.Empty<int>();
            internal long[] PopulationEvaluations = Array.Empty<long>();
            internal uint[] PopulationRevisions = Array.Empty<uint>();
            internal Camera[] PopulationCameras = Array.Empty<Camera>();
            internal BatchPopulationData[] TableData = new BatchPopulationData[16];
            internal Vector4[] RuleData = new Vector4[16];
            internal uint[] SelectGroupData = new uint[128];
            internal uint[] CullGroupData = new uint[256];
            internal uint[] SegmentData = new uint[64];
            internal int TableCount;
            internal int RuleCount;
            internal int SelectGroupCount;
            internal int CullGroupCount;
            internal int SegmentCount;
            internal int BucketCount;
            internal GraphicsBuffer History;
            private int[] _allocatedSplits = Array.Empty<int>();
            // The largest layout split count of each population since the window start (Layout).
            private int[] _peakSplits = Array.Empty<int>();
            private double _windowStart = double.NaN;
            private const double ShrinkSeconds = 30;
            private int[] _layoutVersions = Array.Empty<int>();
            private int[] _capacities = Array.Empty<int>();
            private int[] _listStarts = Array.Empty<int>();
            // The region upload of LayoutLists, kept between layouts (it runs each time a streamed population grows).
            private uint[] _regionData = Array.Empty<uint>();
            private int[] _listSizes = Array.Empty<int>();
            private int _argumentCount = -1;
            // The last frame in which the view culled a population.
            internal int LastFrame;

            internal bool HasLists => Visible != null;

            internal long Bytes => Size(Arguments) + Size(Regions) + Size(Visible) +
                Size(Populations) + Size(Rules) + Size(SelectGroups) + Size(CullGroups) + Size(Segments) +
                Size(ClusterArguments) + Size(ClusterList) + Size(OcclusionStatistics);

            private static long Size(GraphicsBuffer buffer)
            {
                return buffer == null ? 0 : (long)buffer.count * buffer.stride;
            }

            // Clears the plan and the lists of the previous cull.
            internal void Begin(int populations)
            {
                if (PlannedSplits.Length < populations)
                {
                    Array.Resize(ref ArgumentBase, populations);
                    Array.Resize(ref PlannedSplits, populations);
                    Array.Resize(ref LayoutSplits, populations);
                    Array.Resize(ref PlannedVisibleSplits, populations);
                    Array.Resize(ref PopulationSplits, populations);
                    Array.Resize(ref PopulationFrames, populations);
                    Array.Resize(ref PopulationEvaluations, populations);
                    Array.Resize(ref PopulationRevisions, populations);
                    Array.Resize(ref PopulationCameras, populations);
                }
                Array.Clear(PlannedSplits, 0, PlannedSplits.Length);
                Array.Clear(LayoutSplits, 0, LayoutSplits.Length);
                Array.Clear(PlannedVisibleSplits, 0, PlannedVisibleSplits.Length);
                Array.Clear(PopulationSplits, 0, PopulationSplits.Length);
                TableCount = 0;
                RuleCount = 0;
                SelectGroupCount = 0;
                CullGroupCount = 0;
                SegmentCount = 0;
                BucketCount = 0;
                OcclusionPopulations = 0;
                History = null;
            }

            // Grows the split counts to the plan, then lays out the arguments and lists again when a split count, a
            // population capacity or a measured list size changed. Every ShrinkSeconds the split counts shrink to the
            // largest plan of that time, so a population that the view did not cull (for example one that virtual
            // geometry draws) keeps no lists in it. A view sizes its lists from its own use, as Unreal builds the
            // instance lists of a view from that view's culling.
            internal void Layout(List<Population> populations)
            {
                int count = populations.Count;
                bool arguments = _allocatedSplits.Length != count;
                if (arguments)
                {
                    Array.Resize(ref _allocatedSplits, count);
                    Array.Resize(ref _layoutVersions, count);
                    Array.Resize(ref _capacities, count);
                    Array.Resize(ref _peakSplits, count);
                }
                double now = Time.realtimeSinceStartupAsDouble;
                if (double.IsNaN(_windowStart)) _windowStart = now;
                bool shrink = now - _windowStart >= ShrinkSeconds;
                bool regions = arguments;
                for (int index = 0; index < count; index++)
                {
                    Population population = populations[index];
                    _peakSplits[index] = Math.Max(_peakSplits[index], LayoutSplits[index]);
                    int splits = shrink ? _peakSplits[index] : Math.Max(_allocatedSplits[index], LayoutSplits[index]);
                    if (shrink) _peakSplits[index] = LayoutSplits[index];
                    arguments |= splits != _allocatedSplits[index];
                    _allocatedSplits[index] = splits;
                    regions |= _layoutVersions[index] != population.LayoutVersion ||
                        _capacities[index] != population.Capacity;
                }
                if (shrink) _windowStart = now;
                if (arguments) AllocateArguments(populations);
                if (arguments || regions) LayoutLists(populations);
            }

            private void AllocateArguments(List<Population> populations)
            {
                int total = 0;
                for (int index = 0; index < populations.Count; index++)
                {
                    ArgumentBase[index] = total;
                    total += _allocatedSplits[index] * SplitBuckets(populations[index]);
                }
                var data = new uint[Math.Max(1, total) * 5];
                for (int index = 0; index < populations.Count; index++)
                {
                    Population population = populations[index];
                    int perSplit = SplitBuckets(population);
                    for (int bucket = 0; bucket < _allocatedSplits[index] * perSplit; bucket++)
                    {
                        int partIndex = bucket % perSplit / population.BucketsPerPart;
                        InstancePrototype.Part part = population.Prototype.Parts[partIndex];
                        int argument = ArgumentBase[index] + bucket;
                        data[argument * 5] = part.IndexCount;
                        data[argument * 5 + 2] = part.IndexStart;
                        data[argument * 5 + 3] = part.Mesh.GetBaseVertex(part.Submesh);
                    }
                }
                Arguments?.Dispose();
                Arguments = new GraphicsBuffer(GraphicsBuffer.Target.Raw | GraphicsBuffer.Target.IndirectArguments,
                    data.Length, 4);
                Arguments.SetData(data);
                _argumentCount = Math.Max(1, total);
            }

            // Measured list sizes of each bucket, as in ViewBuffers.UseSplits.
            private void LayoutLists(List<Population> populations)
            {
                if (_listStarts.Length != _argumentCount)
                {
                    _listStarts = new int[_argumentCount];
                    _listSizes = new int[_argumentCount];
                }
                if (_regionData.Length < _argumentCount * 2) _regionData = new uint[_argumentCount * 2];
                uint[] regions = _regionData;
                long total = 0;
                for (int index = 0; index < populations.Count; index++)
                {
                    Population population = populations[index];
                    int perSplit = SplitBuckets(population);
                    for (int bucket = 0; bucket < _allocatedSplits[index] * perSplit; bucket++)
                    {
                        int argument = ArgumentBase[index] + bucket;
                        int size = population.RegionSize(bucket / perSplit, bucket % perSplit);
                        _listStarts[argument] = (int)total;
                        _listSizes[argument] = size;
                        regions[argument * 2] = (uint)total;
                        regions[argument * 2 + 1] = (uint)size;
                        total += size;
                    }
                    _layoutVersions[index] = population.LayoutVersion;
                    _capacities[index] = population.Capacity;
                }
                if (total > int.MaxValue)
                {
                    throw new InvalidOperationException("The visible lists of a view exceed the buffer size limit.");
                }
                int entries = (int)Math.Max(1, total);
                // The lists already hold twice their demand, so the buffer keeps only a small margin over the layout.
                if (Visible == null || Visible.count < entries || Visible.count > entries * 5L / 4 + 16384)
                {
                    Visible?.Dispose();
                    Visible = new GraphicsBuffer(GraphicsBuffer.Target.Raw, entries, 4);
                }
                if (Regions == null || Regions.count != _argumentCount)
                {
                    Regions?.Dispose();
                    Regions = new GraphicsBuffer(GraphicsBuffer.Target.Structured, _argumentCount, 8);
                }
                Regions.SetData(regions, 0, 0, _argumentCount * 2);
            }

            // Writes one reset and clamp segment for each planned population. Returns the bucket count of the passes.
            internal int WriteSegments(List<Population> populations)
            {
                int buckets = 0;
                for (int index = 0; index < populations.Count; index++)
                {
                    if (PlannedSplits[index] == 0) continue;
                    Population population = populations[index];
                    int perSplit = SplitBuckets(population);
                    Grow(ref SegmentData, (SegmentCount + 1) * 4);
                    SegmentData[SegmentCount * 4] = (uint)buckets;
                    SegmentData[SegmentCount * 4 + 1] = (uint)ArgumentBase[index];
                    SegmentData[SegmentCount * 4 + 2] = (uint)population.DemandBase;
                    SegmentData[SegmentCount * 4 + 3] = (uint)perSplit;
                    SegmentCount++;
                    buckets += perSplit * PlannedSplits[index];
                }
                BucketCount = buckets;
                EnsureBuffer(ref Segments, Math.Max(1, SegmentCount), 16);
                // The cull binds the rules also when no population has split rules.
                EnsureBuffer(ref Rules, 1, 16);
                return buckets;
            }

            // Lays out one cluster list for each population outside the arena, with room for all its clusters.
            // Returns false when no population can use a list.
            internal bool LayoutClusters(List<Population> populations)
            {
                int count = populations.Count;
                if (ClusterBase.Length < count) Array.Resize(ref ClusterBase, count);
                int total = 0;
                for (int index = 0; index < count; index++)
                {
                    Population population = populations[index];
                    bool listed = PlannedSplits[index] > 0 && population.BatchBase < 0;
                    ClusterBase[index] = listed ? total : -1;
                    if (listed) total += (population.Capacity + 63) / 64;
                }
                if (total == 0) return false;
                EnsureBuffer(ref ClusterList, total, 4);
                if (ClusterArguments == null || ClusterArguments.count < count * 3)
                {
                    ClusterArguments?.Dispose();
                    ClusterArguments = new GraphicsBuffer(GraphicsBuffer.Target.Raw |
                        GraphicsBuffer.Target.IndirectArguments, Mathf.NextPowerOfTwo(Math.Max(16, count)) * 3, 4);
                }
                return true;
            }

            internal int ListStart(int argument) => _listStarts[argument];

            internal int ListSize(int argument) => _listSizes[argument];

            internal void Record(int populationIndex, Population population, Camera camera, long evaluation, int splits)
            {
                PopulationSplits[populationIndex] = splits;
                PopulationFrames[populationIndex] = Time.frameCount;
                PopulationEvaluations[populationIndex] = evaluation;
                PopulationRevisions[populationIndex] = population.SourceRevision;
                PopulationCameras[populationIndex] = camera;
            }

            // True when the latest cull of the population in this view used this camera evaluation and source revision.
            internal bool Drew(int populationIndex, long evaluation, uint revision)
            {
                return populationIndex < PopulationSplits.Length && PopulationSplits[populationIndex] > 0 &&
                    PopulationEvaluations[populationIndex] == evaluation &&
                    PopulationRevisions[populationIndex] == revision;
            }

            internal bool DrewForCamera(int populationIndex, Camera camera, int frame)
            {
                return populationIndex < PopulationSplits.Length && PopulationSplits[populationIndex] > 0 &&
                    ReferenceEquals(PopulationCameras[populationIndex], camera) &&
                    PopulationFrames[populationIndex] == frame;
            }

            internal int AddPopulation(in BatchPopulationData data)
            {
                if (TableData.Length <= TableCount) Array.Resize(ref TableData, TableData.Length * 2);
                TableData[TableCount] = data;
                EnsureBuffer(ref Populations, TableCount + 1, BatchPopulationStride);
                return TableCount++;
            }

            internal void AddRule(Vector4 rule)
            {
                if (RuleData.Length <= RuleCount) Array.Resize(ref RuleData, RuleData.Length * 2);
                RuleData[RuleCount++] = rule;
                EnsureBuffer(ref Rules, RuleCount, 16);
            }

            internal void AddSelectGroup(uint population, uint firstSlot)
            {
                Grow(ref SelectGroupData, (SelectGroupCount + 1) * 2);
                SelectGroupData[SelectGroupCount * 2] = population;
                SelectGroupData[SelectGroupCount * 2 + 1] = firstSlot;
                SelectGroupCount++;
                EnsureBuffer(ref SelectGroups, SelectGroupCount, 8);
            }

            internal void AddCullGroup(uint population, uint part, uint firstSlot, uint lodAndFlip)
            {
                Grow(ref CullGroupData, (CullGroupCount + 1) * 4);
                int offset = CullGroupCount * 4;
                CullGroupData[offset] = population;
                CullGroupData[offset + 1] = part;
                CullGroupData[offset + 2] = firstSlot;
                CullGroupData[offset + 3] = lodAndFlip;
                CullGroupCount++;
                EnsureBuffer(ref CullGroups, CullGroupCount, 16);
            }

            private static int SplitBuckets(Population population)
            {
                return population.Prototype.PartCount * population.BucketsPerPart;
            }

            private static void Grow<T>(ref T[] array, int length)
            {
                if (array.Length < length) Array.Resize(ref array, Math.Max(length, array.Length * 2));
            }

            // Grows a buffer to the next power of two. Earlier command buffers keep the old buffer until they ran.
            private static void EnsureBuffer(ref GraphicsBuffer buffer, int count, int stride)
            {
                if (buffer != null && buffer.count >= count) return;
                buffer?.Dispose();
                buffer = new GraphicsBuffer(GraphicsBuffer.Target.Structured, Mathf.NextPowerOfTwo(Math.Max(16, count)),
                    stride);
            }

            // Releases all buffers that the next layout and cull create again.
            internal void ReleaseLists()
            {
                Release(ref Arguments);
                Release(ref Regions);
                Release(ref Visible);
                Release(ref Populations);
                Release(ref Rules);
                Release(ref SelectGroups);
                Release(ref CullGroups);
                Release(ref Segments);
                Release(ref ClusterArguments);
                Release(ref ClusterList);
                // The diagnostics read no lists, and the next layout starts without splits.
                Array.Clear(PopulationSplits, 0, PopulationSplits.Length);
                _allocatedSplits = Array.Empty<int>();
                _peakSplits = Array.Empty<int>();
                _argumentCount = -1;
                BucketCount = 0;
            }

            private static void Release(ref GraphicsBuffer buffer)
            {
                buffer?.Dispose();
                buffer = null;
            }

            public void Dispose()
            {
                ReleaseLists();
                OcclusionStatistics.Dispose();
            }
        }

        private sealed partial class Population
        {
            // The first slot of the population in the renderer's bounds arena, or -1 outside the arena.
            internal int BatchBase = -1;
            // Changes when CreateStorage replaces the storage. The arena then copies the bounds again.
            internal int StorageVersion;
            private GraphicsBuffer _batchBounds;

            internal int StorageCapacity => _storageCapacity;

            private int[] _meshHistoryParts;

            // The first part with the same data block, mesh and mesh LOD selection as `part`. These parts select the
            // same mesh level for every slot, so their mesh LOD histories always hold the same values.
            internal int MeshHistoryPart(int part)
            {
                if (_meshHistoryParts == null)
                {
                    var first = new int[Prototype.PartCount];
                    for (int index = 0; index < first.Length; index++)
                    {
                        first[index] = index;
                        InstancePrototype.Part source = Prototype.Parts[index];
                        for (int other = 0; other < index; other++)
                        {
                            InstancePrototype.Part candidate = Prototype.Parts[other];
                            if (_dataPart[other] != _dataPart[index] || candidate.Mesh != source.Mesh ||
                                candidate.MeshLevels != source.MeshLevels ||
                                candidate.MeshSelection != source.MeshSelection) continue;
                            first[index] = other;
                            break;
                        }
                    }
                    _meshHistoryParts = first;
                }
                return _meshHistoryParts[part];
            }

            // Uses an arena range and copies the CPU bounds into it. A null arena removes the population from the arena.
            internal void UseBatchBounds(GraphicsBuffer arena, int first)
            {
                _batchBounds = arena;
                BatchBase = arena == null ? -1 : first;
                if (arena != null && _bounds != null)
                {
                    arena.SetData(_bounds, 0, first, Math.Min(_bounds.Length, _storageCapacity));
                }
            }

            // Writes uploaded bounds also into the arena range.
            private void UploadBatchBounds(int start, int count)
            {
                if (_batchBounds == null) return;
                _batchBounds.SetData(_bounds, start, BatchBase + start, count);
            }

            private void ReleaseBatchBounds()
            {
                _batchBounds = null;
                BatchBase = -1;
            }
        }
    }
}
