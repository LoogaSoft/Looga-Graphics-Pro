using System;
using System.Collections.Generic;
using System.Runtime.InteropServices;
using LoogaSoft.Lighting;
using Unity.Collections;
using UnityEngine;
using UnityEngine.Rendering;
using UnityEngine.Rendering.Universal;

namespace LoogaSoft.LightSwarm
{
    /// <summary>
    /// The point lights and spotlights in the view of a camera. The list of URP stops at 256 lights, so this has its own light
    /// culling.
    /// </summary>
    internal sealed class LightSwarmLights : IDisposable
    {
        // Keep in sync with SWARM_MAX_LIGHTS (LoogaLightSwarmScreen.hlsl).
        public const int Maximum = 4096;
        private const int FirstCapacity = 256;
        private const uint ShadowsFlag = 1u;

        // Keep in sync with SwarmLight (LoogaLightSwarmScreen.hlsl).
        [StructLayout(LayoutKind.Sequential)]
        private struct LightData
        {
            public Vector3 Position;
            public float Range;
            public Vector3 Color;
            public float SpotScale;
            public Vector3 SpotDirection;
            public float SpotOffset;
            public Vector4 Falloff;
            public Vector4 CurveA;
            public Vector4 CurveB;
            public uint Flags;
            public uint Id;
            public float LastPower;
            public uint Padding;
        }

        private struct Falloff
        {
            public Vector4 Parameters;
            public Vector4 CurveA;
            public Vector4 CurveB;
        }

        private readonly uint _cullingMask = 1u << EmptyLayer();
        private LightData[] _data = new LightData[FirstCapacity];

        public int Count { get; private set; }
        public GraphicsBuffer Buffer { get; private set; }

        /// <summary>
        /// Reads the lights that the camera sees. lastPowers: the brightness of each light in the last frame. This fills powers.
        /// </summary>
        public void Update(ScriptableRenderContext context, Camera camera, LoogaLightingFeature feature, bool allShadows,
            Dictionary<int, float> lastPowers, Dictionary<int, float> powers)
        {
            Count = 0;
            if (!camera.TryGetCullingParameters(out ScriptableCullingParameters parameters)) return;

            // Only the lights are needed. A mask of 0 also removes them, and a full mask costs 1 ms for the objects. A light
            // whose own culling mask leaves out this layer is missing.
            parameters.cullingMask = _cullingMask;
            parameters.cullingOptions = CullingOptions.NeedsLighting;
            parameters.maximumVisibleLights = Maximum;
            parameters.shadowDistance = 0f;
            NativeArray<VisibleLight> visible = context.Cull(ref parameters).visibleLights;

            Falloff point = DefaultFalloff(feature, LightType.Point);
            Falloff spot = DefaultFalloff(feature, LightType.Spot);
            for (int index = 0; index < visible.Length && Count < Maximum; index++)
            {
                VisibleLight light = visible[index];
                if (light.lightType != LightType.Point && light.lightType != LightType.Spot || light.range <= 0f) continue;

                if (Count == _data.Length)
                {
                    Array.Resize(ref _data, _data.Length * 2);
                }
                LightData data = DataOf(light, light.lightType == LightType.Point ? point : spot, allShadows);
                SetIdentity(ref data, light.light, lastPowers, powers);
                _data[Count++] = data;
            }
        }

        /// <summary>Records the copy of the lights to the graphics card.</summary>
        public void Upload(CommandBuffer commands)
        {
            if (Buffer == null || Buffer.count < _data.Length)
            {
                Buffer?.Release();
                Buffer = new GraphicsBuffer(GraphicsBuffer.Target.Structured, _data.Length, Marshal.SizeOf<LightData>())
                {
                    name = "LightSwarm Lights"
                };
            }
            commands.SetBufferData(Buffer, _data, 0, 0, Count);
        }

        public void Dispose()
        {
            Buffer?.Release();
            Buffer = null;
        }

        private static LightData DataOf(VisibleLight visible, Falloff falloff, bool allShadows)
        {
            Light light = visible.light;
            bool shadows = allShadows || light && light.shadows != LightShadows.None;
            if (light && light.TryGetComponent(out LoogaLightAttenuation attenuation) && attenuation.isActiveAndEnabled)
            {
                attenuation.GetShaderData(out falloff.Parameters, out falloff.CurveA, out falloff.CurveB);
            }
            UniversalRenderPipeline.GetLightAttenuationAndSpotDirection(visible.lightType, visible.range,
                visible.localToWorldMatrix, visible.spotAngle, light ? light.innerSpotAngle : null, out Vector4 urpFalloff,
                out Vector4 spotDirection);
            bool isSpot = visible.lightType == LightType.Spot;
            Color color = visible.finalColor;
            return new LightData
            {
                Position = visible.localToWorldMatrix.GetColumn(3),
                Range = Mathf.Max(visible.range, 0.001f),
                Color = new Vector3(color.r, color.g, color.b),
                SpotScale = isSpot ? urpFalloff.z : 0f,
                SpotDirection = spotDirection,
                SpotOffset = isSpot ? urpFalloff.w : 1f,
                Falloff = falloff.Parameters,
                CurveA = falloff.CurveA,
                CurveB = falloff.CurveB,
                Flags = shadows ? ShadowsFlag : 0u
            };
        }

        private static void SetIdentity(ref LightData data, Light light, Dictionary<int, float> lastPowers,
            Dictionary<int, float> powers)
        {
            // The hash code is the number of the object in all Unity versions.
            int key = light ? light.GetHashCode() : data.Position.GetHashCode();
            float power = data.Color.x + data.Color.y + data.Color.z;
            powers[key] = power;
            data.Id = Mix((uint)key);
            data.LastPower = lastPowers.TryGetValue(key, out float last) && power > 0f ? last / power : 0f;
        }

        // Spreads the numbers of the objects over all bits.
        private static uint Mix(uint value)
        {
            value ^= value >> 16;
            value *= 0x21f0aaadu;
            value ^= value >> 15;
            value *= 0x735a2d97u;
            return value ^ (value >> 15);
        }

        // The last layer without a name: it normally has no objects.
        private static int EmptyLayer()
        {
            for (int layer = 31; layer > 0; layer--)
            {
                if (string.IsNullOrEmpty(LayerMask.LayerToName(layer))) return layer;
            }
            return 31;
        }

        private static Falloff DefaultFalloff(LoogaLightingFeature feature, LightType type)
        {
            var falloff = new Falloff();
            feature.BuildDefaultAttenuationData(type, out falloff.Parameters, out falloff.CurveA, out falloff.CurveB);
            return falloff;
        }
    }
}
