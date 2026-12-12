using System.Collections.Generic;
using UnityEngine;

namespace LoogaSoft.VirtualGeometry.Editor
{
    /// <summary>
    /// Turns the alpha-masked leaf cards of a mesh into opaque leaf geometry (as Unreal Nanite foliage expects): each
    /// card triangle of a masked material with a VG alpha texture becomes a card of an assembly. Card triangles with the
    /// same footprint (the same UV triangle in the same material) share one part, so the geometry of a repeated card is
    /// stored once.
    /// </summary>
    public static class VgLeafCutout
    {
        /// <summary>The default outline tolerance: 1/1024 of the alpha texture size (2 texels at 2048).</summary>
        public const float DefaultTolerance = 1f / 1024f;

        // Weights nearer than this to 0 or to the opposite edge (sum 1) are on the edge: float error of the UV
        // conversion of an outline point that lies on the edge (1e-5 of a 2048 texel edge is 0.02 texels).
        private const float EdgeWeight = 1e-5f;

        /// <summary>The default smallest outline or hole, in square texels.</summary>
        public const float DefaultMinimumArea = 4f;

        /// <summary>
        /// The assembly source of a mesh: the masked card triangles become cards of parts, the other triangles stay.
        /// </summary>
        /// <param name="mesh">The mesh. A mesh without CPU data is read from its GPU buffers.</param>
        /// <param name="materials">The material of each sub-mesh (material slot).</param>
        /// <param name="tolerance">The outline tolerance as a share of the alpha texture size.</param>
        /// <param name="minimumArea">Outlines and holes with less area are dropped, in square texels.</param>
        public static VgAssemblySource Build(Mesh mesh, IReadOnlyList<Material> materials,
            float tolerance = DefaultTolerance, float minimumArea = DefaultMinimumArea)
        {
            return Build(Prepare(mesh, materials), tolerance, minimumArea);
        }

        /// <summary>The inputs of a cutout, read from the mesh, the materials and the alpha textures.</summary>
        internal sealed class Input
        {
            public VgMeshSource Source;
            // The leaf data of each material slot, or null for a slot without leaf cards.
            public LeafMaterial[] Leaves;
        }

        /// <summary>
        /// Reads the inputs of a cutout (mesh data, materials, the alpha masks of the leaf slots). Unity object API: call
        /// on the main thread. <see cref="Build(Input, float, float)"/> then runs on any thread.
        /// </summary>
        internal static Input Prepare(Mesh mesh, IReadOnlyList<Material> materials)
        {
            var input = new Input { Source = VgMeshSource.FromMesh(mesh) };
            int slots = materials?.Count ?? 0;
            input.Leaves = new LeafMaterial[slots];
            var masks = new Dictionary<Texture, VgLeafMask>();
            for (int slot = 0; slot < slots; slot++)
            {
                input.Leaves[slot] = LeafOf(materials[slot], masks);
            }
            return input;
        }

        /// <summary>The cutout of prepared inputs. No Unity object API: runs on any thread.</summary>
        internal static VgAssemblySource Build(Input input, float tolerance = DefaultTolerance,
            float minimumArea = DefaultMinimumArea)
        {
            VgMeshSource source = input.Source;
            var assembly = new VgAssemblySource { Source = source };
            Vector4[] uv0 = source.Uvs[0];
            if (uv0 == null || input.Leaves.Length == 0) return assembly;

            var partOfFootprint = new Dictionary<(int, int, int, int, int, int, int), int>();
            int triangleCount = source.Indices.Length / 3;
            for (int triangle = 0; triangle < triangleCount; triangle++)
            {
                int slot = source.TriangleMaterials != null ? source.TriangleMaterials[triangle] : 0;
                LeafMaterial leaf = slot < input.Leaves.Length ? input.Leaves[slot] : null;
                if (leaf == null) continue;
                // A background build (VgMeshCache) stops here when a script reload cancels it.
                if ((triangle & 255) == 0) ClusterDagBuilder.Cancellation.ThrowIfCancellationRequested();

                Vector2 raw0 = uv0[source.Indices[triangle * 3]];
                Vector2 raw1 = uv0[source.Indices[triangle * 3 + 1]];
                Vector2 raw2 = uv0[source.Indices[triangle * 3 + 2]];
                var key = (slot, Quantize(raw0.x), Quantize(raw0.y), Quantize(raw1.x), Quantize(raw1.y), Quantize(raw2.x),
                    Quantize(raw2.y));
                if (!partOfFootprint.TryGetValue(key, out int part))
                {
                    part = assembly.Parts.Count;
                    assembly.Parts.Add(BuildPart(leaf, slot, raw0, raw1, raw2, tolerance, minimumArea));
                    partOfFootprint[key] = part;
                }
                assembly.Cards.Add(new VgAssemblyCard { Triangle = triangle, Part = part });
            }
            return assembly;
        }

        internal sealed class LeafMaterial
        {
            public VgLeafMask Mask;
            public float Cutoff;
            public Vector4 Scale;
        }

        // The leaf data of the material of a slot, or null when the slot draws no alpha-masked leaf cards.
        private static LeafMaterial LeafOf(Material material, Dictionary<Texture, VgLeafMask> masks)
        {
            LeafMaterial leaf = null;
            if (material != null && VgMaterials.IsMasked(material) &&
                VgView.TryGetBrickAlpha(material, out Texture texture, out Vector4 scale, out float cutoff))
            {
                if (!masks.TryGetValue(texture, out VgLeafMask mask))
                {
                    mask = VgLeafMask.FromTexture(texture);
                    masks[texture] = mask;
                }
                leaf = new LeafMaterial { Mask = mask, Cutoff = cutoff >= 0f ? cutoff : 0.5f, Scale = scale };
            }
            return leaf;
        }

        // The part of one footprint: the traced outlines, triangulated, as corner weights and UV0. An empty part (no
        // texel passes the cutoff) places nothing.
        private static VgAssemblyPart BuildPart(LeafMaterial leaf, int slot, Vector2 raw0, Vector2 raw1, Vector2 raw2,
            float tolerance, float minimumArea)
        {
            var scale = new Vector2(leaf.Scale.x, leaf.Scale.y);
            var offset = new Vector2(leaf.Scale.z, leaf.Scale.w);
            Vector2 uv0 = raw0 * scale + offset;
            Vector2 uv1 = raw1 * scale + offset;
            Vector2 uv2 = raw2 * scale + offset;
            float texels = tolerance * Mathf.Max(leaf.Mask.Width, leaf.Mask.Height);
            List<VgLeafPolygon> polygons = VgLeafOutline.Trace(leaf.Mask, leaf.Cutoff, uv0, uv1, uv2, texels, minimumArea);
            var points = new List<Vector2>();
            var indices = new List<int>();
            foreach (VgLeafPolygon polygon in polygons)
            {
                VgPolygonTriangulator.Triangulate(polygon.Outer, polygon.Holes, points, indices);
            }
            var part = new VgAssemblyPart
            {
                Weights = new Vector2[points.Count],
                Uv0 = new Vector2[points.Count],
                Indices = indices.ToArray(),
                MaterialSlot = slot
            };
            for (int index = 0; index < points.Count; index++)
            {
                Vector2 weights = Weights(points[index], uv0, uv1, uv2);
                part.Weights[index] = weights;
                part.Uv0[index] = raw0 + (raw1 - raw0) * weights.x + (raw2 - raw0) * weights.y;
            }
            // Weights keep the winding of the UV triangle: a clockwise UV triangle turns the part over, so the indices
            // follow the card's own winding.
            if (Cross(uv1 - uv0, uv2 - uv0) < 0f)
            {
                for (int index = 0; index < part.Indices.Length; index += 3)
                {
                    (part.Indices[index + 1], part.Indices[index + 2]) = (part.Indices[index + 2], part.Indices[index + 1]);
                }
            }
            return part;
        }

        // The weights of corners 1 and 2 of a point in a UV triangle, clamped into the triangle (outline points can be
        // a fraction of a texel outside). A point on an edge or a corner (VgLeafOutline moves the outline there) gets
        // exact weights, so the two cards of a shared edge place its vertices at the same position.
        private static Vector2 Weights(Vector2 point, Vector2 uv0, Vector2 uv1, Vector2 uv2)
        {
            Vector2 edge1 = uv1 - uv0;
            Vector2 edge2 = uv2 - uv0;
            float determinant = Cross(edge1, edge2);
            Vector2 offset = point - uv0;
            float w1 = Cross(offset, edge2) / determinant;
            float w2 = Cross(edge1, offset) / determinant;
            w1 = w1 < EdgeWeight ? 0f : w1;
            w2 = w2 < EdgeWeight ? 0f : w2;
            if (w1 + w2 > 1f - EdgeWeight)
            {
                float sum = w1 + w2;
                w1 /= sum;
                w2 = 1f - w1;
            }
            return new Vector2(w1, w2);
        }

        private static float Cross(Vector2 a, Vector2 b)
        {
            return a.x * b.y - a.y * b.x;
        }

        private static int Quantize(float value)
        {
            return Mathf.RoundToInt(value * 65536f);
        }
    }
}
