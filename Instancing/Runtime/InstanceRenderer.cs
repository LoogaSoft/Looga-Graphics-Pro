using System;
using System.Collections.Generic;
using System.Runtime.CompilerServices;
using System.Threading;
using LoogaSoft.NativeMemory;
using Unity.Burst;
using Unity.Collections;
using Unity.Collections.LowLevel.Unsafe;
using Unity.Jobs;
using Unity.Mathematics;
using UnityEngine;
using UnityEngine.Rendering;

namespace LoogaSoft.Instancing
{
    /// <summary>Stable identity within one renderer lifetime. Buffer growth does not change this handle.</summary>
    [UnityEngine.Scripting.APIUpdating.MovedFrom(true, "LoogaSoft.Terrain.Instances", "LoogaSoft.Terrain.Instances", "InstanceHandle")]
    public readonly struct InstanceHandle
    {
        internal readonly int Owner;
        internal readonly int Prototype;
        internal readonly int Slot;
        internal readonly uint Generation;

        internal InstanceHandle(int owner, int prototype, int slot, uint generation)
        {
            Owner = owner;
            Prototype = prototype;
            Slot = slot;
            Generation = generation;
        }
    }

    // URP drains queued culling work after context.Cull and before shadow drawing.
    internal static class InstanceCullScheduler
    {
        private readonly struct Pending
        {
            internal readonly InstanceRenderer Owner;
            internal readonly object Feature;
            internal readonly Camera Camera;
            internal readonly ScriptableRenderContext Context;
            internal readonly CommandBuffer Commands;

            internal Pending(InstanceRenderer owner, object feature, Camera camera,
                ScriptableRenderContext context, CommandBuffer commands)
            {
                Owner = owner;
                Feature = feature;
                Camera = camera;
                Context = context;
                Commands = commands;
            }
        }

        private static readonly object Gate = new();
        private static readonly Dictionary<Camera, object> ActiveCameras = new();
        private static readonly List<Pending> Work = new();

        internal static void Begin(Camera camera, object feature)
        {
            if (!camera || feature == null) return;
            Cancel(camera);
            lock (Gate) ActiveCameras[camera] = feature;
        }

        internal static bool TryQueue(InstanceRenderer owner, Camera camera,
            ScriptableRenderContext context, CommandBuffer commands)
        {
            if (owner == null || !camera || commands == null) return false;
            lock (Gate)
            {
                if (!ActiveCameras.TryGetValue(camera, out object feature)) return false;
                Work.Add(new Pending(owner, feature, camera, context, commands));
                return true;
            }
        }

        internal static int Flush(Camera camera, object feature)
        {
            return Drain(camera, feature, static (context, commands) => context.ExecuteCommandBuffer(commands));
        }

        internal static int Drain(Camera camera, object feature,
            Action<ScriptableRenderContext, CommandBuffer> execute)
        {
            if (execute == null) throw new ArgumentNullException(nameof(execute));
            if (!Deactivate(camera, feature)) return 0;
            int count = 0;
            Exception failure = null;
            while (TakeNext(camera, out Pending pending))
            {
                count++;
                try
                {
                    execute(pending.Context, pending.Commands);
                }
                catch (Exception exception)
                {
                    failure ??= exception;
                }
                finally
                {
                    CommandBufferPool.Release(pending.Commands);
                }
            }
            if (failure != null) throw failure;
            return count;
        }

        // Runs after every camera. It takes the work one item at a time, so it makes no garbage.
        internal static int Cancel(Camera camera)
        {
            if (!Deactivate(camera, null)) return 0;
            int count = 0;
            while (TakeNext(camera, out Pending pending))
            {
                CommandBufferPool.Release(pending.Commands);
                count++;
            }
            return count;
        }

        internal static int CancelOwner(InstanceRenderer owner)
        {
            if (owner == null) return 0;
            return Release(Remove(pending => ReferenceEquals(pending.Owner, owner)));
        }

        internal static int CancelFeature(object feature)
        {
            if (feature == null) return 0;
            List<Pending> abandoned;
            lock (Gate)
            {
                var cameras = new List<Camera>();
                foreach (var pair in ActiveCameras)
                {
                    if (ReferenceEquals(pair.Value, feature)) cameras.Add(pair.Key);
                }
                foreach (Camera camera in cameras) ActiveCameras.Remove(camera);
                abandoned = RemoveLocked(pending => ReferenceEquals(pending.Feature, feature));
            }
            return Release(abandoned);
        }

        private static int Release(List<Pending> abandoned)
        {
            foreach (Pending pending in abandoned)
            {
                CommandBufferPool.Release(pending.Commands);
            }
            return abandoned.Count;
        }

        // Stops new work for the camera. A feature other than null must own the camera.
        private static bool Deactivate(Camera camera, object feature)
        {
            if (ReferenceEquals(camera, null)) return false;
            lock (Gate)
            {
                if (feature != null && (!ActiveCameras.TryGetValue(camera, out object active) ||
                    !ReferenceEquals(active, feature))) return false;
                ActiveCameras.Remove(camera);
                return true;
            }
        }

        // Removes the oldest work of the camera. Work keeps its queue order.
        private static bool TakeNext(Camera camera, out Pending pending)
        {
            lock (Gate)
            {
                for (int index = 0; index < Work.Count; index++)
                {
                    if (!ReferenceEquals(Work[index].Camera, camera)) continue;
                    pending = Work[index];
                    Work.RemoveAt(index);
                    return true;
                }
            }
            pending = default;
            return false;
        }

        private static List<Pending> Remove(Predicate<Pending> matches)
        {
            lock (Gate) return RemoveLocked(matches);
        }

        private static List<Pending> RemoveLocked(Predicate<Pending> matches)
        {
            var removed = new List<Pending>();
            for (int index = 0; index < Work.Count;)
            {
                if (!matches(Work[index]))
                {
                    index++;
                    continue;
                }
                removed.Add(Work[index]);
                Work.RemoveAt(index);
            }
            return removed;
        }
    }

    /// <summary>Explicit BRG owner for static instance populations. Call mutation methods on the main thread.</summary>
    [UnityEngine.Scripting.APIUpdating.MovedFrom(true, "LoogaSoft.Terrain.Instances", "LoogaSoft.Terrain.Instances", "InstanceRenderer")]
    public sealed partial class InstanceRenderer : IDisposable
    {
        private static int _nextOwner;
        private readonly int _owner = Interlocked.Increment(ref _nextOwner);
        // Unity calls every BatchRendererGroup for every culling view. The group exists only while storage exists.
        private BatchRendererGroup _group;
        private readonly ComputeShader _shader;
        private readonly List<Population> _populations = new List<Population>();
        private readonly Dictionary<InstancePrototypeId, int> _registry = new Dictionary<InstancePrototypeId, int>();
        private sealed class CameraEvaluation
        {
            internal long Sequence;
            // True when virtual geometry drew the last view of the camera.
            internal bool VirtualGeometry;
        }

        private readonly ConditionalWeakTable<Camera, CameraEvaluation> _cameraEvaluations = new();
        private long _cameraEvaluationSequence;
        private readonly List<InstancePrototypeRegistration> _prototypeRegistrations = new();
        // Sixteen views of a view cull with up to ten planes each.
        private readonly Vector4[] _planes = new Vector4[160];
        private readonly Vector4[] _splits = new Vector4[16];
        private readonly Vector4[] _splitRules = new Vector4[16];
        private readonly Matrix4x4[] _bakedOccluders = new Matrix4x4[BakedInstanceOcclusion.MaximumBoxes];
        private readonly int _reset;
        private readonly int _resetAll;
        private readonly int _resetOcclusionStats;
        // -1 for culling shaders without the kernel. Histories are then cleared by upload.
        private readonly int _clearHistory;
        // -1 for culling shaders without the kernel. The views then keep a full-capacity list for each bucket.
        private readonly int _clampVisible;
        // Bound as _BucketRegions when a view uses full-capacity lists.
        private readonly GraphicsBuffer _noRegions;
        // Bound as _Bounds in the population kernels, which derive the bounds of each slot (memory stage M4c). Only the
        // renderer-wide kernels read stored bounds (_batchBounds).
        private readonly GraphicsBuffer _noBounds;
        // Bound as the split overflow flags in culls that do not record them (see InstanceShadowSplits.SetViewCull).
        private readonly GraphicsBuffer _noSplitOverflow;
        // Bound as the shadow page marks and their views in culls that mark no pages.
        private readonly GraphicsBuffer _noPageMarks;
        private readonly GraphicsBuffer _noPageMarkViews;
        // The caster boxes of the populations (InstanceCasterBoxes): per part of a population a header (first vector and
        // count of its boxes), and two vectors per box (the centre from the sphere centre of an instance, and the extents).
        private readonly List<Vector4> _casterBoxData = new();
        private GraphicsBuffer _casterBoxes;
        private bool _casterBoxesDirty = true;
        // The page marks of the cull that is recorded.
        private GraphicsBuffer _pageMarks;
        private GraphicsBuffer _pageMarkViews;
        private GraphicsBuffer _residentPages;
        private GraphicsBuffer _fillPageRects;
        // The bucket demand of all populations in one buffer, so one readback each DemandReadbackSeconds serves the
        // whole renderer. Each population owns DemandLength entries from its DemandBase. A readback of a buffer of each
        // population made a GPU readback resource for each population and readback (Kubera World: 34 in each frame,
        // 3.8 ms on the render thread). Populations are only added, so the layout changes only with their count.
        private GraphicsBuffer _bucketDemand;
        private uint[] _demandZeros;
        private int _demandPopulations;
        private int _demandVersion;
        private bool _demandPending;
        private double _demandTime = double.MinValue;
        // The populations whose demand a pending readback holds: those that clamped a view since the last request.
        private readonly List<Population> _demandUsers = new List<Population>();
        private readonly List<Population> _demandRequested = new List<Population>();
        private int _requestedDemandVersion;
        private Action<AsyncGPUReadbackRequest> _demandReadback;
        private readonly int _cull;
        private readonly int _cullParts;
        private readonly int _cullGrouped;
        private readonly int _cullPartsGrouped;
        private readonly int _selectVisibility;
        private readonly int _selectVisibilityOcclusion;
        private readonly int _updateLod;
        private readonly int _updateMeshLod;
        private readonly int _patchRaw;
        private readonly GraphicsBuffer _disabledHistory;
        private readonly int _layer;
        private readonly string _worldSourceId;
        private readonly InstanceWorldContentKind _worldContentKind;
        private readonly bool _staticTransforms;
        private readonly Dictionary<InstanceWorldCells.CellPrototypeKey, int> _worldCellCounts = new();
        private float _worldCellSize;
        private bool _worldCellsDirty;
        private InstanceWorldHierarchy _worldHierarchy;
        private InstanceHierarchySettings _hierarchySettings = InstanceHierarchySettings.Default;
        private bool _disposed;
        /// <summary>Visibility path. Direct remains the default until workload measurements select another policy.</summary>
        public InstanceVisibilityMode VisibilityMode { get; set; }

        /// <summary>Choose direct, shared, or hierarchical selection from the visible source cost.</summary>
        public bool AdaptiveHierarchy { get; set; } = true;

        /// <summary>Last coarse visibility decision. Use this for diagnostics only.</summary>
        public InstanceHierarchyDecision LastHierarchyDecision { get; private set; }

        /// <summary>
        /// Diagnostics. True adds GPU samplers around the select, LOD, append and clamp sections of each culling
        /// command buffer (Looga Instances.Select Camera and so on) and counts the culling work of all renderers
        /// (<see cref="LastCameraCullStats"/>, <see cref="LastLightCullStats"/>). The samplers add GPU timestamps, so
        /// keep it off outside measurements.
        /// </summary>
        public static bool MeasureCulling { get; set; }

        /// <summary>Culling work of the camera views in the last measured frame.</summary>
        public static InstanceCullStats LastCameraCullStats { get; private set; }

        /// <summary>Culling work of the shadow views in the last measured frame.</summary>
        public static InstanceCullStats LastLightCullStats { get; private set; }

        private static InstanceCullStats _cameraCullStats;
        private static InstanceCullStats _lightCullStats;
        private static int _cullStatsFrame = -1;

        private int _viewCursor;
        private bool _boundsDirty;
        private Bounds _worldBounds;
        private ScriptableRenderContext _renderContext;
        private bool _hasRenderContext;
        private readonly Stack<ScriptableRenderContext> _cameraContexts = new Stack<ScriptableRenderContext>();

        /// <summary>
        /// True: the plants of this renderer darken the sky light below and in them (canopy sky occlusion). Set it before the
        /// first placement. False suits a mesh that holds many plants: its canopy profile has too few cells for it.
        /// </summary>
        public bool OccludesSky { get; set; } = true;

        /// <summary>Maximum center distance, expanded by each instance bound. Infinite distance disables this limit.</summary>
        private float _maxDistance = 1000;
        public float MaxDistance
        {
            get => _maxDistance;
            set
            {
                bool changed = value != _maxDistance;
                _maxDistance = value;
                foreach (Population population in _populations)
                {
                    population.UpdateMaterialFade(GetViewDistance(population));
                }
                if (changed) RefreshRendererDistance();
            }
        }

        /// <summary>Shadow distance in meters. The camera distance remains an upper limit.</summary>
        private float _shadowDistance = float.PositiveInfinity;
        public float ShadowDistance
        {
            get => _shadowDistance;
            set
            {
                if (value == _shadowDistance) return;

                float previous = _shadowDistance;
                _shadowDistance = value;
                RefreshRendererShadowDistance(previous);
            }
        }

        /// <summary>Minimum LOD index for shadows. Zero keeps camera LOD selection.</summary>
        public int MinimumShadowLod { get; set; }

        /// <summary>
        /// Minimum bound diameter in shadow texels of each directional split whose texel size the shadow renderer
        /// publishes through <see cref="InstanceShadowSplits"/>. Smaller casters are skipped in that split only.
        /// Prototype quality can override it. Zero disables the rule.
        /// </summary>
        public float MinimumShadowTexels { get; set; } = 2;

        /// <summary>
        /// Floor shadow LOD in each published directional split at the LOD the camera selects for the same
        /// coverage in pixels as the caster has in that split's texels.
        /// </summary>
        public bool ShadowTexelLod { get; set; } = true;

        private bool _staticShadowCaster;
        private long _staticCasterSignature;
        private long _staticCasterLayout;
        // World bounds of the instances changed since the casters were last complete on the GPU. A change without
        // bounds redraws all cached shadows.
        private Bounds _staticCasterChanges;
        private bool _hasStaticCasterChanges;
        private bool _unboundedStaticCasterChanges;
        // Virtual geometry reported instance changes since the last publication (ReportedByVirtualGeometry).
        private bool _virtualGeometryCasterChanges;
        // The same changes as at most MaximumStaticCasterChangeParts separate bounds, so that changes far apart do not
        // publish (and redraw) the space between them.
        private const int MaximumStaticCasterChangeParts = 8;
        private readonly List<Bounds> _staticCasterChangeParts = new(MaximumStaticCasterChangeParts);
        // For each change part: the splits where its casters draw (StaticCasterLimits).
        private readonly List<StaticCasterLimits> _staticCasterChangeLimits = new(MaximumStaticCasterChangeParts);

        // The splits where changed static casters draw (InstanceShadowSplits.NotifyStaticCastersChanged): splits with a
        // texel size of at most TexelSize, cached splits with receivers nearer than ShadowDistance.
        private struct StaticCasterLimits
        {
            public float TexelSize;
            public float ShadowDistance;

            public static StaticCasterLimits Max(StaticCasterLimits a, StaticCasterLimits b)
            {
                return new StaticCasterLimits
                {
                    TexelSize = Mathf.Max(a.TexelSize, b.TexelSize),
                    ShadowDistance = Mathf.Max(a.ShadowDistance, b.ShadowDistance)
                };
            }
        }

        /// <summary>
        /// Mark all instances as static shadow casters, like <see cref="Renderer.staticShadowCaster"/>. Shadow
        /// renderers may cache them instead of drawing them every frame, and redraw them when
        /// <see cref="InstanceShadowSplits.StaticCasterRevision"/> changes. Defaults to true for static transforms.
        /// Prototypes whose shaders move vertices (wind) stay cached only in the splits where the shadow renderer
        /// allows it (see <see cref="InstanceShadowSplits.SetTexelSizes"/>), and draw every frame in the others.
        /// </summary>
        public bool StaticShadowCaster
        {
            get => _staticShadowCaster;
            set
            {
                if (_staticShadowCaster == value) return;
                _staticShadowCaster = value;
                _hasStaticCasterChanges = false;
                _staticCasterChangeParts.Clear();
                _staticCasterChangeLimits.Clear();
                InstanceShadowSplits.NotifyStaticCastersChanged();
            }
        }

        private bool _automaticStaticShadowCasters = true;

        /// <summary>
        /// When <see cref="StaticShadowCaster"/> is false, draw the prototypes as static shadow casters while they
        /// rest. A prototype whose instances change on several frames in a row draws as a dynamic caster until it
        /// rests for two seconds. Instance changes publish their bounds, so shadow renderers redraw only the cached
        /// parts that changed. Prototypes with shader motion (wind) follow the rule of <see cref="StaticShadowCaster"/>.
        /// Defaults to true.
        /// </summary>
        public bool AutomaticStaticShadowCasters
        {
            get => _automaticStaticShadowCasters;
            set
            {
                if (_automaticStaticShadowCasters == value) return;
                _automaticStaticShadowCasters = value;
                _hasStaticCasterChanges = false;
                _staticCasterChangeParts.Clear();
                _staticCasterChangeLimits.Clear();
                InstanceShadowSplits.NotifyStaticCastersChanged();
            }
        }

        /// <summary>
        /// True when the last cull drew the prototype's instances as static shadow casters (see
        /// <see cref="StaticShadowCaster"/> and <see cref="AutomaticStaticShadowCasters"/>).
        /// </summary>
        public bool IsStaticShadowCaster(int prototype)
        {
            CheckDisposed();
            if ((uint)prototype >= (uint)_populations.Count) throw new ArgumentOutOfRangeException(nameof(prototype));
            return _populations[prototype].StaticCaster;
        }

        /// <summary>True when a shader of the prototype can move its vertices over time (wind or displacement).</summary>
        public bool PrototypeDeforms(int prototype)
        {
            CheckDisposed();
            if ((uint)prototype >= (uint)_populations.Count) throw new ArgumentOutOfRangeException(nameof(prototype));
            return _populations[prototype].Prototype.Deforms;
        }

        // A prototype changes on this many frames, each within the window of the last change: it is moving.
        private const int MovingChangeRounds = 3;
        private const double MovingWindowSeconds = 0.5;
        private const double RestSeconds = 2;

        /// <summary>Current live source instance count, before camera and shadow culling.</summary>
        public int InstanceCount { get; private set; }

        /// <summary>Canonical prototypes registered by this renderer.</summary>
        public int RegisteredPrototypeCount => _prototypeRegistrations.Count;

        /// <summary>True while the renderer owns a BatchRendererGroup. Empty renderers own none.</summary>
        internal bool HasRendererGroup => _group != null;

        /// <summary>Spatial-registry identity for this renderer lifetime.</summary>
        public string WorldSourceId => _worldSourceId;

        /// <summary>Change hierarchy thresholds. The current source layout is rebuilt after its next upload.</summary>
        public void ConfigureHierarchy(InstanceHierarchySettings settings)
        {
            CheckDisposed();
            settings.Validate();
            _hierarchySettings = settings;
            _worldCellsDirty = true;
        }

        /// <summary>Time spent in the last source flush, in milliseconds.</summary>
        public double LastFlushBudgetMilliseconds { get; private set; }

        /// <summary>Time spent preparing spatial order in the last source flush, in milliseconds.</summary>
        public double LastSpatialOrderMilliseconds { get; private set; }

        /// <summary>Time spent rebuilding world cells in the last source flush, in milliseconds.</summary>
        public double LastWorldCellsMilliseconds { get; private set; }

        /// <summary>Total bytes uploaded by source changes since construction.</summary>
        public long UploadedBytes { get; private set; }

        /// <summary>Dirty bytes written through Unity persistent mapped buffers.</summary>
        public long MappedUploadedBytes
        {
            get { long value = 0; foreach (Population population in _populations) value += population.MappedUploadedBytes; return value; }
        }

        /// <summary>Dirty bytes that used the safe SetData fallback.</summary>
        public long FallbackUploadedBytes
        {
            get { long value = 0; foreach (Population population in _populations) value += population.FallbackUploadedBytes; return value; }
        }

        /// <summary>Coalesced destination ranges written since construction.</summary>
        public long UploadRangeCount
        {
            get { long value = 0; foreach (Population population in _populations) value += population.UploadRangeCount; return value; }
        }

        /// <summary>Allocated GPU bytes, including pooled camera and shadow outputs.</summary>
        public long GpuBytes
        {
            get
            {
                long result = BatchBytes;
                foreach (Population population in _populations)
                {
                    result += population.Bytes;
                }
                return result;
            }
        }

        /// <summary>Reserve source storage and view buffers before a streamed population allocates them.</summary>
        public long ProjectedGpuBytes(int reservedViews = 8)
        {
            if (reservedViews < 1) throw new ArgumentOutOfRangeException(nameof(reservedViews));
            long total = 0;
            foreach (var population in _populations)
            {
                total += population.ProjectedBytes(reservedViews);
            }
            return total;
        }

        /// <summary>
        /// Returns <see cref="ProjectedGpuBytes"/> after <see cref="AllocateRange"/> calls with these prototypes and
        /// counts, in this order. Nothing is allocated. A streamed population can use it to refuse ranges that would
        /// grow the storage over a reservation.
        /// </summary>
        /// <param name="prototypes">Prototype index of each range.</param>
        /// <param name="counts">Instance count of each range. Zero counts are skipped.</param>
        public long ProjectedGpuBytesAfterRanges(ReadOnlySpan<int> prototypes, ReadOnlySpan<int> counts,
            int reservedViews = 8)
        {
            CheckDisposed();
            CheckGpuStorage();
            if (prototypes.Length != counts.Length) throw new ArgumentException("Each range needs a prototype and a count.");
            if (reservedViews < 1) throw new ArgumentOutOfRangeException(nameof(reservedViews));
            long total = 0;
            for (int index = 0; index < _populations.Count; index++)
            {
                int capacity = _populations[index].CapacityAfterRanges(index, prototypes, counts);
                total += _populations[index].ProjectedBytes(reservedViews, capacity);
            }
            return total;
        }

        /// <summary>Create a renderer. No scene objects or native terrain settings are changed.</summary>
        /// <param name="staticTransforms">True when instances are only added and removed. Update is then not allowed,
        /// and the renderer keeps no previous-frame transforms for motion vectors.</param>
        /// <param name="gpuResident">True when compute passes write instance ranges. The CPU keeps no per-instance
        /// data. Transforms are static.</param>
        public InstanceRenderer(ComputeShader cullingShader = null, int layer = 0, string worldSourceId = null,
            InstanceWorldContentKind worldContentKind = InstanceWorldContentKind.Generic, bool staticTransforms = false,
            bool gpuResident = false)
        {
            _gpuResident = gpuResident;
            _staticTransforms = staticTransforms || gpuResident;
            _staticShadowCaster = _staticTransforms;
            if (SystemInfo.graphicsDeviceType != GraphicsDeviceType.Direct3D12 || !SystemInfo.supportsComputeShaders)
            {
                throw new NotSupportedException("The first instance renderer target is Windows Direct3D 12.");
            }
            if (layer < 0 || layer > 31)
            {
                throw new ArgumentOutOfRangeException(nameof(layer));
            }
            _layer = layer;
            string source = string.IsNullOrWhiteSpace(worldSourceId) ? "renderer" : worldSourceId.Trim();
            _worldSourceId = source + ":" + _owner;
            _worldContentKind = worldContentKind;
            _shader = cullingShader != null ? cullingShader : Resources.Load<ComputeShader>("LoogaInstanceCulling");
            if (_shader == null)
            {
                throw new InvalidOperationException("Assign the Looga instance culling compute shader.");
            }
            _reset = _shader.FindKernel("Reset");
            _resetAll = _shader.FindKernel("ResetAll");
            _resetOcclusionStats = _shader.FindKernel("ResetOcclusionStats");
            _clearHistory = _shader.HasKernel("ClearHistory") ? _shader.FindKernel("ClearHistory") : -1;
            _clampVisible = _shader.HasKernel("ClampVisible") ? _shader.FindKernel("ClampVisible") : -1;
            _cull = _shader.FindKernel("Cull");
            _cullParts = _shader.FindKernel("CullParts");
            _cullGrouped = _shader.HasKernel("CullGrouped") ? _shader.FindKernel("CullGrouped") : _cull;
            _cullPartsGrouped = _shader.HasKernel("CullPartsGrouped") ? _shader.FindKernel("CullPartsGrouped") : _cullParts;
            _selectVisibility = _shader.FindKernel("SelectVisibility");
            _selectVisibilityOcclusion = _shader.FindKernel("SelectVisibilityOcclusion");
            _updateLod = _shader.FindKernel("UpdateLod");
            _updateMeshLod = _shader.FindKernel("UpdateMeshLod");
            _patchRaw = _shader.FindKernel("PatchRawBuffer");
            _batchReset = _shader.HasKernel("BatchReset") ? _shader.FindKernel("BatchReset") : -1;
            _batchSelect = _shader.HasKernel("BatchSelect") ? _shader.FindKernel("BatchSelect") : -1;
            _batchUpdateLod = _shader.HasKernel("BatchUpdateLod") ? _shader.FindKernel("BatchUpdateLod") : -1;
            _batchCull = _shader.HasKernel("BatchCull") ? _shader.FindKernel("BatchCull") : -1;
            _batchClamp = _shader.HasKernel("BatchClamp") ? _shader.FindKernel("BatchClamp") : -1;
            _batchClearHistory = _shader.HasKernel("BatchClearHistory") ? _shader.FindKernel("BatchClearHistory") : -1;
            _batchSelectOcclusion = FindOptionalKernel("BatchSelectOcclusion");
            _resetClusterArguments = FindOptionalKernel("ResetClusterArguments");
            _selectVisibilityList = FindOptionalKernel("SelectVisibilityList");
            _selectVisibilityOcclusionList = FindOptionalKernel("SelectVisibilityOcclusionList");
            _cullList = FindOptionalKernel("CullList");
            _cullGroupedList = FindOptionalKernel("CullGroupedList");
            _noInstanceData = new GraphicsBuffer(GraphicsBuffer.Target.Raw, 16, 4);
            if (gpuResident)
            {
                InitializeGpuStorage();
            }
            _disabledHistory = new GraphicsBuffer(GraphicsBuffer.Target.Structured, 1, 8);
            _noRegions = new GraphicsBuffer(GraphicsBuffer.Target.Structured, 1, 8);
            _noBounds = new GraphicsBuffer(GraphicsBuffer.Target.Structured, 1, 48);
            _noSplitOverflow = new GraphicsBuffer(GraphicsBuffer.Target.Structured, 1, 4);
            _noPageMarks = new GraphicsBuffer(GraphicsBuffer.Target.Structured, 1, 4);
            _noPageMarkViews = new GraphicsBuffer(GraphicsBuffer.Target.Structured, 1, 16);
            RenderPipelineManager.endContextRendering += EndContext;
            RenderPipelineManager.beginCameraRendering += BeginCamera;
            RenderPipelineManager.endCameraRendering += EndCamera;
            InstanceOcclusion.Add(this);
            InstancePrototypeCompiler.SourceAssetsChanged += RefreshSourceAssets;
            InitializeVirtualGeometry();
        }

        #region Sources
        /// <summary>Register immutable prototype data once. Repeated registration returns the existing index.</summary>
        public int Register(InstancePrototype prototype)
        {
            CheckDisposed();
            if (prototype == null)
            {
                throw new ArgumentNullException(nameof(prototype));
            }
#if UNITY_EDITOR
            prototype.UpdateVirtualGeometry();
#endif
            if (_gpuResident)
            {
                ValidateGpuPrototype(prototype);
            }
            InstancePrototypeRegistration registration = InstancePrototypeRegistry.Acquire(prototype);
            if (_registry.TryGetValue(registration.Id, out int existing))
            {
                registration.Dispose();
                return existing;
            }
            int index = _populations.Count;
            Population population;
            try
            {
                population = new Population(registration.Prototype, _shader, _patchRaw, _staticTransforms,
                    _gpuResident);
                if (_group != null)
                {
                    population.AttachGroup(_group);
                }
            }
            catch
            {
                registration.Dispose();
                throw;
            }
            // The first cull classifies automatic static casters. Explicit static casters are static from the start.
            population.StaticCaster = _staticShadowCaster;
            population.StoreMoved = SyncVirtualGeometryRanges;
            AddCasterBoxes(population);
            _populations.Add(population);
            _prototypeRegistrations.Add(registration);
            _registry.Add(registration.Id, index);
            _worldCellsDirty = true;
            return index;
        }

        /// <summary>Return the global stable identity for one renderer-local prototype index.</summary>
        public InstancePrototypeId GetPrototypeId(int prototype)
        {
            CheckDisposed();
            if ((uint)prototype >= (uint)_prototypeRegistrations.Count) throw new ArgumentOutOfRangeException(nameof(prototype));
            return _prototypeRegistrations[prototype].Id;
        }

        /// <summary>Apply quality to one registered prototype without rebuilding source buffers.</summary>
        public void SetQuality(int prototype, InstanceQualitySettings quality)
        {
            CheckDisposed();
            if ((uint)prototype >= (uint)_populations.Count) throw new ArgumentOutOfRangeException(nameof(prototype));
            quality.Validate(_populations[prototype].Prototype.HasColliders);
            Population population = _populations[prototype];
            float viewDistance = quality.ViewDistance > 0 ? quality.ViewDistance :
                (population.Prototype.NativeLodDistance ? float.MaxValue : MaxDistance);
            // A shared policy sets all prototypes again when one of them changes.
            if (viewDistance == population.AppliedViewDistance && quality.Equals(population.Quality)) return;

            population.SetQuality(quality, viewDistance);
            RefreshVirtualGeometry(population);
            _unboundedStaticCasterChanges = true;
            PublishFreezeDistances();
        }

        // The freeze distances of the FreezeBeyond prototypes, for the cache classes of the shadow renderer.
        private void PublishFreezeDistances()
        {
            var distances = new List<float>();
            foreach (Population population in _populations)
            {
                if (population.Quality.ShadowMotion == InstanceShadowMotion.FreezeBeyond &&
                    !distances.Contains(population.Quality.ShadowFreezeDistance))
                    distances.Add(population.Quality.ShadowFreezeDistance);
            }
            InstanceShadowSplits.SetFreezeDistances(this, distances.ToArray());
        }

        // The classes of the splits of a shadow view, one bit for each split (InstanceShadowSplits).
        private struct SplitClassification
        {
            internal InstanceShadowSplits.ViewCull ViewCull;
            // The splits have texel sizes: their shadow renderer publishes its splits.
            internal bool TexelRules;
            internal int DynamicOnly;
            internal int Persistent;
            internal int WindCached;
            internal int CameraFree;
            // The splits of a light cull that a view cull draws.
            internal int InViewCull;
            internal float[] WindSafeDistances;
        }

        // The splits that draw nothing of a population: the levels that the shadow renderer draws from its cache, and the
        // cache strips that must not hold this population. A static population is cached in all of them (cacheable); a
        // static one with shader motion (wind) only where the shadow renderer allows it or its freeze distance is safe
        // (InstanceShadowMotion); a dynamic one in none.
        private int SkippedSplits(Population population, in SplitClassification splits, int outputSplits, int splitCount,
            out int cacheable)
        {
            cacheable = !population.StaticCaster ? 0 :
                GetCacheableSplits(population, splits.WindCached, splits.WindSafeDistances, splitCount);
            int skipped = outputSplits > 0 && splits.TexelRules ?
                (splits.DynamicOnly & cacheable) | (splits.Persistent & ~cacheable) | splits.InViewCull |
                BeyondShadowRangeSplits(population, splits.CameraFree, splits.WindSafeDistances, splitCount) : 0;
            // A view cull admits the views of the first ShadowSplits levels (cascades).
            if (splits.ViewCull != null && population.Quality.ShadowSplits > 0)
            {
                skipped |= ViewsBeyondLevel(splits.ViewCull, population.Quality.ShadowSplits);
            }
            return skipped;
        }

        // The splits where a static population stays cached (see InstanceShadowSplits.SetTexelSizes). Without wind
        // safe distances, FreezeBeyond caches only where the distance is zero.
        private static int GetCacheableSplits(Population population, int windCachedSplits, float[] windSafeDistances,
            int splitCount)
        {
            switch (population.Quality.ShadowMotion)
            {
                case InstanceShadowMotion.Animated:
                    return 0;
                case InstanceShadowMotion.Static:
                    return ~0;
                case InstanceShadowMotion.FreezeBeyond:
                    int splits = 0;
                    float distance = population.Quality.ShadowFreezeDistance;
                    for (int split = 0; split < splitCount; split++)
                    {
                        float safe = windSafeDistances != null ? windSafeDistances[split] : 0;
                        if (safe >= distance) splits |= 1 << split;
                    }
                    return splits;
                default:
                    return population.Prototype.Deforms ? windCachedSplits : ~0;
            }
        }

        /// <summary>Read the current runtime quality policy for one prototype.</summary>
        public InstanceQualitySettings GetQuality(int prototype)
        {
            CheckDisposed();
            if ((uint)prototype >= (uint)_populations.Count) throw new ArgumentOutOfRangeException(nameof(prototype));
            return _populations[prototype].Quality;
        }

        /// <summary>Read the live source count for one prototype before camera culling.</summary>
        public int GetResidentCount(int prototype)
        {
            CheckDisposed();
            if ((uint)prototype >= (uint)_populations.Count) throw new ArgumentOutOfRangeException(nameof(prototype));
            return _populations[prototype].ResidentCount;
        }

        /// <summary>
        /// Adds the LOD 0 parts of one prototype that cast shadows without a LoogaShadowPages pass: their material and the
        /// triangles of one instance. Looga Shadows draws these parts through its compatibility path (a scratch target
        /// that it then copies into the shadow pages).
        /// </summary>
        public void GetPartsWithoutShadowPages(int prototype, List<(Material Material, int Triangles)> parts)
        {
            CheckDisposed();
            if ((uint)prototype >= (uint)_populations.Count) throw new ArgumentOutOfRangeException(nameof(prototype));
            if (parts == null) throw new ArgumentNullException(nameof(parts));
            foreach (InstancePrototype.Part part in _populations[prototype].Prototype.Parts)
            {
                if (part.Lod != 0 || part.MeshLevel != 0 || part.Shadows == ShadowCastingMode.Off || part.HasShadowPages)
                    continue;
                parts.Add((part.Material, (int)(part.IndexCount / 3)));
            }
        }

        /// <summary>Read unique visible slots from the latest camera view. This call stalls the GPU.</summary>
        public int ReadCameraVisibleCount(Camera camera, int prototype)
        {
            CheckDisposed();
            if (camera == null) throw new ArgumentNullException(nameof(camera));
            if ((uint)prototype >= (uint)_populations.Count) throw new ArgumentOutOfRangeException(nameof(prototype));
            Population population = _populations[prototype];
            var visible = new HashSet<uint>();
            long latestEvaluation;
            CameraEvaluation evaluation;
            lock (_cameraEvaluations)
            {
                if (!_cameraEvaluations.TryGetValue(camera, out evaluation)) return 0;
                latestEvaluation = evaluation.Sequence;
            }
            // After a renderer-wide cull, the batch views hold the lists of all populations.
            foreach (ViewBuffers view in population.Views)
            {
                if (_lastCullBatched) break;
                if (!ReferenceEquals(view.Camera, camera) || view.EvaluationSequence != latestEvaluation ||
                    view.SourceRevision != population.SourceRevision) continue;
                var arguments = new uint[view.Arguments.count];
                view.Arguments.GetData(arguments);
                for (int bucket = 0; bucket < population.Prototype.PartCount * population.BucketsPerPart; bucket++)
                {
                    int count = (int)Math.Min(arguments[bucket * 5 + 1], (uint)view.ListSize(population, bucket));
                    if (count == 0) continue;
                    var indices = new uint[count];
                    view.Visible.GetData(indices, 0, view.ListStart(population, bucket), count);
                    bool packed = population.BucketsPerPart > 2 && bucket % population.BucketsPerPart >= 2;
                    foreach (uint index in indices)
                    {
                        uint slot = packed ? index & 0x00ffffffu : index;
                        // GPU-resident culling appends only active slots. The CPU has no per-slot state for them.
                        if (slot < (uint)population.HighWater &&
                            (_gpuResident || (population.Active[(int)slot] && population.Visible[(int)slot])))
                        {
                            visible.Add(slot);
                        }
                    }
                }
            }
            if (_lastCullBatched) AddBatchVisible(prototype, population, latestEvaluation, visible);
            lock (_cameraEvaluations)
            {
                if (!_cameraEvaluations.TryGetValue(camera, out evaluation) ||
                    evaluation.Sequence != latestEvaluation) return 0;
            }
            return visible.Count;
        }

        /// <summary>Set a persistent density key. Preserve this key when a source unloads and returns.</summary>
        public bool SetVisibilityKey(InstanceHandle handle, uint key)
        {
            CheckCpuStorage();
            if (!TryResolve(handle, out Population population)) return false;
            population.VisibilityKeys[handle.Slot] = key;
            IncludeStaticCasterChange(population, population.Transforms[handle.Slot]);
            population.Dirty.Add(handle.Slot);
            population.SourceRevision++;
            return true;
        }

        /// <summary>Show or hide a live instance without changing its handle or world registration.</summary>
        public bool SetVisible(InstanceHandle handle, bool visible)
        {
            CheckDisposed();
            CheckCpuStorage();
            if (!TryResolve(handle, out Population population)) return false;
            if (population.Visible[handle.Slot] == visible) return true;
            population.Visible[handle.Slot] = visible;
            if (visible)
            {
                AddVirtualGeometry(population, handle.Slot);
            }
            else
            {
                RemoveVirtualGeometry(population, handle.Slot);
            }
            IncludeStaticCasterChange(population, population.Transforms[handle.Slot]);
            population.Dirty.Add(handle.Slot);
            population.SourceRevision++;
            return true;
        }

        /// <summary>Read the source visibility of a live instance.</summary>
        public bool TryGetVisible(InstanceHandle handle, out bool visible)
        {
            CheckDisposed();
            CheckCpuStorage();
            visible = false;
            if (!TryResolve(handle, out Population population)) return false;
            visible = population.Visible[handle.Slot];
            return true;
        }

        /// <summary>Add an instance with an affine, invertible transform.</summary>
        public InstanceHandle Add(int prototype, Matrix4x4 transform)
        {
            CheckDisposed();
            CheckCpuStorage();
            ValidateTransform(transform);
            if (prototype < 0 || prototype >= _populations.Count)
            {
                throw new ArgumentOutOfRangeException(nameof(prototype));
            }
            Population population = _populations[prototype];
            population.EnsureCapacity(population.Free.Count > 0 ? population.HighWater : population.HighWater + 1);
            int slot = population.Free.Count > 0 ? population.Free.Pop() : population.HighWater++;

            population.Active[slot] = true;
            population.Visible[slot] = true;
            if (population.Generations[slot] == 0)
            {
                population.Generations[slot] = 1;
            }
            population.InitializeSlot(slot, transform);
            population.HasMirrored |= transform.determinant < 0;
            population.Dirty.Add(slot);
            population.ResidentCount++;
            population.SourceRevision++;
            IncludeBounds(population, transform);
            IncludeStaticCasterChange(population, transform);
            ChangeWorldCellCount(prototype, transform, 1);
            _worldCellsDirty = true;
            InstanceCount++;
            AddVirtualGeometry(population, slot);
            return new InstanceHandle(_owner, prototype, slot, population.Generations[slot]);
        }

        /// <summary>Add an instance with optional material data.</summary>
        public InstanceHandle Add(int prototype, Matrix4x4 transform, InstanceAppearance appearance)
        {
            CheckDisposed();
            CheckCpuStorage();
            if (prototype < 0 || prototype >= _populations.Count)
            {
                throw new ArgumentOutOfRangeException(nameof(prototype));
            }
            _populations[prototype].ValidateAppearance(appearance);
            var handle = Add(prototype, transform);
            _populations[prototype].SetAppearance(handle.Slot, appearance);
            SetVirtualGeometryCustomData(_populations[prototype], handle.Slot);
            return handle;
        }

        /// <summary>Change material data without changing the source material or instance transform.</summary>
        public bool UpdateAppearance(InstanceHandle handle, InstanceAppearance appearance)
        {
            CheckDisposed();
            CheckCpuStorage();
            if (!TryResolve(handle, out Population population)) return false;
            population.ValidateAppearance(appearance);
            population.SetAppearance(handle.Slot, appearance);
            SetVirtualGeometryCustomData(population, handle.Slot);
            return true;
        }

        /// <summary>Change a live instance. Stale or foreign handles return false.</summary>
        public bool Update(InstanceHandle handle, Matrix4x4 transform)
        {
            CheckDisposed();
            CheckCpuStorage();
            if (_staticTransforms)
            {
                throw new InvalidOperationException("This renderer has static transforms. Remove and add the instance instead.");
            }
            if (!TryResolve(handle, out Population population)) return false;
            ValidateTransform(transform);
            Matrix4x4 previous = population.Transforms[handle.Slot];
            population.SetTransform(handle.Slot, transform);
            MoveVirtualGeometry(population, handle.Slot);
            population.HasMirrored |= transform.determinant < 0;
            population.Dirty.Add(handle.Slot);
            population.SourceRevision++;
            IncludeBounds(population, transform);
            IncludeStaticCasterChange(population, previous);
            IncludeStaticCasterChange(population, transform);
            if (!InstanceWorldCells.GetCell(Position(previous), _worldContentKind).Equals(
                InstanceWorldCells.GetCell(Position(transform), _worldContentKind)))
            {
                ChangeWorldCellCount(handle.Prototype, previous, -1);
                ChangeWorldCellCount(handle.Prototype, transform, 1);
            }
            _worldCellsDirty = true;
            return true;
        }

        /// <summary>Remove a live instance. Reusing its slot does not reactivate the old handle.</summary>
        public bool Remove(InstanceHandle handle)
        {
            CheckDisposed();
            CheckCpuStorage();
            if (!TryResolve(handle, out Population population)) return false;
            IncludeStaticCasterChange(population, population.Transforms[handle.Slot]);
            ChangeWorldCellCount(handle.Prototype, population.Transforms[handle.Slot], -1);
            RemoveVirtualGeometry(population, handle.Slot);
            population.Active[handle.Slot] = false;
            population.Visible[handle.Slot] = false;
            population.Generations[handle.Slot]++;
            population.Free.Push(handle.Slot);
            population.Dirty.Add(handle.Slot);
            population.MarkSpatialOrderDirty();
            population.ResidentCount--;
            population.SourceRevision++;
            if (population.ResidentCount == 0)
            {
                population.HierarchyReach = 0;
                population.HasWorldBounds = false;
                population.HasMirrored = false;
            }
            _boundsDirty = true;
            _worldCellsDirty = true;
            InstanceCount--;
            return true;
        }

        /// <summary>True until all changed slots reach GPU storage.</summary>
        public bool HasPendingUploads
        {
            get
            {
                foreach (var population in _populations)
                {
                    if (population.Dirty.Count > 0 || population.GpuCommitPending) return true;
                }
                return false;
            }
        }

        /// <summary>Upload all changed slots before rendering.</summary>
        public void Flush()
        {
            FlushBudget(long.MaxValue);
        }

        /// <summary>Upload at most the specified source bytes. Suspend rendering until this method returns true.</summary>
        public bool FlushBudget(long byteBudget)
        {
            CheckDisposed();
            if (byteBudget < 64)
            {
                throw new ArgumentOutOfRangeException(nameof(byteBudget), "Allow at least the 64-byte default header.");
            }
            long flushStart = System.Diagnostics.Stopwatch.GetTimestamp();
            LastSpatialOrderMilliseconds = 0;
            LastWorldCellsMilliseconds = 0;
            try
            {
                long remaining = byteBudget;
                EnsureGroupWhenNeeded();
                // Outside culling and before the commits: no block is in transit.
                if (_gpuResident) InstanceStore.TryCompact();
                foreach (Population population in _populations)
                {
                    if (_gpuResident)
                    {
                        CommitGpu(population);
                        continue;
                    }
                    long uploaded = population.Upload(remaining);
                    UploadedBytes += uploaded;
                    remaining -= uploaded;
                    long spatialStart = System.Diagnostics.Stopwatch.GetTimestamp();
                    population.PrepareSpatialOrder();
                    LastSpatialOrderMilliseconds += ElapsedMilliseconds(spatialStart);
                }
                ReleaseGroupIfEmpty();
                if (_boundsDirty && _group != null)
                {
                    _group.SetGlobalBounds(InstanceCount == 0 ? new Bounds(Vector3.zero, Vector3.one) : _worldBounds);
                    _boundsDirty = false;
                }
                bool complete = !HasPendingUploads;
                if (complete && _worldCellsDirty)
                {
                    long worldCellsStart = System.Diagnostics.Stopwatch.GetTimestamp();
                    RefreshWorldCells();
                    LastWorldCellsMilliseconds = ElapsedMilliseconds(worldCellsStart);
                }
                return complete;
            }
            finally
            {
                LastFlushBudgetMilliseconds = ElapsedMilliseconds(flushStart);
            }
        }

        private static double ElapsedMilliseconds(long start)
        {
            return (System.Diagnostics.Stopwatch.GetTimestamp() - start) * 1000.0 /
                System.Diagnostics.Stopwatch.Frequency;
        }

        /// <summary>Release empty population storage and shrink unused trailing capacity without changing live handles.</summary>
        public void TrimExcess()
        {
            CheckDisposed();
            foreach (var population in _populations)
            {
                population.TrimExcess();
            }
            ReleaseGroupIfEmpty();
        }

        // After a shader import, the group draws nothing with the materials that it registered before the import.
        // Register the materials of the affected populations again. All of them are unregistered first, so the group
        // also releases a material that several populations share.
        private void RefreshSourceAssets(ICollection<EntityId> instanceIds)
        {
            if (_disposed || _group == null) return;
            var affected = new List<Population>();
            foreach (Population population in _populations)
            {
                if (population.UsesAny(instanceIds)) affected.Add(population);
            }
            if (affected.Count == 0) return;
            InstanceCullScheduler.CancelOwner(this);
            foreach (Population population in affected)
            {
                population.UnregisterMaterials();
            }
            foreach (Population population in affected)
            {
                population.RegisterMaterials();
            }
        }

        // Create the group before the first population creates storage. Empty renderers then cost no culling callback.
        private void EnsureGroupWhenNeeded()
        {
            if (_group != null) return;
            bool needed = false;
            foreach (Population population in _populations)
            {
                needed |= population.Capacity > 0;
            }
            if (!needed) return;
            _group = new BatchRendererGroup(Cull, IntPtr.Zero);
            _group.SetEnabledViewTypes(new[] { BatchCullingViewType.Camera, BatchCullingViewType.Light });
            _group.SetGlobalBounds(InstanceCount == 0 ? new Bounds(Vector3.zero, Vector3.one) : _worldBounds);
            _boundsDirty = false;
            foreach (Population population in _populations)
            {
                population.AttachGroup(_group);
            }
        }

        // Remove the group after every population releases its storage. Queued culling work for it is cancelled.
        private void ReleaseGroupIfEmpty()
        {
            if (_group == null) return;
            foreach (Population population in _populations)
            {
                if (population.Buffer != null || population.Capacity > 0) return;
            }
            InstanceCullScheduler.CancelOwner(this);
            // A renderer without storage keeps no renderer-wide culling buffers.
            ReleaseBatchBuffers();
            foreach (Population population in _populations)
            {
                population.DetachGroup();
            }
            _group.Dispose();
            _group = null;
        }

        private void IncludeBounds(Population population, Matrix4x4 transform)
        {
            Bounds bounds = InstancePrototype.TransformBounds(population.Prototype.Bounds, transform);
            IncludeBounds(population, bounds, Reach(bounds, transform));
        }

        // The distance from the position of an instance to the end of its bounds.
        private static float Reach(Bounds bounds, Matrix4x4 transform)
        {
            Vector3 source = new Vector3(transform.m03, transform.m13, transform.m23);
            return (bounds.center - source).magnitude + bounds.extents.magnitude;
        }

        private void IncludeBounds(Population population, Bounds bounds, float reach)
        {
            population.HierarchyReach = Mathf.Max(population.HierarchyReach, reach);
            population.IncludeWorldBounds(bounds);
            if (InstanceCount == 0)
            {
                _worldBounds = bounds;
            }
            else
            {
                _worldBounds.Encapsulate(bounds);
            }
            _boundsDirty = true;
        }

        private void IncludeStaticCasterChange(Population population, Matrix4x4 transform)
        {
            if (!population.StaticCaster) return;
            Bounds bounds = InstancePrototype.TransformBounds(population.Prototype.Bounds, transform);
            IncludeStaticCasterBounds(population, bounds, bounds.extents.magnitude);
        }

        // The splits where a static caster of the population can draw, so a change of these casters does not redraw the
        // other cached levels (Unreal invalidates only the virtual shadow pages where a changed primitive renders).
        // The texel rule (SetSplitRules) skips a caster whose bound diameter is below MinimumShadowTexels texels of the
        // split. The bound diameter is at most twice the population's reach (or the given reach). A cached split skips
        // the population when its receivers are beyond the shadow distance (BeyondShadowRangeSplits).
        private StaticCasterLimits GetStaticCasterLimits(Population population, float reach = 0f)
        {
            float minimumTexels = population.Quality.MinimumShadowTexels > 0 ? population.Quality.MinimumShadowTexels :
                MinimumShadowTexels;
            reach = Mathf.Max(reach, population.HierarchyReach);
            return new StaticCasterLimits
            {
                TexelSize = minimumTexels > 0 && reach > 0 ? 2f * reach / minimumTexels : float.PositiveInfinity,
                ShadowDistance = GetShadowDistance(population)
            };
        }

        private void IncludeStaticCasterBounds(Population population, Bounds bounds, float reach = 0f)
        {
            if (ReportedByVirtualGeometry(population))
            {
                _virtualGeometryCasterChanges = true;
                return;
            }
            IncludeStaticCasterBounds(bounds, GetStaticCasterLimits(population, reach));
        }

        private void IncludeStaticCasterBounds(Bounds bounds, StaticCasterLimits limits)
        {
            if (_hasStaticCasterChanges)
            {
                _staticCasterChanges.Encapsulate(bounds);
            }
            else
            {
                _staticCasterChanges = bounds;
                _hasStaticCasterChanges = true;
            }
            IncludeStaticCasterPart(bounds, limits);
        }

        // Adds the bounds to a part that they touch, as a new part, or (all parts used) to the part whose volume grows
        // least. A merged part keeps the larger limits.
        private void IncludeStaticCasterPart(Bounds bounds, StaticCasterLimits limits)
        {
            int best = -1;
            bool touches = false;
            float bestGrowth = float.MaxValue;
            for (int index = 0; index < _staticCasterChangeParts.Count && !touches; index++)
            {
                Bounds part = _staticCasterChangeParts[index];
                touches = part.Intersects(bounds);
                Bounds merged = part;
                merged.Encapsulate(bounds);
                float growth = Volume(merged) - Volume(part);
                if (!touches && growth >= bestGrowth) continue;

                bestGrowth = growth;
                best = index;
            }
            if (best >= 0 && (touches || _staticCasterChangeParts.Count >= MaximumStaticCasterChangeParts))
            {
                Bounds part = _staticCasterChangeParts[best];
                part.Encapsulate(bounds);
                _staticCasterChangeParts[best] = part;
                _staticCasterChangeLimits[best] = StaticCasterLimits.Max(_staticCasterChangeLimits[best], limits);
                return;
            }
            _staticCasterChangeParts.Add(bounds);
            _staticCasterChangeLimits.Add(limits);
        }

        private static float Volume(Bounds bounds)
        {
            Vector3 size = bounds.size;
            return size.x * size.y * size.z;
        }

        /// <summary>Release all batches and buffers. Repeated disposal is safe.</summary>
        public void Dispose()
        {
            if (_disposed) return;
            _disposed = true;
            if (InstanceCount > 0 && HasStaticCasters())
            {
                if (TryGetStaticCasterReach(out Bounds reach)) InstanceShadowSplits.NotifyStaticCastersChanged(reach);
                else InstanceShadowSplits.NotifyStaticCastersChanged();
            }
            DisposeVirtualGeometry();
            InstanceCullScheduler.CancelOwner(this);
            InstanceOcclusion.Remove(this);
            InstanceShadowSplits.SetFreezeDistances(this, null);
            InstancePrototypeCompiler.SourceAssetsChanged -= RefreshSourceAssets;
            RenderPipelineManager.endContextRendering -= EndContext;
            RenderPipelineManager.beginCameraRendering -= BeginCamera;
            RenderPipelineManager.endCameraRendering -= EndCamera;
            foreach (Population population in _populations)
            {
                population.Dispose();
            }
            InstanceWorldCells.RemoveSource(_worldSourceId);
            foreach (InstancePrototypeRegistration registration in _prototypeRegistrations)
            {
                registration.Dispose();
            }
            _group?.Dispose();
            _group = null;
            _disabledHistory.Dispose();
            ReleaseRetiredSelections();
            _noRegions.Dispose();
            _noBounds.Dispose();
            _noSplitOverflow.Dispose();
            _noPageMarks.Dispose();
            _noPageMarkViews.Dispose();
            _casterBoxes?.Dispose();
            _casterBoxes = null;
            _bucketDemand?.Dispose();
            _bucketDemand = null;
            DisposeBatch();
            DisposeGpuStorage();
            _registry.Clear();
            _worldCellCounts.Clear();
            _prototypeRegistrations.Clear();
            _populations.Clear();
            InstanceCount = 0;
        }

        private static Vector3 Position(Matrix4x4 transform)
        {
            return new Vector3(transform.m03, transform.m13, transform.m23);
        }

        private void ChangeWorldCellCount(int prototype, Matrix4x4 transform, int change)
        {
            if (_worldCellSize != InstanceWorldCells.GetCellSize(_worldContentKind)) return;
            ChangeWorldCellCount(prototype, InstanceWorldCells.GetCell(Position(transform), _worldContentKind), change);
        }

        private void ChangeWorldCellCount(int prototype, InstanceWorldCellId cell, int change)
        {
            var key = new InstanceWorldCells.CellPrototypeKey(cell, _prototypeRegistrations[prototype].Id);
            _worldCellCounts.TryGetValue(key, out int count);
            count = checked(count + change);
            if (count == 0) _worldCellCounts.Remove(key);
            else _worldCellCounts[key] = count;
        }

        private void RefreshWorldCells()
        {
            float cellSize = InstanceWorldCells.GetCellSize(_worldContentKind);
            if (_worldCellSize != cellSize)
            {
                _worldCellCounts.Clear();
                _worldCellSize = cellSize;
                for (int prototype = 0; prototype < _populations.Count; prototype++)
                {
                    Population population = _populations[prototype];
                    if (_gpuResident)
                    {
                        AddAllRangeCells(prototype, population);
                        continue;
                    }
                    for (int slot = 0; slot < population.HighWater; slot++)
                    {
                        if (population.Active[slot])
                        {
                            ChangeWorldCellCount(prototype, population.Transforms[slot], 1);
                        }
                    }
                }
            }
            // The counts are keyed by cells of this renderer's content kind, as an InstanceWorldCellUpdate would key them.
            InstanceWorldCells.CommitCounts(_worldSourceId, _worldContentKind, _worldCellCounts,
                InstanceCellResidencyState.Resident);
            _worldHierarchy = InstanceWorldHierarchy.Build(_worldSourceId, _hierarchySettings);
            _worldCellsDirty = false;
        }
        #endregion

        /// <summary>Read one pooled view for validation. This method stalls the GPU and must not run during normal rendering.</summary>
        public uint[] ReadDrawCountsForDiagnostics(int viewIndex = 0)
        {
            CheckDisposed();
            var counts = new List<uint>();
            BatchView batch = _lastCullBatched && viewIndex >= 0 && viewIndex < _batchViews.Count ?
                _batchViews[viewIndex] : null;
            for (int index = 0; index < _populations.Count; index++)
            {
                Population population = _populations[index];
                if (_lastCullBatched)
                {
                    if (batch != null) TryReadBatchCounts(batch, index, population, counts);
                    continue;
                }
                if (!population.TryGetView(viewIndex, out ViewBuffers view))
                {
                    continue;
                }
                var data = new uint[view.UsedArgumentCount(population)];
                view.Arguments.GetData(data);
                for (int i = 1; i < data.Length; i += 5)
                {
                    counts.Add(data[i]);
                }
            }
            return counts.ToArray();
        }
        /// <summary>Read this camera's current draw counts. This diagnostic stalls the GPU and allocates result storage.</summary>
        public uint[] ReadCameraDrawCounts(Camera camera)
        {
            CheckDisposed();
            var counts = new List<uint>();
            for (int index = 0; index < _populations.Count; index++)
            {
                Population population = _populations[index];
                if (_lastCullBatched)
                {
                    foreach (BatchView batch in _batchViews)
                    {
                        if (batch.DrewForCamera(index, camera, Time.frameCount))
                        {
                            TryReadBatchCounts(batch, index, population, counts);
                        }
                    }
                    continue;
                }
                foreach (var view in population.Views)
                {
                    if (view.Camera != camera || view.Frame != Time.frameCount) continue;
                    var arguments = new uint[view.UsedArgumentCount(population)];
                    view.Arguments.GetData(arguments);
                    for (int i = 1; i < arguments.Length; i += 5)
                    {
                        counts.Add(arguments[i]);
                    }
                }
            }
            return counts.ToArray();
        }

        // The adaptive Hi-Z of a camera counts the candidates of a sample against a floor (InstanceOcclusion). An instance
        // of an expensive mesh counts as one candidate for each OcclusionWeightTriangles of its LOD0 triangles, so a few
        // thousand trees keep Hi-Z on, and the rejection becomes a share of the saved triangles.
        internal const int OcclusionWeightTriangles = 1000;

        internal static uint OcclusionWeight(int instanceTriangles)
        {
            return (uint)Mathf.Max(1, instanceTriangles / OcclusionWeightTriangles);
        }

        internal static uint WeightedCount(uint count, uint weight)
        {
            return (uint)Math.Min(uint.MaxValue, (ulong)count * weight);
        }

        // Binds the camera Hi-Z of a select kernel with occlusion.
        private void SetOcclusionInputs(CommandBuffer cmd, int kernel, in InstanceVisibilityContext visibility)
        {
            cmd.SetComputeTextureParam(_shader, kernel, CullIds.OcclusionDepth, visibility.DepthPyramid);
            cmd.SetComputeMatrixParam(_shader, CullIds.OcclusionViewProjection, visibility.ViewProjection);
            cmd.SetComputeVectorParam(_shader, CullIds.OcclusionSize, new Vector4(visibility.Width, visibility.Height,
                visibility.Levels, SystemInfo.usesReversedZBuffer ? 1 : 0));
            cmd.SetComputeFloatParam(_shader, CullIds.OcclusionBias, visibility.Bias);
            cmd.SetComputeIntParam(_shader, CullIds.OcclusionFlipY, SystemInfo.graphicsUVStartsAtTop ? 1 : 0);
        }

        // Reports the sample counts (candidates, visible) of a select with occlusion to the adaptive Hi-Z of the camera.
        private static void RequestOcclusionReport(CommandBuffer cmd, GraphicsBuffer statistics, Camera camera,
            int sampleId, uint weight)
        {
            cmd.RequestAsyncReadback(statistics, request =>
            {
                if (request.hasError || !camera) return;
                var values = request.GetData<uint>();
                if (values.Length >= 2)
                {
                    InstanceVisibility.Report(camera, sampleId, WeightedCount(values[0], weight),
                        WeightedCount(values[1], weight));
                }
            });
        }

        private bool TryResolve(InstanceHandle handle, out Population population)
        {
            population = null;
            if (handle.Owner != _owner || handle.Prototype < 0 || handle.Prototype >= _populations.Count) return false;
            population = _populations[handle.Prototype];
            return handle.Slot >= 0 && handle.Slot < population.HighWater && population.Active[handle.Slot] &&
                population.Generations[handle.Slot] == handle.Generation;
        }

        private void CheckDisposed()
        {
            if (_disposed)
            {
                throw new ObjectDisposedException(nameof(InstanceRenderer));
            }
        }

        /// <summary>
        /// True lets instances draw per-object motion vectors. False uses camera reprojection for all instances.
        /// Set it for A/B measurements only.
        /// </summary>
        public static bool ObjectMotionVectors { get; set; } = true;

        /// <summary>
        /// True lets GPU-resident renderers, for example terrain detail grass, draw per-object motion vectors.
        /// False uses camera reprojection for them. Set it for A/B measurements only.
        /// </summary>
        public static bool GpuResidentMotionVectors { get; set; } = true;

        // Static instances move only by shader deformation, such as wind. That motion is below a pixel on coarser
        // levels, where camera reprojection is enough. Only the finest level draws per-object motion vectors.
        private bool HasMotionVectors(InstancePrototype.Part part)
        {
            return DrawsObjectMotion(part) && (!_staticTransforms || (part.Lod == 0 && part.MeshLevel == 0));
        }

        private bool DrawsObjectMotion(InstancePrototype.Part part)
        {
            return part.HasMotion && ObjectMotionVectors && (GpuResidentMotionVectors || !_gpuResident);
        }

        private static void ValidateTransform(Matrix4x4 transform)
        {
            for (int i = 0; i < 16; i++)
            {
                if (float.IsNaN(transform[i]) || float.IsInfinity(transform[i]))
                {
                    throw new ArgumentException("Instance transforms must contain finite values.");
                }
            }
            if (Mathf.Abs(transform.determinant) < 0.000001f || transform.m30 != 0 || transform.m31 != 0 ||
                transform.m32 != 0 || transform.m33 != 1)
            {
                throw new ArgumentException("Instance transforms must be affine and invertible.");
            }
        }

        private readonly Stack<Camera> _cameraViews = new();
        // The filter of the camera that the current cull serves. Null for shadow views and cameras without a filter.
        private InstanceCameraFilter _viewFilter;

        private long RecordCameraEvaluation(Camera camera)
        {
            if (ReferenceEquals(camera, null)) return 0;
            lock (_cameraEvaluations)
            {
                long sequence = ++_cameraEvaluationSequence;
                _cameraEvaluations.GetValue(camera, _ => new CameraEvaluation()).Sequence = sequence;
                return sequence;
            }
        }

        private void BeginCamera(ScriptableRenderContext context, Camera camera)
        {
            using var begin = BeginCameraMarker.Auto();
            RecordCameraEvaluation(camera);
            if (RenderingEnabled)
            {
                using var group = BeginCameraGroupMarker.Auto();
                EnsureGroupWhenNeeded();
                RequestMeshStorage(camera);
            }
            foreach (Population population in _populations)
            {
                population.AdvanceFrame(Time.frameCount);
                if (RenderingEnabled && _gpuResident)
                {
                    using var commit = BeginCameraCommitMarker.Auto();
                    CommitGpu(population);
                }
                else if (RenderingEnabled)
                {
                    using var upload = BeginCameraUploadMarker.Auto();
                    UploadedBytes += population.Upload(long.MaxValue);
                }
                using var wind = BeginCameraWindMarker.Auto();
                UploadedBytes += population.UpdateWind();
            }
            _cameraContexts.Push(context);
            _cameraViews.Push(camera);
            _renderContext = context;
            _hasRenderContext = true;
        }

        private void EndCamera(ScriptableRenderContext context, Camera camera)
        {
            InstanceCullScheduler.Cancel(camera);
            if (_cameraContexts.Count > 0)
            {
                _cameraContexts.Pop();
                _cameraViews.Pop();
            }
            _hasRenderContext = _cameraContexts.Count > 0;
            if (_hasRenderContext)
            {
                _renderContext = _cameraContexts.Peek();
            }
        }
        private void EndContext(ScriptableRenderContext context, List<Camera> cameras)
        {
            // Each callback owns an output slot until all cameras in the context have submitted.
            _viewCursor = 0;
            ReleaseRetiredSelections();
            ReleaseUnusedBatchLists(Time.renderedFrameCount);
            ReleaseUnusedMeshStorage(Time.renderedFrameCount);
        }

        // Selection buffers that a cull replaced. Queued culling commands of the context can still use them.
        private readonly List<GraphicsBuffer> _retiredSelections = new();

        private void ReleaseRetiredSelections()
        {
            foreach (GraphicsBuffer buffer in _retiredSelections) buffer.Dispose();
            _retiredSelections.Clear();
        }

        // A selection buffer with at least the given entries (16 bytes each). The select pass writes it and the cull
        // passes of the same view read it, so all views of a population (or all batch views of the arena) share one.
        // Different populations keep different buffers, so the GPU can overlap their culls (memory stage M4a1). The
        // buffer only grows: a storage rebuild releases a population selection, and an arena layout the arena selection.
        private GraphicsBuffer EnsureSelection(ref GraphicsBuffer selection, int entries)
        {
            entries = Math.Max(1, entries);
            if (selection != null && selection.count >= entries) return selection;
            if (selection != null) _retiredSelections.Add(selection);
            selection = new GraphicsBuffer(GraphicsBuffer.Target.Structured, entries, 16);
            return selection;
        }

        // Property IDs of the culling shader. A name string is hashed again on each call, and the culling sets about
        // 50 values for each population in each view.
        private static class CullIds
        {
            internal static readonly int AnimatedFade = Shader.PropertyToID("_AnimatedFade");
            internal static readonly int ArgumentBase = Shader.PropertyToID("_ArgumentBase");
            internal static readonly int Arguments = Shader.PropertyToID("_Arguments");
            internal static readonly int BatchCullGroups = Shader.PropertyToID("_BatchCullGroups");
            internal static readonly int BatchGroupCount = Shader.PropertyToID("_BatchGroupCount");
            internal static readonly int BatchPopulations = Shader.PropertyToID("_BatchPopulations");
            internal static readonly int BatchSegmentCount = Shader.PropertyToID("_BatchSegmentCount");
            internal static readonly int BatchSegments = Shader.PropertyToID("_BatchSegments");
            internal static readonly int BatchSelectGroups = Shader.PropertyToID("_BatchSelectGroups");
            internal static readonly int BatchSplitRules = Shader.PropertyToID("_BatchSplitRules");
            internal static readonly int ClearBase = Shader.PropertyToID("_ClearBase");
            internal static readonly int BakedOccluderCount = Shader.PropertyToID("_BakedOccluderCount");
            internal static readonly int BakedOccluders = Shader.PropertyToID("_BakedOccluders");
            internal static readonly int Bounds = Shader.PropertyToID("_Bounds");
            internal static readonly int BucketCount = Shader.PropertyToID("_BucketCount");
            internal static readonly int BucketDemand = Shader.PropertyToID("_BucketDemand");
            internal static readonly int SplitOverflow = Shader.PropertyToID("_SplitOverflow");
            internal static readonly int SplitOverflowEnabled = Shader.PropertyToID("_SplitOverflowEnabled");
            internal static readonly int PageMarks = Shader.PropertyToID("_PageMarks");
            internal static readonly int PageMarkViews = Shader.PropertyToID("_PageMarkViews");
            internal static readonly int PageMarksEnabled = Shader.PropertyToID("_PageMarksEnabled");
            internal static readonly int CasterBoxes = Shader.PropertyToID("_CasterBoxes");
            internal static readonly int CasterBoxHeader = Shader.PropertyToID("_CasterBoxHeader");
            internal static readonly int ResidentPages = Shader.PropertyToID("_ResidentPages");
            internal static readonly int FillPageRects = Shader.PropertyToID("_FillPageRects");
            internal static readonly int FillPageRectsEnabled = Shader.PropertyToID("_FillPageRectsEnabled");
            internal static readonly int BucketDemandBase = Shader.PropertyToID("_BucketDemandBase");
            internal static readonly int BucketRegions = Shader.PropertyToID("_BucketRegions");
            internal static readonly int BucketStride = Shader.PropertyToID("_BucketStride");
            internal static readonly int Camera = Shader.PropertyToID("_Camera");
            internal static readonly int Capacity = Shader.PropertyToID("_Capacity");
            internal static readonly int ClearCount = Shader.PropertyToID("_ClearCount");
            internal static readonly int ClusterArgumentOffset = Shader.PropertyToID("_ClusterArgumentOffset");
            internal static readonly int ClusterArguments = Shader.PropertyToID("_ClusterArguments");
            internal static readonly int ClusterList = Shader.PropertyToID("_ClusterList");
            internal static readonly int ClusterListBase = Shader.PropertyToID("_ClusterListBase");
            internal static readonly int Clusters = Shader.PropertyToID("_Clusters");
            internal static readonly int Count = Shader.PropertyToID("_Count");
            internal static readonly int CrossFade = Shader.PropertyToID("_CrossFade");
            internal static readonly int FadeWidths = Shader.PropertyToID("_FadeWidths");
            internal static readonly int HistoryFrame = Shader.PropertyToID("_HistoryFrame");
            internal static readonly int InstanceData = Shader.PropertyToID("_InstanceData");
            internal static readonly int DerivedCenter = Shader.PropertyToID("_DerivedCenter");
            internal static readonly int DerivedExtents = Shader.PropertyToID("_DerivedExtents");
            internal static readonly int DerivedLod = Shader.PropertyToID("_DerivedLod");
            internal static readonly int DerivedInverse = Shader.PropertyToID("_DerivedInverse");
            // The store block of a GPU-resident population (InstanceStore): its first data byte and first slot state.
            internal static readonly int InstanceDataBase = Shader.PropertyToID("_InstanceDataBase");
            internal static readonly int SlotStateBase = Shader.PropertyToID("_SlotStateBase");
            internal static readonly int DerivedBounds = Shader.PropertyToID("_DerivedBounds");
            internal static readonly int DerivedOrientation = Shader.PropertyToID("_DerivedOrientation");
            internal static readonly int SlotState = Shader.PropertyToID("_SlotState");
            internal static readonly int Lod = Shader.PropertyToID("_Lod");
            internal static readonly int LodCount = Shader.PropertyToID("_LodCount");
            internal static readonly int LodHistory = Shader.PropertyToID("_LodHistory");
            internal static readonly int MeasureOcclusion = Shader.PropertyToID("_MeasureOcclusion");
            internal static readonly int MeshCenter = Shader.PropertyToID("_MeshCenter");
            internal static readonly int MeshExtents = Shader.PropertyToID("_MeshExtents");
            internal static readonly int MeshFade = Shader.PropertyToID("_MeshFade");
            internal static readonly int MeshHistory = Shader.PropertyToID("_MeshHistory");
            internal static readonly int MeshLevel = Shader.PropertyToID("_MeshLevel");
            internal static readonly int MeshLevels = Shader.PropertyToID("_MeshLevels");
            internal static readonly int MeshMetric = Shader.PropertyToID("_MeshMetric");
            internal static readonly int MeshSelection = Shader.PropertyToID("_MeshSelection");
            internal static readonly int OcclusionBias = Shader.PropertyToID("_OcclusionBias");
            internal static readonly int OcclusionDepth = Shader.PropertyToID("_OcclusionDepth");
            internal static readonly int OcclusionFlipY = Shader.PropertyToID("_OcclusionFlipY");
            internal static readonly int OcclusionSize = Shader.PropertyToID("_OcclusionSize");
            internal static readonly int OcclusionStatistics = Shader.PropertyToID("_OcclusionStatistics");
            internal static readonly int OcclusionViewProjection = Shader.PropertyToID("_OcclusionViewProjection");
            internal static readonly int OutputSplits = Shader.PropertyToID("_OutputSplits");
            internal static readonly int Part = Shader.PropertyToID("_Part");
            internal static readonly int PartCount = Shader.PropertyToID("_PartCount");
            internal static readonly int PartData = Shader.PropertyToID("_PartData");
            internal static readonly int PartFlip = Shader.PropertyToID("_PartFlip");
            internal static readonly int PartLod = Shader.PropertyToID("_PartLod");
            internal static readonly int PartMaterialFade = Shader.PropertyToID("_PartMaterialFade");
            internal static readonly int PartParameters = Shader.PropertyToID("_PartParameters");
            internal static readonly int SplitPages = Shader.PropertyToID("_SplitPages");
            internal static readonly int MergePages = Shader.PropertyToID("_MergePages");
            internal static readonly int PartPages = Shader.PropertyToID("_PartPages");
            internal static readonly int MergedLists = Shader.PropertyToID("_MergedLists");
            internal static readonly int PercentageLods = Shader.PropertyToID("_PercentageLods");
            internal static readonly int PlaneCount = Shader.PropertyToID("_PlaneCount");
            internal static readonly int Planes = Shader.PropertyToID("_Planes");
            internal static readonly int Quality = Shader.PropertyToID("_Quality");
            internal static readonly int Selection = Shader.PropertyToID("_Selection");
            internal static readonly int SelectionMode = Shader.PropertyToID("_SelectionMode");
            internal static readonly int SpatialOrder = Shader.PropertyToID("_SpatialOrder");
            internal static readonly int SplitBucketStride = Shader.PropertyToID("_SplitBucketStride");
            internal static readonly int SplitCount = Shader.PropertyToID("_SplitCount");
            internal static readonly int SplitRules = Shader.PropertyToID("_SplitRules");
            internal static readonly int Splits = Shader.PropertyToID("_Splits");
            internal static readonly int Thresholds = Shader.PropertyToID("_Thresholds");
            internal static readonly int TransitionTime = Shader.PropertyToID("_TransitionTime");
            internal static readonly int UseBucketRegions = Shader.PropertyToID("_UseBucketRegions");
            internal static readonly int UpdateMeshHistory = Shader.PropertyToID("_UpdateMeshHistory");
            internal static readonly int UseSpatialOrder = Shader.PropertyToID("_UseSpatialOrder");
            internal static readonly int ViewFade = Shader.PropertyToID("_ViewFade");
            internal static readonly int Visible = Shader.PropertyToID("_Visible");
        }

        // One CPU marker for each content kind. Profiles then show which renderers own the culling callbacks.
        private static readonly Unity.Profiling.ProfilerMarker[] CullMarkers = CreateCullMarkers();
        // CPU sections of a cull callback: the draw command output and the end of the cull (batch passes, submit).
        // CPU sections of the camera start: batch group, GPU commit or CPU upload of each population, wind data.
        private static readonly Unity.Profiling.ProfilerMarker BeginCameraMarker = new("Looga.Begin Camera");
        private static readonly Unity.Profiling.ProfilerMarker BeginCameraGroupMarker = new("Looga.Begin Camera Group");
        private static readonly Unity.Profiling.ProfilerMarker BeginCameraCommitMarker = new("Looga.Begin Camera Commit");
        private static readonly Unity.Profiling.ProfilerMarker BeginCameraUploadMarker = new("Looga.Begin Camera Upload");
        private static readonly Unity.Profiling.ProfilerMarker BeginCameraWindMarker = new("Looga.Begin Camera Wind");
        private static readonly Unity.Profiling.ProfilerMarker CullCommandsMarker = new("Looga.Cull Commands");
        private static readonly Unity.Profiling.ProfilerMarker CullEndMarker = new("Looga.Cull End");
        private static readonly Unity.Profiling.ProfilerMarker CullBatchPlanMarker = new("Looga.Cull Batch Plan");
        private static readonly Unity.Profiling.ProfilerMarker CullRulesMarker = new("Looga.Cull Rules");
        private static readonly Unity.Profiling.ProfilerMarker CullBatchAddMarker = new("Looga.Cull Batch Add");
        private static readonly Unity.Profiling.ProfilerMarker CullHierarchyMarker = new("Looga.Cull Hierarchy");
        private static readonly Unity.Profiling.ProfilerMarker CullPartsMarker = new("Looga.Cull Parts");
        // GPU samplers: a sampler made with GPU data gives the GPU time of its command buffer section. A string sample
        // gives only CPU time.
        private static readonly UnityEngine.Profiling.CustomSampler CullCameraGpuSample =
            UnityEngine.Profiling.CustomSampler.Create("Looga Instances.Cull Camera", true);
        private static readonly UnityEngine.Profiling.CustomSampler CullLightGpuSample =
            UnityEngine.Profiling.CustomSampler.Create("Looga Instances.Cull Light", true);
        private static readonly UnityEngine.Profiling.CustomSampler StorageGpuSample =
            UnityEngine.Profiling.CustomSampler.Create("Looga Instances.Storage", true);
        // Sections of a culling command buffer, for MeasureCulling. Camera samplers first, then light samplers.
        private enum CullSection
        {
            Select,
            Lod,
            Append,
            Clamp
        }
        private static readonly UnityEngine.Profiling.CustomSampler[] SectionGpuSamples = CreateSectionSamples();

        private static UnityEngine.Profiling.CustomSampler[] CreateSectionSamples()
        {
            string[] names = Enum.GetNames(typeof(CullSection));
            var samplers = new UnityEngine.Profiling.CustomSampler[names.Length * 2];
            for (int index = 0; index < names.Length; index++)
            {
                samplers[index] = UnityEngine.Profiling.CustomSampler.Create("Looga Instances." + names[index] + " Camera", true);
                samplers[names.Length + index] = UnityEngine.Profiling.CustomSampler.Create("Looga Instances." + names[index] + " Light", true);
            }
            return samplers;
        }

        private static UnityEngine.Profiling.CustomSampler SectionSample(CullSection section, bool shadow)
        {
            return SectionGpuSamples[(shadow ? SectionGpuSamples.Length / 2 : 0) + (int)section];
        }

        private static Unity.Profiling.ProfilerMarker[] CreateCullMarkers()
        {
            var names = Enum.GetNames(typeof(InstanceWorldContentKind));
            var markers = new Unity.Profiling.ProfilerMarker[names.Length];
            for (int i = 0; i < names.Length; i++)
            {
                markers[i] = new Unity.Profiling.ProfilerMarker("Looga.Cull " + names[i]);
            }
            return markers;
        }

        private JobHandle Cull(BatchRendererGroup group, BatchCullingContext context, BatchCullingOutput output, IntPtr userContext)
        {
            using (CullMarkers[(int)_worldContentKind].Auto())
            {
                return CullViews(context, output);
            }
        }

        // Lays out the demand ranges of the populations again after a population was added.
        private void EnsureDemandBuffer()
        {
            if (_bucketDemand != null && _demandPopulations == _populations.Count) return;
            int total = 0;
            foreach (Population population in _populations)
            {
                population.DemandBase = total;
                population.DemandUsed = false;
                total += population.DemandLength;
            }
            _bucketDemand?.Dispose();
            _demandZeros = new uint[Math.Max(1, total)];
            _bucketDemand = new GraphicsBuffer(GraphicsBuffer.Target.Structured, _demandZeros.Length, 4);
            _bucketDemand.SetData(_demandZeros);
            _demandPopulations = _populations.Count;
            _demandUsers.Clear();
            _demandVersion++;
        }

        private void RequestDemandReadback(CommandBuffer cmd)
        {
            double now = Time.realtimeSinceStartupAsDouble;
            if (_demandPending || now - _demandTime < Population.DemandReadbackSeconds) return;
            _demandPending = true;
            _demandTime = now;
            _requestedDemandVersion = _demandVersion;
            _demandRequested.Clear();
            foreach (Population population in _demandUsers)
            {
                population.DemandUsed = false;
                _demandRequested.Add(population);
            }
            _demandUsers.Clear();
            // The cached callback keeps culling free of per-frame garbage.
            _demandReadback ??= OnDemandReadback;
            cmd.RequestAsyncReadback(_bucketDemand, _demandReadback);
            cmd.SetBufferData(_bucketDemand, _demandZeros);
        }

        private void OnDemandReadback(AsyncGPUReadbackRequest request)
        {
            _demandPending = false;
            // A new layout replaced the buffer in the meantime.
            if (request.hasError || _disposed || _requestedDemandVersion != _demandVersion) return;
            NativeArray<uint> demand = request.GetData<uint>();
            foreach (Population population in _demandRequested)
            {
                population.ApplyDemand(demand.GetSubArray(population.DemandBase, population.DemandLength));
            }
        }

        private unsafe JobHandle CullViews(BatchCullingContext context, BatchCullingOutput output)
        {
            // A shadow renderer's view cull is a camera cull whose views are shadow splits of a light.
            InstanceShadowSplits.ViewCull viewCull = context.viewType == BatchCullingViewType.Camera &&
                InstanceShadowSplits.TryGetViewCull(InstanceShadowSplits.ViewEntityId(context.viewID), out InstanceShadowSplits.ViewCull found)
                ? found
                : null;
            Camera camera = viewCull == null && context.viewType == BatchCullingViewType.Camera &&
                _cameraViews.Count > 0 ? _cameraViews.Peek() : null;
            _viewFilter = camera && camera.TryGetComponent(out InstanceCameraFilter filter) &&
                filter.isActiveAndEnabled ? filter : null;
            // Advance camera diagnostics before an empty cull can return.
            long evaluationSequence = RecordCameraEvaluation(camera);
            TrackStaticCasterChanges();
            bool measure = MeasureCulling;
            if (measure && Time.frameCount != _cullStatsFrame)
            {
                LastCameraCullStats = _cameraCullStats;
                LastLightCullStats = _lightCullStats;
                _cameraCullStats = default;
                _lightCullStats = default;
                _cullStatsFrame = Time.frameCount;
            }
            if (!RenderingEnabled) return default;
            // A view cull culls on its own layer. The rendering camera's mask decides whether the casters draw.
            uint cullingMask = viewCull != null ? viewCull.CameraCullingMask : context.cullingLayerMask;
            if (_disposed || InstanceCount == 0 || (cullingMask & (1u << _layer)) == 0 ||
                (context.viewType != BatchCullingViewType.Camera && context.viewType != BatchCullingViewType.Light)) return default;
            if (context.viewType == BatchCullingViewType.Light &&
                InstanceShadowSplits.IsIgnored(InstanceShadowSplits.ViewEntityId(context.viewID))) return default;
            // A view cull of the light selects with the LOD parameters of the light's cull.
            if (context.viewType == BatchCullingViewType.Light)
            {
                InstanceShadowSplits.RecordLightLod(InstanceShadowSplits.ViewEntityId(context.viewID), context.lodParameters);
            }
            // A light cull whose splits a view cull draws has no work.
            if (context.viewType == BatchCullingViewType.Light && DrawsAllSplitsInViewCull(context)) return default;
            bool shadow = context.viewType == BatchCullingViewType.Light || viewCull != null;
            BeginVirtualGeometryView(shadow,
                viewCull != null ? viewCull.LightInstanceId : InstanceShadowSplits.ViewEntityId(context.viewID),
                _cameraViews.Count > 0 ? _cameraViews.Peek() : null);
            int commandCount = 0;
            int rangeCount = 0;
            bool needsStorage = false;
            foreach (Population population in _populations)
            {
                needsStorage |= population.MeshStorageReleased && NeedsMeshStorage(population, shadow);
                if (population.Buffer != null && population.HighWater > 0)
                {
                    commandCount += population.Prototype.PartCount * population.BucketsPerPart;
                    rangeCount += population.Prototype.PartCount;
                }
            }
            if (commandCount == 0 && !needsStorage) return default;
            int planeCount = viewCull != null ? viewCull.PlaneCount : context.cullingPlanes.Length;
            int splitCount = viewCull != null ? viewCull.Count : context.cullingSplits.Length;
            // Fail visible when a view exceeds the fixed plane budget.
            if (planeCount > _planes.Length || splitCount > _splits.Length)
            {
                planeCount = 0;
                splitCount = 0;
            }
            // A shadow view with several splits draws each split from its own visible list. One shared list
            // would draw every split's casters into every split. Each view of a view cull is a split.
            bool splitOutput = context.viewType == BatchCullingViewType.Light && splitCount > 1 ||
                viewCull != null && splitCount > 0;
            // With split output a part can have a static range (cache strips) and a dynamic range (levels). A view cull
            // has one range for each view (one batch layer each).
            if (splitOutput)
            {
                commandCount *= splitCount;
                rangeCount *= viewCull != null ? splitCount : 2;
            }
            float[] splitTexels = null;
            int dynamicOnlySplits = 0;
            int persistentSplits = 0;
            int windCachedSplits = 0;
            int cameraFreeSplits = 0;
            int viewCullSplits = 0;
            float[] windSafeDistances = null;
            bool texelRules;
            if (viewCull != null)
            {
                texelRules = splitOutput;
                splitTexels = viewCull.TexelSizes;
                windSafeDistances = viewCull.WindSafeDistances;
                for (int split = 0; split < splitCount; split++)
                {
                    InstanceShadowViewFlags flags = viewCull.Views[split].Flags;
                    int bit = 1 << split;
                    if ((flags & InstanceShadowViewFlags.DynamicOnly) != 0) dynamicOnlySplits |= bit;
                    if ((flags & InstanceShadowViewFlags.Persistent) != 0) persistentSplits |= bit;
                    if ((flags & InstanceShadowViewFlags.WindCached) != 0) windCachedSplits |= bit;
                    if ((flags & InstanceShadowViewFlags.CameraFree) != 0) cameraFreeSplits |= bit;
                }
                // As for the light splits below: the cache strips select their static casters without the camera.
                cameraFreeSplits |= persistentSplits;
            }
            else
            {
                texelRules = splitOutput && context.projectionType == BatchCullingProjectionType.Orthographic &&
                    InstanceShadowSplits.TryGetTexelSizes(InstanceShadowSplits.ViewEntityId(context.viewID), splitCount, out splitTexels,
                        out dynamicOnlySplits, out persistentSplits, out windCachedSplits, out windSafeDistances);
                // The splits whose static casters select without the camera: the cache strips (persistent) and the
                // splits that the shadow renderer marks (a cached level drawing its owed static casters).
                cameraFreeSplits = texelRules
                    ? persistentSplits | InstanceShadowSplits.GetCameraFreeSplits(InstanceShadowSplits.ViewEntityId(context.viewID))
                    : 0;
                // The splits that a view cull draws get no casters here.
                viewCullSplits = texelRules ? InstanceShadowSplits.GetViewCullSplits(InstanceShadowSplits.ViewEntityId(context.viewID)) : 0;
            }
            if (viewCull != null)
            {
                Array.Copy(viewCull.Planes, _planes, planeCount);
                for (int i = 0; i < splitCount; i++)
                {
                    _splits[i] = new Vector4(viewCull.Views[i].PlaneOffset, viewCull.Views[i].PlaneCount, 0, 0);
                }
            }
            else
            {
                for (int i = 0; i < planeCount; i++)
                {
                    Plane plane = context.cullingPlanes[i];
                    _planes[i] = new Vector4(plane.normal.x, plane.normal.y, plane.normal.z, plane.distance);
                }
                for (int i = 0; i < splitCount; i++)
                {
                    _splits[i] = new Vector4(context.cullingSplits[i].cullingPlaneOffset, context.cullingSplits[i].cullingPlaneCount, 0, 0);
                }
            }
            if (needsStorage) RequestVisibleMeshStorage(shadow, planeCount, splitCount, splitOutput);
            if (commandCount == 0) return default;
            var lod = context.lodParameters;
            if (viewCull != null && InstanceShadowSplits.TryGetLightLod(viewCull.LightInstanceId, out LODParameters lightLod))
            {
                lod = lightLod;
            }
            bool hasOcclusion = InstanceVisibility.TryGet(camera, out InstanceVisibilityContext visibility);
            InstanceVisibilityMode adaptiveMode = VisibilityMode;
            if (_worldHierarchy != null)
            {
                float hierarchyDistance = 0;
                float hierarchyReach = 0;
                foreach (Population population in _populations)
                {
                    if (shadow && population.Quality.ShadowMode == InstanceShadowMode.Off) continue;
                    float range = shadow ? GetShadowDistance(population) : GetViewDistance(population);
                    hierarchyDistance = Mathf.Max(hierarchyDistance, range);
                    hierarchyReach = Mathf.Max(hierarchyReach, population.HierarchyReach);
                }
                using (CullHierarchyMarker.Auto())
                LastHierarchyDecision = EvaluateHierarchy(planeCount, splitCount, lod.cameraPosition,
                    hierarchyDistance, hasOcclusion, hierarchyReach);
                // Reject the view before the allocations and the command buffer.
                // Each renderer gets one callback for each camera and shadow view, also when it is out of range.
                // Cache splits select without the camera frustum, so the hierarchy decision never rejects a view with
                // them (the cull shader still limits them to the shadow range).
                if (!LastHierarchyDecision.Visible && cameraFreeSplits == 0)
                {
                    _viewCursor++;
                    return default;
                }
                if (AdaptiveHierarchy)
                {
                    adaptiveMode = LastHierarchyDecision.VisibilityMode;
                }
            }
            var result = (BatchCullingOutputDrawCommands*)output.drawCommands.GetUnsafePtr();
            *result = default;
            result->indirectDrawCommands = Allocate<BatchDrawCommandIndirect>(commandCount);
            result->drawRanges = Allocate<BatchDrawRange>(rangeCount);
            float scale = QualitySettings.lodBias / (2 * (lod.isOrthographic ? Mathf.Max(lod.orthoSize, 0.001f) :
                Mathf.Tan(lod.fieldOfView * Mathf.Deg2Rad * 0.5f)));
            // The direction of the camera that renders the views, for the transition histories.
            Vector3 viewForward = _cameraViews.Count > 0 && _cameraViews.Peek() ? _cameraViews.Peek().transform.forward :
                Vector3.forward;
            var cmd = CommandBufferPool.Get("Looga Instances.Cull");
            RecordCullSequence();
            bool queued = false;
            UnityEngine.Profiling.CustomSampler gpuSample = shadow ? CullLightGpuSample : CullCameraGpuSample;
            try
            {
                cmd.BeginSample(gpuSample);
                var work = new InstanceCullStats { Views = 1 };
                cmd.SetComputeIntParam(_shader, CullIds.PlaneCount, planeCount);
                cmd.SetComputeIntParam(_shader, CullIds.SplitCount, splitCount);
                cmd.SetComputeVectorArrayParam(_shader, CullIds.Planes, _planes);
                cmd.SetComputeVectorArrayParam(_shader, CullIds.Splits, _splits);
                cmd.SetComputeVectorParam(_shader, CullIds.Camera, lod.cameraPosition);
                string selectSample = shadow ? "Looga.Select Light" : "Looga.Select Camera";
                string lodSample = shadow ? "Looga.LOD Light" : "Looga.LOD Camera";
                string appendSample = shadow ? "Looga.Append Light" : "Looga.Append Camera";
                int boxes = !shadow && !lod.isOrthographic ? BakedInstanceOcclusion.CopyActiveBoxes(_bakedOccluders, context.cullingLayerMask) : 0;
                cmd.SetComputeIntParam(_shader, CullIds.BakedOccluderCount, boxes);
                if (boxes > 0)
                {
                    cmd.SetComputeMatrixArrayParam(_shader, CullIds.BakedOccluders, _bakedOccluders);
                }
                var splitClassification = new SplitClassification
                {
                    ViewCull = viewCull,
                    TexelRules = texelRules,
                    DynamicOnly = dynamicOnlySplits,
                    Persistent = persistentSplits,
                    WindCached = windCachedSplits,
                    CameraFree = cameraFreeSplits,
                    InViewCull = viewCullSplits,
                    WindSafeDistances = windSafeDistances
                };
                // The renderer-wide passes need the list layout of all populations before the first draw command.
                CullBatchPlanMarker.Begin();
                BatchView batch = UseBatchedCulling ? BeginBatch(cmd, context, shadow, splitOutput, planeCount,
                    splitCount, splitClassification, measure, ref work) : null;
                CullBatchPlanMarker.End();
                _lastCullBatched = batch != null;
                _lastCullClusterLists = false;
                cmd.SetComputeIntParam(_shader, CullIds.ArgumentBase, 0);
                // A view cull records which of its views dropped list entries, so the shadow renderer can redraw them.
                GraphicsBuffer splitOverflow = viewCull?.DroppedViews != null ? viewCull.DroppedViews : _noSplitOverflow;
                cmd.SetComputeIntParam(_shader, CullIds.SplitOverflowEnabled, splitOverflow != _noSplitOverflow ? 1 : 0);
                // The merged page write lists of a view cull.
                bool cullMergesPages = viewCull != null && viewCull.MergesLists;
                cmd.SetComputeIntParam(_shader, CullIds.MergedLists, cullMergesPages ? 1 : 0);
                cmd.SetComputeIntParam(_shader, CullIds.MergePages, 0);
                cmd.SetComputeIntParam(_shader, CullIds.PartPages, 0);
                if (cullMergesPages)
                {
                    cmd.SetComputeVectorArrayParam(_shader, CullIds.SplitPages, viewCull.PageLists);
                }
                // A view cull of a shadow renderer with shadow pages marks the pages that its casters can touch.
                _pageMarks = viewCull?.PageMarks ?? _noPageMarks;
                _pageMarkViews = viewCull?.PageMarks != null ? viewCull.PageMarkViews : _noPageMarkViews;
                // Any buffer of words when the cull marks nothing.
                _residentPages = viewCull?.PageMarks != null ? viewCull.ResidentPages : _noSplitOverflow;
                bool fillRects = viewCull?.PageMarks != null && viewCull.FillPageRects != null;
                _fillPageRects = fillRects ? viewCull.FillPageRects : _noSplitOverflow;
                cmd.SetComputeIntParam(_shader, CullIds.PageMarksEnabled, viewCull?.PageMarks != null ? 1 : 0);
                cmd.SetComputeIntParam(_shader, CullIds.FillPageRectsEnabled, fillRects ? 1 : 0);
                if (_clampVisible >= 0)
                {
                    cmd.SetComputeBufferParam(_shader, _clampVisible, CullIds.SplitOverflow, splitOverflow);
                }
                if (_batchClamp >= 0)
                {
                    cmd.SetComputeBufferParam(_shader, _batchClamp, CullIds.SplitOverflow, splitOverflow);
                }
                bool measuredLists = _clampVisible >= 0;
                bool cachedShadows = viewCull != null || (cameraFreeSplits | dynamicOnlySplits) != 0;
                for (int populationIndex = 0; populationIndex < _populations.Count; populationIndex++)
                {
                    Population population = _populations[populationIndex];
                    // A population whose instances were all removed keeps its slots until compaction. It draws nothing,
                    // but each of its parts, buckets and splits was one empty indirect draw.
                    if (population.Buffer == null || population.HighWater == 0 || population.ResidentCount == 0)
                    {
                        continue;
                    }
                    var quality = population.Quality;
                    if (shadow && quality.ShadowMode == InstanceShadowMode.Off) continue;
                    if (FilteredOut(population, shadow)) continue;
                    if (cachedShadows) population.CachedMeshShadows = true;
                    // BeginBatch planned the same populations with the same rules.
                    if (batch != null && batch.PlannedSplits[populationIndex] == 0) continue;
                    bool groupedCull = population.ResidentCount >= 4096;
                    int cullKernel = groupedCull ? _cullGrouped : _cull;
                    int cullPartsKernel = groupedCull ? _cullPartsGrouped : _cullParts;
                    float distance = shadow ? GetShadowDistance(population) : FilteredViewDistance(population);
                    float lodBias = population.Prototype.LodBias * (quality.LodBias > 0 ? quality.LodBias : 1);
                    var lodParameters = new Vector4(scale * lodBias, lod.isOrthographic ? 1 : 0, distance,
                        Mathf.Clamp(Mathf.Max(QualitySettings.maximumLODLevel, shadow ?
                            Mathf.Max(MinimumShadowLod, quality.MinimumShadowLod) : 0), 0, 7));
                    bool limitSplits = shadow && context.projectionType == BatchCullingProjectionType.Orthographic && quality.ShadowSplits > 0;
                    int admittedSplits = limitSplits ? Mathf.Min(splitCount, quality.ShadowSplits) : splitCount;
                    int outputSplits = splitOutput ? admittedSplits : 0;
                    int listSplits = Mathf.Max(1, outputSplits);
                    // The split rules cull skipped splits to zero instances, so they get no draw commands.
                    CullRulesMarker.Begin();
                    int cachedSplits = SkippedSplits(population, splitClassification, outputSplits, splitCount,
                        out int cacheable);
                    // A population outside a split gets no draw commands for it, and one outside all splits no culling
                    // work. Each part, bucket and split was one indirect draw, also when it drew nothing.
                    int visibleSplits = batch != null ? batch.PlannedVisibleSplits[populationIndex] :
                        VisibleSplits(population, planeCount, splitCount, splitOutput);
                    CullRulesMarker.End();
                    if (visibleSplits != 0) population.MeshStorageFrame = Time.renderedFrameCount;
                    if ((visibleSplits & ~cachedSplits) == 0) continue;
                    work.Populations++;
                    work.ResidentInstances += population.ResidentCount;
                    work.Parts += population.Prototype.PartCount;
                    work.OutputSplits += listSplits;
                    work.CachedSplits += math.countbits(cachedSplits);
                    // The level has bits of its own in the visible entry, so the slots must fit below them.
                    bool mergePages = cullMergesPages && measuredLists && listSplits == viewCull.Count &&
                        population.Capacity <= InstanceShadowSplits.MaximumMergedInstances;
                    if (mergePages) population.UseMergedLists();
                    // GPU writes set the winding of GPU-resident instances, so their renderer keeps both buckets.
                    bool bothWindings = _gpuResident || population.HasMirrored;
                    if (outputSplits > 0)
                    {
                        using var rulesScope = CullRulesMarker.Auto();
                        SetSplitRules(quality, lod, lodBias, texelRules ? splitTexels : null,
                            cachedSplits, cameraFreeSplits & cacheable, outputSplits);
                    }
                    float minimumPixels = shadow ? 0 :
                        Mathf.Max(quality.MinimumPixels, _viewFilter ? _viewFilter.MinimumPixels : 0);
                    var qualityParameters = new Vector4(quality.Density, minimumPixels,
                        shadow ? quality.ShadowFadeDistance : 0, Mathf.Max(1, lod.cameraPixelHeight) / lodBias);
                    bool viewFade = !shadow && quality.ViewFadeDistance > 0 && distance < float.MaxValue;
                    bool allMaterialFade = viewFade && population.AllMaterialViewFade;
                    // Camera views only. Shadows keep the full population inside their shorter range.
                    bool falloff = !shadow && quality.DensityFalloffDistance > 0 && distance < float.MaxValue &&
                        quality.DensityFalloffDistance < distance;
                    var viewFadeParameters = new Vector4(distance,
                        viewFade && !allMaterialFade ? quality.ViewFadeDistance : 0,
                        falloff ? quality.DensityFalloffDistance : 0, quality.FarDensity);
                    InstanceVisibilityMode populationMode = AdaptiveHierarchy && _worldHierarchy != null ?
                        _worldHierarchy.ChooseVisibility(population.HighWater, adaptiveMode) : adaptiveMode;
                    bool populationOcclusion = hasOcclusion && (!AdaptiveHierarchy || _worldHierarchy == null ||
                        _worldHierarchy.ShouldUseOcclusion(population.HighWater, population.Lod0Triangles));
                    bool mixedViewFade = viewFade && population.HasMaterialViewFade && !allMaterialFade;
                    bool fusedParts = (!QualitySettings.enableLODCrossFade || !population.HasMeshLod) && !mixedViewFade;
                    // The renderer-wide passes cull the arena populations with fused parts, with Hi-Z occlusion only
                    // when BatchedOcclusion is on.
                    bool batched = batch != null && population.BatchBase >= 0 && fusedParts &&
                        (!populationOcclusion || UseBatchedOcclusion);
                    batch?.Record(populationIndex, population, camera, evaluationSequence, listSplits);
                    ViewBuffers view = null;
                    GraphicsBuffer arguments;
                    GraphicsBuffer visibleList;
                    int argumentBase = batch != null ? batch.ArgumentBase[populationIndex] : 0;
                    // True when the population kernels cull the parts over a list of visible clusters.
                    bool clusterList = false;
                    if (batched)
                    {
                        var data = new BatchPopulationData
                        {
                            Lod = lodParameters,
                            Quality = qualityParameters,
                            ViewFade = viewFadeParameters,
                            Thresholds0 = population.ThresholdVectors[0],
                            Thresholds1 = population.ThresholdVectors[1],
                            FadeWidths0 = population.FadeVectors[0],
                            FadeWidths1 = population.FadeVectors[1],
                            Flags = (population.Prototype.CrossFade ? BatchCrossFade : 0) |
                                (population.Prototype.AnimatedCrossFade ? BatchAnimatedFade : 0) |
                                (populationOcclusion ? BatchOcclusionFlags(population.Lod0Triangles) : 0),
                            LodCount = (uint)population.Prototype.Thresholds.Length,
                            PercentageLods = (uint)population.Prototype.PercentageLods,
                            BucketsPerPart = (uint)population.BucketsPerPart,
                            SplitBuckets = (uint)(population.Prototype.PartCount * population.BucketsPerPart),
                            OutputSplits = (uint)outputSplits,
                            SplitCount = (uint)admittedSplits,
                            CasterBoxes = (uint)(population.CasterBoxHeader + 1)
                        };
                        if (populationOcclusion)
                        {
                            batch.OcclusionPopulations++;
                            work.Occlusion++;
                        }
                        CullBatchAddMarker.Begin();
                        AddBatchPopulation(batch, populationIndex, population, data, outputSplits, mergePages, cmd, context,
                            lod, viewForward, ref work);
                        CullBatchAddMarker.End();
                        arguments = batch.Arguments;
                        visibleList = batch.Visible;
                    }
                    else
                    {
                        cmd.SetComputeVectorParam(_shader, CullIds.Lod, lodParameters);
                        cmd.SetComputeIntParam(_shader, CullIds.SplitCount, admittedSplits);
                        cmd.SetComputeIntParam(_shader, CullIds.OutputSplits, outputSplits);
                        cmd.SetComputeIntParam(_shader, CullIds.MergePages, mergePages ? 1 : 0);
                        cmd.SetComputeIntParam(_shader, CullIds.CasterBoxHeader, population.CasterBoxHeader);
                        cmd.SetComputeIntParam(_shader, CullIds.SplitBucketStride, population.Prototype.PartCount * population.BucketsPerPart);
                        if (outputSplits > 0)
                        {
                            cmd.SetComputeVectorArrayParam(_shader, CullIds.SplitRules, _splitRules);
                        }
                        cmd.SetComputeVectorParam(_shader, CullIds.Quality, qualityParameters);
                        cmd.SetComputeVectorParam(_shader, CullIds.ViewFade, viewFadeParameters);

                        view = population.GetView(_viewCursor);
                        // Renderer-wide passes keep the arguments and lists of all populations in the batch view.
                        if (batch == null) view.UseSplits(population, listSplits, measuredLists);
                        cmd.SetComputeIntParam(_shader, CullIds.UseBucketRegions, measuredLists ? 1 : 0);
                        cmd.SetComputeIntParam(_shader, CullIds.ArgumentBase, argumentBase);
                        GraphicsBuffer regions = batch != null ? batch.Regions :
                            measuredLists ? view.Regions : _noRegions;
                        arguments = batch != null ? batch.Arguments : view.Arguments;
                        visibleList = batch != null ? batch.Visible : view.Visible;
                        cmd.SetComputeIntParam(_shader, CullIds.Count, population.HighWater);
                        cmd.SetComputeIntParam(_shader, CullIds.Capacity, population.Capacity);
                        cmd.SetComputeIntParam(_shader, CullIds.BucketStride, population.BucketsPerPart);
                        // The population kernels derive the bounds of each slot from its transform (memory stage M4c).
                        cmd.SetComputeIntParam(_shader, CullIds.DerivedBounds, 1);
                        // Shadow page marks test caster boxes with the orientation of CPU-storage instances only, as
                        // the orientation that the CPU upload packed into stored bounds before.
                        cmd.SetComputeIntParam(_shader, CullIds.DerivedOrientation, _gpuResident ? 0 : 1);
                        population.SetDerivedBounds(cmd, _shader);
                        int selectionMode = Mathf.Clamp((int)populationMode, 0, 3);
                        if (population.Prototype.PartCount > 1)
                        {
                            selectionMode = Mathf.Max(1, selectionMode);
                        }
                        if (populationOcclusion)
                        {
                            selectionMode = Mathf.Max(1, selectionMode);
                        }
                        view.Camera = camera;
                        view.Frame = Time.frameCount;
                        view.CullSequence = _cullSequence;
                        view.EvaluationSequence = evaluationSequence;
                        view.SourceRevision = population.SourceRevision;
                        view.Parameters = lod;
                        view.LodScale = scale;
                        population.EnsureClusters(selectionMode >= 2 ? (population.Capacity + 63) / 64 : 1);
                        if (selectionMode == 3 && population.ClusterDirty) selectionMode = 2;
                        view.SelectionMode = selectionMode;
                        // The renderer-wide path culls the parts of a cluster population only in the clusters that
                        // the select lists.
                        // The indirect list cull has one group for each listed cluster in x only. A larger population
                        // culls all of its slots.
                        clusterList = batch != null && batch.HasClusterLists && selectionMode >= 2 &&
                            !fusedParts && batch.ClusterBase[populationIndex] >= 0 &&
                            population.HighWater <= MaximumDispatchGroups * 64;
                        if (clusterList)
                        {
                            cullKernel = groupedCull ? _cullGroupedList : _cullList;
                            cmd.SetComputeIntParam(_shader, CullIds.ClusterListBase,
                                batch.ClusterBase[populationIndex]);
                            cmd.SetComputeIntParam(_shader, CullIds.ClusterArgumentOffset, populationIndex * 3);
                            cmd.SetComputeBufferParam(_shader, cullKernel, CullIds.ClusterList, batch.ClusterList);
                            cmd.SetComputeBufferParam(_shader, cullKernel, CullIds.SpatialOrder,
                                population.SpatialOrder);
                            work.ClusterLists++;
                            _lastCullClusterLists = true;
                        }
                        switch (selectionMode)
                        {
                            case 0: work.Direct++; break;
                            case 1: work.Shared++; break;
                            case 2: work.Clusters++; break;
                            default: work.CachedClusters++; break;
                        }
                        if (populationOcclusion) work.Occlusion++;
                        cmd.SetComputeIntParam(_shader, CullIds.SelectionMode, selectionMode);
                        cmd.SetComputeIntParam(_shader, CullIds.UseSpatialOrder, selectionMode >= 2 ? 1 : 0);
                        GraphicsBuffer selection = EnsureSelection(ref population.Selection,
                            selectionMode > 0 ? population.Capacity : 1);
                        cmd.SetComputeBufferParam(_shader, cullKernel, CullIds.Selection, selection);
                        if (selectionMode > 0)
                        {
                            cmd.BeginSample(selectSample);
                            if (measure) cmd.BeginSample(SectionSample(CullSection.Select, shadow));
                            int selectKernel = clusterList ?
                                populationOcclusion ? _selectVisibilityOcclusionList : _selectVisibilityList :
                                populationOcclusion ? _selectVisibilityOcclusion : _selectVisibility;
                            if (clusterList)
                            {
                                cmd.SetComputeBufferParam(_shader, selectKernel, CullIds.ClusterList,
                                    batch.ClusterList);
                                cmd.SetComputeBufferParam(_shader, selectKernel, CullIds.ClusterArguments,
                                    batch.ClusterArguments);
                            }
                            cmd.SetComputeBufferParam(_shader, selectKernel, CullIds.Selection, selection);
                            cmd.SetComputeBufferParam(_shader, selectKernel, CullIds.Clusters, population.Clusters);
                            cmd.SetComputeBufferParam(_shader, selectKernel, CullIds.Bounds, _noBounds);
                            cmd.SetComputeBufferParam(_shader, selectKernel, CullIds.SlotState, population.SlotState);
                            cmd.SetComputeBufferParam(_shader, selectKernel, CullIds.InstanceData, population.Buffer);
                            cmd.SetComputeBufferParam(_shader, selectKernel, CullIds.SpatialOrder, population.SpatialOrder);
                            cmd.SetComputeBufferParam(_shader, selectKernel, CullIds.OcclusionStatistics, view.OcclusionStatistics);
                            cmd.SetComputeIntParam(_shader, CullIds.MeasureOcclusion,
                                populationOcclusion && visibility.Measure ? 1 : 0);
                            if (populationOcclusion)
                            {
                                if (visibility.Measure)
                                {
                                    cmd.SetComputeBufferParam(_shader, _resetOcclusionStats,
                                        CullIds.OcclusionStatistics, view.OcclusionStatistics);
                                    cmd.DispatchCompute(_shader, _resetOcclusionStats, 1, 1, 1);
                                }
                                SetOcclusionInputs(cmd, selectKernel, visibility);
                            }
                            DispatchSlots(cmd, _shader, selectKernel, population.HighWater);
                            work.Dispatches += populationOcclusion && visibility.Measure ? 2 : 1;
                            work.SlotsWalked += population.HighWater;
                            if (measure) cmd.EndSample(SectionSample(CullSection.Select, shadow));
                            cmd.EndSample(selectSample);
                            if (populationOcclusion && visibility.Measure)
                            {
                                RequestOcclusionReport(cmd, view.OcclusionStatistics, camera, visibility.SampleId,
                                    OcclusionWeight(population.Lod0Triangles));
                            }
                            if (selectionMode == 2) population.ClusterDirty = false;
                        }
                        cmd.SetComputeIntParam(_shader, CullIds.LodCount, population.Prototype.Thresholds.Length);
                        cmd.SetComputeVectorArrayParam(_shader, CullIds.Thresholds, population.ThresholdVectors);
                        cmd.SetComputeVectorArrayParam(_shader, CullIds.FadeWidths, population.FadeVectors);
                        cmd.SetComputeIntParam(_shader, CullIds.CrossFade, population.Prototype.CrossFade ? 1 : 0);
                        cmd.SetComputeIntParam(_shader, CullIds.PercentageLods, population.Prototype.PercentageLods);
                        bool animated = population.Prototype.AnimatedCrossFade;
                        cmd.SetComputeIntParam(_shader, CullIds.AnimatedFade, animated ? 1 : 0);
                        cmd.SetComputeVectorParam(_shader, CullIds.TransitionTime, TransitionTime());
                        var history = animated ? population.GetHistory(context.viewID, lod, viewForward, cmd, _shader, _clearHistory) : _disabledHistory;
                        view.LodHistory = history;
                        cmd.SetComputeBufferParam(_shader, cullKernel, CullIds.LodHistory, history);
                        if (animated)
                        {
                            cmd.SetComputeBufferParam(_shader, _updateLod, CullIds.LodHistory, history);
                            cmd.SetComputeBufferParam(_shader, _updateLod, CullIds.Bounds, _noBounds);
                            cmd.SetComputeBufferParam(_shader, _updateLod, CullIds.SlotState, population.SlotState);
                            cmd.SetComputeBufferParam(_shader, _updateLod, CullIds.InstanceData, population.Buffer);
                            cmd.BeginSample(lodSample);
                            if (measure) cmd.BeginSample(SectionSample(CullSection.Lod, shadow));
                            DispatchSlots(cmd, _shader, _updateLod, population.HighWater);
                            if (measure) cmd.EndSample(SectionSample(CullSection.Lod, shadow));
                            cmd.EndSample(lodSample);
                            work.Dispatches++;
                            work.SlotsWalked += population.HighWater;
                        }
                        cmd.SetComputeBufferParam(_shader, _reset, CullIds.Arguments, arguments);
                        cmd.SetComputeBufferParam(_shader, cullKernel, CullIds.Arguments, arguments);
                        cmd.SetComputeBufferParam(_shader, cullKernel, CullIds.Visible, visibleList);
                        cmd.SetComputeBufferParam(_shader, cullKernel, CullIds.BucketRegions, regions);
                        SetPageMarks(cmd, cullKernel);
                        cmd.SetComputeBufferParam(_shader, cullKernel, CullIds.Bounds, _noBounds);
                        cmd.SetComputeBufferParam(_shader, cullKernel, CullIds.SlotState, population.SlotState);
                        cmd.SetComputeBufferParam(_shader, cullKernel, CullIds.InstanceData, population.Buffer);
                        float meshMetric = 2 * (lod.isOrthographic ? lod.orthoSize : Mathf.Tan(lod.fieldOfView * Mathf.Deg2Rad * 0.5f));
                        cmd.SetComputeFloatParam(_shader, CullIds.MeshMetric, QualitySettings.meshLodThreshold * meshMetric /
                            (Mathf.Max(1, lod.cameraPixelHeight) * lodBias));
                        if (fusedParts)
                        {
                            cmd.SetComputeIntParam(_shader, CullIds.PartCount, population.Prototype.PartCount);
                            cmd.SetComputeBufferParam(_shader, _resetAll, CullIds.Arguments, arguments);
                            cmd.SetComputeBufferParam(_shader, cullPartsKernel, CullIds.Arguments, arguments);
                            cmd.SetComputeBufferParam(_shader, cullPartsKernel, CullIds.Visible, visibleList);
                            cmd.SetComputeBufferParam(_shader, cullPartsKernel, CullIds.BucketRegions, regions);
                            SetPageMarks(cmd, cullPartsKernel);
                            cmd.SetComputeBufferParam(_shader, cullPartsKernel, CullIds.Bounds, _noBounds);
                            cmd.SetComputeBufferParam(_shader, cullPartsKernel, CullIds.SlotState, population.SlotState);
                            cmd.SetComputeBufferParam(_shader, cullPartsKernel, CullIds.InstanceData, population.Buffer);
                            cmd.SetComputeBufferParam(_shader, cullPartsKernel, CullIds.Selection, selection);
                            cmd.SetComputeBufferParam(_shader, cullPartsKernel, CullIds.LodHistory, history);
                            cmd.SetComputeBufferParam(_shader, cullPartsKernel, CullIds.MeshHistory, _disabledHistory);
                            cmd.SetComputeBufferParam(_shader, cullPartsKernel, CullIds.PartParameters, population.PartParameters);
                            cmd.BeginSample(appendSample);
                            if (measure) cmd.BeginSample(SectionSample(CullSection.Append, shadow));
                            // BeginBatch cleared the draw counts of the batch view.
                            if (batch == null)
                            {
                                int resetEntries = population.Prototype.PartCount * population.BucketsPerPart * listSplits;
                                cmd.DispatchCompute(_shader, _resetAll, (resetEntries + 63) / 64, 1, 1);
                                work.Dispatches++;
                            }
                            DispatchSlots(cmd, _shader, cullPartsKernel, population.HighWater,
                                population.Prototype.PartCount);
                            if (measure) cmd.EndSample(SectionSample(CullSection.Append, shadow));
                            cmd.EndSample(appendSample);
                            work.Dispatches++;
                            work.SlotsWalked += (long)population.HighWater * population.Prototype.PartCount;
                        }
                    }
                    using (CullPartsMarker.Auto())
                    for (int partIndex = 0; partIndex < population.Prototype.PartCount; partIndex++)
                    {
                        InstancePrototype.Part part = population.Prototype.Parts[partIndex];
                        bool partPages = mergePages && part.HasShadowPages;
                        if (!batched)
                        {
                            cmd.SetComputeIntParam(_shader, CullIds.PartPages, partPages ? 1 : 0);
                            cmd.SetComputeIntParam(_shader, CullIds.Part, partIndex);
                            cmd.SetComputeIntParam(_shader, CullIds.PartData, population.DataPartOf(partIndex));
                            cmd.SetComputeIntParam(_shader, CullIds.PartLod, part.Lod);
                            cmd.SetComputeIntParam(_shader, CullIds.PartFlip, part.Local.determinant < 0 ? 1 : 0);
                            cmd.SetComputeIntParam(_shader, CullIds.MeshLevel, part.MeshLevel);
                            cmd.SetComputeIntParam(_shader, CullIds.MeshLevels, part.MeshLevels);
                            cmd.SetComputeVectorParam(_shader, CullIds.MeshSelection, part.MeshSelection);
                            cmd.SetComputeVectorParam(_shader, CullIds.MeshCenter, part.Mesh.bounds.center);
                            cmd.SetComputeVectorParam(_shader, CullIds.MeshExtents, part.Mesh.bounds.extents);
                            bool meshFade = !fusedParts && part.MeshLevels > 1 && QualitySettings.enableLODCrossFade;
                            cmd.SetComputeIntParam(_shader, CullIds.MeshFade, meshFade ? 1 : 0);
                            cmd.SetComputeIntParam(_shader, CullIds.PartMaterialFade, viewFade && population.PartHasMaterialViewFade(partIndex) ? 1 : 0);
                            // The renderer-wide path shares one history between parts with equal mesh LOD selection
                            // and updates it in the cull of its first part.
                            int historyPart = batch != null && meshFade ?
                                population.MeshHistoryPart(partIndex) : partIndex;
                            var meshHistory = !meshFade ? _disabledHistory : historyPart != partIndex ?
                                view.MeshHistories[historyPart] : population.GetHistory(context.viewID, lod,
                                    viewForward, cmd, _shader, _clearHistory, partIndex);
                            view.MeshHistories[partIndex] = meshHistory;
                            cmd.SetComputeBufferParam(_shader, cullKernel, CullIds.MeshHistory, meshHistory);
                            bool fusedMeshHistory = meshFade && batch != null && historyPart == partIndex;
                            cmd.SetComputeIntParam(_shader, CullIds.UpdateMeshHistory,
                                !fusedMeshHistory ? 0 : clusterList ? 2 : 1);
                            if (meshFade && batch == null)
                            {
                                cmd.SetComputeBufferParam(_shader, _updateMeshLod, CullIds.LodHistory, meshHistory);
                                cmd.SetComputeBufferParam(_shader, _updateMeshLod, CullIds.Bounds, _noBounds);
                                cmd.SetComputeBufferParam(_shader, _updateMeshLod, CullIds.SlotState,
                                    population.SlotState);
                                cmd.SetComputeBufferParam(_shader, _updateMeshLod, CullIds.InstanceData, population.Buffer);
                                cmd.BeginSample(lodSample);
                                if (measure) cmd.BeginSample(SectionSample(CullSection.Lod, shadow));
                                DispatchSlots(cmd, _shader, _updateMeshLod, population.HighWater);
                                if (measure) cmd.EndSample(SectionSample(CullSection.Lod, shadow));
                                cmd.EndSample(lodSample);
                                work.Dispatches++;
                                work.SlotsWalked += population.HighWater;
                            }
                            if (!fusedParts)
                            {
                                cmd.BeginSample(appendSample);
                                if (measure) cmd.BeginSample(SectionSample(CullSection.Append, shadow));
                                // BeginBatch cleared the draw counts of the batch view.
                                if (batch == null)
                                {
                                    cmd.DispatchCompute(_shader, _reset, 1, 1, 1);
                                    work.Dispatches++;
                                }
                                if (clusterList)
                                {
                                    // One group for each listed cluster. The slot count is known only on the GPU.
                                    cmd.DispatchCompute(_shader, cullKernel, batch.ClusterArguments,
                                        (uint)(populationIndex * 12));
                                }
                                else
                                {
                                    DispatchSlots(cmd, _shader, cullKernel, population.HighWater);
                                    work.SlotsWalked += population.HighWater;
                                }
                                if (measure) cmd.EndSample(SectionSample(CullSection.Append, shadow));
                                cmd.EndSample(appendSample);
                                work.Dispatches++;
                            }
                        }
                        int splitBuckets = population.Prototype.PartCount * population.BucketsPerPart;
                        // The bucket parity is the instance winding flip XOR the part flip. See CullPart.
                        int usedParity = bothWindings ? -1 : part.Local.determinant < 0 ? 1 : 0;
                        ushort viewSplitMask = limitSplits ? (ushort)((1u << quality.ShadowSplits) - 1) : ushort.MaxValue;
                        ShadowCastingMode shadowMode = quality.ShadowMode switch
                        {
                            InstanceShadowMode.On => ShadowCastingMode.On,
                            InstanceShadowMode.Off => ShadowCastingMode.Off,
                            InstanceShadowMode.TwoSided => ShadowCastingMode.TwoSided,
                            _ => part.Shadows
                        };
                        // A view cull has no engine shadow filters: it applies the shadow pass's tests itself.
                        if (viewCull != null && (shadowMode == ShadowCastingMode.Off ||
                            (part.RenderingLayers & viewCull.ShadowRenderingLayers) == 0)) continue;
                        // For a shadow renderer that publishes its splits, only the strip commands are static casters:
                        // its strips draw static casters only, its cached levels dynamic casters only, also in frames
                        // without strips. Pass 0: the other splits; pass 1: the strips. Other views keep one pass
                        // with the population's class. A view cull has one pass for each view (its batch layer).
                        bool splitClasses = outputSplits > 0 && texelRules;
                        int passes = viewCull != null ? listSplits : splitClasses ? 2 : 1;
                        // The merged page writes: two more passes (the fill views, the other views) before the passes of
                        // the single views.
                        uint mergedViews = partPages
                            ? (uint)visibleSplits & ~(uint)cachedSplits & viewCull.PageWriteViews
                            : 0;
                        int mergedPasses = mergedViews != 0 ? 2 : 0;
                        using var commandsScope = CullCommandsMarker.Auto();
                        for (int pass = -mergedPasses; pass < passes; pass++)
                        {
                            int begin = result->indirectDrawCommandCount;
                            bool merged = pass < 0;
                            bool mergedFill = pass == -1;
                            uint passViews = !merged ? 0 : mergedViews & (mergedFill ? viewCull.FillViews : ~viewCull.FillViews);
                            if (merged && passViews == 0 || !merged && (mergedViews >> pass & 1) != 0) continue;
                            // A view cull pass writes only its own view: one split per pass, not all splits.
                            int firstSplit = merged ? InstanceShadowSplits.ViewCull.GetMergedList(mergedFill) : viewCull != null ? pass : 0;
                            int endSplit = viewCull != null ? firstSplit + 1 : listSplits;
                            // The list of the pass: a part with merged page writes has its own list layout.
                            int passList = partPages && !merged ? (int)viewCull.PageLists[pass].x : -1;
                            for (int split = firstSplit; split < endSplit; split++)
                            for (int entry = 0; entry < population.BucketsPerPart; entry++)
                            {
                                if (!merged &&
                                    ((cachedSplits >> split & 1) != 0 || (visibleSplits >> split & 1) == 0)) continue;
                                if (viewCull == null && splitClasses &&
                                    ((persistentSplits >> split & 1) != 0) != (pass == 1)) continue;
                                if (usedParity >= 0 && (entry & 1) != usedParity) continue;
                                int bucket = (passList >= 0 ? passList : split) * splitBuckets +
                                    partIndex * population.BucketsPerPart + entry;
                                bool packedFade = entry >= 2;
                                result->indirectDrawCommands[result->indirectDrawCommandCount++] = new BatchDrawCommandIndirect
                                {
                                    batchID = population.Batches[partIndex],
                                    meshID = population.Meshes[partIndex],
                                    materialID = population.Materials[partIndex],
                                    flags = (HasMotionVectors(part) ? BatchDrawCommandFlags.HasMotion : BatchDrawCommandFlags.None) |
                                        (part.LightmapIndex != ushort.MaxValue ? BatchDrawCommandFlags.IsLightMapped : BatchDrawCommandFlags.None) |
                                        BatchDrawCommandFlags.UseLegacyLightmapsKeyword |
                                        ((entry & 1) == 0 ? BatchDrawCommandFlags.None : BatchDrawCommandFlags.FlipWinding) |
                                        (packedFade ? (part.Lod < population.Prototype.PercentageLods ?
                                            BatchDrawCommandFlags.LODCrossFadeValuePacked : BatchDrawCommandFlags.LODCrossFade) :
                                            BatchDrawCommandFlags.None),
                                    // A camera cull (view cull) has one split: its batch layer selects the view.
                                    splitVisibilityMask = viewCull != null ? (ushort)0xff :
                                        outputSplits > 0 ? (ushort)(1u << split) : viewSplitMask,
                                    lightmapIndex = part.LightmapIndex,
                                    topology = MeshTopology.Triangles,
                                    visibleOffset = (uint)(batch != null ? batch.ListStart(argumentBase + bucket) :
                                        view.ListStart(population, bucket)),
                                    visibleInstancesBufferHandle = visibleList.bufferHandle,
                                    visibleInstancesBufferWindowSizeBytes = 0,
                                    indirectArgsBufferHandle = arguments.bufferHandle,
                                    indirectArgsBufferOffset =
                                        (uint)((argumentBase + bucket) * GraphicsBuffer.IndirectDrawIndexedArgs.size)
                                };
                            }
                            int emitted = result->indirectDrawCommandCount - begin;
                            if (emitted == 0) continue;
                            int batchLayer = 0;
                            uint renderingLayers = part.RenderingLayers;
                            if (merged)
                            {
                                bool twoSided = shadowMode == ShadowCastingMode.TwoSided;
                                batchLayer = InstanceShadowSplits.GetMergedPageBatchLayer(mergedFill, twoSided);
                                renderingLayers = InstanceShadowSplits.MergedPageRenderingLayer;
                                viewCull.AddMergedPageDraw(passViews, twoSided);
                            }
                            else if (viewCull != null)
                            {
                                InstanceShadowView shadowView = viewCull.Views[pass];
                                batchLayer = shadowMode == ShadowCastingMode.TwoSided ? shadowView.TwoSidedBatchLayer :
                                    shadowView.BatchLayer;
                                // The cull tested the part's rendering layers, so the mask only tells page writes from
                                // shadow casters.
                                bool pages = part.HasShadowPages &&
                                    (shadowView.Flags & InstanceShadowViewFlags.PageWrites) != 0;
                                renderingLayers = pages ? InstanceShadowSplits.PageWriteRenderingLayer :
                                    ~(InstanceShadowSplits.PageWriteRenderingLayer |
                                        InstanceShadowSplits.MergedPageRenderingLayer);
                                if (pages) viewCull.AddDrawnPageBatchLayer(batchLayer);
                                else viewCull.AddDrawnBatchLayer(batchLayer);
                            }
                            result->drawRanges[result->drawRangeCount++] = new BatchDrawRange
                            {
                                drawCommandsType = BatchDrawCommandType.Indirect,
                                drawCommandsBegin = (uint)begin,
                                drawCommandsCount = (uint)emitted,
                                filterSettings = new BatchFilterSettings
                                {
                                    layer = (byte)(viewCull != null ? viewCull.Layer : _layer),
                                    batchLayer = (byte)batchLayer,
                                    renderingLayerMask = renderingLayers,
                                    sceneCullingMask = ulong.MaxValue,
                                    shadowCastingMode = shadowMode,
                                    receiveShadows = part.ReceiveShadows,
                                    staticShadowCaster = viewCull == null && (splitClasses ? pass == 1 : population.StaticCaster),
                                    motionMode = DrawsObjectMotion(part) ? MotionVectorGenerationMode.Object :
                                        MotionVectorGenerationMode.Camera
                                }
                            };
                        }
                    }
                    if (measuredLists)
                    {
                        EnsureDemandBuffer();
                        // EndBatch clamps all populations of the batch view.
                        if (batch == null)
                        {
                            int buckets = population.Prototype.PartCount * population.BucketsPerPart * view.OutputSplits;
                            cmd.SetComputeIntParam(_shader, CullIds.BucketCount, buckets);
                            cmd.SetComputeIntParam(_shader, CullIds.BucketDemandBase, population.DemandBase);
                            cmd.SetComputeBufferParam(_shader, _clampVisible, CullIds.Arguments, view.Arguments);
                            cmd.SetComputeBufferParam(_shader, _clampVisible, CullIds.BucketRegions, view.Regions);
                            cmd.SetComputeBufferParam(_shader, _clampVisible, CullIds.BucketDemand, _bucketDemand);
                            if (measure) cmd.BeginSample(SectionSample(CullSection.Clamp, shadow));
                            cmd.DispatchCompute(_shader, _clampVisible, (buckets + 63) / 64, 1, 1);
                            if (measure) cmd.EndSample(SectionSample(CullSection.Clamp, shadow));
                            work.Dispatches++;
                        }
                        if (!population.DemandUsed)
                        {
                            population.DemandUsed = true;
                            _demandUsers.Add(population);
                        }
                    }
                }
                using var endScope = CullEndMarker.Auto();
                if (batch != null) EndBatch(batch, cmd, shadow, measure, visibility, camera, ref work);
                if (_demandUsers.Count > 0) RequestDemandReadback(cmd);
                cmd.EndSample(gpuSample);
                work.DrawCommands = result->indirectDrawCommandCount;
                work.DrawRanges = result->drawRangeCount;
                if (measure)
                {
                    if (shadow) _lightCullStats.Add(work);
                    else _cameraCullStats.Add(work);
                }
                // URP submits the culling work after all view requests are known.
                Camera renderCamera = _cameraViews.Count > 0 ? _cameraViews.Peek() : null;
                queued = viewCull != null && viewCull.TryDefer(cmd) ||
                    _hasRenderContext && InstanceCullScheduler.TryQueue(this, renderCamera, _renderContext, cmd);
                if (!queued)
                {
                    if (_hasRenderContext) _renderContext.ExecuteCommandBuffer(cmd);
                    else Graphics.ExecuteCommandBuffer(cmd);
                }
                _viewCursor++;
            }
            finally
            {
                if (!queued) CommandBufferPool.Release(cmd);
            }
            return default;
        }

        // GPU-written instances have no packed orientation, so their page marks use the spheres.
        private void AddCasterBoxes(Population population)
        {
            population.CasterBoxHeader = -1;
            if (_gpuResident) return;

            InstancePrototype prototype = population.Prototype;
            population.CasterBoxHeader = _casterBoxData.Count;
            for (int part = 0; part < prototype.PartCount; part++)
            {
                _casterBoxData.Add(Vector4.zero);
            }

            var boxes = new List<Bounds>();
            for (int index = 0; index < prototype.PartCount; index++)
            {
                InstancePrototype.Part part = prototype.Parts[index];
                if (part.Shadows == ShadowCastingMode.Off || !part.HasShadowPages) continue;

                boxes.Clear();
                InstanceCasterBoxes.Add(prototype, part, boxes);
                _casterBoxData[population.CasterBoxHeader + index] = new Vector4(_casterBoxData.Count, boxes.Count);
                foreach (Bounds box in boxes)
                {
                    _casterBoxData.Add(box.center - prototype.Bounds.center);
                    _casterBoxData.Add(box.extents);
                }
            }

            _casterBoxesDirty = true;
        }

        private GraphicsBuffer GetCasterBoxes()
        {
            if (!_casterBoxesDirty) return _casterBoxes;

            _casterBoxesDirty = false;
            if (_casterBoxes == null || _casterBoxes.count < _casterBoxData.Count)
            {
                _casterBoxes?.Dispose();
                _casterBoxes = new GraphicsBuffer(GraphicsBuffer.Target.Structured, Mathf.Max(1, _casterBoxData.Count), 16)
                {
                    name = "Looga Instances Caster Boxes"
                };
            }

            if (_casterBoxData.Count > 0) _casterBoxes.SetData(_casterBoxData);
            return _casterBoxes;
        }

        // Binds the page marks of the recorded cull. The cull kernels use them with _PageMarksEnabled.
        private void SetPageMarks(CommandBuffer cmd, int kernel)
        {
            cmd.SetComputeBufferParam(_shader, kernel, CullIds.CasterBoxes, GetCasterBoxes());
            cmd.SetComputeBufferParam(_shader, kernel, CullIds.PageMarks, _pageMarks);
            cmd.SetComputeBufferParam(_shader, kernel, CullIds.PageMarkViews, _pageMarkViews);
            cmd.SetComputeBufferParam(_shader, kernel, CullIds.ResidentPages, _residentPages);
            cmd.SetComputeBufferParam(_shader, kernel, CullIds.FillPageRects, _fillPageRects ?? _noSplitOverflow);
        }

        // True when the shadow renderer draws every split of this light cull through a view cull.
        private static bool DrawsAllSplitsInViewCull(BatchCullingContext context)
        {
            int splitCount = context.cullingSplits.Length;
            if (splitCount == 0 || splitCount > InstanceShadowSplits.MaximumSplits) return false;
            EntityId lightId = InstanceShadowSplits.ViewEntityId(context.viewID);
            int all = (1 << splitCount) - 1;
            return (InstanceShadowSplits.GetViewCullSplits(lightId) & all) == all &&
                InstanceShadowSplits.TryGetTexelSizes(lightId, splitCount, out _, out _, out _, out _, out _);
        }

        // The views of a view cull whose level is not below the admitted level count.
        private static int ViewsBeyondLevel(InstanceShadowSplits.ViewCull viewCull, int levels)
        {
            int views = 0;
            for (int view = 0; view < viewCull.Count; view++)
            {
                if (viewCull.Views[view].Level >= levels) views |= 1 << view;
            }
            return views;
        }

        // A view with several splits covers the union of its splits, so a region visible in any split is visible.
        // All planes together would bound only the splits' intersection, which is empty for disjoint splits.
        // The decision of the split with the most candidates chooses the visibility work.
        private InstanceHierarchyDecision EvaluateHierarchy(int planeCount, int splitCount, Vector3 camera,
            float distance, bool occlusion, float reach)
        {
            if (splitCount <= 1)
            {
                return _worldHierarchy.Evaluate(_planes, planeCount, camera, distance, occlusion, VisibilityMode, reach);
            }
            return _worldHierarchy.EvaluateViews(_planes, _splits, splitCount, camera, distance, occlusion,
                VisibilityMode, reach);
        }

        // Every view sees the content its culls draw, so any change since the last view, including uploads that
        // finish over several frames, reaches cached shadows within a frame. Instance changes publish their bounds
        // until their uploads are complete.
        internal void TrackStaticCasterChanges()
        {
            ClassifyStaticCasters();
            if (!_staticShadowCaster && !_automaticStaticShadowCasters) return;
            long signature = RenderingEnabled ? 1 : 2;
            bool anyPending = false;
            foreach (Population population in _populations)
            {
                // Dynamic casters are not cached: their changes need no redraw.
                if (!population.StaticCaster) continue;
                bool pending = population.Dirty.Count > 0 || population.GpuCommitPending;
                anyPending |= pending;
                signature = unchecked(signature * 31 + population.SourceRevision * 2 + (pending ? 1 : 0));
            }
            if (signature == _staticCasterSignature) return;
            _staticCasterSignature = signature;
            long layout = _populations.Count * 2L + (RenderingEnabled ? 1 : 0);
            if ((_hasStaticCasterChanges || _virtualGeometryCasterChanges) && !_unboundedStaticCasterChanges &&
                layout == _staticCasterLayout)
            {
                for (int part = 0; part < _staticCasterChangeParts.Count; part++)
                {
                    StaticCasterLimits limits = _staticCasterChangeLimits[part];
                    InstanceShadowSplits.NotifyStaticCastersChanged(_staticCasterChangeParts[part], limits.TexelSize,
                        limits.ShadowDistance);
                }
            }
            else if (TryGetStaticCasterReach(out Bounds reach))
            {
                // Layout, quality and rendering changes stay inside the bounds of all drawn instances. A quality change
                // can change the texel rule, so every level redraws.
                InstanceShadowSplits.NotifyStaticCastersChanged(reach);
            }
            // Without bounds the renderer drew nothing, so no cached shadow changes.
            _staticCasterLayout = layout;
            if (anyPending) return;
            _hasStaticCasterChanges = false;
            _unboundedStaticCasterChanges = false;
            _virtualGeometryCasterChanges = false;
            _staticCasterChangeParts.Clear();
            _staticCasterChangeLimits.Clear();
        }

        // Each source revision that a cull sees is one change round. A population that changes or stops being a
        // static caster publishes its bounds, so the caches drop or take its casters.
        private void ClassifyStaticCasters()
        {
            double now = Time.realtimeSinceStartupAsDouble;
            foreach (Population population in _populations)
            {
                if (population.SourceRevision != population.ObservedRevision)
                {
                    population.ObservedRevision = population.SourceRevision;
                    population.ChangeRounds = now - population.LastChangeTime <= MovingWindowSeconds ?
                        population.ChangeRounds + 1 : 1;
                    population.LastChangeTime = now;
                }
                bool moving = population.ChangeRounds >= MovingChangeRounds && now - population.LastChangeTime < RestSeconds;
                // Shader motion does not block the class: the shadow renderer's wind splits decide where such
                // casters stay cached (see CullViews).
                bool isStatic = _staticShadowCaster || _automaticStaticShadowCasters && !moving;
                if (isStatic == population.StaticCaster) continue;
                population.StaticCaster = isStatic;
                if (population.HasWorldBounds)
                {
                    IncludeStaticCasterBounds(population, population.WorldBounds);
                }
            }
        }

        // The bounds of everything the renderer draws or drew since the last publication: the world bounds of the
        // populations and the pending changes (removed instances included). False when both are empty.
        private bool TryGetStaticCasterReach(out Bounds reach)
        {
            bool any = _hasStaticCasterChanges;
            reach = _staticCasterChanges;
            foreach (Population population in _populations)
            {
                if (!population.HasWorldBounds) continue;
                if (any)
                {
                    reach.Encapsulate(population.WorldBounds);
                }
                else
                {
                    reach = population.WorldBounds;
                    any = true;
                }
            }
            return any;
        }

        private bool HasStaticCasters()
        {
            foreach (Population population in _populations)
            {
                if (population.StaticCaster) return true;
            }
            return false;
        }

        private static unsafe T* Allocate<T>(int count) where T : unmanaged
        {
            return (T*)UnsafeUtility.Malloc(count * UnsafeUtility.SizeOf<T>(), UnsafeUtility.AlignOf<T>(), Allocator.TempJob);
        }

        private sealed class ViewBuffers : IDisposable
        {
            internal GraphicsBuffer Visible;
            internal GraphicsBuffer Arguments;
            // Measured lists: the first entry and the size of each bucket list (uint2), and the CPU copy of the first
            // entries for the draw commands. Null while the view keeps full-capacity lists.
            internal GraphicsBuffer Regions;
            private int[] _listStarts;
            private int[] _listSizes;
            private int _layoutVersion = -1;
            private int _layoutSplits;
            internal readonly GraphicsBuffer OcclusionStatistics;
            // Visible lists the buffers hold, one per shadow split, and the number the latest cull wrote.
            internal int AllocatedSplits;
            internal int OutputSplits = 1;
            internal Camera Camera;
            internal int Frame;
            // The renderer cull that wrote the view last. Diagnostics compare it with the cull of the view cursor.
            internal long CullSequence;
            internal long EvaluationSequence;
            internal uint SourceRevision;
            internal LODParameters Parameters;
            internal float LodScale;
            internal int SelectionMode;
            internal GraphicsBuffer LodHistory;
            internal readonly GraphicsBuffer[] MeshHistories;

            internal ViewBuffers(Population population)
            {
                MeshHistories = new GraphicsBuffer[population.Prototype.PartCount];
                OcclusionStatistics = new GraphicsBuffer(GraphicsBuffer.Target.Raw, 2, 4);
                AllocateArguments(population, 1);
                // UseSplits sizes the lists before the first cull.
                EnsureVisible(1, true);
            }

            // Pooled views serve camera and shadow views alike, so the split count only grows. Measured lists take
            // their sizes from the population demand. Full-capacity lists hold every slot in each bucket.
            internal void UseSplits(Population population, int splits, bool measured)
            {
                if (splits > AllocatedSplits)
                {
                    Arguments.Dispose();
                    AllocateArguments(population, splits);
                }
                OutputSplits = splits;
                int buckets = AllocatedSplits * population.Prototype.PartCount * population.BucketsPerPart;
                if (!measured)
                {
                    Regions?.Dispose();
                    Regions = null;
                    _listStarts = null;
                    EnsureVisible((long)buckets * population.Capacity, true);
                    return;
                }
                if (Regions != null && _layoutVersion == population.LayoutVersion && _layoutSplits == AllocatedSplits)
                {
                    return;
                }
                int splitBuckets = population.Prototype.PartCount * population.BucketsPerPart;
                _listStarts = new int[buckets];
                _listSizes = new int[buckets];
                var regions = new uint[buckets * 2];
                long total = 0;
                for (int bucket = 0; bucket < buckets; bucket++)
                {
                    int size = population.RegionSize(bucket / splitBuckets, bucket % splitBuckets);
                    _listStarts[bucket] = (int)total;
                    _listSizes[bucket] = size;
                    regions[bucket * 2] = (uint)total;
                    regions[bucket * 2 + 1] = (uint)size;
                    total += size;
                }
                EnsureVisible(total, false);
                if (Regions == null || Regions.count != buckets)
                {
                    Regions?.Dispose();
                    Regions = new GraphicsBuffer(GraphicsBuffer.Target.Structured, buckets, 8);
                }
                Regions.SetData(regions);
                _layoutVersion = population.LayoutVersion;
                _layoutSplits = AllocatedSplits;
            }

            // The first visible entry and the size of a bucket list.
            internal int ListStart(Population population, int bucket)
            {
                return _listStarts != null ? _listStarts[bucket] : bucket * population.Capacity;
            }

            internal int ListSize(Population population, int bucket)
            {
                return _listStarts != null ? _listSizes[bucket] : population.Capacity;
            }

            // Grows the visible buffer to the entry count. Measured lists also shrink it when it is twice too large.
            private void EnsureVisible(long entries, bool growOnly)
            {
                if (entries > int.MaxValue)
                {
                    throw new InvalidOperationException("The visible lists of a view exceed the buffer size limit.");
                }
                int count = (int)Math.Max(1, entries);
                if (Visible != null && Visible.count >= count && (growOnly || Visible.count <= count * 2L)) return;
                Visible?.Dispose();
                Visible = new GraphicsBuffer(GraphicsBuffer.Target.Raw, count, 4);
            }

            // Bucket counts the latest cull wrote. Larger pooled views keep stale counts after them.
            internal int UsedArgumentCount(Population population)
            {
                return OutputSplits * population.Prototype.PartCount * population.BucketsPerPart * 5;
            }

            private void AllocateArguments(Population population, int splits)
            {
                int perSplit = population.Prototype.PartCount * population.BucketsPerPart;
                int count = perSplit * splits;
                Arguments = new GraphicsBuffer(GraphicsBuffer.Target.Raw | GraphicsBuffer.Target.IndirectArguments, count * 5, 4);
                var arguments = new uint[count * 5];
                for (int i = 0; i < count; i++)
                {
                    var part = population.Prototype.Parts[i % perSplit / population.BucketsPerPart];
                    arguments[i * 5] = part.IndexCount;
                    arguments[i * 5 + 2] = part.IndexStart;
                    arguments[i * 5 + 3] = part.Mesh.GetBaseVertex(part.Submesh);
                }
                Arguments.SetData(arguments);
                AllocatedSplits = splits;
            }

            public void Dispose()
            {
                Visible?.Dispose();
                Arguments.Dispose();
                OcclusionStatistics.Dispose();
                Regions?.Dispose();
            }
        }

        private struct PartCullData
        {
            internal Vector4 Header;
            internal Vector4 Selection;
            internal Vector4 Center;
            internal Vector4 Extents;
        }

        // True when the camera filter of the current view skips the whole population.
        private bool FilteredOut(Population population, bool shadow)
        {
            return SkippedForVirtualGeometry(population) ||
                !shadow && _viewFilter && _viewFilter.SkipDecorative && population.Quality.Decorative;
        }

        // The view distance, limited by the maximum distance of the camera filter of the current view.
        private float FilteredViewDistance(Population population)
        {
            float distance = GetViewDistance(population);
            return _viewFilter && _viewFilter.MaximumDistance > 0 ? Mathf.Min(distance, _viewFilter.MaximumDistance) :
                distance;
        }

        private float GetViewDistance(Population population)
        {
            if (population.Quality.ViewDistance > 0) return population.Quality.ViewDistance;
            return population.Prototype.NativeLodDistance ? float.MaxValue : MaxDistance;
        }

        // Per-split rules from published shadow texel sizes, or none. The LOD ratio mirrors the camera ratio, which is
        // the LOD size over the view height, scaled by both LOD biases: here the view height becomes one texel per pixel.
        // The mesh metric mirrors _MeshMetric times distance, the world size of one pixel, with one texel instead.
        // Skipped splits are drawn from the shadow renderer's cache of static casters.
        // Bit i is set when the population bounds intersect culling split i. A view without split output has one
        // visible split. Without planes or bounds every split is visible.
        private int VisibleSplits(Population population, int planeCount, int splitCount, bool splitOutput)
        {
            if (planeCount == 0 || !population.HasWorldBounds) return -1;
            if (splitCount == 0) return Intersects(population.WorldBounds, 0, planeCount) ? -1 : 0;
            int mask = SplitMask(population.WorldBounds, splitCount);
            return splitOutput || mask == 0 ? mask : -1;
        }

        // The splits whose planes the bounds intersect (bit = split), as Intersects for each split.
        private unsafe int SplitMask(Bounds bounds, int splitCount)
        {
            float3 center = bounds.center;
            float3 extents = bounds.extents;
            fixed (Vector4* planes = _planes)
            fixed (Vector4* splits = _splits)
            {
                return SplitMaskKernel.Execute(&center, &extents, (float4*)planes, (float4*)splits, splitCount);
            }
        }

        [BurstCompile]
        private static class SplitMaskKernel
        {
            [BurstCompile(FloatMode = FloatMode.Strict, FloatPrecision = FloatPrecision.Standard)]
            internal static unsafe int Execute(float3* center, float3* extents, float4* planes, float4* splits,
                int splitCount)
            {
                int mask = 0;
                for (int split = 0; split < splitCount; split++)
                {
                    int first = (int)splits[split].x;
                    int end = first + (int)splits[split].y;
                    bool inside = true;
                    for (int index = first; index < end && inside; index++)
                    {
                        float4 plane = planes[index];
                        float radius = math.abs(plane.x) * extents->x + math.abs(plane.y) * extents->y +
                            math.abs(plane.z) * extents->z;
                        inside = !(plane.x * center->x + plane.y * center->y + plane.z * center->z + plane.w <
                            -radius);
                    }
                    if (inside) mask |= 1 << split;
                }
                return mask;
            }
        }

        private bool Intersects(Bounds bounds, int firstPlane, int planeCount)
        {
            Vector3 center = bounds.center;
            Vector3 extent = bounds.extents;
            for (int index = firstPlane; index < firstPlane + planeCount; index++)
            {
                Vector4 plane = _planes[index];
                float radius = Mathf.Abs(plane.x) * extent.x + Mathf.Abs(plane.y) * extent.y + Mathf.Abs(plane.z) * extent.z;
                if (plane.x * center.x + plane.y * center.y + plane.z * center.z + plane.w < -radius) return false;
            }
            return true;
        }

        // cacheSplits: the splits that draw the population's static casters without the camera (cache strips, and
        // level splits that draw what their cache owes; InCacheSplit in LoogaInstanceCulling.compute), so the cached
        // levels and the frames that draw their static casters show the same instances.
        private void SetSplitRules(InstanceQualitySettings quality, LODParameters lod, float lodBias, float[] texelSizes,
            int skippedSplits, int cacheSplits, int splits)
        {
            float minimumTexels = quality.MinimumShadowTexels > 0 ? quality.MinimumShadowTexels : MinimumShadowTexels;
            for (int split = 0; split < splits; split++)
            {
                if (texelSizes == null)
                {
                    _splitRules[split] = Vector4.zero;
                    continue;
                }
                float texel = texelSizes[split];
                _splitRules[split] = new Vector4(
                    minimumTexels * texel,
                    ShadowTexelLod ? QualitySettings.lodBias * lodBias / (texel * Mathf.Max(1, lod.cameraPixelHeight)) : 0,
                    ShadowTexelLod ? QualitySettings.meshLodThreshold * texel / lodBias : 0,
                    (skippedSplits >> split & 1) != 0 ? 1 : (cacheSplits >> split & 1) != 0 ? -1 : 0);
            }
        }

        // The camera-free splits whose receivers all lie beyond the shadow range of the population. A cached level
        // serves only the receivers beyond its wind safe distance, where the finer level ends. Such a split needs no
        // culling work for the population. The cull shader also limits each camera-free split to the shadow range per
        // instance (SelectInstance), because the safe distance is in light space: with a high camera a fine split holds
        // ground far from the camera. Unreal also drops the shadows of instances beyond their cull distance.
        private int BeyondShadowRangeSplits(Population population, int cameraFreeSplits, float[] windSafeDistances,
            int splitCount)
        {
            if (cameraFreeSplits == 0 || windSafeDistances == null) return 0;
            float range = GetShadowDistance(population);
            int splits = 0;
            int count = Mathf.Min(splitCount, windSafeDistances.Length);
            for (int split = 0; split < count; split++)
            {
                float safe = windSafeDistances[split];
                if ((cameraFreeSplits >> split & 1) != 0 && safe > 0 && safe >= range) splits |= 1 << split;
            }
            return splits;
        }

        // As for the view distance, the distance of a prototype replaces the distance of the renderer. A prototype with a view
        // limit has no shadow beyond it.
        private float GetShadowDistance(Population population)
        {
            bool native = population.Prototype.NativeLodDistance;
            if (population.Quality.ShadowDistance > 0)
            {
                return native ? population.Quality.ShadowDistance
                    : Mathf.Min(population.Quality.ShadowDistance, GetViewDistance(population));
            }
            return native ? ShadowDistance : Mathf.Min(MaxDistance, ShadowDistance);
        }

        // Ordered slot set without per-slot allocation. Ascending iteration keeps uploads in contiguous ranges.
        internal sealed class SlotSet
        {
            private ulong[] _words = Array.Empty<ulong>();
            // No word below this index holds a set bit.
            private int _lowWord;

            internal int Count { get; private set; }

            internal bool Add(int slot)
            {
                int word = slot >> 6;
                if (word >= _words.Length)
                {
                    Array.Resize(ref _words, Math.Max(word + 1, _words.Length * 2));
                }
                ulong bit = 1UL << (slot & 63);
                if ((_words[word] & bit) != 0) return false;
                _words[word] |= bit;
                _lowWord = Count == 0 ? word : Math.Min(_lowWord, word);
                Count++;
                return true;
            }

            internal bool Remove(int slot)
            {
                int word = slot >> 6;
                if (word >= _words.Length) return false;
                ulong bit = 1UL << (slot & 63);
                if ((_words[word] & bit) == 0) return false;
                _words[word] &= ~bit;
                Count--;
                return true;
            }

            internal void Clear()
            {
                Array.Clear(_words, 0, _words.Length);
                _lowWord = 0;
                Count = 0;
            }

            // The foreach pattern requires public members. The containing type stays internal.
            public Enumerator GetEnumerator() => new Enumerator(_words, Count == 0 ? _words.Length : _lowWord);

            public struct Enumerator
            {
                private readonly ulong[] _words;
                private int _word;
                private ulong _bits;

                internal Enumerator(ulong[] words, int start)
                {
                    _words = words;
                    _word = start - 1;
                    _bits = 0;
                    Current = -1;
                }

                public int Current { get; private set; }

                public bool MoveNext()
                {
                    while (_bits == 0)
                    {
                        if (++_word >= _words.Length) return false;
                        _bits = _words[_word];
                    }
                    Current = (_word << 6) + math.tzcnt(_bits);
                    _bits &= _bits - 1;
                    return true;
                }
            }
        }

        // Dispatches one thread for each slot. Groups past 65,535 use more rows in y, or in z when the kernel uses y
        // for the part (CullParts). The kernels get the slot from DispatchIndex.
        internal static void DispatchSlots(CommandBuffer cmd, ComputeShader shader, int kernel, int slots, int parts = 0)
        {
            int groups = (slots + 63) / 64;
            int x = Math.Min(groups, MaximumDispatchGroups);
            int rows = Math.Max(1, (groups + MaximumDispatchGroups - 1) / MaximumDispatchGroups);
            if (parts > 0)
            {
                cmd.DispatchCompute(shader, kernel, x, parts, rows);
                return;
            }
            cmd.DispatchCompute(shader, kernel, x, rows, 1);
        }

        private sealed partial class Population : IDisposable, IInstanceStoreOwner
        {
            internal readonly InstancePrototype Prototype;
            internal readonly int BucketsPerPart;
            internal InstanceQualitySettings Quality = InstanceQualitySettings.Default;
            internal int ResidentCount;
            internal float HierarchyReach;
            // The first header of the population in the caster boxes of the renderer, or -1 for none.
            internal int CasterBoxHeader = -1;
            // World bounds of the instances, for the culling of the whole population per view and split. They only
            // grow until the population is empty.
            internal Bounds WorldBounds;
            internal bool HasWorldBounds;
            // True after a mirrored transform was added, until the population is empty. Without one, the flipped
            // winding bucket of each part stays empty. Uploads lag the transforms, so the flag does not clear earlier.
            internal bool HasMirrored;
            internal uint SourceRevision;
            // Static shadow caster classification (see AutomaticStaticShadowCasters): the source revision of the last
            // cull, the change rounds in a row and the time of the last change.
            internal bool StaticCaster;
            internal uint ObservedRevision;
            internal int ChangeRounds;
            internal double LastChangeTime = double.NegativeInfinity;
            internal uint[] VisibilityKeys = Array.Empty<uint>();
            internal bool[] Visible = Array.Empty<bool>();
            internal readonly Stack<int> Free = new Stack<int>();
            internal readonly SlotSet Dirty = new SlotSet();
            internal readonly Vector4[] ThresholdVectors = new Vector4[2];
            internal readonly Vector4[] FadeVectors = new Vector4[2];
            internal readonly BatchMeshID[] Meshes;
            internal readonly BatchMaterialID[] Materials;
            internal readonly BatchID[] Batches;
            internal readonly LoogaArray<Matrix4x4> Transforms = new("Instance transforms");
            internal uint[] Generations = Array.Empty<uint>();
            internal bool[] Active = Array.Empty<bool>();
            internal int HighWater;
            internal int Capacity;
            internal GraphicsBuffer Buffer;
            // The slot state of derived bounds (memory stage M4c): 8 B per slot (SlotStateValue). The cull derives the
            // bounds of a slot from its transform; only the CPU keeps bounds (_bounds: spatial order and the arena).
            internal GraphicsBuffer SlotState;
            // GPU-resident storage lives in the shared InstanceStore (Unreal GPU Scene shape): the first word of this
            // population's data block and its first slot state. -1 without a block (CPU storage or no storage).
            private int _storeData = -1;
            private int _storeDataWords;
            private int _storeSlots = -1;
            private int _storeSlotCount;
            internal GraphicsBuffer Clusters;
            internal GraphicsBuffer SpatialOrder;
            // The cull selection of all views of the population (InstanceRenderer.EnsureSelection).
            internal GraphicsBuffer Selection;
            internal long MappedUploadedBytes;
            internal long FallbackUploadedBytes;
            internal long UploadRangeCount;
            internal readonly GraphicsBuffer PartParameters;
            internal readonly bool HasMeshLod;
            // The triangles of the first LOD and mesh level of one instance (the Hi-Z rules).
            internal readonly int Lod0Triangles;
            internal bool ClusterDirty = true;

            internal void IncludeWorldBounds(Bounds bounds)
            {
                if (HasWorldBounds)
                {
                    WorldBounds.Encapsulate(bounds);
                }
                else
                {
                    WorldBounds = bounds;
                    HasWorldBounds = true;
                }
            }

            internal void EnsureClusters(int count)
            {
                if (Clusters != null && Clusters.count >= count) return;
                Clusters?.Dispose();
                Clusters = new GraphicsBuffer(GraphicsBuffer.Target.Structured, count, 16);
                ClusterDirty = true;
            }

            // Measured visible lists. A view list held every slot of the population in each bucket of each split (Kubera
            // World grass: 608 MB for 170,000 visible entries). ClampVisible records the largest raw count of each
            // bucket of the first DemandSplits splits (+ 1, so 0 marks a bucket that no view used). The renderer reads it
            // every DemandReadbackSeconds, grows a list at once to 2 x the demand and shrinks it only after
            // ShrinkReadbacks readbacks (about 30 s) below half its size, to 2 x the largest demand of that time. A list
            // that overflows drops its last entries until the next readback grows it, and the dropped entries are
            // whole streamed cells, so the headroom and the slow shrink keep a camera that turns back to dense grass
            // inside its lists. The readback interval uses real time, not Time.frameCount: in edit mode the editor
            // renders views while the player loop, and with it the frame count, can stand still for seconds. An
            // unused bucket keeps its size, so a split that only some views draw does not shrink between its uses.
            // Before the first readback a list holds a quarter of the capacity, and a bucket unused at the first
            // readback starts at the granularity.
            private const int DemandSplits = 8;
            internal const double DemandReadbackSeconds = 0.05;
            private const int ListGranularity = 256;
            private const int ShrinkReadbacks = 600;
            // The range of the population in the demand buffer of the renderer.
            internal int DemandBase;
            internal int DemandLength => DemandSplits * SplitBuckets;
            // Set while the population waits for its demand in the next readback.
            internal bool DemandUsed;
            private int[] _listSizes;
            private int[] _shrinkVotes;
            private long[] _shrinkPeaks;
            // Changes when a list size changes. The views lay out their lists again.
            internal int LayoutVersion;
            // Readbacks where a bucket list was smaller than its demand, for all populations. Diagnostics.
            internal static long ListOverflows;

            private int SplitBuckets => Prototype.PartCount * BucketsPerPart;

            // A merged list holds an instance once for each level (InstanceShadowSplits.SetViewCull, mergePages).
            // The most levels of Looga Shadows (LOOGA_SHADOW_LEVEL_CAPACITY).
            private const int MergedLevels = 10;
            private bool _mergedLists;

            internal void UseMergedLists()
            {
                if (_mergedLists) return;
                _mergedLists = true;
                LayoutVersion++;
            }

            // The list size of one bucket of a view split, at most the capacity (for each level of a merged list).
            internal int RegionSize(int split, int bucket)
            {
                int capacity = Math.Max(1, Capacity);
                if (_listSizes == null) return Math.Min(capacity, Math.Max(1024, capacity / 4));
                bool merged = _mergedLists && (split == InstanceShadowSplits.ViewCull.GetMergedList(false) ||
                    split == InstanceShadowSplits.ViewCull.GetMergedList(true)) &&
                    Prototype.Parts[bucket / BucketsPerPart].HasShadowPages;
                long limit = merged ? (long)capacity * MergedLevels : capacity;
                return (int)Math.Min(limit, _listSizes[Math.Min(split, DemandSplits - 1) * SplitBuckets + bucket]);
            }

            internal void ApplyDemand(NativeArray<uint> demand)
            {
                int count = DemandLength;
                if (demand.Length < count) return;
                bool first = _listSizes == null;
                if (first)
                {
                    _listSizes = new int[count];
                    _shrinkVotes = new int[count];
                    _shrinkPeaks = new long[count];
                }
                bool changed = first;
                for (int i = 0; i < count; i++)
                {
                    if (demand[i] == 0)
                    {
                        if (first) _listSizes[i] = ListGranularity;
                        continue;
                    }
                    long raw = demand[i] - 1L;
                    // A list that overflowed dropped entries in the frames since the last readback.
                    if (!first && raw > _listSizes[i]) ListOverflows++;
                    int size = ListSize(raw);
                    if (first || size > _listSizes[i])
                    {
                        changed |= _listSizes[i] != size;
                        _listSizes[i] = size;
                        _shrinkVotes[i] = 0;
                    }
                    else if (size * 2L < _listSizes[i])
                    {
                        // The shrink keeps room for the largest demand of the whole shrink time.
                        _shrinkPeaks[i] = _shrinkVotes[i] == 0 ? raw : Math.Max(_shrinkPeaks[i], raw);
                        if (++_shrinkVotes[i] < ShrinkReadbacks) continue;
                        int peak = ListSize(_shrinkPeaks[i]);
                        changed |= peak != _listSizes[i];
                        _listSizes[i] = Math.Min(_listSizes[i], peak);
                        _shrinkVotes[i] = 0;
                    }
                    else
                    {
                        _shrinkVotes[i] = 0;
                    }
                }
                if (changed) LayoutVersion++;
            }

            // Twice the demand plus one granularity step, rounded up to the granularity. A merged list gets at most one more
            // capacity.
            private int ListSize(long demand)
            {
                long need = demand + Math.Min(demand, Math.Max(1, Capacity)) + ListGranularity;
                return (int)Math.Min(int.MaxValue - ListGranularity, (need + ListGranularity - 1) / ListGranularity *
                    ListGranularity);
            }

            // Set while the renderer owns a group. Meshes, materials and batches are registered only then.
            private BatchRendererGroup _group;
            internal readonly List<ViewBuffers> Views = new List<ViewBuffers>();
            private readonly Dictionary<(BatchPackedCullingViewID View, int Part), TransitionHistory> _histories = new();
            private readonly List<(BatchPackedCullingViewID View, int Part)> _expiredHistories = new();
            private sealed class TransitionHistory
            {
                internal GraphicsBuffer Buffer;
                internal int LastFrame;
                internal LODParameters Parameters;
                internal Vector3 Forward;
            }
            private float[] _packed;
            private GpuBounds[] _bounds;
            private SlotStateValue[] _slotState;
            // The rows of the inverse local transform of instance data block 0 (SetDerivedBounds).
            private readonly Vector4[] _derivedInverse = new Vector4[3];
            private uint[] _spatialOrder = Array.Empty<uint>();
            private SpatialEntry[] _spatialEntries = Array.Empty<SpatialEntry>();
            private SpatialEntry[] _spatialScratch = Array.Empty<SpatialEntry>();
            private readonly int[] _spatialBuckets = new int[256];
            private bool _spatialOrderDirty = true;
            private int _lastSpatialSortFrame = -1000;
            private bool _resize;
            // Previous transforms for motion vectors. Null until the first move (memory stage M4b2): a population that
            // never moves reads its current matrices as previous ones, as Unreal keeps previous transforms only for
            // primitives that move.
            private Matrix4x4[] _previous;
            private readonly bool _motionHistory;
            private LoogaArray<InstanceAppearance> _appearance;
            private readonly HashSet<int> _moving = new();
            private readonly List<int> _uploadSlots = new();
            // The color space of the open upload. Only the main thread can read the quality settings.
            private bool _linearColors;
            private readonly List<InstanceUploadSegment> _uploadSegments = new();
            private readonly List<Vector2Int> _uploadRanges = new();
            private const int UploadMergeGap = 64;
            private static readonly float[] HeaderZeros = new float[16];
            private readonly InstanceUploadRing _uploadRing;
            private int _sourceFrame = -1;
            private int _appearanceOffset;
            private int _lightingOffset;
            private int LightingFloats => (Prototype.LegacyProbes ? 32 : 0) + (Prototype.HasLightmaps ? 4 : 0);
            private readonly Vector3[] _probePositions = new Vector3[1];
            private readonly SphericalHarmonicsL2[] _probeSH = new SphericalHarmonicsL2[1];
            private readonly Vector4[] _probeOcclusion = new Vector4[1];
            private int MatrixArrays => _previous == null ? 2 : 4;
            // Draw part to shared matrix block, and matrix block to the draw part that supplies its values. Appearance
            // and lighting have their own blocks (see MatrixBlocks).
            private readonly int[] _dataPart;
            private readonly int[] _dataSource;
            private readonly int[] _appearancePart;
            private readonly int[] _appearanceSource;
            private readonly int[] _lightingPart;
            private readonly int[] _lightingSource;
            private int DataParts => _dataSource.Length;
            private int AppearanceParts => _appearanceSource.Length;
            private int LightingParts => _lightingSource.Length;
            internal int DataPartOf(int part) => _dataPart[part];

            internal void GetDataBlockCounts(out int matrices, out int appearance, out int lighting)
            {
                matrices = DataParts;
                appearance = AppearanceParts;
                lighting = LightingParts;
            }

            private InstanceWindSource _wind;
            private NativeArray<Vector4> _windData;
            private int _windOffset;
            private int _windFrame = -1;
            // Canopy crown of each part for shaders with _CanopyCrown: two vectors per part (_CanopyCrown,
            // _CanopyCrownSize). Null when no part material has the property.
            private Vector4[] _crowns;
            private bool[] _hasCrown;
            private int _crownOffset;
            private int _registeredMeshes;
            private int _registeredMaterials;
            private readonly List<Material> _lightmapMaterials = new();
            private readonly Material[] _baseMaterials;
            private readonly Material[] _fadeMaterials;
            private int _fadePartCount;
            private float _appliedFadeStart = float.NaN;
            private float _appliedFadeEnd = float.NaN;
            private readonly List<InstanceMaterialBinding> _materialBindings = new();

            internal long Bytes
            {
                get
                {
                    if (Buffer == null) return 0;
                    long bytes = (long)DataWords * 4 + (UsesStore ? _storeSlotCount : SlotState.count) * 8L +
                        (long)_histories.Count * Capacity * 8;
                    foreach (var view in Views)
                    {
                        bytes += (view.Visible == null ? 0 : view.Visible.count * 4L) + (view.Regions == null ? 0 : view.Regions.count * 8L) +
                            (long)view.AllocatedSplits * Prototype.PartCount * BucketsPerPart * 20;
                    }
                    bytes += Selection == null ? 0 : Selection.count * 16L;
                    return bytes + PartParameters.count * 64L +
                        (Clusters == null ? 0 : Clusters.count * 16L) +
                        (SpatialOrder == null ? 0 : SpatialOrder.count * 4L);
                }
            }

            internal long ProjectedBytes(int reservedViews)
            {
                return ProjectedBytes(reservedViews, Capacity);
            }

            // The projected bytes at another slot capacity, for example after planned range allocations.
            internal long ProjectedBytes(int reservedViews, int capacity)
            {
                if (capacity == 0) return 0;
                int views = Mathf.Max(reservedViews, Views.Count);
                long source = 64 + capacity * (8L + DataParts * MatrixArrays * 48L +
                    (_appearance == null ? 0 : AppearanceParts * 48L) + LightingParts * LightingFloats * 4L) +
                    capacity * EffectorBytesPerSlot +
                    (_wind == null ? 0 : _wind.PropertyIds.Length * 16L) +
                    (_crowns == null ? 0 : _crowns.Length * 16L);
                // A view list starts at a quarter of the capacity (RegionSize) and follows the measured demand later.
                long list = Math.Min(capacity, Math.Max(1024, capacity / 4));
                // All views share one selection of the population.
                long visibility = views * Prototype.PartCount * (long)BucketsPerPart * (list * 4L + 20) + capacity * 16L;
                int streams = Prototype.AnimatedCrossFade ? 1 : 0;
                foreach (var part in Prototype.Parts)
                {
                    if (part.MeshLevels > 1) streams++;
                }
                long history = Mathf.Max(views * streams, _histories.Count) * capacity * 8L;
                return Math.Max(Bytes, source + visibility + history + Prototype.PartCount * 64L +
                    ((capacity + 63L) / 64) * 16 + capacity * 4L);
            }

            internal Population(InstancePrototype prototype, ComputeShader shader, int patchKernel,
                bool staticTransforms, bool gpuResident)
            {
                Prototype = prototype;
                _gpuResident = gpuResident;
                // Fully visible draws must not run the shader dither variant.
                BucketsPerPart = prototype.CrossFade ? 4 : 2;
                (_dataPart, _dataSource) = MatrixBlocks(prototype.Parts);
                Matrix4x4 inverseLocal = prototype.Parts[_dataSource[0]].Local.inverse;
                for (int row = 0; row < 3; row++) _derivedInverse[row] = inverseLocal.GetRow(row);
                (_appearancePart, _appearanceSource) = AppearanceBlocks(prototype.Parts);
                (_lightingPart, _lightingSource) = LightingBlocks(prototype.Parts);
                foreach (var part in prototype.Parts)
                {
                    if (part.Lod == 0 && part.MeshLevel == 0) Lod0Triangles += (int)(part.IndexCount / 3);
                    HasMeshLod |= part.MeshLevels > 1;
                    if (part.MeshLevels > 1) BucketsPerPart = 4;
                    // Static transforms have no history. Previous-matrix metadata then reads the current matrices.
                    _motionHistory |= part.HasMotion && !staticTransforms;
                }
                _uploadRing = new InstanceUploadRing(shader, patchKernel);
                var partData = new PartCullData[prototype.PartCount];
                for (int index = 0; index < partData.Length; index++)
                {
                    InstancePrototype.Part part = prototype.Parts[index];
                    partData[index] = new PartCullData
                    {
                        Header = new Vector4(part.Lod, part.Local.determinant < 0 ? 1 : 0,
                            part.MeshLevel, part.MeshLevels),
                        Selection = part.MeshSelection,
                        // W holds the shared data block. Mesh LOD selection reads this part's transform from it.
                        Center = new Vector4(part.Mesh.bounds.center.x, part.Mesh.bounds.center.y,
                            part.Mesh.bounds.center.z, _dataPart[index]),
                        // W: the part has page writes.
                        Extents = new Vector4(part.Mesh.bounds.extents.x, part.Mesh.bounds.extents.y,
                            part.Mesh.bounds.extents.z, part.HasShadowPages ? 1 : 0)
                    };
                }
                PartParameters = new GraphicsBuffer(GraphicsBuffer.Target.Structured,
                    Mathf.Max(1, partData.Length), 64);
                PartParameters.SetData(partData);
                Meshes = new BatchMeshID[prototype.PartCount];
                Materials = new BatchMaterialID[prototype.PartCount];
                Batches = new BatchID[prototype.PartCount];
                _baseMaterials = new Material[prototype.PartCount];
                _fadeMaterials = new Material[prototype.PartCount];
                try
                {
                    _wind = prototype.Profile ? prototype.Profile.CreateWind(prototype.Source) : null;
                    if (_wind != null)
                    {
                        _windData = new NativeArray<Vector4>(_wind.PropertyIds.Length, Allocator.Persistent);
                    }
                    for (int i = 0; i < prototype.PartCount; i++)
                    {
                        var sourcePart = prototype.Parts[i];
                        Material drawMaterial = sourcePart.Material;
                        if (prototype.Profile)
                        {
                            var binding = prototype.Profile.CreateMaterial(drawMaterial);
                            if (binding != null)
                            {
                                _materialBindings.Add(binding);
                                drawMaterial = binding.Material;
                                if (!drawMaterial || drawMaterial.shader != sourcePart.Material.shader)
                                {
                                    throw new InvalidOperationException("A material binding must preserve the validated shader.");
                                }
                            }
                        }
                        if (sourcePart.LightmapIndex != ushort.MaxValue)
                        {
                            var maps = LightmapSettings.lightmaps;
                            if (sourcePart.LightmapIndex >= maps.Length || maps[sourcePart.LightmapIndex].lightmapColor == null)
                            {
                                throw new InvalidOperationException("The prototype references an unavailable baked lightmap.");
                            }
                            var map = maps[sourcePart.LightmapIndex];
                            drawMaterial = new Material(drawMaterial) { hideFlags = HideFlags.HideAndDontSave, name = drawMaterial.name + " (Looga lightmap)" };
                            _lightmapMaterials.Add(drawMaterial);
                            drawMaterial.SetTexture("unity_Lightmap", map.lightmapColor);
                            drawMaterial.SetTexture("unity_LightmapInd", map.lightmapDir);
                            drawMaterial.SetTexture("unity_ShadowMask", map.shadowMask);
                            drawMaterial.EnableKeyword("LIGHTMAP_ON");
                            drawMaterial.EnableKeyword("USE_LEGACY_LIGHTMAPS");
                            if (map.lightmapDir) drawMaterial.EnableKeyword("DIRLIGHTMAP_COMBINED");
                            else drawMaterial.DisableKeyword("DIRLIGHTMAP_COMBINED");
                            if (map.shadowMask) drawMaterial.EnableKeyword("SHADOWS_SHADOWMASK");
                        }
                        _baseMaterials[i] = drawMaterial;
                    }
                    if (gpuResident)
                    {
                        CreatePartTransforms();
                    }
                }
                catch
                {
                    Dispose();
                    throw;
                }
                for (int i = 0; i < prototype.Thresholds.Length; i++)
                {
                    ThresholdVectors[i / 4][i % 4] = prototype.Thresholds[i];
                    FadeVectors[i / 4][i % 4] = prototype.FadeWidths[i];
                }
            }

            // Each kind of per-instance data has its own blocks, keyed by the part values that it depends on (Unreal
            // keeps one instance record for all LODs and sections of a mesh). Matrices depend on the local transform
            // only, so all LODs and child meshes with one local transform share one matrix block. Appearance depends on
            // the material color. Lighting also depends on the mesh, because legacy probes sample at the mesh center.
            private static (int[] Block, int[] Source) MatrixBlocks(InstancePrototype.Part[] parts)
            {
                return ShareBlocks(parts, (a, b) => a.Local == b.Local);
            }

            private static (int[] Block, int[] Source) AppearanceBlocks(InstancePrototype.Part[] parts)
            {
                return ShareBlocks(parts, (a, b) => a.MaterialColor == b.MaterialColor);
            }

            private static (int[] Block, int[] Source) LightingBlocks(InstancePrototype.Part[] parts)
            {
                return ShareBlocks(parts, (a, b) => a.Mesh == b.Mesh && a.Local == b.Local &&
                    a.LightmapIndex == b.LightmapIndex && a.LightmapST == b.LightmapST);
            }

            // The block of each part, and the first part (the source of the values) of each block.
            private static (int[] Block, int[] Source) ShareBlocks(InstancePrototype.Part[] parts,
                Func<InstancePrototype.Part, InstancePrototype.Part, bool> same)
            {
                var block = new int[parts.Length];
                var source = new List<int>(parts.Length);
                for (int part = 0; part < parts.Length; part++)
                {
                    block[part] = -1;
                    for (int index = 0; index < source.Count; index++)
                    {
                        if (!same(parts[source[index]], parts[part])) continue;

                        block[part] = index;
                        break;
                    }
                    if (block[part] >= 0) continue;
                    block[part] = source.Count;
                    source.Add(part);
                }
                return (block, source.ToArray());
            }

            internal bool PartHasMaterialViewFade(int part) => !ReferenceEquals(_fadeMaterials[part], null);

            internal bool HasMaterialViewFade => _fadePartCount > 0;

            internal bool AllMaterialViewFade => _fadePartCount == _fadeMaterials.Length;

            // The view distance of the last SetQuality.
            internal float AppliedViewDistance { get; private set; } = float.NaN;

            internal void SetQuality(InstanceQualitySettings quality, float viewDistance)
            {
                Quality = quality;
                AppliedViewDistance = viewDistance;
                SourceRevision++;
                _appliedFadeStart = _appliedFadeEnd = float.NaN;
                for (int part = 0; part < _baseMaterials.Length; part++)
                {
                    Material baseMaterial = _baseMaterials[part];
                    bool useMaterialFade = (quality.ViewDistance > 0 || quality.ViewFadeDistance > 0) &&
                        InstanceShaderInspection.GetTag(baseMaterial, "LoogaInstanceDistanceFade") == "Material" &&
                        baseMaterial.HasProperty("_FadeStart") && baseMaterial.HasProperty("_FadeEnd");
                    if (useMaterialFade == !ReferenceEquals(_fadeMaterials[part], null)) continue;
                    if (_group != null)
                    {
                        _group.UnregisterMaterial(Materials[part]);
                    }
                    if (useMaterialFade)
                    {
                        Material clone = new Material(baseMaterial)
                        {
                            hideFlags = HideFlags.HideAndDontSave,
                            name = baseMaterial.name + " (Looga distance fade)"
                        };
                        _fadeMaterials[part] = clone;
                        _fadePartCount++;
                    }
                    else
                    {
                        UnityEngine.Object.DestroyImmediate(_fadeMaterials[part]);
                        _fadeMaterials[part] = null;
                        _fadePartCount--;
                    }
                    if (_group != null)
                    {
                        Materials[part] = _group.RegisterMaterial(DrawMaterial(part));
                    }
                }
                UpdateMaterialFade(viewDistance);
            }

            internal void UpdateMaterialFade(float distance)
            {
                float start = Mathf.Max(0, distance - Quality.ViewFadeDistance);
                if (_appliedFadeStart == start && _appliedFadeEnd == distance) return;
                if (_fadePartCount == 0) return;
                foreach (Material material in _fadeMaterials)
                {
                    if (!material) continue;
                    material.SetFloat("_FadeStart", start);
                    material.SetFloat("_FadeEnd", distance);
                }
                _appliedFadeStart = start;
                _appliedFadeEnd = distance;
            }

            internal void EnsureCapacity(int size)
            {
                if (BucketsPerPart > 2 && size > 0x1000000)
                {
                    throw new InvalidOperationException("Packed LOD visibility supports at most 16777216 slots per prototype.");
                }
                if (size <= Capacity) return;
                Capacity = CapacityFor(size);
                _resize = true;
                // GPU-resident storage keeps no per-slot CPU arrays. The next commit copies slots on the GPU.
                if (_gpuResident) return;
                int cpuCapacity = Math.Max(Capacity, Transforms.Length);
                Transforms.Resize(cpuCapacity);
                Array.Resize(ref Generations, cpuCapacity);
                Array.Resize(ref VisibilityKeys, cpuCapacity);
                Array.Resize(ref Visible, cpuCapacity);
                Array.Resize(ref Active, cpuCapacity);
                int oldSpatialSize = _spatialOrder.Length;
                Array.Resize(ref _spatialOrder, cpuCapacity);
                for (int index = oldSpatialSize; index < cpuCapacity; index++)
                {
                    _spatialOrder[index] = (uint)index;
                }
                _spatialOrderDirty = true;
                if (_previous != null)
                {
                    Array.Resize(ref _previous, cpuCapacity);
                }
                if (_appearance != null)
                {
                    int oldSize = _appearance.Length;
                    _appearance.Resize(cpuCapacity);
                    _appearance.AsSpan().Slice(oldSize).Fill(InstanceAppearance.Default);
                }
                ResizeEffectors(cpuCapacity);
            }

            internal void TrimExcess()
            {
                if (_gpuResident)
                {
                    TrimGpuStorage();
                    return;
                }
                int previousHighWater = HighWater;
                while (HighWater > 0 && !Active[HighWater - 1])
                {
                    Dirty.Remove(--HighWater);
                    _moving.Remove(HighWater);
                }
                Free.Clear();
                _spatialOrderDirty = true;
                ClusterDirty = true;
                if (HighWater < previousHighWater)
                {
                    _lastSpatialSortFrame = -1000;
                }
                for (int i = 0; i < HighWater; i++)
                {
                    if (!Active[i])
                    {
                        Free.Push(i);
                    }
                }
                int capacity = HighWater == 0 ? 0 : CapacityFor(HighWater);
                if (capacity >= Capacity) return;
                Capacity = capacity;
                if (capacity == 0)
                {
                    ReleaseBuffers();
                    Dirty.Clear();
                    _resize = false;
                    _packed = null;
                    _bounds = null;
                    _slotState = null;
                }
                else
                {
                    _resize = true;
                    for (int i = 0; i < HighWater; i++)
                    {
                        Dirty.Add(i);
                    }
                }
                // Generation records remain valid when capacity grows again.
            }

            internal void InitializeSlot(int slot, Matrix4x4 transform)
            {
                Transforms[slot] = transform;
                unchecked
                {
                    uint x = (uint)BitConverter.SingleToInt32Bits(transform.m03);
                    uint y = (uint)BitConverter.SingleToInt32Bits(transform.m13);
                    uint z = (uint)BitConverter.SingleToInt32Bits(transform.m23);
                    VisibilityKeys[slot] = x * 73856093u ^ y * 19349663u ^ z * 83492791u;
                }
                if (_previous != null)
                {
                    _previous[slot] = transform;
                }
                if (_appearance != null)
                {
                    _appearance[slot] = InstanceAppearance.Default;
                }
                ClearEffector(slot);
                _moving.Remove(slot);
                _spatialOrderDirty = true;
            }

            internal void SetTransform(int slot, Matrix4x4 transform)
            {
                AdvanceFrame(Time.frameCount);
                if (_previous == null && _motionHistory) EnableMotionHistory();
                if (_previous != null && _moving.Add(slot))
                {
                    _previous[slot] = Transforms[slot];
                }
                Transforms[slot] = transform;
                _spatialOrderDirty = true;
            }

            // BRG metadata cannot change for a batch, so the next upload rebuilds the storage and the batches with
            // previous-matrix arrays (one rebuild, as after a capacity growth). The first moving frame uploads the
            // old transforms as previous ones.
            private void EnableMotionHistory()
            {
                _previous = Transforms.AsSpan().ToArray();
                _resize = true;
            }

            internal void MarkSpatialOrderDirty()
            {
                _spatialOrderDirty = true;
            }

            internal void AdvanceFrame(int frame)
            {
                if (_sourceFrame == frame) return;
                foreach (int slot in _moving)
                {
                    _previous[slot] = Transforms[slot];
                    Dirty.Add(slot);
                }
                _moving.Clear();
                _sourceFrame = frame;
            }

            internal void ValidateAppearance(InstanceAppearance value)
            {
                if (value.Equals(InstanceAppearance.Default)) return;
                foreach (var part in Prototype.Parts)
                {
                    string shader = part.Material.shader.name;
                    string tag = InstanceShaderInspection.GetTag(part.Material, "LoogaInstanceAppearance");
                    // A Data shader reads only the custom data. A tint or lightmap color would have no effect.
                    if (tag == "Data")
                    {
                        if (value.Tint != Color.white || value.LightmapColor != Color.white)
                        {
                            throw new NotSupportedException("This shader reads only custom instance data.");
                        }
                        continue;
                    }
                    bool own = tag == "Vegetation";
                    if (!own && shader != "Universal Render Pipeline/Lit" && shader != "Universal Render Pipeline/Unlit")
                    {
                        throw new NotSupportedException("This shader has no qualified instance appearance contract.");
                    }
                    if (!own && (value.LightmapColor != Color.white || value.Custom != Vector4.zero))
                    {
                        throw new NotSupportedException("Lightmap color and custom data require Looga Vegetation Lit.");
                    }
                }
            }

            // The custom channel of a slot (_LoogaInstanceData), zero without appearance data.
            internal Vector4 AppearanceCustom(int slot)
            {
                return _appearance == null ? Vector4.zero : _appearance[slot].Custom;
            }

            internal void SetAppearance(int slot, InstanceAppearance value)
            {
                if (_appearance == null)
                {
                    if (value.Equals(InstanceAppearance.Default)) return;
                    _appearance = new LoogaArray<InstanceAppearance>("Instance colors");
                    _appearance.Resize(Capacity);
                    _appearance.AsSpan().Fill(InstanceAppearance.Default);
                    _resize = true;
                }
                _appearance[slot] = value;
                Dirty.Add(slot);
            }

            internal GraphicsBuffer GetHistory(BatchPackedCullingViewID id, LODParameters parameters, Vector3 forward,
                CommandBuffer cmd, ComputeShader shader, int clearKernel, int part = -1)
            {
                var keyId = (id, part);
                _expiredHistories.Clear();
                foreach (var entry in _histories)
                {
                    if (Time.frameCount - entry.Value.LastFrame > 120)
                    {
                        _expiredHistories.Add(entry.Key);
                    }
                }
                foreach (var key in _expiredHistories)
                {
                    _histories[key].Buffer.Dispose();
                    _histories.Remove(key);
                }
                if (!_histories.TryGetValue(keyId, out var history))
                {
                    // Two packed uints per slot (LoogaInstanceCulling.compute, PackTransition).
                    history = new TransitionHistory { Buffer = new GraphicsBuffer(GraphicsBuffer.Target.Structured, Capacity, 8) };
                    ClearHistory(history.Buffer, Capacity, cmd, shader, clearKernel);
                    _histories.Add(keyId, history);
                }
                bool cut = history.LastFrame != 0 && (Time.frameCount - history.LastFrame > 1 ||
                    (parameters.cameraPosition - history.Parameters.cameraPosition).sqrMagnitude > 2500 ||
                    parameters.isOrthographic != history.Parameters.isOrthographic ||
                    Mathf.Abs(parameters.fieldOfView - history.Parameters.fieldOfView) > 0.1f ||
                    Mathf.Abs(parameters.orthoSize - history.Parameters.orthoSize) > 0.1f ||
                    Vector3.Dot(forward.normalized, history.Forward.normalized) < 0.5f);
                if (cut)
                {
                    ClearHistory(history.Buffer, Capacity, cmd, shader, clearKernel);
                }
                history.Parameters = parameters;
                history.Forward = forward;
                history.LastFrame = Time.frameCount;
                return history.Buffer;
            }

            // Zeros for history clears without the ClearHistory kernel. Shared and grown only, because a clear of a
            // large population allocated a population-sized array each time.
            private static uint[] _historyZeros = Array.Empty<uint>();

            // Clears a history before the cull reads it. The kernel clears on the GPU in the culling command buffer, so
            // a cut does not copy and upload a population-sized buffer. Editor views cut their history on most renders.
            private static void ClearHistory(GraphicsBuffer buffer, int count, CommandBuffer cmd, ComputeShader shader,
                int clearKernel)
            {
                if (clearKernel >= 0)
                {
                    cmd.SetComputeIntParam(shader, CullIds.ClearCount, count);
                    cmd.SetComputeBufferParam(shader, clearKernel, CullIds.LodHistory, buffer);
                    DispatchSlots(cmd, shader, clearKernel, count);
                    return;
                }
                if (_historyZeros.Length < count * 2)
                {
                    _historyZeros = new uint[Mathf.NextPowerOfTwo(count * 2)];
                }
                buffer.SetData(_historyZeros, 0, 0, count * 2);
            }

            internal bool TryGetView(int index, out ViewBuffers view)
            {
                view = index >= 0 && index < Views.Count ? Views[index] : null;
                return view != null;
            }

            internal ViewBuffers GetView(int index)
            {
                while (Views.Count <= index)
                {
                    Views.Add(new ViewBuffers(this));
                }
                return Views[index];
            }

            // Create source buffers and batches for the current capacity. Batch metadata offsets depend on capacity.
            internal void CreateStorage()
            {
                if (_group == null)
                {
                    throw new InvalidOperationException("Instance storage requires an attached renderer group.");
                }
                int matrixFloats = DataParts * Capacity * 12;
                _appearanceOffset = 16 + matrixFloats * MatrixArrays;
                _lightingOffset = _appearanceOffset + (_appearance == null ? 0 : AppearanceParts * Capacity * 12);
                _windOffset = _lightingOffset + LightingParts * Capacity * LightingFloats;
                _crowns = CanopyCrowns(out _hasCrown);
                _crownOffset = _windOffset + (_wind == null ? 0 : _wind.PropertyIds.Length * 4);
                int length = _crownOffset + (_crowns == null ? 0 : _crowns.Length * 4);
                length += LayoutEffectors(length);
                _windFrame = -1;
                _storageCapacity = Capacity;
                StorageVersion++;
                if (_gpuResident)
                {
                    // A block of the shared store. A store growth moves no block, it only replaces the buffers.
                    _storeDataWords = length;
                    _storeSlotCount = Capacity;
                    InstanceStore.Allocate(this, length, Capacity, out _storeData, out _storeSlots);
                    Buffer = InstanceStore.Data;
                    SlotState = InstanceStore.SlotStates;
                }
                else
                {
                    // The upload compute shader requires a GPU-writable destination.
                    Buffer = new GraphicsBuffer(GraphicsBuffer.Target.Raw, length, 4);
                    SlotState = new GraphicsBuffer(GraphicsBuffer.Target.Structured, Capacity, 8);
                }
                SpatialOrder = new GraphicsBuffer(GraphicsBuffer.Target.Structured, Capacity, 4);
                if (_gpuResident)
                {
                    // The relayout pass fills the slot states and spatial order. The header stays zero for BRG defaults.
                    Buffer.SetData(HeaderZeros, 0, DataBaseWords, 16);
                }
                else
                {
                    _packed = new float[length];
                    _bounds = new GpuBounds[Capacity];
                    _slotState = new SlotStateValue[Capacity];
                    SpatialOrder.SetData(_spatialOrder, 0, 0, Capacity);
                    Buffer.SetData(_packed, 0, 0, 16);
                }
                if (_crowns != null)
                {
                    Buffer.SetData(_crowns, 0, (DataBaseWords + _crownOffset) / 4, _crowns.Length);
                    if (_packed != null)
                    {
                        for (int vector = 0; vector < _crowns.Length; vector++)
                        {
                            PackVector(_crowns[vector], _crownOffset + vector * 4);
                        }
                    }
                }
                CreateBatches();
            }

            // One batch for each part. The metadata offsets are bytes of the storage buffer: the store block base for
            // GPU-resident storage, else 0.
            private void CreateBatches()
            {
                int matrixFloats = DataParts * Capacity * 12;
                int b = DataBaseWords;
                for (int part = 0; part < Prototype.PartCount; part++)
                {
                    int data = _dataPart[part];
                    bool crown = _hasCrown != null && _hasCrown[part];
                    int effectorMetadata = EffectorMetadataCount(part);
                    var metadata = new NativeArray<MetadataValue>(4 + (Prototype.LegacyProbes ? 1 : 0) + (Prototype.HasLightmaps ? 1 : 0) + (_appearance == null ? 0 : 3) + (_wind == null ? 0 : _wind.PropertyIds.Length) + (crown ? 2 : 0) + effectorMetadata, Allocator.Temp);
                    metadata[0] = new MetadataValue { NameID = Shader.PropertyToID("unity_ObjectToWorld"),
                        Value = 0x80000000u | (uint)((b + 16 + data * Capacity * 12) * 4) };
                    metadata[1] = new MetadataValue { NameID = Shader.PropertyToID("unity_WorldToObject"),
                        Value = 0x80000000u | (uint)((b + 16 + matrixFloats + data * Capacity * 12) * 4) };
                    metadata[2] = new MetadataValue { NameID = Shader.PropertyToID("unity_MatrixPreviousM"),
                        Value = 0x80000000u | (uint)((b + 16 + (_previous == null ? 0 : matrixFloats * 2) + data * Capacity * 12) * 4) };
                    metadata[3] = new MetadataValue { NameID = Shader.PropertyToID("unity_MatrixPreviousMI"),
                        Value = 0x80000000u | (uint)((b + 16 + (_previous == null ? matrixFloats : matrixFloats * 3) + data * Capacity * 12) * 4) };
                    if (_appearance != null)
                    {
                        string[] names = { "_BaseColor", "_LoogaLightmapColor", "_LoogaInstanceData" };
                        for (int channel = 0; channel < names.Length; channel++)
                        {
                            metadata[4 + channel] = new MetadataValue { NameID = Shader.PropertyToID(names[channel]),
                                Value = 0x80000000u | (uint)((b + _appearanceOffset + (_appearancePart[part] * 3 + channel) *
                                    Capacity * 4) * 4) };
                        }
                    }
                    if (_wind != null)
                    {
                        for (int i = 0; i < _wind.PropertyIds.Length; i++)
                        {
                            metadata[4 + (_appearance == null ? 0 : 3) + i] = new MetadataValue { NameID = _wind.PropertyIds[i], Value = (uint)((b + _windOffset) * 4 + i * 16) };
                        }
                    }
                    if (crown)
                    {
                        // One value for the whole batch: no per-instance flag.
                        int crownMetadata = 4 + (_appearance == null ? 0 : 3) + (_wind == null ? 0 : _wind.PropertyIds.Length);
                        metadata[crownMetadata] = new MetadataValue { NameID = CanopyCrownId,
                            Value = (uint)((b + _crownOffset + part * 8) * 4) };
                        metadata[crownMetadata + 1] = new MetadataValue { NameID = CanopyCrownSizeId,
                            Value = (uint)((b + _crownOffset + part * 8 + 4) * 4) };
                    }
                    if (effectorMetadata > 0)
                    {
                        AddEffectorMetadata(metadata, 4 + (_appearance == null ? 0 : 3) +
                            (_wind == null ? 0 : _wind.PropertyIds.Length) + (crown ? 2 : 0), part);
                    }
                    int lightingMetadata = metadata.Length - (Prototype.LegacyProbes ? 1 : 0) - (Prototype.HasLightmaps ? 1 : 0);
                    if (Prototype.LegacyProbes)
                    {
                        metadata[lightingMetadata++] = new MetadataValue { NameID = Shader.PropertyToID("unity_SHCoefficients"),
                            Value = 0x80000000u | (uint)((b + _lightingOffset + _lightingPart[part] * Capacity * LightingFloats) * 4) };
                    }
                    if (Prototype.HasLightmaps)
                    {
                        metadata[lightingMetadata] = new MetadataValue { NameID = Shader.PropertyToID("unity_LightmapST"),
                            Value = 0x80000000u | (uint)((b + _lightingOffset + _lightingPart[part] * Capacity * LightingFloats +
                                (Prototype.LegacyProbes ? Capacity * 32 : 0)) * 4) };
                    }
                    Batches[part] = _group.AddBatch(metadata, Buffer.bufferHandle);
                    metadata.Dispose();
                }
            }

            /// <summary>The first word of this population's block in <see cref="Buffer"/>: 0 for a buffer of its own.</summary>
            internal int DataBaseWords => _storeData < 0 ? 0 : _storeData;

            /// <summary>The first slot of this population in <see cref="SlotState"/>: 0 for a buffer of its own.</summary>
            internal int SlotBase => _storeSlots < 0 ? 0 : _storeSlots;

            /// <summary>The words of this population's data block.</summary>
            internal int DataWords => _storeData < 0 ? (Buffer == null ? 0 : Buffer.count) : _storeDataWords;

            /// <summary>True when the storage is a block of the shared <see cref="InstanceStore"/>.</summary>
            internal bool UsesStore => _storeData >= 0;

            // The store replaced its buffers (growth or compaction) and may have moved the blocks. The batches bind the
            // new buffer with the new offsets.
            void IInstanceStoreOwner.Relocated(int data, int slots)
            {
                if (!UsesStore) return;
                _storeData = data;
                _storeSlots = slots;
                foreach (BatchID batch in Batches)
                {
                    _group.RemoveBatch(batch);
                }
                Buffer = InstanceStore.Data;
                SlotState = InstanceStore.SlotStates;
                StorageVersion++;
                CreateBatches();
                StoreMoved?.Invoke(this);
            }

            // Gives the store blocks back. The caller has removed the batches.
            private void ReleaseStoreBlocks()
            {
                if (!UsesStore) return;
                InstanceStore.Free(this);
                _storeData = -1;
                _storeSlots = -1;
            }

            /// <summary>
            /// Hands the store blocks to the caller: a rebuild copies its ranges from them, then frees them
            /// (<see cref="StoreBlocks.Free"/>).
            /// </summary>
            internal StoreBlocks TakeStoreBlocks()
            {
                if (!UsesStore) return default;
                InstanceStore.Release(this);
                var blocks = new StoreBlocks(_storeData, _storeDataWords, _storeSlots, _storeSlotCount);
                _storeData = -1;
                _storeSlots = -1;
                return blocks;
            }

            internal long Upload(long budget)
            {
                if (_gpuResident || HighWater == 0 || budget < 64) return 0;
                if (MeshStorageReleased)
                {
                    // The transforms have the changes. A new storage takes all instances.
                    Dirty.Clear();
                    return 0;
                }
                long bytes = 0;
                if (_resize)
                {
                    ReleaseBuffers();
                    CreateStorage();
                    bytes += 64;
                    for (int slot = 0; slot < HighWater; slot++)
                    {
                        Dirty.Add(slot);
                    }
                    _resize = false;
                }
                long bytesPerSlot = 8L + DataParts * MatrixArrays * 48L + (_appearance == null ? 0 : AppearanceParts * 48L) +
                    LightingParts * LightingFloats * 4L +
                    EffectorBytesPerSlot;
                _linearColors = QualitySettings.activeColorSpace == ColorSpace.Linear;
                int limit = (int)Math.Min(Dirty.Count, (budget - bytes) / bytesPerSlot);
                _uploadSlots.Clear();
                foreach (int slot in Dirty)
                {
                    if (_uploadSlots.Count >= limit)
                    {
                        break;
                    }
                    _uploadSlots.Add(slot);
                }
                // Light probes and effector values need the main thread.
                if (Prototype.LegacyProbes || EffectorChannels > 0) WriteSlots(0, _uploadSlots.Count);
                else ForEachBlock(_uploadSlots.Count, WriteSlots);
                if (_uploadSlots.Count > 0) ClusterDirty = true;
                bytes += UploadChangedRanges();
                foreach (int slot in _uploadSlots)
                {
                    Dirty.Remove(slot);
                }
                return bytes;
            }

            // Writes the GPU data of the upload slots [first, end) to the CPU copy. Each slot has its own places.
            private void WriteSlots(int first, int end)
            {
                for (int index = first; index < end; index++)
                {
                    int slot = _uploadSlots[index];
                    Matrix4x4 transform = Transforms[slot];
                    Bounds bounds = InstancePrototype.TransformBounds(Prototype.Bounds, transform);
                    Vector3 lodCenter = transform.MultiplyPoint3x4(Prototype.LodCenter);
                    // Two-argument calls avoid the params array overload, which allocates for each slot.
                    float scale = Mathf.Max(transform.GetColumn(0).magnitude, Mathf.Max(transform.GetColumn(1).magnitude, transform.GetColumn(2).magnitude));
                    // The state also carries the orientation, for the page marks of the shadow culls.
                    InstanceCasterBoxes.PackOrientation(transform, out int orientationLow, out int orientationHigh);
                    _bounds[slot] = new GpuBounds
                    {
                        Sphere = new Vector4(bounds.center.x, bounds.center.y, bounds.center.z, bounds.extents.magnitude),
                        Lod = new Vector4(lodCenter.x, lodCenter.y, lodCenter.z, Prototype.LodSize * scale),
                        State = new Vector4(Active[slot] && Visible[slot] ? 1 + orientationLow : 0,
                            (transform.determinant < 0 ? 1 : 0) + 2 * orientationHigh, Generations[slot],
                            StableFraction(VisibilityKeys[slot]))
                    };
                    _slotState[slot] = new SlotStateValue
                    {
                        X = Active[slot] && Visible[slot] ? Generations[slot] << 1 | 1u : 0u,
                        // The fraction holds 24 bits, so the product is exact.
                        Y = (uint)(StableFraction(VisibilityKeys[slot]) * 16777216f)
                    };
                    for (int data = 0; data < DataParts; data++)
                    {
                        int part = _dataSource[data];
                        Matrix4x4 world = transform * Prototype.Parts[part].Local;
                        Pack(world, 16 + (data * Capacity + slot) * 12);
                        Pack(world.inverse, 16 + (DataParts * Capacity + data * Capacity + slot) * 12);
                        if (_previous != null)
                        {
                            Matrix4x4 previous = _previous[slot] * Prototype.Parts[part].Local;
                            Pack(previous, 16 + (DataParts * Capacity * 2 + data * Capacity + slot) * 12);
                            Pack(previous.inverse, 16 + (DataParts * Capacity * 3 + data * Capacity + slot) * 12);
                        }
                    }
                    for (int block = 0; LightingFloats > 0 && block < LightingParts; block++)
                    {
                        int part = _lightingSource[block];
                        int lighting = _lightingOffset + block * Capacity * LightingFloats;
                        if (Prototype.LegacyProbes)
                        {
                            Matrix4x4 world = transform * Prototype.Parts[part].Local;
                            _probePositions[0] = world.MultiplyPoint3x4(Prototype.Parts[part].Mesh.bounds.center);
                            LightProbes.CalculateInterpolatedLightAndOcclusionProbes(_probePositions, _probeSH, _probeOcclusion);
                            var sh = new SHCoefficients(_probeSH[0], _probeOcclusion[0]);
                            int offset = lighting + slot * 32;
                            PackVector(sh.SHAr, offset); PackVector(sh.SHAg, offset + 4); PackVector(sh.SHAb, offset + 8);
                            PackVector(sh.SHBr, offset + 12); PackVector(sh.SHBg, offset + 16); PackVector(sh.SHBb, offset + 20);
                            PackVector(sh.SHC, offset + 24); PackVector(sh.ProbesOcclusion, offset + 28);
                        }
                        if (Prototype.HasLightmaps)
                        {
                            PackVector(Prototype.Parts[part].LightmapST, lighting + (Prototype.LegacyProbes ? Capacity * 32 : 0) + slot * 4);
                        }
                    }
                    for (int block = 0; _appearance != null && block < AppearanceParts; block++)
                    {
                        int part = _appearanceSource[block];
                        var value = _appearance[slot];
                        Color color = Prototype.Parts[part].MaterialColor * value.Tint;
                        PackVector(_linearColors ? color.linear : color, _appearanceOffset + (block * 3 * Capacity + slot) * 4);
                        PackVector(_linearColors ? value.LightmapColor.linear : value.LightmapColor, _appearanceOffset + ((block * 3 + 1) * Capacity + slot) * 4);
                        PackVector(value.Custom, _appearanceOffset + ((block * 3 + 2) * Capacity + slot) * 4);
                    }
                    PackEffectors(slot);
                }
            }

            private long UploadChangedRanges()
            {
                // Slot reuse scatters dirty slots. Merge small gaps into one range: gap slots already match
                // GPU storage, so a second write is harmless and far cheaper than a separate upload call.
                _uploadRanges.Clear();
                int start = -1;
                int end = -1;
                foreach (int slot in _uploadSlots)
                {
                    if (start >= 0 && slot - end - 1 > UploadMergeGap)
                    {
                        _uploadRanges.Add(new Vector2Int(start, end - start + 1));
                        start = -1;
                    }
                    if (start < 0)
                    {
                        start = slot;
                    }
                    end = slot;
                }
                if (start >= 0)
                {
                    _uploadRanges.Add(new Vector2Int(start, end - start + 1));
                }
                return UploadRanges();
            }

            internal unsafe void PrepareSpatialOrder()
            {
                // GPU-resident ranges keep identity order. Each range is already spatially coherent.
                if (_gpuResident || !_spatialOrderDirty || Dirty.Count > 0 || HighWater == 0 || SpatialOrder == null)
                {
                    return;
                }
                if (Application.isPlaying && _lastSpatialSortFrame >= 0 &&
                    Time.frameCount - _lastSpatialSortFrame < 30)
                {
                    return;
                }
                if (_spatialEntries.Length < HighWater)
                {
                    Array.Resize(ref _spatialEntries, Mathf.NextPowerOfTwo(HighWater));
                    Array.Resize(ref _spatialScratch, _spatialEntries.Length);
                }
                fixed (GpuBounds* bounds = _bounds)
                fixed (bool* active = Active)
                fixed (SpatialEntry* entries = _spatialEntries)
                fixed (SpatialEntry* scratch = _spatialScratch)
                fixed (int* buckets = _spatialBuckets)
                fixed (uint* order = _spatialOrder)
                {
                    // Direct call runs synchronously. Pinned arrays avoid copying the full population.
                    if (SpatialOrderKernel.Execute(bounds, (byte*)active, entries, scratch,
                            buckets, order, HighWater) == 0)
                    {
                        return;
                    }
                }
                SpatialOrder.SetData(_spatialOrder, 0, 0, HighWater);
                ClusterDirty = true;
                _spatialOrderDirty = false;
                _lastSpatialSortFrame = Time.frameCount;
            }

            [BurstCompile]
            private static class SpatialOrderKernel
            {
                [BurstCompile(FloatMode = FloatMode.Strict, FloatPrecision = FloatPrecision.Standard)]
                internal static unsafe int Execute(GpuBounds* bounds, byte* active,
                    SpatialEntry* entries, SpatialEntry* scratch, int* buckets,
                    uint* order, int count)
                {
                    float minX = float.PositiveInfinity;
                    float minY = float.PositiveInfinity;
                    float minZ = float.PositiveInfinity;
                    float maxX = float.NegativeInfinity;
                    float maxY = float.NegativeInfinity;
                    float maxZ = float.NegativeInfinity;
                    for (int slot = 0; slot < count; slot++)
                    {
                        if (active[slot] == 0) continue;
                        Vector4 center = bounds[slot].Sphere;
                        minX = math.min(minX, center.x);
                        minY = math.min(minY, center.y);
                        minZ = math.min(minZ, center.z);
                        maxX = math.max(maxX, center.x);
                        maxY = math.max(maxY, center.y);
                        maxZ = math.max(maxZ, center.z);
                    }
                    if (!math.isfinite(minX)) return 0;

                    float extentX = maxX - minX;
                    float extentY = maxY - minY;
                    float extentZ = maxZ - minZ;
                    int entryCount = 0;
                    for (int slot = 0; slot < count; slot++)
                    {
                        if (active[slot] == 0) continue;
                        Vector4 center = bounds[slot].Sphere;
                        float x = extentX > 0.0001f ? (center.x - minX) / extentX : 0.5f;
                        float y = extentY > 0.0001f ? (center.y - minY) / extentY : 0.5f;
                        float z = extentZ > 0.0001f ? (center.z - minZ) / extentZ : 0.5f;
                        entries[entryCount++] = new SpatialEntry
                        {
                            Slot = (uint)slot,
                            Code = Morton(x, y, z)
                        };
                    }
                    for (int slot = 0; slot < count; slot++)
                    {
                        if (active[slot] != 0) continue;
                        entries[entryCount++] = new SpatialEntry { Slot = (uint)slot, Code = uint.MaxValue };
                    }

                    SpatialEntry* source = entries;
                    SpatialEntry* destination = scratch;
                    for (int shift = 0; shift < 32; shift += 8)
                    {
                        for (int bucket = 0; bucket < 256; bucket++)
                        {
                            buckets[bucket] = 0;
                        }
                        for (int index = 0; index < count; index++)
                        {
                            buckets[(source[index].Code >> shift) & 255]++;
                        }
                        int next = 0;
                        for (int bucket = 0; bucket < 256; bucket++)
                        {
                            int size = buckets[bucket];
                            buckets[bucket] = next;
                            next += size;
                        }
                        for (int index = 0; index < count; index++)
                        {
                            SpatialEntry entry = source[index];
                            destination[buckets[(entry.Code >> shift) & 255]++] = entry;
                        }
                        SpatialEntry* swap = source;
                        source = destination;
                        destination = swap;
                    }
                    // Four radix passes place the final stable order back in entries.
                    for (int index = 0; index < count; index++)
                    {
                        order[index] = entries[index].Slot;
                    }
                    return 1;
                }

                private static uint Morton(float x, float y, float z)
                {
                    uint ix = (uint)math.clamp((int)math.floor(x * 1023f), 0, 1023);
                    uint iy = (uint)math.clamp((int)math.floor(y * 1023f), 0, 1023);
                    uint iz = (uint)math.clamp((int)math.floor(z * 1023f), 0, 1023);
                    return SpreadBits(ix) | SpreadBits(iy) << 1 | SpreadBits(iz) << 2;
                }

                private static uint SpreadBits(uint value)
                {
                    value &= 0x000003ff;
                    value = (value | value << 16) & 0x030000ff;
                    value = (value | value << 8) & 0x0300f00f;
                    value = (value | value << 4) & 0x030c30c3;
                    value = (value | value << 2) & 0x09249249;
                    return value;
                }
            }

            internal long UpdateWind()
            {
                if (_wind == null || Buffer == null || _windFrame == Time.frameCount) return 0;
                _wind.Update(_windData);
                Buffer.SetData(_windData, 0, (DataBaseWords + _windOffset) / 4, _windData.Length);
                _windFrame = Time.frameCount;
                return _windData.Length * 16L;
            }

            // Upload every range with one ring patch. Slot states use one SetData call per range.
            private long UploadRanges()
            {
                long mapped = 0;
                long fallback = 0;
                _uploadSegments.Clear();
                foreach (Vector2Int range in _uploadRanges)
                {
                    int start = range.x;
                    int count = range.y;
                    UploadRangeCount++;
                    SlotState.SetData(_slotState, start, start, count);
                    UploadBatchBounds(start, count);
                    fallback += count * 8L;
                    for (int array = 0; array < DataParts * MatrixArrays; array++)
                    {
                        int offset = 16 + (array * Capacity + start) * 12;
                        _uploadSegments.Add(new InstanceUploadSegment(offset, offset, count * 12));
                    }
                    if (_appearance != null)
                    {
                        for (int channel = 0; channel < AppearanceParts * 3; channel++)
                        {
                            int offset = _appearanceOffset + (channel * Capacity + start) * 4;
                            _uploadSegments.Add(new InstanceUploadSegment(offset, offset, count * 4));
                        }
                    }
                    AddEffectorSegments(start, count);
                    for (int block = 0; LightingFloats > 0 && block < LightingParts; block++)
                    {
                        int lighting = _lightingOffset + block * Capacity * LightingFloats;
                        if (Prototype.LegacyProbes)
                        {
                            int offset = lighting + start * 32;
                            _uploadSegments.Add(new InstanceUploadSegment(offset, offset, count * 32));
                        }
                        if (Prototype.HasLightmaps)
                        {
                            int offset = lighting + (Prototype.LegacyProbes ? Capacity * 32 : 0) + start * 4;
                            _uploadSegments.Add(new InstanceUploadSegment(offset, offset, count * 4));
                        }
                    }
                }
                if (_uploadSegments.Count == 0) return 0;
                if (_uploadRing.TryPatch(Buffer, _packed, _uploadSegments, out long patched)) mapped += patched;
                else
                {
                    foreach (InstanceUploadSegment segment in _uploadSegments)
                    {
                        if (InstanceUploadWriter.TryWrite(Buffer, _packed, segment.Source, segment.Destination, segment.Count))
                            mapped += segment.Count * 4L;
                        else
                        {
                            Buffer.SetData(_packed, segment.Source, segment.Destination, segment.Count);
                            fallback += segment.Count * 4L;
                        }
                    }
                }
                MappedUploadedBytes += mapped;
                FallbackUploadedBytes += fallback;
                return mapped + fallback;
            }

            private static float StableFraction(uint value)
            {
                unchecked
                {
                    value ^= value >> 16;
                    value *= 0x7feb352du;
                    value ^= value >> 15;
                    value *= 0x846ca68bu;
                    value ^= value >> 16;
                }
                return (value & 0x00ffffffu) / 16777216f;
            }

            private static readonly int CanopyCrownId = Shader.PropertyToID("_CanopyCrown");
            private static readonly int CanopyCrownSizeId = Shader.PropertyToID("_CanopyCrownSize");

            // The canopy crown of each part from its submesh bounds, in mesh space. _CanopyCrown: xyz center,
            // w horizontal radius. _CanopyCrownSize: x vertical radius. One material then fits trees of every size.
            private Vector4[] CanopyCrowns(out bool[] used)
            {
                used = null;
                Vector4[] crowns = null;
                for (int part = 0; part < Prototype.PartCount; part++)
                {
                    Material material = _baseMaterials[part];
                    if (!material || !material.HasProperty(CanopyCrownId) || !material.HasProperty(CanopyCrownSizeId))
                        continue;

                    crowns ??= new Vector4[Prototype.PartCount * 2];
                    used ??= new bool[Prototype.PartCount];
                    InstancePrototype.Part source = Prototype.Parts[part];
                    Bounds bounds = source.Mesh.GetSubMesh(source.Submesh).bounds;
                    Vector3 extents = bounds.extents;
                    crowns[part * 2] = new Vector4(bounds.center.x, bounds.center.y, bounds.center.z,
                        Mathf.Max(extents.x, extents.z));
                    crowns[part * 2 + 1] = new Vector4(extents.y, 0, 0, 0);
                    used[part] = true;
                }
                return crowns;
            }

            private void PackVector(Vector4 value, int offset)
            {
                for (int i = 0; i < 4; i++)
                {
                    _packed[offset + i] = value[i];
                }
            }

            private void Pack(Matrix4x4 matrix, int offset)
            {
                _packed[offset] = matrix.m00;
                _packed[offset + 1] = matrix.m10;
                _packed[offset + 2] = matrix.m20;
                _packed[offset + 3] = matrix.m01;
                _packed[offset + 4] = matrix.m11;
                _packed[offset + 5] = matrix.m21;
                _packed[offset + 6] = matrix.m02;
                _packed[offset + 7] = matrix.m12;
                _packed[offset + 8] = matrix.m22;
                _packed[offset + 9] = matrix.m03;
                _packed[offset + 10] = matrix.m13;
                _packed[offset + 11] = matrix.m23;
            }

            internal void AttachGroup(BatchRendererGroup group)
            {
                _group = group;
                for (int part = 0; part < Prototype.PartCount; part++)
                {
                    Meshes[part] = group.RegisterMesh(Prototype.Parts[part].Mesh);
                    _registeredMeshes++;
                }
                for (int part = 0; part < Prototype.PartCount; part++)
                {
                    Materials[part] = group.RegisterMaterial(DrawMaterial(part));
                    _registeredMaterials++;
                }
            }

            // True when a part mesh, a part material or its shader has one of the instance IDs.
            internal bool UsesAny(ICollection<EntityId> instanceIds)
            {
                foreach (InstancePrototype.Part part in Prototype.Parts)
                {
                    if (part.Mesh && instanceIds.Contains(part.Mesh.GetEntityId())) return true;
                    Material material = part.Material;
                    if (!material) continue;
                    if (instanceIds.Contains(material.GetEntityId())) return true;
                    if (material.shader && instanceIds.Contains(material.shader.GetEntityId())) return true;
                }
                return false;
            }

            internal void UnregisterMaterials()
            {
                if (_group == null) return;
                for (int i = 0; i < _registeredMaterials; i++)
                {
                    _group.UnregisterMaterial(Materials[i]);
                }
                _registeredMaterials = 0;
            }

            // Distance fade copies keep their own values. They take the shader and the values of the source again, and
            // the next fade update writes the fade range.
            internal void RegisterMaterials()
            {
                if (_group == null) return;
                for (int part = 0; part < Prototype.PartCount; part++)
                {
                    Material copy = _fadeMaterials[part];
                    if (copy)
                    {
                        copy.shader = _baseMaterials[part].shader;
                        copy.CopyPropertiesFromMaterial(_baseMaterials[part]);
                    }
                    Materials[part] = _group.RegisterMaterial(DrawMaterial(part));
                    _registeredMaterials++;
                }
                _appliedFadeStart = _appliedFadeEnd = float.NaN;
            }

            // The caller releases storage first, so no batch refers to the registered meshes and materials.
            internal void DetachGroup()
            {
                if (_group == null) return;
                for (int i = 0; i < _registeredMeshes; i++)
                {
                    _group.UnregisterMesh(Meshes[i]);
                }
                for (int i = 0; i < _registeredMaterials; i++)
                {
                    _group.UnregisterMaterial(Materials[i]);
                }
                _registeredMeshes = _registeredMaterials = 0;
                _group = null;
            }

            private Material DrawMaterial(int part) => _fadeMaterials[part] ? _fadeMaterials[part] : _baseMaterials[part];

            private void ReleaseBuffers()
            {
                if (Buffer != null)
                {
                    foreach (BatchID batch in Batches)
                    {
                        _group.RemoveBatch(batch);
                    }
                }
                if (UsesStore)
                {
                    ReleaseStoreBlocks();
                }
                else
                {
                    Buffer?.Dispose();
                    SlotState?.Dispose();
                }
                ReleaseBatchBounds();
                SpatialOrder?.Dispose();
                Selection?.Dispose();
                Selection = null;
                Clusters?.Dispose();
                Clusters = null;
                ClusterDirty = true;
                Buffer = null;
                SlotState = null;
                SpatialOrder = null;
                foreach (ViewBuffers view in Views)
                {
                    view.Dispose();
                }
                Views.Clear();
                foreach (var history in _histories.Values)
                {
                    history.Buffer.Dispose();
                }
                _histories.Clear();
            }

            public void Dispose()
            {
                ReleaseBuffers();
                _uploadRing.Dispose();
                _wind?.Dispose();
                _wind = null;
                if (_windData.IsCreated)
                {
                    _windData.Dispose();
                }
                DetachGroup();
                for (int part = 0; part < _fadeMaterials.Length; part++)
                {
                    if (_fadeMaterials[part]) UnityEngine.Object.DestroyImmediate(_fadeMaterials[part]);
                    _fadeMaterials[part] = null;
                }
                _fadePartCount = 0;
                foreach (var material in _lightmapMaterials)
                {
                    UnityEngine.Object.DestroyImmediate(material);
                }
                _lightmapMaterials.Clear();
                foreach (var binding in _materialBindings)
                {
                    binding.Dispose();
                }
                _materialBindings.Clear();
                PartParameters?.Dispose();
                _partTransforms?.Dispose();
                Transforms.Dispose();
                _appearance?.Dispose();
            }

            private struct SpatialEntry
            {
                internal uint Slot;
                internal uint Code;
            }

            private struct GpuBounds
            {
                internal Vector4 Sphere;
                internal Vector4 Lod;
                internal Vector4 State;
            }

            // Test access (DeriveItems): the CPU bounds below the high water mark as InstanceBounds, or zeros for GPU
            // storage. The caller disposes the buffer.
            internal GraphicsBuffer CreateCpuBoundsBuffer()
            {
                var buffer = new GraphicsBuffer(GraphicsBuffer.Target.Structured, Math.Max(1, HighWater), 48);
                buffer.SetData(_bounds ?? new GpuBounds[buffer.count], 0, 0, buffer.count);
                return buffer;
            }

            // Test access: sphere, LOD and state of the CPU bounds of each slot below the high water mark, or null for
            // GPU storage.
            internal Vector4[] CopyCpuBounds()
            {
                if (_bounds == null) return null;
                var result = new Vector4[HighWater * 3];
                for (int slot = 0; slot < HighWater; slot++)
                {
                    result[slot * 3] = _bounds[slot].Sphere;
                    result[slot * 3 + 1] = _bounds[slot].Lod;
                    result[slot * 3 + 2] = _bounds[slot].State;
                }
                return result;
            }

            // X = generation << 1 | active, Y = the 24 stable fraction bits (LoogaInstanceCulling DeriveItem).
            private struct SlotStateValue
            {
                internal uint X;
                internal uint Y;
            }

            // The constants of derived bounds (LoogaInstanceCulling DeriveItem): the prototype bounds, the LOD center and
            // size, and the inverse local transform of instance data block 0.
            internal void SetDerivedBounds(CommandBuffer cmd, ComputeShader shader)
            {
                Bounds bounds = Prototype.Bounds;
                cmd.SetComputeVectorParam(shader, CullIds.DerivedCenter, bounds.center);
                cmd.SetComputeVectorParam(shader, CullIds.DerivedExtents, bounds.extents);
                Vector3 lodCenter = Prototype.LodCenter;
                cmd.SetComputeVectorParam(shader, CullIds.DerivedLod,
                    new Vector4(lodCenter.x, lodCenter.y, lodCenter.z, Prototype.LodSize));
                cmd.SetComputeVectorArrayParam(shader, CullIds.DerivedInverse, _derivedInverse);
                cmd.SetComputeIntParam(shader, CullIds.InstanceDataBase, DataBaseWords * 4);
                cmd.SetComputeIntParam(shader, CullIds.SlotStateBase, SlotBase);
            }
        }
    }
}
