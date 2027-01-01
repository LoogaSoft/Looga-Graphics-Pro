using System;
using System.Collections.Generic;
using LoogaSoft.Lighting;
using Unity.Mathematics;
using UnityEngine;
using UnityEngine.Rendering;

namespace LoogaSoft.SunRays
{
    /// <summary>
    /// The terrains in the ray data: squares of triangles that get coarser with the distance. A coarse corner takes the lowest
    /// height around it, so the ground never shades itself where it is flat.
    /// </summary>
    internal sealed class SunRayGround : IDisposable
    {
        private const float Range = 2000f;
        private const float SquareSize = 128f;
        // A near square is four by four small ones.
        private const float SmallSquareDistance = 60f;
        private const int SmallSquares = 4;
        // A larger terrain is background without a shadow on the play area.
        private const float LargestTerrain = 4096f;
        private const double MillisecondsPerFrame = 1.0;
        // Nothing is there yet, so a fast start is more important than the time of a frame.
        private const double FirstMillisecondsPerFrame = 5.0;

        private struct Key : IEquatable<Key>
        {
            public Terrain Terrain;
            public int X;
            public int Z;
            public int Cells;
            public int Step;

            public bool Equals(Key other)
            {
                return ReferenceEquals(Terrain, other.Terrain) && X == other.X && Z == other.Z && Cells == other.Cells && Step == other.Step;
            }

            public override bool Equals(object other) => other is Key key && Equals(key);

            public override int GetHashCode() => HashCode.Combine(Terrain.GetHashCode(), X, Z, Cells, Step);
        }

        private sealed class Square
        {
            public Key Key;
            public Vector3 Position;
            public SunRayMesh Shown;
            public SunRayMesh Next;
            public int Handle;
            public bool HasHandle;
            // The heights changed, or the square is new.
            public bool NeedsMesh = true;
            public int LastUse;
        }

        private readonly SunRayMeshQueue _queue;
        private readonly Dictionary<Key, Square> _squares = new();
        private readonly List<Square> _wanted = new();
        private readonly List<Square> _unused = new();
        private int _search;
        private int _nextRead;
        private float _lowering;
        private bool _hasChanged;

        public SunRayGround(SunRayMeshQueue queue)
        {
            _queue = queue;
            TerrainCallbacks.heightmapChanged += OnHeightsChanged;
            TerrainCallbacks.textureChanged += OnTextureChanged;
        }

        /// <summary>True when heights, holes or the lowering of the ground changed after the last search.</summary>
        public bool HasChanged => _hasChanged || _lowering != LoogaShadowGround.Lowering;

        public long TriangleCount { get; private set; }

        /// <summary>Lists the squares around a place.</summary>
        public void Find(Vector3 place)
        {
            _hasChanged = false;
            _lowering = LoogaShadowGround.Lowering;
            _search++;
            _wanted.Clear();
            _nextRead = 0;
            foreach (Terrain terrain in Terrain.activeTerrains)
            {
                TerrainData data = terrain.terrainData;
                if (!data || terrain.shadowCastingMode == ShadowCastingMode.Off || data.size.x > LargestTerrain) continue;

                FindSquares(terrain, data, place);
            }
        }

        /// <summary>
        /// Reads the heights of a few squares. True while a square of the last search has no mesh. isFirst: there is no ray data yet.
        /// </summary>
        public bool UpdateMeshes(bool isFirst)
        {
            double end = Time.realtimeSinceStartupAsDouble + (isFirst ? FirstMillisecondsPerFrame : MillisecondsPerFrame) * 0.001;
            for (; _nextRead < _wanted.Count && Time.realtimeSinceStartupAsDouble < end; _nextRead++)
            {
                Square square = _wanted[_nextRead];
                if (!square.NeedsMesh) continue;

                square.NeedsMesh = false;
                if (square.Next != null) _queue.Release(square.Next);
                square.Next = StartMesh(square.Key);
                if (square.Next != null) _queue.Add(square.Next);
            }
            if (_nextRead < _wanted.Count) return true;

            foreach (Square square in _wanted)
            {
                if (square.Next is { IsPending: true }) return true;
            }
            return false;
        }

        /// <summary>Puts the squares of the last search into the world.</summary>
        public void Commit(RayTracingAccelerationStructure world)
        {
            TriangleCount = 0;
            foreach (Square square in _wanted)
            {
                if (square.Next is { IsPending: false })
                {
                    RemoveInstance(world, square);
                    if (square.Shown != null) _queue.Release(square.Shown);
                    square.Shown = square.Next;
                    square.Next = null;
                }
                if (square.Shown is not { IsReady: true }) continue;

                TriangleCount += square.Shown.Triangles;
                if (square.HasHandle) continue;

                square.HasHandle = true;
                square.Handle = world.AddInstance(_queue.Configure(square.Shown.Mesh, 0, true), Matrix4x4.Translate(square.Position));
            }
            foreach (Square square in _squares.Values)
            {
                if (square.LastUse != _search) _unused.Add(square);
            }
            foreach (Square square in _unused)
            {
                RemoveInstance(world, square);
                Release(square);
                _squares.Remove(square.Key);
            }
            _unused.Clear();
        }

        public void Dispose()
        {
            TerrainCallbacks.heightmapChanged -= OnHeightsChanged;
            TerrainCallbacks.textureChanged -= OnTextureChanged;
            foreach (Square square in _squares.Values) Release(square);
            _squares.Clear();
            _wanted.Clear();
        }

        private static void RemoveInstance(RayTracingAccelerationStructure world, Square square)
        {
            if (square.HasHandle) world.RemoveInstance(square.Handle);
            square.HasHandle = false;
        }

        private void Release(Square square)
        {
            if (square.Shown != null) _queue.Release(square.Shown);
            if (square.Next != null) _queue.Release(square.Next);
        }

        private void FindSquares(Terrain terrain, TerrainData data, Vector3 place)
        {
            Vector3 position = terrain.GetPosition() + Vector3.down * _lowering;
            float spacing = data.size.x / (data.heightmapResolution - 1);
            for (float tileZ = 0f; tileZ < data.size.z; tileZ += SquareSize)
            for (float tileX = 0f; tileX < data.size.x; tileX += SquareSize)
            {
                float distance = DistanceTo(place - position, tileX, tileZ, SquareSize);
                if (distance > Range) continue;

                int parts = distance > SmallSquareDistance ? 1 : SmallSquares;
                float size = SquareSize / parts;
                for (int part = 0; part < parts * parts; part++)
                {
                    float x = tileX + part % parts * size;
                    float z = tileZ + part / parts * size;
                    var key = new Key
                    {
                        Terrain = terrain,
                        X = Mathf.RoundToInt(x / spacing),
                        Z = Mathf.RoundToInt(z / spacing),
                        Cells = Mathf.RoundToInt(size / spacing),
                        Step = Mathf.Max(1, Mathf.RoundToInt(StepAt(DistanceTo(place - position, x, z, size)) / spacing))
                    };
                    if (!_squares.TryGetValue(key, out Square square))
                    {
                        square = new Square { Key = key };
                        _squares.Add(key, square);
                    }
                    if (square.Position != position && square.Shown != null) square.NeedsMesh = true;
                    square.Position = position;
                    square.LastUse = _search;
                    _wanted.Add(square);
                }
            }
        }

        // The size of a triangle, in meters.
        private static float StepAt(float distance)
        {
            if (distance < 40f) return 0.5f;
            if (distance < 150f) return 1f;

            return distance < 600f ? 4f : 16f;
        }

        private static float DistanceTo(Vector3 local, float x, float z, float size)
        {
            float besideX = Mathf.Max(x - local.x, 0f, local.x - x - size);
            float besideZ = Mathf.Max(z - local.z, 0f, local.z - z - size);
            return Mathf.Sqrt(besideX * besideX + besideZ * besideZ);
        }

        private static SunRayMesh StartMesh(Key key)
        {
            TerrainData data = key.Terrain ? key.Terrain.terrainData : null;
            if (!data) return null;

            int last = data.heightmapResolution - 1;
            int reach = key.Step > 1 ? key.Step : 0;
            int fromX = Mathf.Max(0, key.X - reach);
            int fromZ = Mathf.Max(0, key.Z - reach);
            int toX = Mathf.Min(last, key.X + key.Cells + key.Step + reach);
            int toZ = Mathf.Min(last, key.Z + key.Cells + key.Step + reach);
            if (toX <= fromX || toZ <= fromZ) return null;

            float[,] heights = data.GetHeights(fromX, fromZ, toX - fromX + 1, toZ - fromZ + 1);
            // One value for each cell. True = there is ground.
            bool[,] ground = data.holesResolution == last && data.holesTexture
                ? data.GetHoles(fromX, fromZ, toX - fromX, toZ - fromZ)
                : null;
            var origin = new int2(fromX, fromZ);
            var scale = new float3(data.size.x / last, data.size.y, data.size.z / last);
            return new SunRayMesh { Work = () => MakeSquare(key, heights, ground, origin, last, scale) };
        }

        // Runs on a background thread.
        private static SunRayTriangles MakeSquare(Key key, float[,] heights, bool[,] ground, int2 origin, int last, float3 scale)
        {
            SunRayTriangles result = SunRayTriangles.Create();
            int side = Math.Max(1, key.Cells / key.Step);
            result.Minimum = float.MaxValue;
            result.Maximum = float.MinValue;
            for (int row = 0; row <= side; row++)
            for (int column = 0; column <= side; column++)
            {
                int x = Math.Min(key.X + column * key.Step, last);
                int z = Math.Min(key.Z + row * key.Step, last);
                float3 position = new float3(x, LowestAround(heights, x - origin.x, z - origin.y, key.Step), z) * scale;
                result.Minimum = math.min(result.Minimum, position);
                result.Maximum = math.max(result.Maximum, position);
                result.Positions.Add(position);
            }
            for (int row = 0; row < side; row++)
            for (int column = 0; column < side; column++)
            {
                int x = key.X + column * key.Step;
                int z = key.Z + row * key.Step;
                if (x >= last || z >= last) continue;

                int middleX = Math.Min(x + key.Step / 2, last - 1) - origin.x;
                int middleZ = Math.Min(z + key.Step / 2, last - 1) - origin.y;
                if (ground != null && !ground[middleZ, middleX]) continue;

                int corner = row * (side + 1) + column;
                result.Corners.Add(corner);
                result.Corners.Add(corner + side + 1);
                result.Corners.Add(corner + side + 2);
                result.Corners.Add(corner);
                result.Corners.Add(corner + side + 2);
                result.Corners.Add(corner + 1);
            }
            return result;
        }

        private static float LowestAround(float[,] heights, int x, int z, int step)
        {
            if (step <= 1) return heights[z, x];

            float lowest = float.MaxValue;
            int skip = Math.Max(1, step / 4);
            int lastZ = heights.GetLength(0) - 1;
            int lastX = heights.GetLength(1) - 1;
            for (int offsetZ = -step; offsetZ <= step; offsetZ += skip)
            for (int offsetX = -step; offsetX <= step; offsetX += skip)
            {
                lowest = Math.Min(lowest, heights[math.clamp(z + offsetZ, 0, lastZ), math.clamp(x + offsetX, 0, lastX)]);
            }
            return lowest;
        }

        #region Changes
        private void OnHeightsChanged(Terrain terrain, RectInt region, bool synched)
        {
            // The heights on the CPU follow the ones on the GPU later, with a second call.
            if (synched) MarkChanged(terrain, region);
        }

        private void OnTextureChanged(Terrain terrain, string textureName, RectInt region, bool synched)
        {
            if (synched && textureName == TerrainData.HolesTextureName) MarkChanged(terrain, region);
        }

        private void MarkChanged(Terrain terrain, RectInt region)
        {
            foreach (Square square in _squares.Values)
            {
                Key key = square.Key;
                // Other terrains can share the terrain data.
                if (!key.Terrain || key.Terrain.terrainData != terrain.terrainData) continue;
                if (region.xMax < key.X - key.Step || region.xMin > key.X + key.Cells + key.Step) continue;
                if (region.yMax < key.Z - key.Step || region.yMin > key.Z + key.Cells + key.Step) continue;

                square.NeedsMesh = true;
                _hasChanged = true;
            }
        }
        #endregion
    }
}
