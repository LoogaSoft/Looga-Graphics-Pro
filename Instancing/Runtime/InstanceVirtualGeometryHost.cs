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

        /// <summary>
        /// True when the sink draws the instance. A sink can hold an instance before its data is on the GPU.
        /// Until then, the instance renderer draws the meshes of the population, so a route change shows no gap.
        /// </summary>
        bool Draws(int handle);
    }

    /// <summary>
    /// The connection between Looga Instancing and a virtual geometry renderer. With no sink, or with
    /// <see cref="Enabled"/> false, virtual geometry prototypes draw their meshes through the instance renderer.
    /// </summary>
    public static class InstanceVirtualGeometryHost
    {
        private static IInstanceVirtualGeometrySink s_Sink;
        private static bool s_Enabled = true;
        private static bool s_AllowSkeletonWind = true;
        private static bool s_AllowStillVegetation = true;

        /// <summary>
        /// Occurs after the sink, <see cref="Enabled"/>, <see cref="AllowSkeletonWind"/> or
        /// <see cref="AllowStillVegetation"/> changed. Instance renderers move their instances.
        /// </summary>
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

        /// <summary>
        /// True (default): virtual geometry prototypes whose vertices move with a wind skeleton (trees and plants drawn as
        /// skinned virtual geometry) draw through the sink. False: they draw their meshes, and the other virtual geometry
        /// prototypes stay on the sink. As the Unreal switch r.Nanite.AllowSkinnedMeshes: a lever to compare the skinned
        /// foliage on virtual geometry with its meshes. The value is not saved.
        /// </summary>
        public static bool AllowSkeletonWind
        {
            get => s_AllowSkeletonWind;
            set
            {
                if (s_AllowSkeletonWind == value) return;

                s_AllowSkeletonWind = value;
                Changed?.Invoke();
            }
        }

        /// <summary>
        /// True (default): still vegetation prototypes (Looga vegetation materials that move no vertex, such as rigid
        /// plants, trunks and logs) draw through the sink. False: they draw their meshes, and the other prototypes keep
        /// their route. A lever to compare still plants on virtual geometry with their meshes. The value is not saved.
        /// </summary>
        public static bool AllowStillVegetation
        {
            get => s_AllowStillVegetation;
            set
            {
                if (s_AllowStillVegetation == value) return;

                s_AllowStillVegetation = value;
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
