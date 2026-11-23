using System.Collections.Generic;
using LoogaSoft.VirtualGeometry.Editor;
using NUnit.Framework;
using UnityEngine;
using Object = UnityEngine.Object;

namespace LoogaSoft.VirtualGeometry.Tests
{
    /// <summary>
    /// Scale and robustness (stage B step 9f): many unique meshes with a small upload budget, the pool growth under that
    /// load, and cluster lists far too small for the view. Each case degrades or refuses clearly, without corrupt GPU
    /// data or console errors.
    /// </summary>
    public sealed class VgStressTests
    {
        [Test]
        public void ManyUniqueMeshesUploadOverFramesAndTheGpuDataStaysCorrect()
        {
            var material = new Material(Shader.Find(VgSceneTests.TestShaderName));
            using var scene = new VgScene { ChangeSink = null, MeshUploadBytesPerFrame = 64 << 10 };
            int frame = 0;
            scene.UploadFrame = () => frame++;
            try
            {
                const int MeshCount = 400;
                var meshes = new List<VgMeshData>();
                var handles = new List<int>();
                for (int index = 0; index < MeshCount; index++)
                {
                    VgMeshData mesh = VgSceneTests.MakeMesh(1, 0.5f + index * 0.01f);
                    meshes.Add(mesh);
                    handles.Add(scene.Add(new VgInstance
                    {
                        Mesh = mesh, LocalToWorld = Matrix4x4.Translate(new Vector3(index * 3f, 0f, 0f)),
                        Materials = Fill(material, mesh), CastShadows = true
                    }));
                }
                int flushes = 0;
                int largestPool = 0;
                while (scene.PendingMeshCount > 0 || scene.PendingUploadCount > 0)
                {
                    scene.Flush();
                    flushes++;
                    largestPool = Mathf.Max(largestPool, scene.MeshPoolWords);
                    Assert.That(flushes, Is.LessThan(10000), "the uploads finish");
                }
                Assert.That(scene.MeshCount, Is.EqualTo(MeshCount));
                Assert.That(flushes, Is.GreaterThan(1), "the budget spreads the load over frames");
                VgSceneTests.CheckGpu(scene, meshes.ToArray());

                // All instances go: the pool shrinks back.
                foreach (int handle in handles)
                {
                    scene.Remove(handle);
                }
                scene.Flush();
                Assert.That(scene.MeshCount, Is.Zero);
                Assert.That(scene.MeshPoolWords, Is.LessThan(largestPool), "the empty pool shrinks");
            }
            finally
            {
                Object.DestroyImmediate(material);
            }
        }

        [Test]
        public void TinyClusterListsOverflowWithoutErrors()
        {
            if (!VgScene.Default.IsSupported) Assert.Ignore("Virtual geometry does not run on this device.");

            VgBenchmarkContent content = VgBenchmarkContent.Procedural(8, 24f);
            var view = new VgBenchmarkCase("tiny lists", new Vector3(-20f, 30f, -20f), new Vector3(90f, 0f, 90f))
            {
                Width = 640, Height = 360
            };
            using var session = new VgBenchmarkSession(content);
            Color32[] full = session.Capture(view, VgDebugView.Instance);
            session.Renderer.MaximumClusterCapacity = 64;
            session.Renderer.InitialClusterCapacity = 64;
            Color32[] tiny;
            using (var log = new VgExpectedLog(LogType.Warning, "more than the maximum capacity"))
            {
                tiny = session.Capture(view, VgDebugView.Instance);
                log.AssertLogged();
            }
            int fullCovered = Covered(full);
            int tinyCovered = Covered(tiny);
            Assert.That(fullCovered, Is.GreaterThan(0));
            Assert.That(tinyCovered, Is.LessThan(fullCovered), "a full list drops clusters");
            Assert.That(session.Renderer.ClusterListCapacity, Is.LessThanOrEqualTo(64), "the lists stay at the maximum");
        }

        private static Material[] Fill(Material material, VgMeshData mesh)
        {
            var materials = new Material[mesh.MaterialCount];
            System.Array.Fill(materials, material);
            return materials;
        }

        private static int Covered(Color32[] pixels)
        {
            int count = 0;
            foreach (Color32 pixel in pixels)
            {
                if (pixel.r != 0 || pixel.g != 0 || pixel.b != 0) count++;
            }
            return count;
        }
    }
}
