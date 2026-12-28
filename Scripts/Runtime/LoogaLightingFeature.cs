using System.Collections.Generic;
using UnityEngine;
using UnityEngine.Rendering;
using UnityEngine.Rendering.RenderGraphModule;
using UnityEngine.Rendering.Universal;
using UnityEngine.Scripting.APIUpdating;
#if UNITY_EDITOR
using UnityEditor;
#endif

namespace LoogaSoft.Lighting
{
    [DisallowMultipleRendererFeature("Looga Lighting")]
    [MovedFrom(true, "LoogaSoft.Lighting", "LoogaSoft.LightingPrime", "LoogaLightingFeature")]
    public class LoogaLightingFeature : ScriptableRendererFeature
    {
        private const string FeatureDisplayName = "Looga Lighting";
        private const string MasterDeferredShaderPath = "Hidden/LoogaSoft/Lighting/MasterDeferred";
        private const string ProjectMasterDeferredShaderPrefix =
            "Hidden/LoogaSoft/Lighting/MasterDeferredProject/";
        private const string ProjectMasterDeferredResourcePrefix =
            "Looga Master Deferred ";
        private const string LegacyProjectMasterDeferredResourcePrefix =
            "LoogaSoft/Lighting/Looga Master Deferred ";
        private static LightingModel _namesModel;
        private static string _projectShaderName;
        private static string _projectResourceName;
        private static string _legacyResourceName;

        public enum LightingModel
        {
            [InspectorName("Disney/Burley")]
            DisneyBurley = 0,
            [InspectorName("Source 2")]
            Source2 = 1,
            Minnaert = 3,
            [InspectorName("Overwatch")]
            Overwatch = 4,
            OrenNayar = 5,
            [InspectorName("Arkane")]
            Arkane = 6,
            Custom = 100
        }

        public enum LightAttenuationConfiguration
        {
            Shared = 0,
            [InspectorName("Per Light Type")]
            PerLightType = 1
        }

        public LightingModel activeLightingModel = LightingModel.DisneyBurley;
        public LoogaLightingModelProfile customLightingModelProfile;

        [InspectorName("Default Configuration")]
        public LightAttenuationConfiguration lightAttenuationConfiguration =
            LightAttenuationConfiguration.Shared;
        [InspectorName("Default Attenuation")]
        public LoogaLightAttenuationMode defaultLightAttenuation =
            LoogaLightAttenuationMode.UrpDefault;
        [InspectorName("Range Fade Start"), Range(0f, 0.99f)]
        public float defaultRangeFadeStart = 0.8f;
        [InspectorName("Source Radius"), Min(0.001f)]
        public float defaultSourceRadius = 0.05f;
        [InspectorName("Falloff Exponent"), Range(0.1f, 8f)]
        public float defaultFalloffExponent = 2f;
        [InspectorName("Attenuation Curve")]
        public AnimationCurve defaultAttenuationCurve =
            AnimationCurve.EaseInOut(0f, 1f, 1f, 0f);

        [InspectorName("Point Attenuation")]
        public LoogaLightAttenuationMode pointLightAttenuation =
            LoogaLightAttenuationMode.UrpDefault;
        [InspectorName("Point Range Fade Start"), Range(0f, 0.99f)]
        public float pointRangeFadeStart = 0.8f;
        [InspectorName("Point Source Radius"), Min(0.001f)]
        public float pointSourceRadius = 0.05f;
        [InspectorName("Point Falloff Exponent"), Range(0.1f, 8f)]
        public float pointFalloffExponent = 2f;
        [InspectorName("Point Attenuation Curve")]
        public AnimationCurve pointAttenuationCurve =
            AnimationCurve.EaseInOut(0f, 1f, 1f, 0f);

        [InspectorName("Spot Attenuation")]
        public LoogaLightAttenuationMode spotLightAttenuation =
            LoogaLightAttenuationMode.UrpDefault;
        [InspectorName("Spot Range Fade Start"), Range(0f, 0.99f)]
        public float spotRangeFadeStart = 0.8f;
        [InspectorName("Spot Source Radius"), Min(0.001f)]
        public float spotSourceRadius = 0.05f;
        [InspectorName("Spot Falloff Exponent"), Range(0.1f, 8f)]
        public float spotFalloffExponent = 2f;
        [InspectorName("Spot Attenuation Curve")]
        public AnimationCurve spotAttenuationCurve =
            AnimationCurve.EaseInOut(0f, 1f, 1f, 0f);

        [InspectorName("Enable Advanced Material Data")]
        public bool enableAdvancedMaterialData = true;
        [InspectorName("Dual Lobe Materials")]
        [Tooltip("Keeps the material extras pass for dual-lobe materials (Looga Skin, Looga Shader Graphs with a " +
                 "secondary lobe). Off skips the pass when the lighting model has no per-material parameters.")]
        public bool dualLobeMaterials = true;
        [InspectorName("Enable Subsurface Scattering")]
        public bool enableSubsurfaceScattering = true;
        [InspectorName("Enable Backlighting")]
        public bool enableBacklighting = true;
        [InspectorName("Backlighting Intensity"), Range(0.0f, 2.0f)]
        public float backlightingIntensity = 1.0f;
        [InspectorName("Backlight Diffuse Transmission"), Range(0.0f, 1.0f)]
        [Tooltip("0 = glow in a forward lobe toward the light. " +
                 "1 = diffuse glow on the far side of the surface, the same from every view angle.")]
        public float backlightDiffuseTransmission;

        [InspectorName("Energy Compensation")]
        [Tooltip("Adds back the light that bounces between microfacets more than once, which single-scattering " +
                 "specular loses. Rough metals and rough glossy surfaces otherwise come out too dark.")]
        public bool enableSpecularEnergyCompensation = true;
        [InspectorName("Specular Anti-Aliasing")]
        [Tooltip("Widens highlights where a surface curves quickly across a pixel, so small, thin and distant " +
                 "glossy geometry does not shimmer in motion. Applies to Looga shaders.")]
        public bool enableSpecularAntiAliasing = true;
        [InspectorName("Screen Space Variance"), Range(0.0f, 1.0f)]
        [Tooltip("How strongly curvature across a pixel widens highlights.")]
        public float specularAntiAliasingVariance = 0.1f;
        [InspectorName("Threshold"), Range(0.0f, 1.0f)]
        [Tooltip("The most roughness the filter may add.")]
        public float specularAntiAliasingThreshold = 0.2f;
        [HideInInspector] public Shader masterDeferredShader;

        private Material _activeLightingMaterial;
        private int _activeLightingMaterialModel = int.MinValue;
        private Material _ssssMaterial;
        private ComputeShader _subsurfaceTiles;
        private ComputeShader _lightingTiles;
        // The keywords of the draws of the lighting pass. They are not valid in a shader from before the tiles.
        private LocalKeyword _simpleLightingKeyword;
        private LocalKeyword _tileDrawKeyword;

        /// <summary>
        /// The skin blur draws only the screen tiles with skin (default on). Off: two full-screen passes, also without skin
        /// (for comparisons). The picture is the same.
        /// </summary>
        public static bool SubsurfaceTiles { get; set; } = true;

        /// <summary>
        /// The lighting pass uses a short shader in the screen tiles that have only simple surfaces and no local lights (default on).
        /// Off: the full shader on the full screen (for comparisons). The picture is the same.
        /// </summary>
        internal static bool LightingTiles { get; set; } = true;

        private CustomLightingPass _customLightingPass;

        // Pass of the Master Deferred shader that clears the deferred stencil material bits.
        private const int ClearDeferredStencilPass = 1;

        private static readonly int GlobalLightingModelID = Shader.PropertyToID("_LoogaLightingModel");
        private static readonly int SpecularEnergyLutID = Shader.PropertyToID("_LoogaSpecularEnergyLut");
        private static readonly int SpecularEnergyCompensationID = Shader.PropertyToID("_LoogaSpecularEnergyCompensation");
        private static readonly int SpecularAAParamsID = Shader.PropertyToID("_LoogaSpecularAAParams");
        private static readonly int AdditionalLightAttenuationCountID =
            Shader.PropertyToID("_LoogaAdditionalLightAttenuationCount");
        private static readonly int AdditionalLightAttenuationPositionRangeID =
            Shader.PropertyToID("_LoogaAdditionalLightAttenuationPositionRange");
        private static readonly int AdditionalLightAttenuationParametersID =
            Shader.PropertyToID("_LoogaAdditionalLightAttenuationParameters");
        private static readonly int AdditionalLightAttenuationCurveAID =
            Shader.PropertyToID("_LoogaAdditionalLightAttenuationCurveA");
        private static readonly int AdditionalLightAttenuationCurveBID =
            Shader.PropertyToID("_LoogaAdditionalLightAttenuationCurveB");
        private static readonly int GBufferNormalsAreOctID = Shader.PropertyToID("_LoogaGBufferNormalsAreOct");
        // 1: the G-buffer passes leave the sky visibility to the lighting pass (PackLoogaGBufferLighting).
        private static readonly int DeferredSkyVisibilityID = Shader.PropertyToID("_LoogaDeferredSkyVisibility");
        // 1 while the lighting pass lights the camera that records now (Looga virtual geometry reads it on the CPU: its
        // direct G-buffer writes need this pass).
        private static readonly int LightingPassActiveID = Shader.PropertyToID("_LoogaLightingPassActive");
        private static readonly int AdvancedMaterialDataEnabledID = Shader.PropertyToID("_LoogaAdvancedMaterialDataEnabled");
        private static readonly int SubsurfaceScatteringEnabledID = Shader.PropertyToID("_LoogaSubsurfaceScatteringEnabled");
        private static readonly int BacklightingEnabledID = Shader.PropertyToID("_LoogaBacklightingEnabled");
        private static readonly int BacklightingIntensityID = Shader.PropertyToID("_LoogaBacklightingIntensity");
        private static readonly int BacklightDiffuseTransmissionID =
            Shader.PropertyToID("_LoogaBacklightDiffuseTransmission");
        private static readonly int ProfileDiffuseModelID = Shader.PropertyToID("_LoogaProfileDiffuseModel");
        private static readonly int ProfileDirectSpecularModelID = Shader.PropertyToID("_LoogaProfileDirectSpecularModel");
        private static readonly int ProfileIndirectSpecularModelID = Shader.PropertyToID("_LoogaProfileIndirectSpecularModel");
        private static readonly int ProfileSpecularOcclusionModelID = Shader.PropertyToID("_LoogaProfileSpecularOcclusionModel");
        private static readonly int ProfileDiffuseStrengthID = Shader.PropertyToID("_LoogaProfileDiffuseStrength");
        private static readonly int ProfileDirectSpecularStrengthID = Shader.PropertyToID("_LoogaProfileDirectSpecularStrength");
        private static readonly int ProfileIndirectSpecularStrengthID = Shader.PropertyToID("_LoogaProfileIndirectSpecularStrength");
        private static readonly int ProfileDirectRoughnessScaleID = Shader.PropertyToID("_LoogaProfileDirectRoughnessScale");
        private static readonly int ProfileDirectRoughnessBiasID = Shader.PropertyToID("_LoogaProfileDirectRoughnessBias");
        private static readonly int ProfileIndirectRoughnessScaleID = Shader.PropertyToID("_LoogaProfileIndirectRoughnessScale");
        private static readonly int ProfileIndirectRoughnessBiasID = Shader.PropertyToID("_LoogaProfileIndirectRoughnessBias");
        private static readonly int ProfileIndirectFresnelPowerID = Shader.PropertyToID("_LoogaProfileIndirectFresnelPower");
        private static readonly int ProfileMinnaertKID = Shader.PropertyToID("_LoogaProfileMinnaertK");
        private static readonly int ProfileOrenNayarSigmaID = Shader.PropertyToID("_LoogaProfileOrenNayarSigma");
        private static readonly int ProfileDiffuseWrapID = Shader.PropertyToID("_LoogaProfileDiffuseWrap");
        private static readonly int ProfileBandCountID = Shader.PropertyToID("_LoogaProfileBandCount");
        private static readonly int ProfileBandFeatherID = Shader.PropertyToID("_LoogaProfileBandFeather");
        private static readonly int ProfileBandBlendID = Shader.PropertyToID("_LoogaProfileBandBlend");
        private static readonly int ProfileSecondarySpecularWeightID = Shader.PropertyToID("_LoogaProfileSecondarySpecularWeight");
        private static readonly int ProfileSecondaryRoughnessSpreadID = Shader.PropertyToID("_LoogaProfileSecondaryRoughnessSpread");
        private static readonly int ProfileHighlightShapeStrengthID = Shader.PropertyToID("_LoogaProfileHighlightShapeStrength");
        private static readonly int ProfileHighlightShapeFloorID = Shader.PropertyToID("_LoogaProfileHighlightShapeFloor");
        private static readonly int ProfileHighlightShapeStartID = Shader.PropertyToID("_LoogaProfileHighlightShapeStart");
        private static readonly int ProfileHighlightShapeEndID = Shader.PropertyToID("_LoogaProfileHighlightShapeEnd");
        private static readonly int ProfileGrazingOcclusionStrengthID = Shader.PropertyToID("_LoogaProfileGrazingOcclusionStrength");
        private static readonly int ProfileEdgeOcclusionStrengthID = Shader.PropertyToID("_LoogaProfileEdgeOcclusionStrength");
        private static readonly int ProfileEdgeOcclusionStartID = Shader.PropertyToID("_LoogaProfileEdgeOcclusionStart");
        private static readonly int ProfileEdgeOcclusionEndID = Shader.PropertyToID("_LoogaProfileEdgeOcclusionEnd");
        private static readonly LoogaLightingModelSettings DefaultProfileSettings =
            new LoogaLightingModelSettings();

        #if UNITY_EDITOR
        private void OnValidate()
        {
            bool needsSave = false;

            if ((int)activeLightingModel == 2)
            {
                activeLightingModel = LightingModel.DisneyBurley;
                needsSave = true;
            }

            if (name != FeatureDisplayName)
            {
                name = FeatureDisplayName;
                needsSave = true;
            }

            Shader specializedShader = FindProjectMasterDeferredShader(activeLightingModel);
            if (specializedShader != null && masterDeferredShader != specializedShader)
            {
                masterDeferredShader = specializedShader;
                needsSave = true;
            }
            else if (specializedShader == null &&
                (masterDeferredShader == null ||
                 masterDeferredShader.name != MasterDeferredShaderPath))
            {
                masterDeferredShader = Shader.Find(MasterDeferredShaderPath);
                needsSave |= masterDeferredShader != null;
            }

            if (needsSave) EditorUtility.SetDirty(this);
        }
        #endif

        public override void Create()
        {
            name = FeatureDisplayName;
            Shader.SetGlobalInteger(AdditionalLightAttenuationCountID, 0);
            LoogaIndirectLightingController.EnsureGlobalsAreValid();
            UpdateLightingState();
        }

        /// <summary>
        /// Gets the renderer default attenuation mode for a light type.
        /// </summary>
        /// <param name="lightType">The Unity light type.</param>
        /// <returns>The shared or type-specific attenuation mode.</returns>
        public LoogaLightAttenuationMode GetDefaultAttenuationMode(LightType lightType)
        {
            if (lightAttenuationConfiguration !=
                LightAttenuationConfiguration.PerLightType)
            {
                return defaultLightAttenuation;
            }

            return lightType switch
            {
                LightType.Point => pointLightAttenuation,
                LightType.Spot => spotLightAttenuation,
                _ => defaultLightAttenuation
            };
        }

        /// <summary>The falloff of a light without its own <see cref="LoogaLightAttenuation"/>, as shader data.</summary>
        internal void BuildDefaultAttenuationData(
            LightType lightType,
            out Vector4 parameters,
            out Vector4 curveSamplesA,
            out Vector4 curveSamplesB)
        {
            LoogaLightAttenuationMode mode =
                GetDefaultAttenuationMode(lightType);
            float rangeFadeStart = defaultRangeFadeStart;
            float sourceRadius = defaultSourceRadius;
            float falloffExponent = defaultFalloffExponent;
            AnimationCurve attenuationCurve = defaultAttenuationCurve;

            if (lightAttenuationConfiguration ==
                LightAttenuationConfiguration.PerLightType)
            {
                switch (lightType)
                {
                    case LightType.Point:
                        rangeFadeStart = pointRangeFadeStart;
                        sourceRadius = pointSourceRadius;
                        falloffExponent = pointFalloffExponent;
                        attenuationCurve = pointAttenuationCurve;
                        break;
                    case LightType.Spot:
                        rangeFadeStart = spotRangeFadeStart;
                        sourceRadius = spotSourceRadius;
                        falloffExponent = spotFalloffExponent;
                        attenuationCurve = spotAttenuationCurve;
                        break;
                }
            }

            LoogaLightAttenuation.BuildShaderData(
                mode,
                rangeFadeStart,
                sourceRadius,
                falloffExponent,
                attenuationCurve,
                out parameters,
                out curveSamplesA,
                out curveSamplesB);
        }

        // True when the lighting model reads the model parameters of a material.
        private bool HasModelParameters => activeLightingModel == LightingModel.Minnaert ||
            activeLightingModel == LightingModel.Overwatch || activeLightingModel == LightingModel.OrenNayar ||
            activeLightingModel == LightingModel.Arkane;

        // True when the material extras pass writes data that the lighting pass reads. Model parameters are
        // per-material only for these models. The other models encode zero, which equals their default. Material
        // extras carry only the secondary lobe of dual-lobe materials.
        private bool DrawsMaterialExtras => enableAdvancedMaterialData && (dualLobeMaterials || HasModelParameters);

        private void UpdateLightingState()
        {
            // 1. Core Lighting Initialization
            int lightingModel = (int)activeLightingModel;
            Shader.SetGlobalInteger(GlobalLightingModelID, lightingModel == 2 ? 0 : lightingModel);
            SetForwardModelKeywords((LightingModel)lightingModel);
            Shader.SetGlobalInteger(AdvancedMaterialDataEnabledID, DrawsMaterialExtras ? 1 : 0);
            Shader.SetGlobalInteger(SubsurfaceScatteringEnabledID, enableSubsurfaceScattering ? 1 : 0);
            Shader.SetGlobalInteger(BacklightingEnabledID, enableBacklighting ? 1 : 0);
            Shader.SetGlobalFloat(BacklightingIntensityID, backlightingIntensity);
            Shader.SetGlobalFloat(BacklightDiffuseTransmissionID, backlightDiffuseTransmission);
            Shader.SetGlobalTexture(SpecularEnergyLutID, LoogaSpecularEnergyLut.Texture);
            Shader.SetGlobalInteger(SpecularEnergyCompensationID, enableSpecularEnergyCompensation ? 1 : 0);
            Shader.SetGlobalVector(SpecularAAParamsID, new Vector4(
                specularAntiAliasingVariance,
                specularAntiAliasingThreshold * specularAntiAliasingThreshold,
                enableSpecularAntiAliasing ? 1f : 0f,
                0f));
            if (activeLightingModel == LightingModel.Custom)
                UploadLightingModelProfile();

            Shader lightingShader = FindProjectMasterDeferredShader(activeLightingModel);
            string expectedGeneratedName = _projectShaderName;
            if (lightingShader == null && masterDeferredShader != null &&
                (masterDeferredShader.name == MasterDeferredShaderPath ||
                 masterDeferredShader.name == expectedGeneratedName))
            {
                lightingShader = masterDeferredShader;
            }
            if (lightingShader == null)
                lightingShader = Shader.Find(MasterDeferredShaderPath);

            if (lightingShader != null &&
                (_activeLightingMaterial == null || _activeLightingMaterial.shader != lightingShader))
            {
                if (_activeLightingMaterial != null) CoreUtils.Destroy(_activeLightingMaterial);
                _activeLightingMaterial = CoreUtils.CreateEngineMaterial(lightingShader);
                _activeLightingMaterialModel = int.MinValue;
                _simpleLightingKeyword = lightingShader.keywordSpace.FindKeyword("_LOOGA_SIMPLE_LIGHTING");
                _tileDrawKeyword = lightingShader.keywordSpace.FindKeyword("_LOOGA_LIGHTING_TILES");
            }

            // Object.name allocates. Shader.Find returns the shader with this name, so a reference comparison
            // gives the same result without garbage.
            if (lightingShader != null && lightingShader == Shader.Find(MasterDeferredShaderPath))
                UpdateLightingModelKeyword(lightingModel);

            Shader ssssShader = Shader.Find("Hidden/LoogaSoft/SSSS");
            if (_ssssMaterial == null || _ssssMaterial.shader != ssssShader)
            {
                if (ssssShader != null) _ssssMaterial = CoreUtils.CreateEngineMaterial(ssssShader);
            }

            if (!_subsurfaceTiles) _subsurfaceTiles = Resources.Load<ComputeShader>("LoogaSubsurfaceTiles");
            if (!_lightingTiles) _lightingTiles = Resources.Load<ComputeShader>("LoogaLightingTiles");

            if (_activeLightingMaterial != null)
            {
                if (_customLightingPass == null) _customLightingPass = new CustomLightingPass(this);
                else _customLightingPass.UpdateMaterials(this);
            }

        }

        private void UpdateLightingModelKeyword(int lightingModel)
        {
            if (_activeLightingMaterial == null || _activeLightingMaterialModel == lightingModel)
                return;

            _activeLightingMaterial.DisableKeyword("_LOOGA_MODEL_SOURCE2");
            _activeLightingMaterial.DisableKeyword("_LOOGA_MODEL_MINNAERT");
            _activeLightingMaterial.DisableKeyword("_LOOGA_MODEL_OVERWATCH");
            _activeLightingMaterial.DisableKeyword("_LOOGA_MODEL_OREN_NAYAR");
            _activeLightingMaterial.DisableKeyword("_LOOGA_MODEL_ARKANE");
            _activeLightingMaterial.DisableKeyword("_LOOGA_MODEL_CUSTOM");

            switch (lightingModel)
            {
                case (int)LightingModel.Source2:
                    _activeLightingMaterial.EnableKeyword("_LOOGA_MODEL_SOURCE2");
                    break;
                case (int)LightingModel.Minnaert:
                    _activeLightingMaterial.EnableKeyword("_LOOGA_MODEL_MINNAERT");
                    break;
                case (int)LightingModel.Overwatch:
                    _activeLightingMaterial.EnableKeyword("_LOOGA_MODEL_OVERWATCH");
                    break;
                case (int)LightingModel.OrenNayar:
                    _activeLightingMaterial.EnableKeyword("_LOOGA_MODEL_OREN_NAYAR");
                    break;
                case (int)LightingModel.Arkane:
                    _activeLightingMaterial.EnableKeyword("_LOOGA_MODEL_ARKANE");
                    break;
                case (int)LightingModel.Custom:
                    _activeLightingMaterial.EnableKeyword("_LOOGA_MODEL_CUSTOM");
                    break;
            }

            _activeLightingMaterialModel = lightingModel;
        }

        /// <summary>The last frame (<see cref="Time.renderedFrameCount"/>) in which the lighting pass lit a camera.</summary>
        public static int LastActiveFrame { get; private set; } = int.MinValue / 2;

        /// <summary>The feature of the last camera with the lighting pass. It can be destroyed.</summary>
        internal static LoogaLightingFeature Active { get; private set; }

        /// <summary>
        /// The models with a keyword in the forward passes (LoogaLightingModelKeywords.hlsl). Disney Burley has none.
        /// </summary>
        public static IReadOnlyList<LightingModel> KeywordModels { get; } = new[]
        {
            LightingModel.Source2, LightingModel.Minnaert, LightingModel.Overwatch, LightingModel.OrenNayar,
            LightingModel.Arkane, LightingModel.Custom
        };

        /// <summary>The keyword of a model in the forward passes, or an empty string for Disney Burley.</summary>
        public static string GetLightingModelKeyword(LightingModel model)
        {
            return model switch
            {
                LightingModel.Source2 => "_LOOGA_MODEL_SOURCE2",
                LightingModel.Minnaert => "_LOOGA_MODEL_MINNAERT",
                LightingModel.Overwatch => "_LOOGA_MODEL_OVERWATCH",
                LightingModel.OrenNayar => "_LOOGA_MODEL_OREN_NAYAR",
                LightingModel.Arkane => "_LOOGA_MODEL_ARKANE",
                LightingModel.Custom => "_LOOGA_MODEL_CUSTOM",
                _ => string.Empty
            };
        }

        private static void SetForwardModelKeywords(LightingModel active)
        {
            foreach (LightingModel model in KeywordModels)
            {
                if (model == active)
                    Shader.EnableKeyword(GetLightingModelKeyword(model));
                else
                    Shader.DisableKeyword(GetLightingModelKeyword(model));
            }
        }

        private static Shader FindProjectMasterDeferredShader(LightingModel model)
        {
            UpdateModelNames(model);
            Shader shader = Shader.Find(_projectShaderName);
            if (shader == null)
                shader = Resources.Load<Shader>(_projectResourceName);
            if (shader == null)
                shader = Resources.Load<Shader>(_legacyResourceName);
            return shader;
        }

        // String concatenation allocates. The names change only with the lighting model.
        private static void UpdateModelNames(LightingModel model)
        {
            if (_namesModel == model && _projectShaderName != null)
                return;

            string token = GetLightingModelToken(model);
            _namesModel = model;
            _projectShaderName = ProjectMasterDeferredShaderPrefix + token;
            _projectResourceName = ProjectMasterDeferredResourcePrefix + token;
            _legacyResourceName = LegacyProjectMasterDeferredResourcePrefix + token;
        }

        private static string GetLightingModelToken(LightingModel model)
        {
            return model switch
            {
                LightingModel.Source2 => "Source2",
                LightingModel.Minnaert => "Minnaert",
                LightingModel.Overwatch => "Overwatch",
                LightingModel.OrenNayar => "OrenNayar",
                LightingModel.Arkane => "Arkane",
                LightingModel.Custom => "Custom",
                _ => "DisneyBurley"
            };
        }

        private void UploadLightingModelProfile()
        {
            LoogaLightingModelSettings settings =
                activeLightingModel == LightingModel.Custom && customLightingModelProfile != null
                    ? customLightingModelProfile.settings
                    : DefaultProfileSettings;

            if (settings == null)
                settings = new LoogaLightingModelSettings();

            Shader.SetGlobalInteger(ProfileDiffuseModelID, (int)settings.diffuseModel);
            Shader.SetGlobalInteger(ProfileDirectSpecularModelID, (int)settings.directSpecularModel);
            Shader.SetGlobalInteger(ProfileIndirectSpecularModelID, (int)settings.indirectSpecularModel);
            Shader.SetGlobalInteger(ProfileSpecularOcclusionModelID, (int)settings.specularOcclusionModel);
            Shader.SetGlobalFloat(ProfileDiffuseStrengthID, settings.diffuseStrength);
            Shader.SetGlobalFloat(ProfileDirectSpecularStrengthID, settings.directSpecularStrength);
            Shader.SetGlobalFloat(ProfileIndirectSpecularStrengthID, settings.indirectSpecularStrength);
            Shader.SetGlobalFloat(ProfileDirectRoughnessScaleID, settings.directRoughnessScale);
            Shader.SetGlobalFloat(ProfileDirectRoughnessBiasID, settings.directRoughnessBias);
            Shader.SetGlobalFloat(ProfileIndirectRoughnessScaleID, settings.indirectRoughnessScale);
            Shader.SetGlobalFloat(ProfileIndirectRoughnessBiasID, settings.indirectRoughnessBias);
            Shader.SetGlobalFloat(ProfileIndirectFresnelPowerID, settings.indirectFresnelPower);
            Shader.SetGlobalFloat(ProfileMinnaertKID, settings.minnaertK);
            Shader.SetGlobalFloat(ProfileOrenNayarSigmaID, settings.orenNayarSigma);
            Shader.SetGlobalFloat(ProfileDiffuseWrapID, settings.diffuseWrap);
            Shader.SetGlobalFloat(ProfileBandCountID, settings.bandCount);
            Shader.SetGlobalFloat(ProfileBandFeatherID, settings.bandFeather);
            Shader.SetGlobalFloat(ProfileBandBlendID, settings.bandBlend);
            Shader.SetGlobalFloat(ProfileSecondarySpecularWeightID, settings.secondarySpecularWeight);
            Shader.SetGlobalFloat(ProfileSecondaryRoughnessSpreadID, settings.secondaryRoughnessSpread);
            Shader.SetGlobalFloat(ProfileHighlightShapeStrengthID, settings.highlightShapeStrength);
            Shader.SetGlobalFloat(ProfileHighlightShapeFloorID, settings.highlightShapeFloor);
            Shader.SetGlobalFloat(ProfileHighlightShapeStartID, settings.highlightShapeStart);
            Shader.SetGlobalFloat(ProfileHighlightShapeEndID, settings.highlightShapeEnd);
            Shader.SetGlobalFloat(ProfileGrazingOcclusionStrengthID, settings.grazingOcclusionStrength);
            Shader.SetGlobalFloat(ProfileEdgeOcclusionStrengthID, settings.edgeOcclusionStrength);
            Shader.SetGlobalFloat(ProfileEdgeOcclusionStartID, settings.edgeOcclusionStart);
            Shader.SetGlobalFloat(ProfileEdgeOcclusionEndID, settings.edgeOcclusionEnd);
        }

        public override void AddRenderPasses(ScriptableRenderer renderer, ref RenderingData renderingData)
        {
            LoogaIndirectLightingController.EnsureGlobalsAreValid();

            // The G-buffer passes of this camera apply the sky visibility themselves unless the lighting pass runs.
            Shader.SetGlobalInteger(DeferredSkyVisibilityID, 0);
            Shader.SetGlobalInteger(LightingPassActiveID, 0);

            if (!isActive || (renderingData.cameraData.cameraType != CameraType.Game && renderingData.cameraData.cameraType != CameraType.SceneView))
                return;

            UpdateLightingState();

            if (!IsDeferredPlusRenderer(renderer))
            {
                Shader.SetGlobalInteger(AdditionalLightAttenuationCountID, 0);
                return;
            }

            if (_activeLightingMaterial != null && _customLightingPass != null)
            {
                _customLightingPass.SetRenderer(renderer);
                renderer.EnqueuePass(_customLightingPass);
                Shader.SetGlobalInteger(LightingPassActiveID, 1);
                LastActiveFrame = Time.renderedFrameCount;
                Active = this;
                bool deferredSkyVisibility = HasFloatAlpha(renderingData.cameraData.cameraTargetDescriptor.graphicsFormat);
                Shader.SetGlobalInteger(DeferredSkyVisibilityID, deferredSkyVisibility ? 1 : 0);
            }
        }

        // GBuffer3 (the camera color) marks the pixels that the lighting pass must occlude with a negative alpha, so it
        // needs a signed half or float alpha. IsFloatFormat is true only for 32-bit floats.
        private static bool HasFloatAlpha(UnityEngine.Experimental.Rendering.GraphicsFormat format)
        {
            return UnityEngine.Experimental.Rendering.GraphicsFormatUtility.HasAlphaChannel(format) &&
                UnityEngine.Experimental.Rendering.GraphicsFormatUtility.IsSignedFormat(format) &&
                (UnityEngine.Experimental.Rendering.GraphicsFormatUtility.IsHalfFormat(format) ||
                    UnityEngine.Experimental.Rendering.GraphicsFormatUtility.IsFloatFormat(format));
        }

        protected override void Dispose(bool disposing)
        {
            Shader.SetGlobalInteger(AdvancedMaterialDataEnabledID, 0);
            Shader.SetGlobalInteger(SubsurfaceScatteringEnabledID, 0);
            Shader.SetGlobalInteger(BacklightingEnabledID, 0);
            Shader.SetGlobalFloat(BacklightDiffuseTransmissionID, 0.0f);
            Shader.SetGlobalInteger(SpecularEnergyCompensationID, 0);
            Shader.SetGlobalVector(SpecularAAParamsID, Vector4.zero);
            Shader.SetGlobalInteger(AdditionalLightAttenuationCountID, 0);
            Shader.SetGlobalInteger(DeferredSkyVisibilityID, 0);
            Shader.SetGlobalInteger(LightingPassActiveID, 0);
            if (_activeLightingMaterial != null) CoreUtils.Destroy(_activeLightingMaterial);
            if (_ssssMaterial != null) CoreUtils.Destroy(_ssssMaterial);

            _customLightingPass = null;
            base.Dispose(disposing);
        }

        private static bool UsesAccurateGBufferNormals(ScriptableRenderer renderer)
        {
            return UrpRendererProperties.UsesAccurateGBufferNormals(renderer);
        }

        private static bool IsDeferredPlusRenderer(ScriptableRenderer renderer)
        {
            return UrpRendererProperties.IsDeferredPlus(renderer);
        }

        private static int GetDeferredGBufferIndex(ScriptableRenderer renderer, string propertyName)
        {
            return UrpRendererProperties.GetDeferredGBufferIndex(renderer, propertyName);
        }

        // =======================================================================
        // DEFERRED LIGHTING PASS
        // =======================================================================
        private class CustomLightingPass : ScriptableRenderPass
        {
            private const int MaxVisibleAdditionalLights = 256;

            private LoogaLightingFeature _feature;
            private ScriptableRenderer _renderer;
            private readonly Vector4[] _attenuationPositionRange =
                new Vector4[MaxVisibleAdditionalLights];
            private readonly Vector4[] _attenuationParameters =
                new Vector4[MaxVisibleAdditionalLights];
            private readonly Vector4[] _attenuationCurveA =
                new Vector4[MaxVisibleAdditionalLights];
            private readonly Vector4[] _attenuationCurveB =
                new Vector4[MaxVisibleAdditionalLights];

            private static readonly int[] ShaderGBufferIDs = {
                Shader.PropertyToID("_GBuffer0"), Shader.PropertyToID("_GBuffer1"),
                Shader.PropertyToID("_GBuffer2")
            };

            // Internal depth must never replace URP's scene-depth copy. Later
            // transparent passes may be writing the active depth attachment.
            private static readonly int LightingDepthTextureID = Shader.PropertyToID("_LoogaLightingDepthTexture");
            private static readonly int LightingDepthTexelSizeID = Shader.PropertyToID("_LoogaLightingDepthTexture_TexelSize");

            private static void BindLightingDepth(RasterCommandBuffer cmd, TextureHandle texture)
            {
                RTHandle depth = texture;
                cmd.SetGlobalTexture(LightingDepthTextureID, texture);
                cmd.SetGlobalVector(LightingDepthTexelSizeID, new Vector4(
                    1f / depth.rt.width, 1f / depth.rt.height, depth.rt.width, depth.rt.height));
            }
            private static readonly int MainLightPositionID = Shader.PropertyToID("_MainLightPosition");
            private static readonly int MainLightColorID = Shader.PropertyToID("_MainLightColor");
            private static readonly int SSSSProfileTextureID = Shader.PropertyToID("_SSSSProfileTexture");
            private static readonly int SSSSProfileExtraTextureID = Shader.PropertyToID("_SSSSProfileExtraTexture");
            private static readonly int LoogaMaterialExtrasTextureID = Shader.PropertyToID("_LoogaMaterialExtrasTexture");
            private static readonly int LoogaModelParametersTextureID = Shader.PropertyToID("_LoogaModelParametersTexture");
            private static readonly int LoogaRenderingLayersTextureID = Shader.PropertyToID("_LoogaRenderingLayersTexture");
            private static readonly int LoogaHasRenderingLayersTextureID = Shader.PropertyToID("_LoogaHasRenderingLayersTexture");
            private static readonly int LoogaShadowMaskTextureID = Shader.PropertyToID("_LoogaShadowMaskTexture");
            private static readonly int LoogaHasShadowMaskTextureID = Shader.PropertyToID("_LoogaHasShadowMaskTexture");
            private static readonly int LoogaSourceColorTextureID = Shader.PropertyToID("_LoogaSourceColorTexture");
            private static readonly int LoogaHasSSSSProfileTextureID = Shader.PropertyToID("_LoogaHasSSSSProfileTexture");
            private static readonly ShaderTagId SSSSProfileTagId = new ShaderTagId("SSSSProfile");
            private static readonly ShaderTagId LoogaMaterialExtrasTagId = new ShaderTagId("LoogaMaterialExtras");

            public CustomLightingPass(LoogaLightingFeature feature)
            {
                _feature = feature;
                renderPassEvent = RenderPassEvent.BeforeRenderingDeferredLights;
            }

            public void UpdateMaterials(LoogaLightingFeature feature) => _feature = feature;

            public void SetRenderer(ScriptableRenderer renderer) => _renderer = renderer;

            private class LightingPassData
            {
                public Material material;
                public TextureHandle[] gBuffers;
                public TextureHandle sourceColorTexture, depthTexture, ssssProfileTexture, ssssProfileExtraTexture, materialExtrasTexture, modelParametersTexture, renderingLayersTexture, shadowMaskTexture;
                public Vector4 mainLightPosition;
                public Vector4 mainLightColor;
                public Vector4[] attenuationPositionRange;
                public Vector4[] attenuationParameters;
                public Vector4[] attenuationCurveA;
                public Vector4[] attenuationCurveB;
                public int attenuationLightCount;
                public bool hasSSSSProfileTexture;
                public bool useAccurateGBufferNormals;
                // The tiles of the screen. Without them the full shader covers the screen.
                public bool hasTiles;
                public BufferHandle tileKinds, tiles, tileArguments;
                public Vector4 tileParameters;
                public LocalKeyword simpleKeyword, tileDrawKeyword;
            }

            private class SSSSPassData
            {
                public TextureHandle source, depth;
                public Material material;
                public int passIndex;
                // The tiles of the blur. Without them the blur covers the screen.
                public bool hasTiles;
                public BufferHandle tiles, arguments;
                public int argumentsOffset;
                public Vector4 tileParameters;
            }

            #region Subsurface Tiles
            // LoogaSubsurfaceTiles.compute TILE_SIZE.
            private const int SubsurfaceTileSize = 16;
            // The bytes of the arguments of one draw: 4 words.
            private const int SubsurfaceArgumentBytes = 16;
            private static readonly int TileProfileID = Shader.PropertyToID("_Profile");
            private static readonly int TileProfileExtraID = Shader.PropertyToID("_ProfileExtra");
            private static readonly int TileMaskID = Shader.PropertyToID("_TileMask");
            private static readonly int TileListID = Shader.PropertyToID("_Tiles");
            private static readonly int TileArgumentsID = Shader.PropertyToID("_Arguments");
            private static readonly int TileCountID = Shader.PropertyToID("_TileCount");
            private static readonly int SubsurfaceTilesID = Shader.PropertyToID("_SubsurfaceTiles");
            private static readonly int SubsurfaceTileParametersID = Shader.PropertyToID("_SubsurfaceTileParameters");
            private static readonly int BlitTextureID = Shader.PropertyToID("_BlitTexture");

            private class SubsurfaceTileData
            {
                public ComputeShader shader;
                public TextureHandle profile, profileExtra;
                public BufferHandle mask, tiles, arguments;
                public int width, height;
            }

            // True when a pass can draw this target in tiles.
            private static bool SupportsTiles(in RenderTextureDescriptor target)
            {
                // The lists hold pixels of one 2D image in its full size.
                bool isScaled = target.useDynamicScale &&
                    (ScalableBufferManager.widthScaleFactor < 1f || ScalableBufferManager.heightScaleFactor < 1f);
                return SystemInfo.supportsComputeShaders && SystemInfo.supportsIndirectArgumentsBuffer &&
                    target.dimension == TextureDimension.Tex2D && !isScaled;
            }

            // Lists the screen tiles with skin, as the subsurface tiles of Unreal. The first list is for the vertical pass. The
            // second one is for the horizontal pass and also has the tiles that the vertical pass reads.
            private SubsurfaceTileData RecordSubsurfaceTiles(RenderGraph renderGraph, TextureHandle profile,
                TextureHandle profileExtra, int width, int height)
            {
                using var builder = renderGraph.AddComputePass("Looga Subsurface Tiles", out SubsurfaceTileData passData);
                passData.shader = _feature._subsurfaceTiles;
                passData.profile = profile;
                passData.profileExtra = profileExtra;
                passData.width = (width + SubsurfaceTileSize - 1) / SubsurfaceTileSize;
                passData.height = (height + SubsurfaceTileSize - 1) / SubsurfaceTileSize;
                int count = passData.width * passData.height;
                passData.mask = renderGraph.CreateBuffer(new BufferDesc(count, sizeof(uint)) { name = "Looga Subsurface Tile Mask" });
                passData.tiles = renderGraph.CreateBuffer(new BufferDesc(count * 2, sizeof(uint)) { name = "Looga Subsurface Tiles" });
                passData.arguments = renderGraph.CreateBuffer(new BufferDesc(SubsurfaceArgumentBytes * 2 / sizeof(uint), sizeof(uint),
                    GraphicsBuffer.Target.IndirectArguments | GraphicsBuffer.Target.Raw) { name = "Looga Subsurface Arguments" });
                builder.UseTexture(profile, AccessFlags.Read);
                builder.UseTexture(profileExtra, AccessFlags.Read);
                builder.UseBuffer(passData.mask, AccessFlags.ReadWrite);
                builder.UseBuffer(passData.tiles, AccessFlags.Write);
                builder.UseBuffer(passData.arguments, AccessFlags.ReadWrite);
                builder.SetRenderFunc(static (SubsurfaceTileData data, ComputeGraphContext context) =>
                {
                    ComputeCommandBuffer cmd = context.cmd;
                    ComputeShader shader = data.shader;
                    cmd.SetComputeIntParams(shader, TileCountID, data.width, data.height);
                    int clear = shader.FindKernel("Clear");
                    cmd.SetComputeBufferParam(shader, clear, TileArgumentsID, data.arguments);
                    cmd.DispatchCompute(shader, clear, 1, 1, 1);
                    int classify = shader.FindKernel("Classify");
                    cmd.SetComputeTextureParam(shader, classify, TileProfileID, data.profile);
                    cmd.SetComputeTextureParam(shader, classify, TileProfileExtraID, data.profileExtra);
                    cmd.SetComputeBufferParam(shader, classify, TileMaskID, data.mask);
                    cmd.SetComputeBufferParam(shader, classify, TileListID, data.tiles);
                    cmd.SetComputeBufferParam(shader, classify, TileArgumentsID, data.arguments);
                    cmd.DispatchCompute(shader, classify, data.width, data.height, 1);
                    int grow = shader.FindKernel("Grow");
                    cmd.SetComputeBufferParam(shader, grow, TileMaskID, data.mask);
                    cmd.SetComputeBufferParam(shader, grow, TileListID, data.tiles);
                    cmd.SetComputeBufferParam(shader, grow, TileArgumentsID, data.arguments);
                    cmd.DispatchCompute(shader, grow, (data.width + 7) / 8, (data.height + 7) / 8, 1);
                });
                return passData;
            }

            // Gives a blur pass its tiles. grown: the list of the horizontal pass.
            private static void UseSubsurfaceTiles(IRasterRenderGraphBuilder builder, SSSSPassData passData, SubsurfaceTileData tiles,
                bool grown, int width, int height)
            {
                passData.hasTiles = tiles != null;
                if (tiles == null) return;

                passData.tiles = tiles.tiles;
                passData.arguments = tiles.arguments;
                passData.argumentsOffset = grown ? SubsurfaceArgumentBytes : 0;
                passData.tileParameters = new Vector4(width, height, grown ? tiles.width * tiles.height : 0, SubsurfaceTileSize);
                builder.UseBuffer(tiles.tiles, AccessFlags.Read);
                builder.UseBuffer(tiles.arguments, AccessFlags.Read);
            }

            private static void DrawSubsurfaceBlur(SSSSPassData data, RasterCommandBuffer cmd)
            {
                if (!data.hasTiles)
                {
                    Blitter.BlitTexture(cmd, data.source, new Vector4(1, 1, 0, 0), data.material, data.passIndex);
                    return;
                }
                cmd.SetGlobalTexture(BlitTextureID, data.source);
                cmd.SetGlobalBuffer(SubsurfaceTilesID, data.tiles);
                cmd.SetGlobalVector(SubsurfaceTileParametersID, data.tileParameters);
                // The tile passes follow the two full-screen passes.
                cmd.DrawProceduralIndirect(Matrix4x4.identity, data.material, data.passIndex + 2, MeshTopology.Triangles,
                    data.arguments, data.argumentsOffset);
            }
            #endregion

            #region Lighting Tiles
            // LOOGA_LIGHTING_TILE_SIZE in LoogaLightingTiles.hlsl.
            private const int LightingTileSize = 16;
            // The material flags of LoogaLightingHelpers.hlsl and URP that change the light: receive shadows off (1), specular highlights
            // off (2), specular workflow (8), environment reflections off (16) and dual lobe (32).
            private const int FullLightingFlags = 1 | 2 | 8 | 16 | 32;
            // LOOGA_MATERIAL_FLAG_ADVANCED_DATA: the material has parameters for some lighting models.
            private const int ModelParameterFlag = 64;
            private static readonly int TileDepthID = Shader.PropertyToID("_Depth");
            private static readonly int TileMaterialFlagsID = Shader.PropertyToID("_MaterialFlags");
            private static readonly int TileKindsID = Shader.PropertyToID("_TileKinds");
            private static readonly int TileTargetSizeID = Shader.PropertyToID("_TargetSize");
            private static readonly int TileFullFlagsID = Shader.PropertyToID("_FullFlags");
            private static readonly int TileHasProfilesID = Shader.PropertyToID("_HasProfiles");
            private static readonly int TileSkyIsDrawnID = Shader.PropertyToID("_SkyIsDrawn");
            private static readonly int LightingTileKindsID = Shader.PropertyToID("_LoogaLightingTileKinds");
            private static readonly int LightingTilesID = Shader.PropertyToID("_LoogaLightingTiles");
            private static readonly int LightingTileParametersID = Shader.PropertyToID("_LoogaLightingTileParameters");

            private class LightingTileData
            {
                public ComputeShader shader;
                public TextureHandle depth, materialFlags, profile, profileExtra;
                public BufferHandle kinds, tiles, arguments;
                public int width, height, fullFlags;
                public Vector2 targetSize;
                public bool hasProfiles, skyIsDrawn;
            }

            private bool UsesLightingTiles(in RenderTextureDescriptor target)
            {
                return LightingTiles && _feature._lightingTiles && _feature._lightingTiles.HasKernel("Classify") &&
                    _feature._simpleLightingKeyword.isValid && _feature._tileDrawKeyword.isValid && SupportsTiles(target);
            }

            // True when URP draws a sky over all pixels without a surface.
            private static bool DrawsSky(UniversalCameraData cameraData)
            {
                Camera camera = cameraData.camera;
                if (camera.clearFlags != CameraClearFlags.Skybox || cameraData.renderType != CameraRenderType.Base) return false;

                return camera.TryGetComponent(out Skybox skybox) ? skybox.material : RenderSettings.skybox;
            }

            // Sorts the screen tiles by the light that they need (LoogaLightingTiles.compute).
            private LightingTileData RecordLightingTiles(RenderGraph renderGraph, UniversalCameraData cameraData, TextureHandle depth,
                TextureHandle materialFlags, TextureHandle profile, TextureHandle profileExtra, int width, int height)
            {
                using var builder = renderGraph.AddComputePass("Looga Lighting Tiles", out LightingTileData passData);
                passData.shader = _feature._lightingTiles;
                passData.depth = depth;
                passData.materialFlags = materialFlags;
                passData.hasProfiles = profile.IsValid();
                passData.profile = passData.hasProfiles ? profile : renderGraph.defaultResources.blackTexture;
                passData.profileExtra = passData.hasProfiles ? profileExtra : renderGraph.defaultResources.blackTexture;
                passData.skyIsDrawn = DrawsSky(cameraData);
                passData.fullFlags = FullLightingFlags | (_feature.HasModelParameters ? ModelParameterFlag : 0);
                passData.targetSize = new Vector2(width, height);
                passData.width = (width + LightingTileSize - 1) / LightingTileSize;
                passData.height = (height + LightingTileSize - 1) / LightingTileSize;
                int count = passData.width * passData.height;
                passData.kinds = renderGraph.CreateBuffer(new BufferDesc(count, sizeof(uint)) { name = "Looga Lighting Tile Kinds" });
                passData.tiles = renderGraph.CreateBuffer(new BufferDesc(count, sizeof(uint)) { name = "Looga Lighting Tiles" });
                passData.arguments = renderGraph.CreateBuffer(new BufferDesc(4, sizeof(uint),
                    GraphicsBuffer.Target.IndirectArguments | GraphicsBuffer.Target.Raw) { name = "Looga Lighting Tile Arguments" });
                builder.UseTexture(passData.depth, AccessFlags.Read);
                builder.UseTexture(passData.materialFlags, AccessFlags.Read);
                builder.UseTexture(passData.profile, AccessFlags.Read);
                builder.UseTexture(passData.profileExtra, AccessFlags.Read);
                builder.UseBuffer(passData.kinds, AccessFlags.Write);
                builder.UseBuffer(passData.tiles, AccessFlags.Write);
                builder.UseBuffer(passData.arguments, AccessFlags.ReadWrite);
                builder.SetRenderFunc(static (LightingTileData data, ComputeGraphContext context) =>
                {
                    ComputeCommandBuffer cmd = context.cmd;
                    ComputeShader shader = data.shader;
                    int clear = shader.FindKernel("Clear");
                    cmd.SetComputeBufferParam(shader, clear, TileArgumentsID, data.arguments);
                    cmd.DispatchCompute(shader, clear, 1, 1, 1);
                    int classify = shader.FindKernel("Classify");
                    cmd.SetComputeIntParams(shader, TileCountID, data.width, data.height);
                    cmd.SetComputeVectorParam(shader, TileTargetSizeID, data.targetSize);
                    cmd.SetComputeIntParam(shader, TileFullFlagsID, data.fullFlags);
                    cmd.SetComputeIntParam(shader, TileHasProfilesID, data.hasProfiles ? 1 : 0);
                    cmd.SetComputeIntParam(shader, TileSkyIsDrawnID, data.skyIsDrawn ? 1 : 0);
                    cmd.SetComputeTextureParam(shader, classify, TileDepthID, data.depth);
                    cmd.SetComputeTextureParam(shader, classify, TileMaterialFlagsID, data.materialFlags);
                    cmd.SetComputeTextureParam(shader, classify, TileProfileID, data.profile);
                    cmd.SetComputeTextureParam(shader, classify, TileProfileExtraID, data.profileExtra);
                    cmd.SetComputeBufferParam(shader, classify, TileKindsID, data.kinds);
                    cmd.SetComputeBufferParam(shader, classify, TileListID, data.tiles);
                    cmd.SetComputeBufferParam(shader, classify, TileArgumentsID, data.arguments);
                    cmd.DispatchCompute(shader, classify, data.width, data.height, 1);
                });
                return passData;
            }

            // Gives the lighting pass its tiles.
            private void UseLightingTiles(IRasterRenderGraphBuilder builder, LightingPassData passData, LightingTileData tiles)
            {
                passData.hasTiles = tiles != null;
                if (tiles == null) return;

                passData.tileKinds = tiles.kinds;
                passData.tiles = tiles.tiles;
                passData.tileArguments = tiles.arguments;
                passData.tileParameters = new Vector4(tiles.targetSize.x, tiles.targetSize.y, tiles.width, 0f);
                passData.simpleKeyword = _feature._simpleLightingKeyword;
                passData.tileDrawKeyword = _feature._tileDrawKeyword;
                builder.UseBuffer(tiles.kinds, AccessFlags.Read);
                builder.UseBuffer(tiles.tiles, AccessFlags.Read);
                builder.UseBuffer(tiles.arguments, AccessFlags.Read);
            }

            private static void DrawLighting(LightingPassData data, RasterCommandBuffer cmd)
            {
                if (!data.hasTiles)
                {
                    Blitter.BlitTexture(cmd, new Vector4(1, 1, 0, 0), data.material, 0);
                    return;
                }
                cmd.SetGlobalBuffer(LightingTileKindsID, data.tileKinds);
                cmd.SetGlobalBuffer(LightingTilesID, data.tiles);
                cmd.SetGlobalVector(LightingTileParametersID, data.tileParameters);
                // One draw for all simple tiles: separate squares would light the pixels on their diagonals twice.
                cmd.SetKeyword(data.material, data.simpleKeyword, true);
                Blitter.BlitTexture(cmd, new Vector4(1, 1, 0, 0), data.material, 0);
                cmd.SetKeyword(data.material, data.simpleKeyword, false);
                cmd.SetKeyword(data.material, data.tileDrawKeyword, true);
                cmd.DrawProceduralIndirect(Matrix4x4.identity, data.material, 0, MeshTopology.Triangles, data.tileArguments, 0);
                cmd.SetKeyword(data.material, data.tileDrawKeyword, false);
            }
            #endregion

            private class DrawProfileData { public RendererListHandle rendererList; }
            private class BlitPassData
            {
                public TextureHandle source;
            }

            private class StencilClearPassData
            {
                public Material material;
                public int passIndex;
            }

            public override void RecordRenderGraph(RenderGraph renderGraph, ContextContainer frameData)
            {
                UniversalResourceData resourceData = frameData.Get<UniversalResourceData>();
                UniversalCameraData cameraData = frameData.Get<UniversalCameraData>();

                if (_feature._activeLightingMaterial == null) return;

                UniversalLightData lightData = frameData.Get<UniversalLightData>();
                GetMainLightConstants(lightData, out Vector4 mainLightPosition, out Vector4 mainLightColor);
                int attenuationLightCount = BuildAdditionalLightAttenuationData(lightData);

                TextureHandle activeColor = resourceData.activeColorTexture;
                TextureHandle hardwareDepth = resourceData.activeDepthTexture;
                TextureHandle stencilTexture = resourceData.activeDepthTexture;

                RenderTextureDescriptor desc = cameraData.cameraTargetDescriptor;
                desc.depthBufferBits = 0;

                TextureHandle tempLightingTarget = renderGraph.CreateTexture(new TextureDesc(desc)
                {
                    name = "Looga Lighting Target", enableRandomWrite = true, clearBuffer = true, clearColor = Color.clear
                });

                TextureHandle ssssProfileTarget = TextureHandle.nullHandle;
                TextureHandle materialExtrasTarget = TextureHandle.nullHandle;
                TextureHandle modelParametersTarget = TextureHandle.nullHandle;

                if (_feature.DrawsMaterialExtras && hardwareDepth.IsValid())
                {
                    materialExtrasTarget = renderGraph.CreateTexture(new TextureDesc(desc)
                    {
                        name = "Looga Material Extras Target", colorFormat = UnityEngine.Experimental.Rendering.GraphicsFormat.R8G8B8A8_UNorm, clearBuffer = true, clearColor = Color.clear
                    });

                    modelParametersTarget = renderGraph.CreateTexture(new TextureDesc(desc)
                    {
                        name = "Looga Model Parameters Target", colorFormat = UnityEngine.Experimental.Rendering.GraphicsFormat.R8G8B8A8_UNorm, clearBuffer = true, clearColor = Color.clear
                    });

                    using (var builder = renderGraph.AddRasterRenderPass<DrawProfileData>("Looga Material Extras Draw", out var passData))
                    {
                        builder.SetRenderAttachment(materialExtrasTarget, 0, AccessFlags.Write);
                        builder.SetRenderAttachment(modelParametersTarget, 1, AccessFlags.Write);
                        builder.SetRenderAttachmentDepth(hardwareDepth, AccessFlags.Read);

                        UniversalRenderingData urpRenderingData = frameData.Get<UniversalRenderingData>();
                        DrawingSettings drawingSettings = new DrawingSettings(LoogaMaterialExtrasTagId, new SortingSettings(cameraData.camera));
                        FilteringSettings filteringSettings = new FilteringSettings(RenderQueueRange.opaque);

                        passData.rendererList = renderGraph.CreateRendererList(new RendererListParams(urpRenderingData.cullResults, drawingSettings, filteringSettings));
                        builder.UseRendererList(passData.rendererList);

                        builder.SetRenderFunc((DrawProfileData data, RasterGraphContext context) => context.cmd.DrawRendererList(data.rendererList));
                    }
                }

                TextureHandle ssssProfileExtraTarget = TextureHandle.nullHandle;

                bool needsScatteringProfiles = _feature.enableSubsurfaceScattering || _feature.enableBacklighting;
                if (needsScatteringProfiles && _feature._ssssMaterial != null && hardwareDepth.IsValid())
                {
                    ssssProfileTarget = renderGraph.CreateTexture(new TextureDesc(desc)
                    {
                        name = "SSSS Profile Target", colorFormat = UnityEngine.Experimental.Rendering.GraphicsFormat.R8G8B8A8_UNorm, clearBuffer = true, clearColor = Color.clear
                    });

                    ssssProfileExtraTarget = renderGraph.CreateTexture(new TextureDesc(desc)
                    {
                        name = "SSSS Profile Extra Target", colorFormat = UnityEngine.Experimental.Rendering.GraphicsFormat.R8G8B8A8_UNorm, clearBuffer = true, clearColor = Color.clear
                    });

                    using (var builder = renderGraph.AddRasterRenderPass<DrawProfileData>("Looga SSSS Profile Draw", out var passData))
                    {
                        builder.SetRenderAttachment(ssssProfileTarget, 0, AccessFlags.Write);
                        builder.SetRenderAttachment(ssssProfileExtraTarget, 1, AccessFlags.Write);
                        builder.SetRenderAttachmentDepth(hardwareDepth, AccessFlags.Read);

                        UniversalRenderingData urpRenderingData = frameData.Get<UniversalRenderingData>();
                        DrawingSettings drawingSettings = new DrawingSettings(SSSSProfileTagId, new SortingSettings(cameraData.camera));
                        FilteringSettings filteringSettings = new FilteringSettings(RenderQueueRange.opaque);

                        passData.rendererList = renderGraph.CreateRendererList(new RendererListParams(urpRenderingData.cullResults, drawingSettings, filteringSettings));
                        builder.UseRendererList(passData.rendererList);

                        builder.SetRenderFunc((DrawProfileData data, RasterGraphContext context) => context.cmd.DrawRendererList(data.rendererList));
                    }
                }

                bool hasTiles = UsesLightingTiles(desc) && hardwareDepth.IsValid() && resourceData.gBuffer is { Length: > 0 } &&
                    resourceData.gBuffer[0].IsValid();
                LightingTileData lightingTiles = hasTiles
                    ? RecordLightingTiles(renderGraph, cameraData, hardwareDepth, resourceData.gBuffer[0], ssssProfileTarget,
                        ssssProfileExtraTarget, desc.width, desc.height)
                    : null;

                using (var builder = renderGraph.AddRasterRenderPass<LightingPassData>("Looga Lighting Evaluation", out var passData))
                {
                    UseLightingTiles(builder, passData, lightingTiles);
                    passData.material = _feature._activeLightingMaterial;
                    passData.sourceColorTexture = activeColor;
                    passData.depthTexture = hardwareDepth;
                    passData.ssssProfileTexture = ssssProfileTarget;
                    passData.ssssProfileExtraTexture = ssssProfileExtraTarget;
                    passData.materialExtrasTexture = materialExtrasTarget;
                    passData.modelParametersTexture = modelParametersTarget;
                    passData.mainLightPosition = mainLightPosition;
                    passData.mainLightColor = mainLightColor;
                    passData.attenuationPositionRange = _attenuationPositionRange;
                    passData.attenuationParameters = _attenuationParameters;
                    passData.attenuationCurveA = _attenuationCurveA;
                    passData.attenuationCurveB = _attenuationCurveB;
                    passData.attenuationLightCount = attenuationLightCount;
                    passData.hasSSSSProfileTexture = ssssProfileTarget.IsValid();
                    passData.useAccurateGBufferNormals = UsesAccurateGBufferNormals(_renderer);

                    TextureHandle[] currentGBuffers = resourceData.gBuffer;
                    if (currentGBuffers != null)
                    {
                        int renderingLayersIndex = GetDeferredGBufferIndex(_renderer, "GBufferRenderingLayers");
                        int shadowMaskIndex = GetDeferredGBufferIndex(_renderer, "GBufferShadowMask");
                        passData.gBuffers = new TextureHandle[Mathf.Min(3, currentGBuffers.Length)];

                        for (int i = 0; i < passData.gBuffers.Length; i++)
                            passData.gBuffers[i] = currentGBuffers[i];

                        if (renderingLayersIndex >= 0 && renderingLayersIndex < currentGBuffers.Length)
                            passData.renderingLayersTexture = currentGBuffers[renderingLayersIndex];
                        if (shadowMaskIndex >= 0 && shadowMaskIndex < currentGBuffers.Length)
                            passData.shadowMaskTexture = currentGBuffers[shadowMaskIndex];

                        for (int i = 0; i < passData.gBuffers.Length; i++)
                        {
                            if (passData.gBuffers[i].IsValid())
                                builder.UseTexture(passData.gBuffers[i], AccessFlags.Read);
                        }
                    }

                    if (passData.depthTexture.IsValid()) builder.UseTexture(passData.depthTexture, AccessFlags.Read);
                    if (passData.sourceColorTexture.IsValid()) builder.UseTexture(passData.sourceColorTexture, AccessFlags.Read);
                    if (passData.ssssProfileTexture.IsValid()) builder.UseTexture(passData.ssssProfileTexture, AccessFlags.Read);
                    if (passData.ssssProfileExtraTexture.IsValid()) builder.UseTexture(passData.ssssProfileExtraTexture, AccessFlags.Read);
                    if (passData.materialExtrasTexture.IsValid()) builder.UseTexture(passData.materialExtrasTexture, AccessFlags.Read);
                    if (passData.modelParametersTexture.IsValid()) builder.UseTexture(passData.modelParametersTexture, AccessFlags.Read);
                    if (passData.renderingLayersTexture.IsValid()) builder.UseTexture(passData.renderingLayersTexture, AccessFlags.Read);
                    if (passData.shadowMaskTexture.IsValid()) builder.UseTexture(passData.shadowMaskTexture, AccessFlags.Read);

                    // The deferred lighting shader reads URP-managed globals such as
                    // screen-space shadows, SSAO, light cookies, and shadow atlases.
                    builder.UseAllGlobalTextures(true);
                    builder.SetRenderAttachment(tempLightingTarget, 0, AccessFlags.Write);
                    builder.AllowGlobalStateModification(true);

                    builder.SetRenderFunc((LightingPassData data, RasterGraphContext context) =>
                    {
                        RasterCommandBuffer cmd = context.cmd;
                        if (data.gBuffers != null)
                        {
                            for (int i = 0; i < data.gBuffers.Length; i++)
                                if (data.gBuffers[i].IsValid()) cmd.SetGlobalTexture(ShaderGBufferIDs[i], data.gBuffers[i]);
                        }

                        if (data.depthTexture.IsValid()) BindLightingDepth(cmd, data.depthTexture);
                        if (data.sourceColorTexture.IsValid()) cmd.SetGlobalTexture(LoogaSourceColorTextureID, data.sourceColorTexture);
                        if (data.ssssProfileTexture.IsValid()) cmd.SetGlobalTexture(SSSSProfileTextureID, data.ssssProfileTexture);
                        if (data.ssssProfileExtraTexture.IsValid()) cmd.SetGlobalTexture(SSSSProfileExtraTextureID, data.ssssProfileExtraTexture);
                        if (data.materialExtrasTexture.IsValid()) cmd.SetGlobalTexture(LoogaMaterialExtrasTextureID, data.materialExtrasTexture);
                        if (data.modelParametersTexture.IsValid()) cmd.SetGlobalTexture(LoogaModelParametersTextureID, data.modelParametersTexture);
                        cmd.SetGlobalInteger(LoogaHasSSSSProfileTextureID, data.hasSSSSProfileTexture ? 1 : 0);
                        cmd.SetGlobalInteger(LoogaHasRenderingLayersTextureID, data.renderingLayersTexture.IsValid() ? 1 : 0);
                        if (data.renderingLayersTexture.IsValid()) cmd.SetGlobalTexture(LoogaRenderingLayersTextureID, data.renderingLayersTexture);
                        cmd.SetGlobalInteger(LoogaHasShadowMaskTextureID, data.shadowMaskTexture.IsValid() ? 1 : 0);
                        if (data.shadowMaskTexture.IsValid()) cmd.SetGlobalTexture(LoogaShadowMaskTextureID, data.shadowMaskTexture);
                        cmd.SetGlobalInteger(GBufferNormalsAreOctID, data.useAccurateGBufferNormals ? 1 : 0);
                        cmd.SetGlobalVector(MainLightPositionID, data.mainLightPosition);
                        cmd.SetGlobalVector(MainLightColorID, data.mainLightColor);
                        cmd.SetGlobalInteger(
                            AdditionalLightAttenuationCountID,
                            data.attenuationLightCount);
                        if (data.attenuationLightCount > 0)
                        {
                            cmd.SetGlobalVectorArray(
                                AdditionalLightAttenuationPositionRangeID,
                                data.attenuationPositionRange);
                            cmd.SetGlobalVectorArray(
                                AdditionalLightAttenuationParametersID,
                                data.attenuationParameters);
                            cmd.SetGlobalVectorArray(
                                AdditionalLightAttenuationCurveAID,
                                data.attenuationCurveA);
                            cmd.SetGlobalVectorArray(
                                AdditionalLightAttenuationCurveBID,
                                data.attenuationCurveB);
                        }

                        DrawLighting(data, cmd);
                        // Later cameras without this pass keep the sky visibility in their G-buffer passes.
                        cmd.SetGlobalInteger(DeferredSkyVisibilityID, 0);
                    });
                }

                if (_feature.enableSubsurfaceScattering && ssssProfileTarget.IsValid())
                {
                    TextureHandle ssssPingPong = renderGraph.CreateTexture(new TextureDesc(desc)
                    {
                        // The same description as later full-screen targets (the temporal anti-aliasing output), so the render
                        // graph gives them the same memory.
                        name = "SSSS PingPong Target", enableRandomWrite = true
                    });

                    SubsurfaceTileData tiles = SubsurfaceTiles && _feature._subsurfaceTiles && SupportsTiles(desc)
                        ? RecordSubsurfaceTiles(renderGraph, ssssProfileTarget, ssssProfileExtraTarget, desc.width, desc.height)
                        : null;

                    using (var builder = renderGraph.AddRasterRenderPass<SSSSPassData>("Looga SSSS Horizontal", out var passData))
                    {
                        UseSubsurfaceTiles(builder, passData, tiles, true, desc.width, desc.height);
                        passData.source = tempLightingTarget;
                        passData.depth = hardwareDepth;
                        passData.material = _feature._ssssMaterial;
                        passData.passIndex = 0;

                        builder.UseTexture(passData.source, AccessFlags.Read);
                        builder.SetRenderAttachment(ssssPingPong, 0, AccessFlags.Write);
                        builder.UseTexture(passData.depth, AccessFlags.Read);
                        builder.UseTexture(ssssProfileTarget, AccessFlags.Read);
                        builder.UseTexture(ssssProfileExtraTarget, AccessFlags.Read);
                        builder.AllowGlobalStateModification(true);

                        builder.SetRenderFunc((SSSSPassData data, RasterGraphContext context) =>
                        {
                            BindLightingDepth(context.cmd, data.depth);
                            context.cmd.SetGlobalTexture(SSSSProfileTextureID, ssssProfileTarget);
                            context.cmd.SetGlobalTexture(SSSSProfileExtraTextureID, ssssProfileExtraTarget);
                            DrawSubsurfaceBlur(data, context.cmd);
                        });
                    }

                    using (var builder = renderGraph.AddRasterRenderPass<SSSSPassData>("Looga SSSS Vertical", out var passData))
                    {
                        UseSubsurfaceTiles(builder, passData, tiles, false, desc.width, desc.height);
                        passData.source = ssssPingPong;
                        passData.depth = hardwareDepth;
                        passData.material = _feature._ssssMaterial;
                        passData.passIndex = 1;

                        builder.UseTexture(passData.source, AccessFlags.Read);
                        // The tiles leave the other pixels as they are, so the pass keeps the lit image.
                        builder.SetRenderAttachment(tempLightingTarget, 0, tiles != null ? AccessFlags.ReadWrite : AccessFlags.Write);
                        builder.UseTexture(passData.depth, AccessFlags.Read);
                        builder.UseTexture(ssssProfileTarget, AccessFlags.Read);
                        builder.UseTexture(ssssProfileExtraTarget, AccessFlags.Read);
                        builder.AllowGlobalStateModification(true);

                        builder.SetRenderFunc((SSSSPassData data, RasterGraphContext context) =>
                        {
                            BindLightingDepth(context.cmd, data.depth);
                            context.cmd.SetGlobalTexture(SSSSProfileTextureID, ssssProfileTarget);
                            context.cmd.SetGlobalTexture(SSSSProfileExtraTextureID, ssssProfileExtraTarget);
                            DrawSubsurfaceBlur(data, context.cmd);
                        });
                    }
                }

                // The lit image becomes the camera color (no full-screen copy, 0.14 ms at 4K). Only a back buffer
                // target cannot be replaced: then the lit image is copied into it.
                if (!resourceData.isActiveTargetBackBuffer)
                {
                    resourceData.cameraColor = tempLightingTarget;
                    activeColor = tempLightingTarget;
                }
                else
                {
                    using (var builder = renderGraph.AddRasterRenderPass<BlitPassData>("Looga Lighting Blit", out var passData))
                    {
                        passData.source = tempLightingTarget;

                        builder.UseTexture(passData.source, AccessFlags.Read);

                        builder.SetRenderAttachment(activeColor, 0, AccessFlags.Write);

                        builder.SetRenderFunc((BlitPassData data, RasterGraphContext context) =>
                        {
                            RasterCommandBuffer cmd = context.cmd;
                            Blitter.BlitTexture(cmd, data.source, new Vector4(1,1,0,0), 0.0f, false);
                        });
                    }
                }

                if (stencilTexture.IsValid())
                {
                    using (var builder = renderGraph.AddRasterRenderPass<StencilClearPassData>("Looga Clear Deferred Stencil", out var passData))
                    {
                        passData.material = _feature._activeLightingMaterial;
                        passData.passIndex = ClearDeferredStencilPass;

                        // The fullscreen pass only clears deferred stencil bits. Preserve the
                        // existing hardware depth so later forward/transparent draws still test
                        // against opaque geometry and custom overlay depth.
                        // Keep the current lighting target bound as a read-only color attachment.
                        // The shader uses ColorMask 0, but the explicit attachment is required to
                        // continue D3D12 native render-pass local-preserve state from the preceding
                        // lighting blit without modifying any color samples.
                        builder.SetRenderAttachment(activeColor, 0, AccessFlags.Read);
                        builder.SetRenderAttachmentDepth(stencilTexture, AccessFlags.ReadWrite);
                        builder.AllowGlobalStateModification(true);

                        builder.SetRenderFunc((StencilClearPassData data, RasterGraphContext context) =>
                        {
                            RasterCommandBuffer cmd = context.cmd;

                            if (data.material != null)
                                Blitter.BlitTexture(cmd, new Vector4(1,1,0,0), data.material, data.passIndex);
                        });
                    }
                }
            }

            private int BuildAdditionalLightAttenuationData(
                UniversalLightData lightData)
            {
                _feature.BuildDefaultAttenuationData(
                    LightType.Point,
                    out Vector4 pointParameters,
                    out Vector4 pointCurveA,
                    out Vector4 pointCurveB);
                _feature.BuildDefaultAttenuationData(
                    LightType.Spot,
                    out Vector4 spotParameters,
                    out Vector4 spotCurveA,
                    out Vector4 spotCurveB);

                int additionalLightIndex = 0;

                for (int visibleLightIndex = 0;
                     visibleLightIndex < lightData.visibleLights.Length;
                     visibleLightIndex++)
                {
                    if (visibleLightIndex == lightData.mainLightIndex)
                        continue;

                    if (additionalLightIndex >= MaxVisibleAdditionalLights)
                        break;

                    VisibleLight visibleLight = lightData.visibleLights[visibleLightIndex];
                    Vector4 position = visibleLight.localToWorldMatrix.GetColumn(3);
                    bool supportsDistanceAttenuation =
                        visibleLight.lightType == LightType.Point ||
                        visibleLight.lightType == LightType.Spot;
                    float range = supportsDistanceAttenuation
                        ? Mathf.Max(visibleLight.range, 0.001f)
                        : 0f;
                    _attenuationPositionRange[additionalLightIndex] = new Vector4(
                        position.x,
                        position.y,
                        position.z,
                        range);

                    LoogaLightAttenuation attenuation = null;
                    if (visibleLight.light != null)
                    {
                        visibleLight.light.TryGetComponent(out attenuation);
                    }
                    if (attenuation != null && attenuation.isActiveAndEnabled)
                    {
                        attenuation.GetShaderData(
                            out _attenuationParameters[additionalLightIndex],
                            out _attenuationCurveA[additionalLightIndex],
                            out _attenuationCurveB[additionalLightIndex]);
                    }
                    else
                    {
                        switch (visibleLight.lightType)
                        {
                            case LightType.Point:
                                _attenuationParameters[additionalLightIndex] =
                                    pointParameters;
                                _attenuationCurveA[additionalLightIndex] = pointCurveA;
                                _attenuationCurveB[additionalLightIndex] = pointCurveB;
                                break;
                            case LightType.Spot:
                                _attenuationParameters[additionalLightIndex] =
                                    spotParameters;
                                _attenuationCurveA[additionalLightIndex] = spotCurveA;
                                _attenuationCurveB[additionalLightIndex] = spotCurveB;
                                break;
                            default:
                                _attenuationParameters[additionalLightIndex] = Vector4.zero;
                                _attenuationCurveA[additionalLightIndex] = Vector4.zero;
                                _attenuationCurveB[additionalLightIndex] = Vector4.zero;
                                break;
                        }
                    }

                    additionalLightIndex++;
                }

                return additionalLightIndex;
            }

            private static void GetMainLightConstants(UniversalLightData lightData, out Vector4 lightPosition, out Vector4 lightColor)
            {
                lightPosition = new Vector4(0f, 0f, 1f, 0f);
                lightColor = Vector4.zero;

                int mainLightIndex = lightData.mainLightIndex;
                if (mainLightIndex < 0 || mainLightIndex >= lightData.visibleLights.Length)
                    return;

                VisibleLight visibleLight = lightData.visibleLights[mainLightIndex];
                Matrix4x4 lightLocalToWorld = visibleLight.localToWorldMatrix;

                if (visibleLight.lightType == LightType.Directional)
                {
                    Vector4 direction = -lightLocalToWorld.GetColumn(2);
                    lightPosition = new Vector4(direction.x, direction.y, direction.z, 0f);
                }
                else
                {
                    Vector4 position = lightLocalToWorld.GetColumn(3);
                    lightPosition = new Vector4(position.x, position.y, position.z, 1f);
                }

                lightColor = visibleLight.finalColor;
            }
        }
    }

}
