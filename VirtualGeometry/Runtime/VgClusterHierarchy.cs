using System;
using System.Collections.Generic;
using UnityEngine;

namespace LoogaSoft.VirtualGeometry
{
    /// <summary>
    /// The culling hierarchy of the clusters of one mesh, as the Unreal Nanite hierarchy (UE 5.8
    /// NaniteEncodeHierarchy.cpp). A leaf holds the clusters of one group (at most <see cref="MaximumLeafClusters"/>).
    /// A node holds at most <see cref="Fanout"/> children. The selection visits only the children that can hold
    /// clusters of the cut, so it does not test the clusters behind the cut.
    /// </summary>
    /// <remarks>
    /// The build reads only the cluster records (<see cref="VgCluster.Group"/>, level, spheres and errors), so the result
    /// is the same for old and new data. As Unreal, each level of detail gets its own top-down tree (complete, split on
    /// the axis with the smallest box area), and a root joins the trees of the levels. A child stores conservative values
    /// of all clusters under it: a sphere that holds their culling spheres, a sphere that holds their LOD spheres and the
    /// smallest LOD error, a sphere that holds their parent spheres and the largest parent error. Node 0 is the root.
    /// </remarks>
    public sealed class VgClusterHierarchy
    {
        /// <summary>The most children of a node (as Unreal Nanite: 4).</summary>
        public const int Fanout = 4;

        /// <summary>The most clusters of a leaf. A larger group makes several leaves.</summary>
        public const int MaximumLeafClusters = 64;

        /// <summary>One child of a node: a node or a leaf.</summary>
        public struct Child
        {
            /// <summary>Sphere that holds the culling spheres (<see cref="VgCluster.Sphere"/>) of the clusters.</summary>
            public Vector4 Bounds;

            /// <summary>Sphere that holds the LOD spheres of the clusters.</summary>
            public Vector4 LodBounds;

            /// <summary>Sphere that holds the parent spheres of the clusters.</summary>
            public Vector4 ParentBounds;

            /// <summary>The smallest LOD error of the clusters.</summary>
            public float MinLodError;

            /// <summary>The largest parent error of the clusters.</summary>
            public float MaxParentError;

            /// <summary>The child node, or -1 for a leaf.</summary>
            public int Node;

            /// <summary>The first entry of a leaf in <see cref="Clusters"/>.</summary>
            public int ClusterStart;

            /// <summary>The number of clusters of a leaf.</summary>
            public int ClusterCount;

            /// <summary>True when the child is a leaf.</summary>
            public bool IsLeaf => Node < 0;
        }

        /// <summary><see cref="Fanout"/> children for each node. <see cref="ChildCounts"/> gives the used ones.</summary>
        public Child[] Children;

        /// <summary>The number of children of each node (1 to <see cref="Fanout"/>).</summary>
        public int[] ChildCounts;

        /// <summary>The cluster indices of the leaves, leaf by leaf. Each cluster is in exactly one leaf.</summary>
        public int[] Clusters;

        /// <summary>The number of node levels (1 for a root without child nodes).</summary>
        public int Depth;

        /// <summary>The number of nodes.</summary>
        public int NodeCount => ChildCounts.Length;

        /// <summary>The number of leaves.</summary>
        public int LeafCount
        {
            get
            {
                int count = 0;
                for (int node = 0; node < NodeCount; node++)
                {
                    for (int index = 0; index < ChildCounts[node]; index++)
                    {
                        if (Children[node * Fanout + index].IsLeaf) count++;
                    }
                }
                return count;
            }
        }

        #region Selection
        /// <summary>
        /// Adds the indices of the clusters in the cut of a view (<see cref="IsInCut"/>), as the GPU traversal does.
        /// This is the CPU reference: a child is skipped when its largest parent error projects to at most the limit
        /// (every cluster under it is behind the cut), and a leaf also when its smallest LOD error projects to more than
        /// the limit at the farthest point of its LOD sphere (no cluster of it is fine enough).
        /// </summary>
        /// <param name="clusters">The clusters of the mesh that the hierarchy was built from.</param>
        /// <param name="viewPosition">View position in object space.</param>
        /// <param name="pixelsPerUnit">Pixels of one unit at a distance of one unit.</param>
        /// <param name="pixelLimit">The largest projected error of the cut.</param>
        /// <param name="selected">The list that receives the cluster indices.</param>
        /// <param name="visitedChildren">The number of children that the traversal tested.</param>
        /// <param name="testedClusters">The number of clusters that the traversal tested.</param>
        public void Select(VgCluster[] clusters, Vector3 viewPosition, float pixelsPerUnit, float pixelLimit,
            List<int> selected, out int visitedChildren, out int testedClusters)
        {
            visitedChildren = 0;
            testedClusters = 0;
            var stack = new Stack<int>();
            stack.Push(0);
            while (stack.Count > 0)
            {
                int node = stack.Pop();
                for (int index = 0; index < ChildCounts[node]; index++)
                {
                    Child child = Children[node * Fanout + index];
                    visitedChildren++;
                    if (ClusterDagSelection.ProjectedError(child.MaxParentError, child.ParentBounds, viewPosition,
                        pixelsPerUnit) <= pixelLimit) continue;

                    if (!child.IsLeaf)
                    {
                        stack.Push(child.Node);
                        continue;
                    }
                    if (FarthestProjectedError(child.MinLodError, child.LodBounds, viewPosition, pixelsPerUnit) >
                        pixelLimit) continue;

                    for (int entry = child.ClusterStart; entry < child.ClusterStart + child.ClusterCount; entry++)
                    {
                        testedClusters++;
                        int cluster = Clusters[entry];
                        if (IsInCut(clusters[cluster], viewPosition, pixelsPerUnit, pixelLimit)) selected.Add(cluster);
                    }
                }
            }
        }

        /// <summary>
        /// True when a view draws a cluster (the rule of <see cref="ClusterDagSelection.IsSelected"/>): its own error
        /// projects to at most the limit and its parent error projects to more.
        /// </summary>
        public static bool IsInCut(in VgCluster cluster, Vector3 viewPosition, float pixelsPerUnit, float pixelLimit)
        {
            return ClusterDagSelection.ProjectedError(cluster.LodError, cluster.LodSphere, viewPosition, pixelsPerUnit) <=
                pixelLimit && ClusterDagSelection.ProjectedError(cluster.ParentError, cluster.ParentSphere, viewPosition,
                    pixelsPerUnit) > pixelLimit;
        }

        /// <summary>
        /// The screen size of an error at the farthest point of a sphere: a lower bound of the projected error
        /// (<see cref="ClusterDagSelection.ProjectedError"/>) of every sphere inside it.
        /// </summary>
        public static float FarthestProjectedError(float error, Vector4 bounds, Vector3 viewPosition, float pixelsPerUnit)
        {
            if (error <= 0f) return 0f;

            float distance = Vector3.Distance(viewPosition, bounds) + bounds.w;
            return error * pixelsPerUnit / Mathf.Max(distance, 1e-4f);
        }
        #endregion

        #region Build
        // A node or leaf of the build. A leaf has no children.
        private sealed class Item
        {
            public Bounds Box;
            public Vector4 Bounds;
            public Vector4 LodBounds;
            public Vector4 ParentBounds;
            public float MinLodError;
            public float MaxParentError;
            public int ClusterStart;
            public int ClusterCount;
            public List<int> Children;

            public bool IsLeaf => Children == null;
        }

        /// <summary>Builds the hierarchy of the clusters of a mesh.</summary>
        public static VgClusterHierarchy Build(VgCluster[] clusters)
        {
            if (clusters == null || clusters.Length == 0) throw new ArgumentException("The mesh has no clusters.");

            var items = new List<Item>();
            var clusterList = new List<int>(clusters.Length);
            var leavesByLevel = new SortedDictionary<int, List<int>>();
            AddLeaves(clusters, items, clusterList, leavesByLevel);

            // One tree for each level of detail, then a root over the level roots (as Unreal BuildHierarchy).
            var levelRoots = new List<int>();
            foreach (List<int> leaves in leavesByLevel.Values)
            {
                int root = BuildTopDown(items, leaves.ToArray(), 0, leaves.Count, true);
                Item item = items[root];
                if (item.IsLeaf || item.Children.Count == Fanout)
                {
                    levelRoots.Add(root);
                }
                else
                {
                    levelRoots.AddRange(item.Children);
                }
            }
            int top = BuildLodRoots(items, levelRoots.ToArray(), 0, levelRoots.Count, 1);
            if (items[top].IsLeaf)
            {
                items.Add(new Item { Children = new List<int> { top } });
                top = items.Count - 1;
            }
            Aggregate(items, top);
            return Flatten(items, top, clusterList.ToArray());
        }

        // Makes the leaves: the clusters of each group, at most MaximumLeafClusters each, by level of detail. The root
        // clusters (no group) of a level share leaves.
        private static void AddLeaves(VgCluster[] clusters, List<Item> items, List<int> clusterList,
            SortedDictionary<int, List<int>> leavesByLevel)
        {
            var groups = new Dictionary<long, List<int>>();
            var order = new List<long>();
            for (int index = 0; index < clusters.Length; index++)
            {
                long key = ((long)clusters[index].LevelIndex << 32) | (uint)clusters[index].Group;
                if (!groups.TryGetValue(key, out List<int> members))
                {
                    members = new List<int>();
                    groups.Add(key, members);
                    order.Add(key);
                }
                members.Add(index);
            }
            foreach (long key in order)
            {
                List<int> members = groups[key];
                int level = (int)(key >> 32);
                if (!leavesByLevel.TryGetValue(level, out List<int> leaves))
                {
                    leaves = new List<int>();
                    leavesByLevel.Add(level, leaves);
                }
                for (int start = 0; start < members.Count; start += MaximumLeafClusters)
                {
                    int count = Math.Min(MaximumLeafClusters, members.Count - start);
                    leaves.Add(items.Count);
                    items.Add(MakeLeaf(clusters, members, start, count, clusterList));
                }
            }
        }

        private static Item MakeLeaf(VgCluster[] clusters, List<int> members, int start, int count, List<int> clusterList)
        {
            var leaf = new Item
            {
                ClusterStart = clusterList.Count,
                ClusterCount = count,
                MinLodError = float.MaxValue,
                MaxParentError = 0f
            };
            var bounds = new Vector4[count];
            var lodBounds = new Vector4[count];
            var parentBounds = new Vector4[count];
            for (int index = 0; index < count; index++)
            {
                int cluster = members[start + index];
                VgCluster record = clusters[cluster];
                clusterList.Add(cluster);
                bounds[index] = record.Sphere;
                lodBounds[index] = record.LodSphere;
                parentBounds[index] = record.ParentSphere;
                leaf.MinLodError = Mathf.Min(leaf.MinLodError, record.LodError);
                leaf.MaxParentError = Mathf.Max(leaf.MaxParentError, record.ParentError);
            }
            leaf.Bounds = MergeSpheres(bounds);
            leaf.LodBounds = MergeSpheres(lodBounds);
            leaf.ParentBounds = MergeSpheres(parentBounds);
            leaf.Box = SphereBox(leaf.Bounds);
            return leaf;
        }

        // A complete tree of Fanout children with at most one partly filled level (Unreal BuildHierarchyTopDown).
        private static int BuildTopDown(List<Item> items, int[] indices, int start, int count, bool sort)
        {
            if (count == 1) return indices[start];

            var node = new Item { Children = new List<int>(Fanout) };
            items.Add(node);
            int nodeIndex = items.Count - 1;
            if (count <= Fanout)
            {
                for (int index = 0; index < count; index++)
                {
                    node.Children.Add(indices[start + index]);
                }
                return nodeIndex;
            }

            int topSize = Fanout;
            while (topSize * Fanout <= count)
            {
                topSize *= Fanout;
            }
            int smallSize = topSize / Fanout;
            int maximumExcess = topSize - smallSize;
            var childSizes = new int[Fanout];
            int excess = count - topSize;
            for (int index = Fanout - 1; index >= 0; index--)
            {
                int childExcess = Math.Min(excess, maximumExcess);
                childSizes[index] = smallSize + childExcess;
                excess -= childExcess;
            }
            if (sort)
            {
                SortForSplit(items, indices, start, childSizes);
            }
            int offset = start;
            for (int index = 0; index < Fanout; index++)
            {
                node.Children.Add(BuildTopDown(items, indices, offset, childSizes[index], sort));
                offset += childSizes[index];
            }
            return nodeIndex;
        }

        // Two binary splits (Fanout = 4): each on the axis with the smallest summed box area (Unreal BVH_SortNodes).
        private static void SortForSplit(List<Item> items, int[] indices, int start, int[] childSizes)
        {
            for (int level = 0; level < 2; level++)
            {
                int buckets = 1 << level;
                int childrenPerBucket = Fanout >> level;
                int half = childrenPerBucket >> 1;
                int bucketStart = start;
                for (int bucket = 0; bucket < buckets; bucket++)
                {
                    int firstChild = childrenPerBucket * bucket;
                    int size0 = 0;
                    int size1 = 0;
                    for (int index = 0; index < half; index++)
                    {
                        size0 += childSizes[firstChild + index];
                        size1 += childSizes[firstChild + index + half];
                    }
                    float bestCost = float.MaxValue;
                    int bestAxis = 0;
                    for (int axis = 0; axis < 3; axis++)
                    {
                        SortByAxis(items, indices, bucketStart, size0 + size1, axis);
                        float cost = BoxArea(items, indices, bucketStart, size0) +
                            BoxArea(items, indices, bucketStart + size0, size1);
                        if (cost < bestCost)
                        {
                            bestCost = cost;
                            bestAxis = axis;
                        }
                    }
                    if (bestAxis != 2)
                    {
                        SortByAxis(items, indices, bucketStart, size0 + size1, bestAxis);
                    }
                    bucketStart += size0 + size1;
                }
            }
        }

        private static void SortByAxis(List<Item> items, int[] indices, int start, int count, int axis)
        {
            Array.Sort(indices, start, count, Comparer<int>.Create((a, b) =>
                items[a].Box.center[axis].CompareTo(items[b].Box.center[axis])));
        }

        private static float BoxArea(List<Item> items, int[] indices, int start, int count)
        {
            if (count == 0) return 0f;

            Bounds box = items[indices[start]].Box;
            for (int index = 1; index < count; index++)
            {
                box.Encapsulate(items[indices[start + index]].Box);
            }
            Vector3 size = box.size;
            return 2f * (size.x * size.y + size.y * size.z + size.z * size.x);
        }

        // The root over the level roots: the last three levels (the coarsest) as direct children, the rest below (Unreal
        // BuildHierarchyLODRoots).
        private static int BuildLodRoots(List<Item> items, int[] indices, int start, int count, int chainLevels)
        {
            if (count == 1) return indices[start];

            if (count <= Fanout)
            {
                var root = new Item { Children = new List<int>(Fanout) };
                for (int index = 0; index < count; index++)
                {
                    root.Children.Add(indices[start + index]);
                }
                items.Add(root);
                return items.Count - 1;
            }
            if (chainLevels == 0) return BuildTopDown(items, indices, start, count, false);

            var node = new Item { Children = new List<int>(Fanout) };
            for (int index = count - (Fanout - 1); index < count; index++)
            {
                node.Children.Add(indices[start + index]);
            }
            items.Add(node);
            int nodeIndex = items.Count - 1;
            node.Children.Add(BuildLodRoots(items, indices, start, count - (Fanout - 1), chainLevels - 1));
            return nodeIndex;
        }

        // Sets the conservative values of the nodes from their children, bottom up.
        private static void Aggregate(List<Item> items, int index)
        {
            Item item = items[index];
            if (item.IsLeaf) return;

            int count = item.Children.Count;
            var bounds = new Vector4[count];
            var lodBounds = new Vector4[count];
            var parentBounds = new Vector4[count];
            item.MinLodError = float.MaxValue;
            item.MaxParentError = 0f;
            for (int child = 0; child < count; child++)
            {
                Aggregate(items, item.Children[child]);
                Item childItem = items[item.Children[child]];
                bounds[child] = childItem.Bounds;
                lodBounds[child] = childItem.LodBounds;
                parentBounds[child] = childItem.ParentBounds;
                item.MinLodError = Mathf.Min(item.MinLodError, childItem.MinLodError);
                item.MaxParentError = Mathf.Max(item.MaxParentError, childItem.MaxParentError);
            }
            item.Bounds = MergeSpheres(bounds);
            item.LodBounds = MergeSpheres(lodBounds);
            item.ParentBounds = MergeSpheres(parentBounds);
            item.Box = SphereBox(item.Bounds);
        }

        // Numbers the nodes breadth first from the root (node 0) and writes their children.
        private static VgClusterHierarchy Flatten(List<Item> items, int top, int[] clusters)
        {
            var nodes = new List<int> { top };
            var nodeIndex = new Dictionary<int, int> { { top, 0 } };
            var depth = new List<int> { 1 };
            for (int cursor = 0; cursor < nodes.Count; cursor++)
            {
                foreach (int child in items[nodes[cursor]].Children)
                {
                    if (items[child].IsLeaf) continue;

                    nodeIndex.Add(child, nodes.Count);
                    nodes.Add(child);
                    depth.Add(depth[cursor] + 1);
                }
            }

            var hierarchy = new VgClusterHierarchy
            {
                Children = new Child[nodes.Count * Fanout],
                ChildCounts = new int[nodes.Count],
                Clusters = clusters,
                Depth = depth[depth.Count - 1]
            };
            for (int node = 0; node < nodes.Count; node++)
            {
                List<int> children = items[nodes[node]].Children;
                hierarchy.ChildCounts[node] = children.Count;
                for (int index = 0; index < children.Count; index++)
                {
                    Item child = items[children[index]];
                    hierarchy.Children[node * Fanout + index] = new Child
                    {
                        Bounds = child.Bounds,
                        LodBounds = child.LodBounds,
                        ParentBounds = child.ParentBounds,
                        MinLodError = child.MinLodError,
                        MaxParentError = child.MaxParentError,
                        Node = child.IsLeaf ? -1 : nodeIndex[children[index]],
                        ClusterStart = child.ClusterStart,
                        ClusterCount = child.ClusterCount
                    };
                }
            }
            return hierarchy;
        }

        // A sphere that holds all spheres: the center of their box, the radius to the farthest sphere surface. The radius
        // grows by a small share so that float rounding cannot leave a sphere outside (the tests must stay conservative).
        private static Vector4 MergeSpheres(Vector4[] spheres)
        {
            Bounds box = SphereBox(spheres[0]);
            for (int index = 1; index < spheres.Length; index++)
            {
                box.Encapsulate(SphereBox(spheres[index]));
            }
            Vector3 center = box.center;
            float radius = 0f;
            foreach (Vector4 sphere in spheres)
            {
                radius = Mathf.Max(radius, Vector3.Distance(center, sphere) + sphere.w);
            }
            radius = radius * 1.0001f + 1e-6f;
            return new Vector4(center.x, center.y, center.z, radius);
        }

        private static Bounds SphereBox(Vector4 sphere)
        {
            return new Bounds(sphere, Vector3.one * (2f * sphere.w));
        }
        #endregion
    }
}
