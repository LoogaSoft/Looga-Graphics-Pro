using System.Collections.Generic;
using LoogaSoft.Shadows;
using UnityEngine;

namespace LoogaSoft.VirtualGeometry
{
    /// <summary>
    /// The cached shadow fills that lost clusters because their shared list budget was full (a world load fills all cached
    /// levels at once). Their pages keep the missing casters until something draws them again, so each fill waits here
    /// until the budget holds its whole need, and then draws again. One fill draws again in a frame. A level that loses
    /// clusters again and again stops after <see cref="MaximumAttempts"/> redraws, with a warning.
    /// </summary>
    internal sealed class VgFillRetries
    {
        /// <summary>Draws pages of a cached shadow level again, or the whole level.</summary>
        public delegate void RefillAction(int level, bool hasPages, in LoogaShadowPageMask pages);

        /// <summary>The redraws of one level before it stops. A level without a redraw for a minute starts again.</summary>
        public const int MaximumAttempts = 5;

        /// <summary>The seconds between two checks of a fill that waits.</summary>
        public const double CheckSeconds = 0.25;

        private const double ResetSeconds = 60.0;
        // The old need of an idle budget member ends after VgCapacity.BudgetPeakSeconds, so this wait is not normal.
        private const double WarningSeconds = 30.0;

        private sealed class Retry
        {
            public VgCapacity Capacity;
            public int Level;
            public bool HasPages;
            public LoogaShadowPageMask Pages;
            public double AddTime;
            public double NextCheck;
        }

        private readonly RefillAction _refill;
        private readonly List<Retry> _retries = new();
        // For each level: the redraws and the time of the last one.
        private readonly Dictionary<int, (int Count, double Time)> _attempts = new();
        private bool _reported;

        public VgFillRetries(RefillAction refill)
        {
            _refill = refill;
        }

        /// <summary>The fills that wait for room.</summary>
        public int Count => _retries.Count;

        /// <summary>
        /// Adds a fill whose need the budget did not hold. A second fill of a level that waits makes the whole level draw
        /// again, because a retry keeps the pages of one fill.
        /// </summary>
        public void Add(VgCapacity capacity, int level, bool hasPages, in LoogaShadowPageMask pages)
        {
            double now = VgCapacity.Clock();
            if (_attempts.TryGetValue(level, out (int Count, double Time) attempts))
            {
                if (now - attempts.Time >= ResetSeconds)
                {
                    _attempts.Remove(level);
                }
                else if (attempts.Count >= MaximumAttempts)
                {
                    Report(capacity, level);
                    return;
                }
            }
            foreach (Retry retry in _retries)
            {
                if (retry.Level != level || retry.Capacity != capacity) continue;

                retry.HasPages &= hasPages && retry.Pages.Frame == pages.Frame;
                return;
            }
            _retries.Add(new Retry
            {
                Capacity = capacity, Level = level, HasPages = hasPages, Pages = pages, AddTime = now,
                NextCheck = now + CheckSeconds
            });
        }

        /// <summary>Draws the first waiting fill again whose need now fits. Call it once per frame.</summary>
        public void Update()
        {
            if (_retries.Count == 0) return;

            double now = VgCapacity.Clock();
            for (int index = 0; index < _retries.Count; index++)
            {
                Retry retry = _retries[index];
                if (now < retry.NextCheck) continue;

                retry.NextCheck = now + CheckSeconds;
                if (!retry.Capacity.TryGrowToUnmetNeed())
                {
                    if (now - retry.AddTime >= WarningSeconds) Report(retry.Capacity, retry.Level);
                    continue;
                }

                _retries.RemoveAt(index);
                _attempts.TryGetValue(retry.Level, out (int Count, double Time) attempts);
                _attempts[retry.Level] = (attempts.Count + 1, now);
                _refill(retry.Level, retry.HasPages, retry.Pages);
                return;
            }
        }

        private void Report(VgCapacity capacity, int level)
        {
            if (_reported) return;

            _reported = true;
            VgCapacityBudget budget = capacity.Budget;
            Debug.LogWarning($"Looga virtual geometry: the {budget?.Name} of cached shadow level {level} do not fit their " +
                $"shared budget ({budget?.UsedListEntries} of {budget?.ListEntries} cluster and {budget?.UsedBrickEntries} " +
                $"of {budget?.BrickEntries} brick entries in use). Some shadow casters stay missing in this level. Raise " +
                "the maximum cluster capacity to raise the budget.");
        }
    }
}
