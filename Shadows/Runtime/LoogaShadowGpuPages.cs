using System;
using System.Collections.Generic;
using Unity.Collections;
using UnityEngine;
using UnityEngine.Experimental.Rendering;
using UnityEngine.Rendering;

namespace LoogaSoft.Shadows
{
    /// <summary>
    /// The GPU-owned page table of one camera (stage D2 step 4, doubling levels). The GPU decides in each frame which
    /// pages the frame needs, from the page marks of the same frame (LoogaShadowPageTable.compute). The casters draw into
    /// the pages that the GPU lists.
    /// Wanted pages: the marks, their parents (a page without a physical page reads a coarser level) and the whole window of
    /// the always resident levels. A page stays for KeepFrames after it was last wanted.
    /// The pool has a fixed size (the budget). Static pages and the dynamic pages of the frame share one free list.
    /// Static casters need draws that the CPU records before the GPU decides (U-D16 = A). The CPU records them for the
    /// planned pages: while the camera moves, the window pages of each level that the camera's view can reach, else the
    /// last known wanted pages, without the pages that the newest feedback shows clean. The GPU fills only planned pages. A wanted page that is not planned
    /// waits and reads a coarser page. The always resident levels have most casters, so their draws are recorded only
    /// for the strips that enter their windows.
    /// The feedback (wanted and clean pages, counters) arrives one or more frames late. Only the plan and the statistics
    /// use it.
    /// </summary>
    internal sealed class LoogaShadowGpuPages : IDisposable
    {
        private const int LevelCount = LoogaShadowPageStatistics.LevelCount;
        private const int TableSize = LoogaShadowPageStatistics.TableSize;
        private const int PageTexels = LoogaShadowPageStatistics.PageTexels;
        private const int Slots = LevelCount * TableSize * TableSize;
        private const int MaskWords = LevelCount * TableSize;
        private const int PageStride = PageTexels + 1;
        private const int GroupSize = 64;

        /// <summary>The first word of the pages to fill in <see cref="Masks"/>.</summary>
        public const int FillMaskWord = MaskWords;

        // The coarsest levels that always keep their whole window (U-D16).
        internal const int AlwaysResidentLevels = 4;
        // An unwanted page stays for these frames while the pool has room.
        private const int KeepFrames = 32;
        // The feedback calls a page clean when it was wanted in these last frames. The page then stays until the feedback
        // arrives.
        private const int CleanFrames = 16;
        // The camera counts as moving for these frames after its last change, so a late feedback of the motion is complete.
        private const int MovingFrames = 12;
        // Each readback request costs about 0.7 ms on the render thread with Direct3D 12 (a queue submission), so not every
        // frame reads back.
        private const int MovingFeedbackInterval = 2;
        private const int StillFeedbackInterval = 4;
        // When the pool evicts unwanted pages younger than this (frames), a clean page can go before the feedback arrives.
        private const int StableAge = 12;
        // Feedback older than this (frames) is not used: every page is planned.
        private const int MaximumFeedbackAge = 30;
        private const int History = 64;

        // Layouts of LoogaShadowPageTable.compute.
        private const int MaskSections = 4;
        private const int CounterWords = 256;
        private const int MergeWords = LevelCount + 3;
        private const int FeedbackCounters = 2 * MaskWords;
        private const int FeedbackMerge = FeedbackCounters + CounterWords;
        private const int FeedbackWords = FeedbackMerge + MergeWords;
        private const int CountDenied = 2;
        private const int CountLate = 3;
        private const int CountAgeLimit = 5;
        private const int CountNew = 7;
        private const int CountFills = 8;
        private const int CountListed = 9;
        private const int CountResident = 10;
        private const int CountWanted = 11;
        private const int CountRefilled = 12;
        private const int ArgsMerge = LevelCount * 3;
        private const int ArgsApron = ArgsMerge + LevelCount * LevelCount * 3;
        private const int ArgsWords = ArgsApron + 3;
        private const int WindowFree = 1;
        private const int WindowRefill = 2;
        // The changed rects of a level that a page with only changed casters fills (partial fill); more rects fill whole
        // pages. Per level one vector with the count, then the rects.
        private const int MaximumChangedRects = 64;
        private const int ChangedRectStride = MaximumChangedRects + 1;
        // A page rect that holds the whole page (PageRects).
        private const uint WholePageRect = (uint)PageTexels << 16 | (uint)PageTexels << 24;

        private static readonly int ChangedRectsId = Shader.PropertyToID("_LoogaGpuPageChangedRects");
        private static readonly int PageRectsId = Shader.PropertyToID("_LoogaGpuPageRects");
        private static readonly int FillRegionsId = Shader.PropertyToID("_LoogaGpuPageFillRegions");
        private static readonly int WindowsId = Shader.PropertyToID("_LoogaGpuPageWindows");
        private static readonly int CameraId = Shader.PropertyToID("_LoogaGpuPageCamera");
        private static readonly int FrameId = Shader.PropertyToID("_LoogaGpuPageFrame");
        private static readonly int PoolId = Shader.PropertyToID("_LoogaGpuPagePool");
        private static readonly int RulesId = Shader.PropertyToID("_LoogaGpuPageRules");
        private static readonly int RefillsId = Shader.PropertyToID("_LoogaGpuPageRefills");
        private static readonly int MarksId = Shader.PropertyToID("_LoogaGpuPageMarks");
        private static readonly int CpuId = Shader.PropertyToID("_LoogaGpuPageCpu");
        private static readonly int MergedId = Shader.PropertyToID("_LoogaGpuPageMerged");
        private static readonly int SlotsId = Shader.PropertyToID("_LoogaGpuPageSlots");
        private static readonly int MasksId = Shader.PropertyToID("_LoogaGpuPageMasks");
        private static readonly int CountersId = Shader.PropertyToID("_LoogaGpuPageCounters");
        private static readonly int UsedId = Shader.PropertyToID("_LoogaGpuPageUsed");
        private static readonly int FreeId = Shader.PropertyToID("_LoogaGpuPageFree");
        private static readonly int FillsId = Shader.PropertyToID("_LoogaGpuPageFills");
        private static readonly int ListId = Shader.PropertyToID("_LoogaGpuPageList");
        private static readonly int ArgsId = Shader.PropertyToID("_LoogaGpuPageArgs");
        private static readonly int EntriesId = Shader.PropertyToID("_LoogaGpuPageEntries");
        private static readonly int StaticLookupId = Shader.PropertyToID("_LoogaGpuPageStaticLookup");
        private static readonly int DynamicLookupId = Shader.PropertyToID("_LoogaGpuPageDynamicLookup");
        private static readonly int FeedbackId = Shader.PropertyToID("_LoogaGpuPageFeedback");
        private static readonly ProfilingSampler AllocateSampler = new("Looga Shadows Page Allocate");
        private static readonly ProfilingSampler FeedbackSampler = new("Looga Shadows Page Feedback");
        private static readonly uint[] AllWords = CreateAllWords();

        /// <summary>The compute shader and its kernels.</summary>
        internal sealed class Kernels
        {
            public readonly ComputeShader Shader;
            public readonly int Wanted;
            public readonly int Classify;
            public readonly int Budget;
            public readonly int Evict;
            public readonly int Free;
            public readonly int Assign;
            public readonly int Offsets;
            public readonly int Lists;
            public readonly int Tables;
            public readonly int Feedback;

            public Kernels(ComputeShader shader)
            {
                Shader = shader;
                Wanted = shader.FindKernel("LoogaPagesWanted");
                Classify = shader.FindKernel("LoogaPagesClassify");
                Budget = shader.FindKernel("LoogaPagesBudget");
                Evict = shader.FindKernel("LoogaPagesEvict");
                Free = shader.FindKernel("LoogaPagesFree");
                Assign = shader.FindKernel("LoogaPagesAssign");
                Offsets = shader.FindKernel("LoogaPagesOffsets");
                Lists = shader.FindKernel("LoogaPagesLists");
                Tables = shader.FindKernel("LoogaPagesTables");
                Feedback = shader.FindKernel("LoogaPagesFeedback");
            }
        }

        // What the CPU did in one frame: the level windows, the changed pages and the planned pages of the frame.
        // Recorded: the GPU got the frame (RecordAllocate), so the fill history of the GPU holds its fill pages.
        private sealed class FrameRecord
        {
            public int Frame = -1;
            public bool Recorded;
            public readonly Vector2Int[] FirstPage = new Vector2Int[LevelCount];
            public readonly uint[] Changed = new uint[MaskWords];
            public readonly uint[] Planned = new uint[MaskWords];
        }

        private readonly Kernels _kernels;
        private readonly int _levelCount;
        private readonly int _windowPages;
        private readonly FrameRecord[] _records = new FrameRecord[History];
        private readonly Queue<int> _pendingFeedback = new();
        private readonly Action<AsyncGPUReadbackRequest> _onFeedback;
        private readonly uint[] _cpuWords = new uint[2 * MaskWords];
        private readonly int[] _changedRects = new int[LevelCount * ChangedRectStride * 4];
        private readonly uint[] _feedback = new uint[FeedbackWords];
        private readonly Vector4[] _windows = new Vector4[LevelCount];
        private readonly Vector4[] _cameraPages = new Vector4[LevelCount];
        private readonly Vector2Int[] _firstPage = new Vector2Int[LevelCount];
        private readonly bool[] _paged = new bool[LevelCount];
        private readonly int[] _flags = new int[LevelCount];
        private readonly float[] _reachPages = new float[LevelCount];
        private int _frame;
        private int _feedbackFrame = -1;
        private int _requestedFrame;
        private bool _hasMerged;
        private bool _moving;
        // The frame in which the plan of a level was deferred (TryDeferLevel).
        private readonly int[] _deferredFrames = CreateFrames();
        // Page refills (RequestRefill): the requests that wait (x = level, y = frame), per level the frame whose fill
        // pages the level refills next (-1: none), and per level the refill of this frame for the GPU.
        private readonly List<Vector2Int> _refillRequests = new();
        private readonly int[] _refillFrames = CreateFrames();
        private readonly Vector4[] _refills = new Vector4[LevelCount];
        private bool _refillsRecorded;
        private bool _disposed;
        private bool _recorded;
        private bool _carries;
        private int _previousFrame;
        private int _stillFrames;
        private Vector3 _cameraPosition;
        private Quaternion _cameraRotation;
        private Matrix4x4 _cameraProjection;
        // The camera's view on the light plane: a sector from the camera between two edges (inner normals), or the whole
        // plane.
        private bool _hasSector;
        private Vector2 _sectorNormalA;
        private Vector2 _sectorNormalB;

        private readonly GraphicsBuffer _cpuBuffer;
        private readonly GraphicsBuffer _changedRectBuffer;
        private readonly GraphicsBuffer _slots;
        private readonly GraphicsBuffer _used;
        private readonly GraphicsBuffer _feedbackBuffer;

        /// <summary>
        /// The page masks, toroidal words as the marks (per level 32 words): the pages that take dynamic casters, then the
        /// pages that the static casters fill in this frame.
        /// </summary>
        public GraphicsBuffer Masks { get; }

        /// <summary>The counters of the frame. A level's fill pages: first at word 80 + level, count at word 48 + level.</summary>
        public GraphicsBuffer Counters { get; }

        /// <summary>The free physical pages. The dynamic pages of the frame start at counter 6.</summary>
        public GraphicsBuffer FreePages { get; }

        /// <summary>The pages to fill, per level (level texel xy, level, physical page).</summary>
        public GraphicsBuffer Fills { get; }

        /// <summary>
        /// The texels of each page to fill that change, in the order of <see cref="Fills"/>: x = first page texel
        /// (x | y &lt;&lt; 16), y = end page texel (x | y &lt;&lt; 16), as the copy regions of LoogaShadowPageMark.compute.
        /// </summary>
        public GraphicsBuffer FillRegions { get; }

        /// <summary>
        /// Per table slot (level * 1024 + (global page y and 31) * 32 + (global page x and 31)): the texels of the slot's
        /// page that the static casters fill in this frame, x0 | y0 &lt;&lt; 8 | x1 &lt;&lt; 16 | y1 &lt;&lt; 24 in page
        /// texels, end exclusive. A new or refilled page fills all its texels; a page with only changed casters fills the
        /// changed rects. Valid for the pages to fill of the frame (the fill section of <see cref="Masks"/>).
        /// </summary>
        public GraphicsBuffer PageRects { get; }

        /// <summary>The pages that merge dynamic casters, per level (level texel xy, table index, physical page).</summary>
        public GraphicsBuffer List { get; }

        public GraphicsBuffer Arguments { get; }
        public GraphicsBuffer StaticLookup { get; }
        public GraphicsBuffer DynamicLookup { get; }

        /// <summary>Physical pages of the pool and of each pool row.</summary>
        public int Pages { get; }
        public int RowPages { get; }

        /// <summary>The budget (pages) that the table was made for.</summary>
        public int BudgetPages { get; }

        public bool HasPendingFeedback => _pendingFeedback.Count > 0;

        // Statistics of the newest feedback.
        public int ResidentPages { get; private set; }
        public int WantedPages { get; private set; }
        public int DeniedPages { get; private set; }
        public int LatePages { get; private set; }
        public int FillPages { get; private set; }
        public int ListedPages { get; private set; }
        public int DynamicPages { get; private set; }
        public int FallbackPages { get; private set; }
        public int DroppedPages { get; private set; }

        /// <summary>Age in frames of the newest feedback; -1: none.</summary>
        public int FeedbackAge => _feedbackFrame >= 0 ? _frame - _feedbackFrame : -1;

        /// <summary>The planned pages of the frame (static draws recorded).</summary>
        public int PlannedPages { get; private set; }

        /// <summary>The frame that the table plans now. A fill view of this frame fills the fill pages of this frame.</summary>
        public int Frame => _frame;

        /// <summary>The page refills that <see cref="RequestRefill"/> accepted.</summary>
        public int RefillRequests { get; private set; }

        /// <summary>The page refills whose fill pages were gone: their levels redrew all pages.</summary>
        public int RefillFallbacks { get; private set; }

        /// <summary>The pages that the newest feedback of a frame with refills marked again.</summary>
        public int LastRefilledPages { get; private set; }

        /// <summary>All pages that the refills marked again (from the feedback of each frame with refills).</summary>
        public long RefilledPages { get; private set; }

        /// <summary>
        /// Pages around each mark that are wanted too (diagnostics, default 0: the marks of the same frame need no margin).
        /// </summary>
        public static int MarkMargin { get; set; }

        /// <summary>
        /// Creates the table of a camera. rowPages: physical pages of a pool row. The pool gets the whole rows that the
        /// budget holds.
        /// </summary>
        public LoogaShadowGpuPages(Kernels kernels, int levelCount, int windowPages, int rowPages, int budgetPages)
        {
            _kernels = kernels;
            _levelCount = levelCount;
            _windowPages = windowPages;
            RowPages = rowPages;
            BudgetPages = budgetPages;
            Pages = Mathf.Max(budgetPages / rowPages, 1) * rowPages;
            _onFeedback = OnFeedback;
            for (int index = 0; index < History; index++)
                _records[index] = new FrameRecord();

            _cpuBuffer = Create("CPU Pages", _cpuWords.Length, sizeof(uint));
            _changedRectBuffer = Create("Changed Rects", LevelCount * ChangedRectStride, 4 * sizeof(int));
            _slots = Create("Slots", Slots, 4 * sizeof(uint));
            _used = Create("Used", (Pages + 31) / 32, sizeof(uint));
            _feedbackBuffer = Create("Feedback", FeedbackWords, sizeof(uint));
            // The mask sections, then the fill history: the fill pages of each of the last History frames.
            Masks = Create("Masks", (MaskSections + History) * MaskWords, sizeof(uint));
            Counters = Create("Counters", CounterWords, sizeof(uint));
            FreePages = Create("Free", Pages, sizeof(uint));
            Fills = Create("Fills", Pages, 4 * sizeof(uint));
            FillRegions = Create("Fill Regions", Pages, 4 * sizeof(uint));
            PageRects = Create("Page Rects", Slots, sizeof(uint));
            List = Create("List", Pages, 4 * sizeof(uint));
            StaticLookup = Create("Static Lookup", Slots, sizeof(uint));
            DynamicLookup = Create("Dynamic Lookup", Slots, sizeof(uint));
            Arguments = new GraphicsBuffer(GraphicsBuffer.Target.Structured | GraphicsBuffer.Target.IndirectArguments,
                ArgsWords, sizeof(uint))
            {
                name = "Looga Shadow GPU Pages Arguments"
            };
            _slots.SetData(new uint[Slots * 4]);
            _used.SetData(new uint[_used.count]);
            Counters.SetData(new uint[CounterWords]);
            Arguments.SetData(new uint[ArgsWords]);
            Masks.SetData(new uint[Masks.count]);
            var wholePages = new uint[Slots];
            Array.Fill(wholePages, WholePageRect);
            PageRects.SetData(wholePages);
        }

        public void Dispose()
        {
            _disposed = true;
            _cpuBuffer.Release();
            _changedRectBuffer.Release();
            FillRegions.Release();
            PageRects.Release();
            _slots.Release();
            _used.Release();
            _feedbackBuffer.Release();
            Masks.Release();
            Counters.Release();
            FreePages.Release();
            Fills.Release();
            List.Release();
            StaticLookup.Release();
            DynamicLookup.Release();
            Arguments.Release();
        }

        #region Plan
        /// <summary>
        /// Starts a frame: the camera and the frame's record. Then call SetLevel and PlanLevel for each level.
        /// </summary>
        public void BeginFrame(Camera camera, Quaternion lightRotation, int frame)
        {
            // A frame that was planned but not drawn: its changes are still open.
            _carries = !_recorded && _frame > 0;
            _recorded = false;
            _previousFrame = _frame;
            _frame = frame;
            PlannedPages = 0;
            Transform transform = camera.transform;
            // The projection without jitter: the jitter of TAA is not motion.
            Matrix4x4 projection = camera.nonJitteredProjectionMatrix;
            // Exact comparisons: the operators ignore small steps, and a slow turn has only small steps.
            bool changed = !transform.position.Equals(_cameraPosition) || !transform.rotation.Equals(_cameraRotation) ||
                !projection.Equals(_cameraProjection);
            _cameraPosition = transform.position;
            _cameraRotation = transform.rotation;
            _cameraProjection = projection;
            _stillFrames = changed ? 0 : _stillFrames + 1;
            _moving = _stillFrames < MovingFrames;
            SetSector(camera, lightRotation);
            FrameRecord record = _records[frame & (History - 1)];
            record.Frame = frame;
            record.Recorded = false;
            Array.Clear(record.Changed, 0, record.Changed.Length);
            Array.Clear(record.Planned, 0, record.Planned.Length);
            Array.Clear(_cpuWords, 0, _cpuWords.Length);
            Array.Clear(_changedRects, 0, _changedRects.Length);
            Array.Clear(_refills, 0, _refills.Length);
        }

        /// <summary>
        /// The level of this frame. reachPages: the sample reach of the resolve in pages. free: the level has a new grid, so
        /// its pages go. refill: its stored depths changed, so its pages draw again.
        /// </summary>
        public void SetLevel(int level, bool paged, Vector2Int firstPage, Vector2 cameraPage, float reachPages, bool free,
            bool refill)
        {
            _paged[level] = paged;
            // The corner of a page is 0.71 pages from its centre, and the reach is a square.
            _reachPages[level] = reachPages * 1.42f + 0.71f + MarkMargin;
            _firstPage[level] = firstPage;
            _flags[level] = (free ? WindowFree : 0) | (refill ? WindowRefill : 0) | (_carries ? _flags[level] : 0);
            _cameraPages[level] = cameraPage;
            FrameRecord record = _records[_frame & (History - 1)];
            record.FirstPage[level] = firstPage;
            if (free || refill)
                Array.Copy(AllWords, 0, record.Changed, level * TableSize, TableSize);
        }

        // The receivers of the frame are inside the camera's view. On the light plane, the view is the sector between the
        // corner rays of the view, from the camera. A view that looks along the light covers the whole plane.
        private void SetSector(Camera camera, Quaternion lightRotation)
        {
            _hasSector = false;
            if (camera.orthographic)
                return;

            Matrix4x4 toLight = Matrix4x4.Rotate(Quaternion.Inverse(lightRotation)) * camera.cameraToWorldMatrix;
            Matrix4x4 inverse = _cameraProjection.inverse;
            Span<Vector2> rays = stackalloc Vector2[4];
            for (int corner = 0; corner < 4; corner++)
            {
                Vector3 view = inverse.MultiplyPoint(new Vector3((corner & 1) * 2f - 1f, (corner >> 1) * 2f - 1f, 1f));
                Vector3 ray = toLight.MultiplyVector(view);
                rays[corner] = new Vector2(ray.x, ray.y);
                if (rays[corner].sqrMagnitude < ray.sqrMagnitude * 1e-6f)
                    return;

                rays[corner] = rays[corner].normalized;
            }

            // The widest pair of rays holds the others when the sector is below 180 degrees.
            for (int a = 0; a < 4; a++)
            {
                for (int b = 0; b < 4; b++)
                {
                    if (a == b || Cross(rays[a], rays[b]) <= 1e-4f)
                        continue;

                    bool holds = true;
                    for (int other = 0; other < 4; other++)
                        holds &= Cross(rays[a], rays[other]) >= -1e-5f && Cross(rays[other], rays[b]) >= -1e-5f;
                    // The light axis inside the view: the corner rays are around it and no pair holds the others.
                    if (!holds)
                        continue;

                    _hasSector = true;
                    _sectorNormalA = new Vector2(-rays[a].y, rays[a].x);
                    _sectorNormalB = new Vector2(rays[b].y, -rays[b].x);
                    return;
                }
            }
        }

        private static float Cross(Vector2 a, Vector2 b) => a.x * b.y - a.y * b.x;

        // True when the view of the camera can read a page of the level: the page with the sample reach meets the sector.
        private bool IsInSector(int level, int pageX, int pageY)
        {
            if (!_hasSector)
                return true;

            var offset = new Vector2(pageX + 0.5f - _cameraPages[level].x, pageY + 0.5f - _cameraPages[level].y);
            float reach = _reachPages[level];
            return Vector2.Dot(_sectorNormalA, offset) >= -reach && Vector2.Dot(_sectorNormalB, offset) >= -reach;
        }

        /// <summary>
        /// The planned pages of a level: the static casters of these pages get draws. refillAll: all static casters
        /// changed. changed: the level texels of the changed static casters. changedRects: the same casters as separate
        /// rects (empty: use changed), so that scattered changes do not plan the pages between them. all: plan the whole
        /// window (the page check). Returns the planned pages' bounds in level texels (empty: none).
        /// </summary>
        public RectInt PlanLevel(int level, bool refillAll, RectInt changed, ReadOnlySpan<RectInt> changedRects, bool all)
        {
            if (!_paged[level])
            {
                // A level without pages has nothing to refill. Its next pages are on a new grid.
                DropRefills(level);
                return default;
            }

            FrameRecord refill = TakeRefill(level, ref refillAll);
            FrameRecord record = _records[_frame & (History - 1)];
            int word = level * TableSize;
            if (refillAll)
            {
                _flags[level] |= WindowRefill;
                Array.Copy(AllWords, 0, record.Changed, word, TableSize);
            }
            else if (changedRects.Length > 0)
            {
                foreach (RectInt rect in changedRects)
                    AddChanged(level, rect, record.Changed);
            }
            else if (changed.width > 0 && changed.height > 0)
            {
                AddChanged(level, changed, record.Changed);
            }

            // A page whose only change is in this frame's rects fills only their texels. A carried frame, a new grid or
            // a refill fills whole pages.
            bool partial = !refillAll && !all && !_carries && (_flags[level] & (WindowFree | WindowRefill)) == 0;
            if (partial && changedRects.Length > 0)
                SetChangedRects(level, changedRects);
            else if (partial && changed.width > 0 && changed.height > 0)
                SetChangedRects(level, stackalloc RectInt[] { changed });

            if (_carries)
            {
                FrameRecord previous = _records[_previousFrame & (History - 1)];
                for (int row = 0; row < TableSize; row++)
                    record.Changed[word + row] |= previous.Changed[word + row];
            }

            Vector2Int first = _firstPage[level];
            uint columns = RowMask(first.x);
            Array.Copy(record.Changed, word, _cpuWords, word, TableSize);
            bool hasFeedback = _feedbackFrame >= 0 && _frame - _feedbackFrame <= MaximumFeedbackAge;
            bool resident = level >= _levelCount - AlwaysResidentLevels;
            bool window = all || _moving || !hasFeedback || resident;
            // The always resident levels fill their whole window. Without feedback, all pages are new.
            bool sector = window && !all && !resident && _hasSector;
            bool usesClean = !all && (resident || !_moving || _feedback[FeedbackCounters + CountAgeLimit] >= StableAge);
            Vector2Int feedbackFirst = hasFeedback ? _records[_feedbackFrame & (History - 1)].FirstPage[level] : first;
            uint feedbackColumns = RowMask(feedbackFirst.x);
            int minX = _windowPages, minY = _windowPages, maxX = -1, maxY = -1;
            for (int row = 0; row < _windowPages; row++)
            {
                int pageY = first.y + row;
                int cell = word + (pageY & (TableSize - 1));
                uint planned = columns;
                if (hasFeedback && pageY >= feedbackFirst.y && pageY < feedbackFirst.y + _windowPages)
                {
                    // The feedback of an older window holds only the pages of that window.
                    uint wanted = _feedback[cell] & feedbackColumns;
                    uint clean = _feedback[MaskWords + cell] & feedbackColumns;
                    for (int frame = _feedbackFrame + 1; frame <= _frame && clean != 0u; frame++)
                        clean &= ~_records[frame & (History - 1)].Changed[cell];
                    // A clean bit must be of a page that both windows hold: the windows share no other page in a cell.
                    clean &= SharedColumns(first.x, feedbackFirst.x);
                    wanted &= SharedColumns(first.x, feedbackFirst.x);
                    planned &= (window ? uint.MaxValue : wanted) & (usesClean ? ~clean : uint.MaxValue);
                }
                else if (!window)
                {
                    planned = 0u;
                }

                // The refill plans the pages that the earlier frame planned. Only its fill pages fill (IsRefilled).
                Vector2Int refillFirst = refill != null ? refill.FirstPage[level] : default;
                if (refill != null && pageY >= refillFirst.y && pageY < refillFirst.y + _windowPages)
                    planned |= refill.Planned[cell] & SharedColumns(first.x, refillFirst.x);

                for (int column = 0; sector && column < _windowPages; column++)
                {
                    if (!IsInSector(level, first.x + column, pageY))
                        planned &= ~(1u << ((first.x + column) & (TableSize - 1)));
                }

                if (planned == 0u)
                    continue;

                _cpuWords[MaskWords + cell] = planned;
                minY = Mathf.Min(minY, row);
                maxY = row;
                for (int column = 0; column < _windowPages; column++)
                {
                    if ((planned >> ((first.x + column) & (TableSize - 1)) & 1u) == 0u)
                        continue;

                    minX = Mathf.Min(minX, column);
                    maxX = Mathf.Max(maxX, column);
                    PlannedPages++;
                }
            }

            return maxX < 0
                ? default
                : new RectInt(minX * PageTexels, minY * PageTexels, (maxX - minX + 1) * PageTexels,
                    (maxY - minY + 1) * PageTexels);
        }

        /// <summary>
        /// Takes the planned pages of a level out of the frame: its wanted pages without content wait and read a coarser
        /// level, so the level needs no fill view. Call after PlanLevel. False when the level cannot wait: an always
        /// resident level, a level with changed pages or without feedback, or one that waited in the last frame.
        /// </summary>
        public bool TryDeferLevel(int level)
        {
            if (level >= _levelCount - AlwaysResidentLevels || _deferredFrames[level] == _previousFrame ||
                _feedbackFrame < 0 || _frame - _feedbackFrame > MaximumFeedbackAge || _refills[level].x > 0f)
                return false;

            int word = level * TableSize;
            for (int row = 0; row < TableSize; row++)
            {
                if (_cpuWords[word + row] != 0u)
                    return false;
            }

            for (int row = 0; row < TableSize; row++)
                PlannedPages -= CountBits(_cpuWords[MaskWords + word + row]);
            Array.Clear(_cpuWords, MaskWords + word, TableSize);
            _deferredFrames[level] = _frame;
            return true;
        }

        private static int CountBits(uint bits)
        {
            int count = 0;
            for (; bits != 0u; bits &= bits - 1u)
                count++;
            return count;
        }

        private static int[] CreateFrames()
        {
            var frames = new int[LevelCount];
            Array.Fill(frames, -1);
            return frames;
        }

        /// <summary>The planned pages of a level as window rows (bit = window column).</summary>
        public void GetPlannedRows(int level, uint[] rows)
        {
            Array.Clear(rows, 0, rows.Length);
            Vector2Int first = _firstPage[level];
            int shift = first.x & (TableSize - 1);
            for (int row = 0; row < _windowPages && row < rows.Length; row++)
            {
                uint planned = _cpuWords[MaskWords + level * TableSize + ((first.y + row) & (TableSize - 1))];
                rows[row] = shift == 0 ? planned : (planned >> shift) | (planned << (TableSize - shift));
            }
        }

        /// <summary>The first global page of a level's window.</summary>
        public Vector2Int GetFirstPage(int level) => _firstPage[level];

        // The toroidal column bits of a window that starts at a global column.
        private uint RowMask(int firstColumn)
        {
            uint ones = _windowPages >= TableSize ? uint.MaxValue : (1u << _windowPages) - 1u;
            int shift = firstColumn & (TableSize - 1);
            return shift == 0 ? ones : (ones << shift) | (ones >> (TableSize - shift));
        }

        // The toroidal columns that two windows share as the same global column.
        private uint SharedColumns(int first, int other)
        {
            int begin = Mathf.Max(first, other);
            int end = Mathf.Min(first, other) + _windowPages;
            uint mask = 0u;
            for (int column = begin; column < end; column++)
                mask |= 1u << (column & (TableSize - 1));
            return mask;
        }

        // The changed rects of a level for the partial fills, in level texels of the window. With more than
        // MaximumChangedRects the level has none, so its changed pages fill whole.
        private void SetChangedRects(int level, ReadOnlySpan<RectInt> rects)
        {
            int start = level * ChangedRectStride * 4;
            if (rects.Length > MaximumChangedRects)
                return;

            int limit = _windowPages * PageTexels;
            int count = 0;
            foreach (RectInt rect in rects)
            {
                int xMin = Mathf.Clamp(rect.xMin, 0, limit);
                int yMin = Mathf.Clamp(rect.yMin, 0, limit);
                int xMax = Mathf.Clamp(rect.xMax, 0, limit);
                int yMax = Mathf.Clamp(rect.yMax, 0, limit);
                if (xMax <= xMin || yMax <= yMin)
                    continue;

                int index = start + (1 + count) * 4;
                _changedRects[index] = xMin;
                _changedRects[index + 1] = yMin;
                _changedRects[index + 2] = xMax;
                _changedRects[index + 3] = yMax;
                count++;
            }

            _changedRects[start] = count;
        }

        // Marks the window pages under a rect of level texels.
        private void AddChanged(int level, RectInt changed, uint[] words)
        {
            int firstX = Mathf.Clamp(changed.xMin / PageTexels, 0, _windowPages - 1);
            int lastX = Mathf.Clamp((changed.xMax - 1) / PageTexels, 0, _windowPages - 1);
            int firstY = Mathf.Clamp(changed.yMin / PageTexels, 0, _windowPages - 1);
            int lastY = Mathf.Clamp((changed.yMax - 1) / PageTexels, 0, _windowPages - 1);
            Vector2Int first = _firstPage[level];
            uint bits = 0u;
            for (int column = firstX; column <= lastX; column++)
                bits |= 1u << ((first.x + column) & (TableSize - 1));
            for (int row = firstY; row <= lastY; row++)
                words[level * TableSize + ((first.y + row) & (TableSize - 1))] |= bits;
        }
        #endregion

        #region Refill
        /// <summary>
        /// Requests a refill of the pages that a level filled in a frame (<see cref="Frame"/> of that frame). A caster
        /// calls this when its fill of the level could not draw all its casters (a list overflow). The next planned frame
        /// fills those pages again, whole. False when the table does not know the fill pages of the frame: the caller must
        /// redraw the level.
        /// </summary>
        public bool RequestRefill(int level, int frame)
        {
            if (_disposed || level < 0 || level >= _levelCount || !HasFillHistory(frame, _frame + 1))
                return false;

            RefillRequests++;
            var request = new Vector2Int(level, frame);
            if (_refillFrames[level] != frame && !_refillRequests.Contains(request))
                _refillRequests.Add(request);
            return true;
        }

        // True when the GPU fill history still holds the fill pages of a frame in a later frame. Each frame clears the
        // history section of the frame History frames before it.
        private bool HasFillHistory(int frame, int laterFrame)
        {
            FrameRecord record = _records[frame & (History - 1)];
            return record.Frame == frame && record.Recorded && frame < laterFrame && laterFrame - frame < History;
        }

        // The record of the frame whose fill pages the level refills in this frame, or null. One refill per level and
        // frame: the others wait. A refill whose fill history is gone redraws the level (refillAll).
        private FrameRecord TakeRefill(int level, ref bool refillAll)
        {
            if (_refillFrames[level] < 0)
            {
                for (int index = 0; index < _refillRequests.Count; index++)
                {
                    if (_refillRequests[index].x != level)
                        continue;

                    _refillFrames[level] = _refillRequests[index].y;
                    _refillRequests.RemoveAt(index);
                    break;
                }

                if (_refillFrames[level] < 0)
                    return null;
            }

            // A request of the planned frame itself waits for the next frame.
            int frame = _refillFrames[level];
            if (frame >= _frame)
                return null;

            if (!HasFillHistory(frame, _frame))
            {
                _refillFrames[level] = -1;
                RefillFallbacks++;
                refillAll = true;
                return null;
            }

            FrameRecord record = _records[frame & (History - 1)];
            Vector2Int first = record.FirstPage[level];
            _refills[level] = new Vector4((frame & (History - 1)) + 1, first.x, first.y, 0f);
            return record;
        }

        private void DropRefills(int level)
        {
            _refillFrames[level] = -1;
            _refills[level] = Vector4.zero;
            for (int index = _refillRequests.Count - 1; index >= 0; index--)
            {
                if (_refillRequests[index].x == level)
                    _refillRequests.RemoveAt(index);
            }
        }
        #endregion

        #region Record
        /// <summary>
        /// Decides the pages of the frame from the frame's marks. Writes the page entries, the lookups, the masks and the
        /// lists. merged: the merge counters of the camera's last frame.
        /// </summary>
        public void RecordAllocate(CommandBuffer cmd, GraphicsBuffer marks, GraphicsBuffer entries, GraphicsBuffer merged)
        {
            using var scope = new ProfilingScope(cmd, AllocateSampler);
            ComputeShader shader = _kernels.Shader;
            for (int level = 0; level < LevelCount; level++)
            {
                bool paged = level < _levelCount && _paged[level];
                _windows[level] = new Vector4(_firstPage[level].x, _firstPage[level].y, paged ? _windowPages : 0f,
                    paged ? _flags[level] : WindowFree);
            }

            cmd.SetBufferData(_cpuBuffer, _cpuWords);
            cmd.SetBufferData(_changedRectBuffer, _changedRects);
            cmd.SetComputeVectorArrayParam(shader, WindowsId, _windows);
            cmd.SetComputeVectorArrayParam(shader, CameraId, _cameraPages);
            cmd.SetComputeVectorParam(shader, FrameId, new Vector4(_frame, KeepFrames, CleanFrames, _levelCount));
            cmd.SetComputeVectorParam(shader, PoolId, new Vector4(RowPages, Pages, _hasMerged ? 1f : 0f,
                Mathf.Max(_levelCount - AlwaysResidentLevels, 0)));
            // The fill history section of this frame (+ 1), and the page refills of the frame.
            cmd.SetComputeVectorParam(shader, RulesId, new Vector4(MarkMargin, (_frame & (History - 1)) + 1, 0f, 0f));
            cmd.SetComputeVectorArrayParam(shader, RefillsId, _refills);
            _hasMerged = true;
            _recorded = true;
            FrameRecord record = _records[_frame & (History - 1)];
            Array.Copy(_cpuWords, MaskWords, record.Planned, 0, MaskWords);
            record.Recorded = true;
            _refillsRecorded = false;
            for (int level = 0; level < LevelCount; level++)
            {
                if (_refills[level].x <= 0f)
                    continue;

                _refillsRecorded = true;
                _refillFrames[level] = -1;
            }

            int kernel = _kernels.Wanted;
            cmd.SetComputeBufferParam(shader, kernel, MarksId, marks);
            cmd.SetComputeBufferParam(shader, kernel, MasksId, Masks);
            cmd.SetComputeBufferParam(shader, kernel, FeedbackId, _feedbackBuffer);
            cmd.SetComputeBufferParam(shader, kernel, CountersId, Counters);
            cmd.DispatchCompute(shader, kernel, 1, 1, 1);

            const int SlotGroups = Slots / GroupSize;
            kernel = _kernels.Classify;
            cmd.SetComputeBufferParam(shader, kernel, CpuId, _cpuBuffer);
            cmd.SetComputeBufferParam(shader, kernel, ChangedRectsId, _changedRectBuffer);
            cmd.SetComputeBufferParam(shader, kernel, PageRectsId, PageRects);
            cmd.SetComputeBufferParam(shader, kernel, SlotsId, _slots);
            cmd.SetComputeBufferParam(shader, kernel, MasksId, Masks);
            cmd.SetComputeBufferParam(shader, kernel, CountersId, Counters);
            cmd.DispatchCompute(shader, kernel, SlotGroups, 1, 1);

            kernel = _kernels.Budget;
            cmd.SetComputeBufferParam(shader, kernel, MergedId, merged);
            cmd.SetComputeBufferParam(shader, kernel, CountersId, Counters);
            cmd.DispatchCompute(shader, kernel, 1, 1, 1);

            kernel = _kernels.Evict;
            cmd.SetComputeBufferParam(shader, kernel, SlotsId, _slots);
            cmd.SetComputeBufferParam(shader, kernel, CountersId, Counters);
            cmd.SetComputeBufferParam(shader, kernel, UsedId, _used);
            cmd.DispatchCompute(shader, kernel, SlotGroups, 1, 1);

            kernel = _kernels.Free;
            cmd.SetComputeBufferParam(shader, kernel, UsedId, _used);
            cmd.SetComputeBufferParam(shader, kernel, FreeId, FreePages);
            cmd.SetComputeBufferParam(shader, kernel, CountersId, Counters);
            cmd.DispatchCompute(shader, kernel, (_used.count + GroupSize - 1) / GroupSize, 1, 1);

            kernel = _kernels.Assign;
            cmd.SetComputeBufferParam(shader, kernel, CpuId, _cpuBuffer);
            cmd.SetComputeBufferParam(shader, kernel, SlotsId, _slots);
            cmd.SetComputeBufferParam(shader, kernel, MasksId, Masks);
            cmd.SetComputeBufferParam(shader, kernel, FreeId, FreePages);
            cmd.SetComputeBufferParam(shader, kernel, CountersId, Counters);
            cmd.DispatchCompute(shader, kernel, SlotGroups, 1, 1);

            kernel = _kernels.Offsets;
            cmd.SetComputeBufferParam(shader, kernel, CountersId, Counters);
            cmd.SetComputeBufferParam(shader, kernel, ArgsId, Arguments);
            cmd.DispatchCompute(shader, kernel, 1, 1, 1);

            kernel = _kernels.Lists;
            cmd.SetComputeBufferParam(shader, kernel, SlotsId, _slots);
            cmd.SetComputeBufferParam(shader, kernel, CountersId, Counters);
            cmd.SetComputeBufferParam(shader, kernel, FillsId, Fills);
            cmd.SetComputeBufferParam(shader, kernel, FillRegionsId, FillRegions);
            cmd.SetComputeBufferParam(shader, kernel, PageRectsId, PageRects);
            cmd.SetComputeBufferParam(shader, kernel, ListId, List);
            cmd.DispatchCompute(shader, kernel, SlotGroups, 1, 1);

            kernel = _kernels.Tables;
            cmd.SetComputeBufferParam(shader, kernel, SlotsId, _slots);
            cmd.SetComputeBufferParam(shader, kernel, MasksId, Masks);
            cmd.SetComputeBufferParam(shader, kernel, EntriesId, entries);
            cmd.SetComputeBufferParam(shader, kernel, StaticLookupId, StaticLookup);
            cmd.SetComputeBufferParam(shader, kernel, DynamicLookupId, DynamicLookup);
            cmd.SetComputeBufferParam(shader, kernel, CountersId, Counters);
            cmd.SetComputeBufferParam(shader, kernel, FeedbackId, _feedbackBuffer);
            cmd.DispatchCompute(shader, kernel, SlotGroups, 1, 1);
        }

        /// <summary>Byte offset of the arguments of a level's fill copies (8 x 8 texel groups, one layer per page).</summary>
        public static uint FillArguments(int level) => (uint)(level * 3 * sizeof(uint));

        /// <summary>Byte offset of the arguments of the merges of two levels and the levels between them.</summary>
        public static uint MergeArguments(int firstLevel, int lastLevel)
        {
            return (uint)((ArgsMerge + (firstLevel * LevelCount + lastLevel) * 3) * sizeof(uint));
        }

        /// <summary>Byte offset of the arguments of the aprons of all listed pages.</summary>
        public static uint ApronArguments => ArgsApron * sizeof(uint);

        /// <summary>Reads the frame's feedback back, after the merges, in some frames. merged: the merge counters of the frame.</summary>
        public void RecordFeedback(CommandBuffer cmd, GraphicsBuffer merged)
        {
            // A frame with refills always reads back: its counters hold the refilled pages.
            int interval = _moving ? MovingFeedbackInterval : StillFeedbackInterval;
            if (!_refillsRecorded && _feedbackFrame >= 0 && _frame - _requestedFrame < interval)
                return;

            _refillsRecorded = false;
            _requestedFrame = _frame;
            using var scope = new ProfilingScope(cmd, FeedbackSampler);
            ComputeShader shader = _kernels.Shader;
            int kernel = _kernels.Feedback;
            cmd.SetComputeBufferParam(shader, kernel, CountersId, Counters);
            cmd.SetComputeBufferParam(shader, kernel, MergedId, merged);
            cmd.SetComputeBufferParam(shader, kernel, FeedbackId, _feedbackBuffer);
            cmd.DispatchCompute(shader, kernel, (CounterWords + GroupSize - 1) / GroupSize, 1, 1);
            _pendingFeedback.Enqueue(_frame);
            cmd.RequestAsyncReadback(_feedbackBuffer, _onFeedback);
        }

        // The readbacks complete in the order of their requests.
        private void OnFeedback(AsyncGPUReadbackRequest request)
        {
            if (_pendingFeedback.Count == 0)
                return;

            int frame = _pendingFeedback.Dequeue();
            if (request.hasError || frame <= _feedbackFrame)
                return;

            request.GetData<uint>().CopyTo(_feedback);
            _feedbackFrame = frame;
            DeniedPages = (int)_feedback[FeedbackCounters + CountDenied];
            LatePages = (int)_feedback[FeedbackCounters + CountLate];
            FillPages = (int)_feedback[FeedbackCounters + CountFills];
            ListedPages = (int)_feedback[FeedbackCounters + CountListed];
            WantedPages = (int)_feedback[FeedbackCounters + CountWanted];
            int refilled = (int)_feedback[FeedbackCounters + CountRefilled];
            if (refilled > 0)
            {
                LastRefilledPages = refilled;
                RefilledPages += refilled;
            }
            ResidentPages = (int)(_feedback[FeedbackCounters + CountResident] + _feedback[FeedbackCounters + CountNew]);
            DynamicPages = 0;
            for (int level = 0; level < LevelCount; level++)
                DynamicPages += (int)_feedback[FeedbackMerge + 1 + level];
            FallbackPages = (int)_feedback[FeedbackMerge + 1 + LevelCount];
            DroppedPages = (int)_feedback[FeedbackMerge + 2 + LevelCount];
        }
        #endregion

        private static GraphicsBuffer Create(string name, int count, int stride)
        {
            return new GraphicsBuffer(GraphicsBuffer.Target.Structured, Mathf.Max(count, 1), stride)
            {
                name = "Looga Shadow GPU Pages " + name
            };
        }

        private static uint[] CreateAllWords()
        {
            var words = new uint[TableSize];
            Array.Fill(words, uint.MaxValue);
            return words;
        }
    }
}
