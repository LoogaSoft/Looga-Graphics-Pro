using System;
using System.Collections.Generic;
using System.Globalization;
using UnityEngine;
using UnityEngine.Rendering;

namespace LoogaSoft.VirtualGeometry
{
    /// <summary>
    /// The material contract of virtual geometry: the pass names that a material shader provides, and the rules that keep
    /// a material on meshes. Looga Instancing reads them without the rendering assembly.
    /// </summary>
    public static class VgMaterials
    {
        // The tags that GetShaderTag read, by shader instance and tag name (the value, or null when the shader lacks the
        // tag). The editor clears it when assets change, so an edited shader reads its tags again.
        private static readonly Dictionary<(EntityId shader, string tag), string> ShaderTags = new();
        // The default of a tag read: no shader tag has this value.
        private const string MissingTag = "<VgMissingTag>";

#if UNITY_EDITOR
        static VgMaterials()
        {
            UnityEditor.EditorApplication.projectChanged += ShaderTags.Clear;
        }
#endif

        /// <summary>
        /// A SubShader tag of the material's shader, or <paramref name="defaultValue"/> without it. Material.GetTag
        /// returns a new string on each call, and the virtual geometry selection reads its tags every frame. These tags
        /// come from the shader (no material sets them as override tags), so the values are cached for each shader.
        /// </summary>
        public static string GetShaderTag(Material material, string tag, string defaultValue = "")
        {
            Shader shader = material.shader;
            if (shader == null) return material.GetTag(tag, false, defaultValue);

            var key = (shader.GetEntityId(), tag);
            if (!ShaderTags.TryGetValue(key, out string value))
            {
                value = material.GetTag(tag, false, MissingTag);
                if (value == MissingTag) value = null;
                ShaderTags.Add(key, value);
            }
            return value ?? defaultValue;
        }

        /// <summary>
        /// The pass that writes virtual geometry pixels into the G-buffer (the resolve contract of
        /// <c>LoogaVgResolve.hlsl</c>). Every material of an instance needs it.
        /// </summary>
        public const string ResolvePassName = "VgResolve";

        /// <summary>The pass of a masked material in the hardware visibility raster (<c>LoogaVgVisibility.hlsl</c>).
        /// </summary>
        public const string MaskedVisibilityPassName = "VgVisibilityMasked";

        /// <summary>The pass of a masked material in the Looga Shadows views (<c>LoogaVgShadowCaster.hlsl</c>).</summary>
        public const string MaskedShadowPassName = "VgShadowCasterMasked";

        /// <summary>The pass of a masked material in the Looga Shadows static pages.</summary>
        public const string MaskedPagesPassName = "VgShadowPagesMasked";

        /// <summary>
        /// The pass that writes the compute shading of a material bin into the G-buffer (VgComputeShading). A material
        /// with the subshader tag "VgShadeCompute" has it.
        /// </summary>
        public const string ShadeCopyPassName = "VgShadeCopy";

        /// <summary>
        /// The SubShader tag that lists shader keywords (separated by spaces) that the virtual geometry passes do not
        /// draw. A material with one of them on keeps its meshes.
        /// </summary>
        public const string UnsupportedKeywordsTag = "VgUnsupportedKeywords";

        /// <summary>
        /// The SubShader tag of the shadow normal bias rule. "Urp": the caster bias of URP ApplyShadowBias, for shaders
        /// whose shadow caster pass uses it. Without the tag, a surface turned away from the light gets no normal inset
        /// (the rule of the Looga rock face casters).
        /// </summary>
        public const string ShadowBiasTag = "VgShadowBias";

        /// <summary>
        /// The light mode of the G-buffer pass of meshes. The resolve writes the G-buffer, so a material needs this pass
        /// for the same lighting on meshes and virtual geometry.
        /// </summary>
        public const string MeshGBufferLightMode = "UniversalGBuffer";

        /// <summary>True when the shader has a pass with the <see cref="MeshGBufferLightMode"/> light mode.</summary>
        public static bool HasMeshGBufferPass(Shader shader)
        {
            if (shader == null) return false;

            var lightMode = new ShaderTagId("LightMode");
            for (int pass = 0; pass < shader.passCount; pass++)
            {
                if (shader.FindPassTagValue(pass, lightMode).name == MeshGBufferLightMode) return true;
            }
            return false;
        }

        /// <summary>True when the shadow caster pass of the material uses the bias of URP ApplyShadowBias.</summary>
        public static bool UsesUrpShadowBias(Material material)
        {
            return material != null && GetShaderTag(material, ShadowBiasTag) == "Urp";
        }

        /// <summary>
        /// The material property that switches a shader with masked passes between masked (1) and opaque (0). A shader
        /// without the property is always masked. A shader can name another float property (for example its alpha clip
        /// switch) with the SubShader tag <see cref="MaskedPropertyTag"/>.
        /// </summary>
        public const string MaskedPropertyName = "_VgMasked";

        /// <summary>The SubShader tag that names the masked switch property in place of <see cref="MaskedPropertyName"/>.
        /// </summary>
        public const string MaskedPropertyTag = "VgMaskedProperty";

        /// <summary>
        /// True when virtual geometry clips a material in its rasters (as Unreal masked materials): the shader has the
        /// passes <see cref="MaskedVisibilityPassName"/> and <see cref="MaskedShadowPassName"/>, the material sets its
        /// masked switch (<see cref="MaskedPropertyName"/> or the property of <see cref="MaskedPropertyTag"/>, when the
        /// shader has it) and has not disabled the visibility pass (<c>Material.SetShaderPassEnabled</c>).
        /// </summary>
        public static bool IsMasked(Material material)
        {
            if (material == null || material.FindPass(MaskedVisibilityPassName) < 0) return false;

            string property = GetShaderTag(material, MaskedPropertyTag, MaskedPropertyName);
            return (!material.HasFloat(property) || material.GetFloat(property) > 0.5f) &&
                material.GetShaderPassEnabled(MaskedVisibilityPassName);
        }

        /// <summary>
        /// The SubShader tag ("True") of a masked shader whose surface is solid: its far levels stay triangles and never
        /// become voxels (<see cref="IsSolid"/>).
        /// </summary>
        public const string SolidTag = "VgSolid";

        /// <summary>
        /// The SubShader tag with the largest step of UV channel 1, for a shader that keeps large values there, for example
        /// meters along a road. Without the tag, the channel has half precision.
        /// </summary>
        public const string Uv1StepTag = "VgUv1Step";

        /// <summary>The smallest <see cref="Uv1StepTag"/> of a set of materials, or 0 without one.</summary>
        internal static float Uv1Step(Material[] materials)
        {
            float smallest = 0f;
            if (materials == null) return smallest;

            foreach (Material material in materials)
            {
                if (material == null || !float.TryParse(GetShaderTag(material, Uv1StepTag), NumberStyles.Float,
                    CultureInfo.InvariantCulture, out float step) || !(step > 0f)) continue;

                smallest = smallest > 0f ? Mathf.Min(smallest, step) : step;
            }
            return smallest;
        }

        /// <summary>The shader keyword of the Looga wind skeleton (VegetationDeformation.hlsl).</summary>
        public const string WindSkeletonKeyword = "_LOOGA_WIND_SKELETON";

        private static readonly int WindSkeletonId = Shader.PropertyToID("_WindSkeleton");
        private static readonly int WindSkeletonGridId = Shader.PropertyToID("_WindSkeletonGrid");

        /// <summary>
        /// True for a material that moves its vertices with a Looga wind skeleton only: virtual geometry draws it with
        /// a bone palette (skinning, VgWind) when the mesh builds with the skeleton grid
        /// (<see cref="VgMeshRule.GetBuildSettings(bool, Vector2)"/>).
        /// </summary>
        public static bool HasWindSkeleton(Material material)
        {
            return material != null && material.IsKeywordEnabled(WindSkeletonKeyword) &&
                material.HasProperty(WindSkeletonGridId) && material.GetTexture(WindSkeletonId) is Texture2D &&
                material.GetVector(WindSkeletonGridId).z > 0f;
        }

        /// <summary>The skeleton grid (_WindSkeletonGrid.xy) of the first wind skeleton material of a set, or false.</summary>
        public static bool TryGetWindSkeletonGrid(Material[] materials, out Vector2 grid)
        {
            grid = default;
            if (materials == null) return false;

            foreach (Material material in materials)
            {
                if (!HasWindSkeleton(material)) continue;

                Vector4 value = material.GetVector(WindSkeletonGridId);
                grid = new Vector2(value.x, value.y);
                return true;
            }
            return false;
        }

        /// <summary>
        /// True for the material of a closed solid surface, for example bark: not masked (<see cref="IsMasked"/>) and
        /// one-sided (its "_Cull" is not <see cref="CullMode.Off"/>). Leaf cards are masked or two-sided. A shader that
        /// clips a solid surface, for example the broken edge of a road, has the SubShader tag <see cref="SolidTag"/>.
        /// </summary>
        public static bool IsSolid(Material material)
        {
            if (material != null && GetShaderTag(material, SolidTag) == "True") return true;

            return material != null && !IsMasked(material) &&
                !(material.HasFloat("_Cull") && Mathf.RoundToInt(material.GetFloat("_Cull")) == (int)CullMode.Off);
        }

        /// <summary>
        /// The slots (one bit for each of the first 32) of the solid materials (<see cref="IsSolid"/>) of a set with a
        /// masked material, for <see cref="VgMeshSettings.SolidSlots"/>: their triangles do not become voxel bricks. 0
        /// for a set without a masked material (such a mesh builds without bricks).
        /// </summary>
        public static uint SolidSlots(Material[] materials)
        {
            if (!AnyMasked(materials)) return 0u;

            uint slots = 0u;
            for (int slot = 0; slot < Mathf.Min(materials.Length, 32); slot++)
            {
                if (IsSolid(materials[slot])) slots |= 1u << slot;
            }
            return slots;
        }

        /// <summary>True when a material of the set is masked (<see cref="IsMasked"/>).</summary>
        public static bool AnyMasked(Material[] materials)
        {
            if (materials == null) return false;

            foreach (Material material in materials)
            {
                if (IsMasked(material)) return true;
            }
            return false;
        }

        /// <summary>True for a material pass that only virtual geometry draws.</summary>
        public static bool IsVirtualGeometryPass(string lightMode)
        {
            return lightMode == ResolvePassName || lightMode == MaskedVisibilityPassName ||
                lightMode == MaskedShadowPassName || lightMode == MaskedPagesPassName || lightMode == ShadeCopyPassName;
        }

        /// <summary>
        /// True when virtual geometry can shade the material: it has the <see cref="ResolvePassName"/> pass or a compute
        /// form (<see cref="ShadeCopyPassName"/>). A player build leaves the pixel pass out when the compute form covers it.
        /// </summary>
        public static bool HasResolve(Material material)
        {
            return material.FindPass(ResolvePassName) >= 0 || material.FindPass(ShadeCopyPassName) >= 0;
        }

        /// <summary>
        /// The reason why virtual geometry cannot draw a material, or null. Virtual geometry draws opaque and masked
        /// materials with a <see cref="ResolvePassName"/> pass, with one or both faces; not transparent materials, not
        /// materials that cull front faces, and not materials with a keyword of <see cref="UnsupportedKeywordsTag"/>.
        /// </summary>
        public static string Issue(Material material)
        {
            if (material == null) return "A material slot has no material.";

            if (!HasResolve(material))
            {
                return $"Material '{material.name}' has no {ResolvePassName} pass.";
            }
            if (!HasMeshGBufferPass(material.shader))
            {
                return $"Material '{material.name}' has no {MeshGBufferLightMode} pass, so its meshes would get other " +
                    "lighting than its virtual geometry.";
            }
            if (material.renderQueue > (int)RenderQueue.GeometryLast ||
                (material.HasFloat("_Surface") && material.GetFloat("_Surface") > 0.5f))
            {
                return $"Material '{material.name}' is transparent.";
            }
            if (material.HasFloat("_Cull") && Mathf.RoundToInt(material.GetFloat("_Cull")) == (int)CullMode.Front)
            {
                return $"Material '{material.name}' culls its front faces.";
            }
            string keywords = GetShaderTag(material, UnsupportedKeywordsTag);
            foreach (string keyword in keywords.Split(' ', StringSplitOptions.RemoveEmptyEntries))
            {
                if (material.IsKeywordEnabled(keyword))
                {
                    return $"Material '{material.name}' uses {keyword}, which its virtual geometry passes do not draw.";
                }
            }
            return null;
        }
    }
}
