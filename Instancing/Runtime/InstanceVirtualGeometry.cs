using LoogaSoft.VirtualGeometry;
using UnityEngine;

namespace LoogaSoft.Instancing
{
    /// <summary>
    /// Draws the instances of this prototype through virtual geometry. Put it on the root of a prototype prefab and
    /// assign the baked mesh (a .vgmesh asset made from the LOD0 mesh). Looga Instancing reads it when it compiles the
    /// prefab. Views that virtual geometry does not draw (reflection probes, previews, other shadow renderers) and
    /// platforms without it draw the meshes of the prefab.
    /// </summary>
    /// <remarks>
    /// Requirements: LOD0 has one mesh renderer, the baked mesh has one material slot for each of its submeshes, and
    /// each material has a VgResolve pass. Otherwise the prefab draws its meshes and the compiler reports a warning.
    /// Virtual geometry selects its own detail level, so the LOD group and the view distance do not apply to it.
    /// </remarks>
    [DisallowMultipleComponent]
    [AddComponentMenu("LoogaSoft/Instancing/Instance Virtual Geometry")]
    public sealed class InstanceVirtualGeometry : MonoBehaviour
    {
        [Tooltip("The virtual geometry of the LOD0 mesh (Assets > Create > LoogaSoft > Virtual Geometry Mesh).")]
        [SerializeField] private VgMeshAsset _mesh;

        [Tooltip("Shadow bias along the light only, with no normal inset. Use it for meshes with split normals on " +
            "hard edges: a normal inset can let light through the seams.")]
        [SerializeField] private bool _shadowBiasAlongLight;

        /// <summary>The baked virtual geometry, or null.</summary>
        public VgMeshAsset Mesh
        {
            get => _mesh;
            set => _mesh = value;
        }

        /// <summary>See <see cref="VgInstance.ShadowBiasAlongLight"/>.</summary>
        public bool ShadowBiasAlongLight
        {
            get => _shadowBiasAlongLight;
            set => _shadowBiasAlongLight = value;
        }
    }
}
