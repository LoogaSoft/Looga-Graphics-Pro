using System;
using System.Collections.Generic;
using System.Diagnostics;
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
        private const float BucketSize = 32f;
        // Milliseconds of editor profile builds in one frame. One build always runs, so a large prototype finishes.
        private const double BuildBudgetMilliseconds = 8.0;
        // Realtime seconds between two checks of the prototypes that wait for their textures.
        private const float WaitingCheckSeconds = 0.5f;

        private static readonly ProfilerMarker RefreshMarker = new ProfilerMarker("Canopy Sky Occlusion Sources");

        internal struct Instance
        {
            public Matrix4x4 WorldToLocal;
            public Bounds Bounds;
            public int Profile;
            public float Scale;
            public ulong Hash;
        }

        private struct InstanceGpu
        {
            public Vector4 Row0;
            public Vector4 Row1;
            public Vector4 Row2;
            public Vector4 BoundsMin;
            public Vector4 BoundsMax;
            public Vector4 Data;
        }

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

        public readonly List<Instance> Instances = new List<Instance>();

        private readonly Dictionary<InstancePrototype, int> _profileIndex = new Dictionary<InstancePrototype, int>();
        private readonly List<CanopyProfile> _profiles = new List<CanopyProfile>();
        private readonly Dictionary<Material, CanopyProfileBuilder.AlphaMap> _alphaMaps =
            new Dictionary<Material, CanopyProfileBuilder.AlphaMap>();
        private readonly Dictionary<InstanceRenderer, uint[]> _revisions = new Dictionary<InstanceRenderer, uint[]>();
        private readonly Dictionary<long, List<int>> _buckets = new Dictionary<long, List<int>>();
        private readonly List<Rect> _changedAreas = new List<Rect>();
        private readonly List<Matrix4x4> _transforms = new List<Matrix4x4>();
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
        private Dictionary<ulong, Bounds> _hashes = new Dictionary<ulong, Bounds>();
        private int[] _queryMarks = Array.Empty<int>();
        private int _queryStamp;
        private bool _retry;
        private bool _hasRefreshed;
        private bool _instancesChanged;
        private bool _profilesChanged;
        private GraphicsBuffer _instanceBuffer;
        private GraphicsBuffer _profileBuffer;
        private GraphicsBuffer _profileDataBuffer;

        /// <summary>True after the first complete read of the placements.</summary>
        public bool Ready => _hasRefreshed && !_retry;
        public int ProfileCount => _profiles.Count;
        /// <summary>Milliseconds of the last profile builds.</summary>
        public double LastProfileMilliseconds { get; private set; }
        /// <summary>Time split of the last editor profile builds, or null.</summary>
        public string BuildReport { get; private set; }
        public string Diagnostic { get; private set; }

        public void Reset()
        {
            Dispose();
            Instances.Clear();
            _profileIndex.Clear();
            _profiles.Clear();
            _alphaMaps.Clear();
            _revisions.Clear();
            _buckets.Clear();
            _changedAreas.Clear();
            _hashes.Clear();
            _missing.Clear();
            _waiting.Clear();
            _hasRefreshed = false;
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
                var instances = new List<Instance>(Instances.Count);
                var hashes = new Dictionary<ulong, Bounds>(_hashes.Count);
                _revisions.Clear();
                foreach (InstanceRenderer renderer in InstanceOcclusion.Renderers)
                {
                    if (!TakesPart(renderer)) continue;
                    var revisions = new uint[renderer.PrototypeCount];
                    for (int p = 0; p < revisions.Length; p++)
                    {
                        revisions[p] = renderer.GetPlacementRevision(p);
                        InstancePrototype prototype = renderer.GetPrototype(p);
                        if (prototype == null || !_profileIndex.TryGetValue(prototype, out int profile) || profile < 0)
                        {
                            continue;
                        }
                        renderer.CopyPlacements(p, _transforms);
                        foreach (Matrix4x4 transform in _transforms)
                        {
                            Instance instance = CreateInstance(transform, profile);
                            // Equal placements of one prototype add their density. The hash keeps one key for each.
                            while (hashes.ContainsKey(instance.Hash)) instance.Hash++;
                            hashes.Add(instance.Hash, instance.Bounds);
                            instances.Add(instance);
                        }
                    }
                    _revisions[renderer] = revisions;
                }

                if (_hasRefreshed)
                {
                    AddDifferences(_hashes, hashes);
                    AddDifferences(hashes, _hashes);
                }
                _hashes = hashes;
                Instances.Clear();
                Instances.AddRange(instances);
                BuildBuckets();
                _instancesChanged = true;
                _hasRefreshed = true;
                FinishProfiles(Milliseconds(Stopwatch.GetTimestamp() - start));
            }
        }

        /// <summary>World xz areas whose placements changed since the last call.</summary>
        public List<Rect> TakeChangedAreas()
        {
            var areas = new List<Rect>(_changedAreas);
            _changedAreas.Clear();
            return areas;
        }

        /// <summary>Add the indices of the instances whose bounds overlap the area. Each index is added once.</summary>
        public void Query(Rect area, List<int> result, int maximum)
        {
            if (++_queryStamp == int.MaxValue)
            {
                Array.Clear(_queryMarks, 0, _queryMarks.Length);
                _queryStamp = 1;
            }
            int start = result.Count;
            int x0 = Mathf.FloorToInt(area.xMin / BucketSize);
            int x1 = Mathf.FloorToInt(area.xMax / BucketSize);
            int z0 = Mathf.FloorToInt(area.yMin / BucketSize);
            int z1 = Mathf.FloorToInt(area.yMax / BucketSize);
            for (int z = z0; z <= z1; z++)
            for (int x = x0; x <= x1; x++)
            {
                if (!_buckets.TryGetValue(Key(x, z), out List<int> bucket)) continue;
                foreach (int index in bucket)
                {
                    if (_queryMarks[index] == _queryStamp) continue;
                    _queryMarks[index] = _queryStamp;
                    Bounds bounds = Instances[index].Bounds;
                    if (bounds.max.x < area.xMin || bounds.min.x > area.xMax ||
                        bounds.max.z < area.yMin || bounds.min.z > area.yMax) continue;
                    if (result.Count - start >= maximum)
                    {
                        Diagnostic = "A field block holds more than " + maximum + " canopy placements.";
                        return;
                    }
                    result.Add(index);
                }
            }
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
            if (_instancesChanged || _instanceBuffer == null)
            {
                UploadInstances(commands);
                _instancesChanged = false;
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
            _instancesChanged = Instances.Count > 0;
        }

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

        private Instance CreateInstance(Matrix4x4 localToWorld, int profileIndex)
        {
            CanopyProfile profile = _profiles[profileIndex];
            Vector3 min = profile.Origin;
            Vector3 max = profile.Origin + profile.Cell * (Vector3)profile.Size;
            var bounds = new Bounds(localToWorld.MultiplyPoint3x4(min), Vector3.zero);
            for (int corner = 1; corner < 8; corner++)
            {
                var point = new Vector3((corner & 1) != 0 ? max.x : min.x, (corner & 2) != 0 ? max.y : min.y,
                    (corner & 4) != 0 ? max.z : min.z);
                bounds.Encapsulate(localToWorld.MultiplyPoint3x4(point));
            }

            ulong hash = 1469598103934665603UL;
            unchecked
            {
                hash = (hash ^ (ulong)profileIndex) * 1099511628211UL;
                for (int i = 0; i < 12; i++)
                {
                    hash = (hash ^ (uint)BitConverter.SingleToInt32Bits(localToWorld[i])) * 1099511628211UL;
                }
            }
            return new Instance
            {
                WorldToLocal = localToWorld.inverse,
                Bounds = bounds,
                Profile = profileIndex,
                Scale = Mathf.Pow(Mathf.Abs(localToWorld.determinant), 1f / 3f),
                Hash = hash
            };
        }

        private void AddDifferences(Dictionary<ulong, Bounds> from, Dictionary<ulong, Bounds> other)
        {
            foreach (KeyValuePair<ulong, Bounds> pair in from)
            {
                if (other.ContainsKey(pair.Key)) continue;
                Bounds bounds = pair.Value;
                _changedAreas.Add(new Rect(bounds.min.x, bounds.min.z, bounds.size.x, bounds.size.z));
            }
        }

        private void BuildBuckets()
        {
            foreach (List<int> bucket in _buckets.Values)
            {
                bucket.Clear();
            }
            for (int i = 0; i < Instances.Count; i++)
            {
                Bounds bounds = Instances[i].Bounds;
                int x0 = Mathf.FloorToInt(bounds.min.x / BucketSize);
                int x1 = Mathf.FloorToInt(bounds.max.x / BucketSize);
                int z0 = Mathf.FloorToInt(bounds.min.z / BucketSize);
                int z1 = Mathf.FloorToInt(bounds.max.z / BucketSize);
                for (int z = z0; z <= z1; z++)
                for (int x = x0; x <= x1; x++)
                {
                    long key = Key(x, z);
                    if (!_buckets.TryGetValue(key, out List<int> bucket))
                    {
                        bucket = new List<int>();
                        _buckets.Add(key, bucket);
                    }
                    bucket.Add(i);
                }
            }
            if (_queryMarks.Length < Instances.Count)
            {
                _queryMarks = new int[Mathf.NextPowerOfTwo(Instances.Count)];
                _queryStamp = 0;
            }
        }

        private static long Key(int x, int z)
        {
            return ((long)x << 32) ^ (uint)z;
        }
        #endregion

        #region Upload
        private void UploadInstances(CommandBuffer commands)
        {
            var data = new InstanceGpu[Mathf.Max(1, Instances.Count)];
            for (int i = 0; i < Instances.Count; i++)
            {
                Instance instance = Instances[i];
                Matrix4x4 m = instance.WorldToLocal;
                data[i] = new InstanceGpu
                {
                    Row0 = m.GetRow(0),
                    Row1 = m.GetRow(1),
                    Row2 = m.GetRow(2),
                    BoundsMin = instance.Bounds.min,
                    BoundsMax = instance.Bounds.max,
                    Data = new Vector4(instance.Profile, 1f / instance.Scale, instance.Scale, 0f)
                };
            }
            Ensure(ref _instanceBuffer, data.Length, 96);
            commands.SetBufferData(_instanceBuffer, data);
        }

        private void UploadProfiles(CommandBuffer commands)
        {
            var info = new ProfileGpu[Mathf.Max(1, _profiles.Count)];
            var voxels = new List<float>();
            for (int i = 0; i < _profiles.Count; i++)
            {
                CanopyProfile profile = _profiles[i];
                int start = voxels.Count;
                voxels.AddRange(profile.Extinction);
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
            if (voxels.Count == 0) voxels.Add(0f);
            Ensure(ref _profileBuffer, info.Length, 64);
            Ensure(ref _profileDataBuffer, voxels.Count, 4);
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
