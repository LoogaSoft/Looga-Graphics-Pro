using UnityEngine;

namespace LoogaSoft.Shadows
{
    /// <summary>
    /// Read-only information about the latest package-owned directional shadow render.
    /// </summary>
    public static class LoogaShadowRuntimeDiagnostics
    {
        public static bool IsRendering { get; private set; }
        public static int OutputWidth { get; private set; }
        public static int OutputHeight { get; private set; }
        public static int AtlasResolution { get; private set; }
        public static int ClipmapCount { get; private set; }
        // The finest levels with an engine split. Renderers that the GPU caster scene does not draw cast shadows only
        // into these levels.
        public static int EngineSplitLevels { get; private set; }
        public static int LastRenderedFrame { get; private set; } = -1;
        // Object.name allocates, so the names are read only when a debugger asks for them.
        public static string LastCameraName => _lastCamera ? _lastCamera.name : string.Empty;
        public static string MainLightName => _mainLight ? _mainLight.name : string.Empty;
        public static string SettingsSource { get; private set; } = string.Empty;
        public static LoogaShadowDebugView DebugView { get; private set; }
        private static Camera _lastCamera;
        private static Light _mainLight;

        internal static void RecordCamera(
            Camera camera,
            int width,
            int height,
            int atlasResolution,
            int clipmapCount,
            int engineSplitLevels,
            LoogaShadowDebugView debugView,
            Light mainLight,
            string settingsSource)
        {
            IsRendering = true;
            OutputWidth = width;
            OutputHeight = height;
            AtlasResolution = atlasResolution;
            ClipmapCount = clipmapCount;
            EngineSplitLevels = engineSplitLevels;
            LastRenderedFrame = UnityEngine.Time.frameCount;
            _lastCamera = camera;
            _mainLight = mainLight;
            SettingsSource = settingsSource ?? string.Empty;
            DebugView = debugView;
        }

        internal static void Reset()
        {
            IsRendering = false;
            OutputWidth = 0;
            OutputHeight = 0;
            AtlasResolution = 0;
            ClipmapCount = 0;
            EngineSplitLevels = 0;
            LastRenderedFrame = -1;
            _lastCamera = null;
            _mainLight = null;
            SettingsSource = string.Empty;
            DebugView = LoogaShadowDebugView.Off;
        }
    }
}
