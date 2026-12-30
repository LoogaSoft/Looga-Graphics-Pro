using LoogaSoft.Instancing;
using UnityEditor;
using UnityEngine;

namespace LoogaSoft.GraphicsOptions.Editor
{
    /// <summary>
    /// Shows a setting read-only while the start quality of the quality table gives its value, with a button to the table. Without a start
    /// quality it is a normal field.
    /// </summary>
    [CustomPropertyDrawer(typeof(GraphicsOptionFieldAttribute))]
    internal sealed class GraphicsOptionFieldDrawer : PropertyDrawer
    {
        private const float ButtonWidth = 20f;

        private static GUIContent s_button;

        public override void OnGUI(Rect position, SerializedProperty property, GUIContent label)
        {
            LoogaGraphicsOption option = LoogaGraphicsOptions.Find(((GraphicsOptionFieldAttribute)attribute).OptionId);
            if (option == null || !option.TryGetStartLevel(LoogaGraphicsOptions.Table, out int level))
            {
                EditorGUI.PropertyField(position, property, label, true);
                return;
            }

            // At the end of the name. A field without a name, for example the switch of a section, has no place for it.
            if (position.width > EditorGUIUtility.labelWidth + ButtonWidth)
            {
                s_button ??= new GUIContent(EditorGUIUtility.IconContent("d_SettingsIcon").image);
                s_button.tooltip = $"Set in Graphics Options. {option.Name} is {option.Levels[level]} in the start quality.";
                var button = new Rect(position.x + EditorGUIUtility.labelWidth - ButtonWidth, position.y, ButtonWidth, EditorGUIUtility.singleLineHeight);
                if (GUI.Button(button, s_button, EditorStyles.iconButton)) LoogaGraphicsOptionsWindow.OpenQualityTable();
            }
            using (new EditorGUI.DisabledScope(true))
            {
                EditorGUI.PropertyField(position, property, label, true);
            }
        }

        public override float GetPropertyHeight(SerializedProperty property, GUIContent label)
        {
            return EditorGUI.GetPropertyHeight(property, label, true);
        }
    }
}
