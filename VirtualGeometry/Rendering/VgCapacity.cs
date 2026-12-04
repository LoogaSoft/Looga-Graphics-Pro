using System;
using UnityEngine;

namespace LoogaSoft.VirtualGeometry
{
    /// <summary>
    /// The capacities of a set of cluster lists (the visible lists, the brick lists and the deferred list). The lists
    /// start at the initial capacity and grow at once when a frame needs more. They shrink when the largest need of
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
        private int _peakBricks;
        private int _peakParts;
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
            Bricks = _initial;
            PartInstances = _initial;
            // The low-use period starts now, not at frame 0.
            RestartPeaks();
        }

        /// <summary>The capacity of each visible list in the next frame.</summary>
        public int List { get; private set; }

        /// <summary>The capacity of the deferred list in the next frame.</summary>
        public int Deferred { get; private set; }

        /// <summary>
        /// The capacity of each brick list in the next frame. Brick pixel ids have room for more entries than triangle
        /// pixel ids, so the brick lists and the deferred list (which also holds bricks) grow to
        /// <see cref="VgFrameBuffers.MaximumBrickCapacity"/>.
        /// </summary>
        public int Bricks { get; private set; }

        /// <summary>
        /// The capacity of the part instance list of an assembly pass in the next frame (LoogaVgCull.compute
        /// VgSelectParts). Part instances are not in pixel ids, so it grows as far as the brick lists.
        /// </summary>
        public int PartInstances { get; private set; }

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
                Bricks = capacity;
                PartInstances = capacity;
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

        /// <summary>
        /// Takes the needs of one frame (from a readback): the fullest triangle list, the deferred count, the fullest
        /// brick list and the larger part instance count of the two passes.
        /// </summary>
        public void Update(int largestList, int deferredClusters, int largestBricks = 0, int partInstances = 0)
        {
            _peakList = Math.Max(_peakList, largestList);
            _peakDeferred = Math.Max(_peakDeferred, deferredClusters);
            _peakBricks = Math.Max(_peakBricks, largestBricks);
            _peakParts = Math.Max(_peakParts, partInstances);
            int brickMaximum = Math.Max(_maximum, VgFrameBuffers.MaximumBrickCapacity);
            int list = Grow(List, largestList, _maximum);
            int deferred = Grow(Deferred, deferredClusters, brickMaximum);
            int bricks = Grow(Bricks, largestBricks, brickMaximum);
            int parts = Grow(PartInstances, partInstances, brickMaximum);
            if ((largestList > _maximum || deferredClusters > brickMaximum || largestBricks > brickMaximum ||
                partInstances > brickMaximum) && !_reportedLimit)
            {
                Debug.LogWarning($"Looga virtual geometry: the {_name} need {Math.Max(largestList, deferredClusters)} " +
                    $"cluster and {largestBricks} brick entries, more than the maximum capacity ({_maximum} clusters, " +
                    $"{brickMaximum} bricks and deferred clusters). Some clusters do not draw.");
                _reportedLimit = true;
            }
            if (list != List || deferred != Deferred || bricks != Bricks || parts != PartInstances)
            {
                List = list;
                Deferred = deferred;
                Bricks = bricks;
                PartInstances = parts;
                RestartPeaks();
                return;
            }
            if (Time.renderedFrameCount - _peakStartFrame < ShrinkFrames) return;

            List = Shrink(List, _peakList, _minimum);
            Deferred = Shrink(Deferred, _peakDeferred, _minimum);
            Bricks = Shrink(Bricks, _peakBricks, _minimum);
            PartInstances = Shrink(PartInstances, _peakParts, _minimum);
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
            _peakBricks = 0;
            _peakParts = 0;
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
