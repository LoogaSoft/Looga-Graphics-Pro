#if UNITY_EDITOR
using UnityEditor;
using UnityEngine;
using UnityEngine.Rendering;

namespace LoogaSoft.VirtualGeometry
{
    /// <summary>How the import settings of a model or a mesh asset change the project rule of virtual geometry.</summary>
    public enum VgMeshOverride
    {
        /// <summary>The project rule decides.</summary>
        ProjectRule,

        /// <summary>Every static mesh of the asset gets virtual geometry, also below the minimum triangle count.</summary>
        Always,

        /// <summary>No mesh of the asset gets virtual geometry.</summary>
        Never
    }

    /// <summary>
    /// The project rule of virtual geometry (Project Settings > LoogaSoft > Virtual Geometry). A static mesh with at
    /// least the minimum triangle count gets virtual geometry data (<see cref="VgMeshes"/>). The import settings of each
    /// model or mesh asset can override the rule (<see cref="VgMeshOverride"/>).
    /// </summary>
    /// <remarks>
    /// The rule decides only which meshes get data. Whether an instance draws through virtual geometry also depends on
    /// its materials and its renderer (the caller checks them).
    /// </remarks>
    [FilePath("ProjectSettings/LoogaVirtualGeometry.asset", FilePathAttribute.Location.ProjectFolder)]
    public sealed class VgMeshRule : ScriptableSingleton<VgMeshRule>
    {
        // The importer user data of an override. Other user data belongs to other tools and is never overwritten.
        private const string UserDataPrefix = "LoogaVG:";

        [Tooltip("Static meshes get virtual geometry data by the rule. Off: only the import settings overrides " +
            "with Always and the .vgmesh files give data.")]
        [SerializeField] private bool _enabled = true;

        [Tooltip("The smallest triangle count of a mesh that gets virtual geometry. Small meshes gain little. Foliage " +
            "(leaf cards with opaque leaf geometry, meshes with a wind skeleton) ignores it.")]
        [Min(1)]
        [SerializeField] private int _minimumTriangles = 1000;

        [Tooltip("Small plants with leaf cards get two to four simpler far versions. Distant grass then draws faster into the " +
            "shadows. A change builds these meshes again.")]
        [SerializeField] private bool _coarsePlantShapes = true;

        // The largest side of the bounds of a small plant in meters, and the most bricks of its last level.
        private const float SmallPlantSize = 2f;
        private const int SmallPlantRootBricks = 2;

        /// <summary>True when the rule gives data to static meshes.</summary>
        public bool Enabled
        {
            get => _enabled;
            set => _enabled = value;
        }

        /// <summary>The smallest triangle count of a mesh that gets virtual geometry by the rule.</summary>
        public int MinimumTriangles
        {
            get => _minimumTriangles;
            set => _minimumTriangles = Mathf.Max(1, value);
        }

        /// <summary>
        /// True (default): small plants (voxel bricks, bounds of at most 2 m) get coarser voxel levels than Unreal Nanite
        /// (<see cref="VgMeshSettings.RootBricks"/>). A change reaches loaded plants at once
        /// (<see cref="VgMeshes.SettingsChanged"/>), or after the background build when the data is not stored yet.
        /// </summary>
        public bool CoarsePlantShapes
        {
            get => _coarsePlantShapes;
            set
            {
                if (_coarsePlantShapes == value) return;

                _coarsePlantShapes = value;
                VgMeshes.NotifySettingsChanged();
            }
        }

        /// <summary>The <see cref="VgMeshSettings.RootBricks"/> of a mesh by the rule.</summary>
        internal static int GetRootBricks(Mesh mesh, in VgMeshSettings settings)
        {
            if (!instance._coarsePlantShapes || !settings.VoxelBricks) return 0;

            Vector3 size = mesh.bounds.size;
            return Mathf.Max(size.x, Mathf.Max(size.y, size.z)) <= SmallPlantSize ? SmallPlantRootBricks : 0;
        }

        /// <summary>The build settings of the rule. The error of 1 pixel is a draw setting, not a build setting.</summary>
        public static VgMeshSettings BuildSettings => VgMeshSettings.Default;

        /// <summary>
        /// The build settings for a mesh whose materials include a masked one (<see cref="VgMaterials.IsMasked"/>):
        /// <see cref="VgMeshSettings.Masked"/> with voxel bricks (foliage: as the Unreal Nanite voxel shape preservation,
        /// the far levels of leaves and twigs are voxels). Otherwise <see cref="BuildSettings"/>.
        /// </summary>
        public static VgMeshSettings GetBuildSettings(bool masked)
        {
            if (!masked) return BuildSettings;

            VgMeshSettings settings = VgMeshSettings.Masked;
            settings.VoxelBricks = true;
            return settings;
        }

        /// <summary>
        /// The build settings for a mesh whose materials carry a Looga wind skeleton (WIND_VG_PLAN.md). UV channel 1 holds
        /// the skeleton element of each vertex as a texel centre of the skeleton grid (LoogaWindSkeletonBaker); it
        /// encodes as an index (fixed point with a step of at most half a grid cell, never blended by the simplifier), so
        /// floor(uv x grid) gives the exact element.
        /// The per-cluster code ranges keep it to a few bits (a cluster spans few elements).
        /// </summary>
        /// <param name="masked">Whether the materials include a masked one.</param>
        /// <param name="windSkeletonGrid">The grid width and height (_WindSkeletonGrid.xy).</param>
        public static VgMeshSettings GetBuildSettings(bool masked, Vector2 windSkeletonGrid)
        {
            VgMeshSettings settings = GetBuildSettings(masked);
            settings.Uv1Encoding = VgAttributeEncoding.Index;
            settings.Uv1Step = 0.5f / Mathf.Max(1f, Mathf.Max(windSkeletonGrid.x, windSkeletonGrid.y));
            return settings;
        }

        /// <summary>Writes the rule to its project settings file.</summary>
        public void SaveSettings()
        {
            Save(true);
        }

        #region Check
        /// <summary>
        /// Returns null when the mesh gets virtual geometry data, or the reason why it does not.
        /// </summary>
        /// <param name="foliage">
        /// True for foliage: a mesh with leaf cards that build as opaque leaf geometry, or a mesh with a wind skeleton.
        /// Then the minimum triangle count does not apply. Unreal enables Nanite on foliage where it can, and the leaf
        /// cutout adds triangles.
        /// </param>
        public static string Check(Mesh mesh, bool foliage = false)
        {
            if (mesh == null) return "There is no mesh.";

            VgMeshOverride value = GetOverride(mesh);
            if (value == VgMeshOverride.Never)
            {
                return $"The import settings of '{mesh.name}' turn virtual geometry off.";
            }
            if (value == VgMeshOverride.ProjectRule && !instance._enabled)
            {
                return "The project rule of virtual geometry is off.";
            }
            for (int subMesh = 0; subMesh < mesh.subMeshCount; subMesh++)
            {
                if (mesh.GetTopology(subMesh) != MeshTopology.Triangles)
                {
                    return $"Sub-mesh {subMesh} of '{mesh.name}' is not a triangle list.";
                }
            }
            if (mesh.blendShapeCount > 0) return $"'{mesh.name}' has blend shapes.";
            if (mesh.bindposeCount > 0 || mesh.HasVertexAttribute(VertexAttribute.BlendIndices))
            {
                return $"'{mesh.name}' is a skinned mesh.";
            }

            long triangles = TriangleCount(mesh);
            if (value == VgMeshOverride.ProjectRule && !foliage && triangles < instance._minimumTriangles)
            {
                return $"'{mesh.name}' has {triangles} triangles. The project rule starts at " +
                    $"{instance._minimumTriangles}.";
            }
            return triangles > 0 ? null : $"'{mesh.name}' has no triangles.";
        }

        /// <summary>The number of triangles in all triangle sub-meshes. It works also for meshes without CPU data.</summary>
        public static long TriangleCount(Mesh mesh)
        {
            long triangles = 0;
            for (int subMesh = 0; subMesh < mesh.subMeshCount; subMesh++)
            {
                if (mesh.GetTopology(subMesh) == MeshTopology.Triangles)
                {
                    triangles += mesh.GetIndexCount(subMesh) / 3;
                }
            }
            return triangles;
        }
        #endregion

        #region Override
        /// <summary>The override of the asset that holds the mesh. A mesh that is not an asset uses the rule.</summary>
        public static VgMeshOverride GetOverride(Mesh mesh)
        {
            string path = AssetDatabase.GetAssetPath(mesh);
            return string.IsNullOrEmpty(path) ? VgMeshOverride.ProjectRule : GetOverride(AssetImporter.GetAtPath(path));
        }

        /// <summary>The override in the user data of an importer.</summary>
        public static VgMeshOverride GetOverride(AssetImporter importer)
        {
            string data = importer != null ? importer.userData : null;
            if (data == UserDataPrefix + VgMeshOverride.Always) return VgMeshOverride.Always;
            if (data == UserDataPrefix + VgMeshOverride.Never) return VgMeshOverride.Never;
            return VgMeshOverride.ProjectRule;
        }

        /// <summary>False when the importer user data holds data of another tool.</summary>
        public static bool CanStoreOverride(AssetImporter importer)
        {
            return importer != null && (string.IsNullOrEmpty(importer.userData) ||
                importer.userData.StartsWith(UserDataPrefix));
        }

        /// <summary>
        /// Sets the override in the importer user data. The caller saves and imports the asset again. Returns false
        /// when the user data holds data of another tool.
        /// </summary>
        public static bool TrySetOverride(AssetImporter importer, VgMeshOverride value)
        {
            if (!CanStoreOverride(importer)) return false;

            importer.userData = value == VgMeshOverride.ProjectRule ? string.Empty : UserDataPrefix + value;
            return true;
        }
        #endregion
    }
}
#endif
