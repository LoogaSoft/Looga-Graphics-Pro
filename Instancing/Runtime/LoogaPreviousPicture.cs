using System.Collections.Generic;
using UnityEngine;
using UnityEngine.Rendering;

namespace LoogaSoft.Instancing
{
    /// <summary>
    /// The finished picture of the last frame of each camera that the Looga temporal antialiasing resolves (its history, color in
    /// rgb, before the exposure), the view projection of that frame and the exposure buffer of the camera. The virtual geometry
    /// shared shading reads it to find the contrast of the picture (VgCameraRenderer.SharedShadingContrast).
    /// </summary>
    public static class LoogaPreviousPicture
    {
        private static readonly Dictionary<Camera, (RTHandle Color, Matrix4x4 ViewProjection, GraphicsBuffer Exposure, int Frame)> s_Pictures =
            new();
        private static Camera s_PostProcessed;

        /// <summary>
        /// The Looga passes draw the post-processing of this render in place of URP (LoogaCombinedPost). Null at the start of each render.
        /// </summary>
        public static void SetPostProcessed(Camera camera)
        {
            s_PostProcessed = camera;
        }

        /// <summary>
        /// True when the render of the camera has post-processing. enabled: CameraData.postProcessEnabled, which is false while the Looga
        /// passes draw it.
        /// </summary>
        public static bool HasPostProcessing(Camera camera, bool enabled)
        {
            return enabled || camera != null && camera == s_PostProcessed;
        }

        /// <summary>
        /// The temporal pass gives the picture of this render when it runs. viewProjection: the GPU view projection without the
        /// jitter, for a render texture. exposure: float4 elements, x = the exposure of the frame. frame: Time.renderedFrameCount.
        /// </summary>
        public static void Set(Camera camera, RTHandle color, Matrix4x4 viewProjection, GraphicsBuffer exposure, int frame)
        {
            if (camera != null) s_Pictures[camera] = (color, viewProjection, exposure, frame);
        }

        /// <summary>The last picture of the camera. False when there is none, or its textures are gone.</summary>
        public static bool TryGet(Camera camera, out RTHandle color, out Matrix4x4 viewProjection, out GraphicsBuffer exposure,
            out int frame)
        {
            color = null;
            viewProjection = Matrix4x4.identity;
            exposure = null;
            frame = -1;
            if (camera == null || !s_Pictures.TryGetValue(camera, out var entry)) return false;

            color = entry.Color;
            viewProjection = entry.ViewProjection;
            exposure = entry.Exposure;
            frame = entry.Frame;
            return color != null && color.rt != null && exposure != null && exposure.IsValid();
        }
    }
}
