using System.IO;
using UnityEditor;
using UnityEditor.Build;
using UnityEditor.Build.Reporting;
using UnityEngine;

namespace LoogaSoft.Instancing.Editor
{
    /// <summary>
    /// Saves the canopy profile library that the canopy sky occlusion field fills in the editor, so players load the
    /// profiles and never build them. A project without a library gets one in Assets/Resources. A player build saves
    /// changed libraries first.
    /// </summary>
    [InitializeOnLoad]
    internal sealed class CanopyProfileLibrarySaving : IPreprocessBuildWithReport
    {
        private const string DefaultFolder = "Assets/Resources";

        static CanopyProfileLibrarySaving()
        {
            // The field calls this while it renders. Asset work waits until the editor is idle.
            CanopyProfileLibrary.EditorSave = library => EditorApplication.delayCall += () => Save(library);
        }

        public int callbackOrder => 0;

        public void OnPreprocessBuild(BuildReport report)
        {
            string[] guids = AssetDatabase.FindAssets("t:" + nameof(CanopyProfileLibrary));
            foreach (string guid in guids)
            {
                var library = AssetDatabase.LoadAssetAtPath<CanopyProfileLibrary>(AssetDatabase.GUIDToAssetPath(guid));
                if (library) AssetDatabase.SaveAssetIfDirty(library);
            }
            if (guids.Length == 0)
            {
                Debug.LogWarning("Canopy sky occlusion: the project has no " + CanopyProfileLibrary.DefaultName +
                                 ". The player gets no canopy occlusion. Open a scene with the field in the editor " +
                                 "once to build it.");
            }
        }

        private static void Save(CanopyProfileLibrary library)
        {
            if (!library) return;
            if (EditorUtility.IsPersistent(library))
            {
                EditorUtility.SetDirty(library);
                AssetDatabase.SaveAssetIfDirty(library);
                return;
            }
            Create(library);
        }

        // AssetDatabase.CreateAsset and CreateFolder also write every other dirty asset (for example the terrain tiles
        // of an unsaved scene). The asset file is written directly and imported, which changes nothing else.
        private static void Create(CanopyProfileLibrary library)
        {
            string path = DefaultFolder + "/" + CanopyProfileLibrary.DefaultName + ".asset";
            if (!File.Exists(path))
            {
                MonoScript script = MonoScript.FromScriptableObject(library);
                string scriptGuid = AssetDatabase.AssetPathToGUID(AssetDatabase.GetAssetPath(script));
                Directory.CreateDirectory(DefaultFolder);
                File.WriteAllText(path,
                    "%YAML 1.1\n%TAG !u! tag:unity3d.com,2011:\n--- !u!114 &11400000\nMonoBehaviour:\n" +
                    "  m_ObjectHideFlags: 0\n  m_CorrespondingSourceObject: {fileID: 0}\n" +
                    "  m_PrefabInstance: {fileID: 0}\n  m_PrefabAsset: {fileID: 0}\n  m_GameObject: {fileID: 0}\n" +
                    "  m_Enabled: 1\n  m_EditorHideFlags: 0\n" +
                    "  m_Script: {fileID: 11500000, guid: " + scriptGuid + ", type: 3}\n" +
                    "  m_Name: " + CanopyProfileLibrary.DefaultName + "\n  m_EditorClassIdentifier: \n" +
                    "  _entries: []\n");
                AssetDatabase.ImportAsset(DefaultFolder, ImportAssetOptions.ImportRecursive);
            }

            var asset = AssetDatabase.LoadAssetAtPath<CanopyProfileLibrary>(path);
            if (!asset)
            {
                Debug.LogWarning("Canopy sky occlusion: could not create " + path + ".");
                return;
            }
            // The field finds the asset when the session library is gone.
            EditorUtility.CopySerialized(library, asset);
            asset.name = CanopyProfileLibrary.DefaultName;
            Object.DestroyImmediate(library);
            EditorUtility.SetDirty(asset);
            AssetDatabase.SaveAssetIfDirty(asset);
            Debug.Log("Canopy sky occlusion: created " + path + ".", asset);
        }
    }
}
