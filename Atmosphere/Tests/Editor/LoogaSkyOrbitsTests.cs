using NUnit.Framework;
using UnityEngine;

namespace LoogaSoft.Atmosphere.Tests
{
    /// <summary>
    /// Checks the sky of the observer: the path of the sun, seasons, phases, eclipses and a parent that stays in place.
    /// </summary>
    public sealed class LoogaSkyOrbitsTests
    {
        private LoogaSkyProfile _profile;
        private LoogaSkyOrbits _orbits;

        [SetUp]
        public void SetUp()
        {
            _profile = ScriptableObject.CreateInstance<LoogaSkyProfile>();
            _orbits = new LoogaSkyOrbits();
        }

        [TearDown]
        public void TearDown()
        {
            Object.DestroyImmediate(_profile);
        }

        [Test]
        public void SunRisesAtSixAndSetsAtEighteen()
        {
            _profile.SetNoonSun(45f, 145f);
            AssertSun(12f, 45f, 145f);
            AssertSun(6f, 0f, 55f);
            AssertSun(18f, 0f, 235f);
            AssertSun(0f, -45f, 325f);
        }

        [Test]
        public void SunMovesEvenly()
        {
            _profile.SetNoonSun(70f, 200f);
            for (float hour = 0f; hour < 24f; hour += 0.5f)
            {
                Vector3 from = GetSun(0.0, hour);
                Assert.That(Vector3.Angle(from, GetSun(0.0, hour + 0.5f)), Is.EqualTo(7.5f).Within(0.01f), $"hour {hour}");
            }
        }

        [Test]
        public void NoonIsTheHighestSunOnEveryDayOfTheYear()
        {
            CreateEarth(out _, out LoogaSkyBody earth, out _);
            earth.axisTilt = 23.4f;
            _profile.SetNoonSun(45f, 180f);
            float lowest = 90f;
            float highest = 0f;
            for (int day = 0; day < 360; day += 30)
            {
                float noon = GetElevation(GetSun(day, 12f));
                Assert.That(noon, Is.GreaterThan(GetElevation(GetSun(day, 11.5f))), $"day {day}");
                Assert.That(noon, Is.GreaterThan(GetElevation(GetSun(day, 12.5f))), $"day {day}");
                lowest = Mathf.Min(lowest, noon);
                highest = Mathf.Max(highest, noon);
            }

            // Summer and winter are the axis tilt above and below the equinox.
            Assert.That(highest, Is.EqualTo(45f + 23.4f).Within(1f));
            Assert.That(lowest, Is.EqualTo(45f - 23.4f).Within(1f));
        }

        [Test]
        public void MoonShowsItsPhases()
        {
            CreateEarth(out _, out _, out LoogaSkyBody moon);
            // The sun is at the centre and the earth at +x, so the moon at 180 degrees is between them.
            moon.startAngle = 180f;
            LoogaSkyBodyView newMoon = GetView(moon, 0.0, 12f, 0.5);
            Assert.That(Vector3.Dot(newMoon.LightDirection, newMoon.Direction), Is.GreaterThan(0.98f));

            moon.startAngle = 0f;
            LoogaSkyBodyView fullMoon = GetView(moon, 0.0, 0f, 0.0);
            Assert.That(Vector3.Dot(fullMoon.LightDirection, fullMoon.Direction), Is.LessThan(-0.98f));
            Assert.That(fullMoon.Direction.y, Is.GreaterThan(0.5f), "A full moon is high at midnight.");
            Assert.That(fullMoon.AngularRadius * Mathf.Rad2Deg, Is.EqualTo(0.259f).Within(0.01f));
        }

        [Test]
        public void MoonBetweenSunAndObserverMakesAnEclipse()
        {
            CreateEarth(out _, out LoogaSkyBody earth, out LoogaSkyBody moon);
            earth.periodDays = 1e9;
            moon.periodDays = 1e9;
            moon.startAngle = 180f;
            _orbits.Evaluate(_profile, 0.0, 12f);
            float sunRadius = 0.2f * Mathf.Deg2Rad;
            Assert.That(_orbits.GetSunVisibility(_orbits.SunDirection, sunRadius), Is.EqualTo(0f));

            moon.blocksSun = false;
            Assert.That(_orbits.GetSunVisibility(_orbits.SunDirection, sunRadius), Is.EqualTo(1f));

            moon.blocksSun = true;
            moon.startAngle = 190f;
            _orbits.Evaluate(_profile, 0.0, 12f);
            Assert.That(_orbits.GetSunVisibility(_orbits.SunDirection, sunRadius), Is.EqualTo(1f));
        }

        [Test]
        public void CoveredShareOfTwoDiscs()
        {
            Assert.That(LoogaSkyOrbits.GetCoveredShare(1f, 1f, 2f), Is.EqualTo(0f));
            Assert.That(LoogaSkyOrbits.GetCoveredShare(1f, 2f, 0.5f), Is.EqualTo(1f));
            Assert.That(LoogaSkyOrbits.GetCoveredShare(1f, 0.5f, 0.1f), Is.EqualTo(0.25f).Within(1e-6f));
            // Equal discs at one radius: 2/3 - sqrt(3) / (2 pi).
            Assert.That(LoogaSkyOrbits.GetCoveredShare(1f, 1f, 1f), Is.EqualTo(0.391002f).Within(1e-5f));
            // A very large disc with its edge on the centre covers half.
            Assert.That(LoogaSkyOrbits.GetCoveredShare(0.005f, 0.6f, 0.6f), Is.EqualTo(0.5f).Within(0.01f));
        }

        [Test]
        public void ParentStaysInPlaceWhenTheObserverShowsItTheSameSide()
        {
            LoogaSkyBody sun = AddSun();
            LoogaSkyBody giant = _profile.AddBody("Giant", LoogaSkyBodyLook.Planet);
            giant.placement = LoogaSkyBodyPlacement.Orbiting;
            giant.parentId = sun.id;
            giant.distanceKm = 7e8;
            giant.periodDays = 4000.0;
            giant.radiusKm = 70000f;
            LoogaSkyBody observer = _profile.AddBody("Moon", LoogaSkyBodyLook.Planet);
            observer.parentId = giant.id;
            observer.distanceKm = 132000.0;
            observer.sameSideToParent = true;
            observer.parentHourAngle = 60f;
            _profile.ObserverId = observer.id;
            _profile.SetNoonSun(50f, 180f);

            LoogaSkyBodyView first = GetView(giant, 0.0, 3f, 0.0);
            float lowestPhase = 1f;
            float highestPhase = -1f;
            for (float hour = 0f; hour < 24f; hour += 1f)
            {
                LoogaSkyBodyView view = GetView(giant, 5.0, hour, 0.0);
                Assert.That(Vector3.Angle(view.Direction, first.Direction), Is.LessThan(0.05f), $"hour {hour}");
                float phase = Vector3.Dot(view.Direction, view.LightDirection);
                lowestPhase = Mathf.Min(lowestPhase, phase);
                highestPhase = Mathf.Max(highestPhase, phase);
            }

            // The sun goes around, so the giant goes from new to full in one day.
            Assert.That(lowestPhase, Is.LessThan(-0.95f));
            Assert.That(highestPhase, Is.GreaterThan(0.95f));
            Assert.That(first.AngularRadius * Mathf.Rad2Deg, Is.EqualTo(32.03f).Within(0.1f));
        }

        [Test]
        public void PlacedBodyKeepsItsDirectionAndDrawsBehindNearerBodies()
        {
            LoogaSkyBody near = _profile.AddBody("Near", LoogaSkyBodyLook.Planet);
            near.radiusKm = 10f;
            LoogaSkyBody far = _profile.AddBody("Far", LoogaSkyBodyLook.Planet);
            far.radiusKm = 1000f;
            far.azimuth = 90f;
            far.elevation = 0f;
            _orbits.Evaluate(_profile, 3.0, 17f);
            Assert.That(_orbits.Views[0].Body, Is.SameAs(far));
            Assert.That(Vector3.Angle(_orbits.Views[0].Direction, Vector3.right), Is.LessThan(0.01f));
            Assert.That(_orbits.Views[0].LightDirection, Is.EqualTo(Vector3.zero));
        }

        [Test]
        public void LeanTurnsThePoleTowardTheViewer()
        {
            LoogaSkyBody body = _profile.AddBody("Leaning", LoogaSkyBodyLook.Planet);
            body.roll = 25f;
            body.lean = 30f;
            _orbits.Evaluate(_profile, 0.0, 12f);
            LoogaSkyBodyView view = _orbits.Views[0];
            Assert.That(Vector3.Dot(view.Axis, -view.Direction), Is.EqualTo(0.5f).Within(1e-5f));
            Assert.That(Vector3.Dot(view.Axis, view.Meridian), Is.EqualTo(0f).Within(1e-5f));
            Assert.That(view.Meridian.magnitude, Is.EqualTo(1f).Within(1e-5f));
        }

        [Test]
        public void OvalOrbitKeepsItsNearestAndFarthestDistance()
        {
            var body = new LoogaSkyBody { distanceKm = 1000.0, eccentricity = 0.6f, periodDays = 10.0 };
            Assert.That(Unity.Mathematics.math.length(LoogaSkyOrbits.GetOrbitOffset(body, 0.0)), Is.EqualTo(400.0).Within(1e-3));
            Assert.That(Unity.Mathematics.math.length(LoogaSkyOrbits.GetOrbitOffset(body, 5.0)), Is.EqualTo(1600.0).Within(1e-3));
        }

        private LoogaSkyBody AddSun()
        {
            LoogaSkyBody sun = _profile.AddBody("Sun", LoogaSkyBodyLook.Sun);
            sun.placement = LoogaSkyBodyPlacement.Orbiting;
            return sun;
        }

        private void CreateEarth(out LoogaSkyBody sun, out LoogaSkyBody earth, out LoogaSkyBody moon)
        {
            sun = AddSun();
            earth = _profile.AddBody("Earth", LoogaSkyBodyLook.Planet);
            earth.parentId = sun.id;
            earth.distanceKm = 1.496e8;
            earth.periodDays = 360.0;
            moon = _profile.AddBody("Moon", LoogaSkyBodyLook.Planet);
            moon.placement = LoogaSkyBodyPlacement.Orbiting;
            moon.parentId = earth.id;
            moon.distanceKm = 384400.0;
            moon.periodDays = 27.3;
            moon.radiusKm = 1737f;
            _profile.ObserverId = earth.id;
        }

        private LoogaSkyBodyView GetView(LoogaSkyBody body, double day, float hour, double dayOffset)
        {
            // The offset moves the start of the day, so the test hour is at time 0 of the orbits.
            _orbits.Evaluate(_profile, day - dayOffset, hour);
            foreach (LoogaSkyBodyView view in _orbits.Views)
            {
                if (view.Body == body) return view;
            }

            Assert.Fail("The body has no view.");
            return default;
        }

        private Vector3 GetSun(double day, float hour)
        {
            _orbits.Evaluate(_profile, day, hour);
            return _orbits.SunDirection;
        }

        private static float GetElevation(Vector3 direction)
        {
            return Mathf.Asin(direction.y) * Mathf.Rad2Deg;
        }

        private void AssertSun(float hour, float elevation, float azimuth)
        {
            Vector3 expected = LoogaSkyProfile.GetDirection(elevation, azimuth);
            Assert.That((GetSun(0.0, hour) - expected).magnitude, Is.LessThan(1e-5f), $"hour {hour}");
        }
    }
}
