using System;
using System.Collections.Generic;
using System.Threading.Tasks;
using NUnit.Framework;

namespace LoogaSoft.NativeMemory.Tests
{
    public sealed class LoogaMemoryTests
    {
        private const string Owner = "Memory test";

        [Test]
        public void GrownArrayKeepsItsValuesAndTheNewOnesAreZero()
        {
            using var array = new LoogaArray<int>(Owner);
            array.Resize(3);
            array.AsSpan().Fill(7);

            array.Resize(5);

            Assert.That(array.AsSpan().ToArray(), Is.EqualTo(new[] { 7, 7, 7, 0, 0 }));
            array.Resize(2);
            Assert.That(array.AsSpan().ToArray(), Is.EqualTo(new[] { 7, 7 }));
        }

        [Test]
        public void AccessOutsideTheArrayThrows()
        {
            var array = new LoogaArray<int>(Owner);
            Assert.Throws<IndexOutOfRangeException>(() => _ = array[0]);
            array.Resize(3);
            Assert.Throws<IndexOutOfRangeException>(() => array[3] = 1);
            Assert.Throws<IndexOutOfRangeException>(() => _ = array[-1]);

            array.Dispose();

            Assert.That(array.Length, Is.Zero);
            Assert.Throws<IndexOutOfRangeException>(() => _ = array[0]);
        }

        [Test]
        public void ListWorksAsAScriptList()
        {
            using var list = new LoogaList<int>(Owner);
            for (int value = 0; value < 40; value++)
            {
                list.Add(value);
            }

            list.RemoveFirst(35);
            list.RemoveLast();
            list[1] = 7;

            Assert.That(list.AsSpan().ToArray(), Is.EqualTo(new[] { 35, 7, 37, 38 }));
            var target = new List<int> { 1 };
            list.AddTo(target);
            Assert.That(target, Is.EqualTo(new[] { 1, 35, 7, 37, 38 }));
            Assert.Throws<ArgumentOutOfRangeException>(() => _ = list[4]);
            Assert.Throws<ArgumentOutOfRangeException>(() => list.RemoveFirst(5));
            list.Clear();
            Assert.That(list.Count, Is.Zero);
            Assert.Throws<ArgumentOutOfRangeException>(() => list.RemoveLast());
        }

        [Test]
        public void ResizeAndDisposeGiveTheMemoryBack()
        {
            long bytes = LoogaMemory.Bytes;
            int count = LoogaMemory.Count;
            var array = new LoogaArray<long>(Owner);

            array.Resize(1000);
            array.Resize(2000);

            Assert.That(LoogaMemory.Bytes - bytes, Is.EqualTo(2000 * sizeof(long)));
            Assert.That(LoogaMemory.Count - count, Is.EqualTo(1));
            Assert.That(LoogaMemory.Describe(), Does.Contain(Owner));
            array.Dispose();
            array.Dispose();
            Assert.That(LoogaMemory.Bytes, Is.EqualTo(bytes));
            Assert.That(LoogaMemory.Count, Is.EqualTo(count));
        }

        [Test]
        public void BlocksOfTheScriptsBeforeAReloadAreFreedWithTheirOwner()
        {
            long bytes = LoogaMemory.Bytes;
            long registry = LoogaMemory.MakeLeftover(3 << 20, "Forgotten list");

            Assert.That(LoogaMemory.FreeLeftovers(registry), Is.EqualTo("Forgotten list 3.0 MB (1)"));
            Assert.That(LoogaMemory.Bytes, Is.EqualTo(bytes));
        }

        [Test]
        public void ThreadsCanUseItTogether()
        {
            long bytes = LoogaMemory.Bytes;

            Parallel.For(0, 64, item =>
            {
                for (int round = 0; round < 200; round++)
                {
                    using var array = new LoogaArray<int>(Owner);
                    array.Resize(1 + (item * 31 + round) % 500);
                    array[array.Length - 1] = item;
                }
            });

            Assert.That(LoogaMemory.Bytes, Is.EqualTo(bytes));
        }
    }
}
