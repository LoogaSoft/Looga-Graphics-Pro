# Changelog

## Unreleased

- Lighting: the leaf contact shadow march (`LoogaLeafContactShadow`) skips samples that are still in the start pixel.
  Far from the camera a step is shorter than a pixel, and the sample compared its depth with the depth of its own pixel
  center. When the march went away from the camera (camera facing partly toward the sun), the grass shadowed itself
  past one view depth: a hard, dark line across the screen that moved when the camera tilted (Kubera World,
  2026-11-17).
- Looga Shadows: players rendered no Looga shadows when URP's Screen Space Shadows feature was removed, as the setup
  guide said. URP's build stripping keeps the `_MAIN_LIGHT_SHADOWS_SCREEN` variants of all lit and deferred lighting
  shaders only while an active Screen Space Shadows feature is on the renderer (the editor compiles variants on demand,
  so it still showed shadows). The setup guide now keeps that feature, below Looga Shadows, where it draws nothing. A
  build check (`LoogaShadowBuildValidator`) stops a build whose pipeline asset uses Looga Shadows on a renderer but has
  no renderer with that feature active (URP combines the renderers' shader features), and warns when the feature is
  above Looga Shadows.
- Looga Shadows: Cached Levels accepts 0 to 4 (was 0 to 2, and never the finest level). Every clipmap level can keep
  its static shadow casters in the toroidal cache. The default stays 1. Finer cached levels refill when the nearest
  receiver crosses a half-octave size step.
  - Strip budget: Unity culls at most 6 shadow splits for one light, shared by the clipmap levels and the cache strips
    (8 splits failed in `CullShadowCasters`). Cached levels are planned from the coarsest; a level whose strips do not
    fit draws all its casters that frame and keeps its cache uncommitted for a later frame. Before, rects over the
    budget were dropped and the cache was still committed (missing static shadows until the next refill).
- Looga Shadows: GPU-driven shadow casters (`ILoogaShadowCaster`, `LoogaShadowCasters.Register`). Looga Shadows gives
  each registered caster the main light's views: the exposed cache rects of the cached levels and the clipmap levels,
  with level, texel size, culling planes and static or dynamic casters (`LoogaShadowCasterViews`). The caster selects
  its casters in one unsafe pass (`PrepareShadowViews`) and draws each view in the cache and atlas passes
  (`DrawShadowView`). These views use no engine culling splits, so GPU-driven casters fill the cache rects of every
  cached level in each frame. A registered caster skips the main light in its culling callbacks while
  `LoogaShadowCasters.DrawsLight` is true.
  - Engine casters (renderers and BatchRendererGroups) still need a culling split for each cache rect. A cached level
    whose rects do not fit the light's split budget now scrolls its cache for GPU-driven casters and owes the engine
    casters of those rects (up to 4 rects, then one bounding rect). While it owes them, the level draws all its engine
    casters and its split is not dynamic-only for instancing. Later frames with spare splits draw the owed rects
    without a clear. Before, such a level drew all its casters and kept its cache uncommitted.
  - Two-pass occlusion for GPU-driven casters: each view carries `WorldToShadow` (world to atlas texture coordinates
    and stored depth, as receivers sample) and its atlas tile (`AtlasRect`). A caster with `UsesShadowPostPass` gets
    `PrepareShadowPostViews` with the atlas after the level draws, and Looga Shadows then draws the level views again
    with `LoogaShadowCasterPass.Post` (pass "Looga Shadows GPU Caster Post"). `DrawShadowView` takes the pass.
  - Software raster support: each view carries its caster bias (`CasterBias`, the `_ShadowBias` of the view), and the
    views carry the light direction and the hardware depth bias of the caster draws (`LightDirection`, `DepthBias`).
    A caster can then rasterize its own casters in compute with the same bias as the hardware raster and copy the
    depth into the level tile in `DrawShadowView`.
- Looga Shadows: `LoogaShadowRendererFeature.CachedLevels` sets Cached Levels at runtime (0 to 4, redraws the caches),
  as `HalfResolutionResolve` and `DeferredDepthPrepass`.
- Looga Shadows, experimental (virtual shadow pages, phase 1a, editor only): `PageMarking` marks the 128 x 128 texel
  pages of each clipmap level that the screen-space resolve reads (compute pass "Looga Shadows Mark Pages", 8 x 8
  pixel tiles, conservative for every sample and level handoff) and reads the marks back
  (`TryGetPageStatistics`, `LastPageStatistics`). `PageCheck` resolves each frame a second time with taps on unmarked
  pages forced lit or shadowed and counts the changed pixels (`MinimumMarksShadowed` is a control of the check).
  Rendering does not change while `PageCheck` is Off.
  - The level choice of the resolve (`LoogaFindClipmap`, the handoff blends) moved unchanged into
    `LoogaShadowClipmapLevels.hlsl`, which the resolve and the page marking include. The resolve render function is
    now a method (`Resolve`), so the check can run it twice.
- Looga Shadows, experimental (virtual shadow pages, phase 1b, editor only): `PagedResolve` keeps the static casters
  of the cached levels (Cached Levels) in a page table and a physical page pool (R32, 128 x 128 texel pages, per
  camera, released while PagedResolve is off). The CPU owns the table: every page of a cached level's window has a
  physical page; pages that leave the window stay until the least recently used page must make room; a level key
  change (texel size, light rotation, depth mapping) or a frame without the cache frees the level. Pages are copied
  from the level cache only where the cache pass drew this frame (exposed rects, owed engine-caster rects) or where
  the page is new. A paged level skips the per-frame unwrap of its cache into the atlas; its tile takes the other
  casters, and the resolve reads the nearer of page and tile (four texel comparisons, 8-bit bilinear weights, as
  hardware PCF). `PageCheck` `PagesVersusClipmaps` resolves the frame from a reference atlas (the atlas with the
  caches unwrapped under its casters, cache shader pass "Unwrap Max") and then through the pages, and counts the
  changed pixels. `PagedTransparentFallback` (default on) unwraps the paged caches into the atlas after the opaque
  resolve, so transparent receivers see the static casters. The page compute shader loads from the package's
  `Shadows/Runtime/Resources` folder, so players can use pages; the page checks work only in the editor. Player
  benchmark (Kubera, RTX 5080): the clipmap pass is 0.07 to 0.10 ms cheaper, but the paged resolve costs 0.4 to
  0.7 ms more, so PagedResolve stays off by default.
  - Dynamic layer (phase 1c): the pool also has one dynamic page per window page. A merge pass gives each window page
    whose atlas tile holds other (dynamic) casters a dynamic page = nearer of static page and tile, and points the
    table entry at it, so the resolve reads one page per tap. Comparison taps inside one page use one table lookup
    and a hardware comparison sample of the pool (R32 float), which matches the atlas path; only taps across a page
    border emulate PCF. `LastDynamicPages` reports the merged pages. Player benchmark: GPU frame +0.13 to +0.27 ms
    against Cached Levels 4 without the transparent fallback (was +0.3 to +0.6 ms).
- Virtual geometry (new subsystem, step 1 of the design, no renderer yet): `VirtualGeometry/Runtime`, assembly
  `LoogaSoft.VirtualGeometry.Runtime`, namespace `LoogaSoft.VirtualGeometry`. `ClusterDagBuilder.Build` makes a cluster
  hierarchy (`ClusterDag`) from positions, normals and triangles: 128-triangle clusters on level 0, then per level
  groups of about four clusters (grown over shared edges, small groups merged) are simplified to about half with
  quadric half-edge collapses and split into new clusters. All levels index the source vertices. Locked per level:
  classes that two groups share and classes on open edges; collapses never join two locked classes with a new edge
  (no bridges over holes or across concave group borders) and never repeat a triangle. The group error is the largest
  distance of the group vertices to the simplified triangles, and never smaller than the errors below it; the group
  sphere holds the cluster spheres. `ClusterDagSelection` is the CPU reference of the cut: a cluster draws when its own
  error projects to at most the pixel limit and its parent error projects to more. Vertices at one position share a
  class, so attribute seams stay closed. Tests: `ClusterDagTests` (open grid, closed sphere, seam grid: every one of 60
  random cuts has exactly the source open edges, no edge used more than twice, area within range; far view draws
  under 10 %).
  - The collapse cost adds the squared edge length times the normal change and the attribute change
    (`ClusterDagBuilder.Build` overload with `Vector4[] attributes`, for example the vertex color;
    `ClusterDagSettings.NormalWeight`, `AttributeWeight`), so creases and color lines (rock joints) collapse last.
    `SliverQuality` (0.1) rejects collapses that make a new needle triangle.
  - Clusters of separate small pieces: a connected region that ends early continues with the next nearby triangle in
    Morton order, and a group without edge neighbors takes the nearest cluster. Small pieces no longer stay as tiny
    unsimplified root clusters (RockLarge_01, 47,904 triangles: 609 to 380 level-0 clusters, 123 to 7 roots).
- Looga Instancing: material effector values (Material Effector plan, phases 1 and 2). A shader marks a material
  property with `[LoogaEffectorTarget]` in its Properties block and declares it with `UNITY_DOTS_INSTANCED_PROP`:
  `float` for a Float or Range property, `float4` for a Color or Vector property (Integer properties are not targets).
  `InstanceRenderer.SetEffectorValues(handle, values)` then sets one value for each instance: Set, Multiply or Add
  against the material value (`InstanceEffectorValue`, `InstanceEffectorOperation`). Colors are resolved in the authored
  color space and converted to linear space for the GPU. A prototype gets one buffer block for each part material and
  used property (parts that share a data block can have different materials, and Multiply, Add and None resolve against
  the material of each part) (one float or float4 for each slot, by the declared type, because the GPU reads
  per-instance data with the stride of that type; blocks start on 16 bytes), and one per-instance metadata entry for
  each part material that has the property. Instances without a value read the material value. Values that no instance
  sets cost nothing. GPU-resident renderers do not support effector values (CheckCpuStorage).
  `InstanceSet.SetEntryEffectors` stores the effector columns of an entry (property names once, then one row of
  operations and values for all placements or one row for each placement) and applies them when the entry rebuilds;
  `MatchesEntryEffectors` skips unchanged values. Operation None keeps the material value of that placement.
  `InstanceEffectorTargets` lists the marked properties of a shader. Editor: `InstanceEffectorTargetValidation` warns at
  shader import when a marked property has no DOTS instanced declaration of the required type (also menu Tools > Looga >
  Instancing > Validate Effector Targets), and a no-op `LoogaEffectorTargetDecorator` accepts the attribute in material
  inspectors. Tests: `InstanceEffectorTests` (fixture `Hidden/Looga/Tests/Effector Targets`).
- Looga Lit: new **Region Grade** option (Advanced Options, keyword `_LOOGA_REGION_GRADE`, off by default). A
  Vegetation Grade Field then recolors the albedo of the material (the emission keeps its authored color) by the grade group or region of each
  placement, as in the Looga foliage shaders. One prefab can then replace recolored copies, for example rigid plants
  and mushrooms that use Looga Lit. The material gets the override tag `LoogaInstanceAppearance = Data`, so Looga
  Instancing writes the placement data (`_LoogaInstanceData`, now also a DOTS instanced property of Looga Lit). Shared
  code: `Includes/LoogaLitRegionGrade.hlsl`. Materials without the option do not change.
- Vegetation wind: a gust amplitude of 0 on `VegetationWindField` now skips the gust noise in `VegetationField` and
  `VegetationGust` (uniform branch), so foliage pays nothing for the gusts while they are off. The result is the same as
  before for any amplitude.
- Lighting: the leaf contact shadow march (`LoogaLeafContactShadow`) starts at the middle of the first step in every
  pixel for cameras without temporal antialiasing (`_LoogaLeafContactShadowJitter` 0). The fixed interleaved gradient
  noise showed as hatching on wider grass blades when no history averaged it. Cameras with temporal antialiasing keep
  the 8-frame noise cycle.
- Scene view anti-aliasing is now a per-user editor setting in the **Scene Camera** menu of each Scene view
  (camera icon in the Scene view toolbar, section **Rendering (Looga)**). The settings are Anti-aliasing (Off, FXAA
  or SMAA, default SMAA), SMAA Quality (default High) and MSAA (Experimental: Off, 2x, 4x or 8x). EditorPrefs keep
  the values, so each user and each project on one computer share them. All Scene views use the same values.
  `LoogaSceneViewAntialiasing` (editor only) holds the values. The Looga Post Processing feature applies them in
  AddRenderPasses, before URP records the camera passes. Game cameras and player builds do not change.
  - Breaking: the serialized **Scene View Antialiasing** field of the Looga Post Processing feature is removed. The
    renderer asset value is ignored. The per-user default (SMAA High) is equal to the old default.
  - SMAA and FXAA run in URP post-processing. They need Post Processing on in the Scene view effects menu.
  - MSAA needs a Forward or Forward+ renderer. Deferred and Deferred+ renderers do not support MSAA, so the menu
    disables the MSAA setting for them. The MSAA path is not tested yet.
  - Kubera World (Deferred+, RTX 5080, 1932 x 909 Scene view): SMAA halves the hard-contrast pixel pairs at edges
    (6.0 % to 3.1 %). FXAA reduces them to 2.0 % and makes the image softer. GPU time from the URP pass
    recorders: SMAA High about 0.07 ms, SMAA Low about 0.06 ms, FXAA about 0.04 ms (one more final blit pass).
- Instancing: `SceneInstanceProvider` builds its sources after the scene load. Before, OnEnable ran while the scene was
  still loading, so every source was rejected with "Use a loaded scene object". The provider then kept native rendering
  until a manual rebuild. Sources in a loading scene now wait. `Synchronize` builds them when the scene is loaded. In
  edit mode, an editor delay call also starts the build, because edit mode runs LateUpdate only after a scene change.
- Instancing: `InstanceCameraFilter` (component on a camera) reduces the instances of that camera's views only, for
  example a planar reflection camera. Skip Decorative skips the populations with Decorative quality (terrain detail
  grass and plants), Minimum Pixels raises the projected size limit of every population for the camera, and Maximum
  Distance limits the camera distance (also for oblique projections, whose far plane does not limit culling). Shadow
  views and other cameras do not change. In Kubera World the sea reflection at a near basalt cliff fell from 3.4 to
  2.2 ms (RTX 5080); the rest is the cliff's own large rock meshes.
- Wind field gusts (coverage above 0): gust patches and the waves inside them are now soft gradient noise. The value
  noise with a narrow threshold gave hard, partly straight patch edges, and the sine wave bands drew straight lines
  that moved over the grass. The patches now fade over about 5 standard deviations of the noise (the steepest edge
  takes about 20 m; a narrower edge looked like a hard line from a low view), and the waves are
  noise ripples at Gust Wavelength, longer across the wind than along it. Coverage keeps about the same share of the
  ground in a gust. Coverage 0 (even fronts) is unchanged.
- Wind: intermittent gust patches. `VegetationWindField` has new settings Gust Size (80 m), Gust Coverage (0.35) and
  Gust Waves (0.35), published in `_LoogaFieldWave.zw` and `_LoogaFieldGust.w`. Above 0 coverage, gusts are soft patches
  of strong wind between calm areas. The patches are wider across the wind than along it, travel downwind at the gust
  front speed and change shape while they travel. Inside a patch, soft wave bands at Gust Wavelength roll downwind.
  `VegetationFieldGust` takes the shape as a new float3 argument; a coverage of 0 gives the old even train of fronts.
- Instancing: `MeshScatterRefresh` rebuilds only scatter surfaces whose surface mesh was reimported
  (`InstancePrototypeCompiler.SourceAssetsChanged`). Before, every project change and every undo rebuilt every scatter.
  Undone scatter settings still call OnValidate, and each scatter compares its mesh and transforms on each update.
- Instancing: `SplinePlacementBridge` refreshes its corridor on undo only when the knots of its spline changed.
- Runtime virtual texturing: a hierarchy change marks the writer discovery dirty instead of a full cache refresh. The
  next discovery refreshes only the bounds of renderers that appeared or disappeared.
- Instancing: an asset deletion removes only the compiled prototypes that reference a destroyed object
  (`InstancePrototypeCompiler.InvalidateDestroyedDependencies`). Before, any deletion cleared the whole prototype
  cache, so every prototype compiled again.
- Shadows/Instancing: regional static caster changes. `InstanceShadowSplits.NotifyStaticCastersChanged(Bounds)`
  publishes the world bounds of changed static casters (`StaticCasterRegionRevision`, `TryGetStaticCasterRegion`, the
  last 256 regions are kept). A cached Looga Shadows level then redraws only one rect: the level texels under the
  bounds along the light, plus the caster normal offset. It redraws whole when the global
  `NotifyStaticCastersChanged()` is called, when it missed regions that are no longer kept, or when it also scrolls on
  both axes. Static `InstanceRenderer` instance changes (add, update, remove, visibility) publish their bounds; quality,
  rendering state, prototype and disposal changes stay global.
- Shadows: the caster cache editor hook ignores scene-dirty, asset and order events (terrain writes mark the scene
  dirty in most frames), and edits of components that are not renderers, transforms, mesh filters, LOD groups or
  GameObjects. Edits, creation and reparenting of static shadow casters redraw their bounds (old and new bounds of a
  moved caster that an earlier edit recorded). Destroyed objects, structure changes and moved casters with unknown old
  bounds still redraw every level.

- Instancing: `InstanceSet.SetColliderFilter(filter)` and `ColliderFilter`. The filter tests the world position of each
  placement, and only placements that pass it get collider copies. Null (the default) gives all placements copies. A
  call makes the copies of all entries again.

- Looga Lit: optional vertex cavity (`_VertexCavity` keyword `_LOOGA_VERTEX_CAVITY`, default off). Vertex colour green
  darkens the occlusion and part of the albedo by `_VertexCavityStrength`, for generated rock meshes that
  store the depth of their seams.

- Looga Lit: optional moss (`_Moss` keyword `_LOOGA_MOSS`, default off, include `LoogaMoss.hlsl`). Same model as the Looga
  Terrain rock face moss: up-facing patches, triplanar moss set (`_MossMap`, `_MossNormalMap`, `_MossMaskMap`) with
  its own normal and occlusion, for UV-mapped rocks. The moss edge reads only the triplanar moss height and world
  noise, not the albedo, and Looga Lit grows it from the normal-mapped normal (vertex normals of baked meshes jump at
  their UV seams), so UV islands do not show as straight moss edges. The patch edge fades over a
  wide range of the moss amount.

- Lighting: canopy shadow contract. Metallic workflow Looga materials can write the main light occlusion of a canopy
  above the pixel in GBuffer1 B (`PackLoogaCanopyShadow(sunVisibility)`); the lighting pass multiplies the main light
  shadow by 1 - B. All existing writers leave B at 0. The Looga Terrain procedural grass uses it.
- Lighting: the leaf contact shadow march noise uses an 8-frame interleaved gradient noise cycle
  (`_LoogaLeafContactShadowJitter` 1 to 8, frame offset 5.588238). The clock-based offset gave a new random pattern
  each frame, which temporal antialiasing could not average, so still grass showed fine static.
- Instancing/Shadows: `InstanceShadowSplits.SetTexelSizes` takes a `persistentSplits` mask, and a new
  `TryGetSplitTexelSizes` overload returns it. Looga Shadows marks its static cache strips as persistent: their
  casters must not depend on the camera.
- Lighting: `LoogaLightingFeature.SetExternalIndirectDiffuseSource(source, active)`. External Indirect Diffuse
  applies only while at least one source is active, so the scene keeps the Looga ambient light when the external
  GI (for example HTrace) is off or missing.
- Instancing: `InstanceSet.Revision` and `InstanceSet.GetWorldPlacements(prototype, list)`. A reader outside the
  renderer, such as a ray tracing scene, gets the world matrices of all placements of one prototype and reads them
  again when the revision changes (entries, placements, world matrix).
- Lighting: `LoogaLightingFeature.externalIndirectDiffuse` (Indirect Light section, default off) for an external
  indirect diffuse source such as HTrace WSGI in Overlay injection. When on, the G-buffer passes omit the ambient
  diffuse (`EvaluateLoogaGBufferAmbient`, global `_LoogaExternalIndirectDiffuse`; leaf transmission ambient too), and
  the deferred stencil is handed over: `Looga Hold Deferred Stencil` moves the material bits of every G-buffer pixel
  to bit 128, so the URP deferred lights skip them, and `Looga External Indirect Stencil`
  (`AfterRenderingDeferredLights`) turns bit 128 into the URP Lit mark (32). The external feature then composes its
  indirect light onto those pixels. Note: the URP G-buffer pass replaces the shader stencil with the
  `UniversalMaterialType` mark (Lit = 32), so URP-drawn Looga pixels never hold the Looga marker 96. Regenerate the
  project Master Deferred shader (4 passes); an older generated shader keeps the option off. Cornell Box test with
  HTrace WSGI 2.0.0 alpha: GI composes; intensity 0 equals HTrace off; the ambient removal equals a black flat
  ambient exactly.
- Lighting: thin leaves without the SSSSProfile marker pass. A metallic workflow Looga material can write
  `PackLoogaThinLeafStrength(strength)` to GBuffer1 G (unused in the metallic workflow). The Looga lighting pass then
  lights the pixel with the leaf transmission, as for the profile marker, and uses that strength for the additional
  lights. GBuffer3 alpha must hold the strength times the leaf geometry term, as before. The Looga Terrain procedural
  grass uses it, so its blades need no second geometry pass.
- Lighting: screen-space contact shadow for the thin leaves marked in GBuffer1 G. The Looga lighting pass marches the
  depth buffer toward the main light (`_LoogaLeafContactShadows`: length, steps, hit thickness, strength) and darkens
  the main light of a hidden leaf. It is off with strength 0 (default); the Looga Terrain procedural grass sets it.
  Other materials do not change. The march start changes every frame only when `_LoogaLeafContactShadowJitter` is 1
  (cameras with temporal antialiasing). Cameras without it, such as the Scene view, keep one pattern: the per-frame
  noise showed as static there (43 % -> about 20 % of the grass pixels changing per frame without antialiasing).
- Lighting: `LoogaLightingFeature.dualLobeMaterials` (default true). Off skips the Looga Material Extras pass when the
  active lighting model has no per-material parameters (Disney/Burley, Source 2, Custom): those models encode zero,
  which equals their default, and the extras carry only the secondary lobe of dual-lobe materials (Looga Skin, Looga
  Shader Graphs with a secondary lobe). `_LoogaAdvancedMaterialDataEnabled` follows the pass.
- Shadows: `LoogaShadowRendererFeature.DeferredDepthPrepass` (Performance section, default Full). Full keeps the URP
  depth prepass that the resolve depth input causes in deferred (URP 17 adds a full prepass for any depth input before
  the opaque passes end). Opaque Occluders draws only opaque objects below the alpha test queue (terrain, rocks, bark)
  in a Looga depth pass before the G-buffer, and the resolve reads the depth attachment. None draws no prepass.
  Replaces the A/B switch `DeferredResolveReadsDepthAttachment`.
- Shadows: `LoogaShadowRendererFeature.HalfResolutionResolve` (default off). The filter and its two denoise passes run
  at half resolution in the blocker textures, then a new `Upsample Visibility` pass writes the full resolution shadow
  with depth weights. The refilter now writes its eye depth to B.
- Foliage: the color variation offsets of LoogaSoft/Foliage and LoogaSoft/Grass (grid hash and local noise) are
  computed in the vertex stage (`LOOGA_FOLIAGE_COLOR_VARIATION`, `colorVariation`). The pixel stage applies them to
  the base map color. Kubera World player: within noise (about 0.1 ms). A probe that cut the foliage G-buffer fragment
  to the base map and alpha clip also saved only about 0.1 ms: foliage G-buffer cost is geometry, rasterization and
  overdraw, not pixel shading.
- Lighting: GTAO half resolution (`LoogaGtaoRendererFeature.halfResolution`, Quality section, default off). GTAO and
  its bilateral blur run on a grid of 2x2 blocks. Each texel evaluates the top-left full resolution pixel of its
  block with full resolution sample offsets, so the sample pattern does not change. A new `Upsample` kernel in
  `LoogaGTBNBlur.compute` writes `_GTBNTexture` at full resolution from the four nearest texels, with bilinear weights
  multiplied by depth and normal similarity (most similar texel when none matches). Full resolution keeps the same
  algorithm (the texel size now comes from `_GTBNFullSize`). Kubera World player (RTX 5080, 1440p): Compute Looga GTAO
  1.05-1.86 -> 0.37-0.59 ms. Instancing and Shadows A/B switches for measurements: `InstanceRenderer.ObjectMotionVectors`,
  `InstanceRenderer.GpuResidentMotionVectors` (default true) and
  `LoogaShadowRendererFeature.DeferredResolveReadsDepthAttachment` (default false; removes the URP depth prepass that
  the resolve depth input causes in deferred).
- Instancing: visible cluster lists for cluster populations (renderer-wide path, `InstanceRenderer.ClusterCulling`,
  default true). The select of a population with cluster bounds (`SelectVisibilityList`,
  `SelectVisibilityOcclusionList`) appends each visible 64-slot cluster to a list of the view and counts it in
  indirect dispatch arguments (`ResetClusterArguments` clears them). The part culls (`CullList`, `CullGroupedList`)
  then run one group for each listed cluster instead of one thread for each slot. The mesh LOD history of a slot
  outside the listed clusters is not updated: a slot that the previous frame did not update starts its next
  transition at its current level without a fade (24-bit generation and a frame stamp in the history). A static view
  gives the same lists; an instance that enters the view while its mesh level changes shows the new level at once.
  `InstanceCullStats.ClusterLists` counts the populations. Kubera World player (RTX 5080, 1440p, Cull Camera + Cull
  Light): review 1.09 -> 0.75 ms, forest 1.22 -> 0.75, east 0.87 -> 0.74, cliff 1.31 -> 0.91, central 0.86 -> 0.53,
  route 2.21 -> 1.17; GPU frame 0.3-1.5 ms faster.
- Instancing: cheaper mesh LOD culling for GPU-resident grass (renderer-wide path). The per-part `Cull` and
  `CullGrouped` kernels update the mesh LOD history of an active slot before they cull it (`_UpdateMeshHistory`), so
  the separate `UpdateMeshLod` pass is not recorded. Mesh LOD parts with the same data block, mesh and selection share
  one history (`Population.MeshHistoryPart`); only the first part updates it. All culls read the 16-byte selection
  before the 48-byte bounds, and the cached-cluster select reads bounds only in visible clusters. The visible lists
  are unchanged (editor parity with grass in view). Kubera World player (RTX 5080, 1440p, Cull Camera + Cull Light,
  renderer-wide path): review 1.65 -> 1.07 ms, forest 1.94 -> 1.21, east 1.30 -> 0.83, cliff 2.07 -> 1.29, central
  1.36 -> 0.85, route 3.86 -> 2.25. Diagnostics: `ReadVisibleListsForDiagnostics` reads only the latest cull of a view
  cursor (the frame count can stand still in edit mode). The culls load the selection, bounds, mesh LOD transform and
  history of a slot once for all output splits (`LoadCullInput`, `CullSplitPart`).
- Instancing: renderer-wide culling passes. The population passes recorded about five dependent dispatches for each
  population and view (Kubera World: about 1000 dispatches in each frame, 110 of the populations with fewer than 2048
  instances). Now each renderer and view records one reset, select, LOD, cull and clamp dispatch
  (`BatchReset`, `BatchSelect`, `BatchUpdateLod`, `BatchCull`, `BatchClamp` in `LoogaInstanceCulling.compute`):
  - The arguments, list regions and visible lists of a view are renderer-wide (`BatchView`). Each population keeps
    its buckets from its first argument, so the draw commands keep their layout. One reset and one clamp cover all
    populations of the view.
  - A bounds arena holds a copy of the bounds of each CPU-storage population with at most 16384 slots and no mesh
    LOD. The uploads write the arena range too. A per-view population table holds the values that were uniforms,
    and select, LOD and cull run once over all arena populations. LOD histories use the arena slots.
  - Populations outside the arena (GPU-resident storage, mesh LOD, Hi-Z occlusion, mixed view fade) keep the
    population kernels. They use the renderer-wide view buffers with the new `_ArgumentBase`.
  - `InstanceRenderer.BatchedCulling` (static, default true) selects the passes. False keeps the population passes
    for A/B measurements. `InstanceCullStats.Batched` counts the populations of the renderer-wide passes.
  - The culling kernels read the population values through one `CullContext`, so both paths use the same culling
    rules. New test access: `ReadVisibleListsForDiagnostics` and `BatchedCullingParityTests` (visible lists of both
    paths, per bucket, as sorted sets with packed fades).
  Kubera World player (RTX 5080, 1440p, Cull Camera + Cull Light): review 5.45 -> 1.65 ms, forest 6.26 -> 1.94 ms,
  east 2.83 -> 1.30 ms, cliff 3.28 -> 2.07 ms, central 4.10 -> 1.37 ms, route 8.13 -> 3.85 ms. Dispatches in the
  forest view: camera 535 -> 65, shadows 496 -> 39. GPU frame medians 0.9-3.8 ms faster. Without terrain foliage the
  renderer-wide passes cull all 100-110 remaining populations in 0.04-0.05 ms, so the remaining time is the
  GPU-resident terrain grass on the population kernels. In the editor the visible lists of 363 population views were
  identical in both paths.
- Instancing: culling diagnostics. `InstanceRenderer.MeasureCulling` adds GPU samplers around the select, LOD,
  append and clamp sections of each culling command buffer (`Looga Instances.Select Camera` and so on) and counts the
  culling work of all renderers per frame (`LastCameraCullStats`, `LastLightCullStats`, `InstanceCullStats`: views,
  populations, dispatches, slots walked, parts, splits, selection modes). Off by default.
- Instancing: GPU samplers for the instance command buffers outside the render graph: `Looga Instances.Cull Camera`,
  `Looga Instances.Cull Light`, `Looga Instances.Storage` and `Looga Instances.Upload`. They are `CustomSampler`s made
  with GPU data, so a profiler `Recorder` gives their GPU time. The former string samples gave only CPU time.
  Kubera World (editor, RTX 5080, 1440p): the instance culls took about 6.4 ms of the 17 ms GPU frame, the time that
  was missing between the camera and the render graph samples.
- Instancing: the instance shader check accepts every nonzero `DOTS_INSTANCING_ON_KEYWORD_DECLARED` value. Unity 6.3
  declares `1`. Unity 6.7 declares a keyword type flag, `(1 << 0)`, which made all terrain grass fall back to
  native detail rendering there.
- Shaders: no compiler warnings in the Graphics Pro shaders. Single returns in the shadow level filter, the SSSS
  blur (the early-out branch stays), the foliage crown normal and the vegetation ground extra textures (an early return
  in a branch gave "potentially uninitialized variable").
- No Kubera names: the depth isolation harness (`Tests~/DepthIsolation`) no longer looks up the removed
  `KuberaWaterDepthCompatibilityFeature` adapter, its documentation is project-neutral, and the vegetation grade hue
  classes comment names the grade looks.
- Instancing: fewer empty indirect draws. Each population drew one command per part, winding bucket, fade bucket and
  shadow split, also when nothing could be visible. The culling callback now skips:
  - populations whose world bounds miss the view, and the shadow splits that their bounds miss (new grow-only
    `Population.WorldBounds`, reset when the population is empty);
  - the flipped-winding buckets of populations without mirrored instances (CPU storage; a GPU-resident renderer
    keeps both);
  - populations whose instances were all removed, and, for static shadow casters, the splits that the shadow
    renderer draws from its cache.
  Kubera World (Game view, QHD): batches 47.5k -> 18.7k, draw calls 51.3k -> 19.6k, main thread 11.4 -> 9.7 ms,
  render thread 12.8 -> 10.8 ms, GPU 21.3 -> 18.0 ms. Same image.
- Instancing: `InstanceShadowSplits.IsCullIgnored`, `TryGetSplitTexelSizes` and `NotifyStaticCastersChanged` are
  public for custom BatchRendererGroups: the ignored culls, the per-split texel sizes and dynamic-only splits that a
  shadow renderer published, and the cache invalidation after their static shadow casters change.
- Vegetation grades: a `VegetationGradeGroup` publishes the group table through the active field when it is enabled,
  disabled or changed (new internal `VegetationGradeField.PublishGroups`). Before, only `LateUpdate` completed the
  table after the field was enabled before its groups. In edit mode, LateUpdate does not run while the editor is in
  the background, so after a domain reload stamp-placed plants could keep the material colors until the editor got
  the focus. The field still publishes each frame in LateUpdate.

## 2.0.0 - 2026-10-14

- Breaking: Looga Instancing is now part of Looga Graphics Pro, in the `Instancing` folder. Remove
  `com.loogasoft.loogainstancing` from the project manifest. The current Instancing source moved without code changes.
  Its last separate release was 0.1.0-preview.15. Its later changes are listed below as "Instancing". Its documentation
  is `Documentation~/instancing.md`, and its history is `Documentation~/instancing-changelog.md`.
- Breaking: the Instancing runtime assembly is now `LoogaSoft.Instancing.Runtime` (was `LoogaSoft.Instancing`). Update
  the references of assembly definitions. The `LoogaSoft.Instancing` namespace does not change. The Editor, Universal,
  Splines and SpeedTree assemblies keep their names. The test assemblies are now `LoogaSoft.Instancing.Tests.Editor`
  and `LoogaSoft.Instancing.Splines.Tests.Editor`.
- The scripts keep their GUIDs, so scenes and assets keep their component and asset references.
- Breaking: shader includes of the vegetation ground library use
  `Packages/com.loogasoft.loogagraphicspro/Instancing/ShaderLibrary/` (was
  `Packages/com.loogasoft.loogainstancing/ShaderLibrary/`).
- New package dependencies from Instancing: Burst, Collections, Mathematics, and the Physics, AssetBundle,
  JSONSerialize and Wind modules.
- Instancing: One bucket demand buffer for all populations of a renderer, with a range for each population (new shader parameter
  `_BucketDemandBase`), and one readback each `DemandReadbackSeconds` for the populations that clamped a view since
  the last request. A readback of each population made a D3D12 readback resource for each population and readback:
  34 in each Scene view frame in Kubera World, 3.8 ms on the render thread. The list sizes follow the same rules.
- Instancing: The culling commands use cached shader property IDs (`CullIds`) and read the camera direction once for each cull.
  The name strings were hashed again for about 80 parameters of each population in each view.
- Instancing: `InstanceOcclusion.RegisterCamera` updates the frame of an unchanged camera binding. It allocated a new binding for
  each camera in each frame.
- Instancing: Culling and camera end make no garbage now. `Population.RequestDemandReadback` allocated a closure on each cull
  call and a delegate for each readback. It now uses one cached callback for each population. The camera end
  (`InstanceCullScheduler.Cancel`) and the deferred-cull flush took the queued work with new lists and lambdas.
  They now take the work one item at a time, in queue order. Kubera World: `Looga.Cull SceneObject` 22 KB, and
  `RenderPipeline.EndCameraRendering` 17 KB per frame, are now 0 bytes.
- Looga Lighting, GTAO and Looga Shadows read the internal URP renderer properties (`accurateGbufferNormals`,
  `renderingModeActual`, the deferred GBuffer indices) through typed getters that are cached for each renderer type.
  `GetProperty` and the boxed `PropertyInfo.GetValue` made garbage for each camera in each frame. New internal
  class `UrpRendererProperties`.
- Looga Lighting: the project shader and resource names are kept for the active lighting model, and shader checks
  compare references from `Shader.Find`, not `Object.name`. GTAO caches its render function.
- Looga Shadows: `LoogaShadowSettings.Validate` checks the enum values without `Enum.IsDefined` boxing.
  `LoogaShadowRuntimeDiagnostics` keeps the camera and light, and reads their names only when a debugger asks.
- `VegetationGradeField.WriteGroups` uses index loops. A foreach over `IReadOnlyList` allocated an enumerator.

## 1.5.0 - 2026-10-14

- The runtime virtual texture terrain capture reads the `LoogaRvtSourceShader` tag with
  `InstanceShaderInspection.GetTag` of Looga Instancing. `Material.GetTag` reads only the active subshader. A URP
  shader with a fallback has no active subshader before the render pipeline exists.
- Tiling and offset of the base map now apply. `LoogaSoft/Lit`, `Lit Lite`, `Skin` and the custom lit template
  used the raw mesh UV in every pass (`LOOGA_STATIC_RAW_UV`), so the Tiling and Offset fields of the inspector did
  nothing. All their passes now use `TRANSFORM_TEX(uv, _BaseMap)`, including shadow, depth and motion vector alpha
  clip. `Looga Glass` also applies the base map tiling. `Lit Detail` already applied it. Materials with the default
  tiling (1, 1) and offset (0, 0) look the same as before. The foliage, bark and grass shaders still use the raw UV.
- `Looga/Terrain/Vegetation Lit` GBuffer pass: writes a Looga Lite material (Looga stencil class, marker, diffuse GI
  only in GBuffer3). Before, it wrote the URP global illumination with the probe reflections and no marker, so Looga
  Lighting used the default model and no Looga indirect specular.
- SeedMesh and SpeedTree 8 foliage: new **Leaf Variation** (`_LeafVariation`: hue shift in degrees, saturation share,
  value share, clump size in meters; default off). Clumps of leaves in one crown take slightly other hues,
  saturations and values from two octaves of smooth noise of the rest position, offset by the plant pivot, so the
  wind does not move the pattern and copies of a prefab differ (`LOOGA_FOLIAGE_LEAF_VARIATION`, LoogaFoliageCommon.hlsl).
  The SeedMesh bark declares the property hidden, because it shares the material buffer.
- Looga Post Processing feature: **Scene View Antialiasing** (default SMAA). URP renders the Scene view without
  anti-aliasing; the feature sets the Scene view camera mode before URP post-processing records its passes. The
  Scene view keeps no camera history, so temporal anti-aliasing is not available there and selects SMAA.
- Vegetation Grade Field: a shade can name a **Variant** shade. Each plant of the shade blends to the variant by a
  second stable random share, so one shade gives a range of colors between two grades (for example green trees and
  their dry form) instead of fixed steps. `VegetationGradeShade` returns the variant share in the fraction of the
  shade, and `VegetationGradeColor` blends the two graded colors. Shades without a variant keep their colors.
- SeedMesh foliage (`LoogaSoft/Foliage/SeedMesh`): new **Saturation** property (default 1). It blends the leaf
  albedo toward its luminance after the region grade, so vendor leaf textures can match natural foliage. The
  backlighting uses the same albedo. The SeedMesh bark shader declares the property hidden, because both shaders
  share the material inputs.
- The Looga foliage leaf shaders (`LoogaSoft/Foliage`, `SpeedTree8`, `SeedMesh`, `Grass`) light the backlighting with
  one thin leaf model (`LOOGA_FOLIAGE_THIN_LEAF`), after the Unreal Engine Two Sided Foliage model and the Crysis
  vegetation shading. The visible side of a leaf transmits the light that falls on its other side: the leaf color
  times **Transmission Strength**, a wrapped N.L of the leaf normal (not the crown normal), a broad forward
  scattering lobe that is brightest toward the light, and the shadow of the leaf. The baked sky light behind the
  leaf passes through it as well, without the Backlighting Intensity boost. 1 transmits about as much light as the leaf reflects. The leaf shaders write a
  thin leaf marker to the scattering profile, so the deferred pass selects the model and the leaves never take the
  screen-space subsurface blur. Other Looga materials keep the former backlight. `LoogaLeafTransmission.hlsl` holds
  the model terms, so a vegetation shader outside the Looga foliage passes can write the same G-buffer data and the
  thin leaf marker (see Documentation~/custom-shader-integration.md).
- Leaf shaders: the subsurface color, scatter width, ambient scatter, shadow softness, rim, distortion, Backlight
  Color From Leaf and the SpeedTree subsurface emission are no longer used. Their properties stay hidden for
  existing materials. The SpeedTree emission lit the leaves a second time, also in shadow.
- Canopy depth darkens only the indirect light. The crown shadows darken the direct light. `_CanopyDepth.y`
  (direct share) is no longer used.
- Looga Shadows rotates its soft-shadow sample disk by a noise that belongs to the receiver's shadow texel in
  absolute light space. The noise was a screen-space blue-noise tile. That noise stayed on the screen when the
  camera or the leaves moved, so the penumbra grain slid over the world and flickered, most in views without TAA.
  The blocker search and the filter now use the same rotation for the same receiver. `_LoogaResolveTargetSize` is
  removed.
- The Looga Shadows resolve builds the receiver plane from the nearer neighbour depth texel on each axis, not from
  `ddx` and `ddy`. Quad derivatives changed with the position of the 2x2 pixel quads on the screen, so the penumbra
  of grass changed when the camera moved by one pixel.
- `VegetationCoveringField.SetLiveRegionMask` uses an in-memory region mask over the same world rectangle in place
  of the saved mask, for example a mask that an editor tool updates after each terrain edit. The live mask is not
  saved. `RegionMask` returns the saved mask.
- Every lighting model except Source 2 now occludes reflections by roughness with a cone of open directions around
  the GTAO bent normal (Jimenez et al. 2016), instead of multiplying them by ambient occlusion. Open surfaces keep
  their reflections. It adds horizon occlusion, which fades reflections that normal maps bend below the surface, and
  multi-bounce, which gives bright surfaces back light that bounces in their creases, for reflections and for GTAO's
  darkening of indirect light. Custom profiles get it through **Specular Occlusion: Standard**. The deferred pass
  rebuilds the geometric normal from depth; it costs about 0.005 ms at 1080p on an RTX 5080.
- `EvaluateGlobalLoogaIndirect` has an overload with a geometric-normal argument for horizon occlusion. The existing
  signature still works without it.
- Add **Local Exposure** to Looga Post Processing, after Unreal Engine's: Highlights, Shadows, Detail and Smoothness.
  A compute pass builds a bilateral grid of log luminance, and the tonemapper evens out bright and dark areas around
  the frame's geometric mean luminance, measured every frame, while keeping local detail and the frame's overall
  brightness. The exposure does not adapt. Its defaults leave the image unchanged. It costs about 0.09 ms at 1080p
  on an RTX 5080.
- Add the **Filmic** tonemap curve: Unreal Engine's default filmic tonemapper with its default settings, in ACEScg
  primaries. It maps 18% gray to 18%, like the other curves.
- AgX has a **Look** setting. The default, **Punchy**, adds contrast and saturation as Blender's Punchy look does, and
  keeps middle gray. **Base** is the former curve. Profiles that use AgX now get Punchy unless they set Base.
- The bloom **Threshold** default is now 1, so only light brighter than white blooms. With the former 0, all light
  bloomed and raising the intensity softened the whole image. Profiles that override the threshold keep their value.
- The Reinhard Extended **White Point** default is now 4, about 4.5 stops above middle gray. The former 1.5 clipped
  highlights to white 3 stops above middle gray. Profiles that override the white point keep their value.
- Add **Energy Compensation** to Looga Lighting (on by default). Specular is scaled by 1 + f0 (1 / E - 1), where E is
  the single-scattering albedo of GGX with height-correlated Smith masking, from a 32×32 table the feature builds at
  startup. Rough metals no longer come out too dark. It applies to direct lights and reflections in every model.
  Custom shaders opt in by calling `LoogaSetSpecularEnergyCompensation` before lighting.
- Add **Specular Anti-Aliasing** to Looga Lighting (on by default), the geometric filter of Kaplanyan et al. on the
  vertex normal's screen-space change. Looga Lit, Lit Lite, Lit Detail, Skin, Glass and the foliage shaders apply it
  when writing the G-buffer or shading forward. On a field of small glossy spheres it cuts frame-to-frame flicker
  under sub-pixel camera motion by about 25%.

- Add **Vegetation Grade Group** (`VegetationGradeGroup`): put it on a placement owner, such as an object stamp, to give
  its plants their own shade list (by shade name). Plants of a group use its shades, other plants the region map.
  The field publishes up to 127 groups and needs no region map for them. Shade slots now hold the shade index plus 1.
- Add **region grades** (`VegetationGradeField`, `VegetationGrade.hlsl`): a world region map gives each area a list
  of shades. Each plant takes one shade by a stable random value. A shade moves each hue class (warm, violet, bloom,
  cyan, green, grey) of the plant colors to a new hue, saturation and value in sRGB space, like a baked recolor of the
  albedo textures. One prefab can then fit every region without recolored copies. LoogaSoft/Foliage/SeedMesh and
  LoogaSoft/Bark/SeedMesh opt in per material with **Region Grade** (`_RegionGrade`, default off). They grade the base
  map, the base color, the subsurface color and the covering separately. A material without Region Grade, or a world
  without a field, keeps its colors.
- The SeedMesh adapters have the tag `LoogaInstanceAppearance = Data` and read `_LoogaInstanceData` per instance. Looga
  Instancing InstanceSets then write each placement's random value and root position, so all parts of a plant take one
  shade. Other renderers use the object pivot. `LoogaFoliageCommon.hlsl` adds `LOOGA_FOLIAGE_GRADE` and
  `LOOGA_FOLIAGE_DOTS_DECLARED`. `VegetationCoverApply` takes an optional grade shade.
- Add **Wind Noise** (`_WindNoise`) to LoogaSoft/Foliage/SeedMesh and LoogaSoft/Bark/SeedMesh: share, scale, speed and
  bias of a world gradient noise sway, the main bend of the SeedMesh graphs. Each vertex sways by the noise at its
  world position, so gusts ripple through the crown in place of one wave for the whole tree. The share also removes
  the wind field gust fronts from the strength. Other shaders opt in with `LOOGA_VEGETATION_WIND_NOISE`.
  `VegetationField` gets a base strength output.
- Add **Backlight Diffuse Transmission** to the Looga Lighting feature (default 0, the previous look). At 1, backlit
  surfaces glow on the side away from the light as a diffuse emitter, the same from every view angle, in place of the
  forward lobe toward the light. The SpeedTree 8 adapter's SpeedTree Subsurface uses the same value: its main light
  share changes from the forward lobe to a constant of similar mean brightness.
- Add **Crown Normals** to LoogaSoft/Foliage, LoogaSoft/Foliage/SeedMesh and LoogaSoft/Foliage/SpeedTree8 (default 0,
  no change). The lit passes blend the leaf normal toward the outward direction of the canopy crown ellipsoid, which
  Looga Instancing fits to each tree part. Parallel leaf cards then shade as one rounded crown: a broad highlight
  replaces the flat sheen, and the transmission glows on the side of the crown away from the light. The blend fades
  out in the inner third of the crown, where the outward direction changes quickly between leaves.
- Add **LoogaCrownNormalBaker** (editor) and **Crown Normals Baked** (`_CrownNormalsBaked`) on the three foliage
  shaders. The baker writes the crown direction of each leaf vertex into mesh UV channel 3, from the leaf density of
  the crown, so crowns of any shape get correct outward normals. With the option on, the shaders read it in place of
  the crown ellipsoid. SpeedTree meshes use their UV channels for wind and keep the ellipsoid.
- Add **LoogaSoft/Foliage/SpeedTree8**, an adapter shader for SpeedTree 8 leaves, trunks and ivy on the shared foliage
  passes. The vertex stage keeps the SpeedTree path: the LOD transition, the camera-facing leaves and the engine
  SpeedTree wind, which Looga Instancing supplies through the SpeedTree material profile (add the shader to the
  profile's compatible shaders). It reads the SpeedTree extra map (smoothness, metallic, occlusion) and the vertex
  occlusion, and supports Canopy Depth (vertex color R) and Covering. **SpeedTree Subsurface** adds the subsurface
  light of the SpeedTree graphs as emission: the leaf color times the subsurface color, lit by a share of the baked
  light and a broad forward lobe of the main light.
- The shared foliage passes accept `LOOGA_FOLIAGE_DEFORM(input, previous)`, `LOOGA_FOLIAGE_EMISSION(surface, input,
  bakedGI)` and `LOOGA_FOLIAGE_SPEEDTREE` (four float4 UV sets, no lightmap UVs) from an input file. The existing
  shaders compile to the same code. `VegetationCovering.hlsl` now includes the wind field noise that it uses.
- Add **Canopy Depth** to LoogaSoft/Foliage and LoogaSoft/Foliage/SeedMesh (off by default). Leaves deep in the crown
  get less light: a direct share of the darkening goes into the albedo, the rest into the indirect occlusion, and the
  transmission fades to a core value. The depth comes from a procedural crown ellipsoid (default) with a core size and
  an underside shade, or from a vertex color (SeedMesh: its vertex occlusion). `_CanopyCrown` and `_CanopyCrownSize`
  are DOTS instanced properties: Looga Instancing fits the crown to the submesh bounds of each tree part, and other
  renderers use the material values. Set Amount above 0 to turn it on. Bark and grass do not change.
- Add `VegetationCoveringField`, generic world covering layers for Looga foliage, for example moss or snow. Each
  of two layers has its own texture set, tint, amount, facing direction and angle, height band, noise breakup and
  region weights. A region mask texture (four channels over a world rectangle) decides where each layer grows.
  Materials opt in with **Covering** (`_LOOGA_COVERING`) and set a strength and tint for each layer. Covered parts
  let less light through. LoogaSoft/Foliage, Bark, Grass and the SeedMesh adapters support it.
- Add **LoogaSoft/Foliage/SeedMesh** and **LoogaSoft/Bark/SeedMesh**, adapter shaders for SeedMesh vegetation on the
  shared foliage passes. They read the SeedMesh texture set and occlusion formulas and map the SeedMesh vertex
  colours to the vegetation wind (R bend, G flutter). Foliage defaults match the SeedMesh look in URP: back faces
  keep the front normal (Mirror), subsurface blur is off and backlight transmission is 0.5.
- The shared foliage passes accept `LOOGA_FOLIAGE_WIND_MASK(color, positionOS)` and `LOOGA_FOLIAGE_VERTEX_COLOR`
  from an input file. The existing shaders compile to the same code.
- Breaking: Looga foliage uses one wind model. `VegetationWindField` and `VegetationInteractor` moved here from
  Looga Instancing (same script GUIDs, namespace `LoogaSoft.Lighting`). The vegetation wind, interaction and lighting
  HLSL moved to `Shaders/Foliage`. The **Looga/Terrain/Vegetation Lit** shader moved here from Looga Terrain.
- Breaking: removed `LoogaWindController`, `LoogaGrassInteractor` and `LoogaWind.hlsl`. Use a Vegetation Wind Field
  and Vegetation Interactor instead.
- Breaking: **LoogaSoft/Foliage**, **LoogaSoft/Bark** and **LoogaSoft/Grass** bend with the shared vegetation wind.
  The materials replace Wind Influence, Maximum local deformation and Interaction Bend Strength with trunk, branch,
  leaf, interaction and ground values. Existing materials get the new defaults. The shaders now carry the
  `LoogaInstanceDeformation` = `Vegetation` tag, and every pass computes the previous frame for motion vectors.
- Grass interaction pushes the whole plant from its pivot, like Vegetation Lit. The grass gust tint follows the
  travelling gust fronts of the wind field.
- Add the **Looga Impasto** renderer feature. It paints world-space brush strokes into the G-buffer normals,
  occlusion and smoothness of every opaque deferred material before Looga Lighting, without texture changes.
  Costs well under 0.1 ms at 1080p on an RTX 5080.
- Add **LoogaSoft > Graphics Pro > Impasto > Stroke Generator**. It paints tileable stroke sets with bristle
  grooves, end ridges and layered paint, and saves them as stroke textures. The package includes a default set.
- Add an **Impasto** section to Looga Lit materials. It paints object-anchored strokes in the material, so they
  follow moving objects and work in forward rendering. **Deep Impasto** adds parallax that displaces the
  material's textures with the paint. The Looga Impasto feature skips these materials through a stencil mask pass.
- Looga Shadows reads stored depth from the shadow atlas directly where textures and samplers are separate
  (Direct3D 11 and 12, Vulkan, Metal), instead of copying the atlas every frame.
- Looga Shadows estimates penumbra widths at half resolution and upsamples them with depth weights. With the
  removed copy, the shadow cost at 1080p drops from 2.2 to 1.2 ms at Ultra and from 1.2 to 0.7 ms at High.
- Looga Shadows fades shadows out across the edge of the last clipmap level, which can fall short of the shadow
  distance at the corners of the view, instead of ending them there.
- Looga Shadows culls casters up to twice the shadow distance toward the light, instead of half the depth range.
  Tall casters such as cliffs no longer lose the part of their shadow that a low sun throws far away. Shadow
  caster passes must clamp their depth onto the near plane, as the URP shadow caster pass does.
- Looga Shadows centres each clipmap depth box on the camera and makes it at least 2.1 times the shadow distance
  deep. Before, the box followed the view slice and kept the configured Depth Range, so with a low sun receivers
  fell out of their level and shadows appeared and vanished as the camera turned.
- Looga Shadows hands the finest clipmap level to the next one across a wide circle. Shadows of casters smaller
  than a texel of the next level, such as grass, now fade out with distance instead of ending along a square.

## 1.4.0 - 2026-09-27

- Add the **Looga Post Processing** Volume override and renderer feature. They contain bloom and tonemapping, and later post-processing effects.
- Add an energy-conserving compute bloom: Karis-average prefilter with a soft threshold knee, 13-tap downsample and 9-tap tent upsample in groupshared tiles, transient Render Graph textures, scatter, tint, and lens dirt.
- Add an FFT Convolution bloom mode. It convolves the thresholded image with a kernel texture or a physically based default glare kernel, with per-channel energy normalization and a cached kernel spectrum.
- Move tonemapping from the Looga Lighting renderer feature to the Looga Post Processing feature. Curve IDs, parameters, and defaults are unchanged.
- Add **Tools > LoogaSoft > Migrate Tonemapper To Post Processing** to convert Looga Tonemapper overrides and add the new feature to renderers.
- Breaking: the **Looga Tonemapper** override is obsolete and has no effect. Tonemapping requires the Looga Post Processing feature. Run the migration after the update.

## 1.3.9 - 2026-09-19

- Update Looga Instancing for the shared adaptive-quality contract.
- Retain native-resolution STP, motion, lighting, RVT, SVT, and custom shader behavior.
- Keep required readback, mip-write, and persistent-atlas operations on explicit RenderGraph passes.

## 1.3.8 - 2026-09-19

- Update Looga Instancing for forest HLODs, mapped uploads, compressed streaming pages, and APV budget coordination.
- Keep Graphics Pro lighting, RVT, SVT, and custom shader contracts unchanged.

## 1.3.7 - 2026-09-19

- Update Looga Instancing for pooled gameplay proxies and relightable impostors.
- Keep custom shader, wind, RVT, and SVT contracts compatible with source and impostor LODs.

## 1.3.6 - 2026-09-19

- Update the shared Looga Instancing dependency for hierarchical visibility and super-batching.
- Keep custom shader, wind, RVT, and SVT contracts unchanged for generated terrain details.

## 1.3.5 - 2026-09-19

- Update the Looga Instancing dependency for camera-scoped shared visibility.
- Keep Graphics Pro materials and foliage ready for the common visibility service.

## 1.3.4 - 2026-09-19

- Update the shared Looga Instancing dependency for deterministic prototype identities and world-cell metadata.
- Keep Graphics Pro lighting, RVT, SVT, and shader-profile ownership unchanged; later visibility passes can consume the shared registry without duplicating authored data.

## 1.3.3 - 2026-09-19

- Preserve the stencil attachment while clearing it in the D3D12 native render pass.
- Allow builds without an active Looga Lighting feature when Graphics Pro is installed only for its other systems.

- Use the shared Looga Instancing dependency without depending on Looga Terrain.
- Add an SVT instance material profile with owned registry leases and BRG feedback submission.
- Complete standard instance-ID, depth-normal and motion paths in the custom shader template and SVT material.
- Initialize custom lighting outputs and bound attenuation-curve indexing to remove first-party shader warnings.
- Qualify native/BRG surface, normal and motion output across supported lighting and material variants in Forward+ and Deferred+.

- Add optional mesh streaming virtual texturing with offline, independently compressed texture tiles.
- Add bounded GPU residency, asynchronous reads, visible-pixel feedback, mip fallback, and inspector diagnostics.
- Add an opaque SVT material with normal and mask channels, depth, normal, shadow, and feedback passes.
- Keep Looga Terrain and both existing runtime surface caches independent of the new streaming module.

- Release dead-camera RVT storage and empty moving-writer spatial cells.
- Capture one stable LOD per group and refresh tracked skinned writers each update.
- Add camera lifetime, spatial-index and LOD admission regression checks.

- Retain a spatial index for mesh capture, reject draws outside dirty regions, and reuse shared material copies.
- Scroll clipmaps through persistent scratch storage and redraw exposed strips or explicit dirty rectangles.
- Add a moving-writer component and bounded refresh APIs; keep conservative full-refresh fallbacks.
- Align mesh capture with terrain atlas coordinates and verify partial/full capture equivalence.
- Benchmark the current 37-terrain world in a separate Deferred+ player with both caches.

- Preserve generated lighting shader passes whose profile is encoded with fixed defines.
- Release indirect-lighting fallback buffers at player shutdown.
- Validate both surface caches with MicroSplat blending, MicroVerse roads and vegetation, and RAM water in an isolated Editor and Direct3D 12 player fixture.

- Add an opaque surface-blend receiver with URP forward lighting, depth, normals and shadows.
- Exclude receiver-only materials from generic cache writes.
- Restore the unconverted camera projection after capture to preserve normal scene drawing.
- Clamp quadrant sampling and preserve float precision while decoding surface height.

- Replace viewing-camera culling changes with bounded mesh collection and explicit draws per cache rebuild. Exclude native vegetation from capture to avoid a Unity player crash.
- Correct capture view handedness and depth ordering so the highest surface wins.
- Add optional native terrain writers and a MicroSplat page-producer adapter in Looga Terrain.
- Refresh clipmaps on native terrain height and texture notifications.
- Preserve common-material masks and add explicit custom-mask opt-in.
- Verify four-quadrant atlas data, page persistence, Scene/Game cameras and Forward camera stacks.
- Add capture-volume, depth-order and page-boundary regression tests.

## 1.3.2 - 2026-09-10

- Bind persistent runtime virtual texture atlases through their `RTHandle` objects so shader consumers retain valid cache textures across RenderGraph frames.
- Expand camera culling to the largest RVT clipmap during capture and restore the original culling matrix after rendering.
- Disable incompatible GPU instancing for the generic RVT override shader to prevent terrain instance-property warnings.

## 1.3.1 - 2026-09-10

- Give each runtime virtual texture clipmap its own RenderGraph renderer list.
- Preserve persistent atlas contents when a cache rebuild is not required.

## 1.3.0 - 2026-09-10

- Add a URP RenderGraph runtime virtual texture renderer feature.
- Add four packed and texel-snapped surface clipmaps.
- Keep a persistent cache for each camera and rebuild it at page boundaries.
- Add explicit every-frame and request-driven cache refresh paths.
- Store albedo, normal, height, smoothness, metallic, coverage, and a custom mask.
- Add the shared HLSL receiver contract and focused clipmap math tests.

## 1.2.0 - 2026-09-10

- Add separate renderer-default attenuation profiles for point and spot lights.
- Keep the shared renderer-default profile as the upgrade-safe configuration.

## 1.1.0 - 2026-09-10

- Add global and per-light attenuation modes for Looga real-time lighting.
- Preserve URP attenuation as the default for existing projects.
- Preserve URP spot, cookie, layer, shadow, and ambient-occlusion behavior.
- Add CPU evaluation and focused editor tests for attenuation modes.
