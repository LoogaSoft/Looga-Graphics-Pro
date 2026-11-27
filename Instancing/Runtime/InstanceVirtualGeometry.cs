using LoogaSoft.VirtualGeometry;
using UnityEngine;

namespace LoogaSoft.Instancing
{
    /// <summary>How a prototype with an <see cref="InstanceVirtualGeometry"/> component uses virtual geometry.</summary>
    public enum InstanceVirtualGeometryMode
    {
        /// <summary>
        /// Virtual geometry when the prototype can use it: the baked mesh of the component, or else the automatic data of
        /// the LOD0 meshes (<see cref="VgMeshes"/>).
        /// </summary>
        Automatic,

        /// <summary>The instances always draw their meshes.</summary>
        Off
    }

    /// <summary>
    /// Changes how the instances of this prototype use virtual geometry. Without this component, Looga Instancing uses
    /// virtual geometry automatically when every LOD0 mesh has virtual geometry data (the project rule, <c>VgMeshRule</c>)
    /// and every material can draw through it. Put the component on the root of a prototype prefab to turn virtual
    /// geometry off, to assign a baked mesh (a .vgmesh asset made from the LOD0 mesh) or to change the shadow bias.
    /// Views that virtual geometry does not draw (reflection probes, previews, other shadow renderers) and platforms
    /// without it draw the meshes of the prefab.
    /// </summary>
    /// <remarks>
    /// Requirements: no shadows-only renderer in LOD0, each material has a VgResolve pass, and no material moves the
    /// vertices. A baked mesh needs one mesh renderer in LOD0 and one material slot for each of its submeshes. When a
    /// requirement fails, the prefab draws its meshes and the compiler reports a warning. Virtual geometry selects its own
    /// detail level, so the LOD group and the view distance do not apply to it.
    /// </remarks>
    [DisallowMultipleComponent]
    [AddComponentMenu("LoogaSoft/Instancing/Instance Virtual Geometry")]
    public sealed class InstanceVirtualGeometry : MonoBehaviour
    {
        [Tooltip("Automatic: virtual geometry when the prototype can use it. Off: the instances always draw their meshes.")]
        [SerializeField] private InstanceVirtualGeometryMode _mode = InstanceVirtualGeometryMode.Automatic;

        [Tooltip("Optional. The baked virtual geometry of the LOD0 mesh (Assets > Create > LoogaSoft > Virtual Geometry " +
            "Mesh). Empty: the automatic data of the LOD0 meshes.")]
        [SerializeField] private VgMeshAsset _mesh;

        [Tooltip("Shadow bias along the light only, with no normal inset. Use it for meshes with split normals on " +
            "hard edges: a normal inset can let light through the seams.")]
        [SerializeField] private bool _shadowBiasAlongLight;

        /// <summary>How the prototype uses virtual geometry.</summary>
        public InstanceVirtualGeometryMode Mode
        {
            get => _mode;
            set => _mode = value;
        }

        /// <summary>The baked virtual geometry, or null for the automatic data.</summary>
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
