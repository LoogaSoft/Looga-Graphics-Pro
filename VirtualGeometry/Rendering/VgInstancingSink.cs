using System.Collections.Generic;
using LoogaSoft.Instancing;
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

        internal static void Attach(LoogaVirtualGeometryFeature feature)
        {
            if (!s_Features.Contains(feature))
            {
                s_Features.Add(feature);
            }
            InstanceVirtualGeometryHost.Attach(s_Sink);
        }

        internal static void Detach(LoogaVirtualGeometryFeature feature)
        {
            s_Features.Remove(feature);
            if (s_Features.Count == 0)
            {
                InstanceVirtualGeometryHost.Detach(s_Sink);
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
        public bool DrawsShadows(int lightInstanceId)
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
            return VgScene.Default.Add(instance);
        }

        public void SetTransform(int handle, Matrix4x4 localToWorld)
        {
            VgScene.Default.SetTransform(handle, localToWorld);
        }

        public void SetCustomData(int handle, Vector4 customData)
        {
            VgScene.Default.SetCustomData(handle, customData);
        }

        public void Remove(int handle)
        {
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
    }
}
