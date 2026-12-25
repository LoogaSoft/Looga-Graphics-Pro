using System;
using System.Collections.Generic;
using UnityEngine;
using UnityEngine.Rendering;

namespace LoogaSoft.VirtualGeometry
{
    public sealed partial class VgScene
    {
        // Per-instance material values (LoogaVgInstanceProperties.hlsl), as Unreal per-instance custom data with Nanite.
        // The instance record has no free word, so a side table gives each instance slot its block in a float4 pool. Only
        // the shading of materials with the tag VgInstanceProperties reads them.
        private static readonly int InstancePropertiesId = Shader.PropertyToID("_VgInstanceProperties");
        private static readonly int InstancePropertyPoolId = Shader.PropertyToID("_VgInstancePropertyPool");

        // Two words for each instance slot: the first float4 of the block + 1 (0 = no values) and the float4s for each
        // material slot.
        private uint[] _propertyEntries = Array.Empty<uint>();
        private Vector4[] _propertyPool = Array.Empty<Vector4>();
        private int _propertyPoolUsed;
        // The block of each instance with values: first float4 and length. Free blocks are reused by length.
        private readonly Dictionary<int, (int First, int Length)> _propertyBlocks = new();
        private readonly Dictionary<int, Stack<int>> _freePropertyBlocks = new();
        // One past the largest instance slot with values: the table holds at least these entries.
        private int _propertySlots;
        private bool _propertiesDirty;
        private GraphicsBuffer _propertyEntryBuffer;
        private GraphicsBuffer _propertyPoolBuffer;

        /// <summary>The instances that have per-instance material values.</summary>
        public int InstancePropertyCount => _propertyBlocks.Count;

        #region Instance Properties
        /// <summary>
        /// Gives an instance its per-instance material values: for each material slot of its mesh, valuesPerSlot float4s
        /// in the order of the tag VgInstanceProperties of the slot material. An empty span removes the values, and the
        /// instance draws with its material values again. Shadows do not read the values.
        /// </summary>
        public void SetInstanceProperties(int handle, ReadOnlySpan<Vector4> values, int valuesPerSlot)
        {
            CheckLive(handle);
            if (values.Length == 0)
            {
                ReleaseInstanceProperties(handle);
                return;
            }
            int slots = _instanceMeshes[handle].MaterialCount;
            if (valuesPerSlot <= 0 || values.Length != slots * valuesPerSlot)
            {
                throw new ArgumentException("The values need valuesPerSlot float4s for each material slot of the mesh.");
            }
            for (int index = 0; index < values.Length; index++)
            {
                for (int component = 0; component < 4; component++)
                {
                    if (!float.IsFinite(values[index][component]))
                    {
                        throw new ArgumentException("Instance property values must be finite.");
                    }
                }
            }

            if (!_propertyBlocks.TryGetValue(handle, out (int First, int Length) block) || block.Length != values.Length)
            {
                ReleaseInstanceProperties(handle);
                block = (AllocatePropertyBlock(values.Length), values.Length);
                _propertyBlocks[handle] = block;
            }
            values.CopyTo(new Span<Vector4>(_propertyPool, block.First, block.Length));
            EnsurePropertyEntries(handle + 1);
            _propertyEntries[handle * 2] = (uint)block.First + 1u;
            _propertyEntries[handle * 2 + 1] = (uint)valuesPerSlot;
            _propertySlots = Math.Max(_propertySlots, handle + 1);
            _propertiesDirty = true;
        }

        /// <summary>True when the instance has per-instance material values.</summary>
        public bool HasInstanceProperties(int handle)
        {
            return _propertyBlocks.ContainsKey(handle);
        }

        /// <summary>The per-instance material values of an instance (empty without values). For tests and tools.</summary>
        public ReadOnlySpan<Vector4> GetInstanceProperties(int handle)
        {
            return _propertyBlocks.TryGetValue(handle, out (int First, int Length) block)
                ? new ReadOnlySpan<Vector4>(_propertyPool, block.First, block.Length)
                : ReadOnlySpan<Vector4>.Empty;
        }

        private void ReleaseInstanceProperties(int handle)
        {
            if (!_propertyBlocks.Remove(handle, out (int First, int Length) block)) return;

            if (!_freePropertyBlocks.TryGetValue(block.Length, out Stack<int> free))
            {
                free = new Stack<int>();
                _freePropertyBlocks.Add(block.Length, free);
            }
            free.Push(block.First);
            _propertyEntries[handle * 2] = 0u;
            _propertyEntries[handle * 2 + 1] = 0u;
            _propertiesDirty = true;
        }

        private int AllocatePropertyBlock(int length)
        {
            if (_freePropertyBlocks.TryGetValue(length, out Stack<int> free) && free.Count > 0) return free.Pop();

            int first = _propertyPoolUsed;
            if (first + length > _propertyPool.Length)
            {
                Array.Resize(ref _propertyPool, Math.Max(64, Math.Max(first + length, _propertyPool.Length * 2)));
            }
            _propertyPoolUsed += length;
            return first;
        }

        private void EnsurePropertyEntries(int slots)
        {
            if (_propertyEntries.Length >= slots * 2) return;

            Array.Resize(ref _propertyEntries, Math.Max(slots * 2, Math.Max(256, _propertyEntries.Length * 2)));
        }

        // Main thread, in Flush: the whole tables go up after a change. They hold only the instances with values.
        private void UploadInstanceProperties()
        {
            _propertiesDirty = false;
            int entries = Math.Max(1, _propertySlots);
            int pool = Math.Max(1, _propertyPoolUsed);
            if (_propertyEntryBuffer == null || _propertyEntryBuffer.count < entries)
            {
                int count = Math.Max(entries, Math.Max(64, (_propertyEntryBuffer?.count ?? 0) * 2));
                _propertyEntryBuffer?.Release();
                _propertyEntryBuffer = new GraphicsBuffer(GraphicsBuffer.Target.Structured, count, 8)
                    { name = "Looga VG Instance Properties" };
            }
            if (_propertyPoolBuffer == null || _propertyPoolBuffer.count < pool)
            {
                int count = Math.Max(pool, Math.Max(64, (_propertyPoolBuffer?.count ?? 0) * 2));
                _propertyPoolBuffer?.Release();
                _propertyPoolBuffer = new GraphicsBuffer(GraphicsBuffer.Target.Structured, count, 16)
                    { name = "Looga VG Instance Property Pool" };
            }
            // The whole table goes up: entries past the last instance with values must read 0.
            EnsurePropertyEntries(_propertyEntryBuffer.count);
            _propertyEntryBuffer.SetData(_propertyEntries, 0, 0, _propertyEntryBuffer.count * 2);
            if (_propertyPoolUsed > 0)
            {
                _propertyPoolBuffer.SetData(_propertyPool, 0, 0, _propertyPoolUsed);
            }
        }

        // Without values, the table holds zero entries only, so every instance keeps its material values.
        private void EnsurePropertyBuffers()
        {
            if (_propertiesDirty || _propertyEntryBuffer == null)
            {
                UploadInstanceProperties();
            }
        }

        private void BindInstanceProperties(CommandBuffer cmd)
        {
            EnsurePropertyBuffers();
            cmd.SetGlobalBuffer(InstancePropertiesId, _propertyEntryBuffer);
            cmd.SetGlobalBuffer(InstancePropertyPoolId, _propertyPoolBuffer);
        }

        private void BindInstanceProperties(RasterCommandBuffer cmd)
        {
            EnsurePropertyBuffers();
            cmd.SetGlobalBuffer(InstancePropertiesId, _propertyEntryBuffer);
            cmd.SetGlobalBuffer(InstancePropertyPoolId, _propertyPoolBuffer);
        }

        private void ReleasePropertyBuffers()
        {
            _propertyEntryBuffer?.Release();
            _propertyPoolBuffer?.Release();
            _propertyEntryBuffer = null;
            _propertyPoolBuffer = null;
        }
        #endregion
    }
}
