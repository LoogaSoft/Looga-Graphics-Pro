using NUnit.Framework;
using Unity.Collections;
using Unity.Mathematics;

namespace LoogaSoft.VirtualGeometry.Tests
{
    // The voxel coverage rays (ClusterRayScene, ClusterCoverageRays): the hierarchy finds the same hits as a test of all
    // triangles, and the coverage of simple surfaces.
    public sealed class VgCoverageTests
    {
        #region Tests
        [Test]
        public void TheHierarchyFindsTheHitsOfAllTriangles()
        {
            var random = new Random(7u);
            var positions = new NativeArray<float3>(600, Allocator.TempJob);
            var indices = new NativeArray<int>(600, Allocator.TempJob);
            for (int vertex = 0; vertex < positions.Length; vertex += 3)
            {
                float3 centre = random.NextFloat3(-2f, 2f);
                positions[vertex] = centre + random.NextFloat3(-0.3f, 0.3f);
                positions[vertex + 1] = centre + random.NextFloat3(-0.3f, 0.3f);
                positions[vertex + 2] = centre + random.NextFloat3(-0.3f, 0.3f);
            }
            for (int index = 0; index < indices.Length; index++)
            {
                indices[index] = index;
            }
            ClusterRayScene scene = ClusterRayScene.Build(positions, indices, default, Allocator.TempJob);
            var all = new NativeList<int>(200, Allocator.TempJob);
            for (int item = 0; item < 200; item++)
            {
                all.Add(item);
            }
            int hits = 0;
            for (int ray = 0; ray < 2000; ray++)
            {
                float3 origin = random.NextFloat3(-3f, 3f);
                float3 direction = math.normalize(random.NextFloat3(-1f, 1f));
                bool tree = scene.AnyHit(origin, direction, 0f, 2f);
                Assert.That(tree, Is.EqualTo(scene.AnyHit(all, origin, direction, 0f, 2f)), "ray " + ray);
                // The query of the box of the segment finds the hit triangles too.
                float3 end = origin + direction * 2f;
                var items = new NativeList<int>(64, Allocator.TempJob);
                scene.QueryBox(math.min(origin, end), math.max(origin, end), ref items);
                Assert.That(scene.AnyHit(items, origin, direction, 0f, 2f), Is.EqualTo(tree), "query of ray " + ray);
                items.Dispose();
                if (tree) hits++;
            }
            Assert.That(hits, Is.GreaterThan(40), "some rays hit");
            all.Dispose();
            scene.Dispose();
            indices.Dispose();
            positions.Dispose();
        }

        [Test]
        public void CoverageOfEmptyCrossedAndFullVoxels()
        {
            // Two triangles of the plane z = 0.5 across the unit voxel and beyond.
            var positions = new NativeArray<float3>(4, Allocator.TempJob);
            positions[0] = new float3(-1f, -1f, 0.5f);
            positions[1] = new float3(2f, -1f, 0.5f);
            positions[2] = new float3(2f, 2f, 0.5f);
            positions[3] = new float3(-1f, 2f, 0.5f);
            var indices = new NativeArray<int>(new[] { 0, 1, 2, 0, 2, 3 }, Allocator.TempJob);
            ClusterRayScene scene = ClusterRayScene.Build(positions, indices, default, Allocator.TempJob);
            ClusterCoverageRays rays = ClusterCoverageRays.Create(Allocator.TempJob);

            float crossed = rays.Coverage(scene, float3.zero, 1f, int3.zero);
            Assert.That(crossed, Is.GreaterThan(0.3f).And.LessThan(0.9f), "a plane through the voxel centre");
            Assert.That(rays.Coverage(scene, new float3(0f, 0f, 2f), 1f, new int3(0, 0, 2)), Is.Zero, "empty voxel");
            // Many planes through the voxel: almost every chord crosses one.
            var stack = new NativeArray<float3>(40, Allocator.TempJob);
            var stackIndices = new NativeArray<int>(60, Allocator.TempJob);
            for (int layer = 0; layer < 10; layer++)
            {
                float z = 0.05f + 0.1f * layer;
                stack[layer * 4] = new float3(-1f, -1f, z);
                stack[layer * 4 + 1] = new float3(2f, -1f, z);
                stack[layer * 4 + 2] = new float3(2f, 2f, z);
                stack[layer * 4 + 3] = new float3(-1f, 2f, z);
                int[] quad = { 0, 1, 2, 0, 2, 3 };
                for (int corner = 0; corner < 6; corner++)
                {
                    stackIndices[layer * 6 + corner] = layer * 4 + quad[corner];
                }
            }
            ClusterRayScene full = ClusterRayScene.Build(stack, stackIndices, default, Allocator.TempJob);
            Assert.That(rays.Coverage(full, float3.zero, 1f, int3.zero), Is.GreaterThan(0.85f), "layers fill the voxel");
            full.Dispose();
            stackIndices.Dispose();
            stack.Dispose();
            rays.Dispose();
            scene.Dispose();
            indices.Dispose();
            positions.Dispose();
        }

        [Test]
        public void TheSampleGivesTheCoverageAndTheNormalDistribution()
        {
            // The plane z = 0.5 with vertex normals along +z: the SGGX is coverage n n^T, so its projected area is
            // sqrt(coverage) towards z and zero across.
            var positions = new NativeArray<float3>(4, Allocator.TempJob);
            positions[0] = new float3(-1f, -1f, 0.5f);
            positions[1] = new float3(2f, -1f, 0.5f);
            positions[2] = new float3(2f, 2f, 0.5f);
            positions[3] = new float3(-1f, 2f, 0.5f);
            var normals = new NativeArray<float3>(4, Allocator.TempJob);
            for (int vertex = 0; vertex < 4; vertex++)
            {
                normals[vertex] = new float3(0f, 0f, 1f);
            }
            var indices = new NativeArray<int>(new[] { 0, 1, 2, 0, 2, 3 }, Allocator.TempJob);
            ClusterRayScene scene = ClusterRayScene.Build(positions, indices, normals, Allocator.TempJob);
            ClusterCoverageRays rays = ClusterCoverageRays.Create(Allocator.TempJob);

            ClusterVoxelSample sample = rays.Sample(scene, float3.zero, 1f, int3.zero);
            Assert.That(sample.Coverage, Is.EqualTo(rays.Coverage(scene, float3.zero, 1f, int3.zero)), "same coverage");
            Assert.That(sample.HitItem, Is.GreaterThanOrEqualTo(0), "a last hit");
            Assert.That(sample.Ndf.ProjectedArea(new float3(0f, 0f, 1f)), Is.EqualTo(math.sqrt(sample.Coverage))
                .Within(1e-4f), "towards the normal");
            Assert.That(sample.Ndf.ProjectedArea(new float3(1f, 0f, 0f)), Is.EqualTo(0f).Within(1e-4f), "across");
            ClusterVoxelSample empty = rays.Sample(scene, new float3(0f, 0f, 2f), 1f, new int3(0, 0, 2));
            Assert.That(empty.Coverage, Is.Zero);
            Assert.That(empty.HitItem, Is.EqualTo(-1));
            rays.Dispose();
            scene.Dispose();
            indices.Dispose();
            normals.Dispose();
            positions.Dispose();
        }
        #endregion
    }
}
