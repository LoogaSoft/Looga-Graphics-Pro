using System;
using UnityEngine;

namespace LoogaSoft.Instancing.Tests
{
    // The optional inputs of the cull kernels, switched off as InstanceRenderer switches them off: one-entry buffers for
    // page marks, fill page rects, caster boxes and split overflow, with their enable flags at zero. Unity skips a
    // dispatch when a buffer that the kernel declares is not bound, so a test that leaves them out culls nothing.
    // The tests write stored bounds: derived bounds are off, and the slot state and instance data have one entry (a
    // test that reads instance data binds its own after Bind).
    internal sealed class CullTestBuffers : IDisposable
    {
        private readonly ComputeShader _shader;
        private readonly GraphicsBuffer _uints = new(GraphicsBuffer.Target.Structured, 1, 4);
        private readonly GraphicsBuffer _vectors = new(GraphicsBuffer.Target.Structured, 1, 16);
        private readonly GraphicsBuffer _slotState = new(GraphicsBuffer.Target.Structured, 1, 8);
        private readonly GraphicsBuffer _instanceData = new(GraphicsBuffer.Target.Raw, 1, 4);

        internal CullTestBuffers(ComputeShader shader)
        {
            _shader = shader;
            _uints.SetData(new uint[1]);
            _vectors.SetData(new Vector4[1]);
            _slotState.SetData(new uint[2]);
            _instanceData.SetData(new uint[1]);
            shader.SetInt("_PageMarksEnabled", 0);
            shader.SetInt("_FillPageRectsEnabled", 0);
            shader.SetInt("_SplitOverflowEnabled", 0);
            shader.SetInt("_CasterBoxHeader", -1);
            shader.SetInt("_DerivedBounds", 0);
            shader.SetInt("_DerivedOrientation", 0);
        }

        internal void Bind(int kernel)
        {
            _shader.SetBuffer(kernel, "_PageMarks", _uints);
            _shader.SetBuffer(kernel, "_PageMarkViews", _vectors);
            _shader.SetBuffer(kernel, "_ResidentPages", _uints);
            _shader.SetBuffer(kernel, "_FillPageRects", _uints);
            _shader.SetBuffer(kernel, "_CasterBoxes", _vectors);
            _shader.SetBuffer(kernel, "_SplitOverflow", _uints);
            _shader.SetBuffer(kernel, "_SlotState", _slotState);
            _shader.SetBuffer(kernel, "_InstanceData", _instanceData);
        }

        public void Dispose()
        {
            _uints.Dispose();
            _vectors.Dispose();
            _slotState.Dispose();
            _instanceData.Dispose();
        }
    }
}
