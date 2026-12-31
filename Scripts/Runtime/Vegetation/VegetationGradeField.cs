using System;
using UnityEngine;

namespace LoogaSoft.Lighting
{
    /// <summary>
    /// The color grades of a scene without a Looga Terrain. A Looga Terrain has the same settings. See
    /// <see cref="VegetationGrades"/>.
    /// </summary>
    [ExecuteAlways]
    public sealed class VegetationGradeField : MonoBehaviour
    {
        /// <summary>The number of shades that the foliage shaders read.</summary>
        public const int ShadeCapacity = 32;
        /// <summary>The number of regions that the foliage shaders read.</summary>
        public const int RegionCapacity = 32;
        /// <summary>The number of group numbers that the foliage shaders read. Group 0 means none.</summary>
        public const int GroupCapacity = 128;
        /// <summary>The number of shades that one region can list.</summary>
        public const int ShadesPerRegion = 8;
        /// <summary>The number of hue classes.</summary>
        public const int HueClassCount = 6;

        /// <summary>Hue classes in shader order. Grey holds low saturation, very dark colors and greyish violet.</summary>
        public enum HueClass
        {
            Warm,
            Violet,
            Bloom,
            Cyan,
            Green,
            Grey
        }

        /// <summary>The grade of one hue class.</summary>
        [Serializable]
        public struct ClassGrade
        {
            [Tooltip("Off keeps the colors of this class.")]
            public bool Enabled;
            [Tooltip("Hue in degrees that the class center hue moves to.")]
            public float Hue;
            [Tooltip("Share of the hue distance from the class center that stays. 0 gives one hue, 1 keeps all.")]
            public float Spread;
            public float SaturationScale;
            [Tooltip("Added to the saturation after the scale.")]
            public float SaturationOffset;
            public float ValueScale;
            [Tooltip("Exponent of the value before the scale. 1 keeps the contrast.")]
            public float ValueGamma;

            /// <summary>Creates an enabled grade.</summary>
            public ClassGrade(float hue, float spread, float saturationScale, float saturationOffset, float valueScale,
                float valueGamma)
            {
                Enabled = true;
                Hue = hue;
                Spread = spread;
                SaturationScale = saturationScale;
                SaturationOffset = saturationOffset;
                ValueScale = valueScale;
                ValueGamma = valueGamma;
            }
        }

        /// <summary>One recolor, with a grade for each hue class in HueClass order.</summary>
        [Serializable]
        public sealed class Shade
        {
            public string Name = "Shade";
            public ClassGrade[] Grades = new ClassGrade[HueClassCount];
            [Tooltip("Name of another shade. Each plant blends from this shade to the variant by a stable random " +
                "share, so the plants take a range of colors between the two. Empty or unknown names blend nothing.")]
            public string Variant = "";
        }

        /// <summary>The shades of one region map value.</summary>
        [Serializable]
        public sealed class Region
        {
            public string Name = "Region";
            [Tooltip("Shade indices. Each plant takes one by a stable random value. Empty keeps the material colors.")]
            public int[] Shades = Array.Empty<int>();
        }

        [SerializeField, Tooltip("R region index / 255, G second region index / 255, B share of the second region. " +
            "Use an uncompressed linear texture with point filtering and no mipmaps.")]
        private Texture2D _regionMap;
        [SerializeField, Tooltip("World XZ rectangle of the region map: X, Z, width, depth.")]
        private Rect _regionArea = new Rect(0, 0, 1000, 1000);
        [SerializeField] private Shade[] _shades = Array.Empty<Shade>();
        [SerializeField] private Region[] _regions = Array.Empty<Region>();
        [SerializeField, Range(0, 1), Tooltip("Share of the grade that the subsurface (backlight) colors take. " +
            "Below 1 keeps part of the material color, for example a warm backlight for all shades.")]
        private float _subsurfaceGrade = 1;

        private readonly VegetationGrades _grades = new();

        /// <summary>The shades, in shader order.</summary>
        public Shade[] Shades => _shades;
        /// <summary>The regions, in region map order.</summary>
        public Region[] Regions => _regions;
        /// <summary>The region map, or null.</summary>
        public Texture2D RegionMap => _regionMap;
        /// <summary>World XZ rectangle of the region map.</summary>
        public Rect RegionArea => _regionArea;
        /// <summary>Share of the grade that the subsurface colors take, from 0 to 1.</summary>
        public float SubsurfaceGrade => _subsurfaceGrade;

        #region Built-in
        private void OnEnable()
        {
            WriteSettings(_grades.Settings);
            _grades.Start(this);
        }

        private void OnDisable()
        {
            _grades.Stop();
        }

        private void OnValidate()
        {
            Publish();
            string problem = _grades.Settings.FindProblem();
            if (problem != null)
            {
                Debug.LogWarning("Vegetation grades are off: " + problem, this);
            }
        }

        // In edit mode, LateUpdate does not run while the editor is in the background. Group changes do not wait for it.
        private void LateUpdate()
        {
            Publish();
        }
        #endregion

        /// <summary>Writes the values of this component to other settings.</summary>
        public void WriteSettings(VegetationGradeSettings settings)
        {
            settings.SubsurfaceGrade = _subsurfaceGrade;
            settings.Shades = _shades;
            settings.RegionMap = _regionMap;
            settings.RegionArea = _regionArea;
            settings.Regions = _regions;
            settings.Normalize();
            _shades = settings.Shades;
            _regions = settings.Regions;
        }

        /// <summary>
        /// Replaces the shades, the regions and the region map. Invalid input throws and leaves the field unchanged.
        /// </summary>
        /// <param name="area">World XZ rectangle of the region map.</param>
        public void Configure(Shade[] shades, Region[] regions, Texture2D regionMap, Rect area)
        {
            if (!float.IsFinite(area.x) || !float.IsFinite(area.y) || !(area.width > 0) || !(area.height > 0) ||
                !float.IsFinite(area.width) || !float.IsFinite(area.height))
            {
                throw new ArgumentException("The region area must be finite with a positive size.", nameof(area));
            }
            Shade[] newShades = shades == null ? Array.Empty<Shade>() : (Shade[])shades.Clone();
            Region[] newRegions = regions == null ? Array.Empty<Region>() : (Region[])regions.Clone();
            string error = VegetationGradeSettings.FindProblem(newShades, newRegions);
            if (error != null)
            {
                throw new ArgumentException(error);
            }
            _shades = newShades;
            _regions = newRegions;
            _regionMap = regionMap;
            _regionArea = area;
            Publish();
        }

        /// <summary>Sets the share of the grade that the subsurface colors take, from 0 to 1.</summary>
        public void SetSubsurfaceGrade(float share)
        {
            if (!float.IsFinite(share)) throw new ArgumentOutOfRangeException(nameof(share));
            _subsurfaceGrade = Mathf.Clamp01(share);
            Publish();
        }

        /// <summary>Sends the shades, the active grade groups and the regions to the shaders.</summary>
        public void Publish()
        {
            WriteSettings(_grades.Settings);
            _grades.Update();
        }

        /// <summary>Returns the index of the shade with this name, or -1.</summary>
        public int FindShade(string shadeName)
        {
            return _grades.FindShade(shadeName);
        }
    }
}
