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
        // list of visible clusters. A static pose gives the same lists as a cull of all slots.
        [TestCase(false)]
        [TestCase(true)]
        public void BatchedListsMatchPopulationLists(bool clusterCulling)
        {
            using var renderer = new InstanceRenderer(staticTransforms: true);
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

            var lightObject = new GameObject("Parity light");
            _objects.Add(lightObject);
            SceneManager.MoveGameObjectToScene(lightObject, _scene);
            var light = lightObject.AddComponent<Light>();
            light.type = LightType.Directional;
            light.shadows = LightShadows.Hard;
            lightObject.transform.rotation = Quaternion.Euler(50, 30, 0);

            var target = new RenderTexture(512, 288, 24);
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
                int entries = 0;
                for (int view = 0; view < legacy.Length; view++)
                {
                    Assert.AreEqual(Describe(renderer, legacy[view]), Describe(renderer, batched[view]),
                        $"Populations of view {view}");
                    for (int list = 0; list < legacy[view].Count; list++)
                    {
                        CollectionAssert.AreEqual(legacy[view][list], batched[view][list], $"View {view}, list {list}");
                        entries += legacy[view][list].Length;
                    }
                }
                Assert.Greater(entries, 0, "Some instances must be visible.");
            }
            finally
            {
                InstanceRenderer.BatchedCulling = batchedCulling;
                InstanceRenderer.ClusterCulling = previousClusterCulling;
                camera.targetTexture = null;
            }
        }

        // Renders twice, so the LOD histories of both paths settle, and reads the lists of the first views.
        private static List<uint[]>[] Render(InstanceRenderer renderer, Camera camera, RenderTexture target,
            bool batched)
        {
            InstanceRenderer.BatchedCulling = batched;
            for (int pass = 0; pass < 2; pass++)
            {
                RenderPipeline.SubmitRenderRequest(camera,
                    new UniversalRenderPipeline.SingleCameraRequest { destination = target });
                AsyncGPUReadback.WaitAllRequests();
            }
            var views = new List<uint[]>[4];
            for (int view = 0; view < views.Length; view++)
            {
                views[view] = renderer.ReadVisibleListsForDiagnostics(view);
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
