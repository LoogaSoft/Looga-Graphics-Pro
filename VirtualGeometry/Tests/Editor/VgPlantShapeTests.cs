using System.Collections.Generic;
using LoogaSoft.Instancing;
using NUnit.Framework;
using UnityEngine;

namespace LoogaSoft.VirtualGeometry.Tests
{
    // The setting Coarse Plant Shapes of the project rule and the prototypes that already have data.
    public sealed class VgPlantShapeTests
    {
        private readonly List<Object> _objects = new();
        private bool _previousRule;
        private bool _previousShapes;

        #region Setup
        [SetUp]
        public void SetUp()
        {
            _previousRule = VgMeshRule.instance.Enabled;
            _previousShapes = VgMeshRule.instance.CoarsePlantShapes;
            VgMeshRule.instance.Enabled = true;
        }

        [TearDown]
        public void TearDown()
        {
            VgMeshRule.instance.CoarsePlantShapes = _previousShapes;
            VgMeshRule.instance.Enabled = _previousRule;
            foreach (Object item in _objects)
            {
                if (item) Object.DestroyImmediate(item);
            }
            _objects.Clear();
        }
        #endregion

        #region Tests
        [Test]
        public void ALoadedPlantTakesTheDataOfTheChangedSetting()
        {
            InstancePrototype small = MakePlant(0.5f);
            InstancePrototype large = MakePlant(4f);
            InstancePrototype copy = small.WithLodBias(small.LodBias);
            Hash128 first = Hash(small);
            Hash128 firstLarge = Hash(large);

            VgMeshRule.instance.CoarsePlantShapes = !_previousShapes;
            Assert.That(Hash(small), Is.EqualTo(first), "a prototype changes only when its renderer asks");
            small.UpdateVirtualGeometry();
            large.UpdateVirtualGeometry();
            copy.UpdateVirtualGeometry();
            Assert.That(Hash(small), Is.Not.EqualTo(first), "a small plant has the other data");
            Assert.That(Hash(copy), Is.EqualTo(Hash(small)), "a copy has the same data");
            Assert.That(Hash(large), Is.EqualTo(firstLarge), "a large plant keeps its data");

            InstancePrototype.VirtualGeometryPart[] parts = small.VirtualGeometry;
            small.UpdateVirtualGeometry();
            Assert.That(small.VirtualGeometry, Is.SameAs(parts), "no change without a new setting");

            VgMeshRule.instance.CoarsePlantShapes = _previousShapes;
            small.UpdateVirtualGeometry();
            Assert.That(Hash(small), Is.EqualTo(first), "the first data comes back");
        }
        #endregion

        #region Helpers
        private static Hash128 Hash(InstancePrototype prototype)
        {
            return prototype.VirtualGeometry[0].Mesh.SourceHash;
        }

        // A still plant with a masked material. Without an alpha texture the data builds at once, not in the queue.
        private InstancePrototype MakePlant(float size)
        {
            Shader shader = Shader.Find("LoogaSoft/Bark");
            if (shader == null) Assert.Ignore("The Looga bark shader is not in this project.");

            Material material = Track(new Material(shader));
            material.SetFloat("_AlphaClip", 1f);
            material.SetVector("_WindParams", new Vector4(0f, 1.5f, 1f, 0f));
            material.SetVector("_BranchWind", new Vector4(0f, 2f, 1.5f, 0f));
            material.SetVector("_LeafWind", new Vector4(0f, 5f, 0f, 0f));
            Assert.That(VgMaterials.IsMasked(material), Is.True, "a masked material");
            GameObject root = Track(new GameObject("Plant"));
            root.AddComponent<MeshFilter>().sharedMesh =
                Track(VgMeshCacheTests.MakeGrid(VgMeshCacheTests.Cells(), size, 31));
            root.AddComponent<MeshRenderer>().sharedMaterial = material;
            InstancePrototype prototype = InstancePrototype.FromPrefab(root);
            Assert.That(prototype.UsesVirtualGeometry, Is.True, prototype.VirtualGeometryIssue);
            return prototype;
        }

        private T Track<T>(T item) where T : Object
        {
            _objects.Add(item);
            return item;
        }
        #endregion
    }
}
