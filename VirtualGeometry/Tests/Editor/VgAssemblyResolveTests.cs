using System;
using System.Collections.Generic;
using NUnit.Framework;
using Unity.Collections;
using Unity.Mathematics;
using UnityEditor;
using UnityEngine;
using UnityEngine.Experimental.Rendering;
using UnityEngine.Rendering;
using Object = UnityEngine.Object;

namespace LoogaSoft.VirtualGeometry.Tests
{
    // Stage F L4: the resolve of rigid-part assemblies (LoogaVgData.hlsl VgRigidVertexInput, LoogaVgResolve.hlsl). At full
    // detail a rigid assembly must give each pixel the values that a mesh draw of the expanded mesh gives: the part
    // normals through the instance transform, the part channels, the instance constants (colour, UV1), a missing UV
    // channel from the nearest lower channel, and the same triangle tangents.
    public sealed class VgAssemblyResolveTests
    {
        private const int Size = 256;
        private const int Targets = 5;
        private const string ShaderName = "Hidden/Looga/VG Test Attributes";

        [Test]
        public void RigidPartsResolveLikeTheExpandedMesh()
        {
            if (!ClusterDagBuilder.IsSupported) Assert.Ignore("The cluster build needs a Windows x64 editor.");

            VgMeshData assembly = VgMeshBuilder.BuildAssembly(VgRigidParts.Find(VgAssemblySelectionTests.RigidSource(),
                VgRigidAssemblyTests.Tolerance), VgMeshSettings.Default);
            Assert.That(assembly.Assembly.PartConstants[0], Is.EqualTo(1 | 4), "colour and UV1 are instance constants");
            VgMeshSettings fine = VgMeshSettings.Default;
            // A fine grid holds the decoded tree positions exactly and the placed part positions within 2^-17 m.
            fine.PositionPrecision = 1f / 65536f;
            VgMeshData expanded = VgMeshBuilder.Build(ExpandRigid(assembly), fine);
            var positions = new[] { new Vector3(0.3f, 0.4f, -3f), new Vector3(0.3f, 0.4f, -8f) };
            Differences[] results = CompareResolve(assembly, expanded, positions, Quaternion.identity, Size, out string text);
            Debug.Log("VgAssemblyResolveTests: " + text);
            for (int view = 0; view < results.Length; view++)
            {
                Differences d = results[view];
                string name = $"view {view}";
                Assert.That(d.Pixels, Is.GreaterThan(1000), $"{name}: the parts cover pixels");
                Assert.That(d.Mismatched, Is.LessThanOrEqualTo(Mathf.Max(4, d.Pixels / 100)), $"{name}: coverage");
                Assert.That(d.Normal, Is.LessThan(0.5f), $"{name}: world normals");
                Assert.That(d.Uv0, Is.LessThan(1e-3f), $"{name}: UV0 from the part");
                Assert.That(d.Uv1, Is.LessThan(1e-3f), $"{name}: UV1 from the instance constant");
                Assert.That(d.Color, Is.LessThan(1e-4f), $"{name}: colour from the instance constant");
                // The weights sum to 1 within float rounding.
                Assert.That(d.Uv1W, Is.LessThan(1e-5f), $"{name}: a two-component UV1 has w = 1 on both");
                Assert.That(d.Uv3, Is.LessThan(1e-3f), $"{name}: a missing UV3 reads UV1");
                Assert.That(d.Uv0DxOutside, Is.Zero, $"{name}: UV0 derivatives");
                Assert.That(d.TangentP99, Is.LessThan(2f), $"{name}: triangle tangents");
                Assert.That(d.TangentSign, Is.Zero, $"{name}: bitangent signs");
                Assert.That(d.HasColor, Is.Zero, $"{name}: the colour channel is present");
                Assert.That(d.InteriorOutliers, Is.Zero, $"{name}: interior pixels");
            }
        }

        // The compute form of a material (VgComputeShading) must shade an assembly like the expanded mesh: the variant with the
        // keyword LOOGA_VG_ASSEMBLIES for the first, the variant without it for the second.
        [Test]
        public void RigidPartsShadeInComputeLikeTheExpandedMesh()
        {
            if (!ClusterDagBuilder.IsSupported) Assert.Ignore("The cluster build needs a Windows x64 editor.");

            VgMeshData assembly = VgMeshBuilder.BuildAssembly(VgRigidParts.Find(VgAssemblySelectionTests.RigidSource(),
                VgRigidAssemblyTests.Tolerance), VgMeshSettings.Default);
            VgMeshSettings fine = VgMeshSettings.Default;
            fine.PositionPrecision = 1f / 65536f;
            VgMeshData expanded = VgMeshBuilder.Build(ExpandRigid(assembly), fine);
            Compare(assembly, expanded, new Vector3(0.3f, 0.4f, -3f), Quaternion.identity, "LoogaSoft/Lit", true,
                out Vector4[][] a, out Vector4[][] b, out ulong[] idsA, out ulong[] idsB);
            int compared = 0;
            int different = 0;
            for (int pixel = 0; pixel < idsA.Length; pixel++)
            {
                if ((uint)idsA[pixel] == 0u || (uint)idsB[pixel] == 0u) continue;

                float depthA = BitConverter.Int32BitsToSingle((int)(idsA[pixel] >> 32));
                float depthB = BitConverter.Int32BitsToSingle((int)(idsB[pixel] >> 32));
                if (Mathf.Abs(depthA - depthB) > 1e-6f) continue;

                compared++;
                // The normals: the part transform turns them.
                Vector4 normalA = a[2][pixel];
                Vector4 normalB = b[2][pixel];
                Assert.That(((Vector3)normalB).sqrMagnitude, Is.GreaterThan(0f), "the expanded mesh writes the G-buffer");
                if (((Vector3)(normalA - normalB)).magnitude > 0.03f) different++;
            }
            Debug.Log($"VgAssemblyResolveTests: compute shading, {compared} pixels, {different} with another normal");
            Assert.That(compared, Is.GreaterThan(1000), "pixels");
            Assert.That(different, Is.LessThanOrEqualTo(compared / 100), "normals");
        }

        #region Harness
        // The targets and the visibility of two meshes from one camera position, with one material.
        private static void Compare(VgMeshData a, VgMeshData b, Vector3 position, Quaternion rotation, string shaderName,
            bool compute, out Vector4[][] valuesA, out Vector4[][] valuesB, out ulong[] idsA, out ulong[] idsB)
        {
            var material = new Material(Shader.Find(shaderName));
            var cameraObject = new GameObject("VgAssemblyResolveTests camera") { hideFlags = HideFlags.HideAndDontSave };
            var visibility = new RenderTexture(Size, Size, GraphicsFormat.R32G32_UInt, GraphicsFormat.None);
            var depth = new RenderTexture(Size, Size, GraphicsFormat.None, GraphicsFormat.D32_SFloat);
            var targets = new RenderTexture[Targets];
            for (int target = 0; target < Targets; target++)
            {
                targets[target] = new RenderTexture(Size, Size, GraphicsFormat.R32G32B32A32_SFloat, GraphicsFormat.None);
            }
            try
            {
                var camera = cameraObject.AddComponent<Camera>();
                camera.enabled = false;
                camera.fieldOfView = 60f;
                camera.aspect = 1f;
                camera.nearClipPlane = 0.1f;
                camera.farClipPlane = 1000f;
                camera.transform.SetPositionAndRotation(position, rotation);
                valuesA = Render(a, material, camera, visibility, depth, targets, Size, out idsA, compute);
                valuesB = Render(b, material, camera, visibility, depth, targets, Size, out idsB, compute);
            }
            finally
            {
                Object.DestroyImmediate(cameraObject);
                Object.DestroyImmediate(material);
                visibility.Release();
                depth.Release();
                Object.DestroyImmediate(visibility);
                Object.DestroyImmediate(depth);
                foreach (RenderTexture target in targets)
                {
                    target.Release();
                    Object.DestroyImmediate(target);
                }
            }
        }

        /// <summary>
        /// Renders two meshes (each an instance at the origin, at the finest level of detail) from each camera position
        /// with the test attribute material, and compares the resolved values of the pixels that both cover at the same
        /// depth. Returns the differences of each view and a report line for each. Used by the test and by tools for
        /// real assemblies (through reflection).
        /// </summary>
        internal static Differences[] CompareResolve(VgMeshData a, VgMeshData b, IReadOnlyList<Vector3> positions,
            Quaternion rotation, int size, out string report)
        {
            var material = new Material(Shader.Find(ShaderName));
            var cameraObject = new GameObject("VgAssemblyResolveTests camera") { hideFlags = HideFlags.HideAndDontSave };
            var visibility = new RenderTexture(size, size, GraphicsFormat.R32G32_UInt, GraphicsFormat.None);
            var depth = new RenderTexture(size, size, GraphicsFormat.None, GraphicsFormat.D32_SFloat);
            var targets = new RenderTexture[Targets];
            for (int target = 0; target < Targets; target++)
            {
                targets[target] = new RenderTexture(size, size, GraphicsFormat.R32G32B32A32_SFloat, GraphicsFormat.None);
            }
            try
            {
                var camera = cameraObject.AddComponent<Camera>();
                camera.enabled = false;
                camera.fieldOfView = 60f;
                camera.aspect = 1f;
                camera.nearClipPlane = 0.1f;
                camera.farClipPlane = 1000f;
                var results = new Differences[positions.Count];
                var lines = new List<string>();
                for (int view = 0; view < positions.Count; view++)
                {
                    camera.transform.SetPositionAndRotation(positions[view], rotation);
                    Vector4[][] valuesA = Render(a, material, camera, visibility, depth, targets, size, out ulong[] idsA);
                    Vector4[][] valuesB = Render(b, material, camera, visibility, depth, targets, size, out ulong[] idsB);
                    Compare(valuesA, valuesB, idsA, idsB, size, out Differences d);
                    results[view] = d;
                    lines.Add($"{positions[view]}: {d.Pixels} pixels compared ({d.Mismatched} covered by one mesh " +
                        $"only), normal {d.Normal:F3} deg (p99 {d.NormalP99:F3}), UV0 {d.Uv0:E1}, UV1 {d.Uv1:E1}, colour " +
                        $"{d.Color:E1}, UV1 w {d.Uv1W:E1}, UV3 = UV1 {d.Uv3:E1}, UV0 dx {d.Uv0Dx:E1} ({d.Uv0DxOutside} " +
                        $"outside 1e-4 + 2 %), tangent {d.Tangent:F3} deg (p99 {d.TangentP99:F3}), {d.TangentSign} sign " +
                        $"changes, {d.HasColor} pixels without a colour; interior pixels {d.Interior}, outliers " +
                        $"{d.InteriorOutliers} (normal > 1 deg, UV0 > 1e-3, UV0 dx, tangent > 2 deg)");
                }
                report = string.Join("; ", lines);
                return results;
            }
            finally
            {
                Object.DestroyImmediate(cameraObject);
                Object.DestroyImmediate(material);
                visibility.Release();
                depth.Release();
                Object.DestroyImmediate(visibility);
                Object.DestroyImmediate(depth);
                foreach (RenderTexture target in targets)
                {
                    target.Release();
                    Object.DestroyImmediate(target);
                }
            }
        }
        #endregion

        #region Comparison
        // The largest difference of each value over the pixels that both meshes cover at the same depth.
        internal struct Differences
        {
            public int Pixels;
            public int Mismatched;
            public float Normal;
            public float NormalP99;
            public float Uv0;
            public float Uv1;
            public float Color;
            public float Uv1W;
            public float Uv3;
            public float Uv0Dx;
            public float Tangent;
            public float TangentP99;
            public int TangentSign;
            public int HasColor;
            public int Uv0DxOutside;
            public int Interior;
            public int InteriorOutliers;
        }

        private static void Compare(Vector4[][] a, Vector4[][] b, ulong[] idsA, ulong[] idsB, int size,
            out Differences d)
        {
            d = default;
            var tangents = new List<float>();
            var normals = new List<float>();
            for (int pixel = 0; pixel < idsA.Length; pixel++)
            {
                bool inA = (uint)idsA[pixel] != 0u;
                bool inB = (uint)idsB[pixel] != 0u;
                if (inA != inB) d.Mismatched++;
                if (!inA || !inB) continue;

                // Only pixels of the same surface point (equal depth): a pixel at a triangle edge can show another
                // triangle in each mesh.
                float depthA = BitConverter.Int32BitsToSingle((int)(idsA[pixel] >> 32));
                float depthB = BitConverter.Int32BitsToSingle((int)(idsB[pixel] >> 32));
                if (Mathf.Abs(depthA - depthB) > 1e-6f) continue;

                d.Pixels++;
                float normal = Angle(a[0][pixel], b[0][pixel]);
                normals.Add(normal);
                d.Normal = Mathf.Max(d.Normal, normal);
                d.HasColor += a[0][pixel].w > 0.5f && b[0][pixel].w > 0.5f ? 0 : 1;
                Vector4 uvA = a[1][pixel];
                Vector4 uvB = b[1][pixel];
                d.Uv0 = Mathf.Max(d.Uv0, Mathf.Max(Mathf.Abs(uvA.x - uvB.x), Mathf.Abs(uvA.y - uvB.y)));
                d.Uv1 = Mathf.Max(d.Uv1, Mathf.Max(Mathf.Abs(uvA.z - uvB.z), Mathf.Abs(uvA.w - uvB.w)));
                d.Color = Mathf.Max(d.Color, (a[2][pixel] - b[2][pixel]).magnitude);
                Vector4 extraA = a[3][pixel];
                Vector4 extraB = b[3][pixel];
                d.Uv1W = Mathf.Max(d.Uv1W, Mathf.Max(Mathf.Abs(extraA.x - 1f), Mathf.Abs(extraB.x - 1f)));
                d.Uv3 = Mathf.Max(d.Uv3, Mathf.Max(Mathf.Abs(extraA.y - uvA.z), Mathf.Abs(extraA.z - uvA.w)));
                d.Uv3 = Mathf.Max(d.Uv3, Mathf.Max(Mathf.Abs(extraA.y - extraB.y), Mathf.Abs(extraA.z - extraB.z)));
                // A triangle seen edge-on has large derivatives that follow small position differences: 2 % of the value.
                float step = Mathf.Abs(extraA.w - extraB.w);
                d.Uv0Dx = Mathf.Max(d.Uv0Dx, step);
                if (step > 1e-4f + 0.02f * Mathf.Abs(extraB.w)) d.Uv0DxOutside++;
                float tangent = Angle(a[4][pixel], b[4][pixel]);
                tangents.Add(tangent);
                d.Tangent = Mathf.Max(d.Tangent, tangent);
                if (a[4][pixel].w != b[4][pixel].w) d.TangentSign++;

                // An interior pixel: its four neighbors show the same triangle in each mesh. At a triangle edge the two
                // meshes can give a pixel to different triangles (the parts lie within the position grid of the source),
                // so only interior pixels must agree everywhere.
                if (!Interior(idsA, pixel, size) || !Interior(idsB, pixel, size)) continue;

                d.Interior++;
                if (normal > 1f || Mathf.Abs(uvA.x - uvB.x) > 1e-3f || Mathf.Abs(uvA.y - uvB.y) > 1e-3f ||
                    step > 1e-4f + 0.02f * Mathf.Abs(extraB.w) || tangent > 2f)
                {
                    d.InteriorOutliers++;
                }
            }
            tangents.Sort();
            normals.Sort();
            d.NormalP99 = normals.Count > 0 ? normals[(int)(normals.Count * 0.99)] : 0f;
            d.TangentP99 = tangents.Count > 0 ? tangents[(int)(tangents.Count * 0.99)] : 0f;
        }

        // True when the four neighbors of a pixel show the same triangle (the same id).
        private static bool Interior(ulong[] ids, int pixel, int size)
        {
            int x = pixel % size;
            int y = pixel / size;
            if (x == 0 || y == 0 || x == size - 1 || y == size - 1) return false;

            uint id = (uint)ids[pixel];
            return (uint)ids[pixel - 1] == id && (uint)ids[pixel + 1] == id && (uint)ids[pixel - size] == id &&
                (uint)ids[pixel + size] == id;
        }

        // The angle between the xyz of two vectors in degrees (atan2 of the cross and dot products: exact for small
        // angles).
        private static float Angle(Vector4 a, Vector4 b)
        {
            var x = new double3(a.x, a.y, a.z);
            var y = new double3(b.x, b.y, b.z);
            return (float)math.degrees(math.atan2(math.length(math.cross(x, y)), math.dot(x, y)));
        }
        #endregion

        #region Rendering
        // The resolved values of one mesh at the finest level of detail (Targets arrays of one value for each pixel) and
        // its visibility values (low word id, high word depth bits). compute: with the compute form of the material.
        private static Vector4[][] Render(VgMeshData data, Material material, Camera camera, RenderTexture visibility,
            RenderTexture depth, RenderTexture[] targets, int size, out ulong[] ids, bool compute = false)
        {
            // One flush uploads the whole mesh, also a large one.
            using var scene = new VgScene { ChangeSink = null, MeshUploadBytesPerFrame = int.MaxValue };
            using var renderer = new VgCameraRenderer(scene);
            if (!renderer.IsSupported) Assert.Ignore("virtual geometry is not supported on this device");

            renderer.UseVisibilityBuffer = false;
            renderer.Occlusion = false;
            // Compute shading needs the tiles, which one material alone does not use.
            if (compute) renderer.Binning = VgResolveBinning.Tiles;
            // Every cluster at level 0, so both meshes draw their source triangles.
            renderer.ErrorPixels = 1e-4f;
            var materials = new Material[Math.Max(1, data.MaterialCount)];
            Array.Fill(materials, material);
            scene.Add(new VgInstance { Mesh = data, LocalToWorld = Matrix4x4.identity, Materials = materials });
            scene.Flush();
            Assert.That(scene.PendingMeshCount, Is.Zero, "all meshes are resident");
            var gBuffer = new RenderTargetIdentifier[Targets];
            for (int target = 0; target < Targets; target++)
            {
                gBuffer[target] = targets[target];
            }
            using var cmd = new CommandBuffer { name = "VgAssemblyResolveTests" };
            renderer.RecordStandalone(cmd, camera, size, size, visibility, depth, VgStandaloneSteps.MainSelection |
                VgStandaloneSteps.ClearTargets | VgStandaloneSteps.RasterClear | VgStandaloneSteps.HardwareBins |
                VgStandaloneSteps.SoftwareRaster | VgStandaloneSteps.Merge);
            cmd.SetRenderTarget(gBuffer, depth);
            cmd.ClearRenderTarget(false, true, Color.clear);
            renderer.RecordResolveStandalone(cmd, camera, size, size, visibility, depth, gBuffer);
            if (compute) Assert.That(renderer.ComputeShadedMaterial, Is.EqualTo(material), "shaded in compute");
            Graphics.ExecuteCommandBuffer(cmd);

            var values = new Vector4[Targets][];
            for (int target = 0; target < Targets; target++)
            {
                AsyncGPUReadbackRequest request = AsyncGPUReadback.Request(targets[target], 0, TextureFormat.RGBAFloat);
                request.WaitForCompletion();
                Assert.That(request.hasError, Is.False, "the readback of a target");
                NativeArray<Vector4> pixels = request.GetData<Vector4>();
                values[target] = pixels.ToArray();
            }
            ids = ReadVisibility(visibility, size);
            return values;
        }

        // RG32 UInt has no asynchronous readback: a compute copy into a buffer (LoogaVgDecodeTest.compute).
        private static ulong[] ReadVisibility(RenderTexture visibility, int size)
        {
            var readShader = AssetDatabase.LoadAssetAtPath<ComputeShader>(VgResolveDecodeTests.TestShaderPath);
            using var copy = new GraphicsBuffer(GraphicsBuffer.Target.Structured, size * size, 8);
            using var read = new CommandBuffer { name = "VgAssemblyResolveTests read" };
            int kernel = readShader.FindKernel("VgReadVisibility");
            read.SetComputeTextureParam(readShader, kernel, "_VgTestVisibility", visibility);
            read.SetComputeBufferParam(readShader, kernel, "_VgTestVisibilityOut", copy);
            read.SetComputeIntParam(readShader, "_VgTestDepthWidth", size);
            read.SetComputeIntParam(readShader, "_VgTestDepthCount", size * size);
            read.DispatchCompute(readShader, kernel, (size * size + 63) / 64, 1, 1);
            Graphics.ExecuteCommandBuffer(read);
            var ids = new ulong[size * size];
            copy.GetData(ids);
            return ids;
        }
        #endregion

        #region Expanded Mesh
        // The plain mesh of a rigid assembly at full detail, with the vertex inputs that a mesh draw of the assembly source
        // gives: the decoded level 0 vertices of the tree, and for each reference the decoded level 0 vertices of its part
        // placed by the instance transform (normals by the inverse transpose in double precision, the instance colour and
        // UV1 constants on every vertex).
        internal static VgMeshSource ExpandRigid(VgMeshData mesh)
        {
            VgAssemblyData assembly = mesh.Assembly;
            var expanded = new Expansion();
            for (int index = 0; index < mesh.Clusters.Length; index++)
            {
                VgCluster cluster = mesh.Clusters[index];
                if (cluster.LevelIndex != 0) continue;

                if (!cluster.IsCardReference)
                {
                    expanded.Add(mesh, cluster, index, Matrix4x4.identity, assembly, -1);
                    continue;
                }
                if (cluster.Card < 0) continue;

                VgMeshData part = assembly.Parts[assembly.CardParts[cluster.Card]];
                Matrix4x4 transform = VgAssemblySelectionTests.PartToObject(assembly, cluster.Card);
                for (int partIndex = 0; partIndex < part.Clusters.Length; partIndex++)
                {
                    VgCluster partCluster = part.Clusters[partIndex];
                    if (partCluster.LevelIndex == 0)
                    {
                        expanded.Add(part, partCluster, partIndex, transform, assembly, cluster.Card);
                    }
                }
            }
            var source = new VgMeshSource
            {
                Positions = expanded.Positions.ToArray(),
                Normals = expanded.Normals.ToArray(),
                Colors = expanded.Colors.ToArray(),
                Indices = expanded.Indices.ToArray()
            };
            source.Uvs[0] = expanded.Uv0.ToArray();
            source.Uvs[1] = expanded.Uv1.ToArray();
            source.UvComponents[0] = 2;
            source.UvComponents[1] = 2;
            return source;
        }

        private sealed class Expansion
        {
            public readonly List<Vector3> Positions = new();
            public readonly List<Vector4> Normals = new();
            public readonly List<Color32> Colors = new();
            public readonly List<Vector4> Uv0 = new();
            public readonly List<Vector4> Uv1 = new();
            public readonly List<int> Indices = new();

            // The vertices and triangles of one cluster. instance: the instance of a part cluster, -1 for the tree.
            public void Add(VgMeshData data, VgCluster cluster, int clusterIndex, Matrix4x4 transform,
                VgAssemblyData assembly, int instance)
            {
                double3x3 normalMatrix = math.transpose(math.inverse(new double3x3(transform.m00, transform.m01,
                    transform.m02, transform.m10, transform.m11, transform.m12, transform.m20, transform.m21,
                    transform.m22)));
                int constants = instance >= 0 ? assembly.PartConstants[assembly.CardParts[instance]] : 0;
                int first = Positions.Count;
                for (int local = 0; local < cluster.VertexCount; local++)
                {
                    Positions.Add(transform.MultiplyPoint3x4(VgMeshDecoder.Position(data, cluster, local)));
                    Vector4 normal = VgMeshDecoder.VertexInput(data, cluster, clusterIndex, local, VgVertexChannel.Normal);
                    double3 placed = math.normalize(math.mul(normalMatrix, new double3(normal.x, normal.y, normal.z)));
                    Normals.Add(new Vector4((float)placed.x, (float)placed.y, (float)placed.z, 0f));
                    Color32 color;
                    if ((constants & 1) != 0)
                    {
                        color = assembly.InstanceColors[instance];
                    }
                    else
                    {
                        Vector4 value = VgMeshDecoder.VertexInput(data, cluster, clusterIndex, local, VgVertexChannel.Color);
                        color = new Color32((byte)Mathf.RoundToInt(value.x * 255f), (byte)Mathf.RoundToInt(value.y * 255f),
                            (byte)Mathf.RoundToInt(value.z * 255f), (byte)Mathf.RoundToInt(value.w * 255f));
                    }
                    Colors.Add(color);
                    Uv0.Add(VgMeshDecoder.VertexInput(data, cluster, clusterIndex, local, VgVertexChannel.Uv0));
                    Uv1.Add((constants & 4) != 0 ? assembly.InstanceUvs[1][instance] :
                        VgMeshDecoder.VertexInput(data, cluster, clusterIndex, local, VgVertexChannel.Uv1));
                }
                for (int triangle = 0; triangle < cluster.TriangleCount; triangle++)
                {
                    VgMeshDecoder.Triangle(data, cluster, triangle, out int a, out int b, out int c, out _);
                    Indices.Add(first + a);
                    Indices.Add(first + b);
                    Indices.Add(first + c);
                }
            }
        }
        #endregion
    }
}
