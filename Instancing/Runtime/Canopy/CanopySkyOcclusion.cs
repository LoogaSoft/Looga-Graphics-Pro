using System;
using System.Collections.Generic;
using Unity.Collections;
using Unity.Mathematics;
using UnityEngine;
using UnityEngine.Experimental.Rendering;
using UnityEngine.Profiling;
using UnityEngine.Rendering;

namespace LoogaSoft.Instancing
{
    /// <summary>
    /// Canopy sky occlusion: the share of the sky that a point under or inside tree crowns sees. Looga lit shaders
    /// multiply their sky ambient by it (LoogaSkyVisibility.hlsl, with the cave volume by min). This is the role of
    /// sky occlusion by distance field AO or Lumen in Unreal. Foliage is a partly transparent medium, as Lumen traces
    /// two-sided foliage. The field reads the placements of all Looga instance renderers, so every source takes part.
    /// One component is active at a time.
    /// </summary>
    [ExecuteAlways]
    [DisallowMultipleComponent]
    public sealed class CanopySkyOcclusion : MonoBehaviour
    {
        /// <summary>Columns along each axis of a level.</summary>
        public const int Resolution = 256;
        /// <summary>Layers above the ground of a level.</summary>
        public const int Layers = 32;
        /// <summary>Columns along each axis of an update tile.</summary>
        public const int TileCells = 16;
        /// <summary>Tiles along each axis of a level window.</summary>
        public const int Tiles = Resolution / TileCells;
        /// <summary>Tiles between the visibility region and the window edge. The cones read the density there.</summary>
        public const int MarginTiles = 2;
        /// <summary>Highest density mip.</summary>
        public const int MaxMip = 4;

        private const int LevelCount = 2;
        private const int MaxBlockInstances = 4096;
        // Realtime seconds after which a camera that did not render loses the observer role.
        private const float ObserverTimeout = 1f;

        [Header("Occlusion")]
        [Tooltip("Unreal Sky Light Min Occlusion. 0 = full canopy occlusion, 1 = no occlusion.")]
        [Range(0f, 1f)]
        [SerializeField] private float _minOcclusion;
        [Tooltip("Unreal Sky Light Occlusion Exponent. Above 1 darkens partly occluded areas more.")]
        [Range(0.25f, 4f)]
        [SerializeField] private float _occlusionExponent = 1f;

        [Tooltip("Unreal Sky Light Occlusion Max Distance in meters. Foliage farther away along a cone does not " +
                 "occlude. The default reaches the crowns of the tallest trees, so all canopies occlude the ground " +
                 "(USER decision). Unreal's distance field AO default is 10 m.")]
        [Range(2f, 300f)]
        [SerializeField] private float _occlusionMaxDistance = 250f;

        [Header("Update")]
        [Tooltip("Density and visibility tiles that each frame updates after the first build.")]
        [Range(1, 32)]
        [SerializeField] private int _tilesPerFrame = 4;
        [Tooltip("Optional observer. Empty = the main camera, or the Scene view camera when no main camera renders.")]
        [SerializeField] private Transform _observer;

        private static CanopySkyOcclusion _active;
        private static readonly int EnabledId = Shader.PropertyToID("_LoogaCanopySettings");
        // GPU and CPU time of the field updates in the profiler and in Recorder readings.
        private static readonly CustomSampler Sampler = CustomSampler.Create("Canopy Sky Occlusion Update", true);
        private static readonly int WindowId = Shader.PropertyToID("_LoogaCanopyWindow");
        private static readonly int[] LevelIds = { Shader.PropertyToID("_LoogaCanopyLevel0"), Shader.PropertyToID("_LoogaCanopyLevel1") };
        private static readonly int[] VisibilityIds = { Shader.PropertyToID("_LoogaCanopyVisibility0"), Shader.PropertyToID("_LoogaCanopyVisibility1") };
        private static readonly int[] GroundIds = { Shader.PropertyToID("_LoogaCanopyGround0"), Shader.PropertyToID("_LoogaCanopyGround1") };

        private readonly Level[] _levels = new Level[LevelCount];
        private readonly CanopySources _sources = new CanopySources();
        private readonly List<GraphicsBuffer> _retired = new List<GraphicsBuffer>();
        private ComputeShader _shader;
        private CommandBuffer _commands;
        private int _densityKernel;
        private int _downsampleKernel;
        private int _visibilityKernel;
        private GraphicsBuffer _jobs;
        private GraphicsBuffer _blockRanges;
        private GraphicsBuffer _blockInstances;
        private Vector3 _gamePosition;
        private float _gameTime = float.NegativeInfinity;
        private Vector3 _scenePosition;
        private float _sceneTime = float.NegativeInfinity;
        // The position that the last observer gave.
        private Vector3 _observerPosition;
        private bool _hasObserver;
        private string _failure;

        /// <summary>Placements that the field holds.</summary>
        public int InstanceCount => _sources.InstanceCount;
        /// <summary>Prototypes with a canopy profile.</summary>
        public int ProfileCount => _sources.ProfileCount;
        /// <summary>Density and visibility tiles that wait for an update.</summary>
        public int PendingTiles { get; private set; }
        /// <summary>Tiles that the last update wrote.</summary>
        public int LastUpdateTiles { get; private set; }
        /// <summary>The last configuration or build problem, or null.</summary>
        public string Diagnostic => _failure ?? _sources.Diagnostic;
        /// <summary>Time split of the last editor profile builds (profiles missing from the library), or null.</summary>
        public string ProfileBuildReport => _sources.BuildReport;
        /// <summary>True when shaders read the field.</summary>
        public bool IsPublished { get; private set; }

        #region Built-in
        private void OnEnable()
        {
            if (_active != null && _active != this)
            {
                Debug.LogWarning("Canopy sky occlusion: '" + name + "' is not active. '" + _active.name +
                                 "' is the active field.", this);
                return;
            }
            if (!SystemInfo.supportsComputeShaders)
            {
                _failure = "Compute shaders are not supported.";
                return;
            }

            _shader = Resources.Load<ComputeShader>("LoogaCanopyOcclusion");
            if (!_shader)
            {
                _failure = "The LoogaCanopyOcclusion compute shader is missing.";
                return;
            }

            _active = this;
            _failure = null;
            _densityKernel = _shader.FindKernel("Density");
            _downsampleKernel = _shader.FindKernel("Downsample");
            _visibilityKernel = _shader.FindKernel("Visibility");
            _commands = new CommandBuffer { name = "Canopy Sky Occlusion" };
            _levels[0] = new Level(0, 2f, 1.5f);
            _levels[1] = new Level(1, 8f, 8f);
            _sources.Reset();
            TerrainCallbacks.heightmapChanged += OnHeightmapChanged;
            RenderPipelineManager.beginContextRendering += OnBeginContextRendering;
        }

        private void OnDisable()
        {
            if (_active != this) return;
            RenderPipelineManager.beginContextRendering -= OnBeginContextRendering;
            TerrainCallbacks.heightmapChanged -= OnHeightmapChanged;
            Shader.SetGlobalVector(EnabledId, Vector4.zero);
            IsPublished = false;
            foreach (Level level in _levels)
            {
                level?.Dispose();
            }
            Array.Clear(_levels, 0, _levels.Length);
            _sources.Dispose();
            _jobs?.Dispose();
            _blockRanges?.Dispose();
            _blockInstances?.Dispose();
            _jobs = null;
            _blockRanges = null;
            _blockInstances = null;
            ReleaseRetired();
            _commands?.Release();
            _commands = null;
            _hasObserver = false;
            _active = null;
        }

        private void OnValidate()
        {
            // Setting changes apply on the next frame. A new cone length changes every visibility tile.
            foreach (Level level in _levels)
            {
                level?.MarkAllVisibilityDirty();
            }
        }
        #endregion

        #region Public
        /// <summary>Update every tile again, for example after a profile change.</summary>
        public void Rebuild()
        {
            _sources.Reset();
            foreach (Level level in _levels)
            {
                level?.Invalidate();
            }
        }
        #endregion

        #region Frame
        private void OnBeginContextRendering(ScriptableRenderContext context, List<Camera> cameras)
        {
            if (_active != this || _commands == null) return;
            if (!SelectObserver(cameras, out Vector3 observer)) return;

            _sources.Refresh();
            if (_sources.HasChangedAreas)
            {
                foreach (Rect area in _sources.ChangedAreas)
                {
                    MarkChanged(area);
                }
                _sources.ClearChangedAreas();
            }
            if (!_sources.Ready)
            {
                // Profiles are still building. Keep the last published field.
                return;
            }

            _commands.Clear();
            _commands.BeginSample(Sampler);
            ReleaseRetired();
            _sources.Upload(_commands);
            LastUpdateTiles = 0;
            var budgets = new int[LevelCount];
            for (int i = 0; i < LevelCount; i++)
            {
                bool jumped = _levels[i].MoveWindow(observer);
                budgets[i] = jumped || !_levels[i].HasPublished ? int.MaxValue : _tilesPerFrame;
            }
            // All density first: the near level cones continue in the far level.
            for (int i = 0; i < LevelCount; i++)
            {
                List<Vector2Int> tiles = _levels[i].TakeDensityJobs(budgets[i]);
                if (tiles.Count == 0) continue;
                _levels[i].UpdateGround(tiles);
                DispatchDensity(_levels[i], tiles);
                LastUpdateTiles += tiles.Count;
            }
            int pending = 0;
            for (int i = 0; i < LevelCount; i++)
            {
                List<Vector2Int> tiles = _levels[i].TakeVisibilityJobs(budgets[i]);
                if (tiles.Count > 0)
                {
                    DispatchVisibility(_levels[i], tiles);
                    LastUpdateTiles += tiles.Count;
                }
                _levels[i].UpdatePublishedCenter();
                pending += _levels[i].CountPending();
            }
            PendingTiles = pending;
            _commands.EndSample(Sampler);
            context.ExecuteCommandBuffer(_commands);
            _commands.Clear();
            Publish();
        }

        private bool SelectObserver(List<Camera> cameras, out Vector3 position)
        {
            if (_observer)
            {
                position = _observer.position;
                return true;
            }

            float now = Time.realtimeSinceStartup;
            Camera main = Camera.main;
            foreach (Camera camera in cameras)
            {
                if (!camera) continue;
                if (camera.cameraType == CameraType.Game && camera == main)
                {
                    _gamePosition = camera.transform.position;
                    _gameTime = now;
                }
                else if (camera.cameraType == CameraType.SceneView)
                {
                    _scenePosition = camera.transform.position;
                    _sceneTime = now;
                }
            }

            // The main camera has priority: look captures and play mode render it.
            if (now - _gameTime < ObserverTimeout)
            {
                position = _observerPosition = _gamePosition;
                _hasObserver = true;
                return true;
            }
            if (now - _sceneTime < ObserverTimeout)
            {
                position = _observerPosition = _scenePosition;
                _hasObserver = true;
                return true;
            }
            // Only other cameras render, for example a capture or a preview. The field stays where it is.
            position = _observerPosition;
            return _hasObserver;
        }

        private void MarkChanged(Rect area)
        {
            for (int i = 0; i < LevelCount; i++)
            {
                _levels[i].MarkChanged(area, _occlusionMaxDistance);
            }
        }

        private void OnHeightmapChanged(Terrain terrain, RectInt heightRegion, bool synched)
        {
            if (!synched || !terrain || !terrain.terrainData) return;
            TerrainData data = terrain.terrainData;
            Vector3 origin = terrain.transform.position;
            float texel = data.size.x / Mathf.Max(1, data.heightmapResolution - 1);
            var area = new Rect(origin.x + heightRegion.xMin * texel, origin.z + heightRegion.yMin * texel,
                heightRegion.width * texel, heightRegion.height * texel);
            MarkChanged(area);
        }

        private void Publish()
        {
            Level near = _levels[0];
            Level far = _levels[1];
            if (!near.HasPublished || !far.HasPublished)
            {
                Shader.SetGlobalVector(EnabledId, Vector4.zero);
                IsPublished = false;
                return;
            }

            for (int i = 0; i < LevelCount; i++)
            {
                Level level = _levels[i];
                Vector2 center = level.PublishedCenterWorld;
                Shader.SetGlobalVector(LevelIds[i], new Vector4(level.Cell, level.LayerHeight, center.x, center.y));
                Shader.SetGlobalTexture(VisibilityIds[i], level.Visibility);
                Shader.SetGlobalTexture(GroundIds[i], level.Ground);
            }
            float nearReach = (Tiles / 2 - MarginTiles) * near.TileWorld;
            float farReach = (Tiles / 2 - MarginTiles) * far.TileWorld;
            Shader.SetGlobalVector(WindowId, new Vector4(nearReach, farReach, near.TileWorld, far.TileWorld));
            Shader.SetGlobalVector(EnabledId, new Vector4(1f, _minOcclusion, _occlusionExponent, 0f));
            IsPublished = true;
        }
        #endregion

        #region Tiles
        private void DispatchDensity(Level level, List<Vector2Int> tiles)
        {
            using NativeArray<Rect> blocks = BlocksOf(level, tiles);
            using var ranges = new NativeArray<int2>(blocks.Length, Allocator.TempJob);
            using var instances = new NativeList<int>(Allocator.TempJob);
            _sources.Query(blocks, MaxBlockInstances, instances, ranges);

            UploadJobs(tiles);
            UploadBlocks(ranges, instances.AsArray());
            _commands.SetComputeVectorParam(_shader, "_LevelParams", new Vector4(level.Cell, level.LayerHeight));
            _commands.SetComputeTextureParam(_shader, _densityKernel, "_GroundTexture", level.Ground);
            _commands.SetComputeTextureParam(_shader, _densityKernel, "_DensityOut", level.Density, 0);
            _sources.Bind(_commands, _shader, _densityKernel);
            BindJobs(_densityKernel);
            _commands.DispatchCompute(_shader, _densityKernel, 4, 4, tiles.Count * (Layers / 4));

            for (int mip = 1; mip <= MaxMip; mip++)
            {
                int groupsY = Mathf.Max(1, ((Layers >> mip) + 3) / 4);
                int groupsXZ = Mathf.Max(1, ((TileCells >> mip) + 3) / 4);
                _commands.SetComputeIntParams(_shader, "_MipParams", mip, groupsY, 0, 0);
                _commands.SetComputeTextureParam(_shader, _downsampleKernel, "_MipSource", level.Density, mip - 1);
                _commands.SetComputeTextureParam(_shader, _downsampleKernel, "_MipDest", level.Density, mip);
                _commands.SetComputeBufferParam(_shader, _downsampleKernel, "_Jobs", _jobs);
                _commands.DispatchCompute(_shader, _downsampleKernel, groupsXZ, groupsXZ, tiles.Count * groupsY);
            }
        }

        // The world xz areas of the 4 x 4 blocks of each tile.
        private static NativeArray<Rect> BlocksOf(Level level, List<Vector2Int> tiles)
        {
            var blocks = new NativeArray<Rect>(tiles.Count * 16, Allocator.TempJob);
            float blockWorld = 4 * level.Cell;
            for (int t = 0; t < tiles.Count; t++)
            {
                Vector2 tileOrigin = (Vector2)tiles[t] * level.TileWorld;
                for (int b = 0; b < 16; b++)
                {
                    blocks[t * 16 + b] = new Rect(tileOrigin.x + (b % 4) * blockWorld,
                        tileOrigin.y + (b / 4) * blockWorld, blockWorld, blockWorld);
                }
            }
            return blocks;
        }

        private void DispatchVisibility(Level level, List<Vector2Int> tiles)
        {
            UploadJobs(tiles);
            Level near = _levels[0];
            Level far = _levels[1];
            // The cone reaches at least the first cell above the traced cell of the coarse level.
            float coneLength = Mathf.Max(_occlusionMaxDistance, 1.5f * level.LayerHeight);
            _commands.SetComputeVectorParam(_shader, "_LevelParams", new Vector4(level.Cell, level.LayerHeight));
            _commands.SetComputeVectorParam(_shader, "_Level0", near.TraceWindow);
            _commands.SetComputeVectorParam(_shader, "_Level1", far.TraceWindow);
            _commands.SetComputeVectorArrayParam(_shader, "_ConeDirections", CanopyCones.Directions);
            _commands.SetComputeVectorParam(_shader, "_TraceParams", new Vector4(coneLength,
                Mathf.Tan(CanopyCones.HalfAngle), 0.5f * level.LayerHeight, level.Index));
            _commands.SetComputeTextureParam(_shader, _visibilityKernel, "_GroundTexture", level.Ground);
            _commands.SetComputeTextureParam(_shader, _visibilityKernel, "_Density0", near.Density);
            _commands.SetComputeTextureParam(_shader, _visibilityKernel, "_Density1", far.Density);
            _commands.SetComputeTextureParam(_shader, _visibilityKernel, "_Ground0", near.Ground);
            _commands.SetComputeTextureParam(_shader, _visibilityKernel, "_Ground1", far.Ground);
            _commands.SetComputeTextureParam(_shader, _visibilityKernel, "_VisibilityOut", level.Visibility);
            BindJobs(_visibilityKernel);
            _commands.DispatchCompute(_shader, _visibilityKernel, 4, 4, tiles.Count * (Layers / 4));
        }

        private void UploadJobs(List<Vector2Int> tiles)
        {
            EnsureBuffer(ref _jobs, tiles.Count, 16);
            var jobs = new Vector4Int[tiles.Count];
            for (int i = 0; i < tiles.Count; i++)
            {
                jobs[i] = new Vector4Int(tiles[i].x, tiles[i].y);
            }
            _commands.SetBufferData(_jobs, jobs);
        }

        private void UploadBlocks(NativeArray<int2> ranges, NativeArray<int> instances)
        {
            EnsureBuffer(ref _blockRanges, ranges.Length, 8);
            EnsureBuffer(ref _blockInstances, Mathf.Max(1, instances.Length), 4);
            _commands.SetBufferData(_blockRanges, ranges);
            if (instances.Length > 0)
            {
                _commands.SetBufferData(_blockInstances, instances);
            }
        }

        private void BindJobs(int kernel)
        {
            _commands.SetComputeBufferParam(_shader, kernel, "_Jobs", _jobs);
            if (kernel != _densityKernel) return;
            _commands.SetComputeBufferParam(_shader, kernel, "_BlockRanges", _blockRanges);
            _commands.SetComputeBufferParam(_shader, kernel, "_BlockInstances", _blockInstances);
        }

        // Commands recorded earlier in this frame can use a buffer that grows. The old buffer retires until the next
        // frame, after the context submitted those commands.
        private void EnsureBuffer(ref GraphicsBuffer buffer, int count, int stride)
        {
            if (buffer != null && buffer.count >= count) return;
            if (buffer != null) _retired.Add(buffer);
            buffer = new GraphicsBuffer(GraphicsBuffer.Target.Structured, Mathf.NextPowerOfTwo(Mathf.Max(count, 16)),
                stride);
        }

        private void ReleaseRetired()
        {
            foreach (GraphicsBuffer buffer in _retired)
            {
                buffer.Release();
            }
            _retired.Clear();
        }
        #endregion

        private struct Vector4Int
        {
            public int X;
            public int Y;
            public int Z;
            public int W;

            public Vector4Int(int x, int y)
            {
                X = x;
                Y = y;
                Z = 0;
                W = 0;
            }
        }

        /// <summary>The xz area and the base height of one Unity terrain.</summary>
        private readonly struct TerrainArea
        {
            public readonly Terrain Terrain;
            public readonly float Height;
            private readonly Rect _area;

            public TerrainArea(Terrain terrain)
            {
                Terrain = terrain;
                Vector3 origin = terrain.transform.position;
                Vector3 size = terrain.terrainData.size;
                Height = origin.y;
                _area = new Rect(origin.x, origin.z, size.x, size.z);
            }

            public bool Overlaps(Rect area)
            {
                return _area.xMin <= area.xMax && _area.xMax >= area.xMin && _area.yMin <= area.yMax &&
                       _area.yMax >= area.yMin;
            }

            public bool Contains(Vector3 position)
            {
                return position.x >= _area.xMin && position.x <= _area.xMax && position.z >= _area.yMin &&
                       position.z <= _area.yMax;
            }
        }

        /// <summary>One clipmap level: textures, the window and the state of each tile slot.</summary>
        private sealed class Level : IDisposable
        {
            public readonly int Index;
            public readonly float Cell;
            public readonly float LayerHeight;
            public readonly float TileWorld;
            public RenderTexture Density;
            public RenderTexture Visibility;
            public Texture2D Ground;
            public bool HasPublished;

            private readonly float[] _ground = new float[Resolution * Resolution];
            // World tile that each slot holds, or null when the slot is empty.
            private readonly Vector2Int?[] _densityTile = new Vector2Int?[Tiles * Tiles];
            private readonly bool[] _densityDirty = new bool[Tiles * Tiles];
            private readonly Vector2Int?[] _visibilityTile = new Vector2Int?[Tiles * Tiles];
            private readonly bool[] _visibilityDirty = new bool[Tiles * Tiles];
            private readonly List<Vector2Int> _jobs = new List<Vector2Int>();
            private readonly List<(Vector2Int Tile, int Order)> _candidates = new List<(Vector2Int, int)>();
            private readonly List<TerrainArea> _terrains = new List<TerrainArea>();
            private readonly List<TerrainArea> _tileTerrains = new List<TerrainArea>();
            private Vector2Int _center;
            private Vector2Int _publishedCenter;
            private bool _hasCenter;

            public Level(int index, float cell, float layerHeight)
            {
                Index = index;
                Cell = cell;
                LayerHeight = layerHeight;
                TileWorld = cell * TileCells;
                Density = Create3D("Canopy Density " + index, GraphicsFormat.R16_SFloat, true);
                Visibility = Create3D("Canopy Visibility " + index, GraphicsFormat.R8_UNorm, false);
                Ground = new Texture2D(Resolution, Resolution, TextureFormat.RFloat, false, true)
                {
                    name = "Canopy Ground " + index,
                    wrapMode = TextureWrapMode.Repeat,
                    filterMode = FilterMode.Bilinear,
                    hideFlags = HideFlags.HideAndDontSave
                };
            }

            /// <summary>World xz of the center of the window that the shaders read.</summary>
            public Vector2 PublishedCenterWorld => (Vector2)_publishedCenter * TileWorld;

            /// <summary>x = column edge, y = layer height, zw = first column of the density window.</summary>
            public Vector4 TraceWindow => new Vector4(Cell, LayerHeight, (_center.x - Tiles / 2) * TileCells,
                (_center.y - Tiles / 2) * TileCells);

            /// <summary>Move the window to the observer. Returns true when the observer jumped beyond the margin.</summary>
            public bool MoveWindow(Vector3 observer)
            {
                var center = new Vector2Int(Mathf.RoundToInt(observer.x / TileWorld),
                    Mathf.RoundToInt(observer.z / TileWorld));
                bool jumped = !_hasCenter || Mathf.Abs(center.x - _publishedCenter.x) > MarginTiles ||
                              Mathf.Abs(center.y - _publishedCenter.y) > MarginTiles;
                _center = center;
                _hasCenter = true;
                if (jumped)
                {
                    // A jump makes the published window unsafe: the update replaces it in this frame.
                    HasPublished = false;
                }
                return jumped;
            }

            public void Invalidate()
            {
                Array.Clear(_densityTile, 0, _densityTile.Length);
                Array.Clear(_visibilityTile, 0, _visibilityTile.Length);
                HasPublished = false;
            }

            public void MarkAllVisibilityDirty()
            {
                for (int i = 0; i < _visibilityDirty.Length; i++)
                {
                    _visibilityDirty[i] = true;
                }
            }

            /// <summary>Mark the density of the tiles in the area and the visibility of the tiles in reach.</summary>
            public void MarkChanged(Rect area, float reach)
            {
                MarkTiles(area, _densityTile, _densityDirty);
                var reached = new Rect(area.xMin - reach, area.yMin - reach, area.width + 2f * reach,
                    area.height + 2f * reach);
                MarkTiles(reached, _visibilityTile, _visibilityDirty);
            }

            private void MarkTiles(Rect area, Vector2Int?[] tiles, bool[] dirty)
            {
                int x0 = Mathf.FloorToInt(area.xMin / TileWorld);
                int x1 = Mathf.FloorToInt(area.xMax / TileWorld);
                int z0 = Mathf.FloorToInt(area.yMin / TileWorld);
                int z1 = Mathf.FloorToInt(area.yMax / TileWorld);
                for (int z = z0; z <= z1; z++)
                for (int x = x0; x <= x1; x++)
                {
                    int slot = Slot(new Vector2Int(x, z));
                    if (tiles[slot] == new Vector2Int(x, z))
                    {
                        dirty[slot] = true;
                    }
                }
            }

            /// <summary>Window tiles whose density is missing (first) or out of date, nearest first.</summary>
            public List<Vector2Int> TakeDensityJobs(int budget)
            {
                _candidates.Clear();
                for (int z = -Tiles / 2; z < Tiles / 2; z++)
                for (int x = -Tiles / 2; x < Tiles / 2; x++)
                {
                    Vector2Int tile = _center + new Vector2Int(x, z);
                    int slot = Slot(tile);
                    bool missing = _densityTile[slot] != tile;
                    if (!missing && !_densityDirty[slot]) continue;
                    _candidates.Add((tile, (missing ? 0 : 1 << 16) + x * x + z * z));
                }
                return Take(budget, true);
            }

            /// <summary>Inner tiles whose visibility is missing or out of date and whose density neighbors exist.</summary>
            public List<Vector2Int> TakeVisibilityJobs(int budget)
            {
                _candidates.Clear();
                int inner = Tiles / 2 - MarginTiles;
                for (int z = -inner; z < inner; z++)
                for (int x = -inner; x < inner; x++)
                {
                    Vector2Int tile = _center + new Vector2Int(x, z);
                    int slot = Slot(tile);
                    bool missing = _visibilityTile[slot] != tile;
                    if (!missing && !_visibilityDirty[slot]) continue;
                    if (!HasDensityAround(tile)) continue;
                    _candidates.Add((tile, (missing ? 0 : 1 << 16) + x * x + z * z));
                }
                return Take(budget, false);
            }

            public int CountPending()
            {
                int pending = 0;
                for (int z = -Tiles / 2; z < Tiles / 2; z++)
                for (int x = -Tiles / 2; x < Tiles / 2; x++)
                {
                    Vector2Int tile = _center + new Vector2Int(x, z);
                    int slot = Slot(tile);
                    if (_densityTile[slot] != tile || _densityDirty[slot]) pending++;
                    bool inner = Mathf.Abs(x + 0.5f) < Tiles / 2 - MarginTiles && Mathf.Abs(z + 0.5f) < Tiles / 2 - MarginTiles;
                    if (inner && (_visibilityTile[slot] != tile || _visibilityDirty[slot])) pending++;
                }
                return pending;
            }

            /// <summary>Publish the window center when every visibility tile of its inner region exists.</summary>
            public void UpdatePublishedCenter()
            {
                int inner = Tiles / 2 - MarginTiles;
                for (int z = -inner; z < inner; z++)
                for (int x = -inner; x < inner; x++)
                {
                    Vector2Int tile = _center + new Vector2Int(x, z);
                    if (_visibilityTile[Slot(tile)] != tile) return;
                }
                _publishedCenter = _center;
                HasPublished = true;
            }

            /// <summary>Read the ground heights of the columns of the tiles from the Unity terrains.</summary>
            public void UpdateGround(List<Vector2Int> tiles)
            {
                // Read the terrain areas once: the Terrain properties are native calls, and each tile needs only the
                // few terrains that overlap it.
                _terrains.Clear();
                foreach (Terrain terrain in Terrain.activeTerrains)
                {
                    if (!terrain || !terrain.terrainData) continue;
                    _terrains.Add(new TerrainArea(terrain));
                }

                foreach (Vector2Int tile in tiles)
                {
                    var tileArea = new Rect((Vector2)tile * TileWorld, new Vector2(TileWorld, TileWorld));
                    _tileTerrains.Clear();
                    foreach (TerrainArea area in _terrains)
                    {
                        if (area.Overlaps(tileArea)) _tileTerrains.Add(area);
                    }

                    for (int z = 0; z < TileCells; z++)
                    for (int x = 0; x < TileCells; x++)
                    {
                        int columnX = tile.x * TileCells + x;
                        int columnZ = tile.y * TileCells + z;
                        var position = new Vector3((columnX + 0.5f) * Cell, 0f, (columnZ + 0.5f) * Cell);
                        _ground[Wrap(columnX) + Wrap(columnZ) * Resolution] = SampleGround(_tileTerrains, position);
                    }
                }
                Ground.SetPixelData(_ground, 0);
                Ground.Apply(false, false);
            }

            public void Dispose()
            {
                if (Density) Density.Release();
                if (Visibility) Visibility.Release();
                DestroyObject(Density);
                DestroyObject(Visibility);
                DestroyObject(Ground);
            }

            private List<Vector2Int> Take(int budget, bool density)
            {
                _candidates.Sort((a, b) => a.Order.CompareTo(b.Order));
                _jobs.Clear();
                for (int i = 0; i < _candidates.Count && _jobs.Count < budget; i++)
                {
                    Vector2Int tile = _candidates[i].Tile;
                    int slot = Slot(tile);
                    if (density)
                    {
                        _densityTile[slot] = tile;
                        _densityDirty[slot] = false;
                    }
                    else
                    {
                        _visibilityTile[slot] = tile;
                        _visibilityDirty[slot] = false;
                    }
                    _jobs.Add(tile);
                }
                return _jobs;
            }

            private bool HasDensityAround(Vector2Int tile)
            {
                for (int z = -MarginTiles; z <= MarginTiles; z++)
                for (int x = -MarginTiles; x <= MarginTiles; x++)
                {
                    Vector2Int neighbor = tile + new Vector2Int(x, z);
                    if (_densityTile[Slot(neighbor)] != neighbor) return false;
                }
                return true;
            }

            // Terrains can overlap (for example a large backdrop terrain below the play tiles). The plants stand on the
            // top surface, so the ground is the highest terrain that contains the column.
            private static float SampleGround(List<TerrainArea> terrains, Vector3 position)
            {
                float ground = float.NegativeInfinity;
                foreach (TerrainArea area in terrains)
                {
                    if (!area.Contains(position)) continue;
                    ground = Mathf.Max(ground, area.Terrain.SampleHeight(position) + area.Height);
                }
                return float.IsNegativeInfinity(ground) ? 0f : ground;
            }

            private static int Slot(Vector2Int tile)
            {
                return WrapTile(tile.x) + WrapTile(tile.y) * Tiles;
            }

            private static int WrapTile(int value)
            {
                return ((value % Tiles) + Tiles) % Tiles;
            }

            private static int Wrap(int column)
            {
                return ((column % Resolution) + Resolution) % Resolution;
            }

            private static RenderTexture Create3D(string name, GraphicsFormat format, bool mips)
            {
                var texture = new RenderTexture(new RenderTextureDescriptor(Resolution, Layers, format, GraphicsFormat.None)
                {
                    dimension = TextureDimension.Tex3D,
                    volumeDepth = Resolution,
                    enableRandomWrite = true,
                    useMipMap = mips,
                    autoGenerateMips = false,
                    mipCount = mips ? MaxMip + 1 : 1,
                    msaaSamples = 1
                })
                {
                    name = name,
                    wrapMode = TextureWrapMode.Repeat,
                    filterMode = FilterMode.Trilinear,
                    hideFlags = HideFlags.HideAndDontSave
                };
                texture.Create();
                return texture;
            }

            private static void DestroyObject(UnityEngine.Object target)
            {
                if (!target) return;
                if (Application.isPlaying) UnityEngine.Object.Destroy(target);
                else UnityEngine.Object.DestroyImmediate(target);
            }
        }
    }
}
