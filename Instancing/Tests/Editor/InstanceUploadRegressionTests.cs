using System;
using System.Collections;
using System.Collections.Generic;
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

        [Test]
        public void RingPatchStagesUpToTheLimitAndRejectsLargerUploads()
        {
            if (!SystemInfo.supportsComputeShaders)
            {
                Assert.Ignore("The upload ring requires compute shader support.");
            }

            // Each segment uses one dispatch, so the limit must stay below 65,535 groups of 64 words.
            Assert.Less(InstanceUploadRing.MaximumStagingWords, 65535 * 64);
            // The two segments fill the staging limit exactly. Odd offsets check the source and destination offsets.
            const int smallSource = 7;
            const int smallDestination = 11;
            const int smallCount = 300;
            const int largeSource = 400;
            const int largeDestination = 500;
            const float untouched = -1f;
            int largeCount = InstanceUploadRing.MaximumStagingWords - smallCount;
            var source = new float[largeSource + largeCount];
            for (int index = 0; index < source.Length; index++)
            {
                source[index] = index;
            }
            var initial = new float[largeDestination + largeCount + 64];
            for (int index = 0; index < initial.Length; index++)
            {
                initial[index] = untouched;
            }
            var expected = (float[])initial.Clone();
            for (int index = 0; index < smallCount; index++)
            {
                expected[smallDestination + index] = smallSource + index;
            }
            for (int index = 0; index < largeCount; index++)
            {
                expected[largeDestination + index] = largeSource + index;
            }
            var segments = new List<InstanceUploadSegment>
            {
                new InstanceUploadSegment(smallSource, smallDestination, smallCount),
                new InstanceUploadSegment(largeSource, largeDestination, largeCount)
            };

            ComputeShader shader = Object.Instantiate(Resources.Load<ComputeShader>("LoogaInstanceCulling"));
            GraphicsBuffer destination = null;
            InstanceUploadRing ring = null;
            try
            {
                destination = new GraphicsBuffer(GraphicsBuffer.Target.Raw, initial.Length, sizeof(float));
                destination.SetData(initial);
                ring = new InstanceUploadRing(shader, shader.FindKernel("PatchRawBuffer"));

                Assert.IsTrue(ring.TryPatch(destination, source, segments, out long bytes));
                Assert.AreEqual((smallCount + largeCount) * 4L, bytes);
                Assert.AreEqual(InstanceUploadRing.MaximumStagingWords * 4L, ring.StagingBytes);

                // One more word goes to the caller's buffered path. The ring allocates nothing for it.
                segments[0] = new InstanceUploadSegment(smallSource, smallDestination, smallCount + 1);
                Assert.IsFalse(ring.TryPatch(destination, source, segments, out bytes));
                Assert.AreEqual(0L, bytes);
                Assert.AreEqual(InstanceUploadRing.MaximumStagingWords * 4L, ring.StagingBytes);

                float[] result = ReadBuffer(destination);
                int mismatches = 0;
                int first = -1;
                for (int index = 0; index < result.Length; index++)
                {
                    if (result[index] == expected[index]) continue;
                    mismatches++;
                    if (first < 0)
                    {
                        first = index;
                    }
                }
                Assert.AreEqual(0, mismatches, first < 0 ? string.Empty :
                    $"First mismatch at word {first}: expected {expected[first]}, read {result[first]}.");
            }
            finally
            {
                ring?.Dispose();
                destination?.Dispose();
                Object.DestroyImmediate(shader);
            }
        }

        // A stamp edit of millions of placements gave one flush more than 65,535 groups of 64 words. The patch dispatch
        // failed, and the GPU kept the old matrices. 180,000 slots give about 4.3 million matrix words.
        [Test]
        public void FlushUploadsPopulationAboveDispatchGroupLimit()
        {
            if (SystemInfo.graphicsDeviceType != GraphicsDeviceType.Direct3D12 ||
                !SystemInfo.supportsComputeShaders)
            {
                Assert.Ignore("InstanceRenderer uploads require Direct3D 12 compute support.");
            }

            const int count = 180000;
            Scene scene = EditorSceneManager.NewPreviewScene();
            GameObject source = null;
            Material material = null;
            InstanceRenderer renderer = null;
            try
            {
                source = GameObject.CreatePrimitive(PrimitiveType.Cube);
                SceneManager.MoveGameObjectToScene(source, scene);
                Object.DestroyImmediate(source.GetComponent<Collider>());
                material = new Material(Shader.Find("Universal Render Pipeline/Lit"));
                source.GetComponent<Renderer>().sharedMaterial = material;
                renderer = new InstanceRenderer();
                int prototypeIndex = renderer.Register(InstancePrototype.FromPrefab(source));
                for (int index = 0; index < count; index++)
                {
                    renderer.Add(prototypeIndex, Transform(index));
                }

                renderer.Flush();

                GraphicsBuffer buffer = GetPopulationBuffer(renderer, prototypeIndex, out int capacity);
                Assert.Greater(16 + (capacity + count - 1) * 12L, 65535 * 64L,
                    "The last inverse matrix must be past one dispatch of 65,535 groups.");
                float[] data = ReadBuffer(buffer);
                foreach (int slot in new[] { 0, count / 2, count - 1 })
                {
                    AssertPackedMatrix(data, capacity, slot, 0, Transform(slot));
                    AssertPackedMatrix(data, capacity, slot, 1, Transform(slot).inverse);
                }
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

        // A batch gives the same handles and the same GPU data as single adds, also when it reuses free slots.
        [Test]
        public void BatchAddMatchesSingleAdds()
        {
            const int count = 5000;
            GameObject source = GameObject.CreatePrimitive(PrimitiveType.Cube);
            using var single = new InstanceRenderer();
            using var batch = new InstanceRenderer();
            try
            {
                InstancePrototype prototype = InstancePrototype.FromPrefab(source);
                var singleHandles = new List<InstanceHandle>();
                var batchHandles = new List<InstanceHandle>();
                single.Register(prototype);
                batch.Register(prototype);
                var transforms = new Matrix4x4[count];
                for (int index = 0; index < count; index++) transforms[index] = Transform(index);

                foreach (InstanceRenderer renderer in new[] { single, batch })
                {
                    InstanceHandle removed = renderer.Add(0, Transform(7));
                    renderer.Add(0, Transform(8));
                    renderer.Remove(removed);
                }
                foreach (Matrix4x4 transform in transforms) singleHandles.Add(single.Add(0, transform));
                batch.Add(0, transforms, null, batchHandles);
                single.Flush();
                batch.Flush();

                // A handle also holds its renderer, so the test compares the slots.
                Assert.That(batchHandles.ConvertAll(handle => (handle.Slot, handle.Generation)),
                    Is.EqualTo(singleHandles.ConvertAll(handle => (handle.Slot, handle.Generation))));
                Assert.That(batch.InstanceCount, Is.EqualTo(single.InstanceCount));
                float[] expected = ReadBuffer(GetPopulationBuffer(single, 0, out int singleCapacity));
                float[] actual = ReadBuffer(GetPopulationBuffer(batch, 0, out int batchCapacity));
                Assert.That(batchCapacity, Is.EqualTo(singleCapacity));
                // The GPU memory of unused slots is not set. The first added slot stays, so the batch uses count + 1 slots.
                foreach (int start in new[] { 16, 16 + batchCapacity * 12 })
                {
                    int length = (count + 1) * 12;
                    Assert.That(actual.AsSpan(start, length).SequenceEqual(expected.AsSpan(start, length)), Is.True,
                        "packed matrices");
                }
                Assert.That(batch.DeriveItems(0), Is.EqualTo(single.DeriveItems(0)), "bounds and slot states");
            }
            finally
            {
                Object.DestroyImmediate(source);
            }
        }

        // The first batch of an empty renderer counts its instances in the world cells directly.
        [Test]
        public void FirstBatchCountsTheSameWorldCells()
        {
            GameObject source = GameObject.CreatePrimitive(PrimitiveType.Cube);
            using var single = new InstanceRenderer();
            using var batch = new InstanceRenderer();
            try
            {
                InstancePrototype prototype = InstancePrototype.FromPrefab(source);
                single.Register(prototype);
                batch.Register(prototype);
                var transforms = new Matrix4x4[5000];
                for (int index = 0; index < transforms.Length; index++) transforms[index] = Transform(index);
                foreach (Matrix4x4 transform in transforms) single.Add(0, transform);
                batch.Add(0, transforms, null, new List<InstanceHandle>());
                InstanceHandle extra = batch.Add(0, Transform(3));
                batch.Remove(extra);
                single.Flush();
                batch.Flush();

                Assert.That(CellCounts(batch), Is.EquivalentTo(CellCounts(single)));
                Assert.That(CellCounts(batch), Is.Not.Empty);
            }
            finally
            {
                Object.DestroyImmediate(source);
            }

            static List<string> CellCounts(InstanceRenderer renderer)
            {
                var records = new List<InstanceWorldSourceCellRecord>();
                InstanceWorldCells.CopySource(renderer.WorldSourceId, records);
                return records.ConvertAll(record => record.Cell.ToString() + " " + record.InstanceCount);
            }
        }

        // The fallback of a rejected ring patch tries a direct mapping first. Population buffers cannot map, so the
        // writer must decline them without a lock attempt, and the caller uses SetData.
        [Test]
        public void TryWriteMapsOnlyBuffersWithTheLockFlag()
        {
            var source = new[] { 1f, 2f, 3f, 4f };
            using var plain = new GraphicsBuffer(GraphicsBuffer.Target.Raw, 4, sizeof(float));
            Assert.IsFalse(InstanceUploadWriter.TryWrite(plain, source, 0, 0, 4));

            using var lockable = new GraphicsBuffer(GraphicsBuffer.Target.Raw,
                GraphicsBuffer.UsageFlags.LockBufferForWrite, 4, sizeof(float));
            if (!InstanceUploadWriter.TryWrite(lockable, source, 1, 2, 2))
            {
                Assert.Ignore("This graphics device cannot map a raw buffer for writing.");
            }
            float[] result = ReadBuffer(lockable);
            Assert.AreEqual(2f, result[2]);
            Assert.AreEqual(3f, result[3]);
        }

        private static Matrix4x4 Transform(int index)
        {
            return Matrix4x4.TRS(new Vector3(index % 600, index / 600 * 0.5f, 3f),
                Quaternion.Euler(0f, index % 360, 10f), Vector3.one * (1f + index % 7 * 0.25f));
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
