using System;
using System.Collections.Generic;
using UnityEngine;

namespace LoogaSoft.VirtualGeometry.Editor
{
    /// <summary>One camera view of a virtual geometry benchmark.</summary>
    [Serializable]
    public sealed class VgBenchmarkCase
    {
        /// <summary>The name in the results.</summary>
        public string Name;
        /// <summary>The camera position.</summary>
        public Vector3 Position;
        /// <summary>The point that the camera looks at.</summary>
        public Vector3 Target;
        /// <summary>The view width in pixels.</summary>
        public int Width = 2560;
        /// <summary>The view height in pixels.</summary>
        public int Height = 1440;

        /// <summary>Two-pass occlusion (Hi-Z). The standard raster cases use no occlusion, so that the cut is fixed.</summary>
        public bool Occlusion;

        /// <summary>The software raster limit in pixels (<see cref="VgCameraRenderer.SoftwarePixels"/>). 0 = hardware only.</summary>
        public float SoftwarePixels = 64f;

        /// <summary>The largest projected cluster error in pixels (<see cref="VgCameraRenderer.ErrorPixels"/>).</summary>
        public float ErrorPixels = 1f;

        /// <summary>An empty case (for serialization).</summary>
        public VgBenchmarkCase()
        {
        }

        /// <summary>A case with a camera pose, the occlusion and the software raster limit.</summary>
        public VgBenchmarkCase(string name, Vector3 position, Vector3 target, bool occlusion = false,
            float softwarePixels = 64f)
        {
            Name = name;
            Position = position;
            Target = target;
            Occlusion = occlusion;
            SoftwarePixels = softwarePixels;
        }

        /// <summary>
        /// The standard cases over the standard content grid (2560 x 1440): the down, low and close views of stage B
        /// step 4, the down view with occlusion, and the down view with the hardware raster only.
        /// </summary>
        public static VgBenchmarkCase[] Standard => new[]
        {
            new VgBenchmarkCase("down", new Vector3(-25f, 28f, -25f), new Vector3(700f, -40f, 700f)),
            new VgBenchmarkCase("low", new Vector3(-10f, 4f, -10f), new Vector3(700f, 2f, 700f)),
            new VgBenchmarkCase("close", new Vector3(-6f, 9f, -6f), new Vector3(24f, 2f, 24f)),
            new VgBenchmarkCase("down occlusion", new Vector3(-25f, 28f, -25f), new Vector3(700f, -40f, 700f), true),
            new VgBenchmarkCase("down hardware only", new Vector3(-25f, 28f, -25f), new Vector3(700f, -40f, 700f),
                false, 0f)
        };
    }

    /// <summary>The GPU time of one benchmark stage.</summary>
    [Serializable]
    public sealed class VgBenchmarkStage
    {
        /// <summary>The name in the results.</summary>
        public string Name;
        /// <summary>The median GPU time of the stage in milliseconds.</summary>
        public double Milliseconds;
    }

    /// <summary>The stage times and the cut statistics of one benchmark case.</summary>
    [Serializable]
    public sealed class VgBenchmarkCaseResult
    {
        /// <summary>The name in the results.</summary>
        public string Name;
        /// <summary>The view width in pixels.</summary>
        public int Width;
        /// <summary>The view height in pixels.</summary>
        public int Height;
        /// <summary>True when the case used two-pass occlusion.</summary>
        public bool Occlusion;
        /// <summary>The software raster limit of the case in pixels.</summary>
        public float SoftwarePixels;
        /// <summary>The instances that passed the instance cull.</summary>
        public int VisibleInstances;
        /// <summary>The selected clusters.</summary>
        public int Clusters;
        /// <summary>The clusters of the software raster lists.</summary>
        public int SoftwareClusters;
        /// <summary>The clusters that the main pass deferred to the post pass.</summary>
        public int DeferredClusters;
        /// <summary>The deferred clusters that the post pass drew.</summary>
        public int PostClusters;
        /// <summary>The triangles of the selected clusters.</summary>
        public long Triangles;
        /// <summary>True when a cluster list was full (the case did not draw all clusters).</summary>
        public bool Overflow;
        /// <summary>The GPU time of each stage.</summary>
        public List<VgBenchmarkStage> Stages = new();

        /// <summary>The time of a stage in milliseconds, or NaN when the case has no such stage.</summary>
        public double Get(string stage)
        {
            foreach (VgBenchmarkStage entry in Stages)
            {
                if (entry.Name == stage) return entry.Milliseconds;
            }
            return double.NaN;
        }

        internal void Add(string stage, double milliseconds)
        {
            Stages.Add(new VgBenchmarkStage { Name = stage, Milliseconds = milliseconds });
        }
    }

    /// <summary>The result of one benchmark run with the machine data. JSON through <see cref="JsonUtility"/>.</summary>
    [Serializable]
    public sealed class VgBenchmarkResult
    {
        /// <summary>The content name.</summary>
        public string Content;
        /// <summary>The label of the run.</summary>
        public string Label;
        /// <summary>The date and time of the run.</summary>
        public string Date;
        /// <summary>The GPU name.</summary>
        public string Gpu;
        /// <summary>The GPU vendor.</summary>
        public string GpuVendor;
        /// <summary>The graphics device and driver version.</summary>
        public string DeviceVersion;
        /// <summary>The graphics API.</summary>
        public string GraphicsApi;
        /// <summary>The operating system.</summary>
        public string OperatingSystem;
        /// <summary>The Unity version.</summary>
        public string Unity;
        /// <summary>The package version.</summary>
        public string Package;
        /// <summary>True when the software raster ran.</summary>
        public bool SoftwareRasterSupported;
        /// <summary>The recordings of each stage in one timing.</summary>
        public int Repeats;
        /// <summary>The timings of each stage (the result is their median).</summary>
        public int Runs;
        /// <summary>The GPU memory of the scene in megabytes.</summary>
        public double SceneMegabytes;
        /// <summary>The GPU memory of the renderer in megabytes.</summary>
        public double RendererMegabytes;
        /// <summary>The result of each case.</summary>
        public List<VgBenchmarkCaseResult> Cases = new();

        /// <summary>The result of a case, or null.</summary>
        public VgBenchmarkCaseResult Get(string caseName)
        {
            foreach (VgBenchmarkCaseResult entry in Cases)
            {
                if (entry.Name == caseName) return entry;
            }
            return null;
        }
    }

    /// <summary>The stage names of the benchmark results.</summary>
    public static class VgBenchmarkStages
    {
        /// <summary>The clear of the selection buffers.</summary>
        public const string SelectionClear = "selection clear";
        /// <summary>The instance cull.</summary>
        public const string InstanceCull = "instance cull";
        /// <summary>The dispatch preparation of the cluster selection.</summary>
        public const string SelectPrepare = "select prepare";
        /// <summary>The cluster selection.</summary>
        public const string ClusterSelect = "cluster select";
        /// <summary>The end of the selection (list counts).</summary>
        public const string SelectionFinish = "selection finish";
        /// <summary>The whole main selection.</summary>
        public const string MainSelection = "main selection";
        /// <summary>The clear of the visibility targets.</summary>
        public const string TargetClear = "target clear";
        /// <summary>The clear of the software raster target.</summary>
        public const string RasterClear = "raster clear";
        /// <summary>The hardware raster of the size bins.</summary>
        public const string HardwareBins = "hardware bins";
        /// <summary>The software raster.</summary>
        public const string SoftwareRaster = "software raster";
        /// <summary>The merge of the software raster into the visibility target.</summary>
        public const string Merge = "merge";
        /// <summary>All rasters with their clears.</summary>
        public const string Rasters = "rasters";
        /// <summary>The Hi-Z pyramid.</summary>
        public const string Hzb = "hi-z";
        /// <summary>The post pass (deferred clusters).</summary>
        public const string PostPass = "post pass";
        /// <summary>The whole visibility path.</summary>
        public const string WholePath = "whole path";
        /// <summary>The material resolve.</summary>
        public const string Resolve = "resolve";
    }

    /// <summary>A named setup of the renderer for an interleaved comparison.</summary>
    public sealed class VgBenchmarkVariant
    {
        /// <summary>A variant with a name and the renderer settings that it applies.</summary>
        public VgBenchmarkVariant(string name, Action<VgCameraRenderer> apply)
        {
            Name = name;
            Apply = apply;
        }

        /// <summary>The variant name in the report.</summary>
        public string Name { get; }

        /// <summary>Sets the renderer state of the variant before each of its rounds. Null = no change.</summary>
        public Action<VgCameraRenderer> Apply { get; }
    }

    /// <summary>The result of an interleaved comparison of two variants.</summary>
    public sealed class VgBenchmarkComparison
    {
        /// <summary>The stages that each round measures.</summary>
        public static readonly string[] Stages =
        {
            VgBenchmarkStages.MainSelection, VgBenchmarkStages.Rasters, VgBenchmarkStages.WholePath
        };

        /// <summary>The case of the comparison.</summary>
        public string CaseName;
        /// <summary>The name of variant A.</summary>
        public string NameA;
        /// <summary>The name of variant B.</summary>
        public string NameB;

        /// <summary>The times of each round, indexed [round, stage] (see <see cref="Stages"/>).</summary>
        public double[,] TimesA;

        /// <summary>The times of each round, indexed [round, stage] (see <see cref="Stages"/>).</summary>
        public double[,] TimesB;

        /// <summary>The mean time of a stage over all rounds.</summary>
        public double Mean(bool variantB, int stage)
        {
            double[,] times = variantB ? TimesB : TimesA;
            double sum = 0.0;
            int rounds = times.GetLength(0);
            for (int round = 0; round < rounds; round++)
            {
                sum += times[round, stage];
            }
            return rounds > 0 ? sum / rounds : double.NaN;
        }

        /// <summary>The change from A to B of a stage, in percent of A.</summary>
        public double ChangePercent(int stage)
        {
            double a = Mean(false, stage);
            return a > 0.0 ? (Mean(true, stage) - a) / a * 100.0 : double.NaN;
        }
    }

    /// <summary>The pixel differences of two images of the same size.</summary>
    public struct VgImageDifference
    {
        /// <summary>The pixels of the images.</summary>
        public int Pixels;
        /// <summary>The pixels with any difference.</summary>
        public int Different;
        /// <summary>The pixels whose largest channel difference is above 8/255.</summary>
        public int Above8;
        /// <summary>The pixels whose largest channel difference is above 32/255.</summary>
        public int Above32;

        /// <summary>The share of the pixels above 8/255, in percent.</summary>
        public double Above8Percent => Pixels > 0 ? Above8 * 100.0 / Pixels : 0.0;
        /// <summary>The share of the pixels above 32/255, in percent.</summary>
        public double Above32Percent => Pixels > 0 ? Above32 * 100.0 / Pixels : 0.0;

        public override string ToString()
        {
            return $"{Different} pixels differ, {Above8Percent:F4} % above 8/255, {Above32Percent:F4} % above 32/255";
        }
    }
}
