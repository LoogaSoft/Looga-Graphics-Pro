using System.Collections.Generic;
using System.Linq;
using UnityEditor;
using UnityEngine;

namespace LoogaSoft.Atmosphere.Editor
{
    /// <summary>
    /// The bodies part of the sky profile inspector: the tree of bodies and the settings of the chosen one. It shows only
    /// the settings that the chosen look and placement use.
    /// </summary>
    internal sealed class LoogaSkyBodiesEditor
    {
        private static readonly string[] PlacedFields = { "azimuth", "elevation", "angularRadius", "roll", "radiusKm" };
        private static readonly string[] OrbitFields =
        {
            "distanceKm", "periodDays", "startAngle", "inclination", "ascendingNode", "eccentricity", "periapsis"
        };
        private static readonly string[] PlanetFields =
        {
            "surface", "tint", "nightLight", "limbDarkening", "rimColor", "rimStrength", "glow", "spinHours",
            "ringOuter", "ringInner", "ringTexture", "ringColor"
        };
        private static readonly string[] FlatFields = { "surface", "tint", "nightLight", "glow" };
        private static readonly string[] ArcFields = { "glow", "arcLength", "arcWidth" };

        private int _selectedId;

        public void Draw(SerializedObject serializedObject)
        {
            var profile = (LoogaSkyProfile)serializedObject.targetObject;
            DrawTree(profile);
            DrawButtons(serializedObject, profile);

            SerializedProperty bodies = serializedObject.FindProperty("_bodies");
            for (int index = 0; index < bodies.arraySize; index++)
            {
                SerializedProperty body = bodies.GetArrayElementAtIndex(index);
                if (body.FindPropertyRelative("id").intValue != _selectedId) continue;

                EditorGUILayout.Space();
                DrawBody(serializedObject, profile, body);
                return;
            }
        }

        private void DrawTree(LoogaSkyProfile profile)
        {
            if (profile.Bodies.Count == 0)
            {
                EditorGUILayout.HelpBox("No bodies. Add a planet, a moon, a station or a ring.", MessageType.None);
                return;
            }

            foreach (LoogaSkyBody body in profile.Bodies)
            {
                if (profile.FindBody(body.parentId) == null) DrawTreeRow(profile, body, 0);
            }
        }

        private void DrawTreeRow(LoogaSkyProfile profile, LoogaSkyBody body, int depth)
        {
            string label = body.name + (body.id == profile.ObserverId ? "  (the player is here)" : "") +
                (body.enabled ? "" : "  (off)");
            Rect row = EditorGUILayout.GetControlRect();
            row.xMin += depth * 16f;
            if (GUI.Toggle(row, _selectedId == body.id, label, EditorStyles.miniButton))
            {
                _selectedId = body.id;
            }

            // A wrong parent loop cannot hang the inspector.
            if (depth > 8) return;

            foreach (LoogaSkyBody child in profile.Bodies)
            {
                if (child.parentId == body.id && child != body) DrawTreeRow(profile, child, depth + 1);
            }
        }

        private void DrawButtons(SerializedObject serializedObject, LoogaSkyProfile profile)
        {
            using (new EditorGUILayout.HorizontalScope())
            {
                if (GUILayout.Button("Add Body"))
                {
                    Change(serializedObject, profile, "Add Sky Body",
                        () => _selectedId = profile.AddBody("New Body", LoogaSkyBodyLook.Planet).id);
                }

                LoogaSkyBody selected = profile.FindBody(_selectedId);
                using (new EditorGUI.DisabledScope(selected == null))
                {
                    if (GUILayout.Button("Remove Body"))
                    {
                        Change(serializedObject, profile, "Remove Sky Body", () => profile.RemoveBody(selected));
                    }
                }
            }
        }

        private void DrawBody(SerializedObject serializedObject, LoogaSkyProfile profile, SerializedProperty body)
        {
            DrawFields(body, "name", "enabled", "look");
            DrawParent(profile, body);
            bool isObserver = profile.ObserverId == _selectedId;
            bool observer = EditorGUILayout.Toggle(new GUIContent("Player Is Here", "The sky is the view from this body."), isObserver);
            if (observer != isObserver)
            {
                serializedObject.FindProperty("_observerId").intValue = observer ? _selectedId : 0;
            }

            var look = (LoogaSkyBodyLook)body.FindPropertyRelative("look").enumValueIndex;
            if (observer)
            {
                EditorGUILayout.LabelField("Orbit", EditorStyles.boldLabel);
                DrawFields(body, OrbitFields);
                EditorGUILayout.LabelField("Day And Seasons", EditorStyles.boldLabel);
                SerializedProperty sameSide = body.FindPropertyRelative("sameSideToParent");
                EditorGUILayout.PropertyField(sameSide);
                if (sameSide.boolValue) DrawFields(body, "parentHourAngle");
                else DrawFields(body, "axisTilt", "axisDirection");
                return;
            }

            DrawFields(body, "placement");
            if (body.FindPropertyRelative("placement").enumValueIndex == (int)LoogaSkyBodyPlacement.Placed)
            {
                if (look != LoogaSkyBodyLook.Sun) DrawFields(body, PlacedFields);
                if (look == LoogaSkyBodyLook.Planet) DrawFields(body, "lean");
            }
            else
            {
                DrawFields(body, "radiusKm");
                if (body.FindPropertyRelative("parentId").intValue != LoogaSkyBody.NoParent) DrawFields(body, OrbitFields);
                DrawFields(body, "axisTilt", "axisDirection");
            }

            if (look == LoogaSkyBodyLook.Sun)
            {
                EditorGUILayout.HelpBox("The sun light and the size of the sun disk are in the Sun tab of the base.", MessageType.None);
                return;
            }

            EditorGUILayout.LabelField("Look", EditorStyles.boldLabel);
            DrawFields(body, look == LoogaSkyBodyLook.Planet ? PlanetFields : look == LoogaSkyBodyLook.Flat ? FlatFields : ArcFields);
            EditorGUILayout.LabelField("Light", EditorStyles.boldLabel);
            DrawFields(body, "blocksSun", "lightsScene");
        }

        private void DrawParent(LoogaSkyProfile profile, SerializedProperty body)
        {
            List<LoogaSkyBody> parents = profile.Bodies.Where(other => other.id != _selectedId && !IsBelow(profile, other, _selectedId)).ToList();
            SerializedProperty parentId = body.FindPropertyRelative("parentId");
            string[] names = parents.Select(parent => parent.name).Prepend("None").ToArray();
            int current = parents.FindIndex(parent => parent.id == parentId.intValue) + 1;
            int chosen = EditorGUILayout.Popup(new GUIContent("Orbits", "The body that this body orbits."), current,
                names.Select(name => new GUIContent(name)).ToArray());
            if (chosen != current)
            {
                parentId.intValue = chosen == 0 ? LoogaSkyBody.NoParent : parents[chosen - 1].id;
            }
        }

        // True when a body orbits the other one, also over bodies between them.
        private static bool IsBelow(LoogaSkyProfile profile, LoogaSkyBody body, int id)
        {
            for (int depth = 0; depth < 8 && body != null; depth++)
            {
                if (body.parentId == id) return true;

                body = profile.FindBody(body.parentId);
            }

            return false;
        }

        private static void DrawFields(SerializedProperty body, params string[] names)
        {
            foreach (string name in names)
            {
                EditorGUILayout.PropertyField(body.FindPropertyRelative(name), true);
            }
        }

        private static void Change(SerializedObject serializedObject, LoogaSkyProfile profile, string undoName, System.Action change)
        {
            serializedObject.ApplyModifiedProperties();
            Undo.RecordObject(profile, undoName);
            change();
            EditorUtility.SetDirty(profile);
            serializedObject.Update();
            profile.NotifyChanged();
        }
    }
}
