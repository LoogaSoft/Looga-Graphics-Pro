using System;
using System.Collections.Generic;
using System.IO;
using NUnit.Framework;

namespace LoogaSoft.VirtualGeometry.Tests
{
    // Paged player data (stage S4): a player build splits a mesh into resident data and a page file, and the player
    // gets the same pages back from both.
    public sealed class VgPagedPayloadTests
    {
        private readonly List<string> _files = new();

        private static IEnumerable<string> Meshes => new[] { "rock", "crown" };

        private static VgMeshData Mesh(string name) => name == "rock" ? VgPageLayoutTests.Rock : VgPageLayoutTests.Crown;

        [TearDown]
        public void DeleteFiles()
        {
            foreach (string file in _files)
            {
                if (File.Exists(file)) File.Delete(file);
            }
            _files.Clear();
        }

        [Test]
        public void TheRockHasStreamingPages()
        {
            VgPageLayout layout = VgPageLayout.Build(VgPageLayoutTests.Rock);
            Assert.That(VgPageStreamer.CanStream(VgPageLayoutTests.Rock, layout), "the rock can stream");
        }

        [TestCaseSource(nameof(Meshes))]
        public void EveryPageComesBackFromTheEntryAndTheFile(string name)
        {
            VgMeshData data = Mesh(name);
            VgMeshData paged = ReadEntry(Split(data, out VgPageLayout layout, out bool[] resident));
            Assert.That(paged.Positions.Length + paged.Attributes.Length + paged.Triangles.Length, Is.Zero,
                "payload streams of the entry");
            Assert.That(paged.Paged.TryCheck(paged, out string reason), reason);
            VgPageLayout loaded = paged.Paged.Layout;
            Assert.That(loaded.Signature, Is.EqualTo(layout.Signature), "signature of the rebuilt layout");

            long[] offsets = paged.Paged.PageFileOffsets(loaded);
            using var stream = new FileStream(paged.Paged.FilePath, FileMode.Open, FileAccess.Read);
            for (int page = 0; page < layout.Pages.Length; page++)
            {
                uint[] expected = layout.WritePage(data, page);
                var words = new uint[expected.Length];
                if (resident[page])
                {
                    loaded.WritePage(paged, page, words);
                    Assert.That(offsets[page], Is.EqualTo(-1), $"file offset of resident page {page}");
                }
                else
                {
                    Assert.Throws<InvalidOperationException>(() => loaded.WritePage(paged, page, words),
                        $"page {page} is only in the file");
                    VgPageFile.ReadPage(stream, offsets[page], words, words.Length);
                }
                Assert.That(words, Is.EqualTo(expected), $"words of page {page}");
            }
        }

        [TestCaseSource(nameof(Meshes))]
        public void ACompletedMeshHasTheOriginalPayload(string name)
        {
            VgMeshData data = Mesh(name);
            VgMeshData paged = ReadEntry(Split(data, out VgPageLayout layout, out _));
            VgPagedPayload.CompleteFromFile(paged);
            Assert.That(paged.Paged, Is.Null, "paged after completion");
            Assert.That(paged.FindDamage(), Is.Null, "damage of the completed data");
            for (int page = 0; page < layout.Pages.Length; page++)
            {
                Assert.That(layout.WritePage(paged, page), Is.EqualTo(layout.WritePage(data, page)), $"page {page}");
            }
        }

        [Test]
        public void AnEntryOfAnotherLayoutIsRefused()
        {
            VgMeshData paged = Split(VgPageLayoutTests.Rock, out _, out _);
            paged.Paged.Signature ^= 1u;
            VgMeshData read = ReadEntry(paged);
            Assert.That(read.Paged.TryCheck(read, out string reason), Is.False, "check of a changed signature");
            Assert.That(reason, Does.Contain("layout"));
            Assert.Throws<InvalidDataException>(() => VgPagedPayload.CompleteFromFile(read));
        }

        [Test]
        public void AMissingPageFileIsRefused()
        {
            VgMeshData paged = ReadEntry(Split(VgPageLayoutTests.Rock, out _, out _));
            File.Delete(paged.Paged.File);
            Assert.That(paged.Paged.TryCheck(paged, out string reason), Is.False, "check without the file");
            Assert.That(reason, Is.Not.Null);
        }

        [Test]
        public void ThePagedEntryKeepsItsFormat()
        {
            VgMeshData paged = Split(VgPageLayoutTests.Rock, out _, out _);
            byte[] bytes = VgMeshSerializer.Write(paged);
            Assert.That(BitConverter.ToInt32(bytes, 4), Is.EqualTo(VgMeshData.PagedFormatVersion), "format version");
            VgMeshData read = VgMeshSerializer.Read(bytes);
            Assert.That(read.Paged.File, Is.EqualTo(paged.Paged.File));
            Assert.That(read.Paged.FileOffset, Is.EqualTo(paged.Paged.FileOffset));
            Assert.That(read.Paged.Signature, Is.EqualTo(paged.Paged.Signature));
            Assert.That(read.Paged.ResidentPages, Is.EqualTo(paged.Paged.ResidentPages));
            Assert.That(read.Paged.ResidentWords, Is.EqualTo(paged.Paged.ResidentWords));
            Assert.That(read.Clusters.Length, Is.EqualTo(paged.Clusters.Length));
            Assert.That(read.OpaqueLeafSlots, Is.EqualTo(paged.OpaqueLeafSlots));
        }

        // Splits the data into a paged copy and a temporary page file (rooted path). The pages start after a gap of one
        // page, as a second mesh of the same file.
        private VgMeshData Split(VgMeshData data, out VgPageLayout layout, out bool[] resident)
        {
            layout = VgPageLayout.Build(data);
            Assume.That(VgPageStreamer.CanStream(data, layout), "the mesh can stream");
            resident = VgPageStreamer.ResidentPages(layout);
            string path = Path.Combine(Path.GetTempPath(), "LoogaVgPagedTest_" + Guid.NewGuid().ToString("N") +
                VgPageFile.Extension);
            _files.Add(path);
            using var writer = new VgPageFile.Writer(path);
            writer.Append(new uint[VgPageLayout.PageWords], VgPageLayout.PageWords);
            return VgPagedPayload.Split(data, layout, resident, path, writer.Position, writer.Append);
        }

        private static VgMeshData ReadEntry(VgMeshData paged)
        {
            return VgMeshSerializer.Read(VgMeshSerializer.Write(paged));
        }
    }
}
