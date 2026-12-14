using System;
using System.Collections.Generic;
using System.IO;
using NUnit.Framework;
using UnityEngine;
using UnityEngine.Rendering;
using Object = UnityEngine.Object;

namespace LoogaSoft.VirtualGeometry.Tests
{
    // Streaming from a page file (stage S4): the asynchronous page reader, and a paged mesh that installs its pages from
    // its file through the scene as the same words as the mesh data.
    public sealed class VgPageFileStreamingTests
    {
        private readonly List<string> _files = new();

        [TearDown]
        public void DeleteFiles()
        {
            foreach (string file in _files)
            {
                if (File.Exists(file)) File.Delete(file);
            }
            _files.Clear();
        }

        [Test]
        public void TheReaderReadsPagesAtTheirOffsets()
        {
            VgMeshData data = VgPageLayoutTests.Rock;
            VgMeshData paged = Split(data, out VgPageLayout layout, out bool[] resident);
            long[] offsets = paged.Paged.PageFileOffsets(layout);
            using var reader = new VgPageReader(4);
            var expected = new Dictionary<int, uint[]>();
            var finished = new List<(int Slot, VgPageReader.Result Result)>();
            int checkedPages = 0;
            for (int page = 0; page < layout.Pages.Length; page++)
            {
                if (resident[page]) continue;

                Assert.That(reader.TryRead(paged.Paged.File, offsets[page], layout.Pages[page].Words, out int slot),
                    $"read of page {page}");
                expected[slot] = layout.WritePage(data, page);
                if (reader.FreeSlots > 0) continue;

                checkedPages += FinishAll(reader, expected, finished);
            }
            checkedPages += FinishAll(reader, expected, finished);
            Assert.That(checkedPages, Is.EqualTo(Array.FindAll(resident, value => !value).Length), "pages read");
            Assert.That(reader.FreeSlots, Is.EqualTo(4), "all staging slots free");
        }

        [Test]
        public void AReadOfAMissingFileFails()
        {
            using var reader = new VgPageReader(1);
            string path = Path.Combine(Path.GetTempPath(), "LoogaVgMissing_" + Guid.NewGuid().ToString("N"));
            Assert.That(reader.TryRead(path, 16, 64, out int slot));
            reader.WaitAll();
            var finished = new List<(int Slot, VgPageReader.Result Result)>();
            reader.Poll(finished);
            Assert.That(finished, Is.EqualTo(new[] { (slot, VgPageReader.Result.Failed) }));
            reader.Release(slot);
        }

        [Test]
        public void DisposingWaitsForTheReadsInFlight()
        {
            VgMeshData paged = Split(VgPageLayoutTests.Rock, out VgPageLayout layout, out bool[] resident);
            long[] offsets = paged.Paged.PageFileOffsets(layout);
            var reader = new VgPageReader(8);
            for (int page = 0; page < layout.Pages.Length && reader.FreeSlots > 0; page++)
            {
                if (!resident[page]) reader.TryRead(paged.Paged.File, offsets[page], layout.Pages[page].Words, out _);
            }
            Assert.That(reader.Reading, Is.GreaterThan(0), "reads in flight");
            reader.Dispose();
            Assert.That(reader.Reading, Is.Zero, "no read after the dispose");
        }

        // Every page through the file: the GPU words of the paged mesh equal the words of the mesh data.
        [Test]
        public void APagedMeshInstallsEveryPageFromItsFile()
        {
            VgMeshData paged = ReadEntry(Split(VgPageLayoutTests.Rock, out _, out _));
            RunStreamed(paged, scene =>
            {
                VgPageStreamer.Mesh mesh = scene.GetStreamedMesh(paged);
                Assert.That(mesh, Is.Not.Null, "the paged mesh streams");
                Assert.That(mesh.FileOffsets, Is.Not.Null, "it reads from its file");
                Assert.That(scene.InstallAllPages(), "the slots hold every page");
                Assert.That(scene.Streamer.LoadingPages, Is.Zero, "no page loads after the install");
                Assert.That(scene.Streamer.FindDamage(mesh), Is.Null);
                VgStreamingTests.CheckStreamedWords(scene, VgPageLayoutTests.Rock, mesh);
                Assert.That(scene.StreamingFailedLoads, Is.Zero, "failed loads");
            });
        }

        // The requested pages load asynchronously from the file, and the cut reaches the cut of the full mesh.
        [Test]
        public void APagedMeshStreamsInFromItsFile()
        {
            VgMeshData paged = ReadEntry(Split(VgPageLayoutTests.Rock, out _, out _));
            var material = new Material(Shader.Find(VgSceneTests.TestShaderName));
            var cameraObject = new GameObject("VgPageFileStreamingTests camera") { hideFlags = HideFlags.HideAndDontSave };
            try
            {
                using var plain = new VgScene { ChangeSink = null };
                using var plainRenderer = new VgCameraRenderer(plain);
                if (!plainRenderer.IsSupported) Assert.Ignore("virtual geometry is not supported on this device");
                plain.Add(Instance(VgPageLayoutTests.Rock, material));
                plain.Flush();

                int frame = 0;
                using VgScene streamed = MakeStreamedScene(paged, material, () => frame);
                using var streamedRenderer = new VgCameraRenderer(streamed);
                VgPageStreamer.Mesh mesh = streamed.GetStreamedMesh(paged);
                Camera camera = VgStreamingTests.MakeCamera(cameraObject);
                (int clusters, long triangles) expected = VgStreamingTests.Select(plainRenderer, camera, 9f);
                (int clusters, long triangles) actual = VgStreamingTests.Select(streamedRenderer, camera, 9f);
                Assert.That(actual.triangles, Is.LessThan(expected.triangles), "coarser than the full cut at the start");

                int loads = 0;
                int steps = 0;
                for (int step = 0; step < 200 && actual != expected; step++)
                {
                    steps++;
                    frame++;
                    streamed.Flush();
                    AsyncGPUReadback.WaitAllRequests();
                    loads += streamed.Streamer.LastLoads;
                    Assert.That(streamed.Streamer.FindDamage(mesh), Is.Null, $"step {step}");
                    actual = VgStreamingTests.Select(streamedRenderer, camera, 9f);
                    Assert.That(actual.clusters, Is.GreaterThan(0), $"step {step}: the view draws");
                }
                Assert.That(loads, Is.GreaterThan(0), "pages loaded from the file");
                TestContext.WriteLine($"streaming steps to the full cut: {steps}");
                Assert.That(actual, Is.EqualTo(expected), "the cut after the loads");
                VgStreamingTests.CheckStreamedWords(streamed, VgPageLayoutTests.Rock, mesh);
                Assert.That(streamed.StreamingFailedLoads, Is.Zero, "failed loads");
            }
            finally
            {
                Object.DestroyImmediate(cameraObject);
                Object.DestroyImmediate(material);
            }
        }

        // A paged mesh in a scene that does not stream reads all its pages once (the all-resident lever of a player).
        [Test]
        public void APagedMeshWithoutStreamingGetsItsFullPayload()
        {
            VgMeshData paged = ReadEntry(Split(VgPageLayoutTests.Rock, out _, out _));
            var material = new Material(Shader.Find(VgSceneTests.TestShaderName));
            try
            {
                using var scene = new VgScene { ChangeSink = null };
                if (!scene.IsSupported) Assert.Ignore("virtual geometry is not supported on this device");
                scene.Add(Instance(paged, material));
                scene.Flush();
                Assert.That(scene.GetStreamedMesh(paged), Is.Null, "the mesh does not stream");
                Assert.That(paged.Paged, Is.Null, "the data has its payload streams again");
                Assert.That(paged.Positions.Length, Is.GreaterThan(0), "positions");
            }
            finally
            {
                Object.DestroyImmediate(material);
            }
        }

        private static int FinishAll(VgPageReader reader, Dictionary<int, uint[]> expected,
            List<(int Slot, VgPageReader.Result Result)> finished)
        {
            reader.WaitAll();
            finished.Clear();
            reader.Poll(finished);
            foreach ((int slot, VgPageReader.Result result) in finished)
            {
                Assert.That(result, Is.EqualTo(VgPageReader.Result.Done), $"read of staging slot {slot}");
                uint[] words = expected[slot];
                Assert.That(reader.Words(slot, words.Length).ToArray(), Is.EqualTo(words), $"words of staging slot {slot}");
                reader.Release(slot);
            }
            return finished.Count;
        }

        private static VgInstance Instance(VgMeshData mesh, Material material)
        {
            return new VgInstance { Mesh = mesh, LocalToWorld = Matrix4x4.identity, Materials = new[] { material } };
        }

        private static VgScene MakeStreamedScene(VgMeshData mesh, Material material, Func<int> frame = null)
        {
            var scene = new VgScene
            {
                ChangeSink = null,
                StreamsGeometry = true,
                StreamingPoolBytes = VgStreamingTests.TestSlots * VgPageLayout.PageWords * 4L
            };
            if (frame != null) scene.UploadFrame = frame;
            if (!scene.IsSupported) return scene;

            scene.Add(Instance(mesh, material));
            scene.Flush();
            return scene;
        }

        private static void RunStreamed(VgMeshData mesh, Action<VgScene> check)
        {
            var material = new Material(Shader.Find(VgSceneTests.TestShaderName));
            try
            {
                using VgScene scene = MakeStreamedScene(mesh, material);
                if (!scene.IsSupported) Assert.Ignore("virtual geometry is not supported on this device");
                check(scene);
            }
            finally
            {
                Object.DestroyImmediate(material);
            }
        }

        // The data split into a paged copy and a temporary page file (a rooted path).
        private VgMeshData Split(VgMeshData data, out VgPageLayout layout, out bool[] resident)
        {
            layout = VgPageLayout.Build(data);
            resident = VgPageStreamer.ResidentPages(layout);
            string path = Path.Combine(Path.GetTempPath(), "LoogaVgPageFileTest_" + Guid.NewGuid().ToString("N") +
                VgPageFile.Extension);
            _files.Add(path);
            using var writer = new VgPageFile.Writer(path);
            return VgPagedPayload.Split(data, layout, resident, path, writer.Position, writer.Append);
        }

        private static VgMeshData ReadEntry(VgMeshData paged)
        {
            return VgMeshSerializer.Read(VgMeshSerializer.Write(paged));
        }
    }
}
