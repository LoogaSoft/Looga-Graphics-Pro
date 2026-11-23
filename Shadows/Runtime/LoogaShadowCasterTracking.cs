using Unity.Profiling;
using UnityEngine;
using UnityEngine.Rendering;
using UnityEngine.SceneManagement;

namespace LoogaSoft.Shadows
{
    /// <summary>
    /// Automatic caster tracking: owns a <see cref="LoogaShadowRendererSource"/> for the shadow-casting MeshRenderers
    /// of the loaded scenes, so their shadows stay in the cached levels until they change, with no Static flags. A
    /// <see cref="LoogaShadowRendererFeature"/> with Automatic Caster Tracking asks for it in each render. The tracking
    /// starts on the next render and stops when no feature asked for it for <see cref="ReleaseRenders"/> renders and
    /// <see cref="ReleaseSeconds"/>.
    /// </summary>
    /// <remarks>
    /// The tracking owns a <see cref="LoogaShadowCasterScene"/> in every mode. It draws the generated renderers that
    /// are never saved (<see cref="LoogaSoft.Instancing.GeneratedShadowCasters"/>, for example hidden rock meshes) and,
    /// in Play mode and players, the tracked scene renderers (take-over). Its culling does not depend on the camera, so
    /// the level caches stay valid when the camera moves. Edit mode: no take-over of scene renderers, so the source
    /// writes only staticShadowCaster on them and the scene draws a copy of the resting ones; moving ones stay
    /// engine-dynamic. Unity saves that value, so Edit mode tracking runs only while the Looga Shadows editor assembly
    /// guards the saves (<see cref="EditModeSaveGuards"/>), and never while a player builds.
    /// A <see cref="LoogaShadowCasterSceneHost"/> or another owner of <see cref="LoogaShadowCasters.Scene"/> replaces
    /// the tracking: it starts only while no other scene is registered.
    /// </remarks>
    public static class LoogaShadowCasterTracking
    {
        // Game and Scene view renders and seconds without a request after which the tracking stops, for example after
        // the feature was turned off.
        private const int ReleaseRenders = 30;
        private const double ReleaseSeconds = 1.0;
        // In Edit mode the frame count can stand still while the views render. The source then updates at most at
        // this interval.
        private const double EditModeUpdateSeconds = 0.01;

        private static readonly ProfilerMarker SourceMarker = new("Looga Shadows Caster Scene Source");

        private static LoogaShadowCasterScene s_Scene;
        private static LoogaShadowRendererSource s_Source;
        private static int s_RenderCount;
        private static int s_RequestRender = -1;
        private static double s_RequestTime;
        private static int s_RequestLayer = 31;
        private static int s_UpdateFrame = -1;
        private static double s_UpdateTime;
        private static bool s_Hooked;

        /// <summary>True while the tracking runs.</summary>
        public static bool IsActive => s_Source != null;

        /// <summary>The scene of the tracking, or null when it is not active.</summary>
        public static LoogaShadowCasterScene Scene => s_Scene;

        /// <summary>The MeshRenderer source of the tracking, or null when it is not active.</summary>
        public static LoogaShadowRendererSource Source => s_Source;

        /// <summary>
        /// True while editor code removes the source's static marks around every save (the Looga Shadows editor
        /// assembly sets it at load). Edit mode tracking runs only then.
        /// </summary>
        public static bool EditModeSaveGuards { get; set; }

        /// <summary>
        /// Asks for the tracking in this render. <paramref name="cullLayer"/> is a layer that holds no renderers: the
        /// scene's cull draws every renderer of this layer.
        /// </summary>
        internal static void Request(int cullLayer)
        {
            if (!IsAllowed() || !SystemInfo.supportsComputeShaders)
                return;

            Hook();
            s_RequestRender = s_RenderCount;
            s_RequestTime = Time.realtimeSinceStartupAsDouble;
            s_RequestLayer = cullLayer;
        }

        /// <summary>Stops the tracking and restores the tracked renderers. A later request starts it again.</summary>
        public static void Release()
        {
            s_RequestRender = -1;
            Stop();
        }

        /// <summary>
        /// Sets staticShadowCaster back on the renderers that the tracking marked, for a save. The marks come back on
        /// the next update or with <see cref="ResumeStaticMarks"/>.
        /// </summary>
        public static void SuspendStaticMarks()
        {
            s_Source?.SuspendStaticMarks();
        }

        /// <summary>Sets the marks again after <see cref="SuspendStaticMarks"/>.</summary>
        public static void ResumeStaticMarks()
        {
            s_Source?.ResumeStaticMarks();
        }

        private static bool IsAllowed()
        {
            if (Application.isPlaying)
                return true;

#if UNITY_EDITOR
            return EditModeSaveGuards && !UnityEditor.BuildPipeline.isBuildingPlayer;
#else
            return false;
#endif
        }

        private static void Hook()
        {
            if (s_Hooked)
                return;

            s_Hooked = true;
            RenderPipelineManager.beginContextRendering += OnBeginContextRendering;
            SceneManager.sceneLoaded += OnSceneLoaded;
            Application.quitting += Release;
#if UNITY_EDITOR
            UnityEditor.EditorApplication.playModeStateChanged += OnPlayModeStateChanged;
#endif
        }

        // Once per frame, before the cameras cull: start or stop the tracking, then compare the tracked renderers
        // with the last frame.
        private static void OnBeginContextRendering(ScriptableRenderContext context, System.Collections.Generic.List<Camera> cameras)
        {
            // Previews, reflection probes and renders without a camera do not ask for the tracking: they do not count.
            if (!HasViewCamera(cameras))
                return;

            s_RenderCount++;
            int frame = Time.frameCount;
            double now = Time.realtimeSinceStartupAsDouble;
            if (frame == s_UpdateFrame && (Application.isPlaying || now - s_UpdateTime < EditModeUpdateSeconds))
                return;

            s_UpdateFrame = frame;
            s_UpdateTime = now;
            bool stale = s_RenderCount - s_RequestRender > ReleaseRenders && now - s_RequestTime > ReleaseSeconds;
            bool wanted = IsAllowed() && s_RequestRender >= 0 && !stale;
            if (!wanted || LoogaShadowCasters.Scene != s_Scene)
            {
                // Not wanted, or another owner has (or replaced) the scene.
                Stop();
                return;
            }

            if (s_Source == null)
                Start();

            using ProfilerMarker.AutoScope scope = SourceMarker.Auto();
            s_Source.Update();
            // The log keeps changes only for the dirty page trackers.
            s_Scene?.TrimChanges();
        }

        private static bool HasViewCamera(System.Collections.Generic.List<Camera> cameras)
        {
            foreach (Camera camera in cameras)
            {
                if (camera.cameraType == CameraType.Game || camera.cameraType == CameraType.SceneView)
                    return true;
            }

            return false;
        }

        private static void Start()
        {
            bool takeOver = Application.isPlaying;
            s_Scene = new LoogaShadowCasterScene { CullLayer = s_RequestLayer };
            s_Source = new LoogaShadowRendererSource(s_Scene, takeOver);
            s_Source.TrackScenes();
            s_Source.TrackGenerated();
            LoogaShadowCasters.Scene = s_Scene;
        }

        private static void Stop()
        {
            if (s_Source == null)
                return;

            if (s_Scene != null && LoogaShadowCasters.Scene == s_Scene)
                LoogaShadowCasters.Scene = null;

            s_Source.Dispose();
            s_Scene?.Dispose();
            s_Source = null;
            s_Scene = null;
        }

        private static void OnSceneLoaded(Scene loaded, LoadSceneMode mode)
        {
            s_Source?.TrackScenes();
        }

#if UNITY_EDITOR
        // Without a domain reload the static state stays over the Play mode exit. Before Play mode starts, the editor
        // stores the scenes for the restore at the exit: the Edit mode marks must not be in them.
        private static void OnPlayModeStateChanged(UnityEditor.PlayModeStateChange change)
        {
            if (change == UnityEditor.PlayModeStateChange.ExitingPlayMode ||
                change == UnityEditor.PlayModeStateChange.ExitingEditMode)
                Release();
        }
#endif
    }
}
