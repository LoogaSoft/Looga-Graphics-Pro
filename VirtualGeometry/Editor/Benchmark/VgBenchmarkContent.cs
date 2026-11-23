using System;
using System.Collections.Generic;
using UnityEngine;

namespace LoogaSoft.VirtualGeometry.Editor
{
    /// <summary>
    /// The instances that a virtual geometry benchmark draws: one mesh, the instance matrices and the materials.
    /// <see cref="Procedural"/> makes package-owned content, so a result does not depend on project assets.
    /// </summary>
    public sealed class VgBenchmarkContent
    {
        /// <summary>The default grid of the standard content (instances along each axis).</summary>
        public const int DefaultGrid = 100;

        /// <summary>The default distance between grid instances, in meters.</summary>
        public const float DefaultSpacing = 24f;

        /// <summary>The shader of the default benchmark material.</summary>
        public const string DefaultShaderName = "Hidden/Looga/VG Benchmark Resolve";

        // The procedural mesh is built once per script load: the build is deterministic.
        private static VgMeshData s_ProceduralMesh;
        private static Material s_DefaultMaterial;

        // The mean rock radius in meters: about 12 m wide, the size of a large scanned rock.
        private const float RockRadius = 6f;

        private VgBenchmarkContent(string name, VgMeshData mesh, Matrix4x4[] matrices, Material[] materials)
        {
            Name = name;
            Mesh = mesh;
            Matrices = matrices;
            Materials = materials;
        }

        /// <summary>The content name in the results.</summary>
        public string Name { get; }

        /// <summary>The mesh of all instances.</summary>
        public VgMeshData Mesh { get; }

        /// <summary>The local-to-world matrix of each instance.</summary>
        public Matrix4x4[] Matrices { get; }

        /// <summary>
        /// One material for each material slot of the mesh, each with a VgResolve pass. The default is the package
        /// benchmark material (<see cref="DefaultShaderName"/>), a simple surface without textures.
        /// </summary>
        public Material[] Materials { get; }

        /// <summary>
        /// The standard content: a procedural noisy rock mesh (81,920 triangles, about 12 m wide) on a grid with random
        /// turns and scales. The layout is the same for each run.
        /// </summary>
        /// <param name="grid">Instances along each axis.</param>
        /// <param name="spacing">Distance between grid instances, in meters.</param>
        /// <param name="materials">Optional materials (see <see cref="Materials"/>).</param>
        public static VgBenchmarkContent Procedural(int grid = DefaultGrid, float spacing = DefaultSpacing,
            Material[] materials = null)
        {
            s_ProceduralMesh ??= BuildProceduralMesh();
            return new VgBenchmarkContent($"Procedural rock {grid} x {grid}", s_ProceduralMesh,
                GridMatrices(grid, spacing), materials ?? DefaultMaterials(s_ProceduralMesh.MaterialCount));
        }

        /// <summary>Content from a mesh and matrices of the caller (for example a project asset).</summary>
        /// <param name="name">The content name in the results.</param>
        /// <param name="mesh">The mesh of all instances.</param>
        /// <param name="matrices">The local-to-world matrix of each instance.</param>
        /// <param name="materials">Optional materials (see <see cref="Materials"/>).</param>
        public static VgBenchmarkContent FromMesh(string name, VgMeshData mesh, Matrix4x4[] matrices,
            Material[] materials = null)
        {
            if (mesh == null) throw new ArgumentNullException(nameof(mesh));
            if (matrices == null || matrices.Length == 0) throw new ArgumentException("The content needs instances.");

            return new VgBenchmarkContent(name, mesh, matrices, materials ?? DefaultMaterials(mesh.MaterialCount));
        }

        /// <summary>
        /// The grid layout of the standard content: x and z steps of spacing, a random turn about the y axis and a
        /// random scale from 0.8 to 1.2 (fixed seed 7).
        /// </summary>
        public static Matrix4x4[] GridMatrices(int grid, float spacing)
        {
            var random = new System.Random(7);
            var result = new Matrix4x4[grid * grid];
            for (int x = 0; x < grid; x++)
            {
                for (int z = 0; z < grid; z++)
                {
                    var position = new Vector3(x * spacing, 0f, z * spacing);
                    Quaternion turn = Quaternion.Euler(0f, (float)random.NextDouble() * 360f, 0f);
                    float scale = 0.8f + 0.4f * (float)random.NextDouble();
                    result[x * grid + z] = Matrix4x4.TRS(position, turn, Vector3.one * scale);
                }
            }
            return result;
        }

        /// <summary>The default benchmark material for each material slot (one shared material).</summary>
        public static Material[] DefaultMaterials(int slots)
        {
            if (s_DefaultMaterial == null)
            {
                Shader shader = Shader.Find(DefaultShaderName);
                if (shader == null) throw new InvalidOperationException($"Missing shader {DefaultShaderName}.");

                s_DefaultMaterial = new Material(shader)
                {
                    name = "VG benchmark", hideFlags = HideFlags.HideAndDontSave
                };
            }
            var materials = new Material[Math.Max(1, slots)];
            for (int slot = 0; slot < materials.Length; slot++)
            {
                materials[slot] = s_DefaultMaterial;
            }
            return materials;
        }

        #region Procedural mesh
        private static VgMeshData BuildProceduralMesh()
        {
            MakeNoisyRock(6, out Vector3[] positions, out Vector4[] normals, out int[] indices);
            var source = new VgMeshSource { Positions = positions, Normals = normals, Indices = indices };
            return VgMeshBuilder.Build(source, VgMeshSettings.Default);
        }

        // An icosphere with radial noise at two scales, like a rock.
        private static void MakeNoisyRock(int subdivisions, out Vector3[] positions, out Vector4[] normals,
            out int[] indices)
        {
            List<Vector3> points = MakeIcosphere(subdivisions, out indices);
            positions = new Vector3[points.Count];
            for (int index = 0; index < points.Count; index++)
            {
                Vector3 direction = points[index].normalized;
                float noise = Mathf.PerlinNoise(direction.x * 2.1f + 3f, direction.z * 2.3f + direction.y * 1.7f + 5f) +
                    0.3f * Mathf.PerlinNoise(direction.x * 9f + direction.y * 4f + 11f, direction.z * 8f + 7f);
                positions[index] = direction * (RockRadius * (0.75f + 0.5f * noise));
            }
            normals = SmoothNormals(positions, indices);
        }

        private static List<Vector3> MakeIcosphere(int subdivisions, out int[] indices)
        {
            float t = (1f + Mathf.Sqrt(5f)) / 2f;
            var points = new List<Vector3>
            {
                new(-1, t, 0), new(1, t, 0), new(-1, -t, 0), new(1, -t, 0), new(0, -1, t), new(0, 1, t),
                new(0, -1, -t), new(0, 1, -t), new(t, 0, -1), new(t, 0, 1), new(-t, 0, -1), new(-t, 0, 1)
            };
            for (int index = 0; index < points.Count; index++)
            {
                points[index] = points[index].normalized;
            }
            var triangles = new List<int>
            {
                0, 11, 5, 0, 5, 1, 0, 1, 7, 0, 7, 10, 0, 10, 11, 1, 5, 9, 5, 11, 4, 11, 10, 2, 10, 7, 6, 7, 1, 8,
                3, 9, 4, 3, 4, 2, 3, 2, 6, 3, 6, 8, 3, 8, 9, 4, 9, 5, 2, 4, 11, 6, 2, 10, 8, 6, 7, 9, 8, 1
            };
            for (int level = 0; level < subdivisions; level++)
            {
                var middle = new Dictionary<long, int>();
                var next = new List<int>(triangles.Count * 4);
                for (int corner = 0; corner < triangles.Count; corner += 3)
                {
                    int a = triangles[corner];
                    int b = triangles[corner + 1];
                    int c = triangles[corner + 2];
                    int ab = Middle(points, middle, a, b);
                    int bc = Middle(points, middle, b, c);
                    int ca = Middle(points, middle, c, a);
                    next.AddRange(new[] { a, ab, ca, b, bc, ab, c, ca, bc, ab, bc, ca });
                }
                triangles = next;
            }
            indices = triangles.ToArray();
            return points;
        }

        private static int Middle(List<Vector3> points, Dictionary<long, int> middle, int a, int b)
        {
            long key = a < b ? (long)a << 32 | (uint)b : (long)b << 32 | (uint)a;
            if (middle.TryGetValue(key, out int found)) return found;

            points.Add(((points[a] + points[b]) * 0.5f).normalized);
            middle.Add(key, points.Count - 1);
            return points.Count - 1;
        }

        private static Vector4[] SmoothNormals(Vector3[] positions, int[] indices)
        {
            var sums = new Vector3[positions.Length];
            for (int corner = 0; corner < indices.Length; corner += 3)
            {
                int a = indices[corner];
                int b = indices[corner + 1];
                int c = indices[corner + 2];
                Vector3 face = Vector3.Cross(positions[b] - positions[a], positions[c] - positions[a]);
                sums[a] += face;
                sums[b] += face;
                sums[c] += face;
            }
            var normals = new Vector4[positions.Length];
            for (int index = 0; index < positions.Length; index++)
            {
                Vector3 normal = sums[index].normalized;
                normals[index] = new Vector4(normal.x, normal.y, normal.z, 0f);
            }
            return normals;
        }
        #endregion
    }
}
