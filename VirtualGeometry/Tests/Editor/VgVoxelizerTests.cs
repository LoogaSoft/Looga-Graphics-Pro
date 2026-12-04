using NUnit.Framework;
using Unity.Collections;
using Unity.Mathematics;

namespace LoogaSoft.VirtualGeometry.Tests
{
    // The brick voxelizer of the voxel parents (ClusterVoxelizer): placement, area, coverage, values and materials.
    public sealed class VgVoxelizerTests
    {
        #region Tests
        [Test]
        public void ABrickHoldsTheBoxInFourVoxels()
        {
            ClusterVoxelizer.Place(new float3(0.01f), new float3(0.99f), 1f / 1024f, out float3 origin, out float edge);
            Assert.That(edge, Is.EqualTo(1f / 4f), "edge");
            Assert.That(origin, Is.EqualTo(float3.zero), "origin");

            ClusterVoxelizer.Place(new float3(-3.3f, 2f, 0f), new float3(-3.2f, 2.05f, 0f), 1f / 1024f, out origin,
                out edge);
            Assert.That(edge, Is.EqualTo(1f / 32f), "small box");
            Assert.That(math.all(origin <= new float3(-3.3f, 2f, 0f)), Is.True, "origin below the box");
            Assert.That(math.all(origin + edge * 4f > new float3(-3.2f, 2.05f, 0f)), Is.True, "end above the box");
            Assert.That(math.all(math.frac(origin / edge) == 0f), Is.True, "origin on the voxel grid");
        }

        [Test]
        public void AFlatSquareFillsOneVoxelLayer()
        {
            using var mesh = new Square(0.0625f, 0, 0);
            var voxelizer = new ClusterVoxelizer(1, 1, Allocator.Temp);
            Voxelize(ref voxelizer, mesh, 0f, 1f / 4f, out NativeList<BrickVoxel> voxels, out NativeList<float4> values);
            Assert.That(voxels.Length, Is.EqualTo(16), "one layer");
            float total = 0f;
            for (int index = 0; index < voxels.Length; index++)
            {
                BrickVoxel voxel = voxels[index];
                total += voxel.Area;
                Assert.That(voxel.Index / 16, Is.EqualTo(0), "layer z 0");
                Assert.That(voxel.Density, Is.EqualTo(1f).Within(1e-4f), "coverage " + index);
                // UV = (x, y): the mean is the voxel center.
                float2 center = (new float2(voxel.Index % 4, voxel.Index / 4 % 4) + 0.5f) / 4f;
                Assert.That(math.distance(values[index].xy, center), Is.LessThan(1e-4f), "mean UV " + index);
                if (index > 0) Assert.That(voxel.Index, Is.GreaterThan(voxels[index - 1].Index), "index order");
            }
            Assert.That(total, Is.EqualTo(1f).Within(1e-4f), "area");
            voxels.Dispose();
            values.Dispose();
            voxelizer.Dispose();
        }

        [Test]
        public void EachVoxelTakesTheMaterialWithTheMostArea()
        {
            // Triangle 0 (material 0) is below the diagonal x = y, triangle 1 (material 1) above it.
            using var mesh = new Square(0.0625f, 0, 1);
            var voxelizer = new ClusterVoxelizer(1, 2, Allocator.Temp);
            Voxelize(ref voxelizer, mesh, 0f, 1f / 4f, out NativeList<BrickVoxel> voxels, out NativeList<float4> values);
            values.Dispose();
            foreach (BrickVoxel voxel in voxels)
            {
                int x = voxel.Index % 4;
                int y = voxel.Index / 4 % 4;
                if (x > y) Assert.That(voxel.Material, Is.EqualTo(0), $"voxel {x}, {y}");
                if (y > x) Assert.That(voxel.Material, Is.EqualTo(1), $"voxel {x}, {y}");
            }
            voxels.Dispose();
            voxelizer.Dispose();
        }

        [Test]
        public void ACoarserBrickKeepsTheAreaOfTheFinerVoxels()
        {
            using var mesh = new Square(0.0625f, 0, 0);
            var voxelizer = new ClusterVoxelizer(1, 1, Allocator.Temp);
            Voxelize(ref voxelizer, mesh, 0f, 1f / 4f, out NativeList<BrickVoxel> fine, out NativeList<float4> fineValues);

            var centers = new float3[fine.Length];
            for (int index = 0; index < fine.Length; index++)
            {
                centers[index] = voxelizer.VoxelCenter(fine[index].Index);
            }
            voxelizer.Begin(float3.zero, 1f / 2f);
            for (int index = 0; index < fine.Length; index++)
            {
                voxelizer.AddPoint(centers[index], fine[index].Area, fine[index].Material, fineValues.AsArray(), index);
            }
            var coarse = new NativeList<BrickVoxel>(Allocator.Temp);
            var coarseValues = new NativeList<float4>(Allocator.Temp);
            voxelizer.Write(coarse, coarseValues);
            Assert.That(coarse.Length, Is.EqualTo(4), "2 x 2 voxels");
            float total = 0f;
            for (int index = 0; index < coarse.Length; index++)
            {
                total += coarse[index].Area;
                Assert.That(coarse[index].Density, Is.EqualTo(1f).Within(1e-4f), "coverage " + index);
                float2 center = (new float2(coarse[index].Index % 4, coarse[index].Index / 4 % 4) + 0.5f) / 2f;
                Assert.That(math.distance(coarseValues[index].xy, center), Is.LessThan(1e-4f), "mean UV " + index);
            }
            Assert.That(total, Is.EqualTo(1f).Within(1e-4f), "area");
            fine.Dispose();
            fineValues.Dispose();
            coarse.Dispose();
            coarseValues.Dispose();
            voxelizer.Dispose();
        }

        [Test]
        public void ASmallCardCoversPartOfAVoxel()
        {
            using var mesh = new Square(0.0625f, 0, 0, 0.5f);
            var voxelizer = new ClusterVoxelizer(1, 1, Allocator.Temp);
            // Voxels of 1 unit: the 0.5 by 0.5 square covers a quarter of voxel 0.
            Voxelize(ref voxelizer, mesh, 0f, 1f, out NativeList<BrickVoxel> voxels, out NativeList<float4> values);
            Assert.That(voxels.Length, Is.EqualTo(1));
            Assert.That(voxels[0].Density, Is.EqualTo(0.25f).Within(1e-4f));
            voxels.Dispose();
            values.Dispose();
            voxelizer.Dispose();
        }
        #endregion

        #region Helpers
        private static void Voxelize(ref ClusterVoxelizer voxelizer, Square mesh, float origin, float edge,
            out NativeList<BrickVoxel> voxels, out NativeList<float4> values)
        {
            voxelizer.Begin(new float3(origin), edge);
            voxelizer.AddTriangle(mesh.Positions, mesh.Values, 0, 1, 2, mesh.MaterialA);
            voxelizer.AddTriangle(mesh.Positions, mesh.Values, 0, 2, 3, mesh.MaterialB);
            voxels = new NativeList<BrickVoxel>(Allocator.Temp);
            values = new NativeList<float4>(Allocator.Temp);
            voxelizer.Write(voxels, values);
            NativeList<BrickVoxel> second = new NativeList<BrickVoxel>(Allocator.Temp);
            NativeList<float4> secondValues = new NativeList<float4>(Allocator.Temp);
            // The same input gives the same voxels.
            voxelizer.Write(second, secondValues);
            Assert.That(second.AsArray().ToArray(), Is.EqualTo(voxels.AsArray().ToArray()), "deterministic");
            second.Dispose();
            secondValues.Dispose();
        }

        // A square of a side in the plane z = height from (0, 0): triangle (0, 1, 2) below the diagonal x = y, triangle
        // (0, 2, 3) above it. One value channel: the UV (x, y).
        private readonly struct Square : System.IDisposable
        {
            public readonly NativeArray<float3> Positions;
            public readonly NativeArray<float4> Values;
            public readonly int MaterialA;
            public readonly int MaterialB;

            public Square(float height, int materialA, int materialB, float side = 1f)
            {
                Positions = new NativeArray<float3>(new[]
                {
                    new float3(0f, 0f, height), new float3(side, 0f, height), new float3(side, side, height),
                    new float3(0f, side, height)
                }, Allocator.Temp);
                Values = new NativeArray<float4>(new[]
                {
                    new float4(0f, 0f, 0f, 0f), new float4(side, 0f, 0f, 0f), new float4(side, side, 0f, 0f),
                    new float4(0f, side, 0f, 0f)
                }, Allocator.Temp);
                MaterialA = materialA;
                MaterialB = materialB;
            }

            public void Dispose()
            {
                Positions.Dispose();
                Values.Dispose();
            }
        }
        #endregion
    }
}
