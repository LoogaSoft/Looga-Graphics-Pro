using LoogaSoft.Instancing;
using NUnit.Framework;
using UnityEngine;
using UnityEngine.Rendering;
using Object = UnityEngine.Object;

namespace LoogaSoft.VirtualGeometry.Tests
{
    // Coarse shadow levels (Unreal IsDetailGeometry): a shadow view with a coarse caster threshold skips the instances and
    // the ranges whose footprint (twice the bounds radius in texels) is under it, and keeps the larger ones. Camera views
    // and shadow views without the threshold keep every caster.
    public sealed class VgCoarseCasterTests
    {
        private const int PerKind = 4;
        private const float SmallScale = 0.1f;
        private const float LargeScale = 10f;

        [Test]
        public void CoarseShadowViewsSkipSubTexelCasters()
        {
            VgMeshData mesh = VgSceneTests.MakeMesh(3, 1f);
            var material = new Material(Shader.Find(VgSceneTests.TestShaderName));
            var cameraObject = new GameObject("VgCoarseCasterTests camera") { hideFlags = HideFlags.HideAndDontSave };
            VgRangeTests.StoreOwner small = null;
            VgRangeTests.StoreOwner large = null;
            try
            {
                using var scene = new VgScene { ChangeSink = null, MeshUploadBytesPerFrame = int.MaxValue };
                using var renderer = new VgCameraRenderer(scene);
                if (!renderer.IsSupported) Assert.Ignore("virtual geometry is not supported on this device");

                Matrix4x4[] smallTransforms = Transforms(SmallScale, 0f);
                Matrix4x4[] largeTransforms = Transforms(LargeScale, 40f);
                for (int index = 0; index < PerKind; index++)
                {
                    scene.Add(Instance(mesh, material, smallTransforms[index]));
                    scene.Add(Instance(mesh, material, largeTransforms[index]));
                }
                small = VgRangeTests.AllocateStore(Transforms(SmallScale, 100f));
                large = VgRangeTests.AllocateStore(Transforms(LargeScale, 140f));
                scene.AddRange(Range(mesh, material, small, Transforms(SmallScale, 100f), SmallScale));
                scene.AddRange(Range(mesh, material, large, Transforms(LargeScale, 140f), LargeScale));
                scene.Flush();

                // One texel per mesh diameter at scale 1: the small casters cover 0.1 texel, the large ones 10 texels.
                float pixelsPerUnit = 1f / (2f * mesh.Bounds.extents.magnitude);
                Camera camera = cameraObject.AddComponent<Camera>();
                camera.enabled = false;
                VgCapacity settings = renderer.ShadowCapacity;
                var capacity = new VgCapacity("coarse caster test", settings.Initial, settings.Maximum, settings.Minimum,
                    VgView.PassLists + 1);
                using var frame = new VgFrameBuffers(VgView.PassLists);
                using var view = new VgView(frame, capacity, Resources.Load<ComputeShader>("LoogaVgCull"), null, null);

                const int all = 4 * PerKind;
                Assert.That(Visible(scene, view, capacity, camera, pixelsPerUnit, true, 0f), Is.EqualTo(all),
                    "a shadow view without the threshold keeps every caster");
                Assert.That(Visible(scene, view, capacity, camera, pixelsPerUnit, true, 1f), Is.EqualTo(2 * PerKind),
                    "a coarse shadow view keeps only the large instances and range slots");
                Assert.That(Visible(scene, view, capacity, camera, pixelsPerUnit, false, 1f), Is.EqualTo(all),
                    "a camera view ignores the threshold");
            }
            finally
            {
                if (small != null) InstanceStore.Free(small);
                if (large != null) InstanceStore.Free(large);
                Object.DestroyImmediate(material);
                Object.DestroyImmediate(cameraObject);
            }
        }

        [Test]
        public void CoarseLevelsTakeTheCoarseThresholds()
        {
            bool allow = VgCameraRenderer.AllowCoarseCasterCulling;
            try
            {
                VgCameraRenderer.AllowCoarseCasterCulling = true;
                Assert.That(VgShadowCaster.GetCoarseCasterPixels(true, VgWindCasters.All, 1f, 4f), Is.EqualTo(1f),
                    "a coarse level fill takes the static threshold");
                Assert.That(VgShadowCaster.GetCoarseCasterPixels(true, VgWindCasters.Without, 1f, 4f), Is.EqualTo(1f),
                    "a coarse fill without the moving casters takes the static threshold");
                Assert.That(VgShadowCaster.GetCoarseCasterPixels(true, VgWindCasters.Only, 1f, 4f), Is.EqualTo(4f),
                    "the dynamic wind view of a coarse level takes the dynamic threshold");
                Assert.That(VgShadowCaster.GetCoarseCasterPixels(false, VgWindCasters.All, 1f, 4f), Is.Zero,
                    "a finer level follows the screen and keeps every caster");
                Assert.That(VgShadowCaster.GetCoarseCasterPixels(false, VgWindCasters.Only, 1f, 4f), Is.Zero,
                    "the dynamic view of a finer level keeps every caster");
                VgCameraRenderer.AllowCoarseCasterCulling = false;
                Assert.That(VgShadowCaster.GetCoarseCasterPixels(true, VgWindCasters.All, 1f, 4f), Is.Zero,
                    "the switch turns the culling off");
            }
            finally
            {
                VgCameraRenderer.AllowCoarseCasterCulling = allow;
            }
        }

        // The visible instances (instances and range slots) of an orthographic shadow view over the whole scene.
        private static int Visible(VgScene scene, VgView view, VgCapacity capacity, Camera camera, float pixelsPerUnit,
            bool shadowView, float coarsePixels)
        {
            var parameters = new VgViewParameters
            {
                Camera = camera,
                LodPosition = Vector3.zero,
                PixelsPerUnit = pixelsPerUnit,
                Orthographic = true,
                ErrorPixels = 1f,
                CullingMatrix = Matrix4x4.identity,
                CameraViewProjection = Matrix4x4.identity,
                RasterViewProjection = Matrix4x4.identity,
                Width = 1,
                Height = 1,
                Occlusion = false,
                ListCapacities = capacity,
                ListCapacity = capacity.List,
                DeferredCapacity = 1,
                BrickCapacity = capacity.Bricks,
                PartInstanceCapacity = capacity.PartInstances,
                // One plane that every caster is in front of.
                Planes = new[] { new Plane(Vector3.up, 1000f) },
                PlaneOffset = 0,
                PlaneCount = 1,
                ShadowView = shadowView,
                WindCasters = VgWindCasters.All,
                CoarseCasterPixels = coarsePixels
            };
            using var cmd = new CommandBuffer { name = "VgCoarseCasterTests" };
            view.RecordMain(cmd, scene, parameters);
            Graphics.ExecuteCommandBuffer(cmd);
            var words = new uint[view.Statistics.count];
            view.Statistics.GetData(words);
            return (int)words[0];
        }

        private static VgInstance Instance(VgMeshData mesh, Material material, Matrix4x4 transform)
        {
            return new VgInstance
            {
                Mesh = mesh, LocalToWorld = transform, Materials = new[] { material }, CastShadows = true
            };
        }

        private static VgRange Range(VgMeshData mesh, Material material, VgRangeTests.StoreOwner owner,
            Matrix4x4[] transforms, float scale)
        {
            var bounds = new Bounds(transforms[0].GetPosition(), Vector3.zero);
            foreach (Matrix4x4 transform in transforms)
            {
                bounds.Encapsulate(transform.GetPosition());
            }
            bounds.Expand(2f * mesh.Bounds.extents.magnitude * scale);
            return new VgRange
            {
                Mesh = mesh,
                Materials = new[] { material },
                CastShadows = true,
                Store = VgRangeTests.StorePlace(owner, transforms.Length),
                Count = transforms.Length,
                WorldBounds = bounds,
                MaximumScale = scale
            };
        }

        private static Matrix4x4[] Transforms(float scale, float x)
        {
            var transforms = new Matrix4x4[PerKind];
            for (int index = 0; index < PerKind; index++)
            {
                transforms[index] = Matrix4x4.TRS(new Vector3(x + index * 25f, 0f, 0f), Quaternion.identity,
                    Vector3.one * scale);
            }
            return transforms;
        }
    }
}
