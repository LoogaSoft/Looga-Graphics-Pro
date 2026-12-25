using System.Reflection;
using UnityEditor;
using UnityEngine;

namespace LoogaSoft.Atmosphere.Editor
{
    /// <summary>
    /// Draws a sky profile value: a tick box that says whether the profile sets it, then the value.
    /// </summary>
    [CustomPropertyDrawer(typeof(LoogaSkyParameter), true)]
    internal sealed class LoogaSkyParameterDrawer : PropertyDrawer
    {
        private const float ToggleWidth = 18f;

        public override void OnGUI(Rect position, SerializedProperty property, GUIContent label)
        {
            SerializedProperty isSet = property.FindPropertyRelative("_isSet");
            SerializedProperty value = property.FindPropertyRelative("_value");
            label = EditorGUI.BeginProperty(position, label, property);

            var toggle = new Rect(position.x, position.y, ToggleWidth, position.height);
            isSet.boolValue = EditorGUI.Toggle(toggle, isSet.boolValue);

            var field = new Rect(position.x + ToggleWidth, position.y, position.width - ToggleWidth, position.height);
            float labelWidth = EditorGUIUtility.labelWidth;
            EditorGUIUtility.labelWidth = labelWidth - ToggleWidth;
            using (new EditorGUI.DisabledScope(!isSet.boolValue))
            {
                DrawValue(field, value, label);
            }

            EditorGUIUtility.labelWidth = labelWidth;
            EditorGUI.EndProperty();
        }

        private void DrawValue(Rect position, SerializedProperty value, GUIContent label)
        {
            EditorGUI.BeginChangeCheck();
            if (value.propertyType == SerializedPropertyType.Color)
            {
                bool hdr = fieldInfo.FieldType == typeof(LoogaSkyHdrColor);
                Color color = EditorGUI.ColorField(position, label, value.colorValue, true, false, hdr);
                if (EditorGUI.EndChangeCheck()) value.colorValue = color;
                return;
            }

            var limits = fieldInfo.GetCustomAttribute<LoogaSkyLimitsAttribute>();
            bool slider = limits != null && !float.IsInfinity(limits.Max);
            float number = slider ? EditorGUI.Slider(position, label, value.floatValue, limits.Min, limits.Max) :
                EditorGUI.FloatField(position, label, value.floatValue);
            if (EditorGUI.EndChangeCheck())
            {
                value.floatValue = limits != null ? Mathf.Max(number, limits.Min) : number;
            }
        }
    }
}
