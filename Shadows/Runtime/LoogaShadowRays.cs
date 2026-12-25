using UnityEngine;
using UnityEngine.Rendering;

namespace LoogaSoft.Shadows
{
    /// <summary>
    /// Soft sun shadows from short rays with an early end (LoogaShadowRays.compute). It writes the visibility and the penumbra
    /// width of each pixel. The globals of the resolve must be set, and the target needs random write.
    /// </summary>
    internal sealed class LoogaShadowRays
    {
        private const string ShaderResource = "LoogaShadowRays";
        private const string KernelName = "LoogaTraceShadowRays";
        private const string ThreeStepsKeyword = "LOOGA_THREE_RAY_STEPS";
        private const int GroupPixels = 8;

        private static readonly int TraceId = Shader.PropertyToID("_LoogaRayTrace");
        private static readonly int OptionsId = Shader.PropertyToID("_LoogaRayTraceOptions");
        private static readonly int TargetId = Shader.PropertyToID("_LoogaRayTarget");

        private ComputeShader _shader;
        private int _kernel;
        private LocalKeyword _threeSteps;

        /// <summary>Loads the shader. False without support: the filter then runs.</summary>
        public bool Prepare()
        {
            if (!SystemInfo.supportsComputeShaders) return false;
            if (_shader == null)
            {
                _shader = Resources.Load<ComputeShader>(ShaderResource);
                if (_shader == null || !_shader.HasKernel(KernelName)) return false;

                _kernel = _shader.FindKernel(KernelName);
                _threeSteps = new LocalKeyword(_shader, ThreeStepsKeyword);
            }
            return _shader.IsSupported(_kernel);
        }

        /// <summary>
        /// trace, options: the vectors _LoogaRayTrace and _LoogaRayTraceOptions of the shader. threeSteps: 3 steps on a ray in place of 4.
        /// </summary>
        public void Record(CommandBuffer cmd, RTHandle target, Vector4 trace, Vector4 options, bool threeSteps)
        {
            RenderTexture texture = target.rt;
            cmd.SetKeyword(_shader, _threeSteps, threeSteps);
            cmd.SetComputeVectorParam(_shader, TraceId, trace);
            cmd.SetComputeVectorParam(_shader, OptionsId, options);
            cmd.SetComputeTextureParam(_shader, _kernel, TargetId, target);
            cmd.DispatchCompute(_shader, _kernel, (texture.width + GroupPixels - 1) / GroupPixels,
                (texture.height + GroupPixels - 1) / GroupPixels, 1);
        }
    }
}
