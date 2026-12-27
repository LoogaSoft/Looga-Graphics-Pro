using System;
using System.Collections.Generic;
using LoogaSoft.Instancing;
using LoogaSoft.Shadows;
using UnityEngine;
using UnityEngine.Rendering;

namespace LoogaSoft.SunRays
{
    /// <summary>
    /// The mesh renderers in the ray data. The caster tracking of Looga Shadows lists them and finds the ones that move. A moving
    /// renderer leaves the world and goes into the small structure of the moving things, which is built in each frame. Skinned
    /// meshes are always in that one, and also the renderers that came after the scene load, which have no tracking.
    /// </summary>
    internal sealed class SunRayRenderers
    {
        private const float Range = 1500f;
        private const float SkinnedRange = 150f;
        // The camera moves this far before the list of the renderers in range is made again.
        private const float ListDistance = 100f;
        private const double ListSeconds = 0.25;
        private const double OtherListSeconds = 0.5;
        private const int LastOpaqueQueue = (int)RenderQueue.GeometryLast;

        private sealed class Item
        {
            public readonly List<int> Handles = new();
            public Mesh Mesh;
            public Matrix4x4 Matrix;
            public int Materials;
            // A renderer of a lower level of a LOD group: the finest level casts the shadow.
            public bool IsLowerLevel;
            public int LastUse;
        }

        // A renderer without tracking.
        private struct Other
        {
            public MeshRenderer Renderer;
            public MeshFilter Filter;
        }

        private readonly SunRayMeshQueue _queue;
        private readonly Dictionary<MeshRenderer, Item> _still = new();
        private readonly Dictionary<MeshRenderer, Item> _moving = new();
        private readonly Dictionary<SkinnedMeshRenderer, int> _skinned = new();
        private readonly List<LoogaShadowRendererSource.Caster> _casters = new();
        private readonly List<MeshRenderer> _removed = new();
        private readonly List<SkinnedMeshRenderer> _removedSkinned = new();
        private readonly List<Other> _others = new();
        private readonly List<Material> _materials = new();
        private SkinnedMeshRenderer[] _skinnedList = Array.Empty<SkinnedMeshRenderer>();
        private LoogaShadowRendererSource _source;
        private int _version = -1;
        private int _pass;
        private Vector3 _place;
        private double _listTime = double.NegativeInfinity;
        private double _otherListTime = double.NegativeInfinity;

        public SunRayRenderers(SunRayMeshQueue queue)
        {
            _queue = queue;
        }

        public int StillCount => _still.Count;
        public int MovingCount => _moving.Count + _skinned.Count;

        /// <summary>
        /// Updates both structures. worldChanged: the world needs a build. The moving things need one in each frame with
        /// <see cref="MovingCount"/> above 0.
        /// </summary>
        public void Update(Vector3 place, RayTracingAccelerationStructure world, RayTracingAccelerationStructure moving,
            out bool worldChanged)
        {
            worldChanged = false;
            double now = Time.realtimeSinceStartupAsDouble;
            LoogaShadowRendererSource source = LoogaShadowCasterTracking.Source;
            if (now - _otherListTime > OtherListSeconds)
            {
                _otherListTime = now;
                ListOthers(source);
            }
            int movingPass = ++_pass;
            bool isWaiting = false;
            UpdateOthers(source, place, moving);
            if (source != null)
            {
                source.GetCasters(_casters, true);
                foreach (LoogaShadowRendererSource.Caster caster in _casters)
                {
                    // Its old place must not keep a shadow, so this does not wait for the next list.
                    if (_still.Remove(caster.Renderer, out Item item))
                    {
                        RemoveInstances(world, item);
                        worldChanged = true;
                    }
                    UpdateInstance(_moving, moving, caster);
                }
                bool isNew = source != _source || source.CasterVersion != _version;
                bool isFar = Vector3.Distance(place, _place) > ListDistance;
                isWaiting = (isNew || isFar) && now - _listTime <= ListSeconds;
                if ((isNew || isFar) && !isWaiting)
                {
                    _source = source;
                    _version = source.CasterVersion;
                    _place = place;
                    _listTime = now;
                    worldChanged |= ListStill(source, world);
                }
            }
            RemoveUnused(_moving, moving, movingPass, isWaiting);
            UpdateSkinned(place, moving);
        }

        private bool ListStill(LoogaShadowRendererSource source, RayTracingAccelerationStructure world)
        {
            bool changed = false;
            _pass++;
            source.GetCasters(_casters, false);
            foreach (LoogaShadowRendererSource.Caster caster in _casters)
            {
                if (caster.Renderer.bounds.SqrDistance(_place) > Range * Range) continue;

                changed |= UpdateInstance(_still, world, caster);
            }
            return changed | RemoveUnused(_still, world, _pass, false);
        }

        // Adds or changes the instances of a renderer. True: the structure changed.
        private bool UpdateInstance(Dictionary<MeshRenderer, Item> items, RayTracingAccelerationStructure structure,
            in LoogaShadowRendererSource.Caster caster)
        {
            int materials = 17;
            foreach (Material material in caster.Materials) materials = materials * 31 + (material ? material.GetHashCode() : 0);
            if (items.TryGetValue(caster.Renderer, out Item item))
            {
                item.LastUse = _pass;
                if (item.Mesh == caster.Mesh && item.Materials == materials)
                {
                    if (item.Matrix == caster.Matrix) return false;

                    item.Matrix = caster.Matrix;
                    foreach (int handle in item.Handles) structure.UpdateInstanceTransform(handle, caster.Matrix);
                    return item.Handles.Count > 0;
                }
                RemoveInstances(structure, item);
            }
            else
            {
                item = new Item { LastUse = _pass, IsLowerLevel = IsLowerLevel(caster.Renderer) };
                items.Add(caster.Renderer, item);
            }
            item.Mesh = caster.Mesh;
            item.Materials = materials;
            item.Matrix = caster.Matrix;
            if (item.IsLowerLevel) return false;

            for (int index = 0; index < caster.SubmeshCount; index++)
            {
                int submesh = caster.FirstSubmesh + index;
                Material material = index < caster.Materials.Count ? caster.Materials[index] : null;
                if (!CastsShadow(material) || caster.Mesh.GetTopology(submesh) != MeshTopology.Triangles ||
                    caster.Mesh.GetIndexCount(submesh) == 0)
                {
                    continue;
                }
                item.Handles.Add(structure.AddInstance(_queue.Configure(caster.Mesh, submesh), caster.Matrix));
            }
            return true;
        }

        // Removes the renderers that the last pass did not use. keepsLive: a renderer that stopped keeps its shadow until the next list
        // of the still ones.
        private bool RemoveUnused(Dictionary<MeshRenderer, Item> items, RayTracingAccelerationStructure structure, int pass, bool keepsLive)
        {
            foreach (KeyValuePair<MeshRenderer, Item> pair in items)
            {
                if (pair.Value.LastUse == pass) continue;
                if (keepsLive && pair.Key && pair.Key.enabled && pair.Key.gameObject.activeInHierarchy) continue;

                _removed.Add(pair.Key);
            }
            foreach (MeshRenderer renderer in _removed)
            {
                RemoveInstances(structure, items[renderer]);
                items.Remove(renderer);
            }
            bool changed = _removed.Count > 0;
            _removed.Clear();
            return changed;
        }

        private static void RemoveInstances(RayTracingAccelerationStructure structure, Item item)
        {
            foreach (int handle in item.Handles) structure.RemoveInstance(handle);
            item.Handles.Clear();
        }

        private static bool CastsShadow(Material material)
        {
            return material && material.renderQueue <= LastOpaqueQueue && material.FindPass("ShadowCaster") >= 0;
        }

        private static bool IsLowerLevel(Renderer renderer)
        {
            LODGroup group = renderer.GetComponentInParent<LODGroup>();
            if (!group) return false;

            LOD[] levels = group.GetLODs();
            for (int level = 0; level < levels.Length; level++)
            {
                if (Array.IndexOf(levels[level].renderers, renderer) >= 0) return level > 0;
            }
            return false;
        }

        #region Renderers without tracking
        private void ListOthers(LoogaShadowRendererSource source)
        {
            _skinnedList = UnityObjects.FindAll<SkinnedMeshRenderer>();
            _others.Clear();
            foreach (MeshRenderer renderer in UnityObjects.FindAll<MeshRenderer>())
            {
                if (LoogaShadowRendererSource.IsOther(source, renderer) && renderer.TryGetComponent(out MeshFilter filter))
                {
                    _others.Add(new Other { Renderer = renderer, Filter = filter });
                }
            }
        }

        private void UpdateOthers(LoogaShadowRendererSource source, Vector3 place, RayTracingAccelerationStructure moving)
        {
            foreach (Other other in _others)
            {
                MeshRenderer renderer = other.Renderer;
                if (!renderer || !renderer.enabled || !renderer.gameObject.activeInHierarchy || !other.Filter.sharedMesh ||
                    !LoogaShadowRendererSource.IsOther(source, renderer) || renderer.bounds.SqrDistance(place) > Range * Range)
                {
                    continue;
                }
                renderer.GetSharedMaterials(_materials);
                int first = renderer.isPartOfStaticBatch ? renderer.subMeshStartIndex : 0;
                UpdateInstance(_moving, moving, new LoogaShadowRendererSource.Caster
                {
                    Renderer = renderer,
                    Mesh = other.Filter.sharedMesh,
                    Matrix = renderer.localToWorldMatrix,
                    Materials = _materials,
                    FirstSubmesh = first,
                    SubmeshCount = Mathf.Min(_materials.Count, other.Filter.sharedMesh.subMeshCount - first)
                });
            }
        }
        #endregion

        #region Skinned meshes
        private void UpdateSkinned(Vector3 place, RayTracingAccelerationStructure moving)
        {
            foreach (SkinnedMeshRenderer renderer in _skinned.Keys)
            {
                if (!IsUsed(renderer, place)) _removedSkinned.Add(renderer);
            }
            foreach (SkinnedMeshRenderer renderer in _removedSkinned)
            {
                moving.RemoveInstance(_skinned[renderer]);
                _skinned.Remove(renderer);
            }
            _removedSkinned.Clear();
            foreach (SkinnedMeshRenderer renderer in _skinnedList)
            {
                if (!IsUsed(renderer, place)) continue;

                if (_skinned.TryGetValue(renderer, out int handle))
                {
                    moving.UpdateInstanceTransform(handle, renderer.localToWorldMatrix);
                    continue;
                }
                var flags = new RayTracingSubMeshFlags[renderer.sharedMesh.subMeshCount];
                Material[] materials = renderer.sharedMaterials;
                for (int submesh = 0; submesh < flags.Length; submesh++)
                {
                    flags[submesh] = submesh < materials.Length && CastsShadow(materials[submesh])
                        ? RayTracingSubMeshFlags.Enabled | RayTracingSubMeshFlags.ClosestHitOnly
                        : RayTracingSubMeshFlags.Disabled;
                }
                _skinned.Add(renderer, moving.AddInstance(renderer, flags, false));
            }
        }

        private static bool IsUsed(SkinnedMeshRenderer renderer, Vector3 place)
        {
            return renderer && renderer.enabled && renderer.sharedMesh && renderer.gameObject.activeInHierarchy &&
                !renderer.forceRenderingOff && renderer.shadowCastingMode != ShadowCastingMode.Off &&
                renderer.bounds.SqrDistance(place) < SkinnedRange * SkinnedRange;
        }
        #endregion
    }
}
