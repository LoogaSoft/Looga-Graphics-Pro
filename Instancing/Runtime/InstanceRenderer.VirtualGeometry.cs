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
        /// The number of instances of this renderer that the virtual geometry sink draws. An instance of a prototype with
        /// several LOD0 renderers has one sink instance for each of them.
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
            if (_gpuResident) return "The renderer keeps its instances on the GPU only.";
            if (!_renderingEnabled) return "The renderer draws through its native fallback.";
            if (_virtualGeometrySink == null)
            {
                return InstanceVirtualGeometryHost.Enabled ? "No virtual geometry renderer is active." :
                    "Virtual geometry is off for this session.";
            }
            if (population.VirtualGeometryRefused) return "The virtual geometry renderer refused an instance.";
            return UsesSink(population) && population.VirtualGeometryHandles.Count > 0 &&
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

        // Moves the instances to the sink that must hold them now. GPU-resident renderers keep no transforms on the CPU,
        // so they always draw their meshes.
        private void SynchronizeVirtualGeometry()
        {
            if (_disposed) return;

            IInstanceVirtualGeometrySink target = _renderingEnabled && !_gpuResident ?
                InstanceVirtualGeometryHost.ActiveSink : null;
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
                if (!uses && population.VirtualGeometryHandles.Count > 0)
                {
                    RemoveAllVirtualGeometry(population);
                }
                else if (uses && population.VirtualGeometryHandles.Count == 0)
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
        // vegetation prototype draws as virtual geometry, only while the host allows it.
        private bool UsesSink(Population population)
        {
            InstancePrototype prototype = population.Prototype;
            return _virtualGeometrySink != null && prototype.VirtualGeometry != null &&
                !population.VirtualGeometryRefused &&
                (InstanceVirtualGeometryHost.AllowSkeletonWind || !prototype.Deforms) &&
                (InstanceVirtualGeometryHost.AllowStillVegetation || !prototype.IsStillVegetation);
        }

        private void AddAllVirtualGeometry(Population population)
        {
            if (!UsesSink(population)) return;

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
            }
            VirtualGeometryInstanceCount -= population.VirtualGeometryHandles.Count;
            population.VirtualGeometryHandles.Clear();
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
            if (population.VirtualGeometryHandles.Count == 0) return;

            RemoveAllVirtualGeometry(population);
            AddAllVirtualGeometry(population);
        }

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
            return _virtualGeometryView && population.VirtualGeometryHandles.Count > 0 &&
                VirtualGeometryDrawn(population);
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
            return false;
        }
        #endregion
    }
}
