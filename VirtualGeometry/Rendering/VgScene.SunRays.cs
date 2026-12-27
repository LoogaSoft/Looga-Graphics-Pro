using UnityEngine;

namespace LoogaSoft.VirtualGeometry
{
    // What the ray data of the sun shadows (Looga Sun Rays) reads.
    public sealed partial class VgScene
    {
        /// <summary>Changes with each instance or range that comes, goes or moves.</summary>
        internal int GeometryVersion { get; private set; }

        /// <summary>The range slots on the GPU, used and free.</summary>
        internal int RangeSlotLength => _rangeOfSlotBuffer != null ? Mathf.Min(_rangeOfSlot.Length, _rangeOfSlotBuffer.count) : 0;

        /// <summary>True when the instance records are on the GPU.</summary>
        internal bool HasInstanceRecords => _instances != null && _meshTable != null;

        /// <summary>The CPU data of the mesh in a slot of the mesh table, or null.</summary>
        internal VgMeshData GetMeshSource(int slot)
        {
            return _meshSlots[slot]?.Source;
        }
    }
}
