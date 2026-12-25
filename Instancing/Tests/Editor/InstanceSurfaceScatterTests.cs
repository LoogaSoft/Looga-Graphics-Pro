using System.Collections.Generic;
using NUnit.Framework;
using UnityEngine;

namespace LoogaSoft.Instancing.Tests
{
    // The host is a 10 x 10 m slab from 5 to 6 m high, over a 4 x 4 m table from 2 to 3 m high at the same center.
    public sealed class InstanceSurfaceScatterTests
    {
        private readonly List<Vector3> _vertices = new();
        private readonly List<int> _indices = new();

        [SetUp]
        public void SetUp()
        {
            _vertices.Clear();
            _indices.Clear();
            AddBox(new Vector3(-5f, 5f, -5f), new Vector3(5f, 6f, 5f));
            AddBox(new Vector3(-2f, 2f, -2f), new Vector3(2f, 3f, 2f));
        }

        [Test]
        public void UndersidePointsHaveTheFreeSpaceBelow()
        {
            SurfacePointSampler.Settings settings = Underside();
            settings.Height = new Vector2(4f, 100f);
            List<SurfacePointSampler.Point> points = Sample(settings);
            Assert.That(points.Count, Is.GreaterThan(20));
            foreach (SurfacePointSampler.Point point in points)
            {
                Assert.That(point.Position.y, Is.EqualTo(5f).Within(0.001f), "Underside of the slab");
                Assert.That(point.Normal.y, Is.EqualTo(-1f).Within(0.001f));
                bool overTable = Mathf.Abs(point.Position.x) < 2f && Mathf.Abs(point.Position.z) < 2f;
                Assert.That(point.FreeSpace, Is.EqualTo(overTable ? 2f : 5f).Within(0.001f));
            }
        }

        [Test]
        public void SmallFreeSpaceRemovesPoints()
        {
            SurfacePointSampler.Settings settings = Underside();
            settings.MinimumFreeSpace = 3f;
            List<SurfacePointSampler.Point> points = Sample(settings);
            Assert.That(points.Count, Is.GreaterThan(20));
            foreach (SurfacePointSampler.Point point in points)
            {
                Assert.That(Mathf.Max(Mathf.Abs(point.Position.x), Mathf.Abs(point.Position.z)), Is.GreaterThan(1.99f),
                    "Not over the table");
            }
        }

        [Test]
        public void PointsKeepTheSpacingAndAreDeterministic()
        {
            SurfacePointSampler.Settings settings = Underside();
            List<SurfacePointSampler.Point> points = Sample(settings);
            List<SurfacePointSampler.Point> again = Sample(settings);
            Assert.That(again.Count, Is.EqualTo(points.Count));
            for (int i = 0; i < points.Count; i++)
            {
                Assert.That(again[i].Position, Is.EqualTo(points[i].Position));
                for (int j = 0; j < i; j++)
                {
                    Assert.That(Vector3.Distance(points[i].Position, points[j].Position), Is.GreaterThan(0.999f));
                }
            }
        }

        private static SurfacePointSampler.Settings Underside()
        {
            return new SurfacePointSampler.Settings
            {
                Seed = 3, Density = 5f, Spacing = 1f, Angle = new Vector2(120f, 180f), Height = new Vector2(0f, 100f)
            };
        }

        private List<SurfacePointSampler.Point> Sample(in SurfacePointSampler.Settings settings)
        {
            return new SurfacePointSampler(_vertices, _indices).Sample(settings);
        }

        // Adds a box with outward faces.
        private void AddBox(Vector3 min, Vector3 max)
        {
            int first = _vertices.Count;
            for (int corner = 0; corner < 8; corner++)
            {
                _vertices.Add(new Vector3((corner & 1) == 0 ? min.x : max.x, (corner & 2) == 0 ? min.y : max.y,
                    (corner & 4) == 0 ? min.z : max.z));
            }
            int[] faces =
            {
                0, 1, 5, 0, 5, 4, 2, 6, 7, 2, 7, 3, 0, 2, 3, 0, 3, 1, 4, 5, 7, 4, 7, 6, 0, 4, 6, 0, 6, 2, 1, 3, 7, 1, 7, 5
            };
            foreach (int index in faces)
            {
                _indices.Add(first + index);
            }
        }
    }
}
