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

        // The camera sends clusters with short edges to the software raster, also when their boxes are large. Both rasters must
        // cover the same pixels at the same depths.
        [Test]
        public void SoftwareRasterDrawsThePictureOfTheHardwareRaster()
        {
            if (!ClusterDagBuilder.IsSupported) Assert.Ignore("The cluster build needs a Windows x64 editor.");

            VgMeshData rock = VgMeshBuilder.Build(VgMeshTests.MakeRockSource(5, 1f), VgMeshSettings.Default);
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
                // The sphere of the rock at the center and at a corner of the picture, where the perspective stretches edges.
                foreach (Vector3 offset in new[] { new Vector3(0f, 0f, -2.5f), new Vector3(0.9f, 0.9f, -2.5f) })
                {
                    Vector3 center = rock.Sphere;
                    camera.transform.SetPositionAndRotation(center + offset * rock.Sphere.w, Quaternion.identity);
                    ulong[] a = Render(rock, material, camera, visibility, depth, false, out int software);
                    ulong[] b = Render(rock, material, camera, visibility, depth, true, out _);
                    Compare(a, b, out int covered, out int mismatched, out float largest);
                    if (software == 0) Assert.Ignore("The GPU has no software raster.");

                    Debug.Log($"VgAssemblyRasterTests {offset}: {covered} pixels, {mismatched} differ, largest depth step " +
                        $"{largest:E2}, {software} software clusters");
                    Assert.That(covered, Is.GreaterThan(1000), "the rock covers pixels");
                    Assert.That(mismatched, Is.LessThanOrEqualTo(2), "the same pixels");
                    Assert.That(largest, Is.LessThan(1e-4f), "the same depths");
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

        // The software raster reads the vertices of the vertex pre-pass. The clusters that the pre-pass has no room for, or all
        // clusters without a pre-pass, move in a kernel of their own. Each way must give the picture of the hardware raster.
        [Test]
        public void WindClustersRasterTheSameWithAndWithoutStoredVertices()
        {
            if (!ClusterDagBuilder.IsSupported) Assert.Ignore("The cluster build needs a Windows x64 editor.");
            if (!VgWindTests.CreateWindMaterial(out Texture2D texture, out Material material))
            {
                Assert.Ignore("The LoogaSoft/Foliage shader is not in the project.");
            }
            var field = new VgWindTests.FieldGlobals();
            int capacity = VgCameraRenderer.VertexPrepassCapacity;
            bool softwareList = VgCameraRenderer.VertexPrepassSoftwareList;
            float? time = VgWind.FixedTime;
            var rest = new Material(Shader.Find(VgSceneTests.TestShaderName));
            var cameraObject = new GameObject("VgAssemblyRasterTests camera") { hideFlags = HideFlags.HideAndDontSave };
            var visibility = new RenderTexture(Size, Size, GraphicsFormat.R32G32_UInt, GraphicsFormat.None);
            var depth = new RenderTexture(Size, Size, GraphicsFormat.None, GraphicsFormat.D32_SFloat);
            try
            {
                field.SetTestField();
                // Every picture at the same moment of the motion.
                VgWind.FixedTime = 2.7f;
                // Opaque leaves: cut-out clusters take the box rule and the alpha raster.
                material.SetFloat("_AlphaClip", 0f);
                VgMeshData mesh = VgWindTests.BuildWindMesh();
                var camera = cameraObject.AddComponent<Camera>();
                camera.enabled = false;
                camera.fieldOfView = 60f;
                camera.aspect = 1f;
                camera.nearClipPlane = 0.1f;
                camera.farClipPlane = 1000f;
                Vector3 center = mesh.Sphere;
                camera.transform.SetPositionAndRotation(center + Vector3.back * (4f * mesh.Sphere.w), Quaternion.identity);

                ulong[] hardware = Render(mesh, material, camera, visibility, depth, true, out _, true);
                Compare(hardware, Render(mesh, rest, camera, visibility, depth, true, out _), out _, out int moved, out _);
                Assert.That(moved, Is.GreaterThan(20), "the wind moves the mesh");
                foreach ((string name, int room, bool stored) in new[]
                {
                    ("all vertices stored", capacity, true), ("a full store", 200, true), ("no stored vertices", capacity, false)
                })
                {
                    VgCameraRenderer.VertexPrepassCapacity = room;
                    VgCameraRenderer.VertexPrepassSoftwareList = stored;
                    ulong[] picture = Render(mesh, material, camera, visibility, depth, false, out int software, true);
                    if (software == 0) Assert.Ignore("The GPU has no software raster.");

                    Compare(picture, hardware, out int covered, out int mismatched, out float largest);
                    Debug.Log($"VgAssemblyRasterTests wind, {name}: {covered} pixels, {mismatched} differ, {moved} moved, " +
                        $"largest depth step {largest:E2}, {software} software clusters");
                    Assert.That(covered, Is.GreaterThan(1000), $"{name}: the mesh covers pixels");
                    Assert.That(mismatched, Is.LessThanOrEqualTo(2), $"{name}: the same pixels");
                    Assert.That(largest, Is.LessThan(1e-4f), $"{name}: the same depths");
                }
            }
            finally
            {
                VgCameraRenderer.VertexPrepassCapacity = capacity;
                VgCameraRenderer.VertexPrepassSoftwareList = softwareList;
                VgWind.FixedTime = time;
                field.Restore();
                Object.DestroyImmediate(cameraObject);
                Object.DestroyImmediate(rest);
                Object.DestroyImmediate(material);
                Object.DestroyImmediate(texture);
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

        // Stage F L5: rigid parts with a masked material take the masked rasters (as Nanite parts draw with their
        // materials) and clip with their own UV0. The test material cuts away UV0 x below 0.5 (half of each sheet): the
        // assembly must keep the pixels of the expanded mesh with the same material.
        [Test]
        public void MaskedRigidPartsClipLikeTheExpandedMesh()
        {
            if (!ClusterDagBuilder.IsSupported) Assert.Ignore("The cluster build needs a Windows x64 editor.");

            VgMeshData assembly = VgMeshBuilder.BuildAssembly(VgRigidParts.Find(VgAssemblySelectionTests.RigidSource(),
                VgRigidAssemblyTests.Tolerance), VgMeshSettings.Default);
            VgMeshSettings fine = VgMeshSettings.Default;
            fine.PositionPrecision = 1f / 65536f;
            VgMeshData expanded = VgMeshBuilder.Build(VgAssemblyResolveTests.ExpandRigid(assembly), fine);
            var opaque = new Material(Shader.Find(VgSceneTests.TestShaderName));
            var masked = new Material(Shader.Find("Hidden/Looga/VG Test Masked Uv"));
            Assert.That(VgScene.IsMasked(masked), Is.True, "the test material is masked");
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
                foreach (float distance in new[] { 3f, 8f })
                {
                    camera.transform.SetPositionAndRotation(new Vector3(0.3f, 0.4f, -distance), Quaternion.identity);
                    ulong[] full = Render(assembly, opaque, camera, visibility, depth, false, out _);
                    // The sheet pixels: a cut at 0.01 removes only the rock (its UV0 is 0).
                    masked.SetFloat("_MaskU", 0.01f);
                    int sheets = Coverage(Render(assembly, masked, camera, visibility, depth, false, out _));
                    masked.SetFloat("_MaskU", 0.5f);
                    ulong[] a = Render(assembly, masked, camera, visibility, depth, false, out _);
                    ulong[] b = Render(expanded, masked, camera, visibility, depth, false, out _);
                    Compare(a, b, out int covered, out int mismatched, out float largest);
                    Compare(full, full, out int fullCovered, out _, out _);
                    int kept = Coverage(a);
                    string name = $"{distance} m";
                    report.Add($"{name}: {kept} of {sheets} sheet pixels kept ({fullCovered} opaque pixels; expanded " +
                        $"mesh {Coverage(b)}), " +
                        $"{mismatched} of {covered} differ from the expanded mesh, largest depth step {largest:E2}");
                    Debug.Log("VgAssemblyRasterTests (masked rigid): " + report[report.Count - 1]);
                    Assert.That(sheets, Is.GreaterThan(200), $"{name}: the view sees the sheets");
                    Assert.That(kept, Is.InRange(sheets / 5, sheets * 4 / 5), $"{name}: the mask cuts a part of each sheet");
                    Assert.That(mismatched, Is.LessThanOrEqualTo(Mathf.Max(4, covered / 100)),
                        $"{name}: the assembly keeps the pixels of the expanded mesh");
                    Assert.That(largest, Is.LessThan(1e-5f), $"{name}: the same depths");
                }
            }
            finally
            {
                Object.DestroyImmediate(cameraObject);
                Object.DestroyImmediate(opaque);
                Object.DestroyImmediate(masked);
                visibility.Release();
                depth.Release();
                Object.DestroyImmediate(visibility);
                Object.DestroyImmediate(depth);
            }
        }

        // The pixels with a visibility id.
        private static int Coverage(ulong[] image)
        {
            int count = 0;
            foreach (ulong value in image)
            {
                if ((uint)value != 0u) count++;
            }
            return count;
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
            RenderTexture depth, bool hardwareOnly, out int softwareClusters, bool wind = false)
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
            // 0 pixels per radian: every level moves.
            if (wind) scene.Wind.Record(cmd, scene, camera.transform.position, 0f);
            // URP sets the camera position in a real frame. The hardware raster turns two-sided triangles to it.
            cmd.SetGlobalVector("_WorldSpaceCameraPos", camera.transform.position);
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
