using System;
using System.Collections.Generic;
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
            _mesh = Track(MakeMesh(2, 1f));
            _material = Track(new Material(Shader.Find(InstanceShaderName)));
            _asset = Track(MakeAsset(_mesh));
        }

        [TearDown]
        public void TearDown()
        {
            InstanceVirtualGeometryHost.Enabled = _previousEnabled;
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
            InstancePrototype.VirtualGeometryPart part = result.Prototype.VirtualGeometry;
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
            using (var log = new VgExpectedLog(LogType.Warning, "has no mesh"))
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
            Assert.That(record[26] >> 8 & 31u, Is.EqualTo(5u), "renderer layer");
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

        private static bool HasWarning(InstancePrototypeCompilation result)
        {
            foreach (InstancePrototypeDiagnostic diagnostic in result.Diagnostics)
            {
                if (diagnostic.Code == "VirtualGeometry") return true;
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

        // Records the instances. Refuse throws as VgScene does for a material without a VgResolve pass.
        private sealed class FakeSink : IInstanceVirtualGeometrySink
        {
            public readonly Dictionary<int, Matrix4x4> Live = new();
            public bool Refuse;
            private int _next;

            public bool DrawsCamera(Camera camera) => true;

            public bool DrawsShadows(int lightInstanceId) => true;

            public int Add(in VgInstance instance)
            {
                if (Refuse) throw new ArgumentException("Refused for the test.");

                Assert.That(instance.Mesh, Is.Not.Null);
                Live.Add(_next, instance.LocalToWorld);
                return _next++;
            }

            public void SetTransform(int handle, Matrix4x4 localToWorld)
            {
                Assert.That(Live.ContainsKey(handle), Is.True);
                Live[handle] = localToWorld;
            }

            public void Remove(int handle)
            {
                Assert.That(Live.Remove(handle), Is.True, "remove of a live handle");
            }

            public List<Matrix4x4> Matrices() => new(Live.Values);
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

            public bool DrawsShadows(int lightInstanceId) => false;

            public int Add(in VgInstance instance)
            {
                int handle = _scene.Add(instance);
                Handles.Add(handle);
                return handle;
            }

            public void SetTransform(int handle, Matrix4x4 localToWorld) => _scene.SetTransform(handle, localToWorld);

            public void Remove(int handle) => _scene.Remove(handle);
        }
        #endregion
    }
}
