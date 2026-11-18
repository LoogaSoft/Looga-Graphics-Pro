using System.Collections.Generic;
using UnityEngine;

namespace LoogaSoft.Lighting.Editor
{
    /// <summary>
    /// Bakes crown normals for the Crown Normals option of the Looga foliage shaders.
    /// </summary>
    /// <remarks>
    /// The direction of a leaf vertex points away from the local center of the leaves around it. The leaf density gives
    /// that center, so the direction follows crowns of any shape, with several lobes or a flat side.
    /// The baker writes the direction times the shell weight into UV channel 3 (TEXCOORD3, object space).
    /// The shell weight is 1 on the outside of the crown and 0 inside it, where the leaves keep their own normals.
    /// Vertices of other submeshes get zero. A zero value tells the shaders to use the procedural crown ellipsoid.
    /// </remarks>
    public static class LoogaCrownNormalBaker
    {
        /// <summary>The UV channel that holds the baked crown normals.</summary>
        public const int Channel = 3;

        // More samples than this give the same result at a higher cost. The baker then uses every n-th triangle.
        private const int MaxSamples = 4000;
        // The smoothing radius, as a fraction of the largest half extent of the leaves.
        private const float RadiusFraction = 0.35f;
        // At the surface of a dense crown the local center is about 0.8 radius inside. The shell weight reaches 1 before.
        private const float ShellStart = 0.15f;
        private const float ShellEnd = 0.6f;

        /// <summary>
        /// Writes crown normals for the given leaf submeshes into UV channel 3 of the mesh.
        /// </summary>
        /// <param name="mesh">A readable mesh. The baker replaces its UV channel 3.</param>
        /// <param name="leafSubmeshes">The submeshes with leaves. They share one crown.</param>
        /// <returns>The number of leaf vertices with a shell weight above zero.</returns>
        public static int Bake(Mesh mesh, IReadOnlyList<int> leafSubmeshes)
        {
            Vector3[] vertices = mesh.vertices;
            var crownNormals = new Vector3[vertices.Length];
            var leafVertices = new HashSet<int>();
            var samples = new List<Vector4>();
            var leafBounds = new Bounds();
            bool hasBounds = false;

            foreach (int submesh in leafSubmeshes)
            {
                if (submesh < 0 || submesh >= mesh.subMeshCount) continue;
                if (mesh.GetTopology(submesh) != MeshTopology.Triangles) continue;

                int[] triangles = mesh.GetTriangles(submesh);
                for (int i = 0; i < triangles.Length; i += 3)
                {
                    Vector3 a = vertices[triangles[i]];
                    Vector3 b = vertices[triangles[i + 1]];
                    Vector3 c = vertices[triangles[i + 2]];
                    float area = Vector3.Cross(b - a, c - a).magnitude * 0.5f;
                    Vector3 center = (a + b + c) / 3f;
                    samples.Add(new Vector4(center.x, center.y, center.z, area));
                    for (int k = 0; k < 3; k++)
                    {
                        leafVertices.Add(triangles[i + k]);
                    }
                    if (!hasBounds)
                    {
                        leafBounds = new Bounds(a, Vector3.zero);
                        hasBounds = true;
                    }
                    leafBounds.Encapsulate(a);
                    leafBounds.Encapsulate(b);
                    leafBounds.Encapsulate(c);
                }
            }

            if (!hasBounds || samples.Count == 0)
            {
                mesh.SetUVs(Channel, crownNormals);
                return 0;
            }

            List<Vector4> used = Thin(samples);
            Vector3 extents = leafBounds.extents;
            float radius = Mathf.Max(RadiusFraction * Mathf.Max(extents.x, Mathf.Max(extents.y, extents.z)), 1e-4f);
            float falloff = 1f / (2f * radius * radius);
            int shellCount = 0;

            foreach (int index in leafVertices)
            {
                Vector3 position = vertices[index];
                Vector3 sum = Vector3.zero;
                float weightSum = 0f;
                foreach (Vector4 sample in used)
                {
                    var samplePosition = new Vector3(sample.x, sample.y, sample.z);
                    float weight = sample.w * Mathf.Exp(-(samplePosition - position).sqrMagnitude * falloff);
                    sum += samplePosition * weight;
                    weightSum += weight;
                }

                if (weightSum <= 0f) continue;
                Vector3 outward = position - sum / weightSum;
                float shell = Mathf.SmoothStep(0f, 1f, Mathf.InverseLerp(ShellStart * radius, ShellEnd * radius, outward.magnitude));
                if (shell <= 0f) continue;
                crownNormals[index] = outward.normalized * shell;
                shellCount++;
            }

            mesh.SetUVs(Channel, crownNormals);
            return shellCount;
        }

        // Keeps every n-th sample and scales its area by n, so the total leaf area stays the same.
        private static List<Vector4> Thin(List<Vector4> samples)
        {
            if (samples.Count <= MaxSamples) return samples;

            int step = Mathf.CeilToInt(samples.Count / (float)MaxSamples);
            var thinned = new List<Vector4>(samples.Count / step + 1);
            for (int i = 0; i < samples.Count; i += step)
            {
                Vector4 sample = samples[i];
                sample.w *= step;
                thinned.Add(sample);
            }
            return thinned;
        }
    }
}
