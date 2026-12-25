using LoogaSoft.Instancing;
using UnityEngine;
using UnityEngine.Experimental.Rendering;
using UnityEngine.Rendering;
using UnityEngine.Rendering.RenderGraphModule;
using UnityEngine.Rendering.Universal;

namespace LoogaSoft.Lighting
{
    /// <summary>
    /// The near field of the ambient light: the occlusion and the open direction as Looga GTAO, and the light that nearby surfaces reflect
    /// in the last picture. It writes the texture of GTAO, so the lighting needs no change.
    /// </summary>
    internal sealed class LoogaNearFieldPass : ScriptableRenderPass
    {
        private const string ComputeName = "LoogaNearField";
        private const int GroupSize = 8;
        // Limits for the loops on the graphics card.
        private const int MaximumSlices = 8;
        private const int MaximumSteps = 16;
        // The thickness of a surface relative to the radius.
        private const float Thickness = 0.3f;
        // The largest light of one sample after the exposure, as Unreal Lumen.
        private const float MaximumLight = 5f;
        // A picture that is older than this many frames is from another place.
        private const int MaximumPictureAge = 2;

        public struct Settings
        {
            public float Radius;
            public float MinimumPixels;
            public float MaximumPixels;
            public int Slices;
            public int Steps;
            // The full pixels of one work texel on each axis.
            public int Scale;
            public float IndirectStrength;
            public bool PublishesDirection;
            public bool HasOctahedralNormals;
            public bool IsAsync;
        }

        private static class Ids
        {
            public static readonly int Result = Shader.PropertyToID("_GTBNTexture");
            public static readonly int Depth = Shader.PropertyToID("_NearDepth");
            public static readonly int Normals = Shader.PropertyToID("_NearNormals");
            public static readonly int NormalsAreOct = Shader.PropertyToID("_NearNormalsAreOct");
            public static readonly int FullSize = Shader.PropertyToID("_NearFullSize");
            public static readonly int WorkSize = Shader.PropertyToID("_NearWorkSize");
            public static readonly int View = Shader.PropertyToID("_NearView");
            public static readonly int InverseView = Shader.PropertyToID("_NearInverseView");
            public static readonly int BottomLeft = Shader.PropertyToID("_NearBottomLeft");
            public static readonly int ExtentX = Shader.PropertyToID("_NearExtentX");
            public static readonly int ExtentY = Shader.PropertyToID("_NearExtentY");
            public static readonly int Radius = Shader.PropertyToID("_NearRadius");
            public static readonly int Quality = Shader.PropertyToID("_NearQuality");
            public static readonly int Picture = Shader.PropertyToID("_NearPicture");
            public static readonly int Exposure = Shader.PropertyToID("_NearExposure");
            public static readonly int PreviousViewProjection = Shader.PropertyToID("_NearPreviousViewProjection");
            public static readonly int Light = Shader.PropertyToID("_NearLight");
            public static readonly int Surfaces = Shader.PropertyToID("_NearSurfaces");
            public static readonly int SurfacesOut = Shader.PropertyToID("_NearSurfacesOut");
            public static readonly int Colors = Shader.PropertyToID("_NearColors");
            public static readonly int ColorsOut = Shader.PropertyToID("_NearColorsOut");
            public static readonly int Occlusion = Shader.PropertyToID("_NearOcclusion");
            public static readonly int OcclusionOut = Shader.PropertyToID("_NearOcclusionOut");
            public static readonly int Bounce = Shader.PropertyToID("_NearBounce");
            public static readonly int BounceOut = Shader.PropertyToID("_NearBounceOut");
        }

        private sealed class PassData
        {
            public LoogaNearFieldPass Pass;
            public Settings Settings;
            public TextureHandle Depth;
            public TextureHandle Normals;
            public TextureHandle Picture;
            public BufferHandle Exposure;
            public TextureHandle Surfaces;
            public TextureHandle Colors;
            public TextureHandle WorkOcclusion;
            public TextureHandle ScratchOcclusion;
            public TextureHandle Occlusion;
            public TextureHandle WorkBounce;
            public TextureHandle ScratchBounce;
            public TextureHandle Bounce;
            public Matrix4x4 View;
            public Matrix4x4 InverseView;
            public Matrix4x4 PreviousViewProjection;
            public Vector4 BottomLeft;
            public Vector4 ExtentX;
            public Vector4 ExtentY;
            public float PixelsPerMeter;
            public bool HasLight;
            public Vector2Int Size;
            public Vector2Int WorkSize;
        }

        private readonly BaseRenderFunc<PassData, ComputeGraphContext> _renderFunc = Render;
        private ComputeShader _compute;
        private Settings _settings;
        private int _prepare;
        private int _search;
        private int _blurHorizontal;
        private int _blurVertical;
        private int _upsample;

        /// <summary>False when the shader does not run on this graphics card.</summary>
        public bool Setup(Settings settings)
        {
            if (!_compute)
            {
                _compute = Resources.Load<ComputeShader>(ComputeName);
                if (!_compute) return false;

                _prepare = _compute.FindKernel("Prepare");
                _search = _compute.FindKernel("Search");
                _blurHorizontal = _compute.FindKernel("BlurHorizontal");
                _blurVertical = _compute.FindKernel("BlurVertical");
                _upsample = _compute.FindKernel("Upsample");
            }
            if (!_compute.IsSupported(_search)) return false;

            settings.Slices = Mathf.Clamp(settings.Slices, 1, MaximumSlices);
            settings.Steps = Mathf.Clamp(settings.Steps, 1, MaximumSteps);
            _settings = settings;
            renderPassEvent = LoogaGtaoRendererFeature.GetEvent(settings.IsAsync);
            return true;
        }

        public override void RecordRenderGraph(RenderGraph renderGraph, ContextContainer frameData)
        {
            var resources = frameData.Get<UniversalResourceData>();
            var cameraData = frameData.Get<UniversalCameraData>();
            TextureHandle depth = resources.activeDepthTexture;
            TextureHandle normals = resources.gBuffer[2];
            if (!depth.IsValid() || !normals.IsValid()) return;

            using IComputeRenderGraphBuilder builder = renderGraph.AddComputePass("Compute Looga GTAO", out PassData data);
            Camera camera = cameraData.camera;
            int width = cameraData.cameraTargetDescriptor.width;
            int height = cameraData.cameraTargetDescriptor.height;
            data.Pass = this;
            data.Settings = _settings;
            data.Size = new Vector2Int(width, height);
            data.WorkSize = new Vector2Int(DivideUp(width, _settings.Scale), DivideUp(height, _settings.Scale));
            data.Depth = depth;
            data.Normals = normals;
            SetView(data, camera, height);
            SetPicture(renderGraph, data, camera);

            Vector2Int work = data.WorkSize;
            // A direction and a visibility from 0 to 1: 8 bits for each, as Unreal.
            const GraphicsFormat OcclusionFormat = GraphicsFormat.R8G8B8A8_UNorm;
            const GraphicsFormat LightFormat = GraphicsFormat.B10G11R11_UFloatPack32;
            data.Surfaces = Create(renderGraph, work, GraphicsFormat.R32G32_UInt, "Looga Near Field Surfaces");
            data.Colors = Create(renderGraph, work, LightFormat, "Looga Near Field Colors");
            data.WorkOcclusion = Create(renderGraph, work, OcclusionFormat, "Looga Near Field Work Occlusion");
            data.ScratchOcclusion = Create(renderGraph, work, OcclusionFormat, "Looga Near Field Scratch Occlusion");
            data.WorkBounce = Create(renderGraph, work, LightFormat, "Looga Near Field Work Light");
            data.ScratchBounce = Create(renderGraph, work, LightFormat, "Looga Near Field Scratch Light");
            data.Occlusion = Create(renderGraph, data.Size, OcclusionFormat, "Looga GTAO Target");
            data.Bounce = Create(renderGraph, data.HasLight ? data.Size : Vector2Int.one, LightFormat, "Looga Near Field Light");

            builder.EnableAsyncCompute(_settings.IsAsync);
            builder.UseTexture(data.Depth);
            builder.UseTexture(data.Normals);
            builder.UseTexture(data.Picture);
            builder.UseBuffer(data.Exposure);
            builder.UseTexture(data.Surfaces, AccessFlags.ReadWrite);
            builder.UseTexture(data.Colors, AccessFlags.ReadWrite);
            builder.UseTexture(data.WorkOcclusion, AccessFlags.ReadWrite);
            builder.UseTexture(data.ScratchOcclusion, AccessFlags.ReadWrite);
            builder.UseTexture(data.WorkBounce, AccessFlags.ReadWrite);
            builder.UseTexture(data.ScratchBounce, AccessFlags.ReadWrite);
            builder.UseTexture(data.Occlusion, AccessFlags.WriteAll);
            builder.UseTexture(data.Bounce, AccessFlags.WriteAll);
            builder.SetGlobalTextureAfterPass(data.Occlusion, Ids.Result);
            builder.SetRenderFunc(_renderFunc);

            if (!_settings.PublishesDirection) return;

            LoogaOcclusionData occlusion = frameData.GetOrCreate<LoogaOcclusionData>();
            occlusion.Texture = data.Occlusion;
            occlusion.IndirectStrength = _settings.IndirectStrength;
            occlusion.NearLight = data.HasLight ? data.Bounce : TextureHandle.nullHandle;
        }

        private static void SetView(PassData data, Camera camera, int height)
        {
            Matrix4x4 projection = camera.projectionMatrix;
            Matrix4x4 inverseProjection = projection.inverse;
            Vector3 bottomLeft = GetViewRay(inverseProjection, -1f, -1f);
            data.View = camera.worldToCameraMatrix;
            data.InverseView = camera.cameraToWorldMatrix;
            data.BottomLeft = bottomLeft;
            data.ExtentX = GetViewRay(inverseProjection, 1f, -1f) - bottomLeft;
            data.ExtentY = GetViewRay(inverseProjection, -1f, 1f) - bottomLeft;
            data.PixelsPerMeter = 0.5f * height * projection.m11;
        }

        // The view position of a point on the screen at a depth of 1 meter.
        private static Vector3 GetViewRay(in Matrix4x4 inverseProjection, float x, float y)
        {
            Vector4 position = inverseProjection * new Vector4(x, y, 0f, 1f);
            Vector3 ray = new Vector3(position.x, position.y, position.z) / position.w;
            return ray / -ray.z;
        }

        // The temporal pass of the last frame writes the picture. Without it, the near field has no light, only the occlusion.
        private static void SetPicture(RenderGraph renderGraph, PassData data, Camera camera)
        {
            bool hasPicture = LoogaPreviousPicture.TryGet(camera, out RTHandle color, out Matrix4x4 viewProjection,
                out GraphicsBuffer exposure, out int frame);
            data.HasLight = hasPicture && LoogaOcclusionData.NearLightCamera == camera &&
                Time.renderedFrameCount - frame <= MaximumPictureAge;
            if (data.HasLight)
            {
                data.Picture = renderGraph.ImportTexture(color);
                data.PreviousViewProjection = viewProjection;
                data.Exposure = renderGraph.ImportBuffer(exposure);
                return;
            }

            // The kernels need all their inputs.
            data.Picture = renderGraph.defaultResources.blackTexture;
            data.PreviousViewProjection = Matrix4x4.identity;
            data.Exposure = renderGraph.CreateBuffer(new BufferDesc(1, 16) { name = "Looga Near Field No Exposure" });
        }

        private static TextureHandle Create(RenderGraph renderGraph, Vector2Int size, GraphicsFormat format, string name)
        {
            return renderGraph.CreateTexture(new TextureDesc(size.x, size.y)
            {
                name = name,
                format = format,
                enableRandomWrite = true
            });
        }

        private static void Render(PassData data, ComputeGraphContext context)
        {
            ComputeCommandBuffer commands = context.cmd;
            LoogaNearFieldPass pass = data.Pass;
            ComputeShader compute = pass._compute;
            Settings settings = data.Settings;
            commands.SetComputeVectorParam(compute, Ids.FullSize,
                new Vector4(data.Size.x, data.Size.y, 1f / data.Size.x, 1f / data.Size.y));
            commands.SetComputeIntParams(compute, Ids.WorkSize, data.WorkSize.x, data.WorkSize.y, settings.Scale, 0);
            commands.SetComputeMatrixParam(compute, Ids.View, data.View);
            commands.SetComputeMatrixParam(compute, Ids.InverseView, data.InverseView);
            commands.SetComputeMatrixParam(compute, Ids.PreviousViewProjection, data.PreviousViewProjection);
            commands.SetComputeVectorParam(compute, Ids.BottomLeft, data.BottomLeft);
            commands.SetComputeVectorParam(compute, Ids.ExtentX, data.ExtentX);
            commands.SetComputeVectorParam(compute, Ids.ExtentY, data.ExtentY);
            commands.SetComputeVectorParam(compute, Ids.Radius,
                new Vector4(settings.Radius, data.PixelsPerMeter, settings.MinimumPixels, settings.MaximumPixels));
            commands.SetComputeVectorParam(compute, Ids.Quality,
                new Vector4(settings.Slices, settings.Steps, Thickness, MaximumLight));
            commands.SetComputeIntParam(compute, Ids.NormalsAreOct, settings.HasOctahedralNormals ? 1 : 0);
            commands.SetComputeIntParam(compute, Ids.Light, data.HasLight ? 1 : 0);

            int prepare = pass._prepare;
            commands.SetComputeTextureParam(compute, prepare, Ids.Depth, data.Depth);
            commands.SetComputeTextureParam(compute, prepare, Ids.Normals, data.Normals);
            commands.SetComputeTextureParam(compute, prepare, Ids.Picture, data.Picture);
            commands.SetComputeBufferParam(compute, prepare, Ids.Exposure, data.Exposure);
            commands.SetComputeTextureParam(compute, prepare, Ids.SurfacesOut, data.Surfaces);
            commands.SetComputeTextureParam(compute, prepare, Ids.ColorsOut, data.Colors);
            Dispatch(commands, compute, prepare, data.WorkSize);

            int search = pass._search;
            commands.SetComputeTextureParam(compute, search, Ids.Surfaces, data.Surfaces);
            commands.SetComputeTextureParam(compute, search, Ids.Colors, data.Colors);
            commands.SetComputeTextureParam(compute, search, Ids.OcclusionOut, data.WorkOcclusion);
            commands.SetComputeTextureParam(compute, search, Ids.BounceOut, data.WorkBounce);
            Dispatch(commands, compute, search, data.WorkSize);

            Blur(commands, data, pass._blurHorizontal, data.WorkOcclusion, data.WorkBounce, data.ScratchOcclusion, data.ScratchBounce);
            Blur(commands, data, pass._blurVertical, data.ScratchOcclusion, data.ScratchBounce, data.WorkOcclusion, data.WorkBounce);

            int upsample = pass._upsample;
            commands.SetComputeTextureParam(compute, upsample, Ids.Depth, data.Depth);
            commands.SetComputeTextureParam(compute, upsample, Ids.Normals, data.Normals);
            commands.SetComputeTextureParam(compute, upsample, Ids.Surfaces, data.Surfaces);
            commands.SetComputeTextureParam(compute, upsample, Ids.Occlusion, data.WorkOcclusion);
            commands.SetComputeTextureParam(compute, upsample, Ids.Bounce, data.WorkBounce);
            commands.SetComputeTextureParam(compute, upsample, Ids.OcclusionOut, data.Occlusion);
            commands.SetComputeTextureParam(compute, upsample, Ids.BounceOut, data.Bounce);
            Dispatch(commands, compute, upsample, data.Size);
        }

        private static void Blur(ComputeCommandBuffer commands, PassData data, int kernel, TextureHandle occlusion, TextureHandle bounce,
            TextureHandle occlusionOut, TextureHandle bounceOut)
        {
            ComputeShader compute = data.Pass._compute;
            commands.SetComputeTextureParam(compute, kernel, Ids.Surfaces, data.Surfaces);
            commands.SetComputeTextureParam(compute, kernel, Ids.Occlusion, occlusion);
            commands.SetComputeTextureParam(compute, kernel, Ids.Bounce, bounce);
            commands.SetComputeTextureParam(compute, kernel, Ids.OcclusionOut, occlusionOut);
            commands.SetComputeTextureParam(compute, kernel, Ids.BounceOut, bounceOut);
            Dispatch(commands, compute, kernel, data.WorkSize);
        }

        private static void Dispatch(ComputeCommandBuffer commands, ComputeShader compute, int kernel, Vector2Int size)
        {
            commands.DispatchCompute(compute, kernel, DivideUp(size.x, GroupSize), DivideUp(size.y, GroupSize), 1);
        }

        private static int DivideUp(int value, int divisor)
        {
            return (value + divisor - 1) / divisor;
        }
    }
}
