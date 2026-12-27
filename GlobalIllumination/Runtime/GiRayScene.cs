using System;
using System.Collections.Generic;
using System.Runtime.InteropServices;
using LoogaSoft.VirtualGeometry;
using Unity.Collections;
using Unity.Mathematics;
using UnityEngine;
using UnityEngine.Rendering;
using UnityEngine.Rendering.UnifiedRayTracing;

namespace LoogaSoft.GlobalIllumination
{
    /// <summary>
    /// The world as the rays see it: instances of simplified meshes (<see cref="GiProxy"/>), one normal, one color
    /// and one emission for each triangle, and the acceleration structure of the ray mode.
    /// </summary>
    internal sealed class GiRayScene : IDisposable
    {
        private static readonly int InstancesId = Shader.PropertyToID("_GiInstances");
        private static readonly int TrianglesId = Shader.PropertyToID("_GiTriangles");
        private static readonly int HardwareStructureId = Shader.PropertyToID("_GiAccelaccelStruct");
        private const string StructureName = "_GiAccel";
        private const int MinimumTriangles = 1 << 16;
        private const int MinimumInstances = 1 << 12;

        // Keep in sync with GiInstance (LoogaGiRayScene.hlsl).
        [StructLayout(LayoutKind.Sequential)]
        private struct InstanceData
        {
            public float3 NormalRow0;
            public uint TriangleStart;
            public float3 NormalRow1;
            public uint Flags;
            public float3 NormalRow2;
            public float Padding;
        }

        // The instances of one proxy. They have consecutive instance numbers from First.
        private sealed class Batch
        {
            public GiProxy Proxy;
            public int First;
            public int Count;
            public ulong Hash;
            // One handle for all instances (hardware) or one for each instance (software).
            public int[] Handles;
        }

        private readonly Dictionary<Hash128, Batch> _batches = new();
        private readonly VgRangeAllocator _triangleRanges = new(MinimumTriangles);
        private readonly VgRangeAllocator _instanceRanges = new(MinimumInstances);
        private readonly RayTracingAccelerationStructure _hardware;
        private readonly RayTracingContext _context;
        private readonly IRayTracingAccelStruct _software;
        private uint3[] _triangles = new uint3[MinimumTriangles];
        private InstanceData[] _instances = new InstanceData[MinimumInstances];
        private GraphicsBuffer _triangleBuffer;
        private GraphicsBuffer _instanceBuffer;
        // Two buffers: a build and a trace are in the same command buffer. A shared buffer that grows for the trace is
        // released before the graphics card runs the build, and the build then makes a damaged structure.
        private GraphicsBuffer _buildScratch;
        private GraphicsBuffer _traceScratch;
        private bool _dirty;

        public GiRayScene(bool hardware)
        {
            if (hardware)
            {
                _hardware = new RayTracingAccelerationStructure(new RayTracingAccelerationStructure.Settings
                {
                    managementMode = RayTracingAccelerationStructure.ManagementMode.Manual,
                    rayTracingModeMask = RayTracingAccelerationStructure.RayTracingModeMask.Everything,
                    layerMask = -1,
                    buildFlagsStaticGeometries = RayTracingAccelerationStructureBuildFlags.PreferFastTrace,
                    // Compaction moves the mesh data that all structures share. The others (Looga Sun Rays) keep the old
                    // addresses, and the GPU stops.
                    enableCompaction = false
                });
            }
            else
            {
                var resources = new RayTracingResources();
#if UNITY_EDITOR
                resources.Load();
#else
                resources.LoadFromRenderPipelineResources();
#endif
                _context = new RayTracingContext(RayTracingBackend.Compute, resources);
                _software = _context.CreateAccelerationStructure(new AccelerationStructureOptions());
            }
            CreateTriangleBuffer();
            CreateInstanceBuffer();
        }

        public bool IsHardware => _hardware != null;
        public RayTracingContext Context => _context;
        public int BatchCount => _batches.Count;
        public int InstanceCount { get; private set; }
        /// <summary>The triangles of the live instances, each instance counted.</summary>
        public long InstancedTriangles { get; private set; }
        public int StoredTriangles => _triangleRanges.Used;
        public bool HasInstances => InstanceCount > 0;

        /// <summary>The graphics memory of the buffers, and of the hardware structure, in bytes.</summary>
        public long MemoryBytes
        {
            get
            {
                long bytes = (long)_triangleBuffer.count * _triangleBuffer.stride +
                    (long)_instanceBuffer.count * _instanceBuffer.stride;
                bytes += _buildScratch != null ? (long)_buildScratch.count * _buildScratch.stride : 0L;
                bytes += _traceScratch != null ? (long)_traceScratch.count * _traceScratch.stride : 0L;
                return bytes + (_hardware != null ? (long)_hardware.GetSize() : 0L);
            }
        }

        /// <summary>Adds a proxy from completed data. Null without triangles.</summary>
        public GiProxy AddProxy(GiProxyData data)
        {
            GiProxy proxy = GiProxy.Create(data);
            if (proxy == null) return null;

            int count = proxy.TriangleCount;
            int start;
            while (!_triangleRanges.TryAllocate(count, out start))
            {
                int capacity = Math.Max(_triangles.Length * 2, _triangles.Length + count);
                Array.Resize(ref _triangles, capacity);
                _triangleRanges.Grow(capacity);
                CreateTriangleBuffer();
                _triangleBuffer.SetData(_triangles);
            }
            proxy.TriangleStart = start;
            NativeArray<uint3> triangles = data.Triangles.AsArray();
            NativeArray<uint3>.Copy(triangles, 0, _triangles, start, count);
            _triangleBuffer.SetData(triangles, 0, start, count);
            return proxy;
        }

        /// <summary>Removes a proxy that no batch uses.</summary>
        public void RemoveProxy(GiProxy proxy)
        {
            _triangleRanges.Free(proxy.TriangleStart, proxy.TriangleCount);
            UnityEngine.Object.DestroyImmediate(proxy.Mesh);
            proxy.Mesh = null;
        }

        /// <summary>Sets the instances of a batch. Equal instances cause no work.</summary>
        public void SetBatch(Hash128 key, GiProxy proxy, List<Matrix4x4> transforms)
        {
            ulong hash = HashOf(transforms);
            _batches.TryGetValue(key, out Batch old);
            if (old != null && old.Proxy == proxy && old.Count == transforms.Count && old.Hash == hash) return;

            Batch batch = transforms.Count > 0 ? Add(proxy, transforms, hash) : null;
            // The old instances go after the new ones come, so the structure keeps the mesh that both use.
            if (old != null)
            {
                Remove(old);
                _batches.Remove(key);
            }
            if (batch != null)
            {
                _batches.Add(key, batch);
            }
            _dirty = true;
        }

        public void RemoveBatch(Hash128 key)
        {
            if (!_batches.TryGetValue(key, out Batch batch)) return;

            Remove(batch);
            _batches.Remove(key);
            _dirty = true;
        }

        /// <summary>Copies the keys of all batches.</summary>
        public void GetKeys(List<Hash128> keys)
        {
            keys.Clear();
            keys.AddRange(_batches.Keys);
        }

        /// <summary>Records the build of the acceleration structure after a change. True when it recorded a build.</summary>
        public bool Build(CommandBuffer commands)
        {
            if (!_dirty) return false;

            _dirty = false;
            if (_hardware != null)
            {
                // Now, not in the command list: Bind for an async pass sets the structure on the shader, and it must be built then.
                _hardware.Build();
            }
            else
            {
                RayTracingHelper.ResizeScratchBufferForBuild(_software, ref _buildScratch);
                _software.Build(commands, _buildScratch);
            }
            return true;
        }

        /// <summary>
        /// For a pass that can run on the async compute queue. Unity logs an error for the command that sets the structure there, so
        /// the shader gets it directly. Call it after <see cref="Build"/> of the same frame.
        /// </summary>
        public void Bind(IComputeCommandBuffer commands, ComputeShader shader, int kernel)
        {
            shader.SetRayTracingAccelerationStructure(kernel, HardwareStructureId, _hardware);
            commands.SetComputeBufferParam(shader, kernel, InstancesId, _instanceBuffer);
            commands.SetComputeBufferParam(shader, kernel, TrianglesId, _triangleBuffer);
        }

        public void Bind(CommandBuffer commands, ComputeShader shader, int kernel)
        {
            commands.SetRayTracingAccelerationStructure(shader, kernel, HardwareStructureId, _hardware);
            commands.SetComputeBufferParam(shader, kernel, InstancesId, _instanceBuffer);
            commands.SetComputeBufferParam(shader, kernel, TrianglesId, _triangleBuffer);
        }

        public void Bind(CommandBuffer commands, IRayTracingShader shader)
        {
            shader.SetAccelerationStructure(commands, StructureName, _software);
            shader.SetBufferParam(commands, InstancesId, _instanceBuffer);
            shader.SetBufferParam(commands, TrianglesId, _triangleBuffer);
        }

        /// <summary>The scratch buffer of a software trace with this many threads.</summary>
        public GraphicsBuffer TraceScratch(IRayTracingShader shader, int threads)
        {
            RayTracingHelper.ResizeScratchBufferForTrace(shader, (uint)threads, 1, 1, ref _traceScratch);
            return _traceScratch;
        }

        public void Dispose()
        {
            _batches.Clear();
            _hardware?.Dispose();
            _software?.Dispose();
            _context?.Dispose();
            _triangleBuffer?.Release();
            _instanceBuffer?.Release();
            _buildScratch?.Release();
            _traceScratch?.Release();
        }

        private Batch Add(GiProxy proxy, List<Matrix4x4> transforms, ulong hash)
        {
            int count = transforms.Count;
            int first;
            while (!_instanceRanges.TryAllocate(count, out first))
            {
                int capacity = Math.Max(_instances.Length * 2, _instances.Length + count);
                Array.Resize(ref _instances, capacity);
                _instanceRanges.Grow(capacity);
                CreateInstanceBuffer();
                _instanceBuffer.SetData(_instances);
            }
            for (int index = 0; index < count; index++)
            {
                _instances[first + index] = DataOf(transforms[index], proxy);
            }
            _instanceBuffer.SetData(_instances, first, first, count);

            var batch = new Batch { Proxy = proxy, First = first, Count = count, Hash = hash };
            if (_hardware != null)
            {
                var config = new RayTracingMeshInstanceConfig(proxy.Mesh, 0, null)
                {
                    mask = 0xFF,
                    enableTriangleCulling = false,
                    subMeshFlags = RayTracingSubMeshFlags.Enabled | RayTracingSubMeshFlags.ClosestHitOnly
                };
                batch.Handles = new[] { _hardware.AddInstances(config, transforms, -1, 0, (uint)first) };
            }
            else
            {
                batch.Handles = new int[count];
                for (int index = 0; index < count; index++)
                {
                    batch.Handles[index] = _software.AddInstance(new MeshInstanceDesc(proxy.Mesh)
                    {
                        localToWorldMatrix = transforms[index],
                        instanceID = (uint)(first + index),
                        enableTriangleCulling = false
                    });
                }
            }
            InstanceCount += count;
            InstancedTriangles += (long)count * proxy.TriangleCount;
            return batch;
        }

        private void Remove(Batch batch)
        {
            foreach (int handle in batch.Handles)
            {
                if (_hardware != null)
                {
                    _hardware.RemoveInstance(handle);
                }
                else
                {
                    _software.RemoveInstance(handle);
                }
            }
            _instanceRanges.Free(batch.First, batch.Count);
            InstanceCount -= batch.Count;
            InstancedTriangles -= (long)batch.Count * batch.Proxy.TriangleCount;
        }

        private static InstanceData DataOf(Matrix4x4 matrix, GiProxy proxy)
        {
            // Normals use the inverse transpose. The shader normalizes them.
            var basis = new float3x3(((float4)matrix.GetColumn(0)).xyz, ((float4)matrix.GetColumn(1)).xyz,
                ((float4)matrix.GetColumn(2)).xyz);
            float3x3 normals = math.transpose(math.inverse(basis));
            float3x3 rows = math.transpose(normals);
            return new InstanceData
            {
                NormalRow0 = rows.c0,
                NormalRow1 = rows.c1,
                NormalRow2 = rows.c2,
                TriangleStart = (uint)proxy.TriangleStart
            };
        }

        private static ulong HashOf(List<Matrix4x4> transforms)
        {
            ulong hash = 14695981039346656037ul;
            foreach (Matrix4x4 matrix in transforms)
            {
                hash = (hash ^ math.hash((float4x4)matrix)) * 1099511628211ul;
            }
            return hash;
        }

        private void CreateTriangleBuffer()
        {
            _triangleBuffer?.Release();
            _triangleBuffer = new GraphicsBuffer(GraphicsBuffer.Target.Structured, _triangles.Length,
                Marshal.SizeOf<uint3>())
            {
                name = "Looga GI Triangles"
            };
        }

        private void CreateInstanceBuffer()
        {
            _instanceBuffer?.Release();
            _instanceBuffer = new GraphicsBuffer(GraphicsBuffer.Target.Structured, _instances.Length,
                Marshal.SizeOf<InstanceData>()) { name = "Looga GI Instances" };
        }
    }
}
