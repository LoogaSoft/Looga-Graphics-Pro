using System;
using System.Collections.Generic;
using LoogaSoft.Instancing;
using LoogaSoft.NativeMemory;
using LoogaSoft.Shadows;
using UnityEngine;

namespace LoogaSoft.VirtualGeometry
{
    /// <summary>
    /// The virtual geometry sink of Looga Instancing. The instances of virtual geometry prototypes go into
    /// <see cref="VgScene.Default"/>. Each <see cref="LoogaVirtualGeometryFeature"/> that can draw attaches the sink.
    /// The sink detaches when the last feature is disposed. The sink draws the views of its active features.
    /// </summary>
    internal sealed class VgInstancingSink : IInstanceVirtualGeometrySink
    {
        private static readonly VgInstancingSink s_Sink = new();
        private static readonly List<LoogaVirtualGeometryFeature> s_Features = new();
        // One flag for each instance handle of the default scene: this sink added it.
        private static readonly LoogaList<bool> s_Owned = new("VG instancing handles");

        internal static void Attach(LoogaVirtualGeometryFeature feature)
        {
            if (!s_Features.Contains(feature))
            {
                s_Features.Add(feature);
            }
            InstanceVirtualGeometryHost.Attach(s_Sink);
            VgPlacedObjects.Hook();
        }

        internal static void Detach(LoogaVirtualGeometryFeature feature)
        {
            s_Features.Remove(feature);
            if (s_Features.Count == 0)
            {
                InstanceVirtualGeometryHost.Detach(s_Sink);
            }
        }

        /// <summary>True when a feature that can draw wants the placed objects of the scenes.</summary>
        internal static bool DrawsPlacedObjects
        {
            get
            {
                foreach (LoogaVirtualGeometryFeature feature in s_Features)
                {
                    if (feature && feature.isActive && feature.DrawsPlacedObjects) return true;
                }
                return false;
            }
        }

        public bool DrawsCamera(Camera camera)
        {
            foreach (LoogaVirtualGeometryFeature feature in s_Features)
            {
                if (feature && feature.isActive && feature.DrawsCamera(camera)) return true;
            }
            return false;
        }

        // Looga Shadows draws the registered casters (the virtual geometry shadow caster among them) for one light.
        public bool DrawsShadows(EntityId lightInstanceId)
        {
            if (!LoogaShadowCasters.DrawsLight(lightInstanceId)) return false;

            foreach (LoogaVirtualGeometryFeature feature in s_Features)
            {
                if (feature && feature.isActive && feature.CastsShadows) return true;
            }
            return false;
        }

        public int Add(in VgInstance instance)
        {
            int handle = VgScene.Default.Add(instance);
            Own(handle);
            return handle;
        }

        public void Add(ReadOnlySpan<VgInstance> parts, Matrix4x4[] transforms, Vector4[] customData, int[] handles)
        {
            VgScene.Default.Add(parts, transforms, customData, handles);
            foreach (int handle in handles)
            {
                Own(handle);
            }
        }

        private static void Own(int handle)
        {
            while (s_Owned.Count <= handle)
            {
                s_Owned.Add(false);
            }
            s_Owned[handle] = true;
        }

        /// <summary>
        /// True when an instance of <see cref="VgScene.Default"/> comes from Looga Instancing. The ray scene of the global
        /// illumination takes such an instance from its instance renderer.
        /// </summary>
        internal static bool Owns(int handle)
        {
            return handle < s_Owned.Count && s_Owned[handle];
        }

        public void SetTransform(int handle, Matrix4x4 localToWorld)
        {
            VgScene.Default.SetTransform(handle, localToWorld);
        }

        public void SetShadowDistance(int handle, float distance)
        {
            VgScene.Default.SetShadowDistance(handle, distance);
        }

        public void SetCustomData(int handle, Vector4 customData)
        {
            VgScene.Default.SetCustomData(handle, customData);
        }

        public void SetInstanceProperties(int handle, ReadOnlySpan<Vector4> values, int valuesPerSlot)
        {
            VgScene.Default.SetInstanceProperties(handle, values, valuesPerSlot);
        }

        public void Remove(int handle)
        {
            s_Owned[handle] = false;
            VgScene.Default.Remove(handle);
        }

        public bool Draws(int handle)
        {
            return VgScene.Default.IsMeshResident(handle);
        }

        public int AddRange(in VgRange range)
        {
            return VgScene.Default.AddRange(range);
        }

        public void SetRangeStore(int handle, in VgRangeStore store)
        {
            VgScene.Default.SetRangeStore(handle, store);
        }

        public void SetRangeShadowDistance(int handle, float distance)
        {
            VgScene.Default.SetRangeShadowDistance(handle, distance);
        }

        public void MarkRangeChanged(int handle)
        {
            VgScene.Default.MarkRangeChanged(handle);
        }

        public void RemoveRange(int handle)
        {
            VgScene.Default.RemoveRange(handle);
        }

        public bool DrawsRange(int handle)
        {
            return VgScene.Default.IsRangeMeshResident(handle);
        }

        public void RequestNearest(ReadOnlySpan<Vector3> positions)
        {
            VgScene.Default.RequestNearest(positions);
        }

        public InstanceNearestState GetNearest(VgMeshData mesh, uint materialSlots, Vector3 position,
            out float distance)
        {
            return VgScene.Default.GetNearest(mesh, materialSlots, position, out distance);
        }
    }
}
