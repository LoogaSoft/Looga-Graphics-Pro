using System.Collections;
using System.Reflection;
using LoogaSoft.Instancing;
using NUnit.Framework;
using UnityEditor.SceneManagement;
using UnityEngine;
using UnityEngine.Rendering;
using UnityEngine.SceneManagement;
using Object = UnityEngine.Object;

namespace LoogaSoft.Instancing.Tests
{
    public sealed class InstanceUploadRegressionTests
    {
        [Test]
        public void FlushUploadsTransformsAndPreservesAdjacentSlotAfterUpdate()
        {
            if (SystemInfo.graphicsDeviceType != GraphicsDeviceType.Direct3D12 ||
                !SystemInfo.supportsComputeShaders)
            {
                Assert.Ignore("InstanceRenderer uploads require Direct3D 12 compute support.");
            }

            Scene scene = EditorSceneManager.NewPreviewScene();
            GameObject source = null;
            Material material = null;
            InstanceRenderer renderer = null;
            try
            {
                source = GameObject.CreatePrimitive(PrimitiveType.Cube);
                SceneManager.MoveGameObjectToScene(source, scene);
                Object.DestroyImmediate(source.GetComponent<Collider>());

                Shader shader = Shader.Find("Universal Render Pipeline/Lit");
                Assert.IsNotNull(shader);
                material = new Material(shader);
                source.GetComponent<Renderer>().sharedMaterial = material;

                InstancePrototype prototype = InstancePrototype.FromPrefab(source);
                Assert.AreEqual(1, prototype.PartCount);

                renderer = new InstanceRenderer();
                int prototypeIndex = renderer.Register(prototype);

                Matrix4x4 initial = Matrix4x4.TRS(
                    new Vector3(2.5f, -1f, 9f),
                    Quaternion.Euler(0f, 90f, 0f),
                    new Vector3(2f, 1f, 0.5f));
                Matrix4x4 adjacent = Matrix4x4.TRS(
                    new Vector3(-13f, 4f, 3f),
                    Quaternion.Euler(15f, 25f, -10f),
                    new Vector3(0.75f, 1.5f, 2.25f));
                InstanceHandle updatedHandle = renderer.Add(prototypeIndex, initial);
                renderer.Add(prototypeIndex, adjacent);

                renderer.Flush();
                // The first move adds the previous matrices and rebuilds the storage (FirstMoveAddsPreviousMatrices).
                // Later moves patch the storage in place.
                Assert.IsTrue(renderer.Update(updatedHandle, initial));
                renderer.Flush();

                GraphicsBuffer buffer = GetPopulationBuffer(renderer, prototypeIndex, out int capacity);
                float[] before = ReadBuffer(buffer);
                AssertPackedMatrix(before, capacity, 0, 0, initial);
                AssertPackedMatrix(before, capacity, 1, 0, adjacent);
                AssertPackedMatrix(before, capacity, 0, 1, initial.inverse);
                AssertPackedMatrix(before, capacity, 1, 1, adjacent.inverse);
                // The cull derives the bounds from the matrices and the slot states (memory stage M4c). Five vectors
                // for each slot: sphere, LOD, state and two orientation probes.
                Vector4[] boundsBefore = renderer.DeriveItems(prototypeIndex);
                Assert.That(boundsBefore[0].x, Is.EqualTo(initial.m03).Within(0.0001f));
                Assert.That(boundsBefore[5].x, Is.EqualTo(adjacent.m03).Within(0.0001f));
                long fallbackBefore = renderer.FallbackUploadedBytes;
                // The slot states (8 bytes for each slot) use SetData.
                Assert.That(fallbackBefore, Is.GreaterThanOrEqualTo(2 * 8L));
                long mappedBefore = renderer.MappedUploadedBytes;
                Assert.Greater(mappedBefore, 2 * 48L,
                    "The initial upload must exercise the raw-buffer compute patch path.");

                Matrix4x4 updated = Matrix4x4.TRS(
                    new Vector3(10f, 5f, -6f),
                    Quaternion.Euler(15f, 35f, -20f),
                    new Vector3(0.8f, 1.4f, 2.2f));
                Assert.IsTrue(renderer.Update(updatedHandle, updated));

                renderer.Flush();

                float[] after = ReadBuffer(buffer);
                AssertPackedMatrix(after, capacity, 0, 0, updated);
                AssertPackedMatrix(after, capacity, 1, 0, adjacent);
                AssertPackedMatrix(after, capacity, 0, 1, updated.inverse);
                AssertPackedMatrix(after, capacity, 1, 1, adjacent.inverse);
                Vector4[] boundsAfter = renderer.DeriveItems(prototypeIndex);
                Assert.That(boundsAfter[0].x, Is.EqualTo(updated.m03).Within(0.0001f));
                Assert.That(boundsAfter[0].z, Is.EqualTo(updated.m23).Within(0.0001f));
                Assert.That(boundsAfter[5], Is.EqualTo(boundsBefore[5]), "Sphere of the adjacent slot");
                Assert.That(boundsAfter[6], Is.EqualTo(boundsBefore[6]), "LOD of the adjacent slot");
                Assert.That(boundsAfter[7], Is.EqualTo(boundsBefore[7]), "State of the adjacent slot");
                Assert.That(renderer.FallbackUploadedBytes - fallbackBefore, Is.GreaterThanOrEqualTo(8L));
                Assert.Greater(renderer.MappedUploadedBytes - mappedBefore, 48L,
                    "The update must exercise the raw-buffer compute patch path.");
            }
            finally
            {
                renderer?.Dispose();
                if (scene.IsValid())
                {
                    EditorSceneManager.ClosePreviewScene(scene);
                }
                if (material)
                {
                    Object.DestroyImmediate(material);
                }
            }
        }

        private static GraphicsBuffer GetPopulationBuffer(
            InstanceRenderer renderer,
            int prototypeIndex,
            out int capacity)
        {
            FieldInfo populationsField = typeof(InstanceRenderer).GetField(
                "_populations",
                BindingFlags.Instance | BindingFlags.NonPublic);
            Assert.IsNotNull(populationsField);

            IList populations = (IList)populationsField.GetValue(renderer);
            object population = populations[prototypeIndex];
            FieldInfo bufferField = population.GetType().GetField(
                "Buffer",
                BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic);
            FieldInfo capacityField = population.GetType().GetField(
                "Capacity",
                BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic);
            Assert.IsNotNull(bufferField);
            Assert.IsNotNull(capacityField);

            capacity = (int)capacityField.GetValue(population);
            GraphicsBuffer buffer = (GraphicsBuffer)bufferField.GetValue(population);
            Assert.IsNotNull(buffer);
            Assert.IsTrue(buffer.IsValid());
            return buffer;
        }

        private static float[] ReadBuffer(GraphicsBuffer buffer)
        {
            var data = new float[buffer.count];
            buffer.GetData(data);
            return data;
        }

        private static void AssertPackedMatrix(
            float[] data,
            int capacity,
            int slot,
            int matrixArray,
            Matrix4x4 expected)
        {
            int offset = 16 + (matrixArray * capacity + slot) * 12;
            for (int column = 0; column < 4; column++)
            {
                for (int row = 0; row < 3; row++)
                {
                    Assert.That(data[offset++], Is.EqualTo(expected[row, column]).Within(0.0001f),
                        $"Matrix array {matrixArray}, slot {slot}, column {column}, row {row}");
                }
            }
        }
    }
}
