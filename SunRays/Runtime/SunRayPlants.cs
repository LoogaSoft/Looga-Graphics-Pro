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
    /// mesh, as Unreal builds its ray scene from the GPU scene. The CPU gets only the number of instances of each mesh. Each mesh has
    /// one shape in the ray data at all distances, as the fallback mesh of Unreal. So a shadow never changes with the camera, and a new
    /// place needs no new meshes.
    /// </summary>
    internal sealed class SunRayPlants : IDisposable
    {
        // Keep in sync with LoogaSunRayInstances.compute.
        private const int CountsStart = 1;
        private const int FoundStride = 13 * sizeof(float);
        private const int GroupSize = 64;
        private const int GroupLimit = 65535;

        private const float Range = 2000f;
        private const float SmallDistance = 300f;
        private const float SmallRadius = 3f;
        private const int MinimumFound = 1 << 16;
        // The largest distance between the surface and the triangles, in meters.
        private const float Error = 0.02f;
        // The same for a mesh with a radius up to this one.
        private const float SmallMeshError = 0.008f;
        private const float SmallMeshRadius = 6f;
        // A giant tree with more triangles gets coarser with the distance from its foot. Its crown is far above the ground, and the size
        // of the sun makes the edge of a shadow about 0.009 wide for each unit of distance.
        private const int MostTriangles = 250000;
        private const float FirstErrorPerDistance = 0.0012f;
        private const float LastErrorPerDistance = 0.01f;
        // A mesh that is not in the scene for this many searches goes.
        private const int KeptSearches = 12;
        // The world has room for a multiple of this many instances.
        private const int WorldStep = 1 << 16;
        private const int NoHandle = -1;

        private static readonly ProfilingSampler FindSampler = new("Looga Sun Rays Find Plants");
        private static readonly ProfilingSampler PlaceSampler = new("Looga Sun Rays Place Plants");

        private static class Ids
        {
            public static readonly int MeshTable = Shader.PropertyToID("_VgMeshTableRows");
            public static readonly int Found = Shader.PropertyToID("_SunFound");
            public static readonly int FoundOut = Shader.PropertyToID("_SunFoundOut");
            public static readonly int CountsOut = Shader.PropertyToID("_SunCountsOut");
            public static readonly int Groups = Shader.PropertyToID("_SunGroups");
            public static readonly int PlacedOut = Shader.PropertyToID("_SunPlacedOut");
            public static readonly int MatricesOut = Shader.PropertyToID("_SunMatricesOut");
            public static readonly int Place = Shader.PropertyToID("_SunPlace");
            public static readonly int Limits = Shader.PropertyToID("_SunLimits");
            public static readonly int Slack = Shader.PropertyToID("_SunSlack");
            public static readonly int FirstSlot = Shader.PropertyToID("_SunFirstSlot");
            public static readonly int Slots = Shader.PropertyToID("_SunSlots");
            public static readonly int FoundCapacity = Shader.PropertyToID("_SunFoundCapacity");
            public static readonly int CountWords = Shader.PropertyToID("_SunCountWords");
            public static readonly int FoundCount = Shader.PropertyToID("_SunFoundCount");
        }

        // The instances of one mesh.
        private struct Group
        {
            public int Slot;
            public int Count;
            public SunRayMesh Mesh;
        }

        private readonly SunRayMeshQueue _queue;
        private readonly ComputeShader _shader = Resources.Load<ComputeShader>("LoogaSunRayInstances");
        private readonly int _clearKernel;
        private readonly int _findKernel;
        private readonly int _placeKernel;
        private readonly Dictionary<Hash128, SunRayMesh> _meshes = new();
        private readonly List<Group> _groups = new();
        private readonly List<int> _handles = new();
        private readonly List<Hash128> _unused = new();

        private GraphicsBuffer _found;
        private GraphicsBuffer _counts;
        private GraphicsBuffer _groupRanges;
        private GraphicsBuffer _placed;
        private GraphicsBuffer _matrices;
        private GraphicsBuffer _arguments;
        private VgMeshData[] _sources = Array.Empty<VgMeshData>();
        private uint[] _countData = Array.Empty<uint>();
        private bool _isCounting;
        private int _search;
        private bool _readFailed;
        private Vector3 _place;
        private bool _placePending;
        private int _worldCapacity;
        private int _spareHandle = NoHandle;
        private uint _spareArguments;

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
        public bool IsCounting => _isCounting;
        public int InstanceCount { get; private set; }
        public int MeshCount => _meshes.Count;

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
            int meshes = scene.HasInstanceRecords ? scene.MeshSlotCount : 0;
            Array.Resize(ref _sources, meshes);
            for (int slot = 0; slot < meshes; slot++) _sources[slot] = scene.GetMeshSource(slot);

            int words = CountsStart + meshes;
            if (_countData.Length != words) _countData = new uint[words];
            Array.Clear(_countData, 0, words);
            if (meshes == 0) return;

            Ensure(ref _counts, words, sizeof(uint), GraphicsBuffer.Target.Structured, "Looga Sun Rays Counts");
            Ensure(ref _found, MinimumFound, FoundStride, GraphicsBuffer.Target.Structured, "Looga Sun Rays Found");

            CommandBuffer commands = CommandBufferPool.Get("Looga Sun Rays Find Plants");
            using (new ProfilingScope(commands, FindSampler))
            {
                RecordFind(commands, scene, words, slack);
            }
            Graphics.ExecuteCommandBuffer(commands);
            CommandBufferPool.Release(commands);

            int search = _search;
            _isCounting = true;
            _readFailed = false;
            AsyncGPUReadback.Request(_counts, words * sizeof(uint), 0, request => TakeCounts(request, search));
        }

        /// <summary>
        /// Asks for the meshes of the last search. False when the search must run again: more instances than expected, or a
        /// failed readback.
        /// </summary>
        public bool RequestMeshes()
        {
            if (_readFailed) return false;

            _groups.Clear();
            InstanceCount = _countData.Length > 0 ? (int)_countData[0] : 0;
            if (_found != null && InstanceCount > _found.count)
            {
                Ensure(ref _found, InstanceCount + InstanceCount / 4, FoundStride, GraphicsBuffer.Target.Structured,
                    "Looga Sun Rays Found");
                return false;
            }

            // The meshes of this place first.
            for (int slot = 0; slot < _sources.Length; slot++)
            {
                int count = (int)_countData[CountsStart + slot];
                if (count == 0 || _sources[slot] == null) continue;

                SunRayMesh mesh = RequestMesh(_sources[slot]);
                if (mesh != null) _groups.Add(new Group { Slot = slot, Count = count, Mesh = mesh });
            }
            foreach (VgMeshData data in _sources)
            {
                if (data != null) RequestMesh(data);
            }
            return true;
        }

        /// <summary>True while a mesh of the last search is not there.</summary>
        public bool IsPending
        {
            get
            {
                foreach (Group group in _groups)
                {
                    if (group.Mesh.IsPending) return true;
                }
                return false;
            }
        }

        /// <summary>Puts the instances of the last search into the world in place of the old ones.</summary>
        public void Commit(RayTracingAccelerationStructure world)
        {
            // First: Unity gives a new list that is equal to an old one the same handle, so a later remove takes the new list away.
            // The ray data of the meshes stays, because the structure of the queue holds each of them.
            foreach (int handle in _handles) world.RemoveInstance(handle);
            _handles.Clear();
            RemoveSpare(world);
            TriangleCount = 0;
            CommitGroups(world);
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
            foreach (SunRayMesh ready in _meshes.Values)
            {
                if (!ready.IsReady) continue;

                mesh = ready.Mesh;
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
            _isCounting = false;
            foreach (SunRayMesh mesh in _meshes.Values) _queue.Release(mesh);
            _meshes.Clear();
            Release(ref _found);
            Release(ref _counts);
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
            commands.SetComputeBufferParam(_shader, _findKernel, Ids.CountsOut, _counts);
            commands.SetComputeBufferParam(_shader, _findKernel, Ids.FoundOut, _found);
            commands.SetComputeVectorParam(_shader, Ids.Place, new Vector4(_place.x, _place.y, _place.z, Range));
            commands.SetComputeVectorParam(_shader, Ids.Limits, new Vector4(SmallDistance, SmallRadius));
            commands.SetComputeFloatParam(_shader, Ids.Slack, slack);
            commands.SetComputeIntParam(_shader, Ids.FoundCapacity, _found.count);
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

        private void TakeCounts(AsyncGPUReadbackRequest request, int search)
        {
            if (search != _search) return;

            _isCounting = false;
            _readFailed = request.hasError;
            if (!_readFailed) request.GetData<uint>().CopyTo(_countData);
        }
        #endregion

        #region Meshes
        // Null: the mesh cannot be read now.
        private SunRayMesh RequestMesh(VgMeshData data)
        {
            if (!_meshes.TryGetValue(data.SourceHash, out SunRayMesh mesh))
            {
                if (!CanRead(data)) return null;

                mesh = new SunRayMesh { Work = () => MakeShape(data) };
                _meshes.Add(data.SourceHash, mesh);
                _queue.Add(mesh);
            }
            mesh.LastUse = _search;
            return mesh;
        }

        // Runs on a background thread.
        private static SunRayTriangles MakeShape(VgMeshData data)
        {
            float error = data.Sphere.w > SmallMeshRadius ? Error : SmallMeshError;
            SunRayTriangles shape = SunRayCut.Run(data, new SunRayCutRequest { Error = error });
            for (float slope = FirstErrorPerDistance; shape.TriangleCount > MostTriangles && slope < LastErrorPerDistance; slope *= 1.5f)
            {
                shape.Dispose();
                // The foot of a plant is at the zero point of its mesh.
                shape = SunRayCut.Run(data, new SunRayCutRequest { Error = error, HasEye = 1, ErrorPerDistance = slope, ThinAbove = error });
            }
            return shape;
        }

        // The pages of a player mesh are in a file.
        private static bool CanRead(VgMeshData data)
        {
            return data.Paged == null || data.Paged.TryCheck(data, out _);
        }
        #endregion

        #region Commit
        private void CommitGroups(RayTracingAccelerationStructure world)
        {
            if (_groups.Count == 0) return;

            var ranges = new NativeArray<uint2>(_sources.Length, Allocator.Temp);
            // The last one stays zero, for the empty instances.
            var arguments = new NativeArray<uint2>(_groups.Count + 1, Allocator.Temp);
            int total = 0;
            for (int index = 0; index < _groups.Count; index++)
            {
                Group group = _groups[index];
                if (!group.Mesh.IsReady) continue;

                ranges[group.Slot] = arguments[index] = new uint2((uint)total, (uint)group.Count);
                total += group.Count;
            }
            if (total > 0)
            {
                Ensure(ref _groupRanges, _sources.Length, 2 * sizeof(uint), GraphicsBuffer.Target.Structured, "Looga Sun Rays Groups");
                Ensure(ref _placed, _groupRanges.count, sizeof(uint), GraphicsBuffer.Target.Structured, "Looga Sun Rays Placed");
                Ensure(ref _matrices, RoundUp(total), 16 * sizeof(float), GraphicsBuffer.Target.Structured, "Looga Sun Rays Matrices");
                Ensure(ref _arguments, arguments.Length * 2, sizeof(uint), GraphicsBuffer.Target.Raw, "Looga Sun Rays Arguments");
                _groupRanges.SetData(ranges);
                _arguments.SetData(arguments.Reinterpret<uint>(2 * sizeof(uint)));
                for (int index = 0; index < _groups.Count; index++)
                {
                    if (arguments[index].y == 0u) continue;

                    SunRayMesh mesh = _groups[index].Mesh;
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

        private void ReleaseUnused()
        {
            foreach (KeyValuePair<Hash128, SunRayMesh> pair in _meshes)
            {
                if (_search - pair.Value.LastUse > KeptSearches && !pair.Value.IsPending) _unused.Add(pair.Key);
            }
            foreach (Hash128 key in _unused)
            {
                _queue.Release(_meshes[key]);
                _meshes.Remove(key);
            }
            _unused.Clear();
        }
        #endregion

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
