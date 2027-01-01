using System;
using System.Collections.Generic;
using LoogaSoft.Lighting;
using Unity.Burst;
using Unity.Collections;
using Unity.Jobs;
using Unity.Mathematics;
using UnityEngine;

namespace LoogaSoft.GlobalIllumination
{
    /// <summary>
    /// The terrains as coarse chunks: small chunks near the camera and large ones farther away. A terrain at its full
    /// resolution has hundreds of millions of triangles, which the graphics card cannot trace.
    /// </summary>
    internal sealed class GiTerrainSource : GiRaySceneBuilder.ISource, IDisposable
    {
        private const float FarSize = 128f;
        private const int NearPerFar = 4;
        private const float NearRange = 160f;
        private const float FarRange = 640f;
        // The cells of a chunk on one side: 2 m near and 8 m far.
        private const int Cells = 16;
        // A backdrop has no detail that the light near the camera needs.
        private const float LargestTerrain = 4096f;

        private readonly List<Terrain> _changed = new();
        private readonly Dictionary<Terrain, HashSet<Hash128>> _keys = new();
        private readonly Dictionary<Terrain, LoogaGiColors.Ground> _colors = new();
        private float _lowering;

        public GiTerrainSource()
        {
            TerrainCallbacks.heightmapChanged += OnHeightmapChanged;
            TerrainCallbacks.textureChanged += OnTextureChanged;
        }

        public void Dispose()
        {
            TerrainCallbacks.heightmapChanged -= OnHeightmapChanged;
            TerrainCallbacks.textureChanged -= OnTextureChanged;
        }

        public bool HasChanged()
        {
            return _changed.Count > 0 || _lowering != LoogaShadowGround.Lowering;
        }

        public void Gather(GiRaySceneBuilder builder)
        {
            foreach (Terrain terrain in _changed)
            {
                _colors.Remove(terrain);
                if (_keys.TryGetValue(terrain, out HashSet<Hash128> keys)) Forget(builder, keys);
            }
            _changed.Clear();
            if (_lowering != LoogaShadowGround.Lowering)
            {
                _lowering = LoogaShadowGround.Lowering;
                foreach (HashSet<Hash128> keys in _keys.Values) Forget(builder, keys);
            }

            foreach (Terrain terrain in Terrain.activeTerrains)
            {
                TerrainData data = terrain.terrainData;
                if (!data || data.size.x > LargestTerrain || data.size.z > LargestTerrain) continue;
                if ((builder.CullingMask & (1 << terrain.gameObject.layer)) == 0) continue;

                Vector3 local = builder.Center - terrain.GetPosition();
                int countX = Mathf.CeilToInt(data.size.x / FarSize);
                int countZ = Mathf.CeilToInt(data.size.z / FarSize);
                for (int z = 0; z < countZ; z++)
                for (int x = 0; x < countX; x++)
                {
                    float distance = Distance(local, x * FarSize, z * FarSize, FarSize);
                    if (distance > FarRange) continue;

                    if (distance > NearRange)
                    {
                        Want(builder, terrain, x * FarSize, z * FarSize, FarSize, distance);
                        continue;
                    }
                    const float nearSize = FarSize / NearPerFar;
                    for (int cell = 0; cell < NearPerFar * NearPerFar; cell++)
                    {
                        float nearX = x * FarSize + cell % NearPerFar * nearSize;
                        float nearZ = z * FarSize + cell / NearPerFar * nearSize;
                        Want(builder, terrain, nearX, nearZ, nearSize, Distance(local, nearX, nearZ, nearSize));
                    }
                }
            }
        }

        private static void Forget(GiRaySceneBuilder builder, HashSet<Hash128> keys)
        {
            foreach (Hash128 key in keys)
            {
                builder.Forget(key);
            }
            keys.Clear();
        }

        private static float Distance(Vector3 point, float x, float z, float size)
        {
            float dx = Mathf.Max(x - point.x, 0f, point.x - x - size);
            float dz = Mathf.Max(z - point.z, 0f, point.z - z - size);
            return Mathf.Sqrt(dx * dx + dz * dz);
        }

        private void Want(GiRaySceneBuilder builder, Terrain terrain, float x, float z, float size, float distance)
        {
            Vector3 extent = terrain.terrainData.size;
            if (x >= extent.x || z >= extent.z) return;

            ulong cell = (ulong)(uint)Mathf.RoundToInt(x) | (ulong)(uint)Mathf.RoundToInt(z) << 24 |
                (ulong)Mathf.RoundToInt(size) << 48;
            Hash128 key = GiKeys.Make(GiKeys.Kind.Terrain, GiKeys.Of(terrain), cell);
            if (!_keys.TryGetValue(terrain, out HashSet<Hash128> keys))
            {
                keys = new HashSet<Hash128>();
                _keys.Add(terrain, keys);
            }
            keys.Add(key);
            var transforms = new List<Matrix4x4> { Matrix4x4.Translate(terrain.GetPosition() + new Vector3(x, -_lowering, z)) };
            builder.Want(key, distance, transforms,
                (out GiProxyData data) => BuildChunk(builder.Materials, terrain, x, z, size, out data));
        }

        private GiRaySceneBuilder.BuildResult BuildChunk(GiMaterials materials, Terrain terrain, float x, float z, float size,
            out GiProxyData result)
        {
            result = null;
            if (!terrain || !terrain.terrainData) return GiRaySceneBuilder.BuildResult.Failed;

            TerrainData data = terrain.terrainData;
            Vector3 extent = data.size;
            int resolution = data.heightmapResolution - 1;
            int startX = Mathf.Clamp(Mathf.RoundToInt(x / extent.x * resolution), 0, resolution);
            int startZ = Mathf.Clamp(Mathf.RoundToInt(z / extent.z * resolution), 0, resolution);
            int endX = Mathf.Clamp(Mathf.RoundToInt((x + size) / extent.x * resolution), 0, resolution);
            int endZ = Mathf.Clamp(Mathf.RoundToInt((z + size) / extent.z * resolution), 0, resolution);
            if (endX <= startX || endZ <= startZ) return GiRaySceneBuilder.BuildResult.Failed;

            LoogaGiColors.Ground ground = GroundOf(terrain);
            Color fallback = default;
            bool waits = ground == null ? !TryGetLayerColor(materials, data, (x + size * 0.5f) / extent.x,
                (z + size * 0.5f) / extent.z, out fallback) : ground.Albedo == null;
            if (waits) return GiRaySceneBuilder.BuildResult.Waiting;

            var positions = new NativeArray<float3>((Cells + 1) * (Cells + 1), Allocator.Persistent,
                NativeArrayOptions.UninitializedMemory);
            for (int row = 0; row <= Cells; row++)
            for (int column = 0; column <= Cells; column++)
            {
                int sampleX = startX + (endX - startX) * column / Cells;
                int sampleZ = startZ + (endZ - startZ) * row / Cells;
                positions[row * (Cells + 1) + column] = new float3(sampleX * extent.x / resolution - x,
                    data.GetHeight(sampleX, sampleZ), sampleZ * extent.z / resolution - z);
            }

            bool hasHoles = data.holesTexture != null && data.holesResolution == resolution;
            bool[,] holes = hasHoles ? data.GetHoles(startX, startZ, endX - startX, endZ - startZ) : null;
            var albedo = new NativeArray<float4>(Cells * Cells, Allocator.Persistent, NativeArrayOptions.UninitializedMemory);
            for (int row = 0; row < Cells; row++)
            for (int column = 0; column < Cells; column++)
            {
                Color color = ground == null ? fallback : Sample(ground, (x + (column + 0.5f) * size / Cells) / extent.x,
                    (z + (row + 0.5f) * size / Cells) / extent.z);
                bool open = holes != null && IsHole(holes, column, row);
                albedo[row * Cells + column] = new float4(color.r, color.g, color.b, open ? 0f : 1f);
            }

            // A chunk that is all hole has no triangles. The builder then does not ask again.
            result = new GiProxyData();
            result.Finish(new ChunkJob
            {
                Corners = positions,
                Albedo = albedo,
                Positions = result.Positions,
                Indices = result.Indices,
                Colors = result.Colors
            }.Schedule());
            return GiRaySceneBuilder.BuildResult.Started;
        }

        // Two triangles for each cell that is not a hole.
        [BurstCompile]
        private struct ChunkJob : IJob
        {
            [ReadOnly, DeallocateOnJobCompletion] public NativeArray<float3> Corners;
            // The linear color of each cell. W is 0 for a hole.
            [ReadOnly, DeallocateOnJobCompletion] public NativeArray<float4> Albedo;
            public NativeList<float3> Positions;
            public NativeList<int> Indices;
            public NativeList<uint2> Colors;

            public void Execute()
            {
                Positions.AddRange(Corners);
                for (int cell = 0; cell < Albedo.Length; cell++)
                {
                    if (Albedo[cell].w == 0f) continue;

                    uint2 color = GiProxyData.Pack(Albedo[cell].xyz, false, 0f);
                    int first = cell / Cells * (Cells + 1) + cell % Cells;
                    Indices.Add(first);
                    Indices.Add(first + Cells + 1);
                    Indices.Add(first + 1);
                    Indices.Add(first + 1);
                    Indices.Add(first + Cells + 1);
                    Indices.Add(first + Cells + 2);
                    Colors.Add(color);
                    Colors.Add(color);
                }
            }
        }

        // A cell is open when half of its samples are holes. True in the hole map = solid.
        private static bool IsHole(bool[,] holes, int column, int row)
        {
            int height = holes.GetLength(0);
            int width = holes.GetLength(1);
            int open = 0;
            int count = 0;
            for (int z = height * row / Cells; z < height * (row + 1) / Cells; z++)
            for (int x = width * column / Cells; x < width * (column + 1) / Cells; x++)
            {
                open += holes[z, x] ? 0 : 1;
                count++;
            }
            return count > 0 && open * 2 >= count;
        }

        private LoogaGiColors.Ground GroundOf(Terrain terrain)
        {
            if (_colors.TryGetValue(terrain, out LoogaGiColors.Ground ground)) return ground;

            ground = LoogaGiColors.GroundColors?.Invoke(terrain);
            _colors.Add(terrain, ground);
            return ground;
        }

        private static Color Sample(LoogaGiColors.Ground ground, float u, float v)
        {
            int x = Mathf.Clamp((int)(u * ground.Width), 0, ground.Width - 1);
            int z = Mathf.Clamp((int)(v * ground.Height), 0, ground.Height - 1);
            return ground.Albedo[z * ground.Width + x];
        }

        // The mean layer color at one point. False while the graphics card reads a layer texture.
        private static bool TryGetLayerColor(GiMaterials materials, TerrainData data, float u, float v, out Color color)
        {
            color = new Color(0.2f, 0.2f, 0.2f);
            TerrainLayer[] layers = data.terrainLayers;
            if (layers.Length == 0 || data.alphamapLayers == 0) return true;

            int size = data.alphamapResolution;
            float[,,] weights = data.GetAlphamaps(Mathf.Clamp((int)(u * size), 0, size - 1),
                Mathf.Clamp((int)(v * size), 0, size - 1), 1, 1);
            bool ready = true;
            color = Color.clear;
            for (int layer = 0; layer < Mathf.Min(layers.Length, weights.GetLength(2)); layer++)
            {
                if (weights[0, 0, layer] < 0.01f || !layers[layer]) continue;

                ready &= materials.TryGetMean(layers[layer].diffuseTexture, out Color mean);
                color += mean * weights[0, 0, layer];
            }
            return ready;
        }

        private void OnHeightmapChanged(Terrain terrain, RectInt region, bool synched)
        {
            // The CPU heights are correct only after the synchronization.
            if (synched)
            {
                MarkChanged(terrain);
            }
        }

        private void OnTextureChanged(Terrain terrain, string textureName, RectInt region, bool synched)
        {
            MarkChanged(terrain);
        }

        private void MarkChanged(Terrain terrain)
        {
            if (terrain && !_changed.Contains(terrain))
            {
                _changed.Add(terrain);
            }
        }
    }
}
