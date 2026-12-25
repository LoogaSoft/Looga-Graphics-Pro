using LoogaSoft.GlobalIllumination;
using LoogaSoft.Lighting;
using UnityEngine;
using UnityEngine.Rendering;
using UnityEngine.Rendering.Universal;

namespace LoogaSoft.LightSwarm
{
    /// <summary>
    /// Many point lights and spotlights with shadows, at a cost that follows the pixels and not the number of lights. Each pixel
    /// picks a few lights by their brightness and traces one ray to each (the method of Unreal MegaLights). Off by default.
    /// </summary>
    /// <remarks>
    /// It is not complete: light through leaves and skin, light layers, cookies and second specular lobes are missing. It needs
    /// a card with ray tracing, and <see cref="LoogaGi"/> with hardware rays, because it uses that ray scene. Without them, the
    /// lights are as before.
    /// </remarks>
    public static class LoogaLightSwarm
    {
        internal const int MaximumSamples = 4;
        private static readonly int EnabledId = Shader.PropertyToID("_LoogaLightSwarm");

        private static bool s_Enabled;
        private static bool s_AverageFrames;
        private static int s_Samples = MaximumSamples;
        private static int s_LongestHistory = 12;
        private static bool s_Warned;
        private static LightSwarmPass s_Pass;

        /// <summary>True lights the camera that has the global illumination with LightSwarm.</summary>
        public static bool Enabled
        {
            get => s_Enabled;
            set
            {
                if (s_Enabled == value) return;

                s_Enabled = value;
                if (value)
                {
                    LoogaGi.CameraReady += OnCameraReady;
                    RenderPipelineManager.beginCameraRendering += OnBeginCamera;
                    System.AppDomain.CurrentDomain.DomainUnload += OnDomainUnload;
                    Application.quitting += Release;
                }
                else
                {
                    LoogaGi.CameraReady -= OnCameraReady;
                    RenderPipelineManager.beginCameraRendering -= OnBeginCamera;
                    System.AppDomain.CurrentDomain.DomainUnload -= OnDomainUnload;
                    Application.quitting -= Release;
                    Release();
                }
            }
        }

        /// <summary>The lights that each pixel picks at half resolution, 1 to 4.</summary>
        public static int Samples
        {
            get => s_Samples;
            set => s_Samples = Mathf.Clamp(value, 1, MaximumSamples);
        }

        /// <summary>
        /// A light below this brightness on the screen gets no sample. White is about 1. 0 keeps all lights. Unreal uses
        /// 0.001 (r.MegaLights.MinSampleWeight). In a cave with 96 lights, that removed the sum of many weak lights, and dark
        /// walls became black.
        /// </summary>
        public static float MinimumLight { get; set; } = 0.0001f;

        /// <summary>
        /// True blends each frame with the last frames of the same surface, so the noise becomes calm. False shows the light of
        /// one frame.
        /// </summary>
        public static bool SmoothOverTime { get; set; } = true;

        /// <summary>
        /// True also blends near pixels where the noise is still visible, for example behind a moving object. It needs
        /// <see cref="SmoothOverTime"/>. Unreal always does this. Here it is off, because it made no measurable difference in a
        /// cave with 96 lights, but costs 0.3 ms and about 200 MB at 4K.
        /// </summary>
        public static bool SmoothOverPixels { get; set; }

        /// <summary>
        /// The most frames that the smooth light keeps, 1 to 31. More frames are calmer, but changes of the light show later.
        /// Unreal uses 12 (r.MegaLights.Temporal.MaxFramesAccumulated).
        /// </summary>
        public static int LongestHistory
        {
            get => s_LongestHistory;
            set => s_LongestHistory = Mathf.Clamp(value, 1, 31);
        }

        /// <summary>
        /// True gives fewer samples to a light that did not reach this part of the screen in the last frame, so the lights that
        /// do reach it get more.
        /// </summary>
        public static bool AvoidHiddenLights { get; set; } = true;

        /// <summary>True also gives a shadow to the lights that have none in their settings. For tests.</summary>
        public static bool ShadowsForAllLights { get; set; }

        /// <summary>
        /// True shows the mean of all frames since the change to true. For test pictures: the camera, the lights and the objects
        /// must not move.
        /// </summary>
        public static bool AverageFrames
        {
            get => s_AverageFrames;
            set
            {
                s_AverageFrames = value;
                s_Pass?.ResetAverage();
            }
        }

        /// <summary>The frames in the mean picture.</summary>
        public static int AveragedFrames => s_Pass?.AveragedFrames ?? 0;

        /// <summary>The point lights and spotlights in the view of the last frame.</summary>
        public static int LightCount => s_Pass?.LightCount ?? 0;

        // The pass sets the number to 1 for its own camera.
        private static void OnBeginCamera(ScriptableRenderContext context, Camera camera)
        {
            Shader.SetGlobalInteger(EnabledId, 0);
        }

        private static void OnCameraReady(ScriptableRenderContext context, Camera camera, ScriptableRenderer renderer,
            LoogaGiSystem system)
        {
            if (!system.Scene.IsHardware || camera.orthographic || !LoogaLightingFeature.Active) return;

            s_Pass ??= new LightSwarmPass();
            if (!s_Pass.IsSupported)
            {
                if (!s_Warned)
                {
                    s_Warned = true;
                    Debug.LogWarning("LightSwarm is off: this graphics card or graphics API does not support its compute shaders.");
                }
                return;
            }

            s_Pass.Setup(context, camera, system);
            if (s_Pass.LightCount == 0) return;

            renderer.EnqueuePass(s_Pass);
        }

        private static void OnDomainUnload(object sender, System.EventArgs arguments)
        {
            Enabled = false;
        }

        // In the editor, Application.quitting is the end of Play mode. The next camera makes a new pass.
        private static void Release()
        {
            Shader.SetGlobalInteger(EnabledId, 0);
            s_Pass?.Dispose();
            s_Pass = null;
        }
    }
}
