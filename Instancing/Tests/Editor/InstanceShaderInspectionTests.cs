using NUnit.Framework;
using UnityEngine;
using Object = UnityEngine.Object;

namespace LoogaSoft.Instancing.EditorTests
{
    public sealed class InstanceShaderInspectionTests
    {
        [Test]
        public void TagsReadWithoutActivePipeline()
        {
            Shader shader = Shader.Find("Hidden/Looga/Tests/Instance Tags");
            Assert.That(shader, Is.Not.Null);
            var material = new Material(shader);
            string pipeline = Shader.globalRenderPipeline;
            try
            {
                // The editor has no pipeline tag while it loads the scene at launch.
                Shader.globalRenderPipeline = string.Empty;
                Assert.That(material.GetTag("LoogaInstanceAppearance", false, string.Empty), Is.Empty);
                Assert.That(InstanceShaderInspection.GetTag(material, "LoogaInstanceAppearance"), Is.EqualTo("Data"));
                Assert.That(InstanceShaderInspection.GetTag(material, "LoogaInstanceDeformation"), Is.Empty);
            }
            finally
            {
                Shader.globalRenderPipeline = pipeline;
                Object.DestroyImmediate(material);
            }
            Assert.That(InstanceShaderInspection.GetTag(null, "LoogaInstanceAppearance"), Is.Empty);
        }

        // Stage F step 7a: the material values decide the motion of a Looga vegetation shader, not the shader.
        [TestCase("LoogaSoft/Foliage")]
        [TestCase("LoogaSoft/Bark")]
        [TestCase("LoogaSoft/Grass")]
        [TestCase("LoogaSoft/Foliage/SeedMesh")]
        public void VegetationMaterialMovesOnlyWithItsValues(string shaderName)
        {
            Shader shader = Shader.Find(shaderName);
            Assert.That(shader, Is.Not.Null, shaderName);
            var material = new Material(shader);
            try
            {
                MakeStill(material);
                Assert.That(InstanceShaderInspection.CanDeform(material), Is.False, "all wind values zero");

                // Each value alone moves the vertices.
                (string Property, int Index)[] values =
                {
                    ("_WindParams", 0), ("_BranchWind", 0), ("_LeafWind", 0), ("_InteractionParams", 0), ("_GroundParams", 2)
                };
                foreach ((string property, int index) in values)
                {
                    Vector4 value = material.GetVector(property);
                    value[index] = 0.1f;
                    material.SetVector(property, value);
                    Assert.That(InstanceShaderInspection.CanDeform(material), Is.True, property);
                    MakeStill(material);
                }

                material.SetVector("_WindParams", new Vector4(float.NaN, 1.5f, 5, 0));
                Assert.That(InstanceShaderInspection.CanDeform(material), Is.True, "a NaN amplitude");
                MakeStill(material);

                if (material.HasProperty("_WindSkeletonOn"))
                {
                    material.EnableKeyword("_LOOGA_WIND_SKELETON");
                    Assert.That(InstanceShaderInspection.CanDeform(material), Is.True, "wind skeleton");
                }
            }
            finally
            {
                Object.DestroyImmediate(material);
            }
        }

        // A scope reads each shader once. Each material keeps its own answer.
        [Test]
        public void SharedShadersGiveTheSameAnswers()
        {
            Shader lit = Shader.Find("Universal Render Pipeline/Lit");
            var materials = new[] { new Material(lit), new Material(lit), new Material(Shader.Find("Sprites/Default")) };
            try
            {
                materials[1].SetShaderPassEnabled("ShadowCaster", false);
                const InstanceShaderCapabilities required = InstanceShaderCapabilities.Surface | InstanceShaderCapabilities.Shadow;
                var expected = System.Array.ConvertAll(materials, Answer);
                using (InstanceShaderInspection.ShareShaders())
                {
                    Assert.That(System.Array.ConvertAll(materials, Answer), Is.EqualTo(expected));
                    Assert.That(System.Array.ConvertAll(materials, Answer), Is.EqualTo(expected), "from the shared facts");
                }
                Assert.That(expected[1], Is.Not.EqualTo(expected[0]), "a disabled pass belongs to the material");

                string Answer(Material material)
                {
                    bool valid = InstanceShaderInspection.TryValidate(material, required, out string reason);
                    return valid + " " + reason + " " + InstanceShaderInspection.Inspect(material);
                }
            }
            finally
            {
                foreach (Material material in materials) Object.DestroyImmediate(material);
            }
        }

        [Test]
        public void StillShadersAndMissingMaterialsDoNotDeform()
        {
            var lit = new Material(Shader.Find("Universal Render Pipeline/Lit"));
            try
            {
                Assert.That(InstanceShaderInspection.CanDeform(lit), Is.False);
                Assert.That(InstanceShaderInspection.CanDeform(null), Is.False);
            }
            finally
            {
                Object.DestroyImmediate(lit);
            }
        }

        // The values of the rigid plants of the 12-10 plant wind refresh: amplitudes zero, speeds and phases kept.
        private static void MakeStill(Material material)
        {
            material.SetVector("_WindParams", new Vector4(0, 1.5f, 5, 0));
            material.SetVector("_BranchWind", new Vector4(0, 2, 3, 0));
            material.SetVector("_LeafWind", new Vector4(0, 5, 0, 0.5f));
            material.SetVector("_InteractionParams", Vector4.zero);
            material.SetVector("_GroundParams", new Vector4(0.5f, 0.5f, 0, 1));
            material.DisableKeyword("_LOOGA_WIND_SKELETON");
        }
    }
}
