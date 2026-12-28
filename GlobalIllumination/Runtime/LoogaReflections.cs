using UnityEngine;
using UnityEngine.Rendering;
using UnityEngine.Rendering.Universal;

namespace LoogaSoft.GlobalIllumination
{
    /// <summary>How many rays the reflections of solid surfaces have.</summary>
    public enum LoogaReflectionMode
    {
        /// <summary>The surfaces reflect only the sky.</summary>
        Off,
        /// <summary>One ray for each block of 2 x 2 pixels.</summary>
        Half,
        /// <summary>One ray for each pixel.</summary>
        Full
    }

    /// <summary>
    /// Reflections on smooth solid surfaces, for example wet rock, metal and polished stone. The method is that of the Lumen reflections in
    /// Unreal: a ray first looks at the picture of the last frame, then it goes into the ray scene of the global illumination.
    /// </summary>
    /// <remarks>
    /// They need <see cref="LoogaGi"/> with hardware rays, and work for the camera that has it. Rough surfaces keep the reflection of the
    /// sky with the sky visibility. The reflections of the water are a part of Looga Terrain.
    /// </remarks>
    public static class LoogaReflections
    {
        /// <summary>The mode without a choice of the player.</summary>
        public const LoogaReflectionMode DefaultMode = LoogaReflectionMode.Half;

        private static readonly int EnabledId = Shader.PropertyToID("_LoogaReflectionsEnabled");
        private static GiReflectionPass s_Pass;

        /// <summary>The rays of the reflections.</summary>
        public static LoogaReflectionMode Mode { get; set; } = DefaultMode;

        /// <summary>
        /// The roughness from which a surface has no rays, 0 to 1. The rays fade out in the last 0.1 before it.
        /// Unreal: r.Lumen.Reflections.MaxRoughnessToTrace.
        /// </summary>
        public static float MaximumRoughness { get; set; } = 0.4f;

        /// <summary>The same limit for thin leaves. Unreal: r.Lumen.Reflections.MaxRoughnessToTraceForFoliage (0.2 at High).</summary>
        public static float MaximumLeafRoughness { get; set; } = 0.2f;

        /// <summary>
        /// Computes the reflections on the async compute queue, behind the global illumination, while the GPU draws the sun shadows. The
        /// reflections are the same. Unreal: r.Lumen.Reflections.AsyncCompute. It works only in a player, together with
        /// <see cref="LoogaGi.AsyncCompute"/>.
        /// </summary>
        public static bool AsyncCompute { get; set; }

        internal static bool RunsAsync => AsyncCompute && LoogaGi.AsyncCompute && !Application.isEditor && SystemInfo.supportsAsyncCompute;

        internal static void BeginCamera()
        {
            Shader.SetGlobalInteger(EnabledId, 0);
        }

        internal static void Enqueue(ScriptableRenderer renderer, Camera camera, LoogaGiSystem system)
        {
            if (Mode == LoogaReflectionMode.Off)
            {
                Release();
                return;
            }
            if (!system.Scene.IsHardware || camera.orthographic) return;

            s_Pass ??= new GiReflectionPass();
            if (!s_Pass.IsSupported) return;

            s_Pass.Setup();
            renderer.EnqueuePass(s_Pass);
        }

        internal static void Release()
        {
            Shader.SetGlobalInteger(EnabledId, 0);
            s_Pass?.Dispose();
            s_Pass = null;
        }
    }
}
