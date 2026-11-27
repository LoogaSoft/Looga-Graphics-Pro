using System;
using UnityEngine;

namespace LoogaSoft.VirtualGeometry
{
    /// <summary>
    /// The virtual geometry of the meshes of one built scene (<see cref="VgMeshes"/>). A player build adds it to each
    /// scene that uses meshes with virtual geometry materials. It registers before the other scripts of the scene.
    /// </summary>
    [DefaultExecutionOrder(-32000)]
    [AddComponentMenu("")]
    public sealed class VgMeshTable : MonoBehaviour
    {
        /// <summary>One mesh and its virtual geometry in the <see cref="VgMeshSerializer"/> format.</summary>
        [Serializable]
        public struct Entry
        {
            public Mesh Mesh;
            public byte[] Bytes;
        }

        [SerializeField] private Entry[] _entries = Array.Empty<Entry>();

        /// <summary>The meshes and their data.</summary>
        public Entry[] Entries => _entries;

        #region Built-in
        private void OnEnable()
        {
            VgMeshes.Register(_entries);
        }

        private void OnDisable()
        {
            VgMeshes.Unregister(_entries);
        }
        #endregion

        /// <summary>Sets the meshes and their data (the player build).</summary>
        public void SetEntries(Entry[] entries)
        {
            bool active = isActiveAndEnabled;
            if (active) VgMeshes.Unregister(_entries);
            _entries = entries ?? Array.Empty<Entry>();
            if (active) VgMeshes.Register(_entries);
        }
    }
}
