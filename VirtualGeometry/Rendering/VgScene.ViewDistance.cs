using System;
using System.Collections.Generic;
using System.Threading.Tasks;
using LoogaSoft.NativeMemory;
using UnityEngine;

namespace LoogaSoft.VirtualGeometry
{
    // The view distance and the shadow distance of single instances (VgInstance). The cull of a camera view and the sun rays compare
    // the view distance with the distance of each instance (LoogaVgCull.compute CullInstance). The shadow pages stay for many
    // frames, so the CPU takes an instance out of them and puts it back, and only the pages under that instance draw again. The
    // shadow distance is only on the CPU: the sun rays read the result (ShadowFarFlag).
    public sealed partial class VgScene
    {
        private const int ViewDistanceShift = 21;
        private const uint ViewDistanceCodes = 2047u;
        // The codes for each doubling of the distance (LoogaVgViewDistance.hlsl).
        private const float ViewDistanceSteps = 128f;
        // An instance casts again this far before its distance, so the shadow is there before the instance draws.
        private const float ShadowLead = 2f;
        // It leaves the shadow pages past this much of its distance, so it does not flicker at the border.
        private const float ShadowLeaveScale = 1.1f;
        // The cameras must move this far before the next test.
        private const float ShadowTestStep = 0.5f;

        // VgInstance.ShadowDistance of each instance, valid with ShadowDistanceFlag.
        private readonly LoogaArray<float> _shadowDistances = new("VG shadow distances");
        // The cameras of this frame and the last one, and the cameras of the last test.
        private readonly List<(Vector3 Position, int Frame)> _shadowCameras = new();
        private readonly List<Vector3> _testedShadowCameras = new();
        // The way of the cameras since the start. A chunk needs no test until the cameras have come as far as the nearest change
        // of its instances (_chunkShadowTests), so a step of the camera tests only a few chunks.
        private double _shadowTravel;
        private bool _shadowTestsChanged;
        private readonly List<int> _shadowTestChunks = new();
        // For each chunk of the test: the places whose state changes, one bit each.
        private ulong[] _shadowTestChanges = Array.Empty<ulong>();

        // The view distance as a code in the top bits of the flags: 0 no limit, else 2 ^ ((code - 1) / 128) meters, rounded up.
        internal static uint PackViewDistance(float distance)
        {
            if (!(distance > 0f)) return 0u;

            float code = Mathf.Ceil(Mathf.Log(Mathf.Max(distance, 1f), 2f) * ViewDistanceSteps - 0.001f) + 1f;
            return code > ViewDistanceCodes ? 0u : (uint)code << ViewDistanceShift;
        }

        internal static float UnpackViewDistance(uint flags)
        {
            uint code = flags >> ViewDistanceShift;
            return code == 0u ? 0f : Mathf.Pow(2f, (code - 1u) / ViewDistanceSteps);
        }

        private static uint ShadowDistanceBit(float distance, uint flags)
        {
            uint code = PackViewDistance(distance) >> ViewDistanceShift;
            uint view = flags >> ViewDistanceShift;
            return code != 0u && (view == 0u || code < view) ? ShadowDistanceFlag : 0u;
        }

        /// <summary>Gives an instance another shadow distance (<see cref="VgInstance.ShadowDistance"/>).</summary>
        public void SetShadowDistance(int handle, float distance)
        {
            CheckLive(handle);
            int word = handle * InstanceWords + 26;
            uint flags = _records[word] & ~ShadowDistanceFlag;
            flags |= ShadowDistanceBit(distance, flags);
            // The test skips an instance without a distance, so its shadow comes back here.
            if ((flags & ShadowDistanceFlag) == 0u && flags >> ViewDistanceShift == 0u) flags &= ~ShadowFarFlag;
            if (flags == _records[word] && distance == _shadowDistances[handle]) return;

            _shadowDistances[handle] = distance;
            _records[word] = flags;
            MarkChunk(_chunkPlaces[handle] / ChunkSlots);
            QueueUpload(handle);
        }

        /// <summary>
        /// Takes the instances that are past their view or shadow distance for each camera of this and the last frame out of the
        /// shadow pages, and puts the others back (<see cref="ShadowFarFlag"/>). Call it before the flush of each camera: the flush
        /// uploads each change and reports its bounds.
        /// </summary>
        internal void UpdateInstanceShadows(Vector3 camera, int frame)
        {
            for (int index = _shadowCameras.Count - 1; index >= 0; index--)
            {
                if (frame - _shadowCameras[index].Frame > 1) _shadowCameras.RemoveAt(index);
            }
            _shadowCameras.Add((camera, frame));
            float step = ShadowCameraStep();
            if (!_shadowTestsChanged && step <= ShadowTestStep && _testedShadowCameras.Count > 0) return;

            _shadowTestsChanged = false;
            _shadowTravel += step;
            _testedShadowCameras.Clear();
            foreach ((Vector3 position, int _) in _shadowCameras)
            {
                _testedShadowCameras.Add(position);
            }
            _shadowTestChunks.Clear();
            for (int chunk = 0; chunk < ChunkHighWater; chunk++)
            {
                if (_chunkShadowTests[chunk] <= _shadowTravel && _chunkCounts[chunk] > 0) _shadowTestChunks.Add(chunk);
            }
            // The sun rays search again when the camera moves, but a new distance changes the shadows of a camera at rest.
            if (TestChunkShadows() && step <= ShadowTestStep) GeometryVersion++;
        }

        // The farthest that a camera moved since the last test. A camera that came or left counts with its distance to the others.
        // The distance from any point to its nearest camera changed by this much at most.
        private float ShadowCameraStep()
        {
            // The first test takes every chunk.
            if (_testedShadowCameras.Count == 0) return 0f;

            float step = 0f;
            foreach ((Vector3 position, int _) in _shadowCameras)
            {
                float nearest = float.MaxValue;
                foreach (Vector3 tested in _testedShadowCameras) nearest = Mathf.Min(nearest, Vector3.Distance(position, tested));
                step = Mathf.Max(step, nearest);
            }
            foreach (Vector3 tested in _testedShadowCameras)
            {
                float nearest = float.MaxValue;
                foreach ((Vector3 position, int _) in _shadowCameras) nearest = Mathf.Min(nearest, Vector3.Distance(position, tested));
                step = Mathf.Max(step, nearest);
            }
            return step;
        }

        // True when an instance changed.
        private bool TestChunkShadows()
        {
            bool changed = false;
            int count = _shadowTestChunks.Count;
            if (_shadowTestChanges.Length < count) _shadowTestChanges = new ulong[Mathf.NextPowerOfTwo(count)];
            if (count >= MinimumParallelChunks)
            {
                Parallel.For(0, count, TestChunkShadows);
            }
            else
            {
                for (int index = 0; index < count; index++) TestChunkShadows(index);
            }
            for (int index = 0; index < count; index++)
            {
                int start = _shadowTestChunks[index] * ChunkSlots;
                ulong changes = _shadowTestChanges[index];
                for (int place = start; changes != 0ul; place++, changes >>= 1)
                {
                    if ((changes & 1ul) == 0ul) continue;

                    int handle = _chunkSlots[place];
                    _records[handle * InstanceWords + 26] ^= ShadowFarFlag;
                    QueueUpload(handle);
                    changed = true;
                }
            }
            return changed;
        }

        // Finds the changes of one chunk, and the camera travel until the next one. Writes only the places of this chunk.
        private void TestChunkShadows(int index)
        {
            int chunk = _shadowTestChunks[index];
            int start = chunk * ChunkSlots;
            ulong changes = 0ul;
            float margin = float.PositiveInfinity;
            for (int place = 0; place < _chunkCounts[chunk]; place++)
            {
                int handle = _chunkSlots[start + place];
                uint flags = _records[handle * InstanceWords + 26];
                float limit = (flags & ShadowDistanceFlag) != 0u ? _shadowDistances[handle] : UnpackViewDistance(flags);
                if (limit <= 0f || (flags & CastShadowsFlag) == 0) continue;

                float near = limit + ShadowLead;
                float far = limit * ShadowLeaveScale + ShadowLead;
                float distance = ShadowCameraDistance(_worldBounds[handle]);
                bool wasFar = (flags & ShadowFarFlag) != 0;
                bool isFar = distance > (wasFar ? near : far);
                if (isFar != wasFar) changes |= 1ul << place;
                margin = Mathf.Min(margin, isFar ? distance - near : far - distance);
            }
            _shadowTestChanges[index] = changes;
            _chunkShadowTests[chunk] = _shadowTravel + Mathf.Max(margin, 0f);
        }

        private float ShadowCameraDistance(Bounds bounds)
        {
            float nearest = float.PositiveInfinity;
            for (int index = 0; index < _testedShadowCameras.Count; index++)
            {
                nearest = Mathf.Min(nearest, bounds.SqrDistance(_testedShadowCameras[index]));
            }
            return Mathf.Sqrt(nearest);
        }
    }
}
