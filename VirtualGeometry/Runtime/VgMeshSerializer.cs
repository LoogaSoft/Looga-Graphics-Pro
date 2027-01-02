using System;
using System.Buffers;
using System.IO;
using System.Runtime.InteropServices;
using Unity.Collections;
using UnityEngine;

namespace LoogaSoft.VirtualGeometry
{
    /// <summary>
    /// Writes and reads <see cref="VgMeshData"/> as bytes: a header with a magic word and the format version, then the
    /// fields and streams in little-endian order. <see cref="VgMeshAsset"/> and generator cache files use this format.
    /// </summary>
    public static class VgMeshSerializer
    {
        // "LVGM" in little-endian order.
        private const uint Magic = 0x4D47564C;
        private const int ReadBlock = 1 << 20;
        private const int WriteBlock = 1 << 16;

        /// <summary>Writes the data to bytes.</summary>
        public static byte[] Write(VgMeshData data)
        {
            if (data == null) throw new ArgumentNullException(nameof(data));

            using var stream = new MemoryStream((int)Math.Min(int.MaxValue, data.ByteSize + 1024));
            using (var writer = new BinaryWriter(stream))
            {
                Write(writer, data);
            }
            return stream.ToArray();
        }

        /// <summary>Writes the data to a writer, for example inside a larger cache file.</summary>
        public static void Write(BinaryWriter writer, VgMeshData data)
        {
            writer.Write(Magic);
            // Data without bricks keeps the first version and data without opaque leaf slots the brick version, so
            // readers of those versions still read it. Paged player data has its own version.
            int version = data.Paged != null ? VgMeshData.PagedFormatVersion :
                data.OpaqueLeafSlots != 0 ? VgMeshData.OpaqueLeafFormatVersion :
                data.HasBricks ? VgMeshData.BrickFormatVersion : VgMeshData.FormatVersion;
            writer.Write(version);
            writer.Write(data.SourceHash.ToString());
            writer.Write(data.SourceTriangles);
            writer.Write(data.LevelCount);
            writer.Write(data.MaterialCount);
            if (version >= VgMeshData.OpaqueLeafFormatVersion) writer.Write(data.OpaqueLeafSlots);
            writer.Write(data.PositionStep);
            WriteVector(writer, data.Bounds.center);
            WriteVector(writer, data.Bounds.extents);
            WriteVector(writer, data.Sphere);
            writer.Write(data.ComponentCount);
            writer.Write(data.RangeStride);
            writer.Write(data.Fields.Length);
            foreach (VgVertexField field in data.Fields)
            {
                writer.Write((byte)field.Channel);
                writer.Write((byte)field.Encoding);
                writer.Write(field.Components);
                writer.Write(field.Precision);
            }
            writer.Write(data.Clusters.Length);
            writer.Write(MemoryMarshal.AsBytes(data.Clusters.AsSpan()));
            WriteWords(writer, data.Positions);
            WriteWords(writer, data.Attributes);
            WriteWords(writer, data.AttributeRanges);
            WriteWords(writer, data.Triangles);
            if (version == VgMeshData.PagedFormatVersion) WritePaged(writer, data.Paged);
        }

        /// <summary>Reads data that <see cref="Write(VgMeshData)"/> wrote.</summary>
        /// <exception cref="InvalidDataException">
        /// The bytes are not virtual geometry data of a supported format version.
        /// </exception>
        public static VgMeshData Read(byte[] bytes)
        {
            if (bytes == null) throw new ArgumentNullException(nameof(bytes));

            using var reader = new BinaryReader(new MemoryStream(bytes, false));
            return Read(reader);
        }

        // The source hash at the start of the data, or an empty hash for other bytes.
        internal static Hash128 ReadSourceHash(BinaryReader reader)
        {
            if (reader.BaseStream.Length < 9 || reader.ReadUInt32() != Magic) return default;

            reader.ReadInt32();
            return Hash128.Parse(reader.ReadString());
        }

        /// <summary>Reads data from a reader, for example inside a larger cache file.</summary>
        /// <exception cref="InvalidDataException">
        /// The bytes are not virtual geometry data of a supported format version.
        /// </exception>
        public static VgMeshData Read(BinaryReader reader)
        {
            return Read(reader, out long _);
        }

        // oldClusters: where the cluster records start in the stream when this call had to find their edge lengths
        // (VgClusterEdges), else -1.
        internal static VgMeshData Read(BinaryReader reader, out long oldClusters)
        {
            oldClusters = -1;
            try
            {
                if (reader.ReadUInt32() != Magic) throw new InvalidDataException("The data is not virtual geometry.");

                int version = reader.ReadInt32();
                // Formats 2 to 4 (power-of-two voxel edges, older brick layouts) are not read: their bricks build again.
                if (version != VgMeshData.FormatVersion && version != VgMeshData.BrickFormatVersion &&
                    version != VgMeshData.OpaqueLeafFormatVersion && version != VgMeshData.PagedFormatVersion)
                {
                    throw new InvalidDataException($"Virtual geometry format {version} is not supported (expected " +
                        $"{VgMeshData.FormatVersion}, {VgMeshData.BrickFormatVersion}, " +
                        $"{VgMeshData.OpaqueLeafFormatVersion} or {VgMeshData.PagedFormatVersion}).");
                }
                var data = new VgMeshData
                {
                    SourceHash = Hash128.Parse(reader.ReadString()),
                    SourceTriangles = reader.ReadInt32(),
                    LevelCount = reader.ReadInt32(),
                    MaterialCount = reader.ReadInt32()
                };
                if (version >= VgMeshData.OpaqueLeafFormatVersion) data.OpaqueLeafSlots = reader.ReadUInt32();
                data.PositionStep = reader.ReadSingle();
                Vector3 center = ReadVector(reader);
                Vector3 extents = ReadVector(reader);
                data.Bounds = new Bounds(center, extents * 2f);
                data.Sphere = ReadVector(reader);
                data.ComponentCount = reader.ReadInt32();
                data.RangeStride = reader.ReadInt32();
                data.Fields = new VgVertexField[ReadCount(reader, 64)];
                for (int index = 0; index < data.Fields.Length; index++)
                {
                    data.Fields[index] = new VgVertexField
                    {
                        Channel = (VgVertexChannel)reader.ReadByte(),
                        Encoding = (VgAttributeEncoding)reader.ReadByte(),
                        Components = reader.ReadByte(),
                        Precision = reader.ReadSByte()
                    };
                }
                // The record count comes before the records.
                long clusterStart = reader.BaseStream.Position + sizeof(int);
                data.Clusters = ReadClusters(reader);
                data.Positions = ReadWords(reader);
                data.Attributes = ReadWords(reader);
                data.AttributeRanges = ReadWords(reader);
                data.Triangles = ReadWords(reader);
                if (version == VgMeshData.PagedFormatVersion) data.Paged = ReadPaged(reader);
                string damage = data.FindDamage();
                if (damage == null && version == VgMeshData.FormatVersion && data.HasBricks)
                {
                    damage = "voxel bricks in data of format " + version;
                }
                if (damage != null)
                {
                    throw new InvalidDataException("The virtual geometry data is damaged: " + damage + ".");
                }
                if (VgClusterEdges.IsMissing(data))
                {
                    VgClusterEdges.Fill(data);
                    oldClusters = clusterStart;
                }
                return data;
            }
            catch (EndOfStreamException exception)
            {
                throw new InvalidDataException("The virtual geometry data is truncated.", exception);
            }
            catch (IndexOutOfRangeException exception)
            {
                // A cluster whose vertices or triangles are outside the streams (VgClusterEdges).
                throw new InvalidDataException("The virtual geometry data is damaged.", exception);
            }
        }

        /// <summary>
        /// Writes the cluster records at a position of a stream that <see cref="Write(BinaryWriter, VgMeshData)"/> wrote.
        /// </summary>
        internal static void WriteClusters(Stream stream, long start, VgClusters clusters)
        {
            stream.Position = start;
            Span<byte> bytes = MemoryMarshal.AsBytes(clusters.AsSpan());
            byte[] block = ArrayPool<byte>.Shared.Rent(WriteBlock);
            for (int offset = 0; offset < bytes.Length; offset += WriteBlock)
            {
                int count = Math.Min(WriteBlock, bytes.Length - offset);
                bytes.Slice(offset, count).CopyTo(block);
                stream.Write(block, 0, count);
            }
            ArrayPool<byte>.Shared.Return(block);
        }

        #region Helpers
        private static void WritePaged(BinaryWriter writer, VgPagedPayload paged)
        {
            writer.Write(paged.File ?? string.Empty);
            writer.Write(paged.FileOffset);
            writer.Write(paged.Signature);
            WriteArray(writer, paged.ResidentPages);
            WriteArray(writer, paged.ResidentWords);
            writer.Write(paged.Winds.Length);
            foreach (VgPagedWind wind in paged.Winds)
            {
                writer.Write(wind.Key);
                writer.Write(wind.Cells);
                WriteArray(writer, wind.Used);
                WriteVector(writer, wind.Reach);
            }
        }

        // Paged data has empty payload streams: the pages hold the payload.
        private static VgPagedPayload ReadPaged(BinaryReader reader)
        {
            var paged = new VgPagedPayload
            {
                File = reader.ReadString(),
                FileOffset = reader.ReadInt64(),
                Signature = reader.ReadUInt32(),
                ResidentPages = ReadArray<int>(reader),
                ResidentWords = ReadArray<uint>(reader)
            };
            if (paged.FileOffset < 0) throw new InvalidDataException("The virtual geometry data is damaged.");

            paged.Winds = new VgPagedWind[ReadCount(reader, 4096)];
            for (int index = 0; index < paged.Winds.Length; index++)
            {
                paged.Winds[index] = new VgPagedWind
                {
                    Key = reader.ReadString(),
                    Cells = reader.ReadInt32(),
                    Used = ReadArray<uint>(reader),
                    Reach = ReadVector(reader)
                };
            }

            return paged;
        }

        private static void WriteVector(BinaryWriter writer, Vector4 value)
        {
            writer.Write(value.x);
            writer.Write(value.y);
            writer.Write(value.z);
            writer.Write(value.w);
        }

        private static Vector4 ReadVector(BinaryReader reader)
        {
            return new Vector4(reader.ReadSingle(), reader.ReadSingle(), reader.ReadSingle(), reader.ReadSingle());
        }

        private static void WriteArray<T>(BinaryWriter writer, T[] array) where T : unmanaged
        {
            writer.Write(array.Length);
            writer.Write(MemoryMarshal.AsBytes(array.AsSpan()));
        }

        private static void WriteWords(BinaryWriter writer, VgWords words)
        {
            writer.Write(words.Length);
            writer.Write(MemoryMarshal.AsBytes(words.AsSpan()));
        }

        private static T[] ReadArray<T>(BinaryReader reader) where T : unmanaged
        {
            int size = Marshal.SizeOf<T>();
            long remaining = reader.BaseStream.Length - reader.BaseStream.Position;
            var array = new T[ReadCount(reader, remaining / size)];
            ReadBytes(reader, MemoryMarshal.AsBytes(array.AsSpan()));
            return array;
        }

        private static VgClusters ReadClusters(BinaryReader reader)
        {
            long remaining = reader.BaseStream.Length - reader.BaseStream.Position;
            var clusters = new VgClusters(ReadCount(reader, remaining / VgCluster.Stride));
            ReadBytes(reader, MemoryMarshal.AsBytes(clusters.AsSpan()));
            return clusters;
        }

        private static VgWords ReadWords(BinaryReader reader)
        {
            long remaining = reader.BaseStream.Length - reader.BaseStream.Position;
            var words = new VgWords(ReadCount(reader, remaining / sizeof(uint)), NativeArrayOptions.UninitializedMemory);
            ReadBytes(reader, MemoryMarshal.AsBytes(words.AsSpan()));
            return words;
        }

        // In blocks, so a file reader needs no second copy of a large array.
        private static void ReadBytes(BinaryReader reader, Span<byte> bytes)
        {
            for (int offset = 0; offset < bytes.Length;)
            {
                int read = reader.Read(bytes.Slice(offset, Math.Min(ReadBlock, bytes.Length - offset)));
                if (read <= 0) throw new InvalidDataException("The virtual geometry data is truncated.");

                offset += read;
            }
        }

        // A count that cannot be larger than the data that is left, so damaged bytes do not allocate huge arrays.
        private static int ReadCount(BinaryReader reader, long largest)
        {
            int count = reader.ReadInt32();
            if (count < 0 || count > largest) throw new InvalidDataException("The virtual geometry data is damaged.");

            return count;
        }
        #endregion
    }
}
