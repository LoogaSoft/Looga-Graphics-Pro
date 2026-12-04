using System.Runtime.InteropServices;

namespace LoogaSoft.VirtualGeometry
{
    /// <summary>
    /// The METIS 5.2.1 graph partitioner (University of Minnesota, Apache License 2.0; with GKlib 8bd6bad), the
    /// partitioner of Unreal Nanite, in the native library metis_looga (Plugins/Windows/x86_64; build notes and licenses
    /// in Plugins/metis-looga-README.md). 32-bit indices and weights. Windows x64 editor only, as the virtual geometry
    /// build.
    /// </summary>
    /// <remarks>
    /// Burst code calls the functions directly. Each call starts the random numbers of METIS from its default seed, so a
    /// graph in one item order always gives one partition.
    /// </remarks>
    internal static unsafe class ClusterMetis
    {
        private const string Library = "metis_looga";

        /// <summary>The length of the METIS options array (METIS_NOPTIONS).</summary>
        public const int OptionCount = 40;

        /// <summary>The options index of the load imbalance (METIS_OPTION_UFACTOR, in thousandths above 1).</summary>
        public const int UfactorOption = 18;

        /// <summary>
        /// The options index of the random seed (METIS_OPTION_SEED; measurement tooling,
        /// ClusterPartitioner.MetisSeedForTest).
        /// </summary>
        public const int SeedOption = 9;

        /// <summary>The return value of a call that worked (METIS_OK).</summary>
        public const int Ok = 1;

        [DllImport(Library, CallingConvention = CallingConvention.Cdecl)]
        public static extern int METIS_SetDefaultOptions(int* options);

        [DllImport(Library, CallingConvention = CallingConvention.Cdecl)]
        public static extern int METIS_PartGraphRecursive(int* vertexCount, int* constraintCount, int* adjacencyStart,
            int* adjacency, int* vertexWeights, int* vertexSizes, int* adjacencyWeights, int* partCount,
            float* partWeights, float* imbalance, int* options, int* edgeCut, int* parts);
    }
}
