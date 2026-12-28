using System;
using LoogaSoft.Instancing;
using UnityEditor;
using UnityEngine;

namespace LoogaSoft.VirtualGeometry.Editor
{
    /// <summary>
    /// Gives the automatic virtual geometry (<see cref="VgMeshes"/>) the leaf cutout: the leaf cards of masked materials
    /// with a virtual geometry alpha texture build as opaque leaf geometry (<see cref="VgLeafCutout"/> with its default
    /// tolerance, or a looser one for a mesh over the triangle limit, flattened into a plain mesh), as Unreal Nanite
    /// foliage. The data key holds every cutout input, so a changed leaf texture or cutoff builds the data again.
    /// </summary>
    [InitializeOnLoad]
    internal sealed class VgLeafCutoutBuilds : IVgLeafCutout
    {
        // Change this value when the cutout output changes, so that all opaque leaf data builds again.
        // 2: outlines snap to the card corners and edges (watertight shared card edges).
        private const int Version = 2;

        static VgLeafCutoutBuilds()
        {
            VgMeshCache.LeafCutout = new VgLeafCutoutBuilds();
        }

        public uint LeafSlots(Material[] materials)
        {
            uint slots = 0u;
            for (int slot = 0; slot < materials.Length && slot < VgMeshData.MaximumMaterials; slot++)
            {
                if (TryGetLeafTexture(materials[slot], out _, out _, out _)) slots |= 1u << slot;
            }
            return slots;
        }

        public void AppendKey(ref Hash128 hash, Material[] materials, uint slots)
        {
            hash.Append(Version);
            hash.Append(BitConverter.SingleToInt32Bits(VgLeafCutout.DefaultTolerance));
            hash.Append(BitConverter.SingleToInt32Bits(VgLeafCutout.DefaultMinimumArea));
            for (int slot = 0; slot < materials.Length && slot < VgMeshData.MaximumMaterials; slot++)
            {
                if ((slots & (1u << slot)) == 0u ||
                    !TryGetLeafTexture(materials[slot], out Texture texture, out Vector4 scale, out float cutoff))
                {
                    continue;
                }
                hash.Append(slot);
                hash.Append(TextureKey(texture));
                hash.Append(BitConverter.SingleToInt32Bits(cutoff));
                for (int component = 0; component < 4; component++)
                {
                    hash.Append(BitConverter.SingleToInt32Bits(scale[component]));
                }
            }
        }

        public bool RequestInputs(Material[] materials, uint slots)
        {
            bool ready = true;
            for (int slot = 0; slot < materials.Length && slot < VgMeshData.MaximumMaterials; slot++)
            {
                if ((slots & (1u << slot)) == 0u || !TryGetLeafTexture(materials[slot], out Texture texture, out _, out _))
                {
                    continue;
                }
                // The cutout reads mip 0 (VgLeafMask.FromTexture). Every texture is requested, not only the first one.
                if (texture is Texture2D streamed) ready &= TextureStreaming.RequireForRead(streamed, streamed.width);
            }
            return ready;
        }

        public void ReleaseInputs(Material[] materials, uint slots)
        {
            for (int slot = 0; slot < materials.Length && slot < VgMeshData.MaximumMaterials; slot++)
            {
                if ((slots & (1u << slot)) == 0u || !TryGetLeafTexture(materials[slot], out Texture texture, out _, out _))
                {
                    continue;
                }
                if (texture is Texture2D streamed) TextureStreaming.Release(streamed);
            }
        }

        public object Prepare(Mesh mesh, Material[] materials, uint slots)
        {
            // The cutout takes the leaf slots only: the other slots stay as they are.
            var leafMaterials = new Material[materials.Length];
            for (int slot = 0; slot < materials.Length && slot < VgMeshData.MaximumMaterials; slot++)
            {
                if ((slots & (1u << slot)) != 0u) leafMaterials[slot] = materials[slot];
            }
            return VgLeafCutout.Prepare(mesh, leafMaterials);
        }

        public VgAssemblySource Cutout(object prepared, float toleranceScale)
        {
            return VgLeafCutout.Build((VgLeafCutout.Input)prepared, VgLeafCutout.DefaultTolerance * toleranceScale);
        }

        // The alpha texture of a material whose cards the cutout turns into leaf geometry: masked, with a virtual
        // geometry alpha texture (the same test as VgLeafCutout).
        private static bool TryGetLeafTexture(Material material, out Texture texture, out Vector4 scale, out float cutoff)
        {
            texture = null;
            scale = default;
            cutoff = 0f;
            return material != null && VgMaterials.IsMasked(material) &&
                VgView.TryGetBrickAlpha(material, out texture, out scale, out cutoff) && texture != null;
        }

        // The asset dependency hash of a saved texture (source file, import settings), else the hash of its contents.
        private static string TextureKey(Texture texture)
        {
            if (AssetDatabase.TryGetGUIDAndLocalFileIdentifier(texture, out string guid, out long _))
            {
                Hash128 dependencies = AssetDatabase.GetAssetDependencyHash(AssetDatabase.GUIDToAssetPath(guid));
                if (dependencies.isValid) return guid + dependencies;
            }
            return texture.imageContentsHash.ToString();
        }
    }
}
