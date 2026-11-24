using System.Collections.Generic;
using Unity.Burst;
using Unity.Collections;
using Unity.Jobs;
using Unity.Mathematics;
using UnityEngine;
using UnityEngine.Rendering;

namespace LoogaSoft.Instancing
{
    /// <summary>
    /// The boxes that hold the triangles of a draw part, in prototype space. The page marks of the shadow culls test them
    /// instead of the instance sphere, which for a large tree covers many pages without casters.
    /// </summary>
    internal static class InstanceCasterBoxes
    {
        // Mesh bounds extents below which one box is enough, and above which the mesh has the most cells.
        private const float SmallExtents = 2f;
        private const float LargeExtents = 8f;
        private const int SmallCells = 2;
        private const int LargeCells = 3;

        // The sections of the path on which a SpeedTree LOD transition moves a triangle to its place in the next LOD.
        private const int MorphSections = 8;

        private static readonly Dictionary<(Mesh Mesh, int Submesh, int Cells, int Morph), Bounds[]> Cache = new();

        /// <summary>Adds the boxes of the part, with its deformation padding and its LOD transition.</summary>
        internal static void Add(InstancePrototype prototype, in InstancePrototype.Part part, List<Bounds> boxes)
        {
            int morph = -1;
            if (part.Lod < prototype.PercentageLods)
            {
                morph = prototype.Profile ? prototype.Profile.LodMorphChannel(part.Material) : -1;
                if (morph < 0 || !part.Mesh.isReadable ||
                    part.Mesh.GetVertexAttributeDimension(VertexAttribute.TexCoord0 + morph) != 4)
                {
                    // The places of the triangles in the transition are not known: somewhere in the prototype.
                    boxes.Add(prototype.Bounds);
                    return;
                }
            }

            var padding = new Vector3(part.Deformation, part.Deformation, part.Deformation);
            foreach (Bounds box in GetMeshBoxes(part.Mesh, part.Submesh, morph))
            {
                Bounds padded = box;
                padded.extents += padding;
                boxes.Add(InstancePrototype.TransformBounds(padded, part.Local));
            }
        }

        internal static Bounds[] GetMeshBoxes(Mesh mesh, int submesh, int morph)
        {
            float extents = mesh.bounds.extents.magnitude;
            int cells = extents <= SmallExtents || !mesh.isReadable ? 1 : extents <= LargeExtents ? SmallCells : LargeCells;
            if (cells == 1 && morph < 0) return new[] { mesh.bounds };

            // A destroyed mesh leaves its entry behind: an equal key is the same object.
            if (!Cache.TryGetValue((mesh, submesh, cells, morph), out Bounds[] boxes))
            {
                boxes = Build(mesh, submesh, cells, morph);
                Cache.Add((mesh, submesh, cells, morph), boxes);
            }

            return boxes;
        }

        private static Bounds[] Build(Mesh mesh, int submesh, int cells, int morph)
        {
            using Mesh.MeshDataArray data = Mesh.AcquireReadOnlyMeshData(mesh);
            using var vertices = new NativeArray<Vector3>(data[0].vertexCount, Allocator.TempJob,
                NativeArrayOptions.UninitializedMemory);
            using var indices = new NativeArray<int>(data[0].GetSubMesh(submesh).indexCount, Allocator.TempJob,
                NativeArrayOptions.UninitializedMemory);
            using var targets = new NativeArray<Vector4>(morph < 0 ? 0 : data[0].vertexCount, Allocator.TempJob,
                NativeArrayOptions.UninitializedMemory);
            data[0].GetVertices(vertices);
            data[0].GetIndices(indices, submesh);
            if (morph >= 0) data[0].GetUVs(morph, targets);
            using var minimums = new NativeArray<float3>(cells * cells * cells, Allocator.TempJob);
            using var maximums = new NativeArray<float3>(cells * cells * cells, Allocator.TempJob);
            new CellBoundsJob
            {
                Vertices = vertices.Reinterpret<float3>(),
                Indices = indices,
                Targets = targets.Reinterpret<float4>(),
                Sections = morph < 0 ? 1 : MorphSections,
                First = mesh.bounds.min,
                CellsPerMetre = cells / math.max((float3)mesh.bounds.size, 1e-5f),
                Cells = cells,
                Minimums = minimums,
                Maximums = maximums
            }.Run();
            var boxes = new List<Bounds>();
            for (int cell = 0; cell < minimums.Length; cell++)
            {
                if (minimums[cell].x > maximums[cell].x) continue;
                var box = new Bounds();
                box.SetMinMax(minimums[cell], maximums[cell]);
                boxes.Add(box);
            }

            return boxes.Count > 0 ? boxes.ToArray() : new[] { mesh.bounds };
        }

        // The bounds of the triangles of each cell. A triangle, or each section of its path in an LOD transition, belongs
        // to the cell of its centre.
        [BurstCompile]
        private struct CellBoundsJob : IJob
        {
            [ReadOnly] public NativeArray<float3> Vertices;
            [ReadOnly] public NativeArray<int> Indices;
            [ReadOnly] public NativeArray<float4> Targets;
            public int Sections;
            public float3 First;
            public float3 CellsPerMetre;
            public int Cells;
            public NativeArray<float3> Minimums;
            public NativeArray<float3> Maximums;

            public void Execute()
            {
                for (int cell = 0; cell < Minimums.Length; cell++)
                {
                    Minimums[cell] = float.MaxValue;
                    Maximums[cell] = float.MinValue;
                }

                for (int index = 0; index + 2 < Indices.Length; index += 3)
                {
                    var corners = new int3(Indices[index], Indices[index + 1], Indices[index + 2]);
                    for (int section = 0; section < Sections; section++)
                    {
                        GetBounds(corners, section, out float3 minimum, out float3 maximum, out float3 centre);
                        if (Targets.Length > 0)
                        {
                            GetBounds(corners, section + 1, out float3 nextMinimum, out float3 nextMaximum,
                                out float3 nextCentre);
                            minimum = math.min(minimum, nextMinimum);
                            maximum = math.max(maximum, nextMaximum);
                            centre = 0.5f * (centre + nextCentre);
                        }

                        int3 position = math.clamp((int3)((centre - First) * CellsPerMetre), 0, Cells - 1);
                        int cell = position.x + Cells * (position.y + Cells * position.z);
                        Minimums[cell] = math.min(Minimums[cell], minimum);
                        Maximums[cell] = math.max(Maximums[cell], maximum);
                    }
                }
            }

            private void GetBounds(int3 corners, int section, out float3 minimum, out float3 maximum, out float3 centre)
            {
                float3 a = GetPosition(corners.x, section);
                float3 b = GetPosition(corners.y, section);
                float3 c = GetPosition(corners.z, section);
                minimum = math.min(a, math.min(b, c));
                maximum = math.max(a, math.max(b, c));
                centre = (a + b + c) / 3f;
            }

            private float3 GetPosition(int vertex, int section)
            {
                float3 position = Vertices[vertex];
                return Targets.Length > 0 ? math.lerp(position, Targets[vertex].xyz, (float)section / Sections) : position;
            }
        }

        // The orientation of an instance in the spare bits of its bounds state: 46 bits in two integers of 23 bits, which
        // a float holds exactly. Bits 0 to 13: the uniform scale (0: none), then the three smaller components of the
        // rotation (10 bits each) and the index of the largest one. The shader decodes it (LoogaInstanceCulling.compute).
        private const int ScaleCodes = 16383;
        private const float ScaleOctaves = 8f;
        private const float ScaleTolerance = 0.005f;
        private const int ComponentCodes = 1023;

        /// <summary>
        /// Packs the rotation and the uniform scale of a transform. Both values are 0 for a transform with another scale,
        /// shear or a mirror: the shadow culls then test the sphere of the instance.
        /// </summary>
        internal static void PackOrientation(Matrix4x4 transform, out int low, out int high)
        {
            low = 0;
            high = 0;
            Vector3 x = transform.GetColumn(0);
            Vector3 y = transform.GetColumn(1);
            Vector3 z = transform.GetColumn(2);
            float scale = x.magnitude;
            if (!(scale > 0f) || Mathf.Abs(y.magnitude - scale) > scale * ScaleTolerance ||
                Mathf.Abs(z.magnitude - scale) > scale * ScaleTolerance)
                return;

            x /= scale;
            y = y.normalized;
            z = z.normalized;
            if (Mathf.Abs(Vector3.Dot(x, y)) > ScaleTolerance || Mathf.Abs(Vector3.Dot(y, z)) > ScaleTolerance ||
                Mathf.Abs(Vector3.Dot(z, x)) > ScaleTolerance || Vector3.Dot(Vector3.Cross(x, y), z) < 0f)
                return;

            float octaves = Mathf.Log(scale, 2f);
            if (octaves < -ScaleOctaves || octaves > ScaleOctaves) return;

            // Rounded up: a larger box.
            int scaleCode = Mathf.Clamp(Mathf.CeilToInt((octaves + ScaleOctaves) / (2f * ScaleOctaves) * ScaleCodes), 1,
                ScaleCodes);
            Quaternion rotation = Quaternion.LookRotation(z, y);
            int largest = 0;
            for (int component = 1; component < 4; component++)
            {
                if (Mathf.Abs(rotation[component]) > Mathf.Abs(rotation[largest])) largest = component;
            }

            float sign = rotation[largest] < 0f ? -1f : 1f;
            long bits = scaleCode;
            int shift = 14;
            for (int component = 0; component < 4; component++)
            {
                if (component == largest) continue;

                // The smaller components are within +-1 / sqrt(2).
                float value = rotation[component] * sign * 0.70710678f + 0.5f;
                bits |= (long)Mathf.Clamp(Mathf.RoundToInt(value * ComponentCodes), 0, ComponentCodes) << shift;
                shift += 10;
            }

            bits |= (long)largest << shift;
            low = (int)(bits & 0x7FFFFF);
            high = (int)(bits >> 23);
        }
    }
}
