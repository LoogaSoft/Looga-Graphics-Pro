using System.Collections.Generic;
using System.IO;
using UnityEngine;

namespace LoogaSoft.VirtualGeometry
{
    /// <summary>
    /// Finds the virtual geometry of a mesh without a .vgmesh file. The editor builds it the first time a caller asks
    /// and keeps it in the Library folder (the project rule, <c>VgMeshRule</c>, decides which meshes get data). A player
    /// build puts the data of each scene into a <see cref="VgMeshTable"/> of that scene.
    /// </summary>
    public static class VgMeshes
    {
        private sealed class Registration
        {
            public byte[] Bytes;
            public VgMeshData Data;
            public int Tables;
        }

        private static readonly Dictionary<Mesh, Registration> Registered = new();

        /// <summary>Returns the virtual geometry of a mesh, or false when the mesh has none.</summary>
        public static bool TryGet(Mesh mesh, out VgMeshData data)
        {
            return TryGet(mesh, out data, out _);
        }

        /// <summary>Returns the virtual geometry of a mesh, or false and the reason why the mesh has none.</summary>
        public static bool TryGet(Mesh mesh, out VgMeshData data, out string reason)
        {
            return TryGet(mesh, false, out data, out reason);
        }

        /// <summary>
        /// Returns the virtual geometry of a mesh for its materials: masked true (a material of the renderer is masked,
        /// <see cref="VgMaterials.AnyMasked"/>) gives the data with the finer position grid of
        /// <see cref="VgMeshSettings.Masked"/>. A player build holds one variant for each mesh (masked when a renderer
        /// of the scene uses the mesh with a masked material).
        /// </summary>
        public static bool TryGet(Mesh mesh, bool masked, out VgMeshData data, out string reason)
        {
            return TryGet(mesh, masked, Vector2.zero, out data, out reason);
        }

        /// <summary>
        /// <see cref="TryGet(Mesh, bool, out VgMeshData, out string)"/> for the materials of a mesh with a Looga wind
        /// skeleton: windSkeletonGrid (_WindSkeletonGrid.xy, <see cref="VgMaterials.TryGetWindSkeletonGrid"/>) builds the
        /// skeleton element channel exactly (<see cref="VgMeshRule.GetBuildSettings(bool, Vector2)"/>). Zero: no wind.
        /// </summary>
        public static bool TryGet(Mesh mesh, bool masked, Vector2 windSkeletonGrid, out VgMeshData data, out string reason)
        {
            data = null;
            if (mesh == null)
            {
                reason = "There is no mesh.";
                return false;
            }
            if (Registered.TryGetValue(mesh, out Registration registration))
            {
                return TryRead(mesh, registration, out data, out reason);
            }
#if UNITY_EDITOR
            return VgMeshCache.TryGet(mesh, masked, windSkeletonGrid, out data, out reason);
#else
            reason = $"This build has no virtual geometry for '{mesh.name}'. A scene of the build must use the mesh " +
                "with virtual geometry materials.";
            return false;
#endif
        }

        #region Tables
        // A mesh can be in the tables of several loaded scenes. The data stays until the last table unloads.
        internal static void Register(VgMeshTable.Entry[] entries)
        {
            if (entries == null) return;

            foreach (VgMeshTable.Entry entry in entries)
            {
                if (entry.Mesh == null || entry.Bytes == null) continue;

                if (!Registered.TryGetValue(entry.Mesh, out Registration registration))
                {
                    registration = new Registration { Bytes = entry.Bytes };
                    Registered.Add(entry.Mesh, registration);
                }
                registration.Tables++;
            }
        }

        internal static void Unregister(VgMeshTable.Entry[] entries)
        {
            if (entries == null) return;

            foreach (VgMeshTable.Entry entry in entries)
            {
                if (entry.Mesh == null || !Registered.TryGetValue(entry.Mesh, out Registration registration)) continue;

                if (--registration.Tables <= 0) Registered.Remove(entry.Mesh);
            }
        }

        private static bool TryRead(Mesh mesh, Registration registration, out VgMeshData data, out string reason)
        {
            reason = null;
            try
            {
                registration.Data ??= VgMeshSerializer.Read(registration.Bytes);
            }
            catch (InvalidDataException exception)
            {
                reason = $"The virtual geometry of '{mesh.name}' is damaged: {exception.Message}";
            }
            data = registration.Data;
            return data != null;
        }
        #endregion
    }
}
