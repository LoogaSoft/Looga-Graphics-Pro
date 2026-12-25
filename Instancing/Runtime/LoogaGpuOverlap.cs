using System;
using System.Runtime.InteropServices;
using UnityEngine;
using UnityEngine.Rendering;

namespace LoogaSoft.Instancing
{
    /// <summary>
    /// Lets GPU jobs that do not need each other run at the same time. Unity lets each compute job wait for the one before it. Between
    /// <see cref="Begin"/> and <see cref="End"/>, the plugin looga_gpu_overlap leaves these waits out (Instancing/Plugins/Source~). It
    /// needs Windows and Direct3D 12. Without it, or after a problem, the marks do nothing and Unity waits as always.
    /// </summary>
    /// <remarks>
    /// Rules for a group: no job reads or writes what another job of the same step writes, except with atomic operations for which the
    /// order does not matter. Set buffer data, clears and draws of other systems stay outside.
    /// </remarks>
    public static class LoogaGpuOverlap
    {
#if UNITY_EDITOR_WIN || (UNITY_STANDALONE_WIN && !UNITY_EDITOR)
        private const string Library = "looga_gpu_overlap";
        private const int NextEvent = 1;
        private const int EndEvent = 2;

        // Null: not loaded yet.
        private static bool? s_loaded;
        private static bool s_warned;
        private static bool s_open;
        private static IntPtr s_event;
        private static int s_firstEvent;

        [DllImport(Library)] private static extern int LoogaOverlapState();
        [DllImport(Library)] private static extern int LoogaOverlapFirstEvent();
        [DllImport(Library)] private static extern IntPtr LoogaOverlapEvent();
        [DllImport(Library)] private static extern void LoogaOverlapCounts(out int groups, out int waitsRemoved);
#endif

        /// <summary>True (default): use the plugin where it works.</summary>
        public static bool Enabled { get; set; } = true;

        /// <summary>True when the marks have an effect now.</summary>
        public static bool Active => Enabled && Supported;

        /// <summary>True when the plugin works with this graphics API and had no problem in this session.</summary>
        public static bool Supported
        {
            get
            {
#if UNITY_EDITOR_WIN || (UNITY_STANDALONE_WIN && !UNITY_EDITOR)
                s_loaded ??= Load();
                if (!s_loaded.Value) return false;

                int state = LoogaOverlapState();
                if (state > 0 && !s_warned)
                {
                    s_warned = true;
                    Debug.LogWarning($"Looga GPU overlap stopped (reason {state}). The GPU jobs run one after the other.");
                }
                return state == 0;
#else
                return false;
#endif
            }
        }

        /// <summary>The groups and the removed waits since the start of the program, for tests.</summary>
        public static (int Groups, int WaitsRemoved) Counts
        {
            get
            {
#if UNITY_EDITOR_WIN || (UNITY_STANDALONE_WIN && !UNITY_EDITOR)
                if (Supported)
                {
                    LoogaOverlapCounts(out int groups, out int waitsRemoved);
                    return (groups, waitsRemoved);
                }
#endif
                return default;
            }
        }

        /// <summary>The next jobs do not need each other. They wait for all jobs before the group.</summary>
        public static void Begin(CommandBuffer commands)
        {
#if UNITY_EDITOR_WIN || (UNITY_STANDALONE_WIN && !UNITY_EDITOR)
            s_open = Active;
            if (s_open) commands.IssuePluginEvent(s_event, s_firstEvent);
#endif
        }

        /// <summary>The next jobs of the group wait for its jobs before this mark.</summary>
        public static void Next(CommandBuffer commands)
        {
#if UNITY_EDITOR_WIN || (UNITY_STANDALONE_WIN && !UNITY_EDITOR)
            if (s_open) commands.IssuePluginEvent(s_event, s_firstEvent + NextEvent);
#endif
        }

        /// <summary>Ends the group. The next jobs wait for all jobs of the group.</summary>
        public static void End(CommandBuffer commands)
        {
#if UNITY_EDITOR_WIN || (UNITY_STANDALONE_WIN && !UNITY_EDITOR)
            // A group that began always ends, also when the option changes between the marks.
            if (s_open) commands.IssuePluginEvent(s_event, s_firstEvent + EndEvent);
            s_open = false;
#endif
        }

#if UNITY_EDITOR_WIN || (UNITY_STANDALONE_WIN && !UNITY_EDITOR)
        private static bool Load()
        {
            if (SystemInfo.graphicsDeviceType != GraphicsDeviceType.Direct3D12) return false;

            try
            {
                s_event = LoogaOverlapEvent();
                s_firstEvent = LoogaOverlapFirstEvent();
                return LoogaOverlapState() >= 0;
            }
            catch (Exception exception) when (exception is DllNotFoundException or EntryPointNotFoundException or BadImageFormatException)
            {
                return false;
            }
        }
#endif
    }
}
