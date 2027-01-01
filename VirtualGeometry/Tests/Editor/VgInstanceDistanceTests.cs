using System.Collections.Generic;
using NUnit.Framework;
using UnityEngine;
using Object = UnityEngine.Object;

namespace LoogaSoft.VirtualGeometry.Tests
{
    // The view distance of single instances (VgScene.ViewDistance.cs).
    public sealed class VgInstanceDistanceTests
    {
        private Material _material;
        private VgMeshData _mesh;

        [SetUp]
        public void SetUp()
        {
            _mesh = VgSceneTests.MakeMesh(3, 1f);
            _material = new Material(Shader.Find(VgSceneTests.TestShaderName));
        }

        [TearDown]
        public void TearDown()
        {
            Object.DestroyImmediate(_material);
        }

        [Test]
        public void TheFlagsKeepTheDistance()
        {
            Assert.That(VgScene.PackViewDistance(0f), Is.Zero);
            Assert.That(VgScene.PackViewDistance(float.PositiveInfinity), Is.Zero);
            Assert.That(VgScene.PackViewDistance(float.NaN), Is.Zero);
            foreach (float distance in new[] { 1f, 15f, 64f, 120f, 1500f, 6000f, 60000f })
            {
                float kept = VgScene.UnpackViewDistance(VgScene.PackViewDistance(distance));
                Assert.That(kept, Is.InRange(distance * 0.9999f, distance * 1.006f));
            }
        }

        // The camera is at the origin.
        [TestCase(false)]
        [TestCase(true)]
        public void ACameraDrawsOnlyInstancesWithinTheirDistance(bool chunks)
        {
            using var scene = new VgScene { ChangeSink = null, MeshUploadBytesPerFrame = int.MaxValue };
            int near = Add(scene, 20f, 30f);
            int past = Add(scene, 50f, 30f);
            int unlimited = Add(scene, 51f, 0f);
            int longer = Add(scene, 52f, 100f);
            scene.Flush();
            bool previous = VgCameraRenderer.InstanceChunks;
            var cameraObject = new GameObject("VgInstanceDistanceTests camera") { hideFlags = HideFlags.HideAndDontSave };
            try
            {
                Camera camera = cameraObject.AddComponent<Camera>();
                camera.enabled = false;
                var capacity = new VgCapacity("instance distance test", 1024, 1024, 1024, VgView.PassLists + 1);
                using var frame = new VgFrameBuffers(VgView.PassLists);
                using var view = new VgView(frame, capacity, Resources.Load<ComputeShader>("LoogaVgCull"), null, null);
                Assert.That(Visible(false), Is.EquivalentTo(new[] { (uint)near, (uint)unlimited, (uint)longer }));
                Assert.That(Visible(true), Is.EquivalentTo(new[] { (uint)near, (uint)past, (uint)unlimited, (uint)longer }),
                    "the shadow pages change only with the far flag");

                scene.UpdateInstanceShadows(Vector3.zero, 1);
                scene.Flush();
                Assert.That(Visible(true), Is.EquivalentTo(new[] { (uint)near, (uint)unlimited, (uint)longer }));

                uint[] Visible(bool shadow)
                {
                    return VgInstanceChunkTests.Visible(scene, view, frame, capacity, camera, Vector3.zero, Quaternion.identity,
                        200f, shadow, VgWindCasters.All, 0f, chunks);
                }
            }
            finally
            {
                VgCameraRenderer.InstanceChunks = previous;
                Object.DestroyImmediate(cameraObject);
            }
        }

        [Test]
        public void ShadowsFollowTheCamerasAndReportEachChange()
        {
            var reports = new List<Bounds>();
            using var scene = new VgScene { ChangeSink = reports.Add, MeshUploadBytesPerFrame = int.MaxValue };
            int handle = Add(scene, 0f, 30f);
            int unlimited = Add(scene, 1f, 0f);
            scene.Flush();
            reports.Clear();

            Step(10f, 1);
            Assert.That(IsFar(scene, handle), Is.False, "a near camera");
            Assert.That(reports, Is.Empty);
            Step(200f, 2);
            Assert.That(IsFar(scene, handle), Is.False, "the camera of the last frame counts");
            Step(200f, 3);
            Assert.That(IsFar(scene, handle), Is.True, "a far camera");
            Assert.That(reports, Has.Count.EqualTo(1), "the pages under the instance draw again");
            Step(200f, 4);
            Assert.That(reports, Has.Count.EqualTo(1), "a camera that rests changes nothing");
            Assert.That(IsFar(scene, unlimited), Is.False, "an instance without a distance");

            // A new instance in the same chunk, and a move while far.
            int added = Add(scene, 2f, 30f);
            scene.Flush();
            Step(200f, 5);
            Assert.That(IsFar(scene, added), Is.True, "a new instance follows at the next test");
            scene.SetTransform(handle, Matrix4x4.Translate(new Vector3(0f, 0f, 190f)));
            scene.Flush();
            Step(200f, 6);
            Assert.That(IsFar(scene, handle), Is.False, "a moved instance");

            for (int step = 0; step <= 190; step++) Step(200f - step, 7 + step);
            Assert.That(IsFar(scene, added), Is.False, "the camera came back");

            void Step(float distance, int frame)
            {
                scene.UpdateInstanceShadows(new Vector3(0f, 0f, distance), frame);
                scene.Flush();
            }
        }

        // At every step of a walk, each instance that draws also casts, and none casts far past its distance.
        [Test]
        public void AWalkKeepsTheShadowsOfDrawnInstances()
        {
            using var scene = new VgScene { ChangeSink = null, MeshUploadBytesPerFrame = int.MaxValue };
            var random = new System.Random(5);
            var instances = new List<(int Handle, float Distance)>();
            // Enough chunks for the threads of the first test.
            for (int index = 0; index < 6000; index++)
            {
                float distance = random.Next(3) == 0 ? 6000f : 10f + 90f * (float)random.NextDouble();
                instances.Add((scene.Add(Instance(new Vector3(1600f * (float)random.NextDouble(), 0f,
                    1600f * (float)random.NextDouble()), distance)), distance));
            }
            scene.Flush();
            for (int step = 0; step < 300; step++)
            {
                var camera = new Vector3(step * 5f, 2f, 800f + 700f * Mathf.Sin(step * 0.05f));
                scene.UpdateInstanceShadows(camera, step);
                scene.Flush();
                foreach ((int handle, float distance) in instances)
                {
                    float range = Mathf.Sqrt(scene.GetWorldBounds(handle).SqrDistance(camera));
                    bool isFar = IsFar(scene, handle);
                    if (isFar ? range <= distance : range > distance * 1.12f + 40f) Assert.Fail($"step {step}: {range} of {distance}");
                }
            }
        }

        private static bool IsFar(VgScene scene, int handle)
        {
            return (scene.GetRecord(handle)[26] & VgScene.ShadowFarFlag) != 0;
        }

        private int Add(VgScene scene, float place, float viewDistance)
        {
            return scene.Add(Instance(new Vector3(0f, 0f, place), viewDistance));
        }

        private VgInstance Instance(Vector3 position, float viewDistance)
        {
            return new VgInstance
            {
                Mesh = _mesh, LocalToWorld = Matrix4x4.Translate(position), Materials = new[] { _material }, CastShadows = true,
                ViewDistance = viewDistance
            };
        }
    }
}
