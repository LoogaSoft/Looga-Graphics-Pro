using System;
using Unity.Burst;
using Unity.Collections;
using Unity.Collections.LowLevel.Unsafe;
using Unity.Jobs;
using Unity.Mathematics;

namespace LoogaSoft.VirtualGeometry
{
    /// <summary>
    /// Position classes of the source vertices. Vertices at the same position (split for normals or other attributes)
    /// share one class. Topology, borders and simplification work on classes, so attribute seams do not open.
    /// </summary>
    internal struct ClusterWeld : IDisposable
    {
        /// <summary>The class of each source vertex.</summary>
        public NativeArray<int> ClassOf;

        /// <summary>The position of each class (the position of its first vertex).</summary>
        public NativeList<float3> Positions;

        /// <summary>The first entry of each class in <see cref="Members"/>. One more entry than classes.</summary>
        public NativeList<int> MemberStart;

        /// <summary>
        /// The source vertices of each class, in vertex order. Only the classes of the source vertices have members
        /// (not the classes that a <see cref="ClusterPreserveArea"/> build adds).
        /// </summary>
        public NativeArray<int> Members;

        /// <summary>Makes the classes of the given positions.</summary>
        public static ClusterWeld Create(NativeArray<float3> positions)
        {
            return Create(positions, positions.Length);
        }

        /// <summary>
        /// Makes the classes of the positions. <see cref="ClassOf"/> has <paramref name="vertexCapacity"/> entries: the
        /// entries after the positions are room for new vertices, with class -1.
        /// </summary>
        public static ClusterWeld Create(NativeArray<float3> positions, int vertexCapacity)
        {
            int sourceVertices = positions.Length;
            var weld = new ClusterWeld
            {
                ClassOf = new NativeArray<int>(vertexCapacity, Allocator.Persistent),
                Positions = new NativeList<float3>(sourceVertices, Allocator.Persistent),
                MemberStart = new NativeList<int>(sourceVertices + 1, Allocator.Persistent),
                Members = new NativeArray<int>(sourceVertices, Allocator.Persistent)
            };
            for (int vertex = sourceVertices; vertex < vertexCapacity; vertex++)
            {
                weld.ClassOf[vertex] = -1;
            }
            new WeldJob
            {
                Source = positions,
                ClassOf = weld.ClassOf,
                Positions = weld.Positions,
                MemberStart = weld.MemberStart,
                Members = weld.Members
            }.Run();
            return weld;
        }

        /// <summary>A key of the undirected edge between two classes.</summary>
        public static long EdgeKey(int a, int b)
        {
            return a < b ? (long)a << 32 | (uint)b : (long)b << 32 | (uint)a;
        }

        public void Dispose()
        {
            if (ClassOf.IsCreated)
            {
                ClassOf.Dispose();
            }
            if (Positions.IsCreated)
            {
                Positions.Dispose();
            }
            if (MemberStart.IsCreated)
            {
                MemberStart.Dispose();
            }
            if (Members.IsCreated)
            {
                Members.Dispose();
            }
        }

        #region Weld Job
        [BurstCompile(CompileSynchronously = true)]
        private struct WeldJob : IJob
        {
            [ReadOnly] public NativeArray<float3> Source;
            public NativeArray<int> ClassOf;
            public NativeList<float3> Positions;
            public NativeList<int> MemberStart;
            public NativeArray<int> Members;

            public void Execute()
            {
                var classes = new UnsafeHashMap<PositionKey, int>(Source.Length, Allocator.Persistent);
                var counts = new UnsafeList<int>(Source.Length, Allocator.Persistent);
                for (int vertex = 0; vertex < Source.Length; vertex++)
                {
                    var key = new PositionKey(Source[vertex]);
                    if (!classes.TryGetValue(key, out int positionClass))
                    {
                        positionClass = Positions.Length;
                        classes.Add(key, positionClass);
                        Positions.Add(Source[vertex]);
                        counts.Add(0);
                    }
                    ClassOf[vertex] = positionClass;
                    counts[positionClass]++;
                }

                MemberStart.ResizeUninitialized(counts.Length + 1);
                int start = 0;
                for (int positionClass = 0; positionClass < counts.Length; positionClass++)
                {
                    MemberStart[positionClass] = start;
                    start += counts[positionClass];
                    counts[positionClass] = MemberStart[positionClass];
                }
                MemberStart[counts.Length] = start;
                for (int vertex = 0; vertex < Source.Length; vertex++)
                {
                    int positionClass = ClassOf[vertex];
                    Members[counts[positionClass]] = vertex;
                    counts[positionClass]++;
                }
                classes.Dispose();
                counts.Dispose();
            }
        }

        // The exact position bits. Positive and negative zero are one position.
        private readonly struct PositionKey : IEquatable<PositionKey>
        {
            private readonly uint3 _bits;

            public PositionKey(float3 position)
            {
                _bits = math.select(math.asuint(position), 0u, position == 0f);
            }

            public bool Equals(PositionKey other)
            {
                return math.all(_bits == other._bits);
            }

            public override int GetHashCode()
            {
                return (int)math.hash(_bits);
            }
        }
        #endregion
    }

    /// <summary>
    /// A read-only view of a <see cref="ClusterWeld"/> for Burst jobs. A job keeps the arrays as read-only fields and
    /// makes the view in its Execute method.
    /// </summary>
    internal readonly struct ClusterWeldView
    {
        public readonly NativeArray<int> ClassOf;
        public readonly NativeArray<float3> Positions;
        public readonly NativeArray<int> MemberStart;
        public readonly NativeArray<int> Members;

        public ClusterWeldView(NativeArray<int> classOf, NativeArray<float3> positions, NativeArray<int> memberStart,
            NativeArray<int> members)
        {
            ClassOf = classOf;
            Positions = positions;
            MemberStart = memberStart;
            Members = members;
        }

        public float3 Position(int vertex)
        {
            return Positions[ClassOf[vertex]];
        }

        public float3 Centroid(in UnsafeList<int> indices, int triangle)
        {
            return (Position(indices[triangle * 3]) + Position(indices[triangle * 3 + 1]) +
                Position(indices[triangle * 3 + 2])) / 3f;
        }
    }
}
