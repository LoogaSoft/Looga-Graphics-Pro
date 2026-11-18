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
                    serializedObject.FindProperty("_deferredDepthPrepass"),
                    new GUIContent("Deferred Depth Prepass"));
                EditorGUILayout.PropertyField(
                    serializedObject.FindProperty("_halfResolutionResolve"),
                    new GUIContent("Half Resolution Resolve"));
            });

            serializedObject.ApplyModifiedProperties();
        }
    }
}
