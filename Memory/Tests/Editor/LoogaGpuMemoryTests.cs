using NUnit.Framework;
using UnityEngine;
using UnityEngine.Rendering;

namespace LoogaSoft.NativeMemory.Tests
{
    public sealed class LoogaGpuMemoryTests
    {
        [Test]
        public void TextureStaysOnTheCardWithDirect3D12()
        {
            if (SystemInfo.graphicsDeviceType != GraphicsDeviceType.Direct3D12) Assert.Ignore("This test needs Direct3D 12.");

            var texture = new Texture2DArray(1024, 1024, 4, TextureFormat.RGBA32, false);
            texture.Apply(false, true);

            bool isKept = LoogaGpuMemory.KeepOnCard(texture);

            Object.DestroyImmediate(texture);
            Assert.That(isKept, Is.True);
        }

        [Test]
        public void MissingTextureHasNoEffect()
        {
            Assert.That(LoogaGpuMemory.KeepOnCard(null), Is.False);
        }
    }
}
