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
        // A search with a very slow mesh then goes on without it.
        private const double LongestWait = 3.0;
        // Plants that never stop to come or move keep the rays off for this long at a new place.
        private const double LongestStart = 6.0;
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
            if (_wasCovered && !isCovered) _startTime = Time.realtimeSinceStartupAsDouble;
            _wasCovered = isCovered;
            _queue.Update(!isCovered);
            _renderers.Update(eye, World, Moving, out bool renderersChanged);
            _worldChanged |= renderersChanged;
            switch (_step)
            {
                case Step.Idle when NeedsSearch(eye):
                    StartSearch(eye);
                    break;
                case Step.Counting when !_plants.IsCounting:
                    if (_plants.RequestMeshes()) _step = Step.Meshes;
                    else _plants.Find(_searchPlace, SearchDistance);
                    break;
                case Step.Meshes:
                    UpdateMeshes(eye, !isCovered);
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
                $"plants {_plants.InstanceCount} in {_plants.LevelCount} levels and {_plants.LargeCount} large ones, " +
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

        private bool NeedsSearch(Vector3 eye)
        {
            if (Time.realtimeSinceStartupAsDouble - _searchTime < SecondsBetweenSearches) return false;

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

        private bool IsStillLoading()
        {
            return VgScene.Default.GeometryVersion != _plantVersion && Time.realtimeSinceStartupAsDouble - _startTime < LongestStart;
        }

        private void UpdateMeshes(Vector3 eye, bool isFirst)
        {
            // The camera is far away already, or the plants of a new place are still on their way: the shadow pages draw the shadows
            // until all of them are there.
            if (Vector3.Distance(eye, _searchPlace) > LongestUse || isFirst && IsStillLoading())
            {
                double now = Time.realtimeSinceStartupAsDouble;
                if (now - _searchTime >= SecondsBetweenSearches) StartSearch(eye);
                return;
            }

            bool isPending = _plants.IsPending(out bool needsFind) | _ground.UpdateMeshes(isFirst);
            bool canSkip = _hasWorld && Vector3.Distance(_worldPlace, _searchPlace) < LongestUse &&
                Time.realtimeSinceStartupAsDouble - _searchTime > LongestWait;
            if (isPending && !canSkip) return;

            if (needsFind)
            {
                _step = Step.Counting;
                _plants.Find(_searchPlace, SearchDistance);
                return;
            }
            _plants.Commit(World);
            _ground.Commit(World);
            _worldPlace = _searchPlace;
            _hasWorld = true;
            _worldChanged = true;
            _step = Step.Idle;
            // A mesh that the search left out needs another one.
            if (isPending) _plantVersion = -1;
        }
    }
}
