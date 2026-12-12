using NUnit.Framework;
using UnityEngine;
using Object = UnityEngine.Object;

namespace LoogaSoft.VirtualGeometry.Tests
{
    // The bone tables of the skeleton wind on virtual geometry (VgWind.Build): the bones of a mesh are the skeleton
    // elements of its vertices and their ancestors, in level order; each element maps to its bone and to its ancestor at
    // the cut levels 0 to 2.
    public sealed class VgWindTests
    {
        // Elements: 0 root (level 0); 1 and 2 children of 0 (level 1); 3 child of 1 and 5 child of 2 (level 2); 4 child of
        // 3 (level 3); 6 child of 0 (level 1), used by no vertex. The vertices use elements 3, 4 and 5 only.
        private static readonly int[] Parents = { 0, 0, 0, 1, 3, 2, 0 };
        private static readonly int[] Levels = { 0, 1, 1, 2, 3, 2, 1 };

        [Test]
        public void BonesAreLevelOrderedWithAncestorsAtEachCut()
        {
            const int gridWidth = 8;
            const int elements = 7;
            Shader shader = Shader.Find("LoogaSoft/Foliage");
            if (shader == null) Assert.Ignore("The LoogaSoft/Foliage shader is not in the project.");

            var texture = new Texture2D(gridWidth, 3, TextureFormat.RGBAFloat, false, true);
            var material = new Material(shader);
            try
            {
                var pixels = new Color[gridWidth * 3];
                for (int element = 0; element < elements; element++)
                {
                    // Pivots up the trunk, axes along x, lengths 1 + level.
                    pixels[element] = new Color(0f, element * 0.5f, 0f, Parents[element]);
                    pixels[gridWidth + element] = new Color(1f, 0f, 0f, 1f + Levels[element]);
                    pixels[2 * gridWidth + element] = new Color(Levels[element], element * 0.1f, 0f, 0f);
                }
                texture.SetPixels(pixels);
                texture.Apply(false, false);
                material.EnableKeyword(VgMaterials.WindSkeletonKeyword);
                material.SetTexture("_WindSkeleton", texture);
                material.SetVector("_WindSkeletonGrid", new Vector4(gridWidth, 1f, elements, 2f));
                Assert.That(VgMaterials.HasWindSkeleton(material), "wind material");

                VgMeshSource source = VgMeshTests.MakeRockSource(4, 1f);
                int[] used = { 3, 4, 5 };
                for (int vertex = 0; vertex < source.Positions.Length; vertex++)
                {
                    int element = used[vertex % used.Length];
                    source.Uvs[1][vertex] = new Vector4((element + 0.5f) / gridWidth, 0.5f, 0f, 0f);
                }
                VgMeshData data = VgMeshBuilder.Build(source, VgMeshRule.GetBuildSettings(false, new Vector2(gridWidth, 1f)));

                string issue = VgWind.Build(data, material, out VgWind.WindMesh mesh);
                Assert.That(issue, Is.Null);
                // Level order: element 0 | 1 2 | 3 5 | 4. Element 6 is no bone (no vertex, no descendant with one).
                int[] order = { 0, 1, 2, 3, 5, 4 };
                Assert.That(mesh.BoneCount, Is.EqualTo(order.Length), "bones");
                Assert.That(mesh.Prefix, Is.EqualTo(new[] { 1, 3, 5 }), "bones up to the cut levels 0, 1 and 2");
                for (int bone = 0; bone < order.Length; bone++)
                {
                    int element = order[bone];
                    Vector4 parentRow = mesh.Rest[bone * VgWind.RestRows + 1];
                    Vector4 infoRow = mesh.Rest[bone * VgWind.RestRows + 2];
                    int parentBone = System.Array.IndexOf(order, Parents[element]);
                    Assert.That((int)parentRow.w, Is.EqualTo(parentBone), $"bone {bone}: parent");
                    Assert.That(infoRow.x, Is.EqualTo(Levels[element]), $"bone {bone}: level");
                    Assert.That(infoRow.z, Is.EqualTo(element == 0 ? 1f : 0f), $"bone {bone}: root");
                }
                for (int element = 0; element < gridWidth; element++)
                {
                    uint x = mesh.Map[element * 2];
                    uint y = mesh.Map[element * 2 + 1];
                    int self = System.Array.IndexOf(order, element);
                    if (self < 0)
                    {
                        Assert.That(x & 0xFFFF, Is.EqualTo(VgWind.NoBone), $"element {element}: no bone");
                        continue;
                    }
                    Assert.That(x & 0xFFFF, Is.EqualTo(self), $"element {element}: bone");
                    Assert.That(x >> 16, Is.EqualTo(System.Array.IndexOf(order, Ancestor(element, 2))), $"element {element}: cut 2");
                    Assert.That(y & 0xFFFF, Is.EqualTo(System.Array.IndexOf(order, Ancestor(element, 1))), $"element {element}: cut 1");
                    Assert.That(y >> 16, Is.EqualTo(0u), $"element {element}: cut 0");
                }
                // Every level carries vertices (the bone of a vertex and its ancestors): each reach is above 0.
                for (int level = 0; level < 4; level++) Assert.That(mesh.Reach[level], Is.GreaterThan(0f), $"reach of level {level}");
            }
            finally
            {
                Object.DestroyImmediate(material);
                Object.DestroyImmediate(texture);
            }
        }

        [Test]
        public void MeshWithoutWindSettingsKeepsTheRestPose()
        {
            Shader shader = Shader.Find("LoogaSoft/Foliage");
            if (shader == null) Assert.Ignore("The LoogaSoft/Foliage shader is not in the project.");

            var texture = new Texture2D(8, 3, TextureFormat.RGBAFloat, false, true);
            var material = new Material(shader);
            try
            {
                material.EnableKeyword(VgMaterials.WindSkeletonKeyword);
                material.SetTexture("_WindSkeleton", texture);
                material.SetVector("_WindSkeletonGrid", new Vector4(8f, 1f, 7f, 2f));
                VgMeshSource source = VgMeshTests.MakeRockSource(2, 1f);
                for (int vertex = 0; vertex < source.Positions.Length; vertex++) source.Uvs[1][vertex] = new Vector4(0.3f, 0.5f, 0f, 0f);
                // Default settings: UV1 is half precision, so its elements are not exact.
                VgMeshData data = VgMeshBuilder.Build(source, VgMeshSettings.Default);
                Assert.That(VgWind.Build(data, material, out _), Does.Contain("wind settings"));
            }
            finally
            {
                Object.DestroyImmediate(material);
                Object.DestroyImmediate(texture);
            }
        }

        // The shadow dynamic set (VgWind.UpdateDynamic) tests only the instances near the camera (a grid of the wind
        // instances): the instance within ShadowDistance joins it, a far one does not, and an instance that moves next to
        // the camera joins it at the next update.
        [Test]
        public void DynamicSetTakesTheInstancesNearTheCamera()
        {
            const int gridWidth = 8;
            Shader shader = Shader.Find("LoogaSoft/Foliage");
            if (shader == null) Assert.Ignore("The LoogaSoft/Foliage shader is not in the project.");

            var texture = new Texture2D(gridWidth, 3, TextureFormat.RGBAFloat, false, true);
            var material = new Material(shader);
            int fieldDirection = Shader.PropertyToID("_LoogaFieldDirection");
            Vector4 field = Shader.GetGlobalVector(fieldDirection);
            try
            {
                var pixels = new Color[gridWidth * 3];
                for (int element = 0; element < 7; element++)
                {
                    pixels[element] = new Color(0f, element * 0.5f, 0f, Parents[element]);
                    pixels[gridWidth + element] = new Color(1f, 0f, 0f, 1f + Levels[element]);
                    pixels[2 * gridWidth + element] = new Color(Levels[element], element * 0.1f, 0f, 0f);
                }
                texture.SetPixels(pixels);
                texture.Apply(false, false);
                material.EnableKeyword(VgMaterials.WindSkeletonKeyword);
                material.SetTexture("_WindSkeleton", texture);
                material.SetVector("_WindSkeletonGrid", new Vector4(gridWidth, 1f, 7f, 2f));
                material.SetVector("_WindSkeletonAngle", new Vector4(0.2f, 0.2f, 0.2f, 0.2f));
                VgMeshSource source = VgMeshTests.MakeRockSource(4, 1f);
                int[] used = { 3, 4, 5 };
                for (int vertex = 0; vertex < source.Positions.Length; vertex++)
                {
                    int element = used[vertex % used.Length];
                    source.Uvs[1][vertex] = new Vector4((element + 0.5f) / gridWidth, 0.5f, 0f, 0f);
                }
                VgMeshData data = VgMeshBuilder.Build(source, VgMeshRule.GetBuildSettings(false, new Vector2(gridWidth, 1f)));
                // Without a wind field the strength bound is 1.
                Shader.SetGlobalVector(fieldDirection, Vector4.zero);

                using var scene = new VgScene();
                int near = scene.Add(Instance(data, material, Vector3.zero));
                int far = scene.Add(Instance(data, material, new Vector3(500f, 0f, 0f)));
                int moved = scene.Add(Instance(data, material, new Vector3(1000f, 0f, 0f)));
                VgWind wind = scene.Wind;
                wind.ShadowDistance = 20f;
                var camera = new Vector3(0f, 0f, -5f);
                wind.UpdateDynamic(scene, camera, 2000f);
                Assert.That(wind.DynamicCount, Is.EqualTo(1), "the near instance only");
                Assert.That(Dynamic(scene, near), "near instance");
                Assert.That(Dynamic(scene, far), Is.False, "far instance");

                scene.SetTransform(moved, Matrix4x4.Translate(new Vector3(3f, 0f, 0f)));
                wind.UpdateDynamic(scene, camera, 2000f);
                Assert.That(wind.DynamicCount, Is.EqualTo(2), "the moved instance joins");
                Assert.That(Dynamic(scene, moved), "moved instance");
                Assert.That(Dynamic(scene, far), Is.False, "far instance");
            }
            finally
            {
                Shader.SetGlobalVector(fieldDirection, field);
                Object.DestroyImmediate(material);
                Object.DestroyImmediate(texture);
            }
        }

        private static VgInstance Instance(VgMeshData data, Material material, Vector3 position)
        {
            return new VgInstance
            {
                Mesh = data,
                LocalToWorld = Matrix4x4.Translate(position),
                Materials = new[] { material },
                CastShadows = true
            };
        }

        private static bool Dynamic(VgScene scene, int handle)
        {
            return (scene.GetRecord(handle)[26] & VgScene.WindDynamicFlag) != 0;
        }

        // The ancestor of an element at a cut level (the element itself at or above the cut).
        private static int Ancestor(int element, int cut)
        {
            while (Levels[element] > cut) element = Parents[element];
            return element;
        }
    }
}
