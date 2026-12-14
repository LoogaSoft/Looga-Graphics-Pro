using System;
using System.Collections.Generic;
using NUnit.Framework;
using UnityEditor.SceneManagement;
using UnityEngine;
using UnityEngine.Rendering;
using UnityEngine.SceneManagement;
using Object = UnityEngine.Object;

namespace LoogaSoft.Instancing.Tests
{
    public sealed class InstanceGpuStorageTests
    {
        private Scene _scene;
        private GameObject _source;
        private Material _material;
        private readonly List<IDisposable> _disposables = new();

        [SetUp]
        public void SetUp()
        {
            if (SystemInfo.graphicsDeviceType != GraphicsDeviceType.Direct3D12 || !SystemInfo.supportsComputeShaders)
            {
                Assert.Ignore("GPU-resident storage requires Direct3D 12 compute support.");
            }
            _scene = EditorSceneManager.NewPreviewScene();
            _material = new Material(Shader.Find("Universal Render Pipeline/Lit"));
            // Two child renderers with different meshes and local transforms produce two data blocks.
            _source = new GameObject("GPU storage source");
            SceneManager.MoveGameObjectToScene(_source, _scene);
            AddChild(PrimitiveType.Cube, new Vector3(0, 0.5f, 0), Quaternion.Euler(0, 30, 0), new Vector3(1, 2, 1));
            AddChild(PrimitiveType.Sphere, new Vector3(0.4f, 1.5f, -0.2f), Quaternion.Euler(10, 0, 20), Vector3.one * 0.7f);
        }

        [TearDown]
        public void TearDown()
        {
            for (int i = _disposables.Count - 1; i >= 0; i--)
            {
                _disposables[i].Dispose();
            }
            _disposables.Clear();
            if (_scene.IsValid())
            {
                EditorSceneManager.ClosePreviewScene(_scene);
            }
            if (_material)
            {
                Object.DestroyImmediate(_material);
            }
        }

        // A range above 65,535 groups of 64 instances adds rows in z. More than 65,535 ranges use several dispatches.
        // Both must clear every slot of every range and keep the slots outside the ranges.
        [Test]
        public void ClearRangesCoversLongRangesAndManyRanges()
        {
            const int rowInstances = 65535 * 64;
            const int longStart = 7;
            const int longCount = rowInstances + 1000;
            const int manyStart = longStart + longCount + 50;
            const int manyCount = 65535 + 100;
            const uint untouched = 0xFFFFFFFF;
            // The short ranges clear every second slot, so a skipped range leaves a gap.
            int slots = manyStart + manyCount * 2 + 50;
            var expected = new uint[slots * 2];
            Array.Fill(expected, untouched);
            var initial = (uint[])expected.Clone();
            for (int slot = longStart; slot < longStart + longCount; slot++)
            {
                expected[slot * 2] = 0;
                expected[slot * 2 + 1] = 0;
            }
            var manyRanges = new uint[manyCount * 4];
            for (int range = 0; range < manyCount; range++)
            {
                int slot = manyStart + range * 2;
                manyRanges[range * 4] = (uint)slot;
                manyRanges[range * 4 + 1] = 1;
                expected[slot * 2] = 0;
                expected[slot * 2 + 1] = 0;
            }

            var shader = Object.Instantiate(Resources.Load<ComputeShader>("LoogaInstanceWrite"));
            var slotState = new GraphicsBuffer(GraphicsBuffer.Target.Structured, slots, 8);
            var longRange = new GraphicsBuffer(GraphicsBuffer.Target.Structured, 1, 16);
            var shortRanges = new GraphicsBuffer(GraphicsBuffer.Target.Structured, manyCount, 16);
            var cmd = new CommandBuffer();
            try
            {
                slotState.SetData(initial);
                longRange.SetData(new uint[] { longStart, longCount, 0, 0 });
                shortRanges.SetData(manyRanges);
                int kernel = shader.FindKernel("ClearRanges");
                cmd.SetComputeIntParam(shader, "_WriteCapacity", slots);
                cmd.SetComputeBufferParam(shader, kernel, "_WriteSlotState", slotState);
                cmd.SetComputeIntParam(shader, "_WriteRangeCount", 1);
                cmd.SetComputeBufferParam(shader, kernel, "_ClearRanges", longRange);
                InstanceRenderer.DispatchRanges(cmd, shader, kernel, 1, longCount);
                cmd.SetComputeIntParam(shader, "_WriteRangeCount", manyCount);
                cmd.SetComputeBufferParam(shader, kernel, "_ClearRanges", shortRanges);
                InstanceRenderer.DispatchRanges(cmd, shader, kernel, manyCount, 1);
                Graphics.ExecuteCommandBuffer(cmd);

                var result = new uint[expected.Length];
                slotState.GetData(result);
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
                    $"First mismatch at slot {first / 2}: expected {expected[first]:X8}, read {result[first]:X8}.");
            }
            finally
            {
                cmd.Release();
                slotState.Dispose();
                longRange.Dispose();
                shortRanges.Dispose();
                Object.DestroyImmediate(shader);
            }
        }

        [Test]
        public void WrittenRangeMatchesCpuUpload()
        {
            Matrix4x4[] transforms = CreateTransforms(37, 1);
            InstanceRenderer cpu = CreateCpuRenderer(out int cpuPrototype, transforms);
            InstanceRenderer gpu = CreateGpuRenderer(out int gpuPrototype);
            InstanceRange range = AllocateAndWrite(gpu, gpuPrototype, transforms);
            gpu.FlushBudget(long.MaxValue);

            Assert.AreEqual(0, gpu.GetRangeStart(range));
            Assert.AreEqual(transforms.Length, gpu.InstanceCount);
            Assert.AreEqual(transforms.Length, gpu.GetResidentCount(gpuPrototype));
            Assert.AreEqual(transforms.Length, WorldCellTotal(gpu), "World cells must count every range slot.");
            AssertStorageEqual(cpu, cpuPrototype, gpu, gpuPrototype, transforms.Length);
        }

        // Derived bounds (memory stage M4c): the cull shader derives the bounds item of a slot from its transform and
        // the prototype bounds (LoogaInstanceCulling DeriveItem). It must match the CPU bounds of the CPU upload: sphere
        // and LOD within float tolerance; active, mirror, generation and stable fraction exact; and the page mark
        // orientation within the packing precision. GPU range writes keep no bounds: their derived items must match
        // those of a CPU upload of the same transforms. The data block 0 part of the source has a rotated,
        // non-uniformly scaled local transform, so the inverse is used.
        [Test]
        public void DerivedBoundsMatchStoredBounds()
        {
            var transforms = new List<Matrix4x4>(CreateTransforms(31, 5));
            for (int i = 0; i < 6; i++)
            {
                transforms.Add(Matrix4x4.TRS(new Vector3(40 * i - 100, 3 + i, 25 - 9 * i),
                    Quaternion.Euler(15 * i - 30, 47 * i, 20 - 7 * i), Vector3.one * (0.6f + 0.45f * i)));
            }
            InstanceRenderer cpu = Track(new InstanceRenderer(staticTransforms: true));
            int cpuPrototype = cpu.Register(InstancePrototype.FromPrefab(_source));
            var handles = new List<InstanceHandle>();
            foreach (Matrix4x4 transform in transforms)
            {
                handles.Add(cpu.Add(cpuPrototype, transform));
            }
            Assert.IsTrue(cpu.SetVisible(handles[2], false));
            Assert.IsTrue(cpu.Remove(handles[5]));
            cpu.Add(cpuPrototype, transforms[5]);
            cpu.Flush();

            InstanceRenderer gpu = CreateGpuRenderer(out int gpuPrototype);
            Matrix4x4[] head = transforms.GetRange(0, 12).ToArray();
            Matrix4x4[] tail = transforms.GetRange(12, transforms.Count - 12).ToArray();
            InstanceRange first = AllocateAndWrite(gpu, gpuPrototype, head);
            InstanceRange second = AllocateAndWrite(gpu, gpuPrototype, tail);
            gpu.FlushBudget(long.MaxValue);
            Assert.IsTrue(gpu.ReleaseRange(first));
            gpu.FlushBudget(long.MaxValue);
            InstanceRange again = AllocateAndWrite(gpu, gpuPrototype, head);
            gpu.FlushBudget(long.MaxValue);

            int orientations = AssertDerivedBounds(cpu, cpuPrototype, out int cpuInactive, out int cpuReused);
            // A compaction can move the second range, so the reference holds the transforms in slot order.
            var bySlot = new Matrix4x4[transforms.Count];
            head.CopyTo(bySlot, gpu.GetRangeStart(again));
            tail.CopyTo(bySlot, gpu.GetRangeStart(second));
            InstanceRenderer reference = CreateCpuRenderer(out int referencePrototype, bySlot);
            AssertStorageEqual(reference, referencePrototype, gpu, gpuPrototype, bySlot.Length);
            int gpuReused = 0;
            Vector4[] gpuItems = gpu.DeriveItems(gpuPrototype);
            for (int slot = gpu.GetRangeStart(again); slot < gpu.GetRangeStart(again) + head.Length; slot++)
            {
                if (gpuItems[slot * 5 + 2].z >= 2) gpuReused++;
            }
            Assert.GreaterOrEqual(cpuInactive, 1, "The hidden CPU instance must derive as inactive.");
            Assert.GreaterOrEqual(cpuReused, 1, "The CPU slot used again must keep its new generation.");
            Assert.GreaterOrEqual(gpuReused, 1, "The GPU range written again must keep its new generation.");
            Assert.GreaterOrEqual(orientations, 6, "The uniformly scaled transforms must give a page mark orientation.");
        }

        // Child meshes with one local transform share one matrix block. Unreal also keeps one instance record for all
        // LODs and sections of a mesh. Lighting blocks stay separate for each mesh (legacy probes sample at its center).
        [Test]
        public void PartsWithOneLocalTransformShareOneMatrixBlock()
        {
            var source = new GameObject("Shared matrix source");
            SceneManager.MoveGameObjectToScene(source, _scene);
            Transform first = null;
            foreach (PrimitiveType type in new[] { PrimitiveType.Cube, PrimitiveType.Sphere })
            {
                GameObject child = GameObject.CreatePrimitive(type);
                Object.DestroyImmediate(child.GetComponent<Collider>());
                child.GetComponent<Renderer>().sharedMaterial = _material;
                child.transform.SetParent(source.transform, false);
                child.transform.SetLocalPositionAndRotation(new Vector3(0.3f, 1f, -0.2f), Quaternion.Euler(0, 40, 10));
                child.transform.localScale = Vector3.one * 0.8f;
                first ??= child.transform;
            }
            InstanceRenderer renderer = Track(new InstanceRenderer(staticTransforms: true));
            int prototype = renderer.Register(InstancePrototype.FromPrefab(source));
            Matrix4x4 transform = Matrix4x4.TRS(new Vector3(10, 2, -5), Quaternion.Euler(0, 75, 0), Vector3.one * 1.5f);
            renderer.Add(prototype, transform);
            renderer.Flush();

            renderer.GetDataBlockCounts(prototype, out int matrices, out int appearance, out int lighting);
            Assert.AreEqual(1, matrices, "Two meshes with one local transform must share one matrix block.");
            Assert.AreEqual(1, appearance, "One material color must give one appearance block.");
            Assert.AreEqual(2, lighting, "Each mesh keeps its own lighting block.");
            Assert.IsTrue(renderer.TryReadStorage(prototype, out float[] values, out _, out _, out _));
            Matrix4x4 world = transform * first.localToWorldMatrix;
            for (int column = 0; column < 4; column++)
            {
                for (int row = 0; row < 3; row++)
                {
                    Assert.That(values[16 + column * 3 + row], Is.EqualTo(world[row, column]).Within(0.0005f),
                        $"World matrix row {row}, column {column}.");
                }
            }
        }

        // A renderer that allows moves keeps no previous matrices until an instance moves (Unreal keeps previous
        // transforms only for primitives that move). The first move adds them, with the old transform as previous.
        [Test]
        public void FirstMoveAddsPreviousMatrices()
        {
            InstanceRenderer renderer = Track(new InstanceRenderer());
            int prototype = renderer.Register(InstancePrototype.FromPrefab(_source));
            Matrix4x4 start = Matrix4x4.TRS(new Vector3(3, 1, -2), Quaternion.Euler(0, 20, 0), Vector3.one);
            InstanceHandle handle = renderer.Add(prototype, start);
            renderer.Flush();
            renderer.GetDataBlockCounts(prototype, out int blocks, out _, out _);
            Assert.IsTrue(renderer.TryReadStorage(prototype, out float[] data, out _, out int capacity, out _));
            int before = data.Length;
            var current = new float[12];
            Array.Copy(data, 16, current, 0, 12);

            Assert.IsTrue(renderer.Update(handle, Matrix4x4.TRS(new Vector3(8, 1, -2), Quaternion.identity, Vector3.one)));
            renderer.Flush();

            Assert.IsTrue(renderer.TryReadStorage(prototype, out data, out _, out int after, out _));
            Assert.AreEqual(capacity, after);
            Assert.AreEqual(before + blocks * capacity * 12 * 2, data.Length, "The first move must add two matrix arrays.");
            var previous = new float[12];
            Array.Copy(data, 16 + blocks * capacity * 2 * 12, previous, 0, 12);
            for (int index = 0; index < 12; index++)
            {
                Assert.That(previous[index], Is.EqualTo(current[index]).Within(0.0001f),
                    "The previous matrix of the first moving frame must be the old transform.");
            }
        }

        private static int WorldCellTotal(InstanceRenderer renderer)
        {
            var records = new List<InstanceWorldSourceCellRecord>();
            InstanceWorldCells.CopySource(renderer.WorldSourceId, records);
            int total = 0;
            foreach (InstanceWorldSourceCellRecord record in records)
            {
                total += record.InstanceCount;
            }
            return total;
        }

        [Test]
        public void ZeroTransformWritesAnInactiveSlot()
        {
            Matrix4x4[] transforms = CreateTransforms(4, 2);
            transforms[2] = Matrix4x4.zero;
            InstanceRenderer gpu = CreateGpuRenderer(out int prototype);
            AllocateAndWrite(gpu, prototype, transforms);
            uint[] states = ReadSlotStates(gpu, prototype, out _, out _);
            Assert.AreEqual(0u, states[2 * 2], "The zero transform must write an inactive slot state.");
            Assert.AreEqual(0u, states[2 * 2 + 1]);
            Assert.AreEqual(1u, states[1 * 2] & 1u);
            Assert.AreEqual(1u, states[3 * 2] & 1u);
        }

        // Stage F 8b: GPU-resident populations share one store (InstanceStore). A store growth and a compaction keep the
        // data and the slot states of every block.
        [Test]
        public void StoreGrowthAndCompactionKeepTheBlocks()
        {
            InstanceRenderer gpu = CreateGpuRenderer(out int prototype);
            AllocateAndWrite(gpu, prototype, CreateTransforms(40, 5));
            Assert.IsTrue(gpu.TryReadStorage(prototype, out float[] data, out uint[] states, out _, out _));

            // 60,000 slots need more than the first store buffer (2^20 words), so the store grows.
            long allocated = InstanceStore.Bytes;
            InstanceRenderer large = CreateGpuRenderer(out int largePrototype);
            AllocateAndWrite(large, largePrototype, CreateTransforms(60000, 6));
            Assert.Greater(InstanceStore.Bytes, allocated, "The large range must grow the store.");
            AssertStorageUnchanged(gpu, prototype, data, states, "after the growth");

            large.Dispose();
            int compactions = InstanceStore.Compactions;
            Assert.IsTrue(InstanceStore.TryCompact(true));
            Assert.AreEqual(compactions + 1, InstanceStore.Compactions);
            AssertStorageUnchanged(gpu, prototype, data, states, "after the compaction");
        }

        // A range that grows a population queues a clear of its new slots before the rebuild. The clear runs on the old
        // block, so it must stop at the end of that block: past it are the slots of the next block in the store.
        [Test]
        public void GrowthClearKeepsTheNextStoreBlock()
        {
            InstanceRenderer growing = CreateGpuRenderer(out int growingPrototype);
            AllocateAndWrite(growing, growingPrototype, CreateTransforms(40, 7));
            InstanceRenderer neighbor = CreateGpuRenderer(out int neighborPrototype);
            AllocateAndWrite(neighbor, neighborPrototype, CreateTransforms(40, 8));
            Assert.IsTrue(neighbor.TryReadStorage(neighborPrototype, out float[] data, out uint[] states, out _, out _));

            AllocateAndWrite(growing, growingPrototype, CreateTransforms(100, 9));
            AssertStorageUnchanged(neighbor, neighborPrototype, data, states, "after the growth of the block before it");
        }

        private static void AssertStorageUnchanged(InstanceRenderer renderer, int prototype, float[] data, uint[] states,
            string when)
        {
            Assert.IsTrue(renderer.TryReadStorage(prototype, out float[] current, out uint[] currentStates, out _, out _));
            Assert.AreEqual(data, current, "Data " + when);
            Assert.AreEqual(states, currentStates, "Slot states " + when);
        }

        [Test]
        public void CapacityGrowthPreservesWrittenRanges()
        {
            Matrix4x4[] first = CreateTransforms(40, 3);
            Matrix4x4[] second = CreateTransforms(100, 4);
            InstanceRenderer gpu = CreateGpuRenderer(out int prototype);
            AllocateAndWrite(gpu, prototype, first);
            gpu.TryReadStorage(prototype, out _, out _, out int before, out _);
            Assert.AreEqual(64, before);
            InstanceRange grown = AllocateAndWrite(gpu, prototype, second);
            Assert.AreEqual(40, gpu.GetRangeStart(grown));

            var all = new Matrix4x4[first.Length + second.Length];
            first.CopyTo(all, 0);
            second.CopyTo(all, first.Length);
            InstanceRenderer cpu = CreateCpuRenderer(out int cpuPrototype, all);
            AssertStorageEqual(cpu, cpuPrototype, gpu, prototype, all.Length);
        }

        [Test]
        public void ReleasedSlotsBecomeInactiveAndAreReused()
        {
            InstanceRenderer gpu = CreateGpuRenderer(out int prototype);
            InstanceRange first = AllocateAndWrite(gpu, prototype, CreateTransforms(40, 5));
            InstanceRange second = AllocateAndWrite(gpu, prototype, CreateTransforms(100, 6));

            Assert.IsTrue(gpu.ReleaseRange(first));
            Assert.IsFalse(gpu.ReleaseRange(first), "A released range must not release twice.");
            Assert.IsTrue(gpu.HasPendingUploads);
            gpu.FlushBudget(long.MaxValue);
            Assert.IsFalse(gpu.HasPendingUploads);
            uint[] states = ReadSlotStates(gpu, prototype, out _, out int highWater);
            Assert.AreEqual(140, highWater);
            for (int slot = 0; slot < 40; slot++)
            {
                Assert.AreEqual(0u, states[slot * 2], $"Slot {slot}");
            }
            Assert.AreEqual(1u, states[40 * 2] & 1u);

            Matrix4x4[] reused = CreateTransforms(30, 7);
            InstanceRange third = AllocateAndWrite(gpu, prototype, reused);
            Assert.AreEqual(0, gpu.GetRangeStart(third), "First fit must reuse the released slots.");
            Assert.AreEqual(130, gpu.InstanceCount);

            // Releasing the last range merges the free slots at the end and lowers the high-water mark.
            Assert.IsTrue(gpu.ReleaseRange(second));
            gpu.TrimExcess();
            gpu.FlushBudget(long.MaxValue);
            gpu.TryReadStorage(prototype, out _, out _, out int capacity, out highWater);
            Assert.AreEqual(30, highWater);
            Assert.AreEqual(64, capacity, "Storage must shrink after the high-water mark falls to a quarter.");
            Assert.AreEqual(30, WorldCellTotal(gpu), "Released ranges must leave the world cells.");
            InstanceRenderer cpu = CreateCpuRenderer(out int cpuPrototype, reused);
            AssertStorageEqual(cpu, cpuPrototype, gpu, prototype, reused.Length);

            Assert.IsTrue(gpu.ReleaseRange(third));
            gpu.TrimExcess();
            gpu.FlushBudget(long.MaxValue);
            Assert.AreEqual(0, gpu.InstanceCount);
            Assert.IsFalse(gpu.TryReadStorage(prototype, out _, out _, out capacity, out _));
            Assert.AreEqual(0, capacity);
        }

        [Test]
        public void CompactionPacksRangesAndKeepsHandles()
        {
            Matrix4x4[] first = CreateTransforms(5000, 8);
            Matrix4x4[] second = CreateTransforms(10000, 9);
            Matrix4x4[] third = CreateTransforms(5000, 10);
            InstanceRenderer gpu = CreateGpuRenderer(out int prototype);
            AllocateAndWrite(gpu, prototype, first);
            InstanceRange middle = AllocateAndWrite(gpu, prototype, second);
            InstanceRange last = AllocateAndWrite(gpu, prototype, third);
            gpu.FlushBudget(long.MaxValue);
            gpu.TryReadStorage(prototype, out _, out _, out int capacity, out int highWater);
            // Above 4,096 slots a capacity grows by an eighth, rounded up to 1,024-slot blocks.
            Assert.AreEqual(22528, capacity);
            Assert.AreEqual(20000, highWater);

            // Free slots below the high-water mark now exceed a quarter of the live slots.
            Assert.IsTrue(gpu.ReleaseRange(middle));
            Assert.IsTrue(gpu.HasPendingUploads);
            gpu.FlushBudget(long.MaxValue);
            gpu.TryReadStorage(prototype, out _, out _, out capacity, out highWater);
            Assert.AreEqual(10000, highWater);
            Assert.AreEqual(11264, capacity);
            Assert.AreEqual(5000, gpu.GetRangeStart(last), "Compaction must move the last range down.");

            var remaining = new Matrix4x4[first.Length + third.Length];
            first.CopyTo(remaining, 0);
            third.CopyTo(remaining, first.Length);
            InstanceRenderer cpu = CreateCpuRenderer(out int cpuPrototype, remaining);
            AssertStorageEqual(cpu, cpuPrototype, gpu, prototype, remaining.Length);
            Assert.IsTrue(gpu.ReleaseRange(last), "A moved range must keep its handle.");
            Assert.AreEqual(5000, gpu.InstanceCount);
        }

        [Test]
        public void CameraDrawCountsMatchCpuStorage()
        {
            if (!(GraphicsSettings.currentRenderPipeline is UnityEngine.Rendering.Universal.UniversalRenderPipelineAsset))
            {
                Assert.Ignore("The draw-count comparison uses a URP camera request.");
            }
            // Instances in front of and behind the camera. Culling must reject the same instances in both paths.
            var transforms = new Matrix4x4[96];
            for (int i = 0; i < transforms.Length; i++)
            {
                float z = (i % 2 == 0 ? 1 : -1) * (8 + i * 1.5f);
                transforms[i] = Matrix4x4.TRS(new Vector3((i % 7 - 3) * 2.5f, 0, z), Quaternion.Euler(0, i * 37, 0),
                    Vector3.one * (0.6f + i % 5 * 0.2f));
            }
            InstanceRenderer cpu = CreateCpuRenderer(out int cpuPrototype, transforms);
            InstanceRenderer gpu = CreateGpuRenderer(out int gpuPrototype);
            AllocateAndWrite(gpu, gpuPrototype, transforms);
            gpu.FlushBudget(long.MaxValue);

            var target = new RenderTexture(256, 256, 24);
            var cameraObject = new GameObject("GPU storage camera");
            SceneManager.MoveGameObjectToScene(cameraObject, _scene);
            var camera = cameraObject.AddComponent<Camera>();
            bool batchedCulling = InstanceRenderer.BatchedCulling;
            try
            {
                camera.enabled = false;
                camera.scene = _scene;
                camera.cullingMask = 1;
                camera.farClipPlane = 500;
                camera.targetTexture = target;
                camera.transform.SetPositionAndRotation(new Vector3(0, 2, 0), Quaternion.identity);
                // The renderer-wide passes cull the CPU storage. GPU-resident storage keeps the population passes.
                foreach (bool batched in new[] { false, true })
                {
                    InstanceRenderer.BatchedCulling = batched;
                    RenderPipeline.SubmitRenderRequest(camera,
                        new UnityEngine.Rendering.Universal.UniversalRenderPipeline.SingleCameraRequest { destination = target });
                    AsyncGPUReadback.WaitAllRequests();
                    uint[] expected = cpu.ReadCameraDrawCounts(camera);
                    uint[] actual = gpu.ReadCameraDrawCounts(camera);
                    Assert.Greater(expected.Length, 0, "The CPU renderer must record camera draw counts.");
                    Assert.Greater(Sum(expected), 0u, "Some instances must be visible.");
                    Assert.Less(Sum(expected), (uint)(transforms.Length * 2), "Instances behind the camera must be culled.");
                    CollectionAssert.AreEqual(expected, actual);
                    Assert.AreEqual(cpu.ReadCameraVisibleCount(camera, cpuPrototype),
                        gpu.ReadCameraVisibleCount(camera, gpuPrototype));
                    // The bounds arena of the renderer-wide passes copies the CPU bounds only.
                    if (!batched)
                    {
                        Assert.AreEqual(cpu.GpuBytes, gpu.GpuBytes, "Equal instances must use equal GPU storage.");
                    }
                }
            }
            finally
            {
                InstanceRenderer.BatchedCulling = batchedCulling;
                camera.targetTexture = null;
                Object.DestroyImmediate(cameraObject);
                Object.DestroyImmediate(target);
            }
        }

        private static uint Sum(uint[] values)
        {
            uint total = 0;
            foreach (uint value in values)
            {
                total += value;
            }
            return total;
        }

        [Test]
        public void StorageModesRejectTheOtherApi()
        {
            InstanceRenderer gpu = CreateGpuRenderer(out int prototype);
            Assert.Throws<InvalidOperationException>(() => gpu.Add(prototype, Matrix4x4.identity));
            Assert.Throws<NotSupportedException>(() =>
                gpu.Register(InstancePrototype.FromPrefab(_source).WithLegacyLightProbes()));
            InstanceRenderer cpu = Track(new InstanceRenderer(staticTransforms: true));
            int cpuPrototype = cpu.Register(InstancePrototype.FromPrefab(_source));
            Assert.Throws<InvalidOperationException>(() =>
                cpu.AllocateRange(cpuPrototype, 1, new Bounds(Vector3.zero, Vector3.one), 1));
        }

        private void AddChild(PrimitiveType type, Vector3 position, Quaternion rotation, Vector3 scale)
        {
            GameObject child = GameObject.CreatePrimitive(type);
            Object.DestroyImmediate(child.GetComponent<Collider>());
            child.GetComponent<Renderer>().sharedMaterial = _material;
            child.transform.SetParent(_source.transform, false);
            child.transform.SetLocalPositionAndRotation(position, rotation);
            child.transform.localScale = scale;
        }

        private T Track<T>(T value) where T : IDisposable
        {
            _disposables.Add(value);
            return value;
        }

        private InstanceRenderer CreateGpuRenderer(out int prototype)
        {
            InstanceRenderer renderer = Track(new InstanceRenderer(gpuResident: true));
            prototype = renderer.Register(InstancePrototype.FromPrefab(_source));
            return renderer;
        }

        private InstanceRenderer CreateCpuRenderer(out int prototype, Matrix4x4[] transforms)
        {
            InstanceRenderer renderer = Track(new InstanceRenderer(staticTransforms: true));
            prototype = renderer.Register(InstancePrototype.FromPrefab(_source));
            foreach (Matrix4x4 transform in transforms)
            {
                renderer.Add(prototype, transform);
            }
            renderer.Flush();
            return renderer;
        }

        private InstanceRange AllocateAndWrite(InstanceRenderer renderer, int prototype, Matrix4x4[] transforms)
        {
            var rows = new Vector4[transforms.Length * 3];
            var pivots = new Bounds(transforms[0].GetColumn(3), Vector3.zero);
            for (int i = 0; i < transforms.Length; i++)
            {
                for (int row = 0; row < 3; row++)
                {
                    rows[i * 3 + row] = transforms[i].GetRow(row);
                }
                pivots.Encapsulate(transforms[i].GetColumn(3));
            }
            GraphicsBuffer source = Track(new GraphicsBuffer(GraphicsBuffer.Target.Structured, transforms.Length,
                InstanceRenderer.RangeTransformStride));
            source.SetData(rows);
            InstanceRange range = renderer.AllocateRange(prototype, transforms.Length, pivots, 3);
            renderer.WriteRanges(source, new[] { new InstanceRangeWrite(range, 0) });
            return range;
        }

        // Random affine transforms with non-uniform scale. Every third transform mirrors one axis.
        private static Matrix4x4[] CreateTransforms(int count, int seed)
        {
            var random = new System.Random(seed);
            float Next(float min, float max) => min + (float)random.NextDouble() * (max - min);
            var result = new Matrix4x4[count];
            for (int i = 0; i < count; i++)
            {
                var scale = new Vector3(Next(0.5f, 2), Next(0.5f, 2), Next(0.5f, 2));
                if (i % 3 == 0)
                {
                    scale.x = -scale.x;
                }
                result[i] = Matrix4x4.TRS(new Vector3(Next(-500, 500), Next(-20, 80), Next(-500, 500)),
                    Quaternion.Euler(Next(-30, 30), Next(0, 360), Next(-30, 30)), scale);
            }
            return result;
        }

        // Two uints for each slot: generation << 1 | active, and the stable fraction bits.
        private static uint[] ReadSlotStates(InstanceRenderer renderer, int prototype, out int capacity,
            out int highWater)
        {
            Assert.IsTrue(renderer.TryReadStorage(prototype, out _, out uint[] result, out capacity, out highWater));
            return result;
        }

        private static void AssertStorageEqual(InstanceRenderer cpu, int cpuPrototype, InstanceRenderer gpu,
            int gpuPrototype, int count)
        {
            Assert.IsTrue(cpu.TryReadStorage(cpuPrototype, out float[] expected, out _, out int cpuCapacity, out _));
            Assert.IsTrue(gpu.TryReadStorage(gpuPrototype, out float[] actual, out _, out int gpuCapacity, out _));
            // One add at a time and one range write can reach different capacities (growth by an eighth), so each
            // storage is read with its own capacity.
            Assert.AreEqual((expected.Length - 16) / cpuCapacity, (actual.Length - 16) / gpuCapacity);
            // The bounds that the cull derives from the matrices and slot states.
            Vector4[] expectedItems = cpu.DeriveItems(cpuPrototype);
            Vector4[] actualItems = gpu.DeriveItems(gpuPrototype);
            // World and inverse matrices for two data blocks.
            const int arrays = 4;
            for (int array = 0; array < arrays; array++)
            {
                for (int slot = 0; slot < count; slot++)
                {
                    for (int element = 0; element < 12; element++)
                    {
                        int index = 16 + (array * cpuCapacity + slot) * 12 + element;
                        int gpuIndex = 16 + (array * gpuCapacity + slot) * 12 + element;
                        Assert.That(actual[gpuIndex], Is.EqualTo(expected[index]).Within(0.0005f + Math.Abs(expected[index]) * 0.0005f),
                            $"Array {array}, slot {slot}, element {element}");
                    }
                }
            }
            for (int slot = 0; slot < count; slot++)
            {
                AssertVector(expectedItems[slot * 5], actualItems[slot * 5], $"Sphere {slot}");
                AssertVector(expectedItems[slot * 5 + 1], actualItems[slot * 5 + 1], $"LOD {slot}");
                Vector4 expectedState = expectedItems[slot * 5 + 2];
                Vector4 actualState = actualItems[slot * 5 + 2];
                Assert.AreEqual(expectedState.x, actualState.x, $"Active {slot}");
                Assert.AreEqual(expectedState.y, actualState.y, $"Flip {slot}");
                Assert.AreEqual(expectedState.w, actualState.w, $"Visibility key {slot}");
            }
        }

        // Compares the derived item of each slot below the high water mark of a CPU-storage prototype with its CPU
        // bounds. Returns the number of slots with a page mark orientation, the inactive slots and the reused slots.
        private static int AssertDerivedBounds(InstanceRenderer renderer, int prototype, out int inactive,
            out int reused)
        {
            Vector4[] cpuBounds = renderer.ReadCpuBounds(prototype);
            Assert.IsNotNull(cpuBounds, "CPU storage keeps CPU bounds.");
            int highWater = cpuBounds.Length / 3;
            Vector4[] derived = renderer.DeriveItems(prototype);
            Assert.AreEqual(highWater * 5, derived.Length);
            int orientations = 0;
            inactive = 0;
            reused = 0;
            for (int slot = 0; slot < highWater; slot++)
            {
                Vector4 state = derived[slot * 5 + 2];
                Vector4 stored = cpuBounds[slot * 3 + 2];
                if (stored.x == 0)
                {
                    Assert.AreEqual(0f, state.x, $"Inactive {slot}");
                    inactive++;
                    continue;
                }
                AssertVector(cpuBounds[slot * 3], derived[slot * 5], $"Sphere {slot}");
                AssertVector(cpuBounds[slot * 3 + 1], derived[slot * 5 + 1], $"LOD {slot}");
                Assert.AreEqual(1f, state.x, $"Active {slot}");
                // The CPU state also packs the orientation: the mirror flag is bit 0 of y.
                Assert.AreEqual((int)stored.y & 1, (int)state.y, $"Mirror {slot}");
                Assert.AreEqual(stored.z, state.z, $"Generation {slot}");
                Assert.AreEqual(stored.w, state.w, $"Stable fraction {slot}");
                if (state.z >= 2) reused++;

                Vector4 fromTransform = derived[slot * 5 + 3];
                Vector4 packed = derived[slot * 5 + 4];
                Assert.AreEqual(packed.w > 0, fromTransform.w > 0, $"Orientation present {slot}");
                if (packed.w <= 0) continue;
                orientations++;
                // The packed scale rounds up by at most one code (2^(16 / 16383)); the rotation has 10-bit components.
                Assert.That(fromTransform.w, Is.EqualTo(packed.w).Within(packed.w * 0.002f), $"Orientation scale {slot}");
                float probe = new Vector3(0.3f, 0.5f, 0.7f).magnitude * packed.w;
                Assert.That(((Vector3)fromTransform - (Vector3)packed).magnitude, Is.LessThan(probe * 0.01f),
                    $"Orientation axes {slot}");
            }
            return orientations;
        }

        private static void AssertVector(Vector4 expected, Vector4 actual, string message)
        {
            for (int i = 0; i < 4; i++)
            {
                Assert.That(actual[i], Is.EqualTo(expected[i]).Within(0.0005f + Math.Abs(expected[i]) * 0.0005f), message);
            }
        }
    }
}
