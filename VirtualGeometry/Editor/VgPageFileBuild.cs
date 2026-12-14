using System.Collections.Generic;
using System.IO;
using UnityEditor;
using UnityEditor.Build;
using UnityEditor.Build.Reporting;
using UnityEngine;
using UnityEngine.SceneManagement;

namespace LoogaSoft.VirtualGeometry.Editor
{
    /// <summary>
    /// Splits the meshes of a player scene table that can stream (<see cref="VgPagedPayload"/>): the table keeps the
    /// resident data, and the streaming pages go into the page file of the scene (<see cref="VgPageFile"/>), as the
    /// Unreal Nanite streaming bulk data. The file goes to the streaming assets of the player after the build.
    /// </summary>
    /// <remarks>
    /// The page file of a scene is in the Library folder, named by the scene GUID, so a scene that the build does not
    /// process again keeps a file that matches its table. Only Windows and Linux players get page files. Other targets
    /// keep the full data in the table.
    /// </remarks>
    public sealed class VgPageFileBuild : BuildPlayerProcessor, IPostprocessBuildWithReport
    {
        private const string LibraryFolder = "Library/LoogaVirtualGeometry/Player";

        // The scenes of the running player build (PrepareForBuild).
        private static readonly List<string> BuildScenes = new();

        public override int callbackOrder => 0;

        /// <summary>True when the player of a target reads page files.</summary>
        public static bool Supports(BuildTarget target)
        {
            return target == BuildTarget.StandaloneWindows64 || target == BuildTarget.StandaloneWindows ||
                target == BuildTarget.StandaloneLinux64;
        }

        /// <summary>The page file name of a scene.</summary>
        public static string FileName(string scenePath)
        {
            return AssetDatabase.AssetPathToGUID(scenePath) + VgPageFile.Extension;
        }

        /// <summary>
        /// Pages the meshes of the table content of a scene that can stream: their entries get the paged data, and their
        /// streaming pages go into the page file of the scene. Returns the bytes of the page file (0: no file).
        /// </summary>
        public static long Page(VgMeshTableContent content, Scene scene)
        {
            string file = FileName(scene.path);
            string path = Path.Combine(LibraryFolder, file);
            VgPageFile.Writer writer = null;
            long bytes = 0;
            try
            {
                for (int index = 0; index < content.Entries.Count; index++)
                {
                    VgMeshData data = content.Data[index];
                    VgPageLayout layout = VgPageLayout.Build(data);
                    if (!VgPageStreamer.CanStream(data, layout)) continue;

                    writer ??= new VgPageFile.Writer(path);
                    VgMeshData paged = VgPagedPayload.Split(data, layout, VgPageStreamer.ResidentPages(layout), file,
                        writer.Position, writer.Append);
                    paged.Paged.Winds = Winds(data, content.Materials[index]);
                    byte[] entryBytes = VgMeshSerializer.Write(paged);
                    content.Bytes += entryBytes.Length - content.Entries[index].Bytes.Length;
                    content.Entries[index] = new VgMeshTable.Entry { Mesh = content.Entries[index].Mesh, Bytes = entryBytes };
                    content.PagedMeshes++;
                }
                bytes = writer?.Position ?? 0;
            }
            finally
            {
                writer?.Dispose();
            }
            // A scene without paged meshes has no file: a stale file of an older build must not reach the player.
            if (writer == null && File.Exists(path)) File.Delete(path);
            content.PageFileBytes = bytes;
            return bytes;
        }

        /// <summary>
        /// Checks the Library page file of the open scene against the data of its meshes, in the build order: each
        /// streaming page in the file equals the page of the data, and the file ends after the last page. Logs and
        /// returns a report (the meshes and pages that differ).
        /// </summary>
        [MenuItem("LoogaSoft/Graphics Pro/Virtual Geometry/Verify Player Page File")]
        public static string VerifyOpenScene()
        {
            Scene scene = SceneManager.GetActiveScene();
            string path = Path.Combine(LibraryFolder, FileName(scene.path));
            var report = new System.Text.StringBuilder();
            if (!VgPageFile.TryCheckHeader(path, out string reason))
            {
                report.Append(reason);
                Debug.LogWarning("Looga Virtual Geometry page file check: " + report);
                return report.ToString();
            }
            VgMeshTableContent content = VgMeshTableBuild.Collect(scene);
            using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read);
            long offset = VgPageFile.HeaderBytes;
            var words = new uint[VgPageLayout.PageWords];
            int meshes = 0;
            int pages = 0;
            int differing = 0;
            for (int index = 0; index < content.Entries.Count; index++)
            {
                VgMeshData data = content.Data[index];
                VgPageLayout layout = VgPageLayout.Build(data);
                if (!VgPageStreamer.CanStream(data, layout)) continue;

                meshes++;
                bool[] resident = VgPageStreamer.ResidentPages(layout);
                for (int page = 0; page < layout.Pages.Length; page++)
                {
                    if (resident[page]) continue;

                    int count = layout.Pages[page].Words;
                    uint[] expected = layout.WritePage(data, page);
                    VgPageFile.ReadPage(stream, offset, words, count);
                    int first = -1;
                    for (int word = 0; word < count && first < 0; word++)
                    {
                        if (words[word] != expected[word]) first = word;
                    }
                    if (first >= 0 && ++differing <= 20)
                    {
                        report.AppendLine($"{content.Entries[index].Mesh.name} page {page}: word {first} differs");
                    }
                    offset += count * 4L;
                    pages++;
                }
            }
            report.Insert(0, $"{meshes} meshes, {pages} pages, {differing} differ, file end {offset} of {stream.Length}.\n");
            Debug.Log("Looga Virtual Geometry page file check: " + report);
            return report.ToString();
        }

        // The wind data of the full data with the wind material of the renderer variant (VgWind reads it from the payload,
        // which the player does not hold for a paged mesh).
        private static VgPagedWind[] Winds(VgMeshData data, Material[] materials)
        {
            Material material = VgWind.FindWindMaterial(materials);
            if (material == null) return System.Array.Empty<VgPagedWind>();

            string issue = VgWind.ComputeSource(data, material, out bool[] used, out Vector4 reach);
            if (issue != null)
            {
                Debug.LogWarning($"Looga Virtual Geometry: '{material.name}' stores no wind data for a paged mesh: {issue}");
                return System.Array.Empty<VgPagedWind>();
            }
            return new[] { VgPagedWind.Create(VgWind.SourceKey(material), used, reach) };
        }

        public override void PrepareForBuild(BuildPlayerContext buildPlayerContext)
        {
            BuildScenes.Clear();
            BuildScenes.AddRange(buildPlayerContext.BuildPlayerOptions.scenes ?? new string[0]);
        }

        public void OnPostprocessBuild(BuildReport report)
        {
            if (!Supports(report.summary.platform)) return;

            string output = report.summary.outputPath;
            string dataFolder = Path.Combine(Path.GetDirectoryName(output) ?? ".",
                Path.GetFileNameWithoutExtension(output) + "_Data");
            string target = Path.Combine(dataFolder, "StreamingAssets", VgPageFile.Folder);
            int copied = 0;
            foreach (string scene in BuildScenes)
            {
                string source = Path.Combine(LibraryFolder, FileName(scene));
                if (!File.Exists(source)) continue;

                Directory.CreateDirectory(target);
                File.Copy(source, Path.Combine(target, Path.GetFileName(source)), true);
                copied++;
            }
            if (copied > 0) Debug.Log($"Looga Virtual Geometry: {copied} page files in '{target}'.");
            BuildScenes.Clear();
        }
    }
}
