using System;
using UnityEngine;
using UnityEngine.Rendering;

namespace LoogaSoft.VirtualGeometry
{
    /// <summary>The camera values of one view selection.</summary>
    internal struct VgViewParameters
    {
        public Camera Camera;
        public Vector3 LodPosition;
        // Pixels of one world unit at a distance of one unit (perspective) or at any distance (orthographic).
        public float PixelsPerUnit;
        public bool Orthographic;
        public float ErrorPixels;
        public Matrix4x4 CullingMatrix;
        // Software raster: the largest cluster screen box and triangle area in pixels (0 = hardware raster only).
        public float SoftwarePixels;
        public float SoftwareTriangleArea;
        // The non-jittered GPU view projection (software list choice, occlusion) and the jittered one of the hardware
        // raster.
        public Matrix4x4 CameraViewProjection;
        public Matrix4x4 RasterViewProjection;
        public int Width;
        public int Height;
        public bool Occlusion;
        // The hardware raster writes the visibility buffer with 64-bit atomics (the software raster target) instead of a
        // render texture.
        public bool VisibilityBuffer;
        // The capacities of each visible cluster list and of the deferred cluster list in this frame.
        public int ListCapacity;
        public int DeferredCapacity;
        // Shadow views: the culling planes (Planes[PlaneOffset] to Planes[PlaneOffset + PlaneCount - 1], at most
        // VgView.MaximumPlanes). Null Planes: the frustum planes of CullingMatrix. A shadow view selects only the
        // instances that cast shadows.
        public Plane[] Planes;
        public int PlaneOffset;
        public int PlaneCount;
        public bool ShadowView;
        // Shadow views with the software raster: the selection marks the bins of each software cluster in ShadowMask
        // (from word ShadowMaskWord, ShadowBins bins on each axis). ShadowMarkTile: xy = the tile origin in atlas texels,
        // z = the margin in texels, w = the tile size - 1. Null ShadowMask: no marks.
        public GraphicsBuffer ShadowMask;
        public int ShadowMaskWord;
        public int ShadowBins;
        public Vector4 ShadowMarkTile;
    }

    /// <summary>
    /// The state of one view (one camera): the Hi-Z pyramid of its last frame, the list and dispatch arguments, the
    /// statistics and the bin data of the material resolve. The large lists and targets of a frame are in the shared
    /// <see cref="VgFrameBuffers"/> of the renderer: a view uses them only during its own frame. The renderer records, in
    /// this order: <see cref="RecordMain"/>, the main lists, <see cref="RecordRasterClear"/>, <see cref="RecordRaster"/>
    /// (pass 0), <see cref="RecordHzb"/>,
    /// <see cref="RecordPost"/>, the post lists, <see cref="RecordRaster"/> (pass 1).
    /// </summary>
    internal sealed class VgView : IDisposable
    {
        /// <summary>Lists of one pass: three hardware size bins and the software raster list.</summary>
        public const int PassLists = 4;

        /// <summary>The hardware size bins of one pass.</summary>
        public const int HardwareLists = 3;

        /// <summary>Lists of both passes.</summary>
        public const int ListCount = PassLists * 2;

        /// <summary>
        /// The draw arguments of all lists: both passes, then the masked lists of a camera view (8 main, 9 post). A
        /// shadow view puts its masked list at 4. The merge draws follow.
        /// </summary>
        public const int ArgumentLists = ListCount + 2;

        /// <summary>Words of the statistics buffer.</summary>
        public const int StatisticsWords = 8;

        /// <summary>The most culling planes of a view (ShadowSplitData.maximumCullingPlaneCount).</summary>
        public const int MaximumPlanes = 10;

        /// <summary>
        /// The words of <see cref="BinData"/>: tile count, first tile and cursor of each bin, the overflow count (tiles of
        /// the bins that did not fit the tile list) and the tile count of all bins.
        /// </summary>
        public const int BinStartWord = VgScene.MaximumMaterialBins;
        public const int BinOverflowWord = VgScene.MaximumMaterialBins * 3;
        public const int BinTotalWord = BinOverflowWord + 1;
        public const int BinDataWords = BinOverflowWord + 4;

        /// <summary>The size of a classification tile in pixels.</summary>
        public const int TileSize = 8;

        private readonly VgFrameBuffers _frame;

        private const int SelectArgumentWords = 15;

        private static readonly int MeshDataId = Shader.PropertyToID("_VgMeshData");
        // The record views of the scene buffers (16-byte rows); MeshDataId is the raw view of the bit streams.
        private static readonly int MeshRowsId = Shader.PropertyToID("_VgMeshRows");
        private static readonly int MeshTableRowsId = Shader.PropertyToID("_VgMeshTableRows");
        private static readonly int InstanceRowsId = Shader.PropertyToID("_VgInstanceRows");
        private static readonly int DrawArgumentsId = Shader.PropertyToID("_VgDrawArguments");
        private static readonly int SelectArgumentsId = Shader.PropertyToID("_VgSelectArguments");
        private static readonly int VisibleInstancesId = Shader.PropertyToID("_VgVisibleInstances");
        private static readonly int PostInstancesId = Shader.PropertyToID("_VgPostInstances");
        private static readonly int DeferredClustersId = Shader.PropertyToID("_VgDeferredClusters");
        private static readonly int VisibleId = Shader.PropertyToID("_VgVisible");
        private static readonly int StatisticsId = Shader.PropertyToID("_VgStatistics");
        private static readonly int InstanceCountId = Shader.PropertyToID("_VgInstanceCount");
        private static readonly int PhaseId = Shader.PropertyToID("_VgPhase");
        private static readonly int MaskedListsId = Shader.PropertyToID("_VgMaskedLists");
        private static readonly int MaxVisibleId = Shader.PropertyToID("_VgMaxVisible");
        private static readonly int MaxDeferredId = Shader.PropertyToID("_VgMaxDeferred");
        private static readonly int PlanesId = Shader.PropertyToID("_VgPlanes");
        private static readonly int PlaneCountId = Shader.PropertyToID("_VgPlaneCount");
        private static readonly int ShadowViewId = Shader.PropertyToID("_VgShadowView");
        private static readonly int ShadowMaskId = Shader.PropertyToID("_VgShadowMask");
        private static readonly int ShadowMarkParametersId = Shader.PropertyToID("_VgShadowMarkParameters");
        private static readonly int ShadowMarkTileId = Shader.PropertyToID("_VgShadowMarkTile");
        private static readonly int LodCameraId = Shader.PropertyToID("_VgLodCamera");
        private static readonly int OrthographicId = Shader.PropertyToID("_VgOrthographic");
        private static readonly int ErrorPixelsId = Shader.PropertyToID("_VgErrorPixels");
        private static readonly int SoftwarePixelsId = Shader.PropertyToID("_VgSoftwarePixels");
        private static readonly int SoftwareTriangleAreaId = Shader.PropertyToID("_VgSoftwareTriangleArea");
        private static readonly int CameraViewProjId = Shader.PropertyToID("_VgCameraViewProj");
        private static readonly int ScreenSizeId = Shader.PropertyToID("_VgScreenSize");
        private static readonly int HzbId = Shader.PropertyToID("_VgHzb");
        private static readonly int HzbViewProjId = Shader.PropertyToID("_VgHzbViewProj");
        private static readonly int HzbSizeId = Shader.PropertyToID("_VgHzbSize");
        private static readonly int DepthSourceId = Shader.PropertyToID("_VgDepthSource");
        private static readonly int HzbSourceId = Shader.PropertyToID("_VgHzbSource");
        private static readonly int HzbTargetId = Shader.PropertyToID("_VgHzbTarget");
        private static readonly int HzbSizesId = Shader.PropertyToID("_VgHzbSizes");
        private static readonly int RasterTargetId = Shader.PropertyToID("_VgRasterTarget");
        private static readonly int RasterViewProjId = Shader.PropertyToID("_VgRasterViewProj");
        private static readonly int RasterSizeId = Shader.PropertyToID("_VgRasterSize");
        private static readonly int RasterCullSignId = Shader.PropertyToID("_VgRasterCullSign");
        private static readonly int RasterPairsId = Shader.PropertyToID("_VgRasterPairs");
        private static readonly int RasterListId = Shader.PropertyToID("_VgRasterList");
        private static readonly int RasterDispatchOffsetId = Shader.PropertyToID("_VgRasterDispatchOffset");
        private static readonly int RasterWidthId = Shader.PropertyToID("_VgRasterWidth");
        private static readonly int MaterialBinsId = Shader.PropertyToID("_VgMaterialBins");
        private static readonly int VisibilityTextureId = Shader.PropertyToID("_VgVisibilityTexture");
        private static readonly int VisibilityBufferId = Shader.PropertyToID("_VgVisibilityBuffer");
        private static readonly int VisibilityWidthId = Shader.PropertyToID("_VgVisibilityWidth");
        private static readonly int VisibilityFromBufferId = Shader.PropertyToID("_VgVisibilityFromBuffer");
        private static readonly int BinDataId = Shader.PropertyToID("_VgBinData");
        private static readonly int TileMasksId = Shader.PropertyToID("_VgTileMasks");
        private static readonly int BinTilesId = Shader.PropertyToID("_VgBinTiles");
        private static readonly int BinArgumentsId = Shader.PropertyToID("_VgBinArguments");
        private static readonly int ClassifyParametersId = Shader.PropertyToID("_VgClassifyParameters");
        private static readonly int ClassifySizeId = Shader.PropertyToID("_VgClassifySize");

        private readonly ComputeShader _shader;
        private readonly int _clearKernel;
        private readonly int _cullKernel;
        private readonly int _prepareKernel;
        private readonly int _selectKernel;
        private readonly int _preparePostKernel;
        private readonly int _postKernel;
        private readonly int _finishKernel;
        // LoogaVgCull.compute: wave appends for the hardware-only raster (see the shader).
        private readonly LocalKeyword _waveAppend;
        private bool _waveAppendEnabled;
        private readonly int _hzbFromDepthKernel;
        private readonly int _hzbMipKernel;
        private readonly ComputeShader _rasterShader;
        private readonly int _rasterClearKernel;
        private readonly int _rasterKernel;
        private readonly ComputeShader _classifyShader;
        private readonly int _classifyClearKernel;
        private readonly int _classifyTilesKernel;
        private readonly int _classifyPrefixKernel;
        private readonly int _classifyScatterKernel;
        private readonly Plane[] _planes = new Plane[6];
        // The bin mask of the selection kernels when the view marks no bins (one word, never written).
        private readonly GraphicsBuffer _noMask;
        // Bound in place of the tile list and the material bins before they exist. The draw shaders declare both, so a
        // missing binding would keep the global of an earlier renderer, possibly a released buffer.
        private readonly GraphicsBuffer _noBinTiles;
        private readonly GraphicsBuffer _noMaterialBins;
        private GraphicsBuffer _shadowMask;
        private readonly Vector4[] _planeData = new Vector4[MaximumPlanes];
        private RenderTexture _hzb;
        // The pyramid holds the depth of a frame with this view projection.
        private bool _hzbValid;
        private Matrix4x4 _hzbViewProjection;

        public VgView(VgFrameBuffers frame, VgCapacity capacity, ComputeShader shader, ComputeShader rasterShader,
            ComputeShader classifyShader)
        {
            _frame = frame;
            Capacity = capacity;
            _shader = shader;
            _clearKernel = shader.FindKernel("VgClear");
            _cullKernel = shader.FindKernel("VgCullInstances");
            _prepareKernel = shader.FindKernel("VgPrepareSelect");
            _selectKernel = shader.FindKernel("VgSelectClusters");
            _preparePostKernel = shader.FindKernel("VgPreparePost");
            _postKernel = shader.FindKernel("VgPostClusters");
            _finishKernel = shader.FindKernel("VgFinish");
            _waveAppend = new LocalKeyword(shader, "VG_WAVE_APPEND");
            _hzbFromDepthKernel = shader.FindKernel("VgBuildHzbFromDepth");
            _hzbMipKernel = shader.FindKernel("VgBuildHzbMip");
            _rasterShader = rasterShader;
            if (rasterShader != null)
            {
                _rasterClearKernel = rasterShader.FindKernel("VgRasterClear");
                _rasterKernel = rasterShader.FindKernel("VgRasterClusters");
            }
            _classifyShader = classifyShader;
            if (classifyShader != null)
            {
                _classifyClearKernel = classifyShader.FindKernel("VgClassifyClear");
                _classifyTilesKernel = classifyShader.FindKernel("VgClassifyTiles");
                _classifyPrefixKernel = classifyShader.FindKernel("VgClassifyPrefix");
                _classifyScatterKernel = classifyShader.FindKernel("VgClassifyScatter");
            }
            BinData = new GraphicsBuffer(GraphicsBuffer.Target.Raw, BinDataWords, 4) { name = "Looga VG Bin Data" };
            BinArguments = new GraphicsBuffer(GraphicsBuffer.Target.IndirectArguments | GraphicsBuffer.Target.Raw,
                VgScene.MaximumMaterialBins * 4, 4) { name = "Looga VG Bin Arguments" };
            _noMask = new GraphicsBuffer(GraphicsBuffer.Target.Raw, 1, 4) { name = "Looga VG No Shadow Mask" };
            _noBinTiles = new GraphicsBuffer(GraphicsBuffer.Target.Raw, 1, 4) { name = "Looga VG No Bin Tiles" };
            _noMaterialBins = new GraphicsBuffer(GraphicsBuffer.Target.Structured, 1, 4)
            {
                name = "Looga VG No Material Bins"
            };
            DrawArguments = new GraphicsBuffer(GraphicsBuffer.Target.IndirectArguments | GraphicsBuffer.Target.Raw,
                (ArgumentLists + 2) * 4, 4) { name = "Looga VG Draw Arguments" };
            SelectArguments = new GraphicsBuffer(GraphicsBuffer.Target.IndirectArguments | GraphicsBuffer.Target.Raw,
                SelectArgumentWords, 4) { name = "Looga VG Select Arguments" };
            Statistics = new GraphicsBuffer(GraphicsBuffer.Target.Raw, StatisticsWords, 4)
            {
                name = "Looga VG Statistics"
            };
        }

        /// <summary>The capacities that the readbacks of the view update.</summary>
        public VgCapacity Capacity { get; }

        /// <summary>The capacity of each visible cluster list in the last main pass of the view.</summary>
        public int ListCapacity { get; private set; }

        /// <summary>The capacity of the deferred cluster list in the last main pass of the view.</summary>
        public int DeferredCapacity { get; private set; }

        /// <summary>The visible cluster lists. The views of a renderer share them: valid only during the view's frame.</summary>
        public GraphicsBuffer Visible => _frame.Visible;

        /// <summary>The bytes of the GPU resources of this view only (without the shared frame buffers).</summary>
        public long GpuBytes
        {
            get
            {
                long bytes = (long)(DrawArguments.count + SelectArguments.count + Statistics.count + BinData.count +
                    BinArguments.count) * 4;
                if (_hzb == null) return bytes;

                for (int mip = 0; mip < _hzb.mipmapCount; mip++)
                {
                    bytes += (long)Math.Max(1, _hzb.width >> mip) * Math.Max(1, _hzb.height >> mip) * 4;
                }
                return bytes;
            }
        }

        public GraphicsBuffer DrawArguments { get; }
        public GraphicsBuffer SelectArguments { get; }
        public GraphicsBuffer Statistics { get; }

        /// <summary>The tile count, first tile and cursor of each material bin, and the tile overflow count.</summary>
        public GraphicsBuffer BinData { get; }

        /// <summary>The resolve draw arguments of each material bin (4 words: 6 vertices per tile, tiles, 0, 0).</summary>
        public GraphicsBuffer BinArguments { get; }

        /// <summary>The last render (Time.renderedFrameCount) of the view, for the release of unused views.</summary>
        public int LastFrame { get; set; }

        /// <summary>True after <see cref="Dispose"/>. A readback that completes later must not use the view.</summary>
        public bool IsDisposed { get; private set; }

        // The asynchronous readbacks of the statistics and of the tile list words (VgCameraRenderer). One request of
        // each kind waits at most. The capacities are those of the frame that the request reads.
        public bool StatisticsPending;
        public bool TilesPending;
        public int RequestListCapacity;
        public int RequestDeferredCapacity;
        public bool RequestRedrawOnOverflow;

        /// <summary>
        /// True when the view's draws stay after its frame (a fill view of a cached shadow level). When such a frame
        /// overflows its lists and the lists grow, the cached shadows draw again.
        /// </summary>
        public bool RedrawOnOverflow;
        public Action<AsyncGPUReadbackRequest> OnStatistics;
        public Action<AsyncGPUReadbackRequest> OnTiles;

        /// <summary>The statistics of the last completed readback.</summary>
        public VgViewStatistics LastStatistics;
        public bool HasLastStatistics;

        /// <summary>The byte offset of the draw arguments of a list (0 to 9).</summary>
        public static int ListArgumentsOffset(int list)
        {
            return list * 16;
        }

        /// <summary>The byte offset of the merge draw arguments of a pass (0 main, 1 post).</summary>
        public static int MergeArgumentsOffset(int pass)
        {
            return ArgumentLists * 16 + pass * 16;
        }

        /// <summary>
        /// Records the main pass: the instance cull and the cluster selection against the pyramid of the previous
        /// frame. Hidden instances and clusters wait for <see cref="RecordPost"/>. Benchmarks can record only some
        /// kernels (<paramref name="steps"/>).
        /// </summary>
        public void RecordMain(CommandBuffer cmd, VgScene scene, in VgViewParameters view,
            VgStandaloneSteps steps = VgStandaloneSteps.MainSelection)
        {
            _frame.EnsureInstances(scene.InstanceHighWater);
            _frame.EnsureLists(view.ListCapacity, view.DeferredCapacity, scene.MaskedBinCount > 0);
            ListCapacity = _frame.ListCapacity;
            cmd.SetComputeIntParams(_shader, MaskedListsId, _frame.MaskedList(0), _frame.MaskedList(1));
            DeferredCapacity = _frame.DeferredCapacity;
            EnsureHzb(view);
            int planeCount = SetPlanes(view);
            cmd.SetComputeIntParam(_shader, InstanceCountId, scene.InstanceHighWater);
            cmd.SetComputeIntParam(_shader, MaxVisibleId, ListCapacity);
            cmd.SetComputeIntParam(_shader, MaxDeferredId, DeferredCapacity);
            cmd.SetComputeVectorArrayParam(_shader, PlanesId, _planeData);
            cmd.SetComputeIntParam(_shader, PlaneCountId, planeCount);
            cmd.SetComputeIntParam(_shader, ShadowViewId, view.ShadowView ? 1 : 0);
            _shadowMask = view.ShadowMask;
            cmd.SetComputeIntParams(_shader, ShadowMarkParametersId, view.ShadowMaskWord, view.ShadowBins,
                view.ShadowMask != null ? 1 : 0, 0);
            cmd.SetComputeVectorParam(_shader, ShadowMarkTileId, view.ShadowMarkTile);
            cmd.SetComputeVectorParam(_shader, LodCameraId, new Vector4(view.LodPosition.x, view.LodPosition.y,
                view.LodPosition.z, view.PixelsPerUnit));
            cmd.SetComputeIntParam(_shader, OrthographicId, view.Orthographic ? 1 : 0);
            cmd.SetComputeFloatParam(_shader, ErrorPixelsId, view.ErrorPixels);
            cmd.SetComputeFloatParam(_shader, SoftwarePixelsId, view.SoftwarePixels);
            _waveAppendEnabled = view.SoftwarePixels <= 0f;
            cmd.SetKeyword(_shader, _waveAppend, _waveAppendEnabled);
            cmd.SetComputeFloatParam(_shader, SoftwareTriangleAreaId, view.SoftwareTriangleArea);
            cmd.SetComputeMatrixParam(_shader, CameraViewProjId, view.CameraViewProjection);
            cmd.SetComputeVectorParam(_shader, ScreenSizeId, new Vector4(view.Width, view.Height, 0f, 0f));
            SetPhase(cmd, 0, view.Occlusion && _hzbValid);

            if ((steps & VgStandaloneSteps.SelectionClear) != 0)
            {
                Dispatch(cmd, _clearKernel, scene, 1);
            }
            if (scene.InstanceHighWater > 0)
            {
                if ((steps & VgStandaloneSteps.InstanceCull) != 0)
                {
                    Dispatch(cmd, _cullKernel, scene, (scene.InstanceHighWater + 63) / 64);
                }
                if ((steps & VgStandaloneSteps.SelectPrepare) != 0)
                {
                    Dispatch(cmd, _prepareKernel, scene, 1);
                }
                if ((steps & VgStandaloneSteps.ClusterSelect) != 0)
                {
                    BindKernel(cmd, _selectKernel, scene);
                    cmd.DispatchCompute(_shader, _selectKernel, SelectArguments, 0);
                }
            }
            if ((steps & VgStandaloneSteps.SelectionFinish) != 0)
            {
                Dispatch(cmd, _finishKernel, scene, 1);
            }
        }

        /// <summary>
        /// Builds this frame's pyramid from the depth after the main pass. The post pass and the next frame's main
        /// pass test against it.
        /// </summary>
        public void RecordHzb(CommandBuffer cmd, RenderTargetIdentifier depth, in VgViewParameters view)
        {
            if (!view.Occlusion)
            {
                _hzbValid = false;
                return;
            }

            int width = _hzb.width;
            int height = _hzb.height;
            cmd.SetComputeTextureParam(_shader, _hzbFromDepthKernel, DepthSourceId, depth);
            cmd.SetComputeTextureParam(_shader, _hzbFromDepthKernel, HzbTargetId, _hzb, 0);
            SetHzbSizes(cmd, view.Width, view.Height, width, height);
            cmd.DispatchCompute(_shader, _hzbFromDepthKernel, (width + 7) / 8, (height + 7) / 8, 1);
            for (int mip = 1; mip < _hzb.mipmapCount; mip++)
            {
                int sourceWidth = Math.Max(1, width >> (mip - 1));
                int sourceHeight = Math.Max(1, height >> (mip - 1));
                int targetWidth = Math.Max(1, width >> mip);
                int targetHeight = Math.Max(1, height >> mip);
                cmd.SetComputeTextureParam(_shader, _hzbMipKernel, HzbSourceId, _hzb, mip - 1);
                cmd.SetComputeTextureParam(_shader, _hzbMipKernel, HzbTargetId, _hzb, mip);
                SetHzbSizes(cmd, sourceWidth, sourceHeight, targetWidth, targetHeight);
                cmd.DispatchCompute(_shader, _hzbMipKernel, (targetWidth + 7) / 8, (targetHeight + 7) / 8, 1);
            }
            _hzbValid = true;
            _hzbViewProjection = view.CameraViewProjection;
        }

        /// <summary>Records the post pass: the post instances and the deferred clusters against this frame's pyramid.</summary>
        public void RecordPost(CommandBuffer cmd, VgScene scene, in VgViewParameters view)
        {
            if (!view.Occlusion) return;

            SetPhase(cmd, 1, true);
            // Another view can record between the main pass and the post pass of this view.
            cmd.SetKeyword(_shader, _waveAppend, _waveAppendEnabled);
            Dispatch(cmd, _preparePostKernel, scene, 1);
            BindKernel(cmd, _selectKernel, scene);
            cmd.DispatchCompute(_shader, _selectKernel, SelectArguments, 24);
            BindKernel(cmd, _postKernel, scene);
            cmd.DispatchCompute(_shader, _postKernel, SelectArguments, 36);
            Dispatch(cmd, _finishKernel, scene, 1);
        }

        /// <summary>True when the view rasters the software list of a pass.</summary>
        public bool HasSoftwareRaster(in VgViewParameters view, int pass)
        {
            if (view.SoftwarePixels <= 0f || _rasterShader == null) return false;

            return pass == 0 || view.Occlusion;
        }

        /// <summary>
        /// Clears the software raster target before the main pass. The post pass adds to the main pass values: the
        /// merge copies the main values again, with no change. In buffer mode the target is the visibility buffer of
        /// both rasters, so it is cleared also without software clusters.
        /// </summary>
        public void RecordRasterClear(CommandBuffer cmd, in VgViewParameters view)
        {
            // All views of a renderer use the same raster setting: without the software raster no view needs the target.
            if (!HasSoftwareRaster(view, 0) && !view.VisibilityBuffer)
            {
                _frame.ReleaseRasterTarget();
                return;
            }

            _frame.EnsureRasterTarget(view.Width * view.Height);
            int pairs = (view.Width * view.Height + 1) / 2;
            cmd.SetComputeIntParam(_rasterShader, RasterPairsId, pairs);
            cmd.SetComputeBufferParam(_rasterShader, _rasterClearKernel, RasterTargetId, _frame.RasterTarget);
            cmd.DispatchCompute(_rasterShader, _rasterClearKernel, (pairs + 255) / 256, 1, 1);
        }

        /// <summary>Binds the software raster target for the merge draw. False when the pass has no software raster.</summary>
        public bool BindRasterTarget(CommandBuffer cmd, in VgViewParameters view, int pass)
        {
            if (!HasSoftwareRaster(view, pass)) return false;

            _frame.EnsureRasterTarget(view.Width * view.Height);
            cmd.SetGlobalBuffer(RasterTargetId, _frame.RasterTarget);
            cmd.SetGlobalInt(RasterWidthId, view.Width);
            return true;
        }

        /// <summary>
        /// Binds the visibility buffer (the software raster target) as random write target 1 of the hardware visibility
        /// raster in buffer mode. Call ClearRandomWriteTargets after the draws.
        /// </summary>
        public void BindVisibilityTarget(CommandBuffer cmd, in VgViewParameters view)
        {
            _frame.EnsureRasterTarget(view.Width * view.Height);
            cmd.SetRandomWriteTarget(1, _frame.RasterTarget, false);
            cmd.SetGlobalInt(RasterWidthId, view.Width);
        }

        /// <summary>True when the last visibility pass of the view wrote the visibility buffer (not a render texture).</summary>
        public bool VisibilityFromBuffer { get; private set; }

        /// <summary>The width in pixels of the last visibility pass of the view.</summary>
        public int VisibilityWidth { get; private set; }

        /// <summary>Records the target of the visibility pass that the view records now, for the later readers.</summary>
        public void SetVisibilitySource(in VgViewParameters view)
        {
            VisibilityFromBuffer = view.VisibilityBuffer;
            VisibilityWidth = view.Width;
        }

        /// <summary>The visibility buffer of the last visibility pass in buffer mode, else null.</summary>
        public GraphicsBuffer VisibilityBuffer => VisibilityFromBuffer ? _frame.RasterTarget : null;

        /// <summary>
        /// Records the software raster of the software list of a pass into the raster target. The main pass target must
        /// be clear (<see cref="RecordRasterClear"/>).
        /// </summary>
        public void RecordRaster(CommandBuffer cmd, VgScene scene, in VgViewParameters view, int pass)
        {
            if (!HasSoftwareRaster(view, pass)) return;

            _frame.EnsureRasterTarget(view.Width * view.Height);
            cmd.SetComputeBufferParam(_rasterShader, _rasterKernel, MeshDataId, scene.MeshData);
            cmd.SetComputeBufferParam(_rasterShader, _rasterKernel, MeshRowsId, scene.MeshData);
            cmd.SetComputeBufferParam(_rasterShader, _rasterKernel, MeshTableRowsId, scene.MeshTable);
            cmd.SetComputeBufferParam(_rasterShader, _rasterKernel, InstanceRowsId, scene.Instances);
            cmd.SetComputeBufferParam(_rasterShader, _rasterKernel, VisibleId, _frame.Visible);
            cmd.SetComputeBufferParam(_rasterShader, _rasterKernel, DrawArgumentsId, DrawArguments);
            // The kernel reads the row width of its own dispatch (VgDispatchGrid) from the dispatch arguments.
            cmd.SetComputeBufferParam(_rasterShader, _rasterKernel, SelectArgumentsId, SelectArguments);
            cmd.SetComputeBufferParam(_rasterShader, _rasterKernel, RasterTargetId, _frame.RasterTarget);
            cmd.SetComputeIntParam(_rasterShader, MaxVisibleId, ListCapacity);
            cmd.SetComputeIntParam(_rasterShader, RasterListId, pass * PassLists + PassLists - 1);
            cmd.SetComputeMatrixParam(_rasterShader, RasterViewProjId, view.RasterViewProjection);
            cmd.SetComputeVectorParam(_rasterShader, RasterSizeId, new Vector4(view.Width, view.Height, 0f, 0f));
            // The render target projection is flipped, so a front face has a negative screen area.
            cmd.SetComputeFloatParam(_rasterShader, RasterCullSignId, -1f);
            uint dispatchOffset = pass == 0 ? 12u : 48u;
            cmd.SetComputeIntParam(_rasterShader, RasterDispatchOffsetId, (int)dispatchOffset);
            cmd.DispatchCompute(_rasterShader, _rasterKernel, SelectArguments, dispatchOffset);
        }

        /// <summary>The number of 8 x 8 pixel tiles of a target.</summary>
        public static int TileCount(int width, int height)
        {
            return (width + TileSize - 1) / TileSize * ((height + TileSize - 1) / TileSize);
        }

        /// <summary>
        /// Records the tile classification of the material resolve: the material bins of each 8 x 8 pixel tile of the
        /// visibility target, and the tile list and draw arguments of each bin (<see cref="BinArguments"/>). Call after
        /// the visibility pass of the frame. A bin that does not fit the tile capacity draws one full-screen triangle.
        /// visibility is the render texture of the visibility pass (a placeholder in buffer mode). placeholderBuffer is
        /// bound in place of the visibility buffer in render texture mode.
        /// </summary>
        public void RecordClassify(CommandBuffer cmd, VgScene scene, RenderTargetIdentifier visibility,
            GraphicsBuffer placeholderBuffer, int width, int height, int tileCapacity)
        {
            int tilesAcross = (width + TileSize - 1) / TileSize;
            int tilesDown = (height + TileSize - 1) / TileSize;
            int tiles = tilesAcross * tilesDown;
            int binSlots = Math.Min(scene.MaterialBinSlots, VgScene.MaximumMaterialBins);
            int maskWords = Math.Max(1, (binSlots + 31) / 32);
            tileCapacity = Math.Max(1, tileCapacity);
            _frame.EnsureTileBuffers(tiles * maskWords, tileCapacity);
            cmd.SetComputeIntParams(_classifyShader, ClassifyParametersId, binSlots, maskWords, tilesAcross,
                tileCapacity);
            cmd.SetComputeIntParams(_classifyShader, ClassifySizeId, width, height, tiles, 0);

            cmd.SetComputeBufferParam(_classifyShader, _classifyClearKernel, BinDataId, BinData);
            cmd.DispatchCompute(_classifyShader, _classifyClearKernel, VgScene.MaximumMaterialBins / 64, 1, 1);

            cmd.SetComputeBufferParam(_classifyShader, _classifyTilesKernel, MeshRowsId, scene.MeshData);
            cmd.SetComputeBufferParam(_classifyShader, _classifyTilesKernel, MeshDataId, scene.MeshData);
            cmd.SetComputeBufferParam(_classifyShader, _classifyTilesKernel, InstanceRowsId, scene.Instances);
            cmd.SetComputeBufferParam(_classifyShader, _classifyTilesKernel, MaterialBinsId, scene.MaterialBins);
            cmd.SetComputeBufferParam(_classifyShader, _classifyTilesKernel, VisibleId, _frame.Visible);
            cmd.SetComputeTextureParam(_classifyShader, _classifyTilesKernel, VisibilityTextureId, visibility);
            cmd.SetComputeBufferParam(_classifyShader, _classifyTilesKernel, VisibilityBufferId,
                VisibilityBuffer ?? placeholderBuffer);
            cmd.SetComputeIntParam(_classifyShader, VisibilityWidthId, width);
            cmd.SetComputeIntParam(_classifyShader, VisibilityFromBufferId, VisibilityFromBuffer ? 1 : 0);
            cmd.SetComputeBufferParam(_classifyShader, _classifyTilesKernel, BinDataId, BinData);
            cmd.SetComputeBufferParam(_classifyShader, _classifyTilesKernel, TileMasksId, _frame.TileMasks);
            cmd.DispatchCompute(_classifyShader, _classifyTilesKernel, tilesAcross, tilesDown, 1);

            cmd.SetComputeBufferParam(_classifyShader, _classifyPrefixKernel, BinDataId, BinData);
            cmd.SetComputeBufferParam(_classifyShader, _classifyPrefixKernel, BinArgumentsId, BinArguments);
            cmd.DispatchCompute(_classifyShader, _classifyPrefixKernel, 1, 1, 1);

            cmd.SetComputeBufferParam(_classifyShader, _classifyScatterKernel, BinDataId, BinData);
            cmd.SetComputeBufferParam(_classifyShader, _classifyScatterKernel, TileMasksId, _frame.TileMasks);
            cmd.SetComputeBufferParam(_classifyShader, _classifyScatterKernel, BinTilesId, _frame.BinTiles);
            cmd.SetComputeBufferParam(_classifyShader, _classifyScatterKernel, BinArgumentsId, BinArguments);
            cmd.DispatchCompute(_classifyShader, _classifyScatterKernel, (tiles + 63) / 64, 1, 1);
        }

        /// <summary>True when the view can classify tiles (the classification shader exists).</summary>
        public bool CanClassify => _classifyShader != null;

        /// <summary>Binds the scene buffers and the visible lists for the shadow caster draws of the view (tools).</summary>
        public void BindForShadowDraws(CommandBuffer cmd, VgScene scene)
        {
            cmd.SetGlobalBuffer(MaterialBinsId, scene.MaterialBins ?? _noMaterialBins);
            cmd.SetGlobalBuffer(MeshDataId, scene.MeshData);
            cmd.SetGlobalBuffer(MeshRowsId, scene.MeshData);
            cmd.SetGlobalBuffer(MeshTableRowsId, scene.MeshTable);
            cmd.SetGlobalBuffer(InstanceRowsId, scene.Instances);
            cmd.SetGlobalBuffer(VisibleId, _frame.Visible);
            cmd.SetGlobalInt(MaxVisibleId, ListCapacity);
        }

        /// <summary>Binds the scene buffers and the visible lists for the shadow caster draws of the view.</summary>
        public void BindForShadowDraws(RasterCommandBuffer cmd, VgScene scene)
        {
            cmd.SetGlobalBuffer(MaterialBinsId, scene.MaterialBins ?? _noMaterialBins);
            cmd.SetGlobalBuffer(MeshDataId, scene.MeshData);
            cmd.SetGlobalBuffer(MeshRowsId, scene.MeshData);
            cmd.SetGlobalBuffer(MeshTableRowsId, scene.MeshTable);
            cmd.SetGlobalBuffer(InstanceRowsId, scene.Instances);
            cmd.SetGlobalBuffer(VisibleId, _frame.Visible);
            cmd.SetGlobalInt(MaxVisibleId, ListCapacity);
        }

        /// <summary>Binds the scene and view buffers for the shaders of the view's draws.</summary>
        public void BindForDraws(CommandBuffer cmd, VgScene scene)
        {
            cmd.SetGlobalBuffer(MeshDataId, scene.MeshData);
            cmd.SetGlobalBuffer(MeshRowsId, scene.MeshData);
            cmd.SetGlobalBuffer(MeshTableRowsId, scene.MeshTable);
            cmd.SetGlobalBuffer(InstanceRowsId, scene.Instances);
            cmd.SetGlobalBuffer(VisibleId, _frame.Visible);
            cmd.SetGlobalInt(MaxVisibleId, ListCapacity);
            cmd.SetGlobalBuffer(MaterialBinsId, scene.MaterialBins ?? _noMaterialBins);
            cmd.SetGlobalBuffer(BinDataId, BinData);
            cmd.SetGlobalBuffer(BinTilesId, _frame.BinTiles ?? _noBinTiles);
        }

        public void Dispose()
        {
            IsDisposed = true;
            _noMask.Release();
            _noBinTiles.Release();
            _noMaterialBins.Release();
            DrawArguments.Release();
            SelectArguments.Release();
            Statistics.Release();
            BinData.Release();
            BinArguments.Release();
            if (_hzb != null)
            {
                _hzb.Release();
                UnityEngine.Object.DestroyImmediate(_hzb);
            }
        }

        #region Helpers
        private void SetPhase(CommandBuffer cmd, int phase, bool occlusion)
        {
            cmd.SetComputeIntParam(_shader, PhaseId, phase);
            // The shader is shared with views of another list layout (camera and shadow views).
            cmd.SetComputeIntParams(_shader, MaskedListsId, _frame.MaskedList(0), _frame.MaskedList(1));
            // The main pass tests against the previous frame's pyramid, the post pass against this frame's (RecordHzb
            // stores the view projection of the pyramid).
            cmd.SetComputeMatrixParam(_shader, HzbViewProjId, _hzbViewProjection);
            cmd.SetComputeVectorParam(_shader, HzbSizeId, new Vector4(_hzb.width, _hzb.height, _hzb.mipmapCount,
                occlusion ? 1f : 0f));
        }

        private void SetHzbSizes(CommandBuffer cmd, int sourceWidth, int sourceHeight, int targetWidth, int targetHeight)
        {
            cmd.SetComputeIntParams(_shader, HzbSizesId, sourceWidth, sourceHeight, targetWidth, targetHeight);
        }

        // The culling planes of the view into _planeData. Returns the plane count.
        private int SetPlanes(in VgViewParameters view)
        {
            if (view.Planes == null)
            {
                GeometryUtility.CalculateFrustumPlanes(view.CullingMatrix, _planes);
                for (int index = 0; index < _planes.Length; index++)
                {
                    _planeData[index] = new Vector4(_planes[index].normal.x, _planes[index].normal.y,
                        _planes[index].normal.z, _planes[index].distance);
                }
                return _planes.Length;
            }

            int count = Math.Min(view.PlaneCount, MaximumPlanes);
            for (int index = 0; index < count; index++)
            {
                Plane plane = view.Planes[view.PlaneOffset + index];
                _planeData[index] = new Vector4(plane.normal.x, plane.normal.y, plane.normal.z, plane.distance);
            }
            return count;
        }

        // The pyramid is half the target size, 1 x 1 without occlusion. A new size starts with no valid pyramid.
        private void EnsureHzb(in VgViewParameters view)
        {
            int width = view.Occlusion ? Math.Max(1, view.Width / 2) : 1;
            int height = view.Occlusion ? Math.Max(1, view.Height / 2) : 1;
            if (_hzb != null && _hzb.width == width && _hzb.height == height) return;

            if (_hzb != null)
            {
                _hzb.Release();
                UnityEngine.Object.DestroyImmediate(_hzb);
            }
            _hzb = new RenderTexture(width, height, 0, RenderTextureFormat.RFloat, RenderTextureReadWrite.Linear)
            {
                name = "Looga VG Hi-Z",
                useMipMap = true,
                autoGenerateMips = false,
                enableRandomWrite = true,
                filterMode = FilterMode.Point,
                hideFlags = HideFlags.HideAndDontSave
            };
            _hzb.Create();
            _hzbValid = false;
        }

        private void Dispatch(CommandBuffer cmd, int kernel, VgScene scene, int groups)
        {
            BindKernel(cmd, kernel, scene);
            cmd.DispatchCompute(_shader, kernel, groups, 1, 1);
        }

        private void BindKernel(CommandBuffer cmd, int kernel, VgScene scene)
        {
            cmd.SetComputeBufferParam(_shader, kernel, MeshDataId, scene.MeshData);
            cmd.SetComputeBufferParam(_shader, kernel, MeshRowsId, scene.MeshData);
            cmd.SetComputeBufferParam(_shader, kernel, MeshTableRowsId, scene.MeshTable);
            cmd.SetComputeBufferParam(_shader, kernel, InstanceRowsId, scene.Instances);
            cmd.SetComputeBufferParam(_shader, kernel, DrawArgumentsId, DrawArguments);
            cmd.SetComputeBufferParam(_shader, kernel, SelectArgumentsId, SelectArguments);
            cmd.SetComputeBufferParam(_shader, kernel, VisibleInstancesId, _frame.VisibleInstances);
            cmd.SetComputeBufferParam(_shader, kernel, PostInstancesId, _frame.PostInstances);
            cmd.SetComputeBufferParam(_shader, kernel, DeferredClustersId, _frame.DeferredClusters);
            cmd.SetComputeBufferParam(_shader, kernel, VisibleId, _frame.Visible);
            cmd.SetComputeBufferParam(_shader, kernel, StatisticsId, Statistics);
            cmd.SetComputeBufferParam(_shader, kernel, ShadowMaskId, _shadowMask ?? _noMask);
            cmd.SetComputeTextureParam(_shader, kernel, HzbId, _hzb);
        }
        #endregion
    }
}
