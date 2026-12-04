using System.Collections.Generic;
using UnityEngine;

namespace LoogaSoft.VirtualGeometry
{
    /// <summary>
    /// One part of an assembly: geometry in card space, stored once and placed by each card that uses it. A vertex
    /// holds the barycentric weights of card corners 1 and 2 (corner 0 has the rest) and its UV0. The part lies in the
    /// plane of its card.
    /// </summary>
    public sealed class VgAssemblyPart
    {
        /// <summary>The weights of card corners 1 and 2 for each vertex (each 0 to 1, sum at most 1).</summary>
        public Vector2[] Weights;

        /// <summary>The UV0 (xy) of each vertex. The same for every card of the part.</summary>
        public Vector2[] Uv0;

        /// <summary>Triangle indices into the vertices, counterclockwise in weight space.</summary>
        public int[] Indices;

        /// <summary>The material slot of the part (the slot of its source cards).</summary>
        public int MaterialSlot;
    }

    /// <summary>A card: one source triangle that a part replaces. Its three corners place the part.</summary>
    public struct VgAssemblyCard
    {
        /// <summary>The source triangle (index into <see cref="VgMeshSource.Indices"/> divided by three).</summary>
        public int Triangle;

        /// <summary>The part of the card (index into <see cref="VgAssemblySource.Parts"/>).</summary>
        public int Part;
    }

    /// <summary>
    /// A rigid part of an assembly (as an Unreal Nanite assembly part): geometry in its own frame, stored once and placed
    /// by the transform of each instance (<see cref="VgPartInstance"/>). A channel is a part channel (the same values on
    /// every instance) or an instance constant (one value for each instance, see the Constant flags).
    /// </summary>
    public sealed class VgRigidPart
    {
        /// <summary>The positions in the part frame.</summary>
        public Vector3[] Positions;

        /// <summary>The normals in the part frame, or null.</summary>
        public Vector4[] Normals;

        /// <summary>The vertex colours, or null (no colours, or an instance constant).</summary>
        public Color32[] Colors;

        /// <summary>True when the colour is one value for each instance (<see cref="VgPartInstance.Color"/>).</summary>
        public bool ConstantColor;

        /// <summary>UV channels 0 to 3: the values of each vertex, or null (no channel, or an instance constant).</summary>
        public Vector4[][] Uvs = new Vector4[VgMeshSource.UvChannels][];

        /// <summary>True for a UV channel that is one value for each instance (<see cref="VgPartInstance.Uvs"/>).</summary>
        public bool[] ConstantUvs = new bool[VgMeshSource.UvChannels];

        /// <summary>Triangle indices into the vertices, in the winding of the source.</summary>
        public int[] Indices;

        /// <summary>The material slot of the part.</summary>
        public int MaterialSlot;
    }

    /// <summary>
    /// One placement of a rigid part: a 3 x 4 transform from the part frame to object space (rotation, scale for each
    /// axis and translation; no mirror) and the instance constants.
    /// </summary>
    public sealed class VgPartInstance
    {
        /// <summary>The part (index into <see cref="VgAssemblySource.RigidParts"/>).</summary>
        public int Part;

        /// <summary>The transform from the part frame to object space. The last row is (0, 0, 0, 1).</summary>
        public Matrix4x4 Transform;

        /// <summary>The source triangles that the instance replaces (indices into the triangles of the source).</summary>
        public int[] SourceTriangles;

        /// <summary>The colour of the instance, when the part has <see cref="VgRigidPart.ConstantColor"/>.</summary>
        public Color32 Color;

        /// <summary>The value of each UV channel that the part has as an instance constant (one for each channel).</summary>
        public Vector4[] Uvs = new Vector4[VgMeshSource.UvChannels];
    }

    /// <summary>
    /// The source of an assembly build (as Unreal Nanite assemblies): the source mesh and either the card parts and the
    /// cards, or the rigid parts and their instances (<see cref="VgRigidParts.Find"/>). The source triangles that are not
    /// cards or instances stay plain triangles (for example the bark). Each card places its part: the position is an
    /// affine map of the card corners, the other vertex channels blend the three corners with the part weights, so each
    /// card keeps its own normals, colours and wind data. Each instance places its rigid part by its transform.
    /// </summary>
    public sealed class VgAssemblySource
    {
        /// <summary>The source mesh: all vertices and triangles, the card and instance triangles included.</summary>
        public VgMeshSource Source;

        public readonly List<VgAssemblyPart> Parts = new();
        public readonly List<VgAssemblyCard> Cards = new();

        /// <summary>The rigid parts. An assembly has cards or rigid parts, not both.</summary>
        public readonly List<VgRigidPart> RigidParts = new();

        /// <summary>The instances of the rigid parts.</summary>
        public readonly List<VgPartInstance> Instances = new();

        /// <summary>The number of part triangles that all cards place.</summary>
        public long PlacedTriangles
        {
            get
            {
                long count = 0;
                foreach (VgAssemblyCard card in Cards)
                {
                    count += Parts[card.Part].Indices.Length / 3;
                }
                return count;
            }
        }
    }
}
