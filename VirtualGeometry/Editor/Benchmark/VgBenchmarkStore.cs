using System;
using System.IO;
using UnityEngine;
using UnityEngine.Experimental.Rendering;

namespace LoogaSoft.VirtualGeometry.Editor
{
    /// <summary>
    /// Saves and loads benchmark results and reference images. The default folder is in UserSettings, because results
    /// belong to one machine. A baseline file has the name of the graphics API, so each API keeps its own baseline.
    /// </summary>
    public static class VgBenchmarkStore
    {
        /// <summary>The default folder, relative to the project folder.</summary>
        public const string DefaultFolder = "UserSettings/LoogaVirtualGeometry/Benchmarks";

        /// <summary>Saves a result as a dated JSON file and returns the path.</summary>
        public static string Save(VgBenchmarkResult result, string folder = DefaultFolder)
        {
            Directory.CreateDirectory(folder);
            string label = string.IsNullOrEmpty(result.Label) ? string.Empty : "-" + SafeName(result.Label);
            string path = Path.Combine(folder, $"{DateTime.Now:yyyyMMdd-HHmmss}{label}.json");
            File.WriteAllText(path, JsonUtility.ToJson(result, true));
            return path;
        }

        /// <summary>Saves a result as the baseline of its graphics API and returns the path.</summary>
        public static string SaveBaseline(VgBenchmarkResult result, string folder = DefaultFolder)
        {
            Directory.CreateDirectory(folder);
            string path = BaselinePath(result.GraphicsApi, folder);
            File.WriteAllText(path, JsonUtility.ToJson(result, true));
            return path;
        }

        /// <summary>Loads the baseline of a graphics API (default: the current API), or null.</summary>
        public static VgBenchmarkResult LoadBaseline(string graphicsApi = null, string folder = DefaultFolder)
        {
            string path = BaselinePath(graphicsApi ?? SystemInfo.graphicsDeviceType.ToString(), folder);
            return File.Exists(path) ? Load(path) : null;
        }

        /// <summary>Loads a result file.</summary>
        public static VgBenchmarkResult Load(string path)
        {
            return JsonUtility.FromJson<VgBenchmarkResult>(File.ReadAllText(path));
        }

        /// <summary>The path of a reference image of a case and debug view for a graphics API.</summary>
        public static string ImagePath(string caseName, VgDebugView debugView, string graphicsApi = null,
            string folder = DefaultFolder)
        {
            string api = graphicsApi ?? SystemInfo.graphicsDeviceType.ToString();
            return Path.Combine(folder, "Images", $"{api}-{SafeName(caseName)}-{debugView}.png");
        }

        /// <summary>Writes an image (bottom row first) as PNG.</summary>
        public static void WritePng(string path, Color32[] pixels, int width, int height)
        {
            string directory = Path.GetDirectoryName(path);
            if (!string.IsNullOrEmpty(directory))
            {
                Directory.CreateDirectory(directory);
            }
            byte[] png = ImageConversion.EncodeArrayToPNG(pixels, GraphicsFormat.R8G8B8A8_UNorm, (uint)width,
                (uint)height);
            File.WriteAllBytes(path, png);
        }

        /// <summary>Reads a PNG image (bottom row first), or null when the file does not exist.</summary>
        public static Color32[] ReadPng(string path, out int width, out int height)
        {
            width = 0;
            height = 0;
            if (!File.Exists(path)) return null;

            var texture = new Texture2D(2, 2, TextureFormat.RGBA32, false);
            try
            {
                if (!texture.LoadImage(File.ReadAllBytes(path))) return null;

                width = texture.width;
                height = texture.height;
                return texture.GetPixels32();
            }
            finally
            {
                UnityEngine.Object.DestroyImmediate(texture);
            }
        }

        private static string BaselinePath(string graphicsApi, string folder)
        {
            return Path.Combine(folder, $"baseline-{SafeName(graphicsApi)}.json");
        }

        private static string SafeName(string name)
        {
            foreach (char invalid in Path.GetInvalidFileNameChars())
            {
                name = name.Replace(invalid, '_');
            }
            return name.Replace(' ', '_');
        }
    }
}
