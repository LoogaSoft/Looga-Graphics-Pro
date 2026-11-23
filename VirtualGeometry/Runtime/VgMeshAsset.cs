using System;
using UnityEngine;

namespace LoogaSoft.VirtualGeometry
{
    /// <summary>
    /// The baked virtual geometry of one mesh. The editor makes it from a .vgmesh file: its import settings name the
    /// source mesh and the build settings, and the asset database rebuilds the data when the source changes.
    /// </summary>
    /// <remarks>
    /// The data is one byte array in the <see cref="VgMeshSerializer"/> format, so the asset loads fast and the
    /// format is the same as in generator cache files. The asset does not reference the source mesh, so a player build
    /// does not include the source mesh.
    /// </remarks>
    public sealed class VgMeshAsset : ScriptableObject, ISerializationCallbackReceiver
    {
        [SerializeField, HideInInspector] private byte[] _bytes;

        [NonSerialized] private VgMeshData _data;

        /// <summary>The virtual geometry. Read from the bytes on first use.</summary>
        public VgMeshData Data => _data ??= _bytes == null || _bytes.Length == 0 ? null : VgMeshSerializer.Read(_bytes);

        /// <summary>The size of the stored bytes.</summary>
        public int ByteCount => _bytes?.Length ?? 0;

        /// <summary>Sets the virtual geometry and stores its bytes.</summary>
        public void SetData(VgMeshData data)
        {
            _bytes = VgMeshSerializer.Write(data);
            _data = data;
        }

        /// <summary>Unity calls it before it writes the bytes.</summary>
        public void OnBeforeSerialize()
        {
        }

        /// <summary>
        /// Unity calls it after it loads the bytes, also into this same object after a reimport: the next read of
        /// <see cref="Data"/> then reads the new bytes.
        /// </summary>
        public void OnAfterDeserialize()
        {
            _data = null;
        }
    }
}
