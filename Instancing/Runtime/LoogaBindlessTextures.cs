using System;
using System.Collections.Generic;
using System.Runtime.InteropServices;
using UnityEngine;
using UnityEngine.Experimental.Rendering;
using UnityEngine.Rendering;

namespace LoogaSoft.Instancing
{
    /// <summary>
    /// A permanent list of textures on the GPU. A compute shader with <c>#pragma use_dxc</c> can read any texture of the list by its number, so
    /// one job can take the pixels of many materials (LoogaVgManyMaterials.hlsl). Unity 6 has no such list: the plugin looga_bindless adds it
    /// (Instancing/Plugins/Source~). It needs Windows and Direct3D 12, and the editor or the built game must start with the plugin.
    /// </summary>
    /// <remarks>
    /// Order in each command buffer: <see cref="Refresh"/>, <see cref="Begin"/>, the jobs with <see cref="Bind"/>, <see cref="End"/>. A job that
    /// reads the list must be between Begin and End. A group of <see cref="LoogaGpuOverlap"/> must contain all of Begin to End or nothing of it,
    /// and Refresh stays outside. After a problem <see cref="Supported"/> is false for the rest of the session: use the normal jobs then.
    /// </remarks>
    public static class LoogaBindlessTextures
    {
        // Numbers 1 to Capacity - 1. Number 0 has no texture and reads zero.
        private const int Capacity = 4096;
        private static readonly int SlotsId = Shader.PropertyToID("_LoogaBindlessSlots");
        private static readonly int BaseId = Shader.PropertyToID("_LoogaBindlessBase");

        private sealed class Entry
        {
            public Texture2D Texture;
            public int Format;
            public int Users;
            // True: the plugin does not know the texture or its format yet.
            public bool Waiting;
            // How often the plugin did not find the texture.
            public int Misses;
        }

        private static readonly Dictionary<Texture2D, int> Numbers = new();
        private static readonly Entry[] Entries = new Entry[Capacity];
        private static readonly Stack<int> FreeNumbers = new();
        private static readonly List<int> Changed = new();
        private static int s_nextNumber = 1;
        private static GraphicsBuffer s_slots;
        private static IntPtr s_slotsPointer;

#if UNITY_EDITOR_WIN || (UNITY_STANDALONE_WIN && !UNITY_EDITOR)
        private const string Library = "looga_bindless";
        private const int BeginEvent = 1;
        private const int EndEvent = 2;
        private const int ForgetEvent = 3;
        private const int ResetEvent = 4;
        private const int FindEvent = 5;
        // Mip streaming can replace a texture between the two threads. After so many misses, Unity gives the texture to the plugin itself.
        private const int MaximumMisses = 3;
        // The numbers of LoogaBindlessStats.
        private const int DroppedCount = 1;
        private const int LastReason = 2;
        private const int PipelineFailures = 6;
        private const int ErrorCount = 10;
        private const int StatCount = 12;

        private static readonly int[] Counts = new int[StatCount];
        // Null: not loaded yet.
        private static bool? s_loaded;
        private static bool s_stopped;
        private static int s_misses;
        private static int s_nextCheck = 1;
        private static int s_firstEvent;
        private static IntPtr s_event;
        private static IntPtr s_textureEvent;

        [DllImport(Library)] private static extern int LoogaBindlessFirstEvent();
        [DllImport(Library)] private static extern IntPtr LoogaBindlessEvent();
        [DllImport(Library)] private static extern IntPtr LoogaBindlessTextureEvent();
        [DllImport(Library)] private static extern void LoogaBindlessWant(int number, int format, IntPtr resource);
        [DllImport(Library)] private static extern int LoogaBindlessLost();
        [DllImport(Library)] private static extern int LoogaBindlessHighestId();
        [DllImport(Library)] private static extern int LoogaBindlessBase();
        [DllImport(Library)] private static extern void LoogaBindlessStats([Out] int[] values);
        [DllImport(Library)] private static extern int LoogaBindlessCrossed();
        [DllImport(Library)] private static extern double LoogaBindlessRefreshMicroseconds();
#endif

        /// <summary>True when the plugin works and had no problem in this session.</summary>
        public static bool Supported
        {
            get
            {
#if UNITY_EDITOR_WIN || (UNITY_STANDALONE_WIN && !UNITY_EDITOR)
                s_loaded ??= Load();
                if (!s_loaded.Value || s_stopped || LoogaBindlessBase() == 0) return false;

                LoogaBindlessStats(Counts);
                int crossed = LoogaBindlessCrossed();
                if (Counts[DroppedCount] + Counts[PipelineFailures] + Counts[ErrorCount] + crossed == 0) return true;

                s_stopped = true;
                Debug.LogWarning($"Looga texture list stopped: {Report}. Each material has its own job again.");
#endif
                return false;
            }
        }

        /// <summary>The counts of the plugin since the start of Unity, for tests and measurements.</summary>
        public static string Report
        {
            get
            {
#if UNITY_EDITOR_WIN || (UNITY_STANDALONE_WIN && !UNITY_EDITOR)
                s_loaded ??= Load();
                if (!s_loaded.Value) return "not available (the program must start with the plugin and use Direct3D 12)";

                LoogaBindlessStats(Counts);
                return $"jobs {Counts[0]}, dropped {Counts[DroppedCount]}, last reason {Counts[LastReason]}, heaps {Counts[3]}, old heaps {Counts[4]}, " +
                       $"pipelines {Counts[5]}, pipeline failures {Counts[PipelineFailures]}, texture changes {Counts[7]}, waiting {Counts[8]}, " +
                       $"missing {Counts[9]}, errors {Counts[ErrorCount]}, crossed {LoogaBindlessCrossed()}, textures {Numbers.Count}, " +
                       $"refreshes {Counts[11]} of {LoogaBindlessRefreshMicroseconds():F0} us, misses {s_misses}, highest id {LoogaBindlessHighestId()}";
#else
                return "not available";
#endif
            }
        }

        /// <summary>
        /// Puts a texture into the list. Returns its number, or 0 for a texture that the list cannot take. Each call needs a
        /// <see cref="Release"/>.
        /// </summary>
        public static int Acquire(Texture2D texture)
        {
            if (texture == null) return 0;

            if (Numbers.TryGetValue(texture, out int number))
            {
                Entries[number].Users++;
                return number;
            }
            int format = GetFormat(texture.graphicsFormat);
            if (format == 0) return 0;

            if (!FreeNumbers.TryPop(out number))
            {
                if (s_nextNumber == Capacity) return 0;

                number = s_nextNumber++;
            }
            Entries[number] = new Entry { Texture = texture, Format = format, Users = 1, Waiting = true };
            Numbers[texture] = number;
            Changed.Add(number);
            return number;
        }

        /// <summary>Ends one use of a number from <see cref="Acquire"/>.</summary>
        public static void Release(int number)
        {
            Entry entry = Entries[number];
            if (entry == null || --entry.Users > 0) return;

            // The key also works when the texture is destroyed.
            Numbers.Remove(entry.Texture);
            Entries[number] = null;
            FreeNumbers.Push(number);
            Changed.Add(number);
        }

        /// <summary>
        /// Brings the list up to date, in each command buffer before <see cref="Begin"/>. Mip streaming replaces the GPU resource of a texture,
        /// and other work leaves the textures in other states.
        /// </summary>
        public static void Refresh(CommandBuffer commands)
        {
#if UNITY_EDITOR_WIN || (UNITY_STANDALONE_WIN && !UNITY_EDITOR)
            if (s_slots == null)
            {
                s_slots = new GraphicsBuffer(GraphicsBuffer.Target.Structured, Capacity, 4) { name = "Looga Bindless Slots" };
                s_slots.SetData(new uint[Capacity]);
                s_slotsPointer = s_slots.GetNativeBufferPtr();
#if UNITY_EDITOR
                UnityEditor.AssemblyReloadEvents.beforeAssemblyReload += Dispose;
#else
                Application.quitting += Dispose;
#endif
                commands.IssuePluginEventAndData(s_event, s_firstEvent + ResetEvent, IntPtr.Zero);
            }
            CheckNextFormat();
            CheckLost();
            foreach (int number in Changed)
            {
                Entry entry = Entries[number];
                if (entry == null || entry.Texture == null)
                {
                    commands.IssuePluginEventAndData(s_event, s_firstEvent + ForgetEvent, (IntPtr)number);
                }
                else if (entry.Waiting)
                {
                    entry.Waiting = false;
                    if (entry.Misses < MaximumMisses)
                    {
                        LoogaBindlessWant(number, entry.Format, entry.Texture.GetNativeTexturePtr());
                        commands.IssuePluginEventAndData(s_event, s_firstEvent + FindEvent, (IntPtr)number);
                    }
                    else
                    {
                        // It always works, but Unity 6.7 writes "Invalid texture format" to the console for a compressed texture.
                        commands.IssuePluginCustomTextureUpdateV2(s_textureEvent, entry.Texture, (uint)(number | entry.Format << 16));
                    }
                }
            }
            Changed.Clear();
            commands.IssuePluginEventAndData(s_event, s_firstEvent, s_slotsPointer);
#endif
        }

        /// <summary>The jobs until <see cref="End"/> can read the list.</summary>
        public static void Begin(CommandBuffer commands)
        {
#if UNITY_EDITOR_WIN || (UNITY_STANDALONE_WIN && !UNITY_EDITOR)
            commands.IssuePluginEventAndData(s_event, s_firstEvent + BeginEvent, IntPtr.Zero);
#endif
        }

        /// <summary>Ends the jobs that read the list.</summary>
        public static void End(CommandBuffer commands)
        {
#if UNITY_EDITOR_WIN || (UNITY_STANDALONE_WIN && !UNITY_EDITOR)
            commands.IssuePluginEventAndData(s_event, s_firstEvent + EndEvent, IntPtr.Zero);
#endif
        }

        /// <summary>Gives a kernel the places of the textures.</summary>
        public static void Bind(CommandBuffer commands, ComputeShader shader, int kernel)
        {
#if UNITY_EDITOR_WIN || (UNITY_STANDALONE_WIN && !UNITY_EDITOR)
            commands.SetComputeBufferParam(shader, kernel, SlotsId, s_slots);
            commands.SetComputeIntParam(shader, BaseId, LoogaBindlessBase());
#endif
        }

        // The DXGI format of the texture views, or 0. Unity stores RGB textures with an alpha channel.
        private static int GetFormat(GraphicsFormat format)
        {
            return format switch
            {
                GraphicsFormat.R16G16B16A16_SFloat => 10,
                GraphicsFormat.R8G8B8A8_UNorm or GraphicsFormat.R8G8B8_UNorm => 28,
                GraphicsFormat.R8G8B8A8_SRGB or GraphicsFormat.R8G8B8_SRGB => 29,
                GraphicsFormat.R8G8_UNorm => 49,
                GraphicsFormat.R8_UNorm => 61,
                GraphicsFormat.RGBA_DXT1_UNorm => 71,
                GraphicsFormat.RGBA_DXT1_SRGB => 72,
                GraphicsFormat.RGBA_DXT3_UNorm => 74,
                GraphicsFormat.RGBA_DXT3_SRGB => 75,
                GraphicsFormat.RGBA_DXT5_UNorm => 77,
                GraphicsFormat.RGBA_DXT5_SRGB => 78,
                GraphicsFormat.R_BC4_UNorm => 80,
                GraphicsFormat.RG_BC5_UNorm => 83,
                GraphicsFormat.B8G8R8A8_UNorm => 87,
                GraphicsFormat.B8G8R8A8_SRGB => 91,
                GraphicsFormat.RGB_BC6H_UFloat => 95,
                GraphicsFormat.RGBA_BC7_UNorm => 98,
                GraphicsFormat.RGBA_BC7_SRGB => 99,
                _ => 0
            };
        }

#if UNITY_EDITOR_WIN || (UNITY_STANDALONE_WIN && !UNITY_EDITOR)
        // An import can change the format of a texture. One texture in each frame; until then its place reads zero (the plugin checks the format).
        private static void CheckNextFormat()
        {
            s_nextCheck = s_nextCheck + 1 < s_nextNumber ? s_nextCheck + 1 : 1;
            Entry entry = Entries[s_nextCheck];
            if (entry == null || entry.Texture == null) return;

            int format = GetFormat(entry.Texture.graphicsFormat);
            if (format == 0 || format == entry.Format) return;

            entry.Format = format;
            entry.Waiting = true;
            Changed.Add(s_nextCheck);
        }

        // The textures that the plugin did not find in the last frames. Until the next try their places read zero.
        private static void CheckLost()
        {
            for (int number = LoogaBindlessLost(); number >= 0; number = LoogaBindlessLost())
            {
                Entry entry = number < Capacity ? Entries[number] : null;
                if (entry == null) continue;

                s_misses++;
                entry.Misses++;
                entry.Waiting = true;
                Changed.Add(number);
            }
        }

        private static bool Load()
        {
            if (SystemInfo.graphicsDeviceType != GraphicsDeviceType.Direct3D12) return false;

            try
            {
                s_firstEvent = LoogaBindlessFirstEvent();
                s_event = LoogaBindlessEvent();
                s_textureEvent = LoogaBindlessTextureEvent();
                // An old plugin does not have it.
                LoogaBindlessHighestId();
                return s_firstEvent >= 0;
            }
            catch (Exception exception) when (exception is DllNotFoundException or EntryPointNotFoundException or BadImageFormatException)
            {
                return false;
            }
        }

        private static void Dispose()
        {
#if UNITY_EDITOR
            UnityEditor.AssemblyReloadEvents.beforeAssemblyReload -= Dispose;
#else
            // A frame after this must not make the buffer again: a built game can hang at its end with buffers that are not disposed.
            Application.quitting -= Dispose;
            s_stopped = true;
#endif
            s_slots?.Dispose();
            s_slots = null;
        }
#endif
    }
}
