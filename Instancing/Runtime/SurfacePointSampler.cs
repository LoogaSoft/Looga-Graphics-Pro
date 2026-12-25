using System.Collections.Generic;
using UnityEngine;

namespace LoogaSoft.Instancing
{
    /// <summary>
    /// Finds points on a mesh surface that can carry plants, in the space of the host. It does the steps of an Unreal
    /// PCG graph: Mesh Sampler (random points by area), Normal To Density (surface angle), World Raycast (free space
    /// below) and Self Pruning (spacing).
    /// </summary>
    internal sealed class SurfacePointSampler
    {
        /// <summary>One surface point.</summary>
        internal struct Point
        {
            internal Vector3 Position;
            internal Vector3 Normal;
            // Distance down to the next surface of the mesh or to the ground, in meters.
            internal float FreeSpace;
        }

        /// <summary>The filters of the points. Angles are from straight up, in degrees.</summary>
        internal struct Settings
        {
            internal int Seed;
            internal float Density;
            internal float Spacing;
            internal Vector2 Angle;
            internal Vector2 Height;
            internal float MinimumFreeSpace;
            // Height of the ground at the host, relative to its origin.
            internal float GroundHeight;
        }

        // Upper limit of the candidates of one mesh, so a wrong density cannot take minutes.
        private const int MaxCandidates = 200000;
        // The free space ray starts this far beside the surface, so it passes the bulge of a round branch.
        private const float RayOffset = 0.15f;
        // A surface nearer than this below the point is the surface of the point.
        private const float RayStart = 0.3f;
        private const float CellSize = 1f;

        private readonly IReadOnlyList<Vector3> _vertices;
        private readonly IReadOnlyList<int> _indices;
        private readonly Dictionary<Vector2Int, List<int>> _cells = new();

        /// <param name="vertices">Vertices in host space.</param>
        /// <param name="indices">Triangle list.</param>
        internal SurfacePointSampler(IReadOnlyList<Vector3> vertices, IReadOnlyList<int> indices)
        {
            _vertices = vertices;
            _indices = indices;
        }

        /// <summary>Finds the points. The same mesh and settings always give the same points.</summary>
        internal List<Point> Sample(in Settings settings)
        {
            var points = new List<Point>();
            // The summed area up to each triangle that has an accepted angle.
            var areas = new List<float>();
            var triangles = new List<int>();
            float total = 0f;
            for (int i = 0; i + 2 < _indices.Count; i += 3)
            {
                Vector3 a = _vertices[_indices[i]];
                Vector3 cross = Vector3.Cross(_vertices[_indices[i + 1]] - a, _vertices[_indices[i + 2]] - a);
                float area = cross.magnitude * 0.5f;
                if (area <= 0f) continue;

                float angle = Mathf.Acos(Mathf.Clamp(cross.y / (area * 2f), -1f, 1f)) * Mathf.Rad2Deg;
                if (angle < settings.Angle.x || angle > settings.Angle.y) continue;

                total += area;
                areas.Add(total);
                triangles.Add(i);
            }
            if (triangles.Count == 0 || settings.Density <= 0f) return points;

            BuildCells();
            int candidates = Mathf.Min(Mathf.RoundToInt(total * settings.Density), MaxCandidates);
            var random = new System.Random(settings.Seed);
            float spacing = Mathf.Max(settings.Spacing, 0.01f);
            var kept = new Dictionary<Vector3Int, List<Vector3>>();
            for (int i = 0; i < candidates; i++)
            {
                int found = areas.BinarySearch((float)(random.NextDouble() * total));
                int triangle = triangles[Mathf.Min(found < 0 ? ~found : found, triangles.Count - 1)];
                float u = Mathf.Sqrt((float)random.NextDouble());
                float v = (float)random.NextDouble();
                Vector3 a = _vertices[_indices[triangle]];
                Vector3 b = _vertices[_indices[triangle + 1]];
                Vector3 c = _vertices[_indices[triangle + 2]];
                Vector3 position = a * (1f - u) + b * (u * (1f - v)) + c * (u * v);
                float height = position.y - settings.GroundHeight;
                if (height < settings.Height.x || height > settings.Height.y) continue;
                if (IsNear(kept, position, spacing)) continue;

                Vector3 normal = Vector3.Cross(b - a, c - a).normalized;
                float space = Mathf.Min(FreeSpace(position, normal), height);
                if (space < settings.MinimumFreeSpace) continue;

                Vector3Int cell = Vector3Int.FloorToInt(position / spacing);
                if (!kept.TryGetValue(cell, out List<Vector3> list))
                {
                    list = new List<Vector3>();
                    kept.Add(cell, list);
                }
                list.Add(position);
                points.Add(new Point { Position = position, Normal = normal, FreeSpace = space });
            }
            return points;
        }

        private static bool IsNear(Dictionary<Vector3Int, List<Vector3>> kept, Vector3 position, float spacing)
        {
            Vector3Int center = Vector3Int.FloorToInt(position / spacing);
            for (int x = -1; x <= 1; x++)
            {
                for (int y = -1; y <= 1; y++)
                {
                    for (int z = -1; z <= 1; z++)
                    {
                        if (!kept.TryGetValue(center + new Vector3Int(x, y, z), out List<Vector3> list)) continue;

                        foreach (Vector3 other in list)
                        {
                            if ((other - position).sqrMagnitude < spacing * spacing) return true;
                        }
                    }
                }
            }
            return false;
        }

        #region Free space
        // Bins the triangles by the XZ cells that they touch, so a vertical ray tests only a few of them.
        private void BuildCells()
        {
            if (_cells.Count > 0) return;

            for (int i = 0; i + 2 < _indices.Count; i += 3)
            {
                Vector3 a = _vertices[_indices[i]];
                Vector3 b = _vertices[_indices[i + 1]];
                Vector3 c = _vertices[_indices[i + 2]];
                Vector3Int min = Vector3Int.FloorToInt(Vector3.Min(a, Vector3.Min(b, c)) / CellSize);
                Vector3Int max = Vector3Int.FloorToInt(Vector3.Max(a, Vector3.Max(b, c)) / CellSize);
                for (int x = min.x; x <= max.x; x++)
                {
                    for (int z = min.z; z <= max.z; z++)
                    {
                        var cell = new Vector2Int(x, z);
                        if (!_cells.TryGetValue(cell, out List<int> list))
                        {
                            list = new List<int>();
                            _cells.Add(cell, list);
                        }
                        list.Add(i);
                    }
                }
            }
        }

        private float FreeSpace(Vector3 position, Vector3 normal)
        {
            float x = position.x + normal.x * RayOffset;
            float z = position.z + normal.z * RayOffset;
            float space = float.PositiveInfinity;
            var cell = new Vector2Int(Mathf.FloorToInt(x / CellSize), Mathf.FloorToInt(z / CellSize));
            if (!_cells.TryGetValue(cell, out List<int> list)) return space;

            foreach (int i in list)
            {
                if (!TryHeight(_vertices[_indices[i]], _vertices[_indices[i + 1]], _vertices[_indices[i + 2]], x, z,
                        out float height))
                {
                    continue;
                }
                float distance = position.y - height;
                if (distance > RayStart && distance < space)
                {
                    space = distance;
                }
            }
            return space;
        }

        // The height of a triangle on a vertical line.
        private static bool TryHeight(Vector3 a, Vector3 b, Vector3 c, float x, float z, out float height)
        {
            height = 0f;
            float determinant = (b.z - c.z) * (a.x - c.x) + (c.x - b.x) * (a.z - c.z);
            if (Mathf.Abs(determinant) < 1e-9f) return false;

            float u = ((b.z - c.z) * (x - c.x) + (c.x - b.x) * (z - c.z)) / determinant;
            float v = ((c.z - a.z) * (x - c.x) + (a.x - c.x) * (z - c.z)) / determinant;
            if (u < 0f || v < 0f || u + v > 1f) return false;

            height = u * a.y + v * b.y + (1f - u - v) * c.y;
            return true;
        }
        #endregion
    }
}
