using System;
using LoogaSoft.Instancing;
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
    /// With <see cref="LoogaShadowCasterViews.DynamicPageMarks"/>, the moving casters of the level views go into the pages too:
    /// the selection marks the pages under the clusters, Looga Shadows gives them dynamic pages, and the second
    /// <see cref="DrawShadowPages"/> draws there. The small clusters take the software raster straight into the pages
    /// (VgShadowRasterPages): no bins, no clear and no merge.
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
        // The smallest hierarchy lists of a view while the shadows of a fast camera can stand still (HoldShadowsWhenFast). When the
        // camera slows down, the stored pages under a large tree draw again in one frame (Kubera World 2026-12-24: 85,000 candidates).
        // A list that shrank before loses them for three frames.
        private const int HoldNodes = 1 << 15;
        private const int HoldCandidates = 1 << 18;

        // The software raster: bins of 32 x 32 texels, one block of 1,024 words per bin in the pool.
        // The clear dispatch has one group for each block: a dispatch has at most 65,535 groups on an axis.
        private const int MaximumClearGroups = 65535;
        private const int BinSize = 32;
        private const int BlockWords = BinSize * BinSize;
        private const int ArgumentWords = 8;

        private static readonly int ListId = Shader.PropertyToID("_VgList");
        private static readonly int BrickDepthTestId = Shader.PropertyToID("_VgShadowBrickDepthTest");
        private static readonly int WindShadowFadeId = Shader.PropertyToID("_VgWindShadowFade");
        private static readonly int PlantShadowFadeId = Shader.PropertyToID("_VgPlantShadowFade");
        private static readonly int ShadowSplitId = Shader.PropertyToID("_VgShadowSplit");
        // The plant shadow fade mode of the last views (VgCameraRenderer.PlantShadowMode); -1 before the first.
        private int _plantShadowMode = -1;
        private float _plantShadowLead;
        // The finest texel size of the coarse shadow levels that the last views had.
        private float _coarseTexel = float.PositiveInfinity;
        private static readonly int BrickIndexedId = Shader.PropertyToID("_VgBrickIndexed");
        private static readonly int BrickGroupsId = Shader.PropertyToID("_VgBrickGroups");
        private static readonly int BrickGroupCapacityId = Shader.PropertyToID("_VgBrickGroupCapacity");
        private static readonly int BrickSetupsId = Shader.PropertyToID("_VgBrickSetups");
        private static readonly int BrickSetupCapacityId = Shader.PropertyToID("_VgBrickSetupCapacity");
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
        private static readonly int PageLookupId = Shader.PropertyToID("_VgShadowPageLookup");
        private static readonly int PagePoolId = Shader.PropertyToID("_VgShadowPagePool");
        private static readonly int PageWindowId = Shader.PropertyToID("_VgShadowPageWindow");
        private static readonly int PageWriteLevelId = Shader.PropertyToID("_LoogaPageWriteLevel");
        private static readonly int PageWriteLevelBitsId = Shader.PropertyToID("_LoogaPageWriteLevelBits");

        // GPU time of the page writes by kind (inside Looga Shadows Page Casters).
        private static readonly ProfilingSampler ViewsSampler = new("Looga VG Shadow Views");
        private static readonly ProfilingSampler PageHardwareSampler = new("Looga VG Page Hardware");
        private static readonly ProfilingSampler PageMaskedSampler = new("Looga VG Page Masked");
        private static readonly ProfilingSampler PageBricksSampler = new("Looga VG Page Bricks");
        private static readonly ProfilingSampler PageSoftwareSampler = new("Looga VG Page Software");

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
            // The view draws into the dynamic pages. Its small clusters are in the software list. PageTexel: the global level
            // texel of its tile texel (0, 0).
            public bool DynamicPages;
            public Vector2Int PageTexel;
        }

        private readonly ReplayView[] _replay = new ReplayView[MaximumViews];
        private int _replayCount;
        private Vector3 _replayLight;
        private Vector2 _replayDepthBias;

        // The dynamic wind views of a frame whose selections RecordJointViews records: their slots and parameters, and
        // their index in the joint traversal (-1: no instances to select, AloneJointIndex: selected alone).
        private const int AloneJointIndex = -2;
        private readonly VgView.JointHierarchy _joint = new();
        private readonly int[] _jointSlots = new int[MaximumViews];
        private readonly int[] _jointIndices = new int[MaximumViews];
        private readonly bool[] _jointSetups = new bool[MaximumViews];
        private readonly VgViewParameters[] _jointParameters = new VgViewParameters[MaximumViews];
        private readonly VgView[] _jointViews = new VgView[VgView.MaximumJointViews];
        private readonly VgViewParameters[] _jointViewParameters = new VgViewParameters[VgView.MaximumJointViews];
        private int _jointCount;

        // The fill budget in lists of the maximum capacity. A world load or a jump of the camera fills all cached levels in
        // one frame, and together they must fit: a level that loses clusters keeps shadows without these casters until a
        // retry (VgFillRetries). In Kubera World all levels need 4.8 M entries with a high sun and 6.3 M with a sun at 22 degrees.
        // Two lists (4.2 M) lost the leaf cards of some trees for 10 to 20 seconds, or until the next redraw. An entry has 12
        // bytes: only the entries that the levels need take memory. Internal for comparisons.
        internal static int FillBudgetLists = 5;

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
        // budget). Their lists keep their size and buffers, so a fill never waits for a grow after a shrink. The size
        // of the budget: FillBudgetLists.
        private readonly VgCapacityBudget _fillBudget = new("shadow fill cluster lists");
        private readonly int[] _slotFrames = new int[MaximumViews];
        // The slot of each view of this frame, -1 = the view draws nothing.
        private readonly int[] _viewSlots = new int[MaximumViews];
        // The slots that a view of this frame uses.
        private int _usedSlots;
        // The last frame that prepared shadow views, and true while a slot or a shared buffer can hold memory.
        private int _preparedFrame;
        private bool _holdsBuffers;
        private readonly bool[] _viewSoftware = new bool[MaximumViews];
        // The view's clusters go into the static pages (DrawShadowPages), not into the view's target.
        private readonly bool[] _viewPages = new bool[MaximumViews];
        // The view's clusters go into the dynamic pages (DrawShadowPages with LoogaShadowPageTarget.Dynamic).
        private readonly bool[] _viewDynamicPages = new bool[MaximumViews];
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
        private readonly int _rasterPagesKernel = -1;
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
                if (_rasterShader.HasKernel("VgShadowRasterPages"))
                {
                    int kernel = _rasterShader.FindKernel("VgShadowRasterPages");
                    _rasterPagesKernel = _rasterShader.IsSupported(kernel) ? kernel : -1;
                }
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

        /// <summary>The ranges in the plant shadow dynamic set in the last views (VgScene.UpdatePlantShadowFade).</summary>
        public int LastPlantShadowDynamic { get; private set; }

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
            Array.Clear(_viewDynamicPages, 0, _viewDynamicPages.Length);
            _replayCount = 0;
            VgScene scene = _owner.Scene;
            if (_shadowPass < 0 || !_owner.DrawsShadowsFor(views.Camera)) return;
            if (scene.Instances == null || scene.MeshData == null || scene.IsEmpty) return;

            // The shadow dynamic set of the wind (VgWind.UpdateDynamic) follows the motion only within this distance.
            // With the matched wind distance, the range slots already rest past the distance of the plants, so their shadows need
            // no fade of their own, except with a shorter shadow distance.
            float windDistance = VgWind.MatchShadowDistance ? VgWind.ActivePlantShadowDistance : views.WindCacheDistance;
            bool fadesRanges = !VgWind.MatchShadowDistance || VgWind.UsesPlantShadowDistance;
            scene.Wind.ShadowDistance = windDistance;
            // The levels whose receivers within the largest wind distance read them draw the moving plants each frame.
            LoogaShadowRendererFeature.MatchedWindDistance = VgWind.MatchShadowDistance ? VgWind.LargestShadowDistance : 0f;
            // The range wind of the shadow casters fades out toward that distance (LoogaVgWindShadowFade.hlsl).
            Vector3 camera = views.Camera.transform.position;
            cmd.SetGlobalVector(WindShadowFadeId, new Vector4(camera.x, camera.y, camera.z, fadesRanges ? windDistance : 0f));
            // The ranges with a shadow distance cast only near the camera (VgRangeView.ShadowDistance).
            scene.UpdateRangeShadows(camera, Time.renderedFrameCount);
            scene.UpdateInstanceShadows(camera, Time.renderedFrameCount);
            // The shadows of the range slots end, or also thin, with the plant fade (LoogaVgPlantFade.hlsl): a mode change
            // refills all their cached pages, a camera move the pages of the ranges whose fade changed.
            int plantShadowMode = VgCameraRenderer.PlantShadowMode;
            cmd.SetGlobalVector(PlantShadowFadeId, new Vector4(camera.x, camera.y, camera.z, plantShadowMode));
            bool storedFade = plantShadowMode != 0 && VgCameraRenderer.StoredPlantShadowFade;
            int fadeKey = plantShadowMode | (storedFade ? 4 : 0);
            float fadeLead = storedFade ? Mathf.Max(0f, VgCameraRenderer.StoredPlantShadowLead) : 0f;
            if (fadeKey != _plantShadowMode || fadeLead != _plantShadowLead)
            {
                if (_plantShadowMode >= 0) scene.ReportPlantShadowRanges();
                _plantShadowMode = fadeKey;
                _plantShadowLead = fadeLead;
            }
            // The finest texel size of the coarse levels: a range that joins, leaves or moves its split refills only the
            // levels where it casts. A cached coarse level is not in the views of a frame that does not fill it: keep the size.
            float coarseTexel = float.PositiveInfinity;
            for (int view = 0; view < views.Count; view++)
            {
                if (views[view].Coarse && views[view].TexelSize > 0f) coarseTexel = Mathf.Min(coarseTexel, views[view].TexelSize);
            }
            if (!float.IsPositiveInfinity(coarseTexel)) _coarseTexel = coarseTexel;
            coarseTexel = _coarseTexel;
            float refillTexel = float.IsPositiveInfinity(coarseTexel) ? coarseTexel : 0.99f * coarseTexel;
            scene.UpdateStoredFades(camera, storedFade, VgCameraRenderer.PlantShadowFade == VgPlantShadowFade.Full, refillTexel,
                fadeLead);
            // The changes of the plant ranges refill only the levels where they cast (VgScene.PlantRefillTexel).
            scene.PlantRefillTexel = plantShadowMode != 0 && VgCameraRenderer.PlantRangeRefills ? refillTexel : float.PositiveInfinity;
            if (plantShadowMode == 0)
            {
                scene.ClearPlantShadowFade();
                LastPlantShadowDynamic = 0;
                LoogaShadowRendererFeature.DynamicCasterDistance = 0f;
            }
            else
            {
                LastPlantShadowDynamic = scene.UpdatePlantShadowFade(camera, Time.renderedFrameCount,
                    VgCameraRenderer.PlantShadowFade == VgPlantShadowFade.Full, refillTexel, out float fadeEnd);
                // The levels whose receivers within the fade end read them draw the dynamic set each frame (from the next
                // frame of the levels).
                LoogaShadowRendererFeature.DynamicCasterDistance = fadeEnd;
            }
            // The split of the grass ranges in the dynamic shadow sets (LoogaVgCull.compute ShadowSplitPart): x the margin
            // (0: off), y the wind shadow distance. With the fade off, grass casts in every level: a split refills them all.
            bool split = VgCameraRenderer.ShadowSplit;
            scene.MovingCasterTexel = LoogaShadowRendererFeature.MovingCasterTexel;
            cmd.SetGlobalVector(ShadowSplitId, new Vector4(split ? VgScene.ShadowSplitMargin : 0f, windDistance, 0f, 0f));
            scene.UpdateShadowSplits(camera, split, plantShadowMode == 0 ? float.PositiveInfinity : refillTexel,
                windDistance);
            ReadOnlySpan<Plane> planes = views.Planes;
            planes.Slice(0, Math.Min(planes.Length, _planes.Length)).CopyTo(_planes);
            int frame = Time.renderedFrameCount;
            _preparedFrame = frame;
            _holdsBuffers = true;
            int atlas = views.AtlasResolution;
            _replayLight = views.LightDirection;
            _replayDepthBias = views.DepthBias;
            LastTileSize = atlas / 2;
            float softwarePixels = Mathf.Min(_owner.ShadowSoftwarePixels, 64f);
            // The level views draw into the dynamic pages: they need no bins.
            bool dynamicPages = views.DynamicPageMarks != null && _pagesPass >= 0;
            bool pageSoftware = dynamicPages && _rasterPagesKernel >= 0 && softwarePixels > 0f;
            bool software = !dynamicPages && _softwareSupported && softwarePixels > 0f;
            if (software)
            {
                EnsureRasterBuffers(LastTileSize);
            }
            else
            {
                ReleaseRasterBuffers();
            }
            ViewsSampler.Begin(cmd);
            if (software)
            {
                RecordReset(cmd);
            }
            bool jointViews = VgCameraRenderer.JointShadowViews;
            _jointCount = 0;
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
                    if (!shadowView.DynamicCasters || shadowView.WindCached || scene.Wind.IsEmpty && LastPlantShadowDynamic == 0)
                        continue;
                    windCasters = VgWindCasters.Only;
                }
                else if (!shadowView.WindCached && (!scene.Wind.IsEmpty || LastPlantShadowDynamic > 0))
                {
                    windCasters = VgWindCasters.Without;
                }

                // The cache rects stay on the hardware raster.
                bool viewSoftware = software && !shadowView.Persistent;
                bool hasPageMask = views.TryGetPageMask(view, out LoogaShadowPageMask pageMask);
                bool viewDynamicPages = dynamicPages && !shadowView.Persistent && hasPageMask;
                bool softwareList = viewSoftware || viewDynamicPages && pageSoftware;
                int slotIndex = SelectSlot(shadowView);
                VgView slot = GetSlot(slotIndex, shadowView.Persistent);
                if (VgCameraRenderer.HoldShadowsWhenFast) slot.ReserveHierarchyLists(HoldNodes, HoldCandidates);
                var parameters = new VgViewParameters
                {
                    Camera = views.Camera,
                    LodPosition = Vector3.zero,
                    // Orthographic: the projected error is the world error in texels of the view.
                    PixelsPerUnit = 1f / shadowView.TexelSize,
                    Orthographic = true,
                    // MovingShadowErrorScale: only the views that draw each frame.
                    ErrorPixels = VgCameraRenderer.GetShadowErrorTexels(_owner.ShadowErrorTexels *
                        (windCasters == VgWindCasters.Only ? VgCameraRenderer.MovingShadowErrorScale : 1f),
                        _owner.ShadowErrorLimit, shadowView.TexelSize),
                    // The moving casters draw each frame: their cut is coarser (Unreal clamps the Nanite LOD of close
                    // moving foliage in virtual shadow maps). Cached fills keep the full detail.
                    TriangleErrorPixels = windCasters == VgWindCasters.Only ? VgCameraRenderer.GetShadowErrorTexels(
                        _owner.ShadowErrorTexels * _owner.WindShadowDetailCap, _owner.ShadowErrorLimit,
                        shadowView.TexelSize) : 0f,
                    // Their meshes already in voxel clusters cut coarser again (VgCameraRenderer.MovingBrickShadowCoarseness).
                    WindBrickErrorPixels = windCasters == VgWindCasters.Only ? VgCameraRenderer.GetShadowErrorTexels(
                        _owner.ShadowErrorTexels, _owner.ShadowErrorLimit, shadowView.TexelSize) *
                        VgCameraRenderer.MovingBrickShadowCoarseness : 0f,
                    CullingMatrix = Matrix4x4.identity,
                    // The software list takes clusters of at most this many texels: the selection measures the
                    // cluster box with WorldToShadow (atlas texture coordinates) and half the screen size, so the
                    // screen size is twice the atlas.
                    SoftwarePixels = softwareList ? softwarePixels : 0f,
                    SoftwareTriangleArea = _owner.SoftwareTriangleArea,
                    CameraViewProjection = shadowView.WorldToShadow,
                    RasterViewProjection = shadowView.WorldToShadow,
                    Width = softwareList ? 2 * atlas : 1,
                    Height = softwareList ? 2 * atlas : 1,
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
                // With a GPU-owned page table, a fill view selects only the casters above its pages to fill, and a level view
                // only those above the pages that take dynamic casters.
                if (hasPageMask)
                {
                    parameters.PageMaskWholePages = pageMask.WholePages;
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
                // The normal inset moves a vertex by up to |normal bias| along its normal; 2 texels more for the snap.
                float texelsPerMetre = new Vector3(texel.m00, texel.m01, texel.m02).magnitude;
                float markMargin = Mathf.Abs(shadowView.CasterBias.y) * texelsPerMetre + 2f;
                if (viewDynamicPages)
                {
                    // The selection marks the pages under the clusters.
                    parameters.PageMarks = views.DynamicPageMarks;
                    parameters.PageMarkMargin = markMargin;
                    // The clusters that the static pages hide from the light change no texel.
                    if (VgCameraRenderer.MovingShadowOcclusion)
                    {
                        parameters.PageOccluders = views.PageOccluders;
                        parameters.PageBounds = views.PageBounds;
                        parameters.PageMaskRowZ = pageMask.RowZ;
                    }
                }
                if (viewSoftware)
                {
                    // The selection marks the bins of the software clusters.
                    parameters.ShadowMask = _mask;
                    parameters.ShadowMaskWord = view * _maskStride;
                    parameters.ShadowBins = _bins;
                    parameters.ShadowMarkTile = new Vector4(rect.x * atlas, rect.y * atlas, markMargin, LastTileSize - 1);
                    _mergeProperties[view].SetVector(MergeTileId, new Vector4(rect.x * atlas, rect.y * atlas,
                        LastTileSize, view * _binCount * 2));
                }
                // The dynamic wind views and the fill views join their hierarchy traversals after this loop
                // (RecordJointViews).
                bool joint = jointViews && (shadowView.Persistent
                    ? VgCameraRenderer.JointShadowFills && !software
                    : windCasters == VgWindCasters.Only);
                if (joint)
                {
                    _jointSlots[_jointCount] = slotIndex;
                    _jointSetups[_jointCount] = windCasters == VgWindCasters.Only && !shadowView.Persistent;
                    _jointParameters[_jointCount++] = parameters;
                }
                else
                {
                    slot.RecordMain(cmd, scene, parameters);
                    RecordBrickArguments(cmd, scene, slot, windCasters == VgWindCasters.Only && !shadowView.Persistent);
                }
                // A fill view's clusters stay in the level cache: a fill that overflowed its lists draws its pages to
                // fill again (a GPU-owned page table), else its level.
                slot.RedrawOnOverflow = shadowView.Persistent;
                slot.ShadowLevel = shadowView.Persistent ? shadowView.Level : -1;
                slot.HasShadowPages = shadowView.Persistent && hasPageMask;
                slot.ShadowPages = pageMask;
                if (!joint)
                {
                    _owner.RequestStatistics(cmd, slot);
                }
                _replay[_replayCount++] = new ReplayView
                {
                    View = view,
                    Slot = slotIndex,
                    Parameters = parameters,
                    Texel = texel,
                    CasterBias = shadowView.CasterBias,
                    Persistent = shadowView.Persistent,
                    Software = viewSoftware,
                    DynamicPages = viewDynamicPages,
                    PageTexel = pageMask.FirstPage * LoogaShadowPageMask.PageTexels
                };
                _viewSlots[view] = slotIndex;
                _viewSoftware[view] = viewSoftware;
                // A fill view of a page write frame (all levels paged) goes into the static pages.
                _viewPages[view] = views.PageWrites && shadowView.Persistent && _pagesPass >= 0;
                _viewDynamicPages[view] = viewDynamicPages;
                _slotFrames[slotIndex] = frame;
            }
            RecordJointViews(cmd, scene);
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
            ViewsSampler.End(cmd);
            KeepMovingLists();
            ReleaseUnusedSlots(frame);
        }

        // The selections of the dynamic wind views and the fill views that PrepareShadowViews collected. Groups of up to
        // VgView.MaximumJointViews join their hierarchy traversals (VgView.Joint.cs), one dispatch for each level instead of
        // one for each level of each view (Kubera World 2026-12-19: 104 small dispatches in 0.7 ms, GPU almost idle).
        private void RecordJointViews(CommandBuffer cmd, VgScene scene)
        {
            int count = _jointCount;
            _jointCount = 0;
            // The groups share the lists: they must not grow after the first group recorded its dispatches.
            VgView.ReserveJointLists(_joint, _slots, _jointSlots, count);
            if (LoogaGpuOverlap.Active && CanStep(scene, count))
            {
                RecordSteppedViews(cmd, scene, count);
                Array.Clear(_jointViews, 0, _jointViews.Length);
                return;
            }
            for (int first = 0; first < count; first += VgView.MaximumJointViews)
            {
                RecordJointGroup(cmd, scene, first, Math.Min(VgView.MaximumJointViews, count - first));
            }
            Array.Clear(_jointViews, 0, _jointViews.Length);
        }

        // True when all views of the frame can join a traversal.
        private bool CanStep(VgScene scene, int count)
        {
            if (count < 2) return false;

            for (int index = 0; index < count; index++)
            {
                if (!_slots[_jointSlots[index]].SupportsJointTraversal(scene)) return false;
            }
            return true;
        }

        // RecordJointGroup for all views step by step: step n of a view does not need step n of the other views, so the GPU can
        // run them at the same time. The traversals of the groups share their lists and stay in order.
        private void RecordSteppedViews(CommandBuffer cmd, VgScene scene, int count)
        {
            LoogaGpuOverlap.Begin(cmd);
            for (int step = 0; step < VgView.JointStartSteps; step++)
            {
                if (step > 0) LoogaGpuOverlap.Next(cmd);
                for (int index = 0; index < count; index++)
                {
                    bool selects = _slots[_jointSlots[index]].RecordJointStartStep(cmd, scene, _jointParameters[index], step);
                    _jointIndices[index] = selects ? 0 : -1;
                }
            }
            LoogaGpuOverlap.End(cmd);
            for (int first = 0; first < count; first += VgView.MaximumJointViews)
            {
                int end = Math.Min(first + VgView.MaximumJointViews, count);
                int members = 0;
                for (int index = first; index < end; index++)
                {
                    if (_jointIndices[index] < 0) continue;

                    _jointIndices[index] = members;
                    _jointViews[members] = _slots[_jointSlots[index]];
                    _jointViewParameters[members++] = _jointParameters[index];
                }
                VgView.RecordJointHierarchy(cmd, scene, _joint, _jointViews, _jointViewParameters, members);
                LoogaGpuOverlap.Begin(cmd);
                for (int index = first; index < end; index++)
                {
                    if (_jointIndices[index] < 0) continue;

                    _slots[_jointSlots[index]].RecordJointCandidates(cmd, scene, _jointParameters[index], _joint,
                        _jointIndices[index]);
                }
                LoogaGpuOverlap.End(cmd);
            }
            for (int index = 0; index < count; index++)
            {
                _slots[_jointSlots[index]].PrepareJointEnd(cmd, scene, scene.BrickMeshCount > 0, _jointSetups[index]);
            }
            LoogaGpuOverlap.Begin(cmd);
            for (int step = 0; step < VgView.JointEndSteps; step++)
            {
                if (step > 0) LoogaGpuOverlap.Next(cmd);
                for (int index = 0; index < count; index++)
                {
                    _slots[_jointSlots[index]].RecordJointEndStep(cmd, scene, _jointParameters[index], _replayLight, step,
                        _jointIndices[index] >= 0);
                }
            }
            LoogaGpuOverlap.End(cmd);
            for (int index = 0; index < count; index++)
            {
                _owner.RequestStatistics(cmd, _slots[_jointSlots[index]]);
            }
        }

        // One group of joint views. A view that cannot join, or that is alone, selects alone.
        private void RecordJointGroup(CommandBuffer cmd, VgScene scene, int first, int count)
        {
            int members = 0;
            for (int index = first; index < first + count; index++)
            {
                VgView slot = _slots[_jointSlots[index]];
                if (count < 2 || !slot.SupportsJointTraversal(scene))
                {
                    slot.RecordMain(cmd, scene, _jointParameters[index]);
                    _jointIndices[index] = AloneJointIndex;
                    continue;
                }
                if (!slot.RecordJointMainStart(cmd, scene, _jointParameters[index]))
                {
                    _jointIndices[index] = -1;
                    continue;
                }
                _jointIndices[index] = members;
                _jointViews[members] = slot;
                _jointViewParameters[members++] = _jointParameters[index];
            }
            VgView.RecordJointHierarchy(cmd, scene, _joint, _jointViews, _jointViewParameters, members);
            for (int index = first; index < first + count; index++)
            {
                VgView slot = _slots[_jointSlots[index]];
                if (_jointIndices[index] != AloneJointIndex)
                {
                    slot.RecordJointMainEnd(cmd, scene, _jointParameters[index], _joint, _jointIndices[index]);
                }
                RecordBrickArguments(cmd, scene, slot, _jointSetups[index]);
                _owner.RequestStatistics(cmd, slot);
            }
        }

        // setups: a dynamic wind view (it draws each frame), whose bricks the wind places once in a compute pass
        // (VgView.BrickSetups).
        private void RecordBrickArguments(CommandBuffer cmd, VgScene scene, VgView slot, bool setups)
        {
            if (scene.BrickMeshCount == 0) return;

            slot.PrepareBrickBins(cmd, scene);
            slot.RecordBrickIndexedArguments(cmd, scene, setups, _replayLight);
        }

        public void DrawShadowView(RasterCommandBuffer cmd, LoogaShadowCasterViews views, int view,
            LoogaShadowCasterPass pass)
        {
            if (pass != LoogaShadowCasterPass.Main || view < 0 || view >= MaximumViews) return;

            int slotIndex = _viewSlots[view];
            if (slotIndex < 0 || _viewPages[view] || _viewDynamicPages[view]) return;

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
                    DrawIndexedBricks(cmd, slot, _bricksPass);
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
            GraphicsBuffer groups = indexed ? slot.BrickGroups : null;
            properties.SetInt(ListId, slot.BrickList(0));
            // 2 = grouped (VgView.BrickGroups), 1 = 128 brick slots for each voxel cluster, 0 = unindexed.
            properties.SetInt(BrickIndexedId, groups != null ? 2 : indexed ? 1 : 0);
            s_NoBrickGroups ??= new GraphicsBuffer(GraphicsBuffer.Target.Raw, 1, 4) { name = "Looga VG No Brick Groups" };
            properties.SetBuffer(BrickGroupsId, groups ?? s_NoBrickGroups);
            properties.SetInt(BrickGroupCapacityId, groups != null ? groups.count : 0);
            GraphicsBuffer setups = groups != null ? slot.BrickSetups : null;
            properties.SetBuffer(BrickSetupsId, setups ?? s_NoBrickGroups);
            properties.SetInt(BrickSetupCapacityId, setups != null ? slot.BrickSetupCapacity : 0);
            return indexed;
        }

        // The group buffer of draws without groups, also the setup buffer of draws without setups (the shader declares
        // them).
        private static GraphicsBuffer s_NoBrickGroups;

        // The indexed brick draw of SetBrickDraw. A grouped draw also records its overflow fallback (VgView.BrickFallbackOffset):
        // 128 brick slots for each voxel cluster, which draws nothing unless the groups of the frame overflowed. The command
        // buffer copies the properties at each draw.
        private void DrawIndexedBricks(CommandBuffer cmd, VgView slot, int pass)
        {
            cmd.DrawProceduralIndirect(BrickIndices(), Matrix4x4.identity, _material, pass, MeshTopology.Triangles,
                slot.BrickIndexedArguments, 0, _brickProperties);
            if (slot.BrickGroups == null) return;

            _brickProperties.SetInt(BrickIndexedId, 1);
            cmd.DrawProceduralIndirect(BrickIndices(), Matrix4x4.identity, _material, pass, MeshTopology.Triangles,
                slot.BrickIndexedArguments, VgView.BrickFallbackOffset, _brickProperties);
        }

        private void DrawIndexedBricks(RasterCommandBuffer cmd, VgView slot, int pass)
        {
            cmd.DrawProceduralIndirect(BrickIndices(), Matrix4x4.identity, _material, pass, MeshTopology.Triangles,
                slot.BrickIndexedArguments, 0, _brickProperties);
            if (slot.BrickGroups == null) return;

            _brickProperties.SetInt(BrickIndexedId, 1);
            cmd.DrawProceduralIndirect(BrickIndices(), Matrix4x4.identity, _material, pass, MeshTopology.Triangles,
                slot.BrickIndexedArguments, VgView.BrickFallbackOffset, _brickProperties);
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
        /// With <see cref="LoogaShadowPageTarget.Dynamic"/>: the clusters of the level views (moving casters) into the dynamic
        /// pages, their small clusters with the software raster.
        /// </summary>
        public void DrawShadowPages(CommandBuffer cmd, LoogaShadowPageTarget target)
        {
            if (!target.Views.PageWrites || _pagesPass < 0) return;

            VgScene scene = _owner.Scene;
            bool[] viewPages = target.Dynamic ? _viewDynamicPages : _viewPages;
            if (target.Dynamic)
            {
                RecordPagesRaster(cmd, target);
            }
            // The draws keep the nearest depth of each texel, so their order does not matter.
            LoogaGpuOverlap.Begin(cmd);
            for (int index = 0; index < _replayCount; index++)
            {
                int view = _replay[index].View;
                VgView slot = _slots[_replay[index].Slot];
                if (!viewPages[view] || slot == null) continue;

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
                _brickProperties.SetInteger(BrickDepthTestId, VgCameraRenderer.BrickDepthTest ? 1 : 0);
                if (DrawsBricks(slot, _pagesBricksPass))
                {
                    using var bricksScope = new ProfilingScope(cmd, PageBricksSampler);
                    if (SetBrickDraw(slot, _brickProperties))
                    {
                        DrawIndexedBricks(cmd, slot, _pagesBricksPass);
                    }
                    else
                    {
                        cmd.DrawProceduralIndirect(Matrix4x4.identity, _material, _pagesBricksPass,
                            MeshTopology.Triangles, slot.DrawArguments, VgView.ListArgumentsOffset(slot.BrickList(0)),
                            _brickProperties);
                    }
                }
            }
            LoogaGpuOverlap.End(cmd);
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
        /// valid until the next frame. Views that drew into the dynamic pages do not count: their pages are gone.
        /// </summary>
        public int RecordLastViews(CommandBuffer cmd, RenderTargetIdentifier depth, bool select, bool draw)
        {
            int count = 0;
            VgScene scene = _owner.Scene;
            bool anySoftware = false;
            for (int index = 0; index < _replayCount; index++)
            {
                ReplayView view = _replay[index];
                if (view.Persistent || view.DynamicPages || _slots[view.Slot] == null) continue;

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
                    if (view.Persistent || view.DynamicPages || _slots[view.Slot] == null) continue;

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
                if (view.Persistent || view.DynamicPages || slot == null) continue;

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
            _joint.Dispose();
            _brickIndices?.Release();
            _brickIndices = null;
            s_NoBrickGroups?.Release();
            s_NoBrickGroups = null;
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
            ComputeShader shader = _rasterShader;
            SetFrameParameters(cmd);
            cmd.SetComputeIntParam(shader, ViewId, view);
            cmd.SetComputeBufferParam(shader, _rasterKernel, BinBlocksId, _binBlocks);
            cmd.SetComputeBufferParam(shader, _rasterKernel, PoolId, _pool);
            DispatchRaster(cmd, _rasterKernel, slot, texel, casterBias, light, depthBias);
        }

        // The software raster of the software lists of the level views straight into their dynamic pages.
        private void RecordPagesRaster(CommandBuffer cmd, LoogaShadowPageTarget target)
        {
            if (_rasterPagesKernel < 0) return;

            using var scope = new ProfilingScope(cmd, PageSoftwareSampler);
            ComputeShader shader = _rasterShader;
            for (int index = 0; index < _replayCount; index++)
            {
                ReplayView view = _replay[index];
                if (!view.DynamicPages || view.Parameters.SoftwarePixels <= 0f || _slots[view.Slot] == null) continue;

                Ints4[0] = view.PageTexel.x;
                Ints4[1] = view.PageTexel.y;
                Ints4[2] = target.Views[view.View].Level;
                cmd.SetComputeIntParams(shader, PageWindowId, Ints4);
                cmd.SetComputeBufferParam(shader, _rasterPagesKernel, PageLookupId, target.WriteLookup);
                cmd.SetComputeTextureParam(shader, _rasterPagesKernel, PagePoolId, target.Pool);
                DispatchRaster(cmd, _rasterPagesKernel, _slots[view.Slot], view.Texel, view.CasterBias, _replayLight,
                    _replayDepthBias);
            }
        }

        private static readonly int[] Ints4 = new int[4];

        private void DispatchRaster(CommandBuffer cmd, int kernel, VgView slot, Matrix4x4 texel, Vector4 casterBias,
            Vector3 light, Vector2 depthBias)
        {
            VgScene scene = _owner.Scene;
            ComputeShader shader = _rasterShader;
            cmd.SetComputeIntParam(shader, TileSizeId, LastTileSize);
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
            BindCluster(cmd, kernel, slot, scene);
            cmd.DispatchCompute(shader, kernel, slot.SelectArguments, 12);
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
            _fillBudget.SetLimits(FillBudgetLists * settings.Maximum,
                2 * Math.Max(settings.Maximum, VgFrameBuffers.MaximumBrickCapacity));
            if (fill && capacity.Budget == null)
            {
                capacity.GrowsAhead = false;
                _fillBudget.Add(capacity);
            }
            if (_slots[slot] != null) return _slots[slot];

            _slotBuffers[slot] = new VgFrameBuffers(VgView.PassLists);
            _slots[slot] = new VgView(_slotBuffers[slot], capacity, _cullShader, null, null);
            return _slots[slot];
        }

        /// <summary>
        /// Releases all buffers when no camera drew shadow maps for UnusedSlotFrames frames, for example when ray-traced sun
        /// shadows give all shadows. The capacities stay, so the next shadow maps start with the list sizes that they needed
        /// before. The renderer calls this each frame before its cameras draw.
        /// </summary>
        public void ReleaseUnused(int frame)
        {
            if (!_holdsBuffers || frame - _preparedFrame < UnusedSlotFrames) return;

            bool pending = _counterPending;
            for (int slot = 0; slot < MaximumViews; slot++)
            {
                if (_slots[slot] == null) continue;

                // A readback that did not complete keeps its slot.
                if (_slots[slot].StatisticsPending)
                {
                    pending = true;
                    continue;
                }
                ReleaseSlot(slot);
            }
            if (pending) return;

            _replayCount = 0;
            Array.Fill(_viewSlots, -1);
            ReleaseRasterBuffers();
            _joint.Dispose();
            _holdsBuffers = false;
        }

        // While the shadows of a fast camera can stand still (HoldShadowsWhenFast), the moving views draw nothing for a long time and
        // then all their plants again. Their lists keep their size for that moment, and grow before they are full. A smaller list
        // loses shadows for some frames.
        private void KeepMovingLists()
        {
            bool keeps = VgCameraRenderer.HoldShadowsWhenFast;
            foreach (VgCapacity capacity in _slotCapacities)
            {
                if (capacity == null || capacity.Budget != null) continue;

                capacity.ShrinksOverTime = !keeps;
                capacity.GrowsAhead = keeps;
            }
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
