using System.Collections.Generic;
using UnityEngine;
using UnityEngine.Experimental.Rendering;
using UnityEngine.Rendering;

namespace LoogaSoft.Shadows
{
    /// <summary>
    /// Per camera: a texture with the way from each drawn pixel to the place where it takes its main light shadow
    /// (LoogaShadowReceiverOffset.hlsl). A renderer that sways plants over a shadow that stands still writes it after the
    /// G-buffer, so the leaves take the shadow of their rest pose. The page marks and the shadow resolve read it.
    /// </summary>
    public static class LoogaShadowReceiverOffsets
    {
        private static readonly int OffsetsId = Shader.PropertyToID("_LoogaReceiverOffsets");
        private static readonly int OffsetsOnId = Shader.PropertyToID("_LoogaReceiverOffsetsOn");

        private static readonly Dictionary<EntityId, (Texture Offsets, int Frame)> s_Cameras = new();
        private static RenderTexture s_None;

        /// <summary>
        /// Gives the offsets of a camera for this frame. offsets: R32_UInt in the size of the camera target, 0 = no offset.
        /// Call before the shadow passes of the camera execute.
        /// </summary>
        public static void Set(Camera camera, Texture offsets)
        {
            if (camera != null) s_Cameras[camera.GetEntityId()] = (offsets, Time.renderedFrameCount);
        }

        // Binds the offsets of the camera, or a placeholder, for the shadow shaders of this camera.
        internal static void Bind(CommandBuffer cmd, Camera camera)
        {
            bool on = TryGet(camera, out Texture offsets);
            cmd.SetGlobalTexture(OffsetsId, on ? offsets : GetNone());
            cmd.SetGlobalFloat(OffsetsOnId, on ? 1f : 0f);
        }

        // The same for one kernel. A pass for the async compute queue cannot set a texture for all shaders.
        internal static void Bind(IComputeCommandBuffer cmd, ComputeShader shader, int kernel, Camera camera)
        {
            bool on = TryGet(camera, out Texture offsets);
            shader.SetTexture(kernel, OffsetsId, on ? offsets : GetNone());
            cmd.SetComputeFloatParam(shader, OffsetsOnId, on ? 1f : 0f);
        }

        private static bool TryGet(Camera camera, out Texture offsets)
        {
            offsets = null;
            if (camera == null || !s_Cameras.TryGetValue(camera.GetEntityId(), out (Texture Offsets, int Frame) entry)) return false;

            offsets = entry.Offsets;
            return offsets != null && entry.Frame == Time.renderedFrameCount;
        }

        // A dispatch needs a texture of the right kind for each texture that its kernel declares.
        private static RenderTexture GetNone()
        {
            if (s_None != null) return s_None;

            s_None = new RenderTexture(new RenderTextureDescriptor(1, 1, GraphicsFormat.R32_UInt, GraphicsFormat.None))
            {
                name = "Looga Shadow No Receiver Offsets",
                hideFlags = HideFlags.HideAndDontSave
            };
            s_None.Create();
            return s_None;
        }

        [RuntimeInitializeOnLoadMethod(RuntimeInitializeLoadType.SubsystemRegistration)]
        private static void ResetState()
        {
            s_Cameras.Clear();
        }
    }
}
