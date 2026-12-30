using System.Collections.Generic;
using LoogaSoft.Instancing;
using UnityEditor;
using UnityEditor.Build;
using UnityEditor.Build.Reporting;
using UnityEditor.SceneManagement;
using UnityEngine;
using UnityEngine.Rendering;
using UnityEngine.SceneManagement;

namespace LoogaSoft.VirtualGeometry.Editor
{
    /// <summary>
    /// The editor part of <see cref="VgPlacedObjects"/>: edits reach the placed objects at once, a click in the Scene view
    /// finds them, a selected object has its outline, and static batching leaves them alone.
    /// </summary>
    [InitializeOnLoad]
    internal static class VgPlacedObjectsEditor
    {
        private static MeshRenderer[] s_Selected = System.Array.Empty<MeshRenderer>();

        static VgPlacedObjectsEditor()
        {
            ObjectChangeEvents.changesPublished += OnChangesPublished;
            EditorSceneManager.sceneOpened += (_, _) => VgPlacedObjects.FindAll();
            SceneView.beforeSceneGui += OnBeforeSceneGui;
            Selection.selectionChanged += OnSelectionChanged;
            RenderPipelineManager.endContextRendering += OnEndContext;
        }

        private static void OnSelectionChanged()
        {
            s_Selected = Selection.GetFiltered<MeshRenderer>(SelectionMode.Deep | SelectionMode.ExcludePrefab);
        }

        // The editor draws the outline of the selection after the Scene view camera, and only of renderers that Unity draws.
        private static void OnEndContext(ScriptableRenderContext context, List<Camera> cameras)
        {
            if (s_Selected.Length == 0) return;

            foreach (Camera camera in cameras)
            {
                if (camera.cameraType != CameraType.SceneView) continue;

                VgPlacedObjects.Show(s_Selected);
                return;
            }
        }

        // The picking of the editor sees only renderers that Unity draws.
        private static void OnBeforeSceneGui(SceneView view)
        {
            switch (Event.current.type)
            {
                case EventType.MouseDown:
                case EventType.MouseUp:
                case EventType.MouseDrag:
                case EventType.DragUpdated:
                case EventType.DragPerform:
                case EventType.ContextClick:
                    VgPlacedObjects.Show();
                    break;
            }
        }

        private static void OnChangesPublished(ref ObjectChangeEventStream stream)
        {
            if (Application.isPlaying) return;

            for (int index = 0; index < stream.length; index++)
            {
                switch (stream.GetEventType(index))
                {
                    case ObjectChangeKind.CreateGameObjectHierarchy:
                        stream.GetCreateGameObjectHierarchyEvent(index, out CreateGameObjectHierarchyEventArgs created);
                        Check(EntityIdValues.ChangedObject(created));
                        break;
                    case ObjectChangeKind.ChangeGameObjectStructureHierarchy:
                        stream.GetChangeGameObjectStructureHierarchyEvent(index,
                            out ChangeGameObjectStructureHierarchyEventArgs hierarchy);
                        Check(EntityIdValues.ChangedObject(hierarchy), true);
                        break;
                    case ObjectChangeKind.ChangeGameObjectStructure:
                        stream.GetChangeGameObjectStructureEvent(index, out ChangeGameObjectStructureEventArgs structure);
                        Check(EntityIdValues.ChangedObject(structure), true);
                        break;
                    case ObjectChangeKind.ChangeGameObjectParent:
                        stream.GetChangeGameObjectParentEvent(index, out ChangeGameObjectParentEventArgs parent);
                        Check(EntityIdValues.ChangedObject(parent));
                        break;
                    case ObjectChangeKind.ChangeGameObjectOrComponentProperties:
                        stream.GetChangeGameObjectOrComponentPropertiesEvent(index,
                            out ChangeGameObjectOrComponentPropertiesEventArgs properties);
                        Check(EntityIdValues.ChangedObject(properties));
                        break;
                    case ObjectChangeKind.ChangeAssetObjectProperties:
                        stream.GetChangeAssetObjectPropertiesEvent(index, out ChangeAssetObjectPropertiesEventArgs asset);
                        VgPlacedObjects.OnMaterialChanged(ChangedAsset(asset) as Material);
                        break;
                }
            }
        }

        private static Object ChangedAsset(in ChangeAssetObjectPropertiesEventArgs change)
        {
#if UNITY_6000_7_OR_NEWER
            return EditorUtility.EntityIdToObject(change.entityId);
#else
            return EditorUtility.InstanceIDToObject(change.instanceId);
#endif
        }

        // again: the change can be a component that the state check does not see.
        private static void Check(Object changed, bool again = false)
        {
            switch (changed)
            {
                // The scan of the transforms sees each move.
                case Transform:
                    break;
                case GameObject gameObject:
                    VgPlacedObjects.Add(gameObject, again);
                    break;
                case MeshRenderer or MeshFilter:
                    VgPlacedObjects.Add(((Component)changed).gameObject, again);
                    break;
                case LODGroup or InstanceVirtualGeometry:
                    VgPlacedObjects.Add(((Component)changed).gameObject, true);
                    break;
            }
        }
    }

    /// <summary>
    /// Clears Batching Static on the objects that virtual geometry draws, in the built copy of a scene and at the start of
    /// Play mode. Static batching merges meshes, and a merged mesh has no virtual geometry.
    /// </summary>
    internal sealed class VgPlacedObjectsBuild : IProcessSceneWithReport, IPreprocessBuildWithReport
    {
        // Before the other scene steps, which can read the flag.
        public int callbackOrder => -100;

        public void OnPreprocessBuild(BuildReport report)
        {
            VgPlacedObjects.Stop();
        }

        public void OnProcessScene(Scene scene, BuildReport report)
        {
            if (!VgInstancingSink.DrawsPlacedObjects) return;

            foreach (GameObject root in scene.GetRootGameObjects())
            {
                foreach (MeshRenderer renderer in root.GetComponentsInChildren<MeshRenderer>(true))
                {
                    StaticEditorFlags flags = GameObjectUtility.GetStaticEditorFlags(renderer.gameObject);
                    if ((flags & StaticEditorFlags.BatchingStatic) == 0 || !CanDraw(renderer)) continue;

                    GameObjectUtility.SetStaticEditorFlags(renderer.gameObject, flags & ~StaticEditorFlags.BatchingStatic);
                }
            }
        }

        private static bool CanDraw(MeshRenderer renderer)
        {
            Mesh mesh = renderer.TryGetComponent(out MeshFilter filter) ? filter.sharedMesh : null;
            Material[] materials = renderer.sharedMaterials;
            if (!mesh || VgMeshRule.Check(mesh, VgMaterials.AnyMasked(materials)) != null) return false;

            foreach (Material material in materials)
            {
                if (VgMaterials.Issue(material) != null) return false;
            }
            return materials.Length > 0;
        }
    }
}
