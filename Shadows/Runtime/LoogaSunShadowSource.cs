using UnityEngine;
using UnityEngine.Rendering;
using UnityEngine.Rendering.RenderGraphModule;

namespace LoogaSoft.Shadows
{
    /// <summary>
    /// Another method for the shadows of the main light of one camera (Looga Sun Rays). The camera has shadow pages only while a system
    /// reads them (<see cref="LoogaShadowPageReaders"/>). With a source, they have fewer texels.
    /// </summary>
    internal abstract class LoogaSunShadowSource
    {
        /// <summary>The pages of a camera with a source: fog and water do not need more texels.</summary>
        public const LoogaShadowLevelResolution PageResolution = LoogaShadowLevelResolution.Texels2048;

        /// <summary>The source, or null when the shadow pages do all shadows.</summary>
        public static LoogaSunShadowSource Current { get; set; }

        /// <summary>
        /// True = the source uses the async compute queue. It then starts before the shadow pages, and its result is ready after the
        /// global illumination and the reflections.
        /// </summary>
        public virtual bool StartsEarly => false;

        /// <summary>True when the source has the camera. The answer is the same while its data loads.</summary>
        public abstract bool Takes(Camera camera);

        /// <summary>
        /// Updates the source, once for each render of a camera that it has. False while its data loads: the shadow pages then
        /// draw the shadows of all surfaces. size: the pixels of the camera target.
        /// </summary>
        public abstract bool Prepare(Camera camera, Light sun, Vector2Int size);

        /// <summary>
        /// Records the shadows after the G-buffer. The passes write each pixel of the target: x is the part of the sun that the
        /// pixel sees, y is 0. False when the frame has no input for them.
        /// </summary>
        public abstract bool Record(RenderGraph renderGraph, ContextContainer frameData, TextureHandle target,
            in LoogaShadowResolvedSettings settings);

        /// <summary>The camera that has no shadow pages in this frame. The source gives the shadows of its transparent surfaces.</summary>
        public Camera PagelessCamera { get; set; }

        /// <summary>True when the source can give the shadows of transparent surfaces.</summary>
        public virtual bool SupportsTransparents => false;

        /// <summary>Records the shadows in the air for mist and other transparent surfaces. Record ran before.</summary>
        public virtual void RecordTransparents(RenderGraph renderGraph, ContextContainer frameData)
        {
        }
    }
}
