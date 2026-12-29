#if UNITY_EDITOR_WIN
using System;
using System.Linq;
using NUnit.Framework;
using UnityEngine.LowLevel;
using UnityEngine.PlayerLoop;

namespace LoogaSoft.Latency.Tests
{
    public sealed class LoogaLatencyTests
    {
        // A Unity update can move the steps of the frame. The marks must stay around the drawing and the present.
        [Test]
        public void AddSteps_PutsMarksAroundDrawingAndPresent()
        {
            PlayerLoopSystem loop = PlayerLoop.GetDefaultPlayerLoop();
            Assert.IsTrue(LoogaLatency.AddSteps(ref loop));

            PlayerLoopSystem phase = loop.subSystemList.Last(system => system.type == typeof(PostLateUpdate));
            Type[] steps = phase.subSystemList.Select(step => step.type).ToArray();
            int render = Array.IndexOf(steps, typeof(PostLateUpdate.FinishFrameRendering));
            int present = Array.IndexOf(steps, typeof(PostLateUpdate.PresentAfterDraw));

            Assert.AreEqual(typeof(PostLateUpdate), loop.subSystemList[^1].type, "The wait must be the last step of the frame.");
            Assert.AreEqual(typeof(LoogaLatency), steps[render - 1]);
            Assert.AreEqual(typeof(LoogaLatency), steps[present - 1]);
            Assert.AreEqual(typeof(LoogaLatency), steps[present + 1]);
            Assert.AreEqual(typeof(LoogaLatency), steps[^1]);
            Assert.AreEqual(4, steps.Count(type => type == typeof(LoogaLatency)));
        }

        [Test]
        public void AddSteps_WithoutKnownSteps_ChangesNothing()
        {
            var loop = new PlayerLoopSystem { subSystemList = new[] { new PlayerLoopSystem { type = typeof(PostLateUpdate) } } };
            Assert.IsFalse(LoogaLatency.AddSteps(ref loop));
            Assert.IsNull(loop.subSystemList[0].subSystemList);
        }
    }
}
#endif
