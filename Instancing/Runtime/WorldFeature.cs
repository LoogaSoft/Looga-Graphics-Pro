using UnityEngine;

namespace LoogaSoft.Instancing
{
    /// <summary>
    /// A feature of the whole world that sends its values to the shaders, such as wind. The component that owns it calls
    /// Start, Update and Stop. One feature of each type is current at a time. When it stops, another started one takes
    /// its place in its next update.
    /// </summary>
    /// <typeparam name="T">The type of the feature.</typeparam>
    public abstract class WorldFeature<T> where T : WorldFeature<T>
    {
        private bool _started;

        /// <summary>The feature that the shaders read, or null.</summary>
        public static T Current { get; private set; }

        /// <summary>Starts the feature. A feature that already runs does not change.</summary>
        /// <param name="owner">The component that owns the feature. A message about a second feature selects it.</param>
        public void Start(Object owner)
        {
            if (_started) return;

            _started = true;
            if (Current != null)
            {
                Debug.LogError(typeof(T).Name + " is on at two places. Only the first one applies.", owner);
                return;
            }
            Begin();
        }

        /// <summary>Stops the feature and removes its values from the shaders.</summary>
        public void Stop()
        {
            if (!_started) return;

            _started = false;
            if (!ReferenceEquals(Current, this)) return;

            Current = null;
            OnStop();
        }

        /// <summary>
        /// Sends the values again. The owner calls this in each frame, because a scene load or another tool can reset the
        /// global shader values.
        /// </summary>
        public void Update()
        {
            if (!_started) return;

            if (Current == null)
            {
                Begin();
            }
            else if (ReferenceEquals(Current, this))
            {
                Publish();
            }
        }

        /// <summary>Forgets the current feature. A type calls this when Play mode starts without a domain reload.</summary>
        protected static void ForgetCurrent()
        {
            Current = null;
        }

        /// <summary>Runs when this feature becomes the current one. Publish runs after it.</summary>
        protected virtual void OnStart() { }

        /// <summary>Runs when this feature is no longer the current one.</summary>
        protected abstract void OnStop();

        /// <summary>Sends the values to the shaders.</summary>
        protected abstract void Publish();

        private void Begin()
        {
            Current = (T)this;
            OnStart();
            Publish();
        }
    }
}
