using System.Collections.Generic;
using NUnit.Framework;
using UnityEditor.SceneManagement;
using UnityEngine;
using UnityEngine.Rendering;
using UnityEngine.SceneManagement;
using Object = UnityEngine.Object;

namespace LoogaSoft.Instancing.Tests
{
    public sealed class HierarchyCullingTests
    {
        [SetUp] public void Setup() => InstanceWorldCells.Reset();
        [TearDown] public void Cleanup() => InstanceWorldCells.Reset();

        [Test]
        public void HierarchyAggregatesNegativeCellsAndSelectsCostAwarePaths()
        {
            var prototype = new InstancePrototypeId(Hash128.Compute("grass"));
            using (var update = InstanceWorldCells.BeginUpdate("source", InstanceWorldContentKind.Grass))
            {
                for (int i = 0; i < 9000; i++) update.Add(new Vector3(-1 - i % 32, 0, i % 16), prototype);
                update.Commit();
            }
            var hierarchy = InstanceWorldHierarchy.Build("source", InstanceHierarchySettings.Default);
            Assert.Greater(hierarchy.CellCount, 0);
            Assert.Greater(hierarchy.RegionCount, 0);
            var decision = hierarchy.Evaluate(System.Array.Empty<Vector4>(), 0, Vector3.zero, 1000, true,
                InstanceVisibilityMode.Direct);
            Assert.IsTrue(decision.Visible);
            Assert.AreEqual(9000, decision.CandidateInstances);
            Assert.AreEqual(InstanceVisibilityMode.CachedHierarchy, decision.VisibilityMode);
            Assert.IsTrue(decision.UseOcclusion);
        }

        [Test]
        public void ViewsMatchOneEvaluationForEachView()
        {
            var prototype = new InstancePrototypeId(Hash128.Compute("tree"));
            var random = new System.Random(7);
            using (var update = InstanceWorldCells.BeginUpdate("source", InstanceWorldContentKind.Tree))
            {
                for (int i = 0; i < 20000; i++)
                {
                    update.Add(new Vector3(random.Next(-3000, 3000), random.Next(0, 60), random.Next(-3000, 3000)),
                        prototype, 1 + i % 3);
                }
                update.Commit();
            }
            var hierarchy = InstanceWorldHierarchy.Build("source", InstanceHierarchySettings.Default);
            // Ten boxes of doubling size around one point, as the views of a shadow view cull; view 3 is tilted.
            const int viewCount = 10;
            var planes = new Vector4[viewCount * 6];
            var views = new Vector4[viewCount];
            var centre = new Vector3(37, 0, -91);
            for (int view = 0; view < viewCount; view++)
            {
                float half = 8 << view;
                Vector3 x = view == 3 ? new Vector3(0.8f, 0, 0.6f) : Vector3.right;
                Vector3 z = view == 3 ? new Vector3(-0.6f, 0, 0.8f) : Vector3.forward;
                planes[view * 6 + 0] = MakePlane(x, centre - x * half);
                planes[view * 6 + 1] = MakePlane(-x, centre + x * half);
                planes[view * 6 + 2] = MakePlane(z, centre - z * half);
                planes[view * 6 + 3] = MakePlane(-z, centre + z * half);
                planes[view * 6 + 4] = MakePlane(Vector3.up, new Vector3(0, -100, 0));
                planes[view * 6 + 5] = MakePlane(Vector3.down, new Vector3(0, 500, 0));
                views[view] = new Vector4(view * 6, 6, 0, 0);
            }
            foreach (float distance in new[] { float.PositiveInfinity, 700f })
            foreach (float padding in new[] { 0f, 3f })
            {
                InstanceHierarchyDecision expected = default;
                var viewPlanes = new Vector4[6];
                for (int view = 0; view < viewCount; view++)
                {
                    System.Array.Copy(planes, view * 6, viewPlanes, 0, 6);
                    InstanceHierarchyDecision decision = hierarchy.Evaluate(viewPlanes, 6, centre, distance, true,
                        InstanceVisibilityMode.Direct, padding);
                    if (view == 0 || decision.CandidateInstances > expected.CandidateInstances) expected = decision;
                }
                InstanceHierarchyDecision actual = hierarchy.EvaluateViews(planes, views, viewCount, centre, distance,
                    true, InstanceVisibilityMode.Direct, padding);
                Assert.Greater(expected.CandidateInstances, 0);
                Assert.AreEqual(expected.Visible, actual.Visible);
                Assert.AreEqual(expected.VisibilityMode, actual.VisibilityMode);
                Assert.AreEqual(expected.UseOcclusion, actual.UseOcclusion);
                Assert.AreEqual(expected.RegionsTested, actual.RegionsTested);
                Assert.AreEqual(expected.RegionsVisible, actual.RegionsVisible);
                Assert.AreEqual(expected.CellsTested, actual.CellsTested);
                Assert.AreEqual(expected.CellsVisible, actual.CellsVisible);
                Assert.AreEqual(expected.CandidateInstances, actual.CandidateInstances);
            }
        }

        private static Vector4 MakePlane(Vector3 normal, Vector3 point)
        {
            return new Vector4(normal.x, normal.y, normal.z, -Vector3.Dot(normal, point));
        }

        [Test]
        public void SmallWorkloadBypassesHierarchyAndDistantRegions()
        {
            var prototype = new InstancePrototypeId(Hash128.Compute("rock"));
            using (var update = InstanceWorldCells.BeginUpdate("source", InstanceWorldContentKind.SceneObject))
            {
                update.Add(new Vector3(10, 0, 10), prototype, 20);
                update.Commit();
            }
            var hierarchy = InstanceWorldHierarchy.Build("source", InstanceHierarchySettings.Default);
            var near = hierarchy.Evaluate(System.Array.Empty<Vector4>(), 0, Vector3.zero, 100, true,
                InstanceVisibilityMode.CachedHierarchy);
            Assert.AreEqual(InstanceVisibilityMode.Direct, near.VisibilityMode);
            Assert.IsFalse(near.UseOcclusion);
            var far = hierarchy.Evaluate(System.Array.Empty<Vector4>(), 0, new Vector3(1000, 0, 1000), 10,
                false, InstanceVisibilityMode.CachedHierarchy);
            Assert.IsFalse(far.Visible);
        }

        // A small population of an expensive mesh (trees) uses Hi-Z by its triangles; a small cheap one does not.
        [Test]
        public void SmallPopulationsUseOcclusionByTheirTriangles()
        {
            var hierarchy = InstanceWorldHierarchy.Build("source", InstanceHierarchySettings.Default);
            Assert.IsTrue(hierarchy.ShouldUseOcclusion(200, 10000), "200 trees of 10,000 triangles");
            Assert.IsFalse(hierarchy.ShouldUseOcclusion(200, 100), "200 plants of 100 triangles");
            Assert.IsTrue(hierarchy.ShouldUseOcclusion(9000, 100), "the instance rule still applies");
            Assert.IsTrue(hierarchy.ShouldUseOcclusion(8191, int.MaxValue), "no overflow");
            InstanceHierarchySettings off = InstanceHierarchySettings.Default;
            off.OcclusionTriangles = 0;
            Assert.IsFalse(InstanceWorldHierarchy.Build("source", off).ShouldUseOcclusion(200, 10000), "rule off");
        }

        // The adaptive camera sample counts an instance of an expensive mesh once for each 1,000 LOD0 triangles.
        [Test]
        public void OcclusionSamplesWeightExpensiveInstances()
        {
            Assert.AreEqual(1u, InstanceRenderer.OcclusionWeight(0));
            Assert.AreEqual(1u, InstanceRenderer.OcclusionWeight(999));
            Assert.AreEqual(11u, InstanceRenderer.OcclusionWeight(11687));
            Assert.AreEqual(66000u, InstanceRenderer.WeightedCount(6000, 11));
            Assert.AreEqual(uint.MaxValue, InstanceRenderer.WeightedCount(uint.MaxValue, 68));
        }

        [Test]
        public void SourceCopyPreservesPrototypeContributions()
        {
            var first = new InstancePrototypeId(Hash128.Compute("a"));
            var second = new InstancePrototypeId(Hash128.Compute("b"));
            using (var update = InstanceWorldCells.BeginUpdate("source", InstanceWorldContentKind.Tree))
            {
                update.Add(Vector3.zero, first, 3);
                update.Add(Vector3.zero, second, 4);
                update.Commit();
            }
            var records = new List<InstanceWorldSourceCellRecord>();
            Assert.AreEqual(2, InstanceWorldCells.CopySource("source", records));
            Assert.AreEqual(7, records[0].InstanceCount + records[1].InstanceCount);
        }

        [Test]
        public void OutOfRangeRendererRejectsViewAndNearRendererDraws()
        {
            if (!(GraphicsSettings.currentRenderPipeline is UnityEngine.Rendering.Universal.UniversalRenderPipelineAsset))
            {
                Assert.Ignore("The camera request uses URP.");
            }
            Scene scene = EditorSceneManager.NewPreviewScene();
            var material = new Material(Shader.Find("Universal Render Pipeline/Lit"));
            GameObject source = GameObject.CreatePrimitive(PrimitiveType.Cube);
            Object.DestroyImmediate(source.GetComponent<Collider>());
            source.GetComponent<Renderer>().sharedMaterial = material;
            SceneManager.MoveGameObjectToScene(source, scene);
            var target = new RenderTexture(128, 128, 24);
            var cameraObject = new GameObject("Out of range camera");
            SceneManager.MoveGameObjectToScene(cameraObject, scene);
            var camera = cameraObject.AddComponent<Camera>();
            // Both instances are inside the frustum. Only the near instance is inside the 100 m limit.
            var near = new InstanceRenderer(staticTransforms: true) { MaxDistance = 100 };
            var far = new InstanceRenderer(staticTransforms: true) { MaxDistance = 100 };
            try
            {
                near.Add(near.Register(InstancePrototype.FromPrefab(source)), Matrix4x4.Translate(new Vector3(0, 2, 10)));
                far.Add(far.Register(InstancePrototype.FromPrefab(source)), Matrix4x4.Translate(new Vector3(0, 2, 5000)));
                near.Flush();
                far.Flush();
                camera.enabled = false;
                camera.scene = scene;
                camera.cullingMask = 1;
                camera.farClipPlane = 10000;
                camera.targetTexture = target;
                camera.transform.SetPositionAndRotation(new Vector3(0, 2, 0), Quaternion.identity);
                RenderPipeline.SubmitRenderRequest(camera,
                    new UnityEngine.Rendering.Universal.UniversalRenderPipeline.SingleCameraRequest { destination = target });
                AsyncGPUReadback.WaitAllRequests();

                Assert.IsFalse(far.LastHierarchyDecision.Visible, "The far renderer must reject the view.");
                Assert.IsEmpty(far.ReadCameraDrawCounts(camera), "A rejected view must not record draws.");
                Assert.IsTrue(near.LastHierarchyDecision.Visible);
                uint drawn = 0;
                foreach (uint count in near.ReadCameraDrawCounts(camera))
                {
                    drawn += count;
                }
                Assert.Greater(drawn, 0u, "The near renderer must draw its instance.");
            }
            finally
            {
                near.Dispose();
                far.Dispose();
                camera.targetTexture = null;
                Object.DestroyImmediate(cameraObject);
                Object.DestroyImmediate(target);
                EditorSceneManager.ClosePreviewScene(scene);
                Object.DestroyImmediate(material);
            }
        }
    }
}
