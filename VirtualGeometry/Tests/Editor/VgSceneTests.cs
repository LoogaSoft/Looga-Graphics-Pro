using System;
using System.Collections.Generic;
using System.Runtime.InteropServices;
using NUnit.Framework;
using UnityEngine;
using Object = UnityEngine.Object;

namespace LoogaSoft.VirtualGeometry.Tests
{
    public sealed class VgSceneTests
    {
        // A shader with a VgResolve pass (Tests/Editor/LoogaVgTestResolve.shader). VgScene rejects other materials.
        internal const string TestShaderName = "Hidden/Looga/VG Test Resolve";

        private Material _material;

        [SetUp]
        public void CreateMaterial()
        {
            _material = new Material(Shader.Find(TestShaderName));
        }

        [TearDown]
        public void DestroyMaterial()
        {
            Object.DestroyImmediate(_material);
        }

        #region Tests
        [Test]
        public void RangeAllocatorJoinsFreeRanges()
        {
            var allocator = new VgRangeAllocator(100);
            Assert.That(allocator.TryAllocate(30, out int a), Is.True);
            Assert.That(allocator.TryAllocate(30, out int b), Is.True);
            Assert.That(allocator.TryAllocate(30, out int c), Is.True);
            Assert.That(allocator.TryAllocate(30, out _), Is.False, "full");
            allocator.Free(b, 30);
            allocator.Free(a, 30);
            Assert.That(allocator.FreeRangeCount, Is.EqualTo(2), "joined a and b, tail");
            Assert.That(allocator.TryAllocate(60, out int joined), Is.True);
            Assert.That(joined, Is.EqualTo(0), "first fit in the joined range");
            allocator.Free(joined, 60);
            allocator.Free(c, 30);
            Assert.That(allocator.FreeRangeCount, Is.EqualTo(1), "one free range");
            Assert.That(allocator.Used, Is.Zero);
            allocator.Grow(200);
            Assert.That(allocator.FreeRangeCount, Is.EqualTo(1), "growth joins the tail");
            Assert.That(allocator.TryAllocate(200, out _), Is.True);
            allocator.Free(10, 5);
            Assert.Throws<InvalidOperationException>(() => allocator.Free(10, 5), "free of a free range");
        }

        [Test]
        public void RangeAllocatorShrinksToTheUsedEnd()
        {
            var allocator = new VgRangeAllocator(100);
            Assert.That(allocator.UsedEnd, Is.Zero, "nothing allocated");
            allocator.TryAllocate(20, out int a);
            allocator.TryAllocate(30, out int b);
            Assert.That(allocator.UsedEnd, Is.EqualTo(50));
            allocator.Free(a, 20);
            Assert.That(allocator.UsedEnd, Is.EqualTo(50), "a free range before a used range does not count");
            Assert.Throws<InvalidOperationException>(() => allocator.Shrink(40), "the removed space is used");
            allocator.Shrink(60);
            Assert.That(allocator.Capacity, Is.EqualTo(60));
            Assert.That(allocator.TryAllocate(10, out int tail), Is.True);
            Assert.That(tail, Is.EqualTo(0), "first fit in the free range at the start");
            Assert.That(allocator.TryAllocate(10, out int end), Is.True);
            Assert.That(end, Is.EqualTo(10));
            Assert.That(allocator.TryAllocate(10, out int last), Is.True);
            Assert.That(last, Is.EqualTo(50), "the shrunk tail");
            Assert.That(allocator.TryAllocate(1, out _), Is.False, "full at the new capacity");
            allocator.Free(last, 10);
            allocator.Shrink(50);
            Assert.That(allocator.Capacity, Is.EqualTo(50));
            Assert.That(allocator.FreeRangeCount, Is.Zero, "the tail range is gone");
            allocator.Free(b, 30);
            allocator.Grow(80);
            Assert.That(allocator.UsedEnd, Is.EqualTo(20));
        }

        [Test]
        public void GpuDataMatchesTheScene()
        {
            VgMeshData rock = MakeMesh(2, 1f);
            VgMeshData boulder = MakeMesh(3, 2f);
            VgMeshData rockCopy = MakeMesh(2, 1f);
            using var scene = new VgScene { ChangeSink = null };
            var random = new System.Random(7);
            var handles = new List<int>();
            for (int index = 0; index < 10000; index++)
            {
                handles.Add(scene.Add(Instance(index % 3 == 0 ? boulder : index % 3 == 1 ? rock : rockCopy,
                    RandomMatrix(random), index % 2 == 0)));
            }
            Assert.That(scene.MeshCount, Is.EqualTo(2), "equal data shares one mesh");
            scene.Flush();
            Assert.That(scene.LastFlushMeshes, Is.EqualTo(2));
            Assert.That(scene.LastFlushUploads, Is.EqualTo(10000));
            CheckGpu(scene, rock, boulder);

            for (int index = 0; index < 500; index++)
            {
                scene.SetTransform(handles[random.Next(handles.Count)], RandomMatrix(random));
            }
            for (int index = 0; index < 300; index++)
            {
                int pick = random.Next(handles.Count);
                scene.Remove(handles[pick]);
                handles.RemoveAt(pick);
            }
            int pending = scene.PendingUploadCount;
            Assert.That(pending, Is.LessThanOrEqualTo(800), "only changed instances wait");
            scene.Flush();
            Assert.That(scene.LastFlushUploads, Is.EqualTo(pending));
            Assert.That(scene.InstanceCount, Is.EqualTo(9700));
            CheckGpu(scene, rock, boulder);
        }

        // Rows of two parts, more rows than one thread block, mirrored rows and free slots from removed instances.
        [Test]
        public void BatchAddMatchesSingleAdds()
        {
            const int rows = 5000;
            var parts = new[]
            {
                Instance(MakeMesh(2, 1f), Matrix4x4.identity, true), Instance(MakeMesh(3, 2f), Matrix4x4.identity, false)
            };
            using var single = new VgScene { ChangeSink = null };
            using var batch = new VgScene { ChangeSink = null };
            foreach (VgScene scene in new[] { single, batch })
            {
                int first = scene.Add(parts[0]);
                scene.Add(parts[1]);
                scene.Remove(first);
            }
            var random = new System.Random(3);
            var transforms = new Matrix4x4[rows * parts.Length];
            var customData = new Vector4[rows];
            var singleHandles = new int[transforms.Length];
            for (int index = 0; index < transforms.Length; index++)
            {
                int row = index / parts.Length;
                transforms[index] = RandomMatrix(random);
                customData[row] = new Vector4(row, 1f, 2f, 3f);
                VgInstance instance = parts[index % parts.Length];
                instance.LocalToWorld = transforms[index];
                instance.CustomData = customData[row];
                singleHandles[index] = single.Add(instance);
            }
            var batchHandles = new int[transforms.Length];
            batch.Add(parts, transforms, customData, batchHandles);

            Assert.That(batchHandles, Is.EqualTo(singleHandles));
            Assert.That(batch.InstanceCount, Is.EqualTo(single.InstanceCount));
            for (int slot = 0; slot < single.InstanceHighWater; slot++)
            {
                Assert.That(batch.GetRecord(slot).SequenceEqual(single.GetRecord(slot)), Is.True, $"instance {slot}");
            }
            batch.Flush();
            CheckGpu(batch, parts[0].Mesh, parts[1].Mesh);
            foreach (int handle in batchHandles) batch.Remove(handle);
            Assert.That(batch.InstanceCount, Is.EqualTo(1));
        }

        [Test]
        public void CustomDataReachesTheGpuRecord()
        {
            VgMeshData rock = MakeMesh(2, 1f);
            using var scene = new VgScene { ChangeSink = null };
            VgInstance instance = Instance(rock, Matrix4x4.identity, true);
            instance.CustomData = new Vector4(1.5f, -2f, 0.25f, 7f);
            int first = scene.Add(instance);
            int second = scene.Add(Instance(rock, Matrix4x4.Translate(Vector3.right * 4f), true));
            Assert.That(scene.GetCustomData(second), Is.EqualTo(Vector4.zero), "default");

            var reports = new List<Bounds>();
            scene.ChangeSink = reports.Add;
            scene.Flush();
            reports.Clear();
            scene.SetCustomData(second, new Vector4(3f, 4f, 5f, 6f));
            scene.Flush();
            Assert.That(reports, Is.Empty, "custom data does not mark shadow pages");
            Assert.That(scene.LastFlushUploads, Is.EqualTo(1));
            Assert.That(scene.GetCustomData(first), Is.EqualTo(instance.CustomData));
            Assert.That(scene.GetCustomData(second), Is.EqualTo(new Vector4(3f, 4f, 5f, 6f)));
            ReadOnlySpan<uint> record = scene.GetRecord(first);
            Assert.That(BitConverter.Int32BitsToSingle((int)record[28]), Is.EqualTo(1.5f), "word 28 = row 7 x");
            Assert.That(BitConverter.Int32BitsToSingle((int)record[31]), Is.EqualTo(7f), "word 31 = row 7 w");
            CheckGpu(scene, rock);
        }

        [Test]
        public void ChangesReportOldAndNewBounds()
        {
            VgMeshData rock = MakeMesh(2, 1f);
            var reports = new List<Bounds>();
            using var scene = new VgScene { ChangeSink = reports.Add };
            var casters = new List<int>();
            var others = new List<int>();
            for (int index = 0; index < 5; index++)
            {
                casters.Add(scene.Add(Instance(rock, Matrix4x4.Translate(new Vector3(index * 10f, 0f, 0f)), true)));
                others.Add(scene.Add(Instance(rock, Matrix4x4.Translate(new Vector3(index * 10f, 0f, 50f)), false)));
            }
            scene.Flush();
            Assert.That(reports.Count, Is.EqualTo(5), "new casters");

            reports.Clear();
            Bounds before = scene.GetWorldBounds(casters[0]);
            scene.SetTransform(casters[0], Matrix4x4.Translate(new Vector3(0f, 30f, 0f)));
            scene.SetTransform(casters[1], Matrix4x4.Translate(new Vector3(10f, 30f, 0f)));
            scene.SetTransform(others[0], Matrix4x4.Translate(new Vector3(0f, 30f, 50f)));
            scene.Flush();
            Assert.That(reports.Count, Is.EqualTo(4), "old and new bounds of two moved casters");
            Assert.That(reports.Contains(before), Is.True, "old bounds");
            Assert.That(reports.Contains(scene.GetWorldBounds(casters[0])), Is.True, "new bounds");

            reports.Clear();
            scene.Remove(casters[2]);
            scene.Remove(others[2]);
            scene.Flush();
            Assert.That(reports.Count, Is.EqualTo(1), "a removed caster");

            reports.Clear();
            scene.Flush();
            Assert.That(reports.Count, Is.Zero, "no changes");

            for (int index = 0; index < 100; index++)
            {
                scene.Add(Instance(rock, Matrix4x4.Translate(new Vector3(index, 200f, 0f)), true));
            }
            scene.Flush();
            Assert.That(reports.Count, Is.EqualTo(1), "many changes report their union");
            Assert.That(reports[0].min.x, Is.LessThanOrEqualTo(-5f), "union holds the first");
            Assert.That(reports[0].max.x, Is.GreaterThanOrEqualTo(99f), "union holds the last");
        }

        [Test]
        public void DefaultSinkLogsChangesInTheCasterScene()
        {
            VgMeshData rock = MakeMesh(2, 1f);
            Shadows.LoogaShadowCasterScene previous = Shadows.LoogaShadowCasters.Scene;
            var casterScene = new Shadows.LoogaShadowCasterScene();
            try
            {
                Shadows.LoogaShadowCasters.Scene = casterScene;
                using var scene = new VgScene();
                int first = scene.Add(Instance(rock, Matrix4x4.identity, true));
                int second = scene.Add(Instance(rock, Matrix4x4.Translate(Vector3.right * 20f), true));
                scene.Flush();
                long sequence = casterScene.ChangeSequence;
                scene.SetTransform(first, Matrix4x4.Translate(Vector3.up * 5f));
                scene.SetTransform(second, Matrix4x4.Translate(Vector3.up * 5f + Vector3.right * 20f));
                scene.Flush();
                Assert.That(casterScene.ChangeSequence - sequence, Is.EqualTo(4), "old and new bounds of two moves");
            }
            finally
            {
                Shadows.LoogaShadowCasters.Scene = previous;
                casterScene.Dispose();
            }
        }

        [Test]
        public void UnchangedFlushCostDoesNotFollowInstances()
        {
            VgMeshData rock = MakeMesh(2, 1f);
            double small = FlushTime(rock, 100);
            double large = FlushTime(rock, 10000);
            Debug.Log($"[VG scene] unchanged flush: {small * 1e3:F2} us at 100 instances, {large * 1e3:F2} us at 10,000");
            Assert.That(large, Is.LessThan(0.005), "10,000 unchanged instances: under 5 us");
            Assert.That(large, Is.LessThan(small * 4 + 0.001), "no growth with the instance count");

            // A changed instance costs a record copy, a bounds compare and its share of one upload.
            using var scene = new VgScene { ChangeSink = null };
            var handles = new List<int>();
            for (int index = 0; index < 10000; index++)
            {
                handles.Add(scene.Add(Instance(rock, Matrix4x4.Translate(new Vector3(index, 0f, 0f)), true)));
            }
            scene.Flush();
            var watch = System.Diagnostics.Stopwatch.StartNew();
            foreach (int handle in handles)
            {
                scene.SetTransform(handle, Matrix4x4.Translate(new Vector3(handle, 1f, 0f)));
            }
            double moveMilliseconds = watch.Elapsed.TotalMilliseconds;
            watch.Restart();
            scene.Flush();
            double flushMilliseconds = watch.Elapsed.TotalMilliseconds;
            Debug.Log($"[VG scene] 10,000 moves: SetTransform {moveMilliseconds:F2} ms, flush {flushMilliseconds:F2} ms");
            Assert.That(scene.LastFlushUploads, Is.EqualTo(10000));
        }

        [Test]
        public void MeshLeavesThePoolWithItsLastInstance()
        {
            VgMeshData rock = MakeMesh(2, 1f);
            using var scene = new VgScene { ChangeSink = null };
            int first = scene.Add(Instance(rock, Matrix4x4.identity, true));
            int second = scene.Add(Instance(rock, Matrix4x4.identity, true));
            scene.Flush();
            int offset = scene.GetMeshOffset(rock);
            Assert.That(scene.MeshWords, Is.GreaterThan(0));
            scene.Remove(first);
            Assert.That(scene.MeshCount, Is.EqualTo(1), "one instance still uses the mesh");
            scene.Remove(second);
            Assert.That(scene.MeshCount, Is.Zero);
            Assert.That(scene.MeshWords, Is.Zero, "the pool range is free");
            scene.Flush();
            scene.Add(Instance(rock, Matrix4x4.identity, true));
            scene.Flush();
            Assert.That(scene.GetMeshOffset(rock), Is.EqualTo(offset), "the free range is used again");
        }

        [Test]
        public void MeshUploadsSpreadOverFlushesAndInstancesWaitForTheirMesh()
        {
            VgMeshData first = MakeMesh(2, 1f);
            VgMeshData second = MakeMesh(2, 1.5f);
            using var scene = new VgScene { ChangeSink = null, MeshUploadBytesPerFrame = 4 };
            int frame = 0;
            scene.UploadFrame = () => frame++;
            scene.Add(Instance(first, Matrix4x4.identity, true));
            int waiting = scene.Add(Instance(second, Matrix4x4.identity, true));
            Assert.That(scene.IsMeshResident(waiting), Is.False, "before the first flush");
            scene.Flush();
            Assert.That(scene.IsMeshResident(waiting), Is.False, "the mesh waits for the next flush");
            Assert.That(scene.LastFlushMeshes, Is.EqualTo(1), "a flush uploads at least one mesh");
            Assert.That(scene.PendingMeshCount, Is.EqualTo(1));
            Assert.That(scene.LastFlushUploads, Is.EqualTo(1), "only the instance with a resident mesh");
            Assert.That(scene.PendingUploadCount, Is.EqualTo(1), "the other instance waits for its mesh");
            Assert.That(scene.GetMeshOffset(second), Is.EqualTo(-1));

            scene.SetTransform(waiting, Matrix4x4.Translate(Vector3.up));
            Assert.That(scene.PendingUploadCount, Is.EqualTo(1), "a waiting instance is queued once");
            scene.Flush();
            Assert.That(scene.LastFlushMeshes, Is.EqualTo(1));
            Assert.That(scene.PendingMeshCount, Is.Zero);
            Assert.That(scene.LastFlushUploads, Is.EqualTo(1));
            Assert.That(scene.PendingUploadCount, Is.Zero);
            Assert.That(scene.IsMeshResident(waiting), Is.True);
            CheckGpu(scene, first, second);
        }

        // A start of a cluster stream outside the stream: the data of the cluster cannot be read.
        internal const uint WrongStart = 1u << 28;

        // One mesh that cannot upload stopped all virtual geometry before: each flush tried it again and threw.
        [Test]
        public void AMeshThatCannotUploadDoesNotStopTheOthers()
        {
            VgMeshData first = MakeMesh(2, 1f);
            VgMeshData broken = MakeMesh(3, 1.5f);
            VgMeshData last = MakeMesh(2, 2f);
            broken.Clusters[^1].TriangleStart = WrongStart;
            using var scene = new VgScene { ChangeSink = null };
            scene.Add(Instance(first, Matrix4x4.identity, true));
            scene.Flush();
            long words = scene.MeshWords;
            int bad = scene.Add(Instance(broken, Matrix4x4.identity, true));
            using (var log = new VgExpectedLog(LogType.Error, "a mesh cannot upload.*" + _material.name))
            {
                scene.Flush();
                log.AssertLogged();
            }
            Assert.That(scene.MeshWords, Is.EqualTo(words), "the pool ranges of the broken mesh are free");
            // No later flush reports it again: an unexpected error fails the test.
            scene.Flush();
            int good = scene.Add(Instance(last, Matrix4x4.identity, true));
            scene.Flush();
            Assert.That(scene.IsMeshResident(good), Is.True);
            Assert.That(scene.IsMeshResident(bad), Is.False);
            Assert.That(scene.PendingMeshCount, Is.Zero);
            Assert.That(scene.PendingUploadCount, Is.Zero, "nothing waits for the broken mesh");
            scene.SetTransform(bad, Matrix4x4.Translate(Vector3.up));
            scene.Flush();
            Assert.That(scene.PendingUploadCount, Is.Zero);
            scene.Remove(bad);
            scene.Flush();
            CheckGpu(scene, first, last);
        }

        [Test]
        public void MeshPoolBudgetRefusesANewMeshClearly()
        {
            VgMeshData first = MakeMesh(2, 1f);
            VgMeshData second = MakeMesh(2, 1.5f);
            using var scene = new VgScene { ChangeSink = null };
            scene.Add(Instance(first, Matrix4x4.identity, true));
            long one = scene.MeshBytes;
            scene.MeshPoolBudgetBytes = one + one / 2;
            Assert.DoesNotThrow(() => scene.Add(Instance(first, Matrix4x4.identity, true)), "a resident mesh");
            int before = scene.InstanceCount;
            Assert.That(() => scene.Add(Instance(second, Matrix4x4.identity, true)),
                Throws.InvalidOperationException.With.Message.Contains("budget"));
            Assert.That(scene.InstanceCount, Is.EqualTo(before), "a refusal changes nothing");
            Assert.That(scene.MeshBytes, Is.EqualTo(one));
            scene.MeshPoolBudgetBytes = 0;
            Assert.DoesNotThrow(() => scene.Add(Instance(second, Matrix4x4.identity, true)), "no budget");
            scene.Flush();
            CheckGpu(scene, first, second);
        }

        [Test]
        public void FlushesOfOneFrameShareTheUploadBudget()
        {
            VgMeshData first = MakeMesh(2, 1f);
            VgMeshData second = MakeMesh(2, 1.5f);
            using var scene = new VgScene { ChangeSink = null, MeshUploadBytesPerFrame = 4 };
            int frame = 7;
            scene.UploadFrame = () => frame;
            scene.UploadBudgetSeconds = 3600.0;
            scene.Add(Instance(first, Matrix4x4.identity, true));
            scene.Add(Instance(second, Matrix4x4.identity, true));
            scene.Flush();
            Assert.That(scene.LastFlushMeshes, Is.EqualTo(1), "a frame uploads at least one mesh");
            scene.Flush();
            Assert.That(scene.LastFlushMeshes, Is.Zero, "the second flush of the frame has no budget left");
            frame++;
            scene.Flush();
            Assert.That(scene.LastFlushMeshes, Is.EqualTo(1), "the next frame uploads again");
            CheckGpu(scene, first, second);
        }

        [Test]
        public void ReusedHandleWaitingForItsMeshIsDeadOnTheGpu()
        {
            VgMeshData old = MakeMesh(2, 1f);
            VgMeshData earlier = MakeMesh(2, 1.5f);
            VgMeshData later = MakeMesh(2, 2f);
            using var scene = new VgScene { ChangeSink = null, MeshUploadBytesPerFrame = 4 };
            int frame = 0;
            scene.UploadFrame = () => frame++;
            int removed = scene.Add(Instance(old, Matrix4x4.identity, true));
            scene.Flush();
            scene.Add(Instance(earlier, Matrix4x4.identity, true));
            scene.Remove(removed);
            int reused = scene.Add(Instance(later, Matrix4x4.identity, true));
            Assert.That(reused, Is.EqualTo(removed), "the new instance takes the free handle");
            scene.Flush();
            Assert.That(scene.LastFlushMeshes, Is.EqualTo(1), "only the earlier mesh");
            Assert.That(scene.LastFlushUploads, Is.EqualTo(2), "the ready instance and a dead record for the reused handle");
            Assert.That(scene.PendingUploadCount, Is.EqualTo(1));
            var instances = new uint[scene.InstanceHighWater * VgScene.InstanceWords];
            scene.Instances.GetData(instances, 0, 0, instances.Length);
            Assert.That(instances[reused * VgScene.InstanceWords + 24], Is.EqualTo(VgScene.DeadMesh),
                "the old mesh range is free, so the GPU record must not point at it");

            scene.Flush();
            Assert.That(scene.PendingUploadCount, Is.Zero);
            CheckGpu(scene, earlier, later);
        }

        [Test]
        public void MeshPoolShrinksWhenMeshesGo()
        {
            using var scene = new VgScene { ChangeSink = null };
            VgMeshData small = MakeMesh(2, 1f);
            int kept = scene.Add(Instance(small, Matrix4x4.identity, false));
            scene.Flush();
            int minimum = scene.MeshPoolWords;
            var meshes = new List<VgMeshData>();
            var handles = new List<int>();
            for (int index = 0; scene.MeshPoolWords < minimum * 8; index++)
            {
                Assert.That(index, Is.LessThan(400), "the pool did not grow");
                meshes.Add(MakeMesh(4, 1f + index * 0.01f));
                handles.Add(scene.Add(Instance(meshes[index], Matrix4x4.identity, false)));
                scene.Flush();
            }
            int grown = scene.MeshPoolWords;

            foreach (int handle in handles)
            {
                scene.Remove(handle);
            }
            scene.Flush();
            Assert.That(scene.MeshPoolWords, Is.LessThan(grown / 4), "the pool shrank");
            Assert.That(scene.MeshPoolWords, Is.GreaterThanOrEqualTo(scene.MeshWords));
            CheckMeshWords(scene, small);

            scene.Remove(kept);
            scene.Flush();
            Assert.That(scene.MeshPoolWords, Is.EqualTo(minimum), "an empty pool keeps only the minimum");

            scene.Add(Instance(meshes[0], Matrix4x4.identity, false));
            scene.Flush();
            CheckMeshWords(scene, meshes[0]);
        }

        [Test]
        public void PoolGrowthKeepsResidentMeshes()
        {
            using var scene = new VgScene { ChangeSink = null };
            var meshes = new List<VgMeshData>();
            meshes.Add(MakeMesh(3, 1f));
            scene.Add(Instance(meshes[0], Matrix4x4.identity, false));
            scene.Flush();
            int poolBefore = scene.MeshPoolWords;
            for (int index = 1; scene.MeshPoolWords == poolBefore; index++)
            {
                meshes.Add(MakeMesh(3, 1f + index * 0.01f));
                scene.Add(Instance(meshes[index], Matrix4x4.identity, false));
                scene.Flush();
                Assert.That(index, Is.LessThan(200), "the pool did not grow");
            }
            Assert.That(scene.MeshPoolWords, Is.GreaterThan(poolBefore), "the pool grew");
            foreach (VgMeshData mesh in meshes)
            {
                CheckMeshWords(scene, mesh);
            }
        }

        [Test]
        public void InstanceBufferGrowsTwice()
        {
            VgMeshData rock = MakeMesh(2, 1f);
            using var scene = new VgScene { ChangeSink = null };
            for (int index = 0; index < 10; index++)
            {
                scene.Add(Instance(rock, Matrix4x4.Translate(Vector3.right * index), false));
            }
            scene.Flush();
            // The first buffer holds 256 slots; 600 instances grow it twice.
            for (int index = 10; index < 600; index++)
            {
                scene.Add(Instance(rock, Matrix4x4.Translate(Vector3.right * index), false));
                if (index == 300) scene.Flush();
            }
            scene.Flush();
            CheckGpu(scene, rock);
            int slots = scene.Instances.count * scene.Instances.stride / 4 / VgScene.InstanceWords;
            var words = new uint[slots * VgScene.InstanceWords];
            scene.Instances.GetData(words, 0, 0, words.Length);
            for (int slot = scene.InstanceHighWater; slot < slots; slot++)
            {
                Assert.That(words[slot * VgScene.InstanceWords + 24], Is.EqualTo(VgScene.DeadMesh), $"slot {slot} is free");
            }
        }

        [Test]
        public void SetMaterialsMovesTheInstanceToAnotherBin()
        {
            VgMeshData rock = MakeMesh(2, 1f);
            var other = new Material(_material);
            try
            {
                using var scene = new VgScene { ChangeSink = null };
                int handle = scene.Add(Instance(rock, Matrix4x4.identity, false));
                scene.Flush();
                scene.SetMaterials(handle, new[] { other });
                scene.Flush();
                Assert.That(scene.MaterialBinCount, Is.EqualTo(1), "the old bin left with its last instance");
                Assert.That(scene.GetMaterialSet((int)scene.GetRecord(handle)[25])[0], Is.SameAs(other));
                CheckGpu(scene, rock);
                Assert.Throws<ArgumentException>(() => scene.SetMaterials(handle, Array.Empty<Material>()));
            }
            finally
            {
                Object.DestroyImmediate(other);
            }
        }

        [Test]
        public void MaterialBinsFollowTheLiveMaterials()
        {
            VgMeshData rock = MakeMesh(2, 1f);
            var other = new Material(_material);
            var noResolve = new Material(Shader.Find("Hidden/InternalErrorShader"));
            try
            {
                using var scene = new VgScene { ChangeSink = null };
                int first = scene.Add(Instance(rock, Matrix4x4.identity, false));
                scene.Add(Instance(rock, Matrix4x4.identity, false));
                Assert.That(scene.MaterialBinCount, Is.EqualTo(1), "one material, one bin");
                VgInstance second = Instance(rock, Matrix4x4.identity, false);
                second.Materials = new[] { other };
                int secondHandle = scene.Add(second);
                Assert.That(scene.MaterialBinCount, Is.EqualTo(2));
                Assert.That(scene.GetMaterialBin(1), Is.SameAs(other));
                scene.Remove(secondHandle);
                Assert.That(scene.MaterialBinCount, Is.EqualTo(1), "the bin leaves with its last instance");
                Assert.That(scene.GetMaterialBin(1), Is.Null);
                scene.Remove(first);
                Assert.That(scene.MaterialBinCount, Is.EqualTo(1), "the other instance keeps the bin");

                VgInstance rejected = Instance(rock, Matrix4x4.identity, false);
                rejected.Materials = new[] { noResolve };
                int countBefore = scene.InstanceCount;
                Assert.Throws<ArgumentException>(() => scene.Add(rejected), "a material without a VgResolve pass");
                Assert.That(scene.InstanceCount, Is.EqualTo(countBefore), "the rejected instance changes nothing");
                Assert.That(scene.MaterialBinCount, Is.EqualTo(1));
            }
            finally
            {
                Object.DestroyImmediate(other);
                Object.DestroyImmediate(noResolve);
            }
        }

        [Test]
        public void MaterialBinTableMatchesTheSets()
        {
            VgMeshData rock = MakeMesh(2, 1f);
            var materials = new List<Material>();
            try
            {
                using var scene = new VgScene { ChangeSink = null };
                var handles = new List<int>();
                for (int index = 0; index < 40; index++)
                {
                    materials.Add(new Material(_material));
                    VgInstance instance = Instance(rock, Matrix4x4.identity, false);
                    instance.Materials = new[] { materials[index] };
                    handles.Add(scene.Add(instance));
                }
                scene.Remove(handles[3]);
                scene.Remove(handles[17]);
                scene.Flush();
                var words = new uint[scene.MaterialBins.count];
                scene.MaterialBins.GetData(words);
                for (int index = 0; index < handles.Count; index++)
                {
                    if (!scene.IsLive(handles[index])) continue;

                    int set = (int)scene.GetRecord(handles[index])[25];
                    uint bin = words[set * VgScene.MaterialSetWords];
                    Assert.That(scene.GetMaterialBin((int)bin), Is.SameAs(materials[index]), $"instance {index}");
                    Assert.That(words[set * VgScene.MaterialSetWords + 1], Is.EqualTo(VgScene.NoBin), "unused slot");
                }
            }
            finally
            {
                materials.ForEach(Object.DestroyImmediate);
            }
        }

        // The table grows after a flush (more than the first 16 sets): the old buffer is released after its size is read.
        [Test]
        public void MaterialBinTableGrowsAfterAFlush()
        {
            VgMeshData rock = MakeMesh(2, 1f);
            var materials = new List<Material>();
            try
            {
                using var scene = new VgScene { ChangeSink = null };
                var handles = new List<int>();
                for (int index = 0; index < 40; index++)
                {
                    materials.Add(new Material(_material));
                    VgInstance instance = Instance(rock, Matrix4x4.identity, false);
                    instance.Materials = new[] { materials[index] };
                    handles.Add(scene.Add(instance));
                    if (index == 9) scene.Flush();
                }
                Assert.DoesNotThrow(() => scene.Flush(), "grow after a flush");
                Assert.DoesNotThrow(() => scene.Flush(), "the next flush");
                var words = new uint[scene.MaterialBins.count];
                scene.MaterialBins.GetData(words);
                for (int index = 0; index < handles.Count; index++)
                {
                    int set = (int)scene.GetRecord(handles[index])[25];
                    uint bin = words[set * VgScene.MaterialSetWords];
                    Assert.That(scene.GetMaterialBin((int)bin), Is.SameAs(materials[index]), $"instance {index}");
                }
            }
            finally
            {
                materials.ForEach(Object.DestroyImmediate);
            }
        }

        [Test]
        public void MaterialBinLimitRejectsTheNextMaterial()
        {
            VgMeshData rock = MakeMesh(2, 1f);
            var materials = new List<Material>();
            try
            {
                using var scene = new VgScene { ChangeSink = null };
                for (int index = 0; index <= VgScene.MaximumMaterialBins; index++)
                {
                    materials.Add(new Material(_material));
                }
                for (int index = 0; index < VgScene.MaximumMaterialBins; index++)
                {
                    VgInstance instance = Instance(rock, Matrix4x4.identity, false);
                    instance.Materials = new[] { materials[index] };
                    scene.Add(instance);
                }
                VgInstance extra = Instance(rock, Matrix4x4.identity, false);
                extra.Materials = new[] { materials[VgScene.MaximumMaterialBins] };
                Assert.Throws<ArgumentException>(() => scene.Add(extra), "one bin past the limit");
                extra.Materials = new[] { materials[0] };
                Assert.DoesNotThrow(() => scene.Add(extra), "a material that already has a bin");
                Assert.That(scene.MaterialBinCount, Is.EqualTo(VgScene.MaximumMaterialBins));
            }
            finally
            {
                materials.ForEach(Object.DestroyImmediate);
            }
        }
        #endregion

        #region Checks
        internal static void CheckGpu(VgScene scene, params VgMeshData[] meshes)
        {
            var instances = new uint[scene.InstanceHighWater * VgScene.InstanceWords];
            scene.Instances.GetData(instances, 0, 0, instances.Length);
            for (int slot = 0; slot < scene.InstanceHighWater; slot++)
            {
                ReadOnlySpan<uint> record = scene.GetRecord(slot);
                for (int word = 0; word < VgScene.InstanceWords; word++)
                {
                    if (instances[slot * VgScene.InstanceWords + word] != record[word])
                    {
                        Assert.Fail($"instance {slot} word {word}: GPU {instances[slot * VgScene.InstanceWords + word]}, " +
                            $"CPU {record[word]}");
                    }
                }
                if (scene.IsLive(slot))
                {
                    Assert.That(record[24], Is.LessThan((uint)scene.MeshSlotCount), $"instance {slot}: mesh slot");
                }
                else
                {
                    Assert.That(record[24], Is.EqualTo(VgScene.DeadMesh), $"instance {slot}: free slot");
                }
            }
            foreach (VgMeshData mesh in meshes)
            {
                CheckMeshWords(scene, mesh);
            }
        }

        // The mesh range holds the clusters and the streams, and the table entry points at them. Each stream starts at a
        // 16-byte row and ends with zero padding to a whole row. The GPU cluster records have absolute stream starts and
        // the grid step in the group word.
        private static void CheckMeshWords(VgScene scene, VgMeshData mesh)
        {
            if (VgScene.PagedMeshData)
            {
                CheckPagedMeshWords(scene, mesh);
                return;
            }
            int clusterWords = VgCluster.Stride / 4;
            var expected = new List<uint>(MemoryMarshal.Cast<VgCluster, uint>(mesh.Clusters.AsSpan()).ToArray());

            int AddStream(IEnumerable<uint> stream)
            {
                int start = expected.Count;
                expected.AddRange(stream);
                while (expected.Count % 4 != 0)
                {
                    expected.Add(0u);
                }
                return start;
            }

            int positionBase = AddStream(mesh.Positions);
            int attributeBase = AddStream(mesh.Attributes);
            int rangeBase = AddStream(mesh.AttributeRanges);
            int triangleBase = AddStream(mesh.Triangles);

            int offset = scene.GetMeshOffset(mesh);
            Assert.That(offset % clusterWords, Is.Zero, "the range starts at a whole cluster record");
            int positionWord = (int)Marshal.OffsetOf<VgCluster>(nameof(VgCluster.PositionStart)) / 4;
            int attributeWord = (int)Marshal.OffsetOf<VgCluster>(nameof(VgCluster.AttributeStart)) / 4;
            int triangleWord = (int)Marshal.OffsetOf<VgCluster>(nameof(VgCluster.TriangleStart)) / 4;
            int groupWord = (int)Marshal.OffsetOf<VgCluster>(nameof(VgCluster.Group)) / 4;
            for (int record = 0; record < mesh.Clusters.Length * clusterWords; record += clusterWords)
            {
                expected[record + positionWord] += (uint)(offset + positionBase);
                expected[record + attributeWord] += (uint)(offset + attributeBase);
                expected[record + triangleWord] += (uint)(offset + triangleBase);
                expected[record + groupWord] = (uint)BitConverter.SingleToInt32Bits(mesh.PositionStep);
            }

            var words = new uint[expected.Count];
            scene.MeshData.GetData(words, 0, offset, words.Length);
            Assert.That(words, Is.EqualTo(expected.ToArray()), "mesh words");

            var table = new uint[VgScene.MeshEntryWords];
            scene.MeshTable.GetData(table, 0, scene.GetMeshSlot(mesh) * VgScene.MeshEntryWords, table.Length);
            Assert.That(table[0], Is.EqualTo((uint)offset), "cluster start");
            Assert.That(table[1], Is.EqualTo((uint)mesh.Clusters.Length), "cluster count");
            Assert.That(table[2], Is.EqualTo((uint)(offset + positionBase)), "position base");
            Assert.That(table[3], Is.EqualTo((uint)(offset + attributeBase)), "attribute base");
            Assert.That(table[4], Is.EqualTo((uint)(offset + rangeBase)), "range base");
            Assert.That(table[5], Is.EqualTo((uint)(offset + triangleBase)), "triangle base");
            for (int stream = 2; stream <= 5; stream++)
            {
                Assert.That(table[stream] % 4u, Is.Zero, $"stream {stream} starts at a 16-byte row");
            }
            Assert.That(BitConverter.Int32BitsToSingle((int)table[11]), Is.EqualTo(mesh.PositionStep), "step");
            float brickError = VgScene.NoBrickError;
            foreach (VgCluster cluster in mesh.Clusters)
            {
                if (cluster.IsBrick) brickError = Math.Min(brickError, cluster.LodError);
            }
            Assert.That(BitConverter.Int32BitsToSingle((int)table[28]), Is.EqualTo(brickError), "smallest brick error");
            if (mesh.Assembly == null) CheckHierarchyWords(scene, mesh, table, offset + expected.Count);
        }

        // A paged mesh (VgScene.PagedMeshData, VgPageLayout): the cluster records, then the attribute ranges and the
        // hierarchy in the resident range; each record points into its page, where the cluster words are unchanged.
        private static void CheckPagedMeshWords(VgScene scene, VgMeshData mesh)
        {
            int clusterWords = VgCluster.Stride / 4;
            int offset = scene.GetMeshOffset(mesh);
            Assert.That(offset % clusterWords, Is.Zero, "the range starts at a whole cluster record");
            int positionWord = (int)Marshal.OffsetOf<VgCluster>(nameof(VgCluster.PositionStart)) / 4;
            int attributeWord = (int)Marshal.OffsetOf<VgCluster>(nameof(VgCluster.AttributeStart)) / 4;
            int triangleWord = (int)Marshal.OffsetOf<VgCluster>(nameof(VgCluster.TriangleStart)) / 4;
            int groupWord = (int)Marshal.OffsetOf<VgCluster>(nameof(VgCluster.Group)) / 4;
            uint[] source = MemoryMarshal.Cast<VgCluster, uint>(mesh.Clusters.AsSpan()).ToArray();
            var records = new uint[source.Length];
            scene.MeshData.GetData(records, 0, offset, records.Length);
            for (int index = 0; index < mesh.Clusters.Length; index++)
            {
                VgCluster cluster = mesh.Clusters[index];
                int record = index * clusterWords;
                for (int word = 0; word < clusterWords; word++)
                {
                    bool start = word == attributeWord || word == triangleWord ||
                        word == positionWord && !cluster.IsBrick;
                    if (start) continue;
                    uint value = word == groupWord ? (uint)BitConverter.SingleToInt32Bits(mesh.PositionStep) :
                        source[record + word];
                    Assert.That(records[record + word], Is.EqualTo(value), $"word {word} of cluster record {index}");
                }
                CheckSlice(scene, mesh.Positions, cluster.PositionStart, records[record + positionWord],
                    VgPageLayout.PositionWords(cluster), $"positions of cluster {index}");
                CheckSlice(scene, mesh.Attributes, cluster.AttributeStart, records[record + attributeWord],
                    VgPageLayout.AttributeWords(cluster), $"attributes of cluster {index}");
                CheckSlice(scene, mesh.Triangles, cluster.TriangleStart, records[record + triangleWord],
                    VgPageLayout.TriangleWords(cluster), $"triangles of cluster {index}");
            }

            var table = new uint[VgScene.MeshEntryWords];
            scene.MeshTable.GetData(table, 0, scene.GetMeshSlot(mesh) * VgScene.MeshEntryWords, table.Length);
            Assert.That(table[0], Is.EqualTo((uint)offset), "cluster start");
            Assert.That(table[1], Is.EqualTo((uint)mesh.Clusters.Length), "cluster count");
            int rangeBase = offset + mesh.Clusters.Length * clusterWords;
            Assert.That(table[4], Is.EqualTo((uint)rangeBase), "range base after the records");
            Assert.That(ReadWords(scene, rangeBase, mesh.AttributeRanges.Length), Is.EqualTo(mesh.AttributeRanges),
                "attribute ranges");
            Assert.That(BitConverter.Int32BitsToSingle((int)table[11]), Is.EqualTo(mesh.PositionStep), "step");
            int hierarchy = rangeBase + (mesh.AttributeRanges.Length + 3) / 4 * 4;
            if (mesh.Assembly == null) CheckHierarchyWords(scene, mesh, table, hierarchy);
        }

        // The words of a cluster stream at its new start equal the words at its start in the mesh data.
        private static void CheckSlice(VgScene scene, VgWords stream, uint start, uint gpuStart, int count, string label)
        {
            if (count == 0) return;
            uint[] expected = stream.AsSpan(start, count).ToArray();
            Assert.That(ReadWords(scene, (int)gpuStart, count), Is.EqualTo(expected), label);
        }

        // Words of the mesh pool. The pool reads whole 16-byte rows.
        private static uint[] ReadWords(VgScene scene, int start, int count)
        {
            int first = start / 4 * 4;
            int end = (start + count + 3) / 4 * 4;
            var rows = new uint[end - first];
            scene.MeshData.GetData(rows, 0, first, rows.Length);
            var words = new uint[count];
            Array.Copy(rows, start - first, words, 0, count);
            return words;
        }

        // The cluster hierarchy follows the streams (LoogaVgCull.compute VgSelectNodes): table word 29 is its first word,
        // word 30 the node count | depth << 24; each child holds its spheres, errors, the child node or first leaf entry
        // and the node marker or leaf cluster count; then the leaf entries.
        private static void CheckHierarchyWords(VgScene scene, VgMeshData mesh, uint[] table, int start)
        {
            VgClusterHierarchy hierarchy = VgClusterHierarchy.Build(mesh.Clusters);
            Assert.That(table[29], Is.EqualTo((uint)start), "hierarchy start");
            Assert.That(table[30], Is.EqualTo((uint)hierarchy.NodeCount | (uint)hierarchy.Depth << 24), "nodes, depth");
            int childWords = VgScene.HierarchyChildWords;
            int nodeWords = hierarchy.NodeCount * VgClusterHierarchy.Fanout * childWords;
            // Whole 16-byte rows: the pool is a structured buffer of rows.
            var words = new uint[(nodeWords + hierarchy.Clusters.Length + 3) / 4 * 4];
            scene.MeshData.GetData(words, 0, start, words.Length);
            float Float(int word) => BitConverter.Int32BitsToSingle((int)words[word]);
            for (int node = 0; node < hierarchy.NodeCount; node++)
            {
                for (int index = 0; index < VgClusterHierarchy.Fanout; index++)
                {
                    int word = (node * VgClusterHierarchy.Fanout + index) * childWords;
                    if (index >= hierarchy.ChildCounts[node])
                    {
                        Assert.That(words[word + 15], Is.Zero, "an unused child is zero");
                        continue;
                    }
                    VgClusterHierarchy.Child child = hierarchy.Children[node * VgClusterHierarchy.Fanout + index];
                    Assert.That(new Vector4(Float(word), Float(word + 1), Float(word + 2), Float(word + 3)),
                        Is.EqualTo(child.Bounds), "bounds");
                    Assert.That(Float(word + 7), Is.EqualTo(child.LodBounds.w), "LOD sphere radius");
                    Assert.That(Float(word + 11), Is.EqualTo(child.ParentBounds.w), "parent sphere radius");
                    Assert.That(Float(word + 12), Is.EqualTo(child.MinLodError), "smallest LOD error");
                    Assert.That(Float(word + 13), Is.EqualTo(child.MaxParentError), "largest parent error");
                    Assert.That(words[word + 14], Is.EqualTo((uint)(child.IsLeaf ? child.ClusterStart : child.Node)));
                    Assert.That(words[word + 15], Is.EqualTo(child.IsLeaf ? (uint)child.ClusterCount : 0xFFFFFFFFu));
                }
            }
            for (int entry = 0; entry < hierarchy.Clusters.Length; entry++)
            {
                Assert.That(words[nodeWords + entry], Is.EqualTo((uint)hierarchy.Clusters[entry]), "leaf entry");
            }
        }

        private double FlushTime(VgMeshData rock, int instances)
        {
            using var scene = new VgScene { ChangeSink = null };
            for (int index = 0; index < instances; index++)
            {
                scene.Add(Instance(rock, Matrix4x4.Translate(new Vector3(index, 0f, 0f)), true));
            }
            scene.Flush();
            var watch = System.Diagnostics.Stopwatch.StartNew();
            const int Rounds = 10000;
            for (int round = 0; round < Rounds; round++)
            {
                scene.Flush();
            }
            return watch.Elapsed.TotalMilliseconds / Rounds;
        }
        #endregion

        #region Sources
        private VgInstance Instance(VgMeshData mesh, Matrix4x4 matrix, bool castShadows)
        {
            return new VgInstance
            {
                Mesh = mesh,
                LocalToWorld = matrix,
                Materials = new[] { _material },
                CastShadows = castShadows,
                Layer = 3,
                RenderingLayerMask = 1u
            };
        }

        internal static VgMeshData MakeMesh(int subdivisions, float scale)
        {
            ClusterDagTests.MakeNoisyRock(subdivisions, out Vector3[] positions, out Vector3[] normals, out int[] indices);
            for (int index = 0; index < positions.Length; index++)
            {
                positions[index] *= scale;
            }
            var source = new VgMeshSource
            {
                Positions = positions,
                Normals = Array.ConvertAll(normals, normal => new Vector4(normal.x, normal.y, normal.z, 1f)),
                Indices = indices
            };
            return VgMeshBuilder.Build(source, VgMeshSettings.Default);
        }

        private static Matrix4x4 RandomMatrix(System.Random random)
        {
            var position = new Vector3((float)random.NextDouble() * 1000f, (float)random.NextDouble() * 50f,
                (float)random.NextDouble() * 1000f);
            Quaternion rotation = Quaternion.Euler((float)random.NextDouble() * 360f, (float)random.NextDouble() * 360f,
                (float)random.NextDouble() * 360f);
            float scale = 0.5f + (float)random.NextDouble() * 2f;
            // Some instances are mirrored.
            var scales = new Vector3(random.Next(8) == 0 ? -scale : scale, scale, scale);
            return Matrix4x4.TRS(position, rotation, scales);
        }
        #endregion
    }
}
