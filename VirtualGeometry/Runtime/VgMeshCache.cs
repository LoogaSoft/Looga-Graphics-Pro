#if UNITY_EDITOR
using System;
using System.Collections.Generic;
using System.IO;
using UnityEditor;
using UnityEngine;

namespace LoogaSoft.VirtualGeometry
{
    // The editor storage of VgMeshes: the virtual geometry of each mesh is built the first time a caller asks for it and
    // is kept by a content key in the Library folder, so the next editor session reads it. The key of a saved asset is
    // its asset dependency hash (source file, import settings, importer version) and the mesh id. The key of another
    // mesh is the hash of its data. Both keys also hold the build settings and the builder version.
    internal static class VgMeshCache
    {
        internal const string Folder = "Library/LoogaVirtualGeometry/Meshes";
        private const string Extension = ".vg";

        private struct Entry
        {
            public Hash128 Key;
            public VgMeshData Data;
        }

        // One entry for each mesh and settings variant (masked or not): a changed source replaces the entry.
        private static readonly Dictionary<(Mesh, bool, Vector2), Entry> Loaded = new();

        /// <summary>The number of builds in this script domain (for tests and reports).</summary>
        internal static int BuildCount { get; private set; }

        /// <summary>The build time in this script domain, in seconds.</summary>
        internal static double BuildSeconds { get; private set; }

        /// <summary>Returns the virtual geometry of a mesh: from memory, from the Library file, or a new build.</summary>
        internal static bool TryGet(Mesh mesh, out VgMeshData data, out string reason)
        {
            return TryGet(mesh, false, out data, out reason);
        }

        /// <summary>
        /// Returns the virtual geometry of a mesh with the settings for masked materials or not
        /// (<see cref="VgMeshRule.GetBuildSettings"/>).
        /// </summary>
        internal static bool TryGet(Mesh mesh, bool masked, out VgMeshData data, out string reason)
        {
            return TryGet(mesh, masked, Vector2.zero, out data, out reason);
        }

        /// <summary>
        /// As <see cref="TryGet(Mesh, bool, out VgMeshData, out string)"/>, with the wind skeleton grid of the materials
        /// (zero: no wind skeleton; <see cref="VgMeshRule.GetBuildSettings(bool, Vector2)"/>).
        /// </summary>
        internal static bool TryGet(Mesh mesh, bool masked, Vector2 windSkeletonGrid, out VgMeshData data,
            out string reason)
        {
            data = null;
            reason = VgMeshRule.Check(mesh);
            if (reason != null) return false;

            VgMeshSettings settings = windSkeletonGrid == Vector2.zero ? VgMeshRule.GetBuildSettings(masked) :
                VgMeshRule.GetBuildSettings(masked, windSkeletonGrid);
            VgMeshSource source = null;
            Hash128 key = Key(mesh, settings, ref source);
            if (Loaded.TryGetValue((mesh, masked, windSkeletonGrid), out Entry entry) && entry.Key == key)
            {
                data = entry.Data;
                return true;
            }

            data = ReadFile(key);
            if (data == null)
            {
                if (!ClusterDagBuilder.IsSupported)
                {
                    reason = ClusterDagBuilder.UnsupportedMessage;
                    return false;
                }
                double start = EditorApplication.timeSinceStartup;
                try
                {
                    source ??= VgMeshSource.FromMesh(mesh);
                    data = VgMeshBuilder.Build(source, settings);
                }
                catch (Exception exception) when (exception is ArgumentException || exception is InvalidOperationException)
                {
                    reason = $"The virtual geometry build of '{mesh.name}' failed: {exception.Message}";
                    return false;
                }
                BuildCount++;
                BuildSeconds += EditorApplication.timeSinceStartup - start;
                WriteFile(key, data);
            }
            Loaded[(mesh, masked, windSkeletonGrid)] = new Entry { Key = key, Data = data };
            return true;
        }

        /// <summary>The content key of a mesh. Reads the mesh data only for a mesh that is not a saved asset.</summary>
        internal static Hash128 Key(Mesh mesh, ref VgMeshSource source)
        {
            return Key(mesh, VgMeshRule.BuildSettings, ref source);
        }

        internal static Hash128 Key(Mesh mesh, VgMeshSettings settings, ref VgMeshSource source)
        {
            // An unsaved change is not in the dependency hash, so a dirty asset uses the hash of its data.
            if (!EditorUtility.IsDirty(mesh) &&
                AssetDatabase.TryGetGUIDAndLocalFileIdentifier(mesh, out string guid, out long localId))
            {
                Hash128 dependencies = AssetDatabase.GetAssetDependencyHash(AssetDatabase.GUIDToAssetPath(guid));
                if (dependencies.isValid)
                {
                    var hash = new Hash128();
                    hash.Append("asset");
                    hash.Append(VgMeshData.FormatVersion);
                    hash.Append(VgMeshBuilder.BuildVersion);
                    VgMeshBuilder.AppendSettings(ref hash, settings);
                    hash.Append(guid);
                    hash.Append(ref localId);
                    hash.Append(dependencies.ToString());
                    return hash;
                }
            }
            source ??= VgMeshSource.FromMesh(mesh);
            return VgMeshBuilder.ComputeSourceHash(source, settings);
        }

        /// <summary>The Library file of a key.</summary>
        internal static string PathOf(Hash128 key)
        {
            string name = key.ToString();
            return $"{Folder}/{name.Substring(0, 2)}/{name}{Extension}";
        }

        /// <summary>Forgets the loaded data, as a script reload does. The Library files stay.</summary>
        internal static void ClearMemory()
        {
            Loaded.Clear();
        }

        /// <summary>Deletes the loaded data and all Library files.</summary>
        internal static void Clear()
        {
            Loaded.Clear();
            if (Directory.Exists(Folder)) Directory.Delete(Folder, true);
        }

        /// <summary>The number and the total size of the Library files.</summary>
        internal static (int Files, long Bytes) Measure()
        {
            if (!Directory.Exists(Folder)) return (0, 0);

            int files = 0;
            long bytes = 0;
            foreach (string path in Directory.EnumerateFiles(Folder, "*" + Extension, SearchOption.AllDirectories))
            {
                files++;
                bytes += new FileInfo(path).Length;
            }
            return (files, bytes);
        }

        #region Files
        private static VgMeshData ReadFile(Hash128 key)
        {
            string path = PathOf(key);
            if (!File.Exists(path)) return null;

            try
            {
                return VgMeshSerializer.Read(File.ReadAllBytes(path));
            }
            catch (Exception exception) when (exception is IOException || exception is InvalidDataException)
            {
                // A damaged or old file builds again.
                return null;
            }
        }

        // Writes a temporary file first, so a stopped editor never leaves a partial file under the key.
        private static void WriteFile(Hash128 key, VgMeshData data)
        {
            string path = PathOf(key);
            string temporary = path + ".tmp";
            try
            {
                Directory.CreateDirectory(Path.GetDirectoryName(path));
                File.WriteAllBytes(temporary, VgMeshSerializer.Write(data));
                if (File.Exists(path)) File.Delete(path);
                File.Move(temporary, path);
            }
            catch (IOException exception)
            {
                Debug.LogWarning($"Looga Virtual Geometry: the cache file {path} cannot be written. The data builds " +
                    $"again in the next session. {exception.Message}");
            }
        }
        #endregion
    }
}
#endif
