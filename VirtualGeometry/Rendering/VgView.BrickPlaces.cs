using System;
using UnityEngine;
using UnityEngine.Rendering;

namespace LoogaSoft.VirtualGeometry
{
    // The brick placements of the camera brick raster (LoogaVgRaster.compute VgRasterBricks, LoogaVgWind.hlsl
    // VgPlacedBrickInstance). The raster places each brick of a wind instance once, but the classification and the
    // resolve placed it again for each of its pixels (Kubera World 2026-12-20, 4K: 0.2 ms of the compute shading at north2
    // and main, and the same work in the classification). The raster now keeps the packed move of each brick (16 bytes,
    // LoogaVgWind.hlsl VgPackBrickMove), and both read it. The buffer grows from a readback of the bricks that a frame
    // asked for; until then the bricks past the capacity are placed for each pixel as before.
    internal sealed partial class VgView
    {
        // The header bytes and the bytes of one brick (LoogaVgWind.hlsl VG_BRICK_PLACE_HEADER_BYTES,
        // VG_BRICK_PLACE_BYTES) and the first and largest capacity.
        private const int BrickPlaceHeaderBytes = 16;
        private const int BrickPlaceBytes = 16;
        private const int InitialBrickPlaces = 1 << 16;
        private const int MaximumBrickPlaces = 1 << 22;
        // As the vertex pre-pass: smaller again after this many readbacks in a row needed less than this share.
        private const int BrickPlaceShrinkReadbacks = 120;
        private const float BrickPlaceShrinkShare = 0.6f;

        private static readonly int BrickPlacesId = Shader.PropertyToID("_VgBrickPlaces");
        private static readonly int BrickPlaceBaseId = Shader.PropertyToID("_VgBrickPlaceBase");
        private static readonly int BrickPlacesOnId = Shader.PropertyToID("_VgBrickPlacesOn");
        private static readonly int BrickPlacesWriteId = Shader.PropertyToID("_VgBrickPlacesWrite");
        private static readonly int BrickPlaceBaseWriteId = Shader.PropertyToID("_VgBrickPlaceBaseWrite");
        private static readonly int BrickPlaceCapacityId = Shader.PropertyToID("_VgBrickPlaceCapacity");

        private GraphicsBuffer _brickPlaces;
        private GraphicsBuffer _brickPlaceBase;
        private int _brickPlaceCapacity;
        private int _brickPlaceNeed;
        private bool _brickPlacePending;
        private int _brickPlaceLowReadbacks;
        // True after a brick raster of this frame wrote placements (until BindBrickPlacesForResolve).
        private bool _brickPlacesWritten;
        private static GraphicsBuffer s_NoBrickPlaces;

        /// <summary>The bricks that the placement buffer holds (0 before the first raster with placements).</summary>
        internal int BrickPlaceCapacity => _brickPlaceCapacity;

        /// <summary>The bricks that the last read frame asked for.</summary>
        internal int BrickPlaceNeed => _brickPlaceNeed;

        /// <summary>
        /// Binds the placement buffers for the brick raster of a pass (0 main, 1 post). The main pass clears the brick
        /// count. With <see cref="VgCameraRenderer.BrickPlacements"/> off, the raster writes none.
        /// </summary>
        private void BindBrickPlaces(CommandBuffer cmd, int pass)
        {
            bool on = VgCameraRenderer.BrickPlacements;
            if (on)
            {
                EnsureBrickPlaces(pass == 0);
                if (pass == 0)
                {
                    cmd.SetBufferData(_brickPlaces, ZeroWord, 0, 0, 1);
                }
                _brickPlacesWritten = true;
            }
            GraphicsBuffer noPlaces = NoBrickPlaces();
            cmd.SetComputeIntParam(_rasterShader, BrickPlaceCapacityId, on ? _brickPlaceCapacity : 0);
            cmd.SetComputeBufferParam(_rasterShader, _brickKernel, BrickPlacesWriteId, on ? _brickPlaces : noPlaces);
            cmd.SetComputeBufferParam(_rasterShader, _brickKernel, BrickPlaceBaseWriteId,
                on ? _brickPlaceBase : noPlaces);
        }

        /// <summary>
        /// Binds the placements of this frame for the classification and the resolve of the view, and asks for the
        /// brick count of the frame (one request at a time). Call after the last pass of the visibility; the next
        /// visibility pass turns them off again (<see cref="UnbindBrickPlaces"/>).
        /// </summary>
        public void BindBrickPlacesForResolve(CommandBuffer cmd)
        {
            if (!_brickPlacesWritten) return;

            _brickPlacesWritten = false;
            cmd.SetGlobalBuffer(BrickPlacesId, _brickPlaces);
            cmd.SetGlobalBuffer(BrickPlaceBaseId, _brickPlaceBase);
            cmd.SetGlobalInteger(BrickPlacesOnId, 1);
            _storedBricks = _brickPlaceCapacity;
            if (_brickPlacePending || !SystemInfo.supportsAsyncGPUReadback) return;

            _brickPlacePending = true;
            cmd.RequestAsyncReadback(_brickPlaces, 4, 0, OnBrickPlaceReadback);
        }

        /// <summary>
        /// Binds empty placement buffers and turns the placements off for the classification and the resolve.
        /// </summary>
        internal static void UnbindBrickPlaces(CommandBuffer cmd)
        {
            GraphicsBuffer noPlaces = NoBrickPlaces();
            cmd.SetGlobalInteger(BrickPlacesOnId, 0);
            cmd.SetGlobalBuffer(BrickPlacesId, noPlaces);
            cmd.SetGlobalBuffer(BrickPlaceBaseId, noPlaces);
        }

        private static GraphicsBuffer NoBrickPlaces()
        {
            s_NoBrickPlaces ??= new GraphicsBuffer(GraphicsBuffer.Target.Raw, BrickPlaceHeaderBytes / 4, 4)
            {
                name = "Looga VG No Brick Places"
            };
            return s_NoBrickPlaces;
        }

        private void OnBrickPlaceReadback(AsyncGPUReadbackRequest request)
        {
            _brickPlacePending = false;
            if (IsDisposed || request.hasError) return;

            _brickPlaceNeed = (int)Math.Min(request.GetData<uint>()[0], int.MaxValue);
            _brickPlaceLowReadbacks = _brickPlaceNeed < _brickPlaceCapacity * BrickPlaceShrinkShare
                ? _brickPlaceLowReadbacks + 1
                : 0;
        }

        // The placement buffer at the capacity that the last read frame needed (a tenth more), smaller again after a long
        // run of smaller needs, and one base word for each entry of the visible lists. resize: only
        // before the main pass, so the resolve finds the placements of both passes.
        private void EnsureBrickPlaces(bool resize)
        {
            int capacity = Math.Max(_brickPlaceCapacity, InitialBrickPlaces);
            if (resize && (_brickPlaceNeed > capacity || _brickPlaceLowReadbacks >= BrickPlaceShrinkReadbacks))
            {
                capacity = Math.Clamp(_brickPlaceNeed + _brickPlaceNeed / 10, InitialBrickPlaces, MaximumBrickPlaces);
                _brickPlaceLowReadbacks = 0;
            }
            if (_brickPlaces == null || capacity != _brickPlaceCapacity)
            {
                _brickPlaces?.Release();
                _brickPlaceCapacity = capacity;
                int words = (BrickPlaceHeaderBytes + capacity * BrickPlaceBytes) / 4;
                _brickPlaces = new GraphicsBuffer(GraphicsBuffer.Target.Raw, words, 4)
                {
                    name = "Looga VG Brick Places"
                };
            }
            int baseWords = Math.Max(_frame.Entries, 1);
            if (_brickPlaceBase == null || resize && _brickPlaceBase.count != baseWords)
            {
                _brickPlaceBase?.Release();
                _brickPlaceBase = new GraphicsBuffer(GraphicsBuffer.Target.Raw, baseWords, 4)
                {
                    name = "Looga VG Brick Place Bases"
                };
            }
        }

        private void ReleaseBrickPlaces()
        {
            _brickPlaces?.Release();
            _brickPlaces = null;
            _brickPlaceBase?.Release();
            _brickPlaceBase = null;
            _brickPlaceCapacity = 0;
            _brickPlacesWritten = false;
        }
    }
}
