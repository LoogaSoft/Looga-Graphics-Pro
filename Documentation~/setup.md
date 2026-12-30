# Setup

## A new project

1. Make a project with the **Universal 3D** template. Use Unity 6.3 or later.
2. Add the packages with **Window > Package Manager > + > Install package from disk**, or from Git. For each package, select its
   `package.json`, in this order: Looga Toolkit, Looga Graphics Pro, Looga Terrain. Looga Graphics Pro also works without the other two.
3. The **Looga Setup** window opens. Open it later with **Window > LoogaSoft > Setup**.
4. Some projects start with Direct3D 11. Then select **Set Up Project** and **Restart**. The window opens again. The renderer and the
   scene wait for this restart, because the Looga features do not work with Direct3D 11.
5. Select **Set Up All**. The window first shows a list of the changes.
6. Look at the lines with a circle. The project or the scene has its own choice there, for example its own sky. **Set Up All** does not
   change these. Use the button of the line when you want the Looga version.
7. Save the scene.

The window opens by itself only one time for each project and user, and only when something is missing.

## What the window does

| Part | Lines |
| --- | --- |
| Project | URP asset, Linear color space, Direct3D 12, BatchRendererGroup shader variants for builds |
| Renderer | Deferred+, URP asset settings, one line for each renderer feature, Unity's ambient occlusion off, Screen Space Shadows below Looga Shadows |
| Scene | Sun, sky and sky light, fog, wind, exposure and tone mapping, camera, terrain (Looga Terrain) |

- It changes the URP asset of the active quality level. The first line names the quality levels that use another asset. Choose such a level
  in **Project Settings > Quality** and open the window again to set it up too.
- It never changes the settings of a renderer feature that is there, and it does not turn on a feature that you turned off.
- New assets go to `Assets/Settings`.
- Undo reverts the changes to the scene and the renderer.
- The scene lines are for the active scene. Open each scene and use **Set Up Scene**.

The tone mapping line adds the object **Looga Look**: a volume above the others, which turns Unity's tone mapping and bloom off. Delete the
object to get the old look back.

## Unity 6.3

Global illumination, ray-traced reflections and Light Swarm use ray tracing files that only Unity 6.7 has. With Unity 6.3 they stay off, with a
message in the Console, and the ambient light applies. All other parts work.

## After the setup

Objects need no components. Dense meshes with a supported shader draw through virtual geometry by themselves, the sun gives all objects
shadows, and global illumination finds the scene by itself. See [Virtual Geometry](virtual-geometry.md) for the rule and for exceptions.

Two parts stay off, because they are a choice of style or need content: **Looga Impasto** and the virtual texture features. Add them in the
renderer.

Set the quality levels and the settings for players in **Window > LoogaSoft > Graphics Options**.

## Setup from a script

```csharp
LoogaSoft.Setup.Editor.LoogaSetup.ApplyAll();                              // The project, the renderer and the open scene.
LoogaSoft.Setup.Editor.LoogaSetup.CanDraw                                  // False: restart the editor, then call ApplyAll again.
LoogaSoft.Setup.Editor.LoogaSetup.ApplyAll(LoogaSetupSection.Scene);       // Only the open scene.
LoogaSoft.Setup.Editor.LoogaSetup.FindMissing();                           // What is missing now.
```

A package adds its own lines with a class that has the base `LoogaSetupProvider`.
