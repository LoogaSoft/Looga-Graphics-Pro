using System;
using System.Collections.Generic;
using Unity.Burst;
using Unity.Collections;
using Unity.Jobs;
using Unity.Mathematics;
using Unity.Profiling;
using UnityEngine;
using UnityEngine.Jobs;
using UnityEngine.Rendering;

namespace LoogaSoft.Shadows
{
    /// <summary>
    /// Keeps the shadows of plain MeshRenderers cached with no Static flags. A transform scan compares the world
    /// matrices with the last frame, and a time-sliced poll checks the renderer state that the scan cannot see
    /// (enabled, active, shadow mode, mesh, materials).
    /// A renderer at rest stays on the engine path as a static shadow caster (the source sets staticShadowCaster and
    /// publishes its bounds), so the level caches of Looga Shadows keep it, as Looga Instancing does with its resting
    /// populations. Where the source can take a renderer over, the scene draws it also at rest: the shadow caster
    /// culling of the engine depends on the camera, so a level cache filled by the engine can keep a stale shadow after
    /// the camera moves, while the scene culls in light space only. That is every renderer with take-over (Play mode and
    /// players) and, in every mode, the generated renderers of <see cref="LoogaSoft.Instancing.GeneratedShadowCasters"/>
    /// that are never saved (<see cref="TrackGenerated"/>). A single move publishes the old and new bounds and keeps it static. A renderer that moves in
    /// <see cref="DynamicMoveRun"/> scans in a row (each within <see cref="MoveGapSeconds"/> of the last) is moving: the
    /// <see cref="LoogaShadowCasterScene"/> draws it (take-over) until it rests <see cref="RestSeconds"/>. Renderers
    /// with shaders that move vertices (wind) are not marked static. A <see cref="LoogaSoft.Instancing.ShadowMotionOverride"/>
    /// on the renderer's object changes that: Static marks it with frozen motion, Animated keeps it engine-dynamic.
    /// With take-over, a tracked renderer stops casting through the engine and the scene draws its shadows. A renderer
    /// with shadows On or TwoSided gets the shadow casting mode Off. A Shadows Only renderer gets forceRenderingOff,
    /// because the mode Off would show it in the camera. Untrack and Dispose restore the renderer. A new mode that a
    /// script sets is kept for the restore. A script must not set forceRenderingOff on a Shadows Only renderer that
    /// the source tracks: the source cannot see that change.
    /// The scene draws the shadows of the main light only. Other lights get no shadows from tracked renderers.
    /// Static batching (players and Play mode) merges static renderers into a combined mesh. Such a renderer cannot
    /// move. With take-over, the scene draws its own submeshes of the combined mesh. Static batch members are not in
    /// the transform scan, and the poll checks them at a lower rate.
    /// Without take-over (Edit mode), the source sets staticShadowCaster on resting renderers, so the engine path
    /// keeps them in the level caches, and the scene draws a copy of each resting static shadow caster that it can
    /// draw. The engine culls them with the camera; the copy adds what that culling left out, so a cache does not miss
    /// a caster after the camera moves. A LOD group member has no copy: the engine LOD depends on the camera. A moving
    /// renderer stays on the engine path as a dynamic caster until it rests. Unity saves staticShadowCaster, so the
    /// editor must remove the marks around each save (<see cref="SuspendStaticMarks"/>). The state poll finds a mark
    /// that other code removed (an Undo, a prefab merge) and sets it again.
    /// Renderers in preview scenes (Prefab Mode, previews) are not tracked: a prefab save would keep the source's
    /// changes.
    /// Unity has no change event for MeshRenderers. The scan costs about 0.005 ms per 1,000 transforms and the poll
    /// about 0.044 ms per 1,000 renderers on the main thread, so put larger content in Looga Instancing.
    /// </summary>
    public sealed partial class LoogaShadowRendererSource : IDisposable
    {
        private const int ScanBatchSize = 64;
        // Up to this many movable renderers, the scan runs on the main thread: a job's schedule and wait cost more.
        private const int MainThreadScanLimit = 256;
        // Static batch members cannot move. The poll checks this share of them in each frame (enabled, active).
        private const int FixedPollDivisor = 32;

        /// <summary>Scans in a row with a move after which a renderer counts as moving (as Looga Instancing).</summary>
        public const int DynamicMoveRun = 3;

        /// <summary>The largest time between two moves of one run, in seconds.</summary>
        public const double MoveGapSeconds = 0.5;

        /// <summary>The time without a move after which a moving renderer is static again, in seconds.</summary>
        public const double RestSeconds = 2.0;

        private static readonly ProfilerMarker ScanMarker = new("Looga Shadows Caster Source Scan");
        private static readonly ProfilerMarker PollMarker = new("Looga Shadows Caster Source Poll");

        private sealed class Entry
        {
            public MeshRenderer Renderer;
            public MeshFilter Filter;
            // The geometry of the last refresh, also when the renderer could not use the scene.
            public Mesh Mesh;
            public readonly List<Material> Materials = new();
            public bool WasDrawn;
            // The renderer's own shadow casting mode, for the restore.
            public ShadowCastingMode Mode;
            // True while the source holds the engine path off. ForcedOff: with forceRenderingOff (Shadows Only).
            // Live without Taken: the scene draws a copy while the engine path stays (Edit mode, at rest).
            public bool Taken;
            public bool ForcedOff;
            public int Layer;
            public uint RenderingLayerMask;
            // True while the source holds staticShadowCaster on (static batch members). StaticBounds: the bounds then.
            public bool StaticMarked;
            public Bounds StaticBounds;
            // The staticShadowCaster value after the last refresh. Another value in a poll: other code changed it.
            public bool StaticFlag;
            // The ShadowMotionOverride of the renderer's object (Automatic without one), read at each refresh.
            public LoogaSoft.Instancing.InstanceShadowMotion Motion;
            public int[] Handles = Array.Empty<int>();
            public bool Live;
            // The world matrix of the last scan. Fixed: a static batch member, which cannot move (not scanned).
            public Matrix4x4 Matrix;
            public bool Fixed;
            // The time of the last move and the moves in a row (each within MoveGapSeconds of the last).
            public double LastMoveTime = double.NegativeInfinity;
            public int MoveRun;
            // It moved less than RestSeconds ago (GetCasters).
            public bool Moves;
            // A generated renderer (GeneratedShadowCasters). When it is never saved, the source can take it over in
            // every mode, so the scene draws it also at rest.
            public bool Generated;
            // True while the source holds staticShadowCaster off on a generated renderer that the scene cannot draw
            // (a material without DOTS instancing): the engine draws it each frame instead of caching it.
            public bool StaticCleared;
        }

        private readonly LoogaShadowCasterScene _scene;
        private readonly List<Entry> _entries = new();
        private readonly Dictionary<MeshRenderer, int> _indices = new();
        private readonly List<int> _changed = new();
        // Entries that leave the source after a poll: destroyed renderers and renderers that another system draws.
        private readonly List<Entry> _released = new();
        // Renderers that left the static path because they move (the scene or the engine draws them each frame).
        private readonly List<Entry> _moving = new();
        private readonly bool _takeOver;
        // The entries that the scan checks (all but the static batch members) and the static batch members, by entry
        // index. They are rebuilt after a track, an untrack or a change of a renderer's static batch state.
        private readonly List<int> _scanEntries = new();
        private readonly List<int> _fixedEntries = new();
        private Transform[] _scanTransforms = Array.Empty<Transform>();
        private TransformAccessArray _transforms;
        private NativeList<float4x4> _matrices;
        private NativeList<bool> _moved;
        private bool _transformsDirty = true;
        private int _pollCursor;
        private int _fixedCursor;
        private bool _marksSuspended;
        private bool _tracksGenerated;
        private static readonly List<Renderer> s_Generated = new();

        /// <summary>Creates a source for a scene.</summary>
        /// <param name="scene">
        /// The scene that receives the submeshes of the renderers that the source takes over. It can be null without
        /// take-over (then generated renderers keep the engine path too).
        /// </param>
        /// <param name="takeOver">
        /// True: tracked renderers stop casting through the engine and the scene draws them, at rest too. Use it only
        /// where their changed shadow mode is not saved (Play mode and players). False (Edit mode): the source marks
        /// resting scene renderers as static shadow casters and the scene draws a copy of them (with a scene), and
        /// moving renderers stay engine-dynamic. Generated renderers that are never saved go to the scene in both
        /// cases (<see cref="TrackGenerated"/>).
        /// </param>
        public LoogaShadowRendererSource(LoogaShadowCasterScene scene, bool takeOver)
        {
            if (takeOver && scene == null)
                throw new ArgumentNullException(nameof(scene));

            _scene = scene;
            _takeOver = takeOver;
            _matrices = new NativeList<float4x4>(64, Allocator.Persistent);
            _moved = new NativeList<bool>(64, Allocator.Persistent);
            LoogaSoft.Instancing.ShadowMotionOverride.Changed += OnShadowMotionChanged;
        }

        /// <summary>
        /// Tracks the marked generated renderers (<see cref="LoogaSoft.Instancing.GeneratedShadowCasters"/>) and the
        /// ones that are marked later. With a scene, the scene draws those that are never saved (hidden generated
        /// objects, and all of them in Play mode and players). The others keep the engine path.
        /// </summary>
        public void TrackGenerated()
        {
            if (_tracksGenerated)
                return;

            _tracksGenerated = true;
            LoogaSoft.Instancing.GeneratedShadowCasters.Marked += OnGeneratedMarked;
            LoogaSoft.Instancing.GeneratedShadowCasters.Unmarked += OnGeneratedUnmarked;
            LoogaSoft.Instancing.GeneratedShadowCasters.GetMarked(s_Generated);
            foreach (Renderer renderer in s_Generated)
            {
                OnGeneratedMarked(renderer);
            }

            s_Generated.Clear();
        }

        /// <summary>The number of tracked renderers.</summary>
        public int Count => _entries.Count;

        /// <summary>
        /// The number of renderers whose shadows the scene draws (moving, or at rest where it can), copies included.
        /// </summary>
        public int LiveCount { get; private set; }

        /// <summary>
        /// The number of resting static shadow casters that the scene draws as a copy while the engine path stays
        /// (Edit mode).
        /// </summary>
        public int CopyCount { get; private set; }

        /// <summary>The number of tracked generated renderers (<see cref="TrackGenerated"/>).</summary>
        public int GeneratedCount { get; private set; }

        /// <summary>The number of renderers that the source marked as static shadow casters (at rest).</summary>
        public int StaticCount { get; private set; }

        /// <summary>
        /// Counts the tracked renderers that cast main-light shadows only through the engine path: drawn, with a shadow
        /// caster pass, and not drawn by the scene (moving in Edit mode, or a renderer that the scene cannot draw). It
        /// checks every entry, so call it for diagnostics only.
        /// </summary>
        public int CountEngineCasters()
        {
            int count = 0;
            foreach (Entry entry in _entries)
            {
                if (IsEngineCaster(entry))
                    count++;
            }

            return count;
        }

        /// <summary>
        /// Adds the renderers of <see cref="CountEngineCasters"/> to <paramref name="renderers"/>. For diagnostics only.
        /// </summary>
        public void GetEngineCasters(List<MeshRenderer> renderers)
        {
            foreach (Entry entry in _entries)
            {
                if (IsEngineCaster(entry))
                    renderers.Add(entry.Renderer);
            }
        }

        private static bool IsEngineCaster(Entry entry)
        {
            if (entry.Live || !entry.WasDrawn || entry.Mode == ShadowCastingMode.Off || entry.Renderer == null ||
                entry.Mesh == null || entry.Mesh.vertexCount == 0)
                return false;

            foreach (Material material in entry.Materials)
            {
                if (material != null && CastsShadows(material))
                    return true;
            }

            return false;
        }

        /// <summary>
        /// True when every tracked static shadow caster that the engine would draw has a copy in the scene (Edit mode). Its
        /// shadow then comes from the scene alone. Unity has no list of the untracked renderers.
        /// </summary>
        public bool CopiesEveryStaticCaster()
        {
            foreach (Entry entry in _entries)
            {
                if (entry.Live || !entry.WasDrawn || !entry.StaticFlag && !entry.StaticMarked ||
                    entry.Mode == ShadowCastingMode.Off || entry.Mesh == null || entry.Mesh.vertexCount == 0)
                {
                    continue;
                }

                foreach (Material material in entry.Materials)
                {
                    if (material != null && CastsShadows(material))
                        return false;
                }
            }

            return true;
        }

        /// <summary>True when the source tracks the renderer.</summary>
        public bool IsTracked(MeshRenderer renderer)
        {
            return renderer != null && _indices.ContainsKey(renderer);
        }

        /// <summary>True when the source tracks the renderer and holds its staticShadowCaster on (at rest).</summary>
        public bool IsStaticMarked(MeshRenderer renderer)
        {
            return renderer != null && _indices.TryGetValue(renderer, out int index) && _entries[index].StaticMarked;
        }

        /// <summary>Adds the renderers whose staticShadowCaster the source holds on to <paramref name="renderers"/>.</summary>
        public void GetStaticMarked(List<MeshRenderer> renderers)
        {
            foreach (Entry entry in _entries)
            {
                if (entry.StaticMarked && entry.Renderer != null)
                {
                    renderers.Add(entry.Renderer);
                }
            }
        }

#if UNITY_EDITOR
        // The renderers that any source marked in this domain, until the save guard cleaned them while they had no mark.
        private static readonly HashSet<MeshRenderer> s_EverMarked = new();

        /// <summary>
        /// Adds the renderers that a source marked since the script load to <paramref name="renderers"/>, also the ones
        /// without a mark now. Unity can have recorded the mark as a prefab override before it went.
        /// </summary>
        public static void GetEverMarked(List<MeshRenderer> renderers)
        {
            s_EverMarked.RemoveWhere(renderer => renderer == null);
            renderers.AddRange(s_EverMarked);
        }

        /// <summary>Forgets the renderers of <see cref="GetEverMarked"/> that have no mark of the source now.</summary>
        public static void ClearEverMarked(LoogaShadowRendererSource source)
        {
            s_EverMarked.Clear();
            source?.GetStaticMarked(s_MarkedNow);
            s_EverMarked.UnionWith(s_MarkedNow);
            s_MarkedNow.Clear();
        }

        private static readonly List<MeshRenderer> s_MarkedNow = new();
#endif

        /// <summary>True from <see cref="SuspendStaticMarks"/> to the next <see cref="ResumeStaticMarks"/> or update.</summary>
        public bool StaticMarksSuspended => _marksSuspended;

        /// <summary>True when the source tracks the renderer and it moves (not on the static path).</summary>
        public bool IsMoving(MeshRenderer renderer)
        {
            if (renderer == null || !_indices.TryGetValue(renderer, out int index))
                return false;

            Entry entry = _entries[index];
            return entry.Live || _moving.Contains(entry);
        }

        /// <summary>
        /// The number of movable renderers that the state poll checks each frame. 0 (default): an eighth of them, at
        /// least 16, so a state change shows within about 8 frames. Static batch members cannot move; the poll checks
        /// a thirty-second of them (at least 4) in each frame.
        /// </summary>
        public int PollPerFrame { get; set; }

        /// <summary>
        /// Tracks the shadow-casting MeshRenderers of the loaded scenes. Renderers that Looga Instancing draws
        /// (forceRenderingOff) are skipped. Disabled renderers on active objects are tracked and join the scene when
        /// they are enabled.
        /// </summary>
        /// <param name="includeInactive">
        /// True: also track renderers on inactive objects, so they join the scene when they become active. Each
        /// tracked renderer adds to the state poll (Kubera: 7,144 tracked renderers cost 0.40 ms per frame, 437 cost
        /// 0.04 ms). False (default): an inactive renderer keeps the engine path when it becomes active.
        /// </param>
        public void TrackScenes(bool includeInactive = false)
        {
            foreach (MeshRenderer renderer in LoogaSoft.Instancing.UnityObjects.FindAll<MeshRenderer>(
                includeInactive ? FindObjectsInactive.Include : FindObjectsInactive.Exclude))
            {
                if (!renderer.forceRenderingOff && renderer.shadowCastingMode != ShadowCastingMode.Off)
                {
                    Track(renderer);
                }
            }
        }

        /// <summary>Tracks a renderer. A renderer that cannot use the scene keeps the engine path.</summary>
        public void Track(MeshRenderer renderer)
        {
            Track(renderer, false);
        }

        private void Track(MeshRenderer renderer, bool generated)
        {
            if (renderer == null || _indices.ContainsKey(renderer))
                return;
            if (renderer.shadowCastingMode == ShadowCastingMode.Off || IsInPreviewScene(renderer))
                return;

            var entry = new Entry
            {
                Renderer = renderer,
                Filter = renderer.GetComponent<MeshFilter>(),
                Mode = renderer.shadowCastingMode,
                Generated = generated
            };
            if (generated)
                GeneratedCount++;
            entry.Matrix = renderer.localToWorldMatrix;
            _indices.Add(renderer, _entries.Count);
            _entries.Add(entry);
            _transformsDirty = true;
            Refresh(entry);
        }

        /// <summary>Stops tracking a renderer and restores its shadow casting mode.</summary>
        public void Untrack(MeshRenderer renderer)
        {
            if (renderer == null || !_indices.TryGetValue(renderer, out int index))
                return;

            Remove(index);
        }

        /// <summary>
        /// Sets staticShadowCaster back to false on every renderer that the source marked, for a save. The marks come
        /// back with <see cref="ResumeStaticMarks"/> or the next <see cref="Update"/>.
        /// </summary>
        public void SuspendStaticMarks()
        {
            _marksSuspended = true;
            SetStaticMarks(false);
        }

        /// <summary>Sets the marks again after <see cref="SuspendStaticMarks"/>.</summary>
        public void ResumeStaticMarks()
        {
            if (!_marksSuspended)
                return;

            _marksSuspended = false;
            SetStaticMarks(true);
        }

        /// <summary>
        /// Clears staticShadowCaster on an untracked renderer that is a copy of a marked renderer: a duplicate or a paste
        /// in the editor copies the mark. A copy has the mesh and materials of a marked renderer. When a tracked renderer
        /// with the same local transform (the original) is a static shadow caster of its own, the copy keeps the value.
        /// A copied own value that is cleared does no harm: the source marks the copy when it rests. Returns true when it
        /// cleared the value.
        /// </summary>
        public bool ClearCopiedMark(MeshRenderer copy)
        {
            if (copy == null || !copy.staticShadowCaster || _indices.ContainsKey(copy))
                return false;

            Mesh mesh = copy.TryGetComponent(out MeshFilter filter) ? filter.sharedMesh : null;
            copy.GetSharedMaterials(s_Materials);
            bool marked = false;
            foreach (Entry entry in _entries)
            {
                if (entry.Renderer == null || entry.Mesh != mesh || !SameMaterials(entry.Materials, s_Materials))
                    continue;

                if (HasSameLocalTransform(entry.Renderer.transform, copy.transform))
                {
                    // The original: its state decides.
                    marked = entry.StaticMarked;
                    break;
                }

                marked |= entry.StaticMarked;
            }

            s_Materials.Clear();
            if (!marked)
                return false;

            copy.staticShadowCaster = false;
            return true;
        }

        /// <summary>
        /// Updates the scene: moved renderers (transform scan) and a slice of the state poll. Call once per frame,
        /// after the scripts moved objects and before rendering.
        /// </summary>
        public void Update()
        {
            ResumeStaticMarks();
            if (_entries.Count == 0)
                return;

            if (_transformsDirty)
            {
                RebuildTransforms();
            }

            _changed.Clear();
            using (ScanMarker.Auto())
            {
                Scan();
            }

            double now = Time.realtimeSinceStartupAsDouble;
            foreach (int index in _changed)
            {
                Entry entry = _entries[index];
                if (entry.Renderer == null)
                    continue;

                entry.MoveRun = now - entry.LastMoveTime <= MoveGapSeconds ? entry.MoveRun + 1 : 1;
                entry.LastMoveTime = now;
                AddMover(entry);
                if (entry.StaticMarked && entry.MoveRun >= DynamicMoveRun)
                {
                    // Moving: the scene draws it from now on (or the engine, when the scene cannot).
                    Refresh(entry);
                    _moving.Add(entry);
                    continue;
                }

                if (entry.Live)
                {
                    // The change log of the scene marks the pages under the old and new bounds.
                    SetTransforms(entry);
                }

                if (entry.StaticMarked)
                {
                    // A single move: the caches redraw where it was and where it is.
                    Bounds region = entry.StaticBounds;
                    entry.StaticBounds = entry.Renderer.bounds;
                    region.Encapsulate(entry.StaticBounds);
                    LoogaSoft.Instancing.InstanceShadowSplits.NotifyStaticCastersChanged(region);
                }
            }

            if (_moving.Count > 0)
            {
                ReturnRestingToStatic(now);
            }

            RemoveRestingMovers(now);

            using (PollMarker.Auto())
            {
                Poll();
            }
        }

        /// <summary>Releases every renderer (restores the shadow modes) and the native memory.</summary>
        public void Dispose()
        {
            LoogaSoft.Instancing.ShadowMotionOverride.Changed -= OnShadowMotionChanged;
            if (_tracksGenerated)
            {
                LoogaSoft.Instancing.GeneratedShadowCasters.Marked -= OnGeneratedMarked;
                LoogaSoft.Instancing.GeneratedShadowCasters.Unmarked -= OnGeneratedUnmarked;
                _tracksGenerated = false;
            }

            GeneratedCount = 0;
            foreach (Entry entry in _entries)
            {
                Release(entry);
            }

            _entries.Clear();
            _moving.Clear();
            _movers.Clear();
            _indices.Clear();
            if (_transforms.isCreated)
            {
                _transforms.Dispose();
            }

            if (_matrices.IsCreated)
            {
                _matrices.Dispose();
                _moved.Dispose();
            }
        }

        // A moving renderer that rests RestSeconds goes back to the engine path as a static shadow caster.
        private void ReturnRestingToStatic(double now)
        {
            for (int index = _moving.Count - 1; index >= 0; index--)
            {
                Entry entry = _moving[index];
                if (entry.Renderer != null && now - entry.LastMoveTime < RestSeconds)
                    continue;

                _moving.RemoveAt(index);
                if (entry.Renderer == null)
                    continue;

                entry.MoveRun = 0;
                Refresh(entry);
            }
        }

        // Compares the world matrices of the movable renderers with the last scan and lists the moved entries in
        // _changed. A few renderers are compared on the main thread, many in a Burst job.
        private void Scan()
        {
            int count = _scanEntries.Count;
            if (count == 0)
                return;

            if (count <= MainThreadScanLimit)
            {
                for (int slot = 0; slot < count; slot++)
                {
                    Transform transform = _scanTransforms[slot];
                    if (transform == null)
                        continue;

                    Entry entry = _entries[_scanEntries[slot]];
                    Matrix4x4 matrix = transform.localToWorldMatrix;
                    // Exact comparison, as the job (the == operator of Matrix4x4 is approximate).
                    if (matrix.Equals(entry.Matrix))
                        continue;

                    entry.Matrix = matrix;
                    _changed.Add(_scanEntries[slot]);
                }

                return;
            }

            for (int slot = 0; slot < count; slot++)
            {
                _matrices[slot] = _entries[_scanEntries[slot]].Matrix;
            }

            new ScanJob { Matrices = _matrices.AsArray(), Moved = _moved.AsArray() }
                .ScheduleReadOnly(_transforms, ScanBatchSize).Complete();
            for (int slot = 0; slot < count; slot++)
            {
                if (!_moved[slot])
                    continue;

                _entries[_scanEntries[slot]].Matrix = _matrices[slot];
                _changed.Add(_scanEntries[slot]);
            }
        }

        // Checks a slice of the renderers for state changes that the transform scan cannot see: the movable renderers
        // at the poll rate, the static batch members at a lower rate.
        private void Poll()
        {
            int movable = _scanEntries.Count;
            int perFrame = PollPerFrame > 0 ? PollPerFrame : Mathf.Max(16, (movable + 7) / 8);
            int fixedPerFrame = Mathf.Max(4, (_fixedEntries.Count + FixedPollDivisor - 1) / FixedPollDivisor);
            for (int step = 0; step < Mathf.Min(perFrame, movable); step++)
            {
                _pollCursor = (_pollCursor + 1) % movable;
                PollEntry(_entries[_scanEntries[_pollCursor]]);
            }

            for (int step = 0; step < Mathf.Min(fixedPerFrame, _fixedEntries.Count); step++)
            {
                _fixedCursor = (_fixedCursor + 1) % _fixedEntries.Count;
                PollEntry(_entries[_fixedEntries[_fixedCursor]]);
            }

            foreach (Entry entry in _released)
            {
                int index = _entries.IndexOf(entry);
                if (index >= 0)
                {
                    Remove(index);
                }
            }

            _released.Clear();
        }

        private void PollEntry(Entry entry)
        {
            if (entry.Renderer == null)
            {
                // A destroyed renderer (a deleted or rebuilt object): the entry leaves the source.
                _released.Add(entry);
                return;
            }

            // Cheap checks first. The full eligibility check (passes, DOTS support) runs only on a change.
            MeshRenderer renderer = entry.Renderer;
            if (renderer.forceRenderingOff && !entry.ForcedOff)
            {
                // Another system draws the renderer now (Looga Instancing sets forceRenderingOff on its sources,
                // also after TrackScenes). The source stops tracking it, so it costs no more polls.
                _released.Add(entry);
                return;
            }

            bool drawn = IsDrawn(entry);
            bool newMode = entry.Taken ? !IsTakenOver(entry) : renderer.shadowCastingMode != entry.Mode;
            if (drawn != entry.WasDrawn || drawn && (newMode || renderer.staticShadowCaster != entry.StaticFlag ||
                HasNewGeometry(entry) || HasNewFilters(entry)))
            {
                // A changed state, a script set a new shadow mode, or other code changed staticShadowCaster (an Undo, a
                // prefab merge, the inspector).
                Refresh(entry);
            }
        }

        private void Refresh(Entry entry)
        {
            Apply(entry);
            entry.StaticFlag = entry.Renderer.staticShadowCaster;
        }

        // Puts the renderer on the path for its state: static shadow caster, the scene, or engine-dynamic.
        private void Apply(Entry entry)
        {
            CasterVersion++;
            MeshRenderer renderer = entry.Renderer;
            if (entry.Taken && !IsTakenOver(entry))
            {
                // A script set a new shadow mode: keep it for the restore.
                entry.Mode = renderer.shadowCastingMode;
            }

            RemoveInstances(entry);
            RestoreMode(entry);
            UnmarkStatic(entry);
            RestoreStatic(entry);
            // The renderer now has its own state.
            entry.Mode = renderer.shadowCastingMode;
            entry.WasDrawn = IsDrawn(entry);
            bool isFixed = renderer.isPartOfStaticBatch;
            if (isFixed != entry.Fixed)
            {
                entry.Fixed = isFixed;
                _transformsDirty = true;
            }

            entry.Layer = renderer.gameObject.layer;
            entry.RenderingLayerMask = renderer.renderingLayerMask;
            entry.Mesh = entry.Filter != null ? entry.Filter.sharedMesh : null;
            renderer.GetSharedMaterials(entry.Materials);
            entry.Motion = LoogaSoft.Instancing.ShadowMotionOverride.Get(renderer);
            if (!entry.WasDrawn)
                return;
            // Where the source can take the renderer over, the scene draws it, at rest too (light-space culling, so the
            // level caches do not depend on the camera). Else, at rest: the engine path as a static shadow caster, and
            // a scene copy where the scene can draw it. Moving, or a shader that moves vertices: the scene, or the
            // engine path when the scene cannot draw it.
            bool scene = CanTakeOver(entry) && IsEligible(entry);
            if (!scene && entry.Generated && CanTakeOver(entry))
            {
                // The scene cannot draw this generated renderer. A static mark would let the engine cache it with its
                // camera-dependent culling, so the engine draws it each frame.
                ClearStatic(entry);
                return;
            }

            if (scene)
            {
                AddInstances(entry);
                TakeOver(entry);
                return;
            }

            if ((renderer.isPartOfStaticBatch || entry.MoveRun < DynamicMoveRun) && MarkStatic(entry) &&
                CanCopy(entry))
            {
                // The engine caches the renderer with its camera-dependent culling. The copy adds what it left out.
                AddInstances(entry);
                CopyCount++;
            }
        }

        // The scene draws the submeshes of the renderer. A static batch member draws its own range of the combined
        // mesh. Its localToWorldMatrix is the space of that mesh: the batch root, or identity without a root.
        private void AddInstances(Entry entry)
        {
            MeshRenderer renderer = entry.Renderer;
            GetSubMeshes(entry, out int first, out int count);
            Matrix4x4 matrix = renderer.localToWorldMatrix;
            Bounds bounds = renderer.bounds;
            LoogaShadowCasterLod lod = GetLod(renderer);
            int casting = 0;
            for (int index = 0; index < count; index++)
            {
                if (CastsShadows(entry.Materials[index]))
                    casting++;
            }

            var handles = new int[casting];
            int handle = 0;
            for (int index = 0; index < count; index++)
            {
                // A submesh without a shadow caster pass casts nothing (IsEligible).
                if (!CastsShadows(entry.Materials[index]))
                    continue;

                handles[handle++] = _scene.Add(new LoogaShadowCasterInstance
                {
                    Mesh = entry.Mesh,
                    SubMesh = first + index,
                    Material = entry.Materials[index],
                    LocalToWorld = matrix,
                    WorldBounds = bounds,
                    Lod = lod,
                    TwoSided = entry.Mode == ShadowCastingMode.TwoSided,
                    Layer = entry.Layer,
                    RenderingLayerMask = entry.RenderingLayerMask
                });
            }

            entry.Handles = handles;
            entry.Live = true;
            LiveCount++;
        }

        private void SetTransforms(Entry entry)
        {
            Matrix4x4 matrix = entry.Renderer.localToWorldMatrix;
            Bounds bounds = entry.Renderer.bounds;
            foreach (int handle in entry.Handles)
            {
                _scene.SetTransform(handle, matrix, bounds);
            }
        }

        // The submeshes of the renderer in its mesh: all of them, or the range that a static batch member owns in the
        // combined mesh (one per material).
        private static void GetSubMeshes(Entry entry, out int first, out int count)
        {
            if (entry.Renderer.isPartOfStaticBatch)
            {
                first = entry.Renderer.subMeshStartIndex;
                count = entry.Materials.Count;
                return;
            }

            first = 0;
            count = Mathf.Min(entry.Mesh.subMeshCount, entry.Materials.Count);
        }

        // A resting static shadow caster that the scene can draw as a copy (Edit mode). A LOD group member has none:
        // the engine draws its camera LOD, so the cache would hold two LODs.
        private bool CanCopy(Entry entry)
        {
            return _scene != null && entry.Renderer.staticShadowCaster && !entry.Renderer.isPartOfStaticBatch &&
                IsEligible(entry) && entry.Renderer.GetComponentInParent<LODGroup>() == null;
        }

        // Releases an entry and swaps the last entry into its place, so the arrays stay dense. A destroyed renderer
        // keeps its instance ID, so the dictionary still finds it.
        private void Remove(int index)
        {
            CasterVersion++;
            Entry entry = _entries[index];
            Release(entry);
            if (entry.Generated)
                GeneratedCount--;
            int last = _entries.Count - 1;
            _entries[index] = _entries[last];
            _indices[_entries[index].Renderer] = index;
            _entries.RemoveAt(last);
            _indices.Remove(entry.Renderer);
            _moving.Remove(entry);
            _transformsDirty = true;
        }

        private void Release(Entry entry)
        {
            RemoveInstances(entry);
            RestoreMode(entry);
            UnmarkStatic(entry);
            RestoreStatic(entry);
        }

        private static void ClearStatic(Entry entry)
        {
            if (!entry.Renderer.staticShadowCaster)
                return;

            entry.Renderer.staticShadowCaster = false;
            entry.StaticCleared = true;
            // The caches hold the renderer. They must redraw where it is.
            LoogaSoft.Instancing.InstanceShadowSplits.NotifyStaticCastersChanged(entry.Renderer.bounds);
        }

        private static void RestoreStatic(Entry entry)
        {
            if (!entry.StaticCleared)
                return;

            entry.StaticCleared = false;
            if (entry.Renderer == null)
                return;

            entry.Renderer.staticShadowCaster = true;
            LoogaSoft.Instancing.InstanceShadowSplits.NotifyStaticCastersChanged(entry.Renderer.bounds);
        }

        // A static batch member stays on the engine path as a static shadow caster, so the level caches keep it and
        // the scene draws nothing for it in the levels without a cache. Wind shaders stay dynamic: the caches would
        // freeze the wind. A renderer that is already a static shadow caster needs nothing.
        // Returns false when the renderer must stay dynamic (a material that moves vertices). A renderer that casts no
        // shadow or that is a static shadow caster of its own needs nothing.
        private bool MarkStatic(Entry entry)
        {
            if (entry.Mode == ShadowCastingMode.Off || entry.Mesh == null || entry.Renderer.staticShadowCaster)
                return true;
            if (entry.Motion == LoogaSoft.Instancing.InstanceShadowMotion.Animated)
                return false;

            // A ShadowMotionOverride with Static caches the renderer with frozen shader motion.
            foreach (Material material in entry.Materials)
            {
                if (material == null ||
                    entry.Motion != LoogaSoft.Instancing.InstanceShadowMotion.Static && CanDeform(material))
                    return false;
            }

            entry.Renderer.staticShadowCaster = true;
            entry.StaticMarked = true;
#if UNITY_EDITOR
            s_EverMarked.Add(entry.Renderer);
#endif
            entry.StaticBounds = entry.Renderer.bounds;
            StaticCount++;
            // The caches did not hold the renderer before. They must draw it.
            LoogaSoft.Instancing.InstanceShadowSplits.NotifyStaticCastersChanged(entry.StaticBounds);
            return true;
        }

        private void UnmarkStatic(Entry entry)
        {
            if (!entry.StaticMarked)
                return;

            entry.StaticMarked = false;
            StaticCount--;
            if (entry.Renderer != null)
            {
                entry.Renderer.staticShadowCaster = false;
            }

            // The caches hold the renderer. They must redraw where it was.
            LoogaSoft.Instancing.InstanceShadowSplits.NotifyStaticCastersChanged(entry.StaticBounds);
        }

        // True when the source may change the shadow mode of the renderer: take-over (Play mode and players), or a
        // generated renderer that is never saved.
        private bool CanTakeOver(Entry entry)
        {
            if (_scene == null)
                return false;
            if (_takeOver)
                return true;

            return entry.Generated &&
                (entry.Renderer.gameObject.hideFlags & HideFlags.DontSaveInEditor) == HideFlags.DontSaveInEditor;
        }

        private void OnGeneratedMarked(Renderer renderer)
        {
            if (renderer is not MeshRenderer meshRenderer || !meshRenderer)
                return;

            if (_indices.TryGetValue(meshRenderer, out int index))
            {
                Entry entry = _entries[index];
                if (!entry.Generated)
                {
                    entry.Generated = true;
                    GeneratedCount++;
                }

                Refresh(entry);
                return;
            }

            Track(meshRenderer, true);
        }

        private void OnGeneratedUnmarked(Renderer renderer)
        {
            if (renderer is MeshRenderer meshRenderer && meshRenderer &&
                _indices.TryGetValue(meshRenderer, out int index) && _entries[index].Generated)
                Remove(index);
        }

        // A renderer that the engine draws (camera or shadows). A Shadows Only renderer that the source took over
        // has forceRenderingOff from the source.
        private static bool IsDrawn(Entry entry)
        {
            MeshRenderer renderer = entry.Renderer;
            return renderer.enabled && renderer.gameObject.activeInHierarchy &&
                (!renderer.forceRenderingOff || entry.ForcedOff);
        }

        // The engine path is off. Shadows Only renderers keep their mode and get forceRenderingOff.
        private static void TakeOver(Entry entry)
        {
            if (entry.Mode == ShadowCastingMode.ShadowsOnly)
            {
                entry.Renderer.forceRenderingOff = true;
                entry.ForcedOff = true;
            }
            else
            {
                entry.Renderer.shadowCastingMode = ShadowCastingMode.Off;
            }

            entry.Taken = true;
        }

        // False when a script changed the shadow mode of a renderer that the source took over.
        private static bool IsTakenOver(Entry entry)
        {
            return entry.Renderer.shadowCastingMode ==
                (entry.ForcedOff ? ShadowCastingMode.ShadowsOnly : ShadowCastingMode.Off);
        }

        private static bool HasNewFilters(Entry entry)
        {
            return entry.Renderer.gameObject.layer != entry.Layer ||
                entry.Renderer.renderingLayerMask != entry.RenderingLayerMask;
        }

        private void RemoveInstances(Entry entry)
        {
            foreach (int handle in entry.Handles)
            {
                _scene.Remove(handle);
            }

            entry.Handles = Array.Empty<int>();
            if (entry.Live)
            {
                LiveCount--;
                if (!entry.Taken)
                    CopyCount--;
            }

            entry.Live = false;
        }

        // Gives the engine path back. Only a renderer that the source took over changes.
        private static void RestoreMode(Entry entry)
        {
            if (!entry.Taken || entry.Renderer == null)
            {
                entry.Taken = false;
                entry.ForcedOff = false;
                return;
            }

            if (entry.ForcedOff)
            {
                entry.Renderer.forceRenderingOff = false;
            }
            else if (entry.Renderer.shadowCastingMode == ShadowCastingMode.Off && entry.Mode != ShadowCastingMode.Off)
            {
                entry.Renderer.shadowCastingMode = entry.Mode;
            }

            entry.Taken = false;
            entry.ForcedOff = false;
        }

        private static readonly List<Material> s_Materials = new();
        private static readonly List<MeshRenderer> s_MotionRenderers = new();

        // A ShadowMotionOverride changed: its renderers take their new path.
        private void OnShadowMotionChanged(LoogaSoft.Instancing.ShadowMotionOverride motion)
        {
            if (!motion)
                return;

            motion.GetComponents(s_MotionRenderers);
            foreach (MeshRenderer renderer in s_MotionRenderers)
            {
                if (_indices.TryGetValue(renderer, out int index))
                {
                    Refresh(_entries[index]);
                }
            }

            s_MotionRenderers.Clear();
        }

        private void SetStaticMarks(bool on)
        {
            foreach (Entry entry in _entries)
            {
                if (entry.StaticMarked && entry.Renderer != null)
                {
                    entry.Renderer.staticShadowCaster = on;
                }
            }
        }

        private static bool SameMaterials(List<Material> first, List<Material> second)
        {
            if (first.Count != second.Count)
                return false;

            for (int index = 0; index < first.Count; index++)
            {
                if (first[index] != second[index])
                    return false;
            }

            return true;
        }

        private static bool HasSameLocalTransform(Transform first, Transform second)
        {
            return first.localPosition == second.localPosition && first.localRotation == second.localRotation &&
                first.localScale == second.localScale;
        }

        // Prefab Mode and other preview scenes: a prefab save would keep the source's changes.
        private static bool IsInPreviewScene(MeshRenderer renderer)
        {
#if UNITY_EDITOR
            UnityEngine.SceneManagement.Scene scene = renderer.gameObject.scene;
            return scene.IsValid() && UnityEditor.SceneManagement.EditorSceneManager.IsPreviewScene(scene);
#else
            return false;
#endif
        }

        private static bool HasNewGeometry(Entry entry)
        {
            // A renderer without a filter or mesh draws nothing: it is not a change in each poll.
            Mesh mesh = entry.Filter != null ? entry.Filter.sharedMesh : null;
            if (mesh != entry.Mesh)
                return true;

            entry.Renderer.GetSharedMaterials(s_Materials);
            if (s_Materials.Count != entry.Materials.Count)
                return true;

            for (int index = 0; index < s_Materials.Count; index++)
            {
                if (s_Materials[index] != entry.Materials[index])
                    return true;
            }

            return false;
        }

        // A renderer can use the scene when it is drawn, casts shadows, has a mesh with a material for each of its
        // submeshes, and each material has a ShadowCaster pass that supports DOTS instancing and no shader motion
        // (wind). The scene caches its casters in every cached level, so wind casters keep the engine path and draw
        // each frame.
        private static bool IsEligible(Entry entry)
        {
            if (entry.Mode == ShadowCastingMode.Off || entry.Mesh == null ||
                entry.Motion == LoogaSoft.Instancing.InstanceShadowMotion.Animated)
                return false;

            GetSubMeshes(entry, out int first, out int count);
            if (count == 0 || first + count > entry.Mesh.subMeshCount ||
                !entry.Renderer.isPartOfStaticBatch && entry.Materials.Count < entry.Mesh.subMeshCount)
                return false;

            // A material without a shadow caster pass casts no shadow on any path, so the scene skips its submesh
            // (AddInstances). The renderer needs at least one submesh that casts.
            bool casts = false;
            foreach (Material material in entry.Materials)
            {
                if (material != null && !CastsShadows(material))
                    continue;

                if (material == null || !SupportsDotsInstancing(material.shader) || CanDeform(material))
                    return false;

                casts = true;
            }

            return casts;
        }

        private static bool CastsShadows(Material material)
        {
            return material.FindPass("ShadowCaster") >= 0;
        }

        private static readonly Dictionary<Shader, bool> s_DotsShaders = new();

        // The material values decide it, and an edit can change them. Only a state refresh calls it, so it has no cache.
        private static bool CanDeform(Material material)
        {
            return LoogaSoft.Instancing.InstanceShaderInspection.CanDeform(material);
        }

        private static bool SupportsDotsInstancing(Shader shader)
        {
            if (s_DotsShaders.TryGetValue(shader, out bool supported))
                return supported;

            supported = Array.IndexOf(shader.keywordSpace.keywordNames, "DOTS_INSTANCING_ON") >= 0;
            s_DotsShaders.Add(shader, supported);
            return supported;
        }

        // The LOD band of a LOD group member, independent of the camera: the last LOD never culls.
        private static LoogaShadowCasterLod GetLod(MeshRenderer renderer)
        {
            LODGroup group = renderer.GetComponentInParent<LODGroup>();
            if (group == null)
                return default;

            LOD[] lods = group.GetLODs();
            Vector3 scale = group.transform.lossyScale;
            float size = group.size * Mathf.Max(Mathf.Max(Mathf.Abs(scale.x), Mathf.Abs(scale.y)), Mathf.Abs(scale.z)) *
                QualitySettings.lodBias;
            for (int lod = 0; lod < lods.Length; lod++)
            {
                if (Array.IndexOf(lods[lod].renderers, renderer) < 0)
                    continue;

                return new LoogaShadowCasterLod
                {
                    Size = size,
                    Lowest = lod == lods.Length - 1 ? 0f : lods[lod].screenRelativeTransitionHeight,
                    Highest = lod == 0 ? float.MaxValue : lods[lod - 1].screenRelativeTransitionHeight
                };
            }

            return default;
        }

        // Splits the entries into the scanned (movable) ones and the static batch members, and builds the scan data.
        private void RebuildTransforms()
        {
            // Destroyed renderers leave first: the scan cannot use their transforms. From the end, because Remove
            // moves the last entry into the free place.
            for (int index = _entries.Count - 1; index >= 0; index--)
            {
                if (_entries[index].Renderer == null)
                {
                    Remove(index);
                }
            }

            _transformsDirty = false;
            _scanEntries.Clear();
            _fixedEntries.Clear();
            for (int index = 0; index < _entries.Count; index++)
            {
                (_entries[index].Fixed ? _fixedEntries : _scanEntries).Add(index);
            }

            // The poll goes on from where it was: a reset after each untrack would check the same entries again.
            _pollCursor = _scanEntries.Count > 0 ? _pollCursor % _scanEntries.Count : 0;
            _fixedCursor = _fixedEntries.Count > 0 ? _fixedCursor % _fixedEntries.Count : 0;
            _scanTransforms = new Transform[_scanEntries.Count];
            _matrices.Clear();
            _moved.Clear();
            for (int slot = 0; slot < _scanEntries.Count; slot++)
            {
                Entry entry = _entries[_scanEntries[slot]];
                _scanTransforms[slot] = entry.Renderer != null ? entry.Renderer.transform : null;
                _matrices.Add(entry.Matrix);
                _moved.Add(false);
            }

            if (_transforms.isCreated)
            {
                _transforms.Dispose();
            }

            _transforms = new TransformAccessArray(_scanTransforms);
        }

        // Compares each world matrix with the stored one and stores the new one.
        [BurstCompile]
        private struct ScanJob : IJobParallelForTransform
        {
            public NativeArray<float4x4> Matrices;
            public NativeArray<bool> Moved;

            public void Execute(int index, TransformAccess transform)
            {
                if (!transform.isValid)
                {
                    Moved[index] = false;
                    return;
                }

                float4x4 matrix = transform.localToWorldMatrix;
                bool moved = math.any(matrix.c0 != Matrices[index].c0) || math.any(matrix.c1 != Matrices[index].c1) ||
                    math.any(matrix.c2 != Matrices[index].c2) || math.any(matrix.c3 != Matrices[index].c3);
                Moved[index] = moved;
                if (moved)
                {
                    Matrices[index] = matrix;
                }
            }
        }
    }
}
