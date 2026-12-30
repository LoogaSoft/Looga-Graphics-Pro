using System.Collections.Generic;
using LoogaSoft.NativeMemory;
using UnityEngine;

namespace LoogaSoft.Instancing
{
    // Read access to the CPU placements of a renderer, for systems that derive world data from the placements (for
    // example the canopy sky occlusion field). Reads do not change the renderer.
    public sealed partial class InstanceRenderer
    {
        /// <summary>True when the renderer keeps its placement transforms on the CPU (not GPU resident).</summary>
        public bool HasCpuPlacements => !_disposed && !_gpuResident;

        /// <summary>Number of registered prototypes.</summary>
        public int PrototypeCount => _populations.Count;

        /// <summary>Revision of the placements of one prototype. It changes when a placement of it changes.</summary>
        public uint GetPlacementRevision(int prototype)
        {
            CheckDisposed();
            if ((uint)prototype >= (uint)_populations.Count) throw new System.ArgumentOutOfRangeException(nameof(prototype));
            return _populations[prototype].SourceRevision;
        }

        /// <summary>Number of placement slots of one prototype, also the slots without a placement.</summary>
        internal int GetPlacementSlotCount(int prototype) => _populations[prototype].HighWater;

        /// <summary>
        /// Reads the world transform of one placement slot without a copy of the others. Worker threads can call it while the
        /// main thread waits for them.
        /// </summary>
        /// <returns>False when the slot has no placement.</returns>
        internal bool TryGetPlacement(int prototype, int slot, out Matrix4x4 transform)
        {
            Population population = _populations[prototype];
            bool active = population.Active[slot];
            transform = active ? population.Transforms[slot] : default;
            return active;
        }

        /// <summary>Copy the world transforms of the active placements of one prototype.</summary>
        /// <param name="transforms">Receives the transforms. The method clears the list first.</param>
        public void CopyPlacements(int prototype, List<Matrix4x4> transforms)
        {
            CheckDisposed();
            CheckCpuStorage();
            if ((uint)prototype >= (uint)_populations.Count) throw new System.ArgumentOutOfRangeException(nameof(prototype));
            transforms.Clear();
            Population population = _populations[prototype];
            for (int slot = 0; slot < population.HighWater; slot++)
            {
                if (population.Active[slot])
                {
                    transforms.Add(population.Transforms[slot]);
                }
            }
        }

        /// <summary>
        /// Gives the placement storage of one prototype without a copy, for jobs that end in the same call. Returns the
        /// number of slots. Only the active slots hold a placement.
        /// </summary>
        internal int GetPlacementStorage(int prototype, out LoogaArray<Matrix4x4> transforms, out bool[] active)
        {
            CheckDisposed();
            CheckCpuStorage();
            Population population = _populations[prototype];
            transforms = population.Transforms;
            active = population.Active;
            return population.HighWater;
        }

        internal bool IsDisposed => _disposed;

        /// <summary>World bounds of all placements of one prototype. False when the population has none.</summary>
        internal bool TryGetPopulationBounds(int prototype, out Bounds bounds)
        {
            bounds = default;
            if (_disposed || (uint)prototype >= (uint)_populations.Count) return false;

            Population population = _populations[prototype];
            if (!population.HasWorldBounds) return false;

            bounds = population.WorldBounds;
            return true;
        }

        internal InstancePrototype GetPrototype(int prototype)
        {
            CheckDisposed();
            return _populations[prototype].Prototype;
        }
    }
}
