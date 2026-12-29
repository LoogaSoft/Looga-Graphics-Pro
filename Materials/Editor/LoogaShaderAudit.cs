using System.Collections.Generic;
using System.Linq;
using System.Text;
using LoogaSoft.Instancing;
using UnityEditor;
using UnityEditor.Build;
using UnityEditor.Build.Reporting;
using UnityEngine;
using UnityEngine.SceneManagement;

namespace LoogaSoft.Materials.Editor
{
    /// <summary>One material that breaks the Looga shader contract, with the objects that use it.</summary>
    public sealed class LoogaAuditEntry
    {
        public Material Material;
        public readonly List<string> Owners = new();
        public List<string> Failures;
    }

    /// <summary>
    /// Lists the materials on game objects that break the Looga shader contract (LoogaShaderContract). The audit
    /// reads enabled renderers, terrain prototypes and the prototypes of Looga instance renderers. It changes nothing.
    /// </summary>
    public static class LoogaShaderAudit
    {
        private const int ListedOwners = 5;

        #region Audit
        /// <summary>Audits the objects of a loaded scene.</summary>
        public static List<LoogaAuditEntry> Run(Scene scene, LoogaShaderAuditSettings settings, bool includeInstances)
        {
            return Run(scene.GetRootGameObjects(), settings, includeInstances);
        }

        /// <summary>
        /// Audits the objects under the roots. With includeInstances, the audit also reads the live prototypes of
        /// every registered Looga instance renderer.
        /// </summary>
        public static List<LoogaAuditEntry> Run(IEnumerable<GameObject> roots, LoogaShaderAuditSettings settings,
            bool includeInstances)
        {
            var owners = new Dictionary<Material, List<string>>();
            List<GameObject> rootList = roots.Where(root => root != null).ToList();
            foreach (GameObject root in rootList)
            {
                AddRenderers(owners, root, settings, requireEnabled: true);
                AddTerrains(owners, root, settings);
            }
            if (includeInstances) AddInstances(owners);

            var entries = new List<LoogaAuditEntry>();
            foreach (KeyValuePair<Material, List<string>> pair in owners)
            {
                if (settings != null && settings.IsExempt(pair.Key.shader)) continue;

                List<string> failures = LoogaShaderContract.Check(pair.Key);
                if (failures.Count == 0) continue;

                var entry = new LoogaAuditEntry { Material = pair.Key, Failures = failures };
                entry.Owners.AddRange(pair.Value);
                entries.Add(entry);
            }
            return entries.OrderByDescending(entry => entry.Owners.Count).ToList();
        }

        /// <summary>A readable report of the audit entries.</summary>
        public static string Format(List<LoogaAuditEntry> entries)
        {
            if (entries.Count == 0) return "Looga shader audit: every material passes the contract.";

            var text = new StringBuilder($"Looga shader audit: {entries.Count} materials break the contract.\n");
            foreach (LoogaAuditEntry entry in entries)
            {
                text.AppendLine($"- {entry.Material.name} [{entry.Material.shader.name}], {entry.Owners.Count} users " +
                    $"(e.g. {string.Join("; ", entry.Owners.Take(ListedOwners))}): {string.Join(" ", entry.Failures)}");
            }
            return text.ToString();
        }

        [MenuItem("LoogaSoft/Graphics Pro/Audit Shaders In Open Scenes")]
        private static void AuditOpenScenes()
        {
            LoogaShaderAuditSettings settings = LoogaShaderAuditSettings.Find();
            var entries = new List<LoogaAuditEntry>();
            for (int i = 0; i < SceneManager.sceneCount; i++)
            {
                Scene scene = SceneManager.GetSceneAt(i);
                if (scene.isLoaded) entries.AddRange(Run(scene, settings, includeInstances: true));
            }
            Debug.Log(Format(entries));
        }
        #endregion

        #region Sources
        private static void AddRenderers(Dictionary<Material, List<string>> owners, GameObject root,
            LoogaShaderAuditSettings settings, bool requireEnabled)
        {
            foreach (Renderer renderer in root.GetComponentsInChildren<Renderer>(!requireEnabled))
            {
                if (requireEnabled && !renderer.enabled) continue;

                string path = GetPath(renderer.transform);
                if (settings != null && settings.IsExempt(path)) continue;

                foreach (Material material in renderer.sharedMaterials)
                {
                    AddOwner(owners, material, path);
                }
            }
        }

        private static void AddTerrains(Dictionary<Material, List<string>> owners, GameObject root,
            LoogaShaderAuditSettings settings)
        {
            foreach (Terrain terrain in root.GetComponentsInChildren<Terrain>())
            {
                string path = GetPath(terrain.transform);
                if (settings != null && settings.IsExempt(path)) continue;

                AddOwner(owners, terrain.materialTemplate, path);
                // Without drawTreesAndFoliage, Unity draws no prototype. Looga instance renderers then draw the
                // placed prototypes, and the instance routes list them with their counts.
                TerrainData data = terrain.terrainData;
                if (data == null || !terrain.drawTreesAndFoliage) continue;

                foreach (TreePrototype tree in data.treePrototypes)
                {
                    AddPrefab(owners, tree.prefab, $"{path} tree {(tree.prefab != null ? tree.prefab.name : "-")}");
                }
                foreach (DetailPrototype detail in data.detailPrototypes)
                {
                    if (detail.usePrototypeMesh) AddPrefab(owners, detail.prototype, $"{path} detail");
                }
            }
        }

        // Instance renderers are not scene objects, so the audit reads every registered renderer of the loaded world.
        private static void AddInstances(Dictionary<Material, List<string>> owners)
        {
            var routes = new List<InstanceVirtualGeometryRoute>();
            foreach (InstanceRenderer renderer in InstanceOcclusion.Renderers)
            {
                if (renderer == null) continue;

                string path = "Instances " + renderer.WorldSourceId;
                routes.Clear();
                renderer.GetVirtualGeometryRoutes(routes);
                foreach (InstanceVirtualGeometryRoute route in routes)
                {
                    if (route.Instances > 0) AddPrefab(owners, route.Source, $"{path} {route.Name} x{route.Instances}");
                }
            }
        }

        private static void AddPrefab(Dictionary<Material, List<string>> owners, GameObject prefab, string owner)
        {
            if (prefab == null) return;

            foreach (Renderer renderer in prefab.GetComponentsInChildren<Renderer>(true))
            {
                foreach (Material material in renderer.sharedMaterials)
                {
                    AddOwner(owners, material, owner);
                }
            }
        }

        private static void AddOwner(Dictionary<Material, List<string>> owners, Material material, string owner)
        {
            if (material == null) return;

            if (!owners.TryGetValue(material, out List<string> list))
            {
                list = new List<string>();
                owners.Add(material, list);
            }
            if (!list.Contains(owner)) list.Add(owner);
        }

        private static string GetPath(Transform transform)
        {
            var path = new StringBuilder(transform.name);
            for (Transform parent = transform.parent; parent != null; parent = parent.parent)
            {
                path.Insert(0, parent.name + "/");
            }
            return path.ToString();
        }
        #endregion
    }

    /// <summary>
    /// Audits each scene of a player build. Failures write a warning, or stop the build when the settings say so.
    /// Instance renderers do not run during the build, so this check reads renderers and terrain prototypes.
    /// </summary>
    internal sealed class LoogaShaderAuditBuildCheck : IProcessSceneWithReport
    {
        public int callbackOrder => 0;

        public void OnProcessScene(Scene scene, BuildReport report)
        {
            if (report == null || !BuildPipeline.isBuildingPlayer) return;

            LoogaShaderAuditSettings settings = LoogaShaderAuditSettings.Find();
            List<LoogaAuditEntry> entries = LoogaShaderAudit.Run(scene, settings, includeInstances: false);
            if (entries.Count == 0) return;

            string message = $"Scene '{scene.path}': " + LoogaShaderAudit.Format(entries);
            if (settings != null && settings.FailBuild) throw new BuildFailedException(message);
            Debug.LogWarning(message);
        }
    }
}
