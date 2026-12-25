using System;
using System.Collections.Generic;
using UnityEngine;

namespace LoogaSoft.VirtualGeometry
{
    /// <summary>
    /// Small boxes around the geometry of each material slot of a large mesh. A camera inside the box of a tree is not near
    /// all its materials, so the texture streaming measures these boxes.
    /// </summary>
    public sealed class VgPartBoxes
    {
        /// <summary>The most boxes of a mesh (LoogaVgNearest.compute VG_NEAREST_BOXES).</summary>
        public const int MaximumBoxes = 2048;

        // The boxes of a slot come from a grid with this many cells on the longest axis.
        private const int Cells = 4;
        // The box of a smaller mesh is precise enough (half the diagonal in meters).
        private const float MinimumRadius = 1.5f;

        /// <summary>The boxes in object space with their material slots.</summary>
        public (int Material, Bounds Box)[] Boxes { get; }

        private VgPartBoxes((int, Bounds)[] boxes)
        {
            Boxes = boxes;
        }

        /// <summary>
        /// Creates the boxes from the level 0 clusters (the source surface). Null for a small mesh, an assembly, and a mesh
        /// with a slot that has no level 0 cluster.
        /// </summary>
        public static VgPartBoxes Create(VgMeshData data)
        {
            int slots = data.MaterialCount;
            if (data.Assembly != null || slots < 1 || slots > VgMeshData.MaximumMaterials ||
                data.Bounds.extents.magnitude < MinimumRadius) return null;

            var minimum = new Vector3[slots];
            var maximum = new Vector3[slots];
            Array.Fill(minimum, Vector3.positiveInfinity);
            Array.Fill(maximum, Vector3.negativeInfinity);
            VgCluster[] clusters = data.Clusters;
            for (int index = 0; index < clusters.Length; index++)
            {
                ref readonly VgCluster cluster = ref clusters[index];
                if (cluster.LevelIndex != 0) continue;

                for (int slot = 0; slot < slots; slot++)
                {
                    if ((cluster.MaterialMask >> slot & 1u) == 0u) continue;

                    minimum[slot] = Vector3.Min(minimum[slot], cluster.BoxCenter - cluster.BoxExtent);
                    maximum[slot] = Vector3.Max(maximum[slot], cluster.BoxCenter + cluster.BoxExtent);
                }
            }

            var perCell = new float[slots];
            for (int slot = 0; slot < slots; slot++)
            {
                Vector3 size = maximum[slot] - minimum[slot];
                if (!(size.x >= 0f)) return null;

                perCell[slot] = Cells / Mathf.Max(Mathf.Max(size.x, Mathf.Max(size.y, size.z)), 1e-4f);
            }

            var cells = new Dictionary<int, Bounds>();
            for (int index = 0; index < clusters.Length; index++)
            {
                ref readonly VgCluster cluster = ref clusters[index];
                if (cluster.LevelIndex != 0) continue;

                var box = new Bounds(cluster.BoxCenter, cluster.BoxExtent * 2f);
                for (int slot = 0; slot < slots; slot++)
                {
                    if ((cluster.MaterialMask >> slot & 1u) == 0u) continue;

                    Vector3 cell = (cluster.BoxCenter - minimum[slot]) * perCell[slot];
                    int key = ((slot * Cells + Cell(cell.x)) * Cells + Cell(cell.y)) * Cells + Cell(cell.z);
                    if (cells.TryGetValue(key, out Bounds bounds))
                    {
                        bounds.Encapsulate(box);
                        cells[key] = bounds;
                    }
                    else
                    {
                        cells.Add(key, box);
                    }
                }
            }

            var boxes = new (int, Bounds)[cells.Count];
            int count = 0;
            foreach ((int key, Bounds bounds) in cells)
            {
                boxes[count++] = (key / (Cells * Cells * Cells), bounds);
            }
            return new VgPartBoxes(boxes);
        }

        private static int Cell(float position)
        {
            return Mathf.Clamp((int)position, 0, Cells - 1);
        }
    }
}
