using NUnit.Framework;

namespace LoogaSoft.VirtualGeometry.Tests
{
    public sealed class VgCapacityTests
    {
        #region Tests
        [Test]
        public void ListsGrowToTheNextPowerOfTwoWithAMargin()
        {
            Assert.That(VgCapacity.Grow(1024, 1000, 1 << 22), Is.EqualTo(1024), "fits");
            Assert.That(VgCapacity.Grow(1024, 1025, 1 << 22), Is.EqualTo(2048), "1025 + 256 -> 2048");
            Assert.That(VgCapacity.Grow(64, 17589, 1 << 22), Is.EqualTo(32768), "one step from 64");
            Assert.That(VgCapacity.Grow(64, 30000, 1 << 22), Is.EqualTo(65536), "margin crosses 32768");
            Assert.That(VgCapacity.Grow(1024, 5000, 4096), Is.EqualTo(4096), "maximum");
            Assert.That(VgCapacity.Grow(8192, 9000, 4096), Is.EqualTo(8192), "never below the current");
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
