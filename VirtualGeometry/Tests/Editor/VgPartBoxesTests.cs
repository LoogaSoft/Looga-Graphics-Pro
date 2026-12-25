using NUnit.Framework;
using UnityEngine;

namespace LoogaSoft.VirtualGeometry.Tests
{
    // The material boxes of large meshes (VgPartBoxes), which the texture streaming measures.
    public sealed class VgPartBoxesTests
    {
        [Test]
        public void Create_TrunkAndCrown_KeepsTheMaterialsApart()
        {
            VgMeshData data = CreateData(10f);

            VgPartBoxes boxes = VgPartBoxes.Create(data);

            Assert.That(boxes, Is.Not.Null);
            // The camera stands 1 m beside the trunk, under the crown: inside the box of the mesh.
            var camera = new Vector3(1.5f, 1f, 0f);
            Assert.That(Nearest(boxes, 0, camera), Is.EqualTo(1f).Within(0.001f));
            Assert.That(Nearest(boxes, 1, camera), Is.EqualTo(8f).Within(0.001f));
        }

        [Test]
        public void Create_AllClusters_LieInABoxOfTheirMaterial()
        {
            VgMeshData data = CreateData(10f);

            VgPartBoxes boxes = VgPartBoxes.Create(data);

            foreach (VgCluster cluster in data.Clusters)
            {
                for (int slot = 0; slot < data.MaterialCount; slot++)
                {
                    if ((cluster.MaterialMask >> slot & 1u) == 0u || cluster.LevelIndex != 0) continue;

                    bool inside = false;
                    foreach ((int material, Bounds box) in boxes.Boxes)
                    {
                        Bounds grown = box;
                        grown.Expand(0.001f);
                        inside |= material == slot && grown.Contains(cluster.BoxCenter - cluster.BoxExtent) &&
                            grown.Contains(cluster.BoxCenter + cluster.BoxExtent);
                    }
                    Assert.That(inside, Is.True, $"slot {slot} at {cluster.BoxCenter}");
                }
            }
        }

        [Test]
        public void Create_SmallMesh_HasNoBoxes()
        {
            Assert.That(VgPartBoxes.Create(CreateData(0.5f)), Is.Null);
        }

        [Test]
        public void Create_SlotWithoutSourceClusters_HasNoBoxes()
        {
            VgMeshData data = CreateData(10f);
            data.MaterialCount = 3;

            Assert.That(VgPartBoxes.Create(data), Is.Null);
        }

        // A trunk (slot 0) of 1 m by 1 m and a crown (slot 1) in the top fifth of the height.
        private static VgMeshData CreateData(float height)
        {
            float half = height * 0.05f;
            var clusters = new VgCluster[30];
            for (int index = 0; index < 10; index++)
            {
                clusters[index] = Cluster(new Vector3(0f, (index + 0.5f) * height * 0.1f, 0f), half, 1u, 0u);
            }
            for (int index = 0; index < 20; index++)
            {
                float angle = index * Mathf.PI * 0.1f;
                var center = new Vector3(Mathf.Cos(angle) * height * 0.4f, height * 0.95f, Mathf.Sin(angle) * height * 0.4f);
                clusters[10 + index] = Cluster(center, half, 2u, 0u);
            }
            // A crown cluster above the camera, and a coarse cluster that does not count.
            clusters[10] = Cluster(new Vector3(height * 0.15f, height * 0.95f, 0f), half, 2u, 0u);
            clusters[29] = Cluster(new Vector3(0f, height * 0.5f, 0f), height * 0.5f, 3u, 1u);
            var bounds = new Bounds(new Vector3(0f, height * 0.5f, 0f), new Vector3(height, height, height));
            return new VgMeshData { MaterialCount = 2, Bounds = bounds, Clusters = clusters };
        }

        private static VgCluster Cluster(Vector3 center, float half, uint materials, uint level)
        {
            return new VgCluster
            {
                BoxCenter = center, BoxExtent = Vector3.one * half, MaterialMask = materials, Level = level,
                TriangleCount = 1u
            };
        }

        private static float Nearest(VgPartBoxes boxes, int slot, Vector3 position)
        {
            float nearest = float.MaxValue;
            foreach ((int material, Bounds box) in boxes.Boxes)
            {
                if (material == slot) nearest = Mathf.Min(nearest, Mathf.Sqrt(box.SqrDistance(position)));
            }
            return nearest;
        }
    }
}
