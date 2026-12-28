using UnityEngine;

namespace LoogaSoft.Lighting
{
    /// <summary>
    /// The single-scattering directional albedo of GGX with height-correlated Smith masking for f0 = 1, by NoV (u) and perceptual
    /// roughness (v). Shaders divide by it to add back the energy of light that bounces between microfacets more
    /// than once. It uses the unremapped masking roughness: Burley's remap for direct lights darkens grazing
    /// highlights on purpose, which is not multiple scattering and stays as it is.
    /// </summary>
    internal static class LoogaSpecularEnergyLut
    {
        private const int Size = 32;
        private const int SampleCount = 256;

        private static Texture2D s_Texture;

        public static Texture2D Texture
        {
            get
            {
                if (s_Texture == null)
                    s_Texture = Build();
                return s_Texture;
            }
        }

        private static Texture2D Build()
        {
            var texture = new Texture2D(Size, Size, TextureFormat.RHalf, false, true)
            {
                name = "Looga Specular Energy LUT",
                wrapMode = TextureWrapMode.Clamp,
                filterMode = FilterMode.Bilinear,
                hideFlags = HideFlags.HideAndDontSave
            };

            var albedo = new ushort[Size * Size];
            for (int y = 0; y < Size; y++)
            {
                float perceptualRoughness = y / (Size - 1f);
                for (int x = 0; x < Size; x++)
                {
                    float NoV = Mathf.Max(x / (Size - 1f), 1e-3f);
                    albedo[y * Size + x] = Mathf.FloatToHalf(Integrate(NoV, perceptualRoughness));
                }
            }

            texture.SetPixelData(albedo, 0);
            texture.Apply(false, true);
#if UNITY_EDITOR
            // A script reload clears the static field, but the texture stays in memory.
            UnityEditor.AssemblyReloadEvents.beforeAssemblyReload += () => Object.DestroyImmediate(texture);
#endif
            return texture;
        }

        // Importance-samples the GGX distribution. Each sample contributes f NoL / pdf, which with F = 1 reduces
        // to 4 V NoL VoH / NoH, where V is the height-correlated Smith visibility.
        private static float Integrate(float NoV, float perceptualRoughness)
        {
            float alpha = Mathf.Max(perceptualRoughness * perceptualRoughness, 0.002f);
            float alpha2 = alpha * alpha;
            var view = new Vector3(Mathf.Sqrt(1f - NoV * NoV), 0f, NoV);

            float sum = 0f;
            for (int i = 0; i < SampleCount; i++)
            {
                float u = (i + 0.5f) / SampleCount;
                float v = RadicalInverse(i);
                float phi = 2f * Mathf.PI * u;
                float cosTheta = Mathf.Sqrt((1f - v) / (1f + (alpha2 - 1f) * v));
                float sinTheta = Mathf.Sqrt(1f - cosTheta * cosTheta);
                var half = new Vector3(sinTheta * Mathf.Cos(phi), sinTheta * Mathf.Sin(phi), cosTheta);
                float VoH = Vector3.Dot(view, half);
                Vector3 light = 2f * VoH * half - view;
                float NoL = light.z;
                if (NoL <= 0f || VoH <= 0f)
                    continue;

                float lambdaView = NoL * Mathf.Sqrt(NoV * NoV * (1f - alpha2) + alpha2);
                float lambdaLight = NoV * Mathf.Sqrt(NoL * NoL * (1f - alpha2) + alpha2);
                float visibility = 0.5f / Mathf.Max(lambdaView + lambdaLight, 1e-6f);
                sum += 4f * visibility * NoL * VoH / Mathf.Max(half.z, 1e-6f);
            }

            return Mathf.Clamp01(sum / SampleCount);
        }

        private static float RadicalInverse(int index)
        {
            uint bits = (uint)index;
            bits = (bits << 16) | (bits >> 16);
            bits = ((bits & 0x55555555u) << 1) | ((bits & 0xAAAAAAAAu) >> 1);
            bits = ((bits & 0x33333333u) << 2) | ((bits & 0xCCCCCCCCu) >> 2);
            bits = ((bits & 0x0F0F0F0Fu) << 4) | ((bits & 0xF0F0F0F0u) >> 4);
            bits = ((bits & 0x00FF00FFu) << 8) | ((bits & 0xFF00FF00u) >> 8);
            return bits * 2.3283064365386963e-10f;
        }
    }
}
