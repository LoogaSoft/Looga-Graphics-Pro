using System.Collections.Generic;
using UnityEngine;

namespace LoogaSoft.GlobalIllumination
{
    /// <summary>The keys of the simplified meshes in the ray scene.</summary>
    internal static class GiKeys
    {
        internal enum Kind
        {
            Terrain = 1,
            Plant = 2,
            VirtualGeometry = 3,
            Renderer = 4
        }

        public static Hash128 Make(Kind kind, ulong a, ulong b)
        {
            return new Hash128(Mix(a + (ulong)kind * 0x9E3779B97F4A7C15ul), Mix(b ^ Mix(a)));
        }

        public static ulong Of(Object value)
        {
            return value ? (ulong)(uint)value.GetHashCode() : 0ul;
        }

        public static ulong Of(IReadOnlyList<Material> materials)
        {
            ulong hash = 17ul;
            foreach (Material material in materials)
            {
                hash = Mix(hash ^ Of(material));
            }
            return hash;
        }

        // The finalizer of splitmix64.
        public static ulong Mix(ulong value)
        {
            value = (value ^ (value >> 30)) * 0xBF58476D1CE4E5B9ul;
            value = (value ^ (value >> 27)) * 0x94D049BB133111EBul;
            return value ^ (value >> 31);
        }
    }
}
