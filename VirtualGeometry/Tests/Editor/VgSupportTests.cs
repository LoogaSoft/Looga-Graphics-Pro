using LoogaSoft.VirtualGeometry.Editor;
using NUnit.Framework;
using UnityEngine;
using UnityEngine.Rendering;
using UnityEngine.Rendering.Universal;
using Object = UnityEngine.Object;

namespace LoogaSoft.VirtualGeometry.Tests
{
    /// <summary>The support report (VgSupport) and the build stripping decision (VgShaderStripping).</summary>
    public sealed class VgSupportTests
    {
        [Test]
        public void ReportNamesTheDeviceAndThePath()
        {
            using var scene = new VgScene { ChangeSink = null };
            using var renderer = new VgCameraRenderer(scene);
            VgSupportReport report = VgSupport.Get(renderer);
            Assert.That(report.GraphicsApi, Is.EqualTo(SystemInfo.graphicsDeviceType));
            Assert.That(report.ToString(), Does.Contain(report.GraphicsApi.ToString()));
            if (SystemInfo.graphicsDeviceType == GraphicsDeviceType.Direct3D12)
            {
                Assert.That(report.Draws, Is.True, "Direct3D 12 draws");
                Assert.That(report.RawStructuredBuffers && report.WaveOperations, Is.True);
                Assert.That(report.ActivePath, Is.EqualTo(renderer.SoftwareRasterSupported
                    ? "software and hardware raster" : "hardware raster only (slower for small clusters)"));
                renderer.ForceHardwareRaster = true;
                if (renderer.SoftwareRasterSupported)
                {
                    Assert.That(VgSupport.Get(renderer).ActivePath, Does.Contain("Force Hardware Raster"), "forced");
                }
            }
        }

        [Test]
        public void ForwardRendererTurnsVirtualGeometryOff()
        {
            using var scene = new VgScene { ChangeSink = null };
            using var renderer = new VgCameraRenderer(scene);
            var data = ScriptableObject.CreateInstance<UniversalRendererData>();
            try
            {
                data.renderingMode = RenderingMode.Forward;
                VgSupportReport report = VgSupport.Get(renderer, data);
                Assert.That(report.Draws, Is.False);
                Assert.That(report.ActivePath, Is.EqualTo("off"));
                Assert.That(report.Missing, Does.Contain("Deferred"));
                data.renderingMode = RenderingMode.Deferred;
                Assert.That(VgSupport.Get(renderer, data).Draws, Is.EqualTo(VgSupport.Get(renderer).Draws));
            }
            finally
            {
                Object.DestroyImmediate(data);
            }
        }

        [Test]
        public void StrippingTakesOnlyVirtualGeometryPasses()
        {
            Assert.That(VgShaderStripping.IsVirtualGeometryPass("Any/Lit", VgScene.ResolvePassName), Is.True);
            Assert.That(VgShaderStripping.IsVirtualGeometryPass("Any/Lit", VgScene.MaskedVisibilityPassName), Is.True);
            Assert.That(VgShaderStripping.IsVirtualGeometryPass("Any/Lit", VgScene.MaskedShadowPassName), Is.True);
            Assert.That(VgShaderStripping.IsVirtualGeometryPass("Hidden/Looga/Virtual Geometry", "VgVisibility"),
                Is.True);
            Assert.That(VgShaderStripping.IsVirtualGeometryPass("Any/Lit", "GBuffer"), Is.False);
            Assert.That(VgShaderStripping.IsVirtualGeometryPass("Any/Lit", "ShadowCaster"), Is.False);
        }
    }
}
