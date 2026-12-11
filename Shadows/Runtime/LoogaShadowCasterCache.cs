using System;
using System.Collections.Generic;
using UnityEngine;
using UnityEngine.Rendering;
using UnityEngine.SceneManagement;

namespace LoogaSoft.Shadows
{
    internal enum LoogaCachedLevelMode
    {
        // Drawn like any level. The level's parameters changed this frame, so a cache filled now would
        // likely be discarded next frame, for example while the light rotates.
        Uncached,
        // The cache is redrawn whole.
        Refill,
        // Only the exposed rects are drawn into the cache: strips that the level scrolled into by whole texels, and
        // a rect around the static casters that changed.
        Scroll,
        // The cache is current.
        Reuse
    }

    /// <summary>
    /// Keeps the static shadow casters of the coarse clipmap levels between frames, per camera. A cached level
    /// stores its casters toroidally at the level's resolution: level texel p lives at cache texel
    /// (origin + p) mod resolution, where origin is the light-space texel index of the level's first texel.
    /// Scrolling therefore moves no texels; only the newly exposed strips are drawn. Each frame the cache is
    /// unwrapped into the level's atlas tile and the level's other casters are drawn over it.
    /// Static casters are renderers marked Static Shadow Caster and static Looga Instancing renderers. Static
    /// casters that change without a notification stay as cached until <see cref="Invalidate"/>. A change with
    /// known world bounds (<see cref="LoogaSoft.Instancing.InstanceShadowSplits.NotifyStaticCastersChanged(Bounds)"/>)
    /// redraws only the level texels that the bounds cover.
    /// GPU-driven casters (<see cref="LoogaShadowCasters"/>) draw every exposed rect. Engine casters need a culling
    /// split for each rect, and the light has few splits. A rect without a split stays owed (Debt) until a later frame.
    /// </summary>
    internal sealed class LoogaShadowCasterCache : IDisposable
    {
        // Rects drawn into a cache in one frame: a scroll uses up to 2 (and a changed rect, else a refill); a paged level
        // draws the fill rects of its page table (LoogaShadowPageTable.GetFillRects).
        internal const int MaximumExposedRects = 4;
        // The changed caster regions of one frame that a level keeps apart (TryGetChangedRect). More regions merge into
        // the one changed rect.
        internal const int MaximumChangedRects = 64;
        private const int MaximumScrollRects = 2;

        // Rects whose engine casters a level still owes its cache. More rects merge into one bounding rect.
        internal const int MaximumDebtRects = 4;

        // A level keeps the light-space depth of its centre while the ideal depth stays within this share of
        // the depth range, because a new depth changes every cached depth value.
        private const float LightDepthTolerance = 0.1f;

        internal readonly struct Key : IEquatable<Key>
        {
            private readonly int _light;
            private readonly Quaternion _rotation;
            private readonly float _radius;
            private readonly int _resolution;
            private readonly float _depthRange;
            private readonly float _lightDepth;
            private readonly Vector4 _casterBias;
            // Which static casters with shader motion (wind) the cache holds: the number of freeze distances that the
            // level is safe for (InstanceShadowSplits.GetWindCacheClass).
            private readonly int _windClass;
            // The caster filters of the engine shadow pass: the camera's culling mask and the light's shadow layers.
            private readonly uint _cullingMask;
            private readonly uint _renderingLayers;

            internal Key(int light, Quaternion rotation, float radius, int resolution, float depthRange,
                float lightDepth, Vector4 casterBias, int windClass, uint cullingMask, uint renderingLayers)
            {
                _cullingMask = cullingMask;
                _renderingLayers = renderingLayers;
                _light = light;
                _rotation = rotation;
                _radius = radius;
                _resolution = resolution;
                _depthRange = depthRange;
                _lightDepth = lightDepth;
                _casterBias = casterBias;
                _windClass = windClass;
            }

            // Exact comparisons: any change moves cached depths or texels.
            public bool Equals(Key other)
            {
                return _light == other._light && _rotation.Equals(other._rotation) && _radius == other._radius &&
                    _resolution == other._resolution && _depthRange == other._depthRange &&
                    _lightDepth == other._lightDepth && _casterBias == other._casterBias &&
                    _windClass == other._windClass && _cullingMask == other._cullingMask &&
                    _renderingLayers == other._renderingLayers;
            }

            public override bool Equals(object obj) => obj is Key other && Equals(other);
            public override int GetHashCode() => HashCode.Combine(_light, _rotation, _radius, _resolution, _lightDepth);
        }

        internal sealed class Level
        {
            public RTHandle Texture;

            // What the texture holds, as committed by the last recorded frame.
            public bool Valid;
            public Vector2Int Origin;
            public long Revision;
            public long RegionRevision;
            public bool HasKey;
            public Key Key;
            public float LightDepth;
            public Quaternion Rotation;

            // Engine casters are the casters that the engine culls with splits. The light has few splits, so an
            // exposed rect can get its GPU casters but not its engine casters. The cache then owes the engine
            // casters of that rect. The rects are in light-space texels, so they do not move when the level scrolls.
            public int DebtCount;
            public readonly RectInt[] Debt = new RectInt[MaximumDebtRects];

            // This frame's plan.
            public LoogaCachedLevelMode Mode;
            public Vector2Int PlannedOrigin;
            public long PlannedRevision;
            public long PlannedRegionRevision;
            public Vector2Int WrapOffset;
            public int ExposedCount;
            public readonly RectInt[] Exposed = new RectInt[MaximumExposedRects];
            // The level texels of each changed caster region of this frame's plan; -1 = too many regions (use the one
            // changed rect).
            public int ChangedCount;
            public readonly RectInt[] Changed = new RectInt[MaximumChangedRects];
            public int PlannedDebtCount;
            public readonly RectInt[] PlannedDebt = new RectInt[MaximumDebtRects];
        }

        private sealed class CameraState
        {
            public readonly Level[] Levels;

            public CameraState(int levelCount)
            {
                Levels = new Level[levelCount];
                for (int level = 0; level < levelCount; level++)
                    Levels[level] = new Level();
            }
        }

        private static long s_Revision;
        // The revision of each level (InvalidateLevel): one level redraws without the others.
        private static readonly long[] s_LevelRevisions = new long[LoogaShadowPageStatistics.LevelCount];
        private readonly Dictionary<Camera, CameraState> _cameras = new();
        private readonly List<Camera> _destroyedCameras = new();
        private readonly int _levelCount;

        static LoogaShadowCasterCache()
        {
            SceneManager.sceneLoaded += (_, _) => Invalidate();
            SceneManager.sceneUnloaded += _ => Invalidate();
#if UNITY_EDITOR
            // Edits move, add or remove static casters without any runtime notification.
            UnityEditor.ObjectChangeEvents.changesPublished += OnChangesPublished;
            UnityEditor.EditorApplication.playModeStateChanged += _ => Invalidate();
#endif
        }

        internal LoogaShadowCasterCache(int levelCount)
        {
            _levelCount = levelCount;
        }

        /// <summary>Redraw every cached level, for example after static casters changed.</summary>
        internal static void Invalidate()
        {
            s_Revision++;
        }

        /// <summary>
        /// Redraw one cached level of every camera, for example after a GPU-driven caster could not draw all its
        /// casters into the level's fill. The other levels keep their casters.
        /// </summary>
        internal static void InvalidateLevel(int level)
        {
            if (level >= 0 && level < s_LevelRevisions.Length)
                s_LevelRevisions[level]++;
        }

        private static long CurrentRevision =>
            unchecked(s_Revision * 1000003L + LoogaSoft.Instancing.InstanceShadowSplits.StaticCasterRevision);

        private static long LevelRevision(int level) =>
            unchecked(CurrentRevision * 31L + (level < s_LevelRevisions.Length ? s_LevelRevisions[level] : 0L));

#if UNITY_EDITOR
        // The last bounds of each static caster that an edit changed, so a moved caster also redraws where it was.
        private static readonly Dictionary<Renderer, Bounds> s_CasterBounds = new();
        private static readonly List<Renderer> s_Renderers = new();

        // Scene-dirty, asset and order events change no caster. Property, creation and parent events redraw the
        // bounds of the static casters on the changed objects. Other events, and moved casters with unknown old
        // bounds, redraw every level.
        private static void OnChangesPublished(ref UnityEditor.ObjectChangeEventStream stream)
        {
            for (int index = 0; index < stream.length; index++)
            {
                bool known;
                switch (stream.GetEventType(index))
                {
                    case UnityEditor.ObjectChangeKind.ChangeScene:
                    case UnityEditor.ObjectChangeKind.CreateAssetObject:
                    case UnityEditor.ObjectChangeKind.DestroyAssetObject:
                    case UnityEditor.ObjectChangeKind.ChangeAssetObjectProperties:
                    case UnityEditor.ObjectChangeKind.ChangeChildrenOrder:
                    case UnityEditor.ObjectChangeKind.ChangeRootOrder:
                        known = true;
                        break;
                    case UnityEditor.ObjectChangeKind.ChangeGameObjectOrComponentProperties:
                        stream.GetChangeGameObjectOrComponentPropertiesEvent(index, out var change);
                        known = InvalidateCasters(UnityEditor.EditorUtility.EntityIdToObject(change.instanceId), false);
                        break;
                    case UnityEditor.ObjectChangeKind.CreateGameObjectHierarchy:
                        stream.GetCreateGameObjectHierarchyEvent(index, out var created);
                        known = InvalidateCasters(
                            UnityEditor.EditorUtility.EntityIdToObject(created.instanceId), false);
                        break;
                    case UnityEditor.ObjectChangeKind.ChangeGameObjectParent:
                        stream.GetChangeGameObjectParentEvent(index, out var parent);
                        known = InvalidateCasters(UnityEditor.EditorUtility.EntityIdToObject(parent.instanceId), true);
                        break;
                    default:
                        // Destroyed objects and structure changes: the removed casters are unknown.
                        known = false;
                        break;
                }

                if (known)
                    continue;

                ForgetDestroyedCasters();
                Invalidate();
                return;
            }
        }

        // Redraws the bounds of the static casters that a change of the object can affect. False when the change
        // can move a caster or stop its draw, and the caster's old bounds are unknown.
        private static bool InvalidateCasters(UnityEngine.Object changed, bool moved)
        {
            // An edit can stop a renderer casting, so an edited renderer redraws its bounds even if it casts no more.
            if (changed is Renderer edited)
                return InvalidateCaster(edited, false);

            GameObject owner = changed is Component component ? component.gameObject : changed as GameObject;
            if (!owner)
                return true;

            // Other components do not change the renderers. A transform or mesh change moves them.
            moved |= changed is Transform || changed is MeshFilter;
            if (!moved && changed is not GameObject && changed is not LODGroup)
                return true;

            owner.GetComponentsInChildren(true, s_Renderers);
            bool known = true;
            foreach (Renderer renderer in s_Renderers)
            {
                if (IsStaticCaster(renderer) || s_CasterBounds.ContainsKey(renderer))
                    known &= InvalidateCaster(renderer, moved);
            }

            s_Renderers.Clear();
            return known;
        }

        private static bool InvalidateCaster(Renderer renderer, bool moved)
        {
            bool known = s_CasterBounds.Remove(renderer, out Bounds old);
            bool drawn = renderer.enabled && renderer.gameObject.activeInHierarchy;
            Bounds bounds = drawn ? renderer.bounds : old;
            if (drawn && IsStaticCaster(renderer))
                s_CasterBounds[renderer] = bounds;

            // A moved or hidden caster was drawn somewhere unknown.
            if (!known && (moved || !drawn))
                return false;

            if (known)
                bounds.Encapsulate(old);

            LoogaSoft.Instancing.InstanceShadowSplits.NotifyStaticCastersChanged(bounds);
            return true;
        }

        private static bool IsStaticCaster(Renderer renderer)
        {
            return renderer.staticShadowCaster && renderer.shadowCastingMode != ShadowCastingMode.Off;
        }

        private static void ForgetDestroyedCasters()
        {
            foreach (Renderer renderer in s_CasterBounds.Keys)
            {
                if (!renderer)
                    s_Renderers.Add(renderer);
            }

            foreach (Renderer renderer in s_Renderers)
                s_CasterBounds.Remove(renderer);
            s_Renderers.Clear();
        }
#endif

        // The light-space depth for a cached level's centre: the previous one while it stays close to the
        // ideal one and the light is unchanged.
        internal float HoldLightDepth(Camera camera, int level, Quaternion rotation, float idealDepth, float depthRange)
        {
            if (!_cameras.TryGetValue(camera, out CameraState state))
                return idealDepth;

            Level entry = state.Levels[level];
            if (!entry.HasKey || !entry.Rotation.Equals(rotation) ||
                Mathf.Abs(idealDepth - entry.LightDepth) > depthRange * LightDepthTolerance)
            {
                return idealDepth;
            }

            return entry.LightDepth;
        }

        // Chooses how a cached level is drawn this frame. Origin is the light-space texel index of the level's
        // first texel. Padding is the largest offset of a drawn caster from its renderer bounds, in metres.
        // receiverDistance: the camera distance within which no receiver reads the level (0 = none).
        internal LoogaCachedLevelMode Plan(Camera camera, int level, Key key, Quaternion rotation, float lightDepth,
            Vector2Int origin, int resolution, float texelSize, float padding, float receiverDistance)
        {
            CameraState state = GetState(camera);
            Level entry = state.Levels[level];
            entry.ExposedCount = 0;
            entry.PlannedDebtCount = 0;
            entry.PlannedOrigin = origin;
            entry.PlannedRevision = LevelRevision(level);
            entry.PlannedRegionRevision = LoogaSoft.Instancing.InstanceShadowSplits.StaticCasterRegionRevision;
            entry.WrapOffset = new Vector2Int(Modulo(origin.x, resolution), Modulo(origin.y, resolution));

            if (!entry.HasKey || !entry.Key.Equals(key))
            {
                entry.HasKey = true;
                entry.Key = key;
                entry.Rotation = rotation;
                entry.LightDepth = lightDepth;
                entry.Valid = false;
                entry.Mode = LoogaCachedLevelMode.Uncached;
                return entry.Mode;
            }

            if (EnsureTexture(entry, resolution))
                entry.Valid = false;

            Vector2Int shift = origin - entry.Origin;
            RectInt changed = default;
            if (!entry.Valid || entry.Revision != entry.PlannedRevision ||
                Mathf.Abs(shift.x) >= resolution || Mathf.Abs(shift.y) >= resolution ||
                !TryGetChangedRect(entry, rotation, origin, resolution, texelSize, padding, receiverDistance,
                    out changed))
            {
                return Refill(entry, resolution);
            }

            KeepDebt(entry, resolution);
            if (shift == Vector2Int.zero && changed.width == 0)
            {
                entry.Mode = LoogaCachedLevelMode.Reuse;
                return entry.Mode;
            }

            // Level texels increase with light-space x and y. Moving toward +x exposes the last columns.
            int keptMinX = shift.x > 0 ? 0 : -shift.x;
            int keptMaxX = shift.x > 0 ? resolution - shift.x : resolution;
            if (shift.x != 0)
            {
                entry.Exposed[entry.ExposedCount++] = shift.x > 0
                    ? new RectInt(keptMaxX, 0, shift.x, resolution)
                    : new RectInt(0, 0, -shift.x, resolution);
            }

            if (shift.y != 0)
            {
                entry.Exposed[entry.ExposedCount++] = shift.y > 0
                    ? new RectInt(keptMinX, resolution - shift.y, keptMaxX - keptMinX, shift.y)
                    : new RectInt(keptMinX, 0, keptMaxX - keptMinX, -shift.y);
            }

            if (changed.width > 0)
            {
                // A scroll on both axes uses all rects.
                if (entry.ExposedCount == MaximumScrollRects)
                    return Refill(entry, resolution);

                entry.Exposed[entry.ExposedCount++] = changed;
            }

            entry.Mode = LoogaCachedLevelMode.Scroll;
            return entry.Mode;
        }

        // Plans a paged level (receiver-driven pages, stage C1). Its pages hold the static casters, so the level has no
        // cache texture: this frame's fill rects (SetExposed) draw into the level's atlas tile, without the toroidal
        // wrap, and are copied into the pages. Returns Uncached when the key changed (the level is drawn like any level
        // this frame). refillAll is true when every allocated page needs its casters again (a first plan, a new
        // revision, or lost change regions); else changed is the rect of the static caster regions published since
        // the last frame (empty when none).
        internal LoogaCachedLevelMode PlanPaged(Camera camera, int level, Key key, Quaternion rotation,
            float lightDepth, Vector2Int origin, int resolution, float texelSize, float padding, float receiverDistance,
            bool refillOnKeyChange, out bool refillAll, out RectInt changed)
        {
            CameraState state = GetState(camera);
            Level entry = state.Levels[level];
            entry.ExposedCount = 0;
            entry.ChangedCount = 0;
            entry.PlannedDebtCount = 0;
            entry.PlannedOrigin = origin;
            entry.PlannedRevision = LevelRevision(level);
            entry.PlannedRegionRevision = LoogaSoft.Instancing.InstanceShadowSplits.StaticCasterRegionRevision;
            entry.WrapOffset = Vector2Int.zero;
            // A level that was cached without pages frees its texture.
            if (entry.Texture != null)
                Release(entry);
            refillAll = false;
            changed = default;
            if (!entry.HasKey || !entry.Key.Equals(key))
            {
                entry.HasKey = true;
                entry.Key = key;
                entry.Rotation = rotation;
                entry.LightDepth = lightDepth;
                entry.Valid = false;
                // Doubling levels (stage C2 step 6c) stay paged: the page table frees the pages of a new grid and the
                // level fills all its pages in this frame. Else the level draws without pages for one frame.
                if (refillOnKeyChange)
                {
                    refillAll = true;
                    entry.Mode = LoogaCachedLevelMode.Scroll;
                    return entry.Mode;
                }

                entry.Mode = LoogaCachedLevelMode.Uncached;
                return entry.Mode;
            }

            refillAll = !entry.Valid || entry.Revision != entry.PlannedRevision ||
                !TryGetChangedRect(entry, rotation, origin, resolution, texelSize, padding, receiverDistance,
                    out changed);
            if (refillAll)
            {
                changed = default;
                entry.ChangedCount = 0;
            }
            else
                KeepDebt(entry, resolution);

            entry.Mode = LoogaCachedLevelMode.Scroll;
            return entry.Mode;
        }

        // The fill rects (level texels) that a paged level draws into its cache this frame.
        internal static void SetExposed(Level entry, RectInt[] rects, int count)
        {
            entry.ExposedCount = Mathf.Min(count, MaximumExposedRects);
            Array.Copy(rects, entry.Exposed, entry.ExposedCount);
        }

        private static LoogaCachedLevelMode Refill(Level entry, int resolution)
        {
            entry.Mode = LoogaCachedLevelMode.Refill;
            entry.ExposedCount = 1;
            entry.Exposed[0] = new RectInt(0, 0, resolution, resolution);
            entry.PlannedDebtCount = 0;
            return entry.Mode;
        }

        // Keeps the owed rects that stay inside the level at its planned origin. Texels that scroll out of the level
        // come back as exposed rects, which are cleared and owed again if necessary.
        private static void KeepDebt(Level entry, int resolution)
        {
            RectInt window = new(entry.PlannedOrigin.x, entry.PlannedOrigin.y, resolution, resolution);
            entry.PlannedDebtCount = 0;
            for (int index = 0; index < entry.DebtCount; index++)
            {
                if (TryIntersect(entry.Debt[index], window, out RectInt kept))
                    entry.PlannedDebt[entry.PlannedDebtCount++] = kept;
            }
        }

        // The cache must still get the engine casters of a rect of the level, in level texels.
        internal static void AddDebt(Level entry, RectInt levelRect)
        {
            RectInt rect = new(levelRect.position + entry.PlannedOrigin, levelRect.size);
            if (entry.PlannedDebtCount < MaximumDebtRects)
            {
                entry.PlannedDebt[entry.PlannedDebtCount++] = rect;
                return;
            }

            // A bounding rect redraws more engine casters than necessary, which is correct but slower.
            for (int index = 0; index < entry.PlannedDebtCount; index++)
                rect = Union(rect, entry.PlannedDebt[index]);
            entry.PlannedDebt[0] = rect;
            entry.PlannedDebtCount = 1;
        }

        // Drops the owed rects of a level without an engine split (stage C2 step 6b3): the engine casters never draw
        // into it.
        internal static void ClearDebt(Level entry)
        {
            entry.PlannedDebtCount = 0;
        }

        // Takes one owed rect, in level texels, for a split that draws its engine casters this frame.
        internal static bool TryTakeDebt(Level entry, out RectInt levelRect)
        {
            levelRect = default;
            if (entry.PlannedDebtCount == 0)
                return false;

            RectInt rect = entry.PlannedDebt[--entry.PlannedDebtCount];
            levelRect = new RectInt(rect.position - entry.PlannedOrigin, rect.size);
            return true;
        }

        private static bool TryIntersect(RectInt a, RectInt b, out RectInt result)
        {
            int xMin = Mathf.Max(a.xMin, b.xMin);
            int yMin = Mathf.Max(a.yMin, b.yMin);
            int xMax = Mathf.Min(a.xMax, b.xMax);
            int yMax = Mathf.Min(a.yMax, b.yMax);
            result = new RectInt(xMin, yMin, xMax - xMin, yMax - yMin);
            return xMax > xMin && yMax > yMin;
        }

        private static RectInt Union(RectInt a, RectInt b)
        {
            int xMin = Mathf.Min(a.xMin, b.xMin);
            int yMin = Mathf.Min(a.yMin, b.yMin);
            return new RectInt(xMin, yMin, Mathf.Max(a.xMax, b.xMax) - xMin, Mathf.Max(a.yMax, b.yMax) - yMin);
        }

        // The level texels that the static caster regions published since the cache was drawn can shadow, as one
        // rect, and each region's rect in entry.Changed (entry.ChangedCount = -1 when there are more than
        // MaximumChangedRects). The rect is empty when the regions miss the level. A region misses the level also when its
        // casters do not draw in it, as the Instancing culls decide: not at the level's texel size (texel rule), or not
        // for receivers beyond receiverDistance (shadow distance). False when some regions are no longer kept.
        private static bool TryGetChangedRect(Level entry, Quaternion rotation, Vector2Int origin, int resolution,
            float texelSize, float padding, float receiverDistance, out RectInt changed)
        {
            changed = default;
            entry.ChangedCount = 0;
            Quaternion worldToLight = Quaternion.Inverse(rotation);
            for (long region = entry.RegionRevision; region < entry.PlannedRegionRevision; region++)
            {
                if (!LoogaSoft.Instancing.InstanceShadowSplits.TryGetStaticCasterRegion(region, out Bounds bounds,
                        out float largestTexelSize, out float shadowDistance))
                {
                    entry.ChangedCount = 0;
                    return false;
                }

                // A margin of 1 % for the rounding of the texel sizes. The distance test is the one of
                // InstanceRenderer.BeyondShadowRangeSplits.
                if (texelSize > largestTexelSize * 1.01f || receiverDistance > 0f && receiverDistance >= shadowDistance)
                    continue;

                // Along the light, a caster shadows only the texels under it.
                Vector2 min = new(float.MaxValue, float.MaxValue);
                Vector2 max = new(float.MinValue, float.MinValue);
                Vector3 low = bounds.min;
                Vector3 high = bounds.max;
                for (int corner = 0; corner < 8; corner++)
                {
                    Vector3 point = worldToLight * new Vector3(
                        (corner & 1) == 0 ? low.x : high.x,
                        (corner & 2) == 0 ? low.y : high.y,
                        (corner & 4) == 0 ? low.z : high.z);
                    min = Vector2.Min(min, point);
                    max = Vector2.Max(max, point);
                }

                // Level texel p covers light-space texel origin + p.
                int xMin = Mathf.FloorToInt(Mathf.Clamp((min.x - padding) / texelSize - origin.x, 0f, resolution));
                int yMin = Mathf.FloorToInt(Mathf.Clamp((min.y - padding) / texelSize - origin.y, 0f, resolution));
                int xMax = Mathf.CeilToInt(Mathf.Clamp((max.x + padding) / texelSize - origin.x, 0f, resolution));
                int yMax = Mathf.CeilToInt(Mathf.Clamp((max.y + padding) / texelSize - origin.y, 0f, resolution));
                if (xMax <= xMin || yMax <= yMin)
                    continue;

                var rect = new RectInt(xMin, yMin, xMax - xMin, yMax - yMin);
                changed = changed.width > 0 ? Union(changed, rect) : rect;
                if (entry.ChangedCount >= 0 && entry.ChangedCount < MaximumChangedRects)
                    entry.Changed[entry.ChangedCount++] = rect;
                else
                    entry.ChangedCount = -1;
            }

            return true;
        }

        internal Level GetLevel(Camera camera, int level)
        {
            return GetState(camera).Levels[level];
        }

        // The recorded frame draws this plan, so the texture now holds it.
        internal static void Commit(Level entry)
        {
            if (entry.Mode == LoogaCachedLevelMode.Uncached)
                return;

            entry.Valid = true;
            entry.Origin = entry.PlannedOrigin;
            entry.Revision = entry.PlannedRevision;
            entry.RegionRevision = entry.PlannedRegionRevision;
            entry.DebtCount = entry.PlannedDebtCount;
            Array.Copy(entry.PlannedDebt, entry.Debt, entry.PlannedDebtCount);
        }

        // Frees a level that is no longer cached.
        internal void ReleaseLevel(Camera camera, int level)
        {
            if (!_cameras.TryGetValue(camera, out CameraState state))
                return;

            Release(state.Levels[level]);
            state.Levels[level].HasKey = false;
        }

        /// <summary>Frees the cache levels of a camera (an idle camera).</summary>
        internal bool ReleaseCamera(Camera camera)
        {
            if (!_cameras.TryGetValue(camera, out CameraState state))
                return true;

            foreach (Level level in state.Levels)
                Release(level);
            _cameras.Remove(camera);
            return true;
        }

        internal void RemoveDestroyedCameras()
        {
            foreach (KeyValuePair<Camera, CameraState> entry in _cameras)
            {
                if (entry.Key == null)
                    _destroyedCameras.Add(entry.Key);
            }

            foreach (Camera camera in _destroyedCameras)
            {
                foreach (Level level in _cameras[camera].Levels)
                    Release(level);
                _cameras.Remove(camera);
            }

            _destroyedCameras.Clear();
        }

        public void Dispose()
        {
            foreach (CameraState state in _cameras.Values)
            {
                foreach (Level level in state.Levels)
                    Release(level);
            }

            _cameras.Clear();
        }

        private CameraState GetState(Camera camera)
        {
            if (!_cameras.TryGetValue(camera, out CameraState state))
            {
                state = new CameraState(_levelCount);
                _cameras.Add(camera, state);
            }

            return state;
        }

        // True when the texture was created, so its contents are undefined.
        private static bool EnsureTexture(Level entry, int resolution)
        {
            if (entry.Texture != null && entry.Texture.rt != null && entry.Texture.rt.width == resolution)
                return false;

            Release(entry);
            // The atlas format, read as raw depth when it is unwrapped into the atlas.
            RenderTextureDescriptor descriptor = new(resolution, resolution, RenderTextureFormat.Shadowmap, 32)
            {
                shadowSamplingMode = ShadowSamplingMode.None,
                msaaSamples = 1,
                useMipMap = false,
                autoGenerateMips = false
            };
            entry.Texture = RTHandles.Alloc(
                descriptor,
                FilterMode.Point,
                TextureWrapMode.Clamp,
                name: "Looga Shadow Caster Cache");
            return true;
        }

        private static void Release(Level entry)
        {
            entry.Texture?.Release();
            entry.Texture = null;
            entry.Valid = false;
        }

        private static int Modulo(int value, int divisor)
        {
            int result = value % divisor;
            return result < 0 ? result + divisor : result;
        }
    }
}
