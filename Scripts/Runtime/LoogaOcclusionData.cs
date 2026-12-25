using UnityEngine;
using UnityEngine.Rendering;
using UnityEngine.Rendering.RenderGraphModule;

namespace LoogaSoft.Lighting
{
    /// <summary>
    /// The ambient occlusion of Looga GTAO for the later passes of the same camera. It is not in the frame data while the effect or its
    /// bent normals are off.
    /// </summary>
    public sealed class LoogaOcclusionData : ContextItem
    {
        /// <summary>The open direction in world space in rgb (0.5 = zero), and the visibility in a (1 = open).</summary>
        public TextureHandle Texture;
        /// <summary>The part of the occlusion that the lighting pass applies to the ambient light, 0 to 1.</summary>
        public float IndirectStrength;
        /// <summary>
        /// The light that nearby surfaces reflect to the pixel, already multiplied with the part of the light that they block. It is not
        /// valid without the near field (<see cref="LoogaGtaoRendererFeature.NearField"/>) or without a last picture.
        /// </summary>
        public TextureHandle NearLight;

        /// <summary>The camera whose global illumination takes <see cref="NearLight"/> in this render. Null: nobody needs it.</summary>
        public static Camera NearLightCamera { get; set; }

        public override void Reset()
        {
            Texture = TextureHandle.nullHandle;
            NearLight = TextureHandle.nullHandle;
            IndirectStrength = 0f;
        }
    }
}
