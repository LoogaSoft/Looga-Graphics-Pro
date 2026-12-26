using System;
using System.Collections.Generic;
using NUnit.Framework;
using UnityEditor;
using UnityEngine;
using UnityEngine.Experimental.Rendering;
using UnityEngine.Rendering;
using Object = UnityEngine.Object;

namespace LoogaSoft.VirtualGeometry.Tests
{
    // The GPU cluster selection with voxel bricks (LoogaVgCull.compute): bricks go to the brick lists of the view, never
    // to the triangle lists. Also the brick raster and the brick shadow caster pass that draw those lists.
    public sealed class VgBrickSelectionTests
    {
        private const int Size = 512;

        [Test]
        public void BricksGoToTheBrickListsAndTrianglesStayOut()
        {
            VgBrickDagTests.MakeCrown(out Vector3[] positions, out Vector3[] normals, out Vector4[] uvs, out int[] indices);
            var source = new VgMeshSource
            {
                Positions = positions,
                Normals = Array.ConvertAll(normals, normal => new Vector4(normal.x, normal.y, normal.z, 1f)),
                Indices = indices
            };
            source.Uvs[0] = uvs;
            source.UvComponents[0] = 2;
            VgMeshSettings settings = VgMeshSettings.Default;
            settings.VoxelBricks = true;
            VgMeshData data = VgMeshBuilder.Build(source, settings);

            var material = new Material(Shader.Find(VgSceneTests.TestShaderName));
            var cameraObject = new GameObject("VgBrickSelectionTests camera") { hideFlags = HideFlags.HideAndDontSave };
            try
            {
                using var scene = new VgScene { ChangeSink = null };
                using var renderer = new VgCameraRenderer(scene);
                if (!renderer.IsSupported) Assert.Ignore("virtual geometry is not supported on this device");

                scene.Add(new VgInstance { Mesh = data, LocalToWorld = Matrix4x4.identity, Materials = new[] { material } });
                scene.Flush();
                Assert.That(scene.BrickMeshCount, Is.EqualTo(1), "a mesh with bricks");
                var camera = cameraObject.AddComponent<Camera>();
                camera.enabled = false;
                camera.fieldOfView = 60f;
                camera.nearClipPlane = 0.1f;
                camera.farClipPlane = 5000f;

                Select(renderer, camera, 400f, out int[] farLists);
                Assert.That(farLists[0] + farLists[1] + farLists[2] + farLists[3], Is.Zero, "far: no triangle clusters");
                Assert.That(farLists[10], Is.GreaterThan(0), "far: bricks in the main brick list");

                Select(renderer, camera, 8f, out int[] nearLists);
                Assert.That(nearLists[0] + nearLists[1] + nearLists[2] + nearLists[3], Is.GreaterThan(0),
                    "near: triangle clusters");
            }
            finally
            {
                Object.DestroyImmediate(cameraObject);
                Object.DestroyImmediate(material);
            }
        }

        // The brick raster (LoogaVgRaster.compute VgRasterBricks) writes brick pixel ids into the software raster target:
        // bit 31 set, pass 0 and a visible brick entry; the depth is a device depth. The camera stands where the finest
        // brick with a solid voxel draws (its voxels about one pixel).
        [Test]
        public void TheBrickRasterWritesBrickPixels()
        {
            VgMeshData data = BuildCrownBricks();
            var material = new Material(Shader.Find(VgSceneTests.TestShaderName));
            var cameraObject = new GameObject("VgBrickSelectionTests camera") { hideFlags = HideFlags.HideAndDontSave };
            var visibility = new RenderTexture(Size, Size, GraphicsFormat.R32G32_UInt, GraphicsFormat.None);
            var depth = new RenderTexture(Size, Size, GraphicsFormat.None, GraphicsFormat.D32_SFloat);
            try
            {
                using var scene = new VgScene { ChangeSink = null };
                using var renderer = new VgCameraRenderer(scene);
                if (!renderer.IsSupported || !renderer.UsesSoftwareRaster)
                {
                    Assert.Ignore("the brick raster needs the software raster");
                }
                scene.Add(new VgInstance { Mesh = data, LocalToWorld = Matrix4x4.identity, Materials = new[] { material } });
                scene.Flush();
                Camera camera = MakeCamera(cameraObject);
                PlaceAtFinestBrick(camera, data, out float distance);
                using var cmd = new CommandBuffer { name = "VgBrickSelectionTests raster" };
                renderer.RecordStandalone(cmd, camera, Size, Size, visibility, depth, VgStandaloneSteps.MainSelection |
                    VgStandaloneSteps.ClearTargets | VgStandaloneSteps.RasterClear | VgStandaloneSteps.SoftwareRaster);
                Graphics.ExecuteCommandBuffer(cmd);

                GraphicsBuffer arguments = renderer.GetDrawArguments(camera);
                var words = new uint[arguments.count];
                arguments.GetData(words);
                uint bricks = words[10 * 4 + 1];
                Assert.That(bricks, Is.GreaterThan(0u), $"bricks selected (distance {distance})");

                var target = new ulong[Size * Size];
                renderer.RasterTarget.GetData(target, 0, 0, target.Length);
                int brickPixels = 0;
                foreach (ulong value in target)
                {
                    uint id = (uint)value;
                    if ((id & 0x80000000u) == 0u) continue;

                    brickPixels++;
                    float pixelDepth = BitConverter.Int32BitsToSingle((int)(value >> 32));
                    Assert.That((id >> 30) & 1u, Is.Zero, "pass 0");
                    Assert.That((id & 0x3FFFFFFFu) >> 7, Is.InRange(1u, bricks), "voxel cluster entry + 1");
                    Assert.That(pixelDepth, Is.GreaterThan(0f).And.LessThanOrEqualTo(1f), "device depth");
                }
                var select = new uint[renderer.GetSelectArguments(camera).count];
                renderer.GetSelectArguments(camera).GetData(select);
                int written = 0;
                foreach (ulong value in target)
                {
                    if (value != 0ul) written++;
                }
                Assert.That(brickPixels, Is.GreaterThan(0), $"brick pixels (brick dispatch {select[15]} x {select[16]}, " +
                    $"written pixels {written}, bricks {bricks})");
            }
            finally
            {
                Object.DestroyImmediate(cameraObject);
                Object.DestroyImmediate(material);
                visibility.Release();
                depth.Release();
                Object.DestroyImmediate(visibility);
                Object.DestroyImmediate(depth);
            }
        }

        // The software raster into the visibility target (VgCameraRenderer.SharedRasterTarget) and into its own buffer with
        // the merge draw give the same picture: from triangles and bricks (near) and from bricks only (far), also with a
        // depth in the target before the rasters, as from a depth prepass, that hides a part of the crown.
        [Test]
        public void TheSharedRasterTargetGivesThePictureOfTheMerge()
        {
            VgMeshData data = BuildCrownBricks();
            var material = new Material(Shader.Find(VgSceneTests.TestShaderName));
            var cameraObject = new GameObject("VgBrickSelectionTests camera") { hideFlags = HideFlags.HideAndDontSave };
            var visibility = new RenderTexture(new RenderTextureDescriptor(Size, Size, GraphicsFormat.R32G32_UInt, 0)
            {
                enableRandomWrite = true
            });
            var depth = new RenderTexture(Size, Size, GraphicsFormat.None, GraphicsFormat.D32_SFloat);
            try
            {
                using var scene = new VgScene { ChangeSink = null };
                using var renderer = new VgCameraRenderer(scene);
                if (!renderer.IsSupported || !renderer.UsesSharedRaster)
                {
                    Assert.Ignore("the shared target needs 64-bit atomics on textures");
                }
                scene.Add(new VgInstance { Mesh = data, LocalToWorld = Matrix4x4.identity, Materials = new[] { material } });
                scene.Flush();
                Camera camera = MakeCamera(cameraObject);
                PlaceAtFinestBrick(camera, data, out float brickDistance);
                foreach (float distance in new[] { 8f, brickDistance })
                {
                    if (distance < brickDistance)
                    {
                        camera.transform.SetPositionAndRotation(new Vector3(0f, 0f, -distance), Quaternion.identity);
                    }
                    else
                    {
                        PlaceAtFinestBrick(camera, data, out _);
                    }
                    ulong[] open = Draw(renderer, camera, visibility, depth, 0f, true);
                    float middle = MiddleDepth(open);
                    Assert.That(middle, Is.GreaterThan(0f), $"the crown draws pixels at {distance} m");
                    AssertSamePicture(Draw(renderer, camera, visibility, depth, 0f, false), open, $"{distance} m");

                    ulong[] hidden = Draw(renderer, camera, visibility, depth, middle, true);
                    AssertSamePicture(Draw(renderer, camera, visibility, depth, middle, false), hidden,
                        $"{distance} m behind a depth");
                    Assert.That(Pixels(hidden), Is.GreaterThan(0).And.LessThan(Pixels(open)), "the depth hides a part");
                }
            }
            finally
            {
                Object.DestroyImmediate(cameraObject);
                Object.DestroyImmediate(material);
                visibility.Release();
                depth.Release();
                Object.DestroyImmediate(visibility);
                Object.DestroyImmediate(depth);
            }
        }

        // The visibility values of the main pass (low word id, high word depth bits) with a start depth in the target.
        private static ulong[] Draw(VgCameraRenderer renderer, Camera camera, RenderTexture visibility, RenderTexture depth,
            float startDepth, bool shared)
        {
            using var cmd = new CommandBuffer { name = "VgBrickSelectionTests shared raster" };
            cmd.SetRenderTarget(visibility, depth);
            // The clear depth is the non-reversed value: Unity converts it for reversed Z.
            cmd.ClearRenderTarget(RTClearFlags.ColorDepth, Color.clear, 1f - startDepth, 0);
            renderer.RecordStandalone(cmd, camera, Size, Size, visibility, depth, VgStandaloneSteps.MainSelection |
                VgStandaloneSteps.RasterClear | VgStandaloneSteps.HardwareBins | VgStandaloneSteps.SoftwareRaster |
                VgStandaloneSteps.Merge, shared);
            var readShader = AssetDatabase.LoadAssetAtPath<ComputeShader>(VgResolveDecodeTests.TestShaderPath);
            using var copy = new GraphicsBuffer(GraphicsBuffer.Target.Structured, Size * Size, 8);
            int kernel = readShader.FindKernel("VgReadVisibility");
            cmd.SetComputeTextureParam(readShader, kernel, "_VgTestVisibility", visibility);
            cmd.SetComputeBufferParam(readShader, kernel, "_VgTestVisibilityOut", copy);
            cmd.SetComputeIntParam(readShader, "_VgTestDepthWidth", Size);
            cmd.SetComputeIntParam(readShader, "_VgTestDepthCount", Size * Size);
            cmd.DispatchCompute(readShader, kernel, (Size * Size + 63) / 64, 1, 1);
            Graphics.ExecuteCommandBuffer(cmd);
            var image = new ulong[Size * Size];
            copy.GetData(image);
            // A pixel without an id holds the start depth with a shared target: it is empty for every reader.
            for (int pixel = 0; pixel < image.Length; pixel++)
            {
                if ((uint)image[pixel] == 0u)
                {
                    image[pixel] = 0ul;
                }
            }
            return image;
        }

        private static float MiddleDepth(ulong[] image)
        {
            var depths = new List<uint>();
            foreach (ulong value in image)
            {
                if (value != 0ul) depths.Add((uint)(value >> 32));
            }
            depths.Sort();
            return depths.Count == 0 ? 0f : BitConverter.Int32BitsToSingle((int)depths[depths.Count / 2]);
        }

        private static int Pixels(ulong[] image)
        {
            int count = 0;
            foreach (ulong value in image)
            {
                if (value != 0ul) count++;
            }
            return count;
        }

        private static void AssertSamePicture(ulong[] merged, ulong[] shared, string view)
        {
            int depths = 0;
            int ids = 0;
            for (int pixel = 0; pixel < merged.Length; pixel++)
            {
                if (merged[pixel] >> 32 != shared[pixel] >> 32) depths++;
                else if (merged[pixel] != shared[pixel]) ids++;
            }
            Assert.That(depths, Is.Zero, $"pixels with another depth, {view}");
            // Two surfaces with the same depth: the draw order chooses with the merge, the larger id with a shared target.
            Assert.That(ids, Is.LessThanOrEqualTo(Pixels(merged) / 1000), $"pixels with another surface of the same depth, {view}");
        }

        // The brick shadow caster (pass VgShadowBricks, LoogaVgShadowBricks.hlsl): the bricks of the crown, drawn along a
        // light that looks at the crown from the camera (an orthographic view), write caster depths: some texels, each a
        // device depth inside the view, none where the light misses the crown.
        [Test]
        public void TheBrickShadowPassWritesCasterDepth()
        {
            VgMeshData data = BuildCrownBricks();
            var material = new Material(Shader.Find(VgSceneTests.TestShaderName));
            var vgMaterial = new Material(Shader.Find("Hidden/Looga/Virtual Geometry"));
            var readShader = AssetDatabase.LoadAssetAtPath<ComputeShader>(VgResolveDecodeTests.TestShaderPath);
            var cameraObject = new GameObject("VgBrickSelectionTests camera") { hideFlags = HideFlags.HideAndDontSave };
            var depth = new RenderTexture(Size, Size, GraphicsFormat.None, GraphicsFormat.D32_SFloat);
            using var depths = new GraphicsBuffer(GraphicsBuffer.Target.Structured, Size * Size, 4);
            using GraphicsBuffer indices = VgShadowCaster.CreateBrickIndices();
            try
            {
                using var scene = new VgScene { ChangeSink = null };
                using var renderer = new VgCameraRenderer(scene);
                if (!renderer.IsSupported) Assert.Ignore("virtual geometry is not supported on this device");

                int pass = vgMaterial.FindPass("VgShadowBricks");
                Assert.That(pass, Is.GreaterThanOrEqualTo(0), "the VgShadowBricks pass");
                scene.Add(new VgInstance { Mesh = data, LocalToWorld = Matrix4x4.identity, Materials = new[] { material } });
                scene.Flush();
                Camera camera = MakeCamera(cameraObject);
                PlaceAtFinestBrick(camera, data, out float distance);
                using var select = new CommandBuffer { name = "VgBrickSelectionTests shadow selection" };
                renderer.RecordStandalone(select, camera, Size, Size, BuiltinRenderTextureType.None,
                    BuiltinRenderTextureType.None, VgStandaloneSteps.MainSelection);
                Graphics.ExecuteCommandBuffer(select);
                Assert.That(renderer.TryGetView(camera, out VgView view), Is.True, "the view");
                var words = new uint[view.DrawArguments.count];
                view.DrawArguments.GetData(words);
                int list = view.BrickList(0);
                Assert.That(words[list * 4], Is.EqualTo(36u * VgMeshData.MaximumClusterBricks),
                    "box vertices of the brick slots of the brick list");
                Assert.That(words[list * 4 + 1], Is.GreaterThan(0u), "bricks selected");

                // The light looks along the camera: _LightDirection points toward the light. indexed: the indexed box
                // draw of VgShadowCaster (8 shared corners for each brick slot, hardware culling); else one vertex for
                // each box vertex.
                Bounds bounds = data.Bounds;
                float half = bounds.extents.magnitude * 1.1f;
                float[] DrawCasters(bool indexed)
                {
                    using var cmd = new CommandBuffer { name = "VgBrickSelectionTests shadow bricks" };
                    view.PrepareBrickBins(cmd, scene);
                    if (indexed) Assert.That(view.RecordBrickIndexedArguments(cmd, scene), Is.True, "the indexed arguments kernel");
                    view.BindForShadowDraws(cmd, scene);
                    cmd.SetRenderTarget(depth);
                    cmd.ClearRenderTarget(true, false, Color.clear);
                    cmd.SetViewProjectionMatrices(camera.worldToCameraMatrix,
                        Matrix4x4.Ortho(-half, half, -half, half, 0.1f, distance + 2f * half));
                    cmd.SetGlobalVector("_LightDirection", -camera.transform.forward);
                    cmd.SetGlobalVector("_ShadowBias", Vector4.zero);
                    var properties = new MaterialPropertyBlock();
                    Assert.That(VgShadowCaster.SetBrickDraw(view, properties), Is.EqualTo(indexed), "indexed draw");
                    if (indexed)
                    {
                        cmd.DrawProceduralIndirect(indices, Matrix4x4.identity, vgMaterial, pass, MeshTopology.Triangles,
                            view.BrickIndexedArguments, 0, properties);
                    }
                    else
                    {
                        cmd.DrawProceduralIndirect(Matrix4x4.identity, vgMaterial, pass, MeshTopology.Triangles,
                            view.DrawArguments, VgView.ListArgumentsOffset(list), properties);
                    }
                    int kernel = readShader.FindKernel("VgReadDepth");
                    cmd.SetComputeTextureParam(readShader, kernel, "_VgTestDepth", depth, 0, RenderTextureSubElement.Depth);
                    cmd.SetComputeBufferParam(readShader, kernel, "_VgTestDepthOut", depths);
                    cmd.SetComputeIntParam(readShader, "_VgTestDepthWidth", Size);
                    cmd.SetComputeIntParam(readShader, "_VgTestDepthCount", Size * Size);
                    cmd.DispatchCompute(readShader, kernel, (Size * Size + 63) / 64, 1, 1);
                    Graphics.ExecuteCommandBuffer(cmd);
                    var result = new float[Size * Size];
                    depths.GetData(result);
                    return result;
                }

                float[] values = DrawCasters(false);
                // The indexed box draw writes the same caster depths.
                float[] indexedValues = DrawCasters(true);
                var arguments = new uint[5];
                view.BrickIndexedArguments.GetData(arguments, 0, 0, 5);
                uint clusters = words[list * 4 + 1];
                if (view.BrickGroups != null)
                {
                    // Grouped (VgExpandBrickGroups): one instance for each group of 8 bricks of each voxel cluster.
                    Assert.That(arguments[0], Is.EqualTo(36u * 8u), "indices of a group of 8 bricks");
                    Assert.That(arguments[1], Is.InRange(clusters, clusters * 16u), "brick groups of the brick list");
                }
                else
                {
                    Assert.That(arguments[0], Is.EqualTo(36u * VgMeshData.MaximumClusterBricks), "indices of the brick slots");
                    Assert.That(arguments[1], Is.EqualTo(clusters), "voxel clusters of the brick list");
                }
                int different = 0;
                for (int index = 0; index < values.Length; index++)
                {
                    if (Mathf.Abs(values[index] - indexedValues[index]) > 1e-6f) different++;
                }
                Assert.That(different, Is.Zero, "texels whose indexed caster depth differs");
                // The clear value is the far plane (reversed Z: 0).
                float clear = SystemInfo.usesReversedZBuffer ? 0f : 1f;
                int written = 0;
                foreach (float value in values)
                {
                    if (value == clear) continue;

                    written++;
                    Assert.That(value, Is.GreaterThan(0f).And.LessThanOrEqualTo(1f), "device depth");
                }
                Assert.That(written, Is.GreaterThan(0), "caster texels");
                Assert.That(written, Is.LessThan(values.Length), "texels without a caster");
            }
            finally
            {
                Object.DestroyImmediate(cameraObject);
                Object.DestroyImmediate(material);
                Object.DestroyImmediate(vgMaterial);
                depth.Release();
                Object.DestroyImmediate(depth);
            }
        }

        // The camera on the -z side of the crown where the finest brick with a solid voxel (VgVoxelSolid: area density at
        // least 1, no material alpha) draws: its error projects to just under one pixel (the distance is to the nearest
        // point of the error sphere), its parent error still to more.
        private static void PlaceAtFinestBrick(Camera camera, VgMeshData data, out float distance)
        {
            VgCluster finest = default;
            float finestError = float.MaxValue;
            foreach (VgCluster cluster in data.Clusters)
            {
                if (!cluster.IsBrick || cluster.LodError >= finestError || !HasSolidVoxel(data, cluster)) continue;

                finest = cluster;
                finestError = cluster.LodError;
            }
            Assert.That(finestError, Is.LessThan(float.MaxValue), "a brick with a solid voxel");
            float pixelsPerUnit = Size / (2f * Mathf.Tan(30f * Mathf.Deg2Rad));
            distance = finest.LodError * pixelsPerUnit * 1.05f + finest.LodSphere.w;
            Vector3 target = finest.LodSphere;
            camera.transform.SetPositionAndRotation(target - Vector3.forward * distance, Quaternion.identity);
        }

        private static bool HasSolidVoxel(VgMeshData data, VgCluster brick)
        {
            for (int rank = 0; rank < brick.VertexCount; rank++)
            {
                VgMeshDecoder.Voxel(data, brick, rank, out float density, out _);
                if (density >= 1f) return true;
            }
            return false;
        }

        // A dense crown (cards of 0.4 units): its coarse bricks have solid voxels (VgVoxelSolid).
        private static VgMeshData BuildCrownBricks()
        {
            VgBrickDagTests.MakeCrown(out Vector3[] positions, out Vector3[] normals, out Vector4[] uvs, out int[] indices,
                0.4f);
            var source = new VgMeshSource
            {
                Positions = positions,
                Normals = Array.ConvertAll(normals, normal => new Vector4(normal.x, normal.y, normal.z, 1f)),
                Indices = indices
            };
            source.Uvs[0] = uvs;
            source.UvComponents[0] = 2;
            VgMeshSettings settings = VgMeshSettings.Default;
            settings.VoxelBricks = true;
            return VgMeshBuilder.Build(source, settings);
        }

        private static Camera MakeCamera(GameObject cameraObject)
        {
            var camera = cameraObject.AddComponent<Camera>();
            camera.enabled = false;
            camera.fieldOfView = 60f;
            camera.nearClipPlane = 0.1f;
            camera.farClipPlane = 5000f;
            return camera;
        }

        // Runs the main selection of a camera on the -z side of the crown and returns the cluster count of each list.
        private static void Select(VgCameraRenderer renderer, Camera camera, float distance, out int[] lists)
        {
            camera.transform.SetPositionAndRotation(new Vector3(0f, 0f, -distance), Quaternion.identity);
            using var cmd = new CommandBuffer { name = "VgBrickSelectionTests" };
            renderer.RecordStandalone(cmd, camera, Size, Size, BuiltinRenderTextureType.None,
                BuiltinRenderTextureType.None, VgStandaloneSteps.MainSelection);
            Graphics.ExecuteCommandBuffer(cmd);
            GraphicsBuffer arguments = renderer.GetDrawArguments(camera);
            Assert.That(arguments, Is.Not.Null, "the view");
            var words = new uint[arguments.count];
            arguments.GetData(words);
            lists = new int[VgView.ArgumentLists];
            for (int list = 0; list < lists.Length; list++)
            {
                lists[list] = (int)words[list * 4 + 1];
            }
        }
    }
}
