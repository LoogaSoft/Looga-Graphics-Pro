using System;
using Unity.Mathematics;
using UnityEngine;

namespace LoogaSoft.VirtualGeometry
{
    /// <summary>
    /// The leaf cards of a mesh for area-preserving levels (<see cref="VgMeshSettings.PreserveArea"/>), as the Unreal
    /// Nanite "Preserve Area" option. A card is a separate small piece (a leaf card or a leaf). Each card has a fixed
    /// rank, and the mesh gets copies of the card vertices, scaled about the card centre by sqrt(2) for each level.
    /// </summary>
    /// <remarks>
    /// A level of a group of whole cards keeps the half of its cards with the lower ranks and draws them with the copies
    /// of the next level (<see cref="ClusterDagBuilder"/>). Each level then keeps about half of the cards at about the
    /// same total area, so far crowns do not thin out. The method is stochastic simplification of aggregate detail
    /// (Cook, Halstead, Planck and Ryu, 2007). Copies only add vertices: the data format does not change.
    /// </remarks>
    public sealed class ClusterCards
    {
        /// <summary>The number of scaled copies of each card (levels 1 to <see cref="Levels"/>).</summary>
        public int Levels;

        /// <summary>The vertex count of the source before the copies.</summary>
        public int SourceVertexCount;

        /// <summary>For each vertex (copies included): the source vertex that it copies (itself for a source vertex).</summary>
        public int[] VertexSource;

        /// <summary>For each vertex (copies included): its card, or -1 when it is not on a card.</summary>
        public int[] CardOfVertex;

        /// <summary>
        /// (<see cref="Levels"/> + 1) entries for each source vertex: the vertex of source vertex v at level l at
        /// [l * <see cref="SourceVertexCount"/> + v]. Level 0 is v itself; -1 when v is not on a card.
        /// </summary>
        public int[] LevelVertices;

        /// <summary>
        /// The triangle count of each card. With <see cref="LevelTriangles"/>: the triangles of the whole card (its part at
        /// full detail), which the level 0 shape stands in for.
        /// </summary>
        public int[] CardTriangleCount;

        /// <summary>The area centre of each card in object space.</summary>
        public Vector3[] CardCenters;

        /// <summary>The fixed rank of each card, from 0 to 1. A level keeps the cards with the lower ranks.</summary>
        public float[] CardRanks;

        /// <summary>
        /// Optional shapes for each card level (assembly cards, VgMeshBuilder.BuildAssembly), or null (<see cref="Find"/>).
        /// When set, the triangles of card c at level l are the vertex indices of <see cref="LevelTriangles"/> from
        /// LevelTriangleStart[c * (<see cref="Levels"/> + 1) + l] to before the next entry, and replace the scaled
        /// copies of the source triangles. An empty range: the card has no such level.
        /// </summary>
        public int[] LevelTriangleStart;

        /// <summary>The vertex indices of the card level shapes (three for each triangle).</summary>
        public int[] LevelTriangles;

        /// <summary>
        /// With <see cref="LevelTriangles"/>: true where a card level comes from halving (a group keeps the half of these
        /// cards with the lower ranks); false where all cards of a group go to the level (a coarser shape of each card).
        /// </summary>
        public bool[] LevelHalves;

        /// <summary>With <see cref="LevelTriangles"/>: the object-space error of the shape of each card level.</summary>
        public float[] LevelErrors;

        /// <summary>With <see cref="LevelTriangles"/>: the card level of each vertex, or -1 when it is not on a card.</summary>
        public int[] LevelOfVertex;

        /// <summary>The number of cards.</summary>
        public int Count => CardTriangleCount.Length;

        /// <summary>
        /// Finds the cards (connected pieces of at most <paramref name="maxTriangles"/> triangles of one material) and
        /// returns the positions with the scaled copies appended. Null when the mesh has no card.
        /// </summary>
        /// <param name="positions">Source vertex positions.</param>
        /// <param name="indices">Triangle indices into the source vertices.</param>
        /// <param name="triangleMaterials">The material slot of each triangle, or null.</param>
        /// <param name="maxTriangles">The largest card, in triangles.</param>
        /// <param name="levels">The number of scaled copies (levels 1 to levels).</param>
        /// <param name="expanded">The positions with the copies, or the source positions when the mesh has no card.</param>
        public static ClusterCards Find(Vector3[] positions, int[] indices, int[] triangleMaterials, int maxTriangles,
            int levels, out Vector3[] expanded)
        {
            if (positions == null) throw new ArgumentNullException(nameof(positions));
            if (indices == null || indices.Length % 3 != 0) throw new ArgumentException("Indices must be triangles.");
            if (levels < 1) throw new ArgumentOutOfRangeException(nameof(levels));

            int vertexCount = positions.Length;
            int triangleCount = indices.Length / 3;
            var parent = new int[vertexCount];
            for (int vertex = 0; vertex < vertexCount; vertex++)
            {
                parent[vertex] = vertex;
            }
            for (int triangle = 0; triangle < triangleCount; triangle++)
            {
                int a = Root(parent, indices[triangle * 3]);
                Join(parent, a, indices[triangle * 3 + 1]);
                Join(parent, a, indices[triangle * 3 + 2]);
            }

            // Triangle counts, materials and areas of the pieces.
            var pieceTriangles = new int[vertexCount];
            var pieceMaterial = new int[vertexCount];
            var pieceArea = new double[vertexCount];
            var pieceCenter = new double3[vertexCount];
            for (int vertex = 0; vertex < vertexCount; vertex++)
            {
                pieceMaterial[vertex] = int.MinValue;
            }
            for (int triangle = 0; triangle < triangleCount; triangle++)
            {
                int piece = Root(parent, indices[triangle * 3]);
                int material = triangleMaterials != null ? triangleMaterials[triangle] : 0;
                pieceTriangles[piece]++;
                pieceMaterial[piece] = pieceMaterial[piece] == int.MinValue || pieceMaterial[piece] == material ?
                    material : -1;
                Vector3 p0 = positions[indices[triangle * 3]];
                Vector3 p1 = positions[indices[triangle * 3 + 1]];
                Vector3 p2 = positions[indices[triangle * 3 + 2]];
                double area = Vector3.Cross(p1 - p0, p2 - p0).magnitude * 0.5;
                pieceArea[piece] += area;
                pieceCenter[piece] += (double3)(float3)((p0 + p1 + p2) / 3f) * area;
            }

            // Cards: pieces of one material with at most maxTriangles triangles and some area.
            var cardOfPiece = new int[vertexCount];
            int cardCount = 0;
            for (int piece = 0; piece < vertexCount; piece++)
            {
                bool card = pieceTriangles[piece] > 0 && pieceTriangles[piece] <= maxTriangles &&
                    pieceMaterial[piece] >= 0 && pieceArea[piece] > 0.0;
                cardOfPiece[piece] = card ? cardCount++ : -1;
            }
            if (cardCount == 0)
            {
                expanded = positions;
                return null;
            }

            var cards = new ClusterCards
            {
                Levels = levels,
                SourceVertexCount = vertexCount,
                CardTriangleCount = new int[cardCount],
                CardCenters = new Vector3[cardCount],
                CardRanks = new float[cardCount],
                LevelVertices = new int[(levels + 1) * vertexCount]
            };
            for (int piece = 0; piece < vertexCount; piece++)
            {
                int card = cardOfPiece[piece];
                if (card < 0) continue;

                double3 center = pieceCenter[piece] / pieceArea[piece];
                cards.CardTriangleCount[card] = pieceTriangles[piece];
                cards.CardCenters[card] = (Vector3)(float3)center;
                // The rank follows the card position, so it does not depend on the vertex order.
                cards.CardRanks[card] = (math.hash(math.round((float3)center * 1024f)) & 0xFFFFFF) / 16777216f;
            }

            int cardVertices = 0;
            for (int vertex = 0; vertex < vertexCount; vertex++)
            {
                if (cardOfPiece[Root(parent, vertex)] >= 0) cardVertices++;
            }
            int total = vertexCount + cardVertices * levels;
            expanded = new Vector3[total];
            Array.Copy(positions, expanded, vertexCount);
            cards.VertexSource = new int[total];
            cards.CardOfVertex = new int[total];
            for (int vertex = 0; vertex < vertexCount; vertex++)
            {
                cards.VertexSource[vertex] = vertex;
                int card = cardOfPiece[Root(parent, vertex)];
                cards.CardOfVertex[vertex] = card;
                cards.LevelVertices[vertex] = card >= 0 ? vertex : -1;
            }
            int next = vertexCount;
            for (int level = 1; level <= levels; level++)
            {
                float scale = math.pow(2f, level * 0.5f);
                for (int vertex = 0; vertex < vertexCount; vertex++)
                {
                    int card = cards.CardOfVertex[vertex];
                    if (card < 0)
                    {
                        cards.LevelVertices[level * vertexCount + vertex] = -1;
                        continue;
                    }

                    Vector3 center = cards.CardCenters[card];
                    expanded[next] = center + (positions[vertex] - center) * scale;
                    cards.VertexSource[next] = vertex;
                    cards.CardOfVertex[next] = card;
                    cards.LevelVertices[level * vertexCount + vertex] = next;
                    next++;
                }
            }
            return cards;
        }

        private static int Root(int[] parent, int value)
        {
            while (parent[value] != value)
            {
                parent[value] = parent[parent[value]];
                value = parent[value];
            }
            return value;
        }

        private static void Join(int[] parent, int root, int vertex)
        {
            int other = Root(parent, vertex);
            if (other != root) parent[other] = Root(parent, root);
        }
    }
}
