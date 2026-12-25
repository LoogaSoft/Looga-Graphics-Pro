using System.Collections.Generic;
using LoogaSoft.Instancing;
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
    /// The placed objects: mesh renderers, generated renderers (for example the rock of a cave), and the virtual geometry
    /// instances that have no instance renderer (for example the rock faces of a terrain).
    /// </summary>
    internal sealed class GiMeshSource : GiRaySceneBuilder.ISource
    {
        private const float MinimumSize = 0.5f;
        private const float SizePerMeter = 0.02f;
        private const int VirtualGeometryBudget = 2000;
        private const float VirtualGeometryError = 0.05f;
        private const int SmallBudget = 300;
        private const int LargeBudget = 3000;
        // An object of this size gets the large budget.
        private const float LargeSize = 40f;

        private struct Item
        {
            public MeshRenderer Renderer;
            public Mesh Mesh;
            public Material[] Materials;
            public ulong MeshKey;
            public ulong MaterialKey;
        }

        // The renderers of the scenes, and after them the generated renderers.
        private readonly List<Item> _items = new();
        private readonly HashSet<Renderer> _sceneRenderers = new();
        private readonly List<Renderer> _generated = new();
        private readonly List<Material> _materials = new();
        private readonly Dictionary<Hash128, VgScene.RayProxy> _requests = new();
        private readonly List<int> _slots = new();
        private bool _listed;
        private int _sceneItems;
        private ulong _generatedState;
        private int _lastInstances = -1;

        public bool HasChanged()
        {
            // The rock faces stream in after a scene load.
            int instances = VgScene.Default.InstanceCount;
            bool changed = instances != _lastInstances;
            _lastInstances = instances;
            return changed || ReadGenerated() != _generatedState;
        }

        public void Gather(GiRaySceneBuilder builder)
        {
            if (!_listed)
            {
                _listed = true;
                ListScene();
            }
            ListGenerated();
            GatherRenderers(builder);
            GatherVirtualGeometry(builder);
        }

        #region Mesh renderers
        private void ListScene()
        {
            _items.Clear();
            _sceneRenderers.Clear();
            var lowerLevels = new HashSet<Renderer>();
            foreach (LODGroup group in UnityObjects.FindAll<LODGroup>())
            {
                AddLowerLevels(group, lowerLevels);
            }
            foreach (MeshRenderer renderer in UnityObjects.FindAll<MeshRenderer>())
            {
                _sceneRenderers.Add(renderer);
                AddItem(renderer, lowerLevels);
            }
            _sceneItems = _items.Count;
        }

        // The object search of Unity leaves out the hidden objects of a generator, and their LOD groups. A generator builds
        // them after a scene load, and again after an edit.
        private void ListGenerated()
        {
            ulong state = ReadGenerated();
            if (state == _generatedState) return;

            _generatedState = state;
            _items.RemoveRange(_sceneItems, _items.Count - _sceneItems);
            var groups = new HashSet<LODGroup>();
            var lowerLevels = new HashSet<Renderer>();
            foreach (Renderer renderer in _generated)
            {
                LODGroup group = renderer.GetComponentInParent<LODGroup>();
                if (group && groups.Add(group))
                {
                    AddLowerLevels(group, lowerLevels);
                }
            }
            foreach (Renderer renderer in _generated)
            {
                if (renderer is MeshRenderer meshRenderer && !_sceneRenderers.Contains(renderer))
                {
                    AddItem(meshRenderer, lowerLevels);
                }
            }
        }

        // Reads the list of the generated renderers. The result changes with each renderer that comes or goes, and with its
        // materials. A sum, because the list has no order.
        private ulong ReadGenerated()
        {
            _generated.Clear();
            GeneratedShadowCasters.GetGenerated(_generated);
            ulong state = 0ul;
            foreach (Renderer renderer in _generated)
            {
                renderer.GetSharedMaterials(_materials);
                state += GiKeys.Mix(GiKeys.Of(renderer) ^ GiKeys.Of(_materials));
            }
            _materials.Clear();
            return state;
        }

        private static void AddLowerLevels(LODGroup group, HashSet<Renderer> lowerLevels)
        {
            LOD[] levels = group.GetLODs();
            for (int level = 1; level < levels.Length; level++)
            {
                foreach (Renderer renderer in levels[level].renderers)
                {
                    if (renderer)
                    {
                        lowerLevels.Add(renderer);
                    }
                }
            }
            // A renderer can be in more than one level.
            foreach (Renderer renderer in levels.Length > 0 ? levels[0].renderers : new Renderer[0])
            {
                lowerLevels.Remove(renderer);
            }
        }

        private void AddItem(MeshRenderer renderer, HashSet<Renderer> lowerLevels)
        {
            if (lowerLevels.Contains(renderer) || !renderer.TryGetComponent(out MeshFilter filter) || !filter.sharedMesh) return;
            // A combined mesh holds other objects too.
            if (renderer.isPartOfStaticBatch) return;

            Material[] materials = renderer.sharedMaterials;
            _items.Add(new Item
            {
                Renderer = renderer,
                Mesh = filter.sharedMesh,
                Materials = materials,
                MeshKey = GiKeys.Of(filter.sharedMesh),
                MaterialKey = GiKeys.Of(materials)
            });
        }

        private void GatherRenderers(GiRaySceneBuilder builder)
        {
            var near = new Dictionary<Hash128, (Item Item, List<Matrix4x4> Transforms, float Distance, float Size)>();
            foreach (Item item in _items)
            {
                MeshRenderer renderer = item.Renderer;
                if (!renderer || !renderer.enabled || renderer.forceRenderingOff || !item.Mesh) continue;

                Bounds bounds = renderer.bounds;
                float squared = bounds.SqrDistance(builder.Center);
                if (squared > builder.ObjectRange * builder.ObjectRange) continue;

                GameObject owner = renderer.gameObject;
                if (!owner.activeInHierarchy || (builder.CullingMask & (1 << owner.layer)) == 0 ||
                    renderer.shadowCastingMode == ShadowCastingMode.ShadowsOnly)
                {
                    continue;
                }
                float distance = Mathf.Sqrt(squared);
                float size = Mathf.Max(bounds.size.x, Mathf.Max(bounds.size.y, bounds.size.z));
                if (size < MinimumSize || size < distance * SizePerMeter) continue;

                Hash128 key = GiKeys.Make(GiKeys.Kind.Renderer, item.MeshKey, item.MaterialKey);
                if (!near.TryGetValue(key, out (Item Item, List<Matrix4x4> Transforms, float Distance, float Size) entry))
                {
                    entry = (item, new List<Matrix4x4>(), distance, size);
                }
                entry.Transforms.Add(renderer.localToWorldMatrix);
                entry.Distance = Mathf.Min(entry.Distance, distance);
                entry.Size = Mathf.Max(entry.Size, size);
                near[key] = entry;
            }
            foreach (KeyValuePair<Hash128, (Item Item, List<Matrix4x4> Transforms, float Distance, float Size)> pair in near)
            {
                Item item = pair.Value.Item;
                int budget = (int)Mathf.Lerp(SmallBudget, LargeBudget, pair.Value.Size / LargeSize);
                builder.Want(pair.Key, pair.Value.Distance, pair.Value.Transforms,
                    (out GiProxyData data) => Build(builder.Materials, item, budget, out data));
            }
        }

        private static GiRaySceneBuilder.BuildResult Build(GiMaterials materials, Item item, int budget,
            out GiProxyData data)
        {
            data = null;
            if (!item.Mesh) return GiRaySceneBuilder.BuildResult.Failed;

            var parts = new List<GiMeshReducer.Part>();
            for (int submesh = 0; submesh < Mathf.Min(item.Mesh.subMeshCount, item.Materials.Length); submesh++)
            {
                int count = -1;
                int start = 0;
                if (item.Mesh.lodCount > 1)
                {
                    MeshLodRange range = item.Mesh.GetLod(submesh, 0);
                    start = (int)range.indexStart;
                    count = (int)range.indexCount;
                }
                parts.Add(new GiMeshReducer.Part
                {
                    Mesh = item.Mesh,
                    Submesh = submesh,
                    IndexStart = start,
                    IndexCount = count,
                    Local = Matrix4x4.identity,
                    Material = item.Materials[submesh]
                });
            }
            return GiMeshReducer.Start(parts, materials, budget, budget, out data);
        }
        #endregion

        #region Virtual geometry
        private void GatherVirtualGeometry(GiRaySceneBuilder builder)
        {
            VgScene scene = VgScene.Default;
            var near = new Dictionary<Hash128, (Hash128 Mesh, Material[] Materials, List<Matrix4x4> Transforms, float Distance)>();
            FindNear(scene, builder.Center, builder.ObjectRange);
            foreach (int handle in _slots)
            {
                if (!scene.TryGetRayInstance(handle, out Hash128 mesh, out Bounds bounds, out int layer)) continue;

                if ((builder.CullingMask & (1 << layer)) == 0) continue;

                scene.GetRayInstance(handle, out Matrix4x4 transform, out Material[] materials);
                Hash128 key = GiKeys.Make(GiKeys.Kind.VirtualGeometry, (ulong)(uint)mesh.GetHashCode(), GiKeys.Of(materials));
                float distance = Mathf.Sqrt(bounds.SqrDistance(builder.Center));
                if (!near.TryGetValue(key, out (Hash128 Mesh, Material[] Materials, List<Matrix4x4> Transforms,
                    float Distance) entry))
                {
                    entry = (mesh, materials, new List<Matrix4x4>(), distance);
                }
                entry.Transforms.Add(transform);
                entry.Distance = Mathf.Min(entry.Distance, distance);
                near[key] = entry;
            }
            foreach (KeyValuePair<Hash128, (Hash128 Mesh, Material[] Materials, List<Matrix4x4> Transforms, float Distance)> pair in
                near)
            {
                Hash128 key = pair.Key;
                Hash128 mesh = pair.Value.Mesh;
                Material[] materials = pair.Value.Materials;
                builder.Want(key, pair.Value.Distance, pair.Value.Transforms,
                    (out GiProxyData data) => BuildVirtualGeometry(builder.Materials, key, mesh, materials, out data));
            }
        }

        // Fills the list with the near slots. Free slots and slots of Looga Instancing are in it too.
        private unsafe void FindNear(VgScene scene, Vector3 center, float range)
        {
            _slots.Clear();
            if (scene.InstanceHighWater == 0) return;

            using var slots = new GiSlotList(scene.InstanceHighWater);
            // The jobs read the bounds of the scene in place and end in this block.
            fixed (Bounds* bounds = scene.WorldBounds)
            {
                new NearJob { Bounds = bounds, Center = center, Range = range, Slots = slots }.Schedule(slots.ChunkCount, 4).Complete();
            }
            slots.CopyTo(_slots);
        }

        [BurstCompile]
        private unsafe struct NearJob : IJobParallelFor
        {
            [NativeDisableUnsafePtrRestriction] public Bounds* Bounds;
            public float3 Center;
            public float Range;
            public GiSlotList Slots;

            public void Execute(int chunk)
            {
                int2 range = Slots.GetRange(chunk);
                for (int slot = range.x; slot < range.y; slot++)
                {
                    float3 center = Bounds[slot].center;
                    float3 extents = Bounds[slot].extents;
                    float3 outside = math.max(0f, math.abs(center - Center) - extents);
                    float distance = math.length(outside);
                    if (distance <= Range && math.cmax(extents) * 2f >= distance * SizePerMeter)
                    {
                        Slots.Add(chunk, slot);
                    }
                }
            }
        }

        // The first call asks for the coarse mesh, and a later one takes it.
        private GiRaySceneBuilder.BuildResult BuildVirtualGeometry(GiMaterials materials, Hash128 key, Hash128 mesh,
            Material[] slots, out GiProxyData data)
        {
            data = null;
            if (!_requests.TryGetValue(key, out VgScene.RayProxy request))
            {
                request = VgScene.Default.RequestRayProxy(mesh, VirtualGeometryBudget, VirtualGeometryError);
                _requests.Add(key, request);
            }
            var colors = new uint2[slots.Length];
            bool waits = request.State == VgScene.RayProxyState.Reading;
            for (int slot = 0; slot < slots.Length; slot++)
            {
                waits |= !materials.TryGet(slots[slot], out GiMaterials.Info info);
                colors[slot] = info.Solid ? info.Pack() : FilterJob.Open;
            }
            if (waits) return GiRaySceneBuilder.BuildResult.Waiting;

            _requests.Remove(key);
            if (request.State == VgScene.RayProxyState.Failed) return GiRaySceneBuilder.BuildResult.Failed;

            data = new GiProxyData();
            data.Finish(new FilterJob
            {
                SourcePositions = new NativeArray<Vector3>(request.Positions, Allocator.Persistent),
                SourceIndices = new NativeArray<int>(request.Indices, Allocator.Persistent),
                Slots = new NativeArray<byte>(request.Slots, Allocator.Persistent),
                SlotColors = new NativeArray<uint2>(colors, Allocator.Persistent),
                Positions = data.Positions,
                Indices = data.Indices,
                Colors = data.Colors
            }.Schedule());
            return GiRaySceneBuilder.BuildResult.Started;
        }

        // Keeps the triangles of the solid material slots.
        [BurstCompile]
        private struct FilterJob : IJob
        {
            // The color of a slot that the rays go through. A packed color never has the high bits.
            public static readonly uint2 Open = uint.MaxValue;

            [ReadOnly, DeallocateOnJobCompletion] public NativeArray<Vector3> SourcePositions;
            [ReadOnly, DeallocateOnJobCompletion] public NativeArray<int> SourceIndices;
            [ReadOnly, DeallocateOnJobCompletion] public NativeArray<byte> Slots;
            [ReadOnly, DeallocateOnJobCompletion] public NativeArray<uint2> SlotColors;
            public NativeList<float3> Positions;
            public NativeList<int> Indices;
            public NativeList<uint2> Colors;

            public void Execute()
            {
                Positions.AddRange(SourcePositions.Reinterpret<float3>());
                for (int triangle = 0; triangle < Slots.Length; triangle++)
                {
                    uint2 color = SlotColors[math.min(Slots[triangle], SlotColors.Length - 1)];
                    if (color.x == Open.x) continue;

                    Indices.Add(SourceIndices[triangle * 3]);
                    Indices.Add(SourceIndices[triangle * 3 + 1]);
                    Indices.Add(SourceIndices[triangle * 3 + 2]);
                    Colors.Add(color);
                }
            }
        }
        #endregion
    }
}
