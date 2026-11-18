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

        /// <summary>The world size of one shadow texel of the view.</summary>
        public readonly float TexelSize;

        /// <summary>The first culling plane of the view in <see cref="LoogaShadowCasterViews.Planes"/>.</summary>
        public readonly int PlaneOffset;

        /// <summary>The number of culling planes. A caster is in the view when it is on the positive side of each plane.</summary>
        public readonly int PlaneCount;

        /// <summary>
        /// Maps a world position to the level's atlas texture coordinates (xy) and stored depth (z), as receivers
        /// sample the atlas. With a reversed depth buffer, a larger depth is nearer to the light.
        /// </summary>
        public readonly Matrix4x4 WorldToShadow;

        /// <summary>The level's tile in atlas texture coordinates: minimum (xy) and maximum (zw).</summary>
        public readonly Vector4 AtlasRect;

        /// <summary>
        /// The caster bias that Looga Shadows sets as <c>_ShadowBias</c> for the view: x = depth bias, y = normal bias
        /// (both negative world lengths, as URP ApplyShadowBias).
        /// </summary>
        public readonly Vector4 CasterBias;

        internal LoogaShadowCasterView(int level, bool persistent, bool staticCasters, bool dynamicCasters,
            float texelSize, int planeOffset, int planeCount, Matrix4x4 worldToShadow, Vector4 atlasRect,
            Vector4 casterBias)
        {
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

    /// <summary>The shadow views of one camera frame. The values are valid only during the calls of that frame.</summary>
    public sealed class LoogaShadowCasterViews
    {
        // Each cached level has up to two cache rects, and each level has one atlas view.
        internal const int MaximumViews = 16;
        private static readonly int MaximumPlanes = MaximumViews * ShadowSplitData.maximumCullingPlaneCount;

        private readonly LoogaShadowCasterView[] _views = new LoogaShadowCasterView[MaximumViews];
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

        /// <summary>The culling planes of all views.</summary>
        public ReadOnlySpan<Plane> Planes => _planes.AsSpan(0, _planeCount);

        /// <summary>Gets a view.</summary>
        public LoogaShadowCasterView this[int view] => _views[view];

        internal void Reset(Camera camera, Light light, int atlasResolution, Vector2 depthBias)
        {
            Camera = camera;
            Light = light;
            AtlasResolution = atlasResolution;
            LightDirection = light != null ? -light.transform.forward.normalized : Vector3.up;
            DepthBias = depthBias;
            Count = 0;
            _planeCount = 0;
        }

        // Returns the view index, or -1 when the frame has no room for the view.
        internal int Add(int level, bool persistent, bool staticCasters, bool dynamicCasters, float texelSize,
            in ShadowSplitData split, Matrix4x4 worldToShadow, Vector4 atlasRect, Vector4 casterBias)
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
        private static int s_DrawnLight;

        static LoogaShadowCasters()
        {
            // A camera that Looga Shadows does not render must keep the engine path for every light.
            RenderPipelineManager.beginCameraRendering += (_, _) => s_DrawnLight = 0;
        }

        internal static List<ILoogaShadowCaster> Casters => s_Casters;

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
        public static bool DrawsLight(int lightInstanceId)
        {
            return lightInstanceId != 0 && s_DrawnLight == lightInstanceId;
        }

        internal static void SetDrawnLight(Light light)
        {
            s_DrawnLight = s_Casters.Count > 0 && light != null ? light.GetInstanceID() : 0;
        }
    }
}
