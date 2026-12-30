# Virtual Geometry

Looga virtual geometry draws dense static meshes as clusters. The GPU selects a cut of a cluster hierarchy for each
view, so the triangle count follows the screen size and not the mesh size. Small clusters take a compute (software)
raster, large clusters take the hardware raster. The material writes the G-buffer from the visibility result. This is
the approach of Unreal Engine Nanite, made for URP.

Assemblies: `LoogaSoft.VirtualGeometry.Runtime` (mesh data, builder, asset), `LoogaSoft.VirtualGeometry.Rendering`
(scene, renderer, URP feature), `LoogaSoft.VirtualGeometry.Editor` (importer, benchmark, inspector, build stripping).

## Supported target

| Item | State |
|---|---|
| Unity / URP | Unity 6000.3, URP 17.3 |
| Rendering mode | Deferred or Deferred+ (virtual geometry writes the G-buffer). Forward and Forward+: off, reported. |
| Graphics API | Direct3D 12: verified. Direct3D 11: not supported (no raw + structured buffers, no raw draw arguments). Vulkan: verified, software and hardware raster. Metal: not verified. |
| GPU vendor | NVIDIA verified (RTX 5080). AMD and Intel: not verified. |
| XR | Not supported (reported). |
| Software raster | Needs 64-bit buffer atomics. Without them, all clusters take the hardware raster. With 64-bit texture atomics (Direct3D 12) it writes the visibility texture directly (`VgCameraRenderer.SharedRasterTarget`), else a buffer that is merged. |
| Building data | Windows x64 editors and players only: the simplifier is a native plugin (meshoptimizer, see below). Data built in a Windows editor draws on every supported platform. Elsewhere a build reports the reason (support report "builds data", importer error, `ClusterDagBuilder.IsSupported`). |

The **support report** (`VgSupport.Get`, shown in the feature inspector) gives the graphics API, compute support, the
software rasters, wave operations, asynchronous readback, buffer views, whether this editor or player can build data, the
rendering mode, XR, the active path and what is missing. The feature logs it once when virtual geometry is off or takes a slower path. When virtual geometry
cannot draw, the feature draws nothing and Looga Instancing draws the meshes of its virtual geometry prototypes.

## Setup

1. Use a URP renderer in Deferred or Deferred+ mode.
2. Add **LoogaVirtualGeometryFeature** to the renderer.
3. For shadows, add Looga Shadows (the feature draws the casters into the Looga Shadows views of the main light).
4. Give each material a `VgResolve` pass (see Materials). URP Lit has no such pass.

Feature settings:

| Setting | Default | Effect |
|---|---|---|
| Error Pixels | 1 | Largest projected cluster error, in pixels. Smaller values draw more triangles. |
| Initial / Maximum Cluster Capacity | 262,144 / 4,194,303 | Visible cluster lists. They grow from a readback up to the maximum. |
| Software Pixels | 64 | Clusters up to this screen size take the software raster. 0 = hardware raster only. |
| Cast Shadows | on | Draws the casters into the Looga Shadows views. |
| Shadow Error Texels | 1 | Shadow cut, in shadow texels of each level. |
| Shadow Error Limit | 0.25 m | Largest world error of a shadow cluster. Far levels then keep thin parts. 0 = texels only. |
| Shadow Software Pixels | 64 | Shadow clusters up to this texel size take the shadow software raster. |
| Force Hardware Raster | off | Test setting: the path of GPUs without 64-bit atomics. |
| Occlusion | on | Two-pass Hi-Z occlusion. |
| Render Scene View | on | Also draws in Scene view cameras. |
| Draw Placed Objects | on | Placed objects of the scenes draw as virtual geometry by themselves. See Placed objects. |

## Content

### Placed objects

Placed objects need no component and no list. An object with a MeshRenderer, or an LOD group, draws as virtual geometry
when both conditions are true:

- Its meshes have virtual geometry data. The project rule gives data to each static mesh with at least the minimum
  triangle count (Project Settings > LoogaSoft > Virtual Geometry). The import settings of a model or mesh can override it.
- All its materials can draw through virtual geometry (see Materials).

All other objects draw normally. `VgPlacedObjects.GetIssue(renderer)` gives the reason. These also stay normal: transparent
materials, baked lightmaps, property blocks, additional vertex streams, shadows-only renderers and meshes that a script made.

- To keep one object normal, add **Instance Virtual Geometry** to it or a parent and set the mode to Off.
- An object that moves in Play mode draws normally until it rests for 2 seconds, because virtual geometry has no motion vectors.
- New scene roots join by themselves in Play mode. After a script puts an object below another object, call
  `VgPlacedObjects.Add(gameObject)`. Until then the object draws normally.
- The source renderer has `forceRenderingOff` while the object draws as virtual geometry. Unity does not save this value.
  `Renderer.isVisible` and `OnBecameVisible` then do not work for the object.
- Batching Static is cleared on these objects in the built scenes and in Play mode, because a merged mesh has no data.

### `.vgmesh` assets

Select a mesh (or a model) and use **Assets > Create > LoogaSoft > Virtual Geometry Mesh**. The `.vgmesh` file keeps the
source mesh and the build settings in its import settings; the importer builds the cluster hierarchy. A change of the
source mesh builds it again. A player build includes the virtual geometry data, not the source mesh.

### Simplifier

Each level simplifies groups of clusters to about half with meshoptimizer 1.3 (`meshopt_simplifyWithAttributes`, MIT
license, "Third Party Notices.md"). The plugin is a patched build, `meshoptimizer_looga.dll`: the option
`meshopt_SimplifyLoogaStrictTopology` rejects collapses that break the link condition or join two locked border
vertices with a new edge. Stock meshoptimizer can fold two triangles onto each other or reach across a concave group
border, and a cut then draws an area twice. The group border stays locked, the error metric holds the positions and
the colors (weight 1) but not the normals (the cut follows the geometric error; positions only drew the fewest
triangles with no visible loss), and vertices at a material border are protected. The builder checks each result again (border edges unchanged,
no repeated triangle, no edge that a neighbor group has) and retries with more locks; a group that still fails does
not simplify, and its clusters go to the next level.

### Looga Instancing

Add **InstanceVirtualGeometry** to an Instancing prototype and give it the `.vgmesh` asset. In the views that virtual
geometry draws (Game and Scene view cameras of a renderer with the feature, and the Looga Shadows main light), the
prototype draws as virtual geometry. Other views draw its meshes.

### Code

```csharp
VgScene scene = VgScene.Default;
int handle = scene.Add(new VgInstance
{
    Mesh = meshAsset.Data,
    LocalToWorld = transform.localToWorldMatrix,
    Materials = new[] { material },          // one for each material slot, each with a VgResolve pass
    CastShadows = true,
    Layer = gameObject.layer,
    RenderingLayerMask = 1u,
    CustomData = new Vector4(0f, 0f, 0f, 0f) // per-instance values for the material
});
scene.SetTransform(handle, matrix);
scene.SetMaterials(handle, materials);
scene.SetCustomData(handle, values);
scene.Remove(handle);
```

A handle is valid until `Remove`. After that, `Add` can give the same number to another instance.
The scene uploads changes in `Flush`, which the feature calls once per frame.

## Materials

### Resolve contract

A material that virtual geometry draws has a pass with `"LightMode" = "VgResolve"`. The pass includes
`LoogaVgResolve.hlsl`, calls `VgLoadResolvePixel`, writes `SV_Depth` and every G-buffer target. Read the rules at the
top of `LoogaVgResolve.hlsl`: no screen derivatives (use the analytic derivatives of the resolve pixel), no discard
after the load. Helpers: `VgResolveAttribute` (vertex channels, with the mesh-draw rules for missing channels),
`VgResolveNormalWS`, `VgResolveCustomData` (per-instance custom data).

### Masked materials

A material can cut away pixels in the virtual geometry rasters, as Unreal masked materials. The shader has two more
passes:

- `"LightMode" = "VgVisibilityMasked"`: calls `VgLoadMaskedCorner` in the vertex function and `clip()` in the fragment
  function, then returns `VgMaskedVisibilityOutput`.
- `"LightMode" = "VgShadowCasterMasked"`: the same clip with `VgLoadMaskedShadowCorner` (`LoogaVgShadowCaster.hlsl`).

The material is masked when the shader has both passes and the material sets `_VgMasked` to 1 (when the shader has
that property). Use the same clip as the mesh passes, so both paths cut the same pixels. `VgMaskedVertexInput` reads a
vertex channel of the corner. All materials of one instance are masked, or none.

Masked clusters always take the hardware raster. The renderer draws the masked list once for each masked material.

### Subshader tags

| Tag | Use |
| --- | --- |
| `VgSolid` = `True` | A masked surface that is no foliage, for example a road with a broken edge. It keeps triangles at every distance and never becomes voxels. |
| `VgUv1Step` = a number | The largest rounding step of the second UV set (UV1). Without the tag, UV1 has half precision, which is too coarse for values of many meters. |
| `VgShadeCompute` = a Resources path | The compute form of the material. It is much faster than the `VgResolve` pixel pass. See `LoogaFoliageVgShadeKernel.hlsl`. |

## Memory and speed

- Positions are bit-packed with a grid step (about 3 % raster cost for a smaller mesh pool).
- Without the software raster (no 64-bit atomics, or Force Hardware Raster) the rasters cost about twice as much on
  dense content.
- **Use Visibility Buffer** (`VgCameraRenderer.UseVisibilityBuffer`, off by default): a shared 64-bit buffer instead of a
  render texture (28 MB less at 2560 x 1440, 1 to 5 % more raster time). It is not used while masked materials exist.
- Mesh uploads: at most `VgScene.MeshUploadBytesPerFrame` (8 MB) in one rendered frame, so a large load spreads over
  frames. `VgScene.MeshPoolBudgetBytes` (0 = none) refuses a new mesh that does not fit, with a clear error.
- The masked lists exist only while the scene has masked materials.

## Limits

- Static meshes only: no skinning, no vertex animation, no motion vectors.
- No streaming: all meshes of the live instances stay in the GPU pool.
- At most 256 distinct materials at the same time (material bins).
- No lightmaps, no light probes per instance.
- Masked clusters always take the hardware raster.
- Shadows: the main light of Looga Shadows only.
- Systems that find renderer components do not see virtual geometry instances of Looga Instancing. Placed objects keep
  their renderer component.

## Build

A player build removes the virtual geometry shader code (the `VgResolve` and masked passes, the hidden virtual geometry
shaders and the compute shaders) when no URP renderer of the build has an active feature (`VgShaderStripping`).

## Benchmark

**LoogaSoft > Graphics Pro > Virtual Geometry > Benchmark** runs the package benchmark: procedural content (or a mesh of
your project) in fixed views, with the GPU time of each stage, the cut statistics and images for a comparison. Save a
baseline per GPU and graphics API, and compare later runs with it. The JSON results let a user with other hardware
record a baseline.
