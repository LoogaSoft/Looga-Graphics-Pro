using System;
using System.Linq;
using LoogaSoft.Atmosphere;
using LoogaSoft.Instancing.Universal;
using LoogaSoft.Lighting;
using LoogaSoft.PostProcessing;
using LoogaSoft.Shadows;
using LoogaSoft.VirtualGeometry;
using UnityEditor;
using UnityEngine;
using UnityEngine.Rendering;
using UnityEngine.Rendering.Universal;

namespace LoogaSoft.Setup.Editor
{
    /// <summary>The setup items of Looga Graphics Pro.</summary>
    internal sealed class GraphicsProSetup : LoogaSetupProvider
    {
        private const BuildTarget Windows = BuildTarget.StandaloneWindows64;
        private const string ShaderStripping = "m_BrgStripping";
        // The value of Keep All in Unity 6.
        private const int KeepAll = 2;
        // The features of URP are internal, so their type names identify them.
        private const string UrpFeatures = "UnityEngine.Rendering.Universal.";
        private const string PostProcessDataPath = "Packages/com.unity.render-pipelines.universal/Runtime/Data/PostProcessData.asset";
        private const string SkyMaterialPath = "Packages/com.loogasoft.loogagraphicspro/Atmosphere/Runtime/Materials/Looga Sky.mat";
        private const float VolumePriority = 10f;

        private static readonly Type ScreenSpaceShadows = FindUrpFeature("ScreenSpaceShadows");
        private static readonly Type ScreenSpaceOcclusion = FindUrpFeature("ScreenSpaceAmbientOcclusion");

        public override LoogaSetupItem[] CreateItems()
        {
            return new[]
            {
                new LoogaSetupItem(LoogaSetupSection.Project, 10, "Universal Render Pipeline",
                    "Make a URP asset and use it", CheckPipeline, CreatePipeline),
                new LoogaSetupItem(LoogaSetupSection.Project, 20, "Linear color space",
                    "Set the color space to Linear (Unity then imports all textures again)", CheckColorSpace,
                    _ => PlayerSettings.colorSpace = ColorSpace.Linear),
                new LoogaSetupItem(LoogaSetupSection.Project, 30, "Direct3D 12",
                    "Use Direct3D 12 on Windows (needs a restart of the editor)", CheckGraphicsApi, UseDirect3D12),
                new LoogaSetupItem(LoogaSetupSection.Project, 40, "Shaders in a build",
                    "Keep the BatchRendererGroup shader variants in a build", CheckStripping, KeepVariants),

                new LoogaSetupItem(LoogaSetupSection.Renderer, 0, "Deferred+ rendering",
                    "Set the rendering path to Deferred+", CheckPath,
                    target => LoogaSetupTarget.SetValue(target.Renderer, "m_RenderingMode", (int)RenderingMode.DeferredPlus))
                {
                    NeedsRenderer = true
                },
                new LoogaSetupItem(LoogaSetupSection.Renderer, 1, "URP asset settings",
                    "Turn on HDR, sun shadows, and the depth and opaque textures in the URP asset", CheckPipelineSettings,
                    SetPipelineSettings)
                {
                    NeedsRenderer = true
                },
                LoogaSetupTarget.CreateFeatureItem(typeof(LoogaAtmosphereRendererFeature), 10, "Looga Sky Atmosphere",
                    "Sky, clouds, sky light and fog."),
                LoogaSetupTarget.CreateFeatureItem(typeof(LoogaGtaoRendererFeature), 20, "Looga GTAO", "Ambient occlusion."),
                new LoogaSetupItem(LoogaSetupSection.Renderer, 21, "Unity ambient occlusion",
                    "Turn off Unity's ambient occlusion, which Looga GTAO replaces", CheckOcclusion,
                    target => target.SetFeatureActive(target.FindFeature(ScreenSpaceOcclusion), false))
                {
                    NeedsRenderer = true
                },
                LoogaSetupTarget.CreateFeatureItem(typeof(LoogaVirtualGeometryFeature), 30, "Looga Virtual Geometry",
                    "Draws dense meshes. Objects join by themselves."),
                LoogaSetupTarget.CreateFeatureItem(typeof(LoogaLightingFeature), 40, "Looga Lighting",
                    "Lighting models and global illumination."),
                LoogaSetupTarget.CreateFeatureItem(typeof(LoogaShadowRendererFeature), 60, "Looga Shadows",
                    "Virtual sun shadows, and ray-traced ones on a card that can do it."),
                LoogaSetupTarget.CreateFeatureItem(typeof(InstanceOcclusionRendererFeature), 70, "Looga Temporal Hi-Z",
                    "Skips instances behind other objects."),
                CreateScreenSpaceShadowsItem(),
                LoogaSetupTarget.CreateFeatureItem(typeof(LoogaPostProcessingFeature), 90, "Looga Post Processing",
                    "Exposure, bloom, tone mapping and anti-aliasing."),

                new LoogaSetupItem(LoogaSetupSection.Scene, 10, "Sun",
                    "Give the sun a Looga Directional Light, which sets its brightness and color", CheckSun, SetSun),
                new LoogaSetupItem(LoogaSetupSection.Scene, 20, "Sky",
                    "Use the Looga sky and its light in the scene", CheckSky, SetSky)
                {
                    ChoiceButton = "Replace"
                },
                new LoogaSetupItem(LoogaSetupSection.Scene, 30, "Fog", "Add height fog",
                    target => target.Find<LoogaHeightFog>()
                        ? LoogaSetupStatus.Done("The scene has height fog.")
                        : LoogaSetupStatus.Missing("The scene has no height fog."),
                    target => Undo.AddComponent<LoogaHeightFog>(GetSkyObject(target))),
                new LoogaSetupItem(LoogaSetupSection.Scene, 40, "Wind", "Add a wind field for the plants",
                    target => VegetationWind.Current != null || target.Find<VegetationWindField>()
                        ? LoogaSetupStatus.Done("The scene has a wind field.")
                        : LoogaSetupStatus.Missing("Plants stand still or move without a common wind."),
                    target => Undo.AddComponent<VegetationWindField>(target.CreateObject("Looga Wind"))),
                new LoogaSetupItem(LoogaSetupSection.Scene, 50, "Exposure and tone mapping",
                    "Add a volume with automatic exposure, bloom and the filmic curve", CheckLook, SetLook)
                {
                    ChoiceButton = "Replace"
                },
                new LoogaSetupItem(LoogaSetupSection.Scene, 60, "Camera",
                    "Turn on post-processing and temporal anti-aliasing on the main camera", CheckCamera, SetCamera)
            };
        }

        #region Project
        private static LoogaSetupStatus CheckPipeline(LoogaSetupTarget target)
        {
            if (!target.Pipeline)
            {
                return GraphicsSettings.currentRenderPipeline
                    ? LoogaSetupStatus.Choice("The project uses another render pipeline. Looga works only with URP.")
                    : LoogaSetupStatus.Missing("The project uses the old built-in pipeline. Its materials must be converted.");
            }

            string active = $"{QualitySettings.names[QualitySettings.GetQualityLevel()]} quality uses {target.Pipeline.name}.";
            if (!target.Renderer) return LoogaSetupStatus.Choice(active + " Its default renderer is no Universal Renderer.");

            string[] others = Enumerable.Range(0, QualitySettings.count)
                .Where(level => GetPipeline(level) != target.Pipeline)
                .Select(level => QualitySettings.names[level]).ToArray();
            return LoogaSetupStatus.Done(others.Length == 0 ? active
                : $"{active} Another URP asset, which this setup does not change: {string.Join(", ", others)}.");
        }

        private static RenderPipelineAsset GetPipeline(int qualityLevel)
        {
            RenderPipelineAsset own = QualitySettings.GetRenderPipelineAssetAt(qualityLevel);
            return own ? own : GraphicsSettings.defaultRenderPipeline;
        }

        private static void CreatePipeline(LoogaSetupTarget target)
        {
            var renderer = ScriptableObject.CreateInstance<UniversalRendererData>();
            renderer.postProcessData = AssetDatabase.LoadAssetAtPath<PostProcessData>(PostProcessDataPath);
            LoogaSetupTarget.CreateAsset(renderer, "Looga Renderer");
            UniversalRenderPipelineAsset pipeline = UniversalRenderPipelineAsset.Create(renderer);
            LoogaSetupTarget.CreateAsset(pipeline, "Looga URP");
            GraphicsSettings.defaultRenderPipeline = pipeline;
            if (QualitySettings.renderPipeline) QualitySettings.renderPipeline = pipeline;
        }

        private static LoogaSetupStatus CheckColorSpace(LoogaSetupTarget target)
        {
            return PlayerSettings.colorSpace == ColorSpace.Linear
                ? LoogaSetupStatus.Done("Linear.")
                : LoogaSetupStatus.Missing("The project uses Gamma. Looga lighting is only correct in Linear.");
        }

        private static LoogaSetupStatus CheckGraphicsApi(LoogaSetupTarget target)
        {
            if (Application.platform != RuntimePlatform.WindowsEditor) return LoogaSetupStatus.NotUsed("Only for Windows.");
            if (PlayerSettings.GetGraphicsAPIs(Windows).FirstOrDefault() != GraphicsDeviceType.Direct3D12)
            {
                return LoogaSetupStatus.Missing("Virtual geometry and ray tracing need Direct3D 12.");
            }

            return SystemInfo.graphicsDeviceType == GraphicsDeviceType.Direct3D12
                ? LoogaSetupStatus.Done("In use.")
                : LoogaSetupStatus.Restart($"The editor still uses {SystemInfo.graphicsDeviceType}.");
        }

        private static void UseDirect3D12(LoogaSetupTarget target)
        {
            GraphicsDeviceType[] others = PlayerSettings.GetGraphicsAPIs(Windows)
                .Where(api => api != GraphicsDeviceType.Direct3D12).ToArray();
            PlayerSettings.SetUseDefaultGraphicsAPIs(Windows, false);
            PlayerSettings.SetGraphicsAPIs(Windows, others.Prepend(GraphicsDeviceType.Direct3D12).ToArray());
        }

        private static LoogaSetupStatus CheckStripping(LoogaSetupTarget target)
        {
            return new SerializedObject(GraphicsSettings.GetGraphicsSettings()).FindProperty(ShaderStripping)?.intValue == KeepAll
                ? LoogaSetupStatus.Done("A build keeps the shaders of instances.")
                : LoogaSetupStatus.Missing("A build would remove the shaders of instances and plants.");
        }

        private static void KeepVariants(LoogaSetupTarget target)
        {
            LoogaSetupTarget.SetValue(GraphicsSettings.GetGraphicsSettings(), ShaderStripping, KeepAll);
            AssetDatabase.SaveAssets();
        }
        #endregion

        #region Renderer
        private static LoogaSetupStatus CheckPath(LoogaSetupTarget target)
        {
            return target.Renderer.renderingMode == RenderingMode.DeferredPlus
                ? LoogaSetupStatus.Done(target.Renderer.name + " uses Deferred+.")
                : LoogaSetupStatus.Missing($"{target.Renderer.name} uses {target.Renderer.renderingMode}. Looga Lighting needs Deferred+.");
        }

        private static LoogaSetupStatus CheckPipelineSettings(LoogaSetupTarget target)
        {
            UniversalRenderPipelineAsset pipeline = target.Pipeline;
            string[] off = new[]
            {
                pipeline.supportsHDR ? null : "HDR",
                pipeline.supportsCameraDepthTexture ? null : "the depth texture",
                pipeline.supportsCameraOpaqueTexture ? null : "the opaque texture",
                pipeline.supportsMainLightShadows ? null : "the sun shadows"
            }.Where(name => name != null).ToArray();
            return off.Length == 0
                ? LoogaSetupStatus.Done("HDR, sun shadows, and the depth and opaque textures are on.")
                : LoogaSetupStatus.Missing($"Off in {pipeline.name}: {string.Join(", ", off)}.");
        }

        private static void SetPipelineSettings(LoogaSetupTarget target)
        {
            foreach (string setting in new[]
            {
                "m_SupportsHDR", "m_RequireDepthTexture", "m_RequireOpaqueTexture", "m_MainLightShadowsSupported"
            })
            {
                LoogaSetupTarget.SetValue(target.Pipeline, setting, 1);
            }
        }

        private static LoogaSetupStatus CheckOcclusion(LoogaSetupTarget target)
        {
            ScriptableRendererFeature unity = target.FindFeature(ScreenSpaceOcclusion);
            return unity && unity.isActive
                ? LoogaSetupStatus.Missing("It is on, so the ambient occlusion would show two times.")
                : LoogaSetupStatus.Done("Off. Looga GTAO replaces it.");
        }

        // Unity removes the shaders of the Looga shadows from a build without this feature. Below Looga Shadows it draws nothing.
        private static LoogaSetupItem CreateScreenSpaceShadowsItem()
        {
            const string name = "Screen Space Shadows";
            LoogaSetupItem feature = LoogaSetupTarget.CreateFeatureItem(ScreenSpaceShadows, 80, name, string.Empty);
            return new LoogaSetupItem(feature.Section, feature.Order, name,
                "Add Unity's Screen Space Shadows below Looga Shadows, which keeps the shadow shaders in a build",
                target =>
                {
                    ScriptableRendererFeature unity = target.FindFeature(ScreenSpaceShadows);
                    ScriptableRendererFeature looga = target.FindFeature(typeof(LoogaShadowRendererFeature));
                    if (!unity || !unity.isActive) return LoogaSetupStatus.Missing("Without it, a build has no Looga shadows.");
                    if (looga && target.Renderer.rendererFeatures.IndexOf(unity) < target.Renderer.rendererFeatures.IndexOf(looga))
                    {
                        return LoogaSetupStatus.Missing("It is above Looga Shadows, so Unity draws its own shadows too.");
                    }
                    return LoogaSetupStatus.Done("Keeps the shadow shaders in a build. It draws nothing.");
                },
                target =>
                {
                    target.EnableFeature(ScreenSpaceShadows, name);
                    ScriptableRendererFeature unity = target.FindFeature(ScreenSpaceShadows);
                    ScriptableRendererFeature looga = target.FindFeature(typeof(LoogaShadowRendererFeature));
                    if (looga && target.Renderer.rendererFeatures.IndexOf(unity) < target.Renderer.rendererFeatures.IndexOf(looga))
                    {
                        target.MoveBelow(unity, looga);
                    }
                })
            {
                NeedsRenderer = true
            };
        }

        private static Type FindUrpFeature(string name)
        {
            return typeof(UniversalRendererData).Assembly.GetType(UrpFeatures + name, true);
        }
        #endregion

        #region Scene
        private static LoogaSetupStatus CheckSun(LoogaSetupTarget target)
        {
            if (target.Find<LoogaDirectionalLight>()) return LoogaSetupStatus.Done("The scene has a Looga sun.");

            Light light = FindSun(target);
            return LoogaSetupStatus.Missing(light ? $"{light.name} is a plain light." : "The scene has no sun.");
        }

        private static void SetSun(LoogaSetupTarget target)
        {
            Light light = FindSun(target);
            if (!light)
            {
                light = Undo.AddComponent<Light>(target.CreateObject("Sun"));
                light.type = LightType.Directional;
                light.transform.rotation = Quaternion.Euler(50f, -30f, 0f);
            }
            Undo.RecordObject(light, "Set Sun");
            light.shadows = LightShadows.Soft;
            // The atmosphere gives the sunlight its color.
            light.useColorTemperature = false;
            Undo.AddComponent<LoogaDirectionalLight>(light.gameObject);
            target.MarkSceneChanged();
        }

        private static Light FindSun(LoogaSetupTarget target)
        {
            Light sun = RenderSettings.sun;
            return sun && sun.gameObject.scene == target.Scene && sun.isActiveAndEnabled
                ? sun
                : target.FindAll<Light>().Where(light => light.type == LightType.Directional && light.enabled)
                    .OrderByDescending(light => light.intensity).FirstOrDefault();
        }

        private static LoogaSetupStatus CheckSky(LoogaSetupTarget target)
        {
            Material sky = RenderSettings.skybox;
            bool looga = sky && sky.shader == LoadSkyMaterial().shader;
            if (looga && target.Find<LoogaSkyAtmosphere>() && target.Find<LoogaSkyLight>())
            {
                return LoogaSetupStatus.Done("The scene has the Looga sky.");
            }

            bool own = sky && !looga && !AssetDatabase.GetAssetPath(sky).StartsWith("Resources/", StringComparison.Ordinal);
            return own
                ? LoogaSetupStatus.Choice($"The scene has its own sky: {sky.name}.")
                : LoogaSetupStatus.Missing("The scene has no Looga sky.");
        }

        private static void SetSky(LoogaSetupTarget target)
        {
            GameObject owner = GetSkyObject(target);
            if (!target.Find<LoogaSkyAtmosphere>()) Undo.AddComponent<LoogaSkyAtmosphere>(owner);
            if (!target.Find<LoogaSkyLight>()) Undo.AddComponent<LoogaSkyLight>(owner);
            Material material = LoadSkyMaterial();
            if (!RenderSettings.skybox || RenderSettings.skybox.shader != material.shader)
            {
                Undo.RecordObjects(Resources.FindObjectsOfTypeAll<RenderSettings>(), "Set Sky");
                RenderSettings.skybox = material;
            }
            target.MarkSceneChanged();
        }

        private static GameObject GetSkyObject(LoogaSetupTarget target)
        {
            Component sky = target.Find<LoogaSkyAtmosphere>();
            if (!sky) sky = target.Find<LoogaSkyLight>();
            if (!sky) sky = target.Find<LoogaHeightFog>();
            return sky ? sky.gameObject : target.CreateObject("Looga Sky");
        }

        private static Material LoadSkyMaterial()
        {
            return AssetDatabase.LoadAssetAtPath<Material>(SkyMaterialPath);
        }

        private static LoogaSetupStatus CheckLook(LoogaSetupTarget target)
        {
            VolumeProfile[] profiles = target.FindAll<Volume>().Where(volume => volume.enabled)
                .Select(volume => volume.sharedProfile).Append(target.Pipeline ? target.Pipeline.volumeProfile : null)
                .Where(profile => profile).ToArray();
            if (profiles.Any(profile => profile.TryGet(out LoogaPostProcessing looga) && looga.active &&
                looga.tonemapMode.overrideState && looga.tonemapMode.value != LoogaTonemapMode.None))
            {
                return LoogaSetupStatus.Done("The scene has Looga tone mapping.");
            }

            VolumeProfile own = profiles.FirstOrDefault(profile => profile.TryGet(out Tonemapping unity) && unity.active &&
                unity.mode.overrideState && unity.mode.value != TonemappingMode.None);
            return own
                ? LoogaSetupStatus.Choice($"The scene uses Unity's tone mapping: {own.name}. It has no automatic exposure.")
                : LoogaSetupStatus.Missing("The scene has no exposure and no tone mapping.");
        }

        // A volume above the others: the volumes of the scene stay, and they show again without this object.
        private static void SetLook(LoogaSetupTarget target)
        {
            var profile = ScriptableObject.CreateInstance<VolumeProfile>();
            LoogaSetupTarget.CreateAsset(profile, "Looga Look");
            var looga = Add<LoogaPostProcessing>(profile);
            looga.tonemapMode.Override(LoogaTonemapMode.Filmic);
            looga.exposureMode.Override(LoogaExposureMode.AutoHistogram);
            looga.bloomMode.Override(LoogaBloomMode.Standard);
            // The default of the Unreal bloom.
            looga.bloomIntensity.Override(0.675f);
            looga.bloomThreshold.Override(0f);
            // Both effects would show two times.
            Add<Tonemapping>(profile).mode.Override(TonemappingMode.None);
            Add<Bloom>(profile).intensity.Override(0f);
            EditorUtility.SetDirty(profile);
            AssetDatabase.SaveAssetIfDirty(profile);

            float highest = target.FindAll<Volume>().Select(volume => volume.priority).DefaultIfEmpty(0f).Max();
            var added = Undo.AddComponent<Volume>(target.CreateObject("Looga Look"));
            added.isGlobal = true;
            added.priority = Mathf.Max(VolumePriority, highest + 1f);
            added.sharedProfile = profile;
            target.MarkSceneChanged();
        }

        private static T Add<T>(VolumeProfile profile) where T : VolumeComponent
        {
            T component = profile.Add<T>();
            component.name = typeof(T).Name;
            AssetDatabase.AddObjectToAsset(component, profile);
            return component;
        }

        private static LoogaSetupStatus CheckCamera(LoogaSetupTarget target)
        {
            Camera camera = FindCamera(target);
            if (!camera) return LoogaSetupStatus.NotUsed("The scene has no main camera.");

            if (!camera.TryGetComponent(out UniversalAdditionalCameraData data) || !data.renderPostProcessing)
            {
                return LoogaSetupStatus.Missing("Post-processing is off on " + camera.name + ".");
            }
            return data.antialiasing == AntialiasingMode.None
                ? LoogaSetupStatus.Missing(camera.name + " has no anti-aliasing.")
                : LoogaSetupStatus.Done(camera.name + " has post-processing and anti-aliasing.");
        }

        private static void SetCamera(LoogaSetupTarget target)
        {
            UniversalAdditionalCameraData data = FindCamera(target).GetUniversalAdditionalCameraData();
            Undo.RecordObject(data, "Set Camera");
            data.renderPostProcessing = true;
            if (data.antialiasing == AntialiasingMode.None) data.antialiasing = AntialiasingMode.TemporalAntiAliasing;
            target.MarkSceneChanged();
        }

        private static Camera FindCamera(LoogaSetupTarget target)
        {
            return target.FindAll<Camera>().FirstOrDefault(camera => camera.CompareTag("MainCamera"));
        }
        #endregion
    }
}
