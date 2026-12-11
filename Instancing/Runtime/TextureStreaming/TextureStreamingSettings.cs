using UnityEngine;

namespace LoogaSoft.Instancing
{
    /// <summary>
    /// Settings of the Looga texture mip streaming: how Looga instance draws request texture mips from Unity mipmap
    /// streaming, and how much texture memory the budget allows.
    /// </summary>
    /// <remarks>
    /// The streaming runs in the editor and in players when the project has one asset of this type named
    /// <see cref="ResourceName"/> in a Resources folder, as a project setting. The project must also turn on Mipmap
    /// Streaming in the Quality settings and set Max Level Reduction to its maximum (7). Only textures with
    /// "Stream Mipmap Levels" stream.
    /// </remarks>
    [CreateAssetMenu(menuName = "Looga/Graphics/Texture Streaming Settings")]
    public sealed class TextureStreamingSettings : ScriptableObject
    {
        /// <summary>The asset name that the streaming loads from a Resources folder.</summary>
        public const string ResourceName = "Looga Texture Streaming";

        [Header("Requests")]
        [Tooltip("Mips added to the computed level. -2 requests two finer mips: the distance estimate does not see " +
                 "grazing angles (anisotropic filtering). -2 matched all mips within capture noise in Kubera World.")]
        [Range(-4, 2)]
        [SerializeField] private int _mipBias = -2;

        [Tooltip("Seconds between request updates. A camera cut updates at once.")]
        [Range(0.05f, 2f)]
        [SerializeField] private float _updateInterval = 0.25f;

        [Tooltip("Camera movement, in meters, that counts as a cut and updates the requests at once.")]
        [SerializeField] private float _cutDistance = 50f;

        [Tooltip("Seconds that a texture keeps a finer mip after the draws stop wanting it. Flying back and forth " +
                 "does not load the same mips again.")]
        [SerializeField] private float _keepSeconds = 5f;

        [Tooltip("Seconds of camera motion to look ahead. A moving camera also requests the mips of the place where " +
                 "it will be, so they load before it arrives.")]
        [SerializeField] private float _lookaheadSeconds = 1f;

        [Tooltip("Largest instance scale assumed for placements that the CPU cannot read (GPU resident). " +
                 "A larger value requests finer mips.")]
        [SerializeField] private float _assumedMaxScale = 1.5f;

        [Header("Memory")]
        [Tooltip("Texture memory above the wanted mips, in MB. Unity keeps mips that are no longer wanted in it " +
                 "until it is full.")]
        [SerializeField] private float _cacheMegabytes = 256f;

        [Tooltip("Unity Edit mode: release mips that are no longer wanted at once (keeps the editor lean).")]
        [SerializeField] private bool _editorDiscardUnusedMips = true;

        [Header("Data")]
        [Tooltip("UV densities that the editor measures and players read. Players cannot read meshes without " +
                 "Read/Write.")]
        [SerializeField] private UvDensityTable _densities;

        public int MipBias => _mipBias;
        public float UpdateInterval => _updateInterval;
        public float CutDistance => _cutDistance;
        public float KeepSeconds => Mathf.Max(0f, _keepSeconds);
        public float LookaheadSeconds => Mathf.Max(0f, _lookaheadSeconds);
        public float AssumedMaxScale => Mathf.Max(1f, _assumedMaxScale);
        public float CacheMegabytes => Mathf.Max(0f, _cacheMegabytes);
        public bool EditorDiscardUnusedMips => _editorDiscardUnusedMips;
        public UvDensityTable Densities => _densities;
    }
}
