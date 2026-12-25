using System.Linq;
using UnityEditor;
using UnityEngine;

namespace LoogaSoft.Atmosphere.Editor
{
    /// <summary>
    /// Inspector of a sky profile: the sun path, one row of buttons for the base and the time keys, and one row for the
    /// modules.
    /// </summary>
    [CustomEditor(typeof(LoogaSkyProfile))]
    internal sealed class LoogaSkyProfileEditor : UnityEditor.Editor
    {
        private static readonly string[] ModuleNames = { "Sun", "Air", "Fog", "Ambient", "Clouds", "Flat Clouds", "Stars", "Post" };
        private static readonly string[] ModulePaths = 
        {
            "sun", "atmosphere", "fog", "ambient", "volumetricClouds", "clouds", "stars"
        };

        private static readonly string[] PageNames = { "Light And Weather", "Bodies" };

        private readonly LoogaSkyBodiesEditor _bodies = new LoogaSkyBodiesEditor();
        private int _page;
        // -1 = the base values.
        private int _keyIndex = -1;
        private int _module;

        public override void OnInspectorGUI()
        {
            serializedObject.Update();
            DrawSun();
            EditorGUILayout.Space();
            _page = GUILayout.Toolbar(_page, PageNames);
            EditorGUILayout.Space();
            if (_page == 1)
            {
                _bodies.Draw(serializedObject);
                serializedObject.ApplyModifiedProperties();
                return;
            }

            DrawKeyRow();
            SerializedProperty keys = serializedObject.FindProperty("_timeKeys");
            _keyIndex = Mathf.Min(_keyIndex, keys.arraySize - 1);
            SerializedProperty key = _keyIndex >= 0 ? keys.GetArrayElementAtIndex(_keyIndex) : null;
            if (key != null && !DrawKeyHeader(keys, key))
            {
                serializedObject.ApplyModifiedProperties();
                return;
            }

            EditorGUILayout.Space();
            _module = GUILayout.Toolbar(_module, ModuleNames);
            EditorGUILayout.Space(2f);
            if (_module < ModulePaths.Length)
            {
                DrawModule(ModulePaths[_module], key);
                if (ModulePaths[_module] == "stars" && key == null) DrawStarField();
                if (ModulePaths[_module] == "volumetricClouds" && key == null) DrawCloudField();
            }
            else
            {
                DrawPostProcessing(key);
            }

            serializedObject.ApplyModifiedProperties();
        }

        private void DrawSun()
        {
            SerializedProperty follows = serializedObject.FindProperty("_sunFollowsTime");
            EditorGUILayout.PropertyField(follows);
            using (new EditorGUI.DisabledScope(!follows.boolValue))
            {
                EditorGUILayout.PropertyField(serializedObject.FindProperty("_noonElevation"));
                EditorGUILayout.PropertyField(serializedObject.FindProperty("_noonAzimuth"));
            }
        }

        private void DrawKeyRow()
        {
            SerializedProperty keys = serializedObject.FindProperty("_timeKeys");
            string[] names = Enumerable.Range(0, keys.arraySize).Select(index => GetKeyLabel(keys.GetArrayElementAtIndex(index)))
                .Prepend("Base").ToArray();
            using (new EditorGUILayout.HorizontalScope())
            {
                _keyIndex = GUILayout.Toolbar(_keyIndex + 1, names) - 1;
                if (GUILayout.Button(new GUIContent("+", "Add a time key"), GUILayout.Width(24f)))
                {
                    AddKey();
                }
            }
        }

        private void AddKey()
        {
            // A new key starts with no set value. The list would copy the last key, so the object adds it.
            serializedObject.ApplyModifiedProperties();
            var profile = (LoogaSkyProfile)target;
            Undo.RecordObject(profile, "Add Sky Time Key");
            profile.TimeKeys.Add(new LoogaSkyTimeKey());
            EditorUtility.SetDirty(profile);
            serializedObject.Update();
            _keyIndex = profile.TimeKeys.Count - 1;
        }

        // Returns false when the key was removed.
        private bool DrawKeyHeader(SerializedProperty keys, SerializedProperty key)
        {
            using (new EditorGUILayout.HorizontalScope())
            {
                EditorGUILayout.PropertyField(key.FindPropertyRelative("name"), new GUIContent("Time Key"));
                if (GUILayout.Button("Remove", GUILayout.Width(64f)))
                {
                    keys.DeleteArrayElementAtIndex(_keyIndex);
                    _keyIndex = -1;
                    return false;
                }
            }

            EditorGUILayout.PropertyField(key.FindPropertyRelative("hour"));
            EditorGUILayout.HelpBox("Tick only the values that change at this time. The others stay at the base.",
                MessageType.None);
            return true;
        }

        private void DrawModule(string path, SerializedProperty key)
        {
            SerializedProperty baseModule = serializedObject.FindProperty("_baseSettings").FindPropertyRelative(path);
            SerializedProperty module = key != null ? key.FindPropertyRelative("settings").FindPropertyRelative(path) : baseModule;
            SerializedProperty value = module.Copy();
            SerializedProperty end = module.GetEndProperty();
            if (!value.NextVisible(true)) return;

            while (!SerializedProperty.EqualContents(value, end))
            {
                EditorGUILayout.PropertyField(value, true);
                if (key != null) SetMissingBase(value, baseModule.FindPropertyRelative(value.name));
                if (!value.NextVisible(false)) break;
            }
        }

        // These values create the stars. They are the same at every time of day.
        private void DrawStarField()
        {
            EditorGUILayout.Space();
            EditorGUILayout.PropertyField(serializedObject.FindProperty("_starCount"));
            EditorGUILayout.PropertyField(serializedObject.FindProperty("_starSeed"));
            EditorGUILayout.PropertyField(serializedObject.FindProperty("_starSize"));
            EditorGUILayout.PropertyField(serializedObject.FindProperty("_starBandTexture"));
        }

        // Place, size and wind of the clouds. They are the same at every time of day.
        private void DrawCloudField()
        {
            EditorGUILayout.Space();
            SerializedProperty field = serializedObject.FindProperty("_cloudField");
            SerializedProperty value = field.Copy();
            SerializedProperty end = field.GetEndProperty();
            for (bool more = value.NextVisible(true); more && !SerializedProperty.EqualContents(value, end); more = value.NextVisible(false))
            {
                EditorGUILayout.PropertyField(value, true);
            }
        }

        // A key needs a base value to come back to.
        private static void SetMissingBase(SerializedProperty value, SerializedProperty baseValue)
        {
            SerializedProperty baseIsSet = baseValue.FindPropertyRelative("_isSet");
            if (value.FindPropertyRelative("_isSet").boolValue && !baseIsSet.boolValue)
            {
                baseIsSet.boolValue = true;
            }
        }

        private void DrawPostProcessing(SerializedProperty key)
        {
            EditorGUILayout.PropertyField(key != null ? key.FindPropertyRelative("postProcessing") :
                serializedObject.FindProperty("_basePostProcessing"), new GUIContent("Post Processing Profile"));
            EditorGUILayout.HelpBox("A URP Volume profile, for example with the exposure range. A time key changes only " +
                "values that the base profile also overrides.", MessageType.None);
        }

        private static string GetKeyLabel(SerializedProperty key)
        {
            float hour = key.FindPropertyRelative("hour").floatValue;
            return $"{key.FindPropertyRelative("name").stringValue} {LoogaSkyEditor.FormatHour(hour)}";
        }
    }
}
