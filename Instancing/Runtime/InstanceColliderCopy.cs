using System;
using UnityEngine;
using Object = UnityEngine.Object;

namespace LoogaSoft.Instancing
{
    // Copies the collider hierarchy of a prototype into hidden objects. Scripts and renderers are never copied.
    internal static class InstanceColliderCopy
    {
        /// <summary>True for the collider types that a copy supports.</summary>
        internal static bool IsSupported(Collider collider)
        {
            return collider is BoxCollider || collider is SphereCollider || collider is CapsuleCollider ||
                collider is MeshCollider;
        }

        /// <summary>
        /// Copy the colliders of the source node and of all its children. The root keeps its own transform values.
        /// Throws NotSupportedException for a collider type that IsSupported rejects.
        /// </summary>
        internal static void CopyNode(Transform source, Transform destination, bool root)
        {
            destination.gameObject.layer = source.gameObject.layer;
            if (!root)
            {
                destination.localPosition = source.localPosition;
                destination.localRotation = source.localRotation;
                destination.localScale = source.localScale;
                destination.gameObject.SetActive(source.gameObject.activeSelf);
            }
            foreach (var original in source.GetComponents<Collider>())
            {
                Collider copy;
                if (original is BoxCollider box)
                {
                    var value = destination.gameObject.AddComponent<BoxCollider>();
                    value.center = box.center;
                    value.size = box.size;
                    copy = value;
                }
                else if (original is SphereCollider sphere)
                {
                    var value = destination.gameObject.AddComponent<SphereCollider>();
                    value.center = sphere.center;
                    value.radius = sphere.radius;
                    copy = value;
                }
                else if (original is CapsuleCollider capsule)
                {
                    var value = destination.gameObject.AddComponent<CapsuleCollider>();
                    value.center = capsule.center;
                    value.radius = capsule.radius;
                    value.height = capsule.height;
                    value.direction = capsule.direction;
                    copy = value;
                }
                else if (original is MeshCollider mesh)
                {
                    var value = destination.gameObject.AddComponent<MeshCollider>();
                    value.cookingOptions = mesh.cookingOptions;
                    value.convex = mesh.convex;
                    value.sharedMesh = mesh.sharedMesh;
                    copy = value;
                }
                else
                {
                    throw new NotSupportedException(original.GetType().Name + " on " + source.name +
                        ": collider copies support box, sphere, capsule and mesh colliders.");
                }
                copy.sharedMaterial = original.sharedMaterial;
                copy.isTrigger = original.isTrigger;
                copy.contactOffset = original.contactOffset;
                copy.enabled = original.enabled;
                copy.includeLayers = original.includeLayers;
                copy.excludeLayers = original.excludeLayers;
                copy.layerOverridePriority = original.layerOverridePriority;
            }
            foreach (Transform child in source)
            {
                var node = new GameObject(child.name) { hideFlags = HideFlags.HideAndDontSave };
                node.transform.SetParent(destination, false);
                CopyNode(child, node.transform, false);
            }
        }

        /// <summary>Destroy a hidden copy in Edit mode and in Play mode.</summary>
        internal static void Destroy(GameObject copy)
        {
            if (!copy) return;
            copy.SetActive(false);
            if (Application.isPlaying)
            {
                Object.Destroy(copy);
            }
            else
            {
                Object.DestroyImmediate(copy);
            }
        }
    }
}
