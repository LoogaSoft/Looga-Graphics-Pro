using UnityEngine.Rendering;
using UnityEngine.Rendering.RenderGraphModule;

namespace LoogaSoft.Atmosphere
{
    /// <summary>
    /// The sky LUTs of this camera in the render graph. A pass on another GPU queue must use these handles, so the graph
    /// makes it wait for the LUTs.
    /// </summary>
    internal sealed class LoogaSkyLutData : ContextItem
    {
        public TextureHandle Transmittance;
        public TextureHandle SkyView;

        public override void Reset()
        {
            Transmittance = TextureHandle.nullHandle;
            SkyView = TextureHandle.nullHandle;
        }
    }
}
