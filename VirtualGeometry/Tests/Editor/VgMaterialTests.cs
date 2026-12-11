using LoogaSoft.VirtualGeometry.Editor;
using NUnit.Framework;
using UnityEngine;
using UnityEngine.Rendering;
using Object = UnityEngine.Object;

namespace LoogaSoft.VirtualGeometry.Tests
{
    /// <summary>
    /// The material contract with LoogaSoft/Lit: the masked switch of its SubShader tag, the two-sided and shadow bias
    /// instance flags, and the reasons that keep a material on meshes (VgMaterials.Issue).
    /// </summary>
    public sealed class VgMaterialTests
    {
        private const string LitShaderName = "LoogaSoft/Lit";

        [Test]
        public void LitMaskedStateFollowsAlphaClip()
        {
            var lit = new Material(Shader.Find(LitShaderName));
            try
            {
                lit.SetFloat("_AlphaClip", 0f);
                Assert.That(VgScene.IsMasked(lit), Is.False, "alpha clip off");
                lit.SetFloat("_AlphaClip", 1f);
                Assert.That(VgScene.IsMasked(lit), Is.True, "alpha clip on");
            }
            finally
            {
                Object.DestroyImmediate(lit);
            }
        }

        [Test]
        public void LitInstanceFlagsFollowTheMaterial()
        {
            var lit = new Material(Shader.Find(LitShaderName));
            var twoSided = new Material(lit);
            twoSided.SetFloat("_Cull", (float)CullMode.Off);
            VgBenchmarkContent content = VgBenchmarkContent.Procedural(1, 24f);
            using var scene = new VgScene { ChangeSink = null };
            try
            {
                Assert.That(VgScene.IsTwoSided(lit), Is.False, "back faces culled");
                Assert.That(VgScene.IsTwoSided(twoSided), Is.True, "render face both");
                int handle = scene.Add(new VgInstance
                {
                    Mesh = content.Mesh, LocalToWorld = Matrix4x4.identity, Materials = Fill(lit, content),
                    CastShadows = true
                });
                uint flags = scene.GetRecord(handle)[26];
                Assert.That(flags & VgScene.TwoSidedFlag, Is.Zero, "one-sided instance");
                Assert.That(flags & VgScene.UrpShadowBiasFlag, Is.EqualTo(VgScene.UrpShadowBiasFlag),
                    "Lit casts with the URP bias");
                scene.SetMaterials(handle, Fill(twoSided, content));
                Assert.That(scene.GetRecord(handle)[26] & VgScene.TwoSidedFlag, Is.EqualTo(VgScene.TwoSidedFlag),
                    "two-sided instance");
                scene.SetMaterials(handle, Fill(lit, content));
                Assert.That(scene.GetRecord(handle)[26] & VgScene.TwoSidedFlag, Is.Zero, "one-sided again");
            }
            finally
            {
                Object.DestroyImmediate(lit);
                Object.DestroyImmediate(twoSided);
            }
        }

        [Test]
        public void IssueKeepsUnsupportedMaterialsOnMeshes()
        {
            var lit = new Material(Shader.Find(LitShaderName));
            var urp = new Material(Shader.Find("Universal Render Pipeline/Lit"));
            try
            {
                Assert.That(VgMaterials.Issue(lit), Is.Null, "opaque Lit");
                lit.SetFloat("_Cull", (float)CullMode.Off);
                Assert.That(VgMaterials.Issue(lit), Is.Null, "two-sided Lit");
                lit.SetFloat("_AlphaClip", 1f);
                Assert.That(VgMaterials.Issue(lit), Is.Null, "masked Lit");

                Assert.That(VgMaterials.Issue(null), Is.Not.Null, "no material");
                Assert.That(VgMaterials.Issue(urp), Does.Contain("has no VgResolve pass"), "shader without the pass");

                // A resolve without a mesh G-buffer pass: the meshes would be lit by another model.
                var forwardOnly = new Material(Shader.Find("Hidden/Looga/VG Test Resolve"));
                Assert.That(VgMaterials.Issue(forwardOnly), Does.Contain(VgMaterials.MeshGBufferLightMode));
                Object.DestroyImmediate(forwardOnly);

                var front = new Material(lit);
                front.SetFloat("_Cull", (float)CullMode.Front);
                Assert.That(VgMaterials.Issue(front), Does.Contain("front faces"));
                Object.DestroyImmediate(front);

                var transparent = new Material(lit) { renderQueue = (int)RenderQueue.Transparent };
                Assert.That(VgMaterials.Issue(transparent), Does.Contain("transparent"));
                Object.DestroyImmediate(transparent);

                var impasto = new Material(lit);
                impasto.EnableKeyword("_LOOGA_IMPASTO");
                Assert.That(VgMaterials.Issue(impasto), Does.Contain("_LOOGA_IMPASTO"));
                Object.DestroyImmediate(impasto);
            }
            finally
            {
                Object.DestroyImmediate(lit);
                Object.DestroyImmediate(urp);
            }
        }

        [Test]
        public void VirtualGeometryPassesIncludeThePageMask()
        {
            Assert.That(VgMaterials.IsVirtualGeometryPass(VgMaterials.MaskedPagesPassName), Is.True);
            Assert.That(VgMaterials.IsVirtualGeometryPass(VgMaterials.ShadeCopyPassName), Is.True);
            Assert.That(VgMaterials.IsVirtualGeometryPass("UniversalGBuffer"), Is.False);
        }

        private static Material[] Fill(Material material, VgBenchmarkContent content)
        {
            var materials = new Material[content.Mesh.MaterialCount];
            for (int index = 0; index < materials.Length; index++)
            {
                materials[index] = material;
            }
            return materials;
        }
    }
}
