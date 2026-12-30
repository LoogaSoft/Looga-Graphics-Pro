using System;
using LoogaSoft.Atmosphere;
using LoogaSoft.GlobalIllumination;
using LoogaSoft.Instancing;
using LoogaSoft.Latency;
using LoogaSoft.Lighting;
using LoogaSoft.LightSwarm;
using LoogaSoft.PostProcessing;
using LoogaSoft.Shadows;
using LoogaSoft.SunRays;
using LoogaSoft.VirtualGeometry;
using UnityEngine;

namespace LoogaSoft.GraphicsOptions
{
    /// <summary>Registers the graphics options of Looga Graphics Pro.</summary>
    internal static class LoogaGraphicsProOptions
    {
        private const int DefaultRays = 8;
        // Two options set the quick rays: the method and the rays of each pixel.
        private static readonly int[] s_rays = { 2, 4, 6, DefaultRays, 16 };
        private static bool s_usesQuickRays = true;
        private static int s_quickRays = DefaultRays;
        // 0: the steps follow the rays.
        private static int s_raySteps;
        // Three options set the distances of the moving plant shadows: the trees, the small plants and the distance.
        private static bool s_stillTreeShadows = true;
        private static bool s_stillPlantShadows = true;
        private static float s_movingShadowDistance = VgCameraRenderer.DefaultMovingShadowDistance;
        private static readonly string[] s_upscalingModes = { "Automatic", "Ultra Performance", "Performance", "Balanced", "Quality", "Native", "Off" };

#if UNITY_EDITOR
        [UnityEditor.InitializeOnLoadMethod]
#endif
        [RuntimeInitializeOnLoadMethod(RuntimeInitializeLoadType.SubsystemRegistration)]
        private static void Register()
        {
            MarkDeveloperSettings();
            LoogaGraphicsOptions.Register(new LoogaGraphicsOption("looga.ambient-occlusion", LoogaQualityGroup.PostProcessing,
                "Ambient Occlusion",
                "Soft contact shadows in corners, under leaves and in cracks.\nLow: half resolution and fewer samples.\n" +
                "Medium: half resolution.\nHigh: full resolution.",
                new[] { "Off", "Low", "Medium", "High" }, new[] { 0, 2 }, SetAmbientOcclusion)
                    .ForPlayers().WithProjectLevel(FindAmbientOcclusion));
            LoogaGraphicsOptions.Register(new LoogaGraphicsOption("looga.near-field", LoogaDeveloperTopics.Light, "Near Field",
                "What Ambient Occlusion calculates.\nOff: GTAO, which only darkens (comparisons).\nOn (default): the occlusion and the " +
                "light that nearby surfaces reflect, from the last picture. The light needs Global Illumination.",
                new[] { "Off", "On" }, level => LoogaGtaoRendererFeature.NearField = level != 0));
            LoogaGraphicsOptions.Register(new LoogaGraphicsOption("looga.shadow-filter", LoogaDeveloperTopics.SunShadows, "Shadow Sharpness",
                "The resolution at which sun shadows are filtered on the screen.\nMedium: half resolution, without the quick " +
                "rays (more flicker in leaves).\nHigh: full resolution.",
                new[] { "Medium", "High" }, SetShadowFilter).WithProjectLevel(FindShadowFilter));
            LoogaGraphicsOptions.Register(new LoogaGraphicsOption("looga.global-illumination", LoogaQualityGroup.GlobalIllumination,
                "Global Illumination",
                "Light that bounces from surfaces, near the camera.\nOff: the ambient light with the sky visibility.\n" +
                "Software: rays without ray tracing hardware (slower, the same light).\nHardware (default): rays with ray tracing " +
                "hardware. A card without it uses Software.",
                new[] { "Off", "Software", "Hardware" }, new[] { (int)LoogaGiMode.Off, (int)LoogaGi.DefaultMode },
                level => LoogaGi.Mode = level < 0 ? LoogaGi.DefaultMode : (LoogaGiMode)level).ForPlayers());
            LoogaGraphicsOptions.Register(new LoogaGraphicsOption("looga.global-illumination-async", LoogaDeveloperTopics.GpuQueues,
                "Global Illumination Beside Shadows",
                "Computes the global illumination on the second queue of the GPU while the first one draws the sun shadows. The picture " +
                "is the same. It works only in a built game with hardware rays, not in the editor.\nOff: after the shadows.\n" +
                "On (default): beside the shadows.",
                new[] { "Off", "On" }, level => LoogaGi.AsyncCompute = level != 0).WithSamePicture());
            // The defaults of these three wait for the test in a built game.
            LoogaGraphicsOptions.Register(new LoogaGraphicsOption("looga.ambient-occlusion-async", LoogaDeveloperTopics.GpuQueues, "Occlusion Beside Shadows",
                "Computes the ambient occlusion on the second queue of the GPU. The picture is the same. It works only in a built game.",
                new[] { "Off", "On" }, level => LoogaGtaoRendererFeature.AsyncCompute = level != 0).WithSamePicture());
            LoogaGraphicsOptions.Register(new LoogaGraphicsOption("looga.solid-reflections-async", LoogaDeveloperTopics.GpuQueues, "Reflections Beside Shadows",
                "Computes the reflections of solid surfaces on the second queue of the GPU. It needs Global Illumination Beside Shadows. " +
                "The picture is the same. It works only in a built game.",
                new[] { "Off", "On" }, level => LoogaReflections.AsyncCompute = level > 0)
                    .WithProjectLevel(0).WithSamePicture());
            LoogaGraphicsOptions.Register(new LoogaGraphicsOption("looga.sun-shadow-rays-async", LoogaDeveloperTopics.GpuQueues, "Sun Shadows Beside Other Work",
                "Computes the ray-traced sun shadows on the second queue of the GPU. The picture is the same. It works only in a " +
                "built game.",
                new[] { "Off", "On" }, level => LoogaSunRays.AsyncCompute = level > 0)
                    .WithProjectLevel(0).WithSamePicture());
            LoogaGraphicsOptions.Register(new LoogaGraphicsOption("looga.global-illumination-occlusion", LoogaDeveloperTopics.Light,
                "Global Illumination Open Side",
                "How the global illumination lights corners and creases. It needs Ambient Occlusion.\nOff: from all sides, and the " +
                "occlusion only darkens it (comparisons).\nOn (default): from the open side.",
                new[] { "Off", "On" }, level => LoogaGi.DirectionalOcclusion = level != 0));
            LoogaGraphicsOptions.Register(new LoogaGraphicsOption("looga.global-illumination-leaves", LoogaDeveloperTopics.Light,
                "Global Illumination Through Leaves",
                "How the global illumination lights the back of thin leaves.\nOff: with the light on their front (comparisons).\n" +
                "On (default): with the light behind them.",
                new[] { "Off", "On" }, level => LoogaGi.LeafLight = level != 0));
            LoogaGraphicsOptions.Register(new LoogaGraphicsOption("looga.solid-reflections", LoogaQualityGroup.Reflections,
                "Solid Reflections",
                "What smooth solid surfaces show, for example wet rock, metal and polished stone. It needs the global illumination with " +
                "hardware rays.\nOff: only the sky.\nHalf (default): the things around them, with one ray for each block of 2 x 2 pixels.\n" +
                "Full: one ray for each pixel (slower, a little sharper).",
                new[] { "Off", "Half", "Full" }, new[] { 0, 1 },
                level => LoogaReflections.Mode = level < 0 ? LoogaReflections.DefaultMode : (LoogaReflectionMode)level,
                () => LoogaGi.SupportsHardware).ForPlayers());
            LoogaGraphicsOptions.Register(new LoogaGraphicsOption("looga.light-swarm", LoogaDeveloperTopics.Light, "LightSwarm",
                "Shadows for many point lights and spotlights with a few rays per pixel (not complete). It needs the global " +
                "illumination with hardware rays.\nOff (default): the lights as before.\nOn: the lights that have shadows in their " +
                "settings cast shadows.\nAll Lights: all point lights and spotlights cast shadows.",
                new[] { "Off", "On", "All Lights" }, level =>
                {
                    LoogaLightSwarm.ShadowsForAllLights = level > 1;
                    LoogaLightSwarm.Enabled = level > 0;
                }).WithProjectLevel(0));
            LoogaGraphicsOptions.Register(new LoogaGraphicsOption("looga.clouds", LoogaDeveloperTopics.SkyAndFog, "Cloud Sharpness",
                "How sharp the volumetric clouds are. The clouds and their shadows stay the same for all players.\n" +
                "Low: a third of the screen resolution.\nMedium: half.\nHigh: full.",
                new[] { "Low", "Medium", "High" }, SetClouds).WithProjectLevel(1));
            LoogaGraphicsOptions.Register(new LoogaGraphicsOption("looga.cloud-rays", LoogaQualityGroup.Effects, "Cloud Detail",
                "How exactly the volumetric clouds are calculated. Their place and their shadows on the land stay the same.\n" +
                "Low: longer steps through the clouds, and slower updates of their shadows and of their light in the sky.\nHigh: the full detail.",
                new[] { "Low", "High" }, new[] { 0, 1 }, level => LoogaSkyCloudsRenderer.FastRays = level == 0)
                    .ForPlayers());
            LoogaGraphicsOptions.Register(new LoogaGraphicsOption("looga.volumetric-fog", LoogaDeveloperTopics.SkyAndFog, "Fog Detail",
                "The size of the cells that calculate the volumetric fog. It changes nothing while the height fog has no volumetric fog.\n" +
                "Low: cells twice as wide, high and deep.\nHigh: the project setting.",
                new[] { "Low", "High" },
                level => LoogaAtmosphereRendererFeature.VolumetricFogCellScale = level == 0 ? 2 : 1));
            LoogaGraphicsOptions.Register(new LoogaGraphicsOption("looga.sun-rays", LoogaQualityGroup.PostProcessing, "Sun Rays",
                "Rays of light around trees and rocks in front of the sun.", new[] { "Off", "On" }, new[] { 0, 1 },
                level => LoogaAtmosphereRendererFeature.LightShafts = level != 0).ForPlayers());
            LoogaGraphicsOptions.Register(new LoogaGraphicsOption("looga.texture-detail", LoogaQualityGroup.Textures, "Texture Detail",
                "The size of the textures of the ground, the plants, the rocks and other placed objects.\nQuarter: a quarter of the width and height " +
                "(a sixteenth of the memory). The ground, the rock and the moss keep a half.\n" +
                "Half: half the width and height (a quarter of the memory).\nFull: what the screen can show.",
                new[] { "Quarter", "Half", "Full" }, new[] { 0, 1, 2 }, SetTextureDetail).ForPlayers());
            LoogaGraphicsOptions.Register(new LoogaGraphicsOption("looga.temporal-antialiasing", LoogaDeveloperTopics.Screen, "Temporal Antialiasing",
                "How the Game view calms the edges of leaves and grass over several frames. It needs a camera with TAA. The Scene " +
                "view does not change.\nUnity: the TAA of the render pipeline.\nLooga: a longer memory, calmer and sharper.",
                new[] { "Unity", "Looga" }, level => LoogaTemporalAntialiasing.Override = level < 0 ? null : level == 1)
                    .WithProjectLevel(() => LoogaTemporalAntialiasing.FeatureSetting ? 1 : 0));
            LoogaGraphicsOptions.Register(new LoogaGraphicsOption("looga.upscaler", LoogaQualityGroup.Upscaling.Name, "Upscaler",
                "Makes the full picture from several smaller frames.\nAutomatic: the best one for this graphics card.\nFSR 3: AMD, for nearly all " +
                "graphics cards.\nDLSS: NVIDIA, sharper and calmer, only for RTX cards.",
                new[] { "FSR 3", "DLSS" }, level => LoogaUpscaling.Preferred = GetUpscaler(level), () => LoogaUpscaling.IsAvailable)
                .ForPlayers(level => LoogaUpscaling.IsSupported(GetUpscaler(level)))
                    .WithProjectLevel(() => LoogaUpscaling.IsSupported(LoogaUpscalingMethod.Dlss) ? 1 : 0));
            LoogaGraphicsOptions.Register(new LoogaGraphicsOption("looga.upscaling", LoogaQualityGroup.Upscaling, "Upscaling Mode",
                "The share of the width and height that the game draws.\nAutomatic: fast, Performance with DLSS and Balanced with the others.\n" +
                "Ultra Performance: 33 %, for 4K screens.\nPerformance: 50 %.\nBalanced: 59 %.\nQuality: 67 %.\nNative: 100 %, the upscaler only " +
                "smooths the edges.\nOff: 100 % without the upscaler.",
                s_upscalingModes, new[] { 0, s_upscalingModes.Length - 1 }, level => LoogaUpscaling.SetMode(GetUpscalingMode(level)),
                () => LoogaUpscaling.IsAvailable).ForPlayers());
            // The levels are in the order of LoogaLatencyMode.
            LoogaGraphicsOptions.Register(new LoogaGraphicsOption("looga.low-latency", "Input", "Low Latency",
                "Shortens the time from an input to the picture that shows it (NVIDIA Reflex or AMD Anti-Lag 2). It helps most when the graphics " +
                "card is the slowest part. It works only in the built game.\nAutomatic: On.\nOff: the game does not wait for the graphics card.\n" +
                "On: the game reads the input as late as possible.\nOn + Boost: the graphics card also keeps its highest clock. It needs more power " +
                "(only NVIDIA).",
                new[] { "Off", "On", "On + Boost" }, level => LoogaLatency.Mode = level < 0 ? LoogaLatency.DefaultMode : (LoogaLatencyMode)level,
                () => LoogaLatency.Technology != LoogaLatencyTechnology.None).ForPlayers(level => LoogaLatency.IsSupported((LoogaLatencyMode)level))
                    .WithProjectLevel((int)LoogaLatency.DefaultMode));
            LoogaGraphicsOptions.Register(new LoogaGraphicsOption("looga.combined-post", LoogaDeveloperTopics.Screen, "Combined Post Processing",
                "One pass for bloom, exposure, vignette and tonemapping, in place of the effects pass of Unity. The picture is the same.\n" +
                "Separate: always the separate passes.\nCombined: one pass when no other Unity effect is active.",
                new[] { "Separate", "Combined" }, level => LoogaCombinedPost.Enabled = level != 0).WithSamePicture());
            LoogaGraphicsOptions.Register(new LoogaGraphicsOption("looga.direct-screen", LoogaDeveloperTopics.Screen, "Direct Screen Write",
                "The tonemapping writes the screen itself, in place of a copy by Unity after it. The picture is the same.\n" +
                "Off: always the copy.\nOn (default): no copy when nothing else needs the picture (faster).",
                new[] { "Off", "On" }, level => LoogaCombinedPost.WritesToScreen = level != 0).WithSamePicture());
            LoogaGraphicsOptions.Register(new LoogaGraphicsOption("looga.gpu-overlap", LoogaDeveloperTopics.GpuQueues, "Overlapping GPU Jobs",
                "Lets GPU jobs that do not need each other run at the same time (plants, rocks and their shadows). The picture is the " +
                "same. It needs Windows and Direct3D 12, and does nothing without them.\nOff: each job waits for the one before it, " +
                "as in Unity.\nOn (default): a plugin removes these waits (faster). Test it again after each update of Unity.",
                new[] { "Off", "On" }, level => LoogaGpuOverlap.Enabled = level != 0).WithSamePicture());
            LoogaGraphicsOptions.Register(new LoogaGraphicsOption("looga.many-material-jobs", LoogaDeveloperTopics.PlantsAndRocks, "Shared Plant Jobs",
                "Leaves and bark of different materials shade together in a few large GPU jobs. The picture is the same. It works " +
                "only on Windows with Direct3D 12, after a start with the plugin looga_bindless.\nOff: each material has its own job.\n" +
                "On (default): one job for all materials with the same shader variant (faster).",
                new[] { "Off", "On" }, level => VgCameraRenderer.ManyMaterialJobs = level != 0).WithSamePicture());
            LoogaGraphicsOptions.Register(new LoogaGraphicsOption("looga.ray-traced-sun-shadows", LoogaQualityGroup.Shadows,
                "Ray-Traced Sun Shadows",
                "Sun shadows from rays, with the method of Unreal MegaLights: cleaner soft edges with less grain. It needs a graphics " +
                "card with ray tracing hardware. Another card uses Off.\nOff: the shadow maps draw all shadows.\n2 Rays: two rays for " +
                "each block of 2 x 2 pixels (faster).\n4 Rays (default): four rays, calmer in the wind.",
                new[] { "Off", "2 Rays", "4 Rays" }, new[] { 0, 1, 2 },
                level => LoogaSunRays.Rays = level < 0 ? LoogaSunRays.DefaultRays : level * 2, () => LoogaSunRays.IsSupported)
                    .ForPlayers());
            LoogaGraphicsOptions.Register(new LoogaGraphicsOption("looga.shadow-resolution", LoogaQualityGroup.Shadows, "Shadow Resolution",
                "The texels of each shadow level. More texels give sharper shadows away from the camera.\n" +
                "8K takes about 0.5 GB more graphics memory than 2K for each camera, and some more time while the camera moves.\n" +
                "While Ray-Traced Sun Shadows is on, the shadow maps usually do not draw and this changes nothing.",
                new[] { "2K", "4K", "8K" }, new[] { 0, 1, 2 },
                level => LoogaShadowRendererFeature.LevelResolutionOverride =
                    level < 0 ? null : (LoogaShadowLevelResolution)(2048 << level))
                    .ForPlayers().WithProjectLevel(FindShadowResolution));
            LoogaGraphicsOptions.Register(new LoogaGraphicsOption("looga.shadow-page-marks", LoogaDeveloperTopics.SunShadows, "Shadow Page Marks",
                "How the picture asks for shadow pages.\nExact: each pixel asks for the pages it reads.\nBlocks: one rectangle " +
                "for each 2 x 2 pixels, which in foliage also takes the pages between near and far pixels (more pages, for comparisons).",
                new[] { "Blocks", "Exact" }, level => LoogaShadowRendererFeature.ExactPageMarks = level != 0)
                    .WithSamePicture());
            LoogaGraphicsOptions.Register(new LoogaGraphicsOption("looga.shadow-page-mark-pixels", LoogaDeveloperTopics.SunShadows, "Shadow Page Mark Pixels",
                "Which pixels ask for shadow pages.\nQuarter: one of each 2 x 2 pixels, as Unreal. A page is much wider than that.\n" +
                "All: each pixel (slower, for comparisons).",
                new[] { "All", "Quarter" }, level => LoogaShadowRendererFeature.SparsePageMarks = level != 0)
                    .WithSamePicture());
            LoogaGraphicsOptions.Register(new LoogaGraphicsOption("looga.soft-shadows", LoogaDeveloperTopics.SunShadows, "Soft Shadow Method",
                "How the soft edges of sun shadows are made in the Game view.\nFilter: one blur width for each pixel.\nRays: an older " +
                "ray method (more flicker in leaves).\nQuick Rays (default): as Unreal, a few short rays to the sun that stop early " +
                "in full light and full shadow (Soft Shadow Rays).\nIt needs a camera with TAA. The Scene view uses the filter.",
                new[] { "Filter", "Rays", "Quick Rays" }, level =>
                {
                    LoogaShadowRendererFeature.ShadowRays = level == 1 ? 4 : 0;
                    s_usesQuickRays = level < 0 || level == 2;
                    ApplyQuickRays();
                }));
            LoogaGraphicsOptions.Register(new LoogaGraphicsOption("looga.soft-shadow-rays", LoogaQualityGroup.Shadows,
                "Soft Shadow Rays",
                "The rays of each pixel for the soft edges of sun shadows. More rays give more exact edges. It needs the soft shadow " +
                "method Quick Rays.\nUnreal has 8 rays at High and Epic (Ultra here), and 16 for films.\n" +
                "While Ray-Traced Sun Shadows is on, this usually changes nothing.",
                Array.ConvertAll(s_rays, rays => rays.ToString()), new[] { 1, 2, 3 }, level =>
                {
                    s_quickRays = level < 0 ? DefaultRays : s_rays[level];
                    ApplyQuickRays();
                }).ForPlayers());
            LoogaGraphicsOptions.Register(new LoogaGraphicsOption("looga.soft-shadow-ray-steps", LoogaDeveloperTopics.SunShadows, "Soft Shadow Ray Steps",
                "The places on each soft shadow ray that look for a caster. More steps find thin casters better. The project setting follows " +
                "Soft Shadow Rays: 3 steps for 6 rays, else 4.\nUnreal has 4 steps at High and Epic, and 2 at Medium.",
                new[] { "3", "4" }, level =>
                {
                    s_raySteps = level < 0 ? 0 : 3 + level;
                    ApplyQuickRays();
                })
                    .WithProjectLevel(() => GetRaySteps() == 3 ? 0 : 1));
            LoogaGraphicsOptions.Register(new LoogaGraphicsOption("looga.grouped-shading", LoogaDeveloperTopics.PlantsAndRocks, "Grouped Shading",
                "Shades the pixels of each plant and rock material in full groups. The image is the same. Off is only for " +
                "speed comparisons.",
                new[] { "Off", "On" }, level => VgCameraRenderer.PackShadingPixels = level != 0).WithSamePicture());
            LoogaGraphicsOptions.Register(new LoogaGraphicsOption("looga.shared-shading", LoogaDeveloperTopics.PlantsAndRocks, "Shared Shading",
                "Neighboring pixels of one plant or rock take turns to compute their material in the Game view. Shapes, " +
                "light and shadows keep every pixel. It needs a camera with TAA. The Scene view does not change.\n" +
                "Off: each pixel.\nHalf: one of two pixels.\nQuarter: one of four pixels.\nContrast (default): up to one of four pixels, " +
                "only where the last picture shows little contrast (as Unreal Nanite).",
                new[] { "Off", "Half", "Quarter", "Contrast" }, level =>
                {
                    // The project level is Contrast.
                    VgCameraRenderer.PixelsPerShade = level == 0 ? 1 : level == 1 ? 2 : 4;
                    VgCameraRenderer.SharedShadingContrast = level < 0 || level == 3 ? 4f : 0f;
                }));
            LoogaGraphicsOptions.Register(new LoogaGraphicsOption("looga.shared-shadows", LoogaDeveloperTopics.SunShadows, "Shared Shadows",
                "Experimental. Neighboring pixels of one surface take turns to filter the soft edges of sun shadows in the Game view. It " +
                "needs a camera with TAA. The Scene view does not change.\nOff: each pixel.\nHalf: one of two pixels.\nQuarter: one of four pixels.",
                new[] { "Off", "Half", "Quarter" }, level => LoogaShadowRendererFeature.PixelsPerShadow = level <= 0 ? 1 : 2 * level)
                    .WithProjectLevel(0));
            LoogaGraphicsOptions.Register(new LoogaGraphicsOption("looga.skip-full-shadow", LoogaDeveloperTopics.SunShadows, "Skip Full Shadow",
                "The pixels in full sun shadow do not run the soft edge filter. The image is the same. Off is only for speed " +
                "comparisons.",
                new[] { "Off", "On" }, level => LoogaShadowRendererFeature.SkipFullShadow = level != 0)
                    .WithSamePicture());
            LoogaGraphicsOptions.Register(new LoogaGraphicsOption("looga.compute-shadow-denoise", LoogaDeveloperTopics.SunShadows, "Compute Shadow Denoise",
                "How the soft edges of sun shadows are smoothed.\nOn (default): one compute pass for each step reads the depth and " +
                "normals of a tile one time.\nOff: two pixel passes for each step (slower, for comparisons). The shadows are the same.",
                new[] { "Off", "On" }, level => LoogaShadowRendererFeature.ComputeDenoise = level != 0)
                    .WithSamePicture());
            LoogaGraphicsOptions.Register(new LoogaGraphicsOption("looga.plant-fade", LoogaDeveloperTopics.PlantsAndRocks, "Plant Fade",
                "How grass and small plants that thin out with distance come and go while the camera moves.\nOff: each plant " +
                "appears in one frame.\nDissolve (default): a plant fades in through fine dots, smoothed by TAA.\nGrow: a plant " +
                "grows from small to full size.",
                new[] { "Off", "Dissolve", "Grow" },
                level => VgCameraRenderer.PlantFade = level < 0 ? VgPlantFade.Dissolve : (VgPlantFade)level)
                    .WithProjectLevel((int)VgPlantFade.Dissolve));
            LoogaGraphicsOptions.Register(new LoogaGraphicsOption("looga.plant-shadow-fade", LoogaDeveloperTopics.PlantShadows, "Plant Shadow Fade",
                "The shadows of grass and small plants that thin out with distance.\nOff: every plant casts at every " +
                "distance.\nEdge (default): the shadows of single plants fade out where the plants fade out.\nFull: the " +
                "shadows also thin and fade with the plants.",
                new[] { "Off", "Edge", "Full" },
                level => VgCameraRenderer.PlantShadowFade = level < 0 ? VgPlantShadowFade.Edge : (VgPlantShadowFade)level)
                    .WithProjectLevel((int)VgPlantShadowFade.Edge));
            LoogaGraphicsOptions.Register(new LoogaGraphicsOption("looga.stored-plant-shadow-fade", LoogaDeveloperTopics.PlantShadows, "Stored Plant Shadow Fade",
                "How the shadows of far grass and small plants fade out.\nOff: they are drawn each frame (slower, for comparisons)." +
                "\nSmall Steps: they stay in the stored shadows, and a patch is drawn again when the camera has moved some " +
                "meters.\n24 m Ahead: a patch is drawn again only when the camera came much closer. The shadows reach up to 24 m " +
                "farther.\nKeep (default): no patch is drawn again for the fade. The shadows do not fade out.",
                new[] { "Off", "Small Steps", "24 m Ahead", "Keep" }, level =>
                {
                    VgCameraRenderer.StoredPlantShadowFade = level != 0;
                    VgCameraRenderer.StoredPlantShadowLead = level switch
                    {
                        0 or 1 => 0f,
                        2 => 24f,
                        _ => float.PositiveInfinity
                    };
                }));
            LoogaGraphicsOptions.Register(new LoogaGraphicsOption("looga.plant-shadow-split", LoogaDeveloperTopics.PlantShadows, "Plant Shadow Split",
                "How grass whose shadows change each frame (the plant shadow fade band, plants in the wind near the camera) is " +
                "drawn into the shadows.\nOn: only those plants each frame, the rest of their patch stays in the stored shadows.\n" +
                "Off: the whole patch each frame (slower, for comparisons).",
                new[] { "Off", "On" }, level => VgCameraRenderer.ShadowSplit = level != 0).WithSamePicture());
            LoogaGraphicsOptions.Register(new LoogaGraphicsOption("looga.plant-shadow-redraw", LoogaDeveloperTopics.PlantShadows, "Plant Shadow Redraw",
                "Which stored shadows draw again when plants near a moving camera start or stop to sway.\nChanged Plants (default): " +
                "only the shadows under these plants, a few patches at a time.\nWhole Patches: every shadow under each patch " +
                "(slower, for comparisons). The picture is the same.",
                new[] { "Whole Patches", "Changed Plants" }, level => VgCameraRenderer.ShadowRingRedraws = level != 0)
                    .WithSamePicture());
            LoogaGraphicsOptions.Register(new LoogaGraphicsOption("looga.joint-shadow-views", LoogaDeveloperTopics.PlantShadows, "Joint Shadow Views",
                "How the shadows of plants in the wind pick their detail for each shadow level.\nOn (default): all levels in " +
                "one pass.\nOff: one pass for each level (slower, for comparisons). The shadows are the same.",
                new[] { "Off", "On" }, level => VgCameraRenderer.JointShadowViews = level != 0).WithSamePicture());
            LoogaGraphicsOptions.Register(new LoogaGraphicsOption("looga.joint-shadow-fills", LoogaDeveloperTopics.PlantShadows, "Joint Shadow Fills",
                "How the shadow levels pick their plants and rocks when the camera moves.\nOn (default): several levels in one pass.\n" +
                "Off: one pass for each level (slower, for comparisons). The shadows are the same.",
                new[] { "Off", "On" }, level => VgCameraRenderer.JointShadowFills = level != 0).WithSamePicture());
            LoogaGraphicsOptions.Register(new LoogaGraphicsOption("looga.instance-groups", LoogaDeveloperTopics.PlantsAndRocks, "Instance Groups",
                "How the camera and each shadow level find the plants and rocks that they can see.\nOn (default): test groups of " +
                "near objects first, then the objects of the visible groups.\nOff: test every object of the world (slower, for " +
                "comparisons). The picture is the same.",
                new[] { "Off", "On" }, level => VgCameraRenderer.InstanceChunks = level != 0).WithSamePicture());
            LoogaGraphicsOptions.Register(new LoogaGraphicsOption("looga.plant-change-refills", LoogaDeveloperTopics.PlantShadows, "Plant Change Refills",
                "Which cached shadows redraw when grass and small plants stream in or out while the camera moves.\nOn (default): only " +
                "the shadow levels where these plants cast.\nOff: every shadow level under them (slower, for comparisons).",
                new[] { "Off", "On" }, level => VgCameraRenderer.PlantRangeRefills = level != 0).WithSamePicture());
            LoogaGraphicsOptions.Register(new LoogaGraphicsOption("looga.tree-shadow-motion", LoogaDeveloperTopics.PlantShadows, "Tree Shadow Motion",
                "Which tree shadows move with the wind. The trees sway in all levels. Small Plant Shadows sets " +
                "grass and small plants.\nStill (default): no tree shadow moves (as Rigid in Unreal). Each leaf takes the shadow of its rest pose.\n" +
                "Near: the shadows of trees to the Moving Shadow Distance (20 m) move, the others stand still.\nAll: every tree that sways has a moving shadow (slowest).",
                new[] { "Still", "Near", "All" }, SetTreeShadowMotion).WithProjectLevel(0));
            LoogaGraphicsOptions.Register(new LoogaGraphicsOption("looga.fast-movement-shadows", LoogaDeveloperTopics.PlantShadows, "Fast Movement Shadows",
                "The shadows of nearby swaying plants while the camera moves fast (10 m/s or more). The plants sway in both levels.\n" +
                "Still: these shadows stand still, and sway again when the camera slows down (faster).\nSway (default): they sway at any speed.",
                new[] { "Still", "Sway" }, level => VgCameraRenderer.HoldShadowsWhenFast = level == 0));
            LoogaGraphicsOptions.Register(new LoogaGraphicsOption("looga.small-plant-shadows", LoogaDeveloperTopics.PlantShadows, "Small Plant Shadows",
                "The shadows of nearby grass and small plants. The plants sway in both levels.\nStill (default): the shadows stand still, " +
                "and each leaf takes the shadow of its rest pose (faster).\nMoving: the shadows move with the wind to the Moving Shadow " +
                "Distance.",
                new[] { "Still", "Moving" }, SetSmallPlantShadows).WithProjectLevel(0));
            LoogaGraphicsOptions.Register(new LoogaGraphicsOption("looga.moving-shadow-distance", LoogaDeveloperTopics.PlantShadows, "Moving Shadow Distance",
                "How far from the camera the shadows of plants and trees move with the wind. Past it the shadow stands still, and the " +
                "leaves that still sway take the shadow of their rest pose.\n20 m is the default. 40 m costs more GPU time.",
                new[] { "20 m", "40 m" }, SetMovingShadowDistance).WithProjectLevel(0));
            LoogaGraphicsOptions.Register(new LoogaGraphicsOption("looga.moving-shadow-occlusion", LoogaDeveloperTopics.PlantShadows, "Moving Shadow Occlusion",
                "Which moving plants draw their shadows.\nOn (default): not the plants in the shadow of nearer still objects, they " +
                "change nothing.\nOff: all (slower, for comparisons). The picture is the same.",
                new[] { "Off", "On" }, level => VgCameraRenderer.MovingShadowOcclusion = level != 0).WithSamePicture());
            LoogaGraphicsOptions.Register(new LoogaGraphicsOption("looga.tree-wind-distance", LoogaQualityGroup.Foliage, "Tree Wind Distance",
                "How far from the camera the wind moves the trees and their shadows. Past it both rest, so the shadows always match " +
                "the leaves. Grass and small plants move to 40 m, giant trees to 60 m if their " +
                "shadows move (Tree Shadow Motion).\n180 m is the default. A longer distance costs more GPU time.",
                new[] { "40 m", "60 m", "100 m", "180 m" }, new[] { 0, 1, 2, 3 },
                level => VgCameraRenderer.TreeWindDistance = level switch { 0 => 40f, 1 => 60f, 2 => 100f, _ => 180f }).ForPlayers());
            LoogaGraphicsOptions.Register(new LoogaGraphicsOption("looga.matched-wind", LoogaDeveloperTopics.PlantShadows, "Matched Wind Distance",
                "Where the wind moves the plants.\nOff: at any distance, but the shadows move only near the camera, so leaves far away fade " +
                "darker and lighter (comparisons).\nOn (default): to the Tree Wind Distance, so the shadows match the leaves.",
                new[] { "Off", "On" }, level => VgCameraRenderer.MatchedWindDistance = level != 0));
            LoogaGraphicsOptions.Register(new LoogaGraphicsOption("looga.geometry-detail", LoogaQualityGroup.Foliage, "Plant And Rock Detail",
                "How exact the shapes of near plants and rocks are.\nLow: they can differ by 4 pixels (a little faster).\n" +
                "High (default): by 1 pixel. Far plants are the same in both.",
                new[] { "Low", "High" }, new[] { 0, 1, 1, 1 }, level => VgCameraRenderer.TriangleErrorScale = level == 0 ? 4f : 1f)
                    .ForPlayers());
            LoogaGraphicsOptions.Register(new LoogaGraphicsOption("looga.direct-gbuffer-writes", LoogaDeveloperTopics.PlantsAndRocks, "Direct G-Buffer Writes",
                "How the plants and rocks that shade in compute reach the picture buffers.\nOn (default): written directly (needs Looga " +
                "lighting; less GPU memory).\nOff: through a shade target and a copy pass (comparisons). The picture is the same.",
                new[] { "Off", "On" }, level => VgCameraRenderer.DirectGBufferWrites = level != 0).WithSamePicture());
            LoogaGraphicsOptions.Register(new LoogaGraphicsOption("looga.vertex-prepass", LoogaDeveloperTopics.PlantsAndRocks, "Vertex Pre-pass",
                "How the plants that the hardware raster draws get their moved vertex positions.\nOn (default): once for each " +
                "vertex in a pass before the draws.\nOff: again in each of the three draws of a vertex (slower, for comparisons).",
                new[] { "Off", "On" }, level => VgCameraRenderer.VertexPrepass = level != 0).WithSamePicture());
            LoogaGraphicsOptions.Register(new LoogaGraphicsOption("looga.brick-depth-test", LoogaDeveloperTopics.PlantsAndRocks, "Brick Depth Test",
                "How the voxels of far plants find what is in front of them.\nOn (default): they test against everything that " +
                "is drawn already, also in the shadow maps.\nOff: only against other voxels and small triangles, and not in the " +
                "shadow maps (slower, for comparisons). The picture is the same.",
                new[] { "Off", "On" }, level => VgCameraRenderer.BrickDepthTest = level != 0).WithSamePicture());
            LoogaGraphicsOptions.Register(new LoogaGraphicsOption("looga.shared-raster-target", LoogaDeveloperTopics.PlantsAndRocks, "Shared Plant Target",
                "Where the small triangles and voxels of plants and rocks are drawn.\nOn (default): into the same texture as the large " +
                "triangles (needs Direct3D 12 and a GPU with 64-bit texture atomics, else Off).\nOff: into a buffer of their own, then " +
                "merged (slower, more GPU memory, for comparisons). The picture is the same.",
                new[] { "Off", "On" }, level => VgCameraRenderer.SharedRasterTarget = level != 0).WithSamePicture());
            LoogaGraphicsOptions.Register(new LoogaGraphicsOption("looga.subsurface-tiles", LoogaDeveloperTopics.Light, "Skin Blur Tiles",
                "Where the light blur of skin runs.\nOn (default): only in the parts of the screen with skin.\nOff: on the full " +
                "screen, also without skin (slower, for comparisons). The picture is the same.",
                new[] { "Off", "On" }, level => LoogaLightingFeature.SubsurfaceTiles = level != 0).WithSamePicture());
            LoogaGraphicsOptions.Register(new LoogaGraphicsOption("looga.ao-reduced-samples", LoogaDeveloperTopics.Light, "AO Reduced Samples",
                "How the samples of the ambient occlusion read the depth and normal at half resolution.\nOn (default): one " +
                "small texture that a prepare pass fills once.\nOff: the full resolution depth and G-buffer normal for each " +
                "sample (slower, for comparisons).",
                new[] { "Off", "On" }, level => LoogaGtaoRendererFeature.ReducedSamples = level != 0)
                    .WithSamePicture());
            LoogaGraphicsOptions.Register(new LoogaGraphicsOption("looga.brick-placements", LoogaDeveloperTopics.PlantsAndRocks, "Brick Placements",
                "How the pixels of plants made of voxel bricks that move in the wind find the place of their brick.\nOn " +
                "(default): the brick raster keeps the place of each brick.\nOff: each pixel places its brick again (slower, " +
                "for comparisons). The picture is the same.",
                new[] { "Off", "On" }, level => VgCameraRenderer.BrickPlacements = level != 0).WithSamePicture());
            LoogaGraphicsOptions.Register(new LoogaGraphicsOption("looga.solid-compute-shading", LoogaDeveloperTopics.PlantsAndRocks,
                "Solid Compute Shading",
                "How the rocks and other Looga Lit surfaces of virtual geometry shade.\nOn (default): in compute, as the " +
                "plants.\nOff: in a pixel shader pass (slower, for comparisons, editor only: builds leave that pass out). The picture " +
                "is the same.",
                new[] { "Off", "On" }, level => VgCameraRenderer.SolidComputeShading = level != 0).WithSamePicture());
            LoogaGraphicsOptions.Register(new LoogaGraphicsOption("looga.runtime-value-compute-shading", LoogaDeveloperTopics.PlantsAndRocks,
                "Run-Time Value Compute Shading",
                "How the virtual geometry surfaces with run-time material values shade, for example the rocks that blend " +
                "into the terrain ground.\nOn (default): in compute, as the other solid surfaces (needs Solid Compute Shading).\n" +
                "Off: in a pixel shader pass (slower, for comparisons, editor only). The picture is the same.",
                new[] { "Off", "On" }, level => VgCameraRenderer.RuntimeValueComputeShading = level != 0)
                    .WithSamePicture());
            LoogaGraphicsOptions.Register(new LoogaGraphicsOption("looga.compute-material-binding", LoogaDeveloperTopics.PlantsAndRocks,
                "Compute Material Binding",
                "How the compute shading of virtual geometry gives each material to its compute shader (CPU cost).\n" +
                "One Call (default): one call for all values and textures of the material.\nPer Property: one call for each " +
                "shader property (for comparisons). The picture is the same.",
                new[] { "Per Property", "One Call" }, level => VgCameraRenderer.OneCallMaterialBinding = level != 0)
                    .WithSamePicture());
            LoogaGraphicsOptions.Register(new LoogaGraphicsOption("looga.brick-shadow-setups", LoogaDeveloperTopics.PlantShadows, "Brick Shadow Setups",
                "How the plants made of voxel bricks that move in the wind are placed in the shadows.\nOn (default): each brick " +
                "once before the draws.\nOff: again at each of the 8 corners of a brick (slower, for comparisons).",
                new[] { "Off", "On" }, level => VgCameraRenderer.BrickShadowSetups = level != 0).WithSamePicture());
            LoogaGraphicsOptions.Register(new LoogaGraphicsOption("looga.brick-shadow-groups", LoogaDeveloperTopics.PlantShadows, "Brick Shadow Groups",
                "How far plants made of voxel bricks are drawn into the shadows.\nOn: only the occupied groups of 8 bricks of each " +
                "voxel cluster.\nOff: all 128 brick slots of each voxel cluster (slower, for comparisons). The shadows are the same.",
                new[] { "Off", "On" }, level => VgCameraRenderer.GroupedShadowBricks = level != 0).WithSamePicture());
            LoogaGraphicsOptions.Register(new LoogaGraphicsOption("looga.moving-brick-shadow-detail", LoogaDeveloperTopics.PlantShadows,
                "Moving Brick Shadow Detail",
                "The detail of the shadows of far plants made of voxel bricks that move with the wind.\nFull (default): the same " +
                "bricks as the stored shadows.\nHalf: 2 times as large.\nQuarter: 4 times as large (faster, but moving trees " +
                "get darker than trees at rest).",
                new[] { "Full", "Half", "Quarter" },
                level => VgCameraRenderer.MovingBrickShadowCoarseness = level switch { 1 => 2f, 2 => 4f, _ => 1f })
                    .WithProjectLevel(0));
            LoogaGraphicsOptions.Register(new LoogaGraphicsOption("looga.moving-shadow-error", LoogaDeveloperTopics.PlantShadows, "Moving Shadow Error",
                "The allowed detail error of the plant shadows that draw each frame (moving in the wind, or fading).\n" +
                "2 Texels (default): as Unreal, more of them draw as voxel bricks (faster).\n1.5 Texels: between the two.\n" +
                "1 Texel: the same error as the still shadows (slower, for comparisons).",
                new[] { "2 Texels", "1.5 Texels", "1 Texel" },
                level => VgCameraRenderer.MovingShadowErrorScale = level switch { 1 => 1.5f, 2 => 1f, _ => 2f })
                    .WithProjectLevel(0));
        }

        // The settings that are only for tuning, comparisons and the Scene view. A setting that changes the quality for players needs an
        // option in a group instead.
        private static void MarkDeveloperSettings()
        {
            LoogaGraphicsOptions.MarkDeveloperSettings(
                "InstanceHierarchySettings.DefaultOcclusionTriangles", "InstanceRenderer.BatchedCulling",
                "InstanceRenderer.BatchedOcclusion", "InstanceRenderer.ClusterCulling",
                "InstanceRenderer.GpuResidentMotionVectors", "InstanceRenderer.MeasureCulling",
                "InstanceRenderer.ObjectMotionVectors", "InstanceVirtualGeometryHost.AllowGpuRanges",
                "InstanceVirtualGeometryHost.AllowSkeletonWind", "InstanceVirtualGeometryHost.AllowStillVegetation",
                "InstanceVirtualGeometryHost.Enabled");
            LoogaGraphicsOptions.MarkDeveloperSettings(
                "LoogaExactLightShadows.Enabled", "LoogaGi.ShowLight",
                "LoogaLightSwarm.AverageFrames", "LoogaLightSwarm.AvoidHiddenLights", "LoogaLightSwarm.Enabled",
                "LoogaLightSwarm.LongestHistory", "LoogaLightSwarm.MinimumLight", "LoogaLightSwarm.Samples",
                "LoogaLightSwarm.ShadowsForAllLights", "LoogaLightSwarm.SmoothOverPixels", "LoogaLightSwarm.SmoothOverTime",
                "LoogaGtaoRendererFeature.NearFieldSteps",
                "LoogaSceneViewAntialiasing.Mode", "LoogaSceneViewAntialiasing.MsaaSamples",
                "LoogaSceneViewAntialiasing.Quality", "LoogaSkyCloudsRenderer.AsyncCompute", "LoogaTemporalAntialiasing.ChangedFrames", "LoogaTemporalAntialiasing.Clip",
                "LoogaTemporalAntialiasing.HistorySharpness", "LoogaTemporalAntialiasing.MovingClip",
                "LoogaTemporalAntialiasing.MovingFrames", "LoogaTemporalAntialiasing.SharedWeight",
                "LoogaTemporalAntialiasing.StillFrames", "LoogaTemporalAntialiasing.Trend");
            LoogaGraphicsOptions.MarkDeveloperSettings(
                "LoogaShadowCasterTracking.EditModeSaveGuards", "LoogaShadowRendererFeature.AdaptiveReach",
                "LoogaShadowRendererFeature.DynamicCasterDistance", "LoogaShadowRendererFeature.EvenQuickRays", "LoogaShadowRendererFeature.MovesRaysWithUpscaler",
                "LoogaShadowRendererFeature.ForceComputeFilter", "LoogaShadowRendererFeature.GpuPageMarkMargin",
                "LoogaShadowRendererFeature.GpuShowStalePages", "LoogaShadowRendererFeature.MatchedWindDistance",
                "LoogaShadowRendererFeature.QuickRayDenoise", "LoogaShadowRendererFeature.QuickRayLength",
                "LoogaShadowRendererFeature.QuickRayMinimumLength", "LoogaShadowRendererFeature.QuickRayOptions",
                "LoogaShadowRendererFeature.ShadowRayDenoise", "LoogaShadowRendererFeature.ShadowRayLimits",
                "LoogaShadowRendererFeature.ShadowRaySlabs", "LoogaShadowRendererFeature.ShadowRayThickness",
                "LoogaShadowRendererFeature.ShadowRaysAlways", "LoogaShadowSceneView.Quality",
                "LoogaSunRays.PretendsNoHardware");
            LoogaGraphicsOptions.MarkDeveloperSettings("LoogaReflections.MaximumLeafRoughness", "LoogaReflections.MaximumRoughness");
            LoogaGraphicsOptions.MarkDeveloperSettings(
                "VgCameraRenderer.AllowCoarseCasterCulling", "VgCameraRenderer.FastCameraSpeed", "VgCameraRenderer.GiantWindDistance", "VgCameraRenderer.MergeShadeCopies",
                "VgCameraRenderer.PlantGrowMinimumScale", "VgCameraRenderer.PlantWindDistance", "VgCameraRenderer.SharedShadingSlope",
                "VgCameraRenderer.WindInstanceList", "VgCameraRenderer.WindMotionVectors", "VgPlacedObjects.Enabled",
                "VgScene.PagedMeshData", "VgScene.StreamGeometry");
        }

        private static void SetAmbientOcclusion(int level)
        {
            LoogaGtaoRendererFeature.QualityOverride = level switch
            {
                0 => new LoogaGtaoRendererFeature.QualityLevel(),
                1 => new LoogaGtaoRendererFeature.QualityLevel
                {
                    Enabled = true, HalfResolution = true, MaximumSlices = 2, MaximumSteps = 4
                },
                2 => new LoogaGtaoRendererFeature.QualityLevel { Enabled = true, HalfResolution = true },
                3 => new LoogaGtaoRendererFeature.QualityLevel { Enabled = true },
                _ => null
            };
        }

        private static int FindAmbientOcclusion()
        {
            LoogaGtaoRendererFeature feature = LoogaGraphicsOptions.FindRendererFeature<LoogaGtaoRendererFeature>();
            if (feature == null || !feature.enable) return 0;

            return feature.halfResolution ? 2 : 3;
        }

        private static int FindShadowResolution()
        {
            LoogaShadowRendererFeature feature = LoogaGraphicsOptions.FindRendererFeature<LoogaShadowRendererFeature>();
            return (feature != null ? feature.LevelResolution : LoogaShadowLevelResolution.Texels8192) switch
            {
                LoogaShadowLevelResolution.Texels2048 => 0,
                LoogaShadowLevelResolution.Texels4096 => 1,
                _ => 2
            };
        }

        private static int FindShadowFilter()
        {
            LoogaShadowRendererFeature feature = LoogaGraphicsOptions.FindRendererFeature<LoogaShadowRendererFeature>();
            return feature != null && feature.HalfResolutionResolve ? 0 : 1;
        }

        private static void SetClouds(int level)
        {
            LoogaSkyCloudsRenderer.Quality = level switch
            {
                0 => LoogaSkyCloudQuality.Low,
                2 => LoogaSkyCloudQuality.High,
                _ => LoogaSkyCloudQuality.Medium
            };
        }

        private static void SetShadowFilter(int level)
        {
            LoogaShadowRendererFeature.HalfResolutionResolveOverride = level switch
            {
                0 => true,
                1 => false,
                _ => null
            };
        }

        private static void SetTextureDetail(int level)
        {
            int missingMips = level < 0 ? 0 : 2 - level;
            TextureStreaming.QualityMipBias = missingMips;
            // A quarter loses the small stones of the ground at the feet of the player, and saves little more than a half.
            SurfaceTextures.MipLimit = Mathf.Min(missingMips, 1);
        }

        private static LoogaUpscalingMethod GetUpscaler(int level)
        {
            return level switch
            {
                0 => LoogaUpscalingMethod.Fsr,
                1 => LoogaUpscalingMethod.Dlss,
                _ => LoogaUpscalingMethod.None
            };
        }

        // The levels are in the order of s_upscalingModes.
        private static LoogaUpscalingMode GetUpscalingMode(int level)
        {
            return level switch
            {
                0 => LoogaUpscalingMode.Automatic,
                1 => LoogaUpscalingMode.UltraPerformance,
                2 => LoogaUpscalingMode.Performance,
                3 => LoogaUpscalingMode.Balanced,
                4 => LoogaUpscalingMode.Quality,
                5 => LoogaUpscalingMode.Native,
                _ => LoogaUpscalingMode.Off
            };
        }

        private static void ApplyQuickRays()
        {
            LoogaShadowRendererFeature.QuickShadowRays = s_usesQuickRays ? s_quickRays : 0;
            LoogaShadowRendererFeature.QuickRaySteps = s_raySteps > 0 ? s_raySteps : GetRaySteps();
        }

        // The Medium shadow quality has 6 rays with 3 steps.
        private static int GetRaySteps()
        {
            return s_quickRays == 6 ? 3 : 4;
        }

        private static void SetTreeShadowMotion(int level)
        {
            VgCameraRenderer.RestTreeShadows = level != 2;
            s_stillTreeShadows = level <= 0;
            ApplyMovingShadowDistance();
        }

        private static void SetSmallPlantShadows(int level)
        {
            s_stillPlantShadows = level != 1;
            ApplyMovingShadowDistance();
        }

        private static void SetMovingShadowDistance(int level)
        {
            s_movingShadowDistance = level == 1 ? 40f : VgCameraRenderer.DefaultMovingShadowDistance;
            ApplyMovingShadowDistance();
        }

        private static void ApplyMovingShadowDistance()
        {
            VgCameraRenderer.TreeShadowPoseDistance = s_stillTreeShadows ? VgCameraRenderer.StillShadowDistance : s_movingShadowDistance;
            VgCameraRenderer.PlantShadowDistance = s_stillPlantShadows ? VgCameraRenderer.StillShadowDistance : s_movingShadowDistance;
        }
    }
}
