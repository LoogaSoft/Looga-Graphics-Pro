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
        bool DrawsShadows(EntityId lightInstanceId);

        /// <summary>Adds an instance and returns its handle.</summary>
        int Add(in VgInstance instance);

        /// <summary>
        /// Adds one instance of each part for each row. The result is the same as one Add call for each instance, in the
        /// order of the handles. An exception leaves no instance of the call in the sink.
        /// </summary>
        /// <param name="parts">The instances of a row. The method ignores LocalToWorld and CustomData.</param>
        /// <param name="transforms">The transforms of the parts of each row, row after row.</param>
        /// <param name="customData">The custom data of each row.</param>
        /// <param name="handles">Receives the handles in the order of the transforms.</param>
        void Add(ReadOnlySpan<VgInstance> parts, Matrix4x4[] transforms, Vector4[] customData, int[] handles)
        {
            int added = 0;
            try
            {
                for (; added < transforms.Length; added++)
                {
                    VgInstance instance = parts[added % parts.Length];
                    instance.LocalToWorld = transforms[added];
                    instance.CustomData = customData[added / parts.Length];
                    handles[added] = Add(instance);
                }
            }
            catch
            {
                while (added > 0) Remove(handles[--added]);
                throw;
            }
        }

        /// <summary>Moves an instance.</summary>
        void SetTransform(int handle, Matrix4x4 localToWorld);

        /// <summary>
        /// Gives an instance another shadow distance (<see cref="VgInstance.ShadowDistance"/>). A sink without shadow distances
        /// ignores the call.
        /// </summary>
        void SetShadowDistance(int handle, float distance)
        {
        }

        /// <summary>
        /// Gives an instance other custom data (<see cref="VgInstance.CustomData"/>): the per-instance material data of
        /// shaders with the tag LoogaInstanceAppearance = Data (_LoogaInstanceData).
        /// </summary>
        void SetCustomData(int handle, Vector4 customData);

        /// <summary>
        /// Gives an instance its per-instance material values (Looga Instancing material effectors): for each material
        /// slot of its mesh, valuesPerSlot float4s in the order of the shader tag VgInstanceProperties. An empty span
        /// removes them. A sink without per-instance values ignores the call.
        /// </summary>
        void SetInstanceProperties(int handle, ReadOnlySpan<Vector4> values, int valuesPerSlot)
        {
        }

        /// <summary>Removes an instance.</summary>
        void Remove(int handle);

        /// <summary>
        /// True when the sink draws the instance. A sink can hold an instance before its data is on the GPU.
        /// Until then, the instance renderer draws the meshes of the population, so a route change shows no gap.
        /// </summary>
        bool Draws(int handle);

        /// <summary>
        /// Adds a range of GPU-written instances that the sink reads from the shared instance store, and returns its
        /// handle. GPU-resident renderers use ranges instead of instances.
        /// </summary>
        int AddRange(in VgRange range);

        /// <summary>Gives a range its new place in the store after its block moved.</summary>
        void SetRangeStore(int handle, in VgRangeStore store);

        /// <summary>
        /// Gives a range another shadow distance (<see cref="VgRangeView.ShadowDistance"/>). A sink without shadow distances
        /// ignores the call.
        /// </summary>
        void SetRangeShadowDistance(int handle, float distance)
        {
        }

        /// <summary>Tells the sink that a GPU pass wrote new transforms into a range (shadow pages refill).</summary>
        void MarkRangeChanged(int handle);

        /// <summary>Removes a range.</summary>
        void RemoveRange(int handle);

        /// <summary>True when the sink draws the range (its data is on the GPU), as <see cref="Draws"/>.</summary>
        bool DrawsRange(int handle);

        /// <summary>
        /// Starts the search of the nearest instance of each mesh to the positions, for the texture streaming. The result
        /// comes some frames later. A sink without the search ignores the call.
        /// </summary>
        void RequestNearest(ReadOnlySpan<Vector3> positions)
        {
        }

        /// <summary>
        /// The distance from a position to the nearest instance of a mesh of the last search, divided by the scale of the
        /// instance. Only the geometry of the material slots counts (one bit each) when the sink can tell them apart. The distance is never larger than the real one at the time of the search.
        /// </summary>
        InstanceNearestState GetNearest(VgMeshData mesh, uint materialSlots, Vector3 position, out float distance)
        {
            distance = 0f;
            return InstanceNearestState.Unavailable;
        }
    }

    /// <summary>The result of <see cref="IInstanceVirtualGeometrySink.GetNearest"/>.</summary>
    public enum InstanceNearestState
    {
        /// <summary>The sink cannot search.</summary>
        Unavailable,
        /// <summary>The next result will have the distance (a new mesh or a camera cut).</summary>
        Waiting,
        Known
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
        private static bool s_AllowGpuRanges = true;

        /// <summary>
        /// Occurs after the sink, <see cref="Enabled"/>, <see cref="AllowSkeletonWind"/>,
        /// <see cref="AllowStillVegetation"/> or <see cref="AllowGpuRanges"/> changed. Instance renderers move their
        /// instances.
        /// </summary>
        public static event Action Changed;

        /// <summary>
        /// Occurs before a system takes the renderers below an object, for example a <see cref="SceneInstanceProvider"/>. A
        /// system that draws placed objects by itself gives them back.
        /// </summary>
        public static event Action<GameObject> SourcesClaimed;

        internal static void ClaimSources(GameObject root)
        {
            SourcesClaimed?.Invoke(root);
        }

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

        /// <summary>
        /// True (default): the instance ranges of GPU-resident renderers draw through the sink as ranges. False: they draw
        /// their meshes. A lever to compare GPU-resident details on virtual geometry with their meshes. The value is not
        /// saved.
        /// </summary>
        public static bool AllowGpuRanges
        {
            get => s_AllowGpuRanges;
            set
            {
                if (s_AllowGpuRanges == value) return;

                s_AllowGpuRanges = value;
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
