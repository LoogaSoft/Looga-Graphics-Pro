using System;
using UnityEngine;

namespace LoogaSoft.Instancing
{
    /// <summary>
    /// Sets how the shader motion (wind) of the renderers on this object shows in cached shadows, for plain renderers
    /// that the Looga Shadows caster tracking or a generator marks (instancing prototypes use
    /// <see cref="InstanceQualitySettings.ShadowMotion"/>). Automatic: a renderer whose material moves vertices stays
    /// dynamic. Animated: never a static shadow caster, also without detected motion. Static: a static shadow caster at
    /// rest, with frozen motion in every cached level. The engine caches a static caster in every cached level, so
    /// FreezeBeyond acts as Automatic here.
    /// </summary>
    // Edit mode too: the caster tracking runs there, and a removed component must refresh its renderers (OnDisable).
    [ExecuteAlways]
    [DisallowMultipleComponent]
    [AddComponentMenu("Looga/Shadow Motion Override")]
    public sealed class ShadowMotionOverride : MonoBehaviour
    {
        [SerializeField]
        [Tooltip("How shader motion shows in cached shadows. Automatic: wind materials stay dynamic. Animated: always " +
                 "dynamic. Static: cached with frozen motion. FreezeBeyond acts as Automatic for plain renderers.")]
        private InstanceShadowMotion _motion;

        /// <summary>Raised when the motion of a component changes or a component is enabled or disabled.</summary>
        public static event Action<ShadowMotionOverride> Changed;

        /// <summary>The motion of the renderers on this object.</summary>
        public InstanceShadowMotion Motion
        {
            get => _motion;
            set
            {
                if (_motion == value)
                    return;

                _motion = value;
                Changed?.Invoke(this);
            }
        }

        /// <summary>
        /// The motion for a renderer: the enabled component on its object, or Automatic. FreezeBeyond gives Automatic.
        /// </summary>
        public static InstanceShadowMotion Get(Renderer renderer)
        {
            if (!renderer || !renderer.TryGetComponent(out ShadowMotionOverride motion) || !motion.isActiveAndEnabled)
                return InstanceShadowMotion.Automatic;

            return motion._motion == InstanceShadowMotion.FreezeBeyond ? InstanceShadowMotion.Automatic : motion._motion;
        }

        #region Built-in
        private void OnEnable()
        {
            Changed?.Invoke(this);
        }

        private void OnDisable()
        {
            Changed?.Invoke(this);
        }

        private void OnValidate()
        {
            Changed?.Invoke(this);
        }
        #endregion
    }
}
