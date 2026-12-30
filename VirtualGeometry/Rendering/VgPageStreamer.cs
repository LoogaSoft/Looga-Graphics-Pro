using System;
using System.Collections.Generic;

namespace LoogaSoft.VirtualGeometry
{
    /// <summary>
    /// The CPU side of virtual geometry streaming, as the Unreal Nanite streaming manager. It keeps the residency of the
    /// pages of each streamed mesh in a fixed range of pool slots (<see cref="VgPageLayout.PageWords"/> words each). It
    /// installs the requested cluster groups by priority, parents first, and evicts the least recently used pages.
    /// </summary>
    /// <remarks>
    /// <para>
    /// A cluster group is complete when all its pages are installed. It is resident when it is complete and its parent
    /// groups (the groups of the clusters made from it) are resident. A page can hold parts of several groups, so an
    /// install can complete a group whose parents are missing: that group stays not resident until they install (as the
    /// Unreal page dependencies). A page that holds a resident group with resident child groups is never evicted. Root
    /// pages are always resident in their own pool ranges.
    /// </para>
    /// <para>
    /// The state word of each cluster (LoogaVgData.hlsl VG_STATE_*): bit 0 resident, bit 1 streaming leaf (the group
    /// that the cluster was made from is not resident), bits 8 to 31 the slot + 1 of its page. A streaming leaf draws
    /// above the error limit, so the cut draws a coarser resident level in place of missing data and never a hole. A
    /// hierarchy leaf with a streaming leaf cluster gets the sign bit of its smallest LOD error, so the hierarchy
    /// traversal does not cull it by that error (Unreal sets the same bit with a leaf counter).
    /// </para>
    /// <para>
    /// The streamer makes no GPU calls. It sends its page writes and its 16-byte row writes (cluster record starts, state
    /// rows, hierarchy rows) to an <see cref="ISink"/>. Each row goes at most once to the sink in one update.
    /// </para>
    /// <para>
    /// A page can load asynchronously (a player page file): <see cref="ISink.BeginPage"/> then returns false, and the
    /// page holds its slot as a loading page until <see cref="PageLoaded"/> or <see cref="PageFailed"/>. A loading page
    /// counts as missing, cannot leave, and is not in the use readbacks (as the Unreal pending pages).
    /// </para>
    /// </remarks>
    internal sealed class VgPageStreamer
    {
        internal const uint ResidentBit = 1u;
        internal const uint StreamingLeafBit = 2u;
        internal const int SlotShift = 8;
        // The category bit of a GPU request for the group of the cluster itself (LoogaVgCull.compute VG_REQUEST_OWN_GROUP).
        internal const int OwnGroupRequest = 2;
        // The slot of a page that is not resident, and of a root page (resident in its own pool range).
        internal const int NoSlot = -1;
        internal const int RootSlot = -2;
        private const int ClusterWords = 32;
        private const int RowWords = 4;
        // Row 6 of a cluster record: position start, attribute start, vertex count, triangle start.
        private const int StartRow = 6;
        private const int HierarchyChildWords = 16;
        private const uint SignBit = 0x80000000u;

        /// <summary>The receiver of the GPU writes of the streamer.</summary>
        internal interface ISink
        {
            /// <summary>
            /// Starts the write of the words of a page of a mesh into a slot. True when the words are written now. False
            /// when they load: then the sink calls <see cref="PageLoaded"/> or <see cref="PageFailed"/> with the slot
            /// and the load id later.
            /// </summary>
            bool BeginPage(int slot, int loadId, Mesh mesh, int page);

            /// <summary><see cref="BeginPage"/> stopped with an error. Called once for a mesh.</summary>
            void PageBroken(Mesh mesh, Exception exception);

            /// <summary>Writes one 16-byte row of the mesh pool.</summary>
            void WriteRow(int row, uint x, uint y, uint z, uint w);
        }

        /// <summary>The streaming state of one mesh.</summary>
        internal sealed class Mesh
        {
            public VgMeshData Data;
            public VgPageLayout Layout;
            // The page file of paged player data (VgPagedPayload) and the byte offset of each page in it (-1: resident).
            public string FilePath;
            public long[] FileOffsets;
            // The state base of the mesh + 1 (mesh table word 31): the GPU requests name the mesh with it.
            public int Key;
            public int RecordStart;
            public int StateStart;
            public int[] PageSlots;
            public uint[] States;
            public int[] GroupMissing;
            public bool[] GroupResident;
            public int[] GroupResidentChildren;
            // The child groups of each group (the groups that its clusters were made from), each once.
            public int[][] GroupChildren;
            public int[][] GroupClusters;
            public int[][] GroupParents;
            // The clusters made from each group (they draw in its place while it is missing).
            public int[][] GroupMadeClusters;
            public int[][] PageGroups;
            public int[] ClusterLeaf;
            public int[] LeafRows;
            public uint[] LeafWords;
            public int[] LeafCounters;
            public float[] GroupPriority;
            // The highest priority category of the requests of each group (1 camera, 0 shadow view).
            public int[] GroupCategory;
            public int[] GroupRequestStamp;
            public int[] GroupVisitStamp;
            public int[] PagePinStamp;
            public bool[] DirtyStateRows;
            public bool[] DirtyLeaves;
            public readonly List<int> DirtyStates = new();
            public readonly List<int> DirtyLeafList = new();
            public bool Dirty;
            public bool Removed;
            // A page could not install: the mesh keeps the pages it has and asks for no others.
            public bool Broken;
        }

        private readonly int[] _slotPages;
        private readonly Mesh[] _slotMeshes;
        private readonly int[] _slotLastUsed;
        private readonly int[] _slotInstalled;
        // A loading slot waits for its page words; the load id changes with each install into the slot.
        private readonly bool[] _slotLoading;
        private readonly int[] _slotLoadIds;
        private readonly Stack<int> _freeSlots = new();
        private readonly Dictionary<int, Mesh> _meshes = new();
        private readonly List<(Mesh Mesh, int Group)> _requested = new();
        private readonly List<int> _closure = new();
        private readonly List<Mesh> _dirtyMeshes = new();
        private readonly List<int> _evictionOrder = new();
        private readonly int[] _usedInReadback;
        private int _requestStamp = 1;
        private int _updateStamp = 1;
        private int _newestReadback;
        private int _evictionCursor;
        private bool _evictionReady;

        /// <summary>Creates a streamer for slotCount pool slots from the pool word slotBase.</summary>
        public VgPageStreamer(int slotCount, int slotBase)
        {
            if (slotCount <= 0) throw new ArgumentOutOfRangeException(nameof(slotCount));
            SlotCount = slotCount;
            SlotBase = slotBase;
            _slotPages = new int[slotCount];
            _slotMeshes = new Mesh[slotCount];
            _slotLastUsed = new int[slotCount];
            _slotLoading = new bool[slotCount];
            _slotLoadIds = new int[slotCount];
            _slotInstalled = new int[slotCount];
            _usedInReadback = new int[slotCount];
            for (int slot = slotCount - 1; slot >= 0; slot--)
            {
                _freeSlots.Push(slot);
            }
        }

        /// <summary>The number of pool slots.</summary>
        public int SlotCount { get; }

        /// <summary>
        /// A page that a view drew from in the last this many readbacks never leaves (default 32, about half a second).
        /// Each render context reads back only its own views, so a page of the Scene view can be missing from the newest
        /// readback of the Game view: without this window the views evicted each other's pages and the detail flickered.
        /// </summary>
        public int ProtectedSteps { get; set; } = 32;

        /// <summary>
        /// Also protects every page that a view drew from in this readback step or later (0: not used). The scene sets it
        /// to the step of a fixed time ago, because every render context steps: with several views the step rate is high
        /// and <see cref="ProtectedSteps"/> alone covers too little time.
        /// </summary>
        public int ProtectedFromStep { get; set; }

        /// <summary>The pool word of slot 0. Slot s starts at SlotBase + s * <see cref="VgPageLayout.PageWords"/>.</summary>
        public int SlotBase { get; }

        /// <summary>The slots that hold a page.</summary>
        public int ResidentSlots => SlotCount - _freeSlots.Count;

        /// <summary>The number of streamed meshes.</summary>
        public int MeshCount => _meshes.Count;

        /// <summary>The pages that the last update installed (and the loaded pages that finished since then).</summary>
        public int LastInstalls { get; private set; }

        /// <summary>The pages that the last update started to load.</summary>
        public int LastLoads { get; private set; }

        /// <summary>The pages that load now (their slots are taken).</summary>
        public int LoadingPages { get; private set; }

        /// <summary>All page loads that failed since the streamer started.</summary>
        public long TotalFailedLoads { get; private set; }

        /// <summary>The pages that the last update evicted.</summary>
        public int LastEvictions { get; private set; }

        /// <summary>The evictions that the last update refused (the page holds a group with resident child groups).</summary>
        public int LastRefusals { get; private set; }

        /// <summary>The requested groups that the last update saw (one for each group, at its highest priority).</summary>
        public int LastRequestedGroups { get; private set; }

        /// <summary>True when the last update stopped because no slot was free and no page could leave.</summary>
        public bool LastPoolFull { get; private set; }

        /// <summary>The slots with a used page in the newest readback (the pages that the views of a frame drew from).</summary>
        public int LastUsedSlots { get; private set; }

        /// <summary>
        /// The slots that the newest readback needs: the used slots and the slots of the parent groups under them (a
        /// resident group needs its parents). The working set of one frame; computed on request (O(resident pages)).
        /// </summary>
        public int NeededSlots()
        {
            _updateStamp++;
            int needed = 0;
            for (int slot = 0; slot < SlotCount; slot++)
            {
                Mesh mesh = _slotMeshes[slot];
                if (mesh == null || _usedInReadback[slot] != _newestReadback) continue;

                foreach (int group in mesh.PageGroups[_slotPages[slot]])
                {
                    needed += MarkNeeded(mesh, group);
                }
            }
            return needed;
        }

        // Marks the slots of a group and of its parent groups once (this stamp) and returns the newly marked slots.
        private int MarkNeeded(Mesh mesh, int group)
        {
            if (mesh.GroupVisitStamp[group] == _updateStamp) return 0;

            mesh.GroupVisitStamp[group] = _updateStamp;
            int marked = 0;
            foreach (int page in mesh.Layout.GroupPages[group])
            {
                if (mesh.PageSlots[page] < 0 || mesh.PagePinStamp[page] == _updateStamp) continue;

                mesh.PagePinStamp[page] = _updateStamp;
                marked++;
            }
            foreach (int parent in mesh.GroupParents[group])
            {
                marked += MarkNeeded(mesh, parent);
            }
            return marked;
        }

        /// <summary>All pages installed and evicted since the streamer started.</summary>
        public long TotalInstalls { get; private set; }

        /// <inheritdoc cref="TotalInstalls"/>
        public long TotalEvictions { get; private set; }

        /// <summary>The mesh of the page in a slot, or null.</summary>
        public Mesh SlotMesh(int slot) => _slotMeshes[slot];

        /// <summary>The page of the mesh in a slot.</summary>
        public int SlotPage(int slot) => _slotPages[slot];

        /// <summary>The pool word of the first word of a slot.</summary>
        public int SlotWord(int slot) => SlotBase + slot * VgPageLayout.PageWords;

        #region Meshes
        /// <summary>
        /// True when a mesh can stream: it is not an assembly, it has streaming pages, and each page fits a slot. Other
        /// meshes stay resident.
        /// </summary>
        public static bool CanStream(VgMeshData data, VgPageLayout layout)
        {
            if (data.Assembly != null || layout.Pages.Length <= layout.RootPageCount) return false;

            for (int page = layout.RootPageCount; page < layout.Pages.Length; page++)
            {
                if (layout.Pages[page].Words > VgPageLayout.PageWords) return false;
            }
            return true;
        }

        /// <summary>
        /// The pages that stay resident with the root pages: the root pages, and the pages of each group that no coarser
        /// cluster was made from. Such a group has no level to draw in its place (a few groups of some flat trees), so it
        /// never streams. Its finer groups stream.
        /// </summary>
        public static bool[] ResidentPages(VgPageLayout layout)
        {
            var resident = new bool[layout.Pages.Length];
            for (int page = 0; page < layout.RootPageCount; page++)
            {
                resident[page] = true;
            }
            var made = new bool[layout.GroupCount];
            foreach (int child in layout.ClusterChildGroups)
            {
                if (child >= 0) made[child] = true;
            }
            for (int group = 0; group < layout.GroupCount; group++)
            {
                if (made[group] || layout.RootGroups[group]) continue;

                foreach (int page in layout.GroupPages[group])
                {
                    resident[page] = true;
                }
            }
            return resident;
        }

        /// <summary>
        /// Adds a mesh with only its resident pages (<see cref="ResidentPages"/>) in place. recordStart, stateStart and
        /// hierarchyStart are pool words of its cluster records, its cluster states and its hierarchy (hierarchy null:
        /// none). The caller writes the initial words: <see cref="Mesh.States"/>, the hierarchy with
        /// <see cref="ApplyLeafSigns"/>, and the resident pages and their records.
        /// </summary>
        public Mesh Add(VgMeshData data, VgPageLayout layout, bool[] residentPages, VgClusterHierarchy hierarchy,
            int recordStart, int stateStart, int hierarchyStart)
        {
            int clusterCount = data.Clusters.Length;
            int groupCount = layout.GroupCount;
            var mesh = new Mesh
            {
                Data = data,
                Layout = layout,
                Key = stateStart + 1,
                RecordStart = recordStart,
                StateStart = stateStart,
                PageSlots = new int[layout.Pages.Length],
                States = new uint[clusterCount],
                GroupMissing = new int[groupCount],
                GroupResident = new bool[groupCount],
                GroupResidentChildren = new int[groupCount],
                GroupPriority = new float[groupCount],
                GroupCategory = new int[groupCount],
                GroupRequestStamp = new int[groupCount],
                GroupVisitStamp = new int[groupCount],
                PagePinStamp = new int[layout.Pages.Length],
                ClusterLeaf = new int[clusterCount],
                DirtyStateRows = new bool[(clusterCount + RowWords - 1) / RowWords]
            };
            mesh.GroupClusters = Invert(layout.ClusterGroups, groupCount);
            mesh.GroupMadeClusters = Invert(layout.ClusterChildGroups, groupCount);
            mesh.GroupParents = Parents(layout, mesh.GroupMadeClusters);
            mesh.GroupChildren = Children(layout, mesh.GroupClusters);
            mesh.PageGroups = PageGroups(layout);
            for (int page = 0; page < layout.Pages.Length; page++)
            {
                mesh.PageSlots[page] = residentPages[page] ? RootSlot : NoSlot;
            }
            for (int group = 0; group < groupCount; group++)
            {
                foreach (int page in layout.GroupPages[group])
                {
                    if (mesh.PageSlots[page] == NoSlot) mesh.GroupMissing[group]++;
                }
            }
            for (int group = 0; group < groupCount; group++)
            {
                if (mesh.GroupMissing[group] == 0) Promote(mesh, group, false);
            }
            for (int cluster = 0; cluster < clusterCount; cluster++)
            {
                int child = layout.ClusterChildGroups[cluster];
                bool leaf = child >= 0 && !mesh.GroupResident[child];
                mesh.States[cluster] = (mesh.GroupResident[layout.ClusterGroups[cluster]] ? ResidentBit : 0u) |
                    (leaf ? StreamingLeafBit : 0u);
            }
            AddHierarchy(mesh, hierarchy, hierarchyStart);
            _meshes.Add(mesh.Key, mesh);
            return mesh;
        }

        /// <summary>Removes a mesh and frees its slots. The mesh needs no GPU writes: its table entry leaves.</summary>
        public void Remove(Mesh mesh)
        {
            if (mesh == null || mesh.Removed) return;

            mesh.Removed = true;
            _meshes.Remove(mesh.Key);
            for (int page = 0; page < mesh.PageSlots.Length; page++)
            {
                int slot = mesh.PageSlots[page];
                if (slot < 0) continue;

                EndLoading(slot);
                _slotMeshes[slot] = null;
                _freeSlots.Push(slot);
            }
            _evictionReady = false;
        }

        /// <summary>The streamed mesh of a GPU request key (state base + 1), or false.</summary>
        public bool TryGetMesh(int key, out Mesh mesh)
        {
            return _meshes.TryGetValue(key, out mesh);
        }

        /// <summary>Sets the sign bit of the smallest LOD error of each hierarchy leaf that holds a streaming leaf.</summary>
        public static void ApplyLeafSigns(Mesh mesh, uint[] hierarchyWords, int hierarchyStart)
        {
            if (mesh.LeafRows == null) return;

            for (int leaf = 0; leaf < mesh.LeafRows.Length; leaf++)
            {
                if (mesh.LeafCounters[leaf] == 0) continue;

                hierarchyWords[mesh.LeafRows[leaf] * RowWords - hierarchyStart] |= SignBit;
            }
        }

        // The hierarchy leaf of each cluster, the pool row of each leaf (row 3 of its child: smallest LOD error, largest
        // parent error, first leaf entry, cluster count) and the streaming leaves of each leaf.
        private static void AddHierarchy(Mesh mesh, VgClusterHierarchy hierarchy, int hierarchyStart)
        {
            Array.Fill(mesh.ClusterLeaf, -1);
            if (hierarchy == null) return;

            var rows = new List<int>();
            var words = new List<uint>();
            for (int node = 0; node < hierarchy.NodeCount; node++)
            {
                for (int index = 0; index < hierarchy.ChildCounts[node]; index++)
                {
                    VgClusterHierarchy.Child child = hierarchy.Children[node * VgClusterHierarchy.Fanout + index];
                    if (!child.IsLeaf) continue;

                    int leaf = rows.Count;
                    int start = hierarchyStart + (node * VgClusterHierarchy.Fanout + index) * HierarchyChildWords;
                    rows.Add(start / RowWords + 3);
                    words.Add(FloatBits(child.MinLodError));
                    words.Add(FloatBits(child.MaxParentError));
                    words.Add((uint)child.ClusterStart);
                    words.Add((uint)child.ClusterCount);
                    for (int entry = 0; entry < child.ClusterCount; entry++)
                    {
                        mesh.ClusterLeaf[hierarchy.Clusters[child.ClusterStart + entry]] = leaf;
                    }
                }
            }
            mesh.LeafRows = rows.ToArray();
            mesh.LeafWords = words.ToArray();
            mesh.LeafCounters = new int[rows.Count];
            mesh.DirtyLeaves = new bool[rows.Count];
            for (int cluster = 0; cluster < mesh.States.Length; cluster++)
            {
                if ((mesh.States[cluster] & StreamingLeafBit) != 0u && mesh.ClusterLeaf[cluster] >= 0)
                {
                    mesh.LeafCounters[mesh.ClusterLeaf[cluster]]++;
                }
            }
        }

        // For each key value the indices with that value (negative values are left out).
        private static int[][] Invert(int[] values, int count)
        {
            var sizes = new int[count];
            foreach (int value in values)
            {
                if (value >= 0) sizes[value]++;
            }
            var lists = new int[count][];
            for (int key = 0; key < count; key++)
            {
                lists[key] = new int[sizes[key]];
                sizes[key] = 0;
            }
            for (int index = 0; index < values.Length; index++)
            {
                int value = values[index];
                if (value >= 0) lists[value][sizes[value]++] = index;
            }
            return lists;
        }

        // The parent groups of each group: the groups of the clusters made from it, each once.
        private static int[][] Parents(VgPageLayout layout, int[][] madeClusters)
        {
            var parents = new int[layout.GroupCount][];
            var seen = new int[layout.GroupCount];
            var list = new List<int>();
            for (int group = 0; group < layout.GroupCount; group++)
            {
                list.Clear();
                foreach (int cluster in madeClusters[group])
                {
                    int parent = layout.ClusterGroups[cluster];
                    if (seen[parent] == group + 1) continue;

                    seen[parent] = group + 1;
                    list.Add(parent);
                }
                parents[group] = list.ToArray();
            }
            return parents;
        }

        // The child groups of each group: the groups that its clusters were made from, each once.
        private static int[][] Children(VgPageLayout layout, int[][] groupClusters)
        {
            var children = new int[layout.GroupCount][];
            var seen = new int[layout.GroupCount];
            var list = new List<int>();
            for (int group = 0; group < layout.GroupCount; group++)
            {
                list.Clear();
                foreach (int cluster in groupClusters[group])
                {
                    int child = layout.ClusterChildGroups[cluster];
                    if (child < 0 || seen[child] == group + 1) continue;

                    seen[child] = group + 1;
                    list.Add(child);
                }
                children[group] = list.ToArray();
            }
            return children;
        }

        // The groups with clusters on each page, each once.
        private static int[][] PageGroups(VgPageLayout layout)
        {
            var lists = new List<int>[layout.Pages.Length];
            for (int group = 0; group < layout.GroupCount; group++)
            {
                foreach (int page in layout.GroupPages[group])
                {
                    (lists[page] ??= new List<int>()).Add(group);
                }
            }
            var groups = new int[lists.Length][];
            for (int page = 0; page < lists.Length; page++)
            {
                groups[page] = lists[page]?.ToArray() ?? Array.Empty<int>();
            }
            return groups;
        }
        #endregion

        #region Feedback
        /// <summary>
        /// Starts the use bits of a readback of the feedback of the frames up to update step. Then call
        /// <see cref="MarkUsed"/> for each used slot of the readback.
        /// </summary>
        public void BeginReadback(int step)
        {
            _newestReadback = Math.Max(_newestReadback, step);
            LastUsedSlots = 0;
        }

        /// <summary>
        /// A view of the frames before update step drew from a slot. A page installed in that step or later is not
        /// in the readback: its slot held another page then.
        /// </summary>
        public void MarkUsed(int slot, int step)
        {
            if (slot < 0 || slot >= SlotCount || _slotMeshes[slot] == null || _slotInstalled[slot] >= step) return;

            _slotLastUsed[slot] = Math.Max(_slotLastUsed[slot], step);
            if (_usedInReadback[slot] != step)
            {
                _usedInReadback[slot] = step;
                LastUsedSlots++;
            }
        }

        /// <summary>
        /// A streaming leaf of a mesh drew above the error limit: its group of finer clusters is requested at the
        /// priority (its projected error / the limit) in a category (1 camera view, 0 shadow view; a camera request ranks
        /// above every shadow request, as Unreal). With <see cref="OwnGroupRequest"/> in the category, a cluster of the
        /// cut that is not resident requests its own group (the update installs its missing parents first). Requests
        /// collect until the next update.
        /// </summary>
        public void Request(Mesh mesh, int cluster, float priority, int category = 1)
        {
            if (mesh.Removed || mesh.Broken || cluster < 0 || cluster >= mesh.States.Length) return;

            bool own = (category & OwnGroupRequest) != 0;
            category &= 1;
            int group = own ? mesh.Layout.ClusterGroups[cluster] : mesh.Layout.ClusterChildGroups[cluster];
            if (group < 0 || mesh.GroupResident[group]) return;

            if (float.IsNaN(priority)) priority = 0f;
            if (mesh.GroupRequestStamp[group] != _requestStamp)
            {
                mesh.GroupRequestStamp[group] = _requestStamp;
                mesh.GroupPriority[group] = priority;
                mesh.GroupCategory[group] = category;
                _requested.Add((mesh, group));
                return;
            }
            if (category > mesh.GroupCategory[group] ||
                category == mesh.GroupCategory[group] && priority > mesh.GroupPriority[group])
            {
                mesh.GroupPriority[group] = priority;
                mesh.GroupCategory[group] = category;
            }
        }
        #endregion

        #region Update
        /// <summary>
        /// Installs the requested groups by priority (each with its missing parent groups first) up to maxInstalls
        /// pages. A page goes into a free slot, else into the slot of the least recently used page that no view drew
        /// from in the newest readback and that can leave. Then sends the row writes to the sink.
        /// </summary>
        public void Update(int step, int maxInstalls, ISink sink)
        {
            BeginUpdate();
            LastRequestedGroups = _requested.Count;
            _requested.Sort(CompareRequests);
            int installs = 0;
            foreach ((Mesh mesh, int group) in _requested)
            {
                if (mesh.Removed || mesh.Broken || mesh.GroupResident[group]) continue;

                _closure.Clear();
                _updateStamp++;
                CollectClosure(mesh, group);
                // The first closure of an update installs whole, so a group with more pages than the cap still streams.
                if (installs > 0 && installs + _closure.Count > maxInstalls) break;

                if (!InstallClosure(mesh, step, sink, ref installs)) break;
            }
            _requested.Clear();
            _requestStamp++;
            FlushRows(sink);
        }

        // The higher category first, then the higher priority.
        private static int CompareRequests((Mesh Mesh, int Group) a, (Mesh Mesh, int Group) b)
        {
            int category = b.Mesh.GroupCategory[b.Group].CompareTo(a.Mesh.GroupCategory[a.Group]);
            return category != 0 ? category : b.Mesh.GroupPriority[b.Group].CompareTo(a.Mesh.GroupPriority[a.Group]);
        }

        /// <summary>
        /// Installs every page of every streamed mesh when the slots hold them (all resident, as before streaming).
        /// Returns false and installs nothing more when the slots are too few. Also false when a page of a mesh is broken.
        /// </summary>
        public bool InstallAll(int step, ISink sink)
        {
            BeginUpdate();
            int installs = 0;
            bool complete = true;
            foreach (Mesh mesh in _meshes.Values)
            {
                if (mesh.Broken)
                {
                    complete = false;
                    continue;
                }
                _closure.Clear();
                _updateStamp++;
                for (int page = 0; page < mesh.PageSlots.Length; page++)
                {
                    if (mesh.PageSlots[page] != NoSlot) continue;

                    _closure.Add(page);
                    mesh.PagePinStamp[page] = _updateStamp;
                }
                if (!InstallClosure(mesh, step, sink, ref installs))
                {
                    complete = false;
                    break;
                }
                if (mesh.Broken) complete = false;
            }
            FlushRows(sink);
            return complete;
        }

        private void BeginUpdate()
        {
            LastInstalls = 0;
            LastLoads = 0;
            LastEvictions = 0;
            LastRefusals = 0;
            LastPoolFull = false;
            _evictionReady = false;
        }

        // The missing pages of a group and of its missing parent groups, parents first, each once. The resident pages of
        // the parent groups are pinned: an eviction in this update must not take them.
        private void CollectClosure(Mesh mesh, int group)
        {
            if (mesh.GroupVisitStamp[group] == _updateStamp) return;

            mesh.GroupVisitStamp[group] = _updateStamp;
            foreach (int parent in mesh.GroupParents[group])
            {
                if (!mesh.GroupResident[parent])
                {
                    CollectClosure(mesh, parent);
                }
                else
                {
                    foreach (int page in mesh.Layout.GroupPages[parent])
                    {
                        mesh.PagePinStamp[page] = _updateStamp;
                    }
                }
            }
            foreach (int page in mesh.Layout.GroupPages[group])
            {
                if (mesh.PagePinStamp[page] == _updateStamp && mesh.PageSlots[page] == NoSlot) continue;

                mesh.PagePinStamp[page] = _updateStamp;
                if (mesh.PageSlots[page] == NoSlot) _closure.Add(page);
            }
        }

        // Installs the pages of the closure. False when no slot is left (the pool is full).
        private bool InstallClosure(Mesh mesh, int step, ISink sink, ref int installs)
        {
            foreach (int page in _closure)
            {
                if (mesh.PageSlots[page] != NoSlot) continue;

                int slot = AcquireSlot();
                if (slot < 0)
                {
                    LastPoolFull = true;
                    return false;
                }
                Install(mesh, page, slot, step, sink);
                installs++;
                // The later pages of the closure need this one.
                if (mesh.Broken) return true;
            }
            return true;
        }

        private int AcquireSlot()
        {
            if (_freeSlots.Count > 0) return _freeSlots.Pop();

            if (!_evictionReady)
            {
                _evictionOrder.Clear();
                for (int slot = 0; slot < SlotCount; slot++)
                {
                    if (_slotMeshes[slot] != null) _evictionOrder.Add(slot);
                }
                _evictionOrder.Sort((a, b) => _slotLastUsed[a].CompareTo(_slotLastUsed[b]));
                _evictionCursor = 0;
                _evictionReady = true;
            }
            while (_evictionCursor < _evictionOrder.Count)
            {
                int slot = _evictionOrder[_evictionCursor++];
                Mesh mesh = _slotMeshes[slot];
                // Taken in this update (installed now), drawn in a recent readback, or pinned by this closure.
                int protectedFrom = _newestReadback - ProtectedSteps;
                if (ProtectedFromStep > 0) protectedFrom = Math.Min(protectedFrom, ProtectedFromStep);
                if (mesh == null || _slotLoading[slot] || _slotLastUsed[slot] >= protectedFrom) continue;

                int page = _slotPages[slot];
                if (mesh.PagePinStamp[page] == _updateStamp) continue;

                if (!CanEvict(mesh, page))
                {
                    LastRefusals++;
                    continue;
                }
                Evict(mesh, page);
                _freeSlots.Pop();
                return slot;
            }
            return -1;
        }

        // A page can leave when none of its groups has a resident child group (a resident group needs its parents).
        private static bool CanEvict(Mesh mesh, int page)
        {
            foreach (int group in mesh.PageGroups[page])
            {
                if (mesh.GroupResident[group] && mesh.GroupResidentChildren[group] > 0) return false;
            }
            return true;
        }

        private void Install(Mesh mesh, int page, int slot, int step, ISink sink)
        {
            mesh.PageSlots[page] = slot;
            _slotMeshes[slot] = mesh;
            _slotPages[slot] = page;
            _slotLastUsed[slot] = step;
            int loadId = ++_slotLoadIds[slot];
            bool written;
            try
            {
                written = sink.BeginPage(slot, loadId, mesh, page);
            }
            catch (Exception exception)
            {
                FreeMissingPage(slot);
                mesh.Broken = true;
                sink.PageBroken(mesh, exception);
                return;
            }
            if (written)
            {
                FinishInstall(mesh, page, slot, step, sink);
                return;
            }
            // Not in a use readback until it is installed.
            _slotInstalled[slot] = int.MaxValue;
            _slotLoading[slot] = true;
            LoadingPages++;
            LastLoads++;
        }

        /// <summary>True when the slot waits for the page words of this load.</summary>
        public bool IsLoading(int slot, int loadId)
        {
            return slot >= 0 && slot < SlotCount && _slotLoading[slot] && _slotLoadIds[slot] == loadId;
        }

        /// <summary>
        /// The words of a loading page are in its slot (the sink wrote them): the page installs in update step. Rows go to
        /// the sink with the next update. Ignored when the slot no longer waits for this load.
        /// </summary>
        public void PageLoaded(int slot, int loadId, int step, ISink sink)
        {
            if (!IsLoading(slot, loadId)) return;

            EndLoading(slot);
            FinishInstall(_slotMeshes[slot], _slotPages[slot], slot, step, sink);
        }

        /// <summary>
        /// The load of a page failed: its slot is free and the page is missing again (its group keeps the coarser level;
        /// a later request loads it again). Ignored when the slot no longer waits for this load.
        /// </summary>
        public void PageFailed(int slot, int loadId)
        {
            if (!IsLoading(slot, loadId)) return;

            EndLoading(slot);
            FreeMissingPage(slot);
            TotalFailedLoads++;
        }

        // Frees the slot of a page that did not install: the page is missing again.
        private void FreeMissingPage(int slot)
        {
            _slotMeshes[slot].PageSlots[_slotPages[slot]] = NoSlot;
            _slotMeshes[slot] = null;
            _freeSlots.Push(slot);
            _evictionReady = false;
        }

        /// <summary>Sends the rows that <see cref="PageLoaded"/> changed (also done by each update).</summary>
        public void Flush(ISink sink)
        {
            FlushRows(sink);
        }

        private void EndLoading(int slot)
        {
            if (!_slotLoading[slot]) return;

            _slotLoading[slot] = false;
            LoadingPages--;
        }

        // The rows of an installed page: the record starts of its clusters, their states and the residency of its groups.
        private void FinishInstall(Mesh mesh, int page, int slot, int step, ISink sink)
        {
            _slotLastUsed[slot] = step;
            _slotInstalled[slot] = step;
            int pageWord = SlotWord(slot);
            VgPageLayout layout = mesh.Layout;
            uint slotBits = (uint)(slot + 1) << SlotShift;
            foreach (int cluster in layout.Pages[page].Clusters)
            {
                VgCluster record = mesh.Data.Clusters[cluster];
                // A voxel cluster keeps its voxel edge in its position start (VgCluster.VoxelSteps).
                uint position = record.IsBrick ? record.PositionStart : (uint)(pageWord + layout.PositionOffsets[cluster]);
                sink.WriteRow((mesh.RecordStart + cluster * ClusterWords) / RowWords + StartRow, position,
                    (uint)(pageWord + layout.AttributeOffsets[cluster]), record.VertexCount,
                    (uint)(pageWord + layout.TriangleOffsets[cluster]));
                SetState(mesh, cluster, (mesh.States[cluster] & 0xFFu) | slotBits);
            }
            foreach (int group in mesh.PageGroups[page])
            {
                if (--mesh.GroupMissing[group] == 0) Promote(mesh, group, true);
            }
            LastInstalls++;
            TotalInstalls++;
        }

        // The page leaves its slot. Its records keep their old starts: a cluster that is not resident is never read.
        private void Evict(Mesh mesh, int page)
        {
            int slot = mesh.PageSlots[page];
            mesh.PageSlots[page] = NoSlot;
            _slotMeshes[slot] = null;
            _freeSlots.Push(slot);
            foreach (int group in mesh.PageGroups[page])
            {
                mesh.GroupMissing[group]++;
                Demote(mesh, group);
            }
            LastEvictions++;
            TotalEvictions++;
        }

        // A complete group whose parents are resident becomes resident, then each complete child group tries the same.
        // write false: the initial state of Add (the caller uploads the states).
        private void Promote(Mesh mesh, int group, bool write)
        {
            if (mesh.GroupResident[group] || mesh.GroupMissing[group] != 0) return;

            foreach (int parent in mesh.GroupParents[group])
            {
                if (!mesh.GroupResident[parent]) return;
            }
            if (write)
            {
                SetGroupResident(mesh, group, true);
            }
            else
            {
                mesh.GroupResident[group] = true;
                foreach (int parent in mesh.GroupParents[group]) mesh.GroupResidentChildren[parent]++;
            }
            foreach (int child in mesh.GroupChildren[group])
            {
                Promote(mesh, child, write);
            }
        }

        // A resident group that lost a page leaves the resident set, and so do its resident child groups.
        private void Demote(Mesh mesh, int group)
        {
            if (!mesh.GroupResident[group]) return;

            SetGroupResident(mesh, group, false);
            foreach (int child in mesh.GroupChildren[group])
            {
                Demote(mesh, child);
            }
        }

        private void SetGroupResident(Mesh mesh, int group, bool resident)
        {
            mesh.GroupResident[group] = resident;
            foreach (int cluster in mesh.GroupClusters[group])
            {
                SetState(mesh, cluster, resident ? mesh.States[cluster] | ResidentBit : mesh.States[cluster] & ~ResidentBit);
            }
            foreach (int parent in mesh.GroupParents[group])
            {
                mesh.GroupResidentChildren[parent] += resident ? 1 : -1;
            }
            foreach (int cluster in mesh.GroupMadeClusters[group])
            {
                SetStreamingLeaf(mesh, cluster, !resident);
            }
        }

        private void SetStreamingLeaf(Mesh mesh, int cluster, bool leaf)
        {
            uint state = mesh.States[cluster];
            if (((state & StreamingLeafBit) != 0u) == leaf) return;

            SetState(mesh, cluster, leaf ? state | StreamingLeafBit : state & ~StreamingLeafBit);
            int hierarchyLeaf = mesh.ClusterLeaf[cluster];
            if (hierarchyLeaf < 0) return;

            int before = mesh.LeafCounters[hierarchyLeaf];
            mesh.LeafCounters[hierarchyLeaf] += leaf ? 1 : -1;
            if ((before == 0) == (mesh.LeafCounters[hierarchyLeaf] == 0) || mesh.DirtyLeaves[hierarchyLeaf]) return;

            mesh.DirtyLeaves[hierarchyLeaf] = true;
            mesh.DirtyLeafList.Add(hierarchyLeaf);
            MarkDirty(mesh);
        }

        private void SetState(Mesh mesh, int cluster, uint state)
        {
            if (mesh.States[cluster] == state) return;

            mesh.States[cluster] = state;
            int row = cluster / RowWords;
            if (mesh.DirtyStateRows[row]) return;

            mesh.DirtyStateRows[row] = true;
            mesh.DirtyStates.Add(row);
            MarkDirty(mesh);
        }

        private void MarkDirty(Mesh mesh)
        {
            if (mesh.Dirty) return;

            mesh.Dirty = true;
            _dirtyMeshes.Add(mesh);
        }

        // Sends each changed state row and hierarchy leaf row once.
        private void FlushRows(ISink sink)
        {
            foreach (Mesh mesh in _dirtyMeshes)
            {
                mesh.Dirty = false;
                if (!mesh.Removed)
                {
                    foreach (int row in mesh.DirtyStates)
                    {
                        int first = row * RowWords;
                        sink.WriteRow(mesh.StateStart / RowWords + row, StateAt(mesh, first), StateAt(mesh, first + 1),
                            StateAt(mesh, first + 2), StateAt(mesh, first + 3));
                    }
                    foreach (int leaf in mesh.DirtyLeafList)
                    {
                        uint sign = mesh.LeafCounters[leaf] > 0 ? SignBit : 0u;
                        int word = leaf * RowWords;
                        sink.WriteRow(mesh.LeafRows[leaf], mesh.LeafWords[word] | sign, mesh.LeafWords[word + 1],
                            mesh.LeafWords[word + 2], mesh.LeafWords[word + 3]);
                    }
                }
                foreach (int row in mesh.DirtyStates) mesh.DirtyStateRows[row] = false;
                foreach (int leaf in mesh.DirtyLeafList) mesh.DirtyLeaves[leaf] = false;
                mesh.DirtyStates.Clear();
                mesh.DirtyLeafList.Clear();
            }
            _dirtyMeshes.Clear();
        }

        private static uint StateAt(Mesh mesh, int cluster)
        {
            return cluster < mesh.States.Length ? mesh.States[cluster] : 0u;
        }
        #endregion

        #region Checks
        /// <summary>
        /// The first broken streaming rule of a mesh, or null: a resident group with a missing parent group, a state bit
        /// that does not follow the residency, a wrong leaf counter or slot. For tests.
        /// </summary>
        public string FindDamage(Mesh mesh)
        {
            VgPageLayout layout = mesh.Layout;
            for (int group = 0; group < layout.GroupCount; group++)
            {
                int missing = 0;
                foreach (int page in layout.GroupPages[group])
                {
                    int slot = mesh.PageSlots[page];
                    if (slot == NoSlot || slot >= 0 && _slotLoading[slot]) missing++;
                }
                if (missing != mesh.GroupMissing[group]) return $"group {group}: missing pages {mesh.GroupMissing[group]}, " +
                    $"real {missing}";
                if (!mesh.GroupResident[group]) continue;

                if (missing > 0) return $"resident group {group} misses pages";
                foreach (int parent in mesh.GroupParents[group])
                {
                    if (!mesh.GroupResident[parent]) return $"resident group {group} has a missing parent {parent}";
                }
            }
            // A complete group whose parents are all resident must be resident (no lost promotion).
            for (int group = 0; group < layout.GroupCount; group++)
            {
                if (mesh.GroupResident[group] || mesh.GroupMissing[group] != 0) continue;

                bool parents = true;
                foreach (int parent in mesh.GroupParents[group]) parents &= mesh.GroupResident[parent];
                if (parents) return $"complete group {group} with resident parents is not resident";
            }
            for (int cluster = 0; cluster < mesh.States.Length; cluster++)
            {
                uint state = mesh.States[cluster];
                bool resident = mesh.GroupResident[layout.ClusterGroups[cluster]];
                int child = layout.ClusterChildGroups[cluster];
                bool leaf = child >= 0 && !mesh.GroupResident[child];
                int page = layout.ClusterPages[cluster];
                int slot = mesh.PageSlots[page];
                if (((state & ResidentBit) != 0u) != resident) return $"cluster {cluster}: resident bit";
                if (((state & StreamingLeafBit) != 0u) != leaf) return $"cluster {cluster}: streaming leaf bit";
                if (resident && slot >= 0 && state >> SlotShift != (uint)(slot + 1)) return $"cluster {cluster}: slot";
                if (resident && slot >= 0 && _slotLoading[slot]) return $"cluster {cluster}: resident on a loading page";
                if (resident && slot == RootSlot && state >> SlotShift != 0u) return $"cluster {cluster}: root slot";
            }
            for (int page = 0; page < mesh.PageSlots.Length; page++)
            {
                int slot = mesh.PageSlots[page];
                if (slot >= 0 && (_slotMeshes[slot] != mesh || _slotPages[slot] != page)) return $"page {page}: slot owner";
            }
            if (mesh.LeafCounters == null) return null;

            var counters = new int[mesh.LeafCounters.Length];
            for (int cluster = 0; cluster < mesh.States.Length; cluster++)
            {
                if ((mesh.States[cluster] & StreamingLeafBit) != 0u && mesh.ClusterLeaf[cluster] >= 0)
                {
                    counters[mesh.ClusterLeaf[cluster]]++;
                }
            }
            for (int leaf = 0; leaf < counters.Length; leaf++)
            {
                if (counters[leaf] != mesh.LeafCounters[leaf]) return $"hierarchy leaf {leaf}: counter";
            }
            return null;
        }
        #endregion

        private static uint FloatBits(float value)
        {
            return (uint)BitConverter.SingleToInt32Bits(value);
        }
    }
}
