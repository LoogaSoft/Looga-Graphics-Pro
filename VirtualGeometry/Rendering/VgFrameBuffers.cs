using System;
using UnityEngine;

namespace LoogaSoft.VirtualGeometry
{
    /// <summary>
    /// The large GPU buffers that a view uses only inside one camera frame: the visible and post instance lists, the
    /// visible cluster lists, the deferred cluster list, the software raster target and the tile buffers of the
    /// material resolve. Cameras render one after another, so all views of a <see cref="VgCameraRenderer"/> share one
    /// set. Each buffer grows to the largest need of the views. Data that must stay from one frame to the next
    /// (the Hi-Z history) and the small per-camera results stay in <see cref="VgView"/>. A shadow view has its own set
    /// with the lists of one pass.
    /// </summary>
    internal sealed class VgFrameBuffers : IDisposable
    {
        // The opaque lists, the masked lists after them and the brick lists after those (two each for the two passes of
        // a camera view, one each for a shadow view). The masked lists exist only while the scene has masked materials or
        // bricks, the brick lists only while it has bricks, so a list keeps its number in every layout.
        private readonly int _baseLists;
        private readonly int _maskedLists;
        private readonly int _brickLists;
        private int _listCount;
        // The capacity and the first entry of each list (triangle lists: global entry; brick lists: from TriangleEntries).
        private readonly int[] _capacities = new int[MaximumLists];
        private readonly int[] _starts = new int[MaximumLists];

        /// <summary>
        /// True (default) gives each triangle list its own capacity (VgView, from VgCapacity.Lists). False gives all
        /// triangle lists the largest capacity and the shaders the uniform layout (a diagnosis switch).
        /// </summary>
        public static bool PerListCapacities { get; set; } = true;

        /// <summary>The most lists of a view: 8 pass lists, 2 masked lists and 2 brick lists (VgView.ArgumentLists).</summary>
        public const int MaximumLists = 12;

        /// <summary>The vectors of <see cref="GetListRanges"/> (two lists per vector, _VgListRanges).</summary>
        public const int ListRangeVectors = MaximumLists / 2;

        /// <summary>
        /// The entries of all triangle lists of a view: a triangle visibility pixel keeps the visible entry plus one in
        /// 24 bits, so its id stays below 2^31 and a brick pixel takes bit 31 (LoogaVgData.hlsl).
        /// </summary>
        public const int MaximumListEntries = (1 << 24) - 1;

        /// <summary>The largest capacity of one visible cluster list (the entries of all triangle lists must fit).</summary>
        public const int MaximumListCapacity = MaximumListEntries / VgView.ListCount;

        /// <summary>
        /// The largest capacity of one brick list (voxel clusters). A brick pixel id keeps the entry plus one in 23 bits
        /// and the brick of the voxel cluster in 7 bits (as the Nanite visibility id keeps the visible cluster in 25 bits).
        /// </summary>
        public const int MaximumBrickCapacity = (1 << 23) - 1;

        /// <summary>
        /// The words of a triangle list entry: instance slot, VgClusterId and the card record of an assembly part
        /// cluster plus one (0 = no card; LoogaVgData.hlsl VgEntryAddress).
        /// </summary>
        public const int TriangleEntryWords = 3;

        /// <summary>The words of a brick list entry: instance slot and VgClusterId.</summary>
        public const int BrickEntryWords = 2;

        private GraphicsBuffer _visible;
        private GraphicsBuffer _partInstances;
        private GraphicsBuffer _deferredClusters;
        private GraphicsBuffer _visibleInstances;
        private GraphicsBuffer _postInstances;
        private GraphicsBuffer _visibleRanges;
        // The words before the entries of the visible ranges (LoogaVgCull.compute VG_RANGE_LIST_BYTES).
        private const int VisibleRangeWords = 12;
        private GraphicsBuffer _rasterTarget;
        private GraphicsBuffer _tileMasks;
        private GraphicsBuffer _binTiles;
        private GraphicsBuffer _pixelList;
        private GraphicsBuffer _maskedBinEntries;

        /// <summary>
        /// The visible cluster lists of both passes: the triangle lists one after another, each with its own capacity
        /// (<see cref="TriangleEntryWords"/> each), then the brick lists of <see cref="BrickCapacity"/> entries each
        /// (<see cref="BrickEntryWords"/> each). <see cref="GetListRanges"/> gives the layout to the shaders.
        /// </summary>
        public GraphicsBuffer Visible => _visible;

        /// <summary>
        /// The part instances of an assembly pass (LoogaVgCull.compute VgSelectParts): instance slot and card record word.
        /// The main pass and the post pass use the list in turn.
        /// </summary>
        public GraphicsBuffer PartInstances => _partInstances;

        /// <summary>The capacity of <see cref="PartInstances"/>.</summary>
        public int PartInstanceCapacity { get; private set; }

        /// <summary>The clusters that the main pass deferred: two words each.</summary>
        public GraphicsBuffer DeferredClusters => _deferredClusters;

        public GraphicsBuffer VisibleInstances => _visibleInstances;
        public GraphicsBuffer PostInstances => _postInstances;

        /// <summary>
        /// The visible ranges of the main pass (LoogaVgCull.compute VgCullRanges): the dispatch of the range slot cull
        /// (three words), the count, then one word for each visible range.
        /// </summary>
        public GraphicsBuffer VisibleRanges => _visibleRanges;

        /// <summary>The software raster target (two words per pixel). Null when no view uses the software raster.</summary>
        public GraphicsBuffer RasterTarget => _rasterTarget;

        /// <summary>
        /// The masked raster bin entries (LoogaVgCull.compute VgMaskedBin*): <see cref="MaskedBinCapacity"/> words for
        /// each masked list (pass). Null until a view sorts its masked lists by bin.
        /// </summary>
        public GraphicsBuffer MaskedBinEntries => _maskedBinEntries;

        public GraphicsBuffer TileMasks => _tileMasks;
        public GraphicsBuffer BinTiles => _binTiles;

        /// <summary>
        /// The pixels of all material bins for the packed compute shading, one word each (LoogaVgClassify.compute
        /// VgPixelListScatter). Null until a view packs its shading pixels.
        /// </summary>
        public GraphicsBuffer PixelList => _pixelList;

        /// <summary>Makes room for a pixel list of the given number of pixels.</summary>
        public void EnsurePixelList(int pixels)
        {
            if (_pixelList != null && _pixelList.count >= pixels) return;

            _pixelList?.Release();
            _pixelList = new GraphicsBuffer(GraphicsBuffer.Target.Raw, pixels, 4) { name = "Looga VG Pixel List" };
        }

        /// <summary>The largest capacity of the visible cluster lists (the triangle lists).</summary>
        public int ListCapacity { get; private set; }

        /// <summary>The entries of all triangle lists (the brick lists follow them).</summary>
        public int TriangleEntries { get; private set; }

        /// <summary>The entries of all lists.</summary>
        public int Entries => TriangleEntries + Math.Max(0, _listCount - FirstBrickList) * BrickCapacity;

        /// <summary>The entries of each pass in the masked raster bin entries: the largest masked list capacity.</summary>
        public int MaskedBinCapacity { get; private set; }

        /// <summary>The capacity of a list (0 for a list that the layout does not have).</summary>
        public int GetListCapacity(int list) => list >= 0 && list < MaximumLists ? _capacities[list] : 0;

        /// <summary>
        /// The layout of the lists for the shaders (_VgListRanges): per list the first entry and the capacity, two lists
        /// per vector. The values stay below 2^24, so floats hold them exactly.
        /// </summary>
        public void GetListRanges(Vector4[] ranges)
        {
            for (int vector = 0; vector < ListRangeVectors && vector < ranges.Length; vector++)
            {
                ranges[vector] = new Vector4(_starts[vector * 2], _capacities[vector * 2], _starts[vector * 2 + 1],
                    _capacities[vector * 2 + 1]);
            }
        }

        /// <summary>The capacity of each brick list.</summary>
        public int BrickCapacity { get; private set; }

        /// <summary>The number of the first brick list: the brick lists are the last lists.</summary>
        public int FirstBrickList => _baseLists + _maskedLists;

        /// <summary>The capacity of the deferred cluster list.</summary>
        public int DeferredCapacity { get; private set; }

        /// <summary>The tile capacity of the tile list.</summary>
        public int TileCapacity { get; private set; }

        /// <summary>The bytes of all buffers.</summary>
        public long GpuBytes => Bytes(_visible) + Bytes(_partInstances) + Bytes(_deferredClusters) +
            Bytes(_visibleInstances) + Bytes(_postInstances) + Bytes(_visibleRanges) + Bytes(_rasterTarget) +
            Bytes(_tileMasks) + Bytes(_binTiles) + Bytes(_pixelList) + Bytes(_maskedBinEntries);

        /// <summary>Creates the buffers of views with the given number of opaque visible lists.</summary>
        public VgFrameBuffers(int listCount = VgView.ListCount)
        {
            _baseLists = listCount;
            _maskedLists = listCount == VgView.ListCount ? 2 : 1;
            _brickLists = _maskedLists;
            _listCount = listCount;
        }

        /// <summary>The masked list of a pass (0 main, 1 post): after the opaque lists.</summary>
        public int MaskedList(int pass)
        {
            return _baseLists + Math.Min(pass, _maskedLists - 1);
        }

        /// <summary>The brick list of a pass (0 main, 1 post): after the masked lists.</summary>
        public int BrickList(int pass)
        {
            return _baseLists + _maskedLists + Math.Min(pass, _brickLists - 1);
        }

        /// <summary>
        /// Makes the cluster lists with one capacity for all triangle lists (tools and tests). See the per-list overload.
        /// </summary>
        public void EnsureLists(int listCapacity, int deferredCapacity, int brickCapacity, bool masked = false,
            bool bricks = false)
        {
            Span<int> capacities = stackalloc int[MaximumLists];
            capacities.Fill(listCapacity);
            EnsureLists(capacities, deferredCapacity, brickCapacity, masked, bricks);
        }

        /// <summary>
        /// Makes the cluster lists with the given capacity of each triangle list (index = list number; a list past the
        /// span takes the last value), with the masked lists when <paramref name="masked"/> or <paramref name="bricks"/>,
        /// and the brick lists of <paramref name="brickCapacity"/> when <paramref name="bricks"/>. Other capacities make
        /// new buffers. The entries of the triangle lists still fit the pixel id.
        /// </summary>
        public void EnsureLists(ReadOnlySpan<int> listCapacities, int deferredCapacity, int brickCapacity,
            bool masked = false, bool bricks = false)
        {
            int triangleLists = _baseLists + (masked || bricks ? _maskedLists : 0);
            int listCount = triangleLists + (bricks ? _brickLists : 0);
            int listMaximum = Math.Min(MaximumListCapacity, MaximumListEntries / triangleLists);
            brickCapacity = bricks ? Math.Clamp(brickCapacity, 1, MaximumBrickCapacity) : 0;
            deferredCapacity = Math.Max(1, deferredCapacity);
            bool changed = _visible == null || BrickCapacity != brickCapacity || _listCount != listCount;
            for (int list = 0; list < MaximumLists; list++)
            {
                int capacity = 0;
                if (list < triangleLists)
                {
                    int wanted = listCapacities.Length == 0 ? 1 :
                        listCapacities[Math.Min(list, listCapacities.Length - 1)];
                    capacity = Math.Clamp(wanted, 1, listMaximum);
                }
                else if (list < listCount)
                {
                    capacity = brickCapacity;
                }
                changed |= capacity != _capacities[list];
                _capacities[list] = capacity;
            }
            if (changed)
            {
                _visible?.Release();
                BrickCapacity = brickCapacity;
                _listCount = listCount;
                int start = 0;
                int largest = 0;
                MaskedBinCapacity = 0;
                for (int list = 0; list < MaximumLists; list++)
                {
                    // The brick lists count from the end of the triangle lists.
                    if (list == triangleLists) start = 0;
                    _starts[list] = start;
                    start += _capacities[list];
                    if (list < triangleLists) largest = Math.Max(largest, _capacities[list]);
                    if (list >= _baseLists && list < triangleLists)
                    {
                        MaskedBinCapacity = Math.Max(MaskedBinCapacity, _capacities[list]);
                    }
                    if (list == triangleLists - 1) TriangleEntries = start;
                }
                ListCapacity = largest;
                long words = (long)TriangleEntries * TriangleEntryWords +
                    (long)(listCount - triangleLists) * brickCapacity * BrickEntryWords;
                _visible = new GraphicsBuffer(GraphicsBuffer.Target.Raw, (int)words, 4)
                {
                    name = "Looga VG Visible Clusters"
                };
            }
            if (_deferredClusters == null || DeferredCapacity != deferredCapacity)
            {
                _deferredClusters?.Release();
                DeferredCapacity = deferredCapacity;
                _deferredClusters = new GraphicsBuffer(GraphicsBuffer.Target.Raw, deferredCapacity * 2, 4)
                {
                    name = "Looga VG Deferred Clusters"
                };
            }
        }

        /// <summary>
        /// Makes the masked raster bin entries for the current list capacity: one list of entries for each masked list.
        /// </summary>
        public void EnsureMaskedBinEntries()
        {
            int entries = Math.Max(1, _maskedLists * Math.Max(MaskedBinCapacity, 1));
            if (_maskedBinEntries != null && _maskedBinEntries.count == entries) return;

            _maskedBinEntries?.Release();
            _maskedBinEntries = new GraphicsBuffer(GraphicsBuffer.Target.Raw, entries, 4)
            {
                name = "Looga VG Masked Bin Entries"
            };
        }

        /// <summary>
        /// Makes the part instance list with the given capacity (1 while the scene has no assembly: the selection kernels
        /// always bind it).
        /// </summary>
        public void EnsurePartInstances(int capacity)
        {
            capacity = Math.Max(1, capacity);
            if (_partInstances != null && PartInstanceCapacity == capacity) return;

            _partInstances?.Release();
            PartInstanceCapacity = capacity;
            _partInstances = new GraphicsBuffer(GraphicsBuffer.Target.Raw, capacity * 2, 4)
            {
                name = "Looga VG Part Instances"
            };
        }

        /// <summary>
        /// Makes the visible and post instance lists for the given instance count (instance and range slots), and the
        /// visible range list for the given range count, or larger. Only a view with occlusion writes the post list
        /// (<paramref name="post"/>).
        /// </summary>
        public void EnsureInstances(int instanceCount, int rangeCount, bool post = true)
        {
            int ranges = VisibleRangeWords + 2 * Math.Max(64, rangeCount);
            if (_visibleRanges == null || _visibleRanges.count < ranges)
            {
                _visibleRanges?.Release();
                _visibleRanges = new GraphicsBuffer(GraphicsBuffer.Target.IndirectArguments | GraphicsBuffer.Target.Raw,
                    ranges + ranges / 2, 4) { name = "Looga VG Visible Ranges" };
                // An empty dispatch until the first clear: a new buffer has undefined contents.
                _visibleRanges.SetData(new uint[] { 0u, 1u, 1u, 0u, 0u, 1u, 1u, 0u });
            }
            int instances = Math.Max(1024, instanceCount);
            if (_visibleInstances == null || _visibleInstances.count < instances)
            {
                _visibleInstances?.Release();
                _visibleInstances = new GraphicsBuffer(GraphicsBuffer.Target.Raw, instances, 4)
                {
                    name = "Looga VG Visible Instances"
                };
            }
            int postInstances = post ? instances : 1;
            if (_postInstances != null && _postInstances.count >= postInstances) return;

            _postInstances?.Release();
            _postInstances = new GraphicsBuffer(GraphicsBuffer.Target.Raw, postInstances, 4)
            {
                name = "Looga VG Post Instances"
            };
        }

        /// <summary>
        /// Makes the software raster target for the given pixel count, or larger: one 64-bit value for each pixel. A
        /// structured buffer, because DXC makes invalid SPIR-V for a 64-bit atomic on a raw buffer (Vulkan). The clear
        /// writes pixel pairs, so the count is even.
        /// </summary>
        public void EnsureRasterTarget(int pixels)
        {
            int count = pixels + (pixels & 1);
            if (_rasterTarget != null && _rasterTarget.count >= count) return;

            _rasterTarget?.Release();
            _rasterTarget = new GraphicsBuffer(GraphicsBuffer.Target.Structured, count, sizeof(ulong))
            {
                name = "Looga VG Software Raster"
            };
        }

        /// <summary>Releases the software raster target (no view uses the software raster).</summary>
        public void ReleaseRasterTarget()
        {
            _rasterTarget?.Release();
            _rasterTarget = null;
        }

        /// <summary>
        /// Makes the tile masks (mask words per tile) and the tile list with the given capacity, or larger.
        /// </summary>
        public void EnsureTileBuffers(int maskSize, int tileCapacity)
        {
            if (_tileMasks == null || _tileMasks.count < maskSize)
            {
                _tileMasks?.Release();
                _tileMasks = new GraphicsBuffer(GraphicsBuffer.Target.Raw, maskSize, 4) { name = "Looga VG Tile Masks" };
            }
            if (_binTiles == null || TileCapacity < tileCapacity)
            {
                _binTiles?.Release();
                TileCapacity = tileCapacity;
                _binTiles = new GraphicsBuffer(GraphicsBuffer.Target.Raw, tileCapacity, 4) { name = "Looga VG Bin Tiles" };
            }
        }

        public void Dispose()
        {
            _visible?.Release();
            _partInstances?.Release();
            _deferredClusters?.Release();
            _visibleInstances?.Release();
            _postInstances?.Release();
            _visibleRanges?.Release();
            _rasterTarget?.Release();
            _tileMasks?.Release();
            _binTiles?.Release();
            _pixelList?.Release();
            _maskedBinEntries?.Release();
            _visible = null;
            _partInstances = null;
            PartInstanceCapacity = 0;
            _deferredClusters = null;
            _visibleInstances = null;
            _postInstances = null;
            _visibleRanges = null;
            _rasterTarget = null;
            _tileMasks = null;
            _binTiles = null;
            _pixelList = null;
            _maskedBinEntries = null;
            ListCapacity = 0;
            TriangleEntries = 0;
            MaskedBinCapacity = 0;
            Array.Clear(_capacities, 0, _capacities.Length);
            Array.Clear(_starts, 0, _starts.Length);
            DeferredCapacity = 0;
            TileCapacity = 0;
        }

        /// <summary>The bytes of each buffer, for a memory report.</summary>
        public string Describe()
        {
            return $"lists {Mb(_visible)} ({_listCount} lists, {TriangleEntries:N0} triangle entries), deferred " +
                $"{Mb(_deferredClusters)} " +
                $"({DeferredCapacity:N0}), instances {Mb(_visibleInstances) + Mb(_postInstances):F1}, raster target " +
                $"{Mb(_rasterTarget)}, tiles {Mb(_tileMasks) + Mb(_binTiles):F1}";
        }

        private static double Mb(GraphicsBuffer buffer)
        {
            return Math.Round(Bytes(buffer) / 1048576.0, 1);
        }

        private static long Bytes(GraphicsBuffer buffer)
        {
            return buffer == null ? 0L : (long)buffer.count * buffer.stride;
        }
    }
}
