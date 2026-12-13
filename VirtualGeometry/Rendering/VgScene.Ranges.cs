using System;
using System.Collections.Generic;
using LoogaSoft.Instancing;
using UnityEngine;
using UnityEngine.Rendering;

namespace LoogaSoft.VirtualGeometry
{
    // Instance ranges (stage F step 8, Unreal GPU Scene shape): GPU-written instances of the shared instance store. A
    // range has one entry for its shared data and one slot for each instance. The CPU keeps no record for an instance.
    public sealed partial class VgScene
    {
        /// <summary>
        /// The first range slot. The slots of all ranges follow it in one index space with the instance slots, so the
        /// shaders read both kinds through VgLoadInstance (LoogaVgData.hlsl VG_RANGE_BASE).
        /// </summary>
        internal const int RangeSlotBase = 1 << 24;

        /// <summary>
        /// The words of one range entry: the instance tail (mesh slot, material set, flags, rendering layers), the store
        /// places (object-to-world and world-to-object byte addresses, first slot state) and the first range slot, the
        /// bounds center and the count, the bounds extents and the largest instance scale, the range wind (wind mesh,
        /// first state entry, growth, first slice entry: LoogaVgWind.hlsl VgRangeWind), and the view rules (distance,
        /// fade, falloff start, far density, then the density: <see cref="VgRangeView"/>).
        /// </summary>
        internal const int RangeWords = 28;

        // A range has at most this many slots (LoogaVgCull.compute VG_RANGE_MAX_SLOTS clamps the slot loop).
        private const int MaximumRangeSlots = 1 << 20;
        private const int MinimumRanges = 64;
        private const int MinimumRangeSlots = 1 << 14;
        // The range slots end before the next power of two above RangeSlotBase.
        private const int MaximumRangeSlotCapacity = RangeSlotBase;

        private static readonly int RangeRowsId = Shader.PropertyToID("_VgRanges");
        private static readonly int RangeOfSlotId = Shader.PropertyToID("_VgRangeOfSlot");
        private static readonly int StoreDataId = Shader.PropertyToID("_VgStoreData");
        private static readonly int StoreSlotsId = Shader.PropertyToID("_VgStoreSlots");
        private static readonly int InstanceRowsId = Shader.PropertyToID("_VgInstanceRows");

        private sealed class RangeEntry
        {
            public MeshEntry Mesh;
            public int MaterialSet;
            public uint Flags;
            public uint RenderingLayers;
            public VgRangeStore Store;
            public int FirstSlot;
            public int SlotCapacity;
            public int Count;
            public Bounds Bounds;
            public float MaximumScale;
            public VgRangeView View;
            // With a shadow distance: the last frame that a camera was within it (UpdateRangeShadows), and whether the
            // range casts. A range starts without shadows until a camera is near.
            public long ShadowFrame = long.MinValue / 4;
            public bool ShadowNear;
            // The wind of the range as VgWind sets it (SetRangeWind): it gives the wind flags and row 4 of the entry.
            public VgWind.RangeWind Wind = VgWind.RangeWind.None;
        }

        private RangeEntry[] _ranges = Array.Empty<RangeEntry>();
        private readonly Stack<int> _freeRanges = new();
        private bool[] _rangeQueued = Array.Empty<bool>();
        private readonly List<int> _pendingRanges = new();
        // The bounds and the shadow flag of each range as the GPU has them. The change reports follow the GPU data.
        private Bounds[] _gpuRangeBounds = Array.Empty<Bounds>();
        private bool[] _gpuRangeCasts = Array.Empty<bool>();
        private uint[] _rangeWords = Array.Empty<uint>();
        private readonly VgRangeAllocator _rangeSlots = new(0);
        // The range of each range slot (CPU copy of _VgRangeOfSlot) and the spans that the next flush uploads.
        private uint[] _rangeOfSlot = Array.Empty<uint>();
        private readonly List<(int First, int Count)> _pendingSlotSpans = new();
        private GraphicsBuffer _rangeBuffer;
        private GraphicsBuffer _rangeOfSlotBuffer;
        private GraphicsBuffer _noRanges;
        private GraphicsBuffer _noRangeOfSlot;
        private GraphicsBuffer _noStoreData;
        private GraphicsBuffer _noStoreSlots;

        /// <summary>The number of live ranges.</summary>
        public int RangeCount { get; private set; }

        /// <summary>The number of range entries that the range cull must scan (the highest used entry plus one).</summary>
        public int RangeHighWater { get; private set; }

        /// <summary>The number of reserved range slots (the slots of all live ranges).</summary>
        public int RangeSlotCount => _rangeSlots.Used;

        /// <summary>The number of range entries that the last flush uploaded.</summary>
        public int LastFlushRanges { get; private set; }

        /// <summary>True when the scene has no instance and no range.</summary>
        public bool IsEmpty => InstanceCount == 0 && RangeCount == 0;

        /// <summary>
        /// The most entries that one visible instance list of a view can hold: one for each instance slot and each range
        /// slot (VgFrameBuffers.EnsureInstances).
        /// </summary>
        internal int VisibleInstanceCapacity => InstanceHighWater + _rangeSlots.Used;

        #region Ranges
        /// <summary>
        /// Adds a range of GPU-written instances and returns its handle. The range draws from the flush that uploads its
        /// mesh. A shadow-casting range reports its world bounds when it starts to draw.
        /// </summary>
        public int AddRange(in VgRange range)
        {
            if (range.Mesh == null) throw new ArgumentNullException(nameof(range), "The range needs a mesh.");
            if (range.Materials == null || range.Materials.Length < range.Mesh.MaterialCount)
            {
                throw new ArgumentException("The range needs one material for each material slot of its mesh.");
            }
            if (range.Count < 1 || range.Count > MaximumRangeSlots)
            {
                throw new ArgumentOutOfRangeException(nameof(range), $"A range has 1 to {MaximumRangeSlots} instances.");
            }
            CheckStore(range.Store);
            CheckMaterials(range.Materials, range.Mesh.MaterialCount, range.Mesh.OpaqueLeafSlots);
            CheckView(range.View);
            if (VgWind.FindWindMaterial(range.Materials) != null && !(range.MaximumScale > 0f))
            {
                throw new ArgumentException("A range with skeleton wind materials needs a maximum scale above 0.",
                    nameof(range));
            }
            CheckMeshData(range.Mesh);
            VgClusterHierarchy hierarchy = NewMeshHierarchy(range.Mesh);
            CheckMeshBudget(range.Mesh, hierarchy);
            int firstSlot = AllocateRangeSlots(range.Count);

            int handle = _freeRanges.Count > 0 ? _freeRanges.Pop() : RangeHighWater++;
            if (handle >= _ranges.Length)
            {
                GrowRanges(Math.Max(MinimumRanges, _ranges.Length * 2));
            }
            var entry = new RangeEntry
            {
                Mesh = AcquireMesh(range.Mesh, hierarchy),
                MaterialSet = AcquireMaterialSet(range.Materials, range.Mesh.OpaqueLeafSlots),
                RenderingLayers = range.RenderingLayerMask,
                Store = range.Store,
                FirstSlot = firstSlot,
                SlotCapacity = range.Count,
                Count = range.Count,
                Bounds = range.WorldBounds,
                MaximumScale = range.MaximumScale,
                View = range.View
            };
            // The wind flags come from VgWind while the range moves (SetRangeWind).
            entry.Flags = (range.CastShadows ? CastShadowsFlag : 0u) |
                (range.ShadowBiasAlongLight ? ShadowAlongLightFlag : 0u) | MaterialSetFlags(entry.MaterialSet) |
                (uint)Mathf.Clamp(range.Layer, 0, 31) << LayerShift;
            _ranges[handle] = entry;
            _wind.TrackRange(handle, range.Mesh, range.Materials, range.WorldBounds, range.Count, range.MaximumScale);
            Array.Fill(_rangeOfSlot, (uint)handle, firstSlot, range.Count);
            _pendingSlotSpans.Add((firstSlot, range.Count));
            QueueRange(handle);
            RangeCount++;
            return handle;
        }

        /// <summary>Removes a range. Its mesh leaves the pool when nothing else uses it.</summary>
        public void RemoveRange(int handle)
        {
            if (!IsRangeLive(handle)) return;

            RangeEntry entry = _ranges[handle];
            _wind.UntrackRange(handle);
            ReleaseMesh(entry.Mesh);
            ReleaseMaterialSet(entry.MaterialSet);
            _rangeSlots.Free(entry.FirstSlot, entry.SlotCapacity);
            _ranges[handle] = null;
            QueueRange(handle);
            _freeRanges.Push(handle);
            RangeCount--;
        }

        /// <summary>
        /// Sets the number of instances that draw (0 to the count of <see cref="AddRange"/>). The first count slots draw.
        /// The change marks the shadow pages under a shadow-casting range.
        /// </summary>
        public void SetRangeCount(int handle, int count)
        {
            CheckRangeLive(handle);
            RangeEntry entry = _ranges[handle];
            if (count < 0 || count > entry.SlotCapacity) throw new ArgumentOutOfRangeException(nameof(count));
            if (count == entry.Count) return;

            entry.Count = count;
            ReportRange(entry);
            QueueRange(handle);
        }

        /// <summary>
        /// Gives a range its new place in the store after the store moved its block (a compaction or a rebuild). The GPU
        /// entry changes at once, so no pass reads the moved data with the old addresses.
        /// </summary>
        public void SetRangeStore(int handle, in VgRangeStore store)
        {
            CheckRangeLive(handle);
            CheckStore(store);
            RangeEntry entry = _ranges[handle];
            entry.Store = store;
            WriteRangeWords(handle);
            if (_rangeBuffer != null && handle * RangeWords < WordCount(_rangeBuffer))
            {
                _rangeBuffer.SetData(_rangeWords, handle * RangeWords + 4, handle * RangeWords + 4, 4);
            }
        }

        /// <summary>
        /// Tells the scene that a GPU pass wrote new transforms into a range. A shadow-casting range marks the shadow
        /// pages under it in the next flush.
        /// </summary>
        public void MarkRangeChanged(int handle)
        {
            CheckRangeLive(handle);
            ReportRange(_ranges[handle]);
        }

        /// <summary>
        /// Sets the wind of a range (VgWind ranges): a range with state entries moves (<see cref="WindFlag"/>), a dynamic
        /// one is also in the shadow dynamic set (<see cref="WindDynamicFlag"/>). The GPU entry changes at once, because
        /// the wind pass of a camera runs after the flush of the frame. A shadow-casting range that joins or leaves the
        /// dynamic set reports its bounds, grown by the wind growth, so the cached shadow pages under it refill.
        /// </summary>
        internal void SetRangeWind(int handle, in VgWind.RangeWind wind)
        {
            if (!IsRangeLive(handle)) return;

            RangeEntry entry = _ranges[handle];
            VgWind.RangeWind previous = entry.Wind;
            entry.Wind = wind;
            WriteRangeWords(handle);
            // A queued range gets its entry and its slots in the next flush (its slots can map to another range before).
            if (!_rangeQueued[handle] && _rangeBuffer != null && (handle + 1) * RangeWords <= WordCount(_rangeBuffer))
            {
                _rangeBuffer.SetData(_rangeWords, handle * RangeWords, handle * RangeWords, RangeWords);
            }
            if (previous.Dynamic == wind.Dynamic || !Casts(entry) || entry.Mesh.Offset < 0) return;

            Bounds bounds = entry.Bounds;
            bounds.Expand(2f * Mathf.Max(previous.Reach, wind.Reach) * entry.MaximumScale);
            _reports.Add(bounds);
        }

        // True when a range casts shadows now: a shadow-casting range without a shadow distance, or one near a camera.
        private static bool Casts(RangeEntry entry)
        {
            return (entry.Flags & CastShadowsFlag) != 0 && (!(entry.View.ShadowDistance > 0f) || entry.ShadowNear);
        }

        /// <summary>
        /// The shadow casters of the ranges with a shadow distance (<see cref="VgRangeView.ShadowDistance"/>), for one
        /// camera: a range casts while its bounds are within the distance of a camera of this or the last frame, as the
        /// wind dynamic set. It leaves only past the distance over 0.8, so it does not flicker at the border. A change
        /// writes the GPU entry at once and reports the range bounds, so the cached shadow pages under it refill.
        /// </summary>
        internal void UpdateRangeShadows(Vector3 camera, int frame)
        {
            for (int handle = 0; handle < RangeHighWater; handle++)
            {
                RangeEntry entry = _ranges[handle];
                if (entry == null || !(entry.View.ShadowDistance > 0f) || (entry.Flags & CastShadowsFlag) == 0) continue;

                float limit = entry.View.ShadowDistance * (entry.ShadowNear ? 1.25f : 1f);
                if (entry.Bounds.SqrDistance(camera) <= limit * limit) entry.ShadowFrame = frame;
                bool near = frame - entry.ShadowFrame <= 1;
                if (near == entry.ShadowNear) continue;

                entry.ShadowNear = near;
                WriteRangeWords(handle);
                if (!_rangeQueued[handle] && _rangeBuffer != null &&
                    (handle + 1) * RangeWords <= WordCount(_rangeBuffer))
                {
                    _rangeBuffer.SetData(_rangeWords, handle * RangeWords, handle * RangeWords, RangeWords);
                }
                if (entry.Mesh.Offset >= 0 && entry.Count > 0)
                {
                    Bounds bounds = entry.Bounds;
                    bounds.Expand(2f * entry.Wind.Reach * entry.MaximumScale);
                    _reports.Add(bounds);
                }
            }
        }

        /// <summary>True when the handle is a live range.</summary>
        public bool IsRangeLive(int handle)
        {
            return handle >= 0 && handle < RangeHighWater && _ranges[handle] != null;
        }

        /// <summary>True when the mesh data of a live range is in the GPU pool, so the range draws.</summary>
        public bool IsRangeMeshResident(int handle)
        {
            CheckRangeLive(handle);
            return _ranges[handle].Mesh.Offset >= 0;
        }

        /// <summary>The first range slot of a live range (relative to <see cref="RangeSlotBase"/>).</summary>
        internal int GetRangeFirstSlot(int handle)
        {
            CheckRangeLive(handle);
            return _ranges[handle].FirstSlot;
        }

        /// <summary>The CPU copy of a range entry (<see cref="RangeWords"/> words).</summary>
        internal ReadOnlySpan<uint> GetRangeWords(int handle)
        {
            return new ReadOnlySpan<uint>(_rangeWords, handle * RangeWords, RangeWords);
        }

        private void CheckRangeLive(int handle)
        {
            if (!IsRangeLive(handle)) throw new ArgumentException("The range handle is not live.", nameof(handle));
        }

        private static void CheckView(in VgRangeView view)
        {
            if (!(view.ShadowDistance >= 0f) || float.IsInfinity(view.ShadowDistance))
            {
                throw new ArgumentException("The range shadow distance must be finite and 0 or more.", "range");
            }
            if (!(view.Distance > 0f)) return;

            if (!(view.Density > 0f && view.Density <= 1f) || !(view.FarDensity >= 0f && view.FarDensity <= 1f) ||
                !(view.FadeDistance >= 0f) || !(view.FalloffDistance >= 0f) || float.IsInfinity(view.Distance))
            {
                throw new ArgumentException("The range view rules need a finite distance, a density in (0, 1], a far " +
                    "density in [0, 1] and distances of 0 or more.", "range");
            }
        }

        // The shaders load 16-byte rows of the store, so the matrix addresses must be multiples of 16.
        private static void CheckStore(in VgRangeStore store)
        {
            if (store.ObjectToWorldAddress < 0 || store.WorldToObjectAddress < 0 || store.FirstSlotState < 0 ||
                (store.ObjectToWorldAddress & 15) != 0 || (store.WorldToObjectAddress & 15) != 0)
            {
                throw new ArgumentException("The range store addresses must be positive multiples of 16.",
                    nameof(store));
            }
        }

        // A change of the instances of a range: the shadow pages under a range that draws now refill.
        private void ReportRange(RangeEntry entry)
        {
            if (Casts(entry) && entry.Mesh.Offset >= 0) _reports.Add(entry.Bounds);
        }

        private void QueueRange(int handle)
        {
            if (_rangeQueued[handle]) return;

            _rangeQueued[handle] = true;
            _pendingRanges.Add(handle);
        }

        private int AllocateRangeSlots(int count)
        {
            if (_rangeSlots.TryAllocate(count, out int first)) return first;

            long capacity = Math.Max(Math.Max(MinimumRangeSlots, (long)_rangeSlots.Capacity * 2),
                (long)_rangeSlots.Capacity + count);
            if (capacity > MaximumRangeSlotCapacity)
            {
                throw new InvalidOperationException("Virtual geometry has no free range slots (16 M).");
            }
            _rangeSlots.Grow((int)capacity);
            Array.Resize(ref _rangeOfSlot, (int)capacity);
            _rangeSlots.TryAllocate(count, out first);
            return first;
        }

        private void GrowRanges(int capacity)
        {
            Array.Resize(ref _ranges, capacity);
            Array.Resize(ref _rangeQueued, capacity);
            Array.Resize(ref _gpuRangeBounds, capacity);
            Array.Resize(ref _gpuRangeCasts, capacity);
            int first = _rangeWords.Length / RangeWords;
            Array.Resize(ref _rangeWords, capacity * RangeWords);
            for (int range = first; range < capacity; range++)
            {
                _rangeWords[range * RangeWords] = DeadMesh;
            }
        }

        // The CPU copy of a range entry. A range draws only while its mesh is resident (DeadMesh before).
        private void WriteRangeWords(int handle)
        {
            int word = handle * RangeWords;
            RangeEntry entry = _ranges[handle];
            if (entry == null)
            {
                Array.Clear(_rangeWords, word, RangeWords);
                _rangeWords[word] = DeadMesh;
                return;
            }
            _rangeWords[word] = entry.Mesh.Offset >= 0 ? (uint)entry.Mesh.Slot : DeadMesh;
            _rangeWords[word + 1] = (uint)entry.MaterialSet;
            uint windFlags = (entry.Wind.StateStart >= 0 ? WindFlag : 0u) | (entry.Wind.Dynamic ? WindDynamicFlag : 0u);
            _rangeWords[word + 2] = (Casts(entry) ? entry.Flags : entry.Flags & ~CastShadowsFlag) | windFlags;
            _rangeWords[word + 3] = entry.RenderingLayers;
            _rangeWords[word + 4] = (uint)entry.Store.ObjectToWorldAddress;
            _rangeWords[word + 5] = (uint)entry.Store.WorldToObjectAddress;
            _rangeWords[word + 6] = (uint)entry.Store.FirstSlotState;
            _rangeWords[word + 7] = (uint)entry.FirstSlot;
            WriteVector(_rangeWords, word + 8, entry.Bounds.center, 0f);
            _rangeWords[word + 11] = (uint)entry.Count;
            WriteVector(_rangeWords, word + 12, entry.Bounds.extents, entry.MaximumScale);
            bool moving = entry.Wind.StateStart >= 0;
            _rangeWords[word + 16] = moving ? (uint)entry.Wind.Mesh : 0u;
            _rangeWords[word + 17] = moving ? (uint)entry.Wind.StateStart : VgWind.Inactive;
            _rangeWords[word + 18] = (uint)BitConverter.SingleToInt32Bits(moving ? entry.Wind.Reach : 0f);
            _rangeWords[word + 19] = moving ? (uint)entry.Wind.SliceStart : 0u;
            VgRangeView view = entry.View;
            bool rules = view.Distance > 0f;
            WriteVector4(_rangeWords, word + 20, rules ?
                new Vector4(view.Distance, view.FadeDistance, view.FalloffDistance, view.FarDensity) : Vector4.zero);
            WriteVector4(_rangeWords, word + 24, new Vector4(rules ? view.Density : 1f, 0f, 0f, 0f));
        }
        #endregion

        #region Range Upload
        private bool RangesPending => _pendingRanges.Count > 0 || _pendingSlotSpans.Count > 0;

        // Uploads the changed range entries and range slots. A range whose mesh waits for a later flush stays queued and
        // keeps a dead entry on the GPU.
        private void UploadRanges()
        {
            LastFlushRanges = 0;
            if (!RangesPending) return;

            // The cull of a scene with only ranges binds the instance rows too.
            if (_instances == null)
            {
                if (_instanceCapacity == 0) GrowInstances(MinimumInstances);
                ResizeInstanceBuffer();
            }
            if (_rangeBuffer == null || WordCount(_rangeBuffer) < _ranges.Length * RangeWords)
            {
                _rangeBuffer?.Release();
                _rangeBuffer = CreateRows(Math.Max(MinimumRanges, _ranges.Length) * RangeWords, "Looga VG Ranges");
                var dead = new uint[WordCount(_rangeBuffer)];
                for (int word = 0; word < dead.Length; word += RangeWords)
                {
                    dead[word] = DeadMesh;
                }
                _rangeBuffer.SetData(dead);
                // The new buffer gets every range entry, also the ones that the GPU had before.
                for (int range = 0; range < RangeHighWater; range++)
                {
                    WriteRangeWords(range);
                }
                _rangeBuffer.SetData(_rangeWords, 0, 0, RangeHighWater * RangeWords);
            }
            if (_rangeOfSlotBuffer == null || _rangeOfSlotBuffer.count < _rangeOfSlot.Length)
            {
                _rangeOfSlotBuffer?.Release();
                _rangeOfSlotBuffer = new GraphicsBuffer(GraphicsBuffer.Target.Structured,
                    Math.Max(MinimumRangeSlots, _rangeOfSlot.Length), 4) { name = "Looga VG Range Of Slot" };
                _rangeOfSlotBuffer.SetData(_rangeOfSlot);
                _pendingSlotSpans.Clear();
            }
            foreach ((int first, int count) in _pendingSlotSpans)
            {
                _rangeOfSlotBuffer.SetData(_rangeOfSlot, first, first, count);
            }
            _pendingSlotSpans.Clear();

            int kept = 0;
            for (int index = 0; index < _pendingRanges.Count; index++)
            {
                int range = _pendingRanges[index];
                RangeEntry entry = _ranges[range];
                bool waiting = entry != null && entry.Mesh.Offset < 0;
                WriteRangeWords(range);
                _rangeBuffer.SetData(_rangeWords, range * RangeWords, range * RangeWords, RangeWords);
                LastFlushRanges++;

                bool casts = entry != null && !waiting && Casts(entry) && entry.Count > 0;
                Bounds bounds = casts ? entry.Bounds : default;
                if (_gpuRangeCasts[range] && (!casts || _gpuRangeBounds[range] != bounds))
                {
                    _reports.Add(_gpuRangeBounds[range]);
                }
                if (casts && (!_gpuRangeCasts[range] || _gpuRangeBounds[range] != bounds))
                {
                    _reports.Add(bounds);
                }
                _gpuRangeBounds[range] = bounds;
                _gpuRangeCasts[range] = casts;
                if (waiting)
                {
                    _pendingRanges[kept++] = range;
                }
                else
                {
                    _rangeQueued[range] = false;
                }
            }
            _pendingRanges.RemoveRange(kept, _pendingRanges.Count - kept);
        }
        #endregion

        #region Range Binding
        /// <summary>
        /// Binds the instance records, the range entries and the store to a compute kernel: every buffer that
        /// VgLoadInstance reads (LoogaVgData.hlsl).
        /// </summary>
        internal void BindInstances(CommandBuffer cmd, ComputeShader shader, int kernel)
        {
            EnsureRangePlaceholders();
            cmd.SetComputeBufferParam(shader, kernel, InstanceRowsId, _instances);
            cmd.SetComputeBufferParam(shader, kernel, RangeRowsId, _rangeBuffer ?? _noRanges);
            cmd.SetComputeBufferParam(shader, kernel, RangeOfSlotId, _rangeOfSlotBuffer ?? _noRangeOfSlot);
            cmd.SetComputeBufferParam(shader, kernel, StoreDataId, InstanceStore.Data ?? _noStoreData);
            cmd.SetComputeBufferParam(shader, kernel, StoreSlotsId, InstanceStore.SlotStates ?? _noStoreSlots);
        }

        /// <summary>Binds the buffers of <see cref="BindInstances(CommandBuffer, ComputeShader, int)"/> as globals.</summary>
        internal void BindInstances(CommandBuffer cmd)
        {
            EnsureRangePlaceholders();
            cmd.SetGlobalBuffer(InstanceRowsId, _instances);
            cmd.SetGlobalBuffer(RangeRowsId, _rangeBuffer ?? _noRanges);
            cmd.SetGlobalBuffer(RangeOfSlotId, _rangeOfSlotBuffer ?? _noRangeOfSlot);
            cmd.SetGlobalBuffer(StoreDataId, InstanceStore.Data ?? _noStoreData);
            cmd.SetGlobalBuffer(StoreSlotsId, InstanceStore.SlotStates ?? _noStoreSlots);
        }

        /// <summary>Binds the buffers of <see cref="BindInstances(CommandBuffer, ComputeShader, int)"/> as globals.</summary>
        internal void BindInstances(RasterCommandBuffer cmd)
        {
            EnsureRangePlaceholders();
            cmd.SetGlobalBuffer(InstanceRowsId, _instances);
            cmd.SetGlobalBuffer(RangeRowsId, _rangeBuffer ?? _noRanges);
            cmd.SetGlobalBuffer(RangeOfSlotId, _rangeOfSlotBuffer ?? _noRangeOfSlot);
            cmd.SetGlobalBuffer(StoreDataId, InstanceStore.Data ?? _noStoreData);
            cmd.SetGlobalBuffer(StoreSlotsId, InstanceStore.SlotStates ?? _noStoreSlots);
        }

        /// <summary>The range entries for the range cull (a placeholder without ranges).</summary>
        internal GraphicsBuffer RangeRows
        {
            get
            {
                EnsureRangePlaceholders();
                return _rangeBuffer ?? _noRanges;
            }
        }

        // A missing binding would keep the global of an earlier scene, possibly a released buffer.
        private void EnsureRangePlaceholders()
        {
            if (_noRanges != null) return;

            _noRanges = CreateRows(RangeWords, "Looga VG No Ranges");
            var dead = new uint[RangeWords];
            dead[0] = DeadMesh;
            _noRanges.SetData(dead);
            _noRangeOfSlot = new GraphicsBuffer(GraphicsBuffer.Target.Structured, 1, 4) { name = "Looga VG No Range Slots" };
            _noRangeOfSlot.SetData(new uint[1]);
            _noStoreData = new GraphicsBuffer(GraphicsBuffer.Target.Raw, 16, 4) { name = "Looga VG No Store Data" };
            _noStoreData.SetData(new uint[16]);
            _noStoreSlots = new GraphicsBuffer(GraphicsBuffer.Target.Structured, 1, 8) { name = "Looga VG No Store Slots" };
            _noStoreSlots.SetData(new uint[2]);
        }

        private void ReleaseRangeBuffers()
        {
            _rangeBuffer?.Release();
            _rangeOfSlotBuffer?.Release();
            _noRanges?.Release();
            _noRangeOfSlot?.Release();
            _noStoreData?.Release();
            _noStoreSlots?.Release();
            _rangeBuffer = null;
            _rangeOfSlotBuffer = null;
            _noRanges = null;
            _noRangeOfSlot = null;
            _noStoreData = null;
            _noStoreSlots = null;
        }
        #endregion
    }
}
