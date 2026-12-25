using System;
using Unity.Burst;
using Unity.Collections;
using Unity.Jobs;
using Unity.Mathematics;
using UnityEngine;
using UnityEngine.Rendering;

namespace LoogaSoft.GlobalIllumination
{
    /// <summary>
    /// The triangles of a simplified mesh before the ray scene takes them. A job of a source fills the lists, and a second
    /// job packs the triangles. The main thread only starts the jobs and takes the result in a later frame.
    /// </summary>
    internal sealed class GiProxyData : IDisposable
    {
        private Mesh.MeshDataArray _meshes;
        private bool _hasMeshes;
        private JobHandle _handle;

        public GiProxyData()
        {
            Positions = new NativeList<float3>(Allocator.Persistent);
            Indices = new NativeList<int>(Allocator.Persistent);
            Colors = new NativeList<uint2>(Allocator.Persistent);
            Triangles = new NativeList<uint3>(Allocator.Persistent);
            Bounds = new NativeArray<float3>(2, Allocator.Persistent);
        }

        public NativeList<float3> Positions { get; }
        public NativeList<int> Indices { get; }
        /// <summary>The albedo, the leaf flag and the emission of each triangle (<see cref="Pack"/>).</summary>
        public NativeList<uint2> Colors { get; }
        /// <summary>The packed normal, the color and the emission of each triangle.</summary>
        public NativeList<uint3> Triangles { get; }
        /// <summary>The smallest and the largest corner of the triangles.</summary>
        public NativeArray<float3> Bounds { get; }
        public bool IsReady => _handle.IsCompleted;

        /// <summary>
        /// Packs a linear albedo and the leaf flag in x, and a linear emission in y (LoogaGiRayScene.hlsl GiLoadSurface).
        /// </summary>
        public static uint2 Pack(float3 albedo, bool leaf, float3 emission)
        {
            var bits = (uint3)math.round(math.sqrt(math.saturate(albedo)) * 255f);
            uint color = bits.x | bits.y << 8 | bits.z << 16 | (leaf ? 1u << 24 : 0u);
            return new uint2(color, PackEmission(emission));
        }

        // Three values of 8 bits and one exponent, so a weak and a strong glow keep their colors.
        private static uint PackEmission(float3 emission)
        {
            emission = math.max(emission, 0f);
            float largest = math.cmax(emission);
            if (!(largest > 1e-5f)) return 0u;

            float exponent = math.clamp(math.ceil(math.log2(largest)), -127f, 127f);
            var bits = (uint3)math.round(math.saturate(emission * math.exp2(-exponent)) * 255f);
            return bits.x | bits.y << 8 | bits.z << 16 | (uint)(exponent + 128f) << 24;
        }

        /// <summary>Starts the packing after the job that fills the lists.</summary>
        /// <param name="fill">The job that writes the positions, the indices and the colors.</param>
        public void Finish(JobHandle fill)
        {
            _handle = new PackJob
            {
                Positions = Positions,
                Indices = Indices,
                Colors = Colors,
                Triangles = Triangles,
                Bounds = Bounds
            }.Schedule(fill);
            // The workers start now and not at the next synchronization.
            JobHandle.ScheduleBatchedJobs();
        }

        /// <summary>The same for a job that reads meshes. This object releases the mesh data after the job.</summary>
        public void Finish(JobHandle fill, Mesh.MeshDataArray meshes)
        {
            _meshes = meshes;
            _hasMeshes = true;
            Finish(fill);
        }

        /// <summary>Waits for the jobs. It costs nothing after <see cref="IsReady"/>.</summary>
        public void Complete()
        {
            _handle.Complete();
            if (!_hasMeshes) return;

            _hasMeshes = false;
            _meshes.Dispose();
        }

        public void Dispose()
        {
            Complete();
            Positions.Dispose();
            Indices.Dispose();
            Colors.Dispose();
            Triangles.Dispose();
            Bounds.Dispose();
        }

        [BurstCompile]
        private struct PackJob : IJob
        {
            [ReadOnly] public NativeList<float3> Positions;
            [ReadOnly] public NativeList<int> Indices;
            [ReadOnly] public NativeList<uint2> Colors;
            public NativeList<uint3> Triangles;
            public NativeArray<float3> Bounds;

            public void Execute()
            {
                int count = Indices.Length / 3;
                Triangles.ResizeUninitialized(count);
                float3 minimum = float.MaxValue;
                float3 maximum = float.MinValue;
                for (int triangle = 0; triangle < count; triangle++)
                {
                    float3 a = Positions[Indices[triangle * 3]];
                    float3 b = Positions[Indices[triangle * 3 + 1]];
                    float3 c = Positions[Indices[triangle * 3 + 2]];
                    float3 normal = math.normalizesafe(math.cross(b - a, c - a), new float3(0f, 1f, 0f));
                    Triangles[triangle] = new uint3(PackNormal(normal), Colors[triangle]);
                    minimum = math.min(minimum, math.min(a, math.min(b, c)));
                    maximum = math.max(maximum, math.max(a, math.max(b, c)));
                }
                Bounds[0] = minimum;
                Bounds[1] = maximum;
            }

            // Octahedral, 2 x 16 bits (LoogaGiRayScene.hlsl GiUnpackNormal).
            private static uint PackNormal(float3 normal)
            {
                normal /= math.abs(normal.x) + math.abs(normal.y) + math.abs(normal.z);
                float2 value = normal.xy;
                if (normal.z < 0f)
                {
                    value = (1f - math.abs(normal.yx)) * math.select(new float2(-1f), new float2(1f), normal.xy >= 0f);
                }
                uint2 bits = (uint2)math.round(math.saturate(value * 0.5f + 0.5f) * 65535f);
                return bits.x | bits.y << 16;
            }
        }
    }

    /// <summary>A simplified mesh in the ray scene: the mesh for the rays and its range in the triangle buffer.</summary>
    internal sealed class GiProxy
    {
        public Mesh Mesh;
        public int TriangleStart;
        public int TriangleCount;
        // The last gather that used the proxy (GiRaySceneBuilder).
        public int Used;

        /// <summary>Makes the mesh from completed data. Null without triangles.</summary>
        public static GiProxy Create(GiProxyData data)
        {
            int count = data.Triangles.Length;
            if (count == 0) return null;

            var mesh = new Mesh
            {
                name = "Looga GI Proxy",
                hideFlags = HideFlags.HideAndDontSave,
                indexFormat = data.Positions.Length > 65535 ? IndexFormat.UInt32 : IndexFormat.UInt16
            };
            // The software rays copy the vertices and the indices on the GPU.
            mesh.vertexBufferTarget |= GraphicsBuffer.Target.Raw;
            mesh.indexBufferTarget |= GraphicsBuffer.Target.Raw;
            mesh.SetVertices(data.Positions.AsArray());
            mesh.SetIndices(data.Indices.AsArray(), MeshTopology.Triangles, 0, false);
            var bounds = new Bounds();
            bounds.SetMinMax(data.Bounds[0], data.Bounds[1]);
            mesh.bounds = bounds;
            mesh.UploadMeshData(true);
            return new GiProxy { Mesh = mesh, TriangleCount = count };
        }
    }
}
