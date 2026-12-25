using LoogaSoft.Shadows;
using NUnit.Framework;

namespace LoogaSoft.VirtualGeometry.Tests
{
    // The reach of the shadow levels: the picture must not ask for texels that it cannot show, and the pages must fit the pool without
    // steps back and forth.
    public sealed class LoogaShadowReachTests
    {
        private const int Pool = 9999;

        [TestCase(1871f, 8192, 1f)]
        [TestCase(1695f, 8192, 1f)]
        [TestCase(687f, 2048, 1f)]
        [TestCase(687f, 8192, 0.45f)]
        public void ThePictureGivesTheReach(float pixelsPerRadian, int resolution, float reach)
        {
            Assert.That(LoogaShadowReach.FromSteps(LoogaShadowReach.GetPictureSteps(pixelsPerRadian, resolution)),
                Is.InRange(reach, reach * 1.1f));
        }

        // The pages follow the square of the reach, with a part that does not change (the resident pages).
        [TestCase(11500)]
        [TestCase(20000)]
        [TestCase(60000)]
        public void APoolThatIsTooSmallSettles(int fullPages)
        {
            var pressure = new LoogaShadowReach.Pressure();
            int changes = 0;
            int lastChange = 0;
            for (int frame = 10; frame < 3000; frame++)
            {
                // The feedback is five frames old.
                if (!pressure.Update(frame - 5, frame, Needed(fullPages, pressure.Steps), Pool)) continue;

                changes++;
                lastChange = frame;
            }
            Assert.That(Needed(fullPages, pressure.Steps), Is.LessThanOrEqualTo(Pool));
            Assert.That(changes, Is.LessThanOrEqualTo(4), "changes");
            Assert.That(lastChange, Is.LessThan(60), "the last change");
        }

        [Test]
        public void TheReachComesBackWhenThePagesFitAgain()
        {
            var pressure = new LoogaShadowReach.Pressure();
            for (int frame = 10; frame < 100; frame++) pressure.Update(frame - 5, frame, Needed(20000, pressure.Steps), Pool);
            Assert.That(pressure.Steps, Is.GreaterThan(0));
            for (int frame = 100; frame < 3000; frame++) pressure.Update(frame - 5, frame, Needed(6000, pressure.Steps), Pool);
            Assert.That(pressure.Steps, Is.Zero);
        }

        private static int Needed(int fullPages, int steps)
        {
            float reach = LoogaShadowReach.FromSteps(steps);
            return 1000 + (int)((fullPages - 1000) * reach * reach);
        }
    }
}
