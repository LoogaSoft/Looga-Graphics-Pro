using System;
using LoogaSoft.VirtualGeometry;
using UnityEngine;
using UnityEngine.Rendering;

namespace LoogaSoft.Instancing
{
    public sealed partial class InstancePrototype
    {
        // The material pass of the virtual geometry resolve. It must be equal to VgScene.ResolvePassName (Looga Virtual
        // Geometry Rendering). A virtual geometry test checks this.
        internal const string VirtualGeometryResolvePass = "VgResolve";

        // The masked material passes of the virtual geometry rasters, equal to VgScene.MaskedVisibilityPassName and
        // VgScene.MaskedShadowPassName (checked by the same test).
        internal const string VirtualGeometryMaskedVisibilityPass = "VgVisibilityMasked";
        internal const string VirtualGeometryMaskedShadowPass = "VgShadowCasterMasked";

        /// <summary>True for a material pass that only virtual geometry draws (the instance renderer never draws it).
        /// </summary>
        internal static bool IsVirtualGeometryPass(string lightMode)
        {
            return lightMode == VirtualGeometryResolvePass || lightMode == VirtualGeometryMaskedVisibilityPass ||
                lightMode == VirtualGeometryMaskedShadowPass;
        }

        /// <summary>The virtual geometry of a prototype: the baked LOD0 mesh with its materials.</summary>
        internal sealed class VirtualGeometryPart
        {
            internal readonly VgMeshAsset Asset;
            internal readonly VgMeshData Mesh;
            internal readonly Material[] Materials;
            internal readonly Matrix4x4 Local;
            internal readonly bool CastShadows;
            internal readonly bool ShadowBiasAlongLight;
            internal readonly uint RenderingLayers;

            internal VirtualGeometryPart(VgMeshAsset asset, Material[] materials, Matrix4x4 local, bool castShadows,
                bool shadowBiasAlongLight, uint renderingLayers)
            {
                Asset = asset;
                Mesh = asset.Data;
                Materials = materials;
                Local = local;
                CastShadows = castShadows;
                ShadowBiasAlongLight = shadowBiasAlongLight;
                RenderingLayers = renderingLayers;
            }

            internal VgInstance CreateInstance(Matrix4x4 transform, int layer, bool castShadows)
            {
                return new VgInstance
                {
                    Mesh = Mesh,
                    LocalToWorld = transform * Local,
                    Materials = Materials,
                    CastShadows = castShadows && CastShadows,
                    ShadowBiasAlongLight = ShadowBiasAlongLight,
                    Layer = layer,
                    RenderingLayerMask = RenderingLayers
                };
            }
        }

        /// <summary>The virtual geometry of the prototype, or null.</summary>
        internal VirtualGeometryPart VirtualGeometry { get; private set; }

        /// <summary>The reason why the prototype does not use the virtual geometry of its source, or null.</summary>
        internal string VirtualGeometryIssue { get; private set; }

        /// <summary>
        /// True when the instances draw through virtual geometry while a virtual geometry renderer is attached (see
        /// <see cref="InstanceVirtualGeometryHost"/>). The prototype keeps its meshes for the other views.
        /// </summary>
        public bool UsesVirtualGeometry => VirtualGeometry != null;

        /// <summary>
        /// Returns a prototype whose instances draw through virtual geometry (see <see cref="InstanceVirtualGeometry"/>).
        /// Null returns a prototype without virtual geometry. Source assets remain unchanged.
        /// </summary>
        /// <param name="mesh">The virtual geometry of the LOD0 mesh.</param>
        /// <param name="shadowBiasAlongLight">See <see cref="VgInstance.ShadowBiasAlongLight"/>.</param>
        /// <exception cref="NotSupportedException">The mesh does not match the LOD0 parts of the prototype.</exception>
        public InstancePrototype WithVirtualGeometry(VgMeshAsset mesh, bool shadowBiasAlongLight = false)
        {
            VirtualGeometryPart part = null;
            if (mesh != null && !TryCreateVirtualGeometry(mesh, shadowBiasAlongLight, out part, out string reason))
            {
                throw new NotSupportedException(reason);
            }
            InstancePrototype result = WithLodBias(LodBias);
            result.VirtualGeometry = part;
            result.VirtualGeometryIssue = null;
            return result;
        }

        private void CopyVirtualGeometry(InstancePrototype target)
        {
            target.VirtualGeometry = VirtualGeometry;
            target.VirtualGeometryIssue = VirtualGeometryIssue;
        }

        // Reads the InstanceVirtualGeometry component of the source root. A problem keeps the meshes and records the
        // reason, which the compiler reports as a warning.
        private void ApplySourceVirtualGeometry(GameObject source)
        {
            if (!source.TryGetComponent(out InstanceVirtualGeometry settings) || !settings.enabled) return;

            VirtualGeometryPart part = null;
            string reason = "The Instance Virtual Geometry component has no mesh.";
            if (settings.Mesh != null &&
                TryCreateVirtualGeometry(settings.Mesh, settings.ShadowBiasAlongLight, out part, out reason))
            {
                VirtualGeometry = part;
                return;
            }

            VirtualGeometryIssue = reason + " The meshes draw instead.";
            Debug.LogWarning($"Looga Instancing: '{source.name}' does not use virtual geometry. " +
                VirtualGeometryIssue, source);
        }

        private bool TryCreateVirtualGeometry(VgMeshAsset asset, bool shadowBiasAlongLight, out VirtualGeometryPart part,
            out string reason)
        {
            part = null;
            VgMeshData data = asset.Data;
            if (data == null || data.Clusters == null || data.Clusters.Length == 0)
            {
                reason = $"'{asset.name}' holds no virtual geometry. Assign its source mesh in the import settings.";
                return false;
            }

            // The LOD0 parts of the first mesh level: one renderer, one part for each submesh.
            Mesh mesh = null;
            Matrix4x4 local = default;
            Material[] materials = null;
            bool castShadows = false;
            uint renderingLayers = 0;
            foreach (Part item in Parts)
            {
                if (item.Lod != 0 || item.MeshLevel != 0) continue;

                if (mesh == null)
                {
                    mesh = item.Mesh;
                    local = item.Local;
                    materials = new Material[mesh.subMeshCount];
                    renderingLayers = item.RenderingLayers;
                }
                else if (item.Mesh != mesh || item.Local != local)
                {
                    reason = "Virtual geometry needs one mesh renderer in LOD0.";
                    return false;
                }
                if (item.Shadows == ShadowCastingMode.ShadowsOnly)
                {
                    reason = "Virtual geometry cannot draw a shadows-only renderer.";
                    return false;
                }
                materials[item.Submesh] = item.Material;
                castShadows |= item.Shadows != ShadowCastingMode.Off;
            }
            if (mesh == null)
            {
                reason = "The prototype has no LOD0 mesh.";
                return false;
            }
            if (materials.Length != data.MaterialCount)
            {
                reason = $"'{asset.name}' has {data.MaterialCount} material slots, but '{mesh.name}' has " +
                    $"{materials.Length} submeshes.";
                return false;
            }
            foreach (Material material in materials)
            {
                if (material != null && material.FindPass(VirtualGeometryResolvePass) >= 0) continue;

                reason = $"Material '{(material ? material.name : "none")}' has no {VirtualGeometryResolvePass} pass.";
                return false;
            }
            if (!BoundsMatch(data, mesh.bounds))
            {
                reason = $"'{asset.name}' was not built from '{mesh.name}' (the bounds are different).";
                return false;
            }

            part = new VirtualGeometryPart(asset, materials, local, castShadows, shadowBiasAlongLight, renderingLayers);
            reason = null;
            return true;
        }

        // The baked positions are on a grid, so the bounds can differ by some grid steps and a small part of the size.
        private static bool BoundsMatch(VgMeshData data, Bounds bounds)
        {
            float tolerance = bounds.size.magnitude * 0.01f + data.PositionStep * 4f + 0.001f;
            return (data.Bounds.min - bounds.min).magnitude <= tolerance &&
                (data.Bounds.max - bounds.max).magnitude <= tolerance;
        }
    }
}
