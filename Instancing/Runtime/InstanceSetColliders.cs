using System.Collections.Generic;
using UnityEngine;
using UnityEngine.SceneManagement;

namespace LoogaSoft.Instancing
{
    // Creates collider-only copies of the placements of InstanceSet entries. Each entry gets one hidden root object in
    // the scene of the set. Copies and templates are not saved, so the set creates them again after each load.
    internal sealed class InstanceSetColliders
    {
        private sealed class Container
        {
            internal GameObject Root;
            internal GameObject Template;
            internal readonly List<Transform> Copies = new();
            internal int Roots;
            internal int Colliders;
        }

        private readonly Dictionary<object, Container> _containers = new();
        // A null value marks a prototype without colliders.
        private readonly Dictionary<GameObject, GameObject> _templates = new();
        private GameObject _templateRoot;

        /// <summary>Collider components in all copies.</summary>
        internal int ColliderCount { get; private set; }
        /// <summary>Copied placement roots in all entries.</summary>
        internal int RootCount { get; private set; }

        /// <summary>
        /// Replace the copies of one entry. A prototype without colliders gets no copies.
        /// Throws NotSupportedException for an unsupported collider type and leaves the entry without copies.
        /// </summary>
        /// <remarks>
        /// The existing copies of the entry move to the new placements. Only the difference in count is created or
        /// destroyed, because creating a copy costs much more than moving it.
        /// </remarks>
        internal void Set(object key, GameObject prototype, IReadOnlyList<InstanceSet.Placement> placements, Transform space)
        {
            GameObject template;
            try
            {
                template = RequireTemplate(prototype, space.gameObject.scene);
            }
            catch
            {
                Remove(key);
                throw;
            }
            if (!template || placements.Count == 0)
            {
                Remove(key);
                return;
            }
            if (!_containers.TryGetValue(key, out Container container) || !container.Root || container.Template != template)
            {
                Remove(key);
                var root = new GameObject(space.name + " colliders - " + prototype.name) { hideFlags = HideFlags.HideAndDontSave };
                SceneManager.MoveGameObjectToScene(root, space.gameObject.scene);
                // Active copies would enter the physics scene at the root, all on one point, and then move.
                root.SetActive(false);
                container = new Container { Root = root, Template = template };
                _containers.Add(key, container);
            }
            else
            {
                ColliderCount -= container.Colliders;
                RootCount -= container.Roots;
            }
            // The root is a scene root, so the copies do not join the transform hierarchy of the set.
            Transform parent = container.Root.transform;
            parent.SetPositionAndRotation(space.position, space.rotation);
            parent.localScale = space.lossyScale;
            List<Transform> copies = container.Copies;
            for (int index = copies.Count - 1; index >= placements.Count; index--)
            {
                InstanceColliderCopy.Destroy(copies[index] ? copies[index].gameObject : null);
                copies.RemoveAt(index);
            }
            for (int index = 0; index < placements.Count; index++)
            {
                if (index == copies.Count)
                {
                    copies.Add(Object.Instantiate(template, parent).transform);
                }
                else if (!copies[index])
                {
                    copies[index] = Object.Instantiate(template, parent).transform;
                }
                Transform copy = copies[index];
                InstanceSet.Placement placement = placements[index];
                copy.localPosition = placement.Position;
                copy.localRotation = Quaternion.Euler(placement.EulerAngles);
                copy.localScale = placement.Scale;
            }
            container.Root.SetActive(true);
            // The copies moved. Physics queries see the new poses only after a sync, also in Edit mode.
            Physics.SyncTransforms();
            container.Roots = placements.Count;
            container.Colliders = template.GetComponentsInChildren<Collider>(true).Length * placements.Count;
            ColliderCount += container.Colliders;
            RootCount += container.Roots;
        }

        /// <summary>
        /// Return the collider template of a prototype, or null when the prototype has no colliders.
        /// Throws NotSupportedException for an unsupported collider type.
        /// </summary>
        internal GameObject RequireTemplate(GameObject prototype, Scene scene)
        {
            // A template that Unity destroyed, for example with its scene, is not null in C#. Build it again.
            if (_templates.TryGetValue(prototype, out GameObject cached) && (cached || cached is null)) return cached;
            if (!_templateRoot)
            {
                _templateRoot = new GameObject("Looga set collider templates") { hideFlags = HideFlags.HideAndDontSave };
                SceneManager.MoveGameObjectToScene(_templateRoot, scene);
                // Children of an inactive root are active copies after Instantiate. Templates never take part in physics.
                _templateRoot.SetActive(false);
            }
            var template = new GameObject(prototype.name) { hideFlags = HideFlags.HideAndDontSave };
            template.transform.SetParent(_templateRoot.transform, false);
            try
            {
                InstanceColliderCopy.CopyNode(prototype.transform, template.transform, true);
            }
            catch
            {
                InstanceColliderCopy.Destroy(template);
                throw;
            }
            if (!RemoveNodesWithoutColliders(template.transform))
            {
                InstanceColliderCopy.Destroy(template);
                template = null;
            }
            _templates[prototype] = template;
            return template;
        }

        /// <summary>Destroy the copies of one entry.</summary>
        internal void Remove(object key)
        {
            if (!_containers.Remove(key, out Container container)) return;
            InstanceColliderCopy.Destroy(container.Root);
            ColliderCount -= container.Colliders;
            RootCount -= container.Roots;
        }

        /// <summary>Destroy all copies. The templates stay.</summary>
        internal void Clear()
        {
            foreach (Container container in _containers.Values)
            {
                InstanceColliderCopy.Destroy(container.Root);
            }
            _containers.Clear();
            ColliderCount = 0;
            RootCount = 0;
        }

        /// <summary>Destroy all copies and templates. Use this after a prototype prefab changes.</summary>
        internal void Release()
        {
            Clear();
            _templates.Clear();
            InstanceColliderCopy.Destroy(_templateRoot);
            _templateRoot = null;
        }

        // Keep only the nodes that lead to a collider. Returns true when the node keeps at least one collider.
        private static bool RemoveNodesWithoutColliders(Transform node)
        {
            bool keep = node.GetComponent<Collider>();
            for (int child = node.childCount - 1; child >= 0; child--)
            {
                Transform part = node.GetChild(child);
                if (RemoveNodesWithoutColliders(part))
                {
                    keep = true;
                    continue;
                }
                Object.DestroyImmediate(part.gameObject);
            }
            return keep;
        }
    }
}
