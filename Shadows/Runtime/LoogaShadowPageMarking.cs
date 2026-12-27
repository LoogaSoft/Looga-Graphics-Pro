using System;
using System.Collections.Generic;
using UnityEngine;
using UnityEngine.Rendering;
using UnityEngine.Rendering.RenderGraphModule;
using UnityEngine.Rendering.Universal;

namespace LoogaSoft.Shadows
{
    /// <summary>
    /// Experimental coverage check of the virtual shadow page marking. A resolve tap that reads an unmarked page
    /// returns a wrong value on purpose, so an image that does not change proves that the marks cover every tap.
    /// </summary>
    public enum LoogaShadowPageCheck
    {
        Off = 0,
        UnmarkedLit = 1,
        UnmarkedShadowed = 2,

        /// <summary>
        /// Control of the check itself: unmarked taps return shadowed, with the minimum marks (no sample reach) in
        /// place of the resolve marks. Pixels must change.
        /// </summary>
        MinimumMarksShadowed = 3,

        /// <summary>
        /// Resolves the frame from the clipmaps, then through the shadow pages (PagedResolve), and counts the pixels
        /// that differ.
        /// </summary>
        PagesVersusClipmaps = 4,

        /// <summary>
        /// Check of the receiver-driven allocation (PagedResolve): a tap on a page without a physical page returns
        /// shadowed instead of the next coarser level. Pixels must not change when the allocation covers every tap.
        /// </summary>
        UnallocatedShadowed = 5,

        /// <summary>
        /// Check of the page budget (PagedResolve): a tap whose fallback chain ends on a paged level without a physical
        /// page returns shadowed. Pixels must not change: under a small budget, receivers read coarser levels, never no
        /// page.
        /// </summary>
        Holes = 6
    }

    /// <summary>
    /// Experimental: the virtual shadow pages that one camera frame marked. Pages are 128 x 128 texels on a fixed
    /// light-space grid of each clipmap level. The statistics arrive one or more frames after the frame. The paged
    /// resolve allocates its pages from the newest statistics (receiver-driven allocation).
    /// </summary>
    public sealed class LoogaShadowPageStatistics
    {
        public const int PageTexels = 128;
        /// <summary>
        /// The pages on each axis of a level's table (LOOGA_PAGE_TABLE_SIZE), so a level has at most 64 x 128 = 8,192
        /// texels on each axis.
        /// </summary>
        public const int TableSize = 64;
        /// <summary>
        /// The most clipmap levels (capacity). The arrays of the statistics, the marks, the page table and the shader
        /// arrays (LOOGA_SHADOW_LEVEL_CAPACITY) have this length; a frame uses its clipmap count of them.
        /// </summary>
        public const int LevelCount = 10;

        // A page mask has one bit for each page of the table: rows of two words (LoogaShadowPageRows).
        internal const int LevelWords = TableSize * 2;
        internal const int MinimumMarksOffset = LevelCount * LevelWords;
        internal const int MarkWords = 2 * MinimumMarksOffset;
        // After the marks: changed pixels, pixels changed by more than 1/255, largest visibility change and largest
        // penumbra change (float bits) of the coverage check.
        internal const int CheckOffset = MarkWords;
        internal const int BufferWords = CheckOffset + 4;

        /// <summary>Name of the camera that marked the pages.</summary>
        public string CameraName { get; internal set; }

        /// <summary>Time.frameCount of the marked frame.</summary>
        public int Frame { get; internal set; }

        /// <summary>The clipmap levels of the frame.</summary>
        public int ClipmapCount { get; internal set; }

        /// <summary>Pages that the resolve can read, per level: the reach of every sample and level handoff.</summary>
        public int[] MarkedPages { get; } = new int[LevelCount];

        /// <summary>
        /// Pages under the receivers of each level without the sample reach: the smallest possible set. Marked only in
        /// frames with a page check (else 0), because the marking costs time in every frame.
        /// </summary>
        public int[] MinimumPages { get; } = new int[LevelCount];

        /// <summary>Pages that touch the level window (16 x 16 for a doubling level of 2,048 texels).</summary>
        public int[] WindowPages { get; } = new int[LevelCount];

        /// <summary>Global page coordinates of the first page of each level window.</summary>
        public Vector2Int[] WindowFirstPage { get; } = new Vector2Int[LevelCount];

        /// <summary>Global page coordinates of the last page of each level window.</summary>
        public Vector2Int[] WindowLastPage { get; } = new Vector2Int[LevelCount];

        /// <summary>The coverage check of the frame. Off: the check values below are 0.</summary>
        public LoogaShadowPageCheck Check { get; internal set; }

        /// <summary>Screen pixels whose shadow changed with the coverage check. 0 when the marks cover every tap.</summary>
        public int ChangedPixels { get; internal set; }

        /// <summary>Screen pixels whose shadow visibility changed by more than 1/255 with the coverage check.</summary>
        public int VisiblyChangedPixels { get; internal set; }

        /// <summary>The largest change of shadow visibility (0 to 1) with the coverage check.</summary>
        public float MaximumVisibilityChange { get; internal set; }

        /// <summary>The largest change of the filter penumbra (world units) with the coverage check.</summary>
        public float MaximumPenumbraChange { get; internal set; }

        internal uint[] Marks { get; } = new uint[BufferWords];

        // The camera's marked frame count at this frame (LoogaShadowPageMarking), and the level keys of the frame. The
        // page table maps marks of an earlier level key onto the current grid.
        internal int Sequence { get; set; }
        internal LoogaShadowPageTable.LevelKey[] LevelKeys { get; } = new LoogaShadowPageTable.LevelKey[LevelCount];

        public int TotalMarkedPages => Sum(MarkedPages);
        public int TotalMinimumPages => Sum(MinimumPages);

        /// <summary>True when the frame marked the page at global page coordinates on the level.</summary>
        public bool IsMarked(int level, Vector2Int globalPage, bool minimum = false)
        {
            if (level < 0 || level >= ClipmapCount)
                return false;

            int column = globalPage.x & (TableSize - 1);
            int word = (minimum ? MinimumMarksOffset : 0) + level * LevelWords + (globalPage.y & (TableSize - 1)) * 2 +
                (column >> 5);
            return (Marks[word] & (1u << (column & 31))) != 0u;
        }

        private static int Sum(int[] values)
        {
            int sum = 0;
            foreach (int value in values)
                sum += value;

            return sum;
        }
    }

    /// <summary>
    /// Marks the virtual shadow pages that the screen-space resolve of each camera reads (virtual shadow pages,
    /// phase 1a), and reads the marks of every frame back asynchronously. The paged resolve allocates its pages from
    /// them (one or more frames late); the statistics show them. The marking does not change the image, except for
    /// the optional coverage check of the resolve.
    /// </summary>
    internal sealed class LoogaShadowPageMarking : IDisposable
    {
        private const int MarkGroupSize = 8;
        // The marking kernel: 8 x 8 threads of 2 x 2 pixels each.
        private const int MarkGroupPixels = 16;
        private const int ClearGroupSize = 64;
        private const string PassName = "Looga Shadows Mark Pages";
        // Mark buffers per camera. A readback takes about 3 to 4 frames, so each frame finds a buffer without a pending
        // readback. A frame without one marks into the spare buffer and reads nothing back.
        private const int ReadbackSlots = 6;

        // Texels around each tap: bilinear footprint and the 3 x 3 texel tent of the resolve.
        private const float TapMarginTexels = 2f;
        // The 7 x 7 texel tent of the transparent surfaces (LoogaTransparentShadowPages.hlsl).
        private const float TransparentTapTexels = 4f;

        /// <summary>
        /// True (default): each pixel marks the pages of its own sample reach (exact marks). False: one rectangle for the 2 x 2
        /// pixels of a thread, which in foliage spans the pages between pixels of very different depth (comparisons).
        /// </summary>
        internal static bool ExactMarks { get; set; } = true;

        /// <summary>
        /// True (default): one pixel of each 2 x 2 block marks its pages, as in Unreal. False: all pixels mark.
        /// </summary>
        internal static bool SparseMarks { get; set; } = true;

        // The resolve's sample reach as a part of the level radius (LoogaFindAverageBlockerDistance).
        private const float BlockerSearchRadiusScale = 0.45f;

        // The widest filter of a level before the last, in parts of its kernel radius: the end of LoogaClipmapFootprintBlend, for
        // a quarter of the radius (LoogaFilterRadius, levels with more than 2,048 texels).
        private const float FilterRadiusScale = 0.2f * 0.25f;

        private static readonly int DepthTextureId = Shader.PropertyToID("_LoogaPageMarkDepth");
        private static readonly int MarksOutputId = Shader.PropertyToID("_LoogaPageMarksOutput");
        private static readonly int InverseViewProjectionId = Shader.PropertyToID("_LoogaPageMarkInverseViewProjection");
        private static readonly int ScreenId = Shader.PropertyToID("_LoogaPageMarkScreen");
        private static readonly int ReachId = Shader.PropertyToID("_LoogaPageMarkReach");
        private static readonly int OptionsId = Shader.PropertyToID("_LoogaPageMarkOptions");
        private static readonly int PageOriginsId = Shader.PropertyToID("_LoogaPageOrigins");
        private static readonly int CheckReferenceId = Shader.PropertyToID("_LoogaPageCheckReference");
        private static readonly int CheckResultId = Shader.PropertyToID("_LoogaPageCheckResult");

        /// <summary>A mark buffer and the frame whose marks it reads back.</summary>
        internal sealed class MarkSlot
        {
            public GraphicsBuffer Buffer;
            public Action<AsyncGPUReadbackRequest> OnReadback;
            public bool ReadbackPending;
            public LoogaShadowPageCheck PendingCheck;
            public int PendingFrame;
            public int PendingSequence;
            public int PendingClipmapCount;
            public int PendingTileResolution;
            public readonly Vector4[] PendingOrigins = new Vector4[LoogaShadowPageStatistics.LevelCount];
            public readonly LoogaShadowPageTable.LevelKey[] PendingKeys =
                new LoogaShadowPageTable.LevelKey[LoogaShadowPageStatistics.LevelCount];
        }

        /// <summary>The marking state of one camera. The resolve reads this frame's buffer and finishes its frame.</summary>
        internal sealed class CameraState
        {
            // This frame's mark buffer (the coverage check of the resolve reads it) and its slot (null: no readback).
            public GraphicsBuffer Buffer;
            public MarkSlot Slot;
            public readonly MarkSlot[] Slots = new MarkSlot[ReadbackSlots];
            public GraphicsBuffer SpareBuffer;
            public string CameraName;
            // Frames that the camera marked, this frame included.
            public int Sequence;
            public LoogaShadowPageStatistics Statistics;
        }

        private sealed class PassData
        {
            public ComputeShader Shader;
            public int ClearKernel;
            public int MarkKernel;
            public TextureHandle Depth;
            public Camera Camera;
            public GraphicsBuffer Buffer;
            public Matrix4x4 InverseViewProjection;
            public Vector4 Screen;
            public Matrix4x4[] WorldToShadow;
            public Vector4[] ClipmapRadii;
            public readonly Vector4[] Reach = new Vector4[LoogaShadowPageStatistics.LevelCount];
            public Vector4[] PageOrigins;
            public Vector4 AtlasSize;
            public Vector4 SoftShadowData;
            public Vector4 LevelOptions;
            public int ClipmapCount;
            public Vector4 Options;
        }

        private readonly Dictionary<Camera, CameraState> _states = new();
        private readonly List<Camera> _destroyedCameras = new();
        private readonly ProfilingSampler _profilingSampler = new(PassName);
        private ComputeShader _shader;
        private int _clearKernel;
        private int _markKernel;
        private int _compareKernel;

        /// <summary>The statistics of the last readback of any camera.</summary>
        public LoogaShadowPageStatistics LastStatistics { get; private set; }

        public bool IsSupported =>
            _shader != null &&
            SystemInfo.supportsComputeShaders &&
            SystemInfo.supportsAsyncGPUReadback;

        public void SetShader(ComputeShader shader)
        {
            if (_shader == shader)
                return;

            _shader = shader;
            if (_shader == null)
                return;

            _clearKernel = _shader.FindKernel("LoogaClearPageMarks");
            _markKernel = _shader.FindKernel("LoogaMarkPages");
            _compareKernel = _shader.FindKernel("LoogaComparePageCheck");
        }

        public bool TryGetStatistics(Camera camera, out LoogaShadowPageStatistics statistics)
        {
            statistics = null;
            if (camera == null || !_states.TryGetValue(camera, out CameraState state) || state.Statistics == null)
                return false;

            statistics = state.Statistics;
            return true;
        }

        /// <summary>
        /// The newest read-back marks of the camera for page allocation, and their age in marked frames (1: the
        /// previous frame). Call before RecordPass of this frame (the pages are allocated before the frame marks).
        /// </summary>
        public bool TryGetAllocationMarks(Camera camera, out LoogaShadowPageStatistics marks, out int age)
        {
            marks = null;
            age = 0;
            if (camera == null || !_states.TryGetValue(camera, out CameraState state) || state.Statistics == null)
                return false;

            marks = state.Statistics;
            age = state.Sequence + 1 - marks.Sequence;
            return true;
        }

        /// <summary>
        /// Records the marking pass before the resolve. Returns the camera's marking state, whose buffer the coverage
        /// check of the resolve reads, or null when the camera cannot mark. The resolve then calls FinishFrame.
        /// transparentOnly: no resolve reads the pages (LoogaSunShadowSource), so the marks cover only the small filter of the
        /// transparent surfaces.
        /// </summary>
        public CameraState RecordPass(
            RenderGraph renderGraph,
            UniversalCameraData cameraData,
            TextureHandle cameraDepth,
            LoogaShadowResolvedSettings settings,
            Matrix4x4[] worldToShadow,
            Vector4[] clipmapRadii,
            Vector4[] pageOrigins,
            LoogaShadowPageTable.LevelKey[] levelKeys,
            LoogaShadowPageCheck check,
            bool kernelTexelLevels,
            bool readback,
            bool transparentOnly = false)
        {
            Camera camera = cameraData.camera;
            // Single-pass XR depth is a texture array, which the marking does not read.
            if (!IsSupported || camera == null || cameraData.xr.enabled)
                return null;

            RemoveDestroyedCameras();
            CameraState state = GetOrCreateState(camera);
            RenderTextureDescriptor descriptor = cameraData.cameraTargetDescriptor;
            // The resolve reconstructs positions with URP's inverse view projection of a flipped render target.
            Matrix4x4 gpuProjection = GL.GetGPUProjectionMatrix(cameraData.GetProjectionMatrix(), true);
            Matrix4x4 inverseViewProjection = (gpuProjection * cameraData.GetViewMatrix()).inverse;

            using IUnsafeRenderGraphBuilder builder = renderGraph.AddUnsafePass(
                PassName,
                out PassData passData,
                _profilingSampler);
            passData.Shader = _shader;
            passData.ClearKernel = _clearKernel;
            passData.MarkKernel = _markKernel;
            passData.Depth = cameraDepth;
            passData.Camera = camera;
            passData.InverseViewProjection = inverseViewProjection;
            passData.Screen = new Vector4(
                descriptor.width,
                descriptor.height,
                1f / descriptor.width,
                1f / descriptor.height);
            passData.WorldToShadow = worldToShadow;
            passData.ClipmapRadii = clipmapRadii;
            passData.PageOrigins = pageOrigins;
            passData.AtlasSize = new Vector4(
                settings.AtlasResolution,
                1f / settings.AtlasResolution,
                settings.TileResolution,
                1f / settings.TileResolution);
            float maximumPenumbra = transparentOnly ? 0f : settings.MaximumPenumbra;
            float tapMargin = transparentOnly ? TransparentTapTexels : TapMarginTexels;
            passData.SoftShadowData = new Vector4(
                settings.SourceAngularDiameter,
                settings.Softness,
                maximumPenumbra,
                settings.ClipmapBlend);
            // The marks follow the resolve's kernel level (stage C2 step 6d2, _LoogaShadowLevelOptions).
            passData.LevelOptions = new Vector4(kernelTexelLevels ? 1f : 0f, 0f, 0f, settings.KernelRadiusScale);
            passData.ClipmapCount = settings.ClipmapCount;
            // A level of 2,048 texels holds its own blocker search: one reach marks both.
            bool separateSearch = settings.KernelRadiusScale < 1f;
            passData.Options = new Vector4(check != LoogaShadowPageCheck.Off ? 1f : 0f, separateSearch ? 1f : 0f,
                ExactMarks ? 1f : 0f, SparseMarks && check == LoogaShadowPageCheck.Off ? 1f : 0f);
            for (int level = 0; level < LoogaShadowPageStatistics.LevelCount; level++)
            {
                float texelSize = Mathf.Max(clipmapRadii[level].y, 0.00001f);
                // A level before the last hands any penumbra above 20 % of its radius to the next level, and its
                // blocker search stops at 45 % of its radius. The last level filters the full maximum penumbra.
                float kernelRadius = level + 1 < settings.ClipmapCount
                    ? clipmapRadii[level].x * settings.KernelRadiusScale
                    : float.MaxValue;
                float searchWorld = Mathf.Min(maximumPenumbra, kernelRadius * BlockerSearchRadiusScale);
                float filterWorld = separateSearch
                    ? Mathf.Min(maximumPenumbra, kernelRadius * FilterRadiusScale)
                    : searchWorld;
                passData.Reach[level] = new Vector4(filterWorld / texelSize + tapMargin,
                    searchWorld / texelSize + tapMargin, 0f, 0f);
            }

            state.Sequence++;
            state.CameraName = camera.name;
            // The GPU-owned page table needs no readback of the marks: only the diagnostics read them.
            state.Slot = readback ? TakeFreeSlot(state) : null;
            state.Buffer = state.Slot != null ? state.Slot.Buffer : state.SpareBuffer;
            passData.Buffer = state.Buffer;
            if (state.Slot != null)
            {
                MarkSlot slot = state.Slot;
                slot.ReadbackPending = true;
                slot.PendingCheck = check;
                slot.PendingFrame = Time.frameCount;
                slot.PendingSequence = state.Sequence;
                slot.PendingClipmapCount = settings.ClipmapCount;
                slot.PendingTileResolution = settings.TileResolution;
                Array.Copy(pageOrigins, slot.PendingOrigins, LoogaShadowPageStatistics.LevelCount);
                Array.Copy(levelKeys, slot.PendingKeys, LoogaShadowPageStatistics.LevelCount);
            }

            builder.UseTexture(cameraDepth, AccessFlags.Read);
            builder.AllowPassCulling(false);
            builder.SetRenderFunc(static (PassData data, UnsafeGraphContext context) =>
            {
                CommandBuffer cmd = CommandBufferHelpers.GetNativeCommandBuffer(context.cmd);
                cmd.SetComputeBufferParam(data.Shader, data.ClearKernel, MarksOutputId, data.Buffer);
                cmd.DispatchCompute(
                    data.Shader,
                    data.ClearKernel,
                    (LoogaShadowPageStatistics.BufferWords + ClearGroupSize - 1) / ClearGroupSize,
                    1,
                    1);
                LoogaShadowReceiverOffsets.Bind(cmd, data.Camera);
                cmd.SetComputeTextureParam(data.Shader, data.MarkKernel, DepthTextureId, data.Depth);
                cmd.SetComputeBufferParam(data.Shader, data.MarkKernel, MarksOutputId, data.Buffer);
                cmd.SetComputeMatrixParam(data.Shader, InverseViewProjectionId, data.InverseViewProjection);
                cmd.SetComputeVectorParam(data.Shader, ScreenId, data.Screen);
                cmd.SetComputeVectorArrayParam(data.Shader, ReachId, data.Reach);
                cmd.SetComputeVectorArrayParam(data.Shader, PageOriginsId, data.PageOrigins);
                cmd.SetComputeMatrixArrayParam(data.Shader, LoogaShadowShaderIds.WorldToShadow, data.WorldToShadow);
                cmd.SetComputeVectorArrayParam(data.Shader, LoogaShadowShaderIds.ClipmapRadii, data.ClipmapRadii);
                cmd.SetComputeVectorParam(data.Shader, LoogaShadowShaderIds.AtlasSize, data.AtlasSize);
                cmd.SetComputeVectorParam(data.Shader, LoogaShadowShaderIds.SoftShadowData, data.SoftShadowData);
                cmd.SetComputeVectorParam(data.Shader, LoogaShadowShaderIds.ShadowLevelOptions, data.LevelOptions);
                cmd.SetComputeIntParam(data.Shader, LoogaShadowShaderIds.ClipmapCount, data.ClipmapCount);
                cmd.SetComputeVectorParam(data.Shader, OptionsId, data.Options);
                cmd.DispatchCompute(
                    data.Shader,
                    data.MarkKernel,
                    Mathf.CeilToInt(data.Screen.x / MarkGroupPixels),
                    Mathf.CeilToInt(data.Screen.y / MarkGroupPixels),
                    1);
            });

            return state;
        }

        /// <summary>
        /// Counts the pixels that the coverage check changed (when a reference resolve exists) and reads the frame's
        /// marks back. The resolve calls this after its last draw.
        /// </summary>
        public void FinishFrame(CommandBuffer cmd, CameraState state, RTHandle checkReference, RTHandle checkResult)
        {
            if (checkReference != null)
            {
                int width = checkResult.rt.width;
                int height = checkResult.rt.height;
                cmd.SetComputeTextureParam(_shader, _compareKernel, CheckReferenceId, checkReference);
                cmd.SetComputeTextureParam(_shader, _compareKernel, CheckResultId, checkResult);
                cmd.SetComputeBufferParam(_shader, _compareKernel, MarksOutputId, state.Buffer);
                cmd.SetComputeVectorParam(
                    _shader,
                    ScreenId,
                    new Vector4(width, height, 1f / width, 1f / height));
                cmd.DispatchCompute(
                    _shader,
                    _compareKernel,
                    Mathf.CeilToInt(width / (float)MarkGroupSize),
                    Mathf.CeilToInt(height / (float)MarkGroupSize),
                    1);
            }

            if (state.Slot != null)
                cmd.RequestAsyncReadback(state.Slot.Buffer, state.Slot.OnReadback);
        }

        public void Dispose()
        {
            foreach (CameraState state in _states.Values)
                Release(state);

            _states.Clear();
        }

        private static MarkSlot TakeFreeSlot(CameraState state)
        {
            for (int index = 0; index < ReadbackSlots; index++)
            {
                MarkSlot slot = state.Slots[(state.Sequence + index) % ReadbackSlots];
                if (!slot.ReadbackPending)
                    return slot;
            }

            return null;
        }

        private static GraphicsBuffer CreateBuffer()
        {
            return new GraphicsBuffer(GraphicsBuffer.Target.Structured, LoogaShadowPageStatistics.BufferWords, sizeof(uint))
            {
                name = PassName
            };
        }

        private static void Release(CameraState state)
        {
            foreach (MarkSlot slot in state.Slots)
                slot?.Buffer?.Release();

            state.SpareBuffer?.Release();
        }

        private CameraState GetOrCreateState(Camera camera)
        {
            if (_states.TryGetValue(camera, out CameraState state))
                return state;

            state = new CameraState { SpareBuffer = CreateBuffer() };
            for (int index = 0; index < ReadbackSlots; index++)
            {
                var slot = new MarkSlot { Buffer = CreateBuffer() };
                CameraState capturedState = state;
                slot.OnReadback = request => OnReadback(capturedState, slot, request);
                state.Slots[index] = slot;
            }

            _states.Add(camera, state);
            return state;
        }

        private void OnReadback(CameraState state, MarkSlot slot, AsyncGPUReadbackRequest request)
        {
            slot.ReadbackPending = false;
            if (request.hasError)
                return;

            var statistics = new LoogaShadowPageStatistics
            {
                CameraName = state.CameraName,
                Frame = slot.PendingFrame,
                Sequence = slot.PendingSequence,
                ClipmapCount = slot.PendingClipmapCount,
                Check = slot.PendingCheck
            };
            Array.Copy(slot.PendingKeys, statistics.LevelKeys, LoogaShadowPageStatistics.LevelCount);
            request.GetData<uint>().CopyTo(statistics.Marks);
            if (statistics.Check != LoogaShadowPageCheck.Off)
            {
                uint[] marks = statistics.Marks;
                int checkWord = LoogaShadowPageStatistics.CheckOffset;
                statistics.ChangedPixels = (int)marks[checkWord];
                statistics.VisiblyChangedPixels = (int)marks[checkWord + 1];
                statistics.MaximumVisibilityChange = BitConverter.Int32BitsToSingle(unchecked((int)marks[checkWord + 2]));
                statistics.MaximumPenumbraChange = BitConverter.Int32BitsToSingle(unchecked((int)marks[checkWord + 3]));
            }
            for (int level = 0; level < statistics.ClipmapCount; level++)
            {
                int levelWord = level * LoogaShadowPageStatistics.LevelWords;
                statistics.MarkedPages[level] = CountBits(statistics.Marks, levelWord);
                statistics.MinimumPages[level] = CountBits(
                    statistics.Marks,
                    LoogaShadowPageStatistics.MinimumMarksOffset + levelWord);
                var firstTexel = new Vector2Int(
                    (int)slot.PendingOrigins[level].x,
                    (int)slot.PendingOrigins[level].y);
                Vector2Int lastTexel = firstTexel + Vector2Int.one * (slot.PendingTileResolution - 1);
                // Arithmetic shifts, so negative texels go to the page below them.
                var firstPage = new Vector2Int(firstTexel.x >> 7, firstTexel.y >> 7);
                var lastPage = new Vector2Int(lastTexel.x >> 7, lastTexel.y >> 7);
                statistics.WindowFirstPage[level] = firstPage;
                statistics.WindowLastPage[level] = lastPage;
                statistics.WindowPages[level] = (lastPage.x - firstPage.x + 1) * (lastPage.y - firstPage.y + 1);
            }

            // Readbacks can complete out of order; the camera keeps the newest frame.
            if (state.Statistics == null || statistics.Sequence > state.Statistics.Sequence)
                state.Statistics = statistics;
            LastStatistics = statistics;
        }

        private static int CountBits(uint[] words, int firstWord)
        {
            int count = 0;
            for (int word = firstWord; word < firstWord + LoogaShadowPageStatistics.LevelWords; word++)
            {
                for (uint bits = words[word]; bits != 0u; bits &= bits - 1u)
                    count++;
            }

            return count;
        }

        /// <summary>
        /// Frees the state of a camera (an idle camera). Returns false while a mark readback is pending; the caller
        /// tries again later.
        /// </summary>
        public bool ReleaseCamera(Camera camera)
        {
            if (!_states.TryGetValue(camera, out CameraState state))
                return true;

            foreach (MarkSlot slot in state.Slots)
            {
                if (slot.ReadbackPending)
                    return false;
            }

            Release(state);
            _states.Remove(camera);
            return true;
        }

        private void RemoveDestroyedCameras()
        {
            foreach (KeyValuePair<Camera, CameraState> entry in _states)
            {
                if (entry.Key != null)
                    continue;

                bool pending = false;
                foreach (MarkSlot slot in entry.Value.Slots)
                    pending |= slot.ReadbackPending;
                if (!pending)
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
