using System;
using System.Collections.Generic;
using Unity.Profiling;
using UnityEngine;
using UnityEngine.Experimental.Rendering;
using UnityEngine.Rendering;

namespace LoogaSoft.Shadows
{
    /// <summary>
    /// Page table and physical page pool of the main light's clipmap levels (virtual shadow pages). Frames of doubling
    /// levels use a GPU-owned table (<see cref="LoogaShadowGpuPages"/>). In other frames the CPU owns the table (below):
    /// engine shadow casters are recorded on the CPU, so the CPU must know which pages to render.
    /// Receiver-driven allocation (stage C1): a window page gets a physical page only when the resolve can read it.
    /// The marks of the resolve (LoogaShadowPageMarking) arrive one or more frames late, so the table extends them by
    /// a margin that follows the motion of each level window, adds the pages of the next coarser level under the
    /// wanted pages (the resolve reads that level for a page without a physical page) and keeps every window page of
    /// the last level. A page stays for a few frames after it was last wanted. Without marks (first frames, a changed
    /// light) every window page is wanted.
    /// Pool size (stage C1 step 3): the static part follows the allocated pages (one pool row of headroom) and the
    /// dynamic part follows the read-back merge count (with headroom). Each part grows before it overflows and shrinks
    /// after it stayed too large. The pool rows have a fixed width, so a resize keeps every static page: a page past
    /// the new static part moves to a free page.
    /// A level's pages live in the slots of its toroidal table (32 x 32 pages). The window (17 x 17 pages) never holds
    /// two pages of one slot, so the slots replace a page dictionary.
    /// A paged level is a cached level (LoogaShadowCasterCache) without a cache texture. Its static pages hold the
    /// level's static casters (stage C1 step 3): Allocate runs before the cache rects are planned, the level draws only
    /// its fill rects (GetFillRects: new pages, pages under changed casters, the window's scroll strips) into its atlas
    /// tile, and ExecuteCopies copies exactly those texels into the pages before the tile is cleared. The level's
    /// atlas tile is scratch space for the other casters (dynamic casters). Each frame a merge pass gives every
    /// allocated page that the tile draws into a dynamic page = the nearer of static page and tile, and points the
    /// table entry at it. The resolve therefore reads one page per texel.
    /// The pool stores depth as R32 uint bits (positive floats order like their bits), so GPU casters
    /// (<see cref="ILoogaShadowPageCaster"/>) can write it with atomics. In scratch frames they draw in the static page
    /// write pass, between the copies and the merges.
    /// Budget (stage C1 step 4): a camera's pool holds at most its budget of pages. The levels keep their pages from the
    /// coarsest, each with room for its dynamic pages; the first level that does not fit keeps the pages nearest the
    /// camera and finer levels keep none, so their receivers read a coarser level (coarser shadows, no holes). Under
    /// pressure the last level merges first (it has no coarser level); a finer page without a dynamic page reads the
    /// next coarser level.
    /// </summary>
    internal sealed class LoogaShadowPageTable : IDisposable
    {
        public const int PageTexels = LoogaShadowPageStatistics.PageTexels;
        // A physical page stores one more column and row (the apron, LoogaFillPageAprons).
        private const int PageStride = PageTexels + 1;
        public const int TableSize = LoogaShadowPageStatistics.TableSize;
        public const int LevelCount = LoogaShadowPageStatistics.LevelCount;
        public const int LevelEntries = TableSize * TableSize;
        // The pages on each axis of one group of LoogaPropagatePageEntries.
        private const int PropagateGroupSize = 32;

        private const int CopyGroupSize = 8;
        // Level difference + 1 of an entry that points at a page of its own level (LoogaEncodePageEntry in
        // LoogaShadowPages.hlsl).
        private const uint EntrySameLevel = 1u << 28;

        // A page stays allocated for these frames after it was last wanted, so marks that move back and forth do not
        // copy the page again.
        private const int KeepFrames = 8;
        // Marks older than this (frames) are not used: every window page is wanted.
        private const int MaximumMarksAge = 30;
        // Pages around each mark, at rest. The motion margin adds to it.
        private const int RestMarginPages = 1;
        // Per frame, the held window motion falls to this part of its value (the margin follows a stop slowly).
        private const float MotionDecay = 0.9f;
        // Dynamic pages: room for this many times the read-back merge count (plus MinimumDynamicPages). The merge count
        // arrives late, so the part grows when the count passes DynamicGrowRatio of it, before the merge drops casters.
        private const float DynamicHeadroom = 1.25f;
        private const float DynamicGrowRatio = 0.9f;
        private const int MinimumDynamicPages = 16;
        // A part of the pool shrinks after the pages it needs (peak, with headroom) stayed at least ShrinkRows pool rows
        // below it for ShrinkFrames.
        private const int ShrinkRows = 2;
        private const int ShrinkFrames = 120;
        // Merge counters (read back): the dynamic page allocator, the merged pages of each level (with the pages that
        // got no dynamic page), the pages that read the coarser level instead, and the last level's pages that lost
        // their dynamic casters (LoogaMergeDynamicPages).
        private const int CounterLevels = 1;
        private const int CounterFallbacks = CounterLevels + LevelCount;
        private const int CounterDropped = CounterFallbacks + 1;
        // The engine caster probe (LoogaProbeEngineCasters).
        private const int CounterEngine = CounterDropped + 1;
        private const int CounterCount = CounterEngine + 1;

        private static readonly int CopySourceId = Shader.PropertyToID("_LoogaPageCopySource");
        private static readonly int PoolOutputId = Shader.PropertyToID("_LoogaPagePoolOutput");
        private static readonly int CopiesId = Shader.PropertyToID("_LoogaPageCopies");
        private static readonly int CopyPoolId = Shader.PropertyToID("_LoogaPageCopyPool");
        private static readonly int CopySourceDataId = Shader.PropertyToID("_LoogaPageCopySourceData");
        private static readonly int RegionsId = Shader.PropertyToID("_LoogaPageCopyRegions");
        private static readonly int MergeTileId = Shader.PropertyToID("_LoogaPageMergeTile");
        private static readonly int MergePagesId = Shader.PropertyToID("_LoogaPageMergePages");
        private static readonly int MergeCounterId = Shader.PropertyToID("_LoogaPageMergeCounter");
        private static readonly int MergeDataId = Shader.PropertyToID("_LoogaPageMergeData");
        private static readonly int MergeRangeId = Shader.PropertyToID("_LoogaPageMergeRange");
        private static readonly int DynamicMarksId = Shader.PropertyToID("_LoogaPageDynamicMarks");
        private static readonly int DynamicLookupId = Shader.PropertyToID("_LoogaPageDynamicLookup");
        private static readonly int TableOutputId = Shader.PropertyToID("_LoogaPageTableOutput");
        private static readonly int PageTableId = Shader.PropertyToID("_LoogaPageTable");
        private static readonly int PagePoolId = Shader.PropertyToID("_LoogaPagePool");
        private static readonly int PagePoolDataId = Shader.PropertyToID("_LoogaPagePoolData");
        private static readonly int PageFallbackId = Shader.PropertyToID("_LoogaPageFallback");
        private static readonly int PageDepthRowsId = Shader.PropertyToID("_LoogaPageDepthRows");
        private static readonly int PropagationWindowsId = Shader.PropertyToID("_LoogaPagePropagationWindows");
        private static readonly int PropagationDataId = Shader.PropertyToID("_LoogaPagePropagationData");
        private static readonly int EngineProbeId = Shader.PropertyToID("_LoogaEngineProbe");
        private static readonly int EngineProbeSizeId = Shader.PropertyToID("_LoogaEngineProbeSize");
        private static readonly int MoveSourceId = Shader.PropertyToID("_LoogaPageMoveSource");
        private static readonly int MovesId = Shader.PropertyToID("_LoogaPageMoves");
        private static readonly int MoveDataId = Shader.PropertyToID("_LoogaPageMoveData");
        private static readonly int WriteLookupId = Shader.PropertyToID("_LoogaPageWriteLookup");
        private static readonly int GpuCountersId = Shader.PropertyToID("_LoogaPageGpuCounters");
        private static readonly int GpuFreeId = Shader.PropertyToID("_LoogaPageGpuFree");
        private static readonly int MergeGpuId = Shader.PropertyToID("_LoogaPageMergeGpu");

        // Page writes (stage D2, LoogaShadowPageWrite.hlsl): window pages per level side in the lookup, and the entry of
        // a page without a physical page.
        private const int WriteWindow = 32;
        private const uint WriteNoPage = 0xFFFFFFFFu;

        /// <summary>
        /// The values that decide a level's page grid and stored depth. A new texel size or light rotation frees the
        /// level's pages; a new light depth or depth range copies them again.
        /// </summary>
        public struct LevelKey : IEquatable<LevelKey>
        {
            public float TexelSize;
            public Quaternion LightRotation;
            // The held depth of the level centre along the light (LoogaShadowCasterCache.HoldLightDepth) and the depth
            // range. They decide the stored depth. The depth row of the level's shadow transform is not compared: it
            // changes by float rounding whenever the level window moves.
            public float LightDepth;
            public float DepthRange;
            // Depth row of the level's shadow transform (the coarser-level fallback uses the depth offset of two levels).
            public Vector4 DepthRow;

            public bool Equals(LevelKey other)
            {
                return TexelSize == other.TexelSize &&
                    LightRotation.Equals(other.LightRotation) &&
                    LightDepth == other.LightDepth &&
                    DepthRange == other.DepthRange;
            }
        }

        /// <summary>
        /// This frame's static casters of a paged level, drawn into the level's atlas tile. Rects are in level texels:
        /// the fill rects (cleared, then drawn: their texels replace the page texels) and the owed rects that get their
        /// engine casters this frame (drawn over: the page keeps the nearer depth). Only these texels of the tile hold
        /// static casters, so the copies take exactly these rects.
        /// </summary>
        public sealed class LevelSource
        {
            public const int MaximumRects = 8;

            public bool Paged;
            // The level's atlas tile holds static casters after its clear (owed engine casters, the page check
            // reference): most allocated pages of the level merge this frame.
            public bool TileHasStatics;
            public int FillCount;
            public readonly RectInt[] Fill = new RectInt[MaximumRects];
            public int OwedCount;
            public readonly RectInt[] Owed = new RectInt[MaximumRects];

            public void Reset()
            {
                Paged = false;
                TileHasStatics = false;
                FillCount = 0;
                OwedCount = 0;
            }

            public void AddFill(RectInt rect)
            {
                if (FillCount < MaximumRects)
                    Fill[FillCount++] = rect;
            }

            public void AddOwed(RectInt rect)
            {
                if (OwedCount < MaximumRects)
                    Owed[OwedCount++] = rect;
            }
        }

        /// <summary>The pages of one camera: pool, GPU table and this frame's copies.</summary>
        internal sealed class CameraState
        {
            // The GPU-owned table (stage D2 step 4), or null: the CPU owns the table.
            public LoogaShadowGpuPages Gpu;
            public RenderTexture Pool;
            // Physical pages per pool row (fixed for the state: a resize changes only the rows) and the rows.
            public int PoolPages;
            public int PoolRows;
            // Physical pages 0 to StaticPages - 1 hold static pages; the next DynamicPages hold this frame's merges.
            public int StaticPages;
            public int DynamicPages;
            // Pool sizing: the largest allocated pages and merge count since the part last fitted, and the frames that
            // each part stayed too large.
            public int PeakActivePages;
            public int PeakDynamicPages;
            public int StaticLowFrames;
            public int DynamicLowFrames;
            public bool HasDynamicCount;
            public GraphicsBuffer TableBuffer;
            public GraphicsBuffer CopyBuffer;
            // Per copy: the page texels to copy and the copy mode (LoogaCopyPages).
            public GraphicsBuffer RegionBuffer;
            public readonly List<CopyRegion> Regions = new();
            // The Frame of the last Prepare: the frame's copies and merge are ready.
            public int PreparedFrame = -1;
            public GraphicsBuffer MergeBuffer;
            public GraphicsBuffer CounterBuffer;
            public Action<AsyncGPUReadbackRequest> OnCounterReadback;
            public bool CounterReadbackPending;
            public int LastDynamicPages;
            public int LastFallbackPages;
            // Merged pages of each level in the last read-back merge.
            public readonly int[] LevelDynamicPages = new int[LevelCount];
            // This frame's budget (pages), active pages per level after the budget, and wanted pages the budget denied.
            public int BudgetPages;
            public readonly int[] LevelActivePages = new int[LevelCount];
            public int DeniedPages;
            // The window pages of each level in WindowPages (levels in order, so the last level's pages come last).
            public readonly int[] LevelWindowPageCount = new int[LevelCount];
            // The dynamic pages of the frame whose merge count is read back, and the merged pages that it dropped.
            public int LastDroppedPages;
            // The allocated window pages of the paged levels: level texel of the first texel (x, y), table index,
            // static page.
            public readonly List<PageCopy> WindowPages = new();
            public readonly uint[] Table = new uint[LevelCount * LevelEntries];
            // Page writes (stage D2): per level, the pool texel of each window page's first texel (x | y << 16).
            public readonly uint[] WriteLookup = new uint[LevelCount * WriteWindow * WriteWindow];
            public GraphicsBuffer WriteLookupBuffer;
            // The lookup of the dynamic page writes (stage D2 step 3), written by the merge.
            public GraphicsBuffer DynamicLookupBuffer;
            public readonly List<PageCopy> Copies = new();
            public readonly Stack<int> FreePages = new();
            // Per table slot: the physical page (-1: none), its global page, true until its first copy, and the frame
            // that last wanted the page.
            public readonly int[] SlotPages = CreateSlots(-1);
            public readonly Vector2Int[] SlotKeys = new Vector2Int[LevelCount * LevelEntries];
            public readonly bool[] SlotNew = new bool[LevelCount * LevelEntries];
            public readonly int[] SlotWanted = CreateSlots(int.MinValue / 2);
            public readonly bool[] LevelHasPages = new bool[LevelCount];
            // The levels with pages this frame (Allocate).
            public readonly bool[] Paged = new bool[LevelCount];
            public readonly LevelKey[] LevelKeys = new LevelKey[LevelCount];
            public readonly bool[] HasLevelKey = new bool[LevelCount];
            public readonly Vector2Int[] WindowFirstPage = new Vector2Int[LevelCount];
            public readonly Vector2Int[] WindowLastPage = new Vector2Int[LevelCount];
            public readonly Vector2Int[] WindowFirstTexel = new Vector2Int[LevelCount];
            // The window motion of each level in texels per frame, held with a decay: positive and negative x and y.
            public readonly bool[] HasPreviousWindow = new bool[LevelCount];
            public readonly Vector2Int[] PreviousFirstTexel = new Vector2Int[LevelCount];
            public readonly Vector2[] MotionPositive = new Vector2[LevelCount];
            public readonly Vector2[] MotionNegative = new Vector2[LevelCount];
            // The window's move this frame in texels (zero without a previous window or after a texel size change).
            public readonly Vector2Int[] WindowShift = new Vector2Int[LevelCount];
            public readonly int[] LevelFirstCopy = new int[LevelCount];
            public readonly int[] LevelCopyCount = new int[LevelCount];
            // The first LevelFillCopyCount copies of a level replace texels (fill rects); the rest keep the nearer
            // depth (owed rects).
            public readonly int[] LevelFillCopyCount = new int[LevelCount];
            // Per level, the map to the next coarser level for a page without a physical page (GetFallback,
            // LoogaShadowPages.hlsl). 0 for a level without a fallback.
            public readonly Vector4[] Fallback = new Vector4[LevelCount];
            // Per level, x: the depth row w of the level's shadow transform. A propagated entry reads a coarser page,
            // and the resolve adds the difference of the two values to its comparison depth.
            public readonly Vector4[] DepthRows = new Vector4[LevelCount];
            // Stage C2 step 6d1: the frame's empty entries point at the nearest coarser page (PropagateEntries).
            public bool PropagatesEntries;
            // Per level, the window for the propagation pass: first global page (x, y), pages per row (z), paged (w).
            public readonly Vector4[] PropagationWindows = new Vector4[LevelCount];
            public int ClipmapCount;
            public int TileResolution;
            public int Frame;
            public int ResidentWindowPages;
            public int MarksAge;
        }

        /// <summary>
        /// A page entry for the GPU: level texel of the page's first texel, then the level (copies) or the table index
        /// (merges), then the physical page.
        /// </summary>
        internal struct PageCopy
        {
            public int X;
            public int Y;
            public int Level;
            public int PhysicalPage;
        }

        /// <summary>The page texels of a copy: x = first texel (x | y << 16), y = end texel, z = 1 to keep the nearer depth.</summary>
        internal struct CopyRegion
        {
            public uint First;
            public uint End;
            public uint KeepNearer;
            public uint Unused;
        }

        private readonly Dictionary<Camera, CameraState> _states = new();
        private readonly List<Camera> _destroyedCameras = new();
        private readonly LoogaShadowPageTarget _pageTarget = new();
        // Scratch of GetFillRects: rects of window pages, then rects of level texels.
        private readonly List<RectInt> _fillRects = new();
        private readonly List<RectInt> _texelRects = new();
        private LoogaShadowCasterViews _casterViews;
        private int[] _levelViews;
        private ComputeShader _shader;
        private int _copyKernel;
        private int _mergeKernel;
        private int _apronKernel;
        private int _moveKernel;
        private int _propagateKernel;
        private int _probeKernel;
        // The GPU-owned table: its kernels, and buffers for the kernels of a CPU-owned table.
        private LoogaShadowGpuPages.Kernels _gpuKernels;
        private GraphicsBuffer _noGpuBuffer;
        // Pool resize: the kept static pages (x: old physical page, y: new physical page).
        private readonly List<Vector2Int> _moves = new();
        private GraphicsBuffer _moveBuffer;
        // Scratch of KeepNearestPages: distance and slot of each active page.
        private readonly List<long> _nearestPages = new();

        public bool IsSupported => _shader != null && SystemInfo.supportsComputeShaders;

        /// <summary>Pages copied into the pool by the last Prepare.</summary>
        public int LastCopiedPages { get; private set; }

        /// <summary>Window pages with a physical page in the last Prepare.</summary>
        public int LastResidentPages { get; private set; }

        /// <summary>Static physical pages of the pool in the last Prepare.</summary>
        public int LastPoolPages { get; private set; }

        /// <summary>Dynamic physical pages of the pool in the last Prepare (the merge can use this many).</summary>
        public int LastDynamicCapacity { get; private set; }

        /// <summary>Age in frames of the marks of the last Prepare; -1 when it had no marks.</summary>
        public int LastMarksAge { get; private set; }

        // Levels of the last Prepare whose key changed: only the stored depth (pages copy again), or the grid (pages
        // freed). For diagnostics.
        internal int DepthKeyChanges { get; private set; }
        internal int GridKeyChanges { get; private set; }

        /// <summary>
        /// Window pages with dynamic casters in the last read-back merge (one or more frames late), with the pages that
        /// did not get a dynamic page.
        /// </summary>
        public int LastDynamicPages { get; private set; }

        /// <summary>
        /// Last-level pages of the last read-back merge that did not get a dynamic page (the pool was full): they lost
        /// their dynamic casters in that frame. A finer page reads the next coarser level instead (LastFallbackPages).
        /// </summary>
        public int LastDroppedPages { get; private set; }

        /// <summary>
        /// Pages of the last read-back merge that did not get a dynamic page and read the next coarser level instead.
        /// </summary>
        public int LastFallbackPages { get; private set; }

        /// <summary>Wanted window pages that the budget left without a physical page in the last Prepare.</summary>
        public int LastDeniedPages { get; private set; }

        /// <summary>The budget (physical pages) of the last Prepare.</summary>
        public int LastBudgetPages { get; private set; }

        /// <summary>Bytes of one physical page (R32, apron included).</summary>
        public const int PageBytes = PageStride * PageStride * sizeof(uint);

        /// <summary>The physical pages of a budget in MB.</summary>
        public static int GetBudgetPages(float megabytes)
        {
            return (int)Math.Min(int.MaxValue, Math.Max(megabytes, 0f) * 1048576.0 / PageBytes);
        }

        /// <summary>This frame's views of the GPU-driven casters (the level view index per level, or -1).</summary>
        public void SetCasterViews(LoogaShadowCasterViews views, int[] levelViews)
        {
            _casterViews = views;
            _levelViews = levelViews;
        }

        public void SetShader(ComputeShader shader)
        {
            if (_shader == shader)
                return;

            _shader = shader;
            if (_shader == null)
                return;

            _copyKernel = _shader.FindKernel("LoogaCopyPages");
            _mergeKernel = _shader.FindKernel("LoogaMergeDynamicPages");
            _apronKernel = _shader.FindKernel("LoogaFillPageAprons");
            _moveKernel = _shader.FindKernel("LoogaMovePages");
            _propagateKernel = _shader.FindKernel("LoogaPropagatePageEntries");
            _probeKernel = _shader.FindKernel("LoogaProbeEngineCasters");
        }

        /// <summary>The compute shader of the GPU-owned table (LoogaShadowPageTable.compute).</summary>
        public void SetGpuShader(ComputeShader shader)
        {
            if (shader != null && _gpuKernels?.Shader != shader)
                _gpuKernels = new LoogaShadowGpuPages.Kernels(shader);
        }

        public bool SupportsGpuTable => _gpuKernels != null;

        /// <summary>
        /// Starts a frame with the GPU-owned table (stage D2 step 4): the level windows and keys. Then call
        /// <see cref="PlanGpuLevel"/> for each paged level. The GPU allocates the pages after the marks
        /// (<see cref="ExecuteAllocate"/>). The arguments are those of <see cref="Allocate"/>. maximumPenumbra: the largest
        /// penumbra of the resolve (world units). kernelRadiusScale: LoogaShadowResolvedSettings.KernelRadiusScale.
        /// </summary>
        public bool BeginGpuFrame(Camera camera, int clipmapCount, int tileResolution, Vector4[] pageOrigins,
            LevelKey[] levelKeys, bool[] paged, int budgetPages, Vector2[] cameraPages, float maximumPenumbra,
            float kernelRadiusScale)
        {
            if (!IsSupported || !SupportsGpuTable || camera == null)
                return false;

            using ProfilerMarker.AutoScope scope = AllocateMarker.Auto();
            RemoveDestroyedCameras();
            // The floor: the resident pages of a level with their dynamic pages, two times.
            budgetPages = Mathf.Max(budgetPages,
                2 * WindowPagesPerLevel(LoogaShadowGpuPages.ResidentWindowPages * PageTexels));
            CameraState state = GetOrCreateState(camera, clipmapCount, tileResolution, budgetPages, true);
            state.BudgetPages = budgetPages;
            state.Frame++;
            DepthKeyChanges = 0;
            GridKeyChanges = 0;
            state.Gpu.BeginFrame(camera, levelKeys[0].LightRotation, state.Frame);
            for (int level = 0; level < LevelCount; level++)
            {
                state.Paged[level] = level < clipmapCount && paged[level];
                state.DepthRows[level] = new Vector4(level < clipmapCount ? levelKeys[level].DepthRow.w : 0f, 0f, 0f, 0f);
                state.Fallback[level] = Vector4.zero;
                if (level >= clipmapCount)
                    continue;

                bool free = !state.Paged[level] || !state.HasLevelKey[level];
                bool refill = false;
                if (!free && !state.LevelKeys[level].Equals(levelKeys[level]))
                {
                    LevelKey previous = state.LevelKeys[level];
                    // Only the stored depth changed (held light depth): the pages stay and draw again.
                    refill = previous.TexelSize == levelKeys[level].TexelSize &&
                        previous.LightRotation.Equals(levelKeys[level].LightRotation);
                    free = !refill;
                    DepthKeyChanges += refill ? 1 : 0;
                    GridKeyChanges += free ? 1 : 0;
                }

                state.LevelKeys[level] = levelKeys[level];
                state.HasLevelKey[level] = state.Paged[level];
                var firstTexel = new Vector2Int((int)pageOrigins[level].x, (int)pageOrigins[level].y);
                Vector2Int lastTexel = firstTexel + Vector2Int.one * (tileResolution - 1);
                state.WindowFirstPage[level] = new Vector2Int(firstTexel.x >> 7, firstTexel.y >> 7);
                state.WindowLastPage[level] = new Vector2Int(lastTexel.x >> 7, lastTexel.y >> 7);
                state.WindowFirstTexel[level] = firstTexel;
                // The sample reach of the marks (LoogaShadowPageMarking).
                float pageSize = levelKeys[level].TexelSize * PageTexels;
                float reach = Mathf.Min(maximumPenumbra,
                    0.225f * levelKeys[level].TexelSize * tileResolution * kernelRadiusScale) / pageSize + 2f / PageTexels;
                state.Gpu.SetLevel(level, state.Paged[level], state.WindowFirstPage[level], cameraPages[level], reach, free,
                    refill);
            }

            return true;
        }

        /// <summary>
        /// The planned pages of a level in a frame with the GPU-owned table (<see cref="LoogaShadowGpuPages.PlanLevel"/>).
        /// Returns their bounds in level texels (empty: none).
        /// </summary>
        public RectInt PlanGpuLevel(Camera camera, int level, bool refillAll, RectInt changed,
            ReadOnlySpan<RectInt> changedRects, bool all)
        {
            return _states.TryGetValue(camera, out CameraState state) && state.Gpu != null
                ? state.Gpu.PlanLevel(level, refillAll, changed, changedRects, all)
                : default;
        }

        /// <summary>
        /// Takes the planned pages of a level out of the frame (<see cref="LoogaShadowGpuPages.TryDeferLevel"/>). Call after
        /// PlanGpuLevel of all levels.
        /// </summary>
        public bool TryDeferGpuLevel(Camera camera, int level)
        {
            return _states.TryGetValue(camera, out CameraState state) && state.Gpu != null && state.Gpu.TryDeferLevel(level);
        }

        /// <summary>The GPU-owned table of a camera, or null.</summary>
        public LoogaShadowGpuPages GetGpuPages(Camera camera)
        {
            return camera != null && _states.TryGetValue(camera, out CameraState state) ? state.Gpu : null;
        }

        /// <summary>Allocates the pages of the frame on the GPU from the frame's marks (GPU-owned table).</summary>
        public void ExecuteAllocate(CommandBuffer cmd, CameraState state, GraphicsBuffer marks)
        {
            state.Gpu.RecordAllocate(cmd, marks, state.TableBuffer, state.CounterBuffer);
        }

        /// <summary>
        /// Gives the wanted window pages of each paged level a physical page and updates the table data. Call before
        /// the cache rects are planned: a new page needs its static casters drawn (GetFillRects). marks are the newest
        /// read-back marks of the camera (null: none) and marksAge their age in frames. budgetPages limits the camera's
        /// pool (at least two windows of the last level); cameraPages is the camera position in global pages per level
        /// (the budget keeps the pages nearest it). Returns false when the camera cannot use pages.
        /// </summary>
        public bool Allocate(
            Camera camera,
            int clipmapCount,
            int tileResolution,
            Vector4[] pageOrigins,
            LevelKey[] levelKeys,
            bool[] paged,
            LoogaShadowPageStatistics marks,
            int marksAge,
            int budgetPages,
            Vector2[] cameraPages)
        {
            if (!IsSupported || camera == null)
                return false;

            using ProfilerMarker.AutoScope scope = AllocateMarker.Auto();
            RemoveDestroyedCameras();
            budgetPages = Mathf.Max(budgetPages, 2 * WindowPagesPerLevel(tileResolution));
            CameraState state = GetOrCreateState(camera, clipmapCount, tileResolution, budgetPages, false);
            state.BudgetPages = budgetPages;
            state.Frame++;
            state.MarksAge = marks != null ? marksAge : -1;
            for (int level = 0; level < LevelCount; level++)
            {
                state.Paged[level] = level < clipmapCount && paged[level];
                state.Fallback[level] = Vector4.zero;
                state.DepthRows[level] = new Vector4(level < clipmapCount ? levelKeys[level].DepthRow.w : 0f, 0f, 0f, 0f);
            }

            DepthKeyChanges = 0;
            GridKeyChanges = 0;
            for (int level = 0; level < clipmapCount; level++)
            {
                // Window texels of the last frame to window texels of this frame (0: no motion history).
                float motionScale = 1f;
                if (!state.Paged[level] || !state.HasLevelKey[level])
                {
                    // A level without its cache this frame keeps no pages: their content is unknown when it comes
                    // back, and the cache refills then anyway.
                    FreeLevel(state, level);
                    motionScale = 0f;
                }
                else if (!state.LevelKeys[level].Equals(levelKeys[level]))
                {
                    LevelKey previous = state.LevelKeys[level];
                    if (previous.TexelSize == levelKeys[level].TexelSize &&
                        previous.LightRotation.Equals(levelKeys[level].LightRotation))
                    {
                        // Only the stored depth changed (held light depth): the pages stay and draw again.
                        RefreshLevel(state, level);
                        DepthKeyChanges++;
                    }
                    else
                    {
                        // A new grid: no page stays. The marks of the old grid map onto the new one.
                        FreeLevel(state, level);
                        motionScale = previous.LightRotation.Equals(levelKeys[level].LightRotation)
                            ? previous.TexelSize / levelKeys[level].TexelSize
                            : 0f;
                        GridKeyChanges++;
                    }
                }

                state.LevelKeys[level] = levelKeys[level];
                state.HasLevelKey[level] = state.Paged[level];
                var firstTexel = new Vector2Int((int)pageOrigins[level].x, (int)pageOrigins[level].y);
                Vector2Int lastTexel = firstTexel + Vector2Int.one * (tileResolution - 1);
                // Arithmetic shifts, so negative texels go to the page below them.
                state.WindowFirstPage[level] = new Vector2Int(firstTexel.x >> 7, firstTexel.y >> 7);
                state.WindowLastPage[level] = new Vector2Int(lastTexel.x >> 7, lastTexel.y >> 7);
                state.WindowFirstTexel[level] = firstTexel;
                UpdateMotion(state, level, state.Paged[level], motionScale);
            }

            // Finer levels first: a level wants the pages under the wanted pages of the finer level.
            for (int level = 0; level < clipmapCount; level++)
            {
                if (state.Paged[level])
                    MarkWantedPages(state, level, levelKeys, marks, marksAge);
            }

            for (int level = 0; level < LevelCount; level++)
                state.LevelActivePages[level] = state.Paged[level] ? ReleaseUnwantedPages(state, level) : 0;

            int activePages = ApplyBudget(state, cameraPages, out int reservedDynamic);
            EnsureCapacity(state, activePages, reservedDynamic);
            for (int level = 0; level < clipmapCount; level++)
            {
                if (!state.Paged[level])
                    continue;

                AcquireActivePages(state, level);
                if (level + 1 < clipmapCount)
                    state.Fallback[level] = GetFallback(levelKeys, pageOrigins, level);
            }

            return true;
        }

        /// <summary>
        /// The rects (level texels) of a paged level whose static casters must be drawn into its cache this frame:
        /// the allocated pages that are new, under the changed rect, or all allocated pages (refillAll), and the strips
        /// that the window scrolled into on allocated pages. The rects merge into at most rects.Length rects; a merge
        /// draws more texels, which is correct. Call after Allocate.
        /// </summary>
        public int GetFillRects(Camera camera, int level, bool refillAll, RectInt changed, RectInt[] rects)
        {
            if (camera == null || !_states.TryGetValue(camera, out CameraState state) || !state.Paged[level])
                return 0;

            Vector2Int firstPage = state.WindowFirstPage[level];
            Vector2Int lastPage = state.WindowLastPage[level];
            Vector2Int firstTexel = state.WindowFirstTexel[level];
            int width = lastPage.x - firstPage.x + 1;
            int height = lastPage.y - firstPage.y + 1;
            _fillRects.Clear();
            // Runs of fill pages per window row; a run that repeats the run of the row below extends its rect.
            for (int row = 0; row < height; row++)
            {
                int column = 0;
                while (column < width)
                {
                    if (!IsFillPage(state, level, firstPage.x + column, firstPage.y + row, firstTexel, refillAll, changed))
                    {
                        column++;
                        continue;
                    }

                    int start = column;
                    while (column < width &&
                        IsFillPage(state, level, firstPage.x + column, firstPage.y + row, firstTexel, refillAll, changed))
                        column++;

                    AddRun(start, column, row);
                }
            }

            // Window page rects to level texel rects, inside the level.
            int resolution = state.TileResolution;
            _texelRects.Clear();
            foreach (RectInt pageRect in _fillRects)
            {
                int xMin = Mathf.Max(0, (firstPage.x + pageRect.xMin) * PageTexels - firstTexel.x);
                int yMin = Mathf.Max(0, (firstPage.y + pageRect.yMin) * PageTexels - firstTexel.y);
                int xMax = Mathf.Min(resolution, (firstPage.x + pageRect.xMax) * PageTexels - firstTexel.x);
                int yMax = Mathf.Min(resolution, (firstPage.y + pageRect.yMax) * PageTexels - firstTexel.y);
                if (xMax > xMin && yMax > yMin)
                    _texelRects.Add(new RectInt(xMin, yMin, xMax - xMin, yMax - yMin));
            }

            // A page at the window border holds only its texels inside the window. The texels that the window
            // scrolled into this frame (the strips, as the cache's scroll) are drawn for the allocated pages under
            // them, so such a page completes as the window moves.
            Vector2Int shift = state.WindowShift[level];
            if (!refillAll && shift != Vector2Int.zero)
            {
                int stripX = Mathf.Min(Mathf.Abs(shift.x), resolution);
                int stripY = Mathf.Min(Mathf.Abs(shift.y), resolution);
                if (stripX > 0)
                {
                    AddStripRects(state, level, new RectInt(shift.x > 0 ? resolution - stripX : 0, 0, stripX,
                        resolution), firstPage, width, height, firstTexel, true);
                }

                if (stripY > 0)
                {
                    AddStripRects(state, level, new RectInt(0, shift.y > 0 ? resolution - stripY : 0, resolution,
                        stripY), firstPage, width, height, firstTexel, false);
                }
            }

            // Merges the pair of rects whose bounding rect adds the fewest texels until the rects fit.
            while (_texelRects.Count > rects.Length)
            {
                int bestA = 0, bestB = 1;
                long bestCost = long.MaxValue;
                for (int a = 0; a < _texelRects.Count; a++)
                {
                    for (int b = a + 1; b < _texelRects.Count; b++)
                    {
                        RectInt union = Union(_texelRects[a], _texelRects[b]);
                        long cost = Area(union) - Area(_texelRects[a]) - Area(_texelRects[b]);
                        if (cost >= bestCost)
                            continue;

                        bestCost = cost;
                        bestA = a;
                        bestB = b;
                    }
                }

                _texelRects[bestA] = Union(_texelRects[bestA], _texelRects[bestB]);
                _texelRects.RemoveAt(bestB);
            }

            for (int index = 0; index < _texelRects.Count; index++)
                rects[index] = _texelRects[index];

            return _texelRects.Count;
        }

        // Adds the parts of a strip (level texels) that lie on allocated pages: consecutive allocated pages along the
        // strip make one rect. vertical: the strip spans the window's rows (an x strip).
        private void AddStripRects(CameraState state, int level, RectInt strip, Vector2Int firstPage, int width,
            int height, Vector2Int firstTexel, bool vertical)
        {
            int count = vertical ? height : width;
            int runStart = -1;
            for (int index = 0; index <= count; index++)
            {
                bool allocated = false;
                if (index < count)
                {
                    // The page column (or row) of the strip: the strip is narrower than a page or spans several.
                    for (int across = 0; across < (vertical ? width : height) && !allocated; across++)
                    {
                        int pageX = firstPage.x + (vertical ? across : index);
                        int pageY = firstPage.y + (vertical ? index : across);
                        var pageRect = new RectInt(pageX * PageTexels - firstTexel.x, pageY * PageTexels - firstTexel.y,
                            PageTexels, PageTexels);
                        allocated = pageRect.Overlaps(strip) && state.SlotPages[SlotIndex(level, pageX, pageY)] >= 0;
                    }
                }

                if (allocated && runStart < 0)
                    runStart = index;
                if (allocated || runStart < 0)
                    continue;

                // The run of pages runStart to index - 1 along the strip.
                int first = (vertical ? firstPage.y : firstPage.x) + runStart;
                int last = (vertical ? firstPage.y : firstPage.x) + index - 1;
                int origin = vertical ? firstTexel.y : firstTexel.x;
                int along = state.TileResolution;
                int minimum = Mathf.Max(0, first * PageTexels - origin);
                int maximum = Mathf.Min(along, (last + 1) * PageTexels - origin);
                RectInt rect = vertical
                    ? new RectInt(strip.x, minimum, strip.width, maximum - minimum)
                    : new RectInt(minimum, strip.y, maximum - minimum, strip.height);
                if (rect.width > 0 && rect.height > 0)
                    _texelRects.Add(rect);
                runStart = -1;
            }
        }

        /// <summary>
        /// Lists this frame's copies (each rect that a paged level drew, on each allocated page under it) and the pages
        /// of the merge. Call after the static casters are planned (the sources) and before the atlas pass records.
        /// scratchFrame: the levels draw into one scratch tile in turn (no atlas tiles for the resolve to read).
        /// propagateEntries: in a scratch frame of doubling levels, FinishMerges points each empty window entry at the
        /// nearest coarser page (stage C2 step 6d1). Returns null when Allocate did not run for the camera.
        /// </summary>
        public CameraState Prepare(Camera camera, LevelSource[] sources, bool scratchFrame, bool propagateEntries)
        {
            if (!IsSupported || camera == null || !_states.TryGetValue(camera, out CameraState state))
                return null;

            using ProfilerMarker.AutoScope scope = PrepareMarker.Auto();
            // A scratch frame has no level tiles: a last-level texel without a page has no blocker (y = 1).
            if (scratchFrame && state.ClipmapCount > 0)
                state.Fallback[state.ClipmapCount - 1] = new Vector4(0f, 1f, 0f, 0f);
            // With propagated entries, an empty entry means that no coarser level has a page there. The resolve must
            // then not read the coarser levels in a loop (their entries are propagated too): the texel is lit.
            state.PropagatesEntries = scratchFrame && propagateEntries;
            for (int level = 0; level < state.ClipmapCount; level++)
            {
                if (state.PropagatesEntries)
                    state.Fallback[level] = new Vector4(0f, 1f, 0f, 0f);
                Vector2Int firstPage = state.WindowFirstPage[level];
                state.PropagationWindows[level] = new Vector4(firstPage.x, firstPage.y,
                    state.WindowLastPage[level].x - firstPage.x + 1, state.Paged[level] ? 1f : 0f);
            }

            state.Copies.Clear();
            state.Regions.Clear();
            state.WindowPages.Clear();
            state.ResidentWindowPages = 0;
            if (state.Gpu != null)
            {
                PrepareGpu(state);
                return state;
            }

            int staticTilePages = 0;
            for (int level = 0; level < LevelCount; level++)
            {
                state.LevelFirstCopy[level] = 0;
                state.LevelFillCopyCount[level] = 0;
                state.LevelCopyCount[level] = 0;
                state.LevelWindowPageCount[level] = 0;
            }

            for (int level = 0; level < state.ClipmapCount; level++)
            {
                LevelSource source = sources[level];
                if (!source.Paged || !state.Paged[level])
                    continue;

                state.LevelFirstCopy[level] = state.Copies.Count;
                int levelFirstResident = state.ResidentWindowPages;
                int levelFirstWindowPage = state.WindowPages.Count;
                Vector2Int firstTexel = state.WindowFirstTexel[level];
                Vector2Int firstPage = state.WindowFirstPage[level];
                Vector2Int lastPage = state.WindowLastPage[level];
                for (int pageY = firstPage.y; pageY <= lastPage.y; pageY++)
                {
                    for (int pageX = firstPage.x; pageX <= lastPage.x; pageX++)
                    {
                        int slot = SlotIndex(level, pageX, pageY);
                        int physicalPage = state.SlotPages[slot];
                        if (physicalPage < 0)
                            continue;

                        state.ResidentWindowPages++;
                        state.SlotNew[slot] = false;
                        var page = new PageCopy
                        {
                            X = pageX * PageTexels - firstTexel.x,
                            Y = pageY * PageTexels - firstTexel.y,
                            Level = level,
                            PhysicalPage = physicalPage
                        };
                        state.WindowPages.Add(new PageCopy
                        {
                            X = page.X,
                            Y = page.Y,
                            Level = slot,
                            PhysicalPage = physicalPage
                        });
                        for (int rect = 0; rect < source.FillCount; rect++)
                            AddCopy(state, page, source.Fill[rect], false);
                    }
                }

                state.LevelWindowPageCount[level] = state.WindowPages.Count - levelFirstWindowPage;
                // The owed copies keep the nearer depth of page and tile, so they run after the fill copies replaced
                // their texels (ExecuteCopies dispatches them separately).
                state.LevelFillCopyCount[level] = state.Copies.Count - state.LevelFirstCopy[level];
                for (int index = levelFirstWindowPage; index < state.WindowPages.Count; index++)
                {
                    PageCopy windowPage = state.WindowPages[index];
                    var page = new PageCopy
                    {
                        X = windowPage.X,
                        Y = windowPage.Y,
                        Level = level,
                        PhysicalPage = windowPage.PhysicalPage
                    };
                    for (int rect = 0; rect < source.OwedCount; rect++)
                        AddCopy(state, page, source.Owed[rect], true);
                }

                state.LevelCopyCount[level] = state.Copies.Count - state.LevelFirstCopy[level];
                if (source.TileHasStatics)
                    staticTilePages += state.ResidentWindowPages - levelFirstResident;
            }

            // The read-back merge count arrives late: a level whose tile holds static casters this frame can merge
            // every allocated page now, so the dynamic part grows in this frame.
            int neededDynamic = Mathf.Min(state.StaticPages, staticTilePages + GetDynamicTarget(state.LastDynamicPages));
            neededDynamic = Mathf.Min(neededDynamic, Mathf.Max(state.BudgetPages - state.StaticPages, 0));
            if (staticTilePages > 0 && neededDynamic > state.DynamicPages)
            {
                state.DynamicLowFrames = 0;
                ResizePool(state, state.StaticPages, neededDynamic);
            }

            state.PreparedFrame = state.Frame;
            LastCopiedPages = state.Copies.Count;
            LastResidentPages = state.ResidentWindowPages;
            LastPoolPages = state.StaticPages;
            LastDynamicCapacity = state.DynamicPages;
            LastMarksAge = state.MarksAge;
            LastDynamicPages = state.LastDynamicPages;
            LastDroppedPages = state.LastDroppedPages;
            LastFallbackPages = state.LastFallbackPages;
            LastDeniedPages = state.DeniedPages;
            LastBudgetPages = state.BudgetPages;
            EnsureCopyBuffers(state);
            return state;
        }

        private void PrepareGpu(CameraState state)
        {
            LoogaShadowGpuPages gpu = state.Gpu;
            state.PreparedFrame = state.Frame;
            // The counts come from the newest feedback.
            LastCopiedPages = gpu.FillPages;
            LastResidentPages = gpu.ResidentPages;
            LastPoolPages = gpu.Pages;
            LastDynamicCapacity = 0;
            LastMarksAge = 0;
            LastDynamicPages = gpu.DynamicPages;
            LastDroppedPages = gpu.DroppedPages;
            LastFallbackPages = gpu.FallbackPages;
            LastDeniedPages = gpu.DeniedPages;
            LastBudgetPages = state.BudgetPages;
        }

        /// <summary>
        /// The pages with a physical page of the camera's windows after Allocate, in the layout of the marks.
        /// </summary>
        public void GetResidentPages(Camera camera, uint[] words)
        {
            Array.Clear(words, 0, words.Length);
            if (!_states.TryGetValue(camera, out CameraState state))
                return;

            for (int level = 0; level < state.ClipmapCount; level++)
            {
                if (!state.Paged[level])
                    continue;

                Vector2Int first = state.WindowFirstPage[level];
                Vector2Int last = state.WindowLastPage[level];
                for (int y = first.y; y <= last.y; y++)
                {
                    ulong columns = 0ul;
                    for (int x = first.x; x <= last.x; x++)
                    {
                        if (state.SlotPages[SlotIndex(level, x, y)] >= 0)
                            columns |= 1ul << (x & (TableSize - 1));
                    }

                    LoogaShadowPageRows.Of(words)[level * TableSize + (y & (TableSize - 1))] = columns;
                }
            }
        }

        /// <summary>True when the level can have pages to copy into this frame (GPU-owned table: a planned level).</summary>
        public static bool HasCopies(CameraState state, int level, bool planned)
        {
            return state.Gpu != null ? planned && state.Paged[level] : state.LevelCopyCount[level] > 0;
        }

        /// <summary>The camera's state when Prepare ran for its current frame.</summary>
        public bool TryGetPrepared(Camera camera, out CameraState state)
        {
            return _states.TryGetValue(camera, out state) && state.PreparedFrame == state.Frame;
        }

        // A copy of the texels of a drawn rect (level texels) on a page, when they meet.
        private static void AddCopy(CameraState state, PageCopy page, RectInt drawn, bool keepNearer)
        {
            int xMin = Mathf.Max(drawn.xMin - page.X, 0);
            int yMin = Mathf.Max(drawn.yMin - page.Y, 0);
            int xMax = Mathf.Min(drawn.xMax - page.X, PageTexels);
            int yMax = Mathf.Min(drawn.yMax - page.Y, PageTexels);
            if (xMax <= xMin || yMax <= yMin)
                return;

            state.Copies.Add(page);
            state.Regions.Add(new CopyRegion
            {
                First = (uint)xMin | ((uint)yMin << 16),
                End = (uint)xMax | ((uint)yMax << 16),
                KeepNearer = keepNearer ? 1u : 0u
            });
        }

        // An allocated window page whose static casters the cache draws this frame.
        private static bool IsFillPage(CameraState state, int level, int pageX, int pageY, Vector2Int firstTexel,
            bool refillAll, RectInt changed)
        {
            int slot = SlotIndex(level, pageX, pageY);
            if (state.SlotPages[slot] < 0)
                return false;

            if (refillAll || state.SlotNew[slot])
                return true;

            var levelRect = new RectInt(pageX * PageTexels - firstTexel.x, pageY * PageTexels - firstTexel.y,
                PageTexels, PageTexels);
            return changed.width > 0 && changed.Overlaps(levelRect);
        }

        // Adds a run of fill pages (window columns start to end - 1) of a window row.
        private void AddRun(int start, int end, int row)
        {
            for (int index = 0; index < _fillRects.Count; index++)
            {
                RectInt rect = _fillRects[index];
                if (rect.xMin == start && rect.xMax == end && rect.yMax == row)
                {
                    _fillRects[index] = new RectInt(rect.x, rect.y, rect.width, rect.height + 1);
                    return;
                }
            }

            _fillRects.Add(new RectInt(start, row, end - start, 1));
        }

        private static RectInt Union(RectInt a, RectInt b)
        {
            int xMin = Mathf.Min(a.xMin, b.xMin);
            int yMin = Mathf.Min(a.yMin, b.yMin);
            return new RectInt(xMin, yMin, Mathf.Max(a.xMax, b.xMax) - xMin, Mathf.Max(a.yMax, b.yMax) - yMin);
        }

        private static long Area(RectInt rect) => (long)rect.width * rect.height;

        /// <summary>
        /// Copies this frame's drawn static casters from the paged levels' atlas tiles into the pages. The atlas pass
        /// runs it after the static casters and before the tiles are cleared for the other casters.
        /// </summary>
        public void ExecuteCopies(CommandBuffer cmd, CameraState state, Vector4 atlasSize, RenderTargetIdentifier atlasDepth)
        {
            if (state.Copies.Count == 0)
                return;

            using var scope = new ProfilingScope(cmd, CopySampler);
            UploadCopies(cmd, state);
            for (int level = 0; level < state.ClipmapCount; level++)
            {
                var tileOrigin = new Vector2Int((level & 1) * state.TileResolution,
                    (level >> 1) * state.TileResolution);
                DispatchLevelCopies(cmd, state, atlasSize, atlasDepth, level, tileOrigin, false);
            }
        }

        /// <summary>
        /// Scratch frames: copies the static casters that one paged level drew into the scratch target (level texel
        /// (0, 0) at its origin) into the level's pages. The first call of a frame also uploads the copy lists. clear: no
        /// static caster drew into the scratch target (all write pages), so the copies only clear their texels.
        /// </summary>
        public void ExecuteLevelCopies(CommandBuffer cmd, CameraState state, Vector4 atlasSize,
            RenderTargetIdentifier scratchDepth, int level, bool upload, bool clear)
        {
            if (state.Gpu == null && state.LevelCopyCount[level] == 0)
                return;

            using var scope = new ProfilingScope(cmd, CopySampler);
            if (state.Gpu != null)
            {
                cmd.SetComputeTextureParam(_shader, _copyKernel, PoolOutputId, state.Pool);
                cmd.SetComputeTextureParam(_shader, _copyKernel, CopySourceId, scratchDepth);
                cmd.SetComputeBufferParam(_shader, _copyKernel, CopiesId, state.Gpu.Fills);
                cmd.SetComputeBufferParam(_shader, _copyKernel, RegionsId, state.Gpu.FillRegions);
                cmd.SetComputeBufferParam(_shader, _copyKernel, GpuCountersId, state.Gpu.Counters);
                cmd.SetComputeVectorParam(_shader, LoogaShadowShaderIds.AtlasSize, atlasSize);
                cmd.SetComputeVectorParam(_shader, CopySourceDataId, new Vector4(0f, 0f, clear ? 1f : 0f, 1f));
                cmd.SetComputeVectorParam(_shader, CopyPoolId, new Vector4(state.PoolPages, level, 0f, 0f));
                cmd.DispatchCompute(_shader, _copyKernel, state.Gpu.Arguments, LoogaShadowGpuPages.FillArguments(level));
                return;
            }

            if (upload)
                UploadCopies(cmd, state);
            DispatchLevelCopies(cmd, state, atlasSize, scratchDepth, level, Vector2Int.zero, clear);
        }

        private static void UploadCopies(CommandBuffer cmd, CameraState state)
        {
            cmd.SetBufferData(state.CopyBuffer, state.Copies, 0, 0, state.Copies.Count);
            cmd.SetBufferData(state.RegionBuffer, state.Regions, 0, 0, state.Regions.Count);
        }

        // The copies of one level from its texels in the source (tileOrigin: the texel of level texel (0, 0)).
        private void DispatchLevelCopies(CommandBuffer cmd, CameraState state, Vector4 atlasSize,
            RenderTargetIdentifier source, int level, Vector2Int tileOrigin, bool clear)
        {
            if (state.LevelCopyCount[level] == 0)
                return;

            cmd.SetComputeTextureParam(_shader, _copyKernel, PoolOutputId, state.Pool);
            cmd.SetComputeTextureParam(_shader, _copyKernel, CopySourceId, source);
            cmd.SetComputeBufferParam(_shader, _copyKernel, CopiesId, state.CopyBuffer);
            cmd.SetComputeBufferParam(_shader, _copyKernel, RegionsId, state.RegionBuffer);
            cmd.SetComputeBufferParam(_shader, _copyKernel, GpuCountersId, GetNoGpuBuffer());
            cmd.SetComputeVectorParam(_shader, LoogaShadowShaderIds.AtlasSize, atlasSize);
            cmd.SetComputeVectorParam(_shader, CopySourceDataId, new Vector4(tileOrigin.x, tileOrigin.y, clear ? 1f : 0f, 0f));
            int fillCopies = state.LevelFillCopyCount[level];
            DispatchCopies(cmd, state, state.LevelFirstCopy[level], fillCopies);
            DispatchCopies(cmd, state, state.LevelFirstCopy[level] + fillCopies,
                state.LevelCopyCount[level] - fillCopies);
        }

        private void DispatchCopies(CommandBuffer cmd, CameraState state, int firstCopy, int count)
        {
            if (count == 0)
                return;

            cmd.SetComputeVectorParam(_shader, CopyPoolId, new Vector4(state.PoolPages, firstCopy, 0f, 0f));
            cmd.DispatchCompute(_shader, _copyKernel, PageTexels / CopyGroupSize, PageTexels / CopyGroupSize, count);
        }

        /// <summary>
        /// Uploads the table, merges the atlas tiles (the other casters) into dynamic pages and binds the pages for the
        /// resolve. The copies ran before (ExecuteCopies).
        /// </summary>
        public void Execute(CommandBuffer cmd, CameraState state, Vector4 atlasSize, RenderTargetIdentifier atlasDepth)
        {
            BeginMerges(cmd, state);
            if (state.WindowPages.Count > 0)
            {
                // Under pressure (denied pages) the last level merges in a first dispatch, so its pages come first
                // (EnsureCapacity sizes the dynamic part for them); without pressure one dispatch keeps the GPU full.
                using var scope = new ProfilingScope(cmd, MergeSampler);
                SetMergeParameters(cmd, state, atlasSize, atlasDepth, null);
                int lastLevel = state.ClipmapCount - 1;
                int total = state.WindowPages.Count;
                int lastCount = state.LevelWindowPageCount[lastLevel];
                if (state.DeniedPages > 0 && lastCount > 0 && lastCount < total)
                {
                    DispatchMerge(cmd, total - lastCount, lastCount, false);
                    DispatchMerge(cmd, 0, total - lastCount, false);
                }
                else
                {
                    DispatchMerge(cmd, 0, total, false);
                }
            }

            FinishMerges(cmd, state);
            BindPages(cmd, state);
        }

        /// <summary>
        /// Uploads the table and the merge list. Call after the copies and the page writes, before the merges (MergeLevel
        /// in scratch frames).
        /// </summary>
        public void BeginMerges(CommandBuffer cmd, CameraState state)
        {
            using ProfilerMarker.AutoScope markerScope = CommandsMarker.Auto();
            if (state.Gpu != null)
            {
                cmd.SetBufferData(state.CounterBuffer, ZeroCounter);
                state.Gpu.RecordBounds(cmd, state.Pool);
                return;
            }

            // The entries of the frame's levels (the capacity holds more).
            cmd.SetBufferData(state.TableBuffer, state.Table, 0, 0, state.ClipmapCount * LevelEntries);
            if (state.WindowPages.Count == 0)
                return;

            // One group per allocated page; dynamic pages are numbered by a counter from StaticPages on. A page
            // without a dynamic page gets no table entry and reads the next coarser level; a last-level page keeps
            // its static page and loses its dynamic casters.
            cmd.SetBufferData(state.MergeBuffer, state.WindowPages, 0, 0, state.WindowPages.Count);
            cmd.SetBufferData(state.CounterBuffer, ZeroCounter);
            EnsureDynamicLookup(state);
            cmd.SetBufferData(state.DynamicLookupBuffer, NoPages, 0, 0, state.ClipmapCount * LevelEntries);
        }

        private static void EnsureDynamicLookup(CameraState state)
        {
            state.DynamicLookupBuffer ??= new GraphicsBuffer(GraphicsBuffer.Target.Structured, NoPages.Length, sizeof(uint))
            {
                name = "Looga Shadow Dynamic Page Lookup"
            };
        }

        private static readonly uint[] NoPages = CreateNoPages();
        private GraphicsBuffer _noMarks;

        private static uint[] CreateNoPages()
        {
            var pages = new uint[LevelCount * LevelEntries];
            Array.Fill(pages, WriteNoPage);
            return pages;
        }

        /// <summary>
        /// Scratch frames: merges the other casters of one level, which the scratch target holds (level texel (0, 0) at
        /// its origin), into dynamic pages. Merge the levels from the coarsest, so the last level takes its dynamic
        /// pages first under pressure, as Execute does. marks: null, or the pages that the dynamic page writes of this
        /// frame can touch (they get dynamic pages too).
        /// </summary>
        public void MergeLevel(CommandBuffer cmd, CameraState state, Vector4 atlasSize, RenderTargetIdentifier scratchDepth,
            int level, GraphicsBuffer marks)
        {
            MergeLevels(cmd, state, atlasSize, scratchDepth, level, level, true, marks);
        }

        /// <summary>
        /// Scratch frames: makes the dynamic pages of the marked pages of levels firstLevel to lastLevel, whose casters all
        /// write pages (no scratch tile): copies of the static pages. The dynamic page writes draw into them after all
        /// merges.
        /// </summary>
        public void MergeMarkedLevels(CommandBuffer cmd, CameraState state, Vector4 atlasSize,
            RenderTargetIdentifier scratchDepth, int firstLevel, int lastLevel, GraphicsBuffer marks)
        {
            // Under pressure the last level takes its dynamic pages first (Execute). The GPU-owned table knows the pressure
            // only on the GPU.
            if ((state.DeniedPages > 0 || state.Gpu != null) && lastLevel == state.ClipmapCount - 1 && firstLevel < lastLevel)
            {
                MergeLevels(cmd, state, atlasSize, scratchDepth, lastLevel, lastLevel, false, marks);
                lastLevel--;
            }

            MergeLevels(cmd, state, atlasSize, scratchDepth, firstLevel, lastLevel, false, marks);
        }

        private void MergeLevels(CommandBuffer cmd, CameraState state, Vector4 atlasSize, RenderTargetIdentifier scratchDepth,
            int firstLevel, int lastLevel, bool hasTile, GraphicsBuffer marks)
        {
            if (state.Gpu != null)
            {
                using var gpuScope = new ProfilingScope(cmd, MergeSampler);
                SetMergeParameters(cmd, state, atlasSize, scratchDepth, marks);
                cmd.SetComputeVectorParam(_shader, MergeRangeId, new Vector4(firstLevel, 1f, hasTile ? 1f : 0f,
                    marks != null ? 1f : 0f));
                cmd.DispatchCompute(_shader, _mergeKernel, state.Gpu.Arguments,
                    LoogaShadowGpuPages.MergeArguments(firstLevel, lastLevel));
                return;
            }

            int first = 0;
            for (int finer = 0; finer < firstLevel; finer++)
                first += state.LevelWindowPageCount[finer];
            int count = 0;
            for (int level = firstLevel; level <= lastLevel; level++)
                count += state.LevelWindowPageCount[level];
            if (count == 0)
                return;

            using var scope = new ProfilingScope(cmd, MergeSampler);
            SetMergeParameters(cmd, state, atlasSize, scratchDepth, marks);
            DispatchMerge(cmd, first, count, true, hasTile, marks != null);
        }

        /// <summary>
        /// Reads the merge counts back, fills the page aprons and, in a frame with propagated entries, points the
        /// empty window entries at the nearest coarser page. Call after the last merge.
        /// </summary>
        public void FinishMerges(CommandBuffer cmd, CameraState state)
        {
            if (state.Gpu == null && state.WindowPages.Count == 0)
                return;

            if (state.Gpu != null)
            {
                state.Gpu.RecordFeedback(cmd, state.CounterBuffer);
            }
            else if (!state.CounterReadbackPending)
            {
                state.CounterReadbackPending = true;
                cmd.RequestAsyncReadback(state.CounterBuffer, state.OnCounterReadback);
            }

            // After the merge: the aprons copy the final pages' first columns and rows.
            using (new ProfilingScope(cmd, ApronSampler))
            {
                cmd.SetComputeTextureParam(_shader, _apronKernel, PoolOutputId, state.Pool);
                cmd.SetComputeBufferParam(_shader, _apronKernel, MergePagesId, state.Gpu?.List ?? state.MergeBuffer);
                cmd.SetComputeBufferParam(_shader, _apronKernel, TableOutputId, state.TableBuffer);
                cmd.SetComputeVectorParam(
                    _shader,
                    MergeDataId,
                    new Vector4(state.PoolPages, state.StaticPages, state.DynamicPages, 0f));
                if (state.Gpu != null)
                    cmd.DispatchCompute(_shader, _apronKernel, state.Gpu.Arguments, LoogaShadowGpuPages.ApronArguments);
                else
                    cmd.DispatchCompute(_shader, _apronKernel, 1, 1, state.WindowPages.Count);
            }

            // After the aprons: the apron kernel must read only entries that point at pages of their own level.
            if (!state.PropagatesEntries || state.ClipmapCount < 2)
                return;

            using (new ProfilingScope(cmd, PropagateSampler))
            {
                cmd.SetComputeBufferParam(_shader, _propagateKernel, TableOutputId, state.TableBuffer);
                cmd.SetComputeVectorArrayParam(_shader, PropagationWindowsId, state.PropagationWindows);
                cmd.SetComputeVectorParam(_shader, PropagationDataId, new Vector4(state.ClipmapCount, 0f, 0f, 0f));
                // One group per level that has a coarser level.
                cmd.DispatchCompute(_shader, _propagateKernel, state.ClipmapCount - 1, TableSize / PropagateGroupSize,
                    TableSize / PropagateGroupSize);
            }
        }

        /// <summary>
        /// Writes to the merge counters if the probe target (square, size texels) holds an engine caster. Call between BeginMerges
        /// and FinishMerges: the page feedback of the frame takes the result.
        /// </summary>
        public void ProbeEngineCasters(CommandBuffer cmd, CameraState state, RenderTargetIdentifier probe, int size)
        {
            cmd.SetComputeTextureParam(_shader, _probeKernel, EngineProbeId, probe);
            cmd.SetComputeVectorParam(_shader, EngineProbeSizeId, new Vector4(size, size, 1f / size, 1f / size));
            cmd.SetComputeBufferParam(_shader, _probeKernel, MergeCounterId, state.CounterBuffer);
            // Groups of 8 x 8 blocks of 2 x 2 texels.
            cmd.DispatchCompute(_shader, _probeKernel, size / 16, size / 16, 1);
        }

        /// <summary>Binds the pages for the resolve and the transparent receivers.</summary>
        public void BindPages(CommandBuffer cmd, CameraState state)
        {
            cmd.SetGlobalBuffer(PageTableId, state.TableBuffer);
            cmd.SetGlobalTexture(PagePoolId, state.Pool);
            cmd.SetGlobalVector(
                PagePoolDataId,
                new Vector4(state.PoolPages, 1f / state.Pool.width, 1f / state.Pool.height, 0f));
            cmd.SetGlobalVectorArray(PageFallbackId, state.Fallback);
            cmd.SetGlobalVectorArray(PageDepthRowsId, state.DepthRows);
        }

        private void SetMergeParameters(CommandBuffer cmd, CameraState state, Vector4 atlasSize,
            RenderTargetIdentifier source, GraphicsBuffer marks)
        {
            if (state.Gpu == null)
                EnsureDynamicLookup(state);
            _noMarks ??= new GraphicsBuffer(GraphicsBuffer.Target.Structured, 1, sizeof(uint));
            cmd.SetComputeBufferParam(_shader, _mergeKernel, DynamicMarksId, marks ?? _noMarks);
            cmd.SetComputeBufferParam(_shader, _mergeKernel, DynamicLookupId, GetDynamicLookup(state));
            cmd.SetComputeBufferParam(_shader, _mergeKernel, GpuCountersId, state.Gpu?.Counters ?? GetNoGpuBuffer());
            cmd.SetComputeBufferParam(_shader, _mergeKernel, GpuFreeId, state.Gpu?.FreePages ?? GetNoGpuBuffer());
            cmd.SetComputeVectorParam(_shader, MergeGpuId, new Vector4(state.Gpu != null ? 1f : 0f, 0f, 0f, 0f));
            cmd.SetComputeTextureParam(_shader, _mergeKernel, MergeTileId, source);
            cmd.SetComputeTextureParam(_shader, _mergeKernel, PoolOutputId, state.Pool);
            cmd.SetComputeBufferParam(_shader, _mergeKernel, MergePagesId, state.Gpu?.List ?? state.MergeBuffer);
            cmd.SetComputeBufferParam(_shader, _mergeKernel, MergeCounterId, state.CounterBuffer);
            cmd.SetComputeBufferParam(_shader, _mergeKernel, TableOutputId, state.TableBuffer);
            cmd.SetComputeVectorParam(_shader, LoogaShadowShaderIds.AtlasSize, atlasSize);
            cmd.SetComputeVectorParam(
                _shader,
                MergeDataId,
                new Vector4(state.PoolPages, state.StaticPages, state.DynamicPages, state.ClipmapCount - 1));
        }

        private static GraphicsBuffer GetDynamicLookup(CameraState state)
        {
            return state.Gpu?.DynamicLookup ?? state.DynamicLookupBuffer;
        }

        // A buffer for the kernel inputs of the GPU-owned table in frames of a CPU-owned table.
        private GraphicsBuffer GetNoGpuBuffer()
        {
            _noGpuBuffer ??= new GraphicsBuffer(GraphicsBuffer.Target.Structured, 1, sizeof(uint))
            {
                name = "Looga Shadow GPU Pages None"
            };
            return _noGpuBuffer;
        }

        // scratch: the source has level texel (0, 0) at its origin, else at the level's atlas tile. hasTile: the source
        // holds casters of the pages. marks: the pages take the page marks.
        private void DispatchMerge(CommandBuffer cmd, int firstPage, int count, bool scratch, bool hasTile = true,
            bool marks = false)
        {
            cmd.SetComputeVectorParam(_shader, MergeRangeId,
                new Vector4(firstPage, scratch ? 1f : 0f, hasTile ? 1f : 0f, marks ? 1f : 0f));
            cmd.DispatchCompute(_shader, _mergeKernel, 1, 1, count);
        }

        public void Dispose()
        {
            foreach (CameraState state in _states.Values)
                Release(state);

            _states.Clear();
            _moveBuffer?.Release();
            _moveBuffer = null;
            _noMarks?.Release();
            _noMarks = null;
            _noGpuBuffer?.Release();
            _noGpuBuffer = null;
        }

        private static readonly uint[] ZeroCounter = new uint[CounterCount];
        // CPU time of the page table on the main thread.
        private static readonly ProfilerMarker AllocateMarker = new("Looga Shadows Page Table Allocate");
        private static readonly ProfilerMarker PrepareMarker = new("Looga Shadows Page Table Prepare");
        private static readonly ProfilerMarker CommandsMarker = new("Looga Shadows Page Table Commands");
        // GPU timing of the page work inside the resolve pass.
        private static readonly ProfilingSampler CopySampler = new("Looga Shadows Page Copy");
        private static readonly ProfilingSampler MergeSampler = new("Looga Shadows Page Merge");
        private static readonly ProfilingSampler ApronSampler = new("Looga Shadows Page Aprons");
        private static readonly ProfilingSampler PropagateSampler = new("Looga Shadows Page Propagation");
        private static readonly ProfilingSampler PageCastersSampler = new("Looga Shadows Page Casters");
        private static readonly ProfilingSampler DynamicPageCastersSampler = new("Looga Shadows Dynamic Page Casters");

        /// <summary>
        /// The registered page casters draw their static casters into this frame's static pages, or (dynamic) their dynamic
        /// casters into the dynamic pages. The page write passes of a scratch frame call this while the page write state is bound
        /// (<see cref="BeginPageWrites"/>, <see cref="BeginDynamicPageWrites"/>).
        /// </summary>
        public void DrawPageCasters(CommandBuffer cmd, CameraState state, bool dynamic)
        {
            List<ILoogaShadowCaster> casters = LoogaShadowCasters.Casters;
            if (_casterViews == null || casters.Count == 0)
                return;

            bool hasPageCaster = false;
            foreach (ILoogaShadowCaster caster in casters)
                hasPageCaster |= caster is ILoogaShadowPageCaster;
            if (!hasPageCaster)
                return;

            _pageTarget.Set(_casterViews, state.Pool, state.PoolPages, state.TableBuffer,
                state.Gpu?.Fills ?? state.CopyBuffer, state.ClipmapCount, state.LevelFirstCopy, state.LevelCopyCount,
                _levelViews, state.Gpu?.Counters, dynamic,
                dynamic ? GetDynamicLookup(state) : state.Gpu?.StaticLookup ?? state.WriteLookupBuffer);
            using var scope = new ProfilingScope(cmd, dynamic ? DynamicPageCastersSampler : PageCastersSampler);
            foreach (ILoogaShadowCaster caster in casters)
            {
                if (caster is ILoogaShadowPageCaster pageCaster)
                    pageCaster.DrawShadowPages(cmd, _pageTarget);
            }
        }


        /// <summary>
        /// Page writes (stage D2): uploads the lookup of the pages that this frame's fill copies refilled
        /// (LoogaShadowPageWrite.hlsl) and binds the pool as random write target 1. The fill rects are whole pages (clipped
        /// to the tile), so the lookup limits the writes to the fill rects. Call after the copies (a copy replaces
        /// texels), then draw the LoogaShadowPages passes of each level with <see cref="GetWriteWindow"/>, then
        /// <see cref="EndPageWrites"/>.
        /// </summary>
        public void BeginPageWrites(CommandBuffer cmd, CameraState state)
        {
            if (state.Gpu != null)
            {
                // The allocation wrote the lookup of the pages to fill.
                cmd.SetGlobalBuffer(WriteLookupId, state.Gpu.StaticLookup);
                cmd.SetRandomWriteTarget(1, state.Pool);
                return;
            }

            Array.Fill(state.WriteLookup, WriteNoPage);
            for (int level = 0; level < state.ClipmapCount; level++)
            {
                Vector2Int firstTexel = state.WindowFirstTexel[level];
                int index = state.LevelFirstCopy[level];
                int end = index + state.LevelFillCopyCount[level];
                for (; index < end; index++)
                {
                    PageCopy page = state.Copies[index];
                    // The page's first texel is on the global page grid: the shift is an exact division.
                    int column = ((page.X + firstTexel.x) >> 7) & (WriteWindow - 1);
                    int row = ((page.Y + firstTexel.y) >> 7) & (WriteWindow - 1);
                    uint x = (uint)(page.PhysicalPage % state.PoolPages * PageStride);
                    uint y = (uint)(page.PhysicalPage / state.PoolPages * PageStride);
                    state.WriteLookup[(level * WriteWindow + row) * WriteWindow + column] = x | (y << 16);
                }
            }

            if (state.WriteLookupBuffer == null)
            {
                state.WriteLookupBuffer = new GraphicsBuffer(GraphicsBuffer.Target.Structured, state.WriteLookup.Length,
                    sizeof(uint))
                {
                    name = "Looga Shadow Page Write Lookup"
                };
            }

            int entries = state.ClipmapCount * WriteWindow * WriteWindow;
            cmd.SetBufferData(state.WriteLookupBuffer, state.WriteLookup, 0, 0, entries);
            cmd.SetGlobalBuffer(WriteLookupId, state.WriteLookupBuffer);
            cmd.SetRandomWriteTarget(1, state.Pool);
        }

        /// <summary>
        /// Dynamic page writes (stage D2 step 3): binds the lookup of this frame's dynamic pages (the merges wrote it) and
        /// the pool. Call after the merges and before FinishMerges, then draw as for <see cref="BeginPageWrites"/>.
        /// </summary>
        public static void BeginDynamicPageWrites(CommandBuffer cmd, CameraState state)
        {
            cmd.SetGlobalBuffer(WriteLookupId, GetDynamicLookup(state));
            cmd.SetRandomWriteTarget(1, state.Pool);
        }

        /// <summary>Unbinds the pool after the page writes (<see cref="BeginPageWrites"/>).</summary>
        public static void EndPageWrites(CommandBuffer cmd)
        {
            cmd.ClearRandomWriteTargets();
        }

        /// <summary>
        /// The page write window of a level (LoogaShadowPageWrite.hlsl): the global level texel of level tile texel
        /// (0, 0) (xy).
        /// </summary>
        public static Vector4 GetWriteWindow(CameraState state, int level)
        {
            Vector2Int firstTexel = state.WindowFirstTexel[level];
            return new Vector4(firstTexel.x, firstTexel.y, 0f, 0f);
        }

        // The entry holds the pool texel of the page's first texel (14 bits each) and the level difference + 1 (bits 28
        // to 31). 14 bits hold every texel of a D3D12 texture (16,384 texels).
        private static uint EncodeEntry(int physicalPage, int poolPages)
        {
            uint x = (uint)(physicalPage % poolPages * PageStride);
            uint y = (uint)(physicalPage / poolPages * PageStride);
            return EntrySameLevel | (y << 14) | x;
        }

        private static int SlotIndex(int level, int pageX, int pageY)
        {
            return level * LevelEntries + (pageY & (TableSize - 1)) * TableSize + (pageX & (TableSize - 1));
        }

        private static bool IsInWindow(CameraState state, int level, Vector2Int page)
        {
            Vector2Int first = state.WindowFirstPage[level];
            Vector2Int last = state.WindowLastPage[level];
            return page.x >= first.x && page.x <= last.x && page.y >= first.y && page.y <= last.y;
        }

        private static bool IsActive(CameraState state, int slot, Vector2Int page)
        {
            return state.SlotKeys[slot] == page && state.Frame - state.SlotWanted[slot] <= KeepFrames;
        }

        // Holds the window motion of a paged level (texels per frame) with a decay, per direction. motionScale maps
        // last frame's texels to this frame's (a texel size change); 0 starts without motion.
        private static void UpdateMotion(CameraState state, int level, bool paged, float motionScale)
        {
            Vector2Int firstTexel = state.WindowFirstTexel[level];
            state.WindowShift[level] = Vector2Int.zero;
            if (!paged || motionScale <= 0f || !state.HasPreviousWindow[level])
            {
                state.MotionPositive[level] = Vector2.zero;
                state.MotionNegative[level] = Vector2.zero;
            }
            else if (motionScale != 1f)
            {
                // The window texels changed size: keep the motion in the new texels, without a delta this frame.
                state.MotionPositive[level] *= motionScale;
                state.MotionNegative[level] *= motionScale;
            }
            else
            {
                Vector2Int motion = firstTexel - state.PreviousFirstTexel[level];
                state.WindowShift[level] = motion;
                state.MotionPositive[level] = Vector2.Max(
                    new Vector2(Mathf.Max(motion.x, 0), Mathf.Max(motion.y, 0)),
                    state.MotionPositive[level] * MotionDecay);
                state.MotionNegative[level] = Vector2.Max(
                    new Vector2(Mathf.Max(-motion.x, 0), Mathf.Max(-motion.y, 0)),
                    state.MotionNegative[level] * MotionDecay);
            }

            state.HasPreviousWindow[level] = paged;
            state.PreviousFirstTexel[level] = firstTexel;
        }

        // Sets the wanted frame of the window pages that the resolve can read this frame: the last level's whole
        // window; else the marks (mapped onto the current grid when the texel size changed) with the motion margin,
        // and the pages under the finer level's wanted pages. Without usable marks, the whole window.
        private static void MarkWantedPages(
            CameraState state,
            int level,
            LevelKey[] levelKeys,
            LoogaShadowPageStatistics marks,
            int marksAge)
        {
            bool usableMarks = marks != null &&
                marksAge <= MaximumMarksAge &&
                level < marks.ClipmapCount &&
                marks.LevelKeys[level].TexelSize > 0f &&
                marks.LevelKeys[level].LightRotation.Equals(levelKeys[level].LightRotation);
            if (level == state.ClipmapCount - 1 || !usableMarks)
            {
                for (int pageY = state.WindowFirstPage[level].y; pageY <= state.WindowLastPage[level].y; pageY++)
                {
                    for (int pageX = state.WindowFirstPage[level].x; pageX <= state.WindowLastPage[level].x; pageX++)
                        Want(state, level, new Vector2Int(pageX, pageY));
                }

                return;
            }

            // Marks of frame t - age must cover this frame: the margin is the window motion over age + 1 frames.
            float frames = marksAge + 1;
            int left = RestMarginPages + Mathf.CeilToInt(state.MotionNegative[level].x * frames / PageTexels);
            int right = RestMarginPages + Mathf.CeilToInt(state.MotionPositive[level].x * frames / PageTexels);
            int down = RestMarginPages + Mathf.CeilToInt(state.MotionNegative[level].y * frames / PageTexels);
            int up = RestMarginPages + Mathf.CeilToInt(state.MotionPositive[level].y * frames / PageTexels);
            // Global texels of the marked frame to global texels of this frame (1 without a texel size change).
            float scale = marks.LevelKeys[level].TexelSize / levelKeys[level].TexelSize;
            Vector2Int first = marks.WindowFirstPage[level];
            Vector2Int last = marks.WindowLastPage[level];
            for (int pageY = first.y; pageY <= last.y; pageY++)
            {
                for (int pageX = first.x; pageX <= last.x; pageX++)
                {
                    if (!marks.IsMarked(level, new Vector2Int(pageX, pageY)))
                        continue;

                    MapPages(pageX, scale, out int minimumX, out int maximumX);
                    MapPages(pageY, scale, out int minimumY, out int maximumY);
                    WantRect(state, level, minimumX - left, minimumY - down, maximumX + right, maximumY + up);
                }
            }

            // The resolve reads the next coarser level for a page without a physical page, so the pages under the
            // finer level's wanted pages are wanted too.
            if (level == 0 || !state.Paged[level - 1])
                return;

            float parentScale = levelKeys[level - 1].TexelSize / levelKeys[level].TexelSize;
            for (int pageY = state.WindowFirstPage[level - 1].y; pageY <= state.WindowLastPage[level - 1].y; pageY++)
            {
                for (int pageX = state.WindowFirstPage[level - 1].x; pageX <= state.WindowLastPage[level - 1].x; pageX++)
                {
                    var page = new Vector2Int(pageX, pageY);
                    int slot = SlotIndex(level - 1, pageX, pageY);
                    if (state.SlotKeys[slot] != page || state.SlotWanted[slot] != state.Frame)
                        continue;

                    MapPages(pageX, parentScale, out int minimumX, out int maximumX);
                    MapPages(pageY, parentScale, out int minimumY, out int maximumY);
                    WantRect(state, level, minimumX, minimumY, maximumX, maximumY);
                }
            }
        }

        // The map of a level's local texels to the next level's local texels (x: scale, zw: offset) and of its depth
        // (y: offset). Levels share the light rotation and depth range, so their depths differ by a constant. The
        // offset is found in double precision: global texels of the finest level are large numbers.
        private static Vector4 GetFallback(LevelKey[] levelKeys, Vector4[] pageOrigins, int level)
        {
            LevelKey key = levelKeys[level];
            LevelKey next = levelKeys[level + 1];
            double scale = (double)key.TexelSize / Math.Max(next.TexelSize, 1e-9f);
            double offsetX = pageOrigins[level].x * scale - pageOrigins[level + 1].x;
            double offsetY = pageOrigins[level].y * scale - pageOrigins[level + 1].y;
            return new Vector4((float)scale, next.DepthRow.w - key.DepthRow.w, (float)offsetX, (float)offsetY);
        }

        // The pages of a grid scaled by scale (texel size ratio) that one page covers.
        private static void MapPages(int page, float scale, out int minimum, out int maximum)
        {
            minimum = Mathf.FloorToInt(page * scale);
            maximum = Mathf.Max(minimum, Mathf.CeilToInt((page + 1) * scale) - 1);
        }

        private static void WantRect(CameraState state, int level, int minimumX, int minimumY, int maximumX, int maximumY)
        {
            Vector2Int first = state.WindowFirstPage[level];
            Vector2Int last = state.WindowLastPage[level];
            minimumX = Mathf.Max(minimumX, first.x);
            minimumY = Mathf.Max(minimumY, first.y);
            maximumX = Mathf.Min(maximumX, last.x);
            maximumY = Mathf.Min(maximumY, last.y);
            for (int pageY = minimumY; pageY <= maximumY; pageY++)
            {
                for (int pageX = minimumX; pageX <= maximumX; pageX++)
                    Want(state, level, new Vector2Int(pageX, pageY));
            }
        }

        // A window page is wanted this frame. A slot that holds another page frees it first.
        private static void Want(CameraState state, int level, Vector2Int page)
        {
            int slot = SlotIndex(level, page.x, page.y);
            if (state.SlotKeys[slot] != page)
            {
                FreeSlot(state, slot);
                state.SlotKeys[slot] = page;
            }

            state.SlotWanted[slot] = state.Frame;
        }

        // Frees the physical pages of a level's slots that hold a page outside the window or a page that was not
        // wanted for KeepFrames. Returns the window pages that stay active.
        private static int ReleaseUnwantedPages(CameraState state, int level)
        {
            int activePages = 0;
            for (int slot = level * LevelEntries; slot < (level + 1) * LevelEntries; slot++)
            {
                Vector2Int page = state.SlotKeys[slot];
                bool active = IsInWindow(state, level, page) && IsActive(state, slot, page);
                if (active)
                    activePages++;
                else
                    FreeSlot(state, slot);
            }

            return activePages;
        }

        // Gives each active window page a physical page (a new one is copied from the level cache this frame) and
        // writes the table entries. An inactive window page has entry 0: the resolve reads the next coarser level.
        private static void AcquireActivePages(CameraState state, int level)
        {
            for (int pageY = state.WindowFirstPage[level].y; pageY <= state.WindowLastPage[level].y; pageY++)
            {
                for (int pageX = state.WindowFirstPage[level].x; pageX <= state.WindowLastPage[level].x; pageX++)
                {
                    var page = new Vector2Int(pageX, pageY);
                    int slot = SlotIndex(level, pageX, pageY);
                    if (!IsActive(state, slot, page))
                    {
                        state.Table[slot] = 0u;
                        continue;
                    }

                    if (state.SlotPages[slot] < 0)
                    {
                        state.SlotPages[slot] = state.FreePages.Pop();
                        state.SlotNew[slot] = true;
                    }

                    state.Table[slot] = EncodeEntry(state.SlotPages[slot], state.PoolPages);
                }
            }

            state.LevelHasPages[level] = true;
        }

        // The budget: the levels keep their active pages from the coarsest, each with room for its dynamic pages (from
        // the read-back merges per level; all its pages before the first read-back). The first level that does not
        // fit keeps the pages nearest the camera with room for the same part of dynamic pages; finer levels keep none.
        // The last level always keeps its pages (the budget floor holds them). Returns the active pages that stay and
        // the dynamic pages reserved for them.
        private int ApplyBudget(CameraState state, Vector2[] cameraPages, out int reservedDynamic)
        {
            int remaining = state.BudgetPages;
            int activePages = 0;
            reservedDynamic = 0;
            state.DeniedPages = 0;
            for (int level = state.ClipmapCount - 1; level >= 0; level--)
            {
                if (!state.Paged[level])
                    continue;

                // The last level reserves a dynamic page for each of its pages: it merges first and has no coarser
                // level to fall back to.
                int active = state.LevelActivePages[level];
                bool last = level == state.ClipmapCount - 1;
                int dynamic = Mathf.Min(active,
                    state.HasDynamicCount && !last ? GetDynamicTarget(state.LevelDynamicPages[level]) : active);
                int kept = active;
                if (!last && active + dynamic > remaining)
                {
                    kept = active > 0 ? Mathf.Clamp((int)((long)remaining * active / (active + dynamic)), 0, active) : 0;
                    dynamic = Mathf.Min(dynamic, remaining - kept);
                    KeepNearestPages(state, level, kept, cameraPages[level]);
                    state.DeniedPages += active - kept;
                    state.LevelActivePages[level] = kept;
                }

                remaining = Mathf.Max(remaining - kept - dynamic, 0);
                activePages += kept;
                reservedDynamic += dynamic;
            }

            return activePages;
        }

        // Keeps a level's kept active window pages that lie nearest the camera (cameraPage: the camera in the level's
        // global pages) and frees the others: they are not active this frame, so their taps read the coarser level.
        private void KeepNearestPages(CameraState state, int level, int kept, Vector2 cameraPage)
        {
            const int Slots = LevelCount * LevelEntries;
            _nearestPages.Clear();
            for (int pageY = state.WindowFirstPage[level].y; pageY <= state.WindowLastPage[level].y; pageY++)
            {
                for (int pageX = state.WindowFirstPage[level].x; pageX <= state.WindowLastPage[level].x; pageX++)
                {
                    int slot = SlotIndex(level, pageX, pageY);
                    if (!IsActive(state, slot, new Vector2Int(pageX, pageY)))
                        continue;

                    // The squared distance in quarter pages, a whole number, so equal poses give equal orders.
                    float x = pageX + 0.5f - cameraPage.x;
                    float y = pageY + 0.5f - cameraPage.y;
                    long distance = (long)Mathf.Round((x * x + y * y) * 16f);
                    _nearestPages.Add(distance * Slots + slot);
                }
            }

            _nearestPages.Sort();
            for (int index = kept; index < _nearestPages.Count; index++)
            {
                int slot = (int)(_nearestPages[index] % Slots);
                FreeSlot(state, slot);
                state.SlotWanted[slot] = int.MinValue / 2;
            }
        }

        private static void FreeSlot(CameraState state, int slot)
        {
            if (state.SlotPages[slot] >= 0)
                state.FreePages.Push(state.SlotPages[slot]);

            state.SlotPages[slot] = -1;
            state.SlotNew[slot] = false;
            state.Table[slot] = 0u;
        }

        // Every allocated page of the level copies again this frame.
        private static void RefreshLevel(CameraState state, int level)
        {
            for (int slot = level * LevelEntries; slot < (level + 1) * LevelEntries; slot++)
            {
                if (state.SlotPages[slot] >= 0)
                    state.SlotNew[slot] = true;
            }
        }

        private static void FreeLevel(CameraState state, int level)
        {
            if (!state.LevelHasPages[level])
                return;

            for (int slot = level * LevelEntries; slot < (level + 1) * LevelEntries; slot++)
            {
                FreeSlot(state, slot);
                state.SlotWanted[slot] = int.MinValue / 2;
            }

            state.LevelHasPages[level] = false;
        }

        // Sizes the static part of the pool to this frame's active pages (one row of headroom) and the dynamic part to
        // the read-back merge count (DynamicHeadroom). A part grows before it overflows and shrinks to its peak need
        // after it stayed ShrinkRows rows too large for ShrinkFrames. Both parts stay within the budget: the static
        // part leaves room for the reserved dynamic pages (ApplyBudget). ResizePool keeps the static pages.
        private void EnsureCapacity(CameraState state, int activePages, int reservedDynamic)
        {
            int rowPages = state.PoolPages;
            int maximumPages = state.ClipmapCount * WindowPagesPerLevel(state.TileResolution);

            // The active pages of this frame are known now: the static part grows only when they do not fit.
            int staticPages = state.StaticPages;
            state.PeakActivePages = Mathf.Max(state.PeakActivePages, activePages);
            int staticTarget = Mathf.Min(maximumPages, state.PeakActivePages + rowPages);
            if (activePages > staticPages)
                staticPages = Mathf.Min(maximumPages, activePages + rowPages);
            else if (IsTooLarge(ref state.StaticLowFrames, ref state.PeakActivePages, activePages, staticTarget,
                         staticPages, rowPages))
                staticPages = staticTarget;

            // The merge count is one or more frames late and counts the pages that did not get a dynamic page too.
            // A merge never takes more dynamic pages than there are allocated pages.
            int dynamicPages = state.DynamicPages;
            int mergedPages = state.LastDynamicPages;
            if (state.HasDynamicCount)
            {
                state.PeakDynamicPages = Mathf.Max(state.PeakDynamicPages, mergedPages);
                int dynamicTarget = GetDynamicTarget(state.PeakDynamicPages);
                if (mergedPages > dynamicPages * DynamicGrowRatio)
                    dynamicPages = Mathf.Max(dynamicPages, GetDynamicTarget(mergedPages));
                else if (IsTooLarge(ref state.DynamicLowFrames, ref state.PeakDynamicPages, mergedPages, dynamicTarget,
                             dynamicPages, rowPages))
                    dynamicPages = dynamicTarget;
            }

            // One row below the room, so small changes of the reservation do not resize the pool every frame.
            int budget = state.BudgetPages;
            if (staticPages > activePages && staticPages + reservedDynamic > budget)
                staticPages = Mathf.Max(activePages, budget - reservedDynamic - rowPages);

            dynamicPages = Mathf.Min(dynamicPages, staticPages);
            // Under pressure the dynamic part holds the reservation (the last level merges first, Execute).
            if (state.DeniedPages > 0)
                dynamicPages = Mathf.Max(dynamicPages, reservedDynamic);
            dynamicPages = Mathf.Min(dynamicPages, Mathf.Max(budget - staticPages, 0));
            if (staticPages != state.StaticPages)
            {
                state.StaticLowFrames = 0;
                state.PeakActivePages = activePages;
            }

            if (dynamicPages != state.DynamicPages)
            {
                state.DynamicLowFrames = 0;
                state.PeakDynamicPages = mergedPages;
            }

            if (staticPages != state.StaticPages || dynamicPages != state.DynamicPages)
                ResizePool(state, staticPages, dynamicPages);
        }

        private static int GetDynamicTarget(int mergedPages)
        {
            return Mathf.CeilToInt(mergedPages * DynamicHeadroom) + MinimumDynamicPages;
        }

        // Counts the frames that a pool part stayed at least ShrinkRows rows larger than its target (from the peak need
        // of these frames). A part that is not too large restarts the count and the peak. True after ShrinkFrames.
        private static bool IsTooLarge(ref int lowFrames, ref int peak, int need, int target, int size, int rowPages)
        {
            if (target > size - ShrinkRows * rowPages)
            {
                lowFrames = 0;
                peak = need;
                return false;
            }

            return ++lowFrames >= ShrinkFrames;
        }

        private static int WindowPagesPerLevel(int tileResolution)
        {
            int windowPages = tileResolution / PageTexels + 1;
            return windowPages * windowPages;
        }

        private static int[] CreateSlots(int value)
        {
            var slots = new int[LevelCount * LevelEntries];
            Array.Fill(slots, value);
            return slots;
        }

        // gpu: the GPU owns the table (the pool then has the budget's size).
        private CameraState GetOrCreateState(Camera camera, int clipmapCount, int tileResolution, int budgetPages, bool gpu)
        {
            if (_states.TryGetValue(camera, out CameraState state) &&
                state.ClipmapCount == clipmapCount &&
                state.TileResolution == tileResolution &&
                (state.Gpu != null) == gpu &&
                (!gpu || state.Gpu.BudgetPages == budgetPages))
                return state;

            if (state != null)
                Release(state);

            state = new CameraState
            {
                ClipmapCount = clipmapCount,
                TileResolution = tileResolution,
                TableBuffer = new GraphicsBuffer(GraphicsBuffer.Target.Structured, LevelCount * LevelEntries, sizeof(uint))
                {
                    name = "Looga Shadow Page Table"
                },
                CounterBuffer = new GraphicsBuffer(GraphicsBuffer.Target.Structured, CounterCount, sizeof(uint))
                {
                    name = "Looga Shadow Dynamic Page Counter"
                }
            };
            CameraState capturedState = state;
            state.OnCounterReadback = request =>
            {
                capturedState.CounterReadbackPending = false;
                if (request.hasError)
                    return;

                var counters = request.GetData<uint>();
                capturedState.LastDynamicPages = 0;
                for (int level = 0; level < LevelCount; level++)
                {
                    capturedState.LevelDynamicPages[level] = (int)counters[CounterLevels + level];
                    capturedState.LastDynamicPages += capturedState.LevelDynamicPages[level];
                }

                capturedState.LastFallbackPages = (int)counters[CounterFallbacks];
                capturedState.LastDroppedPages = (int)counters[CounterDropped];
                capturedState.HasDynamicCount = true;
            };
            // The first frames have no marks and want every window page, and no merge count is known: both parts hold
            // every window page (half the budget each at most) until they shrink. The row width makes the largest pool
            // square.
            int maximumPages = clipmapCount * WindowPagesPerLevel(tileResolution);
            if (gpu)
            {
                state.PoolPages = Mathf.CeilToInt(Mathf.Sqrt(budgetPages));
                state.Gpu = new LoogaShadowGpuPages(_gpuKernels, clipmapCount, tileResolution / PageTexels, state.PoolPages,
                    budgetPages);
                state.PoolRows = state.Gpu.Pages / state.PoolPages;
                state.Pool = CreatePoolTexture(state.PoolPages, state.PoolRows);
                state.CounterBuffer.SetData(ZeroCounter);
                _states[camera] = state;
                return state;
            }

            state.PoolPages = Mathf.CeilToInt(Mathf.Sqrt(2 * maximumPages));
            int startPages = Mathf.Min(maximumPages, budgetPages / 2);
            ResizePool(state, startPages, startPages);
            _states[camera] = state;
            return state;
        }

        // Sets the pool to staticPages static and dynamicPages dynamic physical pages, in whole rows of PoolPages pages.
        // The static pages keep their content: an allocated page keeps its physical page or, at or past the new static
        // count, moves to a free page below it, and a new pool texture gets every allocated page (LoogaMovePages).
        // Dynamic pages hold only one frame's merge and do not copy. The copy runs now (Graphics.ExecuteCommandBuffer),
        // after the last frame's commands and before this frame's. Call before AcquireActivePages writes the table.
        private void ResizePool(CameraState state, int staticPages, int dynamicPages)
        {
            int rows = (staticPages + dynamicPages + state.PoolPages - 1) / state.PoolPages;
            var used = new bool[staticPages];
            for (int slot = 0; slot < state.SlotPages.Length; slot++)
            {
                int page = state.SlotPages[slot];
                if (page >= 0 && page < staticPages)
                    used[page] = true;
            }

            _moves.Clear();
            bool moved = false;
            int freePage = 0;
            for (int slot = 0; slot < state.SlotPages.Length; slot++)
            {
                int page = state.SlotPages[slot];
                if (page < 0)
                    continue;

                if (page >= staticPages)
                {
                    // The allocated pages fit the new static part (EnsureCapacity).
                    while (used[freePage])
                        freePage++;

                    used[freePage] = true;
                    state.SlotPages[slot] = freePage;
                    moved = true;
                }

                _moves.Add(new Vector2Int(page, state.SlotPages[slot]));
            }

            RenderTexture previous = state.Pool;
            if (previous == null || rows != state.PoolRows || moved)
            {
                state.Pool = CreatePoolTexture(state.PoolPages, rows);
                if (previous != null)
                {
                    if (_moves.Count > 0)
                        CopyPages(previous, state.Pool, state.PoolPages);

                    previous.Release();
                    CoreUtils.Destroy(previous);
                }
            }

            if (state.MergeBuffer == null || state.MergeBuffer.count < staticPages)
            {
                state.MergeBuffer?.Release();
                state.MergeBuffer = new GraphicsBuffer(GraphicsBuffer.Target.Structured, staticPages, 4 * sizeof(int))
                {
                    name = "Looga Shadow Page Merges"
                };
            }

            state.PoolRows = rows;
            state.StaticPages = staticPages;
            state.DynamicPages = dynamicPages;
            state.FreePages.Clear();
            for (int physicalPage = staticPages - 1; physicalPage >= 0; physicalPage--)
            {
                if (!used[physicalPage])
                    state.FreePages.Push(physicalPage);
            }
        }

        // Copies the pages of _moves from the old pool into the new pool now.
        private void CopyPages(RenderTexture source, RenderTexture destination, int poolPages)
        {
            if (_moveBuffer == null || _moveBuffer.count < _moves.Count)
            {
                _moveBuffer?.Release();
                _moveBuffer = new GraphicsBuffer(GraphicsBuffer.Target.Structured, _moves.Count, 2 * sizeof(int))
                {
                    name = "Looga Shadow Page Moves"
                };
            }

            CommandBuffer cmd = CommandBufferPool.Get("Looga Shadows Page Pool Resize");
            int groups = (PageStride + CopyGroupSize - 1) / CopyGroupSize;
            cmd.SetBufferData(_moveBuffer, _moves, 0, 0, _moves.Count);
            cmd.SetComputeTextureParam(_shader, _moveKernel, MoveSourceId, source);
            cmd.SetComputeTextureParam(_shader, _moveKernel, PoolOutputId, destination);
            cmd.SetComputeBufferParam(_shader, _moveKernel, MovesId, _moveBuffer);
            cmd.SetComputeVectorParam(_shader, MoveDataId, new Vector4(poolPages, 0f, 0f, 0f));
            cmd.DispatchCompute(_shader, _moveKernel, groups, groups, _moves.Count);
            Graphics.ExecuteCommandBuffer(cmd);
            CommandBufferPool.Release(cmd);
        }

        private static RenderTexture CreatePoolTexture(int poolPages, int rows)
        {
            var pool = new RenderTexture(new RenderTextureDescriptor(
                poolPages * PageStride,
                rows * PageStride,
                GraphicsFormat.R32_UInt,
                GraphicsFormat.None)
            {
                enableRandomWrite = true,
                useMipMap = false,
                autoGenerateMips = false
            })
            {
                name = "Looga Shadow Page Pool",
                // A scene load in the editor destroys the textures without this, and the page state keeps the pool.
                hideFlags = HideFlags.HideAndDontSave,
                filterMode = FilterMode.Point,
                wrapMode = TextureWrapMode.Clamp
            };
            pool.Create();
            return pool;
        }

        private static void EnsureCopyBuffers(CameraState state)
        {
            int count = Mathf.Max(state.Copies.Count, 1);
            if (state.CopyBuffer != null && state.CopyBuffer.count >= count)
                return;

            state.CopyBuffer?.Release();
            state.RegionBuffer?.Release();
            state.CopyBuffer = new GraphicsBuffer(GraphicsBuffer.Target.Structured, count, 4 * sizeof(int))
            {
                name = "Looga Shadow Page Copies"
            };
            state.RegionBuffer = new GraphicsBuffer(GraphicsBuffer.Target.Structured, count, 4 * sizeof(uint))
            {
                name = "Looga Shadow Page Copy Regions"
            };
        }

        private static void ReleasePool(CameraState state)
        {
            if (state.Pool != null)
            {
                state.Pool.Release();
                CoreUtils.Destroy(state.Pool);
                state.Pool = null;
            }

            state.MergeBuffer?.Release();
            state.MergeBuffer = null;
        }

        private static void Release(CameraState state)
        {
            ReleasePool(state);
            state.Gpu?.Dispose();
            state.WriteLookupBuffer?.Release();
            state.DynamicLookupBuffer?.Release();
            state.TableBuffer?.Release();
            state.CopyBuffer?.Release();
            state.RegionBuffer?.Release();
            state.CounterBuffer?.Release();
        }

        /// <summary>
        /// Frees the state of a camera (an idle camera). Returns false while its counter readback is pending; the
        /// caller tries again later.
        /// </summary>
        public bool ReleaseCamera(Camera camera)
        {
            if (!_states.TryGetValue(camera, out CameraState state))
                return true;

            if (state.CounterReadbackPending || state.Gpu != null && state.Gpu.HasPendingFeedback)
                return false;

            Release(state);
            _states.Remove(camera);
            return true;
        }

        private void RemoveDestroyedCameras()
        {
            foreach (KeyValuePair<Camera, CameraState> entry in _states)
            {
                if (entry.Key == null)
                    _destroyedCameras.Add(entry.Key);
            }

            foreach (Camera camera in _destroyedCameras)
            {
                Release(_states[camera]);
                _states.Remove(camera);
            }

            _destroyedCameras.Clear();
        }
    }
}
