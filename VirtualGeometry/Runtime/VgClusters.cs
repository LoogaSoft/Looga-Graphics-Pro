using System;
using System.Collections;
using System.Collections.Generic;
using System.Runtime.CompilerServices;
using LoogaSoft.NativeMemory;
using Unity.Collections.LowLevel.Unsafe;

namespace LoogaSoft.VirtualGeometry
{
    /// <summary>
    /// The cluster records of a mesh outside the script heap, as <see cref="VgWords"/> for its streams. A detailed mesh has
    /// 8 MB of records.
    /// </summary>
    /// <remarks>
    /// The memory is free when the garbage collector removes the object, or after <see cref="Dispose"/>. Keep a reference to
    /// the object while its span, pointer or a reference to a record is in use.
    /// </remarks>
    public sealed unsafe class VgClusters : IReadOnlyList<VgCluster>, IDisposable
    {
        private VgCluster* _records;
        private int _length;

        /// <summary>The number of clusters.</summary>
        public int Length => _length;

        /// <summary>Makes empty records.</summary>
        public VgClusters(int length)
        {
            if (length < 0) throw new ArgumentOutOfRangeException(nameof(length));

            _length = length;
            if (length == 0) return;

            long bytes = length * (long)sizeof(VgCluster);
            _records = (VgCluster*)LoogaMemory.Allocate(bytes, "VG clusters");
            UnsafeUtility.MemClear(_records, bytes);
        }

        /// <summary>Makes a copy of the records.</summary>
        public VgClusters(ReadOnlySpan<VgCluster> records) : this(records.Length)
        {
            records.CopyTo(AsSpan());
        }

        ~VgClusters()
        {
            Free();
        }

        /// <summary>The record at an index, by reference.</summary>
        public ref VgCluster this[int index]
        {
            [MethodImpl(MethodImplOptions.AggressiveInlining)]
            get
            {
                if ((uint)index >= (uint)_length) ThrowOutOfRange(index);
                return ref _records[index];
            }
        }

        int IReadOnlyCollection<VgCluster>.Count => _length;

        VgCluster IReadOnlyList<VgCluster>.this[int index] => this[index];

        /// <summary>Copies the records of an array.</summary>
        public static implicit operator VgClusters(VgCluster[] records)
        {
            return records == null ? null : new VgClusters(records.AsSpan());
        }

        /// <summary>All records as a span.</summary>
        public Span<VgCluster> AsSpan()
        {
            return new Span<VgCluster>(_records, _length);
        }

        /// <summary>The first record, for a fixed statement.</summary>
        public ref VgCluster GetPinnableReference()
        {
            return ref *_records;
        }

        public Enumerator GetEnumerator()
        {
            return new Enumerator(this);
        }

        IEnumerator<VgCluster> IEnumerable<VgCluster>.GetEnumerator()
        {
            return GetEnumerator();
        }

        IEnumerator IEnumerable.GetEnumerator()
        {
            return GetEnumerator();
        }

        /// <summary>Frees the memory now. The object then has no records.</summary>
        public void Dispose()
        {
            Free();
            GC.SuppressFinalize(this);
        }

        private void Free()
        {
            VgCluster* records = _records;
            _records = null;
            _length = 0;
            LoogaMemory.Free(records);
        }

        private void ThrowOutOfRange(int index)
        {
            throw new IndexOutOfRangeException($"Cluster {index} is outside the {_length} clusters.");
        }

        /// <summary>Goes through the records without garbage.</summary>
        public struct Enumerator : IEnumerator<VgCluster>
        {
            private readonly VgClusters _clusters;
            private int _index;

            public VgCluster Current => _clusters[_index];

            object IEnumerator.Current => Current;

            internal Enumerator(VgClusters clusters)
            {
                _clusters = clusters;
                _index = -1;
            }

            public bool MoveNext()
            {
                return ++_index < _clusters.Length;
            }

            public void Reset()
            {
                _index = -1;
            }

            public void Dispose()
            {
            }
        }
    }
}
