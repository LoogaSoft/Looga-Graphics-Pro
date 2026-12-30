using System;
using System.Collections.Generic;

namespace LoogaSoft.NativeMemory
{
    /// <summary>
    /// A list outside the script heap, for data that can have more than 1 MB. It works as <see cref="List{T}"/> for unmanaged
    /// values. See <see cref="LoogaArray{T}"/> for the rules of its memory.
    /// </summary>
    public sealed class LoogaList<T> : IDisposable where T : unmanaged
    {
        private const int MinimumCapacity = 16;

        private readonly LoogaArray<T> _values;
        private int _count;

        /// <summary>The number of values.</summary>
        public int Count => _count;

        /// <summary>Makes an empty list.</summary>
        /// <param name="owner">A short name of the tool and the data, for reports (<see cref="LoogaMemory.Allocate"/>).</param>
        public LoogaList(string owner)
        {
            _values = new LoogaArray<T>(owner);
        }

        /// <summary>The value at an index.</summary>
        public T this[int index]
        {
            get
            {
                if ((uint)index >= (uint)_count) ThrowOutOfRange(index);
                return _values[index];
            }
            set
            {
                if ((uint)index >= (uint)_count) ThrowOutOfRange(index);
                _values[index] = value;
            }
        }

        /// <summary>Adds a value to the end.</summary>
        public void Add(T value)
        {
            if (_count == _values.Length) _values.Resize(Math.Max(MinimumCapacity, checked(_count * 2)));
            _values[_count++] = value;
        }

        /// <summary>Removes the last value.</summary>
        public void RemoveLast()
        {
            if (_count == 0) ThrowOutOfRange(0);
            _count--;
        }

        /// <summary>Removes values from the start. The other values keep their order.</summary>
        public void RemoveFirst(int count)
        {
            if ((uint)count > (uint)_count) ThrowOutOfRange(count);
            AsSpan().Slice(count).CopyTo(_values.AsSpan());
            _count -= count;
        }

        /// <summary>Removes all values. The memory stays for the next values.</summary>
        public void Clear()
        {
            _count = 0;
        }

        /// <summary>All values as a span. It is valid until the next change of the list.</summary>
        public Span<T> AsSpan()
        {
            return _values.AsSpan().Slice(0, _count);
        }

        /// <summary>Adds all values to a script list.</summary>
        public void AddTo(List<T> list)
        {
            int count = list.Count + _count;
            if (list.Capacity < count) list.Capacity = Math.Max(count, list.Capacity * 2);
            foreach (T value in AsSpan())
            {
                list.Add(value);
            }
        }

        /// <summary>Frees the memory now. The list then has no values.</summary>
        public void Dispose()
        {
            _count = 0;
            _values.Dispose();
        }

        private void ThrowOutOfRange(int index)
        {
            throw new ArgumentOutOfRangeException(nameof(index), $"{index} is outside the {_count} values.");
        }
    }
}
