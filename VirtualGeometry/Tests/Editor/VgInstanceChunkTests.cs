using System;
using System.Collections.Generic;
using NUnit.Framework;
using UnityEngine;
using UnityEngine.Rendering;
using Object = UnityEngine.Object;
using Random = System.Random;

namespace LoogaSoft.VirtualGeometry.Tests
{
    // Instance chunks (VgScene.Chunks.cs): a view that tests the chunks first must find the same instances as a view that tests
    // every instance, also after instances moved, left and came back.
    public sealed class VgInstanceChunkTests
    {
        private const int Count = 3000;
        private const float Side = 600f;

        [Test]
        public void ChunksFindTheSameInstances()
        {
            VgMeshData mesh = VgSceneTests.MakeMesh(3, 1f);
            var material = new Material(Shader.Find(VgSceneTests.TestShaderName));
            try
            {
                using var scene = new VgScene { ChangeSink = null, MeshUploadBytesPerFrame = int.MaxValue };
                var random = new Random(7);
                var handles = new List<int>();
                for (int index = 0; index < Count; index++) handles.Add(Add(scene, mesh, material, random));
                scene.Flush();
                Assert.That(Compare(scene, new Vector3(Side / 2f, 0f, Side / 2f), Side, 24, out string text), text);

                // Remove a part, move a part a short way and a part a long way, then add into the free slots.
                for (int index = handles.Count - 1; index >= 0; index -= 3)
                {
                    scene.Remove(handles[index]);
                    handles.RemoveAt(index);
                }
                for (int index = 0; index < handles.Count; index += 4)
                {
                    scene.SetTransform(handles[index], Transform(random));
                }
                for (int index = 0; index < Count / 6; index++) handles.Add(Add(scene, mesh, material, random));
                scene.Flush();
                Assert.That(Compare(scene, new Vector3(Side / 2f, 0f, Side / 2f), Side, 24, out text), text);

                foreach (int handle in handles) scene.Remove(handle);
                scene.Flush();
                Assert.That(Compare(scene, new Vector3(Side / 2f, 0f, Side / 2f), Side, 4, out text), text);
            }
            finally
            {
                Object.DestroyImmediate(material);
            }
        }

        /// <summary>
        /// Compares the instances and range slots that box views around a point find with and without the chunks. Also for a live
        /// scene.
        /// </summary>
        public static bool Compare(VgScene scene, Vector3 point, float distance, int views, out string text)
        {
            bool previous = VgCameraRenderer.InstanceChunks;
            var cameraObject = new GameObject("VgInstanceChunkTests camera") { hideFlags = HideFlags.HideAndDontSave };
            long total = 0;
            try
            {
                Camera camera = cameraObject.AddComponent<Camera>();
                camera.enabled = false;
                var capacity = new VgCapacity("instance chunk test", 1024, 1024, 1024, VgView.PassLists + 1);
                using var frame = new VgFrameBuffers(VgView.PassLists);
                using var view = new VgView(frame, capacity, Resources.Load<ComputeShader>("LoogaVgCull"), null, null);
                var random = new Random(11);
                for (int index = 0; index < views; index++)
                {
                    var center = point + new Vector3((float)random.NextDouble() - 0.5f, 0f, (float)random.NextDouble() - 0.5f) *
                        distance;
                    float half = distance * 0.5f * Mathf.Pow(0.6f, index % 8);
                    Quaternion rotation = Quaternion.Euler(index * 13f, index * 47f, 0f);
                    bool shadow = index % 3 != 0;
                    VgWindCasters casters = index % 3 == 1 ? VgWindCasters.Without : VgWindCasters.All;
                    float coarse = index % 6 == 2 ? 1f : 0f;
                    uint[] all = Visible(scene, view, frame, capacity, camera, center, rotation, half, shadow, casters, coarse, false);
                    uint[] chunks = Visible(scene, view, frame, capacity, camera, center, rotation, half, shadow, casters, coarse,
                        true);
                    total += all.Length;
                    if (all.AsSpan().SequenceEqual(chunks)) continue;

                    text = $"view {index} (half size {half}): {all.Length} instances, {chunks.Length} with chunks";
                    return false;
                }
            }
            finally
            {
                VgCameraRenderer.InstanceChunks = previous;
                Object.DestroyImmediate(cameraObject);
            }
            text = $"{views} views, {total} instances, the same";
            return true;
        }

        // The sorted visible slots of a box view.
        internal static uint[] Visible(VgScene scene, VgView view, VgFrameBuffers frame, VgCapacity capacity, Camera camera,
            Vector3 center, Quaternion rotation, float half, bool shadow, VgWindCasters casters, float coarsePixels, bool chunks)
        {
            VgCameraRenderer.InstanceChunks = chunks;
            var planes = new Plane[6];
            for (int side = 0; side < 6; side++)
            {
                Vector3 normal = rotation * (side switch
                {
                    0 => Vector3.right, 1 => Vector3.left, 2 => Vector3.up, 3 => Vector3.down, 4 => Vector3.forward,
                    _ => Vector3.back
                });
                planes[side] = new Plane(normal, center - normal * half);
            }
            var parameters = new VgViewParameters
            {
                Camera = camera,
                LodPosition = center,
                PixelsPerUnit = 0.4f,
                Orthographic = shadow,
                ErrorPixels = 1f,
                CullingMatrix = Matrix4x4.identity,
                CameraViewProjection = Matrix4x4.identity,
                RasterViewProjection = Matrix4x4.identity,
                Width = 1,
                Height = 1,
                ListCapacities = capacity,
                ListCapacity = capacity.List,
                DeferredCapacity = 1,
                BrickCapacity = capacity.Bricks,
                PartInstanceCapacity = 1,
                Planes = planes,
                PlaneCount = planes.Length,
                ShadowView = shadow,
                WindCasters = casters,
                CoarseCasterPixels = coarsePixels
            };
            using var cmd = new CommandBuffer { name = "VgInstanceChunkTests" };
            view.RecordMain(cmd, scene, parameters, VgStandaloneSteps.SelectionClear | VgStandaloneSteps.InstanceCull);
            Graphics.ExecuteCommandBuffer(cmd);
            var words = new uint[view.Statistics.count];
            view.Statistics.GetData(words);
            var slots = new uint[words[0]];
            if (slots.Length > 0) frame.VisibleInstances.GetData(slots, 0, 0, slots.Length);
            Array.Sort(slots);
            return slots;
        }

        private static int Add(VgScene scene, VgMeshData mesh, Material material, Random random)
        {
            return scene.Add(new VgInstance
            {
                Mesh = mesh, LocalToWorld = Transform(random), Materials = new[] { material },
                CastShadows = random.Next(4) != 0
            });
        }

        // Mostly small instances, some larger than the squares of the chunks.
        private static Matrix4x4 Transform(Random random)
        {
            var position = new Vector3((float)random.NextDouble() * Side, (float)random.NextDouble() * 40f,
                (float)random.NextDouble() * Side);
            float scale = random.Next(50) == 0 ? 60f : 0.2f + (float)random.NextDouble() * 2f;
            return Matrix4x4.TRS(position, Quaternion.Euler(0f, random.Next(360), random.Next(30)),
                new Vector3(scale, scale * 1.5f, scale));
        }
    }
}
