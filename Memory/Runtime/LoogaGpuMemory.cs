using System;
using System.Runtime.InteropServices;
using UnityEngine;
using UnityEngine.Rendering;

namespace LoogaSoft.NativeMemory
{
    /// <summary>
    /// Controls the memory of the graphics card. All programs share the card. When they need more than it has, Windows moves some
    /// textures to the slower system memory. The plugin looga_residency (Memory/Plugins/Source~) tells it which ones must stay.
    /// </summary>
    public static class LoogaGpuMemory
    {
#if UNITY_EDITOR_WIN || (UNITY_STANDALONE_WIN && !UNITY_EDITOR)
        [DllImport("looga_residency")] private static extern int LoogaKeepOnCard(IntPtr resource);
#endif

        /// <summary>
        /// Keeps a texture on the graphics card before others. Use it only for a few large textures that each frame reads, because
        /// Windows then moves other data. Call it again after the texture gets a new size or format.
        /// </summary>
        /// <remarks>It waits for the render thread. Do not call it in each frame.</remarks>
        /// <returns>False without an effect, for example when the game does not use Direct3D 12 on Windows.</returns>
        public static bool KeepOnCard(Texture texture)
        {
#if UNITY_EDITOR_WIN || (UNITY_STANDALONE_WIN && !UNITY_EDITOR)
            if (!texture || SystemInfo.graphicsDeviceType != GraphicsDeviceType.Direct3D12) return false;

            try
            {
                return LoogaKeepOnCard(texture.GetNativeTexturePtr()) == 0;
            }
            catch (Exception exception) when (exception is DllNotFoundException or EntryPointNotFoundException)
            {
                return false;
            }
#else
            return false;
#endif
        }
    }
}
