using System;
using System.Collections.Generic;

namespace LoogaSoft.VirtualGeometry
{
    /// <summary>
    /// Allocates ranges of a buffer (first fit). Free ranges are sorted by offset and join their neighbors, so the
    /// free space does not split into small ranges when meshes come and go.
    /// </summary>
    internal sealed class VgRangeAllocator
    {
        // Free ranges (offset, count), sorted by offset, never adjacent.
        private readonly List<(int Offset, int Count)> _free = new();

        public VgRangeAllocator(int capacity)
        {
            Grow(capacity);
        }

        /// <summary>The size of the buffer.</summary>
        public int Capacity { get; private set; }

        /// <summary>The allocated size.</summary>
        public int Used { get; private set; }

        /// <summary>The number of free ranges.</summary>
        public int FreeRangeCount => _free.Count;

        /// <summary>The end of the last allocated range (0 when nothing is allocated).</summary>
        public int UsedEnd => _free.Count > 0 && _free[^1].Offset + _free[^1].Count == Capacity ? _free[^1].Offset :
            Capacity;

        /// <summary>Allocates a range of the given size. False when no free range is large enough.</summary>
        public bool TryAllocate(int count, out int offset)
        {
            if (count <= 0) throw new ArgumentOutOfRangeException(nameof(count));

            for (int index = 0; index < _free.Count; index++)
            {
                (int freeOffset, int freeCount) = _free[index];
                if (freeCount < count) continue;

                offset = freeOffset;
                if (freeCount == count)
                {
                    _free.RemoveAt(index);
                }
                else
                {
                    _free[index] = (freeOffset + count, freeCount - count);
                }
                Used += count;
                return true;
            }
            offset = -1;
            return false;
        }

        /// <summary>Returns a range. It joins the free ranges next to it.</summary>
        public void Free(int offset, int count)
        {
            if (count <= 0 || offset < 0 || offset + count > Capacity)
            {
                throw new ArgumentOutOfRangeException(nameof(offset));
            }

            int index = 0;
            while (index < _free.Count && _free[index].Offset < offset)
            {
                index++;
            }
            if (index > 0 && _free[index - 1].Offset + _free[index - 1].Count > offset ||
                index < _free.Count && offset + count > _free[index].Offset)
            {
                throw new InvalidOperationException("The range is not allocated.");
            }

            bool joinsPrevious = index > 0 && _free[index - 1].Offset + _free[index - 1].Count == offset;
            bool joinsNext = index < _free.Count && offset + count == _free[index].Offset;
            if (joinsPrevious && joinsNext)
            {
                _free[index - 1] = (_free[index - 1].Offset, _free[index - 1].Count + count + _free[index].Count);
                _free.RemoveAt(index);
            }
            else if (joinsPrevious)
            {
                _free[index - 1] = (_free[index - 1].Offset, _free[index - 1].Count + count);
            }
            else if (joinsNext)
            {
                _free[index] = (offset, count + _free[index].Count);
            }
            else
            {
                _free.Insert(index, (offset, count));
            }
            Used -= count;
        }

        /// <summary>Makes the buffer smaller. The removed space must be free (at or after <see cref="UsedEnd"/>).</summary>
        public void Shrink(int capacity)
        {
            if (capacity >= Capacity) return;
            if (capacity < UsedEnd) throw new InvalidOperationException("The removed space is not free.");

            // The last free range ends at the capacity and starts at UsedEnd, which is at most the new capacity.
            int tail = _free[^1].Offset;
            if (tail == capacity)
            {
                _free.RemoveAt(_free.Count - 1);
            }
            else
            {
                _free[^1] = (tail, capacity - tail);
            }
            Capacity = capacity;
        }

        /// <summary>Makes the buffer larger. The new space is free.</summary>
        public void Grow(int capacity)
        {
            if (capacity <= Capacity) return;

            int added = capacity - Capacity;
            if (_free.Count > 0 && _free[^1].Offset + _free[^1].Count == Capacity)
            {
                _free[^1] = (_free[^1].Offset, _free[^1].Count + added);
            }
            else
            {
                _free.Add((Capacity, added));
            }
            Capacity = capacity;
        }
    }
}
