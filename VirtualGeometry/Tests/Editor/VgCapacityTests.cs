using NUnit.Framework;
using UnityEngine;

namespace LoogaSoft.VirtualGeometry.Tests
{
    public sealed class VgCapacityTests
    {
        #region Tests
        [Test]
        public void ListsGrowWithAMarginToAnEighthOfAPowerOfTwo()
        {
            Assert.That(VgCapacity.Grow(1024, 1000, 1 << 22), Is.EqualTo(1024), "fits");
            Assert.That(VgCapacity.Grow(1024, 1025, 1 << 22), Is.EqualTo(1536), "1025 + 256 = 1281 -> 6 x 256");
            Assert.That(VgCapacity.Grow(64, 17589, 1 << 22), Is.EqualTo(24576), "21986 -> 6 x 4096");
            Assert.That(VgCapacity.Grow(64, 30000, 1 << 22), Is.EqualTo(40960), "37500 -> 5 x 8192");
            Assert.That(VgCapacity.Grow(1, 878000, 1 << 22), Is.EqualTo(1310720),
                "a full refill of a coarse Kubera World level: 1,097,500 -> 5 x 262144, not 2 M");
            Assert.That(VgCapacity.Grow(1024, 5000, 4096), Is.EqualTo(4096), "maximum");
            Assert.That(VgCapacity.Grow(8192, 9000, 4096), Is.EqualTo(8192), "never below the current");
        }

        [Test]
        public void ListsThatGrowAheadGrowBeforeTheyAreFull()
        {
            Assert.That(VgCapacity.Grow(1024, 819, 1 << 22, true), Is.EqualTo(1024), "819 + 204 = 1023 fits");
            Assert.That(VgCapacity.Grow(1024, 900, 1 << 22, true), Is.EqualTo(1280), "900 + 225 = 1125 -> 5 x 256");
            Assert.That(VgCapacity.Grow(1280, 900, 1 << 22, true), Is.EqualTo(1280), "the same need does not grow again");
            Assert.That(VgCapacity.Grow(4096, 4000, 4096, true), Is.EqualTo(4096), "maximum");

            var capacity = new VgCapacity("test lists", 1024, 1 << 22, 1024) { GrowsAhead = true };
            capacity.Update(900, 100);
            Assert.That(capacity.List, Is.EqualTo(1280), "a need below the capacity grows the list");
            Assert.That(capacity.Deferred, Is.EqualTo(1024), "a list with room keeps its size");
        }

        [Test]
        public void ListsShrinkOnlyAfterLowUseToTwiceTheNeedAndNotBelowTheMinimum()
        {
            Assert.That(VgCapacity.Shrink(1 << 20, 300000, 1 << 14), Is.EqualTo(1 << 20),
                "more than a quarter");
            Assert.That(VgCapacity.Shrink(1 << 20, 100000, 1 << 14), Is.EqualTo(1 << 18),
                "2 x 100000 -> 262144");
            Assert.That(VgCapacity.Shrink(1 << 18, 2752, 1 << 14), Is.EqualTo(1 << 14),
                "2 x 2752 -> 8192, minimum 16384 (a Kubera view)");
            Assert.That(VgCapacity.Shrink(1 << 14, 0, 1 << 14), Is.EqualTo(1 << 14), "at the minimum");
        }

        [Test]
        public void CapacityShrinksAfterLowUseFramesAndKeepsTheMinimum()
        {
            var capacity = new VgCapacity("test lists", 1 << 18, 1 << 22, 1 << 14);
            capacity.Update(3000, 6000);
            Assert.That(capacity.List, Is.EqualTo(1 << 18), "no shrink before the low-use frames");
            capacity.Minimum = 1 << 20;
            Assert.That(capacity.Minimum, Is.EqualTo(1 << 18), "the minimum is at most the initial capacity");
            capacity.Minimum = 1;
            Assert.That(capacity.Minimum, Is.EqualTo(64));
        }

        [Test]
        public void BudgetMembersGrowWithinTheBudgetAndTrimToTheirNeed()
        {
            var budget = new VgCapacityBudget("test fill lists");
            budget.SetLimits(1 << 20, 1 << 22);
            var a = new VgCapacity("a", 1 << 16, 1 << 22, 1 << 12);
            var b = new VgCapacity("b", 1 << 16, 1 << 22, 1 << 12);
            var c = new VgCapacity("c", 1 << 16, 1 << 22, 1 << 12);
            budget.Add(a);
            budget.Add(b);
            budget.Add(c);
            Assert.That(a.ShrinksOverTime, Is.False, "a member keeps its size");

            a.Update(100000, 0);
            Assert.That(a.List, Is.EqualTo(131072), "fits the budget: the normal grow");

            // b needs 900000 (wanted 1.18 M): c is idle and goes to its minimum, a gives up its growth margin and keeps
            // its need and a sixteenth, b takes the rest, which holds its need.
            b.Update(900000, 0);
            Assert.That(c.List, Is.EqualTo(1 << 12), "the idle member shrinks");
            Assert.That(a.List, Is.EqualTo(VgCapacity.Tight(100000, 1 << 12)), "a keeps its need and a sixteenth");
            Assert.That(a.List, Is.EqualTo(106304));
            Assert.That(b.List, Is.EqualTo((1 << 20) - 106304 - (1 << 12)), "b grows to the rest of the budget");
            Assert.That(b.List, Is.GreaterThanOrEqualTo(900000), "the rest holds the need of b");
            Assert.That(budget.UsedListEntries, Is.EqualTo(1 << 20));

            // c now needs more than the budget allows: it keeps its lists and its unmet need.
            c.Update(200000, 0);
            Assert.That(c.List, Is.EqualTo(1 << 12), "no room");
            Assert.That(c.LastNeedMet, Is.False);
            Assert.That(b.List, Is.EqualTo((1 << 20) - 106304 - (1 << 12)), "b keeps its need");
            Assert.That(c.TryGrowToUnmetNeed(), Is.False, "a and b still hold the room");
            Assert.That(c.List, Is.EqualTo(1 << 12), "a failed grow changes nothing");
        }

        [Test]
        public void AFillWithoutRoomDrawsAgainWhenTheBudgetHasRoom()
        {
            System.Func<double> clock = VgCapacity.Clock;
            double now = 100.0;
            VgCapacity.Clock = () => now;
            try
            {
                var budget = new VgCapacityBudget("test fill lists");
                budget.SetLimits(1 << 20, 1 << 22);
                var busy = new VgCapacity("busy", 1 << 12, 1 << 22, 1 << 12);
                var late = new VgCapacity("late", 1 << 12, 1 << 22, 1 << 12);
                budget.Add(busy);
                budget.Add(late);
                var levels = new System.Collections.Generic.List<int>();
                var retries = new VgFillRetries((int level, bool hasPages, in LoogaSoft.Shadows.LoogaShadowPageMask pages) =>
                    levels.Add(level));

                // The load spike of one level takes the budget, so the next level does not fit.
                busy.Update(900000, 0);
                late.Update(300000, 0);
                Assert.That(late.LastNeedMet, Is.False);
                retries.Add(late, 7, false, default);
                now += 1.0;
                retries.Update();
                Assert.That(levels, Is.Empty, "no redraw without room: it would lose the same clusters");
                Assert.That(retries.Count, Is.EqualTo(1));

                // The spike is old. The idle level gives its room back, and the fill draws again once, with lists that fit.
                now += VgCapacity.BudgetPeakSeconds;
                retries.Update();
                Assert.That(levels, Is.EqualTo(new[] { 7 }));
                Assert.That(late.List, Is.GreaterThanOrEqualTo(300000), "the lists hold the whole need");
                Assert.That(budget.UsedListEntries, Is.LessThanOrEqualTo(1 << 20));
                now += 1.0;
                retries.Update();
                Assert.That(levels.Count, Is.EqualTo(1), "one redraw");
                late.Update(300000, 0);
                Assert.That(late.LastNeedMet, Is.True);
            }
            finally
            {
                VgCapacity.Clock = clock;
            }
        }

        [Test]
        public void ALevelThatLosesClustersAgainAndAgainStopsWithAWarning()
        {
            System.Func<double> clock = VgCapacity.Clock;
            double now = 100.0;
            VgCapacity.Clock = () => now;
            try
            {
                var budget = new VgCapacityBudget("test fill lists");
                budget.SetLimits(1 << 20, 1 << 22);
                var capacity = new VgCapacity("fill", 1 << 12, 1 << 22, 1 << 12);
                budget.Add(capacity);
                int redraws = 0;
                var retries = new VgFillRetries((int level, bool hasPages, in LoogaSoft.Shadows.LoogaShadowPageMask pages) =>
                    redraws++);
                UnityEngine.TestTools.LogAssert.Expect(UnityEngine.LogType.Warning,
                    new System.Text.RegularExpressions.Regex("shared budget"));
                for (int attempt = 0; attempt < VgFillRetries.MaximumAttempts + 3; attempt++)
                {
                    retries.Add(capacity, 3, false, default);
                    now += 1.0;
                    retries.Update();
                }
                Assert.That(redraws, Is.EqualTo(VgFillRetries.MaximumAttempts));
            }
            finally
            {
                VgCapacity.Clock = clock;
            }
        }

        [Test]
        public void EachListGrowsToItsOwnNeed()
        {
            var capacity = new VgCapacity("test lists", 1 << 12, 1 << 22, 1 << 10, 5);
            capacity.Update(new[] { 0, 100, 30000, 0, 2000 }, 0);
            Assert.That(capacity.Lists.ToArray(), Is.EqualTo(new[] { 4096, 4096, 40960, 4096, 4096 }),
                "only the size bin that needs more grows");
            Assert.That(capacity.List, Is.EqualTo(40960), "the largest list");
            Assert.That(capacity.ListEntries, Is.EqualTo(40960 + 4 * 4096));
        }

        [Test]
        public void ListLayoutPlacesEachListAfterTheLastOne()
        {
            using var buffers = new VgFrameBuffers(VgView.PassLists);
            buffers.EnsureLists(new[] { 64, 128, 4096, 64, 256 }, 1, 512, masked: true, bricks: true);
            var ranges = new Vector4[VgFrameBuffers.ListRangeVectors];
            buffers.GetListRanges(ranges);
            Assert.That(ranges[0], Is.EqualTo(new Vector4(0, 64, 64, 128)), "lists 0 and 1");
            Assert.That(ranges[1], Is.EqualTo(new Vector4(192, 4096, 4288, 64)), "lists 2 and 3");
            Assert.That(ranges[2], Is.EqualTo(new Vector4(4352, 256, 0, 512)),
                "the masked list, then the brick list from the end of the triangle lists");
            Assert.That(buffers.TriangleEntries, Is.EqualTo(4608));
            Assert.That(buffers.ListCapacity, Is.EqualTo(4096));
            Assert.That(buffers.MaskedBinCapacity, Is.EqualTo(256));
            Assert.That(buffers.Visible.count, Is.EqualTo(4608 * VgFrameBuffers.TriangleEntryWords +
                512 * VgFrameBuffers.BrickEntryWords));
        }

        [Test]
        public void VisibleEntriesOfTheLargestListsFitThePixelId()
        {
            // A triangle pixel keeps (entry of all triangle lists + 1) << 7 | triangle below 2^31; a brick pixel keeps
            // 1 << 31 | pass << 30 | (entry of its brick list + 1) << 7 | brick (LoogaVgData.hlsl VgBrickPixelId).
            long lastEntry = VgFrameBuffers.MaximumListEntries - 1;
            Assert.That(((lastEntry + 1) << 7) | 127, Is.LessThan(1L << 31), "triangle ids");
            Assert.That((long)VgView.ListCount * VgCameraRenderer.MaximumListCapacity,
                Is.LessThanOrEqualTo(VgFrameBuffers.MaximumListEntries), "all lists of the largest capacity");
            long brickEntry = VgFrameBuffers.MaximumBrickCapacity - 1;
            Assert.That(((brickEntry + 1) << 7) | 127, Is.LessThan(1L << 30), "brick ids below the pass bit");
            // The byte address of the last entry (two words each) stays below 2^32.
            long entries = (long)VgFrameBuffers.MaximumListEntries + 2L * VgFrameBuffers.MaximumBrickCapacity;
            Assert.That(entries * 8, Is.LessThan(1L << 32), "byte addresses of all lists");
        }

        [Test]
        public void CapacitySettingsAreClamped()
        {
            using var scene = new VgScene { ChangeSink = null };
            using var renderer = new VgCameraRenderer(scene);
            Assert.That(renderer.ClusterListCapacity, Is.EqualTo(1 << 18), "default initial capacity");
            renderer.MaximumClusterCapacity = int.MaxValue;
            Assert.That(renderer.MaximumClusterCapacity, Is.EqualTo(VgCameraRenderer.MaximumListCapacity));
            renderer.InitialClusterCapacity = 1;
            Assert.That(renderer.InitialClusterCapacity, Is.EqualTo(64));
            Assert.That(renderer.ClusterListCapacity, Is.EqualTo(64), "a new initial capacity restarts the lists");
            Assert.That(renderer.DeferredListCapacity, Is.EqualTo(64));
            renderer.MaximumClusterCapacity = 32;
            Assert.That(renderer.MaximumClusterCapacity, Is.EqualTo(64));
            renderer.TileListFactor = 0f;
            Assert.That(renderer.TileListFactor, Is.EqualTo(0.01f));
        }
        #endregion
    }
}
