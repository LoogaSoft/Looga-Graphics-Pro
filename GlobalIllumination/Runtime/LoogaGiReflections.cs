using UnityEngine;
using UnityEngine.Rendering;

namespace LoogaSoft.GlobalIllumination
{
    /// <summary>
    /// Lets a reflection pass send hardware rays into the ray scene of the global illumination, as Lumen in Unreal does for the parts of a
    /// reflection that the screen does not show. The compute shader of the pass includes LoogaGiHitLight.hlsl.
    /// </summary>
    public static class LoogaGiReflections
    {
        private static readonly uint[] Zero = new uint[1];

        /// <summary>
        /// True when the camera has the global illumination with hardware rays and its ray scene is not empty. Call it while the passes of the
        /// camera record.
        /// </summary>
        public static bool IsReady(Camera camera)
        {
            LoogaGiSystem system = LoogaGi.ActiveSystem;
            return system != null && system.IsValid && system.Camera == camera && system.Scene.IsHardware && system.Scene.HasInstances;
        }

        /// <summary>
        /// Sets the ray scene and the light of the hits. Call <see cref="Finish"/> after the dispatch. The pass must run after the lighting
        /// pass, or read the global texture _LoogaGiTexture in the render graph: the async queue can compute the global illumination.
        /// </summary>
        public static void Bind(UnsafeCommandBuffer commands, ComputeShader shader, int kernel, Vector3 cameraPosition)
        {
            // The patch update of this frame has used its requests already.
            CommandBufferHelpers.GetNativeCommandBuffer(commands).SetBufferData(LoogaGi.ActiveSystem.RequestCount, Zero);
            BindHits(commands, shader, kernel, cameraPosition);
        }

        // For a pass that clears the number of requests itself: the async compute queue cannot write data from the CPU.
        internal static void BindHits(IComputeCommandBuffer commands, ComputeShader shader, int kernel, Vector3 cameraPosition)
        {
            LoogaGiSystem system = LoogaGi.ActiveSystem;
            LoogaGiPass.SetHitLight(commands, shader, system, cameraPosition);
            LoogaGiPass.BindHitLight(commands, shader, kernel, system, system.Irradiances[2]);
        }

        /// <summary>Makes the patches that the hits asked for, so the next frames have the light of these surfaces.</summary>
        public static void Finish(UnsafeCommandBuffer commands, Vector3 cameraPosition)
        {
            LoogaGiPass.AllocateFromRays(commands, LoogaGi.ActiveSystem, cameraPosition);
        }
    }
}
