using System;
using System.Collections.Generic;
using System.Runtime.InteropServices;
using UnityEngine;
using UnityEngine.Rendering;

namespace LoogaSoft.Instancing
{
    /// <summary>
    /// Exact GPU times of a frame: the start and the end of each profiler marker with GPU work, also those of Unity. The time
    /// between two marks shows work without a marker and waits. The plugin looga_gpu_overlap writes the times
    /// (Instancing/Plugins/Source~/looga_gpu_timeline.cpp).
    /// </summary>
    /// <remarks>
    /// It needs Windows, Direct3D 12, a render thread, and the editor or a development build. It has no cost until <see cref="Start"/>.
    /// Work on the compute queue has no time here: its marks show only where Unity recorded it.
    /// Unity 6.7: URP gives a build the names of its render graph passes only with the define UNITY_INCLUDE_INSTRUMENTATION
    /// (managed code variant "Instrumented").
    /// </remarks>
    public static class LoogaGpuTimeline
    {
        /// <summary>One start or end of a marker.</summary>
        public readonly struct Mark
        {
            public readonly string Name;
            public readonly bool IsEnd;
            /// <summary>The thread that recorded the mark. The start and the end of a marker have the same thread.</summary>
            public readonly int Thread;
            /// <summary>Milliseconds from the first mark of the frame.</summary>
            public readonly double Milliseconds;

            internal Mark(string name, bool isEnd, int thread, double milliseconds)
            {
                Name = name;
                IsEnd = isEnd;
                Thread = thread;
                Milliseconds = milliseconds;
            }
        }

#if UNITY_EDITOR_WIN || (UNITY_STANDALONE_WIN && !UNITY_EDITOR)
        private const string Library = "looga_gpu_overlap";
        private const int MaximumMarks = 8192;

        // The layout of Mark in the plugin.
        [StructLayout(LayoutKind.Sequential)]
        private struct NativeMark
        {
            public double milliseconds;
            public IntPtr name;
            public int kind;
            public int thread;
        }

        private static NativeMark[] s_marks;
        // Marker names stay in memory for the whole session.
        private static readonly Dictionary<IntPtr, string> s_names = new();
        private static IntPtr s_event;
        private static int s_frameEvent;

        [DllImport(Library)] [return: MarshalAs(UnmanagedType.I1)]
        private static extern bool LoogaTimelineEnable([MarshalAs(UnmanagedType.I1)] bool enable);
        [DllImport(Library)] private static extern int LoogaTimelineFrameEvent();
        [DllImport(Library)] private static extern IntPtr LoogaTimelineEvent();
        [DllImport(Library)] private static extern int LoogaTimelineRead([Out] NativeMark[] marks, int capacity, out int frame,
            out int lost);
#endif

        /// <summary>True between <see cref="Start"/> and <see cref="Stop"/>.</summary>
        public static bool Running { get; private set; }

        /// <summary>Starts the recording. Call <see cref="NextFrame"/> once in each frame after it.</summary>
        /// <returns>False when this system or this build cannot record.</returns>
        public static bool Start()
        {
#if UNITY_EDITOR_WIN || (UNITY_STANDALONE_WIN && !UNITY_EDITOR)
            if (Running) return true;
            // Only the render thread adds marks, so rendering needs a thread of its own. SystemInfo.graphicsMultiThreaded is
            // false with split graphics jobs, so the mode decides.
            if (SystemInfo.graphicsDeviceType != GraphicsDeviceType.Direct3D12 || !Debug.isDebugBuild ||
                SystemInfo.renderingThreadingMode is RenderingThreadingMode.Direct or RenderingThreadingMode.SingleThreaded
                    or RenderingThreadingMode.NativeGraphicsJobsWithoutRenderThread)
            {
                return false;
            }

            try
            {
                s_event = LoogaTimelineEvent();
                s_frameEvent = LoogaTimelineFrameEvent();
                Running = LoogaTimelineEnable(true);
            }
            catch (Exception exception) when (exception is DllNotFoundException or EntryPointNotFoundException or BadImageFormatException)
            {
                return false;
            }
            s_marks ??= new NativeMark[MaximumMarks];
#endif
            return Running;
        }

        /// <summary>Stops the recording.</summary>
        public static void Stop()
        {
#if UNITY_EDITOR_WIN || (UNITY_STANDALONE_WIN && !UNITY_EDITOR)
            if (Running) LoogaTimelineEnable(false);
#endif
            Running = false;
        }

        /// <summary>Ends the frame of the timeline and starts the next one. Call it outside of the rendering, such as in Update.</summary>
        public static void NextFrame()
        {
#if UNITY_EDITOR_WIN || (UNITY_STANDALONE_WIN && !UNITY_EDITOR)
            if (Running) GL.IssuePluginEvent(s_event, s_frameEvent);
#endif
        }

        /// <summary>Reads the newest complete frame. It is a few frames old.</summary>
        /// <param name="marks">Gets the marks. Sort them by time: several threads record them.</param>
        /// <param name="lost">Marks that did not fit.</param>
        /// <returns>The number of the frame, 0 before the first one.</returns>
        public static int Read(List<Mark> marks, out int lost)
        {
            marks.Clear();
            lost = 0;
#if UNITY_EDITOR_WIN || (UNITY_STANDALONE_WIN && !UNITY_EDITOR)
            if (!Running) return 0;

            int count = LoogaTimelineRead(s_marks, s_marks.Length, out int frame, out lost);
            for (int index = 0; index < count; index++)
            {
                NativeMark mark = s_marks[index];
                if (!s_names.TryGetValue(mark.name, out string name))
                {
                    name = Marshal.PtrToStringAnsi(mark.name) ?? "";
                    s_names.Add(mark.name, name);
                }
                marks.Add(new Mark(name, mark.kind == 1, mark.thread, mark.milliseconds));
            }
            return frame;
#else
            return 0;
#endif
        }
    }
}
