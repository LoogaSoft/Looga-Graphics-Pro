using System;
using LoogaSoft.VirtualGeometry.Editor;
using NUnit.Framework;
using UnityEngine;
using Object = UnityEngine.Object;

namespace LoogaSoft.VirtualGeometry.Tests
{
    /// <summary>
    /// Masked materials (VgScene.IsMasked): the clip of the masked visibility pass, against the opaque hardware raster
    /// of the same cut. The benchmark masked material cuts away the world x below _MaskX.
    /// </summary>
    public sealed class VgMaskedTests
    {
        private const string MaskedShaderName = "Hidden/Looga/VG Benchmark Masked";
        private static readonly int MaskXId = Shader.PropertyToID("_MaskX");

        [Test]
        public void MaskedMaterialStateFollowsThePass()
        {
            var masked = new Material(Shader.Find(MaskedShaderName));
            var opaque = new Material(Shader.Find(VgBenchmarkContent.DefaultShaderName));
            try
            {
                Assert.That(VgScene.IsMasked(masked), Is.True, "masked passes");
                Assert.That(VgScene.IsMasked(opaque), Is.False, "no masked pass");
                masked.SetShaderPassEnabled(VgScene.MaskedVisibilityPassName, false);
                Assert.That(VgScene.IsMasked(masked), Is.False, "pass disabled on the material");
            }
            finally
            {
                Object.DestroyImmediate(masked);
                Object.DestroyImmediate(opaque);
            }
        }

        // An opaque material mixes with a masked one only when it has the masked passes (LoogaSoft/Bark has them).
        [Test]
        public void MaskedAndOpaqueMaterialsMixOnlyWithMaskedPasses()
        {
            var masked = new Material(Shader.Find(MaskedShaderName));
            var opaque = new Material(Shader.Find(VgBenchmarkContent.DefaultShaderName));
            var bark = new Material(Shader.Find("LoogaSoft/Bark"));
            VgBenchmarkContent content = VgBenchmarkContent.Procedural(1, 24f);
            using var scene = new VgScene { ChangeSink = null };
            try
            {
                var instance = new VgInstance
                {
                    Mesh = content.Mesh, LocalToWorld = Matrix4x4.identity, Materials = Fill(masked, content),
                    CastShadows = true
                };
                // One more material than the slots: every material of the array becomes a bin and counts.
                var mixed = new Material[instance.Materials.Length + 1];
                instance.Materials.CopyTo(mixed, 0);
                mixed[^1] = opaque;
                instance.Materials = mixed;
                Assert.That(() => scene.Add(instance), Throws.ArgumentException, "opaque without masked passes");
                Assert.That(VgScene.IsMasked(bark), Is.False, "bark without alpha clip");
                mixed[^1] = bark;
                int mixedHandle = scene.Add(instance);
                Assert.That(scene.GetRecord(mixedHandle)[26] & VgScene.MaskedFlag, Is.EqualTo(VgScene.MaskedFlag));
                Assert.That(scene.MaskedBinCount, Is.EqualTo(2), "the opaque bin draws the masked lists");
                scene.Remove(mixedHandle);
                Assert.That(scene.MaskedBinCount, Is.Zero, "released");
                instance.Materials = Fill(masked, content);
                int handle = scene.Add(instance);
                Assert.That(scene.GetRecord(handle)[26] & VgScene.MaskedFlag, Is.EqualTo(VgScene.MaskedFlag));
                Assert.That(scene.MaskedBinCount, Is.EqualTo(1));
                scene.SetMaterials(handle, Fill(opaque, content));
                Assert.That(scene.GetRecord(handle)[26] & VgScene.MaskedFlag, Is.Zero, "opaque again");
                Assert.That(scene.MaskedBinCount, Is.Zero);
            }
            finally
            {
                Object.DestroyImmediate(masked);
                Object.DestroyImmediate(opaque);
                Object.DestroyImmediate(bark);
            }
        }

        [Test]
        public void MaskedClustersClipInTheVisibilityRaster()
        {
            if (!VgScene.Default.IsSupported) Assert.Ignore("Virtual geometry does not run on this device.");

            var masked = new Material(Shader.Find(MaskedShaderName));
            var opaque = new Material(Shader.Find(VgBenchmarkContent.DefaultShaderName));
            // A view across a 6 x 6 grid (about 130 m), hardware raster only, as the masked clusters take.
            var view = new VgBenchmarkCase("masked", new Vector3(-20f, 30f, -20f), new Vector3(70f, 0f, 70f), false, 0f)
            {
                Width = 640, Height = 360
            };
            try
            {
                Color32[] reference = Capture(opaque, view);
                masked.SetFloat(MaskXId, -1e6f);
                Color32[] none = Capture(masked, view);
                masked.SetFloat(MaskXId, 1e6f);
                Color32[] all = Capture(masked, view);
                masked.SetFloat(MaskXId, 60f);
                Color32[] half = Capture(masked, view);

                int covered = Covered(reference);
                Assert.That(covered, Is.GreaterThan(reference.Length / 10), "the view sees the content");
                Assert.That(VgBenchmark.CompareImages(reference, none).Different, Is.Zero,
                    "a mask that keeps every pixel draws the opaque image");
                Assert.That(Covered(all), Is.Zero, "a mask that cuts every pixel draws nothing");
                int kept = Covered(half);
                Assert.That(kept, Is.InRange(covered / 10, covered * 9 / 10), "the half mask keeps a part");
                for (int index = 0; index < half.Length; index++)
                {
                    if (IsCovered(half[index]) && !IsCovered(reference[index])) Assert.Fail($"pixel {index} is new");
                }
            }
            finally
            {
                Object.DestroyImmediate(masked);
                Object.DestroyImmediate(opaque);
            }
        }

        // A masked instance sends a cluster to the masked list only when one of its material slots is masked (as Nanite
        // rasters each material bin on its own path): the clusters of its opaque slots take the opaque lists.
        [Test]
        public void OpaqueClustersOfAMaskedInstanceTakeTheOpaqueLists()
        {
            if (!ClusterDagBuilder.IsSupported) Assert.Ignore("The cluster build needs a Windows x64 editor.");

            // The rigid test source with two slots: the rock (slot 0, opaque Bark; its vertex colour is (10, 20, 30)) and the
            // sheets (slot 1, masked).
            VgMeshSource source = VgAssemblySelectionTests.RigidSource();
            var materials = new int[source.Indices.Length / 3];
            for (int triangle = 0; triangle < materials.Length; triangle++)
            {
                materials[triangle] = source.Colors[source.Indices[triangle * 3]].Equals(new Color32(10, 20, 30, 255)) ? 0 : 1;
            }
            source.TriangleMaterials = materials;
            source.MaterialCount = 2;
            VgMeshData mesh = VgMeshBuilder.Build(source, VgMeshSettings.Default);
            var bark = new Material(Shader.Find("LoogaSoft/Bark"));
            var masked = new Material(Shader.Find("Hidden/Looga/VG Test Masked Uv"));
            var cameraObject = new GameObject("VgMaskedTests camera") { hideFlags = HideFlags.HideAndDontSave };
            try
            {
                using var scene = new VgScene { ChangeSink = null };
                using var renderer = new VgCameraRenderer(scene);
                if (!renderer.IsSupported) Assert.Ignore("virtual geometry is not supported on this device");

                renderer.Occlusion = false;
                renderer.ErrorPixels = 1e-4f;
                int handle = scene.Add(new VgInstance
                {
                    Mesh = mesh, LocalToWorld = Matrix4x4.identity, Materials = new[] { bark, masked }
                });
                scene.Flush();
                Assert.That(scene.GetRecord(handle)[26] & VgScene.MaskedFlag, Is.EqualTo(VgScene.MaskedFlag), "masked");
                var camera = cameraObject.AddComponent<Camera>();
                camera.enabled = false;
                camera.fieldOfView = 60f;
                camera.aspect = 1f;
                camera.nearClipPlane = 0.1f;
                camera.farClipPlane = 1000f;
                camera.transform.SetPositionAndRotation(new Vector3(0.3f, 0.4f, -4f), Quaternion.identity);
                using var cmd = new UnityEngine.Rendering.CommandBuffer { name = "VgMaskedTests" };
                renderer.RecordStandalone(cmd, camera, 256, 256, UnityEngine.Rendering.BuiltinRenderTextureType.None,
                    UnityEngine.Rendering.BuiltinRenderTextureType.None, VgStandaloneSteps.MainSelection);
                Graphics.ExecuteCommandBuffer(cmd);
                Assert.That(renderer.TryGetView(camera, out VgView view), "the view");
                var arguments = new uint[view.DrawArguments.count];
                view.DrawArguments.GetData(arguments);
                var visible = new uint[renderer.Visible.count];
                renderer.Visible.GetData(visible);
                int first = scene.GetMeshOffset(mesh) / 32;
                int opaqueClusters = 0;
                int maskedClusters = 0;
                var regionClusters = new int[VgView.MaskedBins];
                foreach ((int list, int firstEntry, int count) in
                    VgAssemblySelectionTests.MainTriangleLists(view, arguments))
                {
                    bool maskedList = list == VgView.ListCount;
                    for (int entry = 0; entry < count; entry++)
                    {
                        int word = (firstEntry + entry) * VgFrameBuffers.TriangleEntryWords;
                        VgCluster cluster = mesh.Clusters[(int)visible[word + 1] - first];
                        bool maskedSlot = (cluster.MaterialMask & 2u) != 0u;
                        Assert.That(maskedSlot, Is.EqualTo(maskedList),
                            $"a cluster with slots {cluster.MaterialMask} in list {list}");
                        if (!maskedList)
                        {
                            opaqueClusters++;
                            continue;
                        }
                        // A masked cluster takes the size region of its triangle count (as the hardware bins).
                        regionClusters[cluster.TriangleCount <= 32 ? 0 : cluster.TriangleCount <= 64 ? 1 : 2]++;
                        maskedClusters++;
                    }
                }
                // The masked raster bins: every masked cluster has a slot of the masked sheet material, so the record of
                // that bin holds all clusters of its size region (the largest record of the region).
                Assert.That(view.MaskedBinPass && view.MaskedMaterialBinned, "the masked raster bins ran");
                var data = new uint[view.MaskedBinData.count];
                view.MaskedBinData.GetData(data);
                for (int region = 0; region < VgView.MaskedBins; region++)
                {
                    uint largest = 0u;
                    for (int rank = 0; rank < VgView.MaximumMaskedRasterBins; rank++)
                    {
                        largest = Math.Max(largest, data[VgView.MaskedBinRecord(0, region, rank) * 4]);
                    }
                    Assert.That(largest, Is.EqualTo((uint)regionClusters[region]), $"masked size region {region}");
                }
                Debug.Log($"VgMaskedTests: {opaqueClusters} opaque and {maskedClusters} masked clusters of one instance");
                Assert.That(opaqueClusters, Is.GreaterThan(0), "the rock clusters take the opaque lists");
                Assert.That(maskedClusters, Is.GreaterThan(0), "the sheet clusters take the masked list");
            }
            finally
            {
                Object.DestroyImmediate(cameraObject);
                Object.DestroyImmediate(bark);
                Object.DestroyImmediate(masked);
            }
        }

        private static Color32[] Capture(Material material, VgBenchmarkCase view)
        {
            int slots = VgBenchmarkContent.Procedural(1, 24f).Mesh.MaterialCount;
            var materials = new Material[slots];
            System.Array.Fill(materials, material);
            VgBenchmarkContent content = VgBenchmarkContent.Procedural(6, 24f, materials);
            using var session = new VgBenchmarkSession(content);
            return session.Capture(view, VgDebugView.Instance);
        }

        private static Material[] Fill(Material material, VgBenchmarkContent content)
        {
            var materials = new Material[content.Mesh.MaterialCount];
            System.Array.Fill(materials, material);
            return materials;
        }

        // The pixels with virtual geometry (the capture is black elsewhere).
        private static int Covered(Color32[] pixels)
        {
            int count = 0;
            foreach (Color32 pixel in pixels)
            {
                if (IsCovered(pixel)) count++;
            }
            return count;
        }

        private static bool IsCovered(Color32 pixel)
        {
            return pixel.r != 0 || pixel.g != 0 || pixel.b != 0;
        }
    }
}
