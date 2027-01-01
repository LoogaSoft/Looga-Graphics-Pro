using UnityEngine;

namespace LoogaSoft.VirtualGeometry
{
    /// <summary>
    /// One virtual geometry instance for the GPU scene (VgScene.Add in LoogaSoft.VirtualGeometry.Rendering). The type
    /// is in the runtime assembly, so systems without a rendering reference (Looga Instancing) can describe instances.
    /// </summary>
    public struct VgInstance
    {
        /// <summary>The baked mesh. Instances of equal data (same source hash) share one copy on the GPU.</summary>
        public VgMeshData Mesh;

        /// <summary>The object-to-world matrix.</summary>
        public Matrix4x4 LocalToWorld;

        /// <summary>One material for each material slot of the mesh.</summary>
        public Material[] Materials;

        /// <summary>True when the instance casts shadows. Its changes then mark the shadow pages under it.</summary>
        public bool CastShadows;

        /// <summary>
        /// Shadow bias along the light only, with no normal inset. Use it for meshes with split normals on hard edges
        /// (generated rock): a normal inset moves the copies of an edge apart, and light comes through the seams.
        /// </summary>
        public bool ShadowBiasAlongLight;

        /// <summary>
        /// The camera distance in meters past which the instance does not draw, and casts no shadow. 0: no limit. The scene keeps
        /// it in steps of about 0.5 %, rounded up, up to 64 km.
        /// </summary>
        public float ViewDistance;

        /// <summary>
        /// The camera distance in meters past which the instance casts no shadow. 0, or a distance past <see cref="ViewDistance"/>:
        /// the shadow ends with the instance.
        /// </summary>
        public float ShadowDistance;

        /// <summary>The GameObject layer (0 to 31), for camera culling masks.</summary>
        public int Layer;

        /// <summary>The rendering layer mask, for light and shadow layers.</summary>
        public uint RenderingLayerMask;

        /// <summary>
        /// Four values for the materials of this instance, as per-instance custom data. A VgResolve pass reads them with
        /// <c>VgResolveCustomData</c> (LoogaVgResolve.hlsl). Virtual geometry does not use them itself.
        /// </summary>
        public Vector4 CustomData;
    }
}
