using System.Linq;
using NUnit.Framework;
using UnityEditor;
using UnityEngine;
using UnityEngine.Rendering;

namespace LoogaSoft.Instancing.Tests
{
    public class LoogaGpuOverlapTests
    {
        private const int Jobs = 16;
        private const int Values = 4096;
        private const int Steps = 4;

        private bool _enabled;

        [SetUp]
        public void SetUp()
        {
            _enabled = LoogaGpuOverlap.Enabled;
        }

        [TearDown]
        public void TearDown()
        {
            LoogaGpuOverlap.Enabled = _enabled;
        }

        [Test]
        public void Steps_GiveTheSameValues_WithAndWithoutOverlap()
        {
            var shader = AssetDatabase.LoadAssetAtPath<ComputeShader>(
                "Packages/com.loogasoft.loogagraphicspro/Instancing/Tests/Editor/LoogaGpuOverlapTest.compute");
            foreach (bool overlap in new[] { false, true })
            {
                LoogaGpuOverlap.Enabled = overlap;
                bool active = LoogaGpuOverlap.Active;
                (int groups, int waits) = LoogaGpuOverlap.Counts;
                using var values = new GraphicsBuffer(GraphicsBuffer.Target.Structured, Jobs * Values, sizeof(uint));
                values.SetData(new uint[values.count]);
                using var commands = new CommandBuffer();
                commands.SetComputeBufferParam(shader, 0, "_Values", values);
                commands.SetComputeIntParam(shader, "_Rounds", 2000);
                LoogaGpuOverlap.Begin(commands);
                for (int step = 0; step < Steps; step++)
                {
                    if (step > 0) LoogaGpuOverlap.Next(commands);
                    for (int job = 0; job < Jobs; job++)
                    {
                        commands.SetComputeIntParam(shader, "_From", job * Values);
                        commands.SetComputeIntParam(shader, "_To", job * Values);
                        commands.DispatchCompute(shader, 0, Values / 64, 1, 1);
                    }
                }
                LoogaGpuOverlap.End(commands);
                Graphics.ExecuteCommandBuffer(commands);
                var result = new uint[values.count];
                values.GetData(result);

                Assert.That(result.All(value => value == Steps), Is.True, "overlap " + overlap);
                if (!active) continue;

                Assert.That(LoogaGpuOverlap.Counts.Groups, Is.GreaterThan(groups));
                Assert.That(LoogaGpuOverlap.Counts.WaitsRemoved - waits, Is.GreaterThanOrEqualTo((Jobs - 1) * Steps));
                Assert.That(LoogaGpuOverlap.Supported, Is.True);
            }
        }

        [Test]
        public void Marks_DoNothing_WhenOff()
        {
            LoogaGpuOverlap.Enabled = false;
            using var commands = new CommandBuffer();
            LoogaGpuOverlap.Begin(commands);
            LoogaGpuOverlap.Next(commands);
            LoogaGpuOverlap.End(commands);
            Assert.That(commands.sizeInBytes, Is.EqualTo(new CommandBuffer().sizeInBytes));
        }
    }
}
