using System;
using UnityEngine;

namespace LoogaSoft.Lighting
{
    /// <summary>The settings of <see cref="VegetationCovering"/>.</summary>
    [Serializable]
    public sealed class VegetationCoveringSettings
    {
        [Tooltip("Up to four region weights over the world rectangle, one in each channel.")]
        public Texture2D RegionMask;
        [Tooltip("World XZ rectangle of the region mask: X, Z, width, depth.")]
        public Rect RegionArea = new(0, 0, 1000, 1000);
        [Tooltip("The coverings. The shaders read two.")]
        public VegetationCoveringField.Layer[] Layers = { new() { Name = "Moss" }, new() { Name = "Snow" } };

        /// <summary>Gives the settings the number of layers that the shaders read.</summary>
        public void Normalize()
        {
            if (Layers != null && Layers.Length == VegetationCoveringField.LayerCount) return;

            Array.Resize(ref Layers, VegetationCoveringField.LayerCount);
            for (int index = 0; index < Layers.Length; index++)
            {
                Layers[index] ??= new VegetationCoveringField.Layer();
            }
        }
    }
}
