using System;
using System.Collections.Generic;
using UnityEngine;

namespace LoogaSoft.Instancing
{
    /// <summary>
    /// Stores the per-submesh UV densities that the editor measured. Players read them for meshes without Read/Write.
    /// </summary>
    /// <remarks>
    /// Entries use a mesh fingerprint (name, vertex count, submesh layout and bounds), not a mesh reference.
    /// So the table does not pull meshes into a build. A changed mesh gets a new fingerprint and a new entry.
    /// </remarks>
    public sealed class UvDensityTable : ScriptableObject
    {
        [Serializable]
        private struct Entry
        {
            public Hash128 Key;
            public int Channel;
            public float[] MetersPerUv;
        }

        [SerializeField] private List<Entry> _entries = new();

        private Dictionary<(Hash128, int), float[]> _lookup;

        /// <summary>Number of stored mesh entries.</summary>
        public int Count => _entries.Count;

        /// <summary>Gets the stored density of one submesh for a UV channel.</summary>
        public bool TryGet(Mesh mesh, int submesh, int channel, out float metersPerUv)
        {
            metersPerUv = 0f;
            if (!mesh) return false;

            _lookup ??= BuildLookup();
            if (!_lookup.TryGetValue((Fingerprint(mesh), channel), out float[] values)) return false;
            if (submesh < 0 || submesh >= values.Length || !(values[submesh] > 0f)) return false;

            metersPerUv = values[submesh];
            return true;
        }

        /// <summary>
        /// Stores the densities of all submeshes of a mesh for a UV channel. Zero marks a submesh without a value.
        /// Returns true when the table changed.
        /// </summary>
        internal bool Set(Mesh mesh, int channel, float[] metersPerUv)
        {
            Hash128 key = Fingerprint(mesh);
            for (int i = 0; i < _entries.Count; i++)
            {
                if (_entries[i].Key != key || _entries[i].Channel != channel) continue;
                if (Same(_entries[i].MetersPerUv, metersPerUv)) return false;

                _entries[i] = new Entry { Key = key, Channel = channel, MetersPerUv = (float[])metersPerUv.Clone() };
                _lookup = null;
                return true;
            }
            _entries.Add(new Entry { Key = key, Channel = channel, MetersPerUv = (float[])metersPerUv.Clone() });
            _lookup = null;
            return true;
        }

        /// <summary>
        /// Identifies a mesh by data that a player can read without Read/Write: name, vertex count, submesh layout and
        /// bounds.
        /// </summary>
        internal static Hash128 Fingerprint(Mesh mesh)
        {
            var hash = new Hash128();
            hash.Append(mesh.name);
            hash.Append(mesh.vertexCount);
            hash.Append(mesh.subMeshCount);
            for (int i = 0; i < mesh.subMeshCount; i++)
            {
                var descriptor = mesh.GetSubMesh(i);
                hash.Append(descriptor.indexStart);
                hash.Append(descriptor.indexCount);
                hash.Append(descriptor.baseVertex);
                hash.Append((int)descriptor.topology);
            }
            Bounds bounds = mesh.bounds;
            hash.Append(bounds.center.x);
            hash.Append(bounds.center.y);
            hash.Append(bounds.center.z);
            hash.Append(bounds.extents.x);
            hash.Append(bounds.extents.y);
            hash.Append(bounds.extents.z);
            return hash;
        }

        private Dictionary<(Hash128, int), float[]> BuildLookup()
        {
            var lookup = new Dictionary<(Hash128, int), float[]>(_entries.Count);
            foreach (Entry entry in _entries)
            {
                if (entry.MetersPerUv != null) lookup[(entry.Key, entry.Channel)] = entry.MetersPerUv;
            }
            return lookup;
        }

        private static bool Same(float[] a, float[] b)
        {
            if (a == null || b == null || a.Length != b.Length) return false;
            for (int i = 0; i < a.Length; i++)
            {
                if (a[i] != b[i]) return false;
            }
            return true;
        }
    }
}
