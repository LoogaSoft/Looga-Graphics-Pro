using System;
using System.Runtime.InteropServices;
using LoogaSoft.Instancing;
using Unity.Collections;
using Unity.Mathematics;
using UnityEngine;
using UnityEngine.Experimental.Rendering;
using UnityEngine.Rendering;

namespace LoogaSoft.GlobalIllumination
{
    /// <summary>The global illumination of one camera: its ray scene, its patch cache and its low resolution pictures.</summary>
    internal sealed class LoogaGiSystem : IDisposable
    {
        // Keep in sync with LoogaGiCommon.hlsl and LoogaGiRequests.hlsl.
        internal const int PatchCapacity = 65536;
        // A cell has 16 bits for its patch, and the two highest values are no patches (LoogaGiPatches.hlsl).
        private const int UsablePatches = PatchCapacity - 2;
        internal const int RequestCapacity = 1024;
        internal const int ScreenScale = 4;
        internal const int MaximumCascades = 8;
        // Keep in sync with GI_MAX_LIGHTS (LoogaGiEstimate.compute).
        internal const int MaximumLights = 256;
        internal const int DirectionsPerCell = 16;
        private const int IrradianceStride = 48;
        private const float LightListSeconds = 2f;
        // Each hit reads all lamps of the list, and a far lamp gives almost no light that the camera sees.
        private const float LightRange = 160f;

        // Keep in sync with GiLight (LoogaGiEstimate.compute).
        [StructLayout(LayoutKind.Sequential)]
        private struct LightData
        {
            public Vector3 Position;
            public float Range;
            public Vector3 Color;
            public float SpotScale;
            public Vector3 Direction;
            public float SpotOffset;
        }

        /// <summary>The light of the cache at a quarter of the screen size, as spherical harmonics.</summary>
        internal sealed class ScreenLight
        {
            // L0, then the three L1 values (0 to 1 after the compression).
            public readonly RTHandle[] Coefficients = new RTHandle[4];

            public void Create(int width, int height, string name)
            {
                for (int index = 0; index < Coefficients.Length; index++)
                {
                    Coefficients[index] = NewTexture(width, height, index == 0 ? GraphicsFormat.R16G16B16A16_SFloat :
                        GraphicsFormat.A2B10G10R10_UNormPack32, name + index);
                }
            }

            public void Release()
            {
                for (int index = 0; index < Coefficients.Length; index++)
                {
                    Coefficients[index]?.Release();
                    Coefficients[index] = null;
                }
            }
        }

        private readonly LightData[] _lightData = new LightData[MaximumLights];
        private readonly int3[] _offsets;
        private Light[] _lights = Array.Empty<Light>();
        private float _lastLightList = float.NegativeInfinity;
        private RTHandle _sky;
        private Texture _skyTexture;
        private int _width;
        private int _height;

        public LoogaGiSystem(bool hardware, LoogaGiSettings settings)
        {
            Settings = settings;
            Shaders = new GiShaders(hardware);
            if (!Shaders.IsValid)
            {
                Debug.LogWarning("Looga global illumination is off: this graphics card or graphics API does not support its " +
                    "compute shaders. The ambient light applies.");
                return;
            }

            Scene = new GiRayScene(hardware);
            Builder = new GiRaySceneBuilder(Scene, settings.ObjectRange);
            if (!hardware)
            {
                Shaders.CreateSoftwareShader(Scene.Context);
            }

            Resolution = Mathf.Clamp(settings.VolumeResolution, 16, 128);
            Cascades = Mathf.Clamp(settings.Cascades, 1, MaximumCascades);
            VoxelSize = settings.VolumeSize / (Resolution * (1 << (Cascades - 1)));
            _offsets = new int3[Cascades];
            for (int cascade = 0; cascade < Cascades; cascade++)
            {
                _offsets[cascade] = int.MaxValue;
            }

            int cells = Resolution * Resolution * Resolution * Cascades * DirectionsPerCell;
            FreeCounts = NewBuffer(2, 4, "Free Counts");
            FreeCounts.SetData(new uint[2]);
            FreePatches = NewBuffer(PatchCapacity, 4, "Free Patches");
            for (int index = 0; index < Irradiances.Length; index++)
            {
                Irradiances[index] = NewBuffer(PatchCapacity, IrradianceStride, "Irradiance");
            }
            Geometries = NewBuffer(PatchCapacity, 24, "Geometry");
            Statistics = NewBuffer(PatchCapacity, 32, "Statistics");
            PatchCells = NewBuffer(PatchCapacity, 4, "Patch Cells");
            Fill(PatchCells, uint.MaxValue);
            CellPatches = NewBuffer(cells / 2, 4, "Cell Patches");
            Fill(CellPatches, uint.MaxValue);
            CascadeOffsets = NewBuffer(Cascades, 12, "Cascade Offsets");
            CascadeOffsets.SetData(_offsets);
            Requests = NewBuffer(RequestCapacity, 24, "Requests");
            RequestCount = NewBuffer(1, 4, "Request Count");
            RequestCount.SetData(new uint[1]);
            LightBuffer = NewBuffer(MaximumLights, Marshal.SizeOf<LightData>(), "Lights");
        }

        public bool IsValid => Scene != null;
        public LoogaGiSettings Settings { get; }
        public GiShaders Shaders { get; }
        public GiRayScene Scene { get; }
        public GiRaySceneBuilder Builder { get; }
        public Camera Camera { get; private set; }
        public int Resolution { get; }
        public int Cascades { get; }
        public float VoxelSize { get; }
        // The patches without a cell, new in each frame: the length of the list, and how many of it are taken.
        public GraphicsBuffer FreeCounts { get; }
        public GraphicsBuffer FreePatches { get; }
        // The estimate, the spatial filter and the temporal filter.
        public GraphicsBuffer[] Irradiances { get; } = new GraphicsBuffer[3];
        public GraphicsBuffer Geometries { get; }
        public GraphicsBuffer Statistics { get; }
        public GraphicsBuffer PatchCells { get; }
        // The patch of each cell, or none. Two cells share one uint.
        public GraphicsBuffer CellPatches { get; }
        public GraphicsBuffer CascadeOffsets { get; }
        public GraphicsBuffer Requests { get; }
        public GraphicsBuffer RequestCount { get; }
        public GraphicsBuffer LightBuffer { get; }
        public int LightCount { get; private set; }
        // The light of the last frame, and the other target of the filter.
        public ScreenLight Light { get; } = new();
        public ScreenLight Scratch { get; } = new();
        public RTHandle LowDepth { get; private set; }
        public Matrix4x4 PreviousWorldToClip { get; set; } = Matrix4x4.identity;
        // The render function advances this.
        public int Frame { get; set; }

        /// <summary>Follows the camera with the ray scene and the lights.</summary>
        public void Update(Camera camera)
        {
            Camera = camera;
            Vector3 position = camera.transform.position;
            Builder.Update(position, camera.cullingMask, Settings.BuildMilliseconds);
            UpdateLights(position);
        }

        /// <summary>Makes the low resolution pictures for a screen size.</summary>
        public void EnsureScreen(int width, int height)
        {
            int lowWidth = (width + ScreenScale - 1) / ScreenScale;
            int lowHeight = (height + ScreenScale - 1) / ScreenScale;
            if (lowWidth == _width && lowHeight == _height && LowDepth?.rt && LowDepth.rt.IsCreated()) return;

            ReleaseScreen();
            _width = lowWidth;
            _height = lowHeight;
            Light.Create(lowWidth, lowHeight, "Looga GI Light ");
            Scratch.Create(lowWidth, lowHeight, "Looga GI Scratch ");
            LowDepth = NewTexture(lowWidth, lowHeight, GraphicsFormat.R32_SFloat, "Looga GI Depth");
        }

        /// <summary>The sky picture for the rays: this texture, or a default one when it is not a cube.</summary>
        public RTHandle GetSky(Texture sky)
        {
            if (!sky || sky.dimension != TextureDimension.Cube)
            {
                sky = ReflectionProbe.defaultTexture;
            }
            if (_sky == null || _skyTexture != sky)
            {
                _sky?.Release();
                _sky = RTHandles.Alloc(sky);
                _skyTexture = sky;
            }
            return _sky;
        }

        /// <summary>
        /// The cascade offsets around a position. True when they changed: the scroll pass then removes the cells that left.
        /// </summary>
        public bool MoveCascades(Vector3 target, int3[] previous, int3[] current)
        {
            bool changed = false;
            for (int cascade = 0; cascade < Cascades; cascade++)
            {
                var offset = (int3)math.round((float3)target / (VoxelSize * (1 << cascade)));
                previous[cascade] = _offsets[cascade];
                current[cascade] = offset;
                changed |= math.any(offset != _offsets[cascade]);
                _offsets[cascade] = offset;
            }
            return changed;
        }

        public string Describe()
        {
            if (!IsValid) return string.Empty;

            var free = new uint[2];
            FreeCounts.GetData(free);
            long cache = 0L;
            foreach (GraphicsBuffer buffer in Buffers())
            {
                cache += (long)buffer.count * buffer.stride;
            }
            return $"proxies {Builder.ProxyCount}, waiting {Builder.QueueCount}, failed {Builder.FailedCount}, " +
                $"instances {Scene.InstanceCount}, instanced triangles {Scene.InstancedTriangles}, stored triangles " +
                $"{Scene.StoredTriangles}, gather {Builder.GatherMilliseconds:F1} ms, builds {Builder.TotalBuildMilliseconds:F0} ms " +
                $"(largest {Builder.LargestBuildMilliseconds:F1}), ray scene {Scene.MemoryBytes / 1048576f:F0} MB, cache " +
                $"{cache / 1048576f:F0} MB, patches {UsablePatches - Mathf.Max((int)free[0] - (int)free[1], 0)}, lights {LightCount}, frame {Frame}";
        }

        public void Dispose()
        {
            if (!IsValid) return;

            Builder.Dispose();
            Scene.Dispose();
            foreach (GraphicsBuffer buffer in Buffers())
            {
                buffer?.Release();
            }
            _sky?.Release();
            _sky = null;
            ReleaseScreen();
        }

        private GraphicsBuffer[] Buffers()
        {
            return new[]
            {
                FreeCounts, FreePatches, Irradiances[0], Irradiances[1], Irradiances[2], Geometries, Statistics, PatchCells, CellPatches,
                CascadeOffsets, Requests, RequestCount, LightBuffer
            };
        }

        private void UpdateLights(Vector3 center)
        {
            if (Time.realtimeSinceStartup - _lastLightList > LightListSeconds)
            {
                _lastLightList = Time.realtimeSinceStartup;
                _lights = UnityObjects.FindAll<Light>();
                Array.Sort(_lights, (a, b) => (a.transform.position - center).sqrMagnitude.CompareTo(
                    (b.transform.position - center).sqrMagnitude));
            }

            LightCount = 0;
            foreach (Light light in _lights)
            {
                if (LightCount == MaximumLights) break;
                if (!light || !light.isActiveAndEnabled || light.intensity <= 0f || light.bounceIntensity <= 0f) continue;
                if (light.type != LightType.Point && light.type != LightType.Spot) continue;

                Vector3 position = light.transform.position;
                if (Vector3.Distance(position, center) - light.range > LightRange) continue;

                Color color = light.color.linear * (light.intensity * light.bounceIntensity);
                if (light.useColorTemperature)
                {
                    color *= Mathf.CorrelatedColorTemperatureToRGB(light.colorTemperature);
                }
                float scale = 0f;
                float offset = 1f;
                if (light.type == LightType.Spot)
                {
                    float outer = Mathf.Cos(0.5f * Mathf.Deg2Rad * light.spotAngle);
                    float inner = Mathf.Cos(0.5f * Mathf.Deg2Rad * light.innerSpotAngle);
                    scale = 1f / Mathf.Max(inner - outer, 0.001f);
                    offset = -outer * scale;
                }
                _lightData[LightCount++] = new LightData
                {
                    Position = position,
                    Range = light.range,
                    Color = new Vector3(color.r, color.g, color.b) * Mathf.PI,
                    SpotScale = scale,
                    SpotOffset = offset,
                    Direction = light.transform.forward
                };
            }
            if (LightCount > 0)
            {
                LightBuffer.SetData(_lightData, 0, 0, LightCount);
            }
        }

        private void ReleaseScreen()
        {
            Light.Release();
            Scratch.Release();
            LowDepth?.Release();
            LowDepth = null;
        }

        private static GraphicsBuffer NewBuffer(int count, int stride, string name)
        {
            return new GraphicsBuffer(GraphicsBuffer.Target.Structured, count, stride) { name = "Looga GI " + name };
        }

        private static void Fill(GraphicsBuffer buffer, uint value)
        {
            var values = new NativeArray<uint>(buffer.count, Allocator.Temp, NativeArrayOptions.UninitializedMemory);
            for (int index = 0; index < values.Length; index++)
            {
                values[index] = value;
            }
            buffer.SetData(values);
            values.Dispose();
        }

        // The handle owns the texture, so its release also destroys the texture.
        private static RTHandle NewTexture(int width, int height, GraphicsFormat format, string name)
        {
            var texture = new RenderTexture(width, height, 0, format)
            {
                name = name,
                enableRandomWrite = true,
                hideFlags = HideFlags.HideAndDontSave
            };
            texture.Create();
            return RTHandles.Alloc(texture, true);
        }
    }
}
