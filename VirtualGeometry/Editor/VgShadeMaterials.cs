using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.RegularExpressions;
using UnityEditor;
using UnityEngine;
using UnityEngine.Rendering;

namespace LoogaSoft.VirtualGeometry.Editor
{
    /// <summary>
    /// The keyword sets of the project materials for each compute form of a material shader (tag "VgShadeCompute"). A
    /// compute shader compiles all combinations of its keywords, but the materials use only a few of them.
    /// </summary>
    /// <remarks>
    /// The text of the material assets gives the keywords: loading the materials of a large project would also load their
    /// textures. The set without keywords always counts, for materials that a script makes.
    /// </remarks>
    internal sealed class VgShadeMaterials
    {
        private static readonly Regex ShaderGuid = new(@"m_Shader: \{fileID: -?\d+, guid: (\w+)", RegexOptions.Compiled);
        // The keywords of the asset. Invalid keywords are those that the shader did not have at the last save.
        private static readonly Regex Keywords = new(@"m_(?:Valid|Invalid)Keywords:((?:\r?\n  - \S+)+)", RegexOptions.Compiled);

        // The end of the name of a compute form for many materials: it takes the materials of the form without it.
        private const string ManySuffix = "Many";

        // The keyword sets of the materials, by the name of the compute shader.
        private readonly Dictionary<string, List<HashSet<string>>> _materials = new();

        public VgShadeMaterials()
        {
            var computeNames = new Dictionary<string, string>();
            foreach (string guid in AssetDatabase.FindAssets("t:Material"))
            {
                string path = AssetDatabase.GUIDToAssetPath(guid);
                // Imported models hold materials of their importer. These have no Looga keywords.
                if (Path.GetExtension(path) is not (".mat" or ".asset" or ".prefab") || !File.Exists(path)) continue;

                foreach ((string shader, HashSet<string> keywords) in Read(File.ReadAllText(path)))
                {
                    if (!computeNames.TryGetValue(shader, out string compute))
                    {
                        compute = ComputeName(shader);
                        computeNames.Add(shader, compute);
                    }
                    if (string.IsNullOrEmpty(compute)) continue;

                    if (!_materials.TryGetValue(compute, out List<HashSet<string>> sets))
                    {
                        sets = new List<HashSet<string>>();
                        _materials.Add(compute, sets);
                    }
                    sets.Add(keywords);
                }
            }
        }

        /// <summary>
        /// True when a material has the same state of all material keywords of the compute shader as this variant. Global
        /// keywords and dynamic branch keywords do not count: a dynamic one makes no variant. The keyword for assembly meshes
        /// does not count either: the scene sets it, so a build keeps both variants. The same applies to the keywords for the
        /// triangle and the voxel pixels: the renderer sets them.
        /// </summary>
        public bool Uses(ComputeShader shader, ICollection<string> variant)
        {
            List<string> local = shader.keywordSpace.keywords.Where(keyword => !keyword.isOverridable && !keyword.isDynamic &&
                keyword.name is not (VgComputeShading.AssembliesKeyword or VgComputeShading.TrianglesKeyword or
                    VgComputeShading.VoxelsKeyword)).Select(keyword => keyword.name).ToList();
            List<string> enabled = local.Where(variant.Contains).ToList();
            string form = shader.name.EndsWith(ManySuffix) ? shader.name[..^ManySuffix.Length] : shader.name;
            if (enabled.Count == 0 || !_materials.TryGetValue(form, out List<HashSet<string>> sets)) return true;

            return sets.Any(set => local.Count(set.Contains) == enabled.Count && enabled.All(set.Contains));
        }

        /// <summary>The shader GUID and the keywords of each material document in the text of an asset.</summary>
        internal static IEnumerable<(string Shader, HashSet<string> Keywords)> Read(string yaml)
        {
            if (!yaml.StartsWith("%YAML")) yield break;

            foreach (string document in yaml.Split("--- !u!"))
            {
                if (!document.StartsWith("21 ")) continue;

                Match shader = ShaderGuid.Match(document);
                if (!shader.Success) continue;

                var keywords = new HashSet<string>();
                foreach (Match list in Keywords.Matches(document))
                {
                    foreach (string line in list.Groups[1].Value.Split('\n'))
                    {
                        string keyword = line.Trim().TrimStart('-').Trim();
                        if (keyword.Length > 0) keywords.Add(keyword);
                    }
                }
                yield return (shader.Groups[1].Value, keywords);
            }
        }

        // The compute form of a shader asset (null: none).
        private static string ComputeName(string guid)
        {
            var shader = AssetDatabase.LoadAssetAtPath<Shader>(AssetDatabase.GUIDToAssetPath(guid));
            if (shader == null || shader.subshaderCount == 0) return null;

            string path = shader.FindSubshaderTagValue(0, new ShaderTagId(VgComputeShading.ShadeComputeTag)).name;
            return string.IsNullOrEmpty(path) ? null : Path.GetFileName(path);
        }
    }
}
