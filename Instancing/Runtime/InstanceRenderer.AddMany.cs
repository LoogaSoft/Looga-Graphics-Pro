using System;
using System.Collections.Generic;
using System.Threading.Tasks;
using UnityEngine;

namespace LoogaSoft.Instancing
{
    // The batch form of Add. It gives the same data as one Add call for each instance.
    public sealed partial class InstanceRenderer
    {
        // The values of a new instance that come only from its transform.
        private struct AddedInstance
        {
            internal Bounds Bounds;
            internal float Reach;
            internal bool Mirrored;
            internal bool Finite;
            internal InstanceWorldCellId Cell;
        }

        /// <summary>
        /// Adds many instances of one prototype. The result is the same as one Add call for each instance, but a large
        /// batch is many times faster. The method checks all values before the first change.
        /// </summary>
        /// <param name="appearances">The material data of each instance, or null.</param>
        /// <param name="handles">Receives the handles in the order of the transforms.</param>
        public void Add(int prototype, Matrix4x4[] transforms, InstanceAppearance[] appearances,
            List<InstanceHandle> handles)
        {
            CheckDisposed();
            CheckCpuStorage();
            if (transforms == null) throw new ArgumentNullException(nameof(transforms));
            if (handles == null) throw new ArgumentNullException(nameof(handles));
            if (appearances != null && appearances.Length != transforms.Length)
            {
                throw new ArgumentException("Give one appearance for each transform.", nameof(appearances));
            }
            if (prototype < 0 || prototype >= _populations.Count)
            {
                throw new ArgumentOutOfRangeException(nameof(prototype));
            }
            if (transforms.Length == 0) return;

            Population population = _populations[prototype];
            population.ValidateAppearances(appearances);
            AddedInstance[] added = Measure(population.Prototype.Bounds, transforms);

            population.Reserve(transforms.Length);
            handles.Capacity = Math.Max(handles.Capacity, handles.Count + transforms.Length);
            // An empty renderer takes the cell size now. Else RefreshWorldCells counts each instance again.
            if (InstanceCount == 0 && _worldCellCounts.Count == 0)
            {
                _worldCellSize = InstanceWorldCells.GetCellSize(_worldContentKind);
            }
            bool counted = _worldCellSize == InstanceWorldCells.GetCellSize(_worldContentKind);
            int sameCell = 0;
            var slots = new List<int>(transforms.Length);
            for (int index = 0; index < transforms.Length; index++)
            {
                AddedInstance instance = added[index];
                int slot = population.Free.Count > 0 ? population.Free.Pop() : population.HighWater++;
                population.Active[slot] = true;
                population.Visible[slot] = true;
                if (population.Generations[slot] == 0)
                {
                    population.Generations[slot] = 1;
                }
                population.InitializeSlot(slot, transforms[index]);
                population.HasMirrored |= instance.Mirrored;
                population.Dirty.Add(slot);
                population.ResidentCount++;
                population.SourceRevision++;
                IncludeBounds(population, instance.Bounds, instance.Reach);
                if (population.StaticCaster)
                {
                    IncludeStaticCasterBounds(population, instance.Bounds, instance.Bounds.extents.magnitude);
                }
                InstanceCount++;
                if (appearances != null) population.SetAppearance(slot, appearances[index]);
                slots.Add(slot);
                handles.Add(new InstanceHandle(_owner, prototype, slot, population.Generations[slot]));

                // Instances near each other are usually next to each other, so one change counts many of them.
                sameCell++;
                if (index + 1 < transforms.Length && added[index + 1].Cell.Equals(instance.Cell)) continue;

                if (counted) ChangeWorldCellCount(prototype, instance.Cell, sameCell);
                sameCell = 0;
            }
            _worldCellsDirty = true;
            AddVirtualGeometry(population, slots);
        }

        /// <summary>Makes space for instances of one prototype that several Add calls bring.</summary>
        internal void Reserve(int prototype, int added)
        {
            CheckDisposed();
            CheckCpuStorage();
            _populations[prototype].Reserve(added);
        }

        private AddedInstance[] Measure(Bounds local, Matrix4x4[] transforms)
        {
            var added = new AddedInstance[transforms.Length];
            InstanceWorldContentKind kind = _worldContentKind;
            ForEachBlock(transforms.Length, (first, end) =>
            {
                for (int index = first; index < end; index++)
                {
                    Matrix4x4 transform = transforms[index];
                    if (!IsFinite(transform)) continue;

                    Bounds bounds = InstancePrototype.TransformBounds(local, transform);
                    added[index] = new AddedInstance
                    {
                        Bounds = bounds,
                        Reach = Reach(bounds, transform),
                        Mirrored = transform.determinant < 0,
                        Finite = true,
                        Cell = InstanceWorldCells.GetCell(Position(transform), kind)
                    };
                }
            });
            foreach (AddedInstance instance in added)
            {
                if (!instance.Finite) throw new ArgumentException("Instance transforms must contain finite values.");
            }
            return added;
        }

        private static bool IsFinite(in Matrix4x4 matrix)
        {
            return float.IsFinite(matrix.m00) && float.IsFinite(matrix.m01) && float.IsFinite(matrix.m02) &&
                float.IsFinite(matrix.m03) && float.IsFinite(matrix.m10) && float.IsFinite(matrix.m11) &&
                float.IsFinite(matrix.m12) && float.IsFinite(matrix.m13) && float.IsFinite(matrix.m20) &&
                float.IsFinite(matrix.m21) && float.IsFinite(matrix.m22) && float.IsFinite(matrix.m23) &&
                float.IsFinite(matrix.m30) && float.IsFinite(matrix.m31) && float.IsFinite(matrix.m32) &&
                float.IsFinite(matrix.m33);
        }

        // Runs the action for blocks of the range [0, count) on all processor cores. The action must not use Unity
        // objects. A small range runs on the calling thread.
        internal static void ForEachBlock(int count, Action<int, int> action)
        {
            const int block = 2048;
            if (count <= block)
            {
                action(0, count);
                return;
            }
            Parallel.For(0, (count + block - 1) / block, index =>
                action(index * block, Math.Min(count, (index + 1) * block)));
        }

        private sealed partial class Population
        {
            // Grows the storage to the capacity that single Add calls would give.
            internal void Reserve(int added)
            {
                int needed = HighWater + Math.Max(0, added - Free.Count);
                int size = 0;
                int capacity = Capacity;
                while (capacity < needed)
                {
                    size = capacity + 1;
                    capacity = CapacityFor(size);
                }
                EnsureCapacity(size);
            }

            // ValidateAppearance depends only on which values are set, so one check for each such combination is enough.
            internal void ValidateAppearances(InstanceAppearance[] values)
            {
                if (values == null) return;

                int valid = 0;
                foreach (InstanceAppearance value in values)
                {
                    int combination = 1 << ((value.Tint != Color.white ? 1 : 0) |
                        (value.LightmapColor != Color.white ? 2 : 0) | (value.Custom != Vector4.zero ? 4 : 0) |
                        (value.Equals(InstanceAppearance.Default) ? 8 : 0));
                    if ((valid & combination) != 0) continue;

                    ValidateAppearance(value);
                    valid |= combination;
                }
            }
        }
    }
}
