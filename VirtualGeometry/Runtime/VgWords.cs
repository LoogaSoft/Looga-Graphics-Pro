using System;
using System.Collections;
using System.Collections.Generic;
using System.Runtime.CompilerServices;
using Unity.Collections;
using Unity.Collections.LowLevel.Unsafe;

namespace LoogaSoft.VirtualGeometry
{
    /// <summary>
    /// A block of 32-bit words outside the script heap, for data that can have many megabytes. The script heap of Unity never
    /// moves objects and never gives memory back, so large arrays there leave gaps and the heap grows.
    /// </summary>
    /// <remarks>
    /// The memory is free when the garbage collector removes the object, or after <see cref="Dispose"/>. Keep a reference to
    /// the object while its span, native array or pointer is in use.
    /// </remarks>
    public sealed unsafe class VgWords : IReadOnlyList<uint>, IDisposable
    {
        private const int Alignment = 16;

        /// <summary>A block without words. Shared, so do not dispose it.</summary>
        public static readonly VgWords Empty = new(0);

        private uint* _words;
        private int _length;

        /// <summary>The number of words.</summary>
        public int Length => _length;

        /// <summary>Makes a block of words with the value 0.</summary>
        public VgWords(int length) : this(length, NativeArrayOptions.ClearMemory)
        {
        }

        /// <summary>Makes a block of words. Words without clear have any value until the first write.</summary>
        public VgWords(int length, NativeArrayOptions options)
        {
            if (length < 0) throw new ArgumentOutOfRangeException(nameof(length));

            _length = length;
            if (length == 0) return;

            long bytes = length * (long)sizeof(uint);
            _words = (uint*)UnsafeUtility.Malloc(bytes, Alignment, Allocator.Persistent);
            if (options == NativeArrayOptions.ClearMemory) UnsafeUtility.MemClear(_words, bytes);
        }

        /// <summary>Makes a block with a copy of the words.</summary>
        public VgWords(ReadOnlySpan<uint> words) : this(words.Length, NativeArrayOptions.UninitializedMemory)
        {
            words.CopyTo(AsSpan());
        }

        ~VgWords()
        {
            Free();
        }

        /// <summary>The word at an index.</summary>
        public uint this[long index]
        {
            [MethodImpl(MethodImplOptions.AggressiveInlining)]
            get
            {
                if ((ulong)index >= (ulong)_length) ThrowOutOfRange(index);
                return _words[index];
            }
            [MethodImpl(MethodImplOptions.AggressiveInlining)]
            set
            {
                if ((ulong)index >= (ulong)_length) ThrowOutOfRange(index);
                _words[index] = value;
            }
        }

        int IReadOnlyCollection<uint>.Count => Length;

        uint IReadOnlyList<uint>.this[int index] => this[index];

        /// <summary>Copies the words of an array.</summary>
        public static implicit operator VgWords(uint[] words)
        {
            return words == null ? null : new VgWords(words.AsSpan());
        }

        /// <summary>Reads a value of 0 to 32 bits at a bit position, and moves the position behind the value.</summary>
        public uint ReadBits(ref long bit, int count)
        {
            if (count == 0) return 0;

            long word = bit >> 5;
            int shift = (int)(bit & 31);
            long last = shift + count > 32 ? word + 1 : word;
            if (word < 0 || last >= _length) ThrowOutOfRange(last);

            ulong value = _words[word] >> shift;
            if (last > word) value |= (ulong)_words[last] << (32 - shift);
            bit += count;
            return (uint)(value & ((1UL << count) - 1));
        }

        /// <summary>All words as a span.</summary>
        public Span<uint> AsSpan()
        {
            return new Span<uint>(_words, Length);
        }

        /// <summary>The words from a start index as a span.</summary>
        public Span<uint> AsSpan(long start, int count)
        {
            if (start < 0 || count < 0 || start + count > Length) ThrowOutOfRange(start);
            return new Span<uint>(_words + start, count);
        }

        /// <summary>All words as a native array, for graphics buffers. Do not dispose the array.</summary>
        public NativeArray<uint> AsNativeArray()
        {
            NativeArray<uint> array =
                NativeArrayUnsafeUtility.ConvertExistingDataToNativeArray<uint>(_words, Length, Allocator.None);
#if ENABLE_UNITY_COLLECTIONS_CHECKS
            NativeArrayUnsafeUtility.SetAtomicSafetyHandle(ref array, AtomicSafetyHandle.GetTempUnsafePtrSliceHandle());
#endif
            return array;
        }

        /// <summary>The first word, for a fixed statement.</summary>
        public ref uint GetPinnableReference()
        {
            return ref *_words;
        }

        public IEnumerator<uint> GetEnumerator()
        {
            for (int index = 0; index < Length; index++)
            {
                yield return this[index];
            }
        }

        IEnumerator IEnumerable.GetEnumerator()
        {
            return GetEnumerator();
        }

        /// <summary>Frees the memory now. The block then has no words.</summary>
        public void Dispose()
        {
            Free();
            GC.SuppressFinalize(this);
        }

        private void Free()
        {
            if (_words != null) UnsafeUtility.Free(_words, Allocator.Persistent);
            _words = null;
            _length = 0;
        }

        private void ThrowOutOfRange(long index)
        {
            throw new IndexOutOfRangeException($"Word {index} is outside the {Length} words.");
        }
    }
}
