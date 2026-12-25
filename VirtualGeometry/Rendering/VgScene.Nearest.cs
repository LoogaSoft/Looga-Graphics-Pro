using System;
using System.Collections.Generic;
using LoogaSoft.Instancing;
using UnityEngine;
using UnityEngine.Rendering;

namespace LoogaSoft.VirtualGeometry
{
    // The nearest instance of each mesh for the texture streaming (LoogaVgNearest.compute). A pass over all instance
    // slots writes it and an asynchronous readback brings it to the CPU a few frames later.
    public sealed partial class VgScene
    {
        // The shader array size (LoogaVgNearest.compute VG_NEAREST_POINTS).
        private const int MaximumNearestPoints = 8;
        private const int NearestGroup = 64;
        private const int MaximumNearestGroups = 65535;
        // A point farther than this from all points of the last result has no distance (a camera cut).
        private const float NearestReach = 10f;
        // The distance of a mesh without a live instance.
        private const float NearestNone = 1e6f;
        // The words of each mesh slot (LoogaVgNearest.compute _VgNearest). The words of the materials follow.
        private const int NearestMeshWords = 3;

        private static readonly int NearestId = Shader.PropertyToID("_VgNearest");
        private static readonly int NearestMeshesId = Shader.PropertyToID("_VgNearestMeshes");
        private static readonly int NearestFirstId = Shader.PropertyToID("_VgNearestFirst");
        private static readonly int NearestCountId = Shader.PropertyToID("_VgNearestCount");
        private static readonly int NearestPointsId = Shader.PropertyToID("_VgNearestPoints");
        private static readonly int NearestPointCountId = Shader.PropertyToID("_VgNearestPointCount");
        private static readonly int NearestMeshTableId = Shader.PropertyToID("_VgMeshTableRows");
        private static readonly int NearestWordsId = Shader.PropertyToID("_VgNearestWords");
        private static readonly int NearestRangesId = Shader.PropertyToID("_VgNearestRanges");
        private static readonly int NearestBoxesId = Shader.PropertyToID("_VgNearestBoxes");
        private static readonly ProfilingSampler NearestSampler = new("Looga VG Nearest Instances");

        // The points and the mesh slots of a pass. A slot that got another mesh later has no result.
        private sealed class NearestPass
        {
            public readonly Vector4[] Points = new Vector4[MaximumNearestPoints];
            public int PointCount;
            public MeshEntry[] Meshes = Array.Empty<MeshEntry>();
            public int MeshCount;
            // The first material word of each mesh slot, or -1 for a mesh without boxes.
            public int[] MaterialWords = Array.Empty<int>();
            public int WordCount;
        }

        private ComputeShader _nearestShader;
        private int _nearestClearKernel;
        private int _nearestKernel;
        private GraphicsBuffer _nearestBuffer;
        private GraphicsBuffer _nearestRanges;
        private GraphicsBuffer _nearestBoxes;
        // The mesh slots changed since the last box upload (_nearestLayout holds its slot count).
        private bool _nearestLayoutDirty = true;
        private int _nearestLayoutMeshes = -1;
        private int _nearestLayoutWords;
        private int[] _nearestLayout = Array.Empty<int>();
        private CommandBuffer _nearestCommands;
        private NearestPass _nearestRequested = new();
        private NearestPass _nearestKnown = new();
        private float[] _nearestValues = Array.Empty<float>();
        private bool _nearestPending;

        /// <summary>
        /// Starts the search of the nearest instances to the points. Does nothing while the last search runs.
        /// </summary>
        internal void RequestNearest(ReadOnlySpan<Vector3> points)
        {
            if (_nearestPending || _disposed || points.Length == 0 || _instances == null || _meshTable == null ||
                _meshSlots.Count == 0 || !SystemInfo.supportsAsyncGPUReadback || !LoadNearestShader()) return;

            NearestPass pass = _nearestRequested;
            pass.PointCount = Math.Min(points.Length, MaximumNearestPoints);
            for (int point = 0; point < pass.PointCount; point++)
            {
                pass.Points[point] = points[point];
            }
            // Slots past the table have no data on the GPU yet.
            pass.MeshCount = Math.Min(_meshSlots.Count, _meshTableSlots);
            if (pass.Meshes.Length < pass.MeshCount) pass.Meshes = new MeshEntry[_meshTableSlots];
            Array.Clear(pass.Meshes, 0, pass.Meshes.Length);
            _meshSlots.CopyTo(0, pass.Meshes, 0, pass.MeshCount);
            UpdateNearestLayout(pass.MeshCount);
            pass.WordCount = _nearestLayoutWords;
            if (pass.MaterialWords.Length < pass.MeshCount) pass.MaterialWords = new int[_meshTableSlots];
            Array.Copy(_nearestLayout, pass.MaterialWords, pass.MeshCount);
            if (_nearestBuffer == null || _nearestBuffer.count < pass.WordCount)
            {
                _nearestBuffer?.Release();
                _nearestBuffer = new GraphicsBuffer(GraphicsBuffer.Target.Raw, Mathf.NextPowerOfTwo(pass.WordCount), 4)
                {
                    name = "Looga VG Nearest Instances"
                };
            }

            _nearestCommands ??= new CommandBuffer { name = "Looga VG Nearest Instances" };
            CommandBuffer cmd = _nearestCommands;
            cmd.Clear();
            NearestSampler.Begin(cmd);
            cmd.SetComputeIntParam(_nearestShader, NearestMeshesId, pass.MeshCount);
            cmd.SetComputeBufferParam(_nearestShader, _nearestClearKernel, NearestId, _nearestBuffer);
            cmd.SetComputeIntParam(_nearestShader, NearestWordsId, pass.WordCount);
            cmd.DispatchCompute(_nearestShader, _nearestClearKernel, (pass.WordCount + NearestGroup - 1) / NearestGroup, 1, 1);
            cmd.SetComputeVectorArrayParam(_nearestShader, NearestPointsId, pass.Points);
            cmd.SetComputeIntParam(_nearestShader, NearestPointCountId, pass.PointCount);
            cmd.SetComputeBufferParam(_nearestShader, _nearestKernel, NearestId, _nearestBuffer);
            cmd.SetComputeBufferParam(_nearestShader, _nearestKernel, NearestMeshTableId, _meshTable);
            cmd.SetComputeBufferParam(_nearestShader, _nearestKernel, NearestRangesId, _nearestRanges);
            cmd.SetComputeBufferParam(_nearestShader, _nearestKernel, NearestBoxesId, _nearestBoxes);
            BindInstances(cmd, _nearestShader, _nearestKernel);
            RecordNearest(cmd, 0, Math.Min(InstanceHighWater, _instances.count * RowWords / InstanceWords));
            if (_rangeOfSlotBuffer != null)
            {
                RecordNearest(cmd, RangeSlotBase, Math.Min(_rangeOfSlot.Length, _rangeOfSlotBuffer.count));
            }
            NearestSampler.End(cmd);
            _nearestPending = true;
            cmd.RequestAsyncReadback(_nearestBuffer, pass.WordCount * 4, 0, OnNearest);
            Graphics.ExecuteCommandBuffer(cmd);
        }

        /// <summary>
        /// The smallest distance from a position to the material slots (one bit each) of an instance of the mesh, divided
        /// by the instance scale. It can be too small, but not too large, when the position moved since the search.
        /// </summary>
        internal InstanceNearestState GetNearest(VgMeshData data, uint materialSlots, Vector3 position, out float distance)
        {
            distance = 0f;
            if (!SystemInfo.supportsAsyncGPUReadback || !LoadNearestShader()) return InstanceNearestState.Unavailable;
            if (data == null || !_meshesByHash.TryGetValue(data.SourceHash, out MeshEntry entry))
            {
                return InstanceNearestState.Waiting;
            }

            NearestPass pass = _nearestKnown;
            if (entry.Slot >= pass.MeshCount || !ReferenceEquals(pass.Meshes[entry.Slot], entry))
            {
                return InstanceNearestState.Waiting;
            }

            float moved = float.MaxValue;
            for (int point = 0; point < pass.PointCount; point++)
            {
                moved = Mathf.Min(moved, Vector3.Distance(position, pass.Points[point]));
            }
            if (moved > NearestReach) return InstanceNearestState.Waiting;

            int words = entry.Slot * NearestMeshWords;
            float nearest = _nearestValues[words];
            float scale = _nearestValues[words + 1];
            int materials = pass.MaterialWords[entry.Slot];
            if (materials >= 0 && materialSlots != 0u)
            {
                nearest = _nearestValues[words + 2];
                for (int slot = 0; slot < entry.MaterialCount; slot++)
                {
                    if ((materialSlots >> slot & 1u) != 0u) nearest = Mathf.Min(nearest, _nearestValues[materials + slot]);
                }
            }
            distance = nearest < NearestNone ? Mathf.Max(0f, nearest - moved / scale) : NearestNone;
            return InstanceNearestState.Known;
        }

        private static void DispatchNearest(CommandBuffer cmd, ComputeShader shader, int kernel, int first, int count)
        {
            cmd.SetComputeIntParam(shader, NearestFirstId, first);
            cmd.SetComputeIntParam(shader, NearestCountId, count);
            cmd.DispatchCompute(shader, kernel, (count + NearestGroup - 1) / NearestGroup, 1, 1);
        }

        private void RecordNearest(CommandBuffer cmd, int first, int count)
        {
            const int maximum = MaximumNearestGroups * NearestGroup;
            for (int start = 0; start < count; start += maximum)
            {
                DispatchNearest(cmd, _nearestShader, _nearestKernel, first + start, Math.Min(maximum, count - start));
            }
        }

        private void OnNearest(AsyncGPUReadbackRequest request)
        {
            _nearestPending = false;
            if (_disposed || request.hasError) return;

            (_nearestKnown, _nearestRequested) = (_nearestRequested, _nearestKnown);
            int count = _nearestKnown.WordCount;
            if (_nearestValues.Length < count) _nearestValues = new float[count];
            request.GetData<float>().AsReadOnlySpan().Slice(0, count).CopyTo(_nearestValues);
        }

        // Uploads the material boxes of all mesh slots after a change of the slots.
        private void UpdateNearestLayout(int meshCount)
        {
            if (!_nearestLayoutDirty && _nearestLayoutMeshes == meshCount && _nearestRanges != null) return;

            _nearestLayoutDirty = false;
            _nearestLayoutMeshes = meshCount;
            _nearestLayout = new int[meshCount];
            _nearestLayoutWords = meshCount * NearestMeshWords;
            var ranges = new Vector2Int[meshCount];
            var rows = new List<Vector4>();
            for (int slot = 0; slot < meshCount; slot++)
            {
                VgPartBoxes boxes = _meshSlots[slot]?.Boxes;
                _nearestLayout[slot] = boxes == null ? -1 : _nearestLayoutWords;
                if (boxes == null) continue;

                ranges[slot] = new Vector2Int(rows.Count / 2, boxes.Boxes.Length);
                foreach ((int material, Bounds box) in boxes.Boxes)
                {
                    float word = BitConverter.Int32BitsToSingle(_nearestLayoutWords + material);
                    rows.Add(new Vector4(box.center.x, box.center.y, box.center.z, word));
                    rows.Add(box.extents);
                }
                _nearestLayoutWords += _meshSlots[slot].MaterialCount;
            }
            Upload(ref _nearestRanges, ranges, meshCount, 8, "Looga VG Nearest Ranges");
            Upload(ref _nearestBoxes, rows.ToArray(), rows.Count, 16, "Looga VG Nearest Boxes");
        }

        private static void Upload<T>(ref GraphicsBuffer buffer, T[] data, int count, int stride, string name)
            where T : struct
        {
            if (buffer == null || buffer.count < count)
            {
                buffer?.Release();
                buffer = new GraphicsBuffer(GraphicsBuffer.Target.Structured, Mathf.NextPowerOfTwo(Math.Max(count, 1)), stride)
                {
                    name = name
                };
            }
            if (count > 0) buffer.SetData(data, 0, 0, count);
        }

        private bool LoadNearestShader()
        {
            if (_nearestShader) return true;

            _nearestShader = Resources.Load<ComputeShader>("LoogaVgNearest");
            if (!_nearestShader) return false;

            _nearestClearKernel = _nearestShader.FindKernel("VgNearestClear");
            _nearestKernel = _nearestShader.FindKernel("VgNearestInstances");
            return true;
        }

        private void ReleaseNearest()
        {
            _nearestBuffer?.Release();
            _nearestBuffer = null;
            _nearestRanges?.Release();
            _nearestRanges = null;
            _nearestBoxes?.Release();
            _nearestBoxes = null;
            _nearestCommands?.Release();
            _nearestCommands = null;
        }
    }
}
