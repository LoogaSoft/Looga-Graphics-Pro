using System;
using System.Collections.Generic;
using System.Linq;
using LoogaSoft.Instancing;
using NUnit.Framework;
using UnityEditor;
using UnityEngine;
using UnityEngine.Experimental.Rendering;
using UnityEngine.Rendering;
using Object = UnityEngine.Object;

namespace LoogaSoft.VirtualGeometry.Tests
{
    // Instance ranges (VgScene.AddRange): GPU-written instances read from the shared instance store. A range must draw
    // like the same instances added one by one, and a released range, an inactive slot or a slot past the range count
    // must draw nothing.
    public sealed class VgRangeTests
    {
        private const int Size = 256;
        private const int Columns = 4;
        private const int Rows = 3;
        private const int Count = Columns * Rows;
        // Generation 1, active (LoogaInstanceWrite.compute WriteRanges).
        private const int ActiveState = 3;

        internal sealed class StoreOwner : IInstanceStoreOwner
        {
            public int Data;
            public int Slots;

            public void Relocated(int data, int slots)
            {
                Data = data;
                Slots = slots;
            }
        }

        private Material _material;
        private GameObject _cameraObject;
        private Camera _camera;
        private RenderTexture _visibility;
        private RenderTexture _depth;
        private readonly List<StoreOwner> _owners = new();

        [SetUp]
        public void Create()
        {
            _material = new Material(Shader.Find(VgSceneTests.TestShaderName));
            _cameraObject = new GameObject("VgRangeTests camera") { hideFlags = HideFlags.HideAndDontSave };
            _camera = _cameraObject.AddComponent<Camera>();
            _camera.enabled = false;
            _camera.fieldOfView = 60f;
            _camera.aspect = 1f;
            _camera.nearClipPlane = 0.1f;
            _camera.farClipPlane = 1000f;
            _camera.transform.SetPositionAndRotation(new Vector3(0f, 0f, -14f), Quaternion.identity);
            _visibility = new RenderTexture(Size, Size, GraphicsFormat.R32G32_UInt, GraphicsFormat.None);
            _depth = new RenderTexture(Size, Size, GraphicsFormat.None, GraphicsFormat.D32_SFloat);
        }

        [TearDown]
        public void Destroy()
        {
            foreach (StoreOwner owner in _owners)
            {
                InstanceStore.Free(owner);
            }
            _owners.Clear();
            Object.DestroyImmediate(_material);
            Object.DestroyImmediate(_cameraObject);
            _visibility.Release();
            _depth.Release();
            Object.DestroyImmediate(_visibility);
            Object.DestroyImmediate(_depth);
        }

        #region Tests
        // The ranges of one patch give one changed area. Other patches and other shadow ends stay apart.
        [Test]
        public void ReportsOfOnePatchMerge()
        {
            var reports = new List<(Bounds Bounds, float End)>();
            var all = new List<(Bounds Bounds, float End)>();
            for (int patch = 0; patch < 20; patch++)
            {
                for (int kind = 0; kind < 12; kind++)
                {
                    var center = new Vector3(37f * patch, 0.5f * (kind % 6), 0.1f * (kind % 6));
                    all.Add((new Bounds(center, new Vector3(37f + kind % 6, 3f + kind, 37f + kind % 6)), float.PositiveInfinity));
                }
                all.Add((new Bounds(new Vector3(37f * patch, 0f, 0f), new Vector3(46f, 2f, 46f)), 270f));
            }
            reports.AddRange(all);
            VgScene.MergePlantReports(reports);

            Assert.That(reports.Count, Is.EqualTo(40));
            foreach ((Bounds bounds, float end) in all)
            {
                Assert.That(reports.Exists(report => report.End == end && report.Bounds.Contains(bounds.min + Vector3.one * 0.01f) &&
                    report.Bounds.Contains(bounds.max - Vector3.one * 0.01f)));
            }
            foreach ((Bounds bounds, float _) in reports)
            {
                Assert.That(bounds.size.x, Is.LessThan(48f));
            }
        }

        [Test]
        public void ARangeOfAMeshThatCannotUploadDoesNotWait()
        {
            VgMeshData good = VgSceneTests.MakeMesh(2, 1f);
            VgMeshData broken = VgSceneTests.MakeMesh(3, 1.5f);
            broken.Clusters[^1].TriangleStart = VgSceneTests.WrongStart;
            var transforms = new[] { Matrix4x4.identity, Matrix4x4.Translate(Vector3.right) };
            StoreOwner owner = AllocateStore(transforms);
            _owners.Add(owner);
            using var scene = new VgScene { ChangeSink = null };
            int bad = scene.AddRange(Range(broken, owner, transforms, transforms.Length));
            int other = scene.AddRange(Range(good, owner, transforms, transforms.Length));
            using (var log = new VgExpectedLog(LogType.Error, "a mesh cannot upload.*" + _material.name))
            {
                scene.Flush();
                log.AssertLogged();
            }
            Assert.That(scene.IsRangeMeshResident(bad), Is.False);
            Assert.That(scene.IsRangeMeshResident(other), Is.True);
            scene.Flush();
            Assert.That(scene.LastFlushRanges, Is.Zero, "the range does not wait for its mesh");
            scene.RemoveRange(bad);
            Assert.DoesNotThrow(scene.Flush);
        }

        [Test]
        public void ARangeDrawsLikeTheSameInstances()
        {
            VgMeshData mesh = VgSceneTests.MakeMesh(3, 1f);
            Matrix4x4[] transforms = Transforms();

            using var instances = new VgScene { ChangeSink = null, MeshUploadBytesPerFrame = int.MaxValue };
            var handles = new int[Count];
            for (int index = 0; index < Count; index++)
            {
                handles[index] = instances.Add(new VgInstance
                {
                    Mesh = mesh, LocalToWorld = transforms[index], Materials = new[] { _material }
                });
            }
            instances.Flush();
            Draw(instances, slot => Array.IndexOf(handles, (int)slot), out HashSet<(int, int)> expected,
                out ulong[] expectedImage, out VgViewStatistics expectedStatistics);
            Assert.That(expectedStatistics.VisibleInstances, Is.EqualTo(Count), "all instances are in the view");

            var reports = new List<Bounds>();
            using var ranges = new VgScene { ChangeSink = reports.Add, MeshUploadBytesPerFrame = int.MaxValue };
            StoreOwner owner = WriteStore(transforms);
            int range = ranges.AddRange(Range(mesh, owner, transforms, Count));
            ranges.Flush();
            Assert.That(ranges.IsRangeMeshResident(range), "the mesh is resident");
            Assert.That(reports, Has.Count.EqualTo(1), "a shadow-casting range reports its bounds when it draws");
            Draw(ranges, RangeIndex(ranges, range), out HashSet<(int, int)> actual, out ulong[] actualImage,
                out VgViewStatistics actualStatistics);

            Assert.That(actualStatistics.VisibleInstances, Is.EqualTo(Count), "visible range instances");
            Assert.That(actual, Is.EquivalentTo(expected), "the range selects the clusters of the instances");
            CompareImages(expectedImage, actualImage, "range");
        }

        [Test]
        public void InactiveSlotsAndTheCountLimitTheRange()
        {
            VgMeshData mesh = VgSceneTests.MakeMesh(3, 1f);
            Matrix4x4[] transforms = Transforms();
            using var scene = new VgScene { ChangeSink = null, MeshUploadBytesPerFrame = int.MaxValue };
            StoreOwner owner = WriteStore(transforms);
            int range = scene.AddRange(Range(mesh, owner, transforms, Count));
            scene.Flush();

            // A slot state of 0 is an inactive slot (a released or unwritten instance).
            InstanceStore.SlotStates.SetData(new[] { Vector2Int.zero }, 0, owner.Slots + 3, 1);
            Draw(scene, RangeIndex(scene, range), out HashSet<(int, int)> selection, out _,
                out VgViewStatistics statistics);
            Assert.That(statistics.VisibleInstances, Is.EqualTo(Count - 1), "the inactive slot is culled");
            Assert.That(Indices(selection), Has.No.Member(3), "the inactive slot selects nothing");

            scene.SetRangeCount(range, 6);
            scene.Flush();
            Draw(scene, RangeIndex(scene, range), out selection, out _, out statistics);
            Assert.That(statistics.VisibleInstances, Is.EqualTo(5), "the first six slots without the inactive one");
            Assert.That(Indices(selection), Is.EquivalentTo(new[] { 0, 1, 2, 4, 5 }), "the slots under the count");
        }

        // The camera leaves its place behind a rock: the ranges, the instance chunks and the instances that the pyramid of the
        // last picture hides must draw in the post pass. The range has more slots than one entry of the visible ranges.
        [Test]
        public void ThePostPassFindsWhatTheLastPictureHid()
        {
            VgMeshData mesh = VgSceneTests.MakeMesh(3, 0.1f);
            var random = new System.Random(3);
            Matrix4x4 Place() => Matrix4x4.Translate(new Vector3((float)random.NextDouble() * 16f - 8f,
                (float)random.NextDouble() * 16f - 8f, 15f + (float)random.NextDouble() * 15f));
            Matrix4x4[] transforms = Enumerable.Range(0, 200).Select(_ => Place()).ToArray();
            using var scene = new VgScene { ChangeSink = null, MeshUploadBytesPerFrame = int.MaxValue };
            StoreOwner owner = WriteStore(transforms);
            scene.AddRange(Range(mesh, owner, transforms, transforms.Length));
            scene.Add(Instance(mesh, Matrix4x4.Scale(Vector3.one * 12f)));
            for (int index = 0; index < 300; index++) scene.Add(Instance(mesh, Place()));
            scene.Flush();

            using var renderer = new VgCameraRenderer(scene);
            if (!renderer.IsSupported) Assert.Ignore("virtual geometry is not supported on this device");

            Pose from = new(new Vector3(0f, 0f, -30f), Quaternion.identity);
            var place = new Vector3(45f, 0f, 22f);
            Pose to = new(place, Quaternion.LookRotation(new Vector3(0f, 0f, 22f) - place));
            var (covered, missing, selected) = ComparePostPass(renderer, _camera, from, to, Size, Size);
            Assert.That(covered, Is.GreaterThan(Size * Size / 50), "the instances cover the view");
            Assert.That(selected, Is.GreaterThan(50), "the post pass selects from the instances that were hidden");
            Assert.That(missing, Is.Zero, "pixels without the geometry that a view without occlusion draws");
        }

        /// <summary>
        /// Draws a camera at one pose, then at another pose with the pyramid of the first, and compares the depth with a picture
        /// without occlusion. Also for a live scene. Covered: the pixels with geometry. Missing: the pixels where the picture with
        /// occlusion is empty or farther. Selected: the instances of the post pass.
        /// </summary>
        public static (int Covered, int Missing, int Selected) ComparePostPass(VgCameraRenderer renderer, Camera camera, Pose from,
            Pose to, int width, int height)
        {
            bool previousOcclusion = renderer.Occlusion;
            bool previousBuffer = renderer.UseVisibilityBuffer;
            var visibility = new RenderTexture(width, height, GraphicsFormat.R32G32_UInt, GraphicsFormat.None);
            var depth = new RenderTexture(width, height, GraphicsFormat.None, GraphicsFormat.D32_SFloat);
            try
            {
                renderer.UseVisibilityBuffer = false;
                ulong[] Draw(Pose pose, bool occlusion, out VgViewStatistics statistics)
                {
                    camera.transform.SetPositionAndRotation(pose.position, pose.rotation);
                    renderer.Occlusion = occlusion;
                    using var cmd = new CommandBuffer { name = "VgRangeTests post pass" };
                    renderer.RecordStandalone(cmd, camera, width, height, visibility, depth, VgStandaloneSteps.All);
                    Graphics.ExecuteCommandBuffer(cmd);
                    AsyncGPUReadback.WaitAllRequests();
                    renderer.TryGetStatistics(camera, out statistics);
                    return ReadVisibility(visibility);
                }

                // The lists grow to the need of the view without occlusion.
                ulong[] expected;
                VgViewStatistics statistics;
                int attempt = 0;
                do expected = Draw(to, false, out statistics);
                while (statistics.Overflow && ++attempt < 8);
                Draw(from, true, out _);
                Draw(from, true, out _);
                ulong[] actual = Draw(to, true, out statistics);
                int covered = 0;
                int missing = 0;
                for (int pixel = 0; pixel < expected.Length; pixel++)
                {
                    if ((uint)expected[pixel] == 0u) continue;

                    covered++;
                    // Reversed depth: a smaller value is farther.
                    float near = BitConverter.Int32BitsToSingle((int)(expected[pixel] >> 32));
                    float seen = BitConverter.Int32BitsToSingle((int)(actual[pixel] >> 32));
                    if ((uint)actual[pixel] == 0u || seen < near * (1f - 1e-5f)) missing++;
                }
                return (covered, missing, statistics.DeferredInstances);
            }
            finally
            {
                renderer.Occlusion = previousOcclusion;
                renderer.UseVisibilityBuffer = previousBuffer;
                visibility.Release();
                depth.Release();
                Object.DestroyImmediate(visibility);
                Object.DestroyImmediate(depth);
            }
        }

        [Test]
        public void ARangeFollowsItsStoreAndARemovedRangeDrawsNothing()
        {
            VgMeshData mesh = VgSceneTests.MakeMesh(3, 1f);
            Matrix4x4[] transforms = Transforms();
            var reports = new List<Bounds>();
            using var scene = new VgScene { ChangeSink = reports.Add, MeshUploadBytesPerFrame = int.MaxValue };
            StoreOwner first = WriteStore(transforms);
            int range = scene.AddRange(Range(mesh, first, transforms, Count));
            scene.Flush();
            Draw(scene, RangeIndex(scene, range), out HashSet<(int, int)> expected, out ulong[] expectedImage, out _);

            // A new place, as after a store compaction: the old block holds other data now.
            StoreOwner second = WriteStore(transforms);
            scene.SetRangeStore(range, Range(mesh, second, transforms, Count).Store);
            WriteMatrices(first, Transforms(Matrix4x4.Translate(new Vector3(0f, 50f, 0f))));
            Draw(scene, RangeIndex(scene, range), out HashSet<(int, int)> moved, out ulong[] movedImage, out _);
            Assert.That(moved, Is.EquivalentTo(expected), "the range reads its new place at once");
            CompareImages(expectedImage, movedImage, "moved range");

            reports.Clear();
            scene.MarkRangeChanged(range);
            scene.Flush();
            Assert.That(reports, Has.Count.EqualTo(1), "a GPU write reports the range bounds");

            reports.Clear();
            scene.RemoveRange(range);
            scene.Flush();
            Assert.That(reports, Has.Count.EqualTo(1), "a removed range reports its bounds");
            Assert.That(scene.IsEmpty, "no range is left");
            Assert.That(scene.MeshCount, Is.Zero, "the mesh left the pool");
            Draw(scene, slot => -1, out HashSet<(int, int)> none, out ulong[] image, out VgViewStatistics statistics);
            Assert.That(statistics.VisibleInstances, Is.Zero, "a removed range has no visible instance");
            Assert.That(none, Is.Empty, "a removed range selects nothing");
            Assert.That(Coverage(image), Is.Zero, "a removed range draws no pixel");
        }

        // The camera view rules of a range (VgRangeView) cull like the mesh path of Looga Instancing: past the view
        // distance, and by the stable fraction of each slot in the thinning and the fade band. Without rules every slot
        // draws.
        [Test]
        public void ViewRulesCullLikeTheMeshPath()
        {
            VgMeshData mesh = VgSceneTests.MakeMesh(3, 1f);
            // (x, z, stable fraction). The camera is at z = -14. View distance 100, fade 20, thinning from 40 m to 0.25.
            (float X, float Z, float Fraction)[] slots =
            {
                (0f, 6f, 0.9f),   // 20 m: before the thinning, kept.
                (0f, 56f, 0.3f),  // 70 m: thinning admits 0.625, kept.
                (4f, 56f, 0.9f),  // 70 m: thinned.
                (0f, 76f, 0.1f),  // 90 m: thinning admits 0.375, the fade about 0.58, kept.
                (4f, 76f, 0.5f),  // 90 m: thinned.
                (0f, 126f, 0f)    // 140 m: past the view distance.
            };
            var transforms = new Matrix4x4[slots.Length];
            for (int index = 0; index < slots.Length; index++)
            {
                transforms[index] = Matrix4x4.Translate(new Vector3(slots[index].X, 0f, slots[index].Z));
            }
            using var scene = new VgScene { ChangeSink = null, MeshUploadBytesPerFrame = int.MaxValue };
            StoreOwner owner = WriteStore(transforms);
            var states = new Vector2Int[slots.Length];
            for (int index = 0; index < slots.Length; index++)
            {
                states[index] = new Vector2Int(ActiveState, (int)(slots[index].Fraction * 16777216f));
            }
            InstanceStore.SlotStates.SetData(states, 0, owner.Slots, states.Length);
            VgRange range = Range(mesh, owner, transforms, slots.Length);
            range.View = new VgRangeView
            {
                Distance = 100f, FadeDistance = 20f, FalloffDistance = 40f, FarDensity = 0.25f, Density = 1f
            };
            int handle = scene.AddRange(range);
            scene.Flush();
            Draw(scene, RangeIndex(scene, handle), out HashSet<(int, int)> selection, out _,
                out VgViewStatistics statistics);
            Assert.That(statistics.VisibleInstances, Is.EqualTo(3), "visible slots with the view rules");
            Assert.That(Indices(selection), Is.EquivalentTo(new[] { 0, 1, 3 }), "the slots that the rules keep");

            scene.RemoveRange(handle);
            range.View = default;
            handle = scene.AddRange(range);
            scene.Flush();
            Draw(scene, RangeIndex(scene, handle), out selection, out _, out statistics);
            Assert.That(statistics.VisibleInstances, Is.EqualTo(slots.Length), "every slot draws without rules");
        }

        // A range with a shadow distance casts only while a camera is near its bounds. It starts without shadows, and
        // each change of its caster state reports its bounds, so the cached shadow pages under it refill.
        [Test]
        public void ShadowDistanceSwitchesTheRangeCasterWithReports()
        {
            VgMeshData mesh = VgSceneTests.MakeMesh(3, 1f);
            Matrix4x4[] transforms = Transforms();
            var reports = new List<Bounds>();
            using var scene = new VgScene { ChangeSink = reports.Add, MeshUploadBytesPerFrame = int.MaxValue };
            StoreOwner owner = WriteStore(transforms);
            VgRange range = Range(mesh, owner, transforms, Count);
            range.View = new VgRangeView { ShadowDistance = 30f };
            int handle = scene.AddRange(range);
            scene.Flush();
            Assert.That(reports, Is.Empty, "a range starts without shadows until a camera is near");
            Assert.That(scene.GetRangeWords(handle)[2] & VgScene.CastShadowsFlag, Is.Zero, "no caster flag at the start");

            scene.UpdateRangeShadows(new Vector3(0f, 0f, -20f), 10);
            scene.Flush();
            Assert.That(scene.GetRangeWords(handle)[2] & VgScene.CastShadowsFlag, Is.Not.Zero, "a near camera: it casts");
            Assert.That(reports, Has.Count.EqualTo(1), "starting to cast reports the bounds");

            reports.Clear();
            scene.UpdateRangeShadows(new Vector3(0f, 0f, -500f), 11);
            Assert.That(scene.GetRangeWords(handle)[2] & VgScene.CastShadowsFlag, Is.Not.Zero, "the last frame still counts");
            scene.UpdateRangeShadows(new Vector3(0f, 0f, -500f), 12);
            scene.Flush();
            Assert.That(scene.GetRangeWords(handle)[2] & VgScene.CastShadowsFlag, Is.Zero, "a far camera: no shadows");
            Assert.That(reports, Has.Count.EqualTo(1), "stopping to cast reports the bounds");
        }

        // A new shadow distance applies to a live range: a range near the camera keeps its shadows, a far one loses them with the
        // next test, and a range without a limit casts again.
        [Test]
        public void ALiveRangeTakesANewShadowDistance()
        {
            VgMeshData mesh = VgSceneTests.MakeMesh(3, 1f);
            Matrix4x4[] transforms = Transforms();
            var reports = new List<Bounds>();
            using var scene = new VgScene { ChangeSink = reports.Add, MeshUploadBytesPerFrame = int.MaxValue };
            StoreOwner owner = WriteStore(transforms);
            int handle = scene.AddRange(Range(mesh, owner, transforms, Count));
            scene.Flush();
            bool Casts() => (scene.GetRangeWords(handle)[2] & VgScene.CastShadowsFlag) != 0;
            Assert.That(Casts(), Is.True, "no limit at the start");

            reports.Clear();
            int version = scene.GeometryVersion;
            scene.SetRangeShadowDistance(handle, 30f);
            scene.UpdateRangeShadows(new Vector3(0f, 0f, -20f), 10);
            scene.Flush();
            Assert.That(Casts(), Is.True, "a near camera: it still casts");
            Assert.That(reports, Is.Not.Empty, "the shadow pages refill");
            Assert.That(scene.GeometryVersion, Is.GreaterThan(version), "the sun rays search again");

            scene.UpdateRangeShadows(new Vector3(0f, 0f, -500f), 12);
            Assert.That(Casts(), Is.False, "a far camera: no shadows");
            scene.SetRangeShadowDistance(handle, 0f);
            scene.Flush();
            Assert.That(Casts(), Is.True, "without a limit it casts at each distance");
        }

        [Test]
        public void StoredShadowFadesAheadOfTheCameraMoveLess()
        {
            VgMeshData mesh = VgSceneTests.MakeMesh(3, 1f);
            Matrix4x4[] transforms = Transforms();
            using var scene = new VgScene { ChangeSink = _ => { }, MeshUploadBytesPerFrame = int.MaxValue };
            StoreOwner owner = WriteStore(transforms);
            VgRange range = Range(mesh, owner, transforms, Count);
            range.View = new VgRangeView { Distance = 160f, FadeDistance = 40f, FarDensity = 1f, Density = 1f };
            scene.AddRange(range);
            scene.Flush();

            int WalkMoves(float from, float to, float lead)
            {
                int moves = 0;
                for (int step = 0; step <= 400; step++)
                {
                    var camera = new Vector3(0f, 0f, -Mathf.Lerp(from, to, step / 400f));
                    scene.UpdateStoredFades(camera, true, false, 0.5f, lead);
                    if (step > 0) moves += scene.LastStoredFadeCells;
                    scene.UpdateShadowSplits(camera, true, 0.5f, 40f);
                }
                return moves;
            }

            int closer = WalkMoves(260f, 60f, 0f);
            Assert.That(closer, Is.GreaterThan(4), "no lead: the pages draw again in small steps");
            Assert.That(WalkMoves(60f, 260f, 0f), Is.GreaterThan(4), "no lead: also when the camera moves away");
            Assert.That(WalkMoves(260f, 60f, 24f), Is.InRange(1, closer / 2), "a lead: fewer steps");
            Assert.That(WalkMoves(60f, 260f, 24f), Is.Zero, "a lead: no step when the camera moves away");
            Assert.That(WalkMoves(260f, 60f, float.PositiveInfinity), Is.Zero, "no steps at all");
        }

        // A camera walks past a patch in the wind dynamic set. Each slot that changes between the cached pages and the dynamic
        // views (LoogaVgCull.compute ShadowSplitPart) is in a reported area, at the latest one update before it is back in the
        // pages, and the areas are much smaller than the whole patch each time.
        [Test]
        public void MovingSplitsReportOnlyTheRingOfChangedSlots()
        {
            const float wind = 20f;
            const float reach = 0.3f;
            const float scale = 0.05f;
            VgMeshData mesh = VgSceneTests.MakeMesh(3, 1f);
            var transforms = new Matrix4x4[196];
            for (int index = 0; index < transforms.Length; index++)
            {
                // A slope with small bumps, as plants on a hill.
                var position = new Vector3(index % 14 * 3f, index / 14 * 0.3f - 2f + Mathf.Sin(index) * 0.3f, index / 14 * 3f);
                transforms[index] = Matrix4x4.TRS(position, Quaternion.identity, Vector3.one * scale);
            }
            using var scene = new VgScene { ChangeSink = _ => { }, MeshUploadBytesPerFrame = int.MaxValue };
            StoreOwner owner = WriteStore(transforms);
            VgRange range = Range(mesh, owner, transforms, transforms.Length);
            range.MaximumScale = scale;
            range.WorldBounds = new Bounds(new Vector3(19.5f, 0f, 19.5f), new Vector3(41f, 6f, 41f));
            int handle = scene.AddRange(range);
            scene.Flush();
            Vector4 sphere = mesh.Sphere;
            var center = new Vector3(sphere.x, sphere.y, sphere.z);
            float radius = sphere.w * scale;

            // The slots in the cached pages now, as the shader decides.
            bool[] Cached()
            {
                uint[] words = scene.GetRangeWords(handle).ToArray();
                var cached = new bool[transforms.Length];
                bool split = words[27] >> 16 == 2;
                bool dynamic = (words[2] & VgScene.WindDynamicFlag) != 0;
                var offset = new Vector3(Mathf.HalfToFloat((ushort)(words[26] & 0xFFFF)), Mathf.HalfToFloat((ushort)(words[26] >> 16)),
                    Mathf.HalfToFloat((ushort)(words[27] & 0xFFFF)));
                for (int slot = 0; slot < cached.Length; slot++)
                {
                    float distance = Vector3.Distance(transforms[slot].MultiplyPoint3x4(center), range.WorldBounds.center + offset);
                    cached[slot] = split ? distance - radius >= wind + VgScene.ShadowSplitMargin : !dynamic;
                }
                return cached;
            }

            float Walk(bool rings, bool knowHeights, out int changes)
            {
                bool before = VgCameraRenderer.ShadowRingRedraws;
                VgCameraRenderer.ShadowRingRedraws = rings;
                try
                {
                    changes = 0;
                    float volume = 0f;
                    bool inSet = false;
                    var last = new List<Bounds>();
                    scene.UpdateShadowSplits(new Vector3(-80f, 1f, 12f), true, 0.5f, wind);
                    if (knowHeights)
                    {
                        scene.UpdateShadowSplits(new Vector3(-20f, 1f, 12f), true, 0.5f, wind);
                        scene.Flush();
                        AsyncGPUReadback.WaitAllRequests();
                        Assert.That(scene.KnownHeightRanges, Is.EqualTo(1));
                        scene.UpdateShadowSplits(new Vector3(-80f, 1f, 12f), true, 0.5f, wind);
                    }
                    bool[] cached = Cached();
                    for (int step = 0; step < 500; step++)
                    {
                        var camera = new Vector3(-80f + step * 0.4f, 1f, 12f);
                        long region = InstanceShadowSplits.StaticCasterRegionRevision;
                        float near = Mathf.Sqrt(range.WorldBounds.SqrDistance(camera));
                        bool wanted = near <= wind * (inSet ? 1.25f : 1f);
                        if (wanted != inSet)
                        {
                            inSet = wanted;
                            scene.SetRangeWind(handle, wanted ? new VgWind.RangeWind(0, 0, reach, 0, true) : VgWind.RangeWind.None, step);
                        }
                        scene.StepWindLeaves(step);
                        scene.UpdateShadowSplits(camera, true, 0.5f, wind);
                        scene.Flush();
                        var reports = new List<Bounds>();
                        for (; region < InstanceShadowSplits.StaticCasterRegionRevision; region++)
                        {
                            Assert.That(InstanceShadowSplits.TryGetStaticCasterRegion(region, out Bounds bounds));
                            reports.Add(bounds);
                        }
                        volume += CoveredVolume(reports);
                        bool[] now = Cached();
                        for (int slot = 0; rings && slot < now.Length; slot++)
                        {
                            if (now[slot] == cached[slot]) continue;

                            changes++;
                            var box = new Bounds(transforms[slot].MultiplyPoint3x4(center), Vector3.one * 2f * (radius + reach * scale));
                            bool Covers(Bounds report) => report.Contains(box.min + Vector3.one * 0.01f) && report.Contains(box.max - Vector3.one * 0.01f) ||
                                CoversTogether(box, last) || CoversTogether(box, reports);
                            Assert.That(last.Exists(Covers) || reports.Exists(Covers), $"step {step}, slot {slot}, cached {now[slot]}");
                        }
                        cached = now;
                        last = reports;
                    }
                    Assert.That(cached, Has.All.True, "the camera is away: every slot is back in the pages");
                    return volume;
                }
                finally
                {
                    VgCameraRenderer.ShadowRingRedraws = before;
                }
            }

            float whole = Walk(false, false, out _);
            float ring = Walk(true, false, out int changed);
            float heights = Walk(true, true, out _);
            Assert.That(changed, Is.GreaterThan(transforms.Length), "slots start and stop to move");
            Assert.That(ring, Is.LessThan(0.6f * whole), $"ring {ring:F0} m3, whole patches {whole:F0} m3");
            Assert.That(heights, Is.LessThan(0.6f * ring), $"known heights {heights:F0} m3, ring {ring:F0} m3");
            Debug.Log($"Split rings: known heights {heights:F0} m3, {ring:F0} m3, whole patches {whole:F0} m3, {changed} slot changes.");
        }

        // The volume of the test patch in the reports, in cubic meters.
        private static float CoveredVolume(List<Bounds> reports)
        {
            if (reports.Count == 0) return 0f;

            int covered = 0;
            for (int z = -4; z < 88; z++)
            {
                for (int x = -4; x < 88; x++)
                {
                    for (int y = -3; y < 3; y++)
                    {
                        var point = new Vector3(0.25f + 0.5f * x, 0.5f + y, 0.25f + 0.5f * z);
                        if (reports.Exists(report => report.Contains(point))) covered++;
                    }
                }
            }
            return 0.25f * covered;
        }

        // True when the reports together cover the box in x and z (a grid of points).
        private static bool CoversTogether(Bounds box, List<Bounds> reports)
        {
            for (int point = 0; point < 25; point++)
            {
                var position = new Vector3(Mathf.Lerp(box.min.x, box.max.x, 0.01f + 0.98f * (point % 5) / 4f), box.center.y,
                    Mathf.Lerp(box.min.z, box.max.z, 0.01f + 0.98f * (point / 5) / 4f));
                if (!reports.Exists(report => report.Contains(position))) return false;
            }
            return true;
        }
        #endregion

        #region Store
        private static Matrix4x4[] Transforms(Matrix4x4 offset = default)
        {
            if (offset == default) offset = Matrix4x4.identity;
            var transforms = new Matrix4x4[Count];
            for (int index = 0; index < Count; index++)
            {
                int column = index % Columns;
                int row = index / Columns;
                var position = new Vector3((column - (Columns - 1) * 0.5f) * 3f, (row - (Rows - 1) * 0.5f) * 3f, 0f);
                var rotation = Quaternion.Euler(index * 17f, index * 41f, index * 7f);
                transforms[index] = offset * Matrix4x4.TRS(position, rotation, Vector3.one * (0.8f + index * 0.05f));
            }
            return transforms;
        }

        private StoreOwner WriteStore(Matrix4x4[] transforms)
        {
            StoreOwner owner = AllocateStore(transforms);
            _owners.Add(owner);
            return owner;
        }

        // A store block with the object-to-world matrices, then the world-to-object matrices, and active slot states. The
        // caller frees it (InstanceStore.Free). VgWindTests uses it too.
        internal static StoreOwner AllocateStore(Matrix4x4[] transforms)
        {
            var owner = new StoreOwner();
            InstanceStore.Allocate(owner, transforms.Length * 24, transforms.Length, out owner.Data, out owner.Slots);
            WriteMatrices(owner, transforms);
            var states = new Vector2Int[transforms.Length];
            Array.Fill(states, new Vector2Int(ActiveState, 0));
            InstanceStore.SlotStates.SetData(states, 0, owner.Slots, states.Length);
            return owner;
        }

        // The store place of a block of AllocateStore.
        internal static VgRangeStore StorePlace(StoreOwner owner, int count)
        {
            return new VgRangeStore
            {
                ObjectToWorldAddress = owner.Data * 4,
                WorldToObjectAddress = (owner.Data + count * 12) * 4,
                FirstSlotState = owner.Slots
            };
        }

        // The store keeps the four columns of three rows of each matrix (LoogaInstanceWrite.compute StoreMatrix).
        private static void WriteMatrices(StoreOwner owner, Matrix4x4[] transforms)
        {
            var words = new float[transforms.Length * 24];
            for (int index = 0; index < transforms.Length; index++)
            {
                WriteMatrix(words, index * 12, transforms[index]);
                WriteMatrix(words, (transforms.Length + index) * 12, transforms[index].inverse);
            }
            InstanceStore.Data.SetData(words, 0, owner.Data, words.Length);
        }

        private static void WriteMatrix(float[] words, int start, Matrix4x4 matrix)
        {
            for (int column = 0; column < 4; column++)
            {
                for (int row = 0; row < 3; row++)
                {
                    words[start + column * 3 + row] = matrix[row, column];
                }
            }
        }

        private VgInstance Instance(VgMeshData mesh, Matrix4x4 matrix)
        {
            return new VgInstance { Mesh = mesh, LocalToWorld = matrix, Materials = new[] { _material } };
        }

        private VgRange Range(VgMeshData mesh, StoreOwner owner, Matrix4x4[] transforms, int count)
        {
            Bounds bounds = default;
            for (int index = 0; index < transforms.Length; index++)
            {
                var point = new Bounds(transforms[index].GetPosition(), Vector3.zero);
                if (index == 0) bounds = point;
                else bounds.Encapsulate(point);
            }
            bounds.Expand(2f * mesh.Bounds.extents.magnitude * 1.5f);
            return new VgRange
            {
                Mesh = mesh,
                Materials = new[] { _material },
                CastShadows = true,
                Store = StorePlace(owner, transforms.Length),
                Count = count,
                WorldBounds = bounds
            };
        }
        #endregion

        #region Drawing
        private static Func<uint, int> RangeIndex(VgScene scene, int range)
        {
            int first = VgScene.RangeSlotBase + scene.GetRangeFirstSlot(range);
            return slot => (int)slot - first;
        }

        private static IEnumerable<int> Indices(HashSet<(int Index, int Cluster)> selection)
        {
            var indices = new SortedSet<int>();
            foreach ((int index, _) in selection)
            {
                indices.Add(index);
            }
            return indices;
        }

        // The main selection of the view as (instance index, cluster) pairs, and the visibility values of the main pass
        // rasters (low word id, high word depth bits).
        private void Draw(VgScene scene, Func<uint, int> indexOfSlot, out HashSet<(int, int)> selection,
            out ulong[] image, out VgViewStatistics statistics)
        {
            using var renderer = new VgCameraRenderer(scene);
            if (!renderer.IsSupported) Assert.Ignore("virtual geometry is not supported on this device");

            renderer.UseVisibilityBuffer = false;
            renderer.Occlusion = false;
            VgView view;
            for (int attempt = 0; ; attempt++)
            {
                using var cmd = new CommandBuffer { name = "VgRangeTests" };
                renderer.RecordStandalone(cmd, _camera, Size, Size, _visibility, _depth,
                    VgStandaloneSteps.MainSelection | VgStandaloneSteps.ClearTargets | VgStandaloneSteps.RasterClear |
                    VgStandaloneSteps.HardwareBins | VgStandaloneSteps.SoftwareRaster | VgStandaloneSteps.Merge);
                Graphics.ExecuteCommandBuffer(cmd);
                AsyncGPUReadback.WaitAllRequests();
                Assert.That(renderer.TryGetView(_camera, out view), "the view");
                Assert.That(renderer.TryGetStatistics(_camera, out statistics), "the statistics");
                if (!statistics.Overflow) break;

                Assert.That(attempt, Is.LessThan(8), "the lists grow to the need of the view");
            }
            var arguments = new uint[view.DrawArguments.count];
            view.DrawArguments.GetData(arguments);
            var visible = new uint[renderer.Visible.count];
            renderer.Visible.GetData(visible);
            selection = new HashSet<(int, int)>();
            foreach (var (_, first, count) in VgAssemblySelectionTests.MainTriangleLists(view, arguments))
            {
                for (int entry = 0; entry < count; entry++)
                {
                    int word = (first + entry) * VgFrameBuffers.TriangleEntryWords;
                    int index = indexOfSlot(visible[word]);
                    Assert.That(index, Is.InRange(0, Count - 1), $"slot {visible[word]} is an instance of the test");
                    Assert.That(selection.Add((index, (int)visible[word + 1])), "each cluster is selected once");
                }
            }
            image = ReadVisibility(_visibility);
        }

        // RG32 UInt has no asynchronous readback: a compute copy into a buffer (LoogaVgDecodeTest.compute).
        private static ulong[] ReadVisibility(RenderTexture visibility)
        {
            var readShader = AssetDatabase.LoadAssetAtPath<ComputeShader>(VgResolveDecodeTests.TestShaderPath);
            int count = visibility.width * visibility.height;
            using var copy = new GraphicsBuffer(GraphicsBuffer.Target.Structured, count, 8);
            using var read = new CommandBuffer { name = "VgRangeTests read" };
            int kernel = readShader.FindKernel("VgReadVisibility");
            read.SetComputeTextureParam(readShader, kernel, "_VgTestVisibility", visibility);
            read.SetComputeBufferParam(readShader, kernel, "_VgTestVisibilityOut", copy);
            read.SetComputeIntParam(readShader, "_VgTestDepthWidth", visibility.width);
            read.SetComputeIntParam(readShader, "_VgTestDepthCount", count);
            read.DispatchCompute(readShader, kernel, (count + 63) / 64, 1, 1);
            Graphics.ExecuteCommandBuffer(read);
            var target = new ulong[count];
            copy.GetData(target);
            return target;
        }

        private static int Coverage(ulong[] image)
        {
            int count = 0;
            foreach (ulong value in image)
            {
                if ((uint)value != 0u) count++;
            }
            return count;
        }

        // Equal transforms give equal pixels: the same coverage and the same depth.
        private static void CompareImages(ulong[] expected, ulong[] actual, string name)
        {
            int covered = 0;
            int mismatched = 0;
            float largest = 0f;
            for (int pixel = 0; pixel < expected.Length; pixel++)
            {
                bool inExpected = (uint)expected[pixel] != 0u;
                bool inActual = (uint)actual[pixel] != 0u;
                if (inExpected) covered++;
                if (inExpected != inActual)
                {
                    mismatched++;
                    continue;
                }
                if (!inExpected) continue;

                float a = BitConverter.Int32BitsToSingle((int)(expected[pixel] >> 32));
                float b = BitConverter.Int32BitsToSingle((int)(actual[pixel] >> 32));
                largest = Mathf.Max(largest, Mathf.Abs(a - b));
            }
            Assert.That(covered, Is.GreaterThan(Size * Size / 50), $"{name}: the instances cover the view");
            Assert.That(mismatched, Is.Zero, $"{name}: pixels covered by only one image");
            Assert.That(largest, Is.LessThanOrEqualTo(1e-6f), $"{name}: depth difference");
        }
        #endregion
    }
}
