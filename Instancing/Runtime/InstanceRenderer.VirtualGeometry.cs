using System;
using System.Collections.Generic;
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

        /// <summary>The number of instances that the virtual geometry sink draws for this renderer.</summary>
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

        private sealed partial class Population
        {
            // The sink handle of each slot that the sink holds.
            internal readonly Dictionary<int, int> VirtualGeometryHandles = new();
            // True after the sink refused an instance (for example its material limit). The population then draws its
            // meshes in all views until the sink changes.
            internal bool VirtualGeometryRefused;
        }

        #region Lifetime
        private void InitializeVirtualGeometry()
        {
            InstanceVirtualGeometryHost.Changed += SynchronizeVirtualGeometry;
            SynchronizeVirtualGeometry();
        }

        private void DisposeVirtualGeometry()
        {
            InstanceVirtualGeometryHost.Changed -= SynchronizeVirtualGeometry;
            ReleaseVirtualGeometry();
        }

        // Moves the instances to the sink that must hold them now. GPU-resident renderers keep no transforms on the CPU,
        // so they always draw their meshes.
        private void SynchronizeVirtualGeometry()
        {
            if (_disposed) return;

            IInstanceVirtualGeometrySink target = _renderingEnabled && !_gpuResident ?
                InstanceVirtualGeometryHost.ActiveSink : null;
            if (ReferenceEquals(target, _virtualGeometrySink)) return;

            ReleaseVirtualGeometry();
            _virtualGeometrySink = target;
            if (target == null) return;

            foreach (Population population in _populations)
            {
                AddAllVirtualGeometry(population);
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
        private bool UsesSink(Population population)
        {
            return _virtualGeometrySink != null && population.Prototype.VirtualGeometry != null &&
                !population.VirtualGeometryRefused;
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
                foreach (int handle in population.VirtualGeometryHandles.Values)
                {
                    _virtualGeometrySink.Remove(handle);
                }
            }
            VirtualGeometryInstanceCount -= population.VirtualGeometryHandles.Count;
            population.VirtualGeometryHandles.Clear();
        }

        // Adds a live, visible slot to the sink. A refused instance sends the whole population back to its meshes.
        private void AddVirtualGeometry(Population population, int slot)
        {
            if (!UsesSink(population) || !population.Active[slot] || !population.Visible[slot] ||
                population.VirtualGeometryHandles.ContainsKey(slot)) return;

            bool castShadows = population.Quality.ShadowMode != InstanceShadowMode.Off;
            try
            {
                int handle = _virtualGeometrySink.Add(population.Prototype.VirtualGeometry.CreateInstance(
                    population.Transforms[slot], _layer, castShadows));
                population.VirtualGeometryHandles.Add(slot, handle);
                VirtualGeometryInstanceCount++;
            }
            catch (ArgumentException exception)
            {
                Debug.LogError("Looga Instancing: the virtual geometry renderer refused an instance of " +
                    $"'{PrototypeName(population)}'. Its meshes draw instead. {exception.Message}");
                RemoveAllVirtualGeometry(population);
                population.VirtualGeometryRefused = true;
            }
        }

        private void MoveVirtualGeometry(Population population, int slot)
        {
            if (population.VirtualGeometryHandles.TryGetValue(slot, out int handle))
            {
                _virtualGeometrySink.SetTransform(handle,
                    population.Transforms[slot] * population.Prototype.VirtualGeometry.Local);
            }
        }

        private void RemoveVirtualGeometry(Population population, int slot)
        {
            if (!population.VirtualGeometryHandles.Remove(slot, out int handle)) return;

            _virtualGeometrySink.Remove(handle);
            VirtualGeometryInstanceCount--;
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
            return population.Prototype.Source ? population.Prototype.Source.name :
                population.Prototype.VirtualGeometry.Asset ? population.Prototype.VirtualGeometry.Asset.name : "prototype";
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
            return _virtualGeometryView && population.VirtualGeometryHandles.Count > 0;
        }
        #endregion
    }
}
