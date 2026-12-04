using System;
using System.Collections.Generic;
using System.Text;
using Unity.Mathematics;
using UnityEngine;

namespace LoogaSoft.VirtualGeometry
{
    /// <summary>
    /// Finds the rigid parts of a merged mesh (as the parts of an Unreal Nanite assembly, which an author places by
    /// transforms): pieces that repeat, so each copy is one part placed by a 3 x 4 transform.
    /// </summary>
    /// <remarks>
    /// A piece is a connected set of triangles (welded positions) of one material slot. Pieces with the same topology
    /// and the same UV0 are candidates. A piece is a copy of a part when a least-squares affine fit places all its
    /// vertices within the tolerance, the fit does not mirror, its normals follow the fit (inverse transpose) within
    /// <see cref="NormalTolerance"/> degrees, and each other channel matches: a channel that varies on the part piece
    /// has the same values on the copy (a part channel), and a channel that is constant on the part piece is constant
    /// on the copy (an instance constant). A piece that no part places starts a new part. Parts with one piece stay
    /// plain triangles. The part frame is the first piece moved to its vertex centroid. The finder has no exceptions for
    /// a channel: the caller removes channels that the materials do not read before the search.
    /// </remarks>
    public static class VgRigidParts
    {
        /// <summary>The largest angle in degrees between a copy normal and the part normal through the fit.</summary>
        public const float NormalTolerance = 1f;

        /// <summary>
        /// Finds the rigid parts of a mesh source. Returns an assembly source with the parts and instances, or null when no
        /// piece repeats.
        /// </summary>
        /// <param name="source">The mesh source.</param>
        /// <param name="tolerance">
        /// The largest position distance of a copy vertex from the fit, in object units. Half the position grid step of
        /// the build places each copy within the precision of its data.
        /// </param>
        public static VgAssemblySource Find(VgMeshSource source, float tolerance)
        {
            if (source?.Positions == null || source.Indices == null) throw new ArgumentNullException(nameof(source));
            if (!(tolerance > 0f)) throw new ArgumentOutOfRangeException(nameof(tolerance));

            List<Piece> pieces = Split(source);
            var groups = new Dictionary<string, List<Piece>>();
            var order = new List<string>();
            foreach (Piece piece in pieces)
            {
                string key = KeyOf(source, piece);
                if (!groups.TryGetValue(key, out List<Piece> group))
                {
                    groups.Add(key, group = new List<Piece>());
                    order.Add(key);
                }
                group.Add(piece);
            }

            var assembly = new VgAssemblySource { Source = source };
            foreach (string key in order)
            {
                // Each reference collects the copies that it places, with their transforms.
                var references = new List<(Piece Piece, List<(Piece Copy, double3x4 Transform)> Copies)>();
                foreach (Piece piece in groups[key])
                {
                    bool placed = false;
                    foreach ((Piece reference, List<(Piece, double3x4)> copies) in references)
                    {
                        if (!Match(source, reference, piece, tolerance, out double3x4 transform)) continue;

                        copies.Add((piece, transform));
                        placed = true;
                        break;
                    }
                    if (!placed) references.Add((piece, new List<(Piece, double3x4)>()));
                }
                foreach ((Piece reference, List<(Piece Copy, double3x4 Transform)> copies) in references)
                {
                    if (copies.Count == 0) continue;

                    AddPart(source, assembly, reference, copies);
                }
            }
            return assembly.RigidParts.Count > 0 ? assembly : null;
        }

        #region Pieces
        // A connected set of triangles of one material slot: its triangles, its vertices in first-use order and its
        // triangles as local indices.
        private sealed class Piece
        {
            public int Material;
            public readonly List<int> Triangles = new();
            public readonly List<int> Vertices = new();
            public readonly List<int> LocalIndices = new();
        }

        private static List<Piece> Split(VgMeshSource source)
        {
            int triangleCount = source.Indices.Length / 3;
            // Nodes: one for each position and material slot, so pieces of two materials that touch stay apart.
            var nodeOf = new Dictionary<(Vector3, int), int>();
            var parent = new List<int>();
            int Node(int vertex, int material)
            {
                (Vector3, int) key = (source.Positions[vertex], material);
                if (!nodeOf.TryGetValue(key, out int node))
                {
                    node = parent.Count;
                    parent.Add(node);
                    nodeOf.Add(key, node);
                }
                return node;
            }
            int Root(int node)
            {
                while (parent[node] != node)
                {
                    parent[node] = parent[parent[node]];
                    node = parent[node];
                }
                return node;
            }
            var triangleNode = new int[triangleCount];
            for (int triangle = 0; triangle < triangleCount; triangle++)
            {
                int material = MaterialOf(source, triangle);
                int first = Root(Node(source.Indices[triangle * 3], material));
                for (int corner = 1; corner < 3; corner++)
                {
                    int other = Root(Node(source.Indices[triangle * 3 + corner], material));
                    if (other != first) parent[other] = first;
                }
                triangleNode[triangle] = Node(source.Indices[triangle * 3], material);
            }
            var pieceOf = new Dictionary<int, Piece>();
            var pieces = new List<Piece>();
            for (int triangle = 0; triangle < triangleCount; triangle++)
            {
                int root = Root(triangleNode[triangle]);
                if (!pieceOf.TryGetValue(root, out Piece piece))
                {
                    piece = new Piece { Material = MaterialOf(source, triangle) };
                    pieceOf.Add(root, piece);
                    pieces.Add(piece);
                }
                piece.Triangles.Add(triangle);
            }
            foreach (Piece piece in pieces)
            {
                var local = new Dictionary<int, int>();
                foreach (int triangle in piece.Triangles)
                {
                    for (int corner = 0; corner < 3; corner++)
                    {
                        int vertex = source.Indices[triangle * 3 + corner];
                        if (!local.TryGetValue(vertex, out int index))
                        {
                            index = piece.Vertices.Count;
                            local.Add(vertex, index);
                            piece.Vertices.Add(vertex);
                        }
                        piece.LocalIndices.Add(index);
                    }
                }
            }
            return pieces;
        }

        private static int MaterialOf(VgMeshSource source, int triangle)
        {
            return source.TriangleMaterials != null ? source.TriangleMaterials[triangle] : 0;
        }

        // The candidate key: material slot, vertex count, local triangles and the exact UV0 bits of each vertex.
        private static string KeyOf(VgMeshSource source, Piece piece)
        {
            var key = new StringBuilder();
            key.Append(piece.Material).Append(':').Append(piece.Vertices.Count).Append(':');
            foreach (int local in piece.LocalIndices)
            {
                key.Append(local).Append(',');
            }
            Vector4[] uv0 = source.Uvs[0];
            if (uv0 == null) return key.ToString();

            key.Append('|');
            foreach (int vertex in piece.Vertices)
            {
                Vector4 uv = uv0[vertex];
                key.Append(BitConverter.SingleToInt32Bits(uv.x)).Append(',').Append(BitConverter.SingleToInt32Bits(uv.y))
                    .Append(';');
            }
            return key.ToString();
        }
        #endregion

        #region Matching
        // True when the copy is a placed copy of the reference (see the class remarks). The transform maps reference
        // positions to copy positions.
        private static bool Match(VgMeshSource source, Piece reference, Piece copy, float tolerance,
            out double3x4 transform)
        {
            transform = default;
            if (!Fit(source, reference, copy, tolerance, out transform)) return false;

            var matrix = new double3x3(transform.c0, transform.c1, transform.c2);
            if (math.determinant(matrix) <= 0.0) return false;

            double3x3 normalMatrix = math.transpose(math.inverse(matrix));
            double cosine = math.cos(math.radians(NormalTolerance));
            for (int local = 0; local < reference.Vertices.Count; local++)
            {
                int a = reference.Vertices[local];
                int b = copy.Vertices[local];
                if (source.Normals != null)
                {
                    double3 mapped = math.normalizesafe(math.mul(normalMatrix, (double3)(float3)(Vector3)source.Normals[a]));
                    double3 target = math.normalizesafe((double3)(float3)(Vector3)source.Normals[b]);
                    if (math.dot(mapped, target) < cosine) return false;
                    if (source.HasNormalW && source.Normals[a].w != source.Normals[b].w) return false;
                }
            }
            if (source.Colors != null && !SameMode(reference, copy, vertex => source.Colors[vertex],
                (x, y) => x.r == y.r && x.g == y.g && x.b == y.b && x.a == y.a))
            {
                return false;
            }
            for (int channel = 0; channel < VgMeshSource.UvChannels; channel++)
            {
                Vector4[] uvs = source.Uvs[channel];
                if (uvs != null && !SameMode(reference, copy, vertex => uvs[vertex], (x, y) => x == y)) return false;
            }
            return true;
        }

        // A channel that varies on the reference must have the same values on the copy (a part channel). A channel that
        // is constant on the reference must be constant on the copy (an instance constant).
        private static bool SameMode<T>(Piece reference, Piece copy, Func<int, T> value, Func<T, T, bool> equal)
        {
            if (Constant(reference, value, equal)) return Constant(copy, value, equal);

            for (int local = 0; local < reference.Vertices.Count; local++)
            {
                if (!equal(value(reference.Vertices[local]), value(copy.Vertices[local]))) return false;
            }
            return true;
        }

        private static bool Constant<T>(Piece piece, Func<int, T> value, Func<T, T, bool> equal)
        {
            T first = value(piece.Vertices[0]);
            for (int local = 1; local < piece.Vertices.Count; local++)
            {
                if (!equal(first, value(piece.Vertices[local]))) return false;
            }
            return true;
        }

        // The least-squares affine map from the reference vertices to the copy vertices (a 3 x 3 matrix and a
        // translation, about the vertex centroids). A flat reference cannot fix the direction across its plane: both
        // pieces then get one more point on their area normal (from the winding, so a mirror cannot fit), at the size of
        // the piece times the square root of the area ratio. False when a vertex is farther than the tolerance.
        private static bool Fit(VgMeshSource source, Piece reference, Piece copy, float tolerance,
            out double3x4 transform)
        {
            int count = reference.Vertices.Count;
            double3 meanA = Centroid(source, reference);
            double3 meanB = Centroid(source, copy);
            double3 normalA = AreaNormal(source, reference, out double areaA);
            double3 normalB = AreaNormal(source, copy, out double areaB);
            double size = 0.0;
            double flatness = 0.0;
            for (int local = 0; local < count; local++)
            {
                double3 a = Point(source, reference.Vertices[local]) - meanA;
                size = math.max(size, math.length(a));
                flatness = math.max(flatness, math.abs(math.dot(a, normalA)));
            }
            var aa = double3x3.zero;
            var ba = double3x3.zero;
            for (int local = 0; local < count; local++)
            {
                double3 a = Point(source, reference.Vertices[local]) - meanA;
                double3 b = Point(source, copy.Vertices[local]) - meanB;
                aa += Outer(a, a);
                ba += Outer(b, a);
            }
            bool flat = flatness <= size * 1e-6;
            if (flat && areaA > 0.0 && areaB > 0.0)
            {
                double3 a = normalA * size;
                double3 b = normalB * (size * math.sqrt(areaB / areaA));
                aa += Outer(a, a);
                ba += Outer(b, a);
            }
            transform = default;
            if (math.abs(math.determinant(aa)) <= 1e-30) return false;

            double3x3 matrix = math.mul(ba, math.inverse(aa));
            double3 translation = meanB - math.mul(matrix, meanA);
            transform = new double3x4(matrix.c0, matrix.c1, matrix.c2, translation);
            double limit = (double)tolerance * tolerance;
            for (int local = 0; local < count; local++)
            {
                double3 mapped = math.mul(matrix, Point(source, reference.Vertices[local])) + translation;
                if (math.lengthsq(mapped - Point(source, copy.Vertices[local])) > limit) return false;
            }
            return true;
        }

        private static double3x3 Outer(double3 a, double3 b)
        {
            return new double3x3(a * b.x, a * b.y, a * b.z);
        }

        private static double3 Point(VgMeshSource source, int vertex)
        {
            return (float3)source.Positions[vertex];
        }

        private static double3 Centroid(VgMeshSource source, Piece piece)
        {
            double3 sum = double3.zero;
            foreach (int vertex in piece.Vertices)
            {
                sum += Point(source, vertex);
            }
            return sum / piece.Vertices.Count;
        }

        // The unit area normal of the piece (from the winding) and its area.
        private static double3 AreaNormal(VgMeshSource source, Piece piece, out double area)
        {
            double3 sum = double3.zero;
            area = 0.0;
            foreach (int triangle in piece.Triangles)
            {
                double3 a = Point(source, source.Indices[triangle * 3]);
                double3 cross = math.cross(Point(source, source.Indices[triangle * 3 + 1]) - a,
                    Point(source, source.Indices[triangle * 3 + 2]) - a);
                sum += cross;
                area += 0.5 * math.length(cross);
            }
            return math.normalizesafe(sum);
        }
        #endregion

        #region Parts
        // Adds a part (the reference moved to its vertex centroid) and an instance for the reference and each copy.
        private static void AddPart(VgMeshSource source, VgAssemblySource assembly, Piece reference,
            List<(Piece Copy, double3x4 Transform)> copies)
        {
            int count = reference.Vertices.Count;
            double3 centroid = Centroid(source, reference);
            var part = new VgRigidPart
            {
                Positions = new Vector3[count],
                Normals = source.Normals != null ? new Vector4[count] : null,
                Indices = reference.LocalIndices.ToArray(),
                MaterialSlot = reference.Material
            };
            for (int local = 0; local < count; local++)
            {
                int vertex = reference.Vertices[local];
                part.Positions[local] = (Vector3)(float3)(Point(source, vertex) - centroid);
                if (part.Normals != null) part.Normals[local] = source.Normals[vertex];
            }
            if (source.Colors != null)
            {
                part.ConstantColor = Constant(reference, vertex => source.Colors[vertex],
                    (x, y) => x.r == y.r && x.g == y.g && x.b == y.b && x.a == y.a);
                if (!part.ConstantColor) part.Colors = Gather(source.Colors, reference);
            }
            for (int channel = 0; channel < VgMeshSource.UvChannels; channel++)
            {
                Vector4[] uvs = source.Uvs[channel];
                if (uvs == null) continue;

                part.ConstantUvs[channel] = Constant(reference, vertex => uvs[vertex], (x, y) => x == y);
                if (!part.ConstantUvs[channel]) part.Uvs[channel] = Gather(uvs, reference);
            }
            int partIndex = assembly.RigidParts.Count;
            assembly.RigidParts.Add(part);
            // The reference itself: the part frame moved back by the centroid.
            var identity = new double3x4(new double3(1, 0, 0), new double3(0, 1, 0), new double3(0, 0, 1), double3.zero);
            assembly.Instances.Add(Instance(source, part, partIndex, reference, identity, centroid));
            foreach ((Piece copy, double3x4 transform) in copies)
            {
                assembly.Instances.Add(Instance(source, part, partIndex, copy, transform, centroid));
            }
        }

        // An instance of a part: its transform from the part frame (the reference transform after the centroid move)
        // and its constants.
        private static VgPartInstance Instance(VgMeshSource source, VgRigidPart part, int partIndex, Piece piece,
            double3x4 referenceTransform, double3 centroid)
        {
            var matrix = new double3x3(referenceTransform.c0, referenceTransform.c1, referenceTransform.c2);
            double3 translation = referenceTransform.c3 + math.mul(matrix, centroid);
            var transform = Matrix4x4.identity;
            for (int row = 0; row < 3; row++)
            {
                transform[row, 0] = (float)matrix[0][row];
                transform[row, 1] = (float)matrix[1][row];
                transform[row, 2] = (float)matrix[2][row];
                transform[row, 3] = (float)translation[row];
            }
            var instance = new VgPartInstance
            {
                Part = partIndex,
                Transform = transform,
                SourceTriangles = piece.Triangles.ToArray()
            };
            int first = piece.Vertices[0];
            if (part.ConstantColor) instance.Color = source.Colors[first];
            for (int channel = 0; channel < VgMeshSource.UvChannels; channel++)
            {
                if (part.ConstantUvs[channel]) instance.Uvs[channel] = source.Uvs[channel][first];
            }
            return instance;
        }

        private static T[] Gather<T>(T[] values, Piece piece)
        {
            var gathered = new T[piece.Vertices.Count];
            for (int local = 0; local < gathered.Length; local++)
            {
                gathered[local] = values[piece.Vertices[local]];
            }
            return gathered;
        }
        #endregion
    }
}
