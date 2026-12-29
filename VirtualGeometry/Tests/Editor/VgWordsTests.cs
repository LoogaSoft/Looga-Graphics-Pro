using System;
using NUnit.Framework;

namespace LoogaSoft.VirtualGeometry.Tests
{
    public sealed class VgWordsTests
    {
        [Test]
        public void NewWordsAreZero()
        {
            using var words = new VgWords(5);

            Assert.That(words, Is.EqualTo(new uint[5]));
        }

        [Test]
        public void ArrayIsCopied()
        {
            uint[] source = { 1u, 2u, 3u };
            VgWords words = source;
            source[0] = 9u;
            words[2] |= 4u;

            Assert.That(words, Is.EqualTo(new[] { 1u, 2u, 7u }));
            Assert.That(words.AsNativeArray().ToArray(), Is.EqualTo(new[] { 1u, 2u, 7u }), "native array");
            Assert.That(words.AsSpan(1, 2).ToArray(), Is.EqualTo(new[] { 2u, 7u }), "span");
        }

        [Test]
        public void BitsAreReadAcrossWords()
        {
            VgWords words = new[] { 0xA0000001u, 0x0000000Bu };
            long bit = 28;

            Assert.That(words.ReadBits(ref bit, 0), Is.Zero);
            Assert.That(words.ReadBits(ref bit, 8), Is.EqualTo(0xBAu));
            Assert.That(bit, Is.EqualTo(36));
            Assert.That(words.ReadBits(ref bit, 28), Is.Zero);
            Assert.Throws<IndexOutOfRangeException>(() => words.ReadBits(ref bit, 1));

            bit = 32;
            Assert.That(words.ReadBits(ref bit, 32), Is.EqualTo(0x0000000Bu));
        }

        [Test]
        public void AccessOutsideTheWordsThrows()
        {
            var words = new VgWords(3);

            Assert.Throws<IndexOutOfRangeException>(() => words[3] = 1u);
            Assert.Throws<IndexOutOfRangeException>(() => _ = words[-1]);
            Assert.Throws<IndexOutOfRangeException>(() => words.AsSpan(2, 2));

            words.Dispose();

            Assert.That(words.Length, Is.Zero);
            Assert.Throws<IndexOutOfRangeException>(() => _ = words[0]);
        }
    }
}
