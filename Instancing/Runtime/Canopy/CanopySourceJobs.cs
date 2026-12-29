using Unity.Burst;
using Unity.Collections;
using Unity.Jobs;
using Unity.Mathematics;
using UnityEngine;

namespace LoogaSoft.Instancing
{
    /// <summary>
    /// The jobs of <see cref="CanopySources"/>. A world has some 100,000 placements, and a load reads them many times.
    /// </summary>
    internal static class CanopySourceJobs
    {
        /// <summary>Side of a cell of the spatial index, in meters.</summary>
        private const float BucketSize = 32f;

        /// <summary>One canopy placement as the density kernel reads it.</summary>
        internal struct InstanceGpu
        {
            public const int Stride = 96;

            // The rows of the world to local matrix.
            public float4 Row0;
            public float4 Row1;
            public float4 Row2;
            public float4 BoundsMin;
            public float4 BoundsMax;
            // Profile index, 1 / scale, scale.
            public float4 Data;
        }

        /// <summary>The part of a placement that stays in memory after the upload.</summary>
        internal struct Footprint
        {
            public ulong Hash;
            // World xz.
            public float2 Min;
            public float2 Max;

            public Rect Area => new Rect(Min, Max - Min);
        }

        /// <summary>The placement storage of one prototype of a renderer.</summary>
        internal unsafe struct Source
        {
            public float4x4* Transforms;
            public bool* Active;
            public int Slots;
            public int Profile;
        }

        /// <summary>One active placement.</summary>
        internal unsafe struct Placement
        {
            public float4x4* Transform;
            public int Profile;
        }

        /// <summary>The box of a profile in prototype space.</summary>
        internal struct ProfileBox
        {
            public float3 Center;
            public float3 Extents;
        }

        /// <summary>Lists the active placements of all sources.</summary>
        [BurstCompile]
        internal unsafe struct CollectJob : IJob
        {
            [ReadOnly] public NativeList<Source> Sources;
            public NativeList<Placement> Placements;

            public void Execute()
            {
                foreach (Source source in Sources)
                {
                    for (int slot = 0; slot < source.Slots; slot++)
                    {
                        if (!source.Active[slot]) continue;
                        Placements.Add(new Placement { Transform = source.Transforms + slot, Profile = source.Profile });
                    }
                }
            }
        }

        /// <summary>Makes the GPU data, the bounds and the hash of each placement.</summary>
        [BurstCompile]
        internal unsafe struct CreateJob : IJobParallelFor
        {
            [ReadOnly] public NativeArray<Placement> Placements;
            [ReadOnly] public NativeArray<ProfileBox> Profiles;
            [WriteOnly] public NativeArray<InstanceGpu> Instances;
            [WriteOnly] public NativeArray<Footprint> Footprints;

            public void Execute(int index)
            {
                Placement placement = Placements[index];
                float4x4 matrix = *placement.Transform;
                ProfileBox box = Profiles[placement.Profile];
                var axes = new float3x3(matrix.c0.xyz, matrix.c1.xyz, matrix.c2.xyz);
                float3 center = math.transform(matrix, box.Center);
                float3 extents = math.abs(axes.c0) * box.Extents.x + math.abs(axes.c1) * box.Extents.y +
                                 math.abs(axes.c2) * box.Extents.z;
                float3 min = center - extents;
                float3 max = center + extents;

                float determinant = math.determinant(axes);
                float3x3 inverse = determinant != 0f ? math.inverse(axes) : float3x3.zero;
                float3 offset = -math.mul(inverse, matrix.c3.xyz);
                float scale = math.pow(math.abs(determinant), 1f / 3f);
                Instances[index] = new InstanceGpu
                {
                    Row0 = new float4(inverse.c0.x, inverse.c1.x, inverse.c2.x, offset.x),
                    Row1 = new float4(inverse.c0.y, inverse.c1.y, inverse.c2.y, offset.y),
                    Row2 = new float4(inverse.c0.z, inverse.c1.z, inverse.c2.z, offset.z),
                    BoundsMin = new float4(min, 0f),
                    BoundsMax = new float4(max, 0f),
                    Data = new float4(placement.Profile, 1f / scale, scale, 0f)
                };
                Footprints[index] = new Footprint
                {
                    Hash = HashOf(axes, matrix.c3.xyz, placement.Profile), Min = min.xz, Max = max.xz
                };
            }

            private static ulong HashOf(float3x3 axes, float3 position, int profile)
            {
                ulong hash = Mix(1469598103934665603UL, (uint)profile);
                hash = Mix(hash, axes.c0);
                hash = Mix(hash, axes.c1);
                hash = Mix(hash, axes.c2);
                return Mix(hash, position);
            }

            private static ulong Mix(ulong hash, float3 value)
            {
                uint3 bits = math.asuint(value);
                return Mix(Mix(Mix(hash, bits.x), bits.y), bits.z);
            }

            private static ulong Mix(ulong hash, uint value)
            {
                return (hash ^ value) * 1099511628211UL;
            }
        }

        /// <summary>Collects the hashes and lists the areas of the placements that are only in one of the two reads.</summary>
        [BurstCompile]
        internal struct CompareJob : IJob
        {
            public NativeArray<Footprint> Footprints;
            public NativeHashSet<ulong> Hashes;
            [ReadOnly] public NativeArray<Footprint> OldFootprints;
            [ReadOnly] public NativeHashSet<ulong> OldHashes;
            public bool HasOld;
            public NativeList<Rect> ChangedAreas;

            public void Execute()
            {
                for (int index = 0; index < Footprints.Length; index++)
                {
                    Footprint footprint = Footprints[index];
                    // Equal placements of one prototype add their density. The hash keeps one key for each.
                    while (!Hashes.Add(footprint.Hash)) footprint.Hash++;
                    Footprints[index] = footprint;
                }
                if (!HasOld) return;

                foreach (Footprint footprint in OldFootprints)
                {
                    if (!Hashes.Contains(footprint.Hash)) ChangedAreas.Add(footprint.Area);
                }
                foreach (Footprint footprint in Footprints)
                {
                    if (!OldHashes.Contains(footprint.Hash)) ChangedAreas.Add(footprint.Area);
                }
            }
        }

        /// <summary>
        /// Builds the spatial index: for each cell the first entry and the number of entries. The entries of a cell are in
        /// the order of the placements.
        /// </summary>
        [BurstCompile]
        internal struct IndexJob : IJob
        {
            [ReadOnly] public NativeArray<Footprint> Footprints;
            public NativeHashMap<int2, int2> Buckets;
            public NativeList<int> Entries;

            public void Execute()
            {
                Buckets.Clear();
                int total = 0;
                foreach (Footprint footprint in Footprints)
                {
                    int4 cells = CellsOf(footprint.Min, footprint.Max);
                    for (int z = cells.y; z <= cells.w; z++)
                    for (int x = cells.x; x <= cells.z; x++)
                    {
                        var cell = new int2(x, z);
                        Buckets.TryGetValue(cell, out int2 range);
                        range.y++;
                        Buckets[cell] = range;
                        total++;
                    }
                }

                int first = 0;
                NativeArray<int2> used = Buckets.GetKeyArray(Allocator.Temp);
                foreach (int2 cell in used)
                {
                    int count = Buckets[cell].y;
                    Buckets[cell] = new int2(first, 0);
                    first += count;
                }

                Entries.ResizeUninitialized(total);
                for (int index = 0; index < Footprints.Length; index++)
                {
                    int4 cells = CellsOf(Footprints[index].Min, Footprints[index].Max);
                    for (int z = cells.y; z <= cells.w; z++)
                    for (int x = cells.x; x <= cells.z; x++)
                    {
                        var cell = new int2(x, z);
                        int2 range = Buckets[cell];
                        Entries[range.x + range.y] = index;
                        range.y++;
                        Buckets[cell] = range;
                    }
                }
            }
        }

        /// <summary>Lists the placements whose bounds overlap each block. A block has each placement once.</summary>
        [BurstCompile]
        internal struct QueryJob : IJob
        {
            [ReadOnly] public NativeArray<Rect> Blocks;
            [ReadOnly] public NativeArray<Footprint> Footprints;
            [ReadOnly] public NativeHashMap<int2, int2> Buckets;
            [ReadOnly] public NativeArray<int> Entries;
            public int Maximum;
            public NativeList<int> Result;
            // First index in the result and number of placements of each block.
            [WriteOnly] public NativeArray<int2> Ranges;
            public NativeReference<bool> Overflow;

            public void Execute()
            {
                // The last block that took a placement, plus one.
                var marks = new NativeArray<int>(Footprints.Length, Allocator.Temp);
                for (int block = 0; block < Blocks.Length; block++)
                {
                    int start = Result.Length;
                    Add(Blocks[block], block + 1, start, marks);
                    Ranges[block] = new int2(start, Result.Length - start);
                }
            }

            private void Add(Rect block, int mark, int start, NativeArray<int> marks)
            {
                float2 min = block.min;
                float2 max = block.max;
                int4 cells = CellsOf(min, max);
                for (int z = cells.y; z <= cells.w; z++)
                for (int x = cells.x; x <= cells.z; x++)
                {
                    if (!Buckets.TryGetValue(new int2(x, z), out int2 range)) continue;
                    for (int entry = range.x; entry < range.x + range.y; entry++)
                    {
                        int index = Entries[entry];
                        if (marks[index] == mark) continue;
                        marks[index] = mark;
                        Footprint footprint = Footprints[index];
                        if (math.any(footprint.Max < min) || math.any(footprint.Min > max)) continue;
                        if (Result.Length - start >= Maximum)
                        {
                            Overflow.Value = true;
                            return;
                        }
                        Result.Add(index);
                    }
                }
            }
        }

        // The first (xy) and the last (zw) cell of an area.
        private static int4 CellsOf(float2 min, float2 max)
        {
            return (int4)math.floor(new float4(min, max) / BucketSize);
        }
    }
}
