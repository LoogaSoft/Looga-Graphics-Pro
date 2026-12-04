using System;
using System.Collections.Generic;
using NUnit.Framework;
using UnityEngine;
using UnityEngine.Rendering;
using Object = UnityEngine.Object;

namespace LoogaSoft.VirtualGeometry.Tests
{
    // The GPU selection of assembly parts (LoogaVgCull.compute VgSelectParts): a card reference in the cut adds a part
    // instance, and the part pass selects the part clusters with the card transform. The result must equal the CPU
    // reference: the tree cut with a card reference error of 0, and for each card in it the part cut with the part errors
    // and spheres placed by the card corners.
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
            VgAssemblyData assembly = mesh.Assembly;
            var material = new Material(Shader.Find(VgSceneTests.TestShaderName));
            var cameraObject = new GameObject("VgAssemblySelectionTests camera") { hideFlags = HideFlags.HideAndDontSave };
            try
            {
                using var scene = new VgScene { ChangeSink = null };
                using var renderer = new VgCameraRenderer(scene);
                if (!renderer.IsSupported) Assert.Ignore("virtual geometry is not supported on this device");

                renderer.Occlusion = false;
                scene.Add(new VgInstance { Mesh = mesh, LocalToWorld = Matrix4x4.identity, Materials = new[] { material } });
                scene.Flush();
                Assert.That(scene.AssemblyMeshCount, Is.EqualTo(1), "one assembly mesh");
                Dictionary<uint, int> cards = CheckCardRecords(scene, mesh);

                var camera = cameraObject.AddComponent<Camera>();
                camera.enabled = false;
                camera.fieldOfView = 60f;
                camera.aspect = 1f;
                camera.nearClipPlane = 0.1f;
                camera.farClipPlane = 5000f;

                int partCases = 0;
                int finePartCases = 0;
                int treeOnlyCases = 0;
                var report = new List<string>();
                foreach ((float distance, float errorPixels) in new[]
                    { (2f, 1f), (4f, 1f), (12f, 1f), (50f, 1f), (50f, 8f), (50f, 40f), (150f, 40f), (600f, 40f) })
                {
                    renderer.ErrorPixels = errorPixels;
                    camera.transform.SetPositionAndRotation(new Vector3(16f, 0.5f, -distance), Quaternion.identity);
                    HashSet<(int, int, int)> gpu = SelectGpu(renderer, camera, scene, mesh, cards);
                    Expected(mesh, camera, errorPixels, out HashSet<(int, int, int)> certain,
                        out HashSet<(int, int, int)> uncertain);
                    string name = $"{distance} m, {errorPixels} px";
                    foreach ((int, int, int) entry in certain)
                    {
                        Assert.That(gpu.Contains(entry), $"{name}: the GPU misses {entry} (part, cluster, card)");
                    }
                    foreach ((int, int, int) entry in gpu)
                    {
                        Assert.That(certain.Contains(entry) || uncertain.Contains(entry),
                            $"{name}: the GPU selects {entry} (part, cluster, card) outside the CPU cut");
                    }
                    int partClusters = 0;
                    int fineClusters = 0;
                    foreach ((int part, int cluster, _) in gpu)
                    {
                        if (part < 0) continue;

                        partClusters++;
                        if (assembly.Parts[part].Clusters[cluster].ParentError < VgCluster.RootParentError) fineClusters++;
                    }
                    if (partClusters > 0) partCases++;
                    else if (gpu.Count > 0) treeOnlyCases++;
                    if (fineClusters > 0) finePartCases++;
                    report.Add($"{name}: {gpu.Count} clusters ({partClusters} part, {fineClusters} below a part " +
                        $"root), {uncertain.Count} uncertain");
                }
                Debug.Log("VgAssemblySelectionTests: " + string.Join("; ", report));
                Assert.That(partCases, Is.GreaterThan(0), "some views draw part clusters");
                Assert.That(finePartCases, Is.GreaterThan(0), "some views draw part levels below the part roots");
                Assert.That(treeOnlyCases, Is.GreaterThan(0), "some views draw only the coarse tree levels");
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
            int offset = scene.GetMeshOffset(mesh);
            var clusterWords = new uint[mesh.Clusters.Length * 32];
            scene.MeshData.GetData(clusterWords, 0, offset, clusterWords.Length);
            var cards = new Dictionary<uint, int>();
            var record = new uint[CardRecordWords];
            for (int index = 0; index < mesh.Clusters.Length; index++)
            {
                int card = mesh.Clusters[index].Card;
                if (card < 0) continue;

                uint word = clusterWords[index * 32 + PositionStartWord];
                cards.Add(word, card);
                Assert.That(BitConverter.Int32BitsToSingle((int)clusterWords[index * 32 + 15]), Is.Zero,
                    "a card reference has a level-of-detail error of 0 on the GPU");
                scene.MeshData.GetData(record, 0, (int)word, record.Length);
                VgMeshData part = assembly.Parts[assembly.CardParts[card]];
                Assert.That(record[0], Is.EqualTo((uint)scene.GetMeshSlot(part)), $"card {card} part slot");
                Vector3 origin = assembly.CardCorners[card * 3];
                Assert.That(Float(record[4]), Is.EqualTo(origin.x), $"card {card} origin");
                Assert.That(Float(record[7]), Is.EqualTo(assembly.CardScales[card]), $"card {card} scale");
                Vector3 edge2 = assembly.CardCorners[card * 3 + 2] - origin;
                Assert.That(Float(record[13]), Is.EqualTo(edge2.y), $"card {card} edge 2");
            }
            Assert.That(cards.Count, Is.EqualTo(assembly.CardCount), "one reference for each card");
            return cards;
        }

        // The main selection of the view; each entry of the triangle lists as (part, cluster, card): part -1 and card -1
        // for a tree cluster.
        private static HashSet<(int, int, int)> SelectGpu(VgCameraRenderer renderer, Camera camera, VgScene scene,
            VgMeshData mesh, Dictionary<uint, int> cards)
        {
            using var cmd = new CommandBuffer { name = "VgAssemblySelectionTests" };
            renderer.RecordStandalone(cmd, camera, Size, Size, BuiltinRenderTextureType.None,
                BuiltinRenderTextureType.None, VgStandaloneSteps.MainSelection);
            Graphics.ExecuteCommandBuffer(cmd);
            Assert.That(renderer.TryGetView(camera, out VgView view), "the view");
            var arguments = new uint[view.DrawArguments.count];
            view.DrawArguments.GetData(arguments);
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
            for (int list = 0; list < VgView.PassLists; list++)
            {
                int count = (int)arguments[list * 4 + 1];
                Assert.That(count, Is.LessThanOrEqualTo(view.ListCapacity), $"list {list} fits");
                for (int entry = 0; entry < count; entry++)
                {
                    int word = (list * view.ListCapacity + entry) * VgFrameBuffers.TriangleEntryWords;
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
                        Assert.That(cards.TryGetValue(card - 1u, out int cardIndex), "a card record word");
                        int part = assembly.CardParts[cardIndex];
                        key = (part, clusterId - partFirst[part], cardIndex);
                        Assert.That(key.Item2, Is.InRange(0, assembly.Parts[part].Clusters.Length - 1), "a part cluster");
                    }
                    Assert.That(result.Add(key), $"{key} selected once");
                }
            }
            return result;
        }

        // The CPU reference cut (the instance is at the origin, unscaled).
        private static void Expected(VgMeshData mesh, Camera camera, float limit, out HashSet<(int, int, int)> certain,
            out HashSet<(int, int, int)> uncertain)
        {
            certain = new HashSet<(int, int, int)>();
            uncertain = new HashSet<(int, int, int)>();
            Plane[] planes = GeometryUtility.CalculateFrustumPlanes(camera.cullingMatrix);
            Vector3 eye = camera.transform.position;
            float pixelsPerUnit = Size / (2f * Mathf.Tan(camera.fieldOfView * 0.5f * Mathf.Deg2Rad));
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

                Vector3 origin = assembly.CardCorners[card * 3];
                Vector3 edge1 = assembly.CardCorners[card * 3 + 1] - origin;
                Vector3 edge2 = assembly.CardCorners[card * 3 + 2] - origin;
                Vector3 normal = Vector3.Cross(edge1, edge2).normalized;
                float scale = assembly.CardScales[card];
                for (int partIndex = 0; partIndex < partData.Clusters.Length; partIndex++)
                {
                    VgCluster partCluster = partData.Clusters[partIndex];
                    int partTest = Test(partCluster.LodError * scale,
                        Place(partCluster.LodSphere, origin, edge1, edge2, normal, scale),
                        partCluster.ParentError * scale,
                        Place(partCluster.ParentSphere, origin, edge1, edge2, normal, scale),
                        Place(partCluster.Sphere, origin, edge1, edge2, normal, scale), 1f, eye, pixelsPerUnit, limit,
                        planes);
                    if (partTest == 0) continue;

                    // An uncertain card reference makes its whole part uncertain.
                    (partTest > 0 && test > 0 ? certain : uncertain).Add((part, partIndex, card));
                }
            }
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

        // A card-space sphere in object space.
        private static Vector4 Place(Vector4 sphere, Vector3 origin, Vector3 edge1, Vector3 edge2, Vector3 normal,
            float scale)
        {
            Vector3 center = origin + edge1 * sphere.x + edge2 * sphere.y + normal * sphere.z;
            return new Vector4(center.x, center.y, center.z, sphere.w * scale);
        }

        private static float Float(uint bits)
        {
            return BitConverter.Int32BitsToSingle((int)bits);
        }
    }
}
