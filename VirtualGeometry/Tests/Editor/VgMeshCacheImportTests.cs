using System.IO;
using System.Linq;
using NUnit.Framework;
using UnityEditor;
using UnityEngine;

namespace LoogaSoft.VirtualGeometry.Tests
{
    /// <summary>
    /// The Library cache of an imported model (Stage V step 1): a changed source file and changed import settings build
    /// again, an unchanged model is a cache hit, and the import override changes the rule. The test writes an OBJ file
    /// into a temporary folder on disk and imports it. It creates no asset through the asset database.
    /// </summary>
    [Explicit("Imports a model: run it in an editor without a running import.")]
    public sealed class VgMeshCacheImportTests
    {
        private const string Folder = "Assets/LoogaVgCacheTest";
        private const string ModelPath = Folder + "/Grid.obj";

        private readonly System.Collections.Generic.List<Hash128> _keys = new();
        private bool _previousRule;

        // The project rule may be off in the project (Kubera until its rollout). The tests turn it on in memory.
        [SetUp]
        public void SetUp()
        {
            _previousRule = VgMeshRule.instance.Enabled;
            VgMeshRule.instance.Enabled = true;
        }

        [TearDown]
        public void TearDown()
        {
            VgMeshRule.instance.Enabled = _previousRule;
            foreach (Hash128 key in _keys)
            {
                string path = VgMeshCache.PathOf(key);
                if (File.Exists(path)) File.Delete(path);
            }
            VgMeshCache.ClearMemory();
            FileUtil.DeleteFileOrDirectory(Folder);
            FileUtil.DeleteFileOrDirectory(Folder + ".meta");
            AssetDatabase.Refresh();
        }

        [Test]
        public void ASourceOrImportChangeBuildsAgain()
        {
            Directory.CreateDirectory(Folder);
            File.WriteAllText(ModelPath, VgMeshCacheTests.MakeGridObj(VgMeshCacheTests.Cells(), 1f, 0));
            AssetDatabase.ImportAsset(Folder);
            AssetDatabase.ImportAsset(ModelPath, ImportAssetOptions.ForceSynchronousImport);

            Mesh mesh = LoadMesh();
            int builds = VgMeshCache.BuildCount;
            Assert.That(VgMeshes.TryGet(mesh, out VgMeshData first, out string reason), Is.True, reason);
            Assert.That(VgMeshCache.BuildCount, Is.EqualTo(builds + 1), "the first lookup builds");
            VgMeshCache.ClearMemory();
            Assert.That(VgMeshes.TryGet(LoadMesh(), out _), Is.True);
            Assert.That(VgMeshCache.BuildCount, Is.EqualTo(builds + 1), "an unchanged model is a cache hit");

            // A changed source file.
            File.WriteAllText(ModelPath, VgMeshCacheTests.MakeGridObj(VgMeshCacheTests.Cells(), 2f, 0));
            AssetDatabase.ImportAsset(ModelPath, ImportAssetOptions.ForceSynchronousImport);
            Assert.That(VgMeshes.TryGet(LoadMesh(), out VgMeshData second), Is.True);
            Assert.That(VgMeshCache.BuildCount, Is.EqualTo(builds + 2), "the source change builds again");
            Assert.That(second.Bounds.size.x, Is.GreaterThan(first.Bounds.size.x * 1.5f), "the new source");

            // A changed import setting.
            var importer = (ModelImporter)AssetImporter.GetAtPath(ModelPath);
            importer.globalScale *= 3f;
            importer.SaveAndReimport();
            Assert.That(VgMeshes.TryGet(LoadMesh(), out VgMeshData third), Is.True);
            Assert.That(VgMeshCache.BuildCount, Is.EqualTo(builds + 3), "the import change builds again");
            Assert.That(third.Bounds.size.x, Is.GreaterThan(second.Bounds.size.x * 2f), "the new scale");

            // The override in the import settings.
            Assert.That(VgMeshRule.TrySetOverride(importer, VgMeshOverride.Never), Is.True);
            importer.SaveAndReimport();
            Assert.That(VgMeshes.TryGet(LoadMesh(), out _, out reason), Is.False);
            Assert.That(reason, Does.Contain("turn virtual geometry off"));
            Assert.That(VgMeshRule.TrySetOverride(importer, VgMeshOverride.ProjectRule), Is.True);
            importer.SaveAndReimport();
            Assert.That(importer.userData, Is.Empty, "the rule leaves no user data");

            importer.userData = "Another tool";
            Assert.That(VgMeshRule.TrySetOverride(importer, VgMeshOverride.Always), Is.False, "foreign user data");
            Assert.That(importer.userData, Is.EqualTo("Another tool"));
        }

        // Loads the mesh and keeps its cache key, so the tear-down deletes its cache file.
        private Mesh LoadMesh()
        {
            Mesh mesh = AssetDatabase.LoadAllAssetsAtPath(ModelPath).OfType<Mesh>().FirstOrDefault();
            Assert.That(mesh, Is.Not.Null, "the imported mesh");
            VgMeshSource source = null;
            _keys.Add(VgMeshCache.Key(mesh, ref source));
            return mesh;
        }
    }
}
