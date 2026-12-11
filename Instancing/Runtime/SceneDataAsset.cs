using System;
using UnityEngine;

namespace LoogaSoft.Instancing
{
    /// <summary>
    /// Bulk data of one scene component (ISceneDataOwner), saved as a binary asset next to the scene. Unity writes it in
    /// binary also when the project serializes assets as text, so a large array does not fill the scene file with text.
    /// The editor writes it when the scene is saved and the data changed (SceneDataSaving).
    /// </summary>
    [PreferBinarySerialization]
    public sealed class SceneDataAsset : ScriptableObject
    {
        [SerializeField, HideInInspector] private byte[] _data = Array.Empty<byte>();

        /// <summary>The stored bytes. Do not change the array: use SetData.</summary>
        public byte[] Data => _data;

        /// <summary>Replaces the stored bytes.</summary>
        public void SetData(byte[] data)
        {
            _data = data ?? Array.Empty<byte>();
        }
    }
}
