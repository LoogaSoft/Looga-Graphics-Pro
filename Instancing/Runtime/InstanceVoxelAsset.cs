using UnityEngine;
using UnityEngine.Experimental.Rendering;

namespace LoogaSoft.Instancing
{
    /// <summary>
    /// Baked voxel data of a tree for the far distance: coverage, colour, normal and surface values in a few levels.
    /// The voxel LOD of a prefab draws one box with this data. The source prefab stays unchanged.
    /// </summary>
    /// <remarks>
    /// Textures (all with <see cref="Levels"/> mip levels): <see cref="Albedo"/> RGB = surface colour (sRGB);
    /// <see cref="Density"/> R = extinction / <see cref="MaxExtinction"/>; <see cref="Normal"/> RGB = leaf axis * 0.5 + 0.5
    /// (no side; the length is 0.5 + 0.5 * the agreement of the normals on the axis), A = leaf transmission; <see cref="Surface"/> R = occlusion, G = smoothness, B = leaf share of the voxel.
    /// The extinction (per metre) gives the expected opacity of a ray: 1 - exp(-extinction * length).
    /// </remarks>
    [CreateAssetMenu(menuName = "Looga/Instancing/Voxel Asset", fileName = "Instance Voxels")]
    public sealed class InstanceVoxelAsset : ScriptableObject
    {
        [SerializeField] private GameObject _sourcePrefab;
        [SerializeField] private Texture3D _albedo;
        [SerializeField] private Texture3D _density;
        [SerializeField] private Texture3D _normal;
        [SerializeField] private Texture3D _surface;
        [SerializeField] private Vector3 _gridMin;
        [SerializeField] private Vector3 _gridSize;
        [SerializeField] private Vector3Int _dimensions;
        [SerializeField] private float _voxelSize;
        [SerializeField] private int _levels;
        [SerializeField] private float _maxExtinction;
        [Tooltip("Multiplier on the baked extinction. Higher = fuller crowns and shadows. " +
                 "3 matched the mesh footprint of test trees at 150-500 m.")]
        [SerializeField] private float _extinctionScale = 3f;
        [Tooltip("Multiplier on the noise threshold of the shadow march. Lower = fuller shadows. " +
                 "0.55 matched the mesh shadow footprint of test trees at 250-500 m.")]
        [SerializeField, Range(0.1f, 1f)] private float _shadowThresholdScale = 0.55f;
        [SerializeField] private int _filledVoxels;
        [SerializeField] private float _leafArea;
        [SerializeField] private float _barkArea;

        public GameObject SourcePrefab => _sourcePrefab;
        public Texture3D Albedo => _albedo;
        public Texture3D Density => _density;
        public Texture3D Normal => _normal;
        public Texture3D Surface => _surface;
        /// <summary>The minimum corner of the grid in the prefab root space.</summary>
        public Vector3 GridMin => _gridMin;
        /// <summary>The grid size in metres (dimensions times the voxel size).</summary>
        public Vector3 GridSize => _gridSize;
        /// <summary>The voxel count of level 0 on each axis.</summary>
        public Vector3Int Dimensions => _dimensions;
        /// <summary>The edge length of a level 0 voxel in metres.</summary>
        public float VoxelSize => _voxelSize;
        public int Levels => _levels;
        /// <summary>The extinction (per metre) that a density value of 1 encodes.</summary>
        public float MaxExtinction => _maxExtinction;
        public float ExtinctionScale => _extinctionScale;
        public float ShadowThresholdScale => _shadowThresholdScale;
        /// <summary>The level 0 voxels that hold a surface.</summary>
        public int FilledVoxels => _filledVoxels;
        /// <summary>The leaf area in square metres that the bake kept (after the alpha test).</summary>
        public float LeafArea => _leafArea;
        /// <summary>The bark area in square metres that the bake kept.</summary>
        public float BarkArea => _barkArea;

        /// <summary>The GPU memory of the four textures with their levels, in bytes.</summary>
        public long GpuBytes => TextureBytes(_albedo) + TextureBytes(_density) + TextureBytes(_normal) + TextureBytes(_surface);

        /// <summary>Checks that the textures and the grid agree.</summary>
        public bool TryValidate(out string reason)
        {
            if (!_albedo || !_density || !_normal || !_surface)
            {
                reason = "The voxel asset needs albedo, density, normal and surface textures.";
                return false;
            }
            foreach (Texture3D texture in new[] { _albedo, _density, _normal, _surface })
            {
                if (texture.width != _dimensions.x || texture.height != _dimensions.y || texture.depth != _dimensions.z ||
                    texture.mipmapCount != _levels)
                {
                    reason = texture.name + " does not match the grid dimensions or the level count.";
                    return false;
                }
            }
            if (_voxelSize <= 0f || _maxExtinction <= 0f || _levels < 1)
            {
                reason = "The voxel size, the maximum extinction and the level count must be positive.";
                return false;
            }
            reason = null;
            return true;
        }

        /// <summary>
        /// Sets the voxel textures and grid values on a material of the LoogaSoft/Foliage Voxel shader.
        /// The other material values usually come from the leaf material of the source prefab.
        /// </summary>
        public void ApplyTo(Material material)
        {
            if (!material) throw new System.ArgumentNullException(nameof(material));

            material.SetTexture(AlbedoId, _albedo);
            material.SetTexture(DensityId, _density);
            material.SetTexture(NormalId, _normal);
            material.SetTexture(SurfaceId, _surface);
            material.SetVector(GridMinId, new Vector4(_gridMin.x, _gridMin.y, _gridMin.z, _levels));
            material.SetVector(GridSizeId, new Vector4(_gridSize.x, _gridSize.y, _gridSize.z, _voxelSize));
            material.SetVector(ParamsId, new Vector4(_maxExtinction * _extinctionScale, _shadowThresholdScale, 0f, 0f));
        }

        /// <summary>Creates a box mesh over the grid (object space of the source prefab). The caller owns the mesh.</summary>
        public Mesh CreateBoxMesh()
        {
            Vector3 min = _gridMin;
            Vector3 max = _gridMin + _gridSize;
            var corners = new Vector3[8];
            for (int corner = 0; corner < 8; corner++)
            {
                corners[corner] = new Vector3((corner & 1) == 0 ? min.x : max.x, (corner & 2) == 0 ? min.y : max.y,
                    (corner & 4) == 0 ? min.z : max.z);
            }
            // Outward faces with clockwise front faces. The shader draws the back faces.
            int[] triangles =
            {
                0, 2, 3, 0, 3, 1, 4, 5, 7, 4, 7, 6, 0, 1, 5, 0, 5, 4,
                2, 6, 7, 2, 7, 3, 0, 4, 6, 0, 6, 2, 1, 3, 7, 1, 7, 5
            };
            var mesh = new Mesh { name = name + " Box", vertices = corners, triangles = triangles };
            mesh.RecalculateNormals();
            mesh.RecalculateBounds();
            return mesh;
        }

        private static readonly int AlbedoId = Shader.PropertyToID("_VoxelAlbedo");
        private static readonly int DensityId = Shader.PropertyToID("_VoxelDensity");
        private static readonly int NormalId = Shader.PropertyToID("_VoxelNormal");
        private static readonly int SurfaceId = Shader.PropertyToID("_VoxelSurface");
        private static readonly int GridMinId = Shader.PropertyToID("_VoxelGridMin");
        private static readonly int GridSizeId = Shader.PropertyToID("_VoxelGridSize");
        private static readonly int ParamsId = Shader.PropertyToID("_VoxelParams");

        /// <summary>The GPU memory of one 3D texture with all its mip levels, in bytes.</summary>
        public static long TextureBytes(Texture3D texture)
        {
            if (!texture) return 0;

            GraphicsFormat format = texture.graphicsFormat;
            long blockBytes = GraphicsFormatUtility.GetBlockSize(format);
            int blockWidth = (int)GraphicsFormatUtility.GetBlockWidth(format);
            int blockHeight = (int)GraphicsFormatUtility.GetBlockHeight(format);
            long bytes = 0;
            for (int mip = 0; mip < texture.mipmapCount; mip++)
            {
                int width = Mathf.Max(1, texture.width >> mip);
                int height = Mathf.Max(1, texture.height >> mip);
                int depth = Mathf.Max(1, texture.depth >> mip);
                bytes += (long)((width + blockWidth - 1) / blockWidth) * ((height + blockHeight - 1) / blockHeight) * depth * blockBytes;
            }
            return bytes;
        }

#if UNITY_EDITOR
        internal void Configure(GameObject source, Texture3D albedo, Texture3D density, Texture3D normal, Texture3D surface,
            Vector3 gridMin, float voxelSize, Vector3Int dimensions, int levels, float maxExtinction, float extinctionScale,
            int filledVoxels, float leafArea, float barkArea)
        {
            _extinctionScale = extinctionScale;
            _sourcePrefab = source;
            _albedo = albedo;
            _density = density;
            _normal = normal;
            _surface = surface;
            _gridMin = gridMin;
            _voxelSize = voxelSize;
            _dimensions = dimensions;
            _gridSize = (Vector3)dimensions * voxelSize;
            _levels = levels;
            _maxExtinction = maxExtinction;
            _filledVoxels = filledVoxels;
            _leafArea = leafArea;
            _barkArea = barkArea;
        }
#endif
    }
}
