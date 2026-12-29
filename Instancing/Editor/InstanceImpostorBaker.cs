using System;
using System.Collections.Generic;
using System.IO;
using UnityEditor;
using UnityEngine;
using UnityEngine.Rendering;
using Object = UnityEngine.Object;

namespace LoogaSoft.Instancing.Editor
{
    /// <summary>Settings for one non-destructive impostor bake.</summary>
    [Serializable]
    public struct InstanceImpostorBakeSettings
    {
        public InstanceImpostorMode Mode;
        [Range(32, 512)] public int TileResolution;
        [Range(2, 16)] public int OctahedralGrid;
        [Range(0.001f, 0.25f)] public float TransitionHeight;

        public static InstanceImpostorBakeSettings Default => new()
        {
            Mode = InstanceImpostorMode.Octahedral,
            TileResolution = 128,
            OctahedralGrid = 8,
            TransitionHeight = 0.01f
        };

        internal void Validate()
        {
            if (TileResolution < 32 || TileResolution > 512 || (TileResolution & (TileResolution - 1)) != 0)
            {
                throw new ArgumentException("Tile resolution must be a power of two from 32 through 512.");
            }
            if (OctahedralGrid < 2 || OctahedralGrid > 16)
            {
                throw new ArgumentOutOfRangeException(nameof(OctahedralGrid));
            }
            if (!float.IsFinite(TransitionHeight) || TransitionHeight <= 0 || TransitionHeight > 0.25f)
            {
                throw new ArgumentOutOfRangeException(nameof(TransitionHeight));
            }
        }
    }

    /// <summary>Bakes relightable cross-card and octahedral impostors from ordinary prefabs.</summary>
    public static class InstanceImpostorBaker
    {
        private const string ImpostorShader = "Looga/Instancing/Relightable Impostor";
        private const string CaptureShader = "Hidden/Looga/Instancing/Impostor Capture";
        // The impostor alpha cut when no source material clips alpha.
        private const float OpaqueCutoff = 0.5f;

        private static readonly int CaptureModeId = Shader.PropertyToID("_LoogaImpostorCaptureMode");
        private static readonly int CaptureViewId = Shader.PropertyToID("_LoogaImpostorCaptureView");
        private static readonly int CaptureCrownId = Shader.PropertyToID("_LoogaImpostorCaptureCrown");
        private static readonly int CaptureCrownSizeId = Shader.PropertyToID("_LoogaImpostorCaptureCrownSize");

        /// <summary>Create derived textures, mesh, material, prefab, and metadata beside the requested asset path.</summary>
        public static InstanceImpostorAsset Bake(GameObject sourcePrefab, InstanceImpostorBakeSettings settings, string assetPath)
        {
            if (!sourcePrefab) throw new ArgumentNullException(nameof(sourcePrefab));
            settings.Validate();
            if (string.IsNullOrWhiteSpace(assetPath) || !assetPath.StartsWith("Assets/", StringComparison.Ordinal) ||
                !assetPath.EndsWith(".asset", StringComparison.OrdinalIgnoreCase))
            {
                throw new ArgumentException("Use an Assets path with an .asset extension.", nameof(assetPath));
            }
            if (sourcePrefab.GetComponentsInChildren<SkinnedMeshRenderer>(true).Length != 0)
            {
                throw new NotSupportedException("Bake static MeshRenderers. Skinned meshes need an animation-specific impostor path.");
            }

            assetPath = AssetDatabase.GenerateUniqueAssetPath(assetPath);
            string directory = Path.GetDirectoryName(assetPath)?.Replace('\\', '/');
            if (string.IsNullOrEmpty(directory) || !AssetDatabase.IsValidFolder(directory))
            {
                throw new DirectoryNotFoundException("Create the output folder before the bake.");
            }
            string stem = Path.GetFileNameWithoutExtension(assetPath);
            Bounds bounds = CalculateBounds(sourcePrefab);
            Vector2Int grid = settings.Mode == InstanceImpostorMode.CrossCard ? new Vector2Int(2, 2) :
                new Vector2Int(settings.OctahedralGrid, settings.OctahedralGrid);
            Texture2D[] atlases = CaptureAtlases(sourcePrefab, bounds, settings.Mode, grid, settings.TileResolution,
                out float cutoff);
            Texture2D albedo = atlases[0];
            Texture2D normals = atlases[1];
            Texture2D mask = atlases[2];
            albedo.name = stem + " AlbedoOpacity";
            normals.name = stem + " ObjectNormals";
            mask.name = stem + " MaterialMask";
            CompressAtlases(albedo, normals, mask);
            Mesh mesh = settings.Mode == InstanceImpostorMode.CrossCard ? CreateCrossCardMesh(bounds, 3, 4) : CreateBillboardMesh(bounds);
            mesh.name = stem + " Mesh";
            Shader shader = Shader.Find(ImpostorShader);
            if (!shader || !shader.isSupported) throw new InvalidOperationException("The Looga impostor shader is unavailable.");
            var material = new Material(shader) { name = stem + " Material", enableInstancing = true };
            material.SetTexture("_BaseMap", albedo);
            material.SetTexture("_NormalAtlas", normals);
            material.SetTexture("_MaterialAtlas", mask);
            material.SetVector("_ViewGrid", new Vector4(grid.x, grid.y, 0, 0));
            material.SetFloat("_ImpostorMode", settings.Mode == InstanceImpostorMode.Octahedral ? 1 : 0);
            material.SetVector("_BoundsMin", bounds.min);
            material.SetVector("_BoundsSize", bounds.size);
            material.SetFloat("_Cutoff", cutoff);

            string albedoPath = directory + "/" + stem + "-Albedo.asset";
            string normalPath = directory + "/" + stem + "-Normals.asset";
            string maskPath = directory + "/" + stem + "-Material.asset";
            string meshPath = directory + "/" + stem + "-Mesh.asset";
            string materialPath = directory + "/" + stem + "-Material.mat";
            string prefabPath = directory + "/" + stem + "-Compiled.prefab";
            AssetDatabase.CreateAsset(albedo, albedoPath);
            AssetDatabase.CreateAsset(normals, normalPath);
            AssetDatabase.CreateAsset(mask, maskPath);
            AssetDatabase.CreateAsset(mesh, meshPath);
            AssetDatabase.CreateAsset(material, materialPath);

            GameObject compiled = BuildCompiledPrefab(sourcePrefab, mesh, material, settings.TransitionHeight);
            GameObject prefab = PrefabUtility.SaveAsPrefabAsset(compiled, prefabPath);
            Object.DestroyImmediate(compiled);
            var asset = ScriptableObject.CreateInstance<InstanceImpostorAsset>();
            asset.Configure(sourcePrefab, prefab, settings.Mode, albedo, normals, mask, mesh, material, grid, bounds);
            AssetDatabase.CreateAsset(asset, assetPath);
            AssetDatabase.SaveAssets();
            return asset;
        }

        /// <summary>
        /// Capture the atlases of a compiled impostor prefab again from its first LOD.
        /// The texture, mesh, material, and prefab assets keep their GUIDs.
        /// </summary>
        /// <param name="compiledPrefab">A prefab from <see cref="Bake"/>: its last LOD draws the impostor.</param>
        /// <returns>The number of atlas tiles that have no opaque texel.</returns>
        public static int RebakeAtlases(GameObject compiledPrefab)
        {
            if (!compiledPrefab) throw new ArgumentNullException(nameof(compiledPrefab));
            var group = compiledPrefab.GetComponent<LODGroup>();
            LOD[] lods = group ? group.GetLODs() : Array.Empty<LOD>();
            if (lods.Length < 2) throw new ArgumentException("The prefab needs a source LOD and an impostor LOD.", nameof(compiledPrefab));
            Renderer impostor = Array.Find(lods[^1].renderers, item => item && item.sharedMaterial &&
                item.sharedMaterial.shader.name == ImpostorShader);
            if (!impostor) throw new ArgumentException("The last LOD has no Looga impostor renderer.", nameof(compiledPrefab));
            Material material = impostor.sharedMaterial;
            var albedo = material.GetTexture("_BaseMap") as Texture2D;
            var normals = material.GetTexture("_NormalAtlas") as Texture2D;
            var mask = material.GetTexture("_MaterialAtlas") as Texture2D;
            Mesh mesh = impostor.GetComponent<MeshFilter>() ? impostor.GetComponent<MeshFilter>().sharedMesh : null;
            if (!albedo || !normals || !mask || !mesh || !EditorUtility.IsPersistent(albedo) || !EditorUtility.IsPersistent(mesh))
            {
                throw new InvalidOperationException("The impostor material needs saved atlases and a saved mesh.");
            }

            Vector4 viewGrid = material.GetVector("_ViewGrid");
            var grid = new Vector2Int(Mathf.RoundToInt(viewGrid.x), Mathf.RoundToInt(viewGrid.y));
            InstanceImpostorMode mode = material.GetFloat("_ImpostorMode") > 0.5f ? InstanceImpostorMode.Octahedral :
                InstanceImpostorMode.CrossCard;
            Vector3 boundsMin = material.GetVector("_BoundsMin");
            Vector3 boundsSize = material.GetVector("_BoundsSize");
            var bounds = new Bounds(boundsMin + boundsSize * 0.5f, boundsSize);
            int tileSize = albedo.width / Mathf.Max(1, grid.x);
            if (grid.x < 1 || grid.y < 1 || tileSize < 1 || boundsSize.sqrMagnitude <= 0)
            {
                throw new InvalidOperationException("The impostor material has an invalid view grid or bounds.");
            }

            Texture2D[] atlases = CaptureAtlases(compiledPrefab, bounds, mode, grid, tileSize, out float cutoff);
            Mesh captured = mode == InstanceImpostorMode.CrossCard ? CreateCrossCardMesh(bounds, 3, 4) : CreateBillboardMesh(bounds);
            int emptyTiles = CountEmptyTiles(atlases[0], grid, tileSize);
            CompressAtlases(atlases[0], atlases[1], atlases[2]);
            try
            {
                CopyInPlace(atlases[0], albedo);
                CopyInPlace(atlases[1], normals);
                CopyInPlace(atlases[2], mask);
                CopyInPlace(captured, mesh);
            }
            finally
            {
                foreach (Texture2D atlas in atlases)
                {
                    Object.DestroyImmediate(atlas);
                }
                Object.DestroyImmediate(captured);
            }
            material.SetFloat("_Cutoff", cutoff);
            EditorUtility.SetDirty(material);
            AssetDatabase.SaveAssets();
            return emptyTiles;
        }

        /// <summary>Create crossed vertical cards with one captured view assigned to each card.</summary>
        public static Mesh CreateCrossCardMesh(Bounds bounds, int cardCount = 3, int viewCount = 4)
        {
            if (cardCount < 2 || cardCount > 8 || viewCount < 1) throw new ArgumentOutOfRangeException();
            var vertices = new List<Vector3>(cardCount * 4);
            var normals = new List<Vector3>(cardCount * 4);
            var uv = new List<Vector2>(cardCount * 4);
            var frames = new List<Vector2>(cardCount * 4);
            var triangles = new List<int>(cardCount * 6);
            Vector2 extents = CaptureExtents(bounds, InstanceImpostorMode.CrossCard);
            for (int card = 0; card < cardCount; card++)
            {
                float angle = card * Mathf.PI / cardCount;
                Vector3 axis = new Vector3(Mathf.Cos(angle), 0, Mathf.Sin(angle)) * extents.x;
                int start = vertices.Count;
                vertices.Add(bounds.center - axis + Vector3.down * extents.y);
                vertices.Add(bounds.center + axis + Vector3.down * extents.y);
                vertices.Add(bounds.center + axis + Vector3.up * extents.y);
                vertices.Add(bounds.center - axis + Vector3.up * extents.y);
                Vector3 normal = Vector3.Cross(Vector3.up, axis).normalized;
                for (int i = 0; i < 4; i++)
                {
                    normals.Add(normal);
                    frames.Add(new Vector2(Mathf.Round(card * (float)viewCount / cardCount) % viewCount, 0));
                }
                uv.Add(new Vector2(0, 0)); uv.Add(new Vector2(1, 0)); uv.Add(new Vector2(1, 1)); uv.Add(new Vector2(0, 1));
                triangles.Add(start); triangles.Add(start + 2); triangles.Add(start + 1);
                triangles.Add(start); triangles.Add(start + 3); triangles.Add(start + 2);
            }
            var mesh = new Mesh();
            mesh.SetVertices(vertices);
            mesh.SetNormals(normals);
            mesh.SetUVs(0, uv);
            mesh.SetUVs(1, frames);
            mesh.SetTriangles(triangles, 0);
            mesh.bounds = bounds;
            return mesh;
        }

        /// <summary>
        /// Create one vertical card with the size of the octahedral capture view. The shader selects and faces the views.
        /// </summary>
        public static Mesh CreateBillboardMesh(Bounds bounds)
        {
            Vector2 extents = CaptureExtents(bounds, InstanceImpostorMode.Octahedral);
            var mesh = new Mesh();
            mesh.vertices = new[]
            {
                bounds.center + new Vector3(-extents.x, -extents.y, 0),
                bounds.center + new Vector3(extents.x, -extents.y, 0),
                bounds.center + new Vector3(extents.x, extents.y, 0),
                bounds.center + new Vector3(-extents.x, extents.y, 0)
            };
            mesh.normals = new[] { Vector3.forward, Vector3.forward, Vector3.forward, Vector3.forward };
            mesh.uv = new[] { new Vector2(0, 0), new Vector2(1, 0), new Vector2(1, 1), new Vector2(0, 1) };
            mesh.uv2 = new[] { Vector2.zero, Vector2.zero, Vector2.zero, Vector2.zero };
            mesh.triangles = new[] { 0, 2, 1, 0, 3, 2 };
            // The card turns to the camera, so the bounds hold the card in every direction.
            mesh.bounds = new Bounds(bounds.center, Vector3.one * (2 * extents.x));
            return mesh;
        }

        /// <summary>Decode the center of one octahedral atlas cell.</summary>
        public static Vector3 DecodeOctahedralView(int x, int y, int grid)
        {
            float px = ((x + 0.5f) / grid) * 2 - 1;
            float pz = ((y + 0.5f) / grid) * 2 - 1;
            var direction = new Vector3(px, 1 - Mathf.Abs(px) - Mathf.Abs(pz), pz);
            if (direction.y < 0)
            {
                float oldX = direction.x;
                direction.x = (1 - Mathf.Abs(direction.z)) * Mathf.Sign(oldX);
                direction.z = (1 - Mathf.Abs(oldX)) * Mathf.Sign(direction.z);
            }
            return direction.normalized;
        }

        // Half width and half height of one capture view and of the impostor card. An octahedral view can look from any
        // direction, so it holds the bounding sphere. The cross cards keep the vertical source bounds.
        private static Vector2 CaptureExtents(Bounds bounds, InstanceImpostorMode mode)
        {
            if (mode == InstanceImpostorMode.Octahedral) return Vector2.one * bounds.extents.magnitude;
            return new Vector2(Mathf.Max(bounds.extents.x, bounds.extents.z), bounds.extents.y);
        }

        // Albedo, object normal, and material atlases of the first LOD of the source. URP does not run
        // Camera.RenderWithShader, so a command buffer draws each renderer with a capture copy of its material.
        private static Texture2D[] CaptureAtlases(GameObject source, Bounds bounds, InstanceImpostorMode mode,
            Vector2Int grid, int tileSize, out float cutoff)
        {
            Shader captureShader = Shader.Find(CaptureShader);
            if (!captureShader) throw new InvalidOperationException("The Looga impostor capture shader is unavailable.");
            Renderer[] renderers = CaptureRenderers(source);
            Matrix4x4 rootInverse = source.transform.worldToLocalMatrix;
            var materials = new Dictionary<Material, Material>();
            var atlases = new Texture2D[3];
            var command = new CommandBuffer { name = "Looga impostor capture" };
            RenderTexture previous = RenderTexture.active;
            RenderTexture colorTarget = null;
            RenderTexture linearTarget = null;
            cutoff = float.MaxValue;
            try
            {
                foreach (Renderer renderer in renderers)
                {
                    foreach (Material item in renderer.sharedMaterials)
                    {
                        if (!item || materials.ContainsKey(item)) continue;
                        materials.Add(item, CreateCaptureMaterial(captureShader, item, ref cutoff));
                    }
                }
                if (cutoff == float.MaxValue)
                {
                    cutoff = OpaqueCutoff;
                }

                colorTarget = CreateTarget(tileSize, RenderTextureReadWrite.sRGB);
                linearTarget = CreateTarget(tileSize, RenderTextureReadWrite.Linear);
                Vector2 extents = CaptureExtents(bounds, mode);
                float distance = bounds.size.magnitude * 1.5f + 1;
                float far = Mathf.Max(10, bounds.size.magnitude * 4);
                // No texture flip: ReadPixels then reads the view with its top row at the top of the tile.
                Matrix4x4 projection = GL.GetGPUProjectionMatrix(
                    Matrix4x4.Ortho(-extents.x, extents.x, -extents.y, extents.y, 0.01f, far), false);
                for (int captureMode = 0; captureMode < 3; captureMode++)
                {
                    bool linear = captureMode != 0;
                    RenderTexture target = linear ? linearTarget : colorTarget;
                    var atlas = new Texture2D(tileSize * grid.x, tileSize * grid.y, TextureFormat.RGBA32, true, linear);
                    atlases[captureMode] = atlas;
                    for (int y = 0; y < grid.y; y++)
                    {
                        for (int x = 0; x < grid.x; x++)
                        {
                            Vector3 direction = mode == InstanceImpostorMode.CrossCard ?
                                Quaternion.Euler(0, (y * grid.x + x) * 90, 0) * Vector3.forward :
                                DecodeOctahedralView(x, y, grid.x);
                            Vector3 up = Mathf.Abs(Vector3.Dot(direction, Vector3.up)) > 0.98f ? Vector3.forward : Vector3.up;
                            Matrix4x4 view = Matrix4x4.TRS(bounds.center + direction * distance,
                                Quaternion.LookRotation(-direction, up), new Vector3(1, 1, -1)).inverse;
                            command.Clear();
                            command.SetRenderTarget(target);
                            command.ClearRenderTarget(true, true, Color.clear);
                            command.SetViewProjectionMatrices(view, projection);
                            command.SetGlobalInt(CaptureModeId, captureMode);
                            command.SetGlobalVector(CaptureViewId, direction);
                            DrawRenderers(command, renderers, rootInverse, materials);
                            Graphics.ExecuteCommandBuffer(command);
                            RenderTexture.active = target;
                            atlas.ReadPixels(new Rect(0, 0, tileSize, tileSize), x * tileSize, y * tileSize, false);
                            RenderTexture.active = previous;
                        }
                    }
                }
                DilateAtlases(atlases, tileSize);
                PreserveAlphaCoverage(atlases[0], tileSize, cutoff);
                return atlases;
            }
            catch
            {
                foreach (Texture2D atlas in atlases)
                {
                    if (atlas)
                    {
                        Object.DestroyImmediate(atlas);
                    }
                }
                throw;
            }
            finally
            {
                RenderTexture.active = previous;
                Shader.SetGlobalInt(CaptureModeId, 0);
                command.Release();
                if (colorTarget)
                {
                    Object.DestroyImmediate(colorTarget);
                }
                if (linearTarget)
                {
                    Object.DestroyImmediate(linearTarget);
                }
                foreach (Material capture in materials.Values)
                {
                    Object.DestroyImmediate(capture);
                }
            }
        }

        // The first LOD of a LOD group, or every enabled mesh renderer of a source without one.
        private static Renderer[] CaptureRenderers(GameObject source)
        {
            var group = source.GetComponentInChildren<LODGroup>(true);
            LOD[] lods = group ? group.GetLODs() : Array.Empty<LOD>();
            Renderer[] candidates = lods.Length > 0 ? lods[0].renderers : source.GetComponentsInChildren<Renderer>(true);
            var result = new List<Renderer>();
            foreach (Renderer renderer in candidates)
            {
                if (renderer is MeshRenderer && renderer.enabled && renderer.TryGetComponent(out MeshFilter filter) &&
                    filter.sharedMesh)
                {
                    result.Add(renderer);
                }
            }
            if (result.Count == 0) throw new ArgumentException("The source has no enabled mesh renderer to capture.");
            return result.ToArray();
        }

        // The capture copy reads only _BaseMap and _BaseColor. The lowest cut of the clipping materials becomes the
        // impostor cut, so the impostor keeps the same leaves as the source.
        private static Material CreateCaptureMaterial(Shader shader, Material source, ref float cutoff)
        {
            var capture = new Material(shader) { name = source.name + " (capture)", hideFlags = HideFlags.HideAndDontSave };
            capture.CopyPropertiesFromMaterial(source);
            if (!source.HasProperty("_BaseMap") && source.HasProperty("_MainTex"))
            {
                capture.SetTexture("_BaseMap", source.GetTexture("_MainTex"));
                capture.SetTextureScale("_BaseMap", source.GetTextureScale("_MainTex"));
                capture.SetTextureOffset("_BaseMap", source.GetTextureOffset("_MainTex"));
            }
            if (!source.HasProperty("_BaseColor") && source.HasProperty("_Color"))
            {
                capture.SetColor("_BaseColor", source.GetColor("_Color"));
            }
            bool clips = source.HasProperty("_AlphaClip") ? source.GetFloat("_AlphaClip") > 0.5f :
                source.IsKeywordEnabled("_ALPHATEST_ON") || source.GetTag("RenderType", false) == "TransparentCutout";
            capture.SetFloat("_CaptureOpaque", clips ? 0 : 1);
            // Only leaves get the crown normals. Bark keeps its own normals.
            if (!clips)
            {
                capture.SetFloat("_CrownNormals", 0);
            }
            if (clips && source.HasProperty("_Cutoff"))
            {
                cutoff = Mathf.Min(cutoff, source.GetFloat("_Cutoff"));
            }
            return capture;
        }

        private static RenderTexture CreateTarget(int tileSize, RenderTextureReadWrite readWrite)
        {
            return new RenderTexture(tileSize, tileSize, 24, RenderTextureFormat.ARGB32, readWrite)
            {
                antiAliasing = 1,
                hideFlags = HideFlags.HideAndDontSave
            };
        }

        // Each part gets the canopy crown that Looga Instancing fits to it (InstanceRenderer.CanopyCrowns): the submesh
        // bounds in mesh space, with the larger horizontal extent as the horizontal radius.
        private static void DrawRenderers(CommandBuffer command, Renderer[] renderers, Matrix4x4 rootInverse,
            Dictionary<Material, Material> materials)
        {
            var crown = new MaterialPropertyBlock();
            foreach (Renderer renderer in renderers)
            {
                Mesh mesh = renderer.GetComponent<MeshFilter>().sharedMesh;
                Material[] shared = renderer.sharedMaterials;
                Matrix4x4 matrix = rootInverse * renderer.localToWorldMatrix;
                for (int submesh = 0; submesh < mesh.subMeshCount && submesh < shared.Length; submesh++)
                {
                    if (!shared[submesh]) continue;
                    Bounds part = mesh.GetSubMesh(submesh).bounds;
                    crown.SetVector(CaptureCrownId, new Vector4(part.center.x, part.center.y, part.center.z,
                        Mathf.Max(part.extents.x, part.extents.z)));
                    crown.SetVector(CaptureCrownSizeId, new Vector4(part.extents.y, 0, 0, 0));
                    command.DrawMesh(mesh, matrix, materials[shared[submesh]], submesh, 0, crown);
                }
            }
        }

        // Each empty texel takes the colour and normal of the nearest opaque texel in the same tile. Without this the
        // mips mix the clear colour into the edges and far impostors get a dark outline. Alpha stays the coverage.
        private static void DilateAtlases(Texture2D[] atlases, int tileSize)
        {
            int width = atlases[0].width;
            int height = atlases[0].height;
            Color32[] albedo = atlases[0].GetPixels32();
            var nearest = new int[albedo.Length];
            var queue = new int[albedo.Length];
            int head = 0;
            int tail = 0;
            for (int index = 0; index < albedo.Length; index++)
            {
                nearest[index] = albedo[index].a > 0 ? index : -1;
                if (nearest[index] >= 0) queue[tail++] = index;
            }
            while (head < tail)
            {
                int index = queue[head++];
                int x = index % width;
                int y = index / width;
                for (int side = 0; side < 4; side++)
                {
                    int nx = x + (side == 0 ? -1 : side == 1 ? 1 : 0);
                    int ny = y + (side == 2 ? -1 : side == 3 ? 1 : 0);
                    if (nx < 0 || ny < 0 || nx >= width || ny >= height) continue;
                    if (nx / tileSize != x / tileSize || ny / tileSize != y / tileSize) continue;
                    int next = ny * width + nx;
                    if (nearest[next] >= 0) continue;
                    nearest[next] = nearest[index];
                    queue[tail++] = next;
                }
            }
            for (int atlasIndex = 0; atlasIndex < atlases.Length; atlasIndex++)
            {
                Color32[] pixels = atlasIndex == 0 ? albedo : atlases[atlasIndex].GetPixels32();
                // The material atlas alpha holds emission, not coverage, so it takes the source alpha too.
                bool keepAlpha = atlasIndex != 2;
                for (int index = 0; index < pixels.Length; index++)
                {
                    int source = nearest[index];
                    if (source < 0 || source == index) continue;
                    Color32 value = pixels[source];
                    pixels[index] = new Color32(value.r, value.g, value.b, keepAlpha ? pixels[index].a : value.a);
                }
                atlases[atlasIndex].SetPixels32(pixels);
                atlases[atlasIndex].Apply(true, false);
            }
        }

        // A box-filtered mip averages sparse leaves below the cut, so far impostors get thin and small. Each tile of each
        // mip scales its alpha so that the share of texels at or above the cut stays as in the first mip.
        private static void PreserveAlphaCoverage(Texture2D albedo, int tileSize, float cutoff)
        {
            byte cut = (byte)Mathf.Clamp(Mathf.RoundToInt(cutoff * 255), 1, 255);
            int tilesX = albedo.width / tileSize;
            int tilesY = albedo.height / tileSize;
            var target = new float[tilesX * tilesY];
            Color32[] first = albedo.GetPixels32(0);
            for (int tile = 0; tile < target.Length; tile++)
            {
                target[tile] = Coverage(first, albedo.width, tile % tilesX, tile / tilesX, tileSize, cut, 1f);
            }
            for (int mip = 1; mip < albedo.mipmapCount; mip++)
            {
                int size = tileSize >> mip;
                if (size < 1) break;
                int width = Mathf.Max(1, albedo.width >> mip);
                Color32[] pixels = albedo.GetPixels32(mip);
                for (int tile = 0; tile < target.Length; tile++)
                {
                    int tx = tile % tilesX;
                    int ty = tile / tilesX;
                    if (target[tile] <= 0) continue;
                    // Binary search for the alpha scale that gives the first-mip coverage.
                    float low = 0.25f;
                    float high = 16f;
                    for (int step = 0; step < 12; step++)
                    {
                        float middle = (low + high) * 0.5f;
                        if (Coverage(pixels, width, tx, ty, size, cut, middle) < target[tile])
                        {
                            low = middle;
                        }
                        else
                        {
                            high = middle;
                        }
                    }
                    float scale = (low + high) * 0.5f;
                    for (int y = ty * size; y < (ty + 1) * size; y++)
                    {
                        for (int x = tx * size; x < (tx + 1) * size; x++)
                        {
                            Color32 value = pixels[y * width + x];
                            value.a = (byte)Mathf.Min(255, Mathf.RoundToInt(value.a * scale));
                            pixels[y * width + x] = value;
                        }
                    }
                }
                albedo.SetPixels32(pixels, mip);
            }
            albedo.Apply(false, false);
        }

        private static float Coverage(Color32[] pixels, int width, int tx, int ty, int size, byte cut, float scale)
        {
            int covered = 0;
            for (int y = ty * size; y < (ty + 1) * size; y++)
            {
                for (int x = tx * size; x < (tx + 1) * size; x++)
                {
                    if (pixels[y * width + x].a * scale >= cut) covered++;
                }
            }
            return covered / (float)(size * size);
        }

        private static int CountEmptyTiles(Texture2D albedo, Vector2Int grid, int tileSize)
        {
            Color32[] pixels = albedo.GetPixels32();
            int empty = 0;
            for (int ty = 0; ty < grid.y; ty++)
            {
                for (int tx = 0; tx < grid.x; tx++)
                {
                    bool opaque = false;
                    for (int y = ty * tileSize; y < (ty + 1) * tileSize && !opaque; y++)
                    {
                        for (int x = tx * tileSize; x < (tx + 1) * tileSize && !opaque; x++)
                        {
                            opaque = pixels[y * albedo.width + x].a > 0;
                        }
                    }
                    if (!opaque) empty++;
                }
            }
            return empty;
        }

        /// <summary>
        /// Compresses the albedo, normal, and material atlases of a saved impostor to BC7. The asset GUIDs do not change.
        /// </summary>
        /// <param name="compiledPrefab">A prefab from <see cref="Bake"/>: its last LOD draws the impostor.</param>
        /// <returns>The number of atlases that this call compressed.</returns>
        public static int CompressSavedAtlases(GameObject compiledPrefab)
        {
            if (!compiledPrefab) throw new ArgumentNullException(nameof(compiledPrefab));
            var group = compiledPrefab.GetComponent<LODGroup>();
            LOD[] lods = group ? group.GetLODs() : Array.Empty<LOD>();
            Renderer impostor = lods.Length < 2 ? null : Array.Find(lods[^1].renderers, item => item &&
                item.sharedMaterial && item.sharedMaterial.shader.name == ImpostorShader);
            if (!impostor) throw new ArgumentException("The last LOD has no Looga impostor renderer.", nameof(compiledPrefab));

            Material material = impostor.sharedMaterial;
            var albedo = material.GetTexture("_BaseMap") as Texture2D;
            var normals = material.GetTexture("_NormalAtlas") as Texture2D;
            var mask = material.GetTexture("_MaterialAtlas") as Texture2D;
            int compressed = CompressAtlases(albedo, normals, mask);
            foreach (Texture2D atlas in new[] { albedo, normals, mask })
            {
                if (atlas && EditorUtility.IsPersistent(atlas))
                {
                    EditorUtility.SetDirty(atlas);
                    AssetDatabase.SaveAssetIfDirty(atlas);
                }
            }
            return compressed;
        }

        // BC7 keeps the albedo (cutout alpha) and material atlases within 47 dB PSNR at a quarter of the memory, as
        // Unreal compresses impostor atlases. The shader reads only the xyz of the normal atlas, so its alpha becomes
        // opaque before the compression: BC7 then spends all of its bits on the normal.
        private static int CompressAtlases(Texture2D albedo, Texture2D normals, Texture2D mask)
        {
            int compressed = 0;
            if (normals && normals.format == TextureFormat.RGBA32)
            {
                for (int mip = 0; mip < normals.mipmapCount; mip++)
                {
                    Color32[] pixels = normals.GetPixels32(mip);
                    for (int i = 0; i < pixels.Length; i++)
                    {
                        pixels[i].a = 255;
                    }
                    normals.SetPixels32(pixels, mip);
                }
                normals.Apply(false, false);
                EditorUtility.CompressTexture(normals, TextureFormat.BC7, TextureCompressionQuality.Best);
                compressed++;
            }
            foreach (Texture2D atlas in new[] { albedo, mask })
            {
                if (!atlas || atlas.format != TextureFormat.RGBA32) continue;
                EditorUtility.CompressTexture(atlas, TextureFormat.BC7, TextureCompressionQuality.Normal);
                compressed++;
            }
            return compressed;
        }

        // Write new data into a saved asset. The asset keeps its name and GUID.
        private static void CopyInPlace(Object source, Object target)
        {
            source.name = target.name;
            EditorUtility.CopySerialized(source, target);
            EditorUtility.SetDirty(target);
        }

        private static GameObject BuildCompiledPrefab(GameObject source, Mesh mesh, Material material, float transition)
        {
            GameObject root = Object.Instantiate(source);
            root.name = source.name + " Impostor";
            var sourceRenderers = root.GetComponentsInChildren<Renderer>(true);
            var child = new GameObject("Looga Impostor");
            child.transform.SetParent(root.transform, false);
            child.AddComponent<MeshFilter>().sharedMesh = mesh;
            var renderer = child.AddComponent<MeshRenderer>();
            renderer.sharedMaterial = material;
            renderer.shadowCastingMode = ShadowCastingMode.On;
            renderer.receiveShadows = true;
            renderer.motionVectorGenerationMode = MotionVectorGenerationMode.Object;
            var group = root.GetComponent<LODGroup>();
            if (!group) group = root.AddComponent<LODGroup>();
            LOD[] old = group.GetLODs();
            var assigned = new HashSet<Renderer>();
            foreach (var lod in old)
            {
                foreach (var item in lod.renderers)
                {
                    if (item) assigned.Add(item);
                }
            }
            var missing = new List<Renderer>();
            foreach (var item in sourceRenderers)
            {
                if (item && item.enabled && !assigned.Contains(item)) missing.Add(item);
            }
            if (old.Length == 0 || assigned.Count == 0)
            {
                old = new[] { new LOD(Mathf.Max(transition * 4, 0.1f), sourceRenderers) };
            }
            else if (missing.Count > 0)
            {
                var first = new List<Renderer>(old[0].renderers);
                first.AddRange(missing);
                old[0].renderers = first.ToArray();
            }
            float last = Mathf.Min(transition, old[^1].screenRelativeTransitionHeight * 0.5f);
            last = Mathf.Max(0.0001f, last);
            var lods = new LOD[old.Length + 1];
            Array.Copy(old, lods, old.Length);
            lods[^1] = new LOD(last, new Renderer[] { renderer }) { fadeTransitionWidth = 0.5f };
            group.SetLODs(lods);
            group.fadeMode = LODFadeMode.CrossFade;
            group.animateCrossFading = true;
            group.RecalculateBounds();
            return root;
        }

        private static Bounds CalculateBounds(GameObject source)
        {
            Renderer[] renderers = source.GetComponentsInChildren<Renderer>(true);
            if (renderers.Length == 0) throw new ArgumentException("The source prefab has no renderers.");
            Matrix4x4 root = source.transform.worldToLocalMatrix;
            bool initialized = false;
            Bounds result = default;
            foreach (var renderer in renderers)
            {
                Bounds local = renderer.localBounds;
                Matrix4x4 matrix = root * renderer.localToWorldMatrix;
                for (int x = -1; x <= 1; x += 2)
                for (int y = -1; y <= 1; y += 2)
                for (int z = -1; z <= 1; z += 2)
                {
                    Vector3 point = matrix.MultiplyPoint3x4(local.center + Vector3.Scale(local.extents, new Vector3(x, y, z)));
                    if (!initialized)
                    {
                        result = new Bounds(point, Vector3.zero);
                        initialized = true;
                    }
                    else result.Encapsulate(point);
                }
            }
            return result;
        }
    }

    /// <summary>Editor window for general Looga Instancing impostor bakes.</summary>
    public sealed class InstanceImpostorBakerWindow : EditorWindow
    {
        [SerializeField] private GameObject _source;
        [SerializeField] private InstanceImpostorBakeSettings _settings = InstanceImpostorBakeSettings.Default;

        [MenuItem("LoogaSoft/Graphics Pro/Instancing/Bake Impostor")]
        private static void Open() => GetWindow<InstanceImpostorBakerWindow>("Looga Impostor Baker");

        private void OnGUI()
        {
            _source = (GameObject)EditorGUILayout.ObjectField("Source Prefab", _source, typeof(GameObject), false);
            _settings.Mode = (InstanceImpostorMode)EditorGUILayout.EnumPopup("Mode", _settings.Mode);
            _settings.TileResolution = EditorGUILayout.IntPopup("Tile Resolution", _settings.TileResolution,
                new[] { "32", "64", "128", "256", "512" }, new[] { 32, 64, 128, 256, 512 });
            if (_settings.Mode == InstanceImpostorMode.Octahedral)
            {
                _settings.OctahedralGrid = EditorGUILayout.IntSlider("View Grid", _settings.OctahedralGrid, 2, 16);
            }
            _settings.TransitionHeight = EditorGUILayout.Slider("Transition Height", _settings.TransitionHeight, 0.001f, 0.25f);
            using (new EditorGUI.DisabledScope(!_source))
            {
                if (GUILayout.Button("Bake")) Bake();
            }
        }

        private void Bake()
        {
            string path = EditorUtility.SaveFilePanelInProject("Bake Looga Impostor", _source.name + " Impostor",
                "asset", "Choose an output asset.");
            if (string.IsNullOrEmpty(path)) return;
            InstanceImpostorAsset asset = InstanceImpostorBaker.Bake(_source, _settings, path);
            Selection.activeObject = asset;
            EditorGUIUtility.PingObject(asset);
        }
    }
}
