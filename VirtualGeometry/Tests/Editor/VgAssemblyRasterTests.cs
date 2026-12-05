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
    // The rasters of assembly parts (S3): a part cluster is placed by its card transform. At full detail an assembly must
    // cover the same pixels at the same depths as a plain mesh with every part placed by its card (the expanded mesh),
    // in the hardware and in the software raster.
    public sealed class VgAssemblyRasterTests
    {
        private const int Size = 256;

        [Test]
        public void PartsRasterLikeTheExpandedMesh()
        {
            if (!ClusterDagBuilder.IsSupported) Assert.Ignore("The cluster build needs a Windows x64 editor.");

            VgAssemblySource source = VgAssemblyBuildTests.Assembly(out _);
            VgMeshData assembly = VgMeshBuilder.BuildAssembly(source, VgMeshSettings.Masked);
            VgMeshData expanded = VgMeshBuilder.Build(Expand(source), VgMeshSettings.Masked);
            var material = new Material(Shader.Find(VgSceneTests.TestShaderName));
            var cameraObject = new GameObject("VgAssemblyRasterTests camera") { hideFlags = HideFlags.HideAndDontSave };
            var visibility = new RenderTexture(Size, Size, GraphicsFormat.R32G32_UInt, GraphicsFormat.None);
            var depth = new RenderTexture(Size, Size, GraphicsFormat.None, GraphicsFormat.D32_SFloat);
            try
            {
                var camera = cameraObject.AddComponent<Camera>();
                camera.enabled = false;
                camera.fieldOfView = 60f;
                camera.aspect = 1f;
                camera.nearClipPlane = 0.1f;
                camera.farClipPlane = 1000f;
                var report = new List<string>();
                // Near: large clusters (hardware raster). Far: small clusters (software raster when it exists), and the
                // same view with the hardware raster only.
                foreach ((float distance, bool hardwareOnly) in new[] { (3f, false), (12f, false), (12f, true) })
                {
                    // The cards wind clockwise as seen from +z (their front side).
                    camera.transform.SetPositionAndRotation(new Vector3(distance < 10f ? 15f : 16f, 0.6f, distance),
                        Quaternion.Euler(0f, 180f, 0f));
                    ulong[] a = Render(assembly, material, camera, visibility, depth, hardwareOnly, out int software);
                    ulong[] b = Render(expanded, material, camera, visibility, depth, hardwareOnly, out _);
                    int covered = 0;
                    int mismatched = 0;
                    float largest = 0f;
                    for (int pixel = 0; pixel < a.Length; pixel++)
                    {
                        bool inA = (uint)a[pixel] != 0u;
                        bool inB = (uint)b[pixel] != 0u;
                        if (inA || inB) covered++;
                        if (inA != inB)
                        {
                            mismatched++;
                            continue;
                        }
                        if (!inA) continue;

                        float depthA = BitConverter.Int32BitsToSingle((int)(a[pixel] >> 32));
                        float depthB = BitConverter.Int32BitsToSingle((int)(b[pixel] >> 32));
                        largest = Mathf.Max(largest, Mathf.Abs(depthA - depthB));
                    }
                    string name = $"{distance} m{(hardwareOnly ? " hardware only" : "")}";
                    report.Add($"{name}: {covered} pixels, {mismatched} differ, largest depth step {largest:E2}, " +
                        $"{software} software clusters");
                    Assert.That(covered, Is.GreaterThan(100), $"{name}: the leaves cover pixels");
                    Assert.That(mismatched, Is.LessThanOrEqualTo(Mathf.Max(4, covered / 100)),
                        $"{name}: the assembly covers the pixels of the expanded mesh");
                    Assert.That(largest, Is.LessThan(1e-5f), $"{name}: the same depths");
                }
                Debug.Log("VgAssemblyRasterTests: " + string.Join("; ", report));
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

        // Stage F L3: a rigid part cluster is placed by the 3 x 4 transform of its instance record. At full detail the
        // assembly must cover the pixels of the expanded mesh (the decoded plain triangles and every decoded part placed by
        // its transform) at the same depths.
        [Test]
        public void RigidPartsRasterLikeTheExpandedMesh()
        {
            if (!ClusterDagBuilder.IsSupported) Assert.Ignore("The cluster build needs a Windows x64 editor.");

            VgAssemblySource source = VgRigidParts.Find(VgAssemblySelectionTests.RigidSource(),
                VgRigidAssemblyTests.Tolerance);
            VgMeshData assembly = VgMeshBuilder.BuildAssembly(source, VgMeshSettings.Default);
            VgMeshSettings fine = VgMeshSettings.Default;
            // A fine grid holds the decoded tree positions exactly and the placed part positions within 2^-17 m.
            fine.PositionPrecision = 1f / 65536f;
            VgMeshData expanded = VgMeshBuilder.Build(ExpandRigid(assembly), fine);
            var material = new Material(Shader.Find(VgSceneTests.TestShaderName));
            var cameraObject = new GameObject("VgAssemblyRasterTests camera") { hideFlags = HideFlags.HideAndDontSave };
            var visibility = new RenderTexture(Size, Size, GraphicsFormat.R32G32_UInt, GraphicsFormat.None);
            var depth = new RenderTexture(Size, Size, GraphicsFormat.None, GraphicsFormat.D32_SFloat);
            try
            {
                var camera = cameraObject.AddComponent<Camera>();
                camera.enabled = false;
                camera.fieldOfView = 60f;
                camera.aspect = 1f;
                camera.nearClipPlane = 0.1f;
                camera.farClipPlane = 1000f;
                var report = new List<string>();
                foreach ((float distance, bool hardwareOnly) in new[] { (5f, false), (16f, false), (16f, true) })
                {
                    camera.transform.SetPositionAndRotation(new Vector3(0.3f, 0.4f, -distance), Quaternion.identity);
                    ulong[] a = Render(assembly, material, camera, visibility, depth, hardwareOnly, out int software);
                    ulong[] b = Render(expanded, material, camera, visibility, depth, hardwareOnly, out _);
                    Compare(a, b, out int covered, out int mismatched, out float largest);
                    string name = $"{distance} m{(hardwareOnly ? " hardware only" : "")}";
                    report.Add($"{name}: {covered} pixels, {mismatched} differ, largest depth step {largest:E2}, " +
                        $"{software} software clusters");
                    Assert.That(covered, Is.GreaterThan(500), $"{name}: the parts cover pixels");
                    Assert.That(mismatched, Is.LessThanOrEqualTo(Mathf.Max(4, covered / 100)),
                        $"{name}: the assembly covers the pixels of the expanded mesh");
                    Assert.That(largest, Is.LessThan(1e-5f), $"{name}: the same depths");
                    if (!hardwareOnly && distance > 10f)
                    {
                        Assert.That(software, Is.GreaterThan(0), $"{name}: the software raster draws clusters");
                    }
                }
                Debug.Log("VgAssemblyRasterTests (rigid): " + string.Join("; ", report));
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

        // The pixels that either image covers, the pixels that only one covers, and the largest depth difference of the
        // pixels that both cover.
        private static void Compare(ulong[] a, ulong[] b, out int covered, out int mismatched, out float largest)
        {
            covered = 0;
            mismatched = 0;
            largest = 0f;
            for (int pixel = 0; pixel < a.Length; pixel++)
            {
                bool inA = (uint)a[pixel] != 0u;
                bool inB = (uint)b[pixel] != 0u;
                if (inA || inB) covered++;
                if (inA != inB)
                {
                    mismatched++;
                    continue;
                }
                if (!inA) continue;

                float depthA = BitConverter.Int32BitsToSingle((int)(a[pixel] >> 32));
                float depthB = BitConverter.Int32BitsToSingle((int)(b[pixel] >> 32));
                largest = Mathf.Max(largest, Mathf.Abs(depthA - depthB));
            }
        }

        // The visibility values (low word id, high word depth bits) of one mesh at the finest level of detail.
        private static ulong[] Render(VgMeshData data, Material material, Camera camera, RenderTexture visibility,
            RenderTexture depth, bool hardwareOnly, out int softwareClusters)
        {
            using var scene = new VgScene { ChangeSink = null };
            using var renderer = new VgCameraRenderer(scene);
            if (!renderer.IsSupported) Assert.Ignore("virtual geometry is not supported on this device");

            // The visibility render target: the merge copies the software raster into it.
            renderer.UseVisibilityBuffer = false;
            renderer.Occlusion = false;
            // Every cluster at level 0, so both meshes draw their source triangles.
            renderer.ErrorPixels = 1e-4f;
            renderer.ForceHardwareRaster = hardwareOnly;
            scene.Add(new VgInstance { Mesh = data, LocalToWorld = Matrix4x4.identity, Materials = new[] { material } });
            scene.Flush();
            using var cmd = new CommandBuffer { name = "VgAssemblyRasterTests" };
            renderer.RecordStandalone(cmd, camera, Size, Size, visibility, depth, VgStandaloneSteps.MainSelection |
                VgStandaloneSteps.ClearTargets | VgStandaloneSteps.RasterClear | VgStandaloneSteps.HardwareBins |
                VgStandaloneSteps.SoftwareRaster | VgStandaloneSteps.Merge);
            Graphics.ExecuteCommandBuffer(cmd);
            var arguments = new uint[renderer.GetDrawArguments(camera).count];
            renderer.GetDrawArguments(camera).GetData(arguments);
            softwareClusters = (int)arguments[VgView.HardwareLists * 4 + 1];
            // RG32 UInt has no asynchronous readback: a compute copy into a buffer (LoogaVgDecodeTest.compute).
            var readShader = AssetDatabase.LoadAssetAtPath<ComputeShader>(VgResolveDecodeTests.TestShaderPath);
            using var copy = new GraphicsBuffer(GraphicsBuffer.Target.Structured, Size * Size, 8);
            using var read = new CommandBuffer { name = "VgAssemblyRasterTests read" };
            int kernel = readShader.FindKernel("VgReadVisibility");
            read.SetComputeTextureParam(readShader, kernel, "_VgTestVisibility", visibility);
            read.SetComputeBufferParam(readShader, kernel, "_VgTestVisibilityOut", copy);
            read.SetComputeIntParam(readShader, "_VgTestDepthWidth", Size);
            read.SetComputeIntParam(readShader, "_VgTestDepthCount", Size * Size);
            read.DispatchCompute(readShader, kernel, (Size * Size + 63) / 64, 1, 1);
            Graphics.ExecuteCommandBuffer(read);
            var target = new ulong[Size * Size];
            copy.GetData(target);
            return target;
        }

        // The plain mesh of a rigid assembly at full detail: the decoded level 0 triangles of the tree, and for each
        // reference the decoded level 0 triangles of its part placed by the instance transform.
        private static VgMeshSource ExpandRigid(VgMeshData mesh)
        {
            VgAssemblyData assembly = mesh.Assembly;
            var positions = new List<Vector3>();
            var indices = new List<int>();
            for (int index = 0; index < mesh.Clusters.Length; index++)
            {
                VgCluster cluster = mesh.Clusters[index];
                if (cluster.LevelIndex != 0) continue;

                if (!cluster.IsCardReference)
                {
                    AddClusterTriangles(mesh, cluster, Matrix4x4.identity, positions, indices);
                    continue;
                }
                if (cluster.Card < 0) continue;

                VgMeshData part = assembly.Parts[assembly.CardParts[cluster.Card]];
                Matrix4x4 transform = VgAssemblySelectionTests.PartToObject(assembly, cluster.Card);
                foreach (VgCluster partCluster in part.Clusters)
                {
                    if (partCluster.LevelIndex == 0) AddClusterTriangles(part, partCluster, transform, positions, indices);
                }
            }
            return new VgMeshSource { Positions = positions.ToArray(), Indices = indices.ToArray() };
        }

        private static void AddClusterTriangles(VgMeshData data, VgCluster cluster, Matrix4x4 transform,
            List<Vector3> positions, List<int> indices)
        {
            int first = positions.Count;
            for (int local = 0; local < cluster.VertexCount; local++)
            {
                positions.Add(transform.MultiplyPoint3x4(VgMeshDecoder.Position(data, cluster, local)));
            }
            for (int triangle = 0; triangle < cluster.TriangleCount; triangle++)
            {
                VgMeshDecoder.Triangle(data, cluster, triangle, out int a, out int b, out int c, out _);
                indices.Add(first + a);
                indices.Add(first + b);
                indices.Add(first + c);
            }
        }

        // The plain mesh of an assembly: its plain triangles and every part placed by its card (positions by the corner
        // map, normals blended from the corners, part UV0), as VgMeshBuilder places a part root.
        private static VgMeshSource Expand(VgAssemblySource assembly)
        {
            VgMeshSource source = assembly.Source;
            var isCard = new bool[source.Indices.Length / 3];
            foreach (VgAssemblyCard card in assembly.Cards) isCard[card.Triangle] = true;

            var positions = new List<Vector3>(source.Positions);
            var normals = new List<Vector4>(source.Normals);
            var uvs = new List<Vector4>(source.Uvs[0]);
            var indices = new List<int>();
            for (int triangle = 0; triangle < isCard.Length; triangle++)
            {
                if (isCard[triangle]) continue;

                indices.AddRange(new[] { source.Indices[triangle * 3], source.Indices[triangle * 3 + 1],
                    source.Indices[triangle * 3 + 2] });
            }
            foreach (VgAssemblyCard card in assembly.Cards)
            {
                int c0 = source.Indices[card.Triangle * 3];
                int c1 = source.Indices[card.Triangle * 3 + 1];
                int c2 = source.Indices[card.Triangle * 3 + 2];
                VgAssemblyPart part = assembly.Parts[card.Part];
                int first = positions.Count;
                for (int vertex = 0; vertex < part.Weights.Length; vertex++)
                {
                    Vector2 weights = part.Weights[vertex];
                    float w0 = 1f - weights.x - weights.y;
                    positions.Add(source.Positions[c0] * w0 + source.Positions[c1] * weights.x +
                        source.Positions[c2] * weights.y);
                    Vector4 normal = source.Normals[c0] * w0 + source.Normals[c1] * weights.x +
                        source.Normals[c2] * weights.y;
                    Vector3 direction = ((Vector3)normal).normalized;
                    normals.Add(new Vector4(direction.x, direction.y, direction.z, normal.w));
                    uvs.Add(new Vector4(part.Uv0[vertex].x, part.Uv0[vertex].y, 0f, 0f));
                }
                foreach (int index in part.Indices) indices.Add(first + index);
            }
            var expanded = new VgMeshSource
            {
                Positions = positions.ToArray(),
                Normals = normals.ToArray(),
                Indices = indices.ToArray()
            };
            expanded.Uvs[0] = uvs.ToArray();
            expanded.UvComponents[0] = 2;
            return expanded;
        }
    }
}
