using System;
using Unity.Burst;
using Unity.Collections;
using Unity.Jobs;
using Unity.Mathematics;

namespace LoogaSoft.VirtualGeometry
{
    /// <summary>
    /// The source triangles of a build as a bounding volume hierarchy for the voxel coverage rays (as the ray tracing
    /// scene of the leaf clusters in Unreal Nanite, UE 5.8 FClusterDAG). The triangles are in Morton order of their
    /// centres; each node splits its range into two halves, down to leaves of at most <see cref="LeafTriangles"/>.
    /// </summary>
    internal struct ClusterRayScene : IDisposable
    {
        public const int LeafTriangles = 4;
        private const int StackSize = 64;

        // Node i: xyz the box minimum, w the first ordered triangle of a leaf or the right child of an inner node (the
        // left child is i + 1).
        [ReadOnly] public NativeArray<float4> NodeMin;
        // xyz the box maximum, w the triangles of a leaf (0 for an inner node).
        [ReadOnly] public NativeArray<float4> NodeMax;
        // The three corners of each ordered triangle, and their normals (the source vertex normals, or the triangle normal
        // without them).
        [ReadOnly] public NativeArray<float3> Corners;
        [ReadOnly] public NativeArray<float3> CornerNormals;
        // The source triangle of each ordered triangle.
        [ReadOnly] public NativeArray<int> Triangles;

        public bool IsCreated => NodeMin.IsCreated;

        /// <summary>
        /// Builds the scene of the triangles (indices / 3) of the positions. Normals: one for each position, or not
        /// created (the triangle normals).
        /// </summary>
        public static ClusterRayScene Build(NativeArray<float3> positions, NativeArray<int> indices,
            NativeArray<float3> normals, Allocator allocator)
        {
            int triangleCount = indices.Length / 3;
            var scene = new ClusterRayScene
            {
                NodeMin = new NativeArray<float4>(math.max(1, 2 * triangleCount), allocator),
                NodeMax = new NativeArray<float4>(math.max(1, 2 * triangleCount), allocator),
                Corners = new NativeArray<float3>(math.max(3, indices.Length), allocator),
                CornerNormals = new NativeArray<float3>(math.max(3, indices.Length), allocator),
                Triangles = new NativeArray<int>(math.max(1, triangleCount), allocator)
            };
            var nodeCount = new NativeArray<int>(1, Allocator.Persistent);
            bool hasNormals = normals.IsCreated && normals.Length >= positions.Length;
            // A job needs a created array: one unused entry without normals.
            NativeArray<float3> jobNormals = hasNormals ? normals : new NativeArray<float3>(1, Allocator.Persistent);
            try
            {
                new BuildJob
                {
                    Positions = positions,
                    Indices = indices,
                    Normals = jobNormals,
                    HasNormals = hasNormals,
                    CornerNormals = scene.CornerNormals,
                    NodeMin = scene.NodeMin,
                    NodeMax = scene.NodeMax,
                    Corners = scene.Corners,
                    Triangles = scene.Triangles,
                    NodeCount = nodeCount
                }.Run();
            }
            finally
            {
                nodeCount.Dispose();
                if (!hasNormals) jobNormals.Dispose();
            }
            return scene;
        }

        public void Dispose()
        {
            if (NodeMin.IsCreated) NodeMin.Dispose();
            if (NodeMax.IsCreated) NodeMax.Dispose();
            if (Corners.IsCreated) Corners.Dispose();
            if (CornerNormals.IsCreated) CornerNormals.Dispose();
            if (Triangles.IsCreated) Triangles.Dispose();
        }

        /// <summary>True when the segment origin + t direction, t in [tMin, tMax], crosses a triangle (both sides).</summary>
        public bool AnyHit(float3 origin, float3 direction, float tMin, float tMax)
        {
            return Trace(origin, direction, tMin, tMax, true, out _, out _, out _);
        }

        /// <summary>
        /// The nearest triangle (source triangle index) that the segment crosses, with the ray parameter and the
        /// barycentric coordinates of its corners 1 and 2. False when none.
        /// </summary>
        public bool ClosestHit(float3 origin, float3 direction, float tMin, float tMax, out int triangle,
            out float t, out float2 barycentric)
        {
            return Trace(origin, direction, tMin, tMax, false, out triangle, out t, out barycentric);
        }

        private unsafe bool Trace(float3 origin, float3 direction, float tMin, float tMax, bool any, out int triangle,
            out float hitT, out float2 barycentric)
        {
            triangle = -1;
            hitT = tMax;
            barycentric = float2.zero;
            if (!NodeMin.IsCreated || Triangles.Length == 0) return false;

            float3 inverse = 1f / math.select(direction, 1e-20f, math.abs(direction) < 1e-20f);
            int* stack = stackalloc int[StackSize];
            int top = 0;
            stack[top++] = 0;
            while (top > 0)
            {
                int node = stack[--top];
                float4 low = NodeMin[node];
                float4 high = NodeMax[node];
                float3 a = (low.xyz - origin) * inverse;
                float3 b = (high.xyz - origin) * inverse;
                float enter = math.max(math.cmax(math.min(a, b)), tMin);
                float leave = math.min(math.cmin(math.max(a, b)), hitT);
                if (enter > leave) continue;

                int count = (int)high.w;
                if (count == 0)
                {
                    // Inner node: both children (the right one at low.w).
                    if (top + 2 > StackSize) continue;
                    stack[top++] = (int)low.w;
                    stack[top++] = node + 1;
                    continue;
                }
                int first = (int)low.w;
                for (int item = first; item < first + count; item++)
                {
                    if (!Intersect(origin, direction, Corners[item * 3], Corners[item * 3 + 1], Corners[item * 3 + 2],
                        tMin, hitT, out float t, out float2 weights)) continue;

                    if (any)
                    {
                        triangle = Triangles[item];
                        hitT = t;
                        return true;
                    }
                    triangle = Triangles[item];
                    hitT = t;
                    barycentric = weights;
                }
            }
            return triangle >= 0;
        }

        /// <summary>Appends the ordered triangles whose box overlaps a box (the candidates of the rays inside it).</summary>
        public unsafe void QueryBox(float3 low, float3 high, ref NativeList<int> items)
        {
            if (!NodeMin.IsCreated || Triangles.Length == 0) return;

            int* stack = stackalloc int[StackSize];
            int top = 0;
            stack[top++] = 0;
            while (top > 0)
            {
                int node = stack[--top];
                float4 nodeLow = NodeMin[node];
                float4 nodeHigh = NodeMax[node];
                if (math.any(nodeLow.xyz > high) || math.any(nodeHigh.xyz < low)) continue;

                int count = (int)nodeHigh.w;
                if (count == 0)
                {
                    if (top + 2 > StackSize) continue;
                    stack[top++] = (int)nodeLow.w;
                    stack[top++] = node + 1;
                    continue;
                }
                int first = (int)nodeLow.w;
                for (int item = first; item < first + count; item++)
                {
                    float3 a = Corners[item * 3];
                    float3 b = Corners[item * 3 + 1];
                    float3 c = Corners[item * 3 + 2];
                    if (math.any(math.min(a, math.min(b, c)) > high) || math.any(math.max(a, math.max(b, c)) < low)) continue;

                    items.Add(item);
                }
            }
        }

        /// <summary>True when the segment crosses one of the ordered triangles of a list (both sides).</summary>
        public bool AnyHit(in NativeList<int> items, float3 origin, float3 direction, float tMin, float tMax)
        {
            for (int index = 0; index < items.Length; index++)
            {
                int item = items[index];
                if (Intersect(origin, direction, Corners[item * 3], Corners[item * 3 + 1], Corners[item * 3 + 2], tMin,
                    tMax, out _, out _)) return true;
            }
            return false;
        }

        /// <summary>
        /// The nearest of the ordered triangles of a list that the segment crosses: the ordered triangle and the
        /// barycentric coordinates of its corners 1 and 2. False when none.
        /// </summary>
        public bool ClosestHit(in NativeList<int> items, float3 origin, float3 direction, float tMin, float tMax,
            out int hitItem, out float2 barycentric)
        {
            hitItem = -1;
            barycentric = float2.zero;
            float nearest = tMax;
            for (int index = 0; index < items.Length; index++)
            {
                int item = items[index];
                if (!Intersect(origin, direction, Corners[item * 3], Corners[item * 3 + 1], Corners[item * 3 + 2], tMin,
                    nearest, out float t, out float2 weights)) continue;

                hitItem = item;
                nearest = t;
                barycentric = weights;
            }
            return hitItem >= 0;
        }

        /// <summary>The unit normal of an ordered triangle at barycentric coordinates (its corners 1 and 2).</summary>
        public float3 HitNormal(int item, float2 barycentric)
        {
            float3 normal = (1f - barycentric.x - barycentric.y) * CornerNormals[item * 3] +
                barycentric.x * CornerNormals[item * 3 + 1] + barycentric.y * CornerNormals[item * 3 + 2];
            float length = math.length(normal);
            return length > 1e-20f ? normal / length : CornerNormals[item * 3];
        }

        // Moller-Trumbore, both sides.
        private static bool Intersect(float3 origin, float3 direction, float3 v0, float3 v1, float3 v2, float tMin,
            float tMax, out float t, out float2 barycentric)
        {
            t = 0f;
            barycentric = float2.zero;
            float3 edge1 = v1 - v0;
            float3 edge2 = v2 - v0;
            float3 p = math.cross(direction, edge2);
            float determinant = math.dot(edge1, p);
            if (math.abs(determinant) < 1e-20f) return false;

            float inverse = 1f / determinant;
            float3 s = origin - v0;
            float u = math.dot(s, p) * inverse;
            if (u < 0f || u > 1f) return false;

            float3 q = math.cross(s, edge1);
            float v = math.dot(direction, q) * inverse;
            if (v < 0f || u + v > 1f) return false;

            t = math.dot(edge2, q) * inverse;
            if (t < tMin || t > tMax) return false;

            barycentric = new float2(u, v);
            return true;
        }

        [BurstCompile(CompileSynchronously = true)]
        private struct BuildJob : IJob
        {
            [ReadOnly] public NativeArray<float3> Positions;
            [ReadOnly] public NativeArray<int> Indices;
            [ReadOnly] public NativeArray<float3> Normals;
            public bool HasNormals;
            public NativeArray<float3> CornerNormals;
            public NativeArray<float4> NodeMin;
            public NativeArray<float4> NodeMax;
            public NativeArray<float3> Corners;
            public NativeArray<int> Triangles;
            public NativeArray<int> NodeCount;

            public void Execute()
            {
                int triangleCount = Indices.Length / 3;
                if (triangleCount == 0)
                {
                    NodeMin[0] = new float4(0f, 0f, 0f, 0f);
                    NodeMax[0] = new float4(-1f, -1f, -1f, 0f);
                    return;
                }
                float3 low = float.MaxValue;
                float3 high = float.MinValue;
                for (int triangle = 0; triangle < triangleCount; triangle++)
                {
                    float3 centre = Centre(triangle);
                    low = math.min(low, centre);
                    high = math.max(high, centre);
                }
                float3 scale = 1023f / math.max(high - low, 1e-20f);
                var keys = new NativeArray<ulong>(triangleCount, Allocator.Temp);
                for (int triangle = 0; triangle < triangleCount; triangle++)
                {
                    var cell = (uint3)math.clamp((Centre(triangle) - low) * scale, 0f, 1023f);
                    ulong morton = Spread(cell.x) | Spread(cell.y) << 1 | Spread(cell.z) << 2;
                    keys[triangle] = morton << 32 | (uint)triangle;
                }
                keys.Sort();
                for (int item = 0; item < triangleCount; item++)
                {
                    int triangle = (int)(keys[item] & 0xFFFFFFFFul);
                    Triangles[item] = triangle;
                    Corners[item * 3] = Positions[Indices[triangle * 3]];
                    Corners[item * 3 + 1] = Positions[Indices[triangle * 3 + 1]];
                    Corners[item * 3 + 2] = Positions[Indices[triangle * 3 + 2]];
                    float3 face = math.cross(Corners[item * 3 + 1] - Corners[item * 3], Corners[item * 3 + 2] -
                        Corners[item * 3]);
                    float faceLength = math.length(face);
                    face = faceLength > 1e-30f ? face / faceLength : new float3(0f, 0f, 1f);
                    for (int corner = 0; corner < 3; corner++)
                    {
                        CornerNormals[item * 3 + corner] = HasNormals ? Normals[Indices[triangle * 3 + corner]] : face;
                    }
                }
                keys.Dispose();
                int nodes = 0;
                BuildNode(0, triangleCount, ref nodes);
                NodeCount[0] = nodes;
            }

            private int BuildNode(int start, int count, ref int nodes)
            {
                int node = nodes++;
                if (count <= LeafTriangles)
                {
                    float3 low = float.MaxValue;
                    float3 high = float.MinValue;
                    for (int item = start * 3; item < (start + count) * 3; item++)
                    {
                        low = math.min(low, Corners[item]);
                        high = math.max(high, Corners[item]);
                    }
                    NodeMin[node] = new float4(low, start);
                    NodeMax[node] = new float4(high, count);
                    return node;
                }
                int half = count / 2;
                BuildNode(start, half, ref nodes);
                int right = BuildNode(start + half, count - half, ref nodes);
                float4 leftLow = NodeMin[node + 1];
                float4 leftHigh = NodeMax[node + 1];
                float4 rightLow = NodeMin[right];
                float4 rightHigh = NodeMax[right];
                NodeMin[node] = new float4(math.min(leftLow.xyz, rightLow.xyz), right);
                NodeMax[node] = new float4(math.max(leftHigh.xyz, rightHigh.xyz), 0f);
                return node;
            }

            private float3 Centre(int triangle)
            {
                return (Positions[Indices[triangle * 3]] + Positions[Indices[triangle * 3 + 1]] +
                    Positions[Indices[triangle * 3 + 2]]) / 3f;
            }

            private static ulong Spread(uint value)
            {
                ulong bits = value & 1023u;
                bits = (bits | bits << 16) & 0x030000FFul;
                bits = (bits | bits << 8) & 0x0300F00Ful;
                bits = (bits | bits << 4) & 0x030C30C3ul;
                bits = (bits | bits << 2) & 0x09249249ul;
                return bits;
            }
        }
    }

    /// <summary>
    /// The SGGX microflake distribution of a voxel [Heitz et al. 2015] as Unreal Nanite (UE 5.8 TSGGX): the sum of
    /// n n^T over the hit normals, divided by the rays. Linear filtering is the same as filtering the covariance matrix.
    /// </summary>
    internal struct ClusterSggx
    {
        public float Xx, Yy, Zz, Xy, Xz, Yz;

        public void Add(float3 normal)
        {
            Xx += normal.x * normal.x;
            Yy += normal.y * normal.y;
            Zz += normal.z * normal.z;
            Xy += normal.x * normal.y;
            Xz += normal.x * normal.z;
            Yz += normal.y * normal.z;
        }

        public static ClusterSggx operator *(ClusterSggx value, float scale)
        {
            return new ClusterSggx
            {
                Xx = value.Xx * scale, Yy = value.Yy * scale, Zz = value.Zz * scale,
                Xy = value.Xy * scale, Xz = value.Xz * scale, Yz = value.Yz * scale
            };
        }

        public static ClusterSggx operator +(ClusterSggx a, ClusterSggx b)
        {
            return new ClusterSggx
            {
                Xx = a.Xx + b.Xx, Yy = a.Yy + b.Yy, Zz = a.Zz + b.Zz,
                Xy = a.Xy + b.Xy, Xz = a.Xz + b.Xz, Yz = a.Yz + b.Yz
            };
        }

        /// <summary>The projected area towards a unit direction w: sqrt(w^T S w).</summary>
        public float ProjectedArea(float3 w)
        {
            float x = math.dot(w, new float3(Xx, Xy, Xz));
            float y = math.dot(w, new float3(Xy, Yy, Yz));
            float z = math.dot(w, new float3(Xz, Yz, Zz));
            return math.sqrt(math.max(0f, math.dot(w, new float3(x, y, z))));
        }
    }

    /// <summary>
    /// The coverage of a voxel and the values of its rays (as Unreal Nanite, UE 5.8 FCluster::Voxelize): the share of
    /// the rays that hit, the SGGX of the hit normals and the last hit (ordered scene triangle, -1 for none, and its
    /// barycentric coordinates).
    /// </summary>
    /// <summary>
    /// A ray query of a voxel: the inputs of <see cref="ClusterCoverageRays.Coverage(in ClusterRayScene, float3, float,
    /// int3, ref NativeList{int})"/> (Kind 0), <see cref="ClusterCoverageRays.Sample(in ClusterRayScene, float3, float,
    /// int3, ref NativeList{int})"/> (Kind 1) and the crosshair ray along x, y or z through a voxel centre (Kind 2 to 4,
    /// Low = the centre), compared bit for bit.
    /// </summary>
    internal struct RayKey : IEquatable<RayKey>
    {
        public float3 Low;
        public float Edge;
        public int3 Cell;
        public int Kind;

        public bool Equals(RayKey other)
        {
            return math.all(math.asuint(Low) == math.asuint(other.Low)) && math.asuint(Edge) == math.asuint(other.Edge) &&
                math.all(Cell == other.Cell) && Kind == other.Kind;
        }

        // Every field mixed (math.hash): the hash of a long (high half XOR low half) put neighbouring keys into a few
        // buckets.
        public override int GetHashCode()
        {
            return (int)(math.hash(new uint4(math.asuint(Low), math.asuint(Edge))) ^
                math.hash(new int4(Cell, Kind)) * 0x9E3779B1u);
        }
    }

    /// <summary>
    /// The ray samples of one level of a brick build, traced in parallel ahead of the brick tasks (as Unreal Nanite traces
    /// the voxel rays in parallel): a task reads its samples here; a missing sample is queued, the task is marked
    /// (<see cref="ClusterVoxelizer.CacheMissed"/>) and runs again once the queued samples are traced. A sample has the
    /// value of the direct query, so the builds are the same. Disabled: the queries run directly.
    /// </summary>
    internal struct RayCache
    {
        public bool Enabled;
        [ReadOnly] public NativeParallelHashMap<RayKey, ClusterVoxelSample> Samples;
        public NativeQueue<RayKey>.ParallelWriter Misses;

        public float Coverage(in ClusterRayScene scene, in ClusterCoverageRays rays, float3 low, float edge, int3 cell,
            ref NativeList<int> items, ref bool missed)
        {
            if (!Enabled) return rays.Coverage(scene, low, edge, cell, ref items);

            var key = new RayKey { Low = low, Edge = edge, Cell = cell, Kind = 0 };
            if (Samples.TryGetValue(key, out ClusterVoxelSample sample)) return sample.Coverage;

            Misses.Enqueue(key);
            missed = true;
            return 0f;
        }

        public ClusterVoxelSample Sample(in ClusterRayScene scene, in ClusterCoverageRays rays, float3 low, float edge,
            int3 cell, ref NativeList<int> items, ref bool missed)
        {
            if (!Enabled) return rays.Sample(scene, low, edge, cell, ref items);

            var key = new RayKey { Low = low, Edge = edge, Cell = cell, Kind = 1 };
            if (Samples.TryGetValue(key, out ClusterVoxelSample sample)) return sample;

            Misses.Enqueue(key);
            missed = true;
            return new ClusterVoxelSample { HitItem = -1 };
        }

        /// <summary>
        /// The nearest source triangle (not ordered) on the crosshair ray along an axis through a voxel centre, across the
        /// voxel, and its barycentric coordinates (as Nanite TestCrosshair). A missing query queues the three axes.
        /// </summary>
        public bool Crosshair(in ClusterRayScene scene, float3 centre, float edge, int axis, out int triangle,
            out float2 barycentric, ref bool missed)
        {
            if (!Enabled) return CrosshairHit(scene, centre, edge, axis, out triangle, out barycentric);

            var key = new RayKey { Low = centre, Edge = edge, Kind = 2 + axis };
            if (Samples.TryGetValue(key, out ClusterVoxelSample sample))
            {
                triangle = sample.HitItem;
                barycentric = sample.Barycentric;
                return triangle >= 0;
            }
            for (int other = 0; other < 3; other++)
            {
                key.Kind = 2 + other;
                Misses.Enqueue(key);
            }
            missed = true;
            triangle = -1;
            barycentric = float2.zero;
            return false;
        }

        private static bool CrosshairHit(in ClusterRayScene scene, float3 centre, float edge, int axis, out int triangle,
            out float2 barycentric)
        {
            float3 direction = float3.zero;
            direction[axis] = 1f;
            return scene.ClosestHit(centre - direction * (0.5f * edge), direction, 0f, edge, out triangle, out _,
                out barycentric);
        }

        /// <summary>The value of a queued query (the direct query).</summary>
        public static ClusterVoxelSample Trace(in ClusterRayScene scene, in ClusterCoverageRays rays, in RayKey key,
            ref NativeList<int> items)
        {
            if (key.Kind >= 2)
            {
                bool hit = CrosshairHit(scene, key.Low, key.Edge, key.Kind - 2, out int triangle, out float2 barycentric);
                return new ClusterVoxelSample { HitItem = hit ? triangle : -1, Barycentric = barycentric };
            }
            return key.Kind == 0 ?
                new ClusterVoxelSample { HitItem = -1, Coverage = rays.Coverage(scene, key.Low, key.Edge, key.Cell, ref items) } :
                rays.Sample(scene, key.Low, key.Edge, key.Cell, ref items);
        }
    }

    internal struct ClusterVoxelSample
    {
        public float Coverage;
        public ClusterSggx Ndf;
        public int HitItem;
        public float2 Barycentric;
    }

    /// <summary>
    /// The coverage rays of a voxel (as Unreal Nanite, UE 5.8 FCluster::Voxelize with 64 rays): for each of
    /// <see cref="Variations"/> sample sets (a voxel takes one by its cell), <see cref="Rays"/> chords of the unit voxel:
    /// a uniform direction, an offset on the disk across the direction that reaches the voxel corners, kept when the line
    /// crosses the voxel. The coverage of a voxel is the share of its chords that cross a source triangle inside it.
    /// </summary>
    internal struct ClusterCoverageRays : IDisposable
    {
        public const int Rays = 64;
        public const int Variations = 64;

        // xyz the chord start from the voxel centre in voxel edges, w unused; and xyz the unit direction, w the chord
        // length in voxel edges.
        [ReadOnly] public NativeArray<float4> Starts;
        [ReadOnly] public NativeArray<float4> Directions;

        public static ClusterCoverageRays Create(Allocator allocator)
        {
            var rays = new ClusterCoverageRays
            {
                Starts = new NativeArray<float4>(Rays * Variations, allocator),
                Directions = new NativeArray<float4>(Rays * Variations, allocator)
            };
            var random = new Unity.Mathematics.Random(0x9E3779B9u);
            for (int variation = 0; variation < Variations; variation++)
            {
                for (int ray = 0; ray < Rays;)
                {
                    float z = 1f - 2f * random.NextFloat();
                    float phi = 2f * math.PI * random.NextFloat();
                    float radial = math.sqrt(math.max(0f, 1f - z * z));
                    var direction = new float3(radial * math.cos(phi), radial * math.sin(phi), z);
                    // [Duff et al. 2017] an orthonormal basis across the direction.
                    float sign = direction.z >= 0f ? 1f : -1f;
                    float a = -1f / (sign + direction.z);
                    float b = direction.x * direction.y * a;
                    var tangentX = new float3(1f + sign * a * direction.x * direction.x, sign * b, -sign * direction.x);
                    var tangentY = new float3(b, sign + a * direction.y * direction.y, -direction.y);
                    float diskRadius = math.sqrt(random.NextFloat()) * 0.5f * math.sqrt(3f);
                    float diskAngle = 2f * math.PI * random.NextFloat();
                    float3 origin = tangentX * (diskRadius * math.cos(diskAngle)) +
                        tangentY * (diskRadius * math.sin(diskAngle));
                    // The chord of the line through the unit voxel [-0.5, 0.5]^3.
                    float3 inverse = 1f / math.select(direction, 1e-20f, math.abs(direction) < 1e-20f);
                    float3 t0 = (-0.5f - origin) * inverse;
                    float3 t1 = (0.5f - origin) * inverse;
                    float enter = math.cmax(math.min(t0, t1));
                    float leave = math.cmin(math.max(t0, t1));
                    if (!(leave > enter)) continue;

                    int index = variation * Rays + ray;
                    rays.Starts[index] = new float4(origin + direction * enter, 0f);
                    rays.Directions[index] = new float4(direction, leave - enter);
                    ray++;
                }
            }
            return rays;
        }

        public void Dispose()
        {
            if (Starts.IsCreated) Starts.Dispose();
            if (Directions.IsCreated) Directions.Dispose();
        }

        /// <summary>
        /// The share (0 to 1) of the chords of a voxel (minimum corner, edge) that cross a scene triangle. The triangles
        /// of the voxel box come from one query; the chords test only them.
        /// </summary>
        public float Coverage(in ClusterRayScene scene, float3 voxelMin, float edge, int3 cell)
        {
            var items = new NativeList<int>(64, Allocator.Temp);
            float coverage = Coverage(scene, voxelMin, edge, cell, ref items);
            items.Dispose();
            return coverage;
        }

        /// <summary>
        /// <see cref="Coverage(in ClusterRayScene, float3, float, int3)"/> with a scratch list for the triangles of the
        /// query (cleared here), so a loop over voxels allocates nothing.
        /// </summary>
        public float Coverage(in ClusterRayScene scene, float3 voxelMin, float edge, int3 cell, ref NativeList<int> items)
        {
            items.Clear();
            scene.QueryBox(voxelMin, voxelMin + edge, ref items);
            float coverage = 0f;
            if (items.Length > 0)
            {
                int variation = (int)(math.hash(cell) & (Variations - 1));
                float3 centre = voxelMin + 0.5f * edge;
                int hits = 0;
                for (int ray = 0; ray < Rays; ray++)
                {
                    int index = variation * Rays + ray;
                    float4 start = Starts[index];
                    float4 direction = Directions[index];
                    if (scene.AnyHit(items, centre + start.xyz * edge, direction.xyz, 0f, direction.w * edge)) hits++;
                }
                coverage = hits / (float)Rays;
            }
            return coverage;
        }

        /// <summary>
        /// The coverage of a voxel with the SGGX of the normals at the nearest hit of each ray and the last hit (the
        /// attributes of a voxel without member voxels).
        /// </summary>
        public ClusterVoxelSample Sample(in ClusterRayScene scene, float3 voxelMin, float edge, int3 cell)
        {
            var items = new NativeList<int>(64, Allocator.Temp);
            ClusterVoxelSample sample = Sample(scene, voxelMin, edge, cell, ref items);
            items.Dispose();
            return sample;
        }

        /// <summary>
        /// <see cref="Sample(in ClusterRayScene, float3, float, int3)"/> with a scratch list for the triangles of the query
        /// (cleared here), so a loop over voxels allocates nothing.
        /// </summary>
        public ClusterVoxelSample Sample(in ClusterRayScene scene, float3 voxelMin, float edge, int3 cell,
            ref NativeList<int> items)
        {
            var sample = new ClusterVoxelSample { HitItem = -1 };
            items.Clear();
            scene.QueryBox(voxelMin, voxelMin + edge, ref items);
            if (items.Length > 0)
            {
                int variation = (int)(math.hash(cell) & (Variations - 1));
                float3 centre = voxelMin + 0.5f * edge;
                int hits = 0;
                for (int ray = 0; ray < Rays; ray++)
                {
                    int index = variation * Rays + ray;
                    float4 start = Starts[index];
                    float4 direction = Directions[index];
                    if (!scene.ClosestHit(items, centre + start.xyz * edge, direction.xyz, 0f, direction.w * edge,
                        out int item, out float2 barycentric)) continue;

                    hits++;
                    sample.Ndf.Add(scene.HitNormal(item, barycentric));
                    sample.HitItem = item;
                    sample.Barycentric = barycentric;
                }
                sample.Coverage = hits / (float)Rays;
                sample.Ndf = sample.Ndf * (1f / Rays);
            }
            return sample;
        }
    }
}
