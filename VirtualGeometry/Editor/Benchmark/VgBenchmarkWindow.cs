using System;
using System.Text;
using UnityEditor;
using UnityEngine;

namespace LoogaSoft.VirtualGeometry.Editor
{
    /// <summary>
    /// The window of the virtual geometry benchmark: runs the standard cases on the procedural content, saves results
    /// and baselines, compares against the baseline, checks the noise with an A/A comparison and checks images.
    /// </summary>
    public sealed class VgBenchmarkWindow : EditorWindow
    {
        [SerializeField] private int _repeats = VgBenchmarkSession.DefaultRepeats;
        [SerializeField] private int _runs = VgBenchmarkSession.DefaultRuns;
        [SerializeField] private int _rounds = 4;
        [SerializeField] private string _label = string.Empty;
        [SerializeField] private string _report = string.Empty;
        [SerializeField] private Vector2 _scroll;

        private VgBenchmarkResult _last;

        [MenuItem("LoogaSoft/Graphics Pro/Virtual Geometry/Benchmark", priority = 24)]
        private static void Open()
        {
            GetWindow<VgBenchmarkWindow>("VG Benchmark");
        }

        private void OnGUI()
        {
            EditorGUILayout.HelpBox("Runs in hidden cameras with its own scene: the open scene does not change. For " +
                "stable numbers, close other GPU work and keep the editor in front. A run takes about 15 seconds.",
                MessageType.Info);
            _repeats = Mathf.Clamp(EditorGUILayout.IntField(new GUIContent("Repeats", "Recorded repeats in one run."),
                _repeats), 1, 200);
            _runs = Mathf.Clamp(EditorGUILayout.IntField(new GUIContent("Runs", "Runs of each stage; the result is " +
                "their median."), _runs), 1, 21);
            _rounds = Mathf.Clamp(EditorGUILayout.IntField(new GUIContent("A/A rounds", "Interleaved rounds of the " +
                "noise check."), _rounds), 2, 20);
            _label = EditorGUILayout.TextField(new GUIContent("Label", "Added to the result file name."), _label);

            using (new EditorGUILayout.HorizontalScope())
            {
                if (GUILayout.Button("Run"))
                {
                    RunStandard();
                }
                using (new EditorGUI.DisabledScope(_last == null))
                {
                    if (GUILayout.Button("Save As Baseline"))
                    {
                        _report = $"Baseline saved: {VgBenchmarkStore.SaveBaseline(_last)}\n\n{_report}";
                    }
                }
            }
            using (new EditorGUILayout.HorizontalScope())
            {
                if (GUILayout.Button("A/A Noise Check"))
                {
                    RunNoiseCheck();
                }
                if (GUILayout.Button("Save Reference Images"))
                {
                    _report = CaptureImages(true);
                }
                if (GUILayout.Button("Compare Images"))
                {
                    _report = CaptureImages(false);
                }
            }
            if (GUILayout.Button("Open Results Folder"))
            {
                System.IO.Directory.CreateDirectory(VgBenchmarkStore.DefaultFolder);
                EditorUtility.RevealInFinder(VgBenchmarkStore.DefaultFolder);
            }

            _scroll = EditorGUILayout.BeginScrollView(_scroll);
            EditorGUILayout.TextArea(_report, EditorStyles.textArea, GUILayout.ExpandHeight(true));
            EditorGUILayout.EndScrollView();
        }

        private void RunStandard()
        {
            Guard(() =>
            {
                _last = VgBenchmark.Run(repeats: _repeats, runs: _runs, label: _label);
                string path = VgBenchmarkStore.Save(_last);
                _report = $"Saved: {path}\n{VgBenchmark.Report(_last, VgBenchmarkStore.LoadBaseline(_last.GraphicsApi))}";
            });
        }

        private void RunNoiseCheck()
        {
            Guard(() =>
            {
                VgBenchmarkCase benchmarkCase = VgBenchmarkCase.Standard[0];
                var same = new VgBenchmarkVariant("default", null);
                VgBenchmarkComparison comparison = VgBenchmark.Compare(benchmarkCase, same,
                    new VgBenchmarkVariant("default again", null), _rounds, repeats: _repeats, runs: _runs);
                _report = VgBenchmark.Report(comparison);
            });
        }

        // Captures the triangle view of each standard case. Saves the images as references, or compares them against
        // the references of the same graphics API.
        private string CaptureImages(bool save)
        {
            var text = new StringBuilder();
            Guard(() =>
            {
                using var session = new VgBenchmarkSession(VgBenchmarkContent.Procedural());
                foreach (VgBenchmarkCase benchmarkCase in VgBenchmarkCase.Standard)
                {
                    Color32[] image = session.Capture(benchmarkCase, VgDebugView.Triangle);
                    string path = VgBenchmarkStore.ImagePath(benchmarkCase.Name, VgDebugView.Triangle);
                    if (save)
                    {
                        VgBenchmarkStore.WritePng(path, image, benchmarkCase.Width, benchmarkCase.Height);
                        text.AppendLine($"{benchmarkCase.Name}: saved {path}");
                        continue;
                    }
                    Color32[] reference = VgBenchmarkStore.ReadPng(path, out int width, out int height);
                    if (reference == null || width != benchmarkCase.Width || height != benchmarkCase.Height)
                    {
                        text.AppendLine($"{benchmarkCase.Name}: no reference image of this size ({path})");
                        continue;
                    }
                    text.AppendLine($"{benchmarkCase.Name}: {VgBenchmark.CompareImages(reference, image)}");
                }
            });
            return text.Length > 0 ? text.ToString() : _report;
        }

        private void Guard(Action body)
        {
            try
            {
                EditorUtility.DisplayProgressBar("VG Benchmark", "Measuring on the GPU", 0.5f);
                body();
            }
            catch (Exception exception)
            {
                _report = $"Failed: {exception.GetType().Name}: {exception.Message}";
                Debug.LogException(exception);
            }
            finally
            {
                EditorUtility.ClearProgressBar();
            }
        }
    }
}
