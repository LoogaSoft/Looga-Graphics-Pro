using System;
using System.IO;
using System.Runtime.InteropServices;
using UnityEngine;

namespace LoogaSoft.VirtualGeometry
{
    /// <summary>
    /// The page file of the paged meshes of a player scene, as the Unreal Nanite streaming bulk data: a header, then the
    /// words of the streaming pages of each mesh (<see cref="VgPagedPayload"/>), in page order, without compression.
    /// The player reads pages from it asynchronously; the file is in <see cref="Folder"/> of the streaming assets.
    /// </summary>
    public static class VgPageFile
    {
        /// <summary>The folder of the page files in the streaming assets of a player.</summary>
        public const string Folder = "LoogaVirtualGeometry";

        /// <summary>The file name extension of a page file.</summary>
        public const string Extension = ".vgpages";

        /// <summary>The bytes of the header. The pages start after it.</summary>
        public const int HeaderBytes = 16;

        // "LVGP" in little-endian order.
        private const uint Magic = 0x5047564C;
        private const int Version = 1;

        /// <summary>The path of a page file of the player.</summary>
        public static string PlayerPath(string file)
        {
            return Path.Combine(Application.streamingAssetsPath, Folder, file);
        }

        /// <summary>
        /// Checks the header of a page file. False and a reason when the file is missing, too short or of another
        /// format.
        /// </summary>
        public static bool TryCheckHeader(string path, out string reason)
        {
            reason = null;
            try
            {
                using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read);
                using var reader = new BinaryReader(stream);
                if (stream.Length < HeaderBytes || reader.ReadUInt32() != Magic || reader.ReadInt32() != Version)
                {
                    reason = $"'{path}' is not a virtual geometry page file of version {Version}";
                    return false;
                }
                return true;
            }
            catch (IOException exception)
            {
                reason = $"'{path}' cannot be read: {exception.Message}";
                return false;
            }
            catch (UnauthorizedAccessException exception)
            {
                reason = $"'{path}' cannot be read: {exception.Message}";
                return false;
            }
        }

        /// <summary>Reads the words of one page at a byte offset into the first words of target (a blocking read).</summary>
        public static void ReadPage(FileStream stream, long offset, uint[] target, int words)
        {
            Span<byte> bytes = MemoryMarshal.AsBytes(target.AsSpan(0, words));
            stream.Position = offset;
            int read = 0;
            while (read < bytes.Length)
            {
                int count = stream.Read(bytes.Slice(read));
                if (count <= 0) throw new InvalidDataException("The virtual geometry page file is truncated.");

                read += count;
            }
        }

        /// <summary>Writes a page file: the header, then pages appended in order.</summary>
        public sealed class Writer : IDisposable
        {
            private readonly FileStream _stream;

            /// <summary>Creates the file at the path (an existing file is replaced) and writes the header.</summary>
            public Writer(string path)
            {
                Directory.CreateDirectory(Path.GetDirectoryName(path) ?? ".");
                _stream = new FileStream(path, FileMode.Create, FileAccess.Write, FileShare.None);
                using var header = new BinaryWriter(_stream, System.Text.Encoding.UTF8, true);
                header.Write(Magic);
                header.Write(Version);
                header.Write(0L);
            }

            /// <summary>The byte offset of the next page.</summary>
            public long Position => _stream.Position;

            /// <summary>Appends the first count words of a page.</summary>
            public void Append(uint[] words, int count)
            {
                _stream.Write(MemoryMarshal.AsBytes(words.AsSpan(0, count)));
            }

            /// <summary>Closes the file.</summary>
            public void Dispose()
            {
                _stream.Dispose();
            }
        }
    }
}
