using System;
using System.Collections.Generic;
using LoogaSoft.Instancing;
using UnityEngine;
using static LoogaSoft.Lighting.VegetationGradeField;

namespace LoogaSoft.Lighting
{
    /// <summary>
    /// World color grades for Looga foliage. A plant takes the shades of its Vegetation Grade Group, else the shades of
    /// its region in the region map. It takes one shade of the list by a stable random value. A shade moves each hue
    /// class of the plant colors to a new hue, saturation and value. One prefab can then fit every region and stamp
    /// without recolored copies. Materials opt in with Region Grade. The feature does not change materials.
    /// </summary>
    /// <remarks>
    /// Looga Instancing gives each InstanceSet placement its group, root position and random value, so all parts of a
    /// plant take one shade. Other renderers have no group and use their object pivot.
    /// </remarks>
    public sealed class VegetationGrades : WorldFeature<VegetationGrades>
    {
        private static readonly Vector4[] _shadeValues = new Vector4[ShadeCapacity * HueClassCount * 2];
        private static readonly Vector4[] _regionValues = new Vector4[RegionCapacity * 2];
        private static readonly Vector4[] _groupValues = new Vector4[GroupCapacity * 2];
        private static readonly int _shadesId = Shader.PropertyToID("_LoogaGradeShades");
        private static readonly int _groupShadesId = Shader.PropertyToID("_LoogaGradeGroupShades");
        private static readonly int _regionShadesId = Shader.PropertyToID("_LoogaGradeRegionShades");
        private static readonly int _regionRectId = Shader.PropertyToID("_LoogaGradeRegionRect");
        private static readonly int _regionId = Shader.PropertyToID("_LoogaGradeRegion");
        private static readonly int _subsurfaceId = Shader.PropertyToID("_LoogaGradeSubsurface");

        /// <summary>The settings. A change applies in the next update.</summary>
        public VegetationGradeSettings Settings { get; set; } = new();

        // A grade group calls this when it is enabled, disabled or changed. After a domain reload, the feature and the
        // groups start in any order. The one that starts last then completes the group table at once.
        internal static void PublishGroups()
        {
            Current?.Publish();
        }

        #region Feature
        protected override void OnStop()
        {
            Clear();
        }

        // Without a region map, only the groups apply. Settings with a problem turn the grades off.
        protected override void Publish()
        {
            if (Settings.FindProblem() != null)
            {
                Clear();
                return;
            }
            Array.Clear(_shadeValues, 0, _shadeValues.Length);
            for (int shade = 0; shade < Settings.Shades.Length; shade++)
            {
                for (int hueClass = 0; hueClass < HueClassCount; hueClass++)
                {
                    ClassGrade grade = Settings.Shades[shade].Grades[hueClass];
                    if (!grade.Enabled) continue;
                    int row = (shade * HueClassCount + hueClass) * 2;
                    _shadeValues[row] = new Vector4(Mathf.Repeat(grade.Hue, 360f) / 360f, grade.Spread,
                        grade.SaturationScale, grade.SaturationOffset);
                    _shadeValues[row + 1] = new Vector4(grade.ValueScale, grade.ValueGamma, 1f, 0f);
                }
                // The shaders read the variant index + 1 from W of the first class value row.
                int variant = string.IsNullOrEmpty(Settings.Shades[shade].Variant) ? -1 : FindShade(Settings.Shades[shade].Variant);
                _shadeValues[shade * HueClassCount * 2 + 1].w = variant + 1;
            }
            Array.Clear(_regionValues, 0, _regionValues.Length);
            for (int region = 0; region < Settings.Regions.Length; region++)
            {
                for (int slot = 0; slot < Settings.Regions[region].Shades.Length; slot++)
                {
                    WriteSlot(_regionValues, region, slot, Settings.Regions[region].Shades[slot]);
                }
            }
            WriteGroups();
            Shader.SetGlobalVectorArray(_shadesId, _shadeValues);
            Shader.SetGlobalVectorArray(_regionShadesId, _regionValues);
            Shader.SetGlobalVectorArray(_groupShadesId, _groupValues);
            Shader.SetGlobalVector(_regionRectId, Settings.RegionMap
                ? new Vector4(Settings.RegionArea.x, Settings.RegionArea.y, 1 / Settings.RegionArea.width, 1 / Settings.RegionArea.height)
                : Vector4.zero);
            Shader.SetGlobalTexture(_regionId, Settings.RegionMap ? Settings.RegionMap : Texture2D.blackTexture);
            Shader.SetGlobalFloat(_subsurfaceId, Mathf.Clamp01(Settings.SubsurfaceGrade));
        }

        /// <summary>Returns the index of the shade with this name, or -1.</summary>
        public int FindShade(string shadeName)
        {
            for (int index = 0; index < Settings.Shades.Length; index++)
            {
                if (Settings.Shades[index] != null && Settings.Shades[index].Name == shadeName) return index;
            }
            return -1;
        }

        // The first active group with a number wins. Unknown shade names and extra shades are skipped.
        private void WriteGroups()
        {
            Array.Clear(_groupValues, 0, _groupValues.Length);
            // Index loops: a foreach over IReadOnlyList allocates its enumerator on each frame.
            IReadOnlyList<VegetationGradeGroup> groups = VegetationGradeGroup.Active;
            for (int groupIndex = 0; groupIndex < groups.Count; groupIndex++)
            {
                VegetationGradeGroup group = groups[groupIndex];
                int number = group.InstanceGroup;
                if (number <= 0 || number >= GroupCapacity || _groupValues[number * 2].x > 0) continue;
                int slot = 0;
                IReadOnlyList<string> shadeNames = group.Shades;
                for (int nameIndex = 0; nameIndex < shadeNames.Count; nameIndex++)
                {
                    int shade = FindShade(shadeNames[nameIndex]);
                    if (shade < 0 || slot >= ShadesPerRegion) continue;
                    WriteSlot(_groupValues, number, slot++, shade);
                }
            }
        }

        // A slot holds the shade index plus 1, so 0 marks an unused slot in an unset array.
        private static void WriteSlot(Vector4[] values, int list, int slot, int shade)
        {
            Vector4 slots = values[list * 2 + slot / 4];
            slots[slot % 4] = shade + 1;
            values[list * 2 + slot / 4] = slots;
        }

        // Empty groups and a zero rectangle turn the grades off, so materials with Region Grade show their own colors.
        private static void Clear()
        {
            Array.Clear(_groupValues, 0, _groupValues.Length);
            Shader.SetGlobalVectorArray(_groupShadesId, _groupValues);
            Shader.SetGlobalVector(_regionRectId, Vector4.zero);
            Shader.SetGlobalTexture(_regionId, Texture2D.blackTexture);
        }

        [RuntimeInitializeOnLoadMethod(RuntimeInitializeLoadType.SubsystemRegistration)]
        private static void ResetState()
        {
            ForgetCurrent();
            Clear();
        }
        #endregion
    }
}
