using System.Collections.Generic;
using LoogaSoft.Lighting.Editor;
using NUnit.Framework;
using UnityEngine;

namespace LoogaSoft.Lighting.Tests
{
    public sealed class LoogaWindResponseTests
    {
        private readonly List<Object> _objects = new();

        [TearDown]
        public void DestroyObjects()
        {
            foreach (Object item in _objects) Object.DestroyImmediate(item);
            _objects.Clear();
        }

        [Test]
        public void TallTreeWithWildBranchesCalmsDownOnce()
        {
            Texture2D skeleton = CreateTree(25f, 6f);
            Material bark = CreateMaterial(skeleton, new Vector4(0.001f, 0.126f, 0f, 0f), 1.5f);
            Material leaves = CreateMaterial(skeleton, new Vector4(0.001f, 0.126f, 0f, 0f), 2.5f);

            string report = LoogaWindResponse.LimitToSize(new[] { bark, leaves });

            Assert.IsNotEmpty(report);
            Assert.Less(bark.GetVector("_WindSkeletonAngle").y, 0.126f);
            Assert.Less(bark.GetVector("_WindSkeletonGrid").w, 1f, "The bounds reach follows the angles.");
            Assert.AreEqual(bark.GetVector("_WindSkeletonAngle"), leaves.GetVector("_WindSkeletonAngle"));
            Assert.AreEqual(bark.GetVector("_WindParams").y, leaves.GetVector("_WindParams").y, 1e-5f,
                "Bark and leaves of one tree move at one speed.");
            Assert.LessOrEqual(bark.GetVector("_WindParams").y, LoogaWindResponse.MaximumSpeed(25f) + 1e-4f);
            Assert.IsEmpty(LoogaWindResponse.LimitToSize(new[] { bark, leaves }), "A second run changes nothing.");
        }

        [Test]
        public void LongBranchesTurnLessThanShortBranches()
        {
            // The trunk stays still, so only the branch length differs.
            Material tall = CreateMaterial(CreateTree(30f, 8f), new Vector4(0f, 0.126f, 0f, 0f), 1.5f);
            Material small = CreateMaterial(CreateTree(30f, 2f), new Vector4(0f, 0.126f, 0f, 0f), 1.5f);

            LoogaWindResponse.LimitToSize(new[] { tall, small });

            Assert.AreEqual(0.126f, small.GetVector("_WindSkeletonAngle").y, 1e-5f);
            float angle = tall.GetVector("_WindSkeletonAngle").y;
            Assert.LessOrEqual(angle * 8f * 0.75f * tall.GetVector("_WindParams").y, 0.2501f);
            Assert.AreEqual(angle / 0.126f, tall.GetVector("_WindSkeletonGrid").w, 1e-3f);
        }

        [Test]
        public void CalmPlantKeepsItsWind()
        {
            Material material = CreateMaterial(CreateTree(2f, 0.5f), new Vector4(0.02f, 0.03f, 0f, 0f), 1.5f);

            Assert.IsEmpty(LoogaWindResponse.LimitToSize(new[] { material }));

            Assert.AreEqual(0.03f, material.GetVector("_WindSkeletonAngle").y, 1e-6f);
            Assert.AreEqual(1.5f, material.GetVector("_WindParams").y, 1e-6f);
        }

        [Test]
        public void HangingVineIsLimitedByItsLength()
        {
            var elements = new List<LoogaWindSkeletonBaker.Element>
            {
                new() { Pivot = Vector3.zero, Axis = Vector3.down, Length = 9f, Parent = 0, Level = 0 }
            };
            Texture2D skeleton = LoogaWindSkeletonBaker.CreateTexture(elements, "Vine");
            _objects.Add(skeleton);
            Material material = CreateMaterial(skeleton, new Vector4(0.3f, 0f, 0f, 0f), 1.5f);

            Assert.IsNotEmpty(LoogaWindResponse.LimitToSize(new[] { material }));

            Assert.Less(material.GetVector("_WindSkeletonAngle").x, 0.3f);
        }

        // A trunk with four level branches near its top.
        private Texture2D CreateTree(float height, float branch)
        {
            var elements = new List<LoogaWindSkeletonBaker.Element>
            {
                new() { Pivot = Vector3.zero, Axis = Vector3.up, Length = height, Parent = 0, Level = 0 }
            };
            for (int index = 0; index < 4; index++)
            {
                elements.Add(new LoogaWindSkeletonBaker.Element
                {
                    Pivot = Vector3.up * height * 0.9f, Axis = Quaternion.Euler(0f, 90f * index + 30f, 0f) * Vector3.forward,
                    Length = branch, Parent = 0, Level = 1
                });
            }
            Texture2D texture = LoogaWindSkeletonBaker.CreateTexture(elements, "Wind Response Test");
            _objects.Add(texture);
            return texture;
        }

        private Material CreateMaterial(Texture2D skeleton, Vector4 angle, float speed)
        {
            var material = new Material(Shader.Find("LoogaSoft/Foliage"));
            _objects.Add(material);
            material.EnableKeyword("_LOOGA_WIND_SKELETON");
            material.SetTexture("_WindSkeleton", skeleton);
            material.SetVector("_WindSkeletonGrid", new Vector4(skeleton.width, 1f, skeleton.width, 1f));
            material.SetVector("_WindSkeletonAngle", angle);
            material.SetVector("_WindSkeletonFrequency", new Vector4(0.5f, 0.75f, 1.1f, 1.5f));
            material.SetVector("_WindSkeletonParams", new Vector4(1f, 0.3f, 2f, 0f));
            material.SetVector("_WindParams", new Vector4(0.25f, speed, 5f, 0f));
            return material;
        }
    }
}
