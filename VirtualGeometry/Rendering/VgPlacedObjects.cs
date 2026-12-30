using System;
using System.Collections.Generic;
using LoogaSoft.Instancing;
using LoogaSoft.Shadows;
using Unity.Profiling;
using UnityEngine;
using UnityEngine.Rendering;
using UnityEngine.SceneManagement;

namespace LoogaSoft.VirtualGeometry
{
    /// <summary>
    /// Draws the placed objects of the loaded scenes (plain MeshRenderers and LOD groups) as virtual geometry, with no
    /// component and no list. An object joins when its meshes have virtual geometry data (the project rule,
    /// <c>VgMeshRule</c>) and all its materials can draw through it, as an Unreal static mesh with Nanite turned on. All
    /// other objects keep their normal rendering. Each <see cref="LoogaVirtualGeometryFeature"/> with Draw Placed Objects
    /// turns it on.
    /// </summary>
    /// <remarks>
    /// Looga Instancing draws the joined objects, so views without virtual geometry (reflection probes, the shadows of
    /// other lights) draw the meshes. The source renderer gets forceRenderingOff, which Unity does not save. Scripts,
    /// colliders and the renderer settings stay, but Unity then sends no OnBecameVisible for it.
    ///
    /// New objects: scene loads, edits, and new scene roots in Play mode join by themselves. Call <see cref="Add"/> after a
    /// script put an object below another object. Until it joins, an object draws normally.
    ///
    /// An <see cref="InstanceVirtualGeometry"/> component with the mode Off on the object or a parent keeps it normal.
    ///
    /// Difference from Unreal: virtual geometry has no motion vectors, so an object that moves in Play mode draws normally
    /// until it rests.
    /// </remarks>
    public static partial class VgPlacedObjects
    {
        /// <summary>The time for joining objects in one frame, in milliseconds. A load then has no long frame.</summary>
        private const double JoinMilliseconds = 4.0;

        // The state poll of one frame: the cheap check (drawn or not) and the full check.
        private const int DrawnChecksPerFrame = 256;
        private const int FullChecksPerFrame = 32;
        private const int OffChecksPerFrame = 64;

        // The rules of Looga Shadows for a moving renderer.
        private const int MoveRun = LoogaShadowRendererSource.DynamicMoveRun;
        private const double MoveGapSeconds = LoogaShadowRendererSource.MoveGapSeconds;
        private const double RestSeconds = LoogaShadowRendererSource.RestSeconds;

        private const float RootCheckSeconds = 0.25f;

        private static readonly ProfilerMarker UpdateMarker = new("Looga Virtual Geometry Placed Objects");

        private static readonly List<Entry> s_Entries = new();
        private static readonly Dictionary<MeshRenderer, Entry> s_Owners = new();
        private static readonly List<Entry> s_Moving = new();
        // The objects that wait for their check, and the renderers that stay normal with the reason.
        private static readonly Queue<MeshRenderer> s_Queue = new();
        private static readonly HashSet<MeshRenderer> s_Queued = new();
        private static readonly Dictionary<MeshRenderer, string> s_Normal = new();
        private static readonly HashSet<MeshRenderer> s_WaitForData = new();
        // The renderers that are off (disabled or inactive). They join when they are on.
        private static readonly List<MeshRenderer> s_Off = new();
        private static readonly HashSet<MeshRenderer> s_OffSet = new();
        private static readonly Layer[] s_Layers = new Layer[32];
        private static readonly HashSet<GameObject> s_Roots = new();
        private static readonly List<GameObject> s_RootList = new();
        private static readonly List<MeshRenderer> s_Found = new();
        private static readonly List<Material> s_Materials = new();
        private static readonly System.Diagnostics.Stopwatch s_Watch = new();

        private static bool s_Enabled = true;
        private static bool s_Hooked;
        private static bool s_Running;
        // The objects whose source renderers Unity has until the next frame renders (Show).
        private static readonly HashSet<Entry> s_Shown = new();
#if UNITY_EDITOR
        // The change count of each mesh at the last look (ReportNewContent).
        private static readonly Dictionary<Mesh, int> s_DirtyCounts = new();
#endif
        private static int s_UpdateFrame = -1;
        private static int s_NextDrawnCheck;
        private static int s_NextFullCheck;
        private static int s_NextOffCheck;
        private static int s_RootCount;
        private static double s_NextRootCheck;

        /// <summary>
        /// False: all placed objects draw normally, for comparisons. The value is not saved. The setting of the project is
        /// Draw Placed Objects of the renderer feature.
        /// </summary>
        public static bool Enabled
        {
            get => s_Enabled;
            set
            {
                s_Enabled = value;
                if (!value) Stop();
            }
        }

        /// <summary>The placed objects that draw as virtual geometry.</summary>
        public static int Count => s_Entries.Count - s_Moving.Count;

        /// <summary>The placed objects that draw normally because they move.</summary>
        public static int MovingCount => s_Moving.Count;

        /// <summary>The renderers that wait for their check or for their mesh data.</summary>
        public static int PendingCount => s_Queue.Count + s_WaitForData.Count;

        /// <summary>True when the object of the renderer draws as virtual geometry.</summary>
        public static bool Draws(MeshRenderer renderer)
        {
            return renderer && s_Owners.TryGetValue(renderer, out Entry entry) && entry.Joined;
        }

        /// <summary>Why the renderer draws normally, or null when it draws as virtual geometry or was not checked yet.</summary>
        public static string GetIssue(MeshRenderer renderer)
        {
            return renderer && s_Normal.TryGetValue(renderer, out string issue) ? issue : null;
        }

        /// <summary>
        /// Checks the objects below the root again, and lets the suitable ones join. Call it after a script put an object
        /// below another object, or changed the meshes or materials of an object and the change must show at once.
        /// </summary>
        public static void Add(GameObject root)
        {
            Add(root, false);
        }

        /// <param name="again">Objects without a visible change start again too, for example after a new component.</param>
        internal static void Add(GameObject root, bool again)
        {
            if (!s_Running || !root) return;

            root.GetComponentsInChildren(true, s_Found);
            foreach (MeshRenderer renderer in s_Found)
            {
                if (s_Owners.TryGetValue(renderer, out Entry entry))
                {
                    if (!again && !HasChanged(entry, true)) continue;

                    Leave(entry);
                }
                Enqueue(renderer);
            }
            s_Found.Clear();
        }

        /// <summary>Gives the objects below the root back to normal rendering until something changes them.</summary>
        public static void Release(GameObject root)
        {
            if (!s_Running || !root) return;

            root.GetComponentsInChildren(true, s_Found);
            foreach (MeshRenderer renderer in s_Found)
            {
                if (s_Owners.TryGetValue(renderer, out Entry entry)) Leave(entry);
                s_WaitForData.Remove(renderer);
                s_Normal[renderer] = "Another system took the object.";
            }
            s_Found.Clear();
        }

        /// <summary>Checks all placed objects again in the next frame, for example after a change of the project rule.</summary>
        public static void CheckAll()
        {
            Stop();
        }

        #region Lifetime
        /// <summary>A renderer feature exists. The next frame starts to draw the placed objects when a feature wants them.</summary>
        internal static void Hook()
        {
            if (s_Hooked) return;

            s_Hooked = true;
            RenderPipelineManager.beginContextRendering += OnBeginContext;
            Application.quitting += Stop;
#if UNITY_EDITOR
            // Unity keeps forceRenderingOff over a script reload, while this class starts again.
            UnityEditor.AssemblyReloadEvents.beforeAssemblyReload += Stop;
            UnityEditor.EditorApplication.playModeStateChanged += change =>
            {
                if (change == UnityEditor.PlayModeStateChange.ExitingEditMode ||
                    change == UnityEditor.PlayModeStateChange.ExitingPlayMode) Stop();
            };
#endif
        }

        private static bool IsWanted()
        {
            bool wanted = s_Enabled && VgInstancingSink.DrawsPlacedObjects && SystemInfo.supportsComputeShaders &&
                SystemInfo.graphicsDeviceType == GraphicsDeviceType.Direct3D12;
#if UNITY_EDITOR
            // A build loads its scenes in the editor.
            wanted &= !UnityEditor.BuildPipeline.isBuildingPlayer;
#endif
            return wanted;
        }

        private static void Start()
        {
            s_Running = true;
            SceneManager.sceneLoaded += OnSceneLoaded;
            InstanceVirtualGeometryHost.SourcesClaimed += Release;
            InstancePrototypeCompiler.SourceAssetsChanged += OnAssetsChanged;
#if UNITY_EDITOR
            VgMeshes.DataBuilt += OnDataBuilt;
#endif
            FindAll();
        }

        /// <summary>Gives all objects back to normal rendering.</summary>
        internal static void Stop()
        {
            if (!s_Running) return;

            s_Running = false;
            SceneManager.sceneLoaded -= OnSceneLoaded;
            InstanceVirtualGeometryHost.SourcesClaimed -= Release;
            InstancePrototypeCompiler.SourceAssetsChanged -= OnAssetsChanged;
#if UNITY_EDITOR
            VgMeshes.DataBuilt -= OnDataBuilt;
#endif
            for (int index = s_Entries.Count - 1; index >= 0; index--) Leave(s_Entries[index]);
            for (int layer = 0; layer < s_Layers.Length; layer++)
            {
                s_Layers[layer]?.Dispose();
                s_Layers[layer] = null;
            }
            ReleaseTemplates();
            DisposeScan();
            s_Queue.Clear();
            s_Queued.Clear();
            s_Normal.Clear();
            s_WaitForData.Clear();
            s_Off.Clear();
            s_OffSet.Clear();
            s_Roots.Clear();
            s_Shown.Clear();
#if UNITY_EDITOR
            s_DirtyCounts.Clear();
#endif
        }

        private static void OnSceneLoaded(Scene scene, LoadSceneMode mode)
        {
            FindAll();
        }

        internal static void FindAll()
        {
            if (!s_Running) return;

            ForgetDestroyed();
            foreach (MeshRenderer renderer in UnityObjects.FindAll<MeshRenderer>(FindObjectsInactive.Include))
            {
                if (!s_Owners.ContainsKey(renderer) && !s_Normal.ContainsKey(renderer)) Enqueue(renderer);
            }
            CheckRoots(false);
        }

        // Unity has no event for a new object in Play mode. The number of scene roots is a cheap sign of one.
        private static void CheckRoots(bool enqueue)
        {
            s_Roots.RemoveWhere(root => !root);
            s_RootCount = 0;
            for (int index = 0; index < SceneManager.sceneCount; index++)
            {
                Scene scene = SceneManager.GetSceneAt(index);
                if (!scene.isLoaded) continue;

                s_RootCount += scene.rootCount;
                scene.GetRootGameObjects(s_RootList);
                foreach (GameObject root in s_RootList)
                {
                    if (s_Roots.Add(root) && enqueue) Add(root);
                }
            }
            s_RootList.Clear();
        }

        private static int CountRoots()
        {
            int count = 0;
            for (int index = 0; index < SceneManager.sceneCount; index++)
            {
                Scene scene = SceneManager.GetSceneAt(index);
                if (scene.isLoaded) count += scene.rootCount;
            }
            return count;
        }

        private static void ForgetDestroyed()
        {
            s_WaitForData.RemoveWhere(renderer => !renderer);
            s_Found.Clear();
            foreach (MeshRenderer renderer in s_Normal.Keys)
            {
                if (!renderer) s_Found.Add(renderer);
            }
            foreach (MeshRenderer renderer in s_Found) s_Normal.Remove(renderer);
            s_Found.Clear();
        }
        #endregion

        #region Update
        // Once per frame, before the cameras cull.
        private static void OnBeginContext(ScriptableRenderContext context, List<Camera> cameras)
        {
            HideShown();
            if (!HasViewCamera(cameras)) return;

            if (!IsWanted())
            {
                Stop();
                return;
            }
            if (!s_Running) Start();
            if (Application.isPlaying && s_UpdateFrame == Time.frameCount) return;

            s_UpdateFrame = Time.frameCount;
            using ProfilerMarker.AutoScope scope = UpdateMarker.Auto();
            double now = Time.realtimeSinceStartupAsDouble;
            ScanTransforms(now);
            CheckStates();
            if (Application.isPlaying && now >= s_NextRootCheck)
            {
                s_NextRootCheck = now + RootCheckSeconds;
                if (CountRoots() != s_RootCount) CheckRoots(true);
            }
            JoinQueued();
            foreach (Layer layer in s_Layers)
            {
                if (layer == null) continue;

                if (layer.WantsReset) Reset(layer);
                layer.Flush();
            }
        }

        // The instance renderer keeps the storage of a prototype without instances. A new one starts without it.
        private static void Reset(Layer layer)
        {
            for (int index = s_Entries.Count - 1; index >= 0; index--)
            {
                Entry entry = s_Entries[index];
                if (s_Layers[entry.LayerIndex] != layer) continue;

                MeshRenderer renderer = entry.Parts[0].Renderer;
                Leave(entry);
                Enqueue(renderer);
            }
            layer.Reset();
        }

        private static bool HasViewCamera(List<Camera> cameras)
        {
            foreach (Camera camera in cameras)
            {
                if (camera.cameraType == CameraType.Game || camera.cameraType == CameraType.SceneView) return true;
            }
            return false;
        }

        private static void OnMoved(Entry entry, Matrix4x4 matrix, double now)
        {
            entry.Matrix = matrix;
            entry.Moves = now - entry.LastMove <= MoveGapSeconds ? entry.Moves + 1 : 1;
            entry.LastMove = now;
            if (!entry.Joined) return;

            if (Application.isPlaying && entry.Moves >= MoveRun)
            {
                Hide(entry);
                s_Moving.Add(entry);
                return;
            }
            try
            {
                s_Layers[entry.LayerIndex].Move(entry, matrix);
            }
            catch (ArgumentException exception)
            {
                Reject(entry, exception.Message);
            }
        }

        private static void CheckStates()
        {
            for (int index = s_Moving.Count - 1; index >= 0; index--)
            {
                Entry entry = s_Moving[index];
                if (Time.realtimeSinceStartupAsDouble - entry.LastMove < RestSeconds) continue;

                // The full check of a new object.
                MeshRenderer renderer = entry.Parts[0].Renderer;
                Leave(entry);
                Enqueue(renderer);
            }
            int count = Mathf.Min(DrawnChecksPerFrame, s_Entries.Count);
            for (int check = 0; check < count && s_Entries.Count > 0; check++)
            {
                s_NextDrawnCheck = (s_NextDrawnCheck + 1) % s_Entries.Count;
                CheckState(s_Entries[s_NextDrawnCheck], false);
            }
            count = Mathf.Min(OffChecksPerFrame, s_Off.Count);
            for (int check = 0; check < count && s_Off.Count > 0; check++)
            {
                s_NextOffCheck = (s_NextOffCheck + 1) % s_Off.Count;
                MeshRenderer renderer = s_Off[s_NextOffCheck];
                if (renderer && (!renderer.enabled || !renderer.gameObject.activeInHierarchy)) continue;

                s_Off[s_NextOffCheck] = s_Off[s_Off.Count - 1];
                s_Off.RemoveAt(s_Off.Count - 1);
                s_OffSet.Remove(renderer);
                Enqueue(renderer);
            }
            count = Mathf.Min(FullChecksPerFrame, s_Entries.Count);
            for (int check = 0; check < count && s_Entries.Count > 0; check++)
            {
                s_NextFullCheck = (s_NextFullCheck + 1) % s_Entries.Count;
                CheckState(s_Entries[s_NextFullCheck], true);
            }
        }

        private static void CheckState(Entry entry, bool full)
        {
#if UNITY_EDITOR
            if (full)
            {
                foreach (Part part in entry.Parts)
                {
                    // The report starts all objects of the mesh again, this one too.
                    if (ReportNewContent(part.Mesh)) return;
                }
            }
#endif
            if (!HasChanged(entry, full)) return;

            Leave(entry);
            foreach (Part part in entry.Parts) Enqueue(part.Renderer);
        }

        private static void JoinQueued()
        {
            if (s_Queue.Count == 0) return;

            s_Watch.Restart();
            while (s_Queue.Count > 0 && s_Watch.Elapsed.TotalMilliseconds < JoinMilliseconds)
            {
                MeshRenderer renderer = s_Queue.Dequeue();
                s_Queued.Remove(renderer);
#if UNITY_EDITOR
                if (renderer && renderer.TryGetComponent(out MeshFilter filter)) ReportNewContent(filter.sharedMesh);
#endif
                // An LOD group gives its result to all its renderers.
                if (renderer && !s_Owners.ContainsKey(renderer) && !s_Normal.ContainsKey(renderer)) Join(renderer);
            }
        }

        private static void Enqueue(MeshRenderer renderer)
        {
            if (!renderer) return;

            s_Normal.Remove(renderer);
            s_WaitForData.Remove(renderer);
            if (s_Queued.Add(renderer)) s_Queue.Enqueue(renderer);
        }

#if UNITY_EDITOR
        // A tool can fill a saved mesh again without an import, for example a road builder. The editor counts such changes
        // (EditorUtility.SetDirty). The report is the one of an import, so all users of the mesh take the new shape.
        private static bool ReportNewContent(Mesh mesh)
        {
            if (!mesh) return false;

            int count = UnityEditor.EditorUtility.GetDirtyCount(mesh);
            bool known = s_DirtyCounts.TryGetValue(mesh, out int last);
            if (known && last == count) return false;

            s_DirtyCounts[mesh] = count;
            // A save sets the count to 0 and changes nothing.
            if (!known || count == 0) return false;

            InstancePrototypeCompiler.InvalidateDependency(mesh);
            InstancePrototypeCompiler.NotifySourceAssetsChanged(new HashSet<EntityId> { mesh.GetEntityId() });
            return true;
        }

        private static void OnDataBuilt(Mesh mesh)
        {
            s_Found.Clear();
            foreach (MeshRenderer renderer in s_WaitForData)
            {
                if (!renderer) continue;

                // An LOD group waits for all meshes of its first level.
                if (GroupOf(renderer) || renderer.TryGetComponent(out MeshFilter filter) && filter.sharedMesh == mesh)
                {
                    s_Found.Add(renderer);
                }
            }
            foreach (MeshRenderer renderer in s_Found) Enqueue(renderer);
            s_Found.Clear();
        }
#endif

        // An import changed meshes, materials or shaders: the objects that use them start again.
        private static void OnAssetsChanged(ICollection<EntityId> ids)
        {
            ForgetTemplates(ids);
            s_Found.Clear();
            for (int index = s_Entries.Count - 1; index >= 0; index--)
            {
                Entry entry = s_Entries[index];
                if (!Uses(entry, ids)) continue;

                foreach (Part part in entry.Parts) s_Found.Add(part.Renderer);
                Leave(entry);
            }
            foreach (MeshRenderer renderer in s_Normal.Keys)
            {
                if (renderer && Uses(renderer, ids)) s_Found.Add(renderer);
            }
            foreach (MeshRenderer renderer in s_Found) Enqueue(renderer);
            s_Found.Clear();
        }

        private static bool Uses(Entry entry, ICollection<EntityId> ids)
        {
            foreach (Part part in entry.Parts)
            {
                if (part.Mesh && ids.Contains(part.Mesh.GetEntityId()) || Uses(part.Materials, ids)) return true;
            }
            return false;
        }

        private static bool Uses(MeshRenderer renderer, ICollection<EntityId> ids)
        {
            if (renderer.TryGetComponent(out MeshFilter filter) && filter.sharedMesh &&
                ids.Contains(filter.sharedMesh.GetEntityId())) return true;

            return Uses(renderer.sharedMaterials, ids);
        }

        private static bool Uses(Material[] materials, ICollection<EntityId> ids)
        {
            foreach (Material material in materials)
            {
                if (material && (ids.Contains(material.GetEntityId()) ||
                    material.shader && ids.Contains(material.shader.GetEntityId()))) return true;
            }
            return false;
        }

        /// <summary>
        /// A property of a material changed in the editor. Virtual geometry reads the values each frame, so only a change of
        /// the surface kind (transparent, masked, a keyword) matters.
        /// </summary>
        internal static void OnMaterialChanged(Material material)
        {
            if (!s_Running || !material) return;

            s_Found.Clear();
            for (int index = s_Entries.Count - 1; index >= 0; index--)
            {
                Entry entry = s_Entries[index];
                if (!Array.Exists(entry.Parts, part => Array.IndexOf(part.Materials, material) >= 0 &&
                    (VgMaterials.Issue(material) != null || VgMaterials.AnyMasked(part.Materials) != part.Masked))) continue;

                foreach (Part part in entry.Parts) s_Found.Add(part.Renderer);
                Leave(entry);
            }
            foreach (MeshRenderer renderer in s_Normal.Keys)
            {
                if (!renderer) continue;

                renderer.GetSharedMaterials(s_Materials);
                if (s_Materials.Contains(material)) s_Found.Add(renderer);
            }
            s_Materials.Clear();
            ForgetTemplates(new[] { material.GetEntityId() });
            foreach (MeshRenderer renderer in s_Found) Enqueue(renderer);
            s_Found.Clear();
        }

        /// <summary>
        /// Gives all source renderers back to Unity until the next frame renders, so a click in the Scene view finds them.
        /// </summary>
        internal static void Show()
        {
            foreach (Entry entry in s_Entries) Show(entry);
        }

        /// <summary>
        /// Gives these source renderers back to Unity until the next frame renders, so the editor can draw the outline of the
        /// selection.
        /// </summary>
        internal static void Show(MeshRenderer[] renderers)
        {
            foreach (MeshRenderer renderer in renderers)
            {
                if (renderer && s_Owners.TryGetValue(renderer, out Entry entry)) Show(entry);
            }
        }

        private static void Show(Entry entry)
        {
            if (entry.Joined && s_Shown.Add(entry)) SetSourcesOff(entry, false);
        }

        private static void HideShown()
        {
            foreach (Entry entry in s_Shown)
            {
                if (entry.Joined) SetSourcesOff(entry, true);
            }
            s_Shown.Clear();
        }
        #endregion
    }
}
