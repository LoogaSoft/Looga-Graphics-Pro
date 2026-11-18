using System;
using System.Collections.Generic;
using LoogaSoft.Instancing;
using UnityEngine;

namespace LoogaSoft.Lighting
{
    /// <summary>
    /// Gives the plants of one placement owner, such as an object stamp, their own grade shades. Put it on the owner.
    /// A source that fills a Looga Instancing InstanceSet, such as the MicroVerse placement bridge, passes the group
    /// number with the placements. The Vegetation Grade Field publishes the shades of all active groups.
    /// Plants of a group without known shades use the region map of the field.
    /// </summary>
    [AddComponentMenu("Looga/Vegetation Grade Group")]
    [ExecuteAlways, DisallowMultipleComponent]
    public sealed class VegetationGradeGroup : MonoBehaviour, IInstanceGroupSource
    {
        [SerializeField, Range(1, VegetationGradeField.GroupCapacity - 1), Tooltip("Number of this group. Each group in a " +
            "scene needs its own number. Placed plants take a new number at their next placement update.")]
        private int _group = 1;
        [SerializeField, Tooltip("Names of Vegetation Grade Field shades, at most eight. Each plant takes one by a " +
            "stable random value. A shade without grades keeps the material colors.")]
        private string[] _shades = Array.Empty<string>();

        private static readonly List<VegetationGradeGroup> _active = new();

        /// <summary>The enabled groups, in the order that they were enabled.</summary>
        public static IReadOnlyList<VegetationGradeGroup> Active => _active;
        /// <summary>The group number that the placement data carries.</summary>
        public int InstanceGroup => _group;
        /// <summary>The shade names of this group.</summary>
        public IReadOnlyList<string> Shades => _shades;

        #region Built-in
        private void OnEnable()
        {
            if (!_active.Contains(this)) _active.Add(this);
            VegetationGradeField.PublishGroups();
        }

        private void OnDisable()
        {
            _active.Remove(this);
            VegetationGradeField.PublishGroups();
        }

        private void OnValidate()
        {
            _shades ??= Array.Empty<string>();
            if (isActiveAndEnabled) VegetationGradeField.PublishGroups();
        }
        #endregion

        /// <summary>Sets the group number and the shade names.</summary>
        /// <param name="group">Number from 1 to GroupCapacity - 1, unique in the scene.</param>
        /// <param name="shades">Names of Vegetation Grade Field shades, at most ShadesPerRegion.</param>
        public void Configure(int group, string[] shades)
        {
            if (group < 1 || group >= VegetationGradeField.GroupCapacity)
            {
                throw new ArgumentOutOfRangeException(nameof(group));
            }
            if (shades != null && shades.Length > VegetationGradeField.ShadesPerRegion)
            {
                throw new ArgumentException("A group can list at most " + VegetationGradeField.ShadesPerRegion +
                    " shades.", nameof(shades));
            }
            _group = group;
            _shades = shades == null ? Array.Empty<string>() : (string[])shades.Clone();
            if (isActiveAndEnabled) VegetationGradeField.PublishGroups();
        }
    }
}
