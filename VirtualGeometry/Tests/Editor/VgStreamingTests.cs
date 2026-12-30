using System;
using System.Collections.Generic;
using NUnit.Framework;
using UnityEngine;
using UnityEngine.Rendering;
using Object = UnityEngine.Object;

namespace LoogaSoft.VirtualGeometry.Tests
{
    // Geometry streaming (stage S3, VgScene.StreamGeometry, VgPageStreamer): a streamed mesh uploads only its root pages,
    // the cut draws the parent level where pages are missing and requests them, installs keep the streaming rules, and a
    // mesh with all pages installed cuts as a mesh without streaming.
    public sealed class VgStreamingTests
    {
        internal const int Size = 512;
        // Pool slots of the test scenes (128 KB each): more than the rock needs.
        internal const int TestSlots = 64;
        private static readonly float[] Distances = { 9f, 30f, 120f };

        private static VgMeshData s_Rock;
        private static VgMeshData s_FineRock;

        private static VgMeshData Rock => s_Rock ??= VgMeshBuilder.Build(VgMeshTests.MakeRockSource(5, 4f),
            VgMeshSettings.Default);

        // A finer rock with many more pages than one closure (a group and its missing parents) for the pool rules.
        private static VgMeshData FineRock => s_FineRock ??= VgMeshBuilder.Build(VgMeshTests.MakeRockSource(6, 4f),
            VgMeshSettings.Default);

        [Test]
        public void TheTestRockHasStreamingPages()
        {
            VgPageLayout layout = VgPageLayout.Build(Rock);
            Assert.That(layout.Pages.Length - layout.RootPageCount, Is.GreaterThanOrEqualTo(3), "streaming pages");
            Assert.That(VgPageStreamer.CanStream(Rock, layout), "the rock can stream");
            for (int page = layout.RootPageCount; page < layout.Pages.Length; page++)
            {
                Assert.That(layout.Pages[page].Words, Is.LessThanOrEqualTo(VgPageLayout.PageWords), "a page fits a slot");
            }
        }

        [Test]
        public void AStreamedMeshUploadsOnlyItsRootPages()
        {
            RunStreamed(scene =>
            {
                VgPageStreamer.Mesh mesh = scene.GetStreamedMesh(Rock);
                Assert.That(mesh, Is.Not.Null, "the rock streams");
                Assert.That(scene.Streamer.ResidentSlots, Is.Zero, "no streaming page is resident");
                Assert.That(scene.Streamer.FindDamage(mesh), Is.Null);
                int resident = 0;
                int leaves = 0;
                foreach (uint state in mesh.States)
                {
                    if ((state & VgPageStreamer.ResidentBit) != 0u) resident++;
                    if ((state & VgPageStreamer.StreamingLeafBit) != 0u) leaves++;
                }
                Assert.That(resident, Is.GreaterThan(0).And.LessThan(mesh.States.Length), "only the root clusters are resident");
                Assert.That(leaves, Is.GreaterThan(0), "resident clusters with missing children are streaming leaves");
                CheckStreamedWords(scene, Rock, mesh);
            });
        }

        [Test]
        public void InstallAllWritesEveryPage()
        {
            RunStreamed(scene =>
            {
                VgPageStreamer.Mesh mesh = scene.GetStreamedMesh(Rock);
                Assert.That(scene.InstallAllPages(), "the slots hold every page");
                Assert.That(scene.Streamer.FindDamage(mesh), Is.Null);
                foreach (uint state in mesh.States)
                {
                    Assert.That(state & 0xFFu, Is.EqualTo(VgPageStreamer.ResidentBit), "all resident, no streaming leaf");
                }
                CheckStreamedWords(scene, Rock, mesh);
            });
        }

        // A page with wrong data must not stop the streaming: the mesh keeps its coarser levels.
        [Test]
        public void APageThatCannotInstallKeepsTheCoarserLevels()
        {
            VgMeshData rock = VgMeshBuilder.Build(VgMeshTests.MakeRockSource(5, 4f), VgMeshSettings.Default);
            VgPageLayout layout = VgPageLayout.Build(rock);
            int streaming = Array.IndexOf(VgPageStreamer.ResidentPages(layout), false);
            rock.Clusters[layout.Pages[streaming].Clusters[0]].TriangleStart = VgSceneTests.WrongStart;
            RunStreamed(scene =>
            {
                VgPageStreamer.Mesh mesh = scene.GetStreamedMesh(rock);
                Assert.That(mesh, Is.Not.Null, "the coarse levels uploaded");
                using (var log = new VgExpectedLog(LogType.Error, "a page of a mesh cannot install"))
                {
                    Assert.That(scene.InstallAllPages(), Is.False);
                    log.AssertLogged();
                }
                Assert.That(mesh.Broken, Is.True);
                Assert.That(scene.Streamer.FindDamage(mesh), Is.Null);
                scene.Flush();
                Assert.That(scene.InstallAllPages(), Is.False, "no second try and no second error");
            }, rock);
        }

        // With every page installed, the cut of a streamed mesh equals the cut without streaming, and it asks for no
        // page.
        [Test]
        public void TheAllResidentCutEqualsTheCutWithoutStreaming()
        {
            var material = new Material(Shader.Find(VgSceneTests.TestShaderName));
            var cameraObject = new GameObject("VgStreamingTests camera") { hideFlags = HideFlags.HideAndDontSave };
            try
            {
                using var plain = new VgScene { ChangeSink = null };
                using var plainRenderer = new VgCameraRenderer(plain);
                if (!plainRenderer.IsSupported) Assert.Ignore("virtual geometry is not supported on this device");
                plain.Add(Instance(material));
                plain.Flush();

                using VgScene streamed = MakeStreamedScene(material);
                using var streamedRenderer = new VgCameraRenderer(streamed);
                Assert.That(streamed.InstallAllPages(), "all pages");
                Camera camera = MakeCamera(cameraObject);
                foreach (float distance in Distances)
                {
                    (int clusters, long triangles) expected = Select(plainRenderer, camera, distance);
                    ClearFeedback(streamed);
                    (int clusters, long triangles) actual = Select(streamedRenderer, camera, distance);
                    Assert.That(actual, Is.EqualTo(expected), $"the cut at {distance}");
                    Assert.That(FeedbackRequests(streamed), Is.Zero, $"no request at {distance}");
                }
            }
            finally
            {
                Object.DestroyImmediate(cameraObject);
                Object.DestroyImmediate(material);
            }
        }

        // Only roots resident: a near view draws the resident levels (streaming leaves) and requests finer pages. The
        // streaming steps install them until the cut equals the cut without streaming. The rules hold after each step.
        [Test]
        public void MissingPagesDrawTheParentLevelAndStreamIn()
        {
            var material = new Material(Shader.Find(VgSceneTests.TestShaderName));
            var cameraObject = new GameObject("VgStreamingTests camera") { hideFlags = HideFlags.HideAndDontSave };
            try
            {
                using var plain = new VgScene { ChangeSink = null };
                using var plainRenderer = new VgCameraRenderer(plain);
                if (!plainRenderer.IsSupported) Assert.Ignore("virtual geometry is not supported on this device");
                plain.Add(Instance(material));
                plain.Flush();

                int frame = 0;
                using VgScene streamed = MakeStreamedScene(material, () => frame);
                using var streamedRenderer = new VgCameraRenderer(streamed);
                VgPageStreamer.Mesh mesh = streamed.GetStreamedMesh(Rock);
                Camera camera = MakeCamera(cameraObject);
                (int clusters, long triangles) expected = Select(plainRenderer, camera, Distances[0]);

                (int clusters, long triangles) first = Select(streamedRenderer, camera, Distances[0]);
                Assert.That(first.clusters, Is.GreaterThan(0), "the resident levels draw");
                Assert.That(first.triangles, Is.LessThan(expected.triangles), "coarser than the full cut");
                Assert.That(FeedbackRequests(streamed), Is.GreaterThan(0), "streaming leaves request their children");

                (int clusters, long triangles) actual = first;
                int steps = 0;
                for (int step = 0; step < 40 && actual != expected; step++)
                {
                    steps++;
                    frame++;
                    streamed.Flush();
                    AsyncGPUReadback.WaitAllRequests();
                    Assert.That(streamed.Streamer.FindDamage(mesh), Is.Null, $"step {step}");
                    actual = Select(streamedRenderer, camera, Distances[0]);
                    Assert.That(actual.clusters, Is.GreaterThan(0), $"step {step}: the view draws");
                }
                Assert.That(actual, Is.EqualTo(expected), "the cut after the installs");
                // One cut requests every level it needs (stage S4, as Unreal): no step for each level.
                Assert.That(steps, Is.LessThanOrEqualTo(2), "streaming steps to the full cut");
                CheckStreamedWords(streamed, Rock, mesh);
            }
            finally
            {
                Object.DestroyImmediate(cameraObject);
                Object.DestroyImmediate(material);
            }
        }

        // A pool of half the streaming pages under random requests and uses: the streamer keeps every rule after each
        // update, evicts, and sends each row at most once in an update.
        [Test]
        public void ASmallPoolKeepsTheStreamingRules()
        {
            RunSmallPool(false);
        }

        // The same with page loads (stage S4, a player page file): every page loads, finishes one or two updates later,
        // and one load of five fails. Loading pages keep their slots and never leave.
        [Test]
        public void ASmallPoolWithPageLoadsKeepsTheStreamingRules()
        {
            RunSmallPool(true);
        }

        private static void RunSmallPool(bool loads)
        {
            VgPageLayout layout = VgPageLayout.Build(FineRock);
            VgClusterHierarchy hierarchy = VgClusterHierarchy.Build(FineRock.Clusters);
            var streamer = new VgPageStreamer(Math.Max(2, (layout.Pages.Length - layout.RootPageCount) / 2), 1 << 20);
            VgPageStreamer.Mesh mesh = streamer.Add(FineRock, layout, VgPageStreamer.ResidentPages(layout), hierarchy, 0,
                1 << 24, 1 << 25);
            Assert.That(streamer.FindDamage(mesh), Is.Null, "after the add");
            // A short protection window, so the random uses leave pages that can leave.
            streamer.ProtectedSteps = 1;
            Assert.That(streamer.SlotCount, Is.GreaterThanOrEqualTo(8), "a pool of several closures");
            var sink = new RecordingSink { Loads = loads };
            var random = new System.Random(7);
            int loaded = 0;
            int failed = 0;
            for (int step = 1; step <= 300; step++)
            {
                // The loads of earlier updates finish (some stay for one more update).
                if (loads)
                {
                    sink.Rows.Clear();
                    for (int index = sink.Pending.Count - 1; index >= 0; index--)
                    {
                        if (random.Next(3) == 0) continue;

                        (int slot, int loadId) = sink.Pending[index];
                        sink.Pending.RemoveAt(index);
                        Assert.That(streamer.IsLoading(slot, loadId), $"step {step}: slot {slot} still loads");
                        if (random.Next(5) == 0)
                        {
                            streamer.PageFailed(slot, loadId);
                            failed++;
                        }
                        else
                        {
                            streamer.PageLoaded(slot, loadId, step, sink);
                            loaded++;
                        }
                    }
                    streamer.Flush(sink);
                    Assert.That(sink.Duplicate, Is.False, $"step {step}: a load row went twice to the sink");
                    Assert.That(streamer.FindDamage(mesh), Is.Null, $"step {step} after the loads");
                }
                streamer.BeginReadback(step - 1);
                for (int slot = 0; slot < streamer.SlotCount; slot++)
                {
                    if (random.Next(3) == 0) streamer.MarkUsed(slot, step - 1);
                }
                for (int request = 0; request < 24; request++)
                {
                    streamer.Request(mesh, random.Next(FineRock.Clusters.Length), (float)random.NextDouble() * 8f);
                }
                sink.Rows.Clear();
                streamer.Update(step, 2, sink);
                Assert.That(sink.Duplicate, Is.False, $"step {step}: a row went twice to the sink");
                Assert.That(streamer.FindDamage(mesh), Is.Null, $"step {step}");
                Assert.That(streamer.ResidentSlots, Is.LessThanOrEqualTo(streamer.SlotCount));
            }
            Assert.That(streamer.TotalInstalls, Is.GreaterThan(10), "installs");
            Assert.That(streamer.TotalEvictions, Is.GreaterThan(0), "evictions");
            if (loads)
            {
                Assert.That(loaded, Is.GreaterThan(10), "finished loads");
                Assert.That(failed, Is.GreaterThan(0), "failed loads");
                Assert.That(streamer.LoadingPages, Is.EqualTo(sink.Pending.Count), "loading pages");
            }

            streamer.Remove(mesh);
            Assert.That(streamer.ResidentSlots, Is.Zero, "the removed mesh frees its slots");
            Assert.That(streamer.MeshCount, Is.Zero);
        }

        // The last streamed mesh frees the page slots of the pool.
        [Test]
        public void RemovingTheLastStreamedMeshFreesThePageSlots()
        {
            var material = new Material(Shader.Find(VgSceneTests.TestShaderName));
            try
            {
                using VgScene scene = MakeStreamedScene(material);
                if (!scene.IsSupported) Assert.Ignore("virtual geometry is not supported on this device");
                Assert.That(scene.Streamer, Is.Not.Null);
                int used = scene.MeshWords;
                Assert.That(used, Is.GreaterThanOrEqualTo(TestSlots * VgPageLayout.PageWords), "the slots are in the pool");
                scene.Remove(0);
                scene.Flush();
                Assert.That(scene.Streamer, Is.Null, "no streamer without streamed meshes");
                Assert.That(scene.MeshWords, Is.Zero, "the pool holds nothing");
            }
            finally
            {
                Object.DestroyImmediate(material);
            }
        }

        #region Helpers
        private sealed class RecordingSink : VgPageStreamer.ISink
        {
            public readonly HashSet<int> Rows = new();
            public readonly List<(int Slot, int LoadId)> Pending = new();
            public bool Duplicate;
            // True: every page loads (BeginPage returns false), as from a page file.
            public bool Loads;

            public bool BeginPage(int slot, int loadId, VgPageStreamer.Mesh mesh, int page)
            {
                if (!Loads) return true;

                Pending.Add((slot, loadId));
                return false;
            }

            public void PageBroken(VgPageStreamer.Mesh mesh, Exception exception)
            {
                throw exception;
            }

            public void WriteRow(int row, uint x, uint y, uint z, uint w)
            {
                if (!Rows.Add(row)) Duplicate = true;
            }
        }

        private static VgInstance Instance(Material material, VgMeshData mesh = null)
        {
            return new VgInstance { Mesh = mesh ?? Rock, LocalToWorld = Matrix4x4.identity, Materials = new[] { material } };
        }

        // A scene with the rock as a streamed mesh in TestSlots slots, flushed once.
        private static VgScene MakeStreamedScene(Material material, Func<int> frame = null, VgMeshData mesh = null)
        {
            var scene = new VgScene
            {
                ChangeSink = null,
                StreamsGeometry = true,
                StreamingPoolBytes = TestSlots * VgPageLayout.PageWords * 4L
            };
            if (frame != null) scene.UploadFrame = frame;
            if (!scene.IsSupported) return scene;

            scene.Add(Instance(material, mesh));
            scene.Flush();
            return scene;
        }

        private static void RunStreamed(Action<VgScene> check, VgMeshData mesh = null)
        {
            var material = new Material(Shader.Find(VgSceneTests.TestShaderName));
            try
            {
                using VgScene scene = MakeStreamedScene(material, null, mesh);
                if (!scene.IsSupported) Assert.Ignore("virtual geometry is not supported on this device");
                check(scene);
            }
            finally
            {
                Object.DestroyImmediate(material);
            }
        }

        internal static Camera MakeCamera(GameObject cameraObject)
        {
            var camera = cameraObject.AddComponent<Camera>();
            camera.enabled = false;
            camera.fieldOfView = 60f;
            camera.nearClipPlane = 0.1f;
            camera.farClipPlane = 5000f;
            return camera;
        }

        // The main selection of a camera on the -z side of the rock: selected clusters and triangles. A view with a list
        // overflow runs again (the lists grow from the readback).
        internal static (int, long) Select(VgCameraRenderer renderer, Camera camera, float distance)
        {
            camera.transform.SetPositionAndRotation(new Vector3(0f, 0f, -distance), Quaternion.identity);
            for (int attempt = 0; ; attempt++)
            {
                using var cmd = new CommandBuffer { name = "VgStreamingTests" };
                renderer.RecordStandalone(cmd, camera, Size, Size, BuiltinRenderTextureType.None,
                    BuiltinRenderTextureType.None, VgStandaloneSteps.MainSelection);
                Graphics.ExecuteCommandBuffer(cmd);
                AsyncGPUReadback.WaitAllRequests();
                Assert.That(renderer.TryGetStatistics(camera, out VgViewStatistics statistics), "the statistics");
                if (!statistics.Overflow) return (statistics.SelectedClusters, statistics.SelectedTriangles);

                Assert.That(attempt, Is.LessThan(8), "the lists grow to the need of the view");
            }
        }

        private static void ClearFeedback(VgScene scene)
        {
            scene.StreamFeedback.SetData(new uint[1]);
        }

        // The request count that the cut wrote into the feedback (word 0).
        private static int FeedbackRequests(VgScene scene)
        {
            var count = new uint[1];
            scene.StreamFeedback.GetData(count, 0, 0, 1);
            return (int)count[0];
        }

        // The GPU words of a streamed mesh follow its streaming state: table word 31, the cluster states, the record
        // starts of resident clusters (their page words equal the mesh streams) and the hierarchy leaf rows.
        internal static void CheckStreamedWords(VgScene scene, VgMeshData data, VgPageStreamer.Mesh mesh)
        {
            var table = new uint[VgScene.MeshEntryWords];
            scene.MeshTable.GetData(table, 0, scene.GetMeshSlot(data) * VgScene.MeshEntryWords, table.Length);
            Assert.That(table[31], Is.EqualTo((uint)mesh.Key), "mesh table word 31");
            Assert.That(ReadWords(scene, mesh.StateStart, mesh.States.Length), Is.EqualTo(mesh.States), "cluster states");
            var records = ReadWords(scene, mesh.RecordStart, data.Clusters.Length * 32);
            for (int index = 0; index < data.Clusters.Length; index++)
            {
                if ((mesh.States[index] & VgPageStreamer.ResidentBit) == 0u) continue;

                VgCluster cluster = data.Clusters[index];
                int record = index * 32;
                Assert.That(records[record + 26], Is.EqualTo(cluster.VertexCount), $"vertex count of cluster {index}");
                if (!cluster.IsBrick)
                {
                    CheckSlice(scene, data.Positions, cluster.PositionStart, records[record + 24],
                        VgPageLayout.PositionWords(cluster), $"positions of cluster {index}");
                }
                CheckSlice(scene, data.Attributes, cluster.AttributeStart, records[record + 25],
                    VgPageLayout.AttributeWords(cluster), $"attributes of cluster {index}");
                CheckSlice(scene, data.Triangles, cluster.TriangleStart, records[record + 27],
                    VgPageLayout.TriangleWords(cluster), $"triangles of cluster {index}");
            }
            if (mesh.LeafRows == null) return;

            for (int leaf = 0; leaf < mesh.LeafRows.Length; leaf++)
            {
                uint[] row = ReadWords(scene, mesh.LeafRows[leaf] * 4, 4);
                uint sign = mesh.LeafCounters[leaf] > 0 ? 0x80000000u : 0u;
                Assert.That(row[0], Is.EqualTo(mesh.LeafWords[leaf * 4] | sign), $"hierarchy leaf {leaf} error sign");
                Assert.That(row[1], Is.EqualTo(mesh.LeafWords[leaf * 4 + 1]), $"hierarchy leaf {leaf} parent error");
                Assert.That(row[2], Is.EqualTo(mesh.LeafWords[leaf * 4 + 2]), $"hierarchy leaf {leaf} first entry");
                Assert.That(row[3], Is.EqualTo(mesh.LeafWords[leaf * 4 + 3]), $"hierarchy leaf {leaf} cluster count");
            }
        }

        private static void CheckSlice(VgScene scene, VgWords stream, uint start, uint gpuStart, int count, string label)
        {
            if (count == 0) return;

            uint[] expected = stream.AsSpan(start, count).ToArray();
            Assert.That(ReadWords(scene, (int)gpuStart, count), Is.EqualTo(expected), label);
        }

        // The pool has 16-byte rows: whole rows are read, then the words are cut out.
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
        #endregion
    }
}
