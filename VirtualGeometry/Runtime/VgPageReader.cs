using System;
using System.Collections.Generic;
using Unity.Collections;
using Unity.Collections.LowLevel.Unsafe;
using Unity.IO.LowLevel.Unsafe;

namespace LoogaSoft.VirtualGeometry
{
    /// <summary>
    /// Reads pages of page files (<see cref="VgPageFile"/>) asynchronously with the AsyncReadManager, into a fixed ring
    /// of staging slots of <see cref="VgPageLayout.PageWords"/> words each (as the Unreal Nanite streaming reads into
    /// pending pages). The main thread only starts reads, polls them and copies finished pages.
    /// </summary>
    /// <remarks>
    /// A staging slot stays taken from <see cref="TryRead"/> until <see cref="Release"/>. <see cref="Dispose"/> waits
    /// for the reads in flight before it frees the staging memory, because the reads write into it.
    /// </remarks>
    public sealed unsafe class VgPageReader : IDisposable
    {
        /// <summary>The state of a read after <see cref="Poll"/>.</summary>
        public enum Result
        {
            Done,
            Failed
        }

        private NativeArray<uint> _staging;
        private NativeArray<ReadCommand> _commands;
        private readonly ReadHandle[] _handles;
        private readonly bool[] _reading;
        private readonly bool[] _taken;
        private readonly Stack<int> _free = new();
        private bool _disposed;

        /// <summary>Creates a reader with the number of staging slots.</summary>
        public VgPageReader(int slots)
        {
            if (slots <= 0) throw new ArgumentOutOfRangeException(nameof(slots));
            SlotCount = slots;
            _staging = new NativeArray<uint>(slots * VgPageLayout.PageWords, Allocator.Persistent,
                NativeArrayOptions.UninitializedMemory);
            _commands = new NativeArray<ReadCommand>(slots, Allocator.Persistent);
            _handles = new ReadHandle[slots];
            _reading = new bool[slots];
            _taken = new bool[slots];
            for (int slot = slots - 1; slot >= 0; slot--) _free.Push(slot);
        }

        /// <summary>The number of staging slots.</summary>
        public int SlotCount { get; }

        /// <summary>The staging slots that can start a read.</summary>
        public int FreeSlots => _free.Count;

        /// <summary>The reads that have not finished.</summary>
        public int Reading { get; private set; }

        /// <summary>
        /// Starts a read of words (at most <see cref="VgPageLayout.PageWords"/>) at a byte offset of a file into a free
        /// staging slot. False when no slot is free.
        /// </summary>
        public bool TryRead(string path, long offset, int words, out int slot)
        {
            if (_disposed) throw new ObjectDisposedException(nameof(VgPageReader));
            if (words < 0 || words > VgPageLayout.PageWords) throw new ArgumentOutOfRangeException(nameof(words));

            slot = -1;
            if (_free.Count == 0) return false;

            slot = _free.Pop();
            _taken[slot] = true;
            var command = new ReadCommand
            {
                Buffer = (byte*)_staging.GetUnsafePtr() + (long)slot * VgPageLayout.PageWords * 4,
                Offset = offset,
                Size = words * 4L
            };
            _commands[slot] = command;
            _handles[slot] = AsyncReadManager.Read(path, (ReadCommand*)_commands.GetUnsafePtr() + slot, 1);
            _reading[slot] = true;
            Reading++;
            return true;
        }

        /// <summary>
        /// Adds each read that finished since the last poll (done, or failed: a missing file, a short read) to finished.
        /// The slot keeps its words until <see cref="Release"/>.
        /// </summary>
        public void Poll(List<(int Slot, Result Result)> finished)
        {
            for (int slot = 0; slot < SlotCount; slot++)
            {
                if (!_reading[slot]) continue;

                ReadStatus status = _handles[slot].Status;
                if (status == ReadStatus.InProgress) continue;

                finished.Add((slot, status == ReadStatus.Complete ? Result.Done : Result.Failed));
                EndRead(slot);
            }
        }

        /// <summary>Waits for every read in flight (blocking).</summary>
        public void WaitAll()
        {
            for (int slot = 0; slot < SlotCount; slot++)
            {
                if (_reading[slot]) _handles[slot].JobHandle.Complete();
            }
        }

        /// <summary>The first words of a staging slot.</summary>
        public NativeArray<uint> Words(int slot, int words)
        {
            return _staging.GetSubArray(slot * VgPageLayout.PageWords, words);
        }

        /// <summary>Frees a staging slot after its words were used.</summary>
        public void Release(int slot)
        {
            if (!_taken[slot] || _reading[slot]) throw new InvalidOperationException($"Staging slot {slot} is not finished.");

            _taken[slot] = false;
            _free.Push(slot);
        }

        /// <summary>Waits for the reads in flight, then frees the staging memory.</summary>
        public void Dispose()
        {
            if (_disposed) return;

            _disposed = true;
            for (int slot = 0; slot < SlotCount; slot++)
            {
                if (!_reading[slot]) continue;

                _handles[slot].JobHandle.Complete();
                EndRead(slot);
            }
            _staging.Dispose();
            _commands.Dispose();
        }

        private void EndRead(int slot)
        {
            _handles[slot].Dispose();
            _reading[slot] = false;
            Reading--;
        }
    }
}
