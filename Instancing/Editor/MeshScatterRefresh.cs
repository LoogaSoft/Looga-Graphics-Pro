using System.Collections.Generic;
using LoogaSoft.Instancing;
using UnityEditor;
using UnityEngine;

namespace LoogaSoft.Instancing.Editor
{
    /// <summary>
    /// Rebuilds the scatter surfaces whose surface mesh was reimported. An undo calls OnValidate on a changed scatter,
    /// and each scatter compares its surface mesh and transforms on each update, so other changes need no refresh here.
    /// </summary>
    [InitializeOnLoad]
    internal static class MeshScatterRefresh
    {
        static MeshScatterRefresh()
        {
            InstancePrototypeCompiler.SourceAssetsChanged += RefreshSources;
        }

        private static void RefreshSources(ICollection<EntityId> changedIds)
        {
            if (EditorApplication.isPlayingOrWillChangePlaymode) return;
            foreach (var author in LoogaSoft.Instancing.UnityObjects.FindAll<MeshScatterAuthoring>(FindObjectsInactive.Include))
            {
                Mesh mesh = author.Surface ? author.Surface.sharedMesh : null;
                if (mesh && changedIds.Contains(mesh.GetEntityId()))
                {
                    author.RequestRebuild();
                }
            }
        }
    }
}
