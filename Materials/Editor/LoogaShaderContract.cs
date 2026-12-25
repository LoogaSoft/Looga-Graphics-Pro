using System.Collections.Generic;
using LoogaSoft.Instancing;
using LoogaSoft.VirtualGeometry;
using UnityEngine;
using UnityEngine.Rendering;

namespace LoogaSoft.Materials.Editor
{
    /// <summary>
    /// The Looga shader contract for materials on game objects. An opaque or alpha-clipped material must have the
    /// Looga deferred, shadow and shadow page passes with DOTS instancing variants, the virtual geometry passes, and
    /// a motion rule from a Looga tag. A transparent material is outside these rules.
    /// Hand-written Looga shaders, Looga Lit graphs and project shaders pass when they have these parts.
    /// </summary>
    public static class LoogaShaderContract
    {
        public const string DeformationTag = "LoogaInstanceDeformation";
        public const string DisplacementTag = "LoogaInstanceDisplacement";

        private const InstanceShaderCapabilities OpaquePasses =
            InstanceShaderCapabilities.Deferred | InstanceShaderCapabilities.Shadow | InstanceShaderCapabilities.ShadowPages;

        /// <summary>The contract failures of the material. An empty list means that the material passes.</summary>
        public static List<string> Check(Material material)
        {
            var failures = new List<string>();
            if (material == null || material.shader == null)
            {
                failures.Add("The material or its shader is missing.");
                return failures;
            }

            // Transparent materials sort per object, so Looga instancing and virtual geometry do not draw them.
            if (IsTransparent(material)) return failures;

            if (!InstanceShaderInspection.TryValidate(material, OpaquePasses, out string instancing))
            {
                failures.Add(instancing);
            }

            string virtualGeometry = VgMaterials.Issue(material);
            if (virtualGeometry != null) failures.Add(virtualGeometry);
            if (IsAlphaClipped(material) && material.FindPass(VgMaterials.MaskedVisibilityPassName) < 0)
            {
                failures.Add($"The material clips alpha but its shader has no {VgMaterials.MaskedVisibilityPassName} pass.");
            }
            if (!HasMotionTag(material) && InstanceShaderInspection.CanDeform(material))
            {
                failures.Add($"The shader has no {DeformationTag} tag, so its motion comes from a property-name guess.");
            }
            return failures;
        }

        /// <summary>True when a Looga tag states how the material moves its vertices.</summary>
        public static bool HasMotionTag(Material material)
        {
            return InstanceShaderInspection.GetTag(material, DeformationTag).Length > 0 ||
                InstanceShaderInspection.GetTag(material, DisplacementTag).Length > 0;
        }

        private static bool IsTransparent(Material material)
        {
            return material.renderQueue > (int)RenderQueue.GeometryLast ||
                (material.HasFloat("_Surface") && material.GetFloat("_Surface") > 0.5f);
        }

        private static bool IsAlphaClipped(Material material)
        {
            return material.IsKeywordEnabled("_ALPHATEST_ON") ||
                (material.HasFloat("_AlphaClip") && material.GetFloat("_AlphaClip") > 0.5f);
        }
    }
}
