using LoogaSoft.Instancing;
using NUnit.Framework;
using UnityEngine;
using Object = UnityEngine.Object;

namespace LoogaSoft.Instancing.Tests
{
    public sealed class MeshUvDensityTests
    {
        [SetUp]
        public void SetUp()
        {
            MeshUvDensity.ClearCache();
        }

        [TearDown]
        public void TearDown()
        {
            MeshUvDensity.ClearCache();
        }

        [Test]
        public void QuadDensityIsSizePerUvSpan()
        {
            Mesh mesh = Quads(new[] { (2f, 1f) });
            try
            {
                Assert.That(MeshUvDensity.TryMeasure(mesh, 0, 0, out float value), Is.True);
                Assert.That(value, Is.EqualTo(2f).Within(1e-4f));
            }
            finally
            {
                Object.DestroyImmediate(mesh);
            }
        }

        [Test]
        public void UvTilingDividesTheDensity()
        {
            Mesh mesh = Quads(new[] { (2f, 2f) });
            try
            {
                Assert.That(MeshUvDensity.TryMeasure(mesh, 0, 0, out float value), Is.True);
                Assert.That(value, Is.EqualTo(1f).Within(1e-4f));
            }
            finally
            {
                Object.DestroyImmediate(mesh);
            }
        }

        [Test]
        public void SubmeshesHaveTheirOwnDensity()
        {
            // A 2 m quad with UV 0-1 and a 4 m quad with UV 0-0.5: 2 and 8 meters per UV unit.
            Mesh mesh = Quads(new[] { (2f, 1f), (4f, 0.5f) });
            try
            {
                Assert.That(MeshUvDensity.TryMeasure(mesh, 0, 0, out float first), Is.True);
                Assert.That(MeshUvDensity.TryMeasure(mesh, 1, 0, out float second), Is.True);
                Assert.That(first, Is.EqualTo(2f).Within(1e-4f));
                Assert.That(second, Is.EqualTo(8f).Within(1e-4f));
            }
            finally
            {
                Object.DestroyImmediate(mesh);
            }
        }

        [Test]
        public void TrianglesWithoutUvAreaDoNotCount()
        {
            Mesh mesh = Quads(new[] { (2f, 1f) });
            try
            {
                // Add a large triangle with all corners at one UV point.
                var vertices = new System.Collections.Generic.List<Vector3>();
                var uvs = new System.Collections.Generic.List<Vector2>();
                mesh.GetVertices(vertices);
                mesh.GetUVs(0, uvs);
                int first = vertices.Count;
                vertices.AddRange(new[] { new Vector3(0, 0, 5), new Vector3(50, 0, 5), new Vector3(0, 50, 5) });
                uvs.AddRange(new[] { new Vector2(0.5f, 0.5f), new Vector2(0.5f, 0.5f), new Vector2(0.5f, 0.5f) });
                int[] triangles = mesh.GetTriangles(0);
                var all = new System.Collections.Generic.List<int>(triangles) { first, first + 1, first + 2 };
                mesh.SetVertices(vertices);
                mesh.SetUVs(0, uvs);
                mesh.SetTriangles(all, 0);
                Assert.That(MeshUvDensity.TryMeasure(mesh, 0, 0, out float value), Is.True);
                Assert.That(value, Is.EqualTo(2f).Within(1e-4f));
            }
            finally
            {
                Object.DestroyImmediate(mesh);
            }
        }

        [Test]
        public void MissingUvChannelHasNoValue()
        {
            Mesh mesh = Quads(new[] { (2f, 1f) });
            try
            {
                Assert.That(MeshUvDensity.TryMeasure(mesh, 0, 1, out _), Is.False);
            }
            finally
            {
                Object.DestroyImmediate(mesh);
            }
        }

        [Test]
        public void SingleSubmeshMatchesUnityMetric()
        {
            Mesh mesh = Quads(new[] { (3f, 1.5f) });
            try
            {
                mesh.RecalculateUVDistributionMetrics();
                Assert.That(MeshUvDensity.TryMeasure(mesh, 0, 0, out float value), Is.True);
                Assert.That(value, Is.EqualTo(Mathf.Sqrt(mesh.GetUVDistributionMetric(0))).Within(1e-3f));
            }
            finally
            {
                Object.DestroyImmediate(mesh);
            }
        }

        [Test]
        public void PlayerPathUsesTableThenUnityMetric()
        {
            Mesh mesh = Quads(new[] { (2f, 1f), (4f, 0.5f) });
            var table = ScriptableObject.CreateInstance<UvDensityTable>();
            try
            {
                mesh.RecalculateUVDistributionMetrics();
                float fallback = MeshUvDensity.Resolve(mesh, 1, 0, null, false, out UvDensitySource fallbackSource);
                Assert.That(fallbackSource, Is.EqualTo(UvDensitySource.UnityMetric));
                Assert.That(fallback, Is.EqualTo(Mathf.Sqrt(mesh.GetUVDistributionMetric(0))).Within(1e-4f));

                MeshUvDensity.ClearCache();
                Assert.That(table.Set(mesh, 0, new[] { 2f, 8f }), Is.True);
                Assert.That(table.Set(mesh, 0, new[] { 2f, 8f }), Is.False);
                float stored = MeshUvDensity.Resolve(mesh, 1, 0, table, false, out UvDensitySource tableSource);
                Assert.That(tableSource, Is.EqualTo(UvDensitySource.Table));
                Assert.That(stored, Is.EqualTo(8f));

                MeshUvDensity.ClearCache();
                float measured = MeshUvDensity.Resolve(mesh, 1, 0, table, true, out UvDensitySource measuredSource);
                Assert.That(measuredSource, Is.EqualTo(UvDensitySource.Measured));
                Assert.That(measured, Is.EqualTo(8f).Within(1e-4f));
            }
            finally
            {
                Object.DestroyImmediate(mesh);
                Object.DestroyImmediate(table);
            }
        }

        // A mesh without Read/Write and without a CPU copy (as after an editor reload) is measured through its GPU
        // buffers, without an exception, and both submeshes come from that one read.
        [Test]
        public void MeshWithoutReadWriteIsMeasuredInTheEditor()
        {
            Mesh mesh = Quads(new[] { (2f, 1f), (4f, 0.5f) });
            try
            {
                mesh.UploadMeshData(true);
                Assert.That(mesh.isReadable, Is.False);

                float second = 0f, first = 0f;
                UvDensitySource secondSource = UvDensitySource.None, firstSource = UvDensitySource.None;
                Assert.DoesNotThrow(() =>
                {
                    second = MeshUvDensity.Resolve(mesh, 1, 0, null, true, out secondSource);
                    first = MeshUvDensity.Resolve(mesh, 0, 0, null, true, out firstSource);
                });
                Assert.That(secondSource, Is.EqualTo(UvDensitySource.Measured));
                Assert.That(second, Is.EqualTo(8f).Within(1e-4f));
                Assert.That(firstSource, Is.EqualTo(UvDensitySource.Measured));
                Assert.That(first, Is.EqualTo(2f).Within(1e-4f));

                // The player path does not read the mesh.
                MeshUvDensity.ClearCache();
                MeshUvDensity.Resolve(mesh, 1, 0, null, false, out UvDensitySource playerSource);
                Assert.That(playerSource, Is.Not.EqualTo(UvDensitySource.Measured));
            }
            finally
            {
                Object.DestroyImmediate(mesh);
            }
        }

        // The new UVs show where the value comes from: the kept value counts until the fingerprint of the mesh changes.
        [Test]
        public void ValuesStayOverAScriptReloadUntilTheMeshChanges()
        {
            Mesh mesh = Quads(new[] { (2f, 1f), (4f, 0.5f) });
            try
            {
                Assert.That(MeshUvDensity.Resolve(mesh, 1, 0, null, true, out _), Is.EqualTo(8f).Within(1e-4f));
                string kept = MeshUvDensity.WriteKept();

                mesh.uv = System.Array.ConvertAll(mesh.uv, uv => uv * 2f);
                MeshUvDensity.ClearCache();
                MeshUvDensity.ReadKept(kept);
                Assert.That(MeshUvDensity.Resolve(mesh, 1, 0, null, true, out UvDensitySource source), Is.EqualTo(8f).Within(1e-4f));
                Assert.That(source, Is.EqualTo(UvDensitySource.Measured));
                Assert.That(MeshUvDensity.WriteKept(), Is.EqualTo(kept));

                mesh.bounds = new Bounds(Vector3.one, Vector3.one * 50f);
                MeshUvDensity.ClearCache();
                MeshUvDensity.ReadKept(kept);
                Assert.That(MeshUvDensity.Resolve(mesh, 1, 0, null, true, out _), Is.EqualTo(4f).Within(1e-4f));
            }
            finally
            {
                Object.DestroyImmediate(mesh);
            }
        }

        [Test]
        public void FingerprintChangesWithTheMesh()
        {
            Mesh mesh = Quads(new[] { (2f, 1f) });
            try
            {
                Hash128 before = UvDensityTable.Fingerprint(mesh);
                Assert.That(UvDensityTable.Fingerprint(mesh), Is.EqualTo(before));
                var vertices = new System.Collections.Generic.List<Vector3>();
                mesh.GetVertices(vertices);
                vertices[0] += Vector3.left;
                mesh.SetVertices(vertices);
                mesh.RecalculateBounds();
                Assert.That(UvDensityTable.Fingerprint(mesh), Is.Not.EqualTo(before));
            }
            finally
            {
                Object.DestroyImmediate(mesh);
            }
        }

        // One submesh per quad: (side length in meters, UV span), each quad at its own depth.
        private static Mesh Quads((float Size, float UvSpan)[] quads)
        {
            var mesh = new Mesh { subMeshCount = quads.Length };
            var vertices = new System.Collections.Generic.List<Vector3>();
            var uvs = new System.Collections.Generic.List<Vector2>();
            for (int i = 0; i < quads.Length; i++)
            {
                float s = quads[i].Size, u = quads[i].UvSpan;
                vertices.AddRange(new[] { new Vector3(0, 0, i), new Vector3(s, 0, i), new Vector3(s, s, i), new Vector3(0, s, i) });
                uvs.AddRange(new[] { new Vector2(0, 0), new Vector2(u, 0), new Vector2(u, u), new Vector2(0, u) });
            }
            mesh.SetVertices(vertices);
            mesh.SetUVs(0, uvs);
            for (int i = 0; i < quads.Length; i++)
            {
                int b = i * 4;
                mesh.SetTriangles(new[] { b, b + 2, b + 1, b, b + 3, b + 2 }, i);
            }
            mesh.RecalculateBounds();
            return mesh;
        }
    }
}
