using UnityEngine;

namespace LoogaSoft.Shadows
{
    internal readonly struct LoogaShadowResolvedSettings
    {
        // The depth box, relative to the shadow distance: the receivers on both sides of the camera (2), the hold on both
        // sides (2), and casters toward the light (1), with a small margin.
        private const float DepthRangeScale = 5.25f;
        private const float DepthReachScale = 2.05f;

        /// <summary>The start of the shadow fade, as a part of the shadow distance.</summary>
        public const float FadeStart = 0.9f;

        public readonly LoogaShadowQuality Quality;
        public readonly bool RenderSceneView;
        public readonly float NearClipmapRadius;
        public readonly float ShadowDistance;
        public readonly float DepthRange;
        /// <summary>How far the camera can move along the light before a cached level takes a new depth and redraws.</summary>
        public readonly float DepthHold;
        /// <summary>How far the depth box reaches from the camera, away from the light.</summary>
        public readonly float DepthReach;
        public readonly float SourceAngularDiameter;
        public readonly float Softness;
        public readonly float MaximumPenumbra;
        public readonly float DepthBias;
        public readonly float NormalBias;
        public readonly float ClipmapBlend;
        public readonly LoogaShadowNormalsSource NormalsSource;
        public readonly LoogaShadowDebugView DebugView;
        public readonly int AtlasResolution;
        public readonly int ClipmapCount;
        public readonly int BlockerSampleCount;
        public readonly int FilterSampleCount;
        public readonly int CachedLevels;
        public readonly string SettingsSource;
        // Stage C2 step 6c: paged levels of doubling radius from NearClipmapRadius, camera-centred on whole pages.
        public readonly bool DoublingLevels;
        // Stage C2 step 7 (U-C35 = A): the page pool budget in MB of the quality tier (PagedResolve).
        public readonly float PagePoolBudget;

        // The part of a level's radius that limits its kernels (LoogaKernelRadius of LoogaShadowClipmapLevels.hlsl).
        public readonly float KernelRadiusScale;

        /// <summary>The level resolution of the near clipmap radius and of the level count: 16 x 16 pages.</summary>
        internal const int BaseLevelResolution = 2048;

        // The page table holds 64 x 64 pages of 128 texels for each level.
        private const int MaximumLevelResolution =
            LoogaShadowPageStatistics.TableSize * LoogaShadowPageStatistics.PageTexels;

        private LoogaShadowResolvedSettings(
            LoogaShadowSettings settings,
            LoogaShadowLight shadowLight,
            string settingsSource,
            int maximumDoublingLevels,
            LoogaShadowQuality? quality,
            int levelResolution)
        {
            Quality = quality ?? settings.Quality;
            RenderSceneView = settings.RenderSceneView;
            NearClipmapRadius = settings.NearClipmapRadius;
            ShadowDistance = settings.ShadowDistance;
            // Every receiver inside the shadow distance lies within one shadow distance of the camera along the
            // light, whatever the view direction and sun elevation. A smaller box drops receivers out of a level.
            DepthRange = Mathf.Max(settings.DepthRange, settings.ShadowDistance * DepthRangeScale);
            DepthHold = settings.ShadowDistance;
            DepthReach = settings.ShadowDistance * DepthReachScale;
            SourceAngularDiameter = settings.SourceAngularDiameter;
            Softness = settings.Softness;
            MaximumPenumbra = settings.MaximumPenumbra;
            DepthBias = settings.DepthBias;
            NormalBias = settings.NormalBias;
            ClipmapBlend = settings.ClipmapBlend;
            NormalsSource = settings.NormalsSource;
            DebugView = settings.DebugView;
            SettingsSource = settingsSource;

            (AtlasResolution, ClipmapCount, BlockerSampleCount, FilterSampleCount) = Quality switch
            {
                LoogaShadowQuality.Low => (2048, 3, 8, 16),
                LoogaShadowQuality.Medium => (4096, 4, 10, 24),
                LoogaShadowQuality.Ultra => (8192, 4, 16, 48),
                _ => (4096, 4, 12, 32)
            };

            PagePoolBudget = Quality switch
            {
                LoogaShadowQuality.Low => 128f,
                LoogaShadowQuality.Ultra => 256f,
                _ => 160f
            };

            // Doubling levels (U-C23 = A): levels until the radius reaches the shadow distance, at most the maximum.
            // A larger ratio keeps the doubling and stops short of the shadow distance.
            DoublingLevels = maximumDoublingLevels > 0;
            KernelRadiusScale = 1f;
            if (DoublingLevels)
            {
                // The tier moves the finest level by whole doublings (U-C35 = A). For camera-centred doubling
                // levels, this gives the same pages as a whole-level resolution bias.
                NearClipmapRadius *= GetDoublingRadiusScale(Quality);
                ClipmapCount = GetDoublingLevelCount(NearClipmapRadius, ShadowDistance, maximumDoublingLevels);
                // More texels: the levels keep their texel sizes and grow, so the coarsest levels do not change. Finer levels
                // come in front, down to the near radius, while the level capacity has room.
                int resolution = Mathf.Clamp(Mathf.ClosestPowerOfTwo(levelResolution), BaseLevelResolution,
                    MaximumLevelResolution);
                int scale = resolution / BaseLevelResolution;
                int doublings = Mathf.RoundToInt(Mathf.Log(scale, 2f));
                int finerLevels = Mathf.Min(doublings, maximumDoublingLevels - ClipmapCount);
                ClipmapCount += finerLevels;
                NearClipmapRadius *= 1 << (doublings - finerLevels);
                AtlasResolution = 2 * resolution;
                KernelRadiusScale = 1f / scale;
                PagePoolBudget *= scale;
            }

            // The finest level is never cached, and each cached level needs up to two extra culling splits.
            CachedLevels = Mathf.Clamp(settings.CachedLevels, 0, ClipmapCount);

            if (shadowLight != null && shadowLight.OverrideSourceAngularDiameter)
                SourceAngularDiameter = shadowLight.SourceAngularDiameter;
        }

        public int TileResolution => AtlasResolution / 2;

        /// <summary>The radius of a doubling level (<see cref="DoublingLevels"/>).</summary>
        public float GetDoublingRadius(int level) => NearClipmapRadius * (1 << level);

        /// <summary>
        /// The scale of the finest doubling level radius per tier: Low 2, Medium and High 1, Ultra 0.5 (U-C37 = A:
        /// Medium and High share a layout, as in the quality table).
        /// </summary>
        public static float GetDoublingRadiusScale(LoogaShadowQuality quality)
        {
            return quality switch
            {
                LoogaShadowQuality.Low => 2f,
                LoogaShadowQuality.Ultra => 0.5f,
                _ => 1f
            };
        }

        private static int GetDoublingLevelCount(float nearRadius, float shadowDistance, int maximumLevels)
        {
            int count = 1;
            for (float radius = Mathf.Max(nearRadius, 0.01f); radius < shadowDistance && count < maximumLevels;
                radius *= 2f)
                count++;

            return count;
        }

        public bool IsCachedLevel(int level) => level >= ClipmapCount - CachedLevels;

        public int GetClipmapResolution(int level)
        {
            if (Quality == LoogaShadowQuality.Ultra)
                return level == 0 ? 4096 : 2048;

            return TileResolution;
        }

        /// <param name="maximumDoublingLevels">
        /// 0: the quality table's receiver-fitted levels. Else paged doubling levels, at most this many (stage C2 6c).
        /// </param>
        /// <param name="levelResolution">The texels on each axis of a doubling level.</param>
        /// <param name="quality">A tier that replaces the settings' quality (Scene view quality), or null.</param>
        public static LoogaShadowResolvedSettings Resolve(
            LoogaShadowSettings rendererSettings,
            LoogaShadowLight shadowLight,
            int maximumDoublingLevels = 0,
            LoogaShadowQuality? quality = null,
            int levelResolution = BaseLevelResolution)
        {
            rendererSettings.EnsureInitialized();
            LoogaShadowProfile lightProfile = shadowLight != null ? shadowLight.ProfileOverride : null;
            LoogaShadowSettings settings;
            string source;

            if (lightProfile != null)
            {
                settings = lightProfile.Settings;
                source = lightProfile.name + " (Light Override)";
            }
            else
            {
                settings = rendererSettings;
                source = "Renderer Feature";
            }

            settings.Validate();
            return new LoogaShadowResolvedSettings(settings, shadowLight, source, maximumDoublingLevels, quality,
                levelResolution);
        }
    }
}
