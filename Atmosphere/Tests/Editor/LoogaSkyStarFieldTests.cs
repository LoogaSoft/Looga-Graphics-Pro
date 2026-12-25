using NUnit.Framework;
using Unity.Mathematics;
using UnityEngine;

namespace LoogaSoft.Atmosphere.Tests
{
    /// <summary>
    /// Checks the generated stars: the same seed gives the same stars, the order goes from bright to dim, and the sky
    /// turns with the sun.
    /// </summary>
    public sealed class LoogaSkyStarFieldTests
    {
        [Test]
        public void TheSameSeedGivesTheSameStars()
        {
            LoogaSkyStar[] first = LoogaSkyStarField.Create(500, 7);
            LoogaSkyStar[] more = LoogaSkyStarField.Create(1000, 7);
            LoogaSkyStar[] other = LoogaSkyStarField.Create(500, 8);
            for (int index = 0; index < first.Length; index++)
            {
                Assert.That(more[index], Is.EqualTo(first[index]), $"star {index}");
            }

            Assert.That(other[0].Direction, Is.Not.EqualTo(first[0].Direction));
        }

        [Test]
        public void CountFollowsTheVisibleBrightness()
        {
            Assert.That(LoogaSkyStarField.GetBrightness(0), Is.EqualTo(1f));
            Assert.That(LoogaSkyStarField.GetCount(1f, 10000), Is.EqualTo(0));
            Assert.That(LoogaSkyStarField.GetCount(0f, 10000), Is.EqualTo(10000));
            float limit = LoogaSkyStarField.GetBrightness(499);
            Assert.That(LoogaSkyStarField.GetCount(limit, 10000), Is.EqualTo(500).Within(1));
        }

        [Test]
        public void StarsCoverTheWholeSky()
        {
            float3 sum = float3.zero;
            LoogaSkyStar[] stars = LoogaSkyStarField.Create(10000, 1);
            foreach (LoogaSkyStar star in stars) sum += Unpack(star.Direction);
            Assert.That(math.length(sum) / stars.Length, Is.LessThan(0.03f));
        }

        [Test]
        public void PackedDirectionKeepsItsPrecision()
        {
            var random = new Unity.Mathematics.Random(5u);
            for (int index = 0; index < 1000; index++)
            {
                float3 direction = random.NextFloat3Direction();
                Assert.That(math.distance(Unpack(LoogaSkyStarField.PackDirection(direction)), direction), Is.LessThan(1e-4f));
            }
        }

        [Test]
        public void StarsTurnWithTheSun()
        {
            var profile = ScriptableObject.CreateInstance<LoogaSkyProfile>();
            var orbits = new LoogaSkyOrbits();
            orbits.Evaluate(profile, 0.0, 12f);
            Vector3 starAtTheSun = orbits.StarRotation.inverse.MultiplyVector(orbits.SunDirection);
            orbits.Evaluate(profile, 0.0, 17f);
            Assert.That((orbits.StarRotation.MultiplyVector(starAtTheSun) - orbits.SunDirection).magnitude, Is.LessThan(1e-5f));
            Object.DestroyImmediate(profile);
        }

        private static float3 Unpack(uint packed)
        {
            float2 octahedral = new float2(packed & 0xffffu, packed >> 16) / 65535f * 2f - 1f;
            var direction = new float3(octahedral, 1f - math.csum(math.abs(octahedral)));
            float fold = math.saturate(-direction.z);
            direction.xy += math.select(fold, -fold, direction.xy >= 0f);
            return math.normalize(direction);
        }
    }
}
