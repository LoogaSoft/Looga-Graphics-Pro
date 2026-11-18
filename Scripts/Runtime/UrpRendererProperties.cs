using System;
using System.Collections.Generic;
using System.Reflection;
using UnityEngine.Rendering.Universal;

namespace LoogaSoft.Lighting
{
    /// <summary>
    /// Reads internal URP renderer properties through typed getters that are cached for each type.
    /// PropertyInfo.GetValue boxes the value, so a direct read on each frame makes garbage.
    /// </summary>
    internal static class UrpRendererProperties
    {
        private const BindingFlags Flags = BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic;
        private static readonly Dictionary<Type, Func<object, bool>> AccurateNormals = new();
        private static readonly Dictionary<Type, Func<object, bool>> DeferredPlus = new();
        private static readonly Dictionary<Type, Func<object, object>> DeferredLights = new();
        private static readonly Dictionary<(Type, string), Func<object, int>> GBufferIndices = new();

        /// <summary>Returns true when the renderer writes octahedral GBuffer normals.</summary>
        public static bool UsesAccurateGBufferNormals(ScriptableRenderer renderer)
        {
            if (renderer == null) return false;
            Type type = renderer.GetType();
            if (!AccurateNormals.TryGetValue(type, out Func<object, bool> read))
            {
                PropertyInfo property = type.GetProperty("accurateGbufferNormals", Flags);
                read = property != null && property.PropertyType == typeof(bool)
                    ? CreateGetter<bool>(property)
                    : null;
                AccurateNormals[type] = read;
            }
            return read != null && read(renderer);
        }

        /// <summary>Returns true when the actual rendering mode of the renderer is Deferred+.</summary>
        public static bool IsDeferredPlus(ScriptableRenderer renderer)
        {
            if (renderer == null) return false;
            Type type = renderer.GetType();
            if (!DeferredPlus.TryGetValue(type, out Func<object, bool> read))
            {
                PropertyInfo property = type.GetProperty("renderingModeActual", Flags);
                if (property == null)
                {
                    read = null;
                }
                else if (property.PropertyType == typeof(RenderingMode))
                {
                    Func<object, RenderingMode> mode = CreateGetter<RenderingMode>(property);
                    read = target => mode(target) == RenderingMode.DeferredPlus;
                }
                else
                {
                    // Another mode type keeps the name comparison. This path allocates.
                    read = target =>
                    {
                        object value = property.GetValue(target);
                        return value != null && value.ToString() == "DeferredPlus";
                    };
                }
                DeferredPlus[type] = read;
            }
            return read != null && read(renderer);
        }

        /// <summary>Returns a GBuffer index property of the deferred lights of the renderer, or -1.</summary>
        public static int GetDeferredGBufferIndex(ScriptableRenderer renderer, string propertyName)
        {
            if (renderer == null) return -1;
            Type type = renderer.GetType();
            if (!DeferredLights.TryGetValue(type, out Func<object, object> lights))
            {
                PropertyInfo property = type.GetProperty("deferredLights", Flags);
                lights = property == null ? null
                    : property.PropertyType.IsValueType ? property.GetValue : CreateGetter<object>(property);
                DeferredLights[type] = lights;
            }
            object deferredLights = lights?.Invoke(renderer);
            if (deferredLights == null) return -1;
            (Type, string) key = (deferredLights.GetType(), propertyName);
            if (!GBufferIndices.TryGetValue(key, out Func<object, int> read))
            {
                PropertyInfo property = key.Item1.GetProperty(propertyName, Flags);
                read = property?.PropertyType == typeof(int) ? CreateGetter<int>(property) : null;
                GBufferIndices[key] = read;
            }
            return read?.Invoke(deferredLights) ?? -1;
        }

        private static Func<object, TValue> CreateGetter<TValue>(PropertyInfo property)
        {
            MethodInfo bind = typeof(UrpRendererProperties)
                .GetMethod(nameof(Bind), BindingFlags.NonPublic | BindingFlags.Static)
                .MakeGenericMethod(property.DeclaringType, typeof(TValue));
            return (Func<object, TValue>)bind.Invoke(null, new object[] { property.GetGetMethod(true) });
        }

        // An open instance delegate calls the getter without boxing. A reference type value can return as object.
        private static Func<object, TValue> Bind<TTarget, TValue>(MethodInfo getter) where TTarget : class
        {
            var read = (Func<TTarget, TValue>)Delegate.CreateDelegate(typeof(Func<TTarget, TValue>), getter);
            return target => read((TTarget)target);
        }
    }
}
