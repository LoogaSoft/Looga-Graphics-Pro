using System.Collections.Generic;
using Unity.Collections;
using Unity.Profiling;
using UnityEngine;
using UnityEngine.Experimental.Rendering;
using UnityEngine.Rendering;
using UnityEngine.Rendering.RenderGraphModule;
using UnityEngine.Rendering.Universal;
using UnityEngine.Rendering.Universal.Internal;
using UnityEngine.Serialization;

namespace LoogaSoft.Shadows
{
    /// <summary>Selects the depth that deferred rendering draws before the G-buffer pass.</summary>
    public enum LoogaShadowDepthPrepass
    {
        /// <summary>URP draws every opaque object. The resolve requests it with a depth input.</summary>
        [InspectorName("Full (URP)")]
        Full = 0,

        /// <summary>
        /// Looga draws only the opaque objects outside the alpha test queue, for example terrain and rocks.
        /// Alpha tested foliage draws its depth in the G-buffer pass only.
        /// </summary>
        [InspectorName("Opaque Occluders")]
        OpaqueOccluders = 1,

        /// <summary>No depth prepass.</summary>
        None = 2
    }

    /// <summary>
    /// Renders package-owned, camera-centered directional clipmaps and publishes the resolved result
    /// through URP's screen-space main-light shadow contract. The renderer never samples URP's atlas.
    /// </summary>
    [SupportedOnRenderer(typeof(UniversalRendererData))]
    [DisallowMultipleRendererFeature("Looga Shadows")]
    [Tooltip("Renders package-owned directional shadow clipmaps and resolves them for URP lighting.")]
    public sealed class LoogaShadowRendererFeature : ScriptableRendererFeature
    {
#if UNITY_EDITOR
        [UnityEditor.ShaderKeywordFilter.SelectIf(true, keywordNames: "_MAIN_LIGHT_SHADOWS_SCREEN")]
        private const bool RequiresScreenSpaceShadowReceiverVariant = true;

        [UnityEditor.ShaderKeywordFilter.SelectIf(true, keywordNames: "_MAIN_LIGHT_SHADOWS_CASCADE")]
        private const bool RequiresTransparentCascadeShadowReceiverVariant = true;
#endif

        private const string FeatureName = "Looga Shadows";
        private const string ShaderName = "Hidden/LoogaSoft/Shadows/VirtualShadowResolve";
        private const string CasterCacheShaderName = "Hidden/LoogaSoft/Shadows/CasterCache";
        private const string CopyDepthShaderName = "Hidden/Universal Render Pipeline/CopyDepth";
        // The level capacity of the arrays and the shaders. Quality settings use at most 4 levels today.
        private const int MaximumClipmapCount = LoogaShadowPageStatistics.LevelCount;

        // Each cached level redraws at most two exposed strips per frame, each culled by its own split. All levels can
        // be cached.
        private const int MaximumCachedLevels = MaximumClipmapCount;
        private const int MaximumStaticSplits = MaximumCachedLevels * LoogaShadowCasterCache.MaximumExposedRects;

        // Unity culls at most 6 shadow splits for one light (a point light uses all 6). CullShadowCasters rejected 8
        // ("perLightInfos[0] is referring to an invalid memory location"). The clipmap levels and the cache strips
        // share this budget, so the strips of one frame are at most 6 - clipmap count.
        private const int MaximumLightSplits = 6;

        // Stage C2 step 6b3 (U-C21): the finest levels that keep an engine split, so that at least 2 strips stay (as with
        // 4 levels before). A paged frame with more levels gives the coarser levels no engine split: the GPU caster
        // scene and Looga Instancing draw them, and engine-path casters (renderers that the scene does not draw) shadow
        // only these levels.
        private const int MinimumStaticSplits = 2;
        private const int MaximumEngineSplitLevels = MaximumLightSplits - MinimumStaticSplits;

        // Re-culling additional lights repeats URP's splits: one per spot light, one per cube face.
        // URP widens point-light faces by a guard angle chosen from its internal atlas slice size;
        // this is its largest angle for slices of 64 texels and up, which keeps a superset of casters.
        private const int PointLightShadowSplitCount = 6;
        private const float PointLightCullingFovBias = 12.7f;

        // Texels at the tile border that the resolve shader never samples (matches the shader guard).
        private const float ClipmapGuardTexels = 1.5f;
        private const int FrustumFitIterations = 20;

        // The finest level is sized so its texels are this fraction of a screen pixel at the
        // nearest visible receiver. Below one, low sun angles still resolve: the light stretches
        // a texel across the ground by 1 / sin(elevation).
        private const float ShadowTexelsPerScreenPixel = 0.5f;

        // Fits start slightly in front of the measured nearest receiver, which is a frame old.
        private const float ReceiverSliceStartScale = 0.9f;

        private const string ReceiverBoundsShaderPath =
            "Packages/com.loogasoft.loogagraphicspro/Shadows/Runtime/Shaders/LoogaReceiverDepthBounds.compute";
        // Experimental virtual shadow pages load their compute shader from the package's Resources folder, so players
        // have it without a serialized reference in renderer assets.
        private const string PageShaderResource = "LoogaShadowPageMark";
        private const string PageTableShaderResource = "LoogaShadowPageTable";
        private const int RendererSettingsVersion = 1;

        // URP soft-shadow parity. Smaller values let surfaces near the
        // light grazing angle shadow themselves.
        private const float CasterNormalBiasTexels = 3.5f;

        // Hardware slope-scaled bias for shadow casters. Lower values leave faint
        // self-shadow stripes on surfaces that the light reaches at a grazing angle.
        private const float CasterSlopeBias = 6f;

        // Casters toward the light are culled at this multiple of the shadow distance. Shadow caster passes
        // clamp their depth onto the clipmap near plane, so the depth range does not limit them. A low sun
        // needs a long reach: at 25 degrees, a caster 400 metres high shadows ground about 950 metres away.
        private const float CasterReachShadowDistanceScale = 2f;

        [SerializeField]
        private LoogaShadowSettings _settings = LoogaShadowSettings.Default;

        // Kept hidden for one release so renderer assets using the former profile mode can
        // copy that profile into their inline settings without changing their rendered result.
        [SerializeField, HideInInspector, FormerlySerializedAs("_profile")]
        private LoogaShadowProfile _legacyProfile;

        [SerializeField, HideInInspector, FormerlySerializedAs("_settingsSource")]
        private int _legacySettingsSource;

        [SerializeField, HideInInspector]
        private int _rendererSettingsVersion;

        [SerializeField, HideInInspector]
        private Shader _resolveShader;

        [SerializeField, HideInInspector]
        private ComputeShader _receiverBoundsShader;

        [SerializeField, HideInInspector]
        private Shader _casterCacheShader;

        [SerializeField]
        [Tooltip("Depth that deferred rendering draws before the G-buffer pass. Full: URP draws every opaque object. " +
                 "Opaque Occluders: only opaque objects outside the alpha test queue. None: no prepass.")]
        private LoogaShadowDepthPrepass _deferredDepthPrepass = LoogaShadowDepthPrepass.Full;

        [SerializeField]
        [Tooltip("Filters and denoises the screen shadow at half width and height, then upsamples it with depth " +
                 "weights. The blocker search is always half resolution.")]
        private bool _halfResolutionResolve;

        [SerializeField]
        [Tooltip("Tracks the shadow-casting MeshRenderers of the loaded scenes, so their shadows stay in the cached " +
                 "levels until they change. No Static flags are needed. In Edit mode the marks are removed around " +
                 "each save. A Looga Shadow Caster Scene component replaces the automatic tracking. Paged Resolve " +
                 "always tracks: its coarse levels have no engine split.")]
        private bool _automaticCasterTracking = true;

        [SerializeField]
        [Range(0, 31)]
        [Tooltip("A layer that holds no renderers. The cull of the tracked casters draws every renderer of this layer.")]
        private int _casterCullLayer = 31;

        [SerializeField]
        [Min(0f)]
        [Tooltip("A cached level keeps static casters with shader motion (wind) only when no receiver nearer than " +
                 "this distance reads it. Nearer, the frozen wind of a cache would show. A prototype's Shadow Motion " +
                 "(FreezeBeyond, Static, Animated) replaces this value for its casters.")]
        private float _windCasterCacheDistance = 60f;

        [SerializeField]
        [Tooltip("Virtual shadow pages: 10 levels of doubling radius with a page pool on the GPU. Replaces Cached " +
                 "Levels. A platform or camera without support uses Cached Levels. Transparent shaders see the " +
                 "shadows only when they include LoogaTransparentShadowPages.hlsl, as Looga Water does.")]
        private bool _virtualShadowPages;

        [SerializeField]
        [Tooltip("The texels on each axis of a virtual shadow page level. More texels give sharper shadows farther from the " +
                 "camera. Each step doubles the page pool: 160, 320 and 640 MB for each camera at medium quality.")]
        [LoogaSoft.Instancing.GraphicsOptionField("looga.shadow-resolution")]
        private LoogaShadowLevelResolution _levelResolution = LoogaShadowLevelResolution.Texels8192;

        private readonly Matrix4x4[] _worldToShadow = new Matrix4x4[MaximumClipmapCount];
        private readonly Matrix4x4[] _viewMatrices = new Matrix4x4[MaximumClipmapCount];
        private readonly Matrix4x4[] _projectionMatrices = new Matrix4x4[MaximumClipmapCount];
        private readonly Vector4[] _clipmapCenters = new Vector4[MaximumClipmapCount];
        private readonly Vector4[] _clipmapRadii = new Vector4[MaximumClipmapCount];
        private readonly Vector4[] _clipmapRects = new Vector4[MaximumClipmapCount];
        private readonly ShadowSplitData[] _clipmapSplits = new ShadowSplitData[MaximumClipmapCount];
        private readonly Plane[] _cameraFrustumPlanes = new Plane[6];
        private readonly Plane[] _splitPlanes = new Plane[ShadowSplitData.maximumCullingPlaneCount];
        private readonly Vector3[] _frustumCorners = new Vector3[4];
        private readonly Vector3[] _nearSliceCorners = new Vector3[4];

        private Material _resolveMaterial;
        private Texture2D _blueNoiseTexture;
        private LoogaShadowReceiverBounds _receiverBounds;

        // Experimental virtual shadow pages (phase 1a): page marking, its coverage check, and the global texel of
        // each level's local texel (0, 0).
        private LoogaShadowPageMarking _pageMarking;
        private bool _pageMarkingEnabled;
        private LoogaShadowPageCheck _pageCheck;
        private readonly Vector4[] _pageOrigins = new Vector4[MaximumClipmapCount];

        // Experimental virtual shadow pages (phase 1b): page table, physical pages and the resolve through them.
        private LoogaShadowPageTable _pageTable;
        private bool _pagedTransparentFallback = true;
        // Stage D2 step 2: in scratch frames, GPU caster scene batches with a LoogaShadowPages pass write the pages of
        // the paged levels' fill rects directly (ScenePageWrites).
        private bool _scenePageWrites = true;
        // Stage D2 step 3: with ScenePageWrites, the animated Instancing casters of the level views write dynamic pages
        // (DynamicPageWrites).
        private bool _dynamicPageWrites = true;
        // Stage D2 step 4f2: one page write draw for each caster and all levels (SinglePassPages).
        private bool _singlePassPages = true;
        // Stage D2 step 4: scratch frames draw their pages after the GBuffer (PagesAfterGBuffer).
        private bool _pagesAfterGBuffer = true;
        // Stage D2 step 4: the GPU owns the page table of doubling frames (GpuPageTable); _gpuPages is true when this frame
        // uses it.
        private bool _gpuPageTable = true;
        private bool _gpuPages;
        // The recorded GPU culls of the scene's views, which the page render executes after the page allocation.
        private readonly List<CommandBuffer> _deferredCulls = new();
        private ScriptableRenderContext _renderContext;
        // This frame's level views write dynamic pages (PlanCasterScene).
        private bool _writesDynamicPages;
        // The pages under the dynamic page writes (Instancing marks them in its view culls): per level 32 words.
        private GraphicsBuffer _dynamicPageMarks;
        // Per cull of the scene: the views that mark pages (InstanceShadowSplits.SetViewCull).
        private readonly System.Collections.Generic.List<GraphicsBuffer> _pageMarkViews = new();
        private readonly Vector4[] _pageMarkViewData = new Vector4[LoogaSoft.Instancing.InstanceShadowSplits.MaximumSplits * 3];
        // Stage C2 step 5: frames with all levels paged draw into one scratch tile (UsesScratchTarget); _scratchFrame is
        // true when this frame does.
        private bool _pagedScratchTarget = true;
        private bool _scratchFrame;
        // Stage C2 step 6b1: in paged frames, Looga Instancing draws in the GPU caster scene's views (a view cull), not
        // in the main light's engine splits.
        private bool _pagedInstancingViews = true;
        // Stage C2 step 6c: paged frames use levels of doubling radius (up to the level capacity), camera-centred on
        // whole pages, instead of the quality table's receiver-fitted levels.
        private bool _pagedDoublingLevels = true;
        // Diagnostics: the most doubling levels (DoublingLevelLimit).
        private int _doublingLevelLimit = MaximumClipmapCount;
        // Diagnostics: doubling frames propagate page entries (PropagatedPageEntries).
        private bool _propagatedPageEntries = true;
        // Diagnostics: the PCSS filter starts at the kernel level (KernelTexelLevels).
        private bool _kernelTexelLevels = true;
        // Diagnostics: the PCSS filter ends after its first taps when they agree (AdaptiveFilter).
        private bool _adaptiveFilter = true;
        // Diagnostics: transparent receivers that read pages take the opaque resolve's level (PagedTransparentLevels).
        private bool _pagedTransparentLevels = true;
        // Diagnostics: the target of the page check's reference atlas copy (PageReferenceCapture).
        private RenderTexture _pageReferenceCapture;
        private bool _pageReferenceCaptureStatics;
        // Diagnostics: the level splits also cull casters by the camera view (LevelSplitViewCulling).
        private bool _levelSplitViewCulling = true;
        // Diagnostics: the views of one caster scene cull (SceneCullViewLimit).
        private int _sceneCullViewLimit = LoogaShadowCasterScene.ViewsPerCull;
        // Diagnostics: the most levels with an engine split in paged frames (EngineSplitLevelLimit); _engineSplitLevels
        // is the count of this frame.
        private int _engineSplitLevelLimit = MaximumEngineSplitLevels;
        private int _engineSplitLevels;
        // Page pool budgets in MB (stage C1 step 4) and the camera in global pages per level (the budget keeps the
        // pages nearest it).
        // 0: the tier's budget (stage C2 step 7, U-C35 = A).
        private float _pagePoolBudget;
        private float _sceneViewPagePoolBudget;
        // Idle cameras (stage C2 step 7, U-C36 = A): the render count of each camera's last render.
        private const int IdleCameraRenders = 300;
        private readonly Dictionary<Camera, long> _cameraLastRenders = new();
        private readonly List<Camera> _idleCameras = new();
        private long _cameraRenderCount;
        private readonly Vector2[] _cameraPages = new Vector2[MaximumClipmapCount];
        private readonly LoogaShadowPageTable.LevelKey[] _pageKeys =
            new LoogaShadowPageTable.LevelKey[MaximumClipmapCount];
        private readonly LoogaShadowPageTable.LevelSource[] _pageSources = CreatePageSources();

        // Cached coarse levels: this frame's mode and cache entry per level, and the culling splits that
        // redraw static casters into the caches, after the level splits. Each split covers one exposed rect.
        private Material _casterCacheMaterial;
        private LoogaShadowCasterCache _casterCache;
        private readonly LoogaCachedLevelMode[] _levelModes = new LoogaCachedLevelMode[MaximumClipmapCount];
        private readonly LoogaShadowCasterCache.Level[] _cachedLevels =
            new LoogaShadowCasterCache.Level[MaximumClipmapCount];
        private readonly ShadowSplitData[] _staticSplits = new ShadowSplitData[MaximumStaticSplits];

        // The plan inputs of each cached level. The levels are planned after the level loop, from the coarsest, so
        // the coarse levels (the most casters) get the strip budget first.
        private struct PendingCachePlan
        {
            public bool Pending;
            public float LightDepth;
            public Vector2Int Origin;
            public Vector3 Center;
            public float Radius;
            public float WorldTexelSize;
            public float CasterReach;
            public Matrix4x4 CasterCulling;
        }

        private readonly PendingCachePlan[] _pendingCachePlans = new PendingCachePlan[MaximumClipmapCount];

        // Receiver-driven pages (PagedResolve): the levels with pages this frame, whether all their allocated pages draw
        // again, the rect of their changed static casters, and the scratch of the page table's fill rects.
        private readonly bool[] _pagedLevels = new bool[MaximumClipmapCount];
        private readonly bool[] _pagedRefillAll = new bool[MaximumClipmapCount];
        private readonly RectInt[] _pagedChanged = new RectInt[MaximumClipmapCount];
        private readonly RectInt[] _fillRects = new RectInt[LoogaShadowCasterCache.MaximumExposedRects];
        private readonly RectInt[] _plannedRects = new RectInt[MaximumClipmapCount];
        private bool _defersFillViews;
        private readonly int[] _staticSplitLevels = new int[MaximumStaticSplits];
        private readonly RectInt[] _staticSplitRects = new RectInt[MaximumStaticSplits];
        private int _staticSplitCount;

        // The exposed rect (index in the level's exposed rects) that a static split draws. -1: the split draws a rect
        // that the cache owes its engine casters, without a clear.
        private readonly int[] _staticSplitExposed = new int[MaximumStaticSplits];

        // The culling volume of each exposed rect, at level * MaximumExposedRects + rect.
        private readonly ShadowSplitData[] _exposedSplits = new ShadowSplitData[MaximumStaticSplits];
        // The world bounds of each exposed rect at its level's centre depth (a flat box), for the Instancing repair.
        private readonly Bounds[] _exposedBounds = new Bounds[MaximumStaticSplits];

        // True when a cached level's cache has all its engine casters, so the level draws only dynamic engine casters.
        private readonly bool[] _engineCached = new bool[MaximumClipmapCount];

        // True when a cached level also caches static casters with shader motion (see WindCasterCacheDistance).
        private readonly bool[] _windCached = new bool[MaximumClipmapCount];

        // The largest camera distance within which no receiver reads a cached level (0: the finest level, or no cache).
        private readonly float[] _windSafeDistances = new float[MaximumClipmapCount];

        // GPU-driven casters (LoogaShadowCasters): the views of this frame and the view of each exposed rect and level.
        private readonly LoogaShadowCasterViews _casterViews = new();
        private readonly int[] _exposedViews = new int[MaximumStaticSplits];
        private readonly int[] _levelViews = new int[MaximumClipmapCount];

        // The views of the GPU caster scene (LoogaShadowCasters.Scene): each exposed cache rect, and each level
        // without its cache. -1 = no view.
        private readonly int[] _sceneExposedViews = new int[MaximumStaticSplits];
        private readonly int[] _sceneLevelViews = new int[MaximumClipmapCount];
        // PageCheck PagesVersusClipmaps this frame: the caches of the paged levels draw every allocated page (the
        // reference), while the pages copy only the normal fill rects.
        private bool _buildsPageReference;
        // The normal fill rects of each paged level (level texels): the pages copy these from the caches.
        private readonly RectInt[] _pageCopyRects = new RectInt[MaximumClipmapCount * LoogaShadowCasterCache.MaximumExposedRects];
        private readonly int[] _pageCopyRectCounts = new int[MaximumClipmapCount];
        private readonly Plane[] _scenePlanes = new Plane[ShadowSplitData.maximumCullingPlaneCount];
        private readonly ulong[] _sceneRows = new ulong[LoogaShadowCasterScene.MaskRows];
        private LoogaShadowCasterScene _activeScene;
        // The Looga Instancing view cull of this frame (PagedInstancingViews): the split rules of each scene view, the
        // planes of all views, and the main light splits whose instance casters the view cull draws.
        private readonly LoogaSoft.Instancing.InstanceShadowView[] _instancingViews =
            new LoogaSoft.Instancing.InstanceShadowView[LoogaShadowCasterScene.MaximumViews];
        private readonly Plane[] _instancingPlanes =
            new Plane[LoogaShadowCasterScene.MaximumViews * LoogaShadowCasterScene.PlanesPerView];
        private int _instancingViewCount;
        private int _instancingPlaneCount;
        private int _instancingSplits;
        private readonly InstancingViewRepair _instancingRepair = new();
        // The cull cameras with an Instancing view cull description (PlanInstancingLevelViews), from the first.
        private int _instancingViewCulls;

        // The camera whose culling shadow distance OnCameraPreCull raised, and URP's own value.
        private Camera _raisedShadowDistanceCamera;
        private float _urpMaxShadowDistance;

        // The URP asset whose cascade count OnCameraPreCull lowered, and its own count.
        private UniversalRenderPipelineAsset _reducedCascadeAsset;
        private int _urpShadowCascadeCount;

        // The light whose instanced shadow culls OnCameraPreCull suspended for URP's cull.
        private Light _ignoredInstanceCullLight;
        private ClipmapAtlasPass _atlasPass;
        private SunPass _sunPass;
        private SunOnlyPass _sunOnlyPass;
        private SunTransparentsPass _sunTransparentsPass;
        // The answer of the source in this render of the camera. Null = no one asked it.
        private bool? _isSunReady;
        private ResolvePass _resolvePass;
        private TransparentShadowReceiverPass _transparentShadowReceiverPass;
        private DebugOverlayPass _debugOverlayPass;
        private OccluderPrepass _occluderPrepass;
        private ScriptableRenderer _cachedRenderer;
        private bool _cachedRendererUsesDeferredLighting;

        private sealed class LoogaShadowFrameData : ContextItem
        {
            public readonly TextureHandle[] Clipmaps = new TextureHandle[MaximumClipmapCount];
            public readonly TextureHandle[] DepthClipmaps = new TextureHandle[MaximumClipmapCount];
            public TextureHandle RawVisibility = TextureHandle.nullHandle;
            public TextureHandle ResolvedVisibility = TextureHandle.nullHandle;
            // The shadows of a source that starts before the shadow pages.
            public TextureHandle SunVisibility = TextureHandle.nullHandle;
            // The frame's page marks when the page render recorded them (GpuPageTable).
            public LoogaShadowPageMarking.CameraState PageMarks;
            // PageCheck PagesVersusClipmaps: the atlas as the clipmap path draws it (the caches of the paged levels, which
            // drew every allocated page in the check frame, unwrapped).
            public TextureHandle PageReferenceAtlas = TextureHandle.nullHandle;
            // The paged levels, whose static casters the atlas does not hold (they are in the pages).
            public readonly bool[] PagedLevels = new bool[MaximumClipmapCount];
            // PageCheck PagesVersusClipmaps: a copy of the atlas after the paged levels drew every allocated page and
            // before their tiles were cleared for the other casters (the reference's static casters).
            public TextureHandle PageReferenceStatics = TextureHandle.nullHandle;
            // The atlas height over the reference's height: with more than 4 levels the reference is taller than the
            // atlas (2 level tiles per row), so its UV y scales (stage C2 step 6d0).
            public float PageReferenceUvScale = 1f;
            public Material CacheMaterial;
            public int TileResolution;
            public bool HasPagedLevels;
            public bool HasShadowCasters;
            // The atlas pass drew the levels into the scratch target and merged them (Clipmaps hold the scratch).
            public bool ScratchFrame;

            public override void Reset()
            {
                for (int level = 0; level < MaximumClipmapCount; level++)
                {
                    Clipmaps[level] = TextureHandle.nullHandle;
                    DepthClipmaps[level] = TextureHandle.nullHandle;
                }
                RawVisibility = TextureHandle.nullHandle;
                ResolvedVisibility = TextureHandle.nullHandle;
                SunVisibility = TextureHandle.nullHandle;
                PageMarks = null;
                PageReferenceAtlas = TextureHandle.nullHandle;
                PageReferenceStatics = TextureHandle.nullHandle;
                PageReferenceUvScale = 1f;
                for (int level = 0; level < MaximumClipmapCount; level++)
                {
                    PagedLevels[level] = false;

                }
                CacheMaterial = null;
                HasPagedLevels = false;
                HasShadowCasters = false;
                ScratchFrame = false;
            }
        }

        public LoogaShadowSettings Settings => _settings;

        /// <summary>
        /// Redraws the cached static shadow casters of every camera's coarse levels. Call this after static shadow
        /// casters change at runtime: renderers marked Static Shadow Caster that move, appear or disappear. Scene
        /// loads, editor changes and Looga Instancing changes invalidate the caches without a call.
        /// </summary>
        public static void InvalidateCachedShadows()
        {
            LoogaShadowCasterCache.Invalidate();
        }

        /// <summary>
        /// Redraws the cached static shadow casters of one level of every camera. A GPU-driven caster calls this when it
        /// could not draw all its casters into the level's fill (a list overflow). The other levels keep their casters.
        /// </summary>
        public static void InvalidateCachedShadows(int level)
        {
            LoogaShadowCasterCache.InvalidateLevel(level);
        }

        /// <summary>
        /// Fills the pages to fill of a fill view again, in the next frame and whole. A GPU-driven caster calls this when
        /// it could not draw all its casters into those pages (a list overflow). The other pages keep their casters.
        /// Returns false when the page table does not know the pages any more: then call
        /// <see cref="InvalidateCachedShadows(int)"/> for the level.
        /// </summary>
        public static bool RefillPages(in LoogaShadowPageMask pages)
        {
            return pages.Table != null && pages.Table.RequestRefill(pages.Level, pages.Frame);
        }

        /// <summary>Depth that deferred rendering draws before the G-buffer pass.</summary>
        public LoogaShadowDepthPrepass DeferredDepthPrepass
        {
            get => _deferredDepthPrepass;
            set => _deferredDepthPrepass = value;
        }

        /// <summary>True filters and denoises the screen shadow at half resolution.</summary>
        public bool HalfResolutionResolve
        {
            get => _halfResolutionResolve;
            set => _halfResolutionResolve = value;
        }

        /// <summary>
        /// Replaces <see cref="HalfResolutionResolve"/> of all features while it is set (a graphics option). It is not
        /// saved. Null uses the value of the feature.
        /// </summary>
        public static bool? HalfResolutionResolveOverride { get; set; }

        /// <summary>
        /// The rays of each pixel for soft shadows (1 to 16), or 0 for the blocker search and filter (PCSS, the default). Experimental:
        /// in Kubera World four rays give penumbrae 16 % closer to the true sun disk at the same cost, but 38 % more flicker in leaves.
        /// A camera without temporal antialiasing keeps PCSS: nothing averages the noise of the rays there, except with
        /// <see cref="ShadowRaysAlways"/>.
        /// </summary>
        public static int ShadowRays { get; set; }

        /// <summary>Tests: rays also for a camera without temporal antialiasing.</summary>
        public static bool ShadowRaysAlways { get; set; }

        /// <summary>
        /// The most rays of each pixel for soft shadows from short rays with an early end (LoogaShadowRays.compute, 1 to 16; default 8,
        /// as Unreal at its High and Epic quality), or 0 for the other methods. Neighbor pixels in full light or full shadow stop after a few rays. It
        /// needs paged doubling levels, the compute denoise and temporal antialiasing (or <see cref="ShadowRaysAlways"/>): other cameras,
        /// for example the Scene view, use the filter. Graphics option "Soft Shadow Method".
        /// </summary>
        public static int QuickShadowRays { get; set; } = 8;

        /// <summary>
        /// The steps of a quick ray, 3 or 4 (default, as Unreal at its High and Epic quality). Each step is one read of the stored
        /// depth. Graphics option "Soft Shadow Ray Steps".
        /// </summary>
        public static int QuickRaySteps { get; set; } = 4;

        /// <summary>
        /// The length of a quick ray as a share of the camera distance. It limits the width of a penumbra on the screen: casters
        /// above the end of the ray count as at its end.
        /// </summary>
        public static float QuickRayLength { get; set; } = 3f;

        /// <summary>The shortest length of a quick ray in meters, so the wide penumbrae of far casters stay dim (a low sun).</summary>
        public static float QuickRayMinimumLength { get; set; } = 250f;

        /// <summary>
        /// How the quick rays of a 4 x 4 pixel tile share the sun disk. True (default): an even ring for each ray, so 6 rays are about as exact as 8
        /// rays of the other pattern. False: one spiral over all rays. Both patterns stay the same over the frames, because noise that
        /// changes each frame flickers in leaves. Graphics option "Soft Shadow Rays".
        /// </summary>
        public static bool EvenQuickRays { get; set; } = true;

        /// <summary>
        /// True (default): the even pattern of the quick rays moves in each frame when a temporal upscaler (DLSS, FSR 3 or STP) makes the picture
        /// of the camera. The upscaler takes the mean of the frames, so the errors of few rays make no grid. It costs nothing.
        /// </summary>
        public static bool MovesRaysWithUpscaler { get; set; } = true;

        /// <summary>Quick rays: x the width of the texel dither in texels, y 1 for the early end, z the rays before full shadow can
        /// end a pixel, w the largest height in meters that a caster changes where the map is blind.</summary>
        public static Vector4 QuickRayOptions { get; set; } = new(4f, 1f, 1f, 0.05f);

        /// <summary>True: the compute denoise runs after the quick rays.</summary>
        public static bool QuickRayDenoise { get; set; } = true;

        /// <summary>The slabs of a ray (LoogaScreenSpaceShadowResolve.shader): one depth read for each.</summary>
        public static int ShadowRaySlabs { get; set; } = 9;

        /// <summary>The depth below the first caster that counts as solid, as a share of its distance.</summary>
        public static float ShadowRayThickness { get; set; } = 0.4f;

        /// <summary>
        /// x the end of the first slab in texels of penumbra, y the distance of the last slab in meters, z the kernel share of a
        /// level above which a slab reads the next level, w the filter width in texels.
        /// </summary>
        public static Vector4 ShadowRayLimits { get; set; } = new(0.5f, 1000f, 0.15f, 2f);

        /// <summary>True: the spatial denoise runs after the rays.</summary>
        public static bool ShadowRayDenoise { get; set; } = true;

        /// <summary>
        /// Tracks the shadow-casting MeshRenderers of the loaded scenes (<see cref="LoogaShadowCasterTracking"/>), so
        /// their shadows stay in the cached levels until they change, in Edit mode, Play mode and players. Off stops the
        /// tracking and restores the renderers. With <see cref="PagedResolve"/> the tracking runs also when this is off:
        /// paged levels beyond the engine splits get the plain renderers only from the GPU caster scene.
        /// </summary>
        public bool AutomaticCasterTracking
        {
            get => _automaticCasterTracking;
            set
            {
                if (_automaticCasterTracking == value)
                    return;

                _automaticCasterTracking = value;
                if (!value && !_virtualShadowPages && LoogaShadowCasterTracking.IsActive)
                    LoogaShadowCasterTracking.Release();
            }
        }

        /// <summary>
        /// The camera distance in metres within which the shadows of static casters with shader motion (wind) follow
        /// the motion: a cached level keeps such casters only when no receiver nearer than this reads it. Instancing
        /// prototypes can replace it (<see cref="LoogaSoft.Instancing.InstanceQualitySettings.ShadowMotion"/>).
        /// </summary>
        public float WindCasterCacheDistance
        {
            get => _windCasterCacheDistance;
            set => _windCasterCacheDistance = Mathf.Max(value, 0f);
        }

        /// <summary>
        /// The largest distance at which virtual geometry plants move with the wind, when they rest past it (VgWind.
        /// MatchShadowDistance), else 0. It replaces <see cref="WindCasterCacheDistance"/>.
        /// </summary>
        public static float MatchedWindDistance { get; set; }

        private float ActiveWindDistance => MatchedWindDistance > 0f ? MatchedWindDistance : _windCasterCacheDistance;

        /// <summary>
        /// A camera distance in metres within which other casters of the dynamic sets move (virtual geometry plant shadow
        /// fade, VgCameraRenderer.PlantShadowFade): a cached level whose receivers nearer than this or than
        /// <see cref="WindCasterCacheDistance"/> read it draws the dynamic casters each frame. 0: only the wind distance.
        /// </summary>
        public static float DynamicCasterDistance { get; set; }

        /// <summary>
        /// The texel size of the coarsest shadow level of the last planned camera that draws the moving casters each frame. The
        /// coarser levels keep the casters with shader motion (wind) in their cache.
        /// </summary>
        public static float MovingCasterTexel { get; private set; } = float.PositiveInfinity;

        /// <summary>
        /// The clipmap levels, from the coarsest, that keep their static shadow casters in a cache (0 to 4). A change
        /// redraws the caches. A Looga Shadow Light profile override replaces this value for its light. With
        /// PagedResolve, every level is paged and this value has no effect.
        /// </summary>
        public int CachedLevels
        {
            get => _settings.CachedLevels;
            set
            {
                _settings.SetCachedLevels(value);
                LoogaShadowCasterCache.Invalidate();
            }
        }

        /// <summary>
        /// Experimental (virtual shadow pages, phase 1a): marks the 128 x 128 texel shadow pages that the resolve
        /// reads and reads their counts back (TryGetPageStatistics). Rendering does not change. The coverage checks
        /// (PageCheck) work only in the editor.
        /// </summary>
        public bool PageMarking
        {
            get => _pageMarkingEnabled;
            set => _pageMarkingEnabled = value;
        }

        /// <summary>
        /// Experimental coverage check of the page marking. A resolve tap on an unmarked page returns a wrong value,
        /// so the image does not change when the marks cover every tap. Needs PageMarking.
        /// </summary>
        public LoogaShadowPageCheck PageCheck
        {
            get => _pageCheck;
            set => _pageCheck = value;
        }

        /// <summary>
        /// The Virtual Shadow Pages setting: every clipmap level keeps its casters in 128 x 128 texel pages of a physical
        /// pool per camera; only the pages that the resolve reads get a physical page. Cached Levels then has no effect.
        /// A platform or camera that cannot use pages draws with Cached Levels.
        /// </summary>
        public bool PagedResolve
        {
            get => _virtualShadowPages;
            set => _virtualShadowPages = value;
        }

        /// <summary>
        /// Diagnostics: Virtual Shadow Pages draws with Cached Levels, as a platform without support (default off).
        /// </summary>
        public bool SimulateNoPageSupport { get; set; }

        /// <summary>True when the last planned frame used shadow pages.</summary>
        public bool LastPagedFrame { get; private set; }

        /// <summary>
        /// Experimental: with PagedResolve, the pages of the paged levels are written into the atlas after the opaque
        /// resolve (a missing page takes the next coarser level), so transparent receivers (URP's cascade path) see the
        /// static casters. Off: Looga Shadows enables
        /// the global keyword _LOOGA_TRANSPARENT_SHADOW_PAGES instead. Transparent shaders that include
        /// LoogaTransparentShadowPages.hlsl (Looga Water) then read the pages. Other transparent receivers miss the
        /// paged static casters.
        /// </summary>
        public bool PagedTransparentFallback
        {
            get => _pagedTransparentFallback;
            set => _pagedTransparentFallback = value;
        }

        /// <summary>
        /// Experimental (PagedResolve): when every level is paged, the levels draw their casters in turn into one
        /// scratch target of one tile, and each level then goes into its pages, so the atlas memory does not grow with
        /// the level count. Frames that need the atlas (a level without pages, PagedTransparentFallback, a debug view,
        /// GPU casters with a post pass) keep one atlas tile per level. Off: every frame uses the atlas (comparisons).
        /// </summary>
        public bool PagedScratchTarget
        {
            get => _pagedScratchTarget;
            set => _pagedScratchTarget = value;
        }

        /// <summary>
        /// Experimental (stage D2, PagedResolve with PagedScratchTarget): in a scratch frame, the casters of the GPU
        /// caster scene, Looga Instancing and Looga Terrain whose material has a LoogaShadowPages pass
        /// (LoogaShadowPageWrite.hlsl) write their depth straight into the static pages of the paged levels' fill rects,
        /// after the page copies. The other casters draw into the scratch target as before (compatibility path). Frames that build the page check reference draw everything
        /// into the scratch target. Off: every batch draws into the scratch target (comparisons).
        /// </summary>
        public bool ScenePageWrites
        {
            get => _scenePageWrites;
            set => _scenePageWrites = value;
        }

        /// <summary>
        /// Experimental (stage D2 step 4f2, with ScenePageWrites): the page writes of all levels are one draw for each
        /// caster. The GPU culls write the level into the visible lists. Off: one draw for each caster and level.
        /// </summary>
        public bool SinglePassPages
        {
            get => _singlePassPages;
            set => _singlePassPages = value;
        }

        /// <summary>
        /// Experimental (stage D2 step 3, with ScenePageWrites): the animated Looga Instancing casters of the paged levels
        /// write their depth straight into dynamic pages (copies of the static pages under their bounds), in one pass for
        /// all levels. A level without other casters then draws no scratch tile. Off: they draw into the scratch target
        /// and a merge takes them into dynamic pages (comparisons).
        /// </summary>
        public bool DynamicPageWrites
        {
            get => _dynamicPageWrites;
            set => _dynamicPageWrites = value;
        }

        /// <summary>The levels that drew a scratch tile for their dynamic casters in the last recorded scratch frame.</summary>
        public int LastScratchLevels => _atlasPass?.ScratchLevels ?? 0;

        /// <summary>The levels that drew a scratch tile for their fill casters in the last recorded scratch frame.</summary>
        public int LastScratchFillLevels => _atlasPass?.ScratchFillLevels ?? 0;

        /// <summary>
        /// True when the last planned frame drew its levels into the scratch target (PagedScratchTarget).
        /// </summary>
        public bool LastScratchFrame => _scratchFrame;

        /// <summary>
        /// Experimental (PagedResolve): in paged frames, Looga Instancing culls and draws its shadow casters in the views
        /// of the GPU caster scene, not in the main light's engine splits. Animated casters draw in the level views
        /// every frame, and static casters draw in the fill views. A level whose view does not fit keeps its engine
        /// split. Off: Instancing uses the engine splits (comparisons).
        /// </summary>
        public bool PagedInstancingViews
        {
            get => _pagedInstancingViews;
            set => _pagedInstancingViews = value;
        }

        /// <summary>
        /// Diagnostics (PageCheck PagesVersusClipmaps): a depth texture of the atlas size and format
        /// (RenderTextureFormat.Shadowmap). Each paged frame that builds the reference atlas copies it into this
        /// texture. Null: no copy.
        /// </summary>
        public RenderTexture PageReferenceCapture
        {
            get => _pageReferenceCapture;
            set => _pageReferenceCapture = value;
        }

        /// <summary>
        /// Diagnostics: PageReferenceCapture takes the static casters of a scratch frame's check (the tiles after the
        /// fill rects) instead of the reference with all casters.
        /// </summary>
        public bool PageReferenceCaptureStatics
        {
            get => _pageReferenceCaptureStatics;
            set => _pageReferenceCaptureStatics = value;
        }

        /// <summary>
        /// Diagnostics: the level splits cull casters whose shadows cannot reach the camera view (default on). Off: a
        /// level split takes all casters of the level box, as the fill rects do (parity checks of cached casters).
        /// </summary>
        public bool LevelSplitViewCulling
        {
            get => _levelSplitViewCulling;
            set => _levelSplitViewCulling = value;
        }

        /// <summary>
        /// The texels on each axis of a doubling level: 2,048, 4,096 or 8,192. The levels keep their texel sizes, and a level
        /// with more texels reaches farther, so a receiver beyond the finest level reads texels of half or a quarter of the size.
        /// When the level capacity allows it, finer levels come in front (LoogaShadowResolvedSettings). The page pool budget grows
        /// with the resolution (8,192 texels: four times the memory).
        /// </summary>
        public LoogaShadowLevelResolution LevelResolution
        {
            get => _levelResolution;
            set => _levelResolution = value;
        }

        /// <summary>Replaces <see cref="LevelResolution"/> for comparisons (graphics option), or null.</summary>
        public static LoogaShadowLevelResolution? LevelResolutionOverride { get; set; }

        /// <summary>
        /// Experimental (PagedResolve, stage C2 step 6c): the paged levels double their radius from the near clipmap
        /// radius until they reach the shadow distance (at most 10 levels). Each level is centred on the camera on whole
        /// pages, so its texel size and page keys stay fixed while the camera moves. Off: the quality table's 4
        /// receiver-fitted levels. Every frame draws into the scratch target (level tiles beyond 4 have no atlas
        /// texels): a level whose key changes refills its pages in the same frame, the paged transparent fallback is
        /// off, and debug views of the atlas show no levels. A platform without raw shadow depth sampling or a caster
        /// with a post pass keeps the quality table's levels.
        /// </summary>
        public bool PagedDoublingLevels
        {
            get => _pagedDoublingLevels;
            set => _pagedDoublingLevels = value;
        }

        /// <summary>
        /// Stage D2 step 4 (PagedResolve): a scratch frame draws its shadow pages after the GBuffer, directly before the
        /// resolve (in forward: after the depth prepass). Off: at the start of the frame, as other frames (default on).
        /// </summary>
        public bool PagesAfterGBuffer
        {
            get => _pagesAfterGBuffer;
            set => _pagesAfterGBuffer = value;
        }

        /// <summary>
        /// Stage D2 step 4 (PagedDoublingLevels, PagesAfterGBuffer, PropagatedPageEntries): the GPU owns the page table and
        /// allocates the pages from the marks of the same frame. The pool has the budget's size. Off: the CPU owns the
        /// table and allocates from late marks, as other layouts (default on).
        /// </summary>
        public bool GpuPageTable
        {
            get => _gpuPageTable;
            set => _gpuPageTable = value;
        }

        /// <summary>True when the last planned frame used the GPU-owned page table.</summary>
        public bool LastGpuPages => _gpuPages;

        /// <summary>
        /// Wanted pages of the newest feedback that waited for their static draws (GpuPageTable). Their receivers read a
        /// coarser level.
        /// </summary>
        public int LastLatePages(Camera camera) => _pageTable?.GetGpuPages(camera)?.LatePages ?? 0;

        /// <summary>The pages of the last frame with recorded static draws (GpuPageTable).</summary>
        public int LastPlannedPages(Camera camera) => _pageTable?.GetGpuPages(camera)?.PlannedPages ?? 0;

        /// <summary>The wanted pages of the newest feedback (GpuPageTable).</summary>
        public int LastWantedPages(Camera camera) => _pageTable?.GetGpuPages(camera)?.WantedPages ?? 0;

        /// <summary>
        /// The page refills of a camera (<see cref="RefillPages"/>, GpuPageTable): accepted requests, requests whose
        /// pages were gone (their levels redrew), and all pages that the refills filled again.
        /// </summary>
        public void GetPageRefills(Camera camera, out int requests, out int fallbacks, out long pages)
        {
            LoogaShadowGpuPages gpuPages = _pageTable?.GetGpuPages(camera);
            requests = gpuPages?.RefillRequests ?? 0;
            fallbacks = gpuPages?.RefillFallbacks ?? 0;
            pages = gpuPages?.RefilledPages ?? 0L;
        }

        /// <summary>Pages around each mark that the GPU-owned page table wants too (diagnostics, default 0).</summary>
        public static int GpuPageMarkMargin
        {
            get => LoogaShadowGpuPages.MarkMargin;
            set => LoogaShadowGpuPages.MarkMargin = Mathf.Clamp(value, 0, 4);
        }

        /// <summary>
        /// True (default): a page that must draw again keeps showing its old shadow until its fill, instead of the coarser
        /// level. False is for comparisons.
        /// </summary>
        public static bool GpuShowStalePages
        {
            get => LoogaShadowGpuPages.ShowStalePages;
            set => LoogaShadowGpuPages.ShowStalePages = value;
        }

        /// <summary>
        /// True (default): each pixel marks the shadow pages of its own sample reach (graphics option "Shadow Page Marks").
        /// False: one rectangle for each 2 x 2 pixels, which in foliage also takes the pages between near and far pixels.
        /// </summary>
        public static bool ExactPageMarks
        {
            get => LoogaShadowPageMarking.ExactMarks;
            set => LoogaShadowPageMarking.ExactMarks = value;
        }

        /// <summary>
        /// True (default): one pixel of each 2 x 2 block marks the shadow pages that it reads (graphics option "Shadow Page
        /// Mark Pixels"). False: all pixels mark.
        /// </summary>
        public static bool SparsePageMarks
        {
            get => LoogaShadowPageMarking.SparseMarks;
            set => LoogaShadowPageMarking.SparseMarks = value;
        }

        /// <summary>
        /// Diagnostics: the most doubling levels, 1 to 10 (default 10). With 4, the page check's reference atlas holds
        /// every level (PagesVersusClipmaps has 4 level tiles).
        /// </summary>
        public int DoublingLevelLimit
        {
            get => _doublingLevelLimit;
            set => _doublingLevelLimit = Mathf.Clamp(value, 1, MaximumClipmapCount);
        }

        /// <summary>
        /// Diagnostics: in doubling frames, an empty page table entry points at the nearest coarser page (stage C2 step
        /// 6d1). The resolve then reads one entry per tap. Off: a tap without a page reads the coarser levels in a
        /// loop, as the quality table's levels do (default on).
        /// </summary>
        public bool PropagatedPageEntries
        {
            get => _propagatedPageEntries;
            set => _propagatedPageEntries = value;
        }

        /// <summary>
        /// Diagnostics: the PCSS filter starts at the finest level whose kernel radius is below about 203 texels
        /// (stage C2 step 6d2, LoogaKernelLevel). The finer levels would hand the kernel to that level in full, so
        /// their filter is not sampled. The page marking follows. Off: the filter starts at the receiver's level
        /// (default on).
        /// </summary>
        public bool KernelTexelLevels
        {
            get => _kernelTexelLevels;
            set => _kernelTexelLevels = value;
        }

        /// <summary>
        /// Diagnostics: the PCSS filter reads 8 taps over the whole disk first, and ends when all of them are lit or all
        /// are in shadow. Off: each penumbra filter reads all taps of the quality (default on).
        /// </summary>
        public bool AdaptiveFilter
        {
            get => _adaptiveFilter;
            set => _adaptiveFilter = value;
        }

        /// <summary>
        /// Diagnostics: transparent receivers that read pages (LoogaTransparentMainLightShadow) take the level of the
        /// opaque resolve from all levels (stage C2 step 6e). Off: they take URP's cascade, which holds only levels 0
        /// to 3 (default on).
        /// </summary>
        public bool PagedTransparentLevels
        {
            get => _pagedTransparentLevels;
            set => _pagedTransparentLevels = value;
        }

        /// <summary>The number of views of the last planned Looga Instancing view cull (PagedInstancingViews).</summary>
        public int LastInstancingViewCount => _instancingViewCount;

        /// <summary>
        /// Diagnostics: the most views of one cull of the GPU caster scene, 1 to LoogaShadowCasterScene.ViewsPerCull
        /// (default). A smaller value culls the same views in more culls (stage C2 step 6b2 tests).
        /// </summary>
        public int SceneCullViewLimit
        {
            get => _sceneCullViewLimit;
            set => _sceneCullViewLimit = Mathf.Clamp(value, 1, LoogaShadowCasterScene.ViewsPerCull);
        }

        /// <summary>
        /// Diagnostics (default false): true = when the fill views of a frame with the GPU-owned page table do not fit into
        /// one cull with the level views (LoogaShadowCasterScene.ViewsPerCull), the pages of one level wait for the next frame
        /// and read a coarser level. False: the frame takes a second cull, so no page waits (as Unreal draws the marked
        /// virtual shadow pages in the same frame). The waiting pages lost the fine casters (grass) in squares of pages that
        /// came back a frame later: patches that popped in while the camera moved. A second cull costs about 1 ms CPU and
        /// 0.1 to 0.6 ms GPU while the camera moves (Kubera World, 4K).
        /// </summary>
        public bool DefersFillViews
        {
            get => _defersFillViews;
            set => _defersFillViews = value;
        }

        /// <summary>The levels that waited in the last frame with the GPU-owned page table (bit = level).</summary>
        public int LastDeferredLevels { get; private set; }

        /// <summary>
        /// Diagnostics: the most levels with an engine split in paged frames, 1 to 4 (default 4). Coarser levels get no
        /// engine split (stage C2 step 6b3 tests at 4 levels).
        /// </summary>
        public int EngineSplitLevelLimit
        {
            get => _engineSplitLevelLimit;
            set => _engineSplitLevelLimit = Mathf.Clamp(value, 1, MaximumEngineSplitLevels);
        }

        /// <summary>
        /// The finest levels of the last planned frame that have an engine split. Engine-path casters (renderers that
        /// the GPU caster scene does not draw) cast shadows only into these levels.
        /// </summary>
        public int LastEngineSplitLevels => _engineSplitLevels;

        /// <summary>The culls (groups of scene views) of the last planned Looga Instancing view cull.</summary>
        public int LastInstancingViewCulls => _instancingViewCulls;

        /// <summary>The main light splits of the last planned frame whose Instancing casters the view cull drew.</summary>
        public int LastInstancingSplits => _instancingSplits;

        /// <summary>
        /// Experimental (PagedResolve): the most memory in MB of the page pool (static and dynamic pages) of a game or
        /// other camera that is not a Scene view. 0 (default): the quality tier's budget (Low 128, Medium and High 160,
        /// Ultra 256). Under the budget, the coarse levels keep their pages first; a finer level that does not fit
        /// keeps the pages nearest the camera, and its other receivers read the next coarser level (coarser shadows,
        /// no holes). The floor is two windows of last-level pages (about 37 MB at a tile resolution of 2,048).
        /// </summary>
        public float PagePoolBudget
        {
            get => _pagePoolBudget;
            set => _pagePoolBudget = Mathf.Max(value, 0f);
        }

        /// <summary>
        /// Experimental (PagedResolve): the page pool budget in MB of a Scene view camera. 0 (default): the budget of
        /// the Scene view's tier (the game tier, or the per-user Scene view quality in the Scene Camera menu). Each
        /// camera has its own pool, so a Scene view never takes pages from a game camera.
        /// </summary>
        public float SceneViewPagePoolBudget
        {
            get => _sceneViewPagePoolBudget;
            set => _sceneViewPagePoolBudget = Mathf.Max(value, 0f);
        }

        /// <summary>Pages copied into the pool in the last prepared frame (PagedResolve).</summary>
        public int LastCopiedPages => _pageTable?.LastCopiedPages ?? 0;

        /// <summary>Window pages with a physical page in the last prepared frame (PagedResolve).</summary>
        public int LastResidentPages => _pageTable?.LastResidentPages ?? 0;

        /// <summary>
        /// Static physical pages of the camera pool in the last prepared frame (PagedResolve). It follows the wanted
        /// pages (receiver-driven allocation).
        /// </summary>
        public int LastPoolPages => _pageTable?.LastPoolPages ?? 0;

        /// <summary>
        /// Dynamic physical pages of the camera pool in the last prepared frame (PagedResolve). It follows the
        /// read-back merge count (LastDynamicPages).
        /// </summary>
        public int LastDynamicCapacity => _pageTable?.LastDynamicCapacity ?? 0;

        /// <summary>Age in frames of the marks that allocated the last prepared frame's pages; -1: no marks.</summary>
        public int LastPageMarksAge => _pageTable?.LastMarksAge ?? -1;

        /// <summary>Window pages that merged dynamic casters, read back one or more frames late (PagedResolve).</summary>
        public int LastDynamicPages => _pageTable?.LastDynamicPages ?? 0;

        /// <summary>
        /// Last-level pages of the last read-back merge that lost their dynamic casters because the pool had no free
        /// dynamic page (PagedResolve). 0 when the pool sizing keeps up. Finer pages read the next coarser level instead
        /// (LastFallbackPages).
        /// </summary>
        public int LastDroppedPages => _pageTable?.LastDroppedPages ?? 0;

        /// <summary>
        /// Pages of the last read-back merge without a free dynamic page that read the next coarser level instead
        /// (PagedResolve). 0 without page pool pressure.
        /// </summary>
        public int LastFallbackPages => _pageTable?.LastFallbackPages ?? 0;

        /// <summary>
        /// Wanted pages that the page pool budget left without a physical page in the last prepared frame
        /// (PagedResolve). Their receivers read a coarser level. 0 without page pool pressure.
        /// </summary>
        public int LastDeniedPages => _pageTable?.LastDeniedPages ?? 0;

        /// <summary>The page pool budget in physical pages of the last prepared frame (PagedResolve).</summary>
        public int LastBudgetPages => _pageTable?.LastBudgetPages ?? 0;

        /// <summary>The marked pages of the camera's last read-back frame (PageMarking).</summary>
        public bool TryGetPageStatistics(Camera camera, out LoogaShadowPageStatistics statistics)
        {
            statistics = null;
            return _pageMarking != null && _pageMarking.TryGetStatistics(camera, out statistics);
        }

        /// <summary>The marked pages of the last read-back frame of any camera (PageMarking).</summary>
        public LoogaShadowPageStatistics LastPageStatistics => _pageMarking?.LastStatistics;

        public override void Create()
        {
            MigrateLegacySettings();
            name = FeatureName;
            EnsureMaterial();

            _atlasPass ??= new ClipmapAtlasPass();
            _sunPass ??= new SunPass { renderPassEvent = RenderPassEvent.AfterRenderingGbuffer + 1 };
            _sunOnlyPass ??= new SunOnlyPass();
            _sunTransparentsPass ??= new SunTransparentsPass();
            _resolvePass ??= new ResolvePass();
            _transparentShadowReceiverPass ??= new TransparentShadowReceiverPass();
            _debugOverlayPass ??= new DebugOverlayPass();
            _occluderPrepass ??= new OccluderPrepass();
            _receiverBounds ??= new LoogaShadowReceiverBounds();
            _pageMarking ??= new LoogaShadowPageMarking();
            _pageTable ??= new LoogaShadowPageTable();
            _casterCache ??= new LoogaShadowCasterCache(MaximumClipmapCount);
            EnsureReceiverBoundsShader();
            _receiverBounds.SetShader(_receiverBoundsShader);

            RenderPipelineManager.beginCameraRendering -= OnBeginCamera;
            RenderPipelineManager.beginCameraRendering += OnBeginCamera;
            _atlasPass.renderPassEvent = (RenderPassEvent)((int)RenderPassEvent.BeforeRenderingShadows + 1);
            _transparentShadowReceiverPass.renderPassEvent = RenderPassEvent.BeforeRenderingTransparents;
            _debugOverlayPass.renderPassEvent = RenderPassEvent.AfterRenderingOpaques;
        }

        // The context of the camera that renders: the page render executes the deferred culls with it.
        private void OnBeginCamera(ScriptableRenderContext context, Camera camera)
        {
            _renderContext = context;
        }

        // Culls that no page render executed (an unfinished frame).
        private void ReleaseDeferredCulls()
        {
            foreach (CommandBuffer commands in _deferredCulls)
                CommandBufferPool.Release(commands);
            _deferredCulls.Clear();
        }

        public override void OnCameraPreCull(ScriptableRenderer renderer, in CameraData cameraData)
        {
            _raisedShadowDistanceCamera = null;
            RestoreUrpShadowCascades();
            Camera camera = cameraData.camera;
            if (camera == null)
                return;

            // The main light is not known before culling. URP prefers RenderSettings.sun.
            LoogaShadowLightRegistry.TryGet(RenderSettings.sun, out LoogaShadowLight shadowLight);
            LoogaShadowResolvedSettings settings = ResolveSettings(camera, shadowLight);
            if (!ShouldRenderCamera(camera, settings.RenderSceneView) || !EnsureMaterial())
                return;

            // URP culls shadow casters for every cascade of its main-light shadow map before
            // AddRenderPasses can turn that map off, and Looga then culls its own levels, which
            // replaces URP's result. Cull a single cascade for URP until AddRenderPasses restores
            // the asset. With GPU Resident Drawer, each cascade is a culling job over every instance.
            ReduceUrpShadowCascades();
            // Looga Instancing runs a compute cull for every shadow cull. Skip URP's, which nothing draws.
            if (RenderSettings.sun != null)
            {
                _ignoredInstanceCullLight = RenderSettings.sun;
                LoogaSoft.Instancing.InstanceShadowSplits.IgnoreCulls(_ignoredInstanceCullLight);
            }

            // The engine drops shadow casters beyond the culling shadow distance, which URP takes
            // from its asset. Raise it to the Looga shadow distance for the cull. AddRenderPasses
            // restores URP's value before URP's shadow passes read it, so additional-light shadows
            // keep their own range and fade.
            ref float maxShadowDistance = ref cameraData.maxShadowDistance;
            float shadowDistance = Mathf.Min(settings.ShadowDistance, camera.farClipPlane);
            if (maxShadowDistance <= 0f || shadowDistance <= maxShadowDistance)
                return;

            _urpMaxShadowDistance = maxShadowDistance;
            _raisedShadowDistanceCamera = camera;
            maxShadowDistance = shadowDistance;
        }

        public override void AddRenderPasses(ScriptableRenderer renderer, ref RenderingData renderingData)
        {
            RestoreUrpShadowDistance(ref renderingData);
            RestoreUrpShadowCascades();
            if (!isActive || !EnsureMaterial())
                return;

            // Paged levels beyond the engine splits need the plain renderers in the GPU caster scene (U-C21).
            if (_automaticCasterTracking || _virtualShadowPages)
                LoogaShadowCasterTracking.Request(_casterCullLayer);

            Camera camera = renderingData.cameraData.camera;
            int mainLightIndex = renderingData.lightData.mainLightIndex;
            if (camera == null || mainLightIndex < 0)
                return;

            VisibleLight visibleLight = renderingData.lightData.visibleLights[mainLightIndex];
            Light mainLight = visibleLight.light;
            if (mainLight == null || visibleLight.lightType != LightType.Directional || mainLight.shadows == LightShadows.None)
                return;

            LoogaShadowLightRegistry.TryGet(mainLight, out LoogaShadowLight shadowLight);
            LoogaShadowResolvedSettings settings = ResolveSettings(camera, shadowLight);
            if (!ShouldRenderCamera(camera, settings.RenderSceneView))
                return;

            if (AddSunOnlyPasses(renderer, ref renderingData, camera, mainLight, settings))
            {
                return;
            }

            ReleaseIdleCameras(camera);
            // The page table allocates the pages before the cache rects are planned (BuildClipmaps).
            LoogaShadowPageTable pageTable = GetPageTable(camera);
            LastPagedFrame = pageTable != null;
            if (pageTable != null && CanUseDoublingLevels())
                // The limit can be older than the level capacity (a script reload keeps the field).
                settings = ResolveSettings(camera, shadowLight, Mathf.Min(_doublingLevelLimit, MaximumClipmapCount));
            BuildClipmaps(camera, mainLight, settings, pageTable,
                renderingData.cameraData.cameraTargetDescriptor.height);
            FillPageSources(pageTable != null, settings.ClipmapCount);
            pageTable?.Prepare(camera, _pageSources, _scratchFrame, settings.DoublingLevels && _propagatedPageEntries);
            bool usesDeferredLighting = GetUsesDeferredLighting(renderer);
            bool usesAccurateGBufferNormals =
                usesDeferredLighting && GetUsesAccurateGBufferNormals(renderer);
            LoogaSunShadowSource sunSource = LoogaSunShadowSource.Current;
            bool takesSun = sunSource != null && usesDeferredLighting && pageTable != null &&
                _pageCheck == LoogaShadowPageCheck.Off && sunSource.Takes(camera);
            RenderTextureDescriptor cameraTarget = renderingData.cameraData.cameraTargetDescriptor;
            // While the source loads, the pages draw the shadows of all surfaces.
            if (takesSun && !(_isSunReady ?? sunSource.Prepare(camera, mainLight, new Vector2Int(cameraTarget.width, cameraTarget.height))))
                sunSource = null;
            _atlasPass.SunSource = takesSun ? sunSource : null;
            _resolvePass.SunSource = _atlasPass.SunSource;

            _atlasPass.Setup(
                mainLightIndex,
                visibleLight,
                settings,
                _worldToShadow,
                _viewMatrices,
                _projectionMatrices,
                _clipmapCenters,
                _clipmapRadii,
                _clipmapRects,
                _clipmapSplits);
            _atlasPass.SetupCache(
                _casterCacheMaterial,
                _levelModes,
                _cachedLevels,
                _engineCached,
                _windCached,
                _windSafeDistances,
                _staticSplits,
                _staticSplitLevels,
                _staticSplitRects,
                _staticSplitExposed,
                _staticSplitCount,
                _engineSplitLevels);
            _atlasPass.SetupCasters(_casterViews, _exposedViews, _levelViews);
            _atlasPass.SetupCasterScene(_activeScene, _sceneExposedViews, _sceneLevelViews, _instancingViewCount > 0,
                _instancingSplits, _instancingViewCount > 0 ? _instancingRepair : null);
            _atlasPass.SetupPages(
                _pageSources,
                pageTable,
                pageTable != null && _pageMarkingEnabled && _pageCheck == LoogaShadowPageCheck.PagesVersusClipmaps,
                _scratchFrame);
            _atlasPass.SetupDynamicPageWrites(_writesDynamicPages ? _dynamicPageMarks : null);
            _atlasPass.SetupGpuPages(
                GetPageMarking(),
                _pageOrigins,
                _pageKeys,
                _pageMarkingEnabled ? _pageCheck : LoogaShadowPageCheck.Off,
                _pageMarkingEnabled,
                _kernelTexelLevels,
                usesDeferredLighting && _deferredDepthPrepass != LoogaShadowDepthPrepass.Full,
                _renderContext,
                _deferredCulls);
            _atlasPass.SetupReferenceCapture(_pageReferenceCapture, _pageReferenceCaptureStatics);
            LoogaShadowCasters.SetDrawnLight(mainLight);

            float softShadowQuality = GetSoftShadowQuality(
                mainLight,
                renderingData.shadowData.supportsSoftShadows);
            Vector4 mainLightShadowParams = GetMainLightShadowParams(
                mainLight.shadowStrength,
                softShadowQuality,
                settings.ShadowDistance);

            // In deferred, Looga GTAO has the first step after the G-buffer and Looga GI the second one. The camera adds Looga GI before
            // the renderer features, so both start on the async compute queue before these passes.
            RenderPassEvent depthEvent = usesDeferredLighting
                ? RenderPassEvent.AfterRenderingGbuffer + 2
                : RenderPassEvent.AfterRenderingPrePasses + 1;
            bool pagesAfterGBuffer = _scratchFrame && _pagesAfterGBuffer;
            _atlasPass.renderPassEvent = pagesAfterGBuffer
                ? depthEvent
                : (RenderPassEvent)((int)RenderPassEvent.BeforeRenderingShadows + 1);
            _resolvePass.renderPassEvent = pagesAfterGBuffer ? (RenderPassEvent)((int)depthEvent + 1) : depthEvent;
            bool sunStartsEarly = _resolvePass.SunSource is { StartsEarly: true };
            // The resolve makes the graphics queue wait for the source, so it comes after all other work before the lighting. The camera
            // adds the reflections, which have the same step, before the renderer features.
            if (sunStartsEarly) _resolvePass.renderPassEvent = RenderPassEvent.BeforeRenderingDeferredLights - 1;
            LoogaShadowPageMarking pageMarking = pageTable != null || _pageMarkingEnabled ? GetPageMarking() : null;
            pageTable?.SetCasterViews(_casterViews, _levelViews);
            _resolvePass.Setup(
                _resolveMaterial,
                _receiverBounds,
                pageMarking,
                _pageOrigins,
                pageMarking != null ? _pageCheck : LoogaShadowPageCheck.Off,
                !_gpuPages || _pageMarkingEnabled,
                pageTable,
                _pageKeys,
                settings,
                _worldToShadow,
                _clipmapCenters,
                _clipmapRadii,
                _clipmapRects,
                -mainLight.transform.forward,
                mainLightShadowParams,
                usesDeferredLighting,
                usesAccurateGBufferNormals,
                usesDeferredLighting && _deferredDepthPrepass != LoogaShadowDepthPrepass.Full,
                HalfResolutionResolveOverride ?? _halfResolutionResolve,
                _kernelTexelLevels,
                _adaptiveFilter,
                _pagedTransparentLevels);
            _transparentShadowReceiverPass.Setup(
                settings,
                _worldToShadow,
                _clipmapCenters,
                _clipmapRadii,
                mainLightShadowParams,
                _pagedTransparentFallback && !settings.DoublingLevels);

            if (sunStartsEarly)
            {
                _sunPass.Setup(_resolvePass.SunSource, settings);
                renderer.EnqueuePass(_sunPass);
            }
            renderer.EnqueuePass(_atlasPass);
            renderer.EnqueuePass(_resolvePass);
            renderer.EnqueuePass(_transparentShadowReceiverPass);
            if (usesDeferredLighting && _deferredDepthPrepass == LoogaShadowDepthPrepass.OpaqueOccluders)
                renderer.EnqueuePass(_occluderPrepass);

            // Looga renders the main light's shadows, so URP's own cascaded shadow map would be drawn
            // for nothing. Without main-light shadow support URP's pass binds an empty shadow map and
            // default parameters instead; the passes above replace those. URP has already culled its
            // shadow map by now, as one cascade (see OnCameraPreCull).
            renderingData.shadowData.supportsMainLightShadows = false;

            if (settings.DebugView != LoogaShadowDebugView.Off)
            {
                _debugOverlayPass.Setup(
                    _resolveMaterial,
                    settings,
                    _worldToShadow,
                    _clipmapCenters,
                    _clipmapRadii,
                    _clipmapRects,
                    -mainLight.transform.forward,
                    usesDeferredLighting,
                    usesAccurateGBufferNormals);
                renderer.EnqueuePass(_debugOverlayPass);
            }

            RenderTextureDescriptor descriptor = renderingData.cameraData.cameraTargetDescriptor;
            LoogaShadowRuntimeDiagnostics.RecordCamera(
                camera,
                descriptor.width,
                descriptor.height,
                settings.AtlasResolution,
                settings.ClipmapCount,
                _engineSplitLevels,
                settings.DebugView,
                mainLight,
                settings.SettingsSource);
        }

        /// <summary>
        /// For tests: true = a camera draws its shadow pages in each frame. False (default): it draws none while Looga Sun Rays gives all
        /// its sun shadows and no system reads the pages (<see cref="LoogaShadowPageReaders"/>).
        /// </summary>
        internal static bool KeepsPages { get; set; }

        // Adds only the passes of the source. False when the camera needs the pages, also while the source loads its data.
        private bool AddSunOnlyPasses(ScriptableRenderer renderer, ref RenderingData renderingData, Camera camera, Light sun,
            in LoogaShadowResolvedSettings settings)
        {
            _isSunReady = null;
            LoogaSunShadowSource source = LoogaSunShadowSource.Current;
            if (source == null) return false;

            if (source.PagelessCamera == camera) source.PagelessCamera = null;
            if (KeepsPages || settings.DebugView != LoogaShadowDebugView.Off || _pageCheck != LoogaShadowPageCheck.Off ||
                HasAtlasReaders() || !GetUsesDeferredLighting(renderer) || LoogaShadowPageReaders.Any(camera) || !source.Takes(camera) ||
                !source.SupportsTransparents)
            {
                return false;
            }
            RenderTextureDescriptor target = renderingData.cameraData.cameraTargetDescriptor;
            _isSunReady = source.Prepare(camera, sun, new Vector2Int(target.width, target.height));
            if (_isSunReady == false) return false;

            source.PagelessCamera = camera;
            // The next frame with pages starts new ones. Until then their memory is free.
            if (_cameraLastRenders.ContainsKey(camera) && ReleaseCamera(camera))
            {
                _cameraLastRenders.Remove(camera);
            }

            // The registered casters must not draw into the culling callbacks of the engine, as with pages.
            LoogaShadowCasters.SetDrawnLight(sun);
            Vector4 shadowParams = GetMainLightShadowParams(sun.shadowStrength,
                GetSoftShadowQuality(sun, renderingData.shadowData.supportsSoftShadows), settings.ShadowDistance);
            _sunOnlyPass.renderPassEvent = source.StartsEarly
                ? RenderPassEvent.BeforeRenderingDeferredLights - 1
                : RenderPassEvent.AfterRenderingGbuffer + 3;
            _sunOnlyPass.Setup(source, settings, shadowParams);
            if (source.StartsEarly)
            {
                _sunPass.Setup(source, settings);
                renderer.EnqueuePass(_sunPass);
            }
            renderer.EnqueuePass(_sunOnlyPass);
            _sunTransparentsPass.Setup(source);
            renderer.EnqueuePass(_sunTransparentsPass);
            if (_deferredDepthPrepass == LoogaShadowDepthPrepass.OpaqueOccluders)
            {
                renderer.EnqueuePass(_occluderPrepass);
            }
            renderingData.shadowData.supportsMainLightShadows = false;
            LastPagedFrame = false;
            return true;
        }

        // The usual transparent shaders of URP read the shadow atlas, unless the settings leave them without static shadows.
        private bool HasAtlasReaders()
        {
            return !_virtualShadowPages || _pagedTransparentFallback && !CanUseDoublingLevels();
        }

        protected override void Dispose(bool disposing)
        {
            RestoreUrpShadowCascades();
            RenderPipelineManager.beginCameraRendering -= OnBeginCamera;
            ReleaseDeferredCulls();
            Shader.SetGlobalInteger(LoogaShadowShaderIds.ShadowsEnabled, 0);
            _atlasPass?.Dispose();
            _receiverBounds?.Dispose();
            _receiverBounds = null;
            _pageMarking?.Dispose();
            _pageMarking = null;
            _pageTable?.Dispose();
            _pageTable = null;
            _casterCache?.Dispose();
            _casterCache = null;
            _instancingRepair.Dispose();
            _resolvePass?.Dispose();
            _dynamicPageMarks?.Dispose();
            _dynamicPageMarks = null;
            _residentPages?.Dispose();
            _residentPages = null;
            foreach (GraphicsBuffer views in _pageMarkViews)
                views.Dispose();
            _pageMarkViews.Clear();
            CoreUtils.Destroy(_resolveMaterial);
            _resolveMaterial = null;
            CoreUtils.Destroy(_casterCacheMaterial);
            _casterCacheMaterial = null;
            _blueNoiseTexture = null;
            LoogaShadowRuntimeDiagnostics.Reset();
            base.Dispose(disposing);
        }

        private void OnValidate()
        {
            MigrateLegacySettings();
            _settings.EnsureInitialized();
            _settings.Validate();
        }

        private void MigrateLegacySettings()
        {
            if (_rendererSettingsVersion >= RendererSettingsVersion)
                return;

            // The former Profile enum value was zero. Renderer-feature mode was one.
            if (_legacySettingsSource == 0 && _legacyProfile != null)
                _settings = _legacyProfile.Settings;
            else
                _settings.EnsureInitialized();

            _settings.Validate();
            _legacyProfile = null;
            _legacySettingsSource = 1;
            _rendererSettingsVersion = RendererSettingsVersion;
        }

        // The settings of a camera: a Scene view takes the per-user Scene view tier when one is set (U-C36 = A).
        private LoogaShadowResolvedSettings ResolveSettings(Camera camera, LoogaShadowLight shadowLight,
            int maximumDoublingLevels = 0)
        {
            LoogaShadowQuality? quality = null;
#if UNITY_EDITOR
            if (camera.cameraType == CameraType.SceneView)
                quality = LoogaShadowSceneView.QualityOverride;
#endif
            int levelResolution = (int)(LevelResolutionOverride ?? _levelResolution);
            // Only fog, water and other transparent surfaces read the pages of a camera with another sun shadow method.
            if (LoogaSunShadowSource.Current != null && LoogaSunShadowSource.Current.Takes(camera))
                levelResolution = Mathf.Min(levelResolution, (int)LoogaSunShadowSource.PageResolution);

            return LoogaShadowResolvedSettings.Resolve(_settings, shadowLight, maximumDoublingLevels, quality,
                levelResolution);
        }

        // The page pool budget of a camera in MB: the override of its camera type, else the tier's budget.
        private float GetPagePoolBudget(Camera camera, LoogaShadowResolvedSettings settings)
        {
            float budget = camera.cameraType == CameraType.SceneView ? _sceneViewPagePoolBudget : _pagePoolBudget;
            return budget > 0f ? budget : settings.PagePoolBudget;
        }

        // Frees the per-camera states (page table, page marks, caster caches, receiver bounds) of cameras that did
        // not render during IdleCameraRenders renders of other cameras (U-C36 = A). The count advances only when
        // cameras render, so an idle editor frees nothing. A state with a pending readback is freed on a later render.
        private void ReleaseIdleCameras(Camera camera)
        {
            _cameraRenderCount++;
            _cameraLastRenders[camera] = _cameraRenderCount;
            foreach (KeyValuePair<Camera, long> entry in _cameraLastRenders)
            {
                if (entry.Key == null || _cameraRenderCount - entry.Value > IdleCameraRenders)
                    _idleCameras.Add(entry.Key);
            }

            foreach (Camera idle in _idleCameras)
            {
                if (idle == null || ReleaseCamera(idle))
                    _cameraLastRenders.Remove(idle);
            }

            _idleCameras.Clear();
        }

        // Frees the states of a camera. False while a readback is pending.
        private bool ReleaseCamera(Camera camera)
        {
            bool released = _pageTable == null || _pageTable.ReleaseCamera(camera);
            released &= _pageMarking == null || _pageMarking.ReleaseCamera(camera);
            released &= _casterCache == null || _casterCache.ReleaseCamera(camera);
            released &= _receiverBounds == null || _receiverBounds.ReleaseCamera(camera);
            return released;
        }

        private static bool ShouldRenderCamera(Camera camera, bool renderSceneView)
        {
            if (camera.cameraType == CameraType.Game)
                return true;

            return camera.cameraType == CameraType.SceneView && renderSceneView;
        }

        private bool EnsureMaterial()
        {
            if (_resolveMaterial == null)
            {
                if (_resolveShader == null)
                    _resolveShader = Shader.Find(ShaderName);

                if (_resolveShader == null)
                    return false;

                _resolveMaterial = CoreUtils.CreateEngineMaterial(_resolveShader);
                if (_resolveMaterial == null)
                    return false;
            }

            EnsureBlueNoiseTexture();
            return true;
        }

        // Without the shader, every level is drawn uncached.
        private bool EnsureCasterCacheMaterial()
        {
            if (_casterCacheMaterial != null)
                return true;

            if (_casterCacheShader == null)
                _casterCacheShader = Shader.Find(CasterCacheShaderName);

            if (_casterCacheShader == null)
                return false;

            _casterCacheMaterial = CoreUtils.CreateEngineMaterial(_casterCacheShader);
            return _casterCacheMaterial != null;
        }

        private void RestoreUrpShadowDistance(ref RenderingData renderingData)
        {
            if (_raisedShadowDistanceCamera == null)
                return;

            if (_raisedShadowDistanceCamera == renderingData.cameraData.camera)
                renderingData.cameraData.maxShadowDistance = _urpMaxShadowDistance;

            _raisedShadowDistanceCamera = null;
        }

        private void ReduceUrpShadowCascades()
        {
            UniversalRenderPipelineAsset asset = UniversalRenderPipeline.asset;
            if (asset == null || asset.shadowCascadeCount <= 1)
                return;

            _reducedCascadeAsset = asset;
            _urpShadowCascadeCount = asset.shadowCascadeCount;
            asset.shadowCascadeCount = 1;
        }

        // The asset is shared and serialized, so the count is put back within the same camera
        // render, and again on the next cull or on dispose if a render stopped early.
        private void RestoreUrpShadowCascades()
        {
            if (_ignoredInstanceCullLight != null)
                LoogaSoft.Instancing.InstanceShadowSplits.ResumeCulls(_ignoredInstanceCullLight);
            _ignoredInstanceCullLight = null;

            if (_reducedCascadeAsset == null)
                return;

            _reducedCascadeAsset.shadowCascadeCount = _urpShadowCascadeCount;
            _reducedCascadeAsset = null;
        }

        private void EnsureReceiverBoundsShader()
        {
#if UNITY_EDITOR
            // Compute shaders have no Shader.Find, so the renderer asset keeps a reference
            // that player builds include.
            if (_receiverBoundsShader != null)
                return;

            _receiverBoundsShader = UnityEditor.AssetDatabase.LoadAssetAtPath<ComputeShader>(
                ReceiverBoundsShaderPath);
            if (_receiverBoundsShader != null)
                UnityEditor.EditorUtility.SetDirty(this);
#endif
        }

        // The paged resolve allocates its pages from the marks, so it marks also without PageMarking.
        private LoogaShadowPageMarking GetPageMarking()
        {
            if ((!_pageMarkingEnabled && !_virtualShadowPages) || _pageMarking == null)
                return null;

            if (!_pageMarking.IsSupported)
                _pageMarking.SetShader(Resources.Load<ComputeShader>(PageShaderResource));
            return _pageMarking.IsSupported ? _pageMarking : null;
        }

        private const int CacheUnwrapMaxShaderPass = 2;
        private static readonly int PagedCasterCacheId = Shader.PropertyToID("_LoogaShadowCasterCache");
        private static readonly int PagedCasterCacheOffsetId = Shader.PropertyToID("_LoogaShadowCasterCacheOffset");

        private static readonly int PagedCasterCacheTileId = Shader.PropertyToID("_LoogaShadowCasterCacheTile");

        private sealed class UnwrapPagedStaticsData
        {
            public readonly bool[] Paged = new bool[MaximumClipmapCount];
            public TextureHandle Statics;
            public Material CacheMaterial;
            public MaterialPropertyBlock PropertyBlock;
            public int TileResolution;
            public int ClipmapCount;
        }

        // Writes the paged levels' static casters from the statics copy of the atlas (PageReferenceStatics) into their
        // tiles of an atlas, under the casters that the tiles hold: the result equals the clipmap path's tiles (static
        // casters, then the other casters drawn over them). Only the page check reference uses it.
        private static void RecordUnwrapPagedStatics(
            RenderGraph renderGraph,
            ProfilingSampler sampler,
            TextureHandle atlas,
            LoogaShadowFrameData shadowFrameData,
            int clipmapCount)
        {
            using IRasterRenderGraphBuilder builder = renderGraph.AddRasterRenderPass(
                "Looga Shadows Page Check Atlas Statics",
                out UnwrapPagedStaticsData passData,
                sampler);
            passData.CacheMaterial = shadowFrameData.CacheMaterial;
            passData.PropertyBlock ??= new MaterialPropertyBlock();
            passData.TileResolution = shadowFrameData.TileResolution;
            passData.ClipmapCount = clipmapCount;
            passData.Statics = shadowFrameData.PageReferenceStatics;
            for (int level = 0; level < MaximumClipmapCount; level++)
                passData.Paged[level] = shadowFrameData.PagedLevels[level];

            builder.UseTexture(passData.Statics, AccessFlags.Read);
            builder.SetRenderAttachmentDepth(atlas, AccessFlags.ReadWrite);
            builder.AllowPassCulling(false);
            builder.SetRenderFunc(static (UnwrapPagedStaticsData data, RasterGraphContext context) =>
            {
                for (int level = 0; level < data.ClipmapCount; level++)
                {
                    if (!data.Paged[level])
                        continue;

                    var tileOrigin = new Vector2((level & 1) * data.TileResolution, (level >> 1) * data.TileResolution);
                    context.cmd.SetViewport(new Rect(tileOrigin.x, tileOrigin.y, data.TileResolution,
                        data.TileResolution));
                    data.PropertyBlock.SetTexture(PagedCasterCacheId, data.Statics);
                    data.PropertyBlock.SetVector(PagedCasterCacheOffsetId, new Vector4(0f, 0f, data.TileResolution, 0f));
                    data.PropertyBlock.SetVector(PagedCasterCacheTileId, new Vector4(tileOrigin.x, tileOrigin.y, 0f, 0f));
                    context.cmd.DrawProcedural(
                        Matrix4x4.identity,
                        data.CacheMaterial,
                        CacheUnwrapMaxShaderPass,
                        MeshTopology.Triangles,
                        3,
                        1,
                        data.PropertyBlock);
                }
            });
        }

        private const int PagesUnwrapShaderPass = 3;
        private static readonly int PageUnwrapLevelId = Shader.PropertyToID("_LoogaPageUnwrapLevel");

        private sealed class UnwrapPagesData
        {
            public readonly bool[] Paged = new bool[MaximumClipmapCount];
            public Material CacheMaterial;
            public MaterialPropertyBlock PropertyBlock;
            public int TileResolution;
            public int ClipmapCount;
        }

        // Writes the pages of the paged levels into their atlas tiles under the casters that the tiles hold (the
        // transparent fallback). The caches hold only this frame's fill rects, so the pages are the source. Reads the
        // page globals that the opaque resolve bound.
        private static void RecordUnwrapPages(
            RenderGraph renderGraph,
            ProfilingSampler sampler,
            TextureHandle atlas,
            LoogaShadowFrameData shadowFrameData,
            int clipmapCount)
        {
            using IRasterRenderGraphBuilder builder = renderGraph.AddRasterRenderPass(
                "Looga Shadows Paged Transparent Fallback",
                out UnwrapPagesData passData,
                sampler);
            passData.CacheMaterial = shadowFrameData.CacheMaterial;
            passData.PropertyBlock ??= new MaterialPropertyBlock();
            passData.TileResolution = shadowFrameData.TileResolution;
            passData.ClipmapCount = clipmapCount;
            for (int level = 0; level < MaximumClipmapCount; level++)
                passData.Paged[level] = shadowFrameData.PagedLevels[level];

            builder.SetRenderAttachmentDepth(atlas, AccessFlags.ReadWrite);
            builder.AllowPassCulling(false);
            builder.AllowGlobalStateModification(true);
            builder.SetRenderFunc(static (UnwrapPagesData data, RasterGraphContext context) =>
            {
                for (int level = 0; level < data.ClipmapCount; level++)
                {
                    if (!data.Paged[level])
                        continue;

                    context.cmd.SetViewport(new Rect(
                        (level & 1) * data.TileResolution,
                        (level >> 1) * data.TileResolution,
                        data.TileResolution,
                        data.TileResolution));
                    data.PropertyBlock.SetInteger(PageUnwrapLevelId, level);
                    context.cmd.DrawProcedural(
                        Matrix4x4.identity,
                        data.CacheMaterial,
                        PagesUnwrapShaderPass,
                        MeshTopology.Triangles,
                        3,
                        1,
                        data.PropertyBlock);
                }
            });
        }

        private static LoogaShadowPageTable.LevelSource[] CreatePageSources()
        {
            var sources = new LoogaShadowPageTable.LevelSource[MaximumClipmapCount];
            for (int level = 0; level < MaximumClipmapCount; level++)
                sources[level] = new LoogaShadowPageTable.LevelSource();

            return sources;
        }

        // A cached level that uses its cache this frame is paged. Its changed rects are the rects that the cache pass
        // draws: the exposed rects and the owed engine-caster rects with a split this frame.
        private void FillPageSources(bool paged, int clipmapCount)
        {
            for (int level = 0; level < MaximumClipmapCount; level++)
            {
                LoogaShadowPageTable.LevelSource source = _pageSources[level];
                source.Reset();
                LoogaShadowCasterCache.Level entry = _cachedLevels[level];
                if (!paged || level >= clipmapCount || entry == null ||
                    _levelModes[level] == LoogaCachedLevelMode.Uncached)
                    continue;

                source.Paged = true;
                // Engine casters that the level still owes draw into its tile after the clear, and the page check
                // reference keeps its static casters there: the merge then needs a dynamic page per allocated page.
                source.TileHasStatics = !_engineCached[level] || _buildsPageReference;
                // The pages copy the normal fill rects (in a page check frame the tile draws more, AllocatePagedLevels)
                // and keep the nearer depth under the owed rects that get their engine casters this frame.
                for (int rect = 0; rect < _pageCopyRectCounts[level]; rect++)
                    source.AddFill(_pageCopyRects[level * LoogaShadowCasterCache.MaximumExposedRects + rect]);

                for (int split = 0; split < _staticSplitCount; split++)
                {
                    if (_staticSplitLevels[split] == level && _staticSplitExposed[split] < 0)
                        source.AddOwed(_staticSplitRects[split]);
                }
            }
        }

        // The page table of the frame, or null when the frame draws with Cached Levels.
        private LoogaShadowPageTable GetPageTable(Camera camera)
        {
            if (_pageTable == null)
                return null;

            // The pools are large (160 MB per camera), so they live only while pages are used.
            if (!_virtualShadowPages || SimulateNoPageSupport)
            {
                _pageTable.Dispose();
                return null;
            }

            if (!_pageTable.IsSupported)
                _pageTable.SetShader(Resources.Load<ComputeShader>(PageShaderResource));
            if (!_pageTable.SupportsGpuTable)
                _pageTable.SetGpuShader(Resources.Load<ComputeShader>(PageTableShaderResource));
            return SupportsPages(camera) ? _pageTable : null;
        }

        // Pages without one of these parts have missing or wrong shadows. The caches have none of these needs.
        private bool SupportsPages(Camera camera)
        {
            return _pageTable.IsSupported && _pageTable.SupportsGpuTable && GetPageMarking() != null &&
                !camera.stereoEnabled && ClipmapAtlasPass.SupportsRawShadowDepthSampling() &&
                SystemInfo.supportedRandomWriteTargetCount > 0;
        }

        private void EnsureBlueNoiseTexture()
        {
            if (_blueNoiseTexture == null)
            {
                UniversalRenderPipelineRuntimeTextures runtimeTextures =
                    GraphicsSettings.GetRenderPipelineSettings<UniversalRenderPipelineRuntimeTextures>();
                _blueNoiseTexture = runtimeTextures?.blueNoise64LTex;
            }

            bool available = _blueNoiseTexture != null;
            if (available)
                _resolveMaterial.SetTexture(LoogaShadowShaderIds.BlueNoiseTexture, _blueNoiseTexture);

            _resolveMaterial.SetFloat(
                LoogaShadowShaderIds.BlueNoiseAvailable,
                available ? 1f : 0f);
        }

        private bool GetUsesDeferredLighting(ScriptableRenderer renderer)
        {
            if (renderer == null)
                return false;

            if (_cachedRenderer == renderer)
                return _cachedRendererUsesDeferredLighting;

            const System.Reflection.BindingFlags flags =
                System.Reflection.BindingFlags.Instance |
                System.Reflection.BindingFlags.Public |
                System.Reflection.BindingFlags.NonPublic;

            System.Reflection.PropertyInfo property = renderer.GetType().GetProperty("usesDeferredLighting", flags);
            _cachedRenderer = renderer;
            _cachedRendererUsesDeferredLighting =
                property?.PropertyType == typeof(bool) && (bool)property.GetValue(renderer);
            return _cachedRendererUsesDeferredLighting;
        }

        // A typed getter for each renderer type. PropertyInfo.GetValue boxes the value on each frame.
        private static readonly System.Collections.Generic.Dictionary<System.Type, System.Func<object, bool>>
            AccurateNormalsGetters = new();

        private static bool GetUsesAccurateGBufferNormals(ScriptableRenderer renderer)
        {
            if (renderer == null)
                return false;

            System.Type type = renderer.GetType();
            if (!AccurateNormalsGetters.TryGetValue(type, out System.Func<object, bool> read))
            {
                const System.Reflection.BindingFlags flags =
                    System.Reflection.BindingFlags.Instance |
                    System.Reflection.BindingFlags.Public |
                    System.Reflection.BindingFlags.NonPublic;
                System.Reflection.PropertyInfo property = type.GetProperty("accurateGbufferNormals", flags);
                read = property?.PropertyType == typeof(bool)
                    ? (System.Func<object, bool>)typeof(LoogaShadowRendererFeature)
                        .GetMethod(nameof(BindBoolGetter), System.Reflection.BindingFlags.NonPublic |
                            System.Reflection.BindingFlags.Static)
                        .MakeGenericMethod(property.DeclaringType)
                        .Invoke(null, new object[] { property.GetGetMethod(true) })
                    : null;
                AccurateNormalsGetters[type] = read;
            }
            return read != null && read(renderer);
        }

        // An open instance delegate calls the getter without boxing.
        private static System.Func<object, bool> BindBoolGetter<TTarget>(System.Reflection.MethodInfo getter)
            where TTarget : class
        {
            var read = (System.Func<TTarget, bool>)System.Delegate.CreateDelegate(
                typeof(System.Func<TTarget, bool>), getter);
            return target => read((TTarget)target);
        }

        private static LoogaShadowNormalsSource GetEffectiveNormalsSource(
            LoogaShadowNormalsSource requestedSource,
            bool usesDeferredLighting)
        {
            if (requestedSource == LoogaShadowNormalsSource.GBuffer && !usesDeferredLighting)
                return LoogaShadowNormalsSource.ReconstructFromDepth;

            return requestedSource;
        }

        private static ScriptableRenderPassInput GetRequiredInputs(
            LoogaShadowNormalsSource normalsSource)
        {
            ScriptableRenderPassInput inputs = ScriptableRenderPassInput.Depth;
            if (normalsSource == LoogaShadowNormalsSource.DepthNormalsPass)
                inputs |= ScriptableRenderPassInput.Normal;

            return inputs;
        }

        private static TextureHandle GetNormalsTexture(
            UniversalResourceData resourceData,
            LoogaShadowNormalsSource normalsSource)
        {
            return normalsSource switch
            {
                LoogaShadowNormalsSource.GBuffer => resourceData.gBuffer[2],
                LoogaShadowNormalsSource.DepthNormalsPass => resourceData.cameraNormalsTexture,
                _ => TextureHandle.nullHandle
            };
        }

        /// <summary>
        /// The pixels that share one run of the shadow filter: 1 = each pixel filters, 2 or 4 = the pixels of one surface in a 2 x 2 block
        /// take turns (LoogaSharedShadowFilter). Edges and the denoise keep each pixel. Only for game cameras with temporal antialiasing
        /// and paged doubling levels at full resolution.
        /// </summary>
        public static int PixelsPerShadow { get; set; } = 1;

        /// <summary>
        /// True (default): a pixel whose blocker search found a blocker at every sample is in full shadow and does not run the
        /// shadow filter and the denoise. False: every pixel filters (comparisons).
        /// </summary>
        public static bool SkipFullShadow { get; set; } = true;

        /// <summary>For comparisons: the compute filter also runs when each pixel filters, and without temporal antialiasing.</summary>
        public static bool ForceComputeFilter { get; set; }

        /// <summary>
        /// True: compute dispatches denoise the blocker search and the filter result (LoogaShadowDenoise). Each dispatch reads the
        /// depth and normals of a tile one time. False: the pixel passes. The result is the same, except at the screen edge.
        /// </summary>
        public static bool ComputeDenoise { get; set; } = true;

        /// <summary>
        /// True: the shadow levels serve a shorter distance when the picture has too few pixels for their texels, or when the page
        /// pool is too small (LoogaShadowReach). False is for comparisons only: a pool that is too small drops shadows.
        /// </summary>
        public static bool AdaptiveReach { get; set; } = true;

        /// <summary>The reach of the shadow levels in the last frame: the part of each level window that serves receivers.</summary>
        public float LastReach { get; private set; } = 1f;

        private float GetReach(Camera camera, LoogaShadowResolvedSettings settings, LoogaShadowPageTable pageTable, int targetHeight)
        {
            if (!AdaptiveReach || !_gpuPages || !settings.DoublingLevels) return 1f;

            int steps = pageTable.GetGpuPages(camera)?.PressureSteps ?? 0;
            if (!camera.orthographic)
            {
                steps += LoogaShadowReach.GetPictureSteps(
                    targetHeight / (2f * Mathf.Tan(camera.fieldOfView * 0.5f * Mathf.Deg2Rad)), settings.TileResolution);
            }
            return LoogaShadowReach.FromSteps(steps);
        }

        private void BuildClipmaps(Camera camera, Light light, LoogaShadowResolvedSettings settings,
            LoogaShadowPageTable pageTable, int targetHeight)
        {
            // Shadow cameras sit toward the light and look along the rays toward the scene.
            // Unity's directional-light transform.forward is the direction the light travels.
            Vector3 lightDirection = light.transform.forward.normalized;
            Vector3 up = Mathf.Abs(Vector3.Dot(lightDirection, Vector3.up)) > 0.98f
                ? Vector3.forward
                : Vector3.up;
            Quaternion lightRotation = Quaternion.LookRotation(lightDirection, up);
            Matrix4x4 lightWorldToLocal = Matrix4x4.Rotate(Quaternion.Inverse(lightRotation));
            Matrix4x4 lightLocalToWorld = Matrix4x4.Rotate(lightRotation);

            float baseRadius = GetBaseClipmapRadius(
                camera,
                settings,
                out float nearDistance);
            float farDistance = Mathf.Max(
                Mathf.Min(settings.ShadowDistance, camera.farClipPlane),
                nearDistance);
            GetLightSpaceFrustumCorners(camera, nearDistance, lightWorldToLocal, _nearSliceCorners);
            float cameraLightDepth = lightWorldToLocal.MultiplyPoint3x4(camera.transform.position).z;

            // Visible receivers lie inside the view frustum up to the shadow distance.
            GeometryUtility.CalculateFrustumPlanes(camera, _cameraFrustumPlanes);
            Transform cameraTransform = camera.transform;
            _cameraFrustumPlanes[5] = new Plane(
                -cameraTransform.forward,
                cameraTransform.position + cameraTransform.forward * farDistance);
            Vector2 previousCenter = Vector2.zero;
            float previousRadius = 0f;
            float previousUsableHalfExtent = 0f;
            Vector3 cameraLightPosition = lightWorldToLocal.MultiplyPoint3x4(camera.transform.position);
            _staticSplitCount = 0;
            _scratchFrame = false;
            bool canCache = _casterCache != null && !camera.stereoEnabled && EnsureCasterCacheMaterial();
            _gpuPages = canCache && pageTable != null && pageTable.SupportsGpuTable && _gpuPageTable &&
                _pagesAfterGBuffer && settings.DoublingLevels && _propagatedPageEntries && GetPageMarking() != null;
            _casterCache?.RemoveDestroyedCameras();
            LastReach = GetReach(camera, settings, pageTable, targetHeight);

            for (int level = 0; level < MaximumClipmapCount; level++)
            {
                // With pages (PagedResolve), every level is paged: a paged level is a cached level without a cache
                // texture.
                bool cached = canCache && level < settings.ClipmapCount &&
                    (pageTable != null || settings.IsCachedLevel(level));
                _levelModes[level] = LoogaCachedLevelMode.Uncached;
                _cachedLevels[level] = null;
                _engineCached[level] = false;
                _windCached[level] = false;
                _windSafeDistances[level] = 0f;
                _pendingCachePlans[level].Pending = false;
                if (!cached)
                    _casterCache?.ReleaseLevel(camera, level);

                if (level >= settings.ClipmapCount)
                {
                    _worldToShadow[level] = Matrix4x4.zero;
                    _viewMatrices[level] = Matrix4x4.identity;
                    _projectionMatrices[level] = Matrix4x4.identity;
                    _clipmapCenters[level] = Vector4.zero;
                    _clipmapRadii[level] = Vector4.zero;
                    _clipmapRects[level] = Vector4.zero;
                    _clipmapSplits[level] = default;
                    _pageOrigins[level] = Vector4.zero;
                    _pageKeys[level] = default;
                    continue;
                }

                float radius;
                if (settings.DoublingLevels)
                {
                    radius = settings.GetDoublingRadius(level);
                }
                else
                {
                    float clipmapT = settings.ClipmapCount > 1
                        ? level / (settings.ClipmapCount - 1f)
                        : 0f;
                    float coverageRatio = Mathf.Max(
                        settings.ShadowDistance / baseRadius,
                        1f);
                    radius = baseRadius * Mathf.Pow(coverageRatio, clipmapT);
                }

                int clipmapResolution = settings.TileResolution;
                float worldTexelSize = radius * 2f / clipmapResolution;
                _cameraPages[level] = new Vector2(cameraLightPosition.x, cameraLightPosition.y) /
                    (worldTexelSize * LoogaShadowPageTable.PageTexels);

                // The resolve shader hands receivers in the outer guard and blend band to the next
                // level (LoogaClipmapEdgeBlend), so only the inner square serves this level alone.
                float handoffLocal = ClipmapGuardTexels / clipmapResolution +
                    (level + 1 < settings.ClipmapCount ? settings.ClipmapBlend : 0f);
                // The last level serves all receivers that are left.
                float reach = level + 1 < settings.ClipmapCount ? LastReach : 1f;
                float usableHalfExtent = radius * reach * Mathf.Max(1f - 2f * handoffLocal, 0.25f);

                Vector3 lightSpaceCenter;
                float centerTexelX;
                float centerTexelY;
                if (settings.DoublingLevels)
                {
                    // Stage C2 step 6c: the camera's light-space position on the nearest whole page of the level, so
                    // the window moves by whole pages and the level texels stay fixed. A finer level then lies within
                    // 0.59 of this radius from the centre, inside the usable square: no clamp is necessary.
                    float pageSize = worldTexelSize * LoogaShadowPageTable.PageTexels;
                    centerTexelX = Mathf.Round(cameraLightPosition.x / pageSize) * LoogaShadowPageTable.PageTexels;
                    centerTexelY = Mathf.Round(cameraLightPosition.y / pageSize) * LoogaShadowPageTable.PageTexels;
                    lightSpaceCenter = new Vector3(centerTexelX * worldTexelSize, centerTexelY * worldTexelSize,
                        cameraLightDepth);
                }
                else
                {
                    FitReceiverLevel(camera, lightWorldToLocal, nearDistance, farDistance, usableHalfExtent,
                        cameraLightDepth, level, previousCenter, previousRadius, worldTexelSize, out lightSpaceCenter,
                        out centerTexelX, out centerTexelY);
                }

                // The finer level (its centre is still previousCenter) serves all receivers within the wind distance.
                if (cached && level > 0)
                {
                    float cameraOffset = Mathf.Max(
                        Mathf.Abs(cameraLightPosition.x - previousCenter.x),
                        Mathf.Abs(cameraLightPosition.y - previousCenter.y));
                    _windSafeDistances[level] = Mathf.Max(previousUsableHalfExtent - cameraOffset, 0f);
                    _windCached[level] = _windSafeDistances[level] >= Mathf.Max(ActiveWindDistance, DynamicCasterDistance);
                }
                if (level == 0 || !_windCached[level]) MovingCasterTexel = worldTexelSize;

                previousCenter = new Vector2(lightSpaceCenter.x, lightSpaceCenter.y);
                previousRadius = radius;
                previousUsableHalfExtent = usableHalfExtent;
                // The atlas transform keeps the light-space axes (no flip), so local texel (0, 0) is half a level
                // left of and below the centre texel.
                _pageOrigins[level] = new Vector4(
                    centerTexelX - clipmapResolution / 2,
                    centerTexelY - clipmapResolution / 2,
                    0f,
                    0f);

                // A level is chosen by the position across the light only, so each level can have receivers at the full
                // shadow distance along the light. A longer reach away from the light draws casters that shadow nothing.
                lightSpaceCenter.z += settings.DepthReach - settings.DepthRange * 0.5f;

                // A cached level's depth values depend on the depth of its centre along the light.
                if (cached)
                {
                    lightSpaceCenter.z = _casterCache.HoldLightDepth(
                        camera,
                        level,
                        lightRotation,
                        lightSpaceCenter.z,
                        settings.DepthHold);
                }

                Vector3 center = lightLocalToWorld.MultiplyPoint3x4(lightSpaceCenter);
                Vector3 eye = center - lightDirection * settings.DepthRange * 0.5f;

                // Unity camera/view space looks down -Z, while Transform.forward is +Z.
                // Match Camera.worldToCameraMatrix so the orthographic projection's near/far
                // range and the receiver shadow transform use the same depth convention.
                Matrix4x4 view;
                Matrix4x4 projection;
                if (settings.DoublingLevels)
                {
                    // Stage C2 step 6c2 (U-C19 D): the view holds only the light rotation and the depth, and the centre
                    // goes into the projection. With a power-of-two near radius (Kubera: 8 m), the radius (near radius x
                    // 2^level) and the centre (whole pages, radius / 8 steps) are exact binary fractions, so a window move
                    // shifts every caster by a whole number of texels: the raster does not depend on the origin (float
                    // rounding of the eye before).
                    view =
                        Matrix4x4.Scale(new Vector3(1f, 1f, -1f)) *
                        Matrix4x4.Translate(new Vector3(0f, 0f, settings.DepthRange * 0.5f - lightSpaceCenter.z)) *
                        Matrix4x4.Rotate(Quaternion.Inverse(lightRotation));
                    projection = Matrix4x4.Ortho(
                        lightSpaceCenter.x - radius,
                        lightSpaceCenter.x + radius,
                        lightSpaceCenter.y - radius,
                        lightSpaceCenter.y + radius,
                        0.01f,
                        settings.DepthRange);
                }
                else
                {
                    view =
                        Matrix4x4.Scale(new Vector3(1f, 1f, -1f)) *
                        Matrix4x4.TRS(eye, lightRotation, Vector3.one).inverse;
                    projection = Matrix4x4.Ortho(
                        -radius,
                        radius,
                        -radius,
                        radius,
                        0.01f,
                        settings.DepthRange);
                }

                float casterReach = settings.ShadowDistance * CasterReachShadowDistanceScale;
                Matrix4x4 casterCulling = GetCasterCullingMatrix(
                    center,
                    radius,
                    lightRotation,
                    lightDirection,
                    settings.DepthRange,
                    casterReach);

                _viewMatrices[level] = view;
                _projectionMatrices[level] = projection;
                _worldToShadow[level] = GetAtlasShadowTransform(view, projection, level);
                _pageKeys[level] = new LoogaShadowPageTable.LevelKey
                {
                    TexelSize = worldTexelSize,
                    LightRotation = lightRotation,
                    LightDepth = lightSpaceCenter.z,
                    DepthRange = settings.DepthRange,
                    DepthRow = _worldToShadow[level].GetRow(2)
                };
                _clipmapCenters[level] = new Vector4(center.x, center.y, center.z, radius);
                _clipmapRadii[level] = new Vector4(
                    radius,
                    worldTexelSize,
                    1f / worldTexelSize,
                    reach);
                _clipmapRects[level] = Vector4.zero;
                _clipmapSplits[level] = CreateBoxSplit(
                    center,
                    radius,
                    radius,
                    lightRotation,
                    lightDirection,
                    settings.DepthRange,
                    casterReach,
                    Mathf.Min(settings.MaximumPenumbra, radius * 0.45f),
                    casterCulling,
                    _levelSplitViewCulling);

                if (cached)
                {
                    _pendingCachePlans[level] = new PendingCachePlan
                    {
                        Pending = true,
                        LightDepth = lightSpaceCenter.z,
                        Origin = new Vector2Int(
                            (int)centerTexelX - clipmapResolution / 2,
                            (int)centerTexelY - clipmapResolution / 2),
                        Center = center,
                        Radius = radius,
                        WorldTexelSize = worldTexelSize,
                        CasterReach = casterReach,
                        CasterCulling = casterCulling
                    };
                }
            }

            // Unity culls at most 6 splits per light: only the finest levels get an engine split (U-C21). Frames
            // without pages have at most 4 levels (the quality table).
            _engineSplitLevels = Mathf.Min(settings.ClipmapCount,
                pageTable != null ? _engineSplitLevelLimit : MaximumEngineSplitLevels);
            int stripBudget = Mathf.Min(MaximumStaticSplits, MaximumLightSplits - _engineSplitLevels);
            for (int level = settings.ClipmapCount - 1; level >= 0; level--)
            {
                PendingCachePlan plan = _pendingCachePlans[level];
                if (!plan.Pending)
                    continue;

                if (pageTable != null)
                {
                    PlanPagedLevel(camera, light, level, settings, lightRotation, plan.LightDepth, plan.Origin,
                        plan.WorldTexelSize);
                    continue;
                }

                PlanCachedLevel(
                    camera,
                    light,
                    level,
                    settings,
                    lightRotation,
                    lightDirection,
                    plan.LightDepth,
                    plan.Origin,
                    plan.WorldTexelSize,
                    stripBudget);
            }

            _buildsPageReference = pageTable != null && _pageMarkingEnabled &&
                _pageCheck == LoogaShadowPageCheck.PagesVersusClipmaps;
            if (pageTable != null)
                AllocatePagedLevels(camera, settings, lightRotation, lightDirection, stripBudget, pageTable);

            // In Edit mode the tracked static casters stay on the engine path, but the caster scene draws a copy of them into the
            // pages: the engine does not draw them again in each frame. In Play mode and players the scene takes them over.
            bool copiesStatics = _gpuPages && !_buildsPageReference && !Application.isPlaying &&
                LoogaShadowCasterTracking.IsActive && LoogaShadowCasterTracking.Scene == LoogaShadowCasters.Scene &&
                LoogaShadowCasterTracking.Source.CopiesEveryStaticCaster();
            // Splits left over after the exposed rects draw the engine casters that the caches owe, coarsest first.
            for (int level = settings.ClipmapCount - 1; level >= 0; level--)
            {
                LoogaShadowCasterCache.Level entry = _cachedLevels[level];
                if (entry == null)
                    continue;

                // With the GPU-owned page table, the engine casters of a level draw in each frame (its tile merges into
                // dynamic pages): the CPU does not know the pages that fill.
                if (level >= _engineSplitLevels || _gpuPages)
                {
                    // No engine caster draws into this level's cache, so its cache owes none.
                    LoogaShadowCasterCache.ClearDebt(entry);
                    _engineCached[level] = level >= _engineSplitLevels || copiesStatics;
                    continue;
                }

                while (_staticSplitCount < stripBudget && LoogaShadowCasterCache.TryTakeDebt(entry, out RectInt rect))
                    AddStaticSplit(level, rect, -1, CreateCacheRectSplit(level, rect, settings, lightRotation, lightDirection));
                _engineCached[level] = entry.PlannedDebtCount == 0;
            }

            // The caster views need the draw target of the frame.
            _scratchFrame = pageTable != null && UsesScratchTarget(settings);
            BuildCasterViews(camera, light, settings);
            PlanCasterScene(camera, light, settings, pageTable != null);
            // The page casters draw their dynamic casters into the pages when the frame has the marks for them.
            _casterViews.DynamicPageMarks = _writesDynamicPages && UsesPageMasks && _masksDynamicCasters && _dynamicCasterPages
                ? _dynamicPageMarks
                : null;
        }

        // Stage C2 step 5: a frame with all levels paged draws the levels in turn into one scratch tile
        // (ClipmapAtlasPass.RecordScratchFrame). A frame that reads level tiles of the atlas keeps the atlas: a level
        // without pages (the frame after a level jump), the paged transparent fallback, a debug view, GPU casters with
        // a post pass (occlusion against the atlas), and a platform that copies the atlas into a raw depth texture.
        private bool UsesScratchTarget(LoogaShadowResolvedSettings settings)
        {
            // Doubling levels draw only into the scratch target (U-C24 = A): CanUseDoublingLevels checked the platform
            // and the casters, and the fallback and debug views do not read level tiles then. Their levels are always
            // paged (a key change refills the pages in the same frame).
            if (!settings.DoublingLevels)
            {
                if (!_pagedScratchTarget || _pagedTransparentFallback || settings.DebugView != LoogaShadowDebugView.Off ||
                    !ClipmapAtlasPass.SupportsRawShadowDepthSampling())
                {
                    return false;
                }

                foreach (ILoogaShadowCaster caster in LoogaShadowCasters.Casters)
                {
                    if (caster.UsesShadowPostPass)
                        return false;
                }
            }

            for (int level = 0; level < settings.ClipmapCount; level++)
            {
                if (!_pagedLevels[level])
                    return false;
            }

            return true;
        }

        // Doubling levels need scratch frames (U-C24 = A): beyond 4 levels the atlas has no level tiles.
        private bool CanUseDoublingLevels()
        {
            if (!_pagedDoublingLevels || !_pagedScratchTarget || !ClipmapAtlasPass.SupportsRawShadowDepthSampling())
                return false;

            foreach (ILoogaShadowCaster caster in LoogaShadowCasters.Casters)
            {
                if (caster.UsesShadowPostPass)
                    return false;
            }

            return true;
        }

        private static readonly ProfilerMarker ScenePlanMarker = new("Looga Shadows Caster Scene Plan");

        // Gives the GPU caster scene its views: the exposed rects of the cached levels (the scene's casters stay in
        // the caches) and the levels without their cache (drawn each frame). In paged frames, Looga Instancing also
        // draws in these views, and each cached level gets a view for the Instancing casters that its pages do not
        // hold. Then plans the scene's draws.
        private void PlanCasterScene(Camera camera, Light light, LoogaShadowResolvedSettings settings, bool paged)
        {
            using ProfilerMarker.AutoScope scope = ScenePlanMarker.Auto();
            System.Array.Fill(_sceneExposedViews, -1);
            System.Array.Fill(_sceneLevelViews, -1);
            _instancingViewCount = 0;
            _instancingPlaneCount = 0;
            _instancingSplits = 0;
            _writesDynamicPages = false;
            ReleaseDeferredCulls();
            LoogaShadowCasterScene scene = LoogaShadowCasters.Scene;
            _activeScene = scene != null && scene.IsSupported ? scene : null;
            if (_activeScene == null)
                return;

            scene.PrepareFrame();
            scene.CullViewLimit = _sceneCullViewLimit;
            scene.BeginViews((uint)camera.cullingMask, GetShadowRenderingLayers(light));
            int tile = settings.TileResolution;
            int pageTexels = LoogaShadowPageStatistics.PageTexels;
            int windowPages = Mathf.Min(LoogaShadowCasterScene.MaskRows, (tile + pageTexels - 1) / pageTexels);
            bool instancing = paged && _pagedInstancingViews;
            if (instancing)
                _instancingRepair.Begin();
            // Page writes go after the copies of a scratch frame; a page check reference needs every caster in the tile.
            bool pageWrites = _scenePageWrites && _scratchFrame && !_buildsPageReference;
            for (int level = 0; level < settings.ClipmapCount; level++)
            {
                GetSceneLevelRows(level, settings, out Vector4 rowX, out Vector4 rowY, out float lodWindow);
                LoogaShadowCasterCache.Level entry = _cachedLevels[level];
                if (LevelUsesCache(level))
                {
                    for (int rect = 0; rect < entry.ExposedCount; rect++)
                    {
                        int slot = level * LoogaShadowCasterCache.MaximumExposedRects + rect;
                        if (_gpuPages)
                            _pageTable.GetGpuPages(camera).GetPlannedRows(level, _sceneRows);
                        else
                            SetRectRows(entry.Exposed[rect], windowPages);
                        _sceneExposedViews[slot] = AddSceneView(scene, _exposedSplits[slot], rowX, rowY,
                            windowPages, lodWindow, pageWrites && _pagedLevels[level]);
                        if (_singlePassPages && pageWrites && _pagedLevels[level] && _sceneExposedViews[slot] >= 0)
                            scene.SetViewMergedLevel(_sceneExposedViews[slot], level);
                        if (UsesPageMasks && _sceneExposedViews[slot] >= 0)
                        {
                            scene.SetViewMaskPages(_sceneExposedViews[slot], level,
                                _pageTable.GetGpuPages(camera).GetFirstPage(level));
                        }

                        // A fill view draws the static Instancing casters as the rect's static split does.
                        if (instancing)
                        {
                            AddInstancingView(_sceneExposedViews[slot], _exposedSplits[slot], level, true, pageWrites);
                            _instancingRepair.AddFill(_sceneExposedViews[slot], _exposedBounds[slot], level,
                                UsesPageMasks ? _pageTable.GetGpuPages(camera) : null);
                        }
                    }

                    continue;
                }

                SetRectRows(new RectInt(0, 0, tile, tile), windowPages);
                _sceneLevelViews[level] = AddSceneView(scene, _clipmapSplits[level], rowX, rowY, windowPages,
                    lodWindow);
                if (instancing)
                    AddInstancingView(_sceneLevelViews[level], _clipmapSplits[level], level, false, false);
            }

            _writesDynamicPages = instancing && pageWrites && _dynamicPageWrites;
            int describedCulls = instancing
                ? PlanInstancingLevelViews(scene, camera, light, settings, windowPages, _writesDynamicPages)
                : 0;
            // Another camera of this frame can share the scene's cull cameras: remove the older descriptions.
            for (int cull = describedCulls; cull < _instancingViewCulls; cull++)
                LoogaSoft.Instancing.InstanceShadowSplits.ClearViewCull(scene.GetCullCamera(cull));
            _instancingViewCulls = describedCulls;

            scene.PlanDraws();
        }

        // Stage C2 step 6b1 (U-C19): Looga Instancing sets bit v in the flags of a cull when a visible list of the cull's
        // view v was too small and dropped instances (the lists grow one readback later). A static caster dropped in a
        // fill view would stay out of the pages, so the pages refill when the flags of that frame arrive. With the
        // GPU-owned page table, only the pages that the view filled refill (LoogaShadowGpuPages.RequestRefill). Else the
        // fill rect's bounds are published as changed static casters. Those bounds refill the rect in every level: after
        // a reload, the cold lists overflowed when the camera started to move, and each repair refilled whole windows of
        // all levels (100-160 ms GPU frames in Kubera World, 2026-12-09). Each cull of the scene has its own flags (stage
        // C2 6b2). The readbacks complete in the order of their requests.
        internal sealed class InstancingViewRepair : System.IDisposable
        {
            private sealed class FrameViews
            {
                public readonly Bounds[] Bounds = new Bounds[LoogaShadowCasterScene.MaximumViews];
                // The level, the GPU-owned page table (or null) and its frame of each fill view.
                public readonly int[] Levels = new int[LoogaShadowCasterScene.MaximumViews];
                public readonly LoogaShadowGpuPages[] Tables =
                    new LoogaShadowGpuPages[LoogaShadowCasterScene.MaximumViews];
                public readonly int[] TableFrames = new int[LoogaShadowCasterScene.MaximumViews];
                public ulong Fills;
                public int Culls;
                public int ViewLimit;
                public int Pending;
            }

            private static readonly uint[] Clear = { 0u };
            private readonly System.Collections.Generic.List<GraphicsBuffer> _flags = new();
            // One entry for each requested readback: the frame and the cull.
            private readonly System.Collections.Generic.Queue<(FrameViews Frame, int Cull)> _pending = new();
            private readonly System.Collections.Generic.Stack<FrameViews> _free = new();
            private readonly System.Action<AsyncGPUReadbackRequest> _onRead;
            private FrameViews _current;

            public InstancingViewRepair()
            {
                _onRead = OnRead;
            }

            /// <summary>The fill rects that the repair redrew since the start.</summary>
            public long RepairedViews { get; private set; }

            // Starts the views of a planned frame. A frame that was planned but not recorded is reused.
            public void Begin()
            {
                _current ??= _free.Count > 0 ? _free.Pop() : new FrameViews();
                _current.Fills = 0;
                _current.Culls = 0;
                _current.ViewLimit = LoogaShadowCasterScene.ViewsPerCull;
            }

            // pages: the GPU-owned page table whose fill pages the view draws (its pages to fill), or null.
            public void AddFill(int view, Bounds bounds, int level, LoogaShadowGpuPages pages)
            {
                if (_current == null || view < 0 || view >= LoogaShadowCasterScene.MaximumViews)
                    return;

                _current.Bounds[view] = bounds;
                _current.Levels[view] = level;
                _current.Tables[view] = pages;
                _current.TableFrames[view] = pages != null ? pages.Frame : -1;
                _current.Fills |= 1ul << view;
            }

            // The culls of the frame and their view count (LoogaShadowCasterScene.CullViewLimit).
            public void SetCulls(int culls, int viewLimit)
            {
                if (_current == null)
                    return;

                _current.Culls = culls;
                _current.ViewLimit = Mathf.Max(1, viewLimit);
            }

            /// <summary>The flags of a cull (one uint), created on first use.</summary>
            public GraphicsBuffer GetFlags(int cull)
            {
                while (_flags.Count <= cull)
                {
                    var flags = new GraphicsBuffer(GraphicsBuffer.Target.Structured, 1, 4)
                    {
                        name = "Looga Shadows Instancing Dropped Views " + _flags.Count
                    };
                    flags.SetData(Clear);
                    _flags.Add(flags);
                }

                return _flags[cull];
            }

            // Reads the flags that the frame's Instancing culls set, then clears them for the next frame.
            public void RecordReadback(CommandBuffer cmd)
            {
                if (_current == null)
                    return;

                FrameViews frame = _current;
                _current = null;
                frame.Pending = Mathf.Min(frame.Culls, _flags.Count);
                if (frame.Pending == 0)
                {
                    _free.Push(frame);
                    return;
                }

                for (int cull = 0; cull < frame.Pending; cull++)
                {
                    _pending.Enqueue((frame, cull));
                    cmd.RequestAsyncReadback(_flags[cull], _onRead);
                    cmd.SetBufferData(_flags[cull], Clear);
                }
            }

            private void OnRead(AsyncGPUReadbackRequest request)
            {
                if (_pending.Count == 0)
                    return;

                (FrameViews frame, int cull) = _pending.Dequeue();
                if (!request.hasError)
                {
                    int first = cull * frame.ViewLimit;
                    ulong dropped = ((ulong)request.GetData<uint>()[0] << first) & frame.Fills;
                    for (int view = first; dropped >> view != 0 && view < LoogaShadowCasterScene.MaximumViews; view++)
                    {
                        if ((dropped >> view & 1ul) == 0)
                            continue;

                        LoogaShadowGpuPages pages = frame.Tables[view];
                        if (pages == null || !pages.RequestRefill(frame.Levels[view], frame.TableFrames[view]))
                        {
                            LoogaSoft.Instancing.InstanceShadowSplits.NotifyStaticCastersChanged(frame.Bounds[view]);
                        }

                        frame.Tables[view] = null;
                        RepairedViews++;
                    }
                }

                if (--frame.Pending <= 0)
                    _free.Push(frame);
            }

            public void Dispose()
            {
                foreach (GraphicsBuffer flags in _flags)
                    flags.Release();
                _flags.Clear();
                _pending.Clear();
                _current = null;
            }
        }

        /// <summary>The fill rects that the Instancing repair redrew (PagedInstancingViews, list overflow).</summary>
        public long InstancingRepairedViews => _instancingRepair.RepairedViews;

        // Level texels from the level's atlas coordinates (GetAtlasShadowTransform), for the scene's dirty pages.
        private void GetSceneLevelRows(int level, LoogaShadowResolvedSettings settings, out Vector4 rowX,
            out Vector4 rowY, out float lodWindow)
        {
            Matrix4x4 worldToShadow = _worldToShadow[level];
            var atlasOrigin = new Vector2((level & 1) * 0.5f, (level >> 1) * 0.5f);
            rowX = (worldToShadow.GetRow(0) - new Vector4(0f, 0f, 0f, atlasOrigin.x)) * settings.AtlasResolution;
            rowY = (worldToShadow.GetRow(1) - new Vector4(0f, 0f, 0f, atlasOrigin.y)) * settings.AtlasResolution;
            lodWindow = settings.TileResolution * _clipmapRadii[level].y;
        }

        // The casters draw only above the pages that the GPU fills. The page check reference needs all casters.
        private bool UsesPageMasks => _gpuPages && !_buildsPageReference;

        // True when the level unwraps its cache or has pages: its static casters stay between frames.
        private bool LevelUsesCache(int level)
        {
            return _cachedLevels[level] != null && _levelModes[level] != LoogaCachedLevelMode.Uncached;
        }

        // True when the level's cache (or its pages) also holds its static engine casters (no owed rects).
        private bool LevelUsesEngineCache(int level)
        {
            return LevelUsesCache(level) && _engineCached[level];
        }

        // Stage C2 step 6b1: each cached level gets a view without scene casters (its pages hold them) for the
        // Instancing casters that its level split draws: animated casters, and static casters while the level owes
        // them. These views come after all other views, so a level whose view does not fit keeps its engine split.
        // Then Instancing gets the views, and the engine splits that the views replace.
        private int PlanInstancingLevelViews(LoogaShadowCasterScene scene, Camera camera, Light light,
            LoogaShadowResolvedSettings settings, int windowPages, bool pageWrites)
        {
            System.Array.Clear(_sceneRows, 0, _sceneRows.Length);
            // With the GPU-owned page table, the page masks of the frame come from the GPU, so the culls run after the
            // allocation.
            bool masks = pageWrites || UsesPageMasks;
            GraphicsBuffer pages = UsesPageMasks ? _pageTable.GetGpuPages(camera).Masks : null;
            if (pageWrites && !_gpuPages)
            {
                UploadResidentPages(camera);
                pages = _residentPages;
            }

            for (int level = 0; level < settings.ClipmapCount; level++)
            {
                if (!LevelUsesCache(level))
                    continue;

                GetSceneLevelRows(level, settings, out Vector4 rowX, out Vector4 rowY, out float lodWindow);
                _sceneLevelViews[level] = AddSceneView(scene, _clipmapSplits[level], rowX, rowY, windowPages, lodWindow);
                AddInstancingView(_sceneLevelViews[level], _clipmapSplits[level], level, false, pageWrites);
            }

            // The engine splits: the levels with an engine split first, then the static splits
            // (CullClipmapShadowCasters). An owed rect's split has no scene view and stays on the engine path.
            for (int level = 0; level < _engineSplitLevels; level++)
            {
                if (_sceneLevelViews[level] >= 0)
                    _instancingSplits |= 1 << level;
            }

            for (int split = 0; split < _staticSplitCount; split++)
            {
                int exposed = _staticSplitExposed[split];
                int level = _staticSplitLevels[split];
                if (exposed >= 0 && _sceneExposedViews[level * LoogaShadowCasterCache.MaximumExposedRects + exposed] >= 0)
                    _instancingSplits |= 1 << (_engineSplitLevels + split);
            }

            // One view cull for each cull of the scene, with the views of that cull (their own batch layers).
            int limit = scene.CullViewLimit;
            int culls = (_instancingViewCount + limit - 1) / limit;
            _instancingRepair.SetCulls(culls, limit);
            for (int cull = 0; cull < culls; cull++)
            {
                int first = cull * limit;
                LoogaSoft.Instancing.InstanceShadowSplits.SetViewCull(
                    scene.GetCullCamera(cull),
                    light,
                    scene.CullLayer,
                    (uint)camera.cullingMask,
                    GetShadowRenderingLayers(light),
                    new System.ReadOnlySpan<Plane>(_instancingPlanes, 0, _instancingPlaneCount),
                    new System.ReadOnlySpan<LoogaSoft.Instancing.InstanceShadowView>(_instancingViews, first,
                        Mathf.Min(limit, _instancingViewCount - first)),
                    _instancingRepair.GetFlags(cull),
                    masks ? GetDynamicPageMarks() : null,
                    masks ? GetPageMarkViews(cull, first, limit, settings) : null,
                    pages,
                    _gpuPages ? _deferredCulls : null,
                    _singlePassPages,
                    UsesPageMasks ? _pageTable.GetGpuPages(camera).PageRects : null);
            }

            return culls;
        }

        // The resident pages of this frame's windows, for the Instancing culls of the level views.
        private GraphicsBuffer _residentPages;
        private readonly uint[] _residentPageWords = new uint[LoogaShadowPageStatistics.MinimumMarksOffset];

        private void UploadResidentPages(Camera camera)
        {
            _residentPages ??= new GraphicsBuffer(GraphicsBuffer.Target.Structured, _residentPageWords.Length, 4)
            {
                name = "Looga Shadows Resident Pages"
            };
            _pageTable.GetResidentPages(camera, _residentPageWords);
            _residentPages.SetData(_residentPageWords);
        }

        private static readonly uint[] NoDynamicPageMarks = new uint[LoogaShadowPageStatistics.MinimumMarksOffset];

        private GraphicsBuffer GetDynamicPageMarks()
        {
            if (_dynamicPageMarks == null)
            {
                _dynamicPageMarks = new GraphicsBuffer(GraphicsBuffer.Target.Structured, NoDynamicPageMarks.Length, 4)
                {
                    name = "Looga Shadows Dynamic Page Marks"
                };
                _dynamicPageMarks.SetData(NoDynamicPageMarks);
            }

            return _dynamicPageMarks;
        }

        // The views of one cull that mark the pages of their visible casters: the level views with page writes. With the
        // GPU-owned page table, also the fill views.
        private GraphicsBuffer GetPageMarkViews(int cull, int firstView, int viewCount, LoogaShadowResolvedSettings settings)
        {
            while (_pageMarkViews.Count <= cull)
            {
                _pageMarkViews.Add(new GraphicsBuffer(GraphicsBuffer.Target.Structured, _pageMarkViewData.Length, 16)
                {
                    name = "Looga Shadows Page Mark Views " + _pageMarkViews.Count
                });
            }

            System.Array.Clear(_pageMarkViewData, 0, _pageMarkViewData.Length);
            for (int level = 0; level < settings.ClipmapCount; level++)
            {
                int view = _sceneLevelViews[level] - firstView;
                if (view < 0 || view >= viewCount || !_pagedLevels[level])
                    continue;

                GetSceneLevelRows(level, settings, out Vector4 rowX, out Vector4 rowY, out _);
                _pageMarkViewData[view * 3] = rowX;
                _pageMarkViewData[view * 3 + 1] = rowY;
                _pageMarkViewData[view * 3 + 2] = new Vector4(_pageOrigins[level].x, _pageOrigins[level].y,
                    settings.TileResolution, level + 1f);
            }

            // The fill views take the pages that the GPU fills.
            for (int level = 0; level < settings.ClipmapCount && UsesPageMasks; level++)
            {
                int view = _sceneExposedViews[level * LoogaShadowCasterCache.MaximumExposedRects] - firstView;
                if (view < 0 || view >= viewCount || !_pagedLevels[level])
                    continue;

                GetSceneLevelRows(level, settings, out Vector4 rowX, out Vector4 rowY, out _);
                _pageMarkViewData[view * 3] = rowX;
                _pageMarkViewData[view * 3 + 1] = rowY;
                _pageMarkViewData[view * 3 + 2] = new Vector4(_pageOrigins[level].x, _pageOrigins[level].y,
                    settings.TileResolution, -(level + 1f));
            }

            _pageMarkViews[cull].SetData(_pageMarkViewData);
            return _pageMarkViews[cull];
        }

        // The Instancing view of a scene view, with the split rules of the engine split that it replaces: a fill view
        // as the rect's static split (CullClipmapShadowCasters), a level view as the level's split.
        // pageWrites: the casters with a LoogaShadowPages pass draw as page writes (a paged level).
        private void AddInstancingView(int sceneView, in ShadowSplitData split, int level, bool fill, bool pageWrites)
        {
            if (sceneView < 0)
                return;

            int planeCount = Mathf.Min(split.cullingPlaneCount, LoogaShadowCasterScene.PlanesPerView);
            for (int plane = 0; plane < planeCount; plane++)
            {
                _instancingPlanes[_instancingPlaneCount + plane] = split.GetCullingPlane(plane);
            }

            // Each fill view draws its rect's static Instancing casters, so Instancing never owes a rect (the strip
            // budget limits only the engine casters). A cached level's view therefore draws only the casters that the
            // cache does not hold, also while the level owes engine casters.
            bool usesCache = LevelUsesCache(level);
            var flags = LoogaSoft.Instancing.InstanceShadowViewFlags.None;
            if (fill)
                flags |= LoogaSoft.Instancing.InstanceShadowViewFlags.Persistent;
            if (!fill && usesCache)
                flags |= LoogaSoft.Instancing.InstanceShadowViewFlags.DynamicOnly;
            if (usesCache && _windCached[level])
                flags |= LoogaSoft.Instancing.InstanceShadowViewFlags.WindCached;
            if (pageWrites && _pagedLevels[level])
                flags |= LoogaSoft.Instancing.InstanceShadowViewFlags.PageWrites;

            // The views are in slot order, so view v of the cull is scene view v.
            _instancingViews[sceneView] = new LoogaSoft.Instancing.InstanceShadowView
            {
                PlaneOffset = _instancingPlaneCount,
                PlaneCount = planeCount,
                Level = level,
                TexelSize = _clipmapRadii[level].y,
                WindSafeDistance = usesCache ? _windSafeDistances[level] : 0f,
                Flags = flags,
                BatchLayer = _activeScene.GetBatchLayer(sceneView, false),
                TwoSidedBatchLayer = _activeScene.GetBatchLayer(sceneView, true)
            };
            _instancingPlaneCount += planeCount;
            _instancingViewCount = Mathf.Max(_instancingViewCount, sceneView + 1);
        }

        // The rendering layers that the engine shadow pass tests (ShadowDrawingSettings.useRenderingLayerMaskTest).
        // URP copies the light's shadow layers into Light.renderingLayerMask.
        private static uint GetShadowRenderingLayers(Light light)
        {
            UniversalRenderPipelineAsset asset = UniversalRenderPipeline.asset;
            return asset != null && asset.useRenderingLayers ? (uint)light.renderingLayerMask : uint.MaxValue;
        }

        // Marks the pages of a rect of level texels as dirty in the scene view rows.
        private void SetRectRows(RectInt rect, int windowPages)
        {
            System.Array.Clear(_sceneRows, 0, _sceneRows.Length);
            int pageTexels = LoogaShadowPageStatistics.PageTexels;
            int firstX = Mathf.Clamp(rect.xMin / pageTexels, 0, windowPages - 1);
            int lastX = Mathf.Clamp((rect.xMax - 1) / pageTexels, 0, windowPages - 1);
            int firstY = Mathf.Clamp(rect.yMin / pageTexels, 0, windowPages - 1);
            int lastY = Mathf.Clamp((rect.yMax - 1) / pageTexels, 0, windowPages - 1);
            ulong bits = LoogaShadowPageRows.Range(firstX, lastX - firstX + 1);
            for (int row = firstY; row <= lastY; row++)
            {
                _sceneRows[row] = bits;
            }
        }

        private int AddSceneView(LoogaShadowCasterScene scene, in ShadowSplitData split, Vector4 rowX, Vector4 rowY,
            int windowPages, float lodWindow, bool pageWrites = false)
        {
            int planeCount = Mathf.Min(split.cullingPlaneCount, _scenePlanes.Length);
            for (int plane = 0; plane < planeCount; plane++)
            {
                _scenePlanes[plane] = split.GetCullingPlane(plane);
            }

            return scene.AddView(new System.ReadOnlySpan<Plane>(_scenePlanes, 0, planeCount), rowX, rowY,
                Vector2Int.zero, windowPages, lodWindow, _sceneRows, pageWrites);
        }

        // The views of the registered GPU-driven casters: each exposed rect of a cached level, and each level. The exposed
        // rects of all levels come first: they hold the static casters, and doubling levels (10) with a fill rect each
        // and a level view each would pass the view limit (16).
        private void BuildCasterViews(Camera camera, Light light, LoogaShadowResolvedSettings settings)
        {
            _casterViews.Reset(camera, light, settings.AtlasResolution, new Vector2(1f, CasterSlopeBias),
                _scratchFrame && !_buildsPageReference, ActiveWindDistance);
            System.Array.Fill(_exposedViews, -1);
            System.Array.Fill(_levelViews, -1);
            if (LoogaShadowCasters.Casters.Count == 0)
                return;

            for (int pass = 0; pass < 2; pass++)
            {
                for (int level = 0; level < settings.ClipmapCount; level++)
                {
                    LoogaShadowCasterCache.Level entry = _cachedLevels[level];
                    float texelSize = _clipmapRadii[level].y;
                    Vector4 casterBias = ClipmapAtlasPass.GetCasterShadowBias(texelSize, settings);
                    // The packed atlas has the levels in a 2 x 2 grid (GetAtlasShadowTransform). A scratch frame draws
                    // each level into the scratch target, which has the first tile's coordinates.
                    Vector4 atlasRect = new((level & 1) * 0.5f, (level >> 1) * 0.5f, 0f, 0f);
                    Matrix4x4 worldToTarget = _worldToShadow[level];
                    if (_scratchFrame)
                    {
                        worldToTarget = Matrix4x4.Translate(new Vector3(-atlasRect.x, -atlasRect.y, 0f)) * worldToTarget;
                        atlasRect = Vector4.zero;
                    }

                    atlasRect.z = atlasRect.x + 0.5f;
                    atlasRect.w = atlasRect.y + 0.5f;
                    bool coarse = level >= settings.ClipmapCount - LoogaShadowGpuPages.AlwaysResidentLevels;
                    if (pass == 0)
                    {
                        for (int rect = 0; entry != null && rect < entry.ExposedCount; rect++)
                        {
                            int slot = level * LoogaShadowCasterCache.MaximumExposedRects + rect;
                            _exposedViews[slot] = _casterViews.Add(level, true, true, false, _windCached[level],
                                coarse, texelSize, _exposedSplits[slot], worldToTarget, atlasRect, casterBias);
                            SetCasterPageMask(camera, settings, level, _exposedViews[slot], true);
                        }

                        continue;
                    }

                    // A level that uses its cache takes its static casters from the cache.
                    _levelViews[level] = _casterViews.Add(level, false, entry == null, true,
                        entry == null || _windCached[level], coarse, texelSize, _clipmapSplits[level], worldToTarget,
                        atlasRect, casterBias);
                    if (_masksDynamicCasters)
                        SetCasterPageMask(camera, settings, level, _levelViews[level], false);
                }
            }
        }

        // The level views of GPU-driven casters draw only above the pages that a receiver reads. Internal for comparisons.
        internal static bool _masksDynamicCasters = true;

        // The page casters draw their dynamic casters into the pages, not into the scratch target. Internal for comparisons.
        internal static bool _dynamicCasterPages = true;

        // With the GPU-owned page table, a fill view of a paged level gets the level's pages to fill, so a GPU-driven caster
        // draws only the casters above them (as the scene casters, SetViewMaskPages). A level view gets the pages that a receiver
        // reads: no other page takes its dynamic casters.
        private void SetCasterPageMask(Camera camera, LoogaShadowResolvedSettings settings, int level, int view, bool fill)
        {
            if (view < 0 || !UsesPageMasks || !_pagedLevels[level])
                return;

            LoogaShadowGpuPages gpuPages = _pageTable.GetGpuPages(camera);
            int pageTexels = LoogaShadowPageStatistics.PageTexels;
            int windowPages = Mathf.Min(LoogaShadowCasterScene.MaskRows,
                (settings.TileResolution + pageTexels - 1) / pageTexels);
            GetSceneLevelRows(level, settings, out Vector4 rowX, out Vector4 rowY, out _);
            _casterViews.SetPageMask(view, gpuPages.Masks, gpuPages.PageRects, gpuPages.Occluders, gpuPages.PageBounds,
                new LoogaShadowPageMask(level,
                (fill ? LoogaShadowGpuPages.FillMaskWord : 0) + level * LoogaShadowPageStatistics.LevelWords,
                gpuPages.GetFirstPage(level), windowPages, rowX, rowY, _worldToShadow[level].GetRow(2), gpuPages, !fill));
        }

        // The culling volume of a level: its shadow box, extended toward the light by the caster reach.
        // The atlas projection keeps the configured depth range; only the culling reaches further.
        private static Matrix4x4 GetCasterCullingMatrix(
            Vector3 center,
            float radius,
            Quaternion lightRotation,
            Vector3 lightDirection,
            float depthRange,
            float casterReach)
        {
            float behind = depthRange * 0.5f;
            float front = Mathf.Max(casterReach, behind);
            Vector3 eye = center - lightDirection * front;
            Matrix4x4 view =
                Matrix4x4.Scale(new Vector3(1f, 1f, -1f)) *
                Matrix4x4.TRS(eye, lightRotation, Vector3.one).inverse;
            Matrix4x4 projection = Matrix4x4.Ortho(-radius, radius, -radius, radius, 0.01f, front + behind);
            return projection * view;
        }

        // Decides how a cached level is drawn this frame. Each rect of the level that its cache must redraw gets a
        // static-caster split while the light's split budget has room. The cache owes the engine casters of the
        // other rects. GPU-driven casters draw every rect.
        private void PlanCachedLevel(
            Camera camera,
            Light light,
            int level,
            LoogaShadowResolvedSettings settings,
            Quaternion lightRotation,
            Vector3 lightDirection,
            float lightDepth,
            Vector2Int origin,
            float worldTexelSize,
            int stripBudget)
        {
            int resolution = settings.TileResolution;
            Vector4 casterBias = ClipmapAtlasPass.GetCasterShadowBias(worldTexelSize, settings);
            LoogaShadowCasterCache.Key key = CreateCacheKey(camera, light, level, settings, lightRotation, lightDepth,
                casterBias);
            // The normal offset moves drawn casters out of their bounds.
            _levelModes[level] = _casterCache.Plan(
                camera,
                level,
                key,
                lightRotation,
                lightDepth,
                origin,
                resolution,
                worldTexelSize,
                Mathf.Abs(casterBias.y) + worldTexelSize,
                _windSafeDistances[level]);
            if (_levelModes[level] == LoogaCachedLevelMode.Uncached)
                return;

            LoogaShadowCasterCache.Level entry = _casterCache.GetLevel(camera, level);
            _cachedLevels[level] = entry;
            AddExposedSplits(level, entry, settings, lightRotation, lightDirection, stripBudget);
        }

        private LoogaShadowCasterCache.Key CreateCacheKey(Camera camera, Light light, int level,
            LoogaShadowResolvedSettings settings, Quaternion lightRotation, float lightDepth, Vector4 casterBias)
        {
            return new LoogaShadowCasterCache.Key(
                light.GetEntityId(),
                lightRotation,
                _pendingCachePlans[level].Radius,
                settings.TileResolution,
                settings.DepthRange,
                lightDepth,
                casterBias,
                LoogaSoft.Instancing.InstanceShadowSplits.GetWindCacheClass(_windSafeDistances[level],
                    ActiveWindDistance),
                (uint)camera.cullingMask,
                GetShadowRenderingLayers(light));
        }

        // A paged level (receiver-driven pages): the cache checks its key and its changed casters; the page table
        // then names the rects to draw (AllocatePagedLevels).
        private void PlanPagedLevel(Camera camera, Light light, int level, LoogaShadowResolvedSettings settings,
            Quaternion lightRotation, float lightDepth, Vector2Int origin, float worldTexelSize)
        {
            Vector4 casterBias = ClipmapAtlasPass.GetCasterShadowBias(worldTexelSize, settings);
            LoogaShadowCasterCache.Key key = CreateCacheKey(camera, light, level, settings, lightRotation, lightDepth,
                casterBias);
            _levelModes[level] = _casterCache.PlanPaged(
                camera,
                level,
                key,
                lightRotation,
                lightDepth,
                origin,
                settings.TileResolution,
                worldTexelSize,
                Mathf.Abs(casterBias.y) + worldTexelSize,
                _windSafeDistances[level],
                settings.DoublingLevels,
                out _pagedRefillAll[level],
                out _pagedChanged[level]);
            if (_levelModes[level] != LoogaCachedLevelMode.Uncached)
                _cachedLevels[level] = _casterCache.GetLevel(camera, level);
        }

        // One cull takes ViewsPerCull views: the level views (one for each level) and the fill views. When they do not fit, the
        // coarsest level that can wait reads a coarser level for this frame.
        private void DeferFillViews(Camera camera, LoogaShadowResolvedSettings settings, LoogaShadowPageTable pageTable,
            int fills)
        {
            LastDeferredLevels = 0;
            if (!_defersFillViews || !_pagedInstancingViews || _buildsPageReference)
                return;

            int limit = LoogaShadowCasterScene.ViewsPerCull - settings.ClipmapCount;
            for (int level = settings.ClipmapCount - 1; level >= 0 && fills > limit; level--)
            {
                if (!_pagedLevels[level] || _plannedRects[level].width <= 0 || !pageTable.TryDeferGpuLevel(camera, level))
                    continue;

                _plannedRects[level] = default;
                LastDeferredLevels |= 1 << level;
                fills--;
            }
        }

        // Receiver-driven pages (stage C1 step 3): the page table allocates the pages that the resolve can read (from
        // the late marks), then each paged level draws the rects of its pages that need static casters, coarsest
        // level first for the engine splits.
        private void AllocatePagedLevels(Camera camera, LoogaShadowResolvedSettings settings,
            Quaternion lightRotation, Vector3 lightDirection, int stripBudget, LoogaShadowPageTable pageTable)
        {
            for (int level = 0; level < MaximumClipmapCount; level++)
            {
                _pagedLevels[level] = level < settings.ClipmapCount && _cachedLevels[level] != null &&
                    _levelModes[level] != LoogaCachedLevelMode.Uncached;
                // The resolve's hole check (PageCheck Holes) tests only paged levels.
                _pageOrigins[level].z = _pagedLevels[level] ? 1f : 0f;
            }

            float budget = GetPagePoolBudget(camera, settings);
            if (_gpuPages)
            {
                pageTable.BeginGpuFrame(camera, settings.ClipmapCount, settings.TileResolution, _pageOrigins, _pageKeys,
                    _pagedLevels, LoogaShadowPageTable.GetBudgetPages(budget), _cameraPages, settings.MaximumPenumbra,
                    settings.KernelRadiusScale);
                int fills = 0;
                for (int level = settings.ClipmapCount - 1; level >= 0; level--)
                {
                    if (!_pagedLevels[level])
                        continue;

                    // The changed casters' rects stay apart, so scattered changes refill only the pages under them.
                    LoogaShadowCasterCache.Level changedLevel = _cachedLevels[level];
                    System.ReadOnlySpan<RectInt> changedRects = changedLevel != null && changedLevel.ChangedCount > 0
                        ? new System.ReadOnlySpan<RectInt>(changedLevel.Changed, 0, changedLevel.ChangedCount)
                        : default;
                    _plannedRects[level] = pageTable.PlanGpuLevel(camera, level, _pagedRefillAll[level], _pagedChanged[level],
                        changedRects, _buildsPageReference);
                    fills += _plannedRects[level].width > 0 ? 1 : 0;
                }

                DeferFillViews(camera, settings, pageTable, fills);
                for (int level = settings.ClipmapCount - 1; level >= 0; level--)
                {
                    if (!_pagedLevels[level])
                        continue;

                    // One fill view per level: the GPU masks the pages inside it.
                    RectInt planned = _plannedRects[level];
                    int count = planned.width > 0 ? 1 : 0;
                    _fillRects[0] = planned;
                    _pageCopyRectCounts[level] = 0;
                    LoogaShadowCasterCache.SetExposed(_cachedLevels[level], _fillRects, count);
                    AddExposedSplits(level, _cachedLevels[level], settings, lightRotation, lightDirection, stripBudget);
                }

                return;
            }

            LoogaShadowPageStatistics marks = null;
            int marksAge = 0;
            GetPageMarking()?.TryGetAllocationMarks(camera, out marks, out marksAge);
            pageTable.Allocate(camera, settings.ClipmapCount, settings.TileResolution, _pageOrigins, _pageKeys,
                _pagedLevels, marks, marksAge, LoogaShadowPageTable.GetBudgetPages(budget), _cameraPages);
            for (int level = settings.ClipmapCount - 1; level >= 0; level--)
            {
                if (!_pagedLevels[level])
                    continue;

                LoogaShadowCasterCache.Level entry = _cachedLevels[level];
                int count = pageTable.GetFillRects(camera, level, _pagedRefillAll[level], _pagedChanged[level],
                    _fillRects);
                _pageCopyRectCounts[level] = count;
                System.Array.Copy(_fillRects, 0, _pageCopyRects, level * LoogaShadowCasterCache.MaximumExposedRects,
                    count);
                // The page check draws every allocated page into the cache (the reference); the pages still copy
                // only the normal fill rects, so stale page content shows as a difference.
                if (_buildsPageReference)
                    count = pageTable.GetFillRects(camera, level, true, default, _fillRects);

                LoogaShadowCasterCache.SetExposed(entry, _fillRects, count);
                AddExposedSplits(level, entry, settings, lightRotation, lightDirection, stripBudget);
            }
        }

        // The culling split of each exposed rect of a cached level; a rect without a static split this frame stays
        // owed by the cache.
        private void AddExposedSplits(int level, LoogaShadowCasterCache.Level entry,
            LoogaShadowResolvedSettings settings, Quaternion lightRotation, Vector3 lightDirection, int stripBudget)
        {
            for (int index = 0; index < entry.ExposedCount; index++)
            {
                RectInt rect = entry.Exposed[index];
                ShadowSplitData split = CreateCacheRectSplit(level, rect, settings, lightRotation, lightDirection);
                _exposedSplits[level * LoogaShadowCasterCache.MaximumExposedRects + index] = split;
                _exposedBounds[level * LoogaShadowCasterCache.MaximumExposedRects + index] =
                    GetCacheRectBounds(level, rect, lightRotation);
                // A level without an engine split draws only scene and Instancing casters (fill views).
                if (level >= _engineSplitLevels || _gpuPages)
                    continue;

                if (_staticSplitCount < stripBudget)
                    AddStaticSplit(level, rect, index, split);
                else
                    LoogaShadowCasterCache.AddDebt(entry, rect);
            }
        }

        private void AddStaticSplit(int level, RectInt rect, int exposed, ShadowSplitData split)
        {
            _staticSplits[_staticSplitCount] = split;
            _staticSplitLevels[_staticSplitCount] = level;
            _staticSplitRects[_staticSplitCount] = rect;
            _staticSplitExposed[_staticSplitCount] = exposed;
            _staticSplitCount++;
        }

        // The world bounds of a rect of a cached level (level texels) at the level's centre depth. A region with these
        // bounds redraws the rect (LoogaShadowCasterCache.TryGetChangedRect projects them along the light).
        private Bounds GetCacheRectBounds(int level, RectInt rect, Quaternion lightRotation)
        {
            PendingCachePlan plan = _pendingCachePlans[level];
            Vector3 right = lightRotation * Vector3.right;
            Vector3 up = lightRotation * Vector3.up;
            Vector3 low = plan.Center + right * (rect.xMin * plan.WorldTexelSize - plan.Radius) +
                up * (rect.yMin * plan.WorldTexelSize - plan.Radius);
            Vector3 width = right * (rect.width * plan.WorldTexelSize);
            Vector3 height = up * (rect.height * plan.WorldTexelSize);
            var bounds = new Bounds(low, Vector3.zero);
            bounds.Encapsulate(low + width);
            bounds.Encapsulate(low + height);
            bounds.Encapsulate(low + width + height);
            return bounds;
        }

        // The culling volume of a rect of a cached level, in level texels. Cached casters must not depend on the view,
        // which changes while they stay cached.
        private ShadowSplitData CreateCacheRectSplit(
            int level,
            RectInt rect,
            LoogaShadowResolvedSettings settings,
            Quaternion lightRotation,
            Vector3 lightDirection)
        {
            PendingCachePlan plan = _pendingCachePlans[level];
            Vector3 right = lightRotation * Vector3.right;
            Vector3 up = lightRotation * Vector3.up;
            Vector3 rectCenter = plan.Center +
                right * ((rect.xMin + rect.xMax) * 0.5f * plan.WorldTexelSize - plan.Radius) +
                up * ((rect.yMin + rect.yMax) * 0.5f * plan.WorldTexelSize - plan.Radius);
            return CreateBoxSplit(
                rectCenter,
                rect.width * 0.5f * plan.WorldTexelSize,
                rect.height * 0.5f * plan.WorldTexelSize,
                lightRotation,
                lightDirection,
                settings.DepthRange,
                plan.CasterReach,
                0f,
                plan.CasterCulling,
                false);
        }

        // One shadow-caster culling split per clipmap level, so the engine and every
        // BatchRendererGroup cull casters against the levels that draw them. Cached levels add
        // splits for the parts of the level their caches redraw, without the view bounds.
        private ShadowSplitData CreateBoxSplit(
            Vector3 center,
            float halfWidth,
            float halfHeight,
            Quaternion lightRotation,
            Vector3 lightDirection,
            float depthRange,
            float casterReach,
            float blockerSearchWorld,
            Matrix4x4 viewProjection,
            bool cullByView)
        {
            Vector3 right = lightRotation * Vector3.right;
            Vector3 up = lightRotation * Vector3.up;
            Vector3 far = center + lightDirection * depthRange * 0.5f;
            int planeCount = 0;

            // The box in light space. The side toward the light stays open: casters
            // beyond the near plane are clamped onto it and still shadow the level.
            _splitPlanes[planeCount++] = new Plane(right, center - right * halfWidth);
            _splitPlanes[planeCount++] = new Plane(-right, center + right * halfWidth);
            _splitPlanes[planeCount++] = new Plane(up, center - up * halfHeight);
            _splitPlanes[planeCount++] = new Plane(-up, center + up * halfHeight);
            _splitPlanes[planeCount++] = new Plane(-lightDirection, far);

            // A caster matters only if its shadow reaches a visible receiver, that is, if moving
            // along the light from it enters the view frustum. Each frustum plane that the light
            // does not cross inward therefore bounds the casters too. The planes widen by the
            // blocker search radius, because penumbrae of visible receivers sample that far.
            for (int index = 0; cullByView && index < _cameraFrustumPlanes.Length; index++)
            {
                Plane plane = _cameraFrustumPlanes[index];
                if (Vector3.Dot(plane.normal, lightDirection) > 0f)
                    continue;

                if (planeCount >= _splitPlanes.Length)
                    break;

                _splitPlanes[planeCount++] =
                    new Plane(plane.normal, plane.distance + blockerSearchWorld);
            }

            ShadowSplitData split = default;
            split.cullingPlaneCount = planeCount;
            for (int index = 0; index < planeCount; index++)
                split.SetCullingPlane(index, _splitPlanes[index]);

            // Encloses the whole box, depth included, and the caster reach toward the light. Cascade blend
            // culling stays off: a caster inside a finer level can still shadow receivers that only this
            // level covers.
            float behind = depthRange * 0.5f;
            float front = Mathf.Max(casterReach, behind);
            float halfDepth = (front + behind) * 0.5f;
            Vector3 sphereCenter = center - lightDirection * (front - behind) * 0.5f;
            float sphereRadius = Mathf.Sqrt(halfWidth * halfWidth + halfHeight * halfHeight + halfDepth * halfDepth);
            split.cullingSphere = new Vector4(sphereCenter.x, sphereCenter.y, sphereCenter.z, sphereRadius);
            split.shadowCascadeBlendCullingFactor = 0f;
            split.cullingMatrix = viewProjection;
            return split;
        }

        // Sizes the finest level for the nearest visible receiver. Its texels must resolve that
        // receiver's screen pixels; a smaller level is wasted on space the camera cannot see, and
        // a level too small to reach the receivers pushes them onto a much coarser one. Near
        // Clipmap Radius is the floor, and the result snaps to half-octave steps so that texel
        // sizes stay fixed while the camera moves. The fit start distance is where the frustum
        // slices begin: the space between the camera and the first surface holds no receivers
        // and would waste the fine levels.
        // The receiver-fitted centre of a level (quality table levels): the longest slice of the view frustum that fits
        // the level's usable square, the way cascades are fitted, so the texels land where the camera looks. The depth
        // box is centred on the camera, not on the view slice, so turning the camera does not move receivers in or
        // out of the box. The previous level stays inside this level's usable square, so its handoff band always
        // blends into valid texels here. The centre is on a whole texel, so texels stay fixed under sub-texel motion.
        private void FitReceiverLevel(Camera camera, Matrix4x4 lightWorldToLocal, float nearDistance, float farDistance,
            float usableHalfExtent, float cameraLightDepth, int level, Vector2 previousCenter, float previousRadius,
            float worldTexelSize, out Vector3 lightSpaceCenter, out float centerTexelX, out float centerTexelY)
        {
            FitFrustumSlice(
                camera,
                lightWorldToLocal,
                nearDistance,
                farDistance,
                usableHalfExtent,
                out Vector3 sliceMin,
                out Vector3 sliceMax);
            lightSpaceCenter = (sliceMin + sliceMax) * 0.5f;
            lightSpaceCenter.z = cameraLightDepth;
            if (level > 0)
            {
                float slack = Mathf.Max(usableHalfExtent - previousRadius - worldTexelSize, 0f);
                lightSpaceCenter.x = previousCenter.x +
                    Mathf.Clamp(lightSpaceCenter.x - previousCenter.x, -slack, slack);
                lightSpaceCenter.y = previousCenter.y +
                    Mathf.Clamp(lightSpaceCenter.y - previousCenter.y, -slack, slack);
            }

            centerTexelX = Mathf.Floor(lightSpaceCenter.x / worldTexelSize);
            centerTexelY = Mathf.Floor(lightSpaceCenter.y / worldTexelSize);
            lightSpaceCenter.x = centerTexelX * worldTexelSize;
            lightSpaceCenter.y = centerTexelY * worldTexelSize;
        }

        private float GetBaseClipmapRadius(
            Camera camera,
            LoogaShadowResolvedSettings settings,
            out float fitStartDistance)
        {
            fitStartDistance = Mathf.Max(camera.nearClipPlane, 0.0001f);
            if (_receiverBounds == null)
                return settings.NearClipmapRadius;

            float pixelHeight = Mathf.Max(camera.pixelHeight, 1);
            float radiusPerFootprint =
                ShadowTexelsPerScreenPixel * settings.TileResolution * 0.5f;
            float maximumStep = Mathf.Floor(2f * Mathf.Log(
                Mathf.Max(settings.ShadowDistance / settings.NearClipmapRadius, 1f),
                2f));
            float idealRadius;
            if (camera.orthographic)
            {
                idealRadius = 2f * camera.orthographicSize / pixelHeight * radiusPerFootprint;
            }
            else
            {
                float radiusPerDepth = 2f *
                    Mathf.Tan(camera.fieldOfView * 0.5f * Mathf.Deg2Rad) / pixelHeight *
                    radiusPerFootprint;
                if (_receiverBounds.TryGetNearestReceiverDepth(camera, out float nearestReceiverDepth))
                {
                    idealRadius = nearestReceiverDepth * radiusPerDepth;
                    fitStartDistance = Mathf.Max(
                        fitStartDistance,
                        nearestReceiverDepth * ReceiverSliceStartScale);
                }
                else
                {
                    idealRadius = settings.NearClipmapRadius;
                }

                _receiverBounds.RecordAllocation(
                    camera,
                    radiusPerDepth,
                    settings.NearClipmapRadius,
                    maximumStep,
                    fitStartDistance);
            }

            int step = _receiverBounds.SelectRadiusStep(
                camera,
                LoogaShadowReceiverBounds.GetRadiusStep(
                    idealRadius,
                    settings.NearClipmapRadius,
                    maximumStep));
            return settings.NearClipmapRadius * Mathf.Pow(2f, step * 0.5f);
        }

        // Light-space bounds of a frustum slice grow with its far distance, so bisection finds the
        // longest slice whose bounds fit inside a square of the given half extent.
        private float FitFrustumSlice(
            Camera camera,
            Matrix4x4 lightWorldToLocal,
            float nearDistance,
            float farDistance,
            float halfExtent,
            out Vector3 sliceMin,
            out Vector3 sliceMax)
        {
            if (TryGetFrustumSliceBounds(camera, lightWorldToLocal, farDistance, halfExtent, out sliceMin, out sliceMax))
                return farDistance;

            // The slice at the near plane is kept even when it does not fit, so the camera stays covered.
            TryGetFrustumSliceBounds(camera, lightWorldToLocal, nearDistance, halfExtent, out sliceMin, out sliceMax);
            float low = nearDistance;
            float high = farDistance;
            for (int iteration = 0; iteration < FrustumFitIterations; iteration++)
            {
                float middle = (low + high) * 0.5f;
                if (TryGetFrustumSliceBounds(camera, lightWorldToLocal, middle, halfExtent, out Vector3 min, out Vector3 max))
                {
                    low = middle;
                    sliceMin = min;
                    sliceMax = max;
                }
                else
                {
                    high = middle;
                }
            }

            return low;
        }

        private bool TryGetFrustumSliceBounds(
            Camera camera,
            Matrix4x4 lightWorldToLocal,
            float farDistance,
            float halfExtent,
            out Vector3 sliceMin,
            out Vector3 sliceMax)
        {
            GetLightSpaceFrustumCorners(camera, farDistance, lightWorldToLocal, _frustumCorners);
            sliceMin = Vector3.positiveInfinity;
            sliceMax = Vector3.negativeInfinity;
            for (int corner = 0; corner < 4; corner++)
            {
                sliceMin = Vector3.Min(sliceMin, Vector3.Min(_nearSliceCorners[corner], _frustumCorners[corner]));
                sliceMax = Vector3.Max(sliceMax, Vector3.Max(_nearSliceCorners[corner], _frustumCorners[corner]));
            }

            return Mathf.Max(sliceMax.x - sliceMin.x, sliceMax.y - sliceMin.y) <= halfExtent * 2f;
        }

        private static void GetLightSpaceFrustumCorners(
            Camera camera,
            float distance,
            Matrix4x4 lightWorldToLocal,
            Vector3[] corners)
        {
            camera.CalculateFrustumCorners(
                new Rect(0f, 0f, 1f, 1f),
                distance,
                Camera.MonoOrStereoscopicEye.Mono,
                corners);
            Transform cameraTransform = camera.transform;
            for (int corner = 0; corner < 4; corner++)
            {
                corners[corner] = lightWorldToLocal.MultiplyPoint3x4(
                    cameraTransform.TransformPoint(corners[corner]));
            }
        }

        // URP's per-light soft-shadow quality (0 off, 1 low, 2 medium, 3 high), as its main-light
        // pass encodes it in _MainLightShadowParams.y. Only transparent receivers sample it; opaque
        // receivers read the resolved screen-space shadow. URP keeps the pipeline-wide quality
        // internal, so lights that follow it use Low, as this pass always did.
        private static float GetSoftShadowQuality(Light light, bool supportsSoftShadows)
        {
            if (light.shadows != LightShadows.Soft || !supportsSoftShadows)
                return 0f;

            SoftShadowQuality quality = SoftShadowQuality.Low;
            if (light.TryGetComponent(out UniversalAdditionalLightData additionalLightData) &&
                additionalLightData.softShadowQuality != SoftShadowQuality.UsePipelineSettings)
            {
                quality = additionalLightData.softShadowQuality;
            }

            return Mathf.Max((int)quality, (int)SoftShadowQuality.Low);
        }

        // URP's _MainLightShadowParams: strength, soft-shadow quality, and a fade over the last tenth
        // of the shadow distance, evaluated on squared camera distance by GetMainLightShadowFade.
        private static Vector4 GetMainLightShadowParams(
            float shadowStrength,
            float softShadowQuality,
            float shadowDistance)
        {
            float shadowDistanceSquared = shadowDistance * shadowDistance;
            float fadeStartSquared = shadowDistanceSquared * 0.81f;
            float fadeRangeSquared = Mathf.Max(
                shadowDistanceSquared - fadeStartSquared,
                0.0001f);
            return new Vector4(
                shadowStrength,
                softShadowQuality,
                1f / fadeRangeSquared,
                -fadeStartSquared / fadeRangeSquared);
        }

        private static Matrix4x4 GetAtlasShadowTransform(
            Matrix4x4 view,
            Matrix4x4 projection,
            int level)
        {
            // Match URP's ShadowUtils.GetShadowTransform. SetViewProjectionMatrices applies
            // the render-target convention while drawing; receiver coordinates only need the
            // platform's reversed-Z correction here.
            Matrix4x4 shadowProjection = projection;
            if (SystemInfo.usesReversedZBuffer)
            {
                shadowProjection.m20 = -shadowProjection.m20;
                shadowProjection.m21 = -shadowProjection.m21;
                shadowProjection.m22 = -shadowProjection.m22;
                shadowProjection.m23 = -shadowProjection.m23;
            }

            Matrix4x4 textureScaleBias = Matrix4x4.identity;
            textureScaleBias.m00 = 0.5f;
            textureScaleBias.m11 = 0.5f;
            textureScaleBias.m22 = 0.5f;
            textureScaleBias.m03 = 0.5f;
            textureScaleBias.m13 = 0.5f;
            textureScaleBias.m23 = 0.5f;

            int tileX = level & 1;
            int tileY = level >> 1;
            Matrix4x4 atlasTransform = Matrix4x4.identity;
            atlasTransform.m00 = 0.5f;
            atlasTransform.m11 = 0.5f;
            atlasTransform.m03 = tileX * 0.5f;
            atlasTransform.m13 = tileY * 0.5f;
            return atlasTransform * textureScaleBias * shadowProjection * view;
        }

        private sealed class ClipmapAtlasPass : ScriptableRenderPass
        {
            private static readonly int ShadowBias = Shader.PropertyToID("_ShadowBias");
            private static readonly int LightDirection = Shader.PropertyToID("_LightDirection");
            private static readonly int LightPosition = Shader.PropertyToID("_LightPosition");
            private static readonly int WorldSpaceCameraPosition = Shader.PropertyToID("_WorldSpaceCameraPos");
            private static readonly int InverseViewMatrix = Shader.PropertyToID("unity_MatrixInvV");

            private readonly ProfilingSampler _profilingSampler = new("Looga Shadows Render Clipmaps");
            private CopyDepthPass _copyDepthPass;
            private int _mainLightIndex;
            private VisibleLight _mainLight;
            private LoogaShadowResolvedSettings _settings;
            private Matrix4x4[] _worldToShadow;
            private Matrix4x4[] _viewMatrices;
            private Matrix4x4[] _projectionMatrices;
            private Vector4[] _clipmapCenters;
            private Vector4[] _clipmapRadii;
            private Vector4[] _clipmapRects;
            private ShadowSplitData[] _clipmapSplits;
            private Material _casterCacheMaterial;
            private LoogaCachedLevelMode[] _levelModes;
            private LoogaShadowCasterCache.Level[] _cachedLevels;
            private bool[] _engineCached;
            private bool[] _windCached;
            private float[] _windSafeDistances;
            private ShadowSplitData[] _staticSplits;
            private int[] _staticSplitLevels;
            private RectInt[] _staticSplitRects;
            private int[] _staticSplitExposed;
            private int _staticSplitCount;
            // The finest levels with an engine split; the static splits follow them (CullClipmapShadowCasters).
            private int _engineSplitLevels;
            private LoogaShadowCasterViews _casterViews;
            private int[] _exposedViews;
            private int[] _levelViews;
            private readonly TextureHandle[] _cacheHandles = new TextureHandle[MaximumClipmapCount];
            private readonly ProfilingSampler _casterSampler = new("Looga Shadows Prepare GPU Casters");

            private static readonly int CasterCacheId = Shader.PropertyToID("_LoogaShadowCasterCache");
            private static readonly int CasterCacheOffsetId = Shader.PropertyToID("_LoogaShadowCasterCacheOffset");
            private static readonly int CasterCacheTileId = Shader.PropertyToID("_LoogaShadowCasterCacheTile");
            private const int CacheClearShaderPass = 0;
            private const int CacheUnwrapShaderPass = 1;
            private LoogaShadowPageTable.LevelSource[] _pageSources;
            private LoogaShadowPageTable _pageTable;
            private bool _buildPageReference;
            // This frame draws the levels in turn into one scratch tile (UsesScratchTarget).
            private bool _scratchFrame;
            private static readonly ProfilerMarker SceneCullMarker = new("Looga Shadows Caster Scene Cull");
            private LoogaShadowCasterScene _scene;
            private int[] _sceneExposedViews;
            private int[] _sceneLevelViews;
            // The results of each cull of the scene (LoogaShadowCasterScene.CullCount).
            private readonly CullingResults[] _sceneCulls = new CullingResults[LoogaShadowCasterScene.MaximumViews];
            private readonly bool[] _sceneCulled = new bool[LoogaShadowCasterScene.MaximumViews];
            // Looga Instancing draws in the scene's views (PagedInstancingViews), not in the main light splits of
            // _instancingSplits.
            private bool _instancingViews;
            private int _instancingSplits;
            private InstancingViewRepair _instancingRepair;
            private RenderTexture _referenceCaptureTexture;
            private bool _captureStatics;
            private RTHandle _referenceCaptureHandle;
            // The engine logs an error for a shadow renderer list of a light without engine casters.
            private bool _hasEngineCasters;
            // The engine casters of the frame draw into the scratch target (NeedsEngineScratch).
            private bool _drawsEngineCasters;

            public ClipmapAtlasPass()
            {
                EnsureCopyDepthPass();
            }

            public void Dispose()
            {
                _copyDepthPass?.Dispose();
                _copyDepthPass = null;
                _pageWriteTarget?.Release();
                _pageWriteTarget = null;
                SetupReferenceCapture(null, false);
            }

            private bool EnsureCopyDepthPass()
            {
                if (_copyDepthPass != null)
                    return true;

                Shader copyDepthShader = null;
                if (GraphicsSettings.TryGetRenderPipelineSettings<UniversalRendererResources>(
                        out var rendererResources))
                {
                    copyDepthShader = rendererResources.copyDepthPS;
                }

                if (copyDepthShader == null)
                    copyDepthShader = Shader.Find(CopyDepthShaderName);

                if (copyDepthShader == null)
                    return false;

                _copyDepthPass = new CopyDepthPass(
                    RenderPassEvent.BeforeRenderingShadows,
                    copyDepthShader,
                    copyResolvedDepth: true,
                    customPassName: "Looga Shadows Copy Raw Depth");
                return true;
            }

            private sealed class PackedPassData
            {
                public readonly RendererListHandle[] RendererLists =
                    new RendererListHandle[MaximumClipmapCount];
                public readonly SceneLists[] SceneLists = new SceneLists[MaximumClipmapCount];
                public readonly RTHandle[] CacheTextures = new RTHandle[MaximumClipmapCount];
                public readonly Vector4[] CacheOffsets = new Vector4[MaximumClipmapCount];
                public readonly int[] LevelViews = new int[MaximumClipmapCount];
                // A paged level's tile holds this frame's static casters (copied into the pages): it is cleared first.
                public readonly bool[] ClearTiles = new bool[MaximumClipmapCount];
                // The levels of the pass, and whether they draw into the scratch target (one level at its origin).
                public int FirstLevel;
                public int EndLevel;
                public bool Scratch;
                public LoogaShadowCasterViews CasterViews;
                public Material CacheMaterial;
                public MaterialPropertyBlock PropertyBlock;
                public VisibleLight MainLight;
                public LoogaShadowResolvedSettings Settings;
                public Matrix4x4[] WorldToShadow;
                public Matrix4x4[] ViewMatrices;
                public Matrix4x4[] ProjectionMatrices;
                public Vector4[] ClipmapCenters;
                public Vector4[] ClipmapRadii;
                public Matrix4x4 CameraView;
                public Matrix4x4 CameraProjection;
                public Vector3 CameraPosition;
            }

            private sealed class SeparatePassData
            {
                public RendererListHandle RendererList;
                public int Level;
                public VisibleLight MainLight;
                public LoogaShadowResolvedSettings Settings;
                public Matrix4x4[] WorldToShadow;
                public Matrix4x4[] ViewMatrices;
                public Matrix4x4[] ProjectionMatrices;
                public Vector4[] ClipmapCenters;
                public Vector4[] ClipmapRadii;
                public Matrix4x4 CameraView;
                public Matrix4x4 CameraProjection;
                public Vector3 CameraPosition;
            }

            public void Setup(
                int mainLightIndex,
                VisibleLight mainLight,
                LoogaShadowResolvedSettings settings,
                Matrix4x4[] worldToShadow,
                Matrix4x4[] viewMatrices,
                Matrix4x4[] projectionMatrices,
                Vector4[] clipmapCenters,
                Vector4[] clipmapRadii,
                Vector4[] clipmapRects,
                ShadowSplitData[] clipmapSplits)
            {
                _mainLightIndex = mainLightIndex;
                _mainLight = mainLight;
                _settings = settings;
                _worldToShadow = worldToShadow;
                _viewMatrices = viewMatrices;
                _projectionMatrices = projectionMatrices;
                _clipmapCenters = clipmapCenters;
                _clipmapRadii = clipmapRadii;
                _clipmapRects = clipmapRects;
                _clipmapSplits = clipmapSplits;
            }

            public void SetupCache(
                Material casterCacheMaterial,
                LoogaCachedLevelMode[] levelModes,
                LoogaShadowCasterCache.Level[] cachedLevels,
                bool[] engineCached,
                bool[] windCached,
                float[] windSafeDistances,
                ShadowSplitData[] staticSplits,
                int[] staticSplitLevels,
                RectInt[] staticSplitRects,
                int[] staticSplitExposed,
                int staticSplitCount,
                int engineSplitLevels)
            {
                _casterCacheMaterial = casterCacheMaterial;
                _levelModes = levelModes;
                _cachedLevels = cachedLevels;
                _engineCached = engineCached;
                _windCached = windCached;
                _windSafeDistances = windSafeDistances;
                _staticSplits = staticSplits;
                _staticSplitLevels = staticSplitLevels;
                _staticSplitRects = staticSplitRects;
                _staticSplitExposed = staticSplitExposed;
                _staticSplitCount = staticSplitCount;
                _engineSplitLevels = engineSplitLevels;
            }

            // Paged levels draw their static casters into their tiles and copy them into the pages. The gate also needs
            // the atlas as the clipmap path draws it.
            public void SetupPages(LoogaShadowPageTable.LevelSource[] pageSources, LoogaShadowPageTable pageTable,
                bool buildPageReference, bool scratchFrame)
            {
                _pageSources = pageSources;
                _pageTable = pageTable;
                _buildPageReference = buildPageReference;
                _scratchFrame = scratchFrame;
            }

            private bool IsPaged(int level)
            {
                return _pageSources != null && _pageSources[level].Paged;
            }

            public void SetupCasterScene(LoogaShadowCasterScene scene, int[] exposedViews, int[] levelViews,
                bool instancingViews, int instancingSplits, InstancingViewRepair instancingRepair)
            {
                _instancingRepair = instancingRepair;
                _scene = scene;
                _sceneExposedViews = exposedViews;
                _sceneLevelViews = levelViews;
                _instancingViews = instancingViews;
                _instancingSplits = instancingSplits;
            }

            // The renderer lists of a scene view: one-sided casters, and two-sided casters with no face culling.
            private struct SceneLists
            {
                public RendererListHandle OneSided;
                public RendererListHandle TwoSided;
                public bool HasOneSided;
                public bool HasTwoSided;
            }

            private SceneLists CreateSceneLists(RenderGraph renderGraph, IRasterRenderGraphBuilder builder, int sceneView)
            {
                SceneLists lists = default;
                if (sceneView < 0 || !_sceneCulled[_scene.GetCull(sceneView)])
                    return lists;

                lists.HasOneSided = _scene.HasDraws(sceneView, false);
                lists.HasTwoSided = _scene.HasDraws(sceneView, true);
                if (lists.HasOneSided)
                {
                    lists.OneSided = renderGraph.CreateRendererList(
                        _scene.GetRendererListParams(_sceneCulls[_scene.GetCull(sceneView)], sceneView, false));
                    builder.UseRendererList(lists.OneSided);
                }

                if (lists.HasTwoSided)
                {
                    lists.TwoSided = renderGraph.CreateRendererList(
                        _scene.GetRendererListParams(_sceneCulls[_scene.GetCull(sceneView)], sceneView, true));
                    builder.UseRendererList(lists.TwoSided);
                }

                return lists;
            }

            private static readonly ProfilerMarker SceneDrawMarker = new("Looga Shadows Caster Scene Draw");


            private static void DrawSceneLists(RasterCommandBuffer cmd, in SceneLists lists)
            {
                using ProfilerMarker.AutoScope scope = SceneDrawMarker.Auto();
                if (lists.HasOneSided)
                    cmd.DrawRendererList(lists.OneSided);
                if (lists.HasTwoSided)
                    cmd.DrawRendererList(lists.TwoSided);
            }

            // Sets the view, the projection and unity_MatrixInvV, which SetViewProjectionMatrices does not set.
            // Caster passes use the light view: view-facing shaders (SpeedTree leaf facing) must face the light, not
            // the camera, in cached shadows. After the casters, the camera matrices come back the same way (as URP).
            private static void SetViewMatrices(RasterCommandBuffer cmd, Matrix4x4 view, Matrix4x4 projection)
            {
                cmd.SetViewProjectionMatrices(view, projection);
                cmd.SetGlobalMatrix(InverseViewMatrix, view.inverse);
            }

            public void SetupCasters(LoogaShadowCasterViews casterViews, int[] exposedViews, int[] levelViews)
            {
                _casterViews = casterViews;
                _exposedViews = exposedViews;
                _levelViews = levelViews;
            }

            // True when the level unwraps its cache: the cache holds its static GPU-driven casters.
            private bool UsesCache(int level)
            {
                return _levelModes[level] != LoogaCachedLevelMode.Uncached && _cachedLevels[level] != null;
            }

            // True when the level's cache also holds all its static engine casters.
            private bool UsesEngineCache(int level)
            {
                return UsesCache(level) && _engineCached[level];
            }

            private bool HasCasterViews => _casterViews.Count > 0 && LoogaShadowCasters.Casters.Count > 0;

            // Lets each GPU-driven caster select its casters for all views of the frame.
            private void RecordPrepareCasters(RenderGraph renderGraph, LoogaShadowGpuPages gpuPages = null)
            {
                if (!HasCasterViews && _scene == null)
                    return;

                using IUnsafeRenderGraphBuilder builder = renderGraph.AddUnsafePass(
                    "Looga Shadows Prepare GPU Casters",
                    out CasterPassData passData,
                    _casterSampler);
                passData.Views = HasCasterViews ? _casterViews : null;
                passData.Scene = _scene;
                passData.Repair = _instancingRepair;
                passData.PageMasks = gpuPages?.Masks;
                passData.PageRects = gpuPages?.PageRects;
                builder.AllowPassCulling(false);
                builder.AllowGlobalStateModification(true);
                builder.SetRenderFunc(static (CasterPassData data, UnsafeGraphContext context) =>
                {
                    CommandBuffer cmd = CommandBufferHelpers.GetNativeCommandBuffer(context.cmd);
                    // The Instancing culls of this frame ran before this pass.
                    data.Repair?.RecordReadback(cmd);
                    if (data.Scene != null)
                    {
                        data.Scene.RecordUpload(cmd);
                        data.Scene.RecordCull(cmd, data.PageMasks, LoogaShadowGpuPages.FillMaskWord, data.PageRects);
                    }

                    if (data.Views == null)
                        return;

                    foreach (ILoogaShadowCaster caster in LoogaShadowCasters.Casters)
                    {
                        caster.PrepareShadowViews(cmd, data.Views);
                    }
                });
            }

            private sealed class CasterPassData
            {
                public InstancingViewRepair Repair;
                public LoogaShadowCasterViews Views;
                public LoogaShadowCasterScene Scene;
                public GraphicsBuffer PageMasks;
                public GraphicsBuffer PageRects;
            }

            private static void DrawCasters(RasterCommandBuffer cmd, LoogaShadowCasterViews views, int view,
                LoogaShadowCasterPass pass = LoogaShadowCasterPass.Main)
            {
                if (view < 0)
                    return;

                foreach (ILoogaShadowCaster caster in LoogaShadowCasters.Casters)
                {
                    if (pass == LoogaShadowCasterPass.Main || caster.UsesShadowPostPass)
                        caster.DrawShadowView(cmd, views, view, pass);
                }
            }

            private bool HasPostCasters()
            {
                if (!HasCasterViews)
                    return false;

                foreach (ILoogaShadowCaster caster in LoogaShadowCasters.Casters)
                {
                    if (caster.UsesShadowPostPass)
                        return true;
                }

                return false;
            }

            private sealed class CasterPostPassData
            {
                public LoogaShadowCasterViews Views;
                public TextureHandle Atlas;
            }

            private sealed class CasterPostDrawPassData
            {
                public readonly int[] LevelViews = new int[MaximumClipmapCount];
                public LoogaShadowCasterViews Views;
                public VisibleLight MainLight;
                public LoogaShadowResolvedSettings Settings;
                public Matrix4x4[] ViewMatrices;
                public Matrix4x4[] ProjectionMatrices;
                public Vector4[] ClipmapRadii;
                public Matrix4x4 CameraView;
                public Matrix4x4 CameraProjection;
            }

            // Two-pass occlusion of GPU-driven casters: after the main draws, the casters test the casters that they
            // held back against the atlas depth, then draw the visible ones into the level tiles.
            private void RecordCasterPostPass(RenderGraph renderGraph, UniversalCameraData cameraData, TextureHandle atlas)
            {
                if (!HasPostCasters())
                    return;

                using (IUnsafeRenderGraphBuilder builder = renderGraph.AddUnsafePass(
                           "Looga Shadows GPU Caster Occlusion",
                           out CasterPostPassData passData,
                           _casterSampler))
                {
                    passData.Views = _casterViews;
                    passData.Atlas = atlas;
                    builder.UseTexture(atlas, AccessFlags.Read);
                    builder.AllowPassCulling(false);
                    builder.AllowGlobalStateModification(true);
                    builder.SetRenderFunc(static (CasterPostPassData data, UnsafeGraphContext context) =>
                    {
                        CommandBuffer cmd = CommandBufferHelpers.GetNativeCommandBuffer(context.cmd);
                        foreach (ILoogaShadowCaster caster in LoogaShadowCasters.Casters)
                        {
                            if (caster.UsesShadowPostPass)
                                caster.PrepareShadowPostViews(cmd, data.Views, data.Atlas);
                        }
                    });
                }

                using (IRasterRenderGraphBuilder builder = renderGraph.AddRasterRenderPass(
                           "Looga Shadows GPU Caster Post",
                           out CasterPostDrawPassData passData,
                           _profilingSampler))
                {
                    passData.Views = _casterViews;
                    System.Array.Copy(_levelViews, passData.LevelViews, MaximumClipmapCount);
                    passData.MainLight = _mainLight;
                    passData.Settings = _settings;
                    passData.ViewMatrices = _viewMatrices;
                    passData.ProjectionMatrices = _projectionMatrices;
                    passData.ClipmapRadii = _clipmapRadii;
                    passData.CameraView = cameraData.GetViewMatrix();
                    passData.CameraProjection = cameraData.GetProjectionMatrix();
                    builder.SetRenderAttachmentDepth(atlas, AccessFlags.ReadWrite);
                    builder.AllowGlobalStateModification(true);
                    builder.SetRenderFunc(static (CasterPostDrawPassData data, RasterGraphContext context) =>
                    {
                        int tileResolution = data.Settings.TileResolution;
                        Vector3 direction = -data.MainLight.light.transform.forward.normalized;
                        context.cmd.SetGlobalVector(LightDirection, new Vector4(direction.x, direction.y, direction.z, 0f));
                        context.cmd.SetGlobalVector(LightPosition, new Vector4(-direction.x, -direction.y, -direction.z, 0f));
                        context.cmd.SetKeyword(LoogaShadowShaderIds.CastingPunctualLightShadow, false);
                        context.cmd.SetGlobalDepthBias(1f, CasterSlopeBias);
                        for (int level = 0; level < data.Settings.ClipmapCount; level++)
                        {
                            if (data.LevelViews[level] < 0)
                                continue;

                            context.cmd.SetViewport(new Rect(
                                (level & 1) * tileResolution,
                                (level >> 1) * tileResolution,
                                tileResolution,
                                tileResolution));
                            context.cmd.SetGlobalVector(ShadowBias, GetCasterShadowBias(data.ClipmapRadii[level].y, data.Settings));
                            SetViewMatrices(context.cmd, data.ViewMatrices[level], data.ProjectionMatrices[level]);
                            DrawCasters(context.cmd, data.Views, data.LevelViews[level], LoogaShadowCasterPass.Post);
                        }
                        context.cmd.SetGlobalDepthBias(0f, 0f);
                        SetViewMatrices(context.cmd, data.CameraView, data.CameraProjection);
                    });
                }
            }

            public override void RecordRenderGraph(RenderGraph renderGraph, ContextContainer frameData)
            {
                // Blocker searches read stored depths. Where the atlas itself can be sampled as raw depth, that
                // replaces a full-atlas copy every frame.
                bool useRawShadowDepth = SupportsRawShadowDepthSampling();
                if (_mainLight.light == null ||
                    _mainLightIndex < 0 ||
                    (!useRawShadowDepth && !EnsureCopyDepthPass()))
                {
                    return;
                }

                UniversalRenderingData renderingData = frameData.Get<UniversalRenderingData>();
                UniversalCameraData cameraData = frameData.Get<UniversalCameraData>();
                CullingResults shadowCullResults = renderingData.cullResults;
                LoogaShadowFrameData shadowFrameData = frameData.GetOrCreate<LoogaShadowFrameData>();
                // The engine does not know the GPU-driven casters.
                _hasEngineCasters = shadowCullResults.GetShadowCasterBounds(_mainLightIndex, out _);
                shadowFrameData.HasShadowCasters =
                    _hasEngineCasters ||
                    HasCasterViews ||
                    _scene != null && (_scene.PlannedDrawCount > 0 || _instancingViews);
                if (!shadowFrameData.HasShadowCasters)
                    return;

                CullContextData cullContextData = frameData.Get<CullContextData>();
                CullClipmapShadowCasters(
                    cullContextData,
                    shadowCullResults,
                    frameData.Get<UniversalShadowData>().supportsAdditionalLightShadows);
                CullCasterScene(cullContextData, cameraData.camera);
                RecordPackedAtlas(
                    renderGraph,
                    frameData,
                    cameraData,
                    shadowCullResults,
                    shadowFrameData,
                    useRawShadowDepth);
            }

            // The scene's own cull: its group emits the planned draws of each scene view (one batch layer each). With
            // Instancing views (PagedInstancingViews), Looga Instancing draws in the views too, with the LOD parameters
            // of the camera, as in the light's cull.
            // More than LoogaShadowCasterScene.CullViewLimit views need one cull for each group of views (stage C2 6b2).
            private void CullCasterScene(CullContextData cullContextData, Camera camera)
            {
                System.Array.Clear(_sceneCulled, 0, _sceneCulled.Length);
                if (_scene == null || _scene.PlannedDrawCount == 0 && !_instancingViews)
                    return;

                ScriptableCullingParameters cameraParameters = default;
                bool hasCameraParameters = _instancingViews && camera.TryGetCullingParameters(out cameraParameters);
                for (int cull = 0; cull < _scene.CullCount; cull++)
                {
                    if (!_instancingViews && !HasPlannedSceneDraws(cull) ||
                        !_scene.TryGetCullingParameters(cull, out ScriptableCullingParameters parameters))
                    {
                        continue;
                    }

                    if (hasCameraParameters)
                        parameters.lodParameters = cameraParameters.lodParameters;

                    using (SceneCullMarker.Auto())
                    {
                        _sceneCulls[cull] = cullContextData.Cull(ref parameters);
                    }

                    if (_instancingViews)
                    {
                        Camera cullCamera = _scene.GetCullCamera(cull);
                        _scene.AddExternalDraws(cull,
                            LoogaSoft.Instancing.InstanceShadowSplits.GetViewCullBatchLayers(cullCamera),
                            LoogaSoft.Instancing.InstanceShadowSplits.GetViewCullPageBatchLayers(cullCamera));
                        _scene.AddExternalMergedDraws(cull,
                            LoogaSoft.Instancing.InstanceShadowSplits.GetViewCullMergedPageBatchLayers(cullCamera));
                    }

                    _sceneCulled[cull] = true;
                }
            }

            // True when a view of the cull has planned draws of the scene's own casters.
            private bool HasPlannedSceneDraws(int cull)
            {
                int limit = _scene.CullViewLimit;
                for (int view = cull * limit; view < (cull + 1) * limit; view++)
                {
                    if (_scene.HasDraws(view) || _scene.HasPageDraws(view, false) || _scene.HasPageDraws(view, true))
                        return true;
                }

                return false;
            }

            private void RecordPackedAtlas(
                RenderGraph renderGraph,
                ContextContainer frameData,
                UniversalCameraData cameraData,
                CullingResults shadowCullResults,
                LoogaShadowFrameData shadowFrameData,
                bool useRawShadowDepth)
            {
                if (_scratchFrame && useRawShadowDepth && _pageTable != null &&
                    _pageTable.TryGetPrepared(cameraData.camera, out LoogaShadowPageTable.CameraState scratchPages))
                {
                    RecordScratchFrame(renderGraph, frameData, cameraData, shadowCullResults, shadowFrameData, scratchPages);
                    return;
                }

                RenderTextureDescriptor descriptor = new(
                    _settings.AtlasResolution,
                    _settings.AtlasResolution,
                    RenderTextureFormat.Shadowmap,
                    32)
                {
                    shadowSamplingMode = ShadowSamplingMode.CompareDepths,
                    msaaSamples = 1,
                    useMipMap = false,
                    autoGenerateMips = false
                };
                TextureHandle atlas = renderGraph.CreateTexture(new TextureDesc(descriptor)
                {
                    name = "Looga Virtual Shadow Atlas",
                    clearBuffer = true,
                    clearColor = SystemInfo.usesReversedZBuffer ? Color.black : Color.white,
                    filterMode = FilterMode.Bilinear,
                    wrapMode = TextureWrapMode.Clamp
                });
                TextureHandle depthAtlas = useRawShadowDepth
                    ? atlas
                    : renderGraph.CreateTexture(new TextureDesc(
                        _settings.AtlasResolution,
                        _settings.AtlasResolution)
                    {
                        name = "Looga Virtual Shadow Raw Depth",
                        format = GraphicsFormat.R16_UNorm,
                        clearBuffer = false,
                        filterMode = FilterMode.Point,
                        wrapMode = TextureWrapMode.Clamp
                    });

                for (int level = 0; level < MaximumClipmapCount; level++)
                {
                    shadowFrameData.Clipmaps[level] = atlas;
                    shadowFrameData.DepthClipmaps[level] = depthAtlas;
                }

                RecordPrepareCasters(renderGraph);
                RecordCasterCaches(renderGraph, cameraData, shadowCullResults, atlas);
                RecordPageCopies(renderGraph, cameraData, atlas, descriptor, shadowFrameData);

                RecordClipmapDraws(renderGraph, cameraData, shadowCullResults, atlas, 0, _settings.ClipmapCount, false);
                RecordCasterPostPass(renderGraph, cameraData, atlas);
                PublishPagedLevels(shadowFrameData);
                if (_buildPageReference)
                {
                    shadowFrameData.PageReferenceAtlas = RecordPageReferenceAtlas(renderGraph, atlas, descriptor,
                        shadowFrameData);
                    RecordReferenceCapture(renderGraph, shadowFrameData.PageReferenceAtlas);
                }

                if (!useRawShadowDepth)
                {
                    _copyDepthPass.Render(
                        renderGraph,
                        frameData,
                        depthAtlas,
                        atlas,
                        passName: "Looga Shadows Copy Raw Depth");
                }
            }

            // Draws the casters of levels firstLevel to endLevel - 1 that the pages do not hold (all casters of a level
            // without pages) into the level tiles of the atlas, or into the scratch target (scratch: one level at its
            // origin). A paged level's tile is cleared first.
            private void RecordClipmapDraws(
                RenderGraph renderGraph,
                UniversalCameraData cameraData,
                CullingResults shadowCullResults,
                TextureHandle target,
                int firstLevel,
                int endLevel,
                bool scratch)
            {
                using IRasterRenderGraphBuilder builder = renderGraph.AddRasterRenderPass(
                    "Looga Shadows Render Clipmaps",
                    out PackedPassData passData,
                    _profilingSampler);
                passData.CacheMaterial = _casterCacheMaterial;
                passData.PropertyBlock ??= new MaterialPropertyBlock();
                passData.CasterViews = HasCasterViews ? _casterViews : null;
                passData.FirstLevel = firstLevel;
                passData.EndLevel = endLevel;
                passData.Scratch = scratch;
                for (int level = firstLevel; level < endLevel; level++)
                {
                    // A cached level takes its static casters from its cache and draws the others itself. While the
                    // cache owes engine casters, the level draws all its engine casters.
                    // A paged level's static casters live in its pages, so its tile takes only the other casters.
                    bool usesCache = UsesCache(level) && !IsPaged(level);
                    RendererListHandle rendererList = CreateLevelRendererList(
                        renderGraph,
                        shadowCullResults,
                        level,
                        UsesEngineCache(level) ? ShadowObjectsFilter.DynamicOnly : ShadowObjectsFilter.AllObjects);
                    passData.RendererLists[level] = rendererList;
                    passData.LevelViews[level] = _levelViews[level];
                    if (rendererList.IsValid())
                        builder.UseRendererList(rendererList);
                    passData.SceneLists[level] = CreateSceneLists(renderGraph, builder, _sceneLevelViews[level]);

                    passData.ClearTiles[level] = IsPaged(level);
                    passData.CacheTextures[level] = usesCache ? _cachedLevels[level].Texture : null;
                    if (!usesCache)
                        continue;

                    builder.UseTexture(_cacheHandles[level], AccessFlags.Read);
                    Vector2Int wrapOffset = _cachedLevels[level].WrapOffset;
                    passData.CacheOffsets[level] = new Vector4(
                        wrapOffset.x,
                        wrapOffset.y,
                        _settings.TileResolution,
                        0f);
                }
                passData.MainLight = _mainLight;
                passData.Settings = _settings;
                passData.WorldToShadow = _worldToShadow;
                passData.ViewMatrices = _viewMatrices;
                passData.ProjectionMatrices = _projectionMatrices;
                passData.ClipmapCenters = _clipmapCenters;
                passData.ClipmapRadii = _clipmapRadii;
                passData.CameraView = cameraData.GetViewMatrix();
                passData.CameraProjection = cameraData.GetProjectionMatrix();
                passData.CameraPosition = cameraData.worldSpaceCameraPos;

                // Paged levels drew their static casters into the target first (and clear their tiles here), so the
                // other tiles keep the atlas's first clear.
                bool hasPagedLevels = false;
                for (int level = firstLevel; level < endLevel; level++)
                    hasPagedLevels |= IsPaged(level);
                builder.SetRenderAttachmentDepth(target, hasPagedLevels ? AccessFlags.ReadWrite : AccessFlags.Write);
                builder.AllowGlobalStateModification(true);
                builder.SetRenderFunc(static (PackedPassData data, RasterGraphContext context) =>
                {
                    int tileResolution = data.Settings.TileResolution;
                    Vector3 direction = -data.MainLight.light.transform.forward.normalized;
                    context.cmd.SetGlobalVector(WorldSpaceCameraPosition, data.CameraPosition);
                    context.cmd.SetGlobalVector(LightDirection, new Vector4(direction.x, direction.y, direction.z, 0f));
                    context.cmd.SetGlobalVector(LightPosition, new Vector4(-direction.x, -direction.y, -direction.z, 0f));
                    context.cmd.SetKeyword(LoogaShadowShaderIds.CastingPunctualLightShadow, false);
                    context.cmd.SetGlobalDepthBias(1f, CasterSlopeBias);
                    for (int level = data.FirstLevel; level < data.EndLevel; level++)
                    {
                        // The scratch target holds one level at its origin.
                        int tileX = data.Scratch ? 0 : level & 1;
                        int tileY = data.Scratch ? 0 : level >> 1;
                        context.cmd.SetViewport(new Rect(
                            tileX * tileResolution,
                            tileY * tileResolution,
                            tileResolution,
                            tileResolution));
                        context.cmd.SetGlobalVector(
                            ShadowBias,
                            GetCasterShadowBias(
                                data.ClipmapRadii[level].y,
                                data.Settings));
                        SetViewMatrices(
                            context.cmd,
                            data.ViewMatrices[level],
                            data.ProjectionMatrices[level]);
                        if (data.ClearTiles[level] && data.Scratch)
                        {
                            // The level covers the whole scratch target: a target clear.
                            context.cmd.ClearRenderTarget(RTClearFlags.Depth, Color.clear, 1f, 0);
                        }
                        else if (data.ClearTiles[level])
                        {
                            context.cmd.SetGlobalDepthBias(0f, 0f);
                            context.cmd.DrawProcedural(
                                Matrix4x4.identity,
                                data.CacheMaterial,
                                CacheClearShaderPass,
                                MeshTopology.Triangles,
                                3);
                            context.cmd.SetGlobalDepthBias(1f, CasterSlopeBias);
                        }
                        if (data.CacheTextures[level] != null)
                        {
                            // Writes stored depths, which already carry the caster bias.
                            context.cmd.SetGlobalDepthBias(0f, 0f);
                            data.PropertyBlock.SetTexture(CasterCacheId, data.CacheTextures[level]);
                            data.PropertyBlock.SetVector(CasterCacheOffsetId, data.CacheOffsets[level]);
                            data.PropertyBlock.SetVector(CasterCacheTileId, Vector4.zero);
                            context.cmd.DrawProcedural(
                                Matrix4x4.identity,
                                data.CacheMaterial,
                                CacheUnwrapShaderPass,
                                MeshTopology.Triangles,
                                3,
                                1,
                                data.PropertyBlock);
                            context.cmd.SetGlobalDepthBias(1f, CasterSlopeBias);
                        }
                        if (data.RendererLists[level].IsValid())
                            context.cmd.DrawRendererList(data.RendererLists[level]);
                        DrawSceneLists(context.cmd, data.SceneLists[level]);

                        if (data.CasterViews != null)
                            DrawCasters(context.cmd, data.CasterViews, data.LevelViews[level]);
                    }
                    context.cmd.SetGlobalDepthBias(0f, 0f);
                    SetViewMatrices(context.cmd, data.CameraView, data.CameraProjection);
                    context.cmd.SetGlobalMatrixArray(
                        LoogaShadowShaderIds.WorldToShadow,
                        data.WorldToShadow);
                    context.cmd.SetGlobalVectorArray(
                        LoogaShadowShaderIds.ClipmapCenters,
                        data.ClipmapCenters);
                    context.cmd.SetGlobalVectorArray(
                        LoogaShadowShaderIds.ClipmapRadii,
                        data.ClipmapRadii);
                    context.cmd.SetGlobalInteger(
                        LoogaShadowShaderIds.ClipmapCount,
                        data.Settings.ClipmapCount);
                });
            }

            private enum ScratchPageStep
            {
                Copy,
                BeginMerges,
                Merge,
                MergeMarked,
                FinishMerges
            }

            private sealed class ScratchPagePassData
            {
                public LoogaShadowPageTable PageTable;
                public LoogaShadowPageTable.CameraState PageFrame;
                public TextureHandle Scratch;
                public Vector4 AtlasSize;
                public ScratchPageStep Step;
                public int Level;
                public int LastLevel;
                public bool Upload;
                // Copy: no caster drew into the scratch target, so the copies clear their texels.
                public bool Clear;
                // The pages of the dynamic page writes, or null.
                public GraphicsBuffer Marks;
            }

            private sealed class TileCopyPassData
            {
                public TextureHandle Source;
                public Material Material;
                public MaterialPropertyBlock PropertyBlock;
                public Rect Viewport;
                public int TileResolution;
            }

            // Stage C2 step 5: a frame with all levels paged. The levels draw in turn into one scratch target of one
            // tile, and each level goes into its pages before the next level draws: (a) per level, the static casters
            // of its fill rects, then their page copies; (b) the page casters; (c) per level from the coarsest, the
            // other casters, then their merge into dynamic pages (so the last level takes its dynamic pages first under
            // pressure, as the single merge does); (d) the aprons. The resolve then reads only pages. A page check
            // frame copies each level's tile into two atlases for the reference: the static casters after (a), all
            // casters after (c).
            private void RecordScratchFrame(
                RenderGraph renderGraph,
                ContextContainer frameData,
                UniversalCameraData cameraData,
                CullingResults shadowCullResults,
                LoogaShadowFrameData shadowFrameData,
                LoogaShadowPageTable.CameraState pageFrame)
            {
                // Page casters of a page write frame draw no views of the paged levels (DrawShadowPages instead).
                _hasCasterContent = HasCasterViews &&
                    LoogaShadowCasters.HasContent(cameraData.camera, _casterViews.PageWrites ? false : null);
                _hasPageCasterContent = HasCasterViews && _casterViews.PageWrites &&
                    LoogaShadowCasters.HasContent(cameraData.camera, true);
                int tileResolution = _settings.TileResolution;
                RenderTextureDescriptor descriptor = new(
                    tileResolution,
                    tileResolution,
                    RenderTextureFormat.Shadowmap,
                    32)
                {
                    shadowSamplingMode = ShadowSamplingMode.CompareDepths,
                    msaaSamples = 1,
                    useMipMap = false,
                    autoGenerateMips = false
                };
                TextureHandle scratch = renderGraph.CreateTexture(new TextureDesc(descriptor)
                {
                    name = "Looga Virtual Shadow Scratch",
                    clearBuffer = true,
                    clearColor = SystemInfo.usesReversedZBuffer ? Color.black : Color.white,
                    filterMode = FilterMode.Bilinear,
                    wrapMode = TextureWrapMode.Clamp
                });
                // The resolve reads only pages. It binds a small texture, so that a frame without scratch draws has no scratch
                // target (256 MB for levels of 8,192 texels).
                TextureHandle unread = renderGraph.defaultResources.defaultShadowTexture;
                for (int level = 0; level < MaximumClipmapCount; level++)
                {
                    shadowFrameData.Clipmaps[level] = unread;
                    shadowFrameData.DepthClipmaps[level] = unread;
                    _cacheHandles[level] = TextureHandle.nullHandle;
                }

                shadowFrameData.ScratchFrame = true;
                TextureHandle statics = TextureHandle.nullHandle;
                TextureHandle reference = TextureHandle.nullHandle;
                if (_buildPageReference)
                {
                    // One level tile per atlas tile position: levels 4 and up lie below the atlas (2 tiles per row).
                    RenderTextureDescriptor atlasDescriptor = descriptor;
                    atlasDescriptor.width = _settings.AtlasResolution;
                    atlasDescriptor.height = Mathf.Max(_settings.AtlasResolution,
                        (_settings.ClipmapCount + 1) / 2 * _settings.TileResolution);
                    shadowFrameData.PageReferenceUvScale = (float)_settings.AtlasResolution / atlasDescriptor.height;
                    statics = renderGraph.CreateTexture(new TextureDesc(atlasDescriptor)
                    {
                        name = "Looga Virtual Shadow Page Check Statics",
                        clearBuffer = false,
                        filterMode = FilterMode.Point,
                        wrapMode = TextureWrapMode.Clamp
                    });
                    reference = renderGraph.CreateTexture(new TextureDesc(atlasDescriptor)
                    {
                        name = "Looga Virtual Shadow Page Check Atlas",
                        clearBuffer = false,
                        filterMode = FilterMode.Bilinear,
                        wrapMode = TextureWrapMode.Clamp
                    });
                }

                if (pageFrame.Gpu != null)
                    RecordGpuAllocate(renderGraph, frameData, cameraData, shadowFrameData, pageFrame);
                RecordPrepareCasters(renderGraph, pageFrame.Gpu);
                int clipmapCount = _settings.ClipmapCount;
                bool upload = true;
                int fillLevels = 0;
                for (int level = 0; level < clipmapCount; level++)
                {
                    // The page check copies whole tiles, so its tiles start empty. A level whose fill casters all write
                    // pages draws nothing here: its copies clear the fill texels.
                    bool scratchFill = FillNeedsScratch(level);
                    bool copies = LoogaShadowPageTable.HasCopies(pageFrame, level,
                        _cachedLevels[level] != null && _cachedLevels[level].ExposedCount > 0);
                    if (scratchFill)
                    {
                        fillLevels += copies ? 1 : 0;
                        RecordCasterCache(renderGraph, cameraData, shadowCullResults, level, scratch, Vector2.zero,
                            _buildPageReference);
                    }
                    else
                    {
                        _cacheHandles[level] = scratch;
                        LoogaShadowCasterCache.Commit(_cachedLevels[level]);
                    }

                    if (copies)
                    {
                        RecordScratchPageStep(renderGraph, pageFrame, scratch, ScratchPageStep.Copy, level, level, upload,
                            !scratchFill);
                        upload = false;
                    }

                    if (statics.IsValid())
                        RecordTileCopy(renderGraph, scratch, statics, level);
                }

                RecordPageWrites(renderGraph, cameraData, pageFrame, false);
                RecordScratchPageStep(renderGraph, pageFrame, scratch, ScratchPageStep.BeginMerges, -1, -1, false, false);
                _drawsEngineCasters = _hasEngineCasters && NeedsEngineScratch(pageFrame);
                RecordEngineProbe(renderGraph, cameraData, shadowCullResults, pageFrame);
                // From the coarsest level. A level with other casters than page writes draws them into the scratch target
                // before its merge. The levels between them take their dynamic pages from the page marks alone, and a
                // level without dynamic casters needs no merge.
                int scratchLevels = 0;
                int markedLast = -1;
                for (int level = clipmapCount - 1; level >= 0; level--)
                {
                    if (!LevelNeedsScratch(level))
                    {
                        if (markedLast < 0 && LevelHasPageDraws(level))
                            markedLast = level;
                        if (markedLast >= 0 && (level == 0 || !LevelHasPageDraws(level - 1) || LevelNeedsScratch(level - 1)))
                        {
                            RecordScratchPageStep(renderGraph, pageFrame, scratch, ScratchPageStep.MergeMarked, level,
                                markedLast, false, false);
                            markedLast = -1;
                        }

                        continue;
                    }

                    scratchLevels++;
                    RecordClipmapDraws(renderGraph, cameraData, shadowCullResults, scratch, level, level + 1, true);
                    if (reference.IsValid())
                        RecordTileCopy(renderGraph, scratch, reference, level);
                    RecordScratchPageStep(renderGraph, pageFrame, scratch, ScratchPageStep.Merge, level, level, false, false);
                }

                RecordPageWrites(renderGraph, cameraData, pageFrame, true);
                RecordScratchPageStep(renderGraph, pageFrame, scratch, ScratchPageStep.FinishMerges, -1, -1, false, false);
                _scratchLevels = scratchLevels;
                _scratchFillLevels = fillLevels;
                PublishPagedLevels(shadowFrameData);
                if (_buildPageReference)
                {
                    shadowFrameData.PageReferenceStatics = statics;
                    RecordUnwrapPagedStatics(renderGraph, _profilingSampler, reference, shadowFrameData, clipmapCount);
                    shadowFrameData.PageReferenceAtlas = reference;
                    RecordReferenceCapture(renderGraph, _captureStatics ? statics : reference);
                }
            }

            // GPU-owned page table (SetupGpuPages).
            private LoogaShadowPageMarking _pageMarking;
            private Vector4[] _pageOrigins;
            private LoogaShadowPageTable.LevelKey[] _pageKeys;
            private LoogaShadowPageCheck _pageCheck;
            private bool _marksReadback;
            private bool _kernelTexelLevels;
            private bool _readsDepthAttachment;
            private ScriptableRenderContext _renderContext;
            private List<CommandBuffer> _deferredCulls;

            /// <summary>The source of the shadows on opaque surfaces, or null when the pages draw them.</summary>
            public LoogaSunShadowSource SunSource { get; set; }

            public void SetupGpuPages(
                LoogaShadowPageMarking pageMarking,
                Vector4[] pageOrigins,
                LoogaShadowPageTable.LevelKey[] pageKeys,
                LoogaShadowPageCheck pageCheck,
                bool marksReadback,
                bool kernelTexelLevels,
                bool readsDepthAttachment,
                ScriptableRenderContext renderContext,
                List<CommandBuffer> deferredCulls)
            {
                _pageMarking = pageMarking;
                _pageOrigins = pageOrigins;
                _pageKeys = pageKeys;
                _pageCheck = pageCheck;
                _marksReadback = marksReadback;
                _kernelTexelLevels = kernelTexelLevels;
                _readsDepthAttachment = readsDepthAttachment;
                _renderContext = renderContext;
                _deferredCulls = deferredCulls;
            }

            private static readonly ProfilingSampler AllocateSampler = new("Looga Shadows GPU Pages");

            private sealed class AllocatePassData
            {
                public LoogaShadowPageTable PageTable;
                public LoogaShadowPageTable.CameraState PageFrame;
                public LoogaShadowPageMarking.CameraState Marks;
                public ScriptableRenderContext Context;
                public List<CommandBuffer> Culls;
            }

            // Stage D2 step 4: marks the pages of this frame's receivers, allocates them on the GPU, and executes the
            // recorded culls of the scene's views, which take the page masks of the allocation. Execution order: the
            // render graph's commands up to here, then the culls, then the rest (as the render graph does between its
            // graphics and async compute passes).
            private void RecordGpuAllocate(
                RenderGraph renderGraph,
                ContextContainer frameData,
                UniversalCameraData cameraData,
                LoogaShadowFrameData shadowFrameData,
                LoogaShadowPageTable.CameraState pageFrame)
            {
                UniversalResourceData resourceData = frameData.Get<UniversalResourceData>();
                TextureHandle cameraDepth = resourceData.cameraDepthTexture.IsValid() && !_readsDepthAttachment
                    ? resourceData.cameraDepthTexture
                    : resourceData.activeDepthTexture;
                shadowFrameData.PageMarks = _pageMarking.RecordPass(
                    renderGraph,
                    cameraData,
                    cameraDepth,
                    _settings,
                    _worldToShadow,
                    _clipmapRadii,
                    _pageOrigins,
                    _pageKeys,
                    _pageCheck,
                    _kernelTexelLevels,
                    _marksReadback,
                    SunSource != null);

                using IUnsafeRenderGraphBuilder builder = renderGraph.AddUnsafePass(
                    "Looga Shadows GPU Pages",
                    out AllocatePassData passData,
                    AllocateSampler);
                passData.PageTable = _pageTable;
                passData.PageFrame = pageFrame;
                passData.Marks = shadowFrameData.PageMarks;
                passData.Context = _renderContext;
                passData.Culls = _deferredCulls;
                builder.AllowPassCulling(false);
                builder.AllowGlobalStateModification(true);
                builder.SetRenderFunc(static (AllocatePassData data, UnsafeGraphContext context) =>
                {
                    CommandBuffer cmd = CommandBufferHelpers.GetNativeCommandBuffer(context.cmd);
                    data.PageTable.ExecuteAllocate(cmd, data.PageFrame, data.Marks.Buffer);
                    if (data.Culls.Count == 0)
                        return;

                    data.Context.ExecuteCommandBuffer(cmd);
                    cmd.Clear();
                    foreach (CommandBuffer commands in data.Culls)
                    {
                        data.Context.ExecuteCommandBuffer(commands);
                        CommandBufferPool.Release(commands);
                    }

                    data.Culls.Clear();
                });
            }

            // The counts of the last recorded scratch frame (LastScratchLevels, LastScratchFillLevels).
            private int _scratchLevels;
            private int _scratchFillLevels;
            private GraphicsBuffer _dynamicPageMarks;
            private bool _writesDynamicPages;
            // A registered GPU caster that draws into the views can have casters for the camera of this frame.
            private bool _hasCasterContent;
            // A page caster draws into this frame's static pages (ILoogaShadowPageCaster.DrawShadowPages).
            private bool _hasPageCasterContent;

            public int ScratchLevels => _scratchLevels;
            public int ScratchFillLevels => _scratchFillLevels;

            // marks: null when the level views write no dynamic pages in this frame.
            public void SetupDynamicPageWrites(GraphicsBuffer marks)
            {
                _dynamicPageMarks = marks;
                _writesDynamicPages = marks != null;
            }

            private bool SceneViewDraws(int sceneView)
            {
                return _scene != null && sceneView >= 0 && _sceneCulled[_scene.GetCull(sceneView)] &&
                    _scene.HasDraws(sceneView);
            }

            // True when the level can have dynamic casters that do not write pages: engine casters, other casters of the
            // scene's view (compatibility path) or GPU casters.
            private bool LevelNeedsScratch(int level)
            {
                if (_buildPageReference || _scene == null || !_writesDynamicPages || _sceneLevelViews[level] < 0)
                    return true;

                return _drawsEngineCasters && level < _engineSplitLevels || SceneViewDraws(_sceneLevelViews[level]) ||
                    _hasCasterContent && _levelViews[level] >= 0 ||
                    _hasPageCasterContent && _casterViews.DynamicPageMarks == null;
            }

            private bool LevelHasPageDraws(int level)
            {
                if (_hasPageCasterContent && _casterViews.DynamicPageMarks != null && _levelViews[level] >= 0 &&
                    !_casterViews[_levelViews[level]].WindCached)
                {
                    return true;
                }

                int view = _sceneLevelViews[level];
                return _writesDynamicPages && _scene != null && view >= 0 && _sceneCulled[_scene.GetCull(view)] &&
                    (_scene.HasPageDraws(view, false) || _scene.HasPageDraws(view, true));
            }

            private sealed class EngineProbePassData
            {
                public readonly RendererListHandle[] Lists = new RendererListHandle[MaximumEngineSplitLevels];
                public readonly Vector4[] ShadowBiases = new Vector4[MaximumEngineSplitLevels];
                public Matrix4x4[] ViewMatrices;
                public Matrix4x4[] ProjectionMatrices;
                public int LevelCount;
                public TextureHandle Probe;
                public LoogaShadowPageTable PageTable;
                public LoogaShadowPageTable.CameraState PageFrame;
                public Vector3 LightDirection;
                public Vector3 CameraPosition;
                public Matrix4x4 CameraView;
                public Matrix4x4 CameraProjection;
            }

            private static readonly ProfilingSampler EngineProbeSampler = new("Looga Shadows Engine Probe");
            // The texels of one level in the probe target (2 x 2 levels).
            private const int EngineProbeTile = 1024;
            // The frames that the scratch draws stay after the probe last saw an engine caster.
            private const int EngineCasterFrames = 60;

            // Engine casters (renderers outside the caster scene, for example skinned meshes) need a scratch target of a whole
            // level, with a clear and a scan of the level's pages. Most frames have none near the camera, and the engine does not
            // tell: QueryRendererListStatus has no answer for shadow lists. So each frame draws them into a small probe target,
            // and the page feedback brings back if the probe holds a caster. Without a feedback the levels use the scratch
            // target. A new caster gets its shadow some frames later.
            private static bool NeedsEngineScratch(LoogaShadowPageTable.CameraState pageFrame)
            {
                return pageFrame.Gpu == null || pageFrame.Gpu.FramesSinceEngineCasters < EngineCasterFrames;
            }

            // Draws the dynamic engine casters of the engine split levels into the probe target. Call after BeginMerges, which
            // clears the counter that the probe writes, and before FinishMerges.
            private void RecordEngineProbe(
                RenderGraph renderGraph,
                UniversalCameraData cameraData,
                CullingResults shadowCullResults,
                LoogaShadowPageTable.CameraState pageFrame)
            {
                if (!_hasEngineCasters || pageFrame.Gpu == null)
                    return;

                using IUnsafeRenderGraphBuilder builder = renderGraph.AddUnsafePass(
                    "Looga Shadows Engine Probe",
                    out EngineProbePassData passData,
                    EngineProbeSampler);
                passData.LevelCount = Mathf.Min(_engineSplitLevels, MaximumEngineSplitLevels);
                for (int level = 0; level < passData.LevelCount; level++)
                {
                    passData.Lists[level] = CreateLevelRendererList(renderGraph, shadowCullResults, level,
                        UsesEngineCache(level) ? ShadowObjectsFilter.DynamicOnly : ShadowObjectsFilter.AllObjects);
                    if (passData.Lists[level].IsValid())
                        builder.UseRendererList(passData.Lists[level]);
                    passData.ShadowBiases[level] = GetCasterShadowBias(_clipmapRadii[level].y, _settings);
                }

                passData.Probe = renderGraph.CreateTexture(new TextureDesc(new RenderTextureDescriptor(
                    2 * EngineProbeTile, 2 * EngineProbeTile, RenderTextureFormat.Shadowmap, 32)
                {
                    shadowSamplingMode = ShadowSamplingMode.CompareDepths,
                    msaaSamples = 1,
                    useMipMap = false,
                    autoGenerateMips = false
                })
                {
                    name = "Looga Virtual Shadow Engine Probe",
                    clearBuffer = false,
                    filterMode = FilterMode.Point,
                    wrapMode = TextureWrapMode.Clamp
                });
                builder.UseTexture(passData.Probe, AccessFlags.ReadWrite);
                passData.ViewMatrices = _viewMatrices;
                passData.ProjectionMatrices = _projectionMatrices;
                passData.PageTable = _pageTable;
                passData.PageFrame = pageFrame;
                passData.LightDirection = -_mainLight.light.transform.forward.normalized;
                passData.CameraPosition = cameraData.worldSpaceCameraPos;
                passData.CameraView = cameraData.GetViewMatrix();
                passData.CameraProjection = cameraData.GetProjectionMatrix();
                builder.AllowPassCulling(false);
                builder.AllowGlobalStateModification(true);
                builder.SetRenderFunc(static (EngineProbePassData data, UnsafeGraphContext context) =>
                {
                    CommandBuffer cmd = CommandBufferHelpers.GetNativeCommandBuffer(context.cmd);
                    Vector3 direction = data.LightDirection;
                    cmd.SetRenderTarget(data.Probe, RenderBufferLoadAction.DontCare, RenderBufferStoreAction.Store);
                    cmd.ClearRenderTarget(RTClearFlags.Depth, Color.clear, 1f, 0);
                    cmd.SetGlobalVector(WorldSpaceCameraPosition, data.CameraPosition);
                    cmd.SetGlobalVector(LightDirection, new Vector4(direction.x, direction.y, direction.z, 0f));
                    cmd.SetGlobalVector(LightPosition, new Vector4(-direction.x, -direction.y, -direction.z, 0f));
                    cmd.SetKeyword(LoogaShadowShaderIds.CastingPunctualLightShadow, false);
                    for (int level = 0; level < data.LevelCount; level++)
                    {
                        if (!data.Lists[level].IsValid())
                            continue;

                        cmd.SetViewport(new Rect((level & 1) * EngineProbeTile, (level >> 1) * EngineProbeTile,
                            EngineProbeTile, EngineProbeTile));
                        cmd.SetGlobalVector(ShadowBias, data.ShadowBiases[level]);
                        cmd.SetViewProjectionMatrices(data.ViewMatrices[level], data.ProjectionMatrices[level]);
                        cmd.SetGlobalMatrix(InverseViewMatrix, data.ViewMatrices[level].inverse);
                        cmd.DrawRendererList(data.Lists[level]);
                    }

                    cmd.SetViewProjectionMatrices(data.CameraView, data.CameraProjection);
                    cmd.SetGlobalMatrix(InverseViewMatrix, data.CameraView.inverse);
                    data.PageTable.ProbeEngineCasters(cmd, data.PageFrame, (RTHandle)data.Probe, 2 * EngineProbeTile);
                });
            }

            // True when the level's fill rects have static casters that do not write pages (as LevelNeedsScratch).
            private bool FillNeedsScratch(int level)
            {
                LoogaShadowCasterCache.Level entry = _cachedLevels[level];
                if (_buildPageReference || _scene == null || _sceneExposedViews == null || entry == null ||
                    _hasEngineCasters && HasStaticSplit(level))
                {
                    return true;
                }

                for (int rect = 0; rect < entry.ExposedCount; rect++)
                {
                    int slot = level * LoogaShadowCasterCache.MaximumExposedRects + rect;
                    if (_sceneExposedViews[slot] < 0 || SceneViewDraws(_sceneExposedViews[slot]) ||
                        _hasCasterContent && _exposedViews[slot] >= 0)
                    {
                        return true;
                    }
                }

                return false;
            }

            private sealed class ReferenceCapturePassData
            {
                public TextureHandle Source;
                public TextureHandle Target;
                public int Width;
            }

            public void SetupReferenceCapture(RenderTexture capture, bool statics)
            {
                _captureStatics = statics;
                if (capture == _referenceCaptureTexture)
                    return;

                _referenceCaptureHandle?.Release();
                _referenceCaptureHandle = capture != null ? RTHandles.Alloc(capture) : null;
                _referenceCaptureTexture = capture;
            }

            // Diagnostics: copies the page check's reference atlas into PageReferenceCapture.
            private void RecordReferenceCapture(RenderGraph renderGraph, TextureHandle reference)
            {
                if (_referenceCaptureHandle == null || _referenceCaptureTexture == null || !reference.IsValid() ||
                    _referenceCaptureTexture.width != _settings.AtlasResolution)
                {
                    return;
                }

                using IUnsafeRenderGraphBuilder builder = renderGraph.AddUnsafePass(
                    "Looga Shadows Page Reference Capture",
                    out ReferenceCapturePassData passData,
                    _profilingSampler);
                passData.Source = reference;
                passData.Width = _settings.AtlasResolution;
                passData.Target = renderGraph.ImportTexture(_referenceCaptureHandle);
                builder.UseTexture(passData.Source, AccessFlags.Read);
                builder.UseTexture(passData.Target, AccessFlags.Write);
                builder.AllowPassCulling(false);
                builder.SetRenderFunc(static (ReferenceCapturePassData data, UnsafeGraphContext context) =>
                {
                    CommandBuffer cmd = CommandBufferHelpers.GetNativeCommandBuffer(context.cmd);
                    // A reference taller than the atlas (more than 4 levels): the capture keeps levels 0 to 3.
                    cmd.CopyTexture(data.Source, 0, 0, 0, 0, data.Width, data.Width, data.Target, 0, 0, 0, 0);
                });
            }

            private sealed class ScenePagePassData
            {
                // Per list: the level (one list per level, cull and side), or -1 for a merged list (one per cull and side).
                public const int MaximumCulls = LoogaShadowCasterScene.MaximumViews / LoogaShadowCasterScene.ViewsPerCull;
                public const int MaximumLists = (MaximumClipmapCount + 1) * MaximumCulls * 2;
                public readonly RendererListHandle[] Lists = new RendererListHandle[MaximumLists];
                public readonly int[] Levels = new int[MaximumLists];
                public readonly Matrix4x4[] ViewMatrices = new Matrix4x4[MaximumClipmapCount];
                public readonly Matrix4x4[] ProjectionMatrices = new Matrix4x4[MaximumClipmapCount];
                public readonly Vector4[] ShadowBiases = new Vector4[MaximumClipmapCount];
                public readonly Matrix4x4[] ViewProjections = new Matrix4x4[MaximumClipmapCount];
                public readonly Vector4[] LevelValues = new Vector4[MaximumClipmapCount];
                public int ListCount;
                public int FirstLevel;
                // The static pass also lets the page casters draw (ILoogaShadowPageCaster).
                public bool PageCasters;
                public LoogaShadowPageTable PageTable;
                public LoogaShadowPageTable.CameraState PageFrame;
                public bool Dynamic;
                public RTHandle Target;
                public int TileResolution;
                public Vector3 LightDirection;
                public Vector3 CameraPosition;
                public Matrix4x4 CameraView;
                public Matrix4x4 CameraProjection;
            }

            // The raster of the page writes needs a target of the tile's size. It stays empty (no color, no depth).
            private RTHandle _pageWriteTarget;

            private RTHandle EnsurePageWriteTarget(int resolution)
            {
                if (_pageWriteTarget == null || _pageWriteTarget.rt == null || _pageWriteTarget.rt.width != resolution)
                {
                    _pageWriteTarget?.Release();
                    _pageWriteTarget = RTHandles.Alloc(resolution, resolution, GraphicsFormat.R8_UNorm,
                        name: "Looga Shadows Page Write Target");
                }

                return _pageWriteTarget;
            }

            private static readonly ProfilingSampler ScenePageWriteSampler = new("Looga Shadows Scene Page Writes");
            private static readonly ProfilingSampler DynamicPageWriteSampler = new("Looga Shadows Dynamic Page Writes");
            private static readonly int PageWriteViewProjectionsId =
                Shader.PropertyToID("_LoogaPageWriteViewProjections");
            private static readonly int PageWriteLevelValuesId = Shader.PropertyToID("_LoogaPageWriteLevelValues");
            private static readonly int PageWriteLevelBitsId = Shader.PropertyToID("_LoogaPageWriteLevelBits");
            private static readonly int PageWriteLevelId = Shader.PropertyToID("_LoogaPageWriteLevel");
            private static readonly int PageWriteDepthBiasId = Shader.PropertyToID("_LoogaPageWriteDepthBias");

            // The page write draws (LoogaShadowPages passes) of the scene's views. Static (stage D2 step 2): the fill
            // rects of the paged levels, into the static pages that the copies of this frame refilled (the lookup holds
            // only those pages). Dynamic (step 3): the level views, into the dynamic pages that the merges of this frame
            // made. Each draw has the level's view and projection over the tile, as the scratch draw. The views of a
            // level share one renderer list per cull and side (2b: each list costs CPU to prepare).
            // Merged draws (step 4f2) have one list per cull and side for all levels.
            private readonly uint[] _scenePageLayers = new uint[ScenePagePassData.MaximumCulls * 2];
            private readonly bool[] _mergedPageLists = new bool[ScenePagePassData.MaximumCulls * 2];
            private void RecordPageWrites(
                RenderGraph renderGraph,
                UniversalCameraData cameraData,
                LoogaShadowPageTable.CameraState pageFrame,
                bool dynamic)
            {
                // The page casters (ILoogaShadowPageCaster) draw their static casters in the static pass.
                // The dynamic casters of the level views go into the dynamic pages when the frame has their marks.
                bool pageCasters = _hasPageCasterContent && (!dynamic || _casterViews.DynamicPageMarks != null);
                bool sceneViews = _scene != null && _sceneExposedViews != null;
                if (!sceneViews && !pageCasters || dynamic && !_writesDynamicPages)
                    return;

                using IUnsafeRenderGraphBuilder builder = renderGraph.AddUnsafePass(
                    dynamic ? "Looga Shadows Dynamic Page Writes" : "Looga Shadows Scene Page Writes",
                    out ScenePagePassData passData,
                    dynamic ? DynamicPageWriteSampler : ScenePageWriteSampler);
                passData.ListCount = 0;
                passData.PageCasters = pageCasters;
                passData.Dynamic = dynamic;
                passData.FirstLevel = -1;
                System.Array.Clear(_mergedPageLists, 0, _mergedPageLists.Length);
                for (int level = 0; level < _settings.ClipmapCount; level++)
                {
                    LoogaShadowCasterCache.Level entry = _cachedLevels[level];
                    if (entry == null || !IsPaged(level))
                        continue;

                    if (passData.FirstLevel < 0)
                        passData.FirstLevel = level;
                    passData.ViewMatrices[level] = _viewMatrices[level];
                    passData.ProjectionMatrices[level] = _projectionMatrices[level];
                    passData.ShadowBiases[level] = GetCasterShadowBias(_clipmapRadii[level].y, _settings);
                    if (!sceneViews)
                        continue;

                    System.Array.Clear(_scenePageLayers, 0, _scenePageLayers.Length);
                    int views = dynamic ? 1 : entry.ExposedCount;
                    for (int rect = 0; rect < views; rect++)
                    {
                        int sceneView = dynamic
                            ? _sceneLevelViews[level]
                            : _sceneExposedViews[level * LoogaShadowCasterCache.MaximumExposedRects + rect];
                        if (sceneView < 0)
                            continue;

                        int cull = _scene.GetCull(sceneView);
                        if (cull >= ScenePagePassData.MaximumCulls || !_sceneCulled[cull])
                            continue;

                        for (int side = 0; side < 2; side++)
                        {
                            if (_scene.HasMergedPageDraws(sceneView, side == 1))
                                _mergedPageLists[cull * 2 + side] = true;
                            if (_scene.HasSeparatePageDraws(sceneView, side == 1))
                                _scenePageLayers[cull * 2 + side] |= 1u << _scene.GetBatchLayer(sceneView, side == 1);
                        }
                    }

                    for (int slot = 0; slot < _scenePageLayers.Length; slot++)
                    {
                        if (_scenePageLayers[slot] == 0 || passData.ListCount >= ScenePagePassData.MaximumLists)
                            continue;

                        int cull = slot / 2;
                        RendererListHandle list = renderGraph.CreateRendererList(_scene.GetRendererListParams(
                            _sceneCulls[cull], cull, _scenePageLayers[slot], slot % 2 == 1, true));
                        builder.UseRendererList(list);
                        int index = passData.ListCount++;
                        passData.Lists[index] = list;
                        passData.Levels[index] = level;
                    }
                }

                // The casters of all levels in one list per cull and side.
                for (int slot = 0; slot < _mergedPageLists.Length; slot++)
                {
                    if (!_mergedPageLists[slot] || passData.ListCount >= ScenePagePassData.MaximumLists)
                        continue;

                    int cull = slot / 2;
                    RendererListHandle list = renderGraph.CreateRendererList(
                        _scene.GetMergedListParams(_sceneCulls[cull], cull, !dynamic, slot % 2 == 1));
                    builder.UseRendererList(list);
                    int index = passData.ListCount++;
                    passData.Lists[index] = list;
                    passData.Levels[index] = -1;
                }

                passData.PageTable = _pageTable;
                passData.PageFrame = pageFrame;
                passData.TileResolution = _settings.TileResolution;
                passData.LightDirection = -_mainLight.light.transform.forward.normalized;
                passData.CameraPosition = cameraData.worldSpaceCameraPos;
                passData.CameraView = cameraData.GetViewMatrix();
                passData.CameraProjection = cameraData.GetProjectionMatrix();
                passData.Target = EnsurePageWriteTarget(_settings.TileResolution);
                builder.AllowPassCulling(false);
                builder.AllowGlobalStateModification(true);
                builder.SetRenderFunc(static (ScenePagePassData data, UnsafeGraphContext context) =>
                {
                    if (data.ListCount == 0 && !data.PageCasters)
                        return;

                    CommandBuffer cmd = CommandBufferHelpers.GetNativeCommandBuffer(context.cmd);
                    cmd.SetRenderTarget(data.Target, RenderBufferLoadAction.DontCare, RenderBufferStoreAction.DontCare);
                    if (data.Dynamic)
                        LoogaShadowPageTable.BeginDynamicPageWrites(cmd, data.PageFrame);
                    else
                        data.PageTable.BeginPageWrites(cmd, data.PageFrame);
                    Vector3 direction = data.LightDirection;
                    cmd.SetGlobalVector(WorldSpaceCameraPosition, data.CameraPosition);
                    cmd.SetGlobalVector(LightDirection, new Vector4(direction.x, direction.y, direction.z, 0f));
                    cmd.SetGlobalVector(LightPosition, new Vector4(-direction.x, -direction.y, -direction.z, 0f));
                    cmd.SetKeyword(LoogaShadowShaderIds.CastingPunctualLightShadow, false);
                    // The pages take no hardware depth bias: the pixel shader adds the bias of the hardware raster.
                    cmd.SetGlobalDepthBias(0f, 0f);
                    cmd.SetGlobalVector(PageWriteDepthBiasId, new Vector4(1f, CasterSlopeBias, 0f, 0f));
                    cmd.SetViewport(new Rect(0f, 0f, data.TileResolution, data.TileResolution));
                    for (int index = 0; index < MaximumClipmapCount; index++)
                    {
                        data.ViewProjections[index] = MultiplyAsUnity(
                            GL.GetGPUProjectionMatrix(data.ProjectionMatrices[index], true), data.ViewMatrices[index]);
                        Vector4 window = LoogaShadowPageTable.GetWriteWindow(data.PageFrame, index);
                        data.LevelValues[index] = new Vector4(data.ShadowBiases[index].x, data.ShadowBiases[index].y,
                            window.x, window.y);
                    }

                    cmd.SetGlobalMatrixArray(PageWriteViewProjectionsId, data.ViewProjections);
                    cmd.SetGlobalVectorArray(PageWriteLevelValuesId, data.LevelValues);
                    int listLevel = -2;
                    for (int index = 0; index < data.ListCount; index++)
                    {
                        if (data.Levels[index] != listLevel)
                        {
                            listLevel = data.Levels[index];
                            bool merged = listLevel < 0;
                            cmd.SetGlobalInteger(PageWriteLevelBitsId, merged ? 1 : 0);
                            // A merged draw takes only the light's rotation from the view, which all levels share.
                            int level = merged ? data.FirstLevel : listLevel;
                            cmd.SetGlobalVector(ShadowBias, data.ShadowBiases[level]);
                            cmd.SetGlobalInteger(PageWriteLevelId, level);
                            cmd.SetViewProjectionMatrices(data.ViewMatrices[level], data.ProjectionMatrices[level]);
                            cmd.SetGlobalMatrix(InverseViewMatrix, data.ViewMatrices[level].inverse);
                        }

                        cmd.DrawRendererList(data.Lists[index]);
                    }

                    if (data.PageCasters)
                    {
                        cmd.SetGlobalInteger(PageWriteLevelBitsId, 0);
                        data.PageTable.DrawPageCasters(cmd, data.PageFrame, data.Dynamic);
                    }

                    LoogaShadowPageTable.EndPageWrites(cmd);
                    cmd.SetViewProjectionMatrices(data.CameraView, data.CameraProjection);
                    cmd.SetGlobalMatrix(InverseViewMatrix, data.CameraView.inverse);
                });
            }

            // The bits of unity_MatrixVP after SetViewProjectionMatrices: the engine adds the products in pairs.
            private static Matrix4x4 MultiplyAsUnity(in Matrix4x4 left, in Matrix4x4 right)
            {
                Matrix4x4 result = default;
                for (int row = 0; row < 4; row++)
                {
                    for (int column = 0; column < 4; column++)
                    {
                        float first = (float)(left[row, 0] * right[0, column]) + (float)(left[row, 1] * right[1, column]);
                        float second = (float)(left[row, 2] * right[2, column]) + (float)(left[row, 3] * right[3, column]);
                        result[row, column] = (float)first + (float)second;
                    }
                }

                return result;
            }

            // One page step of a scratch frame (LoogaShadowPageTable: ExecuteLevelCopies, BeginMerges, MergeLevel,
            // MergeMarkedLevels of level to lastLevel, FinishMerges).
            private void RecordScratchPageStep(
                RenderGraph renderGraph,
                LoogaShadowPageTable.CameraState pageFrame,
                TextureHandle scratch,
                ScratchPageStep step,
                int level,
                int lastLevel,
                bool upload,
                bool clear)
            {
                using IUnsafeRenderGraphBuilder builder = renderGraph.AddUnsafePass(
                    step == ScratchPageStep.Copy ? "Looga Shadows Page Copy" : "Looga Shadows Page Merge",
                    out ScratchPagePassData passData,
                    _profilingSampler);
                passData.PageTable = _pageTable;
                passData.PageFrame = pageFrame;
                passData.Scratch = scratch;
                passData.AtlasSize = new Vector4(
                    _settings.AtlasResolution,
                    1f / _settings.AtlasResolution,
                    _settings.TileResolution,
                    1f / _settings.TileResolution);
                passData.Step = step;
                passData.Level = level;
                passData.LastLevel = lastLevel;
                passData.Upload = upload;
                passData.Clear = clear;
                passData.Marks = _writesDynamicPages ? _dynamicPageMarks : null;
                if (step == ScratchPageStep.Copy && !clear || step == ScratchPageStep.Merge)
                    builder.UseTexture(scratch, AccessFlags.Read);
                builder.AllowPassCulling(false);
                builder.AllowGlobalStateModification(true);
                builder.SetRenderFunc(static (ScratchPagePassData data, UnsafeGraphContext context) =>
                {
                    CommandBuffer cmd = CommandBufferHelpers.GetNativeCommandBuffer(context.cmd);
                    switch (data.Step)
                    {
                        case ScratchPageStep.Copy:
                            data.PageTable.ExecuteLevelCopies(cmd, data.PageFrame, data.AtlasSize,
                                data.Clear ? new RenderTargetIdentifier(Texture2D.blackTexture)
                                    : new RenderTargetIdentifier(((RTHandle)data.Scratch).rt), data.Level, data.Upload,
                                data.Clear);
                            break;
                        case ScratchPageStep.BeginMerges:
                            data.PageTable.BeginMerges(cmd, data.PageFrame);
                            break;
                        case ScratchPageStep.Merge:
                            data.PageTable.MergeLevel(cmd, data.PageFrame, data.AtlasSize, (RTHandle)data.Scratch,
                                data.Level, data.Marks);
                            break;
                        case ScratchPageStep.MergeMarked:
                            data.PageTable.MergeMarkedLevels(cmd, data.PageFrame, data.AtlasSize, Texture2D.blackTexture,
                                data.Level, data.LastLevel, data.Marks);
                            break;
                        case ScratchPageStep.FinishMerges:
                            // The next frame's Instancing culls mark again.
                            if (data.Marks != null)
                                cmd.SetBufferData(data.Marks, NoDynamicPageMarks);
                            data.PageTable.FinishMerges(cmd, data.PageFrame);
                            data.PageTable.BindPages(cmd, data.PageFrame);
                            break;
                    }
                });
            }

            // Page check of a scratch frame: copies the scratch target into the level's tile of a reference atlas.
            private void RecordTileCopy(RenderGraph renderGraph, TextureHandle scratch, TextureHandle atlas, int level)
            {
                using IRasterRenderGraphBuilder builder = renderGraph.AddRasterRenderPass(
                    "Looga Shadows Page Check Tile Copy",
                    out TileCopyPassData passData,
                    _profilingSampler);
                int tileResolution = _settings.TileResolution;
                passData.Source = scratch;
                passData.Material = _casterCacheMaterial;
                passData.PropertyBlock ??= new MaterialPropertyBlock();
                passData.TileResolution = tileResolution;
                passData.Viewport = new Rect((level & 1) * tileResolution, (level >> 1) * tileResolution,
                    tileResolution, tileResolution);
                builder.UseTexture(scratch, AccessFlags.Read);
                builder.SetRenderAttachmentDepth(atlas, AccessFlags.ReadWrite);
                builder.AllowPassCulling(false);
                builder.SetRenderFunc(static (TileCopyPassData data, RasterGraphContext context) =>
                {
                    context.cmd.SetViewport(data.Viewport);
                    data.PropertyBlock.SetTexture(CasterCacheId, data.Source);
                    data.PropertyBlock.SetVector(CasterCacheOffsetId, new Vector4(0f, 0f, data.TileResolution, 0f));
                    data.PropertyBlock.SetVector(CasterCacheTileId, Vector4.zero);
                    context.cmd.DrawProcedural(
                        Matrix4x4.identity,
                        data.Material,
                        CacheUnwrapShaderPass,
                        MeshTopology.Triangles,
                        3,
                        1,
                        data.PropertyBlock);
                });
            }

            private sealed class PageCopyPassData
            {
                public LoogaShadowPageTable PageTable;
                public LoogaShadowPageTable.CameraState PageFrame;
                public TextureHandle Atlas;
                public TextureHandle Statics;
                public Vector4 AtlasSize;
            }

            // Copies the static casters that the paged levels drew into their atlas tiles into the pages, before the
            // tiles are cleared for the other casters. A page check frame also keeps a copy of the atlas (the reference's
            // static casters).
            private void RecordPageCopies(
                RenderGraph renderGraph,
                UniversalCameraData cameraData,
                TextureHandle atlas,
                RenderTextureDescriptor descriptor,
                LoogaShadowFrameData shadowFrameData)
            {
                if (_pageTable == null ||
                    !_pageTable.TryGetPrepared(cameraData.camera, out LoogaShadowPageTable.CameraState pageFrame))
                    return;

                using IUnsafeRenderGraphBuilder builder = renderGraph.AddUnsafePass(
                    "Looga Shadows Page Copy",
                    out PageCopyPassData passData,
                    _profilingSampler);
                passData.PageTable = _pageTable;
                passData.PageFrame = pageFrame;
                passData.Atlas = atlas;
                passData.AtlasSize = new Vector4(
                    _settings.AtlasResolution,
                    1f / _settings.AtlasResolution,
                    _settings.TileResolution,
                    1f / _settings.TileResolution);
                passData.Statics = TextureHandle.nullHandle;
                if (_buildPageReference)
                {
                    passData.Statics = renderGraph.CreateTexture(new TextureDesc(descriptor)
                    {
                        name = "Looga Virtual Shadow Page Check Statics",
                        clearBuffer = false,
                        filterMode = FilterMode.Point,
                        wrapMode = TextureWrapMode.Clamp
                    });
                    builder.UseTexture(passData.Statics, AccessFlags.Write);
                    shadowFrameData.PageReferenceStatics = passData.Statics;
                }

                builder.UseTexture(atlas, AccessFlags.Read);
                builder.AllowPassCulling(false);
                builder.SetRenderFunc(static (PageCopyPassData data, UnsafeGraphContext context) =>
                {
                    CommandBuffer cmd = CommandBufferHelpers.GetNativeCommandBuffer(context.cmd);
                    data.PageTable.ExecuteCopies(cmd, data.PageFrame, data.AtlasSize, (RTHandle)data.Atlas);
                    if (data.Statics.IsValid())
                        cmd.CopyTexture((RTHandle)data.Atlas, (RTHandle)data.Statics);
                });
            }

            private sealed class PageReferenceCopyData
            {
                public TextureHandle Source;
                public TextureHandle Destination;
            }

            private void PublishPagedLevels(LoogaShadowFrameData shadowFrameData)
            {
                shadowFrameData.CacheMaterial = _casterCacheMaterial;
                shadowFrameData.TileResolution = _settings.TileResolution;
                for (int level = 0; level < _settings.ClipmapCount; level++)
                {
                    if (!IsPaged(level))
                        continue;

                    shadowFrameData.PagedLevels[level] = true;
                    shadowFrameData.HasPagedLevels = true;
                }
            }

            // The atlas as the clipmap path draws it: a copy of this frame's atlas with the static casters of the paged levels
            // unwrapped under its casters. Only the gate PagesVersusClipmaps reads it.
            private TextureHandle RecordPageReferenceAtlas(
                RenderGraph renderGraph,
                TextureHandle atlas,
                RenderTextureDescriptor descriptor,
                LoogaShadowFrameData shadowFrameData)
            {
                TextureHandle reference = renderGraph.CreateTexture(new TextureDesc(descriptor)
                {
                    name = "Looga Virtual Shadow Page Check Atlas",
                    clearBuffer = false,
                    filterMode = FilterMode.Bilinear,
                    wrapMode = TextureWrapMode.Clamp
                });
                using (IUnsafeRenderGraphBuilder builder = renderGraph.AddUnsafePass(
                           "Looga Shadows Page Check Atlas Copy",
                           out PageReferenceCopyData passData,
                           _profilingSampler))
                {
                    passData.Source = atlas;
                    passData.Destination = reference;
                    builder.UseTexture(atlas, AccessFlags.Read);
                    builder.UseTexture(reference, AccessFlags.Write);
                    builder.AllowPassCulling(false);
                    builder.SetRenderFunc(static (PageReferenceCopyData data, UnsafeGraphContext context) =>
                        context.cmd.CopyTexture(data.Source, data.Destination));
                }

                RecordUnwrapPagedStatics(
                    renderGraph,
                    _profilingSampler,
                    reference,
                    shadowFrameData,
                    _settings.ClipmapCount);
                return reference;
            }

            private sealed class CachePassData
            {
                // A rect of a level crosses the cache's wrap seams in at most two places, so it draws in up to
                // four pieces, each with the projection of its part of the level. A renderer list executes once,
                // so each piece has its own list of the rect's split. The rects are the exposed rects and the owed
                // rects that get a split this frame.
                public const int MaximumPieces =
                    (LoogaShadowCasterCache.MaximumExposedRects + LoogaShadowCasterCache.MaximumDebtRects) * 4;
                public readonly RendererListHandle[] RendererLists = new RendererListHandle[MaximumPieces];
                public readonly Rect[] Viewports = new Rect[MaximumPieces];
                public readonly Matrix4x4[] Projections = new Matrix4x4[MaximumPieces];
                // A paged level's piece draws with the level's projection over the whole tile, clipped to its rect, so
                // its raster is the same as the level's draws. Width 0: no scissor (a piece projection).
                public readonly Rect[] Scissors = new Rect[MaximumPieces];

                // An exposed rect is cleared and takes the GPU-driven casters. An owed rect takes only engine casters.
                public readonly bool[] Clears = new bool[MaximumPieces];
                public readonly bool[] HasRendererList = new bool[MaximumPieces];
                public readonly SceneLists[] SceneLists = new SceneLists[MaximumPieces];
                public readonly int[] CasterViews = new int[MaximumPieces];
                public LoogaShadowCasterViews Views;
                public int PieceCount;
                // A scratch frame's page check clears the whole target first (the reference copies whole tiles).
                public bool ClearTarget;
                public Rect TargetViewport;
                public Matrix4x4 View;
                public Vector4 ShadowBias;
                public Material Material;
                public Vector3 LightDirection;
                public Vector3 CameraPosition;
                public Matrix4x4 CameraView;
                public Matrix4x4 CameraProjection;
            }

            // Redraws the exposed rects of each cached level into its cache, and marks what the caches hold. A paged level
            // has no cache: its rects draw into its tile of the atlas, which ExecuteCopies then copies into the pages.
            private void RecordCasterCaches(
                RenderGraph renderGraph,
                UniversalCameraData cameraData,
                CullingResults shadowCullResults,
                TextureHandle atlas)
            {
                for (int level = 0; level < MaximumClipmapCount; level++)
                {
                    _cacheHandles[level] = TextureHandle.nullHandle;
                    if (level >= _settings.ClipmapCount || !UsesCache(level))
                        continue;

                    var tileOrigin = new Vector2((level & 1) * _settings.TileResolution,
                        (level >> 1) * _settings.TileResolution);
                    RecordCasterCache(renderGraph, cameraData, shadowCullResults, level, atlas, tileOrigin, false);
                }
            }

            // The cache pass of one cached level. A paged level draws into pagedTarget with level texel (0, 0) at
            // pagedOrigin (its atlas tile, or the scratch target); clearTarget first clears the whole tile there.
            private void RecordCasterCache(
                RenderGraph renderGraph,
                UniversalCameraData cameraData,
                CullingResults shadowCullResults,
                int level,
                TextureHandle pagedTarget,
                Vector2 pagedOrigin,
                bool clearTarget)
            {
                LoogaShadowCasterCache.Level entry = _cachedLevels[level];
                _cacheHandles[level] = IsPaged(level) ? pagedTarget : renderGraph.ImportTexture(entry.Texture);
                if (entry.ExposedCount == 0 && !HasStaticSplit(level) && !clearTarget)
                {
                    LoogaShadowCasterCache.Commit(entry);
                    return;
                }

                using IRasterRenderGraphBuilder builder = renderGraph.AddRasterRenderPass(
                    "Looga Shadows Cache Static Casters",
                    out CachePassData passData,
                    _profilingSampler);
                passData.PieceCount = 0;
                passData.Views = HasCasterViews ? _casterViews : null;
                passData.ClearTarget = clearTarget;
                passData.TargetViewport = new Rect(pagedOrigin.x, pagedOrigin.y, _settings.TileResolution,
                    _settings.TileResolution);
                // An owed rect draws its engine casters over the static casters that the cache holds. A paged
                // level's tile holds no static casters (it is scratch space with old content), so its owed rects
                // are cleared first and drawn before the fill rects, which clear and draw their own texels. In a
                // page check frame the fill rects cover every allocated page, so the owed rects draw over them.
                bool paged = IsPaged(level) && !_buildPageReference;
                if (paged)
                {
                    AddOwedCacheRects(renderGraph, builder, passData, shadowCullResults, entry, level, true,
                        pagedOrigin);
                }

                for (int rect = 0; rect < entry.ExposedCount; rect++)
                {
                    int view = _exposedViews[level * LoogaShadowCasterCache.MaximumExposedRects + rect];
                    int sceneView = _sceneExposedViews?[level * LoogaShadowCasterCache.MaximumExposedRects + rect] ?? -1;
                    AddCacheRect(renderGraph, builder, passData, shadowCullResults, entry, level,
                        entry.Exposed[rect], FindStaticSplit(level, rect), true, view, sceneView, pagedOrigin);
                }

                if (!paged)
                {
                    AddOwedCacheRects(renderGraph, builder, passData, shadowCullResults, entry, level, false,
                        pagedOrigin);
                }

                passData.View = _viewMatrices[level];
                passData.ShadowBias = GetCasterShadowBias(_clipmapRadii[level].y, _settings);
                passData.Material = _casterCacheMaterial;
                passData.LightDirection = -_mainLight.light.transform.forward.normalized;
                passData.CameraPosition = cameraData.worldSpaceCameraPos;
                passData.CameraView = cameraData.GetViewMatrix();
                passData.CameraProjection = cameraData.GetProjectionMatrix();
                builder.SetRenderAttachmentDepth(_cacheHandles[level], AccessFlags.ReadWrite);
                builder.AllowGlobalStateModification(true);
                builder.SetRenderFunc(static (CachePassData data, RasterGraphContext context) =>
                {
                    Vector3 direction = data.LightDirection;
                    context.cmd.SetGlobalVector(WorldSpaceCameraPosition, data.CameraPosition);
                    context.cmd.SetGlobalVector(LightDirection, new Vector4(direction.x, direction.y, direction.z, 0f));
                    context.cmd.SetGlobalVector(LightPosition, new Vector4(-direction.x, -direction.y, -direction.z, 0f));
                    context.cmd.SetKeyword(LoogaShadowShaderIds.CastingPunctualLightShadow, false);
                    context.cmd.SetGlobalVector(ShadowBias, data.ShadowBias);
                    if (data.ClearTarget)
                    {
                        context.cmd.SetViewport(data.TargetViewport);
                        context.cmd.SetGlobalDepthBias(0f, 0f);
                        context.cmd.DrawProcedural(
                            Matrix4x4.identity,
                            data.Material,
                            CacheClearShaderPass,
                            MeshTopology.Triangles,
                            3);
                    }

                    for (int piece = 0; piece < data.PieceCount; piece++)
                    {
                        context.cmd.SetViewport(data.Viewports[piece]);
                        if (data.Scissors[piece].width > 0f)
                            context.cmd.EnableScissorRect(data.Scissors[piece]);
                        else
                            context.cmd.DisableScissorRect();
                        if (data.Clears[piece])
                        {
                            context.cmd.SetGlobalDepthBias(0f, 0f);
                            context.cmd.DrawProcedural(
                                Matrix4x4.identity,
                                data.Material,
                                CacheClearShaderPass,
                                MeshTopology.Triangles,
                                3);
                        }

                        context.cmd.SetGlobalDepthBias(1f, CasterSlopeBias);
                        SetViewMatrices(context.cmd, data.View, data.Projections[piece]);
                        if (data.HasRendererList[piece])
                            context.cmd.DrawRendererList(data.RendererLists[piece]);
                        DrawSceneLists(context.cmd, data.SceneLists[piece]);

                        if (data.Views != null)
                            DrawCasters(context.cmd, data.Views, data.CasterViews[piece]);
                    }
                    context.cmd.DisableScissorRect();
                    context.cmd.SetGlobalDepthBias(0f, 0f);
                    SetViewMatrices(context.cmd, data.CameraView, data.CameraProjection);
                });
                LoogaShadowCasterCache.Commit(entry);
            }

            // The owed rects of a level that get their engine casters this frame (static splits without an exposed rect).
            private void AddOwedCacheRects(
                RenderGraph renderGraph,
                IRasterRenderGraphBuilder builder,
                CachePassData passData,
                CullingResults shadowCullResults,
                LoogaShadowCasterCache.Level entry,
                int level,
                bool clear,
                Vector2 pagedOrigin)
            {
                for (int split = 0; split < _staticSplitCount; split++)
                {
                    if (_staticSplitLevels[split] == level && _staticSplitExposed[split] < 0)
                    {
                        AddCacheRect(renderGraph, builder, passData, shadowCullResults, entry, level,
                            _staticSplitRects[split], split, clear, -1, -1, pagedOrigin);
                    }
                }
            }

            private bool HasStaticSplit(int level)
            {
                for (int split = 0; split < _staticSplitCount; split++)
                {
                    if (_staticSplitLevels[split] == level)
                        return true;
                }

                return false;
            }

            // The static split that draws the engine casters of an exposed rect, or -1 when the cache owes them.
            private int FindStaticSplit(int level, int exposed)
            {
                for (int split = 0; split < _staticSplitCount; split++)
                {
                    if (_staticSplitLevels[split] == level && _staticSplitExposed[split] == exposed)
                        return split;
                }

                return -1;
            }

            // Adds the pieces of a rect of a cached level. Split is the static split of its engine casters, or -1.
            private void AddCacheRect(
                RenderGraph renderGraph,
                IRasterRenderGraphBuilder builder,
                CachePassData passData,
                CullingResults shadowCullResults,
                LoogaShadowCasterCache.Level entry,
                int level,
                RectInt rect,
                int split,
                bool clear,
                int casterView,
                int sceneView,
                Vector2 pagedOrigin)
            {
                int firstPiece = passData.PieceCount;
                AddCachePieces(
                    passData,
                    rect,
                    entry.WrapOffset,
                    _settings.TileResolution,
                    _clipmapRadii[level].x,
                    _settings.DepthRange);
                // A paged level draws into its atlas tile or the scratch target (its wrap offset is zero, so the rect
                // is one piece).
                bool paged = IsPaged(level);
                Vector2 tileOrigin = paged ? pagedOrigin : Vector2.zero;
                for (int piece = firstPiece; piece < passData.PieceCount; piece++)
                {
                    passData.Viewports[piece].position += tileOrigin;
                    passData.Scissors[piece] = Rect.zero;
                    if (paged)
                    {
                        passData.Scissors[piece] = passData.Viewports[piece];
                        passData.Viewports[piece] = new Rect(tileOrigin.x, tileOrigin.y, _settings.TileResolution,
                            _settings.TileResolution);
                        passData.Projections[piece] = _projectionMatrices[level];
                    }

                    passData.Clears[piece] = clear;
                    passData.CasterViews[piece] = casterView;
                    // A renderer list executes once, so each piece has its own lists of the scene view.
                    passData.SceneLists[piece] = CreateSceneLists(renderGraph, builder, sceneView);

                    passData.HasRendererList[piece] = split >= 0 && _hasEngineCasters;
                    if (!passData.HasRendererList[piece])
                        continue;

                    RendererListHandle rendererList = CreateShadowRendererList(
                        renderGraph,
                        shadowCullResults,
                        _engineSplitLevels + split,
                        ShadowObjectsFilter.StaticOnly);
                    builder.UseRendererList(rendererList);
                    passData.RendererLists[piece] = rendererList;
                }
            }

            // Level texel p is stored at cache texel (p + wrapOffset) mod resolution. A level rect therefore splits
            // at the level texel that wraps to zero, on each axis.
            private static void AddCachePieces(
                CachePassData data,
                RectInt rect,
                Vector2Int wrapOffset,
                int resolution,
                float radius,
                float depthRange)
            {
                int seamX = resolution - wrapOffset.x;
                int seamY = resolution - wrapOffset.y;
                for (int sideY = 0; sideY < 2; sideY++)
                {
                    int yMin = sideY == 0 ? rect.yMin : Mathf.Max(rect.yMin, seamY);
                    int yMax = sideY == 0 ? Mathf.Min(rect.yMax, seamY) : rect.yMax;
                    if (yMax <= yMin)
                        continue;

                    for (int sideX = 0; sideX < 2; sideX++)
                    {
                        int xMin = sideX == 0 ? rect.xMin : Mathf.Max(rect.xMin, seamX);
                        int xMax = sideX == 0 ? Mathf.Min(rect.xMax, seamX) : rect.xMax;
                        if (xMax <= xMin)
                            continue;

                        // The piece's part of the level's orthographic box, with the level's depth range.
                        int piece = data.PieceCount++;
                        int cacheX = xMin + wrapOffset.x - (sideX == 0 ? 0 : resolution);
                        int cacheY = yMin + wrapOffset.y - (sideY == 0 ? 0 : resolution);
                        data.Viewports[piece] = new Rect(cacheX, cacheY, xMax - xMin, yMax - yMin);
                        float scale = 2f * radius / resolution;
                        data.Projections[piece] = Matrix4x4.Ortho(
                            -radius + xMin * scale,
                            -radius + xMax * scale,
                            -radius + yMin * scale,
                            -radius + yMax * scale,
                            0.01f,
                            depthRange);
                    }
                }
            }

            private void RecordAsymmetricClipmaps(
                RenderGraph renderGraph,
                ContextContainer frameData,
                UniversalCameraData cameraData,
                CullingResults shadowCullResults,
                LoogaShadowFrameData shadowFrameData,
                bool useRawShadowDepth)
            {
                for (int level = 0; level < _settings.ClipmapCount; level++)
                {
                    int resolution = _settings.GetClipmapResolution(level);
                    RenderTextureDescriptor descriptor = new(
                        resolution,
                        resolution,
                        RenderTextureFormat.Shadowmap,
                        32)
                    {
                        shadowSamplingMode = ShadowSamplingMode.CompareDepths,
                        msaaSamples = 1,
                        useMipMap = false,
                        autoGenerateMips = false
                    };
                    TextureHandle clipmap = renderGraph.CreateTexture(new TextureDesc(descriptor)
                    {
                        name = $"Looga Virtual Shadow Clipmap {level}",
                        clearBuffer = true,
                        clearColor = SystemInfo.usesReversedZBuffer ? Color.black : Color.white,
                        filterMode = FilterMode.Bilinear,
                        wrapMode = TextureWrapMode.Clamp
                    });
                    TextureHandle depthClipmap = useRawShadowDepth
                        ? clipmap
                        : renderGraph.CreateTexture(new TextureDesc(resolution, resolution)
                        {
                            name = $"Looga Virtual Shadow Raw Depth {level}",
                            format = GraphicsFormat.R16_UNorm,
                            clearBuffer = false,
                            filterMode = FilterMode.Point,
                            wrapMode = TextureWrapMode.Clamp
                        });
                    shadowFrameData.Clipmaps[level] = clipmap;
                    shadowFrameData.DepthClipmaps[level] = depthClipmap;

                    IRasterRenderGraphBuilder builder = renderGraph.AddRasterRenderPass(
                        $"Looga Shadows Render Clipmap {level}",
                        out SeparatePassData passData,
                        _profilingSampler);
                    passData.RendererList = CreateLevelRendererList(
                        renderGraph,
                        shadowCullResults,
                        level);
                    if (passData.RendererList.IsValid())
                        builder.UseRendererList(passData.RendererList);
                    passData.Level = level;
                    passData.MainLight = _mainLight;
                    passData.Settings = _settings;
                    passData.WorldToShadow = _worldToShadow;
                    passData.ViewMatrices = _viewMatrices;
                    passData.ProjectionMatrices = _projectionMatrices;
                    passData.ClipmapCenters = _clipmapCenters;
                    passData.ClipmapRadii = _clipmapRadii;
                    passData.CameraView = cameraData.GetViewMatrix();
                    passData.CameraProjection = cameraData.GetProjectionMatrix();
                    passData.CameraPosition = cameraData.worldSpaceCameraPos;

                    builder.SetRenderAttachmentDepth(clipmap, AccessFlags.Write);
                    builder.AllowGlobalStateModification(true);
                    builder.SetRenderFunc(static (SeparatePassData data, RasterGraphContext context) =>
                    {
                        int level = data.Level;
                        int resolution = data.Settings.GetClipmapResolution(level);
                        Vector3 direction = -data.MainLight.light.transform.forward.normalized;
                        context.cmd.SetGlobalVector(WorldSpaceCameraPosition, data.CameraPosition);
                        context.cmd.SetGlobalVector(LightDirection, new Vector4(direction.x, direction.y, direction.z, 0f));
                        context.cmd.SetGlobalVector(LightPosition, new Vector4(-direction.x, -direction.y, -direction.z, 0f));
                        context.cmd.SetKeyword(LoogaShadowShaderIds.CastingPunctualLightShadow, false);
                        context.cmd.SetViewport(new Rect(0f, 0f, resolution, resolution));
                        context.cmd.SetGlobalDepthBias(1f, CasterSlopeBias);
                        context.cmd.SetGlobalVector(
                            ShadowBias,
                            GetCasterShadowBias(
                                data.ClipmapRadii[level].y,
                                data.Settings));
                        SetViewMatrices(
                            context.cmd,
                            data.ViewMatrices[level],
                            data.ProjectionMatrices[level]);
                        if (data.RendererList.IsValid())
                            context.cmd.DrawRendererList(data.RendererList);
                        context.cmd.SetGlobalDepthBias(0f, 0f);
                        SetViewMatrices(
                            context.cmd,
                            data.CameraView,
                            data.CameraProjection);
                        context.cmd.SetGlobalMatrixArray(
                            LoogaShadowShaderIds.WorldToShadow,
                            data.WorldToShadow);
                        context.cmd.SetGlobalVectorArray(
                            LoogaShadowShaderIds.ClipmapCenters,
                            data.ClipmapCenters);
                        context.cmd.SetGlobalVectorArray(
                            LoogaShadowShaderIds.ClipmapRadii,
                            data.ClipmapRadii);
                        context.cmd.SetGlobalInteger(
                            LoogaShadowShaderIds.ClipmapCount,
                            data.Settings.ClipmapCount);
                    });
                    builder.Dispose();

                    if (!useRawShadowDepth)
                    {
                        _copyDepthPass.Render(
                            renderGraph,
                            frameData,
                            depthClipmap,
                            clipmap,
                            passName: $"Looga Shadows Copy Raw Depth {level}");
                    }
                }

                for (int level = _settings.ClipmapCount; level < MaximumClipmapCount; level++)
                {
                    shadowFrameData.Clipmaps[level] = shadowFrameData.Clipmaps[0];
                    shadowFrameData.DepthClipmaps[level] = shadowFrameData.DepthClipmaps[0];
                }
            }

            // The resolve reads stored depth through its own point sampler, so the atlas's comparison sampler does
            // not matter where textures and samplers are separate. Unity's flag also reports false for Direct3D 12.
            internal static bool SupportsRawShadowDepthSampling()
            {
                if (SystemInfo.supportsRawShadowDepthSampling)
                    return true;

                GraphicsDeviceType device = SystemInfo.graphicsDeviceType;
                return device != GraphicsDeviceType.OpenGLCore &&
                    device != GraphicsDeviceType.OpenGLES3 &&
                    device != GraphicsDeviceType.Null;
            }

            internal static Vector4 GetCasterShadowBias(
                float worldTexelSize,
                LoogaShadowResolvedSettings settings)
            {
                // Filter softness must not inflate per-vertex displacement.
                // A larger displacement opens gaps along mesh-normal seams.
                // The normal offset follows the texel size of each clipmap
                // level, because blended levels need the same protection.
                float depthBias = Mathf.Max(
                    settings.DepthBias,
                    worldTexelSize * 0.02f);
                float normalBias = Mathf.Max(
                    settings.NormalBias,
                    worldTexelSize * CasterNormalBiasTexels);
                return new Vector4(
                    -depthBias,
                    -normalBias,
                    (float)LightType.Directional,
                    0f);
            }

            // Culls the main light's casters with one split per clipmap level instead of URP's
            // cascades, so each level draws exactly the casters inside its own box, once, and
            // BatchRendererGroup culling callbacks receive the clipmap levels as their splits.
            // URP culled every shadowed light earlier in the frame, and a second call replaces the
            // casters of all lights, so the spot and point lights get URP's splits again.
            private void CullClipmapShadowCasters(
                CullContextData cullContextData,
                CullingResults cullResults,
                bool cullAdditionalLights)
            {
                NativeArray<VisibleLight> visibleLights = cullResults.visibleLights;
                NativeArray<LightShadowCasterCullingInfo> perLightInfos =
                    new(visibleLights.Length, Allocator.Temp);
                int mainLightSplitCount = _engineSplitLevels + _staticSplitCount;
                NativeArray<ShadowSplitData> splitBuffer = new(
                    mainLightSplitCount + visibleLights.Length * PointLightShadowSplitCount,
                    Allocator.Temp);
                int splitCount = 0;
                for (int level = 0; level < _engineSplitLevels; level++)
                    splitBuffer[splitCount++] = _clipmapSplits[level];
                for (int index = 0; index < _staticSplitCount; index++)
                    splitBuffer[splitCount++] = _staticSplits[index];

                perLightInfos[_mainLightIndex] = new LightShadowCasterCullingInfo
                {
                    splitRange = new RangeInt(0, mainLightSplitCount),
                    projectionType = BatchCullingProjectionType.Orthographic
                };

                for (int lightIndex = 0; cullAdditionalLights && lightIndex < visibleLights.Length; lightIndex++)
                {
                    VisibleLight visibleLight = visibleLights[lightIndex];
                    if (lightIndex == _mainLightIndex ||
                        visibleLight.light == null ||
                        visibleLight.light.shadows == LightShadows.None)
                    {
                        continue;
                    }

                    int firstSplit = splitCount;
                    if (visibleLight.lightType == LightType.Spot)
                    {
                        cullResults.ComputeSpotShadowMatricesAndCullingPrimitives(
                            lightIndex,
                            out _,
                            out _,
                            out ShadowSplitData splitData);
                        splitBuffer[splitCount++] = splitData;
                    }
                    else if (visibleLight.lightType == LightType.Point)
                    {
                        for (int face = 0; face < PointLightShadowSplitCount; face++)
                        {
                            cullResults.ComputePointShadowMatricesAndCullingPrimitives(
                                lightIndex,
                                (CubemapFace)face,
                                PointLightCullingFovBias,
                                out _,
                                out _,
                                out ShadowSplitData splitData);
                            splitBuffer[splitCount++] = splitData;
                        }
                    }
                    else
                    {
                        continue;
                    }

                    perLightInfos[lightIndex] = new LightShadowCasterCullingInfo
                    {
                        splitRange = new RangeInt(firstSplit, splitCount - firstSplit),
                        projectionType = BatchCullingProjectionType.Perspective
                    };
                }

                // GPU-driven instancing measures casters in each level's texels: it skips casters too small for
                // a level and lowers their LOD there. The culling context has no shadow-map resolution.
                System.Span<float> texelSizes = stackalloc float[mainLightSplitCount];
                for (int level = 0; level < _engineSplitLevels; level++)
                    texelSizes[level] = _clipmapRadii[level].y;
                for (int index = 0; index < _staticSplitCount; index++)
                    texelSizes[_engineSplitLevels + index] = _clipmapRadii[_staticSplitLevels[index]].y;
                // Cached levels draw static casters from their caches, so static instancing skips their splits. A
                // cache that owes engine casters takes them from the level split.
                int dynamicOnlySplits = 0;
                for (int level = 0; level < _engineSplitLevels; level++)
                {
                    if (UsesEngineCache(level))
                        dynamicOnlySplits |= 1 << level;
                }
                // The static strips fill the caches, which stay between frames.
                int persistentSplits = 0;
                for (int index = 0; index < _staticSplitCount; index++)
                    persistentSplits |= 1 << (_engineSplitLevels + index);
                // Static casters with shader motion stay cached only in the levels that no near receiver reads, and
                // only their strips draw them.
                int windCachedSplits = 0;
                for (int level = 0; level < _engineSplitLevels; level++)
                {
                    if (UsesCache(level) && _windCached[level])
                        windCachedSplits |= 1 << level;
                }
                for (int index = 0; index < _staticSplitCount; index++)
                {
                    int level = _staticSplitLevels[index];
                    if (UsesCache(level) && _windCached[level])
                        windCachedSplits |= 1 << (_engineSplitLevels + index);
                }
                // The same per split as distances, for casters with their own freeze distance. A strip has its level's.
                System.Span<float> windSafeDistances = stackalloc float[mainLightSplitCount];
                for (int level = 0; level < _engineSplitLevels; level++)
                    windSafeDistances[level] = UsesCache(level) ? _windSafeDistances[level] : 0f;
                for (int index = 0; index < _staticSplitCount; index++)
                {
                    int level = _staticSplitLevels[index];
                    windSafeDistances[_engineSplitLevels + index] = UsesCache(level) ? _windSafeDistances[level] : 0f;
                }
                LoogaSoft.Instancing.InstanceShadowSplits.SetTexelSizes(
                    _mainLight.light,
                    texelSizes,
                    dynamicOnlySplits,
                    persistentSplits,
                    windCachedSplits,
                    windSafeDistances);
                // A cached level that still owes static casters draws them in its own split. They must be the casters
                // that its cache will hold, so static instances select there without the camera too.
                int cameraFreeSplits = 0;
                for (int level = 0; level < _engineSplitLevels; level++)
                {
                    if (UsesCache(level) && !UsesEngineCache(level))
                        cameraFreeSplits |= 1 << level;
                }
                LoogaSoft.Instancing.InstanceShadowSplits.SetCameraFreeSplits(_mainLight.light, cameraFreeSplits);
                // Splits whose Instancing casters the scene's views draw (PagedInstancingViews).
                LoogaSoft.Instancing.InstanceShadowSplits.SetViewCullSplits(_mainLight.light, _instancingSplits);

                cullContextData.CullShadowCasters(
                    cullResults,
                    new ShadowCastersCullingInfos
                    {
                        perLightInfos = perLightInfos,
                        splitBuffer = splitBuffer.GetSubArray(0, splitCount)
                    });
            }

            // The renderer list of a level's engine split, or none (an invalid handle) for a level without one.
            private RendererListHandle CreateLevelRendererList(
                RenderGraph renderGraph,
                CullingResults shadowCullResults,
                int level,
                ShadowObjectsFilter objectsFilter = ShadowObjectsFilter.AllObjects)
            {
                return level < _engineSplitLevels
                    ? CreateShadowRendererList(renderGraph, shadowCullResults, level, objectsFilter)
                    : default;
            }

            private RendererListHandle CreateShadowRendererList(
                RenderGraph renderGraph,
                CullingResults shadowCullResults,
                int splitIndex,
                ShadowObjectsFilter objectsFilter = ShadowObjectsFilter.AllObjects)
            {
                // Only GPU-driven casters: no list (an invalid handle).
                if (!_hasEngineCasters)
                    return default;

                // The split's culling data and projection come from CullClipmapShadowCasters.
                ShadowDrawingSettings shadowDrawingSettings = new(
                    shadowCullResults,
                    _mainLightIndex)
                {
                    splitIndex = splitIndex,
                    objectsFilter = objectsFilter,
                    useRenderingLayerMaskTest =
                        UniversalRenderPipeline.asset != null &&
                        UniversalRenderPipeline.asset.useRenderingLayers
                };
                return renderGraph.CreateShadowRendererList(
                    ref shadowDrawingSettings);
            }

        }

        /// <summary>Starts a source with the async compute queue, before the shadow pages.</summary>
        private sealed class SunPass : ScriptableRenderPass
        {
            private LoogaSunShadowSource _source;
            private LoogaShadowResolvedSettings _settings;

            public void Setup(LoogaSunShadowSource source, in LoogaShadowResolvedSettings settings)
            {
                _source = source;
                _settings = settings;
                ConfigureInput(ScriptableRenderPassInput.Motion);
            }

            public override void RecordRenderGraph(RenderGraph renderGraph, ContextContainer frameData)
            {
                RenderTextureDescriptor descriptor = frameData.Get<UniversalCameraData>().cameraTargetDescriptor;
                // The source writes each pixel, so the target needs no clear.
                TextureHandle target = renderGraph.CreateTexture(new TextureDesc(descriptor.width, descriptor.height)
                {
                    name = "Looga Main Light Shadow",
                    format = GraphicsFormat.R16G16_SFloat,
                    enableRandomWrite = true,
                    clearBuffer = false,
                    filterMode = FilterMode.Point,
                    wrapMode = TextureWrapMode.Clamp
                });
                if (_source.Record(renderGraph, frameData, target, _settings))
                    frameData.GetOrCreate<LoogaShadowFrameData>().SunVisibility = target;
            }
        }

        /// <summary>Gives the shadows of a source to the lighting, for a camera without shadow pages.</summary>
        private sealed class SunOnlyPass : ScriptableRenderPass
        {
            private readonly ProfilingSampler _profilingSampler = new("Looga Shadows Sun Only");
            private LoogaSunShadowSource _source;
            private LoogaShadowResolvedSettings _settings;
            private Vector4 _shadowParams;

            private sealed class PassData
            {
                public Vector4 ShadowParams;
            }

            public void Setup(LoogaSunShadowSource source, in LoogaShadowResolvedSettings settings, Vector4 shadowParams)
            {
                _source = source;
                _settings = settings;
                _shadowParams = shadowParams;
                ConfigureInput(ScriptableRenderPassInput.Motion);
            }

            public override void RecordRenderGraph(RenderGraph renderGraph, ContextContainer frameData)
            {
                LoogaShadowFrameData shadowFrameData = frameData.GetOrCreate<LoogaShadowFrameData>();
                TextureHandle target = shadowFrameData.SunVisibility;
                if (!target.IsValid())
                {
                    target = CreateTarget(renderGraph, frameData, false);
                    // Without its input, the source writes nothing. All surfaces are then in the sun.
                    if (!_source.Record(renderGraph, frameData, target, _settings)) target = CreateTarget(renderGraph, frameData, true);
                }
                shadowFrameData.RawVisibility = target;
                shadowFrameData.ResolvedVisibility = target;

                using IUnsafeRenderGraphBuilder builder = renderGraph.AddUnsafePass("Looga Shadows Sun Only", out PassData passData,
                    _profilingSampler);
                passData.ShadowParams = _shadowParams;
                builder.UseTexture(target);
                builder.AllowGlobalStateModification(true);
                builder.AllowPassCulling(false);
                builder.SetGlobalTextureAfterPass(target, LoogaShadowShaderIds.MainLightShadowTexture);
                builder.SetGlobalTextureAfterPass(target, LoogaShadowShaderIds.UrpScreenSpaceShadowTexture);
                builder.SetRenderFunc(static (PassData data, UnsafeGraphContext context) =>
                {
                    context.cmd.SetGlobalInteger(LoogaShadowShaderIds.ShadowsEnabled, 1);
                    context.cmd.SetGlobalVector(LoogaShadowShaderIds.UrpMainLightShadowParams, data.ShadowParams);
                    context.cmd.SetKeyword(LoogaShadowShaderIds.MainLightShadows, false);
                    context.cmd.SetKeyword(LoogaShadowShaderIds.MainLightShadowCascades, false);
                    context.cmd.SetKeyword(LoogaShadowShaderIds.MainLightShadowScreen, true);
                });
            }

            private static TextureHandle CreateTarget(RenderGraph renderGraph, ContextContainer frameData, bool isLit)
            {
                RenderTextureDescriptor descriptor = frameData.Get<UniversalCameraData>().cameraTargetDescriptor;
                return renderGraph.CreateTexture(new TextureDesc(descriptor.width, descriptor.height)
                {
                    name = "Looga Main Light Shadow",
                    format = GraphicsFormat.R16G16_SFloat,
                    enableRandomWrite = true,
                    clearBuffer = isLit,
                    clearColor = Color.white,
                    filterMode = FilterMode.Point,
                    wrapMode = TextureWrapMode.Clamp
                });
            }
        }

        /// <summary>Gives the shadows of a source to the transparent surfaces, for a camera without shadow pages.</summary>
        private sealed class SunTransparentsPass : ScriptableRenderPass
        {
            private readonly ProfilingSampler _profilingSampler = new("Looga Shadows Sun Transparents");
            private LoogaSunShadowSource _source;

            private sealed class PassData
            {
            }

            static SunTransparentsPass()
            {
                // A camera with shadow pages must not keep the keyword of another camera.
                RenderPipelineManager.beginCameraRendering += (_, _) =>
                    Shader.SetKeyword(LoogaShadowShaderIds.TransparentShadowRays, false);
            }

            public SunTransparentsPass()
            {
                renderPassEvent = RenderPassEvent.BeforeRenderingTransparents;
            }

            public void Setup(LoogaSunShadowSource source)
            {
                _source = source;
            }

            public override void RecordRenderGraph(RenderGraph renderGraph, ContextContainer frameData)
            {
                _source.RecordTransparents(renderGraph, frameData);
                using IUnsafeRenderGraphBuilder builder = renderGraph.AddUnsafePass("Looga Shadows Sun Transparents", out PassData _,
                    _profilingSampler);
                builder.AllowGlobalStateModification(true);
                builder.AllowPassCulling(false);
                builder.SetRenderFunc(static (PassData _, UnsafeGraphContext context) =>
                {
                    context.cmd.SetKeyword(LoogaShadowShaderIds.TransparentShadowRays, true);
                    // The screen shadow is the one of the surface behind.
                    context.cmd.SetKeyword(LoogaShadowShaderIds.MainLightShadowScreen, false);
                    context.cmd.SetKeyword(LoogaShadowShaderIds.MainLightShadows, false);
                    context.cmd.SetKeyword(LoogaShadowShaderIds.MainLightShadowCascades, false);
                });
            }
        }

        private sealed class ResolvePass : ScriptableRenderPass
        {
            private const int ResolveShaderPass = 0;
            private const int DenoiseShaderPass = 8;
            private const int RefilterShaderPass = 9;
            private const int UpsampleShaderPass = 10;
            private const int TraceRaysShaderPass = 11;
            private const string PageCheckKeyword = "_LOOGA_PAGE_CHECK";
            private const string PagesKeyword = "_LOOGA_SHADOW_PAGES";
            private const string PropagatedPagesKeyword = "_LOOGA_SHADOW_PAGES_PROPAGATED";
            private readonly ProfilingSampler _profilingSampler = new("Looga Shadows Resolve Virtual Clipmaps");
            // The depth difference over one pixel width of a surface that shares its shadow.
            private const float SharedShadowSlope = 4f;
            private readonly LoogaSharedShadowFilter _sharedFilter = new();
            private readonly LoogaShadowDenoise _denoise = new();
            private readonly LoogaShadowRays _quickRays = new();
            private Material _material;
            private LoogaShadowReceiverBounds _receiverBounds;
            private LoogaShadowPageMarking _pageMarking;
            private Vector4[] _pageOrigins;
            private LoogaShadowPageCheck _pageCheck;
            private bool _marksReadback;
            private LoogaShadowPageTable _pageTable;
            private LoogaShadowPageTable.LevelKey[] _pageKeys;
            private LocalKeyword _pagesKeyword;
            private LocalKeyword _propagatedPagesKeyword;
            private LoogaShadowResolvedSettings _settings;
            private bool _kernelTexelLevels;
            private bool _adaptiveFilter;
            private bool _pagedTransparentLevels;
            private Matrix4x4[] _worldToShadow;
            private Vector4[] _clipmapCenters;
            private Vector4[] _clipmapRadii;
            private Vector4[] _clipmapRects;
            private Vector3 _lightDirection;
            private Vector4 _mainLightShadowParams;
            private LoogaShadowNormalsSource _normalsSource;
            private bool _requiresCameraNormals;
            private bool _normalsOctEncoded;
            private bool _readsDepthAttachment;
            private bool _halfResolution;

            private sealed class PassData
            {
                public Vector4 MainLightShadowParams;
                public TextureHandle Clipmap0;
                public TextureHandle Clipmap1;
                public TextureHandle Clipmap2;
                public TextureHandle Clipmap3;
                public TextureHandle DepthClipmap0;
                public TextureHandle DepthClipmap1;
                public TextureHandle DepthClipmap2;
                public TextureHandle DepthClipmap3;
                public TextureHandle RawTarget;
                public TextureHandle DenoiseTarget;
                public TextureHandle Target;
                public TextureHandle BlockerTarget;
                public TextureHandle BlockerDenoiseTarget;
                public TextureHandle CameraDepth;
                public TextureHandle CameraNormals;
                public Material Material;
                public LoogaShadowResolvedSettings Settings;
                public Matrix4x4[] WorldToShadow;
                public Vector4[] ClipmapCenters;
                public Vector4[] ClipmapRadii;
                public Vector4[] ClipmapRects;
                public Vector3 LightDirection;
                public LoogaShadowNormalsSource NormalsSource;
                public bool RequiresCameraNormals;
                public bool NormalsOctEncoded;
                public bool HalfResolution;
                // x 0: PCSS.
                public Vector4 Rays;
                public Vector4 RayLimits;
                public bool RayDenoise;
                // Null: the pixel pass filters each pixel.
                public LoogaSharedShadowFilter SharedFilter;
                // Null: the pixel passes denoise.
                public LoogaShadowDenoise Denoise;
                // Null: another method.
                public LoogaShadowRays QuickRays;
                public bool HasSunShadows;
                public Vector4 QuickRayTrace;
                public Vector4 QuickRayOptions;
                public bool ThreeRaySteps;
                public bool QuickRayDenoise;
                public int PixelsPerShadow;
                public int Frame;
                public float SharedDepth;
                public LoogaShadowPageMarking PageMarking;
                public LoogaShadowPageMarking.CameraState PageFrame;
                public Vector4[] PageOrigins;
                public LoogaShadowPageCheck PageCheck;
                public Camera Camera;
                public TextureHandle PageCheckReference;
                public LoogaShadowPageTable PageTable;
                public LoogaShadowPageTable.CameraState PageTableFrame;
                public LocalKeyword PagesKeyword;
                public LocalKeyword PropagatedPagesKeyword;
                public TextureHandle PageReferenceAtlas;
                public float PageReferenceUvScale;
                public bool ScratchFrame;
                public bool KernelTexelLevels;
                public bool AdaptiveFilter;
                public bool PagedTransparentLevels;
            }

            // One bilateral denoise pass along a direction in pixels of the source texture. direction.z: 1 for the filter result,
            // whose samples spread over 4 x 4 pixels (LoogaFilterShadow).
            private static void DenoiseInto(
                UnsafeCommandBuffer command,
                Material material,
                RTHandle source,
                RTHandle destination,
                Vector4 direction)
            {
                command.SetRenderTarget(
                    destination,
                    RenderBufferLoadAction.DontCare,
                    RenderBufferStoreAction.Store);
                command.SetGlobalVector(LoogaShadowShaderIds.DenoiseDirection, direction);
                Blitter.BlitTexture(command, source, Vector2.one, material, DenoiseShaderPass);
            }

            public void Dispose() => _sharedFilter.Dispose();

            private sealed class FullyLitPassData
            {
            }

            public void Setup(
                Material material,
                LoogaShadowReceiverBounds receiverBounds,
                LoogaShadowPageMarking pageMarking,
                Vector4[] pageOrigins,
                LoogaShadowPageCheck pageCheck,
                bool marksReadback,
                LoogaShadowPageTable pageTable,
                LoogaShadowPageTable.LevelKey[] pageKeys,
                LoogaShadowResolvedSettings settings,
                Matrix4x4[] worldToShadow,
                Vector4[] clipmapCenters,
                Vector4[] clipmapRadii,
                Vector4[] clipmapRects,
                Vector3 lightDirection,
                Vector4 mainLightShadowParams,
                bool usesDeferredLighting,
                bool usesAccurateGBufferNormals,
                bool readsDepthAttachment,
                bool halfResolution,
                bool kernelTexelLevels,
                bool adaptiveFilter,
                bool pagedTransparentLevels)
            {
                _material = material;
                _kernelTexelLevels = kernelTexelLevels;
                _adaptiveFilter = adaptiveFilter;
                _pagedTransparentLevels = pagedTransparentLevels;
                _receiverBounds = receiverBounds;
                _pageMarking = pageMarking;
                _pageOrigins = pageOrigins;
                _pageCheck = pageCheck;
                _marksReadback = marksReadback;
                _pageTable = pageTable;
                _pageKeys = pageKeys;
                _pagesKeyword = new LocalKeyword(material.shader, PagesKeyword);
                _propagatedPagesKeyword = new LocalKeyword(material.shader, PropagatedPagesKeyword);
                // The source writes the full target.
                _halfResolution = halfResolution && SunSource == null;
                _settings = settings;
                _worldToShadow = worldToShadow;
                _clipmapCenters = clipmapCenters;
                _clipmapRadii = clipmapRadii;
                _clipmapRects = clipmapRects;
                _lightDirection = lightDirection;
                _mainLightShadowParams = mainLightShadowParams;
                _normalsSource = GetEffectiveNormalsSource(
                    settings.NormalsSource,
                    usesDeferredLighting);
                _requiresCameraNormals =
                    _normalsSource != LoogaShadowNormalsSource.ReconstructFromDepth;
                _normalsOctEncoded =
                    _requiresCameraNormals && usesAccurateGBufferNormals;
                _material.DisableKeyword("_LOOGA_SEPARATE_CLIPMAPS");
                if (pageCheck != LoogaShadowPageCheck.Off && pageCheck != LoogaShadowPageCheck.PagesVersusClipmaps)
                    _material.EnableKeyword(PageCheckKeyword);
                else
                    _material.DisableKeyword(PageCheckKeyword);
                // URP adds a full depth prepass for a depth input before the opaque passes end, also in deferred.
                // Without that input, the resolve reads the depth attachment, which the G-buffer pass completes.
                _readsDepthAttachment = readsDepthAttachment;
                ScriptableRenderPassInput inputs = GetRequiredInputs(_normalsSource);
                // The source follows each surface back to the last frame. URP draws the motion vectors before this pass then.
                if (SunSource != null)
                    inputs |= ScriptableRenderPassInput.Motion;
                ConfigureInput(_readsDepthAttachment && SunSource == null ? inputs & ~ScriptableRenderPassInput.Depth : inputs);
            }

            /// <summary>The source of the shadows on opaque surfaces, or null when this pass resolves them.</summary>
            public LoogaSunShadowSource SunSource { get; set; }

            public override void RecordRenderGraph(RenderGraph renderGraph, ContextContainer frameData)
            {
                if (_material == null)
                    return;

                UniversalCameraData cameraData = frameData.Get<UniversalCameraData>();
                UniversalResourceData resourceData = frameData.Get<UniversalResourceData>();
                if (!frameData.Contains<LoogaShadowFrameData>())
                    return;

                LoogaShadowFrameData shadowFrameData = frameData.Get<LoogaShadowFrameData>();
                if (!shadowFrameData.HasShadowCasters)
                {
                    RecordFullyLitShadow(
                        renderGraph,
                        cameraData,
                        shadowFrameData);
                    return;
                }

                TextureHandle clipmap0 = shadowFrameData.Clipmaps[0];
                TextureHandle clipmap1 = shadowFrameData.Clipmaps[1];
                TextureHandle clipmap2 = shadowFrameData.Clipmaps[2];
                TextureHandle clipmap3 = shadowFrameData.Clipmaps[3];
                TextureHandle depthClipmap0 = shadowFrameData.DepthClipmaps[0];
                TextureHandle depthClipmap1 = shadowFrameData.DepthClipmaps[1];
                TextureHandle depthClipmap2 = shadowFrameData.DepthClipmaps[2];
                TextureHandle depthClipmap3 = shadowFrameData.DepthClipmaps[3];
                TextureHandle cameraDepth = resourceData.cameraDepthTexture.IsValid() && !_readsDepthAttachment
                    ? resourceData.cameraDepthTexture
                    : resourceData.activeDepthTexture;
                TextureHandle cameraNormals = GetNormalsTexture(
                    resourceData,
                    _normalsSource);
                if (!clipmap0.IsValid() || !clipmap1.IsValid() ||
                    !clipmap2.IsValid() || !clipmap3.IsValid() ||
                    !depthClipmap0.IsValid() || !depthClipmap1.IsValid() ||
                    !depthClipmap2.IsValid() || !depthClipmap3.IsValid() ||
                    !cameraDepth.IsValid() ||
                    (_requiresCameraNormals && !cameraNormals.IsValid()))
                    return;

                _receiverBounds?.RecordPass(renderGraph, cameraData, cameraDepth);
                // The page render of a frame with the GPU-owned page table recorded the marks.
                LoogaShadowPageMarking.CameraState pageFrame = shadowFrameData.PageMarks ?? _pageMarking?.RecordPass(
                    renderGraph,
                    cameraData,
                    cameraDepth,
                    _settings,
                    _worldToShadow,
                    _clipmapRadii,
                    _pageOrigins,
                    _pageKeys,
                    _pageCheck,
                    _kernelTexelLevels,
                    _marksReadback,
                    SunSource != null);

                RenderTextureDescriptor descriptor = cameraData.cameraTargetDescriptor;
                descriptor.depthStencilFormat = GraphicsFormat.None;
                descriptor.depthBufferBits = 0;
                descriptor.msaaSamples = 1;
                descriptor.graphicsFormat = GraphicsFormat.R16G16_SFloat;
                descriptor.useMipMap = false;
                descriptor.autoGenerateMips = false;
                bool temporal = cameraData.antialiasing == AntialiasingMode.TemporalAntiAliasing &&
                    Instancing.LoogaPreviousPicture.HasPostProcessing(cameraData.camera, cameraData.postProcessEnabled);
                Camera camera = cameraData.camera;
                bool shares = (PixelsPerShadow > 1 && temporal || ForceComputeFilter) && camera.cameraType == CameraType.Game &&
                    !camera.orthographic && !cameraData.xr.enabled && !_halfResolution && _pageCheck == LoogaShadowPageCheck.Off &&
                    _sharedFilter.Prepare();
                bool traces = ShadowRays > 0 && !_halfResolution && _pageCheck == LoogaShadowPageCheck.Off &&
                    (temporal || ShadowRaysAlways);
                // The compute denoise reads the normals texture. It cannot take the normals from depth derivatives.
                bool computeDenoise = ComputeDenoise && _requiresCameraNormals && !_halfResolution && _denoise.Prepare();
                bool quickRays = QuickShadowRays > 0 && computeDenoise && _pageCheck == LoogaShadowPageCheck.Off &&
                    (temporal || ShadowRaysAlways) && _quickRays.Prepare();
                // At half resolution the filter and its denoise reuse the half resolution blocker textures.
                TextureHandle rawTarget = _halfResolution ? TextureHandle.nullHandle : renderGraph.CreateTexture(
                    new TextureDesc(descriptor)
                    {
                        name = "Looga Main Light Shadow Raw",
                        enableRandomWrite = shares || quickRays,
                        clearBuffer = true,
                        clearColor = Color.white,
                        filterMode = FilterMode.Point,
                        wrapMode = TextureWrapMode.Clamp
                    });
                // The compute denoise does both directions in one dispatch. Only the denoise of the rays needs this texture then.
                bool needsDenoiseTarget = !_halfResolution && (!computeDenoise || traces);
                TextureHandle denoiseTarget = !needsDenoiseTarget ? TextureHandle.nullHandle : renderGraph.CreateTexture(
                    new TextureDesc(descriptor)
                    {
                        name = "Looga Main Light Shadow Horizontal Reconstruction",
                        clearBuffer = true,
                        clearColor = Color.white,
                        filterMode = FilterMode.Point,
                        wrapMode = TextureWrapMode.Clamp
                    });
                bool hasSunShadows = shadowFrameData.SunVisibility.IsValid();
                TextureHandle target = hasSunShadows ? shadowFrameData.SunVisibility : renderGraph.CreateTexture(new TextureDesc(descriptor)
                {
                    name = "Looga Main Light Shadow",
                    enableRandomWrite = computeDenoise || SunSource != null,
                    clearBuffer = true,
                    clearColor = Color.white,
                    filterMode = FilterMode.Point,
                    wrapMode = TextureWrapMode.Clamp
                });

                // The blocker search only estimates penumbra widths, which its denoise smooths over many pixels
                // anyway, so it runs at half resolution. B keeps each texel's eye depth for the upsample.
                RenderTextureDescriptor halfDescriptor = descriptor;
                halfDescriptor.width = Mathf.Max(1, (descriptor.width + 1) / 2);
                halfDescriptor.height = Mathf.Max(1, (descriptor.height + 1) / 2);
                halfDescriptor.graphicsFormat = GraphicsFormat.R16G16B16A16_SFloat;
                TextureHandle blockerTarget = renderGraph.CreateTexture(new TextureDesc(halfDescriptor)
                {
                    name = "Looga Main Light Shadow Penumbra",
                    enableRandomWrite = computeDenoise,
                    clearBuffer = false,
                    filterMode = FilterMode.Point,
                    wrapMode = TextureWrapMode.Clamp
                });
                TextureHandle blockerDenoiseTarget = renderGraph.CreateTexture(new TextureDesc(halfDescriptor)
                {
                    name = "Looga Main Light Shadow Penumbra Reconstruction",
                    enableRandomWrite = computeDenoise,
                    clearBuffer = false,
                    filterMode = FilterMode.Point,
                    wrapMode = TextureWrapMode.Clamp
                });

                shadowFrameData.RawVisibility = _halfResolution ? target : rawTarget;
                shadowFrameData.ResolvedVisibility = target;
                // The source writes the target. This pass then only gives the pages to the transparent surfaces.
                hasSunShadows = hasSunShadows || SunSource != null && SunSource.Record(renderGraph, frameData, target, _settings);
                if (hasSunShadows)
                {
                    rawTarget = target;
                    denoiseTarget = TextureHandle.nullHandle;
                    shadowFrameData.RawVisibility = target;
                }

                using IUnsafeRenderGraphBuilder builder = renderGraph.AddUnsafePass(
                    "Looga Shadows Resolve Virtual Clipmaps",
                    out PassData passData,
                    _profilingSampler);

                passData.Clipmap0 = clipmap0;
                passData.Clipmap1 = clipmap1;
                passData.Clipmap2 = clipmap2;
                passData.Clipmap3 = clipmap3;
                passData.DepthClipmap0 = depthClipmap0;
                passData.DepthClipmap1 = depthClipmap1;
                passData.DepthClipmap2 = depthClipmap2;
                passData.DepthClipmap3 = depthClipmap3;
                passData.RawTarget = rawTarget;
                passData.DenoiseTarget = denoiseTarget;
                passData.Target = target;
                passData.BlockerTarget = blockerTarget;
                passData.BlockerDenoiseTarget = blockerDenoiseTarget;
                passData.CameraDepth = cameraDepth;
                passData.CameraNormals = cameraNormals;
                passData.Camera = frameData.Get<UniversalCameraData>().camera;
                passData.Material = _material;
                passData.Settings = _settings;
                passData.WorldToShadow = _worldToShadow;
                passData.ClipmapCenters = _clipmapCenters;
                passData.ClipmapRadii = _clipmapRadii;
                passData.ClipmapRects = _clipmapRects;
                passData.LightDirection = _lightDirection;
                passData.NormalsSource = _normalsSource;
                passData.RequiresCameraNormals = _requiresCameraNormals;
                passData.NormalsOctEncoded = _normalsOctEncoded;
                passData.MainLightShadowParams = _mainLightShadowParams;
                passData.HalfResolution = _halfResolution;
                passData.SharedFilter = shares ? _sharedFilter : null;
                passData.Denoise = computeDenoise ? _denoise : null;
                passData.QuickRays = quickRays ? _quickRays : null;
                passData.HasSunShadows = hasSunShadows;
                passData.QuickRayTrace = new Vector4(Mathf.Clamp(QuickShadowRays, 1, 16),
                    EvenQuickRays ? 1f + GetPatternShift(cameraData, descriptor) : 0f,
                    Mathf.Max(QuickRayLength, 0.01f), QuickRayMinimumLength);
                passData.QuickRayOptions = QuickRayOptions;
                passData.ThreeRaySteps = QuickRaySteps <= 3;
                passData.QuickRayDenoise = QuickRayDenoise;
                passData.PixelsPerShadow = Mathf.Clamp(PixelsPerShadow, 1, 4);
                passData.Frame = Time.frameCount;
                passData.SharedDepth = SharedShadowSlope * 2f * Mathf.Tan(camera.fieldOfView * 0.5f * Mathf.Deg2Rad) / descriptor.height;
                passData.Rays = new Vector4(traces ? Mathf.Clamp(ShadowRays, 1, 16) : 0f,
                    Mathf.Clamp(ShadowRaySlabs, 2, 16), ShadowRayThickness, Time.frameCount & 1023);
                passData.RayLimits = ShadowRayLimits;
                passData.RayDenoise = ShadowRayDenoise;
                passData.PageMarking = _pageMarking;
                passData.PageFrame = pageFrame;
                passData.PageOrigins = _pageOrigins;
                passData.PageTable = _pageTable;
                // The pages were allocated when the levels were planned (AllocatePagedLevels).
                passData.PageTableFrame = null;
                if (_pageTable != null && _pageTable.TryGetPrepared(cameraData.camera, out LoogaShadowPageTable.CameraState prepared))
                    passData.PageTableFrame = prepared;
                passData.PagesKeyword = _pagesKeyword;
                passData.PropagatedPagesKeyword = _propagatedPagesKeyword;
                passData.PageReferenceAtlas = shadowFrameData.PageReferenceAtlas;
                passData.PageReferenceUvScale = shadowFrameData.PageReferenceUvScale;
                passData.ScratchFrame = shadowFrameData.ScratchFrame;
                passData.KernelTexelLevels = _kernelTexelLevels;
                // The early end of the filter would amplify the rounding differences that a page check accepts.
                passData.AdaptiveFilter = _adaptiveFilter && _pageCheck == LoogaShadowPageCheck.Off;
                passData.PagedTransparentLevels = _pagedTransparentLevels;
                passData.PageCheck = pageFrame != null ? _pageCheck : LoogaShadowPageCheck.Off;
                // Comparing pages with clipmaps needs the page table and the reference atlas.
                if (passData.PageCheck == LoogaShadowPageCheck.PagesVersusClipmaps &&
                    (passData.PageTableFrame == null || !passData.PageReferenceAtlas.IsValid()))
                    passData.PageCheck = LoogaShadowPageCheck.Off;
                if (passData.PageReferenceAtlas.IsValid())
                    builder.UseTexture(passData.PageReferenceAtlas, AccessFlags.Read);
                passData.PageCheckReference = passData.PageCheck != LoogaShadowPageCheck.Off
                    ? renderGraph.CreateTexture(new TextureDesc(descriptor)
                    {
                        name = "Looga Main Light Shadow Page Check Reference",
                        clearBuffer = false,
                        filterMode = FilterMode.Point,
                        wrapMode = TextureWrapMode.Clamp
                    })
                    : TextureHandle.nullHandle;

                builder.UseAllGlobalTextures(true);
                builder.UseTexture(clipmap0, AccessFlags.Read);
                builder.UseTexture(clipmap1, AccessFlags.Read);
                builder.UseTexture(clipmap2, AccessFlags.Read);
                builder.UseTexture(clipmap3, AccessFlags.Read);
                builder.UseTexture(depthClipmap0, AccessFlags.Read);
                builder.UseTexture(depthClipmap1, AccessFlags.Read);
                builder.UseTexture(depthClipmap2, AccessFlags.Read);
                builder.UseTexture(depthClipmap3, AccessFlags.Read);
                // With the shadows of the source, the raw target is the target.
                if (!_halfResolution && !hasSunShadows)
                {
                    builder.UseTexture(rawTarget, AccessFlags.ReadWrite);
                }
                if (denoiseTarget.IsValid())
                {
                    builder.UseTexture(denoiseTarget, AccessFlags.ReadWrite);
                }
                builder.UseTexture(target, AccessFlags.ReadWrite);
                if (passData.PageCheckReference.IsValid())
                    builder.UseTexture(passData.PageCheckReference, AccessFlags.ReadWrite);
                builder.UseTexture(blockerTarget, AccessFlags.ReadWrite);
                builder.UseTexture(blockerDenoiseTarget, AccessFlags.ReadWrite);
                builder.UseTexture(cameraDepth, AccessFlags.Read);
                if (_requiresCameraNormals)
                    builder.UseTexture(cameraNormals, AccessFlags.Read);
                builder.AllowGlobalStateModification(true);
                builder.AllowPassCulling(false);
                builder.SetGlobalTextureAfterPass(target, LoogaShadowShaderIds.MainLightShadowTexture);
                builder.SetGlobalTextureAfterPass(target, LoogaShadowShaderIds.UrpScreenSpaceShadowTexture);
                builder.SetRenderFunc(static (PassData data, UnsafeGraphContext context) =>
                {
                    bool paged = data.PageTableFrame != null;
                    LoogaShadowReceiverOffsets.Bind(CommandBufferHelpers.GetNativeCommandBuffer(context.cmd), data.Camera);
                    // A scratch frame merged its levels in the atlas pass.
                    if (paged && data.ScratchFrame)
                    {
                        data.PageTable.BindPages(CommandBufferHelpers.GetNativeCommandBuffer(context.cmd),
                            data.PageTableFrame);
                    }
                    else if (paged)
                    {
                        data.PageTable.Execute(
                            CommandBufferHelpers.GetNativeCommandBuffer(context.cmd),
                            data.PageTableFrame,
                            GetAtlasSize(data.Settings),
                            (RTHandle)data.DepthClipmap0);
                    }

                    if (data.PageCheck == LoogaShadowPageCheck.PagesVersusClipmaps)
                    {
                        // Resolve the same frame from the clipmaps, then through the pages, and count the changes.
                        Resolve(context.cmd, data, LoogaShadowPageCheck.Off, false, data.PageReferenceAtlas);
                        context.cmd.CopyTexture(data.Target, data.PageCheckReference);
                        Resolve(context.cmd, data, LoogaShadowPageCheck.Off, true);
                    }
                    else
                    {
                        Resolve(context.cmd, data, LoogaShadowPageCheck.Off, paged);
                        if (data.PageCheck != LoogaShadowPageCheck.Off)
                        {
                            // Coverage check of the page marking: resolve the same frame again with the check, then
                            // count the pixels that changed.
                            context.cmd.CopyTexture(data.Target, data.PageCheckReference);
                            Resolve(context.cmd, data, data.PageCheck, paged);
                        }
                    }

                    if (data.PageFrame != null)
                    {
                        data.PageMarking.FinishFrame(
                            CommandBufferHelpers.GetNativeCommandBuffer(context.cmd),
                            data.PageFrame,
                            data.PageCheck != LoogaShadowPageCheck.Off ? (RTHandle)data.PageCheckReference : null,
                            data.Target);
                    }
                });
            }

            private static readonly ProfilingSampler BlockerSampler = new("Looga Shadows Blocker Search");
            private static readonly ProfilingSampler FilterSampler = new("Looga Shadows Filter");
            private static readonly ProfilingSampler DenoiseSampler = new("Looga Shadows Filter Denoise");

            // The place of the ray pattern in this frame, 0 to 15. The golden ratio keeps the order out of step with the jitter of the
            // upscalers, which repeats after 18 to 32 frames.
            private static int GetPatternShift(UniversalCameraData cameraData, in RenderTextureDescriptor descriptor)
            {
                bool upscales = cameraData.antialiasing == AntialiasingMode.TemporalAntiAliasing && descriptor.width < cameraData.camera.pixelWidth;
                return MovesRaysWithUpscaler && upscales ? (int)(Time.frameCount * 0.6180339887498949 % 1.0 * 16.0) : 0;
            }

            private static void Resolve(
                UnsafeCommandBuffer command,
                PassData data,
                LoogaShadowPageCheck pageCheck,
                bool paged,
                RTHandle atlasOverride = null)
            {
                CommandBuffer nativeCommand = CommandBufferHelpers.GetNativeCommandBuffer(command);
                bool propagated = paged && data.PageTableFrame.PropagatesEntries;
                nativeCommand.SetKeyword(data.Material, data.PagesKeyword, paged && !propagated);
                nativeCommand.SetKeyword(data.Material, data.PropagatedPagesKeyword, propagated);
                RTHandle clipmap0 = data.Clipmap0;
                RTHandle clipmap1 = data.Clipmap1;
                RTHandle clipmap2 = data.Clipmap2;
                RTHandle clipmap3 = data.Clipmap3;
                RTHandle depthClipmap0 = data.DepthClipmap0;
                RTHandle depthClipmap1 = data.DepthClipmap1;
                RTHandle depthClipmap2 = data.DepthClipmap2;
                RTHandle depthClipmap3 = data.DepthClipmap3;
                RTHandle rawTarget = data.HalfResolution ? null : (RTHandle)data.RawTarget;
                RTHandle denoiseTarget = data.HalfResolution ? null : (RTHandle)data.DenoiseTarget;
                RTHandle target = data.Target;
                RTHandle blockerTarget = data.BlockerTarget;
                RTHandle blockerDenoiseTarget = data.BlockerDenoiseTarget;
                RTHandle cameraDepth = data.CameraDepth;
                RTHandle cameraNormals = data.RequiresCameraNormals
                    ? data.CameraNormals
                    : null;
                command.SetGlobalTexture(
                    LoogaShadowShaderIds.ShadowDepthTexture,
                    cameraDepth);
                command.SetGlobalVector(LoogaShadowShaderIds.ShadowDepthTexelSize,
                    new Vector4(1f / cameraDepth.rt.width, 1f / cameraDepth.rt.height,
                        cameraDepth.rt.width, cameraDepth.rt.height));
                if (cameraNormals != null)
                {
                    command.SetGlobalTexture(
                        LoogaShadowShaderIds.CameraNormalsTexture,
                        cameraNormals);
                }
                command.SetRenderTarget(
                    data.HalfResolution ? blockerTarget : rawTarget,
                    data.HasSunShadows ? RenderBufferLoadAction.Load : RenderBufferLoadAction.DontCare,
                    RenderBufferStoreAction.Store);
                command.SetGlobalTexture(LoogaShadowShaderIds.VirtualShadowClipmaps[0], clipmap0);
                command.SetGlobalTexture(LoogaShadowShaderIds.VirtualShadowClipmaps[1], clipmap1);
                command.SetGlobalTexture(LoogaShadowShaderIds.VirtualShadowClipmaps[2], clipmap2);
                command.SetGlobalTexture(LoogaShadowShaderIds.VirtualShadowClipmaps[3], clipmap3);
                command.SetGlobalTexture(LoogaShadowShaderIds.VirtualShadowDepthClipmaps[0], depthClipmap0);
                command.SetGlobalTexture(LoogaShadowShaderIds.VirtualShadowDepthClipmaps[1], depthClipmap1);
                command.SetGlobalTexture(LoogaShadowShaderIds.VirtualShadowDepthClipmaps[2], depthClipmap2);
                command.SetGlobalTexture(LoogaShadowShaderIds.VirtualShadowDepthClipmaps[3], depthClipmap3);
                command.SetGlobalTexture(LoogaShadowShaderIds.VirtualShadowAtlas, atlasOverride ?? clipmap0);
                command.SetGlobalTexture(LoogaShadowShaderIds.VirtualShadowDepthAtlas, atlasOverride ?? depthClipmap0);
                // The page check reference can be taller than the atlas (more than 4 levels).
                command.SetGlobalFloat(LoogaShadowShaderIds.AtlasUvScaleY,
                    atlasOverride != null ? data.PageReferenceUvScale : 1f);
                ApplySettings(command, data);
                if (pageCheck != LoogaShadowPageCheck.Off && pageCheck != LoogaShadowPageCheck.PagesVersusClipmaps)
                    command.SetGlobalBuffer(LoogaShadowShaderIds.PageMarks, data.PageFrame.Buffer);
                if (paged || pageCheck != LoogaShadowPageCheck.Off)
                    command.SetGlobalVectorArray(LoogaShadowShaderIds.PageOrigins, data.PageOrigins);
                command.SetGlobalInteger(
                    LoogaShadowShaderIds.PageCheckMode,
                    pageCheck == LoogaShadowPageCheck.PagesVersusClipmaps ? 0 : (int)pageCheck);
                if (data.HasSunShadows)
                {
                    FinishResolve(command, data);
                    return;
                }
                if (data.QuickRays != null && propagated)
                {
                    FilterSampler.Begin(nativeCommand);
                    data.QuickRays.Record(nativeCommand, data.QuickRayDenoise ? rawTarget : target, data.QuickRayTrace,
                        data.QuickRayOptions, data.ThreeRaySteps);
                    FilterSampler.End(nativeCommand);
                    if (data.QuickRayDenoise)
                    {
                        DenoiseSampler.Begin(nativeCommand);
                        data.Denoise.RecordFine(nativeCommand, rawTarget, target);
                        DenoiseSampler.End(nativeCommand);
                    }
                    FinishResolve(command, data);
                    return;
                }
                if (data.Rays.x > 0f)
                {
                    command.SetGlobalVector(LoogaShadowShaderIds.ShadowRays, data.Rays);
                    command.SetGlobalVector(LoogaShadowShaderIds.ShadowRayLimits, data.RayLimits);
                    command.SetRenderTarget(
                        data.RayDenoise ? rawTarget : target,
                        RenderBufferLoadAction.DontCare,
                        RenderBufferStoreAction.Store);
                    Blitter.BlitTexture(command, depthClipmap0, Vector2.one, data.Material, TraceRaysShaderPass);
                    if (data.RayDenoise)
                    {
                        DenoiseInto(command, data.Material, rawTarget, denoiseTarget, new Vector4(1f, 0f, 0f, 0f));
                        DenoiseInto(command, data.Material, denoiseTarget, target, new Vector4(0f, 1f, 0f, 0f));
                    }
                    FinishResolve(command, data);
                    return;
                }

                // Half resolution: blocker search, then its denoise. The passes end in blockerTarget.
                BlockerSampler.Begin(nativeCommand);
                command.SetRenderTarget(
                    blockerTarget,
                    RenderBufferLoadAction.DontCare,
                    RenderBufferStoreAction.Store);
                Blitter.BlitTexture(command, depthClipmap0, Vector2.one, data.Material, ResolveShaderPass);
                if (data.Denoise != null)
                {
                    data.Denoise.RecordBlockers(nativeCommand, blockerTarget, blockerDenoiseTarget);
                }
                else
                {
                    DenoiseInto(command, data.Material, blockerTarget, blockerDenoiseTarget, new Vector4(1f, 0f, 0f, 0f));
                    DenoiseInto(command, data.Material, blockerDenoiseTarget, blockerTarget, new Vector4(0f, 1f, 0f, 0f));
                    DenoiseInto(command, data.Material, blockerTarget, blockerDenoiseTarget, new Vector4(2f, 0f, 0f, 0f));
                    DenoiseInto(command, data.Material, blockerDenoiseTarget, blockerTarget, new Vector4(0f, 2f, 0f, 0f));
                }
                BlockerSampler.End(nativeCommand);

                if (data.HalfResolution)
                {
                    // Half resolution: filter into the free blocker texture, denoise, then upsample with depth.
                    command.SetRenderTarget(
                        blockerDenoiseTarget,
                        RenderBufferLoadAction.DontCare,
                        RenderBufferStoreAction.Store);
                    Blitter.BlitTexture(command, blockerTarget, Vector2.one, data.Material, RefilterShaderPass);
                    DenoiseInto(command, data.Material, blockerDenoiseTarget, blockerTarget, new Vector4(1f, 0f, 1f, 0f));
                    DenoiseInto(command, data.Material, blockerTarget, blockerDenoiseTarget, new Vector4(0f, 1f, 1f, 0f));
                    command.SetRenderTarget(
                        target,
                        RenderBufferLoadAction.DontCare,
                        RenderBufferStoreAction.Store);
                    Blitter.BlitTexture(command, blockerDenoiseTarget, Vector2.one, data.Material, UpsampleShaderPass);
                    FinishResolve(command, data);
                    return;
                }

                // Full resolution: filter with the upsampled penumbra, then denoise it.
                FilterSampler.Begin(nativeCommand);
                if (data.SharedFilter != null && propagated)
                {
                    data.SharedFilter.Record(nativeCommand, rawTarget, blockerTarget, data.PixelsPerShadow, data.Frame, data.SharedDepth);
                }
                else
                {
                    command.SetRenderTarget(
                        rawTarget,
                        RenderBufferLoadAction.DontCare,
                        RenderBufferStoreAction.Store);
                    Blitter.BlitTexture(
                        command,
                        blockerTarget,
                        Vector2.one,
                        data.Material,
                        RefilterShaderPass);
                }
                FilterSampler.End(nativeCommand);
                DenoiseSampler.Begin(nativeCommand);
                if (data.Denoise != null)
                {
                    data.Denoise.RecordFine(nativeCommand, rawTarget, target);
                    DenoiseSampler.End(nativeCommand);
                    FinishResolve(command, data);
                    return;
                }

                command.SetRenderTarget(
                    denoiseTarget,
                    RenderBufferLoadAction.DontCare,
                    RenderBufferStoreAction.Store);
                command.SetGlobalVector(
                    LoogaShadowShaderIds.DenoiseDirection,
                    new Vector4(1f, 0f, 1f, 0f));
                Blitter.BlitTexture(
                    command,
                    rawTarget,
                    Vector2.one,
                    data.Material,
                    DenoiseShaderPass);
                command.SetRenderTarget(
                    target,
                    RenderBufferLoadAction.DontCare,
                    RenderBufferStoreAction.Store);
                command.SetGlobalVector(
                    LoogaShadowShaderIds.DenoiseDirection,
                    new Vector4(0f, 1f, 1f, 0f));
                Blitter.BlitTexture(
                    command,
                    denoiseTarget,
                    Vector2.one,
                    data.Material,
                    DenoiseShaderPass);
                DenoiseSampler.End(nativeCommand);
                FinishResolve(command, data);
            }

            private static void FinishResolve(UnsafeCommandBuffer command, PassData data)
            {
                command.SetGlobalInteger(LoogaShadowShaderIds.ShadowsEnabled, 1);
                // URP's lit shaders fade the screen-space shadow by these parameters. URP fills them
                // from its own shadow distance, so replace them with the Looga shadow distance.
                command.SetGlobalVector(
                    LoogaShadowShaderIds.UrpMainLightShadowParams,
                    data.MainLightShadowParams);
                command.SetKeyword(LoogaShadowShaderIds.MainLightShadows, false);
                command.SetKeyword(LoogaShadowShaderIds.MainLightShadowCascades, false);
                command.SetKeyword(LoogaShadowShaderIds.MainLightShadowScreen, true);
            }

            private static void RecordFullyLitShadow(
                RenderGraph renderGraph,
                UniversalCameraData cameraData,
                LoogaShadowFrameData shadowFrameData)
            {
                RenderTextureDescriptor descriptor =
                    cameraData.cameraTargetDescriptor;
                descriptor.depthStencilFormat = GraphicsFormat.None;
                descriptor.depthBufferBits = 0;
                descriptor.msaaSamples = 1;
                descriptor.graphicsFormat = GraphicsFormat.R16G16_SFloat;
                descriptor.useMipMap = false;
                descriptor.autoGenerateMips = false;
                TextureHandle target = renderGraph.CreateTexture(
                    new TextureDesc(descriptor)
                    {
                        name = "Looga Main Light Shadow Fully Lit",
                        clearBuffer = true,
                        clearColor = new Color(1f, 0f, 0f, 1f),
                        filterMode = FilterMode.Point,
                        wrapMode = TextureWrapMode.Clamp
                    });

                shadowFrameData.RawVisibility = target;
                shadowFrameData.ResolvedVisibility = target;

                using IRasterRenderGraphBuilder builder =
                    renderGraph.AddRasterRenderPass(
                        "Looga Shadows No Visible Casters",
                        out FullyLitPassData _);
                builder.SetRenderAttachment(target, 0, AccessFlags.Write);
                builder.AllowGlobalStateModification(true);
                builder.AllowPassCulling(false);
                builder.SetGlobalTextureAfterPass(
                    target,
                    LoogaShadowShaderIds.MainLightShadowTexture);
                builder.SetGlobalTextureAfterPass(
                    target,
                    LoogaShadowShaderIds.UrpScreenSpaceShadowTexture);
                builder.SetRenderFunc(static (
                    FullyLitPassData _,
                    RasterGraphContext context) =>
                {
                    context.cmd.SetGlobalInteger(
                        LoogaShadowShaderIds.ShadowsEnabled,
                        1);
                    context.cmd.SetKeyword(
                        LoogaShadowShaderIds.MainLightShadows,
                        false);
                    context.cmd.SetKeyword(
                        LoogaShadowShaderIds.MainLightShadowCascades,
                        false);
                    context.cmd.SetKeyword(
                        LoogaShadowShaderIds.MainLightShadowScreen,
                        true);
                });
            }

            private static Vector4 GetAtlasSize(LoogaShadowResolvedSettings settings)
            {
                return new Vector4(
                    settings.AtlasResolution,
                    1f / settings.AtlasResolution,
                    settings.TileResolution,
                    1f / settings.TileResolution);
            }

            private static void ApplySettings(IBaseCommandBuffer command, PassData data)
            {
                LoogaShadowResolvedSettings settings = data.Settings;
                command.SetGlobalMatrixArray(LoogaShadowShaderIds.WorldToShadow, data.WorldToShadow);
                command.SetGlobalVectorArray(LoogaShadowShaderIds.ClipmapCenters, data.ClipmapCenters);
                command.SetGlobalVectorArray(LoogaShadowShaderIds.ClipmapRadii, data.ClipmapRadii);
                command.SetGlobalVectorArray(LoogaShadowShaderIds.ClipmapRects, data.ClipmapRects);
                command.SetGlobalInteger(LoogaShadowShaderIds.ClipmapCount, settings.ClipmapCount);
                command.SetGlobalVector(
                    LoogaShadowShaderIds.AtlasSize,
                    new Vector4(
                        settings.AtlasResolution,
                        1f / settings.AtlasResolution,
                        settings.TileResolution,
                        1f / settings.TileResolution));
                command.SetGlobalVector(
                    LoogaShadowShaderIds.LightDirection,
                    new Vector4(data.LightDirection.x, data.LightDirection.y, data.LightDirection.z, 0f));
                command.SetGlobalVector(
                    LoogaShadowShaderIds.SampleCounts,
                    new Vector4(settings.BlockerSampleCount, settings.FilterSampleCount, SkipFullShadow ? 1f : 0f, 0f));
                command.SetGlobalVector(
                    LoogaShadowShaderIds.SoftShadowData,
                    new Vector4(
                        settings.SourceAngularDiameter,
                        settings.Softness,
                        settings.MaximumPenumbra,
                        settings.ClipmapBlend));
                command.SetGlobalVector(
                    LoogaShadowShaderIds.ShadowLevelOptions,
                    new Vector4(
                        data.KernelTexelLevels ? 1f : 0f,
                        data.PagedTransparentLevels ? 0f : 1f,
                        data.AdaptiveFilter ? 1f : 0f,
                        settings.KernelRadiusScale));
                command.SetGlobalVector(
                    LoogaShadowShaderIds.BiasData,
                    new Vector4(settings.DepthBias, settings.NormalBias, settings.DepthRange, 0f));
                command.SetGlobalVector(
                    LoogaShadowShaderIds.DistanceData,
                    new Vector4(settings.ShadowDistance, settings.ShadowDistance * LoogaShadowResolvedSettings.FadeStart, 0f, 0f));
                command.SetGlobalInteger(
                    LoogaShadowShaderIds.NormalsSource,
                    (int)data.NormalsSource);
                command.SetGlobalInteger(
                    LoogaShadowShaderIds.NormalsOctEncoded,
                    data.NormalsOctEncoded ? 1 : 0);
            }
        }

        /// <summary>
        /// Restores URP's world-space transparent shadow path using Looga's packed clipmap atlas.
        /// Transparent shaders cannot use the opaque screen mask because it represents the surface
        /// behind them, but URP's standard forward passes can sample this atlas at their own world
        /// position without requiring material changes.
        /// </summary>
        // Deferred depth prepass for LoogaShadowDepthPrepass.OpaqueOccluders. The G-buffer pass then rejects hidden
        // pixels of alpha tested foliage early, and foliage does not draw a second alpha tested depth pass.
        private sealed class OccluderPrepass : ScriptableRenderPass
        {
            private static readonly ShaderTagId DepthOnlyTagId = new("DepthOnly");
            private readonly ProfilingSampler _profilingSampler = new("Looga Occluder Depth Prepass");

            private sealed class PassData
            {
                public RendererListHandle Renderers;
            }

            public OccluderPrepass()
            {
                renderPassEvent = RenderPassEvent.BeforeRenderingGbuffer;
            }

            public override void RecordRenderGraph(RenderGraph renderGraph, ContextContainer frameData)
            {
                UniversalResourceData resourceData = frameData.Get<UniversalResourceData>();
                UniversalRenderingData renderingData = frameData.Get<UniversalRenderingData>();
                UniversalCameraData cameraData = frameData.Get<UniversalCameraData>();
                TextureHandle depth = resourceData.activeDepthTexture;
                if (!depth.IsValid())
                    return;

                using IRasterRenderGraphBuilder builder = renderGraph.AddRasterRenderPass(
                    "Looga Occluder Depth Prepass",
                    out PassData passData,
                    _profilingSampler);
                var drawingSettings = new DrawingSettings(
                    DepthOnlyTagId,
                    new SortingSettings(cameraData.camera) { criteria = SortingCriteria.CommonOpaque });
                var filteringSettings = new FilteringSettings(
                    new RenderQueueRange(RenderQueueRange.opaque.lowerBound, (int)RenderQueue.AlphaTest - 1));
                passData.Renderers = renderGraph.CreateRendererList(
                    new RendererListParams(renderingData.cullResults, drawingSettings, filteringSettings));
                builder.UseRendererList(passData.Renderers);
                builder.SetRenderAttachmentDepth(depth, AccessFlags.Write);
                builder.SetRenderFunc(static (PassData data, RasterGraphContext context) =>
                    context.cmd.DrawRendererList(data.Renderers));
            }
        }

        private sealed class TransparentShadowReceiverPass : ScriptableRenderPass
        {
            // URP's cascade contract: 4 cascades and a no-op matrix. Levels beyond the fourth have no cascade.
            private const int UrpCascadeCount = 4;
            private const int UrpShadowMatrixCount = UrpCascadeCount + 1;
            private readonly ProfilingSampler _profilingSampler =
                new("Looga Shadows Bind Transparent Clipmaps");
            private readonly ProfilingSampler _fallbackSampler =
                new("Looga Shadows Paged Transparent Fallback");
            private readonly Matrix4x4[] _worldToShadow =
                new Matrix4x4[UrpShadowMatrixCount];
            private readonly Vector4[] _splitSpheres =
                new Vector4[UrpCascadeCount];
            private Vector4 _splitSphereRadii;
            private LoogaShadowResolvedSettings _settings;
            private Vector4 _shadowParams;
            private bool _pagedFallback;

            private sealed class PassData
            {
                public TextureHandle Atlas;
                public bool HasAtlas;
                public int ClipmapCount;
                public int AtlasResolution;
                public Matrix4x4[] WorldToShadow;
                public Vector4[] SplitSpheres;
                public Vector4 SplitSphereRadii;
                public Vector4 ShadowParams;
                public bool TransparentPages;
            }

            static TransparentShadowReceiverPass()
            {
                // A camera that this pass does not render must not keep the keyword of another camera's pages.
                RenderPipelineManager.beginCameraRendering += (_, _) =>
                    Shader.SetKeyword(LoogaShadowShaderIds.TransparentShadowPages, false);
            }

            public void Setup(
                LoogaShadowResolvedSettings settings,
                Matrix4x4[] worldToShadow,
                Vector4[] clipmapCenters,
                Vector4[] clipmapRadii,
                Vector4 shadowParams,
                bool pagedFallback)
            {
                _settings = settings;
                _shadowParams = shadowParams;
                _pagedFallback = pagedFallback;

                Matrix4x4 noOpShadowMatrix = Matrix4x4.zero;
                noOpShadowMatrix.m22 = SystemInfo.usesReversedZBuffer
                    ? 1f
                    : 0f;

                _splitSphereRadii = Vector4.zero;
                for (int level = 0; level < UrpCascadeCount; level++)
                {
                    bool active = level < settings.ClipmapCount;
                    _worldToShadow[level] = active
                        ? worldToShadow[level]
                        : noOpShadowMatrix;
                    _splitSpheres[level] = active
                        ? clipmapCenters[level]
                        : Vector4.zero;
                    _splitSphereRadii[level] = active
                        ? clipmapRadii[level].x * clipmapRadii[level].x
                        : 0f;
                }

                _worldToShadow[UrpCascadeCount] = noOpShadowMatrix;
            }

            public override void RecordRenderGraph(RenderGraph renderGraph, ContextContainer frameData)
            {
                UniversalResourceData resourceData = frameData.Get<UniversalResourceData>();
                bool hasAtlas = false;
                bool transparentPages = false;
                TextureHandle atlas = TextureHandle.nullHandle;
                if (frameData.Contains<LoogaShadowFrameData>())
                {
                    LoogaShadowFrameData shadowFrameData =
                        frameData.Get<LoogaShadowFrameData>();
                    hasAtlas =
                        shadowFrameData.HasShadowCasters &&
                        shadowFrameData.Clipmaps[0].IsValid();
                    if (hasAtlas)
                        atlas = shadowFrameData.Clipmaps[0];

                    // Paged levels: the opaque resolve read the static casters from pages. Transparent receivers
                    // read the atlas, so it gets the pages now.
                    // Without the fallback, transparent receivers that support it read the pages.
                    transparentPages = hasAtlas && !_pagedFallback && shadowFrameData.HasPagedLevels;
                    if (hasAtlas && _pagedFallback && shadowFrameData.HasPagedLevels)
                    {
                        RecordUnwrapPages(
                            renderGraph,
                            _fallbackSampler,
                            atlas,
                            shadowFrameData,
                            _settings.ClipmapCount);
                    }
                }

                using IRasterRenderGraphBuilder builder = renderGraph.AddRasterRenderPass(
                    "Looga Shadows Bind Transparent Clipmaps",
                    out PassData passData,
                    _profilingSampler);

                passData.Atlas = atlas;
                passData.HasAtlas = hasAtlas;
                passData.ClipmapCount = _settings.ClipmapCount;
                passData.AtlasResolution = _settings.AtlasResolution;
                passData.WorldToShadow = _worldToShadow;
                passData.SplitSpheres = _splitSpheres;
                passData.SplitSphereRadii = _splitSphereRadii;
                passData.ShadowParams = _shadowParams;
                passData.TransparentPages = transparentPages;

                builder.SetRenderAttachment(
                    resourceData.activeColorTexture,
                    0,
                    AccessFlags.ReadWrite);
                if (hasAtlas)
                    builder.UseTexture(atlas, AccessFlags.Read);
                builder.AllowGlobalStateModification(true);
                builder.AllowPassCulling(false);
                builder.SetRenderFunc(static (PassData data, RasterGraphContext context) =>
                {
                    context.cmd.SetKeyword(LoogaShadowShaderIds.TransparentShadowPages, data.TransparentPages);
                    if (!data.HasAtlas)
                    {
                        context.cmd.SetKeyword(
                            LoogaShadowShaderIds.MainLightShadowScreen,
                            false);
                        context.cmd.SetKeyword(
                            LoogaShadowShaderIds.MainLightShadows,
                            false);
                        context.cmd.SetKeyword(
                            LoogaShadowShaderIds.MainLightShadowCascades,
                            false);
                        return;
                    }

                    float inverseAtlasResolution =
                        1f / data.AtlasResolution;
                    float halfTexel = inverseAtlasResolution * 0.5f;

                    context.cmd.SetGlobalTexture(
                        "_MainLightShadowmapTexture",
                        data.Atlas);
                    context.cmd.SetGlobalMatrixArray(
                        LoogaShadowShaderIds.UrpMainLightWorldToShadow,
                        data.WorldToShadow);
                    context.cmd.SetGlobalVector(
                        LoogaShadowShaderIds.UrpCascadeShadowSplitSpheres0,
                        data.SplitSpheres[0]);
                    context.cmd.SetGlobalVector(
                        LoogaShadowShaderIds.UrpCascadeShadowSplitSpheres1,
                        data.SplitSpheres[1]);
                    context.cmd.SetGlobalVector(
                        LoogaShadowShaderIds.UrpCascadeShadowSplitSpheres2,
                        data.SplitSpheres[2]);
                    context.cmd.SetGlobalVector(
                        LoogaShadowShaderIds.UrpCascadeShadowSplitSpheres3,
                        data.SplitSpheres[3]);
                    context.cmd.SetGlobalVector(
                        LoogaShadowShaderIds.UrpCascadeShadowSplitSphereRadii,
                        data.SplitSphereRadii);
                    context.cmd.SetGlobalVector(
                        LoogaShadowShaderIds.UrpMainLightShadowOffset0,
                        new Vector4(
                            -halfTexel,
                            -halfTexel,
                            halfTexel,
                            -halfTexel));
                    context.cmd.SetGlobalVector(
                        LoogaShadowShaderIds.UrpMainLightShadowOffset1,
                        new Vector4(
                            -halfTexel,
                            halfTexel,
                            halfTexel,
                            halfTexel));
                    context.cmd.SetGlobalVector(
                        LoogaShadowShaderIds.UrpMainLightShadowmapSize,
                        new Vector4(
                            inverseAtlasResolution,
                            inverseAtlasResolution,
                            data.AtlasResolution,
                            data.AtlasResolution));
                    context.cmd.SetGlobalVector(
                        LoogaShadowShaderIds.UrpMainLightShadowParams,
                        data.ShadowParams);

                    context.cmd.SetKeyword(LoogaShadowShaderIds.MainLightShadowScreen, false);
                    context.cmd.SetKeyword(
                        LoogaShadowShaderIds.MainLightShadows,
                        data.ClipmapCount == 1);
                    context.cmd.SetKeyword(
                        LoogaShadowShaderIds.MainLightShadowCascades,
                        data.ClipmapCount > 1);
                    // URP's main-light pass no longer runs, so it no longer enables soft filtering for
                    // a soft main light. Only enable it: soft additional lights may have set it already.
                    if (data.ShadowParams.y > 0f)
                        context.cmd.SetKeyword(LoogaShadowShaderIds.SoftShadows, true);
                });
            }
        }

        private sealed class DebugOverlayPass : ScriptableRenderPass
        {
            private readonly ProfilingSampler _profilingSampler = new("Looga Shadows Debug Overlay");
            private Material _material;
            private LoogaShadowResolvedSettings _settings;
            private Matrix4x4[] _worldToShadow;
            private Vector4[] _clipmapCenters;
            private Vector4[] _clipmapRadii;
            private Vector4[] _clipmapRects;
            private Vector3 _lightDirection;
            private LoogaShadowDebugView _debugView;
            private LoogaShadowNormalsSource _normalsSource;
            private bool _requiresCameraNormals;
            private bool _normalsOctEncoded;

            private sealed class PassData
            {
                public TextureHandle Clipmap0;
                public TextureHandle Clipmap1;
                public TextureHandle Clipmap2;
                public TextureHandle Clipmap3;
                public TextureHandle DepthClipmap0;
                public TextureHandle DepthClipmap1;
                public TextureHandle DepthClipmap2;
                public TextureHandle DepthClipmap3;
                public TextureHandle RawVisibility;
                public TextureHandle ResolvedVisibility;
                public TextureHandle CameraDepth;
                public TextureHandle CameraNormals;
                public TextureHandle DebugSource;
                public Material Material;
                public int ShaderPass;
                public LoogaShadowResolvedSettings Settings;
                public Matrix4x4[] WorldToShadow;
                public Vector4[] ClipmapCenters;
                public Vector4[] ClipmapRadii;
                public Vector4[] ClipmapRects;
                public Vector3 LightDirection;
                public LoogaShadowNormalsSource NormalsSource;
                public bool RequiresCameraNormals;
                public bool NormalsOctEncoded;
            }

            public void Setup(
                Material material,
                LoogaShadowResolvedSettings settings,
                Matrix4x4[] worldToShadow,
                Vector4[] clipmapCenters,
                Vector4[] clipmapRadii,
                Vector4[] clipmapRects,
                Vector3 lightDirection,
                bool usesDeferredLighting,
                bool usesAccurateGBufferNormals)
            {
                _material = material;
                _settings = settings;
                _worldToShadow = worldToShadow;
                _clipmapCenters = clipmapCenters;
                _clipmapRadii = clipmapRadii;
                _clipmapRects = clipmapRects;
                _lightDirection = lightDirection;
                _debugView = settings.DebugView;
                _normalsSource = GetEffectiveNormalsSource(
                    settings.NormalsSource,
                    usesDeferredLighting);
                _requiresCameraNormals =
                    _normalsSource != LoogaShadowNormalsSource.ReconstructFromDepth;
                _normalsOctEncoded =
                    _requiresCameraNormals && usesAccurateGBufferNormals;
                ConfigureInput(GetRequiredInputs(_normalsSource));
            }

            public override void RecordRenderGraph(RenderGraph renderGraph, ContextContainer frameData)
            {
                if (_material == null || _debugView == LoogaShadowDebugView.Off)
                    return;

                if (!frameData.Contains<LoogaShadowFrameData>())
                    return;

                LoogaShadowFrameData shadowFrameData = frameData.Get<LoogaShadowFrameData>();
                TextureHandle clipmap0 = shadowFrameData.Clipmaps[0];
                TextureHandle clipmap1 = shadowFrameData.Clipmaps[1];
                TextureHandle clipmap2 = shadowFrameData.Clipmaps[2];
                TextureHandle clipmap3 = shadowFrameData.Clipmaps[3];
                TextureHandle depthClipmap0 = shadowFrameData.DepthClipmaps[0];
                TextureHandle depthClipmap1 = shadowFrameData.DepthClipmaps[1];
                TextureHandle depthClipmap2 = shadowFrameData.DepthClipmaps[2];
                TextureHandle depthClipmap3 = shadowFrameData.DepthClipmaps[3];
                TextureHandle rawVisibility = shadowFrameData.RawVisibility;
                TextureHandle resolvedVisibility = shadowFrameData.ResolvedVisibility;
                if (!clipmap0.IsValid() || !clipmap1.IsValid() ||
                    !clipmap2.IsValid() || !clipmap3.IsValid() ||
                    !depthClipmap0.IsValid() || !depthClipmap1.IsValid() ||
                    !depthClipmap2.IsValid() || !depthClipmap3.IsValid() ||
                    !rawVisibility.IsValid() || !resolvedVisibility.IsValid())
                    return;

                UniversalResourceData resourceData = frameData.Get<UniversalResourceData>();
                TextureHandle cameraDepth = resourceData.cameraDepthTexture.IsValid()
                    ? resourceData.cameraDepthTexture
                    : resourceData.activeDepthTexture;
                TextureHandle cameraNormals = GetNormalsTexture(
                    resourceData,
                    _normalsSource);
                if (!cameraDepth.IsValid() ||
                    (_requiresCameraNormals && !cameraNormals.IsValid()))
                    return;

                using IRasterRenderGraphBuilder builder = renderGraph.AddRasterRenderPass(
                    "Looga Shadows Debug Overlay",
                    out PassData passData,
                    _profilingSampler);

                passData.Clipmap0 = clipmap0;
                passData.Clipmap1 = clipmap1;
                passData.Clipmap2 = clipmap2;
                passData.Clipmap3 = clipmap3;
                passData.DepthClipmap0 = depthClipmap0;
                passData.DepthClipmap1 = depthClipmap1;
                passData.DepthClipmap2 = depthClipmap2;
                passData.DepthClipmap3 = depthClipmap3;
                passData.RawVisibility = rawVisibility;
                passData.ResolvedVisibility = resolvedVisibility;
                passData.CameraDepth = cameraDepth;
                passData.CameraNormals = cameraNormals;
                passData.DebugSource = _debugView switch
                {
                    LoogaShadowDebugView.RawVisibility => rawVisibility,
                    LoogaShadowDebugView.FinalVisibility or LoogaShadowDebugView.Penumbra
                        => resolvedVisibility,
                    _ => cameraDepth
                };
                passData.Material = _material;
                passData.ShaderPass = GetShaderPass(_debugView);
                passData.Settings = _settings;
                passData.WorldToShadow = _worldToShadow;
                passData.ClipmapCenters = _clipmapCenters;
                passData.ClipmapRadii = _clipmapRadii;
                passData.ClipmapRects = _clipmapRects;
                passData.LightDirection = _lightDirection;
                passData.NormalsSource = _normalsSource;
                passData.RequiresCameraNormals = _requiresCameraNormals;
                passData.NormalsOctEncoded = _normalsOctEncoded;
                builder.SetRenderAttachment(resourceData.activeColorTexture, 0, AccessFlags.Write);
                builder.UseTexture(clipmap0, AccessFlags.Read);
                builder.UseTexture(clipmap1, AccessFlags.Read);
                builder.UseTexture(clipmap2, AccessFlags.Read);
                builder.UseTexture(clipmap3, AccessFlags.Read);
                builder.UseTexture(depthClipmap0, AccessFlags.Read);
                builder.UseTexture(depthClipmap1, AccessFlags.Read);
                builder.UseTexture(depthClipmap2, AccessFlags.Read);
                builder.UseTexture(depthClipmap3, AccessFlags.Read);
                builder.UseTexture(rawVisibility, AccessFlags.Read);
                builder.UseTexture(resolvedVisibility, AccessFlags.Read);
                builder.UseTexture(cameraDepth, AccessFlags.Read);
                if (_requiresCameraNormals)
                    builder.UseTexture(cameraNormals, AccessFlags.Read);
                builder.UseAllGlobalTextures(true);
                builder.AllowGlobalStateModification(true);
                builder.AllowPassCulling(false);
                builder.SetRenderFunc(static (PassData data, RasterGraphContext context) =>
                {
                    RTHandle debugSource = data.DebugSource;
                    LoogaShadowResolvedSettings settings = data.Settings;
                    context.cmd.SetGlobalTexture(
                        "_LoogaVirtualShadowClipmap0",
                        data.Clipmap0);
                    context.cmd.SetGlobalTexture(
                        "_LoogaVirtualShadowClipmap1",
                        data.Clipmap1);
                    context.cmd.SetGlobalTexture(
                        "_LoogaVirtualShadowClipmap2",
                        data.Clipmap2);
                    context.cmd.SetGlobalTexture(
                        "_LoogaVirtualShadowClipmap3",
                        data.Clipmap3);
                    context.cmd.SetGlobalTexture(
                        "_LoogaVirtualShadowDepthClipmap0",
                        data.DepthClipmap0);
                    context.cmd.SetGlobalTexture(
                        "_LoogaVirtualShadowDepthClipmap1",
                        data.DepthClipmap1);
                    context.cmd.SetGlobalTexture(
                        "_LoogaVirtualShadowDepthClipmap2",
                        data.DepthClipmap2);
                    context.cmd.SetGlobalTexture(
                        "_LoogaVirtualShadowDepthClipmap3",
                        data.DepthClipmap3);
                    context.cmd.SetGlobalTexture(
                        "_LoogaVirtualShadowAtlas",
                        data.Clipmap0);
                    context.cmd.SetGlobalTexture(
                        "_LoogaVirtualShadowDepthAtlas",
                        data.DepthClipmap0);
                    context.cmd.SetGlobalMatrixArray(
                        LoogaShadowShaderIds.WorldToShadow,
                        data.WorldToShadow);
                    context.cmd.SetGlobalVectorArray(
                        LoogaShadowShaderIds.ClipmapCenters,
                        data.ClipmapCenters);
                    context.cmd.SetGlobalVectorArray(
                        LoogaShadowShaderIds.ClipmapRadii,
                        data.ClipmapRadii);
                    context.cmd.SetGlobalVectorArray(
                        LoogaShadowShaderIds.ClipmapRects,
                        data.ClipmapRects);
                    context.cmd.SetGlobalInteger(
                        LoogaShadowShaderIds.ClipmapCount,
                        settings.ClipmapCount);
                    context.cmd.SetGlobalVector(
                        LoogaShadowShaderIds.AtlasSize,
                        new Vector4(
                            settings.AtlasResolution,
                            1f / settings.AtlasResolution,
                            settings.TileResolution,
                            1f / settings.TileResolution));
                    context.cmd.SetGlobalVector(
                        LoogaShadowShaderIds.LightDirection,
                        new Vector4(
                            data.LightDirection.x,
                            data.LightDirection.y,
                            data.LightDirection.z,
                            0f));
                    context.cmd.SetGlobalVector(
                        LoogaShadowShaderIds.SampleCounts,
                        new Vector4(
                            settings.BlockerSampleCount,
                            settings.FilterSampleCount,
                            0f,
                            0f));
                    context.cmd.SetGlobalVector(
                        LoogaShadowShaderIds.SoftShadowData,
                        new Vector4(
                            settings.SourceAngularDiameter,
                            settings.Softness,
                            settings.MaximumPenumbra,
                            settings.ClipmapBlend));
                    context.cmd.SetGlobalVector(
                        LoogaShadowShaderIds.BiasData,
                        new Vector4(
                            settings.DepthBias,
                            settings.NormalBias,
                            settings.DepthRange,
                            0f));
                    context.cmd.SetGlobalVector(
                        LoogaShadowShaderIds.DistanceData,
                        new Vector4(
                            settings.ShadowDistance,
                            settings.ShadowDistance * LoogaShadowResolvedSettings.FadeStart,
                            0f,
                            0f));
                    context.cmd.SetGlobalInteger(
                        LoogaShadowShaderIds.NormalsSource,
                        (int)data.NormalsSource);
                    context.cmd.SetGlobalInteger(
                        LoogaShadowShaderIds.NormalsOctEncoded,
                        data.NormalsOctEncoded ? 1 : 0);
                    if (data.RequiresCameraNormals)
                    {
                        context.cmd.SetGlobalTexture(
                            LoogaShadowShaderIds.CameraNormalsTexture,
                            data.CameraNormals);
                    }
                    Blitter.BlitTexture(
                        context.cmd,
                        debugSource,
                        Vector2.one,
                        data.Material,
                        data.ShaderPass);
                });
            }

            private static int GetShaderPass(LoogaShadowDebugView debugView)
            {
                return debugView switch
                {
                    LoogaShadowDebugView.FinalVisibility => 1,
                    LoogaShadowDebugView.RawVisibility => 2,
                    LoogaShadowDebugView.Penumbra => 3,
                    LoogaShadowDebugView.ClipmapLevels => 4,
                    LoogaShadowDebugView.VirtualTexels => 5,
                    LoogaShadowDebugView.LinearDepth => 6,
                    LoogaShadowDebugView.WorldNormals => 7,
                    _ => 1
                };
            }
        }
    }
}
