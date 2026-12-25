using System;
using System.Collections.Generic;
using UnityEngine;
using UnityEngine.Rendering;

namespace LoogaSoft.VirtualGeometry
{
    // The lowest and the highest slot in each cell of the ranges near the camera, for the moving wind split (Split Rings).
    // Only the GPU knows the places of the slots: a small pass reads them (LoogaVgRangeHeights.compute) and an asynchronous
    // readback brings the heights to the CPU a few frames later. Until then a cell has the heights of the whole range.
    public sealed partial class VgScene
    {
        // The ranges and the words of one pass.
        private const int MaximumHeightRanges = 16;
        private const int MaximumHeightWords = 1 << 16;
        private const int HeightsGroup = 64;
        private const float HeightSteps = 65535f;
        // A range gets its heights this far before its slots can change sides, and gives them back at two times the distance.
        private const float HeightsLead = 30f;

        private static readonly int HeightsId = Shader.PropertyToID("_VgHeights");
        private static readonly int HeightsWordsId = Shader.PropertyToID("_VgHeightsWords");
        private static readonly int HeightsFirstId = Shader.PropertyToID("_VgHeightsFirst");
        private static readonly int HeightsCountId = Shader.PropertyToID("_VgHeightsCount");
        private static readonly int HeightsOffsetId = Shader.PropertyToID("_VgHeightsOffset");
        private static readonly int HeightsGridId = Shader.PropertyToID("_VgHeightsGrid");
        private static readonly int HeightsScaleId = Shader.PropertyToID("_VgHeightsScale");
        private static readonly int HeightsCenterId = Shader.PropertyToID("_VgHeightsCenter");
        private static readonly ProfilingSampler HeightsSampler = new("Looga VG Range Heights");

        // The heights of one range. Low is over High for a cell without a live slot.
        private sealed class CellHeights
        {
            public RectInt Cells;
            public float Low;
            public float Step;
            public ushort[] Steps;
        }

        // One range of a pass. The result counts only while the range holds the same data (RangeEntry.Revision).
        private struct HeightsPart
        {
            public RangeEntry Entry;
            public int Revision;
            public CellHeights Heights;
            public int Offset;
        }

        private readonly List<RangeEntry> _heightsWanted = new();
        private readonly List<HeightsPart> _heightsParts = new();
        private readonly int[] _heightsGrid = new int[4];
        private ComputeShader _heightsShader;
        private int _heightsClearKernel;
        private int _heightsKernel;
        private GraphicsBuffer _heightsBuffer;
        private CommandBuffer _heightsCommands;
        private bool _heightsPending;

        /// <summary>The number of ranges whose cell heights are on the CPU (for the tests).</summary>
        internal int KnownHeightRanges
        {
            get
            {
                int count = 0;
                for (int handle = 0; handle < RangeHighWater; handle++)
                {
                    if (_ranges[handle]?.Heights != null) count++;
                }
                return count;
            }
        }

        // Asks for the heights of a range near the camera, and drops those of a range far away.
        private void WantHeights(int handle, RangeEntry entry)
        {
            float distance = entry.Bounds.SqrDistance(_splitCamera);
            float limit = _splitRadius + HeightsLead;
            if (entry.Heights != null)
            {
                if (distance > 4f * limit * limit) entry.Heights = null;
                return;
            }
            if (distance > limit * limit || _heightsPending || _heightsWanted.Count >= MaximumHeightRanges || _rangeQueued[handle] ||
                entry.Mesh.Offset < 0 || entry.Count == 0 || !(entry.MaximumScale > 0f) || !Casts(entry)) return;

            _heightsWanted.Add(entry);
        }

        // The slots of a range changed: its heights are wrong.
        private static void ForgetHeights(RangeEntry entry)
        {
            entry.Heights = null;
            entry.Revision++;
        }

        // Starts the pass for the ranges of WantHeights.
        private void RequestHeights()
        {
            if (_heightsWanted.Count == 0) return;

            if (!_heightsPending && _rangeBuffer != null && _rangeOfSlotBuffer != null && _instances != null &&
                SystemInfo.supportsAsyncGPUReadback && LoadHeightsShader())
            {
                RecordHeights();
            }
            _heightsWanted.Clear();
        }

        private void RecordHeights()
        {
            _heightsParts.Clear();
            int words = 0;
            foreach (RangeEntry entry in _heightsWanted)
            {
                // Removed or changed since the request, or not yet on the GPU.
                int handle = Array.IndexOf(_ranges, entry);
                if (handle < 0 || _rangeQueued[handle] || entry.Mesh.Offset < 0) continue;

                RectInt cells = SplitCells(entry.Bounds);
                // A size in long: the bounds of a range have no limit.
                long size = (long)cells.width * cells.height * 2L;
                if (words + size > MaximumHeightWords) continue;

                _heightsParts.Add(new HeightsPart
                {
                    Entry = entry,
                    Revision = entry.Revision,
                    Offset = words,
                    Heights = new CellHeights
                    {
                        Cells = cells,
                        Low = entry.Bounds.min.y,
                        Step = Mathf.Max(entry.Bounds.size.y, 0.01f) / HeightSteps
                    }
                });
                words += (int)size;
            }
            if (_heightsParts.Count == 0) return;

            if (_heightsBuffer == null || _heightsBuffer.count < words)
            {
                _heightsBuffer?.Release();
                _heightsBuffer = new GraphicsBuffer(GraphicsBuffer.Target.Raw, Mathf.NextPowerOfTwo(words), 4)
                {
                    name = "Looga VG Range Heights"
                };
            }
            _heightsCommands ??= new CommandBuffer { name = "Looga VG Range Heights" };
            CommandBuffer cmd = _heightsCommands;
            cmd.Clear();
            HeightsSampler.Begin(cmd);
            cmd.SetComputeIntParam(_heightsShader, HeightsWordsId, words);
            cmd.SetComputeBufferParam(_heightsShader, _heightsClearKernel, HeightsId, _heightsBuffer);
            cmd.DispatchCompute(_heightsShader, _heightsClearKernel, (words / 2 + HeightsGroup - 1) / HeightsGroup, 1, 1);
            cmd.SetComputeBufferParam(_heightsShader, _heightsKernel, HeightsId, _heightsBuffer);
            BindInstances(cmd, _heightsShader, _heightsKernel);
            foreach (HeightsPart part in _heightsParts)
            {
                RectInt cells = part.Heights.Cells;
                _heightsGrid[0] = cells.x;
                _heightsGrid[1] = cells.y;
                _heightsGrid[2] = cells.width;
                _heightsGrid[3] = cells.height;
                cmd.SetComputeIntParams(_heightsShader, HeightsGridId, _heightsGrid);
                cmd.SetComputeIntParam(_heightsShader, HeightsFirstId, RangeSlotBase + part.Entry.FirstSlot);
                cmd.SetComputeIntParam(_heightsShader, HeightsCountId, part.Entry.Count);
                cmd.SetComputeIntParam(_heightsShader, HeightsOffsetId, part.Offset);
                cmd.SetComputeVectorParam(_heightsShader, HeightsScaleId,
                    new Vector4(part.Heights.Low, 1f / part.Heights.Step, 1f / SplitCellSize, 0f));
                cmd.SetComputeVectorParam(_heightsShader, HeightsCenterId, part.Entry.Mesh.Sphere);
                cmd.DispatchCompute(_heightsShader, _heightsKernel, (part.Entry.Count + HeightsGroup - 1) / HeightsGroup, 1, 1);
            }
            HeightsSampler.End(cmd);
            _heightsPending = true;
            cmd.RequestAsyncReadback(_heightsBuffer, words * 4, 0, OnHeights);
            Graphics.ExecuteCommandBuffer(cmd);
        }

        private void OnHeights(AsyncGPUReadbackRequest request)
        {
            _heightsPending = false;
            if (_disposed || request.hasError) return;

            ReadOnlySpan<uint> words = request.GetData<uint>().AsReadOnlySpan();
            foreach (HeightsPart part in _heightsParts)
            {
                if (part.Entry.Revision != part.Revision) continue;

                CellHeights heights = part.Heights;
                heights.Steps = new ushort[heights.Cells.width * heights.Cells.height * 2];
                for (int cell = 0; cell < heights.Steps.Length; cell += 2)
                {
                    uint low = words[part.Offset + cell];
                    uint high = words[part.Offset + cell + 1];
                    heights.Steps[cell] = low > high ? (ushort)1 : (ushort)low;
                    heights.Steps[cell + 1] = low > high ? (ushort)0 : (ushort)high;
                }
                part.Entry.Heights = heights;
            }
            _heightsParts.Clear();
        }

        // The heights of the slots in a cell. False: the cell has no live slot. Without known heights, those of the range.
        private static bool TryGetCellHeights(RangeEntry entry, int x, int z, out float low, out float high)
        {
            low = entry.Bounds.min.y;
            high = entry.Bounds.max.y;
            CellHeights heights = entry.Heights;
            if (heights == null || !heights.Cells.Contains(new Vector2Int(x, z))) return true;

            int index = ((z - heights.Cells.y) * heights.Cells.width + x - heights.Cells.x) * 2;
            int first = heights.Steps[index];
            int last = heights.Steps[index + 1];
            if (first > last) return false;

            low = heights.Low + first * heights.Step;
            high = heights.Low + last * heights.Step;
            return true;
        }

        private static RectInt SplitCells(Bounds bounds)
        {
            int x = Mathf.FloorToInt(bounds.min.x / SplitCellSize);
            int z = Mathf.FloorToInt(bounds.min.z / SplitCellSize);
            return new RectInt(x, z, Mathf.FloorToInt(bounds.max.x / SplitCellSize) - x + 1,
                Mathf.FloorToInt(bounds.max.z / SplitCellSize) - z + 1);
        }

        private bool LoadHeightsShader()
        {
            if (_heightsShader) return true;

            _heightsShader = Resources.Load<ComputeShader>("LoogaVgRangeHeights");
            if (!_heightsShader) return false;

            _heightsClearKernel = _heightsShader.FindKernel("VgHeightsClear");
            _heightsKernel = _heightsShader.FindKernel("VgHeightsRange");
            return true;
        }

        private void ReleaseHeights()
        {
            _heightsBuffer?.Release();
            _heightsBuffer = null;
            _heightsCommands?.Release();
            _heightsCommands = null;
        }
    }
}
