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
    }
}
