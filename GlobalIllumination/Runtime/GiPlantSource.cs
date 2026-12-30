using System.Collections.Generic;
using LoogaSoft.Instancing;
using LoogaSoft.NativeMemory;
using Unity.Burst;
using Unity.Collections;
using Unity.Collections.LowLevel.Unsafe;
using Unity.Jobs;
using Unity.Mathematics;
using UnityEngine;

namespace LoogaSoft.GlobalIllumination
{
    /// <summary>
    /// The placements of Looga Instancing: trees, bushes and scattered rocks. Grass and other small plants are not in the
    /// ray scene: they are many and change the light very little.
    /// </summary>
    internal sealed class GiPlantSource : GiRaySceneBuilder.ISource
    {
        private const float MinimumSize = 1f;
        // The smallest size of an object for each meter of distance.
        private const float SizePerMeter = 0.03f;
        private const int SolidBudget = 400;
        private const int LeafBudget = 800;

        private readonly Dictionary<InstanceRenderer, uint[]> _revisions = new();
        private readonly List<int> _slots = new();

        public bool HasChanged()
        {
            int live = 0;
            foreach (InstanceRenderer renderer in InstanceOcclusion.Renderers)
            {
                if (renderer == null || !renderer.HasCpuPlacements) continue;

                live++;
                if (!_revisions.TryGetValue(renderer, out uint[] revisions) || revisions.Length != renderer.PrototypeCount)
                {
                    return true;
                }
                for (int prototype = 0; prototype < revisions.Length; prototype++)
                {
                    if (revisions[prototype] != renderer.GetPlacementRevision(prototype)) return true;
                }
            }
            return live != _revisions.Count;
        }

        public void Gather(GiRaySceneBuilder builder)
        {
            _revisions.Clear();
            var near = new Dictionary<InstancePrototype, (List<Matrix4x4> Transforms, float Distance)>();
            foreach (InstanceRenderer renderer in InstanceOcclusion.Renderers)
            {
                if (renderer == null || !renderer.HasCpuPlacements) continue;

                var revisions = new uint[renderer.PrototypeCount];
                for (int index = 0; index < revisions.Length; index++)
                {
                    revisions[index] = renderer.GetPlacementRevision(index);
                    if (!renderer.TryGetPopulationBounds(index, out Bounds bounds) ||
                        bounds.SqrDistance(builder.Center) > builder.ObjectRange * builder.ObjectRange)
                    {
                        continue;
                    }
                    InstancePrototype prototype = renderer.GetPrototype(index);
                    if (prototype == null) continue;

                    Bounds rest = CanopyProfileBuilder.RestBounds(prototype);
                    float size = Mathf.Max(rest.size.x, Mathf.Max(rest.size.y, rest.size.z));
                    if (size < MinimumSize) continue;

                    if (!near.TryGetValue(prototype, out (List<Matrix4x4> Transforms, float Distance) entry))
                    {
                        entry = (new List<Matrix4x4>(), builder.ObjectRange);
                    }
                    float distance = Select(renderer, index, rest.center, size, builder, entry.Transforms);
                    entry.Distance = Mathf.Min(entry.Distance, distance);
                    near[prototype] = entry;
                }
                _revisions[renderer] = revisions;
            }

            foreach (KeyValuePair<InstancePrototype, (List<Matrix4x4> Transforms, float Distance)> item in near)
            {
                InstancePrototype prototype = item.Key;
                Hash128 key = GiKeys.Make(GiKeys.Kind.Plant, (ulong)(uint)prototype.GetHashCode(), 0ul);
                builder.Want(key, item.Value.Distance, item.Value.Transforms,
                    (out GiProxyData data) => Build(builder.Materials, prototype, out data));
            }
        }

        // Adds the placements that are near enough and large enough. Returns the distance of the nearest one.
        private unsafe float Select(InstanceRenderer renderer, int index, Vector3 restCenter, float size,
            GiRaySceneBuilder builder, List<Matrix4x4> kept)
        {
            int count = renderer.GetPlacementStorage(index, out LoogaArray<Matrix4x4> transforms, out bool[] active);
            if (count == 0) return builder.ObjectRange;

            using var slots = new GiSlotList(count);
            using var distances = new NativeArray<float>(slots.ChunkCount, Allocator.TempJob);
            // The jobs read the arrays of the renderer in place and end in this block.
            fixed (Matrix4x4* transformStart = transforms)
            fixed (bool* activeStart = active)
            {
                var job = new SelectJob
                {
                    Transforms = (float4x4*)transformStart,
                    Active = activeStart,
                    RestCenter = restCenter,
                    Size = size,
                    Center = builder.Center,
                    Range = builder.ObjectRange,
                    Slots = slots,
                    Distances = distances
                };
                if (slots.ChunkCount == 1)
                {
                    job.Run(1);
                }
                else
                {
                    job.Schedule(slots.ChunkCount, 1).Complete();
                }
            }
            slots.CopyTo(_slots);
            foreach (int slot in _slots)
            {
                kept.Add(transforms[slot]);
            }
            float nearest = builder.ObjectRange;
            foreach (float distance in distances)
            {
                nearest = Mathf.Min(nearest, distance);
            }
            return nearest;
        }

        [BurstCompile]
        private unsafe struct SelectJob : IJobParallelFor
        {
            [NativeDisableUnsafePtrRestriction] public float4x4* Transforms;
            [NativeDisableUnsafePtrRestriction] public bool* Active;
            public float3 RestCenter;
            public float Size;
            public float3 Center;
            public float Range;
            public GiSlotList Slots;
            // The distance of the nearest kept placement of each chunk.
            public NativeArray<float> Distances;

            public void Execute(int chunk)
            {
                float nearest = Range;
                int2 range = Slots.GetRange(chunk);
                for (int slot = range.x; slot < range.y; slot++)
                {
                    if (!Active[slot]) continue;

                    ref float4x4 matrix = ref Transforms[slot];
                    float reach = Size * math.length(matrix.c0.xyz);
                    float distance = math.max(0f, math.distance(math.transform(matrix, RestCenter), Center) - reach * 0.5f);
                    if (distance > Range || reach < distance * SizePerMeter) continue;

                    Slots.Add(chunk, slot);
                    nearest = math.min(nearest, distance);
                }
                Distances[chunk] = nearest;
            }
        }

        private static GiRaySceneBuilder.BuildResult Build(GiMaterials materials, InstancePrototype prototype,
            out GiProxyData data)
        {
            data = null;
            int level = LevelOf(prototype, SolidBudget + LeafBudget);
            var parts = new List<GiMeshReducer.Part>();
            foreach (InstancePrototype.Part part in prototype.Parts)
            {
                if (part.Lod != level || !part.Mesh) continue;

                parts.Add(new GiMeshReducer.Part
                {
                    Mesh = part.Mesh,
                    Submesh = part.Submesh,
                    IndexStart = (int)(part.IndexStart - part.Mesh.GetIndexStart(part.Submesh)),
                    IndexCount = (int)part.IndexCount,
                    Local = part.Local,
                    Material = part.Material
                });
            }
            if (parts.Count == 0) return GiRaySceneBuilder.BuildResult.Failed;

            return GiMeshReducer.Start(parts, materials, SolidBudget, LeafBudget, out data);
        }

        // The coarsest level that has enough triangles. A card level has too few, and its cards are not the shape.
        private static int LevelOf(InstancePrototype prototype, int budget)
        {
            var triangles = new Dictionary<int, long>();
            foreach (InstancePrototype.Part part in prototype.Parts)
            {
                triangles.TryGetValue(part.Lod, out long count);
                triangles[part.Lod] = count + part.IndexCount / 3;
            }
            int level = 0;
            foreach (KeyValuePair<int, long> item in triangles)
            {
                if (item.Key > level && item.Value >= budget)
                {
                    level = item.Key;
                }
            }
            return level;
        }
    }
}
