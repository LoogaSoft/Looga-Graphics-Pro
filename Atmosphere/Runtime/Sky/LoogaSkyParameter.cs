using System;
using UnityEngine;

namespace LoogaSoft.Atmosphere
{
    /// <summary>
    /// Limits of a number in the sky profile inspector. With a maximum, the inspector shows a slider.
    /// </summary>
    [AttributeUsage(AttributeTargets.Field)]
    public sealed class LoogaSkyLimitsAttribute : Attribute
    {
        public LoogaSkyLimitsAttribute(float min, float max = float.PositiveInfinity)
        {
            Min = min;
            Max = max;
        }

        public float Min { get; }
        public float Max { get; }
    }

    /// <summary>
    /// One value that a sky profile can set. A value that is not set stays as the scene component has it.
    /// </summary>
    [Serializable]
    public abstract class LoogaSkyParameter
    {
        [SerializeField] private bool _isSet;

        /// <summary>True when the profile sets this value.</summary>
        public bool IsSet
        {
            get => _isSet;
            set => _isSet = value;
        }

        /// <summary>
        /// Sets this value to a blend of two values of the same type. Returns true when it changed.
        /// </summary>
        internal abstract bool SetBlend(LoogaSkyParameter from, LoogaSkyParameter to, float weight);
    }

    /// <summary>
    /// A sky profile value with its type.
    /// </summary>
    [Serializable]
    public abstract class LoogaSkyParameter<T> : LoogaSkyParameter where T : IEquatable<T>
    {
        [SerializeField] private T _value;

        protected LoogaSkyParameter(T value)
        {
            _value = value;
        }

        public T Value
        {
            get => _value;
            set => _value = value;
        }

        /// <summary>Returns this value when it is set, else the value of the scene component.</summary>
        public T Or(T componentValue)
        {
            return IsSet ? _value : componentValue;
        }

        /// <summary>Sets the value and turns it on.</summary>
        public void Set(T value)
        {
            _value = value;
            IsSet = true;
        }

        internal sealed override bool SetBlend(LoogaSkyParameter from, LoogaSkyParameter to, float weight)
        {
            T blended = Blend(((LoogaSkyParameter<T>)from)._value, ((LoogaSkyParameter<T>)to)._value, weight);
            bool changed = !IsSet || !blended.Equals(_value);
            Set(blended);
            return changed;
        }

        protected abstract T Blend(T from, T to, float weight);
    }

    /// <summary>A number in a sky profile.</summary>
    [Serializable]
    public sealed class LoogaSkyFloat : LoogaSkyParameter<float>
    {
        public LoogaSkyFloat(float value) : base(value)
        {
        }

        protected override float Blend(float from, float to, float weight)
        {
            // The ends are exact, so a fixed time on a key gives the value of that key.
            return weight <= 0f ? from : weight >= 1f ? to : Mathf.LerpUnclamped(from, to, weight);
        }
    }

    /// <summary>A colour in a sky profile. It blends in linear space, as light does.</summary>
    [Serializable]
    public sealed class LoogaSkyColor : LoogaSkyParameter<Color>
    {
        public LoogaSkyColor(Color value) : base(value)
        {
        }

        protected override Color Blend(Color from, Color to, float weight)
        {
            return weight <= 0f ? from : weight >= 1f ? to : Color.LerpUnclamped(from.linear, to.linear, weight).gamma;
        }
    }

    /// <summary>A linear HDR colour or a set of coefficients in a sky profile.</summary>
    [Serializable]
    public sealed class LoogaSkyHdrColor : LoogaSkyParameter<Color>
    {
        public LoogaSkyHdrColor(Color value) : base(value)
        {
        }

        protected override Color Blend(Color from, Color to, float weight)
        {
            return weight <= 0f ? from : weight >= 1f ? to : Color.LerpUnclamped(from, to, weight);
        }
    }
}
