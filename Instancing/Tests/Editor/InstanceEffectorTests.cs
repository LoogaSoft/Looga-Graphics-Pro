using System;
using System.Collections;
using System.Reflection;
using LoogaSoft.Instancing.Editor;
using NUnit.Framework;
using UnityEditor.SceneManagement;
using UnityEngine;
using UnityEngine.Rendering;
using UnityEngine.SceneManagement;
using Object = UnityEngine.Object;

namespace LoogaSoft.Instancing.Tests
{
    public sealed class InstanceEffectorTests
    {
        private const string ShaderName = "Hidden/Looga/Tests/Effector Targets";

        [Test]
        public void TargetsListMarkedPropertiesWithDeclarations()
        {
            Shader shader = Shader.Find(ShaderName);
            Assert.IsNotNull(shader);

            var targets = InstanceEffectorTargets.Get(shader);
            Assert.That(targets.Count, Is.EqualTo(2));
            Assert.That(targets[0].Name, Is.EqualTo("_TestFloat"));
            Assert.That(targets[1].Name, Is.EqualTo("_TestColor"));
            Assert.That(targets[1].IsColor, Is.True);
            Assert.That(InstanceEffectorTargetValidation.MissingDeclarations(shader), Is.Empty);
        }

        [Test]
        public void ResolveAppliesOperations()
        {
            var material = new Vector4(2f, 3f, 4f, 1f);
            var value = new Vector4(0.5f, 2f, 1f, 1f);
            Assert.That(InstanceEffectorTargets.Resolve(InstanceEffectorOperation.None, value, material), Is.EqualTo(material));
            Assert.That(InstanceEffectorTargets.Resolve(InstanceEffectorOperation.Set, value, material), Is.EqualTo(value));
            Assert.That(InstanceEffectorTargets.Resolve(InstanceEffectorOperation.Multiply, value, material),
                Is.EqualTo(new Vector4(1f, 6f, 4f, 1f)));
            Assert.That(InstanceEffectorTargets.Resolve(InstanceEffectorOperation.Add, value, material),
                Is.EqualTo(new Vector4(2.5f, 5f, 5f, 2f)));
        }

        [Test]
        public void RendererWritesEffectorValuesAndMaterialDefaults()
        {
            if (SystemInfo.graphicsDeviceType != GraphicsDeviceType.Direct3D12 || !SystemInfo.supportsComputeShaders)
            {
                Assert.Ignore("InstanceRenderer uploads require Direct3D 12 compute support.");
            }

            Scene scene = EditorSceneManager.NewPreviewScene();
            GameObject source = null;
            Material material = null;
            InstanceRenderer renderer = null;
            try
            {
                source = GameObject.CreatePrimitive(PrimitiveType.Cube);
                SceneManager.MoveGameObjectToScene(source, scene);
                Object.DestroyImmediate(source.GetComponent<Collider>());
                material = new Material(Shader.Find(ShaderName));
                source.GetComponent<Renderer>().sharedMaterial = material;

                renderer = new InstanceRenderer();
                int prototype = renderer.Register(InstancePrototype.FromPrefab(source));
                InstanceHandle first = renderer.Add(prototype, Matrix4x4.Translate(Vector3.right));
                renderer.Add(prototype, Matrix4x4.Translate(Vector3.left));

                int floatId = Shader.PropertyToID("_TestFloat");
                int colorId = Shader.PropertyToID("_TestColor");
                var values = new[]
                {
                    new InstanceEffectorValue(floatId, InstanceEffectorOperation.Set, new Vector4(5f, 0f, 0f, 0f)),
                    new InstanceEffectorValue(colorId, InstanceEffectorOperation.Multiply, new Vector4(2f, 2f, 0.5f, 1f))
                };
                Assert.That(renderer.SetEffectorValues(first, values), Is.True);
                renderer.Flush();

                Assert.That(renderer.TryGetEffectorLayout(prototype, floatId, out int floatOffset, out int capacity), Is.True);
                Assert.That(renderer.TryGetEffectorLayout(prototype, colorId, out int colorOffset, out _), Is.True);
                float[] data = ReadBuffer(GetPopulationBuffer(renderer, prototype));
                // Slots 0 and 1: the first instance has the values, the second keeps the material values. A float
                // property has one float for each slot, because the GPU reads it with the stride of the HLSL float.
                Assert.That(data[floatOffset], Is.EqualTo(5f).Within(0.0001f));
                Assert.That(data[floatOffset + 1], Is.EqualTo(2f).Within(0.0001f));
                Assert.That(floatOffset % 4, Is.Zero, "Blocks start on 16 bytes.");
                Color expected = ToShader(new Color(1f, 0.5f, 0.5f, 1f));
                Color unchanged = ToShader(new Color(0.5f, 0.25f, 1f, 1f));
                AssertColor(data, colorOffset, expected);
                AssertColor(data, colorOffset + 4, unchanged);

                // Empty values return the instance to the material values.
                Assert.That(renderer.SetEffectorValues(first, ReadOnlySpan<InstanceEffectorValue>.Empty), Is.True);
                renderer.Flush();
                data = ReadBuffer(GetPopulationBuffer(renderer, prototype));
                Assert.That(data[floatOffset], Is.EqualTo(2f).Within(0.0001f));
                AssertColor(data, colorOffset, unchanged);
                Assert.That(capacity, Is.GreaterThanOrEqualTo(2));

                var unmarked = new[]
                {
                    new InstanceEffectorValue(Shader.PropertyToID("_Unmarked"), InstanceEffectorOperation.Set, Vector4.one)
                };
                Assert.Throws<ArgumentException>(() => renderer.SetEffectorValues(first, unmarked));
            }
            finally
            {
                renderer?.Dispose();
                if (material) Object.DestroyImmediate(material);
                if (source) Object.DestroyImmediate(source);
                EditorSceneManager.ClosePreviewScene(scene);
            }
        }

        // Two materials on one mesh share a data block. Multiply must resolve against the material of each part.
        [Test]
        public void PartsWithDifferentMaterialsResolveAgainstTheirOwnMaterial()
        {
            if (SystemInfo.graphicsDeviceType != GraphicsDeviceType.Direct3D12 || !SystemInfo.supportsComputeShaders)
            {
                Assert.Ignore("InstanceRenderer uploads require Direct3D 12 compute support.");
            }

            Scene scene = EditorSceneManager.NewPreviewScene();
            GameObject source = null;
            Mesh mesh = null;
            Material first = null;
            Material second = null;
            InstanceRenderer renderer = null;
            try
            {
                source = GameObject.CreatePrimitive(PrimitiveType.Cube);
                SceneManager.MoveGameObjectToScene(source, scene);
                Object.DestroyImmediate(source.GetComponent<Collider>());
                mesh = Object.Instantiate(source.GetComponent<MeshFilter>().sharedMesh);
                int[] triangles = mesh.triangles;
                mesh.subMeshCount = 2;
                mesh.SetTriangles(triangles[..18], 0);
                mesh.SetTriangles(triangles[18..], 1);
                source.GetComponent<MeshFilter>().sharedMesh = mesh;
                first = new Material(Shader.Find(ShaderName));
                second = new Material(Shader.Find(ShaderName));
                first.SetFloat("_TestFloat", 2f);
                second.SetFloat("_TestFloat", 3f);
                source.GetComponent<Renderer>().sharedMaterials = new[] { first, second };

                renderer = new InstanceRenderer();
                int prototype = renderer.Register(InstancePrototype.FromPrefab(source));
                InstanceHandle handle = renderer.Add(prototype, Matrix4x4.identity);
                renderer.Add(prototype, Matrix4x4.Translate(Vector3.right));
                int floatId = Shader.PropertyToID("_TestFloat");
                var values = new[]
                {
                    new InstanceEffectorValue(floatId, InstanceEffectorOperation.Multiply, new Vector4(2f, 0f, 0f, 0f))
                };
                Assert.That(renderer.SetEffectorValues(handle, values), Is.True);
                renderer.Flush();

                Assert.That(renderer.TryGetEffectorLayout(prototype, 0, floatId, out int firstOffset), Is.True);
                Assert.That(renderer.TryGetEffectorLayout(prototype, 1, floatId, out int secondOffset), Is.True);
                Assert.That(firstOffset, Is.Not.EqualTo(secondOffset));
                float[] data = ReadBuffer(GetPopulationBuffer(renderer, prototype));
                Assert.That(data[firstOffset], Is.EqualTo(4f).Within(0.0001f));
                Assert.That(data[secondOffset], Is.EqualTo(6f).Within(0.0001f));
                Assert.That(data[firstOffset + 1], Is.EqualTo(2f).Within(0.0001f), "No value: the first material value.");
                Assert.That(data[secondOffset + 1], Is.EqualTo(3f).Within(0.0001f), "No value: the second material value.");
            }
            finally
            {
                renderer?.Dispose();
                if (first) Object.DestroyImmediate(first);
                if (second) Object.DestroyImmediate(second);
                if (mesh) Object.DestroyImmediate(mesh);
                if (source) Object.DestroyImmediate(source);
                EditorSceneManager.ClosePreviewScene(scene);
            }
        }

        private static Color ToShader(Color color)
        {
            return QualitySettings.activeColorSpace == ColorSpace.Linear ? color.linear : color;
        }

        private static void AssertColor(float[] data, int offset, Color expected)
        {
            for (int i = 0; i < 4; i++)
            {
                Assert.That(data[offset + i], Is.EqualTo(expected[i]).Within(0.0001f), "Channel " + i);
            }
        }

        private static GraphicsBuffer GetPopulationBuffer(InstanceRenderer renderer, int prototype)
        {
            FieldInfo populationsField = typeof(InstanceRenderer).GetField("_populations",
                BindingFlags.Instance | BindingFlags.NonPublic);
            Assert.IsNotNull(populationsField);
            object population = ((IList)populationsField.GetValue(renderer))[prototype];
            FieldInfo bufferField = population.GetType().GetField("Buffer",
                BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic);
            Assert.IsNotNull(bufferField);
            return (GraphicsBuffer)bufferField.GetValue(population);
        }

        private static float[] ReadBuffer(GraphicsBuffer buffer)
        {
            var data = new float[buffer.count];
            buffer.GetData(data);
            return data;
        }
    }
}
