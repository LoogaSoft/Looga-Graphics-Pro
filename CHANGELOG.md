# Changelog

## Unreleased

- New: `LoogaGpuMemory.KeepOnCard` keeps a large texture on the graphics card when all programs together need more memory than it has.
- Changed: dense plants draw faster as virtual geometry (Kubera World at 4K: 0.2 to 0.9 ms less for each frame). The camera sends a cluster to
  the compute raster by its longest triangle edge and not by the size of its box, and the compute raster for opaque triangles is faster. New:
  `VgCameraRenderer.SoftwareEdgePixels` (32; 0 gives the old rule). Stored mesh data gets the edge lengths at its first load, without a new build.
- Changed: the voxel bricks of far plants draw faster in the camera, because the compute raster tests only the pixels with their center in the
  box of a brick.
- Changed: `VgCluster.TriangleCount` is a property of the new field `VgCluster.TriangleWord`, which also holds `VgCluster.LongestEdgeSteps`.
- Fixed: the opaque leaves of a cut-out material took the alpha test in the compute raster, which cost time for the same picture.
- Fixed: the first save of a new instance set or painted area wrote all its data into the scene file as text.
- Fixed: Looga Instancing drew nothing with materials of `LoogaSoft/Grass`, because the shader had no properties for the newer shared foliage
  values. `LoogaSoft/Foliage Voxel` also has them all now, so the voxels of a far tree take its hue shift and desaturation.
- New: the quality group Terrain (`LoogaQualityGroup.Terrain`) for the look of the ground.
- Fixed: the draw distance had no effect on single objects and trees that virtual geometry draws. They now stop at their distance, and so do
  their shadows. New: `VgInstance.ViewDistance`.
- Fixed: the shadow distance had no effect on single objects and trees that virtual geometry draws. New: `VgInstance.ShadowDistance`. A scene with
  a shadow distance shorter than its draw distance now loses the shadows between them: raise the shadow distance to keep them.
- Fixed: with ray-traced sun shadows, small plants with a shadow distance shorter than their view distance could lose all their shadows or keep
  them at every distance. A new shadow distance now also reaches the loaded small plants, and 0 turns their shadows off.
- New: `LoogaShadowGround.SetLowering`. A terrain with displacement puts the ground of the sun rays and the global illumination below its bumps.
- Changed: the shadow distance of a prototype (`InstanceQualitySettings.ShadowDistance`) replaces the shadow distance of its renderer, as its view
  distance already does. Before, the shorter one applied, so a longer shadow distance had no effect.
- Changed: the canopy sky occlusion follows the first game camera on the screen when the scene has no main camera.
- Removed: `TilesPerFrame` and `Observer` of `CanopySkySettings`, and the same settings of `CanopySkyOcclusion`. Four tiles update in each frame,
  and the occlusion finds the camera by itself.
- New: `InstanceSet.SetDistances` changes only the draw distance and the shadow distance of a set.
- New: `VegetationWind`, `VegetationGrades`, `VegetationCovering` and `CanopySkyVisibility` with their settings classes. Any component can own these
  world features, for example the Looga Terrain component. `VegetationWindField`, `VegetationGradeField`, `VegetationCoveringField` and
  `CanopySkyOcclusion` stay for scenes without one. Their settings do not change.
- New: `WorldFeature`, the base of a feature that sends its values to all shaders. One feature of each type applies at a time.
- Changed: the constants of the canopy field are in `CanopySkyVisibility`.
- New: the setup window (Window > LoogaSoft > Setup). It checks the project, the renderer and the open scene, and sets up what is missing with
  one button. It keeps the choices of the project. It opens by itself one time in a project that is not set up. `LoogaSetup.ApplyAll` does the
  same from a script, and `LoogaSetupProvider` lets another package add lines.
- Fixed: ray-traced sun shadows had bright specks in thin plants, mostly while the camera moved and with an upscaler. A pixel that loses its
  surface now finds the shadow of the last frame in the pixels around it. The filter takes 8 samples in place of 4.
- Fixed: global illumination does not run with Direct3D 11, where it could stop the graphics driver.
- Fixed: the package did not compile in a project without Unity's VR module.
- Fixed: with Unity 6.3, the lighting pass drew nothing on solid surfaces, because one compute shader did not compile.
- New: the material `Looga Sky` for the skybox of a scene.
- New: placed objects draw as virtual geometry by themselves (`VgPlacedObjects`), with no component and no list. An object qualifies with the
  project rule (Project Settings > LoogaSoft > Virtual Geometry) and materials that virtual geometry can draw; all others draw as before. LOD
  groups join as one object. An object that moves in Play mode draws normally until it rests. Draw Placed Objects of the renderer feature turns
  it off for the project, an Instance Virtual Geometry component with the mode Off for one object.
- New: `VgMeshes.TryGetOrQueue` builds the missing data of a mesh in the background in the editor.
- New: a tool that fills a saved mesh again and calls `EditorUtility.SetDirty` gives placed objects the new shape, without an import.
- New: two shader tags for virtual geometry materials. `VgSolid` keeps a masked surface as triangles at every distance (no voxels).
  `VgUv1Step` sets the largest rounding step of the second UV set.
- New: `LoogaMemory` and `LoogaArray` keep large data of the Looga tools outside the script memory. After a script reload they free what the
  old scripts left, and name its owner in the console.
- Fixed: in a world with many instances, the script memory of the editor grew by about 33 MB at every second or third script reload.
- Changed: the wind lists, the chunk, range and upload lists of `VgScene`, and the transforms and colors of Looga Instancing are also outside the
  script memory. New: `LoogaList`, a list for such data.
- Changed: `VgMeshData.Clusters` is a `VgClusters`, which keeps the cluster records outside the script memory (Kubera World: 54 MB). It reads as
  an array. The upload of a mesh makes no script copy of the records.
- Fixed: one mesh with wrong data stopped all virtual geometry. Now only this mesh does not draw (or keeps its coarser levels), and one error
  names its materials and one place where it is used.
- Fixed: a paged mesh with voxel clusters of large voxels stopped all rendering with an error ("Word ... is outside the ... words").
- Fixed: without the Looga Lighting feature, the lights of URP did not light the virtual geometry (only ambient light).
- Fixed: Upscaling Mode wrote the values of DLSS and FSR 3 into the URP asset, so the editor could save a choice of the Graphics Options window
  into the project. The asset now has these values only while URP draws, and the values of the project at all other times.
- New: Start Quality in the quality table (`LoogaQualityTable.StartQuality`): the quality of the project before a player chooses one. The table
  is then the only place for these settings. The same fields of the Looga renderer features and scene components are read-only, with a button to
  the table. None (default): the renderer asset and the scenes give the settings, as before.
- New: `GraphicsOptionFieldAttribute` marks a serialized setting that a graphics option also sets, so the editor can lock it.
- New: a note in the inspector of the URP asset shows which of its settings Looga replaces, and when URP still uses them.
- New: Texture Detail also sets the size of the textures that repeat over large surfaces, such as ground, rock and moss (`SurfaceTextures`).
  They do not stream, so they had the full size at every quality. A texture joins with the mipmap limit group "Looga Surfaces" in its import
  settings. Full is the same picture as before; Half and Quarter give them half the width and height. Kubera World: 566 MB less graphics
  memory at Low and Medium.
- Changed: the Graphics Options window shows the settings for players below plain headings, without foldouts, and always shows the level that
  applies. A `*` marks a level that is not the project setting. The developer options have topics and a search, and are split into those that
  change the picture and those that change only the speed. The quality table is a second tab.
- Changed: more options are settings for players with their own level (`ForPlayers`): shadows, foliage, texture detail, global illumination,
  reflections, effects and post processing. An overall quality sets them all. The quality levels set the same values as before.
- New: `LoogaGraphicsOption.ShownLevel`, `IsChanged` and `WithProjectLevel`, `LoogaGraphicsOptions.ChooseLevel` and `TryGetProjectQuality` for menus.
  `TryGetOverallQuality` now also finds the quality when the project settings give the levels.
- Changed: Soft Shadow Ray Steps follows Soft Shadow Rays. Tree Shadow Motion, Fast Movement Shadows and Moving Shadow Error are developer
  options, because all quality levels had the same value. Matched Wind Distance is an option of its own, before a level of Tree Wind Distance.
- Changed: the cells of the global illumination cache use a quarter of the graphics memory, with the same light: 20 MB, before 81 MB. A cell keeps
  its patch in 16 bits, and the same value marks a cell while a thread makes its patch. The cache has room for 65,534 patches, before 65,536.
- Changed: an instance renderer frees the storage of its meshes while virtual geometry draws the instances in all views (after 300 frames).
  Virtual geometry has its own copy of the instances. The storage comes back for a camera without virtual geometry in the same frame, and
  for the shadows of a light without virtual geometry shadows in the next frame. Kubera World: 134 MB less graphics memory.
- Changed: the lists of the shadow maps are freed when no shadow map was drawn for 300 frames, for example while the ray-traced sun shadows
  give all shadows (`VgShadowCaster.ReleaseUnused`). A view of an instance renderer without a cull for 300 frames frees its lists too. Before,
  they stayed after each load until the end of the session. They come back with the next shadow map or cull. Kubera World at 4K:
  420 MB less graphics memory, with the same picture.
- Changed: a load does more of its plant and rock work in parallel, with the same results: the records of the instance chunks (`VgScene`) and
  the placement boxes of the first texture streaming update. The collider copies of an `InstanceSet` start at their final place; before, they
  all started on one point. Kubera World, with the change of the stamp textures in Looga Terrain: 1.1 s less for each script reload.
- Changed: a load builds the streaming page layouts of its virtual geometry meshes in parallel (`VgPageLayout`), with the same pages.
- Changed: the editor keeps the decoded skeleton data of the plant wind over a script reload (`VgWind`). It decoded all vertices of each
  tree again after each reload. A changed mesh or skeleton is decoded again. Kubera World: 0.5 s less for each script reload.
- Changed: `InstanceSet` reads each shader only once when it builds its renderer, and the first batch of an empty renderer counts its world
  cells directly. Kubera World: 0.3 s less for each script reload.
- Changed: the editor keeps the measured UV densities of the texture streaming over a script reload (`MeshUvDensity`). It copied each mesh without
  Read/Write from the GPU again after each reload. A changed mesh is measured again. Kubera World: 2.2 s less for each script reload.
- Changed: the canopy sky occlusion keeps its placement lists in native memory and reads the placements with Burst jobs
  (`CanopySourceJobs`). A load reads them many times. Kubera World (177,000 placements): one read 250 to 13 ms, a load 2 s less, and no lists of
  some 40 MB in the script heap for each read.
- New: the quality group Upscaling. Low draws 59 % of the width and height (Balanced), and AMD FSR 3 makes the full picture (`LoogaUpscaling`). High draws
  all pixels. The option also has the modes Quality (67 %) and Performance (50 %). It needs Unity 6.7, Direct3D 12, the package `com.unity.modules.amd`, and
  FSR 3 in the upscaler list of the URP asset. Kubera World, Low at 1080p (RTX 5080), whole GPU frame: 5.3 to 4.1 ms, with the change below.
- Fixed: with FSR 3 or STP, the ground, the plants and the rocks shaded each pixel, and the light from the last picture was missing. The
  finished picture of the upscaler is now kept for the next frame (`LoogaUpscaledPicturePass`, 7 MB at 1280 x 720 pixels). Kubera World,
  Low at 1080p with FSR 3 Quality (RTX 5080): 0.05 to 0.2 ms less GPU time.
- New: NVIDIA DLSS for the option Upscaling. It is the default on RTX cards, and all other cards use FSR 3 (`LoogaUpscaling.Preferred`).
  It uses model K in all modes, because the default model of Performance costs about twice as much on RTX 20 and 30 cards. It
  needs Unity 6.7, Direct3D 12, the package `com.unity.modules.nvidia`, and DLSS in the upscaler list of the URP asset. Kubera World, Low at 1080p
  (RTX 5080): 0.48 ms, FSR 3 0.21 ms, with 8 to 18 % less flicker than FSR 3.
- New: players choose the upscaler and its mode (Automatic, Ultra Performance, Performance, Balanced, Quality, Native, Off). Low uses Automatic:
  Performance with DLSS, Balanced with FSR 3. A menu shows these options with `LoogaGraphicsOptions.GetPlayerOptions` and
  `LoogaGraphicsOptions.ShowsLevel`. `LoogaGraphicsOption.ForPlayers` makes an option a setting for players, and `SaveChoices` saves it.
- New: the option Low Latency for players (`LoogaLatency`, folder Latency): NVIDIA Reflex Low Latency (GeForce 900 and newer) and AMD Radeon
  Anti-Lag 2 (RX 5000 and newer). The game waits before it reads the input, so finished frames do not wait for the GPU. The default is
  On. It needs a Windows build with Direct3D 12. Other cards do not show the option. Test program without Unity (RTX 5080, GPU-bound):
  12.6 to 5.1 ms from the input to the finished picture, with the same frame rate. Anti-Lag 2 was not tested on an AMD card.
- Changed: with DLSS or FSR 3, URP does not sharpen the picture again (the sharpening of the TAA of the camera). It made the grid of the drawn pixels
  visible.
- Changed: with a temporal upscaler, the pattern of the soft shadow rays moves in each frame (`LoogaShadowRendererFeature.MovesRaysWithUpscaler`).
  With few rays, DLSS showed the still pattern as a fine grid. The cost is the same.
- New: the option Cloud Detail in the quality group Effects (`LoogaSkyCloudsRenderer.FastRays`). Low takes longer steps through the clouds and
  updates their shadows and their light in the sky in turns. Kubera World at 1280 x 720 pixels (RTX 5080): 0.1 to 0.2 ms less GPU time.
- Changed: the shadow culling of the instance renderers leaves out the objects whose shadows are stored in all shadow levels that see them. They
  drew nothing before, but the GPU still visited them. The same shadows draw. Kubera World at Low (RTX 5080): 0.07 to 0.15 ms less with
  a still camera, up to 0.13 ms less with a moving camera.
- Changed: the cluster selection of virtual geometry uses fewer dispatches. A dispatch of the hierarchy traversal of one view visits three
  node levels, and the selection steps write the arguments of the candidates and start the masked raster bins. The same clusters draw. Kubera World
  (RTX 5080): 0.36 to 0.29 ms at Low.
- Changed: the voxel bricks of virtual geometry draw faster in the cameras. The pixel rays are prepared once for each brick, the pixels need no
  integer division, and the bricks of plants at rest write no wind placement. The same bricks draw. Kubera World (RTX 5080): 0.31 to
  0.25 ms at Low, 1.24 to 0.95 ms at Ultra.
- Added: the graphics option Plant and Rock Detail (group Foliage, `VgCameraRenderer.TriangleErrorScale`). At Low, the triangle clusters of
  the cameras can be wrong by 4 pixels in place of 1. The voxel clusters do not come nearer, so no cubes show. Kubera World (RTX 5080):
  0.05 ms less at the river, 0.03 ms less in the forest.
- Changed: the virtual geometry selection of a camera leaves out hidden plants earlier, as the instance hierarchy of Unreal Nanite. The
  main pass tests the box of each range and instance chunk against the last depth pyramid. The post pass tests the hidden ones and the hidden
  instances against the new pyramid before it visits their clusters. Large ranges are culled in parts of 64 instances. The same clusters draw.
  Kubera World (RTX 5080): 0.46 to 0.31 ms at Low, 0.53 to 0.39 ms at Ultra. `VgViewStatistics.DeferredInstances` now counts the instances
  of the post pass that are visible.
- Changed: the wind of virtual geometry plants works only on the plants near the camera. Each frame it visited every wind instance of the
  world, and all grass patches in which a move could cover one pixel, also past the distance at which they rest. The motion is the same.
  Kubera World, 455,073 wind instances (RTX 5080): 0.19 to 0.06 ms at Low, 0.17 to 0.07 ms at Ultra, and 12 MB less GPU memory.
- Changed: the tonemapping of a game camera writes the screen itself, in place of a copy by URP after it (`LoogaCombinedPost.WritesToScreen`,
  developer option Direct Screen Write, Unity 6.7). URP still copies when it has a final pass (FXAA, the sharpening of its TAA, and thus
  FSR 3 with that sharpening), for HDR output, and for captures. Set it to false for a render pass that reads the camera color after the
  tonemapping, and for backdrop filters of UI Toolkit. Kubera World, Ultra at 4K (RTX 5080): 0.10 to 0.13 ms less GPU time.
- Changed: the local exposure reads a quarter of the pixels also without the combined pass, for example with FSR 3. Kubera World, Low at
  1080p (RTX 5080): 0.033 to 0.020 ms.
- Changed: the menu commands of the package that were in Tools > Looga and Tools > LoogaSoft are now in LoogaSoft > Graphics Pro.
- Removed: the menu commands for the shadow validation scene. Call `LoogaShadowValidationSceneBuilder` from an Editor script.
- Changed: a script reload wakes the instances up faster. Instances are added and uploaded in batches on all cores
  (`InstanceRenderer.Add` with arrays), and the virtual geometry scene registers them in batches. The virtual geometry
  data that was in use before the reload is read ahead on threads.
- Fixed: colour variants of a tree with the same mesh replaced the virtual geometry data of each other in the editor cache,
  so each prefab read its file again and kept its own copy in memory. Files with equal data now share one copy.
- Fixed: the script memory of the editor grew by about 0.5 GB or more in many script reloads and stayed until a restart. Each virtual
  geometry file was read as one block. The files are now read in parts of 1 MB. This removed only a part of the growth.
- Fixed: the script memory of the editor still grew by about 0.4 GB in each script reload. The large streams of `VgMeshData`, the instance
  records and the upload buffer are now outside the script heap (`VgWords`). Kubera World: no growth in 14 reloads, and 0.9 GB of script
  memory in use in place of 2.6 GB. Unity then collects garbage more often in a script reload (Kubera World: 0.9 s). The change below
  and the changes in Looga Terrain remove that time again.
- Changed: a script reload no longer makes a list of 24 MB with the bounds of all new virtual geometry instances. `VgScene` keeps the first 64
  bounds and the union of all of them. The change reports are the same.
- Changed: `InstanceSet` makes space for all placements of a prototype at once when it builds. Before, the storage grew with each entry
  of the same prototype, and each step left the old arrays as garbage.
- Changed: `VgMeshData.Positions`, `Attributes`, `AttributeRanges` and `Triangles` have the type `VgWords` in place of `uint[]`. An array
  converts to `VgWords` (a copy). The file format is the same.
- Fixed: each script reload left the specular energy texture of the lighting in memory.
- Changed: virtual geometry prepares the wind data of a plant on all processor cores. The data is the same. Kubera World: the freeze after a
  script reload falls from 20 to 11 s.
- New: Looga Sun Rays gives the sun shadows of water surfaces and of transparent particles. One ray for each 2 x 2 pixels of the water, and
  a grid of rays around the camera for particles. `LoogaSunRays.RecordSurface` takes the depth of the water surface.
- Changed: a camera draws no shadow maps for the sun when the rays give all sun shadows. The maps return for volumetric fog, for a card
  without ray tracing and for each reader in `LoogaShadowPageReaders`. Kubera World at 4K in the editor (RTX 5080), whole camera: 0.3 ms
  less GPU time while the camera stands and 0.7 to 0.8 ms less while it moves, and 0.6 to 3.0 ms less CPU time.
- New: LightSwarm shows the light of lamps through thin leaves and grass, with the lamp shadows. The choice of the lamps counts this light. A
  leaf that is not virtual geometry or procedural grass gets this light from the usual lamp loop, without lamp shadows.
- Changed: LightSwarm costs less where no lamp reaches the surfaces. Its shading skips the parts of the screen without picked lights, and
  the deferred lighting uses its short shader there. The picture is the same. Kubera World at 4K in the editor
  (RTX 5080), outside views with 25 to 34 lamps inside the rock: the cost falls from 1.1 to 0.3 ms GPU time.
- Changed: virtual geometry draws triangles of more than 4 pixels with the hardware raster (before 16 pixels). Plant edges change in less
  than 0.01 % of the plant pixels. Kubera World at 4K in the editor (RTX 5080), whole camera: up to 0.3 ms less GPU time, most in dense
  jungle.
- Changed: the deferred lighting sorts the screen into tiles of 16 x 16 pixels. A short shader lights the tiles with only common surfaces and
  no local lights. The full shader lights the other tiles, for example with skin, lamps or materials that are not from Looga. The picture is
  the same. Kubera World at 4K in the editor (RTX 5080), whole camera: 0.2 to 0.3 ms less GPU time.
- Changed: a tree whose real leaves have more than 4.5 million triangles gets simpler leaf outlines until it fits. Before, a tree with more
  than 6 million triangles kept cut-out leaf cards, which do not become voxels before a very large distance. Such a tree builds again once.
  Stored trees with real leaves do not change. The limit is lower because a build of 5.3 million triangles needed more than 14 GB of memory.
- Changed: the build of a plant with real leaves needs about half of the memory. The ray samples of the voxel bricks are in memory for a
  limited number of voxels at a time, and their memory goes back to the system after each step. The builder does not reserve room for new
  vertices at the start. The result is the same. A plant with 1 million triangles needs 2.3 GB at most (before 4.9 GB) and 56 s (before
  48 s). A tree with 3.9 million triangles needs 4.7 GB.
- Changed: the ray-traced sun shadows (Looga Sun Rays) send one ray, not four, for a pixel near a shadow edge that is itself in full light or
  full shadow. The grain and the flicker stay the same. Kubera World at 4K in the editor (RTX 5080), whole camera: 0.1 to 0.35 ms less GPU time,
  most in dense jungle.
- Fixed: the canopy sky occlusion moved to the world origin when only a capture or preview camera rendered and the Game view had not
  rendered before. The crowns and the ground below them were then too light in that picture.
- Fixed: in the editor, an import of any shader changed the look of the plants until the next script reload. The grouped plant shading lost
  its shader keywords, so moss, mask maps and leaf backlighting were off.
- Fixed: gray virtual geometry in the Scene view after a scene load or a player build. The load destroyed two small helper textures of
  the shading (`_VgShadeBins is not set`).
- New: reflections on smooth solid surfaces (`LoogaReflections`), on by default with the global illumination and hardware rays. The method
  is that of the Lumen reflections in Unreal Engine 5.8: a ray looks at the picture of the last frame, then it goes into the ray scene of
  the global illumination. The rays of near pixels, a history of 12 frames and a filter make the light calm. Surfaces with a roughness of
  0.4 or more keep the reflection of the sky, and thin leaves from 0.2. Quality option Solid Reflections in the group Reflections: Off
  (Low), Half (High), Full. Different from Unreal: the history follows the mirror image also on round surfaces, the hits have one color
  for each part of a mesh, and the reflections end at the distance of the objects in the ray scene.
- New: `LoogaGiReflections` lets a reflection pass send hardware rays into the ray scene of the global illumination. The water of Looga
  Terrain uses it. The light at a ray hit is now in `LoogaGiHitLight.hlsl`, which the global illumination itself also uses.
- New: ray-traced shadows of the sun (Looga Sun Rays, `LoogaSunRays`), on by default. The method is that of MegaLights in Unreal Engine
  5.8: four rays for each block of 2 x 2 pixels at a shadow edge, one ray in the other places, a history of 12 frames and a filter. The
  soft edges have less grain than the filter of the shadow pages. Quality option Ray-Traced Sun Shadows in the group Shadows: Off (Low),
  2 Rays (Medium), 4 Rays (High). The rays need ray tracing hardware. On another card, the shadow pages draw all shadows as before, and
  the option shows that the card does not support it. Fog, water and other transparent surfaces still read the shadow pages, which have
  2048 texels for each level while the rays are on. The ray data loads in the background around the camera, and is built again only after
  a change. Moving renderers and skinned meshes have a small structure of their own. The rays see a cut-out material as solid.
  Kubera World at 4K in the editor (RTX 5080), mean of five places, whole frame, against the shadow pages: 4 rays take 0.5 ms more GPU
  time with a still camera and 0.1 ms more while it walks, 2 rays the same time and 0.4 ms less. The camera takes 0.2 ms (still) and
  1 ms (walking) less CPU time. In a built game on a flight of 6.2 km, 4 rays take 0.3 ms less GPU time and 0.3 to 0.8 GB more
  graphics memory (the counter of the card and that of Unity).
- Fixed: the reflections on solid surfaces could ask for more than 65,535 groups on one axis, the limit of Direct3D, when more than half
  of a 4K picture is smooth. An RTX 5080 did the work anyway, but another card may not. The groups now run in rows of 256.
- Changed: the smoothing of the ray-traced sun shadows (Looga Sun Rays) skips parts of 8 x 8 pixels where all rays agree and the last
  result was already full light or full shadow. The picture stays the same. Kubera World at 4K in the editor (RTX 5080), whole camera,
  while it walks: 0.4 to 0.6 ms less GPU time in open places and 0.1 ms less in thick jungle. Different from Unreal, which skips only
  the parts without a surface.
- Changed: Looga Sun Rays sends no rays from surfaces that face away from the sun and let no light through. The sun gives them no light.
  Leaves keep their rays, and so do all surfaces with the Minnaert, Overwatch or Custom lighting model, which can light them. The picture
  stays the same. Kubera World at 4K in the editor (RTX 5080), five places: 0.01 to 0.09 ms less GPU time.
- Fixed: plants went missing from the ray data of the sun after each move of the camera. Unity gives a new list that is equal to an old one
  the same handle, so the old lists now go before the new ones come.
- Fixed: the graphics memory of Looga Sun Rays grew while the camera moved, by about 3 GB on a flight of 6.2 km. Unity keeps the memory of
  each different size of a ray tracing structure. The structure now has room for a multiple of 65,536 instances, as Unreal rounds it to
  8,192, and gets smaller only below half.
- Fixed: large shadows were missing for about 1.5 s after the start, because the rays began before all plants were there. The shadow
  pages now draw until the plants of a new place have loaded, for 6 s at most.
- Fixed: long frames while the camera moved with Looga Sun Rays. One background thread now makes the new meshes of the ray data. All
  threads still work for the first ray data.
- Fixed: one long frame when the rays of Looga Sun Rays took over from the shadow pages, at the start and after a camera jump. The ray data
  of all new meshes was built in that frame. It now builds in each frame of the loading, up to 400,000 triangles, as Unreal limits the
  builds of its Nanite ray data. The textures come during the loading too, and the world is built 4 frames before the rays start. Kubera
  World at 4K in the editor (RTX 5080), still camera: the longest frame of the change takes 23 to 28 ms, before 53 to 65 ms.
- Fixed: soft shadows of Looga Sun Rays had fine diagonal stripes that moved. The rays now take their directions from blue noise, as
  MegaLights in Unreal does (`BlueNoiseVec2`). Before, they used interleaved gradient noise, which has diagonal lines.
- Fixed: false dark blocks from Looga Sun Rays on ground that the camera sees from the side, which came and went as the camera moved. The
  part of the rays on the screen now also reads the depth between the pixels, as Unreal does. 0.02 ms more GPU time at 4K (RTX 5080).
- Fixed: soft shadows of Looga Sun Rays had grain, mostly while the camera moved. All pixels of a soft edge now keep the full history of 12
  frames, and the filter works in the whole edge. Before, pixels whose new rays reached the sun kept 2 frames, which also made soft edges
  a little too bright. In a test on a wall, the grain is 69 % less while the camera moves, for about 0.01 ms GPU time at 4K (RTX 5080).
- Fixed: the shadows of Looga Sun Rays changed after the camera stopped, and their shape depended on the way to a place. Each plant mesh
  now has one shape in the ray data at all distances, as the fallback mesh of a Nanite mesh in Unreal, so a shadow does not change with the
  camera. Before, the ray data took a level of detail for each distance, and a large plant near the camera got its own mesh. Kubera World
  at 4K in the editor (RTX 5080): the build of the ray data while flying takes 0.6 to 0.7 ms, before 1.1 to 1.3 ms. The rays take 0.14 ms
  less to 0.17 ms more. The ray data needs 120 to 270 MB more graphics memory.
- The rays of Looga Sun Rays start sooner at a new place, because no new plant meshes load there. The search for plants runs up to every
  0.15 s at a new place, before 0.5 s, and plants that come late join the ray data as they arrive. Kubera World in the editor (RTX 5080):
  after a jump of 730 m the rays start after 0.35 to 0.65 s, and after 1.2 s for the first jump.
- The ray data of the global illumination is no longer compacted. Unity shares the data of a mesh between all ray tracing structures, and
  the compaction moved it while another structure still used the old place, which stopped the GPU.
- A graphics option can say that the computer does not support it (`LoogaGraphicsOption.IsAvailable`). The Graphics Options window then
  shows this, and the option cannot be changed.
- The software raster of virtual geometry (small triangles and voxel bricks) writes the visibility texture itself, as the 64-bit
  visibility texture of Unreal Nanite. Before, it wrote a buffer of its own that a full-screen draw merged into the texture. New developer
  option Shared Plant Target (`VgCameraRenderer.SharedRasterTarget`, on by default). It needs Direct3D 12 and 64-bit atomics on textures.
  A small dispatch tests this at the start, and other GPUs keep the buffer. The picture is the same. The buffer (8 bytes per pixel, 66 MB
  at 4K) is not needed. Kubera World at 4K in the editor (RTX 5080), six places: about 0.13 ms less GPU time.
- While the shadows of nearby plants stand still, no plant counts as a moving shadow caster (`VgCameraRenderer.StillShadowDistance` 0.01 m,
  before 1 m). Before, the plants within about 11 m of the camera still drew their shadows each frame, and stored shadows drew again when a
  plant came nearer or went away. Unreal also keeps plants without shadow motion in the stored shadows. These near shadows now have the full
  detail of the stored shadows, so they can look a little darker. Kubera World at 4K in the editor (RTX 5080), five places with many
  plants: about 0.3 ms less GPU time for the shadows while the camera moves (0.07 to 0.56 ms).
- The shadows no longer make one very long frame after a long flight. All shadow levels took a new depth and redrew when the camera had
  moved 21 % of the shadow distance along the light. The depth box of a level is now 5.25 times the shadow distance (before 2.1), so a
  level keeps its depth until the camera has moved the full shadow distance. Unreal also gives its levels a very deep box
  (`r.Shadow.Virtual.Clipmap.ZRangeScale`). The shadows look the same. Kubera World in the editor at 4K: the longest frame of the first
  640 m of the survey flight takes 62 ms, before 227 ms. The deeper box can hold more terrain. In a built player at 4K, a frame of the
  survey flight took about 0.45 ms more GPU time, because a 51 km background terrain far below the ground was drawn into the shadows.
  With shadow casting off for that terrain, the extra time is almost zero.
- The texture streaming update calculates the distances and the wanted mips on a worker thread, as Unreal does
  (`FRenderAssetStreamingMipCalcTask`). The main thread copies the values of the draws before it and writes the requests after it, so the
  requests of a camera cut come one or two frames later in a player. Edit mode still updates in one frame after a cut. The requested mips
  are the same. `TextureStreamingStats.UpdateMilliseconds` and `PeakMilliseconds` are now main thread times. Kubera World in the editor:
  about 1.3 ms of main thread time for each update, before 2.0 ms.
- The texture streaming update no longer makes one long frame four times per second. It measured the distance to every placement box (430,000
  in Kubera World) for each view. The boxes now have blocks of 64 with a common box, and the search skips the blocks that are too far away.
  The update also continues over about five frames, as in Unreal (`r.Streaming.FramesForFullUpdate`). A camera cut still updates in one
  frame. The requested mips are the same. `TextureStreamingStats.PeakMilliseconds` is now the most time in one frame. Kubera World in the
  editor, flight at four places: the longest frame of the update takes 0.9 to 1.5 ms, before 8.8 to 10.4 ms.
  Built game at 4K, whole survey flight: 69.7 fps, before 67.7. Frames over 20 ms: 1.4 %, before 5.8 %.
- New developer option Shared Plant Jobs (`VgCameraRenderer.ManyMaterialJobs`, on by default): one shading job takes the
  pixels of all leaf or bark materials with the same shader variant. As in the bindless shading of Unreal Nanite, all 64 pixels of a
  shading group have one material, its values come from a constant buffer, and triangle and voxel pixels get their own, smaller shaders.
  The textures come from a permanent texture list on the GPU (`LoogaBindlessTextures`, plugin `looga_bindless`). It works on
  Windows with Direct3D 12, in the editor and in a built game, with the plugin in the project's own folder (import settings: Load on
  startup, Editor and Windows x64). The editor needs a second start with it. In all other cases, and after any problem, each material has
  its own job as before, and a build without the plugin leaves the shaders out. Kubera World at 4K (RTX 5080), four views, whole frame:
  0.28 to 0.37 ms less GPU time and 0.9 to 1.0 ms less CPU time in the editor, 0.25 to 0.55 ms and 0.4 to 0.6 ms in the built game.
- The compute shading of virtual geometry has the code for assembly parts only while a scene has an assembly mesh (keyword
  `LOOGA_VG_ASSEMBLIES`, set by `VgComputeShading`). Before, that code made every pixel slower, also in scenes without such meshes. Unreal
  also compiles separate shaders for the kinds of Nanite pixels. The picture is the same. A shader outside the package with its own compute
  form keeps the code until it takes the keyword and the define `VG_RESOLVE_ASSEMBLY_VARIANTS` (LoogaVgResolve.hlsl). A build compiles
  both variants. Kubera World at 4K in the editor (RTX 5080), four views: 0.45 to 0.66 ms less for the shading.
- The shadows of nearby plants and trees stand still (`VgCameraRenderer.PlantShadowDistance` and `TreeShadowPoseDistance` 1 m, before
  20 m). The plants sway as before, and each leaf takes the shadow of its rest pose. Tree Shadow Motion is now Still at all quality
  levels, and the new developer option Small Plant Shadows (Still, Moving) sets grass and small plants. Kubera World at 4K in the
  editor (RTX 5080), whole frame in four views: 0.44 to 1.66 ms less, of which 0.35 to 1.07 ms are grass and small plants.
- The subsurface (skin) blur draws only the 16 x 16 pixel screen tiles that have a material with subsurface scattering, as the subsurface
  tiles of Unreal. Before, its two passes covered the full screen, also without such a material in view. The blur looks the same.
  Developer option Skin Blur Tiles, `LoogaLightingFeature.SubsurfaceTiles`, on by default. Kubera World at 4K in the editor (RTX 5080),
  without skin in view: 0.17 to 0.23 ms for the blur before, 0.04 ms now.
- Voxel bricks of virtual geometry (far grass, plants and trees) cast fewer rays. The camera brick raster now also tests against the depth
  of the hardware raster of its pass. In the virtual shadow pages, a texel first finds its page and compares the stored caster with the
  nearest depth that the brick can have; a hidden texel, or one without a page, casts no ray. Unreal Nanite has the same early depth test
  in both views. The picture is the same. Developer option Brick Depth Test, `VgCameraRenderer.BrickDepthTest`, on by default. Kubera
  World at 4K in the editor (RTX 5080), four views: 0.19 to 0.24 ms less for the camera brick raster, and 0.17 ms less for the moving
  shadows in the two views where grass is most of the shadow cost (no change in the other two).
- New near field (`LoogaNearFieldPass`) in place of the Looga GTAO pass: one half-size pass finds how much light the surfaces within 1 m
  block, the open direction, and the light that these surfaces reflect, from the last picture of Looga Temporal Antialiasing. So grass and
  small plants, which are not in the ray scene, also give bounced light. The measured light replaces the multi-bounce estimate, so nothing
  counts twice. A visibility bitmask keeps light behind thin leaves. Unreal has the same feature (short range global illumination of Lumen,
  off by default). Differences: the bitmask also gives the open direction, the light has no extra cosine at the surface that reflects it,
  and there is no time filter of its own. Without the global illumination or without the last picture there is only the occlusion. The
  settings Intensity, Step Count and Blur Radius of the GTAO feature have no effect with the near field. Developer option Near Field,
  `LoogaGtaoRendererFeature.NearField`, on by default (off = GTAO). Kubera World at 4K in the editor (RTX 5080), four views: 0.22 to
  0.25 ms less for the occlusion and the global illumination together, with the same flicker.
- Fixed: bright spots in reflections on dense plants below a dark sky visibility (caves, forests). The sky visibility was one narrow cone
  around the bent normal. It now has its own cone around the normal (`GetLoogaSpecularOcclusion`). Surfaces without a bent normal do not
  change.
- The realtime global illumination now lights thin leaves from both sides. The light cache collects the light behind a leaf too, and that
  light comes through the leaf. Before, the light on the front also set the light through the leaf. Leaves with the bright sky behind them
  get brighter, and leaves above dark ground get darker. As in Unreal, leaves take only 0.7 of the ambient occlusion. One difference to
  Unreal: a cache patch of a leaf sends half of its rays to each side, because the other patches hold only the light above their surface.
  Developer option Global Illumination Through Leaves, `LoogaGi.LeafLight`, on by default. It needs the thin leaf mark in GBuffer1 G
  (virtual geometry foliage and Looga Terrain grass). Kubera World at 4K in the editor (RTX 5080), four views: 0.02 to 0.08 ms more.
- The realtime global illumination now takes the light in corners and creases from their open side: the bent normal and the visibility of
  Looga GTAO select the direction and the cone, as Unreal Lumen does. Before, the occlusion only darkened the light from all sides. One
  difference to Unreal: a correction keeps even light unchanged, because the light cache holds only the light above each surface. GTAO now
  runs before the global illumination (`BeforeRenderingDeferredLights - 3`; on the async queue the global illumination follows it), and
  publishes its texture as `LoogaOcclusionData`. Developer option Global Illumination Open Side, `LoogaGi.DirectionalOcclusion`, on by
  default. It has no effect without GTAO or its bent normals. Kubera World at 4K in the editor (RTX 5080), four views: 0.02 ms or less, and
  the mean light stays within 0.7 %.
- The realtime global illumination reaches farther: full light to 256 m from the camera and none from 304 m (102 m and 122 m before).
  `LoogaGiSettings.VolumeSize` is 640 and `Cascades` is 6, so the smallest cells are 0.42 m (0.33 m before). Plants and objects are in the
  ray scene to 320 m (new `LoogaGiSettings.ObjectRange`; 128 m and 160 m before) if they are large enough for their distance, so far giant
  trees shade the ground with a low sun. Virtual geometry objects now have this size rule too. Kubera World at 4K in the editor (RTX 5080),
  five views: 0.62 to 0.92 ms with hardware rays (0.51 to 0.89 ms before). Software rays cost 0.9 to 2.1 ms more in three views (3.8 to
  4.5 ms). The cache uses 94 MB (81 MB before).
- Fixed: the realtime global illumination needed several seconds to fill in after the camera moved. A full cache gave back at most about 128
  places in each frame, so new surfaces kept the ambient light until a place was free. A list of all free places, new in each frame,
  replaces the ring and its defragmentation (compute shader LoogaGiDefrag and `Settings.DefragPasses` are removed). Surfaces that nobody
  sees leave a full cache sooner, and a new surface gets more rays at first and has no second time filter. Kubera World, after a flight
  of 100 m: 2.8 % of the forest picture has no light when the camera stops (56 % before; about 2 % is the settled value). Cost at 4K in
  the editor (RTX 5080): 0.11 to 0.14 ms more in a flight, 0.05 ms or less when settled.
- Fixed: the soft edges of the sun shadows ended in steps of about 8 pixels, seen on smooth surfaces near the camera. The quick shadow
  rays aimed the first ray of each pixel at the middle of the sun, so the early end cut off the outer parts of a soft edge in blocks. The
  first rays now cover the whole sun. Kubera World at 4K in the editor (RTX 5080): 0.03 to 0.10 ms more in three views.
- New `LoogaGpuTimeline` for diagnostics: the exact start and end time on the GPU of each profiler marker with GPU work, also the markers of
  Unity. The time between two steps becomes visible: work without a marker, and waits. The plugin looga_gpu_overlap writes the times. It needs
  Windows, Direct3D 12, and the editor or a development build, and it has no cost until `Start`. Compute queue work has no times.
  In Unity 6.7 a build shows the names of URP render passes only with the scripting define `UNITY_INCLUDE_INSTRUMENTATION`.
- The editor warns once for each virtual geometry material that uses the slower pixel pass although the compute shading is on. The warning
  gives the material and the reason. A renderer setting that turns the compute shading off for all materials gets one warning too.
- Virtual geometry materials with the keyword of run-time values but without values (`VgMaterialValues`) now shade in compute with zero values.
  Before, they drew the slower pixel pass. New `VgMaterialValues.RequirePixelPass` for an owner whose values the compute shading cannot read, and
  new shader tag `VgShadeMaterialValuesUnsupportedKeywords` for keywords that have no compute form together with the values.
- Fixed: in a player build, virtual geometry whose material needs the VgResolve pixel pass had no shading (flat blue), for example a rock face
  with Blend Into Terrain Ground on and no terrain values. The build kept the pixel variants but removed the vertex stage, which has no pixel
  keywords, so the pass was missing. The stripping now also has a callback version, so a change of its rules reaches the next build.
- `SceneInstanceProvider` also takes the hidden objects of a generator (`HideFlags.DontSave`), which are in no scene. Before, it kept them on
  native rendering. A generated mesh that moves in the wind can now use the stored far shadows of Looga Instancing.
- `SceneInstanceProvider.OccludesSky` and `InstanceRenderer.OccludesSky` (on by default): off keeps the sources out of the canopy sky
  occlusion. For a mesh that holds many plants, for example the vines of a whole wall.
- `LoogaShadowRendererSource.GetEngineCasters`: the renderers whose sun shadows Unity draws in each frame. For diagnostics.
- The realtime global illumination with hardware rays now runs on the async compute queue in a player, while the GPU draws the sun shadows
  (developer option Global Illumination Beside Shadows, `LoogaGi.AsyncCompute`, on by default). The light is the same. The editor and the
  software rays use the graphics queue as before. Kubera World at 4K in a built game (RTX 5080): the frame is about 0.2 ms faster in a forest
  (inside the noise) and about 0.5 ms at a river.
- New, not complete, off by default: LightSwarm (developer option LightSwarm, `LoogaLightSwarm.Enabled`). All point lights and spotlights get
  shadows at a cost that follows the pixels more than the number of lights. Each pixel at half resolution picks 4 lights by their brightness
  and traces one ray to each, as MegaLights of Unreal does. The light of up to 12 frames of the same surface is blended, so the noise is calm,
  and lights that were hidden in the last frame get fewer rays. It has no limit of 256 lights (4,096 instead). It needs the realtime global
  illumination with hardware rays. Light through leaves and skin, light layers, cookies and second specular lobes are missing.
  The pixel filter of Unreal is there, but off (`LoogaLightSwarm.SmoothOverPixels`), because it made no measurable difference.
  Kubera World at 4K in the editor: its passes take 1.6 ms with 100 lights and 2.4 ms with 1,000 lights on the terrain, and 2.4 ms in a cave
  with 96 lights, where the lighting pass gets 0.6 ms faster. It uses about 300 MB of graphics memory. One ray for each light takes 7.4 ms there.
- New editor-only test `LoogaExactLightShadows` (developer option, off by default, not in builds): every point and spot light gets a hard shadow
  from one hardware ray per pixel. It is slow and serves as the reference picture for shadowed local lights. `RaySceneError` shows how far the ray
  scene is from the visible surface.
- Fixed: the realtime global illumination knew only the 32 point and spot lights nearest to the camera, so a place with more lights was too
  dark. The limit is now 256. Kubera World at 4K in the editor, a cave with 96 lights: 0.07 ms more with hardware rays.
- New shader function `GetLoogaGiCoverage` (LoogaSkyVisibility.hlsl): how much of the ambient light at a point comes from the realtime global
  illumination. Shaders with stored darkness use it to not darken this light a second time.
- Fixed: the realtime global illumination did not see generated objects, for example the rock of a cave, cliff walls and vines. The object search
  of Unity leaves out renderers with `HideFlags.DontSave`, so light went through this rock. The ray scene now also takes the renderers that a
  generator gives to `GeneratedShadowCasters.Mark`, also when they come later or change (new `GeneratedShadowCasters.GetGenerated`). A generated
  cave gets darker, because its rock now blocks the light.
  Kubera World at 4K in the editor, three views of a quarry cave: no measurable change with hardware rays, 0.3 to 1.1 ms with software rays.
- New setting Fast Movement Shadows (graphics option in the group Shadows, `VgCameraRenderer.HoldShadowsWhenFast`), off by default (level
  Sway). Level Still: while a camera moves at `VgCameraRenderer.FastCameraSpeed` (10 m/s) or faster, the shadows of the plants near it stand
  still. The plants keep swaying, and the shadows sway again when the camera slows down. A plant that comes near a fast camera then redraws
  no stored shadow. The start and the end take 0.85 s and go patch by patch, so no stored shadow is lost. Each camera has its own state, and
  a camera cut does not start it. It needs Matched Wind Distance and the shadow poses. Unreal limits the motion only by distance.
  Kubera World at 4K in the editor, about 15 to 20 m/s, three places: the frame is 1.9 to 2.6 ms faster while the shadows stand still, 1.5 to
  2.0 ms with the start. A still camera costs the same.
- Fixed: `VgScene.SetMaterials` threw a `NullReferenceException` for a material with a wind skeleton after the upload of the mesh, and left
  the instance half changed. It now takes the mesh data from the wind mesh of an instance with the same mesh. When no such instance
  exists, give the mesh in the new optional parameter; without it the plant keeps the rest pose and a warning says why. An instance that
  keeps its wind material also keeps its wind mesh.
- Fixed: the layer of a virtual geometry object shared two bits with the flags of plants that move in the wind (`VgScene.LayerShift`). An
  object on an odd layer counted as a moving plant, so the stored shadows near the camera left it out. A plant that moved also gave a
  wrong layer to the realtime global illumination. The layer now has its own bits.
- Fixed: the plant shadow draw with Brick Shadow Groups could start before the GPU had counted its groups, and then drew no far plant
  shapes into the shadows. `VgExpandBrickGroups` took its dispatch from the same buffer that it writes. It now has its own buffer. In
  Kubera World other GPU jobs between the two hid the fault: two views have the same shadows as before.
- New setting Coarse Plant Shapes (Project Settings > LoogaSoft > Virtual Geometry, `VgMeshRule.CoarsePlantShapes`, on by default): plants
  with leaf cards of at most 2 m get coarser voxel levels, 16, 8, 4 and 2 bricks (`VgMeshSettings.RootBricks`). Unreal Nanite stops at 32
  bricks. Distant grass then draws faster into the shadows. The editor builds the meshes of these plants again in the background, and a
  change of the setting reaches loaded plants at once (`VgMeshes.SettingsChanged`).
  Kubera World at 4K in the editor, two flights close to the ground: average 0.3 to 0.5 ms faster, the slowest 5 % of the frames 1.1 to
  1.7 ms. The data grows by 3 KB for each kind of plant.
- Fixed: `InstanceRenderer` reported a shadow change for plants that virtual geometry draws and reports too. The second report also redrew
  coarser shadow levels, where virtual geometry does not draw plants this small. The renderer now reports only while the stored shadows
  can hold its own meshes: before virtual geometry draws a prototype, or for a camera without virtual geometry. The picture is the same.
  Kubera World at 4K in the editor, flight close to the ground: average 0.3 ms faster, the slowest 5 % of the frames about 0.6 ms.
- An arriving or leaving patch of plants reports one changed shadow area, not one for each kind of plant, and not two times. So in most frames
  the pages redraw only their changed texels (`VgScene.MergePlantReports`). The picture is the same.
  Kubera World at 4K in the editor, flight close to the ground: about 85 % fewer changed areas, average 0.6 / 0.4 ms faster, the slowest 5 %
  1.1 / 1.8 ms.
- Fixed: with more than 64 changed areas in one frame, a stored shadow level drew everything between them again. A fast camera loads many
  patches of plants in a ring around it, so nearly the whole view drew again. A level now keeps 512 areas apart, and
  `InstanceShadowSplits` keeps 1,024 changed regions (before: 256). The picture is the same.
  Kubera World at 4K in the editor, flight close to the ground, 4 m for each frame: average 24.4 -> 20.3 and 20.6 -> 17.7 ms, the
  slowest 5 % of the frames 36.6 -> 24.8 and 39.2 -> 24.7 ms.
- New developer option Plant Shadow Redraw (`VgCameraRenderer.ShadowRingRedraws`, on by default): when plants near a moving camera start
  or stop to sway in the shadows, only the stored shadow pages under these plants draw again, and the patches take turns. Before, the
  pages under each whole patch drew again, most patches in one frame. A plant or tree that starts to sway no longer redraws the coarser
  shadow levels, which never draw it each frame. A small GPU pass (`LoogaVgRangeHeights.compute`) gives the real heights of the plants in
  each 2 m cell of the near patches, so a low sun does not redraw the pages at every height of the patch.
  Kubera World at 4K in the editor, three places, 20 m/s: the slowest 5 % of the frames 31 to 36 ms before, 23 to 26 ms now; average 1.4
  to 4 ms faster; two to three times fewer pages redrawn.
- New levels of the developer option Stored Plant Shadow Fade (`VgCameraRenderer.StoredPlantShadowLead`): 24 m Ahead and Keep. The stored
  shadow pages of far plants draw again only when the camera came much closer, or never. Small plants keep their shadows farther from the
  camera. The default is now Keep, as in Unreal (before: Small Steps).
  Kubera World at 4K, median of three places: 0.9 to 1.6 ms faster at 6 m/s, 1.1 to 3.2 ms (24 m Ahead) or 2.0 to 4.1 ms (Keep) at 20 m/s.
- Fixed: the deferred lighting reads the live sky reflection (`LoogaSkyLight`) when reflection probe blending is off in the URP asset.
  Before, it read the reflection probe slot of drawn objects, which a full-screen pass does not set. The slot was black, or held the
  baked sky of the scene, so surfaces in shade could look different after each start of the editor.
- The volumetric clouds can run on the second GPU queue (async compute) while the GPU filters the shadows and lights the scene
  (`LoogaSkyCloudsRenderer.AsyncCompute`, on by default). In a deferred renderer they start after the G-buffer, and the sky LUTs move
  before them. The shadow map of the clouds and the read of the scene depth stay on the graphics queue. A forward renderer keeps the old
  order. The picture is the same. The Unity editor has no second queue, so only a player can show a gain: not measured yet.
- New option Overlapping GPU Jobs (`LoogaGpuOverlap`, Developer, on by default): the shading jobs of the virtual geometry materials, the selections
  of its shadow views and its draws into the shadow pages do not wait for each other. The picture is the same. The native plugin
  `looga_gpu_overlap` removes the waits that Unity adds. It needs Windows and Direct3D 12, and stops for the session after a problem. It is
  not an official use of the Unity plugin interface: test it again after each Unity update.
  Kubera World, built game at 4K: 13.7 -> 12.6 ms in the forest, 18.4 -> 16.3 ms in the main view, median of a flight 19.6 -> 16.7 ms.
- The realtime global illumination is on by default (`LoogaGi.DefaultMode`): hardware rays, or software rays on a card without ray tracing.
  It is now the player setting Global Illumination with the levels Low (off) and High. It does nothing while the Looga lighting pass does
  not run, and it goes on after the end of Play mode in the editor.
- Materials that glow light their surroundings in the realtime global illumination: the glow map of LoogaSoft/Foliage, and `_EMISSION` with
  `_EmissionColor` and `_EmissionMap`. Each simplified mesh gets the mean glow of its material. `LoogaGiSettings.EmissionScale` sets the
  strength (1 by default, 0 = no light). The GPU time is the same.
- Fix surfaces that glow in the realtime global illumination: they kept the old ambient light, which made a sharp line on a surface that glows
  only in part.
- Fix the Hardware mode of the realtime global illumination: only the first quarter of the stored patches got light, so surfaces near the
  camera became black after movement or in a dense forest. The dispatch used the wrong group size.
- The realtime global illumination makes its simplified meshes in Burst jobs and reads the material colors from the GPU without a wait.
  One source looks for near objects in each frame, and jobs test the plants and the virtual geometry. The meshes and the colors are the
  same as before. Largest main thread time in one frame, Kubera World: 4.2 ms in a flight (before: 54 ms), 10 to 13 ms at the start
  (before: 70 to 548 ms). `LoogaGiColors.Ground.Albedo` can be null until a provider has the colors.
- Texture streaming knows the distance of the plants that virtual geometry draws. Before, it used the distance to their world cell, so a
  plant type far from the camera loaded its largest textures. A compute pass (`LoogaVgNearest.compute`, `VgScene.Nearest`) finds the nearest
  instance of each mesh, and an asynchronous readback brings the distance to `TextureStreaming`. A mesh larger than 1.5 m has small boxes
  around the geometry of each material (`VgPartBoxes`), so a camera under a tree does not load the textures of its crown in full size.
  Plants that wait for their first distance keep their textures as they are, for at most 2 seconds. The sink interface has two new
  methods with a default (`IInstanceVirtualGeometrySink.RequestNearest`, `GetNearest`).
- The joint candidate list of the shadow views gives each view a region with the size of its own list. Before, all views got the size of the
  largest one: 160 MB in the flythrough of Kubera World.
- Virtual geometry buffers are smaller: they start smaller and follow the measured use of each view.
- `LoogaCombinedPost` releases the temporal history texture of URP when no pass reads it (63 MB at 4K).
- Fixed: a player build silently left out the virtual geometry of plants whose leaf textures were not loaded. A build now stops with an
  error when a plant that the editor draws has no data, and gives a warning for plants that the scene only references. It no longer builds
  the leaf geometry of plants that nothing draws. `VgMeshTableBuild.WhenBuildsEnd` waits for the background builds. The menu "Prepare
  Player Meshes" builds the plants that only a script places.
- Player builds compile much less shader code. The `VgResolve` pixel pass is left out for the materials that shade in compute, except for
  the variants that the compute form does not cover (`VgShaderStripping`); the compute shading kernels keep only the keyword sets that
  a project material has (`VgShadeMaterials`); the G-buffer passes keep only the render pass and normal format states that URP uses
  (`LoogaGBufferVariantStripper`). The G-buffer and resolve passes no longer have the main light shadow keywords, which did not change
  their code. The `VgResolve` passes compile with DXC. "Solid Compute Shading" and "Run-Time Value Compute Shading" count only in the
  editor. `VgMaterials.HasResolve` tells if virtual geometry can shade a material.
- Fix a compile error of the 64-bit hardware raster with the plant fade Dissolve in Unity 6.7 (interpolation of the position).
- Less graphics memory for virtual geometry: the instance upload buffer is 2 MB and a load uploads in batches, the wind palette starts at
  16 MB and grows when it is three quarters full, the cluster lists of the shadow views shrink after 60 readbacks with at most half
  the use, and an instance buffer over 262,144 instances grows by a quarter, not to the double. Kubera World 2026-12-22: -405 MB.
- The ambient occlusion and bent normal targets have 8 bits for each channel (before 16-bit floats): 63 -> 32 MB at 4K, and half for its two
  work targets. The SSSS ping-pong target has the description of the temporal anti-aliasing output, so both use the same 63 MB.
- Realtime global illumination, in development (`LoogaGi`, developer graphics option "Global Illumination", default Off): light that bounces
  from surfaces and sky light that objects block, near the camera. A cache of surface patches stores the light. Rays against
  simplified meshes of the terrain, plants, renderers and virtual geometry update it, with ray tracing hardware or with a compute
  shader (Software) for cards without it. Kubera World 2026-12-22, 4K, RTX 5080, GPU time of its passes in a cave / forest / view from above:
  Hardware 0.7 / 0.6 / 0.6 ms, Software 2.6 / 5.6 / 3.6 ms. The cache and the ray buffers use approximately 90 to 100 MB.
- Fix a compile error in players: the Scene view part of `LoogaTemporalAntialiasing` used an editor-only variable.
- Combined Post Processing (`LoogaCombinedPost`, developer graphics option, default Combined): the Looga tonemap pass also adds the
  bloom and draws the vignette and the dithering, as the one Tonemap pass of Unreal. URP then skips its LUT, invalid value, temporal
  and Uber passes. A camera keeps the passes in turn when it uses something that the Looga pass cannot draw: another antialiasing
  than the Looga temporal pass, a URP effect besides the vignette, MSAA, a render scale, XR, an HDR display, or alpha output.
- Standard bloom is cheaper with the same light: one bilinear sample for level 0, four for each next level, and the Gaussian blur
  reads two texels with one sample (`LoogaBloomKernels.GetGaussianTaps`), as Unreal does.
- The local exposure blur reads 18 trilinear samples in place of 75 cells, and blurs its tiles along rows, then along columns.
  With the combined pass, its grid reads one pixel of each 2 x 2 block.
- `LoogaPreviousPicture.HasPostProcessing` tells if a render has post-processing, also when the Looga passes draw it in place of URP.
- Virtual geometry shading reads the vertex attributes of a pixel with one decoder for each channel (`VgReadTriangleInputs`), as Nanite
  has one format for each attribute, in place of one loop over all fields and formats. A voxel pixel reads one vertex, not three. The
  values and the mesh format are the same. Kubera World 2026-12-22, 4K, Compute Shade forest / main view: 2.94 -> 2.80 / 3.87 -> 3.67 ms.
- Soft Shadow Ray Steps (`LoogaShadowRendererFeature.QuickRaySteps`, 3 or 4, default 4, quality group Shadows): the depth reads of a
  quick shadow ray. Medium shadows now have 6 rays with 3 steps (before 8 with 4). Low and High did not change. Kubera World 2026-12-22, 4K,
  Medium, lookup + denoise forest / main view: 0.79 -> 0.69 / 1.31 -> 1.05 ms.
- Moving Shadow Distance (`VgCameraRenderer.PlantShadowDistance`, `TreeShadowPoseDistance`, developer option, default 20 m, before
  40 m): the shadows of plants and trees move with the wind only within this distance. The plants sway as before; past the distance the leaves take the
  shadow of their rest pose. Kubera World 2026-12-22, 4K, all shadow passes forest / main view: 3.1 -> 2.0 / 3.1 -> 2.5 ms.
- Quality groups (`LoogaQualityGroup`, `LoogaGraphicsOptions.SetQuality` / `SetOverallQuality`): the settings for a player menu, for
  example Shadows and Foliage. A group offers only the tiers that make a difference (`Levels`): Low and High, Low to High, or Low to
  Ultra; its last tier is the project settings. An overall tier that a group does not offer uses the nearest one. A tier sets all
  options of its group. `LoogaQualityTable`, an asset in a Resources folder, replaces the levels of the package; the Graphics Options window
  makes and edits it. `SaveChoices` / `LoadChoices` keep the tiers of a player; a build loads them at its start. The four old
  presets (`LoogaGraphicsPreset`, `ApplyPreset`, `presetLevels`) are gone. Shadows is the first complete group: Shadow Resolution, Soft
  Shadow Rays (now 2 to 16), Tree Shadow Motion (was Far Tree Shadows, new level Still for all trees) and Moving Shadow Error.
  Kubera World 2026-12-22, 4K, camera GPU time forest / main view: Low 15.5 / 19.1, Medium 15.7 / 19.6, High 16.7 / 20.1 ms.
- Texture Detail (`TextureStreaming.QualityMipBias`, quality group Textures): Low and Medium keep the streamed textures at a quarter
  and half of their size. Kubera World 2026-12-22, forest view, streamed textures: Low 146, Medium 337, High 1,130 MB; the GPU
  time is the same.
- Quality group Post Processing (Low, High): Low turns off ambient occlusion and the new option Sun Rays
  (`LoogaAtmosphereRendererFeature.LightShafts`). Kubera World 2026-12-22, 4K, camera GPU time forest / main view: Low 16.0 / 19.4,
  High 17.2 / 20.5 ms. Sun rays cost 0.3 ms, only in a view toward the sun.
- Developer graphics options: Fog Detail (`VolumetricFogCellScale`, 0.5 ms less with volumetric fog on) and Cloud Sharpness (0.1 ms).
  Anti-Aliasing and Effects have no option, so a menu does not show them.
- Fixed: wrong, too dark sun shadows of plants after a change of the vegetation quality. `InstanceRenderer.SetQuality` took all
  virtual geometry instances of a prototype out and added them again, so the mesh left the GPU, and the cached shadows drew with its
  coarse clusters. The new instances now come before the old ones leave, and an equal quality does nothing.
- Settings check: after a reload the editor warns about a public static graphics setting that no option sets and that is not marked
  with `LoogaGraphicsOptions.MarkDeveloperSettings`.
- Quick shadow rays and their denoise cost less with the same picture. A ray first tests the part of its way where the last ray of the
  pixel found its caster, and reads all depths only without a hit there; the denoise keeps the depth and a packed normal for
  each pixel in place of positions. `EvenQuickRays`:
  8 Even (default, the ray count of Unreal at Epic) = an even ring of the sun disk for each ray, more exact than before; 6 Even = the
  same with 6 rays, about as exact as before. Kubera World 2026-12-22, 4K,
  lookup + denoise forest / main view: 1.00 -> 0.90 / 1.46 -> 1.38 ms, with 8 Even 0.87 / 1.35, with 6 Even 0.79 / 1.15. `QuickRayReach` is now
  `QuickRayMinimumLength`; the noise that changed each frame is gone (more flicker in leaves).
- `VgGBufferAccess`: the step that makes the G-buffer writable for compute shading is public, so other packages can use it
  (Looga Terrain shared ground shading). The virtual geometry uses the same step as before.
- Rest shadows (`VgCameraRenderer.RestTreeShadows`, developer graphics option "Far Tree Shadows", default Still): the
  shadow of a tree past `TreeShadowPoseDistance` (40 m, from its pivot) stands still in its rest pose and stays in the stored
  pages, while its leaves sway to `TreeWindDistance` (giants too). The virtual geometry shading writes the way of each pixel to
  its place in the shadow pose (`LoogaVgShadowPose.hlsl`, 32 bits for each pixel) and the page marks and the shadow lookup add it
  (`LoogaShadowReceiverOffsets`), so leaves do not move through the shadow of their own tree. The shadow goes to its rest pose
  over the last 30 % of the distance. It needs the direct G-buffer writes; a
  camera without them keeps the moving shadows. Kubera World 2026-12-22, 4K, camera GPU time forest /
  main view: still 20.6 -> 18.4 / 22.9 -> 20.7 ms, walking 22.2 -> 19.6 / 23.9 -> 21.5; moving casters 3.3 -> 1.4 / 2.8 -> 0.9.
- Moving shadow error (`MovingShadowErrorScale`, option "Moving Shadow Error") 1.5 -> 2 texels, as the shadow LOD bias of Nanite in
  Unreal. Kubera World 2026-12-21, 4K, moving casters forest / main view 3.9 -> 3.2 / 3.4 -> 2.8 ms, 1.7 % less sunlight in the
  forest view.
- Moving shadow occlusion (`VgCameraRenderer.MovingShadowOcclusion`, developer graphics option "Moving Shadow Occlusion", default
  On): a dynamic caster that the static shadow pages cover completely does not draw. `LoogaShadowGpuPages` keeps the farthest
  static depth of each page in tiles of 16 to 128 texels (`PageBounds`, updated for the filled pages) and the pages with
  complete static depth (`Occluders`); `LoogaShadowCasterViews.PageOccluders` / `PageBounds` give them to the casters. The
  picture is the same. Kubera World 2026-12-21, 4K: moving casters in the forest view 2.18 -> 1.86 ms with trees to 60 m,
  4.29 -> 4.16 to 180 m, main view equal; the test costs up to 0.1 ms.
- Matched wind distance (`VgCameraRenderer.MatchedWindDistance`, developer graphics option "Tree Wind Distance", default 180 m):
  a virtual geometry plant and its shadow move with the wind within the same distance and rest past it, as the World Position
  Offset disable distance of Unreal. Before, plants moved at any distance while the shadows of plants past
  `WindCasterCacheDistance`, and of slow trees, stood still, so leaves moved through old shadows and faded darker and lighter.
  The distance is 20 times the radius of an instance, between `PlantWindDistance` (40 m; also for all ranges) and
  `TreeWindDistance`, from the camera to its center; a giant (a radius of 50 m or more) has `GiantWindDistance` (60 m), because
  its cut-out leaves make about half of the moving shadow time. The motion fades out over the last 30 %. Off keeps the old rule.
- Moving shadows take the brick detail of the stored shadows (`MovingBrickShadowCoarseness` 4 -> 1, option "Moving Brick Shadow
  Detail" default Full): larger bricks took 8 % of the sunlight in the forest view, so a tree got darker when it began to move.
  Kubera World 2026-12-21, 4K, camera GPU time still, forest / main view: old rule 18.8 / 22.1 ms, trees to 60 m 20.7 / 22.2,
  100 m 22.1 / 23.8, 180 m 22.8 / 24.9.
- Plant change refills (`VgCameraRenderer.PlantRangeRefills`, developer graphics option "Plant Change Refills", default On):
  a change of the instances of a grass or detail range (camera view rules: add, write, remove) refills only the shadow
  levels finer than the coarse levels, within its shadow end (`VgScene.PlantRefillTexel`,
  `InstanceShadowSplits.NotifyStaticCastersChanged` with limits), as the stored plant fade does. Before, each streamed
  detail cell (about 30 ranges of 40 m, 150 to 350 m from a moving camera) refilled every level under it. Kubera World
  2026-12-21, walking north2 (0.1 m per frame, 300 frames): camera 95 % 28.1 -> 25.9 ms; main unchanged.
- Direct G-buffer writes (`VgCameraRenderer.DirectGBufferWrites`, developer graphics option "Direct G-Buffer Writes",
  default On): the virtual geometry compute shading writes the URP G-buffer targets directly, as Unreal's compute
  materials, and the VgShadeCopy pass does not run. Stock URP only: the resolve replaces the G-buffer textures (and the
  camera color, GBuffer3) with the same textures with random write access at BeforeRenderingGbuffer, after URP made them
  and before its G-buffer pass draws (`UniversalResourceData.gBuffer` and `cameraColor` are public). The sRGB GBuffer0
  takes the raw values of its random write view, so the kernel writes the sRGB encoding. A pixel writes only where the
  scene depth is its visibility depth; the pixels that take the values of a neighbor (shared shading) get them from the
  shading pixel, which `VgShareShading` now marks in bits 12 to 15 of the 16-bit shade bins. The deferred stencil bits
  are not written, so the direct writes run only with the Looga lighting pass (`_LoogaLightingPassActive`, set by
  `LoogaLightingFeature`), and not into the back buffer; else the copy pass runs. Kubera World 2026-12-21, 4K, 3 pairs,
  north2 / main: `Looga VG Resolve` 3.58 -> 3.38 / 4.24 -> 4.14 ms (G-Buffer Writes 0.48 -> 0, Compute Shade +0.28 /
  +0.30), no shade target (about 165 MB). The picture is the same (difference = two runs of the copy pass).
- Virtual geometry compute shading: a pixel of a bin's pixel list skips the bin tests of `VgLoadResolvePixel` (the classify
  already put it in the bin), and its visibility and bin code load together (`VgResolveBinKnown`). Before, each test
  waited for the read before it. Kubera World 2026-12-21, 4K, 3 pairs: `Looga VG Compute Shade` 2.53 -> 2.47 / 3.35 ->
  3.29 ms (north2 / main). The selection is the same (`VgComputeShadingTests`, `VgMaskedTests`).
- `InstanceOcclusion.TryGetNewest`: the newest depth capture of a camera, also in the frame that captured it, for
  consumers after the camera has rendered (Looga Terrain close ground page requests).
- Instance groups (`VgCameraRenderer.InstanceChunks`, developer graphics option "Instance Groups", default On): the virtual
  geometry instances are in groups of up to 64 for each 64 m square of the world. The camera and each shadow level test the
  bounds of the groups first, then only the instances of the groups that they can see, as Unreal's instance hierarchy. The
  groups go through the range cull, so there are no more dispatches than before. Before, each view tested every instance of
  the world. The visible instances are the same (`VgInstanceChunkTests`). Kubera World 2026-12-21, 766,000 instances, 4K,
  north2 / main, walking: `Looga Shadows Prepare GPU Casters` 2.02 -> 0.81 / 1.98 -> 0.78 ms, camera 20.05 -> 18.8 /
  23.4 -> 22.15 ms. Still: 0.38 -> 0.26 / 0.36 -> 0.24 ms.
- Joint shadow fills (`VgCameraRenderer.JointShadowFills`, developer graphics option "Joint Shadow Fills", default On): the
  views that fill cached shadow pages join the cluster hierarchy traversals of the shadow levels, up to four views in each.
  Walking: `Looga Shadows Prepare GPU Casters` 2.22 -> 2.02 / 2.21 -> 1.99 ms (without the instance groups).
- Quick shadow rays (`LoogaShadowRendererFeature.QuickShadowRays`, developer graphics option "Soft Shadow Method", level
  "Quick Rays", now the default): soft sun shadows in one compute pass, the method of Unreal's shadow map ray tracing. Each
  pixel traces up to 8 short rays (Unreal's Epic quality) through the shadow pages. A wave of neighbor pixels stops after
  the first ray when all its rays found light, and after two rays when all found a caster (wave operations; without them
  all rays run). No blocker search runs. The compute denoise follows. The 16 pixels of a 4 x 4 tile share one ray pattern,
  the same in each frame. All depth reads of a ray run together: 1.10 -> 0.95 / 2.00 -> 1.43 ms at 8 rays. A ray is at
  least 250 m long: Unreal's length (1.5 times the camera distance) made the dim penumbrae of far casters bright with a
  low sun. It needs paged doubling levels, the compute denoise and a camera with TAA; other cameras use the filter. Kubera
  World 2026-12-21, 4K, north2 / main: `Looga Shadows Resolve Virtual Clipmaps` 1.72 -> 0.95 / 1.97 -> 1.43 ms. Flicker
  after the Looga TAA against the filter: +3 / +2 % in the wind, +5 / +4 % without wind; the picture is about 4 % sharper.
  Mean error of one pixel to 64 sun points without TAA: 0.0116 / 0.062, the filter 0.0107 / 0.045.
- Stored plant shadow fade (`VgCameraRenderer.StoredPlantShadowFade`, developer graphics option "Stored Plant Shadow
  Fade", default On): the cached shadow pages hold the grass and small plants whose shadows fade out with distance. Each
  patch of plants keeps the camera position of its fade, and the pages under it draw again only after its distance from
  the camera has changed by about 6 m, one patch per frame (more with a fast camera). Unreal also keeps each instance in
  the cached pages until they draw again. Before, these plants drew in every frame. Kubera World 2026-12-21, 4K, 3 pairs,
  north2 / main: camera 19.85 -> 18.65 / 23.7 -> 22.15 ms, walking 22.7 -> 21.3 / 26.1 -> 24.5 ms with the same 95 %
  frames. The shadow mask, its flicker in the wind and while walking, and the flash check in flight do not change.
- Shadow page marks: one pixel of each 2 x 2 block marks the shadow pages that it reads, as in Unreal
  (`LoogaShadowRendererFeature.SparsePageMarks`, developer graphics option "Shadow Page Mark Pixels", default Quarter).
  Kubera World 2026-12-21, 4K, 3 pairs, north2 / main: `Looga Shadows Mark Pages` 0.74 -> 0.24 / 0.66 -> 0.22 ms, camera
  about -0.5 ms. The shadow mask, its flicker in the wind and its flicker while walking differ no more than two runs of
  the old marks.
- Shadow resolve: a pixel whose blocker search found a blocker at every sample is in full shadow and skips the filter
  and, in a uniform area, the denoise (`LoogaShadowRendererFeature.SkipFullShadow`, developer graphics option "Skip Full
  Shadow", default On). `Looga Shadows Resolve Virtual Clipmaps` 1.85 -> 1.59 ms at north2 (85 % of the pixels in shadow),
  camera about -0.4 ms; no change at main.
- `LoogaWindSkeletonBaker.BakeHanging`: a wind skeleton for plants that hang from their origin, such as vines (a chain of
  links from the attachment point down). With it they draw through virtual geometry and move in the wind.
  `LoogaWindResponse` limits their motion by their length.
- Instance Surface Scatter (`InstanceSurfaceScatter`): places plants on the surfaces of other objects, for example vines
  that hang from giant trees and fallen trunks. It does the steps of an Unreal PCG graph: Mesh Sampler (random points by
  area on the host mesh), Normal To Density (surface angle), World Raycast (free space below), Self Pruning (spacing)
  and Copy Points (each copy of a host prefab reuses the points of the prefab). Hosts are the placements of prefabs in
  an `InstanceSet`, for example of a stamp world, and prefab instances under a scene object. A plant longer than the
  free space is not placed. Clumps leave gaps. The plants go into the `InstanceSet` on the same GameObject, and the
  editor places them again when an input changes. Unreal 5.8 has no vine tool of its own.
- `InstanceSet.Revision` changes with each change of the placements. `InstanceSet.CopyPlacements(prototype)` gives the
  placements of a prototype of all owners.
- Moving shadow error (`VgCameraRenderer.MovingShadowErrorScale`, developer graphics option "Moving Shadow Error",
  default 1.5 texels): the virtual geometry shadow views that draw each frame allow a larger cluster error, so plants
  whose voxel bricks are just above 1 texel draw as bricks and not as triangles. The cached shadows stay at 1 texel: a
  larger error there takes up to 28 % of the sun from far tree crowns. Kubera World 2026-12-20, 4K, 3 rounds, north2 /
  main: Dynamic Page Casters 1.52 -> 1.04 / 1.55 -> 1.26 ms. Shadow mask in the full wind, settings changed each frame:
  0.00 / 0.19 % of the pixels change by more than 0.1; the wind, walk and flight checks show no more flicker or flashes
  than before.
- Virtual geometry compute shading binds the material of each bin with one `CommandBuffer.SetComputeParamsFromMaterial`
  call (`VgCameraRenderer.OneCallMaterialBinding`, developer graphics option "Compute Material Binding", default One
  Call); unassigned textures still get the defaults of their properties. Before, `BindMaterial` set each shader property
  with its own call (Foliage about 99 calls per bin, Bark 113, Lit 108, rock faces 198 to 226; about 13,000 per frame).
  Kubera World 2026-12-20, north2, 4 alternating pairs of 120 frames: main-thread recording (`Inl_Looga VG Compute
  Shade`) 1.135 -> 0.482 ms; render thread (`Looga VG Compute Shade`) 1.60 -> 1.62 ms (unchanged: Unity expands the
  material into the same parameter work); GPU unchanged (3 pairs: Compute Shade 3.645 / 3.65, camera 22.98 / 22.86 ms);
  pictures at the noise level.
- Virtual geometry compute shading with run-time material values: `VgMaterialValues` (public) holds a property block for
  a material whose owner writes values outside the shader properties onto it (a material does not give them back by
  name). New subshader tags: `VgShadeMaterialValues` ("name:2D name:Vector name:Float ...", bound from the block; a
  missing or destroyed texture, a texture of another dimension or a render texture without its GPU resource gets black)
  and `VgShadeMaterialValuesKeyword` (a material with this keyword on shades in compute only while it has a block).
  `VgShadeOptionalTextures` accepts `name:2DArray`. Switch `VgCameraRenderer.RuntimeValueComputeShading`, developer
  graphics option "Run-Time Value Compute Shading", default on. Unity 6.7 D3D12 limit found: a compute kernel that binds
  more than 64 resources (textures and buffers) crashed the editor at its first dispatch (three
  "HasFlag(Flags::kIsResource)" assertions, then `D3D12CommandList::EmitPlacedResourceInit`); Unity does not report it.
  The rock ground variant bound 68 and crashed three times; each of its textures read alone in compute was fine; at 60
  it runs. Count the "Resource Bindings" textures in the DXC `-Fc` output of each compute variant and keep them at 64 or
  fewer. Kubera World 2026-12-20, 4K, 6 alternating pairs: G-Buffer Writes 0.53 / 0.53 (north2), 0.41 / 0.41 ms (main),
  camera within 0.02 ms (the ground rock pixels are few at these poses). Pictures at the noise level; the rock face
  pixels are the same.
- Virtual geometry compute shading for opaque surfaces ("Solid" group): Looga Lit has a compute form
  (`Shaders/Resources/LoogaLitVgShade.compute`) and a `VgShadeCopy` pass, as Looga Foliage and Bark. Its material buffer
  moved unchanged to `Includes/LoogaLitInput.hlsl`, and `LoogaLitVgResolve.hlsl` has one material function
  (`LoogaLitVgShade`) for the pixel pass and the compute form. The foliage kernel (`LoogaFoliageVgShadeKernel.hlsl`)
  takes the material of another shader through two macros (`LOOGA_VG_SHADE_CHANNELS`, `LOOGA_VG_SHADE`). New subshader
  tags for `VgComputeShading`: `VgShadeUnsupportedKeywords` (a material with one of these keywords on draws its VgResolve
  pass; Looga Lit: `_USE_BACKLIGHTING _LOOGA_VERTEX_CAVITY`, which keeps the compute form at 48 variants) and
  `VgShadeComputeGroup` = `Solid` (switch `VgCameraRenderer.SolidComputeShading`, graphics option "Solid Compute
  Shading", default on). An unset 3D or 2D array texture property now gets a 1 x 1 default (by its default name) in the
  compute dispatch, as a material gives a pixel shader. Kubera World 2026-12-20, 4K: the pixel-shader resolve of the 22
  rock and Looga Lit bins was 0.51 ms of "Looga VG G-Buffer Writes" at north2 (0.37 main). A/B, 5 alternating pairs
  north2 / 4 main, medians on / off: G-Buffer Writes 0.53 / 1.01, 0.41 / 0.76 ms; VG Compute Shade 3.73 / 3.44, 3.83 /
  3.56; VG Resolve 4.89 / 5.07, 4.82 / 4.89; camera 21.58 / 21.81, 24.33 / 24.48. Pictures at the frame-to-frame noise
  level. Tried and removed: `CommandBuffer.SetComputeParamsFromMaterial` (to bind the run-time terrain ground values of
  rock faces). The crash at that time came from the 64-resource limit (entry above), not from this call.
- Virtual geometry placeholder buffers (VgView.Dispose): the shared empty buffers of the brick placements
  (`s_NoBrickPlaces`) and of the vertex pre-pass (`s_NoDeform`) were not released, so each domain reload reported
  "Leak Detected: Persistent allocates 2 individual allocations" with stack traces into VgView.NoBrickPlaces and
  VgView.UnbindDeform (Kubera World 2026-12-20). VgView.Dispose now releases them with the other shared placeholders; a
  later view creates them again. No leak in the four reloads after the fix.
- GTAO reduced samples (LoogaGTBN.compute PrepareSamples, LoogaGtaoRendererFeature.ReducedSamples): at half resolution each of
  the 32 slice samples of a pixel read the full resolution depth and the full resolution G-buffer normal, then decoded the
  normal and turned it into view space: 64 scattered 4K reads for each half resolution pixel (Kubera World 2026-12-20,
  4K: GTAO = 1.6 ms of the north2 frame, ~1.0 ms of it proportional to the samples). A prepare kernel now stores the raw
  depth and the octahedral view-space normal (16 bits for each axis) of the pixel of each half resolution texel once
  (R32G32_UInt, 8 bytes a texel), and a sample reads that texel. A sample takes the pixel of its texel, the same pixel grid
  that the half resolution AO evaluates. Full resolution AO keeps the old reads. Switch
  `LoogaGtaoRendererFeature.ReducedSamples`, graphics option "AO Reduced Samples" (default on). Kubera World 4K, 5
  alternating pairs north2 / 4 main, medians: GTAO 1.51 -> 1.14 / 1.16 -> 0.98 ms, camera 21.815 -> 21.47 / 23.035 ->
  22.85. Pictures at the frame-to-frame noise level, no brightness shift.
- Virtual geometry brick placements (VgView.BrickPlaces.cs, LoogaVgWind.hlsl VgWindBrickMovePacked, VgCameraBrickInstance
  and VgPlacedBrickInstance, LoogaVgRaster.compute): the camera brick raster places each brick of a wind instance once, but
  the tile classification and the resolve placed it again for each of its pixels (Kubera World 2026-12-20, 4K: 0.2 ms of
  the compute shading at north2 and main, the largest step of the brick pixel load; a far material saves only 0.08 / 0.25
  ms). VgRasterBricks now keeps the packed move of each brick and the first brick of each voxel cluster for its visible
  list entry; VgClassifyTiles and VgLoadBrickPixel read it. A packed move is 16 bytes: the rotation as a quaternion of four
  signed 16-bit values and the shift of the brick centre as three 21-bit values over +-64 m (worst error 0.09 mm at the
  corner of a 1.2 m brick in a test of 20,000 random moves). Every camera path places its bricks from the packed move
  (also the large brick raster and a cluster past the capacity), so raster, classification and resolve agree to the bit;
  the shadows keep the exact move. The buffer follows a readback of the bricks of the last frame, grows to the need and a
  tenth (at most 4 M bricks) and shrinks after 120 low readbacks. Switch `VgCameraRenderer.BrickPlacements`, graphics
  option "Brick Placements" (default on). Kubera World 4K, 5 alternating pairs north2 / 4 main, medians: VG Compute Shade
  3.87 -> 3.735 / 3.295 -> 3.085 ms, VG Classify 0.40 -> 0.33 / 0.36 -> 0.30, Brick Raster +0.01 / +0.02, camera 21.11 ->
  20.92 / 24.215 -> 23.98. Pictures at the frame-to-frame noise level. Memory: the Review Camera at 4K needed 2.59 M
  bricks, 39.5 MB (124 MB with the first 48-byte transforms). Tried before it (no gain): splitting the shading by geometry
  kind or sorting the pixel lists bricks first, and a cheap far material for brick pixels.
- Shadow resolve compute denoise (LoogaShadowDenoise.cs, LoogaShadowDenoise.hlsl, LoogaShadowDenoise.compute,
  LoogaShadowDenoiseWide.compute): the bilateral denoise of the half resolution blocker search (four pixel passes) and of the
  full resolution filter result (two pixel passes) read the depth of each pixel five times in each pass and rebuilt its
  position each time. Each pair of passes is now one compute dispatch of 16 x 16 pixel tiles. A group reads the shadow,
  depth, position, normal and footprint of its tile and its border into groupshared memory one time, then runs the
  horizontal and the vertical pass from it. A tile with one shadow value keeps the source (both passes return it). The
  shadow values are halves in groupshared memory, as in the textures between the pixel passes, so the result is the
  same; only pixels at the screen edge can differ (the pixel passes clamp the UV of a sample). The kernel with samples two
  pixels apart has its own shader, because its wider border needs more groupshared memory: 30 KB groups ran slower than
  the pixel passes at the main pose, 14 and 20 KB groups are faster. The texture between the two full resolution passes
  is no longer allocated (33 MB at 4K). The pixel passes stay for half resolution, rays and normals from depth. Switch
  `LoogaShadowRendererFeature.ComputeDenoise`, graphics option "Compute Shadow Denoise" (default on). Kubera World 4K:
  Resolve Virtual Clipmaps 2.51 -> 1.95 ms north2 (blocker search 0.71 -> 0.51, filter denoise 0.74 -> 0.40) and 1.87 ->
  1.80 ms main; camera -0.6 ms north2, -0.1 ms main (medians of 6 alternating runs). Tried and dropped (no gain): reading
  the filter taps in batches of 8, reusing the page entry of the receiver for its taps, rebuilding positions from a
  screen ray in the pixel denoise, and a table of disk directions in place of sin and cos for each tap.
- Virtual geometry brick shadow setups (VgView.BrickSetups, VgExpandBrickGroups, LoogaVgShadowBricks.hlsl): the grouped brick
  draw of the dynamic wind shadow views placed each of the 8 corners of a brick with the wind again and loaded the
  cluster, instance and brick records for each corner (Kubera World 2026-12-20, 4K: wind 0.18-0.30 ms and the record loads
  about 0.2 ms of 0.95-1.30 ms Page Bricks). VgExpandBrickGroups now runs one group for each voxel cluster of these views
  and writes a 64-byte setup for each brick slot: the world box as the wind placed it once, the occupancy mask, the fade
  and the light ray in grid units (halves for all but the box center). The vertex function reads it; a slot past the
  capacity and the fill views place their corners as before. The buffer follows a readback of the group count of the
  last frame (a readback right after the expansion read the count before its writes), grows to the need and a tenth, at
  most 1 M slots, and shrinks after 120 low readbacks. Switch `VgCameraRenderer.BrickShadowSetups`, graphics option "Brick
  Shadow Setups" (default on). Kubera World 4K: Page Bricks 1.01 -> 0.66 ms north2, 1.42 -> 0.85 ms main; Prepare GPU
  Casters +0.08 / +0.16 ms; camera about -0.3 ms north2, -0.58 ms main (GPU frame median). Memory: 5-10 MB north2, up to
  about 100 MB main (four views, 630 k slots in the largest). The old per-corner path is 0.06-0.12 ms slower than before
  (fill views, switch off).
- Virtual geometry vertex pre-pass of a camera pass (VgView.Deform.cs, kernels VgPrepareDeform and VgDeformVertices appended
  last): the hardware raster ran the vertex function three times for each triangle, and the resolve moved the three corners of
  each pixel again, each with the wind. The pre-pass moves each vertex of the wind clusters of the lists of the pass (hardware,
  software and masked) once and stores it in 12 bytes: the object-space position as 21 bits on each axis in the range of its
  cluster (the largest offset from the box center after the wind, stored with the base of the cluster: about a millionth of
  the cluster size) and the normal as 16-bit octahedral codes. VgVisibilityVertex and VgLoadTrianglePixel read it, so the
  raster and the resolve take the same corners; a cluster at rest or past the capacity moves its vertices as before. The
  two-sided test of the vertex function takes the corners as the wind moves them. The buffer grows to the need of a frame and
  a tenth, and shrinks again after 120 readbacks in a row under 60 % of it. Switch `VgCameraRenderer.VertexPrepass`, graphics
  option "Vertex Pre-pass" (default on). Kubera World 4K: VG Compute Shade 4.6 -> 3.51 ms north2 and 4.48 -> 3.59 ms main,
  Hardware Bins 1.23 -> 0.75 / ~1.9 -> 0.91, pre-pass 0.50 / 1.06-1.22 ms; camera about -1 ms north2, about -0.5 to -1 ms
  main. Memory: 6.4 M vertices north2 (~84 MB), 13.1 M main (152 MB).
- Virtual geometry resolve: the wind of the three corners of a pixel's triangle walks the bone chain once when the three
  corners take the same bone (new `VgWindDeformTriangle`; `VgWindFinish` holds the anchor and interaction end of
  `VgWindDeformAt` for both). Each corner keeps its own turn, so the corners stay at the raster positions. Kubera World 4K:
  VG Compute Shade 5.07 -> 4.58 ms north2, about 5.0 -> 4.35 ms main. A split test of the triangle rebuild (north2): wind
  1.0-1.2 ms, vertex values 0.67, positions and weights 0.24, records and bin tests 0.96, visibility 0.53; a second bin
  test skip for classified pixels gave no gain.
- Virtual geometry dynamic wind shadow views traverse the cluster hierarchy together (VgView.Joint.cs): each view culls its own
  instances, then one traversal visits the hierarchy of all views with one dispatch for each level (new kernels VgPrepareNodesViews,
  VgSelectNodesViews and VgPrepareCandidatesViews, appended last), and each view selects its candidates from its own region of a
  joint candidate list. The view tests take an explicit view state (VgViewState), so each view selects the same clusters as alone.
  Switch `VgCameraRenderer.JointShadowViews`, graphics option "Joint Shadow Views" (default on). Kubera World 4K: the 4 wind views
  ran 104 small dispatches in 0.7 ms with the GPU almost idle (GPU Trace); Prepare GPU Casters 0.86 -> 0.65 ms north2,
  0.83 -> 0.73 ms main; per-level instances, clusters and triangles the same.
- Shared shading by contrast (graphics option "Shared Shading" level "Contrast", `VgCameraRenderer.SharedShadingContrast`), now the
  DEFAULT (`PixelsPerShade` 4, `SharedShadingContrast` 4; Off, Half and Quarter stay in the option): two pixels of one surface share a shading (up to one of four) only where the finished picture of the last render shows at
  most 4 steps of 255 between them in each display channel, as the software variable rate shading of Unreal Nanite. VgShareShading
  reprojects each pixel into that picture (new `LoogaPreviousPicture`, Instancing assembly, which the Looga temporal pass fills when it
  runs) and maps it with the exposure. Without a picture of the last render (no Looga temporal pass), no pixel shares. Kubera World 4K,
  4 rounds with wind: north2 28.0 -> 26.6 ms, flicker 0.337 -> 0.324, error to the still reference 1.63 -> 1.72 (Quarter: 25.9 ms,
  2.02); main 27.1 -> 26.6 ms, flicker 0.608 -> 0.604, error 2.29 -> 2.37 (Quarter: 0.666, 2.91).
- Fixed: big hitches while the camera moves (Kubera World Scene view at 1 m per frame: about 200 ms every 9 frames). The plant shadow
  split (VgScene.UpdateShadowSplits) moves all split centers together each 9 m and reported the whole bounds of every split range, so
  the cached shadow pages refilled them all at once (Scene Page Writes 185 ms). Now only a range whose slots can move between the cached
  pages and the dynamic views reports (SplitSlotsCanChange, the CPU form of ShadowSplitPart). Same flight: no frame over 60 ms,
  GPU max 203 -> 29 ms.
- LoogaTemporalAntialiasing: the Scene view jitter also sets Camera.nonJitteredProjectionMatrix (Unity's pattern for a custom
  TAA jitter). The shadow page plan compares that projection between frames; without it every jittered Scene view frame counted as
  camera motion (in a test of the same jitter on a Game camera: about 7,900 planned pages and +4 ms CPU each still frame).
- Virtual geometry dynamic wind shadow views cull a short list of instances (VgScene.WindCandidates: the instances with
  WindDynamicFlag or ShadowBothFlag, kept by SetWindDynamic) with the new kernel VgCullInstanceList (appended last), not all instances.
  Switch `VgCameraRenderer.WindInstanceList` (default on). Kubera World 4K: Prepare GPU Casters 0.95 -> 0.83 ms north2, 0.92 -> 0.71
  main (4 views scanned 509,148 instances for about 7 candidates); the views select the same instances.
- Two full-screen copies removed: LoogaTonemapPass writes into a new texture that becomes the camera color (no "Looga Tonemap Copy"),
  and LoogaLightingFeature hands its lighting target on as the camera color (no "Looga Lighting Blit"). A back buffer target keeps the
  old copies. Kubera World 4K: -0.09 and -0.14 ms; same-session A/B pictures differ less than two pictures of the same path.
- LoogaTemporalAntialiasing: the resolve pass has a GPU sampler, "Looga TAA Resolve".
- Shader warnings fixed: LoogaVolumetricCloudNoise `CellRandom` wraps cells with an unsigned modulus (same result; FXC "integer
  modulus may be much slower"); LoogaVolumetricFog disables FXC X4008 around URP's Shadows.hlsl (a division by w in a branch the main
  light never takes); LoogaVgData.hlsl `VgListStart` has one return (FXC "potentially uninitialized variable" in some callers). Not
  fixed: LoogaVgCull VgSelectClusters/VgSelectCandidates/VgSelectSpans use 9 to 11 UAVs, more than D3D11.0 hardware allows (Direct3D 12
  allows 64).
- Coarser voxel cut of moving shadows (`VgCameraRenderer.MovingBrickShadowCoarseness`, default 4; graphics option "Moving Brick
  Shadow Detail" Full/Half/Quarter): in the dynamic wind views, a mesh whose cut is already in its voxel clusters cuts at 4 times the
  shadow error (LoogaVgCull.compute `_VgWindBrickErrorPixels`, MeshErrorLimit), so the far plants of the plant shadow fade band draw
  fewer, larger bricks each frame. Kubera World 4K with brick groups: north2 26.7 -> 25.9 ms (moving casters 2.55 -> 1.82), main
  25.1 -> 24.7, walking 28.9 -> 27.9; pictures within noise. Unset (0) = the old cut.
- Virtual geometry brick shadows in groups (`VgCameraRenderer.GroupedShadowBricks`, default on): the brick shadow casters draw one instance for each
  group of 8 bricks of a voxel cluster (LoogaVgCull.compute `VgExpandBrickGroups`, appended last; LoogaVgShadowBricks.hlsl
  `_VgBrickIndexed` 2), not 128 brick slots for each voxel cluster. The empty slots still ran their vertices (with the cluster record
  load) and triangle setup: in Kubera World the brick pass time followed the slot count (128 slots 2.43 ms, 8 slots 0.21 ms in north2).
  The group buffer follows the largest brick list of the view statistics (16 groups for each voxel cluster, 25 % more; a few MB in all,
  not ~166 MB for the brick list capacities). A frame whose groups overflow it also draws the old form (`VgView.BrickFallbackOffset`),
  so no shadow piece is lost. Kubera World 4K: brick pass 2.33 -> 1.43 ms north2 (camera 27.8 -> 26.8), 1.62 -> 0.91 ms main
  (25.8 -> 25.2); 4 to 13 groups for each voxel cluster, so most of the remaining cost is real bricks.
- Looga Shadows exact page marks (`LoogaShadowRendererFeature.ExactPageMarks`, graphics option "Shadow Page Marks", default Exact):
  each pixel marks the pages of its own sample reach. Before, a thread marked one rectangle for its 2 x 2 pixels; in foliage those pixels
  have very different depths, and the rectangle took the pages between them (a study of 2026-12-17 found about 37-42 % of the read pages
  sampled by no pixel). LoogaShadowPageMark.compute `_LoogaPageMarkOptions.z`. Kubera World 4K: wanted pages -29 % (north2) and -25 %
  (main), the coverage check (UnmarkedShadowed) changes 0 pixels; north2 -0.6 ms still, -0.4 ms walking with steadier slow frames; the
  marking pass +0.1 ms.
- Virtual geometry shadow split (`VgCameraRenderer.ShadowSplit`, graphics option "Plant Shadow Split", default On): a grass range in a
  dynamic shadow set casts per slot. Plant shadow fade ranges: only the slots past the fade band start minus a 10 m margin draw each
  frame; wind ranges: only the slots within the wind shadow distance plus 10 m. Their other slots stay in the cached pages. Before, the
  whole range (about 39 m) drew each frame. The range row 6 zw holds the split center (half floats from the bounds center) and the kind;
  a split holds while the camera is within the margin of its center, then the range takes a new center and its cached pages refill
  (`VgScene.UpdateShadowSplits`, ranges one by one). LoogaVgCull.compute `ShadowSplitPart`. Kubera World 4K with
  Plant Shadow Fade Edge: north2 30.8 -> 28.0 ms, walking 33.0 -> 30.3 ms, the picture unchanged; with the fade Off 24.9 -> 24.0 ms.
- Looga Shadows page pool pressure (`LoogaShadowReach.Pressure`), as Unreal's page pool load factor (0.85): the level reach now
  shortens one step (about 9 % of the texels) for each feedback once the wanted pages pass 85 % of the pool, before any page is
  denied, and goes back one step at a time only below 70 %. Over the whole pool it still shortens at once. Before, the reach changed
  only at a full pool (pages already denied in that frame) and went back up to four steps at once (a visible sharpness step).
- Virtual geometry wind shadows: a wind range or instance that leaves the shadow dynamic set (VgWind, 20 m) stays in the dynamic
  views for `VgScene.WindLeaveFrames` (8) frames (`ShadowBothFlag`), as the plant shadow fade does. The wind update runs after the
  frame's flush, so the cached pages took the caster only in the next frame: for one frame it cast no shadow anywhere. Flying backward,
  each row of grass ranges that passed 25 m flashed light in a band (Kubera World grass strip: every 31.25 m, about 40-70 m ahead);
  trees and bushes that left the set lost their shadow for a frame. Joining the set did not change (a frame drawn twice, not visible).
- Scene view TAA (editor): the Scene Camera menu "Rendering (Looga)" offers TAA beside FXAA and SMAA. It runs the Looga temporal pass
  (`LoogaTemporalAntialiasing`) for the Scene view, which URP renders without TAA: the pass jitters the projection of the Scene view
  camera itself (Halton 2, 3, 8 frames) and keeps a history for it. Its motion is the motion vectors of URP less the change of the jitter
  (kernel `SceneMotionJitter`), so moving objects and wind keep their motion; the pass adds URP's camera data to the hidden Scene view
  camera for them. Without those vectors it finds the camera motion from the depth (kernel `SceneMotion`).
- Virtual geometry camera lists grow to the need of every frame. A camera view is read back only every few frames, so a short peak
  between two readbacks (for example flying backward, when the last frame's depth hides more clusters and the deferred list fills)
  dropped clusters without a growth. `VgClear` now folds each frame's counts into peak words of the statistics buffer
  (`VgView.StatisticsPeakWord`), and the camera readback grows the lists to the peaks and starts them again. A feature renderer made
  again (a renderer asset change) starts with the list sizes of the last one (`VgCameraRenderer.RestoreCameraLists`), as Unreal's fixed
  Nanite cluster budgets. A growth logs one line, so a frame with dropped clusters shows in the console.
- Virtual geometry plant fade (`VgCameraRenderer.PlantFade`, graphics option "Plant Fade"; LoogaVgPlantFade.hlsl): range slots that the
  camera view rules thin with distance (grass, detail plants) no longer appear and go in one frame. Each slot gets a fade amount from its
  stable fraction against the drawn share of the density (about 10 m of camera distance in the Kubera World grass). Dissolve (default)
  draws a growing part of the pixels (interleaved gradient noise moved each frame, smoothed by the temporal filter) in the software raster,
  the voxel bricks and the hardware visibility passes (keyword VG_PLANT_DISSOLVE: a left out pixel writes the far depth with
  SV_DepthLessEqual, so the early depth test stays). Grow scales a fading slot about its origin in the triangle camera passes (visibility,
  software raster, resolve, motion); bricks keep the full size. Off keeps the old rule. Shadow views keep every slot. Kubera World at 4K:
  Dissolve costs about 0.1 ms in the visibility pass.
- Virtual geometry range wind shadows: the motion of a range slot's shadow fades with the slot's distance from the camera and
  stops at the wind shadow distance (LoogaVgWindShadowFade.hlsl, last 30 %). A range joins and leaves the shadow dynamic set as a
  whole (about 40 x 40 m of grass), and its cached shadow froze the wind pose of the fill frame: the whole block of grass shadows
  jumped when it joined or left. Now every slot is at its rest pose at that moment, in the cached and in the dynamic pages.
- Looga Shadows pages: no page waits for a later frame while the camera moves. The coarse levels no longer defer their fills when
  the fill views do not fit into one cull (`DefersFillViews` is false by default: the frame takes a second cull), and a resident page
  that must draw again keeps showing its old texels until its fill (`GpuShowStalePages`) instead of the coarser level. The waiting
  pages read a coarser level without the fine casters, so grass shadows popped in by squares of pages. Kubera World, 48 m walk: frames
  with late pages 160 -> 2 of 600; cost while moving about 1 ms CPU and 0.1 to 0.6 ms GPU at 4K, nothing with a still camera.
- Virtual geometry ranges: only a shadow distance shorter than the camera view distance limits the shadows of a range. Else a range
  casts at every distance (as Unreal Nanite casts into virtual shadow maps at all distances): a shadow distance starts the shadows of a whole range
  (about 40 x 40 m of grass) at once, which showed as blocks of grass shadows popping in at that distance, and past the draw distance the
  coarse shadow levels already skip casters as small as grass. Kubera World at 4K: the same cost as the old grass shadow distance of
  40 m with a still camera, less while walking (no range switches its shadows).
- Virtual geometry plant shadow fade (`VgCameraRenderer.PlantShadowFade`, graphics option "Plant Shadow Fade"; LoogaVgPlantFade.hlsl):
  the shadows of range slots end slot by slot where the plants fade out (Edge, default), or also thin with them (Full), with a
  shadow dither fixed in time, in the hardware, software and brick shadow casters. Ranges with camera view rules no longer cast
  into the coarse shadow levels. The ranges in the fade band join the shadow dynamic set (`VgScene.UpdatePlantShadowFade`), as
  the wind ranges near the camera: the dynamic views draw them each frame, and a range refills the cached pages (finer levels
  only) only when it joins or leaves. Looga Shadows `LoogaShadowRendererFeature.DynamicCasterDistance` gives the levels that
  draw the dynamic set each frame beyond the wind distance. Refilling the cached pages of the fading ranges while the camera
  moved cost +4 to +33 ms at 4K while walking. Cost of the dynamic set not measured yet.
- Looga Shadows shared filter (experimental, off: `LoogaShadowRendererFeature.PixelsPerShadow`, graphics option "Shared Shadows"): the pixels
  of one surface in a 2 x 2 block take turns to run the soft shadow filter, 1 of 2 or 1 of 4 in each frame (LoogaSharedShadowFilter.compute).
  A shadow never crosses an edge of depth, and the disk samples belong to the block, so the grain does not change with the turn. Game cameras
  with temporal antialiasing and paged doubling levels. The filter of the pixel pass moved to LoogaScreenSpaceShadowFilter.hlsl. Kubera World
  at 4K, 1 of 2: 0.3 to 0.5 ms less, 1 to 3 % more shadow error, 4 to 12 % more flicker alone; with the shared shading of virtual geometry
  at 1 of 2: 1.5 to 1.8 ms less and -7 to +3 % flicker.
- Looga Shadows: the shadows of moving plants no longer jump on and off when the page pool is full. Each level now has a reach, the part of
  its window that serves receivers (`LoogaShadowReach`). It gets shorter when the pages of the frame do not fit the pool, and comes back later
  when they fit with room to spare (as the resolution bias of the virtual shadow maps in Unreal). It is also shorter when the picture has too
  few pixels to show the texels: before, a small Scene view needed as many pages as a 4K picture.
- Virtual geometry shared shading (experimental, off: `VgCameraRenderer.PixelsPerShade`, graphics option "Shared Shading"): the pixels of one
  surface in a 2 x 2 block take turns to compute their material, 1 of 2 or 1 of 4 in each frame. The visibility, depth, lighting and
  shadows keep each pixel, and a value never crosses the edge of an object. Only for game cameras with temporal antialiasing:
  `LoogaTemporalAntialiasing.SharedWeight` gives the borrowed pixels a small weight. Kubera World at 4K, 1 of 2: 0.6 to 2.1 ms less, the same
  flicker. 1 of 4: 1.5 to 2.3 ms less, up to 8 % more flicker. After J. Hable, Software VRS with Visibility Buffer Rendering (2021).
- Looga Shadows: levels of 4,096 and 8,192 texels (`LoogaShadowRendererFeature.LevelResolution`, graphics option "Shadow Resolution").
  The default is 8,192, also for existing renderers: the page pool takes 640 MB for each camera at medium quality (was 160 MB). The page table has 64 x 64 pages for each level (was 32 x 32), and a page mask row has two
  words. LoogaShadowPageRects.hlsl has the layout for all systems (instancing, terrain and virtual geometry used copies). With more
  texels, the levels keep their texel sizes and reach farther, the blocker search reads the level that 2,048 texels would give,
  and the always resident levels keep only the 16 x 16 pages in the middle. 2,048 texels give the same shadows as before.
- Looga Shadows: no more light and dark speckles in wide soft shadows near the camera. The 16 pixels of each 4 x 4 pixel tile now share one disk
  of 384 samples (24 for each pixel at medium quality), and the denoise takes the mean of one tile. Before, each shadow texel had its own random
  turn of the same 24 samples. The denoise was too narrow for texels of several pixels, most of all with 8,192 texels. Kubera World at 4K, trunk
  under a canopy: 14 to 1.9 % of the penumbra pixels with visible grain, at most 0.1 ms more.
- Virtual geometry shadows: moving casters (wind) draw straight into the dynamic shadow pages, small clusters with the software raster
  (`VgShadowRasterPages`). Before, each level drew them into a scratch target of a whole level and scanned its pages. Page casters
  can use this with `LoogaShadowCasterViews.DynamicPageMarks` and `LoogaShadowPageTarget.Dynamic`.
- Looga Shadows: no scratch target without a caster that needs it. Dynamic engine casters draw into a small probe target in each
  frame, and the scratch target comes when the probe holds one (its shadow then comes some frames later). In Edit mode the engine no longer
  draws the static casters that have a copy in the caster scene. Opaque URP Lit materials draw into the pages with LoogaSoft/Lit.
- Virtual geometry shadows: moving casters draw only above the shadow pages that a receiver reads. Kubera World, jungle view at 4K: 0.5 ms
  less.
- Virtual geometry shadows: each fill of a cached shadow level now checks its cluster lists. Before, only one readback ran at a
  time: a second fill in the next frames had no check, and when its lists were too small, the shadows of the lost casters stayed away
  until something redrew them (whole trees without shadows after camera jumps, loading or a turn of the sun). A fill also
  draws again when an earlier fill already made the lists larger. The shared budget of the fills is five maximum lists (was
  three): a low sun needs 6.3 M entries in Kubera World. 16 MB more there.
- Shadow rays (experimental, off: `LoogaShadowRendererFeature.ShadowRays`, graphics option "Soft Shadow Method"): short rays through
  the shadow pages to points of the sun disk, in place of the blocker search and filter. For cameras with temporal antialiasing.
- Looga temporal antialiasing (`LoogaTemporalAntialiasing.Enabled`, graphics option "Temporal Antialiasing", on by default in `LoogaPostProcessingFeature`): a
  replacement for the TAA of URP at native resolution, for game cameras with TAA. Each pixel averages up to 32 frames, 5 while it moves. A
  running difference of the local light tells a real change from the noise of leaves, so old light leaves quickly and the
  picture stays calm. It runs before the exposure and the bloom, so both see the calm picture. URP still gives the jitter and the
  motion vectors, and its own TAA lets the picture through for the time of the render. Kubera World at 4K: 27 to 44 % more detail
  than the TAA of URP, 32 to 61 % less flicker with wind, +0.2 to 0.3 ms, 166 MB of history. Tests: `LoogaTemporalAntialiasingTests`.
- Virtual geometry: motion vectors for the plants that the wind moves (`VgCameraRenderer.WindMotionVectors`, off by default). The wind
  pass also writes the angles of each bone at the time of the last frame, and one pass adds the motion to the motion vectors of
  URP. Against the exact motion the mean error is 0.001 pixels. The TAA and STP of URP show no visible change with it, and it costs
  0.6 to 0.8 ms in dense jungle at native 4K: it is for a temporal pass with a long history.
- Height fog with the sky light capture: fog near the camera takes the mean light around (a blurred mip of the sky light reflection)
  and gets the colour of the sky behind it with the distance (`Sky Light Capture Full Distance`, default 10 km, 0 = as before).
  Before, the colours of the horizon showed in the mist in front of a near wall.
- Looga Sky (`Atmosphere/Runtime/Sky`): one sky profile and one time of day for the sun, the atmosphere, the height fog, the
  ambient light, the cloud layer and post-processing. `LoogaSky` is the scene component (fixed or running time, `SetTime`,
  `SetMotionClock` for the wind). `LoogaSkyProfile` holds the sun path, base values and time keys. Each value has a tick box: a
  value that is not ticked stays as the scene component has it. The profile does not write into the components. "Create Profile
  From Scene" saves the current sky as a profile with the same look. Without a `LoogaSky` nothing changes. A change of the sun
  direction redraws all cached shadow pages, so a running time is expensive in dense scenes. Tests: `LoogaSkyProfileTests`.
- Looga Sky bodies: planets with rings, flat pictures (stations) and glowing arcs in a sky profile (`LoogaSkyBody`). A body has a
  fixed place in the sky or an orbit around another body. The player can stand on any body, also on a moon that always shows the
  same side to its planet. Sun path, seasons, moon phases and eclipses follow from the orbits; an eclipse dims the sunlight and the
  sky. Places come from a formula for the time, not from steps. The bodies draw after the skybox, behind the atmosphere and the
  cloud layer, and can light the ambient capture (`Lights Scene`). `Night Light` and the far rim fade out at sunset,
  so the dark side melts into a dark sky. `LoogaGasGiantSurface` bakes a gas giant pattern into a
  texture. Kubera World giant at 4K: 0.26 -> 0.05 ms. Tests: `LoogaSkyOrbitsTests`.
- Looga Sky volumetric clouds: clouds with real depth in the sky profile (tab "Clouds"): amount, height, uneven bases, edges, density,
  high streaks and ripples, wind, and one storm cloud with a flat top. A quarter of a half-size picture gets new rays in each frame.
  The clouds light the ambient capture and the reflections, and throw soft moving shadows on all solid surfaces, water and volumetric
  fog without a redraw of the cached shadow pages (`LoogaCloudShadow.hlsl`). Air in the shadow of a cloud shows no sun glow. Without a set cloud amount there is no pass and no memory.
  The fog pass also draws the clouds in front of land that is farther away than they are, such as a high mountain. The height fog
  takes its colour from a capture without the cloud shapes. "Clear View" makes the clouds fewer along a line to a landmark.
  Graphics option "Cloud Sharpness". The old 2D layer is now the tab "Flat Clouds". Kubera World at 4K: +0.41 to +0.50 ms with
  shadows. Tests: `LoogaSkyCloudsTests`.
  The clouds skip the rays that the scene hides: a small pass finds the farthest scene depth of each block, and rays whose
  block and neighbour blocks are nearer than the cloud base keep the last picture. Kubera World at 4K under a forest canopy:
  0.54 -> 0.24 ms, open view 0.59 -> 0.50 ms.
- Looga Sky Light `Steady Interval` (default 30 frames): while the sun, the atmosphere and the camera height do not change, as at a
  fixed time of day, the sky light captures at this interval. A changing sky keeps the `Update Interval`. Kubera World at 4K:
  0.096 -> 0.006 ms mean.
- Looga Sky stars: up to 50,000 stars from a seed and a star band (a galaxy seen from inside), both in the sky profile. The stars
  turn with the planet, flicker, and lie behind the atmosphere, the clouds and the sky bodies. `Daylight Visibility` shows stars in
  the day sky by a share of the sky brightness. Only the visible stars draw. Without a star value in the profile there is no pass and
  no memory. Kubera World at 4K: below 0.01 ms. Tests: `LoogaSkyStarFieldTests`.
- Canopy sky occlusion: a wind change no longer makes the stored crown profiles old. The profile key and grid use the bounds
  of the meshes at rest (`CanopyProfileBuilder.RestBounds`), not the prototype bounds with the wind reach. A plant whose
  alpha texture streams in during a profile build waits and gets its profile later. Before, it stayed without occlusion
  until the next script reload, so giant crowns looked too light. The least plant height is 1 m at rest (before: 1.5 m with the wind reach). All profiles
  build again once.
- Virtual geometry wind shadows: the shadow of a plant follows the wind when a part of it within the wind shadow distance moves at
  least 0.01 radians per second for the camera. Before, the distance went to the bounds of the plant, so a giant tree over the
  camera drew its whole shadow each frame. Kubera World, 4K, view between two giant trees: shadow levels 1.83 -> 1.13 ms.
- `LoogaWindResponse.LimitToSize`: limits the wind skeleton motion of plants to their size, so all plants show one wind level
  without a setting for each plant. The sway grows with the square root of the plant height, the speed falls with it, and a long branch turns less. All
  materials of one skeleton change together. The rule only reduces motion. Tests: `LoogaWindResponseTests`.
- Texture streaming: in the editor it also starts with the first render after a script reload. An editor in the background did
  not start it, so leaf textures stayed at low mips (grey, blurred leaves) until the editor window had the focus.
- Virtual geometry shadows: the cluster lists of the cached shadow fills have a shared budget of three maximum lists, in
  place of two (25 MB more at most). After a world load or a jump of the camera all levels now fit in one frame. Before, the
  leaf cards of some trees cast no shadow for 10 to 20 seconds, or until the next redraw.
- Foliage on virtual geometry: a triangle under 8 pixels takes the canopy depth, crown direction, leaf variation and color
  variation of its nearest corner, in place of three corners. At native 4K in dense jungle the frame takes 0.4 ms less.
- GTAO: in a player it runs on the async compute queue while the GPU draws the shadow maps
  (`LoogaGtaoRendererFeature.AsyncCompute`). At native 4K the frame takes 0.3 to 2 ms less at half resolution and 1.2 to
  2.7 ms less at full resolution. The Unity editor runs async compute on the graphics queue, so nothing changes there.
- Virtual geometry: one full-screen draw writes the values of all compute shaded materials into the G-buffer, in place of
  one draw for each material with overlapping tiles (`VgCameraRenderer.MergeShadeCopies`). At native 4K in dense jungle
  the step takes 0.4 ms less and the frame about 0.2 ms less. Each shader with a `VgShadeCopy` pass must have the same stencil in it. The resolve has GPU markers
  for its steps: `Looga VG Classify`, `Pixel Binning`, `Compute Shade` and `G-Buffer Writes`.
- Graphics options: `LoogaGraphicsOptions` holds named levels for each feature and the presets Low, Medium, High and
  Ultra, for a game options menu. A level is a temporary override (`LoogaGtaoRendererFeature.QualityOverride`,
  `LoogaShadowRendererFeature.HalfResolutionResolveOverride`), so it never changes a saved asset. A package or a project
  registers its own options. Editor window: Window > LoogaSoft > Graphics Options. It also measures the GPU time of the
  Game view before and after a change. The choices last until the editor closes.
- Virtual geometry compute shading packs the pixels of each material bin (`VgCameraRenderer.PackShadingPixels`, default
  on), as the shade binning of Unreal. The classification makes one pixel list per bin (`VgPixelList*` kernels), and a
  shading group takes 64 pixels of the list, not one 8 x 8 tile of the bin. With foliage only about a third of the
  shading threads had a pixel of their bin. Kubera World, north band: GPU frame -1.4 to -2.2 ms at 2560 x 1440 and -3.3
  to -4.9 ms at 3840 x 2160, the same image; no change at a rock wall. The lists take 4 bytes per screen pixel. Test:
  `VgComputeShadingTests.PixelListsHoldEachPixelOfABinOnce`.
- Virtual geometry streams from a page file in a player (stage S4), as Unreal Nanite streams its bulk data. A Windows
  or Linux player build splits each mesh that can stream (`VgPageFileBuild`, `VgPagedPayload`, data format 8): the
  scene table keeps the resident data and the resident pages, and the other pages go into one page file per scene in
  the streaming assets (`VgPageFile`). The player checks the page layout against the build, reads requested pages
  asynchronously (`VgPageReader`, AsyncReadManager) and installs them when the read finishes (loading pages hold their
  slot). A paged mesh that does not stream reads all its pages once at load. The build stores the wind data of each
  paged mesh with its wind material (`VgPagedPayload.Winds`). One cut now requests every level that it needs (a cluster
  of the cut that is not resident requests its own group), so a camera jump does not wait one readback for each level.
  Fixes: the request stamps share the feedback buffer (8 UAVs in the cut kernels), and content that unloads after the
  scene dispose no longer throws. Menu: Verify Player Page File. Kubera World player (512 MB pool): about 0.9 GB less
  RAM and 0.24 GB less VRAM, the same frame cost, no streaming hitches, build 8.41 -> 7.72 GB. Tests:
  `VgPagedPayloadTests`, `VgPageFileStreamingTests`.
- Virtual geometry hardware raster only (`SoftwarePixels` 0) draws masked foliage again. `VgView.HasSoftwareRaster`
  no longer depends on the software limit, so the raster target clear, the voxel brick raster and the merge still run
  without software clusters (as Unreal Nanite). Before, the coarse brick levels of all masked meshes did not draw.
  Shadow views are not affected (`VgShadowCaster` uses its own raster). `ForceHardwareRaster` still has no brick raster.
  Kubera World: the GPU cost at the default 64 px did not change (9.4-9.5 ms). At 0 px the brick raster adds 0.47 ms.
- Virtual geometry bark stays triangles: opaque one-sided material slots of masked meshes (`VgMaterials.IsSolid`,
  `VgMeshSettings.SolidSlots`) never become voxel bricks. The build groups their clusters apart from the other clusters,
  and the voxel coverage rays skip their triangles. Voxel shells of bark let rays through to the far side, which drew
  dark speckle on trunks at 12-20 m (Kubera World: Jungle Pine 1). Kubera World: 10 tree meshes rebuild, frame cost
  equal (22.7 ms off, 22.2 ms on, at the stage S3 cost spots), 15-25 % more triangles in view. Meshes without solid slots
  keep their cache keys. Test: `VgBrickTests.SolidSlotsKeepTriangles`.
- Virtual geometry streams its mesh data, as Unreal Nanite (stage S3). The pages of each streamed mesh install on demand
  into a fixed slot range of the mesh pool (`VgScene.StreamingPoolBytes`, default 512 MB); the cluster records, the
  hierarchy, one state word per cluster and the root pages stay resident. The cut (`SelectCluster`) draws a streaming
  leaf where finer data is missing (no holes), requests the missing group once per frame (camera views before shadow
  views) and marks the used page slots. `VgPageStreamer` installs requested groups with their missing parents first, up
  to 128 pages per frame, and evicts the least recently used pages that no view drew from in the last 2 s and that no
  resident child group needs. Row fix-ups run in the new `VgScatterRows` kernel. `VgScene.StreamGeometry` (default on)
  applies to `VgScene.Default`; other scenes stream with `StreamsGeometry`. Kubera World: VG mesh data 628 MB on the
  GPU instead of 1,260 MB, no holes at 300 m/s, new spots settle in under 1 s, the same frame cost. Tests:
  `VgStreamingTests`.

- GPU-resident instance ranges no longer turn off instances of other populations. A range that grows a population
  clears its new slots before the storage rebuild, on the old block of the shared `InstanceStore`, and that clear
  stopped at the new capacity instead of the end of the block. It wrote zero slot states into the start of the next
  block, so whole ranges of other populations stopped drawing (since stage F 8b). Kubera World: grass ended at tile
  seams and in patches; 60 of 66 streamed detail populations had dead ranges. Test:
  `InstanceGpuStorageTests.GrowthClearKeepsTheNextStoreBlock`.
- Virtual geometry meshes upload as pages (streaming stage S2, all pages resident): the cluster records, attribute
  ranges, card records and hierarchy in one resident range, each `VgPageLayout` page in its own range of the mesh
  pool, and the cluster records point into their pages (as the Nanite fix-ups of an installed page). The shaders read
  the same words, so the image does not change. `VgScene.PagedMeshData` (default on) switches back to one range per
  mesh for comparisons. Kubera World: look at the noise floor in 4 views, editor frame 22.2 / 21.9 ms paged against
  21.8 ms in one range. Test: `VgSceneTests` checks the paged layout word by word.
- Virtual geometry page layout (`VgPageLayout`, streaming stage S1): the cluster payload of a mesh in 128 KB pages as
  Unreal Nanite pages, from existing mesh data (no rebuild). Root pages up to 32 KB hold the root clusters; the other
  groups fill the pages from coarse to fine, in Morton order in a level, and a group can span pages at cluster
  boundaries. Each page lists the pages of the coarser clusters made from it. The cluster records and attribute ranges
  stay resident. Kubera World: 1,153 MB of payload in 9,489 pages (97 % full), 83 MB resident. Not used by the
  renderer yet. Test: `VgPageLayoutTests`.
- Virtual geometry camera cluster lists keep their largest size, as Unreal's fixed Nanite cluster budgets. They used to
  shrink after 600 quiet frames, so the next denser view dropped clusters (random missing rocks and leaves) until a
  readback grew them again. `MinimumClusterCapacity` is removed (it only bounded that shrink). A camera frame that
  drops clusters and grows the lists raises `VgCameraRenderer.CameraListsGrew`; the editor redraws its views then, so
  the frame with missing clusters no longer stays on a Scene view (it draws only on demand).
- The Looga/Sky Atmosphere skybox draws exactly on the far plane. Unity draws the skybox mesh a little inside the
  far plane, so with a small camera near clip plane (0.01 m and less) its depth was larger than that of far terrain
  and the sky covered it (only the fog silhouette of a 36 km backdrop peak showed in a Scene view).
- Sky tests compare the device depth with the clear value. The deferred lighting composite, GTBN, Impasto, the shadow
  page marks, the receiver depth bounds and the screen-space shadow resolve took a device depth of 1e-6 or less as
  sky. The device depth is about near / distance, so with a near clip plane of 0.01 m all pixels beyond 10 km were
  sky.
- Virtual geometry shadows: small casters stay out of the coarse shadow levels, as Unreal keeps "detail geometry" out
  of coarse virtual shadow pages (`IsDetailGeometry`). The coarse levels are the coarsest levels that keep their whole
  window without screen requests (`LoogaShadowCasterView.Coarse`, the 4 always resident levels of the GPU page table).
  There an instance or range slot whose shadow footprint (twice its bounds radius in texels) is under
  `CoarseShadowPixels` (default 1, Unreal `r.Shadow.Virtual.CoarsePagePixelThresholdStatic`) draws nothing into the
  level fills, and under `CoarseDynamicShadowPixels` (default 4, `...DynamicNanite`) nothing into the level's dynamic
  wind view. A range whose largest instance is under the threshold skips all its slots. The finer levels hold only the
  pages that the screen reads and keep every caster. Settings on the Looga Virtual Geometry feature; `VgCameraRenderer.AllowCoarseCasterCulling` switches it
  off for comparisons. This lowers the coarse fill list need of the GPU-resident detail ranges. Test:
  `VgCoarseCasterTests`.
- GPU-resident populations with skeleton wind now draw through virtual geometry ranges, under the same
  `InstanceVirtualGeometryHost.AllowSkeletonWind` rule as other populations. `AllocateRange` keeps the largest scale of
  the range for its wind (`VgRange.MaximumScale`). Kubera World: all GPU-resident detail kinds with virtual geometry
  (605 k instances) draw as virtual geometry; only two small ground leaf kinds stay on meshes by the triangle rule.
- Virtual geometry ranges apply the camera view rules of the mesh path (`VgRangeView`): view distance, view fade and
  stable distance thinning, with the same stable fraction of each slot as the instance culling, so a range draws the
  same instances as the meshes (Unreal also culls Nanite foliage by a cull distance). The route builds the rules from
  the population quality. Shadow views do not apply them yet. The range entry grows to 28 words. Test:
  `VgRangeTests.ViewRulesCullLikeTheMeshPath`.
- Virtual geometry skeleton wind for instance ranges (the shape of Epic Dynamic Wind: shared per mesh, chosen per
  instance on the GPU). For each wind mesh of a range, `VgWindSlices` writes 48 phase slices (three turns of the
  instance phase, 16 slices each) with the push and swing of each bone at strength 1. A range moves while its mesh can
  move one pixel at its bounds (`VgWind` moving set). Each frame `VgWindRangeStates` writes the state of each slot of a
  moving range: the object space wind, the strength, the slice coordinate, the interaction offset and the cut level of
  the 1 pixel rule. The position sites blend two slices times the strength and build the turn axes from the wind of the
  slot (`VegetationSkeletonAxes`, shared with `VegetationSkeletonJointAt`), so the axes are exact. A moving range within
  the wind shadow distance is in the shadow dynamic set: `VgCullRanges` keeps it out of the cached fills and draws it in
  the dynamic wind views, and a change reports its bounds. The range entry grows to 20 words (largest scale and the wind
  row). `VgRange.MaximumScale` is required for ranges with wind materials. Tests:
  `VgWindTests.MovingRangeDeformsLikeWindInstances`, `VgWindTests.FarRangeRestsAndDynamicChangesReportBounds`.
- Virtual geometry shadow fill budget: when a fill slot needs room, the other members now trim to their peak need and
  a sixteenth (`VgCapacity.TrimToPeaks`, `VgCapacity.Tight`), not only when their need fell to a quarter. The peaks of a
  budget member age after `VgCapacity.BudgetPeakSeconds` (10 s, real time). Before, the members that grew first kept
  their growth margin of a quarter, so the budget stayed full after a world load: in Kubera World the coarsest shadow
  fill got 1.09 M entries for a need of 1.37 M and dropped ~270 k clusters in every fill. Its cast shadows were lighter
  and patchy. Test: `VgCapacityTests.BudgetMembersGrowWithinTheBudgetAndTrimToTheirNeed`.
- Virtual geometry instance ranges (the shape of Unreal GPU Scene ranges): `VgScene.AddRange(VgRange)`, `RemoveRange`,
  `SetRangeCount`, `SetRangeStore` and `MarkRangeChanged` draw GPU-written instances whose transforms and slot states
  are in the shared `InstanceStore`. The CPU keeps no record for an instance. Range slots start at
  `VgScene.RangeSlotBase` (2^24) in the index space of the instance slots: 4 bytes for each slot (its range) and 16 words
  for each range (shared data, store addresses, bounds, count). `VgLoadInstance` and the other instance helpers of
  `LoogaVgData.hlsl` read a range slot from the store; an inactive slot state or a slot past the count is dead. The
  cull tests each range against the view first (`VgCullRanges`), then culls only the slots of the visible ranges
  (`VgCullRangeSlots`, indirect; kernels appended at the end of `LoogaVgCull.compute`). A range reports its bounds to the
  shadow change sink when it starts or stops drawing, when its count changes and after a GPU write. Every pass that
  reads instances binds the range buffers (`VgScene.BindInstances`). Range instances have no wind and no custom data
  yet. Tests: `VgRangeTests` (a range draws like the same instances added one by one).
- GPU-resident instance renderers draw through the virtual geometry sink: each instance range of a prototype with
  virtual geometry becomes a sink range (`IInstanceVirtualGeometrySink.AddRange` and the other range calls) that reads
  the transforms of the population block. The sink range follows store moves and storage rebuilds. Prototypes with
  moving vertices keep their meshes until ranges get wind. New lever `InstanceVirtualGeometryHost.AllowGpuRanges`
  (default true). Kubera World: Jungle Under 1/2 and Jungle Debris Rocks 1 (323,528 instances) draw as virtual geometry.
  Tests: `VgInstancingTests.GpuResidentRangesFollowTheSink`.
- GPU-resident instance populations share one storage (`InstanceStore`, the shape of the Unreal GPU Scene): one raw
  data buffer and one slot state buffer with block allocators, in place of two buffers for each population. BRG batch
  metadata, the write, clear, initialize and move kernels (`LoogaInstanceWrite.compute`) and the cull
  (`LoogaInstanceCulling.compute`, `_InstanceDataBase`, `_SlotStateBase`) address the block of the population; a
  rebuild moves its ranges inside the store buffer. The store grows by a quarter and copies the old contents to the same
  offsets; when the free space passes a quarter of the live blocks, `TryCompact` packs the blocks (a sixteenth of
  headroom). After both, the owners re-register their batches (`IInstanceStoreOwner.Relocated`). Other systems
  (virtual geometry, stage F step 8) can read every GPU-resident instance with one binding. Kubera World: 66.9 MB of
  live blocks in a 73.5 MB store after compaction (+6.6 MB headroom). Test hook `TryReadStorage` reads a block back.
  Tests: `InstanceGpuStorageTests` (new `StoreGrowthAndCompactionKeepTheBlocks`).
- `InstanceVirtualGeometryHost.AllowStillVegetation` (default true): false sends the still vegetation prototypes
  (`InstancePrototype.IsStillVegetation`: a Looga vegetation material and no vertex motion, such as rigid plants,
  trunks and logs) back to their meshes. The other prototypes keep their route. A benchmark lever beside
  `AllowSkeletonWind`, for the stage F ground-plant comparison. Tests: `VgInstancingTests`.
- Foliage ignores the minimum triangle count of the virtual geometry rule (`VgMeshRule.Check(mesh, foliage)`): a
  mesh whose masked materials build as opaque leaf geometry, or a mesh with a wind skeleton material (`VgMeshCache`,
  editor and player table builds), gets virtual geometry also below 1,000 triangles. Unreal enables Nanite on foliage
  where it can, and the leaf cutout adds triangles. Rocks and props keep the rule. Kubera World: Elephant Ear,
  Heliconia and the Dry Rose Bush (wind skeleton or leaf cards) draw as virtual geometry. Small terrain detail cards
  (Jungle Under 1/2 Detail) have data now, but GPU-resident renderers keep their meshes until the detail instances can
  reach the sink. Test:
  `VgMeshCacheTests.TheRuleSkipsSmallSkinnedAndBlendShapeMeshes`.
- `InstanceShaderInspection.CanDeform` now reads the material values for a shader with a Looga deformation or
  displacement tag. A Vegetation material moves its vertices only when a wind amplitude (`_WindParams.x`,
  `_BranchWind.x`, `_LeafWind.x`), the interaction (`_InteractionParams.x`), the ground conform limit
  (`_GroundParams.z`) or the billboard is not zero, or the wind skeleton is on. Unreal draws a Nanite mesh as still
  when its material has no World Position Offset. Before, each material of a tagged shader moved, so rigid
  `LoogaSoft/Foliage` and `LoogaSoft/Bark` plants (shrooms, spores, rigid trunks and logs) kept their meshes instead of
  virtual geometry, and their shadows stayed dynamic. Shaders without a Looga tag keep the property name rule.
  `LoogaShadowRendererSource` no longer caches the answer for each shader. Tests:
  `InstanceShaderInspectionTests.VegetationMaterialMovesOnlyWithItsValues`, `VgInstancingTests`.
- Fix: the shadow dynamic set of the virtual geometry wind (`VgWind.UpdateDynamic`) no longer tests every wind instance
  on the CPU for each camera. Only an instance within `ShadowDistance` of the camera can join the set, so the wind
  instances now sit in a grid of 32 m ground cells (by the center of their world bounds, placed again after
  `VgScene.SetTransform`), and each update tests the instances of the cells near the camera and the instances in the set.
  The result is the same set. Kubera World (294,826 wind instances since the plants moved to virtual geometry): 37.4 ->
  0.06 ms for each update in the editor; the player main thread was about 46 ms slower with the foliage on virtual
  geometry than on meshes. Unreal evaluates its position invalidation range on the GPU. Test:
  `VgWindTests.DynamicSetTakesTheInstancesNearTheCamera`.
- Fix: the cluster, level and triangle debug views of URP cameras no longer change their colors each frame. The debug
  pass read the visible list that the last pass had bound (the Looga Shadows page fill runs after the visibility pass
  and binds the lists of the virtual geometry shadow views), and the visible list changes its order each frame. The
  pass now binds the lists and the visibility of its camera's view again, as `RecordDebugStandalone` does (an unsafe
  render graph pass). The shading was correct: the resolve runs before the shadow pass. Kubera World readback: the
  camera drew the same instance, cluster and triangle at 77 of 77 samples in three frames, with other list entries.
- Fix: opaque leaf geometry (the leaf cutout) no longer shows cracks along the card triangle edges up close. Each card
  triangle traces its leaf outline alone, and the two triangles of a shared edge did not put the same vertices on it:
  the marching squares cut each triangle corner by up to a texel, and the simplified outline then ran as a chord
  slightly inside the edge (T-junctions and thin gaps). The 1/2048 m position grid of the mesh data moved those
  vertices off the neighbour's edge, so near leaves showed dashed cracks of the background (Kubera World: Jungle Bush 2
  at 1-2 m). `VgLeafOutline` now moves outline points within 1.5 texels of a card corner onto the corner and points
  near a card edge onto the edge, and an edge run keeps only its two end points; the cutout gives exact weights for
  points on an edge. A fully covered shared edge now has the same two corners in both triangles, as the watertight
  source geometry that Unreal Nanite expects. Jungle Bush 2: shared card edges with the same vertices on both sides 95 %
  (was 29 % of the covered ones; the rest differ only at the leaf border). The cutout version is 2, so all opaque leaf
  data builds again. Test: `VgLeafCutoutTests.SharedCardEdgesHaveTheSameVerticesInBothTriangles`.
- Fix: a population that moves to the virtual geometry sink no longer disappears until its mesh data is on the GPU.
  `VgScene` uploads mesh data over frames (`MeshUploadBytesPerFrame`, 8 MB), and an instance draws only from the flush
  that uploads its mesh. Before, the instance renderer stopped the meshes of the population at once. Kubera World:
  after the skeleton wind lever came back on, 34 meshes (1.18 GB) took about 25 renders to upload, and the last kinds
  (the newest material bins) showed the terrain in their place. Now the population draws its meshes and mesh shadows
  until the sink draws it. New `IInstanceVirtualGeometrySink.Draws(handle)` (implementers must add it) and
  `VgScene.IsMeshResident(handle)`. The VG flush runs before the cameras cull, so the switch has no gap and no double
  draw. The route reason tells "The virtual geometry data is not on the GPU yet." meanwhile. Unreal Nanite draws an
  instance after its root pages are resident; small root pages keep that wait short there. Tests:
  `VgInstancingTests.MeshesDrawUntilTheSinkDrawsThePopulation`, `VgSceneTests` (upload spread).
- Fix: a new camera view no longer drops whole instances until its cluster hierarchy lists grow. Each view starts
  with 16k node and 64k candidate entries, and the lists grow only from the asynchronous statistics readback. In the
  dense Kubera World play area a view needs 163k-262k candidates, so the first frames of a new view (a capture camera,
  a new scene view, a view that came back after `UnusedViewFrames`) did not draw some trees. Now
  `VgCameraRenderer` keeps the largest node and candidate capacity that a live view grew to, and a new view reserves
  that size (`VgView.ReserveHierarchyLists`), as the renderer-wide tile list minimum. Unreal Nanite has no such
  transient: its node and candidate buffers have fixed budgets for all views (`r.Nanite.MaxNodes` 2M,
  `r.Nanite.MaxCandidateClusters` 16M). Kubera World: a new camera draws the dense spot fully from its first frame;
  50k forest camera time unchanged (inside 14.45, edge 10.58, overlook 6.96, high 9.02 ms; 7b2 gate 14.55, 10.88,
  6.97, 9.23 ms). No automated test: the growth needs the GPU statistics readback.
- `InstanceVirtualGeometryHost.AllowSkeletonWind` (default true): off sends the virtual geometry prototypes that deform
  with a wind skeleton (trees and plants drawn as skinned virtual geometry) back to their meshes, while the other
  virtual geometry prototypes stay on the sink (as the Unreal switch `r.Nanite.AllowSkinnedMeshes`). A lever to compare
  skinned foliage on virtual geometry with its meshes (look review, player A/B). The instance renderers move only the
  populations whose route changed. Kubera World: 35 foliage kinds (294,767 instances, 1.18 GB of VG data) move, 19 rock
  and prop kinds stay. Test: `VgInstancingTests.InstancesFollowTheSink` (a still prototype ignores the lever).
- Virtual geometry cluster selection traverses the cluster hierarchy on the GPU, as Unreal Nanite (UE 5.8
  `NANITE_CULLING_TYPE_NODES`: one dispatch for each hierarchy level, no persistent threads). `VgScene` builds the
  `VgClusterHierarchy` of each new mesh without an assembly (~0.8 ms per 1000 clusters, `HierarchyBuildMilliseconds`)
  and writes it after the streams of the mesh range: 16 words for each child of a node (culling, LOD and parent
  spheres, smallest LOD error, largest parent error, child node or first leaf entry, node marker or leaf cluster count),
  then the leaf entries; mesh table word 29 is its first word (0: none), word 30 the node count | depth << 24 (about
  6 % of the cluster records). New kernels at the end of `LoogaVgCull.compute`: `VgPrepareNodes` starts a pass (level
  0 = the root of each instance of the pass), `VgSelectNodes` tests each child of each node entry of a level with
  Unreal's conservative tests (`ShouldVisitChildInternal`: the largest parent error at the nearest point of the parent
  sphere, for a leaf also the smallest LOD error at the farthest point of the LOD sphere) and the view (sphere grown by
  the wind reach, page fill test), and adds child node entries or the clusters of a leaf as candidates; as Unreal
  `NodeCull`, each level writes the count, first entry and dispatch of the next level into two alternating level
  argument buffers, with one list atomic per group. `VgPrepareCandidates` and `VgSelectCandidates` then test each
  candidate with `SelectCluster` and the same defer, part and list path as the scan, so both select the same clusters.
  Instances of meshes without a hierarchy (assemblies) list the spans of their scan in level 0; the span pass runs only
  while such a mesh is resident (`VgScene.ScanMeshCount`). The node and candidate lists of each view grow from the
  statistics (words 24 and 25, `VgView.GrowHierarchyLists`; `VgViewStatistics.HierarchyNodes` /
  `HierarchyCandidates`); a frame that overflowed redraws the shadow fills as for the other lists. Same clusters, same
  image (test forest without wind at the noise floor in four views). Test forest of 50,000 trees with wind, one session:
  VG Select Main + Post inside 0.804 -> 0.566 ms, edge 0.865 -> 0.562, overlook 0.839 -> 0.496, high 0.808 -> 0.458;
  camera inside 14.61 -> 14.55, edge 11.10 -> 10.88, overlook 7.08 -> 6.97, high 9.57 -> 9.23. A first version with a
  prepare dispatch before each level cost +0.1 to +0.3 ms camera in the shadow views (many small selections each frame).
  Tests: `VgSceneTests` checks the hierarchy words.
- `VgClusterHierarchy` (Runtime): the culling hierarchy of the clusters of a mesh, as the Unreal Nanite hierarchy (UE
  5.8 `NaniteEncodeHierarchy.cpp`). `Build` reads only the cluster records: leaves are the clusters of one group (at
  most 64), each level of detail gets a complete top-down tree of 4 children (split on the axis with the smallest box
  area), and a root joins the level trees. Each child stores spheres that hold the culling, LOD and parent spheres, the
  smallest LOD error and the largest parent error. `Select` is the CPU reference of the traversal with Unreal's
  conservative tests. The renderer traverses it on the GPU (entry above). Test forest VG parts: the oak (59281 clusters) gives 1005 nodes and
  3011 leaves in 72 ms; the traversal tests 4 to 14 % of the clusters of a full scan for the same cut. Tests:
  `VgClusterHierarchyTests`.
- Virtual geometry cluster selection: the long scans of near instances are shared by many groups (as Unreal Nanite
  spreads the hierarchy of a near instance over the groups of each level). `VgSelectClusters` (`LoogaVgCull.compute`)
  scans the first 16 chunks of 64 clusters of its instance; only when the scan goes on past them does thread 0 find
  where it stops (`ScanChunks`, a binary search with the same test as the scan) and list the rest as spans of 16 chunks
  in `_VgSpans` (`VgView.SpanCapacity` = 16384; spans past it stay with the group). The new kernels `VgPrepareSpans`
  and `VgSelectSpans` (one group for each span) run after the selection of each pass (`VgView.RecordSelect`). Assembly
  parts keep one scan. The select arguments now start zeroed. Same clusters, same image (test forest without wind at
  the noise floor in four views). Before, one group scanned all 59281 clusters of a near tree of the test forest while
  the rest of the GPU waited. Camera ms in one session: inside 16.11 -> 14.34 (VG Select Main 1.375 -> 0.358); edge,
  overlook and high within noise (Select Main +0.012 ms at most).
- Virtual geometry voxel bricks, as Unreal Nanite (UE 5.8): (1) the brick raster (`LoogaVgRaster.compute`
  `RasterBrickPixels`) tests the nearest depth of the brick box against the visibility target before it casts the
  pixel ray, and casts no ray when the target is already nearer (`OcclusionTestPixel` in `NaniteRasterizer.usf`);
  (2) a brick box is the bounds of its occupied voxels (`VgMaskBounds` from the voxel mask, as the brick bounds of
  `NaniteEncode.cpp` `BlockBounds`), not the whole 4^3 grid: smaller screen rectangles, a nearer depth for the test,
  smaller brick shadow casters (`LoogaVgShadowBricks.hlsl`), and the march (`LoogaVgBrickMarch.hlsl`) enters only
  those bounds. No data change. In a forest seen from the ground most brick pixels were behind nearer crowns: the test
  forest inside view cast 146 M brick pixel rays for 3.7 M screen pixels (8.7 % hit); now 67 M rectangle pixels and
  20 M rays. Same image (test forest without wind at the noise floor in four views). Test forest of 50,000 trees with
  wind, camera ms in one session: inside 18.68 -> 16.34, edge 13.41 -> 11.55, overlook 8.27 -> 8.02, high 10.91 ->
  10.20; brick raster inside 4.77 -> 2.70, brick shadow clipmaps inside 1.81 -> 1.46.
  (3) `VgRasterBricks` shares the pixels of the small bricks of its voxel cluster over the group
  (`RasterBricksShared`, as Unreal `BRICK_TRACE_WORK_REDISTRIBUTION`): for each round of 64 bricks a prefix sum of the
  pixel counts, each thread takes one pixel at a time and finds its brick by a binary search, the pixels that pass the
  early depth test go into a groupshared queue, and every thread casts one ray when the queue holds 64. Before, a
  thread drew a whole brick, so a wave cost as much as its largest brick. The same ray per pixel (`MarchBrickPixel`), so
  the same image (noise floor). Camera ms in one session: inside 16.72 -> 16.05, edge 11.86 -> 11.20, overlook 7.67 ->
  7.20, high 10.53 -> 9.78 (brick raster inside 3.06 -> 2.39, high 2.23 -> 1.48).
- Virtual geometry compute shading (on by default; `LoogaVirtualGeometryFeature` "Compute Shading",
  `VgCameraRenderer.ComputeShading`): as Unreal 5.4 shades Nanite materials in compute for each shading bin, a material
  whose shader names a compute form in the subshader tag `VgShadeCompute` shades the pixels of its bin in compute
  (`VgComputeShading`, kernel `VgShadeTiles`, one 8 x 8 group for each tile of the bin; `LoogaVgClassify.compute`
  writes the dispatch arguments, `VgView.BinDispatch`). The kernel runs the same material as the resolve pixel pass
  (the foliage resolve body moved into `LoogaFoliageVgShade.hlsl`; `Resources/LoogaFoliageVgShade.compute`,
  `Resources/LoogaBarkVgShade.compute`) and writes the G-buffer values to a shade target (20 bytes for each pixel,
  `LoogaFoliageVgShadeTarget.hlsl`), because URP G-buffer targets have no random write access. The new
  `VgShadeCopy` pass of Looga Foliage and Looga Bark then draws the tiles of the bin as `VgResolve` does (depth test,
  stencil) and copies the values. The material values go to the compute shader by name; globals that a feature sets
  only while it is on (tag `VgShadeOptionalTextures`) get a black texture when unset. Frames with a shadow mask,
  mixed lighting, rendering layers, decals, screen-space irradiance, probe volumes or vertex / mixed SH use the
  resolve pass (`VgComputeShading.Supported`). `VgShadeCopy` is a virtual geometry pass
  (`VgMaterials.ShadeCopyPassName`): Looga Instancing skips it, a build without the feature strips it. The radiance
  probe volume (`LoogaIndirectLighting.hlsl`) now samples level 0 (one mip level; compute has no screen derivatives).
  Same image (test forest without wind at the noise floor in four views). Test forest of 50,000 trees with wind,
  camera ms: high 13.3 -> 9.9, overlook 9.35 -> 7.66, inside 19.9 -> 17.2, edge 14.1 -> 12.2. The resolve pixel
  shader was instruction-fetch bound. Tests: `VgComputeShadingTests`.
- Virtual geometry resolve: the tile classification (`LoogaVgClassify.compute` `VgClassifyTiles`) writes the material
  bin of each pixel, and the voxel of a brick pixel, into `VgView.PixelBins` (R16 uint: bin + 1, voxel + 1 << 9). A
  bin draw of the resolve (`LoogaVgResolve.hlsl` `VgLoadResolvePixel`) reads it first: a pixel of another bin of the
  tile stops before its record loads, and a brick pixel takes the voxel without a second march (as Nanite shades each
  pixel once). Without a classification this frame (`_VgPixelBinsValid` 0, a 1 x 1 placeholder bound) or a code of 0,
  the pixel takes its own bin test as before. The foliage resolve (`LoogaFoliageVgResolvePass.hlsl`) reads the corner
  values of a brick pixel once (its three corners are one voxel). Same image (test forest without wind at the noise
  floor). Test forest of 50,000 trees with wind: camera high 13.75 -> 13.33 ms, inside 20.36 -> 19.92 ms.
- Wind skeleton baker (`LoogaWindSkeletonBaker`): `SubmeshKind.Mixed` for a plant whose stems and leaves share
  one material. Each island is a leaf when it is an open sheet that faces mostly one way (area weighted normal sum at
  least 0.3 of its area), else bark (a stem tube or a closed body). `Transfer` sorts the target islands the same way.
  A plant without bark (a fern) now has one root element for each leaf island, turning at its vertex nearest to the
  base of the plant, as the fronds of Pivot Painter data; before, the whole plant was one rigid element. Leaf roots
  get their own sway phase. New `minLeafLength` argument of `Bake`: shorter leaves ride their bark element, as Pivot
  Painter data of a bush with small leaves (fewer bones in the virtual geometry palette). Kubera World bakes the pack
  plants whose Pivot Painter data does not fit their mesh.
- Virtual geometry voxel brick shadow casters (`LoogaVgShadowBricks.hlsl`, passes `VgShadowBricks` and
  `VgShadowPagesBricks`): the vertex function now sets up each brick once, as Unreal Nanite does in
  `ClusterTraceBricks`: the ray start in grid units of the brick (it interpolates), the ray direction, the voxel edge
  and the occupancy mask go to the pixel function, which now runs only the march. Before, every shadow texel loaded
  the instance, cluster and brick records again and repeated the wind placement of the brick (the bone chain). An
  empty brick slot of a voxel cluster also skips the instance load. Same shadows: the test forest without wind from
  three views (inside, overlook, high) differs from the old shader as little as two runs of the new one (a ray start
  one metre off, a first draft, showed clearly above that). Test forest of 50,000 trees with wind, view inside: shadow
  clipmaps 4.66 -> 2.96 ms, camera 24.4 -> 22.6 ms.
- Virtual geometry brick shadow casters draw indexed boxes: each brick slot of a voxel cluster has 8 corner vertices
  and 36 indices (`VgShadowCaster.CreateBrickIndices`), so the vertex function and the wind placement of the brick
  (the bone chain) run about once for each corner instead of once for each of the 36 box vertices. New kernel
  `VgBrickIndexedArgs` (appended at the end of `LoogaVgCull.compute`) writes the indexed arguments of each shadow view
  (`VgView.RecordBrickIndexedArguments`). The two brick passes cull back faces; the brick ray now starts outside the
  4^3 grid on the light side, so either side of the box gives the same caster depth: the result does not depend on
  the winding of a view or of a mirrored instance. `_VgBrickIndexed` = 0 (scripts older than the
  shader) keeps the old draw. Test `TheBrickShadowPassWritesCasterDepth` compares the indexed and the old draw texel
  by texel. Test forest without wind at the noise floor of the old shader. Test forest with wind, view inside: shadow
  clipmaps 2.87 -> 1.91 ms, camera 21.8 -> 20.3 ms.
- Scene data assets: `InstanceSet` keeps its placements in a binary `SceneDataAsset` next to the scene instead of
  the scene file (`ISceneDataOwner`; `SceneDataSaving` writes "scene folder/scene name/type id.asset" when the scene
  is saved and the data changed). Unity writes the asset in binary (`PreferBinarySerialization`) also in a text
  project, so the placements no longer fill the scene with text: in Kubera World they were 83 MB of the 218 MB scene.
  The set keeps the placements in its serialized entries while they differ from the asset, so an unsaved change
  survives a domain reload, and old scenes, prefabs and copies keep loading their inline placements (the entry field
  is now `StoredPlacements`, formerly `Placements`). The first save of a scene moves the data to the asset. When a
  scene opens, the data assets in its folder that no component uses (deleted components) go to the trash. This runs
  at open, where no undo can restore a deleted component, and not when a script fails to compile, a script is missing
  or a prefab asset is missing (their components would look deleted).
- Foliage ground blend from the terrain surface cache (`LoogaFoliageGround`, `LoogaFoliageCore.hlsl`): the root
  of a plant now takes the whole ground material with the color weight, and not only the ground color: the
  normal, and the smoothness, occlusion and metallic from the cache alphas (as `VegetationGroundBlend` reads them).
  Before, in shade, where the sky light depends on the normal, grass blades that face the bright horizon were
  lighter and grayer than the ground under them, while the sun light matched. The lit passes pass the surface
  occlusion; an overload without it keeps the auxiliary normal pass call unchanged. The runtime virtual texture
  branch is unchanged. The virtual geometry resolve (`VgResolve` pass of `Looga Foliage.shader`) now runs the same
  cache blend: it compiles `LOOGA_GROUND_CACHE` and gives the pivot height of the virtual geometry instance
  (`LoogaFoliageGroundPivotY`). Before, plants drawn as virtual geometry took no ground color at all.
- Instancing upload ring: a large upload now patches the GPU data. `InstanceUploadRing.TryPatch` gave each upload
  segment one `PatchRawBuffer` dispatch of `count / 64` groups. A segment above 4,194,240 words (65,535 groups)
  failed with "Thread group count is above the maximum allowed limit", and the GPU kept the old data. In Kubera
  World a stamp wrote about 7 million placements into one `InstanceSet` entry and hit this limit. Each staging
  table of the ring also grew to the largest upload, rounded up to a power of two, and kept that size: about 1 GiB
  for that stamp, in each of three tables, for each population. The ring now stages no more than
  `MaximumStagingWords` (2^18 words, 1 MiB) for each table. A larger upload uses the `SetData` path, which keeps no
  persistent memory. The limit is below the dispatch limit, so each segment uses one dispatch. The ring also uses
  the first free table, so steady uploads keep one table. Kubera World had 95.8 MB in 152 tables of 1,369 rings
  before this change. `InstanceUploadWriter.TryWrite` now declines a buffer without
  `GraphicsBuffer.UsageFlags.LockBufferForWrite` before the lock. Population buffers have no such flag, so each
  segment of the `SetData` path threw and caught an exception first. Tests:
  `RingPatchStagesUpToTheLimitAndRejectsLargerUploads`, `FlushUploadsPopulationAboveDispatchGroupLimit` (180,000
  slots, readback), `TryWriteMapsOnlyBuffersWithTheLockFlag`.
- Instancing population culls: a population above 4,194,240 slots (65,535 groups of 64) culls again. The select,
  LOD, mesh LOD, cull and history clear passes dispatched `HighWater / 64` groups in x, so Unity rejected the dispatch.
  `InstanceRenderer.DispatchSlots` now adds rows of 65,535 groups in y, or in z for `CullParts` and
  `CullPartsGrouped`, which use y for the part. The kernels read the slot with `DispatchIndex`. A one-row dispatch
  gives the same slots as before. Select groups past the high water mark write no cluster. Such a population does not
  use the indirect cluster list cull, which has one group for each listed cluster in x only. Test:
  `ClearHistoryClearsSlotsPastOneDispatchRow`. `InstanceGroupedCullTests` now sets `_PartPages`, `_MergePages` and
  `_PartData` on the shared culling shader. With a scene open, the shadow cull left the page flags set, and the
  `Cull` case found no visible slots.
- Instancing GPU storage: range writes, clears and moves of more than 4,194,240 instances in one range, and the
  storage initialization of a capacity above that, run again. They used x groups only. `InstanceRenderer.DispatchRanges`
  keeps the range in y and adds rows of 65,535 groups in z. A write of more than 65,535 ranges uses several dispatches
  (`_WriteRangeBase`). `InitializeStorage` and the `DeriveItems` test pass use `DispatchSlots`. `WriteRanges` and
  `MoveRanges` clamp their loop counts to the bound buffers. Test: `ClearRangesCoversLongRangesAndManyRanges`.
- Virtual geometry mesh pool: the meshes after the first 1 GiB of the pool draw again. The pool had raw and
  structured targets, and Unity (6000.3, D3D12) gives such a buffer from a size of 1 GiB a structured view of only
  (4 x size) mod 4 GiB bytes (measured: a 1,200 MB buffer reads wrong values from 704 MB, the 1,311 MB Kubera World
  pool reads 0 from 948 MB; a structured-only buffer of 1,200 MB reads to its end). The shaders read the cluster
  records through that view, so the meshes uploaded after that point drew nothing or only some sticks. In Kubera
  World these were the Stamp Placements groves after a script reload, and every new prefab that a stamp added in a
  running session (it uploads at the end of the pool). The pool (`VgScene.MeshData`) is now a structured buffer
  only (`VgScene.CreatePool`); the bit streams are read as 16-byte rows too (`VgMeshWord`, `VgMeshWords2`,
  `VgMeshWords4` in `LoogaVgData.hlsl`; `_VgMeshData` is removed), and a pool growth or shrink copies rows
  (`VgCopyRows`, `LoogaVgScene.compute`). The mesh table and the instance buffers stay raw and structured (they are
  small). Test: `LateMeshDecodesAfterPoolGrowth`.
- Looga Instancing texture streaming measures the UV density of a mesh without Read/Write in the editor through a
  temporary copy of its GPU buffers (`VgMeshSource.AcquireReadable`). Before, `MeshUvDensity.TryMeasure` read such a
  mesh with `Mesh.AcquireReadOnlyMeshData`, which throws when the editor has dropped the CPU copy of the mesh (it
  does so when it loads the mesh again). The exception came once per camera update and nothing was cached (Kubera
  World: `Jungle_tree_var3 Jungle_tree_var3_LOD0`, a wind skeleton mesh asset). The first request for a mesh now
  resolves all its submeshes from one read and caches each result, also the fallback (stored table value, then
  Unity's UV distribution metric). A mesh that cannot be read logs one warning. Players still measure only readable
  meshes. Test: `MeshWithoutReadWriteIsMeasuredInTheEditor`.
- Looga Atmosphere light shafts: the bloom downsample (`Looga Light Shafts.shader`, `FragDownsampleBloom`) treats a
  scene color that is not a number or infinite as black. Before, one such pixel (a rare virtual geometry voxel brick
  pixel at a tree) went into the half-size bloom image, the three radial blurs spread it along the line away
  from the sun, and the bloom added it to the scene as a row of black blocks that grew toward the camera. Kubera World
  Scene view: 8 to 11 of 100 frames with up to 2,884 NaN pixels before, only the 1-pixel source after.
- Virtual geometry voxel bricks: `VgBrickPixelVoxel` (`LoogaVgData.hlsl`) always returns an occupied voxel. It
  rebuilds the voxel of a brick pixel from the stored depth and follows the pixel ray for at most 3 voxels. When that
  found no occupied voxel, it returned the empty start voxel. An empty voxel has no values: its rank is the rank of the
  next occupied voxel, and after the last occupied voxel of the cluster it is one past the end. The resolve then read
  the vertex channels past the voxel cluster (`VgReadAttribute` does not clamp, `VgLoadVoxel` does), and a float or
  half UV code from other data could be infinite or not a number. The triangle tangent and the normal took it into
  GBuffer2 and GBuffer3, which gave the 1-pixel NaN source of the light shaft blocks above. Now the nearest occupied
  voxel to the point is the voxel (`VgNearestOccupiedVoxel`); the resolve and the material bin classification both
  use it. The walk missed on about 2 to 3 % of the brick pixels (the point is a few millimetres off
  far from the world origin); those pixels took the values of a neighbour voxel in index order before. Kubera World
  Scene view (5809, 356, 1069): 28 of 200 frames with NaN pixels before, 0 of 300 after.
- Looga Foliage: the ground blend (`_RvtGroundParams`) falls back to the terrain surface cache (`LOOGA_GROUND_CACHE`,
  Looga Terrain virtual texture pages through `TerrainGroundCacheBindings`) when no runtime virtual texture covers the
  pixel. The plant takes the ground color at its root and keeps its own color from the fade height (`z`) up; the
  height is measured from the instance pivot. The root now takes the whole ground material (see the entry above).
  The keyword is compiled into the G-buffer, forward and (see the entry above) `VgResolve` passes of
  `Looga Foliage.shader`.
- Looga Instancing populations keep no GPU bounds. The population culls derive the bounds of each slot at cull time
  from its transform (instance data block 0 times the inverse part-0 local transform) and the prototype bounds, as
  Unreal's GPUScene does. An 8-byte slot state replaces the 48-byte bounds: the active bit, the slot generation and
  the stable fraction of the position hash. The CPU upload and the GPU write kernels (`LoogaInstanceWrite`) store only
  the slot state. The select, cull, LOD and mesh LOD kernels read the derived item (`LoadItem`); the LOD history
  kernels read only the slot state. Shadow page marks of CPU-storage populations take the caster box orientation from
  the transform instead of the packed orientation. The renderer-wide (arena) kernels still read stored bounds, which
  the CPU keeps for them and for the spatial order. Test access: `TryGetStorage` returns the slot state buffer,
  `DeriveItems`, `ReadCpuBounds`. Kubera World: Instancing GPU memory 79.7 -> 61.5 MB (bounds 18.9 MB -> slot state
  3.1 MB). Circle at 63 m/s: GPU frame median unchanged (8.1 ms), camera cull 0.272 -> 0.281 ms, light cull 0.991 ->
  1.007 ms, no new shadow page refills or list overflows. Test: `DerivedBoundsMatchStoredBounds`.
- Looga Instancing cache splits (Looga Shadows cached levels and cache strips) select shadow casters only inside the
  shadow range of the population, measured from the camera, with the same range fade as the other shadow views.
  The split boxes are in light space, so with a high camera a fine split holds ground far from the camera. Before,
  such a split drew every static caster in its box, and detail plants cast shadows far beyond their 40 m range,
  where the camera had thinned or culled them (dark spots on far ground). Unreal also culls shadow casters by their
  distance from the camera. The cluster pre-cull uses the range only, so shadow culls skip far clusters earlier
  (Kubera World circle: light cull 1.08 -> 0.98 ms).
- Looga Instancing slot capacities above 4,096 slots grow by an eighth, rounded up to 1,024-slot blocks. Before,
  capacities up to 65,536 slots were powers of two and left up to half of the slots empty (Kubera World: 522,000
  slots for 331,000 instances). Unreal allocates exact instance ranges in one scene buffer, so it keeps even less
  empty space (parked: one shared Instancing storage buffer).
- Looga Instancing keeps previous-frame matrices only for populations that move. A renderer that allows moves
  reserved them for every population with motion-vector materials, also when nothing moved (Kubera World: 24.8 MB,
  5.1 MB after the matrix blocks change). The first move of a population now rebuilds its storage and batches once
  (as a capacity growth does) and uploads the old transforms as previous ones. Unreal also keeps previous transforms
  only for primitives that move.
- Looga Instancing batch views size their visible lists from their own use. Every 30 s the split count of each
  population in a view shrinks to the largest plan of that time, so a population that the view did not cull (for
  example one that virtual geometry draws) keeps no lists in it. Before, split counts only grew, and each population
  kept at least one split of lists in every view. The visible buffer of a view now shrinks when it is more than
  1.25 x its layout (was 2 x). Kubera World: batch visible lists 14.8 -> 8.5 MB, with no new list overflows.
- Looga Instancing keeps one cull selection buffer for each population, shared by all its views, and one for the
  arena of each renderer, shared by all batch views. The select pass writes the selection and the cull passes of the
  same view read it, so a copy for each pooled view was not necessary. Before, each pooled view kept 16 bytes for
  each slot of each population, and each batch view 16 bytes for each arena slot (Kubera World: 11 MB at rest, 19 MB
  in flight). A buffer that a cull replaces stays alive until the end of the context, because culling commands run
  later in the frame. One buffer for all populations was tested and cost about 0.3 ms GPU (the culls of different
  populations could no longer overlap).
- Looga Instancing stores each kind of per-instance data in blocks keyed by the part values that it depends on.
  Matrices are shared by all parts with the same local transform. Before, the key also held the mesh, the material
  color and the lightmap, so each LOD and child mesh kept its own copy of the same matrices. Appearance blocks are
  keyed by the material color. Lighting blocks keep the old key, because legacy probes sample at the mesh center.
  Unreal also keeps one instance record for all LODs and sections of a mesh. Kubera World: Jungle Tree Detailed 2
  had 29 matrix blocks for one local transform (13.7 MB).
- Cached shadow redraws follow the Instancing culling rules. A static caster change region
  (`InstanceShadowSplits.NotifyStaticCastersChanged(Bounds, float, float)`) now carries the largest split texel size
  in which its casters draw (texel rule) and their shadow distance. `LoogaShadowCasterCache` skips the region in a
  cached level whose texel size is larger, or whose receivers all lie at or beyond that distance (the
  `BeyondShadowRangeSplits` rule). `InstanceRenderer` publishes these limits for each change part, from the changed
  populations. Before this change, each streamed terrain detail cell (shadow distance 40 m, about 200 m from the
  camera) redrew the virtual geometry trees of its pages in every level. Kubera World, Scene view strafe at 63 m/s:
  Looga Shadows Page Casters 3.2 ms average and 37 ms maximum, 42 frames over 33 ms. After: 0.15 ms and 3.1 ms, no
  frame over 33 ms. Unreal also invalidates only the virtual shadow pages where a changed primitive renders.
- A virtual geometry shadow fill whose cluster lists overflowed redraws only its own level
  (`LoogaShadowRendererFeature.InvalidateCachedShadows(int level)`, `VgView.ShadowLevel`). Before, it redrew every
  cached level of every camera. That redraw needed much larger lists, overflowed again and redrew everything a second
  time (two frames of about 150 ms each).
- With the GPU-owned page table, an overflowed virtual geometry shadow fill fills only its own pages again, in the
  next frame and whole (`LoogaShadowRendererFeature.RefillPages`, `LoogaShadowPageMask.Frame`, `VgView.ShadowPages`).
  The page table keeps the fill pages of the last 64 frames on the GPU (after the sections of its masks buffer). A
  refill marks the resident pages that the frame filled as dirty and plans the pages that the frame planned. Without
  that history (an atlas cache, or a frame older than 64 frames), the level redraws as before.
  `GetPageRefills` returns the refill requests, the fallbacks and the refilled pages of a camera.
- Virtual geometry shadow fill views share one list budget (`VgCapacityBudget`, as the fixed Nanite cluster
  budget). Their lists no longer shrink after 600 frames of low use, and their slots keep their buffers when no fill
  needs them. Before, the lists shrank, the next large fill overflowed and grew them again (about every lap of a
  camera circle in Kubera World). A fill slot grows only while the sum of all fill slots stays within the budget: twice
  the maximum cluster capacity of visible list entries, and twice the brick maximum of brick entries. At the budget,
  the fill slots that are idle (peak need at most a quarter of their lists) shrink first. A fill that still does not
  fit logs one warning and misses clusters. `VgShadowCaster.Describe` reports the budget use. Level view slots keep
  the old rules.
- Virtual geometry: each visible cluster list has its own capacity. Before, all triangle lists of a view (the three
  hardware size bins, the software list and the masked list) took the capacity of the fullest one. In a Kubera World
  shadow fill, the 65 to 128 triangle bin holds almost all clusters (878,000 at the coarsest level in a full refill),
  the 33 to 64 bin at most 2,600, the masked list 52,000 and the other lists none. `VgCapacity` grows and shrinks each
  list from its own count (`Lists`, `ListEntries`, `Version`), the statistics give the count of each list (words 12 to
  23), and `VgFrameBuffers` places the lists one after another (`GetListRanges`, `TriangleEntries`,
  `MaskedBinCapacity`). The shaders read the layout from `_VgListRanges` (`VgListStart`, `VgListCapacity`); without
  `_VgListLayout` they keep the old layout of one capacity. The fill budget counts the entries of all lists.
  `VgFrameBuffers.PerListCapacities` (default on) turns the per-list layout off for a diagnosis.
  Kubera World shadow fill lists: 190 MB -> 50 to 61 MB.
- Looga Instancing fill views that dropped instances (a visible list overflow) refill only the pages that they filled
  (`InstancingViewRepair`, through the page refill of the GPU-owned page table). Before, the repair published the fill
  rect's bounds as changed static casters, which refilled that rect in every level. After a reload, the cold lists
  overflowed when the camera started to move, and each repair refilled whole windows of all levels three times
  (100-160 ms GPU frames, Kubera World). Without a GPU-owned page table the bounds are published as before.
- Virtual geometry lists grow to their need plus a quarter, rounded up to an eighth of the next power of two
  (`VgCapacity.Grow`); before, to the next power of two. A coarse shadow level that needed 878,000 entries took
  2,097,151 (the maximum) and filled the fill budget with one other level, so other fills could not grow.
- GPU samplers for the virtual geometry page writes: `Looga VG Page Hardware`, `Looga VG Page Masked` and
  `Looga VG Page Bricks` (inside `Looga Shadows Page Casters`).
- World cells: `InstanceRenderer.RefreshWorldCells` commits its counts with `InstanceWorldCells.CommitCounts`, which
  updates an existing source in place. Only the cells whose counts change are marked dirty, and the commit allocates
  nothing. `InstanceWorldHierarchy.Build` keeps its scratch collections between builds. Before, each refresh replaced
  the whole source (new dictionaries and sets, every cell marked) and copied it again for the hierarchy. With the
  terrain GPU detail stream this made about 400 KB of garbage per frame while the camera moved (Kubera World: a full
  GC of about 32 ms every few seconds). After: 17 KB per frame from the vegetation preview, one full GC in 32 s. Texture
  streaming keys its world cell cache by `InstanceWorldCells.GetSourceRevision` (was the source entry object).
- Fewer per-frame managed allocations (Kubera World Scene view flight, 98 m/s: the remaining garbage of these
  packages comes from detail patches that stream in). Virtual geometry reads its SubShader tags through
  `VgMaterials.GetShaderTag` (cached for each shader; `Material.GetTag` returns a new string), and `VgView` sets its
  integer vectors from kept arrays (`SetComputeIntParams` with separate values allocates). `SceneInstanceProvider`
  checks the LOD group and parts of one entry per frame in turn (`LODGroup.GetLODs` allocates), and of all entries in
  the frame after an editor change. `BatchView` keeps its region upload array. Texture streaming keeps its world cell
  lists between rebuilds. `Mathf.Max` and `Mathf.Min` with three or more values (the `params` overload allocates) are
  nested two-value calls.
- Texture streaming: the world cell distances cleared their record list before each copy. `CopySource` appends,
  so each rebuild (each commit of a moving source) added all earlier records again; the distance boxes and the update
  time grew for the whole editor session (Kubera World: the update reached 50-110 ms and stuttered the Scene view after
  long sessions, until a script reload). CPU markers for the texture streaming update (`Looga.Texture Streaming
  Compute`, `Placements`, `Parts`, `Apply`, `Placement Rebuild`) and for the instance camera start (`Looga.Begin
  Camera`, `Group`, `Commit`, `Upload`, `Wind`).
- Instancing shadows: a population skips a camera-free (cached) shadow split when its shadow range
  (`GetShadowDistance`) ends at or before the split's wind safe distance, the camera distance that the finer level
  serves. Those splits select casters without the camera, so before this change they drew casters that the camera
  culls or thins with distance: far terrain detail plants (shadow distance 40 m) cast dark spots on far meadows without
  the plants. Unreal also drops the shadows of instances beyond their cull distance.
- Virtual geometry shadows of moving wind trees: the dynamic wind views (the moving casters within the wind shadow
  distance, drawn into the finest shadow levels each frame) cut coarser, at most `WindShadowDetailCap` (default 4,
  renderer feature `Wind Shadow Detail Cap`) times the shadow error, as Unreal clamps the Nanite LOD of close moving
  foliage in virtual shadow maps. The coarser cut of each mesh stays under the smallest error of its voxel clusters
  (a voxel cut near the camera costs more in the shadow pass than the triangles it replaces); it is never finer than
  the normal cut. The mesh table entry grows from 28 to 32 words (word 28: the smallest voxel cluster error,
  `VgScene.NoBrickError` without voxel clusters). The cull compares the entry size that the C# writes
  (`_VgMeshEntryWords`) with the size it reads and selects nothing while they differ (the editor imports shaders
  before the scripts reload).
- Virtual geometry route of instance prototypes: a prototype with a wind skeleton material in LOD0 now draws through
  virtual geometry even when other LOD0 materials move their vertices with their own wind (plants that grow on the
  tree: Kubera World jungle epiphytes). As one Nanite skeletal foliage asset, those parts follow the skeleton where
  their mesh carries its element channel and draw still where it does not; their own vertex wind is not drawn.
  Prototypes without a skeleton that move their vertices keep the meshes as before.
- Virtual geometry leaf cutouts: `VgLeafMask.FromTexture` waits for mip 0 of a streamed texture
  (`TextureStreaming.RequireForRead`) and throws until it is resident; before, it read the resident mip, so with
  texture streaming on the cutout tracer saw a blurred alpha (Kubera World: a 4096 leaf mask at mip 6, 64 x 64) and
  the flattened Oak built 0.63 M instead of 3.74 M triangles. Callers try again after the editor has updated.
- Wind on virtual geometry, step 3 (bounds and shadows): the culling grows the instance and cluster spheres and boxes
  of a moving wind instance by the largest move of its vertices this frame (`VgWindReach`: the sum of the moving
  levels' moves, the same bound as the 1 pixel rule, plus the interaction offset; as Nanite's skinned cluster bounds,
  one value per instance), so moved geometry is not culled at the screen edges, behind the Hi-Z or in the shadow bin
  marks. Shadows: a cached shadow level that is not wind-cached (`LoogaShadowCasterView.WindCached`, new: a finer
  level serves every receiver within the wind distance) no longer caches the virtual geometry wind instances that can
  move; its dynamic view draws them each frame (`VgWindCasters`). The set of instances that can move is kept on the CPU
  (`VgWind.UpdateDynamic`, `VgScene.WindDynamicFlag`), as Unreal's World Position Offset handling of virtual shadow
  maps: an instance joins while one of its levels at the strongest wind moves by the pixel threshold for a camera and
  it is within the wind cache distance of that camera (`LoogaShadowCasterViews.WindCacheDistance`, new; Unreal's
  material position invalidation range), and each join or leave reports its bounds to the shadow cache, so the pages
  under it refill (no stale pose, no missing shadow). Other wind instances cache (frozen motion beyond the distance).
- Wind on virtual geometry, step 4: when the moving wind instances of a camera need more bone palette entries than
  the palette holds (dense forests with virtual geometry at every distance), the 1 pixel rule now runs at a higher
  threshold (`VgWindCount`, new kernel: the entries at thresholds x1 to x128; `VgWindSelect` takes the first that fits,
  `VgWind.LastThresholdStep`), so the smallest moves stop first. Before, the instances that the select reached last
  kept their rest pose: random trees stood still (Kubera World C3 inside view: 1,203 trees).
- Virtual geometry resolve: a wind pixel walks the bone chain of each corner once (position and normal together, kept
  in `VgResolvePixel`), not three times (position, normal and the foliage corner values each walked it). Same image
  (Kubera World mesh vs virtual geometry check unchanged); C3 inside view resolve with wind 8.49 -> 6.76 ms.
- Impostor baker: the albedo (cutout alpha), normal, and material atlases are now BC7 after a bake or a re-capture,
  as Unreal compresses impostor atlases. Before, they were RGBA32: a 1024 atlas with mips is 5.3 MB in RGBA32 and
  1.3 MB in BC7. BC7 keeps albedo and material within 47 dB PSNR and changes under 0.01 % of the alpha-test texels.
  The normal atlas alpha becomes opaque first (the shader reads only xyz); at Best quality, the leaf normals change
  by 6.6 degrees on average per texel. `InstanceImpostorBaker.CompressSavedAtlases` compresses saved impostors.
- Texture streaming (Instancing `TextureStreaming/`, step 1 of the mip streaming stage): `MeshUvDensity` measures the
  UV density of a submesh in mesh-space meters per UV unit (sqrt of triangle area / UV area; triangles without UV
  area do not count), as Unreal stores UV densities with its meshes. Unity's per-mesh UV distribution metric mixes
  all submeshes (Kubera trees: per-submesh / per-mesh 0.07-1.5 at p10-p90) and is 1.0 for meshes that Unity never
  measured, so streaming uses the per-submesh value. `UvDensityTable` stores the values that the editor measured
  under a mesh fingerprint for players that cannot read meshes without Read/Write.
- Texture streaming request system (step 2): `TextureStreaming` requests Unity mipmap streaming levels for the
  textures of Looga instance draws (BRG and virtual geometry are not Unity Renderers), as Unreal's texture streamer:
  per prototype part, the nearest placement distance in all directions (CPU placements in 16 m cells; GPU resident
  renderers: their world cells; else the population bounds; resident instances at an unknown place keep mip 0),
  the per-submesh UV density, the part and instance scale, the material tiling and the camera give the mip that one
  pixel needs, two finer by default (`TextureStreamingSettings.MipBias` -2: one finer changed grazing ground and
  far crowns in Kubera World captures; two finer matched all mips within capture noise). LOD levels count from the distance where
  they can start (smallest instance scale). The finer of this request and Unity's own Renderer level wins. The
  budget is the desired texture memory plus a cache (`CacheMegabytes`): in a player Unity releases unwanted mips only
  over the budget. Edit mode releases unwanted mips at once. it runs as a project setting: a
  `TextureStreamingSettings` asset named "Looga Texture Streaming" in a Resources folder starts it in players (before
  the first scene) and in the editor (after each domain load); the editor records measured UV densities into its `UvDensityTable`
  and saves it. `ComputeWantedMips` gives the wanted mips without requests (diagnostics). Content reads:
  `ResidentSize` (the GPU texture holds only resident mips; the virtual geometry software raster brick alpha now
  uses it) and `RequireForRead` / `Release` (canopy alpha maps wait for the mip they read). Kubera World, 5 review
  views at 2560 x 1440: 247 textures, 2,763 MB with all mips, 812 MB wanted for all views together (6-680 MB per
  view); update 1.5 ms for one view, 3.8 ms for five (every 0.25 s or on a camera cut). Texture streaming fixes from the Kubera World editor gate: world cells are cached per source (a source's
  entry object changes only when it commits; the global cell revision also moved on every dirty mark, so flying
  rebuilt all cells: 99th percentile editor frame 158-232 ms -> 21-22 ms, the same as without streaming); a texture
  keeps its finest recent mip for `KeepSeconds` (5) and a moving camera also requests the view `LookaheadSeconds`
  (1) ahead (mip pop-in while flying); `MeshUvDensity` reads LOD0 indices only (mesh LODs left uninitialized
  indices); Unity's `calculatedMipmapLevel` -1 (no Renderer) is ignored; the editor keeps a fixed budget and
  re-applies discard (Unity resets it). A camera cut (move over `CutDistance`) updates at most every 0.05 s: a very
  fast camera cut every frame and updated every frame.
- Sky visibility in the deferred lighting pass (as Unreal applies sky occlusion in its deferred sky pass): Looga
  G-buffer passes write their baked diffuse light without the sky visibility (`LOOGA_SAMPLE_UNOCCLUDED_BAKED_LIGHTING`,
  `PackLoogaGBufferLighting`) and the Looga lighting pass multiplies GBuffer3 by it once per pixel, at the G-buffer
  normal; the sky reflection reuses that value. Overlapping foliage fragments paid the read many times per pixel. A
  fragment with emission still applies it in the G-buffer (the lighting pass cannot split emission from the baked
  light). GBuffer3 alpha stores -1 - alpha for the pixels that the lighting pass occludes
  (`UnpackLoogaGBufferLightingAlpha`); passes that do not opt in are unchanged. `LoogaLightingFeature` sets
  `_LoogaDeferredSkyVisibility` per camera: 1 when the lighting pass runs and the camera color has a signed half or
  float alpha, else the G-buffer passes apply the visibility as before. `LOOGA_SAMPLE_BAKED_LIGHTING` (forward passes)
  is unchanged; `FinalizeLoogaBakedGI` is replaced by `FinalizeLoogaUnoccludedBakedGI`. Converted: Looga Lit (and its
  virtual geometry resolve), Lit Lite, Lit Detail, Skin, foliage G-buffer (and resolve), foliage voxel, relightable
  impostor, Shader Graph G-buffer pass. Canopy + cave sky visibility cost at 2560 x 1440 (RTX 5080, editor), G-buffer
  + lighting evaluation: forest views ~0.25 ms -> ~0.03 ms, open land ~0.12 ms -> ~0.04 ms; images unchanged within
  capture noise. `Looga/Terrain/Vegetation Lit` (the URP Lit fallback in `Shaders/Foliage/Resources`) now also gets the
  sky visibility in its G-buffer pass (it had none before).
- Canopy sky occlusion (Instancing `Canopy/`, `CanopySkyOcclusion` component): the share of the sky that a point
  under or inside tree crowns sees (the role of Unreal sky occlusion by distance field AO or Lumen; written from the
  Unreal 5.8 method, no Unreal code). The field reads the CPU placements of all instance renderers
  (`InstanceRenderer.CopyPlacements`, `GetPlacementRevision`, `HasCpuPlacements`). Each foliage prototype (a LOD0
  material two-sided or alpha clipped) gets an extinction profile from its LOD0 triangles: area x sides x alpha
  coverage / (4 x voxel volume), with mips. Two terrain-following clipmap levels (256 x 256 x 32; 2 m x 1.5 m and
  8 m x 8 m) hold the density and the visibility of 9 Unreal cones (cosine-weighted transmittance). Tiles update
  when placements or terrain heights change and when the observer moves. Settings: Min Occlusion, Occlusion Exponent
  and Occlusion Max Distance (default 250 m, the crowns of the tallest trees). `LoogaSkyVisibility.hlsl`:
  `GetLoogaSkyVisibility` = min(cave volume, canopy); `GetLoogaCaveVisibility` is the cave term, which the interior
  fill reads. The relightable impostor forward pass applies it. Tests: `CanopySkyOcclusionTests`.
  Cost at 2560 x 1440 (RTX 5080, editor): field update 0 ms GPU when the observer stays, <= 0.03 ms while it moves,
  ~0.35 ms GPU and ~11 ms CPU for a full rebuild (a jump); the per-pixel read ~0.05-0.1 ms in open land and
  ~0.2-0.4 ms in forest views (mostly in the G-buffer pass, where foliage fragments read it several times per pixel).
  Ground heights read only the terrains that overlap a tile (a full rebuild was ~330 ms CPU). Profiler sampler
  "Canopy Sky Occlusion Update" (GPU and CPU). The shaders read the far level only where the near level does not
  cover the point; Looga lit shaders read the sky visibility once per pixel (`GetLoogaPixelSkyVisibility`) for the sky
  diffuse and the sky reflection.
  Canopy profile library (`CanopyProfileLibrary`, asset `LoogaCanopyProfileLibrary` in a Resources folder): profiles
  are built in the editor and shipped, as Unreal ships mesh distance fields; a player never builds one (the builds
  put a ~42 s stall on the first frame of a player). The editor builds missing profiles within 8 ms a frame (one at
  least), saves the library by itself (a project without one gets `Assets/Resources/LoogaCanopyProfileLibrary.asset`,
  written as a file because `AssetDatabase.CreateAsset` also writes every other dirty asset) and a player build saves
  changed libraries first. The field publishes when every prototype has its profile. Profiles are keyed by mesh and
  material values (`CanopyProfileBuilder.GetKey`), the same in the editor and a player; extinction is stored as half
  floats. A player warns once about prototypes without a profile. Profiler marker "Canopy Sky Occlusion Sources";
  `CanopySkyOcclusion.ProfileBuildReport` gives the time split of editor builds. Loading 45 profiles from the
  library: 69 ms once. Triangle coverage sampling runs in Burst jobs (chunks of 2048 triangles in parallel, each with
  its own voxel grid, then summed): Kubera, all 44 profiles 31.7 s -> 0.8 s (sampling 31.0 s -> 0.55 s; alpha
  readbacks 0.24-0.53 s, mesh reads 0.03 s); profiles equal to the C# build within float summation order.
- Local exposure pivot: the Unreal pivot, middle gray x the eye adaptation compensation, replaces the frame mean
  (`_LoogaLocalExposureFrameMean` and its kernel are removed). New Middle Grey Bias (stops, Unreal
  LocalExposureMiddleGreyBias). The editor shows the local exposure settings in the Exposure section for Manual and
  Auto Histogram.

- Shaders far from the world origin: foliage voxel shadows, material impasto (Looga Lit G-buffer and forward;
  `_LOOGA_IMPASTO` now compiles for both stages), `LoogaSoft/Crystal` and the screen-space shadow resolve take
  derivatives and position differences from a camera-relative position. `LoogaImpastoMaterialLod` and
  `LoogaImpastoUvGradients` take the camera-relative position. The shadow resolve reconstructs it from depth without
  the camera translation (`LoogaReconstructRelativePosition`). At x ~6000 m the world position steps by ~0.5 mm,
  about one pixel near the camera, so the old derivatives were noise.
- Looga Atmosphere (new subsystem, `Atmosphere/`, assembly `LoogaSoft.Atmosphere.Runtime`): physically based sky
  with the Hillaire 2020 method (the Unreal Sky Atmosphere method; written from the paper and checked against Unreal
  5.8 renders, no Unreal code). `LoogaSkyAtmosphere` (scene component, Unreal default coefficients),
  `LoogaAtmosphereRendererFeature` (transmittance 256 x 64, multiple scattering 32 x 32 and sky view 192 x 104 LUTs,
  Unreal sample counts), `Looga/Sky Atmosphere` skybox shader with a sun disk, and `LoogaDirectionalLight` (lux,
  sun colour from the atmosphere transmittance at ground level). Lux to Unity intensity: 1 / (pi x 1.2 x 2^13), the
  luminance exposed at EV100 13. `LoogaCloudLayer`: 2D cloud layer in the sky (the HDRP Cloud Layer method) with
  sun self-shadow, atmosphere fade and wind; without a map it generates a tileable Perlin-Worley map (512, mips).
  `LoogaSkyLight`: real-time sky light (the Unreal Sky Light Real Time Capture): the sky without the sun disk is
  captured (128 cube, time-sliced over 2 frames), projected to SH into `RenderSettings.ambientProbe` (async readback,
  the scene ambient intensity divided out) and GGX-prefiltered into URP's sky reflection (`_GlossyEnvironmentCubeMap`,
  rebound after URP's per-camera setup). Lower hemisphere Black (Unreal) or Lit Ground (HDRP Physically Based Sky).
  Within 8.5 % of Unreal 5.8 grey cards with GI off. `LoogaHeightFog`: the Unreal Exponential Height Fog (two
  layers, analytic integral, start and cutoff distance, max opacity, sun glow, the sky as fog light from the distant
  sky light, inscattering cubemap and Sky Light Capture In-Scattering). The renderer feature computes the aerial
  perspective volume (32 x 32 x 16 over 96 km, the Unreal camera volume) and applies height fog and aerial
  perspective to opaques in one full-screen pass after the skybox. Transparent shaders use `ApplyLoogaAtmosphereFog`
  (`Shaders/LoogaAtmosphereFog.hlsl`); transparent Looga Shader Graph materials apply it in their forward pass.
  Without an active `LoogaSkyAtmosphere` nothing changes (the feature turns the fog globals off).
- Looga Atmosphere, Unreal volumetric effects (written from the Unreal 5.8 method, no Unreal code):
  - Volumetric fog (`LoogaHeightFog` Volumetric Fog, off by default): froxel grid (Unreal High: 16 px, 64 slices,
    depth distribution 32), Halton jitter with history (weight 0.9), sun with Looga Shadows or URP cascades, sky light
    SH, energy-conserving integration; applied with the height fog and aerial perspective.
  - Local fog volumes (`LoogaLocalFogVolume`): the Unreal Local Fog Volume (radial and height density, analytic
    integral), sorted back to front, up to 64 per camera, also injected into the volumetric fog.
  - Light shafts (`LoogaDirectionalLight` Light Shaft Occlusion / Bloom, off by default): the Unreal screen-space
    method (half size, 3 radial blur passes of 12 samples). Bloom Follows Haze (not Unreal, default on): a surface gets
    the shaft bloom times the haze opacity in front of it, so clear air near the camera shows no shafts.
- Post-processing:
  - Bloom mode Standard (Unreal): the Unreal Gaussian bloom (6 levels, Unreal sizes and tints, plain-average
    downsample, added to the image; Intensity = Unreal Bloom Intensity 0.675).
  - Auto exposure (`LoogaPostProcessing` Exposure Mode Auto Histogram; Manual keeps Pre Exposure): the Unreal histogram
    eye adaptation (64 buckets of the half-size scene colour before bloom, low / high percent trim, linear then
    exponential adaptation at Speed Up / Down, min / max EV100, exposure compensation and curve). Unreal defaults of a
    new project. Brightness values are EV100 of the Looga lighting unit (a scene value of 1 = 1.2 x 2^13 cd/m2). Each
    camera keeps its own history. The bloom composite applies the exposure before URP post-processing (also without
    bloom), so URP color grading sees the exposed image, as in Unreal; the bloom threshold reads it on the GPU
    (`LoogaExposureData`); `LoogaPostProcessingFeature.GetExposureBuffer(camera)` returns it. Cost 0.016 ms at
    2560 x 1440.
- Local exposure: Highlight / Shadow Threshold and Threshold Strength (the Unreal 5.8 local exposure thresholds): the
  part of a region's offset from the frame average within the threshold keeps its contrast. Defaults (0, 1) give the
  previous result.
- Interior Fill (`LoogaPostProcessing`, Exposure section; readability, not physical): the deferred lighting pass adds a
  fill light in sky-occluded interiors (sky visibility volume) while the viewer's eye is adapted to brighter light
  (adapted EV100 between Fill Off and Fill Full), so players inside a dark interior stay visible from daylight while
  the view from inside does not change. `LoogaExposurePass` binds the last frame's exposure of each camera globally.
- Sky visibility volume (`LoogaSkyVisibility`, `Includes/LoogaSkyVisibility.hlsl`): a region of open air can tell the
  Looga lit shaders how much sky it sees (the role of sky occlusion in Unreal). The shared baked GI path
  (`FinalizeLoogaBakedGI`) multiplies the sky ambient by it, and `EvaluateGlobalLoogaIndirect` limits the reflection
  occlusion to it. Emission and lights do not change. Looga Terrain caves set it.
- Looga Instancing: `SceneInstanceProvider.Rebuild` flushes each renderer once after all roots. A flush after each root
  uploaded and sorted every population again, so a rebuild took time that grew with the root count times the instance
  count (Kubera World, 2,883 roots: scene load step 0.9 -> 0.35 s).
- Virtual geometry Nanite-method builder (Stage N). `ClusterSimplifierKind.Quadric` is the default of
  `ClusterDagSettings.Default` (`VgMeshBuilder.BuildVersion` 12: all cached data builds again);
  `ClusterSimplifierKind.Meshoptimizer` stays available. Written from the published method and checked against Unreal
  5.8 Nanite build data; no Unreal code.
  - `VgMeshBuilder.ComputeSourceHash` includes the simplifier (as the data hash did), so `VgMeshData.SourceHash`
    equals it for every simplifier; meshoptimizer hashes keep their form. Quadric builds take about 4 to 5 times
    longer than meshoptimizer builds (1 M triangles: 12.6 s vs 2.3 s).
  - Looga Instancing: the check that virtual geometry data belongs to a mesh compares the mesh bounds with the bounds
    of the level 0 clusters (the source). Quadric levels place merged vertices at their optimal positions (as Nanite),
    up to their error outside the source bounds; the old check refused such data (Kubera: 7 rock prototypes).
  - Simplifier (`ClusterQuadricSimplifier`): memoryless, area-weighted plane and attribute quadrics with wedges, as
    UE FMeshSimplifier: optimal positions (volume-constrained solve), the attribute terms of all wedges pooled and
    divided once by the summed area, edge quadrics on open edges and seams, error limited to the changed area,
    degree and inversion penalties. Collapses that join or change locked group-border edges are refused (no link
    condition). On identical input its errors equal UE's (12 standalone groups at levels 0-2: 0.99-1.02).
  - Simplifier speed: each wedge reads only its own triangles, the planes and attribute gradients are calculated once
    for each evaluation, and the wedge, slot, neighbor and opposite-edge lookups are no longer quadratic in the
    valence. The data is byte-identical. Kubera meshes build 1.6 to 3.4 times faster (Dam concrete, 1,339 triangles
    with positions of valence 117: 1.51 s to 0.49 s; Medium_tree_var4, 31 k triangles: 4.0 s to 2.3 s).
  - Partition: METIS 5.2.1 with GKlib 8bd6bad, built from source (Apache 2.0) as `Plugins/Windows/x86_64/
    metis_looga.dll` (Windows x64 editor; `ClusterMetis`, Burst-callable; licenses and build notes in `Plugins/`).
    Level 0 clusters, cluster groups (8-32 clusters) and group splits use recursive two-way METIS bisection in
    Morton order as UE FGraphPartitioner (UFACTOR 200 for loose cuts, else 1). Graph rules as UE: shared edges x 16
    (siblings x 12) + 4, locality links weight 1 between islands, box-centre locality for clusters, cluster edges
    only between opposite directions; triangle locality links only within one material. A triangle lists its
    neighbors in the order of its edges (k = 0 to 2), as UE adds the triangle adjacency (`VgMeshBuilder.BuildVersion`
    13: cached data builds again). METIS follows the neighbor order; on the Stage N reference set (16 seeds of 4 small
    meshes, 5 of BroadLeaf, 2 rocks) the distance to Nanite does not change outside the partition noise.
  - Locks, spheres and voxel decision as UE: Nanite lock rules, Ritter cluster and group spheres; a group takes
    voxels when its voxel size (0.75 sqrt(area / (0.75 x the cluster vertex sum)), at least the child error, grown in
    10 % steps until the voxels fit) is below its triangle error.
  - Voxel bricks as UE: bricks packed as UE VoxelsToBricks (each brick starts at the lowest voxel left in its 4^3
    block); brick corners in voxels, 10 bits per axis (`BrickFormatVersion` 6, `MaximumBrickOffset` 1023;
    `VgMeshBuilder.BuildVersion` 11: cached data builds again). Extra root voxel levels (UE ExtraVoxelLevels 2): a
    root voxel cluster with more than 64, then 32 bricks reduces again. Each triangle group that takes voxels has
    its own voxel set and parent (UE ReduceGroup); meshoptimizer builds keep the shared set of one voxel size. A
    level of 2 to 32 clusters is one group: with triangle and voxel clusters it voxelizes all of them together, with
    voxel clusters only it is one voxel group (UE ReduceMesh).
  - Measurement tooling (editor builds): `ClusterDagBuilder.RecordVoxelDecisions` (one row per voxel decision) and
    `ClusterDagBuilder.MetisSeedForTest` (the METIS seed, to measure the spread of other equal-quality partitions).
- Virtual geometry voxel clusters (as Unreal Nanite voxel clusters, USER 12-02): a voxel cluster holds up to 128 bricks
  of 4 x 4 x 4 voxels (`VgMeshData.MaximumClusterBricks`), brick data format 4. Each brick has a header of 4 words in
  the cluster stream (corner from the cluster grid minimum in bricks, first voxel rank, 64-bit mask); `VgCluster.BrickCount`,
  `VoxelWordStart`, `VgMeshDecoder.BrickCorner`. The builder splits the parent bricks of a group into Morton runs of at
  most 128 bricks; voxel groups hold 8 to 32 voxel clusters. GPU: the brick raster runs one group for each voxel
  cluster and one thread for each brick; brick pixel ids keep the brick (`VgBrickPixelId`, brick lists hold at most
  2^23 - 1 entries); the shadow casters draw a box for each brick. Formats 2 and 3 are refused and build again.
- Virtual geometry brick parent levels as Unreal Nanite voxel clusters (UE 5.8 `GroupVoxelClusters` / `ReduceGroup`,
  USER 12-02): bricks of a level group from their generating group (runs of at most 32), and groups below 8 bricks merge
  with Morton neighbours. Each group takes sparse parent bricks: the voxel edge starts at the Nanite size (at least the
  child error and the largest member edge) and doubles until the parent voxels are at most 0.75 x the member voxels
  (or the edge reaches the group box); one brick when the box fits one brick, else one brick for each touched tile.
  Replaces one parent brick per cell, which grew its edge until all members fit (fine bricks under very coarse parents).
- Virtual geometry voxel bricks are 4 x 4 x 4 voxels (as Unreal Nanite; USER 12-02), not 8 x 8 x 8:
  `VgMeshData.BrickSize` 4, one 64-bit occupancy mask (2 words), voxel index x + 4 y + 16 z. Brick data format 3
  (`BrickFormatVersion`); the reader refuses format 2. Builds with `VoxelBricks` hash the brick format, so brick data
  builds again; data without bricks keeps its hash and bytes. Shaders: `VgBrickMask`, `VgMaskOccupied` and
  `VgMaskRank` replace the slice reads (the march loads the mask once; at most 12 march steps).
- Virtual geometry voxel brick rule aligned with Unreal Nanite (UE 5.8 `FClusterDAG::ReduceGroup`, USER 12-02): each
  triangle group targets voxels per vertex (1.5: twice Nanite's 0.75, because our voxel sizes are powers of two and
  Nanite grows in 10 % steps), starts at 0.75 x sqrt(area / target voxels) (at least the child error), and doubles until
  its counted occupied voxels fit (`VoxelSizeJob`, parallel); it takes voxels when that size is below its triangle error.
  Replaces the coarsest-brick test, the sub-pixel test and the 2 voxels per triangle budget. The brick job tiles only
  the bricks that triangles touch (sparse, as Nanite bricks; tile limit 32,768 occupied tiles), so fine voxels over a
  large shared box no longer fall back to coarse ones (BroadLeaf 1 brick build 35 s -> 3 s).
- Virtual geometry masked lists by cluster size: each masked list (camera main and post, shadow views) is split into
  three size regions of a third of its capacity, one for each hardware size bin (up to 32, 64 and 128 triangles), each
  with its own selection list and draw arguments record (`VgView.MaskedBins`, `MaskedRegionArguments`,
  `MaskedRegionList`, `MaskedRegionCapacity`; records 14 to 19 after the merge draws). The masked draws
  (`VgCameraRenderer.DrawMaskedBins`, the shadow caster and page draws) draw each region with the vertices of its bin
  (96, 192 or 384 for each cluster instead of always 384) from its first entry (`_VgListOffset` in
  LoogaVgVisibility.hlsl); a region's need (its count x 3) grows the list capacity. Unreal Nanite draws only the real
  triangles of a cluster (mesh shaders or vertex reuse batches); Unity has no mesh shaders. The draw arguments buffer is
  zeroed at creation (a new D3D12 buffer is not cleared: an unwritten record removed the GPU device once). C3 forest
  with rigid BroadLeaf parts: masked bins inside 5.9 -> 3.1 ms, edge 5.2 -> 3.3 ms (camera 23.3 -> 20.9, 22.0 -> 20.0
  ms). Tests read the regions (`VgAssemblySelectionTests.MainTriangleLists`); `VgMaskedTests` checks the region of each
  masked cluster.
- Virtual geometry card builds with the quadric simplifier (the Stage N default): the card lookups by vertex
  (`KeepCardsTogether`, `NextCardTriangles`, and in the simplify job the whole-card writer, the card level lookup and
  `TriangleCard`) follow a new vertex of a quadric or Preserve Area level to its source vertex (`SourceVertexOf`,
  through the vertex origins), as a simplification joins vertices only along edges. The card data covers the source
  vertices only, so card assemblies crashed with IndexOutOfRange (Jungle Tree Detailed 2: `KeepCardsTogether`). The
  card-tree assemblies of Oak Big, Jungle Tree Detailed 2 and Jungle Tree 1 Dense build again; Burst and Mono agree.
  Tests: `VgPreserveAreaTests` reads the new vertices of a build (`ClusterDag.ExtraVertexPositions`) in its cut area,
  and its two checks of separate cards without card levels use the meshoptimizer simplifier (the quadric simplifier
  reduces separate pieces itself, as Nanite).
- Virtual geometry masked routing by material slot (as Unreal Nanite rasterizes each material bin on its own path): a
  cluster of a masked instance takes the masked lists only when one of its own material slots is masked; clusters of
  opaque slots take the opaque lists (hardware bins, software raster). The material set table gets one more word, the
  mask of its masked slots (`VgScene.MaterialSetWords` 33, `MaskedSlotsWord`; `VgMaskedSlots` in LoogaVgData.hlsl);
  the cull binds the table. Pixels are unchanged (opaque materials keep every pixel in the masked passes too). C3
  forest (50,000 trees with 12,613 Jungle BroadLeaf 1, whose liana material is masked): camera inside 23.0 -> 17.4 ms,
  edge 21.8 -> 17.7 ms. Test: `VgMaskedTests.OpaqueClustersOfAMaskedInstanceTakeTheOpaqueLists`.
- Virtual geometry rigid parts with masked materials (stage F L5, as Unreal Nanite assembly parts draw with their
  materials): the part pass keeps the masked flags of the instance for rigid parts (card parts stay opaque, U-F17), so
  masked parts take the masked rasters. `VgLoadMaskedCornerWS` places a part by its record (`VgMaskedCorner.card`) and
  `VgMaskedVertexInput` reads part inputs through the new `VgPartVertexInput` (card or rigid part); the masked shadow
  casters pass the record on; the software alpha test of `VG_MASKED_SOFTWARE` clusters reads the part UV0. Jungle
  BroadLeaf 1: the liana alpha cards (46 rigid parts) clip as in the mesh. Tests:
  `VgAssemblyRasterTests.MaskedRigidPartsClipLikeTheExpandedMesh` (new test material `Hidden/Looga/VG Test Masked Uv`
  clips by UV0); the rigid test source puts its rock behind the sheets (it hid most of them).
- Virtual geometry rigid-part resolve (stage F L4, as Unreal Nanite assembly parts keep their own vertex attributes):
  `VgRigidVertexInput` (LoogaVgData.hlsl) gives a rigid part vertex the input that a mesh draw of the assembly source
  gives: the part normal through the cofactor matrix of the record transform (normalized; `VgCofactorNormal`), the
  instance constants of the part from the record (colour, UV channels), every other channel from the part vertex; a
  missing UV channel reads the nearest lower UV channel of the part or the record, a missing channel gets the mesh
  draw default. `VgResolveCardInput` (also used by the foliage resolve and the triangle tangents) and
  `VgResolveHasAttribute` take rigid parts. `VgScene.WriteRigidRecords` writes a UV constant as a vertex input (w = 1
  for a channel with fewer than four components). Tests: `VgAssemblyResolveTests` (rigid assembly against the expanded
  mesh, pixel by pixel through the new test material `Hidden/Looga/VG Test Attributes`; harness `CompareResolve`).
- Virtual geometry rigid-part assemblies on the GPU (stage F L3, as Unreal Nanite assembly instances): `VgScene`
  uploads rigid assemblies with one instance record each (`WriteRigidRecords`, `RecordWords`). Rows 1 to 4 hold the
  3 x 4 transform from the part frame as a card record holds its corner map (the translation with the error scale,
  then the x, y and z axis columns), so the part pass (`VgSelectParts`), the rasters, the visibility and shadow
  casters and the resolve positions place rigid and card parts in the same way. Row 0: the part mesh slot, the mode
  bit `VG_CARD_RIGID` with the instance constants of the part, the colour constant; then one row for each UV
  constant (BroadLeaf 1: 6 rows = 96 bytes per instance; a card record stays 21 rows). The shadow bias normal of a
  rigid part vertex is its own normal through the cofactor matrix of the transform (`VgRigidNormalToObject`,
  `VgPartNormalOS`). The resolve does not read the rigid part attributes yet (stage F L4). Tests:
  `VgAssemblySelectionTests` (rigid records, GPU cut = CPU cut, rigid normals; harness `CompareCuts`),
  `VgAssemblyRasterTests.RigidPartsRasterLikeTheExpandedMesh`.
- Virtual geometry rigid-part assemblies (stage F L2, as Unreal Nanite assemblies): `VgRigidParts.Find(source,
  tolerance)` finds repeated pieces of a merged mesh (same topology and UV0, least-squares affine fit within the
  tolerance, no mirror, normals within 1 deg through the inverse transpose, other channels equal or constant on each
  copy) and returns a `VgAssemblySource` with `RigidParts` (`VgRigidPart`, part frame at the vertex centroid) and
  `Instances` (`VgPartInstance`: 3 x 4 transform, replaced source triangles, constant channel values).
  `VgMeshBuilder.BuildAssembly` builds them: each part its own hierarchy with Preserve Area, then the mesh with one
  reference cluster per instance holding the part root placed by its transform, and one Preserve Area hierarchy above
  (voxel bricks with `VoxelBricks`). `VgAssemblyData` gets `InstanceTransforms`, `PartConstants`, `InstanceColors`,
  `InstanceUvs` and `IsRigid` (card arrays hold the instance part and error scale). CPU only: no GPU record yet.
  Preserve Area changes (USER 12-02): free pieces first collapse; pieces vanish only up to that collapse error (at
  least the smallest piece), smallest first; the border moves at most the group error; the group error is the error
  that meshoptimizer reports (`ClusterSimplifier.Simplify` overload with `errorLimit` and `resultError`), as Nanite.
  Free pieces (no locked class) simplify without the strict topology patch (USER 12-02, as Nanite): holes and open
  tube ends can close, so bark twigs and branch tubes shrink instead of stalling (`strictTopology` parameter).
- Virtual geometry Preserve Area cluster levels (stage F L1, as the Unreal Nanite "Preserve Area" option for foliage):
  new build input `ClusterPreserveArea` (`ClusterDagBuilder.Build(..., preserveArea)`, internal
  `VgMeshBuilder.Build(source, settings, preserveArea)`). Each group simplifies its mesh border too; pieces that touch
  the locked group border simplify without prune, free pieces with prune (meshoptimizer `meshopt_SimplifyPrune`). Then
  the unlocked open border moves out in each triangle plane (mitred corners, fixed-slope Newton steps on area, at most
  the group radius) until the group has its area again. The group error (see the L2 entry above: meshoptimizer's
  error, bounded prune) adds the largest move. Moved points are new vertices in per-group reserved room (`VertexCapacity`, default
  3 x the source vertices; unused room goes back after each level; a group without room simplifies without the move).
  `ClusterDag.ExtraVertexOrigins` / `ExtraVertexPositions`; `VgMeshBuilder` appends them (all values of the origin,
  own position) before encoding. Builds without the input are byte-identical to before.
- Looga Lighting leaf contact shadow distance fade: `_LoogaLeafContactShadowFade` (x fade start, y end, camera distance
  in meters) fades the screen-space contact shadow of the thin leaves out with distance, and the march does not run past
  the end. y = 0 (unset) keeps the old behavior. The Looga Terrain procedural grass sets it (Contact Shadow Distance).
- Virtual geometry assembly part levels (USER U-F23, as Nanite "Preserve Area"): above its cluster levels each part
  gets area-preserving levels down to one triangle (`VgPartLevels`, internal): meshoptimizer edge collapse with prune
  and no locks, vertex clustering when that makes no progress (reversed fold-over triangles dropped), then the outline
  moves out (bounded by the part size) until the level has the source leaf area; the error is the area-weighted mean
  distance over the samples where the shapes differ. The card-edge locks stay only on the cluster levels, which now end
  at one root cluster. Moved outline vertices take the UV0 of their origin vertex plus the offset through the card UV
  map. `ClusterAssemblyInput.RootLevels` / `RootLevelErrors` (fixed levels above the roots); `ClusterSimplifier.SimplifyFree`.
- Virtual geometry assembly card levels (USER 12-02): above the cards, merge levels (all cards, each with the part cut
  at `VgMeshBuilder.AssemblyMergeError` = 1/6 of a card edge, doubled per level), then `AssemblyCardLevels` halving
  levels (half of the cards, part roots enlarged; error adds the outline growth), then bricks. `ClusterCards` level
  shapes (`LevelTriangleStart`, `LevelTriangles`, `LevelHalves`, `LevelErrors`, `LevelOfVertex`) and
  `ClusterDagBuilder` `ReduceCardLevels`; card references start at error 0; progress and brick budget count a level-0
  card stand-in with its whole part; each group has output room for the next shapes of its cards.
  A group that moves its cards keeps triangles (bricks come after the card levels, USER 12-02); card levels write each
  card whole in one cluster where it fits (a larger card spans clusters, and the groups that hold one card join);
  merge levels after the first halve the triangles of a card like a cluster level (cuts of the part hierarchy); while
  a group has merge steps left its halving cards wait. A part with area-preserving levels makes no cluster levels
  above level 0 (one error measure).
- Virtual geometry assemblies (build, CPU only; the renderer does not draw them yet): `VgMeshBuilder.BuildAssembly`
  builds each part of a `VgAssemblySource` once in card space and the mesh from the part roots placed by the cards
  (corner-blended channels); each card is one level-0 cluster that starts at the part root error times the card scale.
  After the build the card clusters are references without geometry (`VgCluster.IsCardReference`, card in `Level` bits
  8 to 31: `VgCluster.Card`, `LevelIndex`), the parts and the card table are in `VgMeshData.Assembly`
  (`VgAssemblyData`). `ClusterAssemblyInput` (fixed level-0 card clusters with seeded errors, `SimplifyMeshBorders`,
  `LockedVertices`, `RootTriangles`) and `ClusterSimplifier.Simplify(..., simplifyMeshBorders, ...)` (only open edges
  between locked classes must stay). `VgCluster.IsBrick` and `VgIsBrick` (HLSL) now also need vertices;
  `VgIsCardReference` added. Tests `VgAssemblyBuildTests`.
- Virtual geometry leaf cutout (editor, `VirtualGeometry/Editor/LeafCutout`): `VgLeafCutout.Build` turns the
  alpha-masked leaf cards of a mesh into opaque leaf geometry as an assembly source (`VgAssemblySource`: parts in card
  space, one per card footprint, and cards). `VgLeafMask` reads a texture alpha through the GPU, `VgLeafOutline` traces
  the alpha outline inside a card triangle (marching squares, cut at the card edges, simplified),
  `VgPolygonTriangulator` triangulates outlines with holes. `VgMeshSource.AcquireReadable` / `ReleaseReadable` give a
  readable copy of a mesh with Read/Write off. Tests `VgLeafCutoutTests`.
- Virtual geometry raster bins (as Nanite's raster bins): when a frame has alpha passes, `VgView.BinList` sorts the
  software list and the brick list of a camera pass by raster bin (`LoogaVgRaster.compute` `VgRasterBinStart`,
  `VgRasterBinCount`, `VgRasterBinPrefix`, `VgRasterBinScatter`; raster bin 0 for material slots without an alpha pass,
  1 + n for the n-th alpha bin, from the cluster material slot mask), and each alpha pass dispatches only its raster bin
  (was: every alpha pass ran over the whole list). The large brick list is built per raster bin. `_VgRasterBinned` = 0
  keeps the old path.
- Virtual geometry brick ids (as the Nanite visibility id keeps only the visible cluster): a brick pixel keeps
  `0x80000000 | pass << 30 | (entry + 1)` (was `(entry + 1) << 9 | voxel`, 2^21 entries); the resolve and the tile
  classification find the voxel from the pixel ray and the depth (`VgBrickPixelVoxel`, with `_VgBrickInverseViewProj`
  and `_VgBrickRasterSize` of the raster). Brick lists have their own capacity (`VgFrameBuffers.BrickCapacity`, up to
  `MaximumBrickCapacity` = 2^23; `VgCapacity.Bricks`; statistics word 8; `VgViewStatistics.LargestBrickList`,
  `BrickCapacity`); the deferred list can also grow to 2^23. Shaders address lists with `VgListStart`,
  `VgListCapacity` and `VgEntryList` (`_VgMaxBricks`, `_VgFirstBrickList`; 0 = one capacity for all lists).
- Virtual geometry hybrid brick raster (as Nanite splits small and large raster work): `VgRasterBricks` runs one thread
  per brick and draws bricks of at most 32 pixels; larger bricks go to a list (`_VgBrickLarge`, built in the dispatch
  of all bins and reused by the alpha passes) that `VgRasterLargeBricks` draws with one group each
  (`VgBrickLargeArgs` writes its dispatch). Forest test overlook 79 -> 51 ms.

- Virtual geometry brick levels: the triangle groups of one level that switch to bricks share one set of bricks per
  power-of-two voxel edge (fuller bricks), and bricks merge as an octree: each level the bricks below the largest edge
  of the level coarsen to twice their edge and merge by parent cell; when all share one edge and fit one brick at up
  to twice the parent edge, they merge into it. Each level halves the voxel resolution.

- Virtual geometry brick switch (as Nanite foliage: pixel-sized voxels where triangles get sub-pixel): a triangle group
  also takes its brick when the mean edge of its simplified triangles is below the triangle error, and the brick of a
  triangle group refines to voxels of the size of the group triangles (at most 2 voxels per triangle; was: the finest
  edge with at most half a voxel per triangle, the halving budget).

- Virtual geometry brick merge: a parent brick takes at least the voxel edge of its largest child, and a larger edge
  only when the group box does not fit one brick (was: at least twice the child edge at every level). Far trees now
  end in one brick at the size they need (test trees: root voxels 4 m instead of 16-64 m; one brick per part at a 6 m
  error instead of 20-70).

- Virtual geometry small masked triangles in the software raster (as Nanite): an instance whose masked materials each
  have a software alpha pass (`VgView.TryGetBrickAlpha`: the `VgBrickAlpha` texture and `VgBrickCutoff` tags) gets
  `VgScene.MaskedSoftwareFlag` (`VG_MASKED_SOFTWARE`); in camera views its small clusters take the software list
  instead of the masked hardware list (shadow views keep the masked list). `VgView` dispatches the software triangle
  raster once for the bins without an alpha pass and once for each bin with one (shared with the brick raster,
  `DispatchAlphaPasses`); the triangles of an alpha bin pass the alpha test of their material per pixel (UV0 with the
  texture _ST, mip of the texel footprint). Forest test (50k trees, VG from 150 m): camera GPU inside 37.6 -> 19.9 ms,
  overlook 234 -> 97 ms. GPU profiler samples (Select Main / Post, Hardware Bins, Masked Bins, Triangle Software Raster,
  Brick Raster, Hi-Z Build) inside the visibility pass.

- Virtual geometry voxel brick shadows: the brick march is shared (`LoogaVgBrickMarch.hlsl`: `VgMarchBrick`,
  `VgLoadBrickLayouts`, `VgBrickAlphaShare`; `_VgBrickBin` is an int, -1 = every bin without brick alpha) by the camera
  brick raster and the new brick casters (`LoogaVgShadowBricks.hlsl`, passes `VgShadowBricks` for the atlas and
  `VgShadowPagesBricks` for the virtual shadow pages): one draw instance for each brick of the shadow brick list, the
  light-facing faces of its occupied box, and each texel marches the light ray through the brick (depth of the first
  solid voxel, caster bias along the light). `VgShadowCaster` draws the brick list after the masked bins and
  in `DrawShadowPages`, once for the bins without brick alpha and once for each bin with brick alpha
  (`VgView.PrepareBrickBins`, `BrickBinFlags`, `BrickAlphaPasses`, `BrickList`). The brick lists draw 36 vertices.

- Virtual geometry solid voxels (stage F step 3, as Unreal Nanite voxels): a voxel word stores the area density (source
  area / voxel edge squared, not capped; codes 1 to 255 = 2^-10 to 2^6 on a log scale, `VgMeshData.EncodeVoxelDensity` /
  `DecodeVoxelDensity`, `ClusterVoxelizer` `BrickVoxel.Density`). A voxel is solid or empty, the same from every
  direction (`VgVoxelSolid`, `LoogaVgData.hlsl`): solid when its area times the share of the material alpha that passes
  is at least one voxel face (Nanite's ray-hit share with a surface through the centre at one half). The march stops in
  the first solid voxel (no noise), so a far canopy occludes. The brick alpha test takes four taps on a rotated grid over
  the voxel UV spread, two mips below the spread mip, and its alpha share is the share of the taps that pass.
  `LoogaSoft/Bark` voxels take the light rule of a closed surface (`LOOGA_FOLIAGE_VG_CLOSED_SURFACE`: Lambert sphere
  mean light, not two-sided leaves). The temporary brick diagnosis switches of `VgCameraRenderer` are removed.
- Virtual geometry brick raster (`LoogaVgRaster.compute` `VgRasterBricks`, recorded by `VgView.RecordRaster` while the
  scene has bricks, software raster only): one group for each brick of the brick list, one thread per pixel of its
  screen rectangle (at most 32 x 32), a ray-box entry and a DDA over the 8^3 grid (at most 24 voxels); the pixel takes
  the first solid voxel along the ray; InterlockedMax of depth and the brick id into the software raster target. The merge draw also runs
  when only bricks wrote the target. The tile classification and the resolve skip brick pixels for now; the debug view
  draws them purple. `VgCameraRenderer.GetSelectArguments` and `RasterTarget` (internal, tests). Masked materials on bricks:
  a material whose shader names its alpha texture with the SubShader tag `VgBrickAlpha` (`VgView.BrickAlphaTag`;
  `LoogaSoft/Foliage`: `_BaseMap`) and is masked gets its own brick raster pass: its voxels take the mean alpha of that
  texture (with its _ST) at the voxel UV0 (as Nanite runs the material of masked voxels). The first pass draws the voxels of all other bins without alpha.
- Virtual geometry selection: voxel bricks go to their own lists (camera view 10 main, 11 post; shadow view 5), after
  the masked lists, as brick raster dispatch counts (select arguments 60 main, 72 post; `VgView.BrickDispatchOffset`);
  they never take the triangle lists. The views make the brick lists (and the masked lists) only while the scene holds a
  mesh with bricks (`VgScene.BrickMeshCount`). The merge draws move after the 12 list arguments
  (`VgView.ArgumentLists`). Pixel ids: triangle ids stay below 2^31 (`VgFrameBuffers.MaximumListEntries` = 2^24 - 1, so
  `MaximumListCapacity` is about half of before, 2.1 M per list); a brick pixel id is 0x80000000 | pass << 30 |
  (entry + 1) << 9 | voxel index.
- Virtual geometry data format 2: voxel bricks (`VgCluster.IsBrick`, a cluster with 0 triangles). A brick is a grid of
  8 cubed voxels: an occupancy mask, the vertex attributes of each occupied voxel (as cluster vertices), and a coverage,
  material slot, normal agreement and UV0 spread for each voxel (the voxel normal is the main axis of its leaf normals,
  so two-sided cards count the same from both sides; `VgMeshDecoder.VoxelShape`). Bricks hold geometry only; the renderer runs the material at the voxel attributes,
  as Unreal Nanite voxels. `VgMeshDecoder.TryGetVoxelRank`, `VoxelCoordinates`, `Voxel` and `VoxelBounds` are the CPU
  reference; `FindDamage` checks the masks, voxel sizes and material slots. Data without bricks keeps format 1 (same
  bytes and hashes, no rebuild); readers take formats 1 and 2.
- Virtual geometry voxel brick build (`VgMeshSettings.VoxelBricks`, off by default until the renderer draws bricks):
  each cluster group takes as its parent the simplified triangles or one brick of its triangles, whichever has the
  smaller error; with bricks the triangle error includes the surface area that the simplification loses (square root
  of the lost area), so groups of thinning cards take bricks. Bricks merge by position (8 to a group, at least twice
  the voxel edge) up to one root. `ClusterVoxelizer` clips each triangle to the voxels (exact area, mean vertex values
  at the area centre, majority material). `ClusterDagBuilder.Build(..., ClusterBrickInput)`; `Cluster.IsBrick` and the
  voxel fields; `ClusterDag.Voxels`, `VoxelValues`. The settings hash covers `VoxelBricks` only while it is on, so
  existing data keeps its hash (checked: equal hashes before and after).
- `VgMeshSource.FromMesh` reads a mesh without CPU data (Read/Write off, for example after the editor loads it again)
  through a temporary copy of its GPU buffers. Before, the build threw; the Library cache now gives a reason for a
  build that fails.
- Virtual geometry data of meshes with masked materials (leaf cards) uses a 4 times finer position grid
  (`VgMeshSettings.Masked`, 1/8192; about 3 to 4 percent more data): on the default grid, overlapping and crossing cards
  change their depth order at some edge pixels. `VgMeshes.TryGet(mesh, masked, ...)`, `VgMeshRule.GetBuildSettings`;
  the Library cache keeps both variants; the player table build takes the masked variant when any renderer uses the
  mesh with a masked material; Looga Instancing asks for it from the prototype materials. `VgMaterials.IsMasked` and
  `AnyMasked` (moved from `VgScene.IsMasked`, which stays) let Instancing and the editor check materials.
- Looga lighting thin-leaf mark (GBuffer1 G): bit 7 turns on the leaf contact shadow, bits 0 to 6 hold the strength
  (127 steps; before 255). `PackLoogaThinLeafStrength(strength, contactShadow)` is new; the one-argument form keeps
  the contact shadow (the Looga Terrain procedural grass, unchanged). `UnpackLoogaThinLeaf` reads both. The foliage
  virtual geometry resolve marks its leaves without the contact shadow, as the SSSSProfile marker of their meshes.
- Virtual geometry instances can mix masked and opaque materials (for example a tree mesh with bark and leaf cards):
  such an instance draws all its clusters with the masked passes, and the bin of each opaque material in it also
  draws the masked lists (`VgScene.MaskedBinCount` counts it). The opaque material needs both masked passes, and the
  masked passes clip only while the masked switch of the material is on (rule in `LoogaVgVisibility.hlsl`;
  `LoogaLitVgMasked.hlsl` now checks `_AlphaClip`). Before, `VgScene.Add` refused such an instance.
- Virtual geometry passes for `LoogaSoft/Foliage` and `LoogaSoft/Bark`: `VgResolve` (new
  `Shaders/Foliage/LoogaFoliageVgResolvePass.hlsl`) rebuilds the vertex values of a mesh pixel (canopy depth, crown
  direction, leaf variation and color variation at the three corners, interpolated) and runs the body of the G-buffer
  pass (new `LoogaFoliageGBuffer.hlsl`, shared with the mesh pass). Thin leaves take the GBuffer1 G mark
  (`PackLoogaThinLeafStrength`), because virtual geometry draws no `SSSSProfile` pass. The masked visibility, shadow
  and page passes (`LoogaFoliageVgMaskedPass.hlsl`) clip as the mesh passes. Bark with backlighting or SSSS stays on
  meshes (`VgUnsupportedKeywords`). The foliage surface functions sample through `LOOGA_FOLIAGE_SAMPLE`, clip through
  `LOOGA_FOLIAGE_CLIP` and take `LOOGA_FOLIAGE_ODD_NEGATIVE_SCALE` (`LoogaFoliageSampling.hlsl`), so the resolve can
  sample with the UV steps of the pixel; `VegetationCoverSampleLayer` takes the UV scale. Both shaders now include
  `DOTS.hlsl` and their input file in each pass (not in `HLSLINCLUDE`), so the virtual geometry passes have no DOTS
  instancing variants. New helpers with explicit inputs: `LoogaFoliageCrownNormalAt`, `LoogaFoliageLeafVariationAt`,
  `LoogaFoliageGradeShadeAt`. Mesh pixels stay the same (measured within the run noise).
- Instancing virtual geometry carries the per-instance data of shaders with the tag `LoogaInstanceAppearance = Data`:
  `InstanceAppearance.Custom` goes to `VgInstance.CustomData` (`_LoogaInstanceData` in the foliage resolve), also on
  `UpdateAppearance` (new `IInstanceVirtualGeometrySink.SetCustomData`). Such materials no longer keep their meshes; a
  `Vegetation` appearance still does. A Looga foliage material that reads the canopy crown fitted to each part (canopy
  depth from the crown, or crown normals that are not baked) keeps its meshes. Deforming prototypes (wind) still keep
  their meshes.
- Instancing voxel assets (first part of a voxel far LOD for trees): `InstanceVoxelAsset` keeps the baked voxels of a
  tree. Its 3D textures hold the extinction, colour, leaf axis and surface values in a few levels. `InstanceVoxelBaker`
  bakes the asset from the first LOD of a prefab. The bake takes area samples on each triangle, drops leaf samples
  below the alpha cutoff and uses BC compression (about 2.5 bytes for each voxel). It darkens the inner crown by its
  sky visibility (`SelfShadow`), keeps the main axis of the two-sided leaves and their agreement, and moves bark
  samples into the bark (`BarkInset`) so trunks keep their width. New shader `LoogaSoft/Foliage Voxel` draws an asset
  in one box per instance: a ray march with a stochastic coverage threshold (stable for TAA), the thin-leaf foliage
  G-buffer (leaf axis turned to the viewer like a two-sided leaf, light of the leaf spread), depth, and the
  ShadowCaster and Looga shadow page passes (`ShadowThresholdScale` for fuller shadows). Looga Foliage materials can
  add constant-buffer fields through `LOOGA_FOLIAGE_EXTRA_CBUFFER_FIELDS`. No LOD tool uses the asset yet.
- Looga Shadows partial page fills (GPU-owned page table): a resident page whose only change is in this frame's changed
  caster regions fills only the texels of those regions. The other pages that fill (new pages, refills, a new grid, a
  carried frame, the page check) fill whole. `LoogaShadowCasterCache` keeps up to 64 changed regions for each level
  (before: one rect around all regions). `LoogaShadowGpuPages.PageRects` gives the texel rect of each page to fill and
  `FillRegions` the copy region of each fill (`Shaders/LoogaShadowPageRects.hlsl`). The scene caster cull, the
  Instancing fill views (`InstanceShadowSplits.SetViewCull` parameter `fillPageRects`) and the virtual geometry fill
  views draw a caster only over these texels.
- Virtual geometry shadow fill views with a GPU-owned page table select only the instances and clusters above the pages
  to fill (`LoogaShadowCasterViews.TryGetPageMask`, `PageMasks`, `PageRects`, `LoogaShadowPageMask`). Before, a fill
  view drew every cluster inside its rect. A moving camera in a forest of 50,000 trees (12,000 on virtual geometry): VG
  page writes 71 ms to 0.04 ms for each frame.
- Instancing renderers publish up to 8 separate changed static caster regions for each publication (before: one region
  around all changes), so changes far apart do not redraw the cached shadows between them.
- Looga Shadows caster audit (**LoogaSoft > Graphics Pro > Shadows > Caster Audit**): the report lists the shadow
  casters on the compatibility path of the virtual shadow pages (shaders without a `LoogaShadowPages` pass) by shader,
  with renderers, Looga Instancing instances and triangles (`LoogaShadowCasterAuditResult.CompatibilityCasters`). They
  are not offenders. New `InstanceRenderer.GetPartsWithoutShadowPages` gives the LOD 0 parts of a prototype without the
  pass. `Shadows/Documentation~/shader-integration.md` describes the compatibility path and how a custom shader adds the
  page write pass.
- Instancing: arena populations that use temporal Hi-Z stay in the renderer-wide culling passes. The new
  `BatchSelectOcclusion` kernel tests their selected slots against the camera Hi-Z and counts the weighted samples of
  all of them in one statistics buffer, with one readback for each view. Before, each Hi-Z population (for example
  each tree prototype) recorded its own reset, select, cull and readback dispatches (Kubera World: +0.09 to +0.16 ms of
  camera culling in every view). `InstanceRenderer.BatchedOcclusion` (default true) turns this off for A/B
  measurements.
- Instancing Hi-Z occlusion for expensive meshes: a population also uses temporal Hi-Z when its instances have
  `InstanceHierarchySettings.OcclusionTriangles` LOD0 triangles in all (default 1,000,000; 0 = off), not only from
  `OcclusionInstances` (8,192) instances (`InstanceHierarchySettings.DefaultOcclusionTriangles` sets the default before
  the renderers start, for example 0 for a benchmark with the old rule). The adaptive camera sample counts an instance once for each 1,000 LOD0
  triangles, so the 8,192-candidate floor and the rejection ratio follow the saved triangles. Before, tree populations
  (a few hundred to a few thousand instances of 5,000-70,000 triangles) never used Hi-Z, and trees that terrain hid
  were drawn (Kubera World: about 4 ms of camera GPU in the tree views).
- Fixed: `VgScene` threw a NullReferenceException in every camera render after the material sets grew past the
  material bin buffer (more than 16 sets after a flush). It read the size of the buffer after it released it, and
  virtual geometry stayed broken until a domain reload. It now reads the size first.
- Virtual geometry shadows: each shadow view has its own cluster list capacity. Before, all views took the capacity
  of the fullest view, so a full static refill (10 cached levels) made 10 lists of the coarsest level's size
  (201 MB in a large world; 78 MB now, with the same clusters). `ShadowClusterListCapacity` reports the largest
  view capacity.
- Fixed: virtual geometry clusters were missing in the coarse cached shadow levels after a full static refill with
  new list capacities (each editor start and player load). The first fill overflowed the initial lists and the cache
  kept that draw. A fill view that overflows and grows its lists now redraws the cached shadows once. A fill view
  keeps the view slot of its level, so its lists keep their size while other levels start and stop filling.

- Fixed: at an editor start, Looga Instancing compiled prototypes before the render pipeline set
  `Shader.globalRenderPipeline`. The SubShaders with a `RenderPipeline` tag were not selected, so the compile read the
  fallback SubShader (no `VgResolve` pass, no material tags) and the prototype cache kept that result: kit meshes drew
  as meshes instead of virtual geometry until the cache was cleared. `InstancePrototypeCompiler.Compile` now sets the
  shader tag of the active pipeline asset first, as the pipeline does when it starts.

- Vegetation wind: `_WindSkeletonParams.w` is the skeleton anchor height in object space meters. The skeleton motion
  fades in from the ground up to this height, so branch elements that reach the ground (stilt roots) stay on it.
  0 (default) keeps the full motion everywhere.
- `LoogaSoft/Foliage` has the tree look inputs of the SeedMesh adapter: `_BaseColor` tint, `_Saturation`,
  `_RegionGrade` (Vegetation Grade Field shades) and `_LeafVariation` (clump hue, saturation and value). It also has a
  compact glow: `_GlowMap` (R mask) times the HDR `_GlowColor`, with one slow world-space noise pulse (`_GlowParams`:
  intensity, noise scale, pulse speed, minimum share; intensity 0 is off). `LoogaSoft/Bark` has `_Saturation` and
  `_RegionGrade`. Both shaders have the tag `LoogaInstanceAppearance = Data`, so InstanceSet placements give all parts
  of a plant one grade shade. The default values do not change existing materials. `LoogaSoft/Grass` declares
  `_BaseColor` and `_Saturation` as hidden neutral properties (shared input).

- Vegetation wind: optional wind skeleton on Looga Foliage and Looga Bark (`_LOOGA_WIND_SKELETON`). Each
  vertex finds an element (trunk, branch or leaf cluster) through UV channel 1. The element and its parents turn
  around their own pivots (`_WindSkeleton` texture: pivot, parent, axis, length, level, phase), with a bend along
  each element. Normals, tangents and motion vectors follow. `_WindSkeletonGrid.w` (reach) extends the instance
  bounds. Materials without the keyword keep the old wind.
- Vegetation wind: `_LeafWind.w` adds a leaf flutter phase from the object space rest position (waves per meter,
  default 0 = no change). Meshes without a per-leaf vertex alpha phase need it, else the whole crown flutters as one.
  The wind inspector shows the leaf height phase (z) and the position phase (w).

- `LoogaSoft/Bark` has optional bark layers (keyword `_LOOGA_BARK_LAYERS`, inspector section Bark Layers): a second
  tiled bark blended by vertex red with the layer 2 height (Unreal HeightLerp), and a color surface layer on the high
  parts where vertex red is low (vertex alpha, a surface mask holds it back). Mask maps hold G occlusion, B height,
  A smoothness. Each layer has its own UV scale and offset. Materials without the keyword do not change.
  A top layer (moss, `_TopLayerColor` alpha = amount) takes faces that look up (Unreal WorldAlignedBlend), held back
  by the surface mask and optionally by vertex alpha, with a HeightLerp on its albedo alpha.

- `LoogaSoft/Foliage` has an optional `_MaskMap` (URP Lit layout: G occlusion, A smoothness, keyword `_MASKMAP`,
  set by the material inspector when a texture is assigned). `_Smoothness` multiplies the map smoothness. Materials
  without the map do not change.

- Fixed: virtual geometry safe mode turned on without a crash when an asset import worker process read the start
  marker of the running editor (for example during a model import). `VgSafeMode` now ignores import worker processes.

- Virtual geometry is automatic in Looga Instancing: a prototype without an `InstanceVirtualGeometry` component draws
  through virtual geometry when every LOD0 mesh renderer has data (`VgMeshes`, the project rule) and every material can
  draw through it (`VgMaterials.Issue`, no vertex motion or wind, no `LoogaInstanceAppearance` per-instance data). A
  prototype gets one virtual geometry part for each LOD0 mesh renderer (before: one renderer only). Automatic fallbacks
  keep the meshes with a reason (`InstancePrototype` Info diagnostic, no console message); `SceneInstanceProvider`
  compatibility reports list only warnings. `InstanceVirtualGeometry` is now an optional override with `Mode` Automatic
  (its `Mesh` when set, else the automatic data) or Off. New `InstanceRenderer.GetVirtualGeometryRoutes` and the window
  LoogaSoft/Graphics Pro/Virtual Geometry/Prototypes (each live prototype: virtual geometry or meshes, and the reason).
  The compiler signature includes the component mode and the project rule.
  `VgMaterials.Issue` also keeps a material on meshes when its shader has no `UniversalGBuffer` pass: the resolve
  writes the G-buffer, so the meshes of such a shader (for example a forward-only pass) would get other lighting.

- Virtual geometry without .vgmesh files: a project rule (Project Settings > LoogaSoft > Virtual Geometry, `VgMeshRule`, default on,
  from 1,000 triangles) gives virtual geometry data to static meshes (no skinning, no blend shapes, triangle lists). The import header of
  each model and mesh asset has the override Project Rule / Always / Never (importer user data `LoogaVG:Always` / `LoogaVG:Never`; user
  data of other tools is never overwritten). `VgMeshes.TryGet(mesh)` builds the data the first time a caller asks and keeps it in
  `Library/LoogaVirtualGeometry/Meshes` by a content key (asset dependency hash and mesh id, or the hash of the mesh data for a mesh that
  is not a saved asset, plus the build settings and `VgMeshBuilder.BuildVersion`, now public). A player build adds a `VgMeshTable` to
  each scene with the data of its LOD0 meshes that have virtual geometry materials (`VgMeshTableBuild`, scene and prefab dependencies);
  the player finds the data through `VgMeshes.TryGet`. Nothing draws differently yet: Looga Instancing still uses only
  `InstanceVirtualGeometry` and `.vgmesh` files.

- Fixed: Looga foliage shaders drawn by Looga Instancing used the material `_CanopyCrown` and `_CanopyCrownSize` instead of the crown
  that Looga Instancing fits to each tree part. The renderer writes the crown once for each batch (no per-instance bit), and the URP read
  with a default returned the material value for such metadata. New `LOOGA_DOTS_BATCH_PROP_WITH_DEFAULT` reads the batch value. Changed:
  the crown normals (`_CrownNormals`) now point away from the base of the crown (the center lowered by the half height), so leaves lean
  toward the sky and the sun; the shell weight and the canopy depth still use the center. Look: close to the look before the fix, which
  used a small crown low on the trunk (material default).

- Fixed: Looga Instancing impostor bakes were empty (alpha 0 in every atlas), so impostor LODs drew nothing. The baker used
  `Camera.RenderWithShader`, which URP does not run. It now draws the first LOD of the source with a command buffer. The bake also fills
  the empty texels of each tile with the nearest colour and normal (no dark outline in the mips), stores the normal of the visible side of
  double-sided leaves, and sets the impostor cut to the lowest cut of the clipping source materials. Leaf normals get the Looga foliage
  crown normal blend of their material (`_CrownNormals`, same crown fit and direction as `LoogaFoliageCrownNormalWS`; baked crown normals
  are not read). The alpha of each lower mip keeps the leaf coverage of the first mip, so far
  impostors do not get thin and small. An octahedral view now holds the
  bounding sphere, and the card has the same size as the view (before, the card was smaller than the view, so the impostor was too small).
  New `InstanceImpostorBaker.RebakeAtlases(compiledPrefab)` captures the atlases of a baked impostor again and keeps its asset GUIDs.

- Fixed: the "Relightable Impostor" shader was black in deferred renderers with Looga lighting. It has a GBuffer pass on the Looga "Lite"
  contract now. Its colour pass is `UniversalForward` (forward renderers only; stripped from deferred builds). The default cut is 0.2.

- Virtual geometry: new build option "Preserve Area" for foliage (`VgMeshSettings.PreserveArea`, `CardTriangles` (32), `CardLevels` (4),
  default off), as the Unreal Nanite option. The leaf cards (separate pieces of up to 32 triangles) get a fixed rank and scaled copies;
  a coarser level keeps the half of the whole cards of a group with the lower ranks and draws them sqrt(2) larger, so the leaf area holds
  (`ClusterCards`, `ClusterDagBuilder.Build` with cards). Before, groups of leaf cards did not simplify (a test oak: 96 / 54 / 3 / 4 clusters
  per level; with the option 96 / 62 / 34 / 17 / 9 / 7). The error of a card level is the mean distance to the nearest kept card, so at
  1 pixel the levels start far away (about 830 m for an oak with 1.2 m cards). Without the option the build output is the same, except
  `VgMeshData.SourceHash` (the settings are larger).

- Fixed: a scene save after a barrier build (or another change that Looga Instancing takes over) wrote the Edit mode shadow marks of prefab
  instances into the scene (`m_StaticShadowCaster` overrides). The save guards now clean every renderer that had a mark.

- Removed, with HTrace: `LoogaLightingFeature.externalIndirectDiffuse`, `SetExternalIndirectDiffuseSource`, the passes "Looga Hold Deferred
  Stencil" and "Looga External Indirect Stencil", `_LoogaExternalIndirectDiffuse`, `EvaluateLoogaGBufferAmbient` (use `EvaluateLoogaBakedDiffuse`),
  `LoogaGBufferAmbientWeight`, `InstanceSet.Revision` and `InstanceSet.GetWorldPlacements`. The image does not change.

- Looga Shadows: new saved setting "Virtual Shadow Pages" on the renderer feature (`PagedResolve`, default off). A platform or camera without
  support (no compute, asynchronous readback, random write targets or raw shadow depth, or a stereo camera) draws with Cached Levels.

- Looga Shadows: with the GPU page table, the fill views of a moving camera stay in the first cull. When they do not fit next to the level
  views, the pages of one level wait one frame and read a coarser level (`DefersFillViews`, diagnostics, on).

- Looga Shadows: a scene load in the editor no longer destroys the pool of the virtual shadow pages.

- Looga Instancing: a material profile can say that a source never moves (`InstanceMaterialProfile.IsStill`). The SpeedTree profile says it for trees without
  wind data, so cached shadows hold them and they are not drawn into the shadow pages each frame.

- Looga Instancing: the shadow page marks of an instance use the boxes of its draw parts (`InstanceCasterBoxes`, up to 27 per part, with the
  deformation padding) instead of its cull sphere. A large wind tree no longer makes every fine shadow page dynamic. Needs a uniform scale
  and, for more than one box, a readable mesh. The boxes follow the SpeedTree LOD transition (`InstanceMaterialProfile.LodMorphChannel`).

- Looga Shadows resolve, cheaper filter: each PCSS tap of a level handoff reads one of the two levels (no second filter), and the filter ends after
  8 taps that agree (`AdaptiveFilter`, diagnostics, on). The denoise ends early on equal samples, the blocker pass has no visibility tap, and
  pages with propagated entries have no fallback loop (`_LOOGA_SHADOW_PAGES_PROPAGATED`). GPU, resolve: virtual pages -0.35 to -0.77 ms, clipmaps
  up to -0.49 ms.

- Forward passes compile one lighting model instead of all seven: `LoogaLightingModelKeywords.hlsl` (#include_with_pragmas before
  `LoogaMasterLighting.hlsl`), global keywords that `LoogaLightingFeature` sets with `_LoogaLightingModel` (none: Disney Burley), and
  `LoogaLightingModelStripper`, which keeps the models of the build's renderers. A grass forward variant: 21.8 s -> 2.9 s. Foliage family,
  Lit, Lit Detail, Lit Lite, Skin, Crystal, Glass and the Custom Lit template. Shaders without the include, and Shader Graph, keep the
  run time switch over all models.

- Player builds: `LoogaForwardPassStripper` removes the UniversalForward passes that a deferred build never draws (URP keeps them, and
  each Looga forward variant takes 80 to 100 s to compile; Kubera World: 79 % of the compile time of a full build). A shader takes part
  with the SubShader tag "LoogaForwardPass" = "TransparentOnly" (Lit, Lit Detail, Lit Lite, Skin, the foliage family, Vegetation Lit).
  The pass stays when a renderer of the build is not Deferred or Deferred+, or when a material asset with the shader has a transparent
  queue. A material that becomes transparent only at run time needs the setting "Strip Opaque Forward Passes" off (Project Settings >
  LoogaSoft > Lighting).

- Looga Shadows (stage D2 step 4, PagedResolve with PagedScratchTarget and PagedDoublingLevels): the GPU owns the page table.
  - A scratch frame draws its pages after the GBuffer (in forward after the depth prepass), directly before the resolve:
    `LoogaShadowRendererFeature.PagesAfterGBuffer` (default on). The page passes restore `unity_MatrixInvV`.
  - `GpuPageTable` (default on, doubling frames with propagated entries): the GPU allocates the pages from the marks of the
    same frame (`LoogaShadowGpuPages`, `LoogaShadowPageTable.compute`): free list, kept pages, changed pages, budget with
    the pages nearest the camera, fill and merge lists with indirect arguments, page masks for the casters. The pool has
    the size of the tier's budget, and static and dynamic pages share it. Wanted pages are the exact marks, their parents
    and the whole windows of the four coarsest levels. The mark readback runs only for `PageMarking` diagnostics.
  - The CPU records static draws for the planned pages: while the camera moves, the pages that the view of the camera can
    read; else the last known wanted pages; minus the pages that the last feedback shows clean. One fill view per level.
    Engine casters of the levels with an engine split draw in each frame as dynamic casters (no strips or owed rects).
  - Off, and in frames of other layouts, the CPU table allocates from late marks as before.
  - Looga Instancing: `InstanceShadowSplits.SetViewCull` takes fill views (page mark view level below 0, the pages to fill
    after the resident pages) and a list for deferred culls (`ViewCull.TryDefer`, `PageViews`, `PageMasks`): the shadow
    renderer executes them after the page allocation. `LoogaShadowCasterScene.SetViewMaskPages` and `RecordCull` with page
    masks. `LoogaShadowPageTarget.GpuCounters`: the page ranges of a GPU-owned table for page casters.
  - The feedback reads back every second frame while the camera moves, and every fourth frame at rest.
  - `SinglePassPages` (default on): one page write draw for each caster and all levels. The GPU culls write the level into bits 20 to
    23 of the visible entries of a merged list (`InstanceShadowSplits.SetViewCull` mergePages, `MergedPageRenderingLayer`,
    `ViewCull.AddMergedPageDraw`, `GetMergedPageBatchLayer`, `LoogaShadowCasterScene.SetViewMergedLevel`). Populations and caster
    scenes with more than 2^20 instances, and Instancing culls with 6 or fewer views, keep one draw for each level.
  - `LoogaShadowPageWrite.hlsl` is included before the vertex function: it redefines `UNITY_SETUP_INSTANCE_ID`, `TransformWorldToHClip`,
    `ApplyShadowBias` and `_ShadowBias`, so the vertex gets the level's clip position and bias. A fragment must call
    `UNITY_SETUP_INSTANCE_ID` or `LoogaPageWriteSetLevel` first. `_LoogaPageWriteWindow` is replaced by the per-level arrays.
  - The caster scene keeps the visible lists of a batch together (`_LoogaCasterViewLists`).
  - The caster scene's draw plan skips views without dirty pages and walks the touched batches once per view.
  - Diagnostics: `LastGpuPages`, `LastLatePages`, `LastPlannedPages`, `LastWantedPages`, `GpuPageMarkMargin`.

- Looga Shadows (stage D2 step 3, PagedResolve with PagedScratchTarget): Looga Instancing and Looga Terrain casters write
  shadow pages, static and dynamic.
  - `LoogaShadowPages` pass in the foliage family (`LoogaFoliageAuxPageWrite`: SeedMesh, Foliage, Bark, SpeedTree8, Grass),
    `Looga/Terrain/Vegetation Lit` and the relightable impostor. `InstanceShaderCapabilities.ShadowPages`.
  - `LoogaShadowPageWrite.hlsl`: the lookup has the toroidal index of the page table. `LoogaShadowPageWriteBegin` and
    `LoogaShadowPageWriteEnd` for alpha tests: a pixel without a page or behind a stored caster stops before its texture
    work. Cheaper exponent of the constant bias (same value).
  - View culls (`InstanceShadowSplits.SetViewCull`): `InstanceShadowViewFlags.PageWrites` draws parts with the pass in ranges
    of `InstanceShadowSplits.PageWriteRenderingLayer`, `GetViewCullPageBatchLayers`, `ViewCull.AddDrawnPageBatchLayer`. The
    GPU cull of a level view marks the resident pages under each visible instance and drops an instance without one
    (`pageMarks`, `pageMarkViews`, `residentPages`).
  - Dynamic pages: the merge kernel makes dynamic pages from the marks (copies of the static pages) and writes their lookup;
    the pass "Looga Shadows Dynamic Page Writes" draws all levels. Only a level with other dynamic casters (engine casters,
    materials without the pass, GPU casters with content) draws a scratch tile and merges it. Fill rects without such
    casters clear their pages in compute. The page write passes draw into a small color target of the tile's size.
  - `LoogaShadowRendererFeature.DynamicPageWrites` (diagnostics, default on, with `ScenePageWrites`), `LastScratchLevels`,
    `LastScratchFillLevels`. `ILoogaShadowCasterContent`: a GPU caster can report that it has no casters (VG does).

- Looga Shadows (stage D2 step 2, PagedResolve with PagedScratchTarget): the GPU caster scene writes shadow pages.
  - `LoogaShadowPageWrite.hlsl`: a shadow caster pass with LightMode `LoogaShadowPages` writes its depth into the
    physical pages with `InterlockedMax` (pool as random write target 1, a per-level lookup of window page to pool
    texel). The pixel shader adds the hardware depth bias of the hardware raster (constant x 2^(exponent - 23) +
    slope-scaled x the largest depth slope), so the pages match the scratch path. `LoogaSoft/Lit` has the pass.
  - In a scratch frame, the fill views of the paged levels allow page writes: scene batches with the pass draw in
    their own ranges (rendering layer `LoogaShadowCasterScene.PageWriteRenderingLayer`) and the new pass "Looga Shadows
    Scene Page Writes" draws them after the page copies, clipped to each fill rect. Other batches draw into the scratch
    target as before (`PlannedCompatibilityDrawCount`). Page check frames draw everything into the scratch target.
  - `LoogaShadowRendererFeature.ScenePageWrites` (diagnostics, default on). `LoogaShadowCasterScene`: `AddView` with
    page writes, `HasPageDraws`, `GetRendererListParams` with page writes, `PlannedPageDrawCount`. The scratch lists
    now filter out the page write rendering layer.

- Looga Shadows (stage C2 step 7, PagedResolve): quality tiers and editor camera caps.
  - Doubling frames: the quality tier scales the finest level radius and sets the page pool budget. Low x2 radius
    (one level fewer, 128 MB), Medium and High x1 (160 MB), Ultra x0.5 (256 MB). Every tier uses level tiles of 2,048
    texels (16 x 16 pages); a 4,096 tile does not fit the 32 x 32 page table. The quality table of receiver-fitted
    levels does not change.
  - `PagePoolBudget` and `SceneViewPagePoolBudget` default to 0: the tier's budget. A value above 0 overrides it.
    Scene views now use the game tier's budget (was 64 MB).
  - `LoogaShadowSceneView.Quality` (editor only, per user): the tier of Scene views (Same As Game, Low, Medium, High,
    Ultra), in the Scene Camera menu of each Scene view under "Shadows (Looga)".
  - A camera that did not render during 300 renders of other cameras frees its page table, page marks, caster caches
    and receiver bounds. The count advances only when cameras render.
  - Kubera editor (Medium): unchanged pages and `PagedCheck` 0 px; each tier within its budget on a 330 m traversal
    with no holes and no denied pages; a moving Scene view leaves the game camera's pages unchanged.

- Looga Instancing (stage C2 6f CPU, view culls with many views): less main-thread time per cull.
  - `InstanceRenderer.CullViews`: a view cull pass writes the draw commands of its own view only. The split loop ran
    over all views and skipped all but one, so the cost grew with the square of the view count. Same commands.
  - `InstanceWorldHierarchy.EvaluateViews` (Burst): one walk over regions and cells for all views of a cull, one
    distance test per region and cell, then the plane test of each view. It returns the decision of the view with the
    most candidates, as one `Evaluate` call per view did (test `ViewsMatchOneEvaluationForEachView`).
  - `VisibleSplits` tests the population bounds against the split planes in Burst (`SplitMaskKernel`), with the same
    arithmetic as `Intersects`.
  - CPU markers inside the cull: `Looga.Cull Hierarchy`, `Looga.Cull Batch Plan`, `Looga.Cull Rules`, `Looga.Cull
    Batch Add`, `Looga.Cull Parts`, `Looga.Cull Commands`, `Looga.Cull End`. `InstanceCullStats.DrawCommands` and
    `DrawRanges` count the written commands and ranges (with `MeasureCulling`).
  - Kubera editor (review pose, Looga Shadows paged): GPU caster scene cull 2.57 -> 1.92 ms with 4 views, 4.15 -> 2.06
    ms with 10 views (doubling levels); the same draw commands; `PagedCheck` 0 px.

- Looga Shadows (stage C2 step 6e, PagedResolve): transparent receivers that read pages take the level of the opaque
  resolve. `LoogaTransparentMainLightShadow` (`LoogaTransparentShadowPages.hlsl`, used by Looga Water and Water Mist)
  chooses the level with `LoogaFindClipmap` over all levels and the transform `_LoogaWorldToShadow[level]`, one level
  per sample (no blend between levels), with URP's tap offsets and weights. URP's cascades hold only levels 0 to 3,
  so with doubling levels water and mist past 64 m got wrong shadows (Kubera review pose: 75 % of the far pixels
  disagreed with the opaque resolve; now 0.2 %, penumbrae only). The file now includes
  `LoogaShadowClipmapLevels.hlsl`. Diagnostics `PagedTransparentLevels` (default on; off: URP's cascade).

- Looga Shadows (stage C2 step 6d2): the PCSS filter starts at its kernel level (`LoogaKernelLevel` in
  `LoogaShadowClipmapLevels.hlsl`): the finest level from the receiver's level whose footprint blend is below 0.999
  (with 2,048 texel tiles, a kernel radius below about 203 texels). The handoff chain gave the finer levels at most
  0.001 weight, so the result is the same without their filter, and the 3 handoffs now count from the kernel level.
  The page marking marks the levels up to the maximum penumbra's kernel level. `_LoogaShadowLevelOptions` (x: kernel
  level, y: transparent level diagnostics); feature diagnostics `KernelTexelLevels` (default on). Kubera editor: same
  image and marks, resolve cost equal within 0.005 ms.

- Looga Shadows (stage C2 step 6d1, PagedResolve with doubling levels): propagated page table entries.
  - Entry encoding: bits 0 to 13 pool x, 14 to 27 pool y, 28 to 31 level difference + 1 (0: no page). 14 bits hold
    every texel of a D3D12 texture. The table and the merge write difference 0 (`LoogaEncodePageEntry`,
    `LoogaPageEntryLevelDifference`, `LoogaPropagatePageEntry`, `LoogaPageTableIndex`).
  - In doubling scratch frames, `FinishMerges` runs a propagation pass after the aprons ("Looga Shadows Page
    Propagation", `LoogaPropagatePageEntries`): each empty window entry points at the nearest coarser ancestor page.
    The resolve reads one entry per tap: a propagated entry reads the ancestor page at the shifted texel with the
    depth offset of the two levels (`_LoogaPageDepthRows`), and `_LoogaPageFallback` is (0, 1) on every level, so the
    fallback loop does not run. A bilinear tap whose first coarser texel is on the neighbouring coarser page reads
    that page's entry when it is a page of the same level, else it clamps into the ancestor page on that axis. The
    Unallocated check shadows taps with a propagated entry. The quality table's 4 levels keep the fallback loop.
  - `LoogaShadowPageTable.Prepare(..., propagateEntries)`; feature diagnostics `PropagatedPageEntries` (default on).
  - Kubera editor: same results as the loop at rest (resolve 1.340 ms both, pass 0.008 ms); with a 40 MB page budget
    the resolve went from 2.88 to 1.55 ms.

- Looga Shadows (stage C2 step 6d0, diagnostics): the PagesVersusClipmaps page check covers more than 4 levels. Its
  reference atlas is 2 level tiles wide and as many rows high as the levels need (10 levels: 4,096 x 10,240, check
  frames only); the reference resolve scales its atlas UV y (`_LoogaAtlasUvScaleY`, 1 otherwise). The reference
  capture (`PageReferenceCapture`) keeps levels 0 to 3.

- Looga Shadows (stage C2 step 6c, PagedResolve): paged levels of doubling radius.
  - Feature `PagedDoublingLevels` (default on, paged frames only): the levels double their radius from the near
    clipmap radius until they reach the shadow distance (at most 10; Kubera: 8 m to 4,096 m, 10 levels). Each level
    is centred on the camera's light-space position, rounded to whole pages: no frustum fit, a fixed texel size per
    level, and the window moves by whole pages. Cached Levels without pages keeps the quality table's 4
    receiver-fitted levels (`FitReceiverLevel`, unchanged).
  - Every doubling frame is a scratch frame (levels beyond 4 have no atlas tiles): a level whose key changes refills
    all its pages in the same frame (`LoogaShadowCasterCache.PlanPaged` `refillOnKeyChange`), the paged transparent
    fallback is off, and debug views of the atlas show no levels. A platform without raw shadow depth sampling or a
    caster with a post pass keeps the quality table's levels.
  - The view matrix of a doubling level holds only the light rotation and depth; the centre goes into the
    projection. With a power-of-two near radius the window origin is an exact offset, so static casters drawn at
    another origin give the same texels (Kubera: 0 differing texels, before up to 124,000 in a level).
  - `LoogaShadowResolvedSettings.Resolve(..., maximumDoublingLevels)`, `DoublingLevels`, `GetDoublingRadius`;
    diagnostics `DoublingLevelLimit` (1 to 10; 4 lets the page check's 4-tile reference hold every level).
  - Page check fix: the marks check found the level of a tap from a 2 x 2 tile grid, so taps on levels 4 and up read
    the marks of levels 2 and 3 (`LoogaIsAtlasTexelMarked`).

- Looga Shadows and Looga Instancing (stage C2 steps 6b3 and 6b4, PagedResolve): engine splits on the finest levels only.
  - Feature: Unity culls at most 6 splits per light, so only the finest 4 levels get an engine split (2 strips stay).
    A coarser paged level has no engine split and owes no engine rects (`LoogaShadowCasterCache.ClearDebt`); the
    GPU caster scene, Looga Instancing and Looga Terrain draw it through the scene's views. The static splits follow
    the engine levels. With 4 levels or fewer nothing changes. Diagnostics `EngineSplitLevelLimit` (1 to 4) and
    `LastEngineSplitLevels`; `LoogaShadowRuntimeDiagnostics.EngineSplitLevels`.
  - Paged frames request the automatic caster tracking also when Automatic Caster Tracking is off, so plain
    MeshRenderers reach every level through the scene (turning the setting off does not stop it while PagedResolve
    is on).
  - `LoogaShadowRendererSource`: a submesh whose material has no ShadowCaster pass casts nothing, so the scene skips
    it instead of rejecting the renderer (before, a renderer with such a submesh stayed on the engine path).
    `CountEngineCasters` counts the tracked renderers that only the engine path draws.
  - Debugger window: "Engine Split Levels" and a warning when levels have no engine split, with the count of
    engine-path casters (they cast shadows only into the finest levels).
  - Instancing: `InstanceShadowSplits.ViewCull` and `TryGetViewCull` are public (`ViewCount`, `DrawLayer`,
    `ShadowLightId`, `RenderingCullingMask`, `GetView`, `GetPlanes`, `AddDrawnBatchLayer`, `DropAllViews`), so other
    BatchRendererGroups (Looga Terrain) can draw into the views of a view cull.

- Looga Shadows (stage C2 step 6b2, PagedResolve): the GPU caster scene culls more than 16 views.
  - `LoogaShadowCasterScene`: `MaximumViews` 64, `ViewsPerCull` 16. The views are culled in groups, each with its own
    cull camera (`GetCullCamera`, `TryGetCullingParameters(cull, ...)`, `CullCount`, `GetCull`); a view's batch layer
    is its index in its group (`GetBatchLayer` is now an instance method). `AddExternalDraws(cull, layers)`.
    Diagnostics `CullViewLimit`.
  - Feature: one cull and one Looga Instancing view cull per group; one overflow repair flag buffer per group.
    Diagnostics `SceneCullViewLimit`, `LastInstancingViewCulls`.
  - Kubera editor: check frames draw 17 views in 2 culls; parity and coverage as before. Each added cull costs about
    0.19 ms GPU, 0.46 ms CPU and 3.3 MB (Instancing culls again per cull).

- Looga Shadows and Looga Instancing (stage C2 step 6b1, PagedResolve): Instancing draws in the GPU caster scene's views.
  - Instancing: view culls (`InstanceShadowSplits.SetViewCull`, `InstanceShadowView`, `InstanceShadowViewFlags`,
    `SetViewCullSplits`, `GetViewCullBatchLayers`, `ClearViewCull`). A shadow renderer describes a camera cull whose
    views are shadow splits of a light. Instancing culls each view on the GPU with the rules of a light split (texel
    size, dynamic-only, persistent, wind-cached, camera-free), with the LOD parameters of that light's cull, and draws
    each view on its batch layer. A view admits the levels below `InstanceQualitySettings.ShadowSplits` (by its
    level). A light cull whose splits a view cull draws does no work. The culling shader takes 160 planes.
  - `LoogaShadowCasterScene`: `CullCamera`, `GetBatchLayer`, `AddExternalDraws` (renderer lists for draws of other
    groups).
  - Feature: `PagedInstancingViews` (default on): in paged frames, Instancing draws its static casters in the fill
    views and its other casters in one view per level, not in the main light's engine splits. A level whose view does
    not fit (16 views) and the owed rects keep the engine path. `LastInstancingViewCount`, `LastInstancingSplits`.
  - Diagnostics: `PageReferenceCapture` (copy of the page check's reference atlas, or with
    `PageReferenceCaptureStatics` its static casters), `LevelSplitViewCulling`.
  - `LoogaShadowCasterScene` view lists sort with `SortingCriteria.OptimizeStateChanges` (emission order cost about
    0.13 ms more GPU time for Instancing's level views).
  - A paged level's fill rects draw with the level's projection over the whole tile and a scissor to the rect, so
    their raster equals the level's draws (page check residual at rest 207 -> 61 px in Kubera).
  - Kubera editor review pose: same-frame parity exact inside the fill rects (L0) and at the wind floor (L1 to L3),
    page check 0 px; Mark Pages + Resolve + Render Clipmaps equal to the engine path (2.52 ms); about +0.3 ms CPU (the
    scene's cull runs every frame).
  - Overflow repair: Instancing's culling kernels flag each view cull view whose visible lists dropped instances
    (`SetViewCull` takes the flag buffer). The feature reads the flags back and publishes the dropped fill rects as
    changed static casters, so their pages refill one or more frames later (`InstancingRepairedViews`).

- Looga Shadows (stage C2 step 6a): level capacity 10 (no look change; quality settings still use at most 4 levels).
  - `LoogaShadowPageStatistics.LevelCount` 10; the feature, page table, marks and dirty pages size their per-level
    arrays from it. Shaders: `LOOGA_SHADOW_LEVEL_CAPACITY` (`LoogaShadowClipmapLevels.hlsl`, `LoogaShadowPages.hlsl`)
    sizes `_LoogaWorldToShadow`, `_LoogaClipmapRadii`, `_LoogaClipmapCenters`, `_LoogaPageOrigins` and
    `_LoogaPageFallback`. Unity keeps a global array's length from its first set: restart the editor after the update.
  - The page marking keeps 5 level slots per thread (other levels go into the group's marks at once) and clears and
    flushes only the frame's levels; `LoogaFindClipmap` is a loop. Editor review pose: Mark Pages + Resolve + Render
    Clipmaps 2.750 / 2.727 -> 2.729 / 2.729 ms.
  - The transparent receiver binding stays at URP's 4 cascades.

- Looga Shadows (stage C2 step 5, PagedResolve): one scratch draw target for the paged levels.
  - A frame with every level paged (no `PagedTransparentFallback`, no debug view, no GPU caster with a post pass)
    draws the levels in turn into one scratch target of one tile (2,048 x 2,048, 16 MB) instead of one 4,096 atlas
    (64 MB): per level the static casters and their page copies, then per level from the coarsest the other casters
    and their merge into dynamic pages. The draw target no longer grows with the level count. Other frames keep the
    atlas. New `PagedScratchTarget` (default on; off keeps the atlas for comparisons) and `LastScratchFrame`.
  - In such a frame `LoogaShadowCasterView.WorldToShadow` and `AtlasRect` give the scratch target's coordinates (the
    level's tile at the origin), and a last-level texel without a physical page has no blocker (no atlas tile to read).
  - `LoogaShadowPageTable`: per-level copies (`ExecuteLevelCopies`) and the merge in parts (`BeginMerges`,
    `MergeLevel`, `FinishMerges`, `BindPages`); `Execute` keeps the single merge of atlas frames.
  - The dynamic page merge uses 32 x 32 threads per page (editor review pose: one merge 0.122 -> 0.110 ms; four
    per-level merges 0.220 -> 0.127 ms). The scratch target is cleared with a target clear per level.
  - Kubera editor review pose: Mark Pages + Resolve + Render Clipmaps 2.632 -> 2.534 ms; same-frame page check 0 px.

- Looga Shadows (stage C2 step 2, PagedResolve): cheaper page marking (editor review pose 0.144 -> 0.123 ms).
  - The minimum mark set (`LoogaShadowPageStatistics.MinimumPages`) is marked only in frames with a page check; it
    is 0 otherwise.
  - Each marking thread covers 2 x 2 pixels and marks one page rectangle per level for them (up to 3 % more marked
    pages; the marks stay conservative, the unmarked page check stays at 0 pixels).
- Looga Shadows (stage C1 step 4, experimental PagedResolve): every level is paged and a camera's page pool has a budget.
  - PagedResolve pages every clipmap level; Cached Levels then has no effect. The `_LOOGA_SHADOW_PAGES_ALL_LEVELS`
    resolve variant is removed (it compiled the same reads as `_LOOGA_SHADOW_PAGES`).
  - New `PagePoolBudget` (MB, default 160) and `SceneViewPagePoolBudget` (MB, default 64). Under the budget the levels
    keep their pages from the coarsest, each with room for its dynamic pages; the first level that does not fit keeps
    the pages nearest the camera, and finer receivers read a coarser level (coarser shadows, no holes). The floor is
    two windows of last-level pages.
  - Dynamic page merge: a page without a free dynamic page now reads the next coarser level instead of losing its
    dynamic casters; only last-level pages still drop them (`LastDroppedPages`). Under pressure the last level merges
    in a first dispatch and the dynamic part keeps room for it; without pressure the merge stays one dispatch. New
    counters `LastFallbackPages`, `LastDeniedPages` and `LastBudgetPages`.
  - New page check `Holes`: a tap whose fallback chain finds no physical page on any level returns shadowed.

- Looga Shadows (stage C1 step 3j): the last static casters that the engine cached with its camera-dependent culling.
  - Static batch members (Play mode and players): with take-over, the scene draws the renderer's own submeshes of the
    combined mesh (`Renderer.subMeshStartIndex`, one per material; `localToWorldMatrix` is the space of that mesh).
  - Edit mode: the scene draws a copy of each resting static shadow caster that it can draw (not a LOD group member);
    the engine path and the saved state stay. The engine culls a subset of the same casters, so the cache holds them
    all. New `LoogaShadowRendererSource.CopyCount`.

- Looga Shadows / Looga Instancing (stage C1 step 3h, item 4): a cached level that still owes static casters draws
  them in its own split with the cache's rules, so the frame (and the page check reference) shows the casters that the
  cache will hold. New `InstanceShadowSplits.SetCameraFreeSplits` / `GetCameraFreeSplits`: the feature marks those
  level splits; static instance populations select there without the camera (as in the cache splits), and Looga
  Terrain's shadow group treats them as persistent splits (its patches do not follow the camera LOD there). Kubera
  (editor): page check after a long still 1,306 px (max change 1.0) -> 161 px (max 0.25).

- Looga Shadows (stage C1 step 3h): cached static shadows no longer depend on the camera. The shadow caster culling
  of the engine depends on the camera (it keeps casters whose shadows reach what the camera sees), so a level cache or
  static page filled through it could keep a stale shadow after the camera moved. Now:
  - `GeneratedShadowCasters` (Looga Instancing) lists the renderers it marks (`GetMarked`, `Marked`, `Unmarked`; the
    list survives script reloads in the editor).
  - The automatic caster tracking owns its `LoogaShadowCasterScene` in every mode. `LoogaShadowRendererSource.TrackGenerated`
    puts the marked generated renderers that are never saved (hidden generated rocks, caves, vines) on the scene, which
    culls in light space and picks LOD bands from the level window. One that the scene cannot draw (a material
    without DOTS instancing) loses its static mark while tracked, so the engine draws it each frame.
  - With take-over (Play mode and players), resting scene renderers also stay on the scene instead of the engine's
    static path. Edit mode keeps the static marks on scene renderers; static batch members keep the engine path.
  - `LoogaShadowCasterScene.MaximumViews` 8 -> 16 (four levels with four fill rects each). With 8, the views of the
    later fill rects were missing and their pages lost the scene's casters.
  Kubera (editor): stale texels of the coarsest cache after a 378 m move 50,930 -> 1,763; paged check jump 16,424 ->
  22 px, camera turn 1,856 -> 153 px, traversal p95 7,411 -> 270 px.
- Looga Instancing (stage C1 step 3g): cache splits (persistent splits that draw a population) select instances
  without the camera: no camera distance, thinning, fade or cross-fade, LODs from the texel size
  (`InCacheSplit` in `LoogaInstanceCulling.compute`, split rule w = -1; `BatchSelect` binds the split rules).

- Looga Shadows (stage C1 step 3f): owed engine-caster rects of a paged level are cleared before they draw and draw
  before the fill rects (a paged tile holds old content, not static casters, so the old order could copy stale
  casters into the static pages). The owed copies (keep the nearer depth) run in a second dispatch after the fill
  copies (replace), so they do not race on the same texel. Page check frames keep the old order.

- Looga Shadows (stage C1 step 3d'): the page pool is sized to need. The static part follows the allocated pages (one
  pool row of headroom); the dynamic part follows the read-back merge count (1.25 x + 16) and grows in the same frame
  when a paged level's tile holds static casters (owed engine casters, page check reference). Each part shrinks after
  it stayed two rows too large for 120 frames. The pool rows have a fixed width (`_LoogaPagePoolData.yz` = one over
  the pool width and height); a resize copies the kept static pages into the new pool (kernel `LoogaMovePages`).
  New `LastDynamicCapacity` and `LastDroppedPages` (merged pages without a free dynamic page). Kubera review view,
  Cached Levels 4 paged: 148 MB per camera (pool 84, atlas 64) instead of 216 MB.

- Looga Shadows (stage C1 step 3c): paged levels have no cache texture. Their fill rects and paid owed rects draw into
  the level's atlas tile, a copy pass ("Looga Shadows Page Copy", `LoogaShadowPageTable.ExecuteCopies`) copies exactly
  the drawn texels into the pages (owed engine casters keep the nearer depth), and the atlas pass then clears the
  paged tiles for the other casters. Page check frames keep a copy of the atlas as the reference's static casters.
  Kubera, Cached Levels 4 paged: 216 MB per camera (pool 152, atlas 64) instead of about 301 MB.

- Looga Shadows (stage C1 step 3b): the page table decides what the caches of paged levels draw. It allocates the
  pages while the levels are planned (`LoogaShadowPageTable.Allocate`), and each paged level draws only its fill rects
  (`GetFillRects`: new pages, pages under changed static casters, the window's scroll strips on allocated pages, all
  pages after a refill), up to 4 rects per level (`LoogaShadowCasterCache.MaximumExposedRects`). The transparent
  fallback writes the pages into the atlas (cache shader pass "Unwrap Pages") instead of the caches. The page check
  `PagesVersusClipmaps` now draws every allocated page into the caches as its reference while the pages copy only
  their normal fills, so stale page content shows. Still views: 0 pixels above 1/255.

- Looga Shadows (stage C1 step 2): receiver-driven page allocation for the experimental paged resolve. A window page
  gets a physical page only when the resolve can read it: the page marks of every frame are read back (a ring of six
  buffers per camera; the paged resolve now marks without `PageMarking`), extended by a margin that follows each
  level window's motion, plus the pages under the finer level's pages and the whole last level. A page stays 8 frames
  after it was last wanted. A tap on a page without a physical page reads the next coarser level (`_LoogaPageFallback`
  in `LoogaShadowPages.hlsl`, also for transparent receivers); aprons next to such a page repeat the page's edge. The
  page level key compares the held light depth and depth range instead of the shadow transform's depth row (that row
  changed by float rounding whenever a level window moved, so moving cameras copied whole levels every frame); a
  new light depth copies the pages again instead of freeing them. The pool grows with the
  pages and shrinks after 120 frames below 80 % (`LastPoolPages`, `LastPageMarksAge`). New check
  `LoogaShadowPageCheck.UnallocatedShadowed`. Kubera review view: 955 of 1,156 window pages; still views 0 pixels
  above 1/255 against the clipmaps, 0 taps on missing pages. Editor paged resolve +0.08 ms (+5.6 %) for the fallback
  test per tap.

- Looga Shadows (stage D1 step 1): the shadow page pool stores depth as R32 uint bits, so GPU casters can write pages
  with atomics. New contract `ILoogaShadowPageCaster.DrawShadowPages(CommandBuffer, LoogaShadowPageTarget)`: the pool,
  the page table and this frame's refilled static pages per level, called after the page copies and before the merge
  (sampler "Looga Shadows Page Casters"). The resolve's comparison taps gather the four pool texels and compare them in
  the shader (integer textures have no comparison filtering); transparent receivers read them with loads (no sampler).
  Same-frame pages vs clipmaps: 0 pixels above 1/255 (max 0.002, was 0.004). Editor paged resolve +0.03 ms (+2.2 %),
  accepted. The atlas comparison is strict (an equal depth is in shadow); the shader matches it.

- Virtual geometry: meshoptimizer 1.3 (MIT, "Third Party Notices.md") replaces the cluster simplifier (stage M). Cut
  density at 1 px (package benchmark, 2560 x 1440, 10,000 instances): RockLarge_01 10.99 / 6.01 / 4.21 triangles per
  covered pixel (down / low / close; was 11.75 / 6.45 / 4.52), whole path 0.48 ms (was 0.51); procedural rock 13.93 /
  8.99 / 7.70 (was 18.23 / 11.66 / 9.95), whole path 0.64 ms (was 0.73). The error metric holds positions and colors,
  not normals: the cut follows the largest geometric error that a group carries up, and normal weights 0.1 to 0.5 drew
  more triangles (stage M step 3 sweep) with no visible gain. The plugin `VirtualGeometry/Plugins/Windows/x86_64/meshoptimizer_looga.dll` (Windows x64
  editor and player) is a patched build (`meshoptimizer-looga.patch`): the option `meshopt_SimplifyLoogaStrictTopology`
  rejects collapses that break the link condition or join two locked border vertices with a new edge. Stock
  meshoptimizer folded a triangle pair onto itself (a flap) or reached across a concave group border in 1 of about 40
  to 90 groups, and a cut then drew that spot twice. The builder checks each result again (border edges unchanged, no
  repeated triangle, no edge of a neighbor group) and retries with more locks; a group that still fails does not
  simplify. Groups split their vertices by material, and material borders are protected.
  - Builds need Windows x64: `ClusterDagBuilder.IsSupported`, `ClusterDagBuilder.UnsupportedMessage`
    (PlatformNotSupportedException), an importer error and the support report line "builds data". Built data draws on
    every platform. A missing plugin is reported in the same way (it made a broken 2-level hierarchy before the check).
  - Removed: the edge-collapse code and the settings `ClusterDagSettings.NormalWeight`, `AttributeWeight` and
    `SliverQuality`. Builder version 4, importer version 4: `.vgmesh` assets rebuild.
  - Tests: `MatchesReferenceBuilder` stays; the managed reference calls the same plugin through a managed P/Invoke, so the
    test still compares the Burst weld, partitioner, locks and result checks. Build time unchanged (1 M triangles
    1.46 s, was 1.49 s).

- Virtual geometry: cluster hierarchies go up to one root, as Nanite (stage B step 10). Before, the clusters of a
  simplification group that did not simplify (shared borders locked) stayed roots, so every visible instance drew at
  least its whole root set however small it was on the screen (RockLarge_01: about 7 clusters, 370 triangles; the
  procedural benchmark rock: about 26 clusters, 1,450 triangles). They now go to the next level and join other groups.
  10,000 rocks at 4 px: 2.4-3 clusters per rock; procedural whole path -27 % at 1 px, -51 % at 2 px. `.vgmesh` assets
  rebuild (builder version 3, importer version 3). New test `ClosedMeshesBuildOneRoot`.

- Console cleanup (stage B step 9i): no package warnings or errors in the console.
  - Looga Shadows: no "No valid shadow casters" error in a view that has only GPU-driven casters (virtual geometry,
    caster views, caster scene). The feature makes and draws the engine shadow renderer lists only when the engine
    culling found casters of the main light.
  - Shaders: FXC (Direct3D 11, and Vulkan for kernels without `#pragma use_dxc`) warned "use of potentially
    uninitialized variable" (X4000) for functions with an early return. Each such function now has one return, with
    the same results: virtual geometry data helpers (`LoogaVgData.hlsl`), Looga Shadows levels and caster scene,
    Instancing culling, GTBN, bloom, bloom FFT and IBL precompute. An offline scan of all package kernels with the DXC
    and FXC of the editor (Vulkan and Direct3D defines) finds no warning.
  - Virtual geometry tests: the warnings and errors that a test causes on purpose no longer reach the console (new
    test helper `VgExpectedLog` in place of `LogAssert.Expect`, which passes the test but still shows the message).
  - Vulkan: the software raster runs (stage B step 9j). The 64-bit target was a raw buffer, and DXC makes invalid
    SPIR-V for `RWByteAddressBuffer.InterlockedMax64` ("AtomicUMax: expected Value to be of type Result Type"), so the
    kernel did not compile on Vulkan (one shader error) and all clusters took the hardware raster. The target (and the
    shared visibility buffer) is now a structured buffer of 64-bit values: `RWStructuredBuffer<uint64_t>` with
    `InterlockedMax` in the software raster and the atomic visibility raster, `StructuredBuffer<uint2>` in the readers
    (`VgMerge`, `VgDepthEmit`, `VgLoadVisibility`). Direct3D 12: images equal (15/15, 0 pixels), interleaved A/B whole
    path -0.03 % to +0.9 % (noise). Vulkan (RTX 5080): images within 0.0002 % of Direct3D 12 above 8/255, visibility
    buffer mode equal to the render texture mode, whole path 0.95 to 1.08 ms (hardware only 2.2 ms), tests pass (the
    Instancing tests are ignored: Instancing is Direct3D 12 only). The support report names Vulkan as verified.
  - Looga Instancing: a material whose shader has the masked virtual geometry passes (`VgVisibilityMasked`,
    `VgShadowCasterMasked`) can be an instance prototype again. The editor check for DOTS instancing variants now skips
    all virtual geometry passes (`InstancePrototype.IsVirtualGeometryPass`), not only `VgResolve`.
  - `.vgmesh` importer: a new file with no source mesh no longer logs a warning (each use of the create menu did, before
    the menu set the source). A source reference to a deleted mesh logs "The source mesh of the virtual geometry is
    missing."

- Virtual geometry: optional shared 64-bit visibility buffer (stage B step 9b, opt-in, off by default: the speed cost
  is kept out of the default path; one optimization round found no cheap cut).
  - New `VgCameraRenderer.UseVisibilityBuffer` (default false) and `UsesVisibilityBuffer`. With 64-bit atomics, the
    hardware visibility raster writes the 64-bit buffer of the software raster (new shader
    `Hidden/Looga/Virtual Geometry Atomic`: `VgVisibilityAtomic` with a pixel-shader UAV and `VgDepthEmit`), so the
    frame needs no R32G32 visibility render texture (28 MB at 2560 x 1440) and no merge color write. Images equal to
    the render texture path except exact depth ties (at most 0.0003 % of pixels). Measured cost on RockLarge_01: whole
    path +0.6 % to +4.7 % (hardware-bin fragments do 64-bit atomics).
  - All visibility readers (tile classification, `VgLoadResolvePixel`, debug view, depth copy) use the new
    `VgLoadVisibility` in `LoogaVgData.hlsl`: the buffer or the render texture by a uniform, one shader variant.
    `LoogaVgResolve.hlsl` no longer declares `_VgVisibilityTexture` itself.
  - New `ShaderLibrary/LoogaVgVisibility.hlsl` (the vertex function of the hardware visibility raster, shared by both
    shaders).
  - Fix: `VgView.BindForDraws` now always binds `_VgBinTiles` and `_VgMaterialBins` (a 1-element placeholder before
    the tile list or the material bins exist). Before, a view without them kept the global of an earlier renderer, which
    can be a released buffer. The draw shaders declare both, so the draw bound that stale buffer.

- Virtual geometry: platforms (stage B step 9h).
  - Direct3D 11 is not supported: it has no buffer that is raw and structured, and no raw draw-argument buffer
    ("IndirectArguments & Raw" is invalid there, so the compute passes could not write the draw counts and the draws
    read random counts). `VgScene.IsSupported` is false on Direct3D 11; the support report names the reason; virtual
    geometry does no GPU work, Looga Instancing draws the meshes and Looga Terrain keeps the generated rock on meshes.
  - Vulkan (editor `-force-vulkan`, RTX 5080): works with the hardware raster only (the 64-bit atomic software raster
    kernel is not supported there; step 9j makes it run, see the console cleanup entry). 15 benchmark images against Direct3D 12: at most 0.0005 % of pixels above 8/255.
    Whole path 2.2 to 2.3 ms on the procedural content (Direct3D 12 hardware only: 2.23 ms). Tests pass.
  - Fix: a change of the source mesh did not rebuild its `.vgmesh` (the importer declared an artifact dependency that
    Unity does not register for a source asset). The importer now declares a source asset dependency (version 2: all
    `.vgmesh` assets import again once).
  - Fix: `VgMeshAsset.Data` kept the decoded data of the bytes before a reimport (the asset now clears it after
    deserialization).
  - Tests: the Looga Instancing renderer tests are ignored on APIs other than Direct3D 12 (Instancing renders on
    Direct3D 12 only); the capture tests are ignored where virtual geometry does not run. `VgMeshImportTests` passes.

- Virtual geometry: public API, support report, documentation (stage B step 9g).
  - API review: the GPU buffers (`VgScene.MeshData`, `MeshTable`, `Instances`, `MaterialBins`), the record layout
    (`InstanceWords`, `MeshEntryWords`, `MaterialSetWords`, `NoBin`, `DeadMesh`, the instance flags, `GetRecord`,
    `GetMeshSlot`, `GetMeshOffset`, `MeshSlotCount`, `GetMaterialSet`, `GetMaterialBin`, `IsMaskedBin`) and the
    recording entry points (`VgCameraRenderer.RecordStandalone`, `RecordResolveStandalone`, `RecordDebugStandalone`,
    `RecordLastShadowViews`, `LastShadowTileSize`) are now internal. The package Editor assembly (benchmark) keeps
    access. Handles stay `int` (documented: valid until `Remove`; the number can be reused).
  - New `VgSupport` / `VgSupportReport`: graphics API, compute, scene and renderer shaders, software rasters (64-bit
    atomics), wave operations, asynchronous readback, raw + structured buffers, URP rendering mode, XR, the active
    path and what is missing. `LoogaVirtualGeometryFeature.Support` is made in `Create`, logged once when virtual
    geometry is off or slower, and shown in the new feature inspector (`LoogaVirtualGeometryFeatureEditor`). When
    virtual geometry cannot draw (for example a Forward renderer), the feature draws nothing and Looga Instancing
    draws the meshes of its virtual geometry prototypes.
  - New `VgShaderStripping` (build): without an active feature in any URP renderer of the build, the `VgResolve` and
    masked passes, the hidden virtual geometry shaders and the virtual geometry compute shaders are removed.
  - Documentation: new `Documentation~/virtual-geometry.md` (setup, content, code API, material contract, masked
    materials, memory and speed, limits, build, benchmark); README section. Doc comments for all public members.
  - Tests `VgSupportTests`; `VgMeshImportTests` (explicit: a source change rebuilds the `.vgmesh`; it creates assets,
    so run it in an editor without unsaved work).

- Virtual geometry: scale and robustness (stage B step 9f).
  - The mesh upload budget is per rendered frame: `VgScene.MeshUploadBytesPerFlush` is now `MeshUploadBytesPerFrame`
    (default 8 MB). The flushes of one frame (one per render context in the editor) share it; a frame always uploads
    at least one mesh; when the frame count stands still (edit mode) the budget starts again after 50 ms.
  - New optional `VgScene.MeshPoolBudgetBytes` (0 = none) and `MeshBytes`: `Add` refuses an instance whose new mesh does
    not fit, with an `InvalidOperationException` that names the budget, and changes nothing.
  - Fix: `VgCameraRenderer.Dispose` no longer throws `MissingReferenceException` when a script reload destroyed its
    placeholder render texture first.
  - Tests `MeshPoolBudgetRefusesANewMeshClearly`, `FlushesOfOneFrameShareTheUploadBudget`, `VgStressTests` (400 unique
    meshes over many frames with a 64 KB budget: GPU data equal, pool shrinks when empty; cluster lists capped at 64
    entries: fewer clusters drawn, one clear warning, no error).
  - Reload soak (Kubera World, lever on, 10 script reloads with about 450 MB of rock uploads each): no hang, no error,
    graphics driver memory flat.

- Virtual geometry: masked materials (stage B step 9e, D2), as Unreal masked materials with a programmable raster.
  - A material is masked when its shader has the passes `VgVisibilityMasked` and `VgShadowCasterMasked`, the material
    sets `_VgMasked` = 1 (when the shader has that property) and the visibility pass is not disabled
    (`VgScene.IsMasked`, `MaskedVisibilityPassName`, `MaskedShadowPassName`, `MaskedPropertyName`). The scene reads
    the state when the material gets its bin. The materials of one instance are all masked or all opaque (else
    `Add` / `SetMaterials` throw). New instance flag `VgScene.MaskedFlag`, `MaskedBinCount`, `IsMaskedBin`.
  - The selection puts the clusters of a masked instance into a masked list of the pass (camera: lists 8 and 9,
    shadow view: list 4; `_VgMaskedLists`), never into the software raster. The renderer draws the masked list once
    for each masked bin with the material's pass (`_VgMaskedBin`); triangles of other bins collapse. Shadow level
    views and cache rects draw the masked list with `VgShadowCasterMasked`.
  - The masked lists are allocated only while the scene has masked materials (`VgFrameBuffers.EnsureLists(...,
    masked)`); the largest list capacity then fits the pixel id with 10 lists. The shared visibility buffer
    (`UseVisibilityBuffer`) falls back to the render texture while masked materials exist.
  - Shader library: `VgLoadMaskedCorner`, `VgMaskedVertexInput`, `VgMaskedVisibilityOutput`, `_VgMaskedBin`
    (`LoogaVgVisibility.hlsl`); new `LoogaVgShadowCaster.hlsl` (`VgShadowCasterClip`, `VgLoadMaskedShadowCorner`;
    the VgShadowCaster pass of Hidden/Looga/Virtual Geometry now uses it, same result). Draw arguments: the merge
    draws moved after the masked lists (`VgView.ArgumentLists`).
  - New package material `Hidden/Looga/VG Benchmark Masked` (benchmark surface cut at world x below `_MaskX`).
  - Opaque path unchanged: interleaved A/B (2 rounds x 3 runs) whole path -0.6 % to +0.3 %; 15 gate images equal.
  - Tests `VgMaskedTests` (state, no mixing, raster clip: keep-all equals the opaque hardware image, cut-all draws
    nothing, half keeps a subset).

- Virtual geometry: per-instance custom data (stage B step 9d, D1).
  - New `VgInstance.CustomData` (a `Vector4`), `VgScene.SetCustomData` and `GetCustomData`. The instance record grows
    from 28 to 32 words (`VgScene.InstanceWords`; row 7 holds the custom data; 16 bytes more per instance slot).
  - Resolve contract: `VgResolveCustomData(VgResolvePixel)` in `LoogaVgResolve.hlsl` (`VgInstanceCustomData(slot)` in
    `LoogaVgData.hlsl`). `VgLoadInstance` does not read the new row, so the cull and the rasters do not load it.
  - A custom data change uploads the record and does not mark shadow pages. Looga Instancing instances pass it
    through `VgInstance` (default zero).
  - Interleaved benchmark (2 rounds x 3 runs): whole path -0.7 % to +0.6 % (noise); 15 gate images equal.
  - Test `CustomDataReachesTheGpuRecord`.

- Virtual geometry: shadow error limit in metres (stage B step 9d, default 0.25 m; 0 = off, the cut before).
  - New `VgCameraRenderer.ShadowErrorLimit` and the feature setting Shadow Error Limit: the largest world error of a
    shadow cluster. A view whose texels are larger than the limit / `ShadowErrorTexels` takes a finer cut
    (`GetShadowErrorTexels`, at least 0.05 texels), so far shadow levels keep the shape of thin parts. The cut does not
    depend on the camera; a change redraws the cached levels.
  - Measured (1,024 RockLarge_01, overview, level texels 0.09 / 0.27 / 0.81 / 2.44 m): image share > 8/255 against the
    mesh path 12.54 % (off), 11.39 % (0.5 m), 10.65 % (0.25 m), 9.05 % (0.1 m); 8.70 % with sun shadows off (camera
    cut). Level views per frame 0.382 / 0.452 / 0.550 / 1.192 ms; full redraw of the cached level 0.06 / 0.20 / 0.28 /
    0.56 ms; shadow lists 65,536 entries up to 0.25 m, 262,144 at 0.1 m (+18 MB).
  - Test `ShadowErrorLimitCutsOnlyCoarseLevels`.

- Virtual geometry: shadow cache check (stage B step 9d, no behavior change).
  - Documentation: `VgCameraRenderer.ShadowSoftwarePixels` needs no cache redraw. The cache rects always use the
    hardware raster, and only the level views without a cache (drawn again in each frame) use the software raster.
  - Checked: a change of a feature setting in the inspector (also Render Scene View and the active state) calls
    `Create`; the old renderer's `Dispose` sets `CastShadows` to false, which redraws the cached levels. The VG scene
    reports old and new instance bounds to the cached levels before the cameras plan their shadows.
  - Known limit: `ScriptableRendererFeature.SetActive` from a script does not call `Create`. The cached levels drawn
    while the feature was off do not hold the virtual geometry casters until a VG change redraws them.
  - Finding (Kubera World review rock): the virtual geometry shadows equal the LOD0 mesh shadows. A dark crack band
    that only the mesh path shows comes from the LOD1 mesh (interpolated vertex normals that face away from the sun),
    not from a missing shadow caster.

- Virtual geometry: vertex channels read as a mesh draw reads them (stage B step 9d).
  - Measured in Unity 6.3 (Direct3D 12) with a mesh draw: a missing UV channel reads the nearest lower UV channel that
    the mesh has (else 0), a channel with fewer components has w = 1, a missing color is white, a missing normal
    (0, 0, 1, 0). `VgResolveAttribute` now follows these rules (new shader functions `VgFindVertexInput` and
    `VgMissingVertexInput`; `VgDecodeCodes` sets w = 1 for fewer than four components). Before, a missing UV channel
    and missing components were 0. Example: a material that reads UV3 on a mesh with UV2 only got 0 on virtual geometry
    and UV2 on the mesh path.
  - `VgMeshDecoder.VertexInput` is the CPU reference; `TryGetAttribute` also gives w = 1 for fewer components.
  - Test `VertexInputsFollowTheMeshDrawRules` (GPU and CPU, two meshes without some channels).

- Virtual geometry: the Looga Instancing sink answers per camera (stage B step 9d).
  - `LoogaVirtualGeometryFeature` marks the camera of its current culling in `OnCameraPreCull` (URP calls it only for
    the renderers that have the feature, right before the culling where Looga Instancing asks the sink). Before, the
    sink said yes for every Game and Scene view camera, so a camera of a URP renderer without the feature drew neither
    the virtual geometry nor the meshes of the virtual geometry prototypes. Overlay cameras are not marked.
  - Test `FeatureDrawsOnlyTheCameraThatItCulls`; the test assembly references the URP runtime.

- Virtual geometry: faster cluster selection for the hardware-only raster (stage B step 9c).
  - `LoogaVgCull.compute` has a `VG_WAVE_APPEND` variant that `VgView` enables when the software raster is off
    (`SoftwarePixels` 0, `ForceHardwareRaster`, or a GPU without 64-bit atomics). With wave operations
    (`UNITY_DEVICE_SUPPORTS_WAVE_ANY`, no wave size assumed) a wave adds one atomic for each hardware bin that it uses,
    instead of one for each cluster. Main selection on the RTX 5080: -61 % procedural (0.162 to 0.063 ms), -34 %
    RockLarge_01 (0.083 to 0.055 ms); same cut and images. The software raster path keeps the old code (its clusters
    go to one list, and the GPU already joins those atomics; the wave variant measured 3 to 8 % slower there).
  - The selection tests and the append are in the functions `SelectCluster`, `DeferCluster`, `ClusterList` and
    `StoreCluster`, shared by both variants.

- Virtual geometry: the mesh pool gives memory back (stage B step 9b).
  - `VgScene` shrinks the mesh pool in a flush when the end of the last used range is at most a quarter of the pool:
    to that end and 1/64 more, at least the minimum (256 KB). An empty pool keeps only the minimum. Meshes keep their
    offsets, so no mesh moves. A free range between used ranges stays in the pool. Before, the pool kept its largest
    size: the Kubera rock lever off kept 448 MB of GPU memory with no mesh; now 0.3 MB.
  - Tests `MeshPoolShrinksWhenMeshesGo`, `RangeAllocatorShrinksToTheUsedEnd`.

- Virtual geometry: performance benchmark and image check in the package (stage B step 9a).
  - New window LoogaSoft > Graphics Pro > Virtual Geometry > Benchmark, and the editor API `VgBenchmark`,
    `VgBenchmarkSession`, `VgBenchmarkContent`, `VgBenchmarkCase`, `VgBenchmarkStore` (assembly
    `LoogaSoft.VirtualGeometry.Editor`). The benchmark uses its own `VgScene`, renderer and hidden cameras, so it does
    not change the open scene. The standard content is package-owned: a procedural rock (81,920 triangles, about 12 m
    wide) on a 100 x 100 grid, with the material `Hidden/Looga/VG Benchmark Resolve`. A caller can give its own mesh,
    matrices and materials.
  - Standard cases at 2560 x 1440: down, low and close views, the down view with occlusion, and the down view with the
    hardware raster only. Each case reports the GPU time of each stage (selection kernels, clears, hardware bins,
    software raster, merge, Hi-Z, post pass, whole path, resolve), the cut statistics and the memory. A stage time is
    the median of 9 runs of 40 recorded repeats in isolated command buffers. The spread of three results is about 2 %
    for the whole path and the rasters on an RTX 5080.
  - Interleaved A/B comparison of two renderer variants (`VgBenchmark.Compare`), with one untimed round first.
  - Results as JSON with the GPU, the graphics API and the package version. Baselines per graphics API and reference
    images in `UserSettings/LoogaVirtualGeometry/Benchmarks` (one machine, not for version control). The image check
    captures a debug view of each case and counts the pixels that differ by more than 8 and 32 of 255.
  - New `VgCameraRenderer.RecordDebugStandalone`: records a debug view outside URP (tools and image checks).
  - The warm-up waits for each statistics readback, so the cluster lists grow inside one call (no editor frame runs
    during a measurement).

- Looga Instancing: virtual geometry prototypes (stage B step 8d).
  - New component `InstanceVirtualGeometry` (on the root of a prototype prefab, with the `VgMeshAsset` of the LOD0
    mesh) and `InstancePrototype.WithVirtualGeometry(asset)` / `UsesVirtualGeometry`. All Instancing entry points that
    compile prefabs (`InstanceContainer`, `SceneInstanceProvider`, scatter) read it. If the setup does not match (more
    than one LOD0 renderer, a material slot count different from the submeshes, a material without a `VgResolve`
    pass, an asset of another mesh, a shadows-only renderer, an empty asset), the prototype keeps its meshes and the
    compiler reports a `VirtualGeometry` warning (also logged).
  - New `IInstanceVirtualGeometrySink` and `InstanceVirtualGeometryHost` (Attach, Detach, `Enabled` session switch,
    `Changed`). `InstanceRenderer` adds the visible instances of virtual geometry prototypes to the active sink and
    keeps them current (add, move, show, hide, remove, quality, `RenderingEnabled`, dispose, sink changes). It skips
    those populations only in the views that the sink draws: Game and Scene cameras, and the Looga Shadows views of
    the main light. Reflection probes, previews and other shadow renderers still draw the meshes. A refused instance
    (for example over the material bin limit) logs an error, and the population draws its meshes. GPU-resident
    renderers keep their meshes. New `InstanceRenderer.VirtualGeometryInstanceCount` and
    `DrawsThroughVirtualGeometry(prototype)`. `RenderingEnabled` is now a property with a setter.
  - `LoogaVirtualGeometryFeature` attaches the sink (`VgScene.Default`) while it can draw.
  - `VgInstance` moved to `LoogaSoft.VirtualGeometry.Runtime` (same namespace). `LoogaSoft.Instancing.Runtime` now
    references `LoogaSoft.VirtualGeometry.Runtime`, which has no dependencies.
  - `InstanceShaderInspection.TryValidate` ignores the `VgResolve` pass (the instance renderer never draws it), so
    `Kubera/Rock Face` style materials pass the DOTS instancing check.
  - Fixed: `VgResolveAttribute` gave 0 for a vertex channel that the mesh does not have. A mesh draw gets white for a
    missing color, so an imported mesh without vertex colors looked lighter on virtual geometry (34 % of pixels above
    8/255 on RockLarge_01 with `Kubera/Rock Face`, 0.65 % after the fix). A missing color is now white.
  - Fixed: the Assets/Create/LoogaSoft/Virtual Geometry Mesh menu made empty assets. It set the importer source but
    did not mark the importer dirty, so `SaveAndReimport` did not save it.
  - Tests `VgInstancingTests` (7): resolve pass contract, component part and identity, invalid setups with warnings,
    instance flow into a sink (late attach, move, hide, remove, switch, rendering state, detach, dispose), prototypes
    without virtual geometry, refused instances, `VgScene` sink records. Test shader `Hidden/Looga/VG Test Instance`.
- Virtual geometry: changes for the first large production scene (stage B step 8, the Kubera rock: 1,265 instances).
  - Fixed: `VgScene` read the released instance buffer when the instance buffer grew a second time
    (NullReferenceException; the new slots were not marked free and the uploads of that flush were lost). New test
    `InstanceBufferGrowsTwice`.
  - Fixed: the low-use period of the list capacities started at frame 0, so in a long session the first readback shrank
    the lists at once. It now starts when the capacities are made.
  - `VgScene` keeps the mesh data only until the upload (the entry keeps the hash, bounds and material count), so the
    caller can free its copy. New `SetMaterials(handle, materials)` (test `SetMaterialsMovesTheInstanceToAnotherBin`).
  - The mesh pool grows once per flush to the need of the flush plus 1/64 (a scene load copies the pool once and keeps
    little free space); a later growth is 1.5 times instead of 2 times.
  - `VgMeshSource.FromMesh(mesh, subMesh)` reads one sub-mesh as material slot 0.
  - List capacities shrink to twice the recent need, down to a new minimum instead of the initial capacity:
    `MinimumClusterCapacity` (16,384), `MinimumShadowClusterCapacity` (4,096), `MinimumShadowRasterBins` (512). The
    initial capacities stay the first sizes. A Kubera view needs about 2,800 entries in its largest list, against the
    262,144 of the initial capacity (16 MB of lists).
  - New `VgCameraRenderer.GpuMemoryReport()`: the GPU memory by part (shared frame buffers, views, shadows).
  - Mesh uploads spread over flushes: new `VgScene.MeshUploadBytesPerFlush` (default 8 MB, at least one mesh per
    flush) and `PendingMeshCount`. An instance record reaches the GPU in the flush that uploads its mesh, so no
    instance reads an empty mesh slot. Before, a scene load uploaded all meshes in one frame (441 MB for the Kubera
    rock) and the driver reported "Ran out of Graphics Ring Buffer space". A waiting instance whose handle was live on
    the GPU (a removed instance whose handle a new instance took before the flush) gets a dead record at once, as its
    old mesh range can already hold another mesh. Tests `MeshUploadsSpreadOverFlushesAndInstancesWaitForTheirMesh`,
    `ReusedHandleWaitingForItsMeshIsDeadOnTheGpu`.
- Virtual geometry: shadow software raster and shadow cache updates (stage B steps 7b and 7c).
  - New `Resources/LoogaVgShadowRaster.compute` (32-bit atomics only, so it also runs without 64-bit atomics): in the
    level views of Looga Shadows, small clusters (`ShadowSoftwarePixels`, default 64 texels, and
    `SoftwareTriangleArea`) take a compute raster into a sparse bin pool. The selection marks the 32 x 32 texel bins of
    each software cluster (`LoogaVgCull.compute` `MarkShadowBins`), one allocation and one clear per frame give each
    marked bin a 4 KB block, the raster writes the nearest biased depth (the rules of the hardware caster: bias, clamp,
    D3D depth bias, top-left rule), and the new `VgShadowMerge` pass copies the blocks into the atlas. Cache rects keep
    the hardware raster. The pool grows from a readback (initial 2,048 bins = 8 MB, `InitialShadowRasterBins`); a full
    pool drops software casters in the bins without a block for one frame. New renderer API: `ShadowSoftwarePixels`,
    `ShadowSoftwareRasterSupported`, `InitialShadowRasterBins`, `ShadowRasterBinCapacity`, `LastShadowRasterBins`;
    feature field `_shadowSoftwarePixels`. Measured in a 10,000-rock test: equal atlas coverage and depths within the
    float rounding of the hardware path; 9-15 % faster than the hardware casters at a 1-texel cut, about 35 % faster at
    a 0.25-texel cut.
  - `EdgeFixed` and `EdgeBias` moved to the new `ShaderLibrary/LoogaVgRasterCommon.hlsl` (shared by both rasters).
  - The renderer flushes its scene at `RenderPipelineManager.beginContextRendering`, so a moved instance updates the
    Looga Shadows caches in the same frame (before, Looga Shadows planned its caches before the flush: one frame late).
  - `CastShadows` and `ShadowErrorTexels` changes invalidate the shadow caches, so no stale casters stay cached.
- Virtual geometry: shadows through the Looga Shadows caster hook (stage B step 7a). New internal `VgShadowCaster`
  (`ILoogaShadowCaster`, owned by `VgCameraRenderer`): each Looga Shadows view that takes static casters (exposed cache
  rects and levels without their cache) selects the clusters of the shadow-casting instances with the texel cut (an
  error of at most `ShadowErrorTexels` texels of the view, independent of the camera, so the cached levels stay valid),
  the view's culling planes (up to 10) and no occlusion, into its own lists (`VgCapacity` growth, initial
  `InitialShadowClusterCapacity` 32,768). The draws use the new generic pass `VgShadowCaster` of Hidden/Looga/Virtual
  Geometry for all materials: URP shadow bias without a normal inset on faces turned away from the light, or with
  `VgInstance.ShadowBiasAlongLight` a bias along the light only (split hard-edge normals). New `CastShadows` (renderer
  and feature, default on in the feature), `ShadowErrorTexels`, `ShadowClusterListCapacity`, and the tool API
  `RecordLastShadowViews` / `LastShadowTileSize`. The selection kernel takes a plane count and skips instances that do not
  cast shadows in shadow views; a view without occlusion keeps a 1 x 1 Hi-Z. The list policy of step 6 moved to the
  internal class `VgCapacity` (tests updated).
- Virtual geometry: several cameras, overflow and the hardware raster fallback (stage B step 6).
  - Cameras: each camera keeps only its view state (Hi-Z history, statistics, bin data). All cameras of a
    `VgCameraRenderer` share one set of frame buffers (new internal `VgFrameBuffers`: cluster lists, deferred list,
    instance lists, software raster target, tile buffers), so memory does not grow with the camera count. A view
    that did not render for 300 frames releases its state. `LoogaVirtualGeometryFeature` skips overlay cameras (and,
    as before, preview and reflection cameras). New `ViewCount` and `GpuMemoryBytes`.
  - Overflow: the selection writes the uncapped largest list count and the deferred count (word 7 now holds the
    software cluster count). An asynchronous readback each camera frame grows the lists for the next frame (next power
    of two of the need plus a quarter); after 600 frames at or below a quarter of the capacity they shrink, never
    below the initial capacity. A frame that overflows only misses clusters. A material bin that does not fit the tile
    list draws one full-screen pass with the per-pixel bin test in that frame, and the tile list grows for the next
    frames (before, those tiles were not resolved). New settings `InitialClusterCapacity` (default 262,144, was a
    fixed 1,048,576), `MaximumClusterCapacity` (at most 4,194,303: the 25-bit visible entry of a pixel id; larger
    values silently broke the ids before), `TileListFactor`; read-only `ClusterListCapacity`,
    `DeferredListCapacity`. `MaximumVisibleClusters` is replaced (the feature field is renamed with
    `FormerlySerializedAs`). One warning when a frame needs more than the maximum. New
    `TryGetLastStatistics` (no GPU wait); `VgViewStatistics` gains `LargestList`, `ListCapacity`, `DeferredCapacity`.
    `GetBinTiles` now returns the tile count of each bin from the bin data.
  - Fallback: new `ForceHardwareRaster` (renderer and feature) draws all clusters with the hardware raster, as on a
    GPU without 64-bit buffer atomics (the views restart without the software raster shader). The software raster
    target is released when no view uses the software raster. A GPU without 64-bit buffer atomics logs one message.
  - Tests: `VgCapacityTests` (growth, shrink, pixel id limit, setting clamps).
- Virtual geometry: faster attribute decode and a standalone resolve (stage B step 5d). `VgFindAttribute` scans the
  field list without loads and sums 4 bit counts per load; `VgReadAttribute` reads a channel with one window load and
  takes the codes off its front with funnel shifts (no dynamic vector index); `VgDecodeCodes` decodes the components as
  a vector with one branch per channel. Same values (the decode test is unchanged). `VgCameraRenderer.RecordResolveStandalone`
  records the material resolve outside URP for tools and benchmarks.
- Virtual geometry: material binning (stage B step 5c). Tile classification `Resources/LoogaVgClassify.compute`
  (FXC): each 8 x 8 pixel tile gets the material bins of its pixels (bit masks in group-shared memory, per-triangle
  material slots), a prefix sum gives each bin its first tile and its indirect draw arguments, and a scatter writes the
  tile lists; each bin then draws one quad per tile (`DrawProceduralIndirect`), and the resolve skips pixels of other
  bins before any record load. `VgCameraRenderer.Binning` (`VgResolveBinning`: Automatic = full screen with one bin,
  tiles with more; FullScreen; Tiles), `GetBinTiles`, debug view `MaterialBin`. `VgScene.MaterialBins` (GPU table:
  32 words per material set, the bin of each material slot), `MaximumMaterialBins` 256 (`Add` rejects the next
  distinct material, before any state change). Shader library: `VgTriangleMaterialSlot`, `VgMaterialBin`,
  `VgInstanceMaterialSet`; `VgResolveVertex` takes the instance id. New tests `MaterialBinTableMatchesTheSets`,
  `MaterialBinLimitRejectsTheNextMaterial`.
- Virtual geometry: material resolve (stage B step 5b). `VgCameraRenderer` draws a resolve pass after the G-buffer
  pass: the `VgResolve` pass of the material writes each virtual geometry pixel into the G-buffer (full screen with one
  material; several materials follow with the tile classification), with the scene ambient probe as SH. Without a
  G-buffer (Forward paths) the renderer reports once that it needs Deferred or Deferred+. `VgScene` keeps material
  bins (one for each distinct material of the live instances, `MaterialBinCount`, `GetMaterialBin`) and rejects in
  `Add` a material whose shader has no `VgResolve` pass (`VgScene.ResolvePassName`). New test shader
  `Hidden/Looga/VG Test Resolve` and test `MaterialBinsFollowTheLiveMaterials`.
- Virtual geometry: resolve contract and GPU vertex attribute decoding (stage B step 5a). `LoogaVgData.hlsl` decodes the
  range-packed vertex attributes of a cluster (`VgFindAttribute`, `VgReadAttribute`; octahedral, half, unorm8, float
  and fixed encodings), the HLSL twin of `VgMeshDecoder.TryGetAttribute`. New `ShaderLibrary/LoogaVgResolve.hlsl`: the
  contract of a `VgResolve` material pass (render state, no discard after the pixel load, analytic derivatives only),
  `VgResolveVertex`, `VgLoadResolvePixel` (visible triangle, world position, perspective-correct barycentric weights and
  their pixel steps), `VgResolveAttribute` and `VgResolveNormalWS` (values with x and y steps), debug colors. New test
  `VgResolveDecodeTests`: the GPU decoding equals `VgMeshDecoder` for every vertex, channel and triangle of a mesh with
  all channels, all encodings and two material slots.
- Virtual geometry: visibility rendering (stage B step 4). Selection is faster than the spike reference; the raster
  is within 4 % of it with bit-packed positions; GPU memory stays below the LOD meshes it replaces. New `VgCameraRenderer` (per-camera views,
  settings `ErrorPixels`, `MaximumVisibleClusters`, `SoftwarePixels`, `SoftwareTriangleArea`, `Occlusion`, `DebugView`,
  `TryGetStatistics`, `RecordStandalone` for tools and benchmarks) and the renderer feature
  `LoogaVirtualGeometryFeature` (not added to a renderer asset). Before the G-buffer, a compute selection culls the
  instances and selects the clusters of the cut (own error at most the pixel limit, parent error above it); the clusters
  are sorted by parent error, so the selection stops at the first chunk that cannot be in the cut, and it reads each
  test's own record fields first. Hardware raster: one indirect draw per size bin into an R32G32 UInt visibility target
  (id and depth), then a copy into the camera depth. Software raster (64-bit buffer atomics, D3D coverage rules) for
  small clusters, then a merge; without 64-bit atomics all clusters take the hardware bins. Two-pass Hi-Z occlusion
  (main pass against the previous frame's pyramid, post pass against this frame's). Debug views: cluster, level,
  instance, triangle, raster path, occlusion pass. GPU decoding in `ShaderLibrary/LoogaVgData.hlsl` (positions and
  triangles from one load each). `VgMeshBuilder` sorts the clusters by parent error (`BuildVersion` 2, new
  `ClusterOrder`). `RecordStandalone` takes `VgStandaloneSteps` (flags: selection, target clears, hardware bins,
  software raster, merge, Hi-Z, post pass) instead of a raster flag, so tools can time each stage. New
  `VgViewStatistics.SoftwareClusters`. The software raster dispatch uses rows of equal width (`VgDispatchGrid`), so
  no dispatch row is mostly empty groups. `VgScene` starts each mesh range at a multiple of 32 words and uploads
  self-contained cluster records (absolute position, attribute and triangle starts; the grid step in the group word;
  the CPU `VgMeshData` is unchanged). The visible and deferred cluster lists hold a global cluster id, so the rasters
  and the post pass read no mesh table entry. `LoogaVgCull.compute` compiles with DXC where Unity supports it
  (Direct3D 12; Direct3D 11 keeps FXC): the main selection is about 10 % faster with the same code and the same cut.
  `VgStandaloneSteps.MainSelection` is now the union of `SelectionClear`, `InstanceCull`, `SelectPrepare`,
  `ClusterSelect` and `SelectionFinish`, so benchmarks can time each selection kernel; a selection-only
  `RecordStandalone` binds no render target. The `VgScene` buffers (`MeshData`, `MeshTable`, `Instances`) are raw and
  structured (16-byte rows) at the same time: the shaders read records as `StructuredBuffer<uint4>` rows (128-bit
  loads) and only the bit streams through `ByteAddressBuffer`; each mesh stream starts at a 16-byte row with zero
  padding. The main selection is about 25 % faster (GPU Trace: no more memory-instruction throttle). The software
  raster reads the row width of its dispatch from the dispatch arguments (`VgDispatchEntry(group, rowWidth)`)
  instead of two integer divisions in each thread (about 9 % of its GPU time).
- Virtual geometry: GPU scene (stage B step 3). New assembly `LoogaSoft.VirtualGeometry.Rendering` (references
  Shadows and Instancing). `VgScene` (or the shared `VgScene.Default`) keeps instances of `VgMeshData`:
  `Add(VgInstance)`, `SetTransform`, `Remove`, `Flush`. Mesh data lives in one resident pool (`MeshData`, raw words:
  clusters and streams per mesh, first-fit ranges that join when freed, growth by copy on the GPU); equal data (same
  source hash) is resident once with a reference count, and leaves the pool with its last instance. `MeshTable` holds
  the stream starts, format values, bounds and vertex fields of each mesh; `Instances` holds 28-word records
  (object-to-world and world-to-object rows, mesh slot, material set, flags, rendering layer mask). `Flush` uploads
  only new meshes and changed records (a compute scatter) and does no work when nothing changed. Each change of a
  shadow-casting instance reports its old and new world bounds to `ChangeSink`; the default invalidates the Looga
  Shadows caster scene log (dirty pages) and the level caches. New tests: `VgSceneTests`.
- Virtual geometry: baked mesh data in the compact GPU format (stage B step 2). `VgMeshBuilder.Build(VgMeshSource,
  VgMeshSettings)` makes `VgMeshData`: the cluster hierarchy with 128-byte `VgCluster` records and bit-packed
  streams. Positions use one grid for the mesh (default step 1/2048, power of two), so shared vertices stay equal and
  cuts do not crack. Each cluster stores its positions, attribute codes and triangles with only the bits of its own
  ranges (no loss against the encodings, a channel that is constant in a cluster uses no bits). Attributes: octahedral
  normal (`NormalBits` 8 to 16, default 16), normal w, color, UV 0 to 3 as Half (round to nearest even), Unorm8,
  Float or Fixed (power-of-two step). Up to 32 material slots per mesh; the builder keeps the material of each
  triangle through the simplification (`ClusterDag.TriangleMaterials`, new `ClusterDagBuilder.Build` overload).
  `VgMeshSource.FromMesh` reads all triangle sub-meshes and 4-component normals. `VgMeshDecoder` is the CPU reference
  of the decoding. `VgMeshSerializer` writes and reads a versioned byte format (also for generator cache files).
  `VgMeshAsset` holds the bytes. New editor assembly `LoogaSoft.VirtualGeometry.Editor`: `VgMeshImporter` imports
  `.vgmesh` files (source mesh and settings in the import settings, rebuilt when the source mesh changes) and the
  menu Assets > Create > LoogaSoft > Virtual Geometry Mesh. New tests: `VgMeshTests`.
- Virtual geometry: the cluster builder runs as Burst jobs (stage B step 1). `ClusterDagBuilder.Build` keeps its API
  and gives the same hierarchy as the managed builder on real meshes (RockLarge_01: 0.06 s, was 4.8 s; a generated
  89k-triangle boulder: 0.12 s, was 8.6 s; a 1 M-triangle grid: 1.3 s). The groups of one level simplify in parallel
  and write to their own slots, so a build gives the same bytes on each run. New `Cluster.Box`: the tight
  object-space box of the cluster triangles, for occlusion tests. `ClusterDagBuilder.Build` now checks the index
  range and the normal and attribute lengths. The assembly `LoogaSoft.VirtualGeometry.Runtime` references Burst,
  Collections and Mathematics. The managed builder moved to the tests (`ReferenceClusterDagBuilder`) as the parity
  reference. New tests: noisy rock, separate pieces, determinism, cluster boxes, parity with the reference, build time.
- Looga Instancing + Looga Shadows: per-object shadow motion for wind casters. New `InstanceShadowMotion` and
  `InstanceQualitySettings.ShadowMotion` / `ShadowFreezeDistance` (defaults keep today's rule): Automatic (shader
  motion follows the shadow renderer's wind distance), Animated (never cached), FreezeBeyond (cached only in levels
  whose receivers are all farther than the freeze distance) and Static (cached in all levels with frozen motion).
  The Looga Shadows renderer feature has a new setting Wind Caster Cache Distance (Performance section, property
  `WindCasterCacheDistance`, default 60 m, was a constant) and publishes per split the largest receiver distance that
  the split is safe for (new `InstanceShadowSplits.SetTexelSizes` overload). The level caches are keyed by
  `InstanceShadowSplits.GetWindCacheClass` (the freeze distances in use that a level is safe for), so they redraw only
  when a freeze distance is crossed. Plain renderers: new `ShadowMotionOverride` component (Automatic, Animated,
  Static; FreezeBeyond acts as Automatic, because the engine caches a static caster in every cached level), used by
  the caster tracking and by `GeneratedShadowCasters.Mark`. The caster audit counts animated prototypes and lists
  Animated plain renderers as Animated. New tests `InstanceShadowMotionTests`. Kubera (Edit mode, Cached Levels 4,
  113 wind prototypes): Automatic 144 dynamic pages (unchanged), Static 19, Animated 178, FreezeBeyond 120 m 178;
  one prototype changes only its own pages.
- Looga Shadows: automatic caster tracking in Edit mode. The tracking now also runs in the Scene and Game views in
  Edit mode, without take-over: resting scene MeshRenderers are marked as static shadow casters (staticShadowCaster),
  and moving renderers stay engine-dynamic until they rest. Edit mode has no caster scene. New editor guards
  (`LoogaShadowCasterTrackingEditorGuards`, Shadows editor assembly) keep the marks out of saved files: they remove
  the marks before scene saves and asset saves (`OnWillSaveAssets`, also prefab saves) and set them again after,
  stop the tracking before script reloads, the Play mode start, player builds and the editor quit, track new and
  changed renderers (`ObjectChangeEvents`, `sceneOpened`), clear the mark that a duplicate or paste of a plain
  renderer copies, and remove the `m_StaticShadowCaster` override that an inspector edit of a marked prefab instance
  records. Edit mode tracking runs only while `LoogaShadowCasterTracking.EditModeSaveGuards` is true (set by the guards)
  and never while a player builds. Only renders with a Game or Scene view camera count for the request; renders
  without a camera no longer stop the tracking. Renderers in preview scenes (Prefab Mode) are not tracked, in any
  mode. New source API: `takeOver = false` means marks only (the scene can be null), `SuspendStaticMarks`,
  `ResumeStaticMarks`, `StaticMarksSuspended`, `IsStaticMarked`, `GetStaticMarked`, `ClearCopiedMark`; tracking API
  `SuspendStaticMarks`, `ResumeStaticMarks`, `EditModeSaveGuards`. The state poll sets a mark again when other code
  removed it (an Undo, a prefab merge). The caster audit lists `UntrackedEditMode` only while no tracking runs. Kubera
  (Edit mode): 436 tracked, 401 marked, audit 0 offenders and 0 untracked; dynamic pages 153 -> 144 with Cached Levels
  4; source update 0.17 ms per editor frame. A test scene saved with the tracking off and on gives the same file.
- Looga Shadows, `LoogaShadowRendererSource`: entries of destroyed renderers now leave the source (the poll and each
  scan rebuild remove them). They stayed before, so deleted or rebuilt objects added poll work for ever (Kubera open
  in Edit mode: 1,671 entries for 436 renderers). The poll cursor no longer goes back to the start after an untrack,
  so a poll that releases renderers in each frame reaches all of them (200 probes, half hidden by another system:
  all 100 released after 6 updates, was 80 after 20).

- Looga Shadows: caster audit (menu LoogaSoft > Graphics Pro > Shadows > Caster Audit; API
  `LoogaShadowCasterAudit.Run(allowedOffenders)` in the Shadows editor assembly). Lists every shadow caster of the
  open scenes, hidden and generated objects included, by class: drawn elsewhere (Looga Instancing sources), static,
  static by the automatic tracking, moving, wind, animated, untracked in Edit mode, and no reason. Casters drawn each
  frame without a reason, Looga Instancing prototypes without a static class, and Unity terrains with heightmap
  shadows are offenders; the audit fails above the allowed count and names them. New queries
  `LoogaShadowRendererSource.IsTracked` / `IsMoving` and `InstanceOcclusion.Renderers`; the Shadows editor assembly
  references Looga Instancing. Kubera: Edit mode and Play mode pass with 0 offenders; one unmarked generated rock chunk
  fails it with its path.
- Looga Instancing: new `GeneratedShadowCasters` (static class) for generated objects that do not move.
  `Mark(renderer)` sets `staticShadowCaster` when the renderer casts shadows and no material moves vertices
  (`InstanceShaderInspection.CanDeform`); `Publish(bounds)` and `PublishRenderers(root)` publish the changed bounds
  (`InstanceShadowSplits.NotifyStaticCastersChanged`). Generators call them when they build, load, change materials
  and release, because hidden objects give no editor change event.
- Looga Shadows, `LoogaShadowRendererSource`: renderers at rest stay on the engine path as static shadow casters (the
  source sets `staticShadowCaster`, publishes their bounds and restores the value on release), as Looga Instancing
  does with resting populations. A single move publishes the old and new bounds and keeps the renderer static. A
  renderer that moves in `DynamicMoveRun` (3) scans in a row, each within `MoveGapSeconds` (0.5 s), is moving: the
  caster scene takes it over (or the engine draws it dynamic when the scene cannot) until it rests `RestSeconds`
  (2 s). Renderers with shaders that move vertices are never marked static; renderers without a mesh are left alone
  (they no longer count as changed in each poll). In steady state the caster scene is empty, so it plans and culls
  nothing. Kubera (editor, Play mode, Cached Levels 1): 436 tracked, 401 marked static, 0 in the scene; source 0.080,
  plan 0.006 ms, no scene cull (was 0.107 ms); dynamic pages unchanged (147).
- Looga Shadows, `LoogaShadowRendererSource`: static batch members (which cannot move) are no longer in the
  transform scan, and the state poll checks a thirty-second of them in each frame (at least 4). The poll checks an
  eighth of the movable renderers (at least 16, was 64). Up to 256 movable renderers, the scan runs on the main thread
  (a job's schedule and wait cost more). New CPU markers "Looga Shadows Caster Source Scan" and "... Poll". Kubera
  (editor, Play mode, 436 tracked, 377 static batch members): source update 0.118 -> 0.082 ms per frame.
- Looga Shadows: automatic caster tracking, on by default (Looga Shadows renderer feature, Performance section:
  Automatic Caster Tracking, Caster Cull Layer; property `AutomaticCasterTracking`). In Play mode and players the
  feature owns a GPU caster scene and a MeshRenderer source (new static class `LoogaShadowCasterTracking`), as the
  experimental `LoogaShadowCasterSceneHost` did, so the shadows of plain MeshRenderers stay in the cached levels until
  they change, with no Static flags and no scene component. The feature asks for the tracking in each frame that it
  renders; it starts on the next frame (once per frame, before the cameras cull) and stops 30 frames after the last
  request, on `Release`, on the Play mode exit and at quit. It starts only while no other caster scene is registered;
  a `LoogaShadowCasterSceneHost` now releases the tracking and replaces it. Edit mode is not tracked yet. Kubera
  (editor, Play mode): 436 tracked, 21 in the scene, 377 static batch members marked static; markers Source 0.125,
  Plan 0.018, Cull 0.106 ms per frame, as the host; dynamic pages in the still review view 153 -> 147.
- Looga Shadows, virtual shadow pages: `LoogaLoadPagedDepth` and `LoogaSamplePagedComparison`
  (`LoogaShadowPages.hlsl`) and `LoogaTransparentShadowFiltered` (`LoogaTransparentShadowPages.hlsl`) have one exit.
  FXC reported their early returns as "use of potentially uninitialized variable" in the resolve variant without
  pages on all levels, and in Looga Water and Looga Water Mist with `_LOOGA_TRANSPARENT_SHADOW_PAGES`. Same result;
  the D3D11 compiles of these variants now give no message.
- Looga Shadows, virtual shadow pages: the CPU page table keeps resident pages in the slots of each level's toroidal
  table instead of a dictionary with an LRU list, and works only on pages that enter or leave a level window. Pages
  that leave stay in the pool as spares (oldest evicted first). Same table and copies; `Prepare` went from 0.26 to
  0.02 ms per frame in Kubera (editor). New CPU markers "Looga Shadows Page Table Prepare" and
  "Looga Shadows Page Table Commands".
- Looga Shadows, virtual shadow pages: a page table entry now holds the pool texel of its physical page (15 bits per
  axis and a flag bit) instead of the physical page + 1 (`LoogaEncodePageEntry` and `LoogaPageEntryOrigin` in
  `LoogaShadowPages.hlsl`). The page reads no longer compute the page's row and column per tap. Same result; the paged
  resolve in Kubera (2560 x 1440) went from 0.82 to 0.79 ms.
- Looga Shadows, virtual shadow pages: new resolve variant `_LOOGA_SHADOW_PAGES_ALL_LEVELS` for frames in which every
  clipmap level has pages. Its page reads skip the per-tap test for a level without pages (`LOOGA_PAGES_ON_ALL_LEVELS`
  in `LoogaShadowPages.hlsl`). Same result; the paged resolve in Kubera (2560 x 1440, Cached Levels 4) went from
  0.87 to 0.81 ms. Frames with levels without pages keep `_LOOGA_SHADOW_PAGES`.
- Looga Shadows, virtual shadow pages: transparent receivers can read the pages, so the transparent fallback (the
  unwrap of the paged caches into the atlas, 0.13 ms in Kubera at 2560 x 1440) can be off.
  - New `Shadows/Runtime/Shaders/LoogaTransparentShadowPages.hlsl`: `LoogaTransparentMainLightShadow(positionWS)` and
    an overload with the shadow mask. They give the same value as URP's main light shadow on the unwrapped atlas (same
    cascade, filter taps, weights, strength, fade and baked shadow), with each comparison tap read through the page
    table. The include adds no sampler: it uses URP's `sampler_LinearClampCompare` and `_MainLightShadowmapTexture`.
  - With `PagedTransparentFallback` off and paged levels in the frame, the transparent bind pass enables the global
    keyword `_LOOGA_TRANSPARENT_SHADOW_PAGES`. Each camera starts with it off. Transparent shaders that do not include
    the file still miss the paged static casters without the fallback, so the default stays on.
  - `LoogaShadowPages.hlsl`: an includer can name the pool's comparison sampler (`LOOGA_PAGE_POOL_SAMPLER`) and the
    atlas comparison of levels without pages (`LOOGA_PAGE_ATLAS_COMPARISON`).
- Looga Shadows, virtual shadow pages: cheaper paged resolve (Kubera editor, 2560 x 1440: resolve 1.25 -> 0.88 ms;
  the clipmap resolve is 0.61 ms). The paged result now matches the clipmap resolve more closely (same-frame check:
  0 pixels above 1/255, before 3).
  - Each pool page has a one-texel apron (pool stride 129). A new kernel `LoogaFillPageAprons` copies the first column
    and row of the next pages into it after the merge, so every bilinear comparison tap is one hardware sample. The
    four-load emulation at page borders is gone.
  - The page lookup takes the level from the resolve (no tile search, integer division or clamps per tap), and the
    pool row and column use float math.
  - GPU samplers "Looga Shadows Page Copy", "Looga Shadows Page Merge" and "Looga Shadows Page Aprons" inside the
    resolve pass.
- Looga Shadows, experimental (GPU caster scene, roadmap stage A; used only when a scene is registered):
  `LoogaShadowCasterScene` keeps shadow caster instances (mesh, submesh, material, transform, bounds, LOD band) in
  GPU buffers and draws each batch with the material's own ShadowCaster pass from a GPU-culled visible list.
  - Draws go through the scene's own BatchRendererGroup. The group answers only the scene's cull: a hidden camera
    culled with a culling mask of one empty layer (`CullLayer`, default 31). Renderers and other groups do not draw
    in this cull. Each view slot uses its own batch layers (0 to 7 for one-sided casters, 8 to 15 for two-sided
    casters), so each view draws its own renderer lists (`GetRendererListParams`) into any target with its own view
    and projection. The engine binds its own DOTS
    instance data for DOTS-instanced draws outside a BatchRendererGroup, so a direct indirect draw cannot do this.
  - The engine drops BatchRendererGroup draw ranges whose layer is not in the cull's culling mask. The scene uses
    `CullLayer` for its mask and its draw ranges, so that layer must hold no renderers.
  - Uploads: changed instances go to the GPU through a Burst-written locked buffer and a scatter kernel, up to
    `MaximumUploadsPerFrame` (default 16,384, 160 bytes each). A capacity change copies the GPU data into the new
    buffers on the GPU.
  - Change log: each upload logs the old bounds on the GPU and the new bounds, so a page becomes dirty when its data
    reaches the GPU. `Invalidate(Bounds)` marks pages for changes that are not instance transforms.
  - `LoogaShadowDirtyPages` tracks the dirty pages of one camera's clipmap levels in global page coordinates (as the
    page table): pages under changes (Burst job), pages that enter the level window and all pages after a level key
    change.
  - Per-view culling on the GPU: culling planes, LOD band, and the dirty pages of the view. `PlanDraws` skips views
    without dirty pages. It also skips a batch in a view when no 64 m grid cell with instances of the batch touches a
    dirty page of the view (Burst job).
  - The Shadows runtime assembly now references Burst, Collections and Mathematics, and allows unsafe code.
  - `LoogaShadowCasters.Scene` registers a scene with Looga Shadows. The scene draws its casters into the exposed
    rects of the level caches (so they stay cached until they change) and into the levels without their cache each
    frame. Scene changes publish static caster regions, so the caches redraw only the texels under them. The scene's
    cull runs after the main light cull. Profiler markers: "Looga Shadows Caster Scene Plan", "... Cull",
    "... Commands" (the group's draw commands), "... Draw" and "... Source" (the host's source update). Without a registered
    scene, rendering does not change. The scene's casters must not also cast through the engine for the main light.
  - Culling parity with the engine shadow pass: instances carry `TwoSided`, `Layer` and `RenderingLayerMask` (part of
    the batch). `BeginViews(cameraCullingMask, shadowRenderingLayers)` drops batches whose layer the camera does not
    cull or whose rendering layers miss the light's shadow layers (when URP rendering layers are on). Two-sided
    casters draw in their own renderer list with face culling off, as `ShadowCastingMode.TwoSided`. The camera's
    culling mask and the light's shadow layers are part of each level cache key, so a change redraws the caches.
  - `LoogaShadowRendererSource` feeds MeshRenderers into a scene: a Burst transform scan finds moved renderers, and a
    time-sliced poll (an eighth of the renderers per frame) finds enabled, active, shadow mode, layer, rendering layer,
    mesh and material changes. Tracked renderers stop casting through the engine: shadow casting mode Off, or
    `forceRenderingOff` for Shadows Only renderers (mode Off would show them in the camera). Untrack and Dispose
    restore only what the source changed. `TrackScenes(includeInactive)` can also track renderers on inactive objects
    (each tracked renderer adds to the poll). Static batch members (players and Play mode) are not taken over: the
    source marks them as static shadow casters (`staticShadowCaster`, restored on Untrack and Dispose) and publishes
    their bounds on each state change, so the level caches keep them through the engine path and levels without a
    cache draw them from their static batch. Drawn through the scene, the 377 Kubera members gave about 360 scene
    draws per frame in the uncached levels. `StaticCount` reports them. Renderers with a shader with motion (wind)
    keep the engine path. A tracked
    renderer that gets forceRenderingOff from another system (Looga Instancing sources, also after `TrackScenes`)
    is untracked.
  - `LoogaShadowCasterSceneHost` (component "Looga Shadow Caster Scene") owns a scene in Play mode and players,
    registers it and tracks the shadow-casting MeshRenderers of the loaded scenes. It does nothing in Edit mode.
  - `LoogaShadowCasterScene.InvalidateMaterial` redraws the shadows of a material's instances. In the editor, material
    edits call it.
- Looga Shadows: caster passes set `unity_MatrixInvV` to the light view, and the camera's value comes back after the
  casters. `SetViewProjectionMatrices` does not set it, so view-facing shaders (SpeedTree leaf facing) faced the main
  camera in the shadow map, and cached levels kept that facing. Leaf cards now face the light: their shadows do not
  change with the camera rotation.
- Looga Shadows: wind rule for cached levels. A cached level keeps static casters with shader motion (wind) only
  when the finer level's usable square holds a 60 m circle around the camera, so no receiver nearer than 60 m reads
  the frozen wind. Elsewhere such casters draw every frame. The decision is part of the level's cache key: a change
  redraws that level. The feature publishes it with `InstanceShadowSplits.SetTexelSizes(..., windCachedSplits)`.
  While a cache still owes engine casters (more rects than strip splits), its level also draws the wind casters each
  frame for those frames.
- Looga Instancing: `InstanceRenderer.AutomaticStaticShadowCasters` (default on). When `StaticShadowCaster` is off, a
  prototype draws as a static shadow caster while it rests, so shadow renderers that cache static casters (Looga
  Shadows cached levels) keep it in their caches. A prototype whose instances change on 3 frames in a row (each
  within 0.5 s of the last change) draws as a dynamic caster until it rests for 2 s. A change of class publishes the
  prototype's bounds. Set the property to false for the earlier behaviour.
  - Static prototypes with shader motion (wind), also of `StaticShadowCaster` renderers, stay cached only in the splits
    that the shadow renderer marks in `windCachedSplits`, and draw every frame in the others. Before, such casters
    stayed frozen in every cached level. Shader motion: `InstanceShaderInspection.CanDeform(Material)` (a Looga
    deformation or displacement tag, or a shader property whose name contains "wind") or a material profile with
    bounds padding. `IsStaticShadowCaster(prototype)` and `PrototypeDeforms(prototype)` report the class.
  - For a shadow renderer that publishes its splits, only the commands of the cache strips are static casters; the
    level commands are dynamic. Dynamic prototypes skip the cache strips.
  - Static caster changes without instance bounds now publish bounds too: GPU range allocation, release and writes
    publish the range bounds, and layout, quality, rendering and disposal changes publish the bounds of the drawn
    instances. Before, they redrew all cached shadows (in Kubera, one stamp edit gave 25 full redraws through the
    barrier rebuilds; now 0).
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
- Fixed: virtual geometry dropped clusters for some frames after a start, a script reload, or a camera move into a denser area ("the
  camera lists grew after a frame dropped clusters"). The hierarchy lists of a camera start larger (9 MB for each view), also
  the software raster list of each pass, the camera lists grow when they are 80 % full, and the editor keeps their sizes over a script reload.
- Fixed: after an import of a material shader in the editor, the compute shading of virtual geometry logged "Local keyword ... comes from
  a different shader" in each frame until the next script reload.
- Fixed: compiler warnings in a player build for fields that only the editor reads. `LoogaGi.ShowLight` is marked as a developer
  setting.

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
