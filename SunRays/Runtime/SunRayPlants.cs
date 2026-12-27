using System;
using System.Collections.Generic;
using LoogaSoft.VirtualGeometry;
using Unity.Collections;
using Unity.Mathematics;
using UnityEngine;
using UnityEngine.Rendering;

namespace LoogaSoft.SunRays
{
    /// <summary>
    /// The virtual geometry in the ray data: plants, rocks and grass. The GPU finds the instances around the camera and sorts them by
    /// mesh and level of detail, as Unreal builds its ray scene from the GPU scene. The CPU gets only the number of instances of
    /// each level. A large plant near the camera gets an own mesh, whose detail follows the distance of each part.
    /// </summary>
    internal sealed class SunRayPlants : IDisposable
    {
        // Keep in sync with LoogaSunRayInstances.compute.
        private const int Levels = 8;
        private const int CountsStart = 2;
        private const int SingleInstances = 8;
        private const uint LargeFlag = 0x80000000u;
        private const int FoundStride = 13 * sizeof(float);
        private const int GroupSize = 64;
        private const int GroupLimit = 65535;

        private const float Range = 2000f;
        private const float SmallDistance = 300f;
        private const float SmallRadius = 3f;
        private const float LargeRadius = 6f;
        private const float LargeDistance = 120f;
        // A level with more triangles is too large for a few instances.
        private const int HeavyTriangles = 150000;
        private const int LargeCapacity = 2048;
        private const int MinimumFound = 1 << 16;
        // Four pixels at a height of 2160 pixels. The sun makes the edge of a shadow about 0.009 wide for each unit of distance.
        private const float LargeErrorPerDistance = 0.0024f;
        private const float SmallestError = 0.003f;
        private const float ThinAboveError = 0.02f;
        private const int FirstThinLevel = 3;
        // The camera moves this far, as a part of the distance, before a large plant gets a new mesh.
        private const float LargeMovePart = 0.35f;
        private const float LargeMoveMinimum = 10f;
        // A mesh that no search used for this many searches goes.
        private const int KeptSearches = 6;
        // The world has room for a multiple of this many instances.
        private const int WorldStep = 1 << 16;
        private const int NoHandle = -1;

        // The distance from which the next level is good enough, and the largest distance between a level and the surface, in meters.
        private static readonly float[] s_Edges = { 10f, 20f, 40f, 80f, 160f, 320f };
        private static readonly float[] s_Errors = { 0.003f, 0.008f, 0.02f, 0.045f, 0.09f, 0.19f, 0.38f };
        private static readonly Vector4[] s_EdgeVectors = Pack(s_Edges);
        private static readonly Vector4[] s_ErrorVectors = Pack(s_Errors);
        private static readonly ProfilingSampler FindSampler = new("Looga Sun Rays Find Plants");
        private static readonly ProfilingSampler PlaceSampler = new("Looga Sun Rays Place Plants");

        private static class Ids
        {
            public static readonly int MeshTable = Shader.PropertyToID("_VgMeshTableRows");
            public static readonly int Found = Shader.PropertyToID("_SunFound");
            public static readonly int FoundOut = Shader.PropertyToID("_SunFoundOut");
            public static readonly int LargeOut = Shader.PropertyToID("_SunLargeOut");
            public static readonly int CountsOut = Shader.PropertyToID("_SunCountsOut");
            public static readonly int Heavy = Shader.PropertyToID("_SunHeavy");
            public static readonly int Groups = Shader.PropertyToID("_SunGroups");
            public static readonly int PlacedOut = Shader.PropertyToID("_SunPlacedOut");
            public static readonly int MatricesOut = Shader.PropertyToID("_SunMatricesOut");
            public static readonly int Place = Shader.PropertyToID("_SunPlace");
            public static readonly int Limits = Shader.PropertyToID("_SunLimits");
            public static readonly int Edges = Shader.PropertyToID("_SunEdges");
            public static readonly int Errors = Shader.PropertyToID("_SunErrors");
            public static readonly int Slack = Shader.PropertyToID("_SunSlack");
            public static readonly int FirstSlot = Shader.PropertyToID("_SunFirstSlot");
            public static readonly int Slots = Shader.PropertyToID("_SunSlots");
            public static readonly int FoundCapacity = Shader.PropertyToID("_SunFoundCapacity");
            public static readonly int LargeCapacity = Shader.PropertyToID("_SunLargeCapacity");
            public static readonly int CountWords = Shader.PropertyToID("_SunCountWords");
            public static readonly int FoundCount = Shader.PropertyToID("_SunFoundCount");
        }

        // The layout of FoundInstance (LoogaSunRayInstances.compute).
        private struct FoundInstance
        {
            public float4 Row0;
            public float4 Row1;
            public float4 Row2;
            public uint Key;
        }

        // The instances of one mesh level.
        private struct Group
        {
            public int Key;
            public int Count;
            public VgMeshData Data;
            public int Level;
        }

        // A plant with an own mesh.
        private sealed class Large
        {
            public Matrix4x4 Matrix;
            public SunRayMesh Shown;
            public SunRayMesh Next;
            public Vector3 Eye;
            public int LastUse;
        }

        private readonly SunRayMeshQueue _queue;
        private readonly ComputeShader _shader = Resources.Load<ComputeShader>("LoogaSunRayInstances");
        private readonly int _clearKernel;
        private readonly int _findKernel;
        private readonly int _placeKernel;
        private readonly Dictionary<(Hash128 Mesh, int Level), SunRayMesh> _levels = new();
        private readonly Dictionary<(Hash128 Mesh, Matrix4x4 Matrix), Large> _large = new();
        // One bit for each level with too many triangles for a few instances.
        private readonly Dictionary<Hash128, uint> _heavy = new();
        private readonly List<Group> _groups = new();
        private readonly List<Large> _wantedLarge = new();
        private readonly List<int> _handles = new();
        private readonly List<(Hash128 Mesh, int Level)> _unusedLevels = new();
        private readonly List<(Hash128 Mesh, Matrix4x4 Matrix)> _unusedLarge = new();
        private readonly List<SunRayMesh> _replaced = new();

        private GraphicsBuffer _found;
        private GraphicsBuffer _largeFound;
        private GraphicsBuffer _counts;
        private GraphicsBuffer _heavyKeys;
        private GraphicsBuffer _groupRanges;
        private GraphicsBuffer _placed;
        private GraphicsBuffer _matrices;
        private GraphicsBuffer _arguments;
        private VgMeshData[] _sources = Array.Empty<VgMeshData>();
        private uint[] _countData = Array.Empty<uint>();
        private FoundInstance[] _largeData = Array.Empty<FoundInstance>();
        private int _countReadbacks;
        private int _search;
        private int _readSearch;
        private bool _readFailed;
        private Vector3 _place;
        private bool _placePending;
        private int _worldCapacity;
        private int _spareHandle = NoHandle;
        private uint _spareArguments;
        private bool _hasNewHeavy;

        public SunRayPlants(SunRayMeshQueue queue)
        {
            _queue = queue;
            if (!_shader) return;

            _clearKernel = _shader.FindKernel("ClearCounts");
            _findKernel = _shader.FindKernel("FindInstances");
            _placeKernel = _shader.FindKernel("PlaceInstances");
        }

        public bool IsSupported => _shader && _shader.IsSupported(_clearKernel) && _shader.IsSupported(_findKernel) &&
            _shader.IsSupported(_placeKernel);
        public bool IsCounting => _countReadbacks > 0;
        public int InstanceCount { get; private set; }
        public int LevelCount => _groups.Count;
        public int LargeCount => _wantedLarge.Count;

        /// <summary>The triangles of the meshes in the last commit.</summary>
        public long TriangleCount { get; private set; }

        /// <summary>
        /// Finds the instances around a place. The numbers arrive a few frames later (<see cref="IsCounting"/>). slack: how far the
        /// camera can move before the next search.
        /// </summary>
        public void Find(Vector3 place, float slack)
        {
            VgScene scene = VgScene.Default;
            _place = place;
            _search++;
            _hasNewHeavy = false;
            int meshes = scene.HasInstanceRecords ? scene.MeshSlotCount : 0;
            Array.Resize(ref _sources, meshes);
            for (int slot = 0; slot < meshes; slot++) _sources[slot] = scene.GetMeshSource(slot);

            int words = CountsStart + meshes * Levels;
            if (_countData.Length != words) _countData = new uint[words];
            Array.Clear(_countData, 0, words);
            if (meshes == 0) return;

            Ensure(ref _counts, words, sizeof(uint), GraphicsBuffer.Target.Structured, "Looga Sun Rays Counts");
            Ensure(ref _found, MinimumFound, FoundStride, GraphicsBuffer.Target.Structured, "Looga Sun Rays Found");
            Ensure(ref _largeFound, LargeCapacity, FoundStride, GraphicsBuffer.Target.Structured, "Looga Sun Rays Large");
            WriteHeavyKeys(meshes);

            CommandBuffer commands = CommandBufferPool.Get("Looga Sun Rays Find Plants");
            using (new ProfilingScope(commands, FindSampler))
            {
                RecordFind(commands, scene, words, slack);
            }
            Graphics.ExecuteCommandBuffer(commands);
            CommandBufferPool.Release(commands);

            int search = _search;
            _countReadbacks = 2;
            _readFailed = false;
            AsyncGPUReadback.Request(_counts, words * sizeof(uint), 0, request => TakeCounts(request, search));
            AsyncGPUReadback.Request(_largeFound, request => TakeLarge(request, search));
        }

        /// <summary>
        /// Asks for the meshes of the last search. False when the search must run again: more instances than expected, or a
        /// failed readback.
        /// </summary>
        public bool RequestMeshes()
        {
            if (_readFailed) return false;

            _groups.Clear();
            _wantedLarge.Clear();
            InstanceCount = _countData.Length > 0 ? (int)_countData[0] : 0;
            if (_found != null && InstanceCount > _found.count)
            {
                Ensure(ref _found, InstanceCount + InstanceCount / 4, FoundStride, GraphicsBuffer.Target.Structured,
                    "Looga Sun Rays Found");
                return false;
            }

            for (int slot = 0; slot < _sources.Length; slot++)
            {
                VgMeshData data = _sources[slot];
                if (data == null) continue;

                _heavy.TryGetValue(data.SourceHash, out uint heavy);
                for (int level = 0; level < Levels; level++)
                {
                    int count = (int)_countData[CountsStart + slot * Levels + level];
                    // The instances of a heavy level with few of them are in the list of large plants.
                    if (count == 0 || (heavy >> level & 1u) != 0u && count <= SingleInstances) continue;

                    RequestLevel(data, level, count);
                    _groups.Add(new Group { Key = slot * Levels + level, Count = count, Data = data, Level = level });
                }
            }
            int large = _countData.Length > 1 ? Mathf.Min((int)_countData[1], LargeCapacity) : 0;
            for (int index = 0; index < large; index++) RequestLarge(_largeData[index]);
            return true;
        }

        /// <summary>
        /// True while a mesh of the last search is not there. needsFind: a level has too many triangles for its few instances, so
        /// the next search gives each one an own mesh.
        /// </summary>
        public bool IsPending(out bool needsFind)
        {
            bool pending = false;
            foreach (Group group in _groups)
            {
                SunRayMesh mesh = RequestLevel(group.Data, group.Level, group.Count);
                pending |= mesh != null && mesh.IsPending;
            }
            foreach (Large large in _wantedLarge) pending |= large.Next is { IsPending: true };
            needsFind = _hasNewHeavy;
            return pending;
        }

        /// <summary>
        /// Puts the instances of the last search into the world in place of the old ones. A level without a mesh takes the nearest
        /// one that is ready.
        /// </summary>
        public void Commit(RayTracingAccelerationStructure world)
        {
            // First: Unity gives a new list that is equal to an old one the same handle, so a later remove takes the new list away.
            // The ray data of the meshes stays, because the structure of the queue holds each of them.
            foreach (int handle in _handles) world.RemoveInstance(handle);
            _handles.Clear();
            RemoveSpare(world);
            TriangleCount = 0;
            CommitLevels(world);
            CommitLarge(world);
            ReleaseUnused();
        }

        /// <summary>
        /// Fills the world with empty instances up to a rounded number, as Unreal rounds the size of its ray scene. Call it before
        /// each build: Unity keeps the memory of each different size, about 30 MB for 200,000 instances.
        /// </summary>
        public void FillWorld(RayTracingAccelerationStructure world)
        {
            RemoveSpare(world);
            if (_matrices == null) return;

            int used = (int)world.GetInstanceCount();
            if (used > _worldCapacity || used < _worldCapacity / 2) _worldCapacity = RoundUp(used);
            // The GPU reads no matrix, because the number of instances in the arguments is zero.
            int spare = Mathf.Min(_worldCapacity - used, _matrices.count);
            if (spare == 0) return;

            Mesh mesh = null;
            foreach (SunRayMesh level in _levels.Values)
            {
                if (!level.IsReady) continue;

                mesh = level.Mesh;
                break;
            }
            if (!mesh) return;

            _spareHandle = world.AddInstancesIndirect(_queue.Configure(mesh, 0), _matrices, spare, _arguments, _spareArguments, 0);
        }

        /// <summary>Records the sort of the matrices. The build of the world must come after it.</summary>
        public void Record(CommandBuffer commands)
        {
            if (!_placePending) return;

            _placePending = false;
            using (new ProfilingScope(commands, PlaceSampler))
            {
                int keys = _groupRanges.count;
                commands.SetComputeIntParam(_shader, Ids.CountWords, keys);
                commands.SetComputeBufferParam(_shader, _clearKernel, Ids.CountsOut, _placed);
                commands.DispatchCompute(_shader, _clearKernel, (keys + GroupSize - 1) / GroupSize, 1, 1);

                commands.SetComputeIntParam(_shader, Ids.FoundCount, InstanceCount);
                commands.SetComputeBufferParam(_shader, _placeKernel, Ids.Found, _found);
                commands.SetComputeBufferParam(_shader, _placeKernel, Ids.Groups, _groupRanges);
                commands.SetComputeBufferParam(_shader, _placeKernel, Ids.PlacedOut, _placed);
                commands.SetComputeBufferParam(_shader, _placeKernel, Ids.MatricesOut, _matrices);
                commands.DispatchCompute(_shader, _placeKernel, (InstanceCount + GroupSize - 1) / GroupSize, 1, 1);
            }
        }

        public void Dispose()
        {
            // A readback that is still on its way belongs to an older search.
            _search++;
            _countReadbacks = 0;
            foreach (SunRayMesh mesh in _levels.Values) _queue.Release(mesh);
            foreach (Large large in _large.Values) Release(large);
            _levels.Clear();
            _large.Clear();
            Release(ref _found);
            Release(ref _largeFound);
            Release(ref _counts);
            Release(ref _heavyKeys);
            Release(ref _groupRanges);
            Release(ref _placed);
            Release(ref _matrices);
            Release(ref _arguments);
        }

        #region Search
        private void RecordFind(CommandBuffer commands, VgScene scene, int words, float slack)
        {
            commands.SetComputeIntParam(_shader, Ids.CountWords, words);
            commands.SetComputeBufferParam(_shader, _clearKernel, Ids.CountsOut, _counts);
            commands.DispatchCompute(_shader, _clearKernel, (words + GroupSize - 1) / GroupSize, 1, 1);

            scene.BindInstances(commands, _shader, _findKernel);
            commands.SetComputeBufferParam(_shader, _findKernel, Ids.MeshTable, scene.MeshTable);
            commands.SetComputeBufferParam(_shader, _findKernel, Ids.Heavy, _heavyKeys);
            commands.SetComputeBufferParam(_shader, _findKernel, Ids.CountsOut, _counts);
            commands.SetComputeBufferParam(_shader, _findKernel, Ids.FoundOut, _found);
            commands.SetComputeBufferParam(_shader, _findKernel, Ids.LargeOut, _largeFound);
            commands.SetComputeVectorParam(_shader, Ids.Place, new Vector4(_place.x, _place.y, _place.z, Range));
            commands.SetComputeVectorParam(_shader, Ids.Limits, new Vector4(SmallDistance, SmallRadius, LargeRadius, LargeDistance));
            commands.SetComputeVectorArrayParam(_shader, Ids.Edges, s_EdgeVectors);
            commands.SetComputeVectorArrayParam(_shader, Ids.Errors, s_ErrorVectors);
            commands.SetComputeFloatParam(_shader, Ids.Slack, slack);
            commands.SetComputeIntParam(_shader, Ids.FoundCapacity, _found.count);
            commands.SetComputeIntParam(_shader, Ids.LargeCapacity, LargeCapacity);
            DispatchSlots(commands, 0, scene.InstanceHighWater);
            DispatchSlots(commands, VgScene.RangeSlotBase, scene.RangeSlotLength);
        }

        private void DispatchSlots(CommandBuffer commands, int first, int slots)
        {
            for (int done = 0; done < slots; done += GroupLimit * GroupSize)
            {
                int count = Mathf.Min(slots - done, GroupLimit * GroupSize);
                commands.SetComputeIntParam(_shader, Ids.FirstSlot, first + done);
                commands.SetComputeIntParam(_shader, Ids.Slots, count);
                commands.DispatchCompute(_shader, _findKernel, (count + GroupSize - 1) / GroupSize, 1, 1);
            }
        }

        private void WriteHeavyKeys(int meshes)
        {
            Ensure(ref _heavyKeys, meshes * Levels, sizeof(uint), GraphicsBuffer.Target.Structured, "Looga Sun Rays Heavy Levels");
            var keys = new NativeArray<uint>(meshes * Levels, Allocator.Temp);
            for (int slot = 0; slot < meshes; slot++)
            {
                if (_sources[slot] == null || !_heavy.TryGetValue(_sources[slot].SourceHash, out uint heavy)) continue;

                for (int level = 0; level < Levels; level++) keys[slot * Levels + level] = heavy >> level & 1u;
            }
            _heavyKeys.SetData(keys);
            keys.Dispose();
        }

        private void TakeCounts(AsyncGPUReadbackRequest request, int search)
        {
            if (search != _search) return;

            _countReadbacks--;
            _readFailed |= request.hasError;
            if (!request.hasError) request.GetData<uint>().CopyTo(_countData);
        }

        private void TakeLarge(AsyncGPUReadbackRequest request, int search)
        {
            if (search != _search) return;

            _countReadbacks--;
            _readFailed |= request.hasError;
            if (request.hasError) return;

            NativeArray<FoundInstance> data = request.GetData<FoundInstance>();
            if (_largeData.Length != data.Length) _largeData = new FoundInstance[data.Length];
            data.CopyTo(_largeData);
        }
        #endregion

        #region Meshes
        // The mesh of a level, or of the next finer one when the level has no triangles. Null: no level has triangles.
        private SunRayMesh RequestLevel(VgMeshData data, int level, int count)
        {
            for (int finer = Mathf.Min(level, s_Errors.Length - 1); finer >= 0; finer--)
            {
                if (!_levels.TryGetValue((data.SourceHash, finer), out SunRayMesh mesh))
                {
                    if (!CanRead(data)) return null;

                    var request = new SunRayCutRequest
                    {
                        Error = s_Errors[finer],
                        ThinError = finer >= FirstThinLevel ? s_Errors[finer] : 0f
                    };
                    mesh = new SunRayMesh { Work = () => SunRayCut.Run(data, request), MaximumTriangles = HeavyTriangles };
                    _levels.Add((data.SourceHash, finer), mesh);
                    _queue.Add(mesh);
                }
                mesh.LastUse = _search;
                if (mesh.State == SunRayMesh.Progress.TooLarge)
                {
                    if (count <= SingleInstances)
                    {
                        _heavy.TryGetValue(data.SourceHash, out uint heavy);
                        _heavy[data.SourceHash] = heavy | 1u << level;
                        _hasNewHeavy = true;
                        return mesh;
                    }
                    mesh.MaximumTriangles = int.MaxValue;
                    _queue.Add(mesh);
                }
                if (mesh.State != SunRayMesh.Progress.Empty) return mesh;
            }
            return null;
        }

        private void RequestLarge(in FoundInstance found)
        {
            int key = (int)(found.Key & ~LargeFlag);
            VgMeshData data = _sources[key / Levels];
            if (data == null || !CanRead(data)) return;

            var matrix = Matrix4x4.identity;
            matrix.SetRow(0, found.Row0);
            matrix.SetRow(1, found.Row1);
            matrix.SetRow(2, found.Row2);
            float scale = Mathf.Max(matrix.GetColumn(0).magnitude, matrix.GetColumn(1).magnitude, matrix.GetColumn(2).magnitude);
            float distance = Mathf.Max(0f, Vector3.Distance(matrix.MultiplyPoint3x4(data.Sphere), _place) - data.Sphere.w * scale);
            // The instances of a heavy level that is common are in a group.
            if ((found.Key & LargeFlag) == 0u && _countData[CountsStart + key] > SingleInstances) return;

            if (!_large.TryGetValue((data.SourceHash, matrix), out Large large))
            {
                large = new Large { Matrix = matrix };
                _large.Add((data.SourceHash, matrix), large);
            }
            // The list can hold an instance only once.
            if (large.LastUse == _search) return;

            large.LastUse = _search;
            _wantedLarge.Add(large);
            bool hasMesh = large.Shown != null || large.Next != null;
            float allowedMove = Mathf.Max(LargeMoveMinimum, distance * LargeMovePart);
            if (hasMesh && Vector3.Distance(large.Eye, _place) <= allowedMove) return;

            var request = new SunRayCutRequest
            {
                Error = SmallestError / scale,
                HasEye = 1,
                Eye = matrix.inverse.MultiplyPoint3x4(_place),
                ErrorPerDistance = LargeErrorPerDistance,
                ThinAbove = ThinAboveError / scale
            };
            if (large.Next != null) _queue.Release(large.Next);
            large.Eye = _place;
            large.Next = new SunRayMesh { Work = () => SunRayCut.Run(data, request) };
            _queue.Add(large.Next);
        }

        // The pages of a player mesh are in a file.
        private static bool CanRead(VgMeshData data)
        {
            return data.Paged == null || data.Paged.TryCheck(data, out _);
        }

        // The nearest level with a mesh, finer ones first.
        private SunRayMesh FindReady(VgMeshData data, int level, int count)
        {
            SunRayMesh wanted = RequestLevel(data, level, count);
            if (wanted == null || wanted.IsReady) return wanted;

            for (int step = 1; step < Levels; step++)
            {
                if (_levels.TryGetValue((data.SourceHash, level - step), out SunRayMesh finer) && finer.IsReady) return finer;
                if (_levels.TryGetValue((data.SourceHash, level + step), out SunRayMesh coarser) && coarser.IsReady) return coarser;
            }
            return null;
        }
        #endregion

        #region Commit
        private void CommitLevels(RayTracingAccelerationStructure world)
        {
            if (_groups.Count == 0) return;

            int keys = _sources.Length * Levels;
            var ranges = new NativeArray<uint2>(keys, Allocator.Temp);
            // The last one stays zero, for the empty instances.
            var arguments = new NativeArray<uint2>(_groups.Count + 1, Allocator.Temp);
            int total = 0;
            for (int index = 0; index < _groups.Count; index++)
            {
                Group group = _groups[index];
                SunRayMesh mesh = FindReady(group.Data, group.Level, group.Count);
                if (mesh is not { IsReady: true }) continue;

                ranges[group.Key] = arguments[index] = new uint2((uint)total, (uint)group.Count);
                total += group.Count;
            }
            if (total > 0)
            {
                Ensure(ref _groupRanges, keys, 2 * sizeof(uint), GraphicsBuffer.Target.Structured, "Looga Sun Rays Groups");
                Ensure(ref _placed, _groupRanges.count, sizeof(uint), GraphicsBuffer.Target.Structured, "Looga Sun Rays Placed");
                Ensure(ref _matrices, RoundUp(total), 16 * sizeof(float), GraphicsBuffer.Target.Structured, "Looga Sun Rays Matrices");
                Ensure(ref _arguments, arguments.Length * 2, sizeof(uint), GraphicsBuffer.Target.Raw, "Looga Sun Rays Arguments");
                _groupRanges.SetData(ranges);
                _arguments.SetData(arguments.Reinterpret<uint>(2 * sizeof(uint)));
                for (int index = 0; index < _groups.Count; index++)
                {
                    if (arguments[index].y == 0u) continue;

                    SunRayMesh mesh = FindReady(_groups[index].Data, _groups[index].Level, _groups[index].Count);
                    mesh.LastUse = _search;
                    TriangleCount += mesh.Triangles;
                    _handles.Add(world.AddInstancesIndirect(_queue.Configure(mesh.Mesh, 0), _matrices, (int)arguments[index].y,
                        _arguments, (uint)(index * 2 * sizeof(uint)), 0));
                }
                _spareArguments = (uint)(_groups.Count * 2 * sizeof(uint));
                _placePending = true;
            }
            ranges.Dispose();
            arguments.Dispose();
        }

        private void RemoveSpare(RayTracingAccelerationStructure world)
        {
            if (_spareHandle != NoHandle) world.RemoveInstance(_spareHandle);
            _spareHandle = NoHandle;
        }

        private static int RoundUp(int instances)
        {
            return (instances + WorldStep - 1) / WorldStep * WorldStep;
        }

        private void CommitLarge(RayTracingAccelerationStructure world)
        {
            foreach (Large large in _wantedLarge)
            {
                if (large.Next is { IsPending: false })
                {
                    if (large.Shown != null) _replaced.Add(large.Shown);
                    large.Shown = large.Next;
                    large.Next = null;
                }
                if (large.Shown is not { IsReady: true }) continue;

                TriangleCount += large.Shown.Triangles;
                _handles.Add(world.AddInstance(_queue.Configure(large.Shown.Mesh, 0), large.Matrix));
            }
        }

        private void ReleaseUnused()
        {
            foreach (SunRayMesh mesh in _replaced) _queue.Release(mesh);
            _replaced.Clear();

            foreach (KeyValuePair<(Hash128, int), SunRayMesh> pair in _levels)
            {
                if (_search - pair.Value.LastUse > KeptSearches && !pair.Value.IsPending) _unusedLevels.Add(pair.Key);
            }
            foreach ((Hash128, int) key in _unusedLevels)
            {
                _queue.Release(_levels[key]);
                _levels.Remove(key);
            }
            _unusedLevels.Clear();

            foreach (KeyValuePair<(Hash128, Matrix4x4), Large> pair in _large)
            {
                if (pair.Value.LastUse != _search) _unusedLarge.Add(pair.Key);
            }
            foreach ((Hash128, Matrix4x4) key in _unusedLarge)
            {
                Release(_large[key]);
                _large.Remove(key);
            }
            _unusedLarge.Clear();
        }

        private void Release(Large large)
        {
            if (large.Shown != null) _queue.Release(large.Shown);
            if (large.Next != null) _queue.Release(large.Next);
        }
        #endregion

        private static Vector4[] Pack(float[] values)
        {
            var vectors = new Vector4[2];
            for (int index = 0; index < values.Length; index++) vectors[index >> 2][index & 3] = values[index];
            return vectors;
        }

        private static void Ensure(ref GraphicsBuffer buffer, int count, int stride, GraphicsBuffer.Target target, string name)
        {
            if (buffer != null && buffer.count >= count) return;

            int capacity = buffer == null ? count : Mathf.Max(count, buffer.count + buffer.count / 4);
            buffer?.Release();
            buffer = new GraphicsBuffer(target, capacity, stride) { name = name };
        }

        private static void Release(ref GraphicsBuffer buffer)
        {
            buffer?.Release();
            buffer = null;
        }
    }
}
