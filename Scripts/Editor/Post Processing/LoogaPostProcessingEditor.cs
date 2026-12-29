using System.Linq;
using LoogaSoft.Lighting.Editor;
using LoogaSoft.PostProcessing;
using UnityEditor;
using UnityEditor.Rendering;
using UnityEngine;
using UnityEngine.Rendering;
using UnityEngine.Rendering.Universal;

namespace LoogaSoft.PostProcessing.Editor
{
    [CustomEditor(typeof(LoogaPostProcessing))]
    public sealed class LoogaPostProcessingEditor : VolumeComponentEditor
    {
        private const string SectionPrefix = "LoogaSoft.PostProcessing.";

        private SerializedDataParameter _tonemapMode;
        private SerializedDataParameter _exposureMode;
        private SerializedDataParameter _preExposure;
        private SerializedDataParameter _exposureCompensation;
        private SerializedDataParameter _exposureMinBrightness;
        private SerializedDataParameter _exposureMaxBrightness;
        private SerializedDataParameter _exposureSpeedUp;
        private SerializedDataParameter _exposureSpeedDown;
        private SerializedDataParameter _exposureLowPercent;
        private SerializedDataParameter _exposureHighPercent;
        private SerializedDataParameter _exposureHistogramMin;
        private SerializedDataParameter _exposureHistogramMax;
        private SerializedDataParameter _exposureCompensationCurve;
        private SerializedDataParameter _interiorFill;
        private SerializedDataParameter _interiorFillOffEV100;
        private SerializedDataParameter _interiorFillFullEV100;
        private SerializedDataParameter _postExposure;
        private SerializedDataParameter _blackPoint;
        private SerializedDataParameter _whitePoint;
        private SerializedDataParameter _contrast;
        private SerializedDataParameter _saturation;
        private SerializedDataParameter _sigmoidCurve;
        private SerializedDataParameter _reinhardLimit;
        private SerializedDataParameter _agxLook;

        private SerializedDataParameter _localExposureHighlights;
        private SerializedDataParameter _localExposureShadows;
        private SerializedDataParameter _localExposureDetail;
        private SerializedDataParameter _localExposureHighlightThreshold;
        private SerializedDataParameter _localExposureShadowThreshold;
        private SerializedDataParameter _localExposureHighlightThresholdStrength;
        private SerializedDataParameter _localExposureShadowThresholdStrength;
        private SerializedDataParameter _localExposureSmoothness;
        private SerializedDataParameter _localExposureMiddleGreyBias;

        private SerializedDataParameter _bloomIntensity;
        private SerializedDataParameter _bloomThreshold;
        private SerializedDataParameter _bloomKnee;
        private SerializedDataParameter _bloomScatter;
        private SerializedDataParameter _bloomTint;
        private SerializedDataParameter _bloomLevels;
        private SerializedDataParameter _bloomMode;
        private SerializedDataParameter _bloomFFTSize;
        private SerializedDataParameter _bloomKernelSize;
        private SerializedDataParameter _bloomKernelTexture;
        private SerializedDataParameter _lensDirtTexture;
        private SerializedDataParameter _lensDirtIntensity;

        private bool _rendererHasFeature;

        #region Built-in
        public override void OnEnable()
        {
            var fetcher = new PropertyFetcher<LoogaPostProcessing>(serializedObject);
            _tonemapMode = Unpack(fetcher.Find(settings => settings.tonemapMode));
            _exposureMode = Unpack(fetcher.Find(settings => settings.exposureMode));
            _preExposure = Unpack(fetcher.Find(settings => settings.preExposure));
            _exposureCompensation = Unpack(fetcher.Find(settings => settings.exposureCompensation));
            _exposureMinBrightness = Unpack(fetcher.Find(settings => settings.exposureMinBrightness));
            _exposureMaxBrightness = Unpack(fetcher.Find(settings => settings.exposureMaxBrightness));
            _exposureSpeedUp = Unpack(fetcher.Find(settings => settings.exposureSpeedUp));
            _exposureSpeedDown = Unpack(fetcher.Find(settings => settings.exposureSpeedDown));
            _exposureLowPercent = Unpack(fetcher.Find(settings => settings.exposureLowPercent));
            _exposureHighPercent = Unpack(fetcher.Find(settings => settings.exposureHighPercent));
            _exposureHistogramMin = Unpack(fetcher.Find(settings => settings.exposureHistogramMin));
            _exposureHistogramMax = Unpack(fetcher.Find(settings => settings.exposureHistogramMax));
            _exposureCompensationCurve = Unpack(fetcher.Find(settings => settings.exposureCompensationCurve));
            _interiorFill = Unpack(fetcher.Find(settings => settings.interiorFill));
            _interiorFillOffEV100 = Unpack(fetcher.Find(settings => settings.interiorFillOffEV100));
            _interiorFillFullEV100 = Unpack(fetcher.Find(settings => settings.interiorFillFullEV100));
            _postExposure = Unpack(fetcher.Find(settings => settings.postExposure));
            _blackPoint = Unpack(fetcher.Find(settings => settings.blackPoint));
            _whitePoint = Unpack(fetcher.Find(settings => settings.whitePoint));
            _contrast = Unpack(fetcher.Find(settings => settings.contrast));
            _saturation = Unpack(fetcher.Find(settings => settings.saturation));
            _sigmoidCurve = Unpack(fetcher.Find(settings => settings.sigmoidCurve));
            _reinhardLimit = Unpack(fetcher.Find(settings => settings.reinhardLimit));
            _agxLook = Unpack(fetcher.Find(settings => settings.agxLook));

            _localExposureHighlights = Unpack(fetcher.Find(settings => settings.localExposureHighlights));
            _localExposureShadows = Unpack(fetcher.Find(settings => settings.localExposureShadows));
            _localExposureDetail = Unpack(fetcher.Find(settings => settings.localExposureDetail));
            _localExposureHighlightThreshold = Unpack(fetcher.Find(settings => settings.localExposureHighlightThreshold));
            _localExposureShadowThreshold = Unpack(fetcher.Find(settings => settings.localExposureShadowThreshold));
            _localExposureHighlightThresholdStrength =
                Unpack(fetcher.Find(settings => settings.localExposureHighlightThresholdStrength));
            _localExposureShadowThresholdStrength =
                Unpack(fetcher.Find(settings => settings.localExposureShadowThresholdStrength));
            _localExposureSmoothness = Unpack(fetcher.Find(settings => settings.localExposureSmoothness));
            _localExposureMiddleGreyBias = Unpack(fetcher.Find(settings => settings.localExposureMiddleGreyBias));

            _bloomIntensity = Unpack(fetcher.Find(settings => settings.bloomIntensity));
            _bloomThreshold = Unpack(fetcher.Find(settings => settings.bloomThreshold));
            _bloomKnee = Unpack(fetcher.Find(settings => settings.bloomKnee));
            _bloomScatter = Unpack(fetcher.Find(settings => settings.bloomScatter));
            _bloomTint = Unpack(fetcher.Find(settings => settings.bloomTint));
            _bloomLevels = Unpack(fetcher.Find(settings => settings.bloomLevels));
            _bloomMode = Unpack(fetcher.Find(settings => settings.bloomMode));
            _bloomFFTSize = Unpack(fetcher.Find(settings => settings.bloomFFTSize));
            _bloomKernelSize = Unpack(fetcher.Find(settings => settings.bloomKernelSize));
            _bloomKernelTexture = Unpack(fetcher.Find(settings => settings.bloomKernelTexture));
            _lensDirtTexture = Unpack(fetcher.Find(settings => settings.lensDirtTexture));
            _lensDirtIntensity = Unpack(fetcher.Find(settings => settings.lensDirtIntensity));

            _rendererHasFeature = ActiveRenderersHaveFeature();
        }

        public override void OnInspectorGUI()
        {
            LoogaEditorBase.DrawLoogaSoftHeader();
            DrawWarnings();
            LoogaEditorBase.DrawSection("Bloom", SectionPrefix + "Bloom", true, DrawBloom);
            LoogaEditorBase.DrawSection("Exposure", SectionPrefix + "Exposure", true, DrawExposure);
            LoogaEditorBase.DrawSection("Tonemapping", SectionPrefix + "Tonemapping", true, DrawTonemapping);
        }
        #endregion

        #region Sections
        private void DrawBloom()
        {
            PropertyField(_bloomIntensity);
            PropertyField(_bloomThreshold);
            if (_bloomThreshold.value.floatValue > 0f)
            {
                PropertyField(_bloomKnee);
            }
            PropertyField(_bloomTint);

            EditorGUILayout.Space();
            PropertyField(_bloomMode);
            var mode = (LoogaBloomMode)_bloomMode.value.intValue;
            if (mode == LoogaBloomMode.FFTConvolution)
            {
                PropertyField(_bloomFFTSize);
                PropertyField(_bloomKernelSize);
                PropertyField(_bloomKernelTexture);
            }
            else if (mode == LoogaBloomMode.Standard)
            {
                // Standard (Unreal): Kernel Size scales the Unreal size scale of 4. Sizes and tints are the Unreal ones.
                PropertyField(_bloomKernelSize);
            }
            else
            {
                PropertyField(_bloomScatter);
                PropertyField(_bloomLevels);
            }

            EditorGUILayout.Space();
            EditorGUILayout.LabelField("Lens Dirt", EditorStyles.boldLabel);
            PropertyField(_lensDirtTexture);
            PropertyField(_lensDirtIntensity);
        }

        private void DrawExposure()
        {
            PropertyField(_exposureMode);
            if ((LoogaExposureMode)_exposureMode.value.intValue == LoogaExposureMode.Manual)
            {
                PropertyField(_preExposure);
                DrawLocalExposure();
                return;
            }

            EditorGUILayout.HelpBox("Unreal auto exposure. Brightness values are EV100 of the Looga lighting unit " +
                "(a scene value of 1 = 9830 cd/m2). The exposure needs a tonemap curve.", MessageType.Info);
            PropertyField(_exposureCompensation);
            PropertyField(_exposureCompensationCurve);
            PropertyField(_exposureMinBrightness);
            PropertyField(_exposureMaxBrightness);
            PropertyField(_exposureSpeedUp);
            PropertyField(_exposureSpeedDown);

            EditorGUILayout.Space();
            EditorGUILayout.LabelField("Histogram", EditorStyles.boldLabel);
            PropertyField(_exposureLowPercent);
            PropertyField(_exposureHighPercent);
            PropertyField(_exposureHistogramMin);
            PropertyField(_exposureHistogramMax);

            EditorGUILayout.Space();
            EditorGUILayout.LabelField("Interior Fill (readability, not physical)", EditorStyles.boldLabel);
            PropertyField(_interiorFill);
            PropertyField(_interiorFillOffEV100);
            PropertyField(_interiorFillFullEV100);
            DrawLocalExposure();
        }

        private void DrawTonemapping()
        {
            PropertyField(_tonemapMode);
            EditorGUILayout.HelpBox("Override the mode and choose a curve to enable tonemapping. None leaves the image " +
                "unchanged. Filmic matches Unreal Engine's default look.", MessageType.Info);

            EditorGUILayout.Space();
            PropertyField(_postExposure);

            EditorGUILayout.Space();
            PropertyField(_blackPoint);
            PropertyField(_whitePoint);
            PropertyField(_contrast);
            PropertyField(_saturation);

            var mode = (LoogaTonemapMode)_tonemapMode.value.intValue;
            if (mode == LoogaTonemapMode.AgX)
            {
                EditorGUILayout.Space();
                PropertyField(_agxLook);
            }
            else if (mode == LoogaTonemapMode.Sigmoid)
            {
                EditorGUILayout.Space();
                PropertyField(_sigmoidCurve);
            }
            else if (mode == LoogaTonemapMode.ReinhardExtended)
            {
                EditorGUILayout.Space();
                PropertyField(_reinhardLimit);
            }
        }

        // Local exposure is part of the exposure: auto exposure sets one level for the frame over time, and local
        // exposure then moves each region toward middle gray at once.
        private void DrawLocalExposure()
        {
            EditorGUILayout.Space();
            EditorGUILayout.LabelField("Local Exposure", EditorStyles.boldLabel);
            EditorGUILayout.HelpBox("Moves bright and dark regions toward middle gray at once and per region, as " +
                "Unreal's local exposure does. Auto exposure sets the level of the whole frame over time. It needs a " +
                "tonemap curve and is off while Highlights, Shadows and Detail are 0.", MessageType.Info);

            PropertyField(_localExposureHighlights);
            PropertyField(_localExposureShadows);
            PropertyField(_localExposureMiddleGreyBias);
            PropertyField(_localExposureDetail);
            PropertyField(_localExposureSmoothness);

            EditorGUILayout.Space();
            PropertyField(_localExposureHighlightThreshold);
            PropertyField(_localExposureHighlightThresholdStrength);
            PropertyField(_localExposureShadowThreshold);
            PropertyField(_localExposureShadowThresholdStrength);
        }
        #endregion

        #region Warnings
        private void DrawWarnings()
        {
            if (!_rendererHasFeature)
            {
                EditorGUILayout.HelpBox("No renderer of the active URP asset has the Looga Post Processing feature. " +
                    "Add it to the renderer, or run LoogaSoft > Graphics Pro > Migrate Tonemapper To Post Processing.",
                    MessageType.Warning);
            }

            VolumeProfile profile = GetProfile();
            if (profile == null) return;
            var settings = (LoogaPostProcessing)target;

            if (settings.IsTonemapActive() && profile.TryGet(out Tonemapping unityTonemapping) &&
                unityTonemapping.active && unityTonemapping.mode.overrideState &&
                unityTonemapping.mode.value != TonemappingMode.None)
            {
                EditorGUILayout.HelpBox("Unity Tonemapping is also active. Looga tonemapping runs after URP " +
                    "post-processing, so both curves apply. Set the Unity Tonemapping Mode to None.", MessageType.Warning);
            }

            if (settings.IsBloomActive() && profile.TryGet(out Bloom unityBloom) && unityBloom.active &&
                unityBloom.intensity.overrideState && unityBloom.intensity.value > 0f)
            {
                EditorGUILayout.HelpBox("Unity Bloom is also active, so both blooms apply. Disable the Unity Bloom " +
                    "override or set its intensity to 0.", MessageType.Warning);
            }
        }

        private VolumeProfile GetProfile()
        {
            string path = AssetDatabase.GetAssetPath(target);
            return string.IsNullOrEmpty(path) ? null : AssetDatabase.LoadAssetAtPath<VolumeProfile>(path);
        }

        private static bool ActiveRenderersHaveFeature()
        {
            if (GraphicsSettings.currentRenderPipeline is not UniversalRenderPipelineAsset asset) return true;
            SerializedProperty renderers = new SerializedObject(asset).FindProperty("m_RendererDataList");
            if (renderers == null) return true;
            for (int index = 0; index < renderers.arraySize; index++)
            {
                if (renderers.GetArrayElementAtIndex(index).objectReferenceValue is ScriptableRendererData data &&
                    data.rendererFeatures.Any(feature => feature is LoogaPostProcessingFeature))
                {
                    return true;
                }
            }
            return false;
        }
        #endregion
    }
}
