using System;
using System.Collections.Generic;
using Unity.Collections;
using UnityEngine;
using UnityEngine.Rendering;

namespace LoogaSoft.Instancing
{
    public sealed partial class InstanceRenderer
    {
        /// <summary>
        /// Sets the effector values of a live instance. The values replace the earlier effector values of the instance.
        /// An empty list returns the instance to the material values. Stale or foreign handles return false.
        /// </summary>
        /// <remarks>
        /// A part material must mark each property with [LoogaEffectorTarget], else the call throws. The first value of a
        /// new property rebuilds the batches of the prototype, so set values in the same frame as the placements.
        /// </remarks>
        public bool SetEffectorValues(InstanceHandle handle, ReadOnlySpan<InstanceEffectorValue> values)
        {
            CheckDisposed();
            CheckCpuStorage();
            if (!TryResolve(handle, out Population population)) return false;

            population.ValidateEffector(values);
            population.SetEffector(handle.Slot, values);
            SetVirtualGeometryEffectors(population, handle.Slot);
            return true;
        }

        // Test access: the float offset of the values of one property in the population buffer, and the capacity.
        internal bool TryGetEffectorLayout(int prototype, int propertyId, out int offset, out int capacity)
        {
            offset = -1;
            capacity = 0;
            if (prototype < 0 || prototype >= _populations.Count) return false;

            return _populations[prototype].TryGetEffectorLayout(propertyId, out offset, out capacity);
        }

        // Test access: the float offset of the values of one property for one part of the prototype.
        internal bool TryGetEffectorLayout(int prototype, int part, int propertyId, out int offset)
        {
            offset = -1;
            if (prototype < 0 || prototype >= _populations.Count) return false;

            return _populations[prototype].TryGetEffectorLayout(part, propertyId, out offset);
        }

        // Reused by SetVirtualGeometryEffectors for the values of one instance.
        private readonly List<Vector4> _virtualGeometryEffectors = new();
        // The property IDs and types of the tag VgInstanceProperties of each shader.
        private static readonly Dictionary<Shader, (int[] Ids, ShaderPropertyType[] Types)> s_InstanceProperties = new();
        private const string InstancePropertiesTag = "VgInstanceProperties";

        // The per-instance properties of a shader (the tag VgInstanceProperties), with the type of each. A name that the
        // shader does not have keeps the type Float and reads 0.
        private static (int[] Ids, ShaderPropertyType[] Types) InstanceProperties(Material material)
        {
            Shader shader = material.shader;
            if (s_InstanceProperties.TryGetValue(shader, out (int[] Ids, ShaderPropertyType[] Types) cached)) return cached;

            string[] names = material.GetTag(InstancePropertiesTag, false)
                .Split(' ', StringSplitOptions.RemoveEmptyEntries);
            var ids = new int[names.Length];
            var types = new ShaderPropertyType[names.Length];
            for (int index = 0; index < names.Length; index++)
            {
                ids[index] = Shader.PropertyToID(names[index]);
                int property = shader.FindPropertyIndex(names[index]);
                types[index] = property >= 0 ? shader.GetPropertyType(property) : ShaderPropertyType.Float;
            }
            cached = (ids, types);
            s_InstanceProperties[shader] = cached;
            return cached;
        }

        private sealed partial class Population
        {
            // Effector channels: the marked properties that at least one instance sets. Null until the first value.
            private List<InstanceEffectorTargets.Target> _effectorChannels;
            // Value and operation of each slot and channel, at [slot * channels + channel].
            private Vector4[] _effectorValues;
            private InstanceEffectorOperation[] _effectorOperations;
            // Material value of each effector block and channel, at [block * channels + channel], read when storage is
            // created.
            private Vector4[] _effectorDefaults;
            private int _effectorOffset;
            // Effector block of each part, and the material of each block. Parts with the same material share a block.
            // Parts that share a data block can have different materials, and Multiply, Add and None resolve against the
            // material value, so the effector blocks follow the materials and not the data blocks. Null until first use.
            private int[] _effectorBlockOf;
            private Material[] _effectorMaterials;

            private int EffectorChannels => _effectorChannels?.Count ?? 0;

            internal bool HasEffectors => EffectorChannels > 0;
            private long EffectorBytesPerSlot => EffectorBlocks * (long)EffectorComponents * 4L;

            private int EffectorBlocks => EffectorMaterials.Length;

            private Material[] EffectorMaterials
            {
                get
                {
                    if (_effectorMaterials != null) return _effectorMaterials;

                    var materials = new List<Material>();
                    _effectorBlockOf = new int[Prototype.PartCount];
                    for (int part = 0; part < Prototype.PartCount; part++)
                    {
                        Material material = Prototype.Parts[part].Material;
                        int block = materials.IndexOf(material);
                        if (block < 0)
                        {
                            block = materials.Count;
                            materials.Add(material);
                        }
                        _effectorBlockOf[part] = block;
                    }
                    _effectorMaterials = materials.ToArray();
                    return _effectorMaterials;
                }
            }

            // Floats of all channels for one slot and effector block.
            private int EffectorComponents
            {
                get
                {
                    int components = 0;
                    for (int channel = 0; channel < EffectorChannels; channel++)
                    {
                        components += _effectorChannels[channel].Components;
                    }
                    return components;
                }
            }

            internal void ValidateEffector(ReadOnlySpan<InstanceEffectorValue> values)
            {
                foreach (InstanceEffectorValue value in values)
                {
                    if (!TryFindTarget(value.PropertyId, out _))
                    {
                        throw new ArgumentException("No part material of this prototype marks the property with " +
                            "[LoogaEffectorTarget]: " + value.PropertyId);
                    }
                }
            }

            internal void SetEffector(int slot, ReadOnlySpan<InstanceEffectorValue> values)
            {
                if (_effectorChannels == null && values.Length == 0) return;

                foreach (InstanceEffectorValue value in values)
                {
                    EnsureEffectorChannel(value.PropertyId);
                }
                int channels = EffectorChannels;
                for (int channel = 0; channel < channels; channel++)
                {
                    _effectorOperations[slot * channels + channel] = InstanceEffectorOperation.None;
                }
                foreach (InstanceEffectorValue value in values)
                {
                    int channel = EffectorChannelOf(value.PropertyId);
                    _effectorOperations[slot * channels + channel] = value.Operation;
                    _effectorValues[slot * channels + channel] = value.Value;
                }
                Dirty.Add(slot);
            }

            internal bool TryGetEffectorLayout(int propertyId, out int offset, out int capacity)
            {
                offset = -1;
                capacity = Capacity;
                int channel = EffectorChannelOf(propertyId);
                if (channel < 0) return false;

                offset = EffectorBlockOffset(0, channel);
                return true;
            }

            internal bool TryGetEffectorLayout(int part, int propertyId, out int offset)
            {
                offset = -1;
                int channel = EffectorChannelOf(propertyId);
                if (channel < 0 || part < 0 || part >= Prototype.PartCount || EffectorBlocks == 0) return false;

                offset = EffectorBlockOffset(_effectorBlockOf[part], channel);
                return true;
            }

            // The per-instance values of one slot for the virtual geometry instance of a part: for each material, the
            // properties of its tag VgInstanceProperties, as the effector value of the slot or the material value, colors
            // in linear space. Returns the float4s for each material (0 when the slot has no effector value or no
            // material has the tag).
            internal int FillVirtualGeometryEffectors(Material[] materials, int slot, List<Vector4> values)
            {
                values.Clear();
                int channels = EffectorChannels;
                if (channels == 0 || !HasEffectorValue(slot)) return 0;

                int perSlot = 0;
                foreach (Material material in materials)
                {
                    if (material)
                    {
                        perSlot = Math.Max(perSlot, InstanceProperties(material).Ids.Length);
                    }
                }
                if (perSlot == 0) return 0;

                bool linear = QualitySettings.activeColorSpace == ColorSpace.Linear;
                foreach (Material material in materials)
                {
                    (int[] ids, ShaderPropertyType[] types) = material ? InstanceProperties(material) :
                        (Array.Empty<int>(), Array.Empty<ShaderPropertyType>());
                    for (int index = 0; index < perSlot; index++)
                    {
                        if (index >= ids.Length)
                        {
                            values.Add(Vector4.zero);
                            continue;
                        }
                        Vector4 value = MaterialVector(material, ids[index], types[index]);
                        int channel = EffectorChannelOf(ids[index]);
                        if (channel >= 0)
                        {
                            int entry = slot * channels + channel;
                            value = InstanceEffectorTargets.Resolve(_effectorOperations[entry], _effectorValues[entry],
                                value);
                        }
                        if (linear && types[index] == ShaderPropertyType.Color)
                        {
                            value = ((Color)value).linear;
                        }
                        values.Add(value);
                    }
                }
                return perSlot;
            }

            private bool HasEffectorValue(int slot)
            {
                int channels = EffectorChannels;
                for (int channel = 0; channel < channels; channel++)
                {
                    if (_effectorOperations[slot * channels + channel] != InstanceEffectorOperation.None) return true;
                }
                return false;
            }

            private static Vector4 MaterialVector(Material material, int id, ShaderPropertyType type)
            {
                if (!material.HasProperty(id)) return Vector4.zero;

                switch (type)
                {
                    case ShaderPropertyType.Float:
                    case ShaderPropertyType.Range:
                        return new Vector4(material.GetFloat(id), 0f, 0f, 0f);
                    case ShaderPropertyType.Color:
                        return material.GetColor(id);
                    case ShaderPropertyType.Vector:
                        return material.GetVector(id);
                    default:
                        return Vector4.zero;
                }
            }

            // A new channel changes the buffer layout and the batch metadata, so the next upload rebuilds the storage.
            private void EnsureEffectorChannel(int propertyId)
            {
                if (EffectorChannelOf(propertyId) >= 0) return;

                TryFindTarget(propertyId, out InstanceEffectorTargets.Target target);
                _effectorChannels ??= new List<InstanceEffectorTargets.Target>();
                int oldChannels = _effectorChannels.Count;
                _effectorChannels.Add(target);
                int slots = Transforms.Length;
                var values = new Vector4[slots * (oldChannels + 1)];
                var operations = new InstanceEffectorOperation[slots * (oldChannels + 1)];
                for (int slot = 0; slot < slots && oldChannels > 0; slot++)
                {
                    Array.Copy(_effectorValues, slot * oldChannels, values, slot * (oldChannels + 1), oldChannels);
                    Array.Copy(_effectorOperations, slot * oldChannels, operations, slot * (oldChannels + 1), oldChannels);
                }
                _effectorValues = values;
                _effectorOperations = operations;
                _resize = true;
            }

            private int EffectorChannelOf(int propertyId)
            {
                if (_effectorChannels == null) return -1;

                for (int channel = 0; channel < _effectorChannels.Count; channel++)
                {
                    if (_effectorChannels[channel].PropertyId == propertyId) return channel;
                }
                return -1;
            }

            private bool TryFindTarget(int propertyId, out InstanceEffectorTargets.Target target)
            {
                foreach (InstancePrototype.Part part in Prototype.Parts)
                {
                    if (InstanceEffectorTargets.TryGet(part.Material, propertyId, out target)) return true;
                }
                target = default;
                return false;
            }

            private void ResizeEffectors(int slots)
            {
                if (_effectorChannels == null) return;

                int channels = _effectorChannels.Count;
                Array.Resize(ref _effectorValues, slots * channels);
                Array.Resize(ref _effectorOperations, slots * channels);
            }

            private void ClearEffector(int slot)
            {
                if (_effectorChannels == null) return;

                int channels = _effectorChannels.Count;
                for (int channel = 0; channel < channels; channel++)
                {
                    _effectorOperations[slot * channels + channel] = InstanceEffectorOperation.None;
                }
            }

            // Places the effector blocks at the offset and reads the material value of each block. Each block holds the
            // values of one material and channel for all slots: one float or one float4 for each slot, as the shader
            // declares the property. Returns the floats of all blocks.
            private int LayoutEffectors(int offset)
            {
                _effectorOffset = offset;
                int channels = EffectorChannels;
                if (channels == 0) return 0;

                Material[] materials = EffectorMaterials;
                _effectorDefaults = new Vector4[materials.Length * channels];
                for (int block = 0; block < materials.Length; block++)
                {
                    for (int channel = 0; channel < channels; channel++)
                    {
                        _effectorDefaults[block * channels + channel] =
                            InstanceEffectorTargets.MaterialValue(materials[block], _effectorChannels[channel]);
                    }
                }
                return materials.Length * EffectorDataFloats;
            }

            // The GPU reads the value of an instance at the block start plus the instance index times the size of the
            // declared type, so a float property has one float for each slot. Blocks start on 16 bytes.
            private int EffectorBlockFloats(int channel)
            {
                return _effectorChannels[channel].Components == 1 ? (Capacity + 3) & ~3 : Capacity * 4;
            }

            private int EffectorDataFloats
            {
                get
                {
                    int floats = 0;
                    for (int channel = 0; channel < EffectorChannels; channel++)
                    {
                        floats += EffectorBlockFloats(channel);
                    }
                    return floats;
                }
            }

            // Float offset of the values of one effector block and channel.
            private int EffectorBlockOffset(int block, int channel)
            {
                int offset = _effectorOffset + block * EffectorDataFloats;
                for (int other = 0; other < channel; other++)
                {
                    offset += EffectorBlockFloats(other);
                }
                return offset;
            }

            private int EffectorMetadataCount(int part)
            {
                int count = 0;
                Material material = Prototype.Parts[part].Material;
                for (int channel = 0; channel < EffectorChannels; channel++)
                {
                    if (material && material.HasProperty(_effectorChannels[channel].PropertyId)) count++;
                }
                return count;
            }

            // One per-instance metadata entry for each channel that the part material has. Returns the next index.
            private int AddEffectorMetadata(NativeArray<MetadataValue> metadata, int index, int part)
            {
                Material material = Prototype.Parts[part].Material;
                int block = _effectorBlockOf[part];
                int channels = EffectorChannels;
                for (int channel = 0; channel < channels; channel++)
                {
                    int propertyId = _effectorChannels[channel].PropertyId;
                    if (!material || !material.HasProperty(propertyId)) continue;

                    int offset = EffectorBlockOffset(block, channel);
                    metadata[index++] = new MetadataValue { NameID = propertyId, Value = 0x80000000u | (uint)(offset * 4) };
                }
                return index;
            }

            // Writes the resolved value of each effector block and channel. A slot without a value gets the material value,
            // because the batch reads each property from the buffer for all instances.
            private void PackEffectors(int slot)
            {
                int channels = EffectorChannels;
                if (channels == 0) return;

                bool linear = QualitySettings.activeColorSpace == ColorSpace.Linear;
                for (int block = 0; block < EffectorBlocks; block++)
                {
                    int offset = _effectorOffset + block * EffectorDataFloats;
                    for (int channel = 0; channel < channels; channel++)
                    {
                        int index = slot * channels + channel;
                        int components = _effectorChannels[channel].Components;
                        Vector4 value = InstanceEffectorTargets.Resolve(_effectorOperations[index], _effectorValues[index],
                            _effectorDefaults[block * channels + channel]);
                        if (linear && _effectorChannels[channel].IsColor)
                        {
                            Color color = ((Color)value).linear;
                            value = color;
                        }
                        if (components == 1)
                        {
                            _packed[offset + slot] = value.x;
                        }
                        else
                        {
                            PackVector(value, offset + slot * 4);
                        }
                        offset += EffectorBlockFloats(channel);
                    }
                }
            }

            private void AddEffectorSegments(int start, int count)
            {
                for (int block = 0; block < EffectorBlocks; block++)
                {
                    int blockOffset = _effectorOffset + block * EffectorDataFloats;
                    for (int channel = 0; channel < EffectorChannels; channel++)
                    {
                        int components = _effectorChannels[channel].Components;
                        int offset = blockOffset + start * components;
                        _uploadSegments.Add(new InstanceUploadSegment(offset, offset, count * components));
                        blockOffset += EffectorBlockFloats(channel);
                    }
                }
            }
        }
    }
}
