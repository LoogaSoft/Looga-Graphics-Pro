using System.Collections.Generic;
using UnityEditor;
using UnityEditor.Build;
using UnityEditor.Build.Reporting;
using UnityEditor.SceneManagement;
using UnityEngine;

namespace LoogaSoft.Shadows.Editor
{
    /// <summary>
    /// Save guards of the automatic caster tracking in Edit mode. The tracking sets staticShadowCaster on resting scene
    /// renderers, and Unity saves that value. These guards keep the marks out of every saved file:
    /// - Scene saves and asset saves: the marks are removed before the save and set again after it.
    /// - Script reloads, the Play mode start and the editor quit: the tracking stops and restores the renderers first.
    /// - Player builds: the tracking stops, and it does not start while a player builds.
    /// - An inspector change on a marked prefab instance records the mark as an override: the guard reverts it.
    /// - A duplicate or a paste of a marked renderer copies the mark: the guard clears it on the copy.
    /// New and changed renderers also join the tracking here, because Edit mode has no scene load.
    /// </summary>
    [InitializeOnLoad]
    internal static class LoogaShadowCasterTrackingEditorGuards
    {
        private const string StaticShadowCasterProperty = "m_StaticShadowCaster";

        private static readonly List<MeshRenderer> s_Renderers = new();

        static LoogaShadowCasterTrackingEditorGuards()
        {
            EditorSceneManager.sceneSaving += OnSceneSaving;
            EditorSceneManager.sceneSaved += OnSceneSaved;
            EditorSceneManager.sceneOpened += OnSceneOpened;
            AssemblyReloadEvents.beforeAssemblyReload += LoogaShadowCasterTracking.Release;
            EditorApplication.quitting += LoogaShadowCasterTracking.Release;
            ObjectChangeEvents.changesPublished += OnChangesPublished;
            LoogaShadowCasterTracking.EditModeSaveGuards = true;
        }

        /// <summary>Removes the marks and their prefab overrides before a save. The next update sets the marks again.</summary>
        internal static void SuspendForSave()
        {
            LoogaShadowRendererSource source = LoogaShadowCasterTracking.Source;
            if (source == null)
                return;

            s_Renderers.Clear();
            source.GetStaticMarked(s_Renderers);
            foreach (MeshRenderer renderer in s_Renderers)
            {
                RevertMarkOverride(renderer);
            }

            s_Renderers.Clear();
            source.SuspendStaticMarks();
        }

        private static void OnSceneSaving(UnityEngine.SceneManagement.Scene scene, string path)
        {
            SuspendForSave();
        }

        private static void OnSceneSaved(UnityEngine.SceneManagement.Scene scene)
        {
            LoogaShadowCasterTracking.ResumeStaticMarks();
        }

        private static void OnSceneOpened(UnityEngine.SceneManagement.Scene scene, OpenSceneMode mode)
        {
            if (!Application.isPlaying)
                LoogaShadowCasterTracking.Source?.TrackScenes();
        }

        // An Edit mode change: new renderers join the tracking, and the guards remove copied marks and mark overrides.
        private static void OnChangesPublished(ref ObjectChangeEventStream stream)
        {
            LoogaShadowRendererSource source = LoogaShadowCasterTracking.Source;
            if (source == null || Application.isPlaying)
                return;

            for (int index = 0; index < stream.length; index++)
            {
                switch (stream.GetEventType(index))
                {
                    case ObjectChangeKind.CreateGameObjectHierarchy:
                        stream.GetCreateGameObjectHierarchyEvent(index, out CreateGameObjectHierarchyEventArgs created);
                        AddHierarchy(source, EditorUtility.EntityIdToObject(created.instanceId) as GameObject, true);
                        break;
                    case ObjectChangeKind.ChangeGameObjectStructureHierarchy:
                        stream.GetChangeGameObjectStructureHierarchyEvent(index,
                            out ChangeGameObjectStructureHierarchyEventArgs hierarchy);
                        AddHierarchy(source, EditorUtility.EntityIdToObject(hierarchy.instanceId) as GameObject, false);
                        break;
                    case ObjectChangeKind.ChangeGameObjectStructure:
                        stream.GetChangeGameObjectStructureEvent(index, out ChangeGameObjectStructureEventArgs structure);
                        AddHierarchy(source, EditorUtility.EntityIdToObject(structure.instanceId) as GameObject, false);
                        break;
                    case ObjectChangeKind.ChangeGameObjectOrComponentProperties:
                        stream.GetChangeGameObjectOrComponentPropertiesEvent(index,
                            out ChangeGameObjectOrComponentPropertiesEventArgs properties);
                        OnPropertiesChanged(source, EditorUtility.EntityIdToObject(properties.instanceId));
                        break;
                }
            }
        }

        private static void OnPropertiesChanged(LoogaShadowRendererSource source, Object changed)
        {
            if (changed is MeshRenderer renderer)
            {
                // The recorded override goes, and the value is the prefab's. The state poll of the source sets the mark
                // again some frames later: a mark set now would be recorded again when Unity flushes the Undo record of
                // the change.
                if (source.IsStaticMarked(renderer))
                {
                    RevertMarkOverride(renderer);
                }

                // For example, shadows On again on a renderer with shadows Off.
                source.Track(renderer);
            }
            else if (changed is GameObject gameObject)
            {
                // For example, an object that became active.
                AddHierarchy(source, gameObject, false);
            }
        }

        // Tracks the renderers of a hierarchy. created: a new hierarchy, which can hold copies of marked renderers.
        private static void AddHierarchy(LoogaShadowRendererSource source, GameObject root, bool created)
        {
            if (root == null)
                return;

            root.GetComponentsInChildren(true, s_Renderers);
            foreach (MeshRenderer renderer in s_Renderers)
            {
                // A copy of a prefab instance takes the value of its prefab and overrides, never the mark.
                if (created && !PrefabUtility.IsPartOfPrefabInstance(renderer))
                {
                    source.ClearCopiedMark(renderer);
                }

                source.Track(renderer);
            }

            s_Renderers.Clear();
        }

        // An inspector change of a prefab instance writes every property of the renderer, so the mark becomes an
        // override. A marked renderer's own value is false: the override goes, or it becomes false when the prefab
        // has true. The modification list shows the change at once (SerializedProperty.prefabOverride only on a later
        // update), and this edit records no Undo. Returns true when it changed the overrides.
        private static bool RevertMarkOverride(MeshRenderer renderer)
        {
            if (!PrefabUtility.IsPartOfPrefabInstance(renderer))
                return false;

            GameObject root = PrefabUtility.GetOutermostPrefabInstanceRoot(renderer);
            var source = PrefabUtility.GetCorrespondingObjectFromSource(renderer) as Renderer;
            PropertyModification[] modifications = PrefabUtility.GetPropertyModifications(root);
            if (source == null || modifications == null)
                return false;

            int index = System.Array.FindIndex(modifications, modification =>
                modification.target == source && modification.propertyPath == StaticShadowCasterProperty);
            if (index < 0 || modifications[index].value == "0")
                return false;

            if (source.staticShadowCaster)
            {
                modifications[index].value = "0";
            }
            else
            {
                ArrayUtility.RemoveAt(ref modifications, index);
            }

            PrefabUtility.SetPropertyModifications(root, modifications);
            return true;
        }

        // Asset saves (AssetDatabase.SaveAssets, prefab saves, scene saves): the marks are removed first and come
        // back on the next editor update.
        internal sealed class SaveProcessor : AssetModificationProcessor
        {
            private static string[] OnWillSaveAssets(string[] paths)
            {
                if (LoogaShadowCasterTracking.Source != null)
                {
                    SuspendForSave();
                    EditorApplication.delayCall += LoogaShadowCasterTracking.ResumeStaticMarks;
                }

                return paths;
            }
        }

        // A build loads the build scenes in the editor: the tracking must not mark their renderers.
        internal sealed class BuildProcessor : IPreprocessBuildWithReport
        {
            public int callbackOrder => int.MinValue;

            public void OnPreprocessBuild(BuildReport report)
            {
                LoogaShadowCasterTracking.Release();
            }
        }
    }
}
