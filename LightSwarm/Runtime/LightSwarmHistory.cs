using System;
using System.Collections.Generic;
using LoogaSoft.PostProcessing;
using UnityEngine;
using UnityEngine.Experimental.Rendering;
using UnityEngine.Rendering;

namespace LoogaSoft.LightSwarm
{
    /// <summary>
    /// What one camera keeps from its last frame: the smooth light, the surfaces, the lights that reached each part of the screen
    /// and the brightness of each light. Each frame reads the last set and writes the other one.
    /// </summary>
    internal sealed class LightSwarmHistory : IDisposable
    {
        /// <summary>One set of the history.</summary>
        public sealed class Frame
        {
            public RenderTexture Diffuse;
            public RenderTexture Specular;
            // The brightness and its square, for the diffuse and the specular light. Only the pixel filter needs them, so without
            // it the texture has one pixel.
            public RenderTexture Moments;
            // The view depth and the number of frames. A depth of 0 = no history.
            public RenderTexture Surface;
            public GraphicsBuffer Seen;
            public Matrix4x4 ViewProjection;
            public Matrix4x4 WorldToView;
            public readonly Dictionary<int, float> LightPowers = new();
        }

        // Keep in sync with SWARM_SEEN_TILE (LoogaLightSwarmHistory.hlsl).
        private const int SeenTile = 8;

        private readonly Frame[] _frames = { new(), new() };
        private int _current;
        private bool _rendered;
        private bool _hasMoments;
        private Vector2Int _size;

        /// <summary>The set that this frame reads.</summary>
        public Frame Last => _frames[1 - _current];
        /// <summary>The set that this frame writes.</summary>
        public Frame Now => _frames[_current];
        /// <summary>False when the last frame of the camera had no LightSwarm.</summary>
        public bool IsValid { get; private set; }
        public int RenderFrame { get; private set; } = -1;
        public Vector2Int SeenTiles => new((_size.x + SeenTile - 1) / SeenTile, (_size.y + SeenTile - 1) / SeenTile);

        /// <summary>
        /// Starts a render of the camera. A second render in the same frame reads the same set and writes the other one again.
        /// </summary>
        public void Begin(Camera camera)
        {
            if (RenderFrame != Time.frameCount)
            {
                RenderFrame = Time.frameCount;
                IsValid = _rendered;
                _rendered = false;
                _current = 1 - _current;
            }
            Now.LightPowers.Clear();
            Now.WorldToView = camera.worldToCameraMatrix;
            Now.ViewProjection = GL.GetGPUProjectionMatrix(StillProjection(camera), true) * Now.WorldToView;
        }

        /// <summary>
        /// Makes the textures. A new size starts a new history. smooth: false needs only the seen lights. moments: for the pixel
        /// filter.
        /// </summary>
        public void EnsureResources(Vector2Int size, bool smooth, bool moments)
        {
            if (_size != size || Now.Seen == null || smooth != (bool)Now.Diffuse || moments != _hasMoments)
            {
                ReleaseResources();
                _size = size;
                _hasMoments = moments;
                foreach (Frame frame in _frames)
                {
                    frame.Seen = new GraphicsBuffer(GraphicsBuffer.Target.Structured, SeenTiles.x * SeenTiles.y, 4 * sizeof(uint))
                    {
                        name = "LightSwarm Seen Lights"
                    };
                    if (!smooth) continue;

                    frame.Diffuse = NewTexture(size, GraphicsFormat.B10G11R11_UFloatPack32, "LightSwarm Last Diffuse");
                    frame.Specular = NewTexture(size, GraphicsFormat.B10G11R11_UFloatPack32, "LightSwarm Last Specular");
                    frame.Moments = NewTexture(moments ? size : Vector2Int.one, GraphicsFormat.R16G16B16A16_SFloat,
                        "LightSwarm Last Moments");
                    frame.Surface = NewTexture(size, GraphicsFormat.R16G16_SFloat, "LightSwarm Last Surface");
                }
                IsValid = false;
            }
        }

        /// <summary>The passes of this frame are in the command buffer, so the next frame has a history.</summary>
        public void MarkRendered()
        {
            _rendered = true;
        }

        public void Dispose()
        {
            ReleaseResources();
        }

        // The projection without the offset that the temporal antialiasing gives each frame.
        private static Matrix4x4 StillProjection(Camera camera)
        {
            #if UNITY_EDITOR
                if (camera.cameraType == CameraType.SceneView) return LoogaTemporalAntialiasing.GetSceneProjection(camera);

            #endif
            return camera.nonJitteredProjectionMatrix;
        }

        private static RenderTexture NewTexture(Vector2Int size, GraphicsFormat format, string name)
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
            return texture;
        }

        private void ReleaseResources()
        {
            foreach (Frame frame in _frames)
            {
                Release(ref frame.Diffuse);
                Release(ref frame.Specular);
                Release(ref frame.Moments);
                Release(ref frame.Surface);
                frame.Seen?.Release();
                frame.Seen = null;
            }
        }

        private static void Release(ref RenderTexture texture)
        {
            if (texture)
            {
                texture.Release();
                UnityEngine.Object.DestroyImmediate(texture);
            }
            texture = null;
        }
    }
}
