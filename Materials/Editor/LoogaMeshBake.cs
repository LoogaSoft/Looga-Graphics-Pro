using System;
using System.Collections.Generic;
using UnityEngine;
using UnityEngine.Rendering;
using Object = UnityEngine.Object;

namespace LoogaSoft.Materials.Editor
{
    /// <summary>A mesh and the submesh that uses the migrated material.</summary>
    [Serializable]
    public struct LoogaBakeMesh
    {
        public Mesh Mesh;
        public int SubMesh;

        public LoogaBakeMesh(Mesh mesh, int subMesh)
        {
            Mesh = mesh;
            SubMesh = subMesh;
        }
    }

    /// <summary>
    /// The meshes and the UV area that the bakes of one material migration share. The bakes add their notes (overlap
    /// of UV islands) to Notes.
    /// </summary>
    public sealed class LoogaBakeContext
    {
        public static readonly Rect FullRegion = new Rect(0f, 0f, 1f, 1f);

        public readonly IReadOnlyList<LoogaBakeMesh> Meshes;
        public readonly Rect Region;
        public readonly int Margin;
        public readonly List<string> Notes = new();

        public LoogaBakeContext(IReadOnlyList<LoogaBakeMesh> meshes, Rect region, int margin)
        {
            Meshes = meshes ?? Array.Empty<LoogaBakeMesh>();
            Region = region;
            Margin = margin;
        }

        public bool HasRegion => Region != FullRegion;

        /// <summary>The tiling and offset that map mesh UV0 to a texture of the region.</summary>
        public Vector4 RegionTransform => new Vector4(1f / Region.width, 1f / Region.height,
            -Region.x / Region.width, -Region.y / Region.height);
    }

    /// <summary>
    /// Renders bakes that draw the meshes of a material in UV0 space: the source Meta pass (Unreal material baking) or
    /// a vertex attribute. Empty texels near the UV islands take the color of the island edge (dilation), so mip maps
    /// and bilinear filtering do not show the background.
    /// </summary>
    internal static class LoogaMeshBake
    {
        public const int CoveragePass = 2;
        public const int AttributePass = 3;
        public const int DilatePass = 4;
        public const int FinishPass = 5;
        public const int CropPass = 6;

        // The Meta pass must draw nearly the same texels as the UV0 coverage pass, or its raster position is not UV0.
        private const float PlacementTolerance = 0.02f;
        // Triangle counts per texel: half floats hold whole numbers up to 2048 and can blend and read back as colors.
        private const RenderTextureFormat CountFormat = RenderTextureFormat.ARGBHalf;
        // A texel differs between two draw orders when one channel changes by more than this (8-bit steps).
        private const int OrderTolerance = 2;
        private const string MetaPassName = "Meta";
        private const string AlphaTestKeyword = "_ALPHATEST_ON";

        private static readonly int MetaVertexControlId = Shader.PropertyToID("unity_MetaVertexControl");
        private static readonly int MetaFragmentControlId = Shader.PropertyToID("unity_MetaFragmentControl");
        private static readonly int OneOverOutputBoostId = Shader.PropertyToID("unity_OneOverOutputBoost");
        private static readonly int MaxOutputValueId = Shader.PropertyToID("unity_MaxOutputValue");
        private static readonly int UseLinearSpaceId = Shader.PropertyToID("unity_UseLinearSpace");
        private static readonly int AttributeSourceId = Shader.PropertyToID("_AttributeSource");
        private static readonly int DilateColorId = Shader.PropertyToID("_DilateColor");
        private static readonly int DilateMaskId = Shader.PropertyToID("_DilateMask");
        private static readonly int DilateSizeId = Shader.PropertyToID("_DilateSize");
        private static readonly int FinishColorId = Shader.PropertyToID("_FinishColor");
        private static readonly int FinishMaskId = Shader.PropertyToID("_FinishMask");
        private static readonly int FillColorId = Shader.PropertyToID("_FillColor");
        private static readonly int AlphaTextureId = Shader.PropertyToID("_AlphaTexture");
        private static readonly int AlphaModeId = Shader.PropertyToID("_AlphaMode");
        private static readonly int CropSourceId = Shader.PropertyToID("_CropSource");
        private static readonly int CropNormalId = Shader.PropertyToID("_CropNormal");
        private static readonly int AlphaClipId = Shader.PropertyToID("_AlphaClip");

        #region Bakes
        /// <summary>
        /// Renders a SourceMetaPass or MeshAttribute bake into pixels of the given size (bottom row first, 8 bits per
        /// channel). The bake material holds the channel weights and remaps of a MeshAttribute bake.
        /// </summary>
        public static Color32[] Render(LoogaTextureBake bake, Material source, Material bakeMaterial,
            LoogaBakeContext context, Vector2Int size)
        {
            bool meta = bake.Mode == LoogaBakeMode.SourceMetaPass;
            Material drawMaterial = meta ? CreateMetaMaterial(bake, source) : bakeMaterial;
            int pass = meta ? drawMaterial.FindPass(MetaPassName) : AttributePass;
            if (pass < 0) throw new InvalidOperationException($"Shader '{source.shader.name}' has no Meta pass.");
            if (!meta)
            {
                bakeMaterial.SetFloat(AttributeSourceId, (float)bake.Attribute);
            }

            var forward = new List<(Mesh mesh, int subMesh)>();
            var reversed = new List<(Mesh mesh, int subMesh)>();
            var temporary = new List<Object>();
            var targets = new List<RenderTexture>();
            Vector4[] metaGlobals = meta ? SaveMetaGlobals() : null;
            try
            {
                foreach (LoogaBakeMesh item in context.Meshes)
                {
                    // The Meta pass reads its raster position from UV2 (unity_MetaVertexControl.y). The source shader can
                    // read UV1 (Unity lightmap UVs), so the copy keeps UV1.
                    Mesh drawn = meta ? CopyWithUv0InUv2(item.Mesh, temporary) : item.Mesh;
                    forward.Add((drawn, item.SubMesh));
                    reversed.Add((CopyReversed(drawn, item.SubMesh, temporary), item.SubMesh));
                }

                var format = bake.Linear ? RenderTextureReadWrite.Linear : RenderTextureReadWrite.sRGB;
                RenderTexture data = CreateTarget(size, RenderTextureFormat.ARGB32, format, targets);
                RenderTexture order = CreateTarget(size, RenderTextureFormat.ARGB32, format, targets);
                RenderTexture coverage = CreateTarget(size, CountFormat, RenderTextureReadWrite.Linear, targets);

                var cmd = new CommandBuffer { name = "Looga Mesh Bake" };
                SetUvView(cmd, context.Region);
                if (meta)
                {
                    SetMetaGlobals(cmd);
                }
                DrawMeshes(cmd, data, forward, drawMaterial, pass);
                DrawMeshes(cmd, order, reversed, drawMaterial, pass);
                DrawMeshes(cmd, coverage, forward, bakeMaterial, CoveragePass);
                Graphics.ExecuteCommandBuffer(cmd);
                cmd.Release();

                Color32[] drawnPixels = ReadPixels(data, bake.Linear);
                float[] counts = ReadFloats(coverage);
                if (meta)
                {
                    CheckPlacement(drawnPixels, counts, source);
                }
                context.Notes.Add(DescribeOverlap(bake.Target, drawnPixels, ReadPixels(order, bake.Linear), counts));

                (RenderTexture dilated, RenderTexture mask) = Dilate(data, coverage, bakeMaterial, context, targets);
                Color fill = MeanColor(drawnPixels, counts, bake.Linear);
                if (bake.Mode == LoogaBakeMode.SourceMetaPass)
                {
                    fill.a = 0f;
                }
                RenderTexture result = Finish(dilated, mask, fill, bake, source, bakeMaterial, context, targets);
                return ReadPixels(result, bake.Linear);
            }
            finally
            {
                if (meta)
                {
                    RestoreMetaGlobals(metaGlobals);
                    Object.DestroyImmediate(drawMaterial);
                }
                foreach (Object item in temporary)
                {
                    Object.DestroyImmediate(item);
                }
                foreach (RenderTexture target in targets)
                {
                    RenderTexture.ReleaseTemporary(target);
                }
            }
        }

        /// <summary>
        /// Copies the region of a texture into pixels of the given size (bottom row first). A normal map is stored as
        /// RGB, as a normal map source file.
        /// </summary>
        public static Color32[] Crop(Texture texture, bool linear, bool normalMap, Material bakeMaterial, Rect region,
            Vector2Int size)
        {
            var targets = new List<RenderTexture>();
            var temporary = new List<Object>();
            try
            {
                var format = linear ? RenderTextureReadWrite.Linear : RenderTextureReadWrite.sRGB;
                RenderTexture target = CreateTarget(size, RenderTextureFormat.ARGB32, format, targets);
                var properties = new MaterialPropertyBlock();
                properties.SetTexture(CropSourceId, texture);
                properties.SetFloat(CropNormalId, normalMap ? 1f : 0f);

                var cmd = new CommandBuffer { name = "Looga Texture Crop" };
                SetUvView(cmd, region);
                cmd.SetRenderTarget(target);
                cmd.ClearRenderTarget(false, true, Color.clear);
                cmd.DrawMesh(CreateRegionQuad(region, temporary), Matrix4x4.identity, bakeMaterial, 0, CropPass, properties);
                Graphics.ExecuteCommandBuffer(cmd);
                cmd.Release();
                return ReadPixels(target, linear);
            }
            finally
            {
                foreach (Object item in temporary)
                {
                    Object.DestroyImmediate(item);
                }
                foreach (RenderTexture target in targets)
                {
                    RenderTexture.ReleaseTemporary(target);
                }
            }
        }

        /// <summary>
        /// The UV0 bounds of the submeshes plus the margin, snapped to the texel grid of the reference size with a
        /// width and height that are multiples of 4 texels (block compression). Returns false when UV0 leaves the
        /// 0 to 1 square.
        /// </summary>
        public static bool TryGetRegion(IReadOnlyList<LoogaBakeMesh> meshes, int referenceSize, int margin, out Rect region)
        {
            region = LoogaBakeContext.FullRegion;
            var min = new Vector2(float.MaxValue, float.MaxValue);
            var max = new Vector2(float.MinValue, float.MinValue);
            var uvs = new List<Vector2>();
            foreach (LoogaBakeMesh item in meshes)
            {
                item.Mesh.GetUVs(0, uvs);
                foreach (int index in item.Mesh.GetIndices(item.SubMesh))
                {
                    min = Vector2.Min(min, uvs[index]);
                    max = Vector2.Max(max, uvs[index]);
                }
            }
            if (min.x > max.x) return false;
            if (min.x < 0f || min.y < 0f || max.x > 1f || max.y > 1f) return false;

            float size = Mathf.Max(referenceSize, 4);
            region = Rect.MinMaxRect(
                SnapDown(min.x, size, margin), SnapDown(min.y, size, margin),
                SnapUp(max.x, size, margin), SnapUp(max.y, size, margin));
            region.width = Mathf.Min(RoundUpToBlock(region.width * size) / size, 1f - region.x);
            region.height = Mathf.Min(RoundUpToBlock(region.height * size) / size, 1f - region.y);
            return true;
        }

        /// <summary>
        /// The bake size for a source size and a UV area: a multiple of 4 texels. The full square keeps the source size.
        /// </summary>
        public static Vector2Int RegionSize(Vector2Int sourceSize, Rect region)
        {
            if (region == LoogaBakeContext.FullRegion) return sourceSize;
            return new Vector2Int(Mathf.Max(4, RoundUpToBlock(sourceSize.x * region.width)),
                Mathf.Max(4, RoundUpToBlock(sourceSize.y * region.height)));
        }
        #endregion

        #region Drawing
        // A copy of the source material without alpha clipping: the bake keeps every texel of the UV islands, and the
        // alpha comes from AlphaSource. Clipping also removes distance fades and dithering.
        private static Material CreateMetaMaterial(LoogaTextureBake bake, Material source)
        {
            var material = new Material(source) { hideFlags = HideFlags.HideAndDontSave };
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
            material.DisableKeyword(AlphaTestKeyword);
            if (material.HasFloat(AlphaClipId))
            {
                material.SetFloat(AlphaClipId, 0f);
            }
            return material;
        }

        private static void SetUvView(CommandBuffer cmd, Rect region)
        {
            cmd.SetViewProjectionMatrices(Matrix4x4.identity,
                Matrix4x4.Ortho(region.xMin, region.xMax, region.yMin, region.yMax, -10f, 10f));
        }

        private static void DrawMeshes(CommandBuffer cmd, RenderTexture target, List<(Mesh mesh, int subMesh)> meshes,
            Material material, int pass)
        {
            cmd.SetRenderTarget(target);
            cmd.ClearRenderTarget(false, true, Color.clear);
            foreach ((Mesh mesh, int subMesh) in meshes)
            {
                cmd.DrawMesh(mesh, Matrix4x4.identity, material, subMesh, pass);
            }
        }

        // Grows the islands by one texel per step until the region margin is full. Returns the color and the mask.
        private static (RenderTexture color, RenderTexture mask) Dilate(RenderTexture data, RenderTexture coverage, Material bakeMaterial,
            LoogaBakeContext context, List<RenderTexture> targets)
        {
            var size = new Vector2Int(data.width, data.height);
            var format = data.sRGB ? RenderTextureReadWrite.sRGB : RenderTextureReadWrite.Linear;
            RenderTexture colorA = data;
            RenderTexture maskA = coverage;
            RenderTexture colorB = CreateTarget(size, RenderTextureFormat.ARGB32, format, targets);
            RenderTexture maskB = CreateTarget(size, CountFormat, RenderTextureReadWrite.Linear, targets);
            var temporary = new List<Object>();
            var cmd = new CommandBuffer { name = "Looga Bake Dilation" };
            try
            {
                Mesh quad = CreateRegionQuad(context.Region, temporary);
                SetUvView(cmd, context.Region);
                int steps = Mathf.Max(context.Margin, 4) * 2;
                for (int step = 0; step < steps; step++)
                {
                    var properties = new MaterialPropertyBlock();
                    properties.SetTexture(DilateColorId, colorA);
                    properties.SetTexture(DilateMaskId, maskA);
                    properties.SetVector(DilateSizeId, new Vector4(size.x, size.y, 0f, 0f));
                    cmd.SetRenderTarget(new RenderTargetIdentifier[] { colorB, maskB }, colorB);
                    cmd.DrawMesh(quad, Matrix4x4.identity, bakeMaterial, 0, DilatePass, properties);
                    (colorA, colorB) = (colorB, colorA);
                    (maskA, maskB) = (maskB, maskA);
                }
                Graphics.ExecuteCommandBuffer(cmd);
                return (colorA, maskA);
            }
            finally
            {
                cmd.Release();
                foreach (Object item in temporary)
                {
                    Object.DestroyImmediate(item);
                }
            }
        }

        private static RenderTexture Finish(RenderTexture color, RenderTexture mask, Color fill, LoogaTextureBake bake,
            Material source, Material bakeMaterial, LoogaBakeContext context, List<RenderTexture> targets)
        {
            var size = new Vector2Int(color.width, color.height);
            var format = color.sRGB ? RenderTextureReadWrite.sRGB : RenderTextureReadWrite.Linear;
            RenderTexture target = CreateTarget(size, RenderTextureFormat.ARGB32, format, targets);
            var properties = new MaterialPropertyBlock();
            properties.SetTexture(FinishColorId, color);
            properties.SetTexture(FinishMaskId, mask);
            properties.SetColor(FillColorId, fill);
            Texture alpha = !string.IsNullOrEmpty(bake.AlphaSource) && source.HasTexture(bake.AlphaSource)
                ? source.GetTexture(bake.AlphaSource) : null;
            float mode = alpha != null ? 2f : bake.Mode == LoogaBakeMode.SourceMetaPass ? 1f : 0f;
            properties.SetTexture(AlphaTextureId, alpha != null ? alpha : Texture2D.whiteTexture);
            properties.SetFloat(AlphaModeId, mode);

            var temporary = new List<Object>();
            var cmd = new CommandBuffer { name = "Looga Bake Finish" };
            try
            {
                SetUvView(cmd, context.Region);
                cmd.SetRenderTarget(target);
                cmd.ClearRenderTarget(false, true, Color.clear);
                cmd.DrawMesh(CreateRegionQuad(context.Region, temporary), Matrix4x4.identity, bakeMaterial, 0, FinishPass,
                    properties);
                Graphics.ExecuteCommandBuffer(cmd);
                return target;
            }
            finally
            {
                cmd.Release();
                foreach (Object item in temporary)
                {
                    Object.DestroyImmediate(item);
                }
            }
        }

        // The mean of the covered texels, as a linear shader value (a color bake stores sRGB bytes).
        private static Color MeanColor(Color32[] pixels, float[] counts, bool linear)
        {
            var sum = Vector4.zero;
            int count = 0;
            for (int i = 0; i < counts.Length; i++)
            {
                if (counts[i] < 0.5f) continue;

                Color pixel = pixels[i];
                sum += linear ? (Vector4)pixel : (Vector4)pixel.linear;
                count++;
            }
            return count > 0 ? (Color)(sum / count) : Color.clear;
        }
        #endregion

        #region Checks
        // A Meta pass that ignores the raster position control draws the mesh in object space: stop the bake.
        private static void CheckPlacement(Color32[] drawn, float[] counts, Material source)
        {
            int union = 0;
            int mismatch = 0;
            for (int i = 0; i < counts.Length; i++)
            {
                bool covered = counts[i] > 0.5f;
                bool metaDrawn = drawn[i].a > 0;
                if (!covered && !metaDrawn) continue;

                union++;
                if (covered != metaDrawn)
                {
                    mismatch++;
                }
            }
            if (union == 0 || mismatch > union * PlacementTolerance)
            {
                throw new InvalidOperationException($"The Meta pass of '{source.shader.name}' did not draw the meshes at " +
                    $"their UV0 position ({mismatch} of {union} texels differ).");
            }
        }

        // Overlapping UV islands share texels. The last triangle sets a shared texel, so the result can depend on the
        // draw order. The second draw uses the reversed triangle order.
        private static string DescribeOverlap(string target, Color32[] forward, Color32[] reversed, float[] counts)
        {
            int covered = 0;
            int shared = 0;
            int orderDependent = 0;
            int largest = 0;
            for (int i = 0; i < counts.Length; i++)
            {
                if (counts[i] < 0.5f) continue;

                covered++;
                if (counts[i] > 1.5f)
                {
                    shared++;
                }
                int difference = Mathf.Max(Mathf.Max(Mathf.Abs(forward[i].r - reversed[i].r),
                    Mathf.Abs(forward[i].g - reversed[i].g)), Mathf.Max(Mathf.Abs(forward[i].b - reversed[i].b),
                    Mathf.Abs(forward[i].a - reversed[i].a)));
                if (difference > OrderTolerance)
                {
                    orderDependent++;
                }
                largest = Mathf.Max(largest, difference);
            }
            float share = covered > 0 ? 100f / covered : 0f;
            return $"{target}: {covered} texels, {shared * share:0.#} % under more than one triangle, " +
                   $"{orderDependent * share:0.#} % change with the draw order (largest change {largest}/255).";
        }
        #endregion

        #region Helpers
        private static RenderTexture CreateTarget(Vector2Int size, RenderTextureFormat format, RenderTextureReadWrite readWrite,
            List<RenderTexture> targets)
        {
            RenderTexture target = RenderTexture.GetTemporary(size.x, size.y, 0, format, readWrite);
            target.filterMode = FilterMode.Point;
            targets.Add(target);
            return target;
        }

        private static Mesh CopyWithUv0InUv2(Mesh mesh, List<Object> temporary)
        {
            Mesh copy = Object.Instantiate(mesh);
            copy.hideFlags = HideFlags.HideAndDontSave;
            var uvs = new List<Vector2>();
            mesh.GetUVs(0, uvs);
            copy.SetUVs(2, uvs);
            temporary.Add(copy);
            return copy;
        }

        private static Mesh CopyReversed(Mesh mesh, int subMesh, List<Object> temporary)
        {
            Mesh copy = Object.Instantiate(mesh);
            copy.hideFlags = HideFlags.HideAndDontSave;
            int[] indices = mesh.GetTriangles(subMesh);
            var reversed = new int[indices.Length];
            int triangles = indices.Length / 3;
            for (int i = 0; i < triangles; i++)
            {
                int from = (triangles - 1 - i) * 3;
                reversed[i * 3] = indices[from];
                reversed[i * 3 + 1] = indices[from + 1];
                reversed[i * 3 + 2] = indices[from + 2];
            }
            copy.SetTriangles(reversed, subMesh);
            temporary.Add(copy);
            return copy;
        }

        // A quad that covers the region in UV0 space, for the full-target passes.
        private static Mesh CreateRegionQuad(Rect region, List<Object> temporary)
        {
            var quad = new Mesh { name = "Looga Bake Region", hideFlags = HideFlags.HideAndDontSave };
            var corners = new[]
            {
                new Vector2(region.xMin, region.yMin), new Vector2(region.xMax, region.yMin),
                new Vector2(region.xMax, region.yMax), new Vector2(region.xMin, region.yMax)
            };
            quad.SetVertices(Array.ConvertAll(corners, corner => new Vector3(corner.x, corner.y, 0f)));
            quad.SetUVs(0, corners);
            quad.SetTriangles(new[] { 0, 1, 2, 0, 2, 3 }, 0);
            temporary.Add(quad);
            return quad;
        }

        // The stored bytes of an 8-bit target (an sRGB target is not decoded).
        private static Color32[] ReadPixels(RenderTexture target, bool linear)
        {
            RenderTexture previous = RenderTexture.active;
            var texture = new Texture2D(target.width, target.height, TextureFormat.RGBA32, false, linear);
            try
            {
                RenderTexture.active = target;
                texture.ReadPixels(new Rect(0, 0, target.width, target.height), 0, 0);
                texture.Apply();
                return texture.GetPixels32();
            }
            finally
            {
                RenderTexture.active = previous;
                Object.DestroyImmediate(texture);
            }
        }

        // The red channel of a count target, in the row order of ReadPixels.
        private static float[] ReadFloats(RenderTexture target)
        {
            RenderTexture previous = RenderTexture.active;
            var texture = new Texture2D(target.width, target.height, TextureFormat.RGBAHalf, false, true);
            try
            {
                RenderTexture.active = target;
                texture.ReadPixels(new Rect(0, 0, target.width, target.height), 0, 0);
                texture.Apply();
                return Array.ConvertAll(texture.GetPixels(), pixel => pixel.r);
            }
            finally
            {
                RenderTexture.active = previous;
                Object.DestroyImmediate(texture);
            }
        }

        private static Vector4[] SaveMetaGlobals()
        {
            return new[]
            {
                Shader.GetGlobalVector(MetaVertexControlId), Shader.GetGlobalVector(MetaFragmentControlId),
                new Vector4(Shader.GetGlobalFloat(OneOverOutputBoostId), Shader.GetGlobalFloat(MaxOutputValueId),
                    Shader.GetGlobalFloat(UseLinearSpaceId), 0f)
            };
        }

        // Raster position from UV2 (UV0 copy), albedo output, no albedo boost, linear emission.
        private static void SetMetaGlobals(CommandBuffer cmd)
        {
            cmd.SetGlobalVector(MetaVertexControlId, new Vector4(0f, 1f, 0f, 0f));
            cmd.SetGlobalVector(MetaFragmentControlId, new Vector4(1f, 0f, 0f, 0f));
            cmd.SetGlobalFloat(OneOverOutputBoostId, 1f);
            cmd.SetGlobalFloat(MaxOutputValueId, 1f);
            cmd.SetGlobalFloat(UseLinearSpaceId, 1f);
        }

        private static void RestoreMetaGlobals(Vector4[] values)
        {
            Shader.SetGlobalVector(MetaVertexControlId, values[0]);
            Shader.SetGlobalVector(MetaFragmentControlId, values[1]);
            Shader.SetGlobalFloat(OneOverOutputBoostId, values[2].x);
            Shader.SetGlobalFloat(MaxOutputValueId, values[2].y);
            Shader.SetGlobalFloat(UseLinearSpaceId, values[2].z);
        }

        private static float SnapDown(float value, float size, int margin)
        {
            return Mathf.Max(0f, Mathf.Floor(value * size - margin) / size);
        }

        private static float SnapUp(float value, float size, int margin)
        {
            return Mathf.Min(1f, Mathf.Ceil(value * size + margin) / size);
        }

        private static int RoundUpToBlock(float texels)
        {
            return Mathf.CeilToInt(texels / 4f - 1e-4f) * 4;
        }
        #endregion
    }
}
