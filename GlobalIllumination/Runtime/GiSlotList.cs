using System;
using System.Collections.Generic;
using Unity.Collections;
using Unity.Mathematics;

namespace LoogaSoft.GlobalIllumination
{
    /// <summary>
    /// The slots that a parallel job keeps from a long array. Each chunk of the job writes its own part, so the slots stay
    /// in order.
    /// </summary>
    internal struct GiSlotList : IDisposable
    {
        public const int ChunkSize = 2048;

        [NativeDisableParallelForRestriction] private NativeArray<int> _slots;
        private NativeArray<int> _counts;

        public GiSlotList(int slotCount)
        {
            _slots = new NativeArray<int>(slotCount, Allocator.TempJob, NativeArrayOptions.UninitializedMemory);
            _counts = new NativeArray<int>((slotCount + ChunkSize - 1) / ChunkSize, Allocator.TempJob);
        }

        /// <summary>The number of job steps: one for each chunk.</summary>
        public int ChunkCount => _counts.Length;

        /// <summary>The first slot of a chunk and the slot after its last one.</summary>
        public int2 GetRange(int chunk)
        {
            int start = chunk * ChunkSize;
            return new int2(start, math.min(start + ChunkSize, _slots.Length));
        }

        /// <summary>Keeps a slot. Only the job step of its chunk calls this.</summary>
        public void Add(int chunk, int slot)
        {
            _slots[chunk * ChunkSize + _counts[chunk]] = slot;
            _counts[chunk]++;
        }

        /// <summary>Copies the kept slots after the job.</summary>
        public void CopyTo(List<int> slots)
        {
            slots.Clear();
            for (int chunk = 0; chunk < _counts.Length; chunk++)
            {
                int start = chunk * ChunkSize;
                for (int index = 0; index < _counts[chunk]; index++)
                {
                    slots.Add(_slots[start + index]);
                }
            }
        }

        public void Dispose()
        {
            _slots.Dispose();
            _counts.Dispose();
        }
    }
}
