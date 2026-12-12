using System.Collections.Generic;
using LoogaSoft.VirtualGeometry.Editor;
using NUnit.Framework;
using UnityEngine;

namespace LoogaSoft.VirtualGeometry.Tests
{
    public sealed class VgLeafCutoutTests
    {
        private const int Size = 64;

        #region Tests
        [Test]
        public void OutlineOfADiscWithAHoleKeepsItsArea()
        {
            VgLeafMask mask = Disc(20f, 6f);
            // The mask repeats. The hypotenuse (x + y = 96 texels) is past the disc (x + y <= 92.3) and before the discs of
            // the next tiles (x + y >= 99.7).
            List<VgLeafPolygon> polygons = VgLeafOutline.Trace(mask, 0.5f, Vector2.zero, new Vector2(1.5f, 0f),
                new Vector2(0f, 1.5f), 0.5f, 4f);
            Assert.That(polygons.Count, Is.EqualTo(1), "one outline");
            Assert.That(polygons[0].Holes.Count, Is.EqualTo(1), "one hole");
            float expected = Mathf.PI * (20f * 20f - 6f * 6f);
            Assert.That(Area(polygons), Is.EqualTo(expected).Within(expected * 0.03f), "outline area");
            Assert.That(TriangulatedArea(polygons), Is.EqualTo(Area(polygons)).Within(expected * 0.001f),
                "triangulation keeps the area");
        }

        [Test]
        public void TriangleWindingDoesNotChangeTheOutline()
        {
            VgLeafMask mask = Disc(20f, 0f);
            var a = new Vector2(0.2f, 0.25f);
            var b = new Vector2(0.85f, 0.3f);
            var c = new Vector2(0.45f, 0.9f);
            float counterclockwise = Area(VgLeafOutline.Trace(mask, 0.5f, a, b, c, 0.5f, 4f));
            float clockwise = Area(VgLeafOutline.Trace(mask, 0.5f, a, c, b, 0.5f, 4f));
            Assert.That(counterclockwise, Is.GreaterThan(100f));
            Assert.That(clockwise, Is.EqualTo(counterclockwise).Within(0.01f));
            Assert.That(VgLeafOutline.AlphaArea(mask, 0.5f, a, c, b), Is.EqualTo(VgLeafOutline.AlphaArea(mask, 0.5f, a, b, c)));
        }

        [Test]
        public void TwoTrianglesOfAFullCardCoverTheCardAndMeetAtTheDiagonal()
        {
            var alpha = new byte[Size * Size];
            for (int index = 0; index < alpha.Length; index++)
            {
                alpha[index] = 255;
            }
            var mask = new VgLeafMask(Size, Size, alpha);
            var p0 = new Vector2(0.1f, 0.1f);
            var p1 = new Vector2(0.9f, 0.1f);
            var p2 = new Vector2(0.9f, 0.9f);
            var p3 = new Vector2(0.1f, 0.9f);
            float first = Area(VgLeafOutline.Trace(mask, 0.5f, p0, p1, p2, 0.25f, 1f));
            float second = Area(VgLeafOutline.Trace(mask, 0.5f, p0, p2, p3, 0.25f, 1f));
            float half = 0.8f * 0.8f * Size * Size * 0.5f;
            Assert.That(first, Is.EqualTo(half).Within(half * 0.01f), "first triangle");
            Assert.That(second, Is.EqualTo(half).Within(half * 0.01f), "second triangle");
        }

        [Test]
        public void SharedCardEdgesHaveTheSameVerticesInBothTriangles()
        {
            var p0 = new Vector2(0.1f, 0.1f);
            var p1 = new Vector2(0.9f, 0.15f);
            var p2 = new Vector2(0.85f, 0.9f);
            var p3 = new Vector2(0.1f, 0.9f);
            // A full card: the shared diagonal has its two corners only, in both triangles (no T-junction, no cut
            // corner).
            var full = new byte[Size * Size];
            for (int index = 0; index < full.Length; index++)
            {
                full[index] = 255;
            }
            var fullMask = new VgLeafMask(Size, Size, full);
            List<Vector2> first = EdgePoints(VgLeafOutline.Trace(fullMask, 0.5f, p0, p1, p2, 2f, 1f), p0, p2);
            List<Vector2> second = EdgePoints(VgLeafOutline.Trace(fullMask, 0.5f, p0, p2, p3, 2f, 1f), p0, p2);
            AssertCorners(first, p0, p2, "first triangle");
            AssertCorners(second, p0, p2, "second triangle");
            // A leaf across the diagonal: both triangles end their edge run near the same two crossings.
            VgLeafMask disc = Disc(20f, 0f);
            first = EdgePoints(VgLeafOutline.Trace(disc, 0.5f, p0, p1, p2, 2f, 1f), p0, p2);
            second = EdgePoints(VgLeafOutline.Trace(disc, 0.5f, p0, p2, p3, 2f, 1f), p0, p2);
            Assert.That(first.Count, Is.EqualTo(2), "first triangle: two crossings");
            Assert.That(second.Count, Is.EqualTo(2), "second triangle: two crossings");
            foreach (Vector2 point in first)
            {
                float nearest = Mathf.Min((point - second[0]).magnitude, (point - second[1]).magnitude) * Size;
                Assert.That(nearest, Is.LessThan(1.5f), "the same crossing within a texel and a half");
            }
        }

        [Test]
        public void RepeatedFootprintsShareOnePartAndCardsKeepTheirTriangles()
        {
            Shader shader = Shader.Find("LoogaSoft/Foliage");
            if (shader == null) Assert.Ignore("LoogaSoft/Foliage is not in the project.");

            var texture = new Texture2D(Size, Size, TextureFormat.RGBA32, false, true);
            var material = new Material(shader);
            Mesh mesh = null;
            try
            {
                var pixels = new Color32[Size * Size];
                for (int y = 0; y < Size; y++)
                {
                    for (int x = 0; x < Size; x++)
                    {
                        bool leaf = new Vector2(x - 32f, y - 32f).magnitude < 20f;
                        pixels[x + Size * y] = new Color32(40, 120, 30, (byte)(leaf ? 255 : 0));
                    }
                }
                texture.SetPixels32(pixels);
                texture.Apply(false);
                material.SetTexture("_BaseMap", texture);
                material.SetFloat("_AlphaClip", 1f);
                material.SetFloat("_Cutoff", 0.5f);
                // Two cards with the same UVs (one footprint pair) and one card with other UVs.
                mesh = Cards(new[] { Vector3.zero, new Vector3(2f, 0f, 0f), new Vector3(0f, 0f, 3f) },
                    new[] { Vector2.zero, Vector2.zero, new Vector2(0.5f, 0f) });
                VgAssemblySource assembly = VgLeafCutout.Build(mesh, new[] { material }, 1f / 64f, 2f);
                Assert.That(assembly.Cards.Count, Is.EqualTo(6), "every card triangle is a card");
                Assert.That(assembly.Parts.Count, Is.EqualTo(4), "two footprints for the shared cards, two for the other");
                Assert.That(assembly.Cards[0].Part, Is.EqualTo(assembly.Cards[2].Part), "first triangles share a part");
                Assert.That(assembly.Cards[1].Part, Is.EqualTo(assembly.Cards[3].Part), "second triangles share a part");
                foreach (VgAssemblyPart part in assembly.Parts)
                {
                    foreach (Vector2 weights in part.Weights)
                    {
                        Assert.That(weights.x >= 0f && weights.y >= 0f && weights.x + weights.y <= 1.0001f,
                            "weights inside the card");
                    }
                }
                // The disc covers the same area under the first card's two triangles as the alpha.
                float uvArea = PartUvArea(assembly.Parts[assembly.Cards[0].Part]) +
                    PartUvArea(assembly.Parts[assembly.Cards[1].Part]);
                float expected = Mathf.PI * 20f * 20f / (Size * Size);
                Assert.That(uvArea, Is.EqualTo(expected).Within(expected * 0.05f), "leaf area in UV");
            }
            finally
            {
                Object.DestroyImmediate(material);
                Object.DestroyImmediate(texture);
                if (mesh != null) Object.DestroyImmediate(mesh);
            }
        }
        #endregion

        #region Helpers
        // A mask with a disc of the given radius around the center, and an empty hole of the inner radius.
        private static VgLeafMask Disc(float radius, float hole)
        {
            var alpha = new byte[Size * Size];
            for (int y = 0; y < Size; y++)
            {
                for (int x = 0; x < Size; x++)
                {
                    float distance = new Vector2(x - 32f, y - 32f).magnitude;
                    alpha[x + Size * y] = (byte)(distance < radius && distance >= hole ? 255 : 0);
                }
            }
            return new VgLeafMask(Size, Size, alpha);
        }

        // The area of polygons in square texels (outlines minus holes).
        private static float Area(List<VgLeafPolygon> polygons)
        {
            float area = 0f;
            foreach (VgLeafPolygon polygon in polygons)
            {
                area += VgLeafOutline.SignedArea(polygon.Outer);
                foreach (List<Vector2> hole in polygon.Holes)
                {
                    area -= Mathf.Abs(VgLeafOutline.SignedArea(hole));
                }
            }
            return area * Size * Size;
        }

        private static void AssertCorners(List<Vector2> points, Vector2 a, Vector2 b, string message)
        {
            Assert.That(points.Count, Is.EqualTo(2), message + ": the two corners only");
            Assert.That(Mathf.Min((points[0] - a).magnitude, (points[1] - a).magnitude), Is.LessThan(1e-5f),
                message + ": first corner");
            Assert.That(Mathf.Min((points[0] - b).magnitude, (points[1] - b).magnitude), Is.LessThan(1e-5f),
                message + ": second corner");
        }

        // The outline points (UV) on the segment from a to b, within 1e-5 of its line.
        private static List<Vector2> EdgePoints(List<VgLeafPolygon> polygons, Vector2 a, Vector2 b)
        {
            var points = new List<Vector2>();
            Vector2 edge = b - a;
            foreach (VgLeafPolygon polygon in polygons)
            {
                foreach (Vector2 point in polygon.Outer)
                {
                    Vector2 offset = point - a;
                    float along = Vector2.Dot(offset, edge) / edge.sqrMagnitude;
                    float across = Mathf.Abs(offset.x * edge.y - offset.y * edge.x) / edge.magnitude;
                    if (across < 1e-5f && along >= -1e-5f && along <= 1f + 1e-5f) points.Add(point);
                }
            }
            return points;
        }

        private static float TriangulatedArea(List<VgLeafPolygon> polygons)
        {
            var points = new List<Vector2>();
            var indices = new List<int>();
            foreach (VgLeafPolygon polygon in polygons)
            {
                VgPolygonTriangulator.Triangulate(polygon.Outer, polygon.Holes, points, indices);
            }
            float area = 0f;
            for (int index = 0; index < indices.Count; index += 3)
            {
                Vector2 a = points[indices[index]];
                Vector2 b = points[indices[index + 1]];
                Vector2 c = points[indices[index + 2]];
                area += ((b.x - a.x) * (c.y - a.y) - (b.y - a.y) * (c.x - a.x)) * 0.5f;
            }
            return area * Size * Size;
        }

        private static float PartUvArea(VgAssemblyPart part)
        {
            float area = 0f;
            for (int index = 0; index < part.Indices.Length; index += 3)
            {
                Vector2 a = part.Uv0[part.Indices[index]];
                Vector2 b = part.Uv0[part.Indices[index + 1]];
                Vector2 c = part.Uv0[part.Indices[index + 2]];
                area += Mathf.Abs((b.x - a.x) * (c.y - a.y) - (b.y - a.y) * (c.x - a.x)) * 0.5f;
            }
            return area;
        }

        // Unit quads (two triangles each) at the given positions with the given UV origins (UV size 1 x 1 / 2).
        private static Mesh Cards(Vector3[] origins, Vector2[] uvOrigins)
        {
            var vertices = new List<Vector3>();
            var uvs = new List<Vector2>();
            var indices = new List<int>();
            for (int card = 0; card < origins.Length; card++)
            {
                int first = vertices.Count;
                vertices.Add(origins[card]);
                vertices.Add(origins[card] + Vector3.right);
                vertices.Add(origins[card] + Vector3.right + Vector3.up);
                vertices.Add(origins[card] + Vector3.up);
                Vector2 uv = uvOrigins[card];
                float width = card == 2 ? 0.5f : 1f;
                uvs.Add(uv);
                uvs.Add(uv + new Vector2(width, 0f));
                uvs.Add(uv + new Vector2(width, 1f));
                uvs.Add(uv + new Vector2(0f, 1f));
                indices.AddRange(new[] { first, first + 1, first + 2, first, first + 2, first + 3 });
            }
            var mesh = new Mesh { name = "VgLeafCutoutTests cards" };
            mesh.SetVertices(vertices);
            mesh.SetUVs(0, uvs);
            mesh.SetTriangles(indices, 0);
            mesh.RecalculateNormals();
            return mesh;
        }
        #endregion
    }
}
