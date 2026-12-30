# Looga Graphics Pro

Looga Graphics Pro unifies Looga Lighting, runtime virtual texturing, custom light attenuation, GTAO, bent normals, virtual shadows, and BRG instanced mesh rendering (Instancing, see `Documentation~/instancing.md`) for Unity 6 URP Deferred+.

## Setup

Open **Window > LoogaSoft > Setup** and select **Set Up All**. The window checks the project, the renderer and the open scene, and adds what
is missing. It opens by itself in a new project. See [Setup](Documentation~/setup.md).

- Unity 6.3 with URP 17.3 or later, Direct3D 12, Deferred+ and the Linear color space. Global illumination, ray-traced reflections and
  Light Swarm need Unity 6.7.
- Add **Looga Impasto** after Looga GTAO for a hand-painted look on every opaque material.
- Add **Looga Runtime Virtual Texture** when shaders need a camera-centered world-space surface cache.
- URP shadow masks, mixed lighting, light cookies, light layers, screen-space AO, reflection probes, and deferred decals are consumed by Looga's lighting pass.

Each system remains independently configurable. Looga GTAO can generate ambient occlusion only, or ambient occlusion plus bent normals. Bent normals are enabled by default to preserve the package's original GTBN behavior.

## Runtime Virtual Texturing

Looga Runtime Virtual Texturing renders four packed, camera-centered clipmaps. The cache stores albedo, world normal, height, smoothness, metallic, coverage, and a custom mask. Receiver shaders use the provided HLSL sampling contract. See [Runtime Virtual Texturing](Documentation~/runtime-virtual-texturing.md) for setup and current limits.

## Foliage And Wind

The **LoogaSoft/Foliage**, **LoogaSoft/Bark** and **LoogaSoft/Grass** shaders, and the **Looga/Terrain/Vegetation Lit**
fallback shader, share one wind model in `Shaders/Foliage/VegetationDeformation.hlsl`.

- Add one **Vegetation Wind Field** to the scene. It sets the world wind direction, strength, gusts, travelling gust
  fronts, lean and local direction volumes. Without a field, materials bend along their local wind direction.
- Each material sets the bend: trunk amplitude, speed, height and base, branch and leaf terms, and optional vertex
  RGB stiffness masks.
- Add **Vegetation Interactor** to characters or other objects that push vegetation. At most 16 interactors are active.
  The material Interaction value sets the maximum push in meters.
- Every shader computes the previous frame from the same inputs, so motion vectors stay correct.

### Covering Layers

A **Vegetation Covering Field** adds up to two world covering layers, such as moss, snow, dust or ash. The foliage
shaders and the SeedMesh adapters read them through `Shaders/Foliage/VegetationCovering.hlsl`.

- Each layer has a texture set (color, normal, mask with G occlusion and A smoothness, height), a tint and an amount.
  It covers surfaces that face its direction within an angle range, inside a world height band. World noise and the
  height map break it into patches. Covered parts let less light through the leaves.
- A region mask texture (four channels over a world XZ rectangle) decides where each layer grows. Each layer weights
  the four channels and adds a base weight. Negative weights remove the covering.
- A material turns **Covering** on and sets a strength and a tint for each layer, an edge sharpness and a texture
  scale. A tint with alpha 1 recolors the layer instead of multiplying it, for example to give moss the hue of a
  biome. Materials without Covering compile without it.
- One field can be active. Without a field, covered materials show their own surface.

## Impasto

Looga Impasto paints thick brush strokes into the G-buffer after it is written, so every opaque deferred
material looks hand-painted without texture or material changes. A world-space triplanar projection of a stroke
texture replaces fine material detail in the stored normals, while large shapes from the geometry remain. The
paint's height adds occlusion between strokes and gloss on ridges. Hex tiling rotates and shifts the strokes per
cell, and overlapping cells keep the thicker paint, so the tiling does not repeat visibly.

- Place the feature after Looga GTAO. It then runs after ambient occlusion and Looga Shadows, which keep the real
  geometry, and before Looga Lighting, which lights the painted surface.
- Create stroke sets with **LoogaSoft > Graphics Pro > Impasto > Stroke Generator** and assign them to
  **Stroke Texture**. The texture holds the stroke normal in RG and the paint height in B.
- Limits: strokes are anchored in world space, so they slide over moving objects. Forward-rendered and transparent
  materials are not painted.

For moving objects, characters and forward rendering, enable **Impasto** on a Looga Lit material instead. Its
strokes are anchored in object space and scale with the object, so they stay put as it moves. The material has
its own stroke texture and settings, and the global pass leaves its pixels alone. **Deep Impasto** adds a short
parallax march so strokes appear to sit on top of the surface and shift the material's textures with them. On a
fullscreen surface at 1080p, material impasto adds about 0.03 ms and Deep Impasto about 0.17 ms.

## Light Attenuation

Looga Lighting uses URP light attenuation by default. The renderer feature can
select a different project default for point and spot lights. Add **Looga Light
Attenuation** to an individual Unity Light to override that default.

The package supports physical, soft physical, linear, quadratic, power, and
custom-curve modes. Looga preserves URP spot-cone attenuation, cookies, light
layers, shadows, and screen-space ambient occlusion. See [Custom light
attenuation](Documentation~/light-attenuation.md) for setup and baked-lighting
limits.

Bloom, tonemapping and local exposure are controlled by the **Looga Post Processing** Volume override and renderer feature. Each effect is off by default, so adding the override leaves the image unchanged. The bloom is an energy-conserving compute bloom with lens dirt that runs on the linear HDR camera color. It uses a mip pyramid, or an FFT convolution with a custom lens kernel. See [Looga Post Processing](Documentation~/post-processing.md) for setup, parameters, limits, and the upgrade from Looga Tonemapper.

## Shader Variants

Open **Project Settings > LoogaSoft > Lighting > Shader Variants** and select **Detect From Project**. Looga Lighting records the states supported by active URP assets, generates only the model-specialized Master Deferred shaders referenced by those renderer assets, and skips unchanged shader imports across domain reloads. It validates the profile before builds and reports the retained count afterward. Commit `ProjectSettings/LoogaLightingVariants.asset` and the generated shaders under `Assets/Resources/Shaders/Generated/LoogaSoft`.

See [Shader Variant Optimization](Documentation~/shader-variant-optimization.md) for detection rules, manual overrides, and build behavior.

## Custom Shaders

Import the **Custom Shader Authoring** sample from Package Manager for working HLSL and Shader Graph starters. New graphs can also be created directly with **Assets > Create > Shader Graph > URP > Looga Lit Shader Graph**.

The **Looga Lit** Shader Graph target retains the normal URP Lit graph workflow while generating Looga-compatible GBuffer, forward, model-parameter, dual-lobe, and subsurface passes. Model-specific blocks can be added to the fragment context from the **Looga Lighting** block category. Unused or removed blocks use the same calibrated defaults as ordinary URP shaders.

See [Custom Shader Integration](Documentation~/custom-shader-integration.md) for the HLSL pass contract and the difference between baseline URP compatibility and full Looga material integration.

## Lighting Models

- **Disney/Burley** implements Burley diffuse and Disney's base GGX response. It does not add the full Disney Principled clearcoat, sheen, anisotropy, or subsurface parameter set.
- **Source 2 Inspired** uses Lambert/GGX PBR with bent-normal specular occlusion.
- **Minnaert** implements Minnaert diffuse with an explicit material `k` coefficient. Its indirect specular can use GGX, an approximate Beckmann probe mapping, or Phong.
- **Overwatch Inspired** uses softly wrapped diffuse and broad, controlled PBR highlights. No exact public Overwatch BRDF is available.
- **Oren-Nayar** implements the full rough-diffuse coefficient form with an explicit material `sigma`. Its indirect specular can use GGX, an approximate Beckmann probe mapping, or Phong.
- **Arkane Inspired** uses feathered band lighting and shaped highlights. It is an art-direction target rather than a published Arkane BRDF.

Every model except Source 2 occludes reflections the same way. Ambient occlusion becomes a cone of open directions around the GTAO bent normal, and rougher surfaces lose more of their reflection to it, so creases stop reflecting the sky while open surfaces keep their reflections. Reflections that normal maps bend below the surface fade out (horizon occlusion), and bright surfaces get back light that bounces around in their creases (multi-bounce), on both reflections and GTAO's darkening of indirect light. The deferred pass rebuilds the surface normal from depth for horizon occlusion; forward shaders use the vertex normal. Custom shaders that call `EvaluateGlobalLoogaIndirect` without the geometric-normal argument get everything except horizon occlusion.

The Looga Lighting feature's **Specular** section has two more controls, both on by default:

- **Energy Compensation** adds back the light that bounces between microfacets more than once, which single-scattering specular loses. Rough metals become brighter and more saturated, rough glossy surfaces slightly brighter, and smooth surfaces stay as they were. The feature builds a 32×32 table of GGX energy at startup; it applies to direct lights and reflections in every model and costs nothing measurable.
- **Specular Anti-Aliasing** widens highlights where a surface curves quickly across a pixel, so small, thin and distant glossy geometry shimmers less in motion. Looga shaders measure the curvature on the vertex normal when they write the G-buffer or shade forward. It does not filter normal maps, whose sub-pixel detail needs filtered normal-map mips instead. **Screen Space Variance** and **Threshold** set its strength and the most roughness it may add.

Looga opaque and cutout shaders expose model-specific inputs in the **Lighting Model Inputs** foldout. Other URP-compatible shaders receive calibrated defaults because their standard GBuffer data does not contain independent diffuse-model coefficients.

### Custom Model Profiles

Select a built-in model in the **Looga Lighting** renderer feature and click **Create Custom From Preset...** to create an editable model asset. Custom profiles independently select diffuse, direct-specular, indirect-specular, and specular-occlusion families, then expose response strength, roughness remapping, secondary-lobe, highlight-shaping, and grazing controls.

The built-in models remain optimized reference presets. The generated **Custom** Master Deferred shader contains the configurable evaluator without pulling all six built-in implementations into the same shader. See [Lighting Model Profiles](Documentation~/lighting-model-profiles.md) for the authoring workflow and control reference.

## Model-Aware Indirect Lighting

Add a **Looga Indirect Lighting Controller** to a loaded scene from **GameObject > LoogaSoft > Lighting**. Its data asset contains four optional extensions:

- **Model-aware reflections** recapture the scene's enabled Reflection Probes and prefilter independent GGX, Beckmann, and Phong cubemap arrays. Matching split-sum BRDF LUTs are generated at the same time. Probe importance, blend distance, intensity, box projection, transform, and capture offset are preserved. Up to 32 probes are uploaded.
- **Directional lightmap decoding** re-evaluates Unity's dominant-direction lightmap against the active Looga diffuse response instead of always using Unity's half-Lambert decoder. It works automatically with directional lightmaps produced by Unity or Bakery.
- **Auxiliary multi-lobe lightmaps** accept two additional baked radiance lobes per Unity lightmap index. RGB stores radiance, alpha stores lobe energy, and the direction texture stores octahedral lobe directions in RG and BA. This is an importer contract for Bakery or another external baker; use **Build Auxiliary Lightmap Arrays** after assigning the exported textures.
- **Radiance probe volume** captures a world-space grid and fits two directional radiance lobes at each probe. It supplies model-aware diffuse GI to dynamic objects and blends back to Unity light probes or APV at the volume boundary.

Use **Bake Model-Aware Reflections** after changing Reflection Probes or reflection-visible geometry. Use **Bake Radiance Probe Volume** after changing static lighting or geometry. These generated resources are scene data, not runtime captures.

## Baked Lighting

Unity Lightmapper and Bakery output remain supported through Unity lightmaps, directional lightmaps, light probes, APV, and mixed-light shadow masks. With no Indirect Lighting Controller, baked irradiance retains standard URP behavior. With directional decoding enabled, Looga shaders recover the baked dominant direction and apply the selected diffuse model. Non-Looga shaders continue using their own URP baked-lighting implementation.

A standard completed lightmap still contains only one dominant direction, so it cannot preserve several opposing lights or separate visibility terms. The optional two-lobe textures retain more of that information when supplied by a compatible external bake/export step. Mixed subtractive lighting is removed from baked GI before Looga adds the matching real-time main light.

## GTAO And Bent Normals

The **Looga GTAO** renderer feature owns ground-truth ambient occlusion. Enable **Generate Bent Normals** when lighting should use directional visibility; disable it for ordinary GTAO with lower compute work. GTAO and screen-space subsurface scattering reconstruct scene data from the camera depth/GBuffer. They cannot include off-screen or hidden geometry and should be treated as screen-space approximations.

## Virtual Shadows

The **Looga Shadows** renderer feature owns the package's virtual shadow-map path. Its runtime, editor tooling, validation content, and documentation live under the `Shadows` module in this package.

On a graphics card with ray tracing hardware, **Looga Sun Rays** traces the sun shadows of the opaque surfaces (on by default, deferred rendering, one camera at a time). It needs the Looga Shadows feature, which draws the shadows of fog, water and other transparent surfaces, and all shadows on other cards. Set `LoogaSunRays.Rays` or the graphics option Ray-Traced Sun Shadows: 0 (off), 2 or 4 rays.

## Virtual Geometry

Virtual geometry draws dense static meshes as clusters, with a GPU-selected cut, a software raster for small clusters and a G-buffer resolve (Nanite-like) in Deferred and Deferred+. It supports `.vgmesh` assets, Looga Instancing prototypes, per-instance custom data, masked materials and Looga Shadows. See [Virtual Geometry](Documentation~/virtual-geometry.md) for setup, the material contract, the support report and limits.

## Streaming virtual texturing

Graphics Pro includes an optional disk-tile streaming module for opaque mesh materials. It has offline texture baking, GPU feedback, bounded residency, parent-mip fallback, and inspector diagnostics. Looga Terrain remains independent. See [Streaming virtual texturing](Documentation~/streaming-virtual-texturing.md) for setup, budgets, and compatibility limits.
