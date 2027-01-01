using System;
using System.IO;
using NUnit.Framework;
using UnityEditor;
using UnityEditor.SceneManagement;
using UnityEngine;
using UnityEngine.Rendering;
using UnityEngine.SceneManagement;
using Object = UnityEngine.Object;

namespace LoogaSoft.Instancing.Tests
{
    public sealed class InstanceSetTests
    {
        private Scene _scene;
        private GameObject _cube;
        private GameObject _sphere;
        private Material _material;
        private GameObject _ownerA;
        private GameObject _ownerB;
        private InstanceSet _set;

        [SetUp]
        public void SetUp()
        {
            if (SystemInfo.graphicsDeviceType != GraphicsDeviceType.Direct3D12 || !SystemInfo.supportsComputeShaders)
            {
                Assert.Ignore("InstanceRenderer requires Direct3D 12 compute support.");
            }
            _scene = EditorSceneManager.NewPreviewScene();
            _material = new Material(Shader.Find("Universal Render Pipeline/Lit"));
            _cube = MakePrototype(PrimitiveType.Cube);
            _sphere = MakePrototype(PrimitiveType.Sphere);
            _ownerA = Make("Owner A");
            _ownerB = Make("Owner B");
            _set = Make("Set").AddComponent<InstanceSet>();
        }

        [TearDown]
        public void TearDown()
        {
            if (_scene.IsValid())
            {
                EditorSceneManager.ClosePreviewScene(_scene);
            }
            Object.DestroyImmediate(_material);
        }

        [Test]
        public void EntriesShareOnePrototypeRegistrationAndOneRenderer()
        {
            _set.SetEntry(_ownerA, _cube, Row(3, 0));
            _set.SetEntry(_ownerB, _cube, Row(2, 20));
            _set.SetEntry(_ownerA, _sphere, Row(1, 40));

            Assert.AreEqual(3, _set.EntryCount);
            Assert.AreEqual(6, _set.PlacementCount);
            Assert.IsNotNull(_set.Renderer, _set.Diagnostic);
            Assert.AreEqual(6, _set.Renderer.InstanceCount);
            Assert.AreEqual(2, _set.Renderer.RegisteredPrototypeCount);
            Assert.AreEqual(3, _set.GetPlacementCount(_ownerA, _cube));
            Assert.AreEqual(2, _set.GetPlacementCount(_ownerB, _cube));
        }

        [Test]
        public void ReplacingOneEntryKeepsTheOtherEntries()
        {
            _set.SetEntry(_ownerA, _cube, Row(3, 0));
            _set.SetEntry(_ownerB, _cube, Row(2, 20));
            InstanceRenderer renderer = _set.Renderer;

            _set.SetEntry(_ownerA, _cube, Row(5, 0));
            Assert.AreSame(renderer, _set.Renderer, "An entry update must not rebuild the renderer.");
            Assert.AreEqual(7, _set.Renderer.InstanceCount);
            Assert.AreEqual(2, _set.GetPlacementCount(_ownerB, _cube));

            _set.SetEntry(_ownerB, _cube, Array.Empty<InstanceSet.Placement>());
            Assert.AreEqual(1, _set.EntryCount);
            Assert.AreEqual(5, _set.Renderer.InstanceCount);
            CollectionAssert.AreEqual(Row(5, 0), _set.CopyPlacements(_ownerA, _cube));
        }

        [Test]
        public void InvalidInputLeavesTheEntryUnchanged()
        {
            _set.SetEntry(_ownerA, _cube, Row(2, 0));
            var invalid = new[] { new InstanceSet.Placement { Position = Vector3.zero, EulerAngles = Vector3.zero, Scale = Vector3.zero } };
            Assert.Throws<ArgumentException>(() => _set.SetEntry(_ownerA, _cube, invalid));
            Assert.Throws<ArgumentNullException>(() => _set.SetEntry(_ownerA, null, Row(1, 0)));
            Assert.AreEqual(2, _set.GetPlacementCount(_ownerA, _cube));
            Assert.AreEqual(2, _set.Renderer.InstanceCount);
        }

        [Test]
        public void DisableAndEnableRebuildFromSavedEntries()
        {
            _set.SetEntry(_ownerA, _cube, Row(3, 0));
            _set.SetEntry(_ownerA, _sphere, Row(2, 20));
            _set.enabled = false;
            Assert.IsNull(_set.Renderer);
            Assert.AreEqual(5, _set.PlacementCount);

            _set.enabled = true;
            Assert.IsNotNull(_set.Renderer, _set.Diagnostic);
            Assert.AreEqual(5, _set.Renderer.InstanceCount);
        }

        [Test]
        public void MovingTheSetRebuildsWithTheNewTransform()
        {
            _set.SetEntry(_ownerA, _cube, Row(2, 0));
            InstanceRenderer renderer = _set.Renderer;
            _set.transform.position = new Vector3(0, 0, 100);
            _set.Synchronize();
            Assert.AreNotSame(renderer, _set.Renderer);
            Assert.AreEqual(2, _set.Renderer.InstanceCount);
        }

        [Test]
        public void RemoveOtherPrototypesKeepsListedEntriesAndOtherOwners()
        {
            _set.SetEntry(_ownerA, _cube, Row(3, 0));
            _set.SetEntry(_ownerA, _sphere, Row(2, 20));
            _set.SetEntry(_ownerB, _sphere, Row(4, 40));

            Assert.AreEqual(1, _set.RemoveOtherPrototypes(_ownerA, new[] { _cube }));
            Assert.AreEqual(2, _set.EntryCount);
            Assert.AreEqual(3, _set.GetPlacementCount(_ownerA, _cube));
            Assert.AreEqual(0, _set.GetPlacementCount(_ownerA, _sphere));
            Assert.AreEqual(4, _set.GetPlacementCount(_ownerB, _sphere), "Other owners must keep their entries.");
            Assert.AreEqual(7, _set.Renderer.InstanceCount);
            Assert.AreEqual(0, _set.RemoveOtherPrototypes(_ownerA, new[] { _cube }));
        }

        [Test]
        public void RemoveOtherOwnersRemovesUnlistedAndDestroyedOwners()
        {
            GameObject destroyed = Make("Destroyed owner");
            _set.SetEntry(_ownerA, _cube, Row(3, 0));
            _set.SetEntry(_ownerB, _sphere, Row(4, 40));
            _set.SetEntry(destroyed, _cube, Row(2, 80));
            Object.DestroyImmediate(destroyed);

            Assert.AreEqual(2, _set.RemoveOtherOwners(new Object[] { _ownerA }));
            Assert.AreEqual(1, _set.EntryCount);
            Assert.AreEqual(3, _set.GetPlacementCount(_ownerA, _cube));
            Assert.AreEqual(0, _set.GetPlacementCount(_ownerB, _sphere));
            Assert.AreEqual(3, _set.Renderer.InstanceCount);
            Assert.AreEqual(0, _set.RemoveOtherOwners(new Object[] { _ownerA }));
        }

        [Test]
        public void QualitySourceSetsEachPrototypeAndFollowsChanges()
        {
            var source = ScriptableObject.CreateInstance<TestQualitySource>();
            var plain = ScriptableObject.CreateInstance<PlainAsset>();
            try
            {
                _set.SetEntry(_ownerA, _cube, Row(2, 0));
                _set.SetEntry(_ownerB, _sphere, Row(1, 20));
                InstanceRenderer renderer = _set.Renderer;
                source.Prototype = _cube;
                source.ViewDistance = 300;
                _set.SetQualitySource(source);

                Assert.AreSame(renderer, _set.Renderer, "A quality source must not rebuild the renderer.");
                CollectionAssert.AreEquivalent(new float[] { 300, 0 }, ViewDistances());
                source.ViewDistance = 150;
                source.RaiseChanged();
                CollectionAssert.AreEquivalent(new float[] { 150, 0 }, ViewDistances());
                _set.SetQualitySource(null);
                CollectionAssert.AreEquivalent(new float[] { 0, 0 }, ViewDistances());
                Assert.Throws<ArgumentException>(() => _set.SetQualitySource(plain));
            }
            finally
            {
                Object.DestroyImmediate(source);
                Object.DestroyImmediate(plain);
            }
        }

        [Test]
        public void InvalidSharedQualityKeepsTheSetQualityOfThatPrototype()
        {
            var source = ScriptableObject.CreateInstance<TestQualitySource>();
            try
            {
                _set.SetEntry(_ownerA, _cube, Row(2, 0));
                source.Prototype = _cube;
                source.ViewDistance = 300;
                // Density below one needs a decorative prototype, so the renderer rejects this quality.
                source.Density = 0.5f;
                _set.SetQualitySource(source);

                Assert.IsNotNull(_set.Diagnostic);
                CollectionAssert.AreEquivalent(new float[] { 0 }, ViewDistances());
                Assert.AreEqual(2, _set.Renderer.InstanceCount);
            }
            finally
            {
                Object.DestroyImmediate(source);
            }
        }

        [Test]
        public void ConfigureRenderingAppliesSettingsAndKeepsEntries()
        {
            _set.SetEntry(_ownerA, _cube, Row(3, 0));
            InstanceRenderer renderer = _set.Renderer;
            InstanceQualitySettings quality = InstanceQualitySettings.Default;
            quality.ViewDistance = 245;
            quality.ViewFadeDistance = 55;
            _set.ConfigureRendering(InstanceWorldContentKind.PaintedInstance, 220, 800, 2, quality,
                InstanceVisibilityMode.Shared);

            Assert.AreNotSame(renderer, _set.Renderer, "New settings must rebuild the renderer.");
            Assert.AreEqual(220, _set.Renderer.MaxDistance);
            Assert.AreEqual(800, _set.Renderer.ShadowDistance);
            Assert.AreEqual(2, _set.Renderer.MinimumShadowLod);
            Assert.AreEqual(InstanceVisibilityMode.Shared, _set.Renderer.VisibilityMode);
            Assert.AreEqual(3, _set.Renderer.InstanceCount);
        }

        [Test]
        public void SetDistancesKeepsTheOtherSettings()
        {
            _set.SetEntry(_ownerA, _cube, Row(3, 0));
            _set.ConfigureRendering(InstanceWorldContentKind.PaintedInstance, 220, 800, 2, InstanceQualitySettings.Default,
                InstanceVisibilityMode.Shared);
            InstanceRenderer renderer = _set.Renderer;

            _set.SetDistances(220, 800);
            Assert.AreSame(renderer, _set.Renderer, "The same distances must do nothing.");

            _set.SetDistances(300, 400);
            Assert.AreEqual(300, _set.Renderer.MaxDistance);
            Assert.AreEqual(400, _set.Renderer.ShadowDistance);
            Assert.AreEqual(2, _set.Renderer.MinimumShadowLod);
            Assert.AreEqual(InstanceVisibilityMode.Shared, _set.Renderer.VisibilityMode);
            Assert.AreEqual(3, _set.Renderer.InstanceCount);
            Assert.Throws<ArgumentOutOfRangeException>(() => _set.SetDistances(0, 400));
        }

        [Test]
        public void InvalidRenderingSettingsLeaveTheRendererUnchanged()
        {
            GameObject solid = GameObject.CreatePrimitive(PrimitiveType.Cube);
            SceneManager.MoveGameObjectToScene(solid, _scene);
            solid.GetComponent<Renderer>().sharedMaterial = _material;
            solid.SetActive(false);
            _set.SetEntry(_ownerA, solid, Row(2, 0));
            InstanceRenderer renderer = _set.Renderer;
            InstanceQualitySettings thinned = InstanceQualitySettings.Default;
            thinned.Decorative = true;
            thinned.Density = 0.5f;

            Assert.Throws<ArgumentOutOfRangeException>(() => _set.ConfigureRendering(
                InstanceWorldContentKind.SceneObject, 0, 1000, 0, InstanceQualitySettings.Default, default));
            Assert.Throws<InvalidOperationException>(() => _set.ConfigureRendering(
                InstanceWorldContentKind.SceneObject, 100, 1000, 0, thinned, default),
                "Density reductions must reject prototypes with colliders.");
            Assert.AreSame(renderer, _set.Renderer);
            Assert.AreEqual(1000, _set.Renderer.MaxDistance);
        }

        [Test]
        public void DisabledContainerStillFeedsColliderResidency()
        {
            // A set can draw the placements while the disabled container remains the collider source.
            GameObject solid = GameObject.CreatePrimitive(PrimitiveType.Cube);
            SceneManager.MoveGameObjectToScene(solid, _scene);
            solid.SetActive(false);
            var container = Make("Rocks").AddComponent<InstanceContainer>();
            container.transform.position = new Vector3(1000, 0, 0);
            container.Configure(solid, new[]
            {
                new InstanceContainer.Placement { Id = "near", Position = new Vector3(0, 0, 5), EulerAngles = Vector3.zero, Scale = Vector3.one },
                new InstanceContainer.Placement { Id = "far", Position = new Vector3(0, 0, 500), EulerAngles = Vector3.zero, Scale = Vector3.one }
            }, 100);
            container.enabled = false;
            var interest = Make("Player").AddComponent<VegetationInterest>();
            interest.transform.position = new Vector3(1000, 0, 0);
            interest.Radius = 20;
            var residency = container.gameObject.AddComponent<InstanceColliderResidency>();
            residency.Configure(container, solid, new[] { interest });

            residency.Synchronize();
            Assert.IsNull(container.Renderer, "A disabled container must not own a renderer.");
            Assert.AreEqual(1, residency.ResidentCount, residency.Diagnostic);
            residency.enabled = false;
            Assert.AreEqual(0, residency.ResidentCount);
        }

        [Test]
        public void ColliderEntriesCreateUnsavedCopiesThatFollowTheEntry()
        {
            // The root and one child have colliders. The render-only child must not get a copy.
            GameObject solid = GameObject.CreatePrimitive(PrimitiveType.Cube);
            SceneManager.MoveGameObjectToScene(solid, _scene);
            solid.GetComponent<Renderer>().sharedMaterial = _material;
            var trunk = new GameObject("Trunk collider");
            trunk.transform.SetParent(solid.transform, false);
            trunk.transform.localPosition = new Vector3(0, 2, 0);
            trunk.AddComponent<SphereCollider>().radius = 0.25f;
            GameObject leaves = GameObject.CreatePrimitive(PrimitiveType.Sphere);
            Object.DestroyImmediate(leaves.GetComponent<Collider>());
            leaves.transform.SetParent(solid.transform, false);
            leaves.GetComponent<Renderer>().sharedMaterial = _material;
            solid.SetActive(false);

            _set.SetEntry(_ownerA, solid, Row(3, 0), true);
            Assert.AreEqual(3, _set.ColliderRootCount, _set.Diagnostic);
            Assert.AreEqual(6, _set.ColliderCount);
            Assert.AreEqual(3, _set.Renderer.InstanceCount, "Colliders must not change the drawn instances.");
            GameObject[] copies = ColliderCopies();
            Assert.AreEqual(1, copies.Length);
            Assert.AreEqual(HideFlags.HideAndDontSave, copies[0].hideFlags);
            Assert.AreEqual(0, copies[0].GetComponentsInChildren<Renderer>(true).Length);
            Transform second = copies[0].transform.GetChild(1);
            Assert.Less(Vector3.Distance(new Vector3(4, 0, 0), second.position), 0.0001f);
            Assert.AreEqual(1, second.childCount, "Only the collider child is copied.");
            Assert.Less(Vector3.Distance(Quaternion.Euler(0, 30, 0) * new Vector3(0, 2, 0) + new Vector3(4, 0, 0),
                second.GetComponentInChildren<SphereCollider>().bounds.center), 0.0001f);

            _set.SetEntry(_ownerA, solid, Row(2, 0), true);
            Assert.AreEqual(4, _set.ColliderCount);
            _set.SetEntry(_ownerA, solid, Row(2, 0));
            Assert.AreEqual(0, _set.ColliderCount, "The overload without colliders removes the copies.");
            Assert.AreEqual(0, ColliderCopies().Length);

            _set.SetEntry(_ownerA, solid, Row(3, 0), true);
            _set.enabled = false;
            Assert.AreEqual(0, _set.ColliderCount);
            Assert.AreEqual(0, ColliderCopies().Length);
            _set.enabled = true;
            Assert.AreEqual(6, _set.ColliderCount, "Enable creates the copies again from the saved entries.");

            // An unsupported collider type throws and leaves the entry unchanged.
            GameObject unsupported = Make("Character");
            unsupported.AddComponent<MeshFilter>().sharedMesh = solid.GetComponent<MeshFilter>().sharedMesh;
            unsupported.AddComponent<MeshRenderer>().sharedMaterial = _material;
            unsupported.AddComponent<CharacterController>();
            unsupported.SetActive(false);
            Assert.Throws<NotSupportedException>(() => _set.SetEntry(_ownerB, unsupported, Row(1, 40), true));
            Assert.AreEqual(1, _set.EntryCount);

            Assert.AreEqual(1, _set.RemoveOtherOwners(Array.Empty<Object>()));
            Assert.AreEqual(0, _set.ColliderCount);
            Assert.AreEqual(0, ColliderCopies().Length);
        }

        [Test]
        public void ColliderCopiesMoveToNewPlacementsAndFollowTheCount()
        {
            GameObject solid = GameObject.CreatePrimitive(PrimitiveType.Cube);
            SceneManager.MoveGameObjectToScene(solid, _scene);
            solid.GetComponent<Renderer>().sharedMaterial = _material;
            solid.SetActive(false);

            _set.SetEntry(_ownerA, solid, Row(3, 0), true);
            Transform root = ColliderCopies()[0].transform;
            var first = new Transform[3];
            for (int i = 0; i < 3; i++)
            {
                first[i] = root.GetChild(i);
            }

            InstanceSet.Placement[] more = Row(5, 10);
            _set.SetEntry(_ownerA, solid, more, true);
            Assert.AreEqual(1, ColliderCopies().Length);
            Assert.AreSame(root, ColliderCopies()[0].transform, "The entry keeps its copy root.");
            Assert.AreEqual(5, root.childCount);
            Assert.AreEqual(5, _set.ColliderRootCount);
            Assert.AreEqual(5, _set.ColliderCount);
            for (int i = 0; i < 3; i++)
            {
                Assert.AreSame(first[i], root.GetChild(i), "Existing copies move instead of being created again.");
            }
            for (int i = 0; i < 5; i++)
            {
                Transform copy = root.GetChild(i);
                Assert.Less(Vector3.Distance(more[i].Position, copy.position), 0.0001f);
                Assert.Less(Quaternion.Angle(Quaternion.Euler(more[i].EulerAngles), copy.rotation), 0.01f);
            }

            _set.SetEntry(_ownerA, solid, Row(2, 20), true);
            Assert.AreEqual(2, root.childCount);
            Assert.AreEqual(2, _set.ColliderRootCount);
            Assert.AreEqual(2, _set.ColliderCount);
            Assert.Less(Vector3.Distance(new Vector3(4, 0, 20), root.GetChild(1).position), 0.0001f);
        }

        [Test]
        public void MatchesEntryComparesExactPlacementsAndColliders()
        {
            Assert.IsTrue(_set.MatchesEntry(_ownerA, _cube, Array.Empty<InstanceSet.Placement>(), false),
                "An empty list matches a missing entry.");
            Assert.IsFalse(_set.MatchesEntry(_ownerA, _cube, Row(2, 0), false));
            _set.SetEntry(_ownerA, _cube, Row(2, 0));
            Assert.IsTrue(_set.MatchesEntry(_ownerA, _cube, Row(2, 0), false));
            Assert.IsFalse(_set.MatchesEntry(_ownerA, _cube, Row(2, 0), true), "The collider setting must match.");
            Assert.IsFalse(_set.MatchesEntry(_ownerA, _cube, Row(3, 0), false));
            InstanceSet.Placement[] moved = Row(2, 0);
            moved[1].Position += new Vector3(0, 0.000001f, 0);
            Assert.IsFalse(_set.MatchesEntry(_ownerA, _cube, moved, false), "The comparison must be exact.");
            Assert.IsFalse(_set.MatchesEntry(_ownerB, _cube, Row(2, 0), false));
        }

        // Collider copies of a set are hidden scene roots in the scene of the set.
        private GameObject[] ColliderCopies()
        {
            return Array.FindAll(_scene.GetRootGameObjects(), root => root.name.StartsWith("Set colliders - "));
        }

        private GameObject Make(string name)
        {
            var result = new GameObject(name);
            SceneManager.MoveGameObjectToScene(result, _scene);
            return result;
        }

        private GameObject MakePrototype(PrimitiveType type)
        {
            GameObject prototype = GameObject.CreatePrimitive(type);
            SceneManager.MoveGameObjectToScene(prototype, _scene);
            Object.DestroyImmediate(prototype.GetComponent<Collider>());
            prototype.GetComponent<Renderer>().sharedMaterial = _material;
            prototype.SetActive(false);
            return prototype;
        }

        private float[] ViewDistances()
        {
            var result = new float[_set.Renderer.RegisteredPrototypeCount];
            for (int i = 0; i < result.Length; i++)
            {
                result[i] = _set.Renderer.GetQuality(i).ViewDistance;
            }
            return result;
        }

        private sealed class PlainAsset : ScriptableObject
        {
        }

        // Gives one prototype a view distance and density. Other prototypes get the default quality.
        private sealed class TestQualitySource : ScriptableObject, IInstanceQualitySource
        {
            public GameObject Prototype;
            public float ViewDistance;
            public float Density = 1;

            public event Action Changed;

            public InstanceQualitySettings ResolveInstanceQuality(GameObject prototype)
            {
                InstanceQualitySettings quality = InstanceQualitySettings.Default;
                if (prototype == Prototype)
                {
                    quality.ViewDistance = ViewDistance;
                    quality.Density = Density;
                }
                return quality;
            }

            public void RaiseChanged()
            {
                Changed?.Invoke();
            }
        }

        [Test]
        public void SavedSceneDataKeepsPlacementsOutOfTheSerializedSet()
        {
            _set.SetEntry(_ownerA, _cube, Row(3, 0));
            _set.SetEntry(_ownerB, _sphere, Row(2, 20));
            Assert.That(_set.SceneDataChanged, Is.True);

            SceneDataAsset asset = SaveSceneData(_set);
            Assert.That(_set.SceneDataChanged, Is.False);
            string json = EditorJsonUtility.ToJson(_set);
            Assert.That(json, Does.Not.Contain("\"Position\""), "The saved set must not serialize its placements.");

            var copy = Make("Copy").AddComponent<InstanceSet>();
            EditorUtility.CopySerialized(_set, copy);
            Assert.That(copy.SceneData, Is.SameAs(asset));
            Assert.That(copy.CopyPlacements(_ownerA, _cube), Is.EqualTo(Row(3, 0)));
            Assert.That(copy.CopyPlacements(_ownerB, _sphere), Is.EqualTo(Row(2, 20)));
            Assert.That(copy.SceneDataChanged, Is.False);
            Object.DestroyImmediate(asset);
        }

        [Test]
        public void ChangedPlacementsStaySerializedUntilTheNextSave()
        {
            _set.SetEntry(_ownerA, _cube, Row(3, 0));
            SceneDataAsset asset = SaveSceneData(_set);
            _set.SetEntry(_ownerA, _cube, Row(5, 0));
            Assert.That(_set.SceneDataChanged, Is.True);

            // A domain reload serializes and deserializes the set: the unsaved placements must survive it.
            var copy = Make("Copy").AddComponent<InstanceSet>();
            EditorUtility.CopySerialized(_set, copy);
            Assert.That(copy.CopyPlacements(_ownerA, _cube), Is.EqualTo(Row(5, 0)));
            Assert.That(copy.SceneDataChanged, Is.True);
            Object.DestroyImmediate(asset);
        }

        // The first save of a new component has no file id for the name of its asset.
        [Test]
        public void EachSaveOfASceneKeepsPlacementsOutOfTheSceneFile()
        {
            const string ScenePath = "Assets/SceneDataSavingTest.unity";
            const string Folder = "Assets/SceneDataSavingTest";
            // Unity does not save a preview scene.
            Scene scene = EditorSceneManager.NewScene(NewSceneSetup.EmptyScene, NewSceneMode.Single);
            try
            {
                GameObject prototype = GameObject.CreatePrimitive(PrimitiveType.Cube);
                var set = new GameObject("Set").AddComponent<InstanceSet>();
                var temporary = new GameObject("Temporary") { hideFlags = HideFlags.DontSave }.AddComponent<InstanceSet>();
                temporary.SetEntry(set, prototype, Row(1, 0));
                for (int count = 3; count < 6; count++)
                {
                    set.SetEntry(set, prototype, Row(count, 0));
                    Assert.That(EditorSceneManager.SaveScene(scene, ScenePath));
                    Assert.That(File.ReadAllText(ScenePath), Does.Not.Contain("- Position:"));
                    Assert.That(set.SceneDataChanged, Is.False);
                    Assert.That(AssetDatabase.GetAssetPath(set.SceneData), Does.StartWith(Folder + "/"));
                    Assert.That(!temporary.SceneData, "A temporary set must not make an asset.");
                }
                Object.DestroyImmediate(temporary.gameObject);
            }
            finally
            {
                EditorSceneManager.NewScene(NewSceneSetup.EmptyScene, NewSceneMode.Single);
                AssetDatabase.DeleteAsset(ScenePath);
                AssetDatabase.DeleteAsset(Folder);
            }
        }

        private static SceneDataAsset SaveSceneData(ISceneDataOwner owner)
        {
            var asset = ScriptableObject.CreateInstance<SceneDataAsset>();
            asset.SetData(owner.WriteSceneData());
            owner.OnSceneDataSaved(asset);
            return asset;
        }

        private static InstanceSet.Placement[] Row(int count, float z)
        {
            var result = new InstanceSet.Placement[count];
            for (int i = 0; i < count; i++)
            {
                result[i] = new InstanceSet.Placement
                {
                    Position = new Vector3(i * 4, 0, z),
                    EulerAngles = new Vector3(0, i * 30, 0),
                    Scale = Vector3.one
                };
            }
            return result;
        }
    }
}
