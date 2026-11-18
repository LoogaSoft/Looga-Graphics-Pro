using Unity.Collections;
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
        private const int MaximumClipmapCount = 4;

        // Each cached level redraws at most two exposed strips per frame, each culled by its own split. All levels can
        // be cached.
        private const int MaximumCachedLevels = MaximumClipmapCount;
        private const int MaximumStaticSplits = MaximumCachedLevels * LoogaShadowCasterCache.MaximumExposedRects;

        // Unity culls at most 6 shadow splits for one light (a point light uses all 6). CullShadowCasters rejected 8
        // ("perLightInfos[0] is referring to an invalid memory location"). The clipmap levels and the cache strips
        // share this budget, so the strips of one frame are at most 6 - clipmap count.
        private const int MaximumLightSplits = 6;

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
        private bool _pagedResolve;
        private bool _pagedTransparentFallback = true;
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
        private readonly int[] _staticSplitLevels = new int[MaximumStaticSplits];
        private readonly RectInt[] _staticSplitRects = new RectInt[MaximumStaticSplits];
        private int _staticSplitCount;

        // The exposed rect (index in the level's exposed rects) that a static split draws. -1: the split draws a rect
        // that the cache owes its engine casters, without a clear.
        private readonly int[] _staticSplitExposed = new int[MaximumStaticSplits];

        // The culling volume of each exposed rect, at level * MaximumExposedRects + rect.
        private readonly ShadowSplitData[] _exposedSplits = new ShadowSplitData[MaximumStaticSplits];

        // True when a cached level's cache has all its engine casters, so the level draws only dynamic engine casters.
        private readonly bool[] _engineCached = new bool[MaximumClipmapCount];

        // GPU-driven casters (LoogaShadowCasters): the views of this frame and the view of each exposed rect and level.
        private readonly LoogaShadowCasterViews _casterViews = new();
        private readonly int[] _exposedViews = new int[MaximumStaticSplits];
        private readonly int[] _levelViews = new int[MaximumClipmapCount];

        // The camera whose culling shadow distance OnCameraPreCull raised, and URP's own value.
        private Camera _raisedShadowDistanceCamera;
        private float _urpMaxShadowDistance;

        // The URP asset whose cascade count OnCameraPreCull lowered, and its own count.
        private UniversalRenderPipelineAsset _reducedCascadeAsset;
        private int _urpShadowCascadeCount;

        // The light whose instanced shadow culls OnCameraPreCull suspended for URP's cull.
        private Light _ignoredInstanceCullLight;
        private ClipmapAtlasPass _atlasPass;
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
            // PageCheck PagesVersusClipmaps: the atlas as the clipmap path draws it (cached levels unwrapped).
            public TextureHandle PageReferenceAtlas = TextureHandle.nullHandle;
            // The caches of the paged levels, whose static casters the atlas does not hold.
            public readonly TextureHandle[] PagedCaches = new TextureHandle[MaximumClipmapCount];
            public readonly RTHandle[] PagedCacheTextures = new RTHandle[MaximumClipmapCount];
            public readonly Vector4[] PagedCacheOffsets = new Vector4[MaximumClipmapCount];
            public Material CacheMaterial;
            public int TileResolution;
            public bool HasPagedLevels;
            public bool HasShadowCasters;

            public override void Reset()
            {
                for (int level = 0; level < MaximumClipmapCount; level++)
                {
                    Clipmaps[level] = TextureHandle.nullHandle;
                    DepthClipmaps[level] = TextureHandle.nullHandle;
                }
                RawVisibility = TextureHandle.nullHandle;
                ResolvedVisibility = TextureHandle.nullHandle;
                PageReferenceAtlas = TextureHandle.nullHandle;
                for (int level = 0; level < MaximumClipmapCount; level++)
                {
                    PagedCaches[level] = TextureHandle.nullHandle;
                    PagedCacheTextures[level] = null;
                }
                CacheMaterial = null;
                HasPagedLevels = false;
                HasShadowCasters = false;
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
        /// The clipmap levels, from the coarsest, that keep their static shadow casters in a cache (0 to 4). A change
        /// redraws the caches. A Looga Shadow Light profile override replaces this value for its light.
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
        /// Experimental (virtual shadow pages, phase 1): the cached levels (Cached Levels) keep their static
        /// casters in 128 x 128 texel pages of a physical pool, copied from the level caches only where a cache changed.
        /// Their atlas tiles take only the other casters (no per-frame unwrap of the caches), and the resolve reads the
        /// nearer of page and tile. The result must equal the clipmap resolve (PageCheck PagesVersusClipmaps).
        /// </summary>
        public bool PagedResolve
        {
            get => _pagedResolve;
            set => _pagedResolve = value;
        }

        /// <summary>
        /// Experimental: with PagedResolve, the caches of the paged levels are unwrapped into the atlas after the opaque
        /// resolve, so transparent receivers (URP's cascade path) see the static casters. Off: transparent receivers
        /// miss the paged static casters, which saves the unwrap (for measurements).
        /// </summary>
        public bool PagedTransparentFallback
        {
            get => _pagedTransparentFallback;
            set => _pagedTransparentFallback = value;
        }

        /// <summary>Pages copied into the pool in the last prepared frame (PagedResolve).</summary>
        public int LastCopiedPages => _pageTable?.LastCopiedPages ?? 0;

        /// <summary>Window pages with a physical page in the last prepared frame (PagedResolve).</summary>
        public int LastResidentPages => _pageTable?.LastResidentPages ?? 0;

        /// <summary>Window pages that merged dynamic casters, read back one or more frames late (PagedResolve).</summary>
        public int LastDynamicPages => _pageTable?.LastDynamicPages ?? 0;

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

            _atlasPass.renderPassEvent = (RenderPassEvent)((int)RenderPassEvent.BeforeRenderingShadows + 1);
            _transparentShadowReceiverPass.renderPassEvent = RenderPassEvent.BeforeRenderingTransparents;
            _debugOverlayPass.renderPassEvent = RenderPassEvent.AfterRenderingOpaques;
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
            LoogaShadowResolvedSettings settings = LoogaShadowResolvedSettings.Resolve(
                _settings,
                shadowLight);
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

            Camera camera = renderingData.cameraData.camera;
            int mainLightIndex = renderingData.lightData.mainLightIndex;
            if (camera == null || mainLightIndex < 0)
                return;

            VisibleLight visibleLight = renderingData.lightData.visibleLights[mainLightIndex];
            Light mainLight = visibleLight.light;
            if (mainLight == null || visibleLight.lightType != LightType.Directional || mainLight.shadows == LightShadows.None)
                return;

            LoogaShadowLightRegistry.TryGet(mainLight, out LoogaShadowLight shadowLight);
            LoogaShadowResolvedSettings settings = LoogaShadowResolvedSettings.Resolve(
                _settings,
                shadowLight);
            if (!ShouldRenderCamera(camera, settings.RenderSceneView))
                return;

            BuildClipmaps(camera, mainLight, settings);
            LoogaShadowPageTable pageTable = GetPageTable();
            FillPageSources(pageTable != null, settings.ClipmapCount);
            bool usesDeferredLighting = GetUsesDeferredLighting(renderer);
            bool usesAccurateGBufferNormals =
                usesDeferredLighting && GetUsesAccurateGBufferNormals(renderer);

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
                _staticSplits,
                _staticSplitLevels,
                _staticSplitRects,
                _staticSplitExposed,
                _staticSplitCount);
            _atlasPass.SetupCasters(_casterViews, _exposedViews, _levelViews);
            _atlasPass.SetupPages(
                _pageSources,
                pageTable != null && _pageMarkingEnabled && _pageCheck == LoogaShadowPageCheck.PagesVersusClipmaps);
            LoogaShadowCasters.SetDrawnLight(mainLight);

            float softShadowQuality = GetSoftShadowQuality(
                mainLight,
                renderingData.shadowData.supportsSoftShadows);
            Vector4 mainLightShadowParams = GetMainLightShadowParams(
                mainLight.shadowStrength,
                softShadowQuality,
                settings.ShadowDistance);

            _resolvePass.renderPassEvent = usesDeferredLighting
                ? (RenderPassEvent)((int)RenderPassEvent.AfterRenderingGbuffer + 1)
                : (RenderPassEvent)((int)RenderPassEvent.AfterRenderingPrePasses + 1);
            LoogaShadowPageMarking pageMarking = GetPageMarking();
            _resolvePass.Setup(
                _resolveMaterial,
                _receiverBounds,
                pageMarking,
                _pageOrigins,
                pageMarking != null ? _pageCheck : LoogaShadowPageCheck.Off,
                pageTable,
                _pageKeys,
                _pageSources,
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
                _halfResolutionResolve);
            _transparentShadowReceiverPass.Setup(
                settings,
                _worldToShadow,
                _clipmapCenters,
                _clipmapRadii,
                mainLightShadowParams,
                _pagedTransparentFallback);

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
                settings.DebugView,
                mainLight,
                settings.SettingsSource);
        }

        protected override void Dispose(bool disposing)
        {
            RestoreUrpShadowCascades();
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

        private LoogaShadowPageMarking GetPageMarking()
        {
            if (!_pageMarkingEnabled || _pageMarking == null)
                return null;

            if (!_pageMarking.IsSupported)
                _pageMarking.SetShader(Resources.Load<ComputeShader>(PageShaderResource));
            return _pageMarking.IsSupported ? _pageMarking : null;
        }

        private const int CacheUnwrapMaxShaderPass = 2;
        private static readonly int PagedCasterCacheId = Shader.PropertyToID("_LoogaShadowCasterCache");
        private static readonly int PagedCasterCacheOffsetId = Shader.PropertyToID("_LoogaShadowCasterCacheOffset");

        private sealed class UnwrapPagedCachesData
        {
            public readonly RTHandle[] CacheTextures = new RTHandle[MaximumClipmapCount];
            public readonly Vector4[] CacheOffsets = new Vector4[MaximumClipmapCount];
            public Material CacheMaterial;
            public MaterialPropertyBlock PropertyBlock;
            public int TileResolution;
            public int ClipmapCount;
        }

        // Unwraps the caches of the paged levels into their tiles of an atlas, under the casters that the tiles hold:
        // the result equals the clipmap path's tiles (cache unwrapped, then the other casters drawn over it).
        private static void RecordUnwrapPagedCaches(
            RenderGraph renderGraph,
            string passName,
            ProfilingSampler sampler,
            TextureHandle atlas,
            LoogaShadowFrameData shadowFrameData,
            int clipmapCount)
        {
            using IRasterRenderGraphBuilder builder = renderGraph.AddRasterRenderPass(
                passName,
                out UnwrapPagedCachesData passData,
                sampler);
            passData.CacheMaterial = shadowFrameData.CacheMaterial;
            passData.PropertyBlock ??= new MaterialPropertyBlock();
            passData.TileResolution = shadowFrameData.TileResolution;
            passData.ClipmapCount = clipmapCount;
            for (int level = 0; level < MaximumClipmapCount; level++)
            {
                TextureHandle cache = shadowFrameData.PagedCaches[level];
                passData.CacheTextures[level] = cache.IsValid() ? shadowFrameData.PagedCacheTextures[level] : null;
                passData.CacheOffsets[level] = shadowFrameData.PagedCacheOffsets[level];
                if (cache.IsValid())
                    builder.UseTexture(cache, AccessFlags.Read);
            }

            builder.SetRenderAttachmentDepth(atlas, AccessFlags.ReadWrite);
            builder.AllowPassCulling(false);
            builder.SetRenderFunc(static (UnwrapPagedCachesData data, RasterGraphContext context) =>
            {
                for (int level = 0; level < data.ClipmapCount; level++)
                {
                    if (data.CacheTextures[level] == null)
                        continue;

                    context.cmd.SetViewport(new Rect(
                        (level & 1) * data.TileResolution,
                        (level >> 1) * data.TileResolution,
                        data.TileResolution,
                        data.TileResolution));
                    data.PropertyBlock.SetTexture(PagedCasterCacheId, data.CacheTextures[level]);
                    data.PropertyBlock.SetVector(PagedCasterCacheOffsetId, data.CacheOffsets[level]);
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
                source.Cache = entry.Texture;
                source.WrapOffset = entry.WrapOffset;
                for (int rect = 0; rect < entry.ExposedCount; rect++)
                    source.AddChanged(entry.Exposed[rect]);

                for (int split = 0; split < _staticSplitCount; split++)
                {
                    if (_staticSplitLevels[split] == level && _staticSplitExposed[split] < 0)
                        source.AddChanged(_staticSplitRects[split]);
                }
            }
        }

        private LoogaShadowPageTable GetPageTable()
        {
            if (_pageTable == null)
                return null;

            // The pools are large (about 100 MB per camera for 4 levels), so they live only while pages are used.
            if (!_pagedResolve)
            {
                _pageTable.Dispose();
                return null;
            }

            if (!_pageTable.IsSupported)
                _pageTable.SetShader(Resources.Load<ComputeShader>(PageShaderResource));
            return _pageTable.IsSupported ? _pageTable : null;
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

        private void BuildClipmaps(Camera camera, Light light, LoogaShadowResolvedSettings settings)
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
            _staticSplitCount = 0;
            bool canCache = _casterCache != null && !camera.stereoEnabled && EnsureCasterCacheMaterial();
            _casterCache?.RemoveDestroyedCameras();

            for (int level = 0; level < MaximumClipmapCount; level++)
            {
                bool cached = canCache && level < settings.ClipmapCount && settings.IsCachedLevel(level);
                _levelModes[level] = LoogaCachedLevelMode.Uncached;
                _cachedLevels[level] = null;
                _engineCached[level] = false;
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

                float clipmapT = settings.ClipmapCount > 1
                    ? level / (settings.ClipmapCount - 1f)
                    : 0f;
                float coverageRatio = Mathf.Max(
                    settings.ShadowDistance / baseRadius,
                    1f);
                float radius = baseRadius * Mathf.Pow(coverageRatio, clipmapT);
                int clipmapResolution = settings.TileResolution;
                float worldTexelSize = radius * 2f / clipmapResolution;

                // The resolve shader hands receivers in the outer guard and blend band to the next
                // level (LoogaClipmapEdgeBlend), so only the inner square serves this level alone.
                float handoffLocal = ClipmapGuardTexels / clipmapResolution +
                    (level + 1 < settings.ClipmapCount ? settings.ClipmapBlend : 0f);
                float usableHalfExtent = radius * Mathf.Max(1f - 2f * handoffLocal, 0.25f);

                // Centre the level on the longest slice of the view frustum that fits its usable
                // square, the way cascades are fitted, so the texels land where the camera looks.
                FitFrustumSlice(
                    camera,
                    lightWorldToLocal,
                    nearDistance,
                    farDistance,
                    usableHalfExtent,
                    out Vector3 sliceMin,
                    out Vector3 sliceMax);
                Vector3 lightSpaceCenter = (sliceMin + sliceMax) * 0.5f;
                // The depth box is centred on the camera, not on the view slice, so turning the camera
                // does not move receivers in or out of the box.
                lightSpaceCenter.z = cameraLightDepth;

                // Keep the previous level inside this level's usable square, so its handoff band
                // always blends into valid texels here.
                if (level > 0)
                {
                    float slack = Mathf.Max(usableHalfExtent - previousRadius - worldTexelSize, 0f);
                    lightSpaceCenter.x = previousCenter.x +
                        Mathf.Clamp(lightSpaceCenter.x - previousCenter.x, -slack, slack);
                    lightSpaceCenter.y = previousCenter.y +
                        Mathf.Clamp(lightSpaceCenter.y - previousCenter.y, -slack, slack);
                }

                // Quantized origins keep texels stationary under sub-texel camera motion.
                float centerTexelX = Mathf.Floor(lightSpaceCenter.x / worldTexelSize);
                float centerTexelY = Mathf.Floor(lightSpaceCenter.y / worldTexelSize);
                lightSpaceCenter.x = centerTexelX * worldTexelSize;
                lightSpaceCenter.y = centerTexelY * worldTexelSize;
                previousCenter = new Vector2(lightSpaceCenter.x, lightSpaceCenter.y);
                previousRadius = radius;
                // The atlas transform keeps the light-space axes (no flip), so local texel (0, 0) is half a level
                // left of and below the centre texel.
                _pageOrigins[level] = new Vector4(
                    centerTexelX - clipmapResolution / 2,
                    centerTexelY - clipmapResolution / 2,
                    0f,
                    0f);

                // A cached level's depth values depend on the depth of its centre along the light.
                if (cached)
                {
                    lightSpaceCenter.z = _casterCache.HoldLightDepth(
                        camera,
                        level,
                        lightRotation,
                        lightSpaceCenter.z,
                        settings.DepthRange);
                }

                Vector3 center = lightLocalToWorld.MultiplyPoint3x4(lightSpaceCenter);
                Vector3 eye = center - lightDirection * settings.DepthRange * 0.5f;

                // Unity camera/view space looks down -Z, while Transform.forward is +Z.
                // Match Camera.worldToCameraMatrix so the orthographic projection's near/far
                // range and the receiver shadow transform use the same depth convention.
                Matrix4x4 view =
                    Matrix4x4.Scale(new Vector3(1f, 1f, -1f)) *
                    Matrix4x4.TRS(eye, lightRotation, Vector3.one).inverse;
                Matrix4x4 projection = Matrix4x4.Ortho(
                    -radius,
                    radius,
                    -radius,
                    radius,
                    0.01f,
                    settings.DepthRange);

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
                    DepthRow = _worldToShadow[level].GetRow(2)
                };
                _clipmapCenters[level] = new Vector4(center.x, center.y, center.z, radius);
                _clipmapRadii[level] = new Vector4(
                    radius,
                    worldTexelSize,
                    1f / worldTexelSize,
                    1f / clipmapResolution);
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
                    true);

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

            int stripBudget = Mathf.Min(MaximumStaticSplits, MaximumLightSplits - settings.ClipmapCount);
            for (int level = settings.ClipmapCount - 1; level >= 0; level--)
            {
                PendingCachePlan plan = _pendingCachePlans[level];
                if (!plan.Pending)
                    continue;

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

            // Splits left over after the exposed rects draw the engine casters that the caches owe, coarsest first.
            for (int level = settings.ClipmapCount - 1; level >= 0; level--)
            {
                LoogaShadowCasterCache.Level entry = _cachedLevels[level];
                if (entry == null)
                    continue;

                while (_staticSplitCount < stripBudget && LoogaShadowCasterCache.TryTakeDebt(entry, out RectInt rect))
                    AddStaticSplit(level, rect, -1, CreateCacheRectSplit(level, rect, settings, lightRotation, lightDirection));
                _engineCached[level] = entry.PlannedDebtCount == 0;
            }

            BuildCasterViews(camera, light, settings);
        }

        // The views of the registered GPU-driven casters: each exposed rect of a cached level, and each level.
        private void BuildCasterViews(Camera camera, Light light, LoogaShadowResolvedSettings settings)
        {
            _casterViews.Reset(camera, light, settings.AtlasResolution, new Vector2(1f, CasterSlopeBias));
            System.Array.Fill(_exposedViews, -1);
            System.Array.Fill(_levelViews, -1);
            if (LoogaShadowCasters.Casters.Count == 0)
                return;

            for (int level = 0; level < settings.ClipmapCount; level++)
            {
                LoogaShadowCasterCache.Level entry = _cachedLevels[level];
                float texelSize = _clipmapRadii[level].y;
                Vector4 casterBias = ClipmapAtlasPass.GetCasterShadowBias(texelSize, settings);
                // The packed atlas has the levels in a 2 x 2 grid (GetAtlasShadowTransform).
                Vector4 atlasRect = new((level & 1) * 0.5f, (level >> 1) * 0.5f, 0f, 0f);
                atlasRect.z = atlasRect.x + 0.5f;
                atlasRect.w = atlasRect.y + 0.5f;
                for (int rect = 0; entry != null && rect < entry.ExposedCount; rect++)
                {
                    int slot = level * LoogaShadowCasterCache.MaximumExposedRects + rect;
                    _exposedViews[slot] = _casterViews.Add(level, true, true, false, texelSize, _exposedSplits[slot],
                        _worldToShadow[level], atlasRect, casterBias);
                }

                // A level that uses its cache takes its static casters from the cache.
                _levelViews[level] = _casterViews.Add(level, false, entry == null, true, texelSize,
                    _clipmapSplits[level], _worldToShadow[level], atlasRect, casterBias);
            }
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
            LoogaShadowCasterCache.Key key = new(
                light.GetInstanceID(),
                lightRotation,
                _pendingCachePlans[level].Radius,
                resolution,
                settings.DepthRange,
                lightDepth,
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
                Mathf.Abs(casterBias.y) + worldTexelSize);
            if (_levelModes[level] == LoogaCachedLevelMode.Uncached)
                return;

            LoogaShadowCasterCache.Level entry = _casterCache.GetLevel(camera, level);
            _cachedLevels[level] = entry;
            for (int index = 0; index < entry.ExposedCount; index++)
            {
                RectInt rect = entry.Exposed[index];
                ShadowSplitData split = CreateCacheRectSplit(level, rect, settings, lightRotation, lightDirection);
                _exposedSplits[level * LoogaShadowCasterCache.MaximumExposedRects + index] = split;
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
            private ShadowSplitData[] _staticSplits;
            private int[] _staticSplitLevels;
            private RectInt[] _staticSplitRects;
            private int[] _staticSplitExposed;
            private int _staticSplitCount;
            private LoogaShadowCasterViews _casterViews;
            private int[] _exposedViews;
            private int[] _levelViews;
            private readonly TextureHandle[] _cacheHandles = new TextureHandle[MaximumClipmapCount];
            private readonly ProfilingSampler _casterSampler = new("Looga Shadows Prepare GPU Casters");

            private static readonly int CasterCacheId = Shader.PropertyToID("_LoogaShadowCasterCache");
            private static readonly int CasterCacheOffsetId = Shader.PropertyToID("_LoogaShadowCasterCacheOffset");
            private const int CacheClearShaderPass = 0;
            private const int CacheUnwrapShaderPass = 1;
            private LoogaShadowPageTable.LevelSource[] _pageSources;
            private bool _buildPageReference;

            public ClipmapAtlasPass()
            {
                EnsureCopyDepthPass();
            }

            public void Dispose()
            {
                _copyDepthPass?.Dispose();
                _copyDepthPass = null;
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
                public readonly RTHandle[] CacheTextures = new RTHandle[MaximumClipmapCount];
                public readonly Vector4[] CacheOffsets = new Vector4[MaximumClipmapCount];
                public readonly int[] LevelViews = new int[MaximumClipmapCount];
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
                ShadowSplitData[] staticSplits,
                int[] staticSplitLevels,
                RectInt[] staticSplitRects,
                int[] staticSplitExposed,
                int staticSplitCount)
            {
                _casterCacheMaterial = casterCacheMaterial;
                _levelModes = levelModes;
                _cachedLevels = cachedLevels;
                _engineCached = engineCached;
                _staticSplits = staticSplits;
                _staticSplitLevels = staticSplitLevels;
                _staticSplitRects = staticSplitRects;
                _staticSplitExposed = staticSplitExposed;
                _staticSplitCount = staticSplitCount;
            }

            // Paged levels skip the unwrap of their caches. The gate also needs the atlas as the clipmap path draws it.
            public void SetupPages(LoogaShadowPageTable.LevelSource[] pageSources, bool buildPageReference)
            {
                _pageSources = pageSources;
                _buildPageReference = buildPageReference;
            }

            private bool IsPaged(int level)
            {
                return _pageSources != null && _pageSources[level].Paged;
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
            private void RecordPrepareCasters(RenderGraph renderGraph)
            {
                if (!HasCasterViews)
                    return;

                using IUnsafeRenderGraphBuilder builder = renderGraph.AddUnsafePass(
                    "Looga Shadows Prepare GPU Casters",
                    out CasterPassData passData,
                    _casterSampler);
                passData.Views = _casterViews;
                builder.AllowPassCulling(false);
                builder.AllowGlobalStateModification(true);
                builder.SetRenderFunc(static (CasterPassData data, UnsafeGraphContext context) =>
                {
                    CommandBuffer cmd = CommandBufferHelpers.GetNativeCommandBuffer(context.cmd);
                    foreach (ILoogaShadowCaster caster in LoogaShadowCasters.Casters)
                        caster.PrepareShadowViews(cmd, data.Views);
                });
            }

            private sealed class CasterPassData
            {
                public LoogaShadowCasterViews Views;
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
                            context.cmd.SetViewProjectionMatrices(data.ViewMatrices[level], data.ProjectionMatrices[level]);
                            DrawCasters(context.cmd, data.Views, data.LevelViews[level], LoogaShadowCasterPass.Post);
                        }
                        context.cmd.SetGlobalDepthBias(0f, 0f);
                        context.cmd.SetViewProjectionMatrices(data.CameraView, data.CameraProjection);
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
                shadowFrameData.HasShadowCasters =
                    shadowCullResults.GetShadowCasterBounds(
                        _mainLightIndex,
                        out _) ||
                    HasCasterViews;
                if (!shadowFrameData.HasShadowCasters)
                    return;

                CullClipmapShadowCasters(
                    frameData.Get<CullContextData>(),
                    shadowCullResults,
                    frameData.Get<UniversalShadowData>().supportsAdditionalLightShadows);
                RecordPackedAtlas(
                    renderGraph,
                    frameData,
                    cameraData,
                    shadowCullResults,
                    shadowFrameData,
                    useRawShadowDepth);
            }

            private void RecordPackedAtlas(
                RenderGraph renderGraph,
                ContextContainer frameData,
                UniversalCameraData cameraData,
                CullingResults shadowCullResults,
                LoogaShadowFrameData shadowFrameData,
                bool useRawShadowDepth)
            {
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
                RecordCasterCaches(renderGraph, cameraData, shadowCullResults);

                IRasterRenderGraphBuilder builder = renderGraph.AddRasterRenderPass(
                    "Looga Shadows Render Clipmaps",
                    out PackedPassData passData,
                    _profilingSampler);
                passData.CacheMaterial = _casterCacheMaterial;
                passData.PropertyBlock ??= new MaterialPropertyBlock();
                passData.CasterViews = HasCasterViews ? _casterViews : null;
                for (int level = 0; level < _settings.ClipmapCount; level++)
                {
                    // A cached level takes its static casters from its cache and draws the others itself. While the
                    // cache owes engine casters, the level draws all its engine casters.
                    // A paged level's static casters live in its pages, so its tile takes only the other casters.
                    bool usesCache = UsesCache(level) && !IsPaged(level);
                    RendererListHandle rendererList = CreateShadowRendererList(
                        renderGraph,
                        shadowCullResults,
                        level,
                        UsesEngineCache(level) ? ShadowObjectsFilter.DynamicOnly : ShadowObjectsFilter.AllObjects);
                    passData.RendererLists[level] = rendererList;
                    passData.LevelViews[level] = _levelViews[level];
                    builder.UseRendererList(rendererList);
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

                builder.SetRenderAttachmentDepth(atlas, AccessFlags.Write);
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
                    for (int level = 0; level < data.Settings.ClipmapCount; level++)
                    {
                        int tileX = level & 1;
                        int tileY = level >> 1;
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
                        context.cmd.SetViewProjectionMatrices(
                            data.ViewMatrices[level],
                            data.ProjectionMatrices[level]);
                        if (data.CacheTextures[level] != null)
                        {
                            // Writes stored depths, which already carry the caster bias.
                            context.cmd.SetGlobalDepthBias(0f, 0f);
                            data.PropertyBlock.SetTexture(CasterCacheId, data.CacheTextures[level]);
                            data.PropertyBlock.SetVector(CasterCacheOffsetId, data.CacheOffsets[level]);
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
                        context.cmd.DrawRendererList(data.RendererLists[level]);
                        if (data.CasterViews != null)
                            DrawCasters(context.cmd, data.CasterViews, data.LevelViews[level]);
                    }
                    context.cmd.SetGlobalDepthBias(0f, 0f);
                    context.cmd.SetViewProjectionMatrices(data.CameraView, data.CameraProjection);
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
                RecordCasterPostPass(renderGraph, cameraData, atlas);
                PublishPagedCaches(shadowFrameData);
                if (_buildPageReference)
                    shadowFrameData.PageReferenceAtlas = RecordPageReferenceAtlas(renderGraph, atlas, descriptor, shadowFrameData);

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

            private sealed class PageReferenceCopyData
            {
                public TextureHandle Source;
                public TextureHandle Destination;
            }

            private void PublishPagedCaches(LoogaShadowFrameData shadowFrameData)
            {
                shadowFrameData.CacheMaterial = _casterCacheMaterial;
                shadowFrameData.TileResolution = _settings.TileResolution;
                for (int level = 0; level < _settings.ClipmapCount; level++)
                {
                    if (!IsPaged(level) || !_cacheHandles[level].IsValid())
                        continue;

                    Vector2Int wrapOffset = _cachedLevels[level].WrapOffset;
                    shadowFrameData.PagedCaches[level] = _cacheHandles[level];
                    shadowFrameData.PagedCacheTextures[level] = _cachedLevels[level].Texture;
                    shadowFrameData.PagedCacheOffsets[level] =
                        new Vector4(wrapOffset.x, wrapOffset.y, _settings.TileResolution, 0f);
                    shadowFrameData.HasPagedLevels = true;
                }
            }

            // The atlas as the clipmap path draws it: a copy of this frame's atlas with the caches of the paged levels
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

                RecordUnwrapPagedCaches(
                    renderGraph,
                    "Looga Shadows Page Check Atlas Unwrap",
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

                // An exposed rect is cleared and takes the GPU-driven casters. An owed rect takes only engine casters.
                public readonly bool[] Clears = new bool[MaximumPieces];
                public readonly bool[] HasRendererList = new bool[MaximumPieces];
                public readonly int[] CasterViews = new int[MaximumPieces];
                public LoogaShadowCasterViews Views;
                public int PieceCount;
                public Matrix4x4 View;
                public Vector4 ShadowBias;
                public Material Material;
                public Vector3 LightDirection;
                public Vector3 CameraPosition;
                public Matrix4x4 CameraView;
                public Matrix4x4 CameraProjection;
            }

            // Redraws the exposed rects of each cached level into its cache, and marks what the caches hold.
            private void RecordCasterCaches(
                RenderGraph renderGraph,
                UniversalCameraData cameraData,
                CullingResults shadowCullResults)
            {
                for (int level = 0; level < MaximumClipmapCount; level++)
                {
                    _cacheHandles[level] = TextureHandle.nullHandle;
                    if (level >= _settings.ClipmapCount || !UsesCache(level))
                        continue;

                    LoogaShadowCasterCache.Level entry = _cachedLevels[level];
                    _cacheHandles[level] = renderGraph.ImportTexture(entry.Texture);
                    if (entry.ExposedCount == 0 && !HasStaticSplit(level))
                    {
                        LoogaShadowCasterCache.Commit(entry);
                        continue;
                    }

                    using IRasterRenderGraphBuilder builder = renderGraph.AddRasterRenderPass(
                        "Looga Shadows Cache Static Casters",
                        out CachePassData passData,
                        _profilingSampler);
                    passData.PieceCount = 0;
                    passData.Views = HasCasterViews ? _casterViews : null;
                    for (int rect = 0; rect < entry.ExposedCount; rect++)
                    {
                        int view = _exposedViews[level * LoogaShadowCasterCache.MaximumExposedRects + rect];
                        AddCacheRect(renderGraph, builder, passData, shadowCullResults, entry, level,
                            entry.Exposed[rect], FindStaticSplit(level, rect), true, view);
                    }

                    for (int split = 0; split < _staticSplitCount; split++)
                    {
                        if (_staticSplitLevels[split] == level && _staticSplitExposed[split] < 0)
                        {
                            AddCacheRect(renderGraph, builder, passData, shadowCullResults, entry, level,
                                _staticSplitRects[split], split, false, -1);
                        }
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
                        for (int piece = 0; piece < data.PieceCount; piece++)
                        {
                            context.cmd.SetViewport(data.Viewports[piece]);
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
                            context.cmd.SetViewProjectionMatrices(data.View, data.Projections[piece]);
                            if (data.HasRendererList[piece])
                                context.cmd.DrawRendererList(data.RendererLists[piece]);
                            if (data.Views != null)
                                DrawCasters(context.cmd, data.Views, data.CasterViews[piece]);
                        }
                        context.cmd.SetGlobalDepthBias(0f, 0f);
                        context.cmd.SetViewProjectionMatrices(data.CameraView, data.CameraProjection);
                    });
                    LoogaShadowCasterCache.Commit(entry);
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
                int casterView)
            {
                int firstPiece = passData.PieceCount;
                AddCachePieces(
                    passData,
                    rect,
                    entry.WrapOffset,
                    _settings.TileResolution,
                    _clipmapRadii[level].x,
                    _settings.DepthRange);
                for (int piece = firstPiece; piece < passData.PieceCount; piece++)
                {
                    passData.Clears[piece] = clear;
                    passData.CasterViews[piece] = casterView;
                    passData.HasRendererList[piece] = split >= 0;
                    if (split < 0)
                        continue;

                    RendererListHandle rendererList = CreateShadowRendererList(
                        renderGraph,
                        shadowCullResults,
                        _settings.ClipmapCount + split,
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
                    passData.RendererList = CreateShadowRendererList(
                        renderGraph,
                        shadowCullResults,
                        level);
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
                        context.cmd.SetViewProjectionMatrices(
                            data.ViewMatrices[level],
                            data.ProjectionMatrices[level]);
                        context.cmd.DrawRendererList(data.RendererList);
                        context.cmd.SetGlobalDepthBias(0f, 0f);
                        context.cmd.SetViewProjectionMatrices(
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
            private static bool SupportsRawShadowDepthSampling()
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
                int mainLightSplitCount = _settings.ClipmapCount + _staticSplitCount;
                NativeArray<ShadowSplitData> splitBuffer = new(
                    mainLightSplitCount + visibleLights.Length * PointLightShadowSplitCount,
                    Allocator.Temp);
                int splitCount = 0;
                for (int level = 0; level < _settings.ClipmapCount; level++)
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
                for (int level = 0; level < _settings.ClipmapCount; level++)
                    texelSizes[level] = _clipmapRadii[level].y;
                for (int index = 0; index < _staticSplitCount; index++)
                    texelSizes[_settings.ClipmapCount + index] = _clipmapRadii[_staticSplitLevels[index]].y;
                // Cached levels draw static casters from their caches, so static instancing skips their splits. A
                // cache that owes engine casters takes them from the level split.
                int dynamicOnlySplits = 0;
                for (int level = 0; level < _settings.ClipmapCount; level++)
                {
                    if (UsesEngineCache(level))
                        dynamicOnlySplits |= 1 << level;
                }
                // The static strips fill the caches, which stay between frames.
                int persistentSplits = 0;
                for (int index = 0; index < _staticSplitCount; index++)
                    persistentSplits |= 1 << (_settings.ClipmapCount + index);
                LoogaSoft.Instancing.InstanceShadowSplits.SetTexelSizes(
                    _mainLight.light,
                    texelSizes,
                    dynamicOnlySplits,
                    persistentSplits);

                cullContextData.CullShadowCasters(
                    cullResults,
                    new ShadowCastersCullingInfos
                    {
                        perLightInfos = perLightInfos,
                        splitBuffer = splitBuffer.GetSubArray(0, splitCount)
                    });
            }

            private RendererListHandle CreateShadowRendererList(
                RenderGraph renderGraph,
                CullingResults shadowCullResults,
                int splitIndex,
                ShadowObjectsFilter objectsFilter = ShadowObjectsFilter.AllObjects)
            {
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

        private sealed class ResolvePass : ScriptableRenderPass
        {
            private const int ResolveShaderPass = 0;
            private const int DenoiseShaderPass = 8;
            private const int RefilterShaderPass = 9;
            private const int UpsampleShaderPass = 10;
            private const string PageCheckKeyword = "_LOOGA_PAGE_CHECK";
            private const string PagesKeyword = "_LOOGA_SHADOW_PAGES";
            private readonly ProfilingSampler _profilingSampler = new("Looga Shadows Resolve Virtual Clipmaps");
            private Material _material;
            private LoogaShadowReceiverBounds _receiverBounds;
            private LoogaShadowPageMarking _pageMarking;
            private Vector4[] _pageOrigins;
            private LoogaShadowPageCheck _pageCheck;
            private LoogaShadowPageTable _pageTable;
            private LoogaShadowPageTable.LevelKey[] _pageKeys;
            private LoogaShadowPageTable.LevelSource[] _pageSources;
            private LocalKeyword _pagesKeyword;
            private LoogaShadowResolvedSettings _settings;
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
                public LoogaShadowPageMarking PageMarking;
                public LoogaShadowPageMarking.CameraState PageFrame;
                public Vector4[] PageOrigins;
                public LoogaShadowPageCheck PageCheck;
                public TextureHandle PageCheckReference;
                public LoogaShadowPageTable PageTable;
                public LoogaShadowPageTable.CameraState PageTableFrame;
                public LocalKeyword PagesKeyword;
                public TextureHandle PageReferenceAtlas;
            }

            // One bilateral denoise pass along a direction in pixels of the source texture.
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

            private sealed class FullyLitPassData
            {
            }

            public void Setup(
                Material material,
                LoogaShadowReceiverBounds receiverBounds,
                LoogaShadowPageMarking pageMarking,
                Vector4[] pageOrigins,
                LoogaShadowPageCheck pageCheck,
                LoogaShadowPageTable pageTable,
                LoogaShadowPageTable.LevelKey[] pageKeys,
                LoogaShadowPageTable.LevelSource[] pageSources,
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
                bool halfResolution)
            {
                _material = material;
                _receiverBounds = receiverBounds;
                _pageMarking = pageMarking;
                _pageOrigins = pageOrigins;
                _pageCheck = pageCheck;
                _pageTable = pageTable;
                _pageKeys = pageKeys;
                _pageSources = pageSources;
                _pagesKeyword = new LocalKeyword(material.shader, PagesKeyword);
                _halfResolution = halfResolution;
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
                ConfigureInput(_readsDepthAttachment ? inputs & ~ScriptableRenderPassInput.Depth : inputs);
            }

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
                LoogaShadowPageMarking.CameraState pageFrame = _pageMarking?.RecordPass(
                    renderGraph,
                    cameraData,
                    cameraDepth,
                    _settings,
                    _worldToShadow,
                    _clipmapRadii,
                    _pageOrigins,
                    _pageCheck);

                RenderTextureDescriptor descriptor = cameraData.cameraTargetDescriptor;
                descriptor.depthStencilFormat = GraphicsFormat.None;
                descriptor.depthBufferBits = 0;
                descriptor.msaaSamples = 1;
                descriptor.graphicsFormat = GraphicsFormat.R16G16_SFloat;
                descriptor.useMipMap = false;
                descriptor.autoGenerateMips = false;
                // At half resolution the filter and its denoise reuse the half resolution blocker textures.
                TextureHandle rawTarget = _halfResolution ? TextureHandle.nullHandle : renderGraph.CreateTexture(
                    new TextureDesc(descriptor)
                    {
                        name = "Looga Main Light Shadow Raw",
                        clearBuffer = true,
                        clearColor = Color.white,
                        filterMode = FilterMode.Point,
                        wrapMode = TextureWrapMode.Clamp
                    });
                TextureHandle denoiseTarget = _halfResolution ? TextureHandle.nullHandle : renderGraph.CreateTexture(
                    new TextureDesc(descriptor)
                    {
                        name = "Looga Main Light Shadow Horizontal Reconstruction",
                        clearBuffer = true,
                        clearColor = Color.white,
                        filterMode = FilterMode.Point,
                        wrapMode = TextureWrapMode.Clamp
                    });
                TextureHandle target = renderGraph.CreateTexture(new TextureDesc(descriptor)
                {
                    name = "Looga Main Light Shadow",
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
                    clearBuffer = false,
                    filterMode = FilterMode.Point,
                    wrapMode = TextureWrapMode.Clamp
                });
                TextureHandle blockerDenoiseTarget = renderGraph.CreateTexture(new TextureDesc(halfDescriptor)
                {
                    name = "Looga Main Light Shadow Penumbra Reconstruction",
                    clearBuffer = false,
                    filterMode = FilterMode.Point,
                    wrapMode = TextureWrapMode.Clamp
                });

                shadowFrameData.RawVisibility = _halfResolution ? target : rawTarget;
                shadowFrameData.ResolvedVisibility = target;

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
                passData.PageMarking = _pageMarking;
                passData.PageFrame = pageFrame;
                passData.PageOrigins = _pageOrigins;
                passData.PageTable = _pageTable;
                passData.PageTableFrame = _pageTable?.Prepare(
                    cameraData.camera,
                    _settings.ClipmapCount,
                    _settings.TileResolution,
                    _pageOrigins,
                    _pageKeys,
                    _pageSources);
                passData.PagesKeyword = _pagesKeyword;
                passData.PageReferenceAtlas = shadowFrameData.PageReferenceAtlas;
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
                if (!_halfResolution)
                {
                    builder.UseTexture(rawTarget, AccessFlags.ReadWrite);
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
                    if (paged)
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

            private static void Resolve(
                UnsafeCommandBuffer command,
                PassData data,
                LoogaShadowPageCheck pageCheck,
                bool paged,
                RTHandle atlasOverride = null)
            {
                CommandBufferHelpers.GetNativeCommandBuffer(command).SetKeyword(data.Material, data.PagesKeyword, paged);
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
                    RenderBufferLoadAction.DontCare,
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
                ApplySettings(command, data);
                if (pageCheck != LoogaShadowPageCheck.Off && pageCheck != LoogaShadowPageCheck.PagesVersusClipmaps)
                    command.SetGlobalBuffer(LoogaShadowShaderIds.PageMarks, data.PageFrame.Buffer);
                if (paged || pageCheck != LoogaShadowPageCheck.Off)
                    command.SetGlobalVectorArray(LoogaShadowShaderIds.PageOrigins, data.PageOrigins);
                command.SetGlobalInteger(
                    LoogaShadowShaderIds.PageCheckMode,
                    pageCheck == LoogaShadowPageCheck.PagesVersusClipmaps ? 0 : (int)pageCheck);
                // Half resolution: blocker search, then its denoise. The passes end in blockerTarget.
                command.SetRenderTarget(
                    blockerTarget,
                    RenderBufferLoadAction.DontCare,
                    RenderBufferStoreAction.Store);
                Blitter.BlitTexture(command, depthClipmap0, Vector2.one, data.Material, ResolveShaderPass);
                DenoiseInto(command, data.Material, blockerTarget, blockerDenoiseTarget, new Vector4(1f, 0f, 0f, 0f));
                DenoiseInto(command, data.Material, blockerDenoiseTarget, blockerTarget, new Vector4(0f, 1f, 0f, 0f));
                DenoiseInto(command, data.Material, blockerTarget, blockerDenoiseTarget, new Vector4(2f, 0f, 0f, 0f));
                DenoiseInto(command, data.Material, blockerDenoiseTarget, blockerTarget, new Vector4(0f, 2f, 0f, 0f));

                if (data.HalfResolution)
                {
                    // Half resolution: filter into the free blocker texture, denoise, then upsample with depth.
                    command.SetRenderTarget(
                        blockerDenoiseTarget,
                        RenderBufferLoadAction.DontCare,
                        RenderBufferStoreAction.Store);
                    Blitter.BlitTexture(command, blockerTarget, Vector2.one, data.Material, RefilterShaderPass);
                    DenoiseInto(command, data.Material, blockerDenoiseTarget, blockerTarget, new Vector4(1f, 0f, 0f, 0f));
                    DenoiseInto(command, data.Material, blockerTarget, blockerDenoiseTarget, new Vector4(0f, 1f, 0f, 0f));
                    command.SetRenderTarget(
                        target,
                        RenderBufferLoadAction.DontCare,
                        RenderBufferStoreAction.Store);
                    Blitter.BlitTexture(command, blockerDenoiseTarget, Vector2.one, data.Material, UpsampleShaderPass);
                    FinishResolve(command, data);
                    return;
                }

                // Full resolution: filter with the upsampled penumbra, then denoise it.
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
                command.SetRenderTarget(
                    denoiseTarget,
                    RenderBufferLoadAction.DontCare,
                    RenderBufferStoreAction.Store);
                command.SetGlobalVector(
                    LoogaShadowShaderIds.DenoiseDirection,
                    new Vector4(1f, 0f, 0f, 0f));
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
                    new Vector4(0f, 1f, 0f, 0f));
                Blitter.BlitTexture(
                    command,
                    denoiseTarget,
                    Vector2.one,
                    data.Material,
                    DenoiseShaderPass);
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
                    new Vector4(settings.BlockerSampleCount, settings.FilterSampleCount, 0f, 0f));
                command.SetGlobalVector(
                    LoogaShadowShaderIds.SoftShadowData,
                    new Vector4(
                        settings.SourceAngularDiameter,
                        settings.Softness,
                        settings.MaximumPenumbra,
                        settings.ClipmapBlend));
                command.SetGlobalVector(
                    LoogaShadowShaderIds.BiasData,
                    new Vector4(settings.DepthBias, settings.NormalBias, settings.DepthRange, 0f));
                command.SetGlobalVector(
                    LoogaShadowShaderIds.DistanceData,
                    new Vector4(settings.ShadowDistance, settings.ShadowDistance * 0.9f, 0f, 0f));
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
            private const int UrpShadowMatrixCount = MaximumClipmapCount + 1;
            private readonly ProfilingSampler _profilingSampler =
                new("Looga Shadows Bind Transparent Clipmaps");
            private readonly ProfilingSampler _fallbackSampler =
                new("Looga Shadows Paged Transparent Fallback");
            private readonly Matrix4x4[] _worldToShadow =
                new Matrix4x4[UrpShadowMatrixCount];
            private readonly Vector4[] _splitSpheres =
                new Vector4[MaximumClipmapCount];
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
                for (int level = 0; level < MaximumClipmapCount; level++)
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

                _worldToShadow[MaximumClipmapCount] = noOpShadowMatrix;
            }

            public override void RecordRenderGraph(RenderGraph renderGraph, ContextContainer frameData)
            {
                UniversalResourceData resourceData = frameData.Get<UniversalResourceData>();
                bool hasAtlas = false;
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
                    // read the atlas, so it gets the caches now.
                    if (hasAtlas && _pagedFallback && shadowFrameData.HasPagedLevels)
                    {
                        RecordUnwrapPagedCaches(
                            renderGraph,
                            "Looga Shadows Paged Transparent Fallback",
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
                            settings.ShadowDistance * 0.9f,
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
