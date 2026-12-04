using UnityEngine;

namespace LoogaSoft.VirtualGeometry
{
    /// <summary>
    /// The assembly part of a <see cref="VgMeshData"/> (<see cref="VgMeshBuilder.BuildAssembly"/>), as Unreal Nanite
    /// assemblies: the parts, stored once, and the cards that place them. In the tree clusters, a card cluster
    /// (<see cref="VgCluster.Card"/>) shows the root of the card's part; a view that needs more detail selects the finer
    /// levels of the part. A part vertex is placed by the affine map of the card corners (its position holds the
    /// weights of corners 1 and 2), and its other vertex channels blend the corner values with the same weights.
    /// A rigid assembly (<see cref="IsRigid"/>) places each part by the 3 x 4 transform of an instance instead: the card
    /// arrays then hold the instances (part and error scale), and the corner arrays are null.
    /// </summary>
    public sealed class VgAssemblyData
    {
        /// <summary>The data of each part in card space: positions (weight 1, weight 2, 0), UV0 in channel 0.</summary>
        public VgMeshData[] Parts;

        /// <summary>The material slot of each part in the slots of the assembly.</summary>
        public int[] PartSlots;

        /// <summary>The part of each card.</summary>
        public int[] CardParts;

        /// <summary>
        /// The error scale of each card: the largest stretch of its corner map (object-space length of one card-space
        /// unit), so a part error times the scale is an object-space error.
        /// </summary>
        public float[] CardScales;

        /// <summary>The object-space corner positions of each card (three for each card).</summary>
        public Vector3[] CardCorners;

        /// <summary>The corner normals of each card (three for each card), or null.</summary>
        public Vector4[] CardNormals;

        /// <summary>The corner colours of each card (three for each card), or null.</summary>
        public Color32[] CardColors;

        /// <summary>
        /// The corner values of UV channels 0 to 3 of each card (three for each card), or null for a missing channel.
        /// The part UV0 replaces xy of channel 0; the corner zw of channel 0 still blends.
        /// </summary>
        public Vector4[][] CardUvs = new Vector4[VgMeshSource.UvChannels][];

        /// <summary>
        /// Rigid assemblies: rows 0 to 2 of the transform of each instance from its part frame to object space (three
        /// for each instance). Null for a card assembly.
        /// </summary>
        public Vector4[] InstanceTransforms;

        /// <summary>
        /// Rigid assemblies: the instance constants of each part as bits, bit 0 the colour and bits 1 to 4 UV channels
        /// 0 to 3. A channel with its bit set comes from the instance, not from the part vertices.
        /// </summary>
        public int[] PartConstants;

        /// <summary>Rigid assemblies: the colour of each instance (for parts with a constant colour), or null.</summary>
        public Color32[] InstanceColors;

        /// <summary>
        /// Rigid assemblies: the value of UV channels 0 to 3 of each instance (for parts with that constant), or null for
        /// a channel that no part has as a constant.
        /// </summary>
        public Vector4[][] InstanceUvs = new Vector4[VgMeshSource.UvChannels][];

        /// <summary>True for a rigid assembly (instances placed by a transform).</summary>
        public bool IsRigid => InstanceTransforms != null;

        /// <summary>The number of cards (the instances of a rigid assembly).</summary>
        public int CardCount => CardParts?.Length ?? 0;
    }
}
