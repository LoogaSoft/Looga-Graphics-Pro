using System;
using NUnit.Framework;
using UnityEngine;

namespace LoogaSoft.Instancing.Tests
{
    public sealed class InstanceShadowMotionTests
    {
        [Test]
        public void WindCacheClassCountsTheDistancesThatASplitIsSafeFor()
        {
            var owner = new object();
            try
            {
                Assert.That(InstanceShadowSplits.GetWindCacheClass(59f, 60f), Is.EqualTo(0));
                Assert.That(InstanceShadowSplits.GetWindCacheClass(60f, 60f), Is.EqualTo(1));
                InstanceShadowSplits.SetFreezeDistances(owner, new[] { 20f, 90f });
                Assert.That(InstanceShadowSplits.GetWindCacheClass(10f, 60f), Is.EqualTo(0));
                Assert.That(InstanceShadowSplits.GetWindCacheClass(20f, 60f), Is.EqualTo(1));
                Assert.That(InstanceShadowSplits.GetWindCacheClass(70f, 60f), Is.EqualTo(2));
                Assert.That(InstanceShadowSplits.GetWindCacheClass(90f, 60f), Is.EqualTo(3));
                InstanceShadowSplits.SetFreezeDistances(owner, null);
                Assert.That(InstanceShadowSplits.GetWindCacheClass(90f, 60f), Is.EqualTo(1));
            }
            finally
            {
                InstanceShadowSplits.SetFreezeDistances(owner, null);
            }
        }

        [Test]
        public void PublishedWindSafeDistancesReachTheCull()
        {
            var host = new GameObject("Shadow motion test light") { hideFlags = HideFlags.HideAndDontSave };
            try
            {
                var light = host.AddComponent<Light>();
                InstanceShadowSplits.SetTexelSizes(light, new[] { 0.1f, 0.5f, 2f }, 0, 0, 0b100, new[] { 0f, -3f, 68f });
                Assert.That(InstanceShadowSplits.TryGetTexelSizes(light.GetInstanceID(), 3, out _, out _, out _,
                    out int windCachedSplits, out float[] distances), Is.True);
                Assert.That(windCachedSplits, Is.EqualTo(0b100));
                // Negative distances are published as zero.
                Assert.That(distances[0], Is.EqualTo(0f));
                Assert.That(distances[1], Is.EqualTo(0f));
                Assert.That(distances[2], Is.EqualTo(68f));
                InstanceShadowSplits.SetTexelSizes(light, new[] { 0.1f, 0.5f, 2f });
                InstanceShadowSplits.TryGetTexelSizes(light.GetInstanceID(), 3, out _, out _, out _, out _, out distances);
                Assert.That(distances[2], Is.EqualTo(0f));
                InstanceShadowSplits.Clear(light);
            }
            finally
            {
                UnityEngine.Object.DestroyImmediate(host);
            }
        }

        [Test]
        public void QualityRejectsInvalidShadowMotion()
        {
            InstanceQualitySettings quality = InstanceQualitySettings.Default;
            quality.ShadowMotion = InstanceShadowMotion.FreezeBeyond;
            quality.ShadowFreezeDistance = 30f;
            Assert.DoesNotThrow(() => quality.Validate(false));
            quality.ShadowFreezeDistance = -1f;
            Assert.Throws<ArgumentOutOfRangeException>(() => quality.Validate(false));
            quality.ShadowFreezeDistance = 0f;
            quality.ShadowMotion = (InstanceShadowMotion)7;
            Assert.Throws<ArgumentOutOfRangeException>(() => quality.Validate(false));
        }
    }
}
