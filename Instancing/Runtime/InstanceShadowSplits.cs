using System;
using System.Collections.Generic;
using UnityEngine;

namespace LoogaSoft.Instancing
{
    /// <summary>
    /// What a custom shadow renderer tells instancing about its lights' shadow culls. Texel sizes: the culling context
    /// carries each split's volume but not its resolution. With them, shadow culling measures casters in texels of
    /// each split: it skips casters below a minimum texel size and floors their LOD. Ignored culls: culls whose casters
    /// the shadow renderer never draws.
    /// </summary>
    public static class InstanceShadowSplits
    {
        /// <summary>Most splits a culling view can describe.</summary>
        public const int MaximumSplits = 16;

        private sealed class Entry
        {
            internal readonly float[] TexelSizes = new float[MaximumSplits];
            internal int Count;
            internal int Frame;
            internal int DynamicOnlySplits;
            internal int PersistentSplits;
        }

        private static readonly Dictionary<int, Entry> Entries = new();
        private static readonly Dictionary<int, int> IgnoredLights = new();

        // Shadow renderers read the regions published since their last draw. Older regions are lost, and a renderer
        // that missed them redraws all its cached casters.
        private const int MaximumStaticCasterRegions = 256;
        private static readonly Bounds[] StaticCasterRegions = new Bounds[MaximumStaticCasterRegions];

        /// <summary>
        /// Changes whenever the static shadow casters of any instance renderer change: instances, visibility,
        /// quality, uploads, rendering state or disposal. A shadow renderer that caches static casters redraws
        /// them when this value changes.
        /// </summary>
        public static long StaticCasterRevision { get; private set; }

        /// <summary>
        /// Advances <see cref="StaticCasterRevision"/>, so shadow renderers redraw their cached static casters. A custom
        /// BatchRendererGroup that marks its draws as static shadow casters calls this after its casters change.
        /// Use the overload with bounds when the change has known bounds.
        /// </summary>
        public static void NotifyStaticCastersChanged()
        {
            StaticCasterRevision++;
        }

        /// <summary>
        /// Number of static caster regions published with <see cref="NotifyStaticCastersChanged(Bounds)"/>. Region
        /// r (from 0) is the r-th published region.
        /// </summary>
        public static long StaticCasterRegionRevision { get; private set; }

        /// <summary>
        /// Publishes the world bounds of changed static shadow casters. The bounds must include the old and the new
        /// casters. Shadow renderers that cache static casters redraw only the cached parts that the bounds shadow.
        /// </summary>
        public static void NotifyStaticCastersChanged(Bounds worldBounds)
        {
            StaticCasterRegions[StaticCasterRegionRevision % MaximumStaticCasterRegions] = worldBounds;
            StaticCasterRegionRevision++;
        }

        /// <summary>
        /// Gets the published region with the given number (see <see cref="StaticCasterRegionRevision"/>). False when
        /// the region is no longer kept: the reader must then redraw all its cached casters.
        /// </summary>
        public static bool TryGetStaticCasterRegion(long region, out Bounds worldBounds)
        {
            worldBounds = default;
            if (region < 0 || region >= StaticCasterRegionRevision ||
                StaticCasterRegionRevision - region > MaximumStaticCasterRegions) return false;
            worldBounds = StaticCasterRegions[region % MaximumStaticCasterRegions];
            return true;
        }

        /// <summary>
        /// Publish the world-space texel size of each split for the light's next shadow cull, in split order.
        /// Call this from the main thread before culling. Values expire after the current frame, so a shadow
        /// renderer that stops publishing stops applying texel rules. Bit i of <paramref name="dynamicOnlySplits"/>
        /// marks split i as drawn without static shadow casters, which the shadow renderer caches: static
        /// renderers then skip that split. Bit i of <paramref name="persistentSplits"/> marks split i as kept between
        /// frames, for example a strip that fills a cache. Its casters must not depend on the camera.
        /// </summary>
        public static void SetTexelSizes(Light light, ReadOnlySpan<float> texelSizes, int dynamicOnlySplits = 0,
            int persistentSplits = 0)
        {
            if (light == null) throw new ArgumentNullException(nameof(light));
            if (texelSizes.Length > MaximumSplits) throw new ArgumentOutOfRangeException(nameof(texelSizes));
            int id = light.GetInstanceID();
            if (!Entries.TryGetValue(id, out Entry entry))
            {
                entry = new Entry();
                Entries.Add(id, entry);
            }
            for (int i = 0; i < texelSizes.Length; i++)
            {
                float size = texelSizes[i];
                if (!float.IsFinite(size) || size <= 0) throw new ArgumentException("Texel sizes must be positive and finite.", nameof(texelSizes));
                entry.TexelSizes[i] = size;
            }
            entry.Count = texelSizes.Length;
            entry.Frame = Time.frameCount;
            entry.DynamicOnlySplits = dynamicOnlySplits;
            entry.PersistentSplits = persistentSplits;
        }

        /// <summary>Stop applying texel rules to the light's shadow culls.</summary>
        public static void Clear(Light light)
        {
            if (light != null) Entries.Remove(light.GetInstanceID());
        }

        /// <summary>
        /// Draw no instances into the light's shadow culls until <see cref="ResumeCulls"/>, at most for the current
        /// frame. A shadow renderer that replaces the pipeline's shadow map sets this around the pipeline's own cull,
        /// whose casters it never draws, so instancing skips that cull's compute work.
        /// </summary>
        public static void IgnoreCulls(Light light)
        {
            if (light == null) throw new ArgumentNullException(nameof(light));
            IgnoredLights[light.GetInstanceID()] = Time.frameCount;
        }

        /// <summary>Cull instances for the light's shadows again.</summary>
        public static void ResumeCulls(Light light)
        {
            if (light != null) IgnoredLights.Remove(light.GetInstanceID());
        }

        /// <summary>
        /// True while the light's shadow culls must draw nothing (see <see cref="IgnoreCulls"/>). A custom
        /// BatchRendererGroup checks it with the light instance ID of its culling view.
        /// </summary>
        public static bool IsCullIgnored(int lightInstanceId)
        {
            return IsIgnored(lightInstanceId);
        }

        /// <summary>
        /// Copies the texel sizes that the shadow renderer published for the light's current cull, in split order.
        /// False when it published none for this frame or for another split count. A custom BatchRendererGroup
        /// skips the splits in <paramref name="dynamicOnlySplits"/>: the shadow renderer caches their static casters.
        /// </summary>
        public static bool TryGetSplitTexelSizes(int lightInstanceId, Span<float> texelSizes, out int dynamicOnlySplits)
        {
            return TryGetSplitTexelSizes(lightInstanceId, texelSizes, out dynamicOnlySplits, out _);
        }

        /// <summary>
        /// Copies the texel sizes like the overload above. <paramref name="persistentSplits"/> holds the splits that the
        /// shadow renderer keeps between frames, so a caster must not select its geometry from the camera there.
        /// </summary>
        public static bool TryGetSplitTexelSizes(int lightInstanceId, Span<float> texelSizes, out int dynamicOnlySplits,
            out int persistentSplits)
        {
            persistentSplits = 0;
            if (!TryGetTexelSizes(lightInstanceId, texelSizes.Length, out float[] sizes, out dynamicOnlySplits)) return false;
            sizes.AsSpan(0, texelSizes.Length).CopyTo(texelSizes);
            persistentSplits = Entries[lightInstanceId].PersistentSplits;
            return true;
        }

        internal static bool IsIgnored(int lightInstanceId)
        {
            return IgnoredLights.TryGetValue(lightInstanceId, out int frame) && frame == Time.frameCount;
        }

        // The sizes must describe exactly the view's splits, and come from this frame.
        internal static bool TryGetTexelSizes(int lightInstanceId, int splitCount, out float[] texelSizes,
            out int dynamicOnlySplits)
        {
            texelSizes = null;
            dynamicOnlySplits = 0;
            if (!Entries.TryGetValue(lightInstanceId, out Entry entry) || entry.Count != splitCount ||
                entry.Frame != Time.frameCount) return false;
            texelSizes = entry.TexelSizes;
            dynamicOnlySplits = entry.DynamicOnlySplits;
            return true;
        }
    }
}
