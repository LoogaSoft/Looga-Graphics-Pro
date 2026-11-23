using System;

namespace LoogaSoft.Instancing
{
    /// <summary>
    /// Diagnostics: the GPU culling work that all instance renderers recorded in one frame, for camera views or for
    /// shadow views. The renderers count it only while <see cref="InstanceRenderer.MeasureCulling"/> is on.
    /// </summary>
    [Serializable]
    public struct InstanceCullStats
    {
        /// <summary>Culling callbacks that recorded work: one renderer and one view each.</summary>
        public int Views;
        /// <summary>Culled populations, summed over the views.</summary>
        public int Populations;
        /// <summary>Recorded compute dispatches.</summary>
        public int Dispatches;
        /// <summary>
        /// Threads that the dispatches launch: the slot range of each pass, times the parts of a fused pass.
        /// </summary>
        public long SlotsWalked;
        /// <summary>Resident instances of the culled populations, summed over the views.</summary>
        public long ResidentInstances;
        /// <summary>Culled draw parts.</summary>
        public int Parts;
        /// <summary>Written visible list splits. A view without split lists counts one.</summary>
        public int OutputSplits;
        /// <summary>Splits that the static caster cache draws. The cull still walks their instances.</summary>
        public int CachedSplits;
        /// <summary>Populations with the Direct selection mode (no selection pass).</summary>
        public int Direct;
        /// <summary>Populations with the Shared selection mode.</summary>
        public int Shared;
        /// <summary>Populations with the Hierarchical selection mode (cluster bounds built in the pass).</summary>
        public int Clusters;
        /// <summary>Populations with the CachedHierarchy selection mode.</summary>
        public int CachedClusters;
        /// <summary>Populations with Hi-Z occlusion.</summary>
        public int Occlusion;
        /// <summary>Populations that the renderer-wide passes culled. They have no population selection mode.</summary>
        public int Batched;
        /// <summary>
        /// Populations that the renderer-wide path culled over a list of visible clusters. SlotsWalked does not count
        /// their culls, because the GPU sets their size.
        /// </summary>
        public int ClusterLists;
        /// <summary>Indirect draw commands that the culls wrote.</summary>
        public int DrawCommands;
        /// <summary>Draw ranges that the culls wrote.</summary>
        public int DrawRanges;

        internal void Add(in InstanceCullStats other)
        {
            Views += other.Views;
            Populations += other.Populations;
            Dispatches += other.Dispatches;
            SlotsWalked += other.SlotsWalked;
            ResidentInstances += other.ResidentInstances;
            Parts += other.Parts;
            OutputSplits += other.OutputSplits;
            CachedSplits += other.CachedSplits;
            Direct += other.Direct;
            Shared += other.Shared;
            Clusters += other.Clusters;
            CachedClusters += other.CachedClusters;
            Occlusion += other.Occlusion;
            Batched += other.Batched;
            ClusterLists += other.ClusterLists;
            DrawCommands += other.DrawCommands;
            DrawRanges += other.DrawRanges;
        }
    }
}
