using UnityEditor;
using UnityEngine;

namespace LoogaSoft.Shadows.Editor
{
    [CustomEditor(typeof(LoogaShadowRendererFeature))]
    internal sealed class LoogaShadowRendererFeatureEditor : LoogaShadowEditorBase
    {
        public override void OnInspectorGUI()
        {
            serializedObject.Update();
            DrawLoogaSoftHeader();

            LoogaShadowSettingsEditorUtility.Draw(
                serializedObject,
                "_settings",
                "LoogaShadowRendererFeature");

            DrawSection("Performance", "LoogaShadowRendererFeature.Performance", true, () =>
            {
                EditorGUILayout.PropertyField(
                    serializedObject.FindProperty("_virtualShadowPages"),
                    new GUIContent("Virtual Shadow Pages"));
                EditorGUILayout.PropertyField(
                    serializedObject.FindProperty("_deferredDepthPrepass"),
                    new GUIContent("Deferred Depth Prepass"));
                EditorGUILayout.PropertyField(
                    serializedObject.FindProperty("_halfResolutionResolve"),
                    new GUIContent("Half Resolution Resolve"));
                SerializedProperty tracking = serializedObject.FindProperty("_automaticCasterTracking");
                EditorGUILayout.PropertyField(tracking, new GUIContent("Automatic Caster Tracking"));
                using (new EditorGUI.DisabledScope(!tracking.boolValue))
                {
                    EditorGUILayout.PropertyField(
                        serializedObject.FindProperty("_casterCullLayer"),
                        new GUIContent("Caster Cull Layer"));
                }
                EditorGUILayout.PropertyField(
                    serializedObject.FindProperty("_windCasterCacheDistance"),
                    new GUIContent("Wind Caster Cache Distance"));
            });

            serializedObject.ApplyModifiedProperties();
        }
    }
}
