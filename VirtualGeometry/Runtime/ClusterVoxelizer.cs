using System;
using Unity.Collections;
using Unity.Mathematics;

namespace LoogaSoft.VirtualGeometry
{
    /// <summary>One occupied voxel of a brick that <see cref="ClusterVoxelizer"/> made.</summary>
    [Serializable]
    public struct BrickVoxel
    {
        /// <summary>The voxel index x + 4 y + 16 z (<see cref="VgMeshData.BrickSize"/> 4).</summary>
        public int Index;

        /// <summary>The surface area inside the voxel, in object-space units squared.</summary>
        public float Area;

        /// <summary>
        /// The area density: the surface area inside the voxel divided by the voxel edge squared (not capped). The
        /// renderer turns it into the covered share of the voxel cross section for each view direction. The material
        /// alpha is not in it.
        /// </summary>
        public float Density;

        /// <summary>The material slot with the most area in the voxel.</summary>
        public int Material;
    }

    /// <summary>
    /// Bakes surface area into one voxel brick (<see cref="VgMeshData.BrickSize"/> cubed voxels) for the voxel parents of
    /// <see cref="ClusterDagBuilder"/>. Each voxel sums the surface area inside it, the area of each material, and the
    /// area-weighted vertex values (for example the normal, colour and UVs). Only geometry goes in: the renderer runs the
    /// material at the mean values, as Unreal Nanite voxels.
    /// </summary>
    /// <remarks>
    /// Each triangle is clipped to the voxels that it crosses, so each voxel gets the exact area of its part. The
    /// vertex values are linear on a triangle, so the mean value of a part is the value at its area centre. Burst jobs
    /// use one voxelizer for each worker and call <see cref="Begin"/> for each brick. The same input gives the same
    /// output.
    /// </remarks>
    internal struct ClusterVoxelizer : IDisposable
    {
        private const int Size = VgMeshData.BrickSize;
        private const int Voxels = VgMeshData.BrickVoxels;

        // The largest voxel edge, in object-space units. Placement stops there.
        private const float LargestEdge = 1 << 30;

        private NativeArray<float> _area;
        private NativeArray<float> _materialArea;
        private NativeArray<float4> _values;
        private readonly int _channels;
        private readonly int _materials;

        /// <summary>
        /// Scratch of the task that owns the voxelizer, reused for each voxel: the triangles of one coverage ray query
        /// (<see cref="ClusterCoverageRays"/>). A Temp allocation in a job stays until the job ends (overflow until the
        /// editor frame ends), so a list for each voxel query grew a build by gigabytes (12-05).
        /// </summary>
        public NativeList<int> RayItems;

        /// <summary>True when a query of this task was not in the ray cache (<see cref="RayCache"/>): the task runs again.
        /// </summary>
        public bool CacheMissed;

        /// <summary>Scratch: the voxels and their values of one written brick.</summary>
        public NativeList<BrickVoxel> WrittenVoxels;
        public NativeList<float4> WrittenValues;

        /// <summary>Scratch: the values of one point (one float4 for each channel).</summary>
        public NativeArray<float4> PointValues;

        /// <summary>The corner of voxel (0, 0, 0) in object space. A multiple of <see cref="Edge"/>.</summary>
        public float3 Origin { get; private set; }

        /// <summary>The voxel edge in object-space units (whole grid steps).</summary>
        public float Edge { get; private set; }

        /// <summary>Makes a voxelizer for vertex values with a number of float4 channels and material slots.</summary>
        public ClusterVoxelizer(int channels, int materials, Allocator allocator)
        {
            _channels = math.max(0, channels);
            _materials = math.max(1, materials);
            _area = new NativeArray<float>(Voxels, allocator);
            _materialArea = new NativeArray<float>(Voxels * _materials, allocator);
            _values = new NativeArray<float4>(Voxels * math.max(1, _channels), allocator);
            RayItems = new NativeList<int>(256, allocator);
            CacheMissed = false;
            WrittenVoxels = new NativeList<BrickVoxel>(Voxels, allocator);
            WrittenValues = new NativeList<float4>(Voxels * math.max(1, _channels), allocator);
            PointValues = new NativeArray<float4>(math.max(1, _channels), allocator);
            Origin = float3.zero;
            Edge = 1f;
        }

        /// <summary>
        /// The brick for a box: the smallest voxel edge of <paramref name="minimumEdge"/> times a power of two whose grid,
        /// from a corner at a multiple of the edge, holds the box in <see cref="VgMeshData.BrickSize"/> voxels on each
        /// axis.
        /// </summary>
        public static void Place(float3 boxMin, float3 boxMax, float minimumEdge, out float3 origin, out float edge)
        {
            edge = minimumEdge;
            while (edge < LargestEdge)
            {
                float3 first = math.floor(boxMin / edge);
                float3 last = math.floor(boxMax / edge);
                if (math.all(last - first < Size))
                {
                    origin = first * edge;
                    return;
                }
                edge *= 2f;
            }
            origin = math.floor(boxMin / edge) * edge;
        }

        /// <summary>Clears the voxels and places a new brick.</summary>
        public void Begin(float3 origin, float edge)
        {
            Origin = origin;
            Edge = edge;
            ClearArray(_area);
            ClearArray(_materialArea);
            for (int index = 0; index < _values.Length; index++)
            {
                _values[index] = float4.zero;
            }
        }

        /// <summary>
        /// Adds the area of a triangle. The vertex values of vertex v are at [v * channels] in
        /// <paramref name="vertexValues"/>; the voxel values interpolate them at each sample.
        /// </summary>
        public void AddTriangle(NativeArray<float3> positions, NativeArray<float4> vertexValues, int a, int b, int c,
            int material)
        {
            var vertices = new int3(a, b, c);
            AddTriangle(positions, vertexValues, vertices, vertices, material);
        }

        /// <summary>
        /// Adds the area of a triangle whose values belong to other vertices than its positions (the new vertices of a
        /// simplified level have the values of their source vertices).
        /// </summary>
        public void AddTriangle(NativeArray<float3> positions, NativeArray<float4> vertexValues, int3 vertices,
            int3 valueVertices, int material)
        {
            var triangle = new Polygon();
            triangle.Add(positions[vertices.x], new float2(0f, 0f));
            triangle.Add(positions[vertices.y], new float2(1f, 0f));
            triangle.Add(positions[vertices.z], new float2(0f, 1f));
            // Slabs along x, then y, then z: each part of the triangle in one voxel. Surface outside the brick is left
            // out (a neighbour brick of a tiled group holds it).
            int2 rangeX = CellRange(triangle, 0);
            for (int x = rangeX.x; x <= rangeX.y; x++)
            {
                Polygon partX = ClipToCell(triangle, 0, x);
                if (partX.Count < 3) continue;

                int2 rangeY = CellRange(partX, 1);
                for (int y = rangeY.x; y <= rangeY.y; y++)
                {
                    Polygon partY = ClipToCell(partX, 1, y);
                    if (partY.Count < 3) continue;

                    int2 rangeZ = CellRange(partY, 2);
                    for (int z = rangeZ.x; z <= rangeZ.y; z++)
                    {
                        Polygon part = ClipToCell(partY, 2, z);
                        if (part.Count < 3) continue;

                        part.AreaCentre(out float area, out float2 barycentric);
                        if (!(area > 0f)) continue;

                        AddPart(x + Size * (y + Size * z), area, barycentric, vertexValues, valueVertices, material);
                    }
                }
            }
        }

        /// <summary>
        /// Adds area at a point with values (<paramref name="channels"/> float4 values from
        /// <paramref name="valueStart"/>), for example a voxel of a finer brick.
        /// </summary>
        public void AddPoint(float3 point, float area, int material, NativeArray<float4> values, int valueStart)
        {
            int voxel = VoxelAt(point);
            Accumulate(voxel, area, material);
            for (int channel = 0; channel < _channels; channel++)
            {
                _values[voxel * _channels + channel] += area * values[valueStart + channel];
            }
        }

        /// <summary>
        /// Appends the occupied voxels in index order to <paramref name="voxels"/> and their mean values
        /// (<see cref="AddTriangle"/> channels for each voxel) to <paramref name="values"/>. Returns the voxel count.
        /// </summary>
        public int Write(NativeList<BrickVoxel> voxels, NativeList<float4> values)
        {
            int count = 0;
            float faceArea = Edge * Edge;
            for (int voxel = 0; voxel < Voxels; voxel++)
            {
                float area = _area[voxel];
                if (!(area > 0f)) continue;

                int material = 0;
                float largest = -1f;
                for (int slot = 0; slot < _materials; slot++)
                {
                    float materialArea = _materialArea[voxel * _materials + slot];
                    if (materialArea > largest)
                    {
                        largest = materialArea;
                        material = slot;
                    }
                }
                voxels.Add(new BrickVoxel
                {
                    Index = voxel,
                    Area = area,
                    Density = area / faceArea,
                    Material = material
                });
                float inverseArea = 1f / area;
                for (int channel = 0; channel < _channels; channel++)
                {
                    values.Add(_values[voxel * _channels + channel] * inverseArea);
                }
                count++;
            }
            return count;
        }

        /// <summary>The number of occupied voxels of the current brick.</summary>
        public int OccupiedCount()
        {
            int count = 0;
            for (int voxel = 0; voxel < Voxels; voxel++)
            {
                if (_area[voxel] > 0f) count++;
            }
            return count;
        }

        /// <summary>True when a voxel of the current brick holds surface.</summary>
        public bool Occupied(int voxel)
        {
            return _area[voxel] > 0f;
        }

        /// <summary>The object-space minimum corner of a voxel of the current brick.</summary>
        public float3 VoxelMin(int index)
        {
            var voxel = new int3(index % Size, index / Size % Size, index / (Size * Size));
            return Origin + (float3)voxel * Edge;
        }

        /// <summary>The object-space center of a voxel of the current brick.</summary>
        public float3 VoxelCenter(int index)
        {
            var voxel = new int3(index % Size, index / Size % Size, index / (Size * Size));
            return Origin + ((float3)voxel + 0.5f) * Edge;
        }

        public void Dispose()
        {
            if (_area.IsCreated) _area.Dispose();
            if (_materialArea.IsCreated) _materialArea.Dispose();
            if (_values.IsCreated) _values.Dispose();
            if (RayItems.IsCreated) RayItems.Dispose();
            if (WrittenVoxels.IsCreated) WrittenVoxels.Dispose();
            if (WrittenValues.IsCreated) WrittenValues.Dispose();
            if (PointValues.IsCreated) PointValues.Dispose();
        }

        private void AddPart(int voxel, float area, float2 barycentric, NativeArray<float4> vertexValues,
            int3 vertices, int material)
        {
            Accumulate(voxel, area, material);
            float wa = 1f - barycentric.x - barycentric.y;
            for (int channel = 0; channel < _channels; channel++)
            {
                float4 value = wa * vertexValues[vertices.x * _channels + channel] +
                    barycentric.x * vertexValues[vertices.y * _channels + channel] +
                    barycentric.y * vertexValues[vertices.z * _channels + channel];
                _values[voxel * _channels + channel] += area * value;
            }
        }

        // The cells of an axis that a polygon touches, limited to the brick (empty when x > y).
        private int2 CellRange(in Polygon polygon, int axis)
        {
            float low = float.MaxValue;
            float high = float.MinValue;
            for (int index = 0; index < polygon.Count; index++)
            {
                float value = polygon.Points[index][axis];
                low = math.min(low, value);
                high = math.max(high, value);
            }
            float origin = Origin[axis];
            return new int2(math.max(0, (int)math.floor((low - origin) / Edge)),
                math.min(Size - 1, (int)math.floor((high - origin) / Edge)));
        }

        // The part of a polygon in one cell of an axis. Cell borders are exact (the origin and edge are powers of two),
        // so neighbour cells and neighbour bricks share each border.
        private Polygon ClipToCell(in Polygon polygon, int axis, int cell)
        {
            Polygon part = polygon.Clip(axis, Origin[axis] + cell * Edge, true);
            if (part.Count >= 3) part = part.Clip(axis, Origin[axis] + (cell + 1) * Edge, false);
            return part;
        }

        private void Accumulate(int voxel, float area, int material)
        {
            _area[voxel] += area;
            _materialArea[voxel * _materials + math.clamp(material, 0, _materials - 1)] += area;
        }

        // A point on the brick border (or just outside it from float rounding) goes to the nearest voxel.
        /// <summary>The voxel of the current brick that holds a point (clamped into the brick).</summary>
        public int VoxelAt(float3 point)
        {
            int3 voxel = math.clamp((int3)math.floor((point - Origin) / Edge), 0, Size - 1);
            return voxel.x + Size * (voxel.y + Size * voxel.z);
        }

        // A convex polygon with the barycentric coordinates (of vertices b and c) of each corner. A triangle clipped by
        // six planes has at most nine corners.
        private struct Polygon
        {
            public FixedList128Bytes<float3> Points;
            public FixedList128Bytes<float2> Barycentrics;

            public int Count => Points.Length;

            public void Add(float3 point, float2 barycentric)
            {
                Points.Add(point);
                Barycentrics.Add(barycentric);
            }

            // The part on one side of the plane where the axis value is the bound: above it or below it.
            public Polygon Clip(int axis, float bound, bool keepAbove)
            {
                var result = new Polygon();
                int count = Points.Length;
                for (int index = 0; index < count; index++)
                {
                    int next = index + 1 < count ? index + 1 : 0;
                    float3 point = Points[index];
                    float3 nextPoint = Points[next];
                    float distance = keepAbove ? point[axis] - bound : bound - point[axis];
                    float nextDistance = keepAbove ? nextPoint[axis] - bound : bound - nextPoint[axis];
                    if (distance >= 0f) result.Add(point, Barycentrics[index]);
                    if (distance >= 0f != nextDistance >= 0f)
                    {
                        float t = distance / (distance - nextDistance);
                        result.Add(math.lerp(point, nextPoint, t), math.lerp(Barycentrics[index], Barycentrics[next], t));
                    }
                }
                return result;
            }

            // The area and the barycentric coordinates of the area centre, from a fan of triangles.
            public void AreaCentre(out float area, out float2 barycentric)
            {
                area = 0f;
                float2 weighted = float2.zero;
                for (int index = 1; index + 1 < Points.Length; index++)
                {
                    float part = 0.5f * math.length(math.cross(Points[index] - Points[0], Points[index + 1] - Points[0]));
                    area += part;
                    weighted += part * (Barycentrics[0] + Barycentrics[index] + Barycentrics[index + 1]) / 3f;
                }
                barycentric = area > 0f ? weighted / area : float2.zero;
            }
        }

        private static void ClearArray(NativeArray<float> array)
        {
            for (int index = 0; index < array.Length; index++)
            {
                array[index] = 0f;
            }
        }
    }
}
