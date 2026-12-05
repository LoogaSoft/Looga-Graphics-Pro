using System;
using System.Collections.Generic;
using UnityEngine;

namespace LoogaSoft.Instancing
{
    /// <summary>
    /// Canopy profiles that the editor built, for the canopy sky occlusion field. A player reads profiles only from
    /// the library and never builds them: Unreal also builds mesh distance fields when it imports a mesh and ships them
    /// with the cooked data. The editor fills and saves the library when the field meets a prototype without a profile,
    /// so the library needs no manual step. The field finds it as <see cref="DefaultName"/> in a Resources folder.
    /// </summary>
    public sealed class CanopyProfileLibrary : ScriptableObject
    {
        /// <summary>Asset name of the library in a Resources folder.</summary>
        public const string DefaultName = "LoogaCanopyProfileLibrary";

#if UNITY_EDITOR
        /// <summary>Set by the editor assembly: saves the library, and creates its asset when it has none.</summary>
        internal static Action<CanopyProfileLibrary> EditorSave;
#endif

        [Serializable]
        private sealed class Entry
        {
            // CanopyProfileBuilder.GetKey of the prototype.
            public string Key;
            // Name of the prototype source, for diagnostics.
            public string Source;
            public Vector3 Origin;
            public float Cell;
            public Vector3Int Size;
            public int Levels;
            public float SurfaceArea;
            // Extinction of all levels as half floats, two bytes each, low byte first.
            public byte[] Extinction;
        }

        [SerializeField] private List<Entry> _entries = new List<Entry>();

        [NonSerialized] private Dictionary<string, int> _index;
        [NonSerialized] private int _indexedCount;

        /// <summary>Number of profiles in the library.</summary>
        public int Count => _entries.Count;

        /// <summary>The library in a Resources folder, or null.</summary>
        public static CanopyProfileLibrary FindDefault()
        {
            return Resources.Load<CanopyProfileLibrary>(DefaultName);
        }

        /// <summary>Remove all profiles. The editor builds them again when the field needs them.</summary>
        [ContextMenu("Clear")]
        public void Clear()
        {
            _entries.Clear();
            _index = null;
        }

        internal bool TryGet(string key, out CanopyProfile profile)
        {
            profile = null;
            if (!GetIndex().TryGetValue(key, out int index)) return false;

            Entry entry = _entries[index];
            profile = new CanopyProfile
            {
                Origin = entry.Origin,
                Cell = entry.Cell,
                Size = entry.Size,
                Levels = entry.Levels,
                SurfaceArea = entry.SurfaceArea
            };
            int count = profile.LevelOffset(profile.Levels);
            if (entry.Extinction == null || entry.Extinction.Length != 2 * count)
            {
                profile = null;
                return false;
            }
            profile.Extinction = new float[count];
            for (int i = 0; i < count; i++)
            {
                ushort half = (ushort)(entry.Extinction[2 * i] | (entry.Extinction[2 * i + 1] << 8));
                profile.Extinction[i] = Mathf.HalfToFloat(half);
            }
            return true;
        }

        internal void Store(string key, string source, CanopyProfile profile)
        {
            var bytes = new byte[2 * profile.Extinction.Length];
            for (int i = 0; i < profile.Extinction.Length; i++)
            {
                ushort half = Mathf.FloatToHalf(profile.Extinction[i]);
                bytes[2 * i] = (byte)(half & 0xff);
                bytes[2 * i + 1] = (byte)(half >> 8);
            }

            var entry = new Entry
            {
                Key = key,
                Source = source,
                Origin = profile.Origin,
                Cell = profile.Cell,
                Size = profile.Size,
                Levels = profile.Levels,
                SurfaceArea = profile.SurfaceArea,
                Extinction = bytes
            };
            if (GetIndex().TryGetValue(key, out int index))
            {
                _entries[index] = entry;
                return;
            }
            _index.Add(key, _entries.Count);
            _entries.Add(entry);
            _indexedCount = _entries.Count;
        }

        private Dictionary<string, int> GetIndex()
        {
            if (_index != null && _indexedCount == _entries.Count) return _index;
            _index = new Dictionary<string, int>(_entries.Count);
            for (int i = 0; i < _entries.Count; i++)
            {
                if (_entries[i]?.Key != null) _index[_entries[i].Key] = i;
            }
            _indexedCount = _entries.Count;
            return _index;
        }
    }
}
