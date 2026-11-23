using UnityEngine;

namespace LoogaSoft.VirtualGeometry
{
    /// <summary>
    /// Reads clusters of <see cref="VgMeshData"/> on the CPU. This is the reference of the GPU fetch: the shaders must
    /// decode the same values. Tests and debug tools use it.
    /// </summary>
    public static class VgMeshDecoder
    {
        /// <summary>The object-space position of a cluster vertex.</summary>
        public static Vector3 Position(VgMeshData data, in VgCluster cluster, int local)
        {
            int bitsX = cluster.PositionBitsX;
            int bitsY = cluster.PositionBitsY;
            int bitsZ = cluster.PositionBitsZ;
            long bit = cluster.PositionStart * 32L + (long)local * (bitsX + bitsY + bitsZ);
            uint x = ReadBits(data.Positions, ref bit, bitsX);
            uint y = ReadBits(data.Positions, ref bit, bitsY);
            uint z = ReadBits(data.Positions, ref bit, bitsZ);
            return new Vector3(cluster.GridMin.x + (int)x, cluster.GridMin.y + (int)y, cluster.GridMin.z + (int)z) *
                data.PositionStep;
        }

        /// <summary>The three local vertex indices and the material slot of a cluster triangle.</summary>
        public static void Triangle(VgMeshData data, in VgCluster cluster, int triangle, out int a, out int b, out int c,
            out int material)
        {
            int indexBits = cluster.IndexBits;
            int materialBits = cluster.MaterialBits;
            long bit = cluster.TriangleStart * 32L + (long)triangle * (3 * indexBits + materialBits);
            a = (int)ReadBits(data.Triangles, ref bit, indexBits);
            b = (int)ReadBits(data.Triangles, ref bit, indexBits);
            c = (int)ReadBits(data.Triangles, ref bit, indexBits);
            // A cluster with one material stores no material bits: the mask has the one slot.
            material = materialBits > 0 ? (int)ReadBits(data.Triangles, ref bit, materialBits) :
                TrailingZeros(cluster.MaterialMask);
        }

        /// <summary>
        /// The value that a mesh draw gives the vertex input of a channel: the CPU reference of the shader function
        /// VgResolveAttribute before the interpolation. A missing UV channel reads the nearest lower UV channel (as Unity
        /// binds it), a channel with fewer components has w = 1, and a missing channel gets the default of a mesh draw
        /// (measured in Unity 6.3, Direct3D 12): white for the color, (0, 0, 1, 0) for the normal, 1 for the normal w
        /// when the data has a normal, else 0.
        /// </summary>
        public static Vector4 VertexInput(VgMeshData data, in VgCluster cluster, int clusterIndex, int local,
            VgVertexChannel channel)
        {
            if (TryGetAttribute(data, cluster, clusterIndex, local, channel, out Vector4 value)) return value;

            if (channel > VgVertexChannel.Uv0)
            {
                for (VgVertexChannel lower = channel - 1; lower >= VgVertexChannel.Uv0; lower--)
                {
                    if (TryGetAttribute(data, cluster, clusterIndex, local, lower, out value)) return value;
                }
            }
            bool hasNormal = System.Array.Exists(data.Fields, field => field.Channel == VgVertexChannel.Normal);
            return channel switch
            {
                VgVertexChannel.Color => Vector4.one,
                VgVertexChannel.Normal => new Vector4(0f, 0f, 1f, 0f),
                VgVertexChannel.NormalW => hasNormal ? new Vector4(1f, 0f, 0f, 1f) : Vector4.zero,
                _ => Vector4.zero
            };
        }

        /// <summary>The value of a vertex channel of a cluster vertex. False when the data has no such channel.</summary>
        /// <param name="data">The virtual geometry.</param>
        /// <param name="cluster">The cluster.</param>
        /// <param name="clusterIndex">The index of the cluster in <see cref="VgMeshData.Clusters"/>.</param>
        /// <param name="local">The cluster vertex.</param>
        /// <param name="channel">The channel. A normal is a unit vector, a color is 0 to 1 per component.</param>
        /// <param name="value">
        /// The value. Components that the channel does not have are 0, and w is 1 when the channel has fewer than four
        /// components (as a mesh draw fills a vertex input).
        /// </param>
        public static bool TryGetAttribute(VgMeshData data, in VgCluster cluster, int clusterIndex, int local,
            VgVertexChannel channel, out Vector4 value)
        {
            value = Vector4.zero;
            int rangeStart = clusterIndex * data.RangeStride;
            int components = data.ComponentCount;
            // The bit offset of the first component of the channel inside one vertex.
            int componentBit = 0;
            int component = 0;
            foreach (VgVertexField field in data.Fields)
            {
                if (field.Channel != channel)
                {
                    for (int code = 0; code < field.CodeCount; code++)
                    {
                        componentBit += ComponentBits(data, rangeStart, components, component++);
                    }
                    continue;
                }

                long bit = cluster.AttributeStart * 32L + (long)local * cluster.AttributeBits + componentBit;
                var codes = new uint[field.CodeCount];
                for (int code = 0; code < codes.Length; code++)
                {
                    int bits = ComponentBits(data, rangeStart, components, component);
                    codes[code] = data.AttributeRanges[rangeStart + component] + ReadBits(data.Attributes, ref bit, bits);
                    component++;
                }
                value = Decode(field, codes);
                // An octahedral normal has two codes and three components.
                int valueComponents = field.Encoding == VgAttributeEncoding.Octahedral ? 3 : field.CodeCount;
                if (valueComponents < 4)
                {
                    value.w = 1f;
                }
                return true;
            }
            return false;
        }

        #region Helpers
        private static Vector4 Decode(VgVertexField field, uint[] codes)
        {
            if (field.Encoding == VgAttributeEncoding.Octahedral)
            {
                return OctahedralDecode(codes[0], codes[1], field.Precision);
            }

            var value = Vector4.zero;
            for (int component = 0; component < codes.Length; component++)
            {
                value[component] = field.Encoding switch
                {
                    VgAttributeEncoding.Half => Mathf.HalfToFloat((ushort)UnorderedHalf(codes[component])),
                    VgAttributeEncoding.Unorm8 => codes[component] / 255f,
                    VgAttributeEncoding.Fixed => (int)(codes[component] ^ 0x80000000u) * Mathf.Pow(2f, field.Precision),
                    _ => System.BitConverter.Int32BitsToSingle((int)UnorderedFloat(codes[component]))
                };
            }
            return value;
        }

        private static int ComponentBits(VgMeshData data, int rangeStart, int components, int component)
        {
            return (int)(data.AttributeRanges[rangeStart + components + component / 4] >> (component % 4 * 8) & 255);
        }

        private static uint ReadBits(uint[] words, ref long bit, int count)
        {
            if (count == 0) return 0;

            int word = (int)(bit >> 5);
            int shift = (int)(bit & 31);
            ulong value = words[word] >> shift;
            if (shift + count > 32)
            {
                value |= (ulong)words[word + 1] << (32 - shift);
            }
            bit += count;
            return (uint)(value & ((1UL << count) - 1));
        }

        private static uint UnorderedHalf(uint code)
        {
            return (code & 0x8000u) != 0 ? code & 0x7FFFu : ~code & 0xFFFFu;
        }

        private static uint UnorderedFloat(uint code)
        {
            return (code & 0x80000000u) != 0 ? code & 0x7FFFFFFFu : ~code;
        }

        private static int TrailingZeros(uint value)
        {
            if (value == 0) return 0;

            int count = 0;
            while ((value & 1u) == 0)
            {
                value >>= 1;
                count++;
            }
            return count;
        }

        private static Vector4 OctahedralDecode(uint codeX, uint codeY, int bits)
        {
            float largest = (1u << bits) - 1u;
            var encoded = new Vector2(codeX / largest * 2f - 1f, codeY / largest * 2f - 1f);
            var normal = new Vector3(encoded.x, encoded.y, 1f - Mathf.Abs(encoded.x) - Mathf.Abs(encoded.y));
            float fold = Mathf.Clamp01(-normal.z);
            normal.x += normal.x >= 0f ? -fold : fold;
            normal.y += normal.y >= 0f ? -fold : fold;
            return normal.normalized;
        }
        #endregion
    }
}
