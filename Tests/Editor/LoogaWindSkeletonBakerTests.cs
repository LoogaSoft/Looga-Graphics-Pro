using System.Collections.Generic;
using LoogaSoft.Lighting.Editor;
using NUnit.Framework;
using UnityEngine;

namespace LoogaSoft.Lighting.Tests
{
    public sealed class LoogaWindSkeletonBakerTests
    {
        [Test]
        public void MixedSubmeshSortsLeafSheetsFromStemTubes()
        {
            var positions = new List<Vector3>();
            var triangles = new List<int>();
            AddTube(positions, triangles);
            int leafStart = positions.Count;
            AddQuad(positions, triangles, new Vector3(0.05f, 0.9f, 0), new Vector3(0.3f, 0.95f, 0.1f));
            Mesh mesh = CreateMesh(positions, triangles);
            try
            {
                LoogaWindSkeletonBaker.Skeleton skeleton = LoogaWindSkeletonBaker.Bake(mesh,
                    new[] { LoogaWindSkeletonBaker.SubmeshKind.Mixed });

                LoogaWindSkeletonBaker.Element leaf = skeleton.Elements[skeleton.VertexElements[leafStart]];
                Assert.IsTrue(leaf.IsLeaf, "The quad faces one way, so it is a leaf.");
                Assert.IsFalse(skeleton.Elements[leaf.Parent].IsLeaf, "The leaf hangs on the stem.");
                for (int v = 0; v < leafStart; v++)
                {
                    Assert.IsFalse(skeleton.Elements[skeleton.VertexElements[v]].IsLeaf, "The tube is bark.");
                }

                LoogaWindSkeletonBaker.Skeleton riding = LoogaWindSkeletonBaker.Bake(mesh,
                    new[] { LoogaWindSkeletonBaker.SubmeshKind.Mixed }, 0.5f);
                Assert.IsFalse(riding.Elements[riding.VertexElements[leafStart]].IsLeaf,
                    "A leaf shorter than the minimum length rides its stem element.");

                LoogaWindSkeletonBaker.Skeleton flat = LoogaWindSkeletonBaker.Bake(mesh,
                    new[] { LoogaWindSkeletonBaker.SubmeshKind.Mixed }, 0, 0);
                foreach (LoogaWindSkeletonBaker.Element element in flat.Elements)
                {
                    Assert.AreEqual(0, element.Level, "With the deepest level 0, every part joins a root.");
                }
            }
            finally
            {
                Object.DestroyImmediate(mesh);
            }
        }

        [Test]
        public void HangingPlantTurnsAtItsTop()
        {
            var positions = new List<Vector3>();
            var triangles = new List<int>();
            AddQuad(positions, triangles, new Vector3(-0.1f, -0.1f, 0), new Vector3(0.1f, 0.05f, 0.1f));
            AddQuad(positions, triangles, new Vector3(-0.1f, -4f, 0), new Vector3(0.1f, -3.5f, 0.1f));
            Mesh mesh = CreateMesh(positions, triangles);
            try
            {
                LoogaWindSkeletonBaker.Skeleton skeleton = LoogaWindSkeletonBaker.BakeHanging(mesh, 4);

                Assert.AreEqual(4, skeleton.Elements.Count);
                Assert.AreEqual(Vector3.zero, skeleton.Elements[0].Pivot, "The plant stays attached at its origin.");
                for (int link = 0; link < 4; link++)
                {
                    Assert.AreEqual(link, skeleton.Elements[link].Level);
                    Assert.AreEqual(Mathf.Max(link - 1, 0), skeleton.Elements[link].Parent);
                    Assert.AreEqual(1f, skeleton.Elements[link].Length, 0.0001f);
                }
                Assert.AreEqual(0, skeleton.VertexElements[0], "The top is on the first link.");
                Assert.AreEqual(3, skeleton.VertexElements[4], "The lowest vertex is on the last link.");
            }
            finally
            {
                Object.DestroyImmediate(mesh);
            }
        }

        [Test]
        public void PlantWithoutBarkTurnsEachLeafAtItsBase()
        {
            var positions = new List<Vector3>();
            var triangles = new List<int>();
            AddQuad(positions, triangles, new Vector3(0.02f, 0, 0), new Vector3(0.5f, 0.1f, 0.1f));
            AddQuad(positions, triangles, new Vector3(-0.5f, 0, 0), new Vector3(-0.02f, 0.1f, 0.1f));
            Mesh mesh = CreateMesh(positions, triangles);
            try
            {
                LoogaWindSkeletonBaker.Skeleton skeleton = LoogaWindSkeletonBaker.Bake(mesh,
                    new[] { LoogaWindSkeletonBaker.SubmeshKind.Mixed });

                Assert.AreEqual(2, skeleton.Elements.Count, "Each leaf is a root element, as a Pivot Painter frond.");
                for (int element = 0; element < 2; element++)
                {
                    LoogaWindSkeletonBaker.Element leaf = skeleton.Elements[element];
                    Assert.IsTrue(leaf.IsLeaf);
                    Assert.AreEqual(element, leaf.Parent);
                    Assert.AreEqual(0, leaf.Level);
                    Assert.Less(Mathf.Abs(leaf.Pivot.x), 0.03f, "The leaf turns at its end near the plant center.");
                }
                Assert.AreNotEqual(skeleton.VertexElements[0], skeleton.VertexElements[4], "Each leaf has its own element.");
                Texture2D texture = LoogaWindSkeletonBaker.CreateTexture(skeleton.Elements, "Fern");
                try
                {
                    Assert.AreNotEqual(texture.GetPixel(0, 2).g, texture.GetPixel(1, 2).g, "The fronds sway on their own.");
                }
                finally
                {
                    Object.DestroyImmediate(texture);
                }
            }
            finally
            {
                Object.DestroyImmediate(mesh);
            }
        }

        [Test]
        public void JoinFloatingLeavesHangsAPetalOnItsFlatStem()
        {
            var positions = new List<Vector3>();
            var triangles = new List<int>();
            AddStrip(positions, triangles);
            int petalStart = positions.Count;
            AddQuad(positions, triangles, new Vector3(0.01f, 0.9f, -0.05f), new Vector3(0.3f, 0.95f, 0.05f));
            Mesh mesh = CreateMesh(positions, triangles);
            var kinds = new[] { LoogaWindSkeletonBaker.SubmeshKind.Mixed };
            try
            {
                LoogaWindSkeletonBaker.Skeleton roots = LoogaWindSkeletonBaker.Bake(mesh, kinds);
                int rootPetal = roots.VertexElements[petalStart];
                Assert.AreEqual(rootPetal, roots.Elements[rootPetal].Parent, "Off: the flat stem and the petal are roots.");

                LoogaWindSkeletonBaker.Skeleton joined = LoogaWindSkeletonBaker.Bake(mesh, kinds, 0f,
                    LoogaWindSkeletonBaker.MaxLevel, joinFloatingLeaves: true);
                int stem = joined.VertexElements[0];
                int petal = joined.VertexElements[petalStart];
                Assert.AreNotEqual(stem, petal, "The petal keeps an element of its own.");
                Assert.AreEqual(stem, joined.Elements[petal].Parent, "The petal hangs on the stem it touches.");
                Assert.AreEqual(1, joined.Elements[petal].Level);

                LoogaWindSkeletonBaker.Skeleton riding = LoogaWindSkeletonBaker.Bake(mesh, kinds, 0.5f,
                    LoogaWindSkeletonBaker.MaxLevel, joinFloatingLeaves: true);
                Assert.AreEqual(riding.VertexElements[0], riding.VertexElements[petalStart],
                    "A petal shorter than the minimum length rides its stem element.");
            }
            finally
            {
                Object.DestroyImmediate(mesh);
            }
        }

        // A flat vertical card from y = 0 to y = 1, 2 cm wide, facing +Z: a stem without bark geometry.
        private static void AddStrip(List<Vector3> positions, List<int> triangles)
        {
            const int rows = 11;
            int start = positions.Count;
            for (int row = 0; row < rows; row++)
            {
                positions.Add(new Vector3(-0.01f, row * 0.1f, 0f));
                positions.Add(new Vector3(0.01f, row * 0.1f, 0f));
            }
            for (int row = 0; row < rows - 1; row++)
            {
                int a = start + row * 2;
                triangles.AddRange(new[] { a, a + 1, a + 2, a + 1, a + 3, a + 2 });
            }
        }

        // An open square tube from y = 0 to y = 1, 2 cm wide: its side normals cancel.
        private static void AddTube(List<Vector3> positions, List<int> triangles)
        {
            const int rings = 11;
            const float half = 0.01f;
            var corners = new[] { new Vector2(-half, -half), new Vector2(half, -half), new Vector2(half, half), new Vector2(-half, half) };
            for (int ring = 0; ring < rings; ring++)
            {
                foreach (Vector2 corner in corners) positions.Add(new Vector3(corner.x, ring * 0.1f, corner.y));
            }
            for (int ring = 0; ring < rings - 1; ring++)
            {
                for (int side = 0; side < 4; side++)
                {
                    int a = ring * 4 + side, b = ring * 4 + (side + 1) % 4;
                    triangles.AddRange(new[] { a, a + 4, b, b, a + 4, b + 4 });
                }
            }
        }

        // A quad from min to max, facing up.
        private static void AddQuad(List<Vector3> positions, List<int> triangles, Vector3 min, Vector3 max)
        {
            int start = positions.Count;
            positions.Add(new Vector3(min.x, min.y, min.z));
            positions.Add(new Vector3(max.x, max.y, min.z));
            positions.Add(new Vector3(max.x, max.y, max.z));
            positions.Add(new Vector3(min.x, min.y, max.z));
            triangles.AddRange(new[] { start, start + 2, start + 1, start, start + 3, start + 2 });
        }

        private static Mesh CreateMesh(List<Vector3> positions, List<int> triangles)
        {
            var mesh = new Mesh();
            mesh.SetVertices(positions);
            mesh.SetTriangles(triangles, 0);
            return mesh;
        }
    }
}
