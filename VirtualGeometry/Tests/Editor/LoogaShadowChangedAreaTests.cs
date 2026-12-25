using LoogaSoft.Instancing;
using LoogaSoft.Shadows;
using NUnit.Framework;
using UnityEngine;

namespace LoogaSoft.VirtualGeometry.Tests
{
    // The changed areas of a cached shadow level. A fast camera loads many patches of plants in one frame, in a ring around it: one
    // rect around all of them covers the whole view.
    public sealed class LoogaShadowChangedAreaTests
    {
        private const int Resolution = 8192;

        [TestCase(1)]
        [TestCase(65)]
        [TestCase(205)]
        [TestCase(500)]
        public void ManyChangedAreasStayApart(int areas)
        {
            LoogaShadowCasterCache.Level level = Plan(areas, out bool refillAll, out RectInt changed);

            Assert.That(refillAll, Is.False);
            Assert.That(level.ChangedCount, Is.EqualTo(areas));
            long texels = 0L;
            for (int index = 0; index < areas; index++)
            {
                RectInt rect = level.Changed[index];
                Assert.That(rect.width, Is.InRange(4, 8));
                Assert.That(rect.height, Is.InRange(4, 8));
                texels += (long)rect.width * rect.height;
            }
            Assert.That(texels, Is.LessThanOrEqualTo(64L * areas));
            Assert.That(changed.width, Is.GreaterThanOrEqualTo(4));
        }

        // Too many areas are still correct: the rect around all of them, or a full redraw.
        [TestCase(600, false)]
        [TestCase(1100, true)]
        public void TooManyChangedAreasRedrawMore(int areas, bool all)
        {
            LoogaShadowCasterCache.Level level = Plan(areas, out bool refillAll, out RectInt changed);

            Assert.That(refillAll, Is.EqualTo(all));
            if (all) return;

            Assert.That(level.ChangedCount, Is.EqualTo(-1));
            Assert.That(changed.width, Is.InRange(600, 620));
        }

        // Plans a level two times, with changed areas of 4 m on a ring of 300 m between the plans.
        private static LoogaShadowCasterCache.Level Plan(int areas, out bool refillAll, out RectInt changed)
        {
            var camera = new GameObject("Shadow Area Test") { hideFlags = HideFlags.HideAndDontSave };
            var cache = new LoogaShadowCasterCache(1);
            try
            {
                Camera view = camera.AddComponent<Camera>();
                view.enabled = false;
                PlanLevel(cache, view, out _, out _);
                LoogaShadowCasterCache.Commit(cache.GetLevel(view, 0));
                for (int index = 0; index < areas; index++)
                {
                    float angle = 2f * Mathf.PI * index / areas;
                    var center = new Vector3(300f * Mathf.Cos(angle), 300f * Mathf.Sin(angle), 0f);
                    InstanceShadowSplits.NotifyStaticCastersChanged(new Bounds(center, 4f * Vector3.one));
                }
                PlanLevel(cache, view, out refillAll, out changed);
                return cache.GetLevel(view, 0);
            }
            finally
            {
                cache.Dispose();
                Object.DestroyImmediate(camera);
            }
        }

        private static void PlanLevel(LoogaShadowCasterCache cache, Camera view, out bool refillAll, out RectInt changed)
        {
            cache.PlanPaged(view, 0, default, Quaternion.identity, 0f, new Vector2Int(-Resolution / 2, -Resolution / 2), Resolution, 1f,
                1f, 0f, true, out refillAll, out changed);
        }
    }
}
