using LoogaSoft.Shadows;
using NUnit.Framework;

namespace LoogaSoft.VirtualGeometry.Tests
{
    // The depth box of the shadow levels: it must hold all receivers while a cached level keeps its depth.
    public sealed class LoogaShadowDepthTests
    {
        [TestCase(100f, 10f)]
        [TestCase(2500f, 500f)]
        [TestCase(100f, 4000f)]
        public void TheBoxHoldsTheReceiversDuringTheHold(float shadowDistance, float depthRange)
        {
            LoogaShadowResolvedSettings settings = Resolve(shadowDistance, depthRange);
            float farthest = settings.ShadowDistance + settings.DepthHold;

            Assert.That(settings.DepthHold, Is.GreaterThan(0f));
            Assert.That(settings.DepthReach, Is.GreaterThan(farthest), "away from the light");
            // Casters toward the light need more room.
            Assert.That(settings.DepthRange - settings.DepthReach, Is.GreaterThan(farthest + settings.ShadowDistance),
                "toward the light");
        }

        private static LoogaShadowResolvedSettings Resolve(float shadowDistance, float depthRange)
        {
            LoogaShadowSettings settings = LoogaShadowSettings.Create(LoogaShadowQuality.High, true, 8f, shadowDistance,
                depthRange, 0.53f, 1f, 3f, 0.0012f, 0.0005f, 0.12f, LoogaShadowNormalsSource.GBuffer,
                LoogaShadowDebugView.Off);
            return LoogaShadowResolvedSettings.Resolve(settings, null);
        }
    }
}
