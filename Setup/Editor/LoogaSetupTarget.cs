using System;
using System.Collections.Generic;
using System.Linq;
using UnityEditor;
using UnityEditor.SceneManagement;
using UnityEngine;
using UnityEngine.Rendering;
using UnityEngine.Rendering.Universal;
using UnityEngine.SceneManagement;

namespace LoogaSoft.Setup.Editor
{
    /// <summary>
    /// What the setup changes: the URP asset of the active quality level with its default renderer, and the active scene.
    /// </summary>
    public sealed class LoogaSetupTarget
    {
        /// <summary>The folder for the assets that the setup makes.</summary>
        public const string AssetFolder = "Assets/Settings";

        // The place of each feature in the renderer. A new feature goes before the first one with a higher place.
        private static readonly Dictionary<Type, int> Places = new();

        public LoogaSetupTarget()
        {
            Pipeline = GraphicsSettings.currentRenderPipeline as UniversalRenderPipelineAsset;
            Scene = SceneManager.GetActiveScene();
            if (!Pipeline) return;

            var pipeline = new SerializedObject(Pipeline);
            SerializedProperty renderers = pipeline.FindProperty("m_RendererDataList");
            int index = pipeline.FindProperty("m_DefaultRendererIndex").intValue;
            if (index >= 0 && index < renderers.arraySize)
            {
                Renderer = renderers.GetArrayElementAtIndex(index).objectReferenceValue as UniversalRendererData;
            }
        }

        /// <summary>The active URP asset, or null.</summary>
        public UniversalRenderPipelineAsset Pipeline { get; }

        /// <summary>The default renderer of the URP asset, or null when it is no universal renderer.</summary>
        public UniversalRendererData Renderer { get; }

        public Scene Scene { get; }

        #region Assets
        /// <summary>Sets one serialized value of an asset and saves the asset.</summary>
        public static void SetValue(UnityEngine.Object asset, string property, int value)
        {
            var serialized = new SerializedObject(asset);
            SerializedProperty found = serialized.FindProperty(property);
            if (found == null) throw new InvalidOperationException($"{asset.name} has no setting {property}.");

            if (found.propertyType == SerializedPropertyType.Boolean) found.boolValue = value != 0;
            else found.intValue = value;
            serialized.ApplyModifiedProperties();
            AssetDatabase.SaveAssetIfDirty(asset);
        }

        /// <summary>Makes an asset in <see cref="AssetFolder"/> with a name that is free.</summary>
        public static void CreateAsset(UnityEngine.Object asset, string name)
        {
            if (!AssetDatabase.IsValidFolder(AssetFolder)) AssetDatabase.CreateFolder("Assets", "Settings");
            AssetDatabase.CreateAsset(asset, AssetDatabase.GenerateUniqueAssetPath($"{AssetFolder}/{name}.asset"));
        }
        #endregion

        #region Renderer Features
        /// <summary>
        /// The item of a renderer feature: it adds the feature with its default settings, and never changes the settings of a
        /// feature that is there.
        /// </summary>
        /// <param name="place">The place in the renderer, from low to high.</param>
        public static LoogaSetupItem CreateFeatureItem(Type type, int place, string name, string use)
        {
            Places[type] = place;
            return new LoogaSetupItem(LoogaSetupSection.Renderer, place, name, $"Add the renderer feature {name}",
                target =>
                {
                    ScriptableRendererFeature feature = target.FindFeature(type);
                    if (!feature) return LoogaSetupStatus.Missing(use);
                    return feature.isActive ? LoogaSetupStatus.Done(use) : LoogaSetupStatus.Choice("Turned off in the renderer. " + use);
                },
                target => target.EnableFeature(type, name))
            {
                NeedsRenderer = true,
                ChoiceButton = "Turn On"
            };
        }

        public ScriptableRendererFeature FindFeature(Type type)
        {
            return Renderer ? Renderer.rendererFeatures.Find(feature => feature && feature.GetType() == type) : null;
        }

        /// <summary>Turns a feature on, and adds it first when it is not there.</summary>
        public void EnableFeature(Type type, string name)
        {
            ScriptableRendererFeature feature = FindFeature(type);
            if (feature)
            {
                SetFeatureActive(feature, true);
                return;
            }

            Undo.RegisterCompleteObjectUndo(Renderer, "Add " + name);
            feature = (ScriptableRendererFeature)ScriptableObject.CreateInstance(type);
            feature.name = name;
            Undo.RegisterCreatedObjectUndo(feature, "Add " + name);
            AssetDatabase.AddObjectToAsset(feature, Renderer);
            List<ScriptableRendererFeature> features = Renderer.rendererFeatures.ToList();
            int next = features.FindIndex(other => other && GetPlace(other) > GetPlace(feature));
            features.Insert(next < 0 ? features.Count : next, feature);
            SetFeatures(features);
        }

        public void SetFeatureActive(ScriptableRendererFeature feature, bool active)
        {
            Undo.RecordObject(feature, active ? "Turn On Feature" : "Turn Off Feature");
            feature.SetActive(active);
            EditorUtility.SetDirty(feature);
            Renderer.SetDirty();
            EditorUtility.SetDirty(Renderer);
            AssetDatabase.SaveAssetIfDirty(Renderer);
        }

        /// <summary>Moves a feature directly below another one.</summary>
        public void MoveBelow(ScriptableRendererFeature feature, ScriptableRendererFeature upper)
        {
            Undo.RegisterCompleteObjectUndo(Renderer, "Move " + feature.name);
            List<ScriptableRendererFeature> features = Renderer.rendererFeatures.ToList();
            features.Remove(feature);
            features.Insert(features.IndexOf(upper) + 1, feature);
            SetFeatures(features);
        }

        private static int GetPlace(ScriptableRendererFeature feature)
        {
            return Places.TryGetValue(feature.GetType(), out int place) ? place : 0;
        }

        // The renderer keeps the file ids of its features in a second list, in the same order.
        private void SetFeatures(List<ScriptableRendererFeature> features)
        {
            var serialized = new SerializedObject(Renderer);
            SerializedProperty list = serialized.FindProperty("m_RendererFeatures");
            SerializedProperty map = serialized.FindProperty("m_RendererFeatureMap");
            list.arraySize = map.arraySize = features.Count;
            for (int index = 0; index < features.Count; index++)
            {
                long id = 0;
                if (features[index]) AssetDatabase.TryGetGUIDAndLocalFileIdentifier(features[index], out _, out id);
                list.GetArrayElementAtIndex(index).objectReferenceValue = features[index];
                map.GetArrayElementAtIndex(index).longValue = id;
            }
            serialized.ApplyModifiedProperties();
            Renderer.SetDirty();
            EditorUtility.SetDirty(Renderer);
            AssetDatabase.SaveAssetIfDirty(Renderer);
        }
        #endregion

        #region Scene
        /// <summary>The first active component of the scene, or null.</summary>
        public T Find<T>() where T : Component
        {
            return FindAll<T>().FirstOrDefault();
        }

        /// <summary>The active components of the scene.</summary>
        public IEnumerable<T> FindAll<T>() where T : Component
        {
            return Scene.IsValid() && Scene.isLoaded
                ? Scene.GetRootGameObjects().SelectMany(root => root.GetComponentsInChildren<T>())
                : Enumerable.Empty<T>();
        }

        /// <summary>Makes an object in the scene, with undo.</summary>
        public GameObject CreateObject(string name)
        {
            var created = new GameObject(name);
            SceneManager.MoveGameObjectToScene(created, Scene);
            Undo.RegisterCreatedObjectUndo(created, "Create " + name);
            return created;
        }

        public void MarkSceneChanged()
        {
            EditorSceneManager.MarkSceneDirty(Scene);
        }
        #endregion
    }
}
