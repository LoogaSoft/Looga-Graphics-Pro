using System;
using System.Collections.Generic;
using UnityEditor;
using EntityId = UnityEngine.EntityId;
using Object = UnityEngine.Object;

namespace LoogaSoft.Instancing.Editor
{
    /// <summary>
    /// Invalidates compiler entries that reference changed source assets. Then it reports the changed assets to live
    /// renderers and sets.
    /// </summary>
    internal sealed class InstancePrototypeAssetPostprocessor : AssetPostprocessor
    {
        private static void OnPostprocessAllAssets(string[] importedAssets, string[] deletedAssets,
            string[] movedAssets, string[] movedFromAssetPaths)
        {
            var changed = new HashSet<EntityId>();
            Invalidate(importedAssets, changed);
            Invalidate(movedAssets, changed);
            if (deletedAssets.Length > 0)
            {
                // A deleted path no longer gives its objects. The entries that reference a destroyed object go.
                InstancePrototypeCompiler.InvalidateDestroyedDependencies();
            }
            InstancePrototypeCompiler.NotifySourceAssetsChanged(changed);
        }

        private static void Invalidate(string[] paths, HashSet<EntityId> changed)
        {
            foreach (string path in paths)
            {
                if (string.IsNullOrEmpty(path) || path.EndsWith(".unity", StringComparison.OrdinalIgnoreCase)) continue;
                // Compiler entries hold their source objects, so a source asset that is not loaded has no entry. A load
                // of every imported asset ran out of memory after a project-wide texture import.
                if (!AssetDatabase.IsMainAssetAtPathLoaded(path)) continue;
                Object[] assets;
                try
                {
                    assets = AssetDatabase.LoadAllAssetsAtPath(path);
                }
                catch (Exception)
                {
                    continue;
                }
                foreach (Object asset in assets)
                {
                    if (!asset) continue;
                    InstancePrototypeCompiler.InvalidateDependency(asset);
                    changed.Add(asset.GetEntityId());
                }
            }
        }
    }
}
