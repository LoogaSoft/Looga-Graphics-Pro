using System;
using System.Collections.Generic;
using UnityEngine;

namespace LoogaSoft.Lighting
{
    /// <summary>
    /// World color grades for Looga foliage. A plant takes the shades of its Vegetation Grade Group, else the shades of
    /// its region in the region map. It takes one shade of the list by a stable random value. A shade moves each hue
    /// class of the plant colors to a new hue, saturation and value. One prefab can then fit every region and stamp
    /// without recolored copies. Materials opt in with Region Grade. This component does not change materials.
    /// </summary>
    /// <remarks>
    /// Looga Instancing gives each InstanceSet placement its group, root position and random value, so all parts of a
    /// plant take one shade. Other renderers have no group and use their object pivot.
    /// </remarks>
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

        private static VegetationGradeField _owner;
        private static readonly Vector4[] _shadeValues = new Vector4[ShadeCapacity * HueClassCount * 2];
        private static readonly Vector4[] _regionValues = new Vector4[RegionCapacity * 2];
        private static readonly Vector4[] _groupValues = new Vector4[GroupCapacity * 2];
        private static readonly int _shadesId = Shader.PropertyToID("_LoogaGradeShades");
        private static readonly int _groupShadesId = Shader.PropertyToID("_LoogaGradeGroupShades");
        private static readonly int _regionShadesId = Shader.PropertyToID("_LoogaGradeRegionShades");
        private static readonly int _regionRectId = Shader.PropertyToID("_LoogaGradeRegionRect");
        private static readonly int _regionId = Shader.PropertyToID("_LoogaGradeRegion");
        private static readonly int _subsurfaceId = Shader.PropertyToID("_LoogaGradeSubsurface");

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
            if (_owner && _owner != this)
            {
                Debug.LogError("Only one Looga vegetation grade field can be active.", this);
                return;
            }
            _owner = this;
            Publish();
        }

        private void OnDisable()
        {
            if (_owner != this) return;
            _owner = null;
            Clear();
        }

        private void OnValidate()
        {
            _shades ??= Array.Empty<Shade>();
            _regions ??= Array.Empty<Region>();
            foreach (Shade shade in _shades)
            {
                if (shade != null && (shade.Grades == null || shade.Grades.Length != HueClassCount))
                {
                    Array.Resize(ref shade.Grades, HueClassCount);
                }
            }
            string error = Validate(_shades, _regions);
            if (error != null)
            {
                Debug.LogWarning("Vegetation grades are off: " + error, this);
            }
            if (_owner == this) Publish();
        }

        private void LateUpdate()
        {
            // Another tool can reset the globals, so the owner sets them again each frame. Group changes do not wait for
            // this: in edit mode, LateUpdate does not run while the editor is in the background (see PublishGroups).
            if (!_owner) OnEnable();
            if (_owner == this) Publish();
        }
        #endregion

        #region Configuration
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
            string error = Validate(newShades, newRegions);
            if (error != null)
            {
                throw new ArgumentException(error);
            }
            _shades = newShades;
            _regions = newRegions;
            _regionMap = regionMap;
            _regionArea = area;
            if (_owner == this) Publish();
        }

        /// <summary>Sets the share of the grade that the subsurface colors take, from 0 to 1.</summary>
        public void SetSubsurfaceGrade(float share)
        {
            if (!float.IsFinite(share)) throw new ArgumentOutOfRangeException(nameof(share));
            _subsurfaceGrade = Mathf.Clamp01(share);
            if (_owner == this) Publish();
        }

        /// <summary>
        /// Sends the shades, the active grade groups and the regions to the shaders. Invalid data turns the grades off.
        /// Without a region map, only the groups apply.
        /// </summary>
        public void Publish()
        {
            if (Validate(_shades, _regions) != null)
            {
                Clear();
                return;
            }
            Array.Clear(_shadeValues, 0, _shadeValues.Length);
            for (int shade = 0; shade < _shades.Length; shade++)
            {
                for (int hueClass = 0; hueClass < HueClassCount; hueClass++)
                {
                    ClassGrade grade = _shades[shade].Grades[hueClass];
                    if (!grade.Enabled) continue;
                    int row = (shade * HueClassCount + hueClass) * 2;
                    _shadeValues[row] = new Vector4(Mathf.Repeat(grade.Hue, 360f) / 360f, grade.Spread,
                        grade.SaturationScale, grade.SaturationOffset);
                    _shadeValues[row + 1] = new Vector4(grade.ValueScale, grade.ValueGamma, 1f, 0f);
                }
                // The shaders read the variant index + 1 from W of the first class value row.
                int variant = string.IsNullOrEmpty(_shades[shade].Variant) ? -1 : FindShade(_shades[shade].Variant);
                _shadeValues[shade * HueClassCount * 2 + 1].w = variant + 1;
            }
            Array.Clear(_regionValues, 0, _regionValues.Length);
            for (int region = 0; region < _regions.Length; region++)
            {
                for (int slot = 0; slot < _regions[region].Shades.Length; slot++)
                {
                    WriteSlot(_regionValues, region, slot, _regions[region].Shades[slot]);
                }
            }
            WriteGroups();
            Shader.SetGlobalVectorArray(_shadesId, _shadeValues);
            Shader.SetGlobalVectorArray(_regionShadesId, _regionValues);
            Shader.SetGlobalVectorArray(_groupShadesId, _groupValues);
            Shader.SetGlobalVector(_regionRectId, _regionMap
                ? new Vector4(_regionArea.x, _regionArea.y, 1 / _regionArea.width, 1 / _regionArea.height)
                : Vector4.zero);
            Shader.SetGlobalTexture(_regionId, _regionMap ? _regionMap : Texture2D.blackTexture);
            Shader.SetGlobalFloat(_subsurfaceId, Mathf.Clamp01(_subsurfaceGrade));
        }

        /// <summary>Returns the index of the shade with this name, or -1.</summary>
        public int FindShade(string shadeName)
        {
            for (int index = 0; index < _shades.Length; index++)
            {
                if (_shades[index] != null && _shades[index].Name == shadeName) return index;
            }
            return -1;
        }

        // A grade group calls this when it is enabled, disabled or changed. After a domain reload, the field and the
        // groups are enabled in any order. The group that is enabled last then completes the group table at once.
        internal static void PublishGroups()
        {
            if (_owner) _owner.Publish();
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
        #endregion

        #region Validation
        // Returns the first problem, or null. The shaders read fixed-size arrays.
        private static string Validate(Shade[] shades, Region[] regions)
        {
            if (shades.Length > ShadeCapacity) return "more than " + ShadeCapacity + " shades.";
            if (regions.Length > RegionCapacity) return "more than " + RegionCapacity + " regions.";
            foreach (Shade shade in shades)
            {
                if (shade == null || shade.Grades == null || shade.Grades.Length != HueClassCount)
                {
                    return "each shade needs " + HueClassCount + " class grades.";
                }
                foreach (ClassGrade grade in shade.Grades)
                {
                    if (grade.Enabled && (!float.IsFinite(grade.Hue) || !float.IsFinite(grade.Spread) ||
                        !float.IsFinite(grade.SaturationScale) || !float.IsFinite(grade.SaturationOffset) ||
                        !float.IsFinite(grade.ValueScale) || !(grade.ValueGamma > 0) || !float.IsFinite(grade.ValueGamma)))
                    {
                        return shade.Name + " has a grade that is not finite.";
                    }
                }
            }
            foreach (Region region in regions)
            {
                if (region == null || region.Shades == null) return "a region has no shade list.";
                if (region.Shades.Length > ShadesPerRegion)
                {
                    return region.Name + " lists more than " + ShadesPerRegion + " shades.";
                }
                foreach (int index in region.Shades)
                {
                    if (index < 0 || index >= shades.Length) return region.Name + " lists a shade that does not exist.";
                }
            }
            return null;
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
            _owner = null;
            Clear();
        }
        #endregion
    }
}
