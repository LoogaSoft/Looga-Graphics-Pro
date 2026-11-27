using System;
using System.Collections.Generic;
using Unity.Burst;
using Unity.Collections;
using Unity.Collections.LowLevel.Unsafe;
using Unity.Jobs;
using Unity.Mathematics;
using UnityEngine;

namespace LoogaSoft.VirtualGeometry
{
    /// <summary>Settings of a <see cref="VgMeshData"/> build.</summary>
    [Serializable]
    public struct VgMeshSettings
    {
        /// <summary>Cluster and group sizes.</summary>
        public ClusterDagSettings Clusters;

        /// <summary>
        /// The largest position grid step in object-space units. The build uses the largest power of two that is not
        /// larger. The default is 1/2048 (0.49 mm for meshes in meters).
        /// </summary>
        public float PositionPrecision;

        /// <summary>
        /// The bits of each octahedral normal code (8 to 16). The default 16 keeps the normals as exact as the source
        /// half normals. 12 bits give an error of about 0.06 degrees and save about one byte for each cluster vertex.
        /// </summary>
        public int NormalBits;

        /// <summary>The encoding of UV channel 0. Half, Unorm8, Float or Fixed.</summary>
        public VgAttributeEncoding Uv0Encoding;

        /// <summary>The encoding of UV channel 1. Half, Unorm8, Float or Fixed.</summary>
        public VgAttributeEncoding Uv1Encoding;

        /// <summary>The encoding of UV channel 2. Half, Unorm8, Float or Fixed.</summary>
        public VgAttributeEncoding Uv2Encoding;

        /// <summary>The encoding of UV channel 3. Half, Unorm8, Float or Fixed.</summary>
        public VgAttributeEncoding Uv3Encoding;

        /// <summary>The largest step of UV channel 0 for the Fixed encoding. The build uses a power of two.</summary>
        public float Uv0Step;

        /// <summary>The largest step of UV channel 1 for the Fixed encoding. The build uses a power of two.</summary>
        public float Uv1Step;

        /// <summary>The largest step of UV channel 2 for the Fixed encoding. The build uses a power of two.</summary>
        public float Uv2Step;

        /// <summary>The largest step of UV channel 3 for the Fixed encoding. The build uses a power of two.</summary>
        public float Uv3Step;

        /// <summary>
        /// Leaf-area preserving levels for foliage (as Unreal Nanite "Preserve Area"): coarser levels keep about half of
        /// the cards (separate small pieces) and enlarge them, so far crowns keep their density (<see cref="ClusterCards"/>).
        /// </summary>
        public bool PreserveArea;

        /// <summary>The largest card in triangles, with <see cref="PreserveArea"/>. 0 uses 32.</summary>
        public int CardTriangles;

        /// <summary>The number of card levels (scaled copies), with <see cref="PreserveArea"/>. 0 uses 4.</summary>
        public int CardLevels;

        /// <summary>The default settings.</summary>
        public static VgMeshSettings Default => new()
        {
            Clusters = ClusterDagSettings.Default,
            PositionPrecision = 1f / 2048f,
            NormalBits = 16,
            Uv0Encoding = VgAttributeEncoding.Half,
            Uv1Encoding = VgAttributeEncoding.Half,
            Uv2Encoding = VgAttributeEncoding.Half,
            Uv3Encoding = VgAttributeEncoding.Half,
            Uv0Step = 1f / 1024f,
            Uv1Step = 1f / 1024f,
            Uv2Step = 1f / 1024f,
            Uv3Step = 1f / 1024f
        };

        /// <summary>The encoding of a UV channel (0 to 3).</summary>
        public VgAttributeEncoding UvEncoding(int channel)
        {
            return channel switch
            {
                0 => Uv0Encoding,
                1 => Uv1Encoding,
                2 => Uv2Encoding,
                _ => Uv3Encoding
            };
        }

        /// <summary>The Fixed step of a UV channel (0 to 3).</summary>
        public float UvStep(int channel)
        {
            return channel switch
            {
                0 => Uv0Step,
                1 => Uv1Step,
                2 => Uv2Step,
                _ => Uv3Step
            };
        }
    }

    /// <summary>
    /// Builds <see cref="VgMeshData"/>: the cluster hierarchy (<see cref="ClusterDagBuilder"/>) in the compact GPU
    /// format. Burst jobs encode the clusters in parallel. The same source and settings give the same bytes.
    /// </summary>
    /// <remarks>
    /// Each value becomes an integer code in its encoding. A cluster stores each code as the offset from its smallest
    /// code with the bits of its range, so the packing loses nothing against the encoding. A channel that is constant
    /// in a cluster uses no bits there.
    /// </remarks>
    public static class VgMeshBuilder
    {
        /// <summary>
        /// The version of the builder output. Stored data with another version builds again.
        /// </summary>
        // Change this value when the builder output changes.
        // 3: the hierarchy goes up to one root (clusters of a group that does not simplify try the next level).
        // 4: meshoptimizer simplifies the groups.
        public const int BuildVersion = 4;

        // A grid coordinate converts to a float without rounding below 2^24, so the GPU decodes exact grid points
        // (8 km from the mesh origin at the default precision).
        private const float LargestGridCoordinate = 1 << 24;

        /// <summary>Builds the virtual geometry of a mesh source.</summary>
        public static VgMeshData Build(VgMeshSource source, VgMeshSettings settings)
        {
            Validate(source, settings);
            Hash128 sourceHash = ComputeSourceHash(source, settings);
            ClusterCards cards = settings.PreserveArea ? AddCardCopies(ref source, settings) : null;
            float step = PositionStep(settings.PositionPrecision);
            int vertexCount = source.Positions.Length;
            Vector3[] normals = null;
            if (source.Normals != null)
            {
                normals = new Vector3[vertexCount];
                for (int vertex = 0; vertex < vertexCount; vertex++)
                {
                    normals[vertex] = source.Normals[vertex];
                }
            }
            Vector4[] colors = null;
            if (source.Colors != null)
            {
                colors = new Vector4[vertexCount];
                for (int vertex = 0; vertex < vertexCount; vertex++)
                {
                    colors[vertex] = (Color)source.Colors[vertex];
                }
            }
            ClusterDag dag = ClusterDagBuilder.Build(source.Positions, normals, colors, source.Indices,
                source.TriangleMaterials, settings.Clusters, cards);

            VgVertexField[] fields = LayoutFields(source, settings);
            int componentCount = 0;
            foreach (VgVertexField field in fields)
            {
                componentCount += field.CodeCount;
            }
            var data = new VgMeshData
            {
                SourceHash = sourceHash,
                SourceTriangles = dag.SourceTriangles,
                LevelCount = dag.LevelCount,
                MaterialCount = source.MaterialCount,
                PositionStep = step,
                Fields = fields,
                ComponentCount = componentCount,
                RangeStride = VgMeshData.RangeStrideOf(componentCount)
            };
            Encode(source, dag, data);
            return data;
        }

        // With PreserveArea: finds the cards and gives the source the scaled card copies (ClusterCards), with each vertex
        // channel copied from the vertex that the copy scales. Null and the source unchanged when the mesh has no card.
        private static ClusterCards AddCardCopies(ref VgMeshSource source, VgMeshSettings settings)
        {
            int maxTriangles = settings.CardTriangles > 0 ? settings.CardTriangles : 32;
            int levels = settings.CardLevels > 0 ? settings.CardLevels : 4;
            ClusterCards cards = ClusterCards.Find(source.Positions, source.Indices, source.TriangleMaterials, maxTriangles,
                levels, out Vector3[] positions);
            if (cards == null) return null;

            int[] from = cards.VertexSource;
            var expanded = new VgMeshSource
            {
                Positions = positions,
                Normals = CopyVertices(source.Normals, from),
                HasNormalW = source.HasNormalW,
                Colors = CopyVertices(source.Colors, from),
                Indices = source.Indices,
                TriangleMaterials = source.TriangleMaterials,
                MaterialCount = source.MaterialCount
            };
            for (int channel = 0; channel < VgMeshSource.UvChannels; channel++)
            {
                expanded.Uvs[channel] = CopyVertices(source.Uvs[channel], from);
                expanded.UvComponents[channel] = source.UvComponents[channel];
            }
            source = expanded;
            return cards;
        }

        private static T[] CopyVertices<T>(T[] values, int[] from)
        {
            if (values == null) return null;

            var copy = new T[from.Length];
            for (int index = 0; index < from.Length; index++)
            {
                copy[index] = values[from[index]];
            }
            return copy;
        }

        /// <summary>
        /// The order of <see cref="VgMeshData.Clusters"/>: for each entry, the index of its cluster in the hierarchy.
        /// Parent error, largest first (roots first); equal errors keep the hierarchy order.
        /// </summary>
        public static int[] ClusterOrder(ClusterDag dag)
        {
            var order = new int[dag.Clusters.Length];
            for (int index = 0; index < order.Length; index++)
            {
                order[index] = index;
            }
            Array.Sort(order, (a, b) =>
            {
                int compare = dag.Clusters[b].ParentError.CompareTo(dag.Clusters[a].ParentError);
                return compare != 0 ? compare : a.CompareTo(b);
            });
            return order;
        }

        /// <summary>The hash of the source data, the settings and the builder version.</summary>
        public static Hash128 ComputeSourceHash(VgMeshSource source, VgMeshSettings settings)
        {
            var hash = new Hash128();
            hash.Append(VgMeshData.FormatVersion);
            hash.Append(BuildVersion);
            hash.Append(ref settings);
            hash.Append(source.Positions);
            hash.Append(source.HasNormalW ? 1 : 0);
            AppendArray(ref hash, source.Normals);
            AppendArray(ref hash, source.Colors);
            for (int channel = 0; channel < VgMeshSource.UvChannels; channel++)
            {
                AppendArray(ref hash, source.Uvs[channel]);
                hash.Append(source.Uvs[channel] == null ? 0 : source.UvComponents[channel]);
            }
            hash.Append(source.Indices);
            AppendArray(ref hash, source.TriangleMaterials);
            hash.Append(source.MaterialCount);
            return hash;
        }

        /// <summary>The attribute fields of a source, in channel order.</summary>
        public static VgVertexField[] LayoutFields(VgMeshSource source, VgMeshSettings settings)
        {
            var fields = new List<VgVertexField>();
            if (source.Normals != null)
            {
                VgVertexField normal = Field(VgVertexChannel.Normal, VgAttributeEncoding.Octahedral, 3);
                normal.Precision = (sbyte)settings.NormalBits;
                fields.Add(normal);
                if (source.HasNormalW)
                {
                    fields.Add(Field(VgVertexChannel.NormalW, VgAttributeEncoding.Half, 1));
                }
            }
            if (source.Colors != null)
            {
                fields.Add(Field(VgVertexChannel.Color, VgAttributeEncoding.Unorm8, 4));
            }
            for (int channel = 0; channel < VgMeshSource.UvChannels; channel++)
            {
                if (source.Uvs[channel] == null) continue;

                VgVertexField uv = Field((VgVertexChannel)((int)VgVertexChannel.Uv0 + channel),
                    settings.UvEncoding(channel), source.UvComponents[channel]);
                if (uv.Encoding == VgAttributeEncoding.Fixed)
                {
                    uv.Precision = (sbyte)StepExponent(settings.UvStep(channel));
                }
                fields.Add(uv);
            }
            return fields.ToArray();
        }

        #region Validation
        private static void Validate(VgMeshSource source, VgMeshSettings settings)
        {
            if (source == null) throw new ArgumentNullException(nameof(source));
            if (source.Positions == null || source.Indices == null)
            {
                throw new ArgumentException("A source must have positions and indices.");
            }
            int vertexCount = source.Positions.Length;
            CheckLength(source.Normals, vertexCount, "Normals");
            CheckLength(source.Colors, vertexCount, "Colors");
            for (int channel = 0; channel < VgMeshSource.UvChannels; channel++)
            {
                CheckLength(source.Uvs[channel], vertexCount, "UV " + channel);
                if (source.Uvs[channel] == null) continue;
                if (source.UvComponents[channel] < 1 || source.UvComponents[channel] > 4)
                {
                    throw new ArgumentException($"UV {channel} must have 1 to 4 components.");
                }
                if (settings.UvEncoding(channel) == VgAttributeEncoding.Octahedral)
                {
                    throw new ArgumentException($"UV {channel} cannot use the octahedral encoding.");
                }
                if (settings.UvEncoding(channel) == VgAttributeEncoding.Fixed)
                {
                    CheckFixed(source.Uvs[channel], source.UvComponents[channel], settings.UvStep(channel), channel);
                }
            }
            if (source.Normals != null && (settings.NormalBits < 8 || settings.NormalBits > 16))
            {
                throw new ArgumentException("Normal bits must be 8 to 16.");
            }
            if (source.MaterialCount < 1 || source.MaterialCount > VgMeshData.MaximumMaterials)
            {
                throw new ArgumentException($"A mesh must have 1 to {VgMeshData.MaximumMaterials} material slots.");
            }
            if (source.TriangleMaterials != null)
            {
                foreach (int material in source.TriangleMaterials)
                {
                    if ((uint)material >= (uint)source.MaterialCount)
                    {
                        throw new ArgumentException("A triangle material slot is out of range.");
                    }
                }
            }
            if (!(settings.PositionPrecision > 0f)) throw new ArgumentException("The position precision must be positive.");

            float step = PositionStep(settings.PositionPrecision);
            foreach (Vector3 position in source.Positions)
            {
                float largest = Mathf.Max(Mathf.Abs(position.x), Mathf.Max(Mathf.Abs(position.y), Mathf.Abs(position.z)));
                if (!(largest / step < LargestGridCoordinate))
                {
                    throw new ArgumentException("A position is too far from the origin for the position precision.");
                }
            }
        }

        private static void CheckLength(Array array, int length, string name)
        {
            if (array != null && array.Length != length)
            {
                throw new ArgumentException($"{name} must have one entry for each vertex.");
            }
        }

        // The largest power of two that is not larger than the precision.
        private static float PositionStep(float precision)
        {
            return Mathf.Pow(2f, StepExponent(precision));
        }

        private static int StepExponent(float step)
        {
            return Mathf.FloorToInt(Mathf.Log(step, 2f));
        }

        // A Fixed channel needs a positive step that is at least 2^-64 and multiples that fit in an integer.
        private static void CheckFixed(Vector4[] values, int components, float step, int channel)
        {
            if (!(step >= 5.5e-20f)) throw new ArgumentException($"UV {channel} needs a Fixed step of at least 2^-64.");

            float largest = (float)(1 << 30) * Mathf.Pow(2f, StepExponent(step));
            foreach (Vector4 value in values)
            {
                for (int component = 0; component < components; component++)
                {
                    if (!(Mathf.Abs(value[component]) < largest))
                    {
                        throw new ArgumentException($"UV {channel} has a value too large for its Fixed step.");
                    }
                }
            }
        }
        #endregion

        #region Encode
        private static void Encode(VgMeshSource source, ClusterDag dag, VgMeshData data)
        {
            int clusterCount = dag.Clusters.Length;
            int components = data.ComponentCount;
            var input = new EncodeInput(source, dag, data);
            var localVertices = new NativeArray<int>(dag.Indices.Length, Allocator.Persistent);
            var localCorners = new NativeArray<int>(dag.Indices.Length, Allocator.Persistent);
            var clusterVertices = new NativeArray<int>(clusterCount, Allocator.Persistent);
            var gridMin = new NativeArray<int3>(clusterCount, Allocator.Persistent);
            var gridMax = new NativeArray<int3>(clusterCount, Allocator.Persistent);
            var materialMask = new NativeArray<uint>(clusterCount, Allocator.Persistent);
            var codeMin = new NativeArray<uint>(clusterCount * components, Allocator.Persistent);
            var codeMax = new NativeArray<uint>(clusterCount * components, Allocator.Persistent);
            var layout = new NativeArray<ClusterLayout>(clusterCount, Allocator.Persistent);
            try
            {
                new CountJob
                {
                    Indices = input.Indices,
                    Materials = input.Materials,
                    IndexStart = input.IndexStart,
                    TriangleCount = input.TriangleCount,
                    Positions = input.Positions,
                    Normals = input.Normals,
                    Colors = input.Colors,
                    Uv0 = input.Uv0,
                    Uv1 = input.Uv1,
                    Uv2 = input.Uv2,
                    Uv3 = input.Uv3,
                    Fields = input.Fields,
                    Components = input.Components,
                    InverseStep = input.InverseStep,
                    LocalVertices = localVertices,
                    LocalCorners = localCorners,
                    ClusterVertices = clusterVertices,
                    GridMin = gridMin,
                    GridMax = gridMax,
                    MaterialMask = materialMask,
                    CodeMin = codeMin,
                    CodeMax = codeMax
                }.Schedule(clusterCount, 16).Complete();

                int materialBits = Bits((uint)Math.Max(0, data.MaterialCount - 1));
                var ranges = new uint[clusterCount * data.RangeStride];
                long positionWords = 0;
                long attributeWords = 0;
                long triangleWords = 0;
                for (int cluster = 0; cluster < clusterCount; cluster++)
                {
                    int vertices = clusterVertices[cluster];
                    if (vertices > VgMeshData.MaximumClusterVertices)
                    {
                        throw new InvalidOperationException("A cluster has more than 512 vertices.");
                    }
                    int3 extent = gridMax[cluster] - gridMin[cluster];
                    int attributeBits = 0;
                    int rangeStart = cluster * data.RangeStride;
                    for (int component = 0; component < components; component++)
                    {
                        int index = cluster * components + component;
                        int bits = Bits(codeMax[index] - codeMin[index]);
                        attributeBits += bits;
                        ranges[rangeStart + component] = codeMin[index];
                        ranges[rangeStart + components + component / 4] |= (uint)bits << (component % 4 * 8);
                    }
                    if (attributeBits > 1023) throw new InvalidOperationException("A vertex has more than 1023 bits.");

                    var clusterLayout = new ClusterLayout
                    {
                        PositionBits = new int3(Bits((uint)extent.x), Bits((uint)extent.y), Bits((uint)extent.z)),
                        IndexBits = Bits((uint)Math.Max(0, vertices - 1)),
                        MaterialBits = math.countbits(materialMask[cluster]) > 1 ? materialBits : 0,
                        AttributeBits = attributeBits,
                        PositionStart = (int)positionWords,
                        AttributeStart = (int)attributeWords,
                        TriangleStart = (int)triangleWords,
                        RangeStart = rangeStart
                    };
                    layout[cluster] = clusterLayout;
                    int3 positionBits = clusterLayout.PositionBits;
                    positionWords += Words((long)vertices * (positionBits.x + positionBits.y + positionBits.z));
                    attributeWords += Words((long)vertices * attributeBits);
                    triangleWords += Words((long)dag.Clusters[cluster].TriangleCount *
                        (3 * clusterLayout.IndexBits + clusterLayout.MaterialBits));
                }
                if (Math.Max(positionWords, Math.Max(attributeWords, triangleWords)) > int.MaxValue)
                {
                    throw new InvalidOperationException("The mesh is too large for one virtual geometry asset.");
                }

                var positionStream = new NativeArray<uint>((int)positionWords, Allocator.Persistent);
                var attributeStream = new NativeArray<uint>((int)attributeWords, Allocator.Persistent);
                var triangleStream = new NativeArray<uint>((int)triangleWords, Allocator.Persistent);
                var rangeStream = new NativeArray<uint>(ranges, Allocator.Persistent);
                try
                {
                    new WriteJob
                    {
                        Indices = input.Indices,
                        Materials = input.Materials,
                        IndexStart = input.IndexStart,
                        TriangleCount = input.TriangleCount,
                        Positions = input.Positions,
                        Normals = input.Normals,
                        Colors = input.Colors,
                        Uv0 = input.Uv0,
                        Uv1 = input.Uv1,
                        Uv2 = input.Uv2,
                        Uv3 = input.Uv3,
                        Fields = input.Fields,
                        Components = input.Components,
                        InverseStep = input.InverseStep,
                        LocalVertices = localVertices,
                        LocalCorners = localCorners,
                        ClusterVertices = clusterVertices,
                        GridMin = gridMin,
                        MaterialMask = materialMask,
                        Layout = layout,
                        Ranges = rangeStream,
                        PositionStream = positionStream,
                        AttributeStream = attributeStream,
                        TriangleStream = triangleStream
                    }.Schedule(clusterCount, 16).Complete();
                    data.Positions = positionStream.ToArray();
                    data.Attributes = attributeStream.ToArray();
                    data.Triangles = triangleStream.ToArray();
                    data.AttributeRanges = ranges;
                }
                finally
                {
                    positionStream.Dispose();
                    attributeStream.Dispose();
                    triangleStream.Dispose();
                    rangeStream.Dispose();
                }

                data.Clusters = new VgCluster[clusterCount];
                int3 meshMin = int.MaxValue;
                int3 meshMax = int.MinValue;
                float step = data.PositionStep;
                for (int index = 0; index < clusterCount; index++)
                {
                    Cluster cluster = dag.Clusters[index];
                    ClusterLayout clusterLayout = layout[index];
                    meshMin = math.min(meshMin, gridMin[index]);
                    meshMax = math.max(meshMax, gridMax[index]);
                    float3 boxMin = (float3)gridMin[index] * step;
                    float3 boxMax = (float3)gridMax[index] * step;
                    Vector4 sphere = cluster.Bounds;
                    // A grid point is at most half a step diagonal from its source position.
                    sphere.w += step;
                    data.Clusters[index] = new VgCluster
                    {
                        Sphere = sphere,
                        LodSphere = cluster.LodBounds,
                        ParentSphere = cluster.ParentBounds,
                        BoxCenter = (boxMin + boxMax) * 0.5f,
                        LodError = cluster.LodError,
                        BoxExtent = (boxMax - boxMin) * 0.5f,
                        ParentError = float.IsPositiveInfinity(cluster.ParentError) ? VgCluster.RootParentError :
                            cluster.ParentError,
                        GridMin = new Vector3Int(gridMin[index].x, gridMin[index].y, gridMin[index].z),
                        Packing = VgCluster.PackBits(clusterLayout.PositionBits.x, clusterLayout.PositionBits.y,
                            clusterLayout.PositionBits.z, clusterLayout.IndexBits, clusterLayout.MaterialBits,
                            clusterLayout.AttributeBits),
                        PositionStart = (uint)clusterLayout.PositionStart,
                        AttributeStart = (uint)clusterLayout.AttributeStart,
                        VertexCount = (uint)clusterVertices[index],
                        TriangleStart = (uint)clusterLayout.TriangleStart,
                        TriangleCount = (uint)cluster.TriangleCount,
                        Level = (uint)cluster.Level,
                        MaterialMask = materialMask[index],
                        Group = cluster.Group
                    };
                }
                var bounds = new Bounds();
                if (clusterCount > 0)
                {
                    bounds.SetMinMax((float3)meshMin * step, (float3)meshMax * step);
                }
                data.Bounds = bounds;
                data.Sphere = EnclosingSphere(data.Clusters);
                // The attribute ranges of a cluster are found by its index, so they follow the new order.
                int[] order = ClusterOrder(dag);
                var sorted = new VgCluster[clusterCount];
                var sortedRanges = new uint[data.AttributeRanges.Length];
                for (int index = 0; index < clusterCount; index++)
                {
                    sorted[index] = data.Clusters[order[index]];
                    Array.Copy(data.AttributeRanges, order[index] * data.RangeStride, sortedRanges,
                        index * data.RangeStride, data.RangeStride);
                }
                data.Clusters = sorted;
                data.AttributeRanges = sortedRanges;
            }
            finally
            {
                input.Dispose();
                localVertices.Dispose();
                localCorners.Dispose();
                clusterVertices.Dispose();
                gridMin.Dispose();
                gridMax.Dispose();
                materialMask.Dispose();
                codeMin.Dispose();
                codeMax.Dispose();
                layout.Dispose();
            }
        }

        // The bits of an unsigned range: 0 for one value.
        private static int Bits(uint range)
        {
            return range == 0 ? 0 : 32 - math.lzcnt(range);
        }

        private static long Words(long bits)
        {
            return (bits + 31) / 32;
        }

        // A sphere around all cluster, error and parent spheres.
        private static Vector4 EnclosingSphere(VgCluster[] clusters)
        {
            if (clusters.Length == 0) return Vector4.zero;

            float3 minimum = float.MaxValue;
            float3 maximum = float.MinValue;
            foreach (VgCluster cluster in clusters)
            {
                foreach (float4 sphere in new float4[] { cluster.Sphere, cluster.LodSphere, cluster.ParentSphere })
                {
                    minimum = math.min(minimum, sphere.xyz - sphere.w);
                    maximum = math.max(maximum, sphere.xyz + sphere.w);
                }
            }
            float3 center = (minimum + maximum) * 0.5f;
            float radius = 0f;
            foreach (VgCluster cluster in clusters)
            {
                foreach (float4 sphere in new float4[] { cluster.Sphere, cluster.LodSphere, cluster.ParentSphere })
                {
                    radius = math.max(radius, math.distance(sphere.xyz, center) + sphere.w);
                }
            }
            return new Vector4(center.x, center.y, center.z, radius * 1.001f);
        }

        private static VgVertexField Field(VgVertexChannel channel, VgAttributeEncoding encoding, int components)
        {
            return new VgVertexField { Channel = channel, Encoding = encoding, Components = (byte)components };
        }

        private static void AppendArray<T>(ref Hash128 hash, T[] array) where T : unmanaged
        {
            hash.Append(array == null ? -1 : array.Length);
            if (array != null)
            {
                hash.Append(array);
            }
        }
        #endregion

        #region Jobs
        // The bit counts and stream starts of one cluster.
        private struct ClusterLayout
        {
            public int3 PositionBits;
            public int IndexBits;
            public int MaterialBits;
            public int AttributeBits;
            public int PositionStart;
            public int AttributeStart;
            public int TriangleStart;
            public int RangeStart;
        }

        // The source and hierarchy arrays that both encode jobs read. A job keeps the arrays as read-only fields and
        // makes this struct in its Execute method. As a job field, the struct gave wrong values in Burst (2026-11-19).
        private struct EncodeInput : IDisposable
        {
            public NativeArray<int> Indices;
            public NativeArray<int> Materials;
            public NativeArray<int> IndexStart;
            public NativeArray<int> TriangleCount;
            public NativeArray<float3> Positions;
            public NativeArray<float4> Normals;
            public NativeArray<Color32> Colors;
            public NativeArray<float4> Uv0;
            public NativeArray<float4> Uv1;
            public NativeArray<float4> Uv2;
            public NativeArray<float4> Uv3;
            public NativeArray<VgVertexField> Fields;
            public int Components;
            public float InverseStep;

            public EncodeInput(VgMeshSource source, ClusterDag dag, VgMeshData data)
            {
                Indices = new NativeArray<int>(dag.Indices, Allocator.Persistent);
                Materials = dag.TriangleMaterials != null ?
                    new NativeArray<int>(dag.TriangleMaterials, Allocator.Persistent) :
                    new NativeArray<int>(dag.Indices.Length / 3, Allocator.Persistent);
                IndexStart = new NativeArray<int>(dag.Clusters.Length, Allocator.Persistent);
                TriangleCount = new NativeArray<int>(dag.Clusters.Length, Allocator.Persistent);
                for (int cluster = 0; cluster < dag.Clusters.Length; cluster++)
                {
                    IndexStart[cluster] = dag.Clusters[cluster].IndexStart;
                    TriangleCount[cluster] = dag.Clusters[cluster].TriangleCount;
                }
                Positions = new NativeArray<float3>(source.Positions.Length, Allocator.Persistent);
                Positions.Reinterpret<Vector3>().CopyFrom(source.Positions);
                Normals = new NativeArray<float4>(source.Normals?.Length ?? 0, Allocator.Persistent);
                if (source.Normals != null)
                {
                    Normals.Reinterpret<Vector4>().CopyFrom(source.Normals);
                }
                Colors = new NativeArray<Color32>(source.Colors?.Length ?? 0, Allocator.Persistent);
                if (source.Colors != null)
                {
                    Colors.CopyFrom(source.Colors);
                }
                Uv0 = UvArray(source, 0);
                Uv1 = UvArray(source, 1);
                Uv2 = UvArray(source, 2);
                Uv3 = UvArray(source, 3);
                Fields = new NativeArray<VgVertexField>(data.Fields, Allocator.Persistent);
                Components = data.ComponentCount;
                InverseStep = 1f / data.PositionStep;
            }

            // The code of one component of one vertex. Components follow the field order.
            public uint Code(int vertex, int component)
            {
                for (int index = 0; index < Fields.Length; index++)
                {
                    VgVertexField field = Fields[index];
                    if (component >= field.CodeCount)
                    {
                        component -= field.CodeCount;
                        continue;
                    }
                    switch (field.Channel)
                    {
                        case VgVertexChannel.Normal:
                            return OctahedralCode(Normals[vertex].xyz, component, field.Precision);
                        case VgVertexChannel.Color:
                            Color32 color = Colors[vertex];
                            return component switch { 0 => color.r, 1 => color.g, 2 => color.b, _ => color.a };
                    }
                    float value = field.Channel switch
                    {
                        VgVertexChannel.NormalW => Normals[vertex].w,
                        VgVertexChannel.Uv0 => Uv0[vertex][component],
                        VgVertexChannel.Uv1 => Uv1[vertex][component],
                        VgVertexChannel.Uv2 => Uv2[vertex][component],
                        _ => Uv3[vertex][component]
                    };
                    return field.Encoding switch
                    {
                        VgAttributeEncoding.Half => OrderedHalf(HalfNearestEven(value)),
                        VgAttributeEncoding.Unorm8 => (uint)math.round(math.saturate(value) * 255f),
                        VgAttributeEncoding.Fixed => (uint)(int)math.floor(value * math.pow(2f, -field.Precision) + 0.5f) ^
                            0x80000000u,
                        _ => OrderedFloat(math.asuint(value))
                    };
                }
                return 0;
            }

            public int3 GridPoint(int vertex)
            {
                return (int3)math.round(Positions[vertex] * InverseStep);
            }

            public void Dispose()
            {
                Indices.Dispose();
                Materials.Dispose();
                IndexStart.Dispose();
                TriangleCount.Dispose();
                Positions.Dispose();
                Normals.Dispose();
                Colors.Dispose();
                Uv0.Dispose();
                Uv1.Dispose();
                Uv2.Dispose();
                Uv3.Dispose();
                Fields.Dispose();
            }

            private static NativeArray<float4> UvArray(VgMeshSource source, int channel)
            {
                Vector4[] uvs = source.Uvs[channel];
                var array = new NativeArray<float4>(uvs?.Length ?? 0, Allocator.Persistent);
                if (uvs != null)
                {
                    array.Reinterpret<Vector4>().CopyFrom(uvs);
                }
                return array;
            }
        }

        // Local vertex lists (first use order), the grid box, the material mask and the code ranges of each cluster.
        // A cluster writes its lists at its own index range.
        [BurstCompile(CompileSynchronously = true)]
        private struct CountJob : IJobParallelFor
        {
            [ReadOnly] public NativeArray<int> Indices;
            [ReadOnly] public NativeArray<int> Materials;
            [ReadOnly] public NativeArray<int> IndexStart;
            [ReadOnly] public NativeArray<int> TriangleCount;
            [ReadOnly] public NativeArray<float3> Positions;
            [ReadOnly] public NativeArray<float4> Normals;
            [ReadOnly] public NativeArray<Color32> Colors;
            [ReadOnly] public NativeArray<float4> Uv0;
            [ReadOnly] public NativeArray<float4> Uv1;
            [ReadOnly] public NativeArray<float4> Uv2;
            [ReadOnly] public NativeArray<float4> Uv3;
            [ReadOnly] public NativeArray<VgVertexField> Fields;
            public int Components;
            public float InverseStep;
            [NativeDisableParallelForRestriction] public NativeArray<int> LocalVertices;
            [NativeDisableParallelForRestriction] public NativeArray<int> LocalCorners;
            public NativeArray<int> ClusterVertices;
            public NativeArray<int3> GridMin;
            public NativeArray<int3> GridMax;
            public NativeArray<uint> MaterialMask;
            [NativeDisableParallelForRestriction] public NativeArray<uint> CodeMin;
            [NativeDisableParallelForRestriction] public NativeArray<uint> CodeMax;

            public void Execute(int cluster)
            {
                var input = new EncodeInput
                {
                    Indices = Indices,
                    Materials = Materials,
                    IndexStart = IndexStart,
                    TriangleCount = TriangleCount,
                    Positions = Positions,
                    Normals = Normals,
                    Colors = Colors,
                    Uv0 = Uv0,
                    Uv1 = Uv1,
                    Uv2 = Uv2,
                    Uv3 = Uv3,
                    Fields = Fields,
                    Components = Components,
                    InverseStep = InverseStep
                };
                int start = input.IndexStart[cluster];
                int corners = input.TriangleCount[cluster] * 3;
                int components = input.Components;
                var localOf = new UnsafeHashMap<int, int>(corners, Allocator.Persistent);
                int count = 0;
                int3 minimum = int.MaxValue;
                int3 maximum = int.MinValue;
                for (int component = 0; component < components; component++)
                {
                    CodeMin[cluster * components + component] = uint.MaxValue;
                    CodeMax[cluster * components + component] = 0;
                }
                for (int corner = 0; corner < corners; corner++)
                {
                    int vertex = input.Indices[start + corner];
                    if (!localOf.TryGetValue(vertex, out int local))
                    {
                        local = count++;
                        localOf.Add(vertex, local);
                        LocalVertices[start + local] = vertex;
                        int3 grid = input.GridPoint(vertex);
                        minimum = math.min(minimum, grid);
                        maximum = math.max(maximum, grid);
                        for (int component = 0; component < components; component++)
                        {
                            uint code = input.Code(vertex, component);
                            int index = cluster * components + component;
                            CodeMin[index] = math.min(CodeMin[index], code);
                            CodeMax[index] = math.max(CodeMax[index], code);
                        }
                    }
                    LocalCorners[start + corner] = local;
                }
                uint mask = 0;
                for (int triangle = start / 3; triangle < (start + corners) / 3; triangle++)
                {
                    mask |= 1u << input.Materials[triangle];
                }
                localOf.Dispose();
                ClusterVertices[cluster] = count;
                GridMin[cluster] = minimum;
                GridMax[cluster] = maximum;
                MaterialMask[cluster] = mask;
            }
        }

        // Writes the positions, the attributes and the triangles of each cluster in its own ranges.
        [BurstCompile(CompileSynchronously = true)]
        private struct WriteJob : IJobParallelFor
        {
            [ReadOnly] public NativeArray<int> Indices;
            [ReadOnly] public NativeArray<int> Materials;
            [ReadOnly] public NativeArray<int> IndexStart;
            [ReadOnly] public NativeArray<int> TriangleCount;
            [ReadOnly] public NativeArray<float3> Positions;
            [ReadOnly] public NativeArray<float4> Normals;
            [ReadOnly] public NativeArray<Color32> Colors;
            [ReadOnly] public NativeArray<float4> Uv0;
            [ReadOnly] public NativeArray<float4> Uv1;
            [ReadOnly] public NativeArray<float4> Uv2;
            [ReadOnly] public NativeArray<float4> Uv3;
            [ReadOnly] public NativeArray<VgVertexField> Fields;
            public int Components;
            public float InverseStep;
            [ReadOnly] public NativeArray<int> LocalVertices;
            [ReadOnly] public NativeArray<int> LocalCorners;
            [ReadOnly] public NativeArray<int> ClusterVertices;
            [ReadOnly] public NativeArray<int3> GridMin;
            [ReadOnly] public NativeArray<uint> MaterialMask;
            [ReadOnly] public NativeArray<ClusterLayout> Layout;
            [ReadOnly] public NativeArray<uint> Ranges;
            [NativeDisableParallelForRestriction] public NativeArray<uint> PositionStream;
            [NativeDisableParallelForRestriction] public NativeArray<uint> AttributeStream;
            [NativeDisableParallelForRestriction] public NativeArray<uint> TriangleStream;

            public void Execute(int cluster)
            {
                var input = new EncodeInput
                {
                    Indices = Indices,
                    Materials = Materials,
                    IndexStart = IndexStart,
                    TriangleCount = TriangleCount,
                    Positions = Positions,
                    Normals = Normals,
                    Colors = Colors,
                    Uv0 = Uv0,
                    Uv1 = Uv1,
                    Uv2 = Uv2,
                    Uv3 = Uv3,
                    Fields = Fields,
                    Components = Components,
                    InverseStep = InverseStep
                };
                ClusterLayout layout = Layout[cluster];
                int start = input.IndexStart[cluster];
                int components = input.Components;
                long positionBit = (long)layout.PositionStart * 32;
                long attributeBit = (long)layout.AttributeStart * 32;
                for (int local = 0; local < ClusterVertices[cluster]; local++)
                {
                    int vertex = LocalVertices[start + local];
                    int3 offset = input.GridPoint(vertex) - GridMin[cluster];
                    WriteBits(PositionStream, ref positionBit, (uint)offset.x, layout.PositionBits.x);
                    WriteBits(PositionStream, ref positionBit, (uint)offset.y, layout.PositionBits.y);
                    WriteBits(PositionStream, ref positionBit, (uint)offset.z, layout.PositionBits.z);
                    for (int component = 0; component < components; component++)
                    {
                        uint minimum = Ranges[layout.RangeStart + component];
                        int bits = (int)(Ranges[layout.RangeStart + components + component / 4] >> (component % 4 * 8) &
                            255);
                        WriteBits(AttributeStream, ref attributeBit, input.Code(vertex, component) - minimum, bits);
                    }
                }
                long triangleBit = (long)layout.TriangleStart * 32;
                int triangleStart = start / 3;
                for (int triangle = 0; triangle < input.TriangleCount[cluster]; triangle++)
                {
                    int corner = start + triangle * 3;
                    WriteBits(TriangleStream, ref triangleBit, (uint)LocalCorners[corner], layout.IndexBits);
                    WriteBits(TriangleStream, ref triangleBit, (uint)LocalCorners[corner + 1], layout.IndexBits);
                    WriteBits(TriangleStream, ref triangleBit, (uint)LocalCorners[corner + 2], layout.IndexBits);
                    WriteBits(TriangleStream, ref triangleBit, (uint)input.Materials[triangleStart + triangle],
                        layout.MaterialBits);
                }
            }

            private static void WriteBits(NativeArray<uint> stream, ref long bit, uint value, int count)
            {
                if (count == 0) return;

                int word = (int)(bit >> 5);
                int shift = (int)(bit & 31);
                ulong shifted = (ulong)value << shift;
                stream[word] |= (uint)shifted;
                if (shift + count > 32)
                {
                    stream[word + 1] |= (uint)(shifted >> 32);
                }
                bit += count;
            }
        }
        #endregion

        #region Codes
        // An octahedral unit vector component as a code of the given bits (0 for x, 1 for y).
        private static uint OctahedralCode(float3 normal, int component, int bits)
        {
            float length = math.abs(normal.x) + math.abs(normal.y) + math.abs(normal.z);
            normal = length > 1e-20f ? normal / length : new float3(0f, 0f, 1f);
            float2 encoded = normal.xy;
            if (normal.z < 0f)
            {
                encoded = (1f - math.abs(normal.yx)) * math.select(-1f, 1f, normal.xy >= 0f);
            }
            uint2 codes = (uint2)math.round(math.saturate(encoded * 0.5f + 0.5f) * ((1u << bits) - 1u));
            return component == 0 ? codes.x : codes.y;
        }

        // The bits of a 16-bit float in an order that follows the value: negative values below positive values.
        private static uint OrderedHalf(uint half)
        {
            return (half & 0x8000u) != 0 ? ~half & 0xFFFFu : half | 0x8000u;
        }

        // The bits of a 32-bit float in an order that follows the value.
        private static uint OrderedFloat(uint bits)
        {
            return (bits & 0x80000000u) != 0 ? ~bits : bits | 0x80000000u;
        }

        // A float to a 16-bit float, rounded to the nearest even value (IEEE and GPU rounding). The Burst code of
        // math.f32tof16 rounds toward zero, so it does not give the same values as the managed code.
        private static uint HalfNearestEven(float value)
        {
            uint bits = math.asuint(value);
            uint sign = (bits >> 16) & 0x8000u;
            bits &= 0x7FFFFFFFu;
            uint half;
            if (bits >= 0x47800000u)
            {
                // Too large for a half: infinity, or a NaN that stays a NaN.
                half = bits > 0x7F800000u ? 0x7E00u : 0x7C00u;
            }
            else if (bits < 0x38800000u)
            {
                // A subnormal half: the float addition rounds the mantissa to the nearest even value.
                const uint magic = 0x3F000000u;
                half = math.asuint(math.asfloat(bits) + math.asfloat(magic)) - magic;
            }
            else
            {
                uint odd = (bits >> 13) & 1u;
                bits += 0xC8000FFFu + odd;
                half = bits >> 13;
            }
            return half | sign;
        }
        #endregion
    }
}
