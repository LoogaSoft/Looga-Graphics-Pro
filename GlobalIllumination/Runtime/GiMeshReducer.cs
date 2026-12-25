using System;
using System.Collections.Generic;
using LoogaSoft.VirtualGeometry;
using Unity.Burst;
using Unity.Collections;
using Unity.Collections.LowLevel.Unsafe;
using Unity.Jobs;
using Unity.Mathematics;
using UnityEngine;
using UnityEngine.Rendering;

namespace LoogaSoft.GlobalIllumination
{
    /// <summary>
    /// Makes the simplified mesh of an object from its render meshes. Solid parts go through the mesh simplifier. Leaves
    /// become fewer and larger triangles with the same total area, so a crown keeps its density for the rays.
    /// </summary>
    internal static class GiMeshReducer
    {
        // A larger leaf triangle than this many times its source looks like a sail, so the crown loses area before that.
        private const float MaximumLeafScale = 8f;
        private const int MinimumSolidTriangles = 12;

        internal struct Part
        {
            public Mesh Mesh;
            public int Submesh;
            // The index range in the submesh. A negative count takes the whole submesh.
            public int IndexStart;
            public int IndexCount;
            public Matrix4x4 Local;
            public Material Material;
        }

        private struct Leaf
        {
            public float3 A;
            public float3 B;
            public float3 C;
            public float Area;
            public uint2 Color;
        }

        // A part as the job sees it.
        private struct Source
        {
            public int Mesh;
            public int Submesh;
            public int IndexStart;
            public int IndexCount;
            public float4x4 Local;
            public uint2 Color;
            public float Coverage;
            public bool Leaf;
        }

        /// <summary>
        /// Starts the build. Waiting while a material color is not read yet, or when the editor refuses a mesh read for a
        /// short time. A mesh that a player cannot read leaves the result without its triangles.
        /// </summary>
        public static GiRaySceneBuilder.BuildResult Start(List<Part> parts, GiMaterials materials, int solidBudget,
            int leafBudget, out GiProxyData data)
        {
            data = null;
            var sources = new List<Source>();
            var meshes = new List<Mesh>();
            bool waits = false;
            bool hasSolid = false;
            foreach (Part part in parts)
            {
                // The loop goes on after a missing color, so the reads of all materials start together.
                if (!materials.TryGet(part.Material, out GiMaterials.Info material))
                {
                    waits = true;
                    continue;
                }
                if (!material.Solid || !part.Mesh || part.Mesh.GetTopology(part.Submesh) != MeshTopology.Triangles) continue;
                if (!part.Mesh.isReadable && !Application.isEditor) continue;

                int mesh = meshes.IndexOf(part.Mesh);
                if (mesh < 0)
                {
                    mesh = meshes.Count;
                    meshes.Add(part.Mesh);
                }
                int total = (int)part.Mesh.GetIndexCount(part.Submesh);
                bool range = part.IndexCount >= 0 && part.IndexCount < total;
                sources.Add(new Source
                {
                    Mesh = mesh,
                    Submesh = part.Submesh,
                    IndexStart = range ? part.IndexStart : 0,
                    IndexCount = range ? part.IndexCount : total,
                    Local = part.Local,
                    Color = material.Pack(),
                    Coverage = material.Coverage,
                    Leaf = material.Leaf
                });
                hasSolid |= !material.Leaf;
            }
            if (waits) return GiRaySceneBuilder.BuildResult.Waiting;
            // A missing native simplifier must not reach the job.
            if (sources.Count == 0 || hasSolid && !ClusterSimplifier.IsSupported) return GiRaySceneBuilder.BuildResult.Failed;
            if (!TryRead(meshes, out Mesh.MeshDataArray array)) return GiRaySceneBuilder.BuildResult.Waiting;

            data = new GiProxyData();
            data.Finish(new ReduceJob
            {
                Meshes = array,
                Sources = new NativeArray<Source>(sources.ToArray(), Allocator.Persistent),
                SolidBudget = solidBudget,
                LeafBudget = leafBudget,
                Positions = data.Positions,
                Indices = data.Indices,
                Colors = data.Colors
            }.Schedule(), array);
            return GiRaySceneBuilder.BuildResult.Started;
        }

        private static bool TryRead(List<Mesh> meshes, out Mesh.MeshDataArray array)
        {
            try
            {
                array = Mesh.AcquireReadOnlyMeshData(meshes);
            }
            catch (InvalidOperationException) when (Application.isEditor)
            {
                array = default;
                return false;
            }
            for (int mesh = 0; mesh < meshes.Count; mesh++)
            {
                if (array[mesh].vertexCount == meshes[mesh].vertexCount) continue;

                array.Dispose();
                return false;
            }
            return true;
        }

        [BurstCompile]
        private unsafe struct ReduceJob : IJob
        {
            [ReadOnly] public Mesh.MeshDataArray Meshes;
            [ReadOnly, DeallocateOnJobCompletion] public NativeArray<Source> Sources;
            public int SolidBudget;
            public int LeafBudget;
            public NativeList<float3> Positions;
            public NativeList<int> Indices;
            public NativeList<uint2> Colors;

            public void Execute()
            {
                int solidTriangles = 0;
                foreach (Source source in Sources)
                {
                    solidTriangles += source.Leaf ? 0 : source.IndexCount / 3;
                }

                var leaves = new NativeList<Leaf>(Allocator.Temp);
                foreach (Source source in Sources)
                {
                    Mesh.MeshData mesh = Meshes[source.Mesh];
                    var vertices = new NativeArray<Vector3>(mesh.vertexCount, Allocator.Temp,
                        NativeArrayOptions.UninitializedMemory);
                    mesh.GetVertices(vertices);
                    NativeArray<float3> points = vertices.Reinterpret<float3>();
                    NativeArray<int> indices = ReadIndices(mesh, source);
                    if (source.Leaf)
                    {
                        AddLeaves(points, indices, source, ref leaves);
                    }
                    else
                    {
                        long budget = (long)SolidBudget * (indices.Length / 3) / math.max(1, solidTriangles);
                        AddSolid(points, indices, source, math.max(MinimumSolidTriangles, (int)budget));
                    }
                    indices.Dispose();
                    vertices.Dispose();
                }
                KeepLeaves(leaves);
                leaves.Dispose();
            }

            // The triangles of the part, as indices of the mesh vertices.
            private static NativeArray<int> ReadIndices(Mesh.MeshData mesh, in Source source)
            {
                SubMeshDescriptor submesh = mesh.GetSubMesh(source.Submesh);
                int start = submesh.indexStart + source.IndexStart;
                var indices = new NativeArray<int>(source.IndexCount, Allocator.Temp, NativeArrayOptions.UninitializedMemory);
                if (mesh.indexFormat == IndexFormat.UInt16)
                {
                    NativeArray<ushort> values = mesh.GetIndexData<ushort>();
                    for (int index = 0; index < indices.Length; index++)
                    {
                        indices[index] = values[start + index] + submesh.baseVertex;
                    }
                }
                else
                {
                    NativeArray<int> values = mesh.GetIndexData<int>();
                    for (int index = 0; index < indices.Length; index++)
                    {
                        indices[index] = values[start + index] + submesh.baseVertex;
                    }
                }
                return indices;
            }

            #region Solid
            private void AddSolid(NativeArray<float3> vertices, NativeArray<int> indices, in Source source, int target)
            {
                var points = new NativeList<float3>(Allocator.Temp);
                NativeArray<int> used = Compact(vertices, indices, source.Local, ref points);
                int count = used.Length;
                if (count / 3 > target)
                {
                    var result = new NativeArray<int>(count, Allocator.Temp, NativeArrayOptions.UninitializedMemory);
                    int length = Simplify(points, used, target, false, result);
                    // The free simplifier can stop early on a mesh of many small pieces.
                    if (length / 3 > target * 2)
                    {
                        length = Simplify(points, used, target, true, result);
                    }
                    used.Dispose();
                    used = result;
                    count = length;
                }

                var map = new NativeArray<int>(points.Length, Allocator.Temp);
                for (int index = 0; index < count; index++)
                {
                    int point = used[index];
                    // Zero = not in the result yet.
                    if (map[point] == 0)
                    {
                        Positions.Add(points[point]);
                        map[point] = Positions.Length;
                    }
                    Indices.Add(map[point] - 1);
                }
                for (int triangle = 0; triangle < count / 3; triangle++)
                {
                    Colors.Add(source.Color);
                }
                map.Dispose();
                used.Dispose();
                points.Dispose();
            }

            private static int Simplify(NativeList<float3> points, NativeArray<int> indices, int target, bool sloppy,
                NativeArray<int> result)
            {
                return ClusterSimplifier.SimplifyFree((float3*)points.GetUnsafeReadOnlyPtr(), points.Length,
                    (int*)indices.GetUnsafeReadOnlyPtr(), indices.Length, target, sloppy, (int*)result.GetUnsafePtr());
            }

            // Joins equal positions, so the simplifier sees a connected surface. A mirrored part keeps its outer side.
            private static NativeArray<int> Compact(NativeArray<float3> vertices, NativeArray<int> indices, float4x4 local,
                ref NativeList<float3> points)
            {
                var map = new NativeHashMap<float3, int>(math.min(vertices.Length, indices.Length), Allocator.Temp);
                var used = new NativeArray<int>(indices.Length, Allocator.Temp, NativeArrayOptions.UninitializedMemory);
                bool mirrored = math.determinant(local) < 0f;
                for (int index = 0; index < indices.Length; index++)
                {
                    float3 vertex = vertices[indices[index]];
                    if (!map.TryGetValue(vertex, out int point))
                    {
                        point = points.Length;
                        map.Add(vertex, point);
                        points.Add(math.transform(local, vertex));
                    }
                    int corner = index % 3;
                    used[mirrored && corner > 0 ? index - corner + 3 - corner : index] = point;
                }
                map.Dispose();
                return used;
            }
            #endregion

            #region Leaves
            private static void AddLeaves(NativeArray<float3> vertices, NativeArray<int> indices, in Source source,
                ref NativeList<Leaf> leaves)
            {
                for (int index = 0; index + 2 < indices.Length; index += 3)
                {
                    float3 a = math.transform(source.Local, vertices[indices[index]]);
                    float3 b = math.transform(source.Local, vertices[indices[index + 1]]);
                    float3 c = math.transform(source.Local, vertices[indices[index + 2]]);
                    float area = 0.5f * math.length(math.cross(b - a, c - a)) * source.Coverage;
                    if (area > 0f)
                    {
                        leaves.Add(new Leaf { A = a, B = b, C = c, Area = area, Color = source.Color });
                    }
                }
            }

            // Takes triangles at equal steps of the total area and gives each the area of one step.
            private void KeepLeaves(NativeList<Leaf> leaves)
            {
                if (leaves.Length == 0) return;

                double total = 0.0;
                foreach (Leaf leaf in leaves)
                {
                    total += leaf.Area;
                }
                double step = total / math.min(LeafBudget, leaves.Length);
                double passed = 0.0;
                double next = step * 0.5;
                foreach (Leaf leaf in leaves)
                {
                    passed += leaf.Area;
                    if (passed < next) continue;

                    // A leaf larger than a step keeps the area of all the steps in it.
                    double area = 0.0;
                    while (next <= passed)
                    {
                        area += step;
                        next += step;
                    }
                    float real = 0.5f * math.length(math.cross(leaf.B - leaf.A, leaf.C - leaf.A));
                    float scale = math.min(math.sqrt((float)area / real), MaximumLeafScale);
                    float3 center = (leaf.A + leaf.B + leaf.C) / 3f;
                    int first = Positions.Length;
                    Positions.Add(center + (leaf.A - center) * scale);
                    Positions.Add(center + (leaf.B - center) * scale);
                    Positions.Add(center + (leaf.C - center) * scale);
                    Indices.Add(first);
                    Indices.Add(first + 1);
                    Indices.Add(first + 2);
                    Colors.Add(leaf.Color);
                }
            }
            #endregion
        }
    }
}
