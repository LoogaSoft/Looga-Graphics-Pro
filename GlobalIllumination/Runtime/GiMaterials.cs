using System;
using System.Collections.Generic;
using LoogaSoft.Instancing;
using Unity.Burst;
using Unity.Collections;
using Unity.Jobs;
using Unity.Mathematics;
using UnityEngine;
using UnityEngine.Rendering;

namespace LoogaSoft.GlobalIllumination
{
    /// <summary>
    /// What the rays need to know about a material: a mean color, a mean glow, the leaf state and the alpha coverage. The
    /// graphics card reads the textures and returns the colors some frames later, so the main thread does not wait for it.
    /// </summary>
    internal sealed class GiMaterials
    {
        private const int ReadSize = 32;
        private const int TransparentQueue = 2500;
        private static readonly string[] MapNames = { "_BaseMap", "_BaseColorMap", "_MainTex", "_AlbedoMap", "_Albedo" };
        private static readonly string[] ColorNames = { "_BaseColor", "_Color" };
        private static readonly Color DefaultAlbedo = new(0.2f, 0.2f, 0.2f);

        internal struct Info
        {
            public Color Albedo;
            /// <summary>The mean light that the surface gives off, as a linear radiance.</summary>
            public Color Emission;
            /// <summary>The part of the surface that the alpha clip keeps.</summary>
            public float Coverage;
            public bool Leaf;
            /// <summary>False for a transparent or missing material: the rays go through it.</summary>
            public bool Solid;

            /// <summary>The color of a triangle of this material (<see cref="GiProxyData.Pack"/>).</summary>
            public uint2 Pack()
            {
                return GiProxyData.Pack(((float4)(Vector4)Albedo).xyz, Leaf, ((float4)(Vector4)Emission).xyz);
            }
        }

        // How a material glows: the map times the color. The tint multiplies the glow by the base map, 0 to 1.
        private struct Glow
        {
            public Texture Map;
            public Color Color;
            public float AlbedoTint;
            // Only the red channel of the map is the glow.
            public bool IsMask;
        }

        // The mean color of a texture, some frames after the request.
        private sealed class Mean
        {
            public bool IsReady;
            public Color Color = DefaultAlbedo;
            public float Coverage = 1f;
            // The mean of the glow map, with the tint.
            public Color Glow = Color.black;
        }

        private sealed class Entry
        {
            public Info Info;
            // Null when the information is complete.
            public Mean Mean;
            public Color Tint;
            public Color GlowColor;
            public bool KeepsAlbedo;
        }

        private readonly Dictionary<Material, Entry> _entries = new();
        private readonly Dictionary<Texture, Mean> _means = new();

        public void Clear()
        {
            _entries.Clear();
            _means.Clear();
        }

        /// <summary>Gets the information of a material. False while the graphics card reads its texture.</summary>
        public bool TryGet(Material material, out Info info)
        {
            info = default;
            if (!material) return true;

            if (!_entries.TryGetValue(material, out Entry entry))
            {
                entry = Read(material);
                _entries.Add(material, entry);
            }
            if (entry.Mean != null)
            {
                if (!entry.Mean.IsReady) return false;

                if (!entry.KeepsAlbedo)
                {
                    entry.Info.Albedo = entry.Mean.Color * entry.Tint;
                }
                entry.Info.Coverage = entry.Mean.Coverage;
                entry.Info.Emission += entry.Mean.Glow * entry.GlowColor;
                entry.Mean = null;
            }
            info = entry.Info;
            return true;
        }

        /// <summary>Gets the mean linear color of a texture. False while the graphics card reads it.</summary>
        public bool TryGetMean(Texture texture, out Color color)
        {
            color = DefaultAlbedo;
            if (!texture) return true;

            if (!_means.TryGetValue(texture, out Mean mean))
            {
                mean = Request(texture, -1f, default);
                _means.Add(texture, mean);
            }
            color = mean.Color;
            return mean.IsReady;
        }

        private static Entry Read(Material material)
        {
            var entry = new Entry
            {
                Info = new Info
                {
                    Solid = material.renderQueue <= TransparentQueue && !IsUnlitOverlay(material),
                    Leaf = CanopyProfileBuilder.IsFoliage(material),
                    Coverage = 1f,
                    Albedo = DefaultAlbedo
                }
            };
            if (!entry.Info.Solid) return entry;

            Color? provided = LoogaGiColors.MaterialColor?.Invoke(material);
            entry.KeepsAlbedo = provided.HasValue;
            ReadColor(material, entry);
            if (provided.HasValue)
            {
                entry.Info.Albedo = provided.Value;
            }
            return entry;
        }

        private static bool IsUnlitOverlay(Material material)
        {
            string type = material.GetTag("RenderType", false, string.Empty);
            return type == "Transparent" || type == "Overlay";
        }

        // The glow of LoogaSoft/Foliage, and the emission in the names of the URP shaders. False without a glow.
        private static bool ReadGlow(Material material, out Glow glow)
        {
            glow = default;
            if (material.HasTexture("_GlowMap") && material.HasVector("_GlowParams"))
            {
                Vector4 values = material.GetVector("_GlowParams");
                // The mean of the pulse (LoogaFoliageCore.hlsl LoogaFoliageGlow).
                float strength = values.x * Mathf.Lerp(Mathf.Clamp01(values.w), 1f, 0.5f);
                glow.Map = material.GetTexture("_GlowMap");
                // HDR colors are linear.
                glow.Color = material.GetColor("_GlowColor") * strength;
                glow.AlbedoTint = material.HasFloat("_GlowAlbedoTint") ? Mathf.Clamp01(material.GetFloat("_GlowAlbedoTint")) : 0f;
                glow.IsMask = true;
                return glow.Map && glow.Color.maxColorComponent > 0f;
            }
            if (!material.IsKeywordEnabled("_EMISSION") || !material.HasColor("_EmissionColor")) return false;

            glow.Map = material.HasTexture("_EmissionMap") ? material.GetTexture("_EmissionMap") : null;
            glow.Color = material.GetColor("_EmissionColor");
            return glow.Color.maxColorComponent > 0f;
        }

        private static void ReadColor(Material material, Entry entry)
        {
            bool glows = ReadGlow(material, out Glow glow);
            entry.GlowColor = glow.Color;
            if (glows && !glow.Map)
            {
                entry.Info.Emission = glow.Color;
                glows = false;
            }

            entry.Tint = Color.white;
            bool hasTint = false;
            foreach (string name in ColorNames)
            {
                if (!material.HasColor(name)) continue;

                entry.Tint = material.GetColor(name).linear;
                hasTint = true;
                break;
            }
            Texture map = null;
            foreach (string name in MapNames)
            {
                if (!material.HasTexture(name)) continue;

                map = material.GetTexture(name);
                if (map && map.dimension == TextureDimension.Tex2D) break;

                map = null;
            }
            if (!map)
            {
                entry.Info.Albedo = hasTint ? entry.Tint : DefaultAlbedo;
                if (!glows) return;

                // The glow map has the read alone.
                entry.KeepsAlbedo = true;
                map = Texture2D.whiteTexture;
            }

            bool clips = entry.Info.Leaf && (material.IsKeywordEnabled("_ALPHATEST_ON") ||
                material.HasFloat("_AlphaClip") && material.GetFloat("_AlphaClip") > 0.5f);
            // Only the coverage and the glow need the texture when the color is known.
            if (entry.KeepsAlbedo && !clips && !glows) return;

            float cutoff = clips && material.HasFloat("_Cutoff") ? material.GetFloat("_Cutoff") : 0.5f;
            entry.Mean = Request(map, clips ? cutoff : -1f, glows ? glow : default);
        }

        // The mean linear color and glow of the pixels that the alpha clip keeps.
        private static Mean Request(Texture map, float cutoff, Glow glow)
        {
            var mean = new Mean();
            if (!glow.Map)
            {
                ReadPixels(map, pixels => Average(mean, pixels, null, cutoff, glow));
                return mean;
            }

            // The last of the two reads has both results.
            Color32[] colors = null;
            Color32[] glows = null;
            bool hasOne = false;
            void Finish()
            {
                if (hasOne)
                {
                    Average(mean, colors, glows, cutoff, glow);
                }
                hasOne = true;
            }
            ReadPixels(map, pixels =>
            {
                colors = pixels;
                Finish();
            });
            ReadPixels(glow.Map, pixels =>
            {
                glows = pixels;
                Finish();
            });
            return mean;
        }

        // The GPU reads the texture, so it can be compressed and not readable, and only its small mips need to be in memory.
        // The result is null after an error.
        private static void ReadPixels(Texture map, Action<Color32[]> read)
        {
            RenderTexture target = RenderTexture.GetTemporary(ReadSize, ReadSize, 0, RenderTextureFormat.ARGB32,
                RenderTextureReadWrite.sRGB);
            RenderTexture active = RenderTexture.active;
            Graphics.Blit(map, target);
            RenderTexture.active = active;
            AsyncGPUReadback.Request(target, 0, TextureFormat.RGBA32,
                request => read(request.hasError ? null : request.GetData<Color32>().ToArray()));
            RenderTexture.ReleaseTemporary(target);
        }

        private static void Average(Mean mean, Color32[] colors, Color32[] glows, float cutoff, Glow glow)
        {
            mean.IsReady = true;
            if (colors == null) return;

            using var pixels = new NativeArray<Color32>(colors, Allocator.TempJob);
            using var glowPixels = new NativeArray<Color32>(glows ?? Array.Empty<Color32>(), Allocator.TempJob);
            using var sums = new NativeArray<float4>(2, Allocator.TempJob);
            new SumJob
            {
                Pixels = pixels,
                GlowPixels = glowPixels,
                Cutoff = cutoff,
                GlowTint = glow.AlbedoTint,
                GlowIsMask = glow.IsMask,
                Sums = sums
            }.Run();
            float kept = sums[0].w;
            mean.Coverage = Mathf.Max(kept / pixels.Length, 0.05f);
            if (kept > 0f)
            {
                mean.Color = new Color(sums[0].x / kept, sums[0].y / kept, sums[0].z / kept);
                mean.Glow = new Color(sums[1].x / kept, sums[1].y / kept, sums[1].z / kept);
            }
        }

        // The sums of the linear colors and of the glow that the alpha clip keeps. The number of kept pixels is in w.
        [BurstCompile]
        private struct SumJob : IJob
        {
            [ReadOnly] public NativeArray<Color32> Pixels;
            // Empty without a glow map.
            [ReadOnly] public NativeArray<Color32> GlowPixels;
            public float Cutoff;
            public float GlowTint;
            public bool GlowIsMask;
            public NativeArray<float4> Sums;

            public void Execute()
            {
                float4 colors = 0f;
                float4 glows = 0f;
                for (int index = 0; index < Pixels.Length; index++)
                {
                    if (Pixels[index].a / 255f < Cutoff) continue;

                    float3 color = Linear(Pixels[index]);
                    colors += new float4(color, 1f);
                    if (index >= GlowPixels.Length) continue;

                    float3 glow = Linear(GlowPixels[index]);
                    glow = GlowIsMask ? glow.xxx : glow;
                    glows += new float4(glow * math.lerp(1f, color, GlowTint), 1f);
                }
                Sums[0] = colors;
                Sums[1] = glows;
            }

            private static float3 Linear(Color32 pixel)
            {
                float3 color = new float3(pixel.r, pixel.g, pixel.b) / 255f;
                return math.select(math.pow((color + 0.055f) / 1.055f, 2.4f), color / 12.92f, color <= 0.04045f);
            }
        }
    }
}
