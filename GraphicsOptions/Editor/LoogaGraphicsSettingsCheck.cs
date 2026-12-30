using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using System.Text;
using LoogaSoft.Instancing;
using UnityEditor;
using UnityEngine;

namespace LoogaSoft.GraphicsOptions.Editor
{
    /// <summary>
    /// Finds graphics settings that no option sets and that nobody marked as a developer setting. It covers the public static
    /// properties of the Looga assemblies that use the render pipeline. It runs after a script reload when the settings changed.
    /// </summary>
    internal static class LoogaGraphicsSettingsCheck
    {
        private const string CheckedKey = "LoogaSoft.GraphicsOptions.CheckedSettings";
        private const string RenderPipelineAssembly = "Unity.RenderPipelines.Core.Runtime";

        [InitializeOnLoadMethod]
        private static void RunAfterReload()
        {
            // All packages have registered their options then.
            EditorApplication.delayCall += RunWhenChanged;
        }

        private static void RunWhenChanged()
        {
            if (EditorApplication.isPlayingOrWillChangePlaymode) return;

            string state = Hash128.Compute(string.Join(";", FindSettings().Select(Name)
                .Concat(LoogaGraphicsOptions.Options.Select(option => option.Id + option.Group?.Id))
                .Concat(LoogaGraphicsOptions.DeveloperSettings))).ToString();
            string key = CheckedKey + Application.dataPath;
            if (EditorPrefs.GetString(key) == state) return;

            EditorPrefs.SetString(key, state);
            string problems = FindProblems();
            if (problems.Length > 0) Debug.LogWarning(problems);
        }

        /// <summary>The problems as text, or an empty text.</summary>
        internal static string FindProblems()
        {
            Dictionary<PropertyInfo, LoogaGraphicsOption> owners = FindOwners(out List<PropertyInfo> settings);
            var names = new HashSet<string>(settings.Select(Name));
            List<string> missing = settings.Where(setting => !owners.ContainsKey(setting)).Select(Name)
                .Except(LoogaGraphicsOptions.DeveloperSettings).ToList();
            List<string> gone = LoogaGraphicsOptions.DeveloperSettings.Where(name => !names.Contains(name)).ToList();
            var text = new StringBuilder();
            if (missing.Count > 0)
            {
                text.AppendLine("Graphics settings without quality levels. Give each one a graphics option in a quality group, or mark it " +
                    "with LoogaGraphicsOptions.MarkDeveloperSettings: " + string.Join(", ", missing));
            }
            foreach (LoogaQualityGroup group in LoogaGraphicsOptions.Groups)
            {
                for (int index = 1; index < group.Levels.Count; index++)
                {
                    if (!IsSame(group, group.Levels[index - 1], group.Levels[index])) continue;

                    text.AppendLine($"{group.Name}: {group.Levels[index - 1]} and {group.Levels[index]} are the same. Remove one of them.");
                }
            }
            foreach (LoogaGraphicsOption option in LoogaGraphicsOptions.Options.Where(option => !ShowsProjectSetting(option, settings)))
            {
                text.AppendLine($"{option.Name}: the project setting is not {option.Levels[option.DefaultLevel]}. Correct WithProjectLevel.");
            }
            foreach (FieldInfo field in TypeCache.GetFieldsWithAttribute<GraphicsOptionFieldAttribute>())
            {
                string id = field.GetCustomAttribute<GraphicsOptionFieldAttribute>().OptionId;
                if (LoogaGraphicsOptions.Find(id) is { ReadsProjectLevel: true }) continue;

                text.AppendLine($"{field.DeclaringType!.Name}.{field.Name}: no option {id} reads this field. Correct GraphicsOptionField.");
            }
            if (gone.Count > 0)
            {
                text.AppendLine("Marked developer settings that do not exist: " + string.Join(", ", gone));
            }
            return text.ToString();
        }

        // An empty setting reads the project, so only its own values can be compared.
        private static bool ShowsProjectSetting(LoogaGraphicsOption option, List<PropertyInfo> settings)
        {
            if (option.ReadsProjectLevel) return true;

            try
            {
                option.Probe(LoogaGraphicsOption.ProjectLevel);
                List<object> project = settings.ConvertAll(setting => setting.GetValue(null));
                option.Probe(option.DefaultLevel);
                return settings.TrueForAll(setting =>
                {
                    object value = project[settings.IndexOf(setting)];
                    return value == null || Equals(value, setting.GetValue(null));
                });
            }
            finally
            {
                option.Probe(option.ActiveLevel);
            }
        }

        private static bool IsSame(LoogaQualityGroup group, LoogaQualityLevel first, LoogaQualityLevel second)
        {
            LoogaQualityTable table = LoogaGraphicsOptions.Table;
            return LoogaGraphicsOptions.Options.Where(option => option.Group == group).All(option => table != null
                ? table.GetLevel(option, first) == table.GetLevel(option, second)
                : option.GetDefaultLevel(first) == option.GetDefaultLevel(second));
        }

        /// <summary>Each setting with the option or the mark that covers it, one for each line.</summary>
        internal static string Describe()
        {
            Dictionary<PropertyInfo, LoogaGraphicsOption> owners = FindOwners(out List<PropertyInfo> settings);
            return string.Join("\n", settings.Select(setting => Name(setting) + ": " +
                (owners.TryGetValue(setting, out LoogaGraphicsOption option)
                    ? (option.Group != null ? option.Group.Name : "developer option") + " / " + option.Name
                    : LoogaGraphicsOptions.DeveloperSettings.Contains(Name(setting)) ? "marked" : "NOT COVERED")));
        }

        // Applies each level of each option one time and looks which settings change. Then the active levels apply again.
        private static Dictionary<PropertyInfo, LoogaGraphicsOption> FindOwners(out List<PropertyInfo> settings)
        {
            settings = FindSettings();
            var owners = new Dictionary<PropertyInfo, LoogaGraphicsOption>();
            foreach (LoogaGraphicsOption option in LoogaGraphicsOptions.Options)
            {
                try
                {
                    option.Probe(LoogaGraphicsOption.ProjectLevel);
                    List<object> project = settings.ConvertAll(setting => setting.GetValue(null));
                    for (int level = 0; level < option.Levels.Count; level++)
                    {
                        option.Probe(level);
                        for (int index = 0; index < settings.Count; index++)
                        {
                            bool changed = !Equals(project[index], settings[index].GetValue(null));
                            // An option of a group is more important than a developer option for the same setting.
                            if (changed && (!owners.TryGetValue(settings[index], out LoogaGraphicsOption owner) || owner.Group == null))
                            {
                                owners[settings[index]] = option;
                            }
                        }
                    }
                }
                finally
                {
                    option.Probe(option.ActiveLevel);
                }
            }
            return owners;
        }

        private static List<PropertyInfo> FindSettings()
        {
            return AppDomain.CurrentDomain.GetAssemblies().Where(IsGraphicsAssembly).SelectMany(assembly => assembly.GetTypes())
                .Where(type => type.IsVisible && !type.ContainsGenericParameters)
                .SelectMany(type => type.GetProperties(BindingFlags.Static | BindingFlags.Public | BindingFlags.DeclaredOnly))
                .Where(property => property.CanRead && property.GetSetMethod() != null && IsValue(property.PropertyType))
                .OrderBy(Name, StringComparer.Ordinal).ToList();
        }

        private static bool IsGraphicsAssembly(Assembly assembly)
        {
            string name = assembly.GetName().Name;
            return name.StartsWith("LoogaSoft.", StringComparison.Ordinal) && !name.Contains("Editor") && !name.Contains("Test") &&
                assembly.GetReferencedAssemblies().Any(reference => reference.Name == RenderPipelineAssembly);
        }

        // A setting is a value. A reference, for example the active scene, is state.
        private static bool IsValue(Type type)
        {
            return type.IsValueType;
        }

        private static string Name(PropertyInfo property)
        {
            return property.DeclaringType!.Name + "." + property.Name;
        }
    }
}
