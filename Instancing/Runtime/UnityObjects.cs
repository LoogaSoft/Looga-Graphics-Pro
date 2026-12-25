using System;
using Object = UnityEngine.Object;
using FindObjectsInactive = UnityEngine.FindObjectsInactive;

namespace LoogaSoft.Instancing
{
    /// <summary>
    /// Finds the loaded objects of a type. Unity 6.7 deprecates the sort mode of FindObjectsByType and adds overloads
    /// without it. Before Unity 6.7 these calls ask for no sort.
    /// </summary>
    public static class UnityObjects
    {
        public static T[] FindAll<T>(FindObjectsInactive inactive = FindObjectsInactive.Exclude) where T : Object
        {
#if UNITY_6000_7_OR_NEWER
            return Object.FindObjectsByType<T>(inactive);
#else
            return Object.FindObjectsByType<T>(inactive, UnityEngine.FindObjectsSortMode.None);
#endif
        }

        public static Object[] FindAll(Type type, FindObjectsInactive inactive = FindObjectsInactive.Exclude)
        {
#if UNITY_6000_7_OR_NEWER
            return Object.FindObjectsByType(type, inactive);
#else
            return Object.FindObjectsByType(type, inactive, UnityEngine.FindObjectsSortMode.None);
#endif
        }

        /// <summary>
        /// The objects in the order of their entity IDs: the same order for the same objects in one editor session. Before
        /// Unity 6.7 this is the instance ID order of FindObjectsSortMode.InstanceID.
        /// </summary>
        public static T[] FindAllInStableOrder<T>(FindObjectsInactive inactive = FindObjectsInactive.Exclude) where T : Object
        {
            T[] found = FindAll<T>(inactive);
            Array.Sort(found, (a, b) => a.GetEntityId().CompareTo(b.GetEntityId()));
            return found;
        }
    }
}
