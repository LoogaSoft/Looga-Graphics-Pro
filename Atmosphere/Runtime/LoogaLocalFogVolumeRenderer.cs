using System.Collections.Generic;
using System.Runtime.InteropServices;
using UnityEngine;

namespace LoogaSoft.Atmosphere
{
    /// <summary>
    /// Uploads the local fog volumes that one camera sees, sorted back to front (the order of the Unreal composite),
    /// and sets the globals that the fog pass, transparent shaders and the volumetric fog read.
    /// </summary>
    internal sealed class LoogaLocalFogVolumeRenderer
    {
        public const int MaxVisible = 64;
        // Unreal r.LocalFogVolume.MaxDensityIntoVolumetricFog: 0.01 per cm.
        public const float MaxDensityIntoVolumetricFog = 1f;

        public static readonly int VolumesId = Shader.PropertyToID("_LoogaLocalFogVolumes");
        public static readonly int ParamsId = Shader.PropertyToID("_LoogaLocalFogVolumeParams");

        [StructLayout(LayoutKind.Sequential)]
        private struct VolumeData
        {
            public Vector4 CenterRadius;
            public Vector4 UpStart;
            public Vector4 Density;
            public Vector4 AlbedoPhase;
            public Vector4 Emissive;
        }

        private readonly Dictionary<Camera, GraphicsBuffer> _buffers = new Dictionary<Camera, GraphicsBuffer>();
        private readonly List<Camera> _removed = new List<Camera>();
        private readonly VolumeData[] _data = new VolumeData[MaxVisible];
        private readonly LoogaLocalFogVolume[] _visible = new LoogaLocalFogVolume[MaxVisible];
        private readonly float[] _distances = new float[MaxVisible];
        private readonly Plane[] _planes = new Plane[6];

        /// <summary>
        /// The buffer of the last camera. It always exists after <see cref="Setup"/>, also when it holds no volume.
        /// </summary>
        public GraphicsBuffer Buffer { get; private set; }

        public int Count { get; private set; }

        public Vector4 Params { get; private set; }

        /// <summary>
        /// Culls, sorts and uploads the volumes of one camera.
        /// </summary>
        /// <param name="globalStartDistance">Distance in m before which no local fog volume shows (Unreal
        /// r.LocalFogVolume.GlobalStartDistance).</param>
        public void Setup(Camera camera, float globalStartDistance)
        {
            ReleaseDestroyedCameras();
            if (!_buffers.TryGetValue(camera, out GraphicsBuffer buffer) || buffer == null || !buffer.IsValid())
            {
                buffer = new GraphicsBuffer(GraphicsBuffer.Target.Structured, MaxVisible, Marshal.SizeOf<VolumeData>())
                {
                    name = "Looga Local Fog Volumes"
                };
                _buffers[camera] = buffer;
            }

            Vector3 cameraPosition = camera.transform.position;
            GeometryUtility.CalculateFrustumPlanes(camera, _planes);
            int count = 0;
            IReadOnlyList<LoogaLocalFogVolume> all = LoogaLocalFogVolume.All;
            for (int index = 0; index < all.Count && count < MaxVisible; index++)
            {
                LoogaLocalFogVolume volume = all[index];
                float radius = volume.Radius;
                if (radius <= 0f) continue;

                Vector3 center = volume.transform.position;
                if (!GeometryUtility.TestPlanesAABB(_planes, new Bounds(center, Vector3.one * (2f * radius)))) continue;

                // Back to front: the farthest first.
                float distance = (center - cameraPosition).sqrMagnitude;
                int slot = count++;
                while (slot > 0 && _distances[slot - 1] < distance)
                {
                    _distances[slot] = _distances[slot - 1];
                    _visible[slot] = _visible[slot - 1];
                    slot--;
                }

                _distances[slot] = distance;
                _visible[slot] = volume;
            }

            for (int index = 0; index < count; index++)
            {
                LoogaLocalFogVolume volume = _visible[index];
                Transform transform = volume.transform;
                Vector3 center = transform.position;
                Vector3 up = transform.up;
                Color albedo = volume.Albedo.linear;
                Color emissive = volume.Emissive.linear;
                _data[index] = new VolumeData
                {
                    CenterRadius = new Vector4(center.x, center.y, center.z, volume.Radius),
                    UpStart = new Vector4(up.x, up.y, up.z, volume.StartDistance),
                    // Unreal: the height falloff UI value x 0.01 is the falloff for each unit of radius.
                    Density = new Vector4(volume.RadialFogDensity, volume.HeightFogDensity,
                        Mathf.Max(volume.HeightFogFalloff, 1f) * 0.01f, volume.HeightFogOffset),
                    AlbedoPhase = new Vector4(albedo.r, albedo.g, albedo.b, volume.ScatteringDistribution),
                    Emissive = new Vector4(emissive.r, emissive.g, emissive.b, 0f)
                };
                _visible[index] = null;
            }

            if (count > 0) buffer.SetData(_data, 0, 0, count);
            Buffer = buffer;
            Count = count;
            Params = new Vector4(count, Mathf.Max(0f, globalStartDistance), MaxDensityIntoVolumetricFog, 0f);
            Shader.SetGlobalBuffer(VolumesId, buffer);
            Shader.SetGlobalVector(ParamsId, Params);
        }

        public void Dispose()
        {
            foreach (GraphicsBuffer buffer in _buffers.Values) buffer?.Release();
            _buffers.Clear();
            Buffer = null;
            Count = 0;
            Shader.SetGlobalVector(ParamsId, Vector4.zero);
        }

        private void ReleaseDestroyedCameras()
        {
            _removed.Clear();
            foreach (KeyValuePair<Camera, GraphicsBuffer> entry in _buffers)
            {
                if (entry.Key == null) _removed.Add(entry.Key);
            }

            foreach (Camera camera in _removed)
            {
                _buffers[camera]?.Release();
                _buffers.Remove(camera);
            }
        }
    }
}
