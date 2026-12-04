using System;
using Unity.Burst;
using Unity.Collections;
using Unity.Collections.LowLevel.Unsafe;
using Unity.Mathematics;

namespace LoogaSoft.VirtualGeometry
{
    /// <summary>
    /// The mesh of one quadric simplification (<see cref="ClusterQuadricSimplifier"/>). A vertex is a wedge: a position
    /// and its attributes. The simplifier changes the mesh in place.
    /// </summary>
    internal struct ClusterQuadricMesh : IDisposable
    {
        /// <summary>One entry for each position. Moved positions get their new value.</summary>
        public UnsafeList<float3> Positions;

        /// <summary>One entry for each position. Not zero: the position must not move (a group border).</summary>
        public UnsafeList<byte> Locked;

        /// <summary>The position of each vertex.</summary>
        public UnsafeList<int> VertexPosition;

        /// <summary><see cref="Stride"/> attributes for each vertex, without weights.</summary>
        public UnsafeList<float> Attributes;

        public int Stride;

        /// <summary>Three vertices for each triangle. The result keeps only the triangles that are left.</summary>
        public UnsafeList<int> Indices;

        /// <summary>The material of each triangle.</summary>
        public UnsafeList<int> Materials;

        /// <summary>One entry for each vertex. Not zero after the simplifier moved the vertex or changed its attributes.</summary>
        public UnsafeList<byte> VertexChanged;

        public ClusterQuadricMesh(int positions, int vertices, int stride, int triangles, Allocator allocator)
        {
            Positions = new UnsafeList<float3>(positions + 1, allocator);
            Locked = new UnsafeList<byte>(positions + 1, allocator);
            VertexPosition = new UnsafeList<int>(vertices + 1, allocator);
            Attributes = new UnsafeList<float>(vertices * stride + 1, allocator);
            Stride = stride;
            Indices = new UnsafeList<int>(triangles * 3 + 1, allocator);
            Materials = new UnsafeList<int>(triangles + 1, allocator);
            VertexChanged = new UnsafeList<byte>(vertices + 1, allocator);
        }

        public void Dispose()
        {
            Positions.Dispose();
            Locked.Dispose();
            VertexPosition.Dispose();
            Attributes.Dispose();
            Indices.Dispose();
            Materials.Dispose();
            VertexChanged.Dispose();
        }
    }

    /// <summary>
    /// The settings of one <see cref="ClusterQuadricSimplifier"/> run.
    /// </summary>
    internal struct ClusterQuadricSettings
    {
        /// <summary>The weight of each attribute (the Unreal Nanite weights, not scaled).</summary>
        public FixedList512Bytes<float> Weights;

        /// <summary>Where the normal and the UV channels are in the attributes of a vertex.</summary>
        public ClusterAttributeLayout Layout;

        /// <summary>True: reject collapses that join two locked positions with a new edge or change the edges between
        /// locked positions (group borders). No link condition, as UE FMeshSimplifier.</summary>
        public bool StrictTopology;

        /// <summary>True: after the simplification, move the open border of one material out to keep its area.</summary>
        public bool PreserveArea;
    }

    /// <summary>
    /// A cluster group simplifier with the method of Unreal Nanite (UE 5.8 FMeshSimplifier, as FCluster::SimplifyTriangles
    /// uses it), written from the published method: Garland-Heckbert plane quadrics and Hoppe attribute quadrics,
    /// weighted by area, memoryless (each evaluation builds its quadrics from the current triangles), with wedges.
    /// </summary>
    /// <remarks>
    /// A heap holds the position pairs (the edges), ordered by their collapse error. A collapse moves both positions
    /// to the quadric-optimal point (the attributes of each wedge become their optimal values). The error of a wedge
    /// and the sum are limited to the surface area of the changed triangles. Open edges and attribute seams add edge
    /// quadrics. The positions scale to a mean triangle size of 0.25 Unreal units (a power of two), so the area limits
    /// and the penalties act as in Nanite. The result error is the largest collapse error, back in input units.
    /// Differences from Nanite: a collapse of two locked positions is not allowed (Nanite adds a large penalty), the
    /// strict topology rules can reject a collapse, the simplifier does not remove random triangles when the collapses
    /// cannot reach the target, and the surface area step moves each position once (Nanite moves each vertex with its
    /// own random scale).
    /// </remarks>
    internal struct ClusterQuadricSimplifier : IDisposable
    {
        #region Constants
        // FMeshSimplifier values that FCluster::SimplifyTriangles uses.
        private const int DegreeLimit = 24;
        private const float DegreePenalty = 0.5f;
        private const float InversionPenalty = 100f;
        private const float EdgeWeight = 2f;
        private const float DesiredTriangleSize = 0.25f;
        // Unreal units (centimeters) for each input unit (meters). Nanite rounds its scale in its own units.
        private const float UnrealUnitsPerUnit = 100f;
        private const float SmallestTriangleSize = 0.00002f;
        private const double SmallestWedgeArea = 1e-8;
        private const float NoCollapse = float.PositiveInfinity;
        private const int MaximumAttributes = 32;
        #endregion

        #region State
        private ClusterQuadricMesh _mesh;
        private ClusterQuadricSettings _settings;
        private int _stride;
        private bool _zeroWeights;
        private float _scale;
        private float3 _origin;

        // Working positions in Nanite space, and which positions are left.
        private UnsafeList<float3> _positions;
        private UnsafeList<byte> _positionAlive;
        private UnsafeList<byte> _positionMoved;
        private UnsafeList<uint> _triangleMirror;
        private UnsafeList<byte> _triangleRemoved;
        private int _remainingTriangles;

        // The corners at each position: a doubly linked list.
        private UnsafeList<int> _firstCorner;
        private UnsafeList<int> _nextCorner;
        private UnsafeList<int> _previousCorner;

        // The pairs. A pair has two ends (pair x 2 + side). The ends at each position: a doubly linked list.
        private UnsafeList<int2> _pairs;
        private UnsafeList<int> _firstEnd;
        private UnsafeList<int> _nextEnd;
        private UnsafeList<int> _previousEnd;

        // A binary min heap of pairs by error.
        private UnsafeList<int> _heap;
        private UnsafeList<float> _heapKey;
        private UnsafeList<int> _heapSlot;

        // The surface area change of each material (Preserve Area).
        private UnsafeHashMap<int, float> _areaDelta;

        // Scratch of one evaluation.
        private UnsafeList<int> _adjacent;
        private UnsafeList<int> _adjacentFlags;
        private UnsafeList<int> _wedgeOf;
        private UnsafeList<int> _wedgeParent;
        private UnsafeList<double> _wedgeArea;
        private UnsafeList<float> _wedgeAttributes;
        // The adjacent triangles of each wedge in index order: members _wedgeStart[wedge] to _wedgeStart[wedge + 1].
        private UnsafeList<int> _wedgeStart;
        private UnsafeList<int> _wedgeMembers;
        // The plane and the attribute gradients of each adjacent triangle, relative to the origin of the evaluation. A
        // high-valence position has many triangles and wedges: each wedge loop reads only its own members.
        private UnsafeList<TriangleQuadric> _adjacentPlane;
        private UnsafeList<double4> _adjacentGradient;
        // Lookups of one evaluation, empty between evaluations: the slot of each triangle in _adjacent (-1: none), the
        // first adjacent triangle of each vertex, and the neighbor sides of each position (bit 0: p0, bit 1: p1).
        private UnsafeList<int> _triangleSlot;
        private UnsafeHashMap<int, int> _vertexSlot;
        private UnsafeList<byte> _neighborSides;
        // The number of corners at each position.
        private UnsafeList<int> _cornerCount;
        private UnsafeList<int> _neighbors0;
        private UnsafeList<int> _neighbors1;
            private UnsafeList<EdgeCount> _lockedEdges;
        private UnsafeList<int> _reevaluate;
        #endregion

        #region Simplify
        /// <summary>
        /// Simplifies the mesh in place to at most the target triangle count, if the collapses can reach it.
        /// </summary>
        /// <returns>The largest collapse error, in input units.</returns>
        public static float Simplify(ref ClusterQuadricMesh mesh, int targetTriangles, in ClusterQuadricSettings settings)
        {
            var simplifier = new ClusterQuadricSimplifier();
            simplifier.Begin(ref mesh, settings);
            float error = simplifier.Run(math.max(1, targetTriangles));
            if (settings.PreserveArea) simplifier.PreserveSurfaceArea();
            simplifier.End(ref mesh);
            simplifier.Dispose();
            return error;
        }

        private float Run(int targetTriangles)
        {
            float largest = 0f;
            while (_heap.Length > 0 && _remainingTriangles > targetTriangles)
            {
                int pair = _heap[0];
                if (!(_heapKey[pair] < NoCollapse)) break;

                HeapRemove(pair);
                float error = EvaluateMerge(pair, true);
                if (error < NoCollapse && error > largest) largest = error;
                if (_remainingTriangles <= targetTriangles) break;

                for (int index = 0; index < _reevaluate.Length; index++)
                {
                    int other = _reevaluate[index];
                    if (_pairs[other].x >= 0) HeapAdd(other, EvaluateMerge(other, false));
                }
                _reevaluate.Clear();
            }
            return math.sqrt(largest) / _scale;
        }
        #endregion

        #region Setup
        private void Begin(ref ClusterQuadricMesh mesh, in ClusterQuadricSettings settings)
        {
            _mesh = mesh;
            _settings = settings;
            _stride = math.min(mesh.Stride, MaximumAttributes);
            _zeroWeights = false;
            while (_settings.Weights.Length < _stride)
            {
                _settings.Weights.Add(0f);
            }
            for (int attribute = 0; attribute < _stride; attribute++)
            {
                if (_settings.Weights[attribute] == 0f) _zeroWeights = true;
            }

            int positionCount = mesh.Positions.Length;
            int vertexCount = mesh.VertexPosition.Length;
            int cornerCount = mesh.Indices.Length;
            int triangleCount = cornerCount / 3;

            // The lossless power of two scale of FCluster::SimplifyTriangles: the mean triangle becomes 0.25 long.
            double area = 0;
            float3 low = mesh.Positions.Length > 0 ? mesh.Positions[0] : float3.zero;
            for (int position = 1; position < positionCount; position++)
            {
                low = math.min(low, mesh.Positions[position]);
            }
            for (int corner = 0; corner < cornerCount; corner += 3)
            {
                area += TriangleArea(mesh.Positions[mesh.VertexPosition[mesh.Indices[corner]]],
                    mesh.Positions[mesh.VertexPosition[mesh.Indices[corner + 1]]],
                    mesh.Positions[mesh.VertexPosition[mesh.Indices[corner + 2]]]);
            }
            float size = triangleCount > 0 ? (float)math.sqrt(area / triangleCount) * UnrealUnitsPerUnit : 0f;
            int exponent = math.clamp(Exponent(DesiredTriangleSize) - Exponent(math.max(size, SmallestTriangleSize)),
                -126, 127);
            _scale = UnrealUnitsPerUnit * math.asfloat((exponent + 127) << 23);
            _origin = low;

            _positions = new UnsafeList<float3>(positionCount + 1, Allocator.Persistent);
            _positionAlive = new UnsafeList<byte>(positionCount + 1, Allocator.Persistent);
            _positionMoved = new UnsafeList<byte>(positionCount + 1, Allocator.Persistent);
            _firstCorner = new UnsafeList<int>(positionCount + 1, Allocator.Persistent);
            _firstEnd = new UnsafeList<int>(positionCount + 1, Allocator.Persistent);
            _cornerCount = new UnsafeList<int>(positionCount + 1, Allocator.Persistent);
            _neighborSides = new UnsafeList<byte>(positionCount + 1, Allocator.Persistent);
            for (int position = 0; position < positionCount; position++)
            {
                _positions.Add((mesh.Positions[position] - _origin) * _scale);
                _positionAlive.Add(0);
                _positionMoved.Add(0);
                _firstCorner.Add(-1);
                _firstEnd.Add(-1);
                _cornerCount.Add(0);
                _neighborSides.Add(0);
            }

            _nextCorner = new UnsafeList<int>(cornerCount + 1, Allocator.Persistent);
            _previousCorner = new UnsafeList<int>(cornerCount + 1, Allocator.Persistent);
            _nextCorner.Resize(cornerCount);
            _previousCorner.Resize(cornerCount);
            _triangleRemoved = new UnsafeList<byte>(triangleCount + 1, Allocator.Persistent);
            _triangleMirror = new UnsafeList<uint>(triangleCount + 1, Allocator.Persistent);
            _triangleSlot = new UnsafeList<int>(triangleCount + 1, Allocator.Persistent);
            _remainingTriangles = triangleCount;
            for (int triangle = 0; triangle < triangleCount; triangle++)
            {
                _triangleRemoved.Add(0);
                _triangleMirror.Add(MirrorBits(triangle));
                _triangleSlot.Add(-1);
                for (int side = 0; side < 3; side++)
                {
                    int corner = triangle * 3 + side;
                    int position = CornerPosition(corner);
                    _positionAlive[position] = 1;
                    LinkCorner(corner, position);
                }
            }
            if (_mesh.VertexChanged.Length != vertexCount)
            {
                _mesh.VertexChanged.Clear();
                for (int vertex = 0; vertex < vertexCount; vertex++)
                {
                    _mesh.VertexChanged.Add(0);
                }
            }

            _pairs = new UnsafeList<int2>(cornerCount + 1, Allocator.Persistent);
            _nextEnd = new UnsafeList<int>(cornerCount * 2 + 1, Allocator.Persistent);
            _previousEnd = new UnsafeList<int>(cornerCount * 2 + 1, Allocator.Persistent);
            for (int corner = 0; corner < cornerCount; corner++)
            {
                int a = CornerPosition(corner);
                int b = CornerPosition(NextCorner(corner));
                if (a == b || FindPair(a, b) >= 0) continue;

                AddPair(math.min(a, b), math.max(a, b));
            }

            _heap = new UnsafeList<int>(_pairs.Length + 1, Allocator.Persistent);
            _heapKey = new UnsafeList<float>(_pairs.Length + 1, Allocator.Persistent);
            _heapSlot = new UnsafeList<int>(_pairs.Length + 1, Allocator.Persistent);
            _heapKey.Resize(_pairs.Length);
            _heapSlot.Resize(_pairs.Length);
            for (int pair = 0; pair < _pairs.Length; pair++)
            {
                _heapSlot[pair] = -1;
            }

            _areaDelta = new UnsafeHashMap<int, float>(16, Allocator.Persistent);
            _adjacent = new UnsafeList<int>(64, Allocator.Persistent);
            _adjacentFlags = new UnsafeList<int>(64, Allocator.Persistent);
            _wedgeOf = new UnsafeList<int>(64, Allocator.Persistent);
            _wedgeParent = new UnsafeList<int>(64, Allocator.Persistent);
            _wedgeArea = new UnsafeList<double>(16, Allocator.Persistent);
            _wedgeAttributes = new UnsafeList<float>(16 * math.max(1, _stride), Allocator.Persistent);
            _wedgeStart = new UnsafeList<int>(17, Allocator.Persistent);
            _wedgeMembers = new UnsafeList<int>(64, Allocator.Persistent);
            _adjacentPlane = new UnsafeList<TriangleQuadric>(64, Allocator.Persistent);
            _adjacentGradient = new UnsafeList<double4>(64 * math.max(1, _stride), Allocator.Persistent);
            _vertexSlot = new UnsafeHashMap<int, int>(64, Allocator.Persistent);
            _neighbors0 = new UnsafeList<int>(32, Allocator.Persistent);
            _neighbors1 = new UnsafeList<int>(32, Allocator.Persistent);
            _lockedEdges = new UnsafeList<EdgeCount>(16, Allocator.Persistent);
            _reevaluate = new UnsafeList<int>(64, Allocator.Persistent);

            for (int pair = 0; pair < _pairs.Length; pair++)
            {
                HeapAdd(pair, EvaluateMerge(pair, false));
            }
        }

        // Writes the result back: moved positions in input units and the triangles that are left.
        private void End(ref ClusterQuadricMesh mesh)
        {
            for (int position = 0; position < _positions.Length; position++)
            {
                if (_positionMoved[position] != 0) _mesh.Positions[position] = _positions[position] / _scale + _origin;
            }
            int write = 0;
            for (int triangle = 0; triangle < _triangleRemoved.Length; triangle++)
            {
                if (_triangleRemoved[triangle] != 0) continue;

                _mesh.Indices[write * 3] = _mesh.Indices[triangle * 3];
                _mesh.Indices[write * 3 + 1] = _mesh.Indices[triangle * 3 + 1];
                _mesh.Indices[write * 3 + 2] = _mesh.Indices[triangle * 3 + 2];
                _mesh.Materials[write] = _mesh.Materials[triangle];
                write++;
            }
            _mesh.Indices.Resize(write * 3);
            _mesh.Materials.Resize(write);
            mesh = _mesh;
        }

        // FCluster::SimplifyTriangles: a UV channel with a mirrored triangle is an attribute seam (bit set: the UV area
        // is not negative).
        private uint MirrorBits(int triangle)
        {
            uint bits = 0;
            ClusterAttributeLayout layout = _settings.Layout;
            for (int channel = 0; channel < layout.UvCount && channel < 8; channel++)
            {
                int offset = layout.FirstUv + 2 * channel;
                if (offset + 1 >= _stride) break;

                float2 a = Uv(_mesh.Indices[triangle * 3], offset);
                float2 b = Uv(_mesh.Indices[triangle * 3 + 1], offset);
                float2 c = Uv(_mesh.Indices[triangle * 3 + 2], offset);
                float2 ab = b - a;
                float2 ac = c - a;
                if (ab.x * ac.y - ab.y * ac.x >= 0f) bits |= 1u << channel;
            }
            return bits;
        }

        private float2 Uv(int vertex, int offset)
        {
            return new float2(_mesh.Attributes[vertex * _mesh.Stride + offset],
                _mesh.Attributes[vertex * _mesh.Stride + offset + 1]);
        }

        // The unbiased float exponent (FFloat32 Components.Exponent - 127).
        private static int Exponent(float value)
        {
            return ((math.asint(value) >> 23) & 0xFF) - 127;
        }
        #endregion

        #region Evaluate
        // FMeshSimplifier::EvaluateMerge. Without move: the heap key (with penalties). With move: collapses the pair and
        // returns its error (without penalties), or NoCollapse.
        private float EvaluateMerge(int pair, bool move)
        {
            int p0 = _pairs[pair].x;
            int p1 = _pairs[pair].y;
            if (p0 < 0 || math.all(_positions[p0] == _positions[p1])) return 0f;

            // A locked position keeps its index: it is the one that is left after the collapse.
            if (_mesh.Locked[p0] != 0 && _mesh.Locked[p1] == 0) (p0, p1) = (p1, p0);

            int degree = Gather(p0, p1);
            int triangles = _adjacent.Length;
            if (degree == 0) return 0f;
            // The collapse would remove all triangles that are left.
            if (degree == _remainingTriangles * 2) return 0f;

            bool locked0 = _mesh.Locked[p0] != 0;
            bool locked1 = _mesh.Locked[p1] != 0;
            if (locked0 && locked1) return NoCollapse;
            if (_settings.StrictTopology && TopologyConflict(p0, p1, locked0, locked1))
            {
                return NoCollapse;
            }

            float penalty = 0f;
            if (degree > DegreeLimit) penalty += DegreePenalty * (degree - DegreeLimit);

            int wedges = BuildWedges(p0, p1);
            _wedgeAttributes.Resize(math.max(1, wedges * _stride), NativeArrayOptions.ClearMemory);
            float3 origin = _positions[p0];
            PrepareQuadrics(origin);
            float3 position;
            if (locked0 || locked1)
            {
                position = locked0 ? _positions[p0] : _positions[p1];
                if (!IsValidPosition(position, p0, p1)) penalty += InversionPenalty;
            }
            else if (!Optimize(p0, p1, wedges, origin, out position))
            {
                position = 0.5f * (_positions[p0] + _positions[p1]);
                if (!IsValidPosition(position, p0, p1)) penalty += InversionPenalty;
            }

            bool fixedAttributes = locked0 != locked1 || _zeroWeights;
            if (fixedAttributes) CopyWedgeAttributes(p0, p1, position);
            double error = 0, surfaceArea = 0;
            for (int wedge = 0; wedge < wedges; wedge++)
            {
                double wedgeArea = _wedgeArea[wedge];
                if (wedgeArea > SmallestWedgeArea)
                {
                    error += math.min(WedgeError(wedge, position, origin, !fixedAttributes), wedgeArea);
                }
                surfaceArea += wedgeArea;
            }
            error += EdgeError(p0, p1, position);

            // Limit the error to the area that the collapse can change. Removing a separate piece costs its area.
            error = math.min(error, surfaceArea);
            if (triangles == 1 || (triangles == 2 && degree == 4)) error = surfaceArea;

            if (!move) return (float)error + penalty;

            Collapse(p0, p1, position);
            return (float)error;
        }

        // The adjacent triangles of both positions, and for each the corners at p0 (bits 0-2) and at p1 (bits 3-5).
        // Returns the degree: the number of corners at the two positions.
        private int Gather(int p0, int p1)
        {
            _adjacent.Clear();
            _adjacentFlags.Clear();
            int degree = 0;
            for (int side = 0; side < 2; side++)
            {
                int position = side == 0 ? p0 : p1;
                for (int corner = _firstCorner[position]; corner >= 0; corner = _nextCorner[corner])
                {
                    degree++;
                    int triangle = corner / 3;
                    int slot = _triangleSlot[triangle];
                    if (slot < 0)
                    {
                        slot = _adjacent.Length;
                        _triangleSlot[triangle] = slot;
                        _adjacent.Add(triangle);
                        _adjacentFlags.Add(0);
                    }
                    _adjacentFlags[slot] |= 1 << (corner % 3 + side * 3);
                }
            }
            for (int index = 0; index < _adjacent.Length; index++)
            {
                _triangleSlot[_adjacent[index]] = -1;
            }
            return degree;
        }

        // Wedges: adjacent triangles that share a vertex at p0 or at p1. Fills _wedgeOf (for each adjacent triangle),
        // _wedgeArea and the wedge members. Returns the wedge count.
        private int BuildWedges(int p0, int p1)
        {
            int count = _adjacent.Length;
            _wedgeParent.Clear();
            for (int index = 0; index < count; index++)
            {
                _wedgeParent.Add(index);
            }
            // Each triangle joins the first triangle with the same vertex. A vertex is at one position, so all its
            // corners in the adjacent triangles are at p0 or p1.
            _vertexSlot.Clear();
            for (int index = 0; index < count; index++)
            {
                int triangle = _adjacent[index];
                for (int side = 0; side < 3; side++)
                {
                    if ((_adjacentFlags[index] & (9 << side)) == 0) continue;

                    int vertex = _mesh.Indices[triangle * 3 + side];
                    if (_vertexSlot.TryGetValue(vertex, out int first)) Union(index, first);
                    else _vertexSlot.Add(vertex, index);
                }
            }
            _wedgeOf.Clear();
            _wedgeArea.Clear();
            for (int index = 0; index < count; index++)
            {
                _wedgeOf.Add(-1);
            }
            int wedges = 0;
            for (int index = 0; index < count; index++)
            {
                int root = Root(index);
                if (_wedgeOf[root] < 0)
                {
                    _wedgeOf[root] = wedges++;
                    _wedgeArea.Add(0);
                }
                _wedgeOf[index] = _wedgeOf[root];
            }
            for (int index = 0; index < count; index++)
            {
                int triangle = _adjacent[index];
                _wedgeArea[_wedgeOf[index]] += TriangleArea(_positions[CornerPosition(triangle * 3)],
                    _positions[CornerPosition(triangle * 3 + 1)], _positions[CornerPosition(triangle * 3 + 2)]);
            }
            // The members of each wedge in index order (a counting sort), so each wedge sums in the same order as a
            // pass over all adjacent triangles.
            _wedgeStart.Clear();
            _wedgeStart.Resize(wedges + 1, NativeArrayOptions.ClearMemory);
            for (int index = 0; index < count; index++)
            {
                _wedgeStart[_wedgeOf[index] + 1]++;
            }
            for (int wedge = 0; wedge < wedges; wedge++)
            {
                _wedgeStart[wedge + 1] += _wedgeStart[wedge];
            }
            _wedgeMembers.Resize(count);
            for (int index = 0; index < count; index++)
            {
                int wedge = _wedgeOf[index];
                _wedgeMembers[_wedgeStart[wedge]] = index;
                _wedgeStart[wedge]++;
            }
            // Each start moved to the next start: move them back.
            for (int wedge = wedges; wedge > 0; wedge--)
            {
                _wedgeStart[wedge] = _wedgeStart[wedge - 1];
            }
            _wedgeStart[0] = 0;
            return wedges;
        }

        // The plane and the attribute gradients of each adjacent triangle, relative to the origin.
        private void PrepareQuadrics(float3 origin)
        {
            int count = _adjacent.Length;
            _adjacentPlane.Resize(count);
            _adjacentGradient.Resize(math.max(1, count * _stride));
            for (int index = 0; index < count; index++)
            {
                int triangle = _adjacent[index];
                _adjacentPlane[index] = Plane(triangle, origin);
                for (int attribute = 0; attribute < _stride; attribute++)
                {
                    _adjacentGradient[index * _stride + attribute] = Gradient(triangle, attribute, origin);
                }
            }
        }

        private int Root(int index)
        {
            while (_wedgeParent[index] != index)
            {
                _wedgeParent[index] = _wedgeParent[_wedgeParent[index]];
                index = _wedgeParent[index];
            }
            return index;
        }

        private void Union(int a, int b)
        {
            int rootA = Root(a);
            int rootB = Root(b);
            if (rootA != rootB) _wedgeParent[math.max(rootA, rootB)] = math.min(rootA, rootB);
        }
        #endregion

        #region Quadrics
        // The plane and the attribute gradients of one triangle, relative to the origin. Attributes are weighted.
        private struct TriangleQuadric
        {
            public double3 Normal;
            public double Offset;
            public double Area;
        }

        private TriangleQuadric Plane(int triangle, float3 origin)
        {
            double3 a = (double3)(_positions[CornerPosition(triangle * 3)] - origin);
            double3 b = (double3)(_positions[CornerPosition(triangle * 3 + 1)] - origin);
            double3 c = (double3)(_positions[CornerPosition(triangle * 3 + 2)] - origin);
            double3 normal = math.cross(b - a, c - a);
            double length = math.length(normal);
            var quadric = new TriangleQuadric();
            if (0.5 * length < 1e-12) return quadric;

            quadric.Normal = normal / length;
            quadric.Offset = -math.dot(quadric.Normal, a);
            quadric.Area = 0.5 * length;
            return quadric;
        }

        // The gradient (x, y, z) and the offset (w) of one weighted attribute over the plane of a triangle.
        private double4 Gradient(int triangle, int attribute, float3 origin)
        {
            double3 a = (double3)(_positions[CornerPosition(triangle * 3)] - origin);
            double3 b = (double3)(_positions[CornerPosition(triangle * 3 + 1)] - origin);
            double3 c = (double3)(_positions[CornerPosition(triangle * 3 + 2)] - origin);
            double weight = _settings.Weights[attribute];
            double va = weight * _mesh.Attributes[_mesh.Indices[triangle * 3] * _mesh.Stride + attribute];
            double vb = weight * _mesh.Attributes[_mesh.Indices[triangle * 3 + 1] * _mesh.Stride + attribute];
            double vc = weight * _mesh.Attributes[_mesh.Indices[triangle * 3 + 2] * _mesh.Stride + attribute];
            double3 e1 = b - a;
            double3 e2 = c - a;
            double d00 = math.dot(e1, e1);
            double d01 = math.dot(e1, e2);
            double d11 = math.dot(e2, e2);
            double denominator = d00 * d11 - d01 * d01;
            if (!(math.abs(denominator) > 1e-30)) return new double4(0, 0, 0, va);

            double inverse = 1.0 / denominator;
            // Barycentric weights of a point q: v = (d11 (q.e1) - d01 (q.e2)) / den, w = (d00 (q.e2) - d01 (q.e1)) / den.
            double3 gradientV = (d11 * e1 - d01 * e2) * inverse;
            double3 gradientW = (d00 * e2 - d01 * e1) * inverse;
            double3 gradient = gradientV * (vb - va) + gradientW * (vc - va);
            return new double4(gradient, va - math.dot(gradient, a));
        }

        // Solves the summed quadric of all wedges (attributes at their optimum) and the edge quadrics for the best
        // position. As UE 5.8 FQuadricAttrOptimizer, the attribute terms of all wedges are pooled: the sum over wedges of
        // q q^T and q r is divided once by the summed wedge area (not each wedge by its own area, which is the exact
        // optimum but another position on seams; Stage N seam pair probe 12-03). False when no valid position is found
        // (the caller takes the midpoint).
        private unsafe bool Optimize(int p0, int p1, int wedges, float3 origin, out float3 position)
        {
            double3x3 matrix = double3x3.zero;
            double3 linear = double3.zero;
            double3x3 pooledOuter = double3x3.zero;
            double3 pooledCross = double3.zero;
            double pooledArea = 0;
            for (int wedge = 0; wedge < wedges; wedge++)
            {
                int first = _wedgeStart[wedge];
                int last = _wedgeStart[wedge + 1];
                double area = 0;
                double3x3 wedgeMatrix = double3x3.zero;
                double3 wedgeLinear = double3.zero;
                for (int member = first; member < last; member++)
                {
                    TriangleQuadric plane = _adjacentPlane[_wedgeMembers[member]];
                    if (plane.Area <= 0) continue;

                    area += plane.Area;
                    wedgeMatrix += plane.Area * Outer(plane.Normal, plane.Normal);
                    wedgeLinear += plane.Area * plane.Offset * plane.Normal;
                }
                // Each attribute adds sum(a g g^T) and sum(a d g) to the wedge, and q q^T and q r to the pooled terms,
                // with q = sum(a g), r = sum(a d).
                for (int attribute = 0; attribute < _stride && area > 0; attribute++)
                {
                    double3x3 gradients = double3x3.zero;
                    double3 cross = double3.zero;
                    double3 q = double3.zero;
                    double r = 0;
                    for (int member = first; member < last; member++)
                    {
                        int index = _wedgeMembers[member];
                        TriangleQuadric plane = _adjacentPlane[index];
                        if (plane.Area <= 0) continue;

                        double4 g = _adjacentGradient[index * _stride + attribute];
                        gradients += plane.Area * Outer(g.xyz, g.xyz);
                        cross += plane.Area * g.w * g.xyz;
                        q += plane.Area * g.xyz;
                        r += plane.Area * g.w;
                    }
                    wedgeMatrix += gradients;
                    wedgeLinear += cross;
                    pooledOuter += Outer(q, q);
                    pooledCross += q * r;
                }
                // FQuadricAttrOptimizer::AddQuadric skips a wedge below SMALL_NUMBER area.
                if (area < 1e-8) continue;

                pooledArea += area;
                matrix += wedgeMatrix;
                linear += wedgeLinear;
            }
            if (pooledArea > 1e-12)
            {
                matrix -= pooledOuter / pooledArea;
                linear -= pooledCross / pooledArea;
            }
            AddEdgeQuadrics(p0, p1, origin, ref matrix, ref linear);
            // The system matrix * p = target (FQuadricAttrOptimizer: M p = b).
            double3 target = -linear;

            // The volume constraint (FQuadricAttrOptimizer::OptimizeVolume): the sum of the scaled triangle normals nv
            // and the offset dv keep the enclosed volume (nv . p = -dv), solved with a Lagrange multiplier.
            double3 volumeNormal = double3.zero;
            double volumeOffset = 0;
            for (int index = 0; index < _adjacent.Length; index++)
            {
                int triangle = _adjacent[index];
                double3 a = (double3)(_positions[CornerPosition(triangle * 3)] - origin);
                double3 b = (double3)(_positions[CornerPosition(triangle * 3 + 1)] - origin);
                double3 c = (double3)(_positions[CornerPosition(triangle * 3 + 2)] - origin);
                double3 normal = math.cross(c - a, b - a);
                volumeNormal += normal;
                volumeOffset -= math.dot(normal, a);
            }
            double volumeSquared = math.dot(volumeNormal, volumeNormal);
            double* system = stackalloc double[16];
            double* values = stackalloc double[4];
            if (volumeSquared > 1e-12)
            {
                for (int row = 0; row < 3; row++)
                {
                    for (int column = 0; column < 3; column++)
                    {
                        system[row * 4 + column] = matrix[column][row];
                    }
                    system[row * 4 + 3] = volumeNormal[row];
                    system[12 + row] = volumeNormal[row];
                    values[row] = target[row];
                }
                system[15] = 0;
                values[3] = -volumeOffset;
                if (SolveSystem(system, values, 4))
                {
                    position = (float3)new double3(values[0], values[1], values[2]) + origin;
                    if (IsValidPosition(position, p0, p1)) return true;
                }
            }
            // Without the volume constraint (FQuadricAttrOptimizer::Optimize).
            for (int row = 0; row < 3; row++)
            {
                for (int column = 0; column < 3; column++)
                {
                    system[row * 3 + column] = matrix[column][row];
                }
                values[row] = target[row];
            }
            if (SolveSystem(system, values, 3))
            {
                position = (float3)new double3(values[0], values[1], values[2]) + origin;
                if (IsValidPosition(position, p0, p1)) return true;
            }
            // A point on the edge between both positions (FQuadricAttrOptimizer::OptimizeLinear: least squares with
            // the volume constraint, clamped to the edge).
            double3 start = (double3)(_positions[p0] - origin);
            double3 end = (double3)(_positions[p1] - origin);
            double3 m0 = math.mul(matrix, start);
            double3 m01 = math.mul(matrix, end) - m0;
            double m01Squared = math.dot(m01, m01);
            if (m01Squared >= 1e-16)
            {
                double3 bm0 = target - m0;
                double t = math.dot(m01, bm0) / m01Squared;
                if (volumeSquared > 1e-12)
                {
                    double nv0 = math.dot(volumeNormal, start);
                    double nv01 = math.dot(volumeNormal, end) - nv0;
                    double ataXX = m01Squared + nv01 * nv01;
                    double ataXY = math.dot(m01, volumeNormal);
                    double determinant = ataXX * volumeSquared - ataXY * ataXY;
                    if (math.abs(determinant) > 1e-16)
                    {
                        double atb0 = math.dot(m01, bm0) - (volumeOffset + nv0) * nv01;
                        double atb1 = math.dot(volumeNormal, bm0);
                        t = (volumeSquared * atb0 - ataXY * atb1) / determinant;
                    }
                }
                t = math.clamp(t, 0, 1);
                position = (float3)(start * (1 - t) + end * t) + origin;
                if (IsValidPosition(position, p0, p1)) return true;
            }
            position = default;
            return false;
        }

        // Gaussian elimination with partial pivoting (pivots below 1e-12 fail, as LUPFactorize). The solution replaces
        // the values.
        private static unsafe bool SolveSystem(double* system, double* values, int size)
        {
            for (int column = 0; column < size; column++)
            {
                int pivot = column;
                double largest = math.abs(system[column * size + column]);
                for (int row = column + 1; row < size; row++)
                {
                    double value = math.abs(system[row * size + column]);
                    if (value > largest)
                    {
                        largest = value;
                        pivot = row;
                    }
                }
                if (!(largest > 1e-12)) return false;

                if (pivot != column)
                {
                    for (int item = 0; item < size; item++)
                    {
                        (system[pivot * size + item], system[column * size + item]) =
                            (system[column * size + item], system[pivot * size + item]);
                    }
                    (values[pivot], values[column]) = (values[column], values[pivot]);
                }
                for (int row = column + 1; row < size; row++)
                {
                    double factor = system[row * size + column] / system[column * size + column];
                    for (int item = column; item < size; item++)
                    {
                        system[row * size + item] -= factor * system[column * size + item];
                    }
                    values[row] -= factor * values[column];
                }
            }
            for (int row = size - 1; row >= 0; row--)
            {
                double sum = values[row];
                for (int item = row + 1; item < size; item++)
                {
                    sum -= system[row * size + item] * values[item];
                }
                values[row] = sum / system[row * size + row];
                if (!math.isfinite(values[row])) return false;
            }
            return true;
        }

        private static double3x3 Outer(double3 a, double3 b)
        {
            return new double3x3(a * b.x, a * b.y, a * b.z);
        }

        // The error of one wedge at a position: plane error plus attribute error, with the optimal attributes of the
        // wedge (optimal) or with the attributes in _wedgeAttributes.
        private double WedgeError(int wedge, float3 position, float3 origin, bool optimal)
        {
            double3 point = (double3)(position - origin);
            double error = 0, area = 0;
            int first = _wedgeStart[wedge];
            int last = _wedgeStart[wedge + 1];
            for (int member = first; member < last; member++)
            {
                TriangleQuadric plane = _adjacentPlane[_wedgeMembers[member]];
                if (plane.Area <= 0) continue;

                double distance = math.dot(plane.Normal, point) + plane.Offset;
                error += plane.Area * distance * distance;
                area += plane.Area;
            }
            for (int attribute = 0; attribute < _stride && area > 0; attribute++)
            {
                double sum = 0, squares = 0;
                for (int member = first; member < last; member++)
                {
                    int index = _wedgeMembers[member];
                    TriangleQuadric plane = _adjacentPlane[index];
                    if (plane.Area <= 0) continue;

                    double4 g = _adjacentGradient[index * _stride + attribute];
                    double value = math.dot(g.xyz, point) + g.w;
                    sum += plane.Area * value;
                    squares += plane.Area * value * value;
                }
                if (optimal)
                {
                    double best = sum / area;
                    error += math.max(0, squares - sum * best);
                    _wedgeAttributes[wedge * _stride + attribute] = _settings.Weights[attribute] > 0f ?
                        (float)(best / _settings.Weights[attribute]) : _wedgeAttributes[wedge * _stride + attribute];
                }
                else
                {
                    double weighted = _settings.Weights[attribute] * (double)_wedgeAttributes[wedge * _stride + attribute];
                    // sum(a (v - s)^2) = sum(a v^2) - 2 s sum(a v) + s^2 A.
                    error += math.max(0, squares - 2 * weighted * sum + weighted * weighted * area);
                }
            }
            return error;
        }

        // The attributes of each wedge from its vertex at the position closest to the new position (FMeshSimplifier
        // when one position is locked or when an attribute weight is zero).
        private void CopyWedgeAttributes(int p0, int p1, float3 position)
        {
            bool fromFirst = math.distancesq(position, _positions[p0]) <= math.distancesq(position, _positions[p1]);
            for (int pass = 0; pass < 2; pass++)
            {
                // The farthest first, so that the closest writes last.
                int side = (pass == 0) == fromFirst ? 1 : 0;
                for (int index = 0; index < _adjacent.Length; index++)
                {
                    int triangle = _adjacent[index];
                    for (int corner = 0; corner < 3; corner++)
                    {
                        if ((_adjacentFlags[index] & (1 << (corner + side * 3))) == 0) continue;

                        int vertex = _mesh.Indices[triangle * 3 + corner];
                        for (int attribute = 0; attribute < _stride; attribute++)
                        {
                            _wedgeAttributes[_wedgeOf[index] * _stride + attribute] =
                                _mesh.Attributes[vertex * _mesh.Stride + attribute];
                        }
                    }
                }
            }
        }

        // The edges at p0 or p1 without a matching opposite edge (same vertices, material and mirror bits) get an edge
        // quadric: weight 2 x the edge length, half when only the positions match (an attribute seam).
        private void AddEdgeQuadrics(int p0, int p1, float3 origin, ref double3x3 matrix, ref double3 linear)
        {
            for (int index = 0; index < _adjacent.Length; index++)
            {
                int triangle = _adjacent[index];
                for (int side = 0; side < 3; side++)
                {
                    if (!EdgeQuadric(index, side, out double weight, out double3 start, out double3 direction, origin))
                    {
                        continue;
                    }
                    double3x3 projection = weight * (double3x3.identity - Outer(direction, direction));
                    matrix += projection;
                    linear -= math.mul(projection, start);
                }
            }
        }

        private double EdgeError(int p0, int p1, float3 position)
        {
            float3 origin = _positions[p0];
            double3 point = (double3)(position - origin);
            double error = 0;
            for (int index = 0; index < _adjacent.Length; index++)
            {
                for (int side = 0; side < 3; side++)
                {
                    if (!EdgeQuadric(index, side, out double weight, out double3 start, out double3 direction, origin))
                    {
                        continue;
                    }
                    double3 offset = point - start;
                    double3 across = offset - math.dot(offset, direction) * direction;
                    error += weight * math.dot(across, across);
                }
            }
            return error;
        }

        // The edge quadric of the edge from corner side to the next corner of adjacent triangle index, if it has one.
        private bool EdgeQuadric(int index, int side, out double weight, out double3 start, out double3 direction,
            float3 origin)
        {
            weight = 0;
            start = default;
            direction = default;
            int flags = _adjacentFlags[index];
            int next = (side + 1) % 3;
            // FMeshSimplifier: only edges with one end at the pair.
            if ((flags & (9 << side)) == 0 && (flags & (9 << next)) == 0) return false;

            int triangle = _adjacent[index];
            int u = _mesh.Indices[triangle * 3 + side];
            int v = _mesh.Indices[triangle * 3 + next];
            int pu = _mesh.VertexPosition[u];
            int pv = _mesh.VertexPosition[v];
            // The opposite edges (pv to pu), found from the position with fewer corners: a high-valence position has
            // many corners.
            bool positional = false;
            bool fromEnd = _cornerCount[pv] <= _cornerCount[pu];
            for (int corner = _firstCorner[fromEnd ? pv : pu]; corner >= 0; corner = _nextCorner[corner])
            {
                int edgeCorner = fromEnd ? corner : NextCorner(NextCorner(corner));
                int otherTriangle = corner / 3;
                int x = _mesh.Indices[edgeCorner];
                int y = _mesh.Indices[NextCorner(edgeCorner)];
                if (_mesh.VertexPosition[x] != pv || _mesh.VertexPosition[y] != pu) continue;

                if (x == v && y == u && _mesh.Materials[otherTriangle] == _mesh.Materials[triangle] &&
                    _triangleMirror[otherTriangle] == _triangleMirror[triangle])
                {
                    return false;
                }
                positional = true;
            }
            double3 a = (double3)(_positions[pu] - origin);
            double3 edge = (double3)(_positions[pv] - _positions[pu]);
            double length = math.length(edge);
            if (length < 1e-8) return false;

            weight = EdgeWeight * (positional ? 0.5 : 1.0) * length;
            start = a;
            direction = edge / length;
            return true;
        }

        // FMeshSimplifier IsValidPosition: near the bounds of the adjacent triangles, and no triangle with one moved
        // corner flips.
        private bool IsValidPosition(float3 position, int p0, int p1)
        {
            float3 low = new float3(float.MaxValue);
            float3 high = new float3(float.MinValue);
            for (int index = 0; index < _adjacent.Length; index++)
            {
                int triangle = _adjacent[index];
                for (int corner = 0; corner < 3; corner++)
                {
                    float3 point = _positions[CornerPosition(triangle * 3 + corner)];
                    low = math.min(low, point);
                    high = math.max(high, point);
                }
            }
            float3 outside = math.max(0f, math.max(low - position, position - high));
            if (math.lengthsq(outside) > math.lengthsq(high - low) * 4f) return false;

            for (int index = 0; index < _adjacent.Length; index++)
            {
                int flags = _adjacentFlags[index];
                int moved = -1, count = 0;
                for (int corner = 0; corner < 3; corner++)
                {
                    if ((flags & (9 << corner)) == 0) continue;

                    moved = corner;
                    count++;
                }
                if (count != 1) continue;

                int triangle = _adjacent[index];
                float3 a = _positions[CornerPosition(triangle * 3 + moved)];
                float3 b = _positions[CornerPosition(triangle * 3 + (moved + 1) % 3)];
                float3 c = _positions[CornerPosition(triangle * 3 + (moved + 2) % 3)];
                float3 cb = c - b;
                if (math.dot(math.cross(a - b, cb), math.cross(position - b, cb)) < 0f) return false;
            }
            return true;
        }

        // Strict topology for the group borders: a locked result must not get a new edge to another locked position, and
        // a collapse onto a locked position must not change the edges between locked positions. No link condition (UE
        // 5.8 FMeshSimplifier has none: it merges, then removes degenerate and duplicate triangles, as this simplifier
        // does after each merge; Stage N L1 A/B 12-03: with the link condition, hard groups were 1.17 x UE's error, without
        // it 1.08 x).
        private bool TopologyConflict(int p0, int p1, bool locked0, bool locked1)
        {
            _neighbors0.Clear();
            _neighbors1.Clear();
            for (int index = 0; index < _adjacent.Length; index++)
            {
                int triangle = _adjacent[index];
                int flags = _adjacentFlags[index];
                bool has0 = (flags & 7) != 0;
                bool has1 = (flags & 56) != 0;
                for (int corner = 0; corner < 3; corner++)
                {
                    int position = CornerPosition(triangle * 3 + corner);
                    if (position == p0 || position == p1) continue;

                    int sides = _neighborSides[position];
                    if (has0 && (sides & 1) == 0)
                    {
                        _neighbors0.Add(position);
                        sides |= 1;
                    }
                    if (has1 && (sides & 2) == 0)
                    {
                        _neighbors1.Add(position);
                        sides |= 2;
                    }
                    _neighborSides[position] = (byte)sides;
                }
            }
            bool conflict = false;
            for (int index = 0; index < _neighbors0.Length && locked1 && !conflict; index++)
            {
                int position = _neighbors0[index];
                bool shared = (_neighborSides[position] & 2) != 0;
                if (!shared && _mesh.Locked[position] != 0) conflict = true;
            }
            for (int index = 0; index < _neighbors1.Length && locked0 && !conflict; index++)
            {
                int position = _neighbors1[index];
                if ((_neighborSides[position] & 1) == 0 && _mesh.Locked[position] != 0) conflict = true;
            }
            for (int index = 0; index < _neighbors0.Length; index++)
            {
                _neighborSides[_neighbors0[index]] = 0;
            }
            for (int index = 0; index < _neighbors1.Length; index++)
            {
                _neighborSides[_neighbors1[index]] = 0;
            }
            return conflict || (locked1 && ChangesLockedEdges(p0, p1));
        }

        // True when moving p0 onto the locked p1 changes how many triangles use an edge between two locked positions.
        // Such edges can be group borders, and the result check of the group needs them unchanged.
        private bool ChangesLockedEdges(int p0, int p1)
        {
            _lockedEdges.Clear();
            for (int index = 0; index < _adjacent.Length; index++)
            {
                int triangle = _adjacent[index];
                int a = CornerPosition(triangle * 3);
                int b = CornerPosition(triangle * 3 + 1);
                int c = CornerPosition(triangle * 3 + 2);
                CountLockedEdges(a, b, c, -1);
                int movedA = a == p0 ? p1 : a;
                int movedB = b == p0 ? p1 : b;
                int movedC = c == p0 ? p1 : c;
                if (movedA != movedB && movedB != movedC && movedC != movedA) CountLockedEdges(movedA, movedB, movedC, 1);
            }
            for (int index = 0; index < _lockedEdges.Length; index++)
            {
                if (_lockedEdges[index].Count != 0) return true;
            }
            return false;
        }

        private void CountLockedEdges(int a, int b, int c, int change)
        {
            CountLockedEdge(a, b, change);
            CountLockedEdge(b, c, change);
            CountLockedEdge(c, a, change);
        }

        private void CountLockedEdge(int a, int b, int change)
        {
            if (_mesh.Locked[a] == 0 || _mesh.Locked[b] == 0) return;

            long key = (long)math.min(a, b) << 32 | (uint)math.max(a, b);
            for (int index = 0; index < _lockedEdges.Length; index++)
            {
                if (_lockedEdges[index].Key != key) continue;

                _lockedEdges[index] = new EdgeCount { Key = key, Count = _lockedEdges[index].Count + change };
                return;
            }
            _lockedEdges.Add(new EdgeCount { Key = key, Count = change });
        }

        private struct EdgeCount
        {
            public long Key;
            public int Count;
        }
        #endregion

        #region Collapse
        // Moves p0 and p1 to the position (p1 keeps the result), updates the wedge attributes, fixes the adjacent
        // triangles and the pairs, and lists the pairs to evaluate again.
        private void Collapse(int p0, int p1, float3 position)
        {
            for (int index = 0; index < _adjacent.Length; index++)
            {
                AddAreaDelta(_adjacent[index], -AreaOf(_adjacent[index]));
            }
            bool merged = _mesh.Locked[p0] != 0 || _mesh.Locked[p1] != 0;
            // A position that keeps its value is not written back (the scale round trip is not exact).
            bool moved = math.any(position != _positions[p1]);
            if (moved)
            {
                _positions[p1] = position;
                _positionMoved[p1] = 1;
            }
            _mesh.Locked[p1] = (byte)(merged ? 1 : 0);
            _positionAlive[p0] = 0;

            for (int index = 0; index < _adjacent.Length; index++)
            {
                int triangle = _adjacent[index];
                int wedge = _wedgeOf[index];
                bool attributes = _wedgeArea[wedge] > SmallestWedgeArea;
                for (int corner = 0; corner < 3; corner++)
                {
                    if ((_adjacentFlags[index] & (9 << corner)) == 0) continue;

                    int vertex = _mesh.Indices[triangle * 3 + corner];
                    if (moved || _mesh.VertexPosition[vertex] != p1) _mesh.VertexChanged[vertex] = 1;
                    _mesh.VertexPosition[vertex] = p1;
                    if (!attributes) continue;

                    var old = new FixedList512Bytes<float>();
                    for (int attribute = 0; attribute < _stride; attribute++)
                    {
                        int slot = vertex * _mesh.Stride + attribute;
                        old.Add(_mesh.Attributes[slot]);
                        _mesh.Attributes[slot] = _wedgeAttributes[wedge * _stride + attribute];
                    }
                    CorrectNormal(vertex);
                    for (int attribute = 0; attribute < _stride; attribute++)
                    {
                        if (_mesh.Attributes[vertex * _mesh.Stride + attribute] != old[attribute]) _mesh.VertexChanged[vertex] = 1;
                    }
                }
            }

            // The corners of p0 join p1.
            for (int corner = _firstCorner[p0]; corner >= 0;)
            {
                int next = _nextCorner[corner];
                UnlinkCorner(corner, p0);
                LinkCorner(corner, p1);
                corner = next;
            }

            MovePairs(p0, p1);

            for (int index = 0; index < _adjacent.Length; index++)
            {
                int triangle = _adjacent[index];
                FixUpTriangle(triangle);
                if (_triangleRemoved[triangle] == 0) AddAreaDelta(triangle, AreaOf(triangle));
            }

            // Evaluate again every pair at a position of an adjacent triangle.
            for (int index = 0; index < _adjacent.Length; index++)
            {
                int triangle = _adjacent[index];
                for (int corner = 0; corner < 3; corner++)
                {
                    int at = CornerPosition(triangle * 3 + corner);
                    for (int end = _firstEnd[at]; end >= 0; end = _nextEnd[end])
                    {
                        int other = end >> 1;
                        if (_heapSlot[other] < 0) continue;

                        HeapRemove(other);
                        _reevaluate.Add(other);
                    }
                }
            }
        }

        private void CorrectNormal(int vertex)
        {
            int normal = _settings.Layout.Normal;
            if (normal < 0 || normal + 2 >= _stride) return;

            int start = vertex * _mesh.Stride + normal;
            float3 value = new float3(_mesh.Attributes[start], _mesh.Attributes[start + 1], _mesh.Attributes[start + 2]);
            value = math.normalizesafe(value);
            _mesh.Attributes[start] = value.x;
            _mesh.Attributes[start + 1] = value.y;
            _mesh.Attributes[start + 2] = value.z;
        }

        // Pairs of p0 move to p1. The pair p0-p1 and pairs that p1 already has are removed.
        private void MovePairs(int p0, int p1)
        {
            for (int end = _firstEnd[p0]; end >= 0;)
            {
                int next = _nextEnd[end];
                int pair = end >> 1;
                int2 ends = _pairs[pair];
                int other = ends.x == p0 ? ends.y : ends.x;
                if (other == p1 || FindPair(p1, other) >= 0)
                {
                    RemovePair(pair);
                }
                else
                {
                    UnlinkEnd(end, p0);
                    if ((end & 1) == 0) ends.x = p1;
                    else ends.y = p1;
                    _pairs[pair] = ends;
                    LinkEnd(end, p1);
                }
                end = next;
            }
        }

        // FMeshSimplifier::FixUpTri: removes a degenerate triangle, merges vertices that became equal, removes a
        // duplicate triangle.
        private void FixUpTriangle(int triangle)
        {
            if (_triangleRemoved[triangle] != 0) return;

            int a = CornerPosition(triangle * 3);
            int b = CornerPosition(triangle * 3 + 1);
            int c = CornerPosition(triangle * 3 + 2);
            if (a == b || b == c || c == a)
            {
                RemoveTriangle(triangle);
                return;
            }
            for (int corner = 0; corner < 3; corner++)
            {
                RemoveDuplicateVertex(triangle * 3 + corner);
            }
            if (IsDuplicateTriangle(triangle)) RemoveTriangle(triangle);
        }

        // A corner takes the lowest vertex at its position with the same attributes.
        private void RemoveDuplicateVertex(int corner)
        {
            int vertex = _mesh.Indices[corner];
            int position = _mesh.VertexPosition[vertex];
            int best = vertex;
            for (int other = _firstCorner[position]; other >= 0; other = _nextCorner[other])
            {
                int candidate = _mesh.Indices[other];
                if (candidate >= best || !SameAttributes(candidate, vertex)) continue;

                best = candidate;
            }
            _mesh.Indices[corner] = best;
        }

        private bool SameAttributes(int a, int b)
        {
            for (int attribute = 0; attribute < _mesh.Stride; attribute++)
            {
                if (_mesh.Attributes[a * _mesh.Stride + attribute] != _mesh.Attributes[b * _mesh.Stride + attribute])
                {
                    return false;
                }
            }
            return true;
        }

        private bool IsDuplicateTriangle(int triangle)
        {
            int i0 = _mesh.Indices[triangle * 3];
            int i1 = _mesh.Indices[triangle * 3 + 1];
            int i2 = _mesh.Indices[triangle * 3 + 2];
            for (int corner = _firstCorner[_mesh.VertexPosition[i0]]; corner >= 0; corner = _nextCorner[corner])
            {
                if (corner / 3 == triangle) continue;

                if (_mesh.Indices[corner] == i0 && _mesh.Indices[NextCorner(corner)] == i1 &&
                    _mesh.Indices[NextCorner(NextCorner(corner))] == i2)
                {
                    return true;
                }
            }
            return false;
        }

        private void RemoveTriangle(int triangle)
        {
            _triangleRemoved[triangle] = 1;
            _remainingTriangles--;
            for (int corner = triangle * 3; corner < triangle * 3 + 3; corner++)
            {
                UnlinkCorner(corner, CornerPosition(corner));
            }
        }
        #endregion

        #region Preserve Area
        // FMeshSimplifier::PreserveSurfaceArea: the material that lost the most area moves its open border out by
        // lost area / perimeter (each position with a random scale of 0.75 to 1.25), unless the loss is more than four
        // times the area that is left.
        private void PreserveSurfaceArea()
        {
            // The material with the largest loss; the lower material on a tie, so the result does not depend on the map order.
            int material = 0;
            float lost = 0f;
            foreach (KVPair<int, float> pair in _areaDelta)
            {
                if (pair.Value < lost || (pair.Value == lost && lost < 0f && pair.Key < material))
                {
                    material = pair.Key;
                    lost = pair.Value;
                }
            }
            if (!(lost < 0f)) return;

            var normals = new UnsafeList<float4>(_positions.Length + 1, Allocator.Persistent);
            normals.Resize(_positions.Length, NativeArrayOptions.ClearMemory);
            float perimeter = 0f, materialArea = 0f;
            uint edges = 0;
            for (int triangle = 0; triangle < _triangleRemoved.Length; triangle++)
            {
                if (_triangleRemoved[triangle] != 0 || _mesh.Materials[triangle] != material) continue;

                materialArea += AreaOf(triangle);
                for (int side = 0; side < 3; side++)
                {
                    int corner = triangle * 3 + side;
                    int a = CornerPosition(corner);
                    int b = CornerPosition(NextCorner(corner));
                    if (HasOppositeEdge(a, b)) continue;

                    edges++;
                    float3 p0 = _positions[CornerPosition(triangle * 3)];
                    float3 p1 = _positions[CornerPosition(triangle * 3 + 1)];
                    float3 p2 = _positions[CornerPosition(triangle * 3 + 2)];
                    float3 edge = _positions[b] - _positions[a];
                    float3 faceNormal = math.cross(p2 - p0, p1 - p0);
                    float3 edgeNormal = math.normalizesafe(math.cross(faceNormal, edge));
                    float edgeLength = math.length(edge);
                    perimeter += edgeLength;
                    var weighted = new float4(edgeNormal * edgeLength, edgeLength);
                    if (_mesh.Locked[a] == 0) normals[a] += weighted;
                    if (_mesh.Locked[b] == 0) normals[b] += weighted;
                }
            }

            if (-lost <= 4f * materialArea && perimeter > 0f)
            {
                float distance = -lost / perimeter;
                var random = new Unity.Mathematics.Random(math.max(1u, edges));
                for (int position = 0; position < _positions.Length; position++)
                {
                    float weight = normals[position].w;
                    if (!(weight > 1e-6f) || _positionAlive[position] == 0) continue;

                    float scale = random.NextFloat() * 0.5f + 0.75f;
                    float3 edgeNormal = normals[position].xyz / weight;
                    float lengthSquared = math.lengthsq(edgeNormal);
                    if (!(lengthSquared > 0.1f)) continue;

                    _positions[position] += edgeNormal * (scale * distance / lengthSquared);
                    _positionMoved[position] = 1;
                    for (int corner = _firstCorner[position]; corner >= 0; corner = _nextCorner[corner])
                    {
                        _mesh.VertexChanged[_mesh.Indices[corner]] = 1;
                    }
                }
            }
            normals.Dispose();
        }

        // True when a triangle has the edge from b to a (positions).
        private bool HasOppositeEdge(int a, int b)
        {
            for (int corner = _firstCorner[b]; corner >= 0; corner = _nextCorner[corner])
            {
                if (CornerPosition(NextCorner(corner)) == a) return true;
            }
            return false;
        }

        private void AddAreaDelta(int triangle, float area)
        {
            int material = _mesh.Materials[triangle];
            _areaDelta.TryGetValue(material, out float delta);
            _areaDelta[material] = delta + area;
        }

        private float AreaOf(int triangle)
        {
            return (float)TriangleArea(_positions[CornerPosition(triangle * 3)], _positions[CornerPosition(triangle * 3 + 1)],
                _positions[CornerPosition(triangle * 3 + 2)]);
        }
        #endregion

        #region Lists
        private int CornerPosition(int corner)
        {
            return _mesh.VertexPosition[_mesh.Indices[corner]];
        }

        private static int NextCorner(int corner)
        {
            return corner % 3 == 2 ? corner - 2 : corner + 1;
        }

        private static double TriangleArea(float3 a, float3 b, float3 c)
        {
            return 0.5 * math.length(math.cross((double3)(b - a), (double3)(c - a)));
        }

        private void LinkCorner(int corner, int position)
        {
            int first = _firstCorner[position];
            _nextCorner[corner] = first;
            _previousCorner[corner] = -1;
            if (first >= 0) _previousCorner[first] = corner;
            _firstCorner[position] = corner;
            _cornerCount[position]++;
        }

        private void UnlinkCorner(int corner, int position)
        {
            int previous = _previousCorner[corner];
            int next = _nextCorner[corner];
            if (previous >= 0) _nextCorner[previous] = next;
            else _firstCorner[position] = next;
            if (next >= 0) _previousCorner[next] = previous;
            _nextCorner[corner] = -1;
            _previousCorner[corner] = -1;
            _cornerCount[position]--;
        }

        private void AddPair(int a, int b)
        {
            int pair = _pairs.Length;
            _pairs.Add(new int2(a, b));
            _nextEnd.Add(-1);
            _nextEnd.Add(-1);
            _previousEnd.Add(-1);
            _previousEnd.Add(-1);
            LinkEnd(pair * 2, a);
            LinkEnd(pair * 2 + 1, b);
        }

        private int FindPair(int a, int b)
        {
            for (int end = _firstEnd[a]; end >= 0; end = _nextEnd[end])
            {
                int2 ends = _pairs[end >> 1];
                if ((ends.x == a && ends.y == b) || (ends.x == b && ends.y == a)) return end >> 1;
            }
            return -1;
        }

        private void RemovePair(int pair)
        {
            int2 ends = _pairs[pair];
            if (_heapSlot[pair] >= 0) HeapRemove(pair);
            UnlinkEnd(pair * 2, ends.x);
            UnlinkEnd(pair * 2 + 1, ends.y);
            _pairs[pair] = new int2(-1, -1);
            int slot = _reevaluate.IndexOf(pair);
            if (slot >= 0) _reevaluate.RemoveAtSwapBack(slot);
        }

        private void LinkEnd(int end, int position)
        {
            int first = _firstEnd[position];
            _nextEnd[end] = first;
            _previousEnd[end] = -1;
            if (first >= 0) _previousEnd[first] = end;
            _firstEnd[position] = end;
        }

        private void UnlinkEnd(int end, int position)
        {
            int previous = _previousEnd[end];
            int next = _nextEnd[end];
            if (previous >= 0) _nextEnd[previous] = next;
            else _firstEnd[position] = next;
            if (next >= 0) _previousEnd[next] = previous;
            _nextEnd[end] = -1;
            _previousEnd[end] = -1;
        }
        #endregion

        #region Heap
        // A tie keeps the lower pair first, so the order does not depend on the heap layout.
        private bool Before(int a, int b)
        {
            float keyA = _heapKey[a];
            float keyB = _heapKey[b];
            return keyA < keyB || (keyA == keyB && a < b);
        }

        private void HeapAdd(int pair, float key)
        {
            _heapKey[pair] = key;
            _heapSlot[pair] = _heap.Length;
            _heap.Add(pair);
            SiftUp(_heap.Length - 1);
        }

        private void HeapRemove(int pair)
        {
            int slot = _heapSlot[pair];
            if (slot < 0) return;

            int last = _heap[_heap.Length - 1];
            _heap.RemoveAt(_heap.Length - 1);
            _heapSlot[pair] = -1;
            if (slot == _heap.Length) return;

            _heap[slot] = last;
            _heapSlot[last] = slot;
            SiftUp(slot);
            SiftDown(_heapSlot[last]);
        }

        private void SiftUp(int slot)
        {
            while (slot > 0)
            {
                int parent = (slot - 1) >> 1;
                if (!Before(_heap[slot], _heap[parent])) break;

                Swap(slot, parent);
                slot = parent;
            }
        }

        private void SiftDown(int slot)
        {
            while (true)
            {
                int left = slot * 2 + 1;
                if (left >= _heap.Length) break;

                int child = left + 1 < _heap.Length && Before(_heap[left + 1], _heap[left]) ? left + 1 : left;
                if (!Before(_heap[child], _heap[slot])) break;

                Swap(slot, child);
                slot = child;
            }
        }

        private void Swap(int a, int b)
        {
            int pairA = _heap[a];
            int pairB = _heap[b];
            _heap[a] = pairB;
            _heap[b] = pairA;
            _heapSlot[pairB] = a;
            _heapSlot[pairA] = b;
        }
        #endregion

        public void Dispose()
        {
            _positions.Dispose();
            _positionAlive.Dispose();
            _positionMoved.Dispose();
            _triangleMirror.Dispose();
            _triangleRemoved.Dispose();
            _firstCorner.Dispose();
            _nextCorner.Dispose();
            _previousCorner.Dispose();
            _pairs.Dispose();
            _firstEnd.Dispose();
            _nextEnd.Dispose();
            _previousEnd.Dispose();
            _heap.Dispose();
            _heapKey.Dispose();
            _heapSlot.Dispose();
            _areaDelta.Dispose();
            _adjacent.Dispose();
            _adjacentFlags.Dispose();
            _wedgeOf.Dispose();
            _wedgeParent.Dispose();
            _wedgeArea.Dispose();
            _wedgeAttributes.Dispose();
            _wedgeStart.Dispose();
            _wedgeMembers.Dispose();
            _adjacentPlane.Dispose();
            _adjacentGradient.Dispose();
            _triangleSlot.Dispose();
            _vertexSlot.Dispose();
            _neighborSides.Dispose();
            _cornerCount.Dispose();
            _neighbors0.Dispose();
            _neighbors1.Dispose();
            _lockedEdges.Dispose();
            _reevaluate.Dispose();
        }
    }
}
