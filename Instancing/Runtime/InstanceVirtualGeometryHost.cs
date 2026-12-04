using System;
using LoogaSoft.VirtualGeometry;
using UnityEngine;

namespace LoogaSoft.Instancing
{
    /// <summary>
    /// A virtual geometry renderer that draws the instances of virtual geometry prototypes (see
    /// <see cref="InstanceVirtualGeometry"/>). Looga Virtual Geometry implements it. Instance renderers add their
    /// instances to the sink and skip their own draws in the views that the sink draws.
    /// </summary>
    /// <remarks>Main thread. The view queries run in the culling callbacks, so they must be fast.</remarks>
    public interface IInstanceVirtualGeometrySink
    {
        /// <summary>True when the sink draws its instances into the color and depth of this camera.</summary>
        bool DrawsCamera(Camera camera);

        /// <summary>
        /// True when the sink draws the shadows of its instances for this light in the frame of the current camera.
        /// </summary>
        bool DrawsShadows(int lightInstanceId);

        /// <summary>Adds an instance and returns its handle.</summary>
        int Add(in VgInstance instance);

        /// <summary>Moves an instance.</summary>
        void SetTransform(int handle, Matrix4x4 localToWorld);

        /// <summary>
        /// Gives an instance other custom data (<see cref="VgInstance.CustomData"/>): the per-instance material data of
        /// shaders with the tag LoogaInstanceAppearance = Data (_LoogaInstanceData).
        /// </summary>
        void SetCustomData(int handle, Vector4 customData);

        /// <summary>Removes an instance.</summary>
        void Remove(int handle);
    }

    /// <summary>
    /// The connection between Looga Instancing and a virtual geometry renderer. With no sink, or with
    /// <see cref="Enabled"/> false, virtual geometry prototypes draw their meshes through the instance renderer.
    /// </summary>
    public static class InstanceVirtualGeometryHost
    {
        private static IInstanceVirtualGeometrySink s_Sink;
        private static bool s_Enabled = true;

        /// <summary>Occurs after the sink or <see cref="Enabled"/> changed. Instance renderers move their instances.</summary>
        public static event Action Changed;

        /// <summary>The attached sink, or null.</summary>
        public static IInstanceVirtualGeometrySink Sink => s_Sink;

        /// <summary>
        /// The sink that gets the instances: the attached sink while <see cref="Enabled"/> is true, otherwise null.
        /// </summary>
        public static IInstanceVirtualGeometrySink ActiveSink => s_Enabled ? s_Sink : null;

        /// <summary>
        /// True (default): virtual geometry prototypes draw through the attached sink. False: all of them draw their
        /// meshes through the instance renderers. The value is not saved.
        /// </summary>
        public static bool Enabled
        {
            get => s_Enabled;
            set
            {
                if (s_Enabled == value) return;

                s_Enabled = value;
                Changed?.Invoke();
            }
        }

        /// <summary>Attaches a sink. It replaces the attached sink, whose instances move to the new sink.</summary>
        public static void Attach(IInstanceVirtualGeometrySink sink)
        {
            if (sink == null) throw new ArgumentNullException(nameof(sink));
            if (ReferenceEquals(s_Sink, sink)) return;

            s_Sink = sink;
            Changed?.Invoke();
        }

        /// <summary>Detaches the sink. Its instances go back to the instance renderers. Other sinks are ignored.</summary>
        public static void Detach(IInstanceVirtualGeometrySink sink)
        {
            if (sink == null || !ReferenceEquals(s_Sink, sink)) return;

            s_Sink = null;
            Changed?.Invoke();
        }
    }
}
