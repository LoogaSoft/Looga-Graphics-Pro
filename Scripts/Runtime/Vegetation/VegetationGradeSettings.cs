using System;
using UnityEngine;

namespace LoogaSoft.Lighting
{
    /// <summary>The settings of <see cref="VegetationGrades"/>.</summary>
    [Serializable]
    public sealed class VegetationGradeSettings
    {
        [Range(0, 1), Tooltip("Share of the grade that the subsurface (backlight) colors take. Below 1 keeps part of the " +
            "material color, for example a warm backlight for all shades.")]
        public float SubsurfaceGrade = 1;
        [Tooltip("The recolors. A Vegetation Grade Group on a stamp gives its plants some of them.")]
        public VegetationGradeField.Shade[] Shades = Array.Empty<VegetationGradeField.Shade>();
        [Tooltip("R region index / 255, G second region index / 255, B share of the second region. Use an uncompressed " +
            "linear texture with point filtering and no mipmaps. Empty: only the groups apply.")]
        public Texture2D RegionMap;
        [Tooltip("World XZ rectangle of the region map: X, Z, width, depth.")]
        public Rect RegionArea = new(0, 0, 1000, 1000);
        [Tooltip("The shades of each region map value.")]
        public VegetationGradeField.Region[] Regions = Array.Empty<VegetationGradeField.Region>();

        /// <summary>Gives each shade one grade for each hue class.</summary>
        public void Normalize()
        {
            Shades ??= Array.Empty<VegetationGradeField.Shade>();
            Regions ??= Array.Empty<VegetationGradeField.Region>();
            foreach (VegetationGradeField.Shade shade in Shades)
            {
                if (shade != null && (shade.Grades == null || shade.Grades.Length != VegetationGradeField.HueClassCount))
                {
                    Array.Resize(ref shade.Grades, VegetationGradeField.HueClassCount);
                }
            }
        }

        /// <summary>Returns the first problem, or null. With a problem, the grades are off.</summary>
        public string FindProblem()
        {
            return FindProblem(Shades, Regions);
        }

        /// <summary>Returns the first problem of shades and regions, or null. The shaders read fixed-size arrays.</summary>
        internal static string FindProblem(VegetationGradeField.Shade[] shades, VegetationGradeField.Region[] regions)
        {
            if (shades == null || regions == null) return "there is no list.";
            if (shades.Length > VegetationGradeField.ShadeCapacity) return "more than " + VegetationGradeField.ShadeCapacity + " shades.";
            if (regions.Length > VegetationGradeField.RegionCapacity) return "more than " + VegetationGradeField.RegionCapacity + " regions.";
            foreach (VegetationGradeField.Shade shade in shades)
            {
                if (shade == null || shade.Grades == null || shade.Grades.Length != VegetationGradeField.HueClassCount)
                {
                    return "each shade needs " + VegetationGradeField.HueClassCount + " class grades.";
                }
                foreach (VegetationGradeField.ClassGrade grade in shade.Grades)
                {
                    if (grade.Enabled && (!float.IsFinite(grade.Hue) || !float.IsFinite(grade.Spread) ||
                        !float.IsFinite(grade.SaturationScale) || !float.IsFinite(grade.SaturationOffset) ||
                        !float.IsFinite(grade.ValueScale) || !(grade.ValueGamma > 0) || !float.IsFinite(grade.ValueGamma)))
                    {
                        return shade.Name + " has a grade that is not finite.";
                    }
                }
            }
            foreach (VegetationGradeField.Region region in regions)
            {
                if (region == null || region.Shades == null) return "a region has no shade list.";
                if (region.Shades.Length > VegetationGradeField.ShadesPerRegion)
                {
                    return region.Name + " lists more than " + VegetationGradeField.ShadesPerRegion + " shades.";
                }
                foreach (int index in region.Shades)
                {
                    if (index < 0 || index >= shades.Length) return region.Name + " lists a shade that does not exist.";
                }
            }
            return null;
        }
    }
}
