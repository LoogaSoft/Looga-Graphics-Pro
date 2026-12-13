using System;
using System.Collections.Generic;
using LoogaSoft.VirtualGeometry;
using UnityEngine;
using UnityEngine.Rendering;

namespace LoogaSoft.Instancing
{
    // Virtual geometry prototypes (InstancePrototype.UsesVirtualGeometry). While a sink is active, each visible
    // instance of such a prototype also lives in the sink, and the cull skips the population in the views that the
    // sink draws. Other views and renderers without a sink draw the meshes, so no view loses the instances.
    // A GPU-resident renderer has no instance on the CPU: each instance range goes to the sink as a range that reads
    // its transforms from the shared InstanceStore (Unreal GPU Scene shape, stage F step 8).
    public sealed partial class InstanceRenderer
    {
        // The sink that holds the virtual geometry instances of this renderer, or null.
        private IInstanceVirtualGeometrySink _virtualGeometrySink;
        // True in a cull whose view the sink draws.
        private bool _virtualGeometryView;
        private bool _renderingEnabled = true;

        /// <summary>Suspend GPU drawing while a streaming owner uses native fallback.</summary>
        public bool RenderingEnabled
        {
            get => _renderingEnabled;
            set
            {
                if (_renderingEnabled == value) return;

                _renderingEnabled = value;
                SynchronizeVirtualGeometry();
            }
        }

        /// <summary>
        /// The number of instances of this renderer that the virtual geometry sink draws (instances and the slots of
        /// ranges). An instance of a prototype with several LOD0 renderers has one sink instance for each of them.
        /// </summary>
        public int VirtualGeometryInstanceCount { get; private set; }

        /// <summary>
        /// True when the prototype's instances draw through the virtual geometry sink in the views that it draws.
        /// False when the prototype has no virtual geometry, no sink is active, or the sink refused the instances.
        /// </summary>
        public bool DrawsThroughVirtualGeometry(int prototype)
        {
            CheckDisposed();
            if ((uint)prototype >= (uint)_populations.Count) throw new ArgumentOutOfRangeException(nameof(prototype));
            return UsesSink(_populations[prototype]);
        }

        /// <summary>
        /// Adds the virtual geometry route of each prototype of this renderer: virtual geometry or meshes, and the reason
        /// for the meshes. For diagnostics (the Virtual Geometry Prototypes window).
        /// </summary>
        public void GetVirtualGeometryRoutes(List<InstanceVirtualGeometryRoute> routes)
        {
            CheckDisposed();
            foreach (Population population in _populations)
            {
                // The live count: GPU-resident renderers keep no CPU slot arrays.
                InstancePrototype prototype = population.Prototype;
                routes.Add(new InstanceVirtualGeometryRoute(prototype.Source, PrototypeName(population),
                    population.ResidentCount,
                    UsesSink(population), prototype.VirtualGeometry?.Length ?? 0, RouteReason(population)));
            }
        }

        private string RouteReason(Population population)
        {
            if (population.Prototype.VirtualGeometry == null) return population.Prototype.VirtualGeometryIssue;
            if (_gpuResident && !InstanceVirtualGeometryHost.AllowGpuRanges)
            {
                return "GPU-resident ranges are off for this session (InstanceVirtualGeometryHost.AllowGpuRanges).";
            }
            if (_gpuResident && RangeDataParts(population).Length == 0)
            {
                return "A virtual geometry part has no matrix block of the same local transform.";
            }
            if (!_renderingEnabled) return "The renderer draws through its native fallback.";
            if (_virtualGeometrySink == null)
            {
                return InstanceVirtualGeometryHost.Enabled ? "No virtual geometry renderer is active." :
                    "Virtual geometry is off for this session.";
            }
            if (population.VirtualGeometryRefused) return "The virtual geometry renderer refused an instance.";
            return UsesSink(population) && HoldsVirtualGeometry(population) &&
                !VirtualGeometryDrawn(population) ? "The virtual geometry data is not on the GPU yet." : null;
        }

        private sealed partial class Population
        {
            // The sink handles of each slot that the sink holds: one for each virtual geometry part.
            internal readonly Dictionary<int, int[]> VirtualGeometryHandles = new();
            // True after the sink refused an instance (for example its material limit). The population then draws its
            // meshes in all views until the sink changes.
            internal bool VirtualGeometryRefused;
            // True after the sink drew the population (its data reached the GPU). Until then the meshes draw.
            internal bool VirtualGeometryDrawn;
            // GPU-resident populations: the sink ranges of each instance range (key RangeRecord.Id), one for each virtual
            // geometry part.
            internal readonly Dictionary<int, int[]> VirtualGeometryRanges = new();
            // The matrix block of each virtual geometry part (empty when a part has none), or null before the first use.
            internal int[] VirtualGeometryDataParts;
            // The renderer updates the sink ranges after the store moved the blocks (IInstanceStoreOwner.Relocated).
            internal Action<Population> StoreMoved;

            // The matrix block whose part has this local transform, or -1. The store keeps one matrix array for each
            // block (LoogaInstanceWrite.compute), so a virtual geometry part reads the array of its block.
            internal int FindDataPart(Matrix4x4 local)
            {
                for (int block = 0; block < _dataSource.Length; block++)
                {
                    Matrix4x4 blockLocal = Prototype.Parts[_dataSource[block]].Local;
                    bool equal = true;
                    for (int element = 0; element < 16 && equal; element++)
                    {
                        equal = Mathf.Abs(blockLocal[element] - local[element]) <= 1e-5f;
                    }
                    if (equal) return block;
                }
                return -1;
            }

            // The place of a range of one matrix block in the store: the object-to-world array (block), the
            // world-to-object array (block + data parts) and the slot states. The layout follows the built storage.
            internal VgRangeStore RangeStore(int block, RangeRecord record)
            {
                long first = DataBaseWords + 16L;
                long objectToWorld = first + ((long)block * _storageCapacity + record.Start) * 12;
                long worldToObject = first + ((long)(_dataSource.Length + block) * _storageCapacity + record.Start) * 12;
                return new VgRangeStore
                {
                    ObjectToWorldAddress = checked((int)(objectToWorld * 4)),
                    WorldToObjectAddress = checked((int)(worldToObject * 4)),
                    FirstSlotState = SlotBase + record.Start
                };
            }
        }

        #region Lifetime
        private void InitializeVirtualGeometry()
        {
            InstanceVirtualGeometryHost.Changed += SynchronizeVirtualGeometry;
#if UNITY_EDITOR
            VgMeshes.DataBuilt += RetryVirtualGeometry;
#endif
            SynchronizeVirtualGeometry();
        }

        private void DisposeVirtualGeometry()
        {
            InstanceVirtualGeometryHost.Changed -= SynchronizeVirtualGeometry;
#if UNITY_EDITOR
            VgMeshes.DataBuilt -= RetryVirtualGeometry;
#endif
            ReleaseVirtualGeometry();
        }

#if UNITY_EDITOR
        // A background build stored the virtual geometry of a mesh: the populations that drew their meshes for it switch
        // to the sink at once (no script reload).
        private void RetryVirtualGeometry(Mesh mesh)
        {
            if (_disposed) return;

            foreach (Population population in _populations)
            {
                if (population.Prototype.RetryVirtualGeometry(mesh)) AddAllVirtualGeometry(population);
            }
        }
#endif

        // Moves the instances to the sink that must hold them now. GPU-resident renderers give their instance ranges.
        private void SynchronizeVirtualGeometry()
        {
            if (_disposed) return;

            IInstanceVirtualGeometrySink target = _renderingEnabled ? InstanceVirtualGeometryHost.ActiveSink : null;
            if (ReferenceEquals(target, _virtualGeometrySink))
            {
                // The same sink: a lever of InstanceVirtualGeometryHost may have changed.
                if (target != null) RefreshSinkPopulations();
                return;
            }

            ReleaseVirtualGeometry();
            _virtualGeometrySink = target;
            if (target == null) return;

            foreach (Population population in _populations)
            {
                AddAllVirtualGeometry(population);
            }
        }

        // Moves each population whose route changed with the sink kept: to the sink, or back to its meshes.
        private void RefreshSinkPopulations()
        {
            foreach (Population population in _populations)
            {
                bool uses = UsesSink(population);
                if (!uses && HoldsVirtualGeometry(population))
                {
                    RemoveAllVirtualGeometry(population);
                }
                else if (uses && !HoldsVirtualGeometry(population))
                {
                    AddAllVirtualGeometry(population);
                }
            }
        }

        private void ReleaseVirtualGeometry()
        {
            foreach (Population population in _populations)
            {
                RemoveAllVirtualGeometry(population);
                population.VirtualGeometryRefused = false;
            }
            _virtualGeometrySink = null;
        }
        #endregion

        #region Instances
        // A virtual geometry prototype that deforms draws as skinned virtual geometry (a wind skeleton), and a still
        // vegetation prototype draws as virtual geometry, only while the host allows it. A GPU-resident prototype needs a
        // matrix block for each part. Its ranges share the wind palettes of their meshes (VgWind ranges).
        private bool UsesSink(Population population)
        {
            InstancePrototype prototype = population.Prototype;
            return _virtualGeometrySink != null && prototype.VirtualGeometry != null &&
                !population.VirtualGeometryRefused &&
                (InstanceVirtualGeometryHost.AllowSkeletonWind || !prototype.Deforms) &&
                (InstanceVirtualGeometryHost.AllowStillVegetation || !prototype.IsStillVegetation) &&
                (!_gpuResident || InstanceVirtualGeometryHost.AllowGpuRanges && RangeDataParts(population).Length > 0);
        }

        private static bool HoldsVirtualGeometry(Population population)
        {
            return population.VirtualGeometryHandles.Count > 0 || population.VirtualGeometryRanges.Count > 0;
        }

        // The matrix block of each virtual geometry part, or an empty array when a part has none.
        private static int[] RangeDataParts(Population population)
        {
            if (population.VirtualGeometryDataParts != null) return population.VirtualGeometryDataParts;

            InstancePrototype.VirtualGeometryPart[] parts = population.Prototype.VirtualGeometry;
            var blocks = new int[parts?.Length ?? 0];
            for (int part = 0; part < blocks.Length; part++)
            {
                blocks[part] = population.FindDataPart(parts[part].Local);
                if (blocks[part] >= 0) continue;

                blocks = Array.Empty<int>();
                break;
            }
            population.VirtualGeometryDataParts = blocks;
            return blocks;
        }

        private void AddAllVirtualGeometry(Population population)
        {
            if (!UsesSink(population)) return;

            if (_gpuResident)
            {
                SyncVirtualGeometryRanges(population);
                return;
            }

            for (int slot = 0; slot < population.HighWater && UsesSink(population); slot++)
            {
                AddVirtualGeometry(population, slot);
            }
        }

        private void RemoveAllVirtualGeometry(Population population)
        {
            if (_virtualGeometrySink != null)
            {
                foreach (int[] handles in population.VirtualGeometryHandles.Values)
                {
                    RemoveHandles(handles, handles.Length);
                }
                foreach (int[] handles in population.VirtualGeometryRanges.Values)
                {
                    RemoveRangeHandles(handles, handles.Length);
                }
            }
            VirtualGeometryInstanceCount -= population.VirtualGeometryHandles.Count;
            foreach (int id in population.VirtualGeometryRanges.Keys)
            {
                if (population.Ranges.TryGetValue(id, out Population.RangeRecord record))
                {
                    VirtualGeometryInstanceCount -= record.Count;
                }
            }
            population.VirtualGeometryHandles.Clear();
            population.VirtualGeometryRanges.Clear();
            population.VirtualGeometryDrawn = false;
        }

        // Adds a live, visible slot to the sink. A refused instance sends the whole population back to its meshes.
        private void AddVirtualGeometry(Population population, int slot)
        {
            if (!UsesSink(population) || !population.Active[slot] || !population.Visible[slot] ||
                population.VirtualGeometryHandles.ContainsKey(slot)) return;

            bool castShadows = population.Quality.ShadowMode != InstanceShadowMode.Off;
            InstancePrototype.VirtualGeometryPart[] parts = population.Prototype.VirtualGeometry;
            var handles = new int[parts.Length];
            int added = 0;
            try
            {
                for (; added < parts.Length; added++)
                {
                    handles[added] = _virtualGeometrySink.Add(parts[added].CreateInstance(population.Transforms[slot],
                        _layer, castShadows, population.AppearanceCustom(slot)));
                }
                population.VirtualGeometryHandles.Add(slot, handles);
                VirtualGeometryInstanceCount++;
            }
            catch (ArgumentException exception)
            {
                RemoveHandles(handles, added);
                Debug.LogError("Looga Instancing: the virtual geometry renderer refused an instance of " +
                    $"'{PrototypeName(population)}'. Its meshes draw instead. {exception.Message}");
                RemoveAllVirtualGeometry(population);
                population.VirtualGeometryRefused = true;
            }
        }

        private void MoveVirtualGeometry(Population population, int slot)
        {
            if (!population.VirtualGeometryHandles.TryGetValue(slot, out int[] handles)) return;

            InstancePrototype.VirtualGeometryPart[] parts = population.Prototype.VirtualGeometry;
            for (int part = 0; part < handles.Length; part++)
            {
                _virtualGeometrySink.SetTransform(handles[part], population.Transforms[slot] * parts[part].Local);
            }
        }

        // Gives the sink instances of a slot its per-instance material data (LoogaInstanceAppearance = Data).
        private void SetVirtualGeometryCustomData(Population population, int slot)
        {
            if (!population.VirtualGeometryHandles.TryGetValue(slot, out int[] handles)) return;

            Vector4 customData = population.AppearanceCustom(slot);
            foreach (int handle in handles)
            {
                _virtualGeometrySink.SetCustomData(handle, customData);
            }
        }

        private void RemoveVirtualGeometry(Population population, int slot)
        {
            if (!population.VirtualGeometryHandles.Remove(slot, out int[] handles)) return;

            RemoveHandles(handles, handles.Length);
            VirtualGeometryInstanceCount--;
        }

        private void RemoveHandles(int[] handles, int count)
        {
            for (int part = 0; part < count; part++)
            {
                _virtualGeometrySink.Remove(handles[part]);
            }
        }

        // A quality change can change the shadow mode, so the population registers again.
        private void RefreshVirtualGeometry(Population population)
        {
            if (!HoldsVirtualGeometry(population)) return;

            RemoveAllVirtualGeometry(population);
            AddAllVirtualGeometry(population);
        }

        #region Ranges
        // The view rules of the mesh path for the sink ranges of a population: the camera view distance, view fade and
        // stable distance thinning, as the camera cull builds them (_ViewFade, _Quality), and the shadow distance. No
        // camera rules without a finite distance.
        private VgRangeView RangeView(Population population)
        {
            InstanceQualitySettings quality = population.Quality;
            float shadowDistance = GetShadowDistance(population);
            shadowDistance = shadowDistance < float.MaxValue ? shadowDistance : 0f;
            float distance = FilteredViewDistance(population);
            if (!(distance < float.MaxValue)) return new VgRangeView { ShadowDistance = shadowDistance };

            return new VgRangeView
            {
                ShadowDistance = shadowDistance,
                Distance = distance,
                FadeDistance = quality.ViewFadeDistance,
                FalloffDistance = quality.DensityFalloffDistance < distance ? quality.DensityFalloffDistance : 0f,
                FarDensity = quality.FarDensity,
                Density = Mathf.Max(quality.Density, 0.000001f)
            };
        }

        // Adds the sink ranges of an instance range of a GPU-resident population. The storage must be built (no rebuild
        // pending), so the store places are final. A refused range sends the whole population back to its meshes.
        private void AddVirtualGeometryRange(Population population, Population.RangeRecord record)
        {
            if (!UsesSink(population) || !population.UsesStore || population.RebuildPending ||
                population.VirtualGeometryRanges.ContainsKey(record.Id)) return;

            bool castShadows = population.Quality.ShadowMode != InstanceShadowMode.Off;
            InstancePrototype.VirtualGeometryPart[] parts = population.Prototype.VirtualGeometry;
            int[] blocks = RangeDataParts(population);
            Bounds bounds = RangeBounds(population, record);
            var handles = new int[parts.Length];
            int added = 0;
            try
            {
                for (; added < parts.Length; added++)
                {
                    InstancePrototype.VirtualGeometryPart part = parts[added];
                    handles[added] = _virtualGeometrySink.AddRange(new VgRange
                    {
                        Mesh = part.Mesh,
                        Materials = part.Materials,
                        CastShadows = castShadows && part.CastShadows,
                        ShadowBiasAlongLight = part.ShadowBiasAlongLight,
                        Layer = _layer,
                        RenderingLayerMask = part.RenderingLayers,
                        Store = population.RangeStore(blocks[added], record),
                        Count = record.Count,
                        WorldBounds = bounds,
                        MaximumScale = record.MaximumScale,
                        View = RangeView(population)
                    });
                }
                population.VirtualGeometryRanges.Add(record.Id, handles);
                VirtualGeometryInstanceCount += record.Count;
            }
            catch (ArgumentException exception)
            {
                RemoveRangeHandles(handles, added);
                Debug.LogError("Looga Instancing: the virtual geometry renderer refused a range of " +
                    $"'{PrototypeName(population)}'. Its meshes draw instead. {exception.Message}");
                RemoveAllVirtualGeometry(population);
                population.VirtualGeometryRefused = true;
            }
        }

        // Before the population releases the range.
        private void RemoveVirtualGeometryRange(Population population, Population.RangeRecord record)
        {
            if (!population.VirtualGeometryRanges.Remove(record.Id, out int[] handles)) return;

            RemoveRangeHandles(handles, handles.Length);
            VirtualGeometryInstanceCount -= record.Count;
        }

        // After a GPU write into the range: the shadow pages under it refill.
        private void MarkVirtualGeometryRange(Population population, Population.RangeRecord record)
        {
            if (!population.VirtualGeometryRanges.TryGetValue(record.Id, out int[] handles)) return;

            foreach (int handle in handles)
            {
                _virtualGeometrySink.MarkRangeChanged(handle);
            }
        }

        // After a storage rebuild or a store move: the sink ranges get their new places, and the ranges that waited for
        // the storage are added. The places come from the built storage, so a pending rebuild adds no range.
        private void SyncVirtualGeometryRanges(Population population)
        {
            if (_virtualGeometrySink == null || !population.UsesStore || !HoldsVirtualGeometry(population) &&
                !UsesSink(population)) return;

            int[] blocks = RangeDataParts(population);
            foreach (Population.RangeRecord record in population.Ranges.Values)
            {
                if (!population.VirtualGeometryRanges.TryGetValue(record.Id, out int[] handles))
                {
                    AddVirtualGeometryRange(population, record);
                    if (population.VirtualGeometryRefused) return;
                    continue;
                }
                for (int part = 0; part < handles.Length; part++)
                {
                    _virtualGeometrySink.SetRangeStore(handles[part], population.RangeStore(blocks[part], record));
                }
            }
        }

        private void RemoveRangeHandles(int[] handles, int count)
        {
            for (int part = 0; part < count; part++)
            {
                _virtualGeometrySink.RemoveRange(handles[part]);
            }
        }
        #endregion

        private static string PrototypeName(Population population)
        {
            if (population.Prototype.Source) return population.Prototype.Source.name;

            InstancePrototype.VirtualGeometryPart[] parts = population.Prototype.VirtualGeometry;
            return parts != null && parts[0].Asset ? parts[0].Asset.name : "prototype";
        }
        #endregion

        #region Culling
        // Called once per cull before the populations are planned.
        // A shadow view (a light cull or a view cull of the light) skips the populations whose shadows virtual geometry
        // draws for the light.
        private void BeginVirtualGeometryView(bool shadow, int lightInstanceId, Camera camera)
        {
            _virtualGeometryView = false;
            if (_virtualGeometrySink == null || VirtualGeometryInstanceCount == 0 || !camera) return;

            _virtualGeometryView = shadow ?
                _virtualGeometrySink.DrawsCamera(camera) && _virtualGeometrySink.DrawsShadows(lightInstanceId) :
                _virtualGeometrySink.DrawsCamera(camera);
        }

        private bool SkippedForVirtualGeometry(Population population)
        {
            return _virtualGeometryView && HoldsVirtualGeometry(population) && VirtualGeometryDrawn(population);
        }

        // The sink can hold instances before their data is on the GPU (VgScene uploads mesh data over frames). The
        // population draws its meshes and shadows until then, so a route change or a world load shows no gap. All
        // instances of a population share their part meshes, so the parts of one slot tell for all slots.
        private bool VirtualGeometryDrawn(Population population)
        {
            if (population.VirtualGeometryDrawn) return true;

            foreach (int[] handles in population.VirtualGeometryHandles.Values)
            {
                foreach (int handle in handles)
                {
                    if (!_virtualGeometrySink.Draws(handle)) return false;
                }
                population.VirtualGeometryDrawn = true;
                return true;
            }
            foreach (int[] handles in population.VirtualGeometryRanges.Values)
            {
                foreach (int handle in handles)
                {
                    if (!_virtualGeometrySink.DrawsRange(handle)) return false;
                }
                population.VirtualGeometryDrawn = true;
                return true;
            }
            return false;
        }
        #endregion
    }
}
