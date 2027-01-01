using System;
using System.Buffers.Binary;
using System.Collections.Generic;
using System.Runtime.InteropServices;
using UnityEngine;
using UnityEngine.Serialization;
using Object = UnityEngine.Object;

namespace LoogaSoft.Instancing
{
    /// <summary>
    /// Draws static placements of several prototypes through one renderer. Each entry has an owner object and a prototype.
    /// Placements have no identity, so a change replaces all placements of one entry.
    /// </summary>
    /// <remarks>
    /// A prototype whose materials all have the shader tag LoogaInstanceAppearance = Data gets placement data in
    /// _LoogaInstanceData: Y is the entry group plus a stable random value from 0 to 1 (both excluded), and ZW is the
    /// world XZ position of the placement root. All parts of the placement share these values. X stays 0.
    /// One renderer runs one culling callback for each view, so many prototypes cost less than one container each.
    /// Moving the set rebuilds the renderer. Use InstanceContainer for per-placement edits, proxies or visibility claims.
    /// An entry with colliders gets collider-only copies of all its placements. The set creates the copies when it is
    /// enabled and does not save them. The copies do not depend on the renderer.
    /// In a saved scene the placements are in a binary scene data asset (ISceneDataOwner), not in the scene file.
    /// </remarks>
    [ExecuteAlways, DisallowMultipleComponent]
    public sealed class InstanceSet : MonoBehaviour, IInstanceSourceAdapter, IAdaptiveQualityTarget, ISceneDataOwner,
        ISerializationCallbackReceiver
    {
        /// <summary>One local transform of an entry.</summary>
        [Serializable]
        public struct Placement
        {
            /// <summary>Local position in meters.</summary>
            public Vector3 Position;
            /// <summary>Local rotation in degrees.</summary>
            public Vector3 EulerAngles;
            /// <summary>Nonzero scale on each axis.</summary>
            public Vector3 Scale;
        }

        [Serializable]
        private sealed class Entry
        {
            public Object Owner;
            public GameObject Prototype;
            // The placements in memory. StoredPlacements is the serialized copy: it is empty while the scene data asset
            // holds the placements.
            [NonSerialized] public Placement[] Placements = Array.Empty<Placement>();
            [FormerlySerializedAs("Placements")] public Placement[] StoredPlacements = Array.Empty<Placement>();
            public bool Colliders;
            public int Group;
            // Effector values: one property name for each column, and one operation and value for each column and
            // placement, or one row for all placements.
            public string[] EffectorProperties = Array.Empty<string>();
            public InstanceEffectorOperation[] EffectorOperations = Array.Empty<InstanceEffectorOperation>();
            public Vector4[] EffectorValues = Array.Empty<Vector4>();
        }

        /// <summary>The largest entry group. Placement data stores the group in the whole part of a float.</summary>
        public const int MaxGroup = 255;
        // Scene data layout: magic, version, entry count, the placement count of each entry, then the placements of
        // all entries in entry order (raw Placement structs, little endian).
        private const int SceneDataMagic = 0x44534C49;
        private const int SceneDataVersion = 1;

        [SerializeField] private List<Entry> _entries = new();
        [SerializeField] private string _sourceId = Guid.NewGuid().ToString("N");
        [SerializeField] private InstanceWorldContentKind _worldContentKind = InstanceWorldContentKind.SceneObject;
        [SerializeField] private InstanceMaterialProfile _materialProfile;
        [SerializeField] private InstanceQualitySettings _quality = InstanceQualitySettings.Default;
        [SerializeField] private InstanceVisibilityMode _visibilityMode;
        [SerializeField, Min(1)] private float _maxDistance = 1000;
        [SerializeField, Min(0)] private float _shadowDistance = 1000;
        [SerializeField, Range(0, 7)] private int _minimumShadowLod;
        [SerializeField, Tooltip("Shared quality for each prototype, for example Looga Terrain vegetation settings. " +
            "Empty uses the quality of this set for all prototypes.")]
        private ScriptableObject _qualitySource;
        [SerializeField, HideInInspector] private SceneDataAsset _sceneData;
        // True when the placements differ from the scene data asset.
        private bool _sceneDataChanged;
        // True after a load that left the placements in the scene data asset: LoadSceneData reads them.
        private bool _sceneDataPending;
        private InstanceRenderer _renderer;
        // Renderer prototype index to the entry prefab that registered it. The quality source resolves the prefab.
        private readonly Dictionary<int, GameObject> _registered = new();
        private IInstanceQualitySource _subscribedQualitySource;
        private string _qualityDiagnostic;
        private readonly Dictionary<Entry, List<InstanceHandle>> _handles = new();
        private Matrix4x4 _worldMatrix;
        private int _layer;
        private bool _rebuildRequested = true;
        private float _adaptiveQualityScale = 1;
        private readonly InstanceSetColliders _colliders = new();
        private bool _collidersRequested = true;
        private Matrix4x4 _colliderMatrix;
        private Func<Vector3, bool> _colliderFilter;
        private readonly List<Placement> _colliderPlacements = new();
        private string _renderDiagnostic;
        private string _colliderDiagnostic;

        /// <summary>Active renderer, or null while disabled or empty.</summary>
        public InstanceRenderer Renderer => _renderer;
        /// <summary>Collider components in the collider copies of all entries.</summary>
        public int ColliderCount => _colliders.ColliderCount;
        /// <summary>Placements with collider copies. A prototype without colliders gets no copies.</summary>
        public int ColliderRootCount => _colliders.RootCount;
        /// <summary>Test of a world position that selects the placements with collider copies, or null for all.</summary>
        public Func<Vector3, bool> ColliderFilter => _colliderFilter;
        /// <summary>Number of owner and prototype entries.</summary>
        public int EntryCount => _entries.Count;
        /// <summary>Changes after each change of the placements in this session. Change tracking compares it.</summary>
        public int Revision { get; private set; }
        /// <summary>Placements in all entries.</summary>
        public int PlacementCount
        {
            get
            {
                LoadSceneData();
                int count = 0;
                foreach (Entry entry in _entries)
                {
                    count += entry.Placements.Length;
                }
                return count;
            }
        }
        /// <summary>Maximum camera distance in meters.</summary>
        public float MaxDistance => _maxDistance;
        /// <summary>Authored shadow distance in meters, before adaptive quality.</summary>
        public float ShadowDistance => _shadowDistance;
        /// <summary>Quality of all prototypes when the set has no quality source.</summary>
        public InstanceQualitySettings Quality => _quality;
        /// <summary>Shared per-prototype quality, or null. The object implements IInstanceQualitySource.</summary>
        public ScriptableObject QualitySource => _qualitySource;
        /// <summary>Last configuration, rendering, quality or collider failure, or null.</summary>
        public string Diagnostic => _renderDiagnostic ?? _qualityDiagnostic ?? _colliderDiagnostic;
        /// <summary>Each entry is one source population.</summary>
        public InstanceSourceAdapterStatus SourceStatus
        {
            get
            {
                int owned = _renderer != null && _renderer.RenderingEnabled ? _entries.Count : 0;
                return new InstanceSourceAdapterStatus(_entries.Count, owned, 0, false, Diagnostic);
            }
        }
        public SceneDataAsset SceneData => _sceneData;
        public bool SceneDataChanged => _sceneDataChanged || (!_sceneData && _entries.Count > 0);

        #region Built-in
        private void OnEnable()
        {
            LoadSceneData();
            InstancePrototypeCompiler.SourceAssetsChanged += OnSourceAssetsChanged;
            SubscribeQualitySource();
            _rebuildRequested = true;
            _collidersRequested = true;
            Synchronize();
        }

        private void OnValidate()
        {
            _rebuildRequested = true;
            _collidersRequested = true;
        }

        private void LateUpdate()
        {
            Synchronize();
        }

        private void OnDisable()
        {
            InstancePrototypeCompiler.SourceAssetsChanged -= OnSourceAssetsChanged;
            UnsubscribeQualitySource();
            Release();
            _colliders.Release();
        }
        #endregion

        // An edited prefab keeps its asset identity, so the entries stay the same. Rebuild to compile it again.
        private void OnSourceAssetsChanged(ICollection<EntityId> instanceIds)
        {
            foreach (Entry entry in _entries)
            {
                if (entry.Prototype && instanceIds.Contains(entry.Prototype.GetEntityId()))
                {
                    _rebuildRequested = true;
                    // The collider templates are copies of the old prefab.
                    _colliders.Release();
                    _collidersRequested = true;
                    return;
                }
            }
        }

        #region Entries
        /// <summary>
        /// Replace the placements of one owner and prototype. The entry gets no collider copies.
        /// An empty list removes the entry. Invalid input throws and leaves the set unchanged.
        /// </summary>
        public void SetEntry(Object owner, GameObject prototype, IReadOnlyList<Placement> placements)
        {
            SetEntry(owner, prototype, placements, false);
        }

        /// <summary>
        /// Replace the placements of one owner and prototype. An empty list removes the entry.
        /// Invalid input throws and leaves the set unchanged.
        /// </summary>
        /// <param name="colliders">True gives each placement a collider-only copy of the prototype colliders.</param>
        /// <param name="group">
        /// Group in the placement data, from 0 to MaxGroup, for example the stamp that owns the entry. 0 means none.
        /// </param>
        public void SetEntry(Object owner, GameObject prototype, IReadOnlyList<Placement> placements, bool colliders,
            int group = 0)
        {
            if (prototype == null)
            {
                throw new ArgumentNullException(nameof(prototype));
            }
            if (group < 0 || group > MaxGroup)
            {
                throw new ArgumentOutOfRangeException(nameof(group));
            }
            Placement[] copy = Copy(placements);
            int index = FindEntry(owner, prototype);
            if (copy.Length == 0)
            {
                if (index < 0) return;
                RemoveHandles(_entries[index]);
                _colliders.Remove(_entries[index]);
                _entries.RemoveAt(index);
                _sceneDataChanged = true;
                Revision++;
                _renderer?.Flush();
                return;
            }
            // Compile first, so an unsupported prototype leaves the current entry unchanged.
            InstancePrototype compiled = InstancePrototype.FromPrefab(prototype, _materialProfile);
            if (colliders && isActiveAndEnabled)
            {
                // An unsupported collider type throws here and also leaves the entry unchanged.
                _colliders.RequireTemplate(prototype, gameObject.scene);
            }
            Entry entry = index >= 0 ? _entries[index] : new Entry { Owner = owner, Prototype = prototype };
            if (index < 0)
            {
                _entries.Add(entry);
            }
            RemoveHandles(entry);
            entry.Placements = copy;
            entry.Colliders = colliders;
            entry.Group = group;
            _sceneDataChanged = true;
            Revision++;
            UpdateColliders(entry);
            if (_renderer != null && !_rebuildRequested)
            {
                AddHandles(entry, compiled, _renderer.Register(compiled), transform.localToWorldMatrix);
                _renderer.Flush();
                return;
            }
            _rebuildRequested = true;
            Synchronize();
        }

        /// <summary>Remove the entries of one owner whose prototype is not in the list.</summary>
        /// <param name="owner">Owner of the entries to check. Entries of other owners do not change.</param>
        /// <param name="keep">Prototypes that the owner keeps.</param>
        /// <returns>Number of removed entries.</returns>
        public int RemoveOtherPrototypes(Object owner, ICollection<GameObject> keep)
        {
            LoadSceneData();
            int removed = 0;
            for (int i = _entries.Count - 1; i >= 0; i--)
            {
                Entry entry = _entries[i];
                if (entry.Owner != owner || (keep != null && entry.Prototype && keep.Contains(entry.Prototype))) continue;
                RemoveHandles(entry);
                _colliders.Remove(entry);
                _entries.RemoveAt(i);
                removed++;
            }
            if (removed > 0)
            {
                _sceneDataChanged = true;
                Revision++;
                _renderer?.Flush();
            }
            return removed;
        }

        /// <summary>Remove the entries whose owner is not in the list. Entries of destroyed owners are also removed.</summary>
        /// <param name="keep">Owners that keep their entries.</param>
        /// <returns>Number of removed entries.</returns>
        public int RemoveOtherOwners(ICollection<Object> keep)
        {
            LoadSceneData();
            int removed = 0;
            for (int i = _entries.Count - 1; i >= 0; i--)
            {
                Entry entry = _entries[i];
                if (entry.Owner && keep != null && keep.Contains(entry.Owner)) continue;
                RemoveHandles(entry);
                _colliders.Remove(entry);
                _entries.RemoveAt(i);
                removed++;
            }
            if (removed > 0)
            {
                _sceneDataChanged = true;
                Revision++;
                _renderer?.Flush();
            }
            return removed;
        }

        /// <summary>Number of placements of one owner and prototype, or zero when the entry does not exist.</summary>
        public int GetPlacementCount(Object owner, GameObject prototype)
        {
            int index = FindEntry(owner, prototype);
            return index < 0 ? 0 : _entries[index].Placements.Length;
        }

        /// <summary>
        /// True when the entry has exactly these placements in this order and the same collider setting and group. Use it
        /// to skip a SetEntry that would change nothing. An empty list matches a missing entry.
        /// </summary>
        public bool MatchesEntry(Object owner, GameObject prototype, IReadOnlyList<Placement> placements, bool colliders,
            int group = 0)
        {
            int count = placements?.Count ?? 0;
            int index = FindEntry(owner, prototype);
            if (index < 0) return count == 0;
            Entry entry = _entries[index];
            if (entry.Colliders != colliders || entry.Group != group || entry.Placements.Length != count) return false;
            for (int i = 0; i < count; i++)
            {
                Placement current = entry.Placements[i];
                Placement other = placements[i];
                // Equals compares exact values. The == operators of Vector3 allow a small difference.
                if (!current.Position.Equals(other.Position) || !current.EulerAngles.Equals(other.EulerAngles) ||
                    !current.Scale.Equals(other.Scale)) return false;
            }
            return true;
        }

        /// <summary>
        /// Sets the effector values of one owner and prototype entry. The values stay with the entry when SetEntry
        /// replaces its placements. Empty properties return the placements to the material values.
        /// </summary>
        /// <param name="properties">One property name for each column. A material of the prototype must mark each
        /// property with [LoogaEffectorTarget].</param>
        /// <param name="operations">One row of columns for all placements, or one row for each placement in placement
        /// order. None keeps the material value of that placement.</param>
        /// <param name="values">Values in the same layout as the operations.</param>
        /// <returns>False when the entry does not exist.</returns>
        public bool SetEntryEffectors(Object owner, GameObject prototype, IReadOnlyList<string> properties,
            IReadOnlyList<InstanceEffectorOperation> operations, IReadOnlyList<Vector4> values)
        {
            int index = FindEntry(owner, prototype);
            if (index < 0) return false;

            Entry entry = _entries[index];
            ValidateEffectors(prototype, properties, operations, values, entry.Placements.Length);
            if (EffectorsEqual(entry, properties, operations, values)) return true;

            int columns = properties?.Count ?? 0;
            entry.EffectorProperties = columns == 0 ? Array.Empty<string>() : ToArray(properties);
            entry.EffectorOperations = columns == 0 ? Array.Empty<InstanceEffectorOperation>() : ToArray(operations);
            entry.EffectorValues = columns == 0 ? Array.Empty<Vector4>() : ToArray(values);
            if (_renderer != null && !_rebuildRequested && _handles.TryGetValue(entry, out List<InstanceHandle> handles))
            {
                ApplyEffectors(entry, handles);
                _renderer.Flush();
            }
            return true;
        }

        /// <summary>True when the entry has exactly these effector values. A missing entry matches no properties.</summary>
        public bool MatchesEntryEffectors(Object owner, GameObject prototype, IReadOnlyList<string> properties,
            IReadOnlyList<InstanceEffectorOperation> operations, IReadOnlyList<Vector4> values)
        {
            int index = FindEntry(owner, prototype);
            if (index < 0) return (properties?.Count ?? 0) == 0;

            return EffectorsEqual(_entries[index], properties, operations, values);
        }

        /// <summary>Number of placements of one prototype in the entries of all owners.</summary>
        public int CountPlacements(GameObject prototype)
        {
            LoadSceneData();
            int count = 0;
            foreach (Entry entry in _entries)
            {
                if (entry.Prototype == prototype)
                {
                    count += entry.Placements.Length;
                }
            }
            return count;
        }

        /// <summary>Add each distinct entry prototype to the list. Entries with a missing prefab are skipped.</summary>
        public void GetPrototypes(List<GameObject> prototypes)
        {
            foreach (Entry entry in _entries)
            {
                if (entry.Prototype && !prototypes.Contains(entry.Prototype))
                {
                    prototypes.Add(entry.Prototype);
                }
            }
        }

        /// <summary>Return an independent copy of the placements of one entry.</summary>
        public Placement[] CopyPlacements(Object owner, GameObject prototype)
        {
            int index = FindEntry(owner, prototype);
            return index < 0 ? Array.Empty<Placement>() : (Placement[])_entries[index].Placements.Clone();
        }

        /// <summary>Return an independent copy of the placements of a prototype of all owners.</summary>
        public Placement[] CopyPlacements(GameObject prototype)
        {
            LoadSceneData();
            var placements = new List<Placement>();
            foreach (Entry entry in _entries)
            {
                if (entry.Prototype == prototype) placements.AddRange(entry.Placements);
            }
            return placements.ToArray();
        }

        private int FindEntry(Object owner, GameObject prototype)
        {
            LoadSceneData();
            for (int i = 0; i < _entries.Count; i++)
            {
                if (_entries[i].Owner == owner && _entries[i].Prototype == prototype) return i;
            }
            return -1;
        }
        #endregion

        #region Scene Data
        public byte[] WriteSceneData()
        {
            LoadSceneData();
            int placementSize = Marshal.SizeOf<Placement>();
            long total = 12L + 4L * _entries.Count;
            foreach (Entry entry in _entries)
            {
                total += (long)entry.Placements.Length * placementSize;
            }
            if (total > int.MaxValue)
            {
                throw new InvalidOperationException("The placements of the set do not fit in one scene data asset.");
            }
            var data = new byte[total];
            var span = new Span<byte>(data);
            BinaryPrimitives.WriteInt32LittleEndian(span, SceneDataMagic);
            BinaryPrimitives.WriteInt32LittleEndian(span.Slice(4), SceneDataVersion);
            BinaryPrimitives.WriteInt32LittleEndian(span.Slice(8), _entries.Count);
            int offset = 12 + 4 * _entries.Count;
            for (int i = 0; i < _entries.Count; i++)
            {
                Placement[] placements = _entries[i].Placements;
                BinaryPrimitives.WriteInt32LittleEndian(span.Slice(12 + 4 * i), placements.Length);
                ReadOnlySpan<byte> bytes = MemoryMarshal.AsBytes(placements.AsSpan());
                bytes.CopyTo(span.Slice(offset));
                offset += bytes.Length;
            }
            return data;
        }

        public void OnSceneDataSaved(SceneDataAsset asset)
        {
            _sceneData = asset;
            _sceneDataChanged = false;
        }

        void ISerializationCallbackReceiver.OnBeforeSerialize()
        {
            // Unity may call this off the main thread, so only managed references are compared here.
            bool inAsset = _sceneDataPending || (!ReferenceEquals(_sceneData, null) && !_sceneDataChanged);
            foreach (Entry entry in _entries)
            {
                entry.StoredPlacements = inAsset ? Array.Empty<Placement>() : entry.Placements;
            }
        }

        void ISerializationCallbackReceiver.OnAfterDeserialize()
        {
            bool stored = false;
            foreach (Entry entry in _entries)
            {
                entry.Placements = entry.StoredPlacements ?? Array.Empty<Placement>();
                stored |= entry.Placements.Length > 0;
            }
            // Stored placements are newer than the asset, and the next save writes them to it. Without stored
            // placements the asset holds them. Assets cannot be read during deserialization: LoadSceneData reads them.
            _sceneDataChanged = stored;
            _sceneDataPending = !stored && _entries.Count > 0 && !ReferenceEquals(_sceneData, null);
        }

        private void LoadSceneData()
        {
            if (!_sceneDataPending) return;
            _sceneDataPending = false;
            if (!_sceneData)
            {
                Debug.LogError($"Instance set '{name}': the scene data asset with its placements is missing. " +
                    "The entries have no placements until they are set again.", this);
                return;
            }
            if (!ReadSceneData(_sceneData.Data))
            {
                foreach (Entry entry in _entries)
                {
                    entry.Placements = Array.Empty<Placement>();
                }
                Debug.LogError($"Instance set '{name}': the scene data asset '{_sceneData.name}' does not match the " +
                    "entries. The entries have no placements until they are set again.", this);
            }
        }

        private bool ReadSceneData(byte[] data)
        {
            var span = new ReadOnlySpan<byte>(data ?? Array.Empty<byte>());
            if (span.Length < 12 || BinaryPrimitives.ReadInt32LittleEndian(span) != SceneDataMagic ||
                BinaryPrimitives.ReadInt32LittleEndian(span.Slice(4)) != SceneDataVersion ||
                BinaryPrimitives.ReadInt32LittleEndian(span.Slice(8)) != _entries.Count) return false;

            int placementSize = Marshal.SizeOf<Placement>();
            long offset = 12L + 4L * _entries.Count;
            if (offset > span.Length) return false;
            for (int i = 0; i < _entries.Count; i++)
            {
                int count = BinaryPrimitives.ReadInt32LittleEndian(span.Slice(12 + 4 * i));
                long bytes = (long)count * placementSize;
                if (count < 0 || offset + bytes > span.Length) return false;
                _entries[i].Placements = MemoryMarshal.Cast<byte, Placement>(span.Slice((int)offset, (int)bytes))
                    .ToArray();
                offset += bytes;
            }
            return offset == span.Length;
        }
        #endregion

        #region Rendering
        /// <summary>Set the render settings of all entries. The set rebuilds its renderer once.</summary>
        /// <param name="kind">Spatial layout of the world visibility cells.</param>
        /// <param name="maxDistance">Maximum camera distance in meters. Use at least 1.</param>
        /// <param name="shadowDistance">Shadow distance in meters, before adaptive quality.</param>
        /// <param name="minimumShadowLod">Minimum LOD index for shadows, from 0 to 7.</param>
        /// <param name="quality">Quality controls for every prototype.</param>
        /// <param name="visibility">Visibility path of the renderer.</param>
        public void ConfigureRendering(InstanceWorldContentKind kind, float maxDistance, float shadowDistance,
            int minimumShadowLod, InstanceQualitySettings quality, InstanceVisibilityMode visibility)
        {
            ValidateDistances(maxDistance, shadowDistance);
            if (minimumShadowLod < 0 || minimumShadowLod > 7)
            {
                throw new ArgumentOutOfRangeException(nameof(minimumShadowLod));
            }
            quality.Validate(_entries.Exists(entry => entry.Prototype &&
                entry.Prototype.GetComponentsInChildren<Collider>(true).Length > 0));
            _worldContentKind = kind;
            _maxDistance = maxDistance;
            _shadowDistance = shadowDistance;
            _minimumShadowLod = minimumShadowLod;
            _quality = quality;
            _visibilityMode = visibility;
            _rebuildRequested = true;
            Synchronize();
        }

        /// <summary>
        /// Sets the maximum camera distance and the shadow distance of all entries, in meters. The same values do nothing.
        /// </summary>
        public void SetDistances(float maxDistance, float shadowDistance)
        {
            ValidateDistances(maxDistance, shadowDistance);
            if (maxDistance == _maxDistance && shadowDistance == _shadowDistance) return;

            _maxDistance = maxDistance;
            _shadowDistance = shadowDistance;
            _rebuildRequested = true;
            Synchronize();
        }

        private static void ValidateDistances(float maxDistance, float shadowDistance)
        {
            if (!float.IsFinite(maxDistance) || maxDistance < 1)
            {
                throw new ArgumentOutOfRangeException(nameof(maxDistance));
            }
            if (!float.IsFinite(shadowDistance) || shadowDistance < 0)
            {
                throw new ArgumentOutOfRangeException(nameof(shadowDistance));
            }
        }

        /// <summary>Rebuild after a transform, layer or settings change. A static, unchanged set does nothing.</summary>
        public void Synchronize()
        {
            if (!isActiveAndEnabled) return;
            LoadSceneData();
            SynchronizeColliders();
            if (!_rebuildRequested && transform.localToWorldMatrix == _worldMatrix && gameObject.layer == _layer) return;
            try
            {
                Rebuild();
                _renderDiagnostic = null;
            }
            catch (Exception exception)
            {
                // Keep the failure visible and retry after the next configuration change.
                _renderDiagnostic = exception.Message;
                Release();
                _rebuildRequested = false;
            }
        }

        /// <summary>Apply runtime quality without changing the authored quality.</summary>
        public void ApplyAdaptiveQuality(AdaptiveQualityState state)
        {
            _adaptiveQualityScale = state.Scale;
            if (_renderer == null) return;
            ApplyQuality();
            _renderer.ShadowDistance = _shadowDistance * Mathf.Lerp(0.55f, 1, _adaptiveQualityScale);
        }

        private void Rebuild()
        {
            Release();
            _rebuildRequested = false;
            _worldMatrix = transform.localToWorldMatrix;
            _layer = gameObject.layer;
            SubscribeQualitySource();
            if (_entries.Count == 0) return;
            if (!float.IsFinite(_maxDistance) || _maxDistance <= 0)
            {
                throw new ArgumentOutOfRangeException(nameof(_maxDistance));
            }
            var candidate = new InstanceRenderer(null, _layer, _sourceId, _worldContentKind)
            {
                MaxDistance = _maxDistance,
                ShadowDistance = _shadowDistance * Mathf.Lerp(0.55f, 1, _adaptiveQualityScale),
                MinimumShadowLod = _minimumShadowLod,
                VisibilityMode = _visibilityMode
            };
            _renderer = candidate;
            // Many entries can share a prototype. The space for all of them first, so the storage grows only once.
            var added = new List<(Entry Entry, InstancePrototype Prototype, int Index)>(_entries.Count);
            var counts = new Dictionary<int, int>();
            using (InstanceShaderInspection.ShareShaders())
            {
                foreach (Entry entry in _entries)
                {
                    if (entry.Prototype == null || entry.Placements.Length == 0) continue;
                    InstancePrototype prototype = InstancePrototype.FromPrefab(entry.Prototype, _materialProfile);
                    int index = _renderer.Register(prototype);
                    added.Add((entry, prototype, index));
                    counts.TryGetValue(index, out int count);
                    counts[index] = count + entry.Placements.Length;
                }
            }
            foreach (KeyValuePair<int, int> pair in counts)
            {
                _renderer.Reserve(pair.Key, pair.Value);
            }
            foreach ((Entry entry, InstancePrototype prototype, int index) in added)
            {
                AddHandles(entry, prototype, index, _worldMatrix);
            }
            _renderer.Flush();
        }

        private void AddHandles(Entry entry, InstancePrototype prototype, int index, Matrix4x4 world)
        {
            if (_registered.TryAdd(index, entry.Prototype))
            {
                SetPrototypeQuality(index, entry.Prototype);
            }
            if (!_handles.TryGetValue(entry, out List<InstanceHandle> handles))
            {
                handles = new List<InstanceHandle>(entry.Placements.Length);
                _handles.Add(entry, handles);
            }
            int first = handles.Count;
            Placement[] placements = entry.Placements;
            var matrices = new Matrix4x4[placements.Length];
            InstanceAppearance[] data = AcceptsPlacementData(prototype) ? new InstanceAppearance[placements.Length] : null;
            InstanceRenderer.ForEachBlock(placements.Length, (start, end) =>
            {
                for (int placement = start; placement < end; placement++)
                {
                    matrices[placement] = world * LocalMatrix(placements[placement]);
                    if (data != null) data[placement] = PlacementData(matrices[placement], entry.Group);
                }
            });
            _renderer.Add(index, matrices, data, handles);
            if (entry.EffectorProperties.Length > 0 && first == 0)
            {
                ApplyEffectors(entry, handles);
            }
        }

        // Writes the effector values of each placement. One row applies to all placements. A stored column that no
        // prototype material marks (the materials changed after the values were set) is skipped with a warning, so one
        // prototype does not stop the whole set.
        private void ApplyEffectors(Entry entry, List<InstanceHandle> handles)
        {
            int columns = entry.EffectorProperties.Length;
            var ids = new int[columns];
            var marked = new bool[columns];
            for (int column = 0; column < columns; column++)
            {
                ids[column] = Shader.PropertyToID(entry.EffectorProperties[column]);
                marked[column] = PrototypeMarks(entry.Prototype, ids[column]);
                if (!marked[column])
                {
                    Debug.LogWarning($"Looga Instancing: no material of {entry.Prototype.name} marks " +
                        $"{entry.EffectorProperties[column]} with [LoogaEffectorTarget]. Its placements keep the material " +
                        "value of that property.", this);
                }
            }
            var row = new List<InstanceEffectorValue>(columns);
            bool shared = entry.EffectorOperations.Length == columns;
            for (int placement = 0; placement < handles.Count; placement++)
            {
                int start = shared ? 0 : placement * columns;
                if (start + columns > entry.EffectorOperations.Length) break;

                row.Clear();
                for (int column = 0; column < columns; column++)
                {
                    InstanceEffectorOperation operation = entry.EffectorOperations[start + column];
                    if (operation == InstanceEffectorOperation.None || !marked[column]) continue;

                    row.Add(new InstanceEffectorValue(ids[column], operation, entry.EffectorValues[start + column]));
                }
                _renderer.SetEffectorValues(handles[placement], row.ToArray());
            }
        }

        // Invalid effector input throws and changes nothing.
        private static void ValidateEffectors(GameObject prototype, IReadOnlyList<string> properties,
            IReadOnlyList<InstanceEffectorOperation> operations, IReadOnlyList<Vector4> values, int placements)
        {
            int columns = properties?.Count ?? 0;
            if (columns == 0) return;

            int count = operations?.Count ?? 0;
            if (values == null || values.Count != count || (count != columns && count != columns * placements))
            {
                throw new ArgumentException("Effector operations and values must hold one row or one row for each " +
                    "placement.");
            }
            for (int column = 0; column < columns; column++)
            {
                if (!PrototypeMarks(prototype, Shader.PropertyToID(properties[column])))
                {
                    throw new ArgumentException("No material of " + prototype.name + " marks " + properties[column] +
                        " with [LoogaEffectorTarget].");
                }
            }
            for (int i = 0; i < count; i++)
            {
                // The value constructor rejects values that are not finite.
                _ = new InstanceEffectorValue(0, operations[i], values[i]);
            }
        }

        private static bool PrototypeMarks(GameObject prototype, int propertyId)
        {
            foreach (Renderer renderer in prototype.GetComponentsInChildren<Renderer>(true))
            {
                foreach (Material material in renderer.sharedMaterials)
                {
                    if (InstanceEffectorTargets.TryGet(material, propertyId, out _)) return true;
                }
            }
            return false;
        }

        private static bool EffectorsEqual(Entry entry, IReadOnlyList<string> properties,
            IReadOnlyList<InstanceEffectorOperation> operations, IReadOnlyList<Vector4> values)
        {
            int columns = properties?.Count ?? 0;
            if (entry.EffectorProperties.Length != columns) return false;
            if (columns == 0) return true;
            if (entry.EffectorOperations.Length != operations.Count || entry.EffectorValues.Length != values.Count)
            {
                return false;
            }
            for (int column = 0; column < columns; column++)
            {
                if (entry.EffectorProperties[column] != properties[column]) return false;
            }
            for (int i = 0; i < operations.Count; i++)
            {
                if (entry.EffectorOperations[i] != operations[i] || !entry.EffectorValues[i].Equals(values[i])) return false;
            }
            return true;
        }

        private static T[] ToArray<T>(IReadOnlyList<T> list)
        {
            var array = new T[list.Count];
            for (int i = 0; i < array.Length; i++)
            {
                array[i] = list[i];
            }
            return array;
        }

        private static bool AcceptsPlacementData(InstancePrototype prototype)
        {
            foreach (InstancePrototype.Part part in prototype.Parts)
            {
                if (InstanceShaderInspection.GetTag(part.Material, "LoogaInstanceAppearance") != "Data") return false;
            }
            return prototype.Parts.Length > 0;
        }

        // The random value comes from the root position in millimeters, so a rebuild gives each placement the same value.
        // It stays below 1, so the whole part of Y is the group.
        private static InstanceAppearance PlacementData(Matrix4x4 matrix, int group)
        {
            Vector3 root = matrix.GetColumn(3);
            uint hash = (uint)Mathf.RoundToInt(root.x * 1000f) * 73856093u ^
                (uint)Mathf.RoundToInt(root.y * 1000f) * 19349663u ^ (uint)Mathf.RoundToInt(root.z * 1000f) * 83492791u;
            hash ^= hash >> 16;
            hash *= 0x7feb352du;
            hash ^= hash >> 15;
            hash *= 0x846ca68bu;
            hash ^= hash >> 16;
            float random = ((hash & 0xffffu) + 1u) / 65538f;
            return new InstanceAppearance(Color.white, Color.white, new Vector4(0f, group + random, root.x, root.z));
        }

        private void RemoveHandles(Entry entry)
        {
            if (!_handles.Remove(entry, out List<InstanceHandle> handles) || _renderer == null) return;
            foreach (InstanceHandle handle in handles)
            {
                _renderer.Remove(handle);
            }
        }

        private void Release()
        {
            _renderer?.Dispose();
            _renderer = null;
            _registered.Clear();
            _handles.Clear();
        }
        #endregion

        #region Quality
        /// <summary>
        /// Use shared per-prototype quality, or null to use the quality of this set. The renderer keeps its placements.
        /// </summary>
        /// <param name="source">A ScriptableObject that implements IInstanceQualitySource, or null.</param>
        public void SetQualitySource(ScriptableObject source)
        {
            if (source && !(source is IInstanceQualitySource))
            {
                throw new ArgumentException("The quality source must implement IInstanceQualitySource.", nameof(source));
            }
            _qualitySource = source;
            if (!isActiveAndEnabled) return;
            SubscribeQualitySource();
            if (_renderer == null) return;
            ApplyQuality();
            _renderer.Flush();
        }

        private void SubscribeQualitySource()
        {
            IInstanceQualitySource source = _qualitySource ? _qualitySource as IInstanceQualitySource : null;
            if (source == _subscribedQualitySource) return;
            UnsubscribeQualitySource();
            if (source == null) return;
            source.Changed += OnQualitySourceChanged;
            _subscribedQualitySource = source;
        }

        private void UnsubscribeQualitySource()
        {
            if (_subscribedQualitySource == null) return;
            _subscribedQualitySource.Changed -= OnQualitySourceChanged;
            _subscribedQualitySource = null;
        }

        private void OnQualitySourceChanged()
        {
            if (_renderer == null) return;
            ApplyQuality();
            _renderer.Flush();
        }

        private void ApplyQuality()
        {
            _qualityDiagnostic = null;
            foreach (KeyValuePair<int, GameObject> pair in _registered)
            {
                SetPrototypeQuality(pair.Key, pair.Value);
            }
        }

        // A shared value that is not valid for one prototype, such as reduced density on a prototype with colliders,
        // must not stop the other prototypes. That prototype keeps the quality of this set.
        private void SetPrototypeQuality(int index, GameObject prototype)
        {
            IInstanceQualitySource source = _qualitySource ? _qualitySource as IInstanceQualitySource : null;
            try
            {
                InstanceQualitySettings quality = source != null ? source.ResolveInstanceQuality(prototype) : _quality;
                _renderer.SetQuality(index, InstanceQualityScaler.Scale(quality, _adaptiveQualityScale));
            }
            catch (Exception exception) when (source != null)
            {
                _qualityDiagnostic = prototype.name + ": the shared quality is not valid. " + exception.Message;
                _renderer.SetQuality(index, InstanceQualityScaler.Scale(_quality, _adaptiveQualityScale));
            }
        }
        #endregion

        #region Colliders
        /// <summary>
        /// Sets the test of a world position that selects the placements with collider copies, or null for all
        /// placements. For example, only placements near the playable area need collision. The set makes the copies of
        /// all entries again, also for the same filter, so call it again when the result of the filter changes.
        /// </summary>
        public void SetColliderFilter(Func<Vector3, bool> filter)
        {
            _colliderFilter = filter;
            _collidersRequested = true;
            if (isActiveAndEnabled)
            {
                SynchronizeColliders();
            }
        }

        // Colliders do not depend on the renderer, so physics stays when rendering fails.
        private void SynchronizeColliders()
        {
            if (!_collidersRequested && transform.localToWorldMatrix == _colliderMatrix) return;
            _collidersRequested = false;
            _colliderMatrix = transform.localToWorldMatrix;
            _colliderDiagnostic = null;
            _colliders.Clear();
            foreach (Entry entry in _entries)
            {
                if (!entry.Colliders || !entry.Prototype || entry.Placements.Length == 0) continue;
                try
                {
                    _colliders.Set(entry, entry.Prototype, ColliderPlacements(entry), transform);
                }
                catch (Exception exception)
                {
                    // This entry has no colliders. The other entries continue.
                    _colliderDiagnostic = entry.Prototype.name + ": " + exception.Message;
                }
            }
        }

        // A full collider rebuild that waits includes this entry, so only an active set without one updates here.
        private void UpdateColliders(Entry entry)
        {
            if (!isActiveAndEnabled || _collidersRequested) return;
            if (!entry.Colliders)
            {
                _colliders.Remove(entry);
                return;
            }
            _colliders.Set(entry, entry.Prototype, ColliderPlacements(entry), transform);
        }

        // The placements of an entry that pass the collider filter. The list is reused for each entry.
        private IReadOnlyList<Placement> ColliderPlacements(Entry entry)
        {
            if (_colliderFilter == null) return entry.Placements;
            _colliderPlacements.Clear();
            Matrix4x4 localToWorld = transform.localToWorldMatrix;
            foreach (Placement placement in entry.Placements)
            {
                if (_colliderFilter(localToWorld.MultiplyPoint3x4(placement.Position)))
                {
                    _colliderPlacements.Add(placement);
                }
            }
            return _colliderPlacements;
        }
        #endregion

        #region Validation
        private static Placement[] Copy(IReadOnlyList<Placement> placements)
        {
            if (placements == null || placements.Count == 0) return Array.Empty<Placement>();
            var copy = new Placement[placements.Count];
            for (int i = 0; i < copy.Length; i++)
            {
                copy[i] = placements[i];
                Matrix4x4 matrix = LocalMatrix(copy[i]);
                for (int element = 0; element < 16; element++)
                {
                    if (!float.IsFinite(matrix[element]))
                    {
                        throw new ArgumentException("Placement transforms must contain finite values.");
                    }
                }
                if (Mathf.Abs(matrix.determinant) < 0.000001f)
                {
                    throw new ArgumentException("Placement transforms must be invertible.");
                }
            }
            return copy;
        }

        private static Matrix4x4 LocalMatrix(Placement placement)
        {
            return Matrix4x4.TRS(placement.Position, Quaternion.Euler(placement.EulerAngles), placement.Scale);
        }
        #endregion
    }
}
