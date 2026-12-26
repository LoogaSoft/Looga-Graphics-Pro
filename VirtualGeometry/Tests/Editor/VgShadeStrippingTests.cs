using System.Linq;
using LoogaSoft.VirtualGeometry.Editor;
using NUnit.Framework;
using UnityEditor.Rendering;
using UnityEngine;

namespace LoogaSoft.VirtualGeometry.Tests.Editor
{
    /// <summary>Tests of the build rules for the pixel pass and the compute form of virtual geometry materials.</summary>
    internal sealed class VgShadeStrippingTests
    {
        [Test]
        public void PixelPassStaysOnlyForKeywordsWithoutComputeForm()
        {
            Assert.That(VgShaderStripping.NeedsPixelPass(new[] { "_EMISSION" }, "_USE_BACKLIGHTING _CAVITY", ""), Is.False);
            Assert.That(VgShaderStripping.NeedsPixelPass(new string[0], "", ""), Is.False);
            Assert.That(VgShaderStripping.NeedsPixelPass(new[] { "_EMISSION", "_CAVITY" }, "_USE_BACKLIGHTING _CAVITY", ""),
                Is.True);
            Assert.That(VgShaderStripping.NeedsPixelPass(new[] { "_GROUND_TERRAIN" }, "", "_GROUND_TERRAIN"), Is.True);
            Assert.That(VgShaderStripping.NeedsPixelPass(new[] { "PROBE_VOLUMES_L1" }, "", ""), Is.True);
        }

        [Test]
        public void VertexStageOfPixelPassStays()
        {
            Assert.That(VgShaderStripping.StripsStage(ShaderType.Fragment), Is.True);
            Assert.That(VgShaderStripping.StripsStage(ShaderType.Vertex), Is.False);
        }

        [Test]
        public void BuildKeepsTheVariantsForAssemblyMeshes()
        {
            var compute = Resources.Load<ComputeShader>("LoogaLitVgShade");
            var materials = new VgShadeMaterials();
            foreach (string[] keywords in new[] { new string[0], new[] { "_USE_MASK_MAP" }, new[] { "_LOOGA_MOSS", "_EMISSION" } })
            {
                Assert.That(materials.Uses(compute, keywords.Append(VgComputeShading.AssembliesKeyword).ToList()),
                    Is.EqualTo(materials.Uses(compute, keywords)), string.Join(" ", keywords));
            }
        }

        [Test]
        public void ShadersForManyMaterialsKeepTheVariantsOfTheirMaterials()
        {
            var single = Resources.Load<ComputeShader>("LoogaFoliageVgShade");
            var many = Resources.Load<ComputeShader>("LoogaFoliageVgShadeMany");
            var materials = new VgShadeMaterials();
            foreach (string[] keywords in new[]
                { new string[0], new[] { "_MASKMAP" }, new[] { "_MASKMAP", "_USE_BACKLIGHTING", "_LOOGA_COVERING" } })
            {
                bool used = materials.Uses(single, keywords);
                foreach (string kind in new[] { VgComputeShading.TrianglesKeyword, VgComputeShading.VoxelsKeyword })
                {
                    Assert.That(materials.Uses(many, keywords.Append(kind).ToList()), Is.EqualTo(used), string.Join(" ", keywords) + kind);
                }
                Assert.That(materials.Uses(many, keywords), Is.EqualTo(used), string.Join(" ", keywords));
            }
        }

        [Test]
        public void MaterialTextGivesShaderAndKeywords()
        {
            const string text = "%YAML 1.1\n--- !u!21 &2100000\nMaterial:\n" +
                "  m_Shader: {fileID: 4800000, guid: 0123456789abcdef0123456789abcdef, type: 3}\n" +
                "  m_ValidKeywords:\n  - _MASKMAP\n  - _USE_BACKLIGHTING\n  m_InvalidKeywords:\n  - _OLD\n  m_LightmapFlags: 4\n" +
                "--- !u!21 &1\nMaterial:\n  m_Shader: {fileID: 1, guid: fedcba9876543210fedcba9876543210, type: 3}\n" +
                "  m_ValidKeywords: []\n  m_InvalidKeywords: []\n--- !u!114 &2\nMonoBehaviour:\n";
            var materials = VgShadeMaterials.Read(text).ToList();
            Assert.That(materials, Has.Count.EqualTo(2));
            Assert.That(materials[0].Shader, Is.EqualTo("0123456789abcdef0123456789abcdef"));
            Assert.That(materials[0].Keywords, Is.EquivalentTo(new[] { "_MASKMAP", "_USE_BACKLIGHTING", "_OLD" }));
            Assert.That(materials[1].Keywords, Is.Empty);
        }
    }
}
