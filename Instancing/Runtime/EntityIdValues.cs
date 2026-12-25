using UnityEngine;

namespace LoogaSoft.Instancing
{
    /// <summary>
    /// Converts an entity ID to a 64-bit value and back. Serializers and editor session state keep the value, for
    /// example the IDs of generated objects over a script reload. Unity 6.7 gives the 64-bit value of an entity ID.
    /// Before Unity 6.7 an entity ID is a 32-bit instance ID.
    /// </summary>
    public static class EntityIdValues
    {
        public static ulong ToValue(EntityId id)
        {
#if UNITY_6000_7_OR_NEWER
            return EntityId.ToULong(id);
#else
            return (uint)(int)id;
#endif
        }

        public static EntityId FromValue(ulong value)
        {
#if UNITY_6000_7_OR_NEWER
            return EntityId.FromULong(value);
#else
            return (int)(uint)value;
#endif
        }

        /// <summary>The value of the object's entity ID, or 0 for no object.</summary>
        public static ulong ToValue(Object target)
        {
            return target ? ToValue(target.GetEntityId()) : 0;
        }

        /// <summary>The loaded object with the entity ID of the value, or null.</summary>
        public static Object ToObject(ulong value)
        {
            return value != 0 ? Resources.EntityIdToObject(FromValue(value)) : null;
        }

#if UNITY_EDITOR
        // The changed object of an ObjectChangeEvents event. Unity 6.7 gives its entity ID, earlier versions its
        // instance ID.
#if UNITY_6000_7_OR_NEWER
        public static Object ChangedObject(in UnityEditor.ChangeGameObjectOrComponentPropertiesEventArgs change) =>
            UnityEditor.EditorUtility.EntityIdToObject(change.entityId);
        public static Object ChangedObject(in UnityEditor.CreateGameObjectHierarchyEventArgs change) =>
            UnityEditor.EditorUtility.EntityIdToObject(change.entityId);
        public static Object ChangedObject(in UnityEditor.ChangeGameObjectParentEventArgs change) =>
            UnityEditor.EditorUtility.EntityIdToObject(change.entityId);
        public static Object ChangedObject(in UnityEditor.ChangeGameObjectStructureHierarchyEventArgs change) =>
            UnityEditor.EditorUtility.EntityIdToObject(change.entityId);
        public static Object ChangedObject(in UnityEditor.ChangeGameObjectStructureEventArgs change) =>
            UnityEditor.EditorUtility.EntityIdToObject(change.entityId);
        public static Object ChangedObject(in UnityEditor.ChangeAssetObjectPropertiesEventArgs change) =>
            UnityEditor.EditorUtility.EntityIdToObject(change.entityId);
#else
        public static Object ChangedObject(in UnityEditor.ChangeGameObjectOrComponentPropertiesEventArgs change) =>
            UnityEditor.EditorUtility.EntityIdToObject(change.instanceId);
        public static Object ChangedObject(in UnityEditor.CreateGameObjectHierarchyEventArgs change) =>
            UnityEditor.EditorUtility.EntityIdToObject(change.instanceId);
        public static Object ChangedObject(in UnityEditor.ChangeGameObjectParentEventArgs change) =>
            UnityEditor.EditorUtility.EntityIdToObject(change.instanceId);
        public static Object ChangedObject(in UnityEditor.ChangeGameObjectStructureHierarchyEventArgs change) =>
            UnityEditor.EditorUtility.EntityIdToObject(change.instanceId);
        public static Object ChangedObject(in UnityEditor.ChangeGameObjectStructureEventArgs change) =>
            UnityEditor.EditorUtility.EntityIdToObject(change.instanceId);
        public static Object ChangedObject(in UnityEditor.ChangeAssetObjectPropertiesEventArgs change) =>
            UnityEditor.EditorUtility.EntityIdToObject(change.instanceId);
#endif
#endif
    }
}
