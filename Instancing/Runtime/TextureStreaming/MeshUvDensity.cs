using System;
using System.Collections.Generic;
using System.Globalization;
using System.Text;
using LoogaSoft.VirtualGeometry;
using Unity.Burst;
using Unity.Collections;
using Unity.Jobs;
using Unity.Mathematics;
using UnityEngine;
using UnityEngine.Rendering;

namespace LoogaSoft.Instancing
{
    /// <summary>Where a UV density value comes from.</summary>
    internal enum UvDensitySource
    {
        None,
        Measured,
        Table,
        UnityMetric
    }

    /// <summary>
    /// Measures the UV density of a submesh for texture mip streaming, in mesh-space meters per UV unit.
    /// </summary>
    /// <remarks>
    /// A texture of size S shows S texels over this many meters of the surface. UV tiling is included.
    /// The value is sqrt(sum of triangle areas / sum of triangle UV areas). Triangles without UV area do not count.
    /// The editor measures every mesh. It reads a mesh without Read/Write through a temporary copy of its GPU buffers,
    /// because the editor drops the CPU copy of such a mesh when it loads the mesh again. Players measure only meshes
    /// with Read/Write enabled and use the values that the editor stored in a <see cref="UvDensityTable"/> for the
    /// other meshes. Unreal stores UV densities with the mesh too.
    /// The editor keeps the measured values over a script reload, because the copies of the meshes take seconds.
    /// </remarks>
    internal static class MeshUvDensity
    {
        // UV areas below this value are degenerate. One texel of a 65536^2 texture has an area of 2.3e-10.
        private const double MinimumUvArea = 1e-14;

        private static readonly Dictionary<(EntityId Mesh, int Submesh, int Channel), (float Value, UvDensitySource Source)>
            Cache = new();

        // The meshes with measured values, and their fingerprints at that time.
        private static readonly Dictionary<(EntityId Mesh, int Channel), (Hash128 Fingerprint, int Submeshes)> MeasuredMeshes = new();

        // The values from before the script reload, for meshes that nothing asked for yet.
        private static readonly Dictionary<(EntityId Mesh, int Channel), KeptMesh> KeptMeshes = new();

        private struct KeptMesh
        {
            public Hash128 Fingerprint;
            public (float Value, UvDensitySource Source)[] Submeshes;
        }

        /// <summary>
        /// Returns the UV density of a submesh: measured in the editor or when the mesh is readable, else from the
        /// table, else from Unity's per-mesh UV distribution metric (UV0 only). Zero when no source has a value.
        /// </summary>
        internal static float Resolve(Mesh mesh, int submesh, int channel, UvDensityTable table, out UvDensitySource source)
        {
            return Resolve(mesh, submesh, channel, table, Application.isEditor || (mesh && mesh.isReadable), out source);
        }

        /// <summary>Resolves a density. <paramref name="canMeasure"/> false takes the player path (table, then metric).</summary>
        /// <remarks>
        /// The first call for a mesh resolves all its submeshes for the channel and caches them, also the ones without
        /// a measured value. So a mesh is read once, and a failed read does not repeat until <see cref="ClearCache"/>.
        /// </remarks>
        internal static float Resolve(Mesh mesh, int submesh, int channel, UvDensityTable table, bool canMeasure,
            out UvDensitySource source)
        {
            source = UvDensitySource.None;
            if (!mesh || submesh < 0 || submesh >= mesh.subMeshCount) return 0f;

            var key = (mesh.GetEntityId(), submesh, channel);
            if (!Cache.TryGetValue(key, out var cached))
            {
                ResolveSubmeshes(mesh, channel, table, canMeasure);
                cached = Cache[key];
            }
            source = cached.Source;
            return cached.Value;
        }

        /// <summary>
        /// Measures one submesh of a mesh with CPU data. False when the mesh has no such UV channel or no triangle with
        /// UV area.
        /// </summary>
        internal static bool TryMeasure(Mesh mesh, int submesh, int channel, out float metersPerUv)
        {
            metersPerUv = 0f;
            if (!mesh || submesh < 0 || submesh >= mesh.subMeshCount) return false;

            return TryMeasure(mesh, submesh, channel, mesh.GetIndexCount(submesh), out metersPerUv);
        }

        // Caches the densities of all submeshes of a mesh for a channel from one read of the mesh.
        private static void ResolveSubmeshes(Mesh mesh, int channel, UvDensityTable table, bool canMeasure)
        {
            if (canMeasure && TryUseKept(mesh, channel)) return;

            Mesh readable = null;
            if (canMeasure)
            {
                try
                {
                    readable = VgMeshSource.AcquireReadable(mesh);
                }
                catch (Exception exception)
                {
                    // Logged once: the cache keeps the fallback values of this mesh.
                    Debug.LogWarning($"Looga texture streaming cannot read mesh '{mesh.name}' to measure its UV " +
                        $"density ({exception.Message}). It uses the stored or the Unity UV density.");
                }
            }
            try
            {
                EntityId id = mesh.GetEntityId();
                bool isMeasured = false;
                for (int submesh = 0; submesh < mesh.subMeshCount; submesh++)
                {
                    // The copy of a mesh without Read/Write has no mesh LODs, so the LOD0 index count is the source's.
                    bool hasValue = TryMeasure(readable, submesh, channel, mesh.GetIndexCount(submesh), out float value);
                    Cache[(id, submesh, channel)] =
                        hasValue ? (value, UvDensitySource.Measured) : Fallback(mesh, submesh, channel, table);
                    isMeasured |= hasValue;
                }
                if (isMeasured) MeasuredMeshes[(id, channel)] = (UvDensityTable.Fingerprint(mesh), mesh.subMeshCount);
            }
            finally
            {
                VgMeshSource.ReleaseReadable(mesh, readable);
            }
        }

        // The player path: the table, then Unity's metric (UV0 only).
        private static (float Value, UvDensitySource Source) Fallback(Mesh mesh, int submesh, int channel,
            UvDensityTable table)
        {
            if (table && table.TryGet(mesh, submesh, channel, out float stored)) return (stored, UvDensitySource.Table);
            if (channel != 0) return (0f, UvDensitySource.None);

            // Unity's metric is the world area per UV area of the whole mesh (all submeshes).
            float metric = mesh.GetUVDistributionMetric(0);
            return metric > 0f && !float.IsInfinity(metric)
                ? (Mathf.Sqrt(metric), UvDensitySource.UnityMetric)
                : (0f, UvDensitySource.None);
        }

        // Measures the first lod0IndexCount indices of a submesh. The mesh must have CPU data.
        private static bool TryMeasure(Mesh mesh, int submesh, int channel, uint lod0IndexCount, out float metersPerUv)
        {
            metersPerUv = 0f;
            if (!mesh || channel < 0 || channel > 7) return false;
            if (mesh.GetTopology(submesh) != MeshTopology.Triangles) return false;

            using Mesh.MeshDataArray data = Mesh.AcquireReadOnlyMeshData(mesh);
            Mesh.MeshData meshData = data[0];
            if (!meshData.HasVertexAttribute(VertexAttribute.TexCoord0 + channel)) return false;

            // With mesh LODs the descriptor counts every level, but LOD0 comes first (GetIndexCount).
            int descriptorCount = meshData.GetSubMesh(submesh).indexCount;
            int indexCount = (int)Math.Min(descriptorCount, lod0IndexCount);
            if (indexCount < 3 || meshData.vertexCount == 0) return false;

            using var positions = new NativeArray<Vector3>(meshData.vertexCount, Allocator.TempJob,
                NativeArrayOptions.UninitializedMemory);
            using var uvs = new NativeArray<Vector2>(meshData.vertexCount, Allocator.TempJob,
                NativeArrayOptions.UninitializedMemory);
            // Cleared: GetIndices can fill fewer indices than the submesh descriptor counts (mesh LODs).
            using var indices = new NativeArray<int>(descriptorCount, Allocator.TempJob, NativeArrayOptions.ClearMemory);
            using var sums = new NativeArray<double>(2, Allocator.TempJob);
            meshData.GetVertices(positions);
            meshData.GetUVs(channel, uvs);
            meshData.GetIndices(indices, submesh);
            new AreaJob
            {
                Positions = positions.Reinterpret<float3>(),
                Uvs = uvs.Reinterpret<float2>(),
                Indices = indices.GetSubArray(0, indexCount),
                Sums = sums
            }.Run();

            if (sums[1] <= MinimumUvArea || sums[0] <= 0.0) return false;
            metersPerUv = (float)math.sqrt(sums[0] / sums[1]);
            return true;
        }

        /// <summary>Forgets measured values, for example after a mesh import.</summary>
        internal static void ClearCache()
        {
            Cache.Clear();
            MeasuredMeshes.Clear();
            KeptMeshes.Clear();
        }

        #region Script reload
        // A mesh keeps its entity ID over a script reload. A changed mesh has a different fingerprint, and the values do not count.
        private static bool TryUseKept(Mesh mesh, int channel)
        {
            EntityId id = mesh.GetEntityId();
            if (!KeptMeshes.Remove((id, channel), out KeptMesh kept)) return false;
            if (kept.Submeshes.Length != mesh.subMeshCount || kept.Fingerprint != UvDensityTable.Fingerprint(mesh)) return false;

            for (int submesh = 0; submesh < kept.Submeshes.Length; submesh++)
            {
                Cache[(id, submesh, channel)] = kept.Submeshes[submesh];
            }
            MeasuredMeshes[(id, channel)] = (kept.Fingerprint, kept.Submeshes.Length);
            return true;
        }

        /// <summary>
        /// Writes the measured values as text: one line for each mesh, with the entity ID, the channel, the fingerprint, and
        /// the bits of the value and the source of each submesh.
        /// </summary>
        internal static string WriteKept()
        {
            var text = new StringBuilder();
            foreach (var ((id, channel), (fingerprint, submeshes)) in MeasuredMeshes)
            {
                text.Append(EntityIdValues.ToValue(id).ToString(CultureInfo.InvariantCulture)).Append(' ').Append(channel).Append(' ')
                    .Append(fingerprint);
                for (int submesh = 0; submesh < submeshes; submesh++)
                {
                    var (value, source) = Cache[(id, submesh, channel)];
                    text.Append(' ').Append(math.asuint(value)).Append(' ').Append((int)source);
                }
                text.Append('\n');
            }
            return text.ToString();
        }

        /// <summary>Reads the text of <see cref="WriteKept"/>. A mesh uses its values when something asks for them.</summary>
        internal static void ReadKept(string text)
        {
            foreach (string line in text.Split('\n', StringSplitOptions.RemoveEmptyEntries))
            {
                string[] items = line.Split(' ');
                var submeshes = new (float, UvDensitySource)[(items.Length - 3) / 2];
                for (int submesh = 0; submesh < submeshes.Length; submesh++)
                {
                    submeshes[submesh] = (math.asfloat(uint.Parse(items[3 + submesh * 2], CultureInfo.InvariantCulture)),
                        (UvDensitySource)int.Parse(items[4 + submesh * 2], CultureInfo.InvariantCulture));
                }
                EntityId id = EntityIdValues.FromValue(ulong.Parse(items[0], CultureInfo.InvariantCulture));
                KeptMeshes[(id, int.Parse(items[1], CultureInfo.InvariantCulture))] =
                    new KeptMesh { Fingerprint = Hash128.Parse(items[2]), Submeshes = submeshes };
            }
        }

#if UNITY_EDITOR
        private const string ReloadKey = "LoogaSoft.Instancing.MeshUvDensity.Kept";

        [UnityEditor.InitializeOnLoadMethod]
        private static void RestoreAfterReload()
        {
            // An import can follow directly after the reload, before the texture streaming starts.
            InstancePrototypeCompiler.SourceAssetsChanged += _ => ClearCache();
            UnityEditor.AssemblyReloadEvents.beforeAssemblyReload += KeepForReload;
            ReadKept(UnityEditor.SessionState.GetString(ReloadKey, string.Empty));
        }

        // The stored text stays when nothing was measured, for example when the next reload comes before the first picture.
        // Values that a complete load did not use are left out, so the text does not grow with old meshes.
        private static void KeepForReload()
        {
            if (MeasuredMeshes.Count > 0 || KeptMeshes.Count == 0) UnityEditor.SessionState.SetString(ReloadKey, WriteKept());
        }
#endif
        #endregion

        // Sums the triangle areas and the UV areas of the triangles that have UV area.
        [BurstCompile]
        private struct AreaJob : IJob
        {
            [ReadOnly] public NativeArray<float3> Positions;
            [ReadOnly] public NativeArray<float2> Uvs;
            [ReadOnly] public NativeArray<int> Indices;
            public NativeArray<double> Sums;

            public void Execute()
            {
                double world = 0.0;
                double uv = 0.0;
                for (int i = 0; i + 2 < Indices.Length; i += 3)
                {
                    int a = Indices[i], b = Indices[i + 1], c = Indices[i + 2];
                    if ((uint)a >= (uint)Uvs.Length || (uint)b >= (uint)Uvs.Length || (uint)c >= (uint)Uvs.Length) continue;

                    float2 uvA = Uvs[a];
                    double uvArea = 0.5 * math.abs(
                        (double)(Uvs[b].x - uvA.x) * (Uvs[c].y - uvA.y) - (double)(Uvs[c].x - uvA.x) * (Uvs[b].y - uvA.y));
                    if (uvArea <= MinimumUvArea) continue;

                    float3 positionA = Positions[a];
                    world += 0.5 * math.length(math.cross(Positions[b] - positionA, Positions[c] - positionA));
                    uv += uvArea;
                }
                Sums[0] = world;
                Sums[1] = uv;
            }
        }
    }
}
