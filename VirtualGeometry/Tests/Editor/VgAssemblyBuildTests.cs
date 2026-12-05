using System.Collections.Generic;
using LoogaSoft.VirtualGeometry.Editor;
using NUnit.Framework;
using UnityEngine;

namespace LoogaSoft.VirtualGeometry.Tests
{
    public sealed class VgAssemblyBuildTests
    {
        private const int Cards = 12;

        // A part ends in a few triangles (the area-preserving part levels end when they make no progress).
        private const int MostRootTriangles = 4;

        #region Tests
        [Test]
        public void FlattenPlacesEachCardsPartAsPlainTriangles()
        {
            // Two source triangles: triangle 0 a card, triangle 1 plain (slot 0). The part is two triangles in the card
            // plane with its own UV0 and slot 1.
            var source = new VgMeshSource
            {
                Positions = new[]
                {
                    new Vector3(0f, 0f, 0f), new Vector3(2f, 0f, 0f), new Vector3(0f, 2f, 0f), new Vector3(5f, 0f, 0f),
                    new Vector3(6f, 0f, 0f), new Vector3(5f, 1f, 0f)
                },
                Normals = new Vector4[6],
                Indices = new[] { 0, 1, 2, 3, 4, 5 },
                TriangleMaterials = new[] { 1, 0 },
                MaterialCount = 2
            };
            source.Uvs[0] = new Vector4[6];
            source.UvComponents[0] = 2;
            for (int vertex = 0; vertex < 6; vertex++)
            {
                source.Normals[vertex] = new Vector4(0f, 0f, 1f, 1f);
            }
            var assembly = new VgAssemblySource { Source = source };
            assembly.Parts.Add(new VgAssemblyPart
            {
                Weights = new[] { new Vector2(0f, 0f), new Vector2(0.5f, 0f), new Vector2(0.5f, 0.5f), new Vector2(0f, 0.5f) },
                Uv0 = new[] { new Vector2(0.1f, 0.1f), new Vector2(0.9f, 0.1f), new Vector2(0.9f, 0.9f), new Vector2(0.1f, 0.9f) },
                Indices = new[] { 0, 1, 2, 0, 2, 3 },
                MaterialSlot = 1
            });
            assembly.Cards.Add(new VgAssemblyCard { Triangle = 0, Part = 0 });

            VgMeshSource flat = VgMeshBuilder.FlattenAssembly(assembly);
            Assert.That(flat.Indices.Length, Is.EqualTo(3 * 3), "the plain triangle and the two part triangles");
            Assert.That(flat.TriangleMaterials, Is.EqualTo(new[] { 0, 1, 1 }), "slots");
            Assert.That(new[] { flat.Indices[0], flat.Indices[1], flat.Indices[2] }, Is.EqualTo(new[] { 3, 4, 5 }),
                "the plain triangle stays");
            // The part corner with weights (0.5, 0.5) is the card point 0.5 x corner 1 + 0.5 x corner 2.
            Vector3 placed = flat.Positions[flat.Indices[5]];
            Assert.That(Vector3.Distance(placed, new Vector3(1f, 1f, 0f)), Is.LessThan(1e-6f), "placed position");
            Assert.That((Vector2)flat.Uvs[0][flat.Indices[5]], Is.EqualTo(new Vector2(0.9f, 0.9f)), "part UV0");
            Assert.That(flat.Normals[flat.Indices[5]].z, Is.EqualTo(1f).Within(1e-6f), "blended normal");
        }

        [Test]
        public void EachCardStartsAtErrorZeroAndItsPartEndsInAFewTriangles()
        {
            if (!ClusterDagBuilder.IsSupported) Assert.Ignore("The cluster build needs a Windows x64 editor.");

            VgAssemblySource assembly = Assembly(out float[] scales);
            VgMeshData mesh = VgMeshBuilder.BuildAssembly(assembly, VgMeshSettings.Masked);
            Assert.That(mesh.Assembly, Is.Not.Null);
            Assert.That(mesh.Assembly.Parts.Length, Is.EqualTo(2));
            Assert.That(mesh.Assembly.CardCount, Is.EqualTo(Cards));

            for (int part = 0; part < 2; part++)
            {
                VgMeshData partData = mesh.Assembly.Parts[part];
                Assert.That(partData.LevelCount, Is.GreaterThan(1), $"part {part} has levels");
                float rootError = 0f;
                long rootTriangles = 0;
                foreach (VgCluster cluster in partData.Clusters)
                {
                    if (cluster.ParentError < VgCluster.RootParentError) continue;

                    rootError = Mathf.Max(rootError, cluster.LodError);
                    rootTriangles += cluster.TriangleCount;
                }
                Assert.That(rootError, Is.GreaterThan(0f), $"part {part} root simplifies the outline");
                Assert.That(rootTriangles, Is.LessThanOrEqualTo(MostRootTriangles), $"part {part} root triangles");
            }

            var seen = new bool[Cards];
            foreach (VgCluster cluster in mesh.Clusters)
            {
                int card = cluster.Card;
                if (card < 0) continue;

                seen[card] = true;
                Assert.That(cluster.LevelIndex, Is.EqualTo(0), "a card cluster is on level 0");
                Assert.That(mesh.Assembly.CardScales[card], Is.EqualTo(scales[card]).Within(scales[card] * 1e-4f),
                    "card scale");
                Assert.That(cluster.LodError, Is.EqualTo(0f), "a card reference draws every part level");
                Assert.That(cluster.ParentError, Is.GreaterThan(0f), "parent error");
            }
            for (int card = 0; card < Cards; card++)
            {
                Assert.That(seen[card], $"card {card} has a cluster");
            }
            Assert.That(mesh.LevelCount, Is.GreaterThan(1), "the assembly has coarser levels above the cards");
        }

        [Test]
        public void PartLevelsKeepTheLeafAreaDownToAFewTriangles()
        {
            if (!ClusterDagBuilder.IsSupported) Assert.Ignore("The cluster build needs a Windows x64 editor.");

            VgAssemblyPart part = Star(97, 0.2f);
            VgPartLevels.Result levels = VgPartLevels.Build(part.Weights, part.Indices, ClusterDagSettings.Default);
            Assert.That(levels.Triangles.Count, Is.GreaterThan(1), "levels");
            double sourceArea = Area(levels.Positions, part.Indices);
            int previousTriangles = part.Indices.Length / 3;
            float previousError = 0f;
            for (int level = 0; level < levels.Triangles.Count; level++)
            {
                int[] triangles = levels.Triangles[level];
                Assert.That(triangles.Length / 3, Is.LessThan(previousTriangles), $"level {level} has fewer triangles");
                Assert.That(Area(levels.Positions, triangles), Is.EqualTo(sourceArea).Within(sourceArea * 0.01),
                    $"level {level} keeps the leaf area");
                Assert.That(levels.Errors[level], Is.GreaterThanOrEqualTo(previousError), $"level {level} error");
                previousTriangles = triangles.Length / 3;
                previousError = levels.Errors[level];
            }
            Assert.That(previousTriangles, Is.LessThanOrEqualTo(MostRootTriangles), "the last level");
            Assert.That(previousError, Is.GreaterThan(0f), "the last level has an error");
        }

        [Test]
        public void PlainTrianglesStayAndCardsAreReferencesWithoutGeometry()
        {
            if (!ClusterDagBuilder.IsSupported) Assert.Ignore("The cluster build needs a Windows x64 editor.");

            VgAssemblySource assembly = Assembly(out _);
            VgMeshData mesh = VgMeshBuilder.BuildAssembly(assembly, VgMeshSettings.Masked);
            int plain = 0;
            int references = 0;
            foreach (VgCluster cluster in mesh.Clusters)
            {
                if (cluster.Card >= 0)
                {
                    Assert.That(cluster.IsCardReference, "a card cluster holds no geometry");
                    Assert.That(cluster.IsBrick, Is.False);
                    references++;
                }
                else if (cluster.LevelIndex == 0)
                {
                    plain += (int)cluster.TriangleCount;
                }
                else
                {
                    Assert.That(cluster.IsCardReference, Is.False, "coarser levels hold geometry");
                }
            }
            Assert.That(plain, Is.EqualTo(1), "the one plain triangle");
            Assert.That(references, Is.EqualTo(Cards), "one reference for each card");
        }
        #endregion

        #region Helpers
        private static double Area(List<Vector2> positions, int[] triangles)
        {
            double area = 0.0;
            for (int corner = 0; corner < triangles.Length; corner += 3)
            {
                Vector2 a = positions[triangles[corner]];
                Vector2 b = positions[triangles[corner + 1]] - a;
                Vector2 c = positions[triangles[corner + 2]] - a;
                area += System.Math.Abs(0.5 * ((double)b.x * c.y - (double)b.y * c.x));
            }
            return area;
        }

        // One plain triangle and twelve cards of two parts (a jagged star in card space), at different sizes.
        internal static VgAssemblySource Assembly(out float[] scales)
        {
            var positions = new List<Vector3>();
            var normals = new List<Vector4>();
            var uvs = new List<Vector4>();
            var indices = new List<int>();
            positions.AddRange(new[] { new Vector3(-5f, 0f, 0f), new Vector3(-4f, 0f, 0f), new Vector3(-5f, 1f, 0f) });
            indices.AddRange(new[] { 0, 2, 1 });
            scales = new float[Cards];
            for (int card = 0; card < Cards; card++)
            {
                float size = 0.5f + 0.25f * card;
                var origin = new Vector3(card * 3f, 0f, 0f);
                int first = positions.Count;
                positions.Add(origin);
                positions.Add(origin + new Vector3(size, 0f, 0f));
                positions.Add(origin + new Vector3(0f, size, 0f));
                indices.AddRange(new[] { first, first + 1, first + 2 });
                scales[card] = size;
            }
            for (int vertex = 0; vertex < positions.Count; vertex++)
            {
                normals.Add(new Vector4(0f, 0f, -1f, 0f));
                uvs.Add(new Vector4(positions[vertex].x * 0.01f, positions[vertex].y * 0.01f, 0f, 0f));
            }
            var source = new VgMeshSource
            {
                Positions = positions.ToArray(),
                Normals = normals.ToArray(),
                Indices = indices.ToArray()
            };
            source.Uvs[0] = uvs.ToArray();
            source.UvComponents[0] = 2;
            var assembly = new VgAssemblySource { Source = source };
            assembly.Parts.Add(Star(97, 0.2f));
            assembly.Parts.Add(Star(131, 0.18f));
            for (int card = 0; card < Cards; card++)
            {
                assembly.Cards.Add(new VgAssemblyCard { Triangle = 1 + card, Part = card % 2 });
            }
            return assembly;
        }

        // A jagged star inside the card triangle (weights), triangulated.
        private static VgAssemblyPart Star(int points, float radius)
        {
            var outline = new List<Vector2>();
            var center = new Vector2(0.33f, 0.33f);
            for (int point = 0; point < points * 2; point++)
            {
                float angle = point * Mathf.PI / points;
                float length = radius * (point % 2 == 0 ? 1f : 0.82f + 0.1f * Mathf.Sin(point * 1.7f));
                outline.Add(center + new Vector2(Mathf.Cos(angle), Mathf.Sin(angle)) * length);
            }
            var vertices = new List<Vector2>();
            var triangles = new List<int>();
            VgPolygonTriangulator.Triangulate(outline, null, vertices, triangles);
            var part = new VgAssemblyPart
            {
                Weights = vertices.ToArray(),
                Uv0 = vertices.ToArray(),
                Indices = triangles.ToArray()
            };
            return part;
        }
        #endregion
    }
}
