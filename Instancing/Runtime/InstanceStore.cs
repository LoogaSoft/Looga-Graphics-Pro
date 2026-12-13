using System;
using System.Collections.Generic;
using UnityEngine;
using UnityEngine.Rendering;

namespace LoogaSoft.Instancing
{
    /// <summary>The owner of a block pair in the <see cref="InstanceStore"/>.</summary>
    internal interface IInstanceStoreOwner
    {
        /// <summary>
        /// The store replaced its buffers and may have moved the blocks of this owner. The owner binds
        /// <see cref="InstanceStore.Data"/> and <see cref="InstanceStore.SlotStates"/> again with the new offsets.
        /// </summary>
        void Relocated(int data, int slots);
    }

    /// <summary>
    /// The shared GPU storage of GPU-resident populations, as the Unreal GPU Scene: one raw data buffer and one slot state
    /// buffer, each with a block allocator. A population keeps its data block (matrices, appearance, wind and crowns) and
    /// its slot states in them, so other systems (virtual geometry) read every GPU-resident instance with one binding.
    /// </summary>
    /// <remarks>
    /// A buffer grows by a quarter: a compute pass copies the old contents to the same offsets. When the free space is
    /// larger than a quarter of the live blocks and no block is in transit, <see cref="TryCompact"/> packs the blocks into
    /// smaller buffers. After both, each owner binds the new buffers (<see cref="IInstanceStoreOwner.Relocated"/>). The
    /// buffers are released when the last block is freed.
    /// </remarks>
    internal static class InstanceStore
    {
        /// <summary>Data blocks start at multiples of this many words (256 bytes), so 16-byte loads stay aligned.</summary>
        internal const int DataAlignment = 64;

        /// <summary>Slot blocks start at multiples of this many slots.</summary>
        internal const int SlotAlignment = 64;

        private const int MinimumDataWords = 1 << 20;
        private const int MinimumSlots = 1 << 16;
        // A raw view addresses at most 2^27 elements on D3D12 (512 MB of words).
        private const int MaximumDataWords = 1 << 27;
        // Seconds after a growth or a compaction before the next compaction: streaming adds blocks in bursts. Real time,
        // because the frame count does not advance in edit mode.
        private const float CompactionDelaySeconds = 5f;

        private sealed class Entry
        {
            internal int Data;
            internal int DataWords;
            internal int Slots;
            internal int SlotCount;
        }

        private static readonly BlockAllocator s_data = new();
        private static readonly BlockAllocator s_slots = new();
        private static readonly Dictionary<IInstanceStoreOwner, Entry> s_owners = new();
        private static readonly List<KeyValuePair<IInstanceStoreOwner, Entry>> s_order = new();
        private static GraphicsBuffer s_dataBuffer;
        private static GraphicsBuffer s_slotBuffer;
        private static ComputeShader s_copyShader;
        private static int s_copyWordsKernel = -1;
        private static int s_copySlotsKernel = -1;
        private static float s_lastChangeTime = float.MinValue;

        /// <summary>The data words of all blocks. Null while no block is allocated.</summary>
        internal static GraphicsBuffer Data => s_dataBuffer;

        /// <summary>The slot states (two words per slot) of all blocks. Null while no block is allocated.</summary>
        internal static GraphicsBuffer SlotStates => s_slotBuffer;

        /// <summary>The allocated bytes of both buffers.</summary>
        internal static long Bytes => (s_dataBuffer == null ? 0 : s_dataBuffer.count * 4L) +
            (s_slotBuffer == null ? 0 : s_slotBuffer.count * 8L);

        /// <summary>The bytes of the live blocks.</summary>
        internal static long UsedBytes => s_data.Used * 4L + s_slots.Used * 8L;

        /// <summary>The compactions since the start (diagnostics and tests).</summary>
        internal static int Compactions { get; private set; }

        /// <summary>
        /// Allocates a data block and a slot block for an owner and returns their first word and first slot. An owner
        /// holds one pair at a time.
        /// </summary>
        internal static void Allocate(IInstanceStoreOwner owner, int dataWords, int slotCount, out int data, out int slots)
        {
            if (owner == null) throw new ArgumentNullException(nameof(owner));
            if (s_owners.ContainsKey(owner)) throw new InvalidOperationException("The owner already holds store blocks.");
            data = AllocateBlock(s_data, ref s_dataBuffer, dataWords, MinimumDataWords, DataAlignment, true);
            slots = AllocateBlock(s_slots, ref s_slotBuffer, slotCount, MinimumSlots, SlotAlignment, false);
            s_owners.Add(owner, new Entry { Data = data, DataWords = dataWords, Slots = slots, SlotCount = slotCount });
        }

        /// <summary>
        /// Takes the blocks from their owner without freeing them, for a copy from the old blocks (a rebuild). Free them
        /// with <see cref="Free(int, int, int, int)"/>. Compaction waits until no block is without an owner.
        /// </summary>
        internal static void Release(IInstanceStoreOwner owner)
        {
            s_owners.Remove(owner);
        }

        /// <summary>Frees the blocks of an owner.</summary>
        internal static void Free(IInstanceStoreOwner owner)
        {
            if (!s_owners.TryGetValue(owner, out Entry entry)) return;
            s_owners.Remove(owner);
            Free(entry.Data, entry.DataWords, entry.Slots, entry.SlotCount);
        }

        /// <summary>Frees blocks that <see cref="Release"/> took from their owner.</summary>
        internal static void Free(int data, int dataWords, int slots, int slotCount)
        {
            s_data.Free(data, Align(dataWords, DataAlignment));
            s_slots.Free(slots, Align(slotCount, SlotAlignment));
            if (s_data.Used > 0 || s_slots.Used > 0) return;
            s_dataBuffer?.Dispose();
            s_slotBuffer?.Dispose();
            s_dataBuffer = null;
            s_slotBuffer = null;
            s_data.Reset();
            s_slots.Reset();
        }

        /// <summary>
        /// Packs the blocks into smaller buffers when the free space is larger than a quarter of the live blocks, no block
        /// is without an owner and no growth or compaction ran in the last seconds. Call it outside BRG culling.
        /// </summary>
        /// <returns>True when the store was compacted.</returns>
        internal static bool TryCompact(bool force = false)
        {
            if (s_dataBuffer == null) return false;
            if (!force && Time.realtimeSinceStartup - s_lastChangeTime < CompactionDelaySeconds) return false;
            long freeData = s_data.Capacity - s_data.Used;
            long freeSlots = s_slots.Capacity - s_slots.Used;
            if (!force && freeData <= Math.Max(MinimumDataWords, s_data.Used / 4) &&
                freeSlots <= Math.Max(MinimumSlots, s_slots.Used / 4)) return false;
            long ownedData = 0;
            long ownedSlots = 0;
            foreach (Entry entry in s_owners.Values)
            {
                ownedData += Align(entry.DataWords, DataAlignment);
                ownedSlots += Align(entry.SlotCount, SlotAlignment);
            }
            // A rebuild holds blocks without an owner for its copy.
            if (ownedData != s_data.Used || ownedSlots != s_slots.Used) return false;

            s_order.Clear();
            s_order.AddRange(s_owners);
            s_order.Sort((a, b) => a.Value.Data.CompareTo(b.Value.Data));
            // A sixteenth of headroom: a growth after a compaction copies the whole store, but it is rare.
            int dataCapacity = Round(s_data.Used + s_data.Used / 16, MinimumDataWords);
            int slotCapacity = Round(s_slots.Used + s_slots.Used / 16, MinimumSlots);
            var data = new GraphicsBuffer(GraphicsBuffer.Target.Raw, dataCapacity, 4) { name = "Looga Instance Store Data" };
            var slots = new GraphicsBuffer(GraphicsBuffer.Target.Structured, slotCapacity, 8)
                { name = "Looga Instance Store Slot States" };
            s_data.Reset();
            s_slots.Reset();
            s_data.Grow(dataCapacity);
            s_slots.Grow(slotCapacity);
            var cmd = new CommandBuffer { name = "Looga Instances.Compact Store" };
            try
            {
                foreach (KeyValuePair<IInstanceStoreOwner, Entry> pair in s_order)
                {
                    Entry entry = pair.Value;
                    int newData = s_data.Allocate(Align(entry.DataWords, DataAlignment));
                    int newSlots = s_slots.Allocate(Align(entry.SlotCount, SlotAlignment));
                    RecordCopy(cmd, s_dataBuffer, data, entry.Data, newData, Align(entry.DataWords, DataAlignment), true);
                    RecordCopy(cmd, s_slotBuffer, slots, entry.Slots, newSlots, Align(entry.SlotCount, SlotAlignment),
                        false);
                    entry.Data = newData;
                    entry.Slots = newSlots;
                }
                Graphics.ExecuteCommandBuffer(cmd);
            }
            finally
            {
                cmd.Release();
            }
            s_dataBuffer.Dispose();
            s_slotBuffer.Dispose();
            s_dataBuffer = data;
            s_slotBuffer = slots;
            s_lastChangeTime = Time.realtimeSinceStartup;
            Compactions++;
            NotifyOwners();
            return true;
        }

        private static int AllocateBlock(BlockAllocator allocator, ref GraphicsBuffer buffer, int count, int minimum,
            int alignment, bool data)
        {
            int offset = allocator.Allocate(Align(count, alignment));
            if (offset >= 0) return offset;

            Grow(ref buffer, allocator, count, minimum, alignment, data);
            return allocator.Allocate(Align(count, alignment));
        }

        // Grows a buffer so that a block of need elements fits, copies the old contents to the same offsets and lets the
        // owners bind the new buffer. The old buffer is released after the copy (Unity defers the native release until
        // the GPU is done).
        private static void Grow(ref GraphicsBuffer buffer, BlockAllocator allocator, int need, int minimum,
            int alignment, bool data)
        {
            // Growth by a quarter (at least the new block) in steps of the minimum size: doubling left about half of the
            // buffer empty at the Kubera World detail counts. A growth copies the whole buffer once.
            long target = (long)allocator.Capacity + Math.Max(Align(need, alignment), allocator.Capacity / 4);
            int capacity = Round(target, minimum);
            if (data && capacity > MaximumDataWords)
            {
                throw new InvalidOperationException("The instance store would exceed the largest raw buffer view.");
            }
            GraphicsBuffer old = buffer;
            buffer = data ? new GraphicsBuffer(GraphicsBuffer.Target.Raw, capacity, 4)
                : new GraphicsBuffer(GraphicsBuffer.Target.Structured, capacity, 8);
            buffer.name = data ? "Looga Instance Store Data" : "Looga Instance Store Slot States";
            if (old != null)
            {
                var cmd = new CommandBuffer { name = "Looga Instances.Grow Store" };
                try
                {
                    RecordCopy(cmd, old, buffer, 0, 0, allocator.Capacity, data);
                    Graphics.ExecuteCommandBuffer(cmd);
                }
                finally
                {
                    cmd.Release();
                }
                old.Dispose();
            }
            allocator.Grow(capacity);
            s_lastChangeTime = Time.realtimeSinceStartup;
            if (old != null) NotifyOwners();
        }

        private static void NotifyOwners()
        {
            s_order.Clear();
            s_order.AddRange(s_owners);
            foreach (KeyValuePair<IInstanceStoreOwner, Entry> pair in s_order)
            {
                pair.Key.Relocated(pair.Value.Data, pair.Value.Slots);
            }
        }

        // Copies count elements (words or slot states) from one offset to another. The word kernel copies 16 bytes for
        // each thread; the block alignment keeps word counts and offsets multiples of four.
        private static void RecordCopy(CommandBuffer cmd, GraphicsBuffer source, GraphicsBuffer destination, int from,
            int to, int count, bool data)
        {
            if (count <= 0) return;
            if (s_copyShader == null)
            {
                s_copyShader = Resources.Load<ComputeShader>("LoogaInstanceWrite");
                s_copyWordsKernel = s_copyShader.FindKernel("CopyStoreWords");
                s_copySlotsKernel = s_copyShader.FindKernel("CopyStoreSlots");
            }
            int kernel = data ? s_copyWordsKernel : s_copySlotsKernel;
            int scale = data ? 4 : 1;
            cmd.SetComputeIntParam(s_copyShader, "_CopyCount", count / scale);
            cmd.SetComputeIntParam(s_copyShader, "_CopySourceOffset", from / scale);
            cmd.SetComputeIntParam(s_copyShader, "_CopyDestinationOffset", to / scale);
            cmd.SetComputeBufferParam(s_copyShader, kernel, data ? "_CopySource" : "_CopySlotSource", source);
            cmd.SetComputeBufferParam(s_copyShader, kernel, data ? "_CopyDestination" : "_CopySlotDestination",
                destination);
            InstanceRenderer.DispatchSlots(cmd, s_copyShader, kernel, count / scale);
        }

        private static int Align(int value, int alignment)
        {
            return (value + alignment - 1) / alignment * alignment;
        }

        private static int Round(long value, int step)
        {
            return (int)Math.Min(int.MaxValue / 2, Math.Max(step, (value + step - 1) / step * step));
        }

        // First-fit allocation over a sorted free list. Freed blocks merge with their neighbors.
        private sealed class BlockAllocator
        {
            private readonly List<Vector2Int> _free = new();

            internal int Capacity { get; private set; }
            internal int Used { get; private set; }

            internal int Allocate(int count)
            {
                for (int i = 0; i < _free.Count; i++)
                {
                    Vector2Int block = _free[i];
                    if (block.y < count) continue;

                    if (block.y == count) _free.RemoveAt(i);
                    else _free[i] = new Vector2Int(block.x + count, block.y - count);
                    Used += count;
                    return block.x;
                }
                return -1;
            }

            internal void Free(int offset, int count)
            {
                Used -= count;
                int index = 0;
                while (index < _free.Count && _free[index].x < offset) index++;
                _free.Insert(index, new Vector2Int(offset, count));
                Merge(index);
                if (index > 0) Merge(index - 1);
            }

            // Adds the space between the old and the new capacity as free space.
            internal void Grow(int capacity)
            {
                int added = capacity - Capacity;
                int previous = Capacity;
                Capacity = capacity;
                Used += added;
                Free(previous, added);
            }

            internal void Reset()
            {
                _free.Clear();
                Capacity = 0;
                Used = 0;
            }

            private void Merge(int index)
            {
                if (index + 1 >= _free.Count) return;
                Vector2Int a = _free[index];
                Vector2Int b = _free[index + 1];
                if (a.x + a.y != b.x) return;
                _free[index] = new Vector2Int(a.x, a.y + b.y);
                _free.RemoveAt(index + 1);
            }
        }
    }
}
