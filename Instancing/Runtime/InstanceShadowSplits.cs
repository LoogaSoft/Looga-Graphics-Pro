using System;
using System.Collections.Generic;
using UnityEngine;
using UnityEngine.Rendering;

namespace LoogaSoft.Instancing
{
    /// <summary>
    /// What a custom shadow renderer tells instancing about its lights' shadow culls. Texel sizes: the culling context
    /// carries each split's volume but not its resolution. With them, shadow culling measures casters in texels of
    /// each split: it skips casters below a minimum texel size and floors their LOD. Ignored culls: culls whose casters
    /// the shadow renderer never draws. View culls: a camera cull of the shadow renderer whose views are shadow splits,
    /// with no engine limit on the split count.
    /// </summary>
    public static class InstanceShadowSplits
    {
        /// <summary>
        /// The entity ID of the object (light or camera) of a culling view. It is the same value as the object's
        /// GetEntityId. Unity 6.3 gives only the instance ID, which converts to an entity ID.
        /// </summary>
        public static EntityId ViewEntityId(BatchPackedCullingViewID viewID)
        {
#if UNITY_6000_7_OR_NEWER
            return viewID.GetEntityId();
#else
            return viewID.GetInstanceID();
#endif
        }

        /// <summary>
        /// The rendering layer of view cull draws that write Looga Shadows pages (a LoogaShadowPages pass). The other
        /// draws of a view cull have every layer but this one, so a renderer list takes one kind.
        /// </summary>
        public const uint PageWriteRenderingLayer = 1u << 31;

        /// <summary>
        /// The rendering layer of merged page write draws: one draw holds the casters of all levels, with the level in the
        /// bits from <see cref="PageLevelShift"/> of each visible entry (LoogaShadowPageWrite.hlsl). These draws have no
        /// other layer.
        /// </summary>
        public const uint MergedPageRenderingLayer = 1u << 30;

        /// <summary>The first bit of the level in an entry of a merged page write list.</summary>
        public const int PageLevelShift = 20;

        /// <summary>The instances of a merged page write list have indices below this value.</summary>
        public const int MaximumMergedInstances = 1 << PageLevelShift;

        /// <summary>
        /// The batch layer of the merged page write draws of a cull: of its fill views (persistent) or of its other views.
        /// </summary>
        public static int GetMergedPageBatchLayer(bool fill, bool twoSided)
        {
            return (fill ? 1 : 0) + (twoSided ? MaximumSplits : 0);
        }

        /// <summary>Most splits a culling view can describe.</summary>
        public const int MaximumSplits = 16;

        private sealed class Entry
        {
            internal readonly float[] TexelSizes = new float[MaximumSplits];
            internal int Count;
            internal int Frame;
            internal int DynamicOnlySplits;
            internal int PersistentSplits;
            internal int WindCachedSplits;
            internal int CameraFreeSplits;
            internal int ViewCullSplits;
            internal readonly float[] WindSafeDistances = new float[MaximumSplits];
        }

        /// <summary>
        /// A view cull of this frame (<see cref="SetViewCull"/>), by the instance ID of the cull's camera. Other
        /// BatchRendererGroups that draw shadow casters (for example terrain) read it to draw into the views.
        /// </summary>
        public sealed class ViewCull
        {
            internal readonly InstanceShadowView[] Views = new InstanceShadowView[MaximumSplits];
            internal readonly Vector4[] Planes = new Vector4[MaximumSplits * MaximumViewPlanes];
            internal readonly float[] TexelSizes = new float[MaximumSplits];
            internal readonly float[] WindSafeDistances = new float[MaximumSplits];
            internal int Count;
            internal int PlaneCount;
            internal int Frame;
            internal EntityId LightInstanceId;
            internal int Layer;
            internal uint CameraCullingMask;
            internal uint ShadowRenderingLayers;
            internal uint DrawnBatchLayers;
            internal uint DrawnPageBatchLayers;
            internal uint MergedPageBatchLayers;
            internal uint PageWriteViews;
            internal uint FillViews;
            internal readonly Vector4[] PageLists = new Vector4[MaximumSplits];
            internal GraphicsBuffer DroppedViews;
            internal GraphicsBuffer PageMarks;
            internal GraphicsBuffer PageMarkViews;
            internal GraphicsBuffer ResidentPages;
            internal GraphicsBuffer FillPageRects;
            internal List<CommandBuffer> Deferred;

            /// <summary>The page mark views (see <see cref="SetViewCull"/>), or null.</summary>
            public GraphicsBuffer PageViews => PageMarks != null ? PageMarkViews : null;

            /// <summary>
            /// The pages that take casters and, after them, the pages that static casters fill (see
            /// <see cref="SetViewCull"/>), or null.
            /// </summary>
            public GraphicsBuffer PageMasks => PageMarks != null ? ResidentPages : null;

            /// <summary>
            /// Keeps a recorded GPU cull for the shadow renderer, which executes it later in the frame and releases it to
            /// the CommandBufferPool. False: the shadow renderer does not defer culls, the caller executes it now.
            /// </summary>
            public bool TryDefer(CommandBuffer commands)
            {
                if (Deferred == null)
                    return false;

                Deferred.Add(commands);
                return true;
            }

            /// <summary>The number of views (shadow splits).</summary>
            public int ViewCount => Count;

            /// <summary>The GameObject layer of the cull. Draws of the views use it.</summary>
            public int DrawLayer => Layer;

            /// <summary>The instance ID of the light whose shadows the views draw.</summary>
            public EntityId ShadowLightId => LightInstanceId;

            /// <summary>The culling mask of the rendering camera. Casters on other layers do not draw.</summary>
            public uint RenderingCullingMask => CameraCullingMask;

            /// <summary>The split rules of a view. Its plane offset is into <see cref="GetPlanes"/> of all views.</summary>
            public InstanceShadowView GetView(int view)
            {
                return Views[view];
            }

            /// <summary>The culling planes of a view (normal xyz, distance w).</summary>
            public ReadOnlySpan<Vector4> GetPlanes(int view)
            {
                InstanceShadowView described = Views[view];
                return new ReadOnlySpan<Vector4>(Planes, described.PlaneOffset, described.PlaneCount);
            }

            /// <summary>Records a draw into a batch layer, so the shadow renderer draws the layer's renderer list.</summary>
            public void AddDrawnBatchLayer(int batchLayer)
            {
                DrawnBatchLayers |= 1u << batchLayer;
            }

            /// <summary>
            /// Records a page write draw into a batch layer (<see cref="InstanceShadowViewFlags.PageWrites"/>, a range with
            /// <see cref="PageWriteRenderingLayer"/>), so the shadow renderer draws the layer's page write list.
            /// </summary>
            public void AddDrawnPageBatchLayer(int batchLayer)
            {
                DrawnPageBatchLayers |= 1u << batchLayer;
            }

            /// <summary>True when the page write draws of the views merge (see <see cref="SetViewCull"/>).</summary>
            public bool MergesPages { get; internal set; }

            /// <summary>The views with page writes (bit = view), of which the views in <see cref="FillViewMask"/> fill.</summary>
            public uint PageWriteViewMask => PageWriteViews;

            /// <summary>The persistent views (bit = view).</summary>
            public uint FillViewMask => FillViews;

            // The instance lists merge only in a cull with enough views for the list slots.
            internal bool MergesLists => MergesPages && PageWriteViews != 0 && Count > MergedFillList;

            // The visible list of a merged draw. Fixed slots, so the measured list sizes do not depend on the view order,
            // and not the first ones: the list sizes of a slot apply to all views, and a camera view has only slot 0.
            internal static int GetMergedList(bool fill)
            {
                return fill ? MergedFillList : MergedFillList - 1;
            }

            internal const int MergedFillList = 6;

            // The visible lists of the parts with page writes. The views with page writes share the merged lists. Each other
            // view keeps a list of its own: its own slot, or the slot of a view with page writes when a merged list has it.
            // x: list, y: level, z: 1 for a merged list. w: the views that use list slot v (bit = view).
            internal void LayoutPageLists()
            {
                if (!MergesLists) return;
                uint used = 0;
                if ((PageWriteViews & FillViews) != 0) used |= 1u << GetMergedList(true);
                if ((PageWriteViews & ~FillViews) != 0) used |= 1u << GetMergedList(false);
                uint free = PageWriteViews & ~used;
                for (int view = 0; view < Count; view++)
                {
                    bool pages = (PageWriteViews >> view & 1) != 0;
                    int list = view;
                    if (pages)
                    {
                        list = GetMergedList((FillViews >> view & 1) != 0);
                    }
                    else if ((used >> view & 1) != 0)
                    {
                        list = Unity.Mathematics.math.tzcnt(free);
                        free &= free - 1;
                    }

                    PageLists[view] = new Vector4(list, Views[view].Level, pages ? 1 : 0, 0);
                }

                for (int view = 0; view < Count; view++)
                {
                    int list = (int)PageLists[view].x;
                    PageLists[view].w += 1 << view;
                    if (list != view) PageLists[list].w += 1 << view;
                }
            }

            /// <summary>
            /// Records a merged page write draw (<see cref="MergedPageRenderingLayer"/>, in the batch layer of
            /// <see cref="GetMergedPageBatchLayer"/>) that draws into the given views (bit = view), so the shadow renderer
            /// draws the merged lists and merges the pages of these views.
            /// </summary>
            public void AddMergedPageDraw(uint views, bool twoSided)
            {
                MergedPageBatchLayers |= twoSided ? views << MaximumSplits : views;
            }

            /// <summary>
            /// Marks all views as dropped, for a cull that could not draw its casters (see the droppedViews parameter of
            /// <see cref="SetViewCull"/>): the shadow renderer redraws the cached casters of the views.
            /// </summary>
            public void DropAllViews(CommandBuffer commands)
            {
                if (DroppedViews == null || Count == 0)
                    return;

                uint views = Count >= 32 ? uint.MaxValue : (1u << Count) - 1u;
                commands.SetBufferData(DroppedViews, new[] { views });
            }
        }

        /// <summary>Most culling planes of one view of a view cull.</summary>
        public const int MaximumViewPlanes = 10;

        private static readonly Dictionary<EntityId, Entry> Entries = new();
        private static readonly Dictionary<EntityId, ViewCull> ViewCulls = new();
        // The LOD parameters of each light's last shadow cull, with its frame. A view cull of the light selects with them.
        private static readonly Dictionary<EntityId, (LODParameters Lod, int Frame)> LightLods = new();
        private static readonly Dictionary<EntityId, int> IgnoredLights = new();
        // The freeze distances (InstanceShadowMotion.FreezeBeyond) that each instance renderer uses.
        private static readonly Dictionary<object, float[]> FreezeDistances = new();

        // Shadow renderers read the regions published since their last draw. Older regions are lost, and a renderer
        // that missed them redraws all its cached casters.
        private const int MaximumStaticCasterRegions = 1024;
        private static readonly Bounds[] StaticCasterRegions = new Bounds[MaximumStaticCasterRegions];
        private static readonly float[] StaticCasterRegionTexels = new float[MaximumStaticCasterRegions];
        private static readonly float[] StaticCasterRegionDistances = new float[MaximumStaticCasterRegions];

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
            NotifyStaticCastersChanged(worldBounds, float.PositiveInfinity, float.PositiveInfinity);
        }

        /// <summary>
        /// Publishes the world bounds of changed static shadow casters, as the overload above, with the splits where the
        /// changed casters draw. They draw only in splits whose texel size is at most
        /// <paramref name="largestTexelSize"/> (the texel rule, <see cref="InstanceRenderer.MinimumShadowTexels"/>). They
        /// do not draw in a cached split whose receivers are all at least <paramref name="shadowDistance"/> from the
        /// camera (their shadow distance). Shadow renderers do not redraw the other cached levels for this region.
        /// Unreal also invalidates only the virtual shadow pages where a changed primitive renders.
        /// </summary>
        public static void NotifyStaticCastersChanged(Bounds worldBounds, float largestTexelSize, float shadowDistance)
        {
            long index = StaticCasterRegionRevision % MaximumStaticCasterRegions;
            StaticCasterRegions[index] = worldBounds;
            StaticCasterRegionTexels[index] = largestTexelSize > 0 ? largestTexelSize : float.PositiveInfinity;
            StaticCasterRegionDistances[index] = shadowDistance > 0 ? shadowDistance : float.PositiveInfinity;
            StaticCasterRegionRevision++;
        }

        /// <summary>
        /// Gets the published region with the given number (see <see cref="StaticCasterRegionRevision"/>). False when
        /// the region is no longer kept: the reader must then redraw all its cached casters.
        /// </summary>
        public static bool TryGetStaticCasterRegion(long region, out Bounds worldBounds)
        {
            return TryGetStaticCasterRegion(region, out worldBounds, out _, out _);
        }

        /// <summary>
        /// Gets the published region with the given number, as the overload above, with the largest split texel size in
        /// which its casters draw and their shadow distance (positive infinity: no limit).
        /// </summary>
        public static bool TryGetStaticCasterRegion(long region, out Bounds worldBounds, out float largestTexelSize,
            out float shadowDistance)
        {
            worldBounds = default;
            largestTexelSize = float.PositiveInfinity;
            shadowDistance = float.PositiveInfinity;
            if (region < 0 || region >= StaticCasterRegionRevision ||
                StaticCasterRegionRevision - region > MaximumStaticCasterRegions) return false;
            long index = region % MaximumStaticCasterRegions;
            worldBounds = StaticCasterRegions[index];
            largestTexelSize = StaticCasterRegionTexels[index];
            shadowDistance = StaticCasterRegionDistances[index];
            return true;
        }

        /// <summary>
        /// Publish the world-space texel size of each split for the light's next shadow cull, in split order.
        /// Call this from the main thread before culling. Values expire after the current frame, so a shadow
        /// renderer that stops publishing stops applying texel rules. Bit i of <paramref name="dynamicOnlySplits"/>
        /// marks split i as drawn without static shadow casters, which the shadow renderer caches: static
        /// renderers then skip that split. Bit i of <paramref name="persistentSplits"/> marks split i as kept between
        /// frames, for example a strip that fills a cache. Its casters must not depend on the camera.
        /// Bit i of <paramref name="windCachedSplits"/> marks split i (a cached level or its strip) where static
        /// casters whose shaders move vertices (wind) may stay cached: no receiver near the camera reads that
        /// split. In the other splits such casters draw every frame, and the strips of the other levels skip them.
        /// </summary>
        public static void SetTexelSizes(Light light, ReadOnlySpan<float> texelSizes, int dynamicOnlySplits = 0,
            int persistentSplits = 0, int windCachedSplits = 0)
        {
            SetTexelSizes(light, texelSizes, dynamicOnlySplits, persistentSplits, windCachedSplits, default);
        }

        /// <summary>
        /// Publishes the texel sizes like the overload above. <paramref name="windSafeDistances"/> holds, in split order,
        /// the largest camera distance within which no receiver reads the split (zero for the splits of the finest
        /// level and of levels without a cache). Casters with their own freeze distance
        /// (<see cref="InstanceShadowMotion.FreezeBeyond"/>) stay cached in the cached splits that are safe for it. An
        /// empty span publishes zero for every split.
        /// </summary>
        public static void SetTexelSizes(Light light, ReadOnlySpan<float> texelSizes, int dynamicOnlySplits,
            int persistentSplits, int windCachedSplits, ReadOnlySpan<float> windSafeDistances)
        {
            if (light == null) throw new ArgumentNullException(nameof(light));
            if (texelSizes.Length > MaximumSplits) throw new ArgumentOutOfRangeException(nameof(texelSizes));
            EntityId id = light.GetEntityId();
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
            entry.WindCachedSplits = windCachedSplits;
            entry.CameraFreeSplits = 0;
            entry.ViewCullSplits = 0;
            for (int i = 0; i < texelSizes.Length; i++)
            {
                entry.WindSafeDistances[i] = i < windSafeDistances.Length && float.IsFinite(windSafeDistances[i]) ?
                    Mathf.Max(windSafeDistances[i], 0) : 0;
            }
        }

        /// <summary>
        /// The cache class of a cached split for its wind safe distance: the number of freeze distances in use (the
        /// shadow renderer's <paramref name="defaultDistance"/> and the FreezeBeyond distances of all instance
        /// renderers) that are not larger than <paramref name="safeDistance"/>. The set of cached wind casters of the
        /// split changes only when this value changes, so a shadow renderer keys its caches with it.
        /// </summary>
        public static int GetWindCacheClass(float safeDistance, float defaultDistance)
        {
            int count = defaultDistance <= safeDistance ? 1 : 0;
            foreach (float[] distances in FreezeDistances.Values)
            {
                foreach (float distance in distances)
                {
                    if (distance <= safeDistance)
                        count++;
                }
            }
            return count;
        }

        // Replaces the freeze distances of one instance renderer. An empty array or null removes them.
        internal static void SetFreezeDistances(object owner, float[] distances)
        {
            if (distances == null || distances.Length == 0)
                FreezeDistances.Remove(owner);
            else
                FreezeDistances[owner] = distances;
        }

        /// <summary>Stop applying texel rules to the light's shadow culls.</summary>
        public static void Clear(Light light)
        {
            if (light != null) Entries.Remove(light.GetEntityId());
        }

        /// <summary>
        /// Draw no instances into the light's shadow culls until <see cref="ResumeCulls"/>, at most for the current
        /// frame. A shadow renderer that replaces the pipeline's shadow map sets this around the pipeline's own cull,
        /// whose casters it never draws, so instancing skips that cull's compute work.
        /// </summary>
        public static void IgnoreCulls(Light light)
        {
            if (light == null) throw new ArgumentNullException(nameof(light));
            IgnoredLights[light.GetEntityId()] = Time.frameCount;
        }

        /// <summary>Cull instances for the light's shadows again.</summary>
        public static void ResumeCulls(Light light)
        {
            if (light != null) IgnoredLights.Remove(light.GetEntityId());
        }

        /// <summary>
        /// True while the light's shadow culls must draw nothing (see <see cref="IgnoreCulls"/>). A custom
        /// BatchRendererGroup checks it with the light instance ID of its culling view.
        /// </summary>
        public static bool IsCullIgnored(EntityId lightInstanceId)
        {
            return IsIgnored(lightInstanceId);
        }

        /// <summary>
        /// Copies the texel sizes that the shadow renderer published for the light's current cull, in split order.
        /// False when it published none for this frame or for another split count. A custom BatchRendererGroup
        /// skips the splits in <paramref name="dynamicOnlySplits"/>: the shadow renderer caches their static casters.
        /// </summary>
        public static bool TryGetSplitTexelSizes(EntityId lightInstanceId, Span<float> texelSizes, out int dynamicOnlySplits)
        {
            return TryGetSplitTexelSizes(lightInstanceId, texelSizes, out dynamicOnlySplits, out _);
        }

        /// <summary>
        /// Copies the texel sizes like the overload above. <paramref name="persistentSplits"/> holds the splits that the
        /// shadow renderer keeps between frames, so a caster must not select its geometry from the camera there.
        /// </summary>
        public static bool TryGetSplitTexelSizes(EntityId lightInstanceId, Span<float> texelSizes, out int dynamicOnlySplits,
            out int persistentSplits)
        {
            return TryGetSplitTexelSizes(lightInstanceId, texelSizes, out dynamicOnlySplits, out persistentSplits, out _);
        }

        /// <summary>
        /// Copies the texel sizes like the overloads above. <paramref name="windCachedSplits"/> holds the splits where
        /// static casters with shader motion (wind) may stay cached (see <see cref="SetTexelSizes"/>).
        /// </summary>
        public static bool TryGetSplitTexelSizes(EntityId lightInstanceId, Span<float> texelSizes, out int dynamicOnlySplits,
            out int persistentSplits, out int windCachedSplits)
        {
            persistentSplits = 0;
            windCachedSplits = 0;
            if (!TryGetTexelSizes(lightInstanceId, texelSizes.Length, out float[] sizes, out dynamicOnlySplits,
                out persistentSplits, out windCachedSplits, out _)) return false;
            sizes.AsSpan(0, texelSizes.Length).CopyTo(texelSizes);
            return true;
        }

        /// <summary>
        /// Bit i marks split i as a split that draws static casters which the shadow renderer also keeps cached, for
        /// example a cached level's own split while its cache still owes static casters. Static populations select
        /// there without the camera, as in the persistent splits, so the frame shows the same static casters as the
        /// cache. Call after <see cref="SetTexelSizes(Light, ReadOnlySpan{float}, int, int, int, ReadOnlySpan{float})"/>
        /// in the same frame; it resets the value.
        /// </summary>
        public static void SetCameraFreeSplits(Light light, int splits)
        {
            if (light == null) throw new ArgumentNullException(nameof(light));
            if (Entries.TryGetValue(light.GetEntityId(), out Entry entry) && entry.Frame == Time.frameCount)
                entry.CameraFreeSplits = splits;
        }

        /// <summary>
        /// The splits of this frame's cull of the light whose static casters must not depend on the camera
        /// (<see cref="SetCameraFreeSplits"/>), or 0. A custom BatchRendererGroup selects its static casters there as
        /// in the persistent splits.
        /// </summary>
        public static int GetCameraFreeSplits(EntityId lightInstanceId)
        {
            return Entries.TryGetValue(lightInstanceId, out Entry entry) && entry.Frame == Time.frameCount
                ? entry.CameraFreeSplits
                : 0;
        }

        /// <summary>
        /// Bit i marks split i of the light's cull as a split whose instance casters the shadow renderer draws through a
        /// view cull (<see cref="SetViewCull"/>). Instancing draws nothing into these splits. Call after
        /// <see cref="SetTexelSizes(Light, ReadOnlySpan{float}, int, int, int, ReadOnlySpan{float})"/> in the same
        /// frame; it resets the value.
        /// </summary>
        public static void SetViewCullSplits(Light light, int splits)
        {
            if (light == null) throw new ArgumentNullException(nameof(light));
            if (Entries.TryGetValue(light.GetEntityId(), out Entry entry) && entry.Frame == Time.frameCount)
                entry.ViewCullSplits = splits;
        }

        /// <summary>The splits of this frame's cull of the light that a view cull draws (<see cref="SetViewCullSplits"/>).</summary>
        public static int GetViewCullSplits(EntityId lightInstanceId)
        {
            return Entries.TryGetValue(lightInstanceId, out Entry entry) && entry.Frame == Time.frameCount
                ? entry.ViewCullSplits
                : 0;
        }

        /// <summary>
        /// Describes a shadow renderer's own cull for this frame: a camera cull whose views are shadow splits of a light.
        /// Instancing culls each view on the GPU with the view's split rules and draws the visible casters into the
        /// view's batch layers, on <paramref name="layer"/>. Call before the cull. The description expires after the
        /// current frame.
        /// </summary>
        /// <param name="cullCamera">The camera of the cull (the culling view of the BatchRendererGroup callbacks).</param>
        /// <param name="light">The light whose shadows the views draw.</param>
        /// <param name="layer">The GameObject layer of the cull's culling mask and draws.</param>
        /// <param name="cameraCullingMask">The culling mask of the rendering camera. Other layers do not draw.</param>
        /// <param name="shadowRenderingLayers">The shadow rendering layers of the light. Other parts do not draw.</param>
        /// <param name="planes">The culling planes of all views (see <see cref="InstanceShadowView.PlaneOffset"/>).</param>
        /// <param name="views">The views, at most <see cref="MaximumSplits"/>.</param>
        /// <param name="droppedViews">
        /// Null, or a structured buffer of one uint. The GPU cull sets bit v when a visible list of view v was too small
        /// and dropped instances in this frame (the lists grow one readback later). The shadow renderer reads it after
        /// the cull, redraws the cached casters of these views and clears it.
        /// </param>
        /// <param name="pageMarks">
        /// Null, or the shadow page marks: per level 32 words (pages of a page row, bit = page column), with global pages
        /// of 128 x 128 texels modulo 32. The GPU cull sets the pages under the bounds of each visible instance of a view
        /// that marks pages. The shadow renderer reads and clears them.
        /// </param>
        /// <param name="pageMarkViews">
        /// With pageMarks: three Vector4 for each of <see cref="MaximumSplits"/> views: the rows that give the level tile
        /// texel x and y of a world position, then the global level texel of tile texel (0, 0) (xy), the tile size in
        /// texels (z) and the level + 1 (w), or 0 for a view that marks nothing. -(level + 1): a fill view. Its casters are
        /// dropped when no page that the static casters fill is under their bounds, and they mark nothing.
        /// </param>
        /// <param name="residentPages">
        /// With pageMarks: the pages that take casters, in the layout of the marks. The GPU cull drops an instance of a
        /// view that marks pages when no such page is under its bounds. With fill views, the pages to fill follow in the
        /// same layout (from word LOOGA_PAGE_FILL_WORD of LoogaShadowPageRects.hlsl).
        /// </param>
        /// <param name="deferred">
        /// Null: the GPU culls execute at once. Else they go to this list. The shadow renderer executes them in the frame
        /// before it draws the views (for page masks that the GPU writes in the same frame) and releases them.
        /// </param>
        /// <param name="mergePages">
        /// True when the shadow renderer draws the page writes of all views in one list for each kind of view
        /// (<see cref="MergedPageRenderingLayer"/>). The batch layers must be the view index (one-sided) and the view index
        /// + <see cref="MaximumSplits"/> (two-sided).
        /// </param>
        /// <param name="fillPageRects">
        /// Null, or with fill views: per table slot (LoogaPageSlot of LoogaShadowPageRects.hlsl) the texels that the page to fill fills, x0 | y0 &lt;&lt; 8 | x1 &lt;&lt; 16 | y1 &lt;&lt; 24 in page texels (end
        /// exclusive). The GPU cull of a fill view then drops an instance whose bounds touch none of these texels.
        /// </param>
        public static void SetViewCull(Camera cullCamera, Light light, int layer, uint cameraCullingMask,
            uint shadowRenderingLayers, ReadOnlySpan<Plane> planes, ReadOnlySpan<InstanceShadowView> views,
            GraphicsBuffer droppedViews = null, GraphicsBuffer pageMarks = null, GraphicsBuffer pageMarkViews = null,
            GraphicsBuffer residentPages = null, List<CommandBuffer> deferred = null, bool mergePages = false,
            GraphicsBuffer fillPageRects = null)
        {
            if (cullCamera == null) throw new ArgumentNullException(nameof(cullCamera));
            if (light == null) throw new ArgumentNullException(nameof(light));
            if (views.Length > MaximumSplits) throw new ArgumentOutOfRangeException(nameof(views));
            EntityId id = cullCamera.GetEntityId();
            if (!ViewCulls.TryGetValue(id, out ViewCull cull))
            {
                cull = new ViewCull();
                ViewCulls.Add(id, cull);
            }

            int planeCount = 0;
            for (int index = 0; index < views.Length; index++)
            {
                InstanceShadowView view = views[index];
                if (view.PlaneCount > MaximumViewPlanes || view.PlaneOffset < 0 ||
                    view.PlaneOffset + view.PlaneCount > planes.Length)
                    throw new ArgumentException("A view has planes outside the plane span or too many planes.", nameof(views));
                if (!float.IsFinite(view.TexelSize) || view.TexelSize <= 0)
                    throw new ArgumentException("Texel sizes must be positive and finite.", nameof(views));

                // The culling kernels read the planes of all views from one array.
                for (int plane = 0; plane < view.PlaneCount; plane++)
                {
                    Plane source = planes[view.PlaneOffset + plane];
                    cull.Planes[planeCount + plane] = new Vector4(source.normal.x, source.normal.y, source.normal.z,
                        source.distance);
                }

                view.PlaneOffset = planeCount;
                planeCount += view.PlaneCount;
                cull.Views[index] = view;
                cull.TexelSizes[index] = view.TexelSize;
                cull.WindSafeDistances[index] = float.IsFinite(view.WindSafeDistance) ?
                    Mathf.Max(view.WindSafeDistance, 0) : 0;
            }

            cull.Count = views.Length;
            cull.PlaneCount = planeCount;
            cull.Frame = Time.frameCount;
            cull.LightInstanceId = light.GetEntityId();
            cull.Layer = Mathf.Clamp(layer, 0, 31);
            cull.CameraCullingMask = cameraCullingMask;
            cull.ShadowRenderingLayers = shadowRenderingLayers;
            cull.DrawnBatchLayers = 0;
            cull.DrawnPageBatchLayers = 0;
            cull.MergedPageBatchLayers = 0;
            cull.MergesPages = mergePages;
            cull.PageWriteViews = 0;
            cull.FillViews = 0;
            for (int index = 0; index < views.Length; index++)
            {
                InstanceShadowViewFlags flags = views[index].Flags;
                bool fill = (flags & InstanceShadowViewFlags.Persistent) != 0;
                bool pages = (flags & InstanceShadowViewFlags.PageWrites) != 0;
                if (fill) cull.FillViews |= 1u << index;
                if (pages) cull.PageWriteViews |= 1u << index;
            }

            cull.LayoutPageLists();
            cull.DroppedViews = droppedViews;
            cull.PageMarks = pageMarkViews != null && residentPages != null ? pageMarks : null;
            cull.PageMarkViews = pageMarkViews;
            cull.ResidentPages = residentPages;
            cull.FillPageRects = fillPageRects;
            cull.Deferred = deferred;
        }

        /// <summary>Removes the view cull of a camera (see <see cref="SetViewCull"/>).</summary>
        public static void ClearViewCull(Camera cullCamera)
        {
            if (cullCamera != null) ViewCulls.Remove(cullCamera.GetEntityId());
        }

        /// <summary>
        /// The batch layers into which instancing drew in this frame's view cull of the camera. A shadow renderer creates
        /// the renderer lists of these layers.
        /// </summary>
        public static uint GetViewCullBatchLayers(Camera cullCamera)
        {
            return cullCamera != null && ViewCulls.TryGetValue(cullCamera.GetEntityId(), out ViewCull cull) &&
                cull.Frame == Time.frameCount
                ? cull.DrawnBatchLayers
                : 0;
        }

        /// <summary>
        /// The batch layers into which instancing drew page writes in this frame's view cull of the camera (draws with
        /// <see cref="PageWriteRenderingLayer"/>).
        /// </summary>
        public static uint GetViewCullPageBatchLayers(Camera cullCamera)
        {
            return cullCamera != null && ViewCulls.TryGetValue(cullCamera.GetEntityId(), out ViewCull cull) &&
                cull.Frame == Time.frameCount
                ? cull.DrawnPageBatchLayers
                : 0;
        }

        /// <summary>
        /// The batch layers of the views into which merged page write draws of this frame's view cull of the camera draw
        /// (<see cref="ViewCull.AddMergedPageDraw"/>).
        /// </summary>
        public static uint GetViewCullMergedPageBatchLayers(Camera cullCamera)
        {
            return cullCamera != null && ViewCulls.TryGetValue(cullCamera.GetEntityId(), out ViewCull cull) &&
                cull.Frame == Time.frameCount
                ? cull.MergedPageBatchLayers
                : 0;
        }

        // Keeps the LOD parameters of a light's shadow cull. The engine gives shadow culls the LOD parameters of the
        // rendering camera, which a view cull (a cull of another camera) does not get.
        internal static void RecordLightLod(EntityId lightInstanceId, LODParameters lod)
        {
            LightLods[lightInstanceId] = (lod, Time.frameCount);
        }

        // The LOD parameters of the light's shadow cull in this frame, or false.
        internal static bool TryGetLightLod(EntityId lightInstanceId, out LODParameters lod)
        {
            bool found = LightLods.TryGetValue(lightInstanceId, out (LODParameters Lod, int Frame) entry) &&
                entry.Frame == Time.frameCount;
            lod = found ? entry.Lod : default;
            return found;
        }

        /// <summary>The view cull of this frame for a culling view (the camera of a camera cull), or false.</summary>
        public static bool TryGetViewCull(EntityId viewInstanceId, out ViewCull cull)
        {
            return ViewCulls.TryGetValue(viewInstanceId, out cull) && cull.Frame == Time.frameCount && cull.Count > 0;
        }

        internal static bool IsIgnored(EntityId lightInstanceId)
        {
            return IgnoredLights.TryGetValue(lightInstanceId, out int frame) && frame == Time.frameCount;
        }

        // The sizes must describe exactly the view's splits, and come from this frame.
        internal static bool TryGetTexelSizes(EntityId lightInstanceId, int splitCount, out float[] texelSizes,
            out int dynamicOnlySplits, out int persistentSplits, out int windCachedSplits, out float[] windSafeDistances)
        {
            texelSizes = null;
            windSafeDistances = null;
            dynamicOnlySplits = 0;
            persistentSplits = 0;
            windCachedSplits = 0;
            if (!Entries.TryGetValue(lightInstanceId, out Entry entry) || entry.Count != splitCount ||
                entry.Frame != Time.frameCount) return false;
            texelSizes = entry.TexelSizes;
            dynamicOnlySplits = entry.DynamicOnlySplits;
            persistentSplits = entry.PersistentSplits;
            windCachedSplits = entry.WindCachedSplits;
            windSafeDistances = entry.WindSafeDistances;
            return true;
        }
    }

    /// <summary>The split rules of a view of a view cull. The flags have the meaning of the split masks.</summary>
    [Flags]
    public enum InstanceShadowViewFlags
    {
        None = 0,

        /// <summary>The shadow renderer caches the static casters of this view (a dynamic-only split).</summary>
        DynamicOnly = 1,

        /// <summary>The view fills a cache that stays between frames (a persistent split).</summary>
        Persistent = 2,

        /// <summary>Static casters with shader motion (wind) may stay cached in this view.</summary>
        WindCached = 4,

        /// <summary>Static casters select without the camera in this view (a camera-free split).</summary>
        CameraFree = 8,

        /// <summary>
        /// The shadow renderer draws the casters whose material has a LoogaShadowPages pass as page writes
        /// (<see cref="InstanceShadowSplits.PageWriteRenderingLayer"/>), and the others as shadow casters.
        /// </summary>
        PageWrites = 16
    }

    /// <summary>One view of a view cull (<see cref="InstanceShadowSplits.SetViewCull"/>), described as a shadow split.</summary>
    public struct InstanceShadowView
    {
        /// <summary>The first plane of the view in the plane span.</summary>
        public int PlaneOffset;

        /// <summary>The number of planes, at most <see cref="InstanceShadowSplits.MaximumViewPlanes"/>.</summary>
        public int PlaneCount;

        /// <summary>The shadow level (cascade) of the view, for <see cref="InstanceQualitySettings.ShadowSplits"/>.</summary>
        public int Level;

        /// <summary>The world size of one shadow texel of the view.</summary>
        public float TexelSize;

        /// <summary>The wind safe distance of the view (see InstanceShadowSplits.SetTexelSizes).</summary>
        public float WindSafeDistance;

        public InstanceShadowViewFlags Flags;

        /// <summary>The batch layer of the one-sided casters of the view.</summary>
        public int BatchLayer;

        /// <summary>The batch layer of the two-sided casters of the view (no face culling).</summary>
        public int TwoSidedBatchLayer;
    }
}
