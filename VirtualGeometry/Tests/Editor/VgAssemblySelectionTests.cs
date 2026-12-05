using System;
using System.Collections.Generic;
using NUnit.Framework;
using Unity.Mathematics;
using UnityEditor;
using UnityEngine;
using UnityEngine.Rendering;
using Object = UnityEngine.Object;

namespace LoogaSoft.VirtualGeometry.Tests
{
    // The GPU selection of assembly parts (LoogaVgCull.compute VgSelectParts): a card reference in the cut adds a part
    // instance, and the part pass selects the part clusters with the transform of its record. The result must equal the
    // CPU reference: the tree cut with a reference error of 0, and for each reference in it the part cut with the part
    // errors and spheres placed by the transform (the card corner map, or the 3 x 4 transform of a rigid instance).
    public sealed class VgAssemblySelectionTests
    {
        private const int Size = 512;
        private const int CardRecordWords = 84;
        private const int PositionStartWord = 24;
        // Projected errors and plane distances this near the limit can go either way in float math.
        private const float Margin = 1e-3f;

        [Test]
        public void ThePartPassSelectsTheCpuReferenceCut()
        {
            if (!ClusterDagBuilder.IsSupported) Assert.Ignore("The cluster build needs a Windows x64 editor.");

            VgMeshData mesh = VgMeshBuilder.BuildAssembly(VgAssemblyBuildTests.Assembly(out _), VgMeshSettings.Masked);
            var views = new List<(Vector3, float)>();
            foreach ((float distance, float errorPixels) in new[]
                { (2f, 1f), (4f, 1f), (12f, 1f), (50f, 1f), (50f, 8f), (50f, 40f), (150f, 40f), (600f, 40f) })
            {
                views.Add((new Vector3(16f, 0.5f, -distance), errorPixels));
            }
            CompareCuts(mesh, views, Quaternion.identity, Size, Size, 60f, true, out CutCases cases);
            Assert.That(cases.PartViews, Is.GreaterThan(0), "some views draw part clusters");
            Assert.That(cases.FinePartViews, Is.GreaterThan(0), "some views draw part levels below the part roots");
            Assert.That(cases.TreeOnlyViews, Is.GreaterThan(0), "some views draw only the coarse tree levels");
        }

        // Stage F L3: the instance records of a rigid assembly (VgScene.WriteRigidRecords) and the GPU cut of its parts.
        [Test]
        public void ThePartPassSelectsTheCpuCutOfRigidParts()
        {
            if (!ClusterDagBuilder.IsSupported) Assert.Ignore("The cluster build needs a Windows x64 editor.");

            VgAssemblySource source = VgRigidParts.Find(RigidSource(), VgRigidAssemblyTests.Tolerance);
            Assert.That(source, Is.Not.Null, "parts");
            VgMeshData mesh = VgMeshBuilder.BuildAssembly(source, VgMeshSettings.Default);
            Assert.That(mesh.Assembly.IsRigid, Is.True, "a rigid assembly");
            Assert.That(mesh.Assembly.Parts[0].Clusters.Length, Is.GreaterThan(4), "a part with levels");
            var views = new List<(Vector3, float)>();
            foreach ((float distance, float errorPixels) in new[]
                { (1f, 1f), (2f, 1f), (4f, 1f), (10f, 1f), (25f, 1f), (25f, 8f), (80f, 8f), (300f, 40f) })
            {
                views.Add((new Vector3(0.3f, 0.6f, -distance), errorPixels));
            }
            CompareCuts(mesh, views, Quaternion.identity, Size, Size, 60f, true, out CutCases cases);
            Assert.That(cases.PartViews, Is.GreaterThan(0), "some views draw part clusters");
            Assert.That(cases.FinePartViews, Is.GreaterThan(0), "some views draw part levels below the part roots");
            Assert.That(cases.TreeOnlyViews, Is.GreaterThan(0), "some views draw only the coarse tree levels");
        }

        // Stage F L3: the shadow bias normal of a rigid part vertex (LoogaVgData.hlsl VgPartNormalOS) is its own normal
        // through the inverse transpose of the instance transform.
        [Test]
        public void RigidPartNormalsFollowTheTransform()
        {
            if (!ClusterDagBuilder.IsSupported) Assert.Ignore("The cluster build needs a Windows x64 editor.");

            VgMeshData mesh = VgMeshBuilder.BuildAssembly(VgRigidParts.Find(RigidSource(), VgRigidAssemblyTests.Tolerance),
                VgMeshSettings.Default);
            VgAssemblyData assembly = mesh.Assembly;
            var shader = AssetDatabase.LoadAssetAtPath<ComputeShader>(VgResolveDecodeTests.TestShaderPath);
            var material = new Material(Shader.Find(VgSceneTests.TestShaderName));
            try
            {
                using var scene = new VgScene { ChangeSink = null };
                scene.Add(new VgInstance { Mesh = mesh, LocalToWorld = Matrix4x4.identity, Materials = new[] { material } });
                scene.Flush();
                int kernel = shader.FindKernel("VgDecodePartNormals");
                float largest = 0f;
                int checkedVertices = 0;
                foreach ((int instance, uint word) in RecordWordsOf(scene, mesh))
                {
                    VgMeshData part = assembly.Parts[assembly.CardParts[instance]];
                    int clusters = part.Clusters.Length;
                    var bases = new uint[clusters];
                    int vertices = 0;
                    for (int cluster = 0; cluster < clusters; cluster++)
                    {
                        bases[cluster] = (uint)vertices;
                        vertices += (int)part.Clusters[cluster].VertexCount;
                    }
                    using var baseBuffer = new GraphicsBuffer(GraphicsBuffer.Target.Structured, clusters, 4);
                    using var output = new GraphicsBuffer(GraphicsBuffer.Target.Structured, vertices, 16);
                    baseBuffer.SetData(bases);
                    shader.SetBuffer(kernel, "_VgMeshData", scene.MeshData);
                    shader.SetBuffer(kernel, "_VgMeshRows", scene.MeshData);
                    shader.SetBuffer(kernel, "_VgMeshTableRows", scene.MeshTable);
                    shader.SetInt("_VgTestMeshSlot", scene.GetMeshSlot(part));
                    shader.SetInt("_VgTestRecordWord", (int)word);
                    shader.SetBuffer(kernel, "_VgTestBase", baseBuffer);
                    shader.SetBuffer(kernel, "_VgTestAttributes", output);
                    shader.Dispatch(kernel, clusters, 1, 1);
                    var values = new Vector4[vertices];
                    output.GetData(values);
                    // The reference: the inverse transpose in double precision.
                    Matrix4x4 transform = PartToObject(assembly, instance);
                    double3x3 normalMatrix = math.transpose(math.inverse(new double3x3(transform.m00, transform.m01,
                        transform.m02, transform.m10, transform.m11, transform.m12, transform.m20, transform.m21,
                        transform.m22)));
                    for (int cluster = 0; cluster < clusters; cluster++)
                    {
                        VgCluster record = part.Clusters[cluster];
                        for (int local = 0; local < record.VertexCount; local++)
                        {
                            Vector3 normal = VgMeshDecoder.VertexInput(part, record, cluster, local,
                                VgVertexChannel.Normal);
                            double3 expected = math.mul(normalMatrix, new double3(normal.x, normal.y, normal.z));
                            Vector4 value = values[bases[cluster] + local];
                            var actual = new double3(value.x, value.y, value.z);
                            // atan2 of the cross and dot products: exact for small angles (Vector3.Angle uses a float
                            // acos, which cannot resolve angles below about 0.02 degrees).
                            float angle = (float)math.degrees(math.atan2(math.length(math.cross(actual, expected)),
                                math.dot(actual, expected)));
                            largest = Mathf.Max(largest, angle);
                            checkedVertices++;
                        }
                    }
                }
                Debug.Log($"VgAssemblySelectionTests: rigid normals of {checkedVertices} part vertices, largest angle " +
                    $"{largest:F4} deg");
                Assert.That(checkedVertices, Is.GreaterThan(1000), "part vertices");
                Assert.That(largest, Is.LessThan(0.01f), "the GPU normal follows the inverse transpose");
            }
            finally
            {
                Object.DestroyImmediate(material);
            }
        }

        #region Harness
        // The views of a comparison that drew part clusters, part clusters below a part root and tree clusters only.
        internal struct CutCases
        {
            public int PartViews;
            public int FinePartViews;
            public int TreeOnlyViews;
        }

        /// <summary>
        /// Selects one assembly mesh (an instance at the origin, unscaled) on the GPU from each view (camera position and
        /// error limit in pixels) and asserts that the selected clusters equal the CPU reference cut. Also checks the
        /// records of the assembly. Returns one line for each view: GPU clusters and triangles, CPU triangles. Used by
        /// the tests and by tools for real assemblies (through reflection).
        /// </summary>
        internal static string CompareCuts(VgMeshData mesh, IReadOnlyList<(Vector3 Position, float ErrorPixels)> views,
            Quaternion rotation, int width, int height, float fieldOfView, bool log, out CutCases cases)
        {
            cases = default;
            var material = new Material(Shader.Find(VgSceneTests.TestShaderName));
            var cameraObject = new GameObject("VgAssemblySelectionTests camera") { hideFlags = HideFlags.HideAndDontSave };
            try
            {
                // One flush uploads the whole assembly, also a large one (the parts and the tree mesh).
                using var scene = new VgScene { ChangeSink = null, MeshUploadBytesPerFrame = int.MaxValue };
                using var renderer = new VgCameraRenderer(scene);
                if (!renderer.IsSupported) Assert.Ignore("virtual geometry is not supported on this device");

                renderer.Occlusion = false;
                var materials = new Material[Math.Max(1, mesh.MaterialCount)];
                Array.Fill(materials, material);
                scene.Add(new VgInstance { Mesh = mesh, LocalToWorld = Matrix4x4.identity, Materials = materials });
                scene.Flush();
                Assert.That(scene.PendingMeshCount, Is.Zero, "all meshes are resident");
                Assert.That(scene.AssemblyMeshCount, Is.EqualTo(1), "one assembly mesh");
                Dictionary<uint, int> cards = mesh.Assembly.IsRigid ? CheckRigidRecords(scene, mesh) :
                    CheckCardRecords(scene, mesh);

                var camera = cameraObject.AddComponent<Camera>();
                camera.enabled = false;
                camera.fieldOfView = fieldOfView;
                camera.aspect = width / (float)height;
                camera.nearClipPlane = 0.1f;
                camera.farClipPlane = 5000f;

                VgAssemblyData assembly = mesh.Assembly;
                var report = new List<string>();
                foreach ((Vector3 position, float errorPixels) in views)
                {
                    renderer.ErrorPixels = errorPixels;
                    camera.transform.SetPositionAndRotation(position, rotation);
                    HashSet<(int, int, int)> gpu = SelectGpu(renderer, camera, scene, mesh, cards, width, height,
                        out VgViewStatistics statistics, out int gpuBricks);
                    Expected(mesh, camera, height, errorPixels, out HashSet<(int, int, int)> certain,
                        out HashSet<(int, int, int)> uncertain);
                    string name = $"{position}, {errorPixels} px";
                    int cpuBricks = 0;
                    int uncertainBricks = 0;
                    foreach ((int part, int cluster, int card) entry in certain)
                    {
                        if (entry.part < 0 && mesh.Clusters[entry.cluster].IsBrick)
                        {
                            cpuBricks++;
                            continue;
                        }
                        Assert.That(gpu.Contains(entry), $"{name}: the GPU misses {entry} (part, cluster, card)");
                    }
                    foreach ((int part, int cluster, int card) entry in uncertain)
                    {
                        if (entry.part < 0 && mesh.Clusters[entry.cluster].IsBrick) uncertainBricks++;
                    }
                    Assert.That(gpuBricks, Is.InRange(cpuBricks, cpuBricks + uncertainBricks), $"{name}: voxel clusters");
                    long gpuTriangles = 0;
                    long cpuTriangles = 0;
                    int partClusters = 0;
                    int fineClusters = 0;
                    foreach ((int part, int cluster, int card) entry in gpu)
                    {
                        Assert.That(certain.Contains(entry) || uncertain.Contains(entry),
                            $"{name}: the GPU selects {entry} (part, cluster, card) outside the CPU cut");
                        VgCluster record = entry.part < 0 ? mesh.Clusters[entry.cluster] :
                            assembly.Parts[entry.part].Clusters[entry.cluster];
                        gpuTriangles += record.TriangleCount;
                        if (entry.part < 0) continue;

                        partClusters++;
                        if (record.ParentError < VgCluster.RootParentError) fineClusters++;
                    }
                    foreach ((int part, int cluster, int card) entry in certain)
                    {
                        cpuTriangles += entry.part < 0 ? mesh.Clusters[entry.cluster].TriangleCount :
                            assembly.Parts[entry.part].Clusters[entry.cluster].TriangleCount;
                    }
                    Assert.That((long)statistics.SelectedTriangles, Is.EqualTo(gpuTriangles),
                        $"{name}: the statistics count the listed triangles");
                    if (partClusters > 0) cases.PartViews++;
                    else if (gpu.Count > 0) cases.TreeOnlyViews++;
                    if (fineClusters > 0) cases.FinePartViews++;
                    report.Add($"{name}: GPU {gpu.Count} clusters ({partClusters} part, {fineClusters} below a part " +
                        $"root, {statistics.PartInstances} part instances), {gpuTriangles:N0} triangles, " +
                        $"{gpuBricks} voxel clusters; CPU {cpuTriangles:N0} triangles certain, {uncertain.Count} " +
                        "uncertain clusters");
                }
                string text = string.Join("; ", report);
                if (log) Debug.Log("VgAssemblySelectionTests: " + text);
                return text;
            }
            finally
            {
                Object.DestroyImmediate(cameraObject);
                Object.DestroyImmediate(material);
            }
        }

        // The card records of the assembly (LoogaVgData.hlsl VgLoadCard) and the map from a card record word to its card.
        private static Dictionary<uint, int> CheckCardRecords(VgScene scene, VgMeshData mesh)
        {
            VgAssemblyData assembly = mesh.Assembly;
            Assert.That(VgScene.RecordWords(assembly), Is.EqualTo(CardRecordWords), "card record words");
            var cards = new Dictionary<uint, int>();
            var record = new uint[CardRecordWords];
            foreach ((int card, uint word) in RecordWordsOf(scene, mesh))
            {
                cards.Add(word, card);
                scene.MeshData.GetData(record, 0, (int)word, record.Length);
                VgMeshData part = assembly.Parts[assembly.CardParts[card]];
                Assert.That(record[0], Is.EqualTo((uint)scene.GetMeshSlot(part)), $"card {card} part slot");
                Assert.That(record[1] & VgScene.RigidRecordBit, Is.Zero, $"card {card} mode");
                Vector3 origin = assembly.CardCorners[card * 3];
                Assert.That(Float(record[4]), Is.EqualTo(origin.x), $"card {card} origin");
                Assert.That(Float(record[7]), Is.EqualTo(assembly.CardScales[card]), $"card {card} scale");
                Vector3 edge2 = assembly.CardCorners[card * 3 + 2] - origin;
                Assert.That(Float(record[13]), Is.EqualTo(edge2.y), $"card {card} edge 2");
            }
            Assert.That(cards.Count, Is.EqualTo(assembly.CardCount), "one reference for each card");
            return cards;
        }

        // The instance records of a rigid assembly (VgScene.WriteRigidRecords) and the map from a record word to its
        // instance: part slot, mode bit and constants, colour, the transform columns, the scale and the UV constants.
        private static Dictionary<uint, int> CheckRigidRecords(VgScene scene, VgMeshData mesh)
        {
            VgAssemblyData assembly = mesh.Assembly;
            int recordWords = VgScene.RecordWords(assembly);
            var cards = new Dictionary<uint, int>();
            var record = new uint[recordWords];
            foreach ((int instance, uint word) in RecordWordsOf(scene, mesh))
            {
                cards.Add(word, instance);
                scene.MeshData.GetData(record, 0, (int)word, record.Length);
                int part = assembly.CardParts[instance];
                int constants = assembly.PartConstants[part];
                string name = $"instance {instance}";
                Assert.That(record[0], Is.EqualTo((uint)scene.GetMeshSlot(assembly.Parts[part])), $"{name} part slot");
                Assert.That(record[1], Is.EqualTo(VgScene.RigidRecordBit | (uint)constants), $"{name} mode and constants");
                if ((constants & 1) != 0)
                {
                    Color32 color = assembly.InstanceColors[instance];
                    Assert.That(record[2], Is.EqualTo(color.r | (uint)color.g << 8 | (uint)color.b << 16 |
                        (uint)color.a << 24), $"{name} colour");
                }
                Matrix4x4 transform = PartToObject(assembly, instance);
                for (int column = 0; column < 4; column++)
                {
                    // Rows 1 to 4: the translation, then the x, y and z axis columns.
                    int first = column == 3 ? 4 : 8 + column * 4;
                    for (int axis = 0; axis < 3; axis++)
                    {
                        Assert.That(Float(record[first + axis]), Is.EqualTo(transform[axis, column]),
                            $"{name} transform [{axis}, {column}]");
                    }
                }
                Assert.That(Float(record[7]), Is.EqualTo(assembly.CardScales[instance]), $"{name} scale");
                int row = VgScene.RigidConstantRow;
                for (int channel = 0; channel < VgMeshSource.UvChannels; channel++)
                {
                    if ((constants & (2 << channel)) == 0) continue;

                    // The constant as a mesh draw gives the vertex input: w = 1 for a channel with fewer components.
                    Vector4 value = assembly.InstanceUvs[channel][instance];
                    VgVertexField field = Array.Find(mesh.Fields,
                        item => item.Channel == (VgVertexChannel)((int)VgVertexChannel.Uv0 + channel));
                    if (field.Components < 4) value.w = 1f;
                    for (int component = 0; component < 4; component++)
                    {
                        Assert.That(Float(record[row * 4 + component]), Is.EqualTo(value[component]),
                            $"{name} UV{channel} constant");
                    }
                    row++;
                }
                Assert.That(row * 4, Is.LessThanOrEqualTo(recordWords), $"{name} record size");
            }
            Assert.That(cards.Count, Is.EqualTo(assembly.CardCount), "one reference for each instance");
            return cards;
        }

        // The record word of each reference cluster (the GPU copy keeps it in its position start).
        private static IEnumerable<(int Card, uint Word)> RecordWordsOf(VgScene scene, VgMeshData mesh)
        {
            int offset = scene.GetMeshOffset(mesh);
            var clusterWords = new uint[mesh.Clusters.Length * 32];
            scene.MeshData.GetData(clusterWords, 0, offset, clusterWords.Length);
            for (int index = 0; index < mesh.Clusters.Length; index++)
            {
                int card = mesh.Clusters[index].Card;
                if (card < 0) continue;

                Assert.That(BitConverter.Int32BitsToSingle((int)clusterWords[index * 32 + 15]), Is.Zero,
                    "a reference has a level-of-detail error of 0 on the GPU");
                yield return (card, clusterWords[index * 32 + PositionStartWord]);
            }
        }

        // The main selection of the view; each entry of the triangle lists as (part, cluster, card): part -1 and card -1
        // for a tree cluster. A view with a capacity overflow runs again (the capacities grow from the readback).
        private static HashSet<(int, int, int)> SelectGpu(VgCameraRenderer renderer, Camera camera, VgScene scene,
            VgMeshData mesh, Dictionary<uint, int> cards, int width, int height, out VgViewStatistics statistics,
            out int bricks)
        {
            VgView view;
            for (int attempt = 0; ; attempt++)
            {
                using var cmd = new CommandBuffer { name = "VgAssemblySelectionTests" };
                renderer.RecordStandalone(cmd, camera, width, height, BuiltinRenderTextureType.None,
                    BuiltinRenderTextureType.None, VgStandaloneSteps.MainSelection);
                Graphics.ExecuteCommandBuffer(cmd);
                AsyncGPUReadback.WaitAllRequests();
                Assert.That(renderer.TryGetView(camera, out view), "the view");
                Assert.That(renderer.TryGetStatistics(camera, out statistics), "the statistics");
                if (!statistics.Overflow) break;

                Assert.That(attempt, Is.LessThan(8), "the lists grow to the need of the view");
            }
            var arguments = new uint[view.DrawArguments.count];
            view.DrawArguments.GetData(arguments);
            bricks = (int)arguments[view.BrickList(0) * 4 + 1];
            var visible = new uint[renderer.Visible.count];
            renderer.Visible.GetData(visible);

            VgAssemblyData assembly = mesh.Assembly;
            int treeFirst = scene.GetMeshOffset(mesh) / 32;
            var partFirst = new int[assembly.Parts.Length];
            for (int part = 0; part < partFirst.Length; part++)
            {
                partFirst[part] = assembly.Parts[part] != null ? scene.GetMeshOffset(assembly.Parts[part]) / 32 : -1;
            }
            var result = new HashSet<(int, int, int)>();
            foreach ((int list, int first, int count) in MainTriangleLists(view, arguments))
            {
                for (int entry = 0; entry < count; entry++)
                {
                    int word = (first + entry) * VgFrameBuffers.TriangleEntryWords;
                    int clusterId = (int)visible[word + 1];
                    uint card = visible[word + 2];
                    (int, int, int) key;
                    if (card == 0u)
                    {
                        key = (-1, clusterId - treeFirst, -1);
                        Assert.That(key.Item2, Is.InRange(0, mesh.Clusters.Length - 1), "a tree cluster");
                    }
                    else
                    {
                        Assert.That(cards.TryGetValue(card - 1u, out int cardIndex), "a record word");
                        int part = assembly.CardParts[cardIndex];
                        key = (part, clusterId - partFirst[part], cardIndex);
                        Assert.That(key.Item2, Is.InRange(0, assembly.Parts[part].Clusters.Length - 1), "a part cluster");
                    }
                    Assert.That(result.Add(key), $"{key} selected once");
                }
            }
            return result;
        }

        /// <summary>
        /// The triangle lists of the main pass of a view, as (list, first entry, count): the opaque lists 0 to 3, then the
        /// masked size regions 0 to 2 (list VgView.MaskedRegionList(0, region)), which are thirds of the masked list
        /// VgView.ListCount. Asserts that each count fits and that the masked list's own record stays empty.
        /// </summary>
        internal static List<(int List, int First, int Count)> MainTriangleLists(VgView view, uint[] arguments)
        {
            var lists = new List<(int, int, int)>();
            for (int list = 0; list < VgView.PassLists; list++)
            {
                int count = (int)arguments[list * 4 + 1];
                Assert.That(count, Is.LessThanOrEqualTo(view.ListCapacity), $"list {list} fits");
                lists.Add((list, list * view.ListCapacity, count));
            }
            Assert.That(arguments[VgView.ListCount * 4 + 1], Is.Zero, "the masked list draws through its regions");
            for (int region = 0; region < VgView.MaskedBins; region++)
            {
                int list = VgView.MaskedRegionList(0, region);
                int count = (int)arguments[list * 4 + 1];
                Assert.That(count, Is.LessThanOrEqualTo(view.MaskedRegionCapacity), $"masked region {region} fits");
                Assert.That(arguments[list * 4], Is.EqualTo((uint)((32 << region) * 3)), $"masked region {region} vertices");
                lists.Add((list, VgView.ListCount * view.ListCapacity + region * view.MaskedRegionCapacity, count));
            }
            return lists;
        }

        // The CPU reference cut (the instance is at the origin, unscaled). Voxel clusters of the tree are in the sets too.
        private static void Expected(VgMeshData mesh, Camera camera, int height, float limit,
            out HashSet<(int, int, int)> certain, out HashSet<(int, int, int)> uncertain)
        {
            certain = new HashSet<(int, int, int)>();
            uncertain = new HashSet<(int, int, int)>();
            Plane[] planes = GeometryUtility.CalculateFrustumPlanes(camera.cullingMatrix);
            Vector3 eye = camera.transform.position;
            float pixelsPerUnit = height / (2f * Mathf.Tan(camera.fieldOfView * 0.5f * Mathf.Deg2Rad));
            VgAssemblyData assembly = mesh.Assembly;
            for (int index = 0; index < mesh.Clusters.Length; index++)
            {
                VgCluster cluster = mesh.Clusters[index];
                bool reference = cluster.IsCardReference && cluster.Card >= 0;
                int test = Test(reference ? 0f : cluster.LodError, cluster.LodSphere, cluster.ParentError,
                    cluster.ParentSphere, cluster.Sphere, 1f, eye, pixelsPerUnit, limit, planes);
                if (test == 0) continue;

                if (!reference)
                {
                    (test > 0 ? certain : uncertain).Add((-1, index, -1));
                    continue;
                }
                int card = cluster.Card;
                int part = assembly.CardParts[card];
                VgMeshData partData = assembly.Parts[part];
                if (partData == null) continue;

                Matrix4x4 transform = PartToObject(assembly, card);
                float scale = assembly.CardScales[card];
                for (int partIndex = 0; partIndex < partData.Clusters.Length; partIndex++)
                {
                    VgCluster partCluster = partData.Clusters[partIndex];
                    int partTest = Test(partCluster.LodError * scale, Place(partCluster.LodSphere, transform, scale),
                        partCluster.ParentError * scale, Place(partCluster.ParentSphere, transform, scale),
                        Place(partCluster.Sphere, transform, scale), 1f, eye, pixelsPerUnit, limit, planes);
                    if (partTest == 0) continue;

                    // An uncertain reference makes its whole part uncertain.
                    (partTest > 0 && test > 0 ? certain : uncertain).Add((part, partIndex, card));
                }
            }
        }

        // The map from part space to object space of a card (corner 0, edge 1, edge 2 and the unit card normal as the
        // columns) or of a rigid instance (its 3 x 4 transform).
        internal static Matrix4x4 PartToObject(VgAssemblyData assembly, int card)
        {
            var transform = Matrix4x4.identity;
            if (assembly.IsRigid)
            {
                transform.SetRow(0, assembly.InstanceTransforms[card * 3]);
                transform.SetRow(1, assembly.InstanceTransforms[card * 3 + 1]);
                transform.SetRow(2, assembly.InstanceTransforms[card * 3 + 2]);
                return transform;
            }
            Vector3 origin = assembly.CardCorners[card * 3];
            Vector3 edge1 = assembly.CardCorners[card * 3 + 1] - origin;
            Vector3 edge2 = assembly.CardCorners[card * 3 + 2] - origin;
            transform.SetColumn(0, edge1);
            transform.SetColumn(1, edge2);
            transform.SetColumn(2, Vector3.Cross(edge1, edge2).normalized);
            transform.SetColumn(3, new Vector4(origin.x, origin.y, origin.z, 1f));
            return transform;
        }

        // 1 = selected, -1 = near the limit or a plane (either result), 0 = not selected.
        private static int Test(float lodError, Vector4 lodBounds, float parentError, Vector4 parentBounds,
            Vector4 bounds, float scale, Vector3 eye, float pixelsPerUnit, float limit, Plane[] planes)
        {
            float lod = ClusterDagSelection.ProjectedError(lodError * scale, lodBounds, eye, pixelsPerUnit);
            float parent = ClusterDagSelection.ProjectedError(parentError * scale, parentBounds, eye, pixelsPerUnit);
            bool near = Mathf.Abs(lod - limit) <= Margin * limit || Mathf.Abs(parent - limit) <= Margin * limit;
            if (!near && (lod > limit || parent <= limit)) return 0;

            var center = new Vector3(bounds.x, bounds.y, bounds.z);
            foreach (Plane plane in planes)
            {
                float distance = plane.GetDistanceToPoint(center) + bounds.w;
                if (Mathf.Abs(distance) <= Margin * (1f + bounds.w)) near = true;
                else if (distance < 0f) return 0;
            }
            return near ? -1 : 1;
        }

        // A part-space sphere in object space.
        private static Vector4 Place(Vector4 sphere, Matrix4x4 transform, float scale)
        {
            Vector3 center = transform.MultiplyPoint3x4(sphere);
            return new Vector4(center.x, center.y, center.z, sphere.w * scale);
        }

        private static float Float(uint bits)
        {
            return BitConverter.Int32BitsToSingle((int)bits);
        }
        #endregion

        #region Rigid Source
        private const int SheetCopies = 9;

        /// <summary>
        /// A rock (plain triangles, 3 to 4 m in radius, behind the sheets) and SheetCopies copies of a curved sheet of 24 x 12 quads (about 1 m long, so its part
        /// has several levels), each placed by rotation, scale for each axis and translation, with a colour and a UV1
        /// constant on each copy and UV0 for each vertex.
        /// </summary>
        internal static VgMeshSource RigidSource()
        {
            var positions = new List<Vector3>();
            var normals = new List<Vector4>();
            var colors = new List<Color32>();
            var uv0 = new List<Vector4>();
            var uv1 = new List<Vector4>();
            var indices = new List<int>();
            ClusterDagTests.MakeNoisyRock(2, out Vector3[] rockPositions, out Vector3[] rockNormals, out int[] rockIndices);
            for (int vertex = 0; vertex < rockPositions.Length; vertex++)
            {
                // Behind the sheets for the test cameras (they look along +z from -z): the rock does not hide them.
                positions.Add(rockPositions[vertex] * 0.3f + new Vector3(0f, 0f, 8f));
                normals.Add(rockNormals[vertex]);
                colors.Add(new Color32(10, 20, 30, 255));
                uv0.Add(Vector4.zero);
                uv1.Add(Vector4.zero);
            }
            indices.AddRange(rockIndices);

            const int Columns = 24;
            const int Rows = 12;
            var sheet = new Vector3[(Columns + 1) * (Rows + 1)];
            var sheetNormals = new Vector3[sheet.Length];
            var sheetUvs = new Vector4[sheet.Length];
            for (int row = 0; row <= Rows; row++)
            {
                for (int column = 0; column <= Columns; column++)
                {
                    float u = (float)column / Columns * 2f - 1f;
                    float v = (float)row / Rows * 2f - 1f;
                    float x = u * 0.5f;
                    float z = v * 0.25f;
                    // Height y = a x^2 + b z^2 + c sin(6 x), so the normal is (-dy/dx, 1, -dy/dz).
                    const float A = 0.4f;
                    const float B = 0.8f;
                    const float C = 0.03f;
                    int vertex = row * (Columns + 1) + column;
                    sheet[vertex] = new Vector3(x, A * x * x + B * z * z + C * Mathf.Sin(6f * x), z);
                    sheetNormals[vertex] = new Vector3(-(2f * A * x + 6f * C * Mathf.Cos(6f * x)), 1f, -2f * B * z)
                        .normalized;
                    sheetUvs[vertex] = new Vector4((u + 1f) * 0.5f, (v + 1f) * 0.5f, 0f, 0f);
                }
            }
            var random = new System.Random(11);
            for (int copy = 0; copy < SheetCopies; copy++)
            {
                var scale = new Vector3(Range(random, 0.6f, 1.6f), Range(random, 0.6f, 1.6f), Range(random, 0.6f, 1.6f));
                Matrix4x4 transform = Matrix4x4.TRS(new Vector3(Range(random, -2f, 2f), Range(random, -1f, 2f),
                    Range(random, -2f, 2f)), Quaternion.Euler(Range(random, 0f, 360f), Range(random, 0f, 360f),
                    Range(random, 0f, 360f)), scale);
                var color = new Color32((byte)random.Next(256), (byte)random.Next(256), (byte)random.Next(256), 255);
                var pivot = new Vector4(copy, Range(random, 0f, 1f), 0f, 0f);
                int first = positions.Count;
                for (int vertex = 0; vertex < sheet.Length; vertex++)
                {
                    positions.Add(transform.MultiplyPoint3x4(sheet[vertex]));
                    Vector3 normal = transform.inverse.transpose.MultiplyVector(sheetNormals[vertex]).normalized;
                    normals.Add(new Vector4(normal.x, normal.y, normal.z, 0f));
                    colors.Add(color);
                    uv0.Add(sheetUvs[vertex]);
                    uv1.Add(pivot);
                }
                for (int row = 0; row < Rows; row++)
                {
                    for (int column = 0; column < Columns; column++)
                    {
                        int corner = first + row * (Columns + 1) + column;
                        indices.AddRange(new[] { corner, corner + Columns + 1, corner + 1, corner + 1,
                            corner + Columns + 1, corner + Columns + 2 });
                    }
                }
            }
            var source = new VgMeshSource
            {
                Positions = positions.ToArray(),
                Normals = normals.ToArray(),
                Colors = colors.ToArray(),
                Indices = indices.ToArray()
            };
            source.Uvs[0] = uv0.ToArray();
            source.Uvs[1] = uv1.ToArray();
            source.UvComponents[0] = 2;
            source.UvComponents[1] = 2;
            return source;
        }

        private static float Range(System.Random random, float low, float high)
        {
            return low + (float)random.NextDouble() * (high - low);
        }
        #endregion
    }
}
