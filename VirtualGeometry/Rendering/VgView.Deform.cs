using System;
using UnityEngine;
using UnityEngine.Rendering;

namespace LoogaSoft.VirtualGeometry
{
    // The vertex pre-pass of the hardware bins of a camera pass (LoogaVgCull.compute VgPrepareDeform and
    // VgDeformVertices). The hardware raster runs the vertex function three times for each triangle (no vertex reuse),
    // and each run moved its vertex with the wind again and read the three corners for the two-sided test (Kubera World
    // 2026-12-19, 4K: wind 0.41 ms and the two-sided test 0.15 ms of 1.2 ms Hardware Bins). The pre-pass writes the world
    // position of each vertex of the hardware list clusters once, and VgVisibilityVertex reads it
    // (LoogaVgVisibility.hlsl). The vertex buffer grows from a readback of the vertices that a frame asked for; until then
    // the clusters past the capacity move their vertices in the vertex function as before.
    internal sealed partial class VgView
    {
        // The header bytes and the bytes of one vertex of the vertex buffer (LoogaVgCull.compute VG_DEFORM_HEADER_BYTES,
        // VG_DEFORM_VERTEX_BYTES) and its first capacity.
        private const int DeformHeaderBytes = 16;
        private const int DeformVertexBytes = 12;
        private const int InitialDeformVertices = 1 << 20;
        // The buffer shrinks to the need (with the growth margin) after this many readbacks in a row needed less than
        // DeformShrinkShare of it: the views of a session differ (Kubera World 2026-12-19: 6.4 M vertices north2, 12.7 M main).
        private const int DeformShrinkReadbacks = 120;
        private const float DeformShrinkShare = 0.6f;
        private static readonly ProfilingSampler DeformSampler = new("Looga VG Vertex Pre-pass");

        private static readonly int DeformedId = Shader.PropertyToID("_VgDeformed");
        private static readonly int DeformBaseId = Shader.PropertyToID("_VgDeformBase");
        private static readonly int DeformArgsId = Shader.PropertyToID("_VgDeformArgs");
        private static readonly int DeformArgsReadId = Shader.PropertyToID("_VgDeformArgsRead");
        private static readonly int DeformParametersId = Shader.PropertyToID("_VgDeformParameters");
        private static readonly int DeformEnabledId = Shader.PropertyToID("_VgDeformEnabled");
        private static readonly int DeformResolveId = Shader.PropertyToID("_VgDeformResolve");
        private static readonly int RasterDeformedId = Shader.PropertyToID("_VgRasterDeformed");
        private static readonly int DeformCapacityId = Shader.PropertyToID("_VgDeformCapacity");
        private static readonly int WindRasterArgsId = Shader.PropertyToID("_VgRasterWindArgs");
        private static readonly int WindRasterSourceArgsId = Shader.PropertyToID("_VgRasterWindSourceArgs");
        private static readonly int WindRasterSourceId = Shader.PropertyToID("_VgRasterWindSource");

        private int _prepareDeformKernel = -2;
        private int _deformKernel = -2;
        private GraphicsBuffer _deformed;
        private GraphicsBuffer _deformBase;
        private GraphicsBuffer _deformArgs;
        private GraphicsBuffer _windRasterArgs;
        private int _deformCapacity;
        private int _deformNeed;
        private bool _deformPending;
        private int _deformLowReadbacks;
        // The last pass of this frame whose vertices the pre-pass stored, or -1.
        private int _deformPass = -1;
        private static GraphicsBuffer s_NoDeform;

        /// <summary>The vertices that the vertex buffer of the pre-pass holds (0 before the first pre-pass).</summary>
        internal int DeformCapacity => _deformCapacity;

        /// <summary>The vertices that the last read frame asked for.</summary>
        internal int DeformNeed => _deformNeed;

        /// <summary>
        /// Records the vertex pre-pass of the hardware lists of a pass (0 main, 1 post) and binds its buffers for
        /// VgVisibilityVertex. False when the shader has no pre-pass kernels: then the vertex function moves every vertex.
        /// Call after the selection of the pass, before its hardware bins draw.
        /// </summary>
        public bool RecordDeform(CommandBuffer cmd, VgScene scene, int pass)
        {
            if (_prepareDeformKernel == -2)
            {
                bool found = _shader.HasKernel("VgDeformVertices");
                _prepareDeformKernel = found ? _shader.FindKernel("VgPrepareDeform") : -1;
                _deformKernel = found ? _shader.FindKernel("VgDeformVertices") : -1;
            }
            if (_deformKernel < 0) return false;

            _deformPass = pass;
            EnsureDeform(pass == 0);
            DeformSampler.Begin(cmd);
            Ints4[0] = _deformCapacity;
            Ints4[1] = pass * PassLists;
            Ints4[2] = _frame.MaskedList(pass);
            Ints4[3] = (pass == 0 ? 1 : 0) | (VgCameraRenderer.VertexPrepassWindOnly ? 0 : 2) |
                (VgCameraRenderer.VertexPrepassSoftwareList ? 0 : 4);
            cmd.SetComputeIntParams(_shader, DeformParametersId, Ints4);
            SetListLayout(cmd, _shader);
            cmd.SetComputeIntParam(_shader, MeshEntryWordsId, VgScene.MeshEntryWords);

            BindKernel(cmd, _prepareDeformKernel, scene);
            cmd.SetComputeBufferParam(_shader, _prepareDeformKernel, DeformedId, _deformed);
            cmd.SetComputeBufferParam(_shader, _prepareDeformKernel, DeformArgsId, _deformArgs);
            cmd.DispatchCompute(_shader, _prepareDeformKernel, 1, 1, 1);

            BindKernel(cmd, _deformKernel, scene);
            cmd.SetComputeBufferParam(_shader, _deformKernel, DeformedId, _deformed);
            cmd.SetComputeBufferParam(_shader, _deformKernel, DeformBaseId, _deformBase);
            cmd.SetComputeBufferParam(_shader, _deformKernel, DeformArgsReadId, _deformArgs);
            cmd.DispatchCompute(_shader, _deformKernel, _deformArgs, 0);
            DeformSampler.End(cmd);

            cmd.SetGlobalBuffer(DeformedId, _deformed);
            cmd.SetGlobalBuffer(DeformBaseId, _deformBase);
            cmd.SetGlobalInteger(DeformEnabledId, 1);
            return true;
        }

        /// <summary>
        /// Turns the pre-pass positions off for the vertex functions that draw after the hardware bins. readback: ask for
        /// the vertex count of the frame (after its last pass; one request at a time).
        /// </summary>
        public void EndDeform(CommandBuffer cmd, bool readback)
        {
            UnbindDeform(cmd);
            if (!readback || _deformed == null || _deformPending || !SystemInfo.supportsAsyncGPUReadback) return;

            _deformPending = true;
            cmd.RequestAsyncReadback(_deformed, 4, 0, OnDeformReadback);
        }

        /// <summary>
        /// Binds the pre-pass vertices of this frame for the resolve of the view (VgLoadTrianglePixel). Call after the last
        /// pass of the visibility; the next visibility pass turns them off again (UnbindDeform).
        /// </summary>
        public void BindDeformForResolve(CommandBuffer cmd)
        {
            if (_deformed == null) return;

            cmd.SetGlobalBuffer(DeformedId, _deformed);
            cmd.SetGlobalBuffer(DeformBaseId, _deformBase);
            cmd.SetGlobalInteger(DeformResolveId, 1);
            // Without the software lists some moved clusters are not in the store.
            _storedVertices = VgCameraRenderer.VertexPrepassSoftwareList ? _deformCapacity : 0;
        }

        /// <summary>
        /// Binds empty pre-pass buffers and turns the positions off for the vertex functions and the resolve (no pre-pass).
        /// </summary>
        internal static void UnbindDeform(CommandBuffer cmd)
        {
            EnsureNoDeform();
            cmd.SetGlobalInteger(DeformEnabledId, 0);
            cmd.SetGlobalInteger(DeformResolveId, 0);
            cmd.SetGlobalBuffer(DeformedId, s_NoDeform);
            cmd.SetGlobalBuffer(DeformBaseId, s_NoDeform);
        }

        // True when the pre-pass of this frame moved the vertices of the software list of a pass.
        private bool HasRasterDeform(int pass)
        {
            return pass <= _deformPass && _deformed != null && VgCameraRenderer.VertexPrepassSoftwareList;
        }

        // The stored vertices of a pass for a kernel of the software raster.
        private void BindDeformForRaster(CommandBuffer cmd, int kernel, int pass)
        {
            bool stored = HasRasterDeform(pass);
            if (!stored) EnsureNoDeform();
            cmd.SetComputeIntParam(_rasterShader, RasterDeformedId, stored ? 1 : 0);
            cmd.SetComputeIntParam(_rasterShader, DeformCapacityId, _deformCapacity);
            cmd.SetComputeBufferParam(_rasterShader, kernel, DeformedId, stored ? _deformed : s_NoDeform);
            cmd.SetComputeBufferParam(_rasterShader, kernel, DeformBaseId, stored ? _deformBase : s_NoDeform);
        }

        // The dispatch of the wind clusters that the pre-pass left out (VgRasterWindClusters): none when the store had room for
        // all vertices. source: the dispatch of all clusters.
        private GraphicsBuffer WriteWindRasterArgs(CommandBuffer cmd, GraphicsBuffer source, int offset)
        {
            _windRasterArgs ??= new GraphicsBuffer(GraphicsBuffer.Target.IndirectArguments | GraphicsBuffer.Target.Raw, 3, 4)
            {
                name = "Looga VG Wind Raster Dispatch"
            };
            cmd.SetComputeIntParam(_rasterShader, WindRasterSourceId, offset);
            cmd.SetComputeBufferParam(_rasterShader, _windRasterArgsKernel, DeformedId, _deformed);
            cmd.SetComputeBufferParam(_rasterShader, _windRasterArgsKernel, WindRasterSourceArgsId, source);
            cmd.SetComputeBufferParam(_rasterShader, _windRasterArgsKernel, WindRasterArgsId, _windRasterArgs);
            cmd.DispatchCompute(_rasterShader, _windRasterArgsKernel, 1, 1, 1);
            return _windRasterArgs;
        }

        private static void EnsureNoDeform()
        {
            s_NoDeform ??= new GraphicsBuffer(GraphicsBuffer.Target.Raw, DeformHeaderBytes / 4, 4)
            {
                name = "Looga VG No Deform"
            };
        }

        private void OnDeformReadback(AsyncGPUReadbackRequest request)
        {
            _deformPending = false;
            if (IsDisposed || request.hasError) return;

            _deformNeed = (int)Math.Min(request.GetData<uint>()[0], int.MaxValue);
            _deformLowReadbacks = _deformNeed < _deformCapacity * DeformShrinkShare ? _deformLowReadbacks + 1 : 0;
        }

        // The vertex buffer at the capacity that the last read frame needed (a tenth more), smaller again after a long run of
        // smaller needs, and two base words for each entry of the triangle lists. resize: only before
        // the first pass of a frame, so the resolve finds the vertices of both passes.
        private void EnsureDeform(bool resize)
        {
            int maximum = VgCameraRenderer.VertexPrepassCapacity;
            int minimum = Math.Min(InitialDeformVertices, maximum);
            int capacity = Math.Max(_deformCapacity, minimum);
            if (resize && (_deformNeed > capacity || _deformLowReadbacks >= DeformShrinkReadbacks))
            {
                capacity = Math.Clamp(_deformNeed + _deformNeed / 10, minimum, maximum);
                _deformLowReadbacks = 0;
            }
            if (_deformed == null || capacity != _deformCapacity)
            {
                _deformed?.Release();
                _deformCapacity = capacity;
                int words = (DeformHeaderBytes + capacity * DeformVertexBytes) / 4;
                _deformed = new GraphicsBuffer(GraphicsBuffer.Target.Raw, words, 4)
                {
                    name = "Looga VG Deformed Vertices"
                };
            }
            int baseWords = Math.Max(_frame.TriangleEntries * 2, 2);
            if (_deformBase == null || resize && _deformBase.count != baseWords)
            {
                _deformBase?.Release();
                _deformBase = new GraphicsBuffer(GraphicsBuffer.Target.Raw, baseWords, 4)
                {
                    name = "Looga VG Deform Bases"
                };
            }
            if (_deformArgs == null)
            {
                _deformArgs = new GraphicsBuffer(GraphicsBuffer.Target.IndirectArguments | GraphicsBuffer.Target.Raw, 8, 4)
                {
                    name = "Looga VG Deform Dispatch"
                };
                // Zero dispatches until the first pre-pass writes them: a new buffer has undefined contents.
                _deformArgs.SetData(new uint[8]);
            }
        }

        private void ReleaseDeform()
        {
            _deformed?.Release();
            _deformed = null;
            _deformBase?.Release();
            _deformBase = null;
            _deformArgs?.Release();
            _deformArgs = null;
            _windRasterArgs?.Release();
            _windRasterArgs = null;
            _deformCapacity = 0;
        }
    }
}
