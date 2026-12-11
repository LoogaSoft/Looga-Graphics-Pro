using System;
using System.Linq;
using NUnit.Framework;
using UnityEditor.SceneManagement;
using UnityEngine;
using UnityEngine.Rendering;
using UnityEngine.SceneManagement;
using Object = UnityEngine.Object;

namespace LoogaSoft.Instancing.Tests
{
    public sealed class InstanceVisibilityTests
    {
        private struct BoundsRecord
        {
            internal Vector4 Sphere;
            internal Vector4 Lod;
            internal Vector4 State;
        }

        // A history above 65,535 groups of 64 slots uses a second dispatch row. Each row must clear its own slots, and
        // the slots past the count must keep their values.
        [Test]
        public void ClearHistoryClearsSlotsPastOneDispatchRow()
        {
            if (!SystemInfo.supportsComputeShaders)
            {
                Assert.Ignore("The history clear requires compute shader support.");
            }

            const int rowSlots = 65535 * 64;
            const uint untouched = 0xFFFFFFFF;
            int count = rowSlots + 1000;
            var initial = new uint[(count + 100) * 2];
            Array.Fill(initial, untouched);
            var shader = Object.Instantiate(Resources.Load<ComputeShader>("LoogaInstanceCulling"));
            var history = new GraphicsBuffer(GraphicsBuffer.Target.Structured, count + 100, 8);
            var cmd = new CommandBuffer();
            try
            {
                history.SetData(initial);
                int kernel = shader.FindKernel("ClearHistory");
                cmd.SetComputeIntParam(shader, "_ClearCount", count);
                cmd.SetComputeBufferParam(shader, kernel, "_LodHistory", history);
                InstanceRenderer.DispatchSlots(cmd, shader, kernel, count);
                Graphics.ExecuteCommandBuffer(cmd);

                var result = new uint[initial.Length];
                history.GetData(result);
                int mismatches = 0;
                int first = -1;
                for (int index = 0; index < result.Length; index++)
                {
                    uint expected = index < count * 2 ? 0u : untouched;
                    if (result[index] == expected) continue;
                    mismatches++;
                    if (first < 0)
                    {
                        first = index;
                    }
                }
                Assert.AreEqual(0, mismatches, first < 0 ? string.Empty :
                    $"First mismatch at word {first} of {result.Length}: read {result[first]:X8}.");
            }
            finally
            {
                cmd.Release();
                history.Dispose();
                Object.DestroyImmediate(shader);
            }
        }

        // A streamed range that reuses a slot gets a new generation. The new occupant starts at its own level. With a
        // 6-bit generation, a generation 63 higher matched the old one, and the occupant faded in from the culled level.
        [Test]
        public void ReusedSlotStartsAtItsLevelWithoutAFade()
        {
            var shader = Object.Instantiate(Resources.Load<ComputeShader>("LoogaInstanceCulling"));
            using var bounds = new GraphicsBuffer(GraphicsBuffer.Target.Structured, 1, 48);
            using var history = new GraphicsBuffer(GraphicsBuffer.Target.Structured, 1, 8);
            try
            {
                int updateLod = shader.FindKernel("UpdateLod");
                using var cullBuffers = new CullTestBuffers(shader);
                cullBuffers.Bind(updateLod);
                shader.SetInt("_Count", 1);
                shader.SetInt("_LodCount", 1);
                shader.SetVector("_Lod", new Vector4(1, 0, 1000, 0));
                shader.SetVectorArray("_Thresholds", new[] { new Vector4(0.2f, 0, 0, 0), Vector4.zero });
                shader.SetVector("_TransitionTime", new Vector4(10, 0.5f, 0, 0));
                shader.SetBuffer(updateLod, "_Bounds", bounds);
                shader.SetBuffer(updateLod, "_LodHistory", history);
                history.SetData(new uint[2]);
                var record = new BoundsRecord { Lod = new Vector4(0, 0, 0, 1), State = new Vector4(1, 0, 5, 0) };

                // The old occupant is far from the camera, so it stays at the culled level.
                bounds.SetData(new[] { record });
                shader.SetVector("_Camera", new Vector4(100, 0, 0, 0));
                shader.Dispatch(updateLod, 1, 1, 1);
                var packed = new uint[2];
                history.GetData(packed);
                Assert.AreEqual(1u, packed[0] & 31, "The old occupant is at the culled level.");

                // The new occupant is near the camera and has a generation 63 higher.
                record.State.z = 5 + 63;
                bounds.SetData(new[] { record });
                shader.SetVector("_Camera", new Vector4(1, 0, 0, 0));
                shader.Dispatch(updateLod, 1, 1, 1);
                history.GetData(packed);
                Assert.AreEqual(0u, packed[0] & 31, "The new occupant does not fade out of the culled level.");
                Assert.AreEqual(0u, (packed[0] >> 5) & 31, "The new occupant starts at LOD 0.");
                Assert.AreEqual(69u, packed[1], "The history keeps the full generation + 1.");
            }
            finally
            {
                Object.DestroyImmediate(shader);
            }
        }

        // Measured lists: each bucket writes from its region start, drops the entries past its size, and ClampVisible
        // clamps the draw count and records the raw count as demand.
        [Test]
        public void MeasuredListsClampAndRecordDemand()
        {
            const int count = 300;
            const int start = 7;
            const int size = 40;
            var records = new BoundsRecord[count];
            for (int i = 0; i < count; i++)
            {
                float x = (i % 20) - 10;
                float z = 2 + i / 20;
                records[i] = new BoundsRecord
                {
                    Sphere = new Vector4(x, 0, z, 0.5f),
                    Lod = new Vector4(x, 0, z, 1),
                    State = new Vector4(1, 0, 1, 0)
                };
            }
            var shader = Object.Instantiate(Resources.Load<ComputeShader>("LoogaInstanceCulling"));
            using var bounds = new GraphicsBuffer(GraphicsBuffer.Target.Structured, count, 48);
            using var selection = new GraphicsBuffer(GraphicsBuffer.Target.Structured, count, 16);
            using var visible = new GraphicsBuffer(GraphicsBuffer.Target.Raw, count * 2, 4);
            using var arguments = new GraphicsBuffer(GraphicsBuffer.Target.Raw | GraphicsBuffer.Target.IndirectArguments, 10, 4);
            using var history = new GraphicsBuffer(GraphicsBuffer.Target.Structured, 1, 8);
            using var instances = new GraphicsBuffer(GraphicsBuffer.Target.Raw, 16, 4);
            using var regions = new GraphicsBuffer(GraphicsBuffer.Target.Structured, 2, 8);
            using var demand = new GraphicsBuffer(GraphicsBuffer.Target.Structured, 16, 4);
            try
            {
                bounds.SetData(records);
                regions.SetData(new uint[] { start, size, start + size, 8 });
                demand.SetData(new uint[16]);
                var sentinel = Enumerable.Repeat(0xffffffffu, count * 2).ToArray();
                visible.SetData(sentinel);
                int reset = shader.FindKernel("Reset");
                int cull = shader.FindKernel("Cull");
                int clamp = shader.FindKernel("ClampVisible");
                using var cullBuffers = new CullTestBuffers(shader);
                cullBuffers.Bind(cull);
                cullBuffers.Bind(clamp);
                shader.SetInt("_Count", count);
                shader.SetInt("_Capacity", count);
                shader.SetInt("_Part", 0);
                shader.SetInt("_PartLod", 0);
                shader.SetInt("_PartFlip", 0);
                shader.SetInt("_PlaneCount", 0);
                shader.SetInt("_SplitCount", 0);
                shader.SetInt("_SplitBucketStride", 2);
                shader.SetInt("_BucketCount", 2);
                shader.SetInt("_UseBucketRegions", 1);
                shader.SetVector("_Camera", new Vector4(0, 0, -10, 0));
                shader.SetVector("_Lod", new Vector4(1, 0, 1000, 0));
                shader.SetVector("_Quality", new Vector4(1, 0, 0, 256));
                shader.SetInt("_LodCount", 1);
                shader.SetVectorArray("_Thresholds", new[] { Vector4.zero, Vector4.zero });
                shader.SetVectorArray("_FadeWidths", new[] { Vector4.zero, Vector4.zero });
                shader.SetInt("_MeshLevels", 1);
                shader.SetInt("_SelectionMode", 0);
                shader.SetBuffer(reset, "_Arguments", arguments);
                shader.SetBuffer(cull, "_Bounds", bounds);
                shader.SetBuffer(cull, "_Selection", selection);
                shader.SetBuffer(cull, "_Visible", visible);
                shader.SetBuffer(cull, "_BucketRegions", regions);
                shader.SetBuffer(cull, "_Arguments", arguments);
                shader.SetBuffer(cull, "_LodHistory", history);
                shader.SetBuffer(cull, "_MeshHistory", history);
                shader.SetBuffer(cull, "_InstanceData", instances);
                shader.SetBuffer(clamp, "_Arguments", arguments);
                shader.SetBuffer(clamp, "_BucketRegions", regions);
                shader.SetBuffer(clamp, "_BucketDemand", demand);
                shader.SetInt("_BucketDemandBase", 0);
                shader.Dispatch(reset, 1, 1, 1);
                shader.Dispatch(cull, (count + 63) / 64, 1, 1);
                shader.Dispatch(clamp, 1, 1, 1);

                var args = new uint[10];
                arguments.GetData(args);
                var demands = new uint[16];
                demand.GetData(demands);
                var entries = new uint[count * 2];
                visible.GetData(entries);
                Assert.AreEqual(count + 1, demands[0], "The demand is the raw count of the bucket + 1.");
                Assert.AreEqual(1, demands[1], "A used bucket without entries records 1.");
                Assert.AreEqual(0, demands[2], "An unused bucket records 0.");
                Assert.AreEqual(size, args[1], "The draw count stops at the list size.");
                Assert.AreEqual(0, args[6], "The flipped bucket stays empty.");
                Assert.IsTrue(entries.Take(start).All(entry => entry == 0xffffffffu), "Nothing before the list start.");
                Assert.IsTrue(entries.Skip(start).Take(size).All(entry => entry < count), "The list holds slots.");
                Assert.IsTrue(entries.Skip(start + size).All(entry => entry == 0xffffffffu), "Nothing past the list.");
                Assert.AreEqual(size, entries.Skip(start).Take(size).Distinct().Count());
            }
            finally
            {
                Object.DestroyImmediate(shader);
            }
        }

        // A cache split selects without the camera view, but only inside the shadow range. Its box is in light space, so
        // with a high camera it holds ground far from the camera. Before, it selected every instance in its box, and
        // detail plants cast shadows far beyond their range, where the camera had culled them. Mode 2 also builds the
        // cluster bounds, whose gate must reject clusters beyond the range.
        [TestCase(1)]
        [TestCase(2)]
        public void CacheSplitSelectsOnlyInsideTheShadowRange(int selectionMode)
        {
            float[] distances = { 5, 20, 35, 50, 80, 120 };
            const float range = 40;
            const float radius = 0.5f;
            var records = new BoundsRecord[distances.Length];
            for (int i = 0; i < records.Length; i++)
            {
                records[i] = new BoundsRecord
                {
                    Sphere = new Vector4(0, 0, distances[i], radius),
                    Lod = new Vector4(0, 0, distances[i], 2 * radius),
                    State = new Vector4(1, 0, 1, 0)
                };
            }
            var shader = Object.Instantiate(Resources.Load<ComputeShader>("LoogaInstanceCulling"));
            using var bounds = new GraphicsBuffer(GraphicsBuffer.Target.Structured, records.Length, 48);
            using var selection = new GraphicsBuffer(GraphicsBuffer.Target.Structured, records.Length, 16);
            using var clusters = new GraphicsBuffer(GraphicsBuffer.Target.Structured, 1, 16);
            using var spatialOrder = new GraphicsBuffer(GraphicsBuffer.Target.Structured, records.Length, 4);
            using var occlusionStatistics = new GraphicsBuffer(GraphicsBuffer.Target.Raw, 2, 4);
            try
            {
                bounds.SetData(records);
                int select = shader.FindKernel("SelectVisibility");
                using var cullBuffers = new CullTestBuffers(shader);
                cullBuffers.Bind(select);
                shader.SetInt("_Count", records.Length);
                shader.SetInt("_SelectionMode", selectionMode);
                shader.SetInt("_UseSpatialOrder", 0);
                shader.SetInt("_MeasureOcclusion", 0);
                shader.SetInt("_BakedOccluderCount", 0);
                // One split (plane 0, which holds everything) and one output split: a cache split without a size rule.
                shader.SetInt("_PlaneCount", 1);
                shader.SetInt("_SplitCount", 1);
                shader.SetInt("_OutputSplits", 1);
                var planes = new Vector4[16];
                planes[0] = new Vector4(0, 1, 0, 1000);
                shader.SetVectorArray("_Planes", planes);
                var splits = new Vector4[16];
                splits[0] = new Vector4(0, 1, 0, 0);
                shader.SetVectorArray("_Splits", splits);
                var rules = new Vector4[16];
                rules[0] = new Vector4(0, 0, 0, -1);
                shader.SetVectorArray("_SplitRules", rules);
                shader.SetVector("_Camera", Vector4.zero);
                shader.SetVector("_Lod", new Vector4(1, 0, range, 0));
                // The minimum pixel size rejects every instance by the camera rules, so only the cache split selects.
                shader.SetVector("_Quality", new Vector4(1, 1e6f, 0, 256));
                shader.SetVector("_ViewFade", Vector4.zero);
                shader.SetBuffer(select, "_Bounds", bounds);
                shader.SetBuffer(select, "_Clusters", clusters);
                shader.SetBuffer(select, "_Selection", selection);
                shader.SetBuffer(select, "_SpatialOrder", spatialOrder);
                shader.SetBuffer(select, "_OcclusionStatistics", occlusionStatistics);
                shader.Dispatch(select, 1, 1, 1);
                var selected = new Vector4[records.Length];
                selection.GetData(selected);
                for (int i = 0; i < records.Length; i++)
                {
                    bool inRange = distances[i] - radius <= range;
                    Assert.AreEqual(inRange ? 1f : 0f, selected[i].x, "selected at " + distances[i] + " m");
                    Assert.AreEqual(inRange ? 1f : 0f, selected[i].w, "cache split only at " + distances[i] + " m");
                }
            }
            finally
            {
                Object.DestroyImmediate(shader);
            }
        }

        [TestCase(1f, 0f)]
        [TestCase(0.35f, 0f)]
        [TestCase(1f, 20f)]
        [TestCase(0f, 0f)]
        public void CachedAndUncachedSelectionMatchDirect(float density, float pixels)
        {
            const int count = 519;
            var records = new BoundsRecord[count];
            var random = new System.Random(8712);
            for (int i = 0; i < count; i++)
            {
                float x = (i / 64 - 4) * 18 + (float)random.NextDouble() * 8;
                float z = 2 + (float)random.NextDouble() * 30;
                records[i] = new BoundsRecord
                {
                    Sphere = new Vector4(x, 0, z, 1),
                    Lod = new Vector4(x, 0, z, 2),
                    State = new Vector4(i % 13 == 0 ? 0 : 1, 0, 1, (i * 157 % 521) / 521f)
                };
            }
            var shader = Object.Instantiate(Resources.Load<ComputeShader>("LoogaInstanceCulling"));
            using var bounds = new GraphicsBuffer(GraphicsBuffer.Target.Structured, count, 48);
            using var selection = new GraphicsBuffer(GraphicsBuffer.Target.Structured, count, 16);
            using var clusters = new GraphicsBuffer(GraphicsBuffer.Target.Structured, (count + 63) / 64, 16);
            using var visible = new GraphicsBuffer(GraphicsBuffer.Target.Raw, count * 2, 4);
            using var arguments = new GraphicsBuffer(GraphicsBuffer.Target.Raw | GraphicsBuffer.Target.IndirectArguments, 10, 4);
            using var history = new GraphicsBuffer(GraphicsBuffer.Target.Structured, 1, 8);
            using var bucketRegions = new GraphicsBuffer(GraphicsBuffer.Target.Structured, 1, 8);
            using var instances = new GraphicsBuffer(GraphicsBuffer.Target.Raw, 16, 4);
            using var spatialOrder = new GraphicsBuffer(GraphicsBuffer.Target.Structured, count, 4);
            using var occlusionStatistics = new GraphicsBuffer(GraphicsBuffer.Target.Raw, 2, 4);
            try
            {
                bounds.SetData(records);
                spatialOrder.SetData(Enumerable.Range(0, count).Select(value => (uint)value).ToArray());
                int reset = shader.FindKernel("Reset");
                int select = shader.FindKernel("SelectVisibility");
                int cull = shader.FindKernel("Cull");
                using var cullBuffers = new CullTestBuffers(shader);
                cullBuffers.Bind(select);
                cullBuffers.Bind(cull);
                shader.SetInt("_Count", count);
                shader.SetInt("_Capacity", count);
                shader.SetInt("_Part", 0);
                shader.SetInt("_PartLod", 0);
                shader.SetInt("_PartFlip", 0);
                shader.SetInt("_PlaneCount", 4);
                shader.SetInt("_SplitCount", 0);
                shader.SetVectorArray("_Planes", new[]
                {
                    new Vector4(1, 0, 0, 15), new Vector4(-1, 0, 0, 15),
                    new Vector4(0, 0, 1, 0), new Vector4(0, 0, -1, 40)
                });
                shader.SetVector("_Camera", new Vector4(0, 0, -10, 0));
                shader.SetVector("_Lod", new Vector4(1, 0, 35, 0));
                shader.SetVector("_Quality", new Vector4(density, pixels, 0, 256));
                shader.SetInt("_LodCount", 1);
                shader.SetVectorArray("_Thresholds", new[] { Vector4.zero, Vector4.zero });
                shader.SetVectorArray("_FadeWidths", new[] { Vector4.zero, Vector4.zero });
                shader.SetInt("_CrossFade", 0);
                shader.SetInt("_AnimatedFade", 0);
                shader.SetInt("_PercentageLods", 0);
                shader.SetInt("_MeshLevels", 1);
                shader.SetInt("_MeshFade", 0);
                shader.SetInt("_UseSpatialOrder", 0);
                shader.SetInt("_MeasureOcclusion", 0);
                shader.SetBuffer(reset, "_Arguments", arguments);
                shader.SetBuffer(select, "_Bounds", bounds);
                shader.SetBuffer(select, "_Clusters", clusters);
                shader.SetBuffer(select, "_Selection", selection);
                shader.SetBuffer(select, "_SpatialOrder", spatialOrder);
                shader.SetBuffer(select, "_OcclusionStatistics", occlusionStatistics);
                shader.SetBuffer(cull, "_Bounds", bounds);
                shader.SetBuffer(cull, "_Selection", selection);
                shader.SetBuffer(cull, "_Visible", visible);
                shader.SetBuffer(cull, "_BucketRegions", bucketRegions);
                shader.SetInt("_UseBucketRegions", 0);
                shader.SetBuffer(cull, "_Arguments", arguments);
                shader.SetBuffer(cull, "_LodHistory", history);
                shader.SetBuffer(cull, "_MeshHistory", history);
                shader.SetBuffer(cull, "_InstanceData", instances);
                uint[] baseline = null;
                for (int mode = 0; mode < 4; mode++)
                {
                    shader.SetInt("_SelectionMode", mode);
                    shader.Dispatch(reset, 1, 1, 1);
                    if (mode > 0)
                    {
                        shader.SetBuffer(select, "_Bounds", bounds);
                        shader.SetBuffer(select, "_Selection", selection);
                        shader.SetBuffer(select, "_Clusters", clusters);
                        shader.Dispatch(select, (count + 63) / 64, 1, 1);
                    }
                    shader.Dispatch(cull, (count + 63) / 64, 1, 1);
                    var args = new uint[10];
                    arguments.GetData(args);
                    var slots = new uint[args[1]];
                    if (slots.Length > 0)
                    {
                        visible.GetData(slots, 0, 0, slots.Length);
                    }
                    Array.Sort(slots);
                    if (baseline == null)
                    {
                        baseline = slots;
                        if (density > 0 && pixels == 0)
                        {
                            Assert.Greater(slots.Length, 0);
                            Assert.Less(slots.Length, count);
                        }
                    }
                    else
                    {
                        CollectionAssert.AreEqual(baseline, slots, "Mode " + mode);
                    }
                    Assert.IsTrue(slots.All(i => records[i].State.x == 1 && records[i].State.w < density));
                }
            }
            finally
            {
                Object.DestroyImmediate(shader);
            }
        }

        [TestCase(0, 0)]
        [TestCase(0, 1)]
        [TestCase(1, 0)]
        [TestCase(1, 1)]
        public void FadeDrawsSeparateOpaqueEndpointsAndPreserveMirroredTransitions(int lod, int flipped)
        {
            const int count = 3;
            var shader = Object.Instantiate(Resources.Load<ComputeShader>("LoogaInstanceCulling"));
            using var bounds = new GraphicsBuffer(GraphicsBuffer.Target.Structured, count, 48);
            using var selection = new GraphicsBuffer(GraphicsBuffer.Target.Structured, count, 16);
            using var visible = new GraphicsBuffer(GraphicsBuffer.Target.Raw, count * 4, 4);
            using var arguments = new GraphicsBuffer(GraphicsBuffer.Target.Raw | GraphicsBuffer.Target.IndirectArguments, 20, 4);
            using var history = new GraphicsBuffer(GraphicsBuffer.Target.Structured, count, 8);
            using var bucketRegions = new GraphicsBuffer(GraphicsBuffer.Target.Structured, 1, 8);
            using var instances = new GraphicsBuffer(GraphicsBuffer.Target.Raw, 16, 4);
            try
            {
                bounds.SetData(Enumerable.Range(0, count).Select(i => new BoundsRecord
                {
                    State = new Vector4(1, flipped, 1, 0)
                }).ToArray());
                // Near, transitioning, and far instances share one prototype and one draw range.
                selection.SetData(new[] { new Vector4(1, 2, 0.5f, 0), new Vector4(1, 6, 0.3f, 0), new Vector4(1, 20, 0.1f, 0) });
                int reset = shader.FindKernel("Reset");
                int cull = shader.FindKernel("Cull");
                using var cullBuffers = new CullTestBuffers(shader);
                cullBuffers.Bind(cull);
                shader.SetInt("_Count", count);
                shader.SetInt("_Capacity", count);
                shader.SetInt("_BucketStride", 4);
                shader.SetInt("_OutputSplits", 0);
                shader.SetInt("_Part", 0);
                shader.SetInt("_PartLod", lod);
                shader.SetInt("_PartFlip", 0);
                shader.SetInt("_SelectionMode", 1);
                shader.SetInt("_LodCount", 2);
                shader.SetInt("_CrossFade", 1);
                shader.SetInt("_PercentageLods", 0);
                shader.SetInt("_AnimatedFade", 0);
                shader.SetInt("_MeshLevels", 1);
                shader.SetInt("_MeshFade", 0);
                shader.SetVector("_Lod", Vector4.zero);
                shader.SetVectorArray("_Thresholds", new[] { new Vector4(0.2f, 0, 0, 0), Vector4.zero });
                shader.SetVectorArray("_FadeWidths", new[] { new Vector4(0.2f, 0, 0, 0), Vector4.zero });
                shader.SetBuffer(reset, "_Arguments", arguments);
                shader.SetBuffer(cull, "_Arguments", arguments);
                shader.SetBuffer(cull, "_Bounds", bounds);
                shader.SetBuffer(cull, "_Selection", selection);
                shader.SetBuffer(cull, "_Visible", visible);
                shader.SetBuffer(cull, "_BucketRegions", bucketRegions);
                shader.SetInt("_UseBucketRegions", 0);
                shader.SetBuffer(cull, "_LodHistory", history);
                shader.SetBuffer(cull, "_MeshHistory", history);
                shader.SetBuffer(cull, "_InstanceData", instances);
                shader.Dispatch(reset, 1, 1, 1);
                shader.Dispatch(cull, 1, 1, 1);
                var counts = new uint[20];
                var slots = new uint[count * 4];
                arguments.GetData(counts);
                visible.GetData(slots);
                Assert.AreEqual(1, counts[flipped * 5 + 1]);
                Assert.AreEqual(1, counts[(flipped + 2) * 5 + 1]);
                Assert.AreEqual(0, counts[(1 - flipped) * 5 + 1]);
                Assert.AreEqual(0, counts[(3 - flipped) * 5 + 1]);
                Assert.AreEqual(lod == 0 ? 0u : 2u, slots[flipped * count]);
                uint transition = slots[(flipped + 2) * count];
                Assert.AreEqual(1u, transition & 0xFFFFFF);
                int fade = (int)transition >> 24;
                Assert.AreEqual(lod == 0 ? 85 : -85, fade);
                shader.Dispatch(reset, 1, 1, 1);
                arguments.GetData(counts);
                Assert.IsTrue(Enumerable.Range(0, 4).All(i => counts[i * 5 + 1] == 0));
            }
            finally
            {
                Object.DestroyImmediate(shader);
            }
        }

        [Test]
        public void FusedPartDispatchMatchesSeparatePartDispatches()
        {
            const int count = 8;
            const int partCount = 2;
            var shader = Object.Instantiate(Resources.Load<ComputeShader>("LoogaInstanceCulling"));
            using var bounds = new GraphicsBuffer(GraphicsBuffer.Target.Structured, count, 48);
            using var selection = new GraphicsBuffer(GraphicsBuffer.Target.Structured, count, 16);
            using var separateVisible = new GraphicsBuffer(GraphicsBuffer.Target.Raw, count * partCount * 2, 4);
            using var fusedVisible = new GraphicsBuffer(GraphicsBuffer.Target.Raw, count * partCount * 2, 4);
            using var separateArguments = new GraphicsBuffer(GraphicsBuffer.Target.Raw | GraphicsBuffer.Target.IndirectArguments,
                partCount * 10, 4);
            using var fusedArguments = new GraphicsBuffer(GraphicsBuffer.Target.Raw | GraphicsBuffer.Target.IndirectArguments,
                partCount * 10, 4);
            using var history = new GraphicsBuffer(GraphicsBuffer.Target.Structured, count, 8);
            using var bucketRegions = new GraphicsBuffer(GraphicsBuffer.Target.Structured, 1, 8);
            using var instances = new GraphicsBuffer(GraphicsBuffer.Target.Raw, 16, 4);
            using var parts = new GraphicsBuffer(GraphicsBuffer.Target.Structured, partCount, 64);
            try
            {
                separateArguments.SetData(new uint[partCount * 10]);
                fusedArguments.SetData(new uint[partCount * 10]);
                separateVisible.SetData(new uint[count * partCount * 2]);
                fusedVisible.SetData(new uint[count * partCount * 2]);
                bounds.SetData(Enumerable.Range(0, count).Select(index => new BoundsRecord
                {
                    State = new Vector4(1, index & 1, 1, 0)
                }).ToArray());
                selection.SetData(Enumerable.Range(0, count).Select(index =>
                    new Vector4(1, index, index < count / 2 ? 0.5f : 0.1f, 0)).ToArray());
                parts.SetData(new[]
                {
                    new PartRecord { Header = new Vector4(0, 0, 0, 1) },
                    new PartRecord { Header = new Vector4(1, 0, 0, 1) }
                });
                int reset = shader.FindKernel("Reset");
                int resetAll = shader.FindKernel("ResetAll");
                int cull = shader.FindKernel("Cull");
                int cullParts = shader.FindKernel("CullParts");
                using var cullBuffers = new CullTestBuffers(shader);
                cullBuffers.Bind(cull);
                cullBuffers.Bind(cullParts);
                shader.SetInt("_Count", count);
                shader.SetInt("_Capacity", count);
                shader.SetInt("_BucketStride", 2);
                shader.SetInt("_OutputSplits", 0);
                shader.SetInt("_PartCount", partCount);
                shader.SetInt("_SelectionMode", 1);
                shader.SetInt("_LodCount", 2);
                shader.SetInt("_CrossFade", 0);
                shader.SetInt("_PercentageLods", 0);
                shader.SetInt("_AnimatedFade", 0);
                shader.SetInt("_MeshFade", 0);
                shader.SetVector("_Lod", Vector4.zero);
                shader.SetVectorArray("_Thresholds", new[] { new Vector4(0.2f, 0, 0, 0), Vector4.zero });
                shader.SetVectorArray("_FadeWidths", new[] { Vector4.zero, Vector4.zero });
                shader.SetBuffer(cull, "_Bounds", bounds);
                shader.SetBuffer(cull, "_Selection", selection);
                shader.SetBuffer(cull, "_Visible", separateVisible);
                shader.SetBuffer(cull, "_BucketRegions", bucketRegions);
                shader.SetInt("_UseBucketRegions", 0);
                shader.SetBuffer(cull, "_Arguments", separateArguments);
                shader.SetBuffer(cull, "_LodHistory", history);
                shader.SetBuffer(cull, "_MeshHistory", history);
                shader.SetBuffer(cull, "_InstanceData", instances);
                shader.SetBuffer(reset, "_Arguments", separateArguments);
                for (int part = 0; part < partCount; part++)
                {
                    shader.SetInt("_Part", part);
                    shader.SetInt("_PartLod", part);
                    shader.SetInt("_PartFlip", 0);
                    shader.SetInt("_MeshLevel", 0);
                    shader.SetInt("_MeshLevels", 1);
                    shader.Dispatch(reset, 1, 1, 1);
                    shader.Dispatch(cull, 1, 1, 1);
                }
                shader.SetBuffer(resetAll, "_Arguments", fusedArguments);
                shader.SetBuffer(cullParts, "_Bounds", bounds);
                shader.SetBuffer(cullParts, "_Selection", selection);
                shader.SetBuffer(cullParts, "_Visible", fusedVisible);
                shader.SetBuffer(cullParts, "_BucketRegions", bucketRegions);
                shader.SetInt("_UseBucketRegions", 0);
                shader.SetBuffer(cullParts, "_Arguments", fusedArguments);
                shader.SetBuffer(cullParts, "_LodHistory", history);
                shader.SetBuffer(cullParts, "_MeshHistory", history);
                shader.SetBuffer(cullParts, "_InstanceData", instances);
                shader.SetBuffer(cullParts, "_PartParameters", parts);
                shader.Dispatch(resetAll, 1, 1, 1);
                shader.Dispatch(cullParts, 1, partCount, 1);
                var expectedArguments = new uint[partCount * 10];
                var actualArguments = new uint[partCount * 10];
                var expectedVisible = new uint[count * partCount * 2];
                var actualVisible = new uint[count * partCount * 2];
                separateArguments.GetData(expectedArguments);
                fusedArguments.GetData(actualArguments);
                separateVisible.GetData(expectedVisible);
                fusedVisible.GetData(actualVisible);
                CollectionAssert.AreEqual(expectedArguments, actualArguments);
                CollectionAssert.AreEqual(expectedVisible, actualVisible);
            }
            finally
            {
                Object.DestroyImmediate(shader);
            }
        }

        [TestCase(true, 0.8f, 0.3f, 0f, false)]
        [TestCase(true, 0f, 0.3f, 0f, true)]
        [TestCase(true, 0.8f, 0.9f, 0f, true)]
        [TestCase(false, 0.2f, 0.7f, 0f, false)]
        [TestCase(false, 1f, 0.7f, 0f, true)]
        [TestCase(true, 0.8f, 0.3f, 1f, true)]
        [TestCase(true, 0.8f, 0.01f, 0f, true)]
        public void DepthRefinementRejectsOnlyFullyHiddenBounds(bool reversed, float depth, float z, float x, bool visible)
        {
            var shader = Object.Instantiate(Resources.Load<ComputeShader>("LoogaInstanceCulling"));
            var texture = new Texture2D(4, 4, TextureFormat.RFloat, false, true);
            using var bounds = new GraphicsBuffer(GraphicsBuffer.Target.Structured, 1, 48);
            using var selection = new GraphicsBuffer(GraphicsBuffer.Target.Structured, 1, 16);
            try
            {
                texture.SetPixelData(Enumerable.Repeat(depth, 16).ToArray(), 0);
                texture.Apply();
                bounds.SetData(new[] { new BoundsRecord { Sphere = new Vector4(x, 0, z, 0.05f) } });
                selection.SetData(new[] { Vector4.one });
                int kernel = shader.FindKernel("ApplyOcclusion");
                shader.SetInt("_Count", 1);
                shader.SetBuffer(kernel, "_Bounds", bounds);
                shader.SetBuffer(kernel, "_Selection", selection);
                shader.SetTexture(kernel, "_OcclusionDepth", texture);
                shader.SetMatrix("_OcclusionViewProjection", Matrix4x4.identity);
                shader.SetVector("_OcclusionSize", new Vector4(4, 4, 1, reversed ? 1 : 0));
                shader.SetFloat("_OcclusionBias", 0.0001f);
                shader.Dispatch(kernel, 1, 1, 1);
                var result = new Vector4[1];
                selection.GetData(result);
                Assert.AreEqual(visible, result[0].x > 0);
            }
            finally
            {
                Object.DestroyImmediate(texture);
                Object.DestroyImmediate(shader);
            }
        }

        private struct PartRecord
        {
            internal Vector4 Header;
            internal Vector4 Selection;
            internal Vector4 Center;
            internal Vector4 Extents;
        }

        // Mesh LOD parts share one data block. Each part must read the block that holds its transform.
        [TestCase(false)]
        [TestCase(true)]
        public void SharedDataPartsSelectMeshLevelFromTheirDataBlock(bool fusedParts)
        {
            const int count = 2;
            const int partCount = 2;
            const int buckets = 4;
            var shader = Object.Instantiate(Resources.Load<ComputeShader>("LoogaInstanceCulling"));
            using var bounds = new GraphicsBuffer(GraphicsBuffer.Target.Structured, count, 48);
            using var selection = new GraphicsBuffer(GraphicsBuffer.Target.Structured, count, 16);
            using var visible = new GraphicsBuffer(GraphicsBuffer.Target.Raw, partCount * buckets * count, 4);
            using var arguments = new GraphicsBuffer(GraphicsBuffer.Target.Raw | GraphicsBuffer.Target.IndirectArguments,
                partCount * buckets * 5, 4);
            using var history = new GraphicsBuffer(GraphicsBuffer.Target.Structured, count, 8);
            using var bucketRegions = new GraphicsBuffer(GraphicsBuffer.Target.Structured, 1, 8);
            using var instances = new GraphicsBuffer(GraphicsBuffer.Target.Raw, 16 + 2 * count * 12, 4);
            using var parts = new GraphicsBuffer(GraphicsBuffer.Target.Structured, partCount, 64);
            try
            {
                // Instance 0 is near and large, so it selects mesh level 0. Its inverse matrix selects level 1.
                // Instance 1 is far and small, so it selects mesh level 1.
                Matrix4x4[] transforms =
                {
                    Matrix4x4.TRS(new Vector3(6, 0, 0), Quaternion.identity, Vector3.one * 4),
                    Matrix4x4.TRS(new Vector3(4, 0, 0), Quaternion.identity, Vector3.one * 0.5f)
                };
                var packed = new float[16 + 2 * count * 12];
                for (int slot = 0; slot < count; slot++)
                {
                    PackMatrix(packed, 16 + slot * 12, transforms[slot]);
                    PackMatrix(packed, 16 + (count + slot) * 12, transforms[slot].inverse);
                }
                instances.SetData(packed);
                bounds.SetData(Enumerable.Range(0, count).Select(index => new BoundsRecord
                {
                    State = new Vector4(1, 0, 1, 0)
                }).ToArray());
                selection.SetData(Enumerable.Repeat(new Vector4(1, 1, 0.5f, 0), count).ToArray());
                var meshSelection = new Vector4(1, 0, 0, -1);
                var extents = new Vector4(0.5f, 0.5f, 0.5f, 0);
                parts.SetData(new[]
                {
                    new PartRecord { Header = new Vector4(0, 0, 0, 2), Selection = meshSelection, Extents = extents },
                    new PartRecord { Header = new Vector4(0, 0, 1, 2), Selection = meshSelection, Extents = extents }
                });
                arguments.SetData(new uint[partCount * buckets * 5]);
                shader.SetInt("_Count", count);
                shader.SetInt("_Capacity", count);
                shader.SetInt("_BucketStride", buckets);
                shader.SetInt("_OutputSplits", 0);
                shader.SetInt("_PartCount", partCount);
                shader.SetInt("_SelectionMode", 1);
                shader.SetInt("_LodCount", 1);
                shader.SetInt("_CrossFade", 0);
                shader.SetInt("_PercentageLods", 0);
                shader.SetInt("_AnimatedFade", 0);
                shader.SetInt("_MeshFade", 0);
                shader.SetInt("_PartMaterialFade", 0);
                shader.SetFloat("_MeshMetric", 1);
                shader.SetVector("_Camera", Vector4.zero);
                shader.SetVector("_Lod", Vector4.zero);
                shader.SetVector("_Quality", new Vector4(1, 0, 0, 1));
                shader.SetVector("_ViewFade", Vector4.zero);
                shader.SetVectorArray("_Thresholds", new[] { new Vector4(0.2f, 0, 0, 0), Vector4.zero });
                shader.SetVectorArray("_FadeWidths", new[] { Vector4.zero, Vector4.zero });
                int kernel = shader.FindKernel(fusedParts ? "CullParts" : "Cull");
                using var cullBuffers = new CullTestBuffers(shader);
                cullBuffers.Bind(kernel);
                shader.SetBuffer(kernel, "_Bounds", bounds);
                shader.SetBuffer(kernel, "_Selection", selection);
                shader.SetBuffer(kernel, "_Visible", visible);
                shader.SetBuffer(kernel, "_BucketRegions", bucketRegions);
                shader.SetInt("_UseBucketRegions", 0);
                shader.SetBuffer(kernel, "_Arguments", arguments);
                shader.SetBuffer(kernel, "_LodHistory", history);
                shader.SetBuffer(kernel, "_MeshHistory", history);
                shader.SetBuffer(kernel, "_InstanceData", instances);
                if (fusedParts)
                {
                    shader.SetBuffer(kernel, "_PartParameters", parts);
                    shader.Dispatch(kernel, 1, partCount, 1);
                }
                else
                {
                    for (int part = 0; part < partCount; part++)
                    {
                        shader.SetInt("_Part", part);
                        shader.SetInt("_PartData", 0);
                        shader.SetInt("_PartLod", 0);
                        shader.SetInt("_PartFlip", 0);
                        shader.SetInt("_MeshLevel", part);
                        shader.SetInt("_MeshLevels", 2);
                        shader.SetVector("_MeshSelection", meshSelection);
                        shader.SetVector("_MeshCenter", Vector4.zero);
                        shader.SetVector("_MeshExtents", extents);
                        shader.Dispatch(kernel, 1, 1, 1);
                    }
                }
                var counts = new uint[partCount * buckets * 5];
                var indices = new uint[partCount * buckets * count];
                arguments.GetData(counts);
                visible.GetData(indices);
                Assert.AreEqual(1u, counts[1], "Mesh level 0 must draw only the near instance.");
                Assert.AreEqual(0u, indices[0] & 0x00ffffffu);
                Assert.AreEqual(1u, counts[buckets * 5 + 1], "Mesh level 1 must draw only the far instance.");
                Assert.AreEqual(1u, indices[buckets * count] & 0x00ffffffu);
            }
            finally
            {
                Object.DestroyImmediate(shader);
            }
        }

        private static void PackMatrix(float[] target, int offset, Matrix4x4 matrix)
        {
            for (int column = 0; column < 4; column++)
            {
                for (int row = 0; row < 3; row++)
                {
                    target[offset++] = matrix[row, column];
                }
            }
        }

        [Test]
        public void DecorativeReductionsRejectGameplayAndColliderSources()
        {
            var scene = EditorSceneManager.NewPreviewScene();
            var source = GameObject.CreatePrimitive(PrimitiveType.Cube);
            SceneManager.MoveGameObjectToScene(source, scene);
            var material = new Material(Shader.Find("Universal Render Pipeline/Lit"));
            source.GetComponent<Renderer>().sharedMaterial = material;
            try
            {
                using var renderer = new InstanceRenderer();
                int withCollider = renderer.Register(InstancePrototype.FromPrefab(source));
                var policy = InstanceQualitySettings.Default;
                policy.Density = 0.5f;
                Assert.Throws<InvalidOperationException>(() => renderer.SetQuality(withCollider, policy));
                policy.Decorative = true;
                Assert.Throws<InvalidOperationException>(() => renderer.SetQuality(withCollider, policy));
                Object.DestroyImmediate(source.GetComponent<Collider>());
                int decorative = renderer.Register(InstancePrototype.FromPrefab(source));
                Assert.DoesNotThrow(() => renderer.SetQuality(decorative, policy));
                var handle = renderer.Add(decorative, Matrix4x4.identity);
                Assert.IsTrue(renderer.SetVisibilityKey(handle, 834u));
                renderer.Remove(handle);
                Assert.IsFalse(renderer.SetVisibilityKey(handle, 123u));
            }
            finally
            {
                EditorSceneManager.ClosePreviewScene(scene);
                Object.DestroyImmediate(material);
            }
        }
    }
}
