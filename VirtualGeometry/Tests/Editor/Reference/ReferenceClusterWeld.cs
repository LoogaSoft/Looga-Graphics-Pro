using System.Collections.Generic;
using UnityEngine;

namespace LoogaSoft.VirtualGeometry.Tests
{
    /// <summary>
    /// Position classes of the source vertices. Vertices at the same position (split for normals or other attributes)
    /// share one class. Topology, borders and simplification work on classes, so attribute seams do not open.
    /// </summary>
    internal sealed class ReferenceClusterWeld
    {
        public readonly int[] ClassOf;
        public readonly Vector3[] Positions;
        public readonly int[][] Vertices;

        public ReferenceClusterWeld(Vector3[] positions)
        {
            ClassOf = new int[positions.Length];
            var classes = new Dictionary<Vector3, int>(positions.Length);
            var members = new List<List<int>>();
            for (int vertex = 0; vertex < positions.Length; vertex++)
            {
                if (!classes.TryGetValue(positions[vertex], out int positionClass))
                {
                    positionClass = members.Count;
                    classes.Add(positions[vertex], positionClass);
                    members.Add(new List<int>(2));
                }
                ClassOf[vertex] = positionClass;
                members[positionClass].Add(vertex);
            }
            Positions = new Vector3[members.Count];
            Vertices = new int[members.Count][];
            for (int positionClass = 0; positionClass < members.Count; positionClass++)
            {
                Vertices[positionClass] = members[positionClass].ToArray();
                Positions[positionClass] = positions[Vertices[positionClass][0]];
            }
        }

        /// <summary>A key of the undirected edge between two classes.</summary>
        public static long EdgeKey(int a, int b)
        {
            return a < b ? (long)a << 32 | (uint)b : (long)b << 32 | (uint)a;
        }

        /// <summary>The number of triangles on each class edge of the given triangles.</summary>
        public Dictionary<long, int> EdgeCounts(IReadOnlyList<int> indices)
        {
            var counts = new Dictionary<long, int>(indices.Count);
            for (int corner = 0; corner < indices.Count; corner += 3)
            {
                for (int edge = 0; edge < 3; edge++)
                {
                    long key = EdgeKey(ClassOf[indices[corner + edge]], ClassOf[indices[corner + (edge + 1) % 3]]);
                    counts[key] = counts.TryGetValue(key, out int count) ? count + 1 : 1;
                }
            }
            return counts;
        }

        public Vector3 Centroid(IReadOnlyList<int> indices, int triangle)
        {
            return (Positions[ClassOf[indices[triangle * 3]]] + Positions[ClassOf[indices[triangle * 3 + 1]]] +
                Positions[ClassOf[indices[triangle * 3 + 2]]]) / 3f;
        }
    }
}
