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
            bool on = camera != null && s_Cameras.TryGetValue(camera.GetEntityId(), out (Texture Offsets, int Frame) entry) &&
                entry.Offsets != null && entry.Frame == Time.renderedFrameCount;
            cmd.SetGlobalTexture(OffsetsId, on ? s_Cameras[camera.GetEntityId()].Offsets : GetNone());
            cmd.SetGlobalFloat(OffsetsOnId, on ? 1f : 0f);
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
