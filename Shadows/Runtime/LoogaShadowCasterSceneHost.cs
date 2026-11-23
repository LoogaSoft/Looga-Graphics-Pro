using UnityEngine;
using UnityEngine.SceneManagement;

namespace LoogaSoft.Shadows
{
    /// <summary>
    /// Experimental: owns a <see cref="LoogaShadowCasterScene"/> in Play mode and players, registers it with Looga
    /// Shadows (<see cref="LoogaShadowCasters.Scene"/>) and feeds it the shadow-casting MeshRenderers of the loaded
    /// scenes. Their shadows then stay in the level caches until they change, with no Static flags. The host does
    /// nothing in Edit mode: there the take-over of the renderers' shadow modes could be saved into a scene.
    /// The shadow renderer feature does the same by default (Automatic Caster Tracking,
    /// <see cref="LoogaShadowCasterTracking"/>); use the host only for its own limits. It replaces the tracking.
    /// </summary>
    [DisallowMultipleComponent]
    [AddComponentMenu("Looga/Shadows/Looga Shadow Caster Scene")]
    public sealed class LoogaShadowCasterSceneHost : MonoBehaviour
    {
        [Tooltip("A layer that holds no renderers. The scene's cull draws every renderer of this layer.")]
        [Range(0, 31)]
        [SerializeField] private int _cullLayer = 31;

        [Tooltip("Track the shadow-casting MeshRenderers of the loaded scenes, also of scenes that load later.")]
        [SerializeField] private bool _trackSceneRenderers = true;

        [Tooltip("Instances that one frame uploads at most (160 bytes each). Later changes wait for the next frames.")]
        [Min(1)]
        [SerializeField] private int _maximumUploadsPerFrame = 16384;

        [Tooltip("Renderers whose state (enabled, active, mesh, materials) one frame checks. " +
                 "0 = an eighth of the renderers (at least 64).")]
        [Min(0)]
        [SerializeField] private int _pollPerFrame;

        private LoogaShadowCasterScene _scene;
        private LoogaShadowRendererSource _source;

        /// <summary>The scene of the host, or null when the host is not active.</summary>
        public LoogaShadowCasterScene Scene => _scene;

        /// <summary>The MeshRenderer source of the host, or null when the host is not active.</summary>
        public LoogaShadowRendererSource Source => _source;

        #region Built-in
        private void OnEnable()
        {
            if (!SystemInfo.supportsComputeShaders)
                return;
            // The host replaces the automatic tracking of the shadow renderer feature, for example to set its own
            // upload and poll limits. The tracking does not start again while the host's scene is registered.
            if (LoogaShadowCasterTracking.IsActive)
                LoogaShadowCasterTracking.Release();
            if (LoogaShadowCasters.Scene != null)
            {
                Debug.LogWarning("Looga Shadows already has a caster scene. This host stays inactive.", this);
                return;
            }

            _scene = new LoogaShadowCasterScene { CullLayer = _cullLayer, MaximumUploadsPerFrame = _maximumUploadsPerFrame };
            _source = new LoogaShadowRendererSource(_scene, true) { PollPerFrame = _pollPerFrame };
            if (_trackSceneRenderers)
            {
                _source.TrackScenes();
                SceneManager.sceneLoaded += OnSceneLoaded;
            }

            _source.TrackGenerated();

            LoogaShadowCasters.Scene = _scene;
        }

        private static readonly Unity.Profiling.ProfilerMarker SourceMarker = new("Looga Shadows Caster Scene Source");

        private void LateUpdate()
        {
            if (_source == null)
                return;

            using Unity.Profiling.ProfilerMarker.AutoScope scope = SourceMarker.Auto();
            _source.Update();
            // The log keeps changes only for the dirty page trackers.
            _scene.TrimChanges();
        }

        private void OnDisable()
        {
            SceneManager.sceneLoaded -= OnSceneLoaded;
            if (_scene == null)
                return;

            if (LoogaShadowCasters.Scene == _scene)
            {
                LoogaShadowCasters.Scene = null;
            }

            _source.Dispose();
            _scene.Dispose();
            _source = null;
            _scene = null;
        }
        #endregion

        private void OnSceneLoaded(Scene loaded, LoadSceneMode mode)
        {
            _source?.TrackScenes();
        }
    }
}
