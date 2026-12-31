using System;
using LoogaSoft.Instancing;
using UnityEngine;
using UnityEngine.Rendering;

namespace LoogaSoft.Lighting
{
    /// <summary>
    /// One shared wind for Looga vegetation. Material amplitudes remain the displacement limits. A
    /// <see cref="VegetationWindField"/> or another component with the settings owns it.
    /// </summary>
    public sealed class VegetationWind : WorldFeature<VegetationWind>
    {
        private static bool _subscribed;
        private static int _frame = -1;
        private static Vector4 _currentDirection;
        private static Vector4 _currentGust;
        private static Vector4 _currentWave;
        private static Vector4 _previousDirection;
        private static Vector4 _previousGust;
        private static Vector4 _previousWave;
        private static int _count;
        private static int _previousCount;
        private static readonly Vector4[] _positions = new Vector4[8];
        private static readonly Vector4[] _directions = new Vector4[8];
        private static readonly Vector4[] _oldPositions = new Vector4[8];
        private static readonly Vector4[] _oldDirections = new Vector4[8];

        /// <summary>The settings. A change applies in the next update.</summary>
        public VegetationWindSettings Settings { get; set; } = new();

        #region Feature
        protected override void OnStart()
        {
            if (!_subscribed)
            {
                RenderPipelineManager.beginCameraRendering += BeforeCamera;
                _subscribed = true;
            }
            // The first frame has no earlier wind, so the plants do not get a false motion.
            Send();
            CopyHistory();
            Upload();
        }

        protected override void OnStop()
        {
            Send();
        }

        protected override void Publish()
        {
            Send();
        }
        #endregion

        private static void BeforeCamera(ScriptableRenderContext context, Camera camera)
        {
            Send();
            if (Current == null && _previousDirection.w == 0)
            {
                RenderPipelineManager.beginCameraRendering -= BeforeCamera;
                _subscribed = false;
            }
        }

        private static void CopyHistory()
        {
            _previousDirection = _currentDirection;
            _previousGust = _currentGust;
            _previousWave = _currentWave;
            _previousCount = _count;
            Array.Copy(_positions, _oldPositions, 8);
            Array.Copy(_directions, _oldDirections, 8);
        }

        private static void Send()
        {
            if (_frame != Time.frameCount)
            {
                CopyHistory();
                _frame = Time.frameCount;
            }
            _count = 0;
            _currentDirection = Vector4.zero;
            _currentGust = Vector4.zero;
            _currentWave = Vector4.zero;
            VegetationWindSettings wind = Current?.Settings;
            if (wind != null)
            {
                var direction = Finite(wind.Direction) ? wind.Direction.normalized : Vector3.zero;
                _currentDirection = new Vector4(direction.x, direction.y, direction.z, 1);
                _currentGust = new Vector4(SafeUnit(wind.Strength), SafeUnit(wind.GustAmplitude),
                    float.IsFinite(wind.GustFrequency) ? Mathf.Max(0, wind.GustFrequency) : 0,
                    SafeUnit(wind.GustWaves));
                _currentWave = new Vector4(float.IsFinite(wind.GustWavelength) ? Mathf.Max(1, wind.GustWavelength) : 24,
                    SafeUnit(wind.Lean), float.IsFinite(wind.GustSize) ? Mathf.Max(1, wind.GustSize) : 70,
                    SafeUnit(wind.GustCoverage));
                foreach (var volume in wind.Volumes ?? Array.Empty<VegetationWindField.Volume>())
                {
                    if (_count == 8)
                    {
                        break;
                    }
                    if (!volume.Transform || !float.IsFinite(volume.Radius) || volume.Radius <= 0)
                    {
                        continue;
                    }
                    Vector3 position = volume.Transform.position;
                    Vector3 forward = volume.Transform.forward;
                    if (!Finite(position) || !Finite(forward))
                    {
                        continue;
                    }
                    _positions[_count] = new Vector4(position.x, position.y, position.z, volume.Radius);
                    _directions[_count++] = new Vector4(forward.x, forward.y, forward.z, SafeUnit(volume.Influence));
                }
            }
            Upload();
        }

        private static void Upload()
        {
            Shader.SetGlobalVector("_LoogaFieldDirection", _currentDirection);
            Shader.SetGlobalVector("_LoogaFieldGust", _currentGust);
            Shader.SetGlobalVector("_LoogaFieldPreviousDirection", _previousDirection);
            Shader.SetGlobalVector("_LoogaFieldPreviousGust", _previousGust);
            Shader.SetGlobalVector("_LoogaFieldWave", _currentWave);
            Shader.SetGlobalVector("_LoogaFieldPreviousWave", _previousWave);
            Shader.SetGlobalInteger("_LoogaFieldVolumeCount", _count);
            Shader.SetGlobalInteger("_LoogaFieldPreviousVolumeCount", _previousCount);
            Shader.SetGlobalVectorArray("_LoogaFieldPositions", _positions);
            Shader.SetGlobalVectorArray("_LoogaFieldDirections", _directions);
            Shader.SetGlobalVectorArray("_LoogaFieldPreviousPositions", _oldPositions);
            Shader.SetGlobalVectorArray("_LoogaFieldPreviousDirections", _oldDirections);
        }

        private static float SafeUnit(float value) => float.IsFinite(value) ? Mathf.Clamp01(value) : 0;
        private static bool Finite(Vector3 value) => float.IsFinite(value.x) && float.IsFinite(value.y) && float.IsFinite(value.z);

        [RuntimeInitializeOnLoadMethod(RuntimeInitializeLoadType.SubsystemRegistration)]
        private static void ResetState()
        {
            RenderPipelineManager.beginCameraRendering -= BeforeCamera;
            ForgetCurrent();
            _subscribed = false;
            _frame = -1;
            _count = _previousCount = 0;
            _currentDirection = _previousDirection = _currentGust = _previousGust = _currentWave = _previousWave = Vector4.zero;
            Upload();
        }
    }
}
