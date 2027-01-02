using System.Collections.Generic;
using LoogaSoft.Instancing;
using NUnit.Framework;
using UnityEditor;
using UnityEngine;
using UnityEngine.Rendering;
using Object = UnityEngine.Object;

namespace LoogaSoft.VirtualGeometry.Tests
{
    // The bone tables of the skeleton wind on virtual geometry (VgWind.Build): the bones of a mesh are the skeleton
    // elements of its vertices and their ancestors, in level order; each element maps to its bone and to its ancestor at
    // the cut levels 0 to 2. Range wind (stage F 8c): the slots of a moving range blend two phase slices of their wind
    // mesh and move like wind instances with the same matrices.
    public sealed class VgWindTests
    {
        // Elements: 0 root (level 0); 1 and 2 children of 0 (level 1); 3 child of 1 and 5 child of 2 (level 2); 4 child of
        // 3 (level 3); 6 child of 0 (level 1), used by no vertex. The vertices use elements 3, 4 and 5 only.
        private static readonly int[] Parents = { 0, 0, 0, 1, 3, 2, 0 };
        private static readonly int[] Levels = { 0, 1, 1, 2, 3, 2, 1 };

        private bool _matched;
        private bool _restShadows;
        private bool _writesShadowPoses;
        private float _holdMotion;
        private float _holdMoving;

        // The tests of the pose and of the old shadow distance: the plants move at any distance.
        [SetUp]
        public void KeepTheWindAtAnyDistance()
        {
            _matched = VgWind.MatchShadowDistance;
            VgWind.MatchShadowDistance = false;
            _restShadows = VgWind.RestShadows;
            _writesShadowPoses = VgWind.WritesShadowPoses;
            VgWind.RestShadows = false;
            _holdMotion = VgWind.HoldMotion;
            _holdMoving = VgWind.HoldMoving;
            VgWind.HoldMotion = 1f;
            VgWind.HoldMoving = 1f;
        }

        [TearDown]
        public void RestoreTheWindDistance()
        {
            VgWind.MatchShadowDistance = _matched;
            VgWind.RestShadows = _restShadows;
            VgWind.WritesShadowPoses = _writesShadowPoses;
            VgWind.HoldMotion = _holdMotion;
            VgWind.HoldMoving = _holdMoving;
        }

        // The hold of a fast camera (VgShadowHold): the trees and the ranges leave the shadow dynamic set and come back. Each change
        // reports the plant one time, and a plant that leaves stays in both shadow kinds for some frames. The plants keep
        // swaying.
        [Test]
        public void HeldShadowsLeaveTheDynamicSetAndComeBack()
        {
            if (!CreateWindMaterial(out Texture2D texture, out Material material))
            {
                Assert.Ignore("The LoogaSoft/Foliage shader is not in the project.");
            }
            var field = new FieldGlobals();
            VgRangeTests.StoreOwner owner = null;
            float pose = VgWind.ShadowPoseDistance, plants = VgWind.PlantDistance;
            try
            {
                VgWind.MatchShadowDistance = true;
                VgWind.WritesShadowPoses = true;
                VgWind.PlantDistance = 40f;
                VgWind.ShadowPoseDistance = 20f;
                field.SetTestField();
                VgMeshData data = BuildWindMesh();
                Matrix4x4[] places = SlicePivots(new[] { 1f, 6f, 11f });
                foreach (bool restShadows in new[] { true, false })
                {
                    VgWind.RestShadows = restShadows;
                    VgWind.HoldMotion = 1f;
                    VgWind.HoldMoving = 1f;
                    var reports = new List<Bounds>();
                    using var scene = new VgScene { ChangeSink = reports.Add, MeshUploadBytesPerFrame = int.MaxValue };
                    owner = VgRangeTests.AllocateStore(places);
                    int range = scene.AddRange(WindRange(data, material, owner, places));
                    int tree = scene.Add(new VgInstance
                    {
                        Mesh = data, Materials = new[] { material }, CastShadows = true, LocalToWorld = Matrix4x4.identity
                    });
                    scene.Flush();
                    VgWind wind = scene.Wind;
                    wind.ShadowDistance = 20f;
                    var camera = new Vector3(0f, 1f, -6f);
                    int frame = 100;
                    wind.UpdateDynamic(scene, camera, 0f, frame);
                    const uint sways = VgScene.WindFlag | VgScene.WindDynamicFlag;
                    Assert.That(Dynamic(scene, tree), $"the tree starts in the set, rest shadows {restShadows}");
                    Assert.That(Flags(scene, range) & sways, Is.EqualTo(sways), "the range starts in the set");
                    scene.Flush();

                    reports.Clear();
                    VgWind.HoldMotion = 0f;
                    VgWind.HoldMoving = 0f;
                    for (int step = 0; step < 4; step++) wind.UpdateDynamic(scene, camera, 0f, ++frame);
                    Assert.That(Dynamic(scene, tree), Is.False, "the held tree is in the stored shadows");
                    Assert.That(Flags(scene, range) & sways, Is.EqualTo(VgScene.WindFlag), "the held range still sways");
                    Assert.That(Flags(scene, range) & VgScene.ShadowBothFlag, Is.EqualTo(VgScene.ShadowBothFlag),
                        "no frame without the shadow of the range");
                    Assert.That(scene.GetRecord(tree)[26] & VgScene.ShadowBothFlag, Is.EqualTo(VgScene.ShadowBothFlag),
                        "no frame without the shadow of the tree");
                    scene.Flush();
                    Assert.That(reports, Has.Count.EqualTo(2), "one report for the tree and one for the range");
                    Assert.That(VgWind.UsesShadowPoses, "the pixels take the shadow of the rest pose");

                    reports.Clear();
                    for (int step = 0; step < 20; step++) wind.UpdateDynamic(scene, camera + Vector3.right * step, 0f, ++frame);
                    scene.Flush();
                    Assert.That(reports, Is.Empty, "a moving camera changes nothing while the shadows are held");

                    VgWind.HoldMoving = 1f;
                    wind.UpdateDynamic(scene, camera, 0f, ++frame);
                    Assert.That(Dynamic(scene, tree), "the tree comes back");
                    Assert.That(Flags(scene, range) & sways, Is.EqualTo(sways), "the range comes back");
                    scene.Flush();
                    Assert.That(reports, Has.Count.EqualTo(2), "one report for each on the way back");
                    InstanceStore.Free(owner);
                    owner = null;
                }
            }
            finally
            {
                VgWind.ShadowPoseDistance = pose;
                VgWind.PlantDistance = plants;
                field.Restore();
                if (owner != null) InstanceStore.Free(owner);
                Object.DestroyImmediate(material);
                Object.DestroyImmediate(texture);
            }
        }

        // The rest shadows: only the shadows of trees near the camera move, never that of a giant. A camera that does not write the
        // shadow poses keeps the moving shadows.
        [Test]
        public void RestShadowsMoveOnlyNearTheCamera()
        {
            if (!CreateWindMaterial(out Texture2D texture, out Material material))
            {
                Assert.Ignore("The LoogaSoft/Foliage shader is not in the project.");
            }
            var field = new FieldGlobals();
            float pose = VgWind.ShadowPoseDistance, plants = VgWind.PlantDistance, trees = VgWind.TreeDistance;
            float giants = VgWind.GiantDistance;
            try
            {
                VgWind.MatchShadowDistance = true;
                VgWind.RestShadows = true;
                VgWind.ShadowPoseDistance = 40f;
                VgWind.PlantDistance = 40f;
                VgWind.TreeDistance = 180f;
                VgWind.GiantDistance = 60f;
                field.SetTestField();
                VgMeshData data = BuildWindMesh();
                float tree = 10f / data.Sphere.w, giant = 60f / data.Sphere.w;
                (float Distance, float Scale, bool Rests, bool Moves)[] cases =
                {
                    (30f, tree, true, true), (100f, tree, false, true), (20f, giant, false, true)
                };
                foreach (bool writes in new[] { true, false })
                {
                    VgWind.WritesShadowPoses = writes;
                    using var scene = new VgScene { ChangeSink = null, MeshUploadBytesPerFrame = int.MaxValue };
                    var slots = new int[cases.Length];
                    for (int index = 0; index < cases.Length; index++)
                    {
                        slots[index] = scene.Add(new VgInstance
                        {
                            Mesh = data, Materials = new[] { material }, CastShadows = true,
                            LocalToWorld = Matrix4x4.TRS(new Vector3(cases[index].Distance, 0f, 0f), Quaternion.identity,
                                Vector3.one * cases[index].Scale)
                        });
                    }
                    scene.Wind.UpdateDynamic(scene, Vector3.zero, 0f);
                    for (int index = 0; index < cases.Length; index++)
                    {
                        Assert.That(Dynamic(scene, slots[index]), Is.EqualTo(writes ? cases[index].Rests : cases[index].Moves),
                            $"writes {writes}, distance {cases[index].Distance}, scale {cases[index].Scale}");
                    }
                }
            }
            finally
            {
                VgWind.ShadowPoseDistance = pose;
                VgWind.PlantDistance = plants;
                VgWind.TreeDistance = trees;
                VgWind.GiantDistance = giants;
                field.Restore();
                Object.DestroyImmediate(material);
                Object.DestroyImmediate(texture);
            }
        }

        [Test]
        public void BonesAreLevelOrderedWithAncestorsAtEachCut()
        {
            const int gridWidth = 8;
            const int elements = 7;
            Shader shader = Shader.Find("LoogaSoft/Foliage");
            if (shader == null) Assert.Ignore("The LoogaSoft/Foliage shader is not in the project.");

            var texture = new Texture2D(gridWidth, 3, TextureFormat.RGBAFloat, false, true);
            var material = new Material(shader);
            try
            {
                var pixels = new Color[gridWidth * 3];
                for (int element = 0; element < elements; element++)
                {
                    // Pivots up the trunk, axes along x, lengths 1 + level.
                    pixels[element] = new Color(0f, element * 0.5f, 0f, Parents[element]);
                    pixels[gridWidth + element] = new Color(1f, 0f, 0f, 1f + Levels[element]);
                    pixels[2 * gridWidth + element] = new Color(Levels[element], element * 0.1f, 0f, 0f);
                }
                texture.SetPixels(pixels);
                texture.Apply(false, false);
                material.EnableKeyword(VgMaterials.WindSkeletonKeyword);
                material.SetTexture("_WindSkeleton", texture);
                material.SetVector("_WindSkeletonGrid", new Vector4(gridWidth, 1f, elements, 2f));
                Assert.That(VgMaterials.HasWindSkeleton(material), "wind material");

                VgMeshSource source = VgMeshTests.MakeRockSource(4, 1f);
                int[] used = { 3, 4, 5 };
                for (int vertex = 0; vertex < source.Positions.Length; vertex++)
                {
                    int element = used[vertex % used.Length];
                    source.Uvs[1][vertex] = new Vector4((element + 0.5f) / gridWidth, 0.5f, 0f, 0f);
                }
                VgMeshData data = VgMeshBuilder.Build(source, VgMeshRule.GetBuildSettings(false, new Vector2(gridWidth, 1f)));

                string issue = VgWind.Build(data, material, out VgWind.WindMesh mesh);
                Assert.That(issue, Is.Null);
                // Level order: element 0 | 1 2 | 3 5 | 4. Element 6 is no bone (no vertex, no descendant with one).
                int[] order = { 0, 1, 2, 3, 5, 4 };
                Assert.That(mesh.BoneCount, Is.EqualTo(order.Length), "bones");
                Assert.That(mesh.Prefix, Is.EqualTo(new[] { 1, 3, 5 }), "bones up to the cut levels 0, 1 and 2");
                for (int bone = 0; bone < order.Length; bone++)
                {
                    int element = order[bone];
                    Vector4 parentRow = mesh.Rest[bone * VgWind.RestRows + 1];
                    Vector4 infoRow = mesh.Rest[bone * VgWind.RestRows + 2];
                    int parentBone = System.Array.IndexOf(order, Parents[element]);
                    Assert.That((int)parentRow.w, Is.EqualTo(parentBone), $"bone {bone}: parent");
                    Assert.That(infoRow.x, Is.EqualTo(Levels[element]), $"bone {bone}: level");
                    Assert.That(infoRow.z, Is.EqualTo(element == 0 ? 1f : 0f), $"bone {bone}: root");
                }
                for (int element = 0; element < gridWidth; element++)
                {
                    uint x = mesh.Map[element * 2];
                    uint y = mesh.Map[element * 2 + 1];
                    int self = System.Array.IndexOf(order, element);
                    if (self < 0)
                    {
                        Assert.That(x & 0xFFFF, Is.EqualTo(VgWind.NoBone), $"element {element}: no bone");
                        continue;
                    }
                    Assert.That(x & 0xFFFF, Is.EqualTo(self), $"element {element}: bone");
                    Assert.That(x >> 16, Is.EqualTo(System.Array.IndexOf(order, Ancestor(element, 2))), $"element {element}: cut 2");
                    Assert.That(y & 0xFFFF, Is.EqualTo(System.Array.IndexOf(order, Ancestor(element, 1))), $"element {element}: cut 1");
                    Assert.That(y >> 16, Is.EqualTo(0u), $"element {element}: cut 0");
                }
                // Every level carries vertices (the bone of a vertex and its ancestors): each reach is above 0.
                for (int level = 0; level < 4; level++) Assert.That(mesh.Reach[level], Is.GreaterThan(0f), $"reach of level {level}");
            }
            finally
            {
                Object.DestroyImmediate(material);
                Object.DestroyImmediate(texture);
            }
        }

        [Test]
        public void MeshWithoutWindSettingsKeepsTheRestPose()
        {
            Shader shader = Shader.Find("LoogaSoft/Foliage");
            if (shader == null) Assert.Ignore("The LoogaSoft/Foliage shader is not in the project.");

            var texture = new Texture2D(8, 3, TextureFormat.RGBAFloat, false, true);
            var material = new Material(shader);
            try
            {
                material.EnableKeyword(VgMaterials.WindSkeletonKeyword);
                material.SetTexture("_WindSkeleton", texture);
                material.SetVector("_WindSkeletonGrid", new Vector4(8f, 1f, 7f, 2f));
                VgMeshSource source = VgMeshTests.MakeRockSource(2, 1f);
                for (int vertex = 0; vertex < source.Positions.Length; vertex++) source.Uvs[1][vertex] = new Vector4(0.3f, 0.5f, 0f, 0f);
                // Default settings: UV1 is half precision, so its elements are not exact.
                VgMeshData data = VgMeshBuilder.Build(source, VgMeshSettings.Default);
                Assert.That(VgWind.Build(data, material, out _), Does.Contain("wind settings"));
            }
            finally
            {
                Object.DestroyImmediate(material);
                Object.DestroyImmediate(texture);
            }
        }

        // The shadow dynamic set (VgWind.UpdateDynamic) tests only the instances near the camera (a grid of the wind
        // instances): the instance within ShadowDistance joins it, a far one does not, and an instance that moves next to
        // the camera joins it at the next update.
        [Test]
        public void DynamicSetTakesTheInstancesNearTheCamera()
        {
            const int gridWidth = 8;
            Shader shader = Shader.Find("LoogaSoft/Foliage");
            if (shader == null) Assert.Ignore("The LoogaSoft/Foliage shader is not in the project.");

            var texture = new Texture2D(gridWidth, 3, TextureFormat.RGBAFloat, false, true);
            var material = new Material(shader);
            int fieldDirection = Shader.PropertyToID("_LoogaFieldDirection");
            Vector4 field = Shader.GetGlobalVector(fieldDirection);
            try
            {
                var pixels = new Color[gridWidth * 3];
                for (int element = 0; element < 7; element++)
                {
                    pixels[element] = new Color(0f, element * 0.5f, 0f, Parents[element]);
                    pixels[gridWidth + element] = new Color(1f, 0f, 0f, 1f + Levels[element]);
                    pixels[2 * gridWidth + element] = new Color(Levels[element], element * 0.1f, 0f, 0f);
                }
                texture.SetPixels(pixels);
                texture.Apply(false, false);
                material.EnableKeyword(VgMaterials.WindSkeletonKeyword);
                material.SetTexture("_WindSkeleton", texture);
                material.SetVector("_WindSkeletonGrid", new Vector4(gridWidth, 1f, 7f, 2f));
                material.SetVector("_WindSkeletonAngle", new Vector4(0.2f, 0.2f, 0.2f, 0.2f));
                VgMeshSource source = VgMeshTests.MakeRockSource(4, 1f);
                int[] used = { 3, 4, 5 };
                for (int vertex = 0; vertex < source.Positions.Length; vertex++)
                {
                    int element = used[vertex % used.Length];
                    source.Uvs[1][vertex] = new Vector4((element + 0.5f) / gridWidth, 0.5f, 0f, 0f);
                }
                VgMeshData data = VgMeshBuilder.Build(source, VgMeshRule.GetBuildSettings(false, new Vector2(gridWidth, 1f)));
                // Without a wind field the strength bound is 1.
                Shader.SetGlobalVector(fieldDirection, Vector4.zero);

                using var scene = new VgScene();
                int near = scene.Add(Instance(data, material, Vector3.zero));
                int far = scene.Add(Instance(data, material, new Vector3(500f, 0f, 0f)));
                int moved = scene.Add(Instance(data, material, new Vector3(1000f, 0f, 0f)));
                VgWind wind = scene.Wind;
                wind.ShadowDistance = 20f;
                var camera = new Vector3(0f, 0f, -5f);
                wind.UpdateDynamic(scene, camera, 2000f);
                Assert.That(wind.DynamicCount, Is.EqualTo(1), "the near instance only");
                Assert.That(Dynamic(scene, near), "near instance");
                Assert.That(Dynamic(scene, far), Is.False, "far instance");

                scene.SetTransform(moved, Matrix4x4.Translate(new Vector3(3f, 0f, 0f)));
                wind.UpdateDynamic(scene, camera, 2000f);
                Assert.That(wind.DynamicCount, Is.EqualTo(2), "the moved instance joins");
                Assert.That(Dynamic(scene, moved), "moved instance");
                Assert.That(Dynamic(scene, far), Is.False, "far instance");
            }
            finally
            {
                Shader.SetGlobalVector(fieldDirection, field);
                Object.DestroyImmediate(material);
                Object.DestroyImmediate(texture);
            }
        }

        // The matched wind distance: a plant moves within it and rests past it, and the shadow dynamic set holds the plants that
        // the wind compute moves (a cached shadow of a plant that moves would not match its leaves).
        [Test]
        public void PlantsAndTheirShadowsStopAtTheSameDistance()
        {
            if (!CreateWindMaterial(out Texture2D texture, out Material material))
            {
                Assert.Ignore("The LoogaSoft/Foliage shader is not in the project.");
            }
            var field = new FieldGlobals();
            float plants = VgWind.PlantDistance, trees = VgWind.TreeDistance, giants = VgWind.GiantDistance;
            try
            {
                VgWind.MatchShadowDistance = true;
                VgWind.PlantDistance = 40f;
                VgWind.TreeDistance = 60f;
                VgWind.GiantDistance = 50f;
                field.SetTestField();
                VgMeshData data = BuildWindMesh();
                float radius = data.Sphere.w;
                // A plant with a radius of 1 m ends at 40 m, one of 10 m at 60 m (200 m without the largest distance).
                float small = 1f / radius, large = 10f / radius, giant = 60f / radius;
                (float Distance, float Scale, bool Moves)[] cases =
                {
                    (10f, small, true), (39f, small, true), (41f, small, false), (300f, small, false),
                    (30f, large, true), (59f, large, true), (61f, large, false),
                    // A giant (a radius of 60 m) has its own distance.
                    (49f, giant, true), (51f, giant, false)
                };
                using var scene = new VgScene { ChangeSink = null, MeshUploadBytesPerFrame = int.MaxValue };
                var slots = new uint[cases.Length];
                for (int index = 0; index < cases.Length; index++)
                {
                    // The center of the sphere at the distance from the camera at the origin.
                    Vector3 center = (Vector3)data.Sphere * cases[index].Scale;
                    slots[index] = (uint)scene.Add(new VgInstance
                    {
                        Mesh = data, Materials = new[] { material }, CastShadows = true,
                        LocalToWorld = Matrix4x4.TRS(new Vector3(cases[index].Distance, 0f, 0f) - center, Quaternion.identity,
                            Vector3.one * cases[index].Scale)
                    });
                }
                scene.Flush();
                // An orthographic camera (0 pixels per radian): the 1 pixel rule stops no level.
                Vector4[] positions = WindPositions(scene, data, slots, Vector3.zero, 0f, out Vector3[] rest);
                for (int index = 0; index < cases.Length; index++)
                {
                    float move = 0f;
                    for (int vertex = 0; vertex < rest.Length; vertex++)
                    {
                        if (float.IsNaN(rest[vertex].x)) continue;
                        move = Mathf.Max(move, Vector3.Distance(rest[vertex], positions[index * rest.Length + vertex]));
                    }
                    string name = $"{cases[index].Distance} m, scale {cases[index].Scale}: move {move}";
                    Assert.That(move > 0f, Is.EqualTo(cases[index].Moves), name);
                    Assert.That((scene.GetRecord((int)slots[index])[26] & VgScene.WindDynamicFlag) != 0u,
                        Is.EqualTo(cases[index].Moves), "dynamic shadow, " + name);
                }
            }
            finally
            {
                VgWind.PlantDistance = plants;
                VgWind.TreeDistance = trees;
                VgWind.GiantDistance = giants;
                field.Restore();
                Object.DestroyImmediate(material);
                Object.DestroyImmediate(texture);
            }
        }

        // A giant tree counts as near only beside its moving crown: the part boxes at its foot have almost no arm.
        [Test]
        public void PartsShowWhereATallTreeMoves()
        {
            // A trunk of 100 m and a branch of 20 m at 80 m height, as rows of VgWind.WindMesh.Rest.
            var rest = new[]
            {
                new Vector4(0f, 0f, 0f, 100f), new Vector4(0f, 1f, 0f, 0f), new Vector4(0f, 0f, 1f, 0f),
                new Vector4(0f, 80f, 0f, 20f), new Vector4(1f, 0f, 0f, 0f), new Vector4(1f, 0f, 0f, 0f)
            };

            VgWind.MovingPart[] parts = VgWind.BuildParts(rest, new Vector4(1f, 0.3f, 2f, 0f));

            float foot = 0f;
            Vector4 crown = Vector4.zero;
            foreach (VgWind.MovingPart part in parts)
            {
                if (part.Box.min.y < 20f) foot = Mathf.Max(foot, part.Arms.x);
                if (part.Box.max.x > 19f) crown = part.Arms;
            }
            Assert.That(foot, Is.LessThan(1.5f), "the foot of the trunk hardly moves");
            Assert.That(crown.x, Is.GreaterThan(50f), "the branch moves with the trunk");
            Assert.That(crown.y, Is.EqualTo(20f).Within(0.01f), "the branch tip moves at its own length");
        }

        // The layer of an object shares a word with the flags: it must not look like a plant that moves, and a plant that starts and
        // stops to move must keep its layer.
        [Test]
        public void ALayerIsNotAWindFlag()
        {
            if (!CreateWindMaterial(out Texture2D texture, out Material material)) Assert.Ignore("no LoogaSoft/Foliage shader");
            VgRangeTests.StoreOwner owner = null;
            try
            {
                const uint movingFlags = VgScene.WindDynamicFlag | VgScene.ShadowBothFlag;
                VgMeshData data = BuildWindMesh();
                Matrix4x4[] transforms = SlicePivots(new[] { 1f });
                owner = VgRangeTests.AllocateStore(transforms);
                using var scene = new VgScene { ChangeSink = null, MeshUploadBytesPerFrame = int.MaxValue };
                var handles = new int[32];
                var ranges = new int[32];
                for (int layer = 0; layer < handles.Length; layer++)
                {
                    VgInstance instance = Instance(data, material, new Vector3(4f * layer, 0f, 0f));
                    instance.Layer = layer;
                    handles[layer] = scene.Add(instance);
                    VgRange range = WindRange(data, material, owner, transforms);
                    range.Layer = layer;
                    ranges[layer] = scene.AddRange(range);
                }
                scene.Flush();

                var words = new uint[handles.Length * VgScene.RangeWords];
                scene.RangeRows.GetData(words, 0, 0, words.Length);
                for (int layer = 0; layer < handles.Length; layer++)
                {
                    Assert.That(scene.GetRecord(handles[layer])[26] & movingFlags, Is.Zero, "instance at rest, layer " + layer);
                    Assert.That(words[ranges[layer] * VgScene.RangeWords + 2] & movingFlags, Is.Zero, "range at rest, layer " + layer);
                    CheckLayer(scene, handles[layer], layer);
                    scene.SetWindDynamic(handles[layer], true, 0f, 1);
                    CheckLayer(scene, handles[layer], layer);
                    scene.SetWindDynamic(handles[layer], false, 0f, 2);
                    CheckLayer(scene, handles[layer], layer);
                }
            }
            finally
            {
                if (owner != null) InstanceStore.Free(owner);
                Object.DestroyImmediate(material);
                Object.DestroyImmediate(texture);
            }
        }

        // The upload releases the mesh data of the scene. New materials after it must keep the wind, and the same wind material must
        // keep its wind mesh.
        [Test]
        public void MaterialsCanChangeAfterTheUpload()
        {
            if (!CreateWindMaterial(out Texture2D texture, out Material material)) Assert.Ignore("no LoogaSoft/Foliage shader");
            // A copy of the test material does not keep the keyword.
            var other = new Material(material) { name = "other wind" };
            other.EnableKeyword(VgMaterials.WindSkeletonKeyword);
            var still = new Material(material);
            still.DisableKeyword(VgMaterials.WindSkeletonKeyword);
            try
            {
                VgMeshData data = BuildWindMesh();
                using var scene = new VgScene { ChangeSink = null, MeshUploadBytesPerFrame = int.MaxValue };
                int handle = scene.Add(Instance(data, material, Vector3.zero));
                scene.Flush();
                Assert.That(scene.Wind.MeshCount, Is.EqualTo(1), "a wind instance");
                int[] prefix = WindPrefix(scene);

                scene.SetMaterials(handle, new[] { material });
                CheckWind(scene, handle, material);
                Assert.That(WindPrefix(scene), Is.SameAs(prefix), "the same material keeps the wind mesh");

                scene.SetMaterials(handle, new[] { other });
                CheckWind(scene, handle, other);
                Assert.That(WindPrefix(scene), Is.EqualTo(prefix), "the bones of the other material");

                // No wind instance holds the data now: the caller must give the mesh.
                scene.SetMaterials(handle, new[] { still });
                Assert.That(scene.Wind.MeshCount, Is.Zero, "no wind");
                using (var log = new VgExpectedLog(LogType.Warning, "released the mesh data"))
                {
                    scene.SetMaterials(handle, new[] { material });
                    log.AssertLogged();
                }
                Assert.That(scene.GetRecord(handle)[26] & VgScene.WindFlag, Is.Zero, "the rest pose without the mesh");
                scene.SetMaterials(handle, new[] { material }, data);
                CheckWind(scene, handle, material);
                Assert.Throws<System.ArgumentException>(
                    () => scene.SetMaterials(handle, new[] { material }, VgSceneTests.MakeMesh(2, 1f)), "another mesh");
            }
            finally
            {
                Object.DestroyImmediate(still);
                Object.DestroyImmediate(other);
                Object.DestroyImmediate(material);
                Object.DestroyImmediate(texture);
            }
        }

        private static int[] WindPrefix(VgScene scene)
        {
            foreach ((VgMeshData _, Material _, int _, int[] prefix) in scene.Wind.Meshes) return prefix;
            return null;
        }

        private static void CheckWind(VgScene scene, int handle, Material expected)
        {
            scene.Flush();
            Assert.That(scene.GetRecord(handle)[26] & VgScene.WindFlag, Is.Not.Zero, "wind flag");
            Assert.That(scene.GetMaterialSet((int)scene.GetRecord(handle)[25])[0], Is.SameAs(expected));
            Assert.That(scene.Wind.MeshCount, Is.EqualTo(1), "one wind mesh");
            foreach ((VgMeshData _, Material material, int _, int[] _) in scene.Wind.Meshes)
            {
                Assert.That(material, Is.SameAs(expected), "the wind mesh has the new material");
            }
        }

        private static void CheckLayer(VgScene scene, int handle, int expected)
        {
            Assert.That(scene.TryGetRayInstance(handle, out _, out _, out int layer), Is.True, "resident");
            Assert.That(layer, Is.EqualTo(expected));
        }

        // The motion vectors need the angles of each bone in the last frame: the pass writes them next to the angles of this
        // frame. They must equal the angles of a pass at that time, for a wind instance and for the slices of a range.
        [Test]
        public void PreviousAnglesAreThoseOfTheLastFrame()
        {
            if (!CreateWindMaterial(out Texture2D texture, out Material material))
            {
                Assert.Ignore("The LoogaSoft/Foliage shader is not in the project.");
            }
            var field = new FieldGlobals();
            VgRangeTests.StoreOwner owner = null;
            try
            {
                field.SetTestField();
                // The wind follows the given time, not a held time.
                material.SetFloat("_WindTime", -1f);
                VgMeshData data = BuildWindMesh();
                Matrix4x4[] transforms = SlicePivots(new[] { 1f });
                using var scene = new VgScene { ChangeSink = null, MeshUploadBytesPerFrame = int.MaxValue };
                scene.Add(Instance(data, material, Vector3.zero));
                owner = VgRangeTests.AllocateStore(transforms);
                scene.AddRange(WindRange(data, material, owner, transforms));
                scene.Flush();

                void Record(float time, float? previousTime)
                {
                    using var cmd = new CommandBuffer { name = "VgWindTests" };
                    scene.Wind.Record(cmd, scene, Vector3.zero, 0f, time, previousTime);
                    Graphics.ExecuteCommandBuffer(cmd);
                }

                const int header = 2;
                const int bones = 6;
                Record(10f, 9f);
                var previousTurns = new Vector2[header + bones];
                var previousSlices = new Vector2[VgWind.Slices * bones];
                scene.Wind.PreviousTurns.GetData(previousTurns);
                scene.Wind.PreviousSlices.GetData(previousSlices);
                var now = new Vector4[(header + bones) * 2];
                scene.Wind.Palette.GetData(now);
                Record(9f, null);
                var before = new Vector4[(header + bones) * 2];
                var slicesBefore = new Vector2[VgWind.Slices * bones];
                scene.Wind.Palette.GetData(before);
                scene.Wind.SliceAngles.GetData(slicesBefore);

                float largestMove = 0f;
                for (int entry = header; entry < header + bones; entry++)
                {
                    Assert.That(previousTurns[entry].x, Is.EqualTo(before[entry * 2].w).Within(1e-5f), $"push of bone {entry - header}");
                    Assert.That(previousTurns[entry].y, Is.EqualTo(before[entry * 2 + 1].w).Within(1e-5f), $"swing of bone {entry - header}");
                    largestMove = Mathf.Max(largestMove, Mathf.Abs(now[entry * 2].w - previousTurns[entry].x));
                }
                Assert.That(largestMove, Is.GreaterThan(0.001f), "the wind moves between the two times");
                for (int entry = 0; entry < slicesBefore.Length; entry++)
                {
                    Assert.That((previousSlices[entry] - slicesBefore[entry]).magnitude, Is.LessThan(1e-5f), $"slice entry {entry}");
                }
            }
            finally
            {
                field.Restore();
                if (owner != null) InstanceStore.Free(owner);
                Object.DestroyImmediate(material);
                Object.DestroyImmediate(texture);
            }
        }

        // At the phase of a slice, a slot of a moving range moves like a wind instance with the same matrix (the exact
        // bone palette of VgWindPalette). Between two slices, the blend error stays small. The instances turn and scale,
        // and a wind field with a lean and a strength below 1 blows across them, so the object space axes and the
        // strength count.
        [Test]
        public void MovingRangeDeformsLikeWindInstances()
        {
            if (!CreateWindMaterial(out Texture2D texture, out Material material))
            {
                Assert.Ignore("The LoogaSoft/Foliage shader is not in the project.");
            }
            var field = new FieldGlobals();
            VgRangeTests.StoreOwner owner = null;
            try
            {
                field.SetTestField();
                VgMeshData data = BuildWindMesh();
                // Slice coordinates of the pivots: exact slices (0 and 47 at both ends), then half steps. 47.5 blends the
                // last slice into slice 0 (the slice period wraps).
                float[] slices = { 0f, 1f, 7f, 15f, 16f, 24f, 33f, 47f, 0.5f, 10.5f, 31.5f, 47.5f };
                const int exactSlices = 8;
                Matrix4x4[] transforms = SlicePivots(slices);

                using var scene = new VgScene { ChangeSink = null, MeshUploadBytesPerFrame = int.MaxValue };
                var slots = new uint[transforms.Length * 2];
                for (int index = 0; index < transforms.Length; index++)
                {
                    slots[index] = (uint)scene.Add(new VgInstance
                    {
                        Mesh = data, LocalToWorld = transforms[index], Materials = new[] { material }, CastShadows = true
                    });
                }
                owner = VgRangeTests.AllocateStore(transforms);
                int range = scene.AddRange(WindRange(data, material, owner, transforms));
                scene.Flush();
                for (int index = 0; index < transforms.Length; index++)
                {
                    slots[transforms.Length + index] =
                        (uint)(VgScene.RangeSlotBase + scene.GetRangeFirstSlot(range) + index);
                }

                // An orthographic camera (0 pixels per radian): every level of every slot moves.
                Vector4[] positions = WindPositions(scene, data, slots, Vector3.zero, 0f, out Vector3[] rest);
                Assert.That(scene.Wind.MovingRangeCount, Is.EqualTo(1), "the range moves");
                Assert.That(scene.Wind.SliceEntries, Is.EqualTo(VgWind.Slices * 6), "the slices of the 6 bones");
                int vertices = rest.Length;
                float largestExactError = 0f;
                float largestBlendShare = 0f;
                float wrapShare = 0f;
                for (int index = 0; index < transforms.Length; index++)
                {
                    float motion = 0f;
                    float error = 0f;
                    for (int vertex = 0; vertex < vertices; vertex++)
                    {
                        if (float.IsNaN(rest[vertex].x)) continue;

                        Vector4 instance = positions[index * vertices + vertex];
                        Vector4 slot = positions[(transforms.Length + index) * vertices + vertex];
                        Assert.That(instance.w, Is.EqualTo(1f), $"pivot {index}: the instance wind is active");
                        Assert.That(slot.w, Is.EqualTo(1f), $"pivot {index}: the range slot wind is active");
                        motion = Mathf.Max(motion, ((Vector3)instance - rest[vertex]).magnitude);
                        error = Mathf.Max(error, ((Vector3)slot - (Vector3)instance).magnitude);
                    }
                    Assert.That(motion, Is.GreaterThan(0.02f), $"pivot {index}: the wind moves the instance");
                    if (index < exactSlices)
                    {
                        largestExactError = Mathf.Max(largestExactError, error);
                        Assert.That(error, Is.LessThanOrEqualTo(2e-4f), $"slice {slices[index]}: like the instance");
                    }
                    else if (index < slices.Length - 1)
                    {
                        largestBlendShare = Mathf.Max(largestBlendShare, error / motion);
                        Assert.That(error, Is.LessThanOrEqualTo(0.1f * motion), $"slice {slices[index]}: blend error");
                    }
                    else
                    {
                        // The wrap: the wave terms are only almost periodic over the slice period.
                        wrapShare = error / motion;
                        Assert.That(error, Is.LessThanOrEqualTo(0.2f * motion), $"slice {slices[index]}: wrap error");
                    }
                }
                Debug.Log($"VgWindTests range wind: exact slice error {largestExactError:G3} m, half slice blend error " +
                    $"{largestBlendShare:P1} of the motion, wrap blend error {wrapShare:P1}.");
            }
            finally
            {
                field.Restore();
                if (owner != null) InstanceStore.Free(owner);
                Object.DestroyImmediate(material);
                Object.DestroyImmediate(texture);
            }
        }

        // Shadows that stand still: a tree and a range move beside the camera, but no plant is in the shadow dynamic set. With a
        // shadow distance of 20 m both are in it.
        [Test]
        public void StillShadowsKeepNearPlantsOutOfTheDynamicSet()
        {
            if (!CreateWindMaterial(out Texture2D texture, out Material material))
            {
                Assert.Ignore("The LoogaSoft/Foliage shader is not in the project.");
            }
            var field = new FieldGlobals();
            float trees = VgWind.ShadowPoseDistance, plants = VgWind.PlantShadowDistance;
            VgRangeTests.StoreOwner owner = null;
            try
            {
                VgWind.MatchShadowDistance = true;
                VgWind.RestShadows = true;
                VgWind.WritesShadowPoses = true;
                field.SetTestField();
                VgMeshData data = BuildWindMesh();
                Matrix4x4[] pivots = SlicePivots(new[] { 1f, 6f, 11f });
                owner = VgRangeTests.AllocateStore(pivots);
                using var scene = new VgScene { ChangeSink = null, MeshUploadBytesPerFrame = int.MaxValue };
                int range = scene.AddRange(WindRange(data, material, owner, pivots));
                int tree = scene.Add(new VgInstance
                {
                    Mesh = data, Materials = new[] { material }, CastShadows = true, LocalToWorld = pivots[0]
                });
                scene.Flush();
                Vector3 camera = pivots[0].GetPosition() + 0.5f * Vector3.up;
                int frame = Time.renderedFrameCount;
                foreach (float distance in new[] { VgCameraRenderer.DefaultMovingShadowDistance, VgCameraRenderer.StillShadowDistance })
                {
                    VgWind.ShadowPoseDistance = distance;
                    VgWind.PlantShadowDistance = distance;
                    scene.Wind.ShadowDistance = VgWind.ActivePlantShadowDistance;
                    frame += 10;
                    scene.Wind.UpdateDynamic(scene, camera, 200f, frame);
                    bool moves = distance > VgCameraRenderer.StillShadowDistance;
                    Assert.That(scene.Wind.MovingRangeCount, Is.EqualTo(1), $"the range sways, distance {distance}");
                    Assert.That(scene.Wind.DynamicRangeCount, Is.EqualTo(moves ? 1 : 0), $"range, distance {distance}");
                    Assert.That((Flags(scene, range) & VgScene.WindDynamicFlag) != 0u, Is.EqualTo(moves), $"range flag, distance {distance}");
                    Assert.That(Dynamic(scene, tree), Is.EqualTo(moves), $"tree, distance {distance}");
                }
            }
            finally
            {
                VgWind.ShadowPoseDistance = trees;
                VgWind.PlantShadowDistance = plants;
                field.Restore();
                if (owner != null) InstanceStore.Free(owner);
                Object.DestroyImmediate(material);
                Object.DestroyImmediate(texture);
            }
        }

        // A range far from the camera stays at rest (no wind flag, rest positions). The levels of the test mesh reach
        // about 14 m, so 200 pixels per radian keep the far range below 1 pixel. A near range moves and joins the shadow
        // dynamic set within ShadowDistance, and each change of the set reports the range bounds to the shadow cache.
        [Test]
        public void FarRangeRestsAndDynamicChangesReportBounds()
        {
            if (!CreateWindMaterial(out Texture2D texture, out Material material))
            {
                Assert.Ignore("The LoogaSoft/Foliage shader is not in the project.");
            }
            var field = new FieldGlobals();
            VgRangeTests.StoreOwner nearOwner = null;
            VgRangeTests.StoreOwner farOwner = null;
            try
            {
                field.SetTestField();
                VgMeshData data = BuildWindMesh();
                Matrix4x4[] near = SlicePivots(new[] { 1f, 6f, 11f });
                Matrix4x4[] far = SlicePivots(new[] { 1f, 6f, 11f });
                for (int index = 0; index < far.Length; index++)
                {
                    far[index] = Matrix4x4.Translate(new Vector3(3000f, 0f, 0f)) * far[index];
                }

                var reports = new List<Bounds>();
                using var scene = new VgScene { ChangeSink = reports.Add, MeshUploadBytesPerFrame = int.MaxValue };
                nearOwner = VgRangeTests.AllocateStore(near);
                farOwner = VgRangeTests.AllocateStore(far);
                VgRange nearRange = WindRange(data, material, nearOwner, near);
                int nearHandle = scene.AddRange(nearRange);
                int farHandle = scene.AddRange(WindRange(data, material, farOwner, far));
                scene.Flush();
                reports.Clear();

                VgWind wind = scene.Wind;
                wind.ShadowDistance = 30f;
                uint[] slots =
                {
                    (uint)(VgScene.RangeSlotBase + scene.GetRangeFirstSlot(nearHandle)),
                    (uint)(VgScene.RangeSlotBase + scene.GetRangeFirstSlot(farHandle))
                };
                var camera = new Vector3(0f, 1f, -6f);
                Vector4[] positions = WindPositions(scene, data, slots, camera, 200f, out Vector3[] rest);
                Assert.That(Flags(scene, nearHandle) & (VgScene.WindFlag | VgScene.WindDynamicFlag),
                    Is.EqualTo(VgScene.WindFlag | VgScene.WindDynamicFlag), "the near range moves in the dynamic set");
                Assert.That(Flags(scene, farHandle) & (VgScene.WindFlag | VgScene.WindDynamicFlag), Is.Zero,
                    "the far range is at rest");
                Assert.That(wind.MovingRangeCount, Is.EqualTo(1), "moving ranges");
                Assert.That(wind.DynamicRangeCount, Is.EqualTo(1), "dynamic ranges");
                Assert.That(wind.MovingSlotCount, Is.EqualTo(near.Length), "state entries of the near range");
                int vertices = rest.Length;
                float nearMotion = 0f;
                for (int vertex = 0; vertex < vertices; vertex++)
                {
                    if (float.IsNaN(rest[vertex].x)) continue;

                    Vector4 moving = positions[vertex];
                    Vector4 resting = positions[vertices + vertex];
                    Assert.That(moving.w, Is.EqualTo(1f), "the near slot moves");
                    Assert.That(resting.w, Is.Zero, "the far slot has no wind");
                    Assert.That(((Vector3)resting - rest[vertex]).magnitude, Is.LessThanOrEqualTo(1e-4f),
                        "the far slot is at rest");
                    nearMotion = Mathf.Max(nearMotion, ((Vector3)moving - rest[vertex]).magnitude);
                }
                Assert.That(nearMotion, Is.GreaterThan(0.02f), "the near slot is moved");

                scene.Flush();
                Assert.That(reports, Has.Count.EqualTo(1), "joining the dynamic set reports the range");
                Bounds nearBounds = nearRange.WorldBounds;
                Assert.That(reports[0].Contains(nearBounds.min) && reports[0].Contains(nearBounds.max),
                    "the report holds the range bounds");

                // The camera leaves: two frames later the range is at rest and out of the set.
                reports.Clear();
                wind.UpdateDynamic(scene, new Vector3(0f, 1f, -4000f), 200f, Time.renderedFrameCount + 10);
                scene.Flush();
                Assert.That(reports, Has.Count.EqualTo(1), "leaving the dynamic set reports the range");
                Assert.That(Flags(scene, nearHandle) & (VgScene.WindFlag | VgScene.WindDynamicFlag), Is.Zero,
                    "the near range is at rest");
                Assert.That(wind.MovingSlotCount, Is.Zero, "the state entries are free");
                // Until the cached pages have it, the range also stays in the dynamic views (no frame without its shadow).
                Assert.That(Flags(scene, nearHandle) & VgScene.ShadowBothFlag, Is.EqualTo(VgScene.ShadowBothFlag),
                    "the range that left draws in both shadow kinds");
                scene.StepWindLeaves(Time.renderedFrameCount + 10 + VgScene.WindLeaveFrames - 1);
                Assert.That(Flags(scene, nearHandle) & VgScene.ShadowBothFlag, Is.EqualTo(VgScene.ShadowBothFlag),
                    "the overlap lasts WindLeaveFrames");
                scene.StepWindLeaves(Time.renderedFrameCount + 10 + VgScene.WindLeaveFrames);
                Assert.That(Flags(scene, nearHandle) & VgScene.ShadowBothFlag, Is.Zero, "the overlap ends");
            }
            finally
            {
                field.Restore();
                if (nearOwner != null) InstanceStore.Free(nearOwner);
                if (farOwner != null) InstanceStore.Free(farOwner);
                Object.DestroyImmediate(material);
                Object.DestroyImmediate(texture);
            }
        }

        #region Range Wind
        // The wind skeleton of the other tests with every wind value set, and a fixed wind time (_WindTime), so the
        // instance palettes and the range slices read the same time.
        // A paged player mesh (stage S4) has no finest payload in memory: its wind comes from the data that the player build
        // stored, and equals the wind of the full data. Without stored data the mesh keeps the rest pose.
        [Test]
        public void APagedMeshBuildsTheSameWindFromItsStoredData()
        {
            if (!CreateWindMaterial(out Texture2D texture, out Material material)) Assert.Ignore("no LoogaSoft/Foliage shader");
            string path = System.IO.Path.Combine(System.IO.Path.GetTempPath(),
                "LoogaVgWindPaged_" + System.Guid.NewGuid().ToString("N") + VgPageFile.Extension);
            try
            {
                VgMeshData data = BuildWindMesh();
                Assert.That(VgWind.Build(data, material, out VgWind.WindMesh full), Is.Null, "wind of the full data");
                VgPageLayout layout = VgPageLayout.Build(data);
                VgMeshData paged;
                using (var writer = new VgPageFile.Writer(path))
                {
                    paged = VgPagedPayload.Split(data, layout, VgPageStreamer.ResidentPages(layout), path, writer.Position,
                        writer.Append);
                }
                Assert.That(VgWind.ComputeSource(data, material, out bool[] used, out Vector4 reach), Is.Null);
                paged.Paged.Winds = new[] { VgPagedWind.Create(VgWind.SourceKey(material), used, reach) };
                paged = VgMeshSerializer.Read(VgMeshSerializer.Write(paged));

                Assert.That(VgWind.Build(paged, material, out VgWind.WindMesh stored), Is.Null, "wind of the paged data");
                Assert.That(stored.BoneCount, Is.EqualTo(full.BoneCount), "bones");
                Assert.That(stored.Prefix, Is.EqualTo(full.Prefix), "prefix");
                Assert.That(stored.Map, Is.EqualTo(full.Map), "element map");
                Assert.That(stored.Rest, Is.EqualTo(full.Rest), "rest skeleton");
                Assert.That(stored.Reach, Is.EqualTo(full.Reach), "reach");

                paged.Paged.Winds = System.Array.Empty<VgPagedWind>();
                Assert.That(VgWind.Build(paged, material, out _), Does.Contain("no wind data"), "without stored data");
            }
            finally
            {
                Object.DestroyImmediate(material);
                Object.DestroyImmediate(texture);
                if (System.IO.File.Exists(path)) System.IO.File.Delete(path);
            }
        }

        // The editor keeps the decoded wind data over a script reload. The next domain builds the same wind without the decode.
        [Test]
        public void KeptDataBuildsTheSameWind()
        {
            if (!CreateWindMaterial(out Texture2D texture, out Material material)) Assert.Ignore("no LoogaSoft/Foliage shader");
            try
            {
                VgMeshData data = BuildWindMesh();
                Assert.That(VgWind.ComputeSource(data, material, out bool[] used, out Vector4 reach), Is.Null);
                VgWind.ForgetDecodedSources();
                Assert.That(VgWind.Build(data, material, out VgWind.WindMesh first), Is.Null);
                VgWind.ForgetDecodedSources();
                int decoded = VgWind.DecodedCount;

                Assert.That(VgWind.Build(data, material, out VgWind.WindMesh kept), Is.Null);
                Assert.That(VgWind.DecodedCount, Is.EqualTo(decoded), "the kept data needs no decode");
                Assert.That(VgWind.ComputeSource(data, material, out bool[] keptUsed, out Vector4 keptReach), Is.Null);
                Assert.That(keptUsed, Is.EqualTo(used), "used elements");
                Assert.That(keptReach.Equals(reach), Is.True, "exact reach");
                Assert.That(kept.Map, Is.EqualTo(first.Map), "element map");
                Assert.That(kept.Rest, Is.EqualTo(first.Rest), "rest skeleton");

                // Another skeleton is another source.
                Color pixel = texture.GetPixel(4, 0);
                pixel.g += 0.25f;
                texture.SetPixel(4, 0, pixel);
                texture.Apply(false, false);
                VgWind.ForgetDecodedSources();
                Assert.That(VgWind.Build(data, material, out _), Is.Null);
                Assert.That(VgWind.DecodedCount, Is.EqualTo(decoded + 1), "a changed skeleton decodes again");
            }
            finally
            {
                Object.DestroyImmediate(material);
                Object.DestroyImmediate(texture);
            }
        }

        internal static bool CreateWindMaterial(out Texture2D texture, out Material material)
        {
            const int gridWidth = 8;
            texture = null;
            material = null;
            Shader shader = Shader.Find("LoogaSoft/Foliage");
            if (shader == null) return false;

            texture = new Texture2D(gridWidth, 3, TextureFormat.RGBAFloat, false, true);
            material = new Material(shader);
            var pixels = new Color[gridWidth * 3];
            for (int element = 0; element < 7; element++)
            {
                // A trunk up y with branches that lean out in x and z, so the turn axes differ by element.
                Vector3 axis = element == 0 ? Vector3.up : new Vector3(0.6f, 0.7f, (element % 3 - 1) * 0.5f).normalized;
                pixels[element] = new Color(0f, element * 0.5f, 0f, Parents[element]);
                pixels[gridWidth + element] = new Color(axis.x, axis.y, axis.z, 1f + Levels[element]);
                pixels[2 * gridWidth + element] = new Color(Levels[element], element * 0.13f, 0f, 0f);
            }
            texture.SetPixels(pixels);
            texture.Apply(false, false);
            material.EnableKeyword(VgMaterials.WindSkeletonKeyword);
            material.SetTexture("_WindSkeleton", texture);
            material.SetVector("_WindSkeletonGrid", new Vector4(gridWidth, 1f, 7f, 2f));
            material.SetVector("_WindSkeletonAngle", new Vector4(0.05f, 0.12f, 0.2f, 0.3f));
            material.SetVector("_WindSkeletonFrequency", new Vector4(1f, 1.5f, 2.2f, 3f));
            material.SetVector("_WindSkeletonParams", new Vector4(0.8f, 0.4f, 1.5f, 0f));
            material.SetVector("_WindParams", new Vector4(0.3f, 1.3f, 2f, 0f));
            material.SetVector("_WindDirection", new Vector4(1f, 0.3f, 0f, 0f));
            material.SetFloat("_WindTime", 2.7f);
            return true;
        }

        internal static VgMeshData BuildWindMesh()
        {
            const int gridWidth = 8;
            VgMeshSource source = VgMeshTests.MakeRockSource(4, 1f);
            int[] used = { 3, 4, 5 };
            for (int vertex = 0; vertex < source.Positions.Length; vertex++)
            {
                int element = used[vertex % used.Length];
                source.Uvs[1][vertex] = new Vector4((element + 0.5f) / gridWidth, 0.5f, 0f, 0f);
            }
            return VgMeshBuilder.Build(source, VgMeshRule.GetBuildSettings(false, new Vector2(gridWidth, 1f)));
        }

        // Pivots whose instance phase (dot(pivot.xz, (0.173, 0.317)), LoogaVgWind.compute) is at the given slice
        // coordinates, with a turn about y and a scale per pivot.
        private static Matrix4x4[] SlicePivots(float[] slices)
        {
            var transforms = new Matrix4x4[slices.Length];
            for (int index = 0; index < slices.Length; index++)
            {
                float x = (index % 4 - 1.5f) * 3f;
                float phase = slices[index] * (2f * Mathf.PI / VgWind.SlicesPerTurn);
                var pivot = new Vector3(x, (index / 4) * 3f, (phase - 0.173f * x) / 0.317f);
                Quaternion turn = Quaternion.Euler(0f, index * 37f, 0f);
                transforms[index] = Matrix4x4.TRS(pivot, turn, Vector3.one * (0.9f + index * 0.03f));
            }
            return transforms;
        }

        private static VgRange WindRange(VgMeshData data, Material material, VgRangeTests.StoreOwner owner,
            Matrix4x4[] transforms)
        {
            var bounds = new Bounds(transforms[0].GetPosition(), Vector3.zero);
            float scale = 0f;
            foreach (Matrix4x4 transform in transforms)
            {
                bounds.Encapsulate(transform.GetPosition());
                scale = Mathf.Max(scale, transform.lossyScale.x);
            }
            bounds.Expand(2f * data.Bounds.extents.magnitude * scale);
            return new VgRange
            {
                Mesh = data,
                Materials = new[] { material },
                CastShadows = true,
                Store = VgRangeTests.StorePlace(owner, transforms.Length),
                Count = transforms.Length,
                WorldBounds = bounds,
                MaximumScale = scale
            };
        }

        // Records the wind of a camera, then the object space positions of every vertex of the triangle clusters for
        // each slot (LoogaVgDecodeTest.compute VgWindPositions): slot index i starts at i x rest.Length. rest: the rest
        // positions (NaN for the vertices of voxel clusters, which the tests skip).
        private static Vector4[] WindPositions(VgScene scene, VgMeshData data, uint[] slots, Vector3 camera,
            float pixelsPerRadian, out Vector3[] rest)
        {
            var shader = AssetDatabase.LoadAssetAtPath<ComputeShader>(VgResolveDecodeTests.TestShaderPath);
            int kernel = shader.FindKernel("VgWindPositions");
            Assert.That(shader.IsSupported(kernel), "VgWindPositions is supported");
            int clusters = data.Clusters.Length;
            var bases = new uint[clusters];
            var restList = new List<Vector3>();
            for (int cluster = 0; cluster < clusters; cluster++)
            {
                bases[cluster] = (uint)restList.Count;
                VgCluster record = data.Clusters[cluster];
                for (int local = 0; local < record.VertexCount; local++)
                {
                    // The kernel skips voxel clusters: their vertices are not compared.
                    restList.Add(record.IsBrick ? new Vector3(float.NaN, 0f, 0f) :
                        VgMeshDecoder.Position(data, record, local));
                }
            }
            rest = restList.ToArray();
            using var baseBuffer = new GraphicsBuffer(GraphicsBuffer.Target.Structured, clusters, 4);
            using var slotBuffer = new GraphicsBuffer(GraphicsBuffer.Target.Structured, slots.Length, 4);
            using var output = new GraphicsBuffer(GraphicsBuffer.Target.Structured, rest.Length * slots.Length, 16);
            baseBuffer.SetData(bases);
            slotBuffer.SetData(slots);
            output.SetData(new Vector4[rest.Length * slots.Length]);
            using var cmd = new CommandBuffer { name = "VgWindTests" };
            scene.Wind.Record(cmd, scene, camera, pixelsPerRadian);
            cmd.SetComputeBufferParam(shader, kernel, "_VgMeshRows", scene.MeshData);
            cmd.SetComputeBufferParam(shader, kernel, "_VgMeshTableRows", scene.MeshTable);
            cmd.SetComputeIntParam(shader, "_VgTestMeshSlot", scene.GetMeshSlot(data));
            cmd.SetComputeIntParam(shader, "_VgTestVertexTotal", rest.Length);
            scene.BindInstances(cmd, shader, kernel);
            scene.Wind.Bind(cmd, shader, kernel);
            cmd.SetComputeBufferParam(shader, kernel, "_VgTestBase", baseBuffer);
            cmd.SetComputeBufferParam(shader, kernel, "_VgTestSlots", slotBuffer);
            cmd.SetComputeBufferParam(shader, kernel, "_VgTestAttributes", output);
            cmd.DispatchCompute(shader, kernel, clusters, slots.Length, 1);
            Graphics.ExecuteCommandBuffer(cmd);
            var values = new Vector4[rest.Length * slots.Length];
            output.GetData(values);
            return values;
        }

        private static uint Flags(VgScene scene, int range)
        {
            return scene.GetRangeWords(range)[2];
        }

        // The wind field globals (VegetationWindField.hlsl): a test field and the restore of the values before it.
        internal sealed class FieldGlobals
        {
            private static readonly string[] Vectors =
            {
                "_LoogaFieldDirection", "_LoogaFieldGust", "_LoogaFieldWave", "_LoogaFieldPreviousDirection",
                "_LoogaFieldPreviousGust", "_LoogaFieldPreviousWave"
            };
            private readonly Vector4[] _vectors = new Vector4[Vectors.Length];
            // VegetationWindField sets the volume count as an integer. VegetationInteractor sets the interaction count
            // as an int.
            private readonly int _volumes = Shader.GetGlobalInteger("_LoogaFieldVolumeCount");
            private readonly int _interactions = Shader.GetGlobalInt("_LoogaInteractionCount");

            public FieldGlobals()
            {
                for (int index = 0; index < Vectors.Length; index++)
                {
                    _vectors[index] = Shader.GetGlobalVector(Vectors[index]);
                }
            }

            // A world wind along (1, 0, 0.5) at strength 0.8 without gust noise, with a lean of 0.3, no wind volumes
            // and no interaction.
            public void SetTestField()
            {
                foreach (string frame in new[] { "", "Previous" })
                {
                    Shader.SetGlobalVector($"_LoogaField{frame}Direction", new Vector4(1f, 0f, 0.5f, 1f));
                    Shader.SetGlobalVector($"_LoogaField{frame}Gust", new Vector4(0.8f, 0f, 0f, 0f));
                    Shader.SetGlobalVector($"_LoogaField{frame}Wave", new Vector4(1f, 0.3f, 0f, 0f));
                }
                Shader.SetGlobalInteger("_LoogaFieldVolumeCount", 0);
                Shader.SetGlobalInt("_LoogaInteractionCount", 0);
            }

            public void Restore()
            {
                for (int index = 0; index < Vectors.Length; index++)
                {
                    Shader.SetGlobalVector(Vectors[index], _vectors[index]);
                }
                Shader.SetGlobalInteger("_LoogaFieldVolumeCount", _volumes);
                Shader.SetGlobalInt("_LoogaInteractionCount", _interactions);
            }
        }
        #endregion

        private static VgInstance Instance(VgMeshData data, Material material, Vector3 position)
        {
            return new VgInstance
            {
                Mesh = data,
                LocalToWorld = Matrix4x4.Translate(position),
                Materials = new[] { material },
                CastShadows = true
            };
        }

        private static bool Dynamic(VgScene scene, int handle)
        {
            return (scene.GetRecord(handle)[26] & VgScene.WindDynamicFlag) != 0;
        }

        // The ancestor of an element at a cut level (the element itself at or above the cut).
        private static int Ancestor(int element, int cut)
        {
            while (Levels[element] > cut) element = Parents[element];
            return element;
        }
    }
}
