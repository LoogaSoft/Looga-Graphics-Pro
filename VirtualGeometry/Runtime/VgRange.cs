using UnityEngine;

namespace LoogaSoft.VirtualGeometry
{
    /// <summary>
    /// The place of a range of GPU-written instances in the shared instance store (Looga Instancing InstanceStore), as
    /// Unreal GPU Scene ranges. Virtual geometry reads the transforms there and keeps no copy.
    /// </summary>
    /// <remarks>
    /// A matrix is 12 floats (48 bytes): the four columns of a 3 x 4 affine matrix, three rows each. The matrices of a
    /// range follow each other. Each slot state is two words: bit 0 of the first word is 1 for a live instance.
    /// </remarks>
    public struct VgRangeStore
    {
        /// <summary>The byte address of the object-to-world matrix of the first instance. A multiple of 16.</summary>
        public int ObjectToWorldAddress;

        /// <summary>The byte address of the world-to-object matrix of the first instance. A multiple of 16.</summary>
        public int WorldToObjectAddress;

        /// <summary>The index of the slot state of the first instance.</summary>
        public int FirstSlotState;
    }

    /// <summary>
    /// A range of instances that a GPU pass writes (VgScene.AddRange in LoogaSoft.VirtualGeometry.Rendering). All
    /// instances of a range share the mesh, the materials and the flags. The type is in the runtime assembly, so systems
    /// without a rendering reference (Looga Instancing) can describe ranges.
    /// </summary>
    public struct VgRange
    {
        /// <summary>The baked mesh of all instances. Ranges and instances of equal data share one GPU copy.</summary>
        public VgMeshData Mesh;

        /// <summary>One material for each material slot of the mesh.</summary>
        public Material[] Materials;

        /// <summary>True when the instances cast shadows. A change of the range then marks the shadow pages under it.</summary>
        public bool CastShadows;

        /// <summary>Shadow bias along the light only (<see cref="VgInstance.ShadowBiasAlongLight"/>).</summary>
        public bool ShadowBiasAlongLight;

        /// <summary>The GameObject layer (0 to 31), for camera culling masks.</summary>
        public int Layer;

        /// <summary>The rendering layer mask, for light and shadow layers.</summary>
        public uint RenderingLayerMask;

        /// <summary>The place of the transforms and slot states in the store.</summary>
        public VgRangeStore Store;

        /// <summary>The number of instances. Virtual geometry reserves one slot for each.</summary>
        public int Count;

        /// <summary>
        /// World bounds that contain every instance of the range: its pivot bounds grown by the mesh bounds at the largest
        /// scale. The range cull tests them, and the shadow change reports use them.
        /// </summary>
        public Bounds WorldBounds;
    }
}
