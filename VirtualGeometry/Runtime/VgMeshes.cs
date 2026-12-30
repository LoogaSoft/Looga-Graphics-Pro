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

        /// <summary>
        /// Returns the virtual geometry of a mesh for the materials of its renderer (one for each submesh): the build
        /// settings follow the materials (masked, wind skeleton), and in the editor the leaf cards of masked materials
        /// with a virtual geometry alpha texture build as opaque leaf geometry (<see cref="VgMeshData.OpaqueLeafSlots"/>).
        /// That build runs in an editor queue: until its data is in the Library folder, the method returns false.
        /// </summary>
        public static bool TryGet(Mesh mesh, Material[] materials, out VgMeshData data, out string reason)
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
            return VgMeshCache.TryGet(mesh, materials, false, out data, out reason);
#else
            reason = $"This build has no virtual geometry for '{mesh.name}'. A scene of the build must use the mesh " +
                "with virtual geometry materials.";
            return false;
#endif
        }

        /// <summary>
        /// As <see cref="TryGet(Mesh, Material[], out VgMeshData, out string)"/>, but the editor builds all missing data in
        /// the background queue, so the call does not block. After the build, <see cref="DataBuilt"/> occurs.
        /// </summary>
        /// <param name="waits">True when the data is in the queue.</param>
        public static bool TryGetOrQueue(Mesh mesh, Material[] materials, out string reason, out bool waits)
        {
            waits = false;
#if UNITY_EDITOR
            if (mesh != null && !Registered.ContainsKey(mesh))
            {
                if (VgMeshCache.TryGet(mesh, materials, VgMeshCache.MissingLeaves.Queue, out _, out reason, true)) return true;

                waits = VgMeshCache.IsQueued(mesh);
                return false;
            }
#endif
            return TryGet(mesh, materials, out _, out reason);
        }

#if UNITY_EDITOR
        /// <summary>
        /// Occurs in the editor on the main thread when the background queue has stored the virtual geometry of a mesh: users that drew its meshes can ask <see cref="TryGet(Mesh, Material[], out VgMeshData,
        /// out string)"/> again.
        /// </summary>
        public static event System.Action<Mesh> DataBuilt;

        /// <summary>
        /// Holds the background queue of the editor: no new build starts (a running one finishes), and the requests
        /// wait. For this editor session (it survives script reloads); the meshes draw meanwhile.
        /// </summary>
        public static bool BackgroundBuildsPaused
        {
            get => UnityEditor.SessionState.GetBool(PausedKey, false);
            set => UnityEditor.SessionState.SetBool(PausedKey, value);
        }

        private const string PausedKey = "LoogaSoft.VirtualGeometry.BackgroundBuildsPaused";

        internal static void NotifyDataBuilt(Mesh mesh)
        {
            DataBuilt?.Invoke(mesh);
        }

        /// <summary>
        /// Occurs in the editor after a build setting of the project rule changed (<see cref="VgMeshRule"/>): the data of
        /// some meshes is no longer current. Users ask <see cref="TryGet(Mesh, Material[], out VgMeshData, out string)"/>
        /// again and keep their data while new data waits in the background queue.
        /// </summary>
        public static event System.Action SettingsChanged;

        /// <summary>Goes up with each <see cref="SettingsChanged"/>.</summary>
        public static int SettingsVersion { get; private set; }

        internal static void NotifySettingsChanged()
        {
            SettingsVersion++;
            SettingsChanged?.Invoke();
        }
#endif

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
            // A paged mesh needs its page file and the layout of the build (VgPagedPayload).
            if (data?.Paged != null && !data.Paged.TryCheck(data, out string pageReason))
            {
                reason = $"The virtual geometry of '{mesh.name}' cannot stream: {pageReason}.";
                data = null;
            }
            return data != null;
        }
        #endregion
    }
}
