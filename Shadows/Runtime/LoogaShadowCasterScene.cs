using System;
using System.Collections.Generic;
using Unity.Burst;
using Unity.Collections;
using Unity.Collections.LowLevel.Unsafe;
using Unity.Jobs;
using Unity.Mathematics;
using UnityEngine;
using UnityEngine.Rendering;
using Object = UnityEngine.Object;

namespace LoogaSoft.Shadows
{
    /// <summary>The level of detail band of a caster in a LOD group.</summary>
    public struct LoogaShadowCasterLod
    {
        /// <summary>The world size of the LOD group times the LOD bias. 0 = the caster is in no LOD group.</summary>
        public float Size;

        /// <summary>The lowest relative size (size / view window) at which the caster draws.</summary>
        public float Lowest;

        /// <summary>The relative size at which the next finer LOD takes over.</summary>
        public float Highest;
    }

    /// <summary>One shadow caster instance of the GPU caster scene: a submesh with its material.</summary>
    public struct LoogaShadowCasterInstance
    {
        public Mesh Mesh;
        public int SubMesh;

        /// <summary>
        /// The material. The scene draws its ShadowCaster pass. The shader must support DOTS instancing.
        /// </summary>
        public Material Material;

        public Matrix4x4 LocalToWorld;
        public Bounds WorldBounds;
        public LoogaShadowCasterLod Lod;

        /// <summary>True: the caster draws with no face culling, as <c>ShadowCastingMode.TwoSided</c>.</summary>
        public bool TwoSided;

        /// <summary>The GameObject layer. A camera draws the caster only when its culling mask holds this layer.</summary>
        public int Layer;

        /// <summary>
        /// The rendering layers of the renderer. With URP rendering layers on, the caster draws only when this mask
        /// and the shadow layers of the light have a common bit.
        /// </summary>
        public uint RenderingLayerMask;
    }

    /// <summary>
    /// The GPU caster scene of Looga Shadows. It keeps shadow caster instances in GPU buffers, uploads only changed
    /// instances, culls instances per view and per dirty shadow page on the GPU, and draws each batch with the
    /// material's own ShadowCaster pass through a BatchRendererGroup.
    /// The group answers only the scene's own cull. That cull uses <see cref="CullLayer"/> as its culling mask, so
    /// renderers and other groups do not draw in it. Each view slot draws the renderer list of its own batch layer.
    /// The change log records the old and new bounds of each change, for the dirty page trackers.
    /// Frame order: changes, <see cref="PrepareFrame"/>, the dirty page trackers, <see cref="BeginViews"/> and
    /// <see cref="AddView"/>, <see cref="PlanDraws"/>, <see cref="RecordUpload"/>, <see cref="RecordCull"/>, the
    /// scene's cull, then one renderer list per view.
    /// </summary>
    public sealed unsafe class LoogaShadowCasterScene : IDisposable
    {
        /// <summary>
        /// The most views of one cull. Each view uses two of the 32 batch layers (one-sided and two-sided).
        /// </summary>
        public const int ViewsPerCull = 16;

        /// <summary>
        /// The maximum number of views of a frame: the exposed rects of the levels (up to
        /// LoogaShadowCasterCache.MaximumExposedRects each) and the level views. The scene culls them in groups of
        /// <see cref="CullViewLimit"/> views, each group with its own cull camera (<see cref="CullCount"/>).
        /// </summary>
        public const int MaximumViews = 64;

        /// <summary>The maximum number of culling planes of one view.</summary>
        public const int PlanesPerView = 10;

        /// <summary>The number of dirty mask rows of one view (window page rows).</summary>
        public const int MaskRows = LoogaShadowPageStatistics.TableSize;

        /// <summary>
        /// The rendering layer bit of the page write draws (stage D2): in a view with page writes, a batch whose material
        /// has a LoogaShadowPages pass draws in ranges with only this bit, and the view's other draws in ranges without
        /// it. The scratch renderer lists of a view exclude this bit, its page lists take only this bit. Other groups
        /// that draw in the scene's culls (Looga Instancing, Looga Terrain) keep their renderers' masks, so a renderer
        /// whose mask is only this bit does not draw into the scratch lists.
        /// </summary>
        public const uint PageWriteRenderingLayer = LoogaSoft.Instancing.InstanceShadowSplits.PageWriteRenderingLayer;

        private const uint MergedPageRenderingLayer = LoogaSoft.Instancing.InstanceShadowSplits.MergedPageRenderingLayer;

        // View v of a cull uses batch layer v for one-sided casters and ViewsPerCull + v for two-sided casters.
        private const int TwoSidedBatchLayer = ViewsPerCull;
        // Zero bytes at the start of the instance data. Metadata without the per-instance bit reads here, as in BRG.
        private const int HeaderBytes = 256;
        private const int MatrixBytes = 48;
        private const int RecordVectors = 10;
        private const uint PerInstanceBit = 0x80000000u;
        private const uint DeadBatch = 0xffffffffu;
        private const int MinimumCapacity = 256;
        private const int MaximumLoggedChanges = 1 << 18;
        private const int GroupSize = 64;
        private const float CellSize = 64f;
        private const int ViewVectors = 4;

        private static readonly ShaderTagId ShadowCasterTag = new("ShadowCaster");
        private static readonly ShaderTagId LightModeTag = new("LightMode");
        /// <summary>The LightMode of the page write pass (LoogaShadowPageWrite.hlsl).</summary>
        public static readonly ShaderTagId PageWriteTag = new("LoogaShadowPages");
        private static readonly int ObjectToWorldId = Shader.PropertyToID("unity_ObjectToWorld");
        private static readonly int WorldToObjectId = Shader.PropertyToID("unity_WorldToObject");
        private static readonly int UploadsId = Shader.PropertyToID("_LoogaCasterUploads");
        private static readonly int UploadCountId = Shader.PropertyToID("_LoogaCasterUploadCount");
        private static readonly int CapacityId = Shader.PropertyToID("_LoogaCasterCapacity");
        private static readonly int InstanceDataId = Shader.PropertyToID("_LoogaCasterInstanceData");
        private static readonly int BoundsOutputId = Shader.PropertyToID("_LoogaCasterBoundsOutput");
        private static readonly int LodsOutputId = Shader.PropertyToID("_LoogaCasterLodsOutput");
        private static readonly int OldCapacityId = Shader.PropertyToID("_LoogaCasterOldCapacity");
        private static readonly int OldInstanceDataId = Shader.PropertyToID("_LoogaCasterOldInstanceData");
        private static readonly int OldBoundsId = Shader.PropertyToID("_LoogaCasterOldBounds");
        private static readonly int OldLodsId = Shader.PropertyToID("_LoogaCasterOldLods");
        private static readonly int ViewPlanesId = Shader.PropertyToID("_LoogaCasterViewPlanes");
        private static readonly int ViewTexelXId = Shader.PropertyToID("_LoogaCasterViewTexelX");
        private static readonly int ViewTexelYId = Shader.PropertyToID("_LoogaCasterViewTexelY");
        private static readonly int ViewInfoId = Shader.PropertyToID("_LoogaCasterViewInfo");
        private static readonly int ViewCountId = Shader.PropertyToID("_LoogaCasterViewCount");
        private static readonly int DirtyId = Shader.PropertyToID("_LoogaCasterDirty");
        private static readonly int DirtyOutputId = Shader.PropertyToID("_LoogaCasterDirtyOutput");
        private static readonly int ViewPagesId = Shader.PropertyToID("_LoogaCasterViewPages");
        private static readonly int PageMasksId = Shader.PropertyToID("_LoogaCasterPageMasks");
        private static readonly int FillWordId = Shader.PropertyToID("_LoogaCasterFillWord");
        private static readonly int PageRectsId = Shader.PropertyToID("_LoogaCasterPageRects");
        private static readonly int PageRectsEnabledId = Shader.PropertyToID("_LoogaCasterPageRectsEnabled");
        private static readonly int BoundsId = Shader.PropertyToID("_LoogaCasterBounds");
        private static readonly int LodsId = Shader.PropertyToID("_LoogaCasterLods");
        private static readonly int BatchesId = Shader.PropertyToID("_LoogaCasterBatches");
        private static readonly int InstanceCountId = Shader.PropertyToID("_LoogaCasterInstanceCount");
        private static readonly int BatchCountId = Shader.PropertyToID("_LoogaCasterBatchCount");
        private static readonly int ViewListsId = Shader.PropertyToID("_LoogaCasterViewLists");
        private static readonly int ArgsId = Shader.PropertyToID("_LoogaCasterArgs");
        private static readonly int VisibleId = Shader.PropertyToID("_LoogaCasterVisible");

        private struct BatchKey : IEquatable<BatchKey>
        {
            public Mesh Mesh;
            public int SubMesh;
            public Material Material;
            public bool Flip;
            public bool TwoSided;
            public int Layer;
            public uint RenderingLayerMask;

            public bool Equals(BatchKey other)
            {
                return Mesh == other.Mesh && SubMesh == other.SubMesh && Material == other.Material &&
                    Flip == other.Flip && TwoSided == other.TwoSided && Layer == other.Layer &&
                    RenderingLayerMask == other.RenderingLayerMask;
            }

            public override int GetHashCode()
            {
                return HashCode.Combine(Mesh, SubMesh, Material, Flip, TwoSided, Layer, RenderingLayerMask);
            }
        }

        private sealed class Batch
        {
            public BatchKey Key;
            public BatchMeshID MeshId;
            public BatchMaterialID MaterialId;
            // The key's material, or its page caster (GetPageCaster).
            public Material DrawnMaterial;
            public uint IndexCount;
            public uint IndexStart;
            public uint BaseVertex;
            public bool HasPass;
            // The material has a LoogaShadowPages pass (page writes).
            public bool HasPagePass;
            public int Count;
            public int Capacity;
            public int VisibleOffset;
        }

        // The instances of one batch in one grid cell (by bounds center), for the draw pruning. The bounds grow while
        // the cell has instances and restart when it gets its first instance again.
        private struct Cell
        {
            public int Batch;
            public int Count;
            public float3 Min;
            public float3 Max;
        }

        private readonly List<Batch> _batches = new();
        private readonly Dictionary<BatchKey, int> _batchIndices = new();
        private readonly Stack<int> _freeSlots = new();
        private readonly List<LoogaShadowDirtyPages> _trackers = new();
        private readonly Vector4[] _planeData = new Vector4[MaximumViews * PlanesPerView];
        private readonly Vector4[] _texelXData = new Vector4[MaximumViews];
        private readonly Vector4[] _texelYData = new Vector4[MaximumViews];
        private readonly Vector4[] _infoData = new Vector4[MaximumViews];
        // Per view: the level and the first global page of a view whose GPU cull takes the page masks (x below 0: none).
        private readonly Vector4[] _viewPageData = new Vector4[MaximumViews];
        // The dirty rows of the views, two words for each row (LoogaShadowPageRows).
        private readonly uint[] _dirtyData = new uint[MaximumViews * MaskRows * 2];
        private readonly bool[] _viewHasDirtyPages = new bool[MaximumViews];
        // Views whose batches with a LoogaShadowPages pass draw as page writes (AddView).
        private readonly bool[] _viewPageWrites = new bool[MaximumViews];
        // Planned draws of each view: bit 0 = one-sided batches, bit 1 = two-sided batches; bits 2 and 3 = the page
        // write draws of one-sided and two-sided batches.
        private readonly int[] _viewDraws = new int[MaximumViews];
        // The filters of the current camera frame (see BeginViews).
        private uint _cameraCullingMask = uint.MaxValue;
        private uint _shadowRenderingLayers = uint.MaxValue;
        // The batch layers of draws of other groups in this frame's cull (AddExternalDraws).
        private readonly uint[] _externalDraws = new uint[MaximumViews];
        // The batch layers of page write draws of other groups (AddExternalDraws).
        private readonly uint[] _externalPageDraws = new uint[MaximumViews];
        // The view batch layers of merged page write draws of other groups (AddExternalMergedDraws).
        private readonly uint[] _externalMergedDraws = new uint[MaximumViews];
        // Merged page writes (stage D2 step 4f2): the page level of each view, or -1 for a view that does not merge, the
        // list slots of the views, and the merged draws of the frame (cull * 2 + side, batch).
        private readonly int[] _viewLevels = new int[MaximumViews];
        private readonly Vector4[] _viewLists = new Vector4[MaximumViews];
        private readonly List<int2> _mergedPlan = new();
        private int[] _mergedCulls = Array.Empty<int>();
        private readonly int[] _mergedSlots = new int[MaximumViews];
        // The views of each cull this frame (the limit at BeginViews).
        private int _frameViewLimit = ViewsPerCull;
        private int _cullViewLimit = ViewsPerCull;
        private readonly List<int2> _drawPlan = new();
        private readonly List<int>[] _planGroups = { new(), new(), new(), new() };
        private readonly ComputeShader _shader;
        private readonly int _scatterKernel;
        private readonly int _clearArgsKernel;
        private readonly int _cullKernel;
        private readonly int _viewPagesKernel;
        private readonly int _growKernel;
        private readonly List<(GraphicsBuffer Buffer, int Frames)> _retired = new();

        // CPU copy of each instance's upload record (RecordVectors float4).
        private NativeArray<float4> _records;
        private NativeArray<int> _instanceBatches;
        private NativeList<int> _pendingUploads;
        private NativeArray<bool> _uploadQueued;
        // The bounds that the GPU has for each slot (min, max). The change log follows the GPU data.
        private NativeArray<float4> _gpuBounds;
        private NativeList<int> _frameUploads;
        private NativeHashMap<int4, int> _cellIndices;
        private NativeList<Cell> _cells;
        // The cell key of each slot: batch, then the cell coordinates.
        private NativeArray<int4> _instanceCells;
        private NativeArray<float4> _viewData;
        private NativeArray<ulong> _viewDirty;
        private NativeArray<byte> _touched;
        private int _maximumUploadsPerFrame = 16384;
        // This frame's changes for the level caches (InstanceShadowSplits regions).
        private readonly List<Bounds> _frameRegions = new();
        private const int MaximumRegionsPerFrame = 64;
        // Change log: old bounds min and max, new bounds min and max. Empty bounds have min > max.
        private NativeList<float4> _changes;
        private long _changeBase;
        private int _capacity;
        private int _highWater;
        private int _visibleStride;
        private int _viewCount;
        private bool _batchesChanged;
        private bool _tableUploadPending;
        private uint[] _batchTableData = Array.Empty<uint>();
        // The batches in the batch table of the last plan. Batches added later draw after the next plan.
        private int _tableBatchCount;

        private GraphicsBuffer _instanceData;
        private GraphicsBuffer _bounds;
        private GraphicsBuffer _lods;
        private GraphicsBuffer _uploads;
        private GraphicsBuffer _batchTable;
        private GraphicsBuffer _args;
        private GraphicsBuffer _visible;
        private GraphicsBuffer _dirty;
        // A capacity change copies the GPU data of the source buffers into the new buffers in the next upload.
        private bool _growPending;
        private GraphicsBuffer _growSourceData;
        private GraphicsBuffer _growSourceBounds;
        private GraphicsBuffer _growSourceLods;
        private int _growSourceCapacity;
        private GraphicsBuffer _dummyRaw;
        private GraphicsBuffer _dummyStructured;
        private BatchRendererGroup _group;
        private BatchID _batchId;
        // One cull camera per group of views, created on first use (GetCullCamera).
        private readonly List<Camera> _cullCameras = new();
        private int _cullLayer = 31;

        /// <summary>Creates an empty scene. The scene needs compute shader support.</summary>
        public LoogaShadowCasterScene()
        {
            _shader = Resources.Load<ComputeShader>("LoogaShadowCasterScene");
            if (_shader != null)
            {
                _scatterKernel = _shader.FindKernel("LoogaCasterScatter");
                _clearArgsKernel = _shader.FindKernel("LoogaCasterClearArgs");
                _cullKernel = _shader.FindKernel("LoogaCasterCull");
                _viewPagesKernel = _shader.FindKernel("LoogaCasterViewPages");
                _growKernel = _shader.FindKernel("LoogaCasterGrow");
            }

            _pendingUploads = new NativeList<int>(MinimumCapacity, Allocator.Persistent);
            _frameUploads = new NativeList<int>(MinimumCapacity, Allocator.Persistent);
            _cellIndices = new NativeHashMap<int4, int>(MinimumCapacity, Allocator.Persistent);
            _cells = new NativeList<Cell>(MinimumCapacity, Allocator.Persistent);
            _viewData = new NativeArray<float4>(MaximumViews * ViewVectors, Allocator.Persistent);
            _viewDirty = new NativeArray<ulong>(MaximumViews * MaskRows, Allocator.Persistent);
            _touched = new NativeArray<byte>(MaximumViews * MinimumCapacity, Allocator.Persistent);
            _changes = new NativeList<float4>(MinimumCapacity, Allocator.Persistent);
            Resize(MinimumCapacity);
        }

        /// <summary>True when the platform can run the scene.</summary>
        public bool IsSupported => _shader != null && SystemInfo.supportsComputeShaders;

        /// <summary>The number of live instances.</summary>
        public int InstanceCount { get; private set; }

        /// <summary>The number of batches (mesh, submesh, material and winding).</summary>
        public int BatchCount => _batches.Count;

        /// <summary>The number of changed instances that wait for an upload.</summary>
        public int PendingUploadCount => _pendingUploads.Length;

        /// <summary>
        /// The maximum number of instances that one frame uploads (160 bytes each). Later changes wait for the next
        /// frames, and their pages become dirty when their data reaches the GPU. Default 16,384 (2.6 MB).
        /// </summary>
        public int MaximumUploadsPerFrame
        {
            get => _maximumUploadsPerFrame;
            set => _maximumUploadsPerFrame = Mathf.Max(1, value);
        }

        /// <summary>The number of indirect draws of the last <see cref="PlanDraws"/>.</summary>
        public int PlannedDrawCount => _drawPlan.Count + _mergedPlan.Count;

        /// <summary>The number of views of the last <see cref="PlanDraws"/> that have dirty pages.</summary>
        public int PlannedViewCount { get; private set; }

        /// <summary>The planned draws of the last <see cref="PlanDraws"/> that write pages (LoogaShadowPages pass).</summary>
        public int PlannedPageDrawCount { get; private set; }

        /// <summary>
        /// The planned draws of the last <see cref="PlanDraws"/> in views with page writes whose material has no
        /// LoogaShadowPages pass: they draw into the scratch target (compatibility path).
        /// </summary>
        public int PlannedCompatibilityDrawCount { get; private set; }

        /// <summary>The sequence number after the last logged change.</summary>
        public long ChangeSequence => _changeBase + _changes.Length / 4;

        /// <summary>
        /// The layer of the scene's cull and draws. It must hold no renderers: the cull draws every renderer of this
        /// layer. Default 31.
        /// </summary>
        public int CullLayer
        {
            get => _cullLayer;
            set => _cullLayer = Mathf.Clamp(value, 0, 31);
        }

        /// <summary>
        /// Diagnostics: the most views of one cull, 1 to <see cref="ViewsPerCull"/> (default). A smaller value culls
        /// the same views in more groups. The value applies from the next <see cref="BeginViews()"/>.
        /// </summary>
        public int CullViewLimit
        {
            get => _cullViewLimit;
            set => _cullViewLimit = Mathf.Clamp(value, 1, ViewsPerCull);
        }

        /// <summary>The number of culls (groups of views) of this frame.</summary>
        public int CullCount => (_viewCount + _frameViewLimit - 1) / _frameViewLimit;

        /// <summary>The cull (group) that draws a view.</summary>
        public int GetCull(int view)
        {
            return view / _frameViewLimit;
        }

        /// <summary>
        /// The camera of a cull: the culling view that BatchRendererGroup callbacks receive. Other groups can draw in
        /// the views of the cull with it (see <see cref="AddExternalDraws(int, uint)"/>).
        /// </summary>
        public Camera GetCullCamera(int cull)
        {
            EnsureGroup();
            while (_cullCameras.Count <= cull)
            {
                var host = new GameObject("Looga Shadow Caster Cull " + _cullCameras.Count)
                {
                    hideFlags = HideFlags.HideAndDontSave
                };
                Camera camera = host.AddComponent<Camera>();
                camera.enabled = false;
                camera.cullingMask = 0;
                _cullCameras.Add(camera);
            }

            return _cullCameras[cull];
        }

        /// <summary>The camera of the first cull (see <see cref="GetCullCamera"/>).</summary>
        public Camera CullCamera => GetCullCamera(0);

        /// <summary>The batch layer of a view's one-sided or two-sided draws in its cull (<see cref="GetCull"/>).</summary>
        public int GetBatchLayer(int view, bool twoSided)
        {
            return view % _frameViewLimit + (twoSided ? TwoSidedBatchLayer : 0);
        }

        /// <summary>
        /// Adds the batch layers into which another group drew in this frame's cull (bit = batch layer), so the views of
        /// these layers get renderer lists. <see cref="BeginViews()"/> clears them.
        /// </summary>
        public void AddExternalDraws(int cull, uint batchLayers)
        {
            AddExternalDraws(cull, batchLayers, 0u);
        }

        /// <summary>
        /// Adds the batch layers into which another group drew in this frame's cull: shadow caster draws, and page write
        /// draws (a LoogaShadowPages pass, with <see cref="LoogaSoft.Instancing.InstanceShadowSplits.PageWriteRenderingLayer"/>).
        /// </summary>
        public void AddExternalDraws(int cull, uint batchLayers, uint pageBatchLayers)
        {
            if (cull < 0 || cull >= _externalDraws.Length)
                return;

            _externalDraws[cull] |= batchLayers;
            _externalPageDraws[cull] |= pageBatchLayers;
        }

        /// <summary>
        /// Adds the views into which merged page write draws of another group draw in this frame's cull (bit = batch layer of
        /// the view, <see cref="GetBatchLayer"/>).
        /// </summary>
        public void AddExternalMergedDraws(int cull, uint viewBatchLayers)
        {
            if (cull >= 0 && cull < _externalMergedDraws.Length)
                _externalMergedDraws[cull] |= viewBatchLayers;
        }

        #region Instances
        /// <summary>Adds an instance and returns its handle. The change marks the pages under its bounds.</summary>
        public int Add(in LoogaShadowCasterInstance instance)
        {
            if (instance.Mesh == null || instance.Material == null)
                throw new ArgumentException("A caster instance needs a mesh and a material.");

            int slot = _freeSlots.Count > 0 ? _freeSlots.Pop() : _highWater++;
            if (slot >= _capacity)
            {
                Resize(_capacity * 2);
            }

            var key = new BatchKey
            {
                Mesh = instance.Mesh,
                SubMesh = instance.SubMesh,
                Material = instance.Material,
                Flip = instance.LocalToWorld.determinant < 0f,
                TwoSided = instance.TwoSided,
                Layer = Mathf.Clamp(instance.Layer, 0, 31),
                RenderingLayerMask = instance.RenderingLayerMask
            };
            int batchIndex = GetBatch(key);
            AddToBatch(batchIndex);
            EnterCell(slot, batchIndex, instance.WorldBounds);
            _instanceBatches[slot] = batchIndex;
            WriteRecord(slot, batchIndex, instance.LocalToWorld, instance.WorldBounds, instance.Lod);
            InstanceCount++;
            return slot;
        }

        /// <summary>Moves an instance. The change marks the pages under its old and new bounds.</summary>
        public void SetTransform(int handle, Matrix4x4 localToWorld, Bounds worldBounds)
        {
            int batchIndex = _instanceBatches[handle];
            if (batchIndex < 0)
                throw new ArgumentException("The caster handle is not live.", nameof(handle));

            bool flip = localToWorld.determinant < 0f;
            Batch batch = _batches[batchIndex];
            if (flip != batch.Key.Flip)
            {
                batch.Count--;
                BatchKey key = batch.Key;
                key.Flip = flip;
                batchIndex = GetBatch(key);
                AddToBatch(batchIndex);
                _instanceBatches[handle] = batchIndex;
            }

            LeaveCell(handle);
            EnterCell(handle, batchIndex, worldBounds);

            float4 lod = _records[handle * RecordVectors + 9];
            WriteRecord(handle, batchIndex, localToWorld, worldBounds,
                new LoogaShadowCasterLod { Size = lod.x, Lowest = lod.y, Highest = lod.z });
        }

        /// <summary>Removes an instance. The change marks the pages under its bounds.</summary>
        public void Remove(int handle)
        {
            int batchIndex = _instanceBatches[handle];
            if (batchIndex < 0)
                return;

            _batches[batchIndex].Count--;
            LeaveCell(handle);
            _instanceBatches[handle] = -1;
            _records[handle * RecordVectors + 7] = new float4(EmptyMin, math.asfloat(DeadBatch));
            _records[handle * RecordVectors + 8] = new float4(EmptyMax, 0f);
            QueueUpload(handle);
            _freeSlots.Push(handle);
            InstanceCount--;
        }

        /// <summary>
        /// Marks the pages under a world box, for changes that are not instance transforms (terrain edits, material
        /// changes).
        /// </summary>
        public void Invalidate(Bounds worldBounds)
        {
            LogChange(worldBounds.min, worldBounds.max, EmptyMin, EmptyMax);
            LoogaSoft.Instancing.InstanceShadowSplits.NotifyStaticCastersChanged(worldBounds);
        }

        /// <summary>
        /// Marks the pages under the instances of a material, after a change of the material that can change its
        /// shadows (for example alpha clip or the normal inset of a shadow pass).
        /// </summary>
        public void InvalidateMaterial(Material material)
        {
            if (material == null)
                return;

            // A changed shader can add or remove the passes.
            foreach (Batch batch in _batches)
            {
                if (batch.Key.Material == material)
                    SetBatchMaterial(batch);
            }

            // The regions publish in PrepareFrame: a material in many cells publishes their union there.
            for (int index = 0; index < _cells.Length; index++)
            {
                Cell cell = _cells[index];
                if (cell.Count > 0 && _batches[cell.Batch].Key.Material == material)
                {
                    LogChange(cell.Min, cell.Max, EmptyMin, EmptyMax);
                    AddRegion(cell.Min, cell.Max);
                }
            }
        }

        /// <summary>Marks all pages of all trackers.</summary>
        public void InvalidateAll()
        {
            // A gap in the sequence numbers: every tracker is behind the log and redraws all pages.
            long next = ChangeSequence + 1;
            _changes.Clear();
            _changeBase = next;
            LoogaSoft.Instancing.InstanceShadowSplits.NotifyStaticCastersChanged();
        }
        #endregion

        #region Views
        /// <summary>
        /// Takes this frame's uploads (up to <see cref="MaximumUploadsPerFrame"/>) and logs their changes: the old
        /// bounds on the GPU and the new bounds. Call before the dirty page trackers update.
        /// </summary>
        public void PrepareFrame()
        {
            if (_batchesChanged)
            {
                UpdateBatchLayout();
            }

            _frameUploads.Clear();
            int count = Mathf.Min(_pendingUploads.Length, _maximumUploadsPerFrame);
            for (int index = 0; index < count; index++)
            {
                int slot = _pendingUploads[index];
                _uploadQueued[slot] = false;
                _frameUploads.Add(slot);
                float4 newMin = new(_records[slot * RecordVectors + 7].xyz, 0f);
                float4 newMax = new(_records[slot * RecordVectors + 8].xyz, 0f);
                float4 oldMin = _gpuBounds[slot * 2];
                float4 oldMax = _gpuBounds[slot * 2 + 1];
                _gpuBounds[slot * 2] = newMin;
                _gpuBounds[slot * 2 + 1] = newMax;
                if (math.any(oldMin != newMin) || math.any(oldMax != newMax))
                {
                    LogChange(oldMin.xyz, oldMax.xyz, newMin.xyz, newMax.xyz);
                    AddRegion(oldMin.xyz, oldMax.xyz);
                    AddRegion(newMin.xyz, newMax.xyz);
                }
            }

            _pendingUploads.RemoveRange(0, count);
            PublishRegions();
        }

        // The level caches of Looga Shadows redraw the texels under published static caster regions.
        private void AddRegion(float3 boundsMin, float3 boundsMax)
        {
            if (math.any(boundsMin > boundsMax))
                return;

            var bounds = new Bounds();
            bounds.SetMinMax(boundsMin, boundsMax);
            _frameRegions.Add(bounds);
        }

        // Few changes publish one region each. Many changes publish their union: the region ring is small.
        private void PublishRegions()
        {
            if (_frameRegions.Count > MaximumRegionsPerFrame)
            {
                Bounds union = _frameRegions[0];
                foreach (Bounds bounds in _frameRegions)
                {
                    union.Encapsulate(bounds);
                }

                LoogaSoft.Instancing.InstanceShadowSplits.NotifyStaticCastersChanged(union);
            }
            else
            {
                foreach (Bounds bounds in _frameRegions)
                {
                    LoogaSoft.Instancing.InstanceShadowSplits.NotifyStaticCastersChanged(bounds);
                }
            }

            _frameRegions.Clear();
        }

        /// <summary>Removes the views of the last frame. The frame draws casters of all layers.</summary>
        public void BeginViews()
        {
            BeginViews(uint.MaxValue, uint.MaxValue);
        }

        /// <summary>
        /// Removes the views of the last frame and sets the filters of the camera frame, as the engine shadow pass
        /// applies them. A change of a filter must redraw the cached shadows.
        /// </summary>
        /// <param name="cameraCullingMask">The culling mask of the camera. Casters on other layers do not draw.</param>
        /// <param name="shadowRenderingLayers">
        /// The shadow rendering layers of the light, or all bits when URP rendering layers are off.
        /// </param>
        public void BeginViews(uint cameraCullingMask, uint shadowRenderingLayers)
        {
            _viewCount = 0;
            _frameViewLimit = _cullViewLimit;
            System.Array.Clear(_externalDraws, 0, _externalDraws.Length);
            System.Array.Clear(_externalPageDraws, 0, _externalPageDraws.Length);
            System.Array.Clear(_externalMergedDraws, 0, _externalMergedDraws.Length);
            _cameraCullingMask = cameraCullingMask;
            _shadowRenderingLayers = shadowRenderingLayers;
            Array.Clear(_dirtyData, 0, _dirtyData.Length);
            Array.Clear(_viewPageWrites, 0, _viewPageWrites.Length);
        }

        /// <summary>
        /// Adds a view and returns its slot, or -1 when the views are full. A view is one clipmap level.
        /// </summary>
        /// <param name="planes">Culling planes. A caster is in the view when it is on the positive side of each.</param>
        /// <param name="worldToTexelX">World position to global level texel x.</param>
        /// <param name="worldToTexelY">World position to global level texel y.</param>
        /// <param name="firstPage">The first page of the level window, in global page coordinates.</param>
        /// <param name="windowPages">The window size in pages, up to <see cref="MaskRows"/>.</param>
        /// <param name="lodWindow">The world size of the level window, for the LOD bands.</param>
        /// <param name="dirtyRows">The dirty pages: one row per window page row, bit = window page column.</param>
        public int AddView(ReadOnlySpan<Plane> planes, Vector4 worldToTexelX, Vector4 worldToTexelY, Vector2Int firstPage,
            int windowPages, float lodWindow, ReadOnlySpan<ulong> dirtyRows)
        {
            return AddView(planes, worldToTexelX, worldToTexelY, firstPage, windowPages, lodWindow, dirtyRows, false);
        }

        /// <summary>
        /// Adds a view (see the overload without page writes). With pageWrites, the view's batches whose material has a
        /// LoogaShadowPages pass draw only in the view's page lists (<see cref="GetRendererListParams(CullingResults,
        /// int, bool, bool)"/>), and its other batches in its scratch lists.
        /// </summary>
        public int AddView(ReadOnlySpan<Plane> planes, Vector4 worldToTexelX, Vector4 worldToTexelY, Vector2Int firstPage,
            int windowPages, float lodWindow, ReadOnlySpan<ulong> dirtyRows, bool pageWrites)
        {
            if (_viewCount >= MaximumViews)
                return -1;

            int view = _viewCount++;
            _viewPageWrites[view] = pageWrites;
            _viewPageData[view] = new Vector4(-1f, 0f, 0f, 0f);
            _viewLevels[view] = -1;
            for (int plane = 0; plane < PlanesPerView; plane++)
            {
                Plane source = plane < planes.Length ? planes[plane] : new Plane(Vector3.zero, 1f);
                _planeData[view * PlanesPerView + plane] = new Vector4(source.normal.x, source.normal.y, source.normal.z,
                    source.distance);
            }

            _texelXData[view] = worldToTexelX;
            _texelYData[view] = worldToTexelY;
            _infoData[view] = new Vector4(lodWindow, firstPage.x, firstPage.y, Mathf.Clamp(windowPages, 1, MaskRows));
            bool dirty = false;
            Span<ulong> rows = LoogaShadowPageRows.Of(_dirtyData).Slice(view * MaskRows, MaskRows);
            for (int row = 0; row < MaskRows && row < dirtyRows.Length; row++)
            {
                rows[row] = dirtyRows[row];
                dirty |= dirtyRows[row] != 0;
            }

            _viewHasDirtyPages[view] = dirty;
            return view;
        }

        /// <summary>
        /// The GPU cull of a view takes the pages to fill from the page masks (a GPU-owned page table), not the dirty rows
        /// of <see cref="AddView(ReadOnlySpan{Plane}, Vector4, Vector4, Vector2Int, int, float, ReadOnlySpan{ulong}, bool)"/>.
        /// The dirty rows then only plan the draws, so they must hold every page that the masks can hold.
        /// </summary>
        /// <param name="view">The view.</param>
        /// <param name="level">The level of the view's pages in the masks.</param>
        /// <param name="firstPage">The global page of the view's first window page.</param>
        public void SetViewMaskPages(int view, int level, Vector2Int firstPage)
        {
            _viewPageData[view] = new Vector4(level, firstPage.x, firstPage.y, 0f);
        }

        /// <summary>
        /// Merges the page write draws of a view with those of the other views of its cull (one draw for each batch, see
        /// <see cref="LoogaSoft.Instancing.InstanceShadowSplits.MergedPageRenderingLayer"/>). The view must have page writes.
        /// </summary>
        /// <param name="view">The view.</param>
        /// <param name="level">The page level of the view, for the entries of the merged lists.</param>
        public void SetViewMergedLevel(int view, int level)
        {
            _viewLevels[view] = _viewPageWrites[view] &&
                _capacity <= LoogaSoft.Instancing.InstanceShadowSplits.MaximumMergedInstances ? level : -1;
        }

        // The list slots of the views: the merging views of a cull have adjacent slots, of which the first holds their
        // merged lists.
        private void LayoutLists()
        {
            int slot = 0;
            for (int cull = 0; cull * _frameViewLimit < _viewCount; cull++)
            {
                int first = cull * _frameViewLimit;
                int end = Mathf.Min(_viewCount, first + _frameViewLimit);
                int mergedSlot = slot;
                _mergedSlots[cull] = mergedSlot;
                for (int pass = 0; pass < 2; pass++)
                {
                    for (int view = first; view < end; view++)
                    {
                        bool merged = _viewLevels[view] >= 0;
                        if (merged != (pass == 0))
                            continue;

                        _viewLists[view] = new Vector4(slot, merged ? mergedSlot : slot, merged ? _viewLevels[view] : 0f, 0f);
                        slot++;
                    }
                }
            }
        }

        /// <summary>
        /// Plans the indirect draws of the views: a view without dirty pages draws nothing, and a batch draws in a
        /// view only when its bounds touch a dirty page of the view. Call this after the views and before the cull.
        /// </summary>
        public void PlanDraws()
        {
            _drawPlan.Clear();
            _mergedPlan.Clear();
            LayoutLists();
            PlannedViewCount = 0;
            PlannedPageDrawCount = 0;
            PlannedCompatibilityDrawCount = 0;
            Array.Clear(_viewDraws, 0, _viewDraws.Length);
            for (int view = 0; view < _viewCount; view++)
            {
                if (_viewHasDirtyPages[view])
                {
                    PlannedViewCount++;
                }
                _viewData[view * ViewVectors + 0] = _texelXData[view];
                _viewData[view * ViewVectors + 1] = _texelYData[view];
                _viewData[view * ViewVectors + 2] = _infoData[view];
                _viewData[view * ViewVectors + 3] = new float4(_viewHasDirtyPages[view] ? 1f : 0f, 0f, 0f, 0f);
            }

            if (PlannedViewCount == 0 || _tableBatchCount == 0)
                return;

            // The scene's cull runs before the GPU cull and refers to these buffers.
            EnsureViewBuffers();

            LoogaShadowPageRows.Of(_dirtyData).Slice(0, _viewCount * MaskRows).CopyTo(_viewDirty.AsSpan());
            int touchedCount = _viewCount * _tableBatchCount;
            if (_touched.Length < touchedCount)
            {
                _touched.Dispose();
                _touched = new NativeArray<byte>(Mathf.NextPowerOfTwo(touchedCount), Allocator.Persistent);
            }

            if (_mergedCulls.Length < _tableBatchCount)
                _mergedCulls = new int[Mathf.NextPowerOfTwo(_tableBatchCount)];
            else
                Array.Clear(_mergedCulls, 0, _tableBatchCount);
            UnsafeUtility.MemClear(_touched.GetUnsafePtr(), touchedCount);
            new PruneJob
            {
                Cells = _cells.AsArray(),
                Views = _viewData,
                Dirty = _viewDirty,
                ViewCount = _viewCount,
                BatchCount = _tableBatchCount,
                Touched = _touched
            }.Run();
            // Per view: the one-sided batches, then the two-sided batches, each first as scratch draws, then as page
            // writes. Each group is one draw range.
            for (int view = 0; view < _viewCount; view++)
            {
                if (!_viewHasDirtyPages[view])
                    continue;

                // One walk over the touched batches sorts them into the four groups (side, then page writes).
                foreach (List<int> group in _planGroups)
                    group.Clear();
                int firstTouched = view * _tableBatchCount;
                for (int batchIndex = 0; batchIndex < _tableBatchCount; batchIndex++)
                {
                    if (_touched[firstTouched + batchIndex] == 0)
                        continue;

                    Batch batch = _batches[batchIndex];
                    if (batch.Count > 0 && batch.HasPass && PassesFilters(batch.Key))
                        _planGroups[(batch.Key.TwoSided ? 2 : 0) + (WritesPages(view, batch) ? 1 : 0)].Add(batchIndex);
                }

                for (int group = 0; group < _planGroups.Length; group++)
                {
                    int side = group / 2;
                    int pages = group % 2;
                    List<int> batches = _planGroups[group];
                    bool merged = pages == 1 && _viewLevels[view] >= 0;
                    int cull = GetCull(view);
                    foreach (int batchIndex in batches)
                    {
                        if (!merged)
                        {
                            _drawPlan.Add(new int2(view, batchIndex));
                        }
                        else if ((_mergedCulls[batchIndex] & (1 << cull)) == 0)
                        {
                            _mergedCulls[batchIndex] |= 1 << cull;
                            _mergedPlan.Add(new int2(cull * 2 + side, batchIndex));
                        }
                    }

                    if (batches.Count == 0)
                        continue;

                    _viewDraws[view] |= 1 << (side + (merged ? 4 : 2 * pages));
                    if (pages == 1)
                        PlannedPageDrawCount += batches.Count;
                    else if (_viewPageWrites[view])
                        PlannedCompatibilityDrawCount += batches.Count;
                }
            }
        }

        // A batch draws as page writes in a view with page writes when its material has the pass.
        private bool WritesPages(int view, Batch batch)
        {
            return _viewPageWrites[view] && batch.HasPagePass;
        }

        private static bool HasLightMode(Material material, ShaderTagId lightMode)
        {
            Shader shader = material != null ? material.shader : null;
            if (shader == null)
                return false;

            for (int pass = 0; pass < shader.passCount; pass++)
            {
                if (shader.FindPassTagValue(pass, LightModeTag) == lightMode)
                    return true;
            }

            return false;
        }

        // The engine shadow pass draws a renderer only when the camera culls its layer and when its rendering
        // layers meet the light's shadow layers.
        private bool PassesFilters(in BatchKey key)
        {
            return (_cameraCullingMask & (1u << key.Layer)) != 0 && (key.RenderingLayerMask & _shadowRenderingLayers) != 0;
        }

        /// <summary>True when the view has planned draws or draws of other groups.</summary>
        public bool HasDraws(int view)
        {
            return HasDraws(view, false) || HasDraws(view, true);
        }

        /// <summary>
        /// True when the view has planned page write draws of one-sided or of two-sided casters, or page write draws of
        /// other groups in that batch layer.
        /// </summary>
        public bool HasPageDraws(int view, bool twoSided)
        {
            return HasSeparatePageDraws(view, twoSided) || HasMergedPageDraws(view, twoSided);
        }

        /// <summary>
        /// True when merged page write draws of one-sided or of two-sided casters draw into the view
        /// (<see cref="SetViewMergedLevel"/>, <see cref="AddExternalMergedDraws"/>).
        /// </summary>
        public bool HasMergedPageDraws(int view, bool twoSided)
        {
            return view >= 0 && view < _viewCount && ((_viewDraws[view] & (twoSided ? 32 : 16)) != 0 ||
                (_externalMergedDraws[GetCull(view)] & (1u << GetBatchLayer(view, twoSided))) != 0);
        }

        /// <summary>True when the view has page write draws of its own (as <see cref="HasPageDraws"/>).</summary>
        public bool HasSeparatePageDraws(int view, bool twoSided)
        {
            return view >= 0 && view < _viewCount && ((_viewDraws[view] & (twoSided ? 8 : 4)) != 0 ||
                (_externalPageDraws[GetCull(view)] & (1u << GetBatchLayer(view, twoSided))) != 0);
        }

        /// <summary>
        /// True when the view has planned draws of one-sided or of two-sided casters, or draws of other groups in that
        /// batch layer.
        /// </summary>
        public bool HasDraws(int view, bool twoSided)
        {
            return view >= 0 && view < _viewCount && ((_viewDraws[view] & (twoSided ? 2 : 1)) != 0 ||
                (_externalDraws[GetCull(view)] & (1u << GetBatchLayer(view, twoSided))) != 0);
        }

        // True when a world box touches a dirty page of a view. The math matches LoogaCasterCull.
        private static bool TouchesDirtyPage(NativeArray<float4> views, NativeArray<ulong> dirty, int view, float3 boundsMin,
            float3 boundsMax)
        {
            float4 rowX = views[view * ViewVectors + 0];
            float4 rowY = views[view * ViewVectors + 1];
            float4 info = views[view * ViewVectors + 2];
            float3 center = (boundsMin + boundsMax) * 0.5f;
            float3 extent = (boundsMax - boundsMin) * 0.5f;
            float2 texel = new(math.dot(rowX.xyz, center) + rowX.w, math.dot(rowY.xyz, center) + rowY.w);
            float2 reach = new(math.dot(math.abs(rowX.xyz), extent), math.dot(math.abs(rowY.xyz), extent));
            var firstPage = new int2((int)info.y, (int)info.z);
            int2 first = (int2)math.floor((texel - reach) / LoogaShadowPageStatistics.PageTexels) - firstPage;
            int2 last = (int2)math.floor((texel + reach) / LoogaShadowPageStatistics.PageTexels) - firstPage;
            int window = (int)info.w;
            if (last.x < 0 || last.y < 0 || first.x >= window || first.y >= window)
                return false;

            first = math.max(first, 0);
            last = math.min(last, window - 1);
            ulong bits = LoogaShadowPageRows.Range(first.x, last.x - first.x + 1);
            for (int row = first.y; row <= last.y; row++)
            {
                if ((dirty[view * MaskRows + row] & bits) != 0)
                    return true;
            }

            return false;
        }

        // Marks each (view, batch) pair with an occupied cell that touches a dirty page of the view.
        [BurstCompile]
        private struct PruneJob : IJob
        {
            [ReadOnly] public NativeArray<Cell> Cells;
            [ReadOnly] public NativeArray<float4> Views;
            [ReadOnly] public NativeArray<ulong> Dirty;
            public int ViewCount;
            public int BatchCount;
            public NativeArray<byte> Touched;

            public void Execute()
            {
                for (int index = 0; index < Cells.Length; index++)
                {
                    Cell cell = Cells[index];
                    if (cell.Count <= 0 || cell.Batch >= BatchCount)
                        continue;

                    for (int view = 0; view < ViewCount; view++)
                    {
                        int touched = view * BatchCount + cell.Batch;
                        if (Views[view * ViewVectors + 3].x == 0f || Touched[touched] != 0)
                            continue;

                        if (TouchesDirtyPage(Views, Dirty, view, cell.Min, cell.Max))
                        {
                            Touched[touched] = 1;
                        }
                    }
                }
            }
        }
        #endregion

        #region Record
        /// <summary>
        /// Uploads the changed instances and the batch table. Call once per frame after <see cref="PlanDraws"/> and
        /// before <see cref="RecordCull"/>.
        /// </summary>
        public void RecordUpload(CommandBuffer cmd)
        {
            if (!IsSupported)
                return;

            ReleaseRetired();
            if (_growPending)
            {
                RecordGrow(cmd);
            }

            if (_tableUploadPending)
            {
                _tableUploadPending = false;
                cmd.SetBufferData(_batchTable, _batchTableData);
            }

            int count = _frameUploads.Length;
            if (count == 0)
                return;

            EnsureUploadBuffer(count);
            NativeArray<float4> upload = _uploads.LockBufferForWrite<float4>(0, count * RecordVectors);
            new CopyRecordsJob
            {
                Indices = _frameUploads.AsArray(),
                Records = _records,
                Upload = upload
            }.Schedule(count, GroupSize).Complete();
            _uploads.UnlockBufferAfterWrite<float4>(count * RecordVectors);
            _frameUploads.Clear();

            cmd.SetComputeBufferParam(_shader, _scatterKernel, UploadsId, _uploads);
            cmd.SetComputeIntParam(_shader, UploadCountId, count);
            cmd.SetComputeIntParam(_shader, CapacityId, _capacity);
            cmd.SetComputeBufferParam(_shader, _scatterKernel, InstanceDataId, _instanceData);
            cmd.SetComputeBufferParam(_shader, _scatterKernel, BoundsOutputId, _bounds);
            cmd.SetComputeBufferParam(_shader, _scatterKernel, LodsOutputId, _lods);
            cmd.DispatchCompute(_shader, _scatterKernel, (count + GroupSize - 1) / GroupSize, 1, 1);
        }

        /// <summary>Culls the instances of the views into the indirect arguments and visible lists.</summary>
        public void RecordCull(CommandBuffer cmd)
        {
            RecordCull(cmd, null, 0);
        }

        /// <summary>
        /// Culls the instances of the views into the indirect arguments and visible lists. pageMasks: the page masks of a
        /// GPU-owned page table, with the pages to fill from word fillWord (<see cref="SetViewMaskPages"/>), or null.
        /// pageRects: the texels that each page to fill fills (LoogaShadowGpuPages.PageRects), or null; with them a view
        /// with mask pages draws a caster only over those texels.
        /// </summary>
        public void RecordCull(CommandBuffer cmd, GraphicsBuffer pageMasks, int fillWord, GraphicsBuffer pageRects = null)
        {
            if (!IsSupported || _viewCount == 0 || _tableBatchCount == 0)
                return;

            EnsureViewBuffers();
            cmd.SetBufferData(_dirty, _dirtyData);
            bool rects = pageMasks != null && pageRects != null;
            cmd.SetComputeIntParam(_shader, PageRectsEnabledId, rects ? 1 : 0);
            // Without rects the cull reads no rect: the dirty rows stand in for the binding.
            cmd.SetComputeBufferParam(_shader, _cullKernel, PageRectsId, rects ? pageRects : _dirty);
            if (pageMasks != null)
            {
                cmd.SetComputeVectorArrayParam(_shader, ViewPagesId, _viewPageData);
                cmd.SetComputeVectorArrayParam(_shader, ViewInfoId, _infoData);
                cmd.SetComputeIntParam(_shader, ViewCountId, _viewCount);
                cmd.SetComputeIntParam(_shader, FillWordId, fillWord);
                cmd.SetComputeBufferParam(_shader, _viewPagesKernel, PageMasksId, pageMasks);
                cmd.SetComputeBufferParam(_shader, _viewPagesKernel, DirtyOutputId, _dirty);
                cmd.DispatchCompute(_shader, _viewPagesKernel, (_viewCount * MaskRows + GroupSize - 1) / GroupSize, 1, 1);
            }

            cmd.SetComputeVectorArrayParam(_shader, ViewPlanesId, _planeData);
            cmd.SetComputeVectorArrayParam(_shader, ViewTexelXId, _texelXData);
            cmd.SetComputeVectorArrayParam(_shader, ViewTexelYId, _texelYData);
            cmd.SetComputeVectorArrayParam(_shader, ViewInfoId, _infoData);
            cmd.SetComputeIntParam(_shader, ViewCountId, _viewCount);
            cmd.SetComputeIntParam(_shader, InstanceCountId, _highWater);
            cmd.SetComputeIntParam(_shader, BatchCountId, _tableBatchCount);
            cmd.SetComputeVectorArrayParam(_shader, ViewListsId, _viewLists);
            cmd.SetComputeBufferParam(_shader, _clearArgsKernel, BatchesId, _batchTable);
            cmd.SetComputeBufferParam(_shader, _clearArgsKernel, ArgsId, _args);
            cmd.DispatchCompute(_shader, _clearArgsKernel,
                (_viewCount * _tableBatchCount + GroupSize - 1) / GroupSize, 1, 1);
            if (_highWater == 0)
                return;

            cmd.SetComputeBufferParam(_shader, _cullKernel, DirtyId, _dirty);
            cmd.SetComputeBufferParam(_shader, _cullKernel, BoundsId, _bounds);
            cmd.SetComputeBufferParam(_shader, _cullKernel, LodsId, _lods);
            cmd.SetComputeBufferParam(_shader, _cullKernel, BatchesId, _batchTable);
            cmd.SetComputeBufferParam(_shader, _cullKernel, ArgsId, _args);
            cmd.SetComputeBufferParam(_shader, _cullKernel, VisibleId, _visible);
            cmd.DispatchCompute(_shader, _cullKernel, (_highWater + GroupSize - 1) / GroupSize, 1, 1);
        }

        /// <summary>The indirect arguments (5 words per view and batch), for diagnostics.</summary>
        public GraphicsBuffer Arguments => _args;
        #endregion

        #region Culling
        /// <summary>
        /// Gets the culling parameters of the scene's first cull (see the overload with a cull index).
        /// </summary>
        public bool TryGetCullingParameters(out ScriptableCullingParameters parameters)
        {
            return TryGetCullingParameters(0, out parameters);
        }

        /// <summary>
        /// Gets the culling parameters of one cull of the scene (<see cref="CullCount"/>). Cull them with
        /// <c>ScriptableRenderContext.Cull</c> or <c>CullContextData.Cull</c> after <see cref="PlanDraws"/>. The cull
        /// emits the planned draws of its views.
        /// </summary>
        public bool TryGetCullingParameters(int cull, out ScriptableCullingParameters parameters)
        {
            if (!GetCullCamera(cull).TryGetCullingParameters(out parameters))
                return false;

            parameters.cullingMask = 1u << _cullLayer;
            parameters.cullingOptions = CullingOptions.ForceEvenIfCameraIsNotActive;
            return true;
        }

        /// <summary>The renderer list of a view: the ShadowCaster passes of the view's one-sided planned draws.</summary>
        public RendererListParams GetRendererListParams(CullingResults cullResults, int view)
        {
            return GetRendererListParams(cullResults, view, false);
        }

        /// <summary>
        /// The renderer list of a view: the ShadowCaster passes of the view's one-sided or two-sided planned draws.
        /// The two-sided list draws with no face culling. cullResults must come from the view's cull
        /// (<see cref="GetCull"/>). Create the list during the frame's recording.
        /// </summary>
        public RendererListParams GetRendererListParams(CullingResults cullResults, int view, bool twoSided)
        {
            return GetRendererListParams(cullResults, view, twoSided, false);
        }

        /// <summary>
        /// The renderer list of a view: with pageWrites, the LoogaShadowPages passes of the view's page write draws
        /// (<see cref="HasPageDraws"/>); else the ShadowCaster passes of its other draws, as the overload without it.
        /// </summary>
        public RendererListParams GetRendererListParams(CullingResults cullResults, int view, bool twoSided, bool pageWrites)
        {
            return GetRendererListParams(cullResults, GetCull(view), 1u << GetBatchLayer(view, twoSided), twoSided,
                pageWrites);
        }

        /// <summary>
        /// The renderer list of several views of one cull (<see cref="GetCull"/>): the draws of the batch layers in
        /// batchLayers (<see cref="GetBatchLayer"/>, all one-sided or all two-sided). Each Unity renderer list prepares
        /// its draws from the cull's whole output, so one list for the views that share a view and projection (the
        /// page writes of one level) costs less CPU than one list per view.
        /// </summary>
        public RendererListParams GetRendererListParams(CullingResults cullResults, int cull, uint batchLayers,
            bool twoSided, bool pageWrites)
        {
            return CreateListParams(cullResults, cull, batchLayers, twoSided, pageWrites,
                pageWrites ? PageWriteRenderingLayer : ~(PageWriteRenderingLayer | MergedPageRenderingLayer));
        }

        /// <summary>
        /// The renderer list of the merged page write draws of a cull: of its fill views, or of its other views.
        /// </summary>
        public RendererListParams GetMergedListParams(CullingResults cullResults, int cull, bool fill, bool twoSided)
        {
            return CreateListParams(cullResults, cull,
                1u << LoogaSoft.Instancing.InstanceShadowSplits.GetMergedPageBatchLayer(fill, twoSided), twoSided, true,
                MergedPageRenderingLayer);
        }

        private RendererListParams CreateListParams(CullingResults cullResults, int cull, uint batchLayers,
            bool twoSided, bool pageWrites, uint renderingLayers)
        {
            // As the engine shadow lists: draws grouped by state. In emission order (SortingCriteria.None), Looga
            // Instancing's level views cost about 0.13 ms more GPU time (Kubera review pose, 4 levels).
            var sorting = new SortingSettings(GetCullCamera(cull))
            {
                criteria = SortingCriteria.OptimizeStateChanges
            };
            var drawing = new DrawingSettings(pageWrites ? PageWriteTag : ShadowCasterTag, sorting)
            {
                enableInstancing = true,
#if !UNITY_6000_7_OR_NEWER
                enableDynamicBatching = false,
#endif
                perObjectData = PerObjectData.None
            };
            var filtering = new FilteringSettings(RenderQueueRange.all, 1 << _cullLayer)
            {
                batchLayerMask = batchLayers,
                renderingLayerMask = renderingLayers
            };
            var parameters = new RendererListParams(cullResults, drawing, filtering);
            if (!twoSided)
                return parameters;

            // As the engine shadow pass for ShadowCastingMode.TwoSided: the pass state with culling off. The block
            // applies to every pass (no tag value).
            var cullOff = new RenderStateBlock(RenderStateMask.Raster) { rasterState = new RasterState(CullMode.Off) };
            var tagValues = new NativeArray<ShaderTagId>(1, Allocator.Temp);
            tagValues[0] = ShaderTagId.none;
            var stateBlocks = new NativeArray<RenderStateBlock>(1, Allocator.Temp);
            stateBlocks[0] = cullOff;
            parameters.tagValues = tagValues;
            parameters.stateBlocks = stateBlocks;
            parameters.isPassTagName = false;
            return parameters;
        }

        private static readonly Unity.Profiling.ProfilerMarker CommandsMarker = new("Looga Shadows Caster Scene Commands");

        private JobHandle OnPerformCulling(BatchRendererGroup group, BatchCullingContext context,
            BatchCullingOutput output, IntPtr userContext)
        {
            using Unity.Profiling.ProfilerMarker.AutoScope scope = CommandsMarker.Auto();
            if (_drawPlan.Count == 0 && _mergedPlan.Count == 0)
                return default;
            int cull = -1;
            EntityId viewId = LoogaSoft.Instancing.InstanceShadowSplits.ViewEntityId(context.viewID);
            for (int index = 0; index < _cullCameras.Count; index++)
            {
                if (_cullCameras[index] != null && _cullCameras[index].GetEntityId() == viewId)
                    cull = index;
            }
            if (cull < 0)
                return default;

            var result = (BatchCullingOutputDrawCommands*)output.drawCommands.GetUnsafePtr();
            *result = default;
            result->indirectDrawCommands = Allocate<BatchDrawCommandIndirect>(_drawPlan.Count + _mergedPlan.Count);
            // Per view: one-sided and two-sided, each as scratch draws and as page writes. Two ranges of merged draws.
            result->drawRanges = Allocate<BatchDrawRange>(_frameViewLimit * 4 + 2);
            int command = 0;
            int written = 0;
            for (int side = 0; side < 2; side++)
            {
                int begin = written;
                foreach (int2 draw in _mergedPlan)
                {
                    if (draw.x == cull * 2 + side)
                        result->indirectDrawCommands[written++] = GetDraw(draw.y, _mergedSlots[cull]);
                }

                if (written > begin)
                {
                    result->drawRanges[result->drawRangeCount++] = GetRange(begin, written - begin,
                        LoogaSoft.Instancing.InstanceShadowSplits.GetMergedPageBatchLayer(true, side == 1),
                        MergedPageRenderingLayer, side == 1);
                }
            }

            while (command < _drawPlan.Count)
            {
                int view = _drawPlan[command].x;
                // The draws of the views of the other culls.
                if (GetCull(view) != cull)
                {
                    command++;
                    continue;
                }

                bool twoSided = _batches[_drawPlan[command].y].Key.TwoSided;
                bool pages = WritesPages(view, _batches[_drawPlan[command].y]);
                int begin = written;
                for (; command < _drawPlan.Count && _drawPlan[command].x == view &&
                    _batches[_drawPlan[command].y].Key.TwoSided == twoSided &&
                    WritesPages(view, _batches[_drawPlan[command].y]) == pages; command++)
                {
                    result->indirectDrawCommands[written++] =
                        GetDraw(_drawPlan[command].y, (int)(pages ? _viewLists[view].y : _viewLists[view].x));
                }

                result->drawRanges[result->drawRangeCount++] = GetRange(begin, written - begin, GetBatchLayer(view, twoSided),
                    pages ? PageWriteRenderingLayer : ~(PageWriteRenderingLayer | MergedPageRenderingLayer), twoSided);
            }

            result->indirectDrawCommandCount = written;
            return default;
        }

        // The draw of a batch from a list slot.
        private BatchDrawCommandIndirect GetDraw(int batchIndex, int list)
        {
            Batch batch = _batches[batchIndex];
            return new BatchDrawCommandIndirect
            {
                batchID = _batchId,
                meshID = batch.MeshId,
                materialID = batch.MaterialId,
                flags = batch.Key.Flip ? BatchDrawCommandFlags.FlipWinding : BatchDrawCommandFlags.None,
                splitVisibilityMask = 0xff,
                topology = MeshTopology.Triangles,
                visibleOffset = (uint)(batch.VisibleOffset * MaximumViews + list * batch.Capacity),
                visibleInstancesBufferHandle = _visible.bufferHandle,
                visibleInstancesBufferWindowSizeBytes = 0,
                indirectArgsBufferHandle = _args.bufferHandle,
                indirectArgsBufferOffset =
                    (uint)((list * _tableBatchCount + batchIndex) * GraphicsBuffer.IndirectDrawIndexedArgs.size)
            };
        }

        private BatchDrawRange GetRange(int begin, int count, int batchLayer, uint renderingLayers, bool twoSided)
        {
            return new BatchDrawRange
            {
                drawCommandsType = BatchDrawCommandType.Indirect,
                drawCommandsBegin = (uint)begin,
                drawCommandsCount = (uint)count,
                filterSettings = new BatchFilterSettings
                {
                    layer = (byte)_cullLayer,
                    batchLayer = (byte)batchLayer,
                    renderingLayerMask = renderingLayers,
                    sceneCullingMask = ulong.MaxValue,
                    shadowCastingMode = twoSided ? ShadowCastingMode.TwoSided : ShadowCastingMode.On,
                    receiveShadows = false,
                    motionMode = MotionVectorGenerationMode.Camera
                }
            };
        }

        private static T* Allocate<T>(int count) where T : unmanaged
        {
            return (T*)UnsafeUtility.Malloc(UnsafeUtility.SizeOf<T>() * Mathf.Max(1, count), UnsafeUtility.AlignOf<T>(),
                Allocator.TempJob);
        }
        #endregion

        #region Change log
        private static readonly float3 EmptyMin = new(float.MaxValue);
        private static readonly float3 EmptyMax = new(float.MinValue);

        internal void Register(LoogaShadowDirtyPages tracker)
        {
            if (!_trackers.Contains(tracker))
            {
                _trackers.Add(tracker);
            }
        }

        internal void Unregister(LoogaShadowDirtyPages tracker)
        {
            _trackers.Remove(tracker);
        }

        // The changes after a sequence number. False when the log no longer holds them (the tracker must redraw all).
        internal bool TryGetChanges(long sequence, out NativeArray<float4> changes)
        {
            changes = default;
            if (sequence < _changeBase)
                return false;

            int first = (int)(sequence - _changeBase) * 4;
            changes = _changes.AsArray().GetSubArray(first, _changes.Length - first);
            return true;
        }

        /// <summary>Removes the logged changes that every dirty page tracker has read.</summary>
        public void TrimChanges()
        {
            long oldest = ChangeSequence;
            foreach (LoogaShadowDirtyPages tracker in _trackers)
            {
                oldest = Math.Min(oldest, Math.Max(tracker.Sequence, _changeBase));
            }

            int removed = (int)(oldest - _changeBase);
            if (removed <= 0)
                return;

            _changes.RemoveRange(0, removed * 4);
            _changeBase = oldest;
        }

        private void LogChange(float3 oldMin, float3 oldMax, float3 newMin, float3 newMax)
        {
            if (_changes.Length / 4 >= MaximumLoggedChanges)
            {
                InvalidateAll();
                return;
            }

            _changes.Add(new float4(oldMin, 0f));
            _changes.Add(new float4(oldMax, 0f));
            _changes.Add(new float4(newMin, 0f));
            _changes.Add(new float4(newMax, 0f));
        }
        #endregion

        #region Storage
        private int GetBatch(BatchKey key)
        {
            if (_batchIndices.TryGetValue(key, out int index))
                return index;

            Mesh mesh = key.Mesh;
            int subMesh = key.SubMesh;
            EnsureGroup();
            index = _batches.Count;
            var batch = new Batch
            {
                Key = key,
                MeshId = _group.RegisterMesh(mesh),
                IndexCount = mesh.GetIndexCount(subMesh),
                IndexStart = mesh.GetIndexStart(subMesh),
                BaseVertex = (uint)mesh.GetBaseVertex(subMesh)
            };
            SetBatchMaterial(batch);
            _batches.Add(batch);
            _batchIndices.Add(key, index);
            _batchesChanged = true;
            return index;
        }

        // The material that draws a batch and its passes. The register count of a replaced material stays until the group goes.
        private void SetBatchMaterial(Batch batch)
        {
            Material material = batch.Key.Material;
            Material drawn = GetPageCaster(material);
            if (batch.DrawnMaterial != drawn)
            {
                batch.DrawnMaterial = drawn;
                batch.MaterialId = _group.RegisterMaterial(drawn);
            }

            batch.HasPass = material.FindPass("ShadowCaster") >= 0;
            batch.HasPagePass = HasLightMode(drawn, PageWriteTag);
        }

        // The shaders of URP whose casters are the plain mesh with URP's shadow bias, as the page pass of LoogaSoft/Lit.
        private static readonly string[] PlainCasterShaders =
        {
            "Universal Render Pipeline/Lit", "Universal Render Pipeline/Simple Lit", "Universal Render Pipeline/Complex Lit",
            "Universal Render Pipeline/Baked Lit"
        };

        // LoogaSoft/Lit materials for the plain casters, per cull mode.
        private readonly Dictionary<int, Material> _pageCasters = new();

        // A caster without a LoogaShadowPages pass needs a scratch target of a whole level in each frame that fills a page near
        // it. An opaque material of a URP shader casts as LoogaSoft/Lit does, so that shader draws it into the pages.
        // Alpha clipped materials and other shaders keep the compatibility path.
        private Material GetPageCaster(Material material)
        {
            if (material.shader == null || HasLightMode(material, PageWriteTag) ||
                material.FindPass("ShadowCaster") < 0 || Array.IndexOf(PlainCasterShaders, material.shader.name) < 0 ||
                material.IsKeywordEnabled("_ALPHATEST_ON") || material.HasProperty("_AlphaClip") && material.GetFloat("_AlphaClip") > 0.5f)
            {
                return material;
            }

            int cull = material.HasProperty("_Cull") ? (int)material.GetFloat("_Cull") : (int)CullMode.Back;
            if (_pageCasters.TryGetValue(cull, out Material caster) && caster != null)
                return caster;

            Shader shader = Shader.Find("LoogaSoft/Lit");
            if (shader == null)
                return material;

            caster = new Material(shader) { name = "Looga Shadow Page Caster", hideFlags = HideFlags.HideAndDontSave };
            caster.SetFloat("_Cull", cull);
            _pageCasters[cull] = caster;
            return caster;
        }

        private void AddToBatch(int batchIndex)
        {
            Batch batch = _batches[batchIndex];
            batch.Count++;
            if (batch.Count <= batch.Capacity)
                return;

            // A batch's visible range holds its capacity; growing it moves the ranges of the later batches.
            batch.Capacity = Mathf.Max(16, Mathf.NextPowerOfTwo(batch.Count));
            _batchesChanged = true;
        }

        private void EnterCell(int slot, int batchIndex, Bounds bounds)
        {
            float3 boundsMin = bounds.min;
            float3 boundsMax = bounds.max;
            var key = new int4(batchIndex, (int3)math.floor((boundsMin + boundsMax) * (0.5f / CellSize)));
            if (!_cellIndices.TryGetValue(key, out int index))
            {
                index = _cells.Length;
                _cells.Add(new Cell { Batch = batchIndex });
                _cellIndices.Add(key, index);
            }

            Cell cell = _cells[index];
            cell.Min = cell.Count == 0 ? boundsMin : math.min(cell.Min, boundsMin);
            cell.Max = cell.Count == 0 ? boundsMax : math.max(cell.Max, boundsMax);
            cell.Count++;
            _cells[index] = cell;
            _instanceCells[slot] = key;
        }

        private void LeaveCell(int slot)
        {
            if (!_cellIndices.TryGetValue(_instanceCells[slot], out int index))
                return;

            Cell cell = _cells[index];
            cell.Count--;
            _cells[index] = cell;
        }

        private void WriteRecord(int slot, int batchIndex, Matrix4x4 localToWorld, Bounds bounds, LoogaShadowCasterLod lod)
        {
            int record = slot * RecordVectors;
            _records[record] = new float4(math.asfloat((uint)slot), 0f, 0f, 0f);
            WriteMatrix(record + 1, localToWorld);
            WriteMatrix(record + 4, localToWorld.inverse);
            _records[record + 7] = new float4(bounds.min, math.asfloat((uint)batchIndex));
            _records[record + 8] = new float4(bounds.max, 0f);
            _records[record + 9] = new float4(lod.Size, lod.Lowest, lod.Highest, 0f);
            QueueUpload(slot);
        }

        // DOTS float3x4 order: the three rows of the first three columns, then the translation (column major).
        private void WriteMatrix(int vector, Matrix4x4 matrix)
        {
            _records[vector + 0] = new float4(matrix.m00, matrix.m10, matrix.m20, matrix.m01);
            _records[vector + 1] = new float4(matrix.m11, matrix.m21, matrix.m02, matrix.m12);
            _records[vector + 2] = new float4(matrix.m22, matrix.m03, matrix.m13, matrix.m23);
        }

        private void QueueUpload(int slot)
        {
            if (_uploadQueued[slot])
                return;

            _uploadQueued[slot] = true;
            _pendingUploads.Add(slot);
        }

        // Grows the CPU and GPU instance storage. The next upload copies the GPU data into the new buffers.
        private void Resize(int capacity)
        {
            var records = new NativeArray<float4>(capacity * RecordVectors, Allocator.Persistent);
            var batches = new NativeArray<int>(capacity, Allocator.Persistent);
            var queued = new NativeArray<bool>(capacity, Allocator.Persistent);
            var gpuBounds = new NativeArray<float4>(capacity * 2, Allocator.Persistent);
            var instanceCells = new NativeArray<int4>(capacity, Allocator.Persistent);
            for (int slot = 0; slot < capacity; slot++)
            {
                batches[slot] = -1;
                records[slot * RecordVectors + 7] = new float4(EmptyMin, math.asfloat(DeadBatch));
                records[slot * RecordVectors + 8] = new float4(EmptyMax, 0f);
                gpuBounds[slot * 2] = new float4(EmptyMin, 0f);
                gpuBounds[slot * 2 + 1] = new float4(EmptyMax, 0f);
            }

            if (_records.IsCreated)
            {
                NativeArray<float4>.Copy(_records, records, _records.Length);
                NativeArray<int>.Copy(_instanceBatches, batches, _instanceBatches.Length);
                NativeArray<bool>.Copy(_uploadQueued, queued, _uploadQueued.Length);
                NativeArray<float4>.Copy(_gpuBounds, gpuBounds, _gpuBounds.Length);
                NativeArray<int4>.Copy(_instanceCells, instanceCells, _instanceCells.Length);
                _instanceCells.Dispose();
                _records.Dispose();
                _instanceBatches.Dispose();
                _uploadQueued.Dispose();
                _gpuBounds.Dispose();
            }

            _records = records;
            _instanceBatches = batches;
            _uploadQueued = queued;
            _gpuBounds = gpuBounds;
            _instanceCells = instanceCells;

            if (!_growPending)
            {
                // The current buffers hold the GPU data: they are the source of the copy.
                _growPending = true;
                _growSourceData = _instanceData;
                _growSourceBounds = _bounds;
                _growSourceLods = _lods;
                _growSourceCapacity = _instanceData != null ? _capacity : 0;
            }
            else
            {
                // The current buffers got no data (no upload since the last resize).
                Retire(_instanceData);
                Retire(_bounds);
                Retire(_lods);
            }

            _capacity = capacity;
            int instanceWords = (HeaderBytes + capacity * MatrixBytes * 2) / 4;
            _instanceData = new GraphicsBuffer(GraphicsBuffer.Target.Raw, instanceWords, 4)
            {
                name = "Looga Shadow Caster Instances"
            };
            _instanceData.SetData(new uint[HeaderBytes / 4]);
            _bounds = new GraphicsBuffer(GraphicsBuffer.Target.Structured, capacity * 2, 16)
            {
                name = "Looga Shadow Caster Bounds"
            };
            _lods = new GraphicsBuffer(GraphicsBuffer.Target.Structured, capacity, 16)
            {
                name = "Looga Shadow Caster LODs"
            };
            if (_group != null)
            {
                AddGroupBatch();
            }
        }

        // Copies the instances of the grow source into the new buffers and marks the new slots dead.
        private void RecordGrow(CommandBuffer cmd)
        {
            _growPending = false;
            _dummyRaw ??= new GraphicsBuffer(GraphicsBuffer.Target.Raw, 64, 4) { name = "Looga Shadow Caster Dummy" };
            _dummyStructured ??= new GraphicsBuffer(GraphicsBuffer.Target.Structured, 4, 16)
            {
                name = "Looga Shadow Caster Dummy"
            };
            cmd.SetComputeIntParam(_shader, CapacityId, _capacity);
            cmd.SetComputeIntParam(_shader, OldCapacityId, _growSourceCapacity);
            cmd.SetComputeBufferParam(_shader, _growKernel, OldInstanceDataId, _growSourceData ?? _dummyRaw);
            cmd.SetComputeBufferParam(_shader, _growKernel, OldBoundsId, _growSourceBounds ?? _dummyStructured);
            cmd.SetComputeBufferParam(_shader, _growKernel, OldLodsId, _growSourceLods ?? _dummyStructured);
            cmd.SetComputeBufferParam(_shader, _growKernel, InstanceDataId, _instanceData);
            cmd.SetComputeBufferParam(_shader, _growKernel, BoundsOutputId, _bounds);
            cmd.SetComputeBufferParam(_shader, _growKernel, LodsOutputId, _lods);
            cmd.DispatchCompute(_shader, _growKernel, (_capacity + GroupSize - 1) / GroupSize, 1, 1);
            Retire(_growSourceData);
            Retire(_growSourceBounds);
            Retire(_growSourceLods);
            _growSourceData = null;
            _growSourceBounds = null;
            _growSourceLods = null;
        }

        // Releases a buffer a few frames later, after the GPU commands that use it ran.
        private void Retire(GraphicsBuffer buffer)
        {
            if (buffer != null)
            {
                _retired.Add((buffer, 4));
            }
        }

        private void ReleaseRetired()
        {
            for (int index = _retired.Count - 1; index >= 0; index--)
            {
                (GraphicsBuffer buffer, int frames) = _retired[index];
                if (frames > 1)
                {
                    _retired[index] = (buffer, frames - 1);
                    continue;
                }

                buffer.Release();
                _retired.RemoveAt(index);
            }
        }

        private void EnsureGroup()
        {
            if (_group != null)
                return;

            _group = new BatchRendererGroup(OnPerformCulling, IntPtr.Zero);
            _group.SetEnabledViewTypes(new[] { BatchCullingViewType.Camera });
            AddGroupBatch();
        }

        private void AddGroupBatch()
        {
            if (_batchId != BatchID.Null)
            {
                _group.RemoveBatch(_batchId);
            }

            var metadata = new NativeArray<MetadataValue>(2, Allocator.Temp);
            metadata[0] = new MetadataValue { NameID = ObjectToWorldId, Value = PerInstanceBit | HeaderBytes };
            metadata[1] = new MetadataValue
            {
                NameID = WorldToObjectId,
                Value = PerInstanceBit | (uint)(HeaderBytes + _capacity * MatrixBytes)
            };
            _batchId = _group.AddBatch(metadata, _instanceData.bufferHandle);
            metadata.Dispose();
        }

        // Gives each batch its visible range (its capacity) and builds the batch table.
        private void UpdateBatchLayout()
        {
            _batchesChanged = false;
            int offset = 0;
            var table = new uint[Mathf.Max(1, _batches.Count) * 8];
            for (int index = 0; index < _batches.Count; index++)
            {
                Batch batch = _batches[index];
                batch.VisibleOffset = offset;
                offset += batch.Capacity;
                table[index * 8 + 0] = (uint)batch.VisibleOffset;
                table[index * 8 + 1] = batch.IndexCount;
                table[index * 8 + 2] = batch.IndexStart;
                table[index * 8 + 3] = batch.BaseVertex;
                table[index * 8 + 4] = (uint)batch.Capacity;
                table[index * 8 + 5] = batch.HasPagePass ? 1u : 0u;
            }

            _visibleStride = Mathf.Max(1, offset);
            _tableBatchCount = _batches.Count;
            if (_batchTable == null || _batchTable.count < table.Length / 4)
            {
                _batchTable?.Release();
                _batchTable = new GraphicsBuffer(GraphicsBuffer.Target.Structured,
                    Mathf.NextPowerOfTwo(table.Length / 4), 16) { name = "Looga Shadow Caster Batches" };
            }

            _batchTableData = table;
            _tableUploadPending = true;
        }

        private void EnsureUploadBuffer(int count)
        {
            if (_uploads != null && _uploads.count >= count * RecordVectors)
                return;

            _uploads?.Release();
            _uploads = new GraphicsBuffer(GraphicsBuffer.Target.Structured, GraphicsBuffer.UsageFlags.LockBufferForWrite,
                Mathf.NextPowerOfTwo(count) * RecordVectors, 16) { name = "Looga Shadow Caster Uploads" };
        }

        private void EnsureViewBuffers()
        {
            int argsWords = MaximumViews * Mathf.Max(1, _tableBatchCount) * 5;
            if (_args == null || _args.count < argsWords)
            {
                _args?.Release();
                _args = new GraphicsBuffer(GraphicsBuffer.Target.Raw | GraphicsBuffer.Target.IndirectArguments,
                    Mathf.NextPowerOfTwo(argsWords), 4) { name = "Looga Shadow Caster Arguments" };
            }

            int visibleWords = MaximumViews * _visibleStride;
            if (_visible == null || _visible.count < visibleWords)
            {
                _visible?.Release();
                _visible = new GraphicsBuffer(GraphicsBuffer.Target.Raw, Mathf.NextPowerOfTwo(visibleWords), 4)
                {
                    name = "Looga Shadow Caster Visible"
                };
            }

            _dirty ??= new GraphicsBuffer(GraphicsBuffer.Target.Structured, _dirtyData.Length, 4)
            {
                name = "Looga Shadow Caster Dirty Pages"
            };
        }

        /// <summary>Releases the GPU buffers, the group and the cull cameras.</summary>
        public void Dispose()
        {
            _group?.Dispose();
            _group = null;
            foreach (Material caster in _pageCasters.Values)
                CoreUtils.Destroy(caster);
            _pageCasters.Clear();
            foreach (Camera camera in _cullCameras)
            {
                if (camera != null)
                    CoreUtils.Destroy(camera.gameObject);
            }
            _cullCameras.Clear();
            _instanceData?.Release();
            _bounds?.Release();
            _lods?.Release();
            _growSourceData?.Release();
            _growSourceBounds?.Release();
            _growSourceLods?.Release();
            _dummyRaw?.Release();
            _dummyStructured?.Release();
            foreach ((GraphicsBuffer buffer, int _) in _retired)
            {
                buffer.Release();
            }
            _retired.Clear();
            _uploads?.Release();
            _batchTable?.Release();
            _args?.Release();
            _visible?.Release();
            _dirty?.Release();
            if (_records.IsCreated)
            {
                _records.Dispose();
                _instanceBatches.Dispose();
                _uploadQueued.Dispose();
                _gpuBounds.Dispose();
                _instanceCells.Dispose();
            }

            if (_cells.IsCreated)
            {
                _cells.Dispose();
                _cellIndices.Dispose();
                _viewData.Dispose();
                _viewDirty.Dispose();
                _touched.Dispose();
            }

            if (_pendingUploads.IsCreated)
            {
                _pendingUploads.Dispose();
            }
            if (_frameUploads.IsCreated)
            {
                _frameUploads.Dispose();
            }
            if (_changes.IsCreated)
            {
                _changes.Dispose();
            }
        }
        #endregion

        [BurstCompile]
        private struct CopyRecordsJob : IJobParallelFor
        {
            [ReadOnly] public NativeArray<int> Indices;
            [ReadOnly] public NativeArray<float4> Records;
            [NativeDisableParallelForRestriction] public NativeArray<float4> Upload;

            public void Execute(int index)
            {
                int source = Indices[index] * RecordVectors;
                int target = index * RecordVectors;
                for (int vector = 0; vector < RecordVectors; vector++)
                {
                    Upload[target + vector] = Records[source + vector];
                }
            }
        }
    }
}
