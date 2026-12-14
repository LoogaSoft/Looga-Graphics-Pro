using System.Collections.Generic;
using System.Linq;
using NUnit.Framework;
using UnityEngine;

namespace LoogaSoft.VirtualGeometry.Tests
{
    // The streaming pages of VgPageLayout (stage S1): the paged payload decodes as the mesh, the page limits, the
    // groups and the page dependencies.
    public sealed class VgPageLayoutTests
    {
        private static VgMeshData s_Rock;
        private static VgMeshData s_Crown;

        // A rock large enough for several streaming pages.
        internal static VgMeshData Rock => s_Rock ??= VgMeshBuilder.Build(VgMeshTests.MakeRockSource(5, 4f),
            VgMeshSettings.Default);

        // A crown with voxel clusters.
        internal static VgMeshData Crown
        {
            get
            {
                if (s_Crown != null) return s_Crown;
                VgBrickDagTests.MakeCrown(out Vector3[] positions, out Vector3[] normals, out Vector4[] uvs,
                    out int[] indices);
                var source = new VgMeshSource
                {
                    Positions = positions, Normals = new Vector4[positions.Length], Indices = indices
                };
                for (int vertex = 0; vertex < positions.Length; vertex++) source.Normals[vertex] = normals[vertex];
                source.Uvs[0] = uvs;
                source.UvComponents[0] = 2;
                VgMeshSettings settings = VgMeshSettings.Default;
                settings.VoxelBricks = true;
                s_Crown = VgMeshBuilder.Build(source, settings);
                return s_Crown;
            }
        }

        private static IEnumerable<string> Meshes => new[] { "rock", "crown" };

        private static VgMeshData Mesh(string name) => name == "rock" ? Rock : Crown;

        [TestCaseSource(nameof(Meshes))]
        public void ThePagedPayloadDecodesAsTheMesh(string name)
        {
            VgMeshData data = Mesh(name);
            VgPageLayout layout = VgPageLayout.Build(data);
            VgMeshData paged = Paged(data, layout);
            Assert.That(paged.FindDamage(), Is.Null, "damage of the paged copy");
            for (int index = 0; index < data.Clusters.Length; index++)
            {
                VgCluster original = data.Clusters[index];
                VgCluster moved = paged.Clusters[index];
                Assert.That(Slice(paged.Positions, moved.PositionStart, VgPageLayout.PositionWords(moved)),
                    Is.EqualTo(Slice(data.Positions, original.PositionStart, VgPageLayout.PositionWords(original))),
                    $"positions of cluster {index}");
                Assert.That(Slice(paged.Attributes, moved.AttributeStart, VgPageLayout.AttributeWords(moved)),
                    Is.EqualTo(Slice(data.Attributes, original.AttributeStart, VgPageLayout.AttributeWords(original))),
                    $"attributes of cluster {index}");
                Assert.That(Slice(paged.Triangles, moved.TriangleStart, VgPageLayout.TriangleWords(moved)),
                    Is.EqualTo(Slice(data.Triangles, original.TriangleStart, VgPageLayout.TriangleWords(original))),
                    $"triangles of cluster {index}");
                if (original.IsBrick)
                {
                    for (int brick = 0; brick < original.BrickCount; brick++)
                    {
                        Assert.That(VgMeshDecoder.BrickCorner(paged, moved, brick),
                            Is.EqualTo(VgMeshDecoder.BrickCorner(data, original, brick)), $"brick {brick} of {index}");
                    }
                    for (int rank = 0; rank < original.VertexCount; rank++)
                    {
                        VgMeshDecoder.Voxel(data, original, rank, out float density, out int material);
                        VgMeshDecoder.Voxel(paged, moved, rank, out float pagedDensity, out int pagedMaterial);
                        Assert.That((pagedDensity, pagedMaterial), Is.EqualTo((density, material)),
                            $"voxel {rank} of {index}");
                    }
                    continue;
                }
                for (int vertex = 0; vertex < original.VertexCount; vertex++)
                {
                    Assert.That(VgMeshDecoder.Position(paged, moved, vertex),
                        Is.EqualTo(VgMeshDecoder.Position(data, original, vertex)), $"vertex {vertex} of {index}");
                }
                for (int triangle = 0; triangle < original.TriangleCount; triangle++)
                {
                    VgMeshDecoder.Triangle(data, original, triangle, out int a, out int b, out int c, out int slot);
                    VgMeshDecoder.Triangle(paged, moved, triangle, out int pa, out int pb, out int pc, out int ps);
                    Assert.That((pa, pb, pc, ps), Is.EqualTo((a, b, c, slot)), $"triangle {triangle} of {index}");
                }
            }
        }

        [TestCaseSource(nameof(Meshes))]
        public void EachClusterIsInOnePageWithinThePageLimit(string name)
        {
            VgMeshData data = Mesh(name);
            VgPageLayout layout = VgPageLayout.Build(data);
            var seen = new int[data.Clusters.Length];
            for (int page = 0; page < layout.Pages.Length; page++)
            {
                VgPage target = layout.Pages[page];
                foreach (int index in target.Clusters)
                {
                    seen[index]++;
                    Assert.That(layout.ClusterPages[index], Is.EqualTo(page), $"page of cluster {index}");
                }
                int payload = target.Clusters.Sum(index => VgPageLayout.PayloadWords(data.Clusters[index]));
                Assert.That(target.Words, Is.EqualTo(payload + 3 * VgPageLayout.StreamPadWords),
                    $"words of page {page}");
                Assert.That(target.Root, Is.EqualTo(page < layout.RootPageCount), $"root flag of page {page}");
                bool rootClusters = target.Clusters.Any(index =>
                    data.Clusters[index].ParentError >= VgCluster.RootParentError);
                int limit = target.Root ? VgPageLayout.RootPageWords : VgPageLayout.PageWords;
                if (!rootClusters)
                {
                    Assert.That(payload, Is.LessThanOrEqualTo(limit), $"payload of page {page}");
                }
            }
            Assert.That(seen, Is.All.EqualTo(1), "each cluster in one page");
            Assert.That(layout.RootPageCount, Is.GreaterThan(0), "root pages");
            for (int index = 0; index < data.Clusters.Length; index++)
            {
                if (data.Clusters[index].ParentError < VgCluster.RootParentError) continue;
                Assert.That(layout.ClusterPages[index], Is.LessThan(layout.RootPageCount), $"root cluster {index}");
            }
            Assert.That(layout.Pages.Length, Is.GreaterThan(layout.RootPageCount), "streaming pages");
        }

        [TestCaseSource(nameof(Meshes))]
        public void TheGroupsAreTheBuilderGroups(string name)
        {
            VgMeshData data = Mesh(name);
            VgPageLayout layout = VgPageLayout.Build(data);
            var builderOfLayout = new Dictionary<int, int>();
            var layoutOfBuilder = new Dictionary<(int, int), int>();
            for (int index = 0; index < data.Clusters.Length; index++)
            {
                VgCluster cluster = data.Clusters[index];
                if (cluster.ParentError >= VgCluster.RootParentError) continue;
                int group = layout.ClusterGroups[index];
                var builder = (cluster.LevelIndex, cluster.Group);
                if (builderOfLayout.TryGetValue(group, out int level))
                {
                    Assert.That(level, Is.EqualTo(cluster.LevelIndex), $"level of group {group}");
                }
                builderOfLayout[group] = cluster.LevelIndex;
                if (layoutOfBuilder.TryGetValue(builder, out int known))
                {
                    Assert.That(group, Is.EqualTo(known), $"builder group {builder} of cluster {index}");
                }
                layoutOfBuilder[builder] = group;
            }
            Assert.That(layoutOfBuilder.Values.Distinct().Count(), Is.EqualTo(layoutOfBuilder.Count),
                "one layout group for each builder group");
        }

        [TestCaseSource(nameof(Meshes))]
        public void APageDependsOnTheCoarserPagesMadeFromIt(string name)
        {
            VgMeshData data = Mesh(name);
            VgPageLayout layout = VgPageLayout.Build(data);
            int dependent = 0;
            for (int page = 0; page < layout.Pages.Length; page++)
            {
                foreach (int dependency in layout.Pages[page].Dependencies)
                {
                    Assert.That(dependency, Is.LessThan(page), $"dependency {dependency} of page {page} comes first");
                }
                if (layout.Pages[page].Dependencies.Length > 0) dependent++;
            }
            Assert.That(dependent, Is.GreaterThan(0), "pages with dependencies");
            // Each streaming page with clusters above level 0 or with parents depends on the page of a parent cluster.
            for (int page = layout.RootPageCount; page < layout.Pages.Length; page++)
            {
                bool hasParents = layout.Pages[page].Clusters.Any(index =>
                    data.Clusters[index].ParentError < VgCluster.RootParentError &&
                    layout.ClusterPages[ParentOf(data, index)] != page);
                if (hasParents)
                {
                    Assert.That(layout.Pages[page].Dependencies, Is.Not.Empty, $"dependencies of page {page}");
                }
            }
        }

        // A cluster made from the group of the cluster (its error and sphere are the parent error and sphere).
        private static int ParentOf(VgMeshData data, int index)
        {
            VgCluster child = data.Clusters[index];
            for (int other = 0; other < data.Clusters.Length; other++)
            {
                VgCluster parent = data.Clusters[other];
                if (parent.LevelIndex == child.LevelIndex + 1 && parent.LodError == child.ParentError &&
                    parent.LodSphere == child.ParentSphere)
                    return other;
            }
            Assert.Fail($"cluster {index} has no parent cluster");
            return -1;
        }

        // A copy of the mesh whose streams are the pages one after the other, with the cluster starts in the pages.
        private static VgMeshData Paged(VgMeshData data, VgPageLayout layout)
        {
            var words = new List<uint>();
            var pageStart = new int[layout.Pages.Length];
            for (int page = 0; page < layout.Pages.Length; page++)
            {
                pageStart[page] = words.Count;
                words.AddRange(layout.WritePage(data, page));
            }
            uint[] stream = words.ToArray();
            var clusters = (VgCluster[])data.Clusters.Clone();
            for (int index = 0; index < clusters.Length; index++)
            {
                int start = pageStart[layout.ClusterPages[index]];
                // A voxel cluster keeps its voxel edge in its position start.
                if (!clusters[index].IsBrick)
                {
                    clusters[index].PositionStart = (uint)(start + layout.PositionOffsets[index]);
                }
                clusters[index].AttributeStart = (uint)(start + layout.AttributeOffsets[index]);
                clusters[index].TriangleStart = (uint)(start + layout.TriangleOffsets[index]);
            }
            return new VgMeshData
            {
                SourceHash = data.SourceHash, SourceTriangles = data.SourceTriangles, LevelCount = data.LevelCount,
                MaterialCount = data.MaterialCount, OpaqueLeafSlots = data.OpaqueLeafSlots,
                PositionStep = data.PositionStep, Bounds = data.Bounds, Sphere = data.Sphere, Fields = data.Fields,
                ComponentCount = data.ComponentCount, RangeStride = data.RangeStride, Clusters = clusters,
                Positions = stream, Attributes = stream, AttributeRanges = data.AttributeRanges, Triangles = stream,
                Assembly = data.Assembly
            };
        }

        private static uint[] Slice(uint[] words, uint start, int count)
        {
            var slice = new uint[count];
            System.Array.Copy(words, start, slice, 0, count);
            return slice;
        }
    }
}
