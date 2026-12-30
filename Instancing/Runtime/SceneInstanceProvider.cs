using System;
using System.Collections.Generic;
using UnityEngine;
using UnityEngine.Rendering;

namespace LoogaSoft.Instancing
{
    /// <summary>Render explicit scene roots through BRG. Keep scripts, colliders and source materials intact.</summary>
    [ExecuteAlways, DisallowMultipleComponent]
    [UnityEngine.Scripting.APIUpdating.MovedFrom(true, "LoogaSoft.Terrain.Instances", "LoogaSoft.Terrain.Instances", "SceneInstanceProvider")]
    public sealed class SceneInstanceProvider : MonoBehaviour, IInstanceSourceAdapter
    {
        [SerializeField] private GameObject[] _sources = Array.Empty<GameObject>();
        [SerializeField] private InstanceMaterialProfile _materialProfile;
        [SerializeField, Min(1)] private float _maxDistance = 1000;
        [SerializeField] private string _worldSourceId = Guid.NewGuid().ToString("N");
        [SerializeField, Tooltip("Check every source each frame for movement and for hierarchy, material and LOD " +
            "changes. Turn off for static sources whose owner reconfigures the provider after each change.")]
        private bool _trackSourceChanges = true;
        [SerializeField, Tooltip("The plants of the sources darken the sky light below and in them (canopy sky " +
            "occlusion). Turn off for a mesh that holds many plants, for example the vines of a whole wall.")]
        private bool _occludesSky = true;
        private readonly List<InstancePrototype> _prototypes = new List<InstancePrototype>();
        private readonly List<Entry> _entries = new List<Entry>();
        // The deep source check (Changed) reads the LOD group (LODGroup.GetLODs allocates) and every part of an entry.
        // It checks one entry per frame in turn, and every entry after an editor change (s_EditorChanges).
        private int _nextDeepCheck;
#pragma warning disable 0414 // Only the editor reads it.
        private long _seenEditorChanges = -1;
#pragma warning restore 0414
#if UNITY_EDITOR
        private static long s_EditorChanges;
        private static bool s_EditorChangesWatched;

        // On the main thread (a MonoBehaviour static constructor can run on the loading thread).
        private static void WatchEditorChanges()
        {
            if (s_EditorChangesWatched) return;
            s_EditorChangesWatched = true;
            UnityEditor.ObjectChangeEvents.changesPublished += (ref UnityEditor.ObjectChangeEventStream _) =>
                s_EditorChanges++;
            UnityEditor.Undo.undoRedoPerformed += () => s_EditorChanges++;
        }
#endif
        private readonly Dictionary<int, InstanceRenderer> _renderers = new Dictionary<int, InstanceRenderer>();
        private readonly List<MeshRenderer> _scan = new List<MeshRenderer>();
        private readonly HashSet<Transform> _sourceSet = new HashSet<Transform>();
        private readonly HashSet<Transform> _nestedSources = new HashSet<Transform>();
        private readonly List<Material> _materials = new List<Material>();
        private bool _rebuildRequested;
        private bool _waitingForSceneLoad;
        private static readonly HashSet<MeshRenderer> _owners = new HashSet<MeshRenderer>();

        /// <summary>Number of scene roots currently submitted through BRG.</summary>
        public int ActiveSourceCount => _entries.Count;
        /// <summary>Number of distinct draw prototypes shared by this provider.</summary>
        public int PrototypeCount => _prototypes.Count;
        /// <summary>Reason a requested source stayed native, or null when all active sources are supported.</summary>
        public string Diagnostic { get; private set; }
        /// <summary>Warnings for renderers or components that remain on their native path.</summary>
        public string CompatibilityReport { get; private set; }
        /// <summary>
        /// When true, Synchronize checks every source each frame and rebuilds after a change. The check reads the
        /// hierarchy, transforms and material hashes of every source, so its cost grows with the population.
        /// When false, the provider changes only on Configure or Rebuild. Use false for static populations whose owner
        /// reconfigures the provider after each change, such as generated object outputs.
        /// </summary>
        public bool TrackSourceChanges
        {
            get => _trackSourceChanges;
            set => _trackSourceChanges = value;
        }
        /// <summary>
        /// The plants of the sources darken the sky light below and in them (<see cref="InstanceRenderer.OccludesSky"/>).
        /// The next Configure or Rebuild uses a new value.
        /// </summary>
        public bool OccludesSky
        {
            get => _occludesSky;
            set => _occludesSky = value;
        }
        /// <summary>Current mixed Looga/native ownership for configured active scene roots.</summary>
        public InstanceSourceAdapterStatus SourceStatus
        {
            get
            {
                int requested = 0;
                foreach (GameObject source in _sources)
                {
                    if (source && source.activeInHierarchy) requested++;
                }
                int owned = isActiveAndEnabled ? Mathf.Min(_entries.Count, requested) : 0;
                return new InstanceSourceAdapterStatus(requested, owned, requested - owned, false, Diagnostic);
            }
        }

        private sealed class Entry
        {
            internal GameObject Root;
            internal InstanceRenderer Renderer;
            internal InstanceHandle Handle;
            internal Matrix4x4 Matrix;
            internal Snapshot[] Parts;
            internal LODGroup Group;
            internal LOD[] Lods;
            internal LODFadeMode Fade;
            internal bool Animated;
            internal Vector3 Center;
            internal float Size;
        }

        private sealed class Snapshot
        {
            internal MeshRenderer Source;
            internal Mesh Mesh;
            internal Material[] Materials;
            internal Shader[] Shaders;
            internal int[] MaterialCrc;
            internal Matrix4x4 Local;
            internal bool Enabled;
            internal bool Active;
            internal bool Owned;
            internal int Layer;
            internal int Lightmap;
            internal Vector4 LightmapST;
            internal ShadowCastingMode Shadows;
            internal bool ReceiveShadows;
            internal uint RenderingLayers;
        }

        /// <summary>Set explicit scene roots. Nested roots and duplicate ownership are rejected.</summary>
        public void Configure(GameObject[] sources, InstanceMaterialProfile profile = null, float maxDistance = 1000)
        {
            if (!float.IsFinite(maxDistance) || maxDistance <= 0)
            {
                throw new ArgumentOutOfRangeException(nameof(maxDistance));
            }
            Release();
            _sources = sources == null ? Array.Empty<GameObject>() : (GameObject[])sources.Clone();
            _materialProfile = profile;
            _maxDistance = maxDistance;
            if (isActiveAndEnabled)
            {
                Rebuild();
            }
        }

        private void OnEnable()
        {
            Rebuild();
        }

        private void OnDisable()
        {
#if UNITY_EDITOR
            UnityEditor.EditorApplication.delayCall -= OnSceneLoadDelay;
#endif
            Release();
        }

        private void OnDestroy()
        {
            Release();
        }

        private void OnValidate()
        {
            _rebuildRequested = true;
        }

        private void LateUpdate()
        {
            Synchronize();
        }

        /// <summary>Apply root movement. Source structure changes rebuild the provider before its next draw.</summary>
        public void Synchronize()
        {
            if (!isActiveAndEnabled) return;
            if (_rebuildRequested || _waitingForSceneLoad && SourceScenesLoaded())
            {
                Rebuild();
                return;
            }
            // Static sources: the owner calls Configure or Rebuild after a change.
            if (!_trackSourceChanges) return;
            int active = 0;
            foreach (var root in _sources)
            {
                if (root && root.activeInHierarchy)
                {
                    active++;
                }
            }
            // Unsupported sources stay native until an explicit rebuild or configuration change.
            if (Diagnostic == null && active != _entries.Count)
            {
                Rebuild();
                return;
            }
            bool checkAll = false;
#if UNITY_EDITOR
            WatchEditorChanges();
            checkAll = _seenEditorChanges != s_EditorChanges;
            _seenEditorChanges = s_EditorChanges;
#endif
            int deep = _entries.Count > 0 ? _nextDeepCheck % _entries.Count : 0;
            _nextDeepCheck = deep + 1;
            for (int index = 0; index < _entries.Count; index++)
            {
                Entry entry = _entries[index];
                bool changed = checkAll || index == deep ? Changed(entry) :
                    !entry.Root || !entry.Root.activeInHierarchy;
                if (changed)
                {
                    Rebuild();
                    return;
                }
                var matrix = entry.Root.transform.localToWorldMatrix;
                if (matrix != entry.Matrix)
                {
                    try
                    {
                        entry.Renderer.Update(entry.Handle, matrix);
                        entry.Matrix = matrix;
                    }
                    catch (ArgumentException)
                    {
                        Rebuild();
                        return;
                    }
                }
            }
            foreach (var renderer in _renderers.Values)
            {
                renderer.Flush();
            }
        }

        /// <summary>Re-read source hierarchy and material state. Unsupported roots retain native rendering.</summary>
        public void Rebuild()
        {
            Release();
            Diagnostic = null;
            CompatibilityReport = null;
            _rebuildRequested = false;
            _waitingForSceneLoad = false;
            if (!isActiveAndEnabled) return;
            FindNestedSources();
            foreach (var root in _sources)
            {
                if (!root || !root.activeInHierarchy)
                {
                    continue;
                }
                // OnEnable runs while the scene still loads. Synchronize builds these sources after the load.
                if (root.scene.IsValid() && !root.scene.isLoaded)
                {
                    _waitingForSceneLoad = true;
                    continue;
                }
                try
                {
                    ValidateRoot(root);
                    InstancePrototypeCompilation compilation = InstancePrototypeCompiler.Compile(root, _materialProfile);
                    if (!compilation.Succeeded)
                    {
                        throw new NotSupportedException(compilation.Summary);
                    }
                    foreach (InstancePrototypeDiagnostic diagnostic in compilation.Diagnostics)
                    {
                        // An Info diagnostic (an automatic virtual geometry fallback) is not a problem.
                        if (diagnostic.Severity != InstancePrototypeDiagnosticSeverity.Warning) continue;
                        CompatibilityReport = (CompatibilityReport == null ? string.Empty : CompatibilityReport + "\n") +
                            root.name + ": " + diagnostic;
                    }
                    var prototype = compilation.Prototype;
                    foreach (var existing in _prototypes)
                    {
                        if (existing.CanShareWith(prototype))
                        {
                            prototype = existing;
                            break;
                        }
                    }
                    if (!_prototypes.Contains(prototype))
                    {
                        _prototypes.Add(prototype);
                    }
                    var parts = Capture(root);
                    if (!_renderers.TryGetValue(root.layer, out var renderer))
                    {
                        renderer = new InstanceRenderer(layer: root.layer, worldSourceId: _worldSourceId + ":layer:" + root.layer,
                            worldContentKind: InstanceWorldContentKind.SceneObject)
                        {
                            MaxDistance = _maxDistance, OccludesSky = _occludesSky
                        };
                        _renderers.Add(root.layer, renderer);
                    }
                    int index = renderer.Register(prototype);
                    var matrix = root.transform.localToWorldMatrix;
                    var handle = renderer.Add(index, matrix);
                    var group = root.GetComponent<LODGroup>();
                    var entry = new Entry { Root = root, Renderer = renderer, Handle = handle, Matrix = matrix,
                        Parts = parts, Group = group, Lods = group ? group.GetLODs() : null,
                        Fade = group ? group.fadeMode : LODFadeMode.None, Animated = group && group.animateCrossFading,
                        Center = group ? group.localReferencePoint : Vector3.zero, Size = group ? group.size : 0 };
                    _entries.Add(entry);
                    foreach (var part in parts)
                    {
                        if (!part.Enabled || !part.Active)
                        {
                            continue;
                        }
                        _owners.Add(part.Source);
                        part.Owned = true;
                        part.Source.forceRenderingOff = true;
                    }
                }
                catch (Exception exception)
                {
                    Diagnostic = (Diagnostic == null ? "" : Diagnostic + "\n") + root.name + ": " + exception.Message;
                }
            }
            // One flush for all roots. A flush after each root sorted every population again, so a rebuild took
            // time that grew with the root count times the instance count (2,883 roots: 0.4 s).
            foreach (var renderer in _renderers.Values)
            {
                renderer.Flush();
            }
            if (_waitingForSceneLoad)
            {
                RequestSceneLoadRebuild();
            }
        }

        // In play mode, LateUpdate calls Synchronize each frame. Edit mode runs LateUpdate only after a scene change.
        private void RequestSceneLoadRebuild()
        {
#if UNITY_EDITOR
            if (Application.isPlaying) return;
            UnityEditor.EditorApplication.delayCall -= OnSceneLoadDelay;
            UnityEditor.EditorApplication.delayCall += OnSceneLoadDelay;
#endif
        }

        private void OnSceneLoadDelay()
        {
            if (!this || !isActiveAndEnabled || !_waitingForSceneLoad) return;
            if (SourceScenesLoaded())
            {
                Rebuild();
            }
            else
            {
                RequestSceneLoadRebuild();
            }
        }

        private bool SourceScenesLoaded()
        {
            foreach (var root in _sources)
            {
                if (root && root.scene.IsValid() && !root.scene.isLoaded) return false;
            }
            return true;
        }

        // Marks both roots of every nested pair. Each source walks its ancestors once, so the cost grows with the
        // source count times the hierarchy depth. A pairwise IsChildOf check took over a minute for 10,000 roots.
        private void FindNestedSources()
        {
            _nestedSources.Clear();
            _sourceSet.Clear();
            foreach (var source in _sources)
            {
                if (source) _sourceSet.Add(source.transform);
            }
            foreach (var source in _sources)
            {
                if (!source) continue;
                for (Transform ancestor = source.transform.parent; ancestor; ancestor = ancestor.parent)
                {
                    if (!_sourceSet.Contains(ancestor)) continue;
                    _nestedSources.Add(source.transform);
                    _nestedSources.Add(ancestor);
                }
            }
        }

        private void ValidateRoot(GameObject root)
        {
#if UNITY_EDITOR
            if (UnityEditor.SceneManagement.PrefabStageUtility.GetPrefabStage(root) != null)
            {
                throw new NotSupportedException("Prefab editing keeps native rendering.");
            }
#endif
            // A hidden object that a generator makes (HideFlags.DontSave) is in no scene. A prefab asset is in no scene too,
            // but it does not have the flag.
            bool generated = !root.scene.IsValid() && (root.hideFlags & HideFlags.DontSave) == HideFlags.DontSave;
            if (!generated && !root.scene.isLoaded)
            {
                throw new NotSupportedException("Use a loaded scene object.");
            }
            if (_nestedSources.Contains(root.transform))
            {
                throw new NotSupportedException("Nested source roots overlap.");
            }
            InstanceVirtualGeometryHost.ClaimSources(root);
            root.GetComponentsInChildren(true, _scan);
            foreach (var source in _scan)
            {
                if (_owners.Contains(source) || source.forceRenderingOff)
                {
                    throw new NotSupportedException("Another renderer owns this source.");
                }
                if (source.HasPropertyBlock())
                {
                    throw new NotSupportedException("MaterialPropertyBlock data needs an explicit instance-data adapter.");
                }
                if (source.gameObject.layer != root.layer)
                {
                    throw new NotSupportedException("All parts of a root must use the same layer.");
                }
                // Unity 6.7 deprecates Enlighten realtime GI, but renderers can still use it.
#pragma warning disable CS0618
                if (source.isPartOfStaticBatch || source.realtimeLightmapIndex >= 0 && source.realtimeLightmapIndex < 65534)
#pragma warning restore CS0618
                {
                    throw new NotSupportedException("Static batches and realtime lightmaps need a separate source adapter.");
                }
            }
        }

        private Snapshot[] Capture(GameObject root)
        {
            var parts = new Snapshot[_scan.Count];
            for (int i = 0; i < parts.Length; i++)
            {
                var source = _scan[i];
                var materials = source.sharedMaterials;
                var shaders = new Shader[materials.Length];
                var crc = new int[materials.Length];
                for (int m = 0; m < materials.Length; m++)
                {
                    shaders[m] = materials[m] ? materials[m].shader : null;
                    crc[m] = materials[m] ? materials[m].ComputeCRC() : 0;
                }
                parts[i] = new Snapshot { Source = source, Mesh = source.GetComponent<MeshFilter>()?.sharedMesh,
                    Materials = materials, Shaders = shaders, MaterialCrc = crc, Local = root.transform.worldToLocalMatrix * source.transform.localToWorldMatrix,
                    Enabled = source.enabled, Active = source.gameObject.activeInHierarchy, Layer = source.gameObject.layer,
                    Lightmap = source.lightmapIndex, LightmapST = source.lightmapScaleOffset, Shadows = source.shadowCastingMode,
                    ReceiveShadows = source.receiveShadows, RenderingLayers = source.renderingLayerMask };
            }
            return parts;
        }

        private bool Changed(Entry entry)
        {
            if (!entry.Root || !entry.Root.activeInHierarchy) return true;
            entry.Root.GetComponentsInChildren(true, _scan);
            if (_scan.Count != entry.Parts.Length || entry.Root.GetComponent<LODGroup>() != entry.Group) return true;
            if (entry.Group && (entry.Group.fadeMode != entry.Fade || entry.Group.animateCrossFading != entry.Animated ||
                entry.Group.localReferencePoint != entry.Center || entry.Group.size != entry.Size)) return true;
            if (entry.Group)
            {
                var lods = entry.Group.GetLODs();
                if (lods.Length != entry.Lods.Length) return true;
                for (int lod = 0; lod < lods.Length; lod++)
                {
                    var old = entry.Lods[lod];
                    var current = lods[lod];
                    if (current.screenRelativeTransitionHeight != old.screenRelativeTransitionHeight ||
                        current.fadeTransitionWidth != old.fadeTransitionWidth || current.renderers.Length != old.renderers.Length) return true;
                    for (int r = 0; r < current.renderers.Length; r++)
                    {
                        if (current.renderers[r] != old.renderers[r]) return true;
                    }
                }
            }
            for (int i = 0; i < _scan.Count; i++)
            {
                var source = _scan[i];
                var saved = entry.Parts[i];
                if (source != saved.Source || source.enabled != saved.Enabled || source.gameObject.activeInHierarchy != saved.Active ||
                    source.forceRenderingOff != saved.Owned || source.HasPropertyBlock() || source.gameObject.layer != saved.Layer ||
                    source.GetComponent<MeshFilter>()?.sharedMesh != saved.Mesh || source.lightmapIndex != saved.Lightmap ||
                    source.lightmapScaleOffset != saved.LightmapST || source.shadowCastingMode != saved.Shadows ||
                    source.receiveShadows != saved.ReceiveShadows || source.renderingLayerMask != saved.RenderingLayers) return true;
                // A moving root can change matrix roundoff. Compare the relative transform with a tolerance.
                var local = entry.Root.transform.worldToLocalMatrix * source.transform.localToWorldMatrix;
                for (int element = 0; element < 16; element++)
                {
                    if (Mathf.Abs(local[element] - saved.Local[element]) > 0.0001f) return true;
                }
                source.GetSharedMaterials(_materials);
                if (_materials.Count != saved.Materials.Length) return true;
                for (int m = 0; m < _materials.Count; m++)
                {
                    if (_materials[m] != saved.Materials[m] || !_materials[m] || _materials[m].shader != saved.Shaders[m] ||
                        _materials[m].renderQueue > 2500 || _materials[m].ComputeCRC() != saved.MaterialCrc[m]) return true;
                }
            }
            return false;
        }

        private void Release()
        {
            foreach (var renderer in _renderers.Values)
            {
                renderer.Dispose();
            }
            _renderers.Clear();
            foreach (var entry in _entries)
            {
                foreach (var part in entry.Parts)
                {
                    if (!part.Owned)
                    {
                        continue;
                    }
                    _owners.Remove(part.Source);
                    if (part.Source)
                    {
                        part.Source.forceRenderingOff = false;
                    }
                }
            }
            _entries.Clear();
            _prototypes.Clear();
        }
    }
}
