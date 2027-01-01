using System.Collections.Generic;
using System.IO;
using UnityEditor;
using UnityEditor.SceneManagement;
using UnityEngine;
using UnityEngine.SceneManagement;

namespace LoogaSoft.Instancing.Editor
{
    /// <summary>
    /// Writes the bulk data of scene components (ISceneDataOwner) to binary assets when their scene is saved, so the scene
    /// file keeps only the asset reference. Each component gets "scene folder/scene name/type id.asset": id is the local
    /// file id of the component, stable over sessions, and the folder is the one that Unity also uses for the lighting
    /// data of a scene. An asset is written only when its data changed. A copied component (duplicate, CopySerialized)
    /// has another id, so it gets its own asset.
    /// When a scene opens, the data assets in its folder that no component of the scene uses go to the trash (the
    /// component was deleted). This runs at open and not at save: after a save, Undo can still restore a deleted
    /// component, but an opened scene has no undo history.
    /// </summary>
    [InitializeOnLoad]
    internal static class SceneDataSaving
    {
        static SceneDataSaving()
        {
            EditorSceneManager.sceneSaving += OnSceneSaving;
            EditorSceneManager.sceneOpened += OnSceneOpened;
        }

        // The folder of the data assets of a scene: next to the scene file, named as the scene.
        private static string DataFolder(string scenePath)
        {
            return Path.Combine(Path.GetDirectoryName(scenePath) ?? "Assets",
                Path.GetFileNameWithoutExtension(scenePath)).Replace('\\', '/');
        }

        private static void OnSceneSaving(Scene scene, string scenePath)
        {
            if (string.IsNullOrEmpty(scenePath)) return;
            string folder = DataFolder(scenePath);
            var owners = new List<ISceneDataOwner>();
            foreach (GameObject root in scene.GetRootGameObjects())
            {
                root.GetComponentsInChildren(true, owners);
                foreach (ISceneDataOwner owner in owners)
                {
                    Save(owner, folder);
                }
            }
        }

        private static void Save(ISceneDataOwner owner, string folder)
        {
            var component = (Component)owner;
            // The scene file does not get this object, so its data needs no asset.
            if (((component.hideFlags | component.gameObject.hideFlags) & HideFlags.DontSaveInEditor) != 0) return;
            GlobalObjectId id = GlobalObjectId.GetGlobalObjectIdSlow(component);
            // A component that was never saved has no file id yet. Its first save uses a new asset without an id. The
            // next save writes the asset with the id, and the first asset goes to the trash when the scene opens.
            if (id.targetObjectId == 0)
            {
                if (!owner.SceneDataChanged) return;
                Directory.CreateDirectory(folder);
                AssetDatabase.ImportAsset(folder);
                Create(owner, owner.WriteSceneData(),
                    AssetDatabase.GenerateUniqueAssetPath($"{folder}/{component.GetType().Name} new.asset"));
                return;
            }
            string prefab = id.targetPrefabId != 0 ? $"-{id.targetPrefabId}" : string.Empty;
            string assetPath = $"{folder}/{component.GetType().Name} {id.targetObjectId}{prefab}.asset";
            SceneDataAsset asset = owner.SceneData;
            bool own = asset && AssetDatabase.GetAssetPath(asset) == assetPath;
            if (own && !owner.SceneDataChanged) return;
            // A component without data and without an asset needs no asset.
            byte[] data = owner.WriteSceneData();
            if (!own && data.Length == 0) return;

            if (!own)
            {
                asset = AssetDatabase.LoadAssetAtPath<SceneDataAsset>(assetPath);
            }
            if (asset)
            {
                asset.SetData(data);
                EditorUtility.SetDirty(asset);
                AssetDatabase.SaveAssetIfDirty(asset);
                owner.OnSceneDataSaved(asset);
            }
            else
            {
                Directory.CreateDirectory(folder);
                Create(owner, data, assetPath);
            }
        }

        // The scene writes the new reference in the save that is running.
        private static void Create(ISceneDataOwner owner, byte[] data, string assetPath)
        {
            var asset = ScriptableObject.CreateInstance<SceneDataAsset>();
            asset.SetData(data);
            AssetDatabase.CreateAsset(asset, assetPath);
            owner.OnSceneDataSaved(asset);
        }

        private static void OnSceneOpened(Scene scene, OpenSceneMode mode)
        {
            if (string.IsNullOrEmpty(scene.path) || EditorApplication.isPlayingOrWillChangePlaymode) return;
            string folder = DataFolder(scene.path);
            if (!AssetDatabase.IsValidFolder(folder)) return;
            // A component of a script that does not compile or is missing, or of a missing prefab, does not load. Its
            // asset would look unused, so nothing is removed then.
            if (EditorUtility.scriptCompilationFailed) return;
            var used = new HashSet<string>();
            var owners = new List<ISceneDataOwner>();
            foreach (GameObject root in scene.GetRootGameObjects())
            {
                foreach (Transform child in root.GetComponentsInChildren<Transform>(true))
                {
                    if (GameObjectUtility.GetMonoBehavioursWithMissingScriptCount(child.gameObject) > 0 ||
                        PrefabUtility.IsPrefabAssetMissing(child.gameObject)) return;
                }
                root.GetComponentsInChildren(true, owners);
                foreach (ISceneDataOwner owner in owners)
                {
                    if (owner.SceneData)
                    {
                        used.Add(AssetDatabase.GetAssetPath(owner.SceneData));
                    }
                }
            }

            var unused = new List<string>();
            foreach (string guid in AssetDatabase.FindAssets("t:" + nameof(SceneDataAsset), new[] { folder }))
            {
                string path = AssetDatabase.GUIDToAssetPath(guid);
                // Only the assets of this scene: the folder itself, not its subfolders.
                if (Path.GetDirectoryName(path)?.Replace('\\', '/') != folder || used.Contains(path)) continue;
                unused.Add(path);
            }
            if (unused.Count == 0) return;
            var failed = new List<string>();
            AssetDatabase.MoveAssetsToTrash(unused.ToArray(), failed);
            Debug.Log($"Scene data of '{scene.name}': moved {unused.Count - failed.Count} unused asset(s) of deleted " +
                $"components to the trash: {string.Join(", ", unused)}.");
        }
    }
}
