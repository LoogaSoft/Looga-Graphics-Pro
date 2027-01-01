using UnityEngine;

namespace LoogaSoft.Lighting
{
    /// <summary>
    /// The terrain in the shadow maps, in the sun rays and in the rays of the global illumination. A terrain renderer that
    /// displaces its surface lowers this ground below the displaced one, or the low parts of the surface are in the shadow of
    /// the ground. LoogaSunRays and the global illumination follow a change by themselves.
    /// </summary>
    public static class LoogaShadowGround
    {
        private static readonly int LoweringId = Shader.PropertyToID("_LoogaShadowGroundLowering");

        /// <summary>The distance from the terrain heights down to this ground, in meters.</summary>
        public static float Lowering { get; private set; }

        /// <summary>Sets <see cref="Lowering"/>. The caller reports the change of its shadow casters.</summary>
        public static void SetLowering(float meters)
        {
            Lowering = Mathf.Max(0f, meters);
            Shader.SetGlobalFloat(LoweringId, Lowering);
        }
    }
}
