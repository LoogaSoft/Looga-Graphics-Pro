using System;
using UnityEngine;

namespace LoogaSoft.VirtualGeometry
{
    /// <summary>
    /// The capacities of a set of cluster lists (the visible lists and the deferred list). The lists start at the initial
    /// capacity and grow at once when a frame needs more. They shrink when the largest need of
    /// <see cref="ShrinkFrames"/> frames is at most a quarter of the capacity, to at least twice that need and never
    /// below the minimum capacity. Both changes apply in the next frame.
    /// </summary>
    internal sealed class VgCapacity
    {
        /// <summary>The frames of low use after which the lists shrink.</summary>
        public const int ShrinkFrames = 600;

        private readonly string _name;
        private int _initial;
        private int _minimum;
        private int _maximum;
        private int _peakList;
        private int _peakDeferred;
        private int _peakStartFrame;
        private bool _reportedLimit;

        /// <summary>Creates the capacities of a set of lists. The name goes into the warning at the maximum.</summary>
        public VgCapacity(string name, int initial, int maximum, int minimum)
        {
            _name = name;
            _maximum = Math.Clamp(maximum, 64, VgFrameBuffers.MaximumListCapacity);
            _initial = Math.Clamp(initial, 64, _maximum);
            _minimum = Math.Clamp(minimum, 64, _initial);
            List = _initial;
            Deferred = _initial;
            // The low-use period starts now, not at frame 0.
            RestartPeaks();
        }

        /// <summary>The capacity of each visible list in the next frame.</summary>
        public int List { get; private set; }

        /// <summary>The capacity of the deferred list in the next frame.</summary>
        public int Deferred { get; private set; }

        /// <summary>The first capacity. A change restarts the lists at this capacity.</summary>
        public int Initial
        {
            get => _initial;
            set
            {
                int capacity = Math.Clamp(value, 64, _maximum);
                if (capacity == _initial) return;

                _initial = capacity;
                _minimum = Math.Min(_minimum, capacity);
                List = capacity;
                Deferred = capacity;
                RestartPeaks();
            }
        }

        /// <summary>The smallest capacity after a shrink (64 to the initial capacity).</summary>
        public int Minimum
        {
            get => _minimum;
            set => _minimum = Math.Clamp(value, 64, _initial);
        }

        /// <summary>The largest capacity (64 to the pixel id limit).</summary>
        public int Maximum
        {
            get => _maximum;
            set
            {
                int capacity = Math.Clamp(value, 64, VgFrameBuffers.MaximumListCapacity);
                if (capacity == _maximum) return;

                _maximum = capacity;
                _initial = Math.Min(_initial, capacity);
                _minimum = Math.Min(_minimum, _initial);
                List = Math.Min(List, capacity);
                Deferred = Math.Min(Deferred, capacity);
                _reportedLimit = false;
            }
        }

        /// <summary>Takes the needs of one frame (from a readback): the fullest list and the deferred count.</summary>
        public void Update(int largestList, int deferredClusters)
        {
            _peakList = Math.Max(_peakList, largestList);
            _peakDeferred = Math.Max(_peakDeferred, deferredClusters);
            int list = Grow(List, largestList, _maximum);
            int deferred = Grow(Deferred, deferredClusters, _maximum);
            if ((largestList > _maximum || deferredClusters > _maximum) && !_reportedLimit)
            {
                Debug.LogWarning($"Looga virtual geometry: the {_name} need {Math.Max(largestList, deferredClusters)} " +
                    $"entries, more than the maximum capacity ({_maximum}). Some clusters do not draw. " +
                    "Increase the maximum capacity or the error limit.");
                _reportedLimit = true;
            }
            if (list != List || deferred != Deferred)
            {
                List = list;
                Deferred = deferred;
                RestartPeaks();
                return;
            }
            if (Time.renderedFrameCount - _peakStartFrame < ShrinkFrames) return;

            List = Shrink(List, _peakList, _minimum);
            Deferred = Shrink(Deferred, _peakDeferred, _minimum);
            RestartPeaks();
        }

        /// <summary>
        /// The capacity after a frame that needed the given count: unchanged when it fits, else the next power of two
        /// of the count plus a quarter, at most the maximum.
        /// </summary>
        public static int Grow(int current, int needed, int maximum)
        {
            if (needed <= current) return current;

            return Math.Max(current, Math.Min(maximum, NextPowerOfTwo(needed + needed / 4)));
        }

        /// <summary>
        /// The capacity after a period whose largest need was the peak: smaller only when the peak is at most a quarter
        /// of the capacity, then the next power of two of twice the peak (room for a view change without an overflow),
        /// never below the minimum capacity.
        /// </summary>
        public static int Shrink(int current, int peak, int minimum)
        {
            if ((long)peak * 4 > current) return current;

            return Math.Min(current, Math.Max(minimum, NextPowerOfTwo(peak * 2)));
        }

        private void RestartPeaks()
        {
            _peakList = 0;
            _peakDeferred = 0;
            _peakStartFrame = Time.renderedFrameCount;
        }

        private static int NextPowerOfTwo(int value)
        {
            int power = 1;
            while (power < value && power < (1 << 30))
            {
                power <<= 1;
            }
            return power;
        }
    }
}
