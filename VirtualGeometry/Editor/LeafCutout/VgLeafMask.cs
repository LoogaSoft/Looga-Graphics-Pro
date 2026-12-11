using System;
using LoogaSoft.Instancing;
using UnityEngine;

namespace LoogaSoft.VirtualGeometry.Editor
{
    /// <summary>
    /// The alpha channel of a leaf texture as one byte for each texel. The leaf cutout reads it once and traces leaf
    /// outlines from it (<see cref="VgLeafOutline"/>).
    /// </summary>
    public sealed class VgLeafMask
    {
        private readonly byte[] _alpha;

        /// <summary>Makes a mask from alpha bytes in rows from the bottom (texel x + width * y).</summary>
        public VgLeafMask(int width, int height, byte[] alpha)
        {
            if (width < 1 || height < 1) throw new ArgumentOutOfRangeException(nameof(width));
            if (alpha == null || alpha.Length != width * height) throw new ArgumentException("One byte for each texel.");

            Width = width;
            Height = height;
            _alpha = alpha;
        }

        public int Width { get; }
        public int Height { get; }

        /// <summary>The alpha (0 to 1) of a texel. Texel coordinates outside the texture repeat, as a repeat sampler.</summary>
        public float Alpha(int x, int y)
        {
            x %= Width;
            y %= Height;
            if (x < 0) x += Width;
            if (y < 0) y += Height;
            return _alpha[x + Width * y] / 255f;
        }

        /// <summary>
        /// Reads the alpha of a texture through the GPU, so a texture without CPU data or with a compressed format also
        /// works. The mask has the size of mip 0.
        /// </summary>
        /// <exception cref="InvalidOperationException">
        /// The texture streams its mips and mip 0 is not resident yet. The texture stays requested at mip 0: call again
        /// after the editor has updated a few times.
        /// </exception>
        public static VgLeafMask FromTexture(Texture texture)
        {
            if (texture == null) throw new ArgumentNullException(nameof(texture));

            // A streamed texture holds only its resident mips on the GPU: a read of a coarse mip gives a blurred mask
            // (a 64 x 64 alpha for a 4096 leaf texture), so the read waits for mip 0 (TextureStreaming.RequireForRead).
            var streamed = texture as Texture2D;
            if (streamed != null && !TextureStreaming.RequireForRead(streamed, streamed.width))
            {
                throw new InvalidOperationException("The texture '" + texture.name + "' streams in: mip 0 is not " +
                    "resident yet (mip " + streamed.loadedMipmapLevel + "). Call again after the editor has updated.");
            }
            try
            {
                return Read(texture);
            }
            finally
            {
                if (streamed != null) TextureStreaming.Release(streamed);
            }
        }

        private static VgLeafMask Read(Texture texture)
        {
            int width = texture.width;
            int height = texture.height;
            var descriptor = new RenderTextureDescriptor(width, height, RenderTextureFormat.ARGB32, 0)
            {
                sRGB = false,
                useMipMap = false
            };
            RenderTexture target = RenderTexture.GetTemporary(descriptor);
            RenderTexture previous = RenderTexture.active;
            var read = new Texture2D(width, height, TextureFormat.RGBA32, false, true);
            try
            {
                Graphics.Blit(texture, target);
                RenderTexture.active = target;
                read.ReadPixels(new Rect(0, 0, width, height), 0, 0, false);
                read.Apply(false);
                Color32[] pixels = read.GetPixels32();
                var alpha = new byte[pixels.Length];
                for (int index = 0; index < pixels.Length; index++)
                {
                    alpha[index] = pixels[index].a;
                }
                return new VgLeafMask(width, height, alpha);
            }
            finally
            {
                RenderTexture.active = previous;
                RenderTexture.ReleaseTemporary(target);
                UnityEngine.Object.DestroyImmediate(read);
            }
        }
    }
}
