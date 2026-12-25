using System.Runtime.InteropServices;
using Unity.Mathematics;
using UnityEngine;

namespace LoogaSoft.Atmosphere
{
    /// <summary>
    /// One star for the shader (16 bytes).
    /// </summary>
    [StructLayout(LayoutKind.Sequential)]
    internal struct LoogaSkyStar
    {
        /// <summary>Octahedral direction in orbit space, 16 bits for each axis.</summary>
        public uint Direction;
        /// <summary>Brightness (low 16 bits) and twinkle phase (high 16 bits) as half floats.</summary>
        public uint BrightnessAndPhase;
        /// <summary>Linear colour, 8 bits for each channel.</summary>
        public uint Color;
        /// <summary>Twinkle speed in radians per second.</summary>
        public float TwinkleSpeed;
    }

    /// <summary>
    /// Creates the stars of a sky from a seed. The list goes from bright to dim, so a sky with less visibility draws only
    /// the start of the list, and a larger count keeps the stars that were there before.
    /// </summary>
    internal static class LoogaSkyStarField
    {
        // Real star brightness falls with the power 0.67 of the rank. A lower power keeps more of the dim stars visible.
        private const float BrightnessPower = 0.45f;
        // The brightest stars are everywhere. From this rank on, the band of the galaxy holds more stars.
        private const int FirstBandStar = 200;
        private const float BandWidth = 0.22f;
        private const float BandShare = 0.55f;

        /// <summary>The pole of the star band in orbit space. The band compute shader uses the same value.</summary>
        internal static readonly float3 BandPole = math.normalize(new float3(0.52f, 0.31f, 0.8f));

        /// <summary>Brightness of a star from its rank. The first star has 1.</summary>
        internal static float GetBrightness(int rank)
        {
            return math.pow(rank + 1f, -BrightnessPower);
        }

        /// <summary>Returns how many stars are at least this bright.</summary>
        internal static int GetCount(float minimumBrightness, int starCount)
        {
            if (minimumBrightness >= 1f) return 0;
            if (minimumBrightness <= 0f) return starCount;

            double count = math.pow((double)minimumBrightness, -1.0 / BrightnessPower);
            return (int)math.min(count, starCount);
        }

        /// <summary>Creates the stars. The same seed always gives the same stars.</summary>
        internal static LoogaSkyStar[] Create(int count, int seed)
        {
            var stars = new LoogaSkyStar[count];
            GetBandAxes(out float3 bandX, out float3 bandY);
            for (int rank = 0; rank < count; rank++)
            {
                // Each star has its own random numbers, so the count does not change the other stars.
                var random = new Unity.Mathematics.Random(math.hash(new int2(rank, seed)) | 1u);
                float3 direction = random.NextFloat3Direction();
                if (rank >= FirstBandStar && random.NextFloat() < BandShare)
                {
                    float angle = random.NextFloat(0f, 2f * math.PI);
                    // The sum of random numbers is dense in the middle of the band.
                    float height = (random.NextFloat() + random.NextFloat() + random.NextFloat() - 1.5f) * 2f * BandWidth;
                    direction = math.normalize(math.cos(angle) * bandX + math.sin(angle) * bandY + height * BandPole);
                }

                float temperature = math.lerp(3200f, 11000f, math.pow(random.NextFloat(), 1.4f));
                Color color = Mathf.CorrelatedColorTemperatureToRGB(temperature);
                float brightest = math.max(color.r, math.max(color.g, color.b));
                stars[rank] = new LoogaSkyStar
                {
                    Direction = PackDirection(direction),
                    BrightnessAndPhase = math.f32tof16(GetBrightness(rank)) |
                        (math.f32tof16(random.NextFloat(0f, 2f * math.PI)) << 16),
                    Color = PackColor(color.r / brightest, color.g / brightest, color.b / brightest),
                    TwinkleSpeed = random.NextFloat(4f, 12f)
                };
            }

            return stars;
        }

        internal static uint PackDirection(float3 direction)
        {
            float2 octahedral = direction.xy / math.csum(math.abs(direction));
            if (direction.z < 0f)
            {
                octahedral = (1f - math.abs(octahedral.yx)) * math.select(-1f, 1f, octahedral >= 0f);
            }

            uint2 packed = (uint2)math.round(math.saturate(octahedral * 0.5f + 0.5f) * 65535f);
            return packed.x | (packed.y << 16);
        }

        private static uint PackColor(float red, float green, float blue)
        {
            uint3 packed = (uint3)math.round(math.saturate(new float3(red, green, blue)) * 255f);
            return packed.x | (packed.y << 8) | (packed.z << 16);
        }

        private static void GetBandAxes(out float3 x, out float3 y)
        {
            x = math.normalize(math.cross(BandPole, new float3(0f, 0f, 1f)));
            y = math.cross(BandPole, x);
        }
    }
}
