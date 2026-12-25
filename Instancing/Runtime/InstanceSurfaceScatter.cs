using System;
using System.Collections.Generic;
using UnityEngine;
#if UNITY_EDITOR
using Unity.Collections;
using Unity.Mathematics;
using UnityEditor;
using UnityEditor.SceneManagement;
using Random = Unity.Mathematics.Random;
#endif

namespace LoogaSoft.Instancing
{
    /// <summary>
    /// Places plants on the surfaces of other objects, for example vines that hang from giant trees, fallen trunks and
    /// overhanging rocks. The points of a host prefab are found once (<see cref="SurfacePointSampler"/>), and each copy
    /// of the prefab takes its own part of them, as Mesh Sampler and Copy Points in Unreal PCG.
    /// </summary>
    /// <remarks>
    /// The placements go into the <see cref="InstanceSet"/> on this GameObject, and a scene save stores them. The editor
    /// places again when the settings, the host prefabs, their poses or the placements of the host set change. A player
    /// only reads the stored placements. Hosts must stand upright, because the free space is measured in host space.
    /// </remarks>
    [ExecuteAlways, DisallowMultipleComponent]
    [RequireComponent(typeof(InstanceSet))]
    [AddComponentMenu("Looga/Instancing/Instance Surface Scatter")]
    public sealed class InstanceSurfaceScatter : MonoBehaviour
    {
        /// <summary>One plant that the scatter can place. Its pivot is the point that touches the surface.</summary>
        [Serializable]
        public sealed class Plant
        {
            [SerializeField] private GameObject _prefab;
            [Tooltip("Share of the points that take this plant, relative to the other plants that fit.")]
            [SerializeField, Min(0f)] private float _weight = 1f;
            [SerializeField] private Vector2 _scale = Vector2.one;
            [Tooltip("Surface angle from straight up, in degrees: 0 = top, 90 = side, 180 = underside.")]
            [SerializeField] private Vector2 _angle = new(60f, 180f);
            [Tooltip("On: the front of the plant looks away from the surface. Off: random turn.")]
            [SerializeField] private bool _facesOutward;
            [Tooltip("Turn of the front in degrees. 0 = local +Z, 180 = local -Z.")]
            [SerializeField, Range(-180f, 180f)] private float _frontYaw;

            public GameObject Prefab => _prefab;
            public float Weight => _weight;
            public Vector2 Scale => _scale;
            public Vector2 Angle => _angle;
            public bool FacesOutward => _facesOutward;
            public float FrontYaw => _frontYaw;

            public Plant()
            {
            }

            public Plant(GameObject prefab, float weight, Vector2 scale, Vector2 angle)
            {
                _prefab = prefab;
                _weight = weight;
                _scale = scale;
                _angle = angle;
            }

            /// <summary>Sets if the front looks away from the surface, and the turn of the front in degrees.</summary>
            public void SetFacing(bool facesOutward, float frontYaw)
            {
                _facesOutward = facesOutward;
                _frontYaw = frontYaw;
            }
        }

        [Header("Hosts")]
        [Tooltip("Instance set with host placements, for example the placements of a stamp world.")]
        [SerializeField] private InstanceSet _hostSet;
        [Tooltip("Prefabs of the host set that carry plants.")]
        [SerializeField] private List<GameObject> _hostPrefabs = new();
        [Tooltip("Scene objects that carry plants: each active prefab instance directly under this object.")]
        [SerializeField] private Transform _hostRoot;
        [Tooltip("Only surfaces with these materials carry plants, for example bark and not leaves. Empty = all.")]
        [SerializeField] private List<Material> _hostMaterials = new();
        [Tooltip("Level of detail of the hosts that gives the surface.")]
        [SerializeField, Range(0, 7)] private int _hostLod = 1;
        [Tooltip("Height of the ground above the origin of a host, in meters at host scale 1.")]
        [SerializeField] private float _groundHeight;

        [Header("Plants")]
        [SerializeField] private List<Plant> _plants = new();

        [Header("Points")]
        [Tooltip("Tried points for each square meter of surface, at host scale 1.")]
        [SerializeField, Min(0f)] private float _density = 0.5f;
        [Tooltip("Smallest distance between two plants, in meters at host scale 1.")]
        [SerializeField, Min(0.05f)] private float _spacing = 1f;
        [Tooltip("Height above the ground of the host, in meters at host scale 1.")]
        [SerializeField] private Vector2 _height = new(2f, 1000f);
        [Tooltip("Smallest free space below a point, in meters at host scale 1. A plant that is longer than the free " +
                 "space is not placed there.")]
        [SerializeField, Min(0f)] private float _freeSpace = 2f;
        [SerializeField] private int _seed = 1;

        [Header("Clumps")]
        [Tooltip("Share of the points that carry a plant.")]
        [SerializeField, Range(0f, 1f)] private float _coverage = 0.6f;
        [Tooltip("Size of the clumps and of the gaps between them, in meters.")]
        [SerializeField, Min(0.5f)] private float _clumpSize = 8f;

        [Header("Output")]
        [Tooltip("Group of the placements, for example a grade group. 0 = none.")]
        [SerializeField, Range(0, InstanceSet.MaxGroup)] private int _group;

        // Hash of the inputs of the stored placements.
#pragma warning disable 0414 // Only the editor reads it.
        [SerializeField, HideInInspector] private string _builtHash = "";
#pragma warning restore 0414

        /// <summary>Sets where the plants grow. A null set or root gives no hosts.</summary>
        public void SetHosts(InstanceSet set, IEnumerable<GameObject> prefabs, Transform root,
            IEnumerable<Material> materials, int lod, float groundHeight)
        {
            _hostSet = set;
            _hostPrefabs = new List<GameObject>(prefabs ?? Array.Empty<GameObject>());
            _hostRoot = root;
            _hostMaterials = new List<Material>(materials ?? Array.Empty<Material>());
            _hostLod = Mathf.Clamp(lod, 0, 7);
            _groundHeight = groundHeight;
        }

        /// <summary>Replaces the plants.</summary>
        public void SetPlants(IEnumerable<Plant> plants)
        {
            _plants = new List<Plant>(plants);
        }

        /// <summary>Sets the point rules. Distances are in meters at host scale 1.</summary>
        public void SetPoints(float density, float spacing, Vector2 height, float freeSpace, int seed)
        {
            _density = Mathf.Max(0f, density);
            _spacing = Mathf.Max(0.05f, spacing);
            _height = height;
            _freeSpace = Mathf.Max(0f, freeSpace);
            _seed = seed;
        }

        /// <summary>Sets the share of the points with a plant and the clump size in meters.</summary>
        public void SetClumps(float coverage, float clumpSize)
        {
            _coverage = Mathf.Clamp01(coverage);
            _clumpSize = Mathf.Max(0.5f, clumpSize);
        }

        public void SetGroup(int group)
        {
            _group = Mathf.Clamp(group, 0, InstanceSet.MaxGroup);
        }

#if UNITY_EDITOR
        // Time between two checks of the inputs, in seconds.
        private const double CheckInterval = 0.5;

        private double _nextCheck;
        private int _checkedKey;
        private bool _checked;

        #region Built-in
        private void OnEnable()
        {
            EditorApplication.update += CheckInputs;
        }

        private void OnDisable()
        {
            EditorApplication.update -= CheckInputs;
        }

        private void OnValidate()
        {
            _checked = false;
        }
        #endregion

        #region Update
        // Reads only a revision and the host poses. A changed key makes the full hash, and a changed hash places again.
        private void CheckInputs()
        {
            double now = EditorApplication.timeSinceStartup;
            if (now < _nextCheck || Application.isPlaying) return;

            _nextCheck = now + CheckInterval;
            int key = _hostSet ? _hostSet.Revision : 0;
            if (_hostRoot)
            {
                foreach (Transform host in _hostRoot)
                {
                    key = HashCode.Combine(key, host.localToWorldMatrix, host.gameObject.activeInHierarchy);
                }
            }
            // The host set changes many times while a stamp world updates: wait until one interval has no change.
            bool settled = key == _checkedKey;
            _checkedKey = key;
            if (!settled)
            {
                _checked = false;
            }
            else if (!_checked)
            {
                _checked = true;
                Rebuild(false);
            }
        }

        /// <summary>Places the plants again when an input changed, or always with force. Editor only.</summary>
        /// <returns>The number of placements.</returns>
        public int Rebuild(bool force)
        {
            var hosts = new List<(GameObject Prefab, Matrix4x4 Pose)>();
            CollectHosts(hosts);
            string hash = InputHash(hosts);
            var set = GetComponent<InstanceSet>();
            if (!force && hash == _builtHash) return set.PlacementCount;

            var lengths = new List<float>();
            foreach (Plant plant in _plants)
            {
                lengths.Add(plant.Prefab ? HangingLength(plant.Prefab) : 0f);
            }
            var points = new Dictionary<GameObject, List<SurfacePointSampler.Point>>();
            var placements = new Dictionary<GameObject, List<InstanceSet.Placement>>();
            foreach ((GameObject prefab, Matrix4x4 pose) in hosts)
            {
                if (!points.TryGetValue(prefab, out List<SurfacePointSampler.Point> hostPoints))
                {
                    hostPoints = SampleHost(prefab);
                    points.Add(prefab, hostPoints);
                }
                PlaceOnHost(hostPoints, pose, lengths, placements);
            }
            foreach (KeyValuePair<GameObject, List<InstanceSet.Placement>> pair in placements)
            {
                if (!set.MatchesEntry(this, pair.Key, pair.Value, false, _group))
                {
                    set.SetEntry(this, pair.Key, pair.Value, false, _group);
                }
            }
            set.RemoveOtherPrototypes(this, placements.Keys);
            _builtHash = hash;
            EditorUtility.SetDirty(this);
            EditorUtility.SetDirty(set);
            EditorSceneManager.MarkSceneDirty(gameObject.scene);
            return set.PlacementCount;
        }

        private void CollectHosts(List<(GameObject, Matrix4x4)> hosts)
        {
            if (_hostSet)
            {
                Matrix4x4 setToWorld = _hostSet.transform.localToWorldMatrix;
                foreach (GameObject prefab in _hostPrefabs)
                {
                    if (!prefab) continue;

                    foreach (InstanceSet.Placement placement in _hostSet.CopyPlacements(prefab))
                    {
                        hosts.Add((prefab, setToWorld * Matrix4x4.TRS(placement.Position,
                            Quaternion.Euler(placement.EulerAngles), placement.Scale)));
                    }
                }
            }
            if (!_hostRoot) return;

            foreach (Transform host in _hostRoot)
            {
                if (!host.gameObject.activeInHierarchy) continue;

                GameObject prefab = PrefabUtility.GetCorrespondingObjectFromSource(host.gameObject);
                if (prefab)
                {
                    hosts.Add((prefab, host.localToWorldMatrix));
                }
            }
        }

        private string InputHash(List<(GameObject Prefab, Matrix4x4 Pose)> hosts)
        {
            // The stored hash is not an input.
            string built = _builtHash;
            _builtHash = "";
            string settings = EditorJsonUtility.ToJson(this);
            _builtHash = built;

            var hash = new Hash128();
            hash.Append(settings);
            var prefabs = new HashSet<GameObject>();
            foreach ((GameObject prefab, Matrix4x4 pose) in hosts)
            {
                for (int i = 0; i < 16; i++)
                {
                    hash.Append(pose[i]);
                }
                if (prefabs.Add(prefab))
                {
                    AppendAsset(ref hash, prefab);
                }
            }
            foreach (Plant plant in _plants)
            {
                if (plant.Prefab)
                {
                    AppendAsset(ref hash, plant.Prefab);
                }
            }
            return hash.ToString();
        }

        private static void AppendAsset(ref Hash128 hash, GameObject prefab)
        {
            string path = AssetDatabase.GetAssetPath(prefab);
            if (string.IsNullOrEmpty(path)) return;

            hash.Append(path);
            hash.Append(AssetDatabase.GetAssetDependencyHash(path).ToString());
        }
        #endregion

        #region Host points
        // The renderers of one level of detail, or all renderers of a prefab without a LOD group.
        private static Renderer[] LodRenderers(GameObject prefab, int lod)
        {
            if (!prefab.TryGetComponent(out LODGroup group)) return prefab.GetComponentsInChildren<Renderer>();

            LOD[] lods = group.GetLODs();
            return lods.Length == 0 ? Array.Empty<Renderer>() : lods[Mathf.Min(lod, lods.Length - 1)].renderers;
        }

        // How far the plant reaches below its pivot at scale 1.
        private static float HangingLength(GameObject prefab)
        {
            float lowest = 0f;
            foreach (Renderer renderer in LodRenderers(prefab, 0))
            {
                if (!renderer || !renderer.TryGetComponent(out MeshFilter filter) || !filter.sharedMesh) continue;

                Matrix4x4 local = prefab.transform.worldToLocalMatrix * renderer.transform.localToWorldMatrix;
                lowest = Mathf.Min(lowest, local.MultiplyPoint3x4(filter.sharedMesh.bounds.min).y);
            }
            return -lowest;
        }

        private List<SurfacePointSampler.Point> SampleHost(GameObject prefab)
        {
            var vertices = new List<Vector3>();
            var indices = new List<int>();
            foreach (Renderer renderer in LodRenderers(prefab, _hostLod))
            {
                if (!renderer || !renderer.TryGetComponent(out MeshFilter filter) || !filter.sharedMesh) continue;

                AddSurface(filter.sharedMesh, renderer.sharedMaterials,
                    prefab.transform.worldToLocalMatrix * renderer.transform.localToWorldMatrix, vertices, indices);
            }
            var angle = new Vector2(180f, 0f);
            foreach (Plant plant in _plants)
            {
                angle.x = Mathf.Min(angle.x, plant.Angle.x);
                angle.y = Mathf.Max(angle.y, plant.Angle.y);
            }
            return new SurfacePointSampler(vertices, indices).Sample(new SurfacePointSampler.Settings
            {
                Seed = _seed,
                Density = _density,
                Spacing = _spacing,
                Angle = angle,
                Height = _height,
                MinimumFreeSpace = _freeSpace,
                GroundHeight = _groundHeight
            });
        }

        // MeshUtility also reads meshes without Read/Write.
        private void AddSurface(Mesh mesh, Material[] materials, Matrix4x4 toHost, List<Vector3> vertices,
            List<int> indices)
        {
            using Mesh.MeshDataArray array = MeshUtility.AcquireReadOnlyMeshData(mesh);
            Mesh.MeshData data = array[0];
            int first = vertices.Count;
            var positions = new NativeArray<Vector3>(data.vertexCount, Allocator.Temp);
            data.GetVertices(positions);
            foreach (Vector3 position in positions)
            {
                vertices.Add(toHost.MultiplyPoint3x4(position));
            }
            positions.Dispose();
            for (int submesh = 0; submesh < data.subMeshCount; submesh++)
            {
                Material material = submesh < materials.Length ? materials[submesh] : null;
                if (_hostMaterials.Count > 0 && !_hostMaterials.Contains(material)) continue;
                if (data.GetSubMesh(submesh).topology != MeshTopology.Triangles) continue;

                var triangles = new NativeArray<int>(data.GetSubMesh(submesh).indexCount, Allocator.Temp);
                data.GetIndices(triangles, submesh);
                foreach (int index in triangles)
                {
                    indices.Add(first + index);
                }
                triangles.Dispose();
            }
        }
        #endregion

        #region Placement
        private void PlaceOnHost(List<SurfacePointSampler.Point> points, Matrix4x4 pose, List<float> lengths,
            Dictionary<GameObject, List<InstanceSet.Placement>> placements)
        {
            float hostScale = pose.lossyScale.y;
            Matrix4x4 worldToSet = transform.worldToLocalMatrix;
            foreach (SurfacePointSampler.Point point in points)
            {
                Vector3 position = pose.MultiplyPoint3x4(point.Position);
                if (IsGap(position)) continue;

                // The random values follow the world position, so a change of another host does not change them.
                var cell = (int3)math.round((float3)position * 100f);
                Random random = Random.CreateFromIndex(math.hash(new int4(cell, _seed)));
                Vector3 normal = pose.MultiplyVector(point.Normal).normalized;
                float space = point.FreeSpace * hostScale;
                int index = PickPlant(ref random, Vector3.Angle(Vector3.up, normal), space, lengths);
                if (index < 0) continue;

                Plant plant = _plants[index];
                float longest = lengths[index] > 0f ? space / lengths[index] : float.PositiveInfinity;
                float scale = random.NextFloat(plant.Scale.x, math.clamp(longest, plant.Scale.x, plant.Scale.y));
                float yaw = random.NextFloat(0f, 360f);
                var outward = new Vector2(normal.x, normal.z);
                if (plant.FacesOutward && outward.sqrMagnitude > 0.01f)
                {
                    yaw = Mathf.Atan2(outward.x, outward.y) * Mathf.Rad2Deg - plant.FrontYaw;
                }
                if (!placements.TryGetValue(plant.Prefab, out List<InstanceSet.Placement> list))
                {
                    list = new List<InstanceSet.Placement>();
                    placements.Add(plant.Prefab, list);
                }
                Matrix4x4 local = worldToSet * Matrix4x4.TRS(position, Quaternion.Euler(0f, yaw, 0f),
                    Vector3.one * scale);
                list.Add(new InstanceSet.Placement
                {
                    Position = local.GetPosition(),
                    EulerAngles = local.rotation.eulerAngles,
                    Scale = local.lossyScale
                });
            }
        }

        // Simplex noise makes the clumps. Most of its values are near 0, so the square root spreads them and the
        // coverage is near the share of the points with a plant.
        private bool IsGap(Vector3 position)
        {
            float value = noise.snoise((float3)position / _clumpSize + _seed * 17.3f);
            return 0.5f + 0.5f * math.sign(value) * math.sqrt(math.abs(value)) > _coverage;
        }

        // A weighted pick of the plants that accept the angle and are short enough for the free space.
        private int PickPlant(ref Random random, float angle, float space, List<float> lengths)
        {
            float total = 0f;
            for (int i = 0; i < _plants.Count; i++)
            {
                if (Fits(i, angle, space, lengths))
                {
                    total += _plants[i].Weight;
                }
            }
            float pick = random.NextFloat() * total;
            for (int i = 0; i < _plants.Count; i++)
            {
                if (!Fits(i, angle, space, lengths)) continue;

                pick -= _plants[i].Weight;
                if (pick < 0f) return i;
            }
            return -1;
        }

        private bool Fits(int index, float angle, float space, List<float> lengths)
        {
            Plant plant = _plants[index];
            return plant.Prefab && angle >= plant.Angle.x && angle <= plant.Angle.y &&
                lengths[index] * plant.Scale.x <= space;
        }
        #endregion
#endif
    }
}
