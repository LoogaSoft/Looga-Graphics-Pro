using System;
using System.Collections.Generic;
using System.Threading.Tasks;
using LoogaSoft.NativeMemory;
using UnityEngine;

namespace LoogaSoft.VirtualGeometry
{
    // Instance chunks (as the instance hierarchy of Unreal's GPU Scene: cells with chunks of 64 instances). The instances of
    // one square of the world and one size class share chunks. A view tests the bounds of each chunk first, then only the
    // instances of the chunks that it can see. Kubera World 2026-12-21: 766,000 instances, and a view of a cached shadow
    // level tested all of them for a few hundred casters.
    public sealed partial class VgScene
    {
        /// <summary>The instance slots of one chunk (LoogaVgCull.compute VG_CHUNK_SLOTS).</summary>
        internal const int ChunkSlots = 64;

        /// <summary>
        /// The words of one chunk record: the bounds center, the largest scale of its wind instances (0 without one), the
        /// bounds extents, the largest rest radius of its shadow casters (0 without one).
        /// </summary>
        internal const int ChunkWords = 8;

        // The side of the squares in meters. An instance that is larger goes into a class with larger squares.
        private const float ChunkCellSize = 64f;
        private const int MinimumChunks = 256;
        private const int EmptyChunkSlot = -1;
        // More changed chunks than this upload in one piece with the chunks between them.
        private const int MaximumChunkUploads = 32;
        // Fewer changed chunks are faster on one thread.
        private const int MinimumParallelChunks = 256;

        // All chunks of a cell are full except the last one.
        private sealed class ChunkCell
        {
            public (int Class, int X, int Z) Key;
            public readonly List<int> Chunks = new(1);
        }

        private readonly Dictionary<(int Class, int X, int Z), ChunkCell> _chunkCells = new();
        private readonly Stack<int> _freeChunks = new();
        private readonly List<int> _dirtyChunks = new();
        // For each chunk: its cell, its instance count, its slots and its record.
        private ChunkCell[] _chunkOwners = Array.Empty<ChunkCell>();
        private int[] _chunkCounts = Array.Empty<int>();
        private bool[] _chunkDirty = Array.Empty<bool>();
        private readonly LoogaArray<int> _chunkSlots = new("VG chunk slots");
        private float[] _chunkRecords = Array.Empty<float>();
        // For each chunk: the camera travel at which its shadows need the next test (VgScene.ViewDistance.cs).
        private double[] _chunkShadowTests = Array.Empty<double>();
        // For each instance: its place in _chunkSlots, or -1.
        private readonly LoogaArray<int> _chunkPlaces = new("VG chunk places");
        private GraphicsBuffer _chunkRecordBuffer;
        private GraphicsBuffer _chunkSlotBuffer;

        /// <summary>The chunk records that a view tests. A free chunk has no slots and no bounds.</summary>
        internal int ChunkHighWater { get; private set; }

        /// <summary>The chunk records (<see cref="ChunkWords"/> floats each), or null before the first upload.</summary>
        internal GraphicsBuffer ChunkRecords => _chunkRecordBuffer;

        /// <summary>The instance slots of the chunks (<see cref="ChunkSlots"/> each).</summary>
        internal GraphicsBuffer ChunkSlotBuffer => _chunkSlotBuffer;

        // Puts an instance into the chunks of its cell, or moves it there. Its record changes in any case.
        private void PlaceInChunk(int handle)
        {
            Bounds bounds = _worldBounds[handle];
            float size = Mathf.Max(bounds.size.x, bounds.size.z);
            int sizeClass = 0;
            float cellSize = ChunkCellSize;
            while (size > cellSize && sizeClass < 16)
            {
                cellSize *= 2f;
                sizeClass++;
            }
            var key = (sizeClass, Mathf.FloorToInt(bounds.center.x / cellSize), Mathf.FloorToInt(bounds.center.z / cellSize));
            int place = _chunkPlaces[handle];
            if (place >= 0)
            {
                int current = place / ChunkSlots;
                if (_chunkOwners[current].Key == key)
                {
                    MarkChunk(current);
                    return;
                }
                RemoveFromChunk(handle);
            }

            if (!_chunkCells.TryGetValue(key, out ChunkCell cell))
            {
                cell = new ChunkCell { Key = key };
                _chunkCells.Add(key, cell);
            }
            int chunk = cell.Chunks.Count > 0 ? cell.Chunks[^1] : -1;
            if (chunk < 0 || _chunkCounts[chunk] == ChunkSlots)
            {
                chunk = AddChunk(cell);
            }
            place = chunk * ChunkSlots + _chunkCounts[chunk]++;
            _chunkSlots[place] = handle;
            _chunkPlaces[handle] = place;
            MarkChunk(chunk);
        }

        // The last instance of the cell takes the place of the removed one.
        private void RemoveFromChunk(int handle)
        {
            int place = _chunkPlaces[handle];
            if (place < 0) return;

            int chunk = place / ChunkSlots;
            ChunkCell cell = _chunkOwners[chunk];
            int lastChunk = cell.Chunks[^1];
            int lastPlace = lastChunk * ChunkSlots + --_chunkCounts[lastChunk];
            int moved = _chunkSlots[lastPlace];
            _chunkSlots[place] = moved;
            _chunkPlaces[moved] = place;
            _chunkSlots[lastPlace] = EmptyChunkSlot;
            _chunkPlaces[handle] = -1;
            MarkChunk(chunk);
            MarkChunk(lastChunk);
            if (_chunkCounts[lastChunk] > 0) return;

            cell.Chunks.RemoveAt(cell.Chunks.Count - 1);
            _chunkOwners[lastChunk] = null;
            _freeChunks.Push(lastChunk);
            if (cell.Chunks.Count == 0) _chunkCells.Remove(cell.Key);
        }

        private int AddChunk(ChunkCell cell)
        {
            int chunk = _freeChunks.Count > 0 ? _freeChunks.Pop() : ChunkHighWater++;
            if (chunk >= _chunkOwners.Length)
            {
                int start = _chunkSlots.Length;
                int capacity = Math.Max(MinimumChunks, _chunkOwners.Length * 2);
                Array.Resize(ref _chunkOwners, capacity);
                Array.Resize(ref _chunkCounts, capacity);
                Array.Resize(ref _chunkDirty, capacity);
                _chunkSlots.Resize(capacity * ChunkSlots);
                Array.Resize(ref _chunkRecords, capacity * ChunkWords);
                Array.Resize(ref _chunkShadowTests, capacity);
                _chunkSlots.AsSpan().Slice(start).Fill(EmptyChunkSlot);
            }
            _chunkOwners[chunk] = cell;
            _chunkCounts[chunk] = 0;
            cell.Chunks.Add(chunk);
            return chunk;
        }

        private void MarkChunk(int chunk)
        {
            if (_chunkDirty[chunk]) return;

            _chunkDirty[chunk] = true;
            _dirtyChunks.Add(chunk);
        }

        private void GrowChunkPlaces(int capacity)
        {
            int start = _chunkPlaces.Length;
            _chunkPlaces.Resize(capacity);
            _chunkPlaces.AsSpan().Slice(start).Fill(-1);
        }

        // Writes the records of the changed chunks from their instances, then uploads them. In the flush that uploads the
        // changed instance records.
        private void UploadChunks()
        {
            if (_dirtyChunks.Count == 0) return;

            _shadowTestsChanged = true;
            int first = int.MaxValue;
            int last = 0;
            // Each chunk writes only its own record, so a load writes its many chunks in parallel.
            if (_dirtyChunks.Count >= MinimumParallelChunks)
            {
                Parallel.ForEach(_dirtyChunks, WriteChunk);
            }
            else
            {
                foreach (int chunk in _dirtyChunks)
                {
                    WriteChunk(chunk);
                }
            }
            foreach (int chunk in _dirtyChunks)
            {
                _chunkDirty[chunk] = false;
                first = Math.Min(first, chunk);
                last = Math.Max(last, chunk);
            }
            int capacity = _chunkOwners.Length;
            if (_chunkRecordBuffer == null || _chunkRecordBuffer.count < capacity * ChunkWords)
            {
                ReleaseChunkBuffers();
                _chunkRecordBuffer = new GraphicsBuffer(GraphicsBuffer.Target.Raw, capacity * ChunkWords, 4)
                {
                    name = "Looga VG Instance Chunks"
                };
                _chunkSlotBuffer = new GraphicsBuffer(GraphicsBuffer.Target.Raw, capacity * ChunkSlots, 4)
                {
                    name = "Looga VG Instance Chunk Slots"
                };
                UploadChunkSpan(0, ChunkHighWater);
            }
            else if (_dirtyChunks.Count > MaximumChunkUploads)
            {
                UploadChunkSpan(first, last - first + 1);
            }
            else
            {
                foreach (int chunk in _dirtyChunks)
                {
                    UploadChunkSpan(chunk, 1);
                }
            }
            _dirtyChunks.Clear();
        }

        private void UploadChunkSpan(int first, int count)
        {
            _chunkRecordBuffer.SetData(_chunkRecords, first * ChunkWords, first * ChunkWords, count * ChunkWords);
            _chunkSlotBuffer.SetData(_chunkSlots.AsNativeArray(), first * ChunkSlots, first * ChunkSlots, count * ChunkSlots);
        }

        // The bounds hold the culling sphere of each instance (CullInstance), so a chunk that a view cannot see has no
        // instance that it can see.
        private void WriteChunk(int chunk)
        {
            var low = new Vector3(float.MaxValue, float.MaxValue, float.MaxValue);
            Vector3 high = -low;
            float windScale = 0f;
            float casterRadius = 0f;
            bool limited = false;
            int start = chunk * ChunkSlots;
            int count = _chunkCounts[chunk];
            for (int place = start; place < start + count; place++)
            {
                int handle = _chunkSlots[place];
                int record = handle * InstanceWords;
                Vector4 sphere = InstanceMesh(handle).Sphere;
                var center = new Vector3(RecordRow(record, sphere), RecordRow(record + 4, sphere), RecordRow(record + 8, sphere));
                float scale = Mathf.Sqrt(Mathf.Max(RecordColumn(record), Mathf.Max(RecordColumn(record + 1),
                    RecordColumn(record + 2))));
                float radius = sphere.w * scale;
                var extent = new Vector3(radius, radius, radius);
                low = Vector3.Min(low, center - extent);
                high = Vector3.Max(high, center + extent);
                uint flags = _records[record + 26];
                if ((flags & WindFlag) != 0) windScale = Mathf.Max(windScale, scale);
                // At least a small value: 0 is a chunk without casters.
                if ((flags & CastShadowsFlag) == 0) continue;

                casterRadius = Mathf.Max(casterRadius, Mathf.Max(radius, 1e-6f));
                limited |= flags >> ViewDistanceShift != 0u || (flags & ShadowDistanceFlag) != 0u;
            }
            _chunkShadowTests[chunk] = limited ? 0.0 : double.PositiveInfinity;
            if (count == 0)
            {
                low = Vector3.zero;
                high = Vector3.zero;
            }
            Vector3 middle = (low + high) * 0.5f;
            // A small margin covers float rounding against the instance test.
            Vector3 half = (high - low) * 0.5f + new Vector3(0.01f, 0.01f, 0.01f);
            int word = chunk * ChunkWords;
            _chunkRecords[word] = middle.x;
            _chunkRecords[word + 1] = middle.y;
            _chunkRecords[word + 2] = middle.z;
            _chunkRecords[word + 3] = windScale;
            _chunkRecords[word + 4] = half.x;
            _chunkRecords[word + 5] = half.y;
            _chunkRecords[word + 6] = half.z;
            _chunkRecords[word + 7] = casterRadius;
        }

        // A row of the instance matrix times a point.
        private float RecordRow(int word, Vector4 point)
        {
            return BitsFloat(_records[word]) * point.x + BitsFloat(_records[word + 1]) * point.y +
                BitsFloat(_records[word + 2]) * point.z + BitsFloat(_records[word + 3]);
        }

        // The squared length of a column of the instance matrix.
        private float RecordColumn(int word)
        {
            float x = BitsFloat(_records[word]);
            float y = BitsFloat(_records[word + 4]);
            float z = BitsFloat(_records[word + 8]);
            return x * x + y * y + z * z;
        }

        private void ReleaseChunkBuffers()
        {
            _chunkRecordBuffer?.Release();
            _chunkSlotBuffer?.Release();
            _chunkRecordBuffer = null;
            _chunkSlotBuffer = null;
        }
    }
}
