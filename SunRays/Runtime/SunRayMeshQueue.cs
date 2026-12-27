using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using Unity.Collections;
using Unity.Collections.LowLevel.Unsafe;
using Unity.Mathematics;
using UnityEngine;
using UnityEngine.Rendering;

namespace LoogaSoft.SunRays
{
    /// <summary>A mesh of the ray data. A background thread makes its triangles.</summary>
    internal sealed class SunRayMesh
    {
        public enum Progress
        {
            /// <summary>A background thread makes the triangles, or will do it.</summary>
            Waiting,
            /// <summary>The triangles wait for the main thread.</summary>
            Finished,
            Ready,
            /// <summary>There are no triangles.</summary>
            Empty,
            /// <summary>There are more triangles than <see cref="MaximumTriangles"/>. The mesh has none of them.</summary>
            TooLarge
        }

        public Func<SunRayTriangles> Work;
        public int MaximumTriangles = int.MaxValue;
        public Progress State;
        public Mesh Mesh;
        public int Triangles;
        /// <summary>The last search that used the mesh.</summary>
        public int LastUse;
        public int KeepHandle;
        /// <summary>Nothing uses the mesh. A background thread can still have it.</summary>
        public volatile bool Released;
        /// <summary>The result of the background thread.</summary>
        public SunRayTriangles Result;
        public Exception Error;

        public bool IsPending => State is Progress.Waiting or Progress.Finished;
        public bool IsReady => State == Progress.Ready;
    }

    /// <summary>
    /// Makes the meshes of the ray data a few at a time: the triangles on background threads, the Unity meshes on the main thread
    /// and their ray data on the GPU. The time of a frame so does not depend on the number of new meshes.
    /// </summary>
    internal sealed class SunRayMeshQueue : IDisposable
    {
        // About 2.3 ms of GPU time for a million new triangles on an RTX 5080.
        private const int TrianglesPerFrame = 400000;
        private const int MeshesPerFrame = 32;
        // For the first ray data, or after a jump of the camera.
        private const int FirstMeshesPerFrame = 128;
        private const int ShortIndexLimit = 65535;

        private static readonly ProfilingSampler BuildSampler = new("Looga Sun Rays New Meshes");

        private readonly ConcurrentQueue<SunRayMesh> _waiting = new();
        private readonly ConcurrentQueue<SunRayMesh> _cut = new();
        private readonly Queue<SunRayMesh> _finished = new();
        // Each one works until nothing waits.
        private readonly Task[] _workers = new Task[Mathf.Clamp(SystemInfo.processorCount / 4, 1, 6)];
        private readonly Action _work;
        // Holds each mesh once. Unity shares the ray data of a mesh between the structures, so this one builds it before the
        // world needs it.
        private readonly RayTracingAccelerationStructure _keeper = SunRayScene.NewStructure();
        private readonly Material _material;
        private bool _keeperDirty;
        private volatile bool _stops;

        public SunRayMeshQueue(Material material)
        {
            _material = material;
            _work = Work;
            SunRayCut.Prepare();
        }

        /// <summary>The meshes that are not ready.</summary>
        public int PendingCount { get; private set; }
        public long MeshBytes { get; private set; }
        public ulong StructureBytes => _keeper.GetSize();

        /// <summary>Starts to make a mesh, or makes it again.</summary>
        public void Add(SunRayMesh mesh)
        {
            mesh.State = SunRayMesh.Progress.Waiting;
            PendingCount++;
            _waiting.Enqueue(mesh);
        }

        /// <summary>Frees a mesh. No structure except the one of this class may use it.</summary>
        public void Release(SunRayMesh mesh)
        {
            if (mesh.Released) return;

            mesh.Released = true;
            if (!mesh.Mesh) return;

            _keeper.RemoveInstance(mesh.KeepHandle);
            _keeperDirty = true;
            MeshBytes -= SizeOf(mesh.Mesh);
            UnityEngine.Object.DestroyImmediate(mesh.Mesh);
            mesh.Mesh = null;
        }

        /// <summary>Moves the work forward. Call it once for each frame. isFirst: there is no ray data yet.</summary>
        public void Update(bool isFirst)
        {
            while (_cut.TryDequeue(out SunRayMesh cut)) TakeResult(cut);
            int triangles = 0;
            int meshes = Mathf.Min(isFirst ? FirstMeshesPerFrame : MeshesPerFrame, _finished.Count);
            for (int count = 0; count < meshes && triangles < TrianglesPerFrame; count++)
            {
                SunRayMesh mesh = _finished.Dequeue();
                Upload(mesh);
                triangles += mesh.Triangles;
            }
            if (_waiting.IsEmpty) return;

            // Several workers make long frames, also with a low priority. One is enough while the old ray data is in use.
            int workers = isFirst ? _workers.Length : 1;
            for (int index = 0; index < workers; index++)
            {
                if (_workers[index] == null || _workers[index].IsCompleted) _workers[index] = Task.Run(_work);
            }
        }

        /// <summary>Records the build of the ray data of the new meshes.</summary>
        public void Record(CommandBuffer commands)
        {
            if (!_keeperDirty) return;

            _keeperDirty = false;
            if (_keeper.GetInstanceCount() == 0) return;

            using (new ProfilingScope(commands, BuildSampler))
            {
                commands.BuildRayTracingAccelerationStructure(_keeper);
            }
        }

        public RayTracingMeshInstanceConfig Configure(Mesh mesh, int submesh)
        {
            return new RayTracingMeshInstanceConfig(mesh, (uint)submesh, _material)
            {
                mask = 0xFF,
                // A leaf shades from both sides.
                enableTriangleCulling = false,
                subMeshFlags = RayTracingSubMeshFlags.Enabled | RayTracingSubMeshFlags.ClosestHitOnly
            };
        }

        public void Dispose()
        {
            // The workers read the mesh data and own native memory.
            _stops = true;
            foreach (Task worker in _workers) worker?.Wait();
            while (_cut.TryDequeue(out SunRayMesh mesh)) mesh.Result.Dispose();
            while (_finished.Count > 0) _finished.Dequeue().Result.Dispose();
            _keeper.Release();
        }

        // Runs on a background thread.
        private void Work()
        {
            while (!_stops && _waiting.TryDequeue(out SunRayMesh mesh))
            {
                try
                {
                    if (!mesh.Released) mesh.Result = mesh.Work();
                }
                catch (Exception exception)
                {
                    mesh.Error = exception;
                }
                _cut.Enqueue(mesh);
            }
        }

        private void TakeResult(SunRayMesh mesh)
        {
            if (mesh.Error != null)
            {
                Debug.LogException(mesh.Error);
                mesh.Error = null;
            }
            SunRayTriangles triangles = mesh.Result;
            mesh.Triangles = triangles.TriangleCount;
            bool isTooLarge = mesh.Triangles > mesh.MaximumTriangles;
            if (mesh.Released || mesh.Triangles == 0 || isTooLarge)
            {
                triangles.Dispose();
                mesh.Result = default;
                PendingCount--;
                mesh.State = isTooLarge ? SunRayMesh.Progress.TooLarge : SunRayMesh.Progress.Empty;
                return;
            }
            mesh.State = SunRayMesh.Progress.Finished;
            _finished.Enqueue(mesh);
        }

        private unsafe void Upload(SunRayMesh mesh)
        {
            SunRayTriangles triangles = mesh.Result;
            mesh.Result = default;
            PendingCount--;
            mesh.Work = null;
            mesh.State = SunRayMesh.Progress.Ready;
            if (mesh.Released)
            {
                triangles.Dispose();
                return;
            }

            const MeshUpdateFlags Flags = MeshUpdateFlags.DontRecalculateBounds | MeshUpdateFlags.DontValidateIndices |
                MeshUpdateFlags.DontNotifyMeshUsers | MeshUpdateFlags.DontResetBoneBounds;
            int vertices = triangles.Positions.Length;
            int corners = triangles.Corners.Length;
            var bounds = new Bounds();
            bounds.SetMinMax(triangles.Minimum, triangles.Maximum);
            mesh.Mesh = new Mesh { name = "Looga Sun Rays", hideFlags = HideFlags.HideAndDontSave };
            mesh.Mesh.SetVertexBufferParams(vertices, new VertexAttributeDescriptor(VertexAttribute.Position));
            mesh.Mesh.SetVertexBufferData(Read(triangles.Positions.Ptr, vertices), 0, 0, vertices, 0, Flags);
            if (vertices <= ShortIndexLimit)
            {
                ushort* shorts = (ushort*)triangles.Corners.Ptr;
                for (int index = 0; index < corners; index++) shorts[index] = (ushort)triangles.Corners[index];
                mesh.Mesh.SetIndexBufferParams(corners, IndexFormat.UInt16);
                mesh.Mesh.SetIndexBufferData(Read(shorts, corners), 0, 0, corners, Flags);
            }
            else
            {
                mesh.Mesh.SetIndexBufferParams(corners, IndexFormat.UInt32);
                mesh.Mesh.SetIndexBufferData(Read(triangles.Corners.Ptr, corners), 0, 0, corners, Flags);
            }
            mesh.Mesh.subMeshCount = 1;
            mesh.Mesh.SetSubMesh(0, new SubMeshDescriptor(0, corners) { bounds = bounds, vertexCount = vertices }, Flags);
            mesh.Mesh.bounds = bounds;
            mesh.Mesh.UploadMeshData(true);
            triangles.Dispose();
            MeshBytes += SizeOf(mesh.Mesh);

            mesh.KeepHandle = _keeper.AddInstance(Configure(mesh.Mesh, 0), Matrix4x4.identity);
            _keeperDirty = true;
        }

        private static long SizeOf(Mesh mesh)
        {
            return (long)mesh.vertexCount * sizeof(float) * 3 + mesh.GetIndexCount(0) * (mesh.indexFormat == IndexFormat.UInt16 ? 2 : 4);
        }

        private static unsafe NativeArray<T> Read<T>(T* data, int count) where T : unmanaged
        {
            NativeArray<T> array = NativeArrayUnsafeUtility.ConvertExistingDataToNativeArray<T>(data, count, Allocator.None);
#if ENABLE_UNITY_COLLECTIONS_CHECKS
            NativeArrayUnsafeUtility.SetAtomicSafetyHandle(ref array, AtomicSafetyHandle.GetTempUnsafePtrSliceHandle());
#endif
            return array;
        }
    }
}
