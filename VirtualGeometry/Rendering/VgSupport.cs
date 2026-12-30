using System.Collections.Generic;
using System.Text;
using UnityEngine;
using UnityEngine.Experimental.Rendering;
using UnityEngine.Rendering;
using UnityEngine.Rendering.Universal;

namespace LoogaSoft.VirtualGeometry
{
    /// <summary>
    /// What virtual geometry can use on this device and in one URP renderer, the path that it takes and why
    /// (<see cref="VgSupport.Get"/>). The feature inspector shows it; the feature logs it once when virtual geometry is
    /// off or runs a slower path.
    /// </summary>
    public sealed class VgSupportReport
    {
        /// <summary>The graphics API of the device.</summary>
        public GraphicsDeviceType GraphicsApi;

        /// <summary>The device runs compute shaders.</summary>
        public bool ComputeShaders;

        /// <summary>The scene shader exists and runs on this platform.</summary>
        public bool SceneShaders;

        /// <summary>The renderer shaders exist (<see cref="VgCameraRenderer.IsSupported"/>).</summary>
        public bool RendererShaders;

        /// <summary>
        /// The software raster runs (it needs 64-bit buffer atomics). Without it, all clusters take the hardware raster,
        /// which is slower for small clusters.
        /// </summary>
        public bool SoftwareRaster;

        /// <summary>
        /// The shadow software raster runs (32-bit atomics). Without it, shadow clusters take the hardware raster.
        /// </summary>
        public bool ShadowSoftwareRaster;

        /// <summary>
        /// The selection can use wave operations (shader model 6 with DXC: Direct3D 12 and Vulkan). Without them the
        /// hardware-only selection appends one cluster at a time.
        /// </summary>
        public bool WaveOperations;

        /// <summary>Asynchronous GPU readback works. Without it, the cluster lists keep their first capacity.</summary>
        public bool AsyncReadback;

        /// <summary>
        /// One buffer can be raw and structured, and draw arguments can be raw (written by compute). Direct3D 11 can do
        /// neither, so virtual geometry does not support Direct3D 11.
        /// </summary>
        public bool RawStructuredBuffers;

        /// <summary>
        /// This editor or player can build virtual geometry data: Windows x64 with the meshoptimizer plugin
        /// (<see cref="ClusterDagBuilder.IsSupported"/>). Without it, data that a Windows editor built still draws.
        /// </summary>
        public bool Builds;

        /// <summary>True when the URP renderer of the feature is known (<see cref="RenderingMode"/> is valid).</summary>
        public bool RendererKnown;

        /// <summary>
        /// The rendering mode of the URP renderer. Virtual geometry writes the G-buffer, so it needs Deferred or
        /// Deferred+.
        /// </summary>
        public RenderingMode RenderingMode;

        /// <summary>XR rendering is on. Virtual geometry does not support XR.</summary>
        public bool Xr;

        /// <summary>
        /// <see cref="VgSafeMode"/> is on: a session ended while virtual geometry started, so it stays off until it is
        /// turned back on.
        /// </summary>
        public bool SafeMode;

        /// <summary>True when virtual geometry draws.</summary>
        public bool Draws;

        /// <summary>The active path, or "off".</summary>
        public string ActivePath;

        /// <summary>What is missing, or empty when nothing is.</summary>
        public string Missing;

        public override string ToString()
        {
            var text = new StringBuilder();
            text.Append($"Looga virtual geometry: {ActivePath}.");
            text.Append($" API {GraphicsApi}; compute {Yes(ComputeShaders)}, scene shaders {Yes(SceneShaders)}, ");
            text.Append($"renderer shaders {Yes(RendererShaders)}, ");
            text.Append($"software raster (64-bit atomics) {Yes(SoftwareRaster)}, ");
            text.Append($"shadow software raster {Yes(ShadowSoftwareRaster)}, wave operations {Yes(WaveOperations)}, ");
            text.Append($"asynchronous readback {Yes(AsyncReadback)}, ");
            text.Append($"raw + structured buffers {Yes(RawStructuredBuffers)}, ");
            text.Append($"builds data {(Builds ? "yes" : "no (Windows x64 only)")}, ");
            text.Append(RendererKnown ? $"rendering mode {RenderingMode}" : "rendering mode unknown");
            text.Append($", XR {(Xr ? "on (not supported)" : "off")}.");
            if (!string.IsNullOrEmpty(Missing))
            {
                text.Append(" Missing: ").Append(Missing).Append('.');
            }
            text.Append(" Verified on NVIDIA with Direct3D 12 and Vulkan; AMD, Intel and Metal are not verified.");
            return text.ToString();
        }

        private static string Yes(bool value) => value ? "yes" : "no";
    }

    /// <summary>The support report of virtual geometry (<see cref="VgSupportReport"/>).</summary>
    public static class VgSupport
    {
        private static readonly HashSet<string> Logged = new();

        /// <summary>
        /// The report for a camera renderer (null: only the device checks) and the URP renderer data of the feature
        /// (null: the rendering mode is unknown).
        /// </summary>
        public static VgSupportReport Get(VgCameraRenderer renderer, ScriptableRendererData rendererData = null)
        {
            GraphicsDeviceType api = SystemInfo.graphicsDeviceType;
            var report = new VgSupportReport
            {
                GraphicsApi = api,
                ComputeShaders = SystemInfo.supportsComputeShaders,
                SceneShaders = renderer != null ? renderer.Scene.ShadersSupported : VgScene.Default.ShadersSupported,
                RendererShaders = renderer != null && renderer.IsSupported,
                SoftwareRaster = renderer != null && renderer.SoftwareRasterSupported,
                ShadowSoftwareRaster = renderer != null && renderer.ShadowSoftwareRasterSupported,
                WaveOperations = api == GraphicsDeviceType.Direct3D12 || api == GraphicsDeviceType.Vulkan,
                AsyncReadback = SystemInfo.supportsAsyncGPUReadback,
                RawStructuredBuffers = api != GraphicsDeviceType.Direct3D11,
                Builds = ClusterDagBuilder.IsSupported,
                Xr = XRSystem.displayActive,
                SafeMode = VgSafeMode.Active
            };
            if (rendererData is UniversalRendererData universal)
            {
                report.RendererKnown = true;
                report.RenderingMode = universal.renderingMode;
            }
            bool deferred = !report.RendererKnown || report.RenderingMode == RenderingMode.Deferred ||
                report.RenderingMode == RenderingMode.DeferredPlus;

            var missing = new List<string>();
            if (!report.ComputeShaders) missing.Add("compute shaders");
            if (!report.SceneShaders || !report.RendererShaders) missing.Add("the virtual geometry shaders");
            if (!report.RawStructuredBuffers)
            {
                missing.Add("Direct3D 11 support (no raw + structured buffers and no raw draw arguments)");
            }
            if (!deferred)
            {
                missing.Add($"the Deferred or Deferred+ rendering mode (the renderer uses {report.RenderingMode})");
            }
            if (report.Xr) missing.Add("XR support");
            if (report.SafeMode)
            {
                missing.Add("safe mode off (" + VgSafeMode.Reason + " LoogaSoft/Graphics Pro/Virtual Geometry/Turn Safe " +
                    "Mode Off)");
            }
            report.Draws = missing.Count == 0;
            if (!report.SoftwareRaster) missing.Add("64-bit buffer atomics (software raster)");
            if (!report.AsyncReadback) missing.Add("asynchronous readback (list growth)");
            report.Missing = string.Join(", ", missing);
            report.ActivePath = !report.Draws ? "off" :
                !report.SoftwareRaster ? "hardware raster only (slower for small clusters)" :
                renderer.ForceHardwareRaster ? "hardware raster only (Force Hardware Raster is on)" :
                "software and hardware raster";
            return report;
        }

        /// <summary>The URP renderer data of the current pipeline asset that holds the feature, or null.</summary>
        public static ScriptableRendererData FindRendererData(ScriptableRendererFeature feature)
        {
            if (GraphicsSettings.currentRenderPipeline is not UniversalRenderPipelineAsset asset) return null;

            foreach (ScriptableRendererData data in asset.rendererDataList)
            {
                if (data != null && data.rendererFeatures.Contains(feature)) return data;
            }
            return null;
        }

        /// <summary>Logs the report once in a session when virtual geometry is off or runs a slower path.</summary>
        public static void LogOnce(VgSupportReport report)
        {
            if (string.IsNullOrEmpty(report.Missing) || !Logged.Add(report.Missing)) return;

            if (report.Draws)
            {
                Debug.Log(report.ToString());
            }
            else
            {
                Debug.LogWarning(report.ToString());
            }
        }
    }
}
