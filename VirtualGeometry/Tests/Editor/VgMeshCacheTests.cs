using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text;
using LoogaSoft.VirtualGeometry.Editor;
using NUnit.Framework;
using UnityEditor;
using UnityEngine;

namespace LoogaSoft.VirtualGeometry.Tests
{
    /// <summary>
    /// Virtual geometry without .vgmesh files (Stage V step 1): the project rule, the Library cache, the lookup through
    /// scene tables and the collection of a player build. These tests make no assets.
    /// </summary>
    public sealed class VgMeshCacheTests
    {
        private readonly List<Object> _created = new();
        private readonly List<Hash128> _keys = new();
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
            foreach (Object item in _created)
            {
                Object.DestroyImmediate(item);
            }
            _keys.Clear();
            _created.Clear();
            VgMeshCache.ClearMemory();
        }

        [Test]
        public void TheSameMeshGivesTheSameBytes()
        {
            Mesh mesh = Track(MakeGrid(Cells(), 1f, 0));
            byte[] first = VgMeshSerializer.Write(VgMeshBuilder.Build(VgMeshSource.FromMesh(mesh),
                VgMeshRule.BuildSettings));
            byte[] second = VgMeshSerializer.Write(VgMeshBuilder.Build(VgMeshSource.FromMesh(mesh),
                VgMeshRule.BuildSettings));
            Assert.That(second, Is.EqualTo(first), "two builds");

            KeepKey(mesh);
            Assert.That(VgMeshes.TryGet(mesh, out VgMeshData cached, out string reason), Is.True, reason);
            Assert.That(VgMeshSerializer.Write(cached), Is.EqualTo(first), "the cache");
            VgMeshCache.ClearMemory();
            Assert.That(VgMeshes.TryGet(mesh, out VgMeshData file), Is.True);
            Assert.That(VgMeshSerializer.Write(file), Is.EqualTo(first), "the Library file");
        }

        // A mesh without CPU data (Read/Write off) is read from its GPU buffers and gives the same data.
        [Test]
        public void AMeshWithoutCpuDataGivesTheSameBytes()
        {
            Mesh readable = Track(MakeGrid(Cells(), 1f, 8));
            Mesh gpuOnly = Track(MakeGrid(Cells(), 1f, 8));
            gpuOnly.UploadMeshData(true);
            Assert.That(gpuOnly.isReadable, Is.False);
            byte[] expected = VgMeshSerializer.Write(VgMeshBuilder.Build(VgMeshSource.FromMesh(readable),
                VgMeshRule.BuildSettings));
            byte[] actual = VgMeshSerializer.Write(VgMeshBuilder.Build(VgMeshSource.FromMesh(gpuOnly),
                VgMeshRule.BuildSettings));
            Assert.That(actual, Is.EqualTo(expected));
        }

        // A mesh over the triangle limit gets the first leaf outlines that fit, and never looser ones than needed.
        [Test]
        public void ALargeMeshGetsLooserLeafOutlinesUntilItFits()
        {
            var leaves = new FakeLeafCutout { Triangles = 1000 };
            VgAssemblySource cutout = VgMeshCache.FittedCutout(leaves, null, 1000, out float scale);
            Assert.That(scale, Is.EqualTo(1f), "a mesh that fits");
            Assert.That(cutout.PlacedTriangles, Is.EqualTo(1000));

            cutout = VgMeshCache.FittedCutout(leaves, null, 750, out scale);
            Assert.That(cutout.PlacedTriangles, Is.LessThanOrEqualTo(750));
            Assert.That(1000f / (scale / 1.2f), Is.GreaterThan(750f), "the outline before it did not fit");

            cutout = VgMeshCache.FittedCutout(leaves, null, 10, out scale);
            Assert.That(scale, Is.LessThanOrEqualTo(4f), "the loosest outline");
            Assert.That(cutout.PlacedTriangles, Is.GreaterThan(10), "a mesh that never fits");
        }

        // One card whose part has fewer triangles with a looser outline.
        private sealed class FakeLeafCutout : IVgLeafCutout
        {
            public int Triangles;

            public VgAssemblySource Cutout(object prepared, float toleranceScale)
            {
                var cutout = new VgAssemblySource { Source = new VgMeshSource { Indices = new int[3] } };
                cutout.Parts.Add(new VgAssemblyPart { Indices = new int[(int)(Triangles / toleranceScale) * 3] });
                cutout.Cards.Add(new VgAssemblyCard());
                return cutout;
            }

            public uint LeafSlots(Material[] materials) => 0u;
            public void AppendKey(ref Hash128 hash, Material[] materials, uint slots) { }
            public bool RequestInputs(Material[] materials, uint slots) => true;
            public void ReleaseInputs(Material[] materials, uint slots) { }
            public object Prepare(Mesh mesh, Material[] materials, uint slots) => null;
        }

        // A mesh with a masked material takes the finer position grid (VgMeshSettings.Masked), cached apart.
        [Test]
        public void MaskedMaterialsGetTheFinerPositionGrid()
        {
            Mesh mesh = Track(MakeGrid(Cells(), 1f, 7));
            KeepKey(mesh);
            VgMeshSource source = null;
            _keys.Add(VgMeshCache.Key(mesh, VgMeshSettings.Masked, ref source));
            Assert.That(VgMeshes.TryGet(mesh, false, out VgMeshData opaque, out string reason), Is.True, reason);
            Assert.That(VgMeshes.TryGet(mesh, true, out VgMeshData masked, out reason), Is.True, reason);
            Assert.That(masked, Is.Not.SameAs(opaque), "two variants");
            Assert.That(masked.PositionStep, Is.LessThan(opaque.PositionStep), "finer grid");
            Assert.That(masked.PositionStep, Is.LessThanOrEqualTo(VgMeshSettings.Masked.PositionPrecision));
            Assert.That(VgMeshes.TryGet(mesh, false, out VgMeshData again, out _), Is.True);
            Assert.That(again, Is.SameAs(opaque), "the opaque variant stays cached");
        }

        [Test]
        public void TheSecondLookupIsACacheHit()
        {
            Mesh mesh = Track(MakeGrid(Cells(), 1f, 1));
            KeepKey(mesh);
            int builds = VgMeshCache.BuildCount;
            Assert.That(VgMeshes.TryGet(mesh, out VgMeshData first, out string reason), Is.True, reason);
            Assert.That(VgMeshCache.BuildCount, Is.EqualTo(builds + 1), "the first lookup builds");

            Assert.That(VgMeshes.TryGet(mesh, out VgMeshData second), Is.True);
            Assert.That(second, Is.SameAs(first), "the memory cache");

            // As after a script reload: the Library file gives the data.
            VgMeshCache.ClearMemory();
            Assert.That(VgMeshes.TryGet(mesh, out VgMeshData third), Is.True);
            Assert.That(VgMeshCache.BuildCount, Is.EqualTo(builds + 1), "no build after a reload");
            Assert.That(third.SourceHash, Is.EqualTo(first.SourceHash));
        }

        [Test]
        public void AChangedMeshBuildsAgain()
        {
            Mesh mesh = Track(MakeGrid(Cells(), 1f, 2));
            KeepKey(mesh);
            Assert.That(VgMeshes.TryGet(mesh, out VgMeshData first), Is.True);
            int builds = VgMeshCache.BuildCount;

            Mesh larger = Track(MakeGrid(Cells(), 2f, 2));
            mesh.vertices = larger.vertices;
            mesh.RecalculateBounds();
            KeepKey(mesh);
            Assert.That(VgMeshes.TryGet(mesh, out VgMeshData second), Is.True);
            Assert.That(VgMeshCache.BuildCount, Is.EqualTo(builds + 1), "a new build");
            Assert.That(second.SourceHash, Is.Not.EqualTo(first.SourceHash));
            Assert.That(second.Bounds.size.x, Is.GreaterThan(first.Bounds.size.x * 1.5f), "the new shape");
        }

        [Test]
        public void TheRuleSkipsSmallSkinnedAndBlendShapeMeshes()
        {
            Mesh small = Track(MakeGrid(2, 1f, 3));
            Assert.That(VgMeshRule.Check(small), Does.Contain("triangles"), "small");
            // Stage F step 7: foliage (leaf cards, wind skeleton meshes) ignores the minimum triangle count.
            Assert.That(VgMeshRule.Check(small, true), Is.Null, "small foliage");
            var grid = new Vector2(4f, 1f);
            VgMeshSource smallSource = null;
            _keys.Add(VgMeshCache.Key(small, VgMeshRule.GetBuildSettings(false, grid), ref smallSource));
            Assert.That(VgMeshCache.TryGet(small, false, grid, out _, out string skeletonReason), Is.True, skeletonReason);
            Assert.That(VgMeshes.TryGet(small, out _, out string reason), Is.False);
            Assert.That(reason, Is.Not.Empty);

            Mesh skinned = Track(MakeGrid(Cells(), 1f, 3));
            skinned.boneWeights = Enumerable.Repeat(new BoneWeight { weight0 = 1f }, skinned.vertexCount).ToArray();
            skinned.bindposes = new[] { Matrix4x4.identity };
            Assert.That(VgMeshRule.Check(skinned), Does.Contain("skinned"));

            Mesh shapes = Track(MakeGrid(Cells(), 1f, 3));
            shapes.AddBlendShapeFrame("Up", 100f, Enumerable.Repeat(Vector3.up, shapes.vertexCount).ToArray(), null,
                null);
            Assert.That(VgMeshRule.Check(shapes), Does.Contain("blend shapes"));

            Mesh large = Track(MakeGrid(Cells(), 1f, 3));
            Assert.That(VgMeshRule.Check(large), Is.Null, "a large static mesh");
        }

        [Test]
        public void ATableGivesItsMeshes()
        {
            // The table mesh is below the rule, so only the table can give its data.
            Mesh small = Track(MakeGrid(2, 1f, 4));
            byte[] bytes = VgMeshSerializer.Write(VgMeshBuilder.Build(VgMeshSource.FromMesh(small),
                VgMeshRule.BuildSettings));
            var entries = new[] { new VgMeshTable.Entry { Mesh = small, Bytes = bytes } };
            VgMeshes.Register(entries);
            VgMeshes.Register(entries);
            try
            {
                Assert.That(VgMeshes.TryGet(small, out VgMeshData data, out string reason), Is.True, reason);
                Assert.That(VgMeshSerializer.Write(data), Is.EqualTo(bytes));
                VgMeshes.Unregister(entries);
                Assert.That(VgMeshes.TryGet(small, out _), Is.True, "the second table keeps the data");
            }
            finally
            {
                VgMeshes.Unregister(entries);
            }
            Assert.That(VgMeshes.TryGet(small, out _), Is.False, "no table, below the rule");
        }

        [Test]
        public void TheBuildCollectsLod0MeshesWithVirtualGeometryMaterials()
        {
            // URP Lit passes (with a GBuffer pass) and a VgResolve pass.
            var shader = Shader.Find("Hidden/Looga/VG Test Instance");
            Assert.That(shader, Is.Not.Null);
            Material virtualMaterial = Track(new Material(shader) { name = "VG" });
            Material meshMaterial = Track(new Material(Shader.Find("Hidden/InternalErrorShader")) { name = "Mesh" });

            var root = Track(new GameObject("VG collect test"));
            GameObject lod0 = AddRenderer(root, "LOD0", 5, virtualMaterial);
            GameObject lod1 = AddRenderer(root, "LOD1", 6, virtualMaterial);
            root.AddComponent<LODGroup>().SetLODs(new[]
            {
                new LOD(0.5f, new[] { lod0.GetComponent<Renderer>() }),
                new LOD(0.1f, new[] { lod1.GetComponent<Renderer>() })
            });
            AddRenderer(root, "Mesh material", 7, meshMaterial);
            GameObject generated = AddRenderer(root, "Generated", 8, virtualMaterial);
            generated.GetComponent<MeshFilter>().sharedMesh.hideFlags = HideFlags.DontSave;

            VgMeshTableContent content = VgMeshTableBuild.Collect(new[] { root });
            Assert.That(content.Entries.Select(entry => entry.Mesh.name), Is.EqualTo(new[] { "LOD0" }));
            Assert.That(content.Bytes, Is.EqualTo(content.Entries[0].Bytes.Length));
            VgMeshTableContent again = VgMeshTableBuild.Collect(new[] { root });
            Assert.That(again.Built, Is.EqualTo(0), "cache hit");
            Assert.That(again.Entries[0].Bytes, Is.EqualTo(content.Entries[0].Bytes), "the same bytes");
        }

        #region Helpers
        private T Track<T>(T item) where T : Object
        {
            _created.Add(item);
            return item;
        }

        // The cache file of the mesh in its current state is deleted at the end of the test.
        private void KeepKey(Mesh mesh)
        {
            VgMeshSource source = null;
            _keys.Add(VgMeshCache.Key(mesh, ref source));
        }

        private GameObject AddRenderer(GameObject root, string name, int seed, Material material)
        {
            var child = new GameObject(name);
            child.transform.SetParent(root.transform);
            Mesh mesh = Track(MakeGrid(Cells(), 1f, seed));
            mesh.name = name;
            KeepKey(mesh);
            child.AddComponent<MeshFilter>().sharedMesh = mesh;
            child.AddComponent<MeshRenderer>().sharedMaterial = material;
            return child;
        }

        // Enough cells for the minimum triangle count of the project rule (two triangles for each cell).
        internal static int Cells()
        {
            return Mathf.CeilToInt(Mathf.Sqrt(VgMeshRule.instance.MinimumTriangles / 2f)) + 2;
        }

        /// <summary>A height grid with a seeded relief, so the simplifier has work on every level.</summary>
        internal static Mesh MakeGrid(int cells, float scale, int seed)
        {
            BuildGrid(cells, scale, seed, out Vector3[] positions, out Vector2[] uvs, out int[] indices);
            var mesh = new Mesh { name = "VG cache test", vertices = positions, uv = uvs, triangles = indices };
            mesh.RecalculateNormals();
            mesh.RecalculateBounds();
            return mesh;
        }

        /// <summary>The same grid as an OBJ file.</summary>
        internal static string MakeGridObj(int cells, float scale, int seed)
        {
            BuildGrid(cells, scale, seed, out Vector3[] positions, out Vector2[] uvs, out int[] indices);
            var text = new StringBuilder();
            CultureInfo culture = CultureInfo.InvariantCulture;
            foreach (Vector3 position in positions)
            {
                text.Append("v ").Append(position.x.ToString("R", culture)).Append(' ')
                    .Append(position.y.ToString("R", culture)).Append(' ').Append(position.z.ToString("R", culture))
                    .Append('\n');
            }
            foreach (Vector2 uv in uvs)
            {
                text.Append("vt ").Append(uv.x.ToString("R", culture)).Append(' ').Append(uv.y.ToString("R", culture))
                    .Append('\n');
            }
            // Up normals, so the importer does not warn about missing normals.
            text.Append("vn 0 1 0").Append('\n');
            for (int index = 0; index < indices.Length; index += 3)
            {
                text.Append("f");
                for (int corner = 0; corner < 3; corner++)
                {
                    int vertex = indices[index + corner] + 1;
                    text.Append(' ').Append(vertex).Append('/').Append(vertex).Append("/1");
                }
                text.Append('\n');
            }
            return text.ToString();
        }

        private static void BuildGrid(int cells, float scale, int seed, out Vector3[] positions, out Vector2[] uvs,
            out int[] indices)
        {
            int side = cells + 1;
            positions = new Vector3[side * side];
            uvs = new Vector2[positions.Length];
            for (int z = 0; z < side; z++)
            {
                for (int x = 0; x < side; x++)
                {
                    float height = 0.15f * Mathf.Sin(x * 0.7f + seed) * Mathf.Cos(z * 0.45f + seed * 0.3f);
                    positions[z * side + x] = new Vector3(x, height, z) * (scale / cells);
                    uvs[z * side + x] = new Vector2(x, z) / cells;
                }
            }
            indices = new int[cells * cells * 6];
            int next = 0;
            for (int z = 0; z < cells; z++)
            {
                for (int x = 0; x < cells; x++)
                {
                    int corner = z * side + x;
                    indices[next++] = corner;
                    indices[next++] = corner + side;
                    indices[next++] = corner + 1;
                    indices[next++] = corner + 1;
                    indices[next++] = corner + side;
                    indices[next++] = corner + side + 1;
                }
            }
        }
        #endregion
    }
}
