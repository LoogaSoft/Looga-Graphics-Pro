using System.Collections.Generic;
using LoogaSoft.Instancing;
using UnityEngine;
using UnityEngine.Experimental.Rendering;
using UnityEngine.Rendering;
using UnityEngine.Rendering.RenderGraphModule;
using UnityEngine.Rendering.Universal;

namespace LoogaSoft.PostProcessing
{
    /// <summary>
    /// Keeps the finished picture of a camera whose upscaler replaces the temporal antialiasing (<see cref="LoogaUpscaling"/>), for
    /// <see cref="LoogaPreviousPicture"/>. Without it the ground and the virtual geometry shade each pixel, and the light from the last
    /// picture is missing. It runs after the upscaler and before the tonemapping. The picture has the size at which the camera draws.
    /// </summary>
    internal sealed class LoogaUpscaledPicturePass : ScriptableRenderPass
    {
        private const string ComputeName = "LoogaUpscaledPicture";
        private const int GroupSize = 8;

        private static readonly int SourceId = Shader.PropertyToID("_Source");
        private static readonly int PictureId = Shader.PropertyToID("_Picture");
        private static readonly int ExposureId = Shader.PropertyToID("_Exposure");
        private static readonly int SizeId = Shader.PropertyToID("_Size");

        private sealed class PassData
        {
            public ComputeShader Compute;
            public TextureHandle Source;
            public TextureHandle Picture;
            public BufferHandle Exposure;
            // zw = 1 / size of the picture, x = 1: the source has the exposure.
            public Vector4 Size;
            public Vector2Int Groups;
            public Camera Camera;
            public RTHandle PictureColor;
            public Matrix4x4 ViewProjection;
            public GraphicsBuffer ExposureBuffer;
            public int Frame;
        }

        private readonly Dictionary<Camera, RTHandle> _pictures = new();
        private readonly List<Camera> _destroyed = new();
        private readonly ProfilingSampler _sampler = new("Looga Upscaled Picture");
        private ComputeShader _compute;
        private GraphicsBuffer _exposure;

        public LoogaUpscaledPicturePass()
        {
            renderPassEvent = RenderPassEvent.AfterRenderingPostProcessing;
            requiresIntermediateTexture = true;
            ConfigureInput(ScriptableRenderPassInput.Depth);
        }

        /// <summary>True when the upscaler makes the finished picture of this camera from several frames.</summary>
        public static bool IsNeeded(in CameraData cameraData)
        {
            return cameraData.cameraType == CameraType.Game && cameraData.antialiasing == AntialiasingMode.TemporalAntiAliasing &&
                SystemInfo.supportsComputeShaders && LoogaUrpUpscaler.ReplacesTemporalAntialiasing;
        }

        /// <summary>False without the compute shader. exposure: the exposure buffer of the camera.</summary>
        public bool Setup(GraphicsBuffer exposure)
        {
            if (_compute == null) _compute = Resources.Load<ComputeShader>(ComputeName);
            _exposure = exposure;
            return _compute != null && exposure != null;
        }

        /// <summary>Releases the picture of a camera that does not need this pass now.</summary>
        public void Release(Camera camera)
        {
            if (_pictures.Remove(camera, out RTHandle picture)) picture.Release();
        }

        public void Dispose()
        {
            foreach (RTHandle picture in _pictures.Values) picture.Release();
            _pictures.Clear();
        }

        public override void RecordRenderGraph(RenderGraph renderGraph, ContextContainer frameData)
        {
            var resources = frameData.Get<UniversalResourceData>();
            if (resources.isActiveTargetBackBuffer || !resources.cameraDepthTexture.IsValid() ||
                !frameData.Contains<LoogaExposureData>())
            {
                return;
            }

            TextureHandle source = resources.activeColorTexture;
            if (renderGraph.GetTextureDesc(source).msaaSamples != MSAASamples.None) return;

            // The color has the output size now. The depth still has the size at which the camera draws.
            TextureDesc drawn = renderGraph.GetTextureDesc(resources.cameraDepthTexture);
            var exposure = frameData.Get<LoogaExposureData>();
            Camera camera = frameData.Get<UniversalCameraData>().camera;
            RTHandle picture = GetPicture(camera, drawn.width, drawn.height);
            using IComputeRenderGraphBuilder builder = renderGraph.AddComputePass("Looga Upscaled Picture", out PassData data, _sampler);
            data.Compute = _compute;
            data.Source = source;
            data.Picture = renderGraph.ImportTexture(picture);
            data.Exposure = exposure.exposure;
            data.Size = new Vector4(exposure.applied ? 1f : 0f, 0f, 1f / drawn.width, 1f / drawn.height);
            data.Groups = new Vector2Int((drawn.width + GroupSize - 1) / GroupSize, (drawn.height + GroupSize - 1) / GroupSize);
            data.Camera = camera;
            data.PictureColor = picture;
            data.ViewProjection = GL.GetGPUProjectionMatrix(camera.nonJitteredProjectionMatrix, true) * camera.worldToCameraMatrix;
            data.ExposureBuffer = _exposure;
            data.Frame = Time.renderedFrameCount;
            builder.UseTexture(data.Source);
            builder.UseTexture(data.Picture, AccessFlags.WriteAll);
            builder.UseBuffer(data.Exposure);
            builder.SetRenderFunc(static (PassData pass, ComputeGraphContext context) =>
            {
                ComputeCommandBuffer cmd = context.cmd;
                cmd.SetComputeVectorParam(pass.Compute, SizeId, pass.Size);
                cmd.SetComputeTextureParam(pass.Compute, 0, SourceId, pass.Source);
                cmd.SetComputeTextureParam(pass.Compute, 0, PictureId, pass.Picture);
                cmd.SetComputeBufferParam(pass.Compute, 0, ExposureId, pass.Exposure);
                cmd.DispatchCompute(pass.Compute, 0, pass.Groups.x, pass.Groups.y, 1);
                // Registered when the pass runs: the passes of this render that ran before it read the last picture.
                LoogaPreviousPicture.Set(pass.Camera, pass.PictureColor, pass.ViewProjection, pass.ExposureBuffer, pass.Frame);
            });
        }

        private RTHandle GetPicture(Camera camera, int width, int height)
        {
            ReleaseDestroyed();
            if (_pictures.TryGetValue(camera, out RTHandle picture) && picture.rt != null && picture.rt.width == width &&
                picture.rt.height == height)
            {
                return picture;
            }

            picture?.Release();
            picture = RTHandles.Alloc(width, height, GraphicsFormat.R16G16B16A16_SFloat, enableRandomWrite: true,
                filterMode: FilterMode.Bilinear, wrapMode: TextureWrapMode.Clamp, name: "Looga Upscaled Picture");
            _pictures[camera] = picture;
            return picture;
        }

        private void ReleaseDestroyed()
        {
            foreach (Camera camera in _pictures.Keys)
            {
                if (!camera) _destroyed.Add(camera);
            }
            foreach (Camera camera in _destroyed) Release(camera);
            _destroyed.Clear();
        }
    }
}
