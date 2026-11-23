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
        [InspectorName("External Indirect Diffuse")]
        [Tooltip("Another renderer feature adds the indirect diffuse light after the opaques, for example ray-traced " +
                 "global illumination. The G-buffer passes then store no ambient diffuse light, and the Looga pixels " +
                 "get the URP Lit stencil mark after the deferred lights, so that feature finds them. Forward and " +
                 "transparent surfaces keep their ambient light. It applies only while a source is active " +
                 "(SetExternalIndirectDiffuseSource), so the Looga ambient returns when the source is off.")]
        public bool externalIndirectDiffuse;
        [HideInInspector] public Shader masterDeferredShader;

        private Material _activeLightingMaterial;
        private int _activeLightingMaterialModel = int.MinValue;
        private Material _ssssMaterial;

        private CustomLightingPass _customLightingPass;
        private ExternalIndirectGlobalPass _externalIndirectGlobalPass;
        private ExternalIndirectStencilPass _externalIndirectStencilPass;

        // Passes of the Master Deferred shader that clear or change the deferred stencil material bits.
        private const int ClearDeferredStencilPass = 1;
        private const int HoldDeferredStencilPass = 2;
        private const int ExternalIndirectStencilPassIndex = 3;
        private static readonly int ExternalIndirectDiffuseID = Shader.PropertyToID("_LoogaExternalIndirectDiffuse");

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

        // True when the material extras pass writes data that the lighting pass reads. Model parameters are
        // per-material only for these models. The other models encode zero, which equals their default. Material
        // extras carry only the secondary lobe of dual-lobe materials.
        private bool DrawsMaterialExtras => enableAdvancedMaterialData && (dualLobeMaterials ||
            activeLightingModel == LightingModel.Minnaert || activeLightingModel == LightingModel.Overwatch ||
            activeLightingModel == LightingModel.OrenNayar || activeLightingModel == LightingModel.Arkane);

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

                bool external = UsesExternalIndirectDiffuse;
                _externalIndirectGlobalPass ??= new ExternalIndirectGlobalPass();
                _externalIndirectGlobalPass.Setup(external);
                renderer.EnqueuePass(_externalIndirectGlobalPass);
                if (external)
                {
                    _externalIndirectStencilPass ??= new ExternalIndirectStencilPass(this);
                    renderer.EnqueuePass(_externalIndirectStencilPass);
                }
            }
        }

        // An older generated Master Deferred shader has no external indirect stencil passes.
        private bool UsesExternalIndirectDiffuse => externalIndirectDiffuse && HasExternalIndirectDiffuseSource() &&
            _activeLightingMaterial != null && _activeLightingMaterial.passCount > ExternalIndirectStencilPassIndex;

        // Objects that supply the external indirect diffuse light now, for example an enabled ray-traced GI component.
        private static readonly HashSet<Object> ExternalIndirectDiffuseSources = new();

        /// <summary>
        /// Mark a source of external indirect diffuse light as active or inactive. External Indirect Diffuse applies
        /// only while at least one source is active, so the scene keeps its Looga ambient light without one.
        /// </summary>
        public static void SetExternalIndirectDiffuseSource(Object source, bool active)
        {
            if (source == null) return;
            if (active) ExternalIndirectDiffuseSources.Add(source);
            else ExternalIndirectDiffuseSources.Remove(source);
        }

        // A destroyed source does not count.
        private static bool HasExternalIndirectDiffuseSource()
        {
            ExternalIndirectDiffuseSources.RemoveWhere(source => source == null);
            return ExternalIndirectDiffuseSources.Count > 0;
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
            }

            private class SSSSPassData { public TextureHandle source, depth; public Material material; public int passIndex; }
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

                using (var builder = renderGraph.AddRasterRenderPass<LightingPassData>("Looga Lighting Evaluation", out var passData))
                {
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

                        Blitter.BlitTexture(cmd, new Vector4(1,1,0,0), data.material, 0);
                    });
                }

                if (_feature.enableSubsurfaceScattering && ssssProfileTarget.IsValid())
                {
                    TextureHandle ssssPingPong = renderGraph.CreateTexture(new TextureDesc(desc) { name = "SSSS PingPong Target" });

                    using (var builder = renderGraph.AddRasterRenderPass<SSSSPassData>("Looga SSSS Horizontal", out var passData))
                    {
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
                            Blitter.BlitTexture(context.cmd, data.source, new Vector4(1, 1, 0, 0), data.material, data.passIndex);
                        });
                    }

                    using (var builder = renderGraph.AddRasterRenderPass<SSSSPassData>("Looga SSSS Vertical", out var passData))
                    {
                        passData.source = ssssPingPong;
                        passData.depth = hardwareDepth;
                        passData.material = _feature._ssssMaterial;
                        passData.passIndex = 1;

                        builder.UseTexture(passData.source, AccessFlags.Read);
                        builder.SetRenderAttachment(tempLightingTarget, 0, AccessFlags.Write);
                        builder.UseTexture(passData.depth, AccessFlags.Read);
                        builder.UseTexture(ssssProfileTarget, AccessFlags.Read);
                        builder.UseTexture(ssssProfileExtraTarget, AccessFlags.Read);
                        builder.AllowGlobalStateModification(true);

                        builder.SetRenderFunc((SSSSPassData data, RasterGraphContext context) =>
                        {
                            BindLightingDepth(context.cmd, data.depth);
                            context.cmd.SetGlobalTexture(SSSSProfileTextureID, ssssProfileTarget);
                            context.cmd.SetGlobalTexture(SSSSProfileExtraTextureID, ssssProfileExtraTarget);
                            Blitter.BlitTexture(context.cmd, data.source, new Vector4(1, 1, 0, 0), data.material, data.passIndex);
                        });
                    }
                }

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

                if (stencilTexture.IsValid())
                {
                    using (var builder = renderGraph.AddRasterRenderPass<StencilClearPassData>("Looga Clear Deferred Stencil", out var passData))
                    {
                        passData.material = _feature._activeLightingMaterial;
                        // External indirect diffuse: the material bits move to bit 128 until the URP lights are done.
                        passData.passIndex = _feature.UsesExternalIndirectDiffuse
                            ? HoldDeferredStencilPass
                            : ClearDeferredStencilPass;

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
                BuildDefaultAttenuationData(
                    LightType.Point,
                    out Vector4 pointParameters,
                    out Vector4 pointCurveA,
                    out Vector4 pointCurveB);
                BuildDefaultAttenuationData(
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

            private void BuildDefaultAttenuationData(
                LightType lightType,
                out Vector4 parameters,
                out Vector4 curveSamplesA,
                out Vector4 curveSamplesB)
            {
                LoogaLightAttenuationMode mode =
                    _feature.GetDefaultAttenuationMode(lightType);
                float rangeFadeStart = _feature.defaultRangeFadeStart;
                float sourceRadius = _feature.defaultSourceRadius;
                float falloffExponent = _feature.defaultFalloffExponent;
                AnimationCurve attenuationCurve = _feature.defaultAttenuationCurve;

                if (_feature.lightAttenuationConfiguration ==
                    LightAttenuationConfiguration.PerLightType)
                {
                    switch (lightType)
                    {
                        case LightType.Point:
                            rangeFadeStart = _feature.pointRangeFadeStart;
                            sourceRadius = _feature.pointSourceRadius;
                            falloffExponent = _feature.pointFalloffExponent;
                            attenuationCurve = _feature.pointAttenuationCurve;
                            break;
                        case LightType.Spot:
                            rangeFadeStart = _feature.spotRangeFadeStart;
                            sourceRadius = _feature.spotSourceRadius;
                            falloffExponent = _feature.spotFalloffExponent;
                            attenuationCurve = _feature.spotAttenuationCurve;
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

        // =======================================================================
        // EXTERNAL INDIRECT DIFFUSE
        // =======================================================================

        // Sets the G-buffer ambient switch (_LoogaExternalIndirectDiffuse) for each camera before the G-buffer passes.
        private class ExternalIndirectGlobalPass : ScriptableRenderPass
        {
            private float _value;

            private class PassData
            {
                public float value;
            }

            public ExternalIndirectGlobalPass()
            {
                renderPassEvent = RenderPassEvent.BeforeRenderingGbuffer;
            }

            public void Setup(bool external) => _value = external ? 1f : 0f;

            public override void RecordRenderGraph(RenderGraph renderGraph, ContextContainer frameData)
            {
                using var builder = renderGraph.AddUnsafePass<PassData>("Looga External Indirect Diffuse",
                    out PassData passData);
                passData.value = _value;
                builder.AllowPassCulling(false);
                builder.AllowGlobalStateModification(true);
                builder.SetRenderFunc((PassData data, UnsafeGraphContext context) =>
                    context.cmd.SetGlobalFloat(ExternalIndirectDiffuseID, data.value));
            }
        }

        // After the URP deferred lights: gives the Looga pixels the URP Lit stencil mark, so a feature that composes
        // indirect light onto Lit pixels after the opaques finds them. Then clears the G-buffer ambient switch, so
        // the G-buffer passes of other renderers keep their ambient light.
        private class ExternalIndirectStencilPass : ScriptableRenderPass
        {
            private readonly LoogaLightingFeature _feature;

            private class PassData
            {
                public Material material;
            }

            public ExternalIndirectStencilPass(LoogaLightingFeature feature)
            {
                _feature = feature;
                renderPassEvent = RenderPassEvent.AfterRenderingDeferredLights;
            }

            public override void RecordRenderGraph(RenderGraph renderGraph, ContextContainer frameData)
            {
                UniversalResourceData resourceData = frameData.Get<UniversalResourceData>();
                TextureHandle color = resourceData.activeColorTexture;
                TextureHandle depth = resourceData.activeDepthTexture;
                if (_feature._activeLightingMaterial == null || !color.IsValid() || !depth.IsValid())
                    return;

                using var builder = renderGraph.AddRasterRenderPass<PassData>("Looga External Indirect Stencil",
                    out PassData passData);
                passData.material = _feature._activeLightingMaterial;
                // The shader writes no color (ColorMask 0). The read-only color attachment continues the native
                // render pass, as in the deferred stencil clear.
                builder.SetRenderAttachment(color, 0, AccessFlags.Read);
                builder.SetRenderAttachmentDepth(depth, AccessFlags.ReadWrite);
                builder.AllowGlobalStateModification(true);
                builder.SetRenderFunc((PassData data, RasterGraphContext context) =>
                {
                    Blitter.BlitTexture(context.cmd, new Vector4(1, 1, 0, 0), data.material,
                        ExternalIndirectStencilPassIndex);
                    context.cmd.SetGlobalFloat(ExternalIndirectDiffuseID, 0f);
                });
            }
        }
    }

}
