using System;
using System.IO;
using UnityEngine;

namespace LoogaSoft.VirtualGeometry
{
    /// <summary>
    /// Safe mode after a crash while virtual geometry starts. While virtual geometry draws its first frames in a session,
    /// a marker file stays on disk. It goes when virtual geometry drew for <see cref="StartFrames"/> frames and
    /// <see cref="StartSeconds"/> seconds, or at a clean quit. A marker that a later session finds means that a session
    /// ended while virtual geometry started (a GPU hang, a driver reset or a system crash). Virtual geometry is then off
    /// (<see cref="VgScene.IsSupported"/> is false, so its content draws as meshes) until <see cref="TurnBackOn"/>. The
    /// editor keeps the files in the project's Library folder, a player in <see cref="Application.persistentDataPath"/>.
    /// </summary>
    public static class VgSafeMode
    {
        /// <summary>
        /// The frames that virtual geometry draws before its start counts as safe. A start crash comes in the first frames
        /// (first uploads, list growth); a short window keeps unrelated crashes of an idle editor out of it.
        /// </summary>
        public const int StartFrames = 60;

        /// <summary>The seconds that virtual geometry draws before its start counts as safe.</summary>
        public const float StartSeconds = 10f;

        private const string GuardFile = "StartGuard.txt";
        private const string SafeModeFile = "SafeMode.txt";

        private static bool s_Read;
        private static bool s_Active;
        private static string s_Reason;
        // The start window of this script domain: open after the marker was written, passed after it was deleted.
        private static bool s_Guarding;
        private static bool s_Passed;
        private static int s_Frames;
        private static int s_LastFrame = -1;
        private static float s_FirstTime;

        /// <summary>True when virtual geometry is off because a session ended while it started.</summary>
        public static bool Active
        {
            get
            {
                Read();
                return s_Active;
            }
        }

        /// <summary>Why safe mode is on, or null.</summary>
        public static string Reason
        {
            get
            {
                Read();
                return s_Reason;
            }
        }

        /// <summary>The folder of the marker files.</summary>
        public static string Folder => FolderOverride ?? (Application.isEditor
            ? Path.Combine(Path.GetDirectoryName(Application.dataPath) ?? ".", "Library", "LoogaVirtualGeometry")
            : Path.Combine(Application.persistentDataPath, "LoogaVirtualGeometry"));

        // Tests use their own folder.
        internal static string FolderOverride;

        /// <summary>
        /// Ends safe mode. Content that loads after this call draws as virtual geometry again; content that is already
        /// loaded keeps meshes until it loads again (the editor reloads its scripts for that).
        /// </summary>
        public static void TurnBackOn()
        {
            Read();
            TryDelete(Path.Combine(Folder, SafeModeFile));
            s_Active = false;
            s_Reason = null;
        }

        /// <summary>
        /// Call once for each frame in which virtual geometry draws content. Opens the start window (writes the marker)
        /// on the first frame of the script domain and closes it (deletes the marker) after the start frames and seconds.
        /// </summary>
        internal static void FrameDrawn()
        {
            if (s_Passed || Active) return;

            // The rendered frame count also advances in an edit mode editor.
            int frame = Time.renderedFrameCount;
            if (frame == s_LastFrame) return;

            s_LastFrame = frame;
            if (!s_Guarding)
            {
                s_Guarding = true;
                s_FirstTime = Time.realtimeSinceStartup;
                TryWrite(Path.Combine(Folder, GuardFile), ProcessKey());
                return;
            }
            if (++s_Frames < StartFrames || Time.realtimeSinceStartup - s_FirstTime < StartSeconds) return;

            s_Passed = true;
            TryDelete(Path.Combine(Folder, GuardFile));
        }

        /// <summary>A clean quit ends the start window: the marker goes.</summary>
        internal static void CleanQuit()
        {
            if (!s_Guarding || s_Passed) return;

            s_Passed = true;
            TryDelete(Path.Combine(Folder, GuardFile));
        }

        // Reads the files once for each script domain.
        private static void Read()
        {
            if (s_Read) return;

            s_Read = true;
            Application.quitting += CleanQuit;
            string folder = Folder;
            string safeMode = Path.Combine(folder, SafeModeFile);
            string guard = Path.Combine(folder, GuardFile);
            if (File.Exists(safeMode))
            {
                s_Active = true;
                s_Reason = TryRead(safeMode);
                return;
            }
#if UNITY_EDITOR
            // An asset import worker is another process beside the editor: the live marker of the editor is no crash.
            if (UnityEditor.AssetDatabase.IsAssetImportWorkerProcess()) return;
#endif
            string owner = TryRead(guard);
            // A marker of this process is the start window before a script reload in the editor, not a crash.
            if (owner == null || owner == ProcessKey()) return;

            s_Active = true;
            s_Reason = "The session of " + File.GetLastWriteTime(guard).ToString("yyyy-MM-dd HH:mm") + " ended while " +
                "virtual geometry started to draw (a GPU hang, a driver reset or a system crash).";
            TryWrite(safeMode, s_Reason);
            TryDelete(guard);
            Debug.LogWarning("Looga virtual geometry is in safe mode: " + s_Reason + " Its content draws as meshes. " +
                "Turn it back on with VgSafeMode.TurnBackOn (editor: LoogaSoft/Graphics Pro/Virtual Geometry/Turn Safe " +
                "Mode Off).");
        }

        // The process id and start time: a new process, or a reused id, gives another key.
        private static string ProcessKey()
        {
            try
            {
                using System.Diagnostics.Process process = System.Diagnostics.Process.GetCurrentProcess();
                return process.Id + " " + process.StartTime.ToUniversalTime().Ticks;
            }
            catch (Exception)
            {
                return "unknown";
            }
        }

        private static string TryRead(string path)
        {
            try
            {
                return File.Exists(path) ? File.ReadAllText(path) : null;
            }
            catch (IOException)
            {
                return null;
            }
            catch (UnauthorizedAccessException)
            {
                return null;
            }
        }

        private static void TryWrite(string path, string text)
        {
            try
            {
                Directory.CreateDirectory(Path.GetDirectoryName(path) ?? ".");
                File.WriteAllText(path, text);
            }
            catch (IOException exception)
            {
                Debug.LogWarning("Looga virtual geometry cannot write its safe mode file " + path + ": " + exception.Message);
            }
            catch (UnauthorizedAccessException exception)
            {
                Debug.LogWarning("Looga virtual geometry cannot write its safe mode file " + path + ": " + exception.Message);
            }
        }

        private static void TryDelete(string path)
        {
            try
            {
                if (File.Exists(path)) File.Delete(path);
            }
            catch (IOException)
            {
            }
            catch (UnauthorizedAccessException)
            {
            }
        }

        // Tests: forget the state of this domain, so the next access reads the files again.
        internal static void ResetForTests()
        {
            s_Read = false;
            s_Active = false;
            s_Reason = null;
            s_Guarding = false;
            s_Passed = false;
            s_Frames = 0;
            s_LastFrame = -1;
            Application.quitting -= CleanQuit;
        }
    }
}
