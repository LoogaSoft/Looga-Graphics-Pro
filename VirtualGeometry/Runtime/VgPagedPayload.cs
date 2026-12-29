using System;
using System.IO;

namespace LoogaSoft.VirtualGeometry
{
    /// <summary>
    /// The payload of a player mesh whose streaming pages are in a page file (<see cref="VgPageFile"/>), as the Unreal
    /// Nanite streaming bulk data. The mesh data keeps its cluster records, attribute ranges and fields, but its payload
    /// streams are empty: this object holds the words of the resident pages (<see cref="VgPageStreamer"/> roots and
    /// groups without a coarser fallback), and the other pages are in the file.
    /// </summary>
    /// <remarks>
    /// A player build splits each mesh that streams (<see cref="Split"/>). The player rebuilds the page layout from the
    /// cluster records and compares it with <see cref="Signature"/>, so a page from the file always fits its slot. A mesh
    /// that does not stream reads all its pages once and gets its payload streams back (<see cref="Complete"/>).
    /// </remarks>
    public sealed class VgPagedPayload
    {
        /// <summary>The file name of the page file, in the page folder of the player (<see cref="VgPageFile.Folder"/>).</summary>
        public string File;

        /// <summary>The byte offset in the file of the first page that is not resident. The pages follow in order.</summary>
        public long FileOffset;

        /// <summary>The <see cref="VgPageLayout.Signature"/> of the layout that the build wrote.</summary>
        public uint Signature;

        /// <summary>The resident pages, ascending.</summary>
        public int[] ResidentPages = Array.Empty<int>();

        /// <summary>The words of the resident pages, one page after the other (<see cref="VgPage.Words"/> each).</summary>
        public uint[] ResidentWords = Array.Empty<uint>();

        /// <summary>
        /// The wind data of the mesh with each wind skeleton material of the scene (the renderer reads it from the finest
        /// payload, which a paged mesh does not hold in memory).
        /// </summary>
        public VgPagedWind[] Winds = Array.Empty<VgPagedWind>();

        /// <summary>
        /// The wind data of a material key with a grid of cells: the used skeleton element of each cell and the reach of
        /// each level. False when the build stored none.
        /// </summary>
        public bool TryGetWind(string key, int cells, out bool[] used, out UnityEngine.Vector4 reach)
        {
            foreach (VgPagedWind wind in Winds)
            {
                if (wind.Key != key || wind.Cells != cells || wind.Used.Length != (cells + 31) / 32) continue;

                used = new bool[cells];
                for (int cell = 0; cell < cells; cell++) used[cell] = (wind.Used[cell >> 5] >> (cell & 31) & 1u) != 0u;
                reach = wind.Reach;
                return true;
            }
            used = null;
            reach = default;
            return false;
        }

        /// <summary>
        /// The page layout of the mesh, rebuilt at load. Null until <see cref="TryCheckLayout"/> accepts it.
        /// </summary>
        public VgPageLayout Layout { get; private set; }

        private string _layoutFailure;

        // The page files whose header was checked (path, reason or null).
        private static readonly System.Collections.Generic.Dictionary<string, string> CheckedFiles = new();

        /// <summary>The path of the page file: <see cref="File"/> when it is rooted (tests), else the player path.</summary>
        public string FilePath => Path.IsPathRooted(File) ? File : VgPageFile.PlayerPath(File);

        /// <summary>
        /// Checks the layout (<see cref="TryCheckLayout"/>) and the header of the page file (once for each file). False
        /// and a reason when a page of the file cannot install.
        /// </summary>
        public bool TryCheck(VgMeshData data, out string reason)
        {
            if (!TryCheckLayout(data, out reason)) return false;

            string path = FilePath;
            if (!CheckedFiles.TryGetValue(path, out reason))
            {
                VgPageFile.TryCheckHeader(path, out reason);
                CheckedFiles[path] = reason;
            }
            return reason == null;
        }

        /// <summary>
        /// Reads all pages of the page file (a blocking read) and gives the data its payload streams back
        /// (<see cref="Complete(VgMeshData, Action{int, uint[]})"/>).
        /// </summary>
        public static void CompleteFromFile(VgMeshData data)
        {
            VgPagedPayload payload = data.Paged ?? throw new ArgumentException("The data is not paged.", nameof(data));
            if (!payload.TryCheck(data, out string reason)) throw new InvalidDataException("The mesh " + reason + ".");

            long[] offsets = payload.PageFileOffsets(payload.Layout);
            using var stream = new FileStream(payload.FilePath, FileMode.Open, FileAccess.Read, FileShare.Read);
            Complete(data, (page, words) =>
                VgPageFile.ReadPage(stream, offsets[page], words, payload.Layout.Pages[page].Words));
        }

        /// <summary>True when the page is in <see cref="ResidentWords"/>.</summary>
        public bool IsResident(int page)
        {
            return Array.BinarySearch(ResidentPages, page) >= 0;
        }

        /// <summary>
        /// Rebuilds the layout from the cluster records and checks it against the build. False and a reason when the
        /// layout or the resident words do not match: then no page of the file may install.
        /// </summary>
        public bool TryCheckLayout(VgMeshData data, out string reason)
        {
            reason = _layoutFailure;
            if (Layout != null) return true;
            if (reason != null) return false;

            VgPageLayout layout = VgPageLayout.Build(data);
            if (layout.Signature != Signature)
            {
                reason = _layoutFailure = "its page layout does not match the build";
                return false;
            }
            long words = 0;
            foreach (int page in ResidentPages)
            {
                if (page < 0 || page >= layout.Pages.Length)
                {
                    reason = _layoutFailure = "its resident pages do not match the build";
                    return false;
                }
                words += layout.Pages[page].Words;
            }
            if (words != ResidentWords.Length)
            {
                reason = _layoutFailure = "its resident words do not match the build";
                return false;
            }
            Layout = layout;
            return true;
        }

        /// <summary>
        /// Copies the words of a resident page of the layout (equal to the layout of the build) into the first
        /// <see cref="VgPage.Words"/> words of target.
        /// </summary>
        public void CopyResidentPage(VgPageLayout layout, int page, uint[] target)
        {
            int index = Array.BinarySearch(ResidentPages, page);
            if (index < 0) throw new InvalidOperationException($"Page {page} is not resident: it streams from the file.");

            int start = 0;
            for (int resident = 0; resident < index; resident++)
            {
                start += layout.Pages[ResidentPages[resident]].Words;
            }
            Array.Copy(ResidentWords, start, target, 0, layout.Pages[page].Words);
        }

        /// <summary>
        /// The byte offset in the page file of each page of the layout that is not resident, or -1 for a resident page.
        /// </summary>
        public long[] PageFileOffsets(VgPageLayout layout)
        {
            var offsets = new long[layout.Pages.Length];
            long offset = FileOffset;
            for (int page = 0; page < offsets.Length; page++)
            {
                if (IsResident(page))
                {
                    offsets[page] = -1;
                    continue;
                }
                offsets[page] = offset;
                offset += layout.Pages[page].Words * 4L;
            }
            return offsets;
        }

        /// <summary>
        /// Splits full data for a player build: the result has empty payload streams and this payload. writePage gets
        /// the words of each page that is not resident, in page order (the caller appends them to the page file at
        /// fileOffset).
        /// </summary>
        public static VgMeshData Split(VgMeshData data, VgPageLayout layout, bool[] residentPages, string file,
            long fileOffset, Action<uint[], int> writePage)
        {
            if (data == null) throw new ArgumentNullException(nameof(data));
            if (data.Paged != null) throw new ArgumentException("The data is already paged.", nameof(data));

            int residentCount = 0;
            long residentWords = 0;
            for (int page = 0; page < layout.Pages.Length; page++)
            {
                if (!residentPages[page]) continue;

                residentCount++;
                residentWords += layout.Pages[page].Words;
            }
            var payload = new VgPagedPayload
            {
                File = file,
                FileOffset = fileOffset,
                Signature = layout.Signature,
                ResidentPages = new int[residentCount],
                ResidentWords = new uint[residentWords]
            };
            var words = new uint[VgPageLayout.PageWords];
            int next = 0;
            int cursor = 0;
            for (int page = 0; page < layout.Pages.Length; page++)
            {
                int count = layout.Pages[page].Words;
                if (words.Length < count) words = new uint[count];
                layout.WritePage(data, page, words);
                if (residentPages[page])
                {
                    payload.ResidentPages[next++] = page;
                    Array.Copy(words, 0, payload.ResidentWords, cursor, count);
                    cursor += count;
                }
                else
                {
                    writePage(words, count);
                }
            }

            VgMeshData paged = data.ShallowCopy();
            paged.Positions = VgWords.Empty;
            paged.Attributes = VgWords.Empty;
            paged.Triangles = VgWords.Empty;
            paged.Paged = payload;
            payload.Layout = layout;
            return paged;
        }

        /// <summary>
        /// Gives paged data its payload streams back from all its pages (readPage fills the words of a page that is not
        /// resident), for a mesh that does not stream. The data then holds full streams, the cluster records point into
        /// them, and <see cref="VgMeshData.Paged"/> is null.
        /// </summary>
        /// <exception cref="InvalidDataException">The rebuilt data is damaged.</exception>
        public static void Complete(VgMeshData data, Action<int, uint[]> readPage)
        {
            VgPagedPayload payload = data.Paged ?? throw new ArgumentException("The data is not paged.", nameof(data));
            if (!payload.TryCheckLayout(data, out string reason)) throw new InvalidDataException("The mesh " + reason + ".");

            VgPageLayout layout = payload.Layout;
            VgCluster[] clusters = (VgCluster[])data.Clusters.Clone();
            long positions = 0;
            long attributes = 0;
            long triangles = 0;
            foreach (VgCluster cluster in clusters)
            {
                positions += VgPageLayout.PositionWords(cluster);
                attributes += VgPageLayout.AttributeWords(cluster);
                triangles += VgPageLayout.TriangleWords(cluster);
            }
            var positionStream = new VgWords(checked((int)positions));
            var attributeStream = new VgWords(checked((int)attributes));
            var triangleStream = new VgWords(checked((int)triangles));
            int positionCursor = 0;
            int attributeCursor = 0;
            int triangleCursor = 0;
            var words = new uint[VgPageLayout.PageWords];
            for (int page = 0; page < layout.Pages.Length; page++)
            {
                VgPage source = layout.Pages[page];
                if (words.Length < source.Words) words = new uint[source.Words];
                if (payload.IsResident(page))
                {
                    payload.CopyResidentPage(layout, page, words);
                }
                else
                {
                    readPage(page, words);
                }
                foreach (int index in source.Clusters)
                {
                    VgCluster cluster = clusters[index];
                    int count = VgPageLayout.PositionWords(cluster);
                    words.AsSpan(layout.PositionOffsets[index], count).CopyTo(positionStream.AsSpan(positionCursor, count));
                    // A cluster without positions keeps the word: a voxel cluster keeps its voxel steps there.
                    if (count > 0) cluster.PositionStart = (uint)positionCursor;
                    positionCursor += count;
                    count = VgPageLayout.AttributeWords(cluster);
                    words.AsSpan(layout.AttributeOffsets[index], count).CopyTo(attributeStream.AsSpan(attributeCursor, count));
                    cluster.AttributeStart = (uint)attributeCursor;
                    attributeCursor += count;
                    count = VgPageLayout.TriangleWords(cluster);
                    words.AsSpan(layout.TriangleOffsets[index], count).CopyTo(triangleStream.AsSpan(triangleCursor, count));
                    cluster.TriangleStart = (uint)triangleCursor;
                    triangleCursor += count;
                    clusters[index] = cluster;
                }
            }

            var complete = data.ShallowCopy();
            complete.Clusters = clusters;
            complete.Positions = positionStream;
            complete.Attributes = attributeStream;
            complete.Triangles = triangleStream;
            complete.Paged = null;
            string damage = complete.FindDamage();
            if (damage != null) throw new InvalidDataException("The rebuilt virtual geometry data is damaged: " + damage + ".");

            data.Clusters = clusters;
            data.Positions = positionStream;
            data.Attributes = attributeStream;
            data.Triangles = triangleStream;
            data.Paged = null;
        }
    }

    /// <summary>The wind data of a paged mesh with one wind skeleton material (<see cref="VgPagedPayload.Winds"/>).</summary>
    public sealed class VgPagedWind
    {
        /// <summary>The material key (the renderer's wind source key: name and skeleton grid).</summary>
        public string Key;

        /// <summary>The cells of the skeleton grid.</summary>
        public int Cells;

        /// <summary>One bit for each cell: a vertex uses its skeleton element.</summary>
        public uint[] Used;

        /// <summary>The reach of each bone level, in object meters.</summary>
        public UnityEngine.Vector4 Reach;

        /// <summary>Wind data with one flag for each cell (packed into <see cref="Used"/>).</summary>
        public static VgPagedWind Create(string key, bool[] used, UnityEngine.Vector4 reach)
        {
            var bits = new uint[(used.Length + 31) / 32];
            for (int cell = 0; cell < used.Length; cell++)
            {
                if (used[cell]) bits[cell >> 5] |= 1u << (cell & 31);
            }
            return new VgPagedWind { Key = key, Cells = used.Length, Used = bits, Reach = reach };
        }
    }
}
