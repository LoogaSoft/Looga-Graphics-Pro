using System;
using System.Collections;
using System.Collections.Generic;
using System.Reflection;
using LoogaSoft.Instancing;
using NUnit.Framework;
using UnityEngine;
using Object = UnityEngine.Object;

namespace LoogaSoft.VirtualGeometry.Tests
{
    // Virtual geometry prototypes of Looga Instancing: the prototype part from InstanceVirtualGeometry, the instance flow
    // into a sink, and the fallback to the meshes.
    public sealed class VgInstancingTests
    {
        // URP Lit passes and a VgResolve pass (Tests/Editor/LoogaVgTestInstance.shader).
        private const string InstanceShaderName = "Hidden/Looga/VG Test Instance";

        private readonly List<Object> _objects = new();
        private IInstanceVirtualGeometrySink _previousSink;
        private bool _previousEnabled;
        private Mesh _mesh;
        private Material _material;
        private VgMeshAsset _asset;
        private bool _previousRule;
        private bool _previousSkeletonWind;

        #region Setup
        [SetUp]
        public void SetUp()
        {
            // The editor's own sink (a virtual geometry feature) comes back after each test.
            _previousSink = InstanceVirtualGeometryHost.Sink;
            _previousEnabled = InstanceVirtualGeometryHost.Enabled;
            if (_previousSink != null)
            {
                InstanceVirtualGeometryHost.Detach(_previousSink);
            }
            InstanceVirtualGeometryHost.Enabled = true;
            _previousSkeletonWind = InstanceVirtualGeometryHost.AllowSkeletonWind;
            InstanceVirtualGeometryHost.AllowSkeletonWind = true;
            // The project rule may be off in the project (Kubera until its rollout). The tests turn it on in memory.
            _previousRule = VgMeshRule.instance.Enabled;
            VgMeshRule.instance.Enabled = true;
            _mesh = Track(MakeMesh(2, 1f));
            _material = Track(new Material(Shader.Find(InstanceShaderName)));
            _asset = Track(MakeAsset(_mesh));
        }

        [TearDown]
        public void TearDown()
        {
            InstanceVirtualGeometryHost.Enabled = _previousEnabled;
            InstanceVirtualGeometryHost.AllowSkeletonWind = _previousSkeletonWind;
            InstanceVirtualGeometryHost.AllowStillVegetation = true;
            VgMeshRule.instance.Enabled = _previousRule;
            VgMeshCache.ClearMemory();
            if (_previousSink != null)
            {
                InstanceVirtualGeometryHost.Attach(_previousSink);
            }
            else if (InstanceVirtualGeometryHost.Sink != null)
            {
                InstanceVirtualGeometryHost.Detach(InstanceVirtualGeometryHost.Sink);
            }
            foreach (Object item in _objects)
            {
                if (item) Object.DestroyImmediate(item);
            }
            _objects.Clear();
        }
        #endregion

        #region Tests
        [Test]
        public void ResolvePassNameIsTheSceneContract()
        {
            Assert.That(InstancePrototype.VirtualGeometryResolvePass, Is.EqualTo(VgScene.ResolvePassName));
            Assert.That(InstancePrototype.VirtualGeometryMaskedVisibilityPass,
                Is.EqualTo(VgScene.MaskedVisibilityPassName));
            Assert.That(InstancePrototype.VirtualGeometryMaskedShadowPass, Is.EqualTo(VgScene.MaskedShadowPassName));
        }

        [Test]
        public void ComponentMakesAVirtualGeometryPrototype()
        {
            GameObject root = MakePrefab(_mesh, _material, _asset);
            root.transform.GetChild(0).localPosition = new Vector3(0f, 0.5f, 0f);
            InstancePrototypeCompilation result = InstancePrototypeCompiler.Compile(root);
            Assert.That(result.Succeeded, Is.True, result.Summary);
            Assert.That(result.Prototype.UsesVirtualGeometry, Is.True);
            Assert.That(HasWarning(result), Is.False, result.Summary);
            Assert.That(result.Prototype.VirtualGeometry.Length, Is.EqualTo(1), "one LOD0 renderer");
            InstancePrototype.VirtualGeometryPart part = result.Prototype.VirtualGeometry[0];
            Assert.That(part.Mesh, Is.SameAs(_asset.Data));
            Assert.That(part.Materials, Is.EqualTo(new[] { _material }));
            Assert.That(part.Local.GetColumn(3), Is.EqualTo(new Vector4(0f, 0.5f, 0f, 1f)), "child offset");
            Assert.That(part.CastShadows, Is.True);

            Assert.That(result.Prototype.WithLodBias(2f).UsesVirtualGeometry, Is.True, "copies keep the part");
            Assert.That(result.Prototype.WithVirtualGeometry(null).UsesVirtualGeometry, Is.False);

            GameObject plain = MakePrefab(_mesh, _material, null);
            Object.DestroyImmediate(plain.GetComponent<InstanceVirtualGeometry>());
            InstancePrototypeCompilation plainResult = InstancePrototypeCompiler.Compile(plain);
            Assert.That(plainResult.Prototype.UsesVirtualGeometry, Is.False);
            Assert.That(InstancePrototypeRegistry.GetId(plainResult.Prototype),
                Is.Not.EqualTo(InstancePrototypeRegistry.GetId(result.Prototype)), "the part is in the identity");
            Assert.That(plainResult.Prototype.CanShareWith(result.Prototype), Is.False);
        }

        [Test]
        public void InvalidSettingsKeepTheMeshesWithAWarning()
        {
            // An asset of another mesh: the bounds do not match.
            VgMeshAsset other = Track(MakeAsset(Track(MakeMesh(2, 3f))));
            InstancePrototypeCompilation wrongMesh;
            using (var log = new VgExpectedLog(LogType.Warning, "not built from"))
            {
                wrongMesh = InstancePrototypeCompiler.Compile(MakePrefab(_mesh, _material, other));
                log.AssertLogged();
            }
            Assert.That(wrongMesh.Succeeded, Is.True, wrongMesh.Summary);
            Assert.That(wrongMesh.Prototype.UsesVirtualGeometry, Is.False);
            Assert.That(HasWarning(wrongMesh), Is.True);

            // A material with no VgResolve pass.
            Material lit = Track(new Material(Shader.Find("Universal Render Pipeline/Lit")));
            InstancePrototypeCompilation noResolve;
            using (var log = new VgExpectedLog(LogType.Warning, "has no VgResolve pass"))
            {
                noResolve = InstancePrototypeCompiler.Compile(MakePrefab(_mesh, lit, _asset));
                log.AssertLogged();
            }
            Assert.That(noResolve.Succeeded, Is.True, noResolve.Summary);
            Assert.That(noResolve.Prototype.UsesVirtualGeometry, Is.False);

            // No mesh on the component.
            InstancePrototypeCompilation empty;
            // A component without a mesh uses the automatic data: this small mesh is below the project rule.
            using (var log = new VgExpectedLog(LogType.Warning, "does not use virtual geometry"))
            {
                empty = InstancePrototypeCompiler.Compile(MakePrefab(_mesh, _material, null));
                log.AssertLogged();
            }
            Assert.That(empty.Prototype.UsesVirtualGeometry, Is.False);

            InstancePrototype prototype = InstancePrototype.FromPrefab(MakePrefab(_mesh, _material, _asset));
            Assert.Throws<NotSupportedException>(() => prototype.WithVirtualGeometry(other));
        }

        [Test]
        public void InstancesFollowTheSink()
        {
            RequireInstanceRenderer();
            InstancePrototype prototype = InstancePrototype.FromPrefab(MakePrefab(_mesh, _material, _asset));
            var sink = new FakeSink();
            using var renderer = new InstanceRenderer();
            int index = renderer.Register(prototype);
            Matrix4x4 first = Matrix4x4.TRS(new Vector3(1f, 2f, 3f), Quaternion.Euler(0f, 40f, 0f), Vector3.one);
            InstanceHandle a = renderer.Add(index, first);

            // A sink that attaches later gets the live instances.
            InstanceVirtualGeometryHost.Attach(sink);
            Assert.That(sink.Live.Count, Is.EqualTo(1));
            Assert.That(renderer.DrawsThroughVirtualGeometry(index), Is.True);
            InstanceHandle b = renderer.Add(index, Matrix4x4.Translate(new Vector3(10f, 0f, 0f)));
            InstanceHandle c = renderer.Add(index, Matrix4x4.Translate(new Vector3(20f, 0f, 0f)));
            Assert.That(sink.Live.Count, Is.EqualTo(3));
            Assert.That(renderer.VirtualGeometryInstanceCount, Is.EqualTo(3));
            Assert.That(sink.Matrices(), Has.Member(first));

            Matrix4x4 moved = Matrix4x4.Translate(new Vector3(5f, 5f, 5f));
            Assert.That(renderer.Update(b, moved), Is.True);
            Assert.That(sink.Matrices(), Has.Member(moved));

            renderer.SetVisible(c, false);
            Assert.That(sink.Live.Count, Is.EqualTo(2), "a hidden instance leaves the sink");
            renderer.SetVisible(c, true);
            Assert.That(sink.Live.Count, Is.EqualTo(3));

            renderer.Remove(a);
            Assert.That(sink.Live.Count, Is.EqualTo(2));
            Assert.That(sink.Matrices(), Has.No.Member(first));

            // The switch and the rendering state send the instances back to the meshes.
            InstanceVirtualGeometryHost.Enabled = false;
            Assert.That(sink.Live.Count, Is.Zero);
            Assert.That(renderer.DrawsThroughVirtualGeometry(index), Is.False);
            InstanceVirtualGeometryHost.Enabled = true;
            Assert.That(sink.Live.Count, Is.EqualTo(2));
            // The skinned virtual geometry lever moves only prototypes that deform: a still prototype stays on the sink.
            InstanceVirtualGeometryHost.AllowSkeletonWind = false;
            Assert.That(sink.Live.Count, Is.EqualTo(2), "a still prototype ignores the skeleton wind lever");
            InstanceVirtualGeometryHost.AllowSkeletonWind = true;
            Assert.That(sink.Live.Count, Is.EqualTo(2));
            // The still plant lever moves only still vegetation: this prototype has no vegetation material.
            InstanceVirtualGeometryHost.AllowStillVegetation = false;
            Assert.That(sink.Live.Count, Is.EqualTo(2), "a prototype without vegetation materials ignores the lever");
            InstanceVirtualGeometryHost.AllowStillVegetation = true;
            renderer.RenderingEnabled = false;
            Assert.That(sink.Live.Count, Is.Zero);
            renderer.RenderingEnabled = true;
            Assert.That(sink.Live.Count, Is.EqualTo(2));

            InstanceVirtualGeometryHost.Detach(sink);
            Assert.That(sink.Live.Count, Is.Zero, "detach");
            InstanceVirtualGeometryHost.Attach(sink);
            Assert.That(sink.Live.Count, Is.EqualTo(2));
            renderer.Dispose();
            Assert.That(sink.Live.Count, Is.Zero, "dispose");
        }

        // The distance of the prototype replaces the distance of the renderer, as in the mesh path.
        [Test]
        public void TheSinkGetsTheViewDistance()
        {
            RequireInstanceRenderer();
            var sink = new FakeSink();
            InstanceVirtualGeometryHost.Attach(sink);
            using var renderer = new InstanceRenderer { MaxDistance = 300f };
            int index = renderer.Register(InstancePrototype.FromPrefab(MakePrefab(_mesh, _material, _asset)));
            renderer.Add(index, Matrix4x4.identity);
            Assert.That(sink.ViewDistance, Is.EqualTo(300f), "the distance of the renderer");
            renderer.MaxDistance = 200f;
            Assert.That(sink.ViewDistance, Is.EqualTo(200f), "a new distance of the renderer");
            InstanceQualitySettings quality = InstanceQualitySettings.Default;
            quality.ViewDistance = 40f;
            renderer.SetQuality(index, quality);
            Assert.That(sink.ViewDistance, Is.EqualTo(40f), "the distance of the prototype");
            renderer.SetQuality(index, InstanceQualitySettings.Default);
            renderer.MaxDistance = float.PositiveInfinity;
            Assert.That(sink.ViewDistance, Is.Zero, "no limit");
            Assert.That(sink.Live.Count, Is.EqualTo(1), "the instance does not double");
        }

        // A new distance of the renderer does not add the instances again, except from or to no shadows.
        [Test]
        public void TheSinkGetsTheShadowDistance()
        {
            RequireInstanceRenderer();
            var sink = new FakeSink();
            InstanceVirtualGeometryHost.Attach(sink);
            using var renderer = new InstanceRenderer { MaxDistance = 300f, ShadowDistance = 100f };
            int index = renderer.Register(InstancePrototype.FromPrefab(MakePrefab(_mesh, _material, _asset)));
            renderer.Add(index, Matrix4x4.identity);
            Assert.That(sink.ShadowDistance, Is.EqualTo(100f), "the distance of the renderer");
            int added = sink.Added;
            renderer.ShadowDistance = 50f;
            Assert.That(sink.ShadowDistance, Is.EqualTo(50f), "a new distance of the renderer");
            Assert.That(sink.Added, Is.EqualTo(added), "no new instance");
            renderer.ShadowDistance = 0f;
            Assert.That(sink.CastShadows, Is.False, "no shadows");
            renderer.ShadowDistance = 50f;
            Assert.That(sink.CastShadows, Is.True);
            InstanceQualitySettings quality = InstanceQualitySettings.Default;
            quality.ShadowDistance = 40f;
            renderer.SetQuality(index, quality);
            Assert.That(sink.ShadowDistance, Is.EqualTo(40f), "the distance of the prototype");
            renderer.ShadowDistance = 60f;
            Assert.That(sink.ShadowDistance, Is.EqualTo(40f), "the prototype keeps its distance");
            Assert.That(sink.Live.Count, Is.EqualTo(1), "the instance does not double");
        }

        // The same for the ranges of a GPU-resident renderer. 0 in the view rules of a range is no limit, so a distance of 0
        // must take the caster flag.
        [Test]
        public void TheRangesGetTheShadowDistance()
        {
            RequireInstanceRenderer();
            var sink = new FakeSink();
            InstanceVirtualGeometryHost.Attach(sink);
            using var renderer = new InstanceRenderer(gpuResident: true) { MaxDistance = 300f, ShadowDistance = 100f };
            int index = renderer.Register(InstancePrototype.FromPrefab(MakePrefab(_mesh, _material, _asset)));
            WriteRange(renderer, index, RangeTransforms(5, 0f));
            int handle = new List<int>(sink.Ranges.Keys)[0];
            Assert.That(sink.Ranges[handle].View.ShadowDistance, Is.EqualTo(100f), "the distance of the renderer");
            renderer.ShadowDistance = 50f;
            Assert.That(sink.Ranges.ContainsKey(handle), Is.True, "no new range");
            Assert.That(sink.Ranges[handle].View.ShadowDistance, Is.EqualTo(50f), "a new distance of the renderer");
            renderer.ShadowDistance = 1000f;
            Assert.That(sink.Ranges[handle].View.ShadowDistance, Is.Zero, "no limit past the view distance");
            renderer.ShadowDistance = 0f;
            Assert.That(sink.Ranges.Count, Is.EqualTo(1));
            foreach (VgRange range in sink.Ranges.Values) Assert.That(range.CastShadows, Is.False, "no shadows");
            renderer.ShadowDistance = 1000f;
            Assert.That(sink.Ranges.Count, Is.EqualTo(1));
            foreach (VgRange range in sink.Ranges.Values) Assert.That(range.CastShadows, Is.True, "shadows again");
        }

        [Test]
        public void GpuResidentRangesFollowTheSink()
        {
            RequireInstanceRenderer();
            InstancePrototype prototype = InstancePrototype.FromPrefab(MakePrefab(_mesh, _material, _asset));
            var sink = new FakeSink();
            InstanceVirtualGeometryHost.Attach(sink);
            using var renderer = new InstanceRenderer(gpuResident: true);
            int index = renderer.Register(prototype);
            Matrix4x4[] first = RangeTransforms(5, 0f);
            Matrix4x4[] second = RangeTransforms(300, 40f);

            // The first range waits for the storage, which the write builds: the sink gets the range then.
            InstanceRange a = WriteRange(renderer, index, first);
            Assert.That(sink.Ranges.Count, Is.EqualTo(1), "one sink range for the instance range");
            Assert.That(sink.RangeWrites, Is.EqualTo(1), "the write reports the range");
            Assert.That(renderer.VirtualGeometryInstanceCount, Is.EqualTo(5));
            Assert.That(renderer.DrawsThroughVirtualGeometry(index), Is.True);
            int firstHandle = new List<int>(sink.Ranges.Keys)[0];
            CheckRangeStore(sink.Ranges[firstHandle], first, "first range");

            // A larger second range rebuilds the storage: the first range follows its new place.
            WriteRange(renderer, index, second);
            renderer.Flush();
            Assert.That(sink.Ranges.Count, Is.EqualTo(2));
            foreach (VgRange range in sink.Ranges.Values)
            {
                CheckRangeStore(range, range.Count == first.Length ? first : second, $"{range.Count} instances");
            }

            Assert.That(renderer.ReleaseRange(a), Is.True);
            Assert.That(sink.Ranges.Count, Is.EqualTo(1), "a released range leaves the sink");
            Assert.That(renderer.VirtualGeometryInstanceCount, Is.EqualTo(second.Length));

            InstanceVirtualGeometryHost.Enabled = false;
            Assert.That(sink.Ranges.Count, Is.Zero, "the switch sends the ranges back to the meshes");
            InstanceVirtualGeometryHost.Enabled = true;
            Assert.That(sink.Ranges.Count, Is.EqualTo(1));
            foreach (VgRange range in sink.Ranges.Values)
            {
                CheckRangeStore(range, second, "range after the switch");
            }
            renderer.Dispose();
            Assert.That(sink.Ranges.Count, Is.Zero, "dispose");
        }

        [Test]
        public void MeshesDrawUntilTheSinkDrawsThePopulation()
        {
            RequireInstanceRenderer();
            InstancePrototype prototype = InstancePrototype.FromPrefab(MakePrefab(_mesh, _material, _asset));
            var sink = new FakeSink { Resident = false };
            InstanceVirtualGeometryHost.Attach(sink);
            using var renderer = new InstanceRenderer();
            int index = renderer.Register(prototype);
            renderer.Add(index, Matrix4x4.identity);
            Assert.That(renderer.DrawsThroughVirtualGeometry(index), Is.True, "the sink holds the instance");
            Assert.That(Route(renderer, index).Reason, Does.Contain("not on the GPU"), "the meshes draw meanwhile");

            sink.Resident = true;
            Assert.That(Route(renderer, index).Reason, Is.Null, "the sink draws the population");
            // A new route starts again from the meshes.
            InstanceVirtualGeometryHost.Enabled = false;
            sink.Resident = false;
            InstanceVirtualGeometryHost.Enabled = true;
            Assert.That(Route(renderer, index).Reason, Does.Contain("not on the GPU"));
        }

        // The meshes need no storage while the sink draws the population. It comes back with the last transforms.
        [Test]
        public void MeshStorageIsReleasedWhileTheSinkDraws()
        {
            RequireInstanceRenderer();
            InstancePrototype prototype = InstancePrototype.FromPrefab(MakePrefab(_mesh, _material, _asset));
            var sink = new FakeSink { Resident = false };
            InstanceVirtualGeometryHost.Attach(sink);
            using var renderer = new InstanceRenderer();
            int index = renderer.Register(prototype);
            InstanceHandle first = renderer.Add(index, Matrix4x4.identity);
            renderer.Flush();
            long bytes = renderer.GpuBytes;
            int later = Time.renderedFrameCount + 1000;
            renderer.ReleaseUnusedMeshStorage(later);
            Assert.That(renderer.GpuBytes, Is.EqualTo(bytes), "the meshes draw until the sink draws");

            sink.Resident = true;
            renderer.ReleaseUnusedMeshStorage(Time.renderedFrameCount);
            Assert.That(renderer.GpuBytes, Is.EqualTo(bytes), "a view used the meshes a moment ago");
            renderer.ReleaseUnusedMeshStorage(later);
            Assert.That(renderer.GpuBytes, Is.Zero);

            Matrix4x4 moved = Matrix4x4.Translate(new Vector3(3f, 0f, 0f));
            renderer.Update(first, moved);
            renderer.Add(index, Matrix4x4.Translate(new Vector3(9f, 0f, 0f)));
            renderer.Flush();
            Assert.That(renderer.HasPendingUploads, Is.False);
            Assert.That(renderer.GpuBytes, Is.Zero, "changes go only to the sink");
            Assert.That(sink.Live.Count, Is.EqualTo(2));

            // Without the sink, the next camera draws the meshes.
            InstanceVirtualGeometryHost.Enabled = false;
            Render(null);
            Assert.That(renderer.GpuBytes, Is.AtLeast(bytes), "the storage, and the lists of the view");
            var words = new float[12];
            object population = ((IList)GetField(renderer, "_populations"))[index];
            ((GraphicsBuffer)GetField(population, "Buffer")).GetData(words, 0, 16, 12);
            Assert.That(words[9], Is.EqualTo(3f), "the storage has the last transform");
        }

        // A spot light needs the meshes for its shadows, also when the camera draws the sink.
        [Test]
        public void ShadowsOfOtherLightsBringTheMeshStorageBack()
        {
            RequireInstanceRenderer();
            InstancePrototype prototype = InstancePrototype.FromPrefab(MakePrefab(_mesh, _material, _asset));
            var sink = new FakeSink { Shadows = false };
            InstanceVirtualGeometryHost.Attach(sink);
            using var renderer = new InstanceRenderer();
            int index = renderer.Register(prototype);
            renderer.Add(index, Matrix4x4.identity);
            Light light = null;
            Render(camera =>
            {
                camera.Render();
                renderer.ReleaseUnusedMeshStorage(Time.renderedFrameCount + 1000);
                Assert.That(renderer.GpuBytes, Is.Zero);
                camera.Render();
                Assert.That(renderer.GpuBytes, Is.Zero, "the sink draws the camera");

                light = Track(new GameObject("Spot")).AddComponent<Light>();
                light.type = LightType.Spot;
                light.shadows = LightShadows.Hard;
                light.range = 50f;
                light.spotAngle = 60f;
                light.intensity = 100f;
                light.transform.position = new Vector3(0f, 0f, -10f);
                camera.Render();
                camera.Render();
                Assert.That(renderer.GpuBytes, Is.Positive);
            });
        }

        // Renders with a new camera that looks at the origin.
        private void Render(Action<Camera> action)
        {
            var target = Track(new RenderTexture(128, 128, 24));
            Camera camera = Track(new GameObject("Camera")).AddComponent<Camera>();
            camera.transform.position = new Vector3(0f, 0f, -10f);
            camera.targetTexture = target;
            camera.enabled = false;
            if (action == null) camera.Render();
            else action(camera);
            camera.targetTexture = null;
        }

        // The sink reports the shadow changes of the instances that it draws. The renderer reports only while cached shadows
        // can hold its meshes.
        [Test]
        public void TheRendererReportsOnlyTheShadowsOfItsMeshes()
        {
            RequireInstanceRenderer();
            InstancePrototype prototype = InstancePrototype.FromPrefab(MakePrefab(_mesh, _material, _asset));
            var sink = new FakeSink { Resident = false };
            using var renderer = new InstanceRenderer { StaticShadowCaster = true };
            // The sink of this renderer only: a sink change of the host moves the instances of every renderer in the scene.
            SetField(renderer, "_virtualGeometrySink", sink);
            int index = renderer.Register(prototype);
            renderer.Add(index, Matrix4x4.identity);
            ShadowReports(renderer);

            InstanceHandle moved = renderer.Add(index, Matrix4x4.Translate(new Vector3(10f, 0f, 0f)));
            Assert.That(ShadowReports(renderer), Is.EqualTo(1), "the meshes draw: the renderer reports them");

            // A cached shadow view drew the meshes before the sink draws the population.
            object population = ((IList)GetField(renderer, "_populations"))[index];
            SetField(population, "CachedMeshShadows", true);
            sink.Resident = true;
            Assert.That(Route(renderer, index).Reason, Is.Null);
            Assert.That(ShadowReports(renderer), Is.EqualTo(1), "the cached shadows drop the meshes one time");

            renderer.Update(moved, Matrix4x4.Translate(new Vector3(5f, 0f, 0f)));
            Assert.That(ShadowReports(renderer), Is.Zero, "the sink reports a move");
            renderer.Add(index, Matrix4x4.Translate(new Vector3(20f, 0f, 0f)));
            renderer.Remove(moved);
            Assert.That(ShadowReports(renderer), Is.Zero, "the sink reports new and removed instances");

            // A camera without virtual geometry keeps the meshes in its cached shadows.
            SetField(population, "CachedMeshShadows", true);
            renderer.Add(index, Matrix4x4.Translate(new Vector3(30f, 0f, 0f)));
            Assert.That(ShadowReports(renderer), Is.EqualTo(1), "the renderer reports while cached shadows hold its meshes");
        }

        // The shadow regions that the renderer publishes at its next cull.
        private static long ShadowReports(InstanceRenderer renderer)
        {
            renderer.Flush();
            long before = InstanceShadowSplits.StaticCasterRegionRevision;
            renderer.TrackStaticCasterChanges();
            return InstanceShadowSplits.StaticCasterRegionRevision - before;
        }

        private static object GetField(object owner, string name)
        {
            return owner.GetType().GetField(name, BindingFlags.Instance | BindingFlags.NonPublic).GetValue(owner);
        }

        private static void SetField(object owner, string name, object value)
        {
            owner.GetType().GetField(name, BindingFlags.Instance | BindingFlags.NonPublic).SetValue(owner, value);
        }

        private static InstanceVirtualGeometryRoute Route(InstanceRenderer renderer, int prototype)
        {
            var routes = new List<InstanceVirtualGeometryRoute>();
            renderer.GetVirtualGeometryRoutes(routes);
            return routes[prototype];
        }

        [Test]
        public void PrototypesWithoutVirtualGeometryStayOnTheRenderer()
        {
            RequireInstanceRenderer();
            GameObject plain = MakePrefab(_mesh, _material, null);
            Object.DestroyImmediate(plain.GetComponent<InstanceVirtualGeometry>());
            var sink = new FakeSink();
            InstanceVirtualGeometryHost.Attach(sink);
            using var renderer = new InstanceRenderer();
            int index = renderer.Register(InstancePrototype.FromPrefab(plain));
            renderer.Add(index, Matrix4x4.identity);
            Assert.That(sink.Live.Count, Is.Zero);
            Assert.That(renderer.DrawsThroughVirtualGeometry(index), Is.False);
        }

        [Test]
        public void RefusedInstancesFallBackToTheMeshes()
        {
            RequireInstanceRenderer();
            InstancePrototype prototype = InstancePrototype.FromPrefab(MakePrefab(_mesh, _material, _asset));
            var sink = new FakeSink { Refuse = true };
            InstanceVirtualGeometryHost.Attach(sink);
            using var renderer = new InstanceRenderer();
            int index = renderer.Register(prototype);
            using (var log = new VgExpectedLog(LogType.Error, "refused an instance"))
            {
                renderer.Add(index, Matrix4x4.identity);
                renderer.Add(index, Matrix4x4.Translate(Vector3.right));
                log.AssertLogged();
            }
            Assert.That(renderer.DrawsThroughVirtualGeometry(index), Is.False);
            Assert.That(sink.Live.Count, Is.Zero);
        }

        [Test]
        public void EffectorValuesReachTheSceneInstances()
        {
            RequireInstanceRenderer();
            // A still Looga Foliage material (zero wind amplitudes) that draws through virtual geometry.
            Material foliage = Track(new Material(Shader.Find("LoogaSoft/Foliage")));
            foliage.SetFloat("_AlphaClip", 0f);
            foliage.SetVector("_WindParams", new Vector4(0f, 1.5f, 5f, 0f));
            foliage.SetVector("_LeafWind", new Vector4(0f, 5f, 0f, 0f));
            foliage.SetVector("_BranchWind", new Vector4(0f, 2f, 3f, 0f));
            foliage.SetColor("_BaseColor", new Color(0.5f, 0.5f, 0.5f, 1f));
            InstancePrototype prototype = InstancePrototype.FromPrefab(MakePrefab(_mesh, foliage, _asset));
            using var scene = new VgScene { ChangeSink = null };
            var sink = new SceneSink(scene);
            InstanceVirtualGeometryHost.Attach(sink);
            // Other open instance renderers (an open scene) also attach to the sink. Count only the blocks of this test.
            int others = scene.InstancePropertyCount;
            using var renderer = new InstanceRenderer();
            int index = renderer.Register(prototype);
            renderer.Add(index, Matrix4x4.identity);
            InstanceHandle tinted = renderer.Add(index, Matrix4x4.Translate(new Vector3(10f, 0f, 0f)));
            Assert.That(renderer.DrawsThroughVirtualGeometry(index), Is.True, Route(renderer, index).Reason);
            Assert.That(scene.InstancePropertyCount, Is.EqualTo(others), "instances without effector values have no block");

            // Multiply resolves against the material value, Set replaces it. The other properties keep the material.
            renderer.SetEffectorValues(tinted, new[]
            {
                new InstanceEffectorValue(Shader.PropertyToID("_BaseColor"), InstanceEffectorOperation.Multiply,
                    new Vector4(2f, 1f, 1f, 1f)),
                new InstanceEffectorValue(Shader.PropertyToID("_HueShift"), InstanceEffectorOperation.Set,
                    new Vector4(0.5f, 1f, 0f, 0f))
            });
            // The first effector value of a prototype rebuilds its storage, so the instances can have new handles.
            Assert.That(scene.InstancePropertyCount, Is.EqualTo(others + 1));
            int valued = sink.Handles.FindLast(handle => scene.IsLive(handle) && scene.HasInstanceProperties(handle));
            ReadOnlySpan<Vector4> values = scene.GetInstanceProperties(valued);
            Assert.That(values.Length, Is.EqualTo(7), "one material slot, seven properties of VgInstanceProperties");
            bool linear = QualitySettings.activeColorSpace == ColorSpace.Linear;
            Color baseColor = linear ? new Color(1f, 0.5f, 0.5f, 1f).linear : new Color(1f, 0.5f, 0.5f, 1f);
            Assert.That(values[0].x, Is.EqualTo(baseColor.r).Within(1e-4f), "base color red, linear");
            Assert.That(values[0].y, Is.EqualTo(baseColor.g).Within(1e-4f), "base color green, linear");
            Assert.That(values[1].x, Is.EqualTo(1f).Within(1e-5f), "saturation keeps the material value");
            Assert.That(values[2], Is.EqualTo(new Vector4(0.5f, 1f, 0f, 0f)), "hue shift");
            Assert.That(values[4], Is.EqualTo(foliage.GetVector("_GlowParams")), "glow keeps the material value");

            // No effector value returns the instance to the material values.
            renderer.SetEffectorValues(tinted, ReadOnlySpan<InstanceEffectorValue>.Empty);
            Assert.That(scene.InstancePropertyCount, Is.EqualTo(others));
            renderer.SetEffectorValues(tinted, new[]
            {
                new InstanceEffectorValue(Shader.PropertyToID("_Saturation"), InstanceEffectorOperation.Set,
                    new Vector4(0.25f, 0f, 0f, 0f))
            });
            valued = sink.Handles.FindLast(handle => scene.IsLive(handle) && scene.HasInstanceProperties(handle));
            Assert.That(scene.GetInstanceProperties(valued)[1].x, Is.EqualTo(0.25f).Within(1e-5f));
            renderer.Dispose();
            Assert.That(scene.InstancePropertyCount, Is.EqualTo(others), "removed instances free their blocks");
        }

        [Test]
        public void SceneSinkTakesTheInstances()
        {
            RequireInstanceRenderer();
            InstancePrototype prototype = InstancePrototype.FromPrefab(MakePrefab(_mesh, _material, _asset));
            using var scene = new VgScene { ChangeSink = null };
            var sink = new SceneSink(scene);
            InstanceVirtualGeometryHost.Attach(sink);
            using var renderer = new InstanceRenderer(layer: 5);
            int index = renderer.Register(prototype);
            var random = new System.Random(3);
            var matrices = new List<Matrix4x4>();
            for (int instance = 0; instance < 100; instance++)
            {
                var matrix = Matrix4x4.TRS(new Vector3(random.Next(500), 0f, random.Next(500)),
                    Quaternion.Euler(0f, random.Next(360), 0f), Vector3.one * (0.5f + (float)random.NextDouble()));
                matrices.Add(matrix);
                renderer.Add(index, matrix);
            }
            Assert.That(scene.InstanceCount, Is.EqualTo(100));
            Assert.That(scene.MeshCount, Is.EqualTo(1), "one mesh for all instances");
            scene.Flush();
            Assert.That(scene.LastFlushUploads, Is.EqualTo(100));
            int handle = sink.Handles[0];
            ReadOnlySpan<uint> record = scene.GetRecord(handle);
            Assert.That(record[26] >> 16 & 31u, Is.EqualTo(5u), "renderer layer");
            Assert.That(record[26] & VgScene.CastShadowsFlag, Is.EqualTo(VgScene.CastShadowsFlag));
            Assert.That(BitConverter.Int32BitsToSingle((int)record[3]), Is.EqualTo(matrices[0].m03));
            renderer.Dispose();
            Assert.That(scene.InstanceCount, Is.Zero);
        }

        [Test]
        public void FeatureDrawsOnlyTheCameraThatItCulls()
        {
            // URP calls OnCameraPreCull (MarkCamera) only for the cameras of renderers that have the feature, so a camera
            // of another renderer must draw the Instancing meshes.
            var feature = Track(ScriptableObject.CreateInstance<LoogaVirtualGeometryFeature>());
            Camera withFeature = Track(new GameObject("VG feature camera")).AddComponent<Camera>();
            Camera withoutFeature = Track(new GameObject("VG other renderer camera")).AddComponent<Camera>();
            Camera overlay = Track(new GameObject("VG overlay camera")).AddComponent<Camera>();
            feature.Create();
            try
            {
                Assert.That(feature.DrawsCamera(withFeature), Is.False, "before a culling");
                feature.MarkCamera(withFeature, false);
                Assert.That(feature.DrawsCamera(withFeature), Is.True, "the culled camera");
                Assert.That(feature.DrawsCamera(withoutFeature), Is.False, "a camera of another renderer");
                var sink = new VgInstancingSink();
                Assert.That(sink.DrawsCamera(withFeature), Is.True, "sink: the culled camera");
                Assert.That(sink.DrawsCamera(withoutFeature), Is.False, "sink: a camera of another renderer");
                feature.MarkCamera(overlay, true);
                Assert.That(feature.DrawsCamera(overlay), Is.False, "an overlay camera");
                Assert.That(feature.DrawsCamera(withFeature), Is.False, "after the next culling");
            }
            finally
            {
                feature.Dispose();
            }
        }

        [Test]
        public void ShadowErrorLimitCutsOnlyCoarseLevels()
        {
            Assert.That(VgCameraRenderer.GetShadowErrorTexels(1f, 0f, 2.4f), Is.EqualTo(1f), "no limit");
            Assert.That(VgCameraRenderer.GetShadowErrorTexels(1f, 0.5f, 0.05f), Is.EqualTo(1f), "fine level");
            Assert.That(VgCameraRenderer.GetShadowErrorTexels(1f, 0.5f, 2f), Is.EqualTo(0.25f), "coarse level");
            Assert.That(VgCameraRenderer.GetShadowErrorTexels(1f, 0.01f, 2f), Is.EqualTo(0.05f), "lowest cut");

            // The cached levels hold the cut, so a new limit redraws them.
            using var scene = new VgScene { ChangeSink = null };
            var renderer = new VgCameraRenderer(scene);
            try
            {
                renderer.CastShadows = true;
                long revision = InstanceShadowSplits.StaticCasterRevision;
                renderer.ShadowErrorLimit = 0.5f;
                Assert.That(InstanceShadowSplits.StaticCasterRevision, Is.GreaterThan(revision), "redraw");
                revision = InstanceShadowSplits.StaticCasterRevision;
                renderer.ShadowErrorLimit = 0.5f;
                Assert.That(InstanceShadowSplits.StaticCasterRevision, Is.EqualTo(revision), "same limit");
                renderer.ShadowErrorLimit = -1f;
                Assert.That(renderer.ShadowErrorLimit, Is.Zero, "negative = no limit");
            }
            finally
            {
                renderer.Dispose();
            }
        }

        [Test]
        public void AutomaticDataMakesAVirtualGeometryPrototype()
        {
            Mesh large = Track(VgMeshCacheTests.MakeGrid(VgMeshCacheTests.Cells(), 2f, 11));
            InstancePrototypeCompilation result = InstancePrototypeCompiler.Compile(MakeAutomaticPrefab(large));
            Assert.That(result.Succeeded, Is.True, result.Summary);
            Assert.That(result.Prototype.UsesVirtualGeometry, Is.True, result.Summary);
            Assert.That(HasWarning(result), Is.False);
            InstancePrototype.VirtualGeometryPart part = result.Prototype.VirtualGeometry[0];
            Assert.That(part.Asset, Is.Null, "automatic data");
            Assert.That(VgMeshes.TryGet(large, out VgMeshData data), Is.True);
            Assert.That(part.Mesh, Is.SameAs(data), "the cached data");

            // Another prefab of the same mesh shares draws with the first one.
            InstancePrototype again = InstancePrototype.FromPrefab(MakeAutomaticPrefab(large));
            Assert.That(again.CanShareWith(result.Prototype), Is.True);
        }

        [Test]
        public void AutomaticFallbacksKeepTheMeshesWithAReason()
        {
            Mesh large = Track(VgMeshCacheTests.MakeGrid(VgMeshCacheTests.Cells(), 2f, 12));
            // Below the rule: an Info diagnostic and no console warning.
            InstancePrototypeCompilation small = InstancePrototypeCompiler.Compile(MakeAutomaticPrefab(_mesh));
            Assert.That(small.Prototype.UsesVirtualGeometry, Is.False);
            Assert.That(small.Prototype.VirtualGeometryIssue, Does.Contain("triangles"));
            Assert.That(HasWarning(small), Is.False, "an automatic fallback is no warning");

            Material lit = Track(new Material(Shader.Find("Universal Render Pipeline/Lit")));
            GameObject noResolve = MakeAutomaticPrefab(large);
            noResolve.GetComponentInChildren<MeshRenderer>().sharedMaterial = lit;
            Assert.That(InstancePrototype.FromPrefab(noResolve).VirtualGeometryIssue, Does.Contain("VgResolve"));

            Shader foliage = Shader.Find("LoogaSoft/Foliage/SeedMesh");
            if (foliage != null)
            {
                GameObject wind = MakeAutomaticPrefab(large);
                wind.GetComponentInChildren<MeshRenderer>().sharedMaterial = Track(new Material(foliage));
                Assert.That(InstancePrototype.FromPrefab(wind).VirtualGeometryIssue, Does.Contain("moves the vertices"));

                // The same shader with all wind values zero is a still plant (stage F step 7a): it keeps no meshes for
                // motion.
                Material rigid = Track(new Material(foliage));
                rigid.SetVector("_WindParams", new Vector4(0f, 1.5f, 1f, 0f));
                rigid.SetVector("_BranchWind", new Vector4(0f, 2f, 1.5f, 0f));
                rigid.SetVector("_LeafWind", new Vector4(0f, 5f, 0f, 0f));
                GameObject still = MakeAutomaticPrefab(large);
                still.GetComponentInChildren<MeshRenderer>().sharedMaterial = rigid;
                InstancePrototype stillPrototype = InstancePrototype.FromPrefab(still);
                Assert.That(stillPrototype.Deforms, Is.False);
                Assert.That(stillPrototype.IsStillVegetation, Is.True, "the still plant lever moves it");
                Assert.That(stillPrototype.VirtualGeometryIssue ?? "", Does.Not.Contain("moves the vertices"));

                // A plant with its own vertex wind on a skeleton tree does not keep the meshes: the prototype draws as
                // one skinned tree (the reason, if any, is another one).
                Material skeleton = Track(new Material(foliage));
                skeleton.EnableKeyword(VgMaterials.WindSkeletonKeyword);
                skeleton.SetTexture("_WindSkeleton", Track(new Texture2D(8, 3, TextureFormat.RGBAFloat, false, true)));
                skeleton.SetVector("_WindSkeletonGrid", new Vector4(8f, 1f, 7f, 2f));
                GameObject tree = MakeAutomaticPrefab(large);
                tree.GetComponentInChildren<MeshRenderer>().sharedMaterial = skeleton;
                var plant = new GameObject("Plant");
                plant.transform.SetParent(tree.transform, false);
                plant.AddComponent<MeshFilter>().sharedMesh = large;
                plant.AddComponent<MeshRenderer>().sharedMaterial = Track(new Material(foliage));
                InstancePrototype treePrototype = InstancePrototype.FromPrefab(tree);
                Assert.That(treePrototype.VirtualGeometryIssue ?? "", Does.Not.Contain("moves the vertices"));
                Assert.That(treePrototype.IsStillVegetation, Is.False, "a skeleton tree is not still");
            }

            GameObject off = MakePrefab(large, _material, null);
            off.GetComponent<InstanceVirtualGeometry>().Mode = InstanceVirtualGeometryMode.Off;
            InstancePrototype offPrototype = InstancePrototype.FromPrefab(off);
            Assert.That(offPrototype.UsesVirtualGeometry, Is.False);
            Assert.That(offPrototype.VirtualGeometryIssue, Does.Contain("turns virtual geometry off"));

            VgMeshRule.instance.Enabled = false;
            InstancePrototype ruleOff = InstancePrototype.FromPrefab(MakeAutomaticPrefab(large));
            Assert.That(ruleOff.UsesVirtualGeometry, Is.False);
            Assert.That(ruleOff.VirtualGeometryIssue, Does.Contain("rule"));
        }

        [Test]
        public void SeveralLod0RenderersDrawOnePartEach()
        {
            RequireInstanceRenderer();
            GameObject root = Track(new GameObject("VG pieces"));
            for (int piece = 0; piece < 3; piece++)
            {
                var child = new GameObject("Piece " + piece);
                child.transform.SetParent(root.transform, false);
                child.transform.localPosition = new Vector3(piece * 3f, 0f, 0f);
                child.AddComponent<MeshFilter>().sharedMesh =
                    Track(VgMeshCacheTests.MakeGrid(VgMeshCacheTests.Cells(), 1f + piece, 20 + piece));
                child.AddComponent<MeshRenderer>().sharedMaterial = _material;
            }
            InstancePrototype prototype = InstancePrototype.FromPrefab(root);
            Assert.That(prototype.UsesVirtualGeometry, Is.True, prototype.VirtualGeometryIssue);
            Assert.That(prototype.VirtualGeometry.Length, Is.EqualTo(3));
            Assert.That(prototype.VirtualGeometry[2].Local.GetColumn(3), Is.EqualTo(new Vector4(6f, 0f, 0f, 1f)));

            var sink = new FakeSink();
            InstanceVirtualGeometryHost.Attach(sink);
            using var renderer = new InstanceRenderer();
            int index = renderer.Register(prototype);
            InstanceHandle a = renderer.Add(index, Matrix4x4.identity);
            renderer.Add(index, Matrix4x4.Translate(new Vector3(50f, 0f, 0f)));
            Assert.That(sink.Live.Count, Is.EqualTo(6), "three parts for each instance");
            Assert.That(renderer.VirtualGeometryInstanceCount, Is.EqualTo(2));

            Matrix4x4 moved = Matrix4x4.Translate(new Vector3(0f, 10f, 0f));
            renderer.Update(a, moved);
            Assert.That(sink.Matrices(), Has.Member(moved * prototype.VirtualGeometry[2].Local));
            renderer.Remove(a);
            Assert.That(sink.Live.Count, Is.EqualTo(3));

            var routes = new List<InstanceVirtualGeometryRoute>();
            renderer.GetVirtualGeometryRoutes(routes);
            Assert.That(routes.Count, Is.EqualTo(1));
            Assert.That(routes[0].VirtualGeometry, Is.True);
            Assert.That(routes[0].Parts, Is.EqualTo(3));
            Assert.That(routes[0].Instances, Is.EqualTo(1));
            Assert.That(routes[0].Reason, Is.Null);

            InstanceVirtualGeometryHost.Enabled = false;
            routes.Clear();
            renderer.GetVirtualGeometryRoutes(routes);
            Assert.That(routes[0].VirtualGeometry, Is.False);
            Assert.That(routes[0].Reason, Does.Contain("off for this session"));
            Assert.That(sink.Live.Count, Is.Zero);
        }
        #endregion

        #region Helpers
        // The Looga Instancing renderer runs on Direct3D 12 only.
        private static void RequireInstanceRenderer()
        {
            if (SystemInfo.graphicsDeviceType != UnityEngine.Rendering.GraphicsDeviceType.Direct3D12)
            {
                Assert.Ignore("The Looga Instancing renderer runs on Direct3D 12 only.");
            }
        }

        private T Track<T>(T item) where T : Object
        {
            _objects.Add(item);
            return item;
        }

        private GameObject MakePrefab(Mesh mesh, Material material, VgMeshAsset asset)
        {
            GameObject root = Track(new GameObject("VG prototype"));
            var child = new GameObject("Mesh");
            child.transform.SetParent(root.transform, false);
            child.AddComponent<MeshFilter>().sharedMesh = mesh;
            child.AddComponent<MeshRenderer>().sharedMaterial = material;
            root.AddComponent<InstanceVirtualGeometry>().Mesh = asset;
            return root;
        }

        private GameObject MakeAutomaticPrefab(Mesh mesh)
        {
            GameObject root = MakePrefab(mesh, _material, null);
            Object.DestroyImmediate(root.GetComponent<InstanceVirtualGeometry>());
            return root;
        }

        private static bool HasWarning(InstancePrototypeCompilation result)
        {
            foreach (InstancePrototypeDiagnostic diagnostic in result.Diagnostics)
            {
                if (diagnostic.Code == "VirtualGeometry" &&
                    diagnostic.Severity == InstancePrototypeDiagnosticSeverity.Warning) return true;
            }
            return false;
        }

        private static Mesh MakeMesh(int subdivisions, float scale)
        {
            ClusterDagTests.MakeNoisyRock(subdivisions, out Vector3[] positions, out Vector3[] normals, out int[] indices);
            for (int index = 0; index < positions.Length; index++)
            {
                positions[index] *= scale;
            }
            var mesh = new Mesh { name = "VG instancing rock " + scale };
            mesh.SetVertices(positions);
            mesh.SetNormals(normals);
            mesh.SetTriangles(indices, 0);
            mesh.RecalculateBounds();
            return mesh;
        }

        private static VgMeshAsset MakeAsset(Mesh mesh)
        {
            var asset = ScriptableObject.CreateInstance<VgMeshAsset>();
            asset.SetData(VgMeshBuilder.Build(VgMeshSource.FromMesh(mesh), VgMeshSettings.Default));
            return asset;
        }

        private static Matrix4x4[] RangeTransforms(int count, float x)
        {
            var transforms = new Matrix4x4[count];
            for (int index = 0; index < count; index++)
            {
                transforms[index] = Matrix4x4.TRS(new Vector3(x + index, 0f, index * 0.5f),
                    Quaternion.Euler(0f, index * 37f, 0f), Vector3.one * (1f + index % 3 * 0.25f));
            }
            return transforms;
        }

        private static InstanceRange WriteRange(InstanceRenderer renderer, int prototype, Matrix4x4[] transforms)
        {
            var rows = new Vector4[transforms.Length * 3];
            var pivots = new Bounds(transforms[0].GetColumn(3), Vector3.zero);
            for (int index = 0; index < transforms.Length; index++)
            {
                for (int row = 0; row < 3; row++)
                {
                    rows[index * 3 + row] = transforms[index].GetRow(row);
                }
                pivots.Encapsulate(transforms[index].GetColumn(3));
            }
            using var source = new GraphicsBuffer(GraphicsBuffer.Target.Structured, transforms.Length,
                InstanceRenderer.RangeTransformStride);
            source.SetData(rows);
            InstanceRange range = renderer.AllocateRange(prototype, transforms.Length, pivots, 2f);
            renderer.WriteRanges(source, new[] { new InstanceRangeWrite(range, 0) });
            return range;
        }

        // The store place of a sink range holds the transforms of the range (the part has no local offset): the first and
        // the last object-to-world and world-to-object matrices, and live slot states.
        private static void CheckRangeStore(VgRange range, Matrix4x4[] transforms, string name)
        {
            Assert.That(range.Count, Is.EqualTo(transforms.Length), $"{name}: count");
            foreach (int index in new[] { 0, transforms.Length - 1 })
            {
                CheckMatrix(range.Store.ObjectToWorldAddress / 4 + index * 12, transforms[index], $"{name} {index}");
                CheckMatrix(range.Store.WorldToObjectAddress / 4 + index * 12, transforms[index].inverse,
                    $"{name} {index} inverse");
                var state = new Vector2Int[1];
                InstanceStore.SlotStates.GetData(state, 0, range.Store.FirstSlotState + index, 1);
                Assert.That(state[0].x & 1, Is.EqualTo(1), $"{name} {index}: live slot state");
            }
        }

        // The store keeps the four columns of three rows of each matrix (LoogaInstanceWrite.compute StoreMatrix).
        private static void CheckMatrix(int word, Matrix4x4 expected, string name)
        {
            var values = new float[12];
            InstanceStore.Data.GetData(values, 0, word, 12);
            for (int column = 0; column < 4; column++)
            {
                for (int row = 0; row < 3; row++)
                {
                    Assert.That(values[column * 3 + row], Is.EqualTo(expected[row, column]).Within(1e-4f),
                        $"{name} [{row}, {column}]");
                }
            }
        }

        // Records the instances. Refuse throws as VgScene does for a material without a VgResolve pass.
        private sealed class FakeSink : IInstanceVirtualGeometrySink
        {
            public readonly Dictionary<int, Matrix4x4> Live = new();
            // The view distance of the last added instance.
            public float ViewDistance;
            // The same for its shadow distance, or the last SetShadowDistance call.
            public float ShadowDistance;
            public bool CastShadows;
            public int Added;
            public bool Refuse;
            // False while the data of the instances is not on the GPU (VgScene.IsMeshResident).
            public bool Resident = true;
            private int _next;

            public bool DrawsCamera(Camera camera) => true;

            // False: the lights take the meshes.
            public bool Shadows = true;

            public bool DrawsShadows(EntityId lightInstanceId) => Shadows;

            public int Add(in VgInstance instance)
            {
                if (Refuse) throw new ArgumentException("Refused for the test.");

                Assert.That(instance.Mesh, Is.Not.Null);
                Live.Add(_next, instance.LocalToWorld);
                ViewDistance = instance.ViewDistance;
                ShadowDistance = instance.ShadowDistance;
                CastShadows = instance.CastShadows;
                Added++;
                return _next++;
            }

            public void SetShadowDistance(int handle, float distance)
            {
                ShadowDistance = distance;
            }

            public void SetTransform(int handle, Matrix4x4 localToWorld)
            {
                Assert.That(Live.ContainsKey(handle), Is.True);
                Live[handle] = localToWorld;
            }

            public void SetCustomData(int handle, Vector4 customData)
            {
                Assert.That(Live.ContainsKey(handle), Is.True);
            }

            public void Remove(int handle)
            {
                Assert.That(Live.Remove(handle), Is.True, "remove of a live handle");
            }

            public bool Draws(int handle)
            {
                Assert.That(Live.ContainsKey(handle), Is.True);
                return Resident;
            }

            public List<Matrix4x4> Matrices() => new(Live.Values);

            // The ranges of GPU-resident renderers, and the count of GPU writes into them.
            public readonly Dictionary<int, VgRange> Ranges = new();
            public int RangeWrites;

            public int AddRange(in VgRange range)
            {
                if (Refuse) throw new ArgumentException("Refused for the test.");

                Assert.That(range.Mesh, Is.Not.Null);
                Ranges.Add(_next, range);
                return _next++;
            }

            public void SetRangeShadowDistance(int handle, float distance)
            {
                Assert.That(Ranges.TryGetValue(handle, out VgRange range), Is.True, "a live range gets a distance");
                range.View.ShadowDistance = distance;
                Ranges[handle] = range;
            }

            public void SetRangeStore(int handle, in VgRangeStore store)
            {
                Assert.That(Ranges.TryGetValue(handle, out VgRange range), Is.True, "a live range moves");
                range.Store = store;
                Ranges[handle] = range;
            }

            public void MarkRangeChanged(int handle)
            {
                Assert.That(Ranges.ContainsKey(handle), Is.True, "a live range changes");
                RangeWrites++;
            }

            public void RemoveRange(int handle)
            {
                Assert.That(Ranges.Remove(handle), Is.True, "remove of a live range");
            }

            public bool DrawsRange(int handle)
            {
                Assert.That(Ranges.ContainsKey(handle), Is.True);
                return Resident;
            }
        }

        // Puts the instances into a test scene.
        private sealed class SceneSink : IInstanceVirtualGeometrySink
        {
            public readonly List<int> Handles = new();
            private readonly VgScene _scene;

            public SceneSink(VgScene scene)
            {
                _scene = scene;
            }

            public bool DrawsCamera(Camera camera) => false;

            public bool DrawsShadows(EntityId lightInstanceId) => false;

            public int Add(in VgInstance instance)
            {
                int handle = _scene.Add(instance);
                Handles.Add(handle);
                return handle;
            }

            public void SetTransform(int handle, Matrix4x4 localToWorld) => _scene.SetTransform(handle, localToWorld);

            public void SetCustomData(int handle, Vector4 customData) => _scene.SetCustomData(handle, customData);

            public void SetInstanceProperties(int handle, ReadOnlySpan<Vector4> values, int valuesPerSlot) =>
                _scene.SetInstanceProperties(handle, values, valuesPerSlot);

            public void Remove(int handle) => _scene.Remove(handle);

            public bool Draws(int handle) => _scene.IsMeshResident(handle);

            public int AddRange(in VgRange range) => _scene.AddRange(range);

            public void SetRangeStore(int handle, in VgRangeStore store) => _scene.SetRangeStore(handle, store);

            public void MarkRangeChanged(int handle) => _scene.MarkRangeChanged(handle);

            public void RemoveRange(int handle) => _scene.RemoveRange(handle);

            public bool DrawsRange(int handle) => _scene.IsRangeMeshResident(handle);
        }
        #endregion
    }
}
