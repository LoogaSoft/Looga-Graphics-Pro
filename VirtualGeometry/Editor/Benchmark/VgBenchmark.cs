using System;
using System.Collections.Generic;
using System.Diagnostics;
using UnityEditor;
using UnityEngine;
using UnityEngine.Experimental.Rendering;
using UnityEngine.Rendering;
using Object = UnityEngine.Object;

namespace LoogaSoft.VirtualGeometry.Editor
{
    /// <summary>
    /// Measures the GPU stages of the virtual geometry camera path outside URP, in isolated command buffers.
    /// The session uses its own <see cref="VgScene"/>, its own renderer and hidden cameras, so it does not change the
    /// open scene. A stage time is the wall time from the submit to a GPU readback, divided by the recorded repeats.
    /// The session reports the median of several runs. A stage of a prefix is the difference of two cases.
    /// </summary>
    public sealed class VgBenchmarkSession : IDisposable
    {
        private static readonly GraphicsFormat[] GBufferFormats =
        {
            GraphicsFormat.R8G8B8A8_SRGB, GraphicsFormat.R8G8B8A8_UNorm, GraphicsFormat.R8G8B8A8_UNorm,
            GraphicsFormat.B10G11R11_UFloatPack32
        };

        /// <summary>The default recorded repeats of a stage in one run.</summary>
        public const int DefaultRepeats = 40;

        /// <summary>The default runs of a stage. With 40 repeats and 9 runs, the spread of three results is about 2 %.</summary>
        public const int DefaultRuns = 9;

        private const int MinimumWarmFrames = 5;
        private const int MaximumWarmFrames = 16;

        private readonly GraphicsBuffer _fence = new(GraphicsBuffer.Target.Raw, 1, 4);
        private readonly uint[] _fenceValue = { 1u };
        private readonly List<RenderTexture> _targets = new();
        private RenderTexture _visibility;
        private RenderTexture _depth;
        private RenderTargetIdentifier[] _gBuffer;
        private int _width;
        private int _height;
        private bool _disposed;

        /// <summary>Creates the scene of the content and uploads it to the GPU.</summary>
        /// <param name="content">The instances to draw.</param>
        /// <param name="repeats">The recorded repeats of a stage in one run.</param>
        /// <param name="runs">The runs of a stage. The result is their median.</param>
        public VgBenchmarkSession(VgBenchmarkContent content, int repeats = DefaultRepeats, int runs = DefaultRuns)
        {
            Content = content ?? throw new ArgumentNullException(nameof(content));
            Repeats = Math.Max(1, repeats);
            Runs = Math.Max(1, runs);
            // No shadow reports: the benchmark instances must not change the shadow caches of the open scene.
            Scene = new VgScene { ChangeSink = null, MeshUploadBytesPerFrame = int.MaxValue };
            foreach (Matrix4x4 matrix in content.Matrices)
            {
                Scene.Add(new VgInstance
                {
                    Mesh = content.Mesh, LocalToWorld = matrix, Materials = content.Materials, RenderingLayerMask = 1u
                });
            }
            Scene.Flush();
            Renderer = new VgCameraRenderer(Scene);
        }

        /// <summary>The content of the session.</summary>
        public VgBenchmarkContent Content { get; }

        /// <summary>The scene that the session draws.</summary>
        public VgScene Scene { get; }

        /// <summary>The renderer of the session. A variant can change its settings.</summary>
        public VgCameraRenderer Renderer { get; }

        /// <summary>The recorded repeats of a stage in one run.</summary>
        public int Repeats { get; }

        /// <summary>The runs of a stage.</summary>
        public int Runs { get; }

        /// <summary>True when the platform can run the benchmark.</summary>
        public bool IsSupported => Renderer.IsSupported && SystemInfo.supportsAsyncGPUReadback;

        #region Measure
        /// <summary>Measures all stages of a case (see <see cref="VgBenchmarkStages"/>).</summary>
        public VgBenchmarkCaseResult Measure(VgBenchmarkCase benchmarkCase)
        {
            CheckSupported();
            return Synchronous(() => WithCamera(benchmarkCase, camera => MeasureStages(benchmarkCase, camera)));
        }

        /// <summary>Measures the main selection, the rasters and the whole path of a case (comparison rounds).</summary>
        /// <returns>The times in the order of <see cref="VgBenchmarkComparison.Stages"/>.</returns>
        public double[] MeasureSummary(VgBenchmarkCase benchmarkCase)
        {
            CheckSupported();
            return Synchronous(() => WithCamera(benchmarkCase, camera =>
            {
                Warm(camera);
                const VgStandaloneSteps Rasters = VgStandaloneSteps.ClearTargets | VgStandaloneSteps.RasterClear |
                    VgStandaloneSteps.HardwareBins | VgStandaloneSteps.SoftwareRaster | VgStandaloneSteps.Merge;
                double rasters = Time(camera, Rasters);
                double selection = Time(camera, VgStandaloneSteps.MainSelection);
                double whole = Time(camera, VgStandaloneSteps.All);
                return new[] { selection, rasters, whole };
            }));
        }

        /// <summary>
        /// Draws a case and a debug view of it into an image (bottom row first). The pixels without virtual geometry
        /// are black.
        /// </summary>
        public Color32[] Capture(VgBenchmarkCase benchmarkCase, VgDebugView debugView)
        {
            CheckSupported();
            return Synchronous(() => WithCamera(benchmarkCase, camera =>
            {
                Warm(camera);
                var color = new RenderTexture(new RenderTextureDescriptor(_width, _height, GraphicsFormat.R8G8B8A8_UNorm,
                    GraphicsFormat.None)) { name = "VG benchmark capture" };
                color.Create();
                try
                {
                    var cmd = new CommandBuffer { name = "VG benchmark capture" };
                    Renderer.RecordStandalone(cmd, camera, _width, _height, _visibility, _depth, VgStandaloneSteps.All);
                    cmd.SetRenderTarget(color);
                    cmd.ClearRenderTarget(false, true, Color.black);
                    Renderer.RecordDebugStandalone(cmd, camera, _visibility, _depth, color, debugView);
                    Graphics.ExecuteCommandBuffer(cmd);
                    cmd.Release();
                    AsyncGPUReadbackRequest request = AsyncGPUReadback.Request(color);
                    request.WaitForCompletion();
                    if (request.hasError) throw new InvalidOperationException("The capture readback failed.");

                    return request.GetData<Color32>().ToArray();
                }
                finally
                {
                    color.Release();
                    Object.DestroyImmediate(color);
                }
            }));
        }

        private VgBenchmarkCaseResult MeasureStages(VgBenchmarkCase benchmarkCase, Camera camera)
        {
            var result = new VgBenchmarkCaseResult
            {
                Name = benchmarkCase.Name, Width = _width, Height = _height, Occlusion = benchmarkCase.Occlusion,
                SoftwarePixels = benchmarkCase.SoftwarePixels
            };
            Warm(camera);
            // The rasters replay the lists of the last whole frame. Each raster stage is a difference of two prefixes.
            const VgStandaloneSteps Clears = VgStandaloneSteps.ClearTargets | VgStandaloneSteps.RasterClear;
            const VgStandaloneSteps Rasters = Clears | VgStandaloneSteps.HardwareBins |
                VgStandaloneSteps.SoftwareRaster | VgStandaloneSteps.Merge;
            double targetClear = Time(camera, VgStandaloneSteps.ClearTargets);
            double clears = Time(camera, Clears);
            double hardware = Time(camera, Clears | VgStandaloneSteps.HardwareBins) - clears;
            double software = Time(camera, Clears | VgStandaloneSteps.SoftwareRaster) - clears;
            double merge = Time(camera, Clears | VgStandaloneSteps.SoftwareRaster | VgStandaloneSteps.Merge) - clears -
                software;
            double rasters = Time(camera, Rasters);
            double hzb = Time(camera, Rasters | VgStandaloneSteps.Hzb) - rasters;
            double post = benchmarkCase.Occlusion ? Time(camera, Rasters | VgStandaloneSteps.Hzb |
                VgStandaloneSteps.PostSelection | VgStandaloneSteps.PostRasters) - rasters - hzb : 0.0;

            // The selection kernels as prefixes of the main selection.
            double selectionClear = Time(camera, VgStandaloneSteps.SelectionClear);
            double instanceCull = Time(camera, VgStandaloneSteps.SelectionClear | VgStandaloneSteps.InstanceCull);
            double prepare = Time(camera, VgStandaloneSteps.SelectionClear | VgStandaloneSteps.InstanceCull |
                VgStandaloneSteps.SelectPrepare);
            double select = Time(camera, VgStandaloneSteps.MainSelection & ~VgStandaloneSteps.SelectionFinish);
            double selection = Time(camera, VgStandaloneSteps.MainSelection);
            double whole = Time(camera, VgStandaloneSteps.All);
            double resolve = TimeResolve(camera);

            result.Add(VgBenchmarkStages.SelectionClear, selectionClear);
            result.Add(VgBenchmarkStages.InstanceCull, instanceCull - selectionClear);
            result.Add(VgBenchmarkStages.SelectPrepare, prepare - instanceCull);
            result.Add(VgBenchmarkStages.ClusterSelect, select - prepare);
            result.Add(VgBenchmarkStages.SelectionFinish, selection - select);
            result.Add(VgBenchmarkStages.MainSelection, selection);
            result.Add(VgBenchmarkStages.TargetClear, targetClear);
            result.Add(VgBenchmarkStages.RasterClear, clears - targetClear);
            result.Add(VgBenchmarkStages.HardwareBins, hardware);
            result.Add(VgBenchmarkStages.SoftwareRaster, software);
            result.Add(VgBenchmarkStages.Merge, merge);
            result.Add(VgBenchmarkStages.Rasters, rasters);
            result.Add(VgBenchmarkStages.Hzb, hzb);
            result.Add(VgBenchmarkStages.PostPass, post);
            result.Add(VgBenchmarkStages.WholePath, whole);
            result.Add(VgBenchmarkStages.Resolve, resolve);

            if (Renderer.TryGetStatistics(camera, out VgViewStatistics statistics))
            {
                result.VisibleInstances = statistics.VisibleInstances;
                result.Clusters = statistics.SelectedClusters;
                result.SoftwareClusters = statistics.SoftwareClusters;
                result.DeferredClusters = statistics.DeferredClusters;
                result.PostClusters = statistics.PostClusters;
                result.Triangles = statistics.SelectedTriangles;
                result.Overflow = statistics.Overflow;
            }
            return result;
        }

        // The resolve of all material bins after a whole frame (the classification is part of it with several bins).
        private double TimeResolve(Camera camera)
        {
            EnsureGBuffer();
            RunSteps(camera, VgStandaloneSteps.All, 1);
            return TimeRecord(cmd => Renderer.RecordResolveStandalone(cmd, camera, _width, _height, _visibility, _depth,
                _gBuffer));
        }

        // Whole frames fill the lists, the capacities and (with occlusion) the depth pyramid of the previous frame. The
        // lists grow from the statistics readback, and no editor frame runs during a measurement, so each frame waits for
        // its readback. The warm-up stops when a frame has no overflow, or after MaximumWarmFrames.
        private void Warm(Camera camera)
        {
            for (int frame = 0; frame < MaximumWarmFrames; frame++)
            {
                RunSteps(camera, VgStandaloneSteps.All, 1);
                AsyncGPUReadback.WaitAllRequests();
                if (frame < MinimumWarmFrames - 1) continue;
                if (Renderer.TryGetStatistics(camera, out VgViewStatistics statistics) && !statistics.Overflow) break;
            }
            RunSteps(camera, VgStandaloneSteps.All, 1);
            AsyncGPUReadback.WaitAllRequests();
        }

        private double Time(Camera camera, VgStandaloneSteps steps)
        {
            return TimeRecord(cmd => Renderer.RecordStandalone(cmd, camera, _width, _height, _visibility, _depth, steps));
        }

        private void RunSteps(Camera camera, VgStandaloneSteps steps, int count)
        {
            Run(cmd => Renderer.RecordStandalone(cmd, camera, _width, _height, _visibility, _depth, steps), count);
        }

        // The median of the runs, after three warm-up repeats.
        private double TimeRecord(Action<CommandBuffer> record)
        {
            Run(record, 3);
            var times = new double[Runs];
            for (int run = 0; run < Runs; run++)
            {
                times[run] = Run(record, Repeats) / Repeats;
            }
            Array.Sort(times);
            return times[Runs / 2];
        }

        private double Run(Action<CommandBuffer> record, int count)
        {
            var cmd = new CommandBuffer { name = "VG benchmark" };
            for (int repeat = 0; repeat < count; repeat++)
            {
                record(cmd);
            }
            cmd.SetBufferData(_fence, _fenceValue);
            Stopwatch watch = Stopwatch.StartNew();
            Graphics.ExecuteCommandBuffer(cmd);
            AsyncGPUReadback.Request(_fence).WaitForCompletion();
            double milliseconds = watch.Elapsed.TotalMilliseconds;
            cmd.Release();
            return milliseconds;
        }
        #endregion

        #region Setup
        // A fresh hidden camera for each case, so no case reads the depth history of another case.
        private T WithCamera<T>(VgBenchmarkCase benchmarkCase, Func<Camera, T> body)
        {
            EnsureTargets(benchmarkCase.Width, benchmarkCase.Height);
            Renderer.Occlusion = benchmarkCase.Occlusion;
            Renderer.SoftwarePixels = benchmarkCase.SoftwarePixels;
            Renderer.ErrorPixels = benchmarkCase.ErrorPixels;
            var host = new GameObject("VG benchmark camera") { hideFlags = HideFlags.HideAndDontSave };
            try
            {
                Camera camera = host.AddComponent<Camera>();
                camera.enabled = false;
                camera.fieldOfView = 60f;
                camera.nearClipPlane = 0.3f;
                camera.farClipPlane = 5000f;
                camera.aspect = (float)_width / _height;
                camera.transform.SetPositionAndRotation(benchmarkCase.Position,
                    Quaternion.LookRotation(benchmarkCase.Target - benchmarkCase.Position));
                return body(camera);
            }
            finally
            {
                Object.DestroyImmediate(host);
            }
        }

        // The benchmark compiles shaders synchronously, so that no draw uses a placeholder shader.
        private static T Synchronous<T>(Func<T> body)
        {
            bool asynchronous = ShaderUtil.allowAsyncCompilation;
            ShaderUtil.allowAsyncCompilation = false;
            try
            {
                return body();
            }
            finally
            {
                ShaderUtil.allowAsyncCompilation = asynchronous;
            }
        }

        private void EnsureTargets(int width, int height)
        {
            if (_disposed) throw new ObjectDisposedException(nameof(VgBenchmarkSession));
            if (_visibility != null && width == _width && height == _height) return;

            ReleaseTargets();
            _width = width;
            _height = height;
            _visibility = CreateTarget(GraphicsFormat.R32G32_UInt, GraphicsFormat.None, "VG benchmark visibility");
            _depth = CreateTarget(GraphicsFormat.None, GraphicsFormat.D32_SFloat, "VG benchmark depth");
        }

        private void EnsureGBuffer()
        {
            if (_gBuffer != null) return;

            _gBuffer = new RenderTargetIdentifier[GBufferFormats.Length];
            for (int index = 0; index < GBufferFormats.Length; index++)
            {
                _gBuffer[index] = CreateTarget(GBufferFormats[index], GraphicsFormat.None, "VG benchmark G-buffer " + index);
            }
        }

        private RenderTexture CreateTarget(GraphicsFormat color, GraphicsFormat depth, string name)
        {
            var texture = new RenderTexture(new RenderTextureDescriptor(_width, _height, color, depth)) { name = name };
            texture.Create();
            _targets.Add(texture);
            return texture;
        }

        private void ReleaseTargets()
        {
            foreach (RenderTexture texture in _targets)
            {
                texture.Release();
                Object.DestroyImmediate(texture);
            }
            _targets.Clear();
            _visibility = null;
            _depth = null;
            _gBuffer = null;
        }

        private void CheckSupported()
        {
            if (_disposed) throw new ObjectDisposedException(nameof(VgBenchmarkSession));
            if (!IsSupported)
            {
                throw new NotSupportedException("Virtual geometry or asynchronous GPU readback is not supported here.");
            }
        }
        #endregion

        /// <summary>Releases the scene, the renderer, the camera and the targets of the session.</summary>
        public void Dispose()
        {
            if (_disposed) return;

            _disposed = true;
            ReleaseTargets();
            Renderer.Dispose();
            Scene.Dispose();
            _fence.Release();
        }
    }

    /// <summary>
    /// Runs the virtual geometry benchmark: all stages of a list of cases, interleaved comparisons of two renderer
    /// variants, and image checks. Results include the GPU, the driver and the graphics API.
    /// </summary>
    public static class VgBenchmark
    {
        /// <summary>Measures each case with a new session of the content (default: the procedural content).</summary>
        public static VgBenchmarkResult Run(VgBenchmarkContent content = null, IReadOnlyList<VgBenchmarkCase> cases = null,
            int repeats = VgBenchmarkSession.DefaultRepeats, int runs = VgBenchmarkSession.DefaultRuns, string label = null)
        {
            content ??= VgBenchmarkContent.Procedural();
            cases ??= VgBenchmarkCase.Standard;
            using var session = new VgBenchmarkSession(content, repeats, runs);
            VgBenchmarkResult result = NewResult(session, label);
            foreach (VgBenchmarkCase benchmarkCase in cases)
            {
                result.Cases.Add(session.Measure(benchmarkCase));
            }
            result.RendererMegabytes = session.Renderer.GpuMemoryBytes / 1048576.0;
            return result;
        }

        /// <summary>
        /// Compares two variants of the renderer on one case in interleaved rounds (A B, then B A), so that a slow
        /// drift of the GPU clock affects both variants equally. Two equal variants show the noise of the method.
        /// </summary>
        public static VgBenchmarkComparison Compare(VgBenchmarkCase benchmarkCase, VgBenchmarkVariant variantA,
            VgBenchmarkVariant variantB, int rounds = 4, VgBenchmarkContent content = null,
            int repeats = VgBenchmarkSession.DefaultRepeats, int runs = VgBenchmarkSession.DefaultRuns)
        {
            content ??= VgBenchmarkContent.Procedural();
            int stages = VgBenchmarkComparison.Stages.Length;
            var comparison = new VgBenchmarkComparison
            {
                CaseName = benchmarkCase.Name, NameA = variantA.Name, NameB = variantB.Name,
                TimesA = new double[rounds, stages], TimesB = new double[rounds, stages]
            };
            using var session = new VgBenchmarkSession(content, repeats, runs);
            // An untimed round: the first measured round of a session is a little slower.
            variantA.Apply?.Invoke(session.Renderer);
            session.MeasureSummary(benchmarkCase);
            for (int round = 0; round < rounds; round++)
            {
                bool aFirst = round % 2 == 0;
                MeasureVariant(session, benchmarkCase, aFirst ? variantA : variantB, aFirst ? comparison.TimesA :
                    comparison.TimesB, round);
                MeasureVariant(session, benchmarkCase, aFirst ? variantB : variantA, aFirst ? comparison.TimesB :
                    comparison.TimesA, round);
            }
            return comparison;
        }

        /// <summary>Counts the pixels of two images that differ, and those that differ by more than 8 and 32 of 255.</summary>
        public static VgImageDifference CompareImages(Color32[] a, Color32[] b)
        {
            if (a == null || b == null || a.Length != b.Length) throw new ArgumentException("The images must have one size.");

            var difference = new VgImageDifference { Pixels = a.Length };
            for (int index = 0; index < a.Length; index++)
            {
                int largest = Math.Max(Math.Abs(a[index].r - b[index].r), Math.Max(Math.Abs(a[index].g - b[index].g),
                    Math.Abs(a[index].b - b[index].b)));
                if (largest > 0) difference.Different++;
                if (largest > 8) difference.Above8++;
                if (largest > 32) difference.Above32++;
            }
            return difference;
        }

        /// <summary>A text table of a result, with the change against a baseline when one is given.</summary>
        public static string Report(VgBenchmarkResult result, VgBenchmarkResult baseline = null)
        {
            var text = new System.Text.StringBuilder();
            text.AppendLine($"{result.Content}; {result.Gpu} ({result.DeviceVersion}), {result.GraphicsApi}, Unity {result.Unity}, " +
                $"package {result.Package}, {result.Date}; software raster {result.SoftwareRasterSupported}; median of " +
                $"{result.Runs} runs of {result.Repeats}; scene {result.SceneMegabytes:F1} MB, renderer " +
                $"{result.RendererMegabytes:F1} MB");
            if (baseline != null)
            {
                text.AppendLine($"baseline: {baseline.Label} {baseline.Date}, {baseline.Gpu}, {baseline.GraphicsApi}");
            }
            foreach (VgBenchmarkCaseResult entry in result.Cases)
            {
                text.AppendLine($"{entry.Name} ({entry.Width} x {entry.Height}, occlusion {entry.Occlusion}, software " +
                    $"{entry.SoftwarePixels} px): {entry.Clusters} clusters ({entry.SoftwareClusters} software, " +
                    $"{entry.DeferredClusters} deferred, {entry.PostClusters} post), {entry.Triangles} triangles" +
                    (entry.Overflow ? ", OVERFLOW" : string.Empty));
                VgBenchmarkCaseResult reference = baseline?.Get(entry.Name);
                foreach (VgBenchmarkStage stage in entry.Stages)
                {
                    text.Append($"  {stage.Name,-18} {stage.Milliseconds,8:F3} ms");
                    double old = reference?.Get(stage.Name) ?? double.NaN;
                    if (!double.IsNaN(old))
                    {
                        // A change of a stage below 0.01 ms is noise of the method: no percentage.
                        double change = old > 0.01 ? (stage.Milliseconds - old) / old * 100.0 : double.NaN;
                        text.Append($"   baseline {old,8:F3} ms" + (double.IsNaN(change) ? string.Empty : $" ({change,6:+0.0;-0.0} %)"));
                    }
                    text.AppendLine();
                }
            }
            return text.ToString();
        }

        /// <summary>A text table of a comparison: the mean of each stage and the change from A to B.</summary>
        public static string Report(VgBenchmarkComparison comparison)
        {
            var text = new System.Text.StringBuilder();
            int rounds = comparison.TimesA.GetLength(0);
            text.AppendLine($"{comparison.CaseName}: {comparison.NameA} against {comparison.NameB}, {rounds} interleaved rounds");
            for (int stage = 0; stage < VgBenchmarkComparison.Stages.Length; stage++)
            {
                text.Append($"  {VgBenchmarkComparison.Stages[stage],-16} A {comparison.Mean(false, stage):F4} ms, B " +
                    $"{comparison.Mean(true, stage):F4} ms ({comparison.ChangePercent(stage):+0.00;-0.00} %); rounds A");
                for (int round = 0; round < rounds; round++)
                {
                    text.Append($" {comparison.TimesA[round, stage]:F4}");
                }
                text.Append(", B");
                for (int round = 0; round < rounds; round++)
                {
                    text.Append($" {comparison.TimesB[round, stage]:F4}");
                }
                text.AppendLine();
            }
            return text.ToString();
        }

        private static void MeasureVariant(VgBenchmarkSession session, VgBenchmarkCase benchmarkCase,
            VgBenchmarkVariant variant, double[,] times, int round)
        {
            variant.Apply?.Invoke(session.Renderer);
            double[] summary = session.MeasureSummary(benchmarkCase);
            for (int stage = 0; stage < summary.Length; stage++)
            {
                times[round, stage] = summary[stage];
            }
        }

        private static VgBenchmarkResult NewResult(VgBenchmarkSession session, string label)
        {
            UnityEditor.PackageManager.PackageInfo package =
                UnityEditor.PackageManager.PackageInfo.FindForAssembly(typeof(VgScene).Assembly);
            return new VgBenchmarkResult
            {
                Content = session.Content.Name,
                Label = label ?? string.Empty,
                Date = DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss"),
                Gpu = SystemInfo.graphicsDeviceName,
                GpuVendor = SystemInfo.graphicsDeviceVendor,
                DeviceVersion = SystemInfo.graphicsDeviceVersion,
                GraphicsApi = SystemInfo.graphicsDeviceType.ToString(),
                OperatingSystem = SystemInfo.operatingSystem,
                Unity = Application.unityVersion,
                Package = package != null ? package.version : "unknown",
                SoftwareRasterSupported = session.Renderer.UsesSoftwareRaster,
                Repeats = session.Repeats,
                Runs = session.Runs,
                SceneMegabytes = session.Scene.MeshPoolWords * 4.0 / 1048576.0
            };
        }
    }
}
