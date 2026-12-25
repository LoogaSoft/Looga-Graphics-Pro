using System.Collections.Generic;
using System.IO;
using LoogaSoft.Materials.Editor;
using NUnit.Framework;
using UnityEditor;
using UnityEditor.SceneManagement;
using UnityEngine;
using UnityEngine.SceneManagement;

namespace LoogaSoft.Materials.Tests.Editor
{
    public sealed class LoogaMaterialMigrationTests
    {
        private const string Folder = "Assets/LoogaMaterialMigrationTests_Temp";
        private const float PixelTolerance = 2.5f / 255f;
        // Mesh bakes go through half-precision shader values and an sRGB round trip.
        private const float MeshBakeTolerance = 3.5f / 255f;

        #region Setup
        [SetUp]
        public void SetUp()
        {
            if (!AssetDatabase.IsValidFolder(Folder)) AssetDatabase.CreateFolder("Assets", "LoogaMaterialMigrationTests_Temp");
        }

        [TearDown]
        public void TearDown()
        {
            AssetDatabase.DeleteAsset(Folder);
        }
        #endregion

        #region Migration
        [Test]
        public void UrpLitPlanMapsTheMainProperties()
        {
            Material source = CreateMaterial(LoogaBuiltInProfiles.UrpLitShader, "Plan Source");
            LoogaMigrationReport report = LoogaMaterialMigrator.Plan(source, LoogaBuiltInProfiles.UrpLit(), Folder);

            Assert.That(report.Errors, Is.Empty);
            Assert.That(report.Mapped, Does.Contain("_Smoothness -> _BaseSmoothnessScale"));
            Assert.That(report.TargetPath, Is.EqualTo($"{Folder}/Plan Source Looga.mat"));
        }

        [Test]
        public void ApplyCopiesValuesAndKeepsTheGuid()
        {
            Material source = CreateMaterial(LoogaBuiltInProfiles.UrpLitShader, "Apply Source");
            source.SetColor("_BaseColor", new Color(0.2f, 0.4f, 0.6f, 1f));
            source.SetFloat("_Smoothness", 0.3f);
            LoogaMaterialProfile profile = LoogaBuiltInProfiles.UrpLit();

            Material first = LoogaMaterialMigrator.Apply(source, profile, Folder);
            string guid = AssetDatabase.AssetPathToGUID(AssetDatabase.GetAssetPath(first));
            Assert.That(first.shader.name, Is.EqualTo(LoogaBuiltInProfiles.LoogaLitShader));
            Color baseColor = first.GetColor("_BaseColor");
            Assert.That(baseColor.r, Is.EqualTo(0.2f).Within(1e-5f));
            Assert.That(baseColor.g, Is.EqualTo(0.4f).Within(1e-5f));
            Assert.That(baseColor.b, Is.EqualTo(0.6f).Within(1e-5f));
            Assert.That(first.GetFloat("_BaseSmoothnessScale"), Is.EqualTo(0.3f).Within(1e-5f));

            source.SetFloat("_Smoothness", 0.7f);
            Material second = LoogaMaterialMigrator.Apply(source, profile, Folder);
            Assert.That(AssetDatabase.AssetPathToGUID(AssetDatabase.GetAssetPath(second)), Is.EqualTo(guid));
            Assert.That(second.GetFloat("_BaseSmoothnessScale"), Is.EqualTo(0.7f).Within(1e-5f));
        }

        [Test]
        public void UnmappedValueIsReportedAsLost()
        {
            Material source = CreateMaterial(LoogaBuiltInProfiles.UrpLitShader, "Lost Source");
            source.SetFloat("_Parallax", 0.05f);
            LoogaMigrationReport report = LoogaMaterialMigrator.Plan(source, LoogaBuiltInProfiles.UrpLit(), Folder);

            Assert.That(report.Lost.Exists(item => item.StartsWith("_Parallax")), Is.True, report.ToString());
        }

        [Test]
        public void UnlitProfileMovesTheColorToEmission()
        {
            Material source = CreateMaterial(LoogaBuiltInProfiles.UrpUnlitShader, "Unlit Source");
            source.SetColor("_BaseColor", Color.red);
            Material target = LoogaMaterialMigrator.Apply(source, LoogaBuiltInProfiles.UrpUnlit(), Folder);

            Assert.That(target.GetColor("_EmissionColor"), Is.EqualTo(Color.red));
            Assert.That(target.GetColor("_BaseColor"), Is.EqualTo(Color.black));
            Assert.That(target.IsKeywordEnabled("_EMISSION"), Is.True);
        }

        [Test]
        public void MotionRuleReadsTheKeyword()
        {
            Material source = CreateMaterial(LoogaBuiltInProfiles.UrpLitShader, "Motion Source");
            LoogaMaterialProfile profile = LoogaBuiltInProfiles.UrpLit();
            profile.SetMotion(LoogaMotionMode.KeywordOn, "_EMISSION");

            source.DisableKeyword("_EMISSION");
            Assert.That(LoogaMaterialMigrator.Plan(source, profile, Folder).Moves, Is.False);
            source.EnableKeyword("_EMISSION");
            Assert.That(LoogaMaterialMigrator.Plan(source, profile, Folder).Moves, Is.True);
        }
        #endregion

        #region Bakes
        [Test]
        public void GradeBakeAppliesDesaturationAndBrightness()
        {
            var color = new Color(0.6f, 0.3f, 0.1f, 1f);
            Texture2D texture = CreateTexture("Grade Input", color, srgb: true);
            Material source = CreateMaterial(LoogaBuiltInProfiles.UrpLitShader, "Grade Source");
            source.SetTexture("_BaseMap", texture);

            LoogaMaterialProfile profile = LoogaBuiltInProfiles.UrpLit();
            profile.Bakes.Add(new LoogaTextureBake
            {
                Target = "_BaseMap",
                Pass = LoogaMaterialBake.GradePass,
                SizeSource = "_BaseMap",
                Inputs = new List<LoogaPropertyRule> { new("_BaseMap", "_MainTex", LoogaPropertyKind.Texture) },
                Constants = new List<LoogaConstantRule>
                {
                    LoogaConstantRule.FloatValue("_Brightness", 1.5f),
                    LoogaConstantRule.FloatValue("_Desaturation", 1f)
                }
            });
            Material target = LoogaMaterialMigrator.Apply(source, profile, Folder);

            // The shader grades in linear space and the result is stored as sRGB.
            Color linear = color.linear;
            float gray = Mathf.LinearToGammaSpace((linear.r * 0.299f + linear.g * 0.587f + linear.b * 0.114f) * 1.5f);
            Color pixel = ReadPixel(target.GetTexture("_BaseMap"));
            Assert.That(pixel.r, Is.EqualTo(gray).Within(PixelTolerance));
            Assert.That(pixel.g, Is.EqualTo(gray).Within(PixelTolerance));
            Assert.That(pixel.b, Is.EqualTo(gray).Within(PixelTolerance));
        }

        [Test]
        public void PackBakeReadsStoredChannelsOfAnSrgbTexture()
        {
            var stored = new Color(0.2f, 0.7f, 0.4f, 1f);
            Texture2D texture = CreateTexture("Pack Input", stored, srgb: true);
            Material source = CreateMaterial(LoogaBuiltInProfiles.UrpLitShader, "Pack Source");
            source.SetTexture("_MetallicGlossMap", texture);

            LoogaMaterialProfile profile = LoogaBuiltInProfiles.UrpLit();
            profile.Bakes.Add(new LoogaTextureBake
            {
                Target = "_MetallicGlossMap",
                Pass = LoogaMaterialBake.PackPass,
                SizeSource = "_MetallicGlossMap",
                Linear = true,
                Inputs = new List<LoogaPropertyRule>
                {
                    new("_MetallicGlossMap", "_SourceR", LoogaPropertyKind.Texture),
                    new("_MetallicGlossMap", "_SourceA", LoogaPropertyKind.Texture)
                },
                Constants = new List<LoogaConstantRule>
                {
                    // R = stored G, A = 1 - stored R, G and B = constants 1 and 0 by remap.
                    LoogaConstantRule.ColorValue("_SelectR", new Color(0f, 1f, 0f, 0f)),
                    LoogaConstantRule.ColorValue("_SelectA", new Color(1f, 0f, 0f, 0f)),
                    LoogaConstantRule.ColorValue("_RemapA", new Color(1f, 0f, 0f, 0f)),
                    LoogaConstantRule.ColorValue("_RemapG", new Color(1f, 1f, 0f, 0f)),
                    LoogaConstantRule.ColorValue("_RemapB", new Color(0f, 0f, 0f, 0f))
                }
            });
            Material target = LoogaMaterialMigrator.Apply(source, profile, Folder);

            Color pixel = ReadPixel(target.GetTexture("_MetallicGlossMap"));
            Assert.That(pixel.r, Is.EqualTo(stored.g).Within(PixelTolerance));
            Assert.That(pixel.g, Is.EqualTo(1f).Within(PixelTolerance));
            Assert.That(pixel.b, Is.EqualTo(0f).Within(PixelTolerance));
            Assert.That(pixel.a, Is.EqualTo(1f - stored.r).Within(PixelTolerance));
        }
        #endregion

        #region Mesh Bakes
        [Test]
        public void MetaBakeDrawsTheSourceAlbedoInTheUvArea()
        {
            Texture2D texture = CreateGridTexture("Meta Input");
            Material source = CreateMaterial(LoogaBuiltInProfiles.UrpUnlitShader, "Meta Source");
            source.SetTexture("_BaseMap", texture);
            source.SetColor("_BaseColor", Color.white);
            LoogaMaterialProfile profile = LoogaBuiltInProfiles.UrpUnlit();
            profile.SetUvRegion("_BaseMap", 0);
            profile.Bakes.Add(new LoogaTextureBake
            {
                Target = "_BaseMap",
                Mode = LoogaBakeMode.SourceMetaPass,
                SizeSource = "_BaseMap"
            });
            Mesh quad = CreateQuad(new Rect(0.25f, 0.25f, 0.5f, 0.5f), 0f);
            try
            {
                var meshes = new[] { new LoogaBakeMesh(quad, 0) };
                Material target = LoogaMaterialMigrator.Apply(source, profile, Folder, meshes);

                // The area is source texels 2 to 5 of the 8 x 8 grid. Each baked texel holds the source texel color.
                Texture baked = target.GetTexture("_BaseMap");
                Assert.That(baked.width, Is.EqualTo(4));
                Assert.That(baked.height, Is.EqualTo(4));
                Assert.That(target.GetTextureScale("_BaseMap"), Is.EqualTo(new Vector2(2f, 2f)));
                Assert.That(target.GetTextureOffset("_BaseMap"), Is.EqualTo(new Vector2(-0.5f, -0.5f)));
                foreach (Vector2Int texel in new[] { new Vector2Int(0, 0), new Vector2Int(3, 1), new Vector2Int(1, 3) })
                {
                    Color expected = GridColor(texel.x + 2, texel.y + 2);
                    Color pixel = ReadPixel(baked, texel.x, texel.y);
                    Assert.That(pixel.r, Is.EqualTo(expected.r).Within(MeshBakeTolerance), texel.ToString());
                    Assert.That(pixel.g, Is.EqualTo(expected.g).Within(MeshBakeTolerance), texel.ToString());
                    Assert.That(pixel.a, Is.EqualTo(1f).Within(MeshBakeTolerance), texel.ToString());
                }

                // The texture rule cuts the same area from the source texture.
                Texture cut = target.GetTexture("_EmissionMap");
                Assert.That(cut.width, Is.EqualTo(4));
                Assert.That(ReadPixel(cut, 3, 1).r, Is.EqualTo(GridColor(5, 3).r).Within(MeshBakeTolerance));
            }
            finally
            {
                Object.DestroyImmediate(quad);
            }
        }

        [Test]
        public void AttributeBakeWritesTheUv1Gradient()
        {
            Material source = CreateMaterial(LoogaBuiltInProfiles.UrpLitShader, "Attribute Source");
            LoogaMaterialProfile profile = LoogaBuiltInProfiles.UrpLit();
            profile.Bakes.Add(AttributeBake("_MetallicGlossMap"));
            Mesh quad = CreateQuad(new Rect(0f, 0f, 1f, 1f), 0f, gradient: true);
            try
            {
                Material target = LoogaMaterialMigrator.Apply(source, profile, Folder, new[] { new LoogaBakeMesh(quad, 0) });

                // UV1.y goes from 0 at the bottom edge to 1 at the top edge. The bake is 256 texels high.
                Texture baked = target.GetTexture("_MetallicGlossMap");
                Assert.That(ReadPixel(baked, 10, 0).r, Is.EqualTo(0.5f / 256f).Within(MeshBakeTolerance));
                Assert.That(ReadPixel(baked, 10, 128).r, Is.EqualTo(128.5f / 256f).Within(MeshBakeTolerance));
                Assert.That(ReadPixel(baked, 10, 255).r, Is.EqualTo(255.5f / 256f).Within(MeshBakeTolerance));
            }
            finally
            {
                Object.DestroyImmediate(quad);
            }
        }

        [Test]
        public void OverlappingIslandsAreReported()
        {
            Material source = CreateMaterial(LoogaBuiltInProfiles.UrpLitShader, "Overlap Source");
            LoogaMaterialProfile profile = LoogaBuiltInProfiles.UrpLit();
            profile.Bakes.Add(AttributeBake("_MetallicGlossMap"));
            Mesh low = CreateQuad(new Rect(0f, 0f, 1f, 1f), 0.2f);
            Mesh high = CreateQuad(new Rect(0f, 0f, 1f, 1f), 0.8f);
            var both = new Mesh();
            both.CombineMeshes(new[] { new CombineInstance { mesh = low }, new CombineInstance { mesh = high } }, true, false);
            try
            {
                var notes = new List<string>();
                LoogaMaterialMigrator.Apply(source, profile, Folder, new[] { new LoogaBakeMesh(both, 0) }, notes);

                string note = notes.Find(item => item.StartsWith("_MetallicGlossMap"));
                Assert.That(note, Does.Contain("100 % under more than one triangle"), string.Join("\n", notes));
                Assert.That(note, Does.Contain("100 % change with the draw order"), note);
            }
            finally
            {
                Object.DestroyImmediate(low);
                Object.DestroyImmediate(high);
                Object.DestroyImmediate(both);
            }
        }

        [Test]
        public void CutNormalMapKeepsTheNormals()
        {
            var encoded = new Color(0.8f, 0.5f, 0.9f, 1f);
            Texture2D normal = CreateTexture("Cut Normal", encoded, srgb: false, size: 8, normalMap: true);
            Material source = CreateMaterial(LoogaBuiltInProfiles.UrpLitShader, "Cut Source");
            source.SetTexture("_BumpMap", normal);
            LoogaMaterialProfile profile = LoogaBuiltInProfiles.UrpLit();
            profile.SetUvRegion("_BaseMap", 0);
            Mesh quad = CreateQuad(new Rect(0.5f, 0f, 0.5f, 0.5f), 0f);
            try
            {
                Material target = LoogaMaterialMigrator.Apply(source, profile, Folder, new[] { new LoogaBakeMesh(quad, 0) });

                Texture cut = target.GetTexture("_BumpMap");
                var importer = (TextureImporter)AssetImporter.GetAtPath(AssetDatabase.GetAssetPath(cut));
                Assert.That(importer.textureType, Is.EqualTo(TextureImporterType.NormalMap));
                Assert.That(cut.width, Is.EqualTo(4));
                Color pixel = ReadPixel(cut, 2, 2);
                Assert.That(pixel.r, Is.EqualTo(encoded.r).Within(MeshBakeTolerance));
                Assert.That(pixel.g, Is.EqualTo(encoded.g).Within(MeshBakeTolerance));
                Assert.That(pixel.b, Is.EqualTo(encoded.b).Within(MeshBakeTolerance));
                Assert.That(target.GetTextureOffset("_BaseMap"), Is.EqualTo(new Vector2(-1f, 0f)));
            }
            finally
            {
                Object.DestroyImmediate(quad);
            }
        }

        [Test]
        public void MeshBakeWithoutMeshesIsAPlanError()
        {
            Material source = CreateMaterial(LoogaBuiltInProfiles.UrpLitShader, "No Mesh Source");
            LoogaMaterialProfile profile = LoogaBuiltInProfiles.UrpLit();
            profile.Bakes.Add(AttributeBake("_MetallicGlossMap"));

            LoogaMigrationReport report = LoogaMaterialMigrator.Plan(source, profile, Folder);
            Assert.That(string.Join(" ", report.Errors), Does.Contain("give the meshes"));
        }
        #endregion

        #region Contract
        [Test]
        public void ContractPassesLoogaLitAndFailsUrpLit()
        {
            Material looga = CreateMaterial(LoogaBuiltInProfiles.LoogaLitShader, "Contract Looga");
            Material urp = CreateMaterial(LoogaBuiltInProfiles.UrpLitShader, "Contract Urp");

            Assert.That(LoogaShaderContract.Check(looga), Is.Empty);
            List<string> failures = LoogaShaderContract.Check(urp);
            Assert.That(failures, Is.Not.Empty);
            Assert.That(string.Join(" ", failures), Does.Contain("VgResolve"));
        }

        [Test]
        public void AuditListsOnlyMaterialsThatBreakTheContract()
        {
            // New objects go to the active scene, so the temporary scene is active while the test runs.
            Scene previous = SceneManager.GetActiveScene();
            Scene scene = EditorSceneManager.NewScene(NewSceneSetup.EmptyScene, NewSceneMode.Additive);
            SceneManager.SetActiveScene(scene);
            try
            {
                Material looga = CreateMaterial(LoogaBuiltInProfiles.LoogaLitShader, "Audit Looga");
                Material urp = CreateMaterial(LoogaBuiltInProfiles.UrpLitShader, "Audit Urp");
                var root = new GameObject("Audit Root");
                CreateCube(root, "Looga Cube", looga);
                CreateCube(root, "Urp Cube", urp);

                List<LoogaAuditEntry> entries = LoogaShaderAudit.Run(scene, null, includeInstances: false);
                Assert.That(entries.Count, Is.EqualTo(1), LoogaShaderAudit.Format(entries));
                Assert.That(entries[0].Material, Is.EqualTo(urp));
                Assert.That(entries[0].Owners, Does.Contain("Audit Root/Urp Cube"));

                var settings = ScriptableObject.CreateInstance<LoogaShaderAuditSettings>();
                var serialized = new SerializedObject(settings);
                SerializedProperty paths = serialized.FindProperty("_exemptPaths");
                paths.arraySize = 1;
                paths.GetArrayElementAtIndex(0).stringValue = "Audit Root/Urp Cube";
                serialized.ApplyModifiedPropertiesWithoutUndo();
                Assert.That(LoogaShaderAudit.Run(scene, settings, includeInstances: false), Is.Empty);
                Object.DestroyImmediate(settings);
            }
            finally
            {
                if (previous.IsValid()) SceneManager.SetActiveScene(previous);
                EditorSceneManager.CloseScene(scene, true);
            }
        }
        #endregion

        #region Helpers
        private static Material CreateMaterial(string shaderName, string name)
        {
            var material = new Material(Shader.Find(shaderName)) { name = name };
            AssetDatabase.CreateAsset(material, $"{Folder}/{name}.mat");
            return material;
        }

        private static Texture2D CreateTexture(string name, Color color, bool srgb, int size = 4, bool normalMap = false)
        {
            var pixels = new Color[size * size];
            for (int i = 0; i < pixels.Length; i++)
            {
                pixels[i] = color;
            }
            return SaveTexture(name, pixels, size, srgb, normalMap);
        }

        // An 8 x 8 texture with a different stored color in each texel (GridColor).
        private static Texture2D CreateGridTexture(string name)
        {
            var pixels = new Color[64];
            for (int y = 0; y < 8; y++)
            {
                for (int x = 0; x < 8; x++)
                {
                    pixels[y * 8 + x] = GridColor(x, y);
                }
            }
            return SaveTexture(name, pixels, 8, srgb: true, normalMap: false);
        }

        private static Color GridColor(int x, int y)
        {
            return new Color(x / 7f, y / 7f, 0.5f, 1f);
        }

        private static Texture2D SaveTexture(string name, Color[] pixels, int size, bool srgb, bool normalMap)
        {
            var texture = new Texture2D(size, size, TextureFormat.RGBA32, false);
            texture.SetPixels(pixels);
            string path = $"{Folder}/{name}.png";
            File.WriteAllBytes(path, texture.EncodeToPNG());
            Object.DestroyImmediate(texture);

            AssetDatabase.ImportAsset(path, ImportAssetOptions.ForceSynchronousImport);
            var importer = (TextureImporter)AssetImporter.GetAtPath(path);
            if (normalMap)
            {
                importer.textureType = TextureImporterType.NormalMap;
            }
            importer.sRGBTexture = srgb;
            importer.textureCompression = TextureImporterCompression.Uncompressed;
            importer.mipmapEnabled = false;
            importer.filterMode = FilterMode.Point;
            importer.SaveAndReimport();
            return AssetDatabase.LoadAssetAtPath<Texture2D>(path);
        }

        // Reads the stored bytes of a baked PNG (no import conversion).
        private static Color ReadPixel(Texture texture, int x = 1, int y = 1)
        {
            byte[] png = File.ReadAllBytes(AssetDatabase.GetAssetPath(texture));
            var image = new Texture2D(2, 2, TextureFormat.RGBA32, false, true);
            image.LoadImage(png);
            Color pixel = image.GetPixel(x, y);
            Object.DestroyImmediate(image);
            return pixel;
        }

        // A quad that covers the UV0 area. UV1.y is the constant, or 0 at the bottom edge to 1 at the top edge.
        private static Mesh CreateQuad(Rect uv, float uv1, bool gradient = false)
        {
            var quad = new Mesh { name = "Bake Quad" };
            quad.SetVertices(new[] { Vector3.zero, Vector3.right, new Vector3(1f, 1f, 0f), Vector3.up });
            quad.SetUVs(0, new[]
            {
                new Vector2(uv.xMin, uv.yMin), new Vector2(uv.xMax, uv.yMin), new Vector2(uv.xMax, uv.yMax),
                new Vector2(uv.xMin, uv.yMax)
            });
            quad.SetUVs(1, gradient
                ? new[] { Vector2.zero, Vector2.zero, Vector2.up, Vector2.up }
                : new[] { new Vector2(0f, uv1), new Vector2(0f, uv1), new Vector2(0f, uv1), new Vector2(0f, uv1) });
            quad.SetTriangles(new[] { 0, 1, 2, 0, 2, 3 }, 0);
            return quad;
        }

        // R = UV1.y. G, B and A are constants by their remaps.
        private static LoogaTextureBake AttributeBake(string target)
        {
            return new LoogaTextureBake
            {
                Target = target,
                Mode = LoogaBakeMode.MeshAttribute,
                Attribute = LoogaMeshAttribute.UV1,
                Linear = true,
                Constants = new List<LoogaConstantRule>
                {
                    LoogaConstantRule.ColorValue("_SelectR", new Color(0f, 1f, 0f, 0f)),
                    LoogaConstantRule.ColorValue("_RemapG", new Color(0f, 0f, 0f, 0f)),
                    LoogaConstantRule.ColorValue("_RemapB", new Color(0f, 0f, 0f, 0f)),
                    LoogaConstantRule.ColorValue("_RemapA", new Color(1f, 1f, 0f, 0f))
                }
            };
        }

        private static void CreateCube(GameObject parent, string name, Material material)
        {
            GameObject cube = GameObject.CreatePrimitive(PrimitiveType.Cube);
            cube.name = name;
            cube.transform.SetParent(parent.transform);
            cube.GetComponent<MeshRenderer>().sharedMaterial = material;
        }
        #endregion
    }
}
