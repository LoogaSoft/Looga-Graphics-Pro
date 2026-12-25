using System;
using System.Collections.Generic;
using UnityEngine;
using UnityEngine.Rendering;

namespace LoogaSoft.Instancing
{
    /// <summary>
    /// Static shadow casters for generated objects that do not move, for example the rock and cave meshes of a terrain
    /// generator. Shadow renderers that cache static casters (Looga Shadows cached levels) keep their shadows until
    /// they change. Generated objects are often hidden and give no editor change event, so the generator publishes
    /// their bounds when it builds them, loads them from a cache, gives them new materials and releases them.
    /// The marked renderers are also listed (<see cref="GetMarked"/>, <see cref="Marked"/>), so a shadow renderer can
    /// draw them itself with culling that does not depend on the camera (Looga Shadows draws them through its GPU
    /// caster scene). The engine's own shadow caster culling depends on the camera, so the engine path can keep a
    /// stale static shadow after the camera moves.
    /// </summary>
    /// <remarks>Main thread. Set the materials before <see cref="Mark"/>.</remarks>
    public static class GeneratedShadowCasters
    {
        private static readonly List<Material> s_Materials = new();
        private static readonly List<Renderer> s_Renderers = new();
        private static readonly HashSet<Renderer> s_Marked = new();
        // Every renderer that a generator gave to Mark. The marked renderers are a part of it.
        private static readonly HashSet<Renderer> s_Generated = new();

        /// <summary>A renderer became a marked generated caster (<see cref="Mark"/> returned true the first time).</summary>
        public static event Action<Renderer> Marked;

        /// <summary>A marked renderer is no longer a static caster (<see cref="Mark"/> returned false).</summary>
        public static event Action<Renderer> Unmarked;

        /// <summary>Adds the marked renderers that still exist to <paramref name="renderers"/>.</summary>
        public static void GetMarked(List<Renderer> renderers)
        {
            s_Marked.RemoveWhere(renderer => !renderer);
            renderers.AddRange(s_Marked);
        }

        /// <summary>
        /// Adds every generated renderer that still exists: the marked ones, and those whose shadow cannot stay cached (for
        /// example plants in the wind). The object search of Unity leaves out renderers with <see cref="HideFlags.DontSave"/>,
        /// so a system that needs every solid object of the world reads them here.
        /// </summary>
        public static void GetGenerated(List<Renderer> renderers)
        {
            s_Generated.RemoveWhere(renderer => !renderer);
            renderers.AddRange(s_Generated);
        }

#if UNITY_EDITOR
        // The list is managed state: a script reload clears it, while hidden generated objects stay and are not marked
        // again. The editor keeps their entity IDs over the reload, as text of their 64-bit values.
        private const string ReloadKey = "LoogaSoft.Instancing.GeneratedShadowCasters.Marked";

        [UnityEditor.InitializeOnLoadMethod]
        private static void RestoreAfterReload()
        {
            UnityEditor.AssemblyReloadEvents.beforeAssemblyReload += KeepForReload;
            string kept = UnityEditor.SessionState.GetString(ReloadKey, string.Empty);
            foreach (string text in kept.Split(',', StringSplitOptions.RemoveEmptyEntries))
            {
                if (ulong.TryParse(text, out ulong value) &&
                    EntityIdValues.ToObject(value) is Renderer renderer && renderer)
                {
                    s_Generated.Add(renderer);
                    if (renderer.staticShadowCaster)
                        s_Marked.Add(renderer);
                }
            }

            UnityEditor.SessionState.EraseString(ReloadKey);
        }

        private static void KeepForReload()
        {
            s_Generated.RemoveWhere(renderer => !renderer);
            var kept = new System.Text.StringBuilder();
            foreach (Renderer renderer in s_Generated)
            {
                if (kept.Length > 0) kept.Append(',');
                kept.Append(EntityIdValues.ToValue(renderer));
            }

            UnityEditor.SessionState.SetString(ReloadKey, kept.ToString());
        }
#endif

        /// <summary>
        /// Marks the renderer as a static shadow caster when its shadow can stay cached: it casts shadows and no
        /// material moves vertices (wind, see <see cref="InstanceShaderInspection.CanDeform"/>). A
        /// <see cref="ShadowMotionOverride"/> on the object changes the rule: Static marks it with motion, Animated
        /// never. Returns true when the renderer is marked. Call it for each generated renderer that lights and shadows must
        /// know: <see cref="GetGenerated"/> lists it in both cases.
        /// </summary>
        public static bool Mark(Renderer renderer)
        {
            if (!renderer)
                return false;

            InstanceShadowMotion motion = ShadowMotionOverride.Get(renderer);
            bool cached = renderer.shadowCastingMode != ShadowCastingMode.Off && motion != InstanceShadowMotion.Animated;
            if (motion == InstanceShadowMotion.Automatic)
            {
                renderer.GetSharedMaterials(s_Materials);
                foreach (Material material in s_Materials)
                {
                    if (InstanceShaderInspection.CanDeform(material))
                        cached = false;
                }
            }

            s_Materials.Clear();
            s_Generated.Add(renderer);
            renderer.staticShadowCaster = cached;
            if (cached && s_Marked.Add(renderer))
                Marked?.Invoke(renderer);
            else if (!cached && s_Marked.Remove(renderer))
                Unmarked?.Invoke(renderer);

            return cached;
        }

        /// <summary>Publishes the world bounds of changed generated casters: their cached shadows draw again.</summary>
        public static void Publish(Bounds worldBounds)
        {
            InstanceShadowSplits.NotifyStaticCastersChanged(worldBounds);
        }

        /// <summary>
        /// Publishes the union of the bounds of the renderers under the root, for example before the root is
        /// destroyed. Returns false when the root holds no renderer.
        /// </summary>
        public static bool PublishRenderers(GameObject root)
        {
            if (!root)
                return false;

            root.GetComponentsInChildren(true, s_Renderers);
            if (s_Renderers.Count == 0)
                return false;

            Bounds bounds = s_Renderers[0].bounds;
            foreach (Renderer renderer in s_Renderers)
            {
                bounds.Encapsulate(renderer.bounds);
            }

            s_Renderers.Clear();
            Publish(bounds);
            return true;
        }
    }
}
