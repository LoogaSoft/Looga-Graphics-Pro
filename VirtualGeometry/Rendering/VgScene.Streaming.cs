using System;
using System.Collections.Generic;
using System.Threading.Tasks;
using Unity.Collections;
using Unity.Profiling;
using UnityEngine;
using UnityEngine.Rendering;

namespace LoogaSoft.VirtualGeometry
{
    /// <summary>The statistics of virtual geometry streaming (<see cref="VgScene.StreamGeometry"/>).</summary>
    public readonly struct VgStreamingStatistics
    {
        public VgStreamingStatistics(int slots, int residentSlots, int usedSlots, int streamedMeshes, int residentMeshes,
            int installs, int evictions, int refusals, int requests, int requestedGroups, bool poolFull,
            double milliseconds, long uploadBytes, long totalInstalls, long totalEvictions, int requestOverflows)
        {
            Slots = slots;
            ResidentSlots = residentSlots;
            UsedSlots = usedSlots;
            StreamedMeshes = streamedMeshes;
            ResidentMeshes = residentMeshes;
            Installs = installs;
            Evictions = evictions;
            Refusals = refusals;
            Requests = requests;
            RequestedGroups = requestedGroups;
            PoolFull = poolFull;
            Milliseconds = milliseconds;
            UploadBytes = uploadBytes;
            TotalInstalls = totalInstalls;
            TotalEvictions = totalEvictions;
            RequestOverflows = requestOverflows;
        }

        /// <summary>The page slots of the streaming pool (<see cref="VgScene.StreamingPoolBytes"/> / 128 KB).</summary>
        public int Slots { get; }

        /// <summary>The slots that hold a page.</summary>
        public int ResidentSlots { get; }

        /// <summary>The slots that the views of the newest read-back frame drew from (the demand of one frame).</summary>
        public int UsedSlots { get; }

        /// <summary>The meshes that stream.</summary>
        public int StreamedMeshes { get; }

        /// <summary>The meshes that stay resident with streaming on (assemblies, parts, meshes without streaming pages).</summary>
        public int ResidentMeshes { get; }

        /// <summary>The pages that the last step installed.</summary>
        public int Installs { get; }

        /// <summary>The pages that the last step evicted.</summary>
        public int Evictions { get; }

        /// <summary>The evictions that the last step refused (a resident child group needs the page).</summary>
        public int Refusals { get; }

        /// <summary>The requests of the newest read-back frame (not clamped to the request capacity).</summary>
        public int Requests { get; }

        /// <summary>The distinct requested groups that the last step saw.</summary>
        public int RequestedGroups { get; }

        /// <summary>True when the last step found no free slot and no page that could leave.</summary>
        public bool PoolFull { get; }

        /// <summary>The CPU time of the last step in milliseconds (installs, evictions, uploads, row writes).</summary>
        public double Milliseconds { get; }

        /// <summary>The page and row bytes that the last step uploaded.</summary>
        public long UploadBytes { get; }

        /// <summary>All installs since streaming started.</summary>
        public long TotalInstalls { get; }

        /// <summary>All evictions since streaming started.</summary>
        public long TotalEvictions { get; }

        /// <summary>The read-back frames with more requests than the request capacity.</summary>
        public int RequestOverflows { get; }
    }

    // Geometry streaming (stage S3, as Unreal Nanite streaming): the pages of each streamed mesh live in a fixed range of
    // pool slots, installed on demand of the cut and evicted by least recent use (VgPageStreamer). The cluster records,
    // the attribute ranges, the hierarchy, the cluster states and the root pages stay resident.
    public sealed partial class VgScene : VgPageStreamer.ISink
    {
        /// <summary>
        /// The most requests of one frame (16 bytes each) that the feedback holds (Unreal
        /// r.Nanite.Streaming.GPURequestsBufferMinSize, 64 K).
        /// </summary>
        internal const int StreamRequestCapacity = 65536;

        // The feedback words before the used slot bits: the request count and three zero words.
        private const int FeedbackHeaderWords = 4;

        // The main-thread cost of streaming (the player benchmark records them).
        private static readonly ProfilerMarker StreamStepMarker = new(ProfilerCategory.Render, "Looga VG.StreamStep");
        private static readonly ProfilerMarker StreamFeedbackMarker = new(ProfilerCategory.Render, "Looga VG.StreamFeedback");

        private static readonly int StreamFeedbackId = Shader.PropertyToID("_VgStreamFeedback");
        private static readonly int StreamUsedWordsId = Shader.PropertyToID("_VgStreamUsedWords");
        private static readonly int StreamRequestCapacityId = Shader.PropertyToID("_VgStreamRequestCapacity");
        private static readonly int StreamStampStartId = Shader.PropertyToID("_VgStreamStampStart");
        private static readonly int StreamStepId = Shader.PropertyToID("_VgStreamStep");
        private static readonly int ScatterUploadsId = Shader.PropertyToID("_VgScatterUploads");
        private static readonly int ScatterCountId = Shader.PropertyToID("_VgScatterCount");
        private static readonly int ScatterTargetRowsId = Shader.PropertyToID("_VgScatterTargetRows");
        private static readonly int ScatterTargetId = Shader.PropertyToID("_VgScatterTarget");

        private VgPageStreamer _streamer;
        // The ranges of the request stamps (one word for each cluster of the streamed meshes). The stamps are in the
        // feedback buffer after its feedback words (LoogaVgCull.compute _VgStreamStampStart).
        private readonly VgRangeAllocator _stampAllocator = new(0);
        private GraphicsBuffer _streamFeedback;
        private int _feedbackWords;
        private GraphicsBuffer _noStreamFeedback;
        private GraphicsBuffer _scatterUploads;
        private uint[] _scatterWords = Array.Empty<uint>();
        private int _scatterCount;
        private uint[] _feedbackClear = Array.Empty<uint>();
        private int _streamUsedWords;
        private int _streamStep;
        private int _streamFrame = int.MinValue;
        private double _streamTime;
        // The render context count (BeginStreamingFrame): each context render allows one streaming step.
        private int _contextFrame;
        private int _streamContextFrame = -1;
        private long _streamUploadBytes;
        private double _streamMilliseconds;
        private int _streamRequests;
        private int _streamRequestOverflows;
        private int _streamResidentMeshes;
        private readonly List<MeshEntry> _layoutEntries = new();
        private readonly uint[] _pageWords = new uint[VgPageLayout.PageWords];
        // The asynchronous reads of paged player data (VgPagedPayload), made for the first page read: the slot and the
        // load id of the read of each staging slot.
        private VgPageReader _pageReader;
        private (int Slot, int LoadId)[] _readTargets;
        private readonly List<(int Slot, VgPageReader.Result Result)> _finishedReads = new();
        private int _streamLoaded;
        private int _streamLoadFailures;
        private bool _loadFailureLogged;
        // The time of each recent step (index step % length), for the protection window of StreamingProtectSeconds.
        private readonly double[] _stepTimes = new double[4096];
        private readonly Queue<int> _feedbackSteps = new();
        private Action<AsyncGPUReadbackRequest> _onFeedback;

        /// <summary>
        /// True (the default): the meshes of the application scene (<see cref="Default"/>) stream their pages, as Unreal
        /// Nanite. Only the pages that the camera and shadow cuts need are resident, in <see cref="StreamingPoolBytes"/>
        /// of pool slots. A missing page draws its coarser level in its place. False: every page is resident (stage S2).
        /// Applies to the meshes that upload after a change. Assemblies and their parts stay resident.
        /// </summary>
        public static bool StreamGeometry { get; set; } = true;

        /// <summary>
        /// True: the meshes of this scene stream also when it is not <see cref="Default"/> (scenes of tests and tools
        /// keep every page resident unless they set it). Applies to the meshes that upload after a change.
        /// </summary>
        public bool StreamsGeometry { get; set; }

        /// <summary>
        /// The size of the page slot range of the streamed meshes, in bytes (Unreal r.Nanite.Streaming.StreamingPoolSize,
        /// 512 MB). Read when the first streamed mesh uploads. The resident data and the root pages are not included.
        /// </summary>
        public long StreamingPoolBytes { get; set; } = 512L << 20;

        /// <summary>
        /// A page that a view drew from in the last this many seconds never leaves (default 2). Every render context (each
        /// Scene view, Game view and camera) runs its own step, so the protection follows time, not a step count.
        /// </summary>
        public double StreamingProtectSeconds { get; set; } = 2.0;

        /// <summary>The most page installs of one frame (Unreal r.Nanite.Streaming.MaxPageInstallsPerFrame, 128 = 16 MB).</summary>
        public int MaxPageInstallsPerFrame { get; set; } = 128;

        /// <summary>
        /// Raised on the main thread after a streaming step installed pages. A Scene view draws only on demand, so the
        /// editor redraws its views at this event.
        /// </summary>
        public static event Action GeometryStreamed;

        /// <summary>The streaming statistics (zero while no mesh streams).</summary>
        public VgStreamingStatistics StreamingStatistics => _streamer == null ?
            new VgStreamingStatistics(0, 0, 0, 0, _streamResidentMeshes, 0, 0, 0, 0, 0, false, 0.0, 0, 0, 0, 0) :
            new VgStreamingStatistics(_streamer.SlotCount, _streamer.ResidentSlots, _streamer.LastUsedSlots,
                _streamer.MeshCount, _streamResidentMeshes, _streamer.LastInstalls + _streamLoaded, _streamer.LastEvictions,
                _streamer.LastRefusals, _streamRequests, _streamer.LastRequestedGroups, _streamer.LastPoolFull,
                _streamMilliseconds, _streamUploadBytes, _streamer.TotalInstalls, _streamer.TotalEvictions,
                _streamRequestOverflows);

        /// <summary>
        /// The slots that the newest read-back frame needs: its used slots and the parent pages under them (the working set
        /// of one frame, for the pool size). 0 while no mesh streams. Costs O(resident pages): for diagnostics.
        /// </summary>
        public int StreamingNeededSlots => _streamer?.NeededSlots() ?? 0;

        /// <summary>The pages of paged player data that load from their page file now.</summary>
        public int StreamingLoadingPages => _streamer?.LoadingPages ?? 0;

        /// <summary>The page loads from page files that failed since the streaming started.</summary>
        public int StreamingFailedLoads => _streamLoadFailures;

        /// <summary>The streamer, or null while no mesh streams. For tests.</summary>
        internal VgPageStreamer Streamer => _streamer;

        /// <summary>The streaming steps so far.</summary>
        internal int StreamStepCount => _streamStep;

        /// <summary>The streaming feedback of the cut (null while no mesh streams). For tests.</summary>
        internal GraphicsBuffer StreamFeedback => _streamFeedback;

        /// <summary>The streaming state of a resident mesh, or null when it does not stream. For tests.</summary>
        internal VgPageStreamer.Mesh GetStreamedMesh(VgMeshData data)
        {
            return data != null && _meshesByHash.TryGetValue(data.SourceHash, out MeshEntry entry) ? entry.Streamed : null;
        }

        /// <summary>
        /// Installs every page of every streamed mesh when the slots hold them (all resident through the streaming path).
        /// For tests and comparisons. False when the slots are too few.
        /// </summary>
        internal bool InstallAllPages()
        {
            if (_streamer == null || _meshData == null) return true;

            _scatterCount = 0;
            _streamUploadBytes = 0;
            bool complete = _streamer.InstallAll(++_streamStep, this);
            while (_streamer.LoadingPages > 0)
            {
                _pageReader.WaitAll();
                FinishReads(_streamStep);
            }
            _streamer.Flush(this);
            FlushRowWrites();
            return complete;
        }

        /// <summary>
        /// Binds the streaming feedback to a cut kernel (LoogaVgCull.compute SelectCluster). Without streamed meshes a
        /// placeholder is bound, and the cut writes no feedback.
        /// </summary>
        internal void BindStreaming(CommandBuffer cmd, ComputeShader shader, int kernel)
        {
            bool streaming = _streamer != null && _streamFeedback != null;
            _noStreamFeedback ??= new GraphicsBuffer(GraphicsBuffer.Target.Raw, FeedbackHeaderWords, 4)
            {
                name = "Looga VG No Stream Feedback"
            };
            cmd.SetComputeBufferParam(shader, kernel, StreamFeedbackId, streaming ? _streamFeedback : _noStreamFeedback);
            cmd.SetComputeIntParam(shader, StreamStampStartId, streaming ? _feedbackWords : 0);
            cmd.SetComputeIntParam(shader, StreamUsedWordsId, streaming ? _streamUsedWords : 0);
            cmd.SetComputeIntParam(shader, StreamRequestCapacityId, streaming ? StreamRequestCapacity : 0);
            cmd.SetComputeIntParam(shader, StreamStepId, _streamStep);
        }

        /// <summary>
        /// Starts a rendered frame of the views (a render context): the next flush runs one streaming step, as Unreal
        /// streams once per frame. Other flushes of the same frame do not step again.
        /// </summary>
        internal void BeginStreamingFrame()
        {
            _contextFrame++;
        }

        #region Streamed Upload
        // True when a new mesh streams: the setting is on, the mesh is not an assembly or a part, and its layout can
        // stream (VgPageStreamer.CanStream). Decided once, before the first upload. Paged player data that does not
        // stream reads its pages from the page file first (VgPagedPayload.CompleteFromFile).
        private bool DecideStreaming(MeshEntry entry)
        {
            if (!MayStream(entry))
            {
                CompletePagedData(entry);
                return false;
            }
            entry.Layout ??= entry.Data.Paged?.Layout ?? VgPageLayout.Build(entry.Data);
            bool stream = VgPageStreamer.CanStream(entry.Data, entry.Layout);
            if (stream) entry.ResidentPages = VgPageStreamer.ResidentPages(entry.Layout);
            if (!stream)
            {
                entry.StreamRefused = true;
                _streamResidentMeshes++;
                CompletePagedData(entry);
            }
            return stream;
        }

        private bool MayStream(MeshEntry entry)
        {
            bool streams = StreamsGeometry || ReferenceEquals(this, s_Default) && StreamGeometry;
            return streams && PagedMeshData && _scatterRowsKernel >= 0 && entry.Parts == null && !entry.IsPart &&
                entry.Data != null && entry.Data.Clusters.Length > 0;
        }

        // Builds the page layouts that the decisions need. A load adds many meshes in one flush, so they build in
        // parallel. A layout reads only its own mesh data.
        private void BuildPendingLayouts()
        {
            _layoutEntries.Clear();
            foreach (MeshEntry entry in _pendingMeshes)
            {
                if (!entry.Failed && entry.Stream == null && entry.Layout == null && MayStream(entry) && entry.Data.Paged == null)
                {
                    _layoutEntries.Add(entry);
                }
            }
            if (_layoutEntries.Count > 1)
            {
                Parallel.ForEach(_layoutEntries, entry =>
                {
                    try
                    {
                        entry.Layout = VgPageLayout.Build(entry.Data);
                    }
                    catch (Exception)
                    {
                        // The decision of this mesh builds the layout again and reports the error (PendingUploadWordsOrFail).
                    }
                });
            }
            _layoutEntries.Clear();
        }

        // Gives paged player data its payload streams for an upload with all pages resident (a blocking read of its page
        // file, at the first upload only), and the words of that upload.
        private static void CompletePagedData(MeshEntry entry)
        {
            if (entry.Data?.Paged == null) return;

            VgPagedPayload.CompleteFromFile(entry.Data);
            entry.Layout = null;
            entry.Words = MeshWordsOf(entry.Data, entry.Hierarchy);
        }

        // The words that a streamed mesh allocates at its upload: the resident range and its resident pages.
        private static int StreamedUploadWords(MeshEntry entry)
        {
            VgMeshData data = entry.Data;
            VgPageLayout layout = entry.Layout;
            int words = ClusterAligned(data.Clusters.Length * ClusterWords + RowAligned(data.AttributeRanges.Length) +
                (entry.Hierarchy != null ? RowAligned(HierarchyWordCount(entry.Hierarchy)) : 0) +
                RowAligned(data.Clusters.Length));
            for (int page = 0; page < layout.Pages.Length; page++)
            {
                if (entry.ResidentPages[page]) words += ClusterAligned(layout.Pages[page].Words);
            }
            return words;
        }

        // The pool words of the page slots, allocated with the first streamed mesh.
        private long StreamingSlotWords()
        {
            long slots = Math.Max(1L, StreamingPoolBytes / (VgPageLayout.PageWords * 4L));
            return slots * VgPageLayout.PageWords;
        }

        // Places a streamed mesh: the cluster records, the attribute ranges, the hierarchy and the cluster states in one
        // resident range, each resident page (VgPageStreamer.ResidentPages) in its own range. The other pages wait for
        // requests (VgPageStreamer). Mesh table word 31 holds the first state word + 1.
        private void UploadStreamedMesh(MeshEntry entry)
        {
            EnsureStreamer();
            VgMeshData data = entry.Data;
            VgPageLayout layout = entry.Layout;
            int clusterWords = data.Clusters.Length * ClusterWords;
            int rangeWords = RowAligned(data.AttributeRanges.Length);
            int hierarchyWords = entry.Hierarchy != null ? RowAligned(HierarchyWordCount(entry.Hierarchy)) : 0;
            entry.ResidentWords = ClusterAligned(clusterWords + rangeWords + hierarchyWords +
                RowAligned(data.Clusters.Length));
            // PageOffsets and PageWords list the resident pages only (FreeMeshWords frees them); pageOffsets maps a page.
            bool[] resident = entry.ResidentPages;
            int residentPages = Array.FindAll(resident, page => page).Length;
            entry.PageOffsets = new int[residentPages];
            entry.PageWords = new int[residentPages];
            entry.Offset = AllocateMeshWords(entry.ResidentWords);
            var pageOffsets = new int[layout.Pages.Length];
            int placed = 0;
            for (int page = 0; page < layout.Pages.Length; page++)
            {
                if (!resident[page]) continue;

                int words = ClusterAligned(layout.Pages[page].Words);
                pageOffsets[page] = AllocateMeshWords(words);
                entry.PageOffsets[placed] = pageOffsets[page];
                entry.PageWords[placed] = words;
                placed++;
            }

            int cursor = entry.Offset + clusterWords;
            int rangeBase = WriteStream(data.AttributeRanges, ref cursor);
            int hierarchyBase = entry.Hierarchy != null ? cursor : 0;
            int stateStart = cursor + hierarchyWords;
            VgPageStreamer.Mesh mesh = _streamer.Add(data, layout, resident, entry.Hierarchy, entry.Offset, stateStart,
                hierarchyBase);
            entry.StampOffset = AllocateStamps(data.Clusters.Length);
            entry.Streamed = mesh;
            // Paged player data reads its streaming pages from its page file.
            if (data.Paged != null)
            {
                mesh.FilePath = data.Paged.FilePath;
                mesh.FileOffsets = data.Paged.PageFileOffsets(layout);
            }
            if (entry.Hierarchy != null)
            {
                uint[] hierarchy = HierarchyWords(entry.Hierarchy);
                VgPageStreamer.ApplyLeafSigns(mesh, hierarchy, hierarchyBase);
                WriteStream(hierarchy, ref cursor);
            }
            WriteStream(mesh.States, ref cursor);
            for (int page = 0; page < layout.Pages.Length; page++)
            {
                if (!resident[page]) continue;

                int pageCursor = pageOffsets[page];
                WriteStream(layout.WritePage(data, page), ref pageCursor);
            }
            using VgWords records = GpuClusterWords(data, 0, 0, 0, 0);
            for (int index = 0; index < data.Clusters.Length; index++)
            {
                int record = index * ClusterWords;
                int page = layout.ClusterPages[index];
                VgCluster cluster = data.Clusters[index];
                // The starts of a cluster on a streaming page are written when its page installs.
                bool root = resident[page];
                int pageWord = root ? pageOffsets[page] : 0;
                if (!cluster.IsBrick)
                {
                    records[record + PositionStartWord] = root ? (uint)(pageWord + layout.PositionOffsets[index]) : 0u;
                }
                records[record + AttributeStartWord] = root ? (uint)(pageWord + layout.AttributeOffsets[index]) : 0u;
                records[record + TriangleStartWord] = root ? (uint)(pageWord + layout.TriangleOffsets[index]) : 0u;
            }
            _meshData.SetData(records.AsNativeArray(), 0, entry.Offset, clusterWords);
            entry.ResidentPages = null;
            WriteMeshTable(entry, data, entry.Offset, 0, 0, rangeBase, 0, hierarchyBase, (uint)mesh.Key,
                (uint)entry.StampOffset + 1u);
        }

        // The streamer, the page slots and the feedback buffer, made for the first streamed mesh.
        private void EnsureStreamer()
        {
            if (_streamer != null) return;

            long words = StreamingSlotWords();
            int slots = (int)(words / VgPageLayout.PageWords);
            int slotBase = AllocateMeshWords((int)words);
            _streamer = new VgPageStreamer(slots, slotBase);
            _streamUsedWords = (slots + 31) / 32;
            _feedbackWords = FeedbackHeaderWords + _streamUsedWords + StreamRequestCapacity * 4;
            _feedbackClear = new uint[FeedbackHeaderWords + _streamUsedWords];
            EnsureFeedbackBuffer();
            _onFeedback ??= OnFeedback;
        }

        // The feedback buffer: the feedback words, then the request stamps of the stamp ranges. A larger buffer starts at
        // zero: an old stamp only stops a request in the frame of its step, and a readback of the old buffer fails.
        private void EnsureFeedbackBuffer()
        {
            int words = _feedbackWords + _stampAllocator.Capacity;
            if (_streamFeedback != null && _streamFeedback.count >= words) return;

            _streamFeedback?.Release();
            _streamFeedback = new GraphicsBuffer(GraphicsBuffer.Target.Raw, words, 4)
            {
                name = "Looga VG Stream Feedback"
            };
            _streamFeedback.SetData(new uint[words]);
        }

        // Request stamps for the clusters of a streamed mesh. A larger stamp buffer starts at zero: an old stamp only
        // stops a request in the frame of its step.
        private int AllocateStamps(int clusters)
        {
            int count = Math.Max(1, clusters);
            if (!_stampAllocator.TryAllocate(count, out int offset))
            {
                int capacity = Math.Max(Math.Max(1 << 16, _stampAllocator.Capacity * 2), _stampAllocator.Capacity + count);
                _stampAllocator.Grow(capacity);
                _stampAllocator.TryAllocate(count, out offset);
            }
            EnsureFeedbackBuffer();
            return offset;
        }

        // Frees the page slots and the feedback when the last streamed mesh leaves.
        private void ReleaseStreamed(MeshEntry entry)
        {
            // A disposed scene has no streamer: content that unloads after the dispose (at a player quit) frees nothing.
            if (_streamer == null)
            {
                entry.Streamed = null;
                return;
            }
            _streamer.Remove(entry.Streamed);
            _stampAllocator.Free(entry.StampOffset, Math.Max(1, entry.Streamed.States.Length));
            entry.Streamed = null;
            if (_streamer.MeshCount > 0) return;

            _meshAllocator.Free(_streamer.SlotBase, _streamer.SlotCount * VgPageLayout.PageWords);
            _streamer = null;
            // A read in flight belongs to the old slots: a new streamer must not get its words.
            _pageReader?.Dispose();
            _pageReader = null;
            _readTargets = null;
            _streamFeedback?.Release();
            _streamFeedback = null;
            _feedbackSteps.Clear();
        }
        #endregion

        #region Streaming Step
        // Once per frame (the frame of the upload budget): reads back the feedback of the views since the last step and
        // clears it, then installs and evicts pages from the requests read so far (VgPageStreamer.Update).
        private void StreamStep()
        {
            using (StreamStepMarker.Auto())
            {
                StepStreaming();
            }
        }

        private void StepStreaming()
        {
            if (_streamer == null || _meshData == null) return;

            int frame = UploadFrame();
            double now = Time.realtimeSinceStartupAsDouble;
            if (frame == _streamFrame && _contextFrame == _streamContextFrame && now - _streamTime < UploadBudgetSeconds)
            {
                return;
            }

            _streamFrame = frame;
            _streamTime = now;
            _streamContextFrame = _contextFrame;
            long start = System.Diagnostics.Stopwatch.GetTimestamp();
            _streamStep++;
            _commands.Clear();
            _feedbackSteps.Enqueue(_streamStep);
            // The feedback words only (the stamps stay on the GPU).
            _commands.RequestAsyncReadback(_streamFeedback, _feedbackWords * 4, 0, _onFeedback);
            _commands.SetBufferData(_streamFeedback, _feedbackClear, 0, 0, _feedbackClear.Length);
            Graphics.ExecuteCommandBuffer(_commands);

            _scatterCount = 0;
            _streamUploadBytes = 0;
            _stepTimes[_streamStep % _stepTimes.Length] = now;
            _streamLoaded = FinishReads(_streamStep);
            _streamer.ProtectedFromStep = ProtectedFromStep(now);
            // A page read needs a free staging slot: the cap follows the free slots (the reads of a step finish in later
            // steps).
            int maxInstalls = Math.Max(1, MaxPageInstallsPerFrame);
            if (_pageReader != null) maxInstalls = Math.Min(maxInstalls, _pageReader.FreeSlots);
            if (maxInstalls > 0) _streamer.Update(_streamStep, maxInstalls, this);
            else _streamer.Flush(this);
            FlushRowWrites();
            _streamMilliseconds = (System.Diagnostics.Stopwatch.GetTimestamp() - start) * 1000.0 /
                System.Diagnostics.Stopwatch.Frequency;
            // A view draws only on demand in the editor: it redraws while requests wait (readbacks are a few frames late,
            // so a step without installs can still have demand), and stops when the demand is met or the pool is full.
            if (_streamer.LastInstalls + _streamLoaded > 0 || _streamer.LoadingPages > 0 ||
                _streamRequests > 0 && !_streamer.LastPoolFull)
            {
                GeometryStreamed?.Invoke();
            }
        }

        // The oldest step of the protection window: the first recent step at most StreamingProtectSeconds old.
        private int ProtectedFromStep(double now)
        {
            int step = _streamStep;
            int oldest = Math.Max(1, _streamStep - _stepTimes.Length + 1);
            while (step > oldest && now - _stepTimes[(step - 1) % _stepTimes.Length] <= StreamingProtectSeconds)
            {
                step--;
            }
            return step;
        }

        // The feedback of the frames before a step: the used slots and the requests. Readbacks complete in order.
        private void OnFeedback(AsyncGPUReadbackRequest request)
        {
            using (StreamFeedbackMarker.Auto())
            {
                ReadFeedback(request);
            }
        }

        private void ReadFeedback(AsyncGPUReadbackRequest request)
        {
            int step = _feedbackSteps.Count > 0 ? _feedbackSteps.Dequeue() : 0;
            if (_disposed || _streamer == null || request.hasError) return;

            NativeArray<uint> words = request.GetData<uint>();
            int requestStart = FeedbackHeaderWords + _streamUsedWords;
            if (words.Length != requestStart + StreamRequestCapacity * 4) return;

            _streamer.BeginReadback(step);
            for (int word = 0; word < _streamUsedWords; word++)
            {
                uint bits = words[FeedbackHeaderWords + word];
                while (bits != 0u)
                {
                    int bit = TrailingZeros(bits);
                    bits &= bits - 1u;
                    _streamer.MarkUsed(word * 32 + bit, step);
                }
            }
            int count = (int)Math.Min(words[0], (uint)int.MaxValue);
            _streamRequests = count;
            if (count > StreamRequestCapacity) _streamRequestOverflows++;
            VgPageStreamer.Mesh last = null;
            for (int index = 0; index < Math.Min(count, StreamRequestCapacity); index++)
            {
                int word = requestStart + index * 4;
                int key = (int)words[word];
                if (last == null || last.Key != key)
                {
                    if (!_streamer.TryGetMesh(key, out last)) continue;
                }
                _streamer.Request(last, (int)words[word + 1], BitsFloat(words[word + 2]), (int)words[word + 3]);
            }
        }

        private static int TrailingZeros(uint value)
        {
            int count = 0;
            while ((value & 1u) == 0u)
            {
                value >>= 1;
                count++;
            }
            return count;
        }

        // A page of paged player data that is not resident reads from its page file (asynchronously; when no staging
        // slot is free, at once); other pages come from the CPU data.
        bool VgPageStreamer.ISink.BeginPage(int slot, int loadId, VgPageStreamer.Mesh mesh, int page)
        {
            int words = mesh.Layout.Pages[page].Words;
            long offset = mesh.FileOffsets != null ? mesh.FileOffsets[page] : -1;
            if (offset < 0)
            {
                mesh.Layout.WritePage(mesh.Data, page, _pageWords);
            }
            else
            {
                _pageReader ??= new VgPageReader(Math.Max(1, MaxPageInstallsPerFrame));
                _readTargets ??= new (int, int)[_pageReader.SlotCount];
                if (_pageReader.TryRead(mesh.FilePath, offset, words, out int staging))
                {
                    _readTargets[staging] = (slot, loadId);
                    return false;
                }
                // The blocking path of InstallAllPages: more pages than staging slots.
                using var stream = new System.IO.FileStream(mesh.FilePath, System.IO.FileMode.Open,
                    System.IO.FileAccess.Read, System.IO.FileShare.Read);
                VgPageFile.ReadPage(stream, offset, _pageWords, words);
            }
            int rows = RowAligned(words);
            Array.Clear(_pageWords, words, rows - words);
            _meshData.SetData(_pageWords, 0, _streamer.SlotWord(slot), rows);
            _streamUploadBytes += rows * 4L;
            return true;
        }

        void VgPageStreamer.ISink.PageBroken(VgPageStreamer.Mesh mesh, Exception exception)
        {
            MeshEntry entry = _meshSlots.Find(item => item != null && item.Streamed == mesh);
            Debug.LogError("Looga virtual geometry: a page of a mesh cannot install, so the mesh keeps its coarser levels. " +
                $"All other meshes draw. {(entry != null ? DescribeUse(entry) : string.Empty)}\n{exception}");
        }

        // Installs the pages whose reads finished (their words go into their slots; a slot that no longer waits for the
        // read is skipped) and frees their staging slots. Returns the installed pages.
        private int FinishReads(int step)
        {
            if (_pageReader == null || _pageReader.Reading == 0) return 0;

            _finishedReads.Clear();
            _pageReader.Poll(_finishedReads);
            int installed = 0;
            foreach ((int staging, VgPageReader.Result result) in _finishedReads)
            {
                (int slot, int loadId) = _readTargets[staging];
                if (_streamer.IsLoading(slot, loadId))
                {
                    if (result == VgPageReader.Result.Done)
                    {
                        WriteLoadedPage(staging, slot);
                        _streamer.PageLoaded(slot, loadId, step, this);
                        installed++;
                    }
                    else
                    {
                        _streamer.PageFailed(slot, loadId);
                        _streamLoadFailures++;
                        if (!_loadFailureLogged)
                        {
                            _loadFailureLogged = true;
                            Debug.LogError("Looga virtual geometry: a page read from a page file failed. The meshes draw " +
                                "a coarser level and read the page again.");
                        }
                    }
                }
                _pageReader.Release(staging);
            }
            return installed;
        }

        // The words of a finished read into its pool slot, padded with zero words to whole rows.
        private void WriteLoadedPage(int staging, int slot)
        {
            VgPageStreamer.Mesh mesh = _streamer.SlotMesh(slot);
            int words = mesh.Layout.Pages[_streamer.SlotPage(slot)].Words;
            int rows = RowAligned(words);
            NativeArray<uint> page = _pageReader.Words(staging, rows);
            for (int word = words; word < rows; word++) page[word] = 0u;
            _meshData.SetData(page, 0, _streamer.SlotWord(slot), rows);
            _streamUploadBytes += rows * 4L;
        }

        void VgPageStreamer.ISink.WriteRow(int row, uint x, uint y, uint z, uint w)
        {
            int word = _scatterCount * 8;
            if (_scatterWords.Length < word + 8)
            {
                Array.Resize(ref _scatterWords, Math.Max(word + 8, _scatterWords.Length * 2));
            }
            _scatterWords[word] = (uint)row;
            _scatterWords[word + 4] = x;
            _scatterWords[word + 5] = y;
            _scatterWords[word + 6] = z;
            _scatterWords[word + 7] = w;
            _scatterCount++;
        }

        // Writes the collected rows into the pool with VgScatterRows (after the page writes of the same step).
        private void FlushRowWrites()
        {
            int count = _scatterCount;
            _scatterCount = 0;
            if (count == 0) return;

            if (_scatterUploads == null || _scatterUploads.count < count * 2)
            {
                _scatterUploads?.Release();
                _scatterUploads = new GraphicsBuffer(GraphicsBuffer.Target.Structured,
                    Math.Max(count * 2, _scatterWords.Length / 4), RowWords * 4) { name = "Looga VG Stream Row Writes" };
            }
            _scatterUploads.SetData(_scatterWords, 0, 0, count * 8);
            _streamUploadBytes += count * 32L;

            _commands.Clear();
            _commands.SetComputeBufferParam(_shader, _scatterRowsKernel, ScatterUploadsId, _scatterUploads);
            _commands.SetComputeBufferParam(_shader, _scatterRowsKernel, ScatterTargetId, _meshData);
            _commands.SetComputeIntParam(_shader, ScatterTargetRowsId, _meshData.count);
            for (int start = 0; start < count; start += MaximumGroups * GroupSize)
            {
                int batch = Math.Min(count - start, MaximumGroups * GroupSize);
                // Each dispatch reads its writes from the start of the buffer: move the batch there first.
                if (start > 0)
                {
                    _commands.SetBufferData(_scatterUploads, _scatterWords, start * 8, 0, batch * 8);
                }
                _commands.SetComputeIntParam(_shader, ScatterCountId, batch);
                _commands.DispatchCompute(_shader, _scatterRowsKernel, (batch + GroupSize - 1) / GroupSize, 1, 1);
            }
            Graphics.ExecuteCommandBuffer(_commands);
        }

        private void ReleaseStreamingBuffers()
        {
            // The reads in flight write into the staging memory: the reader waits for them.
            _pageReader?.Dispose();
            _pageReader = null;
            _readTargets = null;
            _streamFeedback?.Release();
            _noStreamFeedback?.Release();
            _scatterUploads?.Release();
            _streamFeedback = null;
            _noStreamFeedback = null;
            _scatterUploads = null;
            _streamer = null;
        }
        #endregion
    }
}
