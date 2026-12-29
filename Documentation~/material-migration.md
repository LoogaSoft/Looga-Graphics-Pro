# Material Migration And The Looga Shader Contract

Graphics Pro can move vendor materials to Looga shaders and check that game objects use Looga-compatible shaders.
The tools are in the editor assembly `LoogaSoft.Materials.Editor`.

## The Looga shader contract

`LoogaShaderContract.Check(material)` returns the contract failures of a material. An empty list means that the
material passes. An opaque or alpha-clipped material must have:

- The `UniversalGBuffer`, `ShadowCaster` and `LoogaShadowPages` passes, with DOTS instancing variants.
- The virtual geometry passes: `VgResolve`, and `VgVisibilityMasked` when the material clips alpha
  (`VgMaterials.Issue` must return null).
- A motion rule from a Looga tag (`LoogaInstanceDeformation` or `LoogaInstanceDisplacement`) when the shader has
  wind properties. Without the tag, Looga Instancing guesses the motion from property names.

Transparent materials are outside the contract. Hand-written Looga shaders, Looga Lit Shader Graphs and project
shaders pass when they have these parts. The check reads passes and tags. It does not read shader names.

## Shader audit

`LoogaShaderAudit.Run` lists the materials that break the contract, with the objects that use them. The audit reads
enabled renderers, terrain prototypes when Unity draws them, and the live prototypes of Looga instance renderers.
Use **LoogaSoft > Graphics Pro > Audit Shaders In Open Scenes** to write the report to the console.

Create one **Looga > Shader Audit Settings** asset in the project to set the scope:

- **Exempt Shaders**: shaders outside the contract, for example water, terrain, particles and debug shaders.
- **Exempt Paths**: hierarchy paths outside the contract, for example editor helpers. A path also exempts its children.
- **Fail Build**: off writes a warning during a player build. On stops the build.

During a player build, the audit runs for each scene. Instance renderers do not run during the build, so the build
check reads renderers and terrain prototypes only. Run the editor audit with the world loaded for a full check.

## Migrating a vendor pack

1. Create a **Looga > Material Migration Profile** for each vendor shader, or start from `LoogaBuiltInProfiles`
   (URP Lit, Simple Lit, Unlit, and the Shader Graph Lit convention).
2. Set the source shader, the Looga target shader and the rules:
   - **Properties** copy one source value to one target property. A float becomes value * Scale + Offset.
   - **Constants** write a fixed float, color or keyword.
   - **Bakes** render a new texture with the bake shader `Hidden/Looga/Material Bake`. The Grade pass applies
     desaturation, tint, brightness and a hue rotation. The Pack pass packs four channels or constants into one data
     texture. Set **Linear** for data textures.
     A bake can also draw the meshes of the material in UV0 space (give the meshes to Plan and Apply, for example
     from `LoogaMaterialMigrator.CollectMeshes`):
     - **Source Meta Pass** draws the Meta pass of a copy of the source material, as Unreal material baking. It bakes
       the full base color of a Shader Graph or Amplify material, also values from vertex data (for example a UV1
       color gradient). Alpha clipping is off for the bake, and **Alpha Source** names the source texture for the alpha.
       The bake draws a mesh copy with UV0 in UV2, so a source shader that reads UV2 bakes wrong.
     - **Mesh Attribute** writes a vertex attribute (color, UV1, UV2 or UV3) with the channel weights and remaps of
       the Pack pass, for example a gradient as occlusion or smoothness.
     Both modes fill the empty texels near the islands from the island edges and report overlapping UV islands: the
     share of texels under more than one triangle and the share that change with the draw order.
   - **UV Region** (optional) cuts every bake and copied texture to the UV0 area of the meshes and writes the area
     transform to the tiling and offset of the named texture. Use it only with a target shader that applies that tiling
     and offset in every pass (Looga Lit does, Looga Foliage does not yet).
   - **Copied Keywords** copy keyword states from the source material.
   - **Motion** marks materials that move their vertices. A moving material needs a Looga wind skeleton.
3. Run `LoogaMaterialMigrator.Plan` for each material. Read the report: mapped values, baked textures, and source
   values that no rule reads ("Not carried over"). The last list is the look change of the migration.
4. Run `LoogaMaterialMigrator.Apply`. It writes `<material name> Looga.mat` and the baked PNG files to the folder. A
   second run updates the same material and keeps its GUID. The source material does not change.
5. Move the references with `ReplaceInPrefab` (saves the prefab) or `ReplaceInScene` (marks the scene dirty, does
   not save it).
6. Run the shader audit again.
