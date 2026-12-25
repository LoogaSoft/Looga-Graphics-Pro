using System;
using NUnit.Framework;
using UnityEngine;

namespace LoogaSoft.VirtualGeometry.Tests
{
    // The cluster hierarchy with voxel brick parents (ClusterDagBuilder with ClusterBrickInput).
    public sealed class VgBrickDagTests
    {
        private const float MinimumEdge = 1f / 1024f;

        #region Tests
        [Test]
        public void ACrownOfCardsEndsInBricks()
        {
            ClusterDag dag = BuildCrown(out _, out _);
            int bricks = 0;
            int brickGroups = 0;
            int roots = 0;
            foreach (Cluster cluster in dag.Clusters)
            {
                if (cluster.IsBrick) bricks++;
                if (cluster.Group < 0) roots++;
            }
            int brickChildren = 0;
            foreach (ClusterGroup group in dag.Groups)
            {
                if (!dag.Clusters[group.FirstChild].IsBrick) continue;

                brickGroups++;
                brickChildren += group.ChildCount;
                for (int child = group.FirstChild; child < group.FirstChild + group.ChildCount; child++)
                {
                    Assert.That(dag.Clusters[child].IsBrick, Is.True, "a group has bricks or triangles, not both");
                    Assert.That(dag.Clusters[child].VoxelEdge, Is.EqualTo(dag.Clusters[group.FirstChild].VoxelEdge),
                        "one voxel edge for each group");
                }
            }
            Assert.That(bricks, Is.GreaterThan(0), "bricks");
            Assert.That(brickChildren, Is.EqualTo(bricks), "each brick is a child of one group");
            Assert.That(brickGroups, Is.LessThan(bricks), "groups with several bricks");
            Assert.That(roots, Is.EqualTo(1), "one root");
            Cluster root = Array.Find(dag.Clusters, cluster => cluster.Group < 0);
            Assert.That(root.IsBrick, Is.True, "the root is a brick");
            Assert.That(dag.VoxelChannels, Is.EqualTo(1));
            Assert.That(dag.VoxelValues.Length, Is.EqualTo(dag.Voxels.Length));
        }

        [Test]
        public void GroupsSwitchAsAWholeAndErrorsGrow()
        {
            ClusterDag dag = BuildCrown(out _, out _);
            for (int index = 0; index < dag.Groups.Length; index++)
            {
                ClusterGroup group = dag.Groups[index];
                int members = 0;
                foreach (Cluster cluster in dag.Clusters)
                {
                    if (cluster.Group != index) continue;

                    members++;
                    Assert.That(cluster.ParentError, Is.EqualTo(group.Error), $"group {index}: member parent error");
                    Assert.That(cluster.ParentBounds, Is.EqualTo(group.Bounds), $"group {index}: member parent sphere");
                    Assert.That(cluster.LodError, Is.LessThanOrEqualTo(group.Error), $"group {index}: error grows");
                    Assert.That(Contains(group.Bounds, cluster.LodBounds), Is.True, $"group {index}: sphere holds child");
                }
                Assert.That(members, Is.EqualTo(group.ClusterCount), $"group {index}: members");
                for (int child = group.FirstChild; child < group.FirstChild + group.ChildCount; child++)
                {
                    Assert.That(dag.Clusters[child].LodError, Is.EqualTo(group.Error), $"group {index}: child error");
                    Assert.That(dag.Clusters[child].LodBounds, Is.EqualTo(group.Bounds), $"group {index}: child sphere");
                }
            }
        }

        [Test]
        public void BricksKeepTheAreaOfTheirMembers()
        {
            ClusterDag dag = BuildCrown(out Vector3[] positions, out _);
            int checkedBricks = 0;
            for (int index = 0; index < dag.Groups.Length; index++)
            {
                ClusterGroup group = dag.Groups[index];
                if (!dag.Clusters[group.FirstChild].IsBrick) continue;

                double memberArea = 0.0;
                foreach (Cluster cluster in dag.Clusters)
                {
                    if (cluster.Group != index) continue;

                    memberArea += cluster.IsBrick ? BrickArea(dag, cluster) : TriangleArea(dag, cluster, positions);
                }
                double brickArea = 0.0;
                for (int child = group.FirstChild; child < group.FirstChild + group.ChildCount; child++)
                {
                    brickArea += BrickArea(dag, dag.Clusters[child]);
                }
                Assert.That(brickArea, Is.EqualTo(memberArea).Within(memberArea * 1e-3), "group " + index);
                checkedBricks++;
            }
            Assert.That(checkedBricks, Is.GreaterThan(0));
        }

        [Test]
        public void TheBrickBuildIsDeterministic()
        {
            ClusterDag first = BuildCrown(out _, out _);
            ClusterDag second = BuildCrown(out _, out _);
            Assert.That(second.Clusters.Length, Is.EqualTo(first.Clusters.Length), "clusters");
            Assert.That(second.Voxels, Is.EqualTo(first.Voxels), "voxels");
            Assert.That(second.VoxelValues, Is.EqualTo(first.VoxelValues), "values");
            Assert.That(second.Indices, Is.EqualTo(first.Indices), "indices");
        }

        [Test]
        public void RootBricksAddsCoarserLevelsOnly()
        {
            ClusterDag usual = BuildCrown(out Vector3[] positions, out _);
            ClusterDag coarse = BuildCrown(out _, out _, 2);
            Cluster usualRoot = Array.Find(usual.Clusters, cluster => cluster.Group < 0);
            Assert.That(usualRoot.BrickCount, Is.GreaterThan(2).And.LessThanOrEqualTo(32), "the root as Nanite");
            Assert.That(coarse.LevelCount, Is.GreaterThan(usual.LevelCount), "more levels");
            for (int index = 0; index < usual.Clusters.Length; index++)
            {
                Assert.That(coarse.Clusters[index].LodError, Is.EqualTo(usual.Clusters[index].LodError), "error " + index);
                Assert.That(coarse.Clusters[index].BrickCount, Is.EqualTo(usual.Clusters[index].BrickCount), "bricks " + index);
            }

            double area = 0.0;
            for (int corner = 0; corner < usual.SourceTriangles * 3; corner += 3)
            {
                Vector3 a = positions[usual.Indices[corner]];
                area += 0.5 * Vector3.Cross(positions[usual.Indices[corner + 1]] - a,
                    positions[usual.Indices[corner + 2]] - a).magnitude;
            }
            int bricks = usualRoot.BrickCount;
            float error = usualRoot.LodError;
            for (int index = usual.Clusters.Length; index < coarse.Clusters.Length; index++)
            {
                Cluster cluster = coarse.Clusters[index];
                Assert.That(cluster.IsBrick, Is.True, "a voxel level");
                Assert.That(cluster.BrickCount, Is.LessThan(bricks), "fewer bricks");
                Assert.That(cluster.LodError, Is.GreaterThan(error), "a larger error");
                Assert.That(BrickArea(coarse, cluster), Is.EqualTo(area).Within(area * 1e-2), "the area stays");
                bricks = cluster.BrickCount;
                error = cluster.LodError;
            }
            Assert.That(bricks, Is.LessThanOrEqualTo(2), "the last level");
            Assert.That(Array.FindAll(coarse.Clusters, cluster => cluster.Group < 0).Length, Is.EqualTo(1), "one root");
        }
        #endregion

        #region Helpers
        // 1,500 square cards (cardSize units on a side) in a sphere of radius 2, each with its own four vertices, normals
        // and UVs (0 to 1).
        internal static void MakeCrown(out Vector3[] positions, out Vector3[] normals, out Vector4[] uvs,
            out int[] indices, float cardSize = 0.1f)
        {
            const int Cards = 1500;
            var random = new System.Random(7);
            positions = new Vector3[Cards * 4];
            normals = new Vector3[Cards * 4];
            uvs = new Vector4[Cards * 4];
            indices = new int[Cards * 6];
            for (int card = 0; card < Cards; card++)
            {
                Vector3 center;
                do
                {
                    center = new Vector3(Next(random), Next(random), Next(random)) * 2f;
                } while (center.sqrMagnitude > 4f);
                Quaternion rotation = Quaternion.Euler(Next(random) * 180f, Next(random) * 180f, Next(random) * 180f);
                for (int corner = 0; corner < 4; corner++)
                {
                    var uv = new Vector2(corner == 1 || corner == 2 ? 1f : 0f, corner >= 2 ? 1f : 0f);
                    positions[card * 4 + corner] = center + rotation * new Vector3(uv.x - 0.5f, uv.y - 0.5f, 0f) * cardSize;
                    normals[card * 4 + corner] = rotation * Vector3.forward;
                    uvs[card * 4 + corner] = new Vector4(uv.x, uv.y, 0f, 0f);
                }
                int[] quad = { 0, 1, 2, 0, 2, 3 };
                for (int corner = 0; corner < 6; corner++)
                {
                    indices[card * 6 + corner] = card * 4 + quad[corner];
                }
            }
        }

        private static ClusterDag BuildCrown(out Vector3[] positions, out Vector4[] uvs, int rootBricks = 0)
        {
            MakeCrown(out positions, out _, out uvs, out int[] indices);
            var bricks = new ClusterBrickInput
            {
                MinimumEdge = MinimumEdge,
                VertexValues = uvs,
                Channels = 1,
                MaterialCount = 1,
                RootBricks = rootBricks
            };
            return ClusterDagBuilder.Build(positions, null, null, indices, null, ClusterDagSettings.Default, null, bricks);
        }

        private static float Next(System.Random random)
        {
            return (float)(random.NextDouble() * 2.0 - 1.0);
        }

        private static double BrickArea(ClusterDag dag, Cluster brick)
        {
            double area = 0.0;
            for (int voxel = brick.VoxelStart; voxel < brick.VoxelStart + brick.VoxelCount; voxel++)
            {
                area += dag.Voxels[voxel].Area;
            }
            return area;
        }

        private static double TriangleArea(ClusterDag dag, Cluster cluster, Vector3[] positions)
        {
            double area = 0.0;
            for (int corner = cluster.IndexStart; corner < cluster.IndexStart + cluster.TriangleCount * 3; corner += 3)
            {
                Vector3 a = positions[dag.Indices[corner]];
                area += 0.5 * Vector3.Cross(positions[dag.Indices[corner + 1]] - a,
                    positions[dag.Indices[corner + 2]] - a).magnitude;
            }
            return area;
        }

        private static bool Contains(Vector4 outer, Vector4 inner)
        {
            return Vector3.Distance(outer, inner) + inner.w <= outer.w * 1.00001f + 1e-6f;
        }
        #endregion
    }
}
