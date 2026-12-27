using System;
using LoogaSoft.VirtualGeometry;
using UnityEngine;
using UnityEngine.Rendering;

namespace LoogaSoft.SunRays
{
    /// <summary>
    /// The ray data of the sun shadows: a large structure with all still things around the camera, and a small one with the moving
    /// things. The large one is built only after a change. New meshes load in the background, and the old structure stays in use
    /// until all of them are there.
    /// </summary>
    internal sealed class SunRayScene : IDisposable
    {
        // The camera moves this far before the next search.
        private const float SearchDistance = 8f;
        // After a longer jump, the shadow pages draw the shadows until the new place is there.
        private const float LongestUse = 150f;
        private const double SecondsBetweenSearches = 0.5;
        // At a new place, or when the camera is far away from the place of the ray data.
        private const double SecondsBetweenFastSearches = 0.15;
        // A camera that walks stays nearer to the place of the ray data.
        private const float FastDistance = 40f;
        // A search with a very slow mesh then goes on without it.
        private const double LongestWait = 3.0;
        // Plants that never stop to come or move keep the rays off for this long at the start.
        private const double LongestStart = 6.0;
        // The same after a jump of the camera. The plants of the new place come in this time.
        private const double LongestArrival = 2.0;
        // The plants still come while a search finds this many times the plants of the last one.
        private const float Growth = 1.02f;
        // The rays start this many frames after the first build of the world at a new place.
        private const int FramesBeforeUse = 4;

        private enum Step
        {
            Idle,
            Counting,
            Meshes
        }

        private static readonly ProfilingSampler BuildSampler = new("Looga Sun Rays Build");
        private static readonly ProfilingSampler MovingSampler = new("Looga Sun Rays Build Moving");

        private readonly Material _material = CoreUtils.CreateEngineMaterial("Hidden/InternalErrorShader");
        private readonly SunRayMeshQueue _queue;
        private readonly SunRayPlants _plants;
        private readonly SunRayGround _ground;
        private readonly SunRayRenderers _renderers;
        private Step _step;
        private Vector3 _searchPlace;
        private Vector3 _worldPlace;
        private double _searchTime = double.NegativeInfinity;
        // The first frame at a place without ray data.
        private double _startTime = double.NegativeInfinity;
        private bool _wasCovered = true;
        private int _plantVersion = -1;
        private bool _hasWorld;
        private bool _worldChanged;
        // The shadow pages still draw the shadows for this many frames.
        private int _framesToWait;
        // The camera came to a place without ray data, and the plants or the meshes of this place still come.
        private bool _isNewPlace;
        // The plants of the last two searches at a new place.
        private int _plantCount;
        private int _lastPlantCount;

        public SunRayScene()
        {
            _queue = new SunRayMeshQueue(_material);
            _plants = new SunRayPlants(_queue);
            _ground = new SunRayGround(_queue);
            _renderers = new SunRayRenderers(_queue);
        }

        public RayTracingAccelerationStructure World { get; } = NewStructure();
        public RayTracingAccelerationStructure Moving { get; } = NewStructure();
        public bool IsSupported => _plants.IsSupported;
        public bool HasMoving => _renderers.MovingCount > 0;
        public int BuildCount { get; private set; }

        public static RayTracingAccelerationStructure NewStructure()
        {
            return new RayTracingAccelerationStructure(new RayTracingAccelerationStructure.Settings
            {
                managementMode = RayTracingAccelerationStructure.ManagementMode.Manual,
                rayTracingModeMask = RayTracingAccelerationStructure.RayTracingModeMask.Everything,
                layerMask = -1,
                buildFlagsStaticGeometries = RayTracingAccelerationStructureBuildFlags.PreferFastTrace,
                // Compaction moves the ray data of a mesh, and all structures share it. The others keep the old addresses, and the
                // GPU stops.
                enableCompaction = false
            });
        }

        /// <summary>Moves the loading forward. True when the ray data covers the place of the camera.</summary>
        public bool Update(Vector3 eye)
        {
            bool isCovered = _hasWorld && Vector3.Distance(eye, _worldPlace) < LongestUse;
            if (_wasCovered && !isCovered)
            {
                _startTime = Time.realtimeSinceStartupAsDouble;
                _isNewPlace = true;
                _plantCount = -1;
            }
            _wasCovered = isCovered;
            bool isFast = _isNewPlace || Vector3.Distance(eye, _worldPlace) > FastDistance;
            _queue.Update(!isCovered);
            _renderers.Update(eye, World, Moving, out bool renderersChanged);
            _worldChanged |= renderersChanged;
            switch (_step)
            {
                case Step.Idle when NeedsSearch(eye, isFast):
                    StartSearch(eye);
                    break;
                case Step.Counting:
                    _ground.UpdateMeshes(!isCovered);
                    if (!_plants.IsCounting) TakeSearch();
                    break;
                case Step.Meshes:
                    UpdateMeshes(eye, isCovered, isFast);
                    break;
            }
            return IsReady(eye);
        }

        /// <summary>Records the builds. The rays of the frame come after them.</summary>
        public void Record(CommandBuffer commands)
        {
            _queue.Record(commands);
            RecordStructures(commands);
        }

        // All first builds together make one long frame. So the ray data of the new meshes builds in each frame of the loading,
        // and the world builds some frames before the rays start.
        private bool IsReady(Vector3 eye)
        {
            bool isCovered = _hasWorld && Vector3.Distance(eye, _worldPlace) < LongestUse;
            if (isCovered && _framesToWait == 0) return true;

            _framesToWait = isCovered ? _framesToWait - 1 : FramesBeforeUse;
            CommandBuffer commands = CommandBufferPool.Get("Looga Sun Rays Load");
            _queue.Record(commands);
            if (isCovered) RecordStructures(commands);
            Graphics.ExecuteCommandBuffer(commands);
            CommandBufferPool.Release(commands);
            return false;
        }

        private void RecordStructures(CommandBuffer commands)
        {
            _plants.Record(commands);
            if (_worldChanged)
            {
                _worldChanged = false;
                BuildCount++;
                _plants.FillWorld(World);
                using (new ProfilingScope(commands, BuildSampler))
                {
                    commands.BuildRayTracingAccelerationStructure(World);
                }
            }
            if (!HasMoving) return;

            using (new ProfilingScope(commands, MovingSampler))
            {
                commands.BuildRayTracingAccelerationStructure(Moving);
            }
        }

        public string Describe()
        {
            const float Megabyte = 1048576f;
            return $"step {_step}, waiting meshes {_queue.PendingCount}, " +
                $"plants {_plants.InstanceCount}, {_plants.MeshCount} meshes, " +
                $"{_plants.TriangleCount / 1e6f:F2} M triangles, ground {_ground.TriangleCount / 1e6f:F2} M, " +
                $"renderers {_renderers.StillCount}, moving {_renderers.MovingCount}, builds {BuildCount}, instances {World.GetInstanceCount()}, " +
                $"world {World.GetSize() / Megabyte:F0} MB, kept {_queue.StructureBytes / Megabyte:F0} MB, meshes {_queue.MeshBytes / Megabyte:F0} MB";
        }

        public void Dispose()
        {
            World.Release();
            Moving.Release();
            _plants.Dispose();
            _ground.Dispose();
            _queue.Dispose();
            CoreUtils.Destroy(_material);
        }

        private bool NeedsSearch(Vector3 eye, bool isFast)
        {
            double seconds = isFast ? SecondsBetweenFastSearches : SecondsBetweenSearches;
            if (Time.realtimeSinceStartupAsDouble - _searchTime < seconds) return false;

            return !_hasWorld || Vector3.Distance(eye, _searchPlace) > SearchDistance || _ground.HasChanged ||
                VgScene.Default.GeometryVersion != _plantVersion;
        }

        private void StartSearch(Vector3 eye)
        {
            _step = Step.Counting;
            _searchPlace = eye;
            _searchTime = Time.realtimeSinceStartupAsDouble;
            _plantVersion = VgScene.Default.GeometryVersion;
            _plants.Find(eye, SearchDistance);
            _ground.Find(eye);
        }

        private void TakeSearch()
        {
            if (!_plants.RequestMeshes())
            {
                _plants.Find(_searchPlace, SearchDistance);
                return;
            }
            _step = Step.Meshes;
            _lastPlantCount = _plantCount;
            _plantCount = _plants.InstanceCount;
        }

        // False while the plants of a new place still come. The shadow pages draw their shadows until then. After that, each search
        // brings the plants that came late.
        private bool HasPlants()
        {
            if (_hasWorld && Vector3.Distance(_worldPlace, _searchPlace) < LongestUse) return true;
            if (!_isNewPlace || VgScene.Default.GeometryVersion == _plantVersion) return true;

            double seconds = Time.realtimeSinceStartupAsDouble - _startTime;
            if (!_hasWorld) return seconds > LongestStart;

            return seconds > LongestArrival || _lastPlantCount >= 0 && _plantCount <= _lastPlantCount * Growth;
        }

        private void UpdateMeshes(Vector3 eye, bool isCovered, bool isFast)
        {
            bool isGroundPending = _ground.UpdateMeshes(!isCovered);
            bool isPending = _plants.IsPending || isGroundPending;
            // The camera is far away already.
            if (Vector3.Distance(eye, _searchPlace) > LongestUse || !HasPlants())
            {
                if (NeedsSearch(eye, isFast)) StartSearch(eye);
                return;
            }
            bool canSkip = _hasWorld && Vector3.Distance(_worldPlace, _searchPlace) < LongestUse &&
                Time.realtimeSinceStartupAsDouble - _searchTime > LongestWait;
            if (isPending && !canSkip) return;

            Commit();
            _step = Step.Idle;
            _isNewPlace &= VgScene.Default.GeometryVersion != _plantVersion &&
                Time.realtimeSinceStartupAsDouble - _startTime < LongestArrival;
            // A mesh that the search left out needs another one.
            if (isPending) _plantVersion = -1;
        }

        private void Commit()
        {
            _plants.Commit(World);
            _ground.Commit(World);
            _worldPlace = _searchPlace;
            _hasWorld = true;
            _worldChanged = true;
        }
    }
}
