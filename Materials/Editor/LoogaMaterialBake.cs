using System.IO;
using UnityEditor;
using UnityEngine;
using UnityEngine.Experimental.Rendering;

namespace LoogaSoft.Materials.Editor
{
    /// <summary>
    /// Renders the texture bakes of a migration profile on the GPU and saves each result as a PNG asset. A BakeShader
    /// bake uses "Hidden/Looga/Material Bake" or a project shader with the same input rules. A mesh bake draws the
    /// meshes of the material in UV0 space (LoogaMeshBake).
    /// </summary>
    public static class LoogaMaterialBake
    {
        public const string BakeShaderName = "Hidden/Looga/Material Bake";
        public const int GradePass = 0;
        public const int PackPass = 1;

        private const int DefaultSize = 256;
        private static readonly string[] PackSources = { "_SourceR", "_SourceG", "_SourceB", "_SourceA" };
        private static readonly int SourceSrgbId = Shader.PropertyToID("_SourceSrgb");
        private static readonly int MainTextureId = Shader.PropertyToID("_MainTex");
        private static readonly int BakeRegionId = Shader.PropertyToID("_BakeRegion");

        /// <summary>The built-in bake shader.</summary>
        public static Shader BuiltInShader => Shader.Find(BakeShaderName);

        #region Bakes
        /// <summary>
        /// Renders one bake for the source material and writes it to the PNG path. The texture importer keeps its
        /// settings on a second run. Returns the imported texture.
        /// </summary>
        public static Texture2D Render(LoogaTextureBake bake, Material source, string path)
        {
            return Render(bake, source, path, new LoogaBakeContext(null, LoogaBakeContext.FullRegion, 0));
        }

        /// <summary>
        /// Renders one bake for the source material into the UV area of the context and writes it to the PNG path.
        /// A mesh bake draws the meshes of the context. Returns the imported texture.
        /// </summary>
        public static Texture2D Render(LoogaTextureBake bake, Material source, string path, LoogaBakeContext context)
        {
            // A mesh bake uses the built-in passes for coverage, dilation and the attribute.
            Shader shader = !bake.DrawsMeshes && bake.Shader != null ? bake.Shader : BuiltInShader;
            var material = new Material(shader) { hideFlags = HideFlags.HideAndDontSave };
            try
            {
                if (bake.Mode != LoogaBakeMode.SourceMetaPass)
                {
                    ApplyInputs(bake, source, material);
                }
                Vector2Int size = LoogaMeshBake.RegionSize(GetSize(bake, source), context.Region);
                byte[] png;
                if (bake.DrawsMeshes)
                {
                    png = EncodePng(LoogaMeshBake.Render(bake, source, material, context, size), size, bake.Linear);
                }
                else
                {
                    SetSourceSrgb(material);
                    if (material.HasVector(BakeRegionId))
                    {
                        Rect region = context.Region;
                        material.SetVector(BakeRegionId, new Vector4(region.x, region.y, region.width, region.height));
                    }
                    png = RenderPng(material, bake.Pass, size, bake.Linear);
                }
                File.WriteAllBytes(path, png);
            }
            finally
            {
                Object.DestroyImmediate(material);
            }

            return ImportBake(path, bake.Linear, context.HasRegion);
        }

        /// <summary>
        /// Copies the UV area of the context from a source texture to a PNG asset. The importer takes the settings of
        /// the source texture. Returns the imported texture.
        /// </summary>
        public static Texture2D Crop(Texture texture, string path, LoogaBakeContext context)
        {
            var sourceImporter = AssetImporter.GetAtPath(AssetDatabase.GetAssetPath(texture)) as TextureImporter;
            bool linear = sourceImporter != null ? !sourceImporter.sRGBTexture
                : !GraphicsFormatUtility.IsSRGBFormat(texture.graphicsFormat);
            bool normalMap = sourceImporter != null && sourceImporter.textureType == TextureImporterType.NormalMap;
            Vector2Int size = LoogaMeshBake.RegionSize(GetSourceSize(texture), context.Region);

            var material = new Material(BuiltInShader) { hideFlags = HideFlags.HideAndDontSave };
            try
            {
                Color32[] pixels = LoogaMeshBake.Crop(texture, linear || normalMap, normalMap, material, context.Region, size);
                File.WriteAllBytes(path, EncodePng(pixels, size, linear || normalMap));
            }
            finally
            {
                Object.DestroyImmediate(material);
            }

            AssetDatabase.ImportAsset(path, ImportAssetOptions.ForceSynchronousImport);
            var importer = (TextureImporter)AssetImporter.GetAtPath(path);
            if (sourceImporter != null)
            {
                var settings = new TextureImporterSettings();
                sourceImporter.ReadTextureSettings(settings);
                importer.SetTextureSettings(settings);
            }
            importer.wrapMode = TextureWrapMode.Clamp;
            importer.SaveAndReimport();
            return AssetDatabase.LoadAssetAtPath<Texture2D>(path);
        }
        #endregion

        #region Rendering
        private static void ApplyInputs(LoogaTextureBake bake, Material source, Material material)
        {
            if (bake.Inputs != null)
            {
                foreach (LoogaPropertyRule input in bake.Inputs)
                {
                    LoogaMaterialMigrator.CopyProperty(source, material, input);
                }
            }
            if (bake.Constants != null)
            {
                foreach (LoogaConstantRule constant in bake.Constants)
                {
                    LoogaMaterialMigrator.ApplyConstant(material, constant);
                }
            }
        }

        private static byte[] RenderPng(Material material, int pass, Vector2Int size, bool linear)
        {
            var readWrite = linear ? RenderTextureReadWrite.Linear : RenderTextureReadWrite.sRGB;
            RenderTexture target = RenderTexture.GetTemporary(size.x, size.y, 0, RenderTextureFormat.ARGB32, readWrite);
            RenderTexture previous = RenderTexture.active;
            var texture = new Texture2D(size.x, size.y, TextureFormat.RGBA32, false, linear);
            try
            {
                // Graphics.Blit binds its source as _MainTex, so give it the bound source texture.
                Texture source = material.HasTexture(MainTextureId) ? material.GetTexture(MainTextureId) : null;
                Graphics.Blit(source != null ? source : Texture2D.whiteTexture, target, material, pass);
                RenderTexture.active = target;
                texture.ReadPixels(new Rect(0, 0, size.x, size.y), 0, 0);
                texture.Apply();
                return texture.EncodeToPNG();
            }
            finally
            {
                RenderTexture.active = previous;
                RenderTexture.ReleaseTemporary(target);
                Object.DestroyImmediate(texture);
            }
        }

        private static byte[] EncodePng(Color32[] pixels, Vector2Int size, bool linear)
        {
            var texture = new Texture2D(size.x, size.y, TextureFormat.RGBA32, false, linear);
            try
            {
                texture.SetPixels32(pixels);
                texture.Apply();
                return texture.EncodeToPNG();
            }
            finally
            {
                Object.DestroyImmediate(texture);
            }
        }

        // A region texture clamps at its edges: the region margin holds the dilated island colors.
        private static Texture2D ImportBake(string path, bool linear, bool clamp)
        {
            AssetDatabase.ImportAsset(path, ImportAssetOptions.ForceSynchronousImport);
            var importer = (TextureImporter)AssetImporter.GetAtPath(path);
            bool changed = false;
            if (importer.sRGBTexture == linear)
            {
                importer.sRGBTexture = !linear;
                changed = true;
            }
            if (clamp && importer.wrapMode != TextureWrapMode.Clamp)
            {
                importer.wrapMode = TextureWrapMode.Clamp;
                changed = true;
            }
            if (changed)
            {
                importer.SaveAndReimport();
            }
            return AssetDatabase.LoadAssetAtPath<Texture2D>(path);
        }

        private static Vector2Int GetSize(LoogaTextureBake bake, Material source)
        {
            if (string.IsNullOrEmpty(bake.SizeSource) || !source.HasTexture(bake.SizeSource))
            {
                return new Vector2Int(DefaultSize, DefaultSize);
            }
            Texture texture = source.GetTexture(bake.SizeSource);
            return texture != null ? GetSourceSize(texture) : new Vector2Int(DefaultSize, DefaultSize);
        }

        /// <summary>The size of the source file of a texture (the import can be smaller by its max size).</summary>
        public static Vector2Int GetSourceSize(Texture texture)
        {
            string path = AssetDatabase.GetAssetPath(texture);
            if (AssetImporter.GetAtPath(path) is TextureImporter importer)
            {
                importer.GetSourceTextureWidthAndHeight(out int width, out int height);
                if (width > 0 && height > 0) return new Vector2Int(width, height);
            }
            return new Vector2Int(texture.width, texture.height);
        }

        // The pack pass encodes an sRGB source again, so it reads the stored values of a data texture.
        private static void SetSourceSrgb(Material material)
        {
            if (!material.HasVector(SourceSrgbId)) return;

            var flags = Vector4.zero;
            for (int i = 0; i < PackSources.Length; i++)
            {
                Texture texture = material.HasTexture(PackSources[i]) ? material.GetTexture(PackSources[i]) : null;
                flags[i] = texture != null && GraphicsFormatUtility.IsSRGBFormat(texture.graphicsFormat) ? 1f : 0f;
            }
            material.SetVector(SourceSrgbId, flags);
        }
        #endregion
    }
}
