using System;
using System.Collections.Generic;
using UnityEngine;
using UnityEngine.Experimental.Rendering;
using UnityEngine.Rendering;

namespace LoogaSoft.VirtualGeometry
{
    /// <summary>The wind instances that a view selects (VgViewParameters.WindCasters, _VgWindCasters).</summary>
    internal enum VgWindCasters
    {
        /// <summary>All instances.</summary>
        All = 0,
        /// <summary>
        /// No wind instances of the dynamic set (VgScene.WindDynamicFlag): a cached fill of a level that must not cache
        /// moving casters.
        /// </summary>
        Without = 1,
        /// <summary>Only the wind instances of the dynamic set: the dynamic view of that level.</summary>
        Only = 2
    }

    /// <summary>The camera values of one view selection.</summary>
    internal struct VgViewParameters
    {
        public Camera Camera;
        public Vector3 LodPosition;
        // Pixels of one world unit at a distance of one unit (perspective) or at any distance (orthographic).
        public float PixelsPerUnit;
        public bool Orthographic;
        public float ErrorPixels;
        // The largest error of a coarser cut that stays above the voxel clusters of each mesh (LoogaVgCull.compute,
        // MeshErrorLimit): dynamic wind views (VgWindCasters.Only) and cameras at low quality. At most ErrorPixels = none.
        public float TriangleErrorPixels;
        // Dynamic wind views: the error of the cut of a mesh whose cut is already in its voxel clusters (fewer, larger
        // bricks, LoogaVgCull.compute MeshErrorLimit). At most ErrorPixels = no coarser voxel cut.
        public float WindBrickErrorPixels;
        // Shadow views of coarse levels: an instance whose estimated footprint (twice its bounds radius in texels) is
        // under this many texels draws nothing (Unreal IsDetailGeometry, VgShadowCaster.GetCoarseCasterPixels). 0 = off.
        public float CoarseCasterPixels;
        public Matrix4x4 CullingMatrix;
        // Software raster: the largest cluster screen box and triangle area in pixels (0 = hardware raster only).
        public float SoftwarePixels;
        public float SoftwareTriangleArea;
        // Camera views: the longest triangle edge in pixels of an opaque cluster in the software raster (0 = the box rule).
        public float SoftwareEdgePixels;
        // The non-jittered GPU view projection (software list choice, occlusion) and the jittered one of the hardware
        // raster.
        public Matrix4x4 CameraViewProjection;
        public Matrix4x4 RasterViewProjection;
        public int Width;
        public int Height;
        public bool Occlusion;
        // The hardware raster writes the visibility buffer with 64-bit atomics (the software raster target) instead of a
        // render texture.
        public bool VisibilityBuffer;
        // The software raster writes the visibility render texture itself (VgCameraRenderer.SharedRasterTarget).
        public bool SharedRaster;
        // The capacities of each visible cluster list, of the deferred cluster list and of each brick list in this frame.
        // ListCapacities (when set) gives each triangle list its own capacity; else each list has ListCapacity.
        public VgCapacity ListCapacities;
        public int ListCapacity;
        public int DeferredCapacity;
        public int BrickCapacity;
        // The capacity of the part instance list (assembly pass); at least one triangle list capacity is used.
        public int PartInstanceCapacity;
        // Shadow views: the culling planes (Planes[PlaneOffset] to Planes[PlaneOffset + PlaneCount - 1], at most
        // VgView.MaximumPlanes). Null Planes: the frustum planes of CullingMatrix. A shadow view selects only the
        // instances that cast shadows.
        public Plane[] Planes;
        public int PlaneOffset;
        public int PlaneCount;
        public bool ShadowView;
        // Shadow views: which wind instances (VG_WIND, skeleton wind) the view selects (VgWindCasters). Moving casters
        // must not go into a cached level whose receivers within the wind distance read it (as the mesh casters,
        // LoogaShadowCasterView.WindCached): there they draw each frame in the level's dynamic view.
        public VgWindCasters WindCasters;
        // Shadow views with the software raster: the selection marks the bins of each software cluster in ShadowMask
        // (from word ShadowMaskWord, ShadowBins bins on each axis). ShadowMarkTile: xy = the tile origin in atlas texels,
        // z = the margin in texels, w = the tile size - 1. Null ShadowMask: no marks.
        public GraphicsBuffer ShadowMask;
        public int ShadowMaskWord;
        public int ShadowBins;
        public Vector4 ShadowMarkTile;
        // Fill views of a GPU-owned shadow page table: an instance or cluster is selected only when its texel box
        // touches the texels that a page to fill fills (LoogaSoft.Shadows.LoogaShadowPageMask, PageRects per table slot).
        // Null PageMasks: no page test.
        public GraphicsBuffer PageMasks;
        public GraphicsBuffer PageRects;
        public int PageMaskLevel;
        // True: the test takes whole pages, not their rects.
        public bool PageMaskWholePages;
        public int PageMaskWord;
        public Vector2Int PageMaskFirst;
        public int PageMaskWindow;
        public Vector4 PageMaskRowX;
        public Vector4 PageMaskRowY;
        // Null, or the marks of the pages under the selected clusters, and the texels around the cluster boxes
        // (LoogaShadowCasterViews.DynamicPageMarks). With marks, the test takes whole pages.
        public GraphicsBuffer PageMarks;
        public float PageMarkMargin;
        // Null, or the static pages that can hide the clusters of a view with marks (LoogaShadowCasterViews.PageOccluders,
        // PageBounds), and the row from the world position to their depth.
        public GraphicsBuffer PageOccluders;
        public GraphicsBuffer PageBounds;
        public Vector4 PageMaskRowZ;
    }

    /// <summary>
    /// The state of one view (one camera): the Hi-Z pyramid of its last frame, the list and dispatch arguments, the
    /// statistics and the bin data of the material resolve. The large lists and targets of a frame are in the shared
    /// <see cref="VgFrameBuffers"/> of the renderer: a view uses them only during its own frame. The renderer records, in
    /// this order: <see cref="RecordMain"/>, the main lists, <see cref="RecordRasterClear"/>, <see cref="RecordRaster"/>
    /// (pass 0), <see cref="RecordHzb"/>,
    /// <see cref="RecordPost"/>, the post lists, <see cref="RecordRaster"/> (pass 1).
    /// </summary>
    internal sealed partial class VgView : IDisposable
    {
        /// <summary>Lists of one pass: three hardware size bins and the software raster list.</summary>
        public const int PassLists = 4;

        /// <summary>The hardware size bins of one pass.</summary>
        public const int HardwareLists = 3;

        /// <summary>Lists of both passes.</summary>
        public const int ListCount = PassLists * 2;

        /// <summary>
        /// The draw arguments of all lists: both passes, then the masked lists of a camera view (8 main, 9 post), then
        /// its brick lists (10 main, 11 post; dispatch counts, no draws). A shadow view puts its masked list at 4 and its
        /// brick list at 5. The merge draws follow.
        /// </summary>
        public const int ArgumentLists = ListCount + 4;

        /// <summary>
        /// The size bins of a masked list, as the hardware bins (up to 32, 64 and 128 triangles: 96, 192 and 384 vertices
        /// for each cluster draw). Unreal Nanite draws only the real triangles of a cluster (mesh shaders, or vertex reuse
        /// batches of about 32 triangles); Unity has no mesh shaders.
        /// </summary>
        public const int MaskedBins = 3;

        /// <summary>The vertices of a masked list record: a draw of the whole list takes the largest size bin.</summary>
        public const int MaskedListVertices = 384;

        /// <summary>
        /// The most masked material bins that the masked raster bins sort (VG_MAX_MASKED_RASTER_BINS in
        /// LoogaVgCull.compute). A frame with more masked bins draws each masked bin over the whole size regions.
        /// </summary>
        public const int MaximumMaskedRasterBins = 64;

        // The records of the masked raster bins: for each pass and size region, one for each masked bin.
        private const int MaskedBinRecords = 2 * MaskedBins * MaximumMaskedRasterBins;

        /// <summary>
        /// Words of the statistics buffer (word 8: the largest brick list count; 9 and 10: the part instances of the main
        /// and the post pass; 11: the dropped part instances; from <see cref="StatisticsListWord"/>: the count of each
        /// list; <see cref="HierarchyNodesWord"/> and the next word: the largest node entry and candidate cluster counts of
        /// the hierarchy traversal). From <see cref="StatisticsPeakWord"/>: the largest value of each word since the last
        /// camera readback (LoogaVgCull.compute VgClear).
        /// </summary>
        public const int StatisticsWords = 2 * StatisticsPeakWord;

        /// <summary>
        /// The count words of one frame, and the first peak word (LoogaVgCull.compute VG_STATISTICS_PEAKS).
        /// </summary>
        public const int StatisticsPeakWord = HierarchyNodesWord + 2;

        /// <summary>
        /// The statistics word of the largest node entry count of a hierarchy traversal pass; the next word holds the
        /// largest candidate cluster count (LoogaVgCull.compute VgSelectNodes).
        /// </summary>
        public const int HierarchyNodesWord = StatisticsListWord + VgFrameBuffers.MaximumLists;

        /// <summary>The statistics word of the count of list 0 (LoogaVgCull.compute VgStatisticsListWord).</summary>
        public const int StatisticsListWord = 12;

        /// <summary>The most culling planes of a view (ShadowSplitData.maximumCullingPlaneCount).</summary>
        public const int MaximumPlanes = 10;

        /// <summary>
        /// The words of <see cref="BinData"/>: tile count, first tile and cursor of each bin, the overflow count (tiles of
        /// the bins that did not fit the tile list) and the tile count of all bins.
        /// </summary>
        public const int BinStartWord = VgScene.MaximumMaterialBins;
        public const int BinOverflowWord = VgScene.MaximumMaterialBins * 3;
        public const int BinTotalWord = BinOverflowWord + 1;
        public const int BinDataWords = BinOverflowWord + 4;

        /// <summary>The size of a classification tile in pixels.</summary>
        public const int TileSize = 8;

        private readonly VgFrameBuffers _frame;

        // Dispatches of three words: main selection, main software raster, post selection, deferred clusters, post
        // software raster, main brick raster, post brick raster, part selection, span selection, unused, candidate
        // clusters (of the current pass).
        private const int SelectArgumentWords = 33;

        // The byte offset of the candidate cluster dispatch (LoogaVgCull.compute VG_CANDIDATE_DISPATCH).
        private const int CandidateDispatchOffset = 120;

        // The level argument slots of the hierarchy traversal (LoogaVgCull.compute VG_LEVEL_SLOTS, VG_LEVEL_SLOT_BYTES):
        // 8 words each (x, y, z groups, entry count, first entry), one buffer for the even and one for the odd levels.
        private const int LevelSlots = VgScene.MaximumHierarchyLevels + 2;
        private const int LevelSlotWords = 8;
        // The node levels that a dispatch of the traversal of one view visits (LoogaVgCull.compute VG_GROUP_LEVELS).
        private const int GroupLevels = 3;

        // The first capacities of the node entry and candidate cluster lists of a view, and the largest. The lists grow
        // from the statistics readback (GrowHierarchyLists).
        private const int InitialNodeCapacity = 16384;
        private const int InitialCandidateCapacity = 65536;
        private const int MaximumHierarchyEntries = 1 << 24;
        // Fewer than VgCapacity.ShrinkFrames: a cached shadow level fills rarely, and one full fill of a world load can need
        // 100 MB of candidates.
        private const int HierarchyShrinkReadbacks = 60;
        private static readonly int NodesId = Shader.PropertyToID("_VgNodes");
        private static readonly int CandidatesId = Shader.PropertyToID("_VgCandidates");
        private static readonly int CandidatesReadId = Shader.PropertyToID("_VgCandidatesRead");
        private static readonly int NodeCapacityId = Shader.PropertyToID("_VgNodeCapacity");
        private static readonly int CandidateCapacityId = Shader.PropertyToID("_VgCandidateCapacity");
        private static readonly int HierarchyLevelId = Shader.PropertyToID("_VgHierarchyLevel");
        private static readonly int LevelArgsEvenId = Shader.PropertyToID("_VgLevelArgsEven");
        private static readonly int LevelArgsOddId = Shader.PropertyToID("_VgLevelArgsOdd");
        private static readonly int LevelArgsReadId = Shader.PropertyToID("_VgLevelArgsRead");
        private static readonly int LevelArgsNextId = Shader.PropertyToID("_VgLevelArgsNext");
        // The header words before the first entry of both lists (LoogaVgCull.compute VG_HIERARCHY_HEADER_BYTES).
        private const int HierarchyHeaderWords = 4;

        // The byte offset of the part selection dispatch in the select arguments.
        private const int PartDispatchOffset = 84;

        // The byte offset of the span selection dispatch in the select arguments (VgPrepareSpans).
        private const int SpanDispatchOffset = 96;

        /// <summary>
        /// The spans of long selection scans that one pass can list (LoogaVgCull.compute _VgSpans: VgSelectClusters lists
        /// the rest of a long scan as spans of 16 chunks of 64 clusters, VgSelectSpans selects them with one group each).
        /// A span past it stays with the group that found it. 16384 spans hold the scans of about 270 instances of a mesh
        /// of 60 k clusters, each in full view.
        /// </summary>
        internal const int SpanCapacity = 16384;
        private static readonly int SpansId = Shader.PropertyToID("_VgSpans");
        private static readonly int SpanCapacityId = Shader.PropertyToID("_VgSpanCapacity");

        // The record views of the scene buffers (16-byte rows). The mesh pool has only this view (VgScene.CreatePool).
        private static readonly int MeshRowsId = Shader.PropertyToID("_VgMeshRows");
        private static readonly int MeshTableRowsId = Shader.PropertyToID("_VgMeshTableRows");
        private static readonly int DrawArgumentsId = Shader.PropertyToID("_VgDrawArguments");
        private static readonly int SelectArgumentsId = Shader.PropertyToID("_VgSelectArguments");
        private static readonly int VisibleInstancesId = Shader.PropertyToID("_VgVisibleInstances");
        private static readonly int PostInstancesId = Shader.PropertyToID("_VgPostInstances");
        private static readonly int DeferredClustersId = Shader.PropertyToID("_VgDeferredClusters");
        private static readonly int PartInstancesId = Shader.PropertyToID("_VgPartInstances");
        private static readonly int MaxPartInstancesId = Shader.PropertyToID("_VgMaxPartInstances");
        private static readonly int VisibleId = Shader.PropertyToID("_VgVisible");
        private static readonly int StatisticsId = Shader.PropertyToID("_VgStatistics");
        private static readonly int InstanceCountId = Shader.PropertyToID("_VgInstanceCount");
        private static readonly int RangeCountId = Shader.PropertyToID("_VgRangeCount");
        private static readonly int RangeListCapacityId = Shader.PropertyToID("_VgRangeListCapacity");
        private static readonly int ChunkCountId = Shader.PropertyToID("_VgChunkCount");
        private static readonly int ChunksId = Shader.PropertyToID("_VgInstanceChunks");
        private static readonly int ChunkSlotsId = Shader.PropertyToID("_VgInstanceChunkSlots");
        private static readonly int ChunkGrowthId = Shader.PropertyToID("_VgChunkWindGrowth");
        private static readonly int VisibleRangesId = Shader.PropertyToID("_VgVisibleRanges");
        private static readonly int VisibleRangesReadId = Shader.PropertyToID("_VgVisibleRangesRead");
        private static readonly int PhaseId = Shader.PropertyToID("_VgPhase");
        private static readonly int MaskedListsId = Shader.PropertyToID("_VgMaskedLists");
        private static readonly int BrickListsId = Shader.PropertyToID("_VgBrickLists");
        private static readonly int MaxVisibleId = Shader.PropertyToID("_VgMaxVisible");
        private static readonly int MaxBricksId = Shader.PropertyToID("_VgMaxBricks");
        private static readonly int FirstBrickListId = Shader.PropertyToID("_VgFirstBrickList");
        private static readonly int ListRangesId = Shader.PropertyToID("_VgListRanges");
        private static readonly int ListLayoutId = Shader.PropertyToID("_VgListLayout");
        private static readonly int TriangleEntriesId = Shader.PropertyToID("_VgTriangleEntries");
        private static readonly int BrickInverseViewProjId = Shader.PropertyToID("_VgBrickInverseViewProj");
        private static readonly int BrickRasterSizeId = Shader.PropertyToID("_VgBrickRasterSize");
        private static readonly int MaxDeferredId = Shader.PropertyToID("_VgMaxDeferred");
        private static readonly int PlanesId = Shader.PropertyToID("_VgPlanes");
        private static readonly int PlaneCountId = Shader.PropertyToID("_VgPlaneCount");
        private static readonly int ShadowViewId = Shader.PropertyToID("_VgShadowView");
        private static readonly int WindCastersId = Shader.PropertyToID("_VgWindCasters");
        private static readonly int InstanceListId = Shader.PropertyToID("_VgInstanceList");
        private static readonly int InstanceListCountId = Shader.PropertyToID("_VgInstanceListCount");
        private static readonly int ShadowMaskId = Shader.PropertyToID("_VgShadowMask");
        private static readonly int ShadowMarkParametersId = Shader.PropertyToID("_VgShadowMarkParameters");
        private static readonly int ShadowMarkTileId = Shader.PropertyToID("_VgShadowMarkTile");
        private static readonly int PageMasksId = Shader.PropertyToID("_VgPageMasks");
        private static readonly int PageRectsId = Shader.PropertyToID("_VgPageRects");
        private static readonly int PageMaskParametersId = Shader.PropertyToID("_VgPageMaskParameters");
        private static readonly int PageMaskWindowId = Shader.PropertyToID("_VgPageMaskWindow");
        private static readonly int PageMaskRowXId = Shader.PropertyToID("_VgPageMaskRowX");
        private static readonly int PageMaskRowYId = Shader.PropertyToID("_VgPageMaskRowY");
        private static readonly int PageMarksId = Shader.PropertyToID("_VgPageMarks");
        private static readonly int PageOccludersId = Shader.PropertyToID("_VgPageOccluders");
        private static readonly int PageBoundsId = Shader.PropertyToID("_VgPageBounds");
        private static readonly int PageMaskRowZId = Shader.PropertyToID("_VgPageMaskRowZ");
        private static readonly int PageOcclusionId = Shader.PropertyToID("_VgPageOcclusion");
        private static readonly int PageMarkMarginId = Shader.PropertyToID("_VgPageMarkMargin");
        private static readonly int LodCameraId = Shader.PropertyToID("_VgLodCamera");
        private static readonly int OrthographicId = Shader.PropertyToID("_VgOrthographic");
        private static readonly int ErrorPixelsId = Shader.PropertyToID("_VgErrorPixels");
        private static readonly int TriangleErrorPixelsId = Shader.PropertyToID("_VgTriangleErrorPixels");
        private static readonly int WindBrickErrorPixelsId = Shader.PropertyToID("_VgWindBrickErrorPixels");
        private static readonly int CoarseCasterPixelsId = Shader.PropertyToID("_VgCoarseCasterPixels");
        private static readonly int MeshEntryWordsId = Shader.PropertyToID("_VgMeshEntryWords");
        private static readonly int SoftwarePixelsId = Shader.PropertyToID("_VgSoftwarePixels");
        private static readonly int SoftwareTriangleAreaId = Shader.PropertyToID("_VgSoftwareTriangleArea");
        private static readonly int SoftwareEdgePixelsId = Shader.PropertyToID("_VgSoftwareEdgePixels");
        private static readonly int CameraViewProjId = Shader.PropertyToID("_VgCameraViewProj");
        private static readonly int ScreenSizeId = Shader.PropertyToID("_VgScreenSize");
        private static readonly int HzbId = Shader.PropertyToID("_VgHzb");
        private static readonly int HzbViewProjId = Shader.PropertyToID("_VgHzbViewProj");
        private static readonly int HzbSizeId = Shader.PropertyToID("_VgHzbSize");
        private static readonly int DepthSourceId = Shader.PropertyToID("_VgDepthSource");
        private static readonly int HzbSourceId = Shader.PropertyToID("_VgHzbSource");
        private static readonly int HzbTargetId = Shader.PropertyToID("_VgHzbTarget");
        private static readonly int HzbSizesId = Shader.PropertyToID("_VgHzbSizes");
        private static readonly int RasterTargetId = Shader.PropertyToID("_VgRasterTarget");
        internal static readonly int RasterTextureId = Shader.PropertyToID("_VgRasterTexture");
        // LoogaVgRaster.compute: the software raster writes the visibility texture.
        private const string SharedRasterKeyword = "VG_SHARED_RASTER";
        private static readonly int RasterViewProjId = Shader.PropertyToID("_VgRasterViewProj");
        private static readonly int RasterSizeId = Shader.PropertyToID("_VgRasterSize");
        private static readonly int RasterCullSignId = Shader.PropertyToID("_VgRasterCullSign");
        private static readonly int RasterRayStartId = Shader.PropertyToID("_VgRasterRayStart");
        private static readonly int RasterRayDirectionId = Shader.PropertyToID("_VgRasterRayDirection");
        private static readonly int RasterRayXId = Shader.PropertyToID("_VgRasterRayX");
        private static readonly int RasterRayYId = Shader.PropertyToID("_VgRasterRayY");
        private static readonly int RasterRayDepthId = Shader.PropertyToID("_VgRasterRayDepth");
        private static readonly int RasterBrickPassId = Shader.PropertyToID("_VgRasterBrickPass");
        // GPU timing of the software rasters (profiler markers).
        private static readonly ProfilingSampler TriangleRasterSampler = new("Looga VG Triangle Software Raster");
        private static readonly ProfilingSampler BrickRasterSampler = new("Looga VG Brick Raster");
        private static readonly int BrickBinId = Shader.PropertyToID("_VgBrickBin");
        private static readonly int BrickBinFlagsId = Shader.PropertyToID("_VgBrickBinFlags");
        private static readonly int BrickAlphaTextureId = Shader.PropertyToID("_VgBrickAlphaTexture");
        private static readonly int BrickAlphaStId = Shader.PropertyToID("_VgBrickAlphaST");
        private static readonly int BrickAlphaSizeId = Shader.PropertyToID("_VgBrickAlphaSize");

        /// <summary>
        /// The SubShader tag that names the texture property whose alpha cuts a masked material in the software raster of
        /// its masked triangles (for example "_BaseMap"; the name is older than this use): an alpha pass for its bin, with
        /// the texture _ST. Voxel bricks do not use it: occupied voxels are solid, as Unreal Nanite voxels.
        /// </summary>
        public const string BrickAlphaTag = "VgBrickAlpha";

        /// <summary>
        /// The SubShader tag that names the float property of the alpha cutoff of <see cref="BrickAlphaTag"/> (for example
        /// "_Cutoff"): the alpha test of the material. Without the tag the cutoff is 0.5.
        /// </summary>
        public const string BrickCutoffTag = "VgBrickCutoff";

        // The bins with an alpha pass of this frame (_VgBrickBinFlags: bit set = the bin has a pass), uploaded each frame.
        private readonly uint[] _brickBinBits = new uint[VgScene.MaximumMaterialBins / 32];
        private readonly List<(int Bin, Texture Texture, Vector4 Scale, float Cutoff)> _brickAlphaPasses = new();
        private GraphicsBuffer _brickBinFlags;
        private static readonly int RasterPairsId = Shader.PropertyToID("_VgRasterPairs");
        private static readonly int RasterListId = Shader.PropertyToID("_VgRasterList");
        private static readonly int RasterDispatchOffsetId = Shader.PropertyToID("_VgRasterDispatchOffset");
        private static readonly int RasterWidthId = Shader.PropertyToID("_VgRasterWidth");
        private static readonly int MaterialBinsId = Shader.PropertyToID("_VgMaterialBins");
        private static readonly int VisibilityTextureId = Shader.PropertyToID("_VgVisibilityTexture");
        private static readonly int VisibilityBufferId = Shader.PropertyToID("_VgVisibilityBuffer");
        private static readonly int VisibilityWidthId = Shader.PropertyToID("_VgVisibilityWidth");
        private static readonly int VisibilityFromBufferId = Shader.PropertyToID("_VgVisibilityFromBuffer");
        private static readonly int BinDataId = Shader.PropertyToID("_VgBinData");
        private static readonly int TileMasksId = Shader.PropertyToID("_VgTileMasks");
        private static readonly int BinTilesId = Shader.PropertyToID("_VgBinTiles");
        private static readonly int BinArgumentsId = Shader.PropertyToID("_VgBinArguments");
        private static readonly int BinDispatchId = Shader.PropertyToID("_VgBinDispatch");
        private static readonly int ClassifyParametersId = Shader.PropertyToID("_VgClassifyParameters");
        private static readonly int ClassifySizeId = Shader.PropertyToID("_VgClassifySize");

        private readonly ComputeShader _shader;
        private readonly int _clearKernel;
        private readonly int _cullKernel;
        // Missing while a shader import and the script reload disagree: the dynamic wind views then scan all instances.
        private readonly int _cullListKernel;
        // The range cull kernels, or -1 while a shader import and the script reload disagree (no range draws then).
        private readonly int _rangeCullKernel;
        private readonly int _prepareRangeSlotsKernel;
        private readonly int _rangeSlotsKernel;
        private readonly int _prepareKernel;
        private readonly int _selectKernel;
        private readonly int _preparePostKernel;
        private readonly int _cullPostKernel;
        private readonly int _postKernel;
        private readonly int _preparePartsKernel;
        private readonly int _partsKernel;
        private readonly int _prepareSpansKernel;
        private readonly int _spansKernel;
        // The hierarchy traversal kernels (-1 while a shader import and the script reload disagree).
        private readonly int _prepareNodesKernel;
        private readonly int _nodesKernel;
        private readonly int _candidatesKernel;
        private GraphicsBuffer _nodes;
        private GraphicsBuffer _candidates;
        // The level arguments of the even and the odd levels (dispatch arguments, read and written by the traversal).
        private GraphicsBuffer[] _levelArguments;
        private int _nodeCapacity = InitialNodeCapacity;
        private int _candidateCapacity = InitialCandidateCapacity;
        // The largest hierarchy needs since the last shrink check (ShrinkHierarchyLists).
        private int _peakNodes;
        private int _peakCandidates;
        private int _hierarchyReadbacks;
        private readonly int _finishKernel;
        // LoogaVgCull.compute: wave appends for the hardware-only raster (see the shader).
        private readonly LocalKeyword _waveAppend;
        private bool _waveAppendEnabled;
        private readonly int _hzbFromDepthKernel;
        private readonly int _hzbMipKernel;
        private readonly int _brickIndexedArgsKernel;
        private readonly int _expandBrickGroupsKernel;
        private GraphicsBuffer _brickIndexedArguments;
        // The brick groups of the grouped brick shadow draw (VgExpandBrickGroups), and whether the last arguments are grouped.
        private GraphicsBuffer _brickGroups;
        // The dispatch of VgExpandBrickGroups. Not in _brickIndexedArguments, which the kernel writes: Unity then left out the
        // wait between the kernel and the draw.
        private GraphicsBuffer _brickGroupDispatch;
        private bool _brickGroupsDrawn;
        // The brick setups of a dynamic wind view (VgExpandBrickSetups): their capacity in brick slots, the slots that the
        // last read frame asked for, the readbacks in a row that needed less than BrickSetupShrinkShare of the capacity,
        // and whether the last arguments wrote setups.
        private GraphicsBuffer _brickSetups;
        private int _brickSetupCapacity;
        private int _brickSetupNeed;
        private int _brickSetupLowReadbacks;
        private bool _brickSetupPending;
        private bool _brickSetupsDrawn;
        private RenderTexture _pixelBins;
        private RenderTexture _shadeBins;
        private RenderTexture _shadowPoses;
        private int _shareKernel;
        /// <summary>The pixel bins of the resolve (LoogaVgResolve.hlsl, LoogaVgClassify.compute).</summary>
        internal static readonly int PixelBinsId = Shader.PropertyToID("_VgPixelBins");
        /// <summary>1 while _VgPixelBins holds this frame's classification, 0 with the placeholder.</summary>
        internal static readonly int PixelBinsValidId = Shader.PropertyToID("_VgPixelBinsValid");
        private static readonly int BrickIndexedArgsId = Shader.PropertyToID("_VgBrickIndexedArgs");
        private static readonly int BrickGroupArgsId = Shader.PropertyToID("_VgBrickGroupArgs");
        private static readonly int BrickGroupsId = Shader.PropertyToID("_VgBrickGroups");
        private static readonly int BrickGroupCapacityId = Shader.PropertyToID("_VgBrickGroupCapacity");
        private static readonly int BrickSetupsId = Shader.PropertyToID("_VgBrickSetups");
        private static readonly int BrickSetupCapacityId = Shader.PropertyToID("_VgBrickSetupCapacity");
        private static readonly int BrickLightId = Shader.PropertyToID("_VgBrickLight");
        private readonly ComputeShader _rasterShader;
        private readonly int _rasterClearKernel;
        private readonly int _rasterKernel;
        private readonly int _rasterAlphaKernel;
        private readonly int _windRasterKernel;
        private readonly int _windRasterArgsKernel;
        private readonly int _brickKernel;
        private readonly int _largeArgsKernel;
        private readonly int _largeBrickKernel;
        // The large bricks of a pass (word 0 the count, then brick list entries) and their dispatch
        // (LoogaVgRaster.compute VgRasterBricks, VgBrickLargeArgs, VgRasterLargeBricks).
        private GraphicsBuffer _brickLarge;
        private GraphicsBuffer _spans;

        // The span list of the selection (LoogaVgCull.compute _VgSpans), created on first use.
        private GraphicsBuffer Spans => _spans ??= new GraphicsBuffer(GraphicsBuffer.Target.Raw, 1 + SpanCapacity * 2, 4)
        {
            name = "Looga VG Select Spans"
        };
        private GraphicsBuffer _brickLargeArgs;
        // Raster bins (LoogaVgRaster.compute VgRasterBin*): with alpha passes, the entries of the software list of a pass
        // sorted by raster bin, so each alpha pass draws only its entries (as Nanite's raster bins).
        private const int MaximumRasterBins = 257;
        private const int RasterBinWords = 6;
        private const int RasterSetWords = 4 + MaximumRasterBins * RasterBinWords;
        private readonly int _binStartKernel;
        private readonly int _binCountKernel;
        private readonly int _binPrefixKernel;
        private readonly int _binScatterKernel;
        private GraphicsBuffer _rasterBins;
        private GraphicsBuffer _rasterBinArgs;
        private GraphicsBuffer _rasterBinEntries;
        private bool _rasterBinned;
        /// <summary>Diagnosis: false draws every alpha pass over the whole list (no raster bins).</summary>
        internal static bool UseRasterBins = true;
        /// <summary>Diagnosis (cost only, wrong look): false draws the software triangles without material alpha.</summary>
        internal static bool DiagnosisTriangleAlpha = true;
        /// <summary>Diagnosis: false draws each masked bin over the whole size regions (no masked raster bins).</summary>
        internal static bool UseMaskedRasterBins = true;
        private readonly int _maskedBinCountKernel;
        private readonly int _maskedBinPrefixKernel;
        private readonly int _maskedBinScatterKernel;
        private readonly GraphicsBuffer _maskedBinData;
        private readonly GraphicsBuffer _maskedBinArguments;
        private readonly GraphicsBuffer _maskedBinDispatch;
        private readonly GraphicsBuffer _maskedBinFlags;
        // The masked bins of the last main pass (bit n: material bin n) and those that the flag buffer holds.
        private readonly uint[] _maskedBinWords = new uint[VgScene.MaximumMaterialBins / 32];
        private readonly uint[] _uploadedMaskedBinWords = new uint[VgScene.MaximumMaterialBins / 32];
        private bool _maskedBinFlagsUploaded;
        private int _maskedBinCount;
        private static readonly int MaskedBinDataId = Shader.PropertyToID("_VgMaskedBinData");
        private static readonly int MaskedBinArgumentsId = Shader.PropertyToID("_VgMaskedBinArguments");
        private static readonly int MaskedBinEntriesId = Shader.PropertyToID("_VgMaskedBinEntries");
        private static readonly int MaskedBinDispatchId = Shader.PropertyToID("_VgMaskedBinDispatch");
        private static readonly int MaskedBinDispatchReadId = Shader.PropertyToID("_VgMaskedBinDispatchRead");
        private static readonly int MaskedBinFlagsId = Shader.PropertyToID("_VgMaskedBinFlags");
        private static readonly int MaskedBinCountId = Shader.PropertyToID("_VgMaskedBinCount");
        private static readonly int MaskedBinCapacityId = Shader.PropertyToID("_VgMaskedBinCapacity");
        private static readonly int MaskedBinnedId = Shader.PropertyToID("_VgMaskedBinned");
        private static readonly int MaskedBinRecordId = Shader.PropertyToID("_VgMaskedBinRecord");
        // No bin with brick alpha: bound for the diagnosis switches above.
        private GraphicsBuffer _noBrickBinFlags;
        private static readonly int RasterBinsId = Shader.PropertyToID("_VgRasterBins");
        private static readonly int RasterBinsReadId = Shader.PropertyToID("_VgRasterBinsRead");
        private static readonly int RasterBinEntriesId = Shader.PropertyToID("_VgRasterBinEntries");
        private static readonly int RasterBinEntriesReadId = Shader.PropertyToID("_VgRasterBinEntriesRead");
        private static readonly int RasterBinArgsId = Shader.PropertyToID("_VgRasterBinArgs");
        private static readonly int RasterBinArgsReadId = Shader.PropertyToID("_VgRasterBinArgsRead");
        private static readonly int RasterBinnedId = Shader.PropertyToID("_VgRasterBinned");
        private static readonly int RasterBinId = Shader.PropertyToID("_VgRasterBin");
        private static readonly int RasterBinSetId = Shader.PropertyToID("_VgRasterBinSet");
        private static readonly int RasterBinCountId = Shader.PropertyToID("_VgRasterBinCount");
        private static readonly int RasterBinRegionsId = Shader.PropertyToID("_VgRasterBinRegions");
        private static readonly uint[] ZeroWord = { 0u };
        private static readonly int BrickLargeId = Shader.PropertyToID("_VgBrickLarge");
        private static readonly int BrickLargeArgsId = Shader.PropertyToID("_VgBrickLargeArgs");
        private readonly ComputeShader _classifyShader;
        private readonly int _classifyClearKernel;
        private readonly int _classifyTilesKernel;
        private readonly int _classifyPrefixKernel;
        private readonly int _classifyScatterKernel;
        private readonly int _pixelListClearKernel;
        private readonly int _pixelListCountKernel;
        private readonly int _pixelListPrefixKernel;
        private readonly int _pixelListScatterKernel;
        private static readonly int PixelBinsReadId = Shader.PropertyToID("_VgPixelBinsRead");
        // The pixel bins of the pixels that shade (LoogaVgClassify.compute VgShareShading), also for the copy pass.
        internal static readonly int ShadeBinsId = Shader.PropertyToID("_VgShadeBins");
        private static readonly int ShareId = Shader.PropertyToID("_VgShare");
        private static readonly int RasterHardwareDepthId = Shader.PropertyToID("_VgRasterHardwareDepth");
        private static readonly int ShareDepthId = Shader.PropertyToID("_VgShareDepth");
        internal static readonly int PixelListDataId = Shader.PropertyToID("_VgPixelListData");
        internal static readonly int PixelListId = Shader.PropertyToID("_VgPixelList");
        private GraphicsBuffer _pixelListData;
        private readonly Plane[] _planes = new Plane[6];
        // The bin mask of the selection kernels when the view marks no bins (one word, never written).
        private readonly GraphicsBuffer _noMask;
        private readonly GraphicsBuffer _noPageMasks;
        private readonly GraphicsBuffer _noPageMarks;
        private GraphicsBuffer _pageMarks;
        private GraphicsBuffer _pageMasks;
        private GraphicsBuffer _pageOccluders;
        private GraphicsBuffer _pageBounds;
        private GraphicsBuffer _pageRects;
        // Bound in place of the tile list and the material bins before they exist. The draw shaders declare both, so a
        // missing binding would keep the global of an earlier renderer, possibly a released buffer.
        private readonly GraphicsBuffer _noBinTiles;
        private readonly GraphicsBuffer _noMaterialBins;
        private GraphicsBuffer _shadowMask;
        private readonly Vector4[] _planeData = new Vector4[MaximumPlanes];
        private RenderTexture _hzb;
        // The pyramid holds the depth of a frame with this view projection.
        private bool _hzbValid;
        private Matrix4x4 _hzbViewProjection;

        public VgView(VgFrameBuffers frame, VgCapacity capacity, ComputeShader shader, ComputeShader rasterShader,
            ComputeShader classifyShader)
        {
            _frame = frame;
            Capacity = capacity;
            _shader = shader;
            _clearKernel = shader.FindKernel("VgClear");
            _cullKernel = shader.FindKernel("VgCullInstances");
            _cullListKernel = shader.HasKernel("VgCullInstanceList") ? shader.FindKernel("VgCullInstanceList") : -1;
            bool ranges = shader.HasKernel("VgCullRangeSlots");
            _rangeCullKernel = ranges ? shader.FindKernel("VgCullRanges") : -1;
            _prepareRangeSlotsKernel = ranges ? shader.FindKernel("VgPrepareRangeSlots") : -1;
            _rangeSlotsKernel = ranges ? shader.FindKernel("VgCullRangeSlots") : -1;
            _prepareKernel = shader.FindKernel("VgPrepareSelect");
            _selectKernel = shader.FindKernel("VgSelectClusters");
            _preparePostKernel = shader.FindKernel("VgPreparePost");
            _cullPostKernel = shader.FindKernel("VgCullPost");
            _postKernel = shader.FindKernel("VgPostClusters");
            _preparePartsKernel = shader.FindKernel("VgPrepareParts");
            _partsKernel = shader.FindKernel("VgSelectParts");
            _prepareSpansKernel = shader.FindKernel("VgPrepareSpans");
            _spansKernel = shader.FindKernel("VgSelectSpans");
            bool hierarchy = shader.HasKernel("VgSelectCandidates");
            _prepareNodesKernel = hierarchy ? shader.FindKernel("VgPrepareNodes") : -1;
            _nodesKernel = hierarchy ? shader.FindKernel("VgSelectNodes") : -1;
            _candidatesKernel = hierarchy ? shader.FindKernel("VgSelectCandidates") : -1;
            bool joint = hierarchy && shader.HasKernel("VgPrepareCandidatesViews");
            _prepareNodesViewsKernel = joint ? shader.FindKernel("VgPrepareNodesViews") : -1;
            _nodesViewsKernel = joint ? shader.FindKernel("VgSelectNodesViews") : -1;
            _prepareCandidatesViewsKernel = joint ? shader.FindKernel("VgPrepareCandidatesViews") : -1;
            _finishKernel = shader.FindKernel("VgFinish");
            _maskedBinCountKernel = shader.FindKernel("VgMaskedBinCount");
            _maskedBinPrefixKernel = shader.FindKernel("VgMaskedBinPrefix");
            _maskedBinScatterKernel = shader.FindKernel("VgMaskedBinScatter");
            _waveAppend = new LocalKeyword(shader, "VG_WAVE_APPEND");
            _hzbFromDepthKernel = shader.FindKernel("VgBuildHzbFromDepth");
            _hzbMipKernel = shader.FindKernel("VgBuildHzbMip");
            // Missing while a shader import and the script reload disagree: the brick shadow casters then draw unindexed.
            _brickIndexedArgsKernel = shader.HasKernel("VgBrickIndexedArgs") ? shader.FindKernel("VgBrickIndexedArgs") : -1;
            _expandBrickGroupsKernel = shader.HasKernel("VgExpandBrickGroups") ? shader.FindKernel("VgExpandBrickGroups") : -1;
            _rasterShader = rasterShader;
            if (rasterShader != null)
            {
                _rasterClearKernel = rasterShader.FindKernel("VgRasterClear");
                _rasterKernel = rasterShader.FindKernel("VgRasterClusters");
                _rasterAlphaKernel = rasterShader.FindKernel("VgRasterAlphaClusters");
                _windRasterKernel = rasterShader.FindKernel("VgRasterWindClusters");
                _windRasterArgsKernel = rasterShader.FindKernel("VgRasterWindArgs");
                _brickKernel = rasterShader.FindKernel("VgRasterBricks");
                _largeArgsKernel = rasterShader.FindKernel("VgBrickLargeArgs");
                _largeBrickKernel = rasterShader.FindKernel("VgRasterLargeBricks");
                _binStartKernel = rasterShader.FindKernel("VgRasterBinStart");
                _binCountKernel = rasterShader.FindKernel("VgRasterBinCount");
                _binPrefixKernel = rasterShader.FindKernel("VgRasterBinPrefix");
                _binScatterKernel = rasterShader.FindKernel("VgRasterBinScatter");
                _rasterBins = new GraphicsBuffer(GraphicsBuffer.Target.IndirectArguments | GraphicsBuffer.Target.Raw,
                    2 * RasterSetWords, 4) { name = "Looga VG Raster Bins" };
                _rasterBinArgs = new GraphicsBuffer(GraphicsBuffer.Target.IndirectArguments | GraphicsBuffer.Target.Raw,
                    8, 4) { name = "Looga VG Raster Bin Dispatch" };
                _rasterBinEntries = new GraphicsBuffer(GraphicsBuffer.Target.Raw, 1, 4)
                {
                    name = "Looga VG Raster Bin Entries"
                };
            }
            _classifyShader = classifyShader;
            if (classifyShader != null)
            {
                _classifyClearKernel = classifyShader.FindKernel("VgClassifyClear");
                _classifyTilesKernel = classifyShader.FindKernel("VgClassifyTiles");
                _classifyPrefixKernel = classifyShader.FindKernel("VgClassifyPrefix");
                _classifyScatterKernel = classifyShader.FindKernel("VgClassifyScatter");
                _pixelListClearKernel = classifyShader.FindKernel("VgPixelListClear");
                _pixelListCountKernel = classifyShader.FindKernel("VgPixelListCount");
                _pixelListPrefixKernel = classifyShader.FindKernel("VgPixelListPrefix");
                _pixelListScatterKernel = classifyShader.FindKernel("VgPixelListScatter");
                _shareKernel = classifyShader.FindKernel("VgShareShading");
            }
            BinData = new GraphicsBuffer(GraphicsBuffer.Target.Raw, BinDataWords, 4) { name = "Looga VG Bin Data" };
            BinArguments = new GraphicsBuffer(GraphicsBuffer.Target.IndirectArguments | GraphicsBuffer.Target.Raw,
                VgScene.MaximumMaterialBins * 4, 4) { name = "Looga VG Bin Arguments" };
            BinDispatch = new GraphicsBuffer(GraphicsBuffer.Target.IndirectArguments | GraphicsBuffer.Target.Raw,
                VgScene.MaximumMaterialBins * 3, 4) { name = "Looga VG Bin Dispatch" };
            // Zero, as the draw arguments: a dispatch of an unwritten record must dispatch nothing.
            BinDispatch.SetData(new uint[BinDispatch.count]);
            _noMask = new GraphicsBuffer(GraphicsBuffer.Target.Raw, 1, 4) { name = "Looga VG No Shadow Mask" };
            _noPageMasks = new GraphicsBuffer(GraphicsBuffer.Target.Structured, 1, 4) { name = "Looga VG No Page Masks" };
            _noPageMarks = new GraphicsBuffer(GraphicsBuffer.Target.Structured, 1, 4) { name = "Looga VG No Page Marks" };
            _noBinTiles = new GraphicsBuffer(GraphicsBuffer.Target.Raw, 1, 4) { name = "Looga VG No Bin Tiles" };
            _noMaterialBins = new GraphicsBuffer(GraphicsBuffer.Target.Structured, 1, 4)
            {
                name = "Looga VG No Material Bins"
            };
            DrawArguments = new GraphicsBuffer(GraphicsBuffer.Target.IndirectArguments | GraphicsBuffer.Target.Raw,
                (ArgumentLists + 2) * 4, 4) { name = "Looga VG Draw Arguments" };
            // Zero arguments until the first selection writes them: a new D3D12 buffer is not cleared, and an indirect
            // draw of an unwritten record can draw garbage counts (a GPU device removal).
            DrawArguments.SetData(new uint[DrawArguments.count]);
            // The masked raster bins: zero, as the draw arguments (a draw of an unwritten record must draw nothing).
            _maskedBinData = new GraphicsBuffer(GraphicsBuffer.Target.Raw, MaskedBinRecords * 4, 4)
            {
                name = "Looga VG Masked Bin Data"
            };
            _maskedBinData.SetData(new uint[_maskedBinData.count]);
            _maskedBinArguments = new GraphicsBuffer(GraphicsBuffer.Target.IndirectArguments | GraphicsBuffer.Target.Raw,
                MaskedBinRecords * 4, 4) { name = "Looga VG Masked Bin Arguments" };
            _maskedBinArguments.SetData(new uint[_maskedBinArguments.count]);
            _maskedBinDispatch = new GraphicsBuffer(GraphicsBuffer.Target.IndirectArguments | GraphicsBuffer.Target.Raw,
                MaskedBins * 4, 4) { name = "Looga VG Masked Bin Dispatch" };
            _maskedBinDispatch.SetData(new uint[_maskedBinDispatch.count]);
            _maskedBinFlags = new GraphicsBuffer(GraphicsBuffer.Target.Structured, _maskedBinWords.Length, 4)
            {
                name = "Looga VG Masked Bin Flags"
            };
            _maskedBinFlags.SetData(_maskedBinWords);
            SelectArguments = new GraphicsBuffer(GraphicsBuffer.Target.IndirectArguments | GraphicsBuffer.Target.Raw,
                SelectArgumentWords, 4) { name = "Looga VG Select Arguments" };
            // Zero dispatches until a prepare kernel writes them: a new buffer has undefined contents.
            SelectArguments.SetData(new uint[SelectArgumentWords]);
            Statistics = new GraphicsBuffer(GraphicsBuffer.Target.Raw, StatisticsWords, 4)
            {
                name = "Looga VG Statistics"
            };
            // A new Direct3D 12 buffer is not zero: a readback before the first reset must read no counts.
            Statistics.SetData(new uint[StatisticsWords]);
        }

        /// <summary>The capacities that the readbacks of the view update.</summary>
        public VgCapacity Capacity { get; }

        /// <summary>The largest capacity of the visible cluster lists in the last main pass of the view.</summary>
        public int ListCapacity { get; private set; }

        /// <summary>The capacity of each list in the last main pass of the view (index = list number).</summary>
        public ReadOnlySpan<int> ListCapacities => _listCapacities;

        // The capacities and the shader layout of the lists in the last main pass (the frame buffers are shared).
        private readonly int[] _listCapacities = new int[VgFrameBuffers.MaximumLists];
        private readonly Vector4[] _listRanges = new Vector4[VgFrameBuffers.ListRangeVectors];

        /// <summary>The capacity of the deferred cluster list in the last main pass of the view.</summary>
        public int DeferredCapacity { get; private set; }

        /// <summary>The capacity of each brick list in the last main pass of the view (0 without bricks).</summary>
        public int BrickCapacity { get; private set; }

        /// <summary>The capacity of the part instance list in the last main pass of the view.</summary>
        public int PartInstanceCapacity { get; private set; }

        // The jittered inverse view projection and the size of the last raster: the readers of a brick pixel find its
        // voxel again from the pixel ray and the depth (VgBrickPixelVoxel, LoogaVgData.hlsl).
        private Matrix4x4 _rasterInverseViewProjection = Matrix4x4.identity;
        private Vector4 _rasterSize;

        /// <summary>The visible cluster lists. The views of a renderer share them: valid only during the view's frame.</summary>
        public GraphicsBuffer Visible => _frame.Visible;

        /// <summary>The bytes of the GPU resources of this view only (without the shared frame buffers).</summary>
        public long GpuBytes
        {
            get
            {
                long bytes = (long)(DrawArguments.count + SelectArguments.count + Statistics.count + BinData.count +
                    BinArguments.count) * 4;
                if (_hzb == null) return bytes;

                for (int mip = 0; mip < _hzb.mipmapCount; mip++)
                {
                    bytes += (long)Math.Max(1, _hzb.width >> mip) * Math.Max(1, _hzb.height >> mip) * 4;
                }
                return bytes;
            }
        }

        public GraphicsBuffer DrawArguments { get; }
        public GraphicsBuffer SelectArguments { get; }
        public GraphicsBuffer Statistics { get; }

        /// <summary>The tile count, first tile and cursor of each material bin, and the tile overflow count.</summary>
        public GraphicsBuffer BinData { get; }

        /// <summary>The resolve draw arguments of each material bin (4 words: 6 vertices per tile, tiles, 0, 0).</summary>
        public GraphicsBuffer BinArguments { get; }

        /// <summary>The compute shading dispatch of each material bin (3 words: one group per tile, 1, 1).</summary>
        public GraphicsBuffer BinDispatch { get; }

        /// <summary>The last render (Time.renderedFrameCount) of the view, for the release of unused views.</summary>
        public int LastFrame { get; set; }

        /// <summary>The Time.renderedFrameCount of the render of this view before the one of <see cref="LastFrame"/>.</summary>
        public int PreviousFrame { get; set; }

        /// <summary>True after <see cref="Dispose"/>. A readback that completes later must not use the view.</summary>
        public bool IsDisposed { get; private set; }

        /// <summary>
        /// One asynchronous readback of the statistics (VgCameraRenderer.RequestStatistics): the capacities and the fill of
        /// the frame that it reads.
        /// </summary>
        public sealed class StatisticsRequest
        {
            public readonly int[] ListCapacities = new int[VgFrameBuffers.MaximumLists];
            public int DeferredCapacity;
            public int BrickCapacity;
            public int PartInstanceCapacity;
            public int HierarchyNodeCapacity;
            public int HierarchyCandidateCapacity;
            public bool RedrawOnOverflow;
            // A camera view: the readback also holds the peaks of the frames since the last readback, and the capacity grows to them.
            public bool UsesPeaks;
            public int ShadowLevel;
            public bool HasShadowPages;
            public LoogaSoft.Shadows.LoogaShadowPageMask ShadowPages;
            public Action<AsyncGPUReadbackRequest> OnComplete;
        }

        // A camera view has one statistics request at a time. Each fill of a cached shadow level has its own: the result of a
        // fill stays, so a fill that nobody checks could lose casters until the next redraw.
        public int StatisticsRequests;
        public bool StatisticsPending => StatisticsRequests > 0;
        public readonly System.Collections.Generic.Stack<StatisticsRequest> FreeRequests = new();
        public bool TilesPending;

        /// <summary>
        /// True when the view's draws stay after its frame (a fill view of a cached shadow level). When such a frame
        /// overflows its lists and the lists grow, the cached shadows draw again.
        /// </summary>
        public bool RedrawOnOverflow;

        /// <summary>The cached shadow level that the view fills (with <see cref="RedrawOnOverflow"/>), or -1 for all.</summary>
        public int ShadowLevel = -1;

        /// <summary>
        /// True when the view fills the pages of <see cref="ShadowPages"/> (a GPU-owned page table). An overflow then
        /// fills only those pages again, not the whole level.
        /// </summary>
        public bool HasShadowPages;

        /// <summary>The pages to fill of the view's frame (with <see cref="HasShadowPages"/>).</summary>
        public LoogaSoft.Shadows.LoogaShadowPageMask ShadowPages;
        public Action<AsyncGPUReadbackRequest> OnTiles;

        /// <summary>The statistics of the last completed readback.</summary>
        public VgViewStatistics LastStatistics;
        public bool HasLastStatistics;

        /// <summary>The byte offset of the draw arguments of a list (0 to 11).</summary>
        public static int ListArgumentsOffset(int list)
        {
            return list * 16;
        }

        /// <summary>The byte offset of the brick raster dispatch of a pass (0 main, 1 post) in the select arguments.</summary>
        public static int BrickDispatchOffset(int pass)
        {
            return 60 + pass * 12;
        }

        /// <summary>The byte offset of the merge draw arguments of a pass (0 main, 1 post).</summary>
        public static int MergeArgumentsOffset(int pass)
        {
            return ArgumentLists * 16 + pass * 16;
        }

        /// <summary>
        /// Records the main pass: the instance cull and the cluster selection against the pyramid of the previous
        /// frame. Hidden instances and clusters wait for <see cref="RecordPost"/>. Benchmarks can record only some
        /// kernels (<paramref name="steps"/>).
        /// </summary>
        public void RecordMain(CommandBuffer cmd, VgScene scene, in VgViewParameters view,
            VgStandaloneSteps steps = VgStandaloneSteps.MainSelection)
        {
            bool select = RecordMainStart(cmd, scene, view, steps);
            if (select && (steps & VgStandaloneSteps.ClusterSelect) != 0)
            {
                RecordSelect(cmd, scene, 0);
                RecordParts(cmd, scene);
            }
            RecordMainEnd(cmd, scene, steps);
        }

        // The main pass up to the cluster selection: the list capacities, the view parameters, the clear and the instance
        // cull. True when the pass has instances or ranges to select from.
        private bool RecordMainStart(CommandBuffer cmd, VgScene scene, in VgViewParameters view, VgStandaloneSteps steps)
        {
            PrepareMain(cmd, scene, view);
            _deformPass = -1;
            if ((steps & VgStandaloneSteps.SelectionClear) != 0)
            {
                Dispatch(cmd, _clearKernel, scene, 1);
            }
            if (!HasInstances(scene)) return false;

            if ((steps & VgStandaloneSteps.InstanceCull) != 0)
            {
                for (int step = 0; step < CullSteps; step++) RecordCullStep(cmd, scene, view, step);
            }
            if ((steps & VgStandaloneSteps.SelectPrepare) != 0)
            {
                Dispatch(cmd, _prepareKernel, scene, 1);
            }
            return true;
        }

        private bool UsesRanges(VgScene scene)
        {
            return _rangeSlotsKernel >= 0 && scene.RangeHighWater > 0;
        }

        // True when a pass has instances or ranges to select from.
        private bool HasInstances(VgScene scene)
        {
            return scene.InstanceHighWater > 0 || UsesRanges(scene);
        }

        // The list capacities and the view parameters of the main pass.
        private void PrepareMain(CommandBuffer cmd, VgScene scene, in VgViewParameters view)
        {
            // Set again by the selection finish: a selection without it draws its masked list whole.
            MaskedBinPass = false;
            _frame.EnsureInstances(scene.VisibleInstanceCapacity, scene.VisibleRangeCapacity,
                view.Occlusion || !view.ShadowView);
            if (view.ListCapacities != null && VgFrameBuffers.PerListCapacities)
            {
                _frame.EnsureLists(view.ListCapacities.Lists, view.DeferredCapacity, view.BrickCapacity,
                    scene.MaskedBinCount > 0, scene.BrickMeshCount > 0);
            }
            else
            {
                _frame.EnsureLists(view.ListCapacities?.List ?? view.ListCapacity, view.DeferredCapacity,
                    view.BrickCapacity, scene.MaskedBinCount > 0,
                    scene.BrickMeshCount > 0);
            }
            ListCapacity = _frame.ListCapacity;
            for (int list = 0; list < _listCapacities.Length; list++)
            {
                _listCapacities[list] = _frame.GetListCapacity(list);
            }
            _frame.GetListRanges(_listRanges);
            BrickCapacity = _frame.BrickCapacity;
            // At least one triangle list capacity: the readback grows the part list from the counts of a frame.
            _frame.EnsurePartInstances(scene.AssemblyMeshCount > 0 ?
                Math.Max(view.PartInstanceCapacity, _frame.ListCapacity) : 1);
            PartInstanceCapacity = _frame.PartInstanceCapacity;
            SetViewParameters(cmd, scene, view);
        }

        // The steps of the instance cull: the instances, the ranges and chunks, their dispatch, their slots.
        private const int CullSteps = 4;

        private void RecordCullStep(CommandBuffer cmd, VgScene scene, in VgViewParameters view, int step)
        {
            // A dynamic wind view takes only the wind instances of the dynamic set and those leaving it: it culls their short
            // list (VgScene.WindCandidates), not all instances.
            GraphicsBuffer candidates = view.ShadowView && view.WindCasters == VgWindCasters.Only && _cullListKernel >= 0 &&
                VgCameraRenderer.WindInstanceList ? scene.WindCandidates : null;
            // The range cull takes the chunks of near instances too (VgScene.Chunks.cs).
            bool chunked = candidates == null && VgCameraRenderer.InstanceChunks && _rangeSlotsKernel >= 0 &&
                scene.ChunkRecords != null;
            if (step == 0)
            {
                if (scene.InstanceHighWater <= 0 || chunked) return;

                if (candidates == null)
                {
                    Dispatch(cmd, _cullKernel, scene, (scene.InstanceHighWater + 63) / 64);
                    return;
                }
                int count = scene.WindCandidateCount;
                if (count <= 0) return;

                BindKernel(cmd, _cullListKernel, scene);
                cmd.SetComputeBufferParam(_shader, _cullListKernel, InstanceListId, candidates);
                cmd.SetComputeIntParam(_shader, InstanceListCountId, count);
                cmd.DispatchCompute(_shader, _cullListKernel, (count + 63) / 64, 1, 1);
                return;
            }
            int chunks = chunked && scene.InstanceHighWater > 0 ? scene.ChunkHighWater : 0;
            if (UsesRanges(scene) || chunks > 0)
            {
                RecordRangeCullStep(cmd, scene, chunks, step - 1);
            }
        }

        // The end of the main pass after the cluster selection: the finish and the masked raster bins.
        private void RecordMainEnd(CommandBuffer cmd, VgScene scene, VgStandaloneSteps steps)
        {
            if ((steps & VgStandaloneSteps.SelectionFinish) == 0) return;

            RecordFinish(cmd, scene);
            FindMaskedBinPass(scene);
            RecordMaskedBins(cmd, scene, 0);
        }

        // The finish of the lists of a pass, and the start of its masked raster bins (LoogaVgCull.compute VgFinish).
        private void RecordFinish(CommandBuffer cmd, VgScene scene)
        {
            BindMaskedBinKernel(cmd, _finishKernel, scene);
            cmd.DispatchCompute(_shader, _finishKernel, 1, 1, 1);
        }

        private void FindMaskedBinPass(VgScene scene)
        {
            MaskedBinPass = scene.MaskedBinCount > 0;
            _materialBinned = MaskedBinPass && UseMaskedRasterBins && FindMaskedBins(scene);
        }

        // The compute parameters of a view for the selection kernels. The kernels share one compute shader, so a view sets
        // them again before its dispatches when another view recorded dispatches in between (VgView.Joint.cs).
        private void SetViewParameters(CommandBuffer cmd, VgScene scene, in VgViewParameters view)
        {
            _rasterInverseViewProjection = view.RasterViewProjection.inverse;
            _rasterSize = new Vector4(view.Width, view.Height, 0f, 0f);
            SetInts(cmd, _shader, MaskedListsId, _frame.MaskedList(0), _frame.MaskedList(1));
            SetInts(cmd, _shader, BrickListsId, _frame.BrickList(0), _frame.BrickList(1));
            DeferredCapacity = _frame.DeferredCapacity;
            EnsureHzb(view);
            int planeCount = SetPlanes(view);
            cmd.SetComputeIntParam(_shader, InstanceCountId, scene.InstanceHighWater);
            bool ranges = _rangeSlotsKernel >= 0 && scene.RangeHighWater > 0;
            cmd.SetComputeIntParam(_shader, RangeCountId, ranges ? scene.RangeHighWater : 0);
            cmd.SetComputeIntParam(_shader, RangeListCapacityId, scene.VisibleRangeCapacity);
            // The cull compares it with the stride that it reads (a shader import before the script reload).
            cmd.SetComputeIntParam(_shader, MeshEntryWordsId, VgScene.MeshEntryWords);
            SetListLayout(cmd, _shader);
            cmd.SetComputeIntParam(_shader, MaxDeferredId, DeferredCapacity);
            cmd.SetComputeVectorArrayParam(_shader, PlanesId, _planeData);
            cmd.SetComputeIntParam(_shader, PlaneCountId, planeCount);
            cmd.SetComputeIntParam(_shader, ShadowViewId, view.ShadowView ? 1 : 0);
            cmd.SetComputeIntParam(_shader, WindCastersId, view.ShadowView ? (int)view.WindCasters : 0);
            _shadowMask = view.ShadowMask;
            SetInts(cmd, _shader, ShadowMarkParametersId, view.ShadowMaskWord, view.ShadowBins,
                view.ShadowMask != null ? 1 : 0, 0);
            cmd.SetComputeVectorParam(_shader, ShadowMarkTileId, view.ShadowMarkTile);
            bool pages = view.PageMasks != null && view.PageRects != null;
            _pageMasks = pages ? view.PageMasks : null;
            _pageRects = pages ? view.PageRects : null;
            SetInts(cmd, _shader, PageMaskParametersId, PageMaskMode(view), view.PageMaskWord, view.PageMaskFirst.x,
                view.PageMaskFirst.y);
            SetInts(cmd, _shader, PageMaskWindowId, PageMaskWindowPages(view), Mathf.Max(view.PageMaskLevel, 0));
            cmd.SetComputeVectorParam(_shader, PageMaskRowXId, view.PageMaskRowX);
            cmd.SetComputeVectorParam(_shader, PageMaskRowYId, view.PageMaskRowY);
            _pageMarks = pages ? view.PageMarks : null;
            bool occluders = _pageMarks != null && view.PageOccluders != null && view.PageBounds != null;
            _pageOccluders = occluders ? view.PageOccluders : null;
            _pageBounds = occluders ? view.PageBounds : null;
            cmd.SetComputeIntParam(_shader, PageOcclusionId, !occluders ? 0 : SystemInfo.usesReversedZBuffer ? 1 : 2);
            cmd.SetComputeVectorParam(_shader, PageMaskRowZId, view.PageMaskRowZ);
            cmd.SetComputeFloatParam(_shader, PageMarkMarginId, view.PageMarkMargin);
            cmd.SetComputeVectorParam(_shader, LodCameraId, new Vector4(view.LodPosition.x, view.LodPosition.y,
                view.LodPosition.z, view.PixelsPerUnit));
            cmd.SetComputeIntParam(_shader, OrthographicId, view.Orthographic ? 1 : 0);
            cmd.SetComputeFloatParam(_shader, ErrorPixelsId, view.ErrorPixels);
            cmd.SetComputeFloatParam(_shader, TriangleErrorPixelsId, view.TriangleErrorPixels);
            cmd.SetComputeFloatParam(_shader, WindBrickErrorPixelsId, view.WindBrickErrorPixels);
            cmd.SetComputeFloatParam(_shader, CoarseCasterPixelsId, view.ShadowView ? view.CoarseCasterPixels : 0f);
            cmd.SetComputeFloatParam(_shader, SoftwarePixelsId, view.SoftwarePixels);
            _waveAppendEnabled = view.SoftwarePixels <= 0f;
            cmd.SetKeyword(_shader, _waveAppend, _waveAppendEnabled);
            cmd.SetComputeFloatParam(_shader, SoftwareTriangleAreaId, view.SoftwareTriangleArea);
            cmd.SetComputeFloatParam(_shader, SoftwareEdgePixelsId, view.SoftwareEdgePixels);
            cmd.SetComputeMatrixParam(_shader, CameraViewProjId, view.CameraViewProjection);
            cmd.SetComputeVectorParam(_shader, ScreenSizeId, new Vector4(view.Width, view.Height, 0f, 0f));
            SetPhase(cmd, 0, view.Occlusion && _hzbValid);
        }

        /// <summary>
        /// Builds this frame's pyramid from the depth after the main pass. The post pass and the next frame's main
        /// pass test against it.
        /// </summary>
        public void RecordHzb(CommandBuffer cmd, RenderTargetIdentifier depth, in VgViewParameters view)
        {
            if (!view.Occlusion)
            {
                _hzbValid = false;
                return;
            }

            int width = _hzb.width;
            int height = _hzb.height;
            cmd.SetComputeTextureParam(_shader, _hzbFromDepthKernel, DepthSourceId, depth);
            cmd.SetComputeTextureParam(_shader, _hzbFromDepthKernel, HzbTargetId, _hzb, 0);
            SetHzbSizes(cmd, view.Width, view.Height, width, height);
            cmd.DispatchCompute(_shader, _hzbFromDepthKernel, (width + 7) / 8, (height + 7) / 8, 1);
            for (int mip = 1; mip < _hzb.mipmapCount; mip++)
            {
                int sourceWidth = Math.Max(1, width >> (mip - 1));
                int sourceHeight = Math.Max(1, height >> (mip - 1));
                int targetWidth = Math.Max(1, width >> mip);
                int targetHeight = Math.Max(1, height >> mip);
                cmd.SetComputeTextureParam(_shader, _hzbMipKernel, HzbSourceId, _hzb, mip - 1);
                cmd.SetComputeTextureParam(_shader, _hzbMipKernel, HzbTargetId, _hzb, mip);
                SetHzbSizes(cmd, sourceWidth, sourceHeight, targetWidth, targetHeight);
                cmd.DispatchCompute(_shader, _hzbMipKernel, (targetWidth + 7) / 8, (targetHeight + 7) / 8, 1);
            }
            _hzbValid = true;
            _hzbViewProjection = view.CameraViewProjection;
        }

        /// <summary>Records the post pass: the post instances and the deferred clusters against this frame's pyramid.</summary>
        public void RecordPost(CommandBuffer cmd, VgScene scene, in VgViewParameters view)
        {
            if (!view.Occlusion) return;

            SetPhase(cmd, 1, true);
            // Another view can record between the main pass and the post pass of this view.
            cmd.SetKeyword(_shader, _waveAppend, _waveAppendEnabled);
            Dispatch(cmd, _preparePostKernel, scene, 1);
            RecordPostCull(cmd, scene);
            RecordSelect(cmd, scene, 24);
            BindKernel(cmd, _postKernel, scene);
            cmd.DispatchCompute(_shader, _postKernel, SelectArguments, 36);
            RecordParts(cmd, scene);
            RecordFinish(cmd, scene);
            RecordMaskedBins(cmd, scene, 1);
        }

        /// <summary>
        /// True when the last main pass sorted its masked list into masked raster bins (as Nanite's raster bins): by size
        /// region, and by masked material bin when <see cref="MaskedMaterialBinned"/>. Each masked draw then takes only
        /// the clusters of its record (<see cref="MaskedDrawArguments"/>).
        /// </summary>
        public bool MaskedBinPass { get; private set; }

        /// <summary>True when the masked raster bins of the last main pass also sort by masked material bin.</summary>
        public bool MaskedMaterialBinned => _materialBinned;

        private bool _materialBinned;

        /// <summary>The masked raster bin records (count, first, cursor, kept). For the tests.</summary>
        internal GraphicsBuffer MaskedBinData => _maskedBinData;

        /// <summary>The record of a pass, size region and masked rank in the masked raster bins.</summary>
        internal static int MaskedBinRecord(int pass, int region, int rank)
        {
            return (pass * MaskedBins + region) * MaximumMaskedRasterBins + rank;
        }

        // The masked bins of the scene (VgScene.IsMaskedBin) into the flag buffer. False when the scene has none or more
        // than the raster bins take.
        private bool FindMaskedBins(VgScene scene)
        {
            Array.Clear(_maskedBinWords, 0, _maskedBinWords.Length);
            int count = 0;
            for (int bin = 0; bin < scene.MaterialBinSlots && bin < VgScene.MaximumMaterialBins; bin++)
            {
                if (!scene.IsMaskedBin(bin)) continue;

                _maskedBinWords[bin >> 5] |= 1u << (bin & 31);
                count++;
            }
            _maskedBinCount = count;
            if (count == 0 || count > MaximumMaskedRasterBins) return false;

            if (!_maskedBinFlagsUploaded || !_maskedBinWords.AsSpan().SequenceEqual(_uploadedMaskedBinWords))
            {
                _maskedBinFlags.SetData(_maskedBinWords);
                Array.Copy(_maskedBinWords, _uploadedMaskedBinWords, _maskedBinWords.Length);
                _maskedBinFlagsUploaded = true;
            }
            return true;
        }

        // The masked raster bins of a pass (LoogaVgCull.compute VgMaskedBin*, after VgFinish): count, prefix sum and scatter of
        // the masked list entries by size region and masked material bin (size region only without material bins). The
        // post pass takes the bins of the main pass.
        private void RecordMaskedBins(CommandBuffer cmd, VgScene scene, int phase)
        {
            for (int step = 0; step < MaskedBinSteps; step++) RecordMaskedBinStep(cmd, scene, step);
        }

        // The steps of the masked bins: count, prefix sum, scatter.
        private const int MaskedBinSteps = 3;

        private void RecordMaskedBinStep(CommandBuffer cmd, VgScene scene, int step)
        {
            if (!MaskedBinPass) return;

            _frame.EnsureMaskedBinEntries();
            cmd.SetComputeIntParam(_shader, MaskedBinCountId, _materialBinned ? _maskedBinCount : 0);
            cmd.SetComputeIntParam(_shader, MaskedBinCapacityId, _frame.MaskedBinCapacity);
            int kernel = step switch
            {
                0 => _maskedBinCountKernel,
                1 => _maskedBinPrefixKernel,
                _ => _maskedBinScatterKernel
            };
            BindMaskedBinKernel(cmd, kernel, scene);
            // The count and the scatter have one group for each 64 clusters of the masked list.
            if (step != 1) cmd.DispatchCompute(_shader, kernel, _maskedBinDispatch, 0);
            else cmd.DispatchCompute(_shader, kernel, 1, 1, 1);
        }

        // The selection buffers and the masked bin buffers of a masked bin kernel. The count and scatter kernels read
        // their dispatch through a read-only binding (it is also their dispatch arguments).
        private void BindMaskedBinKernel(CommandBuffer cmd, int kernel, VgScene scene)
        {
            BindKernel(cmd, kernel, scene);
            cmd.SetComputeBufferParam(_shader, kernel, MaskedBinDataId, _maskedBinData);
            cmd.SetComputeBufferParam(_shader, kernel, MaskedBinArgumentsId, _maskedBinArguments);
            if (_frame.MaskedBinEntries != null)
            {
                cmd.SetComputeBufferParam(_shader, kernel, MaskedBinEntriesId, _frame.MaskedBinEntries);
            }
            cmd.SetComputeBufferParam(_shader, kernel, MaskedBinDispatchId, _maskedBinDispatch);
            cmd.SetComputeBufferParam(_shader, kernel, MaskedBinDispatchReadId, _maskedBinDispatch);
            cmd.SetComputeBufferParam(_shader, kernel, MaskedBinFlagsId, _maskedBinFlags);
        }

        // The rank of a material bin among the masked bins of the last main pass, or -1 when the pass did not sort that
        // bin by material.
        private int MaskedRank(int bin)
        {
            if (!_materialBinned || bin < 0 || bin >= VgScene.MaximumMaterialBins) return -1;
            int word = bin >> 5;
            uint bit = 1u << (bin & 31);
            if ((_maskedBinWords[word] & bit) == 0u) return -1;

            int rank = Unity.Mathematics.math.countbits(_maskedBinWords[word] & (bit - 1u));
            for (int earlier = 0; earlier < word; earlier++)
            {
                rank += Unity.Mathematics.math.countbits(_maskedBinWords[earlier]);
            }
            return rank;
        }

        /// <summary>
        /// The draw arguments of the masked draw of a material bin and size region of a pass, and its masked bin
        /// properties (LoogaVgVisibility.hlsl VgLoadMaskedCornerWS): the record of the region and bin (with material
        /// bins only the clusters with triangles of the bin, else every cluster of the region). Without a bin pass, or
        /// for a bin that the pass did not sort, region 0 draws the whole masked list with the largest size region and
        /// the other regions draw nothing (null). The caller sets the list.
        /// </summary>
        internal GraphicsBuffer MaskedDrawArguments(MaterialPropertyBlock properties, int pass, int region, int bin,
            out int offset)
        {
            properties.SetBuffer(MaskedBinDataId, _maskedBinData);
            properties.SetBuffer(MaskedBinEntriesId, _frame.MaskedBinEntries ?? _noMask);
            int rank = !MaskedBinPass ? -1 : _materialBinned ? MaskedRank(bin) : 0;
            if (rank < 0)
            {
                offset = ListArgumentsOffset(_frame.MaskedList(pass));
                if (region != 0) return null;

                properties.SetInt(MaskedBinnedId, 0);
                properties.SetInt(MaskedBinRecordId, 0);
                return DrawArguments;
            }
            int record = MaskedBinRecord(pass, region, rank);
            properties.SetInt(MaskedBinnedId, 1);
            properties.SetInt(MaskedBinRecordId, record);
            offset = record * 16;
            return _maskedBinArguments;
        }

        // The assembly part pass of the current selection pass: the clusters of the part instances that the cluster
        // selection added (LoogaVgCull.compute VgSelectParts).
        // The cluster selection of the instances of a pass: the hierarchy traversal while a resident mesh has a cluster
        // hierarchy, else the scan (dispatch at selectOffset in the select arguments); then the spans of the long scans.
        private void RecordSelect(CommandBuffer cmd, VgScene scene, int selectOffset)
        {
            int levels = scene.HierarchyLevels;
            bool hierarchy = levels > 0 && _candidatesKernel >= 0;
            // With the hierarchy, only the instances of meshes without a hierarchy list spans.
            bool spans = !hierarchy || scene.ScanMeshCount > 0;
            if (spans)
            {
                cmd.SetBufferData(Spans, ZeroWord, 0, 0, 1);
            }
            if (hierarchy)
            {
                RecordHierarchy(cmd, scene, levels);
                if (!spans) return;
            }
            else
            {
                BindKernel(cmd, _selectKernel, scene);
                cmd.DispatchCompute(_shader, _selectKernel, SelectArguments, (uint)selectOffset);
            }
            Dispatch(cmd, _prepareSpansKernel, scene, 1);
            BindKernel(cmd, _spansKernel, scene);
            cmd.DispatchCompute(_shader, _spansKernel, SelectArguments, (uint)SpanDispatchOffset);
        }

        // The cluster hierarchy traversal of the instances of a pass (as Unreal Nanite, but one dispatch for each three node
        // levels; each writes the arguments of the next one and of the candidates), then the candidate clusters. The
        // instances of meshes without a hierarchy list the spans of their scan in level 0. The kernels are bound once: only
        // the level and its argument buffers change between the levels.
        private void RecordHierarchy(CommandBuffer cmd, VgScene scene, int levels)
        {
            EnsureHierarchyLists();
            cmd.SetComputeIntParam(_shader, NodeCapacityId, _nodeCapacity);
            cmd.SetComputeIntParam(_shader, CandidateCapacityId, _candidateCapacity);
            BindHierarchyKernel(cmd, _prepareNodesKernel, scene);
            cmd.SetComputeBufferParam(_shader, _prepareNodesKernel, LevelArgsEvenId, _levelArguments[0]);
            cmd.SetComputeBufferParam(_shader, _prepareNodesKernel, LevelArgsOddId, _levelArguments[1]);
            cmd.DispatchCompute(_shader, _prepareNodesKernel, 1, 1, 1);
            BindHierarchyKernel(cmd, _nodesKernel, scene);
            // Each dispatch visits GroupLevels node levels.
            for (int level = 0; level * GroupLevels < levels; level++)
            {
                GraphicsBuffer current = _levelArguments[level & 1];
                cmd.SetComputeIntParam(_shader, HierarchyLevelId, level);
                cmd.SetComputeBufferParam(_shader, _nodesKernel, LevelArgsReadId, current);
                cmd.SetComputeBufferParam(_shader, _nodesKernel, LevelArgsNextId, _levelArguments[(level + 1) & 1]);
                cmd.DispatchCompute(_shader, _nodesKernel, current, (uint)(level * LevelSlotWords * 4));
            }
            BindHierarchyKernel(cmd, _candidatesKernel, scene);
            SetCandidateRegion(cmd, 0, 0, false);
            cmd.SetComputeBufferParam(_shader, _candidatesKernel, CandidatesReadId, _candidates);
            cmd.DispatchCompute(_shader, _candidatesKernel, SelectArguments, (uint)CandidateDispatchOffset);
        }

        private void BindHierarchyKernel(CommandBuffer cmd, int kernel, VgScene scene)
        {
            BindKernel(cmd, kernel, scene);
            cmd.SetComputeBufferParam(_shader, kernel, NodesId, _nodes);
            cmd.SetComputeBufferParam(_shader, kernel, CandidatesId, _candidates);
        }

        // The node and candidate lists at their capacities (two words for each entry after the header), and the level
        // arguments.
        private void EnsureHierarchyLists()
        {
            if (_levelArguments == null)
            {
                _levelArguments = new GraphicsBuffer[2];
                for (int index = 0; index < 2; index++)
                {
                    _levelArguments[index] = new GraphicsBuffer(
                        GraphicsBuffer.Target.IndirectArguments | GraphicsBuffer.Target.Raw, LevelSlots * LevelSlotWords, 4)
                    {
                        name = "Looga VG Hierarchy Level Arguments"
                    };
                    // Zero dispatches until the first pass writes them: a new buffer has undefined contents.
                    _levelArguments[index].SetData(new uint[LevelSlots * LevelSlotWords]);
                }
            }
            int nodeWords = HierarchyHeaderWords + _nodeCapacity * 2;
            if (_nodes == null || _nodes.count != nodeWords)
            {
                _nodes?.Release();
                _nodes = new GraphicsBuffer(GraphicsBuffer.Target.Raw, nodeWords, 4) { name = "Looga VG Hierarchy Nodes" };
            }
            int candidateWords = HierarchyHeaderWords + _candidateCapacity * 2;
            if (_candidates == null || _candidates.count != candidateWords)
            {
                _candidates?.Release();
                _candidates = new GraphicsBuffer(GraphicsBuffer.Target.Raw, candidateWords, 4)
                {
                    name = "Looga VG Hierarchy Candidates"
                };
            }
        }

        /// <summary>
        /// Grows the node and candidate lists of the hierarchy traversal to the needs of a frame (statistics words from
        /// <see cref="HierarchyNodesWord"/>). The lists only grow. ahead: before they are full (<see cref="VgCapacity.GrowsAhead"/>).
        /// True when a list grew.
        /// </summary>
        internal bool GrowHierarchyLists(ReadOnlySpan<uint> words, bool ahead)
        {
            if (words.Length < HierarchyNodesWord + 2) return false;

            int nodes = VgCapacity.Grow(_nodeCapacity, (int)Math.Min(words[HierarchyNodesWord], int.MaxValue),
                MaximumHierarchyEntries, ahead);
            int candidates = VgCapacity.Grow(_candidateCapacity,
                (int)Math.Min(words[HierarchyNodesWord + 1], int.MaxValue), MaximumHierarchyEntries, ahead);
            bool grew = nodes != _nodeCapacity || candidates != _candidateCapacity;
            _nodeCapacity = nodes;
            _candidateCapacity = candidates;
            return grew;
        }

        /// <summary>
        /// Makes the hierarchy lists smaller after <see cref="HierarchyShrinkReadbacks"/> readbacks whose largest need was at
        /// most a quarter of them (a spike of a world load). Call after <see cref="GrowHierarchyLists"/> with the same words,
        /// only for shadow views: their fills draw again after an overflow, a camera view would lose clusters.
        /// </summary>
        internal void ShrinkHierarchyLists(ReadOnlySpan<uint> words)
        {
            if (words.Length < HierarchyNodesWord + 2) return;

            _peakNodes = Math.Max(_peakNodes, (int)Math.Min(words[HierarchyNodesWord], MaximumHierarchyEntries));
            _peakCandidates = Math.Max(_peakCandidates,
                (int)Math.Min(words[HierarchyNodesWord + 1], MaximumHierarchyEntries));
            if (++_hierarchyReadbacks < HierarchyShrinkReadbacks) return;

            _nodeCapacity = VgCapacity.Shrink(_nodeCapacity, _peakNodes, InitialNodeCapacity);
            _candidateCapacity = VgCapacity.Shrink(_candidateCapacity, _peakCandidates, InitialCandidateCapacity);
            _hierarchyReadbacks = _peakNodes = _peakCandidates = 0;
        }

        /// <summary>
        /// True when the frame of a request needed more hierarchy entries than its lists had, and the lists hold them now.
        /// </summary>
        internal bool HierarchyOverflowed(ReadOnlySpan<uint> words, StatisticsRequest request)
        {
            if (words.Length < HierarchyNodesWord + 2) return false;

            uint nodes = words[HierarchyNodesWord];
            uint candidates = words[HierarchyNodesWord + 1];
            return (nodes > request.HierarchyNodeCapacity || candidates > request.HierarchyCandidateCapacity) &&
                nodes <= _nodeCapacity && candidates <= _candidateCapacity;
        }

        /// <summary>The entries of the hierarchy node list.</summary>
        internal int HierarchyNodeCapacity => _nodeCapacity;

        /// <summary>The entries of the hierarchy candidate cluster list.</summary>
        internal int HierarchyCandidateCapacity => _candidateCapacity;

        /// <summary>
        /// Raises the hierarchy list capacities to at least these entries (the needs of other views). The lists only
        /// grow. Call before the first pass of the view.
        /// </summary>
        internal void ReserveHierarchyLists(int nodes, int candidates)
        {
            _nodeCapacity = Math.Min(Math.Max(_nodeCapacity, nodes), MaximumHierarchyEntries);
            _candidateCapacity = Math.Min(Math.Max(_candidateCapacity, candidates), MaximumHierarchyEntries);
        }

        private void RecordParts(CommandBuffer cmd, VgScene scene)
        {
            RecordPartStep(cmd, scene, 0);
            RecordPartStep(cmd, scene, 1);
        }

        // Step 0: the dispatch of the parts, step 1: the parts.
        private void RecordPartStep(CommandBuffer cmd, VgScene scene, int step)
        {
            if (scene.AssemblyMeshCount == 0) return;

            if (step == 0)
            {
                Dispatch(cmd, _preparePartsKernel, scene, 1);
                return;
            }
            BindKernel(cmd, _partsKernel, scene);
            cmd.DispatchCompute(_shader, _partsKernel, SelectArguments, PartDispatchOffset);
        }

        /// <summary>
        /// True when the view rasters the software list and the brick list of a pass. A software limit of 0 empties only
        /// the software list. The voxel bricks of masked meshes still need the raster, as in Unreal Nanite.
        /// </summary>
        public bool HasSoftwareRaster(in VgViewParameters view, int pass)
        {
            if (_rasterShader == null) return false;

            return pass == 0 || view.Occlusion;
        }

        /// <summary>
        /// Clears the software raster target before the main pass. The post pass adds to the main pass values: the
        /// merge copies the main values again, with no change. In buffer mode the target is the visibility buffer of
        /// both rasters, so it is cleared also without software clusters.
        /// </summary>
        public void RecordRasterClear(CommandBuffer cmd, in VgViewParameters view)
        {
            // All views of a renderer use the same raster setting: without the software raster no view needs the target.
            // A software limit of 0 keeps the target: the voxel bricks raster into it also without software clusters.
            // The shared target needs no buffer (VgCameraRenderer seeds the visibility target).
            if (view.SharedRaster || (!HasSoftwareRaster(view, 0) && !view.VisibilityBuffer))
            {
                _frame.ReleaseRasterTarget();
                return;
            }

            _frame.EnsureRasterTarget(view.Width * view.Height);
            int pairs = (view.Width * view.Height + 1) / 2;
            cmd.SetComputeIntParam(_rasterShader, RasterPairsId, pairs);
            cmd.SetComputeBufferParam(_rasterShader, _rasterClearKernel, RasterTargetId, _frame.RasterTarget);
            cmd.DispatchCompute(_rasterShader, _rasterClearKernel, (pairs + 255) / 256, 1, 1);
        }

        /// <summary>Binds the software raster target for the merge draw. False when the pass has no software raster.</summary>
        public bool BindRasterTarget(CommandBuffer cmd, in VgViewParameters view, int pass)
        {
            if (!HasSoftwareRaster(view, pass)) return false;

            _frame.EnsureRasterTarget(view.Width * view.Height);
            cmd.SetGlobalBuffer(RasterTargetId, _frame.RasterTarget);
            cmd.SetGlobalInt(RasterWidthId, view.Width);
            return true;
        }

        /// <summary>
        /// Binds the visibility buffer (the software raster target) as random write target 1 of the hardware visibility
        /// raster in buffer mode. Call ClearRandomWriteTargets after the draws.
        /// </summary>
        public void BindVisibilityTarget(CommandBuffer cmd, in VgViewParameters view)
        {
            _frame.EnsureRasterTarget(view.Width * view.Height);
            cmd.SetRandomWriteTarget(1, _frame.RasterTarget, false);
            cmd.SetGlobalInt(RasterWidthId, view.Width);
        }

        /// <summary>True when the last visibility pass of the view wrote the visibility buffer (not a render texture).</summary>
        public bool VisibilityFromBuffer { get; private set; }

        /// <summary>The width in pixels of the last visibility pass of the view.</summary>
        public int VisibilityWidth { get; private set; }

        /// <summary>Records the target of the visibility pass that the view records now, for the later readers.</summary>
        public void SetVisibilitySource(in VgViewParameters view)
        {
            VisibilityFromBuffer = view.VisibilityBuffer;
            VisibilityWidth = view.Width;
        }

        /// <summary>The visibility buffer of the last visibility pass in buffer mode, else null.</summary>
        public GraphicsBuffer VisibilityBuffer => VisibilityFromBuffer ? _frame.RasterTarget : null;

        /// <summary>
        /// Records the software raster of the software list of a pass into the raster target. The main pass target must
        /// be clear (<see cref="RecordRasterClear"/>).
        /// </summary>
        /// <param name="hardwareDepth">
        /// The depth of the hardware raster of the pass, not bound as a target: bricks behind it cast no rays. A black
        /// texture turns this test off. Not used with a shared target, which holds the depth.
        /// </param>
        /// <param name="visibility">
        /// The visibility target with random write access, not bound as a target. Used only with a shared target
        /// (<see cref="VgViewParameters.SharedRaster"/>).
        /// </param>
        public void RecordRaster(CommandBuffer cmd, VgScene scene, in VgViewParameters view, int pass,
            RenderTargetIdentifier hardwareDepth, RenderTargetIdentifier visibility)
        {
            if (!HasSoftwareRaster(view, pass)) return;

            if (!view.SharedRaster)
            {
                _frame.EnsureRasterTarget(view.Width * view.Height);
            }
            SetSharedRaster(cmd, _rasterShader, view.SharedRaster);
            SetListLayout(cmd, _rasterShader);
            cmd.SetComputeIntParam(_rasterShader, RasterListId, pass * PassLists + PassLists - 1);
            cmd.SetComputeMatrixParam(_rasterShader, RasterViewProjId, view.RasterViewProjection);
            cmd.SetComputeVectorParam(_rasterShader, RasterSizeId, new Vector4(view.Width, view.Height, 0f, 0f));
            // The render target projection is flipped, so a front face has a negative screen area.
            cmd.SetComputeFloatParam(_rasterShader, RasterCullSignId, -1f);
            uint dispatchOffset = pass == 0 ? 12u : 48u;
            cmd.SetComputeIntParam(_rasterShader, RasterDispatchOffsetId, (int)dispatchOffset);
            // The small clusters of VG_MASKED_SOFTWARE instances: one dispatch for the bins without alpha pass, one for each
            // bin with an alpha pass (the alpha test of its material). With alpha passes, each dispatch takes only the
            // clusters of its raster bin.
            PrepareBrickBins(cmd, scene);
            PrepareRasterBins(cmd);
            using (new ProfilingScope(cmd, TriangleRasterSampler))
            {
                if (_rasterBinned && DiagnosisTriangleAlpha)
                {
                    BinList(cmd, scene, 0, pass * PassLists + PassLists - 1);
                }
                DispatchTriangleRaster(cmd, scene, view, pass, visibility, (int)dispatchOffset);
            }
            if (scene.BrickMeshCount > 0)
            {
                RecordBrickRaster(cmd, scene, view, pass, hardwareDepth, visibility);
            }
        }

        /// <summary>True when the raster shader has the shared target variant.</summary>
        internal static bool HasSharedRaster(ComputeShader rasterShader)
        {
            return rasterShader.keywordSpace.FindKeyword(SharedRasterKeyword).isValid;
        }

        /// <summary>Selects the variant of the raster shader for the next dispatches: the shared target or the buffer.</summary>
        internal static void SetSharedRaster(CommandBuffer cmd, ComputeShader rasterShader, bool shared)
        {
            LocalKeyword keyword = rasterShader.keywordSpace.FindKeyword(SharedRasterKeyword);
            if (keyword.isValid)
            {
                cmd.SetKeyword(rasterShader, keyword, shared);
            }
        }

        // The output of a software raster kernel: the shared visibility target or the buffer of the merge.
        private void BindRasterOutput(CommandBuffer cmd, in VgViewParameters view, int kernel, RenderTargetIdentifier visibility)
        {
            if (view.SharedRaster)
            {
                cmd.SetComputeTextureParam(_rasterShader, kernel, RasterTextureId, visibility);
                return;
            }
            cmd.SetComputeBufferParam(_rasterShader, kernel, RasterTargetId, _frame.RasterTarget);
        }

        // Dispatches the opaque triangle raster for the bins without an alpha pass, then the alpha raster once for each bin
        // with an alpha pass (BrickAlphaPasses), with its alpha texture. Call PrepareBrickBins first in the frame.
        private void DispatchTriangleRaster(CommandBuffer cmd, VgScene scene, in VgViewParameters view, int pass,
            RenderTargetIdentifier visibility, int dispatchOffset)
        {
            bool alpha = DiagnosisTriangleAlpha;
            bool binned = _rasterBinned && alpha;
            cmd.SetComputeIntParam(_rasterShader, RasterBinnedId, binned ? 1 : 0);
            BindTriangleKernel(cmd, scene, view, _windRasterKernel, pass, visibility);
            if (HasRasterDeform(pass))
            {
                BindTriangleKernel(cmd, scene, view, _rasterKernel, pass, visibility);
                DispatchRaster(cmd, _rasterKernel, 0, -1, dispatchOffset, binned);
                GraphicsBuffer arguments = binned ? WriteWindRasterArgs(cmd, _rasterBins, RasterBinWord(0, 0) * 4) :
                    WriteWindRasterArgs(cmd, SelectArguments, dispatchOffset);
                cmd.DispatchCompute(_rasterShader, _windRasterKernel, arguments, 0);
            }
            else
            {
                DispatchRaster(cmd, _windRasterKernel, 0, -1, dispatchOffset, binned);
            }
            if (!alpha || _brickAlphaPasses.Count == 0) return;

            BindTriangleKernel(cmd, scene, view, _rasterAlphaKernel, pass, visibility);
            for (int alphaPass = 0; alphaPass < _brickAlphaPasses.Count; alphaPass++)
            {
                (int bin, Texture texture, Vector4 scale, float cutoff) = _brickAlphaPasses[alphaPass];
                cmd.SetComputeIntParam(_rasterShader, BrickBinId, bin);
                SetBrickAlphaTexture(cmd, _rasterAlphaKernel, texture, scale, cutoff);
                DispatchRaster(cmd, _rasterAlphaKernel, 0, alphaPass, dispatchOffset, binned);
            }
        }

        // The buffers of a triangle raster kernel for the software list of a pass.
        private void BindTriangleKernel(CommandBuffer cmd, VgScene scene, in VgViewParameters view, int kernel, int pass,
            RenderTargetIdentifier visibility)
        {
            scene.Wind.Bind(cmd, _rasterShader, kernel);
            cmd.SetComputeBufferParam(_rasterShader, kernel, MeshRowsId, scene.MeshData);
            cmd.SetComputeBufferParam(_rasterShader, kernel, MeshTableRowsId, scene.MeshTable);
            scene.BindInstances(cmd, _rasterShader, kernel);
            cmd.SetComputeBufferParam(_rasterShader, kernel, VisibleId, _frame.Visible);
            cmd.SetComputeBufferParam(_rasterShader, kernel, DrawArgumentsId, DrawArguments);
            // The kernel reads the row width of its own dispatch (VgDispatchGrid) from the dispatch arguments.
            cmd.SetComputeBufferParam(_rasterShader, kernel, SelectArgumentsId, SelectArguments);
            cmd.SetComputeBufferParam(_rasterShader, kernel, BrickBinFlagsId,
                DiagnosisTriangleAlpha ? _brickBinFlags : NoBrickBinFlags());
            cmd.SetComputeBufferParam(_rasterShader, kernel, MaterialBinsId, scene.MaterialBins ?? _noMaterialBins);
            BindRasterBinsRead(cmd, kernel);
            BindDeformForRaster(cmd, kernel, pass);
            BindRasterOutput(cmd, view, kernel, visibility);
        }

        // One raster dispatch of an alpha pass: from the raster bin of the pass (set 0 the software list), or without
        // raster bins over the whole list.
        private void DispatchRaster(CommandBuffer cmd, int kernel, int set, int alphaPass, int dispatchOffset, bool binned)
        {
            if (!binned)
            {
                cmd.DispatchCompute(_rasterShader, kernel, SelectArguments, (uint)dispatchOffset);
                return;
            }
            int rasterBin = alphaPass + 1;
            cmd.SetComputeIntParam(_rasterShader, RasterBinId, rasterBin);
            cmd.SetComputeIntParam(_rasterShader, RasterBinSetId, set);
            cmd.DispatchCompute(_rasterShader, kernel, _rasterBins, (uint)(RasterBinWord(set, rasterBin) * 4));
        }

        private static int RasterBinWord(int set, int rasterBin)
        {
            return set * RasterSetWords + 4 + rasterBin * RasterBinWords;
        }

        private GraphicsBuffer NoBrickBinFlags()
        {
            if (_noBrickBinFlags != null) return _noBrickBinFlags;

            _noBrickBinFlags = new GraphicsBuffer(GraphicsBuffer.Target.Structured, _brickBinBits.Length, 4)
            {
                name = "Looga VG No Brick Bin Flags"
            };
            _noBrickBinFlags.SetData(new uint[_brickBinBits.Length]);
            return _noBrickBinFlags;
        }

        // Turns the raster bins on when the frame has alpha passes (PrepareBrickBins first), and makes the entry buffer
        // for both sets: twice the list capacity each, as a cluster can have slots of several raster bins.
        private void PrepareRasterBins(CommandBuffer cmd)
        {
            _rasterBinned = UseRasterBins && _brickAlphaPasses.Count > 0 && _brickAlphaPasses.Count < MaximumRasterBins;
            cmd.SetComputeIntParam(_rasterShader, RasterBinnedId, _rasterBinned ? 1 : 0);
            cmd.SetComputeIntParam(_rasterShader, RasterBinCountId, 1 + _brickAlphaPasses.Count);
            if (!_rasterBinned) return;

            int softwareCapacity = 2 * Math.Max(_listCapacities[HardwareLists],
                _listCapacities[PassLists + HardwareLists]);
            int brickCapacity = 2 * BrickCapacity;
            int entries = Math.Max(1, softwareCapacity + brickCapacity);
            if (_rasterBinEntries.count != entries)
            {
                _rasterBinEntries.Release();
                _rasterBinEntries = new GraphicsBuffer(GraphicsBuffer.Target.Raw, entries, 4)
                {
                    name = "Looga VG Raster Bin Entries"
                };
            }
            SetInts(cmd, _rasterShader, RasterBinRegionsId, 0, softwareCapacity, softwareCapacity, brickCapacity);
        }

        // Sorts the entries of a list (set 0 the software list, 1 the brick list) by raster bin: start, count, prefix
        // sum, scatter (LoogaVgRaster.compute VgRasterBin*).
        private void BinList(CommandBuffer cmd, VgScene scene, int set, int list)
        {
            cmd.SetComputeIntParam(_rasterShader, RasterListId, list);
            cmd.SetComputeIntParam(_rasterShader, RasterBinSetId, set);
            cmd.SetComputeBufferParam(_rasterShader, _binStartKernel, DrawArgumentsId, DrawArguments);
            cmd.SetComputeBufferParam(_rasterShader, _binStartKernel, RasterBinsId, _rasterBins);
            cmd.SetComputeBufferParam(_rasterShader, _binStartKernel, RasterBinArgsId, _rasterBinArgs);
            cmd.DispatchCompute(_rasterShader, _binStartKernel, 1, 1, 1);
            BindBinKernel(cmd, scene, _binCountKernel);
            BindBinKernel(cmd, scene, _binScatterKernel);
            cmd.SetComputeBufferParam(_rasterShader, _binScatterKernel, RasterBinEntriesId, _rasterBinEntries);
            cmd.DispatchCompute(_rasterShader, _binCountKernel, _rasterBinArgs, (uint)(set * 16));
            cmd.SetComputeBufferParam(_rasterShader, _binPrefixKernel, RasterBinsId, _rasterBins);
            cmd.DispatchCompute(_rasterShader, _binPrefixKernel, 1, 1, 1);
            cmd.DispatchCompute(_rasterShader, _binScatterKernel, _rasterBinArgs, (uint)(set * 16));
        }

        // The buffers of the count and the scatter kernel of the raster bins.
        private void BindBinKernel(CommandBuffer cmd, VgScene scene, int kernel)
        {
            cmd.SetComputeBufferParam(_rasterShader, kernel, MeshRowsId, scene.MeshData);
            scene.BindInstances(cmd, _rasterShader, kernel);
            cmd.SetComputeBufferParam(_rasterShader, kernel, VisibleId, _frame.Visible);
            cmd.SetComputeBufferParam(_rasterShader, kernel, DrawArgumentsId, DrawArguments);
            cmd.SetComputeBufferParam(_rasterShader, kernel, RasterBinsId, _rasterBins);
            cmd.SetComputeBufferParam(_rasterShader, kernel, RasterBinArgsReadId, _rasterBinArgs);
            cmd.SetComputeBufferParam(_rasterShader, kernel, BrickBinFlagsId, _brickBinFlags);
            cmd.SetComputeBufferParam(_rasterShader, kernel, MaterialBinsId, scene.MaterialBins ?? _noMaterialBins);
        }

        // The read bindings of the raster bins for a raster kernel (bound also without raster bins: the kernel declares
        // them).
        private void BindRasterBinsRead(CommandBuffer cmd, int kernel)
        {
            cmd.SetComputeBufferParam(_rasterShader, kernel, RasterBinsReadId, _rasterBins);
            cmd.SetComputeBufferParam(_rasterShader, kernel, RasterBinEntriesReadId, _rasterBinEntries);
        }

        // The large brick list of a brick list capacity (LoogaVgRaster.compute VgLargeBrickCapacity): every brick of each
        // voxel cluster, at most 2^22.
        internal static int LargeBrickCapacity(int brickCapacity)
        {
            return (int)Math.Min((long)brickCapacity * VgMeshData.MaximumClusterBricks, 1 << 22);
        }

        // The voxel clusters of the brick list of a pass into the same target (LoogaVgRaster.compute): VgRasterBricks
        // runs one group for each voxel cluster, draws the small bricks with one thread each and lists the large ones;
        // VgRasterLargeBricks draws the large ones with one group each. One raster for every material bin: occupied voxels
        // are solid (as Unreal Nanite voxels, which raster in a fixed-function bin), so bricks have no alpha passes.
        private void RecordBrickRaster(CommandBuffer cmd, VgScene scene, in VgViewParameters view, int pass,
            RenderTargetIdentifier hardwareDepth, RenderTargetIdentifier visibility)
        {
            int capacity = LargeBrickCapacity(BrickCapacity) + 1;
            if (_brickLarge == null || _brickLarge.count != capacity)
            {
                _brickLarge?.Release();
                _brickLarge = new GraphicsBuffer(GraphicsBuffer.Target.Raw, capacity, 4) { name = "Looga VG Large Bricks" };
            }
            _brickLargeArgs ??= new GraphicsBuffer(GraphicsBuffer.Target.IndirectArguments | GraphicsBuffer.Target.Raw, 3,
                4) { name = "Looga VG Large Brick Dispatch" };
            BindBrickKernel(cmd, scene, view, _brickKernel, visibility);
            BindBrickKernel(cmd, scene, view, _largeBrickKernel, visibility);
            BindBrickPlaces(cmd, pass);
            if (!view.SharedRaster)
            {
                cmd.SetComputeTextureParam(_rasterShader, _brickKernel, RasterHardwareDepthId, hardwareDepth);
                cmd.SetComputeTextureParam(_rasterShader, _largeBrickKernel, RasterHardwareDepthId, hardwareDepth);
            }
            cmd.SetComputeBufferParam(_rasterShader, _largeArgsKernel, BrickLargeId, _brickLarge);
            cmd.SetComputeBufferParam(_rasterShader, _largeArgsKernel, BrickLargeArgsId, _brickLargeArgs);
            cmd.SetComputeIntParam(_rasterShader, RasterListId, _frame.BrickList(pass));
            cmd.SetComputeIntParam(_rasterShader, RasterBrickPassId, pass);
            SetBrickRays(cmd, view);
            int dispatchOffset = BrickDispatchOffset(pass);
            cmd.SetComputeIntParam(_rasterShader, RasterDispatchOffsetId, dispatchOffset);
            cmd.SetComputeIntParam(_rasterShader, RasterBinnedId, 0);
            using (new ProfilingScope(cmd, BrickRasterSampler))
            {
                cmd.SetBufferData(_brickLarge, ZeroWord, 0, 0, 1);
                DispatchRaster(cmd, _brickKernel, 1, -1, dispatchOffset, false);
                cmd.DispatchCompute(_rasterShader, _largeArgsKernel, 1, 1, 1);
                cmd.DispatchCompute(_rasterShader, _largeBrickKernel, _brickLargeArgs, 0);
            }
        }

        // The rays of the raster pixels (LoogaVgRaster.compute _VgRasterRayStart). At one device depth, the world position
        // changes by the same step for each pixel.
        private void SetBrickRays(CommandBuffer cmd, in VgViewParameters view)
        {
            // The device depth of the second point of the rays: 1000 times the near distance (reversed Z), so it is far from
            // the first point, but at a finite distance for any far plane.
            const float FarDepth = 0.001f;
            Matrix4x4 toWorld = view.RasterViewProjection.inverse;
            Vector4 column = toWorld.GetColumn(2);
            // The clip w of the points at the second depth.
            float farW = 1f / (toWorld.m32 * FarDepth + toWorld.m33);
            Vector3 far = (column * FarDepth + toWorld.GetColumn(3)) * farW;
            Vector3 right = toWorld.GetColumn(0) * farW;
            Vector3 up = toWorld.GetColumn(1) * farW;
            // Perspective: the clip w of the camera position is 0, and all rays start there. Orthographic: at the near plane.
            Vector3 start = view.Orthographic ? (Vector3)((column + toWorld.GetColumn(3)) * farW) : column / column.w;
            Vector3 direction = far - start;
            Vector3 stepX = right * (2f / view.Width);
            Vector3 stepY = up * (-2f / view.Height);
            // From the centre of the view to the centre of pixel (0, 0).
            Vector3 toFirst = stepX * (0.5f - 0.5f * view.Width) + stepY * (0.5f - 0.5f * view.Height);
            if (view.Orthographic) start += toFirst;
            else direction += toFirst;
            Vector4 depth = view.Orthographic
                ? new Vector4(1f, FarDepth - 1f, 1f, 0f)
                : new Vector4(1f / column.w, FarDepth * farW - 1f / column.w, 0f, farW);
            cmd.SetComputeVectorParam(_rasterShader, RasterRayStartId, new Vector4(start.x, start.y, start.z, view.Orthographic ? 1f : 0f));
            cmd.SetComputeVectorParam(_rasterShader, RasterRayDirectionId, direction);
            cmd.SetComputeVectorParam(_rasterShader, RasterRayXId, stepX);
            cmd.SetComputeVectorParam(_rasterShader, RasterRayYId, stepY);
            cmd.SetComputeVectorParam(_rasterShader, RasterRayDepthId, depth);
        }

        // The buffers of a brick raster kernel.
        private void BindBrickKernel(CommandBuffer cmd, VgScene scene, in VgViewParameters view, int kernel,
            RenderTargetIdentifier visibility)
        {
            scene.Wind.Bind(cmd, _rasterShader, kernel);
            cmd.SetComputeBufferParam(_rasterShader, kernel, MeshRowsId, scene.MeshData);
            cmd.SetComputeBufferParam(_rasterShader, kernel, MeshTableRowsId, scene.MeshTable);
            scene.BindInstances(cmd, _rasterShader, kernel);
            cmd.SetComputeBufferParam(_rasterShader, kernel, VisibleId, _frame.Visible);
            cmd.SetComputeBufferParam(_rasterShader, kernel, DrawArgumentsId, DrawArguments);
            cmd.SetComputeBufferParam(_rasterShader, kernel, SelectArgumentsId, SelectArguments);
            BindRasterOutput(cmd, view, kernel, visibility);
            cmd.SetComputeBufferParam(_rasterShader, kernel, BrickLargeId, _brickLarge);
            cmd.SetComputeBufferParam(_rasterShader, kernel, BrickLargeArgsId, _brickLargeArgs);
            BindRasterBinsRead(cmd, kernel);
            cmd.SetComputeBufferParam(_rasterShader, kernel, BrickBinFlagsId, _brickBinFlags);
            cmd.SetComputeBufferParam(_rasterShader, kernel, MaterialBinsId, scene.MaterialBins ?? _noMaterialBins);
        }

        /// <summary>
        /// Finds the bins with an alpha pass of this frame (<see cref="BrickAlphaPasses"/>) and uploads their flags
        /// (<see cref="BrickBinFlags"/>, _VgBrickBinFlags of LoogaVgRaster.compute) for the alpha passes of the masked
        /// software triangles. Bricks have no alpha passes (occupied voxels are solid, as Unreal Nanite voxels).
        /// </summary>
        internal void PrepareBrickBins(CommandBuffer cmd, VgScene scene)
        {
            FindBrickBins(scene);
            _brickBinFlags ??= new GraphicsBuffer(GraphicsBuffer.Target.Structured, _brickBinBits.Length, 4)
            {
                name = "Looga VG Brick Bin Flags"
            };
            cmd.SetBufferData(_brickBinFlags, _brickBinBits);
        }

        /// <summary>
        /// The material bin of each pixel of the last tile classification (<see cref="RecordClassify"/>): 0 = none,
        /// else bits 0-8 = bin + 1, bits 9-15 = voxel + 1 of a brick pixel (0 = none). Null before the first
        /// classification.
        /// </summary>
        internal RenderTexture PixelBins => _pixelBins;

        /// <summary>The pixel bins of the pixels that shade (<see cref="RecordSharing"/>), or null.</summary>
        internal RenderTexture ShadeBins => _shadeBins;

        /// <summary>The target of <see cref="RecordSharing"/> for a view of this size.</summary>
        internal RenderTexture GetShadeBins(int width, int height)
        {
            EnsureBins(ref _shadeBins, width, height, "Looga VG Shade Bins");
            return _shadeBins;
        }

        // The way of each pixel to its place in the shadow pose (LoogaVgShadowPose.hlsl), 32 bits for each pixel.
        internal RenderTexture GetShadowPoses(int width, int height)
        {
            if (_shadowPoses != null && _shadowPoses.width == width && _shadowPoses.height == height) return _shadowPoses;

            ReleaseBins(ref _shadowPoses);
            _shadowPoses = new RenderTexture(new RenderTextureDescriptor(width, height, GraphicsFormat.R32_UInt, 0)
            {
                enableRandomWrite = true
            })
            {
                name = "Looga VG Shadow Poses"
            };
            _shadowPoses.Create();
            return _shadowPoses;
        }

        internal void ReleaseShadowPoses()
        {
            ReleaseBins(ref _shadowPoses);
        }

        private void EnsurePixelBins(int width, int height)
        {
            EnsureBins(ref _pixelBins, width, height, "Looga VG Pixel Bins");
        }

        private static void EnsureBins(ref RenderTexture bins, int width, int height, string name)
        {
            if (bins != null && bins.width == width && bins.height == height) return;

            ReleaseBins(ref bins);
            bins = new RenderTexture(new RenderTextureDescriptor(width, height, GraphicsFormat.R16_UInt, 0)
            {
                enableRandomWrite = true
            })
            {
                name = name
            };
            bins.Create();
        }

        private static void ReleaseBins(ref RenderTexture bins)
        {
            if (bins == null) return;

            bins.Release();
            UnityEngine.Object.DestroyImmediate(bins);
            bins = null;
        }

        /// <summary>
        /// Writes the indexed draw arguments of the brick shadow casters of this view (<see cref="BrickIndexedArguments"/>,
        /// VgBrickIndexedArgs of LoogaVgCull.compute) from the main brick list. Call after the main pass recorded its
        /// lists. False (and no arguments) while the compute shader has no such kernel.
        /// </summary>
        internal bool RecordBrickIndexedArguments(CommandBuffer cmd, VgScene scene)
        {
            return RecordBrickIndexedArguments(cmd, scene, false, Vector3.zero);
        }

        /// <summary>
        /// <see cref="RecordBrickIndexedArguments(CommandBuffer, VgScene)"/>. setups: the grouped draw also gets the brick
        /// setups (<see cref="BrickSetups"/>) for the light direction toward the light (the dynamic wind views, which draw
        /// each frame; a fill view draws seldom and has too many bricks for a buffer of this size).
        /// </summary>
        internal bool RecordBrickIndexedArguments(CommandBuffer cmd, VgScene scene, bool setups, Vector3 light)
        {
            if (!PrepareBrickArguments(cmd, scene, setups)) return false;

            RecordBrickArgumentStep(cmd, scene, light, 0);
            RecordBrickArgumentStep(cmd, scene, light, 1);
            return true;
        }

        // The buffers of the indexed brick arguments, before their two steps.
        private bool PrepareBrickArguments(CommandBuffer cmd, VgScene scene, bool setups)
        {
            if (_brickIndexedArgsKernel < 0) return false;

            if (_brickIndexedArguments == null)
            {
                _brickIndexedArguments = new GraphicsBuffer(GraphicsBuffer.Target.IndirectArguments | GraphicsBuffer.Target.Raw,
                    BrickArgumentWords, 4) { name = "Looga VG Brick Shadow Arguments" };
                // A new Direct3D 12 buffer is not zero.
                _brickIndexedArguments.SetData(new uint[BrickArgumentWords]);
                _brickGroupDispatch = new GraphicsBuffer(GraphicsBuffer.Target.IndirectArguments | GraphicsBuffer.Target.Raw,
                    3, 4) { name = "Looga VG Brick Group Dispatch" };
                _brickGroupDispatch.SetData(new uint[3]);
            }
            // Grouped (VgExpandBrickGroups): one instance for each group of 8 bricks, not 128 brick slots for each voxel
            // cluster. The group buffer follows the largest brick list of the statistics (all 16 groups of each voxel
            // cluster, 25 % more), never shrinks, and has at most the groups of the brick list capacity. A frame with
            // more groups draws the overflow fallback (BrickFallbackOffset).
            bool grouped = VgCameraRenderer.GroupedShadowBricks && _expandBrickGroupsKernel >= 0 && scene != null;
            if (grouped)
            {
                const int groupsPerCluster = VgMeshData.MaximumClusterBricks / 8;
                long clusters = HasLastStatistics ? LastStatistics.LargestBrickList : 0;
                long wanted = Math.Max(groupsPerCluster * (clusters + clusters / 4), MinimumBrickGroups);
                int capacity = (int)Math.Min(wanted, Math.Max((long)groupsPerCluster * BrickCapacity, MinimumBrickGroups));
                if (_brickGroups == null || _brickGroups.count < capacity)
                {
                    _brickGroups?.Release();
                    _brickGroups = new GraphicsBuffer(GraphicsBuffer.Target.Raw, capacity, 4)
                    {
                        name = "Looga VG Brick Shadow Groups"
                    };
                }
            }
            setups &= grouped && VgCameraRenderer.BrickShadowSetups;
            // The group count of the last frame with setups, read before this frame clears it: a readback right after
            // VgExpandBrickGroups read the count before its writes (Kubera World 2026-12-20: always 0).
            if (setups && _brickSetupsDrawn && !_brickSetupPending && SystemInfo.supportsAsyncGPUReadback)
            {
                _brickSetupPending = true;
                cmd.RequestAsyncReadback(_brickIndexedArguments, 4, 4, OnBrickSetupReadback);
            }
            if (setups) EnsureBrickSetups();
            _brickGroupsDrawn = grouped;
            _brickSetupsDrawn = setups;
            return true;
        }

        // Step 0: the draw arguments from the main brick list, step 1: the brick groups (PrepareBrickArguments first).
        private void RecordBrickArgumentStep(CommandBuffer cmd, VgScene scene, Vector3 light, int step)
        {
            bool setups = _brickSetupsDrawn;
            cmd.SetComputeIntParam(_shader, BrickGroupCapacityId, _brickGroupsDrawn ? _brickGroups.count : 0);
            cmd.SetComputeIntParam(_shader, BrickSetupCapacityId, setups ? _brickSetupCapacity : 0);
            if (step == 0)
            {
                cmd.SetComputeBufferParam(_shader, _brickIndexedArgsKernel, DrawArgumentsId, DrawArguments);
                cmd.SetComputeBufferParam(_shader, _brickIndexedArgsKernel, BrickIndexedArgsId, _brickIndexedArguments);
                cmd.SetComputeBufferParam(_shader, _brickIndexedArgsKernel, BrickGroupArgsId, _brickGroupDispatch);
                SetInts(cmd, _shader, BrickListsId, _frame.BrickList(0), _frame.BrickList(1));
                cmd.DispatchCompute(_shader, _brickIndexedArgsKernel, 1, 1, 1);
            }
            else if (_brickGroupsDrawn)
            {
                BindKernel(cmd, _expandBrickGroupsKernel, scene);
                cmd.SetComputeBufferParam(_shader, _expandBrickGroupsKernel, BrickIndexedArgsId, _brickIndexedArguments);
                cmd.SetComputeBufferParam(_shader, _expandBrickGroupsKernel, BrickGroupsId, _brickGroups);
                s_NoBrickSetups ??= new GraphicsBuffer(GraphicsBuffer.Target.Raw, BrickSetupWords, 4)
                {
                    name = "Looga VG No Brick Setups"
                };
                cmd.SetComputeBufferParam(_shader, _expandBrickGroupsKernel, BrickSetupsId,
                    setups ? _brickSetups : s_NoBrickSetups);
                cmd.SetComputeVectorParam(_shader, BrickLightId, light);
                cmd.DispatchCompute(_shader, _expandBrickGroupsKernel, _brickGroupDispatch, 0);
            }
        }

        // The words of one brick setup (LoogaVgCull.compute VG_BRICK_SETUP_WORDS), the first capacity in brick slots, and
        // the shrink rule of the vertex pre-pass (VgView.Deform.cs).
        private const int BrickSetupWords = 16;
        private const int InitialBrickSetups = 16384;
        private const int MaximumBrickSetups = 1 << 20;
        private const int BrickSetupShrinkReadbacks = 120;
        private const float BrickSetupShrinkShare = 0.6f;
        private static GraphicsBuffer s_NoBrickSetups;

        // The setup buffer at the brick slots that the last read frame asked for (a tenth more), smaller again after a long
        // run of smaller needs. The slots past the capacity place their corners in the vertex function.
        private void EnsureBrickSetups()
        {
            int capacity = Math.Max(_brickSetupCapacity, InitialBrickSetups);
            if (_brickSetupNeed > capacity || _brickSetupLowReadbacks >= BrickSetupShrinkReadbacks)
            {
                capacity = Math.Clamp(_brickSetupNeed + _brickSetupNeed / 10, InitialBrickSetups, MaximumBrickSetups);
                _brickSetupLowReadbacks = 0;
            }
            if (_brickSetups != null && capacity == _brickSetupCapacity) return;

            _brickSetups?.Release();
            _brickSetupCapacity = capacity;
            _brickSetups = new GraphicsBuffer(GraphicsBuffer.Target.Raw, capacity * BrickSetupWords, 4)
            {
                name = "Looga VG Brick Shadow Setups"
            };
        }

        // The group count of the frame: 8 brick slots for each group.
        private void OnBrickSetupReadback(AsyncGPUReadbackRequest request)
        {
            _brickSetupPending = false;
            if (IsDisposed || request.hasError) return;

            _brickSetupNeed = (int)Math.Min((long)request.GetData<uint>()[0] * 8, int.MaxValue);
            _brickSetupLowReadbacks = _brickSetupNeed < _brickSetupCapacity * BrickSetupShrinkShare
                ? _brickSetupLowReadbacks + 1
                : 0;
        }

        // The first group buffer: 4,096 groups (16 KB).
        private const int MinimumBrickGroups = 4096;
        // Words of the brick shadow arguments: the indexed draw (5), a copy of the dispatch of VgExpandBrickGroups (3), the voxel
        // clusters (1), the overflow fallback draw (5).
        private const int BrickArgumentWords = 14;

        /// <summary>
        /// The byte offset in <see cref="BrickIndexedArguments"/> of the overflow fallback draw of a grouped draw: 128 brick
        /// slots for each voxel cluster, no instances unless the groups of the frame overflow the group buffer.
        /// </summary>
        internal const int BrickFallbackOffset = 36;

        /// <summary>
        /// The brick groups of the last <see cref="RecordBrickIndexedArguments"/> (grouped draw), or null for the draw of 128
        /// brick slots for each voxel cluster.
        /// </summary>
        internal GraphicsBuffer BrickGroups => _brickGroupsDrawn ? _brickGroups : null;

        /// <summary>
        /// The brick setups of the last <see cref="RecordBrickIndexedArguments(CommandBuffer, VgScene, bool, Vector3)"/> of
        /// a grouped draw, or null without setups. <see cref="BrickSetupCapacity"/> brick slots.
        /// </summary>
        internal GraphicsBuffer BrickSetups => _brickGroupsDrawn && _brickSetupsDrawn ? _brickSetups : null;

        /// <summary>The brick slots that <see cref="BrickSetups"/> holds.</summary>
        internal int BrickSetupCapacity => _brickSetupCapacity;

        /// <summary>The brick slots that the last read frame asked for.</summary>
        internal int BrickSetupNeed => _brickSetupNeed;

        /// <summary>
        /// The indexed draw arguments of the brick shadow casters (index count, voxel cluster count, 0, 0, 0). Null before
        /// <see cref="RecordBrickIndexedArguments"/> wrote them.
        /// </summary>
        internal GraphicsBuffer BrickIndexedArguments => _brickIndexedArguments;

        /// <summary>The bin flags of <see cref="PrepareBrickBins"/>. Null before the first call.</summary>
        internal GraphicsBuffer BrickBinFlags => _brickBinFlags;

        /// <summary>
        /// The bins with an alpha pass of <see cref="PrepareBrickBins"/>: the bin, its alpha texture, the texture _ST and the
        /// cutoff (-1 for none).
        /// </summary>
        internal IReadOnlyList<(int Bin, Texture Texture, Vector4 Scale, float Cutoff)> BrickAlphaPasses => _brickAlphaPasses;

        /// <summary>The brick list of a pass (0 main, 1 post; a shadow view has the main pass only).</summary>
        internal int BrickList(int pass)
        {
            return _frame.BrickList(pass);
        }

        // The bins whose triangles need an alpha test and whose material names an alpha texture (BrickAlphaTag) and is masked
        // now. Opaque leaves of a masked material have a bin of their own without an alpha pass.
        private void FindBrickBins(VgScene scene)
        {
            Array.Clear(_brickBinBits, 0, _brickBinBits.Length);
            _brickAlphaPasses.Clear();
            for (int bin = 0; bin < scene.MaterialBinSlots && bin < VgScene.MaximumMaterialBins; bin++)
            {
                if (!scene.IsCutOutBin(bin)) continue;

                Material material = scene.GetMaterialBin(bin);
                if (material == null || !VgMaterials.IsMasked(material)) continue;
                if (!TryGetBrickAlpha(material, out Texture texture, out Vector4 scale, out float cutoff)) continue;

                _brickBinBits[bin >> 5] |= 1u << (bin & 31);
                _brickAlphaPasses.Add((bin, texture, scale, cutoff));
            }
        }

        /// <summary>
        /// The software alpha of a material (<see cref="BrickAlphaTag"/>, <see cref="BrickCutoffTag"/>): its alpha texture,
        /// the texture _ST and the cutoff (-1 for none). False when the shader names no alpha texture or the material has
        /// none. The bricks and the small masked triangles of the software raster use it.
        /// </summary>
        internal static bool TryGetBrickAlpha(Material material, out Texture texture, out Vector4 scale, out float cutoff)
        {
            texture = null;
            scale = Vector4.zero;
            cutoff = -1f;
            string property = VgMaterials.GetShaderTag(material, BrickAlphaTag);
            if (string.IsNullOrEmpty(property) || !material.HasTexture(property)) return false;

            texture = material.GetTexture(property);
            if (texture == null) return false;

            Vector2 tiling = material.GetTextureScale(property);
            Vector2 offset = material.GetTextureOffset(property);
            scale = new Vector4(tiling.x, tiling.y, offset.x, offset.y);
            string cutoffProperty = VgMaterials.GetShaderTag(material, BrickCutoffTag);
            if (!string.IsNullOrEmpty(cutoffProperty) && material.HasFloat(cutoffProperty))
            {
                cutoff = material.GetFloat(cutoffProperty);
            }
            return true;
        }

        private void SetBrickAlphaTexture(CommandBuffer cmd, int kernel, Texture texture, Vector4 scale, float cutoff)
        {
            cmd.SetComputeTextureParam(_rasterShader, kernel, BrickAlphaTextureId, texture);
            cmd.SetComputeVectorParam(_rasterShader, BrickAlphaStId, scale);
            // Streaming keeps only the resident mips on the GPU. The explicit mip math must use their size.
            Vector3Int size = LoogaSoft.Instancing.TextureStreaming.ResidentSize(texture);
            cmd.SetComputeVectorParam(_rasterShader, BrickAlphaSizeId, new Vector4(size.x, size.y, size.z, cutoff));
        }

        /// <summary>The number of 8 x 8 pixel tiles of a target.</summary>
        public static int TileCount(int width, int height)
        {
            return (width + TileSize - 1) / TileSize * ((height + TileSize - 1) / TileSize);
        }

        /// <summary>
        /// Records the tile classification of the material resolve: the material bins of each 8 x 8 pixel tile of the
        /// visibility target, and the tile list and draw arguments of each bin (<see cref="BinArguments"/>). Call after
        /// the visibility pass of the frame. A bin that does not fit the tile capacity draws one full-screen triangle.
        /// visibility is the render texture of the visibility pass (a placeholder in buffer mode). placeholderBuffer is
        /// bound in place of the visibility buffer in render texture mode.
        /// </summary>
        public void RecordClassify(CommandBuffer cmd, VgScene scene, RenderTargetIdentifier visibility,
            GraphicsBuffer placeholderBuffer, int width, int height, int tileCapacity)
        {
            int tilesAcross = (width + TileSize - 1) / TileSize;
            int tilesDown = (height + TileSize - 1) / TileSize;
            int tiles = tilesAcross * tilesDown;
            int binSlots = Math.Min(scene.MaterialBinSlots, VgScene.MaximumMaterialBins);
            int maskWords = Math.Max(1, (binSlots + 31) / 32);
            tileCapacity = Math.Max(1, tileCapacity);
            _frame.EnsureTileBuffers(tiles * maskWords, tileCapacity);
            SetInts(cmd, _classifyShader, ClassifyParametersId, binSlots, maskWords, tilesAcross,
                tileCapacity);
            SetInts(cmd, _classifyShader, ClassifySizeId, width, height, tiles, 0);

            cmd.SetComputeBufferParam(_classifyShader, _classifyClearKernel, BinDataId, BinData);
            cmd.DispatchCompute(_classifyShader, _classifyClearKernel, VgScene.MaximumMaterialBins / 64, 1, 1);

            cmd.SetComputeBufferParam(_classifyShader, _classifyTilesKernel, MeshRowsId, scene.MeshData);
            // Brick pixels of wind instances find their voxel with the brick placed by its bone (VgBrickPixelMaterialSlot).
            scene.Wind.Bind(cmd, _classifyShader, _classifyTilesKernel);
            scene.BindInstances(cmd, _classifyShader, _classifyTilesKernel);
            cmd.SetComputeBufferParam(_classifyShader, _classifyTilesKernel, MaterialBinsId, scene.MaterialBins);
            // Brick pixel ids hold the entry in their list: the global entry needs the list layout. Their voxel comes
            // from the pixel ray of the raster.
            SetListLayout(cmd, _classifyShader);
            cmd.SetComputeMatrixParam(_classifyShader, BrickInverseViewProjId, _rasterInverseViewProjection);
            cmd.SetComputeVectorParam(_classifyShader, BrickRasterSizeId, _rasterSize);
            cmd.SetComputeBufferParam(_classifyShader, _classifyTilesKernel, VisibleId, _frame.Visible);
            cmd.SetComputeTextureParam(_classifyShader, _classifyTilesKernel, VisibilityTextureId, visibility);
            cmd.SetComputeBufferParam(_classifyShader, _classifyTilesKernel, VisibilityBufferId,
                VisibilityBuffer ?? placeholderBuffer);
            cmd.SetComputeIntParam(_classifyShader, VisibilityWidthId, width);
            cmd.SetComputeIntParam(_classifyShader, VisibilityFromBufferId, VisibilityFromBuffer ? 1 : 0);
            cmd.SetComputeBufferParam(_classifyShader, _classifyTilesKernel, BinDataId, BinData);
            cmd.SetComputeBufferParam(_classifyShader, _classifyTilesKernel, TileMasksId, _frame.TileMasks);
            EnsurePixelBins(width, height);
            cmd.SetComputeTextureParam(_classifyShader, _classifyTilesKernel, PixelBinsId, _pixelBins);
            cmd.DispatchCompute(_classifyShader, _classifyTilesKernel, tilesAcross, tilesDown, 1);

            cmd.SetComputeBufferParam(_classifyShader, _classifyPrefixKernel, BinDataId, BinData);
            cmd.SetComputeBufferParam(_classifyShader, _classifyPrefixKernel, BinArgumentsId, BinArguments);
            cmd.SetComputeBufferParam(_classifyShader, _classifyPrefixKernel, BinDispatchId, BinDispatch);
            cmd.DispatchCompute(_classifyShader, _classifyPrefixKernel, 1, 1, 1);

            cmd.SetComputeBufferParam(_classifyShader, _classifyScatterKernel, BinDataId, BinData);
            cmd.SetComputeBufferParam(_classifyShader, _classifyScatterKernel, TileMasksId, _frame.TileMasks);
            cmd.SetComputeBufferParam(_classifyShader, _classifyScatterKernel, BinTilesId, _frame.BinTiles);
            cmd.SetComputeBufferParam(_classifyShader, _classifyScatterKernel, BinArgumentsId, BinArguments);
            cmd.DispatchCompute(_classifyShader, _classifyScatterKernel, (tiles + 63) / 64, 1, 1);
        }

        /// <summary>The pixel count, first pixel and cursor of each bin (<see cref="RecordPixelLists"/>), or null.</summary>
        internal GraphicsBuffer PixelListData => _pixelListData;

        /// <summary>Bound in place of the pixel lists when the shading takes tiles.</summary>
        internal GraphicsBuffer NoPixelList => _noBinTiles;

        /// <summary>The pixels of all bins (<see cref="RecordPixelLists"/>), or null.</summary>
        internal GraphicsBuffer PixelList => _frame.PixelList;

        /// <summary>
        /// Records the pixel list of each material bin from the pixel bins of <see cref="RecordClassify"/>, and the
        /// compute shading dispatches for these lists (<see cref="BinDispatch"/>). Call it after RecordClassify. shared: the
        /// lists hold only the pixels that shade (<see cref="RecordSharing"/>).
        /// </summary>
        public void RecordPixelLists(CommandBuffer cmd, int width, int height, bool shared)
        {
            int tilesAcross = (width + TileSize - 1) / TileSize;
            int tilesDown = (height + TileSize - 1) / TileSize;
            _pixelListData ??= new GraphicsBuffer(GraphicsBuffer.Target.Raw, VgScene.MaximumMaterialBins * 3, 4)
            {
                name = "Looga VG Pixel List Data"
            };
            _frame.EnsurePixelList(width * height);
            RenderTexture bins = shared ? _shadeBins : _pixelBins;
            PixelListsSampler.Begin(cmd);
            BindGroupStores(cmd, width * height);
            cmd.SetComputeBufferParam(_classifyShader, _pixelListClearKernel, PixelListDataId, _pixelListData);
            cmd.DispatchCompute(_classifyShader, _pixelListClearKernel, VgScene.MaximumMaterialBins / 64, 1, 1);

            cmd.SetComputeTextureParam(_classifyShader, _pixelListCountKernel, PixelBinsReadId, bins);
            cmd.SetComputeBufferParam(_classifyShader, _pixelListCountKernel, PixelListDataId, _pixelListData);
            cmd.DispatchCompute(_classifyShader, _pixelListCountKernel, tilesAcross, tilesDown, 1);

            cmd.SetComputeBufferParam(_classifyShader, _pixelListPrefixKernel, PixelListDataId, _pixelListData);
            cmd.SetComputeBufferParam(_classifyShader, _pixelListPrefixKernel, BinDispatchId, BinDispatch);
            cmd.DispatchCompute(_classifyShader, _pixelListPrefixKernel, 1, 1, 1);

            cmd.SetComputeTextureParam(_classifyShader, _pixelListScatterKernel, PixelBinsReadId, bins);
            cmd.SetComputeBufferParam(_classifyShader, _pixelListScatterKernel, PixelListDataId, _pixelListData);
            cmd.SetComputeBufferParam(_classifyShader, _pixelListScatterKernel, PixelListId, _frame.PixelList);
            cmd.DispatchCompute(_classifyShader, _pixelListScatterKernel, tilesAcross, tilesDown, 1);
            PixelListsSampler.End(cmd);
        }

        /// <summary>
        /// Records which pixels shade and which take the values of a neighbor (<see cref="ShadeBins"/>). Call it after
        /// RecordClassify and before RecordPixelLists. pixelsPerShade: 2 or 4 pixels of a 2 x 2 block. depth: the largest
        /// difference of the depth in one surface, relative to the depth.
        /// </summary>
        public void RecordSharing(CommandBuffer cmd, RenderTargetIdentifier visibility, GraphicsBuffer placeholderBuffer,
            int width, int height, int pixelsPerShade, int frame, float depth, float contrast = 0f, Camera camera = null,
            Matrix4x4 inverseViewProjection = default)
        {
            EnsureBins(ref _shadeBins, width, height, "Looga VG Shade Bins");
            SharingSampler.Begin(cmd);
            // The contrast rule: the finished picture of the last render of this view (LoogaPreviousPicture). Without it (the
            // temporal pass did not run then), no pixel shares (y = 0), so a missing picture never joins pixels of different color.
            bool picture = LoogaSoft.Instancing.LoogaPreviousPicture.TryGet(camera, out RTHandle color,
                out Matrix4x4 previousViewProjection, out GraphicsBuffer exposure, out int pictureFrame) &&
                pictureFrame >= PreviousFrame;
            bool contrastOn = contrast > 0f;
            cmd.SetComputeVectorParam(_classifyShader, ShareContrastId, new Vector4(contrastOn ? contrast / 255f : 0f,
                picture ? 1f : 0f, width, height));
            cmd.SetComputeMatrixParam(_classifyShader, ShareInverseViewProjId, inverseViewProjection);
            cmd.SetComputeMatrixParam(_classifyShader, SharePreviousViewProjId, previousViewProjection);
            cmd.SetComputeTextureParam(_classifyShader, _shareKernel, PreviousPictureId,
                contrastOn && picture ? color : (RenderTargetIdentifier)Texture2D.blackTexture);
            s_NoExposure ??= new GraphicsBuffer(GraphicsBuffer.Target.Structured, 1, 16) { name = "Looga VG No Exposure" };
            cmd.SetComputeBufferParam(_classifyShader, _shareKernel, PreviousExposureId,
                contrastOn && picture ? exposure : s_NoExposure);
            SetInts(cmd, _classifyShader, ShareId, pixelsPerShade, frame, SystemInfo.usesReversedZBuffer ? 1 : 0, 0);
            cmd.SetComputeFloatParam(_classifyShader, ShareDepthId, depth);
            SetListLayout(cmd, _classifyShader);
            cmd.SetComputeBufferParam(_classifyShader, _shareKernel, VisibleId, _frame.Visible);
            cmd.SetComputeTextureParam(_classifyShader, _shareKernel, VisibilityTextureId, visibility);
            cmd.SetComputeBufferParam(_classifyShader, _shareKernel, VisibilityBufferId, VisibilityBuffer ?? placeholderBuffer);
            cmd.SetComputeTextureParam(_classifyShader, _shareKernel, PixelBinsReadId, _pixelBins);
            cmd.SetComputeTextureParam(_classifyShader, _shareKernel, ShadeBinsId, _shadeBins);
            cmd.DispatchCompute(_classifyShader, _shareKernel, (width + 15) / 16, (height + 15) / 16, 1);
            SharingSampler.End(cmd);
        }

        private static readonly ProfilingSampler SharingSampler = new("Looga VG Shared Shading");
        private static readonly int ShareContrastId = Shader.PropertyToID("_VgShareContrast");
        private static readonly int ShareInverseViewProjId = Shader.PropertyToID("_VgShareInverseViewProj");
        private static readonly int SharePreviousViewProjId = Shader.PropertyToID("_VgSharePreviousViewProj");
        private static readonly int PreviousPictureId = Shader.PropertyToID("_VgPreviousPicture");
        private static readonly int PreviousExposureId = Shader.PropertyToID("_VgPreviousExposure");
        // The exposure buffer of sharing without the contrast rule (the kernel declares it).
        private static GraphicsBuffer s_NoExposure;
        private static readonly ProfilingSampler PixelListsSampler = new("Looga VG Pixel Binning");

        /// <summary>True when the view can classify tiles (the classification shader exists).</summary>
        public bool CanClassify => _classifyShader != null;

        /// <summary>Binds the scene buffers and the visible lists for the shadow caster draws of the view (tools).</summary>
        public void BindForShadowDraws(CommandBuffer cmd, VgScene scene)
        {
            cmd.SetGlobalBuffer(MaterialBinsId, scene.MaterialBins ?? _noMaterialBins);
            cmd.SetGlobalBuffer(MeshRowsId, scene.MeshData);
            cmd.SetGlobalBuffer(MeshTableRowsId, scene.MeshTable);
            scene.BindInstances(cmd);
            cmd.SetGlobalBuffer(VisibleId, _frame.Visible);
            cmd.SetGlobalInt(MaxVisibleId, ListCapacity);
            cmd.SetGlobalInt(MaxBricksId, BrickCapacity);
            cmd.SetGlobalInt(FirstBrickListId, _frame.FirstBrickList);
            cmd.SetGlobalVectorArray(ListRangesId, _listRanges);
            cmd.SetGlobalInt(ListLayoutId, VgFrameBuffers.PerListCapacities ? 1 : 0);
            cmd.SetGlobalInt(TriangleEntriesId, _frame.TriangleEntries);
        }

        /// <summary>Binds the scene buffers and the visible lists for the shadow caster draws of the view.</summary>
        public void BindForShadowDraws(RasterCommandBuffer cmd, VgScene scene)
        {
            cmd.SetGlobalBuffer(MaterialBinsId, scene.MaterialBins ?? _noMaterialBins);
            cmd.SetGlobalBuffer(MeshRowsId, scene.MeshData);
            cmd.SetGlobalBuffer(MeshTableRowsId, scene.MeshTable);
            scene.BindInstances(cmd);
            cmd.SetGlobalBuffer(VisibleId, _frame.Visible);
            cmd.SetGlobalInt(MaxVisibleId, ListCapacity);
            cmd.SetGlobalInt(MaxBricksId, BrickCapacity);
            cmd.SetGlobalInt(FirstBrickListId, _frame.FirstBrickList);
            cmd.SetGlobalVectorArray(ListRangesId, _listRanges);
            cmd.SetGlobalInt(ListLayoutId, VgFrameBuffers.PerListCapacities ? 1 : 0);
            cmd.SetGlobalInt(TriangleEntriesId, _frame.TriangleEntries);
        }

        /// <summary>Binds the scene and view buffers for the shaders of the view's draws.</summary>
        public void BindForDraws(CommandBuffer cmd, VgScene scene)
        {
            cmd.SetGlobalBuffer(MeshRowsId, scene.MeshData);
            cmd.SetGlobalBuffer(MeshTableRowsId, scene.MeshTable);
            scene.BindInstances(cmd);
            cmd.SetGlobalBuffer(VisibleId, _frame.Visible);
            cmd.SetGlobalInt(MaxVisibleId, ListCapacity);
            cmd.SetGlobalInt(MaxBricksId, BrickCapacity);
            cmd.SetGlobalInt(FirstBrickListId, _frame.FirstBrickList);
            cmd.SetGlobalVectorArray(ListRangesId, _listRanges);
            cmd.SetGlobalInt(ListLayoutId, VgFrameBuffers.PerListCapacities ? 1 : 0);
            cmd.SetGlobalInt(TriangleEntriesId, _frame.TriangleEntries);
            cmd.SetGlobalMatrix(BrickInverseViewProjId, _rasterInverseViewProjection);
            cmd.SetGlobalVector(BrickRasterSizeId, _rasterSize);
            cmd.SetGlobalBuffer(MaterialBinsId, scene.MaterialBins ?? _noMaterialBins);
            cmd.SetGlobalBuffer(BinDataId, BinData);
            cmd.SetGlobalBuffer(BinTilesId, _frame.BinTiles ?? _noBinTiles);
        }

        private float _windTime;
        private int _windFrame = -1;

        /// <summary>The still shadows of the camera while it moves fast (VgCameraRenderer.HoldShadowsWhenFast).</summary>
        public VgShadowHold ShadowHold { get; } = new();

        /// <summary>
        /// Moves the wind clock of the camera to the time of this frame and returns the time of its last frame. A camera that
        /// renders again in the same frame, and the first frame, get the given time (no motion), as URP does.
        /// </summary>
        public float AdvanceWind(float time)
        {
            if (_windFrame == Time.frameCount) return time;

            float previous = _windFrame < 0 ? time : _windTime;
            _windTime = time;
            _windFrame = Time.frameCount;
            return previous;
        }

        public void Dispose()
        {
            IsDisposed = true;
            ReleaseDeform();
            ReleaseBrickPlaces();
            _noMask.Release();
            _noPageMasks.Release();
            _noPageMarks.Release();
            _noBinTiles.Release();
            _noMaterialBins.Release();
            DrawArguments.Release();
            SelectArguments.Release();
            _maskedBinData.Release();
            _maskedBinArguments.Release();
            _maskedBinDispatch.Release();
            _maskedBinFlags.Release();
            _brickBinFlags?.Release();
            _brickBinFlags = null;
            _brickLarge?.Release();
            _brickLarge = null;
            _spans?.Release();
            _spans = null;
            _nodes?.Release();
            _nodes = null;
            _candidates?.Release();
            _candidates = null;
            if (_levelArguments != null)
            {
                _levelArguments[0].Release();
                _levelArguments[1].Release();
                _levelArguments = null;
            }
            _brickLargeArgs?.Release();
            _brickLargeArgs = null;
            _brickIndexedArguments?.Release();
            _brickIndexedArguments = null;
            _brickGroupDispatch?.Release();
            _brickGroupDispatch = null;
            _brickGroups?.Release();
            _brickGroups = null;
            _brickSetups?.Release();
            _brickSetups = null;
            _brickSetupCapacity = 0;
            s_NoBrickSetups?.Release();
            s_NoBrickSetups = null;
            // A later view creates the shared placeholders again when it needs them.
            s_NoExposure?.Release();
            s_NoExposure = null;
            s_NoBrickPlaces?.Release();
            s_NoBrickPlaces = null;
            s_NoDeform?.Release();
            s_NoDeform = null;
            ReleaseBins(ref _pixelBins);
            ReleaseBins(ref _shadeBins);
            ReleaseBins(ref _shadowPoses);
            _pixelListData?.Release();
            _pixelListData = null;
            ReleaseGroupTable();
            _rasterBins?.Release();
            _rasterBins = null;
            _rasterBinArgs?.Release();
            _rasterBinArgs = null;
            _rasterBinEntries?.Release();
            _rasterBinEntries = null;
            _noBrickBinFlags?.Release();
            _noBrickBinFlags = null;
            Statistics.Release();
            BinData.Release();
            BinArguments.Release();
            BinDispatch.Release();
            if (_hzb != null)
            {
                _hzb.Release();
                UnityEngine.Object.DestroyImmediate(_hzb);
            }
        }

        #region Helpers
        // The list layout of the visible lists (LoogaVgData.hlsl VgListStart): the first entry and the capacity of each
        // list, the entries of the triangle lists and the first brick list. _VgMaxVisible and _VgMaxBricks stay for the
        // shaders that do not read the per-list layout.
        internal void SetListLayout(CommandBuffer cmd, ComputeShader shader)
        {
            cmd.SetComputeIntParam(shader, MaxVisibleId, ListCapacity);
            cmd.SetComputeIntParam(shader, MaxBricksId, BrickCapacity);
            cmd.SetComputeIntParam(shader, FirstBrickListId, _frame.FirstBrickList);
            cmd.SetComputeVectorArrayParam(shader, ListRangesId, _listRanges);
            cmd.SetComputeIntParam(shader, ListLayoutId, VgFrameBuffers.PerListCapacities ? 1 : 0);
            cmd.SetComputeIntParam(shader, TriangleEntriesId, _frame.TriangleEntries);
        }

        private void SetPhase(CommandBuffer cmd, int phase, bool occlusion)
        {
            cmd.SetComputeIntParam(_shader, PhaseId, phase);
            // The shader is shared with views of another list layout (camera and shadow views).
            SetInts(cmd, _shader, MaskedListsId, _frame.MaskedList(0), _frame.MaskedList(1));
            SetInts(cmd, _shader, BrickListsId, _frame.BrickList(0), _frame.BrickList(1));
            cmd.SetComputeIntParam(_shader, MaxPartInstancesId, _frame.PartInstanceCapacity);
            // The main pass tests against the previous frame's pyramid, the post pass against this frame's (RecordHzb
            // stores the view projection of the pyramid).
            cmd.SetComputeMatrixParam(_shader, HzbViewProjId, _hzbViewProjection);
            cmd.SetComputeVectorParam(_shader, HzbSizeId, new Vector4(_hzb.width, _hzb.height, _hzb.mipmapCount,
                occlusion ? 1f : 0f));
        }

        private void SetHzbSizes(CommandBuffer cmd, int sourceWidth, int sourceHeight, int targetWidth, int targetHeight)
        {
            SetInts(cmd, _shader, HzbSizesId, sourceWidth, sourceHeight, targetWidth, targetHeight);
        }

        // The culling planes of the view into _planeData. Returns the plane count.
        private int SetPlanes(in VgViewParameters view)
        {
            if (view.Planes == null)
            {
                GeometryUtility.CalculateFrustumPlanes(view.CullingMatrix, _planes);
                for (int index = 0; index < _planes.Length; index++)
                {
                    _planeData[index] = new Vector4(_planes[index].normal.x, _planes[index].normal.y,
                        _planes[index].normal.z, _planes[index].distance);
                }
                return _planes.Length;
            }

            int count = Math.Min(view.PlaneCount, MaximumPlanes);
            for (int index = 0; index < count; index++)
            {
                Plane plane = view.Planes[view.PlaneOffset + index];
                _planeData[index] = new Vector4(plane.normal.x, plane.normal.y, plane.normal.z, plane.distance);
            }
            return count;
        }

        // The pyramid is half the target size, 1 x 1 without occlusion. A new size starts with no valid pyramid.
        private void EnsureHzb(in VgViewParameters view)
        {
            int width = view.Occlusion ? Math.Max(1, view.Width / 2) : 1;
            int height = view.Occlusion ? Math.Max(1, view.Height / 2) : 1;
            if (_hzb != null && _hzb.width == width && _hzb.height == height) return;

            if (_hzb != null)
            {
                _hzb.Release();
                UnityEngine.Object.DestroyImmediate(_hzb);
            }
            _hzb = new RenderTexture(width, height, 0, RenderTextureFormat.RFloat, RenderTextureReadWrite.Linear)
            {
                name = "Looga VG Hi-Z",
                useMipMap = true,
                autoGenerateMips = false,
                enableRandomWrite = true,
                filterMode = FilterMode.Point,
                hideFlags = HideFlags.HideAndDontSave
            };
            _hzb.Create();
            _hzbValid = false;
        }

        // CommandBuffer.SetComputeIntParams with separate values allocates an array for each call (per view and frame).
        // The command buffer copies the values, so one array of each size serves every call. The value count must
        // match the shader variable (uint2 or uint4).
        private static readonly int[] Ints2 = new int[2];
        private static readonly int[] Ints4 = new int[4];

        private static void SetInts(CommandBuffer cmd, ComputeShader shader, int id, int x, int y)
        {
            Ints2[0] = x;
            Ints2[1] = y;
            cmd.SetComputeIntParams(shader, id, Ints2);
        }

        private static void SetInts(CommandBuffer cmd, ComputeShader shader, int id, int x, int y, int z, int w)
        {
            Ints4[0] = x;
            Ints4[1] = y;
            Ints4[2] = z;
            Ints4[3] = w;
            cmd.SetComputeIntParams(shader, id, Ints4);
        }

        // The post cull: the ranges, the chunks and the instances that the main pass found behind the last pyramid, against this
        // frame's. The visible instances are those of the post selection.
        private void RecordPostCull(CommandBuffer cmd, VgScene scene)
        {
            cmd.SetComputeBufferParam(_shader, _cullPostKernel, ChunksId, scene.ChunkRecords ?? _noMask);
            cmd.SetComputeBufferParam(_shader, _cullPostKernel, ChunkSlotsId, scene.ChunkSlotBuffer ?? _noMask);
            BindKernel(cmd, _cullPostKernel, scene);
            // The cull reads its dispatch arguments through a read-only binding.
            cmd.SetComputeBufferParam(_shader, _cullPostKernel, VisibleRangesReadId, _frame.VisibleRanges);
            cmd.DispatchCompute(_shader, _cullPostKernel, _frame.VisibleRanges, 16);
            // The arguments of the scan of meshes without a cluster hierarchy (RecordSelect).
            if (scene.HierarchyLevels == 0 || _candidatesKernel < 0) Dispatch(cmd, _prepareKernel, scene, 1);
        }

        // The range cull: the visible ranges and the visible instance chunks (the first chunks of the scene, 0 for none), then
        // one group for each of them culls its slots into the same instance lists as the instance cull.
        // step: 0 = the ranges and chunks, 1 = the dispatch of their slots, 2 = the slots.
        private void RecordRangeCullStep(CommandBuffer cmd, VgScene scene, int chunks, int step)
        {
            cmd.SetComputeIntParam(_shader, ChunkCountId, chunks);
            if (step == 0)
            {
                cmd.SetComputeFloatParam(_shader, ChunkGrowthId, scene.Wind.LargestGrowth);
                cmd.SetComputeBufferParam(_shader, _rangeCullKernel, ChunksId, scene.ChunkRecords ?? _noMask);
                Dispatch(cmd, _rangeCullKernel, scene, (scene.RangeHighWater + chunks + 63) / 64);
                return;
            }
            if (step == 1)
            {
                Dispatch(cmd, _prepareRangeSlotsKernel, scene, 1);
                return;
            }
            cmd.SetComputeBufferParam(_shader, _rangeSlotsKernel, ChunkSlotsId, scene.ChunkSlotBuffer ?? _noMask);
            // The slot cull reads its dispatch arguments through a read-only binding.
            BindKernel(cmd, _rangeSlotsKernel, scene);
            cmd.SetComputeBufferParam(_shader, _rangeSlotsKernel, VisibleRangesReadId, _frame.VisibleRanges);
            cmd.DispatchCompute(_shader, _rangeSlotsKernel, _frame.VisibleRanges, 0);
        }

        private void Dispatch(CommandBuffer cmd, int kernel, VgScene scene, int groups)
        {
            BindKernel(cmd, kernel, scene);
            cmd.DispatchCompute(_shader, kernel, groups, 1, 1);
        }

        private void BindKernel(CommandBuffer cmd, int kernel, VgScene scene)
        {
            cmd.SetComputeBufferParam(_shader, kernel, MeshRowsId, scene.MeshData);
            cmd.SetComputeBufferParam(_shader, kernel, MeshTableRowsId, scene.MeshTable);
            scene.BindInstances(cmd, _shader, kernel);
            cmd.SetComputeBufferParam(_shader, kernel, DrawArgumentsId, DrawArguments);
            cmd.SetComputeBufferParam(_shader, kernel, SelectArgumentsId, SelectArguments);
            cmd.SetComputeBufferParam(_shader, kernel, VisibleInstancesId, _frame.VisibleInstances);
            cmd.SetComputeBufferParam(_shader, kernel, PostInstancesId, _frame.PostInstances);
            cmd.SetComputeBufferParam(_shader, kernel, VisibleRangesId, _frame.VisibleRanges);
            cmd.SetComputeBufferParam(_shader, kernel, DeferredClustersId, _frame.DeferredClusters);
            cmd.SetComputeBufferParam(_shader, kernel, PartInstancesId, _frame.PartInstances);
            // The masked slots of each material set (ClusterList, LoogaVgCull.compute).
            cmd.SetComputeBufferParam(_shader, kernel, MaterialBinsId, scene.MaterialBins ?? _noMaterialBins);
            cmd.SetComputeBufferParam(_shader, kernel, VisibleId, _frame.Visible);
            cmd.SetComputeBufferParam(_shader, kernel, StatisticsId, Statistics);
            cmd.SetComputeBufferParam(_shader, kernel, ShadowMaskId, _shadowMask ?? _noMask);
            cmd.SetComputeBufferParam(_shader, kernel, SpansId, Spans);
            cmd.SetComputeIntParam(_shader, SpanCapacityId, SpanCapacity);
            cmd.SetComputeBufferParam(_shader, kernel, PageMasksId, _pageMasks ?? _noPageMasks);
            cmd.SetComputeBufferParam(_shader, kernel, PageRectsId, _pageRects ?? _noPageMasks);
            cmd.SetComputeBufferParam(_shader, kernel, PageMarksId, _pageMarks ?? _noPageMarks);
            cmd.SetComputeBufferParam(_shader, kernel, PageOccludersId, _pageOccluders ?? _noPageMasks);
            cmd.SetComputeBufferParam(_shader, kernel, PageBoundsId, _pageBounds ?? _noPageMasks);
            cmd.SetComputeTextureParam(_shader, kernel, HzbId, _hzb);
            // The wind state of each instance: the culling grows the bounds of moving wind instances (VgWindReach).
            scene.Wind.Bind(cmd, _shader, kernel);
            // The geometry streaming feedback: used page slots and requests of the cut (SelectCluster).
            scene.BindStreaming(cmd, _shader, kernel);
        }
        #endregion
    }
}
