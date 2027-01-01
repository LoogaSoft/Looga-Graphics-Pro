using System;
using System.Collections.Generic;
using LoogaSoft.VirtualGeometry;
using UnityEngine;
using UnityEngine.Rendering;

namespace LoogaSoft.Instancing
{
    public sealed partial class InstancePrototype
    {
        // The material passes of virtual geometry (VgMaterials, Looga Virtual Geometry Runtime).
        internal const string VirtualGeometryResolvePass = VgMaterials.ResolvePassName;
        internal const string VirtualGeometryMaskedVisibilityPass = VgMaterials.MaskedVisibilityPassName;
        internal const string VirtualGeometryMaskedShadowPass = VgMaterials.MaskedShadowPassName;

        // Materials with this tag read per-instance data. Virtual geometry instances carry only the Data channel
        // (_LoogaInstanceData as VgInstance.CustomData).
        private const string InstanceAppearanceTag = "LoogaInstanceAppearance";
        private const string InstanceAppearanceData = "Data";
        private static readonly int CanopyDepthId = Shader.PropertyToID("_CanopyDepth");
        private static readonly int CrownNormalsId = Shader.PropertyToID("_CrownNormals");
        private static readonly int CrownNormalsBakedId = Shader.PropertyToID("_CrownNormalsBaked");

        /// <summary>True for a material pass that only virtual geometry draws (the instance renderer never draws it).
        /// </summary>
        internal static bool IsVirtualGeometryPass(string lightMode)
        {
            return VgMaterials.IsVirtualGeometryPass(lightMode);
        }

        /// <summary>The virtual geometry of one LOD0 mesh renderer of a prototype, with its materials.</summary>
        internal sealed class VirtualGeometryPart
        {
            // The baked asset of an InstanceVirtualGeometry component, or null for the automatic data.
            internal readonly VgMeshAsset Asset;
            internal readonly VgMeshData Mesh;
            internal readonly Material[] Materials;
            internal readonly Matrix4x4 Local;
            // The largest axis scale of Local.
            internal readonly float LocalScale;
            internal readonly bool CastShadows;
            internal readonly bool ShadowBiasAlongLight;
            internal readonly uint RenderingLayers;

            internal VirtualGeometryPart(VgMeshAsset asset, VgMeshData mesh, Material[] materials, Matrix4x4 local,
                bool castShadows, bool shadowBiasAlongLight, uint renderingLayers)
            {
                Asset = asset;
                Mesh = mesh;
                Materials = materials;
                Local = local;
                Vector3 scale = local.lossyScale;
                LocalScale = Mathf.Max(Mathf.Abs(scale.x), Mathf.Abs(scale.y), Mathf.Abs(scale.z));
                CastShadows = castShadows;
                ShadowBiasAlongLight = shadowBiasAlongLight;
                RenderingLayers = renderingLayers;
            }

            // customData: the per-instance material data (InstanceAppearance.Custom, _LoogaInstanceData).
            // viewDistance and shadowDistance: see VgInstance.
            internal VgInstance CreateInstance(Matrix4x4 transform, int layer, bool castShadows, float viewDistance,
                float shadowDistance, Vector4 customData)
            {
                return new VgInstance
                {
                    Mesh = Mesh,
                    LocalToWorld = transform * Local,
                    Materials = Materials,
                    CastShadows = castShadows && CastShadows,
                    ShadowBiasAlongLight = ShadowBiasAlongLight,
                    ViewDistance = viewDistance,
                    ShadowDistance = shadowDistance,
                    Layer = layer,
                    RenderingLayerMask = RenderingLayers,
                    CustomData = customData
                };
            }
        }

        // The LOD0 parts of one mesh renderer while the route is checked.
        private sealed class RendererParts
        {
            public Mesh Mesh;
            public Matrix4x4 Local;
            public Material[] Materials;
            public bool CastShadows;
            public uint RenderingLayers;
        }

        // The virtual geometry parts that can draw each entry of Parts, and the parts that they belong to.
        private int[][] _virtualPartsOfPart;
        private VirtualGeometryPart[] _virtualPartsSource;

        /// <summary>
        /// The virtual geometry parts that draw a LOD0 part: the same local transform and material. More than one when
        /// meshes share both.
        /// </summary>
        internal int[] GetVirtualGeometryParts(int part)
        {
            if (!ReferenceEquals(_virtualPartsSource, VirtualGeometry))
            {
                _virtualPartsSource = VirtualGeometry;
                _virtualPartsOfPart = new int[Parts.Length][];
            }
            int[] found = _virtualPartsOfPart[part];
            if (found != null) return found;

            var indices = new List<int>();
            for (int index = 0; index < VirtualGeometry.Length; index++)
            {
                if (VirtualGeometry[index].Local == Parts[part].Local &&
                    Array.IndexOf(VirtualGeometry[index].Materials, Parts[part].Material) >= 0) indices.Add(index);
            }
            return _virtualPartsOfPart[part] = indices.ToArray();
        }

        /// <summary>The virtual geometry parts of the prototype (one for each LOD0 mesh renderer), or null.</summary>
        internal VirtualGeometryPart[] VirtualGeometry { get; private set; }

        /// <summary>The reason why the prototype draws its meshes instead of virtual geometry, or null.</summary>
        internal string VirtualGeometryIssue { get; private set; }

        /// <summary>
        /// True when the issue comes from an <see cref="InstanceVirtualGeometry"/> component (the compiler reports a
        /// warning). An automatic fallback is an Info diagnostic.
        /// </summary>
        internal bool VirtualGeometryIssueIsWarning { get; private set; }

        /// <summary>
        /// True when the instances draw through virtual geometry while a virtual geometry renderer is attached (see
        /// <see cref="InstanceVirtualGeometryHost"/>). The prototype keeps its meshes for the other views.
        /// </summary>
        public bool UsesVirtualGeometry => VirtualGeometry != null;

        /// <summary>
        /// Returns a prototype whose instances draw through a baked virtual geometry mesh (see
        /// <see cref="InstanceVirtualGeometry"/>). Null returns a prototype without virtual geometry. Source assets remain
        /// unchanged.
        /// </summary>
        /// <param name="mesh">The virtual geometry of the LOD0 mesh.</param>
        /// <param name="shadowBiasAlongLight">See <see cref="VgInstance.ShadowBiasAlongLight"/>.</param>
        /// <exception cref="NotSupportedException">The mesh does not match the LOD0 parts of the prototype.</exception>
        public InstancePrototype WithVirtualGeometry(VgMeshAsset mesh, bool shadowBiasAlongLight = false)
        {
            VirtualGeometryPart[] parts = null;
            if (mesh != null && !TryCreateVirtualGeometry(mesh, shadowBiasAlongLight, out parts, out string reason))
            {
                throw new NotSupportedException(reason);
            }
            InstancePrototype result = WithLodBias(LodBias);
            result.VirtualGeometry = parts;
            result.VirtualGeometryIssue = null;
            result.VirtualGeometryIssueIsWarning = false;
            return result;
        }

        private void CopyVirtualGeometry(InstancePrototype target)
        {
            target.VirtualGeometry = VirtualGeometry;
            target.VirtualGeometryIssue = VirtualGeometryIssue;
            target.VirtualGeometryIssueIsWarning = VirtualGeometryIssueIsWarning;
#if UNITY_EDITOR
            target._settingsVersion = _settingsVersion;
#endif
        }

        // The route of a new prototype: the InstanceVirtualGeometry component when the root has one, else the automatic
        // data. A component problem keeps the meshes with a warning. An automatic fallback keeps the meshes quietly.
        private void ApplySourceVirtualGeometry(GameObject source)
        {
#if UNITY_EDITOR
            _settingsVersion = VgMeshes.SettingsVersion;
#endif
            InstanceVirtualGeometry settings = null;
            bool component = source.TryGetComponent(out settings) && settings.enabled;
            if (component && settings.Mode == InstanceVirtualGeometryMode.Off)
            {
                VirtualGeometryIssue = "The Instance Virtual Geometry component turns virtual geometry off.";
                return;
            }

            VgMeshAsset asset = component ? settings.Mesh : null;
            bool alongLight = component && settings.ShadowBiasAlongLight;
            if (TryCreateVirtualGeometry(asset, alongLight, out VirtualGeometryPart[] parts, out string reason))
            {
                VirtualGeometry = parts;
                return;
            }

            VirtualGeometryIssue = reason + " The meshes draw instead.";
            VirtualGeometryIssueIsWarning = component;
            if (component)
            {
                Debug.LogWarning($"Looga Instancing: '{source.name}' does not use virtual geometry. " +
                    VirtualGeometryIssue, source);
            }
        }

        /// <summary>
        /// Checks the route again after the background queue stored the virtual geometry of a mesh
        /// (<see cref="VgMeshes.DataBuilt"/>): only an automatic fallback of a prototype whose LOD0 uses the mesh. True
        /// when the prototype now draws through virtual geometry.
        /// </summary>
        internal bool RetryVirtualGeometry(Mesh mesh)
        {
            if (VirtualGeometry != null || VirtualGeometryIssueIsWarning || Source == null) return false;

            bool usesMesh = false;
            foreach (Part part in Parts)
            {
                usesMesh |= part.Lod == 0 && part.MeshLevel == 0 && part.Mesh == mesh;
            }
            if (!usesMesh) return false;

            VirtualGeometryIssue = null;
            ApplySourceVirtualGeometry(Source);
            return VirtualGeometry != null;
        }

#if UNITY_EDITOR
        // The VgMeshes.SettingsVersion of the automatic data.
        private int _settingsVersion;

        /// <summary>
        /// Takes the automatic data again after a build setting of the project rule changed
        /// (<see cref="VgMeshes.SettingsChanged"/>). While the new data waits in the background queue, the prototype keeps
        /// its data and a later call tries again.
        /// </summary>
        internal void UpdateVirtualGeometry()
        {
            if (_settingsVersion == VgMeshes.SettingsVersion || VirtualGeometry == null || VirtualGeometry[0].Asset) return;
            if (!TryCreateVirtualGeometry(null, VirtualGeometry[0].ShadowBiasAlongLight, out VirtualGeometryPart[] parts,
                out _)) return;

            _settingsVersion = VgMeshes.SettingsVersion;
            for (int part = 0; part < parts.Length; part++)
            {
                if (parts[part].Mesh.SourceHash == VirtualGeometry[part].Mesh.SourceHash) continue;

                VirtualGeometry = parts;
                return;
            }
        }
#endif

        // Checks the LOD0 renderers, their materials and motion first, so a mesh that cannot draw through virtual
        // geometry never builds automatic data.
        private bool TryCreateVirtualGeometry(VgMeshAsset asset, bool shadowBiasAlongLight,
            out VirtualGeometryPart[] parts, out string reason)
        {
            parts = null;
            if (!TryCollectLod0(out List<RendererParts> renderers, out reason)) return false;

            if (asset != null && renderers.Count != 1)
            {
                reason = "A baked virtual geometry mesh needs one mesh renderer in LOD0.";
                return false;
            }
            // Skeleton wind draws through virtual geometry as skinning (a bone palette, WIND_VG_PLAN.md). A prototype
            // without a skeleton that moves its vertices keeps the meshes.
            if (Deforms && !DeformsAsSkeletonTree())
            {
                reason = "A material or the material profile moves the vertices (wind or vertex animation).";
                return false;
            }
            foreach (RendererParts renderer in renderers)
            {
                foreach (Material material in renderer.Materials)
                {
                    reason = VgMaterials.Issue(material);
                    if (reason != null) return false;
                    string appearance = InstanceShaderInspection.GetTag(material, InstanceAppearanceTag);
                    if (!string.IsNullOrEmpty(appearance) && appearance != InstanceAppearanceData)
                    {
                        reason = $"Material '{material.name}' reads per-instance data ({InstanceAppearanceTag} = " +
                            $"{appearance}). Virtual geometry instances carry only {InstanceAppearanceData}.";
                        return false;
                    }
                    if (UsesFittedCrown(material))
                    {
                        reason = $"Material '{material.name}' uses the canopy crown that Looga Instancing fits to each " +
                            "part. Virtual geometry instances do not have it.";
                        return false;
                    }
                }
            }

            var result = new VirtualGeometryPart[renderers.Count];
            for (int index = 0; index < renderers.Count; index++)
            {
                RendererParts renderer = renderers[index];
                if (!TryGetData(asset, renderer.Mesh, renderer.Materials, out VgMeshData data, out reason)) return false;
                if (renderer.Materials.Length != data.MaterialCount)
                {
                    string source = asset != null ? asset.name : renderer.Mesh.name;
                    reason = $"'{source}' has {data.MaterialCount} material slots, but '{renderer.Mesh.name}' has " +
                        $"{renderer.Materials.Length} submeshes.";
                    return false;
                }
                if (!BoundsMatch(data, renderer.Mesh.bounds))
                {
                    reason = $"'{(asset != null ? asset.name : "The virtual geometry")}' was not built from " +
                        $"'{renderer.Mesh.name}' (the bounds are different).";
                    return false;
                }
                result[index] = new VirtualGeometryPart(asset, data, renderer.Materials, renderer.Local,
                    renderer.CastShadows, shadowBiasAlongLight, renderer.RenderingLayers);
            }
            parts = result;
            reason = null;
            return true;
        }

        // True when a Looga foliage material reads the canopy crown (_CanopyCrown) that the instance renderer fits to the
        // submesh of each part: canopy depth from the crown (amount above 0, source 0), or crown normals that are not
        // baked. The virtual geometry resolve reads the material value only (LoogaFoliageVgResolvePass.hlsl).
        private static bool UsesFittedCrown(Material material)
        {
            if (!material.HasVector(CanopyDepthId)) return false;

            Vector4 depth = material.GetVector(CanopyDepthId);
            bool crownDepth = depth.x > 0f && depth.w < 0.5f;
            bool crownNormals = material.HasFloat(CrownNormalsId) && material.GetFloat(CrownNormalsId) > 0f &&
                !(material.HasFloat(CrownNormalsBakedId) && material.GetFloat(CrownNormalsBakedId) > 0.5f);
            return crownDepth || crownNormals;
        }

        // The LOD0 parts of the first mesh level, grouped by mesh renderer (one part for each submesh).
        private bool TryCollectLod0(out List<RendererParts> renderers, out string reason)
        {
            renderers = new List<RendererParts>();
            foreach (Part item in Parts)
            {
                if (item.Lod != 0 || item.MeshLevel != 0) continue;

                if (item.Shadows == ShadowCastingMode.ShadowsOnly)
                {
                    reason = "Virtual geometry cannot draw a shadows-only renderer.";
                    return false;
                }
                RendererParts renderer = renderers.Find(entry => entry.Mesh == item.Mesh && entry.Local == item.Local);
                if (renderer == null)
                {
                    renderer = new RendererParts
                    {
                        Mesh = item.Mesh,
                        Local = item.Local,
                        Materials = new Material[item.Mesh.subMeshCount],
                        RenderingLayers = item.RenderingLayers
                    };
                    renderers.Add(renderer);
                }
                renderer.Materials[item.Submesh] = item.Material;
                renderer.CastShadows |= item.Shadows != ShadowCastingMode.Off;
            }
            reason = renderers.Count == 0 ? "The prototype has no LOD0 mesh." : null;
            return reason == null;
        }

        // True when a LOD0 part moves its vertices with a Looga wind skeleton, and the material profile adds no bounds
        // padding of its own. The prototype is then one skinned tree, as a Nanite skeletal foliage asset: the other
        // moving LOD0 materials (plants that grow on the tree) follow the skeleton where their mesh carries its element
        // channel, and draw still where it does not. Their own vertex wind is not drawn. Virtual geometry draws only the
        // LOD0 parts; the coarser levels (impostors, billboards) keep their own motion in the views that draw the meshes.
        private bool DeformsAsSkeletonTree()
        {
            if (Profile && !Profile.IsStill(Source) && Profile.BoundsPadding > 0) return false;

            foreach (Part part in Parts)
            {
                if (part.Lod == 0 && part.MeshLevel == 0 && VgMaterials.HasWindSkeleton(part.Material)) return true;
            }
            return false;
        }

        // The automatic data follows the materials (VgMeshes.TryGet): the finer position grid and voxel bricks when a
        // material is masked, opaque leaf geometry for leaf cards, and the exact skeleton element channel when a material
        // has a wind skeleton (VgMeshRule.GetBuildSettings).
        private static bool TryGetData(VgMeshAsset asset, Mesh mesh, Material[] materials, out VgMeshData data,
            out string reason)
        {
            reason = null;
            if (asset == null) return VgMeshes.TryGet(mesh, materials, out data, out reason);

            data = asset.Data;
            if (data != null && data.Clusters != null && data.Clusters.Length > 0) return true;

            reason = $"'{asset.name}' holds no virtual geometry. Assign its source mesh in the import settings.";
            return false;
        }

        // The baked positions are on a grid, so the bounds can differ by some grid steps and a small part of the size.
        // Opaque leaf geometry (VgMeshData.OpaqueLeafSlots) is cut inside its cards, so its bounds only lie inside.
        private static bool BoundsMatch(VgMeshData data, Bounds bounds)
        {
            Bounds source = SourceBounds(data);
            float tolerance = bounds.size.magnitude * 0.01f + data.PositionStep * 4f + 0.001f;
            if (data.OpaqueLeafSlots != 0u)
            {
                Vector3 below = bounds.min - source.min;
                Vector3 above = source.max - bounds.max;
                return Mathf.Max(Mathf.Max(Mathf.Max(below.x, below.y), below.z),
                    Mathf.Max(Mathf.Max(above.x, above.y), above.z)) <= tolerance;
            }
            return (source.min - bounds.min).magnitude <= tolerance && (source.max - bounds.max).magnitude <= tolerance;
        }

        // The bounds of the level 0 triangle clusters: the source mesh. Coarser levels can reach out of them by up to
        // their error (the quadric builder places merged vertices at their optimal positions, as Unreal Nanite). Data
        // without level 0 triangles gives its own bounds.
        private static Bounds SourceBounds(VgMeshData data)
        {
            var bounds = new Bounds();
            bool any = false;
            VgClusters clusters = data.Clusters;
            for (int index = 0; index < clusters.Length; index++)
            {
                // By reference: a copy of each cluster took most of the time. The low byte of Level is the LevelIndex.
                ref readonly VgCluster cluster = ref clusters[index];
                if ((cluster.Level & 255u) != 0u || cluster.TriangleCount == 0) continue;

                var box = new Bounds(cluster.BoxCenter, cluster.BoxExtent * 2f);
                if (any) bounds.Encapsulate(box);
                else bounds = box;
                any = true;
            }
            return any ? bounds : data.Bounds;
        }
    }
}
