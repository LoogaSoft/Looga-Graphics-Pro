using UnityEditor;
using UnityEditor.Build;
using UnityEditor.Build.Reporting;
using UnityEngine;

namespace LoogaSoft.Instancing.Editor
{
    /// <summary>
    /// Editor side of the Looga texture streaming. Starts the streaming with the project settings asset after each
    /// domain load and stops it before the next one. Saves the UV density tables that the streaming fills, so players
    /// read the densities of meshes without Read/Write. A player build saves changed tables first.
    /// </summary>
    [InitializeOnLoad]
    internal sealed class TextureStreamingEditor : IPreprocessBuildWithReport
    {
        static TextureStreamingEditor()
        {
            // Texture streaming calls this while it renders. Asset work waits until the editor is idle.
            TextureStreaming.DensitiesChanged = table => EditorApplication.delayCall += () => Save(table);
            AssemblyReloadEvents.beforeAssemblyReload += TextureStreaming.End;
            // The asset database can be unavailable while the domain loads.
            EditorApplication.delayCall += Start;
        }

        public int callbackOrder => 0;

        public void OnPreprocessBuild(BuildReport report)
        {
            foreach (string guid in AssetDatabase.FindAssets("t:" + nameof(UvDensityTable)))
            {
                var table = AssetDatabase.LoadAssetAtPath<UvDensityTable>(AssetDatabase.GUIDToAssetPath(guid));
                if (table) AssetDatabase.SaveAssetIfDirty(table);
            }
        }

        private static void Start()
        {
            TextureStreaming.Begin(Resources.Load<TextureStreamingSettings>(TextureStreamingSettings.ResourceName));
        }

        private static void Save(UvDensityTable table)
        {
            if (!table || !EditorUtility.IsPersistent(table)) return;

            EditorUtility.SetDirty(table);
            AssetDatabase.SaveAssetIfDirty(table);
        }
    }
}
