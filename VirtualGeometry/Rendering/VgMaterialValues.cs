using System.Collections.Generic;
using UnityEngine;

namespace LoogaSoft.VirtualGeometry
{
    /// <summary>
    /// The run-time values of virtual geometry materials that are not shader properties, for the compute shading of the
    /// material bins. A pixel shader reads such values from the material, but a material does not give them back by name,
    /// so the compute shading binds only shader properties. An owner that writes values outside the shader properties
    /// onto a material (for example the terrain ground of the Looga Terrain rock faces) gives the same values here as a
    /// block. The material shader names them in its subshader tags "VgShadeMaterialValues" ("name:2D name:Vector
    /// name:Float ...") and "VgShadeMaterialValuesKeyword". A material with that keyword on and without a block here has no
    /// such values: it shades in compute with zero values. An owner that writes values which the compute shading cannot read
    /// must call <see cref="RequirePixelPass"/>.
    /// </summary>
    public static class VgMaterialValues
    {
        private static readonly Dictionary<Material, MaterialPropertyBlock> Values = new();
        // The materials that draw their pixel pass, with the reason.
        private static readonly Dictionary<Material, string> PixelPassReasons = new();

        /// <summary>
        /// Sets the values of a material. Call it again each time the owner writes new values onto the material, and
        /// call <see cref="Remove"/> before the material is destroyed.
        /// </summary>
        public static void Set(Material material, MaterialPropertyBlock values)
        {
            if (material == null || values == null) return;

            PixelPassReasons.Remove(material);
            Values[material] = values;
        }

        /// <summary>
        /// Makes a material draw its pixel pass, because the compute shading cannot read the values that the owner wrote
        /// onto it. <see cref="Set"/> and <see cref="Remove"/> end this.
        /// </summary>
        /// <param name="reason">Why the compute shading cannot read the values, for the warning in the editor.</param>
        public static void RequirePixelPass(Material material, string reason)
        {
            if (material == null) return;

            Values.Remove(material);
            PixelPassReasons[material] = reason;
        }

        /// <summary>Removes the values of a material. The compute shading then uses zero values.</summary>
        public static void Remove(Material material)
        {
            if (ReferenceEquals(material, null)) return;

            Values.Remove(material);
            PixelPassReasons.Remove(material);
        }

        internal static bool NeedsPixelPass(Material material, out string reason)
        {
            return PixelPassReasons.TryGetValue(material, out reason);
        }

        // False: the material has no values, or it draws its pixel pass.
        internal static bool TryGet(Material material, out MaterialPropertyBlock values)
        {
            return Values.TryGetValue(material, out values);
        }
    }
}
