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
        // The opaque lists, and the masked lists after them (two for the two passes of a camera view, one for a shadow
        // view). The masked lists exist only while the scene has masked materials.
        private readonly int _baseLists;
        private readonly int _maskedLists;
        private int _listCount;

        /// <summary>
        /// The largest capacity of one visible cluster list. A visibility pixel keeps the visible entry plus one in
        /// 25 bits (LoogaVgData.hlsl), and the entries of all lists must fit.
        /// </summary>
        public const int MaximumListCapacity = ((1 << 25) - 1) / VgView.ListCount;

        private GraphicsBuffer _visible;
        private GraphicsBuffer _deferredClusters;
        private GraphicsBuffer _visibleInstances;
        private GraphicsBuffer _postInstances;
        private GraphicsBuffer _rasterTarget;
        private GraphicsBuffer _tileMasks;
        private GraphicsBuffer _binTiles;

        /// <summary>The visible cluster lists of both passes: list * ListCapacity + entry, two words each.</summary>
        public GraphicsBuffer Visible => _visible;

        /// <summary>The clusters that the main pass deferred: two words each.</summary>
        public GraphicsBuffer DeferredClusters => _deferredClusters;

        public GraphicsBuffer VisibleInstances => _visibleInstances;
        public GraphicsBuffer PostInstances => _postInstances;

        /// <summary>The software raster target (two words per pixel). Null when no view uses the software raster.</summary>
        public GraphicsBuffer RasterTarget => _rasterTarget;

        public GraphicsBuffer TileMasks => _tileMasks;
        public GraphicsBuffer BinTiles => _binTiles;

        /// <summary>The capacity of each visible cluster list.</summary>
        public int ListCapacity { get; private set; }

        /// <summary>The capacity of the deferred cluster list.</summary>
        public int DeferredCapacity { get; private set; }

        /// <summary>The tile capacity of the tile list.</summary>
        public int TileCapacity { get; private set; }

        /// <summary>The bytes of all buffers.</summary>
        public long GpuBytes => Bytes(_visible) + Bytes(_deferredClusters) + Bytes(_visibleInstances) +
            Bytes(_postInstances) + Bytes(_rasterTarget) + Bytes(_tileMasks) + Bytes(_binTiles);

        /// <summary>Creates the buffers of views with the given number of opaque visible lists.</summary>
        public VgFrameBuffers(int listCount = VgView.ListCount)
        {
            _baseLists = listCount;
            _maskedLists = listCount == VgView.ListCount ? 2 : 1;
            _listCount = listCount;
        }

        /// <summary>The masked list of a pass (0 main, 1 post): after the opaque lists.</summary>
        public int MaskedList(int pass)
        {
            return _baseLists + Math.Min(pass, _maskedLists - 1);
        }

        /// <summary>
        /// Makes the cluster lists with the given capacities, with the masked lists when <paramref name="masked"/>.
        /// Other capacities make new buffers. With the masked lists, the entries of all lists still fit the pixel id.
        /// </summary>
        public void EnsureLists(int listCapacity, int deferredCapacity, bool masked = false)
        {
            int listCount = _baseLists + (masked ? _maskedLists : 0);
            listCapacity = Math.Clamp(listCapacity, 1, Math.Min(MaximumListCapacity, ((1 << 25) - 1) / listCount));
            deferredCapacity = Math.Max(1, deferredCapacity);
            if (_visible == null || ListCapacity != listCapacity || _listCount != listCount)
            {
                _visible?.Release();
                ListCapacity = listCapacity;
                _listCount = listCount;
                _visible = new GraphicsBuffer(GraphicsBuffer.Target.Raw, _listCount * listCapacity * 2, 4)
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

        /// <summary>Makes the visible and post instance lists for the given instance count, or larger.</summary>
        public void EnsureInstances(int instanceCount)
        {
            int instances = Math.Max(1024, instanceCount);
            if (_visibleInstances != null && _visibleInstances.count >= instances) return;

            _visibleInstances?.Release();
            _postInstances?.Release();
            _visibleInstances = new GraphicsBuffer(GraphicsBuffer.Target.Raw, instances, 4)
            {
                name = "Looga VG Visible Instances"
            };
            _postInstances = new GraphicsBuffer(GraphicsBuffer.Target.Raw, instances, 4)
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
            _deferredClusters?.Release();
            _visibleInstances?.Release();
            _postInstances?.Release();
            _rasterTarget?.Release();
            _tileMasks?.Release();
            _binTiles?.Release();
            _visible = null;
            _deferredClusters = null;
            _visibleInstances = null;
            _postInstances = null;
            _rasterTarget = null;
            _tileMasks = null;
            _binTiles = null;
            ListCapacity = 0;
            DeferredCapacity = 0;
            TileCapacity = 0;
        }

        /// <summary>The bytes of each buffer, for a memory report.</summary>
        public string Describe()
        {
            return $"lists {Mb(_visible)} ({_listCount} x {ListCapacity:N0}), deferred {Mb(_deferredClusters)} " +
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
