using UnityEngine;

namespace LoogaSoft.Lighting
{
    /// <summary>
    /// A sky visibility volume: the part of the sky that a region of open air sees, for example deep in a cave where
    /// the terrain above blocks the sky (the role of sky occlusion in Unreal). Looga lit shaders multiply their sky
    /// ambient and limit their reflection occlusion by it (LoogaSkyVisibility.hlsl). Emission and lights stay.
    /// One volume is active at a time; the owner that set it last owns it.
    /// </summary>
    public static class LoogaSkyVisibility
    {
        private static readonly int VolumeId = Shader.PropertyToID("_LoogaSkyVisibilityVolume");
        private static readonly int OriginCellId = Shader.PropertyToID("_LoogaSkyVisibilityOriginCell");
        private static readonly int SizeId = Shader.PropertyToID("_LoogaSkyVisibilitySize");

        private static Object _owner;

        /// <summary>Makes a volume active.</summary>
        /// <param name="owner">The object that releases the volume with <see cref="Clear"/>.</param>
        /// <param name="volume">RG8 texture: r = visibility x air weight, g = air weight (0 in solid cells, so the
        /// filter reads only the air around a point). Texel i holds the value at origin + i x cell.</param>
        /// <param name="origin">World position of texel 0.</param>
        /// <param name="cell">Distance between texels in meters.</param>
        public static void Set(Object owner, Texture3D volume, Vector3 origin, float cell)
        {
            if (owner == null || volume == null || cell <= 0f)
            {
                Clear(owner);
                return;
            }

            if (_owner != null && _owner != owner)
            {
                Debug.LogWarning("Looga sky visibility: '" + owner.name + "' replaces the volume of '" + _owner.name +
                                 "'. Only one volume is active.", owner);
            }

            _owner = owner;
            Shader.SetGlobalTexture(VolumeId, volume);
            Shader.SetGlobalVector(OriginCellId, new Vector4(origin.x, origin.y, origin.z, cell));
            Shader.SetGlobalVector(SizeId, new Vector4(volume.width, volume.height, volume.depth, 1f));
        }

        /// <summary>Turns the volume off when the owner set it.</summary>
        public static void Clear(Object owner)
        {
            // A destroyed owner compares equal to null, so a stale owner can still clear its volume.
            if (!ReferenceEquals(_owner, owner) && _owner != null) return;
            _owner = null;
            Shader.SetGlobalVector(SizeId, Vector4.zero);
        }
    }
}
