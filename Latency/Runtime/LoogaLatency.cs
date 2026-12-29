using System;
using System.Collections.Generic;
using System.Runtime.InteropServices;
using UnityEngine;
using UnityEngine.LowLevel;
using UnityEngine.PlayerLoop;
using UnityEngine.Rendering;

namespace LoogaSoft.Latency
{
    /// <summary>The method that this graphics card has for a short input delay.</summary>
    public enum LoogaLatencyTechnology
    {
        None,
        /// <summary>NVIDIA Reflex Low Latency: GeForce 900 and newer.</summary>
        Reflex,
        /// <summary>AMD Radeon Anti-Lag 2: Radeon RX 5000 and newer.</summary>
        AntiLag
    }

    /// <summary>The modes of <see cref="LoogaLatency"/>.</summary>
    public enum LoogaLatencyMode
    {
        Off,
        On,
        /// <summary>The GPU also keeps its highest clock. Only Reflex has this mode.</summary>
        OnWithBoost
    }

    /// <summary>
    /// Shortens the time from an input to the picture that shows it. The game waits before it reads the input, so finished frames do not
    /// wait for the GPU. The plugin looga_latency asks the graphics driver for the wait (Latency/Plugins/Source~).
    /// It needs a Windows build with Direct3D 12. The editor only shows what the graphics card supports.
    /// </summary>
    public static class LoogaLatency
    {
        /// <summary>The mode before the player makes a choice. NVIDIA asks for On.</summary>
        public const LoogaLatencyMode DefaultMode = LoogaLatencyMode.On;

        private static LoogaLatencyMode s_mode = DefaultMode;

#if UNITY_EDITOR_WIN || (UNITY_STANDALONE_WIN && !UNITY_EDITOR)
        private const string Library = "looga_latency";
        // The events of the plugin.
        private const int RenderStartEvent = 0;
        private const int RenderEndEvent = 1;
        private const int PresentStartEvent = 2;
        private const int PresentEndEvent = 3;
        private const int ReportValues = 8;

        // Null: not loaded yet.
        private static LoogaLatencyTechnology? s_technology;
        private static CommandBuffer s_commands;
        private static IntPtr s_event;
        private static int s_firstEvent;
        // 0: the first wait was not yet.
        private static long s_frame;

        [DllImport(Library, EntryPoint = "LoogaLatencyTechnology")] private static extern int GetTechnology();
        [DllImport(Library)] private static extern void LoogaLatencySetMode(int mode);
        [DllImport(Library)] private static extern void LoogaLatencyStartFrame(ulong frame);
        [DllImport(Library)] private static extern void LoogaLatencyEndSimulation(ulong frame);
        [DllImport(Library)] private static extern int LoogaLatencyFirstEvent();
        [DllImport(Library)] private static extern IntPtr LoogaLatencyEvent();
        [DllImport(Library)] private static extern int LoogaLatencyError();
        [DllImport(Library)] private static extern int LoogaLatencyReport([Out] float[] values);
#endif

        /// <summary>The method of this graphics card.</summary>
        public static LoogaLatencyTechnology Technology
        {
            get
            {
#if UNITY_EDITOR_WIN || (UNITY_STANDALONE_WIN && !UNITY_EDITOR)
                return s_technology ??= FindTechnology();
#else
                return LoogaLatencyTechnology.None;
#endif
            }
        }

        /// <summary>The mode. It does nothing without a <see cref="Technology"/>.</summary>
        public static LoogaLatencyMode Mode
        {
            get => s_mode;
            set
            {
                s_mode = value;
                ApplyMode();
            }
        }

        /// <summary>True when this graphics card has the mode.</summary>
        public static bool IsSupported(LoogaLatencyMode mode)
        {
            return Technology == LoogaLatencyTechnology.Reflex ||
                (Technology == LoogaLatencyTechnology.AntiLag && mode != LoogaLatencyMode.OnWithBoost);
        }

        /// <summary>
        /// The averages of the last 64 frames, for tests and measurements. The times are milliseconds after the start of the frame.
        /// Only Reflex has them.
        /// </summary>
        public static string Report
        {
            get
            {
#if UNITY_EDITOR_WIN || (UNITY_STANDALONE_WIN && !UNITY_EDITOR)
                if (Technology == LoogaLatencyTechnology.None) return "No low latency method.";

                var values = new float[ReportValues];
                int frames = LoogaLatencyReport(values);
                return FormattableString.Invariant($"{Technology} {Mode}, frame {s_frame}, error {LoogaLatencyError()}, {frames} frames: ") +
                    FormattableString.Invariant($"simulation end {values[0]:F2}, render {values[1]:F2} to {values[2]:F2}, ") +
                    FormattableString.Invariant($"present {values[3]:F2} to {values[4]:F2}, driver end {values[5]:F2}, ") +
                    FormattableString.Invariant($"GPU end {values[6]:F2}, GPU frame time {values[7]:F2}");
#else
                return "No low latency method.";
#endif
            }
        }

        private static void ApplyMode()
        {
#if UNITY_EDITOR_WIN || (UNITY_STANDALONE_WIN && !UNITY_EDITOR)
            if (Application.isEditor || Technology == LoogaLatencyTechnology.None) return;

            LoogaLatencySetMode((int)s_mode);
#endif
        }

#if UNITY_EDITOR_WIN || (UNITY_STANDALONE_WIN && !UNITY_EDITOR)
        private static LoogaLatencyTechnology FindTechnology()
        {
            if (SystemInfo.graphicsDeviceType != GraphicsDeviceType.Direct3D12) return LoogaLatencyTechnology.None;

            try
            {
                return (LoogaLatencyTechnology)GetTechnology();
            }
            catch (Exception exception) when (exception is DllNotFoundException or EntryPointNotFoundException)
            {
                return LoogaLatencyTechnology.None;
            }
        }

        #region Frame
        [RuntimeInitializeOnLoadMethod(RuntimeInitializeLoadType.AfterAssembliesLoaded)]
        private static void Install()
        {
            if (Application.isEditor || Technology == LoogaLatencyTechnology.None) return;

            s_commands = new CommandBuffer { name = "Looga Latency" };
            s_event = LoogaLatencyEvent();
            s_firstEvent = LoogaLatencyFirstEvent();
            ApplyMode();

            PlayerLoopSystem loop = PlayerLoop.GetCurrentPlayerLoop();
            if (AddSteps(ref loop))
            {
                PlayerLoop.SetPlayerLoop(loop);
            }
            else
            {
                Debug.LogWarning("Looga Latency does not know the frame of this Unity version. Low latency is off.");
                LoogaLatencySetMode((int)LoogaLatencyMode.Off);
            }
        }

        // The wait is the last step of a frame. Windows gives the new input to Unity directly after it.
        internal static bool AddSteps(ref PlayerLoopSystem loop)
        {
            int phase = FindStep(loop.subSystemList, typeof(PostLateUpdate));
            if (phase < 0) return false;

            PlayerLoopSystem[] steps = loop.subSystemList[phase].subSystemList;
            int render = FindStep(steps, typeof(PostLateUpdate.FinishFrameRendering));
            int present = FindStep(steps, typeof(PostLateUpdate.PresentAfterDraw));
            if (render < 0 || present < render) return false;

            var newSteps = new List<PlayerLoopSystem>(steps);
            newSteps.Add(CreateStep(StartFrame));
            newSteps.Insert(present + 1, CreateStep(EndPresent));
            newSteps.Insert(present, CreateStep(EndRender));
            newSteps.Insert(render, CreateStep(StartRender));
            loop.subSystemList[phase].subSystemList = newSteps.ToArray();
            return true;
        }

        private static int FindStep(PlayerLoopSystem[] steps, Type type)
        {
            return steps != null ? Array.FindIndex(steps, step => step.type == type) : -1;
        }

        private static PlayerLoopSystem CreateStep(PlayerLoopSystem.UpdateFunction function)
        {
            return new PlayerLoopSystem { type = typeof(LoogaLatency), updateDelegate = function };
        }

        private static void StartFrame()
        {
            s_frame++;
            LoogaLatencyStartFrame((ulong)s_frame);
        }

        private static void StartRender()
        {
            if (s_frame == 0) return;

            LoogaLatencyEndSimulation((ulong)s_frame);
            Mark(RenderStartEvent);
        }

        private static void EndRender()
        {
            Mark(RenderEndEvent, PresentStartEvent);
        }

        private static void EndPresent()
        {
            Mark(PresentEndEvent);
        }

        // The render thread runs the marks in the same order as the drawing and the present of Unity. Only Reflex uses them.
        private static void Mark(int first, int second = -1)
        {
            if (s_frame == 0 || Technology != LoogaLatencyTechnology.Reflex) return;

            s_commands.Clear();
            s_commands.IssuePluginEventAndData(s_event, s_firstEvent + first, (IntPtr)s_frame);
            if (second >= 0) s_commands.IssuePluginEventAndData(s_event, s_firstEvent + second, (IntPtr)s_frame);
            Graphics.ExecuteCommandBuffer(s_commands);
        }
        #endregion
#endif
    }
}
