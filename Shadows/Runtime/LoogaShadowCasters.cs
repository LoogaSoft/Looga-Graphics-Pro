using System;
using System.Collections.Generic;
using UnityEngine;
using UnityEngine.Rendering;

namespace LoogaSoft.Shadows
{
    /// <summary>
    /// A shadow caster that selects and draws its own geometry on the GPU, for example virtual geometry clusters.
    /// Looga Shadows gives it the shadow views of the main light. These views use no engine culling splits, so the
    /// caster can fill the cache rects of every cached level in each frame.
    /// </summary>
    public interface ILoogaShadowCaster
    {
        /// <summary>
        /// Selects the casters of each view, for example with compute dispatches. Looga Shadows calls this one time
        /// for each camera frame, before it draws a view.
        /// </summary>
        void PrepareShadowViews(CommandBuffer cmd, LoogaShadowCasterViews views);

        /// <summary>
        /// Draws the casters that the caster selected for a view and pass. Looga Shadows sets the render target, the
        /// viewport, the view and projection matrices, the caster bias and the light direction. A cache view can draw
        /// in more than one piece. Looga Shadows then calls this one time for each piece.
        /// </summary>
        void DrawShadowView(RasterCommandBuffer cmd, LoogaShadowCasterViews views, int view, LoogaShadowCasterPass pass);

        /// <summary>
        /// True when the caster uses the post pass for occlusion. Looga Shadows then calls
        /// <see cref="PrepareShadowPostViews"/> after it drew the clipmap levels, and draws the level views again with
        /// <see cref="LoogaShadowCasterPass.Post"/>. Looga Shadows reads this value when it records the frame.
        /// </summary>
        bool UsesShadowPostPass { get; }

        /// <summary>
        /// Selects the casters of the post pass. The atlas holds the depth of all casters of the main pass. A caster
        /// can test the casters that its main pass held back against this depth (two-pass occlusion), and keep a
        /// depth pyramid for the main pass of the next frame. <see cref="LoogaShadowCasterView.WorldToShadow"/> maps
        /// world positions to atlas texture coordinates and stored depth.
        /// </summary>
        void PrepareShadowPostViews(CommandBuffer cmd, LoogaShadowCasterViews views, RenderTargetIdentifier atlas);
    }

    /// <summary>
    /// A registered <see cref="ILoogaShadowCaster"/> that can have no casters for a camera, for example an empty scene.
    /// Looga Shadows then draws no target only for it. A caster without this interface always counts.
    /// </summary>
    public interface ILoogaShadowCasterContent
    {
        /// <summary>True when the caster can draw casters into the main light's shadows of the camera this frame.</summary>
        bool HasShadowCasters(Camera camera);
    }

    /// <summary>
    /// A GPU-driven caster that draws into the shadow pages of the main light (virtual shadow pages, paged levels)
    /// directly. Register it with <see cref="LoogaShadowCasters.Register"/> as an <see cref="ILoogaShadowCaster"/> that
    /// also implements this interface. In a frame with <see cref="LoogaShadowCasterViews.PageWrites"/>, the caster draws
    /// its static casters of the paged levels only through <see cref="DrawShadowPages"/>, and nothing into the fill
    /// views (persistent views) or level views of those levels. It selects its casters for the fill views in
    /// <see cref="ILoogaShadowCaster.PrepareShadowViews"/> as before.
    /// In a frame with <see cref="LoogaShadowCasterViews.DynamicPageMarks"/>, the dynamic casters of the level views go into
    /// the pages too: the caster marks the pages under them while it selects them, and Looga Shadows calls
    /// <see cref="DrawShadowPages"/> a second time with <see cref="LoogaShadowPageTarget.Dynamic"/>.
    /// </summary>
    public interface ILoogaShadowPageCaster
    {
        /// <summary>
        /// Draws the caster's static casters into this frame's static pages: per paged level, the pages that Looga
        /// Shadows refilled this frame (pages that are new in the window and pages under changed casters). Looga Shadows
        /// calls this only in frames with <see cref="LoogaShadowCasterViews.PageWrites"/>, after the page copies and
        /// before the merge of the dynamic casters, so the dynamic pages take the result too. Looga Shadows binds the
        /// page write state of LoogaShadowPageWrite.hlsl as for the scene page writes: the pool as random write target
        /// 1, the lookup of this frame's static pages, the view projection, caster bias and window of each level, the
        /// hardware depth bias to add, a render target and viewport of one level tile, and no hardware depth bias. A
        /// draw sets <c>_LoogaPageWriteLevel</c> to the level of its casters and <c>_LoogaPageWriteLevelBits</c> to 0.
        /// A pass that writes with <c>LoogaShadowPageWrite</c> then gives the raster of the scene casters' page writes.
        /// </summary>
        void DrawShadowPages(CommandBuffer cmd, LoogaShadowPageTarget target);
    }

    /// <summary>
    /// This frame's shadow pages of the main light for <see cref="ILoogaShadowPageCaster"/>: the physical page pool,
    /// the page table and, per paged level, the static pages to draw. The values are valid only during the call.
    /// </summary>
    public sealed class LoogaShadowPageTarget
    {
        /// <summary>Texels of a page side.</summary>
        public const int PageTexels = LoogaShadowPageStatistics.PageTexels;

        /// <summary>
        /// Texels of a physical page side in the pool: the page and one apron column and row, which Looga Shadows
        /// fills after the merge. A caster writes only the page texels.
        /// </summary>
        public const int PageStride = PageTexels + 1;

        private readonly int[] _firstPage = new int[LoogaShadowPageStatistics.LevelCount];
        private readonly int[] _pageCount = new int[LoogaShadowPageStatistics.LevelCount];
        private readonly int[] _views = new int[LoogaShadowPageStatistics.LevelCount];

        /// <summary>The shadow views of the frame. <see cref="View"/> gives the view of each paged level.</summary>
        public LoogaShadowCasterViews Views { get; private set; }

        /// <summary>
        /// False: the static casters of the fill views, into the static pages to fill. True: the dynamic casters of the level
        /// views, into the dynamic pages of the frame (after the merges, which made them from the marked pages).
        /// </summary>
        public bool Dynamic { get; private set; }

        /// <summary>
        /// The pool texel of the first texel of each page that takes this draw (x | y &lt;&lt; 16), or 0xFFFFFFFF, per table slot
        /// (LoogaPageSlot of LoogaShadowPageRects.hlsl). For compute shaders that write into <see cref="Pool"/>.
        /// </summary>
        public GraphicsBuffer WriteLookup { get; private set; }

        /// <summary>
        /// The physical page pool (R32_UInt): the stored depth of each texel as the bits of a positive float, so
        /// <c>InterlockedMax</c> keeps the nearer caster with a reversed depth buffer.
        /// </summary>
        public RenderTexture Pool { get; private set; }

        /// <summary>Physical pages in one pool row.</summary>
        public int PoolPagesPerRow { get; private set; }

        /// <summary>
        /// The page table: per level 32 x 32 entries in toroidal order (LoogaEncodePageEntry in LoogaShadowPages.hlsl).
        /// </summary>
        public GraphicsBuffer PageTable { get; private set; }

        /// <summary>
        /// The pages to draw, four 32-bit values each: x, y = the level tile texel of the page's first texel (signed:
        /// a window border page starts outside the tile), z = the level, w = the physical page (see
        /// <see cref="PoolOrigin"/>). Draw only texels inside the level tile.
        /// </summary>
        public GraphicsBuffer Pages { get; private set; }

        /// <summary>
        /// Null, or the counters of a GPU-owned page table (stage D2 step 4). The GPU then decides the pages: the first
        /// entry of a level in <see cref="Pages"/> is at word 80 + level, and the page count at word 48 + level.
        /// <see cref="FirstPage"/> and <see cref="PageCount"/> are 0.
        /// </summary>
        public GraphicsBuffer GpuCounters { get; private set; }

        /// <summary>The number of clipmap levels.</summary>
        public int LevelCount { get; private set; }

        /// <summary>The first entry of a level's pages in <see cref="Pages"/>.</summary>
        public int FirstPage(int level) => _firstPage[level];

        /// <summary>The number of a level's pages to draw this frame (0 for a level without pages).</summary>
        public int PageCount(int level) => _pageCount[level];

        /// <summary>The index of a level's view in <see cref="Views"/>, or -1.</summary>
        public int View(int level) => _views[level];

        /// <summary>The pool texel of a physical page's first texel.</summary>
        public static Vector2Int PoolOrigin(int physicalPage, int poolPagesPerRow)
        {
            return new Vector2Int(physicalPage % poolPagesPerRow, physicalPage / poolPagesPerRow) * PageStride;
        }

        internal void Set(LoogaShadowCasterViews views, RenderTexture pool, int poolPagesPerRow, GraphicsBuffer pageTable,
            GraphicsBuffer pages, int levelCount, int[] firstPage, int[] pageCount, int[] levelViews,
            GraphicsBuffer gpuCounters, bool dynamic, GraphicsBuffer writeLookup)
        {
            Dynamic = dynamic;
            WriteLookup = writeLookup;
            GpuCounters = gpuCounters;
            Views = views;
            Pool = pool;
            PoolPagesPerRow = poolPagesPerRow;
            PageTable = pageTable;
            Pages = pages;
            LevelCount = levelCount;
            for (int level = 0; level < _firstPage.Length; level++)
            {
                bool valid = level < levelCount;
                _firstPage[level] = valid ? firstPage[level] : 0;
                _pageCount[level] = valid ? pageCount[level] : 0;
                _views[level] = valid && levelViews != null ? levelViews[level] : -1;
            }
        }
    }

    /// <summary>The pass of a caster draw.</summary>
    public enum LoogaShadowCasterPass
    {
        /// <summary>The casters of <see cref="ILoogaShadowCaster.PrepareShadowViews"/>.</summary>
        Main,

        /// <summary>The casters of <see cref="ILoogaShadowCaster.PrepareShadowPostViews"/>. Only level views have them.</summary>
        Post
    }

    /// <summary>One shadow view of the main light for GPU-driven casters.</summary>
    public readonly struct LoogaShadowCasterView
    {
        /// <summary>The clipmap level. Level 0 has the smallest texels.</summary>
        public readonly int Level;

        /// <summary>
        /// True for a rect of a level cache. Looga Shadows keeps it between frames, so the caster must not select
        /// its geometry from the camera. Use <see cref="TexelSize"/> for the level of detail.
        /// </summary>
        public readonly bool Persistent;

        /// <summary>True when the view takes static casters. A cached level gets its static casters from its cache.</summary>
        public readonly bool StaticCasters;

        /// <summary>True when the view takes dynamic casters.</summary>
        public readonly bool DynamicCasters;

        /// <summary>
        /// True when the level may cache casters that move (wind): finer levels serve every receiver within the wind
        /// distance, so the frozen motion of the cache does not show. In a cached level without it, a moving caster must
        /// not draw into the static casters of the level: it draws in the level's dynamic view each frame.
        /// </summary>
        public readonly bool WindCached;

        /// <summary>
        /// True for the coarsest levels, which keep their whole window whether or not a screen pixel reads a page (the
        /// coarse pages of Unreal virtual shadow maps). A caster may leave its small instances out of them.
        /// </summary>
        public readonly bool Coarse;

        /// <summary>The world size of one shadow texel of the view.</summary>
        public readonly float TexelSize;

        /// <summary>The first culling plane of the view in <see cref="LoogaShadowCasterViews.Planes"/>.</summary>
        public readonly int PlaneOffset;

        /// <summary>The number of culling planes. A caster is in the view when it is on the positive side of each plane.</summary>
        public readonly int PlaneCount;

        /// <summary>
        /// Maps a world position to the texture coordinates (xy) of the view's draw target, in atlas units, and the
        /// stored depth (z). With a reversed depth buffer, a larger depth is nearer to the light. The draw target is the
        /// atlas, or, in a frame with all levels paged, a scratch target of one tile at the atlas origin.
        /// </summary>
        public readonly Matrix4x4 WorldToShadow;

        /// <summary>
        /// The level's tile in the draw target's texture coordinates (atlas units, see <see cref="WorldToShadow"/>):
        /// minimum (xy) and maximum (zw).
        /// </summary>
        public readonly Vector4 AtlasRect;

        /// <summary>
        /// The caster bias that Looga Shadows sets as <c>_ShadowBias</c> for the view: x = depth bias, y = normal bias
        /// (both negative world lengths, as URP ApplyShadowBias).
        /// </summary>
        public readonly Vector4 CasterBias;

        internal LoogaShadowCasterView(int level, bool persistent, bool staticCasters, bool dynamicCasters,
            bool windCached, bool coarse, float texelSize, int planeOffset, int planeCount, Matrix4x4 worldToShadow,
            Vector4 atlasRect, Vector4 casterBias)
        {
            WindCached = windCached;
            Coarse = coarse;
            CasterBias = casterBias;
            Level = level;
            Persistent = persistent;
            StaticCasters = staticCasters;
            DynamicCasters = dynamicCasters;
            TexelSize = texelSize;
            PlaneOffset = planeOffset;
            PlaneCount = planeCount;
            WorldToShadow = worldToShadow;
            AtlasRect = atlasRect;
        }
    }

    /// <summary>
    /// The pages to fill of a fill view with a GPU-owned page table (<see cref="LoogaShadowCasterViews.PageMasks"/>). A
    /// static caster must draw into the view only when its texel box touches a page to fill. The page of a world
    /// position: tile texel x = dot(RowX.xyz, position) + RowX.w (y with RowY), window page = floor(texel / PageTexels),
    /// global page = FirstPage + window page. The window has WindowPages pages on each axis. The bits of the pages to fill
    /// are in PageMasks from word Word (LoogaPageWord of LoogaShadowPageRects.hlsl with level 0). A page to fill can fill only
    /// a rect of its texels: <see cref="LoogaShadowCasterViews.PageRects"/> at the table slot of the page (LoogaPageSlot) holds x0 | y0 &lt;&lt; 8 | x1 &lt;&lt; 16 | y1 &lt;&lt; 24 (page texels, end exclusive).
    /// </summary>
    /// <remarks>A level view has the pages that take dynamic casters in place of the pages to fill (WholePages).</remarks>
    public readonly struct LoogaShadowPageMask
    {
        /// <summary>The texels on each axis of one page.</summary>
        public const int PageTexels = LoogaShadowPageStatistics.PageTexels;

        /// <summary>The level of the pages.</summary>
        public readonly int Level;

        /// <summary>The first word of the level's pages to fill in <see cref="LoogaShadowCasterViews.PageMasks"/>.</summary>
        public readonly int Word;

        /// <summary>The global page of the first window page.</summary>
        public readonly Vector2Int FirstPage;

        /// <summary>The window pages on each axis (at most 64).</summary>
        public readonly int WindowPages;

        /// <summary>
        /// True: a caster matters on each texel of a page, and the page rects do not count. False: only on the texels that the
        /// page fills (<see cref="LoogaShadowCasterViews.PageRects"/>).
        /// </summary>
        public readonly bool WholePages;

        /// <summary>World position to tile texel x (dot with xyz, plus w).</summary>
        public readonly Vector4 RowX;

        /// <summary>World position to tile texel y (dot with xyz, plus w).</summary>
        public readonly Vector4 RowY;

        /// <summary>World position to the stored depth of the pages (dot with xyz, plus w).</summary>
        public readonly Vector4 RowZ;

        /// <summary>
        /// The page table frame of the pages to fill. <see cref="LoogaShadowRendererFeature.RefillPages"/> uses it to fill
        /// the same pages again.
        /// </summary>
        public readonly int Frame;

        // The GPU-owned page table of the pages.
        internal readonly LoogaShadowGpuPages Table;

        internal LoogaShadowPageMask(int level, int word, Vector2Int firstPage, int windowPages, Vector4 rowX,
            Vector4 rowY, Vector4 rowZ, LoogaShadowGpuPages table, bool wholePages)
        {
            RowZ = rowZ;
            WholePages = wholePages;
            Level = level;
            Word = word;
            FirstPage = firstPage;
            WindowPages = windowPages;
            RowX = rowX;
            RowY = rowY;
            Table = table;
            Frame = table != null ? table.Frame : -1;
        }
    }

    /// <summary>The shadow views of one camera frame. The values are valid only during the calls of that frame.</summary>
    public sealed class LoogaShadowCasterViews
    {
        // Each cached level has up to two cache rects, and each level has one atlas view.
        internal const int MaximumViews = 16;
        private static readonly int MaximumPlanes = MaximumViews * ShadowSplitData.maximumCullingPlaneCount;

        private readonly LoogaShadowCasterView[] _views = new LoogaShadowCasterView[MaximumViews];
        private readonly LoogaShadowPageMask[] _pageMasks = new LoogaShadowPageMask[MaximumViews];
        private readonly bool[] _hasPageMask = new bool[MaximumViews];
        private readonly Plane[] _planes = new Plane[MaximumPlanes];
        private int _planeCount;

        /// <summary>The camera that the shadows are for.</summary>
        public Camera Camera { get; private set; }

        /// <summary>The main light.</summary>
        public Light Light { get; private set; }

        /// <summary>The number of views.</summary>
        public int Count { get; private set; }

        /// <summary>The width and height of the shadow atlas in texels.</summary>
        public int AtlasResolution { get; private set; }

        /// <summary>The world direction from the scene toward the main light (<c>_LightDirection</c>).</summary>
        public Vector3 LightDirection { get; private set; }

        /// <summary>
        /// The hardware depth bias of the caster draws: x = constant bias, y = slope-scaled bias, as
        /// <c>SetGlobalDepthBias</c>. A software raster must add the same bias to match the hardware raster.
        /// </summary>
        public Vector2 DepthBias { get; private set; }

        /// <summary>
        /// True when the paged levels of this frame take the static casters of each <see cref="ILoogaShadowPageCaster"/>
        /// from <see cref="ILoogaShadowPageCaster.DrawShadowPages"/> (a frame with all levels paged that is not a page
        /// check). Such a caster then draws nothing into the views of those levels.
        /// </summary>
        public bool PageWrites { get; private set; }

        /// <summary>
        /// The page masks of a GPU-owned page table (structured buffer of uint), or null. Only views with
        /// <see cref="TryGetPageMask"/> use them.
        /// </summary>
        public GraphicsBuffer PageMasks { get; private set; }

        /// <summary>
        /// The texel rect that each page to fill fills (structured buffer of uint, see <see cref="LoogaShadowPageMask"/>),
        /// or null when <see cref="PageMasks"/> is null.
        /// </summary>
        public GraphicsBuffer PageRects { get; private set; }

        /// <summary>
        /// Per table slot (LoogaPageSlot of LoogaShadowPageRects.hlsl): the physical page + 1 whose static depth is complete in
        /// this frame, or 0 (structured buffer of uint). With <see cref="PageBounds"/>, a caster skips its dynamic casters that
        /// change no texel, because static casters nearer to the light cover them. Null when <see cref="PageMasks"/> is null.
        /// </summary>
        public GraphicsBuffer PageOccluders { get; private set; }

        /// <summary>
        /// The farthest static depth of the tiles of each physical page (structured buffer of float, LoogaPageBoundIndex of
        /// LoogaShadowPageRects.hlsl).
        /// </summary>
        public GraphicsBuffer PageBounds { get; private set; }

        /// <summary>
        /// Null, or the marks for the pages under the dynamic casters of an <see cref="ILoogaShadowPageCaster"/> (structured
        /// buffer of uint, LoogaPageWord of LoogaShadowPageRects.hlsl). The caster sets the bit of each page that a selected
        /// caster of a level view can touch, of the pages in the view's page mask. Those pages get dynamic pages, and the
        /// caster draws into them when <see cref="LoogaShadowPageTarget.Dynamic"/> is true, not into the level views.
        /// </summary>
        public GraphicsBuffer DynamicPageMarks { get; internal set; }

        /// <summary>
        /// Gets the pages to fill of a fill view. False when the view has no page mask: the caster then draws every
        /// caster inside the view's planes.
        /// </summary>
        public bool TryGetPageMask(int view, out LoogaShadowPageMask mask)
        {
            bool valid = view >= 0 && view < Count && _hasPageMask[view] && PageMasks != null && PageRects != null;
            mask = valid ? _pageMasks[view] : default;
            return valid;
        }

        /// <summary>The culling planes of all views.</summary>
        public ReadOnlySpan<Plane> Planes => _planes.AsSpan(0, _planeCount);

        /// <summary>Gets a view.</summary>
        public LoogaShadowCasterView this[int view] => _views[view];

        /// <summary>
        /// The camera distance in meters within which the shadows of casters with shader motion (wind) follow the motion
        /// (<see cref="LoogaShadowRendererFeature.WindCasterCacheDistance"/>). Farther, a moving caster may stay in a cache
        /// with frozen motion, as Unreal's material position invalidation range of virtual shadow maps.
        /// </summary>
        public float WindCacheDistance { get; private set; }

        internal void Reset(Camera camera, Light light, int atlasResolution, Vector2 depthBias, bool pageWrites,
            float windCacheDistance)
        {
            WindCacheDistance = windCacheDistance;
            Camera = camera;
            Light = light;
            AtlasResolution = atlasResolution;
            LightDirection = light != null ? -light.transform.forward.normalized : Vector3.up;
            DepthBias = depthBias;
            PageWrites = pageWrites;
            PageMasks = null;
            DynamicPageMarks = null;
            PageRects = null;
            PageOccluders = null;
            PageBounds = null;
            Array.Clear(_hasPageMask, 0, _hasPageMask.Length);
            Count = 0;
            _planeCount = 0;
        }

        // The pages to fill of a fill view (a GPU-owned page table).
        internal void SetPageMask(int view, GraphicsBuffer masks, GraphicsBuffer rects, GraphicsBuffer occluders,
            GraphicsBuffer bounds, in LoogaShadowPageMask mask)
        {
            if (view < 0 || view >= Count || masks == null || rects == null)
                return;

            PageMasks = masks;
            PageRects = rects;
            PageOccluders = occluders;
            PageBounds = bounds;
            _pageMasks[view] = mask;
            _hasPageMask[view] = true;
        }

        // Returns the view index, or -1 when the frame has no room for the view.
        internal int Add(int level, bool persistent, bool staticCasters, bool dynamicCasters, bool windCached,
            bool coarse, float texelSize, in ShadowSplitData split, Matrix4x4 worldToShadow, Vector4 atlasRect,
            Vector4 casterBias)
        {
            int planeCount = split.cullingPlaneCount;
            if (Count >= MaximumViews || _planeCount + planeCount > _planes.Length)
                return -1;

            for (int plane = 0; plane < planeCount; plane++)
                _planes[_planeCount + plane] = split.GetCullingPlane(plane);

            _views[Count] = new LoogaShadowCasterView(
                level,
                persistent,
                staticCasters,
                dynamicCasters,
                windCached,
                coarse,
                texelSize,
                _planeCount,
                planeCount,
                worldToShadow,
                atlasRect,
                casterBias);
            _planeCount += planeCount;
            return Count++;
        }
    }

    /// <summary>
    /// The registry of GPU-driven shadow casters. Looga Shadows draws the registered casters into the main light's
    /// clipmap levels and level caches. A registered caster must not draw the main light in its culling callbacks while
    /// <see cref="DrawsLight"/> is true. Other lights still use the culling callbacks.
    /// </summary>
    public static class LoogaShadowCasters
    {
        private static readonly List<ILoogaShadowCaster> s_Casters = new();
        private static EntityId s_DrawnLight;

        static LoogaShadowCasters()
        {
            // A camera that Looga Shadows does not render must keep the engine path for every light.
            RenderPipelineManager.beginCameraRendering += (_, _) => s_DrawnLight = EntityId.None;
        }

        internal static List<ILoogaShadowCaster> Casters => s_Casters;

        /// <summary>
        /// Experimental: the GPU caster scene that Looga Shadows draws for the main light. Its casters go into the
        /// caches of the cached levels (so they stay cached until they change) and into the uncached levels each frame.
        /// The owner keeps the scene and disposes it. Null (default): Looga Shadows draws no caster scene.
        /// The scene's casters must not also cast through the engine for the main light.
        /// </summary>
        public static LoogaShadowCasterScene Scene { get; set; }

        /// <summary>Adds a caster. Looga Shadows draws it from the next camera frame.</summary>
        public static void Register(ILoogaShadowCaster caster)
        {
            if (caster == null) throw new ArgumentNullException(nameof(caster));
            if (!s_Casters.Contains(caster))
                s_Casters.Add(caster);
        }

        /// <summary>Removes a caster.</summary>
        public static void Unregister(ILoogaShadowCaster caster)
        {
            s_Casters.Remove(caster);
        }

        /// <summary>
        /// True while Looga Shadows draws the registered casters into the shadows of the light for the current camera.
        /// A registered caster then returns no draws for that light in its culling callbacks.
        /// </summary>
        public static bool DrawsLight(EntityId lightInstanceId)
        {
            return lightInstanceId != EntityId.None && s_DrawnLight == lightInstanceId;
        }

        /// <summary>
        /// True when a registered caster can have casters for the camera. pageCasters: true counts only the page casters
        /// (<see cref="ILoogaShadowPageCaster"/>), false only the other casters, null all casters.
        /// </summary>
        internal static bool HasContent(Camera camera, bool? pageCasters = null)
        {
            foreach (ILoogaShadowCaster caster in s_Casters)
            {
                if (pageCasters.HasValue && (caster is ILoogaShadowPageCaster) != pageCasters.Value)
                    continue;

                if (caster is not ILoogaShadowCasterContent content || content.HasShadowCasters(camera))
                    return true;
            }

            return false;
        }

        internal static void SetDrawnLight(Light light)
        {
            s_DrawnLight = s_Casters.Count > 0 && light != null ? light.GetEntityId() : EntityId.None;
        }
    }
}
