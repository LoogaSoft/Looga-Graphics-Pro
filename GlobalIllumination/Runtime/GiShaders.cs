using UnityEngine;
using UnityEngine.Rendering;
using UnityEngine.Rendering.UnifiedRayTracing;

namespace LoogaSoft.GlobalIllumination
{
    /// <summary>The compute shaders of the global illumination and their kernels.</summary>
    internal sealed class GiShaders
    {
        internal readonly struct Kernel
        {
            public readonly ComputeShader Shader;
            public readonly int Index;

            public Kernel(string resource, string kernel)
            {
                Shader = Resources.Load<ComputeShader>(resource);
                Index = Shader && Shader.HasKernel(kernel) ? Shader.FindKernel(kernel) : -1;
            }

            public bool IsValid => Index >= 0 && Shader.IsSupported(Index);
        }

        public readonly Kernel Scroll = new("LoogaGiScroll", "Scroll");
        public readonly Kernel Evict = new("LoogaGiEvict", "Evict");
        public readonly Kernel ClearFreeList = new("LoogaGiEvict", "ClearFreeList");
        public readonly Kernel CollectFreePatches = new("LoogaGiEvict", "CollectFreePatches");
        public readonly Kernel FlatNormals = new("LoogaGiFlatNormals", "ResolveFlatNormalsMain");
        public readonly Kernel ScreenAllocation = new("LoogaGiScreenAllocation", "AllocateMain");
        public readonly Kernel Estimate;
        public readonly Kernel SpatialFilter = new("LoogaGiSpatialFilter", "FilterSpatially");
        public readonly Kernel TemporalFilter = new("LoogaGiTemporalFilter", "FilterTemporally");
        public readonly Kernel BounceAllocation = new("LoogaGiBounceAllocation", "Allocate");
        public readonly Kernel Lookup = new("LoogaGiLookup", "LookupMain");
        public readonly Kernel Denoise = new("LoogaGiDenoise", "DenoiseMain");
        public readonly Kernel Upsample = new("LoogaGiUpsample", "UpsampleMain");
        public readonly LocalKeyword OctahedralNormals;

        public GiShaders(bool hardware)
        {
            Estimate = new Kernel("LoogaGiEstimate", hardware ? "EstimateHardware" : "MainRayGenShader");
            if (!Upsample.Shader) return;

            OctahedralNormals = new LocalKeyword(Upsample.Shader, "_GBUFFER_NORMALS_OCT");
            IsValid = Scroll.IsValid && Evict.IsValid && ClearFreeList.IsValid && CollectFreePatches.IsValid &&
                FlatNormals.IsValid && ScreenAllocation.IsValid && Estimate.IsValid && SpatialFilter.IsValid && TemporalFilter.IsValid && BounceAllocation.IsValid &&
                Lookup.IsValid && Denoise.IsValid && Upsample.IsValid;
        }

        public bool IsValid { get; }
        /// <summary>The estimate for the software rays. Null with hardware rays.</summary>
        public IRayTracingShader SoftwareEstimate { get; private set; }

        public void CreateSoftwareShader(RayTracingContext context)
        {
            SoftwareEstimate = context.CreateRayTracingShader(Estimate.Shader);
        }
    }
}
