using System;
using Unity.Collections;
using UnityEngine;
using UnityEngine.Rendering;
using System.Collections.Generic;

namespace LoogaSoft.Instancing
{
    /// <summary>Zero-copy writer for persistent GPU tables. Failed mappings use the existing buffered path.</summary>
    internal static class InstanceUploadWriter
    {
        internal static bool TryWrite<T>(GraphicsBuffer buffer, T[] source, int sourceIndex, int destinationIndex, int count)
            where T : struct
        {
            if (buffer == null || count <= 0) return false;
            // A buffer without the flag cannot map. The lock would throw for each segment of a large upload.
            if ((buffer.usageFlags & GraphicsBuffer.UsageFlags.LockBufferForWrite) == 0) return false;
            NativeArray<T> mapped = default;
            try
            {
                mapped = buffer.LockBufferForWrite<T>(destinationIndex, count);
                NativeArray<T>.Copy(source, sourceIndex, mapped, 0, count);
                buffer.UnlockBufferAfterWrite<T>(count);
                mapped = default;
                return true;
            }
            catch (Exception)
            {
                if (mapped.IsCreated)
                {
                    try { buffer.UnlockBufferAfterWrite<T>(0); }
                    catch (Exception) { }
                }
                return false;
            }
        }
    }

    internal readonly struct InstanceUploadSegment
    {
        internal readonly int Source;
        internal readonly int Destination;
        internal readonly int Count;
        internal InstanceUploadSegment(int source, int destination, int count)
        { Source = source; Destination = destination; Count = count; }
    }

    /// <summary>
    /// Up to three persistent staging tables with fence-safe GPU patch dispatches.
    /// Each table holds no more than MaximumStagingWords. A larger upload uses the caller's buffered path.
    /// </summary>
    internal sealed class InstanceUploadRing : IDisposable
    {
        // GPU sampler: gives the GPU time of the upload ring copies.
        private static readonly UnityEngine.Profiling.CustomSampler UploadGpuSample =
            UnityEngine.Profiling.CustomSampler.Create("Looga Instances.Upload", true);
        private sealed class Slot
        {
            internal GraphicsBuffer Buffer;
            internal int Capacity;
            internal GraphicsFence Fence;
            internal bool HasFence;
        }

        // Thread group size of the PatchRawBuffer kernel.
        private const int PatchGroupSize = 64;
        // Every population keeps its own ring, so the tables must stay small (1 MiB each). Large uploads are rare,
        // such as a world load or a large stamp edit. SetData stages them in transient memory. The limit is also below
        // 65,535 groups of 64 words, the dispatch limit, so each segment uses one dispatch.
        internal const int MaximumStagingWords = 1 << 18;

        private readonly Slot[] _slots = { new Slot(), new Slot(), new Slot() };
        private readonly ComputeShader _shader;
        private readonly int _kernel;

        internal InstanceUploadRing(ComputeShader shader, int kernel)
        { _shader = shader; _kernel = kernel; }

        /// <summary>The bytes of the allocated staging tables.</summary>
        internal long StagingBytes
        {
            get
            {
                long bytes = 0;
                foreach (Slot slot in _slots) bytes += slot.Buffer == null ? 0 : slot.Capacity * (long)sizeof(float);
                return bytes;
            }
        }

        internal bool TryPatch(GraphicsBuffer destination, float[] source,
            List<InstanceUploadSegment> segments, out long bytes)
        {
            bytes = 0;
            long total = 0;
            foreach (InstanceUploadSegment segment in segments) total += segment.Count;
            if (total == 0) return true;
            if (total > MaximumStagingWords) return false;
            int words = (int)total;
            // The first free table. Steady uploads reuse table 0. The other tables exist only while uploads overlap
            // on the GPU.
            Slot slot = null;
            foreach (Slot candidate in _slots)
            {
                if (!candidate.HasFence || candidate.Fence.passed)
                {
                    slot = candidate;
                    break;
                }
            }
            if (slot == null) return false;
            int capacity = Mathf.NextPowerOfTwo(words);
            if (slot.Buffer == null || slot.Capacity < capacity)
            {
                slot.Buffer?.Dispose();
                slot.Buffer = new GraphicsBuffer(GraphicsBuffer.Target.Raw, GraphicsBuffer.UsageFlags.LockBufferForWrite,
                    capacity, sizeof(float));
                slot.Capacity = capacity;
                slot.HasFence = false;
            }
            NativeArray<float> mapped = default;
            try
            {
                mapped = slot.Buffer.LockBufferForWrite<float>(0, words);
                int target = 0;
                foreach (InstanceUploadSegment segment in segments)
                {
                    NativeArray<float>.Copy(source, segment.Source, mapped, target, segment.Count);
                    target += segment.Count;
                }
                slot.Buffer.UnlockBufferAfterWrite<float>(words);
                mapped = default;
            }
            catch (Exception)
            {
                if (mapped.IsCreated)
                {
                    try { slot.Buffer.UnlockBufferAfterWrite<float>(0); }
                    catch (Exception) { }
                }
                return false;
            }
            CommandBuffer command = CommandBufferPool.Get("Looga Instances.UploadRing");
            try
            {
                command.BeginSample(UploadGpuSample);
                command.SetComputeBufferParam(_shader, _kernel, "_PatchSource", slot.Buffer);
                command.SetComputeBufferParam(_shader, _kernel, "_PatchDestination", destination);
                int uploadOffset = 0;
                foreach (InstanceUploadSegment segment in segments)
                {
                    command.SetComputeIntParam(_shader, "_PatchSourceOffset", uploadOffset);
                    command.SetComputeIntParam(_shader, "_PatchDestinationOffset", segment.Destination);
                    command.SetComputeIntParam(_shader, "_PatchWordCount", segment.Count);
                    command.DispatchCompute(_shader, _kernel, (segment.Count + PatchGroupSize - 1) / PatchGroupSize, 1, 1);
                    uploadOffset += segment.Count;
                }
                command.EndSample(UploadGpuSample);
                slot.Fence = command.CreateGraphicsFence(GraphicsFenceType.AsyncQueueSynchronisation,
                    SynchronisationStageFlags.AllGPUOperations);
                slot.HasFence = true;
                Graphics.ExecuteCommandBuffer(command);
            }
            finally { CommandBufferPool.Release(command); }
            bytes = words * sizeof(float);
            return true;
        }

        public void Dispose()
        {
            foreach (Slot slot in _slots) { slot.Buffer?.Dispose(); slot.Buffer = null; slot.HasFence = false; }
        }
    }
}
