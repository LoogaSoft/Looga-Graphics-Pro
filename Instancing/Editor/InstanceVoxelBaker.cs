using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using UnityEditor;
using UnityEngine;
using UnityEngine.Experimental.Rendering;
using Object = UnityEngine.Object;

namespace LoogaSoft.Instancing.Editor
{
    /// <summary>Settings for one voxel bake.</summary>
    [Serializable]
    public struct InstanceVoxelBakeSettings
    {
        [Tooltip("Level 0 voxels on the longest axis of the tree bounds.")]
        [Range(16, 128)] public int Cells;
        [Tooltip("Grid levels. Each level halves the voxel count on each axis.")]
        [Range(1, 4)] public int Levels;
        [Tooltip("Area samples for each voxel face area. More samples = less noise, a slower bake.")]
        [Range(1, 64)] public int SamplesPerFace;
        [Tooltip("BC compression: about 2.5 bytes for each voxel. Off = 8-bit textures, about 13 bytes for each voxel.")]
        public bool Compress;
        [Tooltip("Multiplier on the baked extinction (the asset keeps it for the shader). Higher = fuller crowns and shadows.")]
        [Range(0.25f, 8f)] public float ExtinctionScale;
        [Tooltip("Crown self-shadowing: the occlusion of each voxel times its sky visibility through the other voxels.")]
        public bool SelfShadow;
        [Tooltip("Multiplier on the bark area. Opaque bark has an empty inside, so its surface voxels need more " +
                 "extinction than leaves. Higher = more solid, but wider trunks and branches.")]
        [Range(1f, 16f)] public float BarkScale;
        [Tooltip("Bark samples move this share of a voxel into the bark (against the normal). Thinner trunks and " +
                 "branches; 1 kept the trunk width of test trees closest to the mesh.")]
        [Range(0f, 1f)] public float BarkInset;

        public static InstanceVoxelBakeSettings Default => new()
        {
            Cells = 64,
            Levels = 3,
            SamplesPerFace = 16,
            Compress = true,
            ExtinctionScale = 3f,
            SelfShadow = true,
            BarkScale = 8f,
            BarkInset = 1f
        };

        internal void Validate()
        {
            if (Cells < 16 || Cells > 128) throw new ArgumentOutOfRangeException(nameof(Cells));
            if (Levels < 1 || Levels > 4) throw new ArgumentOutOfRangeException(nameof(Levels));
            if (SamplesPerFace < 1 || SamplesPerFace > 64) throw new ArgumentOutOfRangeException(nameof(SamplesPerFace));
            if (!(ExtinctionScale >= 0.25f && ExtinctionScale <= 8f)) throw new ArgumentOutOfRangeException(nameof(ExtinctionScale));
            if (!(BarkScale >= 1f && BarkScale <= 16f)) throw new ArgumentOutOfRangeException(nameof(BarkScale));
            if (!(BarkInset >= 0f && BarkInset <= 1f)) throw new ArgumentOutOfRangeException(nameof(BarkInset));
        }
    }

    /// <summary>The voxel values of one bake before the texture encoding (CPU only).</summary>
    internal sealed class InstanceVoxelGrid
    {
        public Vector3 GridMin;
        public float VoxelSize;
        public Vector3Int Dimensions;
        public int Levels;
        // Per level: RGB = linear albedo, A = extinction per metre.
        public Color[][] Albedo;
        // Per level: RGB = leaf axis (see ApplyLeafAxes; zero in empty voxels), A = leaf transmission.
        public Color[][] Normal;
        // Per level: the mean of n * n (transposed) of the surface normals, 6 values per voxel: xx, yy, zz, xy, xz, yz.
        public float[][] Orientation;
        // Per level: R = occlusion, G = smoothness, B = leaf share.
        public Color[][] Surface;
        public int FilledVoxels;
        public float LeafArea;
        public float BarkArea;
        public float MaxExtinction;

        public Vector3Int LevelSize(int level)
        {
            return new Vector3Int(Mathf.Max(1, Dimensions.x >> level), Mathf.Max(1, Dimensions.y >> level),
                Mathf.Max(1, Dimensions.z >> level));
        }
    }

    /// <summary>
    /// Bakes the first LOD of a tree prefab into an <see cref="InstanceVoxelAsset"/>.
    /// The bake takes area samples on every triangle and drops leaf samples below the alpha cutoff.
    /// </summary>
    public static class InstanceVoxelBaker
    {
        // Randomly oriented leaves: the mean projected area is half of the leaf area.
        private const float LeafOrientation = 0.5f;
        private const int ReadSize = 512;
        private const int Seed = 7;
        private const int DilationPasses = 2;

        #region Bake
        /// <summary>Bakes the voxel asset and saves it with its textures as sub-assets at the asset path.</summary>
        /// <param name="sourcePrefab">The tree prefab. The bake reads the renderers of its first LOD.</param>
        /// <param name="assetPath">An Assets path with an .asset extension in an existing folder.</param>
        public static InstanceVoxelAsset Bake(GameObject sourcePrefab, InstanceVoxelBakeSettings settings, string assetPath)
        {
            if (string.IsNullOrWhiteSpace(assetPath) || !assetPath.StartsWith("Assets/", StringComparison.Ordinal) ||
                !assetPath.EndsWith(".asset", StringComparison.OrdinalIgnoreCase))
            {
                throw new ArgumentException("Use an Assets path with an .asset extension.", nameof(assetPath));
            }
            string directory = Path.GetDirectoryName(assetPath)?.Replace('\\', '/');
            if (string.IsNullOrEmpty(directory) || !AssetDatabase.IsValidFolder(directory))
            {
                throw new DirectoryNotFoundException("Create the output folder before the bake.");
            }

            InstanceVoxelAsset asset = BakeInMemory(sourcePrefab, settings);
            AssetDatabase.CreateAsset(asset, assetPath);
            foreach (Texture3D texture in new[] { asset.Albedo, asset.Density, asset.Normal, asset.Surface })
            {
                AssetDatabase.AddObjectToAsset(texture, asset);
            }
            AssetDatabase.SaveAssetIfDirty(asset);
            return asset;
        }

        /// <summary>
        /// Bakes the voxel asset without a save. The textures stay readable.
        /// The caller owns the asset and its four textures.
        /// </summary>
        public static InstanceVoxelAsset BakeInMemory(GameObject source, InstanceVoxelBakeSettings settings)
        {
            InstanceVoxelGrid grid = BakeGrid(source, settings);
            string stem = source.name;
            Texture3D albedo = CreateTexture(stem + " Voxel Albedo", grid, settings.Compress, TextureFormat.DXT1,
                GraphicsFormat.RGBA_DXT1_SRGB, GraphicsFormat.R8G8B8A8_SRGB, grid.Albedo, value =>
                {
                    Color gamma = new Color(value.r, value.g, value.b, 1f).gamma;
                    return new Color(gamma.r, gamma.g, gamma.b, 1f);
                });
            Texture3D density = CreateTexture(stem + " Voxel Density", grid, settings.Compress, TextureFormat.BC4,
                GraphicsFormat.R_BC4_UNorm, GraphicsFormat.R8_UNorm, null, null);
            Texture3D normal = CreateTexture(stem + " Voxel Normal", grid, settings.Compress, TextureFormat.BC7,
                GraphicsFormat.RGBA_BC7_UNorm, GraphicsFormat.R8G8B8A8_UNorm, grid.Normal,
                value => new Color(value.r * 0.5f + 0.5f, value.g * 0.5f + 0.5f, value.b * 0.5f + 0.5f, value.a));
            Texture3D surface = CreateTexture(stem + " Voxel Surface", grid, settings.Compress, TextureFormat.DXT1,
                GraphicsFormat.RGBA_DXT1_UNorm, GraphicsFormat.R8G8B8A8_UNorm, grid.Surface,
                value => new Color(value.r, value.g, value.b, 1f));

            var asset = ScriptableObject.CreateInstance<InstanceVoxelAsset>();
            asset.name = stem + " Voxels";
            asset.Configure(source, albedo, density, normal, surface, grid.GridMin, grid.VoxelSize, grid.Dimensions,
                grid.Levels, grid.MaxExtinction, settings.ExtinctionScale, grid.FilledVoxels, grid.LeafArea, grid.BarkArea);
            return asset;
        }

        /// <summary>The renderers that the bake reads: the first LOD, or all mesh renderers without a LOD group.</summary>
        public static Renderer[] GetSourceRenderers(GameObject source)
        {
            if (!source) throw new ArgumentNullException(nameof(source));
            if (source.GetComponentsInChildren<SkinnedMeshRenderer>(true).Length != 0)
            {
                throw new NotSupportedException("Bake static MeshRenderers. Skinned meshes are not supported.");
            }

            LODGroup group = source.GetComponentInChildren<LODGroup>(true);
            IEnumerable<Renderer> renderers = group != null && group.lodCount > 0 ? group.GetLODs()[0].renderers :
                source.GetComponentsInChildren<MeshRenderer>(true);
            Renderer[] result = renderers.Where(item => item != null && item.GetComponent<MeshFilter>() != null &&
                item.GetComponent<MeshFilter>().sharedMesh != null).ToArray();
            if (result.Length == 0) throw new ArgumentException("The source has no mesh renderers to bake.", nameof(source));
            return result;
        }
        #endregion

        #region Grid
        internal static InstanceVoxelGrid BakeGrid(GameObject source, InstanceVoxelBakeSettings settings)
        {
            settings.Validate();
            Renderer[] renderers = GetSourceRenderers(source);
            Matrix4x4 rootInverse = source.transform.worldToLocalMatrix;
            Bounds bounds = CalculateBounds(renderers, rootInverse);
            float longest = Mathf.Max(bounds.size.x, Mathf.Max(bounds.size.y, bounds.size.z));
            if (longest <= 0f) throw new ArgumentException("The source renderers have empty bounds.", nameof(source));

            // X and Y stay a multiple of the 4 x 4 compression block at every level. Z only has to halve evenly.
            float voxel = longest / settings.Cells;
            int levelStep = 1 << (settings.Levels - 1);
            var dimensions = new Vector3Int(RoundUp(bounds.size.x / voxel, 4 * levelStep),
                RoundUp(bounds.size.y / voxel, 4 * levelStep), RoundUp(bounds.size.z / voxel, levelStep));
            Vector3 gridMin = bounds.center - (Vector3)dimensions * voxel * 0.5f;
            var grid = new InstanceVoxelGrid
            {
                GridMin = gridMin, VoxelSize = voxel, Dimensions = dimensions, Levels = settings.Levels,
                Albedo = new Color[settings.Levels][], Normal = new Color[settings.Levels][], Surface = new Color[settings.Levels][],
                Orientation = new float[settings.Levels][]
            };
            Accumulate(renderers, rootInverse, bounds.center, grid, settings.SamplesPerFace, settings.BarkScale, settings.BarkInset);
            if (settings.SelfShadow) ApplySkyVisibility(grid, settings.ExtinctionScale);
            for (int level = 1; level < settings.Levels; level++)
            {
                Downsample(grid, level);
            }
            for (int level = 0; level < settings.Levels; level++)
            {
                ApplyLeafAxes(grid, level);
            }
            return grid;
        }

        private sealed class Sums
        {
            public float[] Area;
            public float[] Weight;
            public Vector3[] Color;
            public Vector3[] Normal;
            public float[] Orientation;
            public float[] Transmission;
            public float[] Occlusion;
            public float[] Smoothness;
            public float[] Leaf;

            public Sums(int count)
            {
                Area = new float[count];
                Weight = new float[count];
                Color = new Vector3[count];
                Normal = new Vector3[count];
                Orientation = new float[count * OrientationValues];
                Transmission = new float[count];
                Occlusion = new float[count];
                Smoothness = new float[count];
                Leaf = new float[count];
            }
        }

        private static void Accumulate(Renderer[] renderers, Matrix4x4 rootInverse, Vector3 crownCenter, InstanceVoxelGrid grid,
            int samplesPerFace, float barkScale, float barkInset)
        {
            Vector3Int dimensions = grid.Dimensions;
            float voxel = grid.VoxelSize;
            int count = dimensions.x * dimensions.y * dimensions.z;
            var sums = new Sums(count);
            var textures = new Dictionary<Texture, CpuTexture>();
            var random = new System.Random(Seed);
            float sampleArea = voxel * voxel / samplesPerFace;
            double leafArea = 0, barkArea = 0;
            foreach (Renderer renderer in renderers)
            {
                Mesh mesh = renderer.GetComponent<MeshFilter>().sharedMesh;
                Matrix4x4 matrix = rootInverse * renderer.localToWorldMatrix;
                Matrix4x4 normalMatrix = matrix.inverse.transpose;
                Vector3[] vertices = mesh.vertices;
                Vector3[] normals = mesh.normals;
                Vector2[] uvs = mesh.uv;
                Color[] colors = mesh.colors;
                bool hasNormals = normals != null && normals.Length == vertices.Length;
                bool hasUvs = uvs != null && uvs.Length == vertices.Length;
                bool hasColors = colors != null && colors.Length == vertices.Length;
                Material[] materials = renderer.sharedMaterials;
                for (int submesh = 0; submesh < mesh.subMeshCount && submesh < materials.Length; submesh++)
                {
                    if (materials[submesh] == null) continue;

                    var surface = new SurfaceSource(materials[submesh], textures);
                    int[] triangles = mesh.GetTriangles(submesh);
                    for (int triangle = 0; triangle < triangles.Length; triangle += 3)
                    {
                        int a = triangles[triangle], b = triangles[triangle + 1], c = triangles[triangle + 2];
                        Vector3 p0 = matrix.MultiplyPoint3x4(vertices[a]);
                        Vector3 p1 = matrix.MultiplyPoint3x4(vertices[b]);
                        Vector3 p2 = matrix.MultiplyPoint3x4(vertices[c]);
                        Vector3 cross = Vector3.Cross(p1 - p0, p2 - p0);
                        float triangleArea = cross.magnitude * 0.5f;
                        if (triangleArea <= 0f) continue;

                        int sampleCount = Mathf.Clamp(Mathf.CeilToInt(triangleArea / sampleArea), 1, 4096);
                        float share = triangleArea / sampleCount;
                        for (int sample = 0; sample < sampleCount; sample++)
                        {
                            float r1 = Mathf.Sqrt((float)random.NextDouble());
                            float r2 = (float)random.NextDouble();
                            float w0 = 1f - r1, w1 = r1 * (1f - r2), w2 = r1 * r2;
                            Vector2 uv = hasUvs ? uvs[a] * w0 + uvs[b] * w1 + uvs[c] * w2 : Vector2.zero;
                            if (!surface.TrySample(uv, out Vector3 albedo, out Color mask, out float transmission)) continue;

                            Vector3 position = p0 * w0 + p1 * w1 + p2 * w2;
                            Vector3 normal = hasNormals ?
                                normalMatrix.MultiplyVector(normals[a] * w0 + normals[b] * w1 + normals[c] * w2).normalized :
                                cross.normalized;
                            // Bark is solid: its volume lies inside the surface. The inset moves the bark sample in,
                            // so the voxels at the surface do not make trunks and branches wider.
                            Vector3 offset = position - grid.GridMin - (surface.Leaf ? Vector3.zero : normal * (barkInset * voxel));
                            int x = Mathf.Clamp((int)(offset.x / voxel), 0, dimensions.x - 1);
                            int y = Mathf.Clamp((int)(offset.y / voxel), 0, dimensions.y - 1);
                            int z = Mathf.Clamp((int)(offset.z / voxel), 0, dimensions.z - 1);
                            int index = (z * dimensions.y + y) * dimensions.x + x;
                            // Leaf cards face both ways: the bake turns the normal out of the crown.
                            if (surface.Leaf && Vector3.Dot(normal, position - crownCenter) < 0f) normal = -normal;
                            Color vertexColor = hasColors ? colors[a] * w0 + colors[b] * w1 + colors[c] * w2 : Color.white;

                            if (surface.Leaf) leafArea += share;
                            else barkArea += share;
                            sums.Area[index] += share * (surface.Leaf ? 1f : barkScale);
                            sums.Weight[index] += share;
                            sums.Color[index] += albedo * share;
                            sums.Normal[index] += normal * share;
                            AddOrientation(sums.Orientation, index, normal, share);
                            sums.Transmission[index] += transmission * share;
                            sums.Occlusion[index] += surface.Occlusion(mask, vertexColor) * share;
                            sums.Smoothness[index] += surface.Smoothness(mask) * share;
                            sums.Leaf[index] += (surface.Leaf ? 1f : 0f) * share;
                        }
                    }
                }
            }
            if (leafArea + barkArea <= 0)
            {
                throw new InvalidOperationException("The bake kept no surface. Check the alpha cutoff and the base maps.");
            }

            grid.Albedo[0] = new Color[count];
            grid.Normal[0] = new Color[count];
            grid.Surface[0] = new Color[count];
            grid.Orientation[0] = new float[count * OrientationValues];
            float volume = voxel * voxel * voxel;
            for (int index = 0; index < count; index++)
            {
                float weight = sums.Weight[index];
                if (weight <= 0f) continue;

                grid.FilledVoxels++;
                Vector3 color = sums.Color[index] / weight;
                float extinction = LeafOrientation * sums.Area[index] / volume;
                grid.MaxExtinction = Mathf.Max(grid.MaxExtinction, extinction);
                grid.Albedo[0][index] = new Color(color.x, color.y, color.z, extinction);
                Vector3 normal = Vector3.ClampMagnitude(sums.Normal[index] / weight, 1f);
                grid.Normal[0][index] = new Color(normal.x, normal.y, normal.z, sums.Transmission[index] / weight);
                for (int value = 0; value < OrientationValues; value++)
                {
                    grid.Orientation[0][index * OrientationValues + value] = sums.Orientation[index * OrientationValues + value] / weight;
                }
                grid.Surface[0][index] = new Color(sums.Occlusion[index] / weight, sums.Smoothness[index] / weight,
                    sums.Leaf[index] / weight, 0f);
            }
            grid.LeafArea = (float)leafArea;
            grid.BarkArea = (float)barkArea;
        }

        // Sky directions of the self-shadowing: straight up, four at 45 degrees and four at 20 degrees of elevation.
        // Each direction has the cosine weight of sky light on a level surface (the sine of its elevation).
        private static readonly (Vector3 Direction, float Weight)[] SkyDirections = CreateSkyDirections();

        private static (Vector3, float)[] CreateSkyDirections()
        {
            var directions = new List<(Vector3, float)> { (Vector3.up, 1f) };
            foreach ((float elevation, float azimuth) in new[] { (45f, 0f), (20f, 45f) })
            {
                for (int index = 0; index < 4; index++)
                {
                    Vector3 direction = Quaternion.Euler(-elevation, azimuth + index * 90f, 0f) * Vector3.forward;
                    directions.Add((direction, Mathf.Sin(elevation * Mathf.Deg2Rad)));
                }
            }
            return directions.ToArray();
        }

        // Crown self-shadowing: each filled level 0 voxel takes the weighted mean transmittance toward the sky.
        // The march starts at the next voxel, takes one voxel per step and uses the extinction with its scale.
        private static void ApplySkyVisibility(InstanceVoxelGrid grid, float extinctionScale)
        {
            Vector3Int size = grid.Dimensions;
            Color[] albedo = grid.Albedo[0];
            Color[] surface = grid.Surface[0];
            float voxel = grid.VoxelSize;
            float weights = SkyDirections.Sum(item => item.Weight);
            int maximumSteps = size.x + size.y + size.z;
            var visibility = new float[albedo.Length];
            for (int z = 0; z < size.z; z++)
            for (int y = 0; y < size.y; y++)
            for (int x = 0; x < size.x; x++)
            {
                int index = (z * size.y + y) * size.x + x;
                if (albedo[index].a <= 0f) continue;

                float sum = 0f;
                var start = new Vector3(x + 0.5f, y + 0.5f, z + 0.5f);
                foreach ((Vector3 direction, float weight) in SkyDirections)
                {
                    // The other voxels only (a single leaf layer stays fully lit), whole steps until the ray leaves the grid.
                    float depth = 0f;
                    for (int step = 1; step < maximumSteps; step++)
                    {
                        Vector3 point = start + direction * step;
                        int px = Mathf.FloorToInt(point.x), py = Mathf.FloorToInt(point.y), pz = Mathf.FloorToInt(point.z);
                        if (px < 0 || py < 0 || pz < 0 || px >= size.x || py >= size.y || pz >= size.z) break;

                        depth += albedo[(pz * size.y + py) * size.x + px].a;
                    }
                    sum += weight * Mathf.Exp(-depth * extinctionScale * voxel);
                }
                visibility[index] = sum / weights;
            }
            for (int index = 0; index < surface.Length; index++)
            {
                if (albedo[index].a > 0f) surface[index].r *= visibility[index];
            }
        }

        // A coarser level: the mean extinction of 2 x 2 x 2 voxels, the other values weighted by extinction.
        private static void Downsample(InstanceVoxelGrid grid, int level)
        {
            Vector3Int size = grid.LevelSize(level - 1);
            Vector3Int next = grid.LevelSize(level);
            int count = next.x * next.y * next.z;
            grid.Albedo[level] = new Color[count];
            grid.Normal[level] = new Color[count];
            grid.Surface[level] = new Color[count];
            grid.Orientation[level] = new float[count * OrientationValues];
            var orientation = new float[OrientationValues];
            for (int z = 0; z < next.z; z++)
            for (int y = 0; y < next.y; y++)
            for (int x = 0; x < next.x; x++)
            {
                float total = 0f;
                Vector4 albedo = Vector4.zero, normal = Vector4.zero, surface = Vector4.zero;
                Array.Clear(orientation, 0, OrientationValues);
                for (int dz = 0; dz < 2; dz++)
                for (int dy = 0; dy < 2; dy++)
                for (int dx = 0; dx < 2; dx++)
                {
                    int source = ((z * 2 + dz) * size.y + (y * 2 + dy)) * size.x + (x * 2 + dx);
                    Color sourceAlbedo = grid.Albedo[level - 1][source];
                    float sigma = sourceAlbedo.a;
                    total += sigma;
                    albedo += new Vector4(sourceAlbedo.r, sourceAlbedo.g, sourceAlbedo.b, 0f) * sigma;
                    normal += (Vector4)grid.Normal[level - 1][source] * sigma;
                    surface += (Vector4)grid.Surface[level - 1][source] * sigma;
                    for (int value = 0; value < OrientationValues; value++)
                    {
                        orientation[value] += grid.Orientation[level - 1][source * OrientationValues + value] * sigma;
                    }
                }
                if (total <= 0f) continue;

                int index = (z * next.y + y) * next.x + x;
                albedo /= total;
                normal /= total;
                surface /= total;
                // Not normalized: the length keeps the spread of the normals in the larger voxel.
                Vector3 direction = Vector3.ClampMagnitude(new Vector3(normal.x, normal.y, normal.z), 1f);
                grid.Albedo[level][index] = new Color(albedo.x, albedo.y, albedo.z, total / 8f);
                grid.Normal[level][index] = new Color(direction.x, direction.y, direction.z, normal.w);
                grid.Surface[level][index] = new Color(surface.x, surface.y, surface.z, 0f);
                for (int value = 0; value < OrientationValues; value++)
                {
                    grid.Orientation[level][index * OrientationValues + value] = orientation[value] / total;
                }
            }
        }

        private const int OrientationValues = 6;

        private static void AddOrientation(float[] orientation, int index, Vector3 normal, float weight)
        {
            int offset = index * OrientationValues;
            orientation[offset] += normal.x * normal.x * weight;
            orientation[offset + 1] += normal.y * normal.y * weight;
            orientation[offset + 2] += normal.z * normal.z * weight;
            orientation[offset + 3] += normal.x * normal.y * weight;
            orientation[offset + 4] += normal.x * normal.z * weight;
            orientation[offset + 5] += normal.y * normal.z * weight;
        }

        // Two-sided leaves have an axis, not a side. The normal texture keeps the main axis of the orientation
        // (n * n transposed, so a card counts the same from both sides) and its agreement a: 1 = all normals on one
        // axis, 0 = all directions (the main value is a third of the trace). The stored length is 0.5 + 0.5 * a.
        // The sign follows the mean outward normal, so neighbour voxels filter well; the shader turns the axis to
        // the viewer like the mesh turns a leaf.
        private static void ApplyLeafAxes(InstanceVoxelGrid grid, int level)
        {
            Color[] normals = grid.Normal[level];
            float[] orientation = grid.Orientation[level];
            for (int index = 0; index < normals.Length; index++)
            {
                int offset = index * OrientationValues;
                float xx = orientation[offset], yy = orientation[offset + 1], zz = orientation[offset + 2];
                float xy = orientation[offset + 3], xz = orientation[offset + 4], yz = orientation[offset + 5];
                float trace = xx + yy + zz;
                if (trace <= 1e-6f) continue;

                var outward = new Vector3(normals[index].r, normals[index].g, normals[index].b);
                // Power iteration from the outward normal and a fixed tilt (no start on an exact null direction).
                Vector3 axis = (outward + new Vector3(0.11f, 0.13f, 0.17f)).normalized;
                float value = 0f;
                for (int iteration = 0; iteration < 24; iteration++)
                {
                    var next = new Vector3(xx * axis.x + xy * axis.y + xz * axis.z, xy * axis.x + yy * axis.y + yz * axis.z,
                        xz * axis.x + yz * axis.y + zz * axis.z);
                    value = next.magnitude;
                    if (value <= 1e-9f) break;

                    axis = next / value;
                }
                float agreement = Mathf.Clamp01((value / trace - 1f / 3f) * 1.5f);
                if (Vector3.Dot(axis, outward) < 0f) axis = -axis;
                axis *= 0.5f + 0.5f * agreement;
                normals[index] = new Color(axis.x, axis.y, axis.z, normals[index].a);
            }
        }

        private static Bounds CalculateBounds(Renderer[] renderers, Matrix4x4 rootInverse)
        {
            bool initialized = false;
            Bounds result = default;
            foreach (Renderer renderer in renderers)
            {
                Bounds local = renderer.localBounds;
                Matrix4x4 matrix = rootInverse * renderer.localToWorldMatrix;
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
                    else
                    {
                        result.Encapsulate(point);
                    }
                }
            }
            return result;
        }

        private static int RoundUp(float cells, int multiple)
        {
            int value = Mathf.Max(multiple, Mathf.CeilToInt(cells - 1e-4f));
            return (value + multiple - 1) / multiple * multiple;
        }
        #endregion

        #region Surface
        // The material values that the bake reads from one submesh.
        private sealed class SurfaceSource
        {
            public readonly bool Leaf;
            private readonly bool _clips;
            private readonly float _cutoff;
            private readonly Color _tint;
            private readonly float _saturation;
            private readonly float _smoothness;
            private readonly Vector4 _baseScaleOffset;
            private readonly CpuTexture _baseMap;
            private readonly CpuTexture _maskMap;
            private readonly CpuTexture _thicknessMap;
            // SeedMesh materials: vertex occlusion from the colour alpha or red channel, remapped.
            private readonly bool _vertexOcclusion;
            private readonly float _occlusionMode;
            private readonly float _occlusionChannel;
            private readonly Vector4 _occlusionRemap;
            private readonly float _vertexOffset;
            private readonly float _occlusionOffset;

            public SurfaceSource(Material material, Dictionary<Texture, CpuTexture> cache)
            {
                string shader = material.shader != null ? material.shader.name : "";
                Leaf = shader.Contains("Foliage") || shader.Contains("Leaf") || shader.Contains("Leaves");
                _clips = Value(material, "_AlphaClip", 0f) > 0.5f || material.IsKeywordEnabled("_ALPHATEST_ON");
                _cutoff = Value(material, "_Cutoff", 0.5f);
                _tint = material.HasProperty("_BaseColor") ? material.GetColor("_BaseColor").linear : Color.white;
                _saturation = Value(material, "_Saturation", 1f);
                _smoothness = Value(material, "_Smoothness", 0.3f);
                _baseScaleOffset = material.HasProperty("_BaseMap") ? new Vector4(material.GetTextureScale("_BaseMap").x,
                    material.GetTextureScale("_BaseMap").y, material.GetTextureOffset("_BaseMap").x,
                    material.GetTextureOffset("_BaseMap").y) : new Vector4(1f, 1f, 0f, 0f);
                _baseMap = Read(material, "_BaseMap", true, cache);
                _maskMap = Read(material, "_MaskMap", false, cache);
                _thicknessMap = Read(material, "_ThicknessMap", false, cache);
                _vertexOcclusion = material.HasProperty("_VertexOcclusionRemap");
                _occlusionMode = Value(material, "_VertexOcclusionMode", 0f);
                _occlusionChannel = Value(material, "_VertexOcclusionChannel", 0f);
                _occlusionRemap = _vertexOcclusion ? material.GetVector("_VertexOcclusionRemap") : Vector4.zero;
                _vertexOffset = Value(material, "_VertexOcclusionOffset", 0f);
                _occlusionOffset = Value(material, "_OcclusionOffset", 0f);
            }

            // False when the alpha test drops the sample.
            public bool TrySample(Vector2 uv, out Vector3 albedo, out Color mask, out float transmission)
            {
                Vector2 baseUv = new Vector2(uv.x * _baseScaleOffset.x + _baseScaleOffset.z, uv.y * _baseScaleOffset.y + _baseScaleOffset.w);
                Color color = _baseMap != null ? _baseMap.Sample(baseUv) : Color.white;
                mask = _maskMap != null ? _maskMap.Sample(uv) : new Color(0f, 1f, 0f, -1f);
                transmission = 0f;
                albedo = default;
                if (_clips && color.a < _cutoff) return false;

                var surface = new Vector3(color.r * _tint.r, color.g * _tint.g, color.b * _tint.b);
                float luminance = surface.x * 0.2126f + surface.y * 0.7152f + surface.z * 0.0722f;
                albedo = Vector3.LerpUnclamped(Vector3.one * luminance, surface, _saturation);
                if (!Leaf) return true;

                // The thickness map: black = full transmission. SeedMesh masks keep the thickness in B.
                if (_thicknessMap != null) transmission = 1f - _thicknessMap.Sample(uv).r;
                else if (_vertexOcclusion && _maskMap != null) transmission = 1f - mask.b;
                else transmission = 1f;
                return true;
            }

            public float Occlusion(Color mask, Color vertexColor)
            {
                if (!_vertexOcclusion) return Mathf.Clamp01(mask.g);

                float vertex = _occlusionChannel > 0.5f ? vertexColor.r : vertexColor.a;
                if (_occlusionMode < 0.5f)
                {
                    vertex = Mathf.Clamp01(Mathf.Lerp(_occlusionRemap.x, _occlusionRemap.y, vertex * 0.5f + 0.5f));
                }
                vertex -= _vertexOffset;
                return _occlusionMode > 0.5f ? Mathf.Clamp01(vertex * mask.g - _occlusionOffset) :
                    Mathf.Clamp01(vertex * (mask.g - _occlusionOffset));
            }

            // A mask without a texture keeps alpha -1: the material smoothness value applies.
            public float Smoothness(Color mask)
            {
                return mask.a >= 0f ? mask.a : _smoothness;
            }

            private static float Value(Material material, string name, float fallback)
            {
                return material.HasProperty(name) ? material.GetFloat(name) : fallback;
            }

            private static CpuTexture Read(Material material, string name, bool srgb, Dictionary<Texture, CpuTexture> cache)
            {
                if (!material.HasProperty(name)) return null;

                Texture texture = material.GetTexture(name);
                if (texture == null) return null;
                if (cache.TryGetValue(texture, out CpuTexture cached)) return cached;

                var result = CpuTexture.Read(texture, srgb);
                cache.Add(texture, result);
                return result;
            }
        }

        // A CPU copy of a texture (at most 512 pixels a side) with nearest sampling, read through the GPU.
        private sealed class CpuTexture
        {
            private Color[] _pixels;
            private int _width;
            private int _height;

            public static CpuTexture Read(Texture texture, bool srgb)
            {
                int width = Mathf.Min(texture.width, ReadSize);
                int height = Mathf.Min(texture.height, ReadSize);
                RenderTexture render = RenderTexture.GetTemporary(width, height, 0, RenderTextureFormat.ARGB32,
                    srgb ? RenderTextureReadWrite.sRGB : RenderTextureReadWrite.Linear);
                RenderTexture previous = RenderTexture.active;
                var copy = new Texture2D(width, height, TextureFormat.RGBA32, false, !srgb);
                try
                {
                    Graphics.Blit(texture, render);
                    RenderTexture.active = render;
                    copy.ReadPixels(new Rect(0, 0, width, height), 0, 0);
                    copy.Apply();
                    Color[] pixels = copy.GetPixels();
                    if (srgb)
                    {
                        for (int index = 0; index < pixels.Length; index++)
                        {
                            float alpha = pixels[index].a;
                            pixels[index] = pixels[index].linear;
                            pixels[index].a = alpha;
                        }
                    }
                    return new CpuTexture { _pixels = pixels, _width = width, _height = height };
                }
                finally
                {
                    RenderTexture.active = previous;
                    RenderTexture.ReleaseTemporary(render);
                    Object.DestroyImmediate(copy);
                }
            }

            public Color Sample(Vector2 uv)
            {
                int x = Mathf.Clamp((int)((uv.x - Mathf.Floor(uv.x)) * _width), 0, _width - 1);
                int y = Mathf.Clamp((int)((uv.y - Mathf.Floor(uv.y)) * _height), 0, _height - 1);
                return _pixels[y * _width + x];
            }
        }
        #endregion

        #region Textures
        // One 3D texture with all levels. Empty voxels take the mean of their filled neighbours (no dark filter fringes).
        // A null source means the density texture: extinction / maximum extinction in R.
        private static Texture3D CreateTexture(string name, InstanceVoxelGrid grid, bool compress, TextureFormat compressedFormat,
            GraphicsFormat compressedGraphicsFormat, GraphicsFormat rawFormat, Color[][] source, Func<Color, Color> encode)
        {
            GraphicsFormat format = compress ? compressedGraphicsFormat : rawFormat;
            var texture = new Texture3D(grid.Dimensions.x, grid.Dimensions.y, grid.Dimensions.z, format,
                TextureCreationFlags.MipChain, grid.Levels)
            {
                name = name, filterMode = FilterMode.Bilinear, wrapMode = TextureWrapMode.Clamp
            };
            for (int level = 0; level < grid.Levels; level++)
            {
                Vector3Int size = grid.LevelSize(level);
                Color[] values = source == null ? EncodeDensity(grid, level) : Encode(Dilate(source[level], grid.Albedo[level], size), encode);
                byte[] data = compress ? CompressLevel(values, size, compressedFormat) : RawLevel(values, size, rawFormat);
                long expected = ExpectedBytes(format, size);
                if (data.Length != expected)
                {
                    Object.DestroyImmediate(texture);
                    throw new InvalidOperationException(name + " level " + level + ": " + data.Length + " bytes, expected " + expected + ".");
                }
                texture.SetPixelData(data, level);
            }
            texture.Apply(false, false);
            return texture;
        }

        private static Color[] EncodeDensity(InstanceVoxelGrid grid, int level)
        {
            Color[] albedo = grid.Albedo[level];
            var values = new Color[albedo.Length];
            for (int index = 0; index < values.Length; index++)
            {
                // Linear, so that the texture filter keeps the mean extinction. BC4 adapts its range to each block.
                float value = Mathf.Clamp01(albedo[index].a / grid.MaxExtinction);
                values[index] = new Color(value, 0f, 0f, 1f);
            }
            return values;
        }

        private static Color[] Encode(Color[] values, Func<Color, Color> encode)
        {
            var result = new Color[values.Length];
            for (int index = 0; index < values.Length; index++) result[index] = encode(values[index]);
            return result;
        }

        private static Color[] Dilate(Color[] values, Color[] extinction, Vector3Int size)
        {
            var result = (Color[])values.Clone();
            var filled = new bool[values.Length];
            for (int index = 0; index < values.Length; index++) filled[index] = extinction[index].a > 0f;
            for (int pass = 0; pass < DilationPasses; pass++)
            {
                var next = (bool[])filled.Clone();
                for (int z = 0; z < size.z; z++)
                for (int y = 0; y < size.y; y++)
                for (int x = 0; x < size.x; x++)
                {
                    int index = (z * size.y + y) * size.x + x;
                    if (filled[index]) continue;

                    Color sum = Color.clear;
                    int count = 0;
                    void Add(int nx, int ny, int nz)
                    {
                        if (nx < 0 || ny < 0 || nz < 0 || nx >= size.x || ny >= size.y || nz >= size.z) return;

                        int neighbour = (nz * size.y + ny) * size.x + nx;
                        if (!filled[neighbour]) return;

                        sum += result[neighbour];
                        count++;
                    }
                    Add(x - 1, y, z);
                    Add(x + 1, y, z);
                    Add(x, y - 1, z);
                    Add(x, y + 1, z);
                    Add(x, y, z - 1);
                    Add(x, y, z + 1);
                    if (count == 0) continue;

                    result[index] = sum / count;
                    next[index] = true;
                }
                filled = next;
            }
            return result;
        }

        private static byte[] CompressLevel(Color[] values, Vector3Int size, TextureFormat format)
        {
            var data = new List<byte>();
            Color32[] bytes = values.Select(item => (Color32)item).ToArray();
            var pixels = new Color32[size.x * size.y];
            for (int z = 0; z < size.z; z++)
            {
                Array.Copy(bytes, z * pixels.Length, pixels, 0, pixels.Length);
                var slice = new Texture2D(size.x, size.y, TextureFormat.RGBA32, false, true);
                try
                {
                    slice.SetPixels32(pixels);
                    slice.Apply(false, false);
                    EditorUtility.CompressTexture(slice, format, TextureCompressionQuality.Best);
                    data.AddRange(slice.GetRawTextureData());
                }
                finally
                {
                    Object.DestroyImmediate(slice);
                }
            }
            return data.ToArray();
        }

        private static byte[] RawLevel(Color[] values, Vector3Int size, GraphicsFormat format)
        {
            int channels = (int)GraphicsFormatUtility.GetComponentCount(format);
            var data = new byte[values.Length * channels];
            for (int index = 0; index < values.Length; index++)
            {
                Color32 value = values[index];
                data[index * channels] = value.r;
                if (channels < 4) continue;

                data[index * channels + 1] = value.g;
                data[index * channels + 2] = value.b;
                data[index * channels + 3] = value.a;
            }
            return data;
        }

        private static long ExpectedBytes(GraphicsFormat format, Vector3Int size)
        {
            long blockBytes = GraphicsFormatUtility.GetBlockSize(format);
            int blockWidth = (int)GraphicsFormatUtility.GetBlockWidth(format);
            int blockHeight = (int)GraphicsFormatUtility.GetBlockHeight(format);
            return (long)((size.x + blockWidth - 1) / blockWidth) * ((size.y + blockHeight - 1) / blockHeight) * size.z * blockBytes;
        }
        #endregion
    }
}
