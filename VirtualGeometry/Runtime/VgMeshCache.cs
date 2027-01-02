#if UNITY_EDITOR
using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.IO;
using System.Threading;
using System.Threading.Tasks;
using UnityEditor;
using UnityEngine;

namespace LoogaSoft.VirtualGeometry
{
    /// <summary>
    /// The leaf cutout of the editor assembly (VgLeafCutoutBuilds, which this assembly cannot reference): it turns the
    /// alpha-masked leaf cards of a mesh into opaque leaf geometry before the build (<see cref="VgMeshData.OpaqueLeafSlots"/>,
    /// as Unreal Nanite foliage).
    /// </summary>
    internal interface IVgLeafCutout
    {
        /// <summary>The material slots (one bit each) that hold leaf cards: masked, with a virtual geometry alpha texture.
        /// </summary>
        uint LeafSlots(Material[] materials);

        /// <summary>Appends every input of the cutout of the slots (alpha textures, cutoffs, tolerance, version).</summary>
        void AppendKey(ref Hash128 hash, Material[] materials, uint slots);

        /// <summary>
        /// Requests the inputs of the slots (streamed alpha textures at mip 0). True when the cutout can read them now.
        /// Each call needs a <see cref="ReleaseInputs"/> call.
        /// </summary>
        bool RequestInputs(Material[] materials, uint slots);

        /// <summary>Releases the requests of <see cref="RequestInputs"/>.</summary>
        void ReleaseInputs(Material[] materials, uint slots);

        /// <summary>
        /// Reads the inputs of the cutout of the slots (mesh data, alpha masks). Call on the main thread, only after
        /// <see cref="RequestInputs"/> returned true.
        /// </summary>
        object Prepare(Mesh mesh, Material[] materials, uint slots);

        /// <summary>
        /// The card assembly of prepared inputs: the cards of the slots and their leaf parts, and the unchanged mesh as
        /// its source. <see cref="VgMeshBuilder.FlattenAssembly(VgAssemblySource, VgMeshSettings)"/> places them. Runs
        /// on any thread.
        /// </summary>
        /// <param name="toleranceScale">Factor of the outline tolerance. 1 is the normal outline, 2 is two times looser.
        /// </param>
        VgAssemblySource Cutout(object prepared, float toleranceScale);
    }

    // The editor storage of VgMeshes: the virtual geometry of each mesh is built the first time a caller asks for it and
    // is kept by a content key in the Library folder, so the next editor session reads it. The key of a saved asset is
    // its asset dependency hash (source file, import settings, importer version) and the mesh id. The key of another
    // mesh is the hash of its data. Both keys also hold the build settings and the builder version. A mesh with leaf
    // cards builds with opaque leaf geometry (IVgLeafCutout); that build reads the leaf textures and takes minutes, so it
    // runs in a background queue (a thread), the caller draws its meshes meanwhile, and VgMeshes.DataBuilt reports the
    // stored data.
    internal static class VgMeshCache
    {
        internal const string Folder = "Library/LoogaVirtualGeometry/Meshes";
        private const string Extension = ".vg";

        private struct Entry
        {
            public Hash128 Key;
            public VgMeshData Data;
        }

        // One entry for each mesh, settings variant (masked or not, wind grid, leaf slots, solid slots) and leaf textures: a
        // changed source mesh replaces the entry. Colour variants of a tree have other leaf textures, so each keeps its entry.
        private static readonly Dictionary<(Mesh, bool, Vector2, uint, uint, Hash128), Entry> Loaded = new();

        // The files that the threads read after a script reload (StartReadAhead).
        private static readonly ConcurrentDictionary<Hash128, Task<VgMeshData>> ReadAhead = new();
        private const string LoadedKeys = "LoogaSoft.VirtualGeometry.LoadedMeshKeys";

        private sealed class PendingBuild
        {
            public Hash128 Key;
            public Mesh Mesh;
            public string Name;
            public long SourceTriangles;
            public Material[] Materials;
            public uint Slots;
            public VgMeshSettings Settings;
            public Vector2 Grid;
            public Hash128 Leaves;
            // A mesh without opaque leaf geometry: no cutout, only the build. Slots is 0 and Materials is empty.
            public bool Plain;
            public bool Masked;
            public bool Requested;
            // The running build: the main thread writes these before the thread starts and reads them after it ends.
            public double Started;
            public double CutoutSeconds;
            public object Prepared;
            public long Triangles;
            public uint PlacedSlots;
            public float ToleranceScale;
            public Thread Worker;
            public int ProgressId;
            public volatile string Phase;
            public VgMeshData Result;
            public Exception Error;
        }

        // The build on the thread, or null.
        private static PendingBuild _running;
        private static CancellationTokenSource _cancel;

        // The builds that wait for the editor update: opaque leaf geometry, and the meshes of placed objects (Plain).
        private static readonly List<PendingBuild> Pending = new();

        // The meshes whose queued build failed, with the reason.
        private static readonly Dictionary<Hash128, string> Failed = new();

        /// <summary>What to do with opaque leaf geometry that is not in the Library folder.</summary>
        internal enum MissingLeaves
        {
            /// <summary>Build it in the background queue.</summary>
            Queue,
            /// <summary>Build it now.</summary>
            Build,
            /// <summary>Do not build it.</summary>
            Skip
        }

        /// <summary>The start of the reason for <see cref="MissingLeaves.Skip"/>.</summary>
        internal const string LeavesNotStored = "The opaque leaf geometry is not stored.";

        /// <summary>The start of the reason when a build cannot read the leaf textures of a mesh yet.</summary>
        internal const string LeafTexturesNotReady = "The leaf textures stream in.";

        /// <summary>The leaf cutout of the editor assembly, or null (then leaf cards build as masked cards).</summary>
        internal static IVgLeafCutout LeafCutout { get; set; }

        /// <summary>
        /// The most triangles of a mesh with opaque leaf geometry. A build needs 2.4 to 3 KB of transient memory for each
        /// triangle. 5.3 M triangles need more than 14 GB, which a computer with 64 GB does not have beside a large world.
        /// A larger flat mesh gets looser leaf outlines until it fits (<see cref="FittedCutout"/>).
        /// </summary>
        internal const int MaximumOpaqueLeafTriangles = 4_500_000;

        // The factor of the outline tolerance between two tries, and the loosest outline. A mesh that does not fit with
        // the loosest outline keeps its masked cards.
        private const float ToleranceStep = 1.2f;
        private const float MaximumToleranceScale = 4f;

        /// <summary>The number of builds that wait in the queue or run.</summary>
        internal static int PendingCount => Pending.Count + (_running != null ? 1 : 0);

        /// <summary>The number of builds in this script domain (for tests and reports).</summary>
        internal static int BuildCount { get; private set; }

        /// <summary>The build time in this script domain, in seconds.</summary>
        internal static double BuildSeconds { get; private set; }

        /// <summary>Returns the virtual geometry of a mesh: from memory, from the Library file, or a new build.</summary>
        internal static bool TryGet(Mesh mesh, out VgMeshData data, out string reason)
        {
            return TryGet(mesh, false, out data, out reason);
        }

        /// <summary>
        /// Returns the virtual geometry of a mesh with the settings for masked materials or not
        /// (<see cref="VgMeshRule.GetBuildSettings"/>).
        /// </summary>
        internal static bool TryGet(Mesh mesh, bool masked, out VgMeshData data, out string reason)
        {
            return TryGet(mesh, masked, Vector2.zero, out data, out reason);
        }

        /// <summary>
        /// As <see cref="TryGet(Mesh, bool, out VgMeshData, out string)"/>, with the wind skeleton grid of the materials
        /// (zero: no wind skeleton; <see cref="VgMeshRule.GetBuildSettings(bool, Vector2)"/>).
        /// </summary>
        internal static bool TryGet(Mesh mesh, bool masked, Vector2 windSkeletonGrid, out VgMeshData data,
            out string reason)
        {
            return TryGet(mesh, masked, windSkeletonGrid, 0u, out data, out reason);
        }

        // As TryGet(mesh, masked, windSkeletonGrid), with the solid slots of the materials (VgMeshSettings.SolidSlots,
        // masked builds only).
        // queue: a mesh without stored data goes to the background queue, and the method returns false.
        // uv1Step: the largest step of UV channel 1 (VgMaterials.Uv1StepTag), or 0 for half precision.
        private static bool TryGet(Mesh mesh, bool masked, Vector2 windSkeletonGrid, uint solidSlots,
            out VgMeshData data, out string reason, bool queue = false, float uv1Step = 0f)
        {
            data = null;
            // A wind skeleton makes the mesh foliage (VgMeshRule.Check).
            reason = VgMeshRule.Check(mesh, windSkeletonGrid != Vector2.zero);
            if (reason != null) return false;

            VgMeshSettings settings = windSkeletonGrid == Vector2.zero ? VgMeshRule.GetBuildSettings(masked) :
                VgMeshRule.GetBuildSettings(masked, windSkeletonGrid);
            // The skeleton grid has its own encoding of the channel.
            if (uv1Step > 0f && windSkeletonGrid == Vector2.zero)
            {
                settings.Uv1Encoding = VgAttributeEncoding.Fixed;
                settings.Uv1Step = uv1Step;
            }
            if (!masked) solidSlots = 0u;
            settings.SolidSlots = solidSlots;
            uint allSlots = mesh.subMeshCount < 32 ? (1u << mesh.subMeshCount) - 1u : uint.MaxValue;
            if ((solidSlots & allSlots) == allSlots)
            {
                // Solid surfaces only, for example a road with a broken edge: no triangle can become a voxel.
                settings.VoxelBricks = false;
                settings.SolidSlots = 0u;
            }
            settings.RootBricks = VgMeshRule.GetRootBricks(mesh, settings);
            VgMeshSource source = null;
            Hash128 key = Key(mesh, settings, ref source);
            if (Loaded.TryGetValue((mesh, masked, windSkeletonGrid, 0u, solidSlots, default), out Entry entry) &&
                entry.Key == key)
            {
                data = entry.Data;
                return true;
            }

            data = ReadFile(key);
            if (data == null)
            {
                if (!ClusterDagBuilder.IsSupported)
                {
                    reason = ClusterDagBuilder.UnsupportedMessage;
                    return false;
                }
                if (queue)
                {
                    if (Failed.TryGetValue(key, out reason)) return false;

                    Enqueue(new PendingBuild
                    {
                        Key = key,
                        Mesh = mesh,
                        Materials = Array.Empty<Material>(),
                        Settings = settings,
                        Grid = windSkeletonGrid,
                        Plain = true,
                        Masked = masked
                    });
                    reason = $"The virtual geometry of '{mesh.name}' builds in the background.";
                    return false;
                }
                double start = EditorApplication.timeSinceStartup;
                try
                {
                    source ??= VgMeshSource.FromMesh(mesh);
                    data = VgMeshBuilder.Build(source, settings);
                }
                catch (Exception exception) when (exception is ArgumentException || exception is InvalidOperationException)
                {
                    reason = $"The virtual geometry build of '{mesh.name}' failed: {exception.Message}";
                    return false;
                }
                BuildCount++;
                BuildSeconds += EditorApplication.timeSinceStartup - start;
                WriteFile(key, data);
            }
            Loaded[(mesh, masked, windSkeletonGrid, 0u, solidSlots, default)] = new Entry { Key = key, Data = data };
            return true;
        }

        /// <summary>
        /// Returns the virtual geometry of a mesh for the materials of its renderer: masked materials give the masked
        /// settings with voxel bricks, wind skeleton materials the exact skeleton channel, and leaf cards (masked slots
        /// with a virtual geometry alpha texture) opaque leaf geometry. Data with opaque leaf geometry that is not in the
        /// Library folder yet goes to the build queue: false, and the reason says so (see <see cref="PendingCount"/>).
        /// </summary>
        /// <param name="wait">Build data with opaque leaf geometry now (for a player build) instead of in the queue.</param>
        internal static bool TryGet(Mesh mesh, Material[] materials, bool wait, out VgMeshData data, out string reason)
        {
            return TryGet(mesh, materials, wait ? MissingLeaves.Build : MissingLeaves.Queue, out data, out reason);
        }

        /// <summary>True when opaque leaf geometry of the mesh waits in the queue or builds: the editor draws the mesh.</summary>
        internal static bool IsQueued(Mesh mesh)
        {
            return (_running != null && _running.Mesh == mesh) || Pending.Exists(item => item.Mesh == mesh);
        }

        /// <summary>As the overload with <c>wait</c>, with the rule for missing opaque leaf geometry.</summary>
        /// <param name="queueAll">Also data without opaque leaf geometry goes to the background queue.</param>
        internal static bool TryGet(Mesh mesh, Material[] materials, MissingLeaves missing, out VgMeshData data,
            out string reason, bool queueAll = false)
        {
            data = null;
            if (materials == null) return TryGet(mesh, false, Vector2.zero, 0u, out data, out reason, queueAll);

            bool masked = VgMaterials.AnyMasked(materials);
            VgMaterials.TryGetWindSkeletonGrid(materials, out Vector2 grid);
            uint slots = masked && LeafCutout != null ? LeafCutout.LeafSlots(materials) : 0u;
            uint solidSlots = VgMaterials.SolidSlots(materials);
            if (slots == 0u)
            {
                return TryGet(mesh, masked, grid, solidSlots, out data, out reason, queueAll, VgMaterials.Uv1Step(materials));
            }

            reason = VgMeshRule.Check(mesh, true);
            if (reason != null) return false;

            VgMeshSettings settings = grid == Vector2.zero ? VgMeshRule.GetBuildSettings(true) :
                VgMeshRule.GetBuildSettings(true, grid);
            settings.SolidSlots = solidSlots;
            settings.RootBricks = VgMeshRule.GetRootBricks(mesh, settings);
            VgMeshSource source = null;
            Hash128 key = Key(mesh, settings, ref source);
            key.Append("opaque leaves");
            LeafCutout.AppendKey(ref key, materials, slots);
            var leaves = new Hash128();
            LeafCutout.AppendKey(ref leaves, materials, slots);
            if (Loaded.TryGetValue((mesh, true, grid, slots, solidSlots, leaves), out Entry entry) && entry.Key == key)
            {
                data = entry.Data;
                return true;
            }

            data = ReadLeafFile(key);
            if (data == null)
            {
                if (!ClusterDagBuilder.IsSupported)
                {
                    reason = ClusterDagBuilder.UnsupportedMessage;
                    return false;
                }
                if (missing == MissingLeaves.Skip)
                {
                    reason = $"{LeavesNotStored} Mesh '{mesh.name}'.";
                    return false;
                }
                var build = new PendingBuild
                {
                    Key = key,
                    Mesh = mesh,
                    Materials = (Material[])materials.Clone(),
                    Slots = slots,
                    Settings = settings,
                    Grid = grid,
                    Leaves = leaves
                };
                if (missing == MissingLeaves.Queue)
                {
                    Enqueue(build);
                    reason = $"The opaque leaf geometry of '{mesh.name}' builds in the background. The meshes draw " +
                        "until it is stored.";
                    return false;
                }
                bool ready = LeafCutout.RequestInputs(build.Materials, slots);
                try
                {
                    if (!ready)
                    {
                        reason = $"{LeafTexturesNotReady} Mesh '{mesh.name}'.";
                        return false;
                    }
                    data = BuildNow(build, out reason);
                    if (data == null) return false;
                }
                finally
                {
                    LeafCutout.ReleaseInputs(build.Materials, slots);
                }
            }
            Loaded[(mesh, true, grid, slots, solidSlots, leaves)] = new Entry { Key = key, Data = data };
            return true;
        }

        #region Queue
        private static void Enqueue(PendingBuild build)
        {
            if (Pending.Exists(item => item.Key == build.Key) || _running?.Key == build.Key) return;

            if (Pending.Count == 0 && _running == null) EditorApplication.update += UpdatePending;
            // The smallest meshes first: most trees are ready early, and the largest builds come last.
            build.Name = build.Mesh.name;
            build.SourceTriangles = VgMeshRule.TriangleCount(build.Mesh);
            int index = Pending.FindIndex(item => item.SourceTriangles > build.SourceTriangles);
            Pending.Insert(index < 0 ? Pending.Count : index, build);
        }

        // Each editor update: finish the running build when its thread has ended, else start the first build whose leaf
        // textures are resident at mip 0 (streamed textures load only while the editor updates, so the requests stay).
        // Only the inputs (mesh data, alpha masks through the GPU) are read on the main thread; the cutout, the placement
        // and the build run on a thread, so the editor stays responsive, as Unreal builds Nanite data in the background.
        private static void UpdatePending()
        {
            if (_running != null)
            {
                if (_running.Worker.IsAlive)
                {
                    Progress.Report(_running.ProgressId, -1f, $"{_running.Name}: {_running.Phase} " +
                        $"({Pending.Count} more in the queue)");
                    return;
                }
                Finish(_running);
                _running = null;
            }
            if (EditorApplication.isCompiling || EditorApplication.isUpdating || VgMeshes.BackgroundBuildsPaused) return;

            for (int index = 0; index < Pending.Count; index++)
            {
                PendingBuild build = Pending[index];
                if (build.Mesh == null || !build.Plain &&
                    (LeafCutout == null || Array.Exists(build.Materials, material => material == null)))
                {
                    Release(build);
                    Pending.RemoveAt(index--);
                    continue;
                }
                if (!build.Plain)
                {
                    // A repeated request adds nothing; Release ends it once.
                    build.Requested = true;
                    if (!LeafCutout.RequestInputs(build.Materials, build.Slots)) continue;
                }

                Pending.RemoveAt(index);
                Start(build);
                return;
            }
            if (Pending.Count == 0) EditorApplication.update -= UpdatePending;
        }

        // The main thread part: the inputs of the cutout (mesh data, alpha masks read through the GPU).
        private static void Start(PendingBuild build)
        {
            build.Started = EditorApplication.timeSinceStartup;
            try
            {
                build.Prepared = build.Plain ? VgMeshSource.FromMesh(build.Mesh) :
                    LeafCutout.Prepare(build.Mesh, build.Materials, build.Slots);
                build.CutoutSeconds = EditorApplication.timeSinceStartup - build.Started;
            }
            catch (Exception exception) when (exception is ArgumentException || exception is InvalidOperationException)
            {
                build.Error = exception;
                build.Worker = new Thread(() => { });
                build.Worker.Start();
                _running = build;
                Release(build);
                return;
            }
            Release(build);
            build.ProgressId = Progress.Start("Looga Virtual Geometry",
                $"{build.Name} ({Pending.Count} more in the queue)", Progress.Options.Indefinite);
            _cancel = new CancellationTokenSource();
            CancellationToken token = _cancel.Token;
            build.Phase = build.Plain ? "build" : "cutout";
            build.Worker = new Thread(() => BuildOnThread(build, token))
            {
                Name = "Looga Virtual Geometry build",
                IsBackground = true
            };
            _running = build;
            build.Worker.Start();
        }

        // The thread part: the cutout, the placement of the leaf parts, the build and the Library file. No Unity object
        // API here.
        private static void BuildOnThread(PendingBuild build, CancellationToken token)
        {
            ClusterDagBuilder.Cancellation = token;
            try
            {
                if (build.Plain)
                {
                    var plain = (VgMeshSource)build.Prepared;
                    build.Prepared = null;
                    VgMeshData built = VgMeshBuilder.Build(plain, build.Settings);
                    build.Phase = "write";
                    WriteFile(build.Key, built);
                    build.Result = built;
                    return;
                }
                VgAssemblySource cutout = FittedCutout(LeafCutout, build.Prepared, MaximumOpaqueLeafTriangles,
                    out build.ToleranceScale);
                build.Prepared = null;
                token.ThrowIfCancellationRequested();
                build.Phase = "placement";
                VgMeshSource source = FlatSource(cutout, build.Settings, out build.Triangles, out build.PlacedSlots);
                string triangles = $"{source.Indices.Length / 3:N0} triangles";
                // The same flat mesh from other inputs (a colour variant of the leaf texture with the same alpha) reuses
                // the stored data: the build reads only the geometry, never the material.
                build.Phase = $"{triangles}, content key";
                Hash128 content = VgMeshBuilder.ComputeSourceHash(source, build.Settings);
                content.Append("opaque leaf content");
                content.Append((int)build.PlacedSlots);
                VgMeshData data = ReadFile(content);
                if (data == null)
                {
                    ClusterDagBuilder.ThreadPhase = phase =>
                    {
                        int end = phase.IndexOf(';');
                        build.Phase = $"{triangles}, " + (end < 0 ? phase : phase.Substring(0, end) + ")");
                    };
                    data = VgMeshBuilder.Build(source, build.Settings);
                    data.OpaqueLeafSlots = build.PlacedSlots;
                    build.Phase = "write";
                    WriteFile(content, data);
                }
                WriteLeafFile(build.Key, data);
                build.Result = data;
            }
            catch (Exception exception)
            {
                build.Error = exception;
            }
            finally
            {
                ClusterDagBuilder.Cancellation = default;
                ClusterDagBuilder.ThreadPhase = null;
            }
        }

        // The main thread end of a build: the loaded entry, the report, and the event that lets the instances switch.
        private static void Finish(PendingBuild build)
        {
            if (build.ProgressId != 0) Progress.Remove(build.ProgressId);
            _cancel?.Dispose();
            _cancel = null;
            if (build.Plain)
            {
                FinishPlain(build);
                return;
            }
            if (build.Result != null && build.PlacedSlots == 0u && build.Mesh != null)
            {
                Debug.LogWarning($"Looga Virtual Geometry: the opaque leaf geometry of '{build.Name}' would have " +
                    $"{build.Triangles:N0} triangles with the loosest leaf outlines (at most " +
                    $"{MaximumOpaqueLeafTriangles:N0}). Its leaf cards stay masked.", build.Mesh);
            }
            if (build.Result == null)
            {
                if (!(build.Error is OperationCanceledException))
                {
                    Debug.LogWarning($"Looga Virtual Geometry: the build of '{build.Name}' with opaque leaf " +
                        $"geometry failed: {build.Error?.Message}", build.Mesh);
                }
                return;
            }
            BuildCount++;
            BuildSeconds += EditorApplication.timeSinceStartup - build.Started;
            if (build.Mesh != null)
            {
                Loaded[(build.Mesh, true, build.Grid, build.Slots, build.Settings.SolidSlots, build.Leaves)] =
                    new Entry { Key = build.Key, Data = build.Result };
                string kind = build.PlacedSlots == 0u ? "masked leaf cards" : build.ToleranceScale == 1f ?
                    "opaque leaf geometry" : $"opaque leaf geometry, {build.ToleranceScale:F2}x looser leaf outlines";
                Debug.Log($"Looga Virtual Geometry: built '{build.Name}' with {kind} " +
                    $"({build.Result.SourceTriangles:N0} triangles, {build.Result.ByteSize / 1024:N0} KB, " +
                    $"{EditorApplication.timeSinceStartup - build.Started:F0} s, inputs read on the main thread " +
                    $"{build.CutoutSeconds:F1} s).");
                VgMeshes.NotifyDataBuilt(build.Mesh);
            }
        }

        // A failed mesh does not go to the queue again in this script domain, and DataBuilt also reports it, so its users
        // can read the reason.
        private static void FinishPlain(PendingBuild build)
        {
            if (build.Error is OperationCanceledException) return;

            if (build.Result == null)
            {
                Failed[build.Key] = $"The virtual geometry build of '{build.Name}' failed: {build.Error?.Message}";
            }
            else
            {
                BuildCount++;
                BuildSeconds += EditorApplication.timeSinceStartup - build.Started;
                if (build.Mesh != null)
                {
                    Loaded[(build.Mesh, build.Masked, build.Grid, 0u, build.Settings.SolidSlots, default)] =
                        new Entry { Key = build.Key, Data = build.Result };
                }
            }
            if (build.Mesh != null) VgMeshes.NotifyDataBuilt(build.Mesh);
        }

        /// <summary>
        /// The cutout with the most exact leaf outlines that keep the flat mesh in the triangle limit. The leaf shape
        /// changes a little, and the mesh keeps real leaves that become voxels far away.
        /// </summary>
        /// <param name="toleranceScale">The factor of the outline tolerance of the result.</param>
        internal static VgAssemblySource FittedCutout(IVgLeafCutout leafCutout, object prepared, long maximumTriangles,
            out float toleranceScale)
        {
            toleranceScale = 1f;
            VgAssemblySource cutout = leafCutout.Cutout(prepared, toleranceScale);
            while (FlatTriangles(cutout, out uint _) > maximumTriangles &&
                toleranceScale * ToleranceStep <= MaximumToleranceScale)
            {
                toleranceScale *= ToleranceStep;
                cutout = leafCutout.Cutout(prepared, toleranceScale);
            }
            return cutout;
        }

        // The flat mesh of a cutout, or the unchanged mesh (masked cards) when the flat mesh would have more than
        // MaximumOpaqueLeafTriangles: counted before the placement, which takes minutes and gigabytes for a mesh with
        // very many cards.
        private static VgMeshSource FlatSource(VgAssemblySource cutout, VgMeshSettings settings, out long triangles,
            out uint placedSlots)
        {
            triangles = FlatTriangles(cutout, out placedSlots);
            if (triangles <= MaximumOpaqueLeafTriangles) return VgMeshBuilder.FlattenAssembly(cutout, settings);

            placedSlots = 0u;
            return cutout.Source;
        }

        // The triangles of the flat mesh: the source triangles that are no card, then one part for each card.
        private static long FlatTriangles(VgAssemblySource cutout, out uint placedSlots)
        {
            placedSlots = 0u;
            long triangles = cutout.Source.Indices.Length / 3 - cutout.Cards.Count;
            foreach (VgAssemblyCard card in cutout.Cards)
            {
                VgAssemblyPart part = cutout.Parts[card.Part];
                placedSlots |= 1u << part.MaterialSlot;
                triangles += part.Indices.Length / 3;
            }
            return triangles;
        }

        private static void Release(PendingBuild build)
        {
            if (build.Requested && LeafCutout != null) LeafCutout.ReleaseInputs(build.Materials, build.Slots);
            build.Requested = false;
        }

        // A script reload or the editor quit stops a running build at its next level and waits for the thread.
        [InitializeOnLoadMethod]
        private static void HookStop()
        {
            AssemblyReloadEvents.beforeAssemblyReload += StopRunning;
            EditorApplication.quitting += StopRunning;
        }

        private static void StopRunning()
        {
            if (_running == null) return;

            _cancel?.Cancel();
            _running.Worker.Join();
            if (_running.ProgressId != 0) Progress.Remove(_running.ProgressId);
            _running = null;
        }

        // Builds data with opaque leaf geometry on the main thread (a player build) and writes its Library file. Null
        // and the reason when the build failed.
        private static VgMeshData BuildNow(PendingBuild build, out string reason)
        {
            reason = null;
            double start = EditorApplication.timeSinceStartup;
            VgMeshData data;
            try
            {
                object prepared = LeafCutout.Prepare(build.Mesh, build.Materials, build.Slots);
                VgAssemblySource cutout = FittedCutout(LeafCutout, prepared, MaximumOpaqueLeafTriangles, out float _);
                VgMeshSource source = FlatSource(cutout, build.Settings, out long _, out uint placedSlots);
                data = VgMeshBuilder.Build(source, build.Settings);
                data.OpaqueLeafSlots = placedSlots;
            }
            catch (Exception exception) when (exception is ArgumentException || exception is InvalidOperationException)
            {
                reason = $"The virtual geometry build of '{build.Mesh.name}' with opaque leaf geometry failed: " +
                    exception.Message;
                return null;
            }
            BuildCount++;
            BuildSeconds += EditorApplication.timeSinceStartup - start;
            WriteLeafFile(build.Key, data);
            return data;
        }
        #endregion

        /// <summary>The content key of a mesh. Reads the mesh data only for a mesh that is not a saved asset.</summary>
        internal static Hash128 Key(Mesh mesh, ref VgMeshSource source)
        {
            return Key(mesh, VgMeshRule.BuildSettings, ref source);
        }

        internal static Hash128 Key(Mesh mesh, VgMeshSettings settings, ref VgMeshSource source)
        {
            // An unsaved change is not in the dependency hash, so a dirty asset uses the hash of its data.
            if (!EditorUtility.IsDirty(mesh) &&
                AssetDatabase.TryGetGUIDAndLocalFileIdentifier(mesh, out string guid, out long localId))
            {
                Hash128 dependencies = AssetDatabase.GetAssetDependencyHash(AssetDatabase.GUIDToAssetPath(guid));
                if (dependencies.isValid)
                {
                    var hash = new Hash128();
                    hash.Append("asset");
                    hash.Append(VgMeshData.FormatVersion);
                    hash.Append(VgMeshBuilder.BuildVersion);
                    VgMeshBuilder.AppendSettings(ref hash, settings);
                    hash.Append(guid);
                    hash.Append(ref localId);
                    hash.Append(dependencies.ToString());
                    return hash;
                }
            }
            source ??= VgMeshSource.FromMesh(mesh);
            return VgMeshBuilder.ComputeSourceHash(source, settings);
        }

        /// <summary>The Library file of a key.</summary>
        internal static string PathOf(Hash128 key)
        {
            return PathOf(key.ToString());
        }

        private static string PathOf(string name)
        {
            return $"{Folder}/{name.Substring(0, 2)}/{name}{Extension}";
        }

        /// <summary>
        /// Forgets the loaded data, as a script reload does. The Library files and the build queue stay: the users that
        /// wait for a queued build ask again only after a script reload.
        /// </summary>
        internal static void ClearMemory()
        {
            Loaded.Clear();
        }

        /// <summary>Deletes the loaded data, the build queue and all Library files.</summary>
        internal static void Clear()
        {
            Loaded.Clear();
            ClearPending();
            if (Directory.Exists(Folder)) Directory.Delete(Folder, true);
        }

        /// <summary>The number and the total size of the Library files.</summary>
        internal static (int Files, long Bytes) Measure()
        {
            if (!Directory.Exists(Folder)) return (0, 0);

            int files = 0;
            long bytes = 0;
            foreach (string path in Directory.EnumerateFiles(Folder, "*" + Extension, SearchOption.AllDirectories))
            {
                files++;
                bytes += new FileInfo(path).Length;
            }
            return (files, bytes);
        }

        private static void ClearPending()
        {
            StopRunning();
            foreach (PendingBuild build in Pending)
            {
                Release(build);
            }
            EditorApplication.update -= UpdatePending;
            Pending.Clear();
        }

        #region Files
        // The data of a mesh with leaf cards. Masked cards under the plain key are from a version without looser outlines.
        // They do not count, so such a mesh builds again.
        private static VgMeshData ReadLeafFile(Hash128 key)
        {
            VgMeshData data = ReadFile(key);
            return data != null && data.OpaqueLeafSlots != 0u ? data : ReadFile(MaskedCardsKey(key));
        }

        private static void WriteLeafFile(Hash128 key, VgMeshData data)
        {
            WriteFile(data.OpaqueLeafSlots != 0u ? key : MaskedCardsKey(key), data);
        }

        // The key of a mesh that keeps its masked cards. A new limit tries only these meshes again.
        private static Hash128 MaskedCardsKey(Hash128 key)
        {
            key.Append("masked cards");
            key.Append(MaximumOpaqueLeafTriangles);
            key.Append(MaximumToleranceScale);
            return key;
        }

        private static VgMeshData ReadFile(Hash128 key)
        {
            return ReadAhead.TryRemove(key, out Task<VgMeshData> read) ? read.Result : ReadPath(PathOf(key), FindLoaded);
        }

        // Several files can hold the same data (colour variants with the same leaf outlines). They share one copy.
        private static VgMeshData FindLoaded(Hash128 sourceHash)
        {
            foreach (Entry entry in Loaded.Values)
            {
                if (entry.Data.SourceHash == sourceHash) return entry.Data;
            }
            return null;
        }

        private static VgMeshData ReadPath(string path, Func<Hash128, VgMeshData> findLoaded = null)
        {
            if (!File.Exists(path)) return null;

            try
            {
                VgMeshData data;
                long oldClusters;
                using (var reader = new BinaryReader(File.OpenRead(path)))
                {
                    VgMeshData loaded = findLoaded?.Invoke(VgMeshSerializer.ReadSourceHash(reader));
                    if (loaded != null) return loaded;

                    reader.BaseStream.Position = 0;
                    data = VgMeshSerializer.Read(reader, out oldClusters);
                }
                if (oldClusters >= 0) StoreEdges(path, oldClusters, data);
                return data;
            }
            catch (Exception exception) when (exception is IOException || exception is InvalidDataException)
            {
                // A damaged or old file builds again.
                return null;
            }
        }

        // Adds the edge lengths that the load found to a file of an older package version, so the next load does not find them
        // again. Only the cluster records change, and a record with and without the length is valid: a stopped editor leaves
        // no damaged file.
        private static void StoreEdges(string path, long start, VgMeshData data)
        {
            try
            {
                using FileStream stream = File.Open(path, FileMode.Open, FileAccess.Write, FileShare.Read);
                VgMeshSerializer.WriteClusters(stream, start, data.Clusters);
            }
            catch (Exception exception) when (exception is IOException || exception is UnauthorizedAccessException)
            {
                // Another reader has the file open. The next load tries again.
            }
        }

        // A script reload loses the loaded data (Kubera World: 1.8 GB). The objects of the scene need the same data when they
        // wake up, so the threads read it while Unity does the first part of the reload. The stored text has one item for each
        // data object, with the keys of all files that hold it.
        [InitializeOnLoadMethod]
        private static void StartReadAhead()
        {
            AssemblyReloadEvents.beforeAssemblyReload += StoreLoadedKeys;
            string keys = SessionState.GetString(LoadedKeys, string.Empty);
            SessionState.EraseString(LoadedKeys);
            if (keys.Length == 0) return;

            foreach (string item in keys.Split(','))
            {
                string[] names = item.Split('=');
                string path = PathOf(names[0]);
                Task<VgMeshData> read = Task.Run(() =>
                {
                    VgMeshData data = ReadPath(path);
                    data?.PrepareHierarchy();
                    return data;
                });
                foreach (string name in names)
                {
                    ReadAhead[Hash128.Parse(name)] = read;
                }
            }
            // Data that no object needed at the wake-up does not stay in memory.
            EditorApplication.delayCall += ReadAhead.Clear;
        }

        private static void StoreLoadedKeys()
        {
            var keys = new Dictionary<VgMeshData, string>();
            foreach (Entry entry in Loaded.Values)
            {
                Hash128 key = File.Exists(PathOf(entry.Key)) ? entry.Key : MaskedCardsKey(entry.Key);
                if (!File.Exists(PathOf(key))) continue;

                keys[entry.Data] = keys.TryGetValue(entry.Data, out string names) ? $"{names}={key}" : key.ToString();
            }
            SessionState.SetString(LoadedKeys, string.Join(",", keys.Values));
        }

        // Writes a temporary file first, so a stopped editor never leaves a partial file under the key.
        private static void WriteFile(Hash128 key, VgMeshData data)
        {
            string path = PathOf(key);
            string temporary = path + ".tmp";
            try
            {
                Directory.CreateDirectory(Path.GetDirectoryName(path));
                File.WriteAllBytes(temporary, VgMeshSerializer.Write(data));
                if (File.Exists(path)) File.Delete(path);
                File.Move(temporary, path);
            }
            catch (IOException exception)
            {
                Debug.LogWarning($"Looga Virtual Geometry: the cache file {path} cannot be written. The data builds " +
                    $"again in the next session. {exception.Message}");
            }
        }
        #endregion
    }
}
#endif
