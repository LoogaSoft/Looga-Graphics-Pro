using NUnit.Framework;
using Unity.Collections;
using Unity.Mathematics;

namespace LoogaSoft.VirtualGeometry.Tests
{
    // The Nanite-style quadric simplifier (ClusterQuadricSimplifier) on small meshes: flat and curved surfaces, locked
    // borders, attribute seams, determinism and Preserve Area.
    public sealed class ClusterQuadricSimplifierTests
    {
        #region Tests
        [Test]
        public void FlatGridSimplifiesWithoutError()
        {
            ClusterQuadricMesh mesh = MakeGrid(16, 0f, false, false);
            int before = mesh.Indices.Length / 3;
            float error = ClusterQuadricSimplifier.Simplify(ref mesh, before / 4, Settings(false));
            Assert.That(mesh.Indices.Length / 3, Is.LessThanOrEqualTo(before / 4), "triangles");
            Assert.That(error, Is.LessThan(1e-4f), "a flat grid keeps its shape");
            for (int position = 0; position < mesh.Positions.Length; position++)
            {
                Assert.That(mesh.Positions[position].y, Is.EqualTo(0f).Within(1e-5f), "stays in the plane");
            }
            mesh.Dispose();
        }

        [Test]
        public void LockedBorderDoesNotMove()
        {
            ClusterQuadricMesh mesh = MakeGrid(16, 0.05f, true, false);
            var before = new float3[mesh.Positions.Length];
            var locked = new bool[mesh.Positions.Length];
            for (int position = 0; position < before.Length; position++)
            {
                before[position] = mesh.Positions[position];
                locked[position] = mesh.Locked[position] != 0;
            }
            int triangles = mesh.Indices.Length / 3;
            ClusterQuadricSimplifier.Simplify(ref mesh, triangles / 4, Settings(false));
            Assert.That(mesh.Indices.Length / 3, Is.LessThan(triangles / 2), "simplifies");
            for (int position = 0; position < before.Length; position++)
            {
                if (!locked[position]) continue;

                Assert.That(math.all(mesh.Positions[position] == before[position]), "locked position " + position);
            }
            // Every locked position is still used: the border stays the same.
            var used = new bool[before.Length];
            for (int corner = 0; corner < mesh.Indices.Length; corner++)
            {
                used[mesh.VertexPosition[mesh.Indices[corner]]] = true;
            }
            for (int position = 0; position < before.Length; position++)
            {
                if (locked[position]) Assert.That(used[position], "border position " + position + " used");
            }
            mesh.Dispose();
        }

        [Test]
        public void SphereKeepsItsShape()
        {
            ClusterQuadricMesh mesh = MakeSphere(24, 48);
            int triangles = mesh.Indices.Length / 3;
            float error = ClusterQuadricSimplifier.Simplify(ref mesh, triangles / 4, Settings(false));
            Assert.That(mesh.Indices.Length / 3, Is.LessThanOrEqualTo(triangles / 4), "triangles");
            Assert.That(error, Is.GreaterThan(0f).And.LessThan(0.1f), "error");
            for (int corner = 0; corner < mesh.Indices.Length; corner++)
            {
                float radius = math.length(mesh.Positions[mesh.VertexPosition[mesh.Indices[corner]]]);
                Assert.That(radius, Is.EqualTo(1f).Within(0.05f), "on the sphere");
            }
            mesh.Dispose();
        }

        [Test]
        public void AttributeSeamStaysStraight()
        {
            // The grid has two normal values: x < 0.5 and x > 0.5. The vertices on x = 0.5 are split (a seam).
            ClusterQuadricMesh mesh = MakeGrid(16, 0f, false, true);
            int triangles = mesh.Indices.Length / 3;
            ClusterQuadricSimplifier.Simplify(ref mesh, triangles / 4, Settings(false));
            for (int corner = 0; corner < mesh.Indices.Length; corner++)
            {
                int vertex = mesh.Indices[corner];
                float3 normal = new float3(mesh.Attributes[vertex * 3], mesh.Attributes[vertex * 3 + 1],
                    mesh.Attributes[vertex * 3 + 2]);
                float x = mesh.Positions[mesh.VertexPosition[vertex]].x;
                // The tilted normal belongs to x >= 0.5 only.
                if (normal.x > 0.1f) Assert.That(x, Is.GreaterThanOrEqualTo(0.5f - 1e-4f), "seam side");
                else Assert.That(x, Is.LessThanOrEqualTo(0.5f + 1e-4f), "seam side");
            }
            mesh.Dispose();
        }

        [Test]
        public void ResultIsDeterministic()
        {
            ClusterQuadricMesh a = MakeSphere(16, 32);
            ClusterQuadricMesh b = MakeSphere(16, 32);
            float errorA = ClusterQuadricSimplifier.Simplify(ref a, a.Indices.Length / 12, Settings(false));
            float errorB = ClusterQuadricSimplifier.Simplify(ref b, b.Indices.Length / 12, Settings(false));
            Assert.That(errorB, Is.EqualTo(errorA));
            Assert.That(b.Indices.Length, Is.EqualTo(a.Indices.Length));
            for (int corner = 0; corner < a.Indices.Length; corner++)
            {
                Assert.That(b.Indices[corner], Is.EqualTo(a.Indices[corner]));
            }
            a.Dispose();
            b.Dispose();
        }

        [Test]
        public void PreserveAreaKeepsTheArea()
        {
            // Many small separate cards: the simplification removes some of them, and Preserve Area grows the rest.
            ClusterQuadricMesh plain = MakeCards(200);
            ClusterQuadricMesh preserved = MakeCards(200);
            float area = Area(plain);
            int target = plain.Indices.Length / 3 / 4;
            ClusterQuadricSimplifier.Simplify(ref plain, target, Settings(false));
            ClusterQuadricSimplifier.Simplify(ref preserved, target, Settings(true));
            Assert.That(Area(plain), Is.LessThan(area * 0.8f), "the simplification loses area");
            Assert.That(Area(preserved), Is.GreaterThan(Area(plain)), "Preserve Area grows the cards");
            plain.Dispose();
            preserved.Dispose();
        }
        #endregion

        #region Meshes
        private static ClusterQuadricSettings Settings(bool preserveArea)
        {
            var settings = new ClusterQuadricSettings
            {
                Layout = ClusterAttributeLayout.None,
                StrictTopology = true,
                PreserveArea = preserveArea
            };
            settings.Layout.Normal = 0;
            settings.Layout.Stride = 3;
            settings.Weights.Add(1f);
            settings.Weights.Add(1f);
            settings.Weights.Add(1f);
            return settings;
        }

        // A grid of size x size quads on the unit square (y up, waves of the given height). Locked: the outer border
        // positions are locked. Seam: vertices at x >= 0.5 have a tilted normal, split at x = 0.5.
        private static ClusterQuadricMesh MakeGrid(int size, float wave, bool lockBorder, bool seam)
        {
            int side = size + 1;
            var mesh = new ClusterQuadricMesh(side * side, side * side * 2, 3, size * size * 2, Allocator.Persistent);
            var vertexOf = new int[side * side * 2];
            for (int z = 0; z < side; z++)
            {
                for (int x = 0; x < side; x++)
                {
                    float u = x / (float)size;
                    float v = z / (float)size;
                    mesh.Positions.Add(new float3(u, wave * math.sin(u * 9f) * math.cos(v * 7f), v));
                    bool border = x == 0 || z == 0 || x == size || z == size;
                    mesh.Locked.Add((byte)(lockBorder && border ? 1 : 0));
                    int position = z * side + x;
                    vertexOf[position * 2] = -1;
                    vertexOf[position * 2 + 1] = -1;
                }
            }
            for (int z = 0; z < size; z++)
            {
                for (int x = 0; x < size; x++)
                {
                    // The quad side decides the normal, so the vertices on x = size / 2 split.
                    bool tilted = seam && x >= size / 2;
                    int a = Vertex(ref mesh, vertexOf, z * side + x, tilted);
                    int b = Vertex(ref mesh, vertexOf, z * side + x + 1, tilted);
                    int c = Vertex(ref mesh, vertexOf, (z + 1) * side + x, tilted);
                    int d = Vertex(ref mesh, vertexOf, (z + 1) * side + x + 1, tilted);
                    AddTriangle(ref mesh, a, c, b, 0);
                    AddTriangle(ref mesh, b, c, d, 0);
                }
            }
            return mesh;
        }

        private static int Vertex(ref ClusterQuadricMesh mesh, int[] vertexOf, int position, bool tilted)
        {
            int slot = position * 2 + (tilted ? 1 : 0);
            if (vertexOf[slot] >= 0) return vertexOf[slot];

            int vertex = mesh.VertexPosition.Length;
            vertexOf[slot] = vertex;
            mesh.VertexPosition.Add(position);
            float3 normal = tilted ? math.normalize(new float3(0.5f, 1f, 0f)) : new float3(0f, 1f, 0f);
            mesh.Attributes.Add(normal.x);
            mesh.Attributes.Add(normal.y);
            mesh.Attributes.Add(normal.z);
            mesh.VertexChanged.Add(0);
            return vertex;
        }

        private static ClusterQuadricMesh MakeSphere(int rings, int segments)
        {
            int positions = (rings - 1) * segments + 2;
            var mesh = new ClusterQuadricMesh(positions, positions, 3, rings * segments * 2, Allocator.Persistent);
            AddSpherePoint(ref mesh, new float3(0f, 1f, 0f));
            for (int ring = 1; ring < rings; ring++)
            {
                float polar = math.PI * ring / rings;
                for (int segment = 0; segment < segments; segment++)
                {
                    float azimuth = 2f * math.PI * segment / segments;
                    AddSpherePoint(ref mesh, new float3(math.sin(polar) * math.cos(azimuth), math.cos(polar),
                        math.sin(polar) * math.sin(azimuth)));
                }
            }
            AddSpherePoint(ref mesh, new float3(0f, -1f, 0f));
            int bottom = positions - 1;
            for (int segment = 0; segment < segments; segment++)
            {
                int next = (segment + 1) % segments;
                AddTriangle(ref mesh, 0, 1 + next, 1 + segment, 0);
                int last = 1 + (rings - 2) * segments;
                AddTriangle(ref mesh, bottom, last + segment, last + next, 0);
            }
            for (int ring = 0; ring < rings - 2; ring++)
            {
                for (int segment = 0; segment < segments; segment++)
                {
                    int next = (segment + 1) % segments;
                    int a = 1 + ring * segments + segment;
                    int b = 1 + ring * segments + next;
                    int c = a + segments;
                    int d = b + segments;
                    AddTriangle(ref mesh, a, b, c, 0);
                    AddTriangle(ref mesh, b, d, c, 0);
                }
            }
            return mesh;
        }

        private static void AddSpherePoint(ref ClusterQuadricMesh mesh, float3 point)
        {
            mesh.VertexPosition.Add(mesh.Positions.Length);
            mesh.Positions.Add(point);
            mesh.Locked.Add(0);
            mesh.Attributes.Add(point.x);
            mesh.Attributes.Add(point.y);
            mesh.Attributes.Add(point.z);
            mesh.VertexChanged.Add(0);
        }

        // Separate cards of two triangles each, on a line.
        private static ClusterQuadricMesh MakeCards(int count)
        {
            var mesh = new ClusterQuadricMesh(count * 4, count * 4, 3, count * 2, Allocator.Persistent);
            var random = new Random(3u);
            for (int card = 0; card < count; card++)
            {
                float3 origin = new float3(card * 0.3f, random.NextFloat(-0.1f, 0.1f), random.NextFloat(-0.1f, 0.1f));
                float size = random.NextFloat(0.05f, 0.2f);
                int start = mesh.Positions.Length;
                float3[] corners =
                {
                    origin, origin + new float3(size, 0f, 0f), origin + new float3(size, size, 0f),
                    origin + new float3(0f, size, 0f)
                };
                foreach (float3 corner in corners)
                {
                    mesh.Positions.Add(corner);
                    mesh.Locked.Add(0);
                    mesh.VertexPosition.Add(mesh.VertexPosition.Length);
                    mesh.Attributes.Add(0f);
                    mesh.Attributes.Add(0f);
                    mesh.Attributes.Add(1f);
                    mesh.VertexChanged.Add(0);
                }
                AddTriangle(ref mesh, start, start + 1, start + 2, 0);
                AddTriangle(ref mesh, start, start + 2, start + 3, 0);
            }
            return mesh;
        }

        private static void AddTriangle(ref ClusterQuadricMesh mesh, int a, int b, int c, int material)
        {
            mesh.Indices.Add(a);
            mesh.Indices.Add(b);
            mesh.Indices.Add(c);
            mesh.Materials.Add(material);
        }

        private static float Area(ClusterQuadricMesh mesh)
        {
            float area = 0f;
            for (int corner = 0; corner < mesh.Indices.Length; corner += 3)
            {
                float3 a = mesh.Positions[mesh.VertexPosition[mesh.Indices[corner]]];
                float3 b = mesh.Positions[mesh.VertexPosition[mesh.Indices[corner + 1]]];
                float3 c = mesh.Positions[mesh.VertexPosition[mesh.Indices[corner + 2]]];
                area += 0.5f * math.length(math.cross(b - a, c - a));
            }
            return area;
        }
        #endregion
    }
}
