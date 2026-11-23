#if UNITY_EDITOR
using UnityEditor;

namespace LoogaSoft.Shadows
{
    /// <summary>The quality tier of Looga Shadows in Scene views.</summary>
    public enum LoogaShadowSceneViewQuality
    {
        SameAsGame = 0,
        Low = 1,
        Medium = 2,
        High = 3,
        Ultra = 4
    }

    /// <summary>
    /// Per-user Looga Shadows settings for Scene view cameras. The settings exist only in the editor. Game cameras and
    /// player builds do not use these settings.
    /// </summary>
    public static class LoogaShadowSceneView
    {
        private const string QualityKey = "LoogaSoft.Shadows.SceneViewQuality";

        private static LoogaShadowSceneViewQuality _quality;

        // The editor reads the preference one time. Each render then reads the cached value.
        static LoogaShadowSceneView()
        {
            _quality = ToQuality(EditorPrefs.GetInt(QualityKey, (int)LoogaShadowSceneViewQuality.SameAsGame));
        }

        /// <summary>
        /// The tier of Scene views. Same As Game uses the tier of the renderer feature or light profile. Another tier
        /// replaces it in Scene views: the level layout, the filter samples and the page pool budget of that tier.
        /// </summary>
        public static LoogaShadowSceneViewQuality Quality
        {
            get => _quality;
            set
            {
                _quality = ToQuality((int)value);
                EditorPrefs.SetInt(QualityKey, (int)_quality);
            }
        }

        /// <summary>The tier that replaces the game tier in Scene views, or null for Same As Game.</summary>
        internal static LoogaShadowQuality? QualityOverride => _quality switch
        {
            LoogaShadowSceneViewQuality.Low => LoogaShadowQuality.Low,
            LoogaShadowSceneViewQuality.Medium => LoogaShadowQuality.Medium,
            LoogaShadowSceneViewQuality.High => LoogaShadowQuality.High,
            LoogaShadowSceneViewQuality.Ultra => LoogaShadowQuality.Ultra,
            _ => null
        };

        private static LoogaShadowSceneViewQuality ToQuality(int value)
        {
            return value is >= (int)LoogaShadowSceneViewQuality.SameAsGame and <= (int)LoogaShadowSceneViewQuality.Ultra
                ? (LoogaShadowSceneViewQuality)value
                : LoogaShadowSceneViewQuality.SameAsGame;
        }
    }
}
#endif
