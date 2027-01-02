using System;
using System.Collections.Generic;
using System.Runtime.InteropServices;
using System.Threading.Tasks;
using LoogaSoft.NativeMemory;
using LoogaSoft.Instancing;
using LoogaSoft.Shadows;
using Unity.Collections;
using UnityEngine;
using UnityEngine.Rendering;

namespace LoogaSoft.VirtualGeometry
{
    /// <summary>
    /// The GPU scene of virtual geometry: a resident pool of mesh data and a buffer of instance records. Changes cost
    /// CPU time in proportion to the changed instances: <see cref="Flush"/> uploads only changed records and does no
    /// work for unchanged instances.
    /// </summary>
    /// <remarks>
    /// Buffers (32-bit words, raw):
    /// <list type="bullet">
    /// <item><see cref="MeshData"/>: per mesh one range with its clusters (<see cref="VgCluster"/>, 32 words each),
    /// then the position, attribute, range and triangle streams of <see cref="VgMeshData"/>, each stream from a 16-byte
    /// row (zero padding after it). Each range starts at a multiple of 32 words, so a cluster has a global index
    /// (range start / 32 + cluster index). The GPU copy of a
    /// cluster record is self-contained: its position, attribute and triangle starts are absolute words in
    /// <see cref="MeshData"/>, and its last word (<see cref="VgCluster.Group"/> on the CPU) holds the grid step of the
    /// mesh.</item>
    /// <item><see cref="MeshTable"/>: <see cref="MeshEntryWords"/> words per mesh slot: the stream starts in
    /// <see cref="MeshData"/>, the format values, the object box and sphere, the vertex fields, the smallest error of
    /// its voxel clusters (<see cref="NoBrickError"/> without voxel clusters), the first word of the cluster hierarchy in
    /// <see cref="MeshData"/> (word 29, 0 without a hierarchy) and its node count | depth &lt;&lt; 24 (word 30).</item>
    /// <item><see cref="Instances"/>: <see cref="InstanceWords"/> words per instance slot: object-to-world and
    /// world-to-object rows (3 x 4 each), the mesh slot (<see cref="DeadMesh"/> for a free slot), the material set,
    /// the flags, the rendering layer mask and the custom data (4 floats).</item>
    /// </list>
    /// Shaders read all three buffers as <c>StructuredBuffer&lt;uint4&gt;</c> rows (128-bit loads; a raw load has no
    /// known alignment and can split into 32-bit loads). <see cref="MeshTable"/> and <see cref="Instances"/> are also
    /// raw for the upload kernels. <see cref="MeshData"/> is structured only (<see cref="CreatePool"/>): Unity gives a
    /// buffer with raw and structured targets a structured view of only (4 x size) mod 4 GiB bytes from a size of 1 GiB,
    /// so the records of the meshes after that point would read as 0.
    /// A change of a shadow-casting instance reports its old and new world bounds to <see cref="ChangeSink"/>. The
    /// default sink invalidates the Looga Shadows pages and level caches under those bounds.
    /// </remarks>
    public sealed partial class VgScene : IDisposable
    {
        /// <summary>
        /// The name of the material pass that writes virtual geometry pixels into the G-buffer (the resolve contract of
        /// <c>LoogaVgResolve.hlsl</c>). Every material of an instance needs it.
        /// </summary>
        public const string ResolvePassName = VgMaterials.ResolvePassName;

        /// <summary>
        /// The largest number of material bins (distinct materials of the live instances). The tile classification
        /// keeps one bit for each bin in group-shared memory.
        /// </summary>
        public const int MaximumMaterialBins = 256;

        /// <summary>
        /// The words of one material set in <see cref="MaterialBins"/>: one for each possible material slot, then the mask
        /// of the masked slots (<see cref="MaskedSlotsWord"/>).
        /// </summary>
        internal const int MaterialSetWords = VgMeshData.MaximumMaterials + 1;

        /// <summary>
        /// The word of a material set in <see cref="MaterialBins"/> that holds the mask of its masked slots (bit n = slot
        /// n). The selection sends a cluster of a masked instance to the masked lists only when one of its slots is masked.
        /// </summary>
        internal const int MaskedSlotsWord = VgMeshData.MaximumMaterials;

        /// <summary>The bin of an empty material slot in <see cref="MaterialBins"/>.</summary>
        internal const uint NoBin = 0xFFFFFFFFu;

        /// <summary>The words of one mesh table entry.</summary>
        internal const int MeshEntryWords = 32;

        /// <summary>
        /// The voxel cluster error in the mesh table entry of a mesh without voxel clusters. The coarser cut of the
        /// moving shadow casters then has no voxel limit (LoogaVgCull.compute, MeshErrorLimit).
        /// </summary>
        internal const float NoBrickError = 1e30f;

        /// <summary>
        /// The most node levels of a cluster hierarchy that the selection traverses (one dispatch for each level). A mesh
        /// with a deeper hierarchy gets none and keeps the cluster scan.
        /// </summary>
        internal const int MaximumHierarchyLevels = 24;

        /// <summary>The words of one child of a hierarchy node in the mesh pool (LoogaVgCull.compute).</summary>
        internal const int HierarchyChildWords = 16;

        // The last word of a hierarchy child that is a node (a leaf holds its cluster count there).
        private const uint HierarchyNodeMarker = 0xFFFFFFFFu;

        /// <summary>The words of one instance record.</summary>
        internal const int InstanceWords = 32;

        // The first word of the custom data (VgInstance.CustomData) in an instance record.
        private const int CustomDataWord = 28;

        /// <summary>The mesh slot of a free instance slot.</summary>
        internal const uint DeadMesh = 0xFFFFFFFFu;

        /// <summary>Instance flag: the instance casts shadows.</summary>
        internal const uint CastShadowsFlag = 1u;

        /// <summary>Instance flag: the matrix mirrors the mesh (negative determinant).</summary>
        internal const uint MirroredFlag = 2u;

        /// <summary>The flag of <see cref="VgInstance.ShadowBiasAlongLight"/>.</summary>
        internal const uint ShadowAlongLightFlag = 4u;

        /// <summary>Instance flag: the materials of the instance are masked (<see cref="IsMasked"/>).</summary>
        internal const uint MaskedFlag = 8u;

        /// <summary>Instance flag: a material of the instance draws both faces (<see cref="IsTwoSided"/>).</summary>
        internal const uint TwoSidedFlag = 16u;

        /// <summary>Instance flag: a material casts with the bias of URP ApplyShadowBias
        /// (<see cref="VgMaterials.UsesUrpShadowBias"/>).</summary>
        internal const uint UrpShadowBiasFlag = 32u;

        /// <summary>
        /// Instance flag: each masked material of the instance has a software alpha pass (VgView.TryGetBrickAlpha), so its
        /// small clusters take the software raster of the camera views with the alpha test of their material.
        /// </summary>
        internal const uint MaskedSoftwareFlag = 64u;

        /// <summary>
        /// Instance flag: the materials carry a Looga wind skeleton and the mesh has exact skeleton elements (VgWind): the
        /// position sites apply the bone palette of the instance (LoogaVgWind.hlsl).
        /// </summary>
        internal const uint WindFlag = 128u;

        /// <summary>
        /// Instance flag: a wind instance in the dynamic set of <see cref="VgWind"/> (it can move for a camera of this or
        /// the last frame). The shadow levels that must not cache moving casters draw it each frame and keep it out of
        /// their caches (VgWindCasters). Other wind instances are at rest and cache as static casters (as Unreal's World
        /// Position Offset disable distance).
        /// </summary>
        internal const uint WindDynamicFlag = 256u;

        /// <summary>
        /// Range and instance flag: a caster that moves between the cached and the dynamic shadow casters (the plant shadow
        /// fade, VgScene.UpdatePlantShadowFade; a wind range or instance that leaves the dynamic set, SetRangeWind and
        /// SetWindDynamic). Both the cached fills and the dynamic views draw it for a few frames, so it casts while the
        /// cached pages under it refill (VG_SHADOW_BOTH).
        /// </summary>
        internal const uint ShadowBothFlag = 512u;

        /// <summary>
        /// The name and "LightMode" tag of the pass of a masked material in the hardware visibility raster
        /// (<c>VgMaskedVisibilityVertex</c>, LoogaVgVisibility.hlsl). The pass clips the pixels that the material cuts away.
        /// </summary>
        public const string MaskedVisibilityPassName = VgMaterials.MaskedVisibilityPassName;

        /// <summary>
        /// The name and "LightMode" tag of the pass of a masked material in the Looga Shadows views
        /// (<c>VgMaskedShadowVertex</c>, LoogaVgVisibility.hlsl). It clips the same pixels as the visibility pass.
        /// </summary>
        public const string MaskedShadowPassName = VgMaterials.MaskedShadowPassName;

        /// <summary>
        /// Instance flag: every camera is past the view or shadow distance of the instance, so it is not in the shadow pages
        /// (<see cref="UpdateInstanceShadows"/>). The sun rays use the view distance itself.
        /// </summary>
        internal const uint ShadowFarFlag = 1024u;

        /// <summary>
        /// Instance flag: the shadow distance is shorter than the view distance (<see cref="VgInstance.ShadowDistance"/>). With
        /// <see cref="ShadowFarFlag"/>, the sun rays also leave the instance out.
        /// </summary>
        internal const uint ShadowDistanceFlag = 2048u;

        // Bits 16 to 20 of the flags hold the layer, and bits 21 to 31 the view distance of an instance (PackViewDistance). The
        // flags above use the bits below 16.
        private const int LayerShift = 16;
        private const int ClusterWords = VgCluster.Stride / 4;
        // The words of one 16-byte row of the structured buffer views.
        private const int RowWords = 4;
        // The rows of one instance record.
        private const int RowsPerInstance = InstanceWords / RowWords;
        // Words of a VgCluster record that the upload changes (VgCluster field order).
        private const int LodErrorWord = 15;
        private const int PositionStartWord = 24;
        private const int AttributeStartWord = 25;
        private const int TriangleStartWord = 27;
        private const int GroupWord = 31;
        private const int MinimumInstances = 256;
        // From this capacity on the instance buffer grows by a quarter and not to the double.
        private const int LargeInstanceCount = 1 << 18;
        private const int MinimumMeshWords = 1 << 16;
        private const int MinimumMeshSlots = 64;
        // A structured buffer view holds at most 2^27 rows (2 GB).
        private const int MaximumMeshWords = 1 << 29;
        // More reports than this in one flush report their union, so the shadow trackers get few large changes.
        private const int MaximumReportsPerFlush = 64;
        private const int GroupSize = 64;
        private const int MaximumGroups = 65535;
        // The record rows of one upload dispatch (a 2 MB buffer). A scene load uploads its instances in many batches, so no
        // buffer for all of them stays on the GPU.
        private const int UploadBatchWrites = 65536;
        // The staging words that stay after an upload (4 MB). A larger array of a scene load goes.
        private const int KeptUploadWords = 1 << 20;

        private static readonly int CopyStartId = Shader.PropertyToID("_VgCopyStart");
        private static readonly int CopyCountId = Shader.PropertyToID("_VgCopyCount");
        private static readonly int CopySourceRowsId = Shader.PropertyToID("_VgCopySourceRows");
        private static readonly int CopyTargetRowsId = Shader.PropertyToID("_VgCopyTargetRows");

        private static VgScene s_Default;

        // The scene keeps the mesh data only until the upload: the GPU pool holds it after that (a pool growth copies on
        // the GPU), so the caller can free its CPU copy.
        private sealed class MeshEntry
        {
            public VgMeshData Data;
            // The same data after the upload, for a reader on the CPU (VgScene.SunRays). Its owner keeps it in memory.
            public VgMeshData Source;
            public Hash128 Hash;
            public Bounds Bounds;
            public Vector4 Sphere;
            public int MaterialCount;
            // Set when the mesh gets its table entry.
            public int ClusterCount;
            public int Slot;
            public int Offset = -1;
            // The upload stopped with an error: the mesh never draws, and its instances do not wait for it.
            public bool Failed;
            public int Words;
            public int References;
            // The data has voxel bricks. Kept apart from Data, which the upload releases.
            public bool HasBricks;
            // VgMeshData.OpaqueLeafSlots, kept apart from Data for the same reason.
            public uint OpaqueLeafSlots;
            // The boxes of the materials for the nearest search (VgScene.Nearest), or null.
            public VgPartBoxes Boxes;
            // The part meshes of an assembly mesh (VgMeshData.Assembly), each acquired once by it, else null. A null
            // element is an empty part.
            public MeshEntry[] Parts;
            // The cluster hierarchy until the upload (null for an assembly mesh, a part mesh and a mesh whose hierarchy
            // is deeper than MaximumHierarchyLevels), and its depth (0 without a hierarchy).
            public VgClusterHierarchy Hierarchy;
            public int HierarchyDepth;
            // With PagedMeshData: the words of the resident range at Offset, and the offset and words of each page (of
            // each root page for a streamed mesh).
            public int ResidentWords;
            public int[] PageOffsets;
            public int[] PageWords;
            // Geometry streaming: the page layout before the upload, the decision (made once, before the upload), the
            // words that the upload allocates, and the streaming state after the upload.
            public VgPageLayout Layout;
            // The pages that stay resident outside the slots (VgPageStreamer.ResidentPages), until the upload.
            public bool[] ResidentPages;
            public bool? Stream;
            public bool StreamRefused;
            public int UploadWords;
            public VgPageStreamer.Mesh Streamed;
            // The first request stamp of a streamed mesh (VgScene.Streaming).
            public int StampOffset;
            // The mesh is a part of an assembly (parts stay resident).
            public bool IsPart;
        }

        private sealed class MaterialSet
        {
            public Material[] Materials;
            // The slots that draw opaque leaf geometry (VgMeshData.OpaqueLeafSlots).
            public uint OpaqueLeafSlots;
            // The material bin of each slot.
            public int[] Bins;
            public int References;
            // A slot has a masked material: the instances draw all their clusters with the masked passes.
            public bool Masked;
        }

        private readonly ComputeShader _shader;
        private readonly int _copyRowsKernel;
        // VgScatterRows: instance uploads and geometry streaming row writes.
        private readonly int _scatterRowsKernel = -1;
        private readonly CommandBuffer _commands = new() { name = "Looga Virtual Geometry Scene" };
        private readonly VgWind _wind = new();

        private readonly Dictionary<Hash128, MeshEntry> _meshesByHash = new();
        private readonly List<MeshEntry> _meshSlots = new();
        private readonly Stack<int> _freeMeshSlots = new();
        private readonly List<MeshEntry> _pendingMeshes = new();
        private readonly VgRangeAllocator _meshAllocator = new(0);

        private readonly Dictionary<string, int> _materialSetIndices = new();
        private readonly List<MaterialSet> _materialSets = new();
        private readonly Stack<int> _freeMaterialSets = new();
        // Material bins: one for each distinct material of the live material sets, and one more for a masked material in
        // an opaque leaf slot (VgMeshData.OpaqueLeafSlots: drawn opaque). The resolve draws each bin once.
        private readonly Dictionary<(Material, bool), int> _binIndices = new();
        private readonly List<Material> _bins = new();
        // The bin draws opaque leaf geometry (the second key part).
        private readonly List<bool> _binOpaqueLeaves = new();
        private readonly List<int> _binReferences = new();
        private readonly List<bool> _binMasked = new();
        // For an opaque bin: the live masked material sets that hold it. Such a bin also draws the masked lists.
        private readonly List<int> _binMaskedSets = new();
        private readonly List<bool> _binTwoSided = new();
        private readonly List<bool> _binUrpShadowBias = new();
        // The bin is masked and has a software alpha pass (VgView.TryGetBrickAlpha).
        private readonly List<bool> _binSoftwareAlpha = new();
        // The words of all meshes, resident and pending (the pool budget).
        private long _meshWordsTotal;
        private readonly Stack<int> _freeBins = new();
        // Material sets whose bin words the next flush uploads.
        private readonly List<int> _dirtySets = new();
        private readonly uint[] _setWords = new uint[MaterialSetWords];
        private readonly uint[] _lastRow = new uint[RowWords];
        private readonly List<Material> _newMaterials = new();
        private readonly List<Material> _newOpaqueLeaves = new();

        // CPU state of each instance slot.
        private VgWords _records = VgWords.Empty;
        // The mesh slot + 1 of each instance, 0 without a mesh (InstanceMesh).
        private readonly LoogaArray<int> _instanceMeshSlots = new("VG instance meshes");
        private readonly LoogaArray<int> _instanceMaterialSets = new("VG instance materials");
        private readonly LoogaArray<Bounds> _worldBounds = new("VG instance bounds");
        private readonly LoogaArray<bool> _uploadQueued = new("VG instance uploads");
        // The bounds and the shadow flag of each slot as the GPU has them. The change reports follow the GPU data.
        private readonly LoogaArray<Bounds> _gpuBounds = new("VG GPU bounds");
        private readonly LoogaArray<bool> _gpuCasts = new("VG GPU casters");
        // True when the GPU record of the slot is live (it has a mesh).
        private readonly LoogaArray<bool> _gpuLive = new("VG GPU live");
        private readonly LoogaList<int> _pendingUploads = new("VG pending uploads");
        private readonly Stack<int> _freeInstances = new();
        // The first reports of a flush, at most MaximumReportsPerFlush, and the union and count of all of them. A script
        // reload reports each instance: a list of all would grow the script heap by tens of megabytes for good.
        private readonly List<Bounds> _firstReports = new(MaximumReportsPerFlush);
        private Bounds _reportUnion;
        private int _reportCount;
        // The instances that joined the wind dynamic set: they leave only the levels that draw the moving casters
        // (MovingCasterTexel).
        private readonly List<Bounds> _windJoinReports = new();
        private int _instanceCapacity;

        private GraphicsBuffer _meshData;
        private GraphicsBuffer _meshTable;
        private GraphicsBuffer _instances;
        private GraphicsBuffer _materialBins;
        private GraphicsBuffer _uploads;
        private int _meshTableSlots;
        private VgWords _uploadWords = VgWords.Empty;
        private bool _disposed;

        /// <summary>Creates an empty scene.</summary>
        public VgScene()
        {
            _shader = Resources.Load<ComputeShader>("LoogaVgScene");
            if (_shader != null)
            {
                _copyRowsKernel = _shader.FindKernel("VgCopyRows");
                _scatterRowsKernel = _shader.FindKernel("VgScatterRows");
            }
            ChangeSink = ReportToShadows;
        }

        /// <summary>
        /// The shared scene of the application. It exists from the first use until the application quits or the
        /// scripts reload.
        /// </summary>
        public static VgScene Default
        {
            get
            {
                if (s_Default != null) return s_Default;

                s_Default = new VgScene();
                Application.quitting += DisposeDefault;
                AppDomain.CurrentDomain.DomainUnload += OnDomainUnload;
                return s_Default;
            }
        }

        /// <summary>
        /// True when virtual geometry draws the scene: the platform runs its shaders (compute shaders, not Direct3D 11) and
        /// <see cref="VgSafeMode"/> is off. Content checks it and draws as meshes without it.
        /// </summary>
        public bool IsSupported => ShadersSupported && !VgSafeMode.Active;

        /// <summary>True when the platform can run the scene shaders (compute shaders, not Direct3D 11).</summary>
        internal bool ShadersSupported => _shader != null && SystemInfo.supportsComputeShaders &&
            SystemInfo.graphicsDeviceType != UnityEngine.Rendering.GraphicsDeviceType.Direct3D11;

        /// <summary>
        /// Receives the world bounds of each change of a shadow-casting instance (old and new bounds). The default
        /// invalidates the Looga Shadows pages and level caches under the bounds.
        /// </summary>
        public Action<Bounds> ChangeSink { get; set; }

        /// <summary>The number of live instances.</summary>
        public int InstanceCount { get; private set; }

        /// <summary>The number of instance slots that a GPU pass must scan (the highest used slot plus one).</summary>
        public int InstanceHighWater { get; private set; }

        /// <summary>The number of resident meshes.</summary>
        public int MeshCount => _meshesByHash.Count;

        /// <summary>The number of mesh slots in <see cref="MeshTable"/>.</summary>
        internal int MeshSlotCount => _meshSlots.Count;

        /// <summary>The words of mesh data on the GPU, and the size of the pool.</summary>
        public int MeshWords => _meshAllocator.Used;

        /// <summary>The size of the mesh pool in words.</summary>
        public int MeshPoolWords => _meshAllocator.Capacity;

        /// <summary>
        /// The largest mesh data of all meshes (resident and waiting for their upload), in bytes. 0 = no budget (the
        /// pool grows up to its hard limit). An instance whose new mesh does not fit is refused: <see cref="Add"/>
        /// throws and the scene does not change.
        /// </summary>
        public long MeshPoolBudgetBytes { get; set; }

        /// <summary>The mesh data of all meshes, resident and waiting for their upload, in bytes.</summary>
        public long MeshBytes => _meshWordsTotal * 4L;

        /// <summary>
        /// The number of changed instances that wait for <see cref="Flush"/>. An instance whose mesh is not uploaded
        /// yet waits for the flush that uploads its mesh.
        /// </summary>
        public int PendingUploadCount => _pendingUploads.Count;

        /// <summary>The number of new meshes that wait for <see cref="Flush"/>.</summary>
        public int PendingMeshCount => _pendingMeshes.Count;

        /// <summary>
        /// The mesh data that the flushes of one rendered frame upload at most, in bytes (default 8 MB). A frame always
        /// uploads at least one mesh. A large load (a scene with many meshes) spreads over frames: the graphics driver
        /// copies uploads through a ring buffer of limited size, and a very large upload in a frame can overflow it.
        /// The editor can flush several times in one frame (one flush for each render context), so the flushes of a
        /// frame share the budget; other systems upload in the same frame, so the default stays small. When the frame
        /// count stands still (edit mode), the budget starts again after 50 ms. An instance starts to draw in the
        /// flush that uploads its mesh.
        /// </summary>
        public int MeshUploadBytesPerFrame { get; set; } = 8 << 20;

        /// <summary>
        /// True (the default): each mesh uploads as <see cref="VgPageLayout"/> pages, the base of geometry streaming
        /// (stage S2: all pages resident). The cluster records point into their pages, so the shaders read the same
        /// words. False: each mesh uploads as one range (the layout before stage S2), for comparisons. Applies to the
        /// meshes that upload after a change.
        /// </summary>
        public static bool PagedMeshData { get; set; } = true;

        // The frame of the upload budget (Time.renderedFrameCount; tests give their own frames).
        internal Func<int> UploadFrame = () => Time.renderedFrameCount;

        // A frame count that stands still frees the upload budget after this real time (tests make it long).
        internal double UploadBudgetSeconds = 0.05;
        private int _uploadFrame = int.MinValue;
        private double _uploadTime;
        private long _uploadFrameWords;

        /// <summary>The number of instance records that the last flush uploaded.</summary>
        public int LastFlushUploads { get; private set; }

        /// <summary>The number of meshes that the last flush uploaded.</summary>
        public int LastFlushMeshes { get; private set; }

        /// <summary>The number of bounds that the last flush reported to <see cref="ChangeSink"/>.</summary>
        public int LastFlushReports { get; private set; }

        /// <summary>The material sets of the instances. An instance record holds the index.</summary>
        public int MaterialSetCount => _materialSets.Count;

        /// <summary>The number of material bins in use (distinct materials of the live instances).</summary>
        public int MaterialBinCount => _binIndices.Count;

        /// <summary>The number of material bin slots (the highest used bin plus one). Free slots have no material.</summary>
        public int MaterialBinSlots => _bins.Count;

        /// <summary>
        /// The number of material bins that draw the masked lists: the bins of masked materials, and the bins of opaque
        /// materials in an instance with a masked material. The renderers draw each of them separately.
        /// </summary>
        public int MaskedBinCount { get; private set; }

        /// <summary>
        /// The number of resident meshes with voxel bricks (<see cref="VgMeshData.HasBricks"/>). The views make their brick
        /// lists only while it is above 0.
        /// </summary>
        public int BrickMeshCount { get; private set; }

        /// <summary>
        /// The number of meshes with an assembly (<see cref="VgMeshData.Assembly"/>). The views run the part pass only while
        /// it is above 0.
        /// </summary>
        public int AssemblyMeshCount { get; private set; }

        /// <summary>
        /// The node levels of the deepest cluster hierarchy of the resident meshes (0 when no mesh has one): the level
        /// dispatches of the hierarchy traversal (LoogaVgCull.compute VgSelectNodes).
        /// </summary>
        internal int HierarchyLevels
        {
            get
            {
                for (int depth = MaximumHierarchyLevels; depth > 0; depth--)
                {
                    if (_hierarchyDepths[depth] > 0) return depth;
                }
                return 0;
            }
        }

        /// <summary>
        /// The number of resident meshes without a cluster hierarchy (assembly meshes, part meshes, empty or very deep
        /// meshes). The hierarchy traversal runs the span pass of their scan only while it is above 0.
        /// </summary>
        internal int ScanMeshCount { get; private set; }

        /// <summary>The time of all cluster hierarchy builds of this scene in milliseconds (upload cost).</summary>
        internal double HierarchyBuildMilliseconds { get; private set; }

        // The resident meshes with a cluster hierarchy of each depth.
        private readonly int[] _hierarchyDepths = new int[MaximumHierarchyLevels + 1];

        /// <summary>
        /// The words of the card record of an assembly card (LoogaVgData.hlsl VgLoadCard): 21 rows of four words.
        /// </summary>
        internal const int CardRecordWords = 21 * RowWords;

        /// <summary>
        /// The mode bit in word 1 of an instance record of a rigid assembly (LoogaVgData.hlsl VG_CARD_RIGID): the part
        /// keeps its own vertex channels, and the record holds the instance constants.
        /// </summary>
        internal const uint RigidRecordBit = 0x80000000u;

        /// <summary>The first row of the UV constants in an instance record of a rigid assembly.</summary>
        internal const int RigidConstantRow = 5;

        /// <summary>
        /// The words of each record of an assembly: a card record, or an instance record of a rigid assembly (5 rows, and
        /// one row for each UV constant of the part with the most UV constants).
        /// </summary>
        internal static int RecordWords(VgAssemblyData assembly)
        {
            if (!assembly.IsRigid) return CardRecordWords;

            int most = 0;
            foreach (int constants in assembly.PartConstants)
            {
                int channels = 0;
                for (int channel = 0; channel < VgMeshSource.UvChannels; channel++)
                {
                    if ((constants & (2 << channel)) != 0) channels++;
                }
                most = Math.Max(most, channels);
            }
            return (RigidConstantRow + most) * RowWords;
        }

        /// <summary>
        /// The material property that switches a shader with masked passes between masked (1) and opaque (0). A shader
        /// without the property is always masked. A shader can name another float property (for example its alpha clip
        /// switch) with the SubShader tag <see cref="MaskedPropertyTag"/>.
        /// </summary>
        public const string MaskedPropertyName = VgMaterials.MaskedPropertyName;

        /// <summary>
        /// The SubShader tag that names the masked switch property in place of <see cref="MaskedPropertyName"/>.
        /// </summary>
        public const string MaskedPropertyTag = VgMaterials.MaskedPropertyTag;

        /// <summary>
        /// The material property of the render face (as URP Lit): <see cref="CullMode.Off"/> draws both faces
        /// (<see cref="IsTwoSided"/>).
        /// </summary>
        public const string CullPropertyName = "_Cull";

        /// <summary>
        /// True when virtual geometry clips a material in its rasters (as Unreal masked materials): the shader has the
        /// passes <see cref="MaskedVisibilityPassName"/> and <see cref="MaskedShadowPassName"/>, the material sets its
        /// masked switch (<see cref="MaskedPropertyName"/> or the property of <see cref="MaskedPropertyTag"/>, when the
        /// shader has it) and has not disabled the visibility pass (<c>Material.SetShaderPassEnabled</c>). The clusters of
        /// a masked instance always take the hardware raster. The scene reads the state when the material gets its bin.
        /// </summary>
        public static bool IsMasked(Material material)
        {
            return VgMaterials.IsMasked(material);
        }

        /// <summary>
        /// True when a material draws both faces: its <see cref="CullPropertyName"/> is <see cref="CullMode.Off"/>. The
        /// rasters of a two-sided instance keep the triangles that face away from the view, and the resolve tells the
        /// faces apart (VgResolveFrontFace, LoogaVgResolve.hlsl). The flag is for the whole instance: with one two-sided
        /// material, all its materials show both faces. The scene reads the state when the material gets its bin.
        /// </summary>
        public static bool IsTwoSided(Material material)
        {
            return material != null && material.HasFloat(CullPropertyName) &&
                Mathf.RoundToInt(material.GetFloat(CullPropertyName)) == (int)CullMode.Off;
        }

        /// <summary>
        /// True when the triangles of a bin need the alpha test of its material. False for a bin of opaque leaves, for a bin
        /// without masked material and for a free bin.
        /// </summary>
        internal bool IsCutOutBin(int bin)
        {
            return bin >= 0 && bin < _binMasked.Count && _bins[bin] != null && _binMasked[bin];
        }

        /// <summary>
        /// True when the masked draws need a bin: its material is masked, or a masked instance uses it (the masked list holds
        /// whole clusters, also their triangles of other materials). False for a free bin.
        /// </summary>
        internal bool IsMaskedBin(int bin)
        {
            return bin >= 0 && bin < _binMasked.Count && _bins[bin] != null && (_binMasked[bin] || _binMaskedSets[bin] > 0);
        }

        /// <summary>The mesh data of all meshes. Null before the first flush.</summary>
        internal GraphicsBuffer MeshData => _meshData;

        /// <summary>The mesh table. Null before the first flush.</summary>
        internal GraphicsBuffer MeshTable => _meshTable;

        /// <summary>The instance records. Null before the first flush.</summary>
        internal GraphicsBuffer Instances => _instances;

        /// <summary>
        /// The material bin of each material slot: <see cref="MaterialSetWords"/> words for each material set (the
        /// material set index of an instance record), <see cref="NoBin"/> for an empty slot, and the mask of the masked
        /// slots. Null before the first flush.
        /// </summary>
        internal GraphicsBuffer MaterialBins => _materialBins;

        /// <summary>The skeleton wind of the wind instances (bone palette).</summary>
        internal VgWind Wind => _wind;

        #region Instances
        /// <summary>Adds an instance and returns its handle. The data reaches the GPU in the next flush.</summary>
        public int Add(in VgInstance instance)
        {
            if (instance.Mesh == null) throw new ArgumentNullException(nameof(instance), "The instance needs a mesh.");
            if (instance.Materials == null || instance.Materials.Length < instance.Mesh.MaterialCount)
            {
                throw new ArgumentException("The instance needs one material for each material slot of its mesh.");
            }
            CheckMaterials(instance.Materials, instance.Mesh.MaterialCount, instance.Mesh.OpaqueLeafSlots);
            CheckMeshData(instance.Mesh);
            VgClusterHierarchy hierarchy = NewMeshHierarchy(instance.Mesh);
            CheckMeshBudget(instance.Mesh, hierarchy);

            if (_freeInstances.Count == 0 && InstanceHighWater >= RangeSlotBase)
            {
                throw new InvalidOperationException("Virtual geometry has no free instance slots (16 M).");
            }
            int handle = _freeInstances.Count > 0 ? _freeInstances.Pop() : InstanceHighWater++;
            if (handle >= _instanceCapacity)
            {
                GrowInstances(NextCapacity(_instanceCapacity));
            }
            MeshEntry mesh = AcquireMesh(instance.Mesh, hierarchy);
            _instanceMeshSlots[handle] = mesh.Slot + 1;
            _instanceMaterialSets[handle] = AcquireMaterialSet(instance.Materials, instance.Mesh.OpaqueLeafSlots);
            uint flags = (instance.CastShadows ? CastShadowsFlag : 0u) |
                (instance.ShadowBiasAlongLight ? ShadowAlongLightFlag : 0u) |
                MaterialSetFlags(_instanceMaterialSets[handle]) |
                (_wind.Track(handle, instance.Mesh, instance.Materials) ? WindFlag : 0u) |
                (uint)Mathf.Clamp(instance.Layer, 0, 31) << LayerShift |
                PackViewDistance(instance.ViewDistance);
            _shadowDistances[handle] = instance.ShadowDistance;
            flags |= ShadowDistanceBit(instance.ShadowDistance, flags);
            int record = handle * InstanceWords;
            _records[record + 24] = (uint)mesh.Slot;
            _records[record + 25] = (uint)_instanceMaterialSets[handle];
            _records[record + 26] = flags;
            _records[record + 27] = instance.RenderingLayerMask;
            WriteCustomData(record, instance.CustomData);
            WriteTransform(handle, instance.LocalToWorld);
            InstanceCount++;
            return handle;
        }

        /// <summary>
        /// Adds one instance of each part for each row. The result is the same as one Add call for each instance, in the
        /// order of the handles, but a large batch is many times faster. An exception leaves no instance of the call.
        /// </summary>
        /// <param name="parts">The instances of a row. The method ignores LocalToWorld and CustomData.</param>
        /// <param name="transforms">The transforms of the parts of each row, row after row.</param>
        /// <param name="customData">The custom data of each row.</param>
        /// <param name="handles">Receives the handles in the order of the transforms.</param>
        public void Add(ReadOnlySpan<VgInstance> parts, Matrix4x4[] transforms, Vector4[] customData, int[] handles)
        {
            int count = transforms.Length;
            if (count == 0) return;
            if (count - _freeInstances.Count > RangeSlotBase - InstanceHighWater)
            {
                throw new InvalidOperationException("Virtual geometry has no free instance slots (16 M).");
            }

            // The first row makes the checks and gets the mesh, the materials and the flags. The other rows copy them.
            AddFirstRow(parts, transforms, customData, handles);
            int row = parts.Length;
            int capacity = _instanceCapacity;
            for (int index = row; index < count; index++)
            {
                handles[index] = _freeInstances.Count > 0 ? _freeInstances.Pop() : InstanceHighWater++;
                while (handles[index] >= capacity) capacity = NextCapacity(capacity);
            }
            if (capacity > _instanceCapacity) GrowInstances(capacity);

            const int block = 2048;
            Parallel.For(0, (count - row + block - 1) / block, part =>
            {
                int end = Math.Min(count, row + (part + 1) * block);
                for (int index = row + part * block; index < end; index++)
                {
                    int like = handles[index % row];
                    int record = handles[index] * InstanceWords;
                    _records.AsSpan(like * InstanceWords + 24, 4).CopyTo(_records.AsSpan(record + 24, 4));
                    _records[record + 26] &= ~(MirroredFlag | ShadowFarFlag);
                    _shadowDistances[handles[index]] = _shadowDistances[like];
                    WriteCustomData(record, customData[index / row]);
                    WriteTransformRecord(handles[index], transforms[index], InstanceMesh(like).Bounds);
                }
            });
            for (int index = row; index < count; index++)
            {
                int handle = handles[index];
                int like = handles[index % row];
                _instanceMeshSlots[handle] = _instanceMeshSlots[like];
                InstanceMesh(handle).References++;
                _instanceMaterialSets[handle] = _instanceMaterialSets[like];
                _materialSets[_instanceMaterialSets[handle]].References++;
                _wind.TrackAs(handle, like);
                PlaceTransform(handle);
            }
            InstanceCount += count - row;
        }

        private void AddFirstRow(ReadOnlySpan<VgInstance> parts, Matrix4x4[] transforms, Vector4[] customData,
            int[] handles)
        {
            int added = 0;
            try
            {
                for (; added < parts.Length; added++)
                {
                    VgInstance instance = parts[added];
                    instance.LocalToWorld = transforms[added];
                    instance.CustomData = customData[0];
                    handles[added] = Add(instance);
                }
            }
            catch
            {
                while (added > 0) Remove(handles[--added]);
                throw;
            }
        }

        // Large scenes grow by a quarter: a doubled buffer can stay half empty (64 MB for 500,000 instances).
        private static int NextCapacity(int capacity)
        {
            int growth = capacity < LargeInstanceCount ? capacity : capacity / 4;
            return Math.Max(MinimumInstances, (capacity + growth + 1023) / 1024 * 1024);
        }

        /// <summary>Moves an instance. The change marks the shadow pages under its old and new bounds.</summary>
        public void SetTransform(int handle, Matrix4x4 localToWorld)
        {
            CheckLive(handle);
            WriteTransform(handle, localToWorld);
        }

        /// <summary>
        /// Gives an instance other materials, one for each material slot of its mesh. The change marks the shadow pages
        /// under the instance only when it changes the masked state: the opaque shadow passes do not read the materials.
        /// mesh: the mesh of the instance. Only a wind material on a mesh that no wind instance uses needs it, because the
        /// scene releases the mesh data after the upload. Without it, such an instance keeps the rest pose.
        /// </summary>
        public void SetMaterials(int handle, Material[] materials, VgMeshData mesh = null)
        {
            CheckLive(handle);
            MeshEntry entry = InstanceMesh(handle);
            int slots = entry.MaterialCount;
            if (materials == null || materials.Length < slots)
            {
                throw new ArgumentException("The instance needs one material for each material slot of its mesh.");
            }
            if (mesh != null && mesh.SourceHash != entry.Hash)
            {
                throw new ArgumentException("The mesh is not the mesh of the instance.", nameof(mesh));
            }
            uint opaqueLeafSlots = entry.OpaqueLeafSlots;
            CheckMaterials(materials, slots, opaqueLeafSlots);

            int previous = _instanceMaterialSets[handle];
            _instanceMaterialSets[handle] = AcquireMaterialSet(materials, opaqueLeafSlots);
            ReleaseMaterialSet(previous);
            int record = handle * InstanceWords;
            _records[record + 25] = (uint)_instanceMaterialSets[handle];
            uint flags = _records[record + 26] &
                ~(MaskedFlag | TwoSidedFlag | UrpShadowBiasFlag | MaskedSoftwareFlag | WindFlag | WindDynamicFlag);
            flags |= MaterialSetFlags(_instanceMaterialSets[handle]);
            flags |= _wind.Track(handle, entry.Data ?? _wind.FindData(entry.Hash) ?? mesh, materials) ? WindFlag : 0u;
            if (flags != _records[record + 26] && (flags & CastShadowsFlag) != 0)
            {
                // The shadow shape of the instance changes (clipped or not, one or both faces).
                AddReport(_worldBounds[handle]);
            }
            _records[record + 26] = flags;
            MarkChunk(_chunkPlaces[handle] / ChunkSlots);
            QueueUpload(handle);
        }

        /// <summary>
        /// Moves a wind instance into or out of the dynamic set (<see cref="WindDynamicFlag"/>). A shadow-casting instance
        /// reports its world bounds, grown by growth (world meters), so the cached shadow pages under it refill: with it
        /// at rest when it leaves the set, without it when it joins (no stale pose and no missing shadow). An instance
        /// that leaves stays in the dynamic views for <see cref="WindLeaveFrames"/> frames (<see cref="ShadowBothFlag"/>):
        /// the cached pages take it only in a later frame, and without this overlap it cast no shadow for one frame.
        /// </summary>
        internal void SetWindDynamic(int handle, bool dynamic, float growth, long frame)
        {
            if (!IsLive(handle)) return;

            int record = handle * InstanceWords;
            uint flags = _records[record + 26];
            uint next = dynamic ? (flags | WindDynamicFlag) & ~ShadowBothFlag : flags & ~WindDynamicFlag;
            if (next == flags) return;

            bool casts = (next & CastShadowsFlag) != 0;
            if (!dynamic && casts)
            {
                next |= ShadowBothFlag;
                _windLeavingInstances[handle] = frame;
            }
            if ((next & (WindDynamicFlag | ShadowBothFlag)) != 0) _windCandidates.Add(handle);
            _windCandidatesDirty = true;
            _records[record + 26] = next;
            QueueUpload(handle);
            if (!casts) return;

            Bounds bounds = _worldBounds[handle];
            bounds.Expand(2f * Mathf.Max(growth, 0f));
            bool limited = dynamic && VgCameraRenderer.ShadowRingRedraws && !float.IsPositiveInfinity(MovingCasterTexel);
            if (limited)
            {
                _windJoinReports.Add(bounds);
            }
            else
            {
                AddReport(bounds);
            }
        }

        /// <summary>
        /// The frames that a wind instance or range that left the dynamic set stays in the dynamic views as well
        /// (<see cref="ShadowBothFlag"/>). The cached pages under it refill in the next frame; the rest is reserve.
        /// </summary>
        internal const int WindLeaveFrames = 8;

        // The wind instances and ranges that left the dynamic set, with the frame they left (SetWindDynamic, SetRangeWind).
        private readonly Dictionary<int, long> _windLeavingInstances = new();
        private readonly List<int> _windLeftInstances = new();

        /// <summary>
        /// Ends the overlap of the wind instances and ranges that left the dynamic set <see cref="WindLeaveFrames"/> or
        /// more frames ago. VgWind calls it in each update.
        /// </summary>
        internal void StepWindLeaves(long frame)
        {
            _windLeftInstances.Clear();
            foreach (KeyValuePair<int, long> pair in _windLeavingInstances)
            {
                if (frame - pair.Value >= WindLeaveFrames) _windLeftInstances.Add(pair.Key);
            }
            foreach (int handle in _windLeftInstances)
            {
                _windLeavingInstances.Remove(handle);
                if (!IsLive(handle)) continue;

                int record = handle * InstanceWords;
                uint flags = _records[record + 26];
                if ((flags & ShadowBothFlag) == 0) continue;

                _records[record + 26] = flags & ~ShadowBothFlag;
                QueueUpload(handle);
                _windCandidatesDirty = true;
            }
            StepRangeWindLeaves(frame);
        }

        // The instances that the dynamic wind views can take (WindDynamicFlag or ShadowBothFlag; only SetWindDynamic sets
        // them), so these views cull a short list instead of all instances (VgView.RecordMain). An instance stays in the
        // set until its flags are clear: an extra entry costs one thread, the cull tests the flags.
        private readonly HashSet<int> _windCandidates = new();
        private readonly List<int> _windCandidatesGone = new();
        private bool _windCandidatesDirty = true;
        private int[] _windCandidateArray = Array.Empty<int>();
        private GraphicsBuffer _windCandidateBuffer;

        /// <summary>The number of instances in <see cref="WindCandidates"/>.</summary>
        internal int WindCandidateCount { get; private set; }

        /// <summary>
        /// The instance slots that a dynamic wind view culls (one uint each, <see cref="WindCandidateCount"/> of them),
        /// uploaded when the set changed.
        /// </summary>
        internal GraphicsBuffer WindCandidates
        {
            get
            {
                if (_windCandidatesDirty) UploadWindCandidates();
                return _windCandidateBuffer;
            }
        }

        private void UploadWindCandidates()
        {
            _windCandidatesDirty = false;
            _windCandidatesGone.Clear();
            foreach (int handle in _windCandidates)
            {
                if (!IsLive(handle) || (_records[handle * InstanceWords + 26] & (WindDynamicFlag | ShadowBothFlag)) == 0)
                {
                    _windCandidatesGone.Add(handle);
                }
            }
            foreach (int handle in _windCandidatesGone) _windCandidates.Remove(handle);

            WindCandidateCount = _windCandidates.Count;
            int capacity = Math.Max(64, Mathf.NextPowerOfTwo(WindCandidateCount));
            if (_windCandidateArray.Length < capacity) _windCandidateArray = new int[capacity];
            _windCandidates.CopyTo(_windCandidateArray);
            if (_windCandidateBuffer == null || _windCandidateBuffer.count < capacity)
            {
                _windCandidateBuffer?.Release();
                _windCandidateBuffer = new GraphicsBuffer(GraphicsBuffer.Target.Raw, capacity, 4)
                {
                    name = "Looga VG Wind Candidates"
                };
            }
            _windCandidateBuffer.SetData(_windCandidateArray, 0, 0, WindCandidateCount);
        }

        /// <summary>
        /// Gives an instance other custom data (<see cref="VgInstance.CustomData"/>). The change does not mark shadow
        /// pages: the shadow passes do not read the custom data.
        /// </summary>
        public void SetCustomData(int handle, Vector4 customData)
        {
            CheckLive(handle);
            WriteCustomData(handle * InstanceWords, customData);
            QueueUpload(handle);
        }

        /// <summary>The custom data of a live instance.</summary>
        public Vector4 GetCustomData(int handle)
        {
            CheckLive(handle);
            int word = handle * InstanceWords + CustomDataWord;
            return new Vector4(BitsFloat(_records[word]), BitsFloat(_records[word + 1]), BitsFloat(_records[word + 2]),
                BitsFloat(_records[word + 3]));
        }

        /// <summary>
        /// True when the mesh data of a live instance is in the GPU pool. The instance record uploads in the same flush,
        /// so the instance draws from that flush. Mesh data uploads over frames (<see cref="MeshUploadBytesPerFrame"/>).
        /// </summary>
        public bool IsMeshResident(int handle)
        {
            CheckLive(handle);
            return InstanceMesh(handle).Offset >= 0;
        }

        /// <summary>Removes an instance. Its mesh leaves the pool when no other instance uses it.</summary>
        public void Remove(int handle)
        {
            if (!IsLive(handle)) return;

            GeometryVersion++;
            _wind.Untrack(handle);
            if (_windCandidates.Remove(handle)) _windCandidatesDirty = true;
            RemoveFromChunk(handle);
            ReleaseInstanceProperties(handle);
            ReleaseMesh(InstanceMesh(handle));
            ReleaseMaterialSet(_instanceMaterialSets[handle]);
            _instanceMeshSlots[handle] = 0;
            int record = handle * InstanceWords;
            _records.AsSpan(record, InstanceWords).Clear();
            _records[record + 24] = DeadMesh;
            _worldBounds[handle] = default;
            QueueUpload(handle);
            _freeInstances.Push(handle);
            InstanceCount--;
        }

        /// <summary>True when the handle is a live instance.</summary>
        public bool IsLive(int handle)
        {
            return handle >= 0 && handle < InstanceHighWater && _instanceMeshSlots[handle] != 0;
        }

        /// <summary>The world bounds of a live instance.</summary>
        public Bounds GetWorldBounds(int handle)
        {
            CheckLive(handle);
            return _worldBounds[handle];
        }

        /// <summary>The materials of a material set.</summary>
        internal Material[] GetMaterialSet(int index)
        {
            return _materialSets[index]?.Materials;
        }

        /// <summary>The material of a bin slot, or null for a free slot.</summary>
        internal Material GetMaterialBin(int bin)
        {
            return _bins[bin];
        }

        /// <summary>The CPU copy of an instance record (<see cref="InstanceWords"/> words).</summary>
        internal ReadOnlySpan<uint> GetRecord(int handle)
        {
            return _records.AsSpan(handle * InstanceWords, InstanceWords);
        }

        /// <summary>The mesh slot of the resident copy of a mesh, or -1 when no instance uses the mesh.</summary>
        internal int GetMeshSlot(VgMeshData data)
        {
            return data != null && _meshesByHash.TryGetValue(data.SourceHash, out MeshEntry entry) ? entry.Slot : -1;
        }

        /// <summary>The first word of the resident copy of a mesh in <see cref="MeshData"/>, or -1.</summary>
        internal int GetMeshOffset(VgMeshData data)
        {
            return data != null && _meshesByHash.TryGetValue(data.SourceHash, out MeshEntry entry) ? entry.Offset : -1;
        }

        // The mesh of an instance slot, or null for a free slot.
        private MeshEntry InstanceMesh(int handle)
        {
            int slot = _instanceMeshSlots[handle];
            return slot > 0 ? _meshSlots[slot - 1] : null;
        }

        private void CheckLive(int handle)
        {
            if (!IsLive(handle)) throw new ArgumentException("The instance handle is not live.", nameof(handle));
        }

        private void WriteCustomData(int record, Vector4 customData)
        {
            for (int component = 0; component < 4; component++)
            {
                _records[record + CustomDataWord + component] = FloatBits(customData[component]);
            }
        }

        private void WriteTransform(int handle, Matrix4x4 localToWorld)
        {
            WriteTransformRecord(handle, localToWorld, InstanceMesh(handle).Bounds);
            PlaceTransform(handle);
        }

        // Writes only the places of this instance, so several threads can write different instances.
        private void WriteTransformRecord(int handle, Matrix4x4 localToWorld, Bounds meshBounds)
        {
            int record = handle * InstanceWords;
            WriteRows(record, localToWorld);
            WriteRows(record + 12, localToWorld.inverse);
            uint flags = _records[record + 26] & ~MirroredFlag;
            _records[record + 26] = flags | (localToWorld.determinant < 0f ? MirroredFlag : 0u);
            _worldBounds[handle] = TransformBounds(meshBounds, localToWorld);
        }

        private void WriteRows(int word, in Matrix4x4 matrix)
        {
            _records[word] = FloatBits(matrix.m00);
            _records[word + 1] = FloatBits(matrix.m01);
            _records[word + 2] = FloatBits(matrix.m02);
            _records[word + 3] = FloatBits(matrix.m03);
            _records[word + 4] = FloatBits(matrix.m10);
            _records[word + 5] = FloatBits(matrix.m11);
            _records[word + 6] = FloatBits(matrix.m12);
            _records[word + 7] = FloatBits(matrix.m13);
            _records[word + 8] = FloatBits(matrix.m20);
            _records[word + 9] = FloatBits(matrix.m21);
            _records[word + 10] = FloatBits(matrix.m22);
            _records[word + 11] = FloatBits(matrix.m23);
        }

        // Gives the instance its place for its new transform and queues the upload.
        private void PlaceTransform(int handle)
        {
            GeometryVersion++;
            _wind.Moved(handle);
            PlaceInChunk(handle);
            QueueUpload(handle);
        }

        private void QueueUpload(int handle)
        {
            if (_uploadQueued[handle]) return;

            _uploadQueued[handle] = true;
            _pendingUploads.Add(handle);
        }

        private void GrowInstances(int capacity)
        {
            VgWords records = _records;
            _records = new VgWords(capacity * InstanceWords);
            records.AsSpan().CopyTo(_records.AsSpan());
            records.Dispose();
            _instanceMeshSlots.Resize(capacity);
            _instanceMaterialSets.Resize(capacity);
            _worldBounds.Resize(capacity);
            _shadowDistances.Resize(capacity);
            _uploadQueued.Resize(capacity);
            _gpuBounds.Resize(capacity);
            _gpuCasts.Resize(capacity);
            _gpuLive.Resize(capacity);
            GrowChunkPlaces(capacity);
            for (int slot = _instanceCapacity; slot < capacity; slot++)
            {
                _records[slot * InstanceWords + 24] = DeadMesh;
            }
            _instanceCapacity = capacity;
        }

        // The box around a transformed box (Arvo): the extents follow the absolute matrix.
        private static Bounds TransformBounds(Bounds bounds, Matrix4x4 matrix)
        {
            Vector3 center = matrix.MultiplyPoint3x4(bounds.center);
            Vector3 extents = bounds.extents;
            var worldExtents = new Vector3(
                Mathf.Abs(matrix.m00) * extents.x + Mathf.Abs(matrix.m01) * extents.y + Mathf.Abs(matrix.m02) * extents.z,
                Mathf.Abs(matrix.m10) * extents.x + Mathf.Abs(matrix.m11) * extents.y + Mathf.Abs(matrix.m12) * extents.z,
                Mathf.Abs(matrix.m20) * extents.x + Mathf.Abs(matrix.m21) * extents.y + Mathf.Abs(matrix.m22) * extents.z);
            return new Bounds(center, worldExtents * 2f);
        }
        #endregion

        #region Meshes
        // Whole cluster records: every range starts at a multiple of 32 words (the pool sizes are too).
        private static int MeshWordsOf(VgMeshData data, VgClusterHierarchy hierarchy)
        {
            int words = data.Clusters.Length * ClusterWords + RowAligned(data.Positions.Length) +
                RowAligned(data.Attributes.Length) + RowAligned(data.AttributeRanges.Length) +
                RowAligned(data.Triangles.Length) +
                (data.Assembly != null ? data.Assembly.CardCount * RecordWords(data.Assembly) : 0) +
                (hierarchy != null ? RowAligned(HierarchyWordCount(hierarchy)) : 0);
            return Math.Max(ClusterWords, (words + ClusterWords - 1) / ClusterWords * ClusterWords);
        }

        // A new mesh must fit the pool budget. Checked before any state changes.
        private void CheckMeshBudget(VgMeshData data, VgClusterHierarchy hierarchy)
        {
            if (MeshPoolBudgetBytes <= 0 || _meshesByHash.ContainsKey(data.SourceHash)) return;

            long words = MeshWordsOf(data, hierarchy);
            if ((_meshWordsTotal + words) * 4L <= MeshPoolBudgetBytes) return;

            throw new InvalidOperationException($"The virtual geometry mesh pool budget " +
                $"({MeshPoolBudgetBytes / 1048576.0:F1} MB) is full: {MeshBytes / 1048576.0:F1} MB of meshes, and the " +
                $"new mesh needs {words * 4L / 1048576.0:F1} MB. Remove instances or raise MeshPoolBudgetBytes.");
        }

        // Data from any source is checked once before its first upload (VgMeshSerializer checks file data).
        private void CheckMeshData(VgMeshData data)
        {
            if (_meshesByHash.ContainsKey(data.SourceHash)) return;

            string damage = data.FindDamage();
            if (damage != null)
            {
                throw new ArgumentException($"The virtual geometry mesh cannot draw: {damage}.", nameof(data));
            }
        }

        // The cluster hierarchy of a mesh that is not resident yet (as the Unreal Nanite hierarchy, built from the cluster
        // records: VgClusterHierarchy), or null: an assembly mesh keeps the cluster scan (its card references select parts),
        // and so does a hierarchy deeper than the level dispatches.
        private VgClusterHierarchy NewMeshHierarchy(VgMeshData data)
        {
            if (_meshesByHash.ContainsKey(data.SourceHash) || data.Assembly != null || data.Clusters.Length == 0)
            {
                return null;
            }

            long start = System.Diagnostics.Stopwatch.GetTimestamp();
            VgClusterHierarchy hierarchy = data.TakeHierarchy() ?? VgClusterHierarchy.Build(data.Clusters);
            HierarchyBuildMilliseconds += (System.Diagnostics.Stopwatch.GetTimestamp() - start) * 1000.0 /
                System.Diagnostics.Stopwatch.Frequency;
            return hierarchy.Depth <= MaximumHierarchyLevels ? hierarchy : null;
        }

        // hierarchy: the cluster hierarchy of a new mesh (NewMeshHierarchy), not used for a resident mesh.
        private MeshEntry AcquireMesh(VgMeshData data, VgClusterHierarchy hierarchy)
        {
            if (!_meshesByHash.TryGetValue(data.SourceHash, out MeshEntry entry))
            {
                // The parts first: they are pending before the assembly, so the upload order places them first.
                MeshEntry[] parts = AcquireParts(data.Assembly);
                entry = new MeshEntry
                {
                    Data = data,
                    Source = data,
                    Hash = data.SourceHash,
                    Bounds = data.Bounds,
                    Sphere = data.Sphere,
                    MaterialCount = data.MaterialCount,
                    Words = MeshWordsOf(data, hierarchy),
                    HasBricks = data.HasBricks,
                    OpaqueLeafSlots = data.OpaqueLeafSlots,
                    Boxes = VgPartBoxes.Create(data),
                    Parts = parts,
                    Hierarchy = hierarchy,
                    HierarchyDepth = hierarchy?.Depth ?? 0
                };
                if (parts != null) AssemblyMeshCount++;
                if (entry.HierarchyDepth > 0)
                {
                    _hierarchyDepths[entry.HierarchyDepth]++;
                }
                else
                {
                    ScanMeshCount++;
                }
                _meshWordsTotal += entry.Words;
                entry.Slot = _freeMeshSlots.Count > 0 ? _freeMeshSlots.Pop() : _meshSlots.Count;
                if (entry.Slot == _meshSlots.Count)
                {
                    _meshSlots.Add(entry);
                }
                else
                {
                    _meshSlots[entry.Slot] = entry;
                }
                _nearestLayoutDirty = true;
                _meshesByHash.Add(data.SourceHash, entry);
                _pendingMeshes.Add(entry);
                if (entry.HasBricks) BrickMeshCount++;
            }
            entry.References++;
            return entry;
        }

        private void ReleaseMesh(MeshEntry entry)
        {
            entry.References--;
            if (entry.References > 0) return;

            _meshesByHash.Remove(entry.Hash);
            _pendingMeshes.Remove(entry);
            if (entry.HasBricks) BrickMeshCount--;
            if (entry.HierarchyDepth > 0)
            {
                _hierarchyDepths[entry.HierarchyDepth]--;
            }
            else
            {
                ScanMeshCount--;
            }
            _meshWordsTotal -= entry.Words;
            if (entry.StreamRefused) _streamResidentMeshes--;
            FreeMeshWords(entry);
            _nearestLayoutDirty = true;
            _meshSlots[entry.Slot] = null;
            _freeMeshSlots.Push(entry.Slot);
            if (entry.Parts == null) return;

            AssemblyMeshCount--;
            foreach (MeshEntry part in entry.Parts)
            {
                if (part != null) ReleaseMesh(part);
            }
        }

        // Gives the pool ranges of a mesh back, also those of an upload that stopped halfway.
        private void FreeMeshWords(MeshEntry entry)
        {
            if (entry.Offset < 0) return;

            int resident = entry.PageOffsets != null ? entry.ResidentWords : Math.Max(1, entry.Words);
            _meshAllocator.Free(entry.Offset, resident);
            for (int page = 0; entry.PageOffsets != null && page < entry.PageOffsets.Length; page++)
            {
                // No words: the upload stopped before this page.
                if (entry.PageWords[page] > 0) _meshAllocator.Free(entry.PageOffsets[page], entry.PageWords[page]);
            }
            if (entry.Streamed != null) ReleaseStreamed(entry);
            entry.Offset = -1;
            entry.PageOffsets = null;
            entry.PageWords = null;
        }

        // The part meshes of an assembly, each acquired once, or null without an assembly.
        private MeshEntry[] AcquireParts(VgAssemblyData assembly)
        {
            if (assembly == null) return null;

            var parts = new MeshEntry[assembly.Parts.Length];
            for (int part = 0; part < parts.Length; part++)
            {
                VgMeshData data = assembly.Parts[part];
                if (data == null) continue;

                CheckMeshData(data);
                parts[part] = AcquireMesh(data, null);
                parts[part].IsPart = true;
            }
            return parts;
        }

        // Grows the pool once for the meshes of this flush, to their need and 1/64 more, so a scene load with many
        // meshes copies the pool once and keeps little free space. A free range that is too small for a mesh still
        // grows the pool in UploadMesh.
        private void ReserveMeshWords()
        {
            BuildPendingLayouts();
            long need = _meshAllocator.Used;
            bool newStreamer = false;
            foreach (MeshEntry entry in _pendingMeshes)
            {
                need += PendingUploadWordsOrFail(entry);
                newStreamer |= _streamer == null && entry.Stream == true;
            }
            // The page slots of geometry streaming are allocated with the first streamed mesh.
            if (newStreamer) need += StreamingSlotWords();
            if (need <= _meshAllocator.Capacity) return;

            long capacity = Math.Min(need + need / 64, MaximumMeshWords);
            capacity = (capacity + ClusterWords - 1) / ClusterWords * ClusterWords;
            if (capacity > _meshAllocator.Capacity) GrowMeshData((int)capacity);
        }

        // The words that a pending mesh allocates at its upload. Decides the streaming of the mesh the first time.
        private int PendingUploadWords(MeshEntry entry)
        {
            if (entry.Stream == null)
            {
                entry.Stream = DecideStreaming(entry);
                entry.UploadWords = entry.Stream == true ? StreamedUploadWords(entry) : entry.Words;
            }
            return entry.UploadWords;
        }

        // As PendingUploadWords, at least 1. A mesh whose data is not valid fails here.
        private int PendingUploadWordsOrFail(MeshEntry entry)
        {
            if (entry.Failed) return 1;

            try
            {
                return Math.Max(1, PendingUploadWords(entry));
            }
            catch (Exception exception)
            {
                FailMesh(entry, exception);
                return 1;
            }
        }

        // One mesh that cannot upload must not stop the others: without this, each flush tries the same mesh again and
        // no virtual geometry draws.
        private void UploadMeshOrFail(MeshEntry entry)
        {
            try
            {
                UploadMesh(entry);
            }
            catch (Exception exception)
            {
                FailMesh(entry, exception);
            }
        }

        // Takes a mesh out of the upload for good, frees what it has in the pool and reports it once. A new try starts when
        // all its instances are gone and one comes back (a new mesh entry).
        private void FailMesh(MeshEntry entry, Exception exception)
        {
            FreeMeshWords(entry);
            entry.Failed = true;
            entry.Source = null;
            entry.Data = null;
            entry.Hierarchy = null;
            entry.Layout = null;
            entry.ResidentPages = null;
            Debug.LogError($"Looga virtual geometry: a mesh cannot upload, so virtual geometry does not draw it. All other " +
                $"meshes draw. {DescribeUse(entry)}\n{exception}");
        }

        // Where a mesh is used, for an error message: mesh data has no name of its own.
        private string DescribeUse(MeshEntry entry)
        {
            int set = -1;
            Vector3 position = default;
            for (int handle = 0; handle < InstanceHighWater && set < 0; handle++)
            {
                if (InstanceMesh(handle) != entry) continue;

                set = _instanceMaterialSets[handle];
                position = _worldBounds[handle].center;
            }
            for (int range = 0; range < RangeHighWater && set < 0; range++)
            {
                if (_ranges[range]?.Mesh != entry) continue;

                set = _ranges[range].MaterialSet;
                position = _ranges[range].Bounds.center;
            }
            if (set < 0) return $"The mesh {entry.Hash} has no instance of its own (a part of an assembly).";

            Material[] materials = _materialSets[set]?.Materials ?? Array.Empty<Material>();
            return $"Its materials: {string.Join(", ", Array.ConvertAll(materials, item => item != null ? item.name : "none"))}. " +
                $"One place: {position}. Mesh: {entry.Hash}.";
        }

        // Places a mesh in the pool and writes its words and its table entry.
        private void UploadMesh(MeshEntry entry)
        {
            // The card records name the mesh slots of the parts: a part that is not resident has no table entry yet.
            if (entry.Parts != null && Array.Exists(entry.Parts, part => part != null && part.Offset < 0))
            {
                throw new InvalidOperationException("An assembly mesh must upload after its parts.");
            }
            VgMeshData data = entry.Data;
            if (entry.Stream == true)
            {
                UploadStreamedMesh(entry);
                return;
            }
            if (PagedMeshData && data.Clusters.Length > 0)
            {
                UploadPagedMesh(entry);
                return;
            }
            int words = Math.Max(1, entry.Words);
            int offset = AllocateMeshWords(words);
            entry.Offset = offset;

            int clusterWords = data.Clusters.Length * ClusterWords;
            int cursor = offset + clusterWords;
            int positionBase = WriteStream(data.Positions, ref cursor);
            int attributeBase = WriteStream(data.Attributes, ref cursor);
            int rangeBase = WriteStream(data.AttributeRanges, ref cursor);
            int triangleBase = WriteStream(data.Triangles, ref cursor);
            int cardBase = entry.Parts == null ? 0 : data.Assembly.IsRigid ?
                WriteRigidRecords(data, entry.Parts, ref cursor) :
                WriteCardRecords(data.Assembly, entry.Parts, ref cursor);
            int hierarchyBase = entry.Hierarchy != null ? WriteStream(HierarchyWords(entry.Hierarchy), ref cursor) : 0;
            if (clusterWords > 0)
            {
                using VgWords records = GpuClusterWords(data, positionBase, attributeBase, triangleBase, cardBase);
                _meshData.SetData(records.AsNativeArray(), 0, offset, clusterWords);
            }

            WriteMeshTable(entry, data, offset, positionBase, attributeBase, rangeBase, triangleBase, hierarchyBase);
        }

        // Places a mesh as VgPageLayout pages (streaming stage S2): the cluster records, the attribute ranges, the card
        // records and the hierarchy in one resident range, each page in its own range, and the cluster records point
        // into their pages (as the Nanite fix-ups of an installed page). All ranges are allocated before the first
        // write, so a pool growth never copies a mesh that is written in part.
        private void UploadPagedMesh(MeshEntry entry)
        {
            VgMeshData data = entry.Data;
            VgPageLayout layout = entry.Layout ?? VgPageLayout.Build(data);
            entry.Layout = null;
            int clusterWords = data.Clusters.Length * ClusterWords;
            int cardWords = data.Assembly != null ? data.Assembly.CardCount * RecordWords(data.Assembly) : 0;
            int hierarchyWords = entry.Hierarchy != null ? RowAligned(HierarchyWordCount(entry.Hierarchy)) : 0;
            entry.ResidentWords = ClusterAligned(clusterWords + RowAligned(data.AttributeRanges.Length) + cardWords +
                hierarchyWords);
            entry.PageOffsets = new int[layout.Pages.Length];
            entry.PageWords = new int[layout.Pages.Length];
            entry.Offset = AllocateMeshWords(entry.ResidentWords);
            for (int page = 0; page < layout.Pages.Length; page++)
            {
                int words = ClusterAligned(layout.Pages[page].Words);
                entry.PageOffsets[page] = AllocateMeshWords(words);
                entry.PageWords[page] = words;
            }

            int cursor = entry.Offset + clusterWords;
            int rangeBase = WriteStream(data.AttributeRanges, ref cursor);
            int cardBase = entry.Parts == null ? 0 : data.Assembly.IsRigid ?
                WriteRigidRecords(data, entry.Parts, ref cursor) :
                WriteCardRecords(data.Assembly, entry.Parts, ref cursor);
            int hierarchyBase = entry.Hierarchy != null ? WriteStream(HierarchyWords(entry.Hierarchy), ref cursor) : 0;
            for (int page = 0; page < layout.Pages.Length; page++)
            {
                int pageCursor = entry.PageOffsets[page];
                WriteStream(layout.WritePage(data, page), ref pageCursor);
            }
            using VgWords records = GpuClusterWords(data, 0, 0, 0, cardBase);
            for (int index = 0; index < data.Clusters.Length; index++)
            {
                VgCluster cluster = data.Clusters[index];
                if (cluster.IsCardReference) continue;
                int record = index * ClusterWords;
                int page = entry.PageOffsets[layout.ClusterPages[index]];
                // A voxel cluster keeps its voxel edge in its position start.
                if (!cluster.IsBrick)
                {
                    records[record + PositionStartWord] = (uint)(page + layout.PositionOffsets[index]);
                }
                records[record + AttributeStartWord] = (uint)(page + layout.AttributeOffsets[index]);
                records[record + TriangleStartWord] = (uint)(page + layout.TriangleOffsets[index]);
            }
            _meshData.SetData(records.AsNativeArray(), 0, entry.Offset, clusterWords);
            // The stream bases of a paged mesh are not used: each cluster record holds its own starts.
            WriteMeshTable(entry, data, entry.Offset, 0, 0, rangeBase, 0, hierarchyBase);
        }

        // Allocates a range of the pool, and grows the pool when no free range fits. The new space joins the free range
        // at the end, so the allocation fits after the growth.
        private int AllocateMeshWords(int words)
        {
            if (_meshAllocator.TryAllocate(words, out int offset)) return offset;

            long capacity = Math.Min(Math.Max((long)_meshAllocator.Capacity * 3 / 2,
                (long)_meshAllocator.Capacity + words), MaximumMeshWords);
            if (capacity < (long)_meshAllocator.Capacity + words)
            {
                throw new InvalidOperationException("The virtual geometry mesh pool is full (2 GB).");
            }
            GrowMeshData((int)capacity);
            _meshAllocator.TryAllocate(words, out offset);
            return offset;
        }

        private static int ClusterAligned(int words)
        {
            return Math.Max(ClusterWords, (words + ClusterWords - 1) / ClusterWords * ClusterWords);
        }

        // Writes the table entry of a mesh.
        // stateKey: the first word of the cluster states + 1 of a streamed mesh (word 31), else 0. stampKey: its first
        // request stamp + 1 (bits 8 to 31 of word 15), else 0.
        private void WriteMeshTable(MeshEntry entry, VgMeshData data, int offset, int positionBase, int attributeBase,
            int rangeBase, int triangleBase, int hierarchyBase, uint stateKey = 0u, uint stampKey = 0u)
        {
            if (entry.Slot >= _meshTableSlots)
            {
                GrowMeshTable(Math.Max(MinimumMeshSlots, Math.Max(_meshTableSlots * 2, entry.Slot + 1)));
            }
            entry.ClusterCount = data.Clusters.Length;
            var table = new uint[MeshEntryWords];
            table[0] = (uint)offset;
            table[1] = (uint)data.Clusters.Length;
            table[2] = (uint)positionBase;
            table[3] = (uint)attributeBase;
            table[4] = (uint)rangeBase;
            table[5] = (uint)triangleBase;
            table[6] = (uint)data.ComponentCount;
            table[7] = (uint)data.RangeStride;
            WriteVector(table, 8, data.Bounds.center, data.PositionStep);
            table[12] = FloatBits(data.Bounds.extents.x);
            table[13] = FloatBits(data.Bounds.extents.y);
            table[14] = FloatBits(data.Bounds.extents.z);
            table[15] = (uint)Math.Min(data.Fields.Length, 255) | stampKey << 8;
            WriteVector(table, 16, data.Sphere, data.Sphere.w);
            for (int field = 0; field < data.Fields.Length && field < 8; field++)
            {
                VgVertexField item = data.Fields[field];
                table[20 + field] = (uint)item.Channel | (uint)item.Encoding << 8 | (uint)item.Components << 16 |
                    (uint)(byte)item.Precision << 24;
            }
            table[28] = FloatBits(SmallestBrickError(data));
            if (entry.Hierarchy != null)
            {
                table[29] = (uint)hierarchyBase;
                table[30] = (uint)entry.Hierarchy.NodeCount | (uint)entry.Hierarchy.Depth << 24;
            }
            table[31] = stateKey;
            _meshTable.SetData(table, 0, entry.Slot * MeshEntryWords, MeshEntryWords);
            entry.Data = null;
            entry.Hierarchy = null;
            entry.Layout = null;
        }

        // The words of a cluster hierarchy in the mesh pool: its children, then its leaf entries.
        private static int HierarchyWordCount(VgClusterHierarchy hierarchy)
        {
            return hierarchy.NodeCount * VgClusterHierarchy.Fanout * HierarchyChildWords + hierarchy.Clusters.Length;
        }

        // The GPU copy of a cluster hierarchy (LoogaVgCull.compute VgSelectNodes): for each node Fanout children of
        // HierarchyChildWords words (culling sphere, LOD sphere, parent sphere, smallest LOD error, largest parent error,
        // the child node or the first leaf entry, HierarchyNodeMarker or the leaf cluster count; an unused child stays
        // zero), then the mesh cluster index of each leaf entry.
        private static uint[] HierarchyWords(VgClusterHierarchy hierarchy)
        {
            var words = new uint[HierarchyWordCount(hierarchy)];
            for (int node = 0; node < hierarchy.NodeCount; node++)
            {
                for (int index = 0; index < hierarchy.ChildCounts[node]; index++)
                {
                    VgClusterHierarchy.Child child = hierarchy.Children[node * VgClusterHierarchy.Fanout + index];
                    int start = (node * VgClusterHierarchy.Fanout + index) * HierarchyChildWords;
                    WriteVector4(words, start, child.Bounds);
                    WriteVector4(words, start + 4, child.LodBounds);
                    WriteVector4(words, start + 8, child.ParentBounds);
                    words[start + 12] = FloatBits(child.MinLodError);
                    words[start + 13] = FloatBits(child.MaxParentError);
                    words[start + 14] = (uint)(child.IsLeaf ? child.ClusterStart : child.Node);
                    words[start + 15] = child.IsLeaf ? (uint)child.ClusterCount : HierarchyNodeMarker;
                }
            }
            int leaves = hierarchy.NodeCount * VgClusterHierarchy.Fanout * HierarchyChildWords;
            for (int entry = 0; entry < hierarchy.Clusters.Length; entry++)
            {
                words[leaves + entry] = (uint)hierarchy.Clusters[entry];
            }
            return words;
        }

        // The smallest level-of-detail error of the voxel clusters of a mesh, or NoBrickError. A cut under it selects no
        // voxel cluster.
        private static float SmallestBrickError(VgMeshData data)
        {
            float smallest = NoBrickError;
            foreach (VgCluster cluster in data.Clusters)
            {
                if (cluster.IsBrick) smallest = Math.Min(smallest, cluster.LodError);
            }
            return smallest;
        }

        // The GPU copy of the cluster records: the stream starts become absolute words in the pool, and the group word
        // holds the grid step. The rasters then read a cluster with no mesh table entry.
        // A card reference (VgCluster.IsCardReference) keeps the first word of its card record in its position start, and
        // a level-of-detail error of 0: it is in the cut while its parent error projects above the limit, and the part
        // pass selects the levels of its part (LoogaVgCull.compute).
        private static VgWords GpuClusterWords(VgMeshData data, int positionBase, int attributeBase, int triangleBase,
            int cardBase)
        {
            var words = new VgWords(MemoryMarshal.Cast<VgCluster, uint>(data.Clusters.AsSpan()));
            uint step = FloatBits(data.PositionStep);
            for (int record = 0; record < words.Length; record += ClusterWords)
            {
                // A voxel cluster keeps its voxel edge in grid steps in its position start (VgCluster.VoxelSteps).
                if (!data.Clusters[record / ClusterWords].IsBrick) words[record + PositionStartWord] += (uint)positionBase;
                words[record + AttributeStartWord] += (uint)attributeBase;
                words[record + TriangleStartWord] += (uint)triangleBase;
                words[record + GroupWord] = step;
            }
            if (data.Assembly == null) return words;

            int recordWords = RecordWords(data.Assembly);
            for (int index = 0; index < data.Clusters.Length; index++)
            {
                VgCluster cluster = data.Clusters[index];
                if (!cluster.IsCardReference || cluster.Card < 0) continue;

                int record = index * ClusterWords;
                words[record + PositionStartWord] = (uint)(cardBase + cluster.Card * recordWords);
                words[record + AttributeStartWord] = 0u;
                words[record + TriangleStartWord] = 0u;
                words[record + LodErrorWord] = 0u;
            }
            return words;
        }

        // Writes the card records of an assembly from the cursor (LoogaVgData.hlsl VgLoadCard) and returns their first
        // word.
        private int WriteCardRecords(VgAssemblyData assembly, MeshEntry[] parts, ref int cursor)
        {
            int start = cursor;
            int cardCount = assembly.CardCount;
            if (cardCount == 0) return start;

            var words = new uint[cardCount * CardRecordWords];
            uint channels = (assembly.CardNormals != null ? 1u : 0u) | (assembly.CardColors != null ? 2u : 0u);
            for (int channel = 0; channel < VgMeshSource.UvChannels; channel++)
            {
                if (assembly.CardUvs[channel] != null) channels |= 4u << channel;
            }
            for (int card = 0; card < cardCount; card++)
            {
                int word = card * CardRecordWords;
                int part = assembly.CardParts[card];
                MeshEntry partEntry = part >= 0 && part < parts.Length ? parts[part] : null;
                words[word] = partEntry != null ? (uint)partEntry.Slot : DeadMesh;
                words[word + 1] = channels;
                int corner = card * 3;
                Vector3 origin = assembly.CardCorners[corner];
                Vector3 edge1 = assembly.CardCorners[corner + 1] - origin;
                Vector3 edge2 = assembly.CardCorners[corner + 2] - origin;
                WriteVector(words, word + 4, origin, assembly.CardScales[card]);
                WriteVector(words, word + 8, edge1, 0f);
                WriteVector(words, word + 12, edge2, 0f);
                WriteVector(words, word + 16, Vector3.Cross(edge1, edge2).normalized, 0f);
                for (int index = 0; index < 3; index++)
                {
                    if (assembly.CardNormals != null)
                    {
                        WriteVector4(words, word + 20 + index * 4, assembly.CardNormals[corner + index]);
                    }
                    if (assembly.CardColors != null)
                    {
                        Color32 color = assembly.CardColors[corner + index];
                        words[word + 32 + index] = color.r | (uint)color.g << 8 | (uint)color.b << 16 |
                            (uint)color.a << 24;
                    }
                    for (int channel = 0; channel < VgMeshSource.UvChannels; channel++)
                    {
                        Vector4[] uvs = assembly.CardUvs[channel];
                        if (uvs != null) WriteVector4(words, word + 36 + (channel * 3 + index) * 4, uvs[corner + index]);
                    }
                }
            }
            _meshData.SetData(words, 0, cursor, words.Length);
            cursor += words.Length;
            return start;
        }

        // Writes the instance records of a rigid assembly from the cursor (LoogaVgData.hlsl VgLoadCard, VG_CARD_RIGID) and
        // returns their first word. Rows 1 to 4 hold the transform from the part frame to object space as a card holds its
        // corner map (the translation with the error scale in w, then the x, y and z axis columns), so the selection and
        // the rasters place rigid parts and card parts the same way. Word 1: the mode bit and the instance constants of
        // the part (VgAssemblyData.PartConstants); word 2: the colour constant; then one row for each UV constant, as a
        // mesh draw gives the vertex input (w = 1 when the channel of the mesh has fewer than four components).
        private int WriteRigidRecords(VgMeshData data, MeshEntry[] parts, ref int cursor)
        {
            VgAssemblyData assembly = data.Assembly;
            var uvComponents = new int[VgMeshSource.UvChannels];
            Array.Fill(uvComponents, 4);
            foreach (VgVertexField field in data.Fields)
            {
                int channel = (int)field.Channel - (int)VgVertexChannel.Uv0;
                if (channel >= 0 && channel < VgMeshSource.UvChannels) uvComponents[channel] = field.Components;
            }
            int start = cursor;
            int count = assembly.CardCount;
            if (count == 0) return start;

            int recordWords = RecordWords(assembly);
            var words = new uint[count * recordWords];
            for (int index = 0; index < count; index++)
            {
                int word = index * recordWords;
                int part = assembly.CardParts[index];
                bool valid = part >= 0 && part < parts.Length;
                MeshEntry partEntry = valid ? parts[part] : null;
                int constants = valid ? assembly.PartConstants[part] : 0;
                words[word] = partEntry != null ? (uint)partEntry.Slot : DeadMesh;
                words[word + 1] = RigidRecordBit | (uint)constants;
                if ((constants & 1) != 0)
                {
                    Color32 color = assembly.InstanceColors[index];
                    words[word + 2] = color.r | (uint)color.g << 8 | (uint)color.b << 16 | (uint)color.a << 24;
                }
                // The transform rows 0 to 2 (VgAssemblyData.InstanceTransforms) give the columns of the record.
                Vector4 row0 = assembly.InstanceTransforms[index * 3];
                Vector4 row1 = assembly.InstanceTransforms[index * 3 + 1];
                Vector4 row2 = assembly.InstanceTransforms[index * 3 + 2];
                WriteVector(words, word + 4, new Vector3(row0.w, row1.w, row2.w), assembly.CardScales[index]);
                WriteVector(words, word + 8, new Vector3(row0.x, row1.x, row2.x), 0f);
                WriteVector(words, word + 12, new Vector3(row0.y, row1.y, row2.y), 0f);
                WriteVector(words, word + 16, new Vector3(row0.z, row1.z, row2.z), 0f);
                int row = RigidConstantRow;
                for (int channel = 0; channel < VgMeshSource.UvChannels; channel++)
                {
                    if ((constants & (2 << channel)) == 0) continue;

                    Vector4 value = assembly.InstanceUvs[channel][index];
                    if (uvComponents[channel] < 4) value.w = 1f;
                    WriteVector4(words, word + row * RowWords, value);
                    row++;
                }
            }
            _meshData.SetData(words, 0, cursor, words.Length);
            cursor += words.Length;
            return start;
        }

        // Writes a stream from the row at the cursor. A buffer with 16-byte rows takes whole rows only, so the stream ends
        // with zero padding.
        private int WriteStream(VgWords stream, ref int cursor)
        {
            int start = cursor;
            int wholeRows = stream.Length / RowWords * RowWords;
            if (wholeRows > 0) _meshData.SetData(stream.AsNativeArray(), 0, cursor, wholeRows);
            if (wholeRows < stream.Length)
            {
                Array.Clear(_lastRow, 0, RowWords);
                stream.AsSpan(wholeRows, stream.Length - wholeRows).CopyTo(_lastRow);
                _meshData.SetData(_lastRow, 0, cursor + wholeRows, RowWords);
            }
            GC.KeepAlive(stream);
            cursor += RowAligned(stream.Length);
            return start;
        }

        private static int RowAligned(int words)
        {
            return (words + RowWords - 1) / RowWords * RowWords;
        }
        #endregion

        #region Materials
        private int AcquireMaterialSet(Material[] materials, uint opaqueLeafSlots)
        {
            string key = MaterialKey(materials, opaqueLeafSlots);
            if (_materialSetIndices.TryGetValue(key, out int index))
            {
                _materialSets[index].References++;
                return index;
            }
            index = _freeMaterialSets.Count > 0 ? _freeMaterialSets.Pop() : _materialSets.Count;
            var set = new MaterialSet
            {
                Materials = (Material[])materials.Clone(),
                OpaqueLeafSlots = opaqueLeafSlots,
                Bins = new int[materials.Length],
                References = 1
            };
            for (int slot = 0; slot < materials.Length; slot++)
            {
                bool opaqueLeaves = IsOpaqueLeafSlot(opaqueLeafSlots, slot);
                set.Bins[slot] = materials[slot] != null ? AcquireBin(materials[slot], opaqueLeaves) : -1;
                set.Masked |= set.Bins[slot] >= 0 && _binMasked[set.Bins[slot]];
            }
            if (set.Masked)
            {
                foreach (int bin in set.Bins)
                {
                    if (bin < 0 || _binMasked[bin]) continue;

                    if (_binMaskedSets[bin]++ == 0) MaskedBinCount++;
                }
            }
            if (index == _materialSets.Count)
            {
                _materialSets.Add(set);
            }
            else
            {
                _materialSets[index] = set;
            }
            _materialSetIndices.Add(key, index);
            _dirtySets.Add(index);
            return index;
        }

        private void ReleaseMaterialSet(int index)
        {
            MaterialSet set = _materialSets[index];
            set.References--;
            if (set.References > 0) return;

            _materialSetIndices.Remove(MaterialKey(set.Materials, set.OpaqueLeafSlots));
            foreach (int bin in set.Bins)
            {
                if (bin < 0) continue;

                if (set.Masked && !_binMasked[bin] && --_binMaskedSets[bin] == 0) MaskedBinCount--;
                ReleaseBin(bin);
            }
            _materialSets[index] = null;
            _freeMaterialSets.Push(index);
        }

        private int AcquireBin(Material material, bool opaqueLeaves)
        {
            // A material that is not masked needs no second bin for opaque leaf geometry.
            opaqueLeaves &= IsMasked(material);
            if (_binIndices.TryGetValue((material, opaqueLeaves), out int bin))
            {
                _binReferences[bin]++;
                return bin;
            }
            bin = _freeBins.Count > 0 ? _freeBins.Pop() : _bins.Count;
            bool masked = !opaqueLeaves && IsMasked(material);
            bool twoSided = IsTwoSided(material);
            bool urpShadowBias = VgMaterials.UsesUrpShadowBias(material);
            bool softwareAlpha = masked && VgView.TryGetBrickAlpha(material, out _, out _, out _);
            if (bin == _bins.Count)
            {
                _bins.Add(material);
                _binOpaqueLeaves.Add(opaqueLeaves);
                _binReferences.Add(1);
                _binMasked.Add(masked);
                _binMaskedSets.Add(0);
                _binTwoSided.Add(twoSided);
                _binUrpShadowBias.Add(urpShadowBias);
                _binSoftwareAlpha.Add(softwareAlpha);
            }
            else
            {
                _bins[bin] = material;
                _binOpaqueLeaves[bin] = opaqueLeaves;
                _binReferences[bin] = 1;
                _binMasked[bin] = masked;
                _binMaskedSets[bin] = 0;
                _binTwoSided[bin] = twoSided;
                _binUrpShadowBias[bin] = urpShadowBias;
                _binSoftwareAlpha[bin] = softwareAlpha;
            }
            if (masked)
            {
                MaskedBinCount++;
            }
            _binIndices.Add((material, opaqueLeaves), bin);
            return bin;
        }

        private void ReleaseBin(int bin)
        {
            _binReferences[bin]--;
            if (_binReferences[bin] > 0) return;

            if (_binMasked[bin])
            {
                MaskedBinCount--;
                _binMasked[bin] = false;
            }
            _binTwoSided[bin] = false;
            _binUrpShadowBias[bin] = false;
            _binSoftwareAlpha[bin] = false;
            _binIndices.Remove((_bins[bin], _binOpaqueLeaves[bin]));
            _bins[bin] = null;
            _freeBins.Push(bin);
        }

        // The resolve draws each material with its VgResolve pass, so a material without one cannot show the instance.
        // Every material of the array becomes a bin, so materials past the mesh slots must have the pass too. The bin
        // limit is checked before any state changes.
        private void CheckMaterials(Material[] materials, int slotCount, uint opaqueLeafSlots)
        {
            _newMaterials.Clear();
            _newOpaqueLeaves.Clear();
            for (int slot = 0; slot < materials.Length; slot++)
            {
                Material material = materials[slot];
                if (material == null) continue;

                bool opaqueLeaves = IsOpaqueLeafSlot(opaqueLeafSlots, slot) && IsMasked(material);
                if (_binIndices.ContainsKey((material, opaqueLeaves))) continue;

                List<Material> list = opaqueLeaves ? _newOpaqueLeaves : _newMaterials;
                if (!list.Contains(material)) list.Add(material);
            }
            int added = _newMaterials.Count + _newOpaqueLeaves.Count;
            _newOpaqueLeaves.Clear();
            if (_binIndices.Count + added > MaximumMaterialBins)
            {
                _newMaterials.Clear();
                throw new ArgumentException($"Virtual geometry supports at most {MaximumMaterialBins} distinct " +
                    "materials at the same time. Share materials between instances.");
            }
            _newMaterials.Clear();
            for (int slot = 0; slot < materials.Length; slot++)
            {
                Material material = materials[slot];
                if (material == null && slot < slotCount)
                {
                    throw new ArgumentException($"Material slot {slot} of the instance is empty.");
                }
                if (material != null && !VgMaterials.HasResolve(material))
                {
                    throw new ArgumentException($"Material '{material.name}' (shader '{material.shader.name}') has no " +
                        $"{ResolvePassName} pass. Virtual geometry can draw only materials whose shader has one.");
                }
            }
            // A masked instance draws all its clusters with the masked passes. Its opaque materials then draw through their
            // masked passes too, which clip only when the masked switch of the material is on (LoogaVgVisibility.hlsl),
            // so each of them needs both masked passes.
            bool masked = false;
            for (int slot = 0; slot < materials.Length; slot++)
            {
                Material material = materials[slot];
                if (material == null || !MaterialMasked(material, IsOpaqueLeafSlot(opaqueLeafSlots, slot))) continue;

                masked = true;
                if (material.FindPass(MaskedShadowPassName) < 0)
                {
                    throw new ArgumentException($"Masked material '{material.name}' has no {MaskedShadowPassName} " +
                        "pass. A masked material needs both masked passes.");
                }
            }
            if (!masked) return;

            for (int slot = 0; slot < materials.Length; slot++)
            {
                Material material = materials[slot];
                if (material == null || MaterialMasked(material, IsOpaqueLeafSlot(opaqueLeafSlots, slot))) continue;

                if (material.FindPass(MaskedVisibilityPassName) < 0 || material.FindPass(MaskedShadowPassName) < 0)
                {
                    throw new ArgumentException($"Opaque material '{material.name}' is in an instance with a masked " +
                        $"material, but it has no {MaskedVisibilityPassName} and {MaskedShadowPassName} passes. The " +
                        "instance draws all its materials with the masked passes.");
                }
            }
        }

        // The masked state of a material in a slot: the state of its bin, or of the material when it has no bin yet. A
        // masked material in an opaque leaf slot draws opaque.
        private bool MaterialMasked(Material material, bool opaqueLeafSlot)
        {
            bool opaqueLeaves = opaqueLeafSlot && IsMasked(material);
            if (_binIndices.TryGetValue((material, opaqueLeaves), out int bin)) return _binMasked[bin];
            return !opaqueLeaves && IsMasked(material);
        }

        private static bool IsOpaqueLeafSlot(uint opaqueLeafSlots, int slot)
        {
            return slot < 32 && (opaqueLeafSlots & (1u << slot)) != 0u;
        }

        // The material flags of an instance (masked, two-sided, URP shadow bias, masked software) from its material set.
        private uint MaterialSetFlags(int index)
        {
            uint flags = 0u;
            bool software = true;
            foreach (int bin in _materialSets[index].Bins)
            {
                if (bin < 0) continue;

                flags |= (_binMasked[bin] ? MaskedFlag : 0u) | (_binTwoSided[bin] ? TwoSidedFlag : 0u) |
                    (_binUrpShadowBias[bin] ? UrpShadowBiasFlag : 0u);
                software &= !_binMasked[bin] || _binSoftwareAlpha[bin];
            }
            return (flags & MaskedFlag) != 0u && software ? flags | MaskedSoftwareFlag : flags;
        }

        private static string MaterialKey(Material[] materials, uint opaqueLeafSlots)
        {
            var key = new System.Text.StringBuilder(materials.Length * 12 + 12);
            key.Append(opaqueLeafSlots).Append(':');
            foreach (Material material in materials)
            {
                key.Append(material != null ? material.GetEntityId().ToString() : "0").Append(',');
            }
            return key.ToString();
        }
        #endregion

        #region Flush
        /// <summary>
        /// Uploads new meshes and changed instance records, and reports the changes of shadow-casting instances. The
        /// cost follows the number of changes. Call once per frame before the virtual geometry passes.
        /// </summary>
        public void Flush()
        {
            if (_disposed) throw new ObjectDisposedException(nameof(VgScene));

            if (IsSupported) RequestHeights();
            if (_propertiesDirty && IsSupported)
            {
                UploadInstanceProperties();
            }
            LastFlushUploads = 0;
            LastFlushMeshes = 0;
            LastFlushReports = 0;
            LastFlushRanges = 0;
            if (_pendingMeshes.Count == 0 && _pendingUploads.Count == 0 && _dirtySets.Count == 0 && !RangesPending &&
                _reportCount == 0 && _plantReports.Count == 0 && _windJoinReports.Count == 0)
            {
                if (_streamer != null && IsSupported) StreamStep();
                return;
            }
            if (!IsSupported) return;

            EnsureBuffers();
            UploadMaterialSets();
            ReserveMeshWords();
            int frame = UploadFrame();
            double now = Time.realtimeSinceStartupAsDouble;
            if (frame != _uploadFrame || now - _uploadTime >= UploadBudgetSeconds)
            {
                _uploadFrame = frame;
                _uploadTime = now;
                _uploadFrameWords = 0;
            }
            long budget = Math.Max(1L, MeshUploadBytesPerFrame / 4L);
            int uploaded = 0;
            while (uploaded < _pendingMeshes.Count)
            {
                MeshEntry entry = _pendingMeshes[uploaded];
                int words = PendingUploadWordsOrFail(entry);
                if (_uploadFrameWords > 0 && _uploadFrameWords + words > budget) break;

                if (!entry.Failed) UploadMeshOrFail(entry);
                _uploadFrameWords += words;
                uploaded++;
            }
            LastFlushMeshes = uploaded;
            // The instances of these meshes start to draw.
            if (uploaded > 0) GeometryVersion++;
            _pendingMeshes.RemoveRange(0, uploaded);
            if (_pendingUploads.Count > 0)
            {
                UploadInstances();
            }
            UploadChunks();
            UploadRanges();
            ShrinkMeshData();
            StreamStep();
            ReportChanges();
            ReportPlantRanges();
        }

        private void UploadInstances()
        {
            // The instances whose mesh waits for a later flush keep their uploads, so the GPU never reads a mesh slot
            // without data. The ready instances move to the front. A waiting instance whose slot is still live on the
            // GPU (a removed instance whose handle a new instance took before the flush) gets a dead record now, as its
            // old mesh range can already hold another mesh.
            int ready = 0;
            int dead = 0;
            for (int index = 0; index < _pendingUploads.Count; index++)
            {
                int slot = _pendingUploads[index];
                MeshEntry mesh = InstanceMesh(slot);
                if (mesh != null && mesh.Offset < 0 && !mesh.Failed)
                {
                    if (_gpuLive[slot]) dead++;
                    continue;
                }

                _pendingUploads[index] = _pendingUploads[ready];
                _pendingUploads[ready] = slot;
                ready++;
            }
            int count = ready + dead;
            if (count == 0) return;

            // VgScatterRows writes: for each record row the target row, then its four words.
            int writes = count * RowsPerInstance;
            int words = writes * 2 * RowWords;
            if (_uploadWords.Length < words)
            {
                int length = Math.Max(words, _uploadWords.Length * 2);
                _uploadWords.Dispose();
                _uploadWords = new VgWords(length, NativeArrayOptions.UninitializedMemory);
            }
            int batchRows = Math.Min(writes, UploadBatchWrites) * 2;
            if (_uploads == null || _uploads.count < batchRows)
            {
                _uploads?.Release();
                _uploads = new GraphicsBuffer(GraphicsBuffer.Target.Structured,
                    Math.Min(Mathf.NextPowerOfTwo(batchRows), UploadBatchWrites * 2), RowWords * 4)
                {
                    name = "Looga VG Instance Uploads"
                };
            }
            if (_instances == null || WordCount(_instances) < _instanceCapacity * InstanceWords)
            {
                ResizeInstanceBuffer();
            }

            Span<uint> records = _records.AsSpan();
            Span<uint> uploadWords = _uploadWords.AsSpan();
            int upload = 0;
            for (int index = 0; index < _pendingUploads.Count && upload < count; index++)
            {
                int slot = _pendingUploads[index];
                bool waiting = index >= ready;
                if (waiting && !_gpuLive[slot]) continue;

                int target = upload * RowsPerInstance * 2 * RowWords;
                upload++;
                for (int row = 0; row < RowsPerInstance; row++)
                {
                    int write = target + row * 2 * RowWords;
                    uploadWords[write] = (uint)(slot * RowsPerInstance + row);
                    uploadWords[write + 1] = 0;
                    uploadWords[write + 2] = 0;
                    uploadWords[write + 3] = 0;
                    records.Slice(slot * InstanceWords + row * RowWords, RowWords)
                        .CopyTo(uploadWords.Slice(write + RowWords, RowWords));
                }
                bool failed = InstanceMesh(slot) is { Failed: true };
                bool live = !waiting && !failed && _instanceMeshSlots[slot] != 0;
                if (waiting || failed)
                {
                    // Word 24 (the mesh) is the first word of row 6.
                    uploadWords[target + 24 / RowWords * 2 * RowWords + RowWords + 24 % RowWords] = DeadMesh;
                }
                if (!waiting) _uploadQueued[slot] = false;
                _gpuLive[slot] = live;

                bool casts = live && (records[slot * InstanceWords + 26] & (CastShadowsFlag | ShadowFarFlag)) == CastShadowsFlag;
                Bounds bounds = live ? _worldBounds[slot] : default;
                if (_gpuCasts[slot] && (!casts || _gpuBounds[slot] != bounds))
                {
                    AddReport(_gpuBounds[slot]);
                }
                if (casts && (!_gpuCasts[slot] || _gpuBounds[slot] != bounds))
                {
                    AddReport(bounds);
                }
                _gpuBounds[slot] = bounds;
                _gpuCasts[slot] = casts;
            }
            NativeArray<uint> uploads = _uploadWords.AsNativeArray();
            _uploads.SetData(uploads, 0, 0, batchRows * RowWords);

            _commands.Clear();
            _commands.SetComputeBufferParam(_shader, _scatterRowsKernel, ScatterUploadsId, _uploads);
            _commands.SetComputeBufferParam(_shader, _scatterRowsKernel, ScatterTargetId, _instances);
            _commands.SetComputeIntParam(_shader, ScatterTargetRowsId, _instances.count);
            for (int start = 0; start < writes; start += UploadBatchWrites)
            {
                int batch = Math.Min(writes - start, UploadBatchWrites);
                // Each dispatch reads its writes from the start of the buffer: move the batch there first.
                if (start > 0)
                {
                    _commands.SetBufferData(_uploads, uploads, start * 2 * RowWords, 0, batch * 2 * RowWords);
                }
                _commands.SetComputeIntParam(_shader, ScatterCountId, batch);
                _commands.DispatchCompute(_shader, _scatterRowsKernel, (batch + GroupSize - 1) / GroupSize, 1, 1);
            }
            Graphics.ExecuteCommandBuffer(_commands);
            if (_uploadWords.Length > KeptUploadWords)
            {
                _uploadWords.Dispose();
                _uploadWords = VgWords.Empty;
                // The command buffer keeps a copy of the batches until its next clear.
                _commands.Clear();
            }
            LastFlushUploads = count;
            _pendingUploads.RemoveFirst(ready);
        }

        private void ReportChanges()
        {
            Action<Bounds> sink = ChangeSink;
            if (sink != null)
            {
                foreach (Bounds bounds in _windJoinReports)
                {
                    InstanceShadowSplits.NotifyStaticCastersChanged(bounds, MovingCasterTexel, float.PositiveInfinity);
                }
            }
            _windJoinReports.Clear();
            int count = _reportCount;
            _reportCount = 0;
            if (count > 0 && sink != null)
            {
                if (count > MaximumReportsPerFlush)
                {
                    sink(_reportUnion);
                    LastFlushReports = 1;
                }
                else
                {
                    foreach (Bounds bounds in _firstReports)
                    {
                        sink(bounds);
                    }
                    LastFlushReports = count;
                }
            }
            _firstReports.Clear();
        }

        private void AddReport(Bounds bounds)
        {
            if (_reportCount == 0)
            {
                _reportUnion = bounds;
            }
            _reportUnion.Encapsulate(bounds);
            if (_reportCount < MaximumReportsPerFlush)
            {
                _firstReports.Add(bounds);
            }
            _reportCount++;
        }

        // The Looga Shadows caster scene logs the change for its dirty page trackers and level caches. Without a
        // caster scene, the level caches get the change directly.
        private static void ReportToShadows(Bounds bounds)
        {
            LoogaShadowCasterScene scene = LoogaShadowCasters.Scene;
            if (scene != null)
            {
                scene.Invalidate(bounds);
            }
            else
            {
                InstanceShadowSplits.NotifyStaticCastersChanged(bounds);
            }
        }
        #endregion

        #region Buffers
        private void EnsureBuffers()
        {
            if (_meshData == null)
            {
                _meshAllocator.Grow(MinimumMeshWords);
                _meshData = CreatePool(MinimumMeshWords);
            }
            if (_meshTable == null)
            {
                _meshTableSlots = MinimumMeshSlots;
                _meshTable = CreateRows(_meshTableSlots * MeshEntryWords, "Looga VG Mesh Table");
            }
        }

        // Writes the bin words of new material sets. A larger buffer gets the words of all live sets.
        private void UploadMaterialSets()
        {
            int capacity = Math.Max(16, _materialSets.Count) * MaterialSetWords;
            if (_materialBins == null || _materialBins.count < capacity)
            {
                // Read the old size first: a released buffer throws on count.
                int words = Math.Max(capacity, (_materialBins?.count ?? 0) * 2);
                _materialBins?.Release();
                _materialBins = new GraphicsBuffer(GraphicsBuffer.Target.Structured, words, 4)
                {
                    name = "Looga VG Material Bins"
                };
                _dirtySets.Clear();
                for (int set = 0; set < _materialSets.Count; set++)
                {
                    _dirtySets.Add(set);
                }
            }
            foreach (int set in _dirtySets)
            {
                MaterialSet materialSet = _materialSets[set];
                if (materialSet == null) continue;

                Array.Fill(_setWords, NoBin);
                uint maskedSlots = 0u;
                for (int slot = 0; slot < materialSet.Bins.Length && slot < VgMeshData.MaximumMaterials; slot++)
                {
                    int bin = materialSet.Bins[slot];
                    _setWords[slot] = bin < 0 ? NoBin : (uint)bin;
                    if (bin >= 0 && _binMasked[bin]) maskedSlots |= 1u << slot;
                }
                _setWords[MaskedSlotsWord] = maskedSlots;
                _materialBins.SetData(_setWords, 0, set * MaterialSetWords, MaterialSetWords);
            }
            _dirtySets.Clear();
        }

        private void GrowMeshData(int capacity)
        {
            GraphicsBuffer source = _meshData;
            _meshData = CreatePool(capacity);
            CopyRows(source, _meshData, _meshAllocator.Capacity);
            source.Release();
            _meshAllocator.Grow(capacity);
        }

        // Gives memory back when meshes go. When the end of the last used range is at most a quarter of the pool, the
        // pool shrinks to that end and 1/64 more (at least MinimumMeshWords). An empty pool keeps only the minimum. The
        // used ranges keep their offsets, so no mesh moves. A free range between used ranges stays in the pool.
        private void ShrinkMeshData()
        {
            if (_meshData == null || _pendingMeshes.Count > 0) return;

            int capacity = _meshAllocator.Capacity;
            int end = _meshAllocator.UsedEnd;
            if (capacity <= MinimumMeshWords || end > capacity / 4) return;

            long target = Math.Max(MinimumMeshWords, end + (long)end / 64);
            target = (target + ClusterWords - 1) / ClusterWords * ClusterWords;
            if (target >= capacity) return;

            GraphicsBuffer source = _meshData;
            _meshData = CreatePool((int)target);
            if (end > 0)
            {
                CopyRows(source, _meshData, end);
            }
            source.Release();
            _meshAllocator.Shrink((int)target);
        }

        private void GrowMeshTable(int slots)
        {
            GraphicsBuffer source = _meshTable;
            _meshTable = CreateRows(slots * MeshEntryWords, "Looga VG Mesh Table");
            CopyRows(source, _meshTable, _meshTableSlots * MeshEntryWords);
            source.Release();
            _meshTableSlots = slots;
        }

        private void ResizeInstanceBuffer()
        {
            GraphicsBuffer source = _instances;
            // Slots that the old buffer did not hold are free until their first upload.
            int firstNew = source == null ? 0 : WordCount(source) / InstanceWords;
            _instances = CreateRows(_instanceCapacity * InstanceWords, "Looga VG Instances");
            if (source != null)
            {
                CopyRows(source, _instances, WordCount(source));
                source.Release();
            }
            using var dead = new VgWords((_instanceCapacity - firstNew) * InstanceWords);
            for (int slot = 0; slot < _instanceCapacity - firstNew; slot++)
            {
                dead[slot * InstanceWords + 24] = DeadMesh;
            }
            if (dead.Length > 0)
            {
                _instances.SetData(dead.AsNativeArray(), 0, firstNew * InstanceWords, dead.Length);
            }
        }

        // Copies the rows of the words of a pool (CreatePool) on the GPU now. A later SetData of the target runs after the
        // copy.
        private void CopyRows(GraphicsBuffer source, GraphicsBuffer target, int words)
        {
            int rows = RowAligned(words) / RowWords;
            _commands.Clear();
            _commands.SetComputeBufferParam(_shader, _copyRowsKernel, CopySourceRowsId, source);
            _commands.SetComputeBufferParam(_shader, _copyRowsKernel, CopyTargetRowsId, target);
            for (int start = 0; start < rows; start += MaximumGroups * GroupSize)
            {
                int count = Math.Min(rows - start, MaximumGroups * GroupSize);
                _commands.SetComputeIntParam(_shader, CopyStartId, start);
                _commands.SetComputeIntParam(_shader, CopyCountId, count);
                _commands.DispatchCompute(_shader, _copyRowsKernel, (count + GroupSize - 1) / GroupSize, 1, 1);
            }
            Graphics.ExecuteCommandBuffer(_commands);
        }

        // The mesh pool: 16-byte rows only (see the class remarks), so its structured view covers the whole buffer.
        private static GraphicsBuffer CreatePool(int words)
        {
            return new GraphicsBuffer(GraphicsBuffer.Target.Structured, Math.Max(1, RowAligned(words) / RowWords),
                RowWords * 4) { name = "Looga VG Mesh Data" };
        }

        // A buffer of 32-bit words read as 16-byte rows (see the class remarks). The word count is a multiple of 4 (all
        // callers pass whole rows). Structured only: Unity 6.7 warns that a buffer with raw and structured targets can be
        // bound only as a ByteAddressBuffer on Direct3D, and a structured view of such a buffer from 1 GiB is wrong.
        private static GraphicsBuffer CreateRows(int words, string name)
        {
            return new GraphicsBuffer(GraphicsBuffer.Target.Structured,
                Math.Max(1, RowAligned(words) / RowWords), RowWords * 4) { name = name };
        }

        private static int WordCount(GraphicsBuffer buffer)
        {
            return buffer.count * buffer.stride / 4;
        }

        private static void WriteVector(uint[] words, int start, Vector3 value, float w)
        {
            words[start] = FloatBits(value.x);
            words[start + 1] = FloatBits(value.y);
            words[start + 2] = FloatBits(value.z);
            words[start + 3] = FloatBits(w);
        }

        private static void WriteVector4(uint[] words, int start, Vector4 value)
        {
            words[start] = FloatBits(value.x);
            words[start + 1] = FloatBits(value.y);
            words[start + 2] = FloatBits(value.z);
            words[start + 3] = FloatBits(value.w);
        }

        private static uint FloatBits(float value)
        {
            return (uint)BitConverter.SingleToInt32Bits(value);
        }

        private static float BitsFloat(uint bits)
        {
            return BitConverter.Int32BitsToSingle((int)bits);
        }
        #endregion

        #region Lifetime
        /// <summary>Releases the GPU buffers. The default scene lives for the whole session.</summary>
        public void Dispose()
        {
            if (_disposed) return;

            _disposed = true;
            _wind.Dispose();
            _windCandidateBuffer?.Release();
            _windCandidateBuffer = null;
            _meshData?.Release();
            _meshTable?.Release();
            _instances?.Release();
            _materialBins?.Release();
            _uploads?.Release();
            ReleaseRangeBuffers();
            ReleaseChunkBuffers();
            ReleaseStreamingBuffers();
            ReleasePropertyBuffers();
            ReleaseNearest();
            ReleaseHeights();
            _commands.Release();
            _uploadWords.Dispose();
            _uploadWords = VgWords.Empty;
            _meshData = null;
            _meshTable = null;
            _instances = null;
            _materialBins = null;
            _uploads = null;
        }

        private static void DisposeDefault()
        {
            Application.quitting -= DisposeDefault;
            AppDomain.CurrentDomain.DomainUnload -= OnDomainUnload;
            s_Default?.Dispose();
            s_Default = null;
        }

        private static void OnDomainUnload(object sender, EventArgs arguments)
        {
            VgScene scene = s_Default;
            DisposeDefault();
            scene?.FreeInstanceLists();
        }

        // Frees the native lists of the instances now. Dispose does not do this, because objects that close after the scene
        // still remove their instances. At a domain unload no such object is left.
        private void FreeInstanceLists()
        {
            _instanceMeshSlots.Dispose();
            _instanceMaterialSets.Dispose();
            _worldBounds.Dispose();
            _shadowDistances.Dispose();
            _uploadQueued.Dispose();
            _gpuBounds.Dispose();
            _gpuCasts.Dispose();
            _gpuLive.Dispose();
            _chunkPlaces.Dispose();
            _chunkSlots.Dispose();
            _rangeOfSlot.Dispose();
            _pendingUploads.Dispose();
            _wind.FreeInstanceLists();
            if (_records != VgWords.Empty) _records.Dispose();
            _records = VgWords.Empty;
        }
        #endregion
    }
}
