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
