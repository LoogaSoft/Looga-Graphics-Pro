using System.Collections.Generic;
using LoogaSoft.Instancing;
using NUnit.Framework;
using UnityEngine;
using Object = UnityEngine.Object;

namespace LoogaSoft.Instancing.Tests
{
    public sealed class TextureStreamingTests
    {
        private sealed class RecordingRequests : TextureStreaming.IMipRequests
        {
            internal readonly Dictionary<Texture2D, int> Requested = new();
            internal readonly List<Texture2D> Cleared = new();

            public void Request(Texture2D texture, int mip)
            {
                Requested[texture] = mip;
            }

            public void Clear(Texture2D texture)
            {
                Requested.Remove(texture);
                Cleared.Add(texture);
            }
        }

        private TextureStreaming.IMipRequests _oldRequests;

        [SetUp]
        public void SetUp()
        {
            // The project streaming (settings asset) would change the bias and keep time: stop it for the test.
            TextureStreaming.End();
            _oldRequests = TextureStreaming.Requests;
            TextureStreaming.ResetState();
        }

        [TearDown]
        public void TearDown()
        {
            TextureStreaming.Requests = _oldRequests;
            TextureStreaming.IncludeNonStreamed = false;
            TextureStreaming.ResetState();
            TextureStreaming.Begin(Resources.Load<TextureStreamingSettings>(TextureStreamingSettings.ResourceName));
        }

        [Test]
        public void WantedMipFollowsTexelsPerPixel()
        {
            var view = new TextureStreaming.View { PixelsPerMeter = 1000f };
            // 1024 texels over 1 m, 100 pixels per meter at 10 m: 10.24 texels per pixel = mip 3.
            Assert.That(TextureStreaming.WantedMip(1024, 11, 1f, 10f, view, 0), Is.EqualTo(3));
            Assert.That(TextureStreaming.WantedMip(1024, 11, 1f, 10f, view, -1), Is.EqualTo(2));
            // Twice the UV density (half the meters per UV unit) needs one mip less detail.
            Assert.That(TextureStreaming.WantedMip(1024, 11, 0.5f, 10f, view, 0), Is.EqualTo(4));
            Assert.That(TextureStreaming.WantedMip(1024, 11, 1f, 0.01f, view, 0), Is.EqualTo(0));
            Assert.That(TextureStreaming.WantedMip(1024, 11, 1f, 1e7f, view, 0), Is.EqualTo(10));
            Assert.That(TextureStreaming.WantedMip(1024, 11, 0f, 10f, view, 0), Is.EqualTo(0));
        }

        [Test]
        public void OrthographicViewsIgnoreDistance()
        {
            var view = new TextureStreaming.View { PixelsPerMeter = 100f, Orthographic = true };
            Assert.That(TextureStreaming.WantedMip(1024, 11, 1f, 1f, view, 0),
                Is.EqualTo(TextureStreaming.WantedMip(1024, 11, 1f, 1000f, view, 0)));
        }

        [Test]
        public void LodStartDistanceUsesThePreviousThreshold()
        {
            GameObject source = LodPrefab(out Material material);
            try
            {
                InstancePrototype prototype = InstancePrototype.FromPrefab(source);
                var view = new TextureStreaming.View { PixelsPerMeter = 1000f, LodScale = 2f };
                Assert.That(TextureStreaming.LodStartDistance(prototype, 0, 1f, view), Is.EqualTo(0f));
                float expected = prototype.LodSize * 1f * 2f * prototype.LodBias / 0.5f * 0.9f;
                Assert.That(TextureStreaming.LodStartDistance(prototype, 1, 1f, view), Is.EqualTo(expected).Within(1e-4f));
                Assert.That(TextureStreaming.LodStartDistance(prototype, 1, 0f, view), Is.EqualTo(0f));
                view.Orthographic = true;
                Assert.That(TextureStreaming.LodStartDistance(prototype, 1, 1f, view), Is.EqualTo(0f));
            }
            finally
            {
                Object.DestroyImmediate(source);
                Object.DestroyImmediate(material);
            }
        }

        [Test]
        public void RequestsFollowTheNearestPlacementAndClearWithTheRenderer()
        {
            var requests = new RecordingRequests();
            TextureStreaming.Requests = requests;
            TextureStreaming.IncludeNonStreamed = true;
            var texture = new Texture2D(1024, 1024, TextureFormat.RGBA32, true);
            var material = new Material(Shader.Find("Universal Render Pipeline/Unlit"));
            material.SetTexture("_BaseMap", texture);
            GameObject quad = GameObject.CreatePrimitive(PrimitiveType.Quad);
            quad.GetComponent<Renderer>().sharedMaterial = material;
            var renderer = new InstanceRenderer(layer: 30);
            try
            {
                int prototype = renderer.Register(InstancePrototype.FromPrefab(quad));
                renderer.Add(prototype, Matrix4x4.identity);
                renderer.Flush();

                // The 1 m quad (UV 0-1) at 10 m: 10.24 texels per pixel = mip 3, one finer with the default bias.
                var near = new TextureStreaming.View { Position = new Vector3(0f, 0f, -10f), PixelsPerMeter = 1000f };
                TextureStreaming.UpdateRequests(new[] { near });
                Assert.That(requests.Requested.TryGetValue(texture, out int nearMip), Is.True);
                Assert.That(nearMip, Is.EqualTo(2));

                // Two views: the nearer view wins.
                var far = new TextureStreaming.View { Position = new Vector3(0f, 0f, -1000f), PixelsPerMeter = 1000f };
                TextureStreaming.UpdateRequests(new[] { far });
                Assert.That(requests.Requested[texture], Is.EqualTo(9));
                TextureStreaming.UpdateRequests(new[] { far, near });
                Assert.That(requests.Requested[texture], Is.EqualTo(2));

                renderer.Dispose();
                TextureStreaming.UpdateRequests(new[] { near });
                Assert.That(requests.Requested.ContainsKey(texture), Is.False);
                Assert.That(requests.Cleared, Does.Contain(texture));
            }
            finally
            {
                renderer.Dispose();
                Object.DestroyImmediate(quad);
                Object.DestroyImmediate(material);
                Object.DestroyImmediate(texture);
            }
        }

        [Test]
        public void FinerMipsStayForTheKeepTime()
        {
            var requests = new RecordingRequests();
            TextureStreaming.Requests = requests;
            TextureStreaming.IncludeNonStreamed = true;
            TextureStreaming.TestKeepSeconds = 5f;
            double now = 100.0;
            TextureStreaming.Clock = () => now;
            var texture = new Texture2D(1024, 1024, TextureFormat.RGBA32, true);
            var material = new Material(Shader.Find("Universal Render Pipeline/Unlit"));
            material.SetTexture("_BaseMap", texture);
            GameObject quad = GameObject.CreatePrimitive(PrimitiveType.Quad);
            quad.GetComponent<Renderer>().sharedMaterial = material;
            var renderer = new InstanceRenderer(layer: 30);
            try
            {
                int prototype = renderer.Register(InstancePrototype.FromPrefab(quad));
                renderer.Add(prototype, Matrix4x4.identity);
                renderer.Flush();
                var near = new TextureStreaming.View { Position = new Vector3(0f, 0f, -10f), PixelsPerMeter = 1000f };
                var far = new TextureStreaming.View { Position = new Vector3(0f, 0f, -1000f), PixelsPerMeter = 1000f };

                TextureStreaming.UpdateRequests(new[] { near });
                Assert.That(requests.Requested[texture], Is.EqualTo(2));
                now += 2.0;
                TextureStreaming.UpdateRequests(new[] { far });
                Assert.That(requests.Requested[texture], Is.EqualTo(2), "The finer mip stays within the keep time.");
                now += 4.0;
                TextureStreaming.UpdateRequests(new[] { far });
                Assert.That(requests.Requested[texture], Is.EqualTo(9), "After the keep time the request follows the view.");

                TextureStreaming.UpdateRequests(new[] { near });
                renderer.Dispose();
                now += 1.0;
                TextureStreaming.UpdateRequests(new[] { near });
                Assert.That(requests.Requested.ContainsKey(texture), Is.True, "A texture that no draw wants stays for the keep time.");
                now += 10.0;
                TextureStreaming.UpdateRequests(new[] { near });
                Assert.That(requests.Requested.ContainsKey(texture), Is.False);
            }
            finally
            {
                renderer.Dispose();
                Object.DestroyImmediate(quad);
                Object.DestroyImmediate(material);
                Object.DestroyImmediate(texture);
            }
        }

        [Test]
        public void TheNearestInstanceOfAllRenderersDecides()
        {
            WithTwoRenderers((requests, texture) =>
            {
                TextureStreaming.UpdateRequests(new[] { ViewAt(-10f) });
                Assert.That(requests.Requested[texture], Is.EqualTo(2), "The near renderer decides.");
                TextureStreaming.UpdateRequests(new[] { ViewAt(-1000f) });
                Assert.That(requests.Requested[texture], Is.EqualTo(9));
                TextureStreaming.UpdateRequests(new[] { ViewAt(1990f) });
                Assert.That(requests.Requested[texture], Is.EqualTo(2), "The other renderer decides.");
            });
        }

        [Test]
        public void AnUpdateOverManyFramesWritesTheSameRequestsAtItsEnd()
        {
            WithTwoRenderers((requests, texture) =>
            {
                TextureStreaming.BeginUpdate(new[] { ViewAt(-10f) });
                int steps = 1;
                var watch = System.Diagnostics.Stopwatch.StartNew();
                while (!TextureStreaming.ContinueUpdate(0.0, false))
                {
                    Assert.That(requests.Requested, Is.Empty, "The requests change only at the end.");
                    Assert.That(watch.Elapsed.TotalSeconds, Is.LessThan(10.0), "The worker thread must end.");
                    steps++;
                }
                Assert.That(steps, Is.GreaterThan(2), "Each step stops after its time.");
                Assert.That(requests.Requested[texture], Is.EqualTo(2));
            });
        }

        [Test]
        public void ANewUpdateReplacesACalculationOnTheWorkerThread()
        {
            WithTwoRenderers((requests, texture) =>
            {
                TextureStreaming.BeginUpdate(new[] { ViewAt(-1000f) });
                Assert.That(TextureStreaming.ContinueUpdate(double.PositiveInfinity, false), Is.False,
                    "The worker thread calculates now.");
                TextureStreaming.UpdateRequests(new[] { ViewAt(-10f) });
                Assert.That(requests.Requested[texture], Is.EqualTo(2), "Only the new update counts.");
            });
        }

        [Test]
        public void TheBlockSearchFindsTheSameDistanceAsAPlainSearch()
        {
            var random = new System.Random(1);
            var boxes = new List<Bounds>();
            for (int i = 0; i < 1000; i++)
            {
                boxes.Add(new Bounds(RandomPoint(random), RandomPoint(random) * 0.02f));
            }
            var placements = new TextureStreamingDistances.Placements(boxes, 1f, 1f, true);
            Assert.That(placements.BlockMinimums, Is.Not.Null);
            for (int i = 0; i < 200; i++)
            {
                Vector3 point = RandomPoint(random) * 1.5f;
                float expected = float.MaxValue;
                foreach (Bounds box in boxes)
                {
                    expected = Mathf.Min(expected, Mathf.Sqrt(box.SqrDistance(point)));
                }
                Assert.That(TextureStreamingDistances.Nearest(placements, point), Is.EqualTo(expected).Within(0.01f));
            }
        }

        private static Vector3 RandomPoint(System.Random random)
        {
            return new Vector3((float)random.NextDouble(), (float)random.NextDouble() * 0.1f, (float)random.NextDouble()) *
                1000f;
        }

        // Two renderers with the same quad prototype, one instance at 0 m and one at 2000 m.
        private static void WithTwoRenderers(System.Action<RecordingRequests, Texture2D> test)
        {
            var requests = new RecordingRequests();
            TextureStreaming.Requests = requests;
            TextureStreaming.IncludeNonStreamed = true;
            var texture = new Texture2D(1024, 1024, TextureFormat.RGBA32, true);
            var material = new Material(Shader.Find("Universal Render Pipeline/Unlit"));
            material.SetTexture("_BaseMap", texture);
            GameObject quad = GameObject.CreatePrimitive(PrimitiveType.Quad);
            quad.GetComponent<Renderer>().sharedMaterial = material;
            var first = new InstanceRenderer(layer: 30);
            var second = new InstanceRenderer(layer: 30);
            try
            {
                first.Add(first.Register(InstancePrototype.FromPrefab(quad)), Matrix4x4.identity);
                first.Flush();
                second.Add(second.Register(InstancePrototype.FromPrefab(quad)),
                    Matrix4x4.Translate(new Vector3(0f, 0f, 2000f)));
                second.Flush();
                test(requests, texture);
            }
            finally
            {
                first.Dispose();
                second.Dispose();
                Object.DestroyImmediate(quad);
                Object.DestroyImmediate(material);
                Object.DestroyImmediate(texture);
            }
        }

        private static TextureStreaming.View ViewAt(float z)
        {
            return new TextureStreaming.View { Position = new Vector3(0f, 0f, z), PixelsPerMeter = 1000f };
        }

        [Test]
        public void TexturesWithoutStreamingAreReadyForReadsAndShowTheirFullSize()
        {
            var requests = new RecordingRequests();
            TextureStreaming.Requests = requests;
            var texture = new Texture2D(256, 128, TextureFormat.RGBA32, true);
            try
            {
                Assert.That(TextureStreaming.RequireForRead(texture, 64), Is.True);
                TextureStreaming.Release(texture);
                Assert.That(requests.Requested, Is.Empty);
                Assert.That(requests.Cleared, Is.Empty);
                Assert.That(TextureStreaming.ResidentSize(texture), Is.EqualTo(new Vector3Int(256, 128, texture.mipmapCount)));
            }
            finally
            {
                Object.DestroyImmediate(texture);
            }
        }

        // A prefab with two LOD levels: LOD 0 until a screen height of 0.5, LOD 1 until 0.1.
        private static GameObject LodPrefab(out Material material)
        {
            material = new Material(Shader.Find("Universal Render Pipeline/Unlit"));
            var root = new GameObject("LOD prefab");
            var lod0 = GameObject.CreatePrimitive(PrimitiveType.Cube);
            var lod1 = GameObject.CreatePrimitive(PrimitiveType.Cube);
            lod0.transform.SetParent(root.transform, false);
            lod1.transform.SetParent(root.transform, false);
            lod0.GetComponent<Renderer>().sharedMaterial = material;
            lod1.GetComponent<Renderer>().sharedMaterial = material;
            var group = root.AddComponent<LODGroup>();
            group.SetLODs(new[]
            {
                new LOD(0.5f, new Renderer[] { lod0.GetComponent<Renderer>() }),
                new LOD(0.1f, new Renderer[] { lod1.GetComponent<Renderer>() })
            });
            group.RecalculateBounds();
            return root;
        }
    }
}
