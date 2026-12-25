using System;
using System.Runtime.InteropServices;

namespace LoogaSoft.Shadows
{
    /// <summary>
    /// The rows of the page masks: one bit for each page column of the toroidal table
    /// (<see cref="LoogaShadowPageStatistics.TableSize"/> columns). A GPU buffer holds each row as two words, the low
    /// columns first (LoogaShadowPageRects.hlsl).
    /// </summary>
    internal static class LoogaShadowPageRows
    {
        private const int Columns = LoogaShadowPageStatistics.TableSize;

        /// <summary>The bits 0 to count - 1.</summary>
        public static ulong LowBits(int count) => count >= Columns ? ulong.MaxValue : (1ul << Math.Max(count, 0)) - 1ul;

        /// <summary>The bits of the global columns first to first + count - 1 (toroidal).</summary>
        public static ulong Range(int first, int count) => RotateLeft(LowBits(count), first);

        /// <summary>Window columns to table columns. shift: the first global column of the window.</summary>
        public static ulong RotateLeft(ulong row, int shift)
        {
            shift &= Columns - 1;
            return shift == 0 ? row : (row << shift) | (row >> (Columns - shift));
        }

        /// <summary>Table columns to window columns. shift: the first global column of the window.</summary>
        public static ulong RotateRight(ulong row, int shift) => RotateLeft(row, -shift);

        /// <summary>The rows in an array of mask words.</summary>
        public static Span<ulong> Of(uint[] words) => MemoryMarshal.Cast<uint, ulong>(words.AsSpan());
    }
}
