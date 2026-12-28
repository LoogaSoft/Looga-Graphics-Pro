using System;
using LoogaSoft.Shadows;
using UnityEngine;
using UnityEngine.Rendering;
using UnityEngine.Rendering.RenderGraphModule;
using UnityEngine.Rendering.Universal;

namespace LoogaSoft.SunRays
{
    /// <summary>
    /// Ray-traced shadows of the sun, with the method of MegaLights in Unreal Engine 5.8. It is on by default. The rays replace the
    /// filter of Looga Shadows on the opaque surfaces. Fog, water and other transparent surfaces still read the shadow pages.
    /// </summary>
    /// <remarks>
    /// The rays need a graphics card with ray tracing hardware (<see cref="IsSupported"/>). On another card, Looga Shadows draws all
    /// shadows, as with <see cref="Rays"/> = 0. One camera at a time has the rays: a Game camera, or a Scene view while no Game
    /// camera renders.
    /// </remarks>
    public static class LoogaSunRays
    {
        /// <summary>The rays of each half resolution pixel without a choice of the player.</summary>
        public const int DefaultRays = 4;
        public const int MaximumRays = 4;

        private static int s_Rays = DefaultRays;
        private static bool s_PretendsNoHardware;
        private static SunRaySource s_Source;

        /// <summary>The rays of each half resolution pixel at a shadow edge, 1 to 4. 0 = the shadow pages draw all shadows.</summary>
        public static int Rays
        {
            get => s_Rays;
            set
            {
                s_Rays = Mathf.Clamp(value, 0, MaximumRays);
                Refresh();
            }
        }

        /// <summary>
        /// Computes the shadows on the async compute queue while the GPU draws the shadow pages and computes the ambient occlusion, the
        /// global illumination and the reflections. The shadows are the same. It works only in a player: the Unity editor runs async
        /// compute on the graphics queue, where it has no gain.
        /// </summary>
        public static bool AsyncCompute { get; set; }

        // The editor has the same order of the passes, but on one queue.
        internal static bool StartsEarly => AsyncCompute && SystemInfo.supportsAsyncCompute;

        /// <summary>True when the graphics card can trace the rays.</summary>
        public static bool IsSupported => SystemInfo.supportsRayTracing && SystemInfo.supportsInlineRayTracing && !s_PretendsNoHardware;

        /// <summary>For tests: true = the same result as on a card without ray tracing hardware.</summary>
        public static bool PretendsNoHardware
        {
            get => s_PretendsNoHardware;
            set
            {
                s_PretendsNoHardware = value;
                Refresh();
            }
        }

        /// <summary>True when the rays drew the shadows of the last frame. False while the ray data loads.</summary>
        public static bool IsActive => s_Source is { IsActive: true };

        /// <summary>Numbers about the ray data and its memory, for tests. Empty when the rays are off.</summary>
        public static string Describe()
        {
            return s_Source?.Describe() ?? string.Empty;
        }

#if UNITY_EDITOR
        [UnityEditor.InitializeOnLoadMethod]
#endif
        [RuntimeInitializeOnLoadMethod(RuntimeInitializeLoadType.SubsystemRegistration)]
        private static void Refresh()
        {
            bool isWanted = s_Rays > 0 && IsSupported;
            if (isWanted == (s_Source != null)) return;

            if (isWanted)
            {
                s_Source = new SunRaySource();
                LoogaSunShadowSource.Current = s_Source;
                AppDomain.CurrentDomain.DomainUnload += OnDomainUnload;
                Application.quitting += OnQuitting;
                return;
            }
            AppDomain.CurrentDomain.DomainUnload -= OnDomainUnload;
            Application.quitting -= OnQuitting;
            LoogaSunShadowSource.Current = null;
            s_Source.Release();
            s_Source = null;
        }

        private static void OnDomainUnload(object sender, EventArgs arguments)
        {
            s_Source?.Release();
        }

        // In the editor this is the end of Play mode, and the next camera loads the ray data again.
        private static void OnQuitting()
        {
            s_Source?.Release();
        }
    }

    /// <summary>Gives the shadows of one camera to Looga Shadows.</summary>
    internal sealed class SunRaySource : LoogaSunShadowSource
    {
        // Another camera can take the rays after this many frames or seconds without a render of the camera that has them.
        private const int IdleFrames = 30;
        private const double IdleSeconds = 0.5;

        private SunRayScene _scene;
        private SunRayPass _pass;
        private Camera _camera;
        private Vector3 _toSun;
        private int _lastFrame;
        private double _lastTime;

        public bool IsActive { get; private set; }

        public override bool StartsEarly => LoogaSunRays.StartsEarly;

        public override bool Takes(Camera camera)
        {
            if (camera.cameraType != CameraType.Game && camera.cameraType != CameraType.SceneView || camera.orthographic) return false;
            if (camera.TryGetComponent(out UniversalAdditionalCameraData data) && data.renderType != CameraRenderType.Base) return false;
            if (!_camera || _camera == camera) return true;

            bool isIdle = Time.renderedFrameCount - _lastFrame > IdleFrames || Time.realtimeSinceStartupAsDouble - _lastTime > IdleSeconds;
            return isIdle || camera.cameraType == CameraType.Game && _camera.cameraType == CameraType.SceneView;
        }

        public override bool Prepare(Camera camera, Light sun, Vector2Int size)
        {
            _scene ??= new SunRayScene();
            _pass ??= new SunRayPass();
            if (_camera != camera) _pass.Forget();
            _camera = camera;
            _lastFrame = Time.renderedFrameCount;
            _lastTime = Time.realtimeSinceStartupAsDouble;
            _toSun = -sun.transform.forward;
            bool isSupported = _scene.IsSupported && _pass.IsSupported;
            IsActive = isSupported && _scene.Update(camera.transform.position);
            if (IsActive) return true;

            // The textures come during the loading, not in the first frame with rays.
            if (isSupported) _pass.Reserve(size);
            _pass.Forget();
            return false;
        }

        public override bool Record(RenderGraph renderGraph, ContextContainer frameData, TextureHandle target,
            in LoogaShadowResolvedSettings settings)
        {
            return _pass.Record(renderGraph, frameData, target, _scene, settings, _toSun, LoogaSunRays.Rays);
        }

        public string Describe()
        {
            return _scene?.Describe() ?? string.Empty;
        }

        /// <summary>Frees the ray data. The next camera loads it again.</summary>
        public void Release()
        {
            IsActive = false;
            _camera = null;
            _scene?.Dispose();
            _scene = null;
            _pass?.Dispose();
            _pass = null;
        }
    }
}
