using System;
using LoogaSoft.PostProcessing;
using UnityEngine;
using UnityEngine.Experimental.Rendering;
using UnityEngine.Rendering;

namespace LoogaSoft.SunRays
{
    /// <summary>
    /// What the camera keeps from its last frame: the smooth shadow, the surfaces and the parts of the screen with a shadow edge.
    /// Each frame reads the last set and writes the other one.
    /// </summary>
    internal sealed class SunRayHistory : IDisposable
    {
        /// <summary>One set of the history.</summary>
        public sealed class Frame
        {
            public RTHandle Light;
            // The light and its square.
            public RTHandle Moments;
            // The view depth and the number of frames. A depth of 0 = no history.
            public RTHandle Surface;
            // For each part of the screen: whether a pixel is not in full shadow, and whether one is not in full light.
            public GraphicsBuffer Doubts;
            public Matrix4x4 ViewProjection;
            public Matrix4x4 WorldToView;
        }

        // Keep in sync with SWARM_SEEN_TILE (LoogaLightSwarmHistory.hlsl).
        private const int TileSize = 8;

        private readonly Frame[] _frames = { new(), new() };
        private int _current;
        private int _renderFrame = -1;
        private bool _rendered;
        private Vector2Int _size;

        /// <summary>The set that this frame reads.</summary>
        public Frame Last => _frames[1 - _current];
        /// <summary>The set that this frame writes.</summary>
        public Frame Now => _frames[_current];
        /// <summary>False when the last frame had no sun rays.</summary>
        public bool IsValid { get; private set; }
        public Vector2Int Size => _size;
        public Vector2Int Tiles => new((_size.x + TileSize - 1) / TileSize, (_size.y + TileSize - 1) / TileSize);
        /// <summary>The parts of the screen with light, with shadow or with both.</summary>
        public GraphicsBuffer Edges { get; private set; }
        public GraphicsBuffer NewEdges { get; private set; }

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
            Reserve(size);
            Now.WorldToView = camera.worldToCameraMatrix;
            Now.ViewProjection = GL.GetGPUProjectionMatrix(StillProjection(camera), true) * Now.WorldToView;
        }

        /// <summary>Makes the textures when there are none of this size.</summary>
        public void Reserve(Vector2Int size)
        {
            if (_size != size || Now.Light == null || !Now.Light.rt) CreateResources(size);
        }

        /// <summary>The passes of this frame are in the command buffer, so the next frame has a history.</summary>
        public void MarkRendered()
        {
            _rendered = true;
        }

        /// <summary>The next frame starts without a history.</summary>
        public void Forget()
        {
            _rendered = false;
        }

        public void Dispose()
        {
            foreach (Frame frame in _frames)
            {
                Release(ref frame.Light);
                Release(ref frame.Moments);
                Release(ref frame.Surface);
                frame.Doubts?.Release();
                frame.Doubts = null;
            }
            Edges?.Release();
            NewEdges?.Release();
            Edges = null;
            NewEdges = null;
        }

        private void CreateResources(Vector2Int size)
        {
            Dispose();
            _size = size;
            IsValid = false;
            foreach (Frame frame in _frames)
            {
                frame.Light = NewTexture(size, GraphicsFormat.R16_SFloat, "Looga Sun Rays Last Light");
                frame.Moments = NewTexture(size, GraphicsFormat.R16G16_SFloat, "Looga Sun Rays Last Moments");
                frame.Surface = NewTexture(size, GraphicsFormat.R16G16_SFloat, "Looga Sun Rays Last Surface");
                frame.Doubts = NewBuffer("Looga Sun Rays Last Doubts");
            }
            Edges = NewBuffer("Looga Sun Rays Edges");
            NewEdges = NewBuffer("Looga Sun Rays New Edges");
        }

        private GraphicsBuffer NewBuffer(string name)
        {
            return new GraphicsBuffer(GraphicsBuffer.Target.Structured, Tiles.x * Tiles.y, sizeof(uint)) { name = name };
        }

        // The projection without the offset that the temporal antialiasing gives each frame.
        private static Matrix4x4 StillProjection(Camera camera)
        {
#if UNITY_EDITOR
            if (camera.cameraType == CameraType.SceneView) return LoogaTemporalAntialiasing.GetSceneProjection(camera);
#endif
            return camera.nonJitteredProjectionMatrix;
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
