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

        /// <summary>
        /// Voxel brick parents (as Unreal Nanite voxels): each group takes the simplified triangles or one voxel brick of
        /// its triangles, whichever has the smaller error, and bricks merge up to a root (<see cref="ClusterBrickInput"/>).
        /// The bricks hold geometry only (coverage, material slot, mean vertex values). Off by default; the project rule
        /// turns it on for meshes with masked materials (<see cref="VgMeshRule.GetBuildSettings(bool)"/>). Keep this
        /// field last before <see cref="SolidSlots"/>: while it is off, the hash covers only the fields before it.
        /// </summary>
        public bool VoxelBricks;

        /// <summary>
        /// With <see cref="VoxelBricks"/>: the material slots (one bit each) of closed solid surfaces, for example
        /// bark (<see cref="VgMaterials.SolidSlots"/>). Their triangles never become voxels: a group that holds one of
        /// them keeps simplified triangles, and the coverage rays of the voxels do not hit them. Bricks of a solid
        /// shell leave gaps where the far side shows through (dark speckle on trunks), and triangles simplify a solid
        /// shell well. 0: every slot can become voxels. The hash covers this field only when it is not 0, so data without
        /// solid slots keeps its key.
        /// </summary>
        public uint SolidSlots;

        /// <summary>
        /// With <see cref="VoxelBricks"/>: a mesh that ends in one voxel cluster gets coarser levels, each with about half
        /// of the bricks, until the root has at most this many bricks. For small plants that a view shows at a few pixels or
        /// a few shadow texels (<see cref="VgMeshRule.CoarsePlantShapes"/>). 0: the last level has at most 32 bricks, as
        /// Unreal Nanite. The hash covers this field only when it is not 0.
        /// </summary>
        public int RootBricks;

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

        /// <summary>
        /// The settings for meshes with masked materials (leaf cards): <see cref="Default"/> with a 4 times finer
        /// position grid (1/8192, 0.12 mm in meters). Overlapping and crossing cards otherwise change their depth order
        /// at some edge pixels. The data grows by about 3 to 4 percent.
        /// </summary>
        public static VgMeshSettings Masked
        {
            get
            {
                VgMeshSettings settings = Default;
                settings.PositionPrecision = 1f / 8192f;
                return settings;
            }
        }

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
        // 5: the simplification error holds the normals, the colors and the UVs with the Unreal Nanite weights (and the
        //    voxel bricks of 12-02: coverage pruning, Nanite voxel budget and brick cap).
        // 6: groups of 20 clusters (Unreal Nanite group size; was 4).
        // 7: the group error was the simplifier error with the attribute error (rejected 12-02).
        // 8: the group error is the distance error again (as 6).
        // 9: the group error was the error of the Unreal Nanite simplifier (patch option meshopt_SimplifyLoogaNaniteError;
        //    rejected 12-02: it is small only for Nanite's own collapse order and vertex placement).
        // 10: the group error is the distance error again (as 8).
        // 11: voxels go into bricks as Unreal Nanite packs them (a brick starts at any voxel).
        // 12: the Nanite-method builder (ClusterSimplifierKind.Quadric) is the default.
        // 13: a triangle lists its partition graph neighbors in its edge order (as Unreal Nanite).
        // 14: a cluster has at most 256 vertices (as Unreal Nanite): larger clusters split in two (SplitLargeClusters).
        // 15: a level where no group simplifies goes on once with bricks, so failed groups take voxels.
        public const int BuildVersion = 15;

        // The UV channels of a source that exist (xy), for the attribute error of the simplification (as Unreal Nanite),
        // or null without any. Index channels (VgAttributeEncoding.Index) are not simplifier attributes.
        internal static Vector2[][] SimplifierUvs(VgMeshSource source, VgMeshSettings settings)
        {
            int vertexCount = source.Positions.Length;
            var channels = new List<Vector2[]>();
            for (int channel = 0; channel < VgMeshSource.UvChannels; channel++)
            {
                if (!IsSimplifierUv(source, channel, settings)) continue;

                Vector4[] uv = source.Uvs[channel];

                var values = new Vector2[vertexCount];
                for (int vertex = 0; vertex < vertexCount; vertex++)
                {
                    values[vertex] = uv[vertex];
                }
                channels.Add(values);
            }
            return channels.Count > 0 ? channels.ToArray() : null;
        }

        // True when a UV channel of the source is an attribute of the simplification (SimplifierUvs).
        private static bool IsSimplifierUv(VgMeshSource source, int channel, VgMeshSettings settings)
        {
            Vector4[] uv = source.Uvs[channel];
            return uv != null && uv.Length == source.Positions.Length &&
                settings.UvEncoding(channel) != VgAttributeEncoding.Index;
        }

        // A grid coordinate converts to a float without rounding below 2^24, so the GPU decodes exact grid points
        // (8 km from the mesh origin at the default precision).
        private const float LargestGridCoordinate = 1 << 24;

        /// <summary>
        /// The halving levels above the merge levels of an assembly (<see cref="BuildAssembly"/>): each level keeps about
        /// half of the cards, so 8 levels reach 1/256 of the cards before the voxel bricks.
        /// </summary>
        public const int AssemblyCardLevels = 8;

        /// <summary>
        /// The error of the first merge level above the cards of an assembly, in card space (a card edge is 1): about 1/6
        /// of a card edge (USER 12-02). Closer views draw the cards as part instances; each next merge level doubles it.
        /// </summary>
        public const float AssemblyMergeError = 1f / 6f;

        /// <summary>Builds the virtual geometry of a mesh source.</summary>
        public static VgMeshData Build(VgMeshSource source, VgMeshSettings settings)
        {
            return Build(source, settings, null, null, out _);
        }

        /// <summary>
        /// Builds the virtual geometry of a mesh source with area-preserving cluster levels (as the Unreal Nanite
        /// "Preserve Area" option for foliage, <see cref="ClusterPreserveArea"/>). The new border vertices of the
        /// levels take all values of their source vertex and their own position.
        /// </summary>
        /// <param name="source">The mesh source.</param>
        /// <param name="settings">The settings. <see cref="VgMeshSettings.PreserveArea"/> (card levels) must be off.</param>
        /// <param name="preserveArea">The area-preserving levels.</param>
        internal static VgMeshData Build(VgMeshSource source, VgMeshSettings settings, ClusterPreserveArea preserveArea)
        {
            if (preserveArea == null) throw new ArgumentNullException(nameof(preserveArea));

            return Build(source, settings, null, null, out _, preserveArea);
        }

        /// <summary>
        /// Builds an assembly (as Unreal Nanite assemblies): each part once in card space, then the mesh, where each card
        /// shows its part root, placed by the card corners, with the corner values blended. The plain triangles of the
        /// source stay; the card triangles of the source are replaced. Coarser levels and voxel bricks of the mesh come
        /// from the placed part roots, so far views draw the whole assembly as one mesh.
        /// </summary>
        /// <param name="assembly">The source mesh, the parts and the cards (for example from the leaf cutout).</param>
        /// <param name="settings">
        /// The settings of the mesh. The levels above the cards preserve the leaf area (USER U-F23, as Nanite "Preserve
        /// Area" for foliage): first merge levels (all cards, each with a coarser part shape: the part cut at
        /// <see cref="AssemblyMergeError"/>, doubled per level, until the part root), then
        /// <see cref="AssemblyCardLevels"/> halving levels (half of the cards, the part roots enlarged), then the voxel
        /// bricks when <see cref="VgMeshSettings.VoxelBricks"/> is on. The parts build without bricks.
        /// </param>
        public static VgMeshData BuildAssembly(VgAssemblySource assembly, VgMeshSettings settings)
        {
            if (assembly?.Source == null) throw new ArgumentNullException(nameof(assembly));
            if (assembly.RigidParts.Count > 0) return BuildRigidAssembly(assembly, settings);

            VgMeshSource source = assembly.Source;
            Validate(source, settings);
            VgMeshSettings partSettings = settings;
            partSettings.PreserveArea = false;
            settings.PreserveArea = false;
            partSettings.VoxelBricks = false;
            partSettings.PositionPrecision = PartPositionPrecision;
            int partCount = assembly.Parts.Count;
            var data = new VgAssemblyData
            {
                Parts = new VgMeshData[partCount],
                PartSlots = new int[partCount],
                CardParts = new int[assembly.Cards.Count],
                CardScales = new float[assembly.Cards.Count]
            };
            var shapes = new PartShapes[partCount];
            // A card of each part: its UV0 corners give the exact map from part weights to UV0.
            var partCard = new int[partCount];
            Array.Fill(partCard, -1);
            foreach (VgAssemblyCard card in assembly.Cards)
            {
                if (partCard[card.Part] >= 0) continue;

                partCard[card.Part] = card.Triangle;
            }
            for (int part = 0; part < partCount; part++)
            {
                VgAssemblyPart input = assembly.Parts[part];
                data.PartSlots[part] = input.MaterialSlot;
                if (input.Indices == null || input.Indices.Length == 0) continue;

                VgPartLevels.Result levels = VgPartLevels.Build(input.Weights, input.Indices, partSettings.Clusters);
                VgMeshSource partSource = PartSource(input, levels, source, partCard[part]);
                data.Parts[part] = Build(partSource, partSettings, PartInput(input, levels), null,
                    out ClusterDag partDag);
                StampPartSlot(data.Parts[part], input.MaterialSlot);
                shapes[part] = ShapesOf(partDag, partSource, settings.Clusters);
            }
            VgMeshSource proxy = PlaceCards(assembly, shapes, data, out ClusterAssemblyInput cards,
                out ClusterCards cardLevels);
            // Leaf outlines are mesh borders: they simplify above the cards too.
            cards.SimplifyMeshBorders = true;
            VgMeshData mesh = Build(proxy, settings, cards, cardLevels, out _);
            StripCardGeometry(mesh, data);
            mesh.Assembly = data;
            return mesh;
        }

        #region Rigid Assembly
        // The part grid of a rigid assembly against the mesh grid: parts are stored once, so a 4 times finer grid costs
        // little and keeps a placed part within the mesh grid up to an instance scale of 4.
        private const float RigidPartGridDivisor = 4f;

        // A rigid assembly (USER 12-02, stage F L2, as Unreal Nanite assemblies): each rigid part builds its own
        // hierarchy with Preserve Area; a part of one cluster is one root cluster. The mesh: the plain triangles, then for
        // each instance one reference cluster at level 0 that holds the part root placed by the instance transform, then
        // one cluster hierarchy above them with Preserve Area (and voxel bricks with VoxelBricks). The reference clusters
        // keep no geometry: each draws its part.
        private static VgMeshData BuildRigidAssembly(VgAssemblySource assembly, VgMeshSettings settings)
        {
            if (assembly.Cards.Count > 0 || assembly.Parts.Count > 0)
            {
                throw new ArgumentException("An assembly has cards or rigid parts, not both.");
            }
            if (settings.PreserveArea)
            {
                throw new ArgumentException("A rigid assembly preserves area by its cluster levels: card levels must be off.");
            }
            VgMeshSource source = assembly.Source;
            Validate(source, settings);
            VgMeshSettings partSettings = settings;
            partSettings.VoxelBricks = false;
            partSettings.PositionPrecision = settings.PositionPrecision / RigidPartGridDivisor;
            int partCount = assembly.RigidParts.Count;
            int instanceCount = assembly.Instances.Count;
            var data = new VgAssemblyData
            {
                Parts = new VgMeshData[partCount],
                PartSlots = new int[partCount],
                PartConstants = new int[partCount],
                CardParts = new int[instanceCount],
                CardScales = new float[instanceCount],
                InstanceTransforms = new Vector4[instanceCount * 3]
            };
            var roots = new RigidRoot[partCount];
            for (int part = 0; part < partCount; part++)
            {
                VgRigidPart input = assembly.RigidParts[part];
                VgMeshSource partSource = RigidPartSource(input, source);
                data.Parts[part] = Build(partSource, partSettings, null, null, out ClusterDag partDag,
                    new ClusterPreserveArea());
                StampPartSlot(data.Parts[part], input.MaterialSlot);
                data.PartSlots[part] = input.MaterialSlot;
                data.PartConstants[part] = (input.ConstantColor ? 1 : 0) | (input.ConstantUvs[0] ? 2 : 0) |
                    (input.ConstantUvs[1] ? 4 : 0) | (input.ConstantUvs[2] ? 8 : 0) | (input.ConstantUvs[3] ? 16 : 0);
                roots[part] = RootOf(partDag, partSource);
            }
            VgMeshSource proxy = PlaceInstances(assembly, roots, data, out ClusterAssemblyInput instances);
            // Leaf outlines are mesh borders: they simplify above the instances too.
            instances.SimplifyMeshBorders = true;
            VgMeshData mesh = Build(proxy, settings, instances, null, out _, new ClusterPreserveArea());
            StripCardGeometry(mesh, data);
            mesh.Assembly = data;
            return mesh;
        }

        // The mesh source of a rigid part in its frame: the part channels, one material.
        private static VgMeshSource RigidPartSource(VgRigidPart part, VgMeshSource meshSource)
        {
            var source = new VgMeshSource
            {
                Positions = part.Positions,
                Normals = part.Normals,
                HasNormalW = meshSource.HasNormalW,
                Colors = part.Colors,
                Indices = part.Indices,
                MaterialCount = 1
            };
            for (int channel = 0; channel < VgMeshSource.UvChannels; channel++)
            {
                source.Uvs[channel] = part.Uvs[channel];
                source.UvComponents[channel] = meshSource.UvComponents[channel];
            }
            return source;
        }

        // The root of a rigid part hierarchy: its vertices (all channels, Preserve Area vertices included), its triangles
        // into them and the sphere that holds the error spheres of the root clusters.
        private sealed class RigidRoot
        {
            public VgMeshSource Vertices;
            public int[] Triangles;
            public Vector4 Bounds;
        }

        private static RigidRoot RootOf(ClusterDag dag, VgMeshSource partSource)
        {
            VgMeshSource expanded = dag.ExtraVertexOrigins.Length > 0 ? AddExtraVertices(partSource, dag) : partSource;
            var local = new Dictionary<int, int>();
            var vertices = new List<int>();
            var triangles = new List<int>();
            var box = new Bounds();
            bool first = true;
            foreach (Cluster cluster in dag.Clusters)
            {
                if (cluster.Group >= 0) continue;

                for (int index = 0; index < cluster.TriangleCount * 3; index++)
                {
                    int vertex = dag.Indices[cluster.IndexStart + index];
                    if (!local.TryGetValue(vertex, out int compact))
                    {
                        compact = vertices.Count;
                        local.Add(vertex, compact);
                        vertices.Add(vertex);
                    }
                    triangles.Add(compact);
                }
                Vector4 sphere = cluster.LodBounds;
                var sphereBox = new Bounds(sphere, Vector3.one * (2f * sphere.w));
                if (first)
                {
                    box = sphereBox;
                    first = false;
                }
                else
                {
                    box.Encapsulate(sphereBox);
                }
            }
            int[] order = vertices.ToArray();
            var root = new VgMeshSource
            {
                Positions = Pick(expanded.Positions, order),
                Normals = Pick(expanded.Normals, order),
                HasNormalW = expanded.HasNormalW,
                Colors = Pick(expanded.Colors, order),
                MaterialCount = 1
            };
            for (int channel = 0; channel < VgMeshSource.UvChannels; channel++)
            {
                root.Uvs[channel] = Pick(expanded.Uvs[channel], order);
                root.UvComponents[channel] = expanded.UvComponents[channel];
            }
            return new RigidRoot
            {
                Vertices = root,
                Triangles = triangles.ToArray(),
                Bounds = new Vector4(box.center.x, box.center.y, box.center.z, box.extents.magnitude)
            };
        }

        private static T[] Pick<T>(T[] values, int[] order)
        {
            if (values == null) return null;

            var picked = new T[order.Length];
            for (int index = 0; index < order.Length; index++)
            {
                picked[index] = values[order[index]];
            }
            return picked;
        }

        // The mesh source of a rigid assembly: the source vertices and plain triangles, then the part root of each
        // instance placed by its transform (normals by the inverse transpose, instance constants from the instance). Fills
        // the instance arrays of the assembly data and the reference input of the cluster build.
        private static VgMeshSource PlaceInstances(VgAssemblySource assembly, RigidRoot[] roots, VgAssemblyData data,
            out ClusterAssemblyInput instances)
        {
            VgMeshSource source = assembly.Source;
            int instanceCount = assembly.Instances.Count;
            int sourceTriangles = source.Indices.Length / 3;
            var replaced = new bool[sourceTriangles];
            int placedVertices = 0;
            foreach (VgPartInstance instance in assembly.Instances)
            {
                foreach (int triangle in instance.SourceTriangles)
                {
                    replaced[triangle] = true;
                }
                placedVertices += roots[instance.Part].Vertices.Positions.Length;
            }
            int sourceVertices = source.Positions.Length;
            int vertexTotal = sourceVertices + placedVertices;
            var proxy = new VgMeshSource
            {
                Positions = Grow(source.Positions, vertexTotal),
                Normals = Grow(source.Normals, vertexTotal),
                HasNormalW = source.HasNormalW,
                Colors = Grow(source.Colors, vertexTotal),
                MaterialCount = source.MaterialCount
            };
            for (int channel = 0; channel < VgMeshSource.UvChannels; channel++)
            {
                proxy.Uvs[channel] = Grow(source.Uvs[channel], vertexTotal);
                proxy.UvComponents[channel] = source.UvComponents[channel];
            }
            var indices = new List<int>(source.Indices.Length);
            var materials = new List<int>(sourceTriangles);
            var triangleInstance = new List<int>(sourceTriangles);
            for (int triangle = 0; triangle < sourceTriangles; triangle++)
            {
                if (replaced[triangle]) continue;

                indices.Add(source.Indices[triangle * 3]);
                indices.Add(source.Indices[triangle * 3 + 1]);
                indices.Add(source.Indices[triangle * 3 + 2]);
                materials.Add(source.TriangleMaterials != null ? source.TriangleMaterials[triangle] : 0);
                triangleInstance.Add(-1);
            }

            bool anyConstantColor = false;
            var constantUv = new bool[VgMeshSource.UvChannels];
            foreach (VgRigidPart part in assembly.RigidParts)
            {
                anyConstantColor |= part.ConstantColor;
                for (int channel = 0; channel < VgMeshSource.UvChannels; channel++)
                {
                    constantUv[channel] |= part.ConstantUvs[channel];
                }
            }
            data.InstanceColors = anyConstantColor ? new Color32[instanceCount] : null;
            for (int channel = 0; channel < VgMeshSource.UvChannels; channel++)
            {
                data.InstanceUvs[channel] = constantUv[channel] ? new Vector4[instanceCount] : null;
            }
            instances = new ClusterAssemblyInput
            {
                CardError = new float[instanceCount],
                CardBounds = new Vector4[instanceCount]
            };
            int next = sourceVertices;
            for (int index = 0; index < instanceCount; index++)
            {
                VgPartInstance instance = assembly.Instances[index];
                VgRigidPart part = assembly.RigidParts[instance.Part];
                RigidRoot root = roots[instance.Part];
                Matrix4x4 transform = instance.Transform;
                Matrix4x4 normalMatrix = transform.inverse.transpose;
                float scale = LargestAxisScale(transform);
                data.CardParts[index] = instance.Part;
                data.CardScales[index] = scale;
                data.InstanceTransforms[index * 3] = transform.GetRow(0);
                data.InstanceTransforms[index * 3 + 1] = transform.GetRow(1);
                data.InstanceTransforms[index * 3 + 2] = transform.GetRow(2);
                if (data.InstanceColors != null) data.InstanceColors[index] = instance.Color;
                for (int channel = 0; channel < VgMeshSource.UvChannels; channel++)
                {
                    if (data.InstanceUvs[channel] != null) data.InstanceUvs[channel][index] = instance.Uvs[channel];
                }
                Vector3 center = transform.MultiplyPoint3x4(root.Bounds);
                // A reference draws every level of its part, the finest included: its own error is 0.
                instances.CardBounds[index] = new Vector4(center.x, center.y, center.z, root.Bounds.w * scale);

                VgMeshSource vertices = root.Vertices;
                int first = next;
                for (int vertex = 0; vertex < vertices.Positions.Length; vertex++)
                {
                    proxy.Positions[next] = transform.MultiplyPoint3x4(vertices.Positions[vertex]);
                    if (proxy.Normals != null)
                    {
                        Vector4 normal = vertices.Normals[vertex];
                        Vector3 direction = normalMatrix.MultiplyVector(normal).normalized;
                        proxy.Normals[next] = new Vector4(direction.x, direction.y, direction.z, normal.w);
                    }
                    if (proxy.Colors != null)
                    {
                        proxy.Colors[next] = part.ConstantColor ? instance.Color : vertices.Colors[vertex];
                    }
                    for (int channel = 0; channel < VgMeshSource.UvChannels; channel++)
                    {
                        if (proxy.Uvs[channel] == null) continue;

                        proxy.Uvs[channel][next] = part.ConstantUvs[channel] ? instance.Uvs[channel] :
                            vertices.Uvs[channel][vertex];
                    }
                    next++;
                }
                for (int corner = 0; corner < root.Triangles.Length; corner += 3)
                {
                    indices.Add(first + root.Triangles[corner]);
                    indices.Add(first + root.Triangles[corner + 1]);
                    indices.Add(first + root.Triangles[corner + 2]);
                    materials.Add(part.MaterialSlot);
                    triangleInstance.Add(index);
                }
            }
            proxy.Indices = indices.ToArray();
            proxy.TriangleMaterials = source.MaterialCount > 1 ? materials.ToArray() : null;
            instances.TriangleCard = triangleInstance.ToArray();
            return proxy;
        }

        // The largest stretch of the transform (the largest singular value of its 3 x 3 part, by power iteration on
        // M^T M), so a part error times this value is an object-space error. Without shear it is the largest axis scale.
        private static float LargestAxisScale(Matrix4x4 transform)
        {
            var matrix = new double3x3(transform.m00, transform.m01, transform.m02, transform.m10, transform.m11,
                transform.m12, transform.m20, transform.m21, transform.m22);
            double3x3 gram = math.mul(math.transpose(matrix), matrix);
            var vector = new double3(0.577, 0.578, 0.579);
            double value = 0.0;
            for (int step = 0; step < 64; step++)
            {
                double3 next = math.mul(gram, vector);
                value = math.length(next);
                if (value <= 0.0) return 0f;

                vector = next / value;
            }
            return (float)math.sqrt(value);
        }
        #endregion

        // A part is built with one material; its clusters carry the slot of the part in the slots of the assembly, so the
        // GPU readers of material slots (classification, raster bins, resolve) need no card. The slot joins the hash:
        // equal geometry with another slot is another part.
        private static void StampPartSlot(VgMeshData part, int slot)
        {
            for (int index = 0; index < part.Clusters.Length; index++)
            {
                part.Clusters[index].MaterialMask = 1u << slot;
            }
            part.MaterialCount = slot + 1;
            part.SourceHash.Append(slot);
        }

        // The card clusters keep their records (spheres and errors, for the selection) without geometry: each card
        // draws its part, placed by the card corners. The placed part roots were only the source of the coarser levels.
        private static void StripCardGeometry(VgMeshData mesh, VgAssemblyData assembly)
        {
            var positions = new List<uint>(mesh.Positions.Length);
            var attributes = new List<uint>(mesh.Attributes.Length);
            var triangles = new List<uint>(mesh.Triangles.Length);
            for (int index = 0; index < mesh.Clusters.Length; index++)
            {
                ref VgCluster cluster = ref mesh.Clusters[index];
                bool brick = cluster.IsBrick;
                int positionWords = brick ? 0 : (int)Words((long)cluster.VertexCount *
                    (cluster.PositionBitsX + cluster.PositionBitsY + cluster.PositionBitsZ));
                int attributeWords = (int)Words((long)cluster.VertexCount * cluster.AttributeBits);
                int triangleWords = brick ? cluster.BrickCount * VgMeshData.BrickHeaderWords + (int)cluster.VertexCount :
                    (int)Words((long)cluster.TriangleCount * (3 * cluster.IndexBits + cluster.MaterialBits));
                if (cluster.Card >= 0)
                {
                    cluster.VertexCount = 0;
                    cluster.TriangleCount = 0;
                    cluster.PositionStart = 0;
                    cluster.AttributeStart = 0;
                    cluster.TriangleStart = 0;
                    cluster.Packing = 0;
                    cluster.GridMin = Vector3Int.zero;
                    cluster.MaterialMask = 1u << assembly.PartSlots[assembly.CardParts[cluster.Card]];
                    continue;
                }
                // A voxel cluster keeps its voxel edge in its position start (it has no positions).
                if (!brick)
                {
                    cluster.PositionStart = (uint)CopyWords(mesh.Positions, (int)cluster.PositionStart, positionWords,
                        positions);
                }
                cluster.AttributeStart = (uint)CopyWords(mesh.Attributes, (int)cluster.AttributeStart, attributeWords,
                    attributes);
                cluster.TriangleStart = (uint)CopyWords(mesh.Triangles, (int)cluster.TriangleStart, triangleWords,
                    triangles);
            }
            mesh.Positions = positions.ToArray();
            mesh.Attributes = attributes.ToArray();
            mesh.Triangles = triangles.ToArray();
        }

        // Appends a word range to a stream; returns its new start.
        private static int CopyWords(VgWords source, int start, int count, List<uint> target)
        {
            int first = target.Count;
            for (int word = 0; word < count; word++)
            {
                target.Add(source[start + word]);
            }
            return first;
        }

        // The position grid of the parts in card space (one unit = one card edge): 1/65536 of a card edge.
        private const float PartPositionPrecision = 1f / 65536f;

        // The shapes that the cards of a part show in the mesh: the vertices that they use (weights and UV0) and the
        // triangles (indices into those vertices) and card-space error of each shape. Shape 0 is the part root (the card
        // cluster: a stand-in, it keeps no geometry); shapes 1 to the end are the merge levels: the part cut at
        // AssemblyMergeError, doubled for each level, up to the cut that is the root. Bounds: the root error sphere.
        private sealed class PartShapes
        {
            public Vector2[] Weights;
            public Vector2[] Uv0;
            public readonly List<int[]> Triangles = new();
            public readonly List<float> Errors = new();
            public Vector4 Bounds;
        }

        private static PartShapes ShapesOf(ClusterDag dag, VgMeshSource partSource, ClusterDagSettings clusters)
        {
            var shapes = new PartShapes();
            var local = new Dictionary<int, int>();
            var weights = new List<Vector2>();
            var uv0 = new List<Vector2>();
            shapes.Triangles.Add(Cut(dag, float.PositiveInfinity, partSource, local, weights, uv0, out float rootError));
            shapes.Errors.Add(rootError);
            var box = new Bounds();
            bool first = true;
            foreach (Cluster cluster in dag.Clusters)
            {
                if (cluster.Group >= 0) continue;

                Vector4 sphere = cluster.LodBounds;
                var sphereBox = new Bounds(sphere, Vector3.one * (2f * sphere.w));
                if (first)
                {
                    box = sphereBox;
                    first = false;
                }
                else
                {
                    box.Encapsulate(sphereBox);
                }
            }
            shapes.Bounds = new Vector4(box.center.x, box.center.y, box.center.z, box.extents.magnitude);

            // The first merge level is the cut at AssemblyMergeError. Each next merge level is the first cut of the part
            // hierarchy (its parent errors, in order) with at most the cluster reduction (about half) of the triangles of
            // the level before, so the triangles halve as in a cluster level; the root ends the merge levels.
            var errors = new List<float> { AssemblyMergeError };
            foreach (Cluster cluster in dag.Clusters)
            {
                if (cluster.Group < 0 || cluster.ParentError <= AssemblyMergeError) continue;

                errors.Add(cluster.ParentError);
            }
            errors.Sort();
            foreach (float error in errors)
            {
                if (shapes.Triangles.Count > 1 && error >= rootError) break;

                int[] cut = Cut(dag, error, partSource, local, weights, uv0, out float cutError);
                int count = shapes.Triangles.Count;
                if (count == 1 || cut.Length <= shapes.Triangles[count - 1].Length * clusters.GroupReduction)
                {
                    shapes.Triangles.Add(cut);
                    shapes.Errors.Add(cutError);
                }
            }
            // The root ends the merge levels (it replaces a last level that it hardly reduces).
            int last = shapes.Triangles.Count - 1;
            int[] root = shapes.Triangles[0];
            if (last == 0 || root.Length <= shapes.Triangles[last].Length * clusters.MinimumProgress)
            {
                shapes.Triangles.Add(root);
                shapes.Errors.Add(rootError);
            }
            else if (root.Length < shapes.Triangles[last].Length)
            {
                shapes.Triangles[last] = root;
                shapes.Errors[last] = Mathf.Max(shapes.Errors[last], rootError);
            }
            shapes.Weights = weights.ToArray();
            shapes.Uv0 = uv0.ToArray();
            return shapes;
        }

        // The cut of a part DAG at a card-space error: the clusters with error <= error < parent error (the roots for
        // infinity). Returns its triangles as indices into the compact vertices (added in first-use order) and its
        // largest cluster error.
        private static int[] Cut(ClusterDag dag, float error, VgMeshSource partSource, Dictionary<int, int> local,
            List<Vector2> weights, List<Vector2> uv0, out float cutError)
        {
            var indices = new List<int>();
            cutError = 0f;
            foreach (Cluster cluster in dag.Clusters)
            {
                bool inCut = float.IsPositiveInfinity(error) ? cluster.Group < 0 :
                    cluster.LodError <= error && error < cluster.ParentError;
                if (!inCut) continue;

                cutError = Mathf.Max(cutError, cluster.LodError);
                for (int index = 0; index < cluster.TriangleCount * 3; index++)
                {
                    int vertex = dag.Indices[cluster.IndexStart + index];
                    if (!local.TryGetValue(vertex, out int compact))
                    {
                        compact = weights.Count;
                        local.Add(vertex, compact);
                        weights.Add(partSource.Positions[vertex]);
                        uv0.Add(partSource.Uvs[0][vertex]);
                    }
                    indices.Add(compact);
                }
            }
            return indices.ToArray();
        }

        // The cluster build input of a part: no cards; above level 0 the area-preserving part levels (VgPartLevels), which
        // also move the card edges (the gap between two cards stays within the error of the level). A part without such
        // levels gets cluster levels: the leaf outlines (mesh border) simplify, the vertices on the card edges stay, so
        // the parts of two cards that share an edge keep the same points on it.
        private static ClusterAssemblyInput PartInput(VgAssemblyPart part, VgPartLevels.Result levels)
        {
            const float OnEdge = 1e-5f;
            var input = new ClusterAssemblyInput
            {
                TriangleCard = new int[part.Indices.Length / 3],
                CardError = Array.Empty<float>(),
                CardBounds = Array.Empty<Vector4>(),
                SimplifyMeshBorders = true,
                LockedVertices = new bool[levels.Positions.Count],
                RootLevels = levels.Triangles.ToArray(),
                RootLevelErrors = levels.Errors.ToArray()
            };
            Array.Fill(input.TriangleCard, -1);
            for (int vertex = 0; vertex < part.Weights.Length; vertex++)
            {
                Vector2 weights = part.Weights[vertex];
                input.LockedVertices[vertex] = weights.x <= OnEdge || weights.y <= OnEdge ||
                    weights.x + weights.y >= 1f - OnEdge;
            }
            return input;
        }

        // A part in card space: position (weight 1, weight 2, 0), UV0 xy, one material. A moved outline copy of the part
        // levels takes the UV0 of the vertex that it was moved from plus its offset through the map from weights to UV0:
        // the UV0 corners of a card of the part (cardTriangle), else the least-squares map of the part vertices.
        private static VgMeshSource PartSource(VgAssemblyPart part, VgPartLevels.Result levels, VgMeshSource meshSource,
            int cardTriangle)
        {
            List<Vector2> positions = levels.Positions;
            int count = positions.Count;
            var source = new VgMeshSource
            {
                Positions = new Vector3[count],
                Indices = part.Indices,
                MaterialCount = 1
            };
            var uv0 = new Vector4[count];
            bool mapped;
            Vector2 axisX;
            Vector2 axisY;
            if (cardTriangle >= 0 && meshSource.Uvs[0] != null)
            {
                Vector2 corner0 = meshSource.Uvs[0][meshSource.Indices[cardTriangle * 3]];
                axisX = (Vector2)meshSource.Uvs[0][meshSource.Indices[cardTriangle * 3 + 1]] - corner0;
                axisY = (Vector2)meshSource.Uvs[0][meshSource.Indices[cardTriangle * 3 + 2]] - corner0;
                mapped = true;
            }
            else
            {
                mapped = UvMap(part, out _, out axisX, out axisY);
            }
            for (int vertex = 0; vertex < count; vertex++)
            {
                Vector2 weights = positions[vertex];
                source.Positions[vertex] = new Vector3(weights.x, weights.y, 0f);
                int origin = levels.Origins[vertex];
                Vector2 offset = weights - part.Weights[origin];
                Vector2 uv = part.Uv0[origin] + (mapped ? axisX * offset.x + axisY * offset.y : Vector2.zero);
                uv0[vertex] = new Vector4(uv.x, uv.y, 0f, 0f);
            }
            source.Uvs[0] = uv0;
            source.UvComponents[0] = 2;
            return source;
        }

        // The affine map from part weights to UV0 (least squares over the part vertices; exact for a cutout of one UV
        // triangle). False when the vertices lie on one line.
        private static bool UvMap(VgAssemblyPart part, out Vector2 origin, out Vector2 axisX, out Vector2 axisY)
        {
            // Normal equations of uv = origin + axisX x + axisY y, with the basis (1, x, y).
            var matrix = double3x3.zero;
            var sumU = double3.zero;
            var sumV = double3.zero;
            for (int vertex = 0; vertex < part.Weights.Length; vertex++)
            {
                var basis = new double3(1.0, part.Weights[vertex].x, part.Weights[vertex].y);
                matrix += new double3x3(basis * basis.x, basis * basis.y, basis * basis.z);
                sumU += basis * part.Uv0[vertex].x;
                sumV += basis * part.Uv0[vertex].y;
            }
            if (Math.Abs(math.determinant(matrix)) < 1e-12)
            {
                origin = axisX = axisY = Vector2.zero;
                return false;
            }
            double3x3 inverse = math.inverse(matrix);
            double3 mapU = math.mul(inverse, sumU);
            double3 mapV = math.mul(inverse, sumV);
            origin = new Vector2((float)mapU.x, (float)mapV.x);
            axisX = new Vector2((float)mapU.y, (float)mapV.y);
            axisY = new Vector2((float)mapU.z, (float)mapV.z);
            return true;
        }

        /// <summary>
        /// The plain mesh of a card assembly (USER 12-05: card trees build as plain virtual geometry, as the BroadLeaf
        /// trees): the source triangles that are no card, then the whole part of each card placed by the card (positions
        /// by the corner map, the other channels blended from the card corners, UV0 xy from the part), with the material
        /// slot of the part. The card corners stay in the vertex lists unused.
        /// </summary>
        /// <param name="assembly">An assembly with cards and parts (for example from the leaf cutout), no rigid parts.</param>
        public static VgMeshSource FlattenAssembly(VgAssemblySource assembly)
        {
            return FlattenAssembly(assembly, VgMeshSettings.Default);
        }

        /// <summary>
        /// <see cref="FlattenAssembly(VgAssemblySource)"/> for the build settings of the flat mesh: an index channel
        /// (<see cref="VgAttributeEncoding.Index"/>, for example the wind skeleton element in UV1) is not blended; each
        /// placed vertex takes the value of card corner 0, so a card moves with one skeleton element (as an Unreal Nanite
        /// assembly part with one bone).
        /// </summary>
        /// <param name="assembly">An assembly with cards and parts, no rigid parts.</param>
        /// <param name="settings">The settings that build the flat mesh.</param>
        public static VgMeshSource FlattenAssembly(VgAssemblySource assembly, VgMeshSettings settings)
        {
            if (assembly == null) throw new ArgumentNullException(nameof(assembly));
            if (assembly.RigidParts.Count > 0 || assembly.Instances.Count > 0)
            {
                throw new ArgumentException("Only a card assembly flattens (rigid parts keep their instances).");
            }
            VgMeshSource source = assembly.Source;
            int indexChannels = 0;
            for (int channel = 0; channel < VgMeshSource.UvChannels; channel++)
            {
                if (settings.UvEncoding(channel) == VgAttributeEncoding.Index) indexChannels |= 1 << channel;
            }
            int sourceTriangles = source.Indices.Length / 3;
            var isCard = new bool[sourceTriangles];
            long placedVertices = 0;
            long placedIndices = 0;
            foreach (VgAssemblyCard card in assembly.Cards)
            {
                isCard[card.Triangle] = true;
                placedVertices += assembly.Parts[card.Part].Weights.Length;
                placedIndices += assembly.Parts[card.Part].Indices.Length;
            }
            int vertexTotal = checked(source.Positions.Length + (int)placedVertices);
            var flat = new VgMeshSource
            {
                Positions = Grow(source.Positions, vertexTotal),
                Normals = Grow(source.Normals, vertexTotal),
                HasNormalW = source.HasNormalW,
                Colors = Grow(source.Colors, vertexTotal),
                MaterialCount = source.MaterialCount
            };
            for (int channel = 0; channel < VgMeshSource.UvChannels; channel++)
            {
                flat.Uvs[channel] = Grow(source.Uvs[channel], vertexTotal);
                flat.UvComponents[channel] = source.UvComponents[channel];
            }
            var indices = new List<int>(checked(source.Indices.Length + (int)placedIndices));
            var materials = new List<int>(indices.Capacity / 3);
            for (int triangle = 0; triangle < sourceTriangles; triangle++)
            {
                if (isCard[triangle]) continue;

                indices.Add(source.Indices[triangle * 3]);
                indices.Add(source.Indices[triangle * 3 + 1]);
                indices.Add(source.Indices[triangle * 3 + 2]);
                materials.Add(source.TriangleMaterials != null ? source.TriangleMaterials[triangle] : 0);
            }
            int next = source.Positions.Length;
            foreach (VgAssemblyCard card in assembly.Cards)
            {
                VgAssemblyPart part = assembly.Parts[card.Part];
                int c0 = source.Indices[card.Triangle * 3];
                int c1 = source.Indices[card.Triangle * 3 + 1];
                int c2 = source.Indices[card.Triangle * 3 + 2];
                int first = next;
                for (int vertex = 0; vertex < part.Weights.Length; vertex++)
                {
                    PlaceVertex(source, flat, next++, part.Weights[vertex], part.Uv0[vertex], c0, c1, c2, indexChannels);
                }
                for (int index = 0; index < part.Indices.Length; index += 3)
                {
                    indices.Add(first + part.Indices[index]);
                    indices.Add(first + part.Indices[index + 1]);
                    indices.Add(first + part.Indices[index + 2]);
                    materials.Add(part.MaterialSlot);
                }
            }
            flat.Indices = indices.ToArray();
            flat.TriangleMaterials = materials.ToArray();
            return flat;
        }

        // The mesh source of an assembly: the source vertices and plain triangles, then the part root of each card
        // placed by the card (positions by the corner map, other channels blended from the corners, UV0 xy from the
        // part). Fills the card arrays of the assembly data and the card input of the cluster build. The card levels
        // (cardLevels): level 0 is the placed part root; the merge levels place the part shapes (PartShapes) of the
        // card, all cards go; the halving levels place the part root enlarged by sqrt(2) for each level about its area
        // centre, half of the cards go. Each card level has vertices of its own, so a vertex gives its level.
        private static VgMeshSource PlaceCards(VgAssemblySource assembly, PartShapes[] shapes, VgAssemblyData data,
            out ClusterAssemblyInput cards, out ClusterCards cardLevels)
        {
            VgMeshSource source = assembly.Source;
            int cardCount = assembly.Cards.Count;
            int sourceTriangles = source.Indices.Length / 3;
            var isCard = new bool[sourceTriangles];
            // Each shape of a part as its own vertex list (compact part vertices) and triangles into that list.
            var shapeVertices = new int[shapes.Length][][];
            var shapeTriangles = new int[shapes.Length][][];
            for (int part = 0; part < shapes.Length; part++)
            {
                if (shapes[part] == null) continue;

                int count = shapes[part].Triangles.Count;
                shapeVertices[part] = new int[count][];
                shapeTriangles[part] = new int[count][];
                for (int shape = 0; shape < count; shape++)
                {
                    shapeTriangles[part][shape] = LocalTriangles(shapes[part].Triangles[shape], out shapeVertices[part][shape]);
                }
            }
            int placedVertices = 0;
            int placedTriangles = 0;
            int levelCount = 0;
            foreach (VgAssemblyCard card in assembly.Cards)
            {
                isCard[card.Triangle] = true;
                if (shapes[card.Part] == null) continue;

                int[][] vertices = shapeVertices[card.Part];
                int[][] triangles = shapeTriangles[card.Part];
                for (int shape = 0; shape < vertices.Length; shape++)
                {
                    placedVertices += vertices[shape].Length;
                    placedTriangles += triangles[shape].Length / 3;
                }
                placedVertices += AssemblyCardLevels * vertices[0].Length;
                placedTriangles += AssemblyCardLevels * triangles[0].Length / 3;
                levelCount = Math.Max(levelCount, vertices.Length - 1 + AssemblyCardLevels);
            }
            int sourceVertices = source.Positions.Length;
            int vertexTotal = sourceVertices + placedVertices;
            var proxy = new VgMeshSource
            {
                Positions = Grow(source.Positions, vertexTotal),
                Normals = Grow(source.Normals, vertexTotal),
                HasNormalW = source.HasNormalW,
                Colors = Grow(source.Colors, vertexTotal),
                MaterialCount = source.MaterialCount
            };
            for (int channel = 0; channel < VgMeshSource.UvChannels; channel++)
            {
                proxy.Uvs[channel] = Grow(source.Uvs[channel], vertexTotal);
                proxy.UvComponents[channel] = source.UvComponents[channel];
            }
            var indices = new List<int>(source.Indices.Length);
            var materials = new List<int>(sourceTriangles);
            var triangleCard = new List<int>(sourceTriangles);
            for (int triangle = 0; triangle < sourceTriangles; triangle++)
            {
                if (isCard[triangle]) continue;

                indices.Add(source.Indices[triangle * 3]);
                indices.Add(source.Indices[triangle * 3 + 1]);
                indices.Add(source.Indices[triangle * 3 + 2]);
                materials.Add(source.TriangleMaterials != null ? source.TriangleMaterials[triangle] : 0);
                triangleCard.Add(-1);
            }

            data.CardCorners = new Vector3[cardCount * 3];
            data.CardNormals = source.Normals != null ? new Vector4[cardCount * 3] : null;
            data.CardColors = source.Colors != null ? new Color32[cardCount * 3] : null;
            for (int channel = 0; channel < VgMeshSource.UvChannels; channel++)
            {
                data.CardUvs[channel] = source.Uvs[channel] != null ? new Vector4[cardCount * 3] : null;
            }
            cards = new ClusterAssemblyInput { CardError = new float[cardCount], CardBounds = new Vector4[cardCount] };
            int stride = levelCount + 1;
            cardLevels = new ClusterCards
            {
                Levels = levelCount,
                SourceVertexCount = vertexTotal,
                VertexSource = new int[vertexTotal],
                CardOfVertex = new int[vertexTotal],
                LevelVertices = Array.Empty<int>(),
                CardTriangleCount = new int[cardCount],
                CardCenters = new Vector3[cardCount],
                CardRanks = new float[cardCount],
                LevelTriangleStart = new int[cardCount * stride + 1],
                LevelTriangles = new int[placedTriangles * 3],
                LevelHalves = new bool[cardCount * stride],
                LevelErrors = new float[cardCount * stride],
                LevelOfVertex = new int[vertexTotal]
            };
            for (int vertex = 0; vertex < vertexTotal; vertex++)
            {
                cardLevels.VertexSource[vertex] = vertex;
                cardLevels.CardOfVertex[vertex] = -1;
                cardLevels.LevelOfVertex[vertex] = -1;
            }
            int next = sourceVertices;
            int levelCursor = 0;
            for (int cardIndex = 0; cardIndex < cardCount; cardIndex++)
            {
                VgAssemblyCard card = assembly.Cards[cardIndex];
                int c0 = source.Indices[card.Triangle * 3];
                int c1 = source.Indices[card.Triangle * 3 + 1];
                int c2 = source.Indices[card.Triangle * 3 + 2];
                Vector3 p0 = source.Positions[c0];
                Vector3 edge1 = source.Positions[c1] - p0;
                Vector3 edge2 = source.Positions[c2] - p0;
                float scale = CardScale(edge1, edge2);
                data.CardParts[cardIndex] = card.Part;
                data.CardScales[cardIndex] = scale;
                CopyCorners(source, data, cardIndex, c0, c1, c2);
                PartShapes shape = shapes[card.Part];
                int levelStart = cardIndex * stride;
                if (shape == null)
                {
                    for (int level = 0; level <= levelCount; level++)
                    {
                        cardLevels.LevelTriangleStart[levelStart + level] = levelCursor;
                    }
                    continue;
                }

                Vector4 bounds = shape.Bounds;
                Vector3 center = p0 + edge1 * bounds.x + edge2 * bounds.y;
                // A card reference draws every level of its part, the finest included: its own error is 0.
                cards.CardError[cardIndex] = 0f;
                cards.CardBounds[cardIndex] = new Vector4(center.x, center.y, center.z, bounds.w * scale);
                VgAssemblyPart part = assembly.Parts[card.Part];
                int[][] vertices = shapeVertices[card.Part];
                int[][] triangles = shapeTriangles[card.Part];
                int merges = vertices.Length - 1;

                // Level 0 (the part root) and the merge levels, unscaled.
                int rootFirst = next;
                for (int level = 0; level <= merges; level++)
                {
                    int first = next;
                    foreach (int vertex in vertices[level])
                    {
                        PlaceVertex(source, proxy, next, shape.Weights[vertex], shape.Uv0[vertex], c0, c1, c2);
                        cardLevels.CardOfVertex[next] = cardIndex;
                        cardLevels.LevelOfVertex[next] = level;
                        next++;
                    }
                    cardLevels.LevelTriangleStart[levelStart + level] = levelCursor;
                    cardLevels.LevelErrors[levelStart + level] = shape.Errors[level] * scale;
                    foreach (int index in triangles[level])
                    {
                        cardLevels.LevelTriangles[levelCursor++] = first + index;
                    }
                }
                int[] root = triangles[0];
                for (int index = 0; index < root.Length; index += 3)
                {
                    indices.Add(rootFirst + root[index]);
                    indices.Add(rootFirst + root[index + 1]);
                    indices.Add(rootFirst + root[index + 2]);
                    materials.Add(part.MaterialSlot);
                    triangleCard.Add(cardIndex);
                }
                cardLevels.CardTriangleCount[cardIndex] = part.Indices.Length / 3;
                Vector3 areaCenter = AreaCenter(proxy.Positions, rootFirst, root);
                cardLevels.CardCenters[cardIndex] = areaCenter;
                // The rank follows the card position, so it does not depend on the card order.
                cardLevels.CardRanks[cardIndex] = (math.hash(math.round((float3)areaCenter * 1024f)) & 0xFFFFFF) /
                    16777216f;

                // The halving levels: the part root enlarged about its area centre. The error of an enlarged root also
                // holds how far its outline moves: (enlargement - 1) x its radius about the centre.
                float radius = 0f;
                for (int vertex = 0; vertex < vertices[0].Length; vertex++)
                {
                    radius = Mathf.Max(radius, Vector3.Distance(proxy.Positions[rootFirst + vertex], areaCenter));
                }
                for (int halving = 1; halving <= AssemblyCardLevels; halving++)
                {
                    int level = merges + halving;
                    float enlarge = Mathf.Pow(2f, halving * 0.5f);
                    int first = next;
                    for (int vertex = 0; vertex < vertices[0].Length; vertex++)
                    {
                        int placed = rootFirst + vertex;
                        CopyVertex(proxy, placed, next);
                        proxy.Positions[next] = areaCenter + (proxy.Positions[placed] - areaCenter) * enlarge;
                        cardLevels.CardOfVertex[next] = cardIndex;
                        cardLevels.LevelOfVertex[next] = level;
                        next++;
                    }
                    cardLevels.LevelTriangleStart[levelStart + level] = levelCursor;
                    cardLevels.LevelHalves[levelStart + level] = true;
                    cardLevels.LevelErrors[levelStart + level] = shape.Errors[0] * scale + (enlarge - 1f) * radius;
                    foreach (int index in root)
                    {
                        cardLevels.LevelTriangles[levelCursor++] = first + index;
                    }
                }
                for (int level = merges + AssemblyCardLevels + 1; level <= levelCount; level++)
                {
                    cardLevels.LevelTriangleStart[levelStart + level] = levelCursor;
                }
            }
            cardLevels.LevelTriangleStart[cardCount * stride] = levelCursor;
            proxy.Indices = indices.ToArray();
            proxy.TriangleMaterials = source.MaterialCount > 1 ? materials.ToArray() : null;
            cards.TriangleCard = triangleCard.ToArray();
            return proxy;
        }

        // The triangles of a shape as indices into its own vertex list (vertices: the shape vertices in first-use order).
        private static int[] LocalTriangles(int[] triangles, out int[] vertices)
        {
            var local = new Dictionary<int, int>();
            var list = new List<int>();
            var result = new int[triangles.Length];
            for (int index = 0; index < triangles.Length; index++)
            {
                if (!local.TryGetValue(triangles[index], out int compact))
                {
                    compact = list.Count;
                    local.Add(triangles[index], compact);
                    list.Add(triangles[index]);
                }
                result[index] = compact;
            }
            vertices = list.ToArray();
            return result;
        }

        // The area centre of placed triangles (indices relative to first); the vertex mean when they have no area.
        private static Vector3 AreaCenter(Vector3[] positions, int first, int[] triangles)
        {
            double area = 0.0;
            var sum = double3.zero;
            var mean = double3.zero;
            for (int index = 0; index < triangles.Length; index += 3)
            {
                Vector3 a = positions[first + triangles[index]];
                Vector3 b = positions[first + triangles[index + 1]];
                Vector3 c = positions[first + triangles[index + 2]];
                double triangleArea = Vector3.Cross(b - a, c - a).magnitude * 0.5;
                area += triangleArea;
                sum += (double3)(float3)((a + b + c) / 3f) * triangleArea;
                mean += (double3)(float3)((a + b + c) / 3f);
            }
            double3 center = area > 0.0 ? sum / area : mean / math.max(1, triangles.Length / 3);
            return (Vector3)(float3)center;
        }

        // Copies all channels of a proxy vertex.
        private static void CopyVertex(VgMeshSource proxy, int from, int to)
        {
            proxy.Positions[to] = proxy.Positions[from];
            if (proxy.Normals != null)
            {
                proxy.Normals[to] = proxy.Normals[from];
            }
            if (proxy.Colors != null)
            {
                proxy.Colors[to] = proxy.Colors[from];
            }
            for (int channel = 0; channel < VgMeshSource.UvChannels; channel++)
            {
                if (proxy.Uvs[channel] == null) continue;

                proxy.Uvs[channel][to] = proxy.Uvs[channel][from];
            }
        }

        // The largest stretch of the corner map of a card: the larger singular value of the matrix [edge1 edge2].
        private static float CardScale(Vector3 edge1, Vector3 edge2)
        {
            float a = Vector3.Dot(edge1, edge1);
            float b = Vector3.Dot(edge1, edge2);
            float c = Vector3.Dot(edge2, edge2);
            float half = (a + c) * 0.5f;
            float root = Mathf.Sqrt(Mathf.Max(0f, half * half - (a * c - b * b)));
            return Mathf.Sqrt(half + root);
        }

        private static void CopyCorners(VgMeshSource source, VgAssemblyData data, int card, int c0, int c1, int c2)
        {
            int first = card * 3;
            data.CardCorners[first] = source.Positions[c0];
            data.CardCorners[first + 1] = source.Positions[c1];
            data.CardCorners[first + 2] = source.Positions[c2];
            if (data.CardNormals != null)
            {
                data.CardNormals[first] = source.Normals[c0];
                data.CardNormals[first + 1] = source.Normals[c1];
                data.CardNormals[first + 2] = source.Normals[c2];
            }
            if (data.CardColors != null)
            {
                data.CardColors[first] = source.Colors[c0];
                data.CardColors[first + 1] = source.Colors[c1];
                data.CardColors[first + 2] = source.Colors[c2];
            }
            for (int channel = 0; channel < VgMeshSource.UvChannels; channel++)
            {
                Vector4[] uvs = data.CardUvs[channel];
                if (uvs == null) continue;

                int components = source.UvComponents[channel];
                uvs[first] = MeshInput(source.Uvs[channel][c0], components);
                uvs[first + 1] = MeshInput(source.Uvs[channel][c1], components);
                uvs[first + 2] = MeshInput(source.Uvs[channel][c2], components);
            }
        }

        // A vertex value as a mesh draw gives it to a four-component input: z = 0 and w = 1 past the source components.
        private static Vector4 MeshInput(Vector4 value, int components)
        {
            if (components < 3) value.z = 0f;
            if (components < 4) value.w = 1f;
            return value;
        }

        // One placed part vertex: the corner map of its weights for the position, the corner blend for the other
        // channels, the part UV0 for UV0 xy.
        // indexChannels: bit n for an index UV channel n (the value of corner 0, never blended).
        private static void PlaceVertex(VgMeshSource source, VgMeshSource proxy, int target, Vector2 weights,
            Vector2 partUv0, int c0, int c1, int c2, int indexChannels = 0)
        {
            float w0 = 1f - weights.x - weights.y;
            float w1 = weights.x;
            float w2 = weights.y;
            proxy.Positions[target] = source.Positions[c0] * w0 + source.Positions[c1] * w1 + source.Positions[c2] * w2;
            if (proxy.Normals != null)
            {
                Vector4 normal = source.Normals[c0] * w0 + source.Normals[c1] * w1 + source.Normals[c2] * w2;
                Vector3 direction = ((Vector3)normal).normalized;
                proxy.Normals[target] = new Vector4(direction.x, direction.y, direction.z, normal.w);
            }
            if (proxy.Colors != null)
            {
                proxy.Colors[target] = Color32.Lerp(Color32.Lerp(source.Colors[c0], source.Colors[c1],
                    w1 / Mathf.Max(1e-6f, w0 + w1)), source.Colors[c2], w2);
            }
            for (int channel = 0; channel < VgMeshSource.UvChannels; channel++)
            {
                Vector4[] uvs = source.Uvs[channel];
                if (uvs == null) continue;

                Vector4 value = (indexChannels >> channel & 1) != 0 ? uvs[c0] : uvs[c0] * w0 + uvs[c1] * w1 + uvs[c2] * w2;
                if (channel == 0)
                {
                    value.x = partUv0.x;
                    value.y = partUv0.y;
                }
                proxy.Uvs[channel][target] = value;
            }
        }

        private static T[] Grow<T>(T[] array, int length)
        {
            if (array == null) return null;

            var grown = new T[length];
            Array.Copy(array, grown, array.Length);
            return grown;
        }

        // The build of a mesh source, with the assembly cards and the card levels (ClusterCards with level shapes, for
        // the source as it is) when given; also returns the cluster hierarchy. Without card levels, PreserveArea finds
        // the cards and adds their scaled copies.
        private static VgMeshData Build(VgMeshSource source, VgMeshSettings settings, ClusterAssemblyInput assembly,
            ClusterCards cardLevels, out ClusterDag builtDag, ClusterPreserveArea preserveArea = null)
        {
            Validate(source, settings);
            Hash128 sourceHash = ComputeSourceHash(source, settings);
            if (preserveArea != null)
            {
                // The Preserve Area levels make other data: they join the hash (builds without them keep their hash).
                sourceHash.Append(nameof(ClusterPreserveArea));
                sourceHash.Append(preserveArea.VertexCapacity);
            }
            ClusterCards cards = cardLevels ?? (settings.PreserveArea ? AddCardCopies(ref source, settings) : null);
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
            ClusterBrickInput bricks = settings.VoxelBricks ? BrickInput(source, step) : null;
            if (bricks != null)
            {
                bricks.SolidSlots = settings.SolidSlots;
                bricks.RootBricks = settings.RootBricks;
            }
            ClusterDag dag = ClusterDagBuilder.Build(source.Positions, normals, colors, source.Indices,
                source.TriangleMaterials, settings.Clusters, cards, bricks, assembly, preserveArea, SimplifierUvs(source, settings));
            builtDag = dag;
            if (dag.ExtraVertexOrigins.Length > 0)
            {
                source = AddExtraVertices(source, dag, settings);
            }
            if (assembly != null)
            {
                // Card clusters are references (StripCardGeometry): their placed part roots were only the source of
                // the coarser levels, so they encode no vertices and no triangles.
                for (int index = 0; index < dag.Clusters.Length; index++)
                {
                    if (dag.Clusters[index].AssemblyCard > 0) dag.Clusters[index].TriangleCount = 0;
                }
            }
            int voxelVertexStart = source.Positions.Length;
            uint[] voxelShapes = null;
            if (dag.Voxels != null && dag.Voxels.Length > 0)
            {
                voxelShapes = VoxelShapes(source, dag, out Vector4[] axes);
                source = AddVoxelVertices(source, dag, axes);
            }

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
            SplitLargeClusters(dag, source.Positions, settings.Clusters.Simplifier == ClusterSimplifierKind.Quadric);
            ClusterDagBuilder.Phase("encode");
            Encode(source, dag, data, voxelVertexStart, voxelShapes);
            ClusterDagBuilder.Phase("done");
            return data;
        }

        // The vertex values that each brick voxel averages: the normal (with w), the colour and each UV channel of the
        // source, as float4 channels in that order (AddVoxelVertices reads them back in the same order). Then the voxel
        // shape channels (VoxelShapes): the orientation n n^T of the normal (xx yy zz xy, xz yz 0 0) and the square of
        // UV0 (u^2 v^2 0 0). Means of these merge exactly into coarser bricks.
        private static ClusterBrickInput BrickInput(VgMeshSource source, float step)
        {
            int vertexCount = source.Positions.Length;
            var channels = new List<Vector4[]>();
            if (source.Normals != null) channels.Add(source.Normals);
            if (source.Colors != null)
            {
                var colors = new Vector4[vertexCount];
                for (int vertex = 0; vertex < vertexCount; vertex++)
                {
                    colors[vertex] = (Color)source.Colors[vertex];
                }
                channels.Add(colors);
            }
            for (int channel = 0; channel < VgMeshSource.UvChannels; channel++)
            {
                if (source.Uvs[channel] != null) channels.Add(source.Uvs[channel]);
            }
            if (source.Normals != null)
            {
                var orientation = new Vector4[vertexCount];
                var cross = new Vector4[vertexCount];
                for (int vertex = 0; vertex < vertexCount; vertex++)
                {
                    Vector3 normal = ((Vector3)source.Normals[vertex]).normalized;
                    orientation[vertex] = new Vector4(normal.x * normal.x, normal.y * normal.y, normal.z * normal.z,
                        normal.x * normal.y);
                    cross[vertex] = new Vector4(normal.x * normal.z, normal.y * normal.z, 0f, 0f);
                }
                channels.Add(orientation);
                channels.Add(cross);
            }
            if (source.Uvs[0] != null)
            {
                var square = new Vector4[vertexCount];
                for (int vertex = 0; vertex < vertexCount; vertex++)
                {
                    Vector4 uv = source.Uvs[0][vertex];
                    square[vertex] = new Vector4(uv.x * uv.x, uv.y * uv.y, 0f, 0f);
                }
                channels.Add(square);
            }
            var values = new Vector4[vertexCount * channels.Count];
            for (int vertex = 0; vertex < vertexCount; vertex++)
            {
                for (int channel = 0; channel < channels.Count; channel++)
                {
                    values[vertex * channels.Count + channel] = channels[channel][vertex];
                }
            }
            return new ClusterBrickInput
            {
                MinimumEdge = step,
                VertexValues = values,
                Channels = channels.Count,
                MaterialCount = Math.Max(1, source.MaterialCount)
            };
        }

        // The vertex channels of the brick values before the shape channels (BrickInput order).
        private static int VertexChannels(VgMeshSource source)
        {
            int count = (source.Normals != null ? 1 : 0) + (source.Colors != null ? 1 : 0);
            for (int channel = 0; channel < VgMeshSource.UvChannels; channel++)
            {
                if (source.Uvs[channel] != null) count++;
            }
            return count;
        }

        // The shape of each voxel, as the voxel word bits 13 to 28 (VgMeshData), and its leaf axis. Two-sided cards have
        // an axis, not a side: the axis is the main axis of the mean orientation n n^T (power iteration), with the sign
        // of the mean normal, and the agreement is 1 when all normals are on that axis and 0 for all directions (the
        // InstanceVoxelBaker rule). The UV spread is the area-weighted standard deviation of UV0, for the texture mip.
        private static uint[] VoxelShapes(VgMeshSource source, ClusterDag dag, out Vector4[] axes)
        {
            int channels = dag.VoxelChannels;
            int shape = VertexChannels(source);
            int orientation = source.Normals != null ? shape : -1;
            int square = source.Uvs[0] != null ? shape + (orientation >= 0 ? 2 : 0) : -1;
            int uv0 = source.Uvs[0] != null ? (source.Normals != null ? 1 : 0) + (source.Colors != null ? 1 : 0) : -1;
            var shapes = new uint[dag.Voxels.Length];
            axes = new Vector4[dag.Voxels.Length];
            for (int voxel = 0; voxel < dag.Voxels.Length; voxel++)
            {
                int start = voxel * channels;
                uint bits = 0;
                if (orientation >= 0)
                {
                    Vector4 mean = dag.VoxelValues[start];
                    Vector4 a = dag.VoxelValues[start + orientation];
                    Vector4 b = dag.VoxelValues[start + orientation + 1];
                    Vector3 axis = LeafAxis(a.x, a.y, a.z, a.w, b.x, b.y, mean, out float agreement);
                    axes[voxel] = new Vector4(axis.x, axis.y, axis.z, mean.w);
                    bits |= (uint)Mathf.RoundToInt(agreement * 255f) << 13;
                }
                if (square >= 0)
                {
                    Vector4 uv = dag.VoxelValues[start + uv0];
                    Vector4 uvSquare = dag.VoxelValues[start + square];
                    float variance = Mathf.Max(0f, uvSquare.x - uv.x * uv.x) + Mathf.Max(0f, uvSquare.y - uv.y * uv.y);
                    bits |= (uint)UvSpreadCode(Mathf.Sqrt(variance)) << 21;
                }
                shapes[voxel] = bits;
            }
            return shapes;
        }

        // The main axis of a mean orientation (xx yy zz xy xz yz) and its agreement; the sign follows the mean normal.
        private static Vector3 LeafAxis(float xx, float yy, float zz, float xy, float xz, float yz, Vector3 mean,
            out float agreement)
        {
            agreement = 0f;
            float trace = xx + yy + zz;
            Vector3 fallback = mean.sqrMagnitude > 1e-12f ? mean.normalized : Vector3.forward;
            if (trace <= 1e-9f) return fallback;

            // Power iteration from the mean normal with a fixed tilt (no start on an exact null direction).
            Vector3 axis = (fallback + new Vector3(0.11f, 0.13f, 0.17f)).normalized;
            float value = 0f;
            for (int iteration = 0; iteration < 24; iteration++)
            {
                var next = new Vector3(xx * axis.x + xy * axis.y + xz * axis.z, xy * axis.x + yy * axis.y + yz * axis.z,
                    xz * axis.x + yz * axis.y + zz * axis.z);
                value = next.magnitude;
                if (value <= 1e-12f) return fallback;

                axis = next / value;
            }
            agreement = Mathf.Clamp01((value / trace - 1f / 3f) * 1.5f);
            return Vector3.Dot(axis, mean) < 0f ? -axis : axis;
        }

        /// <summary>
        /// The 8-bit code of a UV spread (VgMeshData voxel word bits 21 to 28): 0 for at most 2^-16, else
        /// round((log2(spread) + 16) * 8), at most 255 (eighth-octave steps up to about 2^16).
        /// </summary>
        internal static int UvSpreadCode(float spread)
        {
            if (!(spread > 1f / 65536f)) return 0;

            return Mathf.Clamp(Mathf.RoundToInt((Mathf.Log(spread, 2f) + 16f) * 8f), 1, 255);
        }

        // The source with one vertex for each brick voxel after its vertices: the voxel centre and the mean values
        // (the normal replaced by the leaf axis of VoxelShapes), so the encoding writes voxel attributes as cluster
        // vertex attributes.
        // Preserve Area and quadric builds: the source with the new vertices of the hierarchy appended
        // (ClusterDag.ExtraVertexOrigins). Each new vertex takes its own position, its own attributes
        // (ClusterDag.ExtraVertexAttributes: normal, color, UV xy) and the other values of its source vertex.
        internal static VgMeshSource AddExtraVertices(VgMeshSource source, ClusterDag dag,
            VgMeshSettings settings = default)
        {
            int[] origins = dag.ExtraVertexOrigins;
            int vertexCount = source.Positions.Length;
            var expanded = new VgMeshSource
            {
                Positions = new Vector3[vertexCount + origins.Length],
                Normals = Extend(source.Normals, origins),
                HasNormalW = source.HasNormalW,
                Colors = Extend(source.Colors, origins),
                Indices = source.Indices,
                TriangleMaterials = source.TriangleMaterials,
                MaterialCount = source.MaterialCount
            };
            Array.Copy(source.Positions, expanded.Positions, vertexCount);
            Array.Copy(dag.ExtraVertexPositions, 0, expanded.Positions, vertexCount, origins.Length);
            for (int uv = 0; uv < VgMeshSource.UvChannels; uv++)
            {
                expanded.UvComponents[uv] = source.UvComponents[uv];
                expanded.Uvs[uv] = Extend(source.Uvs[uv], origins);
            }
            int stride = dag.ExtraVertexAttributeStride;
            float[] values = dag.ExtraVertexAttributes;
            if (stride == 0 || values.Length != origins.Length * stride) return expanded;

            // The attribute layout of ClusterDagBuilder: the normal, the color, then the UV channels that the build had
            // (SimplifierUvs skips missing channels).
            for (int index = 0; index < origins.Length; index++)
            {
                int vertex = vertexCount + index;
                int start = index * stride;
                int offset = 0;
                if (expanded.Normals != null)
                {
                    Vector4 normal = expanded.Normals[vertex];
                    expanded.Normals[vertex] = new Vector4(values[start], values[start + 1], values[start + 2], normal.w);
                    offset += 3;
                }
                if (expanded.Colors != null)
                {
                    expanded.Colors[vertex] = (Color32)new Color(values[start + offset], values[start + offset + 1],
                        values[start + offset + 2], values[start + offset + 3]);
                    offset += 4;
                }
                for (int uv = 0; uv < VgMeshSource.UvChannels && offset + 1 < stride; uv++)
                {
                    // An index channel keeps the value of the source vertex (it was no simplifier attribute).
                    if (!IsSimplifierUv(source, uv, settings)) continue;

                    Vector4[] channel = expanded.Uvs[uv];

                    Vector4 value = channel[vertex];
                    channel[vertex] = new Vector4(values[start + offset], values[start + offset + 1], value.z, value.w);
                    offset += 2;
                }
            }
            return expanded;
        }

        // The values with a copy of the value of each origin appended, or null for null values.
        private static T[] Extend<T>(T[] values, int[] origins)
        {
            if (values == null) return null;

            var extended = new T[values.Length + origins.Length];
            Array.Copy(values, extended, values.Length);
            for (int index = 0; index < origins.Length; index++)
            {
                extended[values.Length + index] = values[origins[index]];
            }
            return extended;
        }

        private static VgMeshSource AddVoxelVertices(VgMeshSource source, ClusterDag dag, Vector4[] axes)
        {
            int vertexCount = source.Positions.Length;
            int voxelCount = dag.Voxels.Length;
            var positions = new Vector3[vertexCount + voxelCount];
            Array.Copy(source.Positions, positions, vertexCount);
            foreach (Cluster cluster in dag.Clusters)
            {
                if (!cluster.IsBrick) continue;

                for (int brick = cluster.BrickStart; brick < cluster.BrickStart + cluster.BrickCount; brick++)
                {
                    ClusterBrick part = dag.Bricks[brick];
                    for (int voxel = part.VoxelStart; voxel < part.VoxelStart + part.VoxelCount; voxel++)
                    {
                        int index = dag.Voxels[voxel].Index;
                        const int Size = VgMeshData.BrickSize;
                        var cell = new Vector3(index % Size, index / Size % Size, index / (Size * Size));
                        positions[vertexCount + voxel] = part.Origin + (cell + Vector3.one * 0.5f) * cluster.VoxelEdge;
                    }
                }
            }

            int channels = dag.VoxelChannels;
            int channel = 0;
            var expanded = new VgMeshSource
            {
                Positions = positions,
                HasNormalW = source.HasNormalW,
                Indices = source.Indices,
                TriangleMaterials = source.TriangleMaterials,
                MaterialCount = source.MaterialCount
            };
            if (source.Normals != null)
            {
                expanded.Normals = Append(source.Normals, dag, channels, channel++, (voxel, value) => axes[voxel]);
            }
            if (source.Colors != null)
            {
                Vector4[] colors = Append(Array.ConvertAll(source.Colors, color => (Vector4)(Color)color), dag, channels,
                    channel++, (voxel, value) => value);
                expanded.Colors = Array.ConvertAll(colors, color => (Color32)(Color)color);
            }
            for (int uv = 0; uv < VgMeshSource.UvChannels; uv++)
            {
                expanded.UvComponents[uv] = source.UvComponents[uv];
                if (source.Uvs[uv] == null) continue;

                expanded.Uvs[uv] = Append(source.Uvs[uv], dag, channels, channel++, (voxel, value) => value);
            }
            return expanded;
        }

        // The source values of a vertex channel with the voxel means of one brick channel appended.
        private static Vector4[] Append(Vector4[] values, ClusterDag dag, int channels, int channel,
            Func<int, Vector4, Vector4> convert)
        {
            var result = new Vector4[values.Length + dag.Voxels.Length];
            Array.Copy(values, result, values.Length);
            for (int voxel = 0; voxel < dag.Voxels.Length; voxel++)
            {
                result[values.Length + voxel] = convert(voxel, dag.VoxelValues[voxel * channels + channel]);
            }
            return result;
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
            AppendSettings(ref hash, settings);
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
            if (settings.Clusters.Simplifier != ClusterSimplifierKind.Meshoptimizer)
            {
                // Another simplifier makes other data (meshoptimizer builds keep the hash form of BuildVersion 11).
                hash.Append(nameof(ClusterSimplifierKind));
                hash.Append((int)settings.Clusters.Simplifier);
            }
            return hash;
        }

        // The bytes of the settings before VoxelBricks: the whole struct before the field existed.
        private static readonly int SettingsBytesBeforeBricks =
            UnsafeUtility.GetFieldOffset(typeof(VgMeshSettings).GetField(nameof(VgMeshSettings.VoxelBricks)));

        // The bytes of the settings before SolidSlots: the whole struct before the field existed.
        private static readonly int SettingsBytesBeforeSolidSlots =
            UnsafeUtility.GetFieldOffset(typeof(VgMeshSettings).GetField(nameof(VgMeshSettings.SolidSlots)));

        /// <summary>
        /// Appends the settings to a hash. Without <see cref="VgMeshSettings.VoxelBricks"/> only the bytes before that
        /// field count, so data of builds before the field keeps its hash and its Library cache entries. The same holds
        /// for <see cref="VgMeshSettings.SolidSlots"/> and <see cref="VgMeshSettings.RootBricks"/> while they are 0.
        /// </summary>
        internal static unsafe void AppendSettings(ref Hash128 hash, VgMeshSettings settings)
        {
            if (settings.VoxelBricks)
            {
                hash.Append(&settings, (ulong)SettingsBytesBeforeSolidSlots);
                if (settings.SolidSlots != 0u)
                {
                    hash.Append(nameof(VgMeshSettings.SolidSlots));
                    hash.Append((int)settings.SolidSlots);
                }
                if (settings.RootBricks != 0)
                {
                    hash.Append(nameof(VgMeshSettings.RootBricks));
                    hash.Append(settings.RootBricks);
                }
                // The brick format: data with bricks of another brick size builds again.
                hash.Append(VgMeshData.BrickFormatVersion);
                return;
            }
            hash.Append(&settings, (ulong)SettingsBytesBeforeBricks);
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

                // An index channel is stored as Fixed (only the simplifier treats it differently).
                VgAttributeEncoding encoding = settings.UvEncoding(channel) == VgAttributeEncoding.Index ?
                    VgAttributeEncoding.Fixed : settings.UvEncoding(channel);
                VgVertexField uv = Field((VgVertexChannel)((int)VgVertexChannel.Uv0 + channel), encoding,
                    source.UvComponents[channel]);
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
                if (settings.UvEncoding(channel) == VgAttributeEncoding.Fixed ||
                    settings.UvEncoding(channel) == VgAttributeEncoding.Index)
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

        #region Cluster Split
        /// <summary>
        /// Splits each cluster of triangles with more than <see cref="VgMeshData.MaximumClusterVertices"/> vertices into
        /// the first and the second half of its triangles, as Unreal Nanite does before it encodes its clusters. Both
        /// halves keep the group, the errors and the error spheres of the cluster, so every cut stays the same; each half
        /// has the bounds of its own triangles. A half follows the other, so each group's child range grows by its split
        /// children and each group counts its split members twice. Returns true when it split a cluster.
        /// </summary>
        /// <param name="dag">The hierarchy. Its clusters and groups are replaced when a cluster splits.</param>
        /// <param name="positions">
        /// The vertex positions. An index past them is a new vertex of the hierarchy
        /// (<see cref="ClusterDag.ExtraVertexPositions"/>).
        /// </param>
        /// <param name="ritter">The sphere centre of a half: Ritter's centre (quadric builds) or the box centre.</param>
        internal static bool SplitLargeClusters(ClusterDag dag, Vector3[] positions, bool ritter)
        {
            int count = dag.Clusters.Length;
            var split = new bool[count];
            int splits = 0;
            var vertices = new HashSet<int>();
            for (int index = 0; index < count; index++)
            {
                Cluster cluster = dag.Clusters[index];
                // A voxel cluster holds voxels; a card cluster of an assembly has no triangles.
                if (cluster.IsBrick || cluster.TriangleCount < 2) continue;

                vertices.Clear();
                for (int corner = 0; corner < cluster.TriangleCount * 3; corner++)
                {
                    vertices.Add(dag.Indices[cluster.IndexStart + corner]);
                }
                if (vertices.Count <= VgMeshData.MaximumClusterVertices) continue;

                split[index] = true;
                splits++;
            }
            if (splits == 0) return false;

            // The new index of each cluster.
            var first = new int[count + 1];
            var clusters = new Cluster[count + splits];
            int cursor = 0;
            for (int index = 0; index < count; index++)
            {
                first[index] = cursor;
                Cluster cluster = dag.Clusters[index];
                if (!split[index])
                {
                    clusters[cursor++] = cluster;
                    continue;
                }
                // Each half has at most 64 triangles, so at most 192 vertices.
                int half = cluster.TriangleCount / 2;
                Cluster firstHalf = cluster;
                firstHalf.TriangleCount = half;
                SetHalfBounds(ref firstHalf, dag, positions, ritter);
                Cluster secondHalf = cluster;
                secondHalf.IndexStart = cluster.IndexStart + half * 3;
                secondHalf.TriangleCount = cluster.TriangleCount - half;
                SetHalfBounds(ref secondHalf, dag, positions, ritter);
                clusters[cursor++] = firstHalf;
                clusters[cursor++] = secondHalf;
            }
            first[count] = cursor;

            var groups = (ClusterGroup[])dag.Groups.Clone();
            for (int group = 0; group < groups.Length; group++)
            {
                ClusterGroup data = dag.Groups[group];
                int start = Math.Min(data.FirstChild, count);
                int end = Math.Min(data.FirstChild + data.ChildCount, count);
                groups[group].FirstChild = first[start];
                groups[group].ChildCount = first[end] - first[start];
            }
            for (int index = 0; index < count; index++)
            {
                int group = dag.Clusters[index].Group;
                if (split[index] && group >= 0) groups[group].ClusterCount++;
            }
            dag.Clusters = clusters;
            dag.Groups = groups;
            return true;
        }

        // The sphere and the box of the triangles of a cluster half (the cluster's other values stay).
        private static void SetHalfBounds(ref Cluster cluster, ClusterDag dag, Vector3[] positions, bool ritter)
        {
            int start = cluster.IndexStart;
            int corners = cluster.TriangleCount * 3;
            Vector3 minimum = HalfPosition(dag, positions, dag.Indices[start]);
            Vector3 maximum = minimum;
            for (int corner = 0; corner < corners; corner++)
            {
                Vector3 point = HalfPosition(dag, positions, dag.Indices[start + corner]);
                minimum = Vector3.Min(minimum, point);
                maximum = Vector3.Max(maximum, point);
            }
            Vector3 center = ritter ? RitterCenter(dag, positions, start, corners) : (minimum + maximum) * 0.5f;
            float radius = 0f;
            for (int corner = 0; corner < corners; corner++)
            {
                radius = Mathf.Max(radius, Vector3.Distance(HalfPosition(dag, positions, dag.Indices[start + corner]),
                    center));
            }
            cluster.Bounds = new Vector4(center.x, center.y, center.z, radius);
            var box = new Bounds();
            box.SetMinMax(minimum, maximum);
            cluster.Box = box;
        }

        // Ritter's bounding sphere centre of the corners (as the cluster spheres of ClusterDagBuilder, UE FSphere3f from
        // points): the two extreme points on the axis with the largest spread, then grown to each point outside.
        private static Vector3 RitterCenter(ClusterDag dag, Vector3[] positions, int start, int corners)
        {
            Vector3 firstPoint = HalfPosition(dag, positions, dag.Indices[start]);
            Vector3 low = firstPoint, high = firstPoint;
            Vector3 lowX = firstPoint, lowY = firstPoint, lowZ = firstPoint;
            Vector3 highX = firstPoint, highY = firstPoint, highZ = firstPoint;
            for (int corner = 0; corner < corners; corner++)
            {
                Vector3 point = HalfPosition(dag, positions, dag.Indices[start + corner]);
                if (point.x < low.x) { low.x = point.x; lowX = point; }
                if (point.y < low.y) { low.y = point.y; lowY = point; }
                if (point.z < low.z) { low.z = point.z; lowZ = point; }
                if (point.x > high.x) { high.x = point.x; highX = point; }
                if (point.y > high.y) { high.y = point.y; highY = point; }
                if (point.z > high.z) { high.z = point.z; highZ = point; }
            }
            Vector3 a = lowX, b = highX;
            if ((highY - lowY).sqrMagnitude > (b - a).sqrMagnitude)
            {
                a = lowY;
                b = highY;
            }
            if ((highZ - lowZ).sqrMagnitude > (b - a).sqrMagnitude)
            {
                a = lowZ;
                b = highZ;
            }
            Vector3 center = 0.5f * (a + b);
            float radius = 0.5f * Vector3.Distance(a, b);
            for (int corner = 0; corner < corners; corner++)
            {
                Vector3 point = HalfPosition(dag, positions, dag.Indices[start + corner]);
                float distance = Vector3.Distance(point, center);
                if (distance <= radius) continue;

                float t = 0.5f + 0.5f * (radius / distance);
                center = point + (center - point) * t;
                radius = 0.5f * (radius + distance);
            }
            return center;
        }

        private static Vector3 HalfPosition(ClusterDag dag, Vector3[] positions, int vertex)
        {
            return vertex < positions.Length ? positions[vertex] : dag.ExtraVertexPositions[vertex - positions.Length];
        }
        #endregion

        #region Encode
        private static void Encode(VgMeshSource source, ClusterDag dag, VgMeshData data, int voxelVertexStart,
            uint[] voxelShapes)
        {
            int clusterCount = dag.Clusters.Length;
            int components = data.ComponentCount;
            var input = new EncodeInput(source, dag, data, voxelVertexStart);
            var localVertices = new NativeArray<int>(input.Indices.Length, Allocator.Persistent);
            var localCorners = new NativeArray<int>(input.Indices.Length, Allocator.Persistent);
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
                    CornerCount = input.CornerCount,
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
                // A brick has the material slots of its voxels.
                for (int cluster = 0; cluster < clusterCount; cluster++)
                {
                    Cluster brick = dag.Clusters[cluster];
                    if (!brick.IsBrick) continue;

                    uint mask = 0;
                    for (int voxel = brick.VoxelStart; voxel < brick.VoxelStart + brick.VoxelCount; voxel++)
                    {
                        mask |= 1u << dag.Voxels[voxel].Material;
                    }
                    materialMask[cluster] = mask;
                }

                int materialBits = Bits((uint)Math.Max(0, data.MaterialCount - 1));
                var ranges = new uint[clusterCount * data.RangeStride];
                long positionWords = 0;
                long attributeWords = 0;
                long triangleWords = 0;
                for (int cluster = 0; cluster < clusterCount; cluster++)
                {
                    int vertices = clusterVertices[cluster];
                    // A voxel cluster holds its voxels as vertices (FindBrickDamage limits them).
                    if (vertices > VgMeshData.MaximumClusterVertices && !dag.Clusters[cluster].IsBrick)
                    {
                        throw new InvalidOperationException(
                            $"A cluster has more than {VgMeshData.MaximumClusterVertices} vertices.");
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

                    // A brick stores no positions and no triangles: its mask and voxel words take the triangle range.
                    bool brick = dag.Clusters[cluster].IsBrick;
                    var clusterLayout = new ClusterLayout
                    {
                        PositionBits = brick ? int3.zero :
                            new int3(Bits((uint)extent.x), Bits((uint)extent.y), Bits((uint)extent.z)),
                        IndexBits = brick ? 0 : Bits((uint)Math.Max(0, vertices - 1)),
                        MaterialBits = !brick && math.countbits(materialMask[cluster]) > 1 ? materialBits : 0,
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
                    triangleWords += brick ? dag.Clusters[cluster].BrickCount * VgMeshData.BrickHeaderWords + vertices :
                        Words((long)dag.Clusters[cluster].TriangleCount *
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
                    WriteBricks(dag, voxelShapes, layout, triangleStream);
                    data.Positions = new VgWords(positionStream.AsReadOnlySpan());
                    data.Attributes = new VgWords(attributeStream.AsReadOnlySpan());
                    data.Triangles = new VgWords(triangleStream.AsReadOnlySpan());
                }
                finally
                {
                    positionStream.Dispose();
                    attributeStream.Dispose();
                    triangleStream.Dispose();
                    rangeStream.Dispose();
                }

                data.Clusters = new VgClusters(clusterCount);
                int3 meshMin = int.MaxValue;
                int3 meshMax = int.MinValue;
                float step = data.PositionStep;
                for (int index = 0; index < clusterCount; index++)
                {
                    Cluster cluster = dag.Clusters[index];
                    ClusterLayout clusterLayout = layout[index];
                    float3 boxMin, boxMax;
                    if (cluster.IsBrick)
                    {
                        // The grid minimum is the smallest brick corner: the brick corners (WriteBricks) and the
                        // decoders count from it. The box is the box of the occupied voxels (on the grid: voxel edges
                        // are grid multiples).
                        gridMin[index] = (int3)math.round((float3)cluster.VoxelOrigin / step);
                        gridMax[index] = (int3)math.round((float3)cluster.Box.max / step);
                        boxMin = math.round((float3)cluster.Box.min / step) * step;
                        boxMax = (float3)gridMax[index] * step;
                    }
                    else
                    {
                        boxMin = (float3)gridMin[index] * step;
                        boxMax = (float3)gridMax[index] * step;
                    }
                    meshMin = math.min(meshMin, gridMin[index]);
                    meshMax = math.max(meshMax, gridMax[index]);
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
                        Level = (uint)cluster.Level | (uint)cluster.AssemblyCard << VgCluster.CardShift,
                        MaterialMask = materialMask[index],
                        Group = cluster.Group
                    };
                    if (cluster.IsBrick)
                    {
                        ref VgCluster brick = ref data.Clusters[index];
                        brick.GridMin = ToVector3Int((int3)math.round((float3)cluster.VoxelOrigin / step));
                        brick.Packing = VgCluster.PackBrickBits(cluster.BrickCount, clusterLayout.AttributeBits);
                        brick.PositionStart = (uint)VoxelSteps(cluster.VoxelEdge, step);
                    }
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
                var sorted = new VgClusters(clusterCount);
                var sortedRanges = new uint[ranges.Length];
                for (int index = 0; index < clusterCount; index++)
                {
                    sorted[index] = data.Clusters[order[index]];
                    Array.Copy(ranges, order[index] * data.RangeStride, sortedRanges,
                        index * data.RangeStride, data.RangeStride);
                }
                data.Clusters.Dispose();
                data.Clusters = sorted;
                data.AttributeRanges = sortedRanges;
                VgClusterEdges.Fill(data);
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

        // The brick headers and voxel words of each voxel cluster (VgMeshData): for each brick its corner from the cluster
        // corner in voxels, the rank of its first voxel and its mask; then for each voxel the area density code in bits 0
        // to 7, the material slot in bits 8 to 12, the shape bits of VoxelShapes in bits 13 to 28.
        private static void WriteBricks(ClusterDag dag, uint[] voxelShapes, NativeArray<ClusterLayout> layout,
            NativeArray<uint> stream)
        {
            for (int cluster = 0; cluster < dag.Clusters.Length; cluster++)
            {
                Cluster voxels = dag.Clusters[cluster];
                if (!voxels.IsBrick) continue;

                int start = layout[cluster].TriangleStart;
                int voxelWords = start + voxels.BrickCount * VgMeshData.BrickHeaderWords;
                float size = voxels.VoxelEdge;
                for (int slot = 0; slot < voxels.BrickCount; slot++)
                {
                    ClusterBrick brick = dag.Bricks[voxels.BrickStart + slot];
                    Vector3 offset = (brick.Origin - voxels.VoxelOrigin) / size;
                    var corner = Vector3Int.RoundToInt(offset);
                    if ((offset - corner).sqrMagnitude > 1e-6f || corner.x < 0 || corner.y < 0 || corner.z < 0 ||
                        Math.Max(corner.x, Math.Max(corner.y, corner.z)) > VgMeshData.MaximumBrickOffset)
                    {
                        throw new InvalidOperationException($"Brick {slot} of voxel cluster {cluster} is not on the " +
                            $"voxel grid of its cluster within {VgMeshData.MaximumBrickOffset} voxels ({offset}).");
                    }
                    int header = start + slot * VgMeshData.BrickHeaderWords;
                    stream[header] = (uint)(corner.x | corner.y << 10 | corner.z << 20);
                    int rank = brick.VoxelStart - voxels.VoxelStart;
                    stream[header + 1] = (uint)rank;
                    for (int voxel = 0; voxel < brick.VoxelCount; voxel++)
                    {
                        int source = brick.VoxelStart + voxel;
                        BrickVoxel value = dag.Voxels[source];
                        stream[header + 2 + value.Index / 32] |= 1u << (value.Index % 32);
                        uint density = VgMeshData.EncodeVoxelDensity(value.Density);
                        stream[voxelWords + rank + voxel] = density | (uint)value.Material << 8 | voxelShapes[source];
                    }
                }
            }
        }

        // The voxel edge in whole grid steps (edges are multiples of the grid step: VoxelEdge rounds them up).
        private static int VoxelSteps(float edge, float step)
        {
            int steps = (int)math.round(edge / step);
            if (steps < 1 || steps > VgMeshData.MaximumVoxelSteps || math.abs(steps * step - edge) > 1e-3f * edge)
            {
                throw new InvalidOperationException($"A voxel edge of {edge} is not 1 to {VgMeshData.MaximumVoxelSteps} " +
                    $"grid steps of {step}.");
            }
            return steps;
        }

        private static Vector3Int ToVector3Int(int3 value)
        {
            return new Vector3Int(value.x, value.y, value.z);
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
        private static Vector4 EnclosingSphere(VgClusters clusters)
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
            // The corners of each cluster in Indices: three for each triangle, or one for each voxel of a brick.
            public NativeArray<int> CornerCount;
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

            // A brick gets a run of its voxel vertices (from voxelVertexStart, AddVoxelVertices) after the hierarchy
            // indices, so its voxels encode as its vertices, in voxel order.
            public EncodeInput(VgMeshSource source, ClusterDag dag, VgMeshData data, int voxelVertexStart)
            {
                int voxelCount = dag.Voxels?.Length ?? 0;
                Indices = new NativeArray<int>(dag.Indices.Length + voxelCount, Allocator.Persistent);
                NativeArray<int>.Copy(dag.Indices, Indices, dag.Indices.Length);
                Materials = dag.TriangleMaterials != null ?
                    new NativeArray<int>(dag.TriangleMaterials, Allocator.Persistent) :
                    new NativeArray<int>(dag.Indices.Length / 3, Allocator.Persistent);
                IndexStart = new NativeArray<int>(dag.Clusters.Length, Allocator.Persistent);
                TriangleCount = new NativeArray<int>(dag.Clusters.Length, Allocator.Persistent);
                CornerCount = new NativeArray<int>(dag.Clusters.Length, Allocator.Persistent);
                int cursor = dag.Indices.Length;
                for (int cluster = 0; cluster < dag.Clusters.Length; cluster++)
                {
                    Cluster value = dag.Clusters[cluster];
                    if (value.IsBrick)
                    {
                        IndexStart[cluster] = cursor;
                        CornerCount[cluster] = value.VoxelCount;
                        for (int voxel = 0; voxel < value.VoxelCount; voxel++)
                        {
                            Indices[cursor++] = voxelVertexStart + value.VoxelStart + voxel;
                        }
                        continue;
                    }
                    IndexStart[cluster] = value.IndexStart;
                    TriangleCount[cluster] = value.TriangleCount;
                    CornerCount[cluster] = value.TriangleCount * 3;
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
                CornerCount.Dispose();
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
            [ReadOnly] public NativeArray<int> CornerCount;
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
                int corners = CornerCount[cluster];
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
                for (int triangle = 0; triangle < input.TriangleCount[cluster]; triangle++)
                {
                    mask |= 1u << input.Materials[start / 3 + triangle];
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
