using System;
using System.Collections.Generic;
using System.Linq;
using UnityEditor;
using UnityEditor.Build;
using UnityEditor.Build.Reporting;
using UnityEngine;
using UnityEngine.SceneManagement;

namespace LoogaSoft.VirtualGeometry.Editor
{
    /// <summary>The meshes of a <see cref="VgMeshTable"/> and the numbers of the collection.</summary>
    public sealed class VgMeshTableContent
    {
        /// <summary>The meshes with their data, in the order of the first use.</summary>
        public readonly List<VgMeshTable.Entry> Entries = new();

        /// <summary>The full data of each entry, in the order of <see cref="Entries"/>.</summary>
        public readonly List<VgMeshData> Data = new();

        /// <summary>The materials of the renderer variant of each entry, in the order of <see cref="Entries"/>.</summary>
        public readonly List<Material[]> Materials = new();

        /// <summary>The meshes without data and the reasons (rule, build failure).</summary>
        public readonly List<string> Skipped = new();

        /// <summary>The triangles of the meshes with data.</summary>
        public long Triangles;

        /// <summary>The size of the data.</summary>
        public long Bytes;

        /// <summary>The meshes whose streaming pages are in the page file (<see cref="VgPageFileBuild"/>).</summary>
        public int PagedMeshes;

        /// <summary>The bytes of the page file of the scene.</summary>
        public long PageFileBytes;

        /// <summary>The meshes that were built (not in the cache).</summary>
        public int Built;

        /// <summary>The build time, in seconds.</summary>
        public double BuildSeconds;

        /// <summary>The collection time with the builds, in seconds.</summary>
        public double Seconds;
    }

    /// <summary>
    /// Puts the virtual geometry of each built scene into a <see cref="VgMeshTable"/> in that scene, so the player finds
    /// it through <see cref="VgMeshes"/>. Only LOD0 meshes whose renderers use virtual geometry materials get data.
    /// </summary>
    /// <remarks>
    /// The scene and the prefabs in its dependencies give the meshes. The build changes only the built copy of the
    /// scene. Prefabs that a player loads outside the build scenes find no data and draw their meshes.
    /// </remarks>
    public sealed class VgMeshTableBuild : IProcessSceneWithReport
    {
        private const string TableName = "Looga Virtual Geometry Meshes";
        private const string PrepareMenu = "LoogaSoft/Graphics Pro/Virtual Geometry/Prepare Player Meshes";

        public int callbackOrder => 0;

        public void OnProcessScene(Scene scene, BuildReport report)
        {
            // Play mode also processes scenes. The editor finds the data through the cache.
            if (!BuildPipeline.isBuildingPlayer) return;

            VgMeshTableContent content = Collect(scene);
            // Without its data a player draws a plant the slow way, and nothing shows that the build is not complete.
            string[] notReady = content.Skipped.Where(reason => reason.StartsWith(VgMeshCache.LeafTexturesNotReady)).ToArray();
            if (notReady.Length > 0)
            {
                throw new BuildFailedException($"[Virtual Geometry] {notReady.Length} meshes have no virtual geometry yet. " +
                    "Wait in the editor until the background builds end, then build again.\n" + string.Join("\n", notReady));
            }
            string[] unused = content.Skipped.Where(reason => reason.StartsWith(VgMeshCache.LeavesNotStored)).ToArray();
            if (unused.Length > 0)
            {
                Debug.LogWarning($"[Virtual Geometry] {unused.Length} plant meshes ship without virtual geometry. The scene " +
                    $"references them, but the editor did not draw them. If a script places them, run {PrepareMenu}.\n" +
                    string.Join("\n", unused));
            }
            if (content.Entries.Count == 0) return;

            if (VgPageFileBuild.Supports(report.summary.platform)) VgPageFileBuild.Page(content, scene);

            var root = new GameObject(TableName);
            SceneManager.MoveGameObjectToScene(root, scene);
            root.AddComponent<VgMeshTable>().SetEntries(content.Entries.ToArray());
            Debug.Log($"Looga Virtual Geometry: {content.Entries.Count} meshes ({content.Triangles} triangles, " +
                $"{content.Bytes / (1024f * 1024f):F1} MB) in '{scene.name}'. {content.Built} built in " +
                $"{content.BuildSeconds:F1} s. {content.PagedMeshes} meshes stream from a page file of " +
                $"{content.PageFileBytes / (1024f * 1024f):F1} MB.");
        }

        #region Prepare
        /// <summary>
        /// Waits until the background builds end, then calls <paramref name="ready"/> with the number of builds. Use it
        /// before a player build: leaf cards need their textures at full size, and textures cannot stream in while a build
        /// blocks the editor.
        /// </summary>
        public static void WhenBuildsEnd(Action<int> ready)
        {
            int before = VgMeshCache.BuildCount;
            EditorApplication.update += Wait;

            void Wait()
            {
                if (VgMeshCache.PendingCount > 0) return;

                EditorApplication.update -= Wait;
                ready(VgMeshCache.BuildCount - before);
            }
        }

        [MenuItem(PrepareMenu)]
        private static void PrepareOpenScene()
        {
            // Also the plants that the scene only references. The largest trees need several GB of memory.
            Collect(SceneManager.GetActiveScene(), false);
            WhenBuildsEnd(builds =>
                Debug.Log($"[Virtual Geometry] The meshes of the scene are ready for a player build. {builds} built."));
        }
        #endregion

        #region Collect
        /// <summary>Collects the meshes of a scene and of the prefabs in its dependencies.</summary>
        /// <param name="wait">
        /// Build the missing leaf geometry of the plants that the editor draws now, and no other. False: all of it, in the
        /// background queue.
        /// </param>
        public static VgMeshTableContent Collect(Scene scene, bool wait = true)
        {
            var roots = new List<GameObject>(scene.GetRootGameObjects());
            if (!string.IsNullOrEmpty(scene.path))
            {
                foreach (string path in AssetDatabase.GetDependencies(scene.path, true))
                {
                    if (!path.EndsWith(".prefab")) continue;

                    var prefab = AssetDatabase.LoadAssetAtPath<GameObject>(path);
                    if (prefab != null) roots.Add(prefab);
                }
            }
            return Collect(roots, wait);
        }

        /// <summary>
        /// Collects the meshes of the LOD0 renderers under the roots whose materials virtual geometry can draw.
        /// </summary>
        public static VgMeshTableContent Collect(IEnumerable<GameObject> roots, bool wait = true)
        {
            var content = new VgMeshTableContent();
            // Each mesh once, with the materials of its first renderer; a later renderer with a masked or a wind skeleton
            // material replaces materials without one (the variant that VgMeshes.TryGet builds: masked settings, opaque
            // leaf geometry, the skeleton channel). The player holds one variant for each mesh.
            var meshes = new Dictionary<Mesh, Material[]>();
            var order = new List<Mesh>();
            int builds = VgMeshCache.BuildCount;
            double buildSeconds = VgMeshCache.BuildSeconds;
            double start = EditorApplication.timeSinceStartup;
            foreach (GameObject root in roots)
            {
                if (root == null) continue;

                HashSet<Renderer> coarse = CoarseLodRenderers(root);
                foreach (MeshFilter filter in root.GetComponentsInChildren<MeshFilter>(true))
                {
                    Mesh mesh = filter.sharedMesh;
                    // A mesh that is not saved (generated at load) is not in the player.
                    if (mesh == null || (mesh.hideFlags & HideFlags.DontSave) != 0) continue;
                    if (!filter.TryGetComponent(out MeshRenderer renderer) || coarse.Contains(renderer)) continue;
                    if (!HasVirtualGeometryMaterials(renderer, mesh)) continue;

                    Material[] materials = renderer.sharedMaterials;
                    if (meshes.TryGetValue(mesh, out Material[] known))
                    {
                        if (VariantRank(materials) > VariantRank(known)) meshes[mesh] = materials;
                        continue;
                    }
                    meshes.Add(mesh, materials);
                    order.Add(mesh);
                }
            }
            foreach (Mesh mesh in order)
            {
                VgMeshCache.MissingLeaves missing = !wait ? VgMeshCache.MissingLeaves.Queue :
                    VgMeshCache.IsQueued(mesh) ? VgMeshCache.MissingLeaves.Build : VgMeshCache.MissingLeaves.Skip;
                if (!VgMeshCache.TryGet(mesh, meshes[mesh], missing, out VgMeshData data, out string reason))
                {
                    content.Skipped.Add(reason);
                    continue;
                }
                byte[] bytes = VgMeshSerializer.Write(data);
                content.Entries.Add(new VgMeshTable.Entry { Mesh = mesh, Bytes = bytes });
                content.Data.Add(data);
                content.Materials.Add(meshes[mesh]);
                content.Triangles += VgMeshRule.TriangleCount(mesh);
                content.Bytes += bytes.Length;
            }
            content.Built = VgMeshCache.BuildCount - builds;
            content.BuildSeconds = VgMeshCache.BuildSeconds - buildSeconds;
            content.Seconds = EditorApplication.timeSinceStartup - start;
            return content;
        }

        // The build variant of a material set: masked (and leaf cards) counts 2, a wind skeleton 1.
        private static int VariantRank(Material[] materials)
        {
            return (VgMaterials.AnyMasked(materials) ? 2 : 0) +
                (VgMaterials.TryGetWindSkeletonGrid(materials, out Vector2 _) ? 1 : 0);
        }

        // The renderers of LOD1 and coarser levels. Virtual geometry draws only LOD0 and selects its own detail.
        private static HashSet<Renderer> CoarseLodRenderers(GameObject root)
        {
            var coarse = new HashSet<Renderer>();
            foreach (LODGroup group in root.GetComponentsInChildren<LODGroup>(true))
            {
                LOD[] lods = group.GetLODs();
                for (int level = 1; level < lods.Length; level++)
                {
                    coarse.UnionWith(lods[level].renderers.Where(renderer => renderer != null));
                }
                if (lods.Length > 0) coarse.ExceptWith(lods[0].renderers);
            }
            return coarse;
        }

        private static bool HasVirtualGeometryMaterials(MeshRenderer renderer, Mesh mesh)
        {
            Material[] materials = renderer.sharedMaterials;
            if (materials.Length < mesh.subMeshCount) return false;

            for (int index = 0; index < mesh.subMeshCount; index++)
            {
                if (VgMaterials.Issue(materials[index]) != null) return false;
            }
            return true;
        }
        #endregion
    }
}
