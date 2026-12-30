using System;
using System.Collections.Generic;
using UnityEngine;

namespace LoogaSoft.VirtualGeometry
{
    /// <summary>
    /// The streaming pages of the cluster payload of a mesh, as Unreal Nanite pages. A page holds the positions, the
    /// attributes and the triangle (or voxel) words of whole cluster groups. The cluster records, the attribute ranges,
    /// the card records and the hierarchy stay resident; only the page payload streams.
    /// </summary>
    /// <remarks>
    /// <para>
    /// The layout comes from existing <see cref="VgMeshData"/> (a stored build loads without a rebuild). A group is the
    /// clusters of one level with the same parent error and parent sphere (<see cref="VgCluster.ParentSphere"/>); the
    /// GPU copy of a cluster keeps this data. The groups go into pages from coarse to fine: the root clusters
    /// first, then each level from the coarsest, with the groups of a level in the Morton order of their parent sphere
    /// centers, so a page holds the groups of one area at one detail.
    /// </para>
    /// <para>
    /// The first <see cref="RootPageCount"/> pages are root pages (at most <see cref="RootPageWords"/> words each, as
    /// the 32 KB Nanite root pages; the root clusters always go into them). The other pages hold at most
    /// <see cref="PageWords"/> words (128 KB, as Nanite). The clusters fill each page in order, so a group can span
    /// pages at cluster boundaries (Nanite group parts); it draws only when all its pages are resident. A page depends
    /// on the pages of the clusters that were made from its groups (<see cref="VgPage.Dependencies"/>): they are
    /// coarser, and a frame that misses a page draws them in its place, so they install first.
    /// </para>
    /// <para>
    /// The words of a page: the position words of its clusters, then their attribute words, then their triangle words,
    /// each stream followed by <see cref="StreamPadWords"/> zero words (the GPU reads 4-word windows, so a read at the
    /// last bits of a stream stays in the page). A cluster keeps its word ranges unchanged, at new offsets
    /// (<see cref="PositionOffsets"/> and the others, from the page start).
    /// </para>
    /// </remarks>
    public sealed class VgPageLayout
    {
        /// <summary>The largest words of a streaming page (128 KB, Unreal NANITE_STREAMING_PAGE_GPU_SIZE).</summary>
        public const int PageWords = 32768;

        /// <summary>The largest words of a root page (32 KB, Unreal NANITE_ROOT_PAGE_GPU_SIZE).</summary>
        public const int RootPageWords = 8192;

        /// <summary>The zero words after each stream of a page.</summary>
        public const int StreamPadWords = 3;

        private VgPageLayout()
        {
        }

        /// <summary>The pages, root pages first.</summary>
        public VgPage[] Pages { get; private set; }

        /// <summary>The number of root pages (the first pages).</summary>
        public int RootPageCount { get; private set; }

        /// <summary>
        /// A hash of the pages, their clusters and their words. Equal layouts have equal signatures: a player checks
        /// the layout it rebuilds against the build (<see cref="VgPagedPayload"/>).
        /// </summary>
        public uint Signature { get; private set; }

        /// <summary>The number of cluster groups.</summary>
        public int GroupCount { get; private set; }

        /// <summary>The group of each cluster.</summary>
        public int[] ClusterGroups { get; private set; }

        /// <summary>
        /// The group that each cluster was made from (its children: the group of the next finer level whose parent error
        /// and parent sphere are the error and sphere of the cluster), or -1 (level 0, or no such group).
        /// </summary>
        public int[] ClusterChildGroups { get; private set; }

        /// <summary>The pages of each group, in order (a group spans pages at cluster boundaries).</summary>
        public int[][] GroupPages { get; private set; }

        /// <summary>True for the group of the root clusters.</summary>
        public bool[] RootGroups { get; private set; }

        /// <summary>The page of each cluster.</summary>
        public int[] ClusterPages { get; private set; }

        /// <summary>The first position word of each cluster from the start of its page (0 without positions).</summary>
        public int[] PositionOffsets { get; private set; }

        /// <summary>The first attribute word of each cluster from the start of its page.</summary>
        public int[] AttributeOffsets { get; private set; }

        /// <summary>The first triangle (or voxel) word of each cluster from the start of its page.</summary>
        public int[] TriangleOffsets { get; private set; }

        /// <summary>The words of all pages.</summary>
        public long PageWordTotal
        {
            get
            {
                long words = 0;
                foreach (VgPage page in Pages) words += page.Words;
                return words;
            }
        }

        /// <summary>The words of the root pages.</summary>
        public long RootWordTotal
        {
            get
            {
                long words = 0;
                for (int page = 0; page < RootPageCount; page++) words += Pages[page].Words;
                return words;
            }
        }

        /// <summary>
        /// The words that stay resident outside the pages: the cluster records and the attribute ranges. The card
        /// records and the hierarchy, which the scene adds, are also resident and not included.
        /// </summary>
        public static long ResidentWords(VgMeshData data)
        {
            return (long)data.Clusters.Length * (VgCluster.Stride / 4) + data.AttributeRanges.Length;
        }

        /// <summary>The position words of a cluster (0 for a voxel cluster and a card reference).</summary>
        public static int PositionWords(in VgCluster cluster)
        {
            if (cluster.IsBrick || cluster.IsCardReference) return 0;
            return Words((long)cluster.VertexCount *
                (cluster.PositionBitsX + cluster.PositionBitsY + cluster.PositionBitsZ));
        }

        /// <summary>The attribute words of a cluster (0 for a card reference).</summary>
        public static int AttributeWords(in VgCluster cluster)
        {
            return cluster.IsCardReference ? 0 : Words((long)cluster.VertexCount * cluster.AttributeBits);
        }

        /// <summary>The triangle words of a cluster: the brick headers and voxel words of a voxel cluster.</summary>
        public static int TriangleWords(in VgCluster cluster)
        {
            if (cluster.IsCardReference) return 0;
            if (cluster.IsBrick) return cluster.BrickCount * VgMeshData.BrickHeaderWords + (int)cluster.VertexCount;
            return Words((long)cluster.TriangleCount * (3 * cluster.IndexBits + cluster.MaterialBits));
        }

        /// <summary>The payload words of a cluster in a page.</summary>
        public static int PayloadWords(in VgCluster cluster)
        {
            return PositionWords(cluster) + AttributeWords(cluster) + TriangleWords(cluster);
        }

        /// <summary>Builds the pages of a mesh.</summary>
        public static VgPageLayout Build(VgMeshData data)
        {
            if (data == null) throw new ArgumentNullException(nameof(data));
            VgCluster[] clusters = data.Clusters;
            var layout = new VgPageLayout
            {
                ClusterGroups = new int[clusters.Length],
                ClusterChildGroups = new int[clusters.Length],
                ClusterPages = new int[clusters.Length],
                PositionOffsets = new int[clusters.Length],
                AttributeOffsets = new int[clusters.Length],
                TriangleOffsets = new int[clusters.Length]
            };
            List<Group> groups = FindGroups(data, layout.ClusterGroups);
            layout.GroupCount = groups.Count;
            SortGroups(data, groups);
            var pages = new List<PageBuilder>();
            // The root clusters always go into root pages, then more groups while the root pages have room.
            int next = 0;
            while (next < groups.Count && groups[next].Root)
            {
                Place(groups[next++], pages, RootPageWords, clusters);
            }
            while (next < groups.Count && pages.Count > 0 && pages[^1].Words + groups[next].Words <= RootPageWords)
            {
                Place(groups[next++], pages, RootPageWords, clusters);
            }
            layout.RootPageCount = pages.Count;
            bool newPage = true;
            for (; next < groups.Count; next++)
            {
                // The stream pads go into the page too, so a streaming page fits one pool slot of PageWords.
                Place(groups[next], pages, PageWords - 3 * StreamPadWords, clusters, newPage);
                newPage = false;
            }
            layout.Finish(data, pages, groups);
            return layout;
        }

        /// <summary>
        /// The words of a page: the position, attribute and triangle words of its clusters, each stream followed by
        /// <see cref="StreamPadWords"/> zero words.
        /// </summary>
        public uint[] WritePage(VgMeshData data, int page)
        {
            var words = new uint[Pages[page].Words];
            WritePage(data, page, words);
            return words;
        }

        /// <summary>
        /// Writes the words of a page into the first <see cref="VgPage.Words"/> words of target (no allocation, for the
        /// page installs of geometry streaming).
        /// </summary>
        public void WritePage(VgMeshData data, int page, uint[] target)
        {
            VgPage source = Pages[page];
            if (target.Length < source.Words) throw new ArgumentException("The target is smaller than the page.");
            // Paged player data holds only its resident pages: the other pages come from the page file.
            if (data.Paged != null)
            {
                data.Paged.CopyResidentPage(this, page, target);
                return;
            }
            Array.Clear(target, 0, source.Words);
            foreach (int index in source.Clusters)
            {
                VgCluster cluster = data.Clusters[index];
                Copy(data.Positions, cluster.PositionStart, PositionWords(cluster), target, PositionOffsets[index]);
                Copy(data.Attributes, cluster.AttributeStart, AttributeWords(cluster), target, AttributeOffsets[index]);
                Copy(data.Triangles, cluster.TriangleStart, TriangleWords(cluster), target, TriangleOffsets[index]);
            }
        }

        // The start of an empty range can be no word index: a voxel cluster keeps its voxel edge in its position start.
        private static void Copy(VgWords source, long start, int count, uint[] target, int offset)
        {
            if (count > 0) source.AsSpan(start, count).CopyTo(target.AsSpan(offset));
        }

        #region Build
        private sealed class Group
        {
            public readonly List<int> Clusters = new();
            // The index of the group in ClusterGroups (FindGroups order; SortGroups reorders the list).
            public int Index;
            public int Level;
            public float ParentError;
            public Vector4 ParentSphere;
            public bool Root;
            public int Words;
            public ulong Order;
            // The pages of the group, in order.
            public readonly List<int> Pages = new();
        }

        private sealed class PageBuilder
        {
            public readonly List<int> Clusters = new();
            public int Words;
            public int Capacity;
        }

        private readonly struct GroupKey : IEquatable<GroupKey>
        {
            private readonly int _level;
            private readonly int _error;
            private readonly int _x;
            private readonly int _y;
            private readonly int _z;
            private readonly int _w;

            public GroupKey(int level, float error, Vector4 sphere)
            {
                _level = level;
                _error = BitConverter.SingleToInt32Bits(error);
                _x = BitConverter.SingleToInt32Bits(sphere.x);
                _y = BitConverter.SingleToInt32Bits(sphere.y);
                _z = BitConverter.SingleToInt32Bits(sphere.z);
                _w = BitConverter.SingleToInt32Bits(sphere.w);
            }

            public bool Equals(GroupKey other)
            {
                return _level == other._level && _error == other._error && _x == other._x && _y == other._y &&
                    _z == other._z && _w == other._w;
            }

            public override bool Equals(object value) => value is GroupKey other && Equals(other);

            public override int GetHashCode() => HashCode.Combine(_level, _error, _x, _y, _z, _w);
        }

        // The groups in the order of their first cluster. All root clusters form one group.
        private static List<Group> FindGroups(VgMeshData data, int[] clusterGroups)
        {
            var groups = new List<Group>();
            var byKey = new Dictionary<GroupKey, int>();
            int rootGroup = -1;
            for (int index = 0; index < data.Clusters.Length; index++)
            {
                VgCluster cluster = data.Clusters[index];
                bool root = cluster.ParentError >= VgCluster.RootParentError;
                int group;
                if (root)
                {
                    if (rootGroup < 0)
                    {
                        rootGroup = groups.Count;
                        groups.Add(new Group { Index = rootGroup, Root = true, Level = cluster.LevelIndex });
                    }
                    group = rootGroup;
                }
                else
                {
                    var key = new GroupKey(cluster.LevelIndex, cluster.ParentError, cluster.ParentSphere);
                    if (!byKey.TryGetValue(key, out group))
                    {
                        group = groups.Count;
                        byKey.Add(key, group);
                        groups.Add(new Group
                        {
                            Index = group, Level = cluster.LevelIndex, ParentError = cluster.ParentError,
                            ParentSphere = cluster.ParentSphere
                        });
                    }
                }
                groups[group].Clusters.Add(index);
                groups[group].Words += PayloadWords(cluster);
                clusterGroups[index] = group;
            }
            return groups;
        }

        // The root group first, then the levels from the coarsest; in a level, the Morton order of the parent sphere
        // centers in the mesh bounds (10 bits on each axis).
        private static void SortGroups(VgMeshData data, List<Group> groups)
        {
            Bounds bounds = data.Bounds;
            Vector3 size = Vector3.Max(bounds.size, Vector3.one * 1e-6f);
            foreach (Group group in groups)
            {
                Vector3 local = group.ParentSphere - (Vector4)bounds.min;
                uint x = Quantize(local.x / size.x);
                uint y = Quantize(local.y / size.y);
                uint z = Quantize(local.z / size.z);
                group.Order = Spread(x) | Spread(y) << 1 | Spread(z) << 2;
            }
            groups.Sort((a, b) =>
            {
                if (a.Root != b.Root) return a.Root ? -1 : 1;
                if (a.Level != b.Level) return b.Level.CompareTo(a.Level);
                return a.Order.CompareTo(b.Order);
            });
        }

        // Puts the clusters of a group into the last page and goes on in a new page at the first cluster that does not
        // fit, as Nanite fills its pages with group parts: a group spans pages at cluster boundaries. (A layout that
        // started each group that did not fit in a new page filled the streaming pages of Kubera World to 74 %.)
        private static void Place(Group group, List<PageBuilder> pages, int capacity, VgCluster[] clusters,
            bool newPage = false)
        {
            if (newPage || pages.Count == 0 || pages[^1].Capacity != capacity)
            {
                pages.Add(new PageBuilder { Capacity = capacity });
            }
            foreach (int index in group.Clusters)
            {
                int words = PayloadWords(clusters[index]);
                PageBuilder page = pages[^1];
                // The root group stays together: the root pages grow past their capacity when the roots need it.
                if (!group.Root && page.Clusters.Count > 0 && page.Words + words > capacity)
                {
                    page = new PageBuilder { Capacity = capacity };
                    pages.Add(page);
                }
                page.Clusters.Add(index);
                page.Words += words;
                if (group.Pages.Count == 0 || group.Pages[^1] != pages.Count - 1) group.Pages.Add(pages.Count - 1);
            }
        }

        // The offsets of the clusters in their pages and the page dependencies.
        private void Finish(VgMeshData data, List<PageBuilder> builders, List<Group> groups)
        {
            VgCluster[] clusters = data.Clusters;
            Pages = new VgPage[builders.Count];
            for (int page = 0; page < builders.Count; page++)
            {
                List<int> members = builders[page].Clusters;
                int cursor = 0;
                foreach (int index in members)
                {
                    PositionOffsets[index] = cursor;
                    cursor += PositionWords(clusters[index]);
                    ClusterPages[index] = page;
                }
                cursor += StreamPadWords;
                foreach (int index in members)
                {
                    AttributeOffsets[index] = cursor;
                    cursor += AttributeWords(clusters[index]);
                }
                cursor += StreamPadWords;
                foreach (int index in members)
                {
                    TriangleOffsets[index] = cursor;
                    cursor += TriangleWords(clusters[index]);
                }
                cursor += StreamPadWords;
                Pages[page] = new VgPage(members.ToArray(), cursor, page < RootPageCount);
            }

            // The groups by their index in ClusterGroups.
            var byIndex = new Group[groups.Count];
            foreach (Group group in groups) byIndex[group.Index] = group;
            GroupPages = new int[byIndex.Length][];
            RootGroups = new bool[byIndex.Length];
            for (int group = 0; group < byIndex.Length; group++)
            {
                GroupPages[group] = byIndex[group].Pages.ToArray();
                RootGroups[group] = byIndex[group].Root;
            }

            // The clusters made from a group have its parent error and parent sphere as their own error and sphere.
            var madeFrom = new Dictionary<GroupKey, int>();
            for (int group = 0; group < byIndex.Length; group++)
            {
                if (byIndex[group].Root) continue;
                madeFrom[new GroupKey(byIndex[group].Level + 1, byIndex[group].ParentError,
                    byIndex[group].ParentSphere)] = group;
            }
            var dependencies = new HashSet<int>[Pages.Length];
            for (int index = 0; index < clusters.Length; index++)
            {
                VgCluster cluster = clusters[index];
                ClusterChildGroups[index] = -1;
                if (cluster.LevelIndex == 0 ||
                    !madeFrom.TryGetValue(new GroupKey(cluster.LevelIndex, cluster.LodError, cluster.LodSphere),
                        out int source))
                    continue;
                ClusterChildGroups[index] = source;
                foreach (int page in byIndex[source].Pages)
                {
                    if (page == ClusterPages[index]) continue;
                    (dependencies[page] ??= new HashSet<int>()).Add(ClusterPages[index]);
                }
            }
            for (int page = 0; page < Pages.Length; page++)
            {
                if (dependencies[page] == null) continue;
                var list = new int[dependencies[page].Count];
                dependencies[page].CopyTo(list);
                Array.Sort(list);
                Pages[page].Dependencies = list;
            }
            Signature = ComputeSignature();
        }

        // FNV-1a over the root count, the group count, and the words and clusters of each page.
        private uint ComputeSignature()
        {
            uint hash = 2166136261u;
            Mix(ref hash, Pages.Length);
            Mix(ref hash, RootPageCount);
            Mix(ref hash, GroupCount);
            foreach (VgPage page in Pages)
            {
                Mix(ref hash, page.Words);
                Mix(ref hash, page.Clusters.Length);
                foreach (int cluster in page.Clusters) Mix(ref hash, cluster);
            }
            return hash;
        }

        private static void Mix(ref uint hash, int value)
        {
            for (int shift = 0; shift < 32; shift += 8)
            {
                hash = (hash ^ (uint)(value >> shift & 255)) * 16777619u;
            }
        }

        private static uint Quantize(float value)
        {
            return (uint)Mathf.Clamp(Mathf.FloorToInt(value * 1024f), 0, 1023);
        }

        // The bits of a 10-bit value at every third bit.
        private static ulong Spread(uint value)
        {
            ulong x = value & 1023u;
            x = (x | x << 16) & 0x030000FFul;
            x = (x | x << 8) & 0x0300F00Ful;
            x = (x | x << 4) & 0x030C30C3ul;
            x = (x | x << 2) & 0x09249249ul;
            return x;
        }

        private static int Words(long bits)
        {
            return (int)((bits + 31) / 32);
        }
        #endregion
    }

    /// <summary>One streaming page of a <see cref="VgPageLayout"/>.</summary>
    public struct VgPage
    {
        /// <summary>Creates a page.</summary>
        public VgPage(int[] clusters, int words, bool root)
        {
            Clusters = clusters;
            Words = words;
            Root = root;
            Dependencies = Array.Empty<int>();
        }

        /// <summary>The clusters of the page, in their order in the page.</summary>
        public int[] Clusters;

        /// <summary>The words of the page, with the stream pads.</summary>
        public int Words;

        /// <summary>True for a root page: always resident.</summary>
        public bool Root;

        /// <summary>The pages that must be resident before this page draws (coarser clusters made from it).</summary>
        public int[] Dependencies;
    }
}
