using System.IO;
using LoogaSoft.VirtualGeometry.Editor;
using NUnit.Framework;
using UnityEditor;
using UnityEngine;

namespace LoogaSoft.VirtualGeometry.Tests
{
    /// <summary>
    /// The .vgmesh import on disk (stage B step 2 check): a change of the source mesh builds the virtual geometry again.
    /// The test creates and deletes assets in a temporary folder, and creating assets saves the dirty assets of the
    /// editor, so it is explicit: run it in an editor without unsaved work (for example an untitled scene).
    /// </summary>
    [Explicit("Creates assets: run it in an editor without unsaved work.")]
    public sealed class VgMeshImportTests
    {
        private const string Folder = "Assets/LoogaVgImportTest";

        [TearDown]
        public void TearDown()
        {
            AssetDatabase.DeleteAsset(Folder);
        }

        [Test]
        public void SourceChangeRebuildsTheVirtualGeometry()
        {
            if (!AssetDatabase.IsValidFolder(Folder)) AssetDatabase.CreateFolder("Assets", "LoogaVgImportTest");
            Mesh source = MakeMesh(1f);
            AssetDatabase.CreateAsset(source, Folder + "/Source.asset");
            string path = Folder + "/Source." + VgMeshImporter.Extension;
            File.WriteAllText(path, "Looga virtual geometry mesh test.\n");
            AssetDatabase.ImportAsset(path);
            var importer = (VgMeshImporter)AssetImporter.GetAtPath(path);
            importer.Source = source;
            EditorUtility.SetDirty(importer);
            importer.SaveAndReimport();
            var asset = AssetDatabase.LoadAssetAtPath<VgMeshAsset>(path);
            Assert.That(asset.Data, Is.Not.Null, "built from the source");
            Hash128 first = asset.Data.SourceHash;
            Bounds firstBounds = asset.Data.Bounds;

            Mesh changed = MakeMesh(2f);
            source.vertices = changed.vertices;
            source.RecalculateBounds();
            EditorUtility.SetDirty(source);
            AssetDatabase.SaveAssets();
            AssetDatabase.Refresh();
            asset = AssetDatabase.LoadAssetAtPath<VgMeshAsset>(path);
            Assert.That(asset.Data.SourceHash, Is.Not.EqualTo(first), "a new source hash");
            Assert.That(asset.Data.Bounds.size.x, Is.GreaterThan(firstBounds.size.x * 1.5f), "the new shape");
            Object.DestroyImmediate(changed);
        }

        private static Mesh MakeMesh(float scale)
        {
            ClusterDagTests.MakeNoisyRock(2, out Vector3[] positions, out Vector3[] normals, out int[] indices);
            for (int index = 0; index < positions.Length; index++)
            {
                positions[index] *= scale;
            }
            var mesh = new Mesh { name = "VG import test", vertices = positions, normals = normals, triangles = indices };
            mesh.RecalculateBounds();
            return mesh;
        }
    }
}
