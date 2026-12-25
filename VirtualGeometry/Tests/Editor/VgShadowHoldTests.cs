using NUnit.Framework;
using UnityEngine;

namespace LoogaSoft.VirtualGeometry.Tests
{
    // The speed rule and the steps of the still shadows of a fast camera (VgShadowHold). VgWindTests has the plants.
    public sealed class VgShadowHoldTests
    {
        private const float FastSpeed = 10f;
        private const float Frame = 1f / 60f;

        private VgShadowHold _hold;
        private Vector3 _position;
        private double _time;

        [SetUp]
        public void StandStill()
        {
            _hold = new VgShadowHold();
            _position = new Vector3(500f, 20f, -300f);
            _time = 100.0;
            Move(0f, 0.5f);
        }

        [Test]
        public void OnlyASteadyFastSpeedStartsTheHold()
        {
            Move(9f, 3f);
            Assert.That(_hold.IsFast, Is.False, "below the speed");
            Assert.That(_hold.Motion, Is.EqualTo(1f), "the shadows sway");
            Move(12f, 0.35f);
            Assert.That(_hold.IsFast, "above the speed");
            Assert.That(_hold.Speed, Is.EqualTo(12f).Within(0.2f));
            Move(8f, 3f);
            Assert.That(_hold.IsFast, "between the two speeds the state stays");
            Move(20f, 1f);
            Move(5f, 0.15f);
            Move(20f, 1f);
            Assert.That(_hold.IsFast, "a short slow moment does not end it");
            Move(5f, 0.5f);
            Assert.That(_hold.IsFast, Is.False, "below the lower speed");
        }

        [Test]
        public void TheFrameRateDoesNotChangeTheSpeed()
        {
            foreach (float frame in new[] { 1f / 240f, 1f / 30f, 1f / 8f })
            {
                StandStill();
                Move(12f, 1f, frame);
                Assert.That(_hold.IsFast, $"12 m/s at {1f / frame:F0} frames per second");
                Assert.That(_hold.Speed, Is.EqualTo(12f).Within(0.2f));
                StandStill();
                Move(8f, 1f, frame);
                Assert.That(_hold.IsFast, Is.False, $"8 m/s at {1f / frame:F0} frames per second");
            }
        }

        // A camera that a physics step moves stands still in some frames.
        [Test]
        public void UnevenStepsCountAsTheirMeanSpeed()
        {
            for (int frame = 0; frame < 60; frame++) Step(frame % 2 == 0 ? 0f : 40f, Frame);
            Assert.That(_hold.IsFast, "20 m/s in uneven steps");
            StandStill();
            for (int frame = 0; frame < 60; frame++) Step(frame % 4 == 0 ? 28f : 0f, Frame);
            Assert.That(_hold.IsFast, Is.False, "7 m/s in uneven steps");
        }

        [Test]
        public void ACameraCutIsNotFastMovement()
        {
            foreach (float distance in new[] { 3f, 12f, 5000f })
            {
                _position.x += distance;
                Move(0f, 1f);
                Assert.That(_hold.IsFast, Is.False, $"a cut of {distance} m");
                Assert.That(_hold.Motion, Is.EqualTo(1f));
            }
            Move(20f, 2f);
            _position.x += 5000f;
            Move(20f, 1f);
            Assert.That(_hold.IsFast, "a cut does not end the hold");
        }

        // Plants go into the stored shadows, or out of them, only while their shadows are in the rest pose, also when the camera
        // changes its speed in the middle. So no shadow jumps.
        [Test]
        public void PlantsChangeSidesOnlyInTheRestPose()
        {
            foreach (float seconds in new[] { 0.35f, 0.5f, 0.75f, 0.95f, 2f })
            {
                StandStill();
                float motion = 1f, moving = 1f;
                for (float time = 0f; time < 4f; time += Frame)
                {
                    Step(time < seconds ? 20f : 0f, Frame);
                    if (_hold.Moving < 1f) Assert.That(_hold.Motion, Is.Zero, $"{seconds} s, at {time:F2} s");
                    Assert.That(Mathf.Abs(_hold.Motion - motion), Is.LessThan(0.1f), "the pose has no jump");
                    Assert.That(Mathf.Abs(_hold.Moving - moving), Is.LessThan(0.1f), "the patches take turns");
                    motion = _hold.Motion;
                    moving = _hold.Moving;
                }
                Assert.That(_hold.Motion, Is.EqualTo(1f), "the shadows sway again");
                Assert.That(_hold.Moving, Is.EqualTo(1f));
            }
            Move(20f, 3f);
            Assert.That(_hold.Motion, Is.Zero);
            Assert.That(_hold.Moving, Is.Zero, "every plant is in the stored shadows");
        }

        [Test]
        public void TheSettingEndsTheHoldInTheSameSteps()
        {
            Move(20f, 3f);
            Step(20f, Frame, false);
            Assert.That(_hold.Moving, Is.GreaterThan(0f).And.LessThan(0.1f), "off: the first patches come back");
            Assert.That(_hold.Motion, Is.Zero);
            for (int frame = 0; frame < 90; frame++) Step(20f, Frame, false);
            Assert.That(_hold.Motion, Is.EqualTo(1f));
            Move(20f, 3f);
            _hold.Update(_position, _time, true, FastSpeed);
            Assert.That(_hold.IsFast, "a second call in a frame changes nothing");
            _hold.Reset();
            Assert.That(_hold.Motion, Is.EqualTo(1f));
            Assert.That(_hold.Moving, Is.EqualTo(1f));
        }

        private void Move(float speed, float seconds, float frame = Frame)
        {
            for (float time = 0f; time < seconds; time += frame) Step(speed, frame);
        }

        private void Step(float speed, float seconds, bool enabled = true)
        {
            _position.z += speed * seconds;
            _time += seconds;
            _hold.Update(_position, _time, enabled, FastSpeed);
        }
    }
}
