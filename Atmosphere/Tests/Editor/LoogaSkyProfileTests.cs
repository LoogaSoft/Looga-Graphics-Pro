using NUnit.Framework;
using UnityEngine;
using UnityEngine.Rendering;
using UnityEngine.Rendering.Universal;

namespace LoogaSoft.Atmosphere.Tests
{
    /// <summary>
    /// Checks the sky profile: the blend of time keys, the sun path, and that a sky gives the same result for the same
    /// input.
    /// </summary>
    public sealed class LoogaSkyProfileTests
    {
        private LoogaSkyProfile _profile;

        [SetUp]
        public void SetUp()
        {
            _profile = ScriptableObject.CreateInstance<LoogaSkyProfile>();
        }

        [TearDown]
        public void TearDown()
        {
            Object.DestroyImmediate(_profile);
        }

        [Test]
        public void ValuesThatAreNotSetKeepTheComponentValue()
        {
            var state = new LoogaSkyState();
            state.Evaluate(_profile, 12f);
            Assert.That(state.Fog.fogDensity.Or(0.7f), Is.EqualTo(0.7f));

            _profile.BaseSettings.fog.fogDensity.Set(0.05f);
            state.Evaluate(_profile, 12f);
            Assert.That(state.Fog.fogDensity.Or(0.7f), Is.EqualTo(0.05f));

            state.Evaluate(null, 12f);
            Assert.That(state.Fog.fogDensity.Or(0.7f), Is.EqualTo(0.7f));
        }

        [Test]
        public void KeysBlendAndUntickedValuesReturnToTheBase()
        {
            _profile.BaseSettings.fog.fogDensity.Set(1f);
            _profile.BaseSettings.fog.startDistance.Set(500f);
            AddKey(6f).settings.fog.fogDensity.Set(3f);
            AddKey(12f);
            var state = new LoogaSkyState();

            state.Evaluate(_profile, 6f);
            Assert.That(state.Fog.fogDensity.Value, Is.EqualTo(3f));
            state.Evaluate(_profile, 9f);
            Assert.That(state.Fog.fogDensity.Value, Is.EqualTo(2f).Within(1e-5f));
            state.Evaluate(_profile, 12f);
            Assert.That(state.Fog.fogDensity.Value, Is.EqualTo(1f));
            // 12:00 to 6:00 of the next day are 18 hours.
            state.Evaluate(_profile, 21f);
            Assert.That(state.Fog.fogDensity.Value, Is.EqualTo(2f).Within(1e-5f));
            Assert.That(state.Fog.startDistance.Value, Is.EqualTo(500f));
        }

        [Test]
        public void KeyWithoutBaseValueChangesNothing()
        {
            AddKey(6f).settings.clouds.coverage.Set(1f);
            var state = new LoogaSkyState();
            state.Evaluate(_profile, 6f);
            Assert.That(state.Clouds.coverage.IsSet, Is.False);
        }

        [Test]
        public void MidnightIsTheSameFromBothSides()
        {
            _profile.BaseSettings.sun.illuminance.Set(100f);
            AddKey(2f).settings.sun.illuminance.Set(200f);
            AddKey(22f).settings.sun.illuminance.Set(400f);
            var state = new LoogaSkyState();
            state.Evaluate(_profile, 0f);
            float start = state.Sun.illuminance.Value;
            state.Evaluate(_profile, 24f);
            Assert.That(state.Sun.illuminance.Value, Is.EqualTo(start));
            Assert.That(start, Is.EqualTo(300f).Within(1e-3f));
        }

        [Test]
        public void EvaluateReportsOnlyRealChanges()
        {
            _profile.BaseSettings.atmosphere.mieScatteringScale.Set(0.01f);
            var state = new LoogaSkyState();
            Assert.That(state.Evaluate(_profile, 12f), Is.True);
            Assert.That(state.Evaluate(_profile, 13f), Is.False);
            _profile.BaseSettings.atmosphere.mieScatteringScale.Set(0.02f);
            Assert.That(state.Evaluate(_profile, 13f), Is.True);
        }

        [Test]
        public void EvaluateMakesNoGarbage()
        {
            _profile.BaseSettings.fog.fogDensity.Set(1f);
            _profile.BaseSettings.sun.color.Set(Color.white);
            AddKey(6f).settings.fog.fogDensity.Set(3f);
            AddKey(18f).settings.sun.color.Set(Color.red);
            var state = new LoogaSkyState();
            state.Evaluate(_profile, 1f);
            long before = System.GC.GetAllocatedBytesForCurrentThread();
            for (int index = 0; index < 100; index++) state.Evaluate(_profile, index * 0.24f);
            Assert.That(System.GC.GetAllocatedBytesForCurrentThread() - before, Is.Zero);
        }

        [Test]
        public void PostProcessingBlendsBetweenKeysAndReturnsToTheBase()
        {
            VolumeProfile baseProfile = CreatePostProfile(1f, 10f);
            VolumeProfile dusk = CreatePostProfile(3f, null);
            var gameObject = new GameObject("Sky test") { hideFlags = HideFlags.HideAndDontSave };
            gameObject.SetActive(false);
            var sky = gameObject.AddComponent<LoogaSky>();
            var postProcessing = new LoogaSkyPostProcessing();
            try
            {
                postProcessing.Evaluate(sky, baseProfile, null, dusk, 0.5f);
                ColorAdjustments blended = GetAdjustments(postProcessing.Blended);
                Assert.That(blended.postExposure.value, Is.EqualTo(2f).Within(1e-5f));
                Assert.That(blended.contrast.value, Is.EqualTo(10f));
                Assert.That(blended.saturation.overrideState, Is.False);

                postProcessing.Evaluate(sky, baseProfile, dusk, null, 1f);
                Assert.That(blended.postExposure.value, Is.EqualTo(1f));
                Assert.That(GetAdjustments(baseProfile).postExposure.value, Is.EqualTo(1f));
                Assert.That(GetAdjustments(dusk).postExposure.value, Is.EqualTo(3f));

                postProcessing.Evaluate(sky, null, null, null, 0f);
                Assert.That(postProcessing.Blended == null, Is.True);
            }
            finally
            {
                postProcessing.Dispose();
                Object.DestroyImmediate(gameObject);
                DestroyPostProfile(baseProfile);
                DestroyPostProfile(dusk);
            }
        }

        private static VolumeProfile CreatePostProfile(float postExposure, float? contrast)
        {
            var profile = ScriptableObject.CreateInstance<VolumeProfile>();
            ColorAdjustments adjustments = profile.Add<ColorAdjustments>();
            adjustments.postExposure.Override(postExposure);
            if (contrast.HasValue)
            {
                adjustments.contrast.Override(contrast.Value);
            }

            return profile;
        }

        private static ColorAdjustments GetAdjustments(VolumeProfile profile)
        {
            Assert.That(profile.TryGet(out ColorAdjustments adjustments), Is.True);
            return adjustments;
        }

        private static void DestroyPostProfile(VolumeProfile profile)
        {
            foreach (VolumeComponent component in profile.components) Object.DestroyImmediate(component);
            Object.DestroyImmediate(profile);
        }

        private LoogaSkyTimeKey AddKey(float hour)
        {
            var key = new LoogaSkyTimeKey { hour = hour };
            _profile.TimeKeys.Add(key);
            return key;
        }
    }
}
