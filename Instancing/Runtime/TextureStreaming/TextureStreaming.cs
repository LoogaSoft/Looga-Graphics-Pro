using System;
using System.Collections.Generic;
using UnityEngine;
using UnityEngine.Experimental.Rendering;
using UnityEngine.Rendering;

namespace LoogaSoft.Instancing
{
    /// <summary>Statistics of the last texture streaming update.</summary>
    public readonly struct TextureStreamingStats
    {
        /// <summary>Cameras that the update used.</summary>
        public int Views { get; }
        /// <summary>Streamed textures that Looga instance draws request.</summary>
        public int Textures { get; }
        /// <summary>Memory of the requested mips of these textures, in MB.</summary>
        public float WantedMegabytes { get; }
        /// <summary>Memory of these textures with all mips, in MB.</summary>
        public float FullMegabytes { get; }
        /// <summary>The Unity mipmap streaming budget that the update set, in MB.</summary>
        public float BudgetMegabytes { get; }
        /// <summary>Prototype parts without a UV density. Their textures request mip 0.</summary>
        public int PartsWithoutDensity { get; }
        /// <summary>Main thread time of the update in all its frames, in milliseconds.</summary>
        public float UpdateMilliseconds { get; }
        /// <summary>False when Mipmap Streaming is off in the Quality settings. Requests then do nothing.</summary>
        public bool UnityStreamingActive { get; }
        /// <summary>The most main thread time in one frame since the streaming started, in milliseconds.</summary>
        public float PeakMilliseconds { get; }
        /// <summary>Placement grids and world cell sets rebuilt since the domain load.</summary>
        public int PlacementRebuilds { get; }
        public int CellRebuilds { get; }

        internal TextureStreamingStats(int views, int textures, float wanted, float full, float budget, int withoutDensity,
            float milliseconds, bool active, float peak, int placementRebuilds, int cellRebuilds)
        {
            PeakMilliseconds = peak;
            PlacementRebuilds = placementRebuilds;
            CellRebuilds = cellRebuilds;
            Views = views;
            Textures = textures;
            WantedMegabytes = wanted;
            FullMegabytes = full;
            BudgetMegabytes = budget;
            PartsWithoutDensity = withoutDensity;
            UpdateMilliseconds = milliseconds;
            UnityStreamingActive = active;
        }
    }

    /// <summary>
    /// Looga texture mip streaming. Looga instance draws (BRG and virtual geometry) are not Unity Renderers, so Unity
    /// mipmap streaming cannot calculate their mip levels. This system requests them, as Unreal's texture streamer
    /// does: for each prototype part, the nearest placement distance, the submesh UV density, the material tiling and
    /// the camera give the mip that one screen pixel needs. Unity loads the mips and keeps the memory budget.
    /// </summary>
    /// <remarks>
    /// The budget is the wanted memory plus a cache. In a player, Unity releases unwanted mips only when the texture
    /// memory goes over the budget. Unity rebuilds a streamed GPU texture with only its resident mips, so code that
    /// samples explicit mips must add the resident offset.
    /// </remarks>
    public static class TextureStreaming
    {
        internal interface IMipRequests
        {
            void Request(Texture2D texture, int mip);
            void Clear(Texture2D texture);
        }

        internal struct View
        {
            internal Vector3 Position;
            // Screen pixels per meter at a distance of one meter (perspective) or at any distance (orthographic).
            internal float PixelsPerMeter;
            internal bool Orthographic;
            // QualitySettings.lodBias / (2 tan(fov / 2)): screen relative height per meter of size at one meter.
            internal float LodScale;
            // Virtual geometry draws this camera.
            internal bool VirtualGeometry;
        }

        private sealed class UnityMipRequests : IMipRequests
        {
            public void Request(Texture2D texture, int mip)
            {
                if (texture) texture.requestedMipmapLevel = mip;
            }

            public void Clear(Texture2D texture)
            {
                if (texture) texture.ClearRequestedMipmapLevel();
            }
        }

        private const float Megabyte = 1048576f;
        // Cameras that did not render for this long leave the view list.
        private const double ViewLifetime = 2.0;
        // A budget change smaller than this does not write the Quality settings.
        private const float BudgetStep = 8f;
        // Edit mode texture budget in MB: no cap. Edit mode releases unwanted mips through discard instead.
        private const float EditorBudget = 1048576f;
        // Seconds between updates that camera cuts start (20 per second at most).
        private const double MinimumCutInterval = 0.05;
        // Seconds to the next update while a prototype waits for its nearest distance.
        private const double WaitingInterval = 0.1;
        // An update takes about this many frames (Unreal: r.Streaming.FramesForFullUpdate = 5).
        private const int UpdateFrames = 5;
        // The least time of an update in one frame, in milliseconds. A small world then needs fewer frames.
        private const double MinimumStep = 0.1;
        private const int MaximumNearestViews = 8;
        // LOD transitions can fade in slightly before their threshold.
        private const float LodStartMargin = 0.9f;

        /// <summary>Editor hook: marks a changed density table dirty so that the project saves it.</summary>
        internal static Action<UvDensityTable> DensitiesChanged;
        internal static IMipRequests Requests = new UnityMipRequests();
        // Tests use runtime textures, which cannot stream.
        internal static bool IncludeNonStreamed;
        // Tests: the clock and the keep time without a settings asset.
        internal static Func<double> Clock = () => Time.realtimeSinceStartupAsDouble;
        internal static float TestKeepSeconds;

        /// <summary>Diagnostics: what decided the wanted mip of each texture. Null (the default) records nothing.</summary>
        public static Dictionary<Texture2D, TextureMipReason> Reasons;

        /// <summary>
        /// True (default): plants that virtual geometry draws use the distance of the nearest instance and only their LOD0
        /// textures. False: they use the world cells and all levels. For comparisons. The value is not saved.
        /// </summary>
        public static bool UseNearestInstances = true;

        private static int _qualityMipBias;
        private static TextureStreamingSettings _settings;
        private static double _nextUpdate;
        private static double _lastUpdate;
        // The main thread time of the running update, of the last complete update, and the largest time in one frame.
        private static double _runningMilliseconds;
        private static double _lastMilliseconds;
        private static float _peakMilliseconds;
        private static bool _oldDiscard;
        private static float _oldBudget;
        private static readonly Dictionary<Camera, (View View, double Time)> Cameras = new();
        private static readonly Dictionary<Camera, (Vector3 Position, double Time)> UpdatedPositions = new();
        private static readonly Dictionary<Camera, bool> VirtualGeometryCameras = new();
        // The finest mip that each texture had and when the draws last wanted it.
        private static readonly Dictionary<Texture2D, (int Mip, double Time)> Held = new();
        // Diagnostics: the reasons of the held mips.
        private static readonly Dictionary<Texture2D, TextureMipReason> HeldReasons = new();
        private static readonly List<Texture2D> Released = new();
        private static readonly List<View> Views = new();
        private static Dictionary<Texture2D, int> _requested = new();
        private static Dictionary<Texture2D, int> _wanted = new();
        private static readonly Dictionary<Material, (Texture2D Texture, float Tile)[]> MaterialTextures = new();
        private static readonly HashSet<EntityId> RecordedMeshes = new();
        private static readonly List<int> PropertyIds = new();
        private static readonly Dictionary<Texture2D, int> Pins = new();
        private static readonly TextureStreamingUpdate Update = new();
        // Main thread sections of an update: the draws and the results, and the request writes.
        private static readonly Unity.Profiling.ProfilerMarker ComputeMarker = new("Looga.Texture Streaming Compute");
        private static readonly Unity.Profiling.ProfilerMarker ApplyMarker = new("Looga.Texture Streaming Apply");

        /// <summary>
        /// Mips removed from all textures as a graphics option: 1 is half the width and height, also up close. It is not saved.
        /// Textures that a Unity Renderer or a content read needs finer keep the finer mip.
        /// </summary>
        public static int QualityMipBias
        {
            get => _qualityMipBias;
            set
            {
                int bias = Mathf.Max(value, 0);
                if (bias == _qualityMipBias) return;

                _qualityMipBias = bias;
                // The finer mips of the old level leave the memory at once.
                Held.Clear();
                HeldReasons.Clear();
                Update.End();
                _nextUpdate = 0;
            }
        }

        /// <summary>Statistics of the last update.</summary>
        public static TextureStreamingStats Stats { get; private set; }

        /// <summary>
        /// True while the streaming runs: the project has a <see cref="TextureStreamingSettings"/> asset named
        /// <see cref="TextureStreamingSettings.ResourceName"/> in a Resources folder.
        /// </summary>
        public static bool IsActive => _settings;

        #region Content Reads
        /// <summary>
        /// The size and mip count of the GPU texture that shaders see. Unity rebuilds a streamed texture, and a texture with a
        /// mipmap limit, with only its resident mips, so explicit mip levels must use this size, not the full one.
        /// </summary>
        public static Vector3Int ResidentSize(Texture texture)
        {
            if (!texture) return Vector3Int.zero;

            int top = texture switch
            {
                Texture2D { streamingMipmaps: true } streamed => streamed.loadedMipmapLevel,
                Texture2D limited => limited.activeMipmapLimit,
                Texture2DArray array => array.activeMipmapLimit,
                _ => 0
            };
            top = Mathf.Clamp(top, 0, Mathf.Max(0, texture.mipmapCount - 1));
            return new Vector3Int(Mathf.Max(1, texture.width >> top), Mathf.Max(1, texture.height >> top),
                Mathf.Max(1, texture.mipmapCount - top));
        }

        /// <summary>
        /// Keeps a texture at the mip that a content read of the given width needs, until <see cref="Release"/>.
        /// Code that reads texture content (alpha maps, bakes) calls it, retries later while it returns false and
        /// calls <see cref="Release"/> after the read. Calling it again for the same texture adds nothing.
        /// </summary>
        /// <returns>True when that mip is resident (or the texture does not stream).</returns>
        public static bool RequireForRead(Texture2D texture, int readWidth)
        {
            if (!texture) return false;
            if (!texture.streamingMipmaps || !QualitySettings.streamingMipmapsActive) return true;

            int mip = Mathf.Clamp(Mathf.FloorToInt(Mathf.Log(Mathf.Max(1f, texture.width / (float)Mathf.Max(1, readWidth)), 2f)),
                0, texture.mipmapCount - 1);
            if (!Pins.TryGetValue(texture, out int pinned) || mip < pinned)
            {
                Pins[texture] = mip;
                Requests.Request(texture, _requested.TryGetValue(texture, out int current) ? Mathf.Min(mip, current) : mip);
            }
            return texture.loadedMipmapLevel <= mip;
        }

        /// <summary>Ends a <see cref="RequireForRead"/>. The texture returns to the mip that the draws want.</summary>
        public static void Release(Texture2D texture)
        {
            if (!texture || !Pins.Remove(texture)) return;

            if (_requested.TryGetValue(texture, out int current))
            {
                Requests.Request(texture, current);
            }
            else
            {
                Requests.Clear(texture);
            }
        }
        #endregion

        #region Lifetime
        // Players start before the first scene. The editor starts through the editor assembly after each domain load.
        [RuntimeInitializeOnLoadMethod(RuntimeInitializeLoadType.BeforeSceneLoad)]
        private static void StartPlayer()
        {
            if (Application.isEditor) return;

            Begin(Resources.Load<TextureStreamingSettings>(TextureStreamingSettings.ResourceName));
        }

        /// <summary>Starts the streaming with the project settings asset. Nothing happens without one.</summary>
        internal static void Begin(TextureStreamingSettings settings)
        {
            if (settings == _settings) return;
            if (_settings) End();
            if (!settings) return;

            _settings = settings;
            _nextUpdate = 0;
            _peakMilliseconds = 0f;
            _oldBudget = QualitySettings.streamingMipmapsMemoryBudget;
            _oldDiscard = Texture.streamingTextureDiscardUnusedMips;
            if (Application.isEditor && !Application.isPlaying && settings.EditorDiscardUnusedMips)
            {
                Texture.streamingTextureDiscardUnusedMips = true;
            }
            RenderPipelineManager.beginCameraRendering += OnBeginCameraRendering;
            InstancePrototypeCompiler.SourceAssetsChanged += OnSourceAssetsChanged;
        }

        internal static void End()
        {
            if (!_settings) return;

            RenderPipelineManager.beginCameraRendering -= OnBeginCameraRendering;
            InstancePrototypeCompiler.SourceAssetsChanged -= OnSourceAssetsChanged;
            Update.End();
            foreach (Texture2D texture in _requested.Keys) Requests.Clear(texture);
            _requested.Clear();
            _wanted.Clear();
            Held.Clear();
            HeldReasons.Clear();
            Cameras.Clear();
            UpdatedPositions.Clear();
            VirtualGeometryCameras.Clear();
            MaterialTextures.Clear();
            TextureStreamingDistances.Clear();
            QualitySettings.streamingMipmapsMemoryBudget = _oldBudget;
            Texture.streamingTextureDiscardUnusedMips = _oldDiscard;
            _settings = null;
        }

        // Tests: forgets requests and caches without writing to the textures.
        internal static void ResetState()
        {
            Update.End();
            _requested.Clear();
            _wanted.Clear();
            Held.Clear();
            HeldReasons.Clear();
            TestKeepSeconds = 0f;
            Clock = () => Time.realtimeSinceStartupAsDouble;
            MaterialTextures.Clear();
            RecordedMeshes.Clear();
            Pins.Clear();
            TextureStreamingDistances.Clear();
        }

        private static void OnSourceAssetsChanged(ICollection<EntityId> instanceIds)
        {
            MaterialTextures.Clear();
            RecordedMeshes.Clear();
        }
        #endregion

        #region Update
        // Every render path raises the camera event, also single camera requests (captures).
        private static void OnBeginCameraRendering(ScriptableRenderContext context, Camera camera)
        {
            if (!_settings) return;
            if (!camera || (camera.cameraType != CameraType.Game && camera.cameraType != CameraType.SceneView)) return;

            double now = Time.realtimeSinceStartupAsDouble;
            Cameras[camera] = (CreateView(camera), now);
            bool cut = !UpdatedPositions.TryGetValue(camera, out var last) ||
                (camera.transform.position - last.Position).sqrMagnitude > _settings.CutDistance * _settings.CutDistance;
            // A cut reads all draws in one frame, but at most every MinimumCutInterval: a very fast camera cuts every frame.
            bool atOnce = cut && now - _lastUpdate >= MinimumCutInterval;
            if (!atOnce && Update.IsRunning)
            {
                ContinueUpdate(StepMilliseconds, false);
                return;
            }
            if (!atOnce && now < _nextUpdate) return;

            CollectViews(now);
            if (Views.Count == 0) return;

            BeginUpdate(Views);
            // Edit mode can draw a camera only once (a capture), so there the update does not wait for a later frame.
            ContinueUpdate(atOnce ? double.PositiveInfinity : StepMilliseconds, atOnce && !Application.isPlaying);
        }

        // An even part of the main thread time that the last update needed.
        private static double StepMilliseconds => Math.Max(MinimumStep, _lastMilliseconds / UpdateFrames);

        // Lists the views of the live cameras for an update that starts now.
        private static void CollectViews(double now)
        {
            _lastUpdate = now;
            _nextUpdate = now + _settings.UpdateInterval;
            Views.Clear();
            var stale = new List<Camera>();
            foreach (var pair in Cameras)
            {
                if (!pair.Key || now - pair.Value.Time > ViewLifetime)
                {
                    stale.Add(pair.Key);
                    continue;
                }
                View view = pair.Value.View;
                Views.Add(view);
                // A moving camera also requests the place where it will be (Unreal streams ahead of motion too).
                Vector3 position = pair.Key.transform.position;
                if (UpdatedPositions.TryGetValue(pair.Key, out var previous) && now > previous.Time &&
                    now - previous.Time < ViewLifetime && _settings.LookaheadSeconds > 0f)
                {
                    Vector3 velocity = (position - previous.Position) / (float)(now - previous.Time);
                    if (velocity.sqrMagnitude > 1f)
                    {
                        View ahead = view;
                        ahead.Position = position + velocity * _settings.LookaheadSeconds;
                        Views.Add(ahead);
                    }
                }
                UpdatedPositions[pair.Key] = (position, now);
            }
            foreach (Camera old in stale)
            {
                Cameras.Remove(old);
                UpdatedPositions.Remove(old);
                // A destroyed camera. A camera that only paused keeps its last result.
                if (!old) VirtualGeometryCameras.Remove(old);
            }
        }

        /// <summary>
        /// Diagnostics: the mips that Looga instance draws want for the cameras. Writes no requests and no budget.
        /// </summary>
        /// <param name="includeNonStreamed">Also list textures without "Stream Mipmap Levels".</param>
        /// <param name="wanted">Receives each texture with its wanted mip. The method clears it first.</param>
        /// <returns>The number of prototype parts without a UV density.</returns>
        public static int ComputeWantedMips(IReadOnlyList<Camera> cameras, bool includeNonStreamed,
            Dictionary<Texture2D, int> wanted)
        {
            var views = new List<View>(cameras.Count);
            foreach (Camera camera in cameras)
            {
                if (camera) views.Add(CreateView(camera));
            }
            var update = new TextureStreamingUpdate();
            update.Begin(views, _settings, includeNonStreamed, Clock(), wanted);
            update.Continue(double.PositiveInfinity, true);
            update.End();
            return update.PartsWithoutDensity;
        }

        /// <summary>
        /// Computes the wanted mips for the views, writes the changed requests and sets the budget, all at once.
        /// </summary>
        internal static void UpdateRequests(IReadOnlyList<View> views)
        {
            BeginUpdate(views);
            ContinueUpdate(double.PositiveInfinity, true);
        }

        internal static void BeginUpdate(IReadOnlyList<View> views)
        {
            _runningMilliseconds = 0.0;
            // Unity can reset the flag (for example when the Quality settings apply again), so it is set each update.
            if (_settings && _settings.EditorDiscardUnusedMips && Application.isEditor && !Application.isPlaying &&
                !Texture.streamingTextureDiscardUnusedMips)
            {
                Texture.streamingTextureDiscardUnusedMips = true;
            }
            Update.Begin(views, _settings, IncludeNonStreamed, Clock(), _wanted);
        }

        /// <summary>
        /// Continues the running update for about the given time. The requests change when the update is complete.
        /// </summary>
        /// <param name="wait">True: the calculation runs now, on this thread, and not on a worker thread.</param>
        /// <returns>True when the update is complete.</returns>
        internal static bool ContinueUpdate(double milliseconds, bool wait)
        {
            double start = Time.realtimeSinceStartupAsDouble;
            bool complete;
            using (ComputeMarker.Auto()) complete = Update.Continue(milliseconds, wait);
            if (complete) FinishUpdate(start);
            double step = (Time.realtimeSinceStartupAsDouble - start) * 1000.0;
            if (!complete) _runningMilliseconds += step;
            _peakMilliseconds = Mathf.Max(_peakMilliseconds, (float)step);
            return complete;
        }

        // Writes the results of the complete update. Its last step began at the start time.
        private static void FinishUpdate(double start)
        {
            using (ApplyMarker.Auto()) Apply();
            RequestNearest(Update.Views);
            float wanted = 0f, full = 0f;
            foreach (var pair in _requested)
            {
                if (!pair.Key) continue;
                wanted += MipBytes(pair.Key, pair.Value) / Megabyte;
                full += MipBytes(pair.Key, 0) / Megabyte;
            }
            float budget = SetBudget(wanted);
            if (Update.Waiting) _nextUpdate = Math.Min(_nextUpdate, _lastUpdate + WaitingInterval);
            Update.End();
            double step = (Time.realtimeSinceStartupAsDouble - start) * 1000.0;
            _lastMilliseconds = _runningMilliseconds + step;
            Stats = new TextureStreamingStats(Update.Views.Count, _requested.Count, wanted, full, budget,
                Update.PartsWithoutDensity, (float)_lastMilliseconds, QualitySettings.streamingMipmapsActive,
                Mathf.Max(_peakMilliseconds, (float)step), TextureStreamingDistances.PlacementRebuilds,
                TextureStreamingDistances.CellRebuilds);
        }

        // Starts the search of the nearest instances for the next update.
        private static void RequestNearest(IReadOnlyList<View> views)
        {
            IInstanceVirtualGeometrySink sink = InstanceVirtualGeometryHost.ActiveSink;
            if (sink == null) return;

            Span<Vector3> positions = stackalloc Vector3[Mathf.Min(views.Count, MaximumNearestViews)];
            for (int v = 0; v < positions.Length; v++)
            {
                positions[v] = views[v].Position;
            }
            sink.RequestNearest(positions);
        }

        // The mip that the last complete update requested for a texture.
        internal static bool TryGetRequest(Texture2D texture, out int mip)
        {
            return _requested.TryGetValue(texture, out mip);
        }

        // Writes changed requests and clears the requests that no draw wants any more.
        private static void Apply()
        {
            foreach (var pin in Pins)
            {
                if (!pin.Key) continue;
                _wanted[pin.Key] = _wanted.TryGetValue(pin.Key, out int mip) ? Mathf.Min(mip, pin.Value) : pin.Value;
            }
            Hold();
            foreach (var pair in _wanted)
            {
                if (!_requested.TryGetValue(pair.Key, out int previous) || previous != pair.Value)
                {
                    Requests.Request(pair.Key, pair.Value);
                }
            }
            foreach (Texture2D texture in _requested.Keys)
            {
                if (!_wanted.ContainsKey(texture)) Requests.Clear(texture);
            }
            (_requested, _wanted) = (_wanted, _requested);
            _wanted.Clear();
        }

        // A texture keeps its finest recent mip for the keep time after the draws want a coarser one (or none), so
        // flying back and forth does not load the same mips again.
        private static void Hold()
        {
            double now = Clock();
            float keep = _settings ? _settings.KeepSeconds : TestKeepSeconds;
            var wanted = new List<KeyValuePair<Texture2D, int>>(_wanted);
            foreach (var pair in wanted)
            {
                if (Held.TryGetValue(pair.Key, out var held) && held.Mip < pair.Value && now - held.Time < keep)
                {
                    _wanted[pair.Key] = held.Mip;
                    if (Reasons != null && HeldReasons.TryGetValue(pair.Key, out TextureMipReason heldReason))
                    {
                        Reasons[pair.Key] = heldReason;
                    }
                    continue;
                }
                // The keep time starts at the last wish of a draw, so a part that waits does not start it again.
                if (Update.Kept.Contains(pair.Key) && Held.ContainsKey(pair.Key)) continue;

                Held[pair.Key] = (pair.Value, now);
                if (Reasons != null && Reasons.TryGetValue(pair.Key, out TextureMipReason reason))
                {
                    HeldReasons[pair.Key] = reason;
                }
            }
            Released.Clear();
            foreach (var pair in Held)
            {
                if (_wanted.ContainsKey(pair.Key)) continue;
                if (pair.Key && now - pair.Value.Time < keep)
                {
                    _wanted[pair.Key] = pair.Value.Mip;
                }
                else
                {
                    Released.Add(pair.Key);
                }
            }
            foreach (Texture2D texture in Released)
            {
                Held.Remove(texture);
                HeldReasons.Remove(texture);
            }
        }

        // Budget = the memory that the desired mips need, at least the non-streamed textures and the wanted mips, plus
        // the cache. Unity releases unwanted mips only above it.
        private static float SetBudget(float wantedMegabytes)
        {
            if (!_settings) return QualitySettings.streamingMipmapsMemoryBudget;

            // Edit mode releases unwanted mips at once (discard), so the budget only must not cut wanted mips. A fixed
            // value also keeps the saved Quality settings unchanged.
            if (Application.isEditor && !Application.isPlaying)
            {
                if (QualitySettings.streamingMipmapsMemoryBudget < EditorBudget)
                {
                    QualitySettings.streamingMipmapsMemoryBudget = EditorBudget;
                }
                return EditorBudget;
            }

            float desired = Texture.desiredTextureMemory / Megabyte;
            float required = Texture.nonStreamingTextureMemory / Megabyte + wantedMegabytes;
            float budget = Mathf.Max(desired, required) + _settings.CacheMegabytes;
            if (Mathf.Abs(QualitySettings.streamingMipmapsMemoryBudget - budget) > BudgetStep)
            {
                QualitySettings.streamingMipmapsMemoryBudget = budget;
            }
            return QualitySettings.streamingMipmapsMemoryBudget;
        }
        #endregion

        #region Mips
        /// <summary>
        /// The mip that one screen pixel needs: log2 of the texels per pixel, plus the bias, clamped to the mip chain.
        /// </summary>
        internal static int WantedMip(int textureSize, int mipCount, float metersPerUv, float distance, in View view,
            int bias)
        {
            if (!(metersPerUv > 0f) || mipCount <= 1) return 0;

            float pixelsPerMeter = view.Orthographic ? view.PixelsPerMeter : view.PixelsPerMeter / Mathf.Max(distance, 0.1f);
            float texelsPerPixel = textureSize / (metersPerUv * pixelsPerMeter);
            int mip = Mathf.FloorToInt(Mathf.Log(Mathf.Max(texelsPerPixel, 1f), 2f)) + bias;
            return Mathf.Clamp(mip, 0, mipCount - 1);
        }

        /// <summary>
        /// The nearest distance at which a LOD level can draw: where the screen height of the smallest instance falls
        /// below the threshold of the level before it. Zero for LOD 0 and when the size or scale is unknown.
        /// </summary>
        internal static float LodStartDistance(InstancePrototype prototype, int lod, float minScale, in View view)
        {
            if (lod <= 0 || view.Orthographic || prototype.PercentageLods != 0 || !(minScale > 0f)) return 0f;
            if (lod > prototype.Thresholds.Length) return 0f;

            float threshold = prototype.Thresholds[lod - 1];
            if (!(threshold > 0f)) return 0f;

            return prototype.LodSize * minScale * view.LodScale * prototype.LodBias / threshold * LodStartMargin;
        }

        /// <summary>
        /// Keeps whether virtual geometry drew the camera in its last culling. The sink knows it only during a culling,
        /// and the streaming updates before it.
        /// </summary>
        internal static void SetVirtualGeometryCamera(Camera camera, bool drawn)
        {
            if (VirtualGeometryCameras.TryGetValue(camera, out bool last) && last == drawn) return;

            VirtualGeometryCameras[camera] = drawn;
        }

        internal static View CreateView(Camera camera)
        {
            float height = Mathf.Max(1, camera.pixelHeight);
            bool virtualGeometry = InstanceVirtualGeometryHost.ActiveSink != null &&
                VirtualGeometryCameras.TryGetValue(camera, out bool drawn) && drawn;
            if (camera.orthographic)
            {
                return new View
                {
                    Position = camera.transform.position,
                    PixelsPerMeter = height / (2f * Mathf.Max(camera.orthographicSize, 0.001f)),
                    Orthographic = true,
                    VirtualGeometry = virtualGeometry
                };
            }
            float tangent = Mathf.Tan(camera.fieldOfView * Mathf.Deg2Rad * 0.5f);
            return new View
            {
                Position = camera.transform.position,
                PixelsPerMeter = height / (2f * tangent),
                LodScale = QualitySettings.lodBias / (2f * tangent),
                VirtualGeometry = virtualGeometry
            };
        }

        private static long MipBytes(Texture2D texture, int first)
        {
            long total = 0;
            for (int mip = Mathf.Max(0, first); mip < texture.mipmapCount; mip++)
            {
                total += (long)GraphicsFormatUtility.ComputeMipmapSize(Mathf.Max(1, texture.width >> mip),
                    Mathf.Max(1, texture.height >> mip), texture.graphicsFormat);
            }
            return total;
        }
        #endregion

        #region Data
        // Texture2D properties with mips of a material, with their tiling (the larger axis).
        internal static (Texture2D Texture, float Tile)[] GetMaterialTextures(Material material)
        {
            if (!material) return Array.Empty<(Texture2D, float)>();
            if (MaterialTextures.TryGetValue(material, out var cached)) return cached;

            var list = new List<(Texture2D, float)>();
            material.GetTexturePropertyNameIDs(PropertyIds);
            foreach (int id in PropertyIds)
            {
                if (material.GetTexture(id) is not Texture2D texture || texture.mipmapCount <= 1) continue;

                Vector2 tiling = material.GetTextureScale(id);
                list.Add((texture, Mathf.Max(Mathf.Max(Mathf.Abs(tiling.x), Mathf.Abs(tiling.y)), 0.0001f)));
            }
            cached = list.ToArray();
            MaterialTextures[material] = cached;
            return cached;
        }

        // Editor: stores the measured densities of all submeshes of a mesh in the table, once per session.
        internal static void Record(Mesh mesh, UvDensityTable table)
        {
            if (!table || !Application.isEditor || !RecordedMeshes.Add(mesh.GetEntityId())) return;

            var values = new float[mesh.subMeshCount];
            for (int i = 0; i < values.Length; i++)
            {
                float value = MeshUvDensity.Resolve(mesh, i, 0, table, out UvDensitySource source);
                values[i] = source == UvDensitySource.Measured ? value : 0f;
            }
            if (table.Set(mesh, 0, values)) DensitiesChanged?.Invoke(table);
        }
        #endregion
    }
}
