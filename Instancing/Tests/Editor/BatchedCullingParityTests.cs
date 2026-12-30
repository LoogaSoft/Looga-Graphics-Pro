using System.Collections.Generic;
using NUnit.Framework;
using UnityEditor.SceneManagement;
using UnityEngine;
using UnityEngine.Rendering;
using UnityEngine.Rendering.Universal;
using UnityEngine.SceneManagement;
using Object = UnityEngine.Object;

namespace LoogaSoft.Instancing.Tests
{
    // The renderer-wide culling passes must write the same visible lists as the population passes.
    public sealed class BatchedCullingParityTests
    {
        private Scene _scene;
        private Material _material;
        private readonly List<Object> _objects = new();

        [SetUp]
        public void SetUp()
        {
            if (SystemInfo.graphicsDeviceType != GraphicsDeviceType.Direct3D12 || !SystemInfo.supportsComputeShaders)
            {
                Assert.Ignore("Instance culling requires Direct3D 12 compute support.");
            }
            if (!(GraphicsSettings.currentRenderPipeline is UniversalRenderPipelineAsset))
            {
                Assert.Ignore("The parity test uses a URP camera request.");
            }
            _scene = EditorSceneManager.NewPreviewScene();
            _material = new Material(Shader.Find("Universal Render Pipeline/Lit"));
        }

        [TearDown]
        public void TearDown()
        {
            foreach (Object item in _objects)
            {
                if (item) Object.DestroyImmediate(item);
            }
            _objects.Clear();
            if (_scene.IsValid()) EditorSceneManager.ClosePreviewScene(_scene);
            if (_material) Object.DestroyImmediate(_material);
        }

        // clusterCulling: the mesh LOD population has cached cluster bounds, so the renderer-wide path culls it over a
        // list of visible clusters. A static pose gives the same lists as a cull of all slots. The population kernels
        // derive the bounds from the slot transforms (memory stage M4c) and the renderer-wide kernels read the CPU
        // bounds, so this test also checks the derived bounds.
        [TestCase(false)]
        [TestCase(true)]
        public void BatchedListsMatchPopulationLists(bool clusterCulling)
        {
            using InstanceRenderer renderer = CreateParityRenderer();
            Camera camera = CreateParityScene(out RenderTexture target);

            bool batchedCulling = InstanceRenderer.BatchedCulling;
            bool previousClusterCulling = InstanceRenderer.ClusterCulling;
            InstanceRenderer.ClusterCulling = clusterCulling;
            try
            {
                // The first render of a light draws every shadow level. Later renders skip cached levels, so both
                // paths are compared after it. Mesh LOD transitions that the first render starts run in real time,
                // so the comparison also waits until they end.
                Render(renderer, camera, target, false);
                System.Threading.Thread.Sleep((int)((LODGroup.crossFadeAnimationDuration + 0.25f) * 1000));
                Render(renderer, camera, target, false);
                List<uint[]>[] legacy = Render(renderer, camera, target, false);
                Assert.IsFalse(renderer.LastCullBatched);
                List<uint[]>[] batched = Render(renderer, camera, target, true);
                Assert.IsTrue(renderer.LastCullBatched, "The CPU-storage renderer must use the renderer-wide passes.");
                Assert.AreEqual(clusterCulling, renderer.LastCullClusterLists, "Cluster lists");
                AssertSameLists(renderer, legacy, batched);
                Assert.Greater(CountEntries(renderer, legacy), 0, "Some instances must be visible.");
            }
            finally
            {
                InstanceRenderer.BatchedCulling = batchedCulling;
                InstanceRenderer.ClusterCulling = previousClusterCulling;
                camera.targetTexture = null;
            }
        }

        // A view without culls releases its lists, and the next cull writes the same lists again.
        [Test]
        public void UnusedListsAreReleasedAndComeBack()
        {
            using InstanceRenderer renderer = CreateParityRenderer();
            Camera camera = CreateParityScene(out RenderTexture target);

            try
            {
                Render(renderer, camera, target, true);
                System.Threading.Thread.Sleep((int)((LODGroup.crossFadeAnimationDuration + 0.25f) * 1000));
                Render(renderer, camera, target, true);
                List<uint[]>[] before = Render(renderer, camera, target, true);
                Assert.Greater(CountEntries(renderer, before), 0, "Some instances must be visible.");
                long bytes = renderer.GpuBytes;

                renderer.ReleaseUnusedBatchLists(Time.renderedFrameCount);
                Assert.AreEqual(bytes, renderer.GpuBytes, "A view in use keeps its lists.");
                renderer.ReleaseUnusedBatchLists(Time.renderedFrameCount + InstanceRenderer.UnusedListFrames + 1);
                Assert.Less(renderer.GpuBytes, bytes);
                Assert.AreEqual(0, renderer.ReadVisibleListsForDiagnostics(0).Count);

                AssertSameLists(renderer, before, Render(renderer, camera, target, true));
            }
            finally
            {
                camera.targetTexture = null;
            }
        }

        // Four populations: multi-part, cross fade, animated cross fade and mesh LOD.
        private InstanceRenderer CreateParityRenderer()
        {
            var renderer = new InstanceRenderer(staticTransforms: true);
            // Cached static casters make the shadow renderer cull fewer splits after the first render, so both paths
            // must see the same split sets.
            renderer.StaticShadowCaster = false;
            renderer.AutomaticStaticShadowCasters = false;
            int multiPart = renderer.Register(InstancePrototype.FromPrefab(CreateMultiPart()));
            int crossFade = renderer.Register(InstancePrototype.FromPrefab(CreateLodSource(false)));
            int animated = renderer.Register(InstancePrototype.FromPrefab(CreateLodSource(true)));
            // Mesh LOD keeps the population kernels with renderer-wide lists. More than 4096 instances use the grouped
            // cull, and both culls update the mesh LOD history in the renderer-wide path.
            int meshLod = renderer.Register(InstancePrototype.FromPrefab(CreateMeshLodSource()));
            AddInstances(renderer, multiPart, 300, 1);
            AddInstances(renderer, crossFade, 400, 2);
            AddInstances(renderer, animated, 200, 3);
            AddInstances(renderer, meshLod, 5000, 4);
            renderer.Flush();
            return renderer;
        }

        // A shadowed directional light and a camera that renders into target.
        private Camera CreateParityScene(out RenderTexture target)
        {
            var lightObject = new GameObject("Parity light");
            _objects.Add(lightObject);
            SceneManager.MoveGameObjectToScene(lightObject, _scene);
            var light = lightObject.AddComponent<Light>();
            light.type = LightType.Directional;
            light.shadows = LightShadows.Hard;
            lightObject.transform.rotation = Quaternion.Euler(50, 30, 0);

            target = new RenderTexture(512, 288, 24);
            _objects.Add(target);
            var cameraObject = new GameObject("Parity camera");
            _objects.Add(cameraObject);
            SceneManager.MoveGameObjectToScene(cameraObject, _scene);
            var camera = cameraObject.AddComponent<Camera>();
            camera.enabled = false;
            camera.scene = _scene;
            camera.cullingMask = 1;
            camera.farClipPlane = 400;
            camera.targetTexture = target;
            camera.transform.SetPositionAndRotation(new Vector3(0, 4, -20), Quaternion.Euler(8, 10, 0));
            return camera;
        }

        // The renderer-wide select tests the Hi-Z populations against the camera Hi-Z, as the population select does.
        // A published depth pyramid occludes the left half of the view; a far pyramid occludes nothing.
        [Test]
        public void BatchedOcclusionMatchesPopulationOcclusion()
        {
            using var renderer = new InstanceRenderer(staticTransforms: true);
            renderer.StaticShadowCaster = false;
            renderer.AutomaticStaticShadowCasters = false;
            // Every population uses Hi-Z by its triangles.
            InstanceHierarchySettings settings = InstanceHierarchySettings.Default;
            settings.OcclusionTriangles = 1;
            renderer.ConfigureHierarchy(settings);
            int multiPart = renderer.Register(InstancePrototype.FromPrefab(CreateMultiPart()));
            int crossFade = renderer.Register(InstancePrototype.FromPrefab(CreateLodSource(false)));
            AddInstances(renderer, multiPart, 300, 1);
            AddInstances(renderer, crossFade, 400, 2);
            renderer.Flush();

            var target = new RenderTexture(512, 288, 24);
            _objects.Add(target);
            var cameraObject = new GameObject("Parity occlusion camera");
            _objects.Add(cameraObject);
            SceneManager.MoveGameObjectToScene(cameraObject, _scene);
            var camera = cameraObject.AddComponent<Camera>();
            camera.enabled = false;
            camera.scene = _scene;
            camera.cullingMask = 1;
            camera.farClipPlane = 400;
            camera.targetTexture = target;
            camera.transform.SetPositionAndRotation(new Vector3(0, 4, -20), Quaternion.Euler(8, 10, 0));

            Texture2D halfNear = CreatePyramid(true);
            Texture2D far = CreatePyramid(false);
            bool batchedCulling = InstanceRenderer.BatchedCulling;
            bool batchedOcclusion = InstanceRenderer.BatchedOcclusion;
            using var feature = InstanceOcclusion.Acquire();
            try
            {
                InstanceRenderer.BatchedOcclusion = true;
                Render(renderer, camera, target, true, () => Publish(camera, far));
                int open = CountEntries(renderer, Render(renderer, camera, target, true, () => Publish(camera, far)));
                List<uint[]>[] batched = Render(renderer, camera, target, true, () => Publish(camera, halfNear));
                Assert.IsTrue(renderer.LastCullBatched);
                List<uint[]>[] population = Render(renderer, camera, target, false, () => Publish(camera, halfNear));
                Assert.IsFalse(renderer.LastCullBatched);
                // The Hi-Z populations use the population kernels with the renderer-wide lists.
                InstanceRenderer.BatchedOcclusion = false;
                List<uint[]>[] fallback = Render(renderer, camera, target, true, () => Publish(camera, halfNear));

                int occluded = CountEntries(renderer, batched);
                Assert.Greater(occluded, 0, "Some instances must be visible.");
                Assert.Less(occluded, open, "The near half must occlude instances.");
                AssertSameLists(renderer, population, batched);
                AssertSameLists(renderer, fallback, batched);
            }
            finally
            {
                InstanceRenderer.BatchedCulling = batchedCulling;
                InstanceRenderer.BatchedOcclusion = batchedOcclusion;
                InstanceOcclusion.Invalidate(camera);
                camera.targetTexture = null;
                Object.DestroyImmediate(halfNear);
                Object.DestroyImmediate(far);
            }
        }

        // A 64 x 64 depth pyramid. halfNear: the left half of each level holds the nearest depth, so it occludes all
        // instances behind it; the rest holds the farthest depth.
        private static Texture2D CreatePyramid(bool halfNear)
        {
            var texture = new Texture2D(64, 64, TextureFormat.RFloat, true, true) { filterMode = FilterMode.Point };
            float near = SystemInfo.usesReversedZBuffer ? 1 : 0;
            float far = SystemInfo.usesReversedZBuffer ? 0 : 1;
            for (int level = 0; level < texture.mipmapCount; level++)
            {
                int size = Mathf.Max(1, 64 >> level);
                var depths = new Color[size * size];
                for (int index = 0; index < depths.Length; index++)
                {
                    depths[index] = new Color(halfNear && index % size < size / 2 ? near : far, 0, 0, 0);
                }
                texture.SetPixels(depths, level);
            }
            texture.Apply(false);
            return texture;
        }

        // Publishes the pyramid as the camera Hi-Z of this frame, with the adaptive state off.
        private static void Publish(Camera camera, Texture2D pyramid)
        {
            Matrix4x4 projection = GL.GetGPUProjectionMatrix(camera.projectionMatrix, true);
            InstanceOcclusion.Publish(camera, camera, pyramid, projection * camera.worldToCameraMatrix,
                camera.worldToCameraMatrix, camera.projectionMatrix, 64, 64, pyramid.mipmapCount, 0.0001f, 2, 5, 0.25f,
                false, 0.2f, 0.15f, 120, 8192);
        }

        // Both paths must cull the same views in the last render and write the same lists for them.
        private static void AssertSameLists(InstanceRenderer renderer, List<uint[]>[] expected, List<uint[]>[] actual)
        {
            Assert.IsNotNull(expected[0], "The last render must cull the camera view.");
            for (int view = 0; view < expected.Length; view++)
            {
                Assert.AreEqual(expected[view] != null, actual[view] != null, $"View {view} culled in the last render");
                if (expected[view] == null) continue;
                Assert.AreEqual(Describe(renderer, expected[view]), Describe(renderer, actual[view]),
                    $"Populations of view {view}");
                for (int list = 0; list < expected[view].Count; list++)
                {
                    CollectionAssert.AreEqual(expected[view][list], actual[view][list], $"View {view}, list {list}");
                }
            }
        }

        // The visible entries of the views that the last render culled, without the population headers (see Describe).
        private static int CountEntries(InstanceRenderer renderer, List<uint[]>[] views)
        {
            int entries = 0;
            foreach (List<uint[]> view in views)
            {
                if (view == null) continue;
                for (int index = 0; index < view.Count;)
                {
                    uint[] header = view[index++];
                    int buckets = (int)header[1] * renderer.GetBucketsPerSplitForDiagnostics((int)header[0]);
                    for (int bucket = 0; bucket < buckets && index < view.Count; bucket++)
                    {
                        entries += view[index++].Length;
                    }
                }
            }
            return entries;
        }

        // Renders twice, so the LOD histories of both paths settle, and reads the lists of the first views.
        // beforePass runs before each render. A view that the last render did not cull is null: the shadow renderer
        // culls some views only while it fills its cache, and their lists are from an earlier render.
        private static List<uint[]>[] Render(InstanceRenderer renderer, Camera camera, RenderTexture target,
            bool batched, System.Action beforePass = null)
        {
            InstanceRenderer.BatchedCulling = batched;
            long before = 0;
            for (int pass = 0; pass < 2; pass++)
            {
                beforePass?.Invoke();
                before = renderer.CullSequenceForDiagnostics;
                RenderPipeline.SubmitRenderRequest(camera,
                    new UniversalRenderPipeline.SingleCameraRequest { destination = target });
                AsyncGPUReadback.WaitAllRequests();
            }
            var views = new List<uint[]>[4];
            for (int view = 0; view < views.Length; view++)
            {
                views[view] = renderer.CursorCullSequenceForDiagnostics(view) > before ?
                    renderer.ReadVisibleListsForDiagnostics(view) : null;
            }
            return views;
        }

        // The population index, split count and visible entries of each population in one view.
        private static string Describe(InstanceRenderer renderer, List<uint[]> lists)
        {
            var text = new System.Text.StringBuilder();
            for (int index = 0; index < lists.Count;)
            {
                uint[] header = lists[index++];
                int buckets = (int)header[1] * renderer.GetBucketsPerSplitForDiagnostics((int)header[0]);
                int entries = 0;
                for (int bucket = 0; bucket < buckets && index < lists.Count; bucket++)
                {
                    entries += lists[index++].Length;
                }
                text.Append($"p{header[0]} s{header[1]} e{entries}; ");
            }
            return text.ToString();
        }

        // Instances in front of and behind the camera, near and far, some of them mirrored.
        private static void AddInstances(InstanceRenderer renderer, int prototype, int count, int seed)
        {
            var random = new System.Random(seed);
            for (int index = 0; index < count; index++)
            {
                var position = new Vector3((float)(random.NextDouble() * 200 - 100), 0,
                    (float)(random.NextDouble() * 300 - 60));
                float scale = 0.5f + (float)random.NextDouble() * 1.5f;
                var size = new Vector3(index % 7 == 0 ? -scale : scale, scale, scale);
                renderer.Add(prototype, Matrix4x4.TRS(position, Quaternion.Euler(0, index * 37, 0), size));
            }
        }

        private GameObject CreateMultiPart()
        {
            var root = new GameObject("Parity multi-part");
            _objects.Add(root);
            SceneManager.MoveGameObjectToScene(root, _scene);
            AddChild(root, PrimitiveType.Cube, new Vector3(0, 0.5f, 0), new Vector3(1, 2, 1));
            AddChild(root, PrimitiveType.Sphere, new Vector3(0.4f, 1.5f, -0.2f), Vector3.one * 0.7f);
            return root;
        }

        // A cube with two mesh LOD levels: all 12 triangles, then the first 6.
        private GameObject CreateMeshLodSource()
        {
            GameObject root = GameObject.CreatePrimitive(PrimitiveType.Cube);
            root.name = "Parity mesh LOD";
            _objects.Add(root);
            SceneManager.MoveGameObjectToScene(root, _scene);
            Object.DestroyImmediate(root.GetComponent<Collider>());
            Mesh mesh = Object.Instantiate(root.GetComponent<MeshFilter>().sharedMesh);
            _objects.Add(mesh);
            mesh.lodCount = 2;
            mesh.SetLod(0, 0, new MeshLodRange { indexStart = 0, indexCount = 36 });
            mesh.SetLod(0, 1, new MeshLodRange { indexStart = 0, indexCount = 18 });
            // Level 1 from a few tens of meters, so both levels and their transitions are visible.
            Mesh.LodSelectionCurve curve = mesh.lodSelectionCurve;
            curve.lodSlope = 1;
            curve.lodBias = 7;
            mesh.lodSelectionCurve = curve;
            root.GetComponent<MeshFilter>().sharedMesh = mesh;
            root.GetComponent<Renderer>().sharedMaterial = _material;
            return root;
        }

        private GameObject CreateLodSource(bool animated)
        {
            var root = new GameObject(animated ? "Parity animated LOD" : "Parity cross-fade LOD");
            _objects.Add(root);
            SceneManager.MoveGameObjectToScene(root, _scene);
            Renderer near = AddChild(root, PrimitiveType.Cube, new Vector3(0, 0.5f, 0), Vector3.one);
            Renderer far = AddChild(root, PrimitiveType.Sphere, new Vector3(0, 0.5f, 0), Vector3.one);
            var group = root.AddComponent<LODGroup>();
            group.fadeMode = LODFadeMode.CrossFade;
            group.animateCrossFading = animated;
            group.SetLODs(new[]
            {
                new LOD(0.08f, new[] { near }) { fadeTransitionWidth = 0.3f },
                new LOD(0.01f, new[] { far }) { fadeTransitionWidth = 0.3f }
            });
            return root;
        }

        private Renderer AddChild(GameObject root, PrimitiveType type, Vector3 position, Vector3 scale)
        {
            GameObject child = GameObject.CreatePrimitive(type);
            Object.DestroyImmediate(child.GetComponent<Collider>());
            Renderer renderer = child.GetComponent<Renderer>();
            renderer.sharedMaterial = _material;
            child.transform.SetParent(root.transform, false);
            child.transform.localPosition = position;
            child.transform.localScale = scale;
            return renderer;
        }
    }
}
