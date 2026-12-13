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
    /// The camera view rules of a range: the rules of the Looga Instancing mesh path (InstanceQualitySettings), so a
    /// range draws the same instances as the meshes. Unreal also culls Nanite foliage instances by a cull distance. A
    /// stable fraction of each instance (the low 24 bits of its second slot state word) decides the thinning and the
    /// fade, so an instance does not flicker. Shadow views apply only <see cref="ShadowDistance"/>, to the whole range.
    /// </summary>
    public struct VgRangeView
    {
        /// <summary>The camera distance in meters past which no instance draws. 0: no view rules.</summary>
        public float Distance;

        /// <summary>The band before <see cref="Distance"/> in which a stable fraction stops drawing. 0: no fade.</summary>
        public float FadeDistance;

        /// <summary>The camera distance where the stable thinning starts. 0: no thinning.</summary>
        public float FalloffDistance;

        /// <summary>The admitted fraction at <see cref="Distance"/>. The thinning is linear from its start.</summary>
        public float FarDensity;

        /// <summary>The admitted fraction at every distance, above 0. 1 keeps every instance.</summary>
        public float Density;

        /// <summary>
        /// The camera distance in meters past which the whole range casts no shadow (by its bounds, so the cached shadow
        /// pages stay correct: a change refills the pages under the range). 0: no limit.
        /// </summary>
        public float ShadowDistance;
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

        /// <summary>
        /// The largest scale of an instance (the largest stretch of its matrix). A range with skeleton wind materials
        /// must give a value above 0: its wind uses it for the motion bounds and the 1 pixel rule.
        /// </summary>
        public float MaximumScale;

        /// <summary>The camera view rules (view distance, fade and thinning). The default has no rules.</summary>
        public VgRangeView View;
    }
}
