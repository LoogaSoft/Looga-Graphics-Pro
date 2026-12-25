using System.Collections.Generic;
using System.IO;
using UnityEditor;
using UnityEditor.AssetImporters;
using UnityEngine;

namespace LoogaSoft.VirtualGeometry.Editor
{
    /// <summary>
    /// Imports a .vgmesh file as a <see cref="VgMeshAsset"/>. The import settings name the source mesh and the build
    /// settings. The import depends on the imported source mesh, so the asset database rebuilds the virtual geometry
    /// when the source changes. The source model import stays as fast as before.
    /// </summary>
    [ScriptedImporter(Version, Extension)]
    public sealed class VgMeshImporter : ScriptedImporter
    {
        /// <summary>The file extension.</summary>
        public const string Extension = "vgmesh";

        // Change this value when the importer or the builder output changes, so that all virtual geometry imports again.
        private const int Version = 4;

        [Tooltip("The mesh to build the virtual geometry from. The virtual geometry does not reference it, so a player " +
            "build does not include it.")]
        [SerializeField] private Mesh _source;

        [Tooltip("Cluster and group sizes, position precision and UV encodings.")]
        [SerializeField] private VgMeshSettings _settings = VgMeshSettings.Default;

        /// <summary>The source mesh.</summary>
        public Mesh Source
        {
            get => _source;
            set => _source = value;
        }

        /// <summary>The build settings.</summary>
        public VgMeshSettings Settings
        {
            get => _settings;
            set => _settings = value;
        }

        public override void OnImportAsset(AssetImportContext context)
        {
            var asset = ScriptableObject.CreateInstance<VgMeshAsset>();
            context.AddObjectToAsset("Data", asset);
            context.SetMainObject(asset);
            if (_source == null)
            {
                // A new file has no source yet (the create menu sets it after the first import), so only a reference to
                // a deleted mesh gets a warning.
                if (IsSourceMissing())
                {
                    context.LogImportWarning("The source mesh of the virtual geometry is missing.");
                }
                return;
            }

            if (!ClusterDagBuilder.IsSupported)
            {
                context.LogImportError(ClusterDagBuilder.UnsupportedMessage);
                return;
            }

            string sourcePath = AssetDatabase.GetAssetPath(_source);
            if (!string.IsNullOrEmpty(sourcePath))
            {
                context.DependsOnSourceAsset(sourcePath);
            }
            asset.SetData(VgMeshBuilder.Build(VgMeshSource.FromMesh(_source), _settings));
        }

        // True when the source field references a mesh that does not exist: a missing reference keeps its instance id.
        private bool IsSourceMissing()
        {
            using var serialized = new SerializedObject(this);
#if UNITY_6000_7_OR_NEWER
            return serialized.FindProperty(nameof(_source)).objectReferenceEntityIdValue != EntityId.None;
#else
            return serialized.FindProperty(nameof(_source)).objectReferenceInstanceIDValue != 0;
#endif
        }

        #region Create
        private const string CreateMenu = "Assets/Create/LoogaSoft/Virtual Geometry Mesh";

        // Makes a .vgmesh file next to each selected mesh (or each mesh of a selected model) and imports it.
        [MenuItem(CreateMenu, false, 300)]
        private static void CreateFromSelection()
        {
            var created = new List<Object>();
            foreach (Mesh mesh in SelectedMeshes())
            {
                string sourcePath = AssetDatabase.GetAssetPath(mesh);
                string folder = Path.GetDirectoryName(sourcePath)?.Replace('\\', '/');
                string path = AssetDatabase.GenerateUniqueAssetPath($"{folder}/{mesh.name}.{Extension}");
                File.WriteAllText(path, "Looga virtual geometry mesh. The import settings hold the source and the " +
                    "build settings.\n");
                AssetDatabase.ImportAsset(path);
                if (AssetImporter.GetAtPath(path) is VgMeshImporter importer)
                {
                    importer.Source = mesh;
                    // SaveAndReimport writes the settings only for a dirty importer.
                    EditorUtility.SetDirty(importer);
                    importer.SaveAndReimport();
                }
                created.Add(AssetDatabase.LoadMainAssetAtPath(path));
            }
            Selection.objects = created.ToArray();
        }

        [MenuItem(CreateMenu, true)]
        private static bool CanCreateFromSelection()
        {
            foreach (Mesh _ in SelectedMeshes())
            {
                return true;
            }
            return false;
        }

        private static IEnumerable<Mesh> SelectedMeshes()
        {
            foreach (Object selected in Selection.objects)
            {
                if (selected is Mesh mesh && EditorUtility.IsPersistent(mesh))
                {
                    yield return mesh;
                }
                else if (selected is GameObject && EditorUtility.IsPersistent(selected))
                {
                    foreach (Object item in AssetDatabase.LoadAllAssetsAtPath(AssetDatabase.GetAssetPath(selected)))
                    {
                        if (item is Mesh child)
                        {
                            yield return child;
                        }
                    }
                }
            }
        }
        #endregion
    }
}
