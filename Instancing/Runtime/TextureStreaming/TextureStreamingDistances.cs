using System.Collections.Generic;
using UnityEngine;

namespace LoogaSoft.Instancing
{
    /// <summary>
    /// Nearest distance from a point to the placements of one prototype of an instance renderer, for texture streaming.
    /// </summary>
    /// <remarks>
    /// Sources, finest first: CPU placements (cells of instance bounds, rebuilt when the placement revision changes),
    /// the world cells of the renderer's source (GPU resident renderers), the bounds of the whole population.
    /// Distances use all directions, not the view frustum, so a camera turn does not need new mips (as Unreal).
    /// </remarks>
    internal static class TextureStreamingDistances
    {
        // Placements in one cell share one box. Small cells keep the nearest distance close to the real one.
        private const float CellSize = 16f;

        internal readonly struct Placements
        {
            // Box corners: plain arrays, so the distance loop needs no native calls.
            internal readonly Vector3[] Minimums;
            internal readonly Vector3[] Maximums;
            internal readonly float MinScale;
            internal readonly float MaxScale;
            internal readonly bool Exact;

            internal Placements(IReadOnlyList<Bounds> boxes, float minScale, float maxScale, bool exact)
            {
                Minimums = new Vector3[boxes.Count];
                Maximums = new Vector3[boxes.Count];
                for (int i = 0; i < boxes.Count; i++)
                {
                    Minimums[i] = boxes[i].min;
                    Maximums[i] = boxes[i].max;
                }
                MinScale = minScale;
                MaxScale = maxScale;
                Exact = exact;
            }

            internal bool IsEmpty => Minimums == null || Minimums.Length == 0;
        }

        private sealed class CpuEntry
        {
            internal uint Revision;
            internal Placements Placements;
        }

        private static readonly Dictionary<(InstanceRenderer, int), CpuEntry> CpuCache = new();
        private sealed class CellEntry
        {
            internal long Revision;
            internal Dictionary<InstancePrototypeId, Placements> ByPrototype;
        }

        private static readonly Dictionary<string, CellEntry> CellCache = new();
        // The boxes of each prototype while WorldCells rebuilds a source (main thread).
        private static readonly Dictionary<InstancePrototypeId, List<Bounds>> ScratchLists = new();
        private static readonly List<Matrix4x4> Transforms = new();
        private static readonly Unity.Profiling.ProfilerMarker PlacementRebuildMarker = new("Looga.Texture Streaming Placement Rebuild");
        private static readonly List<InstanceWorldSourceCellRecord> Records = new();
        private static readonly Bounds Everywhere = new(Vector3.zero, Vector3.one * 1e9f);
        // The registry builds an id from a signature string: one id for each prototype object.
        private static readonly Dictionary<InstancePrototype, InstancePrototypeId> Ids = new();

        /// <summary>Placement grids built since the domain load (CPU placements that changed).</summary>
        internal static int PlacementRebuilds { get; private set; }
        /// <summary>World cell sets read since the domain load (sources that committed new cells).</summary>
        internal static int CellRebuilds { get; private set; }

        /// <summary>Gets the placement boxes of one prototype of a renderer. Empty when the renderer has none.</summary>
        internal static Placements Get(InstanceRenderer renderer, int prototype, InstancePrototype source,
            float assumedMaxScale)
        {
            if (renderer.HasCpuPlacements)
            {
                uint revision = renderer.GetPlacementRevision(prototype);
                if (!CpuCache.TryGetValue((renderer, prototype), out CpuEntry entry) || entry.Revision != revision)
                {
                    using var rebuild = PlacementRebuildMarker.Auto();
                    entry = new CpuEntry { Revision = revision, Placements = BuildCpu(renderer, prototype, source) };
                    PlacementRebuilds++;
                    CpuCache[(renderer, prototype)] = entry;
                }
                return entry.Placements;
            }

            if (renderer.GetResidentCount(prototype) == 0) return default;

            if (!Ids.TryGetValue(source, out InstancePrototypeId id))
            {
                id = InstancePrototypeRegistry.GetId(source);
                Ids[source] = id;
            }
            if (WorldCells(renderer.WorldSourceId, id, assumedMaxScale, out Placements cells)) return cells;

            // Resident instances at an unknown place: the whole world, so the textures keep their finest mip.
            return new Placements(new[] { renderer.TryGetPopulationBounds(prototype, out Bounds bounds) ? bounds : Everywhere },
                0f, assumedMaxScale, false);
        }

        /// <summary>Nearest distance from a point to the boxes. Zero inside a box.</summary>
        internal static float Nearest(in Placements placements, Vector3 point)
        {
            float best = float.MaxValue;
            Vector3[] minimums = placements.Minimums, maximums = placements.Maximums;
            for (int i = 0; i < minimums.Length; i++)
            {
                Vector3 min = minimums[i], max = maximums[i];
                float dx = point.x < min.x ? min.x - point.x : point.x > max.x ? point.x - max.x : 0f;
                float dy = point.y < min.y ? min.y - point.y : point.y > max.y ? point.y - max.y : 0f;
                float dz = point.z < min.z ? min.z - point.z : point.z > max.z ? point.z - max.z : 0f;
                float squared = dx * dx + dy * dy + dz * dz;
                if (squared < best) best = squared;
            }
            return Mathf.Sqrt(best);
        }

        /// <summary>
        /// Smallest possible distance from a point to an instance, divided by its scale. World cells hold instances by
        /// their origin, so the size of the prototype counts too.
        /// </summary>
        internal static float NearestAtScaleOne(in Placements placements, Vector3 point, Bounds local)
        {
            float distance = Nearest(placements, point) / Mathf.Max(placements.MaxScale, 0.0001f);
            return placements.Exact ? distance : Mathf.Max(0f, distance - local.center.magnitude - local.extents.magnitude);
        }

        /// <summary>Forgets cached placements of renderers that no longer exist.</summary>
        internal static void Prune(HashSet<InstanceRenderer> alive)
        {
            var stale = new List<(InstanceRenderer, int)>();
            foreach (var key in CpuCache.Keys)
            {
                if (!alive.Contains(key.Item1)) stale.Add(key);
            }
            foreach (var key in stale) CpuCache.Remove(key);
        }

        internal static void Clear()
        {
            CpuCache.Clear();
            CellCache.Clear();
            Ids.Clear();
            PlacementRebuilds = 0;
            CellRebuilds = 0;
        }

        private static Placements BuildCpu(InstanceRenderer renderer, int prototype, InstancePrototype source)
        {
            renderer.CopyPlacements(prototype, Transforms);
            if (Transforms.Count == 0) return default;

            var cells = new Dictionary<(int, int, int), Bounds>();
            float minScale = float.MaxValue, maxScale = 0f;
            Bounds local = source.LocalBounds;
            foreach (Matrix4x4 transform in Transforms)
            {
                Bounds world = TransformBounds(transform, local);
                Vector3 c = world.center;
                var key = (Mathf.FloorToInt(c.x / CellSize), Mathf.FloorToInt(c.y / CellSize), Mathf.FloorToInt(c.z / CellSize));
                if (cells.TryGetValue(key, out Bounds cell))
                {
                    cell.Encapsulate(world);
                    cells[key] = cell;
                }
                else
                {
                    cells.Add(key, world);
                }
                Vector3 scale = transform.lossyScale;
                float largest = Mathf.Max(Mathf.Max(Mathf.Abs(scale.x), Mathf.Abs(scale.y)), Mathf.Abs(scale.z));
                float smallest = Mathf.Min(Mathf.Min(Mathf.Abs(scale.x), Mathf.Abs(scale.y)), Mathf.Abs(scale.z));
                if (largest > maxScale) maxScale = largest;
                if (smallest < minScale) minScale = smallest;
            }
            return new Placements(new List<Bounds>(cells.Values), minScale, maxScale, true);
        }

        // The world cells of one source and prototype, rebuilt when any world cell changes.
        private static bool WorldCells(string sourceId, InstancePrototypeId prototype, float assumedMaxScale,
            out Placements placements)
        {
            placements = default;
            if (string.IsNullOrEmpty(sourceId)) return false;
            // A source's revision changes only when that source's cells change, so other sources keep their cells.
            long revision = InstanceWorldCells.GetSourceRevision(sourceId);
            if (revision == 0) return false;
            if (!CellCache.TryGetValue(sourceId, out CellEntry cached) || cached.Revision != revision)
            {
                CellRebuilds++;
                // The lists stay between rebuilds: a streamed source rebuilds each time a cell loads or unloads.
                Dictionary<InstancePrototypeId, List<Bounds>> lists = ScratchLists;
                foreach (List<Bounds> list in lists.Values) list.Clear();
                // CopySource appends. Without the clear, each rebuild added all earlier records again: the boxes and
                // the distance work grew for the whole editor session.
                Records.Clear();
                InstanceWorldCells.CopySource(sourceId, Records);
                foreach (InstanceWorldSourceCellRecord record in Records)
                {
                    if (record.InstanceCount <= 0) continue;
                    if (!lists.TryGetValue(record.Prototype, out List<Bounds> list))
                    {
                        lists[record.Prototype] = list = new List<Bounds>();
                    }
                    list.Add(InstanceWorldCells.GetBounds(record.Cell));
                }
                if (cached == null)
                {
                    cached = new CellEntry { ByPrototype = new Dictionary<InstancePrototypeId, Placements>(lists.Count) };
                    CellCache[sourceId] = cached;
                }
                cached.Revision = revision;
                cached.ByPrototype.Clear();
                foreach (var pair in lists)
                {
                    if (pair.Value.Count == 0) continue;
                    cached.ByPrototype.Add(pair.Key, new Placements(pair.Value, 0f, assumedMaxScale, false));
                }
            }
            return cached.ByPrototype.TryGetValue(prototype, out placements) && !placements.IsEmpty;
        }

        private static Bounds TransformBounds(Matrix4x4 matrix, Bounds bounds)
        {
            Vector3 center = matrix.MultiplyPoint3x4(bounds.center);
            Vector3 extents = bounds.extents;
            var world = new Vector3(
                Mathf.Abs(matrix.m00) * extents.x + Mathf.Abs(matrix.m01) * extents.y + Mathf.Abs(matrix.m02) * extents.z,
                Mathf.Abs(matrix.m10) * extents.x + Mathf.Abs(matrix.m11) * extents.y + Mathf.Abs(matrix.m12) * extents.z,
                Mathf.Abs(matrix.m20) * extents.x + Mathf.Abs(matrix.m21) * extents.y + Mathf.Abs(matrix.m22) * extents.z);
            return new Bounds(center, world * 2f);
        }
    }
}
