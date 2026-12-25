using UnityEditor;
using UnityEngine;

namespace LoogaSoft.Atmosphere.Editor
{
    /// <summary>
    /// Inspector of the sky of a scene: the profile, the time slider and the list of sky components.
    /// </summary>
    [CustomEditor(typeof(LoogaSky))]
    internal sealed class LoogaSkyEditor : UnityEditor.Editor
    {
        public override void OnInspectorGUI()
        {
            var sky = (LoogaSky)target;
            serializedObject.Update();
            SerializedProperty profile = serializedObject.FindProperty("_profile");
            EditorGUILayout.PropertyField(profile);
            if (GUILayout.Button(new GUIContent("Create Profile From Scene",
                    "Saves the values of the sky components of this scene as a new profile. The sky looks the same.")))
            {
                LoogaSkyProfile created = CreateProfileFromScene();
                if (created != null) profile.objectReferenceValue = created;
            }

            EditorGUILayout.Space();
            SerializedProperty hour = serializedObject.FindProperty("_hour");
            EditorGUILayout.PropertyField(hour, new GUIContent($"Time {FormatHour(hour.floatValue)}", hour.tooltip));
            EditorGUILayout.PropertyField(serializedObject.FindProperty("_day"));
            SerializedProperty mode = serializedObject.FindProperty("_timeMode");
            EditorGUILayout.PropertyField(mode);
            using (new EditorGUI.DisabledScope(mode.enumValueIndex != (int)LoogaSkyTimeMode.Running))
            {
                EditorGUILayout.PropertyField(serializedObject.FindProperty("_minutesPerDay"));
            }

            EditorGUILayout.PropertyField(serializedObject.FindProperty("_postProcessingPriority"));
            serializedObject.ApplyModifiedProperties();

            EditorGUILayout.Space();
            EditorGUILayout.LabelField("Sky Components", EditorStyles.boldLabel);
            DrawComponent("Sun", LoogaDirectionalLight.ActiveSun);
            DrawComponent("Atmosphere", LoogaSkyAtmosphere.Active);
            DrawComponent("Ambient", LoogaSkyLight.Active);
            DrawComponent("Fog", LoogaHeightFog.Active);
            DrawComponent("Clouds", LoogaCloudLayer.Active);
            if (LoogaSky.Active != sky && sky.isActiveAndEnabled)
            {
                EditorGUILayout.HelpBox("Another Looga Sky is active. The last enabled one renders.", MessageType.Warning);
            }
        }

        // Handles for the placed bodies in the Scene view. A drag moves the body over the sky.
        private void OnSceneGUI()
        {
            LoogaSkyProfile profile = ((LoogaSky)target).Profile;
            Camera camera = Camera.current;
            if (profile == null || camera == null || LoogaSky.Active != target) return;

            Vector3 eye = camera.transform.position;
            float distance = camera.nearClipPlane * 20f + 10f;
            foreach (LoogaSkyBodyView view in LoogaSkyState.Current.Bodies)
            {
                Vector3 position = eye + view.Direction * distance;
                if (Vector3.Dot(view.Direction, camera.transform.forward) <= 0f) continue;

                Handles.color = Color.yellow;
                Handles.DrawWireDisc(position, view.Direction, distance * Mathf.Tan(view.AngularRadius));
                Handles.Label(position, view.Body.name);
                if (view.Body.placement != LoogaSkyBodyPlacement.Placed) continue;

                EditorGUI.BeginChangeCheck();
                Vector3 moved = Handles.FreeMoveHandle(position, HandleUtility.GetHandleSize(position) * 0.15f, Vector3.zero,
                    Handles.SphereHandleCap);
                if (!EditorGUI.EndChangeCheck()) continue;

                Vector3 direction = (moved - eye).normalized;
                Undo.RecordObject(profile, "Move Sky Body");
                view.Body.elevation = Mathf.Asin(Mathf.Clamp(direction.y, -1f, 1f)) * Mathf.Rad2Deg;
                view.Body.azimuth = Mathf.Repeat(Mathf.Atan2(direction.x, direction.z) * Mathf.Rad2Deg, 360f);
                EditorUtility.SetDirty(profile);
                profile.NotifyChanged();
                return;
            }
        }

        /// <summary>Formats an hour of the day, for example 6.5 as 06:30.</summary>
        internal static string FormatHour(float hour)
        {
            int minutes = Mathf.RoundToInt(hour * 60f);
            return $"{minutes / 60:00}:{minutes % 60:00}";
        }

        /// <summary>
        /// Creates a profile that holds the values of the active sky components, with the sun at its place at 12:00.
        /// </summary>
        internal static LoogaSkyProfile CreateProfileFromScene()
        {
            string path = EditorUtility.SaveFilePanelInProject("Create Sky Profile", "Looga Sky Profile", "asset",
                "Choose a place for the sky profile.");
            if (string.IsNullOrEmpty(path)) return null;

            var profile = CreateInstance<LoogaSkyProfile>();
            LoogaSky.CaptureScene(profile);
            AssetDatabase.CreateAsset(profile, path);
            return profile;
        }

        // A module without a component is off and costs nothing.
        private static void DrawComponent(string label, MonoBehaviour component)
        {
            using (new EditorGUI.DisabledScope(true))
            {
                EditorGUILayout.ObjectField(label, component, typeof(MonoBehaviour), true);
            }
        }
    }
}
