using System;
using UnityEngine;

namespace LoogaSoft.Instancing
{
    /// <summary>The settings of <see cref="CanopySkyVisibility"/>.</summary>
    [Serializable]
    public sealed class CanopySkySettings
    {
        [Range(0f, 1f), Tooltip("The darkest value under a closed canopy. 0 = full occlusion, 1 = no occlusion. (Unreal: " +
            "Sky Light Min Occlusion.)")]
        public float MinOcclusion;
        [Range(0.25f, 4f), Tooltip("Above 1 darkens partly occluded areas more. (Unreal: Sky Light Occlusion Exponent.)")]
        public float OcclusionExponent = 1f;
        [Range(2f, 300f), Tooltip("Foliage farther away than this, in meters, does not occlude. The default reaches the " +
            "crowns of the tallest trees. (Unreal: Sky Light Occlusion Max Distance.)")]
        public float OcclusionMaxDistance = 250f;
        [Range(1, 32), Tooltip("Tiles that each frame updates after the first build.")]
        public int TilesPerFrame = 4;
        [Tooltip("Optional. The field follows this object. Empty: the main camera, or the Scene view camera when no main " +
            "camera renders.")]
        public Transform Observer;
    }
}
