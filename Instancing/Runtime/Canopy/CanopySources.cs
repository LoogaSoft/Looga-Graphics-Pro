using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Runtime.InteropServices;
using LoogaSoft.NativeMemory;
using Unity.Collections;
using Unity.Jobs;
using Unity.Mathematics;
using Unity.Profiling;
using UnityEngine;
using UnityEngine.Rendering;

namespace LoogaSoft.Instancing
{
    /// <summary>
    /// The canopy placements of all Looga instance renderers with CPU placements: profiles, world bounds, a spatial
    /// index and the GPU buffers that the canopy field reads. A placement change reports the changed world areas.
    /// </summary>
    internal sealed class CanopySources : IDisposable
    {
        /// <summary>
        /// A prototype lower than this at rest (prototype space, meters) is below the resolution of the near level. Bushes of
        /// a little more than 1 m take part: they cover the ground in large numbers.
        /// </summary>
        public const float MinHeight = 1f;
        // Milliseconds of editor profile builds in one frame. One build always runs, so a large prototype finishes.
        private const double BuildBudgetMilliseconds = 8.0;
        // Realtime seconds between two checks of the prototypes that wait for their textures.
        private const float WaitingCheckSeconds = 0.5f;

        private static readonly ProfilerMarker RefreshMarker = new ProfilerMarker("Canopy Sky Occlusion Sources");

        private struct ProfileGpu
        {
            public Vector4 OriginCell;
            public int SizeX;
            public int SizeY;
            public int SizeZ;
            public int Levels;
            public int Offset0;
            public int Offset1;
            public int Offset2;
            public int Offset3;
            public int Offset4;
            public int Offset5;
            public int Pad0;
            public int Pad1;
        }

        private readonly Dictionary<InstancePrototype, int> _profileIndex = new Dictionary<InstancePrototype, int>();
        private readonly List<CanopyProfile> _profiles = new List<CanopyProfile>();
        private readonly Dictionary<Material, CanopyProfileBuilder.AlphaMap> _alphaMaps =
            new Dictionary<Material, CanopyProfileBuilder.AlphaMap>();
        private readonly Dictionary<InstanceRenderer, uint[]> _revisions = new Dictionary<InstanceRenderer, uint[]>();
        private readonly List<GCHandle> _pins = new List<GCHandle>();
        private readonly List<GraphicsBuffer> _retired = new List<GraphicsBuffer>();
        private readonly List<string> _missing = new List<string>();
        // Prototypes without a profile until their alpha textures stream in.
        private readonly List<InstancePrototype> _waiting = new List<InstancePrototype>();
        private float _nextWaitingCheck;
        private CanopyProfileLibrary _library;
        private bool _building;
#pragma warning disable 0414 // Only the editor reads it.
        private bool _libraryChanged;
#pragma warning restore 0414
        private bool _warnedMissing;
        // The placements of the last read and their hashes. The next read swaps them with the second pair and compares.
        private NativeList<CanopySourceJobs.Footprint> _footprints;
        private NativeList<CanopySourceJobs.Footprint> _oldFootprints;
        private NativeHashSet<ulong> _hashes;
        private NativeHashSet<ulong> _oldHashes;
        private NativeHashMap<int2, int2> _buckets;
        private NativeList<int> _bucketEntries;
        private NativeList<Rect> _changedAreas;
        // The GPU data of the placements, from a read to the next upload.
        private NativeArray<CanopySourceJobs.InstanceGpu> _instances;
        private bool _retry;
        private bool _hasRefreshed;
        private bool _profilesChanged;
        private GraphicsBuffer _instanceBuffer;
        private GraphicsBuffer _profileBuffer;
        private GraphicsBuffer _profileDataBuffer;

        /// <summary>True after the first complete read of the placements.</summary>
        public bool Ready => _hasRefreshed && !_retry;
        public int InstanceCount => _footprints.IsCreated ? _footprints.Length : 0;
        public int ProfileCount => _profiles.Count;
        public bool HasChangedAreas => _changedAreas.IsCreated && _changedAreas.Length > 0;
        /// <summary>World xz areas whose placements changed since the last clear.</summary>
        public NativeArray<Rect> ChangedAreas => _changedAreas.AsArray();
        /// <summary>Milliseconds of the last profile builds.</summary>
        public double LastProfileMilliseconds { get; private set; }
        /// <summary>Time split of the last editor profile builds, or null.</summary>
        public string BuildReport { get; private set; }
        public string Diagnostic { get; private set; }

        public void Reset()
        {
            Dispose();
            _profileIndex.Clear();
            _profiles.Clear();
            _alphaMaps.Clear();
            _revisions.Clear();
            _missing.Clear();
            _waiting.Clear();
            _retry = false;
            _building = false;
            _libraryChanged = false;
            _warnedMissing = false;
            Diagnostic = null;
        }

        /// <summary>Read the placements again when a renderer, prototype or placement changed.</summary>
        public void Refresh()
        {
            if (!HasChanges()) return;

            CreateStorage();
            using (RefreshMarker.Auto())
            {
                // All profiles first. The placements follow when every prototype has its profile, so the field
                // publishes complete and nothing appears late.
                if (!ResolveProfiles())
                {
                    _retry = true;
                    return;
                }

                _retry = false;
                long start = Stopwatch.GetTimestamp();
                ReadPlacements();
                _hasRefreshed = true;
                FinishProfiles(Milliseconds(Stopwatch.GetTimestamp() - start));
            }
        }

        public void ClearChangedAreas()
        {
            _changedAreas.Clear();
        }

        /// <summary>
        /// List the indices of the placements whose bounds overlap each block. The ranges receive the first index in the
        /// result and the number of placements of each block.
        /// </summary>
        public void Query(NativeArray<Rect> blocks, int maximum, NativeList<int> result, NativeArray<int2> ranges)
        {
            using var overflow = new NativeReference<bool>(Allocator.TempJob);
            new CanopySourceJobs.QueryJob
            {
                Blocks = blocks,
                Footprints = _footprints.AsArray(),
                Buckets = _buckets,
                Entries = _bucketEntries.AsArray(),
                Maximum = maximum,
                Result = result,
                Ranges = ranges,
                Overflow = overflow
            }.Run();
            if (overflow.Value) Diagnostic = "A field block holds more than " + maximum + " canopy placements.";
        }

        /// <summary>Record the uploads of changed instances and profiles.</summary>
        public void Upload(CommandBuffer commands)
        {
            foreach (GraphicsBuffer buffer in _retired)
            {
                buffer.Release();
            }
            _retired.Clear();

            // A missing buffer is uploaded too: without profiles or instances nothing changes, but the kernels must
            // still have their buffers bound ("_Profiles ... is not set" during a load).
            if (_profilesChanged || _profileBuffer == null || _profileDataBuffer == null)
            {
                UploadProfiles(commands);
                _profilesChanged = false;
            }
            if (_instances.IsCreated || _instanceBuffer == null)
            {
                Ensure(ref _instanceBuffer, math.max(1, _instances.Length), CanopySourceJobs.InstanceGpu.Stride);
                if (_instances.Length > 0) commands.SetBufferData(_instanceBuffer, _instances);
                if (_instances.IsCreated) _instances.Dispose();
            }
        }

        public void Bind(CommandBuffer commands, ComputeShader shader, int kernel)
        {
            commands.SetComputeBufferParam(shader, kernel, "_Instances", _instanceBuffer);
            commands.SetComputeBufferParam(shader, kernel, "_Profiles", _profileBuffer);
            commands.SetComputeBufferParam(shader, kernel, "_ProfileData", _profileDataBuffer);
        }

        public void Dispose()
        {
            foreach (GraphicsBuffer buffer in _retired)
            {
                buffer.Release();
            }
            _retired.Clear();
            _instanceBuffer?.Release();
            _profileBuffer?.Release();
            _profileDataBuffer?.Release();
            _instanceBuffer = null;
            _profileBuffer = null;
            _profileDataBuffer = null;
            _profilesChanged = _profiles.Count > 0;
            ReleaseStorage();
        }

        #region Storage
        private void CreateStorage()
        {
            if (_footprints.IsCreated) return;
            _footprints = new NativeList<CanopySourceJobs.Footprint>(Allocator.Persistent);
            _oldFootprints = new NativeList<CanopySourceJobs.Footprint>(Allocator.Persistent);
            _hashes = new NativeHashSet<ulong>(0, Allocator.Persistent);
            _oldHashes = new NativeHashSet<ulong>(0, Allocator.Persistent);
            _buckets = new NativeHashMap<int2, int2>(0, Allocator.Persistent);
            _bucketEntries = new NativeList<int>(Allocator.Persistent);
            _changedAreas = new NativeList<Rect>(Allocator.Persistent);
        }

        // The next refresh reads all placements again.
        private void ReleaseStorage()
        {
            _hasRefreshed = false;
            if (_instances.IsCreated) _instances.Dispose();
            if (!_footprints.IsCreated) return;
            _footprints.Dispose();
            _oldFootprints.Dispose();
            _hashes.Dispose();
            _oldHashes.Dispose();
            _buckets.Dispose();
            _bucketEntries.Dispose();
            _changedAreas.Dispose();
        }
        #endregion

        #region Read
        private static bool TakesPart(InstanceRenderer renderer)
        {
            return renderer != null && renderer.HasCpuPlacements && renderer.OccludesSky;
        }

        private bool HasChanges()
        {
            if (!_hasRefreshed || _retry) return true;
            if (TakeWaiting()) return true;
            int live = 0;
            foreach (InstanceRenderer renderer in InstanceOcclusion.Renderers)
            {
                if (!TakesPart(renderer)) continue;
                live++;
                if (!_revisions.TryGetValue(renderer, out uint[] revisions) ||
                    revisions.Length != renderer.PrototypeCount) return true;
                for (int p = 0; p < revisions.Length; p++)
                {
                    if (revisions[p] != renderer.GetPlacementRevision(p)) return true;
                }
            }
            // A removed renderer took its placements away.
            return live != _revisions.Count;
        }

        // The prototypes whose textures streamed in get a build. All together, because each refresh reads all placements.
        private bool TakeWaiting()
        {
            if (_waiting.Count == 0 || Time.realtimeSinceStartup < _nextWaitingCheck) return false;

            _nextWaitingCheck = Time.realtimeSinceStartup + WaitingCheckSeconds;
            bool ready = true;
            foreach (InstancePrototype prototype in _waiting)
            {
                ready &= CanopyProfileBuilder.RequestInputs(prototype);
            }
            if (!ready) return false;

            foreach (InstancePrototype prototype in _waiting)
            {
                _profileIndex.Remove(prototype);
            }
            _waiting.Clear();
            Diagnostic = null;
            return true;
        }

        // Give each prototype its profile index (-1 = none). False when editor builds wait for a later frame.
        private bool ResolveProfiles()
        {
            long start = Stopwatch.GetTimestamp();
            bool complete = true;
            foreach (InstanceRenderer renderer in InstanceOcclusion.Renderers)
            {
                if (!TakesPart(renderer)) continue;
                for (int p = 0; p < renderer.PrototypeCount; p++)
                {
                    InstancePrototype prototype = renderer.GetPrototype(p);
                    if (prototype == null || _profileIndex.ContainsKey(prototype)) continue;
                    bool canBuild = Milliseconds(Stopwatch.GetTimestamp() - start) < BuildBudgetMilliseconds;
                    if (!ResolveProfile(prototype, canBuild)) complete = false;
                }
            }
            return complete;
        }

        // The library profile, else (editor only) a new build. False when the profile waits for a later frame.
        private bool ResolveProfile(InstancePrototype prototype, bool canBuild)
        {
            if (!CanopyProfileBuilder.HasFoliage(prototype) || CanopyProfileBuilder.RestBounds(prototype).size.y < MinHeight)
            {
                _profileIndex.Add(prototype, -1);
                return true;
            }

            string source = prototype.Source ? prototype.Source.name : "prototype";
            string key = CanopyProfileBuilder.GetKey(prototype);
            CanopyProfileLibrary library = FindLibrary();
            if (library != null && library.TryGet(key, out CanopyProfile stored))
            {
                AddProfile(prototype, stored);
                return true;
            }
            if (!Application.isEditor)
            {
                // A player never builds a profile: the mesh reads and alpha readbacks would stall the frame for
                // seconds. The editor builds the library.
                _missing.Add(source);
                _profileIndex.Add(prototype, -1);
                return true;
            }
            if (!canBuild) return false;

            if (!CanopyProfileBuilder.RequestInputs(prototype))
            {
                // The field publishes without this plant and takes it when its textures are there (TakeWaiting).
                Diagnostic = "Canopy profile of '" + source + "' waits for its alpha textures.";
                _waiting.Add(prototype);
                _profileIndex.Add(prototype, -1);
                return true;
            }
            if (!_building)
            {
                CanopyProfileBuilder.ResetTimes();
                _building = true;
            }
            CanopyProfile profile = CanopyProfileBuilder.Build(prototype, _alphaMaps, out string failure);
            if (profile == null)
            {
                Diagnostic = "Canopy profile of '" + source + "': " + failure;
                // A refused editor read succeeds later, and a texture can leave again. Other failures stay.
                if (failure != null && (failure.Contains("refused") || failure.Contains("streaming in"))) return false;
                _profileIndex.Add(prototype, -1);
                return true;
            }

            AddProfile(prototype, profile);
            if (library == null)
            {
                // The editor saves it as an asset in a Resources folder.
                library = ScriptableObject.CreateInstance<CanopyProfileLibrary>();
                library.name = CanopyProfileLibrary.DefaultName;
                _library = library;
            }
            library.Store(key, source, profile);
            _libraryChanged = true;
            return true;
        }

        private CanopyProfileLibrary FindLibrary()
        {
            if (!_library) _library = CanopyProfileLibrary.FindDefault();
            return _library;
        }

        private void AddProfile(InstancePrototype prototype, CanopyProfile profile)
        {
            _profileIndex.Add(prototype, _profiles.Count);
            _profiles.Add(profile);
            _profilesChanged = true;
        }

        // Report the editor builds and save the library; warn once in a player about prototypes without a profile.
        private void FinishProfiles(double placementMilliseconds)
        {
            if (_building)
            {
                CanopyProfileBuilder.BuildTimes times = CanopyProfileBuilder.Times;
                double meshReads = Milliseconds(times.MeshReads);
                double alphaReads = Milliseconds(times.AlphaReads);
                double sampling = Milliseconds(times.Sampling);
                LastProfileMilliseconds = meshReads + alphaReads + sampling;
                BuildReport = times.Profiles + " profiles built in " + LastProfileMilliseconds.ToString("F0") +
                              " ms: mesh reads " + meshReads.ToString("F0") + " ms, " + times.AlphaMaps +
                              " alpha maps " + alphaReads.ToString("F0") + " ms, triangle sampling " +
                              sampling.ToString("F0") + " ms; placements " + placementMilliseconds.ToString("F1") +
                              " ms.";
                UnityEngine.Debug.Log("Canopy sky occlusion: " + BuildReport);
                _building = false;
            }
#if UNITY_EDITOR
            if (_libraryChanged && _library) CanopyProfileLibrary.EditorSave?.Invoke(_library);
#endif
            _libraryChanged = false;

            if (_missing.Count > 0 && !_warnedMissing)
            {
                Diagnostic = _missing.Count + " prototypes have no canopy profile in the library (first: '" +
                             _missing[0] + "').";
                UnityEngine.Debug.LogWarning("Canopy sky occlusion: " + Diagnostic + " Open the scene in the " +
                                             "editor once to build the profiles into " +
                                             CanopyProfileLibrary.DefaultName + ".");
                _warnedMissing = true;
            }
        }

        private static double Milliseconds(long ticks)
        {
            return ticks * 1000.0 / Stopwatch.Frequency;
        }

        // Reads the placements of all renderers in place, compares them with the last read and builds the spatial index.
        private unsafe void ReadPlacements()
        {
            (_footprints, _oldFootprints) = (_oldFootprints, _footprints);
            (_hashes, _oldHashes) = (_oldHashes, _hashes);
            _hashes.Clear();
            _revisions.Clear();
            using var sources = new NativeList<CanopySourceJobs.Source>(Allocator.TempJob);
            using var placements = new NativeList<CanopySourceJobs.Placement>(_oldFootprints.Length, Allocator.TempJob);
            using NativeArray<CanopySourceJobs.ProfileBox> profiles = ProfileBoxes();
            try
            {
                foreach (InstanceRenderer renderer in InstanceOcclusion.Renderers)
                {
                    if (TakesPart(renderer)) AddSources(renderer, sources);
                }
                new CanopySourceJobs.CollectJob { Sources = sources, Placements = placements }.Run();

                int count = placements.Length;
                _footprints.ResizeUninitialized(count);
                if (_hashes.Capacity < count) _hashes.Capacity = count;
                if (_instances.IsCreated) _instances.Dispose();
                _instances = new NativeArray<CanopySourceJobs.InstanceGpu>(count, Allocator.Persistent,
                    NativeArrayOptions.UninitializedMemory);
                JobHandle create = new CanopySourceJobs.CreateJob
                {
                    Placements = placements.AsArray(), Profiles = profiles, Instances = _instances,
                    Footprints = _footprints.AsArray()
                }.Schedule(count, 512);
                JobHandle index = new CanopySourceJobs.IndexJob
                {
                    Footprints = _footprints.AsArray(), Buckets = _buckets, Entries = _bucketEntries
                }.Schedule(create);
                // It changes the hashes in the footprints, so it runs after the index.
                new CanopySourceJobs.CompareJob
                {
                    Footprints = _footprints.AsArray(), Hashes = _hashes, OldFootprints = _oldFootprints.AsArray(),
                    OldHashes = _oldHashes, HasOld = _hasRefreshed, ChangedAreas = _changedAreas
                }.Schedule(index).Complete();
            }
            finally
            {
                foreach (GCHandle pin in _pins)
                {
                    pin.Free();
                }
                _pins.Clear();
            }
        }

        private unsafe void AddSources(InstanceRenderer renderer, NativeList<CanopySourceJobs.Source> sources)
        {
            var revisions = new uint[renderer.PrototypeCount];
            for (int p = 0; p < revisions.Length; p++)
            {
                revisions[p] = renderer.GetPlacementRevision(p);
                InstancePrototype prototype = renderer.GetPrototype(p);
                if (prototype == null || !_profileIndex.TryGetValue(prototype, out int profile) || profile < 0) continue;
                int slots = renderer.GetPlacementStorage(p, out LoogaArray<Matrix4x4> transforms, out bool[] active);
                if (slots == 0) continue;

                // Native memory does not move, so this address stays valid after the block.
                fixed (Matrix4x4* start = transforms)
                {
                    sources.Add(new CanopySourceJobs.Source
                    {
                        Transforms = (float4x4*)start, Active = (bool*)Pin(active), Slots = slots, Profile = profile
                    });
                }
            }
            _revisions[renderer] = revisions;
        }

        // The jobs read the arrays of the renderers in place, so the arrays must not move until the jobs end.
        private unsafe void* Pin(Array array)
        {
            GCHandle pin = GCHandle.Alloc(array, GCHandleType.Pinned);
            _pins.Add(pin);
            return (void*)pin.AddrOfPinnedObject();
        }

        private NativeArray<CanopySourceJobs.ProfileBox> ProfileBoxes()
        {
            var boxes = new NativeArray<CanopySourceJobs.ProfileBox>(_profiles.Count, Allocator.TempJob);
            for (int i = 0; i < boxes.Length; i++)
            {
                CanopyProfile profile = _profiles[i];
                Vector3 extents = 0.5f * profile.Cell * (Vector3)profile.Size;
                boxes[i] = new CanopySourceJobs.ProfileBox { Center = profile.Origin + extents, Extents = extents };
            }
            return boxes;
        }
        #endregion

        #region Upload
        private void UploadProfiles(CommandBuffer commands)
        {
            var info = new ProfileGpu[Mathf.Max(1, _profiles.Count)];
            int voxelCount = 0;
            foreach (CanopyProfile profile in _profiles)
            {
                voxelCount += profile.Extinction.Length;
            }
            using var voxels = new NativeArray<float>(Mathf.Max(1, voxelCount), Allocator.Persistent);
            int next = 0;
            for (int i = 0; i < _profiles.Count; i++)
            {
                CanopyProfile profile = _profiles[i];
                int start = next;
                NativeArray<float>.Copy(profile.Extinction, 0, voxels, start, profile.Extinction.Length);
                next += profile.Extinction.Length;
                var offsets = new int[CanopyProfile.MaxLevels];
                for (int level = 0; level < CanopyProfile.MaxLevels; level++)
                {
                    offsets[level] = start + profile.LevelOffset(Mathf.Min(level, profile.Levels - 1));
                }
                info[i] = new ProfileGpu
                {
                    OriginCell = new Vector4(profile.Origin.x, profile.Origin.y, profile.Origin.z, profile.Cell),
                    SizeX = profile.Size.x,
                    SizeY = profile.Size.y,
                    SizeZ = profile.Size.z,
                    Levels = profile.Levels,
                    Offset0 = offsets[0],
                    Offset1 = offsets[1],
                    Offset2 = offsets[2],
                    Offset3 = offsets[3],
                    Offset4 = offsets[4],
                    Offset5 = offsets[5]
                };
            }
            Ensure(ref _profileBuffer, info.Length, 64);
            Ensure(ref _profileDataBuffer, voxels.Length, 4);
            commands.SetBufferData(_profileBuffer, info);
            commands.SetBufferData(_profileDataBuffer, voxels);
        }

        // A smaller buffer retires until the next upload, after the commands that used it were submitted.
        private void Ensure(ref GraphicsBuffer buffer, int count, int stride)
        {
            if (buffer != null && buffer.count >= count) return;
            if (buffer != null) _retired.Add(buffer);
            buffer = new GraphicsBuffer(GraphicsBuffer.Target.Structured, Mathf.NextPowerOfTwo(Mathf.Max(count, 16)),
                stride);
        }
        #endregion
    }
}
