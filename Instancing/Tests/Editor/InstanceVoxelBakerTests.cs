using System;
using System.Collections.Generic;
using System.Linq;
using LoogaSoft.Instancing.Editor;
using NUnit.Framework;
using UnityEngine;
using Object = UnityEngine.Object;

namespace LoogaSoft.Instancing.Tests
{
    public sealed class InstanceVoxelBakerTests
    {
        // A 4 x 4 m leaf card (x -2..2, y 2..6) and a 0.5 x 2 x 0.5 m bark box under it.
        private const float CardSize = 4f;

        private readonly List<Object> _owned = new();

        [TearDown]
        public void TearDown()
        {
            foreach (Object item in _owned)
            {
                if (item != null) Object.DestroyImmediate(item);
            }
            _owned.Clear();
        }

        [Test]
        public void BakeIsDeterministic()
        {
            GameObject tree = CreateTree(true, 1f, true);
            InstanceVoxelAsset first = Bake(tree, InstanceVoxelBakeSettings.Default);
            InstanceVoxelAsset second = Bake(tree, InstanceVoxelBakeSettings.Default);

            Assert.That(second.FilledVoxels, Is.EqualTo(first.FilledVoxels));
            Assert.That(second.MaxExtinction, Is.EqualTo(first.MaxExtinction));
            foreach ((Texture3D a, Texture3D b) in Textures(first).Zip(Textures(second), (a, b) => (a, b)))
            {
                for (int level = 0; level < a.mipmapCount; level++)
                {
                    Assert.That(b.GetPixelData<byte>(level).ToArray(), Is.EqualTo(a.GetPixelData<byte>(level).ToArray()),
                        a.name + " level " + level);
                }
            }
        }

        [Test]
        public void GridHoldsTheSourceBoundsInWholeBlocks()
        {
            GameObject tree = CreateTree(true, 1f, true);
            InstanceVoxelBakeSettings settings = InstanceVoxelBakeSettings.Default;
            InstanceVoxelAsset asset = Bake(tree, settings);
            var bounds = new Bounds(new Vector3(0f, 3f, 0f), new Vector3(CardSize, 6f, 0.5f));

            Assert.That(asset.TryValidate(out string reason), Is.True, reason);
            Assert.That(asset.VoxelSize, Is.EqualTo(6f / settings.Cells).Within(1e-4f));
            Vector3 gridMax = asset.GridMin + asset.GridSize;
            for (int axis = 0; axis < 3; axis++)
            {
                Assert.That(asset.GridMin[axis], Is.LessThanOrEqualTo(bounds.min[axis] + 1e-4f), "min " + axis);
                Assert.That(gridMax[axis], Is.GreaterThanOrEqualTo(bounds.max[axis] - 1e-4f), "max " + axis);
            }
            int levelStep = 1 << (settings.Levels - 1);
            Assert.That(asset.Dimensions.x % (4 * levelStep), Is.Zero);
            Assert.That(asset.Dimensions.y % (4 * levelStep), Is.Zero);
            Assert.That(asset.Dimensions.z % levelStep, Is.Zero);
            Assert.That(asset.Levels, Is.EqualTo(settings.Levels));
        }

        [Test]
        public void AlphaTestDropsTheTransparentHalf()
        {
            // The left half of the leaf texture (x < 0 on the card) is transparent.
            GameObject tree = CreateTree(false, 1f, false);
            InstanceVoxelBakeSettings settings = InstanceVoxelBakeSettings.Default;
            settings.Compress = false;
            InstanceVoxelAsset asset = Bake(tree, settings);

            Assert.That(asset.LeafArea, Is.EqualTo(CardSize * CardSize * 0.5f).Within(0.5f));
            Assert.That(asset.BarkArea, Is.Zero);
            byte[] density = asset.Density.GetPixelData<byte>(0).ToArray();
            Vector3Int size = asset.Dimensions;
            float left = 0f, right = 0f;
            for (int z = 0; z < size.z; z++)
            for (int y = 0; y < size.y; y++)
            for (int x = 0; x < size.x; x++)
            {
                float centre = asset.GridMin.x + (x + 0.5f) * asset.VoxelSize;
                float value = density[(z * size.y + y) * size.x + x];
                if (centre < -asset.VoxelSize) left += value;
                else if (centre > asset.VoxelSize) right += value;
            }
            Assert.That(left, Is.Zero);
            Assert.That(right, Is.GreaterThan(0f));
        }

        [Test]
        public void SourcesWithoutSurfaceAreRejected()
        {
            var empty = new GameObject("Voxel test empty");
            _owned.Add(empty);
            Assert.Throws<ArgumentException>(() => InstanceVoxelBaker.BakeInMemory(empty, InstanceVoxelBakeSettings.Default));

            GameObject transparent = CreateTree(false, 0f, false);
            Assert.Throws<InvalidOperationException>(() => InstanceVoxelBaker.BakeInMemory(transparent, InstanceVoxelBakeSettings.Default));
        }

        [Test]
        public void LevelsKeepTheExtinctionSum()
        {
            GameObject tree = CreateTree(true, 1f, true);
            InstanceVoxelBakeSettings settings = InstanceVoxelBakeSettings.Default;
            settings.Compress = false;
            InstanceVoxelAsset asset = Bake(tree, settings);

            // Sum of extinction times voxel volume: the expected optical depth of the tree, the same at every level.
            var sums = new double[asset.Levels];
            for (int level = 0; level < asset.Levels; level++)
            {
                float volume = Mathf.Pow(asset.VoxelSize * (1 << level), 3f);
                foreach (byte value in asset.Density.GetPixelData<byte>(level))
                {
                    sums[level] += value / 255f * asset.MaxExtinction * volume;
                }
            }
            for (int level = 1; level < asset.Levels; level++)
            {
                Assert.That(sums[level], Is.EqualTo(sums[0]).Within(sums[0] * 0.1), "level " + level);
            }
        }

        [Test]
        public void CompressionKeepsTheValues()
        {
            GameObject tree = CreateTree(true, 1f, true);
            InstanceVoxelBakeSettings settings = InstanceVoxelBakeSettings.Default;
            InstanceVoxelAsset compressed = Bake(tree, settings);
            settings.Compress = false;
            InstanceVoxelAsset raw = Bake(tree, settings);

            Assert.That(compressed.GpuBytes * 4, Is.LessThan(raw.GpuBytes));
            foreach ((Texture3D a, Texture3D b) in Textures(compressed).Zip(Textures(raw), (a, b) => (a, b)))
            {
                Color[] decoded = a.GetPixels(0);
                Color[] reference = b.GetPixels(0);
                // R8 and BC4 decode the unused G and B channels differently: compare only R for the density.
                bool single = a == compressed.Density;
                double error = 0;
                for (int index = 0; index < decoded.Length; index++)
                {
                    error += Mathf.Abs(decoded[index].r - reference[index].r);
                    if (single) continue;

                    error += Mathf.Abs(decoded[index].g - reference[index].g) + Mathf.Abs(decoded[index].b - reference[index].b);
                }
                Assert.That(error / decoded.Length, Is.LessThan(0.03), a.name);
            }
        }

        [Test]
        public void SelfShadowDarkensTheLowerLeaves()
        {
            // Five horizontal 4 x 4 m leaf cards, 1 m apart: the sky reaches the top card directly.
            GameObject tree = CreateTree(true, 1f, false);
            Transform card = tree.transform.GetChild(0);
            card.localRotation = Quaternion.Euler(90f, 0f, 0f);
            card.localPosition = new Vector3(0f, -2f, 4f);
            for (int layer = 1; layer < 5; layer++)
            {
                Object.Instantiate(card.gameObject, card.position + Vector3.up * layer, card.rotation, tree.transform);
            }
            InstanceVoxelBakeSettings settings = InstanceVoxelBakeSettings.Default;
            settings.Compress = false;

            (float top, float bottom) shadowed = LayerOcclusion(Bake(tree, settings));
            settings.SelfShadow = false;
            (float top, float bottom) plain = LayerOcclusion(Bake(tree, settings));

            Assert.That(shadowed.bottom, Is.LessThan(shadowed.top * 0.8f));
            Assert.That(plain.bottom, Is.EqualTo(plain.top).Within(0.05f));
        }

        [Test]
        public void LeafAxisKeepsTheCardPlane()
        {
            // A vertical card through the crown centre has no outward side. Where a second card at a right angle
            // crosses it, the voxels hold two axes, so the agreement drops.
            GameObject tree = CreateTree(true, 1f, false);
            InstanceVoxelBakeSettings settings = InstanceVoxelBakeSettings.Default;
            settings.Compress = false;
            (float axis, float length, float shortest) single = MeanAxis(Bake(tree, settings));
            Transform card = tree.transform.GetChild(0);
            Object.Instantiate(card.gameObject, card.position, Quaternion.Euler(0f, 90f, 0f), tree.transform);
            (float axis, float length, float shortest) crossed = MeanAxis(Bake(tree, settings));

            Assert.That(single.axis, Is.GreaterThan(0.9f), "The axis follows the card normal (Z).");
            Assert.That(single.length, Is.GreaterThan(0.9f));
            Assert.That(single.shortest, Is.GreaterThan(0.85f));
            Assert.That(crossed.shortest, Is.LessThan(0.8f), "The voxels on the crossing line.");
        }

        // Over the filled level 0 voxels: the mean of |axis.z| / length, the mean and the shortest stored length.
        private static (float, float, float) MeanAxis(InstanceVoxelAsset asset)
        {
            Color[] normals = asset.Normal.GetPixels(0);
            byte[] density = asset.Density.GetPixelData<byte>(0).ToArray();
            float axis = 0f, length = 0f, shortest = float.MaxValue;
            int count = 0;
            for (int index = 0; index < density.Length; index++)
            {
                if (density[index] == 0) continue;

                var value = new Vector3(normals[index].r * 2f - 1f, normals[index].g * 2f - 1f, normals[index].b * 2f - 1f);
                axis += Mathf.Abs(value.z) / Mathf.Max(value.magnitude, 1e-4f);
                length += value.magnitude;
                shortest = Mathf.Min(shortest, value.magnitude);
                count++;
            }
            return (axis / count, length / count, shortest);
        }

        // The mean occlusion of the filled voxels in the highest and the lowest filled voxel layer (level 0).
        private static (float, float) LayerOcclusion(InstanceVoxelAsset asset)
        {
            Color[] surface = asset.Surface.GetPixels(0);
            byte[] density = asset.Density.GetPixelData<byte>(0).ToArray();
            Vector3Int size = asset.Dimensions;
            var sums = new Dictionary<int, (float Sum, int Count)>();
            for (int z = 0; z < size.z; z++)
            for (int y = 0; y < size.y; y++)
            for (int x = 0; x < size.x; x++)
            {
                int index = (z * size.y + y) * size.x + x;
                if (density[index] == 0) continue;

                sums.TryGetValue(y, out var value);
                sums[y] = (value.Sum + surface[index].r, value.Count + 1);
            }
            var top = sums[sums.Keys.Max()];
            var bottom = sums[sums.Keys.Min()];
            return (top.Sum / top.Count, bottom.Sum / bottom.Count);
        }

        private InstanceVoxelAsset Bake(GameObject tree, InstanceVoxelBakeSettings settings)
        {
            InstanceVoxelAsset asset = InstanceVoxelBaker.BakeInMemory(tree, settings);
            _owned.Add(asset);
            _owned.AddRange(Textures(asset));
            return asset;
        }

        private static IEnumerable<Texture3D> Textures(InstanceVoxelAsset asset)
        {
            return new[] { asset.Albedo, asset.Density, asset.Normal, asset.Surface };
        }

        // A tree of one leaf card and an optional bark box. The leaf texture is green; its left half is opaque only
        // when leftOpaque is true, and its right half has the given alpha.
        private GameObject CreateTree(bool leftOpaque, float rightAlpha, bool bark)
        {
            Shader foliage = Shader.Find("LoogaSoft/Foliage");
            Shader barkShader = Shader.Find("LoogaSoft/Bark");
            Assume.That(foliage != null && barkShader != null, "Looga foliage shaders are not loaded.");

            var root = new GameObject("Voxel test tree");
            _owned.Add(root);
            var texture = new Texture2D(64, 64, TextureFormat.RGBA32, false);
            var pixels = new Color32[64 * 64];
            for (int y = 0; y < 64; y++)
            for (int x = 0; x < 64; x++)
            {
                byte alpha = (byte)Mathf.RoundToInt((x < 32 ? (leftOpaque ? 1f : 0f) : rightAlpha) * 255f);
                pixels[y * 64 + x] = new Color32(60, 140, 40, alpha);
            }
            texture.SetPixels32(pixels);
            texture.Apply();
            _owned.Add(texture);
            var leaves = new Material(foliage);
            leaves.SetTexture("_BaseMap", texture);
            leaves.SetFloat("_AlphaClip", 1f);
            leaves.SetFloat("_Cutoff", 0.5f);
            _owned.Add(leaves);

            var card = new Mesh
            {
                vertices = new[]
                {
                    new Vector3(-2f, 2f, 0f), new Vector3(2f, 2f, 0f), new Vector3(2f, 6f, 0f), new Vector3(-2f, 6f, 0f)
                },
                uv = new[] { Vector2.zero, Vector2.right, Vector2.one, Vector2.up },
                triangles = new[] { 0, 2, 1, 0, 3, 2 }
            };
            card.RecalculateNormals();
            card.RecalculateBounds();
            _owned.Add(card);
            AddPart(root, "Leaves", card, leaves, Vector3.zero, Vector3.one);
            if (!bark) return root;

            Mesh cube = Resources.GetBuiltinResource<Mesh>("Cube.fbx");
            var barkMaterial = new Material(barkShader);
            barkMaterial.SetColor("_BaseColor", new Color(0.3f, 0.2f, 0.1f));
            _owned.Add(barkMaterial);
            AddPart(root, "Bark", cube, barkMaterial, new Vector3(0f, 1f, 0f), new Vector3(0.5f, 2f, 0.5f));
            return root;
        }

        private static void AddPart(GameObject root, string name, Mesh mesh, Material material, Vector3 position, Vector3 scale)
        {
            var part = new GameObject(name);
            part.transform.SetParent(root.transform, false);
            part.transform.localPosition = position;
            part.transform.localScale = scale;
            part.AddComponent<MeshFilter>().sharedMesh = mesh;
            part.AddComponent<MeshRenderer>().sharedMaterial = material;
        }
    }
}
