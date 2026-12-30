using System;
using System.Collections.Generic;
using LoogaSoft.Lighting;
using UnityEngine;
using UnityEngine.Rendering;
using UnityEngine.Rendering.Universal;

namespace LoogaSoft.GlobalIllumination
{
    /// <summary>
    /// Realtime global illumination: light that bounces from surfaces, and sky light that solid objects block. A cache of
    /// surface patches around the camera stores the light (the surface cache method of Unity and of Unreal Lumen), and rays
    /// against simplified meshes of the world update it. It replaces the ambient light of the Looga lighting pass near the
    /// camera. It is on by default (<see cref="DefaultMode"/>), and does nothing while the Looga lighting pass does not run.
    /// </summary>
    /// <remarks>
    /// One camera at a time has the global illumination: a Game camera, or a Scene view while no Game camera renders.
    /// </remarks>
    public static class LoogaGi
    {
        /// <summary>The mode without a choice of the player. A card without ray tracing gets the software rays.</summary>
        public const LoogaGiMode DefaultMode = LoogaGiMode.Hardware;

        // Another camera can take the light after this many frames or seconds without a render of the camera that has it.
        private const int IdleFrames = 30;
        private const double IdleSeconds = 0.5;
        private static readonly int EnabledId = Shader.PropertyToID("_LoogaGiEnabled");
        private static readonly int AmbientId = Shader.PropertyToID("_LoogaGiAmbient");
        private static readonly int LeafLightId = Shader.PropertyToID("_LoogaGiLeafLight");
        internal static readonly int NearLightId = Shader.PropertyToID("_LoogaGiNearLight");
        private static readonly int VolumeId = Shader.PropertyToID("_LoogaGiVolume");
        private static readonly int VolumeFadeId = Shader.PropertyToID("_LoogaGiVolumeFade");
        private static readonly Vector4[] s_Ambient = new Vector4[7];

        /// <summary>
        /// The camera that has the light starts to render, and its ray scene is up to date. The build of the structure is in the
        /// pass of the light, at <see cref="LoogaGiPass"/>.renderPassEvent.
        /// </summary>
        internal static event Action<ScriptableRenderContext, Camera, ScriptableRenderer, LoogaGiSystem> CameraReady;

        private static LoogaGiMode s_Mode;
        private static bool s_HasMode;
        private static LoogaGiSystem s_System;
        private static LoogaGiPass s_Pass;
        private static int s_LastFrame;
        private static double s_LastTime;

        /// <summary>The ray mode. A change starts with an empty cache. Hardware needs a card with ray tracing.</summary>
        public static LoogaGiMode Mode
        {
            get => s_Mode;
            set
            {
                s_HasMode = true;
                if (value == LoogaGiMode.Hardware && !SupportsHardware)
                {
                    value = LoogaGiMode.Software;
                }
                if (value == s_Mode) return;

                Stop();
                s_Mode = value;
                if (s_Mode != LoogaGiMode.Off)
                {
                    Start();
                }
            }
        }

        internal static LoogaGiSystem ActiveSystem => s_System;

        /// <summary>True when the graphics card can trace rays from compute shaders.</summary>
        public static bool SupportsHardware => SystemInfo.supportsInlineRayTracing;

        /// <summary>True shows only the light of the cache, without the surface colors.</summary>
        public static bool ShowLight { get; set; }

        /// <summary>
        /// Computes the light on the async compute queue while the GPU draws the sun shadows. The light is the same. It works only in a
        /// player with hardware rays: the Unity editor runs async compute on the graphics queue, where it has no gain.
        /// </summary>
        public static bool AsyncCompute { get; set; } = true;

        /// <summary>
        /// True (default): in corners and creases, the light comes from the open side that Looga GTAO finds (its bent normal). False: from
        /// all sides, and the occlusion only darkens it (comparisons).
        /// </summary>
        public static bool DirectionalOcclusion { get; set; } = true;

        /// <summary>
        /// True (default): thin leaves collect light on both sides, and the light behind a leaf comes through it. False: the light on the
        /// front also sets the light through the leaf (comparisons).
        /// </summary>
        public static bool LeafLight { get; set; } = true;

        /// <summary>The settings of the cache and of the rays.</summary>
        public static LoogaGiSettings Settings { get; } = new();

        /// <summary>Numbers about the ray scene and the memory, for tests. Empty when the light is off.</summary>
        public static string Describe()
        {
            return s_System?.Describe() ?? string.Empty;
        }

        /// <summary>The simplified meshes that are not built yet. 0 when the ray scene is complete.</summary>
        public static int PendingMeshes => s_System?.Builder.QueueCount ?? 0;

        /// <summary>Starts again with an empty cache and ray scene, for example after a change of the settings.</summary>
        public static void Restart()
        {
            LoogaGiMode mode = s_Mode;
            Mode = LoogaGiMode.Off;
            Mode = mode;
        }

        // A graphics option or a saved choice can set the mode before this.
#if UNITY_EDITOR
        [UnityEditor.InitializeOnLoadMethod]
#endif
        [RuntimeInitializeOnLoadMethod(RuntimeInitializeLoadType.SubsystemRegistration)]
        private static void UseDefaultMode()
        {
            if (!s_HasMode)
            {
                Mode = DefaultMode;
            }
        }

        private static void Start()
        {
            RenderPipelineManager.beginCameraRendering += OnBeginCamera;
            AppDomain.CurrentDomain.DomainUnload += OnDomainUnload;
            Application.quitting += Release;
        }

        private static void Stop()
        {
            RenderPipelineManager.beginCameraRendering -= OnBeginCamera;
            AppDomain.CurrentDomain.DomainUnload -= OnDomainUnload;
            Application.quitting -= Release;
            Release();
        }

        // The next camera makes a new system. In the editor, Application.quitting is the end of Play mode, and the light goes on.
        private static void Release()
        {
            Shader.SetGlobalInteger(EnabledId, 0);
            Shader.SetGlobalVector(VolumeId, Vector4.zero);
#if UNITY_EDITOR
            LoogaExactLightShadows.Release();
#endif
            LoogaReflections.Release();
            s_System?.Dispose();
            s_System = null;
            s_Pass = null;
        }

        private static void OnDomainUnload(object sender, EventArgs arguments)
        {
            Stop();
        }

        private static void OnBeginCamera(ScriptableRenderContext context, Camera camera)
        {
            Shader.SetGlobalInteger(EnabledId, 0);
            Shader.SetGlobalInteger(NearLightId, 0);
            LoogaOcclusionData.NearLightCamera = null;
            LoogaReflections.BeginCamera();
            Shader.SetGlobalVector(VolumeId, Vector4.zero);
#if UNITY_EDITOR
            LoogaExactLightShadows.BeginCamera();
#endif
            // The light has no Direct3D 11 version: its compute rays can stop the graphics driver there.
            if (SystemInfo.graphicsDeviceType == GraphicsDeviceType.Direct3D11) return;

            // Only the Looga lighting pass uses the light.
            if (Time.renderedFrameCount - LoogaLightingFeature.LastActiveFrame > IdleFrames || !TakesLight(camera)) return;

            ScriptableRenderer renderer = RendererOf(camera);
            if (renderer == null) return;

            s_LastFrame = Time.renderedFrameCount;
            s_LastTime = Time.realtimeSinceStartupAsDouble;
            s_System ??= new LoogaGiSystem(s_Mode == LoogaGiMode.Hardware, Settings);
            if (!s_System.IsValid) return;

            s_System.Update(camera);
            s_Pass ??= new LoogaGiPass();
            s_Pass.Setup(s_System);
            renderer.EnqueuePass(s_Pass);
#if UNITY_EDITOR
            LoogaExactLightShadows.Enqueue(renderer, s_System);
#endif
            CameraReady?.Invoke(context, camera, renderer, s_System);
            LoogaReflections.Enqueue(renderer, camera, s_System);
            SetAmbient();
            Shader.SetGlobalInteger(EnabledId, ShowLight ? 2 : 1);
            Shader.SetGlobalInteger(LeafLightId, LeafLight ? 1 : 0);
            // The last picture of the light view holds no surface colors.
            LoogaOcclusionData.NearLightCamera = DirectionalOcclusion && !ShowLight ? camera : null;
            Vector3 center = camera.transform.position;
            Shader.SetGlobalVector(VolumeId, new Vector4(center.x, center.y, center.z, 1f));
            Shader.SetGlobalVector(VolumeFadeId, LoogaGiPass.GetFade(Settings));
        }

        // The lighting pass is a full-screen draw. Unity gives such a draw no ambient probe, so this sets the open ambient
        // light of the G-buffer in the layout of SampleSH9.
        private static void SetAmbient()
        {
            SphericalHarmonicsL2 probe = RenderSettings.ambientProbe;
            for (int channel = 0; channel < 3; channel++)
            {
                s_Ambient[channel] = new Vector4(probe[channel, 3], probe[channel, 1], probe[channel, 2],
                    probe[channel, 0] - probe[channel, 6]);
                s_Ambient[3 + channel] = new Vector4(probe[channel, 4], probe[channel, 5], probe[channel, 6] * 3f,
                    probe[channel, 7]);
            }
            s_Ambient[6] = new Vector4(probe[0, 8], probe[1, 8], probe[2, 8], 1f);
            Shader.SetGlobalVectorArray(AmbientId, s_Ambient);
        }

        private static bool TakesLight(Camera camera)
        {
            if (camera.cameraType != CameraType.Game && camera.cameraType != CameraType.SceneView) return false;
            if (camera.TryGetComponent(out UniversalAdditionalCameraData data) && data.renderType != CameraRenderType.Base)
            {
                return false;
            }

            Camera owner = s_System?.Camera;
            if (!owner || owner == camera) return true;

            bool idle = Time.renderedFrameCount - s_LastFrame > IdleFrames ||
                Time.realtimeSinceStartupAsDouble - s_LastTime > IdleSeconds;
            return idle || camera.cameraType == CameraType.Game && owner.cameraType == CameraType.SceneView;
        }

        private static ScriptableRenderer RendererOf(Camera camera)
        {
            if (camera.TryGetComponent(out UniversalAdditionalCameraData data)) return data.scriptableRenderer;

            return UniversalRenderPipeline.asset ? UniversalRenderPipeline.asset.scriptableRenderer : null;
        }
    }

    /// <summary>The settings of <see cref="LoogaGi"/>. A change of the volume needs <see cref="LoogaGi.Restart"/>.</summary>
    public sealed class LoogaGiSettings
    {
        /// <summary>
        /// The width of the cache volume around the camera, in meters. The light is full to 0.4 of it (256 m), and it is gone at
        /// 0.475 of it (304 m).
        /// </summary>
        public float VolumeSize = 640f;
        /// <summary>The cells of one cascade on one side.</summary>
        public int VolumeResolution = 48;
        /// <summary>The cascades. Each one has cells of twice the size.</summary>
        public int Cascades = 6;
        /// <summary>
        /// The distance of the farthest plants and objects in the ray scene, in meters. A far object must be large.
        /// </summary>
        public float ObjectRange = 320f;
        /// <summary>The rays of each patch in one frame.</summary>
        public int Samples = 2;
        /// <summary>A new patch traces this many times the rays, and four times that in its first frame.</summary>
        public int WarmUp = 4;
        /// <summary>The time that a steady patch keeps old light, 0 to 1. Higher is calmer and slower.</summary>
        public float LongHysteresis = 0.98f;
        /// <summary>The same for a patch whose light changes.</summary>
        public float ShortHysteresis = 0.85f;
        public int SpatialSamples = 4;
        public int LookupSamples = 6;
        /// <summary>The filter passes at a quarter of the resolution, 1 to 4.</summary>
        public int DenoisePasses = 2;
        /// <summary>The strength of the light from materials that glow. 0 = they give no light.</summary>
        public float EmissionScale = 1f;
        /// <summary>The longest ray, in meters.</summary>
        public float RayLength = 1000f;
        /// <summary>The largest distance between a surface and its simplified mesh, in meters.</summary>
        public float ProxyError = 0.75f;
        /// <summary>The largest number of tree nodes for one software ray. The shader has its own limit of 1024.</summary>
        public int SoftwareRaySteps = 1024;
        /// <summary>The time for new simplified meshes in one frame, in milliseconds.</summary>
        public float BuildMilliseconds = 4f;
    }
}
