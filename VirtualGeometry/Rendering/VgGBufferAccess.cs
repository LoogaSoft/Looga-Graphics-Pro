using UnityEngine;
using UnityEngine.Rendering.RenderGraphModule;
using UnityEngine.Rendering.Universal;

namespace LoogaSoft.VirtualGeometry
{
    /// <summary>
    /// Gives compute kernels write access to the URP G-buffer, for the virtual geometry and for the ground of Looga Terrain.
    /// </summary>
    public static class VgGBufferAccess
    {
        /// <summary>The number of G-buffer targets that the kernels write.</summary>
        public const int Targets = 4;

        private static readonly int LoogaLightingActiveId = Shader.PropertyToID("_LoogaLightingPassActive");

        /// <summary>
        /// True when the Looga compute forms have the G-buffer inputs and outputs of this frame (no unsupported keyword).
        /// </summary>
        public static bool KernelsSupported => VgComputeShading.Supported;

        /// <summary>
        /// Replaces the G-buffer textures of the camera with the same textures with random write access.
        /// Call it from a pass at RenderPassEvent.BeforeRenderingGbuffer.
        /// </summary>
        /// <returns>False, and no change, when the camera cannot have writable targets.</returns>
        // URP makes the G-buffer textures before the passes of this event and draws them after (UniversalRenderer
        // CreateGbufferTextures, then BeforeRenderingGbuffer, then the G-buffer pass), and the handles are public. So the
        // new textures take their place, also as the camera color (GBuffer3). A target that is not a G-buffer texture of
        // its own (the normals of a depth-normals prepass, or the back buffer) cannot change. The Looga lighting pass must
        // run: the URP lights need the stencil bits that only a draw writes.
        public static bool MakeWritable(RenderGraph renderGraph, UniversalResourceData resources)
        {
            if (Shader.GetGlobalInteger(LoogaLightingActiveId) != 1) return false;

            TextureHandle[] gBuffer = resources.gBuffer;
            if (resources.isActiveTargetBackBuffer || gBuffer == null || gBuffer.Length < Targets) return false;

            for (int index = 0; index < Targets; index++)
            {
                if (!gBuffer[index].IsValid() || gBuffer[index].Equals(resources.cameraNormalsTexture)) return false;
            }
            for (int index = 0; index < Targets; index++)
            {
                TextureDesc desc = renderGraph.GetTextureDesc(gBuffer[index]);
                if (desc.enableRandomWrite) continue;

                desc.enableRandomWrite = true;
                TextureHandle writable = renderGraph.CreateTexture(desc);
                if (gBuffer[index].Equals(resources.cameraColor)) resources.cameraColor = writable;
                gBuffer[index] = writable;
            }
            return true;
        }
    }
}
