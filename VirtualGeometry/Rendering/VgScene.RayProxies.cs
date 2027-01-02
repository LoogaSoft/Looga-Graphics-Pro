using System;
using System.Collections.Generic;
using LoogaSoft.NativeMemory;
using Unity.Collections;
using Unity.Mathematics;
using UnityEngine;
using UnityEngine.Rendering;

namespace LoogaSoft.VirtualGeometry
{
    // The ray scene access of the global illumination: the instances of the scene, and a coarse triangle mesh of a
    // resident mesh (as the fallback mesh of Unreal Nanite). The scene keeps no CPU copy of its meshes, so a request reads
    // the coarse clusters back from the GPU. The scene does no work for it until a request.
    public sealed partial class VgScene
    {
        // The clusters of a mesh are in the order of their parent error, the largest first, so the coarse cuts are at the start.
        private const int RayProxyClusters = 2048;
        // Two ranges with a smaller gap (words) read as one.
        private const int RayProxyGap = 1024;

        /// <summary>The state of a <see cref="RayProxy"/>.</summary>
        internal enum RayProxyState
        {
            Reading,
            Ready,
            Failed
        }

        /// <summary>A coarse triangle mesh of a virtual geometry mesh, in object space.</summary>
        internal sealed class RayProxy
        {
            public RayProxyState State { get; internal set; }
            /// <summary>The LOD error of the cut, in object units.</summary>
            public float Error { get; internal set; }
            public Vector3[] Positions { get; internal set; }
            public int[] Indices { get; internal set; }
            /// <summary>The material slot of each triangle.</summary>
            public byte[] Slots { get; internal set; }

            internal Hash128 Mesh;
            internal int Offset;
            internal int Budget;
            internal float MinimumError;
            internal uint[] Records;
            internal uint[] States;
            internal readonly List<int> Cut = new();
            internal readonly List<(int Start, uint[] Words)> Ranges = new();
            internal int Pending;
        }

        /// <summary>The world bounds of the instance slots, for a job that reads them in place.</summary>
        internal LoogaArray<Bounds> WorldBounds => _worldBounds;

        /// <summary>
        /// Gets the ray scene data of a live instance slot. False for a free slot, a mesh that is not resident and an
        /// instance of Looga Instancing.
        /// </summary>
        internal bool TryGetRayInstance(int handle, out Hash128 mesh, out Bounds bounds, out int layer)
        {
            mesh = default;
            bounds = default;
            layer = 0;
            if (_disposed || (uint)handle >= (uint)InstanceHighWater) return false;

            MeshEntry entry = InstanceMesh(handle);
            if (entry == null || entry.Offset < 0 || VgInstancingSink.Owns(handle)) return false;

            mesh = entry.Hash;
            bounds = _worldBounds[handle];
            layer = (int)(_records[handle * InstanceWords + 26] >> LayerShift) & 31;
            return true;
        }

        /// <summary>Gets the object-to-world matrix and the materials of a live instance slot.</summary>
        internal void GetRayInstance(int handle, out Matrix4x4 localToWorld, out Material[] materials)
        {
            localToWorld = Matrix4x4.identity;
            int record = handle * InstanceWords;
            for (int row = 0; row < 3; row++)
            {
                localToWorld.SetRow(row, new Vector4(Float(_records[record + row * 4]), Float(_records[record + row * 4 + 1]),
                    Float(_records[record + row * 4 + 2]), Float(_records[record + row * 4 + 3])));
            }
            materials = _materialSets[_instanceMaterialSets[handle]].Materials;
        }

        /// <summary>
        /// Reads a coarse cut of a resident mesh: the finest one within the triangle budget and not finer than the error.
        /// The result has only the triangle clusters (no voxel clusters and no assembly parts).
        /// </summary>
        internal RayProxy RequestRayProxy(Hash128 mesh, int triangleBudget, float minimumError)
        {
            var proxy = new RayProxy { Mesh = mesh, Budget = triangleBudget, MinimumError = minimumError };
            if (_disposed || _meshData == null || !_meshesByHash.TryGetValue(mesh, out MeshEntry entry) || entry.Offset < 0)
            {
                proxy.State = RayProxyState.Failed;
                return proxy;
            }

            proxy.Offset = entry.Offset;
            if (entry.Streamed != null)
            {
                proxy.States = (uint[])entry.Streamed.States.Clone();
            }
            int clusters = Mathf.Min(entry.ClusterCount, RayProxyClusters);
            int clusterCount = entry.ClusterCount;
            AsyncGPUReadback.Request(_meshData, clusters * ClusterWords * 4, entry.Offset * 4,
                request => OnRayRecords(proxy, request, clusterCount));
            return proxy;
        }

        private bool IsCurrent(RayProxy proxy)
        {
            return !_disposed && _meshData != null && _meshesByHash.TryGetValue(proxy.Mesh, out MeshEntry entry) &&
                entry.Offset == proxy.Offset;
        }

        private void OnRayRecords(RayProxy proxy, AsyncGPUReadbackRequest request, int clusterCount)
        {
            if (request.hasError || !IsCurrent(proxy))
            {
                proxy.State = RayProxyState.Failed;
                return;
            }

            proxy.Records = request.GetData<uint>().ToArray();
            if (!FindCut(proxy, clusterCount))
            {
                proxy.State = RayProxyState.Failed;
                return;
            }

            foreach ((int start, int count) in CutRanges(proxy))
            {
                // A read past the pool is an error of the request, so the range ends at the pool end.
                int words = Mathf.Min(count, _meshData.count * RowWords - start);
                if (words <= 0) continue;

                proxy.Pending++;
                int first = start;
                AsyncGPUReadback.Request(_meshData, words * 4, first * 4, range => OnRayRange(proxy, range, first));
            }
            if (proxy.Pending == 0)
            {
                proxy.State = RayProxyState.Failed;
            }
        }

        private void OnRayRange(RayProxy proxy, AsyncGPUReadbackRequest request, int start)
        {
            proxy.Pending--;
            if (request.hasError)
            {
                proxy.State = RayProxyState.Failed;
            }
            else
            {
                proxy.Ranges.Add((start, request.GetData<uint>().ToArray()));
            }
            if (proxy.Pending > 0 || proxy.State == RayProxyState.Failed) return;

            proxy.State = IsCurrent(proxy) && DecodeCut(proxy) ? RayProxyState.Ready : RayProxyState.Failed;
            proxy.Records = null;
            proxy.States = null;
            proxy.Ranges.Clear();
        }

        // Finds the finest cut within the budget. The errors of the read clusters are the candidates.
        private static bool FindCut(RayProxy proxy, int clusterCount)
        {
            uint[] records = proxy.Records;
            int read = records.Length / ClusterWords;
            float smallest = proxy.MinimumError;
            if (read < clusterCount)
            {
                // Clusters after the read part have at most this parent error, so a finer cut can need them.
                smallest = Mathf.Max(smallest, Float(records[(read - 1) * ClusterWords + 19]));
            }
            var errors = new List<float> { smallest };
            for (int cluster = 0; cluster < read; cluster++)
            {
                float error = Float(records[cluster * ClusterWords + LodErrorWord]);
                if (error > smallest)
                {
                    errors.Add(error);
                }
            }
            errors.Sort();

            float last = -1f;
            foreach (float error in errors)
            {
                if (error == last) continue;

                last = error;
                proxy.Cut.Clear();
                int triangles = 0;
                bool complete = true;
                for (int cluster = 0; cluster < read && complete && triangles <= proxy.Budget; cluster++)
                {
                    int word = cluster * ClusterWords;
                    if (!(Float(records[word + LodErrorWord]) <= error && error < Float(records[word + 19]))) continue;

                    int count = (int)(records[word + 28] & VgCluster.TriangleCountMask);
                    if (count == 0 || count > VgMeshData.MaximumClusterTriangles) continue;

                    complete = proxy.States == null || cluster < proxy.States.Length &&
                        (proxy.States[cluster] & VgPageStreamer.ResidentBit) != 0u;
                    triangles += count;
                    proxy.Cut.Add(cluster);
                }
                if (complete && triangles > 0 && triangles <= proxy.Budget)
                {
                    proxy.Error = error;
                    return true;
                }
            }
            return false;
        }

        // The pool ranges of the positions and the triangles of the cut.
        private static List<(int Start, int Count)> CutRanges(RayProxy proxy)
        {
            var ranges = new List<(int Start, int Count)>();
            foreach (int cluster in proxy.Cut)
            {
                int word = cluster * ClusterWords;
                uint packing = proxy.Records[word + 23];
                int positionBits = (int)((packing & 31u) + ((packing >> 5) & 31u) + ((packing >> 10) & 31u));
                int triangleBits = (int)(3u * ((packing >> 15) & 15u) + ((packing >> 19) & 7u));
                ranges.Add(((int)proxy.Records[word + PositionStartWord],
                    ((int)proxy.Records[word + 26] * positionBits + 31) / 32 + 1));
                ranges.Add(((int)proxy.Records[word + TriangleStartWord],
                    ((int)(proxy.Records[word + 28] & VgCluster.TriangleCountMask) * triangleBits + 31) / 32 + 1));
            }
            ranges.Sort((a, b) => a.Start.CompareTo(b.Start));

            var joined = new List<(int Start, int Count)>();
            foreach ((int start, int count) in ranges)
            {
                int last = joined.Count - 1;
                if (last >= 0 && start <= joined[last].Start + joined[last].Count + RayProxyGap)
                {
                    int end = Mathf.Max(joined[last].Start + joined[last].Count, start + count);
                    joined[last] = (joined[last].Start, end - joined[last].Start);
                }
                else
                {
                    joined.Add((start, count));
                }
            }
            return joined;
        }

        // The CPU copy of VgClusterPosition, VgClusterTriangle and VgClusterTriangleMaterial (LoogaVgData.hlsl).
        private static bool DecodeCut(RayProxy proxy)
        {
            var positions = new List<Vector3>();
            var indices = new List<int>();
            var slots = new List<byte>();
            foreach (int cluster in proxy.Cut)
            {
                int word = cluster * ClusterWords;
                uint[] records = proxy.Records;
                var gridMinimum = new int3((int)records[word + 20], (int)records[word + 21], (int)records[word + 22]);
                uint packing = records[word + 23];
                var bits = new int3((int)(packing & 31u), (int)((packing >> 5) & 31u), (int)((packing >> 10) & 31u));
                int indexBits = (int)((packing >> 15) & 15u);
                int materialBits = (int)((packing >> 19) & 7u);
                int vertices = (int)records[word + 26];
                int triangles = (int)(records[word + 28] & VgCluster.TriangleCountMask);
                uint materialMask = records[word + 30];
                float step = Float(records[word + 31]);
                if (!FindWords(proxy, (int)records[word + PositionStartWord], out uint[] positionWords, out int positionStart) ||
                    !FindWords(proxy, (int)records[word + TriangleStartWord], out uint[] triangleWords, out int triangleStart))
                {
                    return false;
                }

                int firstVertex = positions.Count;
                long bit = (long)positionStart * 32;
                for (int vertex = 0; vertex < vertices; vertex++)
                {
                    int x = (int)ReadBits(positionWords, ref bit, bits.x);
                    int y = (int)ReadBits(positionWords, ref bit, bits.y);
                    int z = (int)ReadBits(positionWords, ref bit, bits.z);
                    positions.Add((float3)(gridMinimum + new int3(x, y, z)) * step);
                }
                bit = (long)triangleStart * 32;
                for (int triangle = 0; triangle < triangles; triangle++)
                {
                    int a = (int)ReadBits(triangleWords, ref bit, indexBits);
                    int b = (int)ReadBits(triangleWords, ref bit, indexBits);
                    int c = (int)ReadBits(triangleWords, ref bit, indexBits);
                    int slot = materialBits > 0 ? (int)ReadBits(triangleWords, ref bit, materialBits) : math.tzcnt(materialMask);
                    if (math.max(a, math.max(b, c)) >= vertices) return false;

                    indices.Add(firstVertex + a);
                    indices.Add(firstVertex + b);
                    indices.Add(firstVertex + c);
                    slots.Add((byte)Mathf.Clamp(slot, 0, VgMeshData.MaximumMaterials - 1));
                }
            }
            proxy.Positions = positions.ToArray();
            proxy.Indices = indices.ToArray();
            proxy.Slots = slots.ToArray();
            return indices.Count > 0;
        }

        private static bool FindWords(RayProxy proxy, int start, out uint[] words, out int offset)
        {
            foreach ((int Start, uint[] Words) range in proxy.Ranges)
            {
                if (start < range.Start || start >= range.Start + range.Words.Length) continue;

                words = range.Words;
                offset = start - range.Start;
                return true;
            }
            words = null;
            offset = 0;
            return false;
        }

        private static uint ReadBits(uint[] words, ref long bit, int count)
        {
            if (count == 0) return 0u;

            int word = (int)(bit >> 5);
            int shift = (int)(bit & 31);
            bit += count;
            ulong window = word < words.Length ? words[word] : 0u;
            if (word + 1 < words.Length)
            {
                window |= (ulong)words[word + 1] << 32;
            }
            return (uint)((window >> shift) & ((1ul << count) - 1ul));
        }

        private static float Float(uint bits)
        {
            return BitConverter.Int32BitsToSingle((int)bits);
        }
    }
}
