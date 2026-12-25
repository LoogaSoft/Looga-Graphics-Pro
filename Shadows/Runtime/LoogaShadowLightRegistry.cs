using System.Collections.Generic;
using UnityEngine;

namespace LoogaSoft.Shadows
{
    /// <summary>
    /// Maps authored light overrides without introducing a required scene singleton.
    /// </summary>
    internal static class LoogaShadowLightRegistry
    {
        private static readonly Dictionary<EntityId, LoogaShadowLight> Lights = new(4);

        public static void Register(LoogaShadowLight shadowLight)
        {
            Light light = shadowLight != null ? shadowLight.Light : null;
            if (light != null)
                Lights[light.GetEntityId()] = shadowLight;
        }

        public static void Unregister(LoogaShadowLight shadowLight)
        {
            Light light = shadowLight != null ? shadowLight.Light : null;
            if (light == null)
                return;

            EntityId lightId = light.GetEntityId();
            if (Lights.TryGetValue(lightId, out LoogaShadowLight current) && current == shadowLight)
                Lights.Remove(lightId);
        }

        public static bool TryGet(Light light, out LoogaShadowLight shadowLight)
        {
            shadowLight = null;
            if (light == null || !Lights.TryGetValue(light.GetEntityId(), out LoogaShadowLight candidate))
                return false;

            if (candidate == null || !candidate.isActiveAndEnabled)
            {
                Lights.Remove(light.GetEntityId());
                return false;
            }

            shadowLight = candidate;
            return true;
        }
    }
}
