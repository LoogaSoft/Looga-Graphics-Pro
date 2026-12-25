using System;
using System.Collections.Generic;
using Unity.Profiling;
using UnityEditor;
using UnityEngine;

namespace LoogaSoft.GraphicsOptions.Editor
{
    /// <summary>
    /// Measures the GPU time of the Game view camera in the editor: it renders the Game view again and again for a short
    /// time and takes the median. The editor draws no frames by itself while nothing changes, so it has no useful frame
    /// rate in Edit mode.
    /// </summary>
    internal sealed class GameViewGpuTimer : IDisposable
    {
        private const string CameraMarker = "UniversalRenderPipeline.RenderSingleCameraInternal: ";
        private const int SkippedSamples = 20;
        private const int WantedSamples = 45;
        private const double LimitSeconds = 8.0;

        private ProfilerRecorder _recorder;
        private EditorWindow _gameView;
        private double _startTime;

        /// <summary>The camera name and size of the last measurement.</summary>
        public string CameraDescription { get; private set; } = string.Empty;
        /// <summary>True while a measurement runs.</summary>
        public bool IsRunning { get; private set; }
        /// <summary>The GPU milliseconds of the last measurement (0 = none), and of the one before it.</summary>
        public double Milliseconds { get; private set; }
        public double PreviousMilliseconds { get; private set; }
        /// <summary>Why the last measurement has no result, or an empty text.</summary>
        public string Problem { get; private set; } = string.Empty;
        /// <summary>Raised when a measurement starts and ends.</summary>
        public event Action Changed;

        public void Start()
        {
            Stop();
            Problem = string.Empty;
            Camera camera = FindGameCamera();
            _gameView = FindGameView();
            if (camera == null || _gameView == null)
            {
                Problem = "Open the Game view and add a camera to measure.";
                Changed?.Invoke();
                return;
            }

            CameraDescription = $"{camera.pixelWidth} x {camera.pixelHeight}";
            _recorder = ProfilerRecorder.StartNew(ProfilerCategory.Render, CameraMarker + camera.name, SkippedSamples + WantedSamples,
                ProfilerRecorderOptions.GpuRecorder | ProfilerRecorderOptions.SumAllSamplesInFrame);
            _startTime = EditorApplication.timeSinceStartup;
            IsRunning = true;
            EditorApplication.update += Tick;
            Changed?.Invoke();
        }

        public void Dispose()
        {
            Stop();
        }

        private void Stop()
        {
            EditorApplication.update -= Tick;
            if (_recorder.Valid)
            {
                _recorder.Dispose();
            }
            IsRunning = false;
        }

        private void Tick()
        {
            bool timedOut = EditorApplication.timeSinceStartup - _startTime > LimitSeconds;
            if (_gameView != null && !timedOut && (!_recorder.Valid || _recorder.Count < SkippedSamples + WantedSamples))
            {
                _gameView.Repaint();
                return;
            }

            // The first frames after a change still load data or compile shaders, so they do not count.
            // Count can be larger than the number of samples that the recorder keeps.
            var samples = new List<long>();
            int sampleCount = _recorder.Valid ? Math.Min(_recorder.Count, _recorder.Capacity) : 0;
            for (int index = SkippedSamples; index < sampleCount; index++)
            {
                long value = _recorder.GetSample(index).Value;
                if (value > 0) samples.Add(value);
            }
            Stop();
            if (samples.Count > 0)
            {
                samples.Sort();
                PreviousMilliseconds = Milliseconds;
                Milliseconds = samples[samples.Count / 2] / 1e6;
            }
            else
            {
                Problem = "No GPU time. Bring the Game view to the front and measure again.";
            }
            Changed?.Invoke();
        }

        private static Camera FindGameCamera()
        {
            if (Camera.main != null && Camera.main.isActiveAndEnabled) return Camera.main;

            foreach (Camera camera in Camera.allCameras)
            {
                if (camera.cameraType == CameraType.Game && camera.targetTexture == null) return camera;
            }
            return null;
        }

        // The Game view class is internal to the editor, so the window is found by its type name.
        private static EditorWindow FindGameView()
        {
            foreach (EditorWindow window in Resources.FindObjectsOfTypeAll<EditorWindow>())
            {
                if (window.GetType().FullName == "UnityEditor.GameView") return window;
            }
            return null;
        }
    }
}
