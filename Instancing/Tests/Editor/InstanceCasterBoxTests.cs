using System.Collections.Generic;
using System.Linq;
using LoogaSoft.Instancing;
using NUnit.Framework;
using UnityEngine;
using Object = UnityEngine.Object;

namespace LoogaSoft.Instancing.Tests
{
    public sealed class InstanceCasterBoxTests
    {
        private const int MorphChannel = 2;

        [Test]
        public void BoxesHoldEachTriangleOnItsLodTransitionPath()
        {
            Mesh mesh = CreateMesh(out Vector3[] positions, out Vector4[] targets);
            try
            {
                Bounds[] boxes = InstanceCasterBoxes.GetMeshBoxes(mesh, 0, MorphChannel);
                Assert.That(boxes.Length, Is.GreaterThan(1));
                for (int vertex = 0; vertex < positions.Length; vertex += 3)
                {
                    for (int step = 0; step <= 20; step++)
                    {
                        float blend = step / 20f;
                        Vector3[] corners = Enumerable.Range(vertex, 3)
                            .Select(index => Vector3.Lerp(positions[index], targets[index], blend)).ToArray();
                        Assert.That(boxes.Any(box => corners.All(corner => Contains(box, corner))), Is.True,
                            "Triangle " + vertex / 3 + " at " + blend);
                    }
                }
            }
            finally
            {
                Object.DestroyImmediate(mesh);
            }
        }

        [Test]
        public void BoxesWithoutTransitionIgnoreTheTargets()
        {
            Mesh mesh = CreateMesh(out Vector3[] positions, out _);
            try
            {
                var bounds = new Bounds(positions[0], Vector3.zero);
                foreach (Vector3 position in positions)
                {
                    bounds.Encapsulate(position);
                }
                bounds.Expand(0.01f);
                foreach (Bounds box in InstanceCasterBoxes.GetMeshBoxes(mesh, 0, -1))
                {
                    Assert.That(bounds.Contains(box.min) && bounds.Contains(box.max), Is.True);
                }
            }
            finally
            {
                Object.DestroyImmediate(mesh);
            }
        }

        private static bool Contains(Bounds box, Vector3 point)
        {
            box.Expand(0.002f);
            return box.Contains(point);
        }

        // Separate triangles in a 60 m cube. Each one moves up to 40 m, also out of the cube.
        private static Mesh CreateMesh(out Vector3[] positions, out Vector4[] targets)
        {
            var random = new System.Random(5);
            float Range(float extent) => ((float)random.NextDouble() * 2f - 1f) * extent;
            Vector3 Offset(float extent) => new(Range(extent), Range(extent), Range(extent));
            positions = new Vector3[600];
            targets = new Vector4[600];
            for (int vertex = 0; vertex < positions.Length; vertex += 3)
            {
                Vector3 centre = Offset(30f);
                Vector3 move = Offset(40f);
                for (int corner = 0; corner < 3; corner++)
                {
                    positions[vertex + corner] = centre + Offset(1f);
                    targets[vertex + corner] = positions[vertex + corner] + move + Offset(1f);
                }
            }

            var mesh = new Mesh { name = "Caster box test", hideFlags = HideFlags.HideAndDontSave };
            mesh.SetVertices(positions);
            mesh.SetUVs(MorphChannel, new List<Vector4>(targets));
            mesh.SetTriangles(Enumerable.Range(0, positions.Length).ToArray(), 0);
            mesh.RecalculateBounds();
            return mesh;
        }
    }
}
