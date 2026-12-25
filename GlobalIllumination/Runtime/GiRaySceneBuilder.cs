using System;
using System.Collections.Generic;
using System.Diagnostics;
using Unity.Jobs.LowLevel.Unsafe;
using UnityEngine;

namespace LoogaSoft.GlobalIllumination
{
    /// <summary>
    /// Keeps the ray scene equal to the world around the camera. The sources say which objects are near, one source in each
    /// frame. Jobs make the missing simplified meshes, the nearest first. The main thread starts the jobs and takes their
    /// results.
    /// </summary>
    internal sealed class GiRaySceneBuilder : IDisposable
    {
        internal enum BuildResult
        {
            /// <summary>The jobs of the mesh run.</summary>
            Started,
            /// <summary>The data is not available now: try again in a later frame.</summary>
            Waiting,
            Failed
        }

        /// <summary>Starts the jobs of the simplified mesh of a wanted object. It gives data only with Started.</summary>
        internal delegate BuildResult BuildProxy(out GiProxyData data);

        /// <summary>A kind of world object in the ray scene.</summary>
        internal interface ISource
        {
            /// <summary>Calls <see cref="Want"/> for each object near <see cref="Center"/>.</summary>
            void Gather(GiRaySceneBuilder builder);

            /// <summary>True when the objects changed since the last gather.</summary>
            bool HasChanged();
        }

        private sealed class Wanted
        {
            public BuildProxy Build;
            public List<Matrix4x4> Transforms;
            public float Distance;
        }

        private struct Running
        {
            public Hash128 Key;
            public GiProxyData Data;
        }

        private const float GatherDistance = 16f;
        private const float GatherSeconds = 2f;
        // Proxies without a user stay for this many gathers: the camera often comes back.
        private const int KeptGathers = 8;
        // More jobs than workers keep them busy until the next frame.
        private const int RunningPerWorker = 2;

        private readonly GiRayScene _scene;
        private readonly ISource[] _sources;
        private readonly Dictionary<Hash128, GiProxy> _proxies = new();
        private readonly HashSet<Hash128> _failed = new();
        // The objects of the last complete gather, and those of the gather that runs.
        private Dictionary<Hash128, Wanted> _wanted = new();
        private Dictionary<Hash128, Wanted> _nextWanted = new();
        private readonly List<Hash128> _queue = new();
        private readonly List<Running> _running = new();
        private readonly List<Hash128> _keys = new();
        private readonly Stopwatch _watch = new();
        private int _gather;
        // The next source of the gather that runs. The number of sources = no gather runs.
        private int _nextSource;
        private float _lastGather = float.NegativeInfinity;
        private bool _refresh = true;

        public GiRaySceneBuilder(GiRayScene scene, float objectRange)
        {
            _scene = scene;
            ObjectRange = objectRange;
            Materials = new GiMaterials();
            _sources = new ISource[] { new GiTerrainSource(), new GiPlantSource(), new GiMeshSource() };
            _nextSource = _sources.Length;
        }

        public GiMaterials Materials { get; }
        /// <summary>The distance of the farthest plants and objects, in meters. The terrain has its own range.</summary>
        public float ObjectRange { get; }
        public Vector3 Center { get; private set; }
        public int CullingMask { get; private set; } = -1;
        /// <summary>The wanted objects that still need their simplified mesh.</summary>
        public int QueueCount => _queue.Count + _running.Count;
        public int ProxyCount => _proxies.Count;
        public int FailedCount => _failed.Count;
        /// <summary>The time of the last gather, in milliseconds.</summary>
        public double GatherMilliseconds { get; private set; }
        /// <summary>The largest main thread time of the builds in one frame since the start, in milliseconds.</summary>
        public double LargestBuildMilliseconds { get; private set; }
        /// <summary>The main thread time of all builds since the start, in milliseconds.</summary>
        public double TotalBuildMilliseconds { get; private set; }

        /// <summary>Reads the world again at the next update.</summary>
        public void Refresh()
        {
            _refresh = true;
            _failed.Clear();
        }

        /// <summary>Follows the camera and builds for at most the given main thread time. One build always goes on.</summary>
        public void Update(Vector3 center, int cullingMask, double milliseconds)
        {
            CullingMask = cullingMask;
            _watch.Restart();
            if (!IsGathering && NeedsGather(center, out Vector3 gatherCenter))
            {
                _refresh = false;
                _lastGather = Time.realtimeSinceStartup;
                Center = gatherCenter;
                GatherMilliseconds = 0.0;
                _nextWanted.Clear();
                _nextSource = 0;
            }
            if (IsGathering)
            {
                _sources[_nextSource++].Gather(this);
                if (!IsGathering)
                {
                    FinishGather();
                }
                GatherMilliseconds += _watch.Elapsed.TotalMilliseconds;
            }
            Build(milliseconds - _watch.Elapsed.TotalMilliseconds);
        }

        /// <summary>Puts an object in the ray scene. Objects with the same key share one simplified mesh.</summary>
        /// <param name="distance">The distance of the nearest instance: the nearest objects build first.</param>
        public void Want(Hash128 key, float distance, List<Matrix4x4> transforms, BuildProxy build)
        {
            if (transforms.Count == 0 || _failed.Contains(key)) return;

            _nextWanted[key] = new Wanted { Build = build, Transforms = transforms, Distance = distance };
        }

        /// <summary>Removes a simplified mesh whose source changed. The next gather makes it again.</summary>
        public void Forget(Hash128 key)
        {
            _failed.Remove(key);
            Cancel(key);
            if (!_proxies.TryGetValue(key, out GiProxy proxy)) return;

            _scene.RemoveBatch(key);
            _scene.RemoveProxy(proxy);
            _proxies.Remove(key);
            _refresh = true;
        }

        public void Dispose()
        {
            foreach (Running running in _running)
            {
                running.Data.Dispose();
            }
            _running.Clear();
            foreach (ISource source in _sources)
            {
                (source as IDisposable)?.Dispose();
            }
            foreach (GiProxy proxy in _proxies.Values)
            {
                UnityEngine.Object.DestroyImmediate(proxy.Mesh);
            }
            _proxies.Clear();
        }

        private bool IsGathering => _nextSource < _sources.Length;

        private bool NeedsGather(Vector3 center, out Vector3 gatherCenter)
        {
            bool moved = _refresh || (center - Center).sqrMagnitude > GatherDistance * GatherDistance;
            gatherCenter = moved ? center : Center;
            return moved || Time.realtimeSinceStartup - _lastGather > GatherSeconds && HasChanged();
        }

        private bool HasChanged()
        {
            bool changed = false;
            foreach (ISource source in _sources)
            {
                changed |= source.HasChanged();
            }
            return changed;
        }

        // Puts the result of the gather in the ray scene.
        private void FinishGather()
        {
            _gather++;
            (_wanted, _nextWanted) = (_nextWanted, _wanted);
            _nextWanted.Clear();
            _queue.Clear();
            foreach (KeyValuePair<Hash128, Wanted> item in _wanted)
            {
                if (_proxies.TryGetValue(item.Key, out GiProxy proxy))
                {
                    proxy.Used = _gather;
                    _scene.SetBatch(item.Key, proxy, item.Value.Transforms);
                }
                else if (!IsRunning(item.Key))
                {
                    _queue.Add(item.Key);
                }
            }
            _queue.Sort((a, b) => _wanted[b].Distance.CompareTo(_wanted[a].Distance));

            _scene.GetKeys(_keys);
            foreach (Hash128 key in _keys)
            {
                if (!_wanted.ContainsKey(key))
                {
                    _scene.RemoveBatch(key);
                }
            }
            _keys.Clear();
            foreach (KeyValuePair<Hash128, GiProxy> item in _proxies)
            {
                if (_gather - item.Value.Used > KeptGathers)
                {
                    _keys.Add(item.Key);
                }
            }
            foreach (Hash128 key in _keys)
            {
                _scene.RemoveProxy(_proxies[key]);
                _proxies.Remove(key);
            }
        }

        private void Build(double milliseconds)
        {
            if (QueueCount == 0) return;

            _watch.Restart();
            TakeResults(milliseconds);
            StartBuilds(milliseconds);
            double time = _watch.Elapsed.TotalMilliseconds;
            TotalBuildMilliseconds += time;
            LargestBuildMilliseconds = Math.Max(LargestBuildMilliseconds, time);
        }

        private void TakeResults(double milliseconds)
        {
            int kept = 0;
            for (int index = 0; index < _running.Count; index++)
            {
                Running running = _running[index];
                bool late = index > 0 && _watch.Elapsed.TotalMilliseconds > milliseconds;
                if (late || !running.Data.IsReady)
                {
                    _running[kept++] = running;
                    continue;
                }

                running.Data.Complete();
                GiProxy proxy = _scene.AddProxy(running.Data);
                running.Data.Dispose();
                if (proxy == null)
                {
                    _failed.Add(running.Key);
                    continue;
                }
                proxy.Used = _gather;
                _proxies.Add(running.Key, proxy);
                // The camera can leave the object while the jobs run. The proxy then stays for a few gathers.
                if (_wanted.TryGetValue(running.Key, out Wanted wanted))
                {
                    _scene.SetBatch(running.Key, proxy, wanted.Transforms);
                }
            }
            _running.RemoveRange(kept, _running.Count - kept);
        }

        // The queue has the nearest object at its end.
        private void StartBuilds(double milliseconds)
        {
            int limit = Math.Max(1, JobsUtility.JobWorkerCount) * RunningPerWorker;
            for (int index = _queue.Count - 1; index >= 0 && _running.Count < limit; index--)
            {
                if (_running.Count > 0 && _watch.Elapsed.TotalMilliseconds > milliseconds) return;

                Hash128 key = _queue[index];
                BuildResult result = _wanted[key].Build(out GiProxyData data);
                if (result == BuildResult.Waiting) continue;

                _queue.RemoveAt(index);
                if (result == BuildResult.Failed)
                {
                    _failed.Add(key);
                    continue;
                }
                _running.Add(new Running { Key = key, Data = data });
            }
        }

        private bool IsRunning(Hash128 key)
        {
            foreach (Running running in _running)
            {
                if (running.Key == key) return true;
            }
            return false;
        }

        // Drops a build whose source changed after its start.
        private void Cancel(Hash128 key)
        {
            for (int index = _running.Count - 1; index >= 0; index--)
            {
                if (_running[index].Key != key) continue;

                _running[index].Data.Dispose();
                _running.RemoveAt(index);
            }
        }
    }
}
