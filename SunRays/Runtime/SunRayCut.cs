using System;
using System.Collections.Generic;
using System.IO;
using AOT;
using LoogaSoft.VirtualGeometry;
using Unity.Burst;
using Unity.Collections;
using Unity.Collections.LowLevel.Unsafe;
using Unity.Mathematics;
using UnityEngine;

namespace LoogaSoft.SunRays
{
    /// <summary>What a cut of a virtual geometry mesh keeps.</summary>
    internal struct SunRayCutRequest
    {
        /// <summary>
        /// The largest distance between the surface and the triangles, in object units. With an eye, the smallest one.
        /// </summary>
        public float Error;
        /// <summary>Small triangles become fewer and larger ones of about this size (0 = all stay). Not with an eye.</summary>
        public float ThinError;
        /// <summary>1: each cluster takes its error from its distance to the eye. 0: one error for the whole mesh.</summary>
        public int HasEye;
        /// <summary>The camera in object space.</summary>
        public float3 Eye;
        /// <summary>The error for each unit of distance to the eye.</summary>
        public float ErrorPerDistance;
        /// <summary>Above this error, the triangles near the eye become fewer and larger too.</summary>
        public float ThinAbove;
    }

    /// <summary>The triangles of a cut. The owner disposes it.</summary>
    internal unsafe struct SunRayTriangles : IDisposable
    {
        public UnsafeList<float3> Positions;
        public UnsafeList<int> Corners;
        public float3 Minimum;
        public float3 Maximum;

        public int TriangleCount => Corners.IsCreated ? Corners.Length / 3 : 0;

        public static SunRayTriangles Create()
        {
            return new SunRayTriangles
            {
                Positions = new UnsafeList<float3>(4096, Allocator.Persistent),
                Corners = new UnsafeList<int>(8192, Allocator.Persistent)
            };
        }

        public void Dispose()
        {
            if (Positions.IsCreated) Positions.Dispose();
            if (Corners.IsCreated) Corners.Dispose();
        }
    }

    /// <summary>
    /// Takes the triangles of one level of detail out of a virtual geometry mesh, on any thread. The voxel clusters have no
    /// triangles, so a cut stops at the finest error of the voxels, and small triangles then become fewer and larger ones
    /// with the same area.
    /// </summary>
    [BurstCompile]
    internal static unsafe class SunRayCut
    {
        // The stand-ins of a leaf overlap. With this much more area, a thinned tree hides as much of the sun as the full one
        // (measured with the projected area of six trees at three errors).
        private const float ThinGrowth = 1.3f;
        private const float SmallestArea = 1e-12f;

        private struct Context
        {
            [NativeDisableUnsafePtrRestriction] public VgCluster* Clusters;
            public int ClusterCount;
            public float PositionStep;
            public SunRayCutRequest Request;
            // The area of the skipped triangles, as a part of the next stand-in.
            public float Skipped;
        }

        private delegate void SelectFunction(Context* context, UnsafeList<int>* selected);

        private delegate void DecodeFunction(Context* context, int* selected, int count, uint* positionWords, uint* triangleWords,
            int* positionOffsets, int* triangleOffsets, SunRayTriangles* result);

        private delegate void FinishFunction(SunRayTriangles* result);

        private static FunctionPointer<SelectFunction> s_Select;
        private static FunctionPointer<DecodeFunction> s_Decode;
        private static FunctionPointer<FinishFunction> s_Finish;

        /// <summary>Compiles the functions. The main thread calls it before the first cut.</summary>
        public static void Prepare()
        {
            if (s_Select.IsCreated) return;

            s_Select = BurstCompiler.CompileFunctionPointer<SelectFunction>(Select);
            s_Decode = BurstCompiler.CompileFunctionPointer<DecodeFunction>(Decode);
            s_Finish = BurstCompiler.CompileFunctionPointer<FinishFunction>(Finish);
        }

        /// <summary>
        /// Makes the triangles. No triangles: the level has only voxels. A paged mesh of a player reads the pages of the cut
        /// from its file; TryCheck of its payload must be true before.
        /// </summary>
        public static SunRayTriangles Run(VgMeshData data, SunRayCutRequest request)
        {
            SunRayTriangles result = SunRayTriangles.Create();
            var selected = new UnsafeList<int>(1024, Allocator.Persistent);
            try
            {
                fixed (VgCluster* clusters = data.Clusters)
                {
                    var context = new Context
                    {
                        Clusters = clusters,
                        ClusterCount = data.Clusters.Length,
                        PositionStep = data.PositionStep,
                        Request = request,
                        Skipped = 0.5f
                    };
                    s_Select.Invoke(&context, &selected);
                    if (data.Paged != null)
                    {
                        DecodePages(&context, data.Paged, selected, &result);
                    }
                    else
                    {
                        fixed (uint* positions = data.Positions)
                        fixed (uint* triangles = data.Triangles)
                        {
                            s_Decode.Invoke(&context, selected.Ptr, selected.Length, positions, triangles, null, null, &result);
                        }
                    }
                }
                // The native memory of the data must stay until here.
                GC.KeepAlive(data);
                s_Finish.Invoke(&result);
                return result;
            }
            catch
            {
                result.Dispose();
                throw;
            }
            finally
            {
                selected.Dispose();
            }
        }

        private static void DecodePages(Context* context, VgPagedPayload payload, UnsafeList<int> selected, SunRayTriangles* result)
        {
            VgPageLayout layout = payload.Layout;
            var clustersOfPage = new SortedDictionary<int, List<int>>();
            foreach (int cluster in selected)
            {
                int page = layout.ClusterPages[cluster];
                if (!clustersOfPage.TryGetValue(page, out List<int> clusters))
                {
                    clustersOfPage[page] = clusters = new List<int>();
                }
                clusters.Add(cluster);
            }
            long[] offsets = payload.PageFileOffsets(layout);
            var words = new uint[VgPageLayout.PageWords];
            FileStream file = null;
            try
            {
                fixed (int* positionOffsets = layout.PositionOffsets)
                fixed (int* triangleOffsets = layout.TriangleOffsets)
                {
                    foreach (KeyValuePair<int, List<int>> pair in clustersOfPage)
                    {
                        int count = layout.Pages[pair.Key].Words;
                        // The bit reader can read one word after the last one.
                        if (words.Length <= count) words = new uint[count + 1];
                        if (offsets[pair.Key] < 0)
                        {
                            payload.CopyResidentPage(layout, pair.Key, words);
                        }
                        else
                        {
                            file ??= new FileStream(payload.FilePath, FileMode.Open, FileAccess.Read, FileShare.Read);
                            VgPageFile.ReadPage(file, offsets[pair.Key], words, count);
                        }
                        int[] clusters = pair.Value.ToArray();
                        fixed (uint* page = words)
                        fixed (int* indices = clusters)
                        {
                            s_Decode.Invoke(context, indices, clusters.Length, page, page, positionOffsets, triangleOffsets, result);
                        }
                    }
                }
            }
            finally
            {
                file?.Dispose();
            }
        }

        #region Burst
        private static float ErrorAt(Context* context, float4 sphere)
        {
            float distance = math.max(0f, math.distance(context->Request.Eye, sphere.xyz) - sphere.w);
            return math.max(context->Request.Error, distance * context->Request.ErrorPerDistance);
        }

        // The clusters whose own error is small enough, and whose parent has a larger error than that.
        [BurstCompile(CompileSynchronously = true)]
        [MonoPInvokeCallback(typeof(SelectFunction))]
        private static void Select(Context* context, UnsafeList<int>* selected)
        {
            float voxels = float.MaxValue;
            for (int index = 0; index < context->ClusterCount; index++)
            {
                VgCluster* cluster = context->Clusters + index;
                if (cluster->TriangleCount == 0 && cluster->VertexCount > 0) voxels = math.min(voxels, cluster->LodError * 0.999f);
            }
            bool capped = context->Request.HasEye == 0 && voxels < context->Request.Error;
            for (int index = 0; index < context->ClusterCount; index++)
            {
                VgCluster* cluster = context->Clusters + index;
                if (cluster->TriangleCount == 0) continue;

                float own = context->Request.Error;
                float parent = own;
                if (context->Request.HasEye != 0)
                {
                    own = ErrorAt(context, cluster->LodSphere);
                    parent = ErrorAt(context, cluster->ParentSphere);
                }
                if (cluster->LodError <= math.min(own, voxels) && cluster->ParentError > math.min(parent, voxels)) selected->Add(index);
            }
            // The finest voxels stopped the cut: fewer triangles come from the thinning.
            if (capped && context->Request.ThinError <= 0f) context->Request.ThinError = context->Request.Error;
        }

        [BurstCompile(CompileSynchronously = true)]
        [MonoPInvokeCallback(typeof(DecodeFunction))]
        private static void Decode(Context* context, int* selected, int count, uint* positionWords, uint* triangleWords,
            int* positionOffsets, int* triangleOffsets, SunRayTriangles* result)
        {
            for (int item = 0; item < count; item++)
            {
                VgCluster* cluster = context->Clusters + selected[item];
                float thin = context->Request.ThinError;
                if (context->Request.HasEye != 0)
                {
                    float error = ErrorAt(context, cluster->Sphere);
                    thin = error > context->Request.ThinAbove ? error : 0f;
                }
                long positionBit = (positionOffsets != null ? positionOffsets[selected[item]] : cluster->PositionStart) * 32L;
                long triangleBit = (triangleOffsets != null ? triangleOffsets[selected[item]] : cluster->TriangleStart) * 32L;
                AddCluster(cluster, context->PositionStep, 4f * thin * thin, positionWords, positionBit, triangleWords, triangleBit,
                    ref context->Skipped, result);
            }
        }

        // wanted: the area of the small triangles that one stand-in replaces. The stand-ins are at equal steps of area, so they
        // leave fewer gaps than a random choice.
        private static void AddCluster(VgCluster* cluster, float step, float wanted, uint* positionWords, long positionBit,
            uint* triangleWords, long triangleBit, ref float skipped, SunRayTriangles* result)
        {
            int first = result->Positions.Length;
            uint packing = cluster->Packing;
            int3 bits = new((int)(packing & 31u), (int)(packing >> 5 & 31u), (int)(packing >> 10 & 31u));
            int indexBits = (int)(packing >> 15 & 15u);
            int materialBits = (int)(packing >> 19 & 7u);
            float3 corner = new(cluster->GridMin.x, cluster->GridMin.y, cluster->GridMin.z);
            for (int vertex = 0; vertex < (int)cluster->VertexCount; vertex++)
            {
                float3 place;
                place.x = ReadBits(positionWords, ref positionBit, bits.x);
                place.y = ReadBits(positionWords, ref positionBit, bits.y);
                place.z = ReadBits(positionWords, ref positionBit, bits.z);
                result->Positions.Add((corner + place) * step);
            }
            for (int triangle = 0; triangle < (int)cluster->TriangleCount; triangle++)
            {
                int a = first + (int)ReadBits(triangleWords, ref triangleBit, indexBits);
                int b = first + (int)ReadBits(triangleWords, ref triangleBit, indexBits);
                int c = first + (int)ReadBits(triangleWords, ref triangleBit, indexBits);
                triangleBit += materialBits;
                if (wanted > 0f)
                {
                    float3 cornerA = result->Positions[a];
                    float3 cornerB = result->Positions[b];
                    float3 cornerC = result->Positions[c];
                    float area = math.length(math.cross(cornerB - cornerA, cornerC - cornerA)) * 0.5f;
                    if (area < wanted)
                    {
                        skipped += area / wanted;
                        if (skipped < 1f || area < SmallestArea) continue;

                        skipped -= 1f;
                        // Three equal sides. The corners are on a circle, and 0.77 is its radius squared for an area of 1.
                        float3 center = (cornerA + cornerB + cornerC) / 3f;
                        float3 along = math.normalize(cornerB - cornerA);
                        float3 across = math.normalize(math.cross(math.cross(along, cornerC - cornerA), along));
                        float radius = math.sqrt(wanted * ThinGrowth * 0.7698004f);
                        a = result->Positions.Length;
                        b = a + 1;
                        c = a + 2;
                        result->Positions.Add(center + radius * across);
                        result->Positions.Add(center - radius * (0.8660254f * along + 0.5f * across));
                        result->Positions.Add(center + radius * (0.8660254f * along - 0.5f * across));
                    }
                }
                result->Corners.Add(a);
                result->Corners.Add(b);
                result->Corners.Add(c);
            }
        }

        // Removes the positions that no triangle uses, and finds the bounds.
        [BurstCompile(CompileSynchronously = true)]
        [MonoPInvokeCallback(typeof(FinishFunction))]
        private static void Finish(SunRayTriangles* result)
        {
            int count = result->Positions.Length;
            // A thread of the .NET pool has no temporary memory.
            var places = new UnsafeList<int>(math.max(count, 1), Allocator.Persistent);
            places.Resize(count, NativeArrayOptions.ClearMemory);
            for (int index = 0; index < result->Corners.Length; index++) places[result->Corners[index]] = 1;

            float3 minimum = float.MaxValue;
            float3 maximum = float.MinValue;
            int used = 0;
            for (int index = 0; index < count; index++)
            {
                if (places[index] == 0) continue;

                float3 position = result->Positions[index];
                minimum = math.min(minimum, position);
                maximum = math.max(maximum, position);
                result->Positions[used] = position;
                places[index] = used++;
            }
            for (int index = 0; index < result->Corners.Length; index++) result->Corners[index] = places[result->Corners[index]];

            result->Positions.Resize(used);
            result->Minimum = minimum;
            result->Maximum = maximum;
            places.Dispose();
        }

        private static uint ReadBits(uint* words, ref long bit, int count)
        {
            if (count == 0) return 0u;

            long word = bit >> 5;
            int shift = (int)(bit & 31);
            ulong value = words[word] >> shift;
            if (shift + count > 32) value |= (ulong)words[word + 1] << (32 - shift);

            bit += count;
            return (uint)(value & ((1UL << count) - 1UL));
        }
        #endregion
    }
}
