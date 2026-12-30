using UnityEngine;
using UnityEngine.Rendering.Universal;
using UnityEngine.Serialization;

namespace LoogaSoft.VirtualGeometry
{
    /// <summary>
    /// The URP renderer feature of Looga virtual geometry. It draws the instances of <see cref="VgScene.Default"/> in
    /// Game and Scene view cameras through a <see cref="VgCameraRenderer"/>. Overlay, preview and reflection cameras do
    /// not draw virtual geometry. The feature also draws the virtual geometry prototypes of Looga Instancing: the
    /// instance renderers then skip those prototypes in the views that the feature draws.
    /// </summary>
    public sealed class LoogaVirtualGeometryFeature : ScriptableRendererFeature
    {
        [Tooltip("The largest projected error of a drawn cluster, in pixels. Smaller values draw more triangles.")]
        [Min(0.05f)]
        [SerializeField] private float _errorPixels = 1f;

        [Tooltip("The first capacity of the cluster lists (8 bytes per entry, 9 lists, shared by all cameras). " +
            "The lists grow when a frame needs more and shrink back to this value after low use.")]
        [Min(64)]
        [FormerlySerializedAs("_maximumVisibleClusters")]
        [SerializeField] private int _initialClusterCapacity = 1 << 18;

        [Tooltip("The largest capacity of the cluster lists. A frame that needs more does not draw some clusters.")]
        [Min(64)]
        [SerializeField] private int _maximumClusterCapacity = 4194303;

        [Tooltip("Clusters with a screen box of at most this many pixels (up to 64) take the software raster. " +
            "0 = hardware raster only. GPUs without 64-bit buffer atomics always use the hardware raster.")]
        [Range(0f, 64f)]
        [SerializeField] private float _softwarePixels = 64f;

        [Tooltip("Draws the shadow-casting instances into the Looga Shadows views of the main light. " +
            "Cached shadow levels keep them until an instance changes.")]
        [SerializeField] private bool _castShadows = true;

        [Tooltip("The largest projected error of a shadow cluster, in shadow texels. Smaller values draw more " +
            "triangles into the shadows. The cut does not depend on the camera.")]
        [Min(0.05f)]
        [SerializeField] private float _shadowErrorTexels = 1f;

        [Tooltip("The largest world error of a shadow cluster, in metres. 0 = no limit. In far shadow levels, where " +
            "one texel is large, smaller values keep the shadows of thin parts and draw more triangles.")]
        [Min(0f)]
        [SerializeField] private float _shadowErrorLimit = 0.25f;

        [Tooltip("The shadow error factor of moving wind trees near the camera. They draw into the shadows each " +
            "frame. 1 = full detail, larger = fewer triangles. Voxel clusters stay out of this cut.")]
        [Min(1f)]
        [SerializeField] private float _windShadowDetailCap = 4f;

        [Tooltip("Instances whose shadow footprint is under this many texels draw nothing into the coarsest shadow " +
            "levels, which keep their whole window (Unreal r.Shadow.Virtual.CoarsePagePixelThresholdStatic). 0 = off.")]
        [Min(0f)]
        [SerializeField] private float _coarseShadowPixels = 1f;

        [Tooltip("Moving wind instances whose shadow footprint is under this many texels draw nothing into the " +
            "dynamic views of the coarsest shadow levels (Unreal r.Shadow.Virtual.CoarsePagePixelThresholdDynamicNanite). " +
            "0 = off.")]
        [Min(0f)]
        [SerializeField] private float _coarseDynamicShadowPixels = 4f;

        [Tooltip("Shadow clusters with a texel box of at most this many shadow texels (up to 64) take the compute " +
            "raster in the shadow levels. 0 = hardware raster only.")]
        [Range(0f, 64f)]
        [SerializeField] private float _shadowSoftwarePixels = 64f;

        [Tooltip("Test setting: all clusters use the hardware raster, as on GPUs without 64-bit buffer atomics.")]
        [SerializeField] private bool _forceHardwareRaster;

        [Tooltip("Two-pass occlusion against the depth of the previous frame and of this frame.")]
        [SerializeField] private bool _occlusion = true;

        [Tooltip("Shades the materials that have a compute form (the Looga foliage and bark shaders) in compute for each " +
            "material bin, as Unreal 5.4 shades Nanite materials. Off: every material draws its resolve pixel pass.")]
        [SerializeField] private bool _computeShading = true;

        [Tooltip("Placed objects of the scenes draw as virtual geometry when their meshes and materials can, with no " +
            "component. Objects that cannot, and objects that move in Play mode, draw normally. The project rule (Project " +
            "Settings > LoogaSoft > Virtual Geometry) decides which meshes qualify. Off: only Looga Instancing sources.")]
        [SerializeField] private bool _drawPlacedObjects = true;

        [Tooltip("Shows clusters, levels, instances, triangles, the raster path or the occlusion pass over the " +
            "camera color.")]
        [SerializeField] private VgDebugView _debugView;

        [Tooltip("Also draws in Scene view cameras.")]
        [SerializeField] private bool _renderSceneView = true;

        private VgCameraRenderer _renderer;
        // The camera that this feature draws in its current culling, and the frame of that culling (see MarkCamera).
        private Camera _culledCamera;
        private int _culledFrame = -1;

        /// <summary>True when the feature shades its materials in compute (VgCameraRenderer.ComputeShading).</summary>
        public bool ComputeShading => _computeShading;

        /// <summary>
        /// True when the placed objects of the scenes draw as virtual geometry by themselves (<see cref="VgPlacedObjects"/>).
        /// </summary>
        public bool DrawsPlacedObjects => _drawPlacedObjects && Support is { Draws: true };

        /// <summary>The camera renderer of the feature. Null before Create.</summary>
        public VgCameraRenderer Renderer => _renderer;

        /// <summary>
        /// What virtual geometry can use on this device and in this renderer (made in Create). When it cannot draw, the
        /// feature draws nothing and Looga Instancing draws the meshes of its virtual geometry prototypes.
        /// </summary>
        public VgSupportReport Support { get; private set; }

        public override void Create()
        {
            _renderer?.Dispose();
            _renderer = new VgCameraRenderer();
            // A renderer asset change creates the renderer again: it keeps the camera list sizes of the last one.
            _renderer.RestoreCameraLists();
            Support = VgSupport.Get(_renderer, VgSupport.FindRendererData(this));
            VgSupport.LogOnce(Support);
            if (_renderer.IsSupported)
            {
                VgInstancingSink.Attach(this);
            }
            else
            {
                VgInstancingSink.Detach(this);
            }
        }

        public override void OnCameraPreCull(ScriptableRenderer renderer, in CameraData cameraData)
        {
            MarkCamera(cameraData.camera, cameraData.renderType == CameraRenderType.Overlay);
        }

        public override void AddRenderPasses(ScriptableRenderer renderer, ref RenderingData renderingData)
        {
            Camera camera = renderingData.cameraData.camera;
            if (_renderer == null || !ShouldRender(camera)) return;

            // An overlay camera draws over the color of its base camera, which already has the virtual geometry.
            if (renderingData.cameraData.renderType == CameraRenderType.Overlay) return;

            _renderer.ErrorPixels = _errorPixels;
            _renderer.MaximumClusterCapacity = _maximumClusterCapacity;
            _renderer.InitialClusterCapacity = _initialClusterCapacity;
            _renderer.DebugView = _debugView;
            _renderer.SoftwarePixels = _softwarePixels;
            _renderer.ForceHardwareRaster = _forceHardwareRaster;
            _renderer.CastShadows = _castShadows;
            _renderer.ShadowErrorTexels = _shadowErrorTexels;
            _renderer.ShadowErrorLimit = _shadowErrorLimit;
            _renderer.WindShadowDetailCap = _windShadowDetailCap;
            _renderer.CoarseShadowPixels = _coarseShadowPixels;
            _renderer.CoarseDynamicShadowPixels = _coarseDynamicShadowPixels;
            _renderer.ShadowSoftwarePixels = _shadowSoftwarePixels;
            _renderer.Occlusion = _occlusion;
            _renderer.ComputeShading = _computeShading;
            _renderer.AddPasses(renderer, camera);
            // The start window of the safe mode: only frames with content can crash in virtual geometry.
            if (!_renderer.Scene.IsEmpty)
            {
                VgSafeMode.FrameDrawn();
            }
        }

        protected override void Dispose(bool disposing)
        {
            VgInstancingSink.Detach(this);
            _renderer?.Dispose();
            _renderer = null;
        }

        /// <summary>
        /// Records the camera that URP culls next. URP calls <see cref="OnCameraPreCull"/> only for the cameras of the
        /// renderers that have this feature, right before their culling, where Looga Instancing asks
        /// <see cref="DrawsCamera"/>. So a camera of a renderer without the feature draws the Instancing meshes.
        /// </summary>
        internal void MarkCamera(Camera camera, bool overlay)
        {
            // An overlay camera draws over the color of its base camera and draws no virtual geometry itself.
            _culledCamera = _renderer != null && camera && !overlay && ShouldRender(camera) ? camera : null;
            _culledFrame = Time.renderedFrameCount;
        }

        /// <summary>True when the feature draws virtual geometry into this camera in its current culling.</summary>
        internal bool DrawsCamera(Camera camera)
        {
            return camera && camera == _culledCamera && _culledFrame == Time.renderedFrameCount;
        }

        /// <summary>True when the feature draws the shadows of the virtual geometry instances.</summary>
        internal bool CastsShadows => _renderer != null && _castShadows;

        private bool ShouldRender(Camera camera)
        {
            if (Support == null || !Support.Draws) return false;
            if (camera.cameraType == CameraType.Game) return true;

            return camera.cameraType == CameraType.SceneView && _renderSceneView;
        }
    }
}
