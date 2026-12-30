using System;
using System.Collections.Generic;
using System.Runtime.CompilerServices;
using System.Threading;
using System.Threading.Tasks;
using LoogaSoft.NativeMemory;
using UnityEngine;
using UnityEngine.Rendering;

namespace LoogaSoft.VirtualGeometry
{
    /// <summary>
    /// The skeleton wind of virtual geometry as skinning (WIND_VG_PLAN.md, as Unreal Nanite skinning). An instance whose
    /// materials carry a Looga wind skeleton (keyword _LOOGA_WIND_SKELETON) is a wind instance (VgScene.WindFlag). Its
    /// mesh keeps the skeleton element of each vertex in UV channel 1 as an index channel
    /// (<see cref="VgMeshRule.GetBuildSettings(bool, Vector2)"/>). Each frame, before the rasters of a camera,
    /// LoogaVgWind.compute writes a bone palette for the wind instances that move, and every virtual geometry position
    /// site applies it (LoogaVgWind.hlsl).
    /// <para>
    /// Bones: the skeleton elements that the mesh uses and their ancestors (the compact range of the mesh, not the whole
    /// skeleton of its group), in level order, so the bones up to a level are a prefix. Bone level of detail: a level
    /// moves only while its largest displacement covers at least <see cref="PixelThreshold"/> pixels (the 1 pixel rule of
    /// the cluster error); the vertices of deeper bones take the bone of their ancestor at the cut level. An instance
    /// without a moving level keeps its rest pose and writes no palette.
    /// </para>
    /// <para>
    /// Ranges (VgScene.AddRange, stage F 8c, Epic Dynamic Wind shape): the instances of a range share the phase-slice
    /// palettes of their wind mesh (<see cref="Slices"/> instance phases over three turns, at strength 1). A range moves
    /// while its mesh can move one pixel from a camera at its bounds. Each slot of a moving range gets state rows each
    /// frame (wind direction, strength, slice coordinate, cut level), and the position sites blend two slices. The axes
    /// come from the wind of the slot, so they are exact (Epic uses yaw slices).
    /// </para>
    /// </summary>
    internal sealed class VgWind : IDisposable
    {
        internal const int MeshRows = 8;
        internal const int RestRows = 3;
        internal const int EntryRows = 2;
        internal const int HeaderEntries = 2;
        internal const int MaximumElements = 4096;
        internal const ushort NoBone = 0xFFFF;
        // The phase slices of a range wind mesh (three turns of 16 slices) and the state rows of a range slot
        // (LoogaVgWind.hlsl VG_WIND_SLICES, VG_WIND_STATE_ROWS). Inactive: no state (a range at rest) and the cut of a
        // slot at rest.
        internal const int Slices = 48;
        internal const int SlicesPerTurn = 16;
        internal const int StateRows = 2;
        internal const uint Inactive = 0xFFFFFFFFu;
        private const int Group = 64;
        private const int MaximumGroupRow = 65535;
        private const int MinimumStateSlots = 1 << 12;
        private const long NeverFrame = long.MinValue / 4;
        private const int MinimumPaletteEntries = 1 << 16;
        private const int MaximumPaletteEntries = 1 << 22;
        // The palette starts at 16 MB. A camera in the dense jungle of Kubera World needs about a tenth of it.
        private const int InitialPaletteEntries = 1 << 19;

        private static readonly int SkeletonId = Shader.PropertyToID("_WindSkeleton");
        private static readonly int GridId = Shader.PropertyToID("_WindSkeletonGrid");
        private static readonly int AngleId = Shader.PropertyToID("_WindSkeletonAngle");
        private static readonly int FrequencyId = Shader.PropertyToID("_WindSkeletonFrequency");
        private static readonly int ParamsId = Shader.PropertyToID("_WindSkeletonParams");
        private static readonly int WindParamsId = Shader.PropertyToID("_WindParams");
        private static readonly int WindDirectionId = Shader.PropertyToID("_WindDirection");
        private static readonly int WindTimeId = Shader.PropertyToID("_WindTime");
        private static readonly int InteractionParamsId = Shader.PropertyToID("_InteractionParams");
        private static readonly int FieldGustId = Shader.PropertyToID("_LoogaFieldGust");
        private static readonly int FieldDirectionId = Shader.PropertyToID("_LoogaFieldDirection");
        // The wind field strength is at most |_LoogaFieldGust.x| (VegetationField: the gust front is in [0, 1]), 1 without
        // a field. A small margin covers float rounding.
        private const float StrengthMargin = 1.02f;
        // A dynamic instance leaves the set only below this share of the pixel threshold (no flicker at the border).
        private const float LeaveShare = 0.8f;
        // The wind mesh of an instance in the GPU list that goes back to rest. Keep the same as VG_WIND_REST.
        private const uint RestMesh = 0xFFFFFFFFu;
        // The shadow of a part follows the wind when the part moves at least this fast for the camera, in radians per second
        // (about half a degree). A giant tree moves far but slowly, so its shadow stands still except beside its crown.
        // Internal for comparisons.
        internal static float MinimumShadowSpeed = 0.01f;

        /// <summary>
        /// True (default): a plant and its shadow share one wind distance, as the World Position Offset disable distance of
        /// Unreal. Within it both move, past it both rest, so the leaves do not move through a shadow that stands still. The
        /// motion fades out over the last part of the distance. False: the plants move at any distance, and their shadows
        /// only within <see cref="ShadowDistance"/> (comparisons).
        /// </summary>
        public static bool MatchShadowDistance { get; set; } = true;

        /// <summary>The wind distance of the grass and small plants (ranges), and the smallest of an instance, in meters.</summary>
        public static float PlantDistance { get; set; } = 40f;

        /// <summary>
        /// The largest wind distance of an instance that is not a giant, in meters (the trees of the jungle sample of Unreal:
        /// 180).
        /// </summary>
        public static float TreeDistance { get; set; } = 180f;

        /// <summary>
        /// The wind distance of the giant trees (<see cref="GiantRadius"/>), in meters from the center. As the disable distance
        /// of each component in Unreal: their moving shadows cost the most (Kubera World 2026-12-21, forest view at 4K: two
        /// giants about half of the moving shadows of all trees within 180 m).
        /// </summary>
        public static float GiantDistance { get; set; } = 60f;

        // An instance with at least this radius in meters is a giant.
        private const float GiantRadius = 50f;

        /// <summary>The largest wind distance of any plant, in meters.</summary>
        internal static float LargestDistance => Mathf.Max(TreeDistance, Mathf.Max(PlantDistance, GiantDistance));

        /// <summary>
        /// True (default): the shadows of trees past <see cref="ShadowPoseDistance"/> stand still in the rest pose and stay in the cached
        /// pages, and each pixel of a tree takes the shadow of its place in that pose (LoogaVgShadowPose.hlsl), so the trees sway to
        /// <see cref="TreeDistance"/> without a shadow that draws each frame. Needs <see cref="MatchShadowDistance"/> and
        /// <see cref="WritesShadowPoses"/>. False: the shadows of all swaying trees draw each frame.
        /// </summary>
        public static bool RestShadows { get; set; } = true;

        /// <summary>
        /// True while the shading of the present camera writes the way of each pixel to its shadow pose (VgCameraRenderer sets it
        /// before <see cref="Record"/>). Without it, leaves would move through a shadow that stands still.
        /// </summary>
        internal static bool WritesShadowPoses { get; set; }

        /// <summary>The distance in meters, from the pivot, within which the shadow of a tree follows its leaves with <see cref="RestShadows"/>.</summary>
        public static float ShadowPoseDistance { get; set; } = VgCameraRenderer.StillShadowDistance;

        /// <summary>
        /// The distance in meters within which the shadows of grass and small plants (ranges) follow their leaves with
        /// <see cref="RestShadows"/>. Between it and <see cref="PlantDistance"/> the leaves sway and take the shadow of their rest pose.
        /// </summary>
        public static float PlantShadowDistance { get; set; } = VgCameraRenderer.StillShadowDistance;

        internal static bool UsesRestShadows => MatchShadowDistance && RestShadows && WritesShadowPoses;

        /// <summary>
        /// True when each pixel takes the shadow of its place in the shadow pose. The hold needs it also when the shadows of all
        /// trees move, and from before its start, so nothing changes at that moment.
        /// </summary>
        internal static bool UsesShadowPoses => UsesRestShadows ||
            MatchShadowDistance && WritesShadowPoses && (VgCameraRenderer.HoldShadowsWhenFast || HoldMotion < 1f);

        /// <summary>
        /// The share of the wind motion in the shadows of the present camera (<see cref="VgShadowHold.Motion"/>). VgCameraRenderer sets it
        /// before <see cref="Record"/>.
        /// </summary>
        internal static float HoldMotion { get; set; } = 1f;

        /// <summary>
        /// The share of the patches whose shadows can draw each frame for the present camera (<see cref="VgShadowHold.Moving"/>).
        /// VgCameraRenderer sets it before <see cref="Record"/>.
        /// </summary>
        internal static float HoldMoving { get; set; } = 1f;

        // The patches that the hold moves together, in meters. All plants of a place go in one frame, so its pages draw again once.
        private const float HoldCellSize = 16f;
        // The shadow pose distance when the shadows of all trees move: past every plant.
        private const float NoShadowPoseDistance = 1e5f;

        /// <summary>True when the shadows of the ranges stop before their leaves.</summary>
        internal static bool UsesPlantShadowDistance => UsesRestShadows && PlantShadowDistance < PlantDistance;

        /// <summary>The largest distance of a range slot whose shadow draws each frame, in meters.</summary>
        internal static float ActivePlantShadowDistance => UsesPlantShadowDistance ? PlantShadowDistance : PlantDistance;

        /// <summary>The largest distance of a plant whose shadow draws each frame, in meters.</summary>
        internal static float LargestShadowDistance => UsesRestShadows ? Mathf.Max(ActivePlantShadowDistance, ShadowPoseDistance) : LargestDistance;

        // A giant sways as the other trees when its shadow can stand still.
        private static float ActiveGiantDistance => UsesRestShadows ? Mathf.Max(TreeDistance, GiantDistance) : GiantDistance;

        // The wind distance of an instance for each meter of its radius, between PlantDistance and TreeDistance: a tree of 10 m
        // moves to 100 m, a bush of 4 m to 40 m.
        private const float DistancePerRadius = 20f;
        // The parts of a skeleton (MovingPart): the cells along the largest side of the skeleton, and the sample spacing
        // along an element as a share of a cell.
        private const int PartCells = 24;
        private const float PartSampleShare = 0.5f;
        private const int MaximumPartSamples = 16;

        private static readonly int DistancesId = Shader.PropertyToID("_VgWindDistances");
        private static readonly int ShadowPoseId = Shader.PropertyToID("_VgWindShadowPose");
        private static readonly int PlantShadowDistanceId = Shader.PropertyToID("_VgWindPlantShadowDistance");
        private static readonly int ShadowHeldId = Shader.PropertyToID("_VgWindShadowHeld");
        private static readonly int GiantsId = Shader.PropertyToID("_VgWindGiants");
        private static readonly int InstancesId = Shader.PropertyToID("_VgWindInstances");
        private static readonly int PaletteId = Shader.PropertyToID("_VgWindPalette");
        private static readonly int MeshesId = Shader.PropertyToID("_VgWindMeshes");
        private static readonly int MapsId = Shader.PropertyToID("_VgWindMaps");
        private static readonly int RestId = Shader.PropertyToID("_VgWindRest");
        private static readonly int CountersId = Shader.PropertyToID("_VgWindCounters");
        private static readonly int ListId = Shader.PropertyToID("_VgWindList");
        private static readonly int ListCountId = Shader.PropertyToID("_VgWindListCount");
        private static readonly int ActiveId = Shader.PropertyToID("_VgWindActive");
        private static readonly int ArgsId = Shader.PropertyToID("_VgWindArgs");
        private static readonly int CameraId = Shader.PropertyToID("_VgWindCamera");
        private static readonly int PixelsId = Shader.PropertyToID("_VgWindPixels");
        private static readonly int CapacityId = Shader.PropertyToID("_VgWindCapacity");
        private static readonly int TimeId = Shader.PropertyToID("_VgWindTime");
        private static readonly int MotionId = Shader.PropertyToID("_VgWindMotion");
        private static readonly int PreviousTimeId = Shader.PropertyToID("_VgWindPreviousTime");
        private static readonly int PreviousTurnsId = Shader.PropertyToID("_VgWindPreviousTurns");
        private static readonly int PreviousSlicesId = Shader.PropertyToID("_VgWindPreviousSlices");
        private static readonly int MeshRowsId = Shader.PropertyToID("_VgMeshRows");
        private static readonly int MeshTableRowsId = Shader.PropertyToID("_VgMeshTableRows");
        private static readonly int RangeStatesId = Shader.PropertyToID("_VgWindRangeStates");
        private static readonly int SlicesId = Shader.PropertyToID("_VgWindSlices");
        private static readonly int SliceMeshesId = Shader.PropertyToID("_VgWindSliceMeshes");
        private static readonly int SliceMeshCountId = Shader.PropertyToID("_VgWindSliceMeshCount");
        private static readonly int MovingId = Shader.PropertyToID("_VgWindMoving");
        private static readonly int MovingCountId = Shader.PropertyToID("_VgWindMovingCount");

        // The wind field and interaction globals (VegetationWindField.hlsl, VegetationInteraction.hlsl): the compute
        // pass gets copies, so it reads the values that the mesh draws of this frame read.
        private static readonly string[] FieldVectors = { "_LoogaFieldDirection", "_LoogaFieldGust", "_LoogaFieldWave" };
        private static readonly string[] FieldArrays8 = { "_LoogaFieldPositions", "_LoogaFieldDirections" };
        private static readonly string[] FieldArrays16 = { "_LoogaInteractionSpheres", "_LoogaInteractionStrengths" };
        private static readonly string[] FieldInts = { "_LoogaFieldVolumeCount", "_LoogaInteractionCount" };
        // Their values of the last frame, for the motion vectors.
        private static readonly string[] PreviousFieldVectors =
        {
            "_LoogaFieldPreviousDirection", "_LoogaFieldPreviousGust", "_LoogaFieldPreviousWave"
        };
        private static readonly string[] PreviousFieldArrays8 = { "_LoogaFieldPreviousPositions", "_LoogaFieldPreviousDirections" };
        private static readonly string[] PreviousFieldArrays16 =
        {
            "_LoogaInteractionPreviousSpheres", "_LoogaInteractionPreviousStrengths"
        };
        private static readonly string[] PreviousFieldInts =
        {
            "_LoogaFieldPreviousVolumeCount", "_LoogaInteractionPreviousCount"
        };

        /// <summary>The bones and tables of one mesh with one wind material.</summary>
        internal sealed class WindMesh
        {
            public VgMeshData Data;
            public Material Material;
            public int Index;
            // The place in _meshSlots. It does not change while the mesh lives.
            public int Slot;
            public int References;
            public int GridWidth;
            public int GridHeight;
            public int BoneCount;
            public readonly int[] Prefix = new int[3];
            public uint[] Map;
            public Vector4[] Rest;
            public Vector4 Reach;
            // Where the skeleton moves (BuildParts).
            public MovingPart[] Parts = Array.Empty<MovingPart>();
            // The largest move of a vertex by one level (MaxLevelMove) and by all levels (MaxMove) at the strongest wind,
            // and the interaction offset, in object meters (VgWind.UpdateDynamic).
            public float MaxLevelMove;
            public float MaxMove;
            public float Interaction;
            public int MapStart;
            public int RestStart;
            // The ranges that use the mesh, those of them that move, and the first entry of its phase slices (LayoutSlices).
            public int RangeReferences;
            public int MovingRanges;
            public int SliceStart;
        }

        /// <summary>
        /// One cell of a wind skeleton: the object space box of its element samples, and for each level the largest arm, the
        /// distance in object meters that a sample moves for each radian of the level angle.
        /// </summary>
        internal struct MovingPart
        {
            public Bounds Box;
            public Vector4 Arms;
        }

        /// <summary>
        /// The wind of a range as its entry holds it (VgScene.SetRangeWind). A range without a state start is at rest.
        /// </summary>
        internal readonly struct RangeWind : IEquatable<RangeWind>
        {
            public static readonly RangeWind None = new(0, -1, 0f, 0, false);

            /// <summary>The wind mesh (index of the mesh rows).</summary>
            public readonly int Mesh;
            /// <summary>The state entry of the first slot (<see cref="StateRows"/> rows each), or -1 at rest.</summary>
            public readonly int StateStart;
            /// <summary>The largest move of a vertex at the strongest wind, in object space meters.</summary>
            public readonly float Reach;
            /// <summary>The first phase slice entry of the wind mesh.</summary>
            public readonly int SliceStart;
            /// <summary>True when the range is in the shadow dynamic set.</summary>
            public readonly bool Dynamic;

            public RangeWind(int mesh, int stateStart, float reach, int sliceStart, bool dynamic)
            {
                Mesh = mesh;
                StateStart = stateStart;
                Reach = reach;
                SliceStart = sliceStart;
                Dynamic = dynamic;
            }

            public bool Equals(RangeWind other)
            {
                return Mesh == other.Mesh && StateStart == other.StateStart && Reach.Equals(other.Reach) &&
                    SliceStart == other.SliceStart && Dynamic == other.Dynamic;
            }

            public override bool Equals(object other) => other is RangeWind wind && Equals(wind);

            public override int GetHashCode() => HashCode.Combine(Mesh, StateStart, Reach, SliceStart, Dynamic);
        }

        // A wind range: its mesh and the moving and dynamic sets (UpdateRanges). Frames: the last frame that a camera
        // wanted it to move, and to move within ShadowDistance.
        private sealed class WindRange
        {
            public int Handle;
            public int Index;
            public WindMesh Mesh;
            public Bounds Bounds;
            public int SlotCapacity;
            public float MaximumScale;
            public long MovingFrame = NeverFrame;
            public long NearFrame = NeverFrame;
            public bool Moving;
            public bool Dynamic;
            public int StateStart = -1;
            public RangeWind Written = RangeWind.None;
        }

        private readonly Dictionary<(VgMeshData, Material), WindMesh> _meshes = new();
        private readonly List<WindMesh> _meshList = new();
        private readonly HashSet<(VgMeshData, Material)> _refused = new();
        private readonly List<WindMesh> _meshSlots = new();
        private readonly Stack<int> _freeMeshSlots = new();
        // The slot + 1 of the wind mesh of each instance, 0 without one (InstanceMesh).
        private readonly LoogaArray<int> _instanceMeshSlots = new("VG wind meshes");
        private readonly LoogaArray<int> _listIndex = new("VG wind list places");
        // The shadow dynamic set (VgScene.WindDynamicFlag): per instance, the last frame that a camera wanted it to move,
        // and whether it is in the set.
        private readonly LoogaArray<int> _wantedFrames = new("VG wind frames");
        private readonly LoogaArray<bool> _dynamic = new("VG wind moving");
        private readonly LoogaList<int> _list = new("VG wind list");
        // The instances in the dynamic set, and the slot of each instance in it (-1: not in the set).
        private readonly List<int> _dynamicList = new();
        private readonly LoogaArray<int> _dynamicSlot = new("VG wind moving places");
        // The wind instances in cells of the ground plane (x, z) by the center of their world bounds, so that the dynamic
        // set tests only the instances near a camera and the instances in the set (UpdateDynamic), not every wind
        // instance each frame. An instance takes its cell at the next update after it is tracked or moved.
        private const float CellSize = 32f;
        private readonly Dictionary<(int, int), Cell> _cells = new();
        private readonly LoogaArray<(int, int)> _cellKey = new("VG wind cells");
        private readonly LoogaArray<int> _cellSlot = new("VG wind cell places");
        private readonly LoogaList<int> _unplaced = new("VG wind new instances");
        // The largest reach (bounds extents length) of a placed instance: the cell search margin.
        private float _largestReach;
        private readonly List<int> _candidates = new();
        // The instances that can move for the camera of the latest Record, their bits by instance slot, the palette entries that
        // they need at full depth, and the words of the GPU list (UploadList).
        private List<int> _near = new();
        private List<int> _lastNear = new();
        private ulong[] _nearBits = Array.Empty<ulong>();
        private long _nearEntryBound;
        private uint[] _listWords = Array.Empty<uint>();
        private int _listCount;
        // The palette entries that all wind instances need at full depth (the palette size bound).
        private long _entryBound;
        private bool _staticDirty;
        private readonly Dictionary<int, WindRange> _ranges = new();
        private readonly List<WindRange> _rangeList = new();
        // The state entries of the slots of the moving ranges (one block for each moving range).
        private readonly VgRangeAllocator _stateSlots = new(0);
        private uint[] _sliceMeshWords = Array.Empty<uint>();
        private uint[] _movingWords = Array.Empty<uint>();
        private int _sliceMeshCount;
        private int _sliceEntries;
        private int _sliceGroups;
        private int _movingCount;

        private ComputeShader _shader;
        private int _resetKernel = -1;
        private int _selectKernel = -1;
        private int _argsKernel = -1;
        private int _paletteKernel = -1;
        private int _countKernel = -1;
        private int _slicesKernel = -1;
        private int _rangeStatesKernel = -1;
        private GraphicsBuffer _instances;
        private GraphicsBuffer _palette;
        private GraphicsBuffer _meshRows;
        private GraphicsBuffer _maps;
        private GraphicsBuffer _rest;
        private GraphicsBuffer _counters;
        private GraphicsBuffer _listBuffer;
        private GraphicsBuffer _active;
        private GraphicsBuffer _args;
        private GraphicsBuffer _placeholderRows;
        private GraphicsBuffer _placeholderMaps;
        private GraphicsBuffer _rangeStates;
        private GraphicsBuffer _slices;
        private GraphicsBuffer _sliceMeshes;
        private GraphicsBuffer _moving;
        // The angles of the last frame (LoogaVgMotion.hlsl). Made for the first camera that needs motion vectors.
        private GraphicsBuffer _previousTurns;
        private GraphicsBuffer _previousSlices;
        private GraphicsBuffer _placeholderTurns;
        private bool _motion;
        private uint[] _meshWords = Array.Empty<uint>();
        private int _paletteEntries;
        private int _paletteNeed;
        private bool _readbackPending;
        private int _readbackFrame;
        private bool _disposed;

        /// <summary>
        /// The smallest displacement in pixels that moves a skeleton level (the bone level of detail). 1 pixel, as the
        /// cluster error.
        /// </summary>
        public float PixelThreshold { get; set; } = 1f;

        /// <summary>The wind instances (instances whose materials carry a wind skeleton).</summary>
        public int InstanceCount => _list.Count;

        /// <summary>The wind ranges (ranges whose materials carry a wind skeleton).</summary>
        public int RangeCount => _rangeList.Count;

        /// <summary>True without wind instances and wind ranges.</summary>
        public bool IsEmpty => _list.Count == 0 && _rangeList.Count == 0;

        /// <summary>The moving wind ranges (their slots get wind state each frame).</summary>
        public int MovingRangeCount { get; private set; }

        /// <summary>The wind ranges in the shadow dynamic set.</summary>
        public int DynamicRangeCount { get; private set; }

        /// <summary>The slots of the moving ranges (the threads of VgWindRangeStates).</summary>
        public int MovingSlotCount => _stateSlots.Used;

        /// <summary>The wind meshes (mesh and wind material pairs).</summary>
        public int MeshCount => _meshList.Count;

        /// <summary>The palette capacity in entries (it grows when the instances need more).</summary>
        public int PaletteCapacity => _paletteEntries;

        /// <summary>The palette entries (bones and instance headers) of the latest readback.</summary>
        public int LastPaletteEntries { get; private set; }

        /// <summary>The moving wind instances of the latest readback.</summary>
        public int LastMovingInstances { get; private set; }

        /// <summary>
        /// The camera distance in meters within which the shadows of moving wind instances follow the motion
        /// (LoogaShadowCasterViews.WindCacheDistance, set by the shadow caster each frame). Farther, a moving instance stays
        /// out of the dynamic set and caches with frozen motion, as Unreal's material position invalidation range.
        /// </summary>
        public float ShadowDistance { get; set; }

        /// <summary>The wind instances in the shadow dynamic set (VgScene.WindDynamicFlag).</summary>
        public int DynamicCount { get; private set; }

        /// <summary>The wind instances past the palette capacity in the latest readback (they keep their rest pose).</summary>
        public int LastOverflow { get; private set; }

        /// <summary>
        /// The threshold step of the latest readback: the 1 pixel rule ran at PixelThreshold x 2^step so that the moving
        /// instances fit the palette (0 when they fit at the threshold).
        /// </summary>
        public int LastThresholdStep { get; private set; }

        /// <summary>The bone count of each wind mesh, for reports.</summary>
        public IEnumerable<(VgMeshData Mesh, Material Material, int Bones, int[] Prefix)> Meshes
        {
            get
            {
                foreach (WindMesh mesh in _meshList) yield return (mesh.Data, mesh.Material, mesh.BoneCount, mesh.Prefix);
            }
        }

        /// <summary>True for a material with a Looga wind skeleton (<see cref="VgMaterials.HasWindSkeleton"/>).</summary>
        public static bool IsWindMaterial(Material material)
        {
            return VgMaterials.HasWindSkeleton(material);
        }

        #region Instances
        /// <summary>
        /// Tracks the wind of an instance (after VgScene.Add or SetMaterials). True when it is a wind instance.
        /// </summary>
        public bool Track(int handle, VgMeshData data, Material[] materials)
        {
            Material material = FindWindMaterial(materials);
            // The new wind mesh first: an instance that keeps its wind mesh must not release it and build it again.
            WindMesh mesh = material != null ? Acquire(data, material) : null;
            Untrack(handle);
            if (mesh == null) return false;

            Track(handle, mesh);
            return true;
        }

        /// <summary>Tracks the wind of a new instance with the mesh and the materials of a live instance.</summary>
        public void TrackAs(int handle, int live)
        {
            WindMesh mesh = live < _instanceMeshSlots.Length ? InstanceMesh(live) : null;
            if (mesh == null) return;

            mesh.References++;
            Track(handle, mesh);
        }

        private void Track(int handle, WindMesh mesh)
        {
            if (handle >= _instanceMeshSlots.Length)
            {
                int capacity = Math.Max(256, Math.Max(handle + 1, _instanceMeshSlots.Length * 2));
                int old = _listIndex.Length;
                _instanceMeshSlots.Resize(capacity);
                _listIndex.Resize(capacity);
                _wantedFrames.Resize(capacity);
                _dynamic.Resize(capacity);
                _dynamicSlot.Resize(capacity);
                _cellKey.Resize(capacity);
                _cellSlot.Resize(capacity);
                _listIndex.AsSpan().Slice(old).Fill(-1);
                _dynamicSlot.AsSpan().Slice(old).Fill(-1);
                _cellSlot.AsSpan().Slice(old).Fill(-1);
            }
            _instanceMeshSlots[handle] = mesh.Slot + 1;
            _entryBound += HeaderEntries + mesh.BoneCount;
            _listIndex[handle] = _list.Count;
            _list.Add(handle);
            _unplaced.Add(handle);
        }

        /// <summary>The bounds of a wind instance changed (VgScene.SetTransform): it takes its cell again.</summary>
        public void Moved(int handle)
        {
            if (handle < 0 || handle >= _instanceMeshSlots.Length || _instanceMeshSlots[handle] == 0) return;

            RemoveFromCell(handle);
            _unplaced.Add(handle);
        }

        /// <summary>Stops the wind of an instance (VgScene.Remove).</summary>
        public void Untrack(int handle)
        {
            if (handle < 0 || handle >= _instanceMeshSlots.Length || _instanceMeshSlots[handle] == 0) return;

            WindMesh mesh = InstanceMesh(handle);
            _entryBound -= HeaderEntries + mesh.BoneCount;
            Release(mesh);
            _instanceMeshSlots[handle] = 0;
            int index = _listIndex[handle];
            int last = _list[_list.Count - 1];
            _list[index] = last;
            _listIndex[last] = index;
            _list.RemoveLast();
            _listIndex[handle] = -1;
            if (_dynamic[handle]) DynamicCount--;
            _dynamic[handle] = false;
            SetInDynamicList(handle, false);
            RemoveFromCell(handle);
            _wantedFrames[handle] = 0;
        }

        // The wind mesh of an instance, or null for an instance without wind.
        private WindMesh InstanceMesh(int handle)
        {
            int slot = _instanceMeshSlots[handle];
            return slot > 0 ? _meshSlots[slot - 1] : null;
        }

        /// <summary>The first material with a Looga wind skeleton, or null.</summary>
        internal static Material FindWindMaterial(Material[] materials)
        {
            foreach (Material material in materials)
            {
                if (IsWindMaterial(material)) return material;
            }
            return null;
        }

        /// <summary>
        /// Tracks the wind of a range (after VgScene.AddRange). True when it is a wind range. bounds: the world bounds of
        /// the range. maximumScale: the largest instance scale.
        /// </summary>
        public bool TrackRange(int handle, VgMeshData data, Material[] materials, Bounds bounds, int slotCapacity,
            float maximumScale)
        {
            UntrackRange(handle);
            Material material = FindWindMaterial(materials);
            if (material == null) return false;

            WindMesh mesh = Acquire(data, material);
            if (mesh == null) return false;

            mesh.RangeReferences++;
            var range = new WindRange
            {
                Handle = handle,
                Index = _rangeList.Count,
                Mesh = mesh,
                Bounds = bounds,
                SlotCapacity = slotCapacity,
                MaximumScale = maximumScale
            };
            _ranges.Add(handle, range);
            _rangeList.Add(range);
            return true;
        }

        /// <summary>Stops the wind of a range (VgScene.RemoveRange). Its entry leaves with the range.</summary>
        public void UntrackRange(int handle)
        {
            if (!_ranges.Remove(handle, out WindRange range)) return;

            if (range.Moving) SetMoving(range, false);
            if (range.Dynamic) DynamicRangeCount--;
            range.Mesh.RangeReferences--;
            Release(range.Mesh);
            WindRange last = _rangeList[^1];
            _rangeList[range.Index] = last;
            last.Index = range.Index;
            _rangeList.RemoveAt(_rangeList.Count - 1);
        }

        /// <summary>The data of a mesh that a wind mesh holds, or null.</summary>
        internal VgMeshData FindData(Hash128 hash)
        {
            foreach (WindMesh mesh in _meshList)
            {
                if (mesh.Data.SourceHash == hash) return mesh.Data;
            }
            return null;
        }

        private WindMesh Acquire(VgMeshData data, Material material)
        {
            if (data == null)
            {
                Debug.LogWarning($"Looga Virtual Geometry: '{material.name}' keeps the rest pose on virtual geometry: the scene " +
                    "released the mesh data after the upload. Give the mesh to VgScene.SetMaterials.");
                return null;
            }
            var key = (data, material);
            if (_meshes.TryGetValue(key, out WindMesh mesh))
            {
                mesh.References++;
                return mesh;
            }
            if (_refused.Contains(key)) return null;

            string issue = Build(data, material, out mesh);
            if (issue != null)
            {
                _refused.Add(key);
                Debug.LogWarning($"Looga Virtual Geometry: '{material.name}' keeps the rest pose on virtual geometry: {issue}");
                return null;
            }
            mesh.References = 1;
            mesh.Index = _meshList.Count;
            if (_freeMeshSlots.TryPop(out mesh.Slot))
            {
                _meshSlots[mesh.Slot] = mesh;
            }
            else
            {
                mesh.Slot = _meshSlots.Count;
                _meshSlots.Add(mesh);
            }
            _meshes.Add(key, mesh);
            _meshList.Add(mesh);
            _staticDirty = true;
            return mesh;
        }

        private void Release(WindMesh mesh)
        {
            if (--mesh.References > 0) return;

            _meshes.Remove((mesh.Data, mesh.Material));
            int index = mesh.Index;
            WindMesh last = _meshList[^1];
            _meshList[index] = last;
            last.Index = index;
            _meshList.RemoveAt(_meshList.Count - 1);
            _meshSlots[mesh.Slot] = null;
            _freeMeshSlots.Push(mesh.Slot);
            _staticDirty = true;
        }
        #endregion

        #region Build
        // The inputs of a wind mesh build: the skeleton grid, the UV1 field of the skeleton element, and the skeleton
        // texture pixels.
        private struct BuildInputs
        {
            public int Width;
            public int Height;
            public int ElementCount;
            public int Component;
            public VgVertexField Uv1;
            public float Step;
            public Color[] Pixels;
            public int TextureWidth;
        }

        // The bones of a mesh: the skeleton elements of its vertices (decoded from the index channel UV1) and their
        // ancestors, in level order; the element map, the rest skeleton and the reach of each level.
        internal static string Build(VgMeshData data, Material material, out WindMesh mesh)
        {
            mesh = null;
            string issue = ReadInputs(data, material, out BuildInputs inputs);
            if (issue != null) return issue;

            issue = ReadSource(data, material, inputs, out bool[] used, out Vector4 reach);
            if (issue != null) return issue;

            int width = inputs.Width;
            int height = inputs.Height;
            int elementCount = inputs.ElementCount;
            Color[] pixels = inputs.Pixels;
            int textureWidth = inputs.TextureWidth;
            int Parent(int element)
            {
                int parent = (int)pixels[element].a;
                return parent >= 0 && parent < elementCount ? parent : element;
            }
            int Level(int element) => Mathf.Clamp((int)pixels[2 * textureWidth + element].r, 0, 3);

            // The bones: used elements and their ancestors (at most four levels, as the mesh shader).
            var bones = new List<int>();
            var isBone = new bool[elementCount];
            for (int element = 0; element < elementCount; element++)
            {
                if (!used[element]) continue;

                int current = element;
                for (int level = 0; level < 4; level++)
                {
                    if (!isBone[current])
                    {
                        isBone[current] = true;
                        bones.Add(current);
                    }
                    int parent = Parent(current);
                    if (parent == current) break;
                    current = parent;
                }
            }
            bones.Sort((a, b) => Level(a) != Level(b) ? Level(a).CompareTo(Level(b)) : a.CompareTo(b));
            if (bones.Count >= NoBone) return "the mesh uses too many skeleton elements.";

            var boneOf = new int[elementCount];
            for (int element = 0; element < elementCount; element++) boneOf[element] = -1;
            for (int bone = 0; bone < bones.Count; bone++) boneOf[bones[bone]] = bone;

            mesh = new WindMesh
            {
                Data = data,
                Material = material,
                GridWidth = width,
                GridHeight = height,
                BoneCount = bones.Count,
                Map = new uint[width * height * 2],
                Rest = new Vector4[bones.Count * RestRows]
            };
            for (int level = 0; level < 3; level++)
            {
                mesh.Prefix[level] = bones.FindLastIndex(element => Level(element) <= level) + 1;
            }
            // The map: the bone of each element and of its ancestor at the cut levels 2, 1 and 0. The ancestor at a cut is
            // the deepest one at or above it (bones in level order: a bone at or above the cut is in the cut prefix).
            for (int element = 0; element < width * height; element++)
            {
                ushort self = NoBone;
                var atCut = new ushort[3] { NoBone, NoBone, NoBone };
                if (element < elementCount && isBone[element])
                {
                    self = (ushort)boneOf[element];
                    for (int cut = 0; cut < 3; cut++)
                    {
                        int current = element;
                        for (int step2 = 0; step2 < 4 && Level(current) > cut; step2++)
                        {
                            int parent = Parent(current);
                            if (parent == current) break;
                            current = parent;
                        }
                        // A chain without a level at or above the cut (broken data) takes its top bone.
                        atCut[cut] = (ushort)boneOf[current];
                    }
                }
                mesh.Map[element * 2] = self | (uint)atCut[2] << 16;
                mesh.Map[element * 2 + 1] = atCut[1] | (uint)atCut[0] << 16;
            }
            for (int bone = 0; bone < bones.Count; bone++)
            {
                int element = bones[bone];
                Color pivot = pixels[element];
                Color axis = pixels[textureWidth + element];
                Color info = pixels[2 * textureWidth + element];
                int parent = Parent(element);
                bool root = parent == element;
                mesh.Rest[bone * RestRows] = new Vector4(pivot.r, pivot.g, pivot.b, axis.a);
                mesh.Rest[bone * RestRows + 1] = new Vector4(axis.r, axis.g, axis.b,
                    root ? bone : boneOf[parent] >= 0 ? boneOf[parent] : NoBone);
                mesh.Rest[bone * RestRows + 2] = new Vector4(Level(element), info.g, root ? 1f : 0f, 0f);
            }
            mesh.Reach = reach;
            mesh.Parts = BuildParts(mesh.Rest, material.GetVector(ParamsId));
            return null;
        }

        // Samples each bone from its pivot to its tip and collects the samples in cells. The arm of a level is the distance
        // of the sample from the pivot of its bone of that level, times the share of the turn at the sample
        // (VegetationSkeletonAlong), with the anchor of the skeleton (_WindSkeletonParams.w). Internal for the tests.
        internal static MovingPart[] BuildParts(Vector4[] rest, Vector4 bend)
        {
            int bones = rest.Length / RestRows;
            var skeleton = new Bounds();
            for (int bone = 0; bone < bones; bone++)
            {
                Vector3 pivot = rest[bone * RestRows];
                if (bone == 0) skeleton = new Bounds(pivot, Vector3.zero);
                skeleton.Encapsulate(pivot);
                skeleton.Encapsulate(pivot + (Vector3)rest[bone * RestRows + 1] * rest[bone * RestRows].w);
            }
            float cell = Mathf.Max(Mathf.Max(skeleton.size.x, skeleton.size.y, skeleton.size.z) / PartCells, 0.01f);
            var parts = new Dictionary<Vector3Int, MovingPart>();
            for (int bone = 0; bone < bones; bone++)
            {
                Vector3 pivot = rest[bone * RestRows];
                Vector3 axis = rest[bone * RestRows + 1];
                float length = rest[bone * RestRows].w;
                int samples = Mathf.Clamp(Mathf.CeilToInt(length / (cell * PartSampleShare)), 1, MaximumPartSamples);
                for (int sample = 1; sample <= samples; sample++)
                {
                    Vector3 position = pivot + axis * (length * sample / samples);
                    Vector4 arms = Arms(rest, bone, position, bend);
                    var key = Vector3Int.FloorToInt((position - skeleton.min) / cell);
                    if (parts.TryGetValue(key, out MovingPart part))
                    {
                        part.Box.Encapsulate(position);
                        part.Arms = Vector4.Max(part.Arms, arms);
                    }
                    else
                    {
                        part = new MovingPart { Box = new Bounds(position, Vector3.zero), Arms = arms };
                    }
                    parts[key] = part;
                }
            }
            var result = new MovingPart[parts.Count];
            parts.Values.CopyTo(result, 0);
            return result;
        }

        private static Vector4 Arms(Vector4[] rest, int bone, Vector3 position, Vector4 bend)
        {
            Vector4 arms = Vector4.zero;
            for (int step = 0; step < 4; step++)
            {
                Vector4 pivot = rest[bone * RestRows];
                Vector4 axis = rest[bone * RestRows + 1];
                Vector4 info = rest[bone * RestRows + 2];
                Vector3 offset = position - (Vector3)pivot;
                float along = Mathf.Clamp01(Vector3.Dot(offset, axis) / Mathf.Max(pivot.w * bend.x, 0.01f));
                arms[Mathf.Clamp((int)info.x, 0, 3)] += offset.magnitude * Mathf.Pow(along, Mathf.Max(bend.z, 0.01f));
                int parent = (int)axis.w;
                if (info.z > 0f || parent == bone || parent < 0 || parent * RestRows >= rest.Length) break;

                bone = parent;
            }
            return bend.w > 0f ? arms * Mathf.SmoothStep(0f, 1f, position.y / bend.w) : arms;
        }

        /// <summary>
        /// The skeleton elements that the vertices of the data use with a wind material (one flag for each grid cell) and
        /// the reach of each level. A player build stores them with paged data (<see cref="VgPagedPayload.Winds"/>),
        /// because the payload of its finest levels is not in memory. Returns the issue, or null.
        /// </summary>
        internal static string ComputeSource(VgMeshData data, Material material, out bool[] used, out Vector4 reach)
        {
            used = null;
            reach = default;
            string issue = ReadInputs(data, material, out BuildInputs inputs);
            return issue ?? ReadSource(data, material, inputs, out used, out reach);
        }

        /// <summary>The key of a wind material in <see cref="VgPagedPayload.Winds"/>: its name and skeleton grid.</summary>
        internal static string SourceKey(Material material)
        {
            Vector4 grid = material.GetVector(GridId);
            return material.name + "|" + Mathf.RoundToInt(grid.x) + "x" + Mathf.RoundToInt(grid.y) + "x" +
                Mathf.RoundToInt(grid.z);
        }

        private static string ReadInputs(VgMeshData data, Material material, out BuildInputs inputs)
        {
            inputs = default;
            Vector4 grid = material.GetVector(GridId);
            inputs.Width = Mathf.Max(1, Mathf.RoundToInt(grid.x));
            inputs.Height = Mathf.Max(1, Mathf.RoundToInt(grid.y));
            inputs.ElementCount = Mathf.Min(Mathf.RoundToInt(grid.z), MaximumElements);
            if (inputs.ElementCount < 1 || (long)inputs.Width * inputs.Height > MaximumElements * 4L)
                return "the skeleton grid is not valid.";

            int field = -1;
            for (int index = 0; index < data.Fields.Length; index++)
            {
                if (data.Fields[index].Channel == VgVertexChannel.Uv1)
                {
                    field = index;
                    break;
                }
                inputs.Component += data.Fields[index].CodeCount;
            }
            if (field < 0) return "the virtual geometry has no UV channel 1 (the skeleton element).";

            inputs.Uv1 = data.Fields[field];
            inputs.Step = Mathf.Pow(2f, inputs.Uv1.Precision);
            if (inputs.Uv1.Encoding != VgAttributeEncoding.Fixed || inputs.Step > 0.5f / Mathf.Max(inputs.Width, inputs.Height))
            {
                return "the virtual geometry was not built with the wind settings (VgMeshRule.GetBuildSettings with " +
                    "the skeleton grid), so its skeleton elements are not exact.";
            }
            if (!TryReadSkeleton((Texture2D)material.GetTexture(SkeletonId), inputs.ElementCount, out inputs.Pixels,
                out inputs.TextureWidth))
            {
                return "the skeleton texture cannot be read.";
            }
            return null;
        }

        // The used elements and the reach: decoded from the payload, or stored by the player build for paged data.
        private static string ReadSource(VgMeshData data, Material material, in BuildInputs inputs, out bool[] used,
            out Vector4 reach)
        {
            reach = default;
            if (data.Paged != null)
            {
                return data.Paged.TryGetWind(SourceKey(material), inputs.Width * inputs.Height, out used, out reach) ? null :
                    "the player build stored no wind data of this material for the paged mesh.";
            }
            if (DecodedSources.TryGetValue(data, out DecodedSource source) && source.Matches(inputs))
            {
                used = source.Used;
                reach = source.Reach;
                return null;
            }
            string key = KeptKey(data, inputs);
            if (!TryReadKept(key, inputs.Width * inputs.Height, out used, out reach))
            {
                if (!DecodeElements(data, inputs, out used, out reach)) return "a vertex has no skeleton element in the grid.";

                DecodedCount++;
                WriteKept(key, used, reach);
            }
            DecodedSources.Remove(data);
            DecodedSources.Add(data, new DecodedSource { Inputs = inputs, Used = used, Reach = reach });
            return null;
        }

        // The last decoded source of each mesh data. The trunk and the leaves of a tree, and its colour variants, use one
        // data object with equal skeletons, so only the first of them decodes the vertices. The table does not keep the data.
        private static readonly ConditionalWeakTable<VgMeshData, DecodedSource> DecodedSources = new();

        /// <summary>The number of sources decoded from the vertices in this domain.</summary>
        internal static int DecodedCount { get; private set; }

        /// <summary>Clears the decoded sources of this domain, as a script reload does. For tests.</summary>
        internal static void ForgetDecodedSources()
        {
            DecodedSources.Clear();
        }

        private sealed class DecodedSource
        {
            public BuildInputs Inputs;
            public bool[] Used;
            public Vector4 Reach;

            // The other inputs come from the data itself.
            public bool Matches(in BuildInputs other)
            {
                return Inputs.Width == other.Width && Inputs.Height == other.Height &&
                    Inputs.ElementCount == other.ElementCount && Inputs.TextureWidth == other.TextureWidth &&
                    Inputs.Pixels.AsSpan().SequenceEqual(other.Pixels);
            }
        }

        // The editor keeps the decoded sources over a script reload, because a tree has millions of vertices. Increase the version
        // when DecodeElements gives other results.
        private const int DecodeVersion = 1;

        // Null for data without an identity, and in a player.
        private static string KeptKey(VgMeshData data, in BuildInputs inputs)
        {
#if UNITY_EDITOR
            if (data.SourceHash == default) return null;

            Hash128 hash = data.SourceHash;
            hash.Append(DecodeVersion);
            hash.Append(data.Clusters.Length);
            hash.Append(data.Attributes.Length);
            hash.Append(inputs.Width);
            hash.Append(inputs.Height);
            hash.Append(inputs.ElementCount);
            hash.Append(inputs.Component);
            hash.Append(inputs.Uv1.Components);
            hash.Append(inputs.Step);
            hash.Append(inputs.TextureWidth);
            hash.Append(inputs.Pixels);
            return "LoogaSoft.VirtualGeometry.VgWind." + hash;
#else
            return null;
#endif
        }

        // The text has the four reach values and then one bit for each element, as Base64. With at most 4 x MaximumElements
        // elements it is less than 3 KB.
        private static void WriteKept(string key, bool[] used, Vector4 reach)
        {
#if UNITY_EDITOR
            if (key == null) return;

            var bytes = new byte[16 + (used.Length + 7) / 8];
            for (int level = 0; level < 4; level++) BitConverter.TryWriteBytes(bytes.AsSpan(level * 4), reach[level]);
            for (int element = 0; element < used.Length; element++)
            {
                if (used[element]) bytes[16 + element / 8] |= (byte)(1 << (element % 8));
            }
            UnityEditor.SessionState.SetString(key, Convert.ToBase64String(bytes));
#endif
        }

        private static bool TryReadKept(string key, int elementCount, out bool[] used, out Vector4 reach)
        {
            used = null;
            reach = default;
#if UNITY_EDITOR
            string text = key != null ? UnityEditor.SessionState.GetString(key, string.Empty) : string.Empty;
            if (text.Length == 0) return false;

            byte[] bytes = Convert.FromBase64String(text);
            if (bytes.Length != 16 + (elementCount + 7) / 8) return false;

            for (int level = 0; level < 4; level++) reach[level] = BitConverter.ToSingle(bytes, level * 4);
            used = new bool[elementCount];
            for (int element = 0; element < elementCount; element++)
            {
                used[element] = (bytes[16 + element / 8] & (1 << (element % 8))) != 0;
            }
            return true;
#else
            return false;
#endif
        }

        private static bool TryReadSkeleton(Texture2D texture, int elementCount, out Color[] pixels, out int width)
        {
            pixels = null;
            width = texture != null ? texture.width : 0;
            if (texture == null || texture.height < 3 || texture.width < elementCount) return false;

            if (texture.isReadable)
            {
                pixels = texture.GetPixels();
                return true;
            }
            // A texture without a CPU copy: a float copy through the GPU.
            RenderTexture target = RenderTexture.GetTemporary(texture.width, texture.height, 0, RenderTextureFormat.ARGBFloat,
                RenderTextureReadWrite.Linear);
            Graphics.Blit(texture, target);
            RenderTexture active = RenderTexture.active;
            RenderTexture.active = target;
            var copy = new Texture2D(texture.width, texture.height, TextureFormat.RGBAFloat, false, true);
            copy.ReadPixels(new Rect(0, 0, texture.width, texture.height), 0, 0);
            RenderTexture.active = active;
            RenderTexture.ReleaseTemporary(target);
            pixels = copy.GetPixels();
            UnityEngine.Object.DestroyImmediate(copy);
            return true;
        }

        // The part of the used elements and of the reach that one thread of DecodeElements finds.
        private sealed class DecodedElements
        {
            public bool[] Used;
            public readonly float[] Levels = new float[4];
        }

        // Whether each skeleton element is used by a vertex of a cluster (the index channel UV1), and the reach of each
        // level: the largest distance of a vertex of the finest triangle clusters from the pivot of a bone of that level
        // that carries it (the vertex's bone and its ancestors). False when an element is outside the grid. A tree has
        // millions of vertices, so all cores share the clusters. The order of the clusters does not change the result.
        private static bool DecodeElements(VgMeshData data, BuildInputs inputs, out bool[] used, out Vector4 reach)
        {
            var allUsed = new bool[inputs.Width * inputs.Height];
            var levels = new float[4];
            bool valid = true;
            Parallel.For(0, data.Clusters.Length, () => new DecodedElements { Used = new bool[allUsed.Length] },
                (cluster, state, part) =>
                {
                    if (!DecodeCluster(data, inputs, cluster, part))
                    {
                        Volatile.Write(ref valid, false);
                        state.Stop();
                    }
                    return part;
                },
                part =>
                {
                    lock (allUsed)
                    {
                        for (int element = 0; element < allUsed.Length; element++) allUsed[element] |= part.Used[element];
                        for (int level = 0; level < levels.Length; level++)
                            levels[level] = Mathf.Max(levels[level], part.Levels[level]);
                    }
                });
            used = allUsed;
            reach = new Vector4(levels[0], levels[1], levels[2], levels[3]);
            return valid;
        }

        private static bool DecodeCluster(VgMeshData data, in BuildInputs inputs, int clusterIndex, DecodedElements part)
        {
            VgCluster cluster = data.Clusters[clusterIndex];
            if (cluster.VertexCount == 0) return true;

            int component = inputs.Component;
            int components = data.ComponentCount;
            bool hasV = inputs.Uv1.Components > 1;
            int rangeStart = clusterIndex * data.RangeStride;
            int offset = 0;
            for (int index = 0; index < component; index++) offset += ComponentBits(data, rangeStart, components, index);
            int bitsU = ComponentBits(data, rangeStart, components, component);
            int bitsV = hasV ? ComponentBits(data, rangeStart, components, component + 1) : 0;
            uint minimumU = data.AttributeRanges[rangeStart + component];
            uint minimumV = hasV ? data.AttributeRanges[rangeStart + component + 1] : 0x80000000u;
            bool positions = cluster.LevelIndex == 0 && cluster.TriangleCount > 0;
            // A cluster of one element reads one vertex (the reach still samples every vertex).
            int decoded = bitsU == 0 && bitsV == 0 && !positions ? 1 : (int)cluster.VertexCount;
            for (int local = 0; local < decoded; local++)
            {
                long bit = cluster.AttributeStart * 32L + (long)local * cluster.AttributeBits + offset;
                uint codeU = minimumU + data.Attributes.ReadBits(ref bit, bitsU);
                uint codeV = minimumV + data.Attributes.ReadBits(ref bit, bitsV);
                float u = (int)(codeU ^ 0x80000000u) * inputs.Step;
                float v = hasV ? (int)(codeV ^ 0x80000000u) * inputs.Step : 0f;
                int x = Mathf.FloorToInt(u * inputs.Width);
                int y = Mathf.FloorToInt((1f - v) * inputs.Height);
                if (x < 0 || x >= inputs.Width || y < 0 || y >= inputs.Height) return false;

                int element = x + y * inputs.Width;
                part.Used[element] = true;
                if (positions) AddReach(inputs, element, VgMeshDecoder.Position(data, cluster, local), part.Levels);
            }
            return true;
        }

        private static void AddReach(in BuildInputs inputs, int element, Vector3 position, float[] levels)
        {
            Color[] pixels = inputs.Pixels;
            int current = element;
            for (int level = 0; level < 4; level++)
            {
                Color pivot = pixels[current];
                int depth = Mathf.Clamp((int)pixels[2 * inputs.TextureWidth + current].r, 0, 3);
                levels[depth] = Mathf.Max(levels[depth], Vector3.Distance(position, new Vector3(pivot.r, pivot.g, pivot.b)));
                int parent = (int)pivot.a;
                if (parent < 0 || parent >= inputs.ElementCount || parent == current) break;

                current = parent;
            }
        }

        private static int ComponentBits(VgMeshData data, int rangeStart, int components, int component)
        {
            return (int)(data.AttributeRanges[rangeStart + components + component / 4] >> (component % 4 * 8) & 255);
        }
        #endregion

        #region Frame
        /// <summary>
        /// The largest move of a vertex of any wind instance at scale 1 in this frame, in meters: the growth of the instance
        /// chunk bounds (VgScene.Chunks.cs).
        /// </summary>
        internal float LargestGrowth { get; private set; }

        /// <summary>The angles of this and of the last frame, for tests.</summary>
        internal GraphicsBuffer Palette => _palette;
        internal GraphicsBuffer SliceAngles => _slices;
        internal GraphicsBuffer PreviousTurns => _previousTurns;
        internal GraphicsBuffer PreviousSlices => _previousSlices;

        /// <summary>The time of the mesh wind shader (URP ScriptableRenderer: _Time.y).</summary>
        public static float CurrentTime => FixedTime ?? (Application.isPlaying ? Time.time : Time.realtimeSinceStartup);

        /// <summary>When set, the time of the wind (comparisons at the same moment of the motion).</summary>
        internal static float? FixedTime;

        /// <summary>
        /// Writes the bone palette for a camera (before its shadow and camera rasters) and binds the wind buffers for
        /// the virtual geometry shaders. pixelsPerRadian: the screen height over 2 tan(fov / 2); 0 for an orthographic
        /// camera (every level moves).
        /// </summary>
        public void Record(CommandBuffer cmd, VgScene scene, Vector3 camera, float pixelsPerRadian)
        {
            Record(cmd, scene, camera, pixelsPerRadian, CurrentTime, null);
        }

        /// <summary>
        /// The same at a given time. previousTime: the time of the last frame of the camera, when the camera needs motion
        /// vectors (then the pass also writes the angles at that time), else null.
        /// </summary>
        public void Record(CommandBuffer cmd, VgScene scene, Vector3 camera, float pixelsPerRadian, float time,
            float? previousTime)
        {
            _motion = previousTime.HasValue;
            if (_disposed) return;

            EnsureShared();
            if (IsEmpty || scene.Instances == null || scene.MeshData == null || !LoadShader())
            {
                cmd.SetGlobalVector(ShadowPoseId, Vector4.zero);
                cmd.SetGlobalFloat(PlantShadowDistanceId, 0f);
                cmd.SetGlobalFloat(ShadowHeldId, 0f);
                BindGlobals(cmd);
                return;
            }

            UpdateDynamic(scene, camera, pixelsPerRadian);
            UploadStatic();
            UploadMeshRows();
            cmd.SetComputeVectorParam(_shader, CameraId, new Vector4(camera.x, camera.y, camera.z, pixelsPerRadian));
            cmd.SetComputeFloatParam(_shader, PixelsId, Mathf.Max(PixelThreshold, 0.01f));
            cmd.SetComputeVectorParam(_shader, DistancesId,
                new Vector4(PlantDistance, Mathf.Max(TreeDistance, PlantDistance), DistancePerRadius, MatchShadowDistance ? 1f : 0f));
            cmd.SetComputeVectorParam(_shader, GiantsId, new Vector4(GiantRadius, ActiveGiantDistance, 0f, 0f));
            // The casters and the receivers of this camera (LoogaVgShadowPose.hlsl).
            cmd.SetGlobalVector(ShadowPoseId, new Vector4(camera.x, camera.y, camera.z,
                UsesRestShadows ? ShadowPoseDistance : UsesShadowPoses ? NoShadowPoseDistance : 0f));
            cmd.SetGlobalFloat(ShadowHeldId, 1f - HoldMotion);
            cmd.SetGlobalFloat(PlantShadowDistanceId, UsesPlantShadowDistance ? PlantShadowDistance : 0f);
            cmd.SetComputeFloatParam(_shader, TimeId, time);
            cmd.SetComputeFloatParam(_shader, PreviousTimeId, previousTime ?? time);
            cmd.SetComputeIntParam(_shader, MotionId, _motion ? 1 : 0);
            CopyFieldGlobals(cmd);
            if (_list.Count > 0)
            {
                RecordInstances(cmd, scene, camera);
            }
            RecordRanges(cmd, scene);
            BindGlobals(cmd);
            if (_list.Count > 0)
            {
                RequestCounters(cmd);
            }
        }

        // The bone palettes of the wind instances.
        private void RecordInstances(CommandBuffer cmd, VgScene scene, Vector3 camera)
        {
            EnsureInstances(scene.InstanceHighWater);
            UploadList(cmd, camera);
            // The palette holds the instances that move now, not every wind instance: far ones take no entries, and all
            // instances at full depth need a hundred times more memory. A frame that needs more takes a larger threshold step
            // (LastThresholdStep), and past the last step the instances that the select reaches last keep their rest pose
            // (LastOverflow), until the readback of that frame grows the palette (RequestCounters).
            int bound = (int)Math.Min(Math.Max(_entryBound, MinimumPaletteEntries), MaximumPaletteEntries);
            int required = Math.Min(bound, Math.Max(_paletteNeed, InitialPaletteEntries));
            if (_palette == null || _paletteEntries < required)
            {
                _palette?.Dispose();
                _paletteEntries = Math.Min(Mathf.NextPowerOfTwo(required), MaximumPaletteEntries);
                _palette = new GraphicsBuffer(GraphicsBuffer.Target.Structured, _paletteEntries * EntryRows, 16)
                {
                    name = "Looga VG Wind Palette"
                };
            }
            if (_motion) EnsurePrevious(ref _previousTurns, _paletteEntries, "Looga VG Wind Previous Turns");

            cmd.SetComputeIntParam(_shader, CapacityId, _paletteEntries);
            cmd.SetComputeIntParam(_shader, ListCountId, _listCount);
            cmd.SetComputeBufferParam(_shader, _resetKernel, CountersId, _counters);
            cmd.DispatchCompute(_shader, _resetKernel, 1, 1, 1);
            if (_listCount == 0) return;

            // Past the capacity, VgWindCount gives the entries at each threshold step: VgWindSelect takes the first step
            // that fits.
            if (_nearEntryBound > _paletteEntries)
            {
                BindSceneBuffers(cmd, _countKernel, scene);
                cmd.SetComputeBufferParam(_shader, _countKernel, ListId, _listBuffer);
                cmd.SetComputeBufferParam(_shader, _countKernel, CountersId, _counters);
                BindStatic(cmd, _shader, _countKernel);
                cmd.DispatchCompute(_shader, _countKernel, (_listCount + Group - 1) / Group, 1, 1);
            }

            BindSceneBuffers(cmd, _selectKernel, scene);
            cmd.SetComputeBufferParam(_shader, _selectKernel, ListId, _listBuffer);
            cmd.SetComputeBufferParam(_shader, _selectKernel, CountersId, _counters);
            cmd.SetComputeBufferParam(_shader, _selectKernel, ActiveId, _active);
            cmd.SetComputeBufferParam(_shader, _selectKernel, InstancesId, _instances);
            cmd.SetComputeBufferParam(_shader, _selectKernel, PaletteId, _palette);
            BindStatic(cmd, _shader, _selectKernel);
            cmd.DispatchCompute(_shader, _selectKernel, (_listCount + Group - 1) / Group, 1, 1);

            cmd.SetComputeBufferParam(_shader, _argsKernel, CountersId, _counters);
            cmd.SetComputeBufferParam(_shader, _argsKernel, ArgsId, _args);
            cmd.DispatchCompute(_shader, _argsKernel, 1, 1, 1);

            BindSceneBuffers(cmd, _paletteKernel, scene);
            cmd.SetComputeBufferParam(_shader, _paletteKernel, CountersId, _counters);
            cmd.SetComputeBufferParam(_shader, _paletteKernel, ActiveId, _active);
            cmd.SetComputeBufferParam(_shader, _paletteKernel, ArgsId, _args);
            cmd.SetComputeBufferParam(_shader, _paletteKernel, InstancesId, _instances);
            cmd.SetComputeBufferParam(_shader, _paletteKernel, PaletteId, _palette);
            cmd.SetComputeBufferParam(_shader, _paletteKernel, PreviousTurnsId, _motion ? _previousTurns : _placeholderTurns);
            BindStatic(cmd, _shader, _paletteKernel);
            cmd.DispatchCompute(_shader, _paletteKernel, _args, 0);
        }

        // The phase slices of the range wind meshes, then the state rows of the slots of the moving ranges.
        private void RecordRanges(CommandBuffer cmd, VgScene scene)
        {
            if (_rangeList.Count == 0) return;

            EnsureRangeStates();
            UploadMoving();
            if (_sliceMeshCount > 0)
            {
                cmd.SetComputeIntParam(_shader, SliceMeshCountId, _sliceMeshCount);
                cmd.SetComputeBufferParam(_shader, _slicesKernel, SliceMeshesId, _sliceMeshes);
                if (_motion) EnsurePrevious(ref _previousSlices, _slices.count, "Looga VG Wind Previous Slices");
                cmd.SetComputeBufferParam(_shader, _slicesKernel, PreviousSlicesId, _motion ? _previousSlices : _placeholderTurns);
                BindStatic(cmd, _shader, _slicesKernel);
                cmd.DispatchCompute(_shader, _slicesKernel, _sliceGroups, _sliceMeshCount, 1);
            }
            if (_movingCount == 0) return;

            cmd.SetComputeIntParam(_shader, MovingCountId, _movingCount);
            BindSceneBuffers(cmd, _rangeStatesKernel, scene);
            cmd.SetComputeBufferParam(_shader, _rangeStatesKernel, MovingId, _moving);
            BindStatic(cmd, _shader, _rangeStatesKernel);
            int rows = (_movingCount + MaximumGroupRow - 1) / MaximumGroupRow;
            cmd.DispatchCompute(_shader, _rangeStatesKernel, Math.Min(_movingCount, MaximumGroupRow), rows, 1);
        }

        // The shadow dynamic set, as Unreal's World Position Offset disable distance with cache invalidation: a wind
        // instance is in the set while it can move for a camera of this or the last frame, that is while the largest move
        // of one of its levels at the strongest wind covers the pixel threshold (the 1 pixel rule of VgWindSelect with the
        // strength bound of the field), and while one of its parts that visibly moves is within ShadowDistance of that
        // camera (Unreal: the material position invalidation range of the bounds). The bounds of a giant tree hold the
        // camera over a large area, but its crown moves far above and its trunk beside the camera stands almost still.
        // Other shadows keep the frozen motion of their cache. A change reports the instance to the shadow cache (VgScene.SetWindDynamic). Every camera of a
        // frame adds to the set. Internal for the tests (CPU only).
        internal void UpdateDynamic(VgScene scene, Vector3 camera, float pixelsPerRadian)
        {
            UpdateDynamic(scene, camera, pixelsPerRadian, Time.renderedFrameCount);
        }

        // The tests give the frame: the frame count stands still in edit mode.
        internal void UpdateDynamic(VgScene scene, Vector3 camera, float pixelsPerRadian, int frame)
        {
            bool field = Shader.GetGlobalVector(FieldDirectionId).w != 0f;
            float strength = StrengthMargin * (field ? Mathf.Abs(Shader.GetGlobalVector(FieldGustId).x) : 1f);
            LargestGrowth = 0f;
            foreach (WindMesh mesh in _meshList)
            {
                Vector4 angles = mesh.Material ? mesh.Material.GetVector(AngleId) : Vector4.zero;
                float cross = mesh.Material ? Mathf.Abs(mesh.Material.GetVector(ParamsId).y) : 0f;
                float factor = strength * (1f + cross);
                float move0 = factor * Mathf.Abs(angles.x) * mesh.Reach.x;
                float move1 = factor * Mathf.Abs(angles.y) * mesh.Reach.y;
                float move2 = factor * Mathf.Abs(angles.z) * mesh.Reach.z;
                float move3 = factor * Mathf.Abs(angles.w) * mesh.Reach.w;
                mesh.MaxLevelMove = Mathf.Max(Mathf.Max(move0, move1), Mathf.Max(move2, move3));
                mesh.MaxMove = move0 + move1 + move2 + move3;
                mesh.Interaction = mesh.Material && mesh.Material.HasVector(InteractionParamsId) ?
                    Mathf.Max(mesh.Material.GetVector(InteractionParamsId).x, 0f) : 0f;
                LargestGrowth = Mathf.Max(LargestGrowth, mesh.MaxMove + mesh.Interaction);
            }
            float threshold = Mathf.Max(PixelThreshold, 0.01f);
            // Only an instance in the set or within ShadowDistance can be in the set after this camera; the others keep
            // their state, as the full test would leave them.
            PlaceUnplaced(scene);
            _candidates.Clear();
            _candidates.AddRange(_dynamicList);
            AddCellInstances(camera, MatchShadowDistance ? UsesRestShadows ? ShadowPoseDistance : LargestDistance : ShadowDistance, _candidates);
            foreach (int handle in _candidates)
            {
                WindMesh mesh = InstanceMesh(handle);
                ReadOnlySpan<uint> record = scene.GetRecord(handle);
                // The largest stretch of the instance matrix (rows 0 to 2 of the record, columns 0 to 2).
                float scale = Mathf.Sqrt(Mathf.Max(Column(record, 0), Mathf.Max(Column(record, 1), Column(record, 2))));
                float move = mesh.MaxMove * scale;
                if (MatchShadowDistance)
                {
                    if (IsWithinWindDistance(mesh, record, scale, camera, pixelsPerRadian, _dynamic[handle])) _wantedFrames[handle] = frame;
                    ApplyDynamic(scene, handle, move + mesh.Interaction * scale, frame);
                    continue;
                }
                float distance = Mathf.Max(Mathf.Sqrt(scene.GetWorldBounds(handle).SqrDistance(camera)), 1f);
                float pixels = pixelsPerRadian > 0f ? pixelsPerRadian * mesh.MaxLevelMove * scale / distance : float.MaxValue;
                float nearDistance = ShadowDistance * (_dynamic[handle] ? 1f / LeaveShare : 1f);
                if (distance <= nearDistance && pixels >= threshold * (_dynamic[handle] ? LeaveShare : 1f) &&
                    HasNearMotion(mesh, record, scale, strength, camera, nearDistance,
                        MinimumShadowSpeed * (_dynamic[handle] ? LeaveShare : 1f)))
                {
                    _wantedFrames[handle] = frame;
                }
                ApplyDynamic(scene, handle, move + mesh.Interaction * scale, frame);
            }
            UpdateRanges(scene, camera, pixelsPerRadian, threshold, frame);
            // The instances and ranges that left the set stop drawing in the dynamic views after the cached pages took them.
            scene.StepWindLeaves(frame);
        }

        private void ApplyDynamic(VgScene scene, int handle, float reach, int frame)
        {
            bool dynamic = _wantedFrames[handle] != 0 && frame - _wantedFrames[handle] <= 1;
            if (dynamic == _dynamic[handle]) return;

            _dynamic[handle] = dynamic;
            SetInDynamicList(handle, dynamic);
            DynamicCount += dynamic ? 1 : -1;
            scene.SetWindDynamic(handle, dynamic, reach, frame);
        }

        // True while the wind compute can move the instance for this camera (VgWindInstanceFade and the 1 pixel rule of
        // VgWindCut at the strongest wind). An instance of the set (dynamic) stays a little longer, at rest.
        private bool IsWithinWindDistance(WindMesh mesh, ReadOnlySpan<uint> record, float scale, Vector3 camera, float pixelsPerRadian,
            bool dynamic)
        {
            Vector4 sphere = mesh.Data.Sphere;
            float distance = Mathf.Sqrt(Square(Row(record, 0, sphere) - camera.x) + Square(Row(record, 1, sphere) - camera.y) +
                Square(Row(record, 2, sphere) - camera.z));
            if (!IsHoldMoving(Row(record, 0, Vector4.zero), Row(record, 2, Vector4.zero))) return false;

            float radius = sphere.w * scale;
            float leave = dynamic ? LeaveShare : 1f;
            if (UsesRestShadows)
            {
                // The shadow of a giant always stands still. The distance from the pivot, as VgShadowPoseShare.
                if (radius >= GiantRadius) return false;

                float pivot = Mathf.Sqrt(Square(Row(record, 0, Vector4.zero) - camera.x) + Square(Row(record, 1, Vector4.zero) - camera.y) +
                    Square(Row(record, 2, Vector4.zero) - camera.z));
                if (pivot * leave > ShadowPoseDistance) return false;
            }
            float end = radius >= GiantRadius ? GiantDistance :
                Mathf.Clamp(radius * DistancePerRadius, PlantDistance, Mathf.Max(TreeDistance, PlantDistance));
            if (distance * leave > end) return false;

            float pixels = pixelsPerRadian > 0f ?
                pixelsPerRadian * mesh.MaxLevelMove * scale / Mathf.Max(distance - radius, 1f) : float.MaxValue;
            return pixels >= Mathf.Max(PixelThreshold, 0.01f) * leave;
        }

        // False while the hold keeps the plants of a place in the stored shadows (VgShadowHold).
        private static bool IsHoldMoving(float x, float z)
        {
            return HoldMoving >= 1f || VgScene.CellShare(new Vector2Int(Mathf.FloorToInt(x / HoldCellSize),
                Mathf.FloorToInt(z / HoldCellSize))) < HoldMoving;
        }

        // One coordinate of a point of the instance in world space (rows 0 to 2 of the record).
        private static float Row(ReadOnlySpan<uint> record, int row, Vector4 point)
        {
            return BitConverter.Int32BitsToSingle((int)record[row * 4]) * point.x +
                BitConverter.Int32BitsToSingle((int)record[row * 4 + 1]) * point.y +
                BitConverter.Int32BitsToSingle((int)record[row * 4 + 2]) * point.z +
                BitConverter.Int32BitsToSingle((int)record[row * 4 + 3]);
        }

        private static float Square(float value) => value * value;

        // True when a part of the instance within the distance of the camera can move at the angular speed (radians per
        // second) at the strongest wind.
        private static bool HasNearMotion(WindMesh mesh, ReadOnlySpan<uint> record, float scale, float strength, Vector3 camera,
            float distance, float angularSpeed)
        {
            var objectToWorld = Matrix4x4.identity;
            for (int row = 0; row < 3; row++)
            {
                for (int column = 0; column < 4; column++)
                {
                    objectToWorld[row, column] = BitConverter.Int32BitsToSingle((int)record[row * 4 + column]);
                }
            }
            Vector3 local = objectToWorld.inverse.MultiplyPoint3x4(camera);
            if (!mesh.Material) return false;

            // The angle of a level x its phase speed (VegetationSkeletonJointAt).
            Vector4 speeds = Vector4.Scale(mesh.Material.GetVector(AngleId), mesh.Material.GetVector(FrequencyId)) *
                (strength * (1f + Mathf.Abs(mesh.Material.GetVector(ParamsId).y)) * mesh.Material.GetVector(WindParamsId).y);
            speeds = new Vector4(Mathf.Abs(speeds.x), Mathf.Abs(speeds.y), Mathf.Abs(speeds.z), Mathf.Abs(speeds.w));
            foreach (MovingPart part in mesh.Parts)
            {
                float partDistance = Mathf.Max(Mathf.Sqrt(part.Box.SqrDistance(local)) * scale, 1f);
                if (partDistance <= distance && Vector4.Dot(speeds, part.Arms) * scale >= angularSpeed * partDistance) return true;
            }
            return false;
        }

        // The moving and dynamic sets of the ranges, per range by its bounds (about 800 ranges, no grid): a range moves
        // while the largest move of one level of its mesh at the strongest wind and its largest scale covers the pixel
        // threshold at the distance of its bounds, for a camera of this or the last frame. Past PlantDistance all its slots
        // rest (VgWindFadeAt), so it does not move. A moving range within
        // ShadowDistance is in the dynamic set. VgWindRangeStates applies the 1 pixel rule to each slot of a moving range.
        private void UpdateRanges(VgScene scene, Vector3 camera, float pixelsPerRadian, float threshold, int frame)
        {
            if (_rangeList.Count == 0) return;

            LayoutSlices();
            foreach (WindRange range in _rangeList)
            {
                WindMesh mesh = range.Mesh;
                float distance = Mathf.Max(Mathf.Sqrt(range.Bounds.SqrDistance(camera)), 1f);
                float pixels = pixelsPerRadian > 0f ?
                    pixelsPerRadian * mesh.MaxLevelMove * range.MaximumScale / distance : float.MaxValue;
                bool sways = !MatchShadowDistance || distance * (range.Moving ? LeaveShare : 1f) <= PlantDistance;
                if (sways && pixels >= threshold * (range.Moving ? LeaveShare : 1f))
                {
                    range.MovingFrame = frame;
                    if (distance <= ShadowDistance * (range.Dynamic ? 1f / LeaveShare : 1f) &&
                        IsHoldMoving(range.Bounds.center.x, range.Bounds.center.z)) range.NearFrame = frame;
                }
                bool moving = frame - range.MovingFrame <= 1;
                bool dynamic = moving && frame - range.NearFrame <= 1;
                if (moving != range.Moving) SetMoving(range, moving);
                if (dynamic != range.Dynamic)
                {
                    range.Dynamic = dynamic;
                    DynamicRangeCount += dynamic ? 1 : -1;
                }
                float reach = mesh.MaxMove + mesh.Interaction;
                RangeWind wind = moving ?
                    new RangeWind(mesh.Index, range.StateStart, reach, mesh.SliceStart, dynamic) : RangeWind.None;
                if (wind.Equals(range.Written)) continue;

                range.Written = wind;
                scene.SetRangeWind(range.Handle, wind, frame);
            }
            UploadSliceMeshes();
        }

        // A range that starts to move gets a block of state entries, one for each slot. The state buffer grows in
        // RecordRanges, and VgWindRangeStates writes every entry of the moving ranges before a draw reads it.
        private void SetMoving(WindRange range, bool moving)
        {
            range.Moving = moving;
            range.Mesh.MovingRanges += moving ? 1 : -1;
            if (moving)
            {
                if (!_stateSlots.TryAllocate(range.SlotCapacity, out int start))
                {
                    _stateSlots.Grow(Math.Max(Math.Max(MinimumStateSlots, _stateSlots.Capacity * 2),
                        _stateSlots.Capacity + range.SlotCapacity));
                    _stateSlots.TryAllocate(range.SlotCapacity, out start);
                }
                range.StateStart = start;
                MovingRangeCount++;
                return;
            }
            _stateSlots.Free(range.StateStart, range.SlotCapacity);
            range.StateStart = -1;
            MovingRangeCount--;
        }

        // The place of the phase slices of each wind mesh that a range uses, in mesh order. The mesh indices change when a mesh
        // leaves, so the layout runs each frame (a few meshes).
        private void LayoutSlices()
        {
            int entries = 0;
            foreach (WindMesh mesh in _meshList)
            {
                if (mesh.RangeReferences == 0) continue;

                mesh.SliceStart = entries;
                entries += Slices * mesh.BoneCount;
            }
            _sliceEntries = entries;
            if (entries == 0 || _slices != null && _slices.count >= entries) return;

            _slices?.Dispose();
            _slices = new GraphicsBuffer(GraphicsBuffer.Target.Structured, Mathf.NextPowerOfTwo(Math.Max(1024, entries)), 8)
            {
                name = "Looga VG Wind Slices"
            };
        }

        // The wind meshes of the moving ranges: only their slices are read in this frame.
        private void UploadSliceMeshes()
        {
            int count = 0;
            int largestBones = 0;
            if (_sliceMeshWords.Length < _meshList.Count * 2) _sliceMeshWords = new uint[_meshList.Count * 2];
            bool changed = false;
            foreach (WindMesh mesh in _meshList)
            {
                if (mesh.MovingRanges == 0) continue;

                changed |= _sliceMeshWords[count * 2] != (uint)mesh.Index ||
                    _sliceMeshWords[count * 2 + 1] != (uint)mesh.SliceStart;
                _sliceMeshWords[count * 2] = (uint)mesh.Index;
                _sliceMeshWords[count * 2 + 1] = (uint)mesh.SliceStart;
                largestBones = Math.Max(largestBones, mesh.BoneCount);
                count++;
            }
            changed |= count != _sliceMeshCount;
            _sliceMeshCount = count;
            _sliceGroups = (Slices * largestBones + Group - 1) / Group;
            if (count == 0) return;

            if (_sliceMeshes == null || _sliceMeshes.count < count)
            {
                _sliceMeshes?.Dispose();
                int capacity = Mathf.NextPowerOfTwo(Math.Max(16, count));
                _sliceMeshes = new GraphicsBuffer(GraphicsBuffer.Target.Structured, capacity, 8)
                {
                    name = "Looga VG Wind Slice Meshes"
                };
                changed = true;
            }
            if (changed) _sliceMeshes.SetData(_sliceMeshWords, 0, 0, count * 2);
        }

        // Adds the instances of the cells whose instances can be within the distance of the camera (by the horizontal
        // distance to the cell and the reach of its instances). A distance that covers too many cells takes every
        // instance.
        private void AddCellInstances(Vector3 camera, float distance, List<int> handles)
        {
            if (!(distance > 0f)) return;

            float margin = distance + _largestReach;
            if (float.IsInfinity(margin) || margin > CellSize * 64f)
            {
                _list.AddTo(handles);
                return;
            }
            int x0 = Mathf.FloorToInt((camera.x - margin) / CellSize);
            int x1 = Mathf.FloorToInt((camera.x + margin) / CellSize);
            int z0 = Mathf.FloorToInt((camera.z - margin) / CellSize);
            int z1 = Mathf.FloorToInt((camera.z + margin) / CellSize);
            for (int z = z0; z <= z1; z++)
            {
                for (int x = x0; x <= x1; x++)
                {
                    if (!_cells.TryGetValue((x, z), out Cell cell) || cell.Handles.Count == 0) continue;

                    float dx = Mathf.Max(Mathf.Max(x * CellSize - camera.x, camera.x - (x + 1) * CellSize), 0f);
                    float dz = Mathf.Max(Mathf.Max(z * CellSize - camera.z, camera.z - (z + 1) * CellSize), 0f);
                    float reach = distance + cell.Reach;
                    if (dx * dx + dz * dz <= reach * reach) handles.AddRange(cell.Handles);
                }
            }
        }

        private void PlaceUnplaced(VgScene scene)
        {
            foreach (int handle in _unplaced.AsSpan())
            {
                if (_instanceMeshSlots[handle] == 0 || _cellSlot[handle] >= 0) continue;

                Bounds bounds = scene.GetWorldBounds(handle);
                var key = (Mathf.FloorToInt(bounds.center.x / CellSize), Mathf.FloorToInt(bounds.center.z / CellSize));
                if (!_cells.TryGetValue(key, out Cell cell))
                {
                    cell = new Cell();
                    _cells[key] = cell;
                }
                float reach = bounds.extents.magnitude;
                cell.Reach = Mathf.Max(cell.Reach, reach);
                _largestReach = Mathf.Max(_largestReach, reach);
                _cellKey[handle] = key;
                _cellSlot[handle] = cell.Handles.Count;
                cell.Handles.Add(handle);
            }
            _unplaced.Clear();
        }

        private void RemoveFromCell(int handle)
        {
            int slot = _cellSlot[handle];
            if (slot < 0) return;

            List<int> handles = _cells[_cellKey[handle]].Handles;
            int last = handles[^1];
            handles[slot] = last;
            _cellSlot[last] = slot;
            handles.RemoveAt(handles.Count - 1);
            _cellSlot[handle] = -1;
        }

        private void SetInDynamicList(int handle, bool inSet)
        {
            int slot = _dynamicSlot[handle];
            if (inSet == slot >= 0) return;

            if (inSet)
            {
                _dynamicSlot[handle] = _dynamicList.Count;
                _dynamicList.Add(handle);
                return;
            }
            int last = _dynamicList[^1];
            _dynamicList[slot] = last;
            _dynamicSlot[last] = slot;
            _dynamicList.RemoveAt(_dynamicList.Count - 1);
            _dynamicSlot[handle] = -1;
        }

        // The wind instances of one grid cell, and the largest reach of the instances placed in it (it never shrinks).
        private sealed class Cell
        {
            public readonly List<int> Handles = new();
            public float Reach;
        }

        private static float Column(ReadOnlySpan<uint> record, int column)
        {
            float x = BitConverter.Int32BitsToSingle((int)record[column]);
            float y = BitConverter.Int32BitsToSingle((int)record[4 + column]);
            float z = BitConverter.Int32BitsToSingle((int)record[8 + column]);
            return x * x + y * y + z * z;
        }

        /// <summary>
        /// Reads the counters of the latest palette pass and waits for the GPU (tools and tests): palette entries, moving
        /// instances, instances past the capacity, threshold step.
        /// </summary>
        public (int Entries, int Moving, int Overflow, int Step) ReadCounters()
        {
            if (_counters == null) return default;

            var words = new uint[4];
            _counters.GetData(words, 0, 0, 4);
            return ((int)Math.Min(words[0], int.MaxValue), (int)words[1], (int)words[2], (int)words[3]);
        }

        /// <summary>The phase slice entries of the range wind meshes (VgWindSlices).</summary>
        public int SliceEntries => _sliceEntries;

        /// <summary>The instances in the latest GPU list: near the camera, or near it in the list before.</summary>
        public int ListedInstances => _listCount;

        /// <summary>The wind meshes whose phase slices are written in this frame (those of the moving ranges).</summary>
        public int SliceMeshCount => _sliceMeshCount;

        /// <summary>Binds the wind buffers of the position sites to a compute kernel.</summary>
        public void Bind(CommandBuffer cmd, ComputeShader shader, int kernel)
        {
            EnsureShared();
            bool live = _list.Count > 0 && _instances != null && _palette != null;
            cmd.SetComputeBufferParam(shader, kernel, InstancesId, live ? _instances : _placeholderRows);
            cmd.SetComputeBufferParam(shader, kernel, PaletteId, live ? _palette : _placeholderRows);
            BindStatic(cmd, shader, kernel);
        }

        private void BindGlobals(CommandBuffer cmd)
        {
            bool live = _list.Count > 0 && _instances != null && _palette != null;
            cmd.SetGlobalBuffer(InstancesId, live ? _instances : _placeholderRows);
            cmd.SetGlobalBuffer(PaletteId, live ? _palette : _placeholderRows);
            cmd.SetGlobalBuffer(MeshesId, _meshRows ?? _placeholderRows);
            cmd.SetGlobalBuffer(MapsId, _maps ?? _placeholderMaps);
            cmd.SetGlobalBuffer(RestId, _rest ?? _placeholderRows);
            cmd.SetGlobalBuffer(RangeStatesId, _rangeStates ?? _placeholderRows);
            cmd.SetGlobalBuffer(SlicesId, _slices ?? _placeholderMaps);
            cmd.SetGlobalBuffer(PreviousTurnsId, _previousTurns ?? _placeholderTurns);
            cmd.SetGlobalBuffer(PreviousSlicesId, _previousSlices ?? _placeholderTurns);
        }

        private static void EnsurePrevious(ref GraphicsBuffer buffer, int entries, string name)
        {
            if (buffer != null && buffer.count >= entries) return;

            buffer?.Dispose();
            buffer = new GraphicsBuffer(GraphicsBuffer.Target.Structured, entries, 8) { name = name };
        }

        private void BindStatic(CommandBuffer cmd, ComputeShader shader, int kernel)
        {
            cmd.SetComputeBufferParam(shader, kernel, MeshesId, _meshRows ?? _placeholderRows);
            cmd.SetComputeBufferParam(shader, kernel, MapsId, _maps ?? _placeholderMaps);
            cmd.SetComputeBufferParam(shader, kernel, RestId, _rest ?? _placeholderRows);
            cmd.SetComputeBufferParam(shader, kernel, RangeStatesId, _rangeStates ?? _placeholderRows);
            cmd.SetComputeBufferParam(shader, kernel, SlicesId, _slices ?? _placeholderMaps);
        }

        private void BindSceneBuffers(CommandBuffer cmd, int kernel, VgScene scene)
        {
            cmd.SetComputeBufferParam(_shader, kernel, MeshRowsId, scene.MeshData);
            cmd.SetComputeBufferParam(_shader, kernel, MeshTableRowsId, scene.MeshTable);
            scene.BindInstances(cmd, _shader, kernel);
        }

        private void CopyFieldGlobals(CommandBuffer cmd)
        {
            foreach (string name in FieldVectors) cmd.SetComputeVectorParam(_shader, name, Shader.GetGlobalVector(name));
            foreach (string name in FieldInts) cmd.SetComputeIntParam(_shader, name, Shader.GetGlobalInt(name));
            foreach (string name in FieldArrays8) CopyArray(cmd, name, 8);
            foreach (string name in FieldArrays16) CopyArray(cmd, name, 16);
            if (!_motion) return;

            foreach (string name in PreviousFieldVectors) cmd.SetComputeVectorParam(_shader, name, Shader.GetGlobalVector(name));
            foreach (string name in PreviousFieldInts) cmd.SetComputeIntParam(_shader, name, Shader.GetGlobalInt(name));
            foreach (string name in PreviousFieldArrays8) CopyArray(cmd, name, 8);
            foreach (string name in PreviousFieldArrays16) CopyArray(cmd, name, 16);
        }

        private readonly Dictionary<int, Vector4[]> _arrays = new();

        private void CopyArray(CommandBuffer cmd, string name, int length)
        {
            if (!_arrays.TryGetValue(length, out Vector4[] values)) _arrays[length] = values = new Vector4[length];
            Vector4[] global = Shader.GetGlobalVectorArray(name);
            Array.Clear(values, 0, length);
            if (global != null) Array.Copy(global, values, Math.Min(global.Length, length));
            cmd.SetComputeVectorArrayParam(_shader, name, values);
        }

        private void RequestCounters(CommandBuffer cmd)
        {
            // A request whose command buffer never ran (for example a camera that skipped its frame) gets no callback: a
            // later frame asks again.
            if (_readbackPending && Time.renderedFrameCount - _readbackFrame < 30) return;

            _readbackPending = true;
            _readbackFrame = Time.renderedFrameCount;
            cmd.RequestAsyncReadback(_counters, request =>
            {
                _readbackPending = false;
                if (_disposed || request.hasError) return;

                var words = request.GetData<uint>();
                LastPaletteEntries = (int)Math.Min(words[0], int.MaxValue);
                LastMovingInstances = (int)words[1];
                LastOverflow = (int)words[2];
                LastThresholdStep = (int)words[3];
                // Past three quarters of the capacity the next frame gets twice the entries.
                if (LastThresholdStep > 0 || LastOverflow > 0 || LastPaletteEntries > _paletteEntries / 4 * 3)
                {
                    _paletteNeed = Math.Min(_paletteEntries * 2, MaximumPaletteEntries);
                }
            });
        }

        private bool LoadShader()
        {
            if (_shader != null) return true;

            _shader = Resources.Load<ComputeShader>("LoogaVgWind");
            if (_shader == null) return false;

            _resetKernel = _shader.FindKernel("VgWindReset");
            _selectKernel = _shader.FindKernel("VgWindSelect");
            _argsKernel = _shader.FindKernel("VgWindArgs");
            _paletteKernel = _shader.FindKernel("VgWindPalette");
            _countKernel = _shader.FindKernel("VgWindCount");
            _slicesKernel = _shader.FindKernel("VgWindSlices");
            _rangeStatesKernel = _shader.FindKernel("VgWindRangeStates");
            return true;
        }

        private void EnsureShared()
        {
            if (_placeholderRows != null) return;

            _placeholderRows = new GraphicsBuffer(GraphicsBuffer.Target.Structured, 1, 16) { name = "Looga VG Wind None" };
            _placeholderRows.SetData(new uint[] { 0xFFFFFFFFu, 0u, 0u, 0u });
            _placeholderMaps = new GraphicsBuffer(GraphicsBuffer.Target.Structured, 1, 8) { name = "Looga VG Wind No Map" };
            _placeholderMaps.SetData(new uint[] { 0xFFFFFFFFu, 0xFFFFFFFFu });
            _placeholderTurns = new GraphicsBuffer(GraphicsBuffer.Target.Structured, 1, 8) { name = "Looga VG Wind No Turns" };
            _placeholderTurns.SetData(new uint[2]);
            // Entries, moving, overflow, threshold step, then the entries at each of the 8 threshold steps.
            _counters = new GraphicsBuffer(GraphicsBuffer.Target.Raw, 12, 4) { name = "Looga VG Wind Counters" };
            _counters.SetData(new uint[12]);
            // Zeroed before the first use: an indirect dispatch must never read stale arguments.
            _args = new GraphicsBuffer(GraphicsBuffer.Target.Raw | GraphicsBuffer.Target.IndirectArguments, 4, 4)
            {
                name = "Looga VG Wind Arguments"
            };
            _args.SetData(new uint[4]);
        }

        private void EnsureInstances(int highWater)
        {
            int slots = Math.Max(256, highWater);
            if (_instances != null && _instances.count >= slots) return;

            _instances?.Dispose();
            int capacity = Mathf.NextPowerOfTwo(slots);
            _instances = new GraphicsBuffer(GraphicsBuffer.Target.Structured, capacity, 16) { name = "Looga VG Wind Instances" };
            var inactive = new uint[capacity * 4];
            for (int index = 0; index < capacity; index++) inactive[index * 4] = 0xFFFFFFFFu;
            _instances.SetData(inactive);
        }

        // The state rows of the moving range slots. A new buffer starts with every slot at rest.
        private void EnsureRangeStates()
        {
            int rows = Math.Max(1, _stateSlots.Capacity) * StateRows;
            if (_rangeStates != null && _rangeStates.count >= rows) return;

            _rangeStates?.Dispose();
            _rangeStates = new GraphicsBuffer(GraphicsBuffer.Target.Structured, rows, 16)
            {
                name = "Looga VG Wind Range States"
            };
            var words = new uint[rows * 4];
            for (int row = StateRows - 1; row < rows; row += StateRows) words[row * 4 + 3] = Inactive;
            _rangeStates.SetData(words);
        }

        // The moving ranges for VgWindRangeStates: range, first state entry, wind mesh, slot capacity. The list is built
        // each frame (mesh indices can change) and uploads when it changes.
        private void UploadMoving()
        {
            int words = Math.Max(4, MovingRangeCount * 4);
            if (_movingWords.Length < words) _movingWords = new uint[Mathf.NextPowerOfTwo(words)];
            int count = 0;
            bool changed = false;
            foreach (WindRange range in _rangeList)
            {
                if (!range.Moving) continue;

                int word = count * 4;
                changed |= _movingWords[word] != (uint)range.Handle ||
                    _movingWords[word + 1] != (uint)range.StateStart ||
                    _movingWords[word + 2] != (uint)range.Mesh.Index ||
                    _movingWords[word + 3] != (uint)range.SlotCapacity;
                _movingWords[word] = (uint)range.Handle;
                _movingWords[word + 1] = (uint)range.StateStart;
                _movingWords[word + 2] = (uint)range.Mesh.Index;
                _movingWords[word + 3] = (uint)range.SlotCapacity;
                count++;
            }
            changed |= count != _movingCount;
            _movingCount = count;
            if (count == 0) return;

            if (_moving == null || _moving.count < count)
            {
                _moving?.Dispose();
                int capacity = Mathf.NextPowerOfTwo(Math.Max(64, count));
                _moving = new GraphicsBuffer(GraphicsBuffer.Target.Structured, capacity, 16)
                {
                    name = "Looga VG Wind Moving Ranges"
                };
                changed = true;
            }
            if (changed) _moving.SetData(_movingWords, 0, 0, count * 4);
        }

        private void UploadStatic()
        {
            if (!_staticDirty) return;

            _staticDirty = false;
            int mapWords = 0;
            int restRows = 0;
            foreach (WindMesh mesh in _meshList)
            {
                mesh.MapStart = mapWords / 2;
                mesh.RestStart = restRows / RestRows;
                mapWords += mesh.Map.Length;
                restRows += mesh.Rest.Length;
            }
            var maps = new uint[Math.Max(2, mapWords)];
            var rest = new Vector4[Math.Max(1, restRows)];
            foreach (WindMesh mesh in _meshList)
            {
                Array.Copy(mesh.Map, 0, maps, mesh.MapStart * 2, mesh.Map.Length);
                Array.Copy(mesh.Rest, 0, rest, mesh.RestStart * RestRows, mesh.Rest.Length);
            }
            _maps?.Dispose();
            _rest?.Dispose();
            _maps = new GraphicsBuffer(GraphicsBuffer.Target.Structured, maps.Length / 2, 8) { name = "Looga VG Wind Maps" };
            _maps.SetData(maps);
            _rest = new GraphicsBuffer(GraphicsBuffer.Target.Structured, rest.Length, 16) { name = "Looga VG Wind Rest" };
            _rest.SetData(rest);
        }

        // The mesh rows each frame: the material values can change (tuning, a held _WindTime).
        private void UploadMeshRows()
        {
            int words = Math.Max(1, _meshList.Count) * MeshRows * 4;
            if (_meshWords.Length != words) _meshWords = new uint[words];
            foreach (WindMesh mesh in _meshList)
            {
                int start = mesh.Index * MeshRows * 4;
                Material material = mesh.Material;
                _meshWords[start] = (uint)mesh.MapStart;
                _meshWords[start + 1] = (uint)mesh.GridWidth;
                _meshWords[start + 2] = (uint)mesh.GridHeight;
                _meshWords[start + 3] = (uint)mesh.BoneCount;
                _meshWords[start + 4] = (uint)mesh.RestStart;
                _meshWords[start + 5] = (uint)mesh.Prefix[0];
                _meshWords[start + 6] = (uint)mesh.Prefix[1];
                _meshWords[start + 7] = (uint)mesh.Prefix[2];
                WriteVector(start + 8, material != null ? material.GetVector(AngleId) : Vector4.zero);
                WriteVector(start + 12, material != null ? material.GetVector(FrequencyId) : Vector4.zero);
                WriteVector(start + 16, material != null ? material.GetVector(ParamsId) : Vector4.zero);
                WriteVector(start + 20, material != null ? material.GetVector(WindParamsId) : Vector4.zero);
                Vector4 direction = material != null ? material.GetVector(WindDirectionId) : Vector4.zero;
                float time = material != null && material.HasProperty(WindTimeId) ? material.GetFloat(WindTimeId) : -1f;
                float interaction = material != null && material.HasProperty(InteractionParamsId) ?
                    material.GetVector(InteractionParamsId).x : 0f;
                WriteVector(start + 24, new Vector4(direction.x, direction.y, time, interaction));
                WriteVector(start + 28, mesh.Reach);
            }
            if (_meshRows == null || _meshRows.count * 4 < words)
            {
                _meshRows?.Dispose();
                _meshRows = new GraphicsBuffer(GraphicsBuffer.Target.Structured, words / 4, 16) { name = "Looga VG Wind Meshes" };
            }
            _meshRows.SetData(_meshWords);
        }

        private void WriteVector(int start, Vector4 value)
        {
            _meshWords[start] = FloatBits(value.x);
            _meshWords[start + 1] = FloatBits(value.y);
            _meshWords[start + 2] = FloatBits(value.z);
            _meshWords[start + 3] = FloatBits(value.w);
        }

        private static uint FloatBits(float value)
        {
            return (uint)BitConverter.SingleToInt32Bits(value);
        }

        // The instances that can move for this camera (VgWindInstanceFade), then those of the last list that are not in it: only
        // these can hold a state that is not at rest. The camera of the last list can be a different one. A world has hundreds of
        // thousands of wind instances, and some hundred of them move.
        private void UploadList(CommandBuffer cmd, Vector3 camera)
        {
            (_near, _lastNear) = (_lastNear, _near);
            _near.Clear();
            AddCellInstances(camera, MatchShadowDistance ? LargestDistance : float.PositiveInfinity, _near);
            int words = (_instanceMeshSlots.Length + 63) / 64;
            if (_nearBits.Length < words) Array.Resize(ref _nearBits, words);
            words = (_near.Count + _lastNear.Count) * 2;
            if (_listWords.Length < words) _listWords = new uint[Mathf.NextPowerOfTwo(words)];
            _nearEntryBound = 0;
            _listCount = 0;
            foreach (int handle in _near)
            {
                WindMesh mesh = InstanceMesh(handle);
                _nearBits[handle >> 6] |= 1ul << (handle & 63);
                _nearEntryBound += HeaderEntries + mesh.BoneCount;
                AddToList(handle, (uint)mesh.Index);
            }
            foreach (int handle in _lastNear)
            {
                if ((_nearBits[handle >> 6] & 1ul << (handle & 63)) == 0ul) AddToList(handle, RestMesh);
            }
            foreach (int handle in _near) _nearBits[handle >> 6] = 0ul;
            if (_listBuffer == null || _listBuffer.count < _listCount)
            {
                _listBuffer?.Dispose();
                _active?.Dispose();
                int capacity = Mathf.NextPowerOfTwo(Math.Max(256, _listCount));
                _listBuffer = new GraphicsBuffer(GraphicsBuffer.Target.Structured, capacity, 8) { name = "Looga VG Wind List" };
                _active = new GraphicsBuffer(GraphicsBuffer.Target.Structured, capacity, 16) { name = "Looga VG Wind Moving" };
            }
            // In the order of the commands: each camera of a frame has its own list.
            if (_listCount > 0) cmd.SetBufferData(_listBuffer, _listWords, 0, 0, _listCount * 2);
        }

        private void AddToList(int handle, uint mesh)
        {
            _listWords[_listCount * 2] = (uint)handle;
            _listWords[_listCount * 2 + 1] = mesh;
            _listCount++;
        }
        #endregion

        public void Dispose()
        {
            _disposed = true;
            _instances?.Dispose();
            _palette?.Dispose();
            _meshRows?.Dispose();
            _maps?.Dispose();
            _rest?.Dispose();
            _counters?.Dispose();
            _listBuffer?.Dispose();
            _active?.Dispose();
            _args?.Dispose();
            _rangeStates?.Dispose();
            _slices?.Dispose();
            _sliceMeshes?.Dispose();
            _moving?.Dispose();
            _previousTurns?.Dispose();
            _previousSlices?.Dispose();
            _rangeStates = _slices = _sliceMeshes = _moving = _previousTurns = _previousSlices = null;
            _placeholderRows?.Dispose();
            _placeholderMaps?.Dispose();
            _placeholderTurns?.Dispose();
            _instances = _palette = _meshRows = _maps = _rest = _counters = _listBuffer = _active = _args = null;
            _placeholderRows = _placeholderMaps = _placeholderTurns = null;
        }

        /// <summary>Frees the native lists of the instances (VgScene.FreeInstanceLists).</summary>
        internal void FreeInstanceLists()
        {
            _instanceMeshSlots.Dispose();
            _listIndex.Dispose();
            _wantedFrames.Dispose();
            _dynamic.Dispose();
            _dynamicSlot.Dispose();
            _cellKey.Dispose();
            _cellSlot.Dispose();
            _list.Dispose();
            _unplaced.Dispose();
        }
    }
}
