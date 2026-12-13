using System;
using LoogaSoft.Shadows;
using Unity.Collections;
using UnityEngine;
using UnityEngine.Rendering;

namespace LoogaSoft.VirtualGeometry
{
    /// <summary>
    /// The shadow casters of a <see cref="VgCameraRenderer"/> for Looga Shadows. For each view that takes static
    /// casters (an exposed cache rect, or a level without its cache), the main pass selects the clusters of the
    /// shadow-casting instances with the texel cut (an error of at most <see cref="VgCameraRenderer.ShadowErrorTexels"/>
    /// texels of the view and <see cref="VgCameraRenderer.ShadowErrorLimit"/> metres, independent of the camera), the
    /// view's culling planes and no occlusion. The large clusters draw with the VgShadowCaster pass of
    /// Hidden/Looga/Virtual Geometry. In level views, the small clusters take the software raster
    /// (LoogaVgShadowRaster.compute) into blocks of a sparse bin pool: the selection marks their bins,
    /// one allocation and one clear serve all views of the frame, and the VgShadowMerge pass copies the blocks into the
    /// atlas. Each view slot has its own lists, because Looga Shadows selects all views before it draws the first one.
    /// In a frame with virtual shadow page writes (<see cref="LoogaShadowCasterViews.PageWrites"/>), the fill views of the
    /// paged levels draw no target: <see cref="DrawShadowPages"/> draws their clusters with the VgShadowPages pass straight
    /// into the static pages, as the scene casters' page writes do. With a GPU-owned page table, a fill view selects only
    /// the instances and clusters above its pages to fill (<see cref="LoogaShadowCasterViews.TryGetPageMask"/>).
    /// Voxel bricks draw their light-facing box faces with the VgShadowBricks pass (VgShadowPagesBricks for the pages):
    /// each texel marches the light ray through the brick (LoogaVgShadowBricks.hlsl), in one draw for every material
    /// bin (occupied voxels are solid, as Unreal Nanite voxels).
    /// </summary>
    internal sealed class VgShadowCaster : ILoogaShadowCaster, ILoogaShadowPageCaster, ILoogaShadowCasterContent,
        IDisposable
    {
        // The most views of one frame (LoogaShadowCasterViews.MaximumViews).
        private const int MaximumViews = 16;

        // A slot that did not draw for this many frames releases its buffers.
        private const int UnusedSlotFrames = 300;

        // The software raster: bins of 32 x 32 texels, one block of 1,024 words per bin in the pool.
        // The clear dispatch has one group for each block: a dispatch has at most 65,535 groups on an axis.
        private const int MaximumClearGroups = 65535;
        private const int BinSize = 32;
        private const int BlockWords = BinSize * BinSize;
        private const int ArgumentWords = 8;

        private static readonly int ListId = Shader.PropertyToID("_VgList");
        private static readonly int BrickIndexedId = Shader.PropertyToID("_VgBrickIndexed");
        // The box of a brick: 8 corners (index bits x = 1, y = 2, z = 4), 12 triangles that wind outward (VgBoxCorners of
        // LoogaVgShadowBricks.hlsl). Each of the VgMeshData.MaximumClusterBricks brick slots has its own 8 corners.
        private static readonly int[] BoxCorners =
        {
            0, 2, 3, 0, 3, 1, 4, 5, 7, 4, 7, 6, 0, 4, 6, 0, 6, 2, 1, 3, 7, 1, 7, 5, 0, 1, 5, 0, 5, 4, 2, 6, 7, 2, 7, 3
        };
        private GraphicsBuffer _brickIndices;
        private static readonly int MaskedBinId = Shader.PropertyToID("_VgMaskedBin");
        private static readonly int ShadowBiasId = Shader.PropertyToID("_ShadowBias");
        private static readonly int LightDirectionId = Shader.PropertyToID("_LightDirection");
        private static readonly int MeshRowsId = Shader.PropertyToID("_VgMeshRows");
        private static readonly int MeshTableRowsId = Shader.PropertyToID("_VgMeshTableRows");
        private static readonly int VisibleId = Shader.PropertyToID("_VgVisible");
        private static readonly int DrawArgumentsId = Shader.PropertyToID("_VgDrawArguments");
        private static readonly int SelectArgumentsId = Shader.PropertyToID("_VgSelectArguments");
        private static readonly int MaxVisibleId = Shader.PropertyToID("_VgMaxVisible");
        private static readonly int RasterListId = Shader.PropertyToID("_VgRasterList");
        private static readonly int RasterDispatchOffsetId = Shader.PropertyToID("_VgRasterDispatchOffset");
        private static readonly int MaskId = Shader.PropertyToID("_VgShadowMask");
        private static readonly int BinBlocksId = Shader.PropertyToID("_VgShadowBinBlocks");
        private static readonly int BinListId = Shader.PropertyToID("_VgShadowBinList");
        private static readonly int ArgumentsId = Shader.PropertyToID("_VgShadowArguments");
        private static readonly int PoolId = Shader.PropertyToID("_VgShadowPool");
        private static readonly int CounterId = Shader.PropertyToID("_VgShadowCounter");
        private static readonly int ViewId = Shader.PropertyToID("_VgShadowView");
        private static readonly int BinsId = Shader.PropertyToID("_VgShadowBins");
        private static readonly int BinCountId = Shader.PropertyToID("_VgShadowBinCount");
        private static readonly int MaskStrideId = Shader.PropertyToID("_VgShadowMaskStride");
        private static readonly int BlockCapacityId = Shader.PropertyToID("_VgShadowBlockCapacity");
        private static readonly int TileSizeId = Shader.PropertyToID("_VgShadowTileSize");
        private static readonly int TexelMatrixId = Shader.PropertyToID("_VgShadowTexelMatrix");
        private static readonly int LightId = Shader.PropertyToID("_VgShadowLight");
        private static readonly int CasterBiasId = Shader.PropertyToID("_VgShadowBias");
        private static readonly int DepthBiasId = Shader.PropertyToID("_VgShadowDepthBias");
        private static readonly int ViewCountId = Shader.PropertyToID("_VgShadowViewCount");
        private static readonly int CullSignId = Shader.PropertyToID("_VgShadowCullSign");
        private static readonly int MergeTileId = Shader.PropertyToID("_VgShadowMergeTile");
        private static readonly int PageWriteLevelId = Shader.PropertyToID("_LoogaPageWriteLevel");
        private static readonly int PageWriteLevelBitsId = Shader.PropertyToID("_LoogaPageWriteLevelBits");

        // GPU time of the page writes by kind (inside Looga Shadows Page Casters).
        private static readonly ProfilingSampler PageHardwareSampler = new("Looga VG Page Hardware");
        private static readonly ProfilingSampler PageMaskedSampler = new("Looga VG Page Masked");
        private static readonly ProfilingSampler PageBricksSampler = new("Looga VG Page Bricks");

        // The masked page pass of a masked material bin (as VgScene.MaskedShadowPassName for the views).
        private const string MaskedPagesPassName = VgMaterials.MaskedPagesPassName;

        // A view of the last frame, for RecordLastViews (tools and benchmarks).
        private struct ReplayView
        {
            // The index of the view in LoogaShadowCasterViews, and the slot whose lists it uses.
            public int View;
            public int Slot;
            public VgViewParameters Parameters;
            // World to level tile texels (x, y) and stored depth (z).
            public Matrix4x4 Texel;
            public Vector4 CasterBias;
            public bool Persistent;
            public bool Software;
        }

        private readonly ReplayView[] _replay = new ReplayView[MaximumViews];
        private int _replayCount;
        private Vector3 _replayLight;
        private Vector2 _replayDepthBias;

        private readonly VgCameraRenderer _owner;
        private readonly ComputeShader _cullShader;
        private readonly Material _material;
        private readonly int _shadowPass;
        private readonly int _mergePass;
        private readonly int _pagesPass;
        private readonly int _bricksPass;
        private readonly int _pagesBricksPass;
        private readonly MaterialPropertyBlock _brickProperties = new();
        private readonly VgView[] _slots = new VgView[MaximumViews];
        private readonly VgFrameBuffers[] _slotBuffers = new VgFrameBuffers[MaximumViews];
        // The list capacities of each slot. The levels need very different list sizes (a fine level fewer than 100
        // clusters, a coarse level 100,000 or more), so each slot sizes its lists to its own need, and a view uses the
        // slot of its level and kind when it is free (SelectSlot). A capacity stays when its slot is released: the next
        // fill of the slot starts at the size that it needed before.
        private readonly VgCapacity[] _slotCapacities = new VgCapacity[MaximumViews];
        // The shared budget of the slots that fill views use (2026-12-09 memory stage M1b, as the fixed Nanite cluster
        // budget). Their lists keep their size and buffers, so a fill never waits for a grow after a shrink. The budget is
        // twice the maximum list capacity: after a full refill of all cached levels, the fill slots of Kubera World hold
        // about 3.1 M list entries.
        private readonly VgCapacityBudget _fillBudget = new("shadow fill cluster lists");
        private readonly int[] _slotFrames = new int[MaximumViews];
        // The slot of each view of this frame, -1 = the view draws nothing.
        private readonly int[] _viewSlots = new int[MaximumViews];
        // The slots that a view of this frame uses.
        private int _usedSlots;
        private readonly bool[] _viewSoftware = new bool[MaximumViews];
        // The view's clusters go into the static pages (DrawShadowPages), not into the view's target.
        private readonly bool[] _viewPages = new bool[MaximumViews];
        private readonly MaterialPropertyBlock _pageProperties = new();
        private bool _warnedMaskedPages;
        private readonly Plane[] _planes = new Plane[MaximumViews * VgView.MaximumPlanes];
        private readonly MaterialPropertyBlock[] _listProperties = new MaterialPropertyBlock[VgView.HardwareLists];
        private readonly MaterialPropertyBlock _maskedProperties = new();
        private readonly MaterialPropertyBlock[] _mergeProperties = new MaterialPropertyBlock[MaximumViews];

        // The software raster.
        private readonly ComputeShader _rasterShader;
        private readonly bool _softwareSupported;
        private readonly int _resetKernel;
        private readonly int _allocateKernel;
        private readonly int _clearKernel;
        private readonly int _rasterKernel;
        // 2,048 bins (8 MB) to start. The most: all bins of 4 level tiles at 4096 texels (65,536 bins, 256 MB).
        private readonly VgCapacity _poolCapacity = new("shadow raster bins", 2048, 1 << 16, 512);
        private GraphicsBuffer _mask;
        private GraphicsBuffer _binBlocks;
        private GraphicsBuffer _binList;
        private GraphicsBuffer _arguments;
        private GraphicsBuffer _pool;
        private GraphicsBuffer _counter;
        private int _tileSize;
        private int _bins;
        private int _binCount;
        private int _maskStride;
        private int _poolBlocks;
        private bool _counterPending;
        private Action<AsyncGPUReadbackRequest> _onCounter;
        private bool _disposed;

        public VgShadowCaster(VgCameraRenderer owner, ComputeShader cullShader, Material material)
        {
            _owner = owner;
            _cullShader = cullShader;
            _material = material;
            _shadowPass = material != null ? material.FindPass("VgShadowCaster") : -1;
            _mergePass = material != null ? material.FindPass("VgShadowMerge") : -1;
            _pagesPass = material != null ? material.FindPass("VgShadowPages") : -1;
            _bricksPass = material != null ? material.FindPass("VgShadowBricks") : -1;
            _pagesBricksPass = material != null ? material.FindPass("VgShadowPagesBricks") : -1;
            Array.Fill(_viewSlots, -1);
            for (int list = 0; list < _listProperties.Length; list++)
            {
                _listProperties[list] = new MaterialPropertyBlock();
                _listProperties[list].SetInt(ListId, list);
            }
            for (int view = 0; view < MaximumViews; view++)
            {
                _mergeProperties[view] = new MaterialPropertyBlock();
            }
            _rasterShader = Resources.Load<ComputeShader>("LoogaVgShadowRaster");
            if (_rasterShader != null)
            {
                _resetKernel = _rasterShader.FindKernel("VgShadowReset");
                _allocateKernel = _rasterShader.FindKernel("VgShadowAllocate");
                _clearKernel = _rasterShader.FindKernel("VgShadowClear");
                _rasterKernel = _rasterShader.FindKernel("VgShadowRaster");
                _softwareSupported = _mergePass >= 0 && _rasterShader.IsSupported(_rasterKernel);
            }
        }

        /// <summary>The bytes of the shadow buffers by part, for a memory report.</summary>
        public string Describe()
        {
            int slots = 0;
            long views = 0, lists = 0;
            for (int slot = 0; slot < MaximumViews; slot++)
            {
                if (_slots[slot] == null) continue;

                slots++;
                views += _slots[slot].GpuBytes;
                lists += _slotBuffers[slot].GpuBytes;
            }
            long raster = Bytes(_mask) + Bytes(_binBlocks) + Bytes(_binList) + Bytes(_arguments) + Bytes(_counter);
            return $"{slots} view slots: views {views / 1048576.0:F1} MB, lists {lists / 1048576.0:F1} MB; fill budget " +
                $"{_fillBudget.UsedListEntries}/{_fillBudget.ListEntries} cluster, {_fillBudget.UsedBrickEntries}/" +
                $"{_fillBudget.BrickEntries} brick entries; software raster pool {Bytes(_pool) / 1048576.0:F1} MB, bins " +
                $"{raster / 1048576.0:F1} MB";
        }

        /// <summary>The bytes of the GPU buffers of all view slots and of the software raster.</summary>
        public long GpuBytes
        {
            get
            {
                long bytes = Bytes(_mask) + Bytes(_binBlocks) + Bytes(_binList) + Bytes(_arguments) + Bytes(_pool) +
                    Bytes(_counter);
                for (int slot = 0; slot < MaximumViews; slot++)
                {
                    if (_slots[slot] == null) continue;

                    bytes += _slots[slot].GpuBytes + _slotBuffers[slot].GpuBytes;
                }
                return bytes;
            }
        }

        /// <summary>True when the GPU runs the shadow software raster (compute shaders, 32-bit atomics).</summary>
        public bool SoftwareSupported => _softwareSupported;

        /// <summary>The largest list capacity of the view slots in the next frame (the initial capacity without slots).</summary>
        public int LargestListCapacity
        {
            get
            {
                int largest = 0;
                for (int slot = 0; slot < MaximumViews; slot++)
                {
                    if (_slots[slot] != null) largest = Math.Max(largest, _slotCapacities[slot].List);
                }
                return largest > 0 ? largest : _owner.ShadowCapacity.List;
            }
        }

        /// <summary>The pool capacity of the software raster, in bins of 32 x 32 texels.</summary>
        public VgCapacity PoolCapacity => _poolCapacity;

        /// <summary>The bins that the level views of the last read frame asked for (asynchronous readback).</summary>
        public int LastPoolBins { get; private set; }

        /// <summary>The level tile size of the last frame, in texels (0 before the first frame).</summary>
        public int LastTileSize { get; private set; }

        public bool UsesShadowPostPass => false;

        public bool HasShadowCasters(Camera camera)
        {
            VgScene scene = _owner.Scene;
            return _shadowPass >= 0 && _owner.DrawsShadowsFor(camera) && scene.Instances != null &&
                scene.MeshData != null && !scene.IsEmpty;
        }

        public void PrepareShadowViews(CommandBuffer cmd, LoogaShadowCasterViews views)
        {
            Array.Fill(_viewSlots, -1);
            _usedSlots = 0;
            Array.Clear(_viewSoftware, 0, _viewSoftware.Length);
            Array.Clear(_viewPages, 0, _viewPages.Length);
            _replayCount = 0;
            VgScene scene = _owner.Scene;
            if (_shadowPass < 0 || !_owner.DrawsShadowsFor(views.Camera)) return;
            if (scene.Instances == null || scene.MeshData == null || scene.IsEmpty) return;

            // The shadow dynamic set of the wind (VgWind.UpdateDynamic) follows the motion only within this distance.
            scene.Wind.ShadowDistance = views.WindCacheDistance;
            // The ranges with a shadow distance cast only near the camera (VgRangeView.ShadowDistance).
            scene.UpdateRangeShadows(views.Camera.transform.position, Time.renderedFrameCount);
            ReadOnlySpan<Plane> planes = views.Planes;
            planes.Slice(0, Math.Min(planes.Length, _planes.Length)).CopyTo(_planes);
            int frame = Time.renderedFrameCount;
            int atlas = views.AtlasResolution;
            _replayLight = views.LightDirection;
            _replayDepthBias = views.DepthBias;
            LastTileSize = atlas / 2;
            float softwarePixels = Mathf.Min(_owner.ShadowSoftwarePixels, 64f);
            bool software = _softwareSupported && softwarePixels > 0f;
            if (software)
            {
                EnsureRasterBuffers(LastTileSize);
            }
            else
            {
                ReleaseRasterBuffers();
            }
            cmd.BeginSample("Looga VG Shadow Views");
            if (software)
            {
                RecordReset(cmd);
            }
            for (int view = 0; view < views.Count && view < MaximumViews; view++)
            {
                LoogaShadowCasterView shadowView = views[view];
                if (shadowView.TexelSize <= 0f) continue;

                // Virtual geometry instances are static casters: a cached level takes them from its cache. Wind
                // instances of the dynamic set (VgScene.WindDynamicFlag) move: a cached level whose receivers within the
                // wind distance read it must not cache them (LoogaShadowCasterView.WindCached, as the mesh casters), so
                // its cached fills skip them and its dynamic view draws them each frame. Wind instances at rest cache.
                VgWindCasters windCasters = VgWindCasters.All;
                if (!shadowView.StaticCasters)
                {
                    if (!shadowView.DynamicCasters || shadowView.WindCached || scene.Wind.IsEmpty) continue;
                    windCasters = VgWindCasters.Only;
                }
                else if (!shadowView.WindCached && !scene.Wind.IsEmpty)
                {
                    windCasters = VgWindCasters.Without;
                }

                // The cache rects stay on the hardware raster.
                bool viewSoftware = software && !shadowView.Persistent;
                int slotIndex = SelectSlot(shadowView);
                VgView slot = GetSlot(slotIndex, shadowView.Persistent);
                var parameters = new VgViewParameters
                {
                    Camera = views.Camera,
                    LodPosition = Vector3.zero,
                    // Orthographic: the projected error is the world error in texels of the view.
                    PixelsPerUnit = 1f / shadowView.TexelSize,
                    Orthographic = true,
                    ErrorPixels = VgCameraRenderer.GetShadowErrorTexels(_owner.ShadowErrorTexels,
                        _owner.ShadowErrorLimit, shadowView.TexelSize),
                    // The moving casters draw each frame: their cut is coarser (Unreal clamps the Nanite LOD of close
                    // moving foliage in virtual shadow maps). Cached fills keep the full detail.
                    WindErrorPixels = windCasters == VgWindCasters.Only ? VgCameraRenderer.GetShadowErrorTexels(
                        _owner.ShadowErrorTexels * _owner.WindShadowDetailCap, _owner.ShadowErrorLimit,
                        shadowView.TexelSize) : 0f,
                    CullingMatrix = Matrix4x4.identity,
                    // The software list takes clusters of at most this many texels: the selection measures the
                    // cluster box with WorldToShadow (atlas texture coordinates) and half the screen size, so the
                    // screen size is twice the atlas.
                    SoftwarePixels = viewSoftware ? softwarePixels : 0f,
                    SoftwareTriangleArea = _owner.SoftwareTriangleArea,
                    CameraViewProjection = shadowView.WorldToShadow,
                    RasterViewProjection = shadowView.WorldToShadow,
                    Width = viewSoftware ? 2 * atlas : 1,
                    Height = viewSoftware ? 2 * atlas : 1,
                    Occlusion = false,
                    ListCapacities = slot.Capacity,
                    ListCapacity = slot.Capacity.List,
                    DeferredCapacity = 1,
                    BrickCapacity = slot.Capacity.Bricks,
                    PartInstanceCapacity = slot.Capacity.PartInstances,
                    Planes = _planes,
                    PlaneOffset = shadowView.PlaneOffset,
                    PlaneCount = shadowView.PlaneCount,
                    ShadowView = true,
                    WindCasters = windCasters,
                    CoarseCasterPixels = GetCoarseCasterPixels(shadowView.Coarse, windCasters,
                        _owner.CoarseShadowPixels, _owner.CoarseDynamicShadowPixels)
                };
                // A fill view of a GPU-owned page table selects only the casters above its pages to fill.
                LoogaShadowPageMask pageMask = default;
                bool hasPageMask = shadowView.Persistent && views.TryGetPageMask(view, out pageMask);
                if (hasPageMask)
                {
                    parameters.PageMasks = views.PageMasks;
                    parameters.PageRects = views.PageRects;
                    parameters.PageMaskLevel = pageMask.Level;
                    parameters.PageMaskWord = pageMask.Word;
                    parameters.PageMaskFirst = pageMask.FirstPage;
                    parameters.PageMaskWindow = pageMask.WindowPages;
                    parameters.PageMaskRowX = pageMask.RowX;
                    parameters.PageMaskRowY = pageMask.RowY;
                }
                Vector4 rect = shadowView.AtlasRect;
                Matrix4x4 texel = Matrix4x4.Translate(new Vector3(-rect.x * atlas, -rect.y * atlas, 0f)) *
                    Matrix4x4.Scale(new Vector3(atlas, atlas, 1f)) * shadowView.WorldToShadow;
                if (viewSoftware)
                {
                    // The selection marks the bins of the software clusters. The normal inset moves a vertex by up to
                    // |normal bias| along its normal; 2 texels more for the snap.
                    float texelsPerMetre = new Vector3(texel.m00, texel.m01, texel.m02).magnitude;
                    parameters.ShadowMask = _mask;
                    parameters.ShadowMaskWord = view * _maskStride;
                    parameters.ShadowBins = _bins;
                    parameters.ShadowMarkTile = new Vector4(rect.x * atlas, rect.y * atlas,
                        Mathf.Abs(shadowView.CasterBias.y) * texelsPerMetre + 2f, LastTileSize - 1);
                    _mergeProperties[view].SetVector(MergeTileId, new Vector4(rect.x * atlas, rect.y * atlas,
                        LastTileSize, view * _binCount * 2));
                }
                slot.RecordMain(cmd, scene, parameters);
                if (scene.BrickMeshCount > 0)
                {
                    slot.PrepareBrickBins(cmd, scene);
                    slot.RecordBrickIndexedArguments(cmd);
                }
                // A fill view's clusters stay in the level cache: a fill that overflowed its lists draws its pages to
                // fill again (a GPU-owned page table), else its level.
                slot.RedrawOnOverflow = shadowView.Persistent;
                slot.ShadowLevel = shadowView.Persistent ? shadowView.Level : -1;
                slot.HasShadowPages = hasPageMask;
                slot.ShadowPages = pageMask;
                _owner.RequestStatistics(cmd, slot);
                _replay[_replayCount++] = new ReplayView
                {
                    View = view,
                    Slot = slotIndex,
                    Parameters = parameters,
                    Texel = texel,
                    CasterBias = shadowView.CasterBias,
                    Persistent = shadowView.Persistent,
                    Software = viewSoftware
                };
                _viewSlots[view] = slotIndex;
                _viewSoftware[view] = viewSoftware;
                // A fill view of a page write frame (all levels paged) goes into the static pages.
                _viewPages[view] = views.PageWrites && shadowView.Persistent && _pagesPass >= 0;
                _slotFrames[slotIndex] = frame;
            }
            if (software)
            {
                RecordAllocate(cmd);
                for (int index = 0; index < _replayCount; index++)
                {
                    ReplayView view = _replay[index];
                    if (!view.Software) continue;

                    RecordRaster(cmd, _slots[view.Slot], view.View, view.Texel, view.CasterBias, _replayLight,
                        _replayDepthBias);
                }
                RequestCounter(cmd);
            }
            cmd.EndSample("Looga VG Shadow Views");
            ReleaseUnusedSlots(frame);
        }

        public void DrawShadowView(RasterCommandBuffer cmd, LoogaShadowCasterViews views, int view,
            LoogaShadowCasterPass pass)
        {
            if (pass != LoogaShadowCasterPass.Main || view < 0 || view >= MaximumViews) return;

            int slotIndex = _viewSlots[view];
            if (slotIndex < 0 || _viewPages[view]) return;

            VgView slot = _slots[slotIndex];
            if (_viewSoftware[view])
            {
                // The merged depths already carry the bias.
                cmd.SetGlobalDepthBias(0f, 0f);
                cmd.SetGlobalBuffer(BinListId, _binList);
                cmd.SetGlobalBuffer(PoolId, _pool);
                cmd.DrawProceduralIndirect(Matrix4x4.identity, _material, _mergePass, MeshTopology.Triangles,
                    _arguments, view * ArgumentWords * 4, _mergeProperties[view]);
                cmd.SetGlobalDepthBias(views.DepthBias.x, views.DepthBias.y);
            }
            slot.BindForShadowDraws(cmd, _owner.Scene);
            for (int bin = 0; bin < VgView.HardwareLists; bin++)
            {
                cmd.DrawProceduralIndirect(Matrix4x4.identity, _material, _shadowPass, MeshTopology.Triangles,
                    slot.DrawArguments, VgView.ListArgumentsOffset(bin), _listProperties[bin]);
            }
            DrawMaskedBins(cmd, _owner.Scene, slot);
            if (DrawsBricks(slot, _bricksPass))
            {
                if (SetBrickDraw(slot, _brickProperties))
                {
                    cmd.DrawProceduralIndirect(BrickIndices(), Matrix4x4.identity, _material, _bricksPass,
                        MeshTopology.Triangles, slot.BrickIndexedArguments, 0, _brickProperties);
                }
                else
                {
                    cmd.DrawProceduralIndirect(Matrix4x4.identity, _material, _bricksPass, MeshTopology.Triangles,
                        slot.DrawArguments, VgView.ListArgumentsOffset(slot.BrickList(0)), _brickProperties);
                }
            }
        }

        // The index buffer of the indexed brick draw: each brick slot of a voxel cluster has 8 corner vertices (slot x 8 +
        // corner) and 36 indices, so the vertex function runs about once for each corner (LoogaVgShadowBricks.hlsl).
        private GraphicsBuffer BrickIndices()
        {
            return _brickIndices ??= CreateBrickIndices();
        }

        // A new index buffer of the indexed brick draw (the caller releases it). Internal for the tests.
        internal static GraphicsBuffer CreateBrickIndices()
        {
            var indices = new ushort[VgMeshData.MaximumClusterBricks * BoxCorners.Length];
            for (int brick = 0; brick < VgMeshData.MaximumClusterBricks; brick++)
            {
                for (int index = 0; index < BoxCorners.Length; index++)
                {
                    indices[brick * BoxCorners.Length + index] = (ushort)(brick * 8 + BoxCorners[index]);
                }
            }
            var buffer = new GraphicsBuffer(GraphicsBuffer.Target.Index, indices.Length, 2)
            {
                name = "Looga VG Brick Shadow Indices"
            };
            buffer.SetData(indices);
            return buffer;
        }

        // True when a shadow view draws its bricks: one draw for every material bin (occupied voxels are solid). Not without
        // the pass, without bricks in the scene or before the view prepared its bins (PrepareBrickBins).
        private bool DrawsBricks(VgView slot, int pass)
        {
            return pass >= 0 && _owner.Scene.BrickMeshCount > 0 && slot.BrickBinFlags != null;
        }

        /// <summary>
        /// The smallest estimated footprint of an instance in a shadow view, in texels (twice its bounds radius); a
        /// smaller instance draws nothing in the view. Unreal draws small instances only into the virtual shadow pages
        /// that screen pixels ask for at that resolution (VirtualShadowMapPageOverlap.ush IsDetailGeometry): they stay
        /// out of coarse pages under r.Shadow.Virtual.CoarsePagePixelThresholdStatic (cached, default 1) and
        /// ...DynamicNanite (moving, default 4). Here the coarse pages are the coarsest levels, which keep their whole
        /// window without screen requests (LoogaShadowCasterView.Coarse): their fills take the static threshold, their
        /// dynamic wind views the dynamic one. The finer levels hold only the pages that the screen reads and keep every
        /// instance. 0 = no culling.
        /// </summary>
        internal static float GetCoarseCasterPixels(bool coarse, VgWindCasters windCasters, float staticPixels,
            float dynamicPixels)
        {
            if (!coarse || !VgCameraRenderer.AllowCoarseCasterCulling) return 0f;
            return windCasters == VgWindCasters.Only ? dynamicPixels : staticPixels;
        }

        // The properties of the brick draw (LoogaVgShadowBricks.hlsl). True for the indexed draw (the view wrote its
        // indexed arguments this frame, RecordBrickIndexedArguments). Internal for the tests.
        internal static bool SetBrickDraw(VgView slot, MaterialPropertyBlock properties)
        {
            bool indexed = slot.BrickIndexedArguments != null;
            properties.SetInt(ListId, slot.BrickList(0));
            properties.SetInt(BrickIndexedId, indexed ? 1 : 0);
            return indexed;
        }

        // The masked list of a shadow view (list 4) once for each masked material bin and size region, with the bin
        // material's pass VgShadowCasterMasked (VgCameraRenderer.DrawMaskedBins).
        private void DrawMaskedBins(RasterCommandBuffer cmd, VgScene scene, VgView slot)
        {
            if (scene.MaskedBinCount == 0) return;

            int list = VgView.PassLists;
            _maskedProperties.SetInt(ListId, list);
            for (int bin = 0; bin < scene.MaterialBinSlots; bin++)
            {
                if (!scene.IsMaskedBin(bin)) continue;

                Material material = scene.GetMaterialBin(bin);
                int pass = material.FindPass(VgScene.MaskedShadowPassName);
                if (pass < 0) continue;

                _maskedProperties.SetInt(MaskedBinId, bin);
                for (int region = 0; region < VgView.MaskedBins; region++)
                {
                    GraphicsBuffer arguments = slot.MaskedDrawArguments(_maskedProperties, 0, region, bin,
                        out int offset);
                    if (arguments == null) continue;

                    cmd.DrawProceduralIndirect(Matrix4x4.identity, material, pass, MeshTopology.Triangles, arguments,
                        offset, _maskedProperties);
                }
            }
        }

        public void PrepareShadowPostViews(CommandBuffer cmd, LoogaShadowCasterViews views,
            RenderTargetIdentifier atlas)
        {
        }

        /// <summary>
        /// Draws the clusters of this frame's fill views into the static pages of their levels: the hardware lists with
        /// the VgShadowPages pass, the masked list with the VgShadowPagesMasked pass of each masked material bin. Looga
        /// Shadows bound the page write state (pool, lookup of the refilled pages, per-level transforms and bias).
        /// </summary>
        public void DrawShadowPages(CommandBuffer cmd, LoogaShadowPageTarget target)
        {
            if (!target.Views.PageWrites || _pagesPass < 0) return;

            VgScene scene = _owner.Scene;
            for (int index = 0; index < _replayCount; index++)
            {
                int view = _replay[index].View;
                VgView slot = _slots[_replay[index].Slot];
                if (!_viewPages[view] || slot == null) continue;

                slot.BindForShadowDraws(cmd, scene);
                _pageProperties.SetInt(PageWriteLevelId, target.Views[view].Level);
                _pageProperties.SetInt(PageWriteLevelBitsId, 0);
                using (new ProfilingScope(cmd, PageHardwareSampler))
                {
                    for (int list = 0; list < VgView.HardwareLists; list++)
                    {
                        _pageProperties.SetInt(ListId, list);
                        cmd.DrawProceduralIndirect(Matrix4x4.identity, _material, _pagesPass, MeshTopology.Triangles,
                            slot.DrawArguments, VgView.ListArgumentsOffset(list), _pageProperties);
                    }
                }
                if (scene.MaskedBinCount > 0)
                {
                    WarnMaskedPages(scene);
                    using var maskedScope = new ProfilingScope(cmd, PageMaskedSampler);
                    VgCameraRenderer.DrawMaskedBins(cmd, scene, _pageProperties, MaskedPagesPassName, slot,
                        VgView.PassLists, 0);
                }
                _brickProperties.SetInt(PageWriteLevelId, target.Views[view].Level);
                _brickProperties.SetInt(PageWriteLevelBitsId, 0);
                if (DrawsBricks(slot, _pagesBricksPass))
                {
                    using var bricksScope = new ProfilingScope(cmd, PageBricksSampler);
                    if (SetBrickDraw(slot, _brickProperties))
                    {
                        cmd.DrawProceduralIndirect(BrickIndices(), Matrix4x4.identity, _material, _pagesBricksPass,
                            MeshTopology.Triangles, slot.BrickIndexedArguments, 0, _brickProperties);
                    }
                    else
                    {
                        cmd.DrawProceduralIndirect(Matrix4x4.identity, _material, _pagesBricksPass,
                            MeshTopology.Triangles, slot.DrawArguments, VgView.ListArgumentsOffset(slot.BrickList(0)),
                            _brickProperties);
                    }
                }
            }
        }

        // A masked material without the page pass casts no shadow into the pages: warn one time.
        private void WarnMaskedPages(VgScene scene)
        {
            if (_warnedMaskedPages) return;

            for (int bin = 0; bin < scene.MaterialBinSlots; bin++)
            {
                if (!scene.IsMaskedBin(bin)) continue;

                Material material = scene.GetMaterialBin(bin);
                if (material.FindPass(MaskedPagesPassName) >= 0) continue;

                _warnedMaskedPages = true;
                Debug.LogWarning($"Looga virtual geometry: the masked material {material.name} ({material.shader.name}) " +
                    $"has no {MaskedPagesPassName} pass, so it casts no shadow into the virtual shadow pages.");
                return;
            }
        }

        /// <summary>
        /// Records the level views of the last frame again (the cache rects are left out): the selection and the
        /// software raster with select, and with draw a clear of the depth target, the merge and the caster draws, each
        /// view mapped onto the whole target. Returns the number of level views. The planes of the last frame stay
        /// valid until the next frame.
        /// </summary>
        public int RecordLastViews(CommandBuffer cmd, RenderTargetIdentifier depth, bool select, bool draw)
        {
            int count = 0;
            VgScene scene = _owner.Scene;
            bool anySoftware = false;
            for (int index = 0; index < _replayCount; index++)
            {
                ReplayView view = _replay[index];
                if (view.Persistent || _slots[view.Slot] == null) continue;

                count++;
                anySoftware |= view.Software && _pool != null;
            }
            if (cmd == null || (!select && !draw)) return count;

            if (select)
            {
                if (anySoftware)
                {
                    RecordReset(cmd);
                }
                for (int index = 0; index < _replayCount; index++)
                {
                    ReplayView view = _replay[index];
                    if (view.Persistent || _slots[view.Slot] == null) continue;

                    _slots[view.Slot].RecordMain(cmd, scene, view.Parameters);
                }
                if (anySoftware)
                {
                    RecordAllocate(cmd);
                    for (int index = 0; index < _replayCount; index++)
                    {
                        ReplayView view = _replay[index];
                        if (view.Persistent || !view.Software || _slots[view.Slot] == null) continue;

                        RecordRaster(cmd, _slots[view.Slot], view.View, view.Texel, view.CasterBias, _replayLight,
                            _replayDepthBias);
                    }
                }
            }
            if (!draw) return count;

            for (int index = 0; index < _replayCount; index++)
            {
                ReplayView view = _replay[index];
                VgView slot = _slots[view.Slot];
                if (view.Persistent || slot == null) continue;

                bool software = view.Software && _pool != null;

                // Tile texels and stored depth to OpenGL clip space; Unity converts it for the render target.
                Matrix4x4 clip = Matrix4x4.identity;
                clip.m00 = 2f / LastTileSize;
                clip.m03 = -1f;
                clip.m11 = 2f / LastTileSize;
                clip.m13 = -1f;
                clip.m22 = -2f;
                clip.m23 = 1f;
                cmd.SetRenderTarget(depth);
                cmd.ClearRenderTarget(true, false, Color.clear, 1f);
                cmd.SetViewProjectionMatrices(Matrix4x4.identity, clip * view.Texel);
                if (software)
                {
                    var properties = new MaterialPropertyBlock();
                    properties.SetVector(MergeTileId, new Vector4(0f, 0f, LastTileSize, view.View * _binCount * 2));
                    cmd.SetGlobalDepthBias(0f, 0f);
                    cmd.SetGlobalBuffer(BinListId, _binList);
                    cmd.SetGlobalBuffer(PoolId, _pool);
                    cmd.DrawProceduralIndirect(Matrix4x4.identity, _material, _mergePass, MeshTopology.Triangles,
                        _arguments, view.View * ArgumentWords * 4, properties);
                }
                cmd.SetGlobalVector(ShadowBiasId, view.CasterBias);
                cmd.SetGlobalVector(LightDirectionId, _replayLight);
                cmd.SetGlobalDepthBias(_replayDepthBias.x, _replayDepthBias.y);
                slot.BindForShadowDraws(cmd, scene);
                for (int bin = 0; bin < VgView.HardwareLists; bin++)
                {
                    cmd.DrawProceduralIndirect(Matrix4x4.identity, _material, _shadowPass, MeshTopology.Triangles,
                        slot.DrawArguments, VgView.ListArgumentsOffset(bin), _listProperties[bin]);
                }
                if (scene.MaskedBinCount > 0)
                {
                    VgCameraRenderer.DrawMaskedBins(cmd, scene, _maskedProperties, VgScene.MaskedShadowPassName,
                        slot, VgView.PassLists, 0);
                }
                cmd.SetGlobalDepthBias(0f, 0f);
            }
            return count;
        }

        public void Dispose()
        {
            _disposed = true;
            for (int slot = 0; slot < MaximumViews; slot++)
            {
                ReleaseSlot(slot);
            }
            ReleaseRasterBuffers();
            _brickIndices?.Release();
            _brickIndices = null;
        }

        #region Software Raster
        // Before the selections of the frame: empty bin masks and arguments of all view slots, no blocks asked.
        private void RecordReset(CommandBuffer cmd)
        {
            ComputeShader shader = _rasterShader;
            SetFrameParameters(cmd);
            cmd.SetComputeBufferParam(shader, _resetKernel, MaskId, _mask);
            cmd.SetComputeBufferParam(shader, _resetKernel, ArgumentsId, _arguments);
            cmd.SetComputeBufferParam(shader, _resetKernel, CounterId, _counter);
            cmd.DispatchCompute(shader, _resetKernel, (MaximumViews * _maskStride + 63) / 64, 1, 1);
        }

        // After the selections of the frame: a block for each marked bin of each view, then the clear of the blocks.
        private void RecordAllocate(CommandBuffer cmd)
        {
            ComputeShader shader = _rasterShader;
            SetFrameParameters(cmd);
            cmd.SetComputeBufferParam(shader, _allocateKernel, MaskId, _mask);
            cmd.SetComputeBufferParam(shader, _allocateKernel, CounterId, _counter);
            cmd.SetComputeBufferParam(shader, _allocateKernel, ArgumentsId, _arguments);
            cmd.SetComputeBufferParam(shader, _allocateKernel, BinListId, _binList);
            cmd.SetComputeBufferParam(shader, _allocateKernel, BinBlocksId, _binBlocks);
            cmd.DispatchCompute(shader, _allocateKernel, (MaximumViews * _binCount + 63) / 64, 1, 1);

            cmd.SetComputeBufferParam(shader, _clearKernel, PoolId, _pool);
            cmd.DispatchCompute(shader, _clearKernel, _arguments, MaximumViews * ArgumentWords * 4);
        }

        private void SetFrameParameters(CommandBuffer cmd)
        {
            ComputeShader shader = _rasterShader;
            cmd.SetComputeIntParam(shader, ViewCountId, MaximumViews);
            cmd.SetComputeIntParam(shader, BinsId, _bins);
            cmd.SetComputeIntParam(shader, BinCountId, _binCount);
            cmd.SetComputeIntParam(shader, MaskStrideId, _maskStride);
            cmd.SetComputeIntParam(shader, BlockCapacityId, Math.Min(_poolBlocks, MaximumClearGroups));
        }

        // The software raster of the software list of a level view into the blocks of its bins.
        private void RecordRaster(CommandBuffer cmd, VgView slot, int view, Matrix4x4 texel, Vector4 casterBias,
            Vector3 light, Vector2 depthBias)
        {
            VgScene scene = _owner.Scene;
            ComputeShader shader = _rasterShader;
            SetFrameParameters(cmd);
            cmd.SetComputeIntParam(shader, ViewId, view);
            cmd.SetComputeIntParam(shader, TileSizeId, _tileSize);
            cmd.SetComputeMatrixParam(shader, TexelMatrixId, texel);
            cmd.SetComputeVectorParam(shader, LightId, light);
            cmd.SetComputeVectorParam(shader, CasterBiasId, casterBias);
            cmd.SetComputeVectorParam(shader, DepthBiasId, depthBias);
            // Rows as stored: a front face has a negative texel area.
            cmd.SetComputeFloatParam(shader, CullSignId, -1f);
            // The list layout of the slot (each list has its own capacity).
            slot.SetListLayout(cmd, shader);
            cmd.SetComputeIntParam(shader, RasterListId, VgView.PassLists - 1);
            // VgFinish writes the software raster dispatch of the main pass at byte 12 of the select arguments.
            cmd.SetComputeIntParam(shader, RasterDispatchOffsetId, 12);
            BindCluster(cmd, _rasterKernel, slot, scene);
            cmd.SetComputeBufferParam(shader, _rasterKernel, BinBlocksId, _binBlocks);
            cmd.SetComputeBufferParam(shader, _rasterKernel, PoolId, _pool);
            cmd.DispatchCompute(shader, _rasterKernel, slot.SelectArguments, 12);
        }

        private void BindCluster(CommandBuffer cmd, int kernel, VgView slot, VgScene scene)
        {
            ComputeShader shader = _rasterShader;
            scene.Wind.Bind(cmd, shader, kernel);
            cmd.SetComputeBufferParam(shader, kernel, MeshRowsId, scene.MeshData);
            cmd.SetComputeBufferParam(shader, kernel, MeshTableRowsId, scene.MeshTable);
            scene.BindInstances(cmd, shader, kernel);
            cmd.SetComputeBufferParam(shader, kernel, VisibleId, slot.Visible);
            cmd.SetComputeBufferParam(shader, kernel, DrawArgumentsId, slot.DrawArguments);
            cmd.SetComputeBufferParam(shader, kernel, SelectArgumentsId, slot.SelectArguments);
        }

        // Reads the bins that the level views of the frame asked for (one request at a time). The pool grows or shrinks
        // for the next frames.
        private void RequestCounter(CommandBuffer cmd)
        {
            if (_counterPending || !SystemInfo.supportsAsyncGPUReadback) return;

            _counterPending = true;
            _onCounter ??= OnCounterReadback;
            cmd.RequestAsyncReadback(_counter, _onCounter);
        }

        private void OnCounterReadback(AsyncGPUReadbackRequest request)
        {
            _counterPending = false;
            if (_disposed || request.hasError) return;

            NativeArray<uint> words = request.GetData<uint>();
            LastPoolBins = (int)Math.Min(words[0], int.MaxValue);
            _poolCapacity.Update(LastPoolBins, 0);
        }

        // The per-view tables for the tile size, and the pool for its capacity.
        private void EnsureRasterBuffers(int tileSize)
        {
            if (_mask == null || _tileSize != tileSize)
            {
                ReleaseTables();
                _tileSize = tileSize;
                _bins = (tileSize + BinSize - 1) / BinSize;
                _binCount = _bins * _bins;
                _maskStride = (_binCount + 31) / 32;
                _mask = new GraphicsBuffer(GraphicsBuffer.Target.Raw, MaximumViews * _maskStride, 4)
                {
                    name = "Looga VG Shadow Bin Mask"
                };
                _binBlocks = new GraphicsBuffer(GraphicsBuffer.Target.Raw, MaximumViews * _binCount, 4)
                {
                    name = "Looga VG Shadow Bin Blocks"
                };
                _binList = new GraphicsBuffer(GraphicsBuffer.Target.Raw, MaximumViews * _binCount * 2, 4)
                {
                    name = "Looga VG Shadow Bin List"
                };
                // The arguments of each view slot, then the clear dispatch of the frame.
                _arguments = new GraphicsBuffer(GraphicsBuffer.Target.Raw | GraphicsBuffer.Target.IndirectArguments,
                    (MaximumViews + 1) * ArgumentWords, 4) { name = "Looga VG Shadow Raster Arguments" };
                _counter = new GraphicsBuffer(GraphicsBuffer.Target.Raw, 4, 4) { name = "Looga VG Shadow Raster Counter" };
            }
            int blocks = _poolCapacity.List;
            if (_pool != null && _poolBlocks == blocks) return;

            _pool?.Release();
            _poolBlocks = blocks;
            _pool = new GraphicsBuffer(GraphicsBuffer.Target.Raw, blocks * BlockWords, 4) { name = "Looga VG Shadow Bin Pool" };
        }

        private void ReleaseRasterBuffers()
        {
            ReleaseTables();
            _pool?.Release();
            _pool = null;
            _poolBlocks = 0;
        }

        private void ReleaseTables()
        {
            _mask?.Release();
            _binBlocks?.Release();
            _binList?.Release();
            _arguments?.Release();
            _counter?.Release();
            _mask = null;
            _binBlocks = null;
            _binList = null;
            _arguments = null;
            _counter = null;
            _tileSize = 0;
        }
        #endregion

        #region Slots
        // The slot of the view's level: a fill view takes the slot of its level, a level view the slot of its level from
        // the end. Then a slot keeps the lists of one level while other levels start and stop filling. When two views
        // of the frame want the same slot, the second takes the first free slot (there is a slot for each view).
        private int SelectSlot(in LoogaShadowCasterView view)
        {
            int level = Math.Clamp(view.Level, 0, MaximumViews - 1);
            int slot = view.Persistent ? level : MaximumViews - 1 - level;
            if ((_usedSlots & (1 << slot)) != 0)
            {
                slot = 0;
                while ((_usedSlots & (1 << slot)) != 0) slot++;
            }
            _usedSlots |= 1 << slot;
            return slot;
        }

        // fill: a fill view uses the slot, so the slot joins the fill budget (and stays in it).
        private VgView GetSlot(int slot, bool fill)
        {
            // The capacity settings of the renderer apply to every slot. The setters do nothing without a change.
            VgCapacity settings = _owner.ShadowCapacity;
            // A shadow view has 4 pass lists and 1 masked list, each with its own capacity.
            VgCapacity capacity = _slotCapacities[slot] ??= new VgCapacity("shadow cluster lists", settings.Initial,
                settings.Maximum, settings.Minimum, VgView.PassLists + 1);
            capacity.Maximum = settings.Maximum;
            capacity.Initial = settings.Initial;
            capacity.Minimum = settings.Minimum;
            _fillBudget.SetLimits(2 * settings.Maximum,
                2 * Math.Max(settings.Maximum, VgFrameBuffers.MaximumBrickCapacity));
            if (fill && capacity.ShrinksOverTime)
            {
                _fillBudget.Add(capacity);
            }
            if (_slots[slot] != null) return _slots[slot];

            _slotBuffers[slot] = new VgFrameBuffers(VgView.PassLists);
            _slots[slot] = new VgView(_slotBuffers[slot], capacity, _cullShader, null, null);
            return _slots[slot];
        }

        // A slot with a readback that did not complete waits for it. A slot of the fill budget keeps its buffers. It
        // releases them only when the budget made its lists smaller and no view uses it: the next use makes them smaller.
        private void ReleaseUnusedSlots(int frame)
        {
            for (int slot = 0; slot < MaximumViews; slot++)
            {
                if (_slots[slot] == null || _slots[slot].StatisticsPending) continue;

                VgCapacity capacity = _slotCapacities[slot];
                bool release = capacity.ShrinksOverTime
                    ? frame - _slotFrames[slot] >= UnusedSlotFrames
                    : _slotFrames[slot] != frame && HoldsMoreThan(_slotBuffers[slot], capacity);
                if (release)
                {
                    ReleaseSlot(slot);
                }
            }
        }

        // True when the buffers of a slot are larger than its capacities (the budget made them smaller).
        private static bool HoldsMoreThan(VgFrameBuffers buffers, VgCapacity capacity)
        {
            if (!VgFrameBuffers.PerListCapacities)
            {
                return buffers.ListCapacity > capacity.List || buffers.BrickCapacity > capacity.Bricks;
            }

            ReadOnlySpan<int> lists = capacity.Lists;
            for (int list = 0; list < lists.Length; list++)
            {
                if (buffers.GetListCapacity(list) > lists[list]) return true;
            }
            return buffers.BrickCapacity > capacity.Bricks;
        }

        private void ReleaseSlot(int slot)
        {
            _slots[slot]?.Dispose();
            _slotBuffers[slot]?.Dispose();
            _slots[slot] = null;
            _slotBuffers[slot] = null;
        }

        private static long Bytes(GraphicsBuffer buffer)
        {
            return buffer == null ? 0L : (long)buffer.count * buffer.stride;
        }
        #endregion
    }
}
