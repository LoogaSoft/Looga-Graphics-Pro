using System;
using Unity.Collections;
using UnityEngine;
using UnityEngine.Rendering;
using Object = UnityEngine.Object;

namespace LoogaSoft.VirtualGeometry
{
    /// <summary>
    /// The source of a <see cref="VgMeshData"/> build: vertex channels, triangles and the material slot of each
    /// triangle. Missing channels are null.
    /// </summary>
    public sealed class VgMeshSource
    {
        /// <summary>The number of UV channels that a build can keep.</summary>
        public const int UvChannels = 4;

        /// <summary>Object-space positions. Required.</summary>
        public Vector3[] Positions;

        /// <summary>Normals in xyz. The w value is kept only when <see cref="HasNormalW"/> is true.</summary>
        public Vector4[] Normals;

        /// <summary>True when the w value of the normals is data (for example a 4-component normal channel).</summary>
        public bool HasNormalW;

        /// <summary>Vertex colors.</summary>
        public Color32[] Colors;

        /// <summary>UV channels 0 to 3. Each entry is null or one value for each vertex.</summary>
        public Vector4[][] Uvs = new Vector4[UvChannels][];

        /// <summary>The used components of each UV channel (1 to 4).</summary>
        public int[] UvComponents = new int[UvChannels];

        /// <summary>Triangle indices into the vertices.</summary>
        public int[] Indices;

        /// <summary>The material slot of each triangle, or null when all triangles use slot 0.</summary>
        public int[] TriangleMaterials;

        /// <summary>The number of material slots.</summary>
        public int MaterialCount = 1;

        /// <summary>Reads all triangle sub-meshes of a mesh. Sub-mesh n becomes material slot n.</summary>
        /// <param name="mesh">A mesh with CPU data (in a player the mesh must be readable).</param>
        public static VgMeshSource FromMesh(Mesh mesh)
        {
            return FromMesh(mesh, -1);
        }

        /// <summary>
        /// Reads one triangle sub-mesh of a mesh as material slot 0, for example the part of a mesh that virtual
        /// geometry draws while the other sub-meshes keep a mesh renderer. The vertices stay complete.
        /// </summary>
        /// <param name="mesh">A mesh. A mesh without CPU data (Read/Write off) is read from its GPU buffers.</param>
        /// <param name="subMesh">The sub-mesh to read, or -1 for all of them.</param>
        public static VgMeshSource FromMesh(Mesh mesh, int subMesh)
        {
            if (mesh == null) throw new ArgumentNullException(nameof(mesh));

            // The editor drops the CPU copy of a mesh with Read/Write off when it loads the mesh again (for example
            // after a script reload), so such a mesh is read through a temporary copy of its GPU buffers.
            Mesh readable = mesh.isReadable ? mesh : ReadableCopy(mesh);
            try
            {
                return Read(readable, subMesh);
            }
            finally
            {
                if (readable != mesh) DestroyCopy(readable);
            }
        }

        /// <summary>
        /// A mesh with CPU data: the mesh itself when it is readable, else a temporary copy from its GPU buffers (same
        /// layout and sub-meshes). Give the result to <see cref="ReleaseReadable"/> after use.
        /// </summary>
        public static Mesh AcquireReadable(Mesh mesh)
        {
            if (mesh == null) throw new ArgumentNullException(nameof(mesh));

            return mesh.isReadable ? mesh : ReadableCopy(mesh);
        }

        /// <summary>Destroys a copy from <see cref="AcquireReadable"/>; the source mesh itself stays.</summary>
        public static void ReleaseReadable(Mesh source, Mesh readable)
        {
            if (readable != null && readable != source) DestroyCopy(readable);
        }

        // A readable copy of a mesh from its GPU vertex and index buffers (the same bytes, layout and sub-meshes).
        private static Mesh ReadableCopy(Mesh mesh)
        {
            const MeshUpdateFlags Flags = MeshUpdateFlags.DontRecalculateBounds | MeshUpdateFlags.DontValidateIndices |
                MeshUpdateFlags.DontNotifyMeshUsers | MeshUpdateFlags.DontResetBoneBounds;
            var copy = new Mesh { name = mesh.name, hideFlags = HideFlags.HideAndDontSave };
            try
            {
                copy.SetVertexBufferParams(mesh.vertexCount, mesh.GetVertexAttributes());
                for (int stream = 0; stream < mesh.vertexBufferCount; stream++)
                {
                    using GraphicsBuffer buffer = mesh.GetVertexBuffer(stream);
                    var bytes = new byte[buffer.count * buffer.stride];
                    buffer.GetData(bytes);
                    copy.SetVertexBufferData(bytes, 0, 0, bytes.Length, stream, Flags);
                }
                using (GraphicsBuffer indices = mesh.GetIndexBuffer())
                {
                    copy.SetIndexBufferParams(indices.count, mesh.indexFormat);
                    if (mesh.indexFormat == IndexFormat.UInt16)
                    {
                        var values = new ushort[indices.count];
                        indices.GetData(values);
                        copy.SetIndexBufferData(values, 0, 0, values.Length, Flags);
                    }
                    else
                    {
                        var values = new uint[indices.count];
                        indices.GetData(values);
                        copy.SetIndexBufferData(values, 0, 0, values.Length, Flags);
                    }
                }
                copy.subMeshCount = mesh.subMeshCount;
                for (int index = 0; index < mesh.subMeshCount; index++)
                {
                    copy.SetSubMesh(index, mesh.GetSubMesh(index), Flags);
                }
                copy.bounds = mesh.bounds;
                return copy;
            }
            catch
            {
                DestroyCopy(copy);
                throw;
            }
        }

        private static void DestroyCopy(Mesh copy)
        {
            if (Application.isPlaying) Object.Destroy(copy);
            else Object.DestroyImmediate(copy);
        }

        private static VgMeshSource Read(Mesh mesh, int subMesh)
        {
            using Mesh.MeshDataArray meshes = Mesh.AcquireReadOnlyMeshData(mesh);
            Mesh.MeshData data = meshes[0];
            int vertexCount = data.vertexCount;
            var source = new VgMeshSource();

            using (var positions = new NativeArray<Vector3>(vertexCount, Allocator.Temp))
            {
                data.GetVertices(positions);
                source.Positions = positions.ToArray();
            }
            if (data.HasVertexAttribute(VertexAttribute.Normal))
            {
                source.HasNormalW = data.GetVertexAttributeDimension(VertexAttribute.Normal) == 4;
                source.Normals = source.HasNormalW ? ReadFourComponents(data, VertexAttribute.Normal) :
                    ReadNormals(data);
            }
            if (data.HasVertexAttribute(VertexAttribute.Color))
            {
                using var colors = new NativeArray<Color32>(vertexCount, Allocator.Temp);
                data.GetColors(colors);
                source.Colors = colors.ToArray();
            }
            for (int channel = 0; channel < UvChannels; channel++)
            {
                var attribute = (VertexAttribute)((int)VertexAttribute.TexCoord0 + channel);
                if (!data.HasVertexAttribute(attribute)) continue;

                using var uvs = new NativeArray<Vector4>(vertexCount, Allocator.Temp);
                data.GetUVs(channel, uvs);
                source.Uvs[channel] = uvs.ToArray();
                source.UvComponents[channel] = data.GetVertexAttributeDimension(attribute);
            }

            if (subMesh >= data.subMeshCount)
            {
                throw new ArgumentOutOfRangeException(nameof(subMesh), $"{mesh.name} has {data.subMeshCount} sub-meshes.");
            }
            int first = subMesh < 0 ? 0 : subMesh;
            int end = subMesh < 0 ? data.subMeshCount : subMesh + 1;
            int indexCount = 0;
            for (int index = first; index < end; index++)
            {
                SubMeshDescriptor descriptor = data.GetSubMesh(index);
                if (descriptor.topology != MeshTopology.Triangles)
                {
                    throw new ArgumentException($"Sub-mesh {index} of {mesh.name} is not a triangle list.");
                }
                indexCount += descriptor.indexCount;
            }
            int slots = end - first;
            source.Indices = new int[indexCount];
            source.TriangleMaterials = slots > 1 ? new int[indexCount / 3] : null;
            source.MaterialCount = Mathf.Max(1, slots);
            int start = 0;
            for (int index = first; index < end; index++)
            {
                int count = data.GetSubMesh(index).indexCount;
                using (var indices = new NativeArray<int>(count, Allocator.Temp))
                {
                    data.GetIndices(indices, index);
                    NativeArray<int>.Copy(indices, 0, source.Indices, start, count);
                }
                if (source.TriangleMaterials != null)
                {
                    for (int triangle = start / 3; triangle < (start + count) / 3; triangle++)
                    {
                        source.TriangleMaterials[triangle] = index - first;
                    }
                }
                start += count;
            }
            return source;
        }

        private static Vector4[] ReadNormals(Mesh.MeshData data)
        {
            using var normals = new NativeArray<Vector3>(data.vertexCount, Allocator.Temp);
            data.GetNormals(normals);
            var result = new Vector4[normals.Length];
            for (int vertex = 0; vertex < normals.Length; vertex++)
            {
                result[vertex] = new Vector4(normals[vertex].x, normals[vertex].y, normals[vertex].z, 1f);
            }
            return result;
        }

        // Reads a 4-component channel from the raw vertex stream (GetNormals drops w).
        private static Vector4[] ReadFourComponents(Mesh.MeshData data, VertexAttribute attribute)
        {
            int stream = data.GetVertexAttributeStream(attribute);
            int stride = data.GetVertexBufferStride(stream);
            int offset = data.GetVertexAttributeOffset(attribute);
            VertexAttributeFormat format = data.GetVertexAttributeFormat(attribute);
            NativeArray<byte> bytes = data.GetVertexData<byte>(stream);
            var result = new Vector4[data.vertexCount];
            for (int vertex = 0; vertex < result.Length; vertex++)
            {
                int start = vertex * stride + offset;
                for (int component = 0; component < 4; component++)
                {
                    result[vertex][component] = format switch
                    {
                        VertexAttributeFormat.Float32 => BitConverter.Int32BitsToSingle(bytes[start + component * 4] |
                            bytes[start + component * 4 + 1] << 8 | bytes[start + component * 4 + 2] << 16 |
                            bytes[start + component * 4 + 3] << 24),
                        VertexAttributeFormat.Float16 => Mathf.HalfToFloat(
                            (ushort)(bytes[start + component * 2] | bytes[start + component * 2 + 1] << 8)),
                        VertexAttributeFormat.SNorm8 => Mathf.Max((sbyte)bytes[start + component] / 127f, -1f),
                        VertexAttributeFormat.UNorm8 => bytes[start + component] / 255f,
                        _ => throw new NotSupportedException($"{attribute} format {format} is not supported.")
                    };
                }
            }
            return result;
        }
    }
}
