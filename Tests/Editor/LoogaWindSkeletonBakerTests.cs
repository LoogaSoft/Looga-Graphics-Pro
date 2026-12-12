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
