using System.Collections.Generic;
using System.IO;
using System.Text.RegularExpressions;
using UnityEditor;
using UnityEngine;

namespace LoogaSoft.Instancing.Editor
{
    /// <summary>
    /// Checks that each property marked with [LoogaEffectorTarget] is also declared with UNITY_DOTS_INSTANCED_PROP and
    /// the HLSL type that Looga Instancing writes: float for a Float or Range property, float4 for a Color or Vector.
    /// Without the declaration the mark does nothing. With another type each instance reads wrong values.
    /// </summary>
    public static class InstanceEffectorTargetValidation
    {
        private static readonly Regex IncludePattern = new(@"#\s*include(?:_with_pragmas)?\s+""([^""]+)""");

        /// <summary>
        /// Returns the marked properties of the shader that the shader source and its includes do not declare with
        /// UNITY_DOTS_INSTANCED_PROP and the correct HLSL type. A shader without a source file (a built-in shader)
        /// returns no names.
        /// </summary>
        public static List<string> MissingDeclarations(Shader shader)
        {
            var missing = new List<string>();
            IReadOnlyList<InstanceEffectorTargets.Target> targets = InstanceEffectorTargets.Get(shader);
            if (targets.Count == 0) return missing;

            string path = AssetDatabase.GetAssetPath(shader);
            if (string.IsNullOrEmpty(path)) return missing;

            string source = ReadWithIncludes(path, new HashSet<string>());
            foreach (InstanceEffectorTargets.Target target in targets)
            {
                var declaration = new Regex(@"UNITY_DOTS_INSTANCED_PROP\s*\(\s*" + target.HlslType + @"\s*,\s*" +
                    Regex.Escape(target.Name) + @"\s*\)");
                if (!declaration.IsMatch(source))
                {
                    missing.Add(target.Name);
                }
            }
            return missing;
        }

        [MenuItem("LoogaSoft/Graphics Pro/Instancing/Validate Effector Targets")]
        private static void ValidateAll()
        {
            int shaders = 0;
            int problems = 0;
            foreach (string guid in AssetDatabase.FindAssets("t:Shader"))
            {
                var shader = AssetDatabase.LoadAssetAtPath<Shader>(AssetDatabase.GUIDToAssetPath(guid));
                if (InstanceEffectorTargets.Get(shader).Count == 0) continue;

                shaders++;
                problems += Report(shader);
            }
            Debug.Log($"[Looga Instancing] Effector targets: {shaders} shaders with marked properties, " +
                $"{problems} properties without a matching DOTS instanced declaration.");
        }

        // Logs one warning for each marked property without a declaration. Returns the number of such properties.
        internal static int Report(Shader shader)
        {
            List<string> missing = MissingDeclarations(shader);
            foreach (InstanceEffectorTargets.Target target in InstanceEffectorTargets.Get(shader))
            {
                if (!missing.Contains(target.Name)) continue;

                Debug.LogWarning($"[Looga Instancing] {shader.name}: {target.Name} has [LoogaEffectorTarget] but no " +
                    $"UNITY_DOTS_INSTANCED_PROP({target.HlslType}, {target.Name}) declaration. Effectors cannot " +
                    "change it.", shader);
            }
            return missing.Count;
        }

        // The shader text with the text of each include file once. Unresolved includes are skipped.
        private static string ReadWithIncludes(string assetPath, HashSet<string> visited)
        {
            string physical = FileUtil.GetPhysicalPath(assetPath);
            if (!visited.Add(physical) || !File.Exists(physical)) return string.Empty;

            string text = File.ReadAllText(physical);
            var combined = new System.Text.StringBuilder(text);
            foreach (Match match in IncludePattern.Matches(text))
            {
                string include = match.Groups[1].Value;
                // URP and core library files declare no Looga targets, so they are not read.
                if (include.StartsWith("Packages/com.unity.")) continue;

                string includePath = include.StartsWith("Packages/") || include.StartsWith("Assets/")
                    ? include
                    : Path.Combine(Path.GetDirectoryName(assetPath) ?? string.Empty, include).Replace('\\', '/');
                combined.AppendLine(ReadWithIncludes(includePath, visited));
            }
            return combined.ToString();
        }
    }

    /// <summary>Clears the effector target cache and checks the marked properties when shaders import.</summary>
    internal sealed class InstanceEffectorTargetImport : AssetPostprocessor
    {
        private static void OnPostprocessAllAssets(string[] imported, string[] deleted, string[] moved, string[] movedFrom)
        {
            bool shaderChanged = false;
            foreach (string path in imported)
            {
                if (!path.EndsWith(".shader") && !path.EndsWith(".hlsl") && !path.EndsWith(".cginc")) continue;

                shaderChanged = true;
                if (!path.EndsWith(".shader")) continue;

                var shader = AssetDatabase.LoadAssetAtPath<Shader>(path);
                if (!shader) continue;

                InstanceEffectorTargets.ClearCache();
                InstanceEffectorTargetValidation.Report(shader);
            }
            if (shaderChanged)
            {
                InstanceEffectorTargets.ClearCache();
            }
        }
    }

    /// <summary>
    /// Material inspector decorator for [LoogaEffectorTarget]. It draws nothing. Unity then accepts the attribute name.
    /// </summary>
    internal sealed class LoogaEffectorTargetDecorator : MaterialPropertyDrawer
    {
        public override float GetPropertyHeight(MaterialProperty prop, string label, MaterialEditor editor)
        {
            return 0f;
        }

        public override void OnGUI(Rect position, MaterialProperty prop, GUIContent label, MaterialEditor editor)
        {
        }
    }
}
