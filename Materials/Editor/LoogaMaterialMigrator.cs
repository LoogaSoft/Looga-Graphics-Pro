using System;
using System.Collections.Generic;
using System.Linq;
using System.Text;
using UnityEditor;
using UnityEditor.SceneManagement;
using UnityEngine;
using UnityEngine.Rendering;
using UnityEngine.SceneManagement;
using Object = UnityEngine.Object;

namespace LoogaSoft.Materials.Editor
{
    /// <summary>The dry-run result of one material migration (LoogaMaterialMigrator.Plan).</summary>
    public sealed class LoogaMigrationReport
    {
        public Material Source;
        public LoogaMaterialProfile Profile;
        public string TargetPath;
        public bool Moves;
        public readonly List<string> Mapped = new();
        public readonly List<string> Baked = new();
        // Source properties with a value that no rule reads: the look can change there.
        public readonly List<string> Lost = new();
        public readonly List<string> Errors = new();
        // The UV0 area of the meshes when the profile cuts the textures to it (LoogaMaterialProfile.UsesUvRegion).
        public Rect UvRegion = LoogaBakeContext.FullRegion;
        // Facts for the review: the UV area, and after Apply the overlap of UV islands in each mesh bake.
        public readonly List<string> Notes = new();

        public bool IsValid => Errors.Count == 0;

        public override string ToString()
        {
            var text = new StringBuilder();
            text.AppendLine($"{(Source != null ? Source.name : "<none>")} -> {TargetPath}");
            if (Errors.Count > 0) text.AppendLine("  Errors: " + string.Join("; ", Errors));
            if (Moves) text.AppendLine("  Moves its vertices: give it a Looga wind skeleton.");
            text.AppendLine("  Mapped: " + string.Join(", ", Mapped));
            if (Baked.Count > 0) text.AppendLine("  Baked: " + string.Join(", ", Baked));
            if (Lost.Count > 0) text.AppendLine("  Not carried over: " + string.Join(", ", Lost));
            foreach (string note in Notes)
            {
                text.AppendLine("  " + note);
            }
            return text.ToString();
        }
    }

    /// <summary>
    /// Migrates vendor materials to Looga shaders with a LoogaMaterialProfile. Plan is a dry run. Apply writes a
    /// new Looga material next to the other migrated materials and keeps the GUID of a material from an earlier run.
    /// The source material and its shader stay unchanged. A profile with mesh bakes or a UV region needs the meshes
    /// that use the material (CollectMeshes).
    /// </summary>
    public static class LoogaMaterialMigrator
    {
        public const string TargetSuffix = " Looga";

        #region Migration
        /// <summary>Lists what a migration maps, bakes and loses, without changing an asset.</summary>
        /// <param name="meshes">The meshes that use the source material. Mesh bakes and the UV region need them.</param>
        public static LoogaMigrationReport Plan(Material source, LoogaMaterialProfile profile, string folder,
            IReadOnlyList<LoogaBakeMesh> meshes = null)
        {
            var report = new LoogaMigrationReport { Source = source, Profile = profile };
            if (source == null || profile == null)
            {
                report.Errors.Add("The source material or the profile is missing.");
                return report;
            }
            report.TargetPath = $"{folder}/{source.name}{TargetSuffix}.mat";
            if (!profile.Accepts(source)) report.Errors.Add($"The profile does not accept shader '{source.shader.name}'.");
            if (profile.TargetShader == null)
            {
                report.Errors.Add("The profile has no target shader.");
                return report;
            }

            var read = new HashSet<string>(profile.IgnoredProperties);
            if (!string.IsNullOrEmpty(profile.MotionProperty)) read.Add(profile.MotionProperty);
            CheckMeshes(report, source, profile, meshes);
            foreach (LoogaPropertyRule rule in profile.Properties)
            {
                read.Add(rule.Source);
                CheckRule(report, source.shader, profile.TargetShader, rule);
                bool cut = profile.UsesUvRegion && rule.Kind == LoogaPropertyKind.Texture;
                if (cut)
                {
                    CheckCut(report, source, rule.Source);
                }
                report.Mapped.Add($"{rule.Source} -> {rule.Target}{(cut ? " (cut to the UV area)" : "")}");
            }
            foreach (LoogaConstantRule constant in profile.Constants)
            {
                if (constant.Kind != LoogaConstantKind.Keyword && profile.TargetShader.FindPropertyIndex(constant.Target) < 0)
                {
                    report.Errors.Add($"The target shader has no property '{constant.Target}'.");
                }
            }
            foreach (LoogaTextureBake bake in profile.Bakes)
            {
                if (profile.TargetShader.FindPropertyIndex(bake.Target) < 0)
                {
                    report.Errors.Add($"The target shader has no property '{bake.Target}'.");
                }
                foreach (LoogaPropertyRule input in bake.Inputs ?? new List<LoogaPropertyRule>())
                {
                    read.Add(input.Source);
                }
                CheckBake(report, source, bake, meshes);
                report.Baked.Add($"{bake.Target} ({bake.Mode})");
            }
            AddLostProperties(report, source, read);
            report.Moves = profile.Moves(source);
            return report;
        }

        /// <summary>
        /// Writes the Looga material of the source material, its baked textures, and the shader keywords. Throws when
        /// the plan has errors.
        /// </summary>
        /// <param name="meshes">The meshes that use the source material. Mesh bakes and the UV region need them.</param>
        /// <param name="notes">If not null, receives the notes of the plan and of the mesh bakes (island overlap).</param>
        public static Material Apply(Material source, LoogaMaterialProfile profile, string folder,
            IReadOnlyList<LoogaBakeMesh> meshes = null, List<string> notes = null)
        {
            LoogaMigrationReport report = Plan(source, profile, folder, meshes);
            if (!report.IsValid) throw new InvalidOperationException(report.ToString());
            var context = new LoogaBakeContext(meshes, report.UvRegion, profile.UvRegionMargin);

            var target = AssetDatabase.LoadAssetAtPath<Material>(report.TargetPath);
            if (target == null)
            {
                target = new Material(profile.TargetShader) { name = source.name + TargetSuffix };
                AssetDatabase.CreateAsset(target, report.TargetPath);
            }
            else if (target.shader != profile.TargetShader)
            {
                target.shader = profile.TargetShader;
            }

            foreach (LoogaPropertyRule rule in profile.Properties)
            {
                CopyProperty(source, target, rule);
                if (context.HasRegion && rule.Kind == LoogaPropertyKind.Texture)
                {
                    CutTexture(source, target, rule, folder, context);
                }
            }
            foreach (LoogaConstantRule constant in profile.Constants)
            {
                ApplyConstant(target, constant);
            }
            foreach (string keyword in profile.CopiedKeywords)
            {
                ApplyConstant(target, LoogaConstantRule.Keyword(keyword, source.IsKeywordEnabled(keyword)));
            }
            foreach (LoogaTextureBake bake in profile.Bakes)
            {
                string path = $"{folder}/{source.name}{TargetSuffix}{bake.Target}.png";
                target.SetTexture(bake.Target, LoogaMaterialBake.Render(bake, source, path, context));
                // A bake covers the UV area of the context (the full square without a region): reset an older transform.
                SetRegionTransform(target, bake.Target, context);
            }
            if (context.HasRegion)
            {
                SetRegionTransform(target, profile.UvRegionProperty, context);
            }
            notes?.AddRange(report.Notes);
            notes?.AddRange(context.Notes);
            ValidateKeywords(target);
            EditorUtility.SetDirty(target);
            AssetDatabase.SaveAssetIfDirty(target);
            return target;
        }

        /// <summary>Copies one source property to the target material by the rule.</summary>
        public static void CopyProperty(Material source, Material target, LoogaPropertyRule rule)
        {
            switch (rule.Kind)
            {
                case LoogaPropertyKind.Texture:
                    target.SetTexture(rule.Target, source.GetTexture(rule.Source));
                    target.SetTextureScale(rule.Target, source.GetTextureScale(rule.Source));
                    target.SetTextureOffset(rule.Target, source.GetTextureOffset(rule.Source));
                    break;
                case LoogaPropertyKind.Color:
                    Color color = source.GetColor(rule.Source);
                    target.SetColor(rule.Target, new Color(color.r * rule.Scale, color.g * rule.Scale,
                        color.b * rule.Scale, color.a));
                    break;
                case LoogaPropertyKind.Float:
                    target.SetFloat(rule.Target, source.GetFloat(rule.Source) * rule.Scale + rule.Offset);
                    break;
                case LoogaPropertyKind.Vector:
                    target.SetVector(rule.Target, source.GetVector(rule.Source) * rule.Scale);
                    break;
            }
        }

        /// <summary>Writes one constant to the material.</summary>
        public static void ApplyConstant(Material material, LoogaConstantRule constant)
        {
            switch (constant.Kind)
            {
                case LoogaConstantKind.Float:
                    material.SetFloat(constant.Target, constant.Value);
                    break;
                case LoogaConstantKind.Color:
                    material.SetColor(constant.Target, constant.Color);
                    break;
                case LoogaConstantKind.Keyword:
                    if (constant.Value > 0.5f)
                    {
                        material.EnableKeyword(constant.Target);
                    }
                    else
                    {
                        material.DisableKeyword(constant.Target);
                    }
                    break;
                case LoogaConstantKind.Texture:
                    material.SetTexture(constant.Target, constant.Texture);
                    break;
            }
        }

        /// <summary>
        /// Lists the mesh and submesh of every renderer slot under the roots that uses the material (inactive objects
        /// included). Each pair is listed once.
        /// </summary>
        public static List<LoogaBakeMesh> CollectMeshes(Material material, IEnumerable<GameObject> roots)
        {
            var meshes = new List<LoogaBakeMesh>();
            foreach (GameObject root in roots)
            {
                foreach (Renderer renderer in root.GetComponentsInChildren<Renderer>(true))
                {
                    Mesh mesh = renderer switch
                    {
                        SkinnedMeshRenderer skinned => skinned.sharedMesh,
                        MeshRenderer => renderer.TryGetComponent(out MeshFilter filter) ? filter.sharedMesh : null,
                        _ => null
                    };
                    if (mesh == null) continue;

                    Material[] materials = renderer.sharedMaterials;
                    for (int i = 0; i < materials.Length; i++)
                    {
                        if (materials[i] != material) continue;

                        var item = new LoogaBakeMesh(mesh, Mathf.Min(i, mesh.subMeshCount - 1));
                        if (!meshes.Contains(item))
                        {
                            meshes.Add(item);
                        }
                    }
                }
            }
            return meshes;
        }
        #endregion

        #region Mesh Bakes
        private static void CheckMeshes(LoogaMigrationReport report, Material source, LoogaMaterialProfile profile,
            IReadOnlyList<LoogaBakeMesh> meshes)
        {
            if (!profile.NeedsMeshes()) return;
            if (meshes == null || meshes.Count == 0)
            {
                report.Errors.Add("The profile bakes from meshes or cuts a UV area: give the meshes of the material.");
                return;
            }
            if (!profile.UsesUvRegion) return;

            if (profile.TargetShader.FindPropertyIndex(profile.UvRegionProperty) < 0)
            {
                report.Errors.Add($"The target shader has no property '{profile.UvRegionProperty}'.");
            }
            if (!LoogaMeshBake.TryGetRegion(meshes, ReferenceSize(source, profile), profile.UvRegionMargin,
                    out report.UvRegion))
            {
                report.Errors.Add("UV0 of the meshes leaves the 0 to 1 square: the textures cannot be cut to it.");
                return;
            }
            Rect region = report.UvRegion;
            report.Notes.Add($"UV area x {region.xMin:0.####}..{region.xMax:0.####}, y {region.yMin:0.####}.." +
                             $"{region.yMax:0.####} ({region.width * region.height * 100f:0.#} % of the square).");
        }

        private static void CheckBake(LoogaMigrationReport report, Material source, LoogaTextureBake bake,
            IReadOnlyList<LoogaBakeMesh> meshes)
        {
            switch (bake.Mode)
            {
                case LoogaBakeMode.SourceMetaPass:
                    if (source.FindPass("Meta") < 0)
                    {
                        report.Errors.Add($"Shader '{source.shader.name}' has no Meta pass.");
                    }
                    if (!string.IsNullOrEmpty(bake.AlphaSource) && !source.HasTexture(bake.AlphaSource))
                    {
                        report.Errors.Add($"The source shader has no texture '{bake.AlphaSource}'.");
                    }
                    break;
                case LoogaBakeMode.MeshAttribute:
                    VertexAttribute attribute = bake.Attribute switch
                    {
                        LoogaMeshAttribute.Color => VertexAttribute.Color,
                        LoogaMeshAttribute.UV1 => VertexAttribute.TexCoord1,
                        LoogaMeshAttribute.UV2 => VertexAttribute.TexCoord2,
                        _ => VertexAttribute.TexCoord3
                    };
                    foreach (LoogaBakeMesh item in meshes ?? Array.Empty<LoogaBakeMesh>())
                    {
                        if (!item.Mesh.HasVertexAttribute(attribute))
                        {
                            report.Errors.Add($"Mesh '{item.Mesh.name}' has no {attribute} for bake {bake.Target}.");
                        }
                    }
                    break;
                case LoogaBakeMode.BakeShader:
                    Shader shader = bake.Shader != null ? bake.Shader : LoogaMaterialBake.BuiltInShader;
                    if (report.Profile.UsesUvRegion && shader.FindPropertyIndex("_BakeRegion") < 0)
                    {
                        report.Errors.Add($"Bake shader '{shader.name}' has no _BakeRegion for the UV area.");
                    }
                    break;
            }
        }

        // The cut texture maps the UV area with the area transform, so a tiled source cannot be cut.
        private static void CheckCut(LoogaMigrationReport report, Material source, string property)
        {
            if (!source.HasTexture(property) || source.GetTexture(property) == null) return;
            if (source.GetTextureScale(property) != Vector2.one || source.GetTextureOffset(property) != Vector2.zero)
            {
                report.Errors.Add($"Texture '{property}' has tiling or an offset: it cannot be cut to the UV area.");
            }
        }

        private static void CutTexture(Material source, Material target, LoogaPropertyRule rule, string folder,
            LoogaBakeContext context)
        {
            Texture texture = source.GetTexture(rule.Source);
            if (texture == null) return;

            string path = $"{folder}/{source.name}{TargetSuffix}{rule.Target}.png";
            target.SetTexture(rule.Target, LoogaMaterialBake.Crop(texture, path, context));
            SetRegionTransform(target, rule.Target, context);
        }

        private static void SetRegionTransform(Material target, string property, LoogaBakeContext context)
        {
            if (!target.HasTexture(property)) return;

            Vector4 transform = context.RegionTransform;
            target.SetTextureScale(property, new Vector2(transform.x, transform.y));
            target.SetTextureOffset(property, new Vector2(transform.z, transform.w));
        }

        // The texel grid of the UV area: the largest source texture that the migration copies or bakes.
        private static int ReferenceSize(Material source, LoogaMaterialProfile profile)
        {
            int size = 4;
            foreach (LoogaPropertyRule rule in profile.Properties)
            {
                if (rule.Kind == LoogaPropertyKind.Texture)
                {
                    size = Mathf.Max(size, SourceSize(source, rule.Source));
                }
            }
            foreach (LoogaTextureBake bake in profile.Bakes)
            {
                size = Mathf.Max(size, SourceSize(source, bake.SizeSource));
            }
            return size;
        }

        private static int SourceSize(Material source, string property)
        {
            if (string.IsNullOrEmpty(property) || !source.HasTexture(property)) return 0;

            Texture texture = source.GetTexture(property);
            if (texture == null) return 0;

            Vector2Int size = LoogaMaterialBake.GetSourceSize(texture);
            return Mathf.Max(size.x, size.y);
        }
        #endregion

        #region References
        /// <summary>
        /// Replaces materials on every renderer under the root (inactive objects included). Records undo for scene
        /// objects. Returns the number of changed material slots.
        /// </summary>
        public static int ReplaceMaterials(IReadOnlyDictionary<Material, Material> map, GameObject root, bool recordUndo)
        {
            int changed = 0;
            foreach (Renderer renderer in root.GetComponentsInChildren<Renderer>(true))
            {
                Material[] materials = renderer.sharedMaterials;
                bool any = false;
                for (int i = 0; i < materials.Length; i++)
                {
                    if (materials[i] == null || !map.TryGetValue(materials[i], out Material replacement)) continue;

                    materials[i] = replacement;
                    any = true;
                    changed++;
                }
                if (!any) continue;

                if (recordUndo) Undo.RecordObject(renderer, "Migrate Materials To Looga");
                renderer.sharedMaterials = materials;
            }
            return changed;
        }

        /// <summary>Replaces materials in a prefab asset and saves it. Returns the number of changed slots.</summary>
        public static int ReplaceInPrefab(IReadOnlyDictionary<Material, Material> map, string prefabPath)
        {
            using var scope = new PrefabUtility.EditPrefabContentsScope(prefabPath);
            return ReplaceMaterials(map, scope.prefabContentsRoot, false);
        }

        /// <summary>
        /// Replaces materials on the objects of a loaded scene and marks the scene dirty. The scene is not saved.
        /// Returns the number of changed slots.
        /// </summary>
        public static int ReplaceInScene(IReadOnlyDictionary<Material, Material> map, Scene scene)
        {
            int changed = scene.GetRootGameObjects().Sum(root => ReplaceMaterials(map, root, true));
            if (changed > 0) EditorSceneManager.MarkSceneDirty(scene);
            return changed;
        }
        #endregion

        #region Helpers
        private static void CheckRule(LoogaMigrationReport report, Shader source, Shader target, LoogaPropertyRule rule)
        {
            if (source.FindPropertyIndex(rule.Source) < 0)
            {
                report.Errors.Add($"The source shader has no property '{rule.Source}'.");
            }
            if (target.FindPropertyIndex(rule.Target) < 0)
            {
                report.Errors.Add($"The target shader has no property '{rule.Target}'.");
            }
        }

        // A visible source property that no rule reads and that differs from the shader default.
        private static void AddLostProperties(LoogaMigrationReport report, Material source, HashSet<string> read)
        {
            Shader shader = source.shader;
            for (int i = 0; i < shader.GetPropertyCount(); i++)
            {
                string name = shader.GetPropertyName(i);
                if (read.Contains(name) || (shader.GetPropertyFlags(i) & ShaderPropertyFlags.HideInInspector) != 0) continue;

                string value = DescribeChange(source, shader, i, name);
                if (value != null) report.Lost.Add($"{name} = {value}");
            }
        }

        private static string DescribeChange(Material material, Shader shader, int index, string name)
        {
            switch (shader.GetPropertyType(index))
            {
                case ShaderPropertyType.Float:
                case ShaderPropertyType.Range:
                {
                    float value = material.GetFloat(name);
                    return Mathf.Approximately(value, shader.GetPropertyDefaultFloatValue(index)) ? null : value.ToString("0.###");
                }
                case ShaderPropertyType.Int:
                {
                    int value = material.GetInteger(name);
                    return value == shader.GetPropertyDefaultIntValue(index) ? null : value.ToString();
                }
                case ShaderPropertyType.Color:
                case ShaderPropertyType.Vector:
                {
                    Vector4 value = material.GetVector(name);
                    return value == shader.GetPropertyDefaultVectorValue(index) ? null : value.ToString("0.###");
                }
                case ShaderPropertyType.Texture:
                {
                    Texture texture = material.GetTexture(name);
                    return texture != null ? texture.name : null;
                }
                default:
                    return null;
            }
        }

        // The material GUI of the shader sets the keywords and render state from the properties, as the inspector does.
        private static void ValidateKeywords(Material material)
        {
            var editor = (MaterialEditor)UnityEditor.Editor.CreateEditor(material);
            try
            {
                editor.customShaderGUI?.ValidateMaterial(material);
            }
            finally
            {
                Object.DestroyImmediate(editor);
            }
        }
        #endregion
    }
}
