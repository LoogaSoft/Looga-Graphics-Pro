using System;
using System.Collections.Generic;
using NUnit.Framework;
using UnityEngine;

namespace LoogaSoft.VirtualGeometry.Tests
{
    // The cluster hierarchy (VgClusterHierarchy): each cluster is in one leaf, and the traversal selects exactly the cut
    // of a full scan of the clusters, with fewer cluster tests.
    public sealed class VgClusterHierarchyTests
    {
        private static readonly float[] PixelLimits = { 0.5f, 1f, 2f, 8f };

        [Test]
        public void EveryClusterIsInOneLeaf()
        {
            foreach (VgMeshData data in Meshes())
            {
                VgClusterHierarchy hierarchy = VgClusterHierarchy.Build(data.Clusters);
                var seen = new int[data.Clusters.Length];
                int leafClusters = 0;
                for (int node = 0; node < hierarchy.NodeCount; node++)
                {
                    Assert.That(hierarchy.ChildCounts[node], Is.InRange(1, VgClusterHierarchy.Fanout));
                    for (int index = 0; index < hierarchy.ChildCounts[node]; index++)
                    {
                        VgClusterHierarchy.Child child = hierarchy.Children[node * VgClusterHierarchy.Fanout + index];
                        if (!child.IsLeaf)
                        {
                            Assert.That(child.Node, Is.GreaterThan(node), "children come after their node");
                            continue;
                        }
                        Assert.That(child.ClusterCount, Is.InRange(1, VgClusterHierarchy.MaximumLeafClusters));
                        for (int entry = child.ClusterStart; entry < child.ClusterStart + child.ClusterCount; entry++)
                        {
                            seen[hierarchy.Clusters[entry]]++;
                            leafClusters++;
                        }
                    }
                }
                Assert.That(leafClusters, Is.EqualTo(data.Clusters.Length));
                Assert.That(Array.TrueForAll(seen, count => count == 1), "each cluster in exactly one leaf");
            }
        }

        [Test]
        public void TheTraversalSelectsTheCutOfAFullScan()
        {
            var random = new System.Random(7);
            foreach (VgMeshData data in Meshes())
            {
                VgClusterHierarchy hierarchy = VgClusterHierarchy.Build(data.Clusters);
                float radius = data.Sphere.w;
                Vector3 center = data.Sphere;
                long scanned = 0;
                long tested = 0;
                var expected = new List<int>();
                var actual = new List<int>();
                for (int view = 0; view < 200; view++)
                {
                    // Views from inside the mesh to a thousand radii away, in all directions.
                    Vector3 direction = new Vector3((float)random.NextDouble() - 0.5f, (float)random.NextDouble() - 0.5f,
                        (float)random.NextDouble() - 0.5f).normalized;
                    float distance = radius * Mathf.Pow(10f, (float)random.NextDouble() * 3.3f - 0.3f);
                    Vector3 viewPosition = center + direction * distance;
                    float pixelsPerUnit = 1440f / (2f * Mathf.Tan(30f * Mathf.Deg2Rad));
                    foreach (float limit in PixelLimits)
                    {
                        expected.Clear();
                        for (int cluster = 0; cluster < data.Clusters.Length; cluster++)
                        {
                            if (VgClusterHierarchy.IsInCut(data.Clusters[cluster], viewPosition, pixelsPerUnit, limit))
                            {
                                expected.Add(cluster);
                            }
                        }
                        actual.Clear();
                        hierarchy.Select(data.Clusters, viewPosition, pixelsPerUnit, limit, actual, out _,
                            out int testedClusters);
                        actual.Sort();
                        Assert.That(actual, Is.EqualTo(expected), $"view {view} at {distance} units, limit {limit}");
                        scanned += data.Clusters.Length;
                        tested += testedClusters;
                    }
                }
                Assert.That(tested, Is.LessThan(scanned / 2), "the traversal tests fewer clusters than a full scan");
                Debug.Log($"VgClusterHierarchyTests: {data.Clusters.Length} clusters, {hierarchy.NodeCount} nodes, " +
                    $"{hierarchy.LeafCount} leaves, depth {hierarchy.Depth}; clusters tested {tested} of {scanned} " +
                    $"({100.0 * tested / scanned:F1} %)");
            }
        }

        // A rock (triangle clusters only) and a crown of cards with voxel bricks.
        private static IEnumerable<VgMeshData> Meshes()
        {
            ClusterDagTests.MakeNoisyRock(5, out Vector3[] rockPositions, out Vector3[] rockNormals, out int[] rockIndices);
            yield return VgMeshBuilder.Build(Source(rockPositions, rockNormals, rockIndices), VgMeshSettings.Default);

            VgBrickDagTests.MakeCrown(out Vector3[] crownPositions, out Vector3[] crownNormals, out Vector4[] uvs,
                out int[] crownIndices);
            VgMeshSource crown = Source(crownPositions, crownNormals, crownIndices);
            crown.Uvs[0] = uvs;
            crown.UvComponents[0] = 2;
            VgMeshSettings settings = VgMeshSettings.Default;
            settings.VoxelBricks = true;
            yield return VgMeshBuilder.Build(crown, settings);
        }

        private static VgMeshSource Source(Vector3[] positions, Vector3[] normals, int[] indices)
        {
            return new VgMeshSource
            {
                Positions = positions,
                Normals = Array.ConvertAll(normals, normal => new Vector4(normal.x, normal.y, normal.z, 1f)),
                Indices = indices
            };
        }
    }
}
