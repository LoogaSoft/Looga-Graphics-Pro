using System;
using System.Collections.Generic;
using Unity.Collections;
using UnityEngine;
using UnityEngine.Experimental.Rendering;
using UnityEngine.Rendering;
using UnityEngine.Rendering.RenderGraphModule;
using UnityEngine.Rendering.Universal;
using LoogaSoft.Shadows;

namespace LoogaSoft.VirtualGeometry
{
    /// <summary>The debug views of virtual geometry.</summary>
    public enum VgDebugView
    {
        Off,
        Cluster,
        Level,
        Instance,
        Triangle,
        RasterPath,
        OcclusionPass,
        MaterialBin
    }

    /// <summary>How the material resolve finds the pixels of each material bin.</summary>
    public enum VgResolveBinning
    {
        /// <summary>One full-screen pass with one material bin, tiles with more (the default).</summary>
        Automatic,

        /// <summary>
        /// One full-screen pass for each bin, each pixel tests its bin. A reference for tests: the cost follows the bin
        /// count times the screen.
        /// </summary>
        FullScreen,

        /// <summary>Tile classification: each bin draws only the 8 x 8 pixel tiles that hold its pixels.</summary>
        Tiles
    }

    /// <summary>
    /// The steps of <see cref="VgCameraRenderer.RecordStandalone"/>, in recording order. The main selection has five
    /// kernels (clear, instance cull, prepare, cluster selection, finish), so benchmarks can time each one.
    /// </summary>
    [Flags]
    public enum VgStandaloneSteps
    {
        None = 0,
        SelectionClear = 1 << 0,
        ClearTargets = 1 << 1,
        RasterClear = 1 << 2,
        HardwareBins = 1 << 3,
        SoftwareRaster = 1 << 4,
        Merge = 1 << 5,
        Hzb = 1 << 6,
        PostSelection = 1 << 7,
        PostRasters = 1 << 8,
        InstanceCull = 1 << 9,
        SelectPrepare = 1 << 10,
        ClusterSelect = 1 << 11,
        SelectionFinish = 1 << 12,
        MainSelection = SelectionClear | InstanceCull | SelectPrepare | ClusterSelect | SelectionFinish,
        Selection = MainSelection | PostSelection,
        All = MainSelection | ClearTargets | RasterClear | HardwareBins | SoftwareRaster | Merge | Hzb | PostSelection |
            PostRasters
    }

    /// <summary>The selection statistics of one view (from a GPU readback).</summary>
    public struct VgViewStatistics
    {
        /// <summary>The instances that passed the instance cull.</summary>
        public int VisibleInstances;
        /// <summary>The clusters of the cut that the view draws.</summary>
        public int SelectedClusters;
        /// <summary>The triangles of those clusters.</summary>
        public long SelectedTriangles;

        /// <summary>Instances that the main pass deferred (hidden behind the previous frame's depth).</summary>
        public int DeferredInstances;

        /// <summary>Clusters that the main pass deferred.</summary>
        public int DeferredClusters;

        /// <summary>Clusters that the post pass drew (deferred work that this frame's depth did not hide).</summary>
        public int PostClusters;

        /// <summary>Clusters of the software raster lists of both passes (part of the selected and post clusters).</summary>
        public int SoftwareClusters;

        /// <summary>The cluster count of the fullest visible list (the list capacity that the frame needed).</summary>
        public int LargestList;

        /// <summary>The brick count of the fullest brick list (the brick capacity that the frame needed).</summary>
        public int LargestBrickList;

        /// <summary>The capacity of each brick list in the frame.</summary>
        public int BrickCapacity;

        /// <summary>
        /// The larger part instance count of the two passes (assembly cards in the cut), and the part instances that did
        /// not fit their list (those parts do not draw).
        /// </summary>
        public int PartInstances;
        public int DroppedPartInstances;

        /// <summary>The capacity of the part instance list in the frame.</summary>
        public int PartInstanceCapacity;

        /// <summary>The capacity of each visible cluster list in the frame.</summary>
        public int ListCapacity;

        /// <summary>The capacity of the deferred cluster list in the frame.</summary>
        public int DeferredCapacity;

        /// <summary>
        /// The larger node entry count and candidate cluster count of the two passes of the cluster hierarchy traversal
        /// (0 with the cluster scan). The view grows its lists when a frame needs more.
        /// </summary>
        public int HierarchyNodes;
        public int HierarchyCandidates;

        /// <summary>
        /// True when a cluster list was full: some selected clusters did not draw. The renderer grows the lists for the
        /// next frames (up to <see cref="VgCameraRenderer.MaximumClusterCapacity"/>).
        /// </summary>
        public bool Overflow;
    }

    /// <summary>
    /// Draws the instances of a <see cref="VgScene"/> for URP cameras: the cluster selection of each camera, the
    /// visibility raster (pixel ids and depth), the copy of the depth into the camera depth texture, and the debug
    /// views. <see cref="LoogaVirtualGeometryFeature"/> owns one; tests and tools can queue the passes themselves.
    /// Each camera has its own view state (the Hi-Z history). All cameras share one set of frame buffers (the
    /// cluster lists and the raster targets), because cameras render one after another. With
    /// <see cref="CastShadows"/>, the renderer also draws the shadow casters of the scene into the Looga Shadows views
    /// of the main light (<see cref="ILoogaShadowCaster"/>) for the cameras that it draws.
    /// </summary>
    public sealed class VgCameraRenderer : IDisposable
    {
        private readonly ComputeShader _cullShader;
        private readonly ComputeShader _rasterShader;
        private readonly ComputeShader _classifyShader;
        private readonly bool _softwareRasterSupported;
        // GPU timing of the parts of the visibility pass (profiler markers).
        private static readonly ProfilingSampler SelectMainSampler = new("Looga VG Select Main");
        private static readonly ProfilingSampler HzbBuildSampler = new("Looga VG Hi-Z Build");
        private static readonly ProfilingSampler SelectPostSampler = new("Looga VG Select Post");
        private static readonly ProfilingSampler HardwareBinsSampler = new("Looga VG Hardware Bins");
        private static readonly ProfilingSampler MaskedBinsSampler = new("Looga VG Masked Bins");
        private readonly Material _material;
        // With 64-bit atomics: the hardware raster into the visibility buffer and the depth emit (null without them).
        private readonly Material _atomicMaterial;
        private readonly int _atomicVisibilityPass = -1;
        private readonly int _depthEmitPass = -1;
        // Bound in place of the unused visibility source, and the color target that unbinds the depth in buffer mode.
        private readonly GraphicsBuffer _placeholderBuffer;
        private readonly RenderTexture _placeholderTexture;
        // The pixel bins of the resolve without a tile classification (VgView.PixelBins): none are known.
        private readonly RenderTexture _placeholderPixelBins;
        private readonly VgComputeShading _computeShading = new();
        // The scene ambient probe of the resolve (SetAmbientProbe), in the order of ProbeIds.
        private static readonly Vector4[] s_AmbientProbe = new Vector4[7];
        private readonly VisibilityPass _visibilityPass;
        private readonly ResolvePass _resolvePass;
        private readonly DebugPass _debugPass;
        private readonly WindPass _windPass;
        private readonly Dictionary<Camera, VgView> _views = new();
        private readonly VgFrameBuffers _frame = new();
        // The list and the bin of each masked bin draw (the command buffer copies the values at each draw).
        private readonly MaterialPropertyBlock _maskedProperties = new();
        // A camera view has 8 pass lists and 2 masked lists, each with its own capacity. The lists keep their largest
        // size, as Unreal's fixed Nanite cluster budgets: lists that shrank after a quiet time dropped clusters (random
        // missing rocks and leaves) at the next denser view until a readback grew them again.
        private readonly VgCapacity _capacity = new("visible cluster lists", 1 << 18, VgFrameBuffers.MaximumListCapacity,
            1 << 14, VgView.ListCount + 2) { ShrinksOverTime = false };
        private readonly VgCapacity _shadowCapacity = new("shadow cluster lists", 1 << 15,
            VgFrameBuffers.MaximumListCapacity, 1 << 12);
        private readonly VgShadowCaster _shadowCaster;
        private readonly MaterialPropertyBlock _standaloneProperties = new();

        private static readonly int VisibilityTextureId = Shader.PropertyToID("_VgVisibilityTexture");
        private static readonly int MaskedListId = Shader.PropertyToID("_VgList");
        private static readonly int MaskedBinId = Shader.PropertyToID("_VgMaskedBin");
        private static readonly int MaterialBinsId = Shader.PropertyToID("_VgMaterialBins");
        private static readonly int DebugViewId = Shader.PropertyToID("_VgDebugView");
        private static readonly int VisibilityBufferId = Shader.PropertyToID("_VgVisibilityBuffer");
        private static readonly int VisibilityWidthId = Shader.PropertyToID("_VgVisibilityWidth");
        private static readonly int VisibilityFromBufferId = Shader.PropertyToID("_VgVisibilityFromBuffer");
        private static readonly int ResolveModeId = Shader.PropertyToID("_VgResolveMode");
        private static readonly int ResolveBinId = Shader.PropertyToID("_VgResolveBin");
        private const string ResolveDrawsSample = "Looga VG Resolve Draws";
        private static readonly int ScaledScreenParamsId = Shader.PropertyToID("_ScaledScreenParams");
        private static readonly int WorldSpaceCameraPosId = Shader.PropertyToID("_WorldSpaceCameraPos");
        private static readonly int[] ProbeIds =
        {
            Shader.PropertyToID("unity_SHAr"), Shader.PropertyToID("unity_SHAg"), Shader.PropertyToID("unity_SHAb"),
            Shader.PropertyToID("unity_SHBr"), Shader.PropertyToID("unity_SHBg"), Shader.PropertyToID("unity_SHBb"),
            Shader.PropertyToID("unity_SHC")
        };
        private readonly List<Camera> _released = new();

        // A view that did not render for this many frames releases its state (its camera can be disabled or unused).
        private const int UnusedViewFrames = 300;

        private float _tileListFactor = 8f;
        private int _tileListMinimum;
        // The largest hierarchy list capacities of the camera views. A new camera view starts with them, so it does not
        // drop clusters until its own readback (Unreal sizes these lists up front: r.Nanite.MaxCandidateClusters).
        private int _hierarchyNodeMinimum;
        private int _hierarchyCandidateMinimum;
        private bool _disposed;
        private bool _castShadows;
        private float _shadowErrorTexels = 1f;
        private float _shadowErrorLimit = 0.25f;
        private float _windShadowDetailCap = 4f;
        private float _coarseShadowPixels = 1f;
        private float _coarseDynamicShadowPixels = 4f;
        // The camera of the last AddPasses call and its frame: the shadow views draw only for that camera.
        private Camera _queuedCamera;
        private int _queuedFrame = -1;
        private bool _forceHardwareRaster;
        private static bool s_ReportedHardwareRaster;

        /// <summary>Creates a renderer of a scene (default: <see cref="VgScene.Default"/>).</summary>
        public VgCameraRenderer(VgScene scene = null)
        {
            Scene = scene ?? VgScene.Default;
            _cullShader = Resources.Load<ComputeShader>("LoogaVgCull");
            _rasterShader = Resources.Load<ComputeShader>("LoogaVgRaster");
            _classifyShader = Resources.Load<ComputeShader>("LoogaVgClassify");
            // Without 64-bit buffer atomics all clusters take the hardware raster (the same visibility buffer).
            _softwareRasterSupported = _rasterShader != null &&
                _rasterShader.IsSupported(_rasterShader.FindKernel("VgRasterClusters"));
            if (!_softwareRasterSupported && _rasterShader != null && !s_ReportedHardwareRaster)
            {
                Debug.Log("Looga virtual geometry: the GPU has no 64-bit buffer atomics, so all clusters use the " +
                    "hardware raster. Small triangles cost more than with the software raster.");
                s_ReportedHardwareRaster = true;
            }
            Shader shader = Resources.Load<Shader>("LoogaVirtualGeometry");
            if (shader != null)
            {
                _material = CoreUtils.CreateEngineMaterial(shader);
            }
            Shader atomic = Resources.Load<Shader>("LoogaVirtualGeometryAtomic");
            if (_softwareRasterSupported && atomic != null && atomic.isSupported)
            {
                _atomicMaterial = CoreUtils.CreateEngineMaterial(atomic);
                _atomicVisibilityPass = _atomicMaterial.FindPass("VgVisibilityAtomic");
                _depthEmitPass = _atomicMaterial.FindPass("VgDepthEmit");
                if (_atomicVisibilityPass < 0 || _depthEmitPass < 0)
                {
                    CoreUtils.Destroy(_atomicMaterial);
                    _atomicMaterial = null;
                }
            }
            _placeholderBuffer = new GraphicsBuffer(GraphicsBuffer.Target.Structured, 1, sizeof(ulong))
            {
                name = "Looga VG Visibility Placeholder"
            };
            _placeholderTexture = new RenderTexture(new RenderTextureDescriptor(1, 1, GraphicsFormat.R32G32_UInt, 0))
            {
                name = "Looga VG Visibility Placeholder"
            };
            _placeholderTexture.Create();
            _placeholderPixelBins = new RenderTexture(new RenderTextureDescriptor(1, 1, GraphicsFormat.R16_UInt, 0))
            {
                name = "Looga VG Pixel Bins Placeholder"
            };
            _placeholderPixelBins.Create();
            _visibilityPass = new VisibilityPass(this) { renderPassEvent = RenderPassEvent.BeforeRenderingGbuffer };
            _resolvePass = new ResolvePass(this) { renderPassEvent = RenderPassEvent.AfterRenderingGbuffer };
            _debugPass = new DebugPass(this) { renderPassEvent = RenderPassEvent.AfterRenderingOpaques };
            // Before the Looga Shadows passes (BeforeRenderingShadows + 1): the shadow rasters read the bone palette.
            _windPass = new WindPass(this) { renderPassEvent = RenderPassEvent.BeforeRenderingShadows };
            _shadowCaster = new VgShadowCaster(this, _cullShader, _material);
            RenderPipelineManager.beginContextRendering += OnBeginContextRendering;
        }

        /// <summary>The scene that the renderer draws.</summary>
        public VgScene Scene { get; }

        /// <summary>The largest projected error of a drawn cluster, in pixels.</summary>
        public float ErrorPixels { get; set; } = 1f;

        /// <summary>
        /// The first capacity of each visible cluster list and of the deferred list (64 to
        /// <see cref="MaximumClusterCapacity"/>). The lists grow when a frame needs more and keep that size. A change
        /// restarts the lists at this capacity in the next frame. Each entry costs 8 bytes in 9 lists.
        /// </summary>
        /// <remarks>
        /// A frame that needs more than the capacity does not draw some clusters; the readback a frame or two later grows
        /// the lists and raises <see cref="CameraListsGrew"/>.
        /// </remarks>
        public int InitialClusterCapacity
        {
            get => _capacity.Initial;
            set => _capacity.Initial = value;
        }

        /// <summary>
        /// The largest capacity of each cluster list (64 to <see cref="MaximumListCapacity"/>). When a frame needs more,
        /// some clusters do not draw and the renderer logs one warning.
        /// </summary>
        public int MaximumClusterCapacity
        {
            get => _capacity.Maximum;
            set
            {
                _capacity.Maximum = value;
                _shadowCapacity.Maximum = value;
            }
        }

        /// <summary>
        /// Raised on the main thread after a camera frame dropped clusters and the camera lists grew: the next frame
        /// draws them. A Scene view draws only on demand, so the editor redraws its views at this event, else the last
        /// frame with missing clusters stays on screen.
        /// </summary>
        public static event Action CameraListsGrew;

        /// <summary>The capacity of each visible cluster list in the next frame.</summary>
        public int ClusterListCapacity => _capacity.List;

        /// <summary>The capacity of the deferred cluster list in the next frame.</summary>
        public int DeferredListCapacity => _capacity.Deferred;

        /// <summary>
        /// The first capacity of each cluster list of a shadow view (64 to <see cref="MaximumClusterCapacity"/>). Each
        /// shadow view has 4 lists of 8 bytes per entry (5 with masked materials). The lists of each view grow and shrink
        /// with the need of that view, as the camera lists do.
        /// </summary>
        public int InitialShadowClusterCapacity
        {
            get => _shadowCapacity.Initial;
            set => _shadowCapacity.Initial = value;
        }

        /// <summary>The smallest capacity of each shadow cluster list after a shrink.</summary>
        public int MinimumShadowClusterCapacity
        {
            get => _shadowCapacity.Minimum;
            set => _shadowCapacity.Minimum = value;
        }

        /// <summary>The largest capacity of the cluster lists of the shadow views in the next frame.</summary>
        public int ShadowClusterListCapacity => _shadowCaster.LargestListCapacity;

        /// <summary>
        /// Shadow software raster: in the level views, a cluster whose texel box is at most this many shadow texels (up
        /// to 64) and whose triangles are at most <see cref="SoftwareTriangleArea"/> texels takes the compute raster
        /// into a sparse bin pool. 0 = hardware raster only. The cache rects always use the hardware raster, and the
        /// level views draw again in each frame, so a change needs no cache redraw.
        /// </summary>
        public float ShadowSoftwarePixels { get; set; } = 64f;

        /// <summary>True when the GPU runs the shadow software raster (it needs no 64-bit atomics).</summary>
        public bool ShadowSoftwareRasterSupported => _shadowCaster.SoftwareSupported;

        /// <summary>
        /// The first capacity of the shadow software raster pool, in bins of 32 x 32 texels (4 KB each). The pool grows
        /// when a frame needs more bins: a bin without room draws no software casters in that frame.
        /// </summary>
        public int InitialShadowRasterBins
        {
            get => _shadowCaster.PoolCapacity.Initial;
            set => _shadowCaster.PoolCapacity.Initial = value;
        }

        /// <summary>The smallest capacity of the shadow software raster pool after a shrink, in bins.</summary>
        public int MinimumShadowRasterBins
        {
            get => _shadowCaster.PoolCapacity.Minimum;
            set => _shadowCaster.PoolCapacity.Minimum = value;
        }

        /// <summary>The capacity of the shadow software raster pool in the next frame, in bins.</summary>
        public int ShadowRasterBinCapacity => _shadowCaster.PoolCapacity.List;

        /// <summary>The bins that the level views of the last read frame asked for (asynchronous readback).</summary>
        public int LastShadowRasterBins => _shadowCaster.LastPoolBins;

        /// <summary>
        /// True: the renderer draws the shadow-casting instances into the Looga Shadows views of the main light, for
        /// the cameras that it draws (registered with <see cref="LoogaShadowCasters"/>). The instances are static
        /// casters: the cached levels keep them until an instance changes.
        /// </summary>
        public bool CastShadows
        {
            get => _castShadows;
            set
            {
                if (value == _castShadows || _disposed) return;

                _castShadows = value;
                if (value)
                {
                    LoogaShadowCasters.Register(_shadowCaster);
                }
                else
                {
                    LoogaShadowCasters.Unregister(_shadowCaster);
                }
                InvalidateShadowCaches();
            }
        }

        /// <summary>
        /// The largest projected error of a shadow cluster, in shadow texels of the view (at least 0.05). The cut does
        /// not depend on the camera, so the cached shadow levels stay valid while the camera moves.
        /// </summary>
        public float ShadowErrorTexels
        {
            get => _shadowErrorTexels;
            set
            {
                float texels = Mathf.Max(0.05f, value);
                if (texels == _shadowErrorTexels) return;

                _shadowErrorTexels = texels;
                if (_castShadows)
                {
                    InvalidateShadowCaches();
                }
            }
        }

        /// <summary>
        /// The largest world error of a shadow cluster, in metres (default 0.25, 0 = no limit). In the far levels,
        /// where <see cref="ShadowErrorTexels"/> texels are larger than this limit, the cut takes finer clusters, so
        /// thin parts keep their far shadows. The limit does not depend on the camera.
        /// </summary>
        public float ShadowErrorLimit
        {
            get => _shadowErrorLimit;
            set
            {
                float metres = Mathf.Max(0f, value);
                if (metres == _shadowErrorLimit) return;

                _shadowErrorLimit = metres;
                if (_castShadows)
                {
                    InvalidateShadowCaches();
                }
            }
        }

        /// <summary>
        /// The error factor of the shadow cut of the moving wind casters within the wind shadow distance (default 4, at
        /// least 1 = full detail). These casters draw into the finest shadow levels each frame. Their cut takes at most
        /// this many times <see cref="ShadowErrorTexels"/>, also under <see cref="ShadowErrorLimit"/>. The cut of each
        /// mesh stays above its voxel clusters, because their shadow pass costs more near the camera.
        /// </summary>
        public float WindShadowDetailCap
        {
            get => _windShadowDetailCap;
            set => _windShadowDetailCap = Mathf.Max(1f, value);
        }

        /// <summary>
        /// The smallest shadow footprint in texels (twice the bounds radius) of an instance in the coarse shadow levels
        /// (the coarsest levels, which keep their whole window; default 1, Unreal r.Shadow.Virtual.CoarsePagePixelThresholdStatic). Smaller instances do not
        /// draw there. 0 = off.
        /// </summary>
        public float CoarseShadowPixels
        {
            get => _coarseShadowPixels;
            set
            {
                float pixels = Mathf.Max(0f, value);
                if (pixels == _coarseShadowPixels) return;

                _coarseShadowPixels = pixels;
                if (_castShadows)
                {
                    InvalidateShadowCaches();
                }
            }
        }

        /// <summary>
        /// The smallest shadow footprint in texels of a moving wind instance in the dynamic views of the coarse levels (default 4, Unreal r.Shadow.Virtual.CoarsePagePixelThresholdDynamicNanite). 0 = off.
        /// </summary>
        public float CoarseDynamicShadowPixels
        {
            get => _coarseDynamicShadowPixels;
            set => _coarseDynamicShadowPixels = Mathf.Max(0f, value);
        }

        /// <summary>
        /// A switch for comparisons (default true, not saved): false draws every instance into the coarse shadow levels
        /// (<see cref="CoarseShadowPixels"/>). Invalidate the shadow caches after a change.
        /// </summary>
        public static bool AllowCoarseCasterCulling { get; set; } = true;

        /// <summary>
        /// The error of the shadow cut in texels of a view with the given texel size: <paramref name="errorTexels"/>,
        /// or fewer texels when the world error is above <paramref name="limitMetres"/> (0 = no limit). At least 0.05.
        /// </summary>
        internal static float GetShadowErrorTexels(float errorTexels, float limitMetres, float texelSize)
        {
            if (limitMetres <= 0f || texelSize <= 0f) return errorTexels;

            return Mathf.Max(0.05f, Mathf.Min(errorTexels, limitMetres / texelSize));
        }

        /// <summary>The largest capacity of one visible cluster list (the visibility pixel id limit).</summary>
        public static int MaximumListCapacity => VgFrameBuffers.MaximumListCapacity;

        /// <summary>
        /// The first size of the tile list of the material resolve, in tiles per screen tile (0.01 to 256). A bin that
        /// does not fit draws one full-screen pass in that frame, and the list grows for the next frames.
        /// </summary>
        public float TileListFactor
        {
            get => _tileListFactor;
            set
            {
                float factor = Mathf.Clamp(value, 0.01f, 256f);
                if (factor == _tileListFactor) return;

                _tileListFactor = factor;
                _tileListMinimum = 0;
            }
        }

        /// <summary>The number of camera views that have state now.</summary>
        public int ViewCount => _views.Count;

        /// <summary>The bytes of the GPU buffers and textures of all views and of the shared frame buffers.</summary>
        public long GpuMemoryBytes
        {
            get
            {
                long bytes = _frame.GpuBytes + _shadowCaster.GpuBytes;
                foreach (VgView view in _views.Values)
                {
                    bytes += view.GpuBytes;
                }
                return bytes;
            }
        }

        /// <summary>
        /// A report of <see cref="GpuMemoryBytes"/> by part: the frame buffers that the camera views share, each camera
        /// view (Hi-Z and small buffers), and the shadow caster.
        /// </summary>
        public string GpuMemoryReport()
        {
            var text = new System.Text.StringBuilder();
            text.Append($"total {GpuMemoryBytes / 1048576.0:F1} MB; shared frame buffers {_frame.GpuBytes / 1048576.0:F1} MB (");
            text.Append(_frame.Describe()).Append("); views:");
            foreach (KeyValuePair<Camera, VgView> pair in _views)
            {
                string name = pair.Key != null ? pair.Key.name : "destroyed";
                text.Append($" {name} {pair.Value.GpuBytes / 1048576.0:F1} MB;");
            }
            text.Append($" shadows {_shadowCaster.GpuBytes / 1048576.0:F1} MB (").Append(_shadowCaster.Describe()).Append(')');
            return text.ToString();
        }

        /// <summary>
        /// Software raster: a cluster whose screen box is at most this many pixels (up to 64) goes to the software
        /// raster. 0 = hardware raster only.
        /// </summary>
        public float SoftwarePixels { get; set; } = 64f;

        /// <summary>Software raster: the largest estimated screen area of one triangle, in pixels.</summary>
        public float SoftwareTriangleArea { get; set; } = 16f;

        /// <summary>
        /// Two-pass occlusion: the main pass tests against the previous frame's depth pyramid, the post pass tests the
        /// hidden work against this frame's.
        /// </summary>
        public bool Occlusion { get; set; } = true;

        /// <summary>
        /// How the material resolve finds the pixels of each material bin. Tiles cost a classification pass and save
        /// the pixels of other bins; with one bin a full-screen pass is cheaper (<see cref="VgResolveBinning.Automatic"/>).
        /// </summary>
        public VgResolveBinning Binning { get; set; } = VgResolveBinning.Automatic;

        /// <summary>
        /// Shades the material bins whose shader has a compute shader in compute (VgComputeShading, marker
        /// "Looga VG Shade"), as Unreal 5.4 shades Nanite materials; their VgShadeCopy pass then writes the G-buffer.
        /// Tile mode only. Off: every bin draws its VgResolve pass.
        /// </summary>
        public bool ComputeShading { get; set; } = true;

        /// <summary>True when the GPU runs the software raster (64-bit buffer atomics).</summary>
        public bool SoftwareRasterSupported => _softwareRasterSupported;

        /// <summary>
        /// Test setting: all clusters use the hardware raster, as on a GPU without 64-bit buffer atomics. The views
        /// restart without the software raster shader, and the renderer releases the software raster target.
        /// </summary>
        public bool ForceHardwareRaster
        {
            get => _forceHardwareRaster;
            set
            {
                if (value == _forceHardwareRaster) return;

                _forceHardwareRaster = value;
                foreach (VgView view in _views.Values)
                {
                    view.Dispose();
                }
                _views.Clear();
                _frame.ReleaseRasterTarget();
            }
        }

        /// <summary>True when the renderer uses the software raster for small clusters.</summary>
        public bool UsesSoftwareRaster => _softwareRasterSupported && !_forceHardwareRaster;

        /// <summary>
        /// True: with 64-bit atomics the hardware raster writes the visibility buffer of the software raster (as
        /// Nanite), so a frame needs no visibility render texture (8 bytes per pixel) and no merge draw. The hardware
        /// raster then costs a little more (one 64-bit atomic for each fragment). False (default): a render texture, as
        /// on a GPU without 64-bit atomics.
        /// </summary>
        public bool UseVisibilityBuffer { get; set; }

        /// <summary>True when the visibility of the next frame goes into the visibility buffer.</summary>
        public bool UsesVisibilityBuffer => _atomicMaterial != null && UsesSoftwareRaster && UseVisibilityBuffer &&
            Scene.MaskedBinCount == 0;

        /// <summary>The debug view over the camera color.</summary>
        public VgDebugView DebugView { get; set; }

        /// <summary>True when the platform and the shaders support the renderer.</summary>
        public bool IsSupported => _cullShader != null && _classifyShader != null && _material != null &&
            Scene.ShadersSupported;

        /// <summary>Queues the passes of the renderer for one camera.</summary>
        public void AddPasses(ScriptableRenderer renderer, Camera camera)
        {
            if (!IsSupported || camera == null) return;

            _queuedCamera = camera;
            _queuedFrame = Time.renderedFrameCount;
            renderer.EnqueuePass(_windPass);
            renderer.EnqueuePass(_visibilityPass);
            renderer.EnqueuePass(_resolvePass);
            if (DebugView != VgDebugView.Off)
            {
                renderer.EnqueuePass(_debugPass);
            }
        }

        /// <summary>
        /// Reads the statistics of the last selection of a camera and waits for the GPU. Use it in tools and tests.
        /// </summary>
        public bool TryGetStatistics(Camera camera, out VgViewStatistics statistics)
        {
            statistics = default;
            if (camera == null || !_views.TryGetValue(camera, out VgView view)) return false;

            var words = new uint[VgView.StatisticsWords];
            view.Statistics.GetData(words);
            statistics = ToStatistics(words, view.ListCapacities, view.DeferredCapacity, view.BrickCapacity,
                view.PartInstanceCapacity);
            return true;
        }

        /// <summary>
        /// The draw arguments of the view of a camera (VgView.ArgumentLists: the cluster count of list n in word
        /// n * 4 + 1), or null before its first frame. For tests and tools.
        /// </summary>
        internal GraphicsBuffer GetDrawArguments(Camera camera)
        {
            return camera != null && _views.TryGetValue(camera, out VgView view) ? view.DrawArguments : null;
        }

        /// <summary>The view of a camera, when the camera has drawn. For tests and tools.</summary>
        internal bool TryGetView(Camera camera, out VgView view)
        {
            view = null;
            return camera != null && _views.TryGetValue(camera, out view);
        }

        /// <summary>The select (dispatch) arguments of the view of a camera, or null. For tests and tools.</summary>
        internal GraphicsBuffer GetSelectArguments(Camera camera)
        {
            return camera != null && _views.TryGetValue(camera, out VgView view) ? view.SelectArguments : null;
        }

        /// <summary>
        /// The software raster target of the views (one 64-bit value per pixel: low word id, high word depth bits), or
        /// null. For tests and tools.
        /// </summary>
        internal GraphicsBuffer RasterTarget => _frame.RasterTarget;

        /// <summary>The visible cluster lists of the views (VgFrameBuffers.Visible). For tests and tools.</summary>
        internal GraphicsBuffer Visible => _frame.Visible;

        /// <summary>
        /// Gets the statistics of the last completed asynchronous readback of a camera (some frames old). It does not
        /// wait for the GPU. False when no readback of the camera completed yet.
        /// </summary>
        public bool TryGetLastStatistics(Camera camera, out VgViewStatistics statistics)
        {
            statistics = default;
            if (camera == null || !_views.TryGetValue(camera, out VgView view) || !view.HasLastStatistics) return false;

            statistics = view.LastStatistics;
            return true;
        }

        /// <summary>
        /// Reads the tile count of each material bin of the last tile classification of a camera (waits for the GPU).
        /// tiles needs <see cref="VgScene.MaterialBinSlots"/> entries; the result is the number of bins written. The
        /// overflow is the tile count of the bins that did not fit the tile list. These bins drew one full-screen pass.
        /// </summary>
        public int GetBinTiles(Camera camera, int[] tiles, out int overflow)
        {
            overflow = 0;
            if (camera == null || !_views.TryGetValue(camera, out VgView view)) return 0;

            int bins = Math.Min(tiles.Length, VgScene.MaximumMaterialBins);
            var words = new uint[VgView.BinDataWords];
            view.BinData.GetData(words);
            for (int bin = 0; bin < bins; bin++)
            {
                tiles[bin] = (int)words[bin];
            }
            overflow = (int)words[VgView.BinOverflowWord];
            return bins;
        }

        /// <summary>Releases the GPU buffers and unregisters the shadow casters.</summary>
        public void Dispose()
        {
            RenderPipelineManager.beginContextRendering -= OnBeginContextRendering;
            CastShadows = false;
            _disposed = true;
            _shadowCaster.Dispose();
            foreach (VgView view in _views.Values)
            {
                view.Dispose();
            }
            _views.Clear();
            _frame.Dispose();
            CoreUtils.Destroy(_material);
            CoreUtils.Destroy(_atomicMaterial);
            _placeholderBuffer.Release();
            // A script reload can destroy the texture before the renderer feature disposes the renderer.
            if (_placeholderTexture)
            {
                _placeholderTexture.Release();
                CoreUtils.Destroy(_placeholderTexture);
            }
            if (_placeholderPixelBins)
            {
                _placeholderPixelBins.Release();
                CoreUtils.Destroy(_placeholderPixelBins);
            }
            _computeShading.Dispose();
        }

        private VgView GetView(Camera camera)
        {
            if (!_views.TryGetValue(camera, out VgView view))
            {
                view = new VgView(_frame, _capacity, _cullShader, UsesSoftwareRaster ? _rasterShader : null,
                    _classifyShader);
                view.ReserveHierarchyLists(_hierarchyNodeMinimum, _hierarchyCandidateMinimum);
                _views.Add(camera, view);
            }
            view.LastFrame = Time.renderedFrameCount;
            ReleaseUnusedViews();
            return view;
        }

        // Views of destroyed cameras and views that did not render for UnusedViewFrames frames release their state. A view
        // with a readback that did not complete waits for it.
        private void ReleaseUnusedViews()
        {
            int oldest = Time.renderedFrameCount - UnusedViewFrames;
            foreach (KeyValuePair<Camera, VgView> pair in _views)
            {
                if ((pair.Key == null || pair.Value.LastFrame < oldest) && !pair.Value.StatisticsPending &&
                    !pair.Value.TilesPending)
                {
                    _released.Add(pair.Key);
                }
            }
            foreach (Camera camera in _released)
            {
                _views[camera].Dispose();
                _views.Remove(camera);
            }
            _released.Clear();
        }

        // The scene publishes its changes (and their shadow regions) before any camera of the frame plans its shadows:
        // Looga Shadows plans its caches when it queues its passes, before the visibility pass of this renderer records.
        private void OnBeginContextRendering(ScriptableRenderContext context, List<Camera> cameras)
        {
            if (_disposed || !Scene.IsSupported) return;

            Scene.BeginStreamingFrame();
            Scene.Flush();
        }

        // The cached shadow levels and pages keep the casters of earlier frames: a change of the casters (on, off, another
        // cut) redraws them all.
        private static void InvalidateShadowCaches()
        {
            LoogaShadowCasterScene scene = LoogaShadowCasters.Scene;
            if (scene != null)
            {
                scene.InvalidateAll();
            }
            else
            {
                LoogaSoft.Instancing.InstanceShadowSplits.NotifyStaticCastersChanged();
            }
        }

        /// <summary>True when the renderer draws the shadows of the camera in this frame (its passes are queued).</summary>
        internal bool DrawsShadowsFor(Camera camera)
        {
            return _castShadows && camera != null && camera == _queuedCamera && _queuedFrame == Time.renderedFrameCount;
        }

        /// <summary>The capacity settings of the shadow views. Each shadow view has its own capacities with these settings.</summary>
        internal VgCapacity ShadowCapacity => _shadowCapacity;

        #region Capacities
        // Records an asynchronous readback of the statistics of the view's frame (one request at a time). The callback
        // grows the cluster lists of the view's capacity for the next frames.
        internal void RequestStatistics(CommandBuffer cmd, VgView view)
        {
            if (view.StatisticsPending || !SystemInfo.supportsAsyncGPUReadback) return;

            view.StatisticsPending = true;
            view.RequestListCapacity = view.ListCapacity;
            view.ListCapacities.CopyTo(view.RequestListCapacities);
            view.RequestDeferredCapacity = view.DeferredCapacity;
            view.RequestBrickCapacity = view.BrickCapacity;
            view.RequestPartInstanceCapacity = view.PartInstanceCapacity;
            view.RequestRedrawOnOverflow = view.RedrawOnOverflow;
            view.RequestShadowLevel = view.ShadowLevel;
            view.RequestHasShadowPages = view.HasShadowPages;
            view.RequestShadowPages = view.ShadowPages;
            view.OnStatistics ??= request => OnStatisticsReadback(view, request);
            cmd.RequestAsyncReadback(view.Statistics, view.OnStatistics);
        }

        // Records an asynchronous readback of the tile overflow and the tile count of all bins of the view's frame.
        private void RequestTiles(CommandBuffer cmd, VgView view)
        {
            if (view.TilesPending || !SystemInfo.supportsAsyncGPUReadback) return;

            view.TilesPending = true;
            view.OnTiles ??= request => OnTilesReadback(view, request);
            cmd.RequestAsyncReadback(view.BinData, 8, VgView.BinOverflowWord * 4, view.OnTiles);
        }

        private void OnStatisticsReadback(VgView view, AsyncGPUReadbackRequest request)
        {
            view.StatisticsPending = false;
            if (_disposed || view.IsDisposed || request.hasError) return;

            NativeArray<uint> words = request.GetData<uint>();
            view.LastStatistics = ToStatistics(words.AsReadOnlySpan(), view.RequestListCapacities,
                view.RequestDeferredCapacity, view.RequestBrickCapacity, view.RequestPartInstanceCapacity);
            view.HasLastStatistics = true;
            int version = view.Capacity.Version;
            Span<int> counts = stackalloc int[VgFrameBuffers.MaximumLists];
            ReadListCounts(words.AsReadOnlySpan(), view.LastStatistics.LargestList, counts);
            view.Capacity.Update(counts, view.LastStatistics.DeferredClusters, view.LastStatistics.LargestBrickList,
                view.LastStatistics.PartInstances);
            // A grown hierarchy list: the frame dropped node or candidate entries (some clusters did not draw).
            bool hierarchyGrew = view.GrowHierarchyLists(words.AsReadOnlySpan());
            if (hierarchyGrew && _views.ContainsValue(view))
            {
                _hierarchyNodeMinimum = Math.Max(_hierarchyNodeMinimum, view.HierarchyNodeCapacity);
                _hierarchyCandidateMinimum = Math.Max(_hierarchyCandidateMinimum, view.HierarchyCandidateCapacity);
            }
            bool cameraView = _views.ContainsValue(view);
            if (cameraView && ((view.LastStatistics.Overflow && view.Capacity.Version != version) || hierarchyGrew))
            {
                CameraListsGrew?.Invoke();
            }
            // Some clusters of the overflowed fill are missing in the level cache. The grown lists fit in the next fill.
            // A view at the maximum capacity does not grow, so it does not redraw again and again. Only the fill's pages
            // redraw (a GPU-owned page table), else the fill's level. A redraw of all levels needs much larger lists, so it
            // overflowed again (two full redraws of about 150 ms each in Kubera World, 2026-12-09).
            if (view.RequestRedrawOnOverflow &&
                ((view.LastStatistics.Overflow && view.Capacity.Version != version) || hierarchyGrew))
            {
                if (view.RequestHasShadowPages && LoogaShadowRendererFeature.RefillPages(view.RequestShadowPages))
                {
                    return;
                }

                if (view.RequestShadowLevel >= 0)
                {
                    LoogaShadowRendererFeature.InvalidateCachedShadows(view.RequestShadowLevel);
                }
                else
                {
                    LoogaShadowRendererFeature.InvalidateCachedShadows();
                }
            }
        }

        private void OnTilesReadback(VgView view, AsyncGPUReadbackRequest request)
        {
            view.TilesPending = false;
            if (_disposed || view.IsDisposed || request.hasError) return;

            NativeArray<uint> words = request.GetData<uint>();
            if (words[0] == 0u) return;

            int total = (int)Math.Min(words[1], int.MaxValue / 2);
            _tileListMinimum = Math.Max(_tileListMinimum, VgCapacity.Grow(0, total, int.MaxValue / 2));
        }

        // The tile list capacity of a frame: the initial size of the screen, or the size that an earlier overflow needed.
        private int TileCapacity(int width, int height)
        {
            int initial = (int)Math.Min(Math.Ceiling(VgView.TileCount(width, height) * (double)_tileListFactor),
                int.MaxValue / 2);
            return Math.Max(1, Math.Max(initial, _tileListMinimum));
        }

        // The count of each list (statistics words from VgView.StatisticsListWord). Statistics of a cull shader without
        // the per-list words (all zero while the largest count is not) give every list the largest count.
        private static void ReadListCounts(ReadOnlySpan<uint> words, int largest, Span<int> counts)
        {
            bool perList = false;
            for (int list = 0; list < counts.Length; list++)
            {
                int word = VgView.StatisticsListWord + list;
                counts[list] = word < words.Length ? (int)Math.Min(words[word], int.MaxValue) : 0;
                perList |= counts[list] > 0;
            }
            if (!perList) counts.Fill(largest);
        }

        // listCapacities: the capacity of each list in the frame (index = list number; 0 = no list).
        private static VgViewStatistics ToStatistics(ReadOnlySpan<uint> words, ReadOnlySpan<int> listCapacities,
            int deferredCapacity, int brickCapacity, int partCapacity)
        {
            int largest = (int)Math.Min(words[3], int.MaxValue);
            int deferred = (int)Math.Min(words[5], int.MaxValue);
            int bricks = (int)Math.Min(words[8], int.MaxValue);
            int parts = (int)Math.Min(Math.Max(words[9], words[10]), int.MaxValue);
            Span<int> counts = stackalloc int[VgFrameBuffers.MaximumLists];
            ReadListCounts(words, largest, counts);
            int listCapacity = 0;
            bool listOverflow = false;
            for (int list = 0; list < counts.Length && list < listCapacities.Length; list++)
            {
                listCapacity = Math.Max(listCapacity, listCapacities[list]);
                listOverflow |= listCapacities[list] > 0 && counts[list] > listCapacities[list];
            }
            return new VgViewStatistics
            {
                VisibleInstances = (int)words[0],
                SelectedClusters = (int)words[1],
                SelectedTriangles = words[2],
                LargestList = largest,
                DeferredInstances = (int)words[4],
                DeferredClusters = deferred,
                PostClusters = (int)words[6],
                SoftwareClusters = (int)words[7],
                LargestBrickList = bricks,
                ListCapacity = listCapacity,
                DeferredCapacity = deferredCapacity,
                BrickCapacity = brickCapacity,
                PartInstances = parts,
                DroppedPartInstances = (int)Math.Min(words[11], int.MaxValue),
                PartInstanceCapacity = partCapacity,
                HierarchyNodes = words.Length > VgView.HierarchyNodesWord + 1 ?
                    (int)Math.Min(words[VgView.HierarchyNodesWord], int.MaxValue) : 0,
                HierarchyCandidates = words.Length > VgView.HierarchyNodesWord + 1 ?
                    (int)Math.Min(words[VgView.HierarchyNodesWord + 1], int.MaxValue) : 0,
                Overflow = listOverflow || deferred > deferredCapacity || bricks > brickCapacity || words[11] > 0u
            };
        }
        #endregion

        /// <summary>
        /// Records the visibility work of a camera into a command buffer outside URP (tools and benchmarks): the
        /// given steps of both passes into the given targets. A step that is not recorded keeps the result of its last
        /// run (for example, the rasters without the selection draw the last selected lists). The visibility target must
        /// be R32G32 UInt, the depth target a depth buffer of the same size. In buffer mode
        /// (<see cref="UsesVisibilityBuffer"/>) the visibility goes into the visibility buffer, and the visibility target
        /// is not used. Call <see cref="VgScene.Flush"/> first.
        /// </summary>
        internal void RecordStandalone(CommandBuffer cmd, Camera camera, int width, int height,
            RenderTargetIdentifier visibility, RenderTargetIdentifier depth, VgStandaloneSteps steps)
        {
            if (!IsSupported || Scene.Instances == null || Scene.MeshData == null) return;

            VgView view = GetView(camera);
            VgViewParameters parameters = ViewParameters(camera, width, height, camera.projectionMatrix,
                camera.worldToCameraMatrix);
            var pass = new VisibilityPassData
            {
                Owner = this,
                View = view,
                Parameters = parameters,
                ListProperties = _visibilityPass.ListProperties,
                VisibilityPass = _visibilityPass.VisibilityPassIndex,
                MergePass = _visibilityPass.MergePassIndex
            };
            if ((steps & VgStandaloneSteps.MainSelection) != 0)
            {
                view.RecordMain(cmd, Scene, parameters, steps);
                RequestStatisticsAfterSelection(cmd, view, parameters, steps);
            }
            // A selection-only recording binds no target, so its timing has no render target change.
            const VgStandaloneSteps TargetSteps = VgStandaloneSteps.ClearTargets | VgStandaloneSteps.RasterClear |
                VgStandaloneSteps.HardwareBins | VgStandaloneSteps.SoftwareRaster | VgStandaloneSteps.Merge |
                VgStandaloneSteps.Hzb | VgStandaloneSteps.PostRasters;
            if ((steps & TargetSteps) == 0)
            {
                if (parameters.Occlusion && (steps & VgStandaloneSteps.PostSelection) != 0)
                {
                    view.RecordPost(cmd, Scene, parameters);
                    RequestStatistics(cmd, view);
                }
                return;
            }
            cmd.SetViewProjectionMatrices(camera.worldToCameraMatrix, camera.projectionMatrix);
            view.BindForDraws(cmd, Scene);
            view.SetVisibilitySource(parameters);
            bool buffer = parameters.VisibilityBuffer;
            if (buffer)
            {
                cmd.SetRenderTarget(depth);
            }
            else
            {
                cmd.SetRenderTarget(visibility, depth);
            }
            if ((steps & VgStandaloneSteps.ClearTargets) != 0)
            {
                // The clear depth is the non-reversed far value: Unity converts it for reversed Z.
                cmd.ClearRenderTarget(buffer ? RTClearFlags.Depth : RTClearFlags.ColorDepth, Color.clear, 1f, 0);
            }
            if ((steps & VgStandaloneSteps.RasterClear) != 0)
            {
                view.RecordRasterClear(cmd, parameters);
            }
            DrawPassSteps(cmd, pass, visibility, depth, Scene, _material, 0, steps);
            if ((steps & VgStandaloneSteps.Hzb) != 0)
            {
                // Unbind the depth before the pyramid build reads it.
                cmd.SetRenderTarget(buffer ? new RenderTargetIdentifier(_placeholderTexture) : visibility);
                view.RecordHzb(cmd, depth, parameters);
            }
            if (!parameters.Occlusion) return;

            if ((steps & VgStandaloneSteps.PostSelection) != 0)
            {
                view.RecordPost(cmd, Scene, parameters);
                RequestStatistics(cmd, view);
            }
            if ((steps & VgStandaloneSteps.PostRasters) != 0)
            {
                view.BindForDraws(cmd, Scene);
                DrawPassSteps(cmd, pass, visibility, depth, Scene, _material, 1, VgStandaloneSteps.All);
            }
        }

        // A standalone recording reads the statistics after the last selection step that it records.
        private void RequestStatisticsAfterSelection(CommandBuffer cmd, VgView view, in VgViewParameters parameters,
            VgStandaloneSteps steps)
        {
            bool post = parameters.Occlusion && (steps & VgStandaloneSteps.PostSelection) != 0;
            if (!post && (steps & VgStandaloneSteps.SelectionFinish) != 0)
            {
                RequestStatistics(cmd, view);
            }
        }

        /// <summary>
        /// Records the shadow caster work of the last Looga Shadows frame again, outside URP (tools and benchmarks). For
        /// each level view of that frame (cache rects are left out): the selection with select, and with draw a clear of
        /// the depth target and the caster draws, with the level tile mapped onto the whole target. The depth target
        /// must be a depth buffer of <see cref="LastShadowTileSize"/> texels. Returns the number of level views.
        /// </summary>
        internal int RecordLastShadowViews(CommandBuffer cmd, RenderTargetIdentifier depth, bool select, bool draw)
        {
            return _shadowCaster.RecordLastViews(cmd, depth, select, draw);
        }

        /// <summary>The level tile size of the last Looga Shadows frame, in texels (0 before the first frame).</summary>
        internal int LastShadowTileSize => _shadowCaster.LastTileSize;

        /// <summary>
        /// Records the material resolve of a camera outside URP (tools and benchmarks): the tile classification (with
        /// more than one bin) and the VgResolve draws of all bins into the given G-buffer targets. Call
        /// <see cref="RecordStandalone"/> first: it fills the visibility target, the depth and the visible lists. The
        /// URP camera globals that the materials read are set here (view projection, screen size, camera position);
        /// lights and shadows keep the global state of the last URP frame.
        /// </summary>
        internal void RecordResolveStandalone(CommandBuffer cmd, Camera camera, int width, int height,
            RenderTargetIdentifier visibility, RenderTargetIdentifier depth, RenderTargetIdentifier[] gBuffer)
        {
            if (!IsSupported || Scene.MaterialBinCount == 0) return;

            VgView view = GetView(camera);
            cmd.SetViewProjectionMatrices(camera.worldToCameraMatrix, camera.projectionMatrix);
            cmd.SetGlobalVector(ScaledScreenParamsId, new Vector4(width, height, 1f + 1f / width, 1f + 1f / height));
            cmd.SetGlobalVector(WorldSpaceCameraPosId, camera.transform.position);
            RecordResolve(cmd, this, view, visibility, gBuffer, depth, width, height, _standaloneProperties);
        }

        /// <summary>
        /// Records a debug view of a camera outside URP (tools and image checks). The draw colors the pixels of the
        /// visibility target in the color target. It uses the depth with the visibility depth. Call
        /// <see cref="RecordStandalone"/> first: it fills the visibility target, the depth and the visible lists.
        /// </summary>
        internal void RecordDebugStandalone(CommandBuffer cmd, Camera camera, RenderTargetIdentifier visibility,
            RenderTargetIdentifier depth, RenderTargetIdentifier color, VgDebugView debugView)
        {
            if (!IsSupported || debugView == VgDebugView.Off) return;

            int debugPass = _material.FindPass("VgDebug");
            if (debugPass < 0) return;

            VgView view = GetView(camera);
            cmd.SetViewProjectionMatrices(camera.worldToCameraMatrix, camera.projectionMatrix);
            view.BindForDraws(cmd, Scene);
            cmd.SetRenderTarget(color, depth);
            cmd.SetGlobalInt(DebugViewId, (int)debugView);
            BindVisibility(cmd, view, visibility);
            cmd.DrawProcedural(Matrix4x4.identity, _material, debugPass, MeshTopology.Triangles, 3);
        }

        // The resolve of one view: tile classification in tile mode, then one draw for each material bin (full screen,
        // or one quad for each tile of the bin) into the G-buffer targets and the depth with the visibility depth.
        private static void RecordResolve(CommandBuffer cmd, VgCameraRenderer owner, VgView view,
            RenderTargetIdentifier visibility, RenderTargetIdentifier[] targets, RenderTargetIdentifier depth, int width,
            int height, MaterialPropertyBlock properties)
        {
            VgScene scene = owner.Scene;
            // The values of the shader constants VG_RESOLVE_* (LoogaVgResolve.hlsl).
            int mode = owner.Binning switch
            {
                VgResolveBinning.FullScreen => scene.MaterialBinCount > 1 ? 1 : 0,
                VgResolveBinning.Tiles => 2,
                _ => scene.MaterialBinCount > 1 ? 2 : 0
            };
            RenderTargetIdentifier texture = view.VisibilityFromBuffer ?
                new RenderTargetIdentifier(owner._placeholderTexture) : visibility;
            if (mode == 2)
            {
                view.RecordClassify(cmd, scene, texture, owner._placeholderBuffer, width, height,
                    owner.TileCapacity(width, height));
                owner.RequestTiles(cmd, view);
            }
            // The bin (and the voxel of a brick pixel) of each pixel from the tile classification, so a bin draw skips the
            // pixels of the other bins of its tiles before their record loads (LoogaVgResolve.hlsl _VgPixelBins).
            bool pixelBins = mode == 2 && view.PixelBins != null;
            cmd.SetGlobalTexture(VgView.PixelBinsId, pixelBins ? view.PixelBins : owner._placeholderPixelBins);
            cmd.SetGlobalInt(VgView.PixelBinsValidId, pixelBins ? 1 : 0);
            cmd.SetRenderTarget(targets, depth);
            view.BindForDraws(cmd, scene);
            owner.BindVisibility(cmd, view, texture);
            cmd.SetGlobalInt(ResolveModeId, mode);
            SetAmbientProbe(properties);
            // Compute shading needs the pixel bins: the copy pass writes only the pixels of its bin.
            bool compute = owner.ComputeShading && pixelBins && VgComputeShading.Supported;
            if (compute)
            {
                owner._computeShading.Record(cmd, scene, view, width, height, ResolveBinId, ProbeIds, s_AmbientProbe);
            }
            cmd.BeginSample(ResolveDrawsSample);
            for (int bin = 0; bin < scene.MaterialBinSlots; bin++)
            {
                Material material = scene.GetMaterialBin(bin);
                if (material == null) continue;

                // The shader of a material can change after the instance was added.
                int resolvePass = -1;
                if (!compute || !owner._computeShading.Shades(material, out resolvePass))
                {
                    resolvePass = material.FindPass(VgScene.ResolvePassName);
                }
                if (resolvePass < 0) continue;

                // A command buffer copies the property values at each draw, so one block serves all bins.
                properties.SetInteger(ResolveBinId, bin);
                if (mode == 2)
                {
                    cmd.DrawProceduralIndirect(Matrix4x4.identity, material, resolvePass, MeshTopology.Triangles,
                        view.BinArguments, bin * 16, properties);
                }
                else
                {
                    cmd.DrawProcedural(Matrix4x4.identity, material, resolvePass, MeshTopology.Triangles, 3, 1,
                        properties);
                }
            }
            cmd.EndSample(ResolveDrawsSample);
        }

        // Binds the visibility of the view's last visibility pass for the readers (LoogaVgData.hlsl VgLoadVisibility):
        // the visibility buffer, or the render texture without 64-bit atomics. The unused source gets a placeholder.
        private void BindVisibility(CommandBuffer cmd, VgView view, RenderTargetIdentifier texture)
        {
            bool buffer = view.VisibilityFromBuffer;
            cmd.SetGlobalInt(VisibilityFromBufferId, buffer ? 1 : 0);
            cmd.SetGlobalInt(VisibilityWidthId, view.VisibilityWidth);
            cmd.SetGlobalBuffer(VisibilityBufferId, view.VisibilityBuffer ?? _placeholderBuffer);
            cmd.SetGlobalTexture(VisibilityTextureId, buffer ? new RenderTargetIdentifier(_placeholderTexture) : texture);
        }

        // A procedural draw has no renderer, so its per-draw probe values are empty. The resolve uses the scene ambient
        // probe for all instances (per-instance probes are not supported yet).
        private static void SetAmbientProbe(MaterialPropertyBlock properties)
        {
            SphericalHarmonicsL2 sh = RenderSettings.ambientProbe;
            for (int channel = 0; channel < 3; channel++)
            {
                s_AmbientProbe[channel] = new Vector4(sh[channel, 3], sh[channel, 1], sh[channel, 2],
                    sh[channel, 0] - sh[channel, 6]);
                s_AmbientProbe[3 + channel] = new Vector4(sh[channel, 4], sh[channel, 5], sh[channel, 6] * 3f,
                    sh[channel, 7]);
            }
            s_AmbientProbe[6] = new Vector4(sh[0, 8], sh[1, 8], sh[2, 8], 1f);
            for (int index = 0; index < ProbeIds.Length; index++)
            {
                properties.SetVector(ProbeIds[index], s_AmbientProbe[index]);
            }
        }

        private VgViewParameters ViewParameters(UniversalCameraData cameraData)
        {
            return ViewParameters(cameraData.camera, cameraData.cameraTargetDescriptor.width,
                cameraData.cameraTargetDescriptor.height, cameraData.GetProjectionMatrix(), cameraData.GetViewMatrix());
        }

        // The jittered projection and the view matrix are those of the hardware raster.
        private VgViewParameters ViewParameters(Camera camera, int width, int height, Matrix4x4 projection,
            Matrix4x4 viewMatrix)
        {
            bool orthographic = camera.orthographic;
            float pixelsPerUnit = orthographic ? height / (2f * camera.orthographicSize) :
                height / (2f * Mathf.Tan(camera.fieldOfView * 0.5f * Mathf.Deg2Rad));
            return new VgViewParameters
            {
                Camera = camera,
                LodPosition = camera.transform.position,
                PixelsPerUnit = pixelsPerUnit,
                Orthographic = orthographic,
                ErrorPixels = ErrorPixels,
                CullingMatrix = camera.cullingMatrix,
                SoftwarePixels = UsesSoftwareRaster ? Mathf.Min(SoftwarePixels, 64f) : 0f,
                SoftwareTriangleArea = SoftwareTriangleArea,
                // The visibility target is a render texture: flipped projections, as in the hardware raster.
                CameraViewProjection = GL.GetGPUProjectionMatrix(camera.nonJitteredProjectionMatrix, true) *
                    camera.worldToCameraMatrix,
                RasterViewProjection = GL.GetGPUProjectionMatrix(projection, true) * viewMatrix,
                Width = width,
                Height = height,
                Occlusion = Occlusion,
                VisibilityBuffer = UsesVisibilityBuffer,
                ListCapacities = _capacity,
                ListCapacity = _capacity.List,
                DeferredCapacity = _capacity.Deferred,
                BrickCapacity = _capacity.Bricks,
                PartInstanceCapacity = _capacity.PartInstances
            };
        }

        #region Passes
        private sealed class FrameData : ContextItem
        {
            // The visibility render texture (null in buffer mode, where VgView holds the source).
            public TextureHandle Visibility;
            public VgView View;
            public int Width;
            public int Height;

            public override void Reset()
            {
                Visibility = TextureHandle.nullHandle;
                View = null;
                Width = 0;
                Height = 0;
            }
        }

        private sealed class VisibilityPassData
        {
            public VgCameraRenderer Owner;
            public VgView View;
            public VgViewParameters Parameters;
            public TextureHandle Visibility;
            public TextureHandle Depth;
            public TextureHandle CameraDepth;
            public MaterialPropertyBlock[] ListProperties;
            public int VisibilityPass;
            public int DepthCopyPass;
            public int MergePass;
        }

        // Before the G-buffer: the selection, the visibility raster into the visibility target and the camera depth,
        // and the depth copy into a separate camera depth texture.
        private sealed class VisibilityPass : ScriptableRenderPass
        {
            private static readonly int ListId = Shader.PropertyToID("_VgList");

            private readonly VgCameraRenderer _owner;
            private readonly MaterialPropertyBlock[] _listProperties = new MaterialPropertyBlock[VgView.ListCount];
            private readonly int _visibilityPass;
            private readonly int _depthCopyPass;
            private readonly int _mergePass;


            public MaterialPropertyBlock[] ListProperties => _listProperties;
            public int VisibilityPassIndex => _visibilityPass;
            public int MergePassIndex => _mergePass;

            public VisibilityPass(VgCameraRenderer owner)
            {
                _owner = owner;
                for (int list = 0; list < _listProperties.Length; list++)
                {
                    _listProperties[list] = new MaterialPropertyBlock();
                    _listProperties[list].SetInt(ListId, list);
                }
                if (owner._material != null)
                {
                    _visibilityPass = owner._material.FindPass("VgVisibility");
                    _depthCopyPass = owner._material.FindPass("VgDepthCopy");
                    _mergePass = owner._material.FindPass("VgMerge");
                }
            }

            public override void RecordRenderGraph(RenderGraph renderGraph, ContextContainer frameData)
            {
                VgScene scene = _owner.Scene;
                scene.Flush();
                if (scene.Instances == null || scene.MeshData == null || scene.IsEmpty) return;

                var resources = frameData.Get<UniversalResourceData>();
                var cameraData = frameData.Get<UniversalCameraData>();
                RenderTextureDescriptor target = cameraData.cameraTargetDescriptor;
                VgViewParameters parameters = _owner.ViewParameters(cameraData);
                // In buffer mode the visibility buffer of the software raster holds the visibility: no render texture.
                TextureHandle visibility = parameters.VisibilityBuffer ? TextureHandle.nullHandle :
                    renderGraph.CreateTexture(new TextureDesc(target.width, target.height)
                    {
                        colorFormat = GraphicsFormat.R32G32_UInt,
                        filterMode = FilterMode.Point,
                        name = "Looga VG Visibility"
                    });
                VgView view = _owner.GetView(cameraData.camera);
                FrameData frame = frameData.Create<FrameData>();
                frame.Visibility = visibility;
                frame.View = view;
                frame.Width = target.width;
                frame.Height = target.height;

                using IUnsafeRenderGraphBuilder builder = renderGraph.AddUnsafePass("Looga VG Visibility",
                    out VisibilityPassData data);
                data.Owner = _owner;
                data.View = view;
                data.Parameters = parameters;
                data.Visibility = visibility;
                data.Depth = resources.activeDepthTexture;
                data.ListProperties = _listProperties;
                data.VisibilityPass = _visibilityPass;
                data.DepthCopyPass = _depthCopyPass;
                data.MergePass = _mergePass;
                if (visibility.IsValid())
                {
                    builder.UseTexture(visibility, AccessFlags.ReadWrite);
                }
                builder.UseTexture(resources.activeDepthTexture, AccessFlags.ReadWrite);
                // With a depth prepass the camera depth texture is a separate target: screen-space effects read it.
                TextureHandle cameraDepth = resources.cameraDepthTexture;
                data.CameraDepth = cameraDepth.IsValid() && !cameraDepth.Equals(resources.activeDepthTexture) ?
                    cameraDepth : TextureHandle.nullHandle;
                if (data.CameraDepth.IsValid())
                {
                    builder.UseTexture(data.CameraDepth, AccessFlags.ReadWrite);
                }
                builder.AllowPassCulling(false);
                builder.AllowGlobalStateModification(true);
                builder.SetRenderFunc((VisibilityPassData pass, UnsafeGraphContext context) => Render(pass, context));
            }

            private static void Render(VisibilityPassData pass, UnsafeGraphContext context)
            {
                CommandBuffer cmd = CommandBufferHelpers.GetNativeCommandBuffer(context.cmd);
                VgScene scene = pass.Owner.Scene;
                Material material = pass.Owner._material;
                // Main pass against the previous frame's pyramid, this frame's pyramid, then the post pass for the
                // hidden work. Each pass rasters its hardware bins and its software list into the same targets.
                bool buffer = pass.Parameters.VisibilityBuffer;
                RenderTargetIdentifier visibility = buffer ? new RenderTargetIdentifier(pass.Owner._placeholderTexture) :
                    pass.Visibility;
                pass.View.SetVisibilitySource(pass.Parameters);
                using (new ProfilingScope(cmd, SelectMainSampler))
                {
                    pass.View.RecordMain(cmd, scene, pass.Parameters);
                }
                pass.View.BindForDraws(cmd, scene);
                if (!buffer)
                {
                    cmd.SetRenderTarget(visibility, pass.Depth);
                    cmd.ClearRenderTarget(RTClearFlags.Color, Color.clear, 1f, 0);
                }
                pass.View.RecordRasterClear(cmd, pass.Parameters);
                DrawPassSteps(cmd, pass, visibility, pass.Depth, scene, material, 0, VgStandaloneSteps.All);
                // Unbind the depth before the pyramid build reads it.
                cmd.SetRenderTarget(visibility);
                using (new ProfilingScope(cmd, HzbBuildSampler))
                {
                    pass.View.RecordHzb(cmd, pass.Depth, pass.Parameters);
                }
                if (pass.Parameters.Occlusion)
                {
                    using (new ProfilingScope(cmd, SelectPostSampler))
                    {
                        pass.View.RecordPost(cmd, scene, pass.Parameters);
                    }
                    pass.View.BindForDraws(cmd, scene);
                    DrawPassSteps(cmd, pass, visibility, pass.Depth, scene, material, 1, VgStandaloneSteps.All);
                }
                pass.Owner.RequestStatistics(cmd, pass.View);
                pass.Owner.BindVisibility(cmd, pass.View, visibility);
                if (pass.CameraDepth.IsValid())
                {
                    cmd.SetRenderTarget(pass.CameraDepth, pass.Depth);
                    cmd.DrawProcedural(Matrix4x4.identity, material, pass.DepthCopyPass, MeshTopology.Triangles, 3);
                }
            }
        }

        // The hardware bins of a pass, then its software list and the merge. The main pass needs a clear software raster
        // target (VgView.RecordRasterClear). In buffer mode the hardware bins write the visibility buffer (a depth-only
        // target with the buffer as random write target), and the merge writes only the depth of the software raster.
        private static void DrawPassSteps(CommandBuffer cmd, VisibilityPassData pass, RenderTargetIdentifier visibility,
            RenderTargetIdentifier depth, VgScene scene, Material material, int passIndex, VgStandaloneSteps steps)
        {
            VgCameraRenderer owner = pass.Owner;
            bool buffer = pass.Parameters.VisibilityBuffer;
            if (buffer)
            {
                cmd.SetRenderTarget(depth);
            }
            else
            {
                cmd.SetRenderTarget(visibility, depth);
            }
            if ((steps & VgStandaloneSteps.HardwareBins) != 0)
            {
                Material binMaterial = buffer ? owner._atomicMaterial : material;
                int binPass = buffer ? owner._atomicVisibilityPass : pass.VisibilityPass;
                if (buffer)
                {
                    pass.View.BindVisibilityTarget(cmd, pass.Parameters);
                }
                using (new ProfilingScope(cmd, HardwareBinsSampler))
                {
                    for (int bin = 0; bin < VgView.HardwareLists; bin++)
                    {
                        int list = passIndex * VgView.PassLists + bin;
                        cmd.DrawProceduralIndirect(Matrix4x4.identity, binMaterial, binPass, MeshTopology.Triangles,
                            pass.View.DrawArguments, VgView.ListArgumentsOffset(list), pass.ListProperties[list]);
                    }
                }
                if (scene.MaskedBinCount > 0)
                {
                    using (new ProfilingScope(cmd, MaskedBinsSampler))
                    {
                        DrawMaskedBins(cmd, scene, owner._maskedProperties, VgScene.MaskedVisibilityPassName,
                            pass.View, VgView.ListCount + passIndex, passIndex);
                    }
                }
                if (buffer)
                {
                    cmd.ClearRandomWriteTargets();
                }
            }
            if ((steps & VgStandaloneSteps.SoftwareRaster) != 0)
            {
                pass.View.RecordRaster(cmd, scene, pass.Parameters, passIndex);
            }
            if ((steps & VgStandaloneSteps.Merge) != 0 && pass.View.BindRasterTarget(cmd, pass.Parameters, passIndex))
            {
                if (buffer)
                {
                    cmd.SetRenderTarget(depth);
                    cmd.DrawProceduralIndirect(Matrix4x4.identity, owner._atomicMaterial, owner._depthEmitPass,
                        MeshTopology.Triangles, pass.View.DrawArguments, VgView.MergeArgumentsOffset(passIndex));
                }
                else
                {
                    cmd.SetRenderTarget(visibility, depth);
                    cmd.DrawProceduralIndirect(Matrix4x4.identity, material, pass.MergePass, MeshTopology.Triangles,
                        pass.View.DrawArguments, VgView.MergeArgumentsOffset(passIndex));
                }
            }
        }

        /// <summary>
        /// Draws the masked list of a pass once for each masked material bin and size region (VgView.MaskedBins), with
        /// the given pass of the bin's material: each draw takes the clusters of its masked raster bin record (size
        /// region b with the vertices of size bin b; VgView.MaskedDrawArguments). The render state, the targets and the
        /// scene buffers are those of the opaque hardware bins.
        /// </summary>
        internal static void DrawMaskedBins(CommandBuffer cmd, VgScene scene, MaterialPropertyBlock properties,
            string passName, VgView view, int list, int pass)
        {
            cmd.SetGlobalBuffer(MaterialBinsId, scene.MaterialBins);
            properties.SetInt(MaskedListId, list);
            for (int bin = 0; bin < scene.MaterialBinSlots; bin++)
            {
                if (!scene.IsMaskedBin(bin)) continue;

                Material material = scene.GetMaterialBin(bin);
                int passIndex = material.FindPass(passName);
                if (passIndex < 0) continue;

                properties.SetInt(MaskedBinId, bin);
                for (int region = 0; region < VgView.MaskedBins; region++)
                {
                    GraphicsBuffer arguments = view.MaskedDrawArguments(properties, pass, region, bin, out int offset);
                    if (arguments == null) continue;

                    cmd.DrawProceduralIndirect(Matrix4x4.identity, material, passIndex, MeshTopology.Triangles,
                        arguments, offset, properties);
                }
            }
        }

        // After the G-buffer pass: each material bin writes its material into the G-buffer for its virtual geometry
        // pixels (the VgResolve pass of the material, LoogaVgResolve.hlsl). Deferred rendering paths only.
        private sealed class ResolvePass : ScriptableRenderPass
        {
            private readonly VgCameraRenderer _owner;
            private readonly MaterialPropertyBlock _properties = new();
            // The most G-buffer targets of URP (RenderGraphUtils.GBufferSize, internal).
            private const int MaximumTargets = 7;

            // Target arrays for each G-buffer target count, so that a frame allocates nothing.
            private readonly TextureHandle[][] _handles = new TextureHandle[MaximumTargets + 1][];
            private readonly RenderTargetIdentifier[][] _targets = new RenderTargetIdentifier[MaximumTargets + 1][];
            private bool _reportedNoGBuffer;

            private sealed class PassData
            {
                public VgCameraRenderer Owner;
                public VgView View;
                public TextureHandle Visibility;
                public TextureHandle Depth;
                public TextureHandle[] GBuffer;
                public RenderTargetIdentifier[] Targets;
                public MaterialPropertyBlock Properties;
                public int Width;
                public int Height;
            }

            public ResolvePass(VgCameraRenderer owner)
            {
                _owner = owner;
            }

            public override void RecordRenderGraph(RenderGraph renderGraph, ContextContainer frameData)
            {
                if (!frameData.Contains<FrameData>()) return;

                FrameData frame = frameData.Get<FrameData>();
                if (frame.View == null || _owner.Scene.MaterialBinCount == 0) return;

                var resources = frameData.Get<UniversalResourceData>();
                TextureHandle[] gBuffer = resources.gBuffer;
                if (gBuffer == null || gBuffer.Length == 0 || !gBuffer[0].IsValid())
                {
                    if (!_reportedNoGBuffer)
                    {
                        Debug.LogWarning("Looga virtual geometry needs the Deferred or Deferred+ rendering path: the " +
                            "camera has no G-buffer, so the virtual geometry materials did not draw.");
                        _reportedNoGBuffer = true;
                    }
                    return;
                }
                int targetCount = 0;
                while (targetCount < gBuffer.Length && targetCount < MaximumTargets &&
                    gBuffer[targetCount].IsValid())
                {
                    targetCount++;
                }
                _handles[targetCount] ??= new TextureHandle[targetCount];
                _targets[targetCount] ??= new RenderTargetIdentifier[targetCount];
                using IUnsafeRenderGraphBuilder builder = renderGraph.AddUnsafePass("Looga VG Resolve",
                    out PassData data);
                data.Owner = _owner;
                data.View = frame.View;
                data.Visibility = frame.Visibility;
                data.Depth = resources.activeDepthTexture;
                data.GBuffer = _handles[targetCount];
                data.Targets = _targets[targetCount];
                data.Properties = _properties;
                data.Width = frame.Width;
                data.Height = frame.Height;
                if (frame.Visibility.IsValid())
                {
                    builder.UseTexture(frame.Visibility, AccessFlags.Read);
                }
                builder.UseTexture(resources.activeDepthTexture, AccessFlags.ReadWrite);
                for (int target = 0; target < targetCount; target++)
                {
                    data.GBuffer[target] = gBuffer[target];
                    builder.UseTexture(gBuffer[target], AccessFlags.ReadWrite);
                }
                // The materials read the decal buffers, as in the URP G-buffer pass. The screen-space irradiance texture
                // stays bound from the G-buffer pass (its handle is internal in URP 17.3).
                foreach (TextureHandle handle in resources.dBuffer)
                {
                    if (!handle.IsValid()) continue;

                    builder.UseTexture(handle, AccessFlags.Read);
                }
                builder.AllowPassCulling(false);
                builder.AllowGlobalStateModification(true);
                builder.SetRenderFunc((PassData pass, UnsafeGraphContext context) => Render(pass, context));
            }

            private static void Render(PassData pass, UnsafeGraphContext context)
            {
                CommandBuffer cmd = CommandBufferHelpers.GetNativeCommandBuffer(context.cmd);
                for (int target = 0; target < pass.Targets.Length; target++)
                {
                    pass.Targets[target] = pass.GBuffer[target];
                }
                RenderTargetIdentifier visibility = pass.Visibility.IsValid() ? pass.Visibility :
                    new RenderTargetIdentifier(pass.Owner._placeholderTexture);
                RecordResolve(cmd, pass.Owner, pass.View, visibility, pass.Targets, pass.Depth, pass.Width,
                    pass.Height, pass.Properties);
            }
        }

        // Before the shadows: the bone palette of the skeleton wind for this camera (VgWind), and the wind buffers of the
        // position sites.
        private sealed class WindPass : ScriptableRenderPass
        {
            private readonly VgCameraRenderer _owner;

            private sealed class PassData
            {
                public VgScene Scene;
                public Vector3 Camera;
                public float PixelsPerRadian;
            }

            public WindPass(VgCameraRenderer owner)
            {
                _owner = owner;
            }

            public override void RecordRenderGraph(RenderGraph renderGraph, ContextContainer frameData)
            {
                var cameraData = frameData.Get<UniversalCameraData>();
                Camera camera = cameraData.camera;
                using IUnsafeRenderGraphBuilder builder = renderGraph.AddUnsafePass("Looga VG Wind", out PassData data);
                data.Scene = _owner.Scene;
                data.Camera = camera.transform.position;
                // Pixels per radian: the target height over 2 tan(fov / 2). An orthographic camera moves every level.
                data.PixelsPerRadian = camera.orthographic ? 0f :
                    cameraData.cameraTargetDescriptor.height / (2f * Mathf.Tan(camera.fieldOfView * 0.5f * Mathf.Deg2Rad));
                builder.AllowPassCulling(false);
                builder.AllowGlobalStateModification(true);
                builder.SetRenderFunc((PassData pass, UnsafeGraphContext context) =>
                {
                    CommandBuffer cmd = CommandBufferHelpers.GetNativeCommandBuffer(context.cmd);
                    pass.Scene.Wind.Record(cmd, pass.Scene, pass.Camera, pass.PixelsPerRadian);
                });
            }
        }

        // After the opaques: the debug view over the camera color. Other passes run between the visibility pass and this
        // pass (the shadow views bind their own visible lists), so the pass binds the lists and the visibility of its
        // camera's view again, as RecordDebugStandalone does. The visible list changes its order each frame: a list of
        // another view gives colors that change each frame.
        private sealed class DebugPass : ScriptableRenderPass
        {
            private readonly VgCameraRenderer _owner;
            private readonly int _debugPass;

            private sealed class PassData
            {
                public VgCameraRenderer Owner;
                public VgView View;
                public Material Material;
                public int Pass;
                public int DebugView;
                public TextureHandle Visibility;
                public TextureHandle Color;
                public TextureHandle Depth;
            }

            public DebugPass(VgCameraRenderer owner)
            {
                _owner = owner;
                if (owner._material != null)
                {
                    _debugPass = owner._material.FindPass("VgDebug");
                }
            }

            public override void RecordRenderGraph(RenderGraph renderGraph, ContextContainer frameData)
            {
                if (!frameData.Contains<FrameData>()) return;

                FrameData frame = frameData.Get<FrameData>();
                if (frame.View == null) return;

                var resources = frameData.Get<UniversalResourceData>();
                using IUnsafeRenderGraphBuilder builder = renderGraph.AddUnsafePass("Looga VG Debug", out PassData data);
                data.Owner = _owner;
                data.View = frame.View;
                data.Material = _owner._material;
                data.Pass = _debugPass;
                data.DebugView = (int)_owner.DebugView;
                data.Visibility = frame.Visibility;
                data.Color = resources.activeColorTexture;
                data.Depth = resources.activeDepthTexture;
                // In buffer mode the view holds the visibility buffer and the texture is null.
                if (frame.Visibility.IsValid())
                {
                    builder.UseTexture(frame.Visibility);
                }
                builder.UseTexture(data.Color, AccessFlags.ReadWrite);
                builder.UseTexture(data.Depth);
                builder.AllowGlobalStateModification(true);
                builder.SetRenderFunc((PassData pass, UnsafeGraphContext context) =>
                {
                    CommandBuffer cmd = CommandBufferHelpers.GetNativeCommandBuffer(context.cmd);
                    VgCameraRenderer owner = pass.Owner;
                    pass.View.BindForDraws(cmd, owner.Scene);
                    owner.BindVisibility(cmd, pass.View, pass.Visibility.IsValid() ? pass.Visibility :
                        new RenderTargetIdentifier(owner._placeholderTexture));
                    cmd.SetRenderTarget(pass.Color, pass.Depth);
                    cmd.SetGlobalInt(DebugViewId, pass.DebugView);
                    cmd.DrawProcedural(Matrix4x4.identity, pass.Material, pass.Pass, MeshTopology.Triangles, 3);
                });
            }
        }
        #endregion
    }
}
