using System;
using System.Collections.Generic;
using UnityEngine;
using UnityEngine.Rendering;

namespace LoogaSoft.Instancing
{
    /// <summary>How an effector value changes the material value of one instance.</summary>
    public enum InstanceEffectorOperation : byte
    {
        /// <summary>The instance keeps the material value.</summary>
        None,
        /// <summary>The value replaces the material value.</summary>
        Set,
        /// <summary>The material value is multiplied by the value, component by component.</summary>
        Multiply,
        /// <summary>The value is added to the material value, component by component.</summary>
        Add
    }

    /// <summary>One per-instance value for a material property that the shader marks with [LoogaEffectorTarget].</summary>
    /// <remarks>
    /// A float property reads X. A color is in the authored color space of the material (as Material.GetColor returns
    /// it). The renderer resolves the operation against the material value and then converts colors to linear space.
    /// </remarks>
    public readonly struct InstanceEffectorValue : IEquatable<InstanceEffectorValue>
    {
        /// <summary>Shader property ID (Shader.PropertyToID).</summary>
        public int PropertyId { get; }
        /// <summary>How the value changes the material value.</summary>
        public InstanceEffectorOperation Operation { get; }
        /// <summary>The value. A float property uses X.</summary>
        public Vector4 Value { get; }

        /// <summary>Creates a value for one marked property.</summary>
        public InstanceEffectorValue(int propertyId, InstanceEffectorOperation operation, Vector4 value)
        {
            for (int i = 0; i < 4; i++)
            {
                if (!float.IsFinite(value[i])) throw new ArgumentException("Effector values must be finite.");
            }
            PropertyId = propertyId;
            Operation = operation;
            Value = value;
        }

        /// <summary>Compares values without boxing.</summary>
        public bool Equals(InstanceEffectorValue other)
        {
            return PropertyId == other.PropertyId && Operation == other.Operation && Value.Equals(other.Value);
        }

        public override bool Equals(object other) => other is InstanceEffectorValue value && Equals(value);
        public override int GetHashCode() => HashCode.Combine(PropertyId, (int)Operation, Value);
    }

    /// <summary>
    /// Finds the material properties that a shader marks for effectors. A shader marks a property with the attribute
    /// [LoogaEffectorTarget] in its Properties block and declares the property with UNITY_DOTS_INSTANCED_PROP, so Looga
    /// Instancing can write one value for each instance.
    /// </summary>
    public static class InstanceEffectorTargets
    {
        /// <summary>The property attribute name, without brackets.</summary>
        public const string AttributeName = "LoogaEffectorTarget";

        /// <summary>One marked property of a shader.</summary>
        public readonly struct Target
        {
            /// <summary>Property name, for example "_GlowColor".</summary>
            public string Name { get; }
            /// <summary>Inspector name of the property.</summary>
            public string DisplayName { get; }
            /// <summary>Shader property ID.</summary>
            public int PropertyId { get; }
            /// <summary>Float, Range, Color or Vector.</summary>
            public ShaderPropertyType Type { get; }

            internal Target(string name, string displayName, ShaderPropertyType type)
            {
                Name = name;
                DisplayName = displayName;
                PropertyId = Shader.PropertyToID(name);
                Type = type;
            }

            /// <summary>True for a color property. Colors convert to linear space for the GPU.</summary>
            public bool IsColor => Type == ShaderPropertyType.Color;

            /// <summary>
            /// Floats of the value of one instance: 1 for a Float or Range property, 4 for a Color or Vector
            /// property. The shader must declare the property with the same HLSL type (float or float4), because the
            /// GPU reads the value of each instance with the size of the declared type.
            /// </summary>
            public int Components => Type == ShaderPropertyType.Color || Type == ShaderPropertyType.Vector ? 4 : 1;

            /// <summary>The HLSL type that the UNITY_DOTS_INSTANCED_PROP declaration must use.</summary>
            public string HlslType => Components == 1 ? "float" : "float4";
        }

        private static readonly Dictionary<Shader, Target[]> Cache = new();

        /// <summary>
        /// Returns the marked properties of the shader in Properties order. Textures and integers are not supported.
        /// </summary>
        public static IReadOnlyList<Target> Get(Shader shader)
        {
            if (!shader) return Array.Empty<Target>();
            if (Cache.TryGetValue(shader, out Target[] cached)) return cached;

            var targets = new List<Target>();
            for (int index = 0; index < shader.GetPropertyCount(); index++)
            {
                if (Array.IndexOf(shader.GetPropertyAttributes(index), AttributeName) < 0) continue;

                // Integer properties are int in HLSL. Effector values are floats, so only float types are targets.
                ShaderPropertyType type = shader.GetPropertyType(index);
                if (type == ShaderPropertyType.Texture || type == ShaderPropertyType.Int) continue;

                targets.Add(new Target(shader.GetPropertyName(index), shader.GetPropertyDescription(index), type));
            }
            Target[] result = targets.ToArray();
            Cache[shader] = result;
            return result;
        }

        /// <summary>True when the material shader marks the property for effectors.</summary>
        public static bool TryGet(Material material, int propertyId, out Target target)
        {
            target = default;
            if (!material) return false;

            foreach (Target candidate in Get(material.shader))
            {
                if (candidate.PropertyId != propertyId) continue;

                target = candidate;
                return true;
            }
            return false;
        }

        /// <summary>Returns the material value of a marked property. A float property fills X.</summary>
        public static Vector4 MaterialValue(Material material, Target target)
        {
            if (!material || !material.HasProperty(target.PropertyId)) return Vector4.zero;

            switch (target.Type)
            {
                case ShaderPropertyType.Float:
                case ShaderPropertyType.Range:
                    return new Vector4(material.GetFloat(target.PropertyId), 0f, 0f, 0f);
                case ShaderPropertyType.Color:
                    return material.GetColor(target.PropertyId);
                default:
                    return material.GetVector(target.PropertyId);
            }
        }

        /// <summary>Applies an operation to a material value.</summary>
        public static Vector4 Resolve(InstanceEffectorOperation operation, Vector4 value, Vector4 materialValue)
        {
            switch (operation)
            {
                case InstanceEffectorOperation.Set:
                    return value;
                case InstanceEffectorOperation.Multiply:
                    return Vector4.Scale(materialValue, value);
                case InstanceEffectorOperation.Add:
                    return materialValue + value;
                default:
                    return materialValue;
            }
        }

#if UNITY_EDITOR
        // Shaders can change while the editor runs, so the cache starts empty after each script reload and each shader
        // import (InstanceEffectorTargetImport).
        internal static void ClearCache()
        {
            Cache.Clear();
        }
#endif
    }
}
