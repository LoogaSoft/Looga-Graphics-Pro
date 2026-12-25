using System;
using System.Collections.Generic;
using UnityEngine;

namespace LoogaSoft.VirtualGeometry
{
    /// <summary>
    /// The capacities of a set of cluster lists (the visible lists, the brick lists and the deferred list). Each triangle
    /// list has its own capacity: the lists of a view need very different sizes (in a Kubera World shadow fill, the
    /// 65 to 128 triangle size bin holds almost all clusters, the software list none). The lists start at the initial
    /// capacity and grow at once when a frame needs more. They shrink when the largest need of
    /// <see cref="ShrinkFrames"/> frames is at most a quarter of the capacity, to at least twice that need and never
    /// below the minimum capacity. Both changes apply in the next frame. Lists with a <see cref="Budget"/> and
    /// <see cref="ShrinksOverTime"/> false keep their size: they grow within the budget and shrink only for it.
    /// </summary>
    internal sealed class VgCapacity
    {
        /// <summary>The frames of low use after which the lists shrink.</summary>
        public const int ShrinkFrames = 600;

        /// <summary>
        /// The real time after which the peaks of a budget member start again (seconds). Real time, because the frame
        /// count stands still in edit mode. A spike (a refill of all cached shadow levels at a world load) then stops
        /// holding the budget for the other members (<see cref="TrimToPeaks"/>).
        /// </summary>
        public const double BudgetPeakSeconds = 10.0;

        private readonly string _name;
        private readonly int[] _lists;
        private readonly int[] _peakLists;
        // The largest needs that the budget could not hold (TryGrowToUnmetNeed). 0 = met.
        private readonly int[] _unmetLists;
        private int _unmetBricks;
        private int _initial;
        private int _minimum;
        private int _maximum;
        private int _peakDeferred;
        private int _peakBricks;
        private int _peakParts;
        private int _peakStartFrame;
        private double _peakStartTime;
        private double _lastUpdateTime;
        private bool _reportedLimit;

        /// <summary>The real time in seconds. Tests replace it.</summary>
        internal static Func<double> Clock { get; set; } = () => Time.realtimeSinceStartupAsDouble;

        /// <summary>
        /// Creates the capacities of a set of lists. The name goes into the warning at the maximum. lists: the triangle
        /// lists of the views (each with its own capacity), at most <see cref="VgFrameBuffers.MaximumLists"/>.
        /// </summary>
        public VgCapacity(string name, int initial, int maximum, int minimum, int lists = 1)
        {
            _name = name;
            _lists = new int[Math.Clamp(lists, 1, VgFrameBuffers.MaximumLists)];
            _peakLists = new int[_lists.Length];
            _unmetLists = new int[_lists.Length];
            _maximum = Math.Clamp(maximum, 64, VgFrameBuffers.MaximumListCapacity);
            _initial = Math.Clamp(initial, 64, _maximum);
            _minimum = Math.Clamp(minimum, 64, _initial);
            Array.Fill(_lists, _initial);
            Deferred = _initial;
            Bricks = _initial;
            PartInstances = _initial;
            // The low-use period starts now, not at frame 0.
            RestartPeaks();
        }

        /// <summary>The largest capacity of the triangle lists in the next frame.</summary>
        public int List
        {
            get
            {
                int largest = 0;
                foreach (int capacity in _lists) largest = Math.Max(largest, capacity);
                return largest;
            }
        }

        /// <summary>The capacity of each triangle list in the next frame (list number = index).</summary>
        public ReadOnlySpan<int> Lists => _lists;

        /// <summary>The entries of all triangle lists in the next frame.</summary>
        public long ListEntries
        {
            get
            {
                long entries = 0;
                foreach (int capacity in _lists) entries += capacity;
                return entries;
            }
        }

        /// <summary>Counts the grows of any capacity: a change tells that the lists of the next frame are larger.</summary>
        public int Version { get; private set; }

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

        /// <summary>
        /// True when the lists shrink after <see cref="ShrinkFrames"/> frames of low use. False keeps the size: only the
        /// <see cref="Budget"/> shrinks the lists, when another member needs the room.
        /// </summary>
        public bool ShrinksOverTime { get; set; } = true;

        /// <summary>
        /// True when a list grows before it is full: when a frame needs more than 80 % of it. A camera then moves into a denser
        /// area without dropped clusters. False grows a list after the first frame that does not fit (a shadow fill draws again).
        /// </summary>
        public bool GrowsAhead { get; set; }

        /// <summary>The shared budget of the lists, or null (no limit other than the maximum).</summary>
        public VgCapacityBudget Budget { get; set; }

        /// <summary>
        /// False when the last frame needed more entries than the <see cref="Budget"/> allowed: its lists lost clusters,
        /// and a fill with the same lists loses them again. <see cref="TryGrowToUnmetNeed"/> grows when there is room.
        /// </summary>
        public bool LastNeedMet { get; private set; } = true;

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
                Array.Fill(_lists, capacity);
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
                for (int list = 0; list < _lists.Length; list++) _lists[list] = Math.Min(_lists[list], capacity);
                Deferred = Math.Min(Deferred, capacity);
                _reportedLimit = false;
            }
        }

        /// <summary>
        /// Takes the needs of one frame (from a readback) with the same need for every triangle list: the fullest
        /// triangle list, the deferred count, the fullest brick list and the larger part instance count of the two passes.
        /// </summary>
        public void Update(int largestList, int deferredClusters, int largestBricks = 0, int partInstances = 0)
        {
            Span<int> needs = stackalloc int[_lists.Length];
            needs.Fill(largestList);
            Update(needs, deferredClusters, largestBricks, partInstances);
        }

        /// <summary>
        /// Takes the needs of one frame (from a readback): the count of each triangle list (index = list number; a list
        /// past the span needs nothing), the deferred count, the fullest brick list and the larger part instance count.
        /// </summary>
        public void Update(ReadOnlySpan<int> listCounts, int deferredClusters, int largestBricks = 0,
            int partInstances = 0)
        {
            int brickMaximum = Math.Max(_maximum, VgFrameBuffers.MaximumBrickCapacity);
            // A budget member keeps its size, but its peaks age, so they tell the budget the recent need.
            if (Budget != null && !ShrinksOverTime && Clock() - _peakStartTime >= BudgetPeakSeconds)
            {
                RestartPeaks();
            }
            _lastUpdateTime = Clock();
            LastNeedMet = true;
            bool grew = false;
            int largestList = 0;
            for (int list = 0; list < _lists.Length; list++)
            {
                int count = list < listCounts.Length ? Math.Max(listCounts[list], 0) : 0;
                largestList = Math.Max(largestList, count);
                _peakLists[list] = Math.Max(_peakLists[list], count);
                int capacity = Grow(_lists[list], count, _maximum, GrowsAhead);
                if (Budget != null)
                {
                    capacity = Budget.Fit(this, _lists[list], capacity, false);
                    // A need past the maximum never fits: the warning below reports it.
                    if (capacity < count && count <= _maximum)
                    {
                        _unmetLists[list] = Math.Max(_unmetLists[list], count);
                        LastNeedMet = false;
                    }
                }
                grew |= capacity != _lists[list];
                // At once, so the budget sees this list in the fit of the next list.
                _lists[list] = capacity;
            }
            _peakDeferred = Math.Max(_peakDeferred, deferredClusters);
            _peakBricks = Math.Max(_peakBricks, largestBricks);
            _peakParts = Math.Max(_peakParts, partInstances);
            int deferred = Grow(Deferred, deferredClusters, brickMaximum, GrowsAhead);
            int bricks = Grow(Bricks, largestBricks, brickMaximum, GrowsAhead);
            if (Budget != null)
            {
                bricks = Budget.Fit(this, Bricks, bricks, true);
                if (bricks < largestBricks && largestBricks <= brickMaximum)
                {
                    _unmetBricks = Math.Max(_unmetBricks, largestBricks);
                    LastNeedMet = false;
                }
            }
            int parts = Grow(PartInstances, partInstances, brickMaximum, GrowsAhead);
            if ((largestList > _maximum || deferredClusters > brickMaximum || largestBricks > brickMaximum ||
                partInstances > brickMaximum) && !_reportedLimit)
            {
                Debug.LogWarning($"Looga virtual geometry: the {_name} need {Math.Max(largestList, deferredClusters)} " +
                    $"cluster and {largestBricks} brick entries, more than the maximum capacity ({_maximum} clusters, " +
                    $"{brickMaximum} bricks and deferred clusters). Some clusters do not draw.");
                _reportedLimit = true;
            }
            if (grew || deferred != Deferred || bricks != Bricks || parts != PartInstances)
            {
                Deferred = deferred;
                Bricks = bricks;
                PartInstances = parts;
                Version++;
                // A budget member keeps its peaks: they tell the budget how much the member needs (TrimToPeaks).
                if (ShrinksOverTime) RestartPeaks();
                return;
            }
            if (!ShrinksOverTime || Time.renderedFrameCount - _peakStartFrame < ShrinkFrames) return;

            for (int list = 0; list < _lists.Length; list++)
            {
                _lists[list] = Shrink(_lists[list], _peakLists[list], _minimum);
            }
            Deferred = Shrink(Deferred, _peakDeferred, _minimum);
            Bricks = Shrink(Bricks, _peakBricks, _minimum);
            PartInstances = Shrink(PartInstances, _peakParts, _minimum);
            RestartPeaks();
        }

        /// <summary>
        /// Raises each capacity to at least the given capacity (0 = no change), within the maximum. The lists only grow.
        /// </summary>
        public void Reserve(ReadOnlySpan<int> lists, int deferred, int bricks, int partInstances)
        {
            int brickMaximum = Math.Max(_maximum, VgFrameBuffers.MaximumBrickCapacity);
            bool changed = false;
            for (int list = 0; list < _lists.Length && list < lists.Length; list++)
            {
                int capacity = Math.Max(_lists[list], Math.Min(lists[list], _maximum));
                changed |= capacity != _lists[list];
                _lists[list] = capacity;
            }
            int reservedDeferred = Math.Max(Deferred, Math.Min(deferred, brickMaximum));
            int reservedBricks = Math.Max(Bricks, Math.Min(bricks, brickMaximum));
            int reservedParts = Math.Max(PartInstances, Math.Min(partInstances, brickMaximum));
            changed |= reservedDeferred != Deferred || reservedBricks != Bricks || reservedParts != PartInstances;
            Deferred = reservedDeferred;
            Bricks = reservedBricks;
            PartInstances = reservedParts;
            if (changed) Version++;
        }

        /// <summary>True when the lists of the next frame hold these needs (see <see cref="Update(ReadOnlySpan{int},int,int,int)"/>).</summary>
        public bool Holds(ReadOnlySpan<int> listCounts, int deferredClusters, int largestBricks, int partInstances)
        {
            for (int list = 0; list < _lists.Length && list < listCounts.Length; list++)
            {
                if (listCounts[list] > _lists[list]) return false;
            }
            return deferredClusters <= Deferred && largestBricks <= Bricks && partInstances <= PartInstances;
        }

        /// <summary>
        /// Gives room to another budget member: each list and the brick lists shrink to their peak need and a sixteenth
        /// (<see cref="Tight"/>), never below the minimum. An idle list goes to the minimum. The growth margin of a
        /// quarter is for one member alone: with it, the members that grew first held the room that a later member
        /// needed (Kubera World 12-12: 1.57 M entries for a need of 1.25 M, while the coarsest fill dropped 270 k
        /// clusters). The peaks stay, but the peaks of a member without an update for <see cref="BudgetPeakSeconds"/> are
        /// old: an idle member goes to the minimum. Returns true when a capacity changed.
        /// </summary>
        public bool TrimToPeaks()
        {
            if (Clock() - _lastUpdateTime >= BudgetPeakSeconds) RestartPeaks();
            bool changed = false;
            for (int list = 0; list < _lists.Length; list++)
            {
                int capacity = Tight(_peakLists[list], _minimum);
                if (capacity >= _lists[list]) continue;

                _lists[list] = capacity;
                changed = true;
            }
            int bricks = Tight(_peakBricks, _minimum);
            if (bricks < Bricks)
            {
                Bricks = bricks;
                changed = true;
            }
            return changed;
        }

        /// <summary>
        /// Grows to all needs that the budget could not hold, or changes nothing. True when the lists now hold them (also
        /// when there was none): a new fill then draws all its clusters. False while the budget has no room.
        /// </summary>
        public bool TryGrowToUnmetNeed()
        {
            long entries = 0;
            for (int list = 0; list < _lists.Length; list++)
            {
                entries += UnmetCapacity(_lists[list], _unmetLists[list], _maximum) - _lists[list];
            }
            int bricks = UnmetCapacity(Bricks, _unmetBricks, Math.Max(_maximum, VgFrameBuffers.MaximumBrickCapacity));
            if (Budget != null && !Budget.TryMakeRoom(this, entries, bricks - Bricks)) return false;

            for (int list = 0; list < _lists.Length; list++)
            {
                _lists[list] = UnmetCapacity(_lists[list], _unmetLists[list], _maximum);
                // The new fill comes some frames later: until then the peaks hold its room.
                _peakLists[list] = Math.Max(_peakLists[list], _unmetLists[list]);
                _unmetLists[list] = 0;
            }
            _peakBricks = Math.Max(_peakBricks, _unmetBricks);
            _unmetBricks = 0;
            _lastUpdateTime = Clock();
            LastNeedMet = true;
            if (entries > 0 || bricks != Bricks)
            {
                Bricks = bricks;
                Version++;
            }
            return true;
        }

        private int UnmetCapacity(int current, int unmet, int maximum)
        {
            return unmet <= current ? current : Math.Min(maximum, Tight(unmet, _minimum));
        }

        /// <summary>
        /// The capacity for a need under budget pressure: the need and a sixteenth, in steps of 64, at least the minimum.
        /// </summary>
        public static int Tight(int needed, int minimum)
        {
            long wanted = needed + (long)needed / 16;
            return (int)Math.Min(int.MaxValue, Math.Max(minimum, (wanted + 63) / 64 * 64));
        }

        /// <summary>
        /// The capacity after a frame that needed the given count: unchanged when it fits, else the count plus a quarter,
        /// rounded up to an eighth of its next power of two (at most 12.5 % more), at most the maximum. A whole power of
        /// two wastes up to half of a large list, and fill views keep their lists (VgCapacityBudget). ahead: grows also when
        /// the count fits but the count plus a quarter does not (<see cref="GrowsAhead"/>).
        /// </summary>
        public static int Grow(int current, int needed, int maximum, bool ahead = false)
        {
            long wanted = (long)needed + needed / 4;
            if ((ahead ? wanted : needed) <= current) return current;

            long step = Math.Max(NextPowerOfTwo((int)Math.Min(wanted, 1 << 30)) / 8, 64);
            long rounded = (wanted + step - 1) / step * step;
            return Math.Max(current, (int)Math.Min(maximum, rounded));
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
            Array.Clear(_peakLists, 0, _peakLists.Length);
            _peakDeferred = 0;
            _peakBricks = 0;
            _peakParts = 0;
            _peakStartFrame = Time.renderedFrameCount;
            _peakStartTime = Clock();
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

    /// <summary>
    /// A shared budget of list entries for several capacities, as the fixed Nanite cluster budget. The VgShadowCaster
    /// fill views use one budget: their lists keep their size, so the memory stays constant after warm-up. Only members
    /// with <see cref="VgCapacity.ShrinksOverTime"/> false count. A member grows only while the sum of the members'
    /// capacities stays within the budget. When the budget is full, the other members first shrink to their recent peak
    /// need and a sixteenth (<see cref="VgCapacity.TrimToPeaks"/>; the peaks age after
    /// <see cref="VgCapacity.BudgetPeakSeconds"/>). A member that still does not fit grows as far as the budget allows and
    /// keeps the rest as an unmet need (<see cref="VgCapacity.LastNeedMet"/>, <see cref="VgFillRetries"/>).
    /// </summary>
    internal sealed class VgCapacityBudget
    {
        private readonly string _name;
        private readonly List<VgCapacity> _members = new();

        public VgCapacityBudget(string name)
        {
            _name = name;
        }

        /// <summary>The name of the lists, for a warning.</summary>
        public string Name => _name;

        /// <summary>The most visible list entries of all members together (all triangle lists of each member).</summary>
        public int ListEntries { get; private set; } = int.MaxValue;

        /// <summary>The most brick list entries of all members together (each member's Bricks).</summary>
        public int BrickEntries { get; private set; } = int.MaxValue;

        /// <summary>The visible list entries of the members now.</summary>
        public long UsedListEntries => Used(false);

        /// <summary>The brick list entries of the members now.</summary>
        public long UsedBrickEntries => Used(true);

        /// <summary>Sets the budget.</summary>
        public void SetLimits(int listEntries, int brickEntries)
        {
            ListEntries = listEntries;
            BrickEntries = brickEntries;
        }

        /// <summary>Makes the capacity a member: it keeps its size and grows within the budget.</summary>
        public void Add(VgCapacity capacity)
        {
            capacity.ShrinksOverTime = false;
            capacity.Budget = this;
            if (!_members.Contains(capacity)) _members.Add(capacity);
        }

        /// <summary>
        /// The capacity that a member can grow to: wanted when it fits the budget (after the other members shrink to
        /// their peaks), else the most that fits, never below current.
        /// </summary>
        public int Fit(VgCapacity member, int current, int wanted, bool bricks)
        {
            if (wanted <= current || member.ShrinksOverTime) return wanted;

            long limit = bricks ? BrickEntries : ListEntries;
            if (Used(bricks) - current + wanted > limit) TrimOthers(member);
            long room = limit - (Used(bricks) - current);
            return (int)Math.Max(current, Math.Min(wanted, room));
        }

        /// <summary>
        /// True when the member can grow by both counts at once. The other members shrink to their peaks when needed.
        /// </summary>
        public bool TryMakeRoom(VgCapacity member, long listEntries, long brickEntries)
        {
            if (HasRoom(listEntries, brickEntries)) return true;

            TrimOthers(member);
            return HasRoom(listEntries, brickEntries);
        }

        private bool HasRoom(long listEntries, long brickEntries)
        {
            return (listEntries <= 0 || Used(false) + listEntries <= ListEntries) &&
                (brickEntries <= 0 || Used(true) + brickEntries <= BrickEntries);
        }

        private void TrimOthers(VgCapacity member)
        {
            foreach (VgCapacity other in _members)
            {
                if (other != member && !other.ShrinksOverTime) other.TrimToPeaks();
            }
        }

        private long Used(bool bricks)
        {
            long used = 0;
            foreach (VgCapacity member in _members)
            {
                if (!member.ShrinksOverTime) used += bricks ? member.Bricks : member.ListEntries;
            }
            return used;
        }
    }
}
