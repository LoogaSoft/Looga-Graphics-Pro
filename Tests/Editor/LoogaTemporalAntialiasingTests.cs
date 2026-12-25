using LoogaSoft.PostProcessing;
using NUnit.Framework;
using UnityEngine;
using UnityEngine.Experimental.Rendering;
using UnityEngine.Rendering;
using UnityEngine.Rendering.Universal;

namespace LoogaSoft.Lighting.Tests
{
    // The Looga temporal antialiasing: it must give the camera its TAA settings back after each render, a still picture must
    // converge to the mean of its jittered frames, and a change of the light must leave the history quickly.
    public sealed class LoogaTemporalAntialiasingTests
    {
        private const int Size = 32;

        [Test]
        public void TheCameraGetsItsSettingsBack()
        {
            if (GraphicsSettings.currentRenderPipeline is not UniversalRenderPipelineAsset) Assert.Ignore("URP is not active.");

            bool? enabled = LoogaTemporalAntialiasing.Override;
            var target = new GameObject("Temporal Antialiasing Test", typeof(Camera), typeof(UniversalAdditionalCameraData));
            try
            {
                var camera = target.GetComponent<Camera>();
                camera.enabled = false;
                var data = target.GetComponent<UniversalAdditionalCameraData>();
                data.renderPostProcessing = true;
                data.antialiasing = AntialiasingMode.TemporalAntiAliasing;
                data.taaSettings.quality = TemporalAAQuality.High;
                data.taaSettings.baseBlendFactor = 0.9f;
                data.taaSettings.contrastAdaptiveSharpening = 0.4f;

                LoogaTemporalAntialiasing.Override = true;
                LoogaTemporalAntialiasing.BeginCamera(default, camera);
                Assert.That(data.taaSettings.baseBlendFactor, Is.EqualTo(0f), "URP lets the picture through during the render");
                LoogaTemporalAntialiasing.EndCamera(default, camera);
                Assert.That(data.taaSettings.quality, Is.EqualTo(TemporalAAQuality.High));
                Assert.That(data.taaSettings.baseBlendFactor, Is.EqualTo(0.9f).Within(1e-5f));
                Assert.That(data.taaSettings.contrastAdaptiveSharpening, Is.EqualTo(0.4f).Within(1e-5f));

                LoogaTemporalAntialiasing.Override = false;
                LoogaTemporalAntialiasing.BeginCamera(default, camera);
                Assert.That(data.taaSettings.baseBlendFactor, Is.EqualTo(0.9f).Within(1e-5f), "off: nothing changes");
            }
            finally
            {
                LoogaTemporalAntialiasing.Restore();
                LoogaTemporalAntialiasing.Override = enabled;
                Object.DestroyImmediate(target);
            }
        }

        [Test]
        public void ANoisyStillPictureConvergesAndALightChangeClears()
        {
            var compute = Resources.Load<ComputeShader>("LoogaTemporalAntialiasing");
            Assert.That(compute, Is.Not.Null);
            if (!SystemInfo.supportsComputeShaders || !compute.IsSupported(0)) Assert.Ignore("No compute shaders.");

            var source = new Texture2D(Size, Size, TextureFormat.RGBAFloat, false, true);
            var black = new Texture2D(Size, Size, TextureFormat.RGBAFloat, false, true);
            black.SetPixels(new Color[Size * Size]);
            black.Apply(false, false);
            var colors = new RenderTexture[2];
            var changes = new RenderTexture[2];
            RenderTexture output = Target(RenderTextureFormat.ARGBFloat);
            // No pixel has the material of a neighbor.
            var noSharing = new RenderTexture(1, 1, 0, GraphicsFormat.R16_UInt);
            noSharing.Create();
            for (int index = 0; index < 2; index++)
            {
                colors[index] = Target(RenderTextureFormat.ARGBHalf);
                changes[index] = Target(RenderTextureFormat.RGHalf);
            }
            var exposure = new GraphicsBuffer(GraphicsBuffer.Target.Structured, 1, 16);
            exposure.SetData(new[] { Vector4.one });
            var random = new System.Random(7);
            try
            {
                compute.SetVector("_Size", new Vector4(Size, Size, 1f / Size, 1f / Size));
                compute.SetVector("_Clip", LoogaTemporalAntialiasing.Clip);
                compute.SetFloat("_Cubic", LoogaTemporalAntialiasing.HistorySharpness);
                compute.SetFloat("_MovingClip", LoogaTemporalAntialiasing.MovingClip);
                compute.SetVector("_Trend", LoogaTemporalAntialiasing.Trend);
                compute.SetFloat("_SharedWeight", 1f);
                compute.SetTexture(0, "_Shared", noSharing);

                // Each frame a pixel is a leaf (0.4) or a gap (0.05) with the same chance, as leaves below one pixel.
                float Frame(int frame, float light)
                {
                    var pixels = new Color[Size * Size];
                    for (int index = 0; index < pixels.Length; index++)
                    {
                        float value = (random.NextDouble() < 0.5 ? 0.05f : 0.4f) * light;
                        pixels[index] = new Color(value, value, value, 1f);
                    }
                    source.SetPixels(pixels);
                    source.Apply(false, false);
                    compute.SetVector("_Frames", new Vector4(LoogaTemporalAntialiasing.StillFrames, LoogaTemporalAntialiasing.MovingFrames,
                        LoogaTemporalAntialiasing.ChangedFrames, frame > 0 ? 1f : 0f));
                    compute.SetTexture(0, "_Source", source);
                    compute.SetTexture(0, "_Depth", black);
                    compute.SetTexture(0, "_MotionVectors", black);
                    compute.SetTexture(0, "_History", colors[1 - frame % 2]);
                    compute.SetTexture(0, "_NewHistory", colors[frame % 2]);
                    compute.SetTexture(0, "_Change", changes[1 - frame % 2]);
                    compute.SetTexture(0, "_NewChange", changes[frame % 2]);
                    compute.SetTexture(0, "_Output", output);
                    compute.SetBuffer(0, "_Exposure", exposure);
                    compute.Dispatch(0, Size / 8, Size / 8, 1);
                    return Mean(output);
                }

                float mean = 0f;
                for (int frame = 0; frame < 80; frame++) mean = Frame(frame, 1f);
                // The mean in the tonemapped space lies a little below the plain mean of 0.225.
                Assert.That(mean, Is.InRange(0.18f, 0.23f), "the mean of the frames");
                Assert.That(Deviation(output), Is.LessThan(0.06f), "the noise of 0.175 in each frame is nearly gone");

                for (int frame = 80; frame < 92; frame++) mean = Frame(frame, 3f);
                // The mean in the tonemapped space goes from 0.167 to 0.338. A fixed share of 5 % for each frame would reach 46 % of the way.
                float tonemapped = mean / (1f + mean);
                Assert.That((tonemapped - 0.167f) / (0.338f - 0.167f), Is.GreaterThan(0.75f),
                    "twelve frames after the light grows by three, three quarters of the old light are gone");
            }
            finally
            {
                exposure.Dispose();
                foreach (RenderTexture texture in new[] { colors[0], colors[1], changes[0], changes[1], output, noSharing }) texture.Release();
                Object.DestroyImmediate(source);
                Object.DestroyImmediate(black);
            }
        }

        private static RenderTexture Target(RenderTextureFormat format)
        {
            var texture = new RenderTexture(Size, Size, 0, format, RenderTextureReadWrite.Linear) { enableRandomWrite = true };
            texture.Create();
            return texture;
        }

        private static Color[] Read(RenderTexture texture)
        {
            RenderTexture before = RenderTexture.active;
            RenderTexture.active = texture;
            var copy = new Texture2D(Size, Size, TextureFormat.RGBAFloat, false, true);
            copy.ReadPixels(new Rect(0, 0, Size, Size), 0, 0);
            RenderTexture.active = before;
            Color[] pixels = copy.GetPixels();
            Object.DestroyImmediate(copy);
            return pixels;
        }

        private static float Mean(RenderTexture texture)
        {
            float sum = 0f;
            foreach (Color pixel in Read(texture)) sum += pixel.g;
            return sum / (Size * Size);
        }

        private static float Deviation(RenderTexture texture)
        {
            float mean = Mean(texture);
            float sum = 0f;
            foreach (Color pixel in Read(texture)) sum += (pixel.g - mean) * (pixel.g - mean);
            return Mathf.Sqrt(sum / (Size * Size));
        }
    }
}
