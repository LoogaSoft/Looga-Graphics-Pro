using System;
using System.Collections.Generic;
using UnityEngine;
using UnityEngine.Experimental.Rendering;
using UnityEngine.Rendering;

namespace LoogaSoft.Shadows
{
    /// <summary>
    /// Page table and physical page pool of the main light's clipmap levels (virtual shadow pages, phase 1b). The CPU
    /// owns the table: every page of each paged level window has a physical page, and pages that leave the window stay
    /// in the pool until the least recently used page must make room. Engine shadow casters are recorded on the CPU, so
    /// the CPU must know which pages to render.
    /// A paged level is a cached level (LoogaShadowCasterCache). Its static pages hold the level's static casters,
    /// copied from the level's cache only where the cache changed this frame or the page is new. The level's atlas tile
    /// is scratch space for the other casters (dynamic casters). Each frame a merge pass gives every window page that
    /// the tile draws into a dynamic page = the nearer of static page and tile, and points the table entry at it. The
    /// resolve therefore reads one page per texel.
    /// </summary>
    internal sealed class LoogaShadowPageTable : IDisposable
    {
        public const int PageTexels = LoogaShadowPageStatistics.PageTexels;
        public const int TableSize = LoogaShadowPageStatistics.TableSize;
        public const int LevelCount = LoogaShadowPageStatistics.LevelCount;
        public const int LevelEntries = TableSize * TableSize;

        private const int CopyGroupSize = 8;

        // Spare physical pages beyond the window pages, for pages that leave the window and may come back.
        private const float PoolSpareScale = 1.25f;

        private static readonly int CopySourceId = Shader.PropertyToID("_LoogaPageCopySource");
        private static readonly int PoolOutputId = Shader.PropertyToID("_LoogaPagePoolOutput");
        private static readonly int CopiesId = Shader.PropertyToID("_LoogaPageCopies");
        private static readonly int CopyPoolId = Shader.PropertyToID("_LoogaPageCopyPool");
        private static readonly int CopySourceDataId = Shader.PropertyToID("_LoogaPageCopySourceData");
        private static readonly int MergeTileId = Shader.PropertyToID("_LoogaPageMergeTile");
        private static readonly int MergePagesId = Shader.PropertyToID("_LoogaPageMergePages");
        private static readonly int MergeCounterId = Shader.PropertyToID("_LoogaPageMergeCounter");
        private static readonly int MergeDataId = Shader.PropertyToID("_LoogaPageMergeData");
        private static readonly int TableOutputId = Shader.PropertyToID("_LoogaPageTableOutput");
        private static readonly int PageTableId = Shader.PropertyToID("_LoogaPageTable");
        private static readonly int PagePoolId = Shader.PropertyToID("_LoogaPagePool");
        private static readonly int PagePoolDataId = Shader.PropertyToID("_LoogaPagePoolData");

        /// <summary>The values that decide a level's stored depth. A change frees all pages of the level.</summary>
        public struct LevelKey : IEquatable<LevelKey>
        {
            public float TexelSize;
            public Quaternion LightRotation;
            public Vector4 DepthRow;

            public bool Equals(LevelKey other)
            {
                return TexelSize == other.TexelSize &&
                    LightRotation.Equals(other.LightRotation) &&
                    DepthRow.Equals(other.DepthRow);
            }
        }

        /// <summary>
        /// This frame's source of a level's static pages. Rects are in level texels: the rects that the cache drew
        /// this frame (exposed rects and owed engine-caster rects).
        /// </summary>
        public sealed class LevelSource
        {
            public const int MaximumChangedRects = 8;

            public bool Paged;
            public RTHandle Cache;
            public Vector2Int WrapOffset;
            public int ChangedCount;
            public readonly RectInt[] Changed = new RectInt[MaximumChangedRects];

            public void Reset()
            {
                Paged = false;
                Cache = null;
                ChangedCount = 0;
            }

            public void AddChanged(RectInt rect)
            {
                if (ChangedCount < MaximumChangedRects)
                {
                    Changed[ChangedCount++] = rect;
                    return;
                }

                // More rects than slots: one bounding rect copies more pages, which is correct.
                RectInt bounds = rect;
                for (int index = 0; index < ChangedCount; index++)
                    bounds = Union(bounds, Changed[index]);
                Changed[0] = bounds;
                ChangedCount = 1;
            }

            private static RectInt Union(RectInt a, RectInt b)
            {
                int xMin = Mathf.Min(a.xMin, b.xMin);
                int yMin = Mathf.Min(a.yMin, b.yMin);
                return new RectInt(xMin, yMin, Mathf.Max(a.xMax, b.xMax) - xMin, Mathf.Max(a.yMax, b.yMax) - yMin);
            }
        }

        internal struct PageKey : IEquatable<PageKey>
        {
            public int Level;
            public Vector2Int Page;

            public bool Equals(PageKey other) => Level == other.Level && Page == other.Page;
            public override int GetHashCode() => (Level * 73856093) ^ Page.GetHashCode();
        }

        /// <summary>The pages of one camera: pool, GPU table and this frame's copies.</summary>
        internal sealed class CameraState
        {
            public RenderTexture Pool;
            public int PoolPages;
            // Physical pages 0 to StaticPages - 1 hold static pages; the next DynamicPages hold this frame's merges.
            public int StaticPages;
            public int DynamicPages;
            public GraphicsBuffer TableBuffer;
            public GraphicsBuffer CopyBuffer;
            public GraphicsBuffer MergeBuffer;
            public GraphicsBuffer CounterBuffer;
            public Action<AsyncGPUReadbackRequest> OnCounterReadback;
            public bool CounterReadbackPending;
            public int LastDynamicPages;
            // The window pages of the paged levels: level texel of the first texel (x, y), table index, static page.
            public readonly List<PageCopy> WindowPages = new();
            public readonly uint[] Table = new uint[LevelCount * LevelEntries];
            public readonly List<PageCopy> Copies = new();
            public readonly Stack<int> FreePages = new();
            public readonly Dictionary<PageKey, int> Resident = new();
            public readonly Dictionary<int, PageKey> Owners = new();
            public readonly LinkedList<int> LeastRecentlyUsed = new();
            public readonly Dictionary<int, LinkedListNode<int>> UseNodes = new();
            public readonly LevelKey[] LevelKeys = new LevelKey[LevelCount];
            public readonly bool[] HasLevelKey = new bool[LevelCount];
            public readonly Vector2Int[] WindowFirstPage = new Vector2Int[LevelCount];
            public readonly Vector2Int[] WindowLastPage = new Vector2Int[LevelCount];
            public readonly Vector2Int[] WindowFirstTexel = new Vector2Int[LevelCount];
            public readonly int[] LevelFirstCopy = new int[LevelCount];
            public readonly int[] LevelCopyCount = new int[LevelCount];
            public readonly RTHandle[] LevelCaches = new RTHandle[LevelCount];
            public readonly Vector2Int[] LevelWrapOffsets = new Vector2Int[LevelCount];
            public int ClipmapCount;
            public int TileResolution;
            public int Evictions;
            public int Allocations;
            public int ResidentWindowPages;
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

        private readonly Dictionary<Camera, CameraState> _states = new();
        private readonly List<Camera> _destroyedCameras = new();
        private ComputeShader _shader;
        private int _copyKernel;
        private int _mergeKernel;

        public bool IsSupported => _shader != null && SystemInfo.supportsComputeShaders;

        /// <summary>Pages copied into the pool by the last Prepare.</summary>
        public int LastCopiedPages { get; private set; }

        /// <summary>Window pages with a physical page in the last Prepare.</summary>
        public int LastResidentPages { get; private set; }

        /// <summary>Window pages that got a dynamic page, from the last read-back merge (one or more frames late).</summary>
        public int LastDynamicPages { get; private set; }

        public void SetShader(ComputeShader shader)
        {
            if (_shader == shader)
                return;

            _shader = shader;
            if (_shader == null)
                return;

            _copyKernel = _shader.FindKernel("LoogaCopyPages");
            _mergeKernel = _shader.FindKernel("LoogaMergeDynamicPages");
        }

        /// <summary>
        /// Gives every window page of each paged level a physical page, updates the GPU table data and lists the pages
        /// to copy from the level caches this frame. Returns null when the camera cannot use pages.
        /// </summary>
        public CameraState Prepare(
            Camera camera,
            int clipmapCount,
            int tileResolution,
            Vector4[] pageOrigins,
            LevelKey[] levelKeys,
            LevelSource[] sources)
        {
            if (!IsSupported || camera == null)
                return null;

            RemoveDestroyedCameras();
            CameraState state = GetOrCreateState(camera, clipmapCount, tileResolution);
            Array.Clear(state.Table, 0, state.Table.Length);
            state.Copies.Clear();
            state.WindowPages.Clear();
            state.ResidentWindowPages = 0;
            for (int level = 0; level < LevelCount; level++)
            {
                state.LevelFirstCopy[level] = 0;
                state.LevelCopyCount[level] = 0;
                state.LevelCaches[level] = null;
            }

            for (int level = 0; level < clipmapCount; level++)
            {
                // A level without its cache this frame keeps no pages: their content is unknown when it comes back,
                // and the cache refills then anyway.
                if (!sources[level].Paged || !state.HasLevelKey[level] ||
                    !state.LevelKeys[level].Equals(levelKeys[level]))
                {
                    FreeLevel(state, level);
                    state.LevelKeys[level] = levelKeys[level];
                    state.HasLevelKey[level] = sources[level].Paged;
                }

                var firstTexel = new Vector2Int((int)pageOrigins[level].x, (int)pageOrigins[level].y);
                Vector2Int lastTexel = firstTexel + Vector2Int.one * (tileResolution - 1);
                // Arithmetic shifts, so negative texels go to the page below them.
                var firstPage = new Vector2Int(firstTexel.x >> 7, firstTexel.y >> 7);
                var lastPage = new Vector2Int(lastTexel.x >> 7, lastTexel.y >> 7);
                state.WindowFirstPage[level] = firstPage;
                state.WindowLastPage[level] = lastPage;
                state.WindowFirstTexel[level] = firstTexel;
            }

            // Touch the resident window pages of all levels first, so an allocation never evicts one of them.
            for (int level = 0; level < clipmapCount; level++)
            {
                if (!sources[level].Paged)
                    continue;

                for (int pageY = state.WindowFirstPage[level].y; pageY <= state.WindowLastPage[level].y; pageY++)
                {
                    for (int pageX = state.WindowFirstPage[level].x; pageX <= state.WindowLastPage[level].x; pageX++)
                    {
                        var key = new PageKey { Level = level, Page = new Vector2Int(pageX, pageY) };
                        if (state.Resident.TryGetValue(key, out int residentPage))
                            Touch(state, residentPage);
                    }
                }
            }

            for (int level = 0; level < clipmapCount; level++)
            {
                LevelSource source = sources[level];
                if (!source.Paged)
                    continue;

                state.LevelFirstCopy[level] = state.Copies.Count;
                state.LevelCaches[level] = source.Cache;
                state.LevelWrapOffsets[level] = source.WrapOffset;
                Vector2Int firstTexel = state.WindowFirstTexel[level];
                Vector2Int firstPage = state.WindowFirstPage[level];
                Vector2Int lastPage = state.WindowLastPage[level];
                for (int pageY = firstPage.y; pageY <= lastPage.y; pageY++)
                {
                    for (int pageX = firstPage.x; pageX <= lastPage.x; pageX++)
                    {
                        var key = new PageKey { Level = level, Page = new Vector2Int(pageX, pageY) };
                        bool isNew = !state.Resident.ContainsKey(key);
                        int physicalPage = Acquire(state, key);
                        int tableIndex = level * LevelEntries + (pageY & (TableSize - 1)) * TableSize +
                            (pageX & (TableSize - 1));
                        state.Table[tableIndex] = (uint)physicalPage + 1u;
                        state.ResidentWindowPages++;
                        var levelRect = new RectInt(
                            pageX * PageTexels - firstTexel.x,
                            pageY * PageTexels - firstTexel.y,
                            PageTexels,
                            PageTexels);
                        state.WindowPages.Add(new PageCopy
                        {
                            X = levelRect.x,
                            Y = levelRect.y,
                            Level = tableIndex,
                            PhysicalPage = physicalPage
                        });
                        if (!isNew && !Overlaps(source, levelRect))
                            continue;

                        state.Copies.Add(new PageCopy
                        {
                            X = levelRect.x,
                            Y = levelRect.y,
                            Level = level,
                            PhysicalPage = physicalPage
                        });
                    }
                }

                state.LevelCopyCount[level] = state.Copies.Count - state.LevelFirstCopy[level];
            }

            LastCopiedPages = state.Copies.Count;
            LastResidentPages = state.ResidentWindowPages;
            LastDynamicPages = state.LastDynamicPages;
            EnsureCopyBuffer(state);
            return state;
        }

        /// <summary>
        /// Uploads the table, copies this frame's static pages from the level caches, merges the atlas tiles (the other
        /// casters) into dynamic pages and binds the pages for the resolve.
        /// </summary>
        public void Execute(CommandBuffer cmd, CameraState state, Vector4 atlasSize, RenderTargetIdentifier atlasDepth)
        {
            cmd.SetBufferData(state.TableBuffer, state.Table);
            if (state.Copies.Count > 0)
            {
                cmd.SetBufferData(state.CopyBuffer, state.Copies, 0, 0, state.Copies.Count);
                cmd.SetComputeTextureParam(_shader, _copyKernel, PoolOutputId, state.Pool);
                cmd.SetComputeBufferParam(_shader, _copyKernel, CopiesId, state.CopyBuffer);
                cmd.SetComputeVectorParam(_shader, LoogaShadowShaderIds.AtlasSize, atlasSize);
                for (int level = 0; level < state.ClipmapCount; level++)
                {
                    if (state.LevelCopyCount[level] == 0)
                        continue;

                    Vector2Int wrapOffset = state.LevelWrapOffsets[level];
                    cmd.SetComputeTextureParam(_shader, _copyKernel, CopySourceId, state.LevelCaches[level]);
                    cmd.SetComputeVectorParam(
                        _shader,
                        CopyPoolId,
                        new Vector4(state.PoolPages, state.LevelFirstCopy[level], 0f, 0f));
                    cmd.SetComputeVectorParam(
                        _shader,
                        CopySourceDataId,
                        new Vector4(wrapOffset.x, wrapOffset.y, 0f, 0f));
                    cmd.DispatchCompute(
                        _shader,
                        _copyKernel,
                        PageTexels / CopyGroupSize,
                        PageTexels / CopyGroupSize,
                        state.LevelCopyCount[level]);
                }
            }

            if (state.WindowPages.Count > 0)
            {
                // One group per window page; dynamic pages are numbered by a counter from StaticPages on.
                cmd.SetBufferData(state.MergeBuffer, state.WindowPages, 0, 0, state.WindowPages.Count);
                cmd.SetBufferData(state.CounterBuffer, ZeroCounter);
                cmd.SetComputeTextureParam(_shader, _mergeKernel, MergeTileId, atlasDepth);
                cmd.SetComputeTextureParam(_shader, _mergeKernel, PoolOutputId, state.Pool);
                cmd.SetComputeBufferParam(_shader, _mergeKernel, MergePagesId, state.MergeBuffer);
                cmd.SetComputeBufferParam(_shader, _mergeKernel, MergeCounterId, state.CounterBuffer);
                cmd.SetComputeBufferParam(_shader, _mergeKernel, TableOutputId, state.TableBuffer);
                cmd.SetComputeVectorParam(_shader, LoogaShadowShaderIds.AtlasSize, atlasSize);
                cmd.SetComputeVectorParam(
                    _shader,
                    MergeDataId,
                    new Vector4(state.PoolPages, state.StaticPages, state.DynamicPages, 0f));
                cmd.DispatchCompute(_shader, _mergeKernel, 1, 1, state.WindowPages.Count);
                if (!state.CounterReadbackPending)
                {
                    state.CounterReadbackPending = true;
                    cmd.RequestAsyncReadback(state.CounterBuffer, state.OnCounterReadback);
                }
            }

            cmd.SetGlobalBuffer(PageTableId, state.TableBuffer);
            cmd.SetGlobalTexture(PagePoolId, state.Pool);
            cmd.SetGlobalVector(
                PagePoolDataId,
                new Vector4(state.PoolPages, 1f / (state.PoolPages * PageTexels), 0f, 0f));
        }

        public void Dispose()
        {
            foreach (CameraState state in _states.Values)
                Release(state);

            _states.Clear();
        }

        private static readonly uint[] ZeroCounter = { 0u };

        private static bool Overlaps(LevelSource source, RectInt rect)
        {
            for (int index = 0; index < source.ChangedCount; index++)
            {
                if (source.Changed[index].Overlaps(rect))
                    return true;
            }

            return false;
        }

        private static int Acquire(CameraState state, PageKey key)
        {
            if (state.Resident.TryGetValue(key, out int physicalPage))
            {
                Touch(state, physicalPage);
                return physicalPage;
            }

            if (state.FreePages.Count > 0)
            {
                physicalPage = state.FreePages.Pop();
            }
            else
            {
                // The least recently used page is never a window page of this frame: the pool holds more pages than
                // all windows together, and Prepare touches the resident window pages before it allocates.
                physicalPage = state.LeastRecentlyUsed.First.Value;
                Free(state, physicalPage);
                state.FreePages.Pop();
                state.Evictions++;
            }

            state.Resident.Add(key, physicalPage);
            state.Owners.Add(physicalPage, key);
            state.UseNodes.Add(physicalPage, state.LeastRecentlyUsed.AddLast(physicalPage));
            state.Allocations++;
            return physicalPage;
        }

        private static void Touch(CameraState state, int physicalPage)
        {
            LinkedListNode<int> node = state.UseNodes[physicalPage];
            state.LeastRecentlyUsed.Remove(node);
            state.LeastRecentlyUsed.AddLast(node);
        }

        private static void Free(CameraState state, int physicalPage)
        {
            if (!state.Owners.TryGetValue(physicalPage, out PageKey key))
                return;

            state.Owners.Remove(physicalPage);
            state.Resident.Remove(key);
            state.LeastRecentlyUsed.Remove(state.UseNodes[physicalPage]);
            state.UseNodes.Remove(physicalPage);
            state.FreePages.Push(physicalPage);
        }

        private static void FreeLevel(CameraState state, int level)
        {
            var levelPages = new List<int>();
            foreach (KeyValuePair<int, PageKey> owner in state.Owners)
            {
                if (owner.Value.Level == level)
                    levelPages.Add(owner.Key);
            }

            foreach (int physicalPage in levelPages)
                Free(state, physicalPage);
        }

        private CameraState GetOrCreateState(Camera camera, int clipmapCount, int tileResolution)
        {
            if (_states.TryGetValue(camera, out CameraState state) &&
                state.ClipmapCount == clipmapCount &&
                state.TileResolution == tileResolution)
                return state;

            if (state != null)
                Release(state);

            int windowPages = tileResolution / PageTexels + 1;
            int staticPages = Mathf.CeilToInt(clipmapCount * windowPages * windowPages * PoolSpareScale);
            int dynamicPages = clipmapCount * windowPages * windowPages;
            int poolPages = Mathf.CeilToInt(Mathf.Sqrt(staticPages + dynamicPages));
            state = new CameraState
            {
                PoolPages = poolPages,
                StaticPages = staticPages,
                DynamicPages = dynamicPages,
                ClipmapCount = clipmapCount,
                TileResolution = tileResolution,
                Pool = new RenderTexture(new RenderTextureDescriptor(
                    poolPages * PageTexels,
                    poolPages * PageTexels,
                    GraphicsFormat.R32_SFloat,
                    GraphicsFormat.None)
                {
                    enableRandomWrite = true,
                    useMipMap = false,
                    autoGenerateMips = false
                })
                {
                    name = "Looga Shadow Page Pool",
                    filterMode = FilterMode.Point,
                    wrapMode = TextureWrapMode.Clamp
                },
                TableBuffer = new GraphicsBuffer(GraphicsBuffer.Target.Structured, LevelCount * LevelEntries, sizeof(uint))
                {
                    name = "Looga Shadow Page Table"
                },
                MergeBuffer = new GraphicsBuffer(GraphicsBuffer.Target.Structured, dynamicPages, 4 * sizeof(int))
                {
                    name = "Looga Shadow Page Merges"
                },
                CounterBuffer = new GraphicsBuffer(GraphicsBuffer.Target.Structured, 1, sizeof(uint))
                {
                    name = "Looga Shadow Dynamic Page Counter"
                }
            };
            CameraState capturedState = state;
            state.OnCounterReadback = request =>
            {
                capturedState.CounterReadbackPending = false;
                if (!request.hasError)
                    capturedState.LastDynamicPages = (int)request.GetData<uint>()[0];
            };
            state.Pool.Create();
            for (int physicalPage = staticPages - 1; physicalPage >= 0; physicalPage--)
                state.FreePages.Push(physicalPage);

            _states[camera] = state;
            return state;
        }

        private static void EnsureCopyBuffer(CameraState state)
        {
            int count = Mathf.Max(state.Copies.Count, 1);
            if (state.CopyBuffer != null && state.CopyBuffer.count >= count)
                return;

            state.CopyBuffer?.Release();
            state.CopyBuffer = new GraphicsBuffer(GraphicsBuffer.Target.Structured, count, 4 * sizeof(int))
            {
                name = "Looga Shadow Page Copies"
            };
        }

        private static void Release(CameraState state)
        {
            if (state.Pool != null)
            {
                state.Pool.Release();
                CoreUtils.Destroy(state.Pool);
            }

            state.TableBuffer?.Release();
            state.CopyBuffer?.Release();
            state.MergeBuffer?.Release();
            state.CounterBuffer?.Release();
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
