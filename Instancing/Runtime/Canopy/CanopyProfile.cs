using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Text;
using Unity.Burst;
using Unity.Collections;
using Unity.Jobs;
using Unity.Mathematics;
using UnityEngine;

namespace LoogaSoft.Instancing
{
    /// <summary>
    /// Sky occlusion density of one prototype: extinction per meter in prototype-space voxels, with a mip chain.
    /// Foliage is a partly transparent medium (Beer-Lambert), so a ray through a voxel keeps exp(-extinction x length).
    /// </summary>
    internal sealed class CanopyProfile
    {
        /// <summary>Mip levels of each profile. Level l halves the voxel count of level l - 1 on each axis.</summary>
        public const int MaxLevels = 6;

        /// <summary>Prototype-space position of the minimum corner of voxel 0.</summary>
        public Vector3 Origin;
        /// <summary>Voxel edge length of level 0, in prototype units.</summary>
        public float Cell;
        /// <summary>Voxels of level 0 along each axis.</summary>
        public Vector3Int Size;
        public int Levels;
        /// <summary>Extinction per prototype unit of all levels, level 0 first. X changes fastest, then Y, then Z.</summary>
        public float[] Extinction;
        /// <summary>Total leaf and bark area that the profile holds (one side), in square prototype units.</summary>
        public float SurfaceArea;

        /// <summary>Voxel count of one level.</summary>
        public static Vector3Int LevelSize(Vector3Int size, int level)
        {
            for (int i = 0; i < level; i++)
            {
                size = new Vector3Int((size.x + 1) / 2, (size.y + 1) / 2, (size.z + 1) / 2);
            }
            return size;
        }

        /// <summary>Index of the first voxel of one level in <see cref="Extinction"/>.</summary>
        public int LevelOffset(int level)
        {
            int offset = 0;
            for (int i = 0; i < level; i++)
            {
                Vector3Int size = LevelSize(Size, i);
                offset += size.x * size.y * size.z;
            }
            return offset;
        }
    }

    /// <summary>
    /// Builds a <see cref="CanopyProfile"/> from the LOD0 triangles of a prototype (the Unreal method: a field per mesh
    /// from its triangles, foliage marked by its two-sided materials).
    /// </summary>
    internal static class CanopyProfileBuilder
    {
        /// <summary>Largest voxel count along one axis of level 0.</summary>
        public const int MaxCells = 64;
        /// <summary>Smallest voxel edge, in prototype units.</summary>
        public const float MinCell = 1f;
        // Largest edge of an alpha map that the builder reads.
        private const int MaxAlphaSize = 1024;
        // Texels of the alpha map for each coverage sample.
        private const float TexelsPerSample = 32f;
        private const int MaxSamplesPerTriangle = 256;
        // Triangles of one sampling chunk. Each chunk adds into its own voxel grid, so chunks run in parallel.
        private const int TrianglesPerChunk = 2048;
        private const int MaxChunks = 32;
        // Part of every key. A change of the build method changes it, so libraries build their profiles again.
        private const string KeyVersion = "canopy-profile-2";

        /// <summary>Time of the builds since the last <see cref="ResetTimes"/>, in stopwatch ticks.</summary>
        internal struct BuildTimes
        {
            public int Profiles;
            public long MeshReads;
            public int AlphaMaps;
            public long AlphaReads;
            public long Sampling;
        }

        internal static BuildTimes Times;

        /// <summary>Alpha coverage source of one material.</summary>
        internal sealed class AlphaMap
        {
            public int Width;
            public int Height;
            public byte[] Alpha;
            public Vector4 ScaleOffset;
            public float Cutoff;
            public float ColorAlpha;
        }

        /// <summary>
        /// True when the material is foliage: it draws both faces or clips by alpha (Unreal: mostly two-sided).
        /// </summary>
        public static bool IsFoliage(Material material)
        {
            if (!material) return false;
            return IsTwoSided(material) || ClipsAlpha(material);
        }

        internal static void ResetTimes()
        {
            Times = default;
        }

        /// <summary>
        /// Identity of the profile inputs: the LOD0 meshes, their placement in the prototype and the alpha inputs of
        /// their materials. It uses names and values only, so the editor and a player compute the same key.
        /// </summary>
        internal static string GetKey(InstancePrototype prototype)
        {
            var text = new StringBuilder(512);
            text.Append(KeyVersion).Append('|');
            foreach (InstancePrototype.Part part in prototype.Parts)
            {
                if (part.Lod != 0 || !part.Mesh) continue;
                Mesh mesh = part.Mesh;
                text.Append(mesh.name).Append('|').Append(mesh.vertexCount).Append('|').Append(mesh.subMeshCount)
                    .Append('|').Append(part.Submesh).Append('|').Append(part.IndexStart).Append('|')
                    .Append(part.IndexCount).Append('|');
                Append(text, mesh.bounds.center);
                Append(text, mesh.bounds.size);
                for (int i = 0; i < 16; i++)
                {
                    Append(text, part.Local[i]);
                }
                AppendMaterial(text, part.Material);
            }
            return Hash128.Compute(text.ToString()).ToString();
        }

        /// <summary>
        /// The bounds of the LOD0 meshes at rest. The prototype bounds also hold the reach of the wind, so a wind change
        /// would make every stored profile old.
        /// </summary>
        public static Bounds RestBounds(InstancePrototype prototype)
        {
            Bounds bounds = default;
            bool any = false;
            foreach (InstancePrototype.Part part in prototype.Parts)
            {
                if (part.Lod != 0 || !part.Mesh) continue;

                Bounds mesh = InstancePrototype.TransformBounds(part.Mesh.bounds, part.Local);
                if (any)
                {
                    bounds.Encapsulate(mesh);
                }
                else
                {
                    bounds = mesh;
                    any = true;
                }
            }
            return bounds;
        }

        /// <summary>
        /// Requests the mips of the alpha textures that a build reads. False while one of them streams in. The build
        /// releases the textures.
        /// </summary>
        public static bool RequestInputs(InstancePrototype prototype)
        {
            bool ready = true;
            foreach (InstancePrototype.Part part in prototype.Parts)
            {
                if (part.Lod != 0 || !part.Mesh) continue;

                Texture2D texture = AlphaTexture(part.Material);
                if (texture) ready &= TextureStreaming.RequireForRead(texture, Mathf.Min(texture.width, MaxAlphaSize));
            }
            return ready;
        }

        /// <summary>True when one or more LOD0 parts of the prototype are foliage.</summary>
        public static bool HasFoliage(InstancePrototype prototype)
        {
            foreach (InstancePrototype.Part part in prototype.Parts)
            {
                if (part.Lod == 0 && IsFoliage(part.Material)) return true;
            }
            return false;
        }

        /// <summary>
        /// Build the profile. Extinction = sum of (area x sides x alpha coverage) / (4 x voxel volume): the mean
        /// projected area of randomly turned surfaces is one quarter of their two-sided area (Cauchy).
        /// </summary>
        /// <param name="alphaMaps">Alpha maps of the materials that the builder read before. The builder adds to it.</param>
        /// <param name="failure">The reason when the method returns null.</param>
        public static CanopyProfile Build(InstancePrototype prototype, Dictionary<Material, AlphaMap> alphaMaps,
            out string failure)
        {
            failure = null;
            Bounds bounds = RestBounds(prototype);
            float extent = Mathf.Max(bounds.size.x, Mathf.Max(bounds.size.y, bounds.size.z));
            if (extent <= 0f)
            {
                failure = "empty bounds";
                return null;
            }

            float cell = Mathf.Max(MinCell, extent / (MaxCells - 1));
            var size = new Vector3Int(
                Mathf.Max(1, Mathf.CeilToInt(bounds.size.x / cell) + 1),
                Mathf.Max(1, Mathf.CeilToInt(bounds.size.y / cell) + 1),
                Mathf.Max(1, Mathf.CeilToInt(bounds.size.z / cell) + 1));
            Vector3 origin = bounds.center - 0.5f * cell * (Vector3)size;
            var area = new float[size.x * size.y * size.z];
            float totalArea = 0f;

            foreach (InstancePrototype.Part part in prototype.Parts)
            {
                if (part.Lod != 0 || !part.Mesh) continue;
                if (!AddPart(part, origin, cell, size, area, alphaMaps, ref totalArea, out failure)) return null;
            }

            var profile = new CanopyProfile
            {
                Origin = origin,
                Cell = cell,
                Size = size,
                SurfaceArea = totalArea
            };
            profile.Levels = Mathf.Min(CanopyProfile.MaxLevels, 1 + Mathf.CeilToInt(Mathf.Log(Mathf.Max(size.x,
                Mathf.Max(size.y, size.z)), 2f)));
            profile.Extinction = new float[profile.LevelOffset(profile.Levels)];
            Times.Profiles++;
            float toExtinction = 1f / (4f * cell * cell * cell);
            for (int i = 0; i < area.Length; i++)
            {
                profile.Extinction[i] = area[i] * toExtinction;
            }
            BuildMips(profile);
            return profile;
        }

        /// <summary>Fill the levels above 0. A parent voxel holds the mean extinction of its eight child voxels.</summary>
        public static void BuildMips(CanopyProfile profile)
        {
            for (int level = 1; level < profile.Levels; level++)
            {
                Vector3Int child = CanopyProfile.LevelSize(profile.Size, level - 1);
                Vector3Int parent = CanopyProfile.LevelSize(profile.Size, level);
                int childOffset = profile.LevelOffset(level - 1);
                int parentOffset = profile.LevelOffset(level);
                for (int z = 0; z < parent.z; z++)
                for (int y = 0; y < parent.y; y++)
                for (int x = 0; x < parent.x; x++)
                {
                    float sum = 0f;
                    for (int dz = 0; dz < 2; dz++)
                    for (int dy = 0; dy < 2; dy++)
                    for (int dx = 0; dx < 2; dx++)
                    {
                        int cx = 2 * x + dx;
                        int cy = 2 * y + dy;
                        int cz = 2 * z + dz;
                        // Voxels outside the child level are empty space inside the parent voxel.
                        if (cx >= child.x || cy >= child.y || cz >= child.z) continue;
                        sum += profile.Extinction[childOffset + cx + child.x * (cy + child.y * cz)];
                    }
                    profile.Extinction[parentOffset + x + parent.x * (y + parent.y * z)] = 0.125f * sum;
                }
            }
        }

        #region Triangles
        private static bool AddPart(in InstancePrototype.Part part, Vector3 origin, float cell, Vector3Int size,
            float[] area, Dictionary<Material, AlphaMap> alphaMaps, ref float totalArea, out string failure)
        {
            failure = null;
            long start = Stopwatch.GetTimestamp();
            Mesh mesh = part.Mesh;
            if (!mesh.isReadable && !Application.isEditor)
            {
                failure = "mesh '" + mesh.name + "' is not readable";
                return false;
            }

            Vector3[] vertices = mesh.vertices;
            if (vertices.Length != mesh.vertexCount)
            {
                // The editor can refuse a read for a short time. The caller tries again later.
                failure = "the editor refused a read of mesh '" + mesh.name + "'";
                return false;
            }

            Vector2[] uvs = mesh.uv;
            int[] indices = ReadIndices(mesh, part, out failure);
            if (indices == null) return false;
            long read = Stopwatch.GetTimestamp();
            Times.MeshReads += read - start;

            // A streamed alpha texture must have the mip that the read needs. The caller tries again later.
            Texture2D alphaTexture = AlphaTexture(part.Material);
            if (alphaTexture && !alphaMaps.ContainsKey(part.Material) &&
                !TextureStreaming.RequireForRead(alphaTexture, Mathf.Min(alphaTexture.width, MaxAlphaSize)))
            {
                failure = "the alpha texture '" + alphaTexture.name + "' is streaming in";
                return false;
            }
            AlphaMap alpha = GetAlphaMap(part.Material, alphaMaps);
            if (alphaTexture) TextureStreaming.Release(alphaTexture);
            long sampling = Stopwatch.GetTimestamp();
            bool hasUv = uvs.Length == vertices.Length && alpha != null;
            int triangles = indices.Length / 3;
            int voxels = size.x * size.y * size.z;
            int chunks = Mathf.Clamp((triangles + TrianglesPerChunk - 1) / TrianglesPerChunk, 1, MaxChunks);

            var vertexData = new NativeArray<Vector3>(vertices, Allocator.TempJob);
            var uvData = hasUv ? new NativeArray<Vector2>(uvs, Allocator.TempJob) :
                new NativeArray<Vector2>(1, Allocator.TempJob);
            var indexData = new NativeArray<int>(indices, Allocator.TempJob);
            var alphaData = hasUv ? new NativeArray<byte>(alpha.Alpha, Allocator.TempJob) :
                new NativeArray<byte>(1, Allocator.TempJob);
            var chunkAreas = new NativeArray<float>(chunks * voxels, Allocator.TempJob);
            var chunkTotals = new NativeArray<float>(chunks, Allocator.TempJob);
            var grid = new NativeArray<float>(voxels, Allocator.TempJob);
            try
            {
                var job = new SampleJob
                {
                    Vertices = vertexData.Reinterpret<float3>(),
                    Uvs = uvData.Reinterpret<float2>(),
                    Indices = indexData,
                    Alpha = alphaData,
                    HasUv = hasUv,
                    AlphaSize = hasUv ? new int2(alpha.Width, alpha.Height) : int2.zero,
                    ScaleOffset = hasUv ? (float4)alpha.ScaleOffset : float4.zero,
                    Cutoff = hasUv ? alpha.Cutoff : 0f,
                    ColorAlpha = hasUv ? alpha.ColorAlpha : 1f,
                    Local = part.Local,
                    Sides = IsTwoSided(part.Material) ? 2f : 1f,
                    Origin = origin,
                    Cell = cell,
                    Size = new int3(size.x, size.y, size.z),
                    Triangles = triangles,
                    ChunkTriangles = (triangles + chunks - 1) / chunks,
                    ChunkAreas = chunkAreas,
                    ChunkTotals = chunkTotals
                };
                JobHandle handle = job.Schedule(chunks, 1);
                var sum = new SumJob { Chunks = chunks, Voxels = voxels, ChunkAreas = chunkAreas, Grid = grid };
                sum.Schedule(voxels, 1024, handle).Complete();

                for (int i = 0; i < voxels; i++)
                {
                    area[i] += grid[i];
                }
                for (int c = 0; c < chunks; c++)
                {
                    totalArea += chunkTotals[c];
                }
            }
            finally
            {
                vertexData.Dispose();
                uvData.Dispose();
                indexData.Dispose();
                alphaData.Dispose();
                chunkAreas.Dispose();
                chunkTotals.Dispose();
                grid.Dispose();
            }
            Times.Sampling += Stopwatch.GetTimestamp() - sampling;
            return true;
        }

        /// <summary>
        /// Coverage samples of the triangles of one chunk. A triangle gets samples for its area and for the alpha
        /// texels it covers; each sample adds area x sides x alpha coverage / samples to the voxel that holds it.
        /// </summary>
        [BurstCompile]
        private struct SampleJob : IJobParallelFor
        {
            [ReadOnly] public NativeArray<float3> Vertices;
            [ReadOnly] public NativeArray<float2> Uvs;
            [ReadOnly] public NativeArray<int> Indices;
            [ReadOnly] public NativeArray<byte> Alpha;
            public bool HasUv;
            public int2 AlphaSize;
            public float4 ScaleOffset;
            public float Cutoff;
            public float ColorAlpha;
            public float4x4 Local;
            public float Sides;
            public float3 Origin;
            public float Cell;
            public int3 Size;
            public int Triangles;
            public int ChunkTriangles;
            // Chunk c owns voxels [c x voxel count, (c + 1) x voxel count).
            [NativeDisableParallelForRestriction] public NativeArray<float> ChunkAreas;
            public NativeArray<float> ChunkTotals;

            public void Execute(int chunk)
            {
                int voxels = Size.x * Size.y * Size.z;
                int areaOffset = chunk * voxels;
                int first = chunk * ChunkTriangles;
                int last = math.min(Triangles, first + ChunkTriangles);
                float sampleArea = 0.25f * Cell * Cell;
                float total = 0f;
                for (int triangle = first; triangle < last; triangle++)
                {
                    int t = 3 * triangle;
                    int i0 = Indices[t];
                    int i1 = Indices[t + 1];
                    int i2 = Indices[t + 2];
                    float3 a = math.transform(Local, Vertices[i0]);
                    float3 ab = math.transform(Local, Vertices[i1]) - a;
                    float3 ac = math.transform(Local, Vertices[i2]) - a;
                    float triangleArea = 0.5f * math.length(math.cross(ab, ac));
                    if (triangleArea <= 0f) continue;

                    int samples = (int)math.ceil(triangleArea / sampleArea);
                    float2 uvA = float2.zero, uvAB = float2.zero, uvAC = float2.zero;
                    if (HasUv)
                    {
                        uvA = Uvs[i0] * ScaleOffset.xy + ScaleOffset.zw;
                        uvAB = Uvs[i1] * ScaleOffset.xy + ScaleOffset.zw - uvA;
                        uvAC = Uvs[i2] * ScaleOffset.xy + ScaleOffset.zw - uvA;
                        float texels = 0.5f * math.abs(uvAB.x * uvAC.y - uvAB.y * uvAC.x) * AlphaSize.x * AlphaSize.y;
                        samples = math.max(samples, (int)math.ceil(texels / TexelsPerSample));
                    }
                    samples = math.clamp(samples, 1, MaxSamplesPerTriangle);

                    float weight = triangleArea * Sides / samples;
                    // R2 sequence (golden ratio in two dimensions), offset by the triangle index.
                    float u = math.frac(t * 0.0137f);
                    float v = math.frac(t * 0.0731f);
                    for (int s = 0; s < samples; s++)
                    {
                        u = math.frac(u + 0.7548777f);
                        v = math.frac(v + 0.5698403f);
                        float su = u;
                        float sv = v;
                        if (su + sv > 1f)
                        {
                            su = 1f - su;
                            sv = 1f - sv;
                        }

                        float coverage = HasUv ? Coverage(uvA + su * uvAB + sv * uvAC) : 1f;
                        if (coverage <= 0f) continue;
                        float3 grid = (a + su * ab + sv * ac - Origin) / Cell;
                        int x = math.clamp((int)grid.x, 0, Size.x - 1);
                        int y = math.clamp((int)grid.y, 0, Size.y - 1);
                        int z = math.clamp((int)grid.z, 0, Size.z - 1);
                        ChunkAreas[areaOffset + x + Size.x * (y + Size.y * z)] += weight * coverage;
                        total += weight * coverage / Sides;
                    }
                }
                ChunkTotals[chunk] = total;
            }

            private float Coverage(float2 uv)
            {
                int x = math.clamp((int)(math.frac(uv.x) * AlphaSize.x), 0, AlphaSize.x - 1);
                int y = math.clamp((int)(math.frac(uv.y) * AlphaSize.y), 0, AlphaSize.y - 1);
                float alpha = Alpha[x + y * AlphaSize.x] * (1f / 255f) * ColorAlpha;
                return alpha >= Cutoff ? 1f : 0f;
            }
        }

        /// <summary>Add the voxel grids of all chunks.</summary>
        [BurstCompile]
        private struct SumJob : IJobParallelFor
        {
            public int Chunks;
            public int Voxels;
            [ReadOnly] public NativeArray<float> ChunkAreas;
            public NativeArray<float> Grid;

            public void Execute(int voxel)
            {
                float sum = 0f;
                for (int c = 0; c < Chunks; c++)
                {
                    sum += ChunkAreas[c * Voxels + voxel];
                }
                Grid[voxel] = sum;
            }
        }

        private static int[] ReadIndices(Mesh mesh, in InstancePrototype.Part part, out string failure)
        {
            failure = null;
            if (mesh.GetTopology(part.Submesh) != MeshTopology.Triangles)
            {
                failure = "mesh '" + mesh.name + "' submesh " + part.Submesh + " is not triangles";
                return null;
            }

            int[] submesh = mesh.GetIndices(part.Submesh, true);
            uint submeshStart = mesh.GetIndexStart(part.Submesh);
            // A mesh LOD part draws a range inside the submesh. The submesh indices start at the submesh start.
            long first = (long)part.IndexStart - submeshStart;
            if (first == 0 && part.IndexCount == submesh.Length) return submesh;
            if (first < 0 || first + part.IndexCount > submesh.Length)
            {
                failure = "mesh '" + mesh.name + "' part range is outside submesh " + part.Submesh;
                return null;
            }

            var range = new int[part.IndexCount];
            Array.Copy(submesh, (int)first, range, 0, (int)part.IndexCount);
            return range;
        }
        #endregion

        #region Alpha
        private static bool IsTwoSided(Material material)
        {
            return material.HasProperty("_Cull") && material.GetFloat("_Cull") < 0.5f;
        }

        private static bool ClipsAlpha(Material material)
        {
            if (material.IsKeywordEnabled("_ALPHATEST_ON")) return true;
            return material.HasProperty("_AlphaClip") && material.GetFloat("_AlphaClip") > 0.5f;
        }

        private static AlphaMap GetAlphaMap(Material material, Dictionary<Material, AlphaMap> alphaMaps)
        {
            if (!material || !ClipsAlpha(material)) return null;
            if (alphaMaps.TryGetValue(material, out AlphaMap map)) return map;

            long start = Stopwatch.GetTimestamp();
            string property = AlphaProperty(material);
            Texture2D texture = property == null ? null : material.GetTexture(property) as Texture2D;
            if (!texture)
            {
                alphaMaps[material] = null;
                return null;
            }

            map = new AlphaMap
            {
                Width = Mathf.Min(texture.width, MaxAlphaSize),
                Height = Mathf.Min(texture.height, MaxAlphaSize),
                Cutoff = material.HasProperty("_Cutoff") ? material.GetFloat("_Cutoff") : 0.5f,
                ColorAlpha = material.HasProperty("_BaseColor") ? material.GetColor("_BaseColor").a : 1f
            };
            Vector2 scale = material.GetTextureScale(property);
            Vector2 offset = material.GetTextureOffset(property);
            map.ScaleOffset = new Vector4(scale.x, scale.y, offset.x, offset.y);
            map.Alpha = ReadAlpha(texture, map.Width, map.Height);
            alphaMaps[material] = map;
            Times.AlphaMaps++;
            Times.AlphaReads += Stopwatch.GetTimestamp() - start;
            return map;
        }

        private static Texture2D AlphaTexture(Material material)
        {
            if (!material || !ClipsAlpha(material)) return null;

            string property = AlphaProperty(material);
            return property == null ? null : material.GetTexture(property) as Texture2D;
        }

        private static string AlphaProperty(Material material)
        {
            return material.HasProperty("_BaseMap") ? "_BaseMap" : material.HasProperty("_MainTex") ? "_MainTex" : null;
        }

        // The material values that the profile reads: faces, alpha clip and the alpha map with its transform.
        private static void AppendMaterial(StringBuilder text, Material material)
        {
            if (!material)
            {
                text.Append("<none>|");
                return;
            }
            bool clips = ClipsAlpha(material);
            text.Append(IsTwoSided(material) ? 2 : 1).Append('|').Append(clips ? 1 : 0).Append('|');
            if (!clips) return;

            string property = AlphaProperty(material);
            Texture texture = property == null ? null : material.GetTexture(property);
            if (!texture)
            {
                text.Append("<no map>|");
                return;
            }
            text.Append(texture.name).Append('|').Append(texture.width).Append('|').Append(texture.height).Append('|');
            Vector2 scale = material.GetTextureScale(property);
            Vector2 offset = material.GetTextureOffset(property);
            Append(text, new Vector3(scale.x, scale.y, offset.x));
            Append(text, offset.y);
            Append(text, material.HasProperty("_Cutoff") ? material.GetFloat("_Cutoff") : 0.5f);
            Append(text, material.HasProperty("_BaseColor") ? material.GetColor("_BaseColor").a : 1f);
        }

        private static void Append(StringBuilder text, float value)
        {
            text.Append(BitConverter.SingleToInt32Bits(value)).Append('|');
        }

        private static void Append(StringBuilder text, Vector3 value)
        {
            Append(text, value.x);
            Append(text, value.y);
            Append(text, value.z);
        }

        // The GPU reads the texture, so the texture does not need to be readable.
        private static byte[] ReadAlpha(Texture2D texture, int width, int height)
        {
            RenderTexture target = RenderTexture.GetTemporary(width, height, 0, RenderTextureFormat.ARGB32,
                RenderTextureReadWrite.Linear);
            RenderTexture active = RenderTexture.active;
            var readback = new Texture2D(width, height, TextureFormat.RGBA32, false, true);
            try
            {
                Graphics.Blit(texture, target);
                RenderTexture.active = target;
                readback.ReadPixels(new Rect(0, 0, width, height), 0, 0, false);
                Color32[] pixels = readback.GetPixels32();
                var alpha = new byte[pixels.Length];
                for (int i = 0; i < pixels.Length; i++)
                {
                    alpha[i] = pixels[i].a;
                }
                return alpha;
            }
            finally
            {
                RenderTexture.active = active;
                RenderTexture.ReleaseTemporary(target);
                UnityEngine.Object.DestroyImmediate(readback);
            }
        }
        #endregion
    }
}
