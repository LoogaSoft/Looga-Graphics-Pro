using System.Collections.Generic;
using UnityEditor;
using UnityEditor.Build;
using UnityEditor.Build.Reporting;
using UnityEngine;
using UnityEngine.Rendering;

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
            // The asset database can be unavailable while the domain loads. An editor in the background does not run its
            // delayed calls, but it can still render (captures), so the first render also starts the streaming. Without it
            // the leaves stay at low mips.
            EditorApplication.delayCall += Start;
            RenderPipelineManager.beginContextRendering += StartAtFirstRender;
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

        private static void StartAtFirstRender(ScriptableRenderContext context, List<Camera> cameras)
        {
            Start();
        }

        private static void Start()
        {
            RenderPipelineManager.beginContextRendering -= StartAtFirstRender;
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
