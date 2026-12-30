using System;
using System.Runtime.CompilerServices;
using Unity.Collections;
using Unity.Collections.LowLevel.Unsafe;

namespace LoogaSoft.NativeMemory
{
    /// <summary>
    /// An array outside the script heap that can grow, for data that can have more than 1 MB, for example lists with one
    /// value for each instance of a world.
    /// </summary>
    /// <remarks>
    /// Call <see cref="Dispose"/> when the owner closes. The garbage collector also frees the memory, but late. Keep a
    /// reference to the object while its span or pointer is in use. <see cref="Resize"/> moves the values.
    /// </remarks>
    public sealed unsafe class LoogaArray<T> : IDisposable where T : unmanaged
    {
        private readonly string _owner;
        private T* _values;
        private int _length;

        /// <summary>The number of values.</summary>
        public int Length => _length;

        /// <summary>Makes an array without values.</summary>
        /// <param name="owner">A short name of the tool and the data, for reports (<see cref="LoogaMemory.Allocate"/>).</param>
        public LoogaArray(string owner)
        {
            _owner = owner;
        }

        ~LoogaArray()
        {
            Free();
        }

        /// <summary>The value at an index.</summary>
        public T this[int index]
        {
            [MethodImpl(MethodImplOptions.AggressiveInlining)]
            get
            {
                if ((uint)index >= (uint)_length) ThrowOutOfRange(index);
                return _values[index];
            }
            [MethodImpl(MethodImplOptions.AggressiveInlining)]
            set
            {
                if ((uint)index >= (uint)_length) ThrowOutOfRange(index);
                _values[index] = value;
            }
        }

        /// <summary>Sets the number of values. The first values stay, and the new values are zero.</summary>
        public void Resize(int length)
        {
            if (length < 0) throw new ArgumentOutOfRangeException(nameof(length));
            if (length == _length) return;

            T* values = null;
            if (length > 0)
            {
                long size = sizeof(T);
                values = (T*)LoogaMemory.Allocate(length * size, _owner);
                int kept = Math.Min(length, _length);
                if (kept > 0) UnsafeUtility.MemCpy(values, _values, kept * size);
                UnsafeUtility.MemClear(values + kept, (length - kept) * size);
            }
            Free();
            _values = values;
            _length = length;
        }

        /// <summary>All values as a span.</summary>
        public Span<T> AsSpan()
        {
            return new Span<T>(_values, _length);
        }

        /// <summary>All values as a native array, for graphics buffers. Do not dispose the array.</summary>
        public NativeArray<T> AsNativeArray()
        {
            NativeArray<T> array = NativeArrayUnsafeUtility.ConvertExistingDataToNativeArray<T>(_values, _length, Allocator.None);
#if ENABLE_UNITY_COLLECTIONS_CHECKS
            NativeArrayUnsafeUtility.SetAtomicSafetyHandle(ref array, AtomicSafetyHandle.GetTempUnsafePtrSliceHandle());
#endif
            return array;
        }

        /// <summary>The first value, for a fixed statement.</summary>
        public ref T GetPinnableReference()
        {
            return ref *_values;
        }

        /// <summary>Frees the memory now. The array then has no values.</summary>
        public void Dispose()
        {
            Free();
            GC.SuppressFinalize(this);
        }

        private void Free()
        {
            T* values = _values;
            _values = null;
            _length = 0;
            LoogaMemory.Free(values);
        }

        private void ThrowOutOfRange(int index)
        {
            throw new IndexOutOfRangeException($"Index {index} is outside the {_length} values.");
        }
    }
}
