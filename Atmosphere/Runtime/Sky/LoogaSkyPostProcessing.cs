using System;
using System.Collections.Generic;
using UnityEngine;
using UnityEngine.Rendering;

namespace LoogaSoft.Atmosphere
{
    /// <summary>
    /// Blends the post-processing profiles of a sky profile into one hidden global Volume. A time key changes only the
    /// values that the base profile also overrides, so each value has a start and an end to blend between.
    /// </summary>
    internal sealed class LoogaSkyPostProcessing : IDisposable
    {
        private GameObject _gameObject;
        private Volume _volume;
        private VolumeProfile _blended;
        private VolumeProfile _source;
        private readonly Dictionary<Type, VolumeComponent> _to = new Dictionary<Type, VolumeComponent>();

        /// <summary>The result that the hidden Volume shows, or null.</summary>
        internal VolumeProfile Blended => _blended;

        /// <summary>Evaluates the post-processing between two time keys. Without a base profile there is no Volume.</summary>
        public void Evaluate(LoogaSky sky, VolumeProfile baseProfile, VolumeProfile from, VolumeProfile to, float weight)
        {
            if (baseProfile == null)
            {
                Dispose();
                return;
            }

            if (_volume == null || _source != baseProfile || _blended.components.Count != baseProfile.components.Count)
            {
                Create(baseProfile);
            }

            _gameObject.layer = sky.gameObject.layer;
            _volume.priority = sky.PostProcessingPriority;
            for (int index = 0; index < baseProfile.components.Count; index++)
            {
                VolumeComponent source = baseProfile.components[index];
                VolumeComponent state = _blended.components[index];
                VolumeComponent target = _to[source.GetType()];
                state.active = source.active;
                ApplyKey(state, source, from);
                ApplyKey(target, source, to);
                target.Override(state, weight);
                for (int parameter = 0; parameter < state.parameters.Count; parameter++)
                {
                    state.parameters[parameter].overrideState = source.parameters[parameter].overrideState;
                }
            }
        }

        public void Dispose()
        {
            foreach (VolumeComponent component in _to.Values) CoreUtils.Destroy(component);
            _to.Clear();
            if (_blended != null)
            {
                foreach (VolumeComponent component in _blended.components) CoreUtils.Destroy(component);
                CoreUtils.Destroy(_blended);
            }

            CoreUtils.Destroy(_gameObject);
            _blended = null;
            _gameObject = null;
            _volume = null;
            _source = null;
        }

        private void Create(VolumeProfile baseProfile)
        {
            Dispose();
            _source = baseProfile;
            _blended = ScriptableObject.CreateInstance<VolumeProfile>();
            _blended.hideFlags = HideFlags.HideAndDontSave;
            foreach (VolumeComponent source in baseProfile.components)
            {
                VolumeComponent state = UnityEngine.Object.Instantiate(source);
                VolumeComponent target = UnityEngine.Object.Instantiate(source);
                state.hideFlags = HideFlags.HideAndDontSave;
                target.hideFlags = HideFlags.HideAndDontSave;
                _blended.components.Add(state);
                _to.Add(source.GetType(), target);
            }

            _gameObject = new GameObject("Looga Sky Post Processing") { hideFlags = HideFlags.HideAndDontSave };
            _volume = _gameObject.AddComponent<Volume>();
            _volume.isGlobal = true;
            _volume.sharedProfile = _blended;
        }

        // Sets every value that the base overrides: to the value of the key when the key overrides it, else to the base.
        private static void ApplyKey(VolumeComponent state, VolumeComponent source, VolumeProfile key)
        {
            VolumeComponent change = null;
            if (key != null)
            {
                for (int index = 0; index < key.components.Count; index++)
                {
                    if (key.components[index].GetType() == source.GetType() && key.components[index].active)
                    {
                        change = key.components[index];
                    }
                }
            }

            for (int index = 0; index < source.parameters.Count; index++)
            {
                VolumeParameter value = change != null && change.parameters[index].overrideState ?
                    change.parameters[index] : source.parameters[index];
                state.parameters[index].SetValue(value);
                state.parameters[index].overrideState = source.parameters[index].overrideState;
            }
        }
    }
}
