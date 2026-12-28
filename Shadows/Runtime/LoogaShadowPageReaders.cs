using System;
using System.Collections.Generic;
using UnityEngine;

namespace LoogaSoft.Shadows
{
    /// <summary>
    /// The systems that read the shadow pages of a camera for something that is not an opaque surface, such as fog. While Looga Sun
    /// Rays draws the shadows of a camera and no system reads its pages, Looga Shadows does not draw the pages.
    /// </summary>
    public static class LoogaShadowPageReaders
    {
        private static readonly List<Func<Camera, bool>> s_Readers = new();

        /// <summary>Adds a system. reads: true when the system reads the pages of this camera in the frame that starts.</summary>
        public static void Add(Func<Camera, bool> reads)
        {
            if (reads == null) throw new ArgumentNullException(nameof(reads));
            if (!s_Readers.Contains(reads))
            {
                s_Readers.Add(reads);
            }
        }

        internal static bool Any(Camera camera)
        {
            foreach (Func<Camera, bool> reads in s_Readers)
            {
                if (reads(camera)) return true;
            }
            return false;
        }
    }
}
