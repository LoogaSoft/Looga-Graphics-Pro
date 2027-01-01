using System;
using System.Collections.Generic;
using LoogaSoft.Instancing;
using LoogaSoft.NativeMemory;
using UnityEngine;
using UnityEngine.Rendering;

namespace LoogaSoft.VirtualGeometry
{
    // Instance ranges (stage F step 8, Unreal GPU Scene shape): GPU-written instances of the shared instance store. A
    // range has one entry for its shared data and one slot for each instance. The CPU keeps no record for an instance.
    public sealed partial class VgScene
    {
        /// <summary>
        /// The first range slot. The slots of all ranges follow it in one index space with the instance slots, so the
        /// shaders read both kinds through VgLoadInstance (LoogaVgData.hlsl VG_RANGE_BASE).
        /// </summary>
        internal const int RangeSlotBase = 1 << 24;

        /// <summary>
        /// The words of one range entry: the instance tail (mesh slot, material set, flags, rendering layers), the store
        /// places (object-to-world and world-to-object byte addresses, first slot state) and the first range slot, the
        /// bounds center and the count, the bounds extents and the largest instance scale, the range wind (wind mesh,
        /// first state entry, growth, first slice entry: LoogaVgWind.hlsl VgRangeWind), and the view rules (distance,
        /// fade, falloff start, far density, then the density: <see cref="VgRangeView"/>).
        /// </summary>
        internal const int RangeWords = 28;

        // A range has at most this many slots (LoogaVgCull.compute VG_RANGE_MAX_SLOTS clamps the slot loop).
        private const int MaximumRangeSlots = 1 << 20;
        private const int MinimumRanges = 64;
        private const int MinimumRangeSlots = 1 << 14;
        // The range slots end before the next power of two above RangeSlotBase.
        private const int MaximumRangeSlotCapacity = RangeSlotBase;

        private static readonly int RangeRowsId = Shader.PropertyToID("_VgRanges");
        private static readonly int RangeOfSlotId = Shader.PropertyToID("_VgRangeOfSlot");
        private static readonly int StoreDataId = Shader.PropertyToID("_VgStoreData");
        private static readonly int StoreSlotsId = Shader.PropertyToID("_VgStoreSlots");
        private static readonly int InstanceRowsId = Shader.PropertyToID("_VgInstanceRows");

        private sealed class RangeEntry
        {
            public MeshEntry Mesh;
            public int MaterialSet;
            public uint Flags;
            public uint RenderingLayers;
            public VgRangeStore Store;
            public int FirstSlot;
            public int SlotCapacity;
            public int Count;
            public Bounds Bounds;
            public float MaximumScale;
            public VgRangeView View;
            // With a shadow distance: the last frame that a camera was within it (UpdateRangeShadows), and whether the
            // range casts. A range starts without shadows until a camera is near.
            public long ShadowFrame = long.MinValue / 4;
            public bool ShadowNear;
            // The plant shadow fade (UpdatePlantShadowFade): the last frame that it was in the fade band, and its state
            // (FadeCached, FadeBoth or FadeDynamic) since FadeStateFrame.
            public long FadeFrame = long.MinValue / 4;
            public int FadeState;
            public long FadeStateFrame;
            // The wind of the range as VgWind sets it (SetRangeWind): it gives the wind flags and row 4 of the entry.
            public VgWind.RangeWind Wind = VgWind.RangeWind.None;
            // The range left the wind dynamic set in WindLeaveFrame and stays in the dynamic views until WindLeaveFrames later.
            public bool WindLeaving;
            public long WindLeaveFrame;
            // The shadow split (UpdateShadowSplits): SplitNone, SplitFade or SplitWind, and the camera position it holds for.
            // SplitStoredFade (UpdateStoredFades): the camera position of the fade in the cached pages.
            public int SplitKind;
            public Vector3 SplitCenter;
            // The next center of a wind split: the pages under its changed slots are reported, and the next update takes it.
            public bool SplitPending;
            public Vector3 SplitNext;
            // The heights of the slots by cell (VgScene.Heights.cs), or null. Revision changes with the slot data.
            public CellHeights Heights;
            public int Revision;
        }

        private RangeEntry[] _ranges = Array.Empty<RangeEntry>();
        private readonly Stack<int> _freeRanges = new();
        private bool[] _rangeQueued = Array.Empty<bool>();
        private readonly List<int> _pendingRanges = new();
        // The bounds and the shadow flag of each range as the GPU has them. The change reports follow the GPU data.
        private Bounds[] _gpuRangeBounds = Array.Empty<Bounds>();
        private bool[] _gpuRangeCasts = Array.Empty<bool>();
        // The shadow end of the uploaded range when its changes follow the plant shadow rule (PlantRangeEnd), else 0.
        private float[] _gpuRangeEnds = Array.Empty<float>();
        private uint[] _rangeWords = Array.Empty<uint>();
        private readonly VgRangeAllocator _rangeSlots = new(0);
        // The range of each range slot (CPU copy of _VgRangeOfSlot) and the spans that the next flush uploads.
        private readonly LoogaArray<uint> _rangeOfSlot = new("VG range slots");
        private readonly List<(int First, int Count)> _pendingSlotSpans = new();
        private GraphicsBuffer _rangeBuffer;
        private GraphicsBuffer _rangeOfSlotBuffer;
        private GraphicsBuffer _noRanges;
        private GraphicsBuffer _noRangeOfSlot;
        private GraphicsBuffer _noStoreData;
        private GraphicsBuffer _noStoreSlots;

        /// <summary>The number of live ranges.</summary>
        public int RangeCount { get; private set; }

        /// <summary>The number of range entries that the range cull must scan (the highest used entry plus one).</summary>
        public int RangeHighWater { get; private set; }

        /// <summary>The number of reserved range slots (the slots of all live ranges).</summary>
        public int RangeSlotCount => _rangeSlots.Used;

        /// <summary>The number of range entries that the last flush uploaded.</summary>
        public int LastFlushRanges { get; private set; }

        /// <summary>True when the scene has no instance and no range.</summary>
        public bool IsEmpty => InstanceCount == 0 && RangeCount == 0;

        /// <summary>
        /// The most entries that one visible instance list of a view can hold: one for each instance slot and each range
        /// slot (VgFrameBuffers.EnsureInstances).
        /// </summary>
        internal int VisibleInstanceCapacity => InstanceHighWater + _rangeSlots.Used;

        /// <summary>
        /// The most entries of the visible ranges of a view: one for each instance chunk, and one for each part of a range
        /// (<see cref="ChunkSlots"/> slots, LoogaVgCull.compute AddRange).
        /// </summary>
        internal int VisibleRangeCapacity => ChunkHighWater + RangeHighWater + _rangeSlots.Used / ChunkSlots;

        #region Ranges
        /// <summary>
        /// Adds a range of GPU-written instances and returns its handle. The range draws from the flush that uploads its
        /// mesh. A shadow-casting range reports its world bounds when it starts to draw.
        /// </summary>
        public int AddRange(in VgRange range)
        {
            if (range.Mesh == null) throw new ArgumentNullException(nameof(range), "The range needs a mesh.");
            if (range.Materials == null || range.Materials.Length < range.Mesh.MaterialCount)
            {
                throw new ArgumentException("The range needs one material for each material slot of its mesh.");
            }
            if (range.Count < 1 || range.Count > MaximumRangeSlots)
            {
                throw new ArgumentOutOfRangeException(nameof(range), $"A range has 1 to {MaximumRangeSlots} instances.");
            }
            CheckStore(range.Store);
            CheckMaterials(range.Materials, range.Mesh.MaterialCount, range.Mesh.OpaqueLeafSlots);
            CheckView(range.View);
            if (VgWind.FindWindMaterial(range.Materials) != null && !(range.MaximumScale > 0f))
            {
                throw new ArgumentException("A range with skeleton wind materials needs a maximum scale above 0.",
                    nameof(range));
            }
            CheckMeshData(range.Mesh);
            VgClusterHierarchy hierarchy = NewMeshHierarchy(range.Mesh);
            CheckMeshBudget(range.Mesh, hierarchy);
            int firstSlot = AllocateRangeSlots(range.Count);

            int handle = _freeRanges.Count > 0 ? _freeRanges.Pop() : RangeHighWater++;
            if (handle >= _ranges.Length)
            {
                GrowRanges(Math.Max(MinimumRanges, _ranges.Length * 2));
            }
            var entry = new RangeEntry
            {
                Mesh = AcquireMesh(range.Mesh, hierarchy),
                MaterialSet = AcquireMaterialSet(range.Materials, range.Mesh.OpaqueLeafSlots),
                RenderingLayers = range.RenderingLayerMask,
                Store = range.Store,
                FirstSlot = firstSlot,
                SlotCapacity = range.Count,
                Count = range.Count,
                Bounds = range.WorldBounds,
                MaximumScale = range.MaximumScale,
                View = range.View
            };
            // The wind flags come from VgWind while the range moves (SetRangeWind).
            entry.Flags = (range.CastShadows ? CastShadowsFlag : 0u) |
                (range.ShadowBiasAlongLight ? ShadowAlongLightFlag : 0u) | MaterialSetFlags(entry.MaterialSet) |
                (uint)Mathf.Clamp(range.Layer, 0, 31) << LayerShift;
            _ranges[handle] = entry;
            _wind.TrackRange(handle, range.Mesh, range.Materials, range.WorldBounds, range.Count, range.MaximumScale);
            _rangeOfSlot.AsSpan().Slice(firstSlot, range.Count).Fill((uint)handle);
            _pendingSlotSpans.Add((firstSlot, range.Count));
            QueueRange(handle);
            GeometryVersion++;
            RangeCount++;
            return handle;
        }

        /// <summary>Removes a range. Its mesh leaves the pool when nothing else uses it.</summary>
        public void RemoveRange(int handle)
        {
            if (!IsRangeLive(handle)) return;

            GeometryVersion++;
            RangeEntry entry = _ranges[handle];
            _wind.UntrackRange(handle);
            ReleaseMesh(entry.Mesh);
            ReleaseMaterialSet(entry.MaterialSet);
            _rangeSlots.Free(entry.FirstSlot, entry.SlotCapacity);
            _ranges[handle] = null;
            QueueRange(handle);
            _freeRanges.Push(handle);
            RangeCount--;
        }

        /// <summary>
        /// Sets the number of instances that draw (0 to the count of <see cref="AddRange"/>). The first count slots draw.
        /// The change marks the shadow pages under a shadow-casting range.
        /// </summary>
        public void SetRangeCount(int handle, int count)
        {
            CheckRangeLive(handle);
            RangeEntry entry = _ranges[handle];
            if (count < 0 || count > entry.SlotCapacity) throw new ArgumentOutOfRangeException(nameof(count));
            if (count == entry.Count) return;

            entry.Count = count;
            ForgetHeights(entry);
            ReportRange(entry);
            QueueRange(handle);
        }

        /// <summary>
        /// Gives a range its new place in the store after the store moved its block (a compaction or a rebuild). The GPU
        /// entry changes at once, so no pass reads the moved data with the old addresses.
        /// </summary>
        public void SetRangeStore(int handle, in VgRangeStore store)
        {
            CheckRangeLive(handle);
            CheckStore(store);
            RangeEntry entry = _ranges[handle];
            entry.Store = store;
            WriteRangeWords(handle);
            if (_rangeBuffer != null && handle * RangeWords < WordCount(_rangeBuffer))
            {
                _rangeBuffer.SetData(_rangeWords, handle * RangeWords + 4, handle * RangeWords + 4, 4);
            }
        }

        /// <summary>
        /// Gives a range another shadow distance (<see cref="VgRangeView.ShadowDistance"/>). The shadow pages under it refill.
        /// </summary>
        public void SetRangeShadowDistance(int handle, float distance)
        {
            CheckRangeLive(handle);
            RangeEntry entry = _ranges[handle];
            VgRangeView view = entry.View;
            if (distance == view.ShadowDistance) return;

            // A range without a limit casts until the next test finds that no camera is near.
            if (!(view.ShadowDistance > 0f)) entry.ShadowNear = true;
            view.ShadowDistance = distance;
            CheckView(view);
            entry.View = view;
            ReportRange(entry);
            QueueRange(handle);
        }

        /// <summary>
        /// Tells the scene that a GPU pass wrote new transforms into a range. A shadow-casting range marks the shadow
        /// pages under it in the next flush.
        /// </summary>
        public void MarkRangeChanged(int handle)
        {
            CheckRangeLive(handle);
            ForgetHeights(_ranges[handle]);
            ReportRange(_ranges[handle]);
        }

        /// <summary>
        /// Sets the wind of a range (VgWind ranges): a range with state entries moves (<see cref="WindFlag"/>), a dynamic
        /// one is also in the shadow dynamic set (<see cref="WindDynamicFlag"/>). The GPU entry changes at once, because
        /// the wind pass of a camera runs after the flush of the frame. A shadow-casting range that joins or leaves the
        /// dynamic set reports its bounds, grown by the wind growth, so the cached shadow pages under it refill.
        /// </summary>
        internal void SetRangeWind(int handle, in VgWind.RangeWind wind, long frame)
        {
            if (!IsRangeLive(handle)) return;

            RangeEntry entry = _ranges[handle];
            VgWind.RangeWind previous = entry.Wind;
            entry.Wind = wind;
            bool rings = previous.Dynamic != wind.Dynamic && StepSplitWithWind(handle, entry, previous);
            // A range that leaves the dynamic set also stays in the dynamic views for WindLeaveFrames (ShadowBothFlag): the
            // cached pages take it only in a later frame. Without this overlap it cast no shadow for one frame, a band of grass
            // that flashed light when the camera moved away from it.
            if (previous.Dynamic && !wind.Dynamic)
            {
                entry.WindLeaving = true;
                entry.WindLeaveFrame = frame;
                if (!_windLeavingRanges.Contains(handle)) _windLeavingRanges.Add(handle);
            }
            else if (wind.Dynamic)
            {
                entry.WindLeaving = false;
            }
            WriteRangeWords(handle);
            // A queued range gets its entry and its slots in the next flush (its slots can map to another range before).
            if (!_rangeQueued[handle] && _rangeBuffer != null && (handle + 1) * RangeWords <= WordCount(_rangeBuffer))
            {
                _rangeBuffer.SetData(_rangeWords, handle * RangeWords, handle * RangeWords, RangeWords);
            }
            if (rings || previous.Dynamic == wind.Dynamic || entry.FadeState != FadeCached || !Casts(entry) || entry.Mesh.Offset < 0)
            {
                return;
            }

            Bounds bounds = entry.Bounds;
            bounds.Expand(2f * Mathf.Max(previous.Reach, wind.Reach) * entry.MaximumScale);
            AddReport(bounds);
        }

        // The ranges with WindLeaving (SetRangeWind).
        private readonly List<int> _windLeavingRanges = new();

        // The shadow split of a range in a dynamic shadow set: its slots near the camera (plant shadow fade) or far from it
        // (wind) cast in the cached pages, only the others in the dynamic views each frame (LoogaVgCull.compute ShadowSplitPart).
        private const int SplitNone = 0;
        private const int SplitFade = 1;
        private const int SplitWind = 2;
        // LoogaVgPlantFade.hlsl VG_SPLIT_KIND_STORED_FADE.
        private const int SplitStoredFade = 3;

        /// <summary>
        /// The camera distance in meters that a split holds for, and the margin between the cached and the dynamic slots
        /// (VgCameraRenderer.ShadowSplit; 0 turns the split off). A range takes a new split center when the camera has moved
        /// 90 % of it, and its cached pages refill.
        /// </summary>
        internal const float ShadowSplitMargin = 10f;

        // The split that the state of a range allows: a range in the plant shadow fade set (fade band outside), or a range in
        // the wind dynamic set (moving slots inside). A range in both sets, in a both state or leaving has none.
        private int WantedSplit(RangeEntry entry)
        {
            if (HasStoredFade(entry)) return SplitStoredFade;
            if (!_shadowSplit || !Casts(entry) || entry.Mesh.Offset < 0 || entry.WindLeaving) return SplitNone;
            if (entry.FadeState == FadeDynamic && !entry.Wind.Dynamic) return SplitFade;
            if (entry.Wind.Dynamic && entry.FadeState == FadeCached) return SplitWind;
            return SplitNone;
        }

        private bool _shadowSplit;

        /// <summary>
        /// Gives each range of a dynamic shadow set its split for a camera: a new kind, or a new center when the camera has
        /// moved 90 % of <see cref="ShadowSplitMargin"/> from it. A change refills the cached pages of the range (the levels
        /// finer than largestTexelSize, as the plant shadow fade). enabled false removes every split.
        /// </summary>
        internal void UpdateShadowSplits(Vector3 camera, bool enabled, float largestTexelSize, float windDistance)
        {
            _shadowSplit = enabled;
            _splitCamera = camera;
            _splitRadius = windDistance + ShadowSplitMargin;
            bool rings = VgCameraRenderer.ShadowRingRedraws;
            for (int handle = 0; handle < RangeHighWater; handle++)
            {
                RangeEntry entry = _ranges[handle];
                if (entry == null) continue;

                if (rings && enabled) WantHeights(handle, entry);
                int wanted = WantedSplit(entry);
                if (wanted == SplitNone && entry.SplitKind == SplitNone) continue;
                // UpdateStoredFades moves the center of a stored fade.
                if (wanted == SplitStoredFade && entry.SplitKind == SplitStoredFade) continue;
                if (entry.SplitPending) TakeSplitNext(handle, entry, wanted);
                bool ring = rings && wanted == SplitWind && entry.SplitKind == SplitWind;
                float limit = (ring ? SplitStep(entry.Bounds) : 0.9f) * ShadowSplitMargin;
                float moved = (camera - entry.SplitCenter).sqrMagnitude;
                if (wanted == entry.SplitKind && moved <= limit * limit) continue;

                if (ring && SplitSlotsCanChange(entry, wanted, entry.SplitCenter, camera, windDistance))
                {
                    // Only the pages under the slots that change sides draw again. The range takes the new center in the next
                    // update, with that redraw, so no shadow is missing for a frame.
                    AddSplitCells(entry, true, entry.SplitCenter, true, camera);
                    if (moved <= ShadowSplitMargin * ShadowSplitMargin)
                    {
                        entry.SplitPending = true;
                        entry.SplitNext = camera;
                    }
                    else SetSplitCenter(handle, entry, camera);
                    continue;
                }

                // A new center moves the split boundary. A range whose slots are all on one side of it for the old and the new
                // center keeps the same slots in the cached pages: only its words change. Before (Kubera World 2026-12-17)
                // every split range refilled its whole bounds each 9 m of camera travel: a 185 ms shadow fill.
                bool stored = wanted == SplitStoredFade || entry.SplitKind == SplitStoredFade;
                bool changes = stored
                    ? entry.SplitKind is SplitFade or SplitWind || wanted is SplitFade or SplitWind
                    : wanted != entry.SplitKind || SplitSlotsCanChange(entry, wanted, entry.SplitCenter, camera,
                    windDistance);
                entry.SplitKind = wanted;
                entry.SplitCenter = wanted == SplitStoredFade ? StoredFadeCenter(entry, camera) : camera;
                WriteRangeWords(handle);
                if (!_rangeQueued[handle] && _rangeBuffer != null && (handle + 1) * RangeWords <= WordCount(_rangeBuffer))
                {
                    _rangeBuffer.SetData(_rangeWords, handle * RangeWords, handle * RangeWords, RangeWords);
                }
                if (!changes) continue;

                // The slots that change from cached to dynamic and back: the cached pages under the range draw again.
                Bounds bounds = entry.Bounds;
                bounds.Expand(2f * entry.Wind.Reach * entry.MaximumScale);
                InstanceShadowSplits.NotifyStaticCastersChanged(bounds, largestTexelSize, float.PositiveInfinity);
            }
            // A slot that starts to move leaves only the levels that draw the moving casters each frame. A slot that stops goes
            // back to them, and the coarser levels draw it again in its rest pose.
            ReportSplitCells(_splitEnterCells, Mathf.Min(MovingCasterTexel, largestTexelSize));
            ReportSplitCells(_splitLeaveCells, largestTexelSize);
            _splitCellGrowth = 0f;
        }

        #region Split Rings
        // VgCameraRenderer.ShadowRingRedraws: a wind split that moves changes only the slots in a ring around the camera, so only
        // the pages under the ring draw again, as Unreal redraws the pages of the instances that change. The place of each slot
        // is only on the GPU, so the ring is a set of cells of the world with the heights of their slots (VgScene.Heights.cs).
        internal const float SplitCellSize = 2f;
        // A page fills only its changed texels while a level has at most 64 changed areas (LoogaShadowGpuPages), for all sources
        // together.
        private const int SplitReports = 24;

        private Vector3 _splitCamera;
        private float _splitRadius;
        private float _splitCellGrowth;
        // The heights of the cells whose slots start (enter) or stop (leave) to move.
        private readonly Dictionary<Vector2Int, Vector2> _splitEnterCells = new();
        private readonly Dictionary<Vector2Int, Vector2> _splitLeaveCells = new();
        private readonly Dictionary<Vector2Int, Vector2> _splitCoarseCells = new();
        private readonly List<Vector2Int> _splitOrder = new();
        private readonly List<(RectInt Cells, Vector2 Heights)> _splitRects = new();

        private static readonly Comparison<Vector2Int> s_ByRow = (a, b) => a.y != b.y ? a.y.CompareTo(b.y) : a.x.CompareTo(b.x);

        /// <summary>
        /// The texel size of the coarsest shadow level that draws the moving casters each frame. The coarser levels keep every
        /// caster in their cached pages, so a caster that starts to move changes nothing there.
        /// </summary>
        internal float MovingCasterTexel { get; set; } = float.PositiveInfinity;

        // 0.5 to 0.9 of the margin by patch, so the patches around the camera do not all draw again in one frame.
        private static float SplitStep(Bounds bounds)
        {
            return 0.5f + 0.4f * CellShare(FadeCell(bounds));
        }

        private void SetSplitCenter(int handle, RangeEntry entry, Vector3 center)
        {
            entry.SplitCenter = center;
            WriteRangeWords(handle);
            if (!_rangeQueued[handle] && _rangeBuffer != null && (handle + 1) * RangeWords <= WordCount(_rangeBuffer))
            {
                _rangeBuffer.SetData(_rangeWords, handle * RangeWords, handle * RangeWords, RangeWords);
            }
        }

        private void TakeSplitNext(int handle, RangeEntry entry, int wanted)
        {
            entry.SplitPending = false;
            if (wanted != SplitWind || entry.SplitKind != SplitWind) return;

            SetSplitCenter(handle, entry, entry.SplitNext);
        }

        // A range that joins the wind dynamic set takes its split at once, and one that leaves it drops the split. Then only the
        // slots near the camera change their place. False: the caller reports the whole range.
        private bool StepSplitWithWind(int handle, RangeEntry entry, VgWind.RangeWind previous)
        {
            if (!VgCameraRenderer.ShadowRingRedraws || !_shadowSplit || _rangeQueued[handle] || entry.FadeState != FadeCached ||
                !(entry.MaximumScale > 0f) || !Casts(entry) || entry.Mesh.Offset < 0) return false;

            if (!entry.Wind.Dynamic)
            {
                if (entry.SplitKind != SplitWind) return false;

                AddSplitCells(entry, true, entry.SplitCenter, false, default, previous.Reach);
                // The report of a waiting center is out: its slots are in the pages for the old or the new center.
                if (entry.SplitPending) AddSplitCells(entry, true, entry.SplitNext, false, default, previous.Reach);
                entry.SplitKind = SplitNone;
                entry.SplitPending = false;
                return true;
            }
            if (entry.SplitKind is SplitFade or SplitWind) return false;

            // Inside the fade band the slots also change the camera of their fade.
            bool full = VgCameraRenderer.PlantShadowFade == VgPlantShadowFade.Full;
            if (entry.View.Distance > 0f && (InPlantShadowBand(entry, _splitCamera, full, 0f) || PastPlantShadows(entry, _splitCamera) ||
                entry.SplitKind == SplitStoredFade && (InPlantShadowBand(entry, entry.SplitCenter, full, 0f) ||
                PastPlantShadows(entry, entry.SplitCenter)))) return false;

            entry.SplitKind = SplitWind;
            entry.SplitCenter = _splitCamera;
            entry.SplitPending = false;
            AddSplitCells(entry, false, default, true, entry.SplitCenter);
            return true;
        }

        // Adds the cells of a range with slots that change sides (LoogaVgCull.compute ShadowSplitPart, kind 2). Without a center
        // every slot is in the cached pages. The size of a slot is between 0 and the largest of the range.
        private void AddSplitCells(RangeEntry entry, bool hasFrom, Vector3 from, bool hasTo, Vector3 to, float reach = 0f)
        {
            Bounds bounds = entry.Bounds;
            float size = entry.Mesh.Sphere.w * entry.MaximumScale;
            _splitCellGrowth = Mathf.Max(_splitCellGrowth, size + Mathf.Max(reach, entry.Wind.Reach) * entry.MaximumScale);
            Vector3 low = bounds.min;
            Vector3 high = bounds.max;
            RectInt cells = SplitCells(bounds);
            for (int z = cells.yMin; z < cells.yMax; z++)
            {
                for (int x = cells.xMin; x < cells.xMax; x++)
                {
                    if (!TryGetCellHeights(entry, x, z, out float lowest, out float highest)) continue;

                    Bounds cell = default;
                    cell.SetMinMax(
                        new Vector3(Mathf.Max(low.x, x * SplitCellSize), lowest, Mathf.Max(low.z, z * SplitCellSize)),
                        new Vector3(Mathf.Min(high.x, (x + 1) * SplitCellSize), highest, Mathf.Min(high.z, (z + 1) * SplitCellSize)));
                    bool wasMoving = hasFrom && CanMove(cell, from, size);
                    bool wasCached = !hasFrom || FarthestDistance(cell, from) >= _splitRadius;
                    bool moves = hasTo && CanMove(cell, to, size);
                    bool isCached = !hasTo || FarthestDistance(cell, to) >= _splitRadius;
                    var key = new Vector2Int(x, z);
                    var heights = new Vector2(lowest, highest);
                    if (wasCached && moves) AddCell(_splitEnterCells, key, heights);
                    if (wasMoving && isCached) AddCell(_splitLeaveCells, key, heights);
                }
            }
        }

        private bool CanMove(Bounds cell, Vector3 center, float size)
        {
            float limit = _splitRadius + size;
            return cell.SqrDistance(center) < limit * limit;
        }

        private static void AddCell(Dictionary<Vector2Int, Vector2> cells, Vector2Int key, Vector2 heights)
        {
            if (cells.TryGetValue(key, out Vector2 other))
            {
                heights = new Vector2(Mathf.Min(heights.x, other.x), Mathf.Max(heights.y, other.y));
            }
            cells[key] = heights;
        }

        // Reports the cells in at most SplitReports boxes: larger cells when they are more.
        private void ReportSplitCells(Dictionary<Vector2Int, Vector2> cells, float largestTexelSize)
        {
            if (cells.Count == 0) return;

            float size = SplitCellSize;
            MergeSplitCells(cells, size);
            while (_splitRects.Count > SplitReports)
            {
                _splitCoarseCells.Clear();
                foreach (KeyValuePair<Vector2Int, Vector2> cell in cells)
                {
                    AddCell(_splitCoarseCells, new Vector2Int(cell.Key.x >> 1, cell.Key.y >> 1), cell.Value);
                }
                cells.Clear();
                foreach (KeyValuePair<Vector2Int, Vector2> cell in _splitCoarseCells) cells.Add(cell.Key, cell.Value);
                size *= 2f;
                MergeSplitCells(cells, size);
            }
            cells.Clear();
            foreach ((RectInt rect, Vector2 heights) in _splitRects)
            {
                Bounds bounds = default;
                bounds.SetMinMax(new Vector3(rect.xMin * size, heights.x, rect.yMin * size),
                    new Vector3(rect.xMax * size, heights.y, rect.yMax * size));
                bounds.Expand(2f * _splitCellGrowth);
                InstanceShadowSplits.NotifyStaticCastersChanged(bounds, largestTexelSize, float.PositiveInfinity);
            }
        }

        // The cells as rectangles: rows of cells, and equal rows one above the other. A low sun makes a high box cover many
        // pages, so cells join only while their heights stay near each other (the slope of a hill splits them).
        private void MergeSplitCells(Dictionary<Vector2Int, Vector2> cells, float size)
        {
            _splitOrder.Clear();
            _splitOrder.AddRange(cells.Keys);
            _splitOrder.Sort(s_ByRow);
            _splitRects.Clear();
            for (int index = 0; index < _splitOrder.Count;)
            {
                Vector2Int first = _splitOrder[index];
                Vector2 heights = cells[first];
                int count = 1;
                while (index + count < _splitOrder.Count && _splitOrder[index + count] == first + new Vector2Int(count, 0))
                {
                    Vector2 other = cells[_splitOrder[index + count]];
                    if (!HeightsJoin(heights, other, size)) break;

                    heights = new Vector2(Mathf.Min(heights.x, other.x), Mathf.Max(heights.y, other.y));
                    count++;
                }
                index += count;
                int below = _splitRects.FindIndex(rect => rect.Cells.xMin == first.x && rect.Cells.width == count &&
                    rect.Cells.yMax == first.y && HeightsJoin(rect.Heights, heights, size));
                if (below < 0)
                {
                    _splitRects.Add((new RectInt(first.x, first.y, count, 1), heights));
                    continue;
                }
                (RectInt cellsBelow, Vector2 heightsBelow) = _splitRects[below];
                cellsBelow.height++;
                _splitRects[below] = (cellsBelow, new Vector2(Mathf.Min(heights.x, heightsBelow.x), Mathf.Max(heights.y, heightsBelow.y)));
            }
        }

        private static bool HeightsJoin(Vector2 heights, Vector2 other, float size)
        {
            float joined = Mathf.Max(heights.y, other.y) - Mathf.Min(heights.x, other.x);
            return joined <= Mathf.Max(heights.y - heights.x, other.y - other.x) + 0.5f * size;
        }
        #endregion

        // False when every slot of the range is dynamic for both split centers (LoogaVgCull.compute ShadowSplitPart): fade, the
        // nearest point of the range bounds is at or past the start of the fade band less the margin; wind, the farthest point is
        // within the wind distance plus the margin. Then no slot moves between the cached pages and the dynamic views.
        private static bool SplitSlotsCanChange(RangeEntry entry, int kind, Vector3 from, Vector3 to, float windDistance)
        {
            Bounds bounds = entry.Bounds;
            if (kind == SplitFade)
            {
                VgRangeView view = entry.View;
                if (!(view.Distance > 0f)) return false;

                float end = view.ShadowDistance > 0f ? Mathf.Min(view.ShadowDistance, view.Distance) : view.Distance;
                float band = view.FadeDistance > 0f ? Mathf.Min(view.FadeDistance, end) : 0.25f * end;
                float start = end - band - ShadowSplitMargin;
                return Mathf.Sqrt(bounds.SqrDistance(from)) < start || Mathf.Sqrt(bounds.SqrDistance(to)) < start;
            }
            if (kind == SplitWind)
            {
                float limit = windDistance + ShadowSplitMargin;
                return FarthestDistance(bounds, from) >= limit || FarthestDistance(bounds, to) >= limit;
            }
            return true;
        }

        private static float FarthestDistance(Bounds bounds, Vector3 point)
        {
            Vector3 low = bounds.min - point;
            Vector3 high = bounds.max - point;
            float x = Mathf.Max(Mathf.Abs(low.x), Mathf.Abs(high.x));
            float y = Mathf.Max(Mathf.Abs(low.y), Mathf.Abs(high.y));
            float z = Mathf.Max(Mathf.Abs(low.z), Mathf.Abs(high.z));
            return Mathf.Sqrt(x * x + y * y + z * z);
        }

        // Ends the overlap of the ranges that left the wind dynamic set WindLeaveFrames or more frames ago (StepWindLeaves).
        private void StepRangeWindLeaves(long frame)
        {
            for (int index = _windLeavingRanges.Count - 1; index >= 0; index--)
            {
                int handle = _windLeavingRanges[index];
                RangeEntry entry = handle < _ranges.Length ? _ranges[handle] : null;
                if (entry != null && entry.WindLeaving && frame - entry.WindLeaveFrame < WindLeaveFrames) continue;

                _windLeavingRanges.RemoveAt(index);
                if (entry == null || !entry.WindLeaving) continue;

                entry.WindLeaving = false;
                WriteRangeWords(handle);
                if (!_rangeQueued[handle] && _rangeBuffer != null && (handle + 1) * RangeWords <= WordCount(_rangeBuffer))
                {
                    _rangeBuffer.SetData(_rangeWords, handle * RangeWords, handle * RangeWords, RangeWords);
                }
            }
        }

        // True when a range casts shadows now: a shadow-casting range without a shadow distance, or one near a camera.
        private static bool Casts(RangeEntry entry)
        {
            return (entry.Flags & CastShadowsFlag) != 0 && (!(entry.View.ShadowDistance > 0f) || entry.ShadowNear);
        }

        /// <summary>
        /// The shadow casters of the ranges with a shadow distance (<see cref="VgRangeView.ShadowDistance"/>), for one
        /// camera: a range casts while its bounds are within the distance of a camera of this or the last frame, as the
        /// wind dynamic set. It leaves only past the distance over 0.8, so it does not flicker at the border. A change
        /// writes the GPU entry at once and reports the range bounds, so the cached shadow pages under it refill. Call it
        /// before the flush of each camera frame, also in a frame without shadow views.
        /// </summary>
        internal void UpdateRangeShadows(Vector3 camera, int frame)
        {
            for (int handle = 0; handle < RangeHighWater; handle++)
            {
                RangeEntry entry = _ranges[handle];
                if (entry == null || !(entry.View.ShadowDistance > 0f) || (entry.Flags & CastShadowsFlag) == 0) continue;

                float limit = entry.View.ShadowDistance * (entry.ShadowNear ? 1.25f : 1f);
                if (entry.Bounds.SqrDistance(camera) <= limit * limit) entry.ShadowFrame = frame;
                bool near = frame - entry.ShadowFrame <= 1;
                if (near == entry.ShadowNear) continue;

                entry.ShadowNear = near;
                WriteRangeWords(handle);
                if (!_rangeQueued[handle] && _rangeBuffer != null &&
                    (handle + 1) * RangeWords <= WordCount(_rangeBuffer))
                {
                    _rangeBuffer.SetData(_rangeWords, handle * RangeWords, handle * RangeWords, RangeWords);
                }
                if (entry.Mesh.Offset >= 0 && entry.Count > 0)
                {
                    Bounds bounds = entry.Bounds;
                    bounds.Expand(2f * entry.Wind.Reach * entry.MaximumScale);
                    AddReport(bounds);
                }
            }
        }

        /// <summary>
        /// The plant shadow fade (VgCameraRenderer.PlantShadowFade): a range whose slots fade in the shadows for a camera of
        /// this or the last frame (InPlantShadowBand) is in the shadow dynamic set, as a wind range near the camera: the
        /// cached fills skip it, and the dynamic views draw it each frame with the fade of the camera. A range that joins or
        /// leaves reports its bounds once, for the levels where it casts (not the coarse ones, below largestTexelSize).
        /// Returns the ranges in the set and the farthest end of their shadows in fadeEnd.
        /// </summary>
        internal int UpdatePlantShadowFade(Vector3 camera, int frame, bool full, float largestTexelSize, out float fadeEnd)
        {
            int count = 0;
            fadeEnd = 0f;
            for (int handle = 0; handle < RangeHighWater; handle++)
            {
                RangeEntry entry = _ranges[handle];
                if (entry == null) continue;

                bool wanted = entry.View.Distance > 0f && (entry.Flags & CastShadowsFlag) != 0 && entry.Mesh.Offset >= 0 &&
                    entry.Count > 0 &&
                    !CanStoreFade(entry) &&
                    InPlantShadowBand(entry, camera, full, entry.FadeState != FadeCached ? PlantShadowBandMargin : 0f);
                if (wanted) entry.FadeFrame = frame;
                StepFadeState(handle, frame - entry.FadeFrame <= 1, frame, largestTexelSize);
                if (entry.FadeState == FadeCached) continue;

                count++;
                fadeEnd = Mathf.Max(fadeEnd, PlantShadowEnd(entry.View));
            }
            return count;
        }

        #region Stored Shadow Fade
        // Stored fade (VgCameraRenderer.StoredPlantShadowFade): the cached pages hold the fading slots of a range, as Unreal
        // keeps each instance in the cached pages until the pages draw again. The fade of a range then belongs to a stored
        // camera position. The position moves when the distance of the range from the camera has changed by about
        // StoredFadeStep, and only then do the pages under the range draw again.
        internal const float StoredFadeStep = 6f;
        // The ranges of one cell share their pages, so they move together. The cell with the largest error moves in a frame, so
        // the page fills of a moving camera spread over the frames. With a fast camera more cells move: those whose error is
        // over StoredFadeLate steps, at most StoredFadeCells.
        private const int StoredFadeCells = 3;
        private const float StoredFadeLate = 2f;
        private const float StoredFadeCellSize = 40f;
        // A range whose distance is wrong by more than this (a camera cut) moves at once.
        private const float StoredFadeJump = 40f;

        // Above 0, the stored fades are ahead of the camera by this distance in meters (VgCameraRenderer.StoredPlantShadowLead):
        // the cached pages hold the shadows that the camera needs after it came this much closer, and they draw again only then. A
        // camera that moves away redraws nothing: the pages keep the shadows until they draw for another reason, as in Unreal.
        // Infinity: every slot casts in the finer levels, and no step draws them again.
        private float _storedFadeLead;

        private bool _storedFade;
        private readonly Vector2Int[] _fadeCells = new Vector2Int[StoredFadeCells];
        private readonly float[] _fadeErrors = new float[StoredFadeCells];
        private readonly Dictionary<Vector2Int, Bounds> _fadeReports = new();

        /// <summary>The range refills of the stored shadow fade in the last update, by cell.</summary>
        internal int LastStoredFadeCells { get; private set; }

        // The wind draws the slots of a range in the wind dynamic set each frame: there the fade follows the camera.
        private bool CanStoreFade(RangeEntry entry)
        {
            return _storedFade && !entry.Wind.Dynamic && !entry.WindLeaving;
        }

        private bool HasStoredFade(RangeEntry entry)
        {
            return CanStoreFade(entry) && entry.FadeState == FadeCached && entry.View.Distance > 0f && Casts(entry) &&
                entry.Mesh.Offset >= 0;
        }

        /// <summary>
        /// Moves the stored fade positions of the ranges to the camera, a few cells in each frame, and reports the bounds of
        /// each moved cell. Call before <see cref="UpdatePlantShadowFade"/>. full: the shadows also thin with the plants. lead:
        /// the distance of the stored fades ahead of the camera (0: none). After a change of lead the caller refills the pages
        /// (<see cref="ReportPlantShadowRanges"/>).
        /// </summary>
        internal void UpdateStoredFades(Vector3 camera, bool enabled, bool full, float largestTexelSize, float lead = 0f)
        {
            _storedFade = enabled;
            LastStoredFadeCells = 0;
            if (_storedFadeLead != lead)
            {
                _storedFadeLead = lead;
                for (int handle = 0; handle < RangeHighWater; handle++)
                {
                    RangeEntry entry = _ranges[handle];
                    if (entry != null && entry.SplitKind == SplitStoredFade) MoveStoredFade(handle, entry, camera);
                }
            }
            if (!enabled || float.IsPositiveInfinity(lead)) return;

            Array.Clear(_fadeErrors, 0, StoredFadeCells);
            for (int handle = 0; handle < RangeHighWater; handle++)
            {
                RangeEntry entry = _ranges[handle];
                if (entry == null || entry.SplitKind != SplitStoredFade || !HasStoredFade(entry)) continue;

                Vector2Int cell = FadeCell(entry.Bounds);
                float error = StoredFadeError(entry, camera) / FadeCellStep(cell);
                // The camera moved away: the pages hold more shadows than it needs. New pages use the new position.
                if (lead > 0f && error * FadeCellStep(cell) < -StoredFadeStep && StoredFadeChanges(entry, camera, full))
                {
                    MoveStoredFade(handle, entry, camera);
                }
                if (error <= 1f || !StoredFadeChanges(entry, camera, full)) continue;

                InsertFadeCell(cell, error);
            }
            float largest = 0f;
            foreach (float error in _fadeErrors) largest = Mathf.Max(largest, error);
            if (largest <= 0f) return;

            for (int index = 0; index < StoredFadeCells; index++)
            {
                if (_fadeErrors[index] < largest && _fadeErrors[index] <= StoredFadeLate) _fadeErrors[index] = 0f;
            }

            float step = lead > 0f ? lead : StoredFadeStep;
            _fadeReports.Clear();
            for (int handle = 0; handle < RangeHighWater; handle++)
            {
                RangeEntry entry = _ranges[handle];
                if (entry == null || entry.SplitKind != SplitStoredFade || !HasStoredFade(entry)) continue;

                Vector2Int cell = FadeCell(entry.Bounds);
                float error = StoredFadeError(entry, camera);
                if (error < lead + StoredFadeJump && (error < 0.5f * step || !IsFadeCell(cell))) continue;
                if (!StoredFadeChanges(entry, camera, full)) continue;

                MoveStoredFade(handle, entry, camera);
                Bounds bounds = entry.Bounds;
                bounds.Expand(2f * entry.Wind.Reach * entry.MaximumScale);
                if (_fadeReports.TryGetValue(cell, out Bounds report)) bounds.Encapsulate(report);
                _fadeReports[cell] = bounds;
            }
            foreach (Bounds bounds in _fadeReports.Values)
            {
                InstanceShadowSplits.NotifyStaticCastersChanged(bounds, largestTexelSize, float.PositiveInfinity);
            }
            LastStoredFadeCells = _fadeReports.Count;
        }

        // The position that the fade of a range stores for a camera: the camera, or a position nearer to the range by the lead.
        private Vector3 StoredFadeCenter(RangeEntry entry, Vector3 camera)
        {
            if (!(_storedFadeLead > 0f)) return camera;

            return float.IsPositiveInfinity(_storedFadeLead)
                ? entry.Bounds.center
                : Vector3.MoveTowards(camera, entry.Bounds.center, _storedFadeLead);
        }

        private void MoveStoredFade(int handle, RangeEntry entry, Vector3 camera)
        {
            entry.SplitCenter = StoredFadeCenter(entry, camera);
            WriteRangeWords(handle);
            if (!_rangeQueued[handle] && _rangeBuffer != null && (handle + 1) * RangeWords <= WordCount(_rangeBuffer))
            {
                _rangeBuffer.SetData(_rangeWords, handle * RangeWords, handle * RangeWords, RangeWords);
            }
        }

        private static Vector2Int FadeCell(Bounds bounds)
        {
            return new Vector2Int(Mathf.FloorToInt(bounds.center.x / StoredFadeCellSize),
                Mathf.FloorToInt(bounds.center.z / StoredFadeCellSize));
        }

        // 0.75 to 1.25 of the step by cell, so the cells do not all move after the same distance.
        // With a lead, 0.6 to 0.95 of it: the pages draw again before a shadow is missing.
        private float FadeCellStep(Vector2Int cell)
        {
            float share = CellShare(cell);
            return _storedFadeLead > 0f ? _storedFadeLead * (0.6f + 0.35f * share) : StoredFadeStep * (0.75f + 0.5f * share);
        }

        // A fixed random value of a cell, 0 to 1.
        internal static float CellShare(Vector2Int cell)
        {
            uint hash = (uint)cell.x * 73856093u ^ (uint)cell.y * 19349663u;
            hash = (hash ^ (hash >> 15)) * 2246822519u;
            return (hash >> 16) / 65535f;
        }

        // About the largest change of the camera distance of a slot since the range stored its position: the change at the
        // bounds center, and a part of the move across the view for the slots beside it. With a lead: how much closer the camera
        // came (below 0: it moved away).
        private float StoredFadeError(RangeEntry entry, Vector3 camera)
        {
            Vector3 center = entry.Bounds.center;
            if (_storedFadeLead > 0f)
            {
                return Vector3.Distance(center, entry.SplitCenter) + _storedFadeLead - Vector3.Distance(center, camera) +
                    0.2f * Mathf.Max(0f, Vector3.Distance(camera, entry.SplitCenter) - _storedFadeLead);
            }
            return Mathf.Abs(Vector3.Distance(center, camera) - Vector3.Distance(center, entry.SplitCenter)) +
                0.2f * Vector3.Distance(camera, entry.SplitCenter);
        }

        // False when every slot has the same whole or empty shadow for both positions.
        private bool StoredFadeChanges(RangeEntry entry, Vector3 camera, bool full)
        {
            Vector3 position = StoredFadeCenter(entry, camera);
            return InPlantShadowBand(entry, position, full, 0f) || InPlantShadowBand(entry, entry.SplitCenter, full, 0f) ||
                PastPlantShadows(entry, position) != PastPlantShadows(entry, entry.SplitCenter);
        }

        private static bool PastPlantShadows(RangeEntry entry, Vector3 position)
        {
            return Mathf.Sqrt(entry.Bounds.SqrDistance(position)) >= PlantShadowEnd(entry.View);
        }

        // Keeps the cells with the largest errors.
        private void InsertFadeCell(Vector2Int cell, float error)
        {
            int place = StoredFadeCells - 1;
            for (int index = 0; index < StoredFadeCells; index++)
            {
                if (_fadeErrors[index] > 0f && _fadeCells[index] == cell)
                {
                    _fadeErrors[index] = Mathf.Max(_fadeErrors[index], error);
                    return;
                }
                if (_fadeErrors[index] < _fadeErrors[place]) place = index;
            }
            if (error <= _fadeErrors[place]) return;

            _fadeCells[place] = cell;
            _fadeErrors[place] = error;
        }

        private bool IsFadeCell(Vector2Int cell)
        {
            for (int index = 0; index < StoredFadeCells; index++)
            {
                if (_fadeErrors[index] > 0f && _fadeCells[index] == cell) return true;
            }
            return false;
        }
        #endregion

        /// <summary>Takes every range out of the plant shadow dynamic set (the fade is off).</summary>
        internal void ClearPlantShadowFade()
        {
            for (int handle = 0; handle < RangeHighWater; handle++)
            {
                RangeEntry entry = _ranges[handle];
                if (entry == null || entry.FadeState == FadeCached) continue;

                SetFadeState(handle, FadeCached, 0, entry.FadeState == FadeDynamic, float.PositiveInfinity);
            }
        }

        /// <summary>
        /// Refills the cached shadow pages of every casting range with view rules: the plant shadow fade mode changed.
        /// </summary>
        internal void ReportPlantShadowRanges()
        {
            for (int handle = 0; handle < RangeHighWater; handle++)
            {
                RangeEntry entry = _ranges[handle];
                if (entry == null || !(entry.View.Distance > 0f) || !Casts(entry) || entry.Mesh.Offset < 0) continue;

                Bounds bounds = entry.Bounds;
                bounds.Expand(2f * entry.Wind.Reach * entry.MaximumScale);
                AddReport(bounds);
            }
        }

        // A range leaves the plant shadow dynamic set only this far past the band, so it does not flicker at the border.
        private const float PlantShadowBandMargin = 4f;

        // The plant shadow fade states of a range: in the cached fills, in both (for FadeBothFrames), in the dynamic views.
        private const int FadeCached = 0;
        private const int FadeBoth = 1;
        private const int FadeDynamic = 2;
        // The frames that a range stays in both the cached fills and the dynamic views when it moves between them: the
        // cached pages under it refill meanwhile, so it never misses its shadow (a flash of light ground).
        private const int FadeBothFrames = 30;

        // Cached -> both -> dynamic when the range enters the fade band, dynamic -> both -> cached when it leaves. The cached
        // pages refill when the range leaves the cached fills (both -> dynamic) and when it returns to them (dynamic -> both).
        private void StepFadeState(int handle, bool wanted, int frame, float largestTexelSize)
        {
            RangeEntry entry = _ranges[handle];
            bool held = frame - entry.FadeStateFrame >= FadeBothFrames;
            switch (entry.FadeState)
            {
                case FadeCached when wanted:
                    SetFadeState(handle, FadeBoth, frame, false, largestTexelSize);
                    break;
                case FadeBoth when held:
                    SetFadeState(handle, wanted ? FadeDynamic : FadeCached, frame, wanted, largestTexelSize);
                    break;
                case FadeDynamic when !wanted:
                    SetFadeState(handle, FadeBoth, frame, true, largestTexelSize);
                    break;
            }
        }

        private void SetFadeState(int handle, int state, long frame, bool refill, float largestTexelSize)
        {
            RangeEntry entry = _ranges[handle];
            entry.FadeState = state;
            entry.FadeStateFrame = frame;
            WriteRangeWords(handle);
            if (!_rangeQueued[handle] && _rangeBuffer != null && (handle + 1) * RangeWords <= WordCount(_rangeBuffer))
            {
                _rangeBuffer.SetData(_rangeWords, handle * RangeWords, handle * RangeWords, RangeWords);
            }
            if (!refill || entry.Wind.Dynamic || !Casts(entry) || entry.Mesh.Offset < 0) return;

            Bounds bounds = entry.Bounds;
            bounds.Expand(2f * entry.Wind.Reach * entry.MaximumScale);
            // Only the levels where the range casts: the cached coarse levels hold every caster of their whole window.
            InstanceShadowSplits.NotifyStaticCastersChanged(bounds, largestTexelSize, float.PositiveInfinity);
        }

        // The end of the shadows of a range (LoogaVgPlantFade.hlsl VgRangeSlotRule).
        private static float PlantShadowEnd(VgRangeView view)
        {
            return view.ShadowDistance > 0f ? Mathf.Min(view.ShadowDistance, view.Distance) : view.Distance;
        }

        // True when the slots of a range can have a shadow fade amount between 0 and 1 for a camera at position
        // (LoogaVgPlantFade.hlsl VgRangeSlotRule): the range reaches into the fade band before the end of its shadows, or
        // with full, from the start of its thinning or view fade to that end.
        private static bool InPlantShadowBand(RangeEntry entry, Vector3 position, bool full, float margin)
        {
            VgRangeView view = entry.View;
            float end = PlantShadowEnd(view);
            float start = end - (view.FadeDistance > 0f ? Mathf.Min(view.FadeDistance, end) : 0.25f * end);
            if (full)
            {
                if (view.FadeDistance > 0f) start = Mathf.Min(start, view.Distance - view.FadeDistance);
                if (view.FalloffDistance > 0f) start = Mathf.Min(start, view.FalloffDistance);
            }
            Bounds bounds = entry.Bounds;
            Vector3 corner = new Vector3(Mathf.Abs(position.x - bounds.center.x), Mathf.Abs(position.y - bounds.center.y),
                Mathf.Abs(position.z - bounds.center.z)) + bounds.extents;
            return corner.magnitude > start - margin && Mathf.Sqrt(bounds.SqrDistance(position)) < end + margin;
        }

        /// <summary>True when the handle is a live range.</summary>
        public bool IsRangeLive(int handle)
        {
            return handle >= 0 && handle < RangeHighWater && _ranges[handle] != null;
        }

        /// <summary>True when the mesh data of a live range is in the GPU pool, so the range draws.</summary>
        public bool IsRangeMeshResident(int handle)
        {
            CheckRangeLive(handle);
            return _ranges[handle].Mesh.Offset >= 0;
        }

        /// <summary>The first range slot of a live range (relative to <see cref="RangeSlotBase"/>).</summary>
        internal int GetRangeFirstSlot(int handle)
        {
            CheckRangeLive(handle);
            return _ranges[handle].FirstSlot;
        }

        /// <summary>The CPU copy of a range entry (<see cref="RangeWords"/> words).</summary>
        internal ReadOnlySpan<uint> GetRangeWords(int handle)
        {
            return new ReadOnlySpan<uint>(_rangeWords, handle * RangeWords, RangeWords);
        }

        private void CheckRangeLive(int handle)
        {
            if (!IsRangeLive(handle)) throw new ArgumentException("The range handle is not live.", nameof(handle));
        }

        private static void CheckView(in VgRangeView view)
        {
            if (!(view.ShadowDistance >= 0f) || float.IsInfinity(view.ShadowDistance))
            {
                throw new ArgumentException("The range shadow distance must be finite and 0 or more.", "range");
            }
            if (!(view.Distance > 0f)) return;

            if (!(view.Density > 0f && view.Density <= 1f) || !(view.FarDensity >= 0f && view.FarDensity <= 1f) ||
                !(view.FadeDistance >= 0f) || !(view.FalloffDistance >= 0f) || float.IsInfinity(view.Distance))
            {
                throw new ArgumentException("The range view rules need a finite distance, a density in (0, 1], a far " +
                    "density in [0, 1] and distances of 0 or more.", "range");
            }
        }

        // The shaders load 16-byte rows of the store, so the matrix addresses must be multiples of 16.
        private static void CheckStore(in VgRangeStore store)
        {
            if (store.ObjectToWorldAddress < 0 || store.WorldToObjectAddress < 0 || store.FirstSlotState < 0 ||
                (store.ObjectToWorldAddress & 15) != 0 || (store.WorldToObjectAddress & 15) != 0)
            {
                throw new ArgumentException("The range store addresses must be positive multiples of 16.",
                    nameof(store));
            }
        }

        // A change of the instances of a range: the shadow pages under a range that draws now refill.
        private void ReportRange(RangeEntry entry)
        {
            GeometryVersion++;
            if (Casts(entry) && entry.Mesh.Offset >= 0) AddRangeReport(entry.Bounds, PlantRangeEnd(entry));
        }

        /// <summary>
        /// The finest texel size of the coarse shadow levels while the shadows of the ranges with camera view rules follow
        /// the plant fade (VgShadowCaster sets it in each frame), else infinity. Such a range casts only into the finer
        /// levels and only within its shadow end (LoogaVgCull.compute VgCullRanges), so a change of its instances refills
        /// only those levels there. The streaming of the grass and detail cells adds and writes ranges at about 150 to
        /// 350 m from a moving camera: each change of a 40 m cell refilled hundreds of pages of every level, with the
        /// trees and the terrain in them (Kubera World 2026-12-21, walking at north2: 5 to 15 ms frames every few frames).
        /// </summary>
        internal float PlantRefillTexel { get; set; } = float.PositiveInfinity;

        // The shadow end of a range whose changes follow the plant shadow rule (PlantRefillTexel), else 0.
        private float PlantRangeEnd(RangeEntry entry)
        {
            if (float.IsPositiveInfinity(PlantRefillTexel) || !(entry.View.Distance > 0f)) return 0f;

            return PlantShadowEnd(entry.View) + (_storedFade ? _storedFadeLead : 0f);
        }

        // The plant range changes of this flush: bounds and shadow end (ReportChanges).
        private readonly List<(Bounds Bounds, float End)> _plantReports = new();

        private void AddRangeReport(Bounds bounds, float end)
        {
            if (end > 0f) _plantReports.Add((bounds, end));
            else AddReport(bounds);
        }

        // A new patch of plants has one range for each kind of plant, and each range can report two times (its upload and its GPU
        // write). One area for the patch keeps the changed areas of a frame below the limit up to which a page redraws only
        // its changed texels (LoogaShadowGpuPages). The ranges of a patch follow each other in the list.
        internal static void MergePlantReports(List<(Bounds Bounds, float End)> reports)
        {
            const int searched = 32;
            const float growth = 1.3f;
            int kept = 0;
            for (int index = 0; index < reports.Count; index++)
            {
                (Bounds bounds, float end) = reports[index];
                bool merged = false;
                for (int other = kept - 1; other >= Math.Max(0, kept - searched) && !merged; other--)
                {
                    if (reports[other].End != end) continue;

                    Bounds union = reports[other].Bounds;
                    float largest = Math.Max(Footprint(union), Footprint(bounds));
                    union.Encapsulate(bounds);
                    if (Footprint(union) > growth * largest) continue;

                    reports[other] = (union, end);
                    merged = true;
                }
                if (!merged) reports[kept++] = (bounds, end);
            }
            reports.RemoveRange(kept, reports.Count - kept);
        }

        private static float Footprint(Bounds bounds)
        {
            return bounds.size.x * bounds.size.z;
        }

        // The plant range changes refill only the finer levels within their shadow end. The tests turn the reports off with
        // a null change sink.
        private void ReportPlantRanges()
        {
            if (ChangeSink != null)
            {
                MergePlantReports(_plantReports);
                foreach ((Bounds bounds, float end) in _plantReports)
                {
                    InstanceShadowSplits.NotifyStaticCastersChanged(bounds, PlantRefillTexel, end);
                }
            }
            LastFlushPlantReports = _plantReports.Count;
            _plantReports.Clear();
        }

        /// <summary>The plant range changes that the last flush reported (<see cref="PlantRefillTexel"/>).</summary>
        internal int LastFlushPlantReports { get; private set; }

        private void QueueRange(int handle)
        {
            if (_rangeQueued[handle]) return;

            _rangeQueued[handle] = true;
            _pendingRanges.Add(handle);
        }

        private int AllocateRangeSlots(int count)
        {
            if (_rangeSlots.TryAllocate(count, out int first)) return first;

            long capacity = Math.Max(Math.Max(MinimumRangeSlots, (long)_rangeSlots.Capacity * 2),
                (long)_rangeSlots.Capacity + count);
            if (capacity > MaximumRangeSlotCapacity)
            {
                throw new InvalidOperationException("Virtual geometry has no free range slots (16 M).");
            }
            _rangeSlots.Grow((int)capacity);
            _rangeOfSlot.Resize((int)capacity);
            _rangeSlots.TryAllocate(count, out first);
            return first;
        }

        private void GrowRanges(int capacity)
        {
            Array.Resize(ref _ranges, capacity);
            Array.Resize(ref _rangeQueued, capacity);
            Array.Resize(ref _gpuRangeBounds, capacity);
            Array.Resize(ref _gpuRangeCasts, capacity);
            Array.Resize(ref _gpuRangeEnds, capacity);
            int first = _rangeWords.Length / RangeWords;
            Array.Resize(ref _rangeWords, capacity * RangeWords);
            for (int range = first; range < capacity; range++)
            {
                _rangeWords[range * RangeWords] = DeadMesh;
            }
        }

        // The CPU copy of a range entry. A range draws only while its mesh is resident (DeadMesh before).
        private void WriteRangeWords(int handle)
        {
            int word = handle * RangeWords;
            RangeEntry entry = _ranges[handle];
            if (entry == null)
            {
                Array.Clear(_rangeWords, word, RangeWords);
                _rangeWords[word] = DeadMesh;
                return;
            }
            _rangeWords[word] = entry.Mesh.Offset >= 0 ? (uint)entry.Mesh.Slot : DeadMesh;
            _rangeWords[word + 1] = (uint)entry.MaterialSet;
            // A split range is in both shadow kinds; each slot takes one of them (LoogaVgCull.compute ShadowSplitPart).
            int split = entry.SplitKind == WantedSplit(entry) ? entry.SplitKind : SplitNone;
            uint windFlags = (entry.Wind.StateStart >= 0 ? WindFlag : 0u) |
                (entry.Wind.Dynamic || entry.FadeState == FadeDynamic ? WindDynamicFlag : 0u) |
                (!entry.Wind.Dynamic && entry.FadeState == FadeBoth ? ShadowBothFlag : 0u) |
                (entry.WindLeaving && entry.FadeState != FadeDynamic ? ShadowBothFlag : 0u) |
                (split is SplitFade or SplitWind ? ShadowBothFlag : 0u);
            _rangeWords[word + 2] = (Casts(entry) ? entry.Flags : entry.Flags & ~CastShadowsFlag) | windFlags;
            _rangeWords[word + 3] = entry.RenderingLayers;
            _rangeWords[word + 4] = (uint)entry.Store.ObjectToWorldAddress;
            _rangeWords[word + 5] = (uint)entry.Store.WorldToObjectAddress;
            _rangeWords[word + 6] = (uint)entry.Store.FirstSlotState;
            _rangeWords[word + 7] = (uint)entry.FirstSlot;
            WriteVector(_rangeWords, word + 8, entry.Bounds.center, 0f);
            _rangeWords[word + 11] = (uint)entry.Count;
            WriteVector(_rangeWords, word + 12, entry.Bounds.extents, entry.MaximumScale);
            bool moving = entry.Wind.StateStart >= 0;
            _rangeWords[word + 16] = moving ? (uint)entry.Wind.Mesh : 0u;
            _rangeWords[word + 17] = moving ? (uint)entry.Wind.StateStart : VgWind.Inactive;
            _rangeWords[word + 18] = (uint)BitConverter.SingleToInt32Bits(moving ? entry.Wind.Reach : 0f);
            _rangeWords[word + 19] = moving ? (uint)entry.Wind.SliceStart : 0u;
            VgRangeView view = entry.View;
            bool rules = view.Distance > 0f;
            WriteVector4(_rangeWords, word + 20, rules ?
                new Vector4(view.Distance, view.FadeDistance, view.FalloffDistance, view.FarDensity) : Vector4.zero);
            // y: the shadow distance, for the plant shadow fade (LoogaVgPlantFade.hlsl VgRangeSlotRule).
            WriteVector4(_rangeWords, word + 24,
                new Vector4(rules ? view.Density : 1f, rules ? Mathf.Max(view.ShadowDistance, 0f) : 0f, 0f, 0f));
            // z, w: the split center from the bounds center (three half floats) and the split kind (bits 16 to 31 of w).
            Vector3 offset = split != SplitNone ? entry.SplitCenter - entry.Bounds.center : Vector3.zero;
            _rangeWords[word + 26] = Mathf.FloatToHalf(offset.x) | (uint)Mathf.FloatToHalf(offset.y) << 16;
            _rangeWords[word + 27] = Mathf.FloatToHalf(offset.z) | (uint)split << 16;
        }
        #endregion

        #region Range Upload
        private bool RangesPending => _pendingRanges.Count > 0 || _pendingSlotSpans.Count > 0;

        // Uploads the changed range entries and range slots. A range whose mesh waits for a later flush stays queued and
        // keeps a dead entry on the GPU.
        private void UploadRanges()
        {
            LastFlushRanges = 0;
            if (!RangesPending) return;

            // The cull of a scene with only ranges binds the instance rows too.
            if (_instances == null)
            {
                if (_instanceCapacity == 0) GrowInstances(MinimumInstances);
                ResizeInstanceBuffer();
            }
            if (_rangeBuffer == null || WordCount(_rangeBuffer) < _ranges.Length * RangeWords)
            {
                _rangeBuffer?.Release();
                _rangeBuffer = CreateRows(Math.Max(MinimumRanges, _ranges.Length) * RangeWords, "Looga VG Ranges");
                using var dead = new VgWords(WordCount(_rangeBuffer));
                for (int word = 0; word < dead.Length; word += RangeWords)
                {
                    dead[word] = DeadMesh;
                }
                _rangeBuffer.SetData(dead.AsNativeArray());
                // The new buffer gets every range entry, also the ones that the GPU had before.
                for (int range = 0; range < RangeHighWater; range++)
                {
                    WriteRangeWords(range);
                }
                _rangeBuffer.SetData(_rangeWords, 0, 0, RangeHighWater * RangeWords);
            }
            if (_rangeOfSlotBuffer == null || _rangeOfSlotBuffer.count < _rangeOfSlot.Length)
            {
                _rangeOfSlotBuffer?.Release();
                _rangeOfSlotBuffer = new GraphicsBuffer(GraphicsBuffer.Target.Structured,
                    Math.Max(MinimumRangeSlots, _rangeOfSlot.Length), 4) { name = "Looga VG Range Of Slot" };
                _rangeOfSlotBuffer.SetData(_rangeOfSlot.AsNativeArray());
                _pendingSlotSpans.Clear();
            }
            foreach ((int first, int count) in _pendingSlotSpans)
            {
                _rangeOfSlotBuffer.SetData(_rangeOfSlot.AsNativeArray(), first, first, count);
            }
            _pendingSlotSpans.Clear();

            int kept = 0;
            for (int index = 0; index < _pendingRanges.Count; index++)
            {
                int range = _pendingRanges[index];
                RangeEntry entry = _ranges[range];
                bool hidden = entry != null && entry.Mesh.Offset < 0;
                // A range of a failed mesh does not wait: the mesh never uploads.
                bool waiting = hidden && !entry.Mesh.Failed;
                WriteRangeWords(range);
                _rangeBuffer.SetData(_rangeWords, range * RangeWords, range * RangeWords, RangeWords);
                LastFlushRanges++;

                bool casts = entry != null && !hidden && Casts(entry) && entry.Count > 0;
                Bounds bounds = casts ? entry.Bounds : default;
                if (_gpuRangeCasts[range] && (!casts || _gpuRangeBounds[range] != bounds))
                {
                    AddRangeReport(_gpuRangeBounds[range], _gpuRangeEnds[range]);
                }
                float end = casts ? PlantRangeEnd(entry) : 0f;
                if (casts && (!_gpuRangeCasts[range] || _gpuRangeBounds[range] != bounds))
                {
                    AddRangeReport(bounds, end);
                }
                _gpuRangeBounds[range] = bounds;
                _gpuRangeCasts[range] = casts;
                _gpuRangeEnds[range] = end;
                if (waiting)
                {
                    _pendingRanges[kept++] = range;
                }
                else
                {
                    _rangeQueued[range] = false;
                }
            }
            _pendingRanges.RemoveRange(kept, _pendingRanges.Count - kept);
        }
        #endregion

        #region Range Binding
        /// <summary>
        /// Binds the instance records, the range entries and the store to a compute kernel: every buffer that
        /// VgLoadInstance reads (LoogaVgData.hlsl).
        /// </summary>
        internal void BindInstances(CommandBuffer cmd, ComputeShader shader, int kernel)
        {
            EnsureRangePlaceholders();
            cmd.SetComputeBufferParam(shader, kernel, InstanceRowsId, _instances);
            cmd.SetComputeBufferParam(shader, kernel, RangeRowsId, _rangeBuffer ?? _noRanges);
            cmd.SetComputeBufferParam(shader, kernel, RangeOfSlotId, _rangeOfSlotBuffer ?? _noRangeOfSlot);
            cmd.SetComputeBufferParam(shader, kernel, StoreDataId, InstanceStore.Data ?? _noStoreData);
            cmd.SetComputeBufferParam(shader, kernel, StoreSlotsId, InstanceStore.SlotStates ?? _noStoreSlots);
        }

        /// <summary>
        /// Binds the buffers of <see cref="BindInstances(CommandBuffer, ComputeShader, int)"/> and the per-instance
        /// material values (LoogaVgInstanceProperties.hlsl) as globals.
        /// </summary>
        internal void BindInstances(CommandBuffer cmd)
        {
            EnsureRangePlaceholders();
            cmd.SetGlobalBuffer(InstanceRowsId, _instances);
            cmd.SetGlobalBuffer(RangeRowsId, _rangeBuffer ?? _noRanges);
            cmd.SetGlobalBuffer(RangeOfSlotId, _rangeOfSlotBuffer ?? _noRangeOfSlot);
            cmd.SetGlobalBuffer(StoreDataId, InstanceStore.Data ?? _noStoreData);
            cmd.SetGlobalBuffer(StoreSlotsId, InstanceStore.SlotStates ?? _noStoreSlots);
            BindInstanceProperties(cmd);
        }

        /// <summary>
        /// Binds the buffers of <see cref="BindInstances(CommandBuffer, ComputeShader, int)"/> and the per-instance
        /// material values (LoogaVgInstanceProperties.hlsl) as globals.
        /// </summary>
        internal void BindInstances(RasterCommandBuffer cmd)
        {
            EnsureRangePlaceholders();
            cmd.SetGlobalBuffer(InstanceRowsId, _instances);
            cmd.SetGlobalBuffer(RangeRowsId, _rangeBuffer ?? _noRanges);
            cmd.SetGlobalBuffer(RangeOfSlotId, _rangeOfSlotBuffer ?? _noRangeOfSlot);
            cmd.SetGlobalBuffer(StoreDataId, InstanceStore.Data ?? _noStoreData);
            cmd.SetGlobalBuffer(StoreSlotsId, InstanceStore.SlotStates ?? _noStoreSlots);
            BindInstanceProperties(cmd);
        }

        /// <summary>The range entries for the range cull (a placeholder without ranges).</summary>
        internal GraphicsBuffer RangeRows
        {
            get
            {
                EnsureRangePlaceholders();
                return _rangeBuffer ?? _noRanges;
            }
        }

        // A missing binding would keep the global of an earlier scene, possibly a released buffer.
        private void EnsureRangePlaceholders()
        {
            if (_noRanges != null) return;

            _noRanges = CreateRows(RangeWords, "Looga VG No Ranges");
            var dead = new uint[RangeWords];
            dead[0] = DeadMesh;
            _noRanges.SetData(dead);
            _noRangeOfSlot = new GraphicsBuffer(GraphicsBuffer.Target.Structured, 1, 4) { name = "Looga VG No Range Slots" };
            _noRangeOfSlot.SetData(new uint[1]);
            _noStoreData = new GraphicsBuffer(GraphicsBuffer.Target.Raw, 16, 4) { name = "Looga VG No Store Data" };
            _noStoreData.SetData(new uint[16]);
            _noStoreSlots = new GraphicsBuffer(GraphicsBuffer.Target.Structured, 1, 8) { name = "Looga VG No Store Slots" };
            _noStoreSlots.SetData(new uint[2]);
        }

        private void ReleaseRangeBuffers()
        {
            _rangeBuffer?.Release();
            _rangeOfSlotBuffer?.Release();
            _noRanges?.Release();
            _noRangeOfSlot?.Release();
            _noStoreData?.Release();
            _noStoreSlots?.Release();
            _rangeBuffer = null;
            _rangeOfSlotBuffer = null;
            _noRanges = null;
            _noRangeOfSlot = null;
            _noStoreData = null;
            _noStoreSlots = null;
        }
        #endregion
    }
}
