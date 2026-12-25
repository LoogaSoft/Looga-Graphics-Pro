using UnityEngine;

namespace LoogaSoft.Shadows
{
    /// <summary>
    /// The reach of the doubling shadow levels: the part of its window in which a level serves receivers. Farther receivers take
    /// the next coarser level (LoogaShadowClipmapLevels.hlsl). A reach of one half saves about three quarters of the pages and gives
    /// the texels of a level resolution of one half. The reach has whole steps, so small changes do not move the levels.
    /// Two causes shorten it: a picture with fewer pixels cannot show the texels (<see cref="GetPictureSteps"/>), and a page pool
    /// that is too small (<see cref="Pressure"/>), as the resolution bias of the virtual shadow maps in Unreal.
    /// </summary>
    internal static class LoogaShadowReach
    {
        /// <summary>The steps of one halving.</summary>
        internal const int StepsPerHalving = 8;

        // The shortest reach is one eighth.
        private const int MaximumSteps = 3 * StepsPerHalving;

        // The texel of a level where its receivers begin, in pixels of the picture. With 8,192 texels and a field of view of 60 degrees,
        // a picture of 2,160 lines keeps the whole window.
        private const float NearestTexelPixels = 0.75f;

        internal static float FromSteps(int steps)
        {
            return Mathf.Pow(2f, -Mathf.Clamp(steps, 0, MaximumSteps) / (float)StepsPerHalving);
        }

        /// <summary>
        /// The steps for a picture. pixelsPerRadian: the target height over 2 tan(fov / 2). resolution: the texels of a level.
        /// </summary>
        internal static int GetPictureSteps(float pixelsPerRadian, int resolution)
        {
            // The receivers of a level begin at half its reach, a quarter of its window from the center.
            float reach = 4f * Mathf.Max(pixelsPerRadian, 1f) / (Mathf.Max(resolution, 1) * NearestTexelPixels);
            return reach >= 1f ? 0 : Mathf.Clamp(Mathf.FloorToInt(-Mathf.Log(reach, 2f) * StepsPerHalving), 0, MaximumSteps);
        }

        /// <summary>
        /// The steps that make the pages of one camera fit its pool, as Unreal's page pool load factor
        /// (r.Shadow.Virtual.DynamicRes.MaxPagePoolLoadFactor 0.85). Over <see cref="LoadFactor"/> of the pool the steps grow by
        /// one for each feedback (about 9 % of the texels a time), so the picture does not jump and no page is denied. Over the
        /// whole pool they grow at once. They go back one step at a time, only when the pages would stay under
        /// <see cref="Relaxed"/> for a while, so the levels do not move back and forth.
        /// </summary>
        internal sealed class Pressure
        {
            // Over this share of the pool the reach shortens step by step.
            internal const float LoadFactor = 0.85f;
            // After a change at a full pool the pages take this share of the pool or less.
            private const float Target = 0.78f;
            // A step back must leave this share (under the load factor, with room for one step).
            internal const float Relaxed = 0.70f;
            private const int RelaxFrames = 120;
            private const int MaximumRelaxSteps = 1;

            private int _changeFrame = -1;
            private int _tightFrame;

            public int Steps { get; private set; }

            public void Reset() => Steps = 0;

            /// <summary>
            /// Takes the pages that an earlier frame needed. currentFrame: the last frame with the old steps. Returns true when the
            /// steps changed.
            /// </summary>
            public bool Update(int frame, int currentFrame, int neededPages, int poolPages)
            {
                // The feedback of a frame from before the last change says nothing about the new reach.
                if (frame <= _changeFrame || poolPages <= 0) return false;

                if (neededPages > poolPages)
                {
                    _tightFrame = frame;
                    if (Steps >= MaximumSteps) return false;

                    // The pages follow the square of the reach.
                    float halvings = 0.5f * Mathf.Log(neededPages / (Target * poolPages), 2f);
                    return Change(currentFrame, Mathf.Max(1, Mathf.CeilToInt(halvings * StepsPerHalving)));
                }

                if (neededPages > LoadFactor * poolPages)
                {
                    _tightFrame = frame;
                    return Steps < MaximumSteps && Change(currentFrame, 1);
                }

                float nextPages = neededPages * Mathf.Pow(2f, 2f / StepsPerHalving);
                if (nextPages > Relaxed * poolPages) _tightFrame = frame;
                if (Steps == 0 || frame - Mathf.Max(_tightFrame, _changeFrame) < RelaxFrames) return false;

                // The pages grow at most with the square of the reach.
                float spare = 0.5f * Mathf.Log(Relaxed * poolPages / Mathf.Max(neededPages, 1), 2f) * StepsPerHalving;
                return Change(currentFrame, -Mathf.Clamp(Mathf.FloorToInt(spare), 1, MaximumRelaxSteps));
            }

            private bool Change(int currentFrame, int steps)
            {
                Steps = Mathf.Clamp(Steps + steps, 0, MaximumSteps);
                _changeFrame = currentFrame;
                return true;
            }
        }
    }
}
