using System;
using LoogaSoft.PostProcessing;
using UnityEngine;
using UnityEngine.Experimental.Rendering;
using UnityEngine.Rendering;

namespace LoogaSoft.GlobalIllumination
{
    /// <summary>
    /// The smooth reflections that the camera keeps from its last frame. Each frame reads the last set and writes the other one.
    /// </summary>
    internal sealed class GiReflectionHistory : IDisposable
    {
        /// <summary>One set of the history.</summary>
        public sealed class Frame
        {
            public RTHandle Light;
            // The square of the brightness.
            public RTHandle Moments;
            // The view depth and the number of frames. A depth of 0 = no reflection.
            public RTHandle Surface;
            // 1 for each tile with reflections. The other textures have old values in the tiles with 0.
            public RTHandle TileMap;
            public Matrix4x4 ViewProjection;
            public Matrix4x4 WorldToView;
        }

        private readonly Frame[] _frames = { new(), new() };
        private int _current;
        private int _renderFrame = -1;
        private bool _rendered;
        private Camera _camera;
        private Vector2Int _size;

        /// <summary>The set that this frame reads.</summary>
        public Frame Last => _frames[1 - _current];
        /// <summary>The set that this frame writes.</summary>
        public Frame Now => _frames[_current];
        /// <summary>False when the last frame had no reflections.</summary>
        public bool IsValid { get; private set; }

        /// <summary>
        /// Starts a render of the camera. A second render in the same frame reads the same set and writes the other one again.
        /// </summary>
        public void Begin(Camera camera, Vector2Int size)
        {
            if (_renderFrame != Time.renderedFrameCount)
            {
                _renderFrame = Time.renderedFrameCount;
                IsValid = _rendered;
                _rendered = false;
                _current = 1 - _current;
            }
            if (_camera != camera)
            {
                _camera = camera;
                IsValid = false;
            }
            if (_size != size || Now.Light == null || !Now.Light.rt) CreateResources(size);
            // Without the offset that the temporal antialiasing gives each frame.
            Matrix4x4 projection = camera.nonJitteredProjectionMatrix;
#if UNITY_EDITOR
            if (camera.cameraType == CameraType.SceneView) projection = LoogaTemporalAntialiasing.GetSceneProjection(camera);
#endif
            Now.WorldToView = camera.worldToCameraMatrix;
            Now.ViewProjection = GL.GetGPUProjectionMatrix(projection, true) * Now.WorldToView;
        }

        /// <summary>The passes of this frame are in the command buffer, so the next frame has a history.</summary>
        public void MarkRendered()
        {
            _rendered = true;
        }

        public void Dispose()
        {
            foreach (Frame frame in _frames)
            {
                Release(ref frame.Light);
                Release(ref frame.Moments);
                Release(ref frame.Surface);
                Release(ref frame.TileMap);
            }
        }

        private void CreateResources(Vector2Int size)
        {
            Dispose();
            _size = size;
            IsValid = false;
            foreach (Frame frame in _frames)
            {
                frame.Light = NewTexture(size, GraphicsFormat.B10G11R11_UFloatPack32, "Looga Reflections Last Light");
                frame.Moments = NewTexture(size, GraphicsFormat.R16_SFloat, "Looga Reflections Last Moments");
                frame.Surface = NewTexture(size, GraphicsFormat.R16G16_SFloat, "Looga Reflections Last Surface");
                frame.TileMap = NewTexture(GiReflectionPass.GetTiles(size), GraphicsFormat.R8_UNorm, "Looga Reflections Last Tile Map");
            }
        }

        // The handle owns the texture, so its release also destroys the texture.
        private static RTHandle NewTexture(Vector2Int size, GraphicsFormat format, string name)
        {
            var texture = new RenderTexture(size.x, size.y, 0, format)
            {
                name = name,
                enableRandomWrite = true,
                filterMode = FilterMode.Bilinear,
                wrapMode = TextureWrapMode.Clamp,
                hideFlags = HideFlags.HideAndDontSave
            };
            texture.Create();
            return RTHandles.Alloc(texture, true);
        }

        private static void Release(ref RTHandle texture)
        {
            texture?.Release();
            texture = null;
        }
    }
}
