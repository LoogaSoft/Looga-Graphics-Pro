using System.Collections.Generic;
using UnityEngine;

namespace LoogaSoft.Lighting.Editor
{
    /// <summary>
    /// Bakes a wind skeleton from a tree mesh, for the wind skeleton option of the Looga foliage shaders.
    /// </summary>
    /// <remarks>
    /// The skeleton is a hierarchy of elements: the trunk (level 0), branches and leaf cards. Each element has a pivot,
    /// a unit axis, a length, a parent and a level from 0 to 3 (VegetationDeformation.hlsl).
    /// The bark island with the lowest vertex is a trunk. Other tall bark islands that stand on the ground are also
    /// trunks, so a mesh can hold more than one tree. Inside each bark island, a geodesic distance from its base
    /// is cut into bands; where a band splits into separate pieces, a branch starts. Other bark islands hang on the
    /// nearest bark that already has elements. Each leaf island (card) is an element on its nearest bark element.
    /// A submesh can hold both (SubmeshKind.Mixed): then the shape of each island decides. In a plant without bark,
    /// each leaf island is a root element that turns at its vertex nearest to the base of the plant.
    /// </remarks>
    public static class LoogaWindSkeletonBaker
    {
        /// <summary>The part of the tree that a submesh holds.</summary>
        public enum SubmeshKind
        {
            /// <summary>Not part of the skeleton, for example a plant or a rock in the same mesh.</summary>
            Ignore,
            Bark,
            Leaf,
            /// <summary>
            /// Bark and leaves in one submesh (one material for a whole plant). Each island is a leaf when it is an open
            /// sheet that faces mostly one way (a card or a leaf blade), else bark (a stem tube or a closed body).
            /// </summary>
            Mixed
        }

        /// <summary>The UV channel that holds the element of each vertex.</summary>
        public const int ElementChannel = 1;
        /// <summary>The deepest level. Elements below it join their parent.</summary>
        public const int MaxLevel = 3;
        // A bark island is a trunk if its lowest vertex is at most this many meters above the ground (the object
        // origin, or the lowest bark vertex if that is higher) and it is at least this share of the tallest trunk.
        private const float TrunkGroundTolerance = 0.5f;
        private const float TrunkMinHeightShare = 0.25f;

        // Positions closer than this are one vertex for the islands and the distances.
        private const float WeldDistance = 0.0001f;
        // Distance band width as a share of the island size, and its limits in meters.
        private const float BandShare = 0.025f;
        private const float MinBand = 0.03f;
        private const float MaxBand = 0.4f;
        // A branch shorter than this share of the trunk length, or with fewer vertices, joins its parent element.
        private const float MinBranchShare = 0.06f;
        private const int MinBranchVertices = 12;
        // A mixed island is a leaf when the length of its area weighted normal sum is at least this share of its area.
        // A flat or bent leaf faces one way (0.5 to 1). The normals of a tube or a closed body cancel (near 0).
        private const float LeafFacing = 0.3f;
        // joinFloatingLeaves: a leaf island joins a lower island when its pivot is this near to it (the larger of the
        // minimum in meters and the share of the plant height). The vertex rows of a flat stem can be far apart.
        private const float JoinDistanceMinimum = 0.05f;
        private const float JoinDistanceShare = 0.1f;

        /// <summary>One skeleton element in object space.</summary>
        public struct Element
        {
            public Vector3 Pivot;
            public Vector3 Axis;
            public float Length;
            public int Parent;
            public int Level;
            public bool IsLeaf;
        }

        /// <summary>The result of a bake: the elements and the element of each vertex.</summary>
        public sealed class Skeleton
        {
            public readonly List<Element> Elements = new List<Element>();
            public int[] VertexElements;
        }

        /// <summary>Bakes the skeleton of one mesh.</summary>
        /// <param name="mesh">A readable mesh, usually the first LOD.</param>
        /// <param name="isLeafSubmesh">For each submesh: true for leaves, false for bark.</param>
        public static Skeleton Bake(Mesh mesh, IReadOnlyList<bool> isLeafSubmesh)
        {
            return Bake(mesh, ToKinds(mesh, isLeafSubmesh));
        }

        /// <summary>Bakes the skeleton of one mesh. Vertices of ignored submeshes get element 0.</summary>
        /// <param name="mesh">A readable mesh, usually the first LOD.</param>
        /// <param name="submeshKinds">For each submesh: bark, leaf, mixed or ignore. Missing entries are ignored.</param>
        /// <param name="minLeafLength">A leaf island shorter than this (meters, from its pivot) rides its bark element
        /// instead of an element of its own, as Pivot Painter data of a bush with small leaves. Fewer elements cost less
        /// in the virtual geometry bone palette. 0 gives every leaf an element.</param>
        /// <param name="maxLevel">The deepest level, 0 to <see cref="MaxLevel"/>. Deeper parts join their parent. The
        /// wind angle of a level is meant for parts of one size: Pivot Painter data of a bush can have two levels
        /// only, and its deeper angles are for small twigs.</param>
        /// <param name="joinFloatingLeaves">A plant without bark: a leaf island whose pivot is above the plant base joins
        /// the lower island that it touches (a petal on its flat stem), as a child element or by minLeafLength. Off: each
        /// island is a root element (fronds of a fern).</param>
        public static Skeleton Bake(Mesh mesh, IReadOnlyList<SubmeshKind> submeshKinds, float minLeafLength = 0,
            int maxLevel = MaxLevel, bool joinFloatingLeaves = false)
        {
            maxLevel = Mathf.Clamp(maxLevel, 0, MaxLevel);
            Vector3[] positions = mesh.vertices;
            int count = positions.Length;
            SubmeshKind[] kinds = VertexKinds(mesh, submeshKinds, positions);
            var isLeaf = new bool[count];
            for (int i = 0; i < count; i++)
            {
                isLeaf[i] = kinds[i] == SubmeshKind.Leaf;
            }
            // Bark and leaves weld apart, so a card that touches a branch stays its own island.
            int[] weld = Weld(positions, isLeaf);
            var used = new bool[count];
            var islandParent = new int[count];
            for (int i = 0; i < count; i++) islandParent[i] = i;
            var neighbors = new List<int>[count];
            for (int submesh = 0; submesh < mesh.subMeshCount; submesh++)
            {
                if (KindOf(submeshKinds, submesh) == SubmeshKind.Ignore) continue;
                int[] triangles = mesh.GetTriangles(submesh);
                for (int t = 0; t < triangles.Length; t += 3)
                {
                    for (int k = 0; k < 3; k++)
                    {
                        int a = weld[triangles[t + k]], b = weld[triangles[t + (k + 1) % 3]];
                        used[a] = true;
                        Union(islandParent, a, b);
                        (neighbors[a] ??= new List<int>()).Add(b);
                        (neighbors[b] ??= new List<int>()).Add(a);
                    }
                }
            }

            // Islands of welded vertices, split by kind.
            var islands = new Dictionary<int, List<int>>();
            for (int i = 0; i < count; i++)
            {
                if (!used[i] || weld[i] != i) continue;
                int root = Find(islandParent, i);
                if (!islands.TryGetValue(root, out List<int> members)) islands[root] = members = new List<int>();
                members.Add(i);
            }
            var bark = new List<List<int>>();
            var leaves = new List<List<int>>();
            foreach (List<int> members in islands.Values) (isLeaf[members[0]] ? leaves : bark).Add(members);

            var skeleton = new Skeleton();
            var weldElement = new int[count];
            for (int i = 0; i < count; i++) weldElement[i] = -1;
            if (bark.Count == 0)
            {
                // A plant without bark (a fern or a tuft): each leaf island is a root element that turns at its vertex
                // nearest to the base of the plant, as a frond turns at its stalk (Pivot Painter level 0). Without
                // leaves, one root element at the base, axis up.
                Bounds bounds = UsedBounds(positions, used);
                var basePoint = new Vector3(bounds.center.x, bounds.min.y, bounds.center.z);
                if (joinFloatingLeaves)
                {
                    AddJoinedLeaves(positions, leaves, basePoint, bounds.size.y, minLeafLength, maxLevel, skeleton,
                        weldElement);
                }
                else
                {
                    foreach (List<int> island in leaves)
                    {
                        AddLeaf(positions, island, NearestVertex(positions, island, basePoint), -1, 0, maxLevel,
                            skeleton, weldElement);
                    }
                }
                if (skeleton.Elements.Count == 0)
                {
                    skeleton.Elements.Add(new Element
                    {
                        Pivot = basePoint, Axis = Vector3.up, Length = Mathf.Max(bounds.size.y, 0.01f), Parent = 0, Level = 0
                    });
                }
                for (int i = 0; i < count; i++) weldElement[i] = Mathf.Max(weldElement[i], 0);
            }
            else
            {
                BuildBark(positions, neighbors, bark, maxLevel, skeleton, weldElement);
                AttachLeaves(positions, leaves, bark, minLeafLength, maxLevel, skeleton, weldElement);
            }

            skeleton.VertexElements = new int[count];
            for (int i = 0; i < count; i++) skeleton.VertexElements[i] = Mathf.Max(weldElement[weld[i]], 0);
            return skeleton;
        }

        /// <summary>
        /// Makes the skeleton of a plant that hangs from its origin, for example a vine: a chain of links from the origin
        /// down to the lowest vertex. The first link turns at the origin, so the plant stays attached. Each vertex takes
        /// the link at its height. <see cref="Bake(Mesh, IReadOnlyList{bool})"/> makes plants that stand on the ground.
        /// </summary>
        /// <param name="mesh">A readable mesh whose origin is the attachment point.</param>
        /// <param name="links">The number of links, 1 to <see cref="MaxLevel"/> + 1. Each link is one level.</param>
        public static Skeleton BakeHanging(Mesh mesh, int links)
        {
            links = Mathf.Clamp(links, 1, MaxLevel + 1);
            Vector3[] positions = mesh.vertices;
            float lowest = 0f;
            foreach (Vector3 position in positions)
            {
                lowest = Mathf.Min(lowest, position.y);
            }
            float length = Mathf.Max(-lowest / links, 0.01f);
            var skeleton = new Skeleton { VertexElements = new int[positions.Length] };
            for (int link = 0; link < links; link++)
            {
                skeleton.Elements.Add(new Element
                {
                    Pivot = Vector3.down * (length * link), Axis = Vector3.down, Length = length,
                    Parent = Mathf.Max(link - 1, 0), Level = link
                });
            }
            for (int i = 0; i < positions.Length; i++)
            {
                skeleton.VertexElements[i] = Mathf.Clamp(Mathf.FloorToInt(-positions[i].y / length), 0, links - 1);
            }
            return skeleton;
        }

        /// <summary>
        /// Gives each vertex of another mesh (a lower LOD or a part that shares the materials) the element of the
        /// nearest source vertex of the same kind.
        /// </summary>
        public static int[] Transfer(Skeleton skeleton, Mesh source, IReadOnlyList<bool> sourceLeaf, Mesh target,
            IReadOnlyList<bool> targetLeaf)
        {
            return Transfer(skeleton, source, ToKinds(source, sourceLeaf), target, ToKinds(target, targetLeaf));
        }

        /// <summary>
        /// Gives each vertex of another mesh the element of the nearest source vertex of the same kind. Ignored source
        /// vertices are not used. Ignored target vertices get element 0.
        /// </summary>
        public static int[] Transfer(Skeleton skeleton, Mesh source, IReadOnlyList<SubmeshKind> sourceKinds, Mesh target,
            IReadOnlyList<SubmeshKind> targetKinds)
        {
            Vector3[] sourcePositions = source.vertices;
            SubmeshKind[] sourceKind = VertexKinds(source, sourceKinds, sourcePositions);
            var grids = new[]
            {
                new PointGrid(sourcePositions, Select(sourceKind, SubmeshKind.Bark)),
                new PointGrid(sourcePositions, Select(sourceKind, SubmeshKind.Leaf))
            };
            Vector3[] targetPositions = target.vertices;
            SubmeshKind[] targetKind = VertexKinds(target, targetKinds, targetPositions);
            var result = new int[targetPositions.Length];
            for (int i = 0; i < targetPositions.Length; i++)
            {
                if (targetKind[i] == SubmeshKind.Ignore) continue;
                bool leaf = targetKind[i] == SubmeshKind.Leaf;
                PointGrid grid = grids[leaf ? 1 : 0];
                if (grid.IsEmpty) grid = grids[leaf ? 0 : 1];
                int nearest = grid.Nearest(targetPositions[i]);
                result[i] = nearest >= 0 ? skeleton.VertexElements[nearest] : 0;
            }
            return result;
        }

        /// <summary>Writes the element texel centers into UV channel 1. The grid is one row of all elements.</summary>
        public static void WriteElementUVs(Mesh mesh, int[] vertexElements, int elementCount)
        {
            var uvs = new List<Vector2>(vertexElements.Length);
            foreach (int element in vertexElements) uvs.Add(new Vector2((element + 0.5f) / elementCount, 0.5f));
            mesh.SetUVs(ElementChannel, uvs);
        }

        /// <summary>The skeleton texture: one column per element. Row 0 pivot and parent, row 1 axis and length,
        /// row 2 level and phase. Bark roots have phase 0, so trunks of one mesh sway together. Leaf roots (the fronds of
        /// a plant without bark) sway on their own.</summary>
        public static Texture2D CreateTexture(IReadOnlyList<Element> elements, string name)
        {
            int count = elements.Count;
            var pixels = new Color[count * 3];
            for (int i = 0; i < count; i++)
            {
                Element element = elements[i];
                float phase = element.Parent == i && !element.IsLeaf ? 0 : Mathf.Repeat(i * 0.618034f, 1);
                pixels[i] = new Color(element.Pivot.x, element.Pivot.y, element.Pivot.z, element.Parent);
                pixels[count + i] = new Color(element.Axis.x, element.Axis.y, element.Axis.z, element.Length);
                pixels[2 * count + i] = new Color(element.Level, phase, 0, 0);
            }
            var texture = new Texture2D(count, 3, TextureFormat.RGBAFloat, false, true)
            {
                name = name,
                filterMode = FilterMode.Point,
                wrapMode = TextureWrapMode.Clamp
            };
            texture.SetPixels(pixels);
            texture.Apply(false, false);
            return texture;
        }

        /// <summary>The largest distance of an element tip from the object origin, for the reach of the bounds.</summary>
        public static float TipDistance(IReadOnlyList<Element> elements)
        {
            float distance = 0;
            foreach (Element element in elements)
                distance = Mathf.Max(distance, (element.Pivot + element.Axis * element.Length).magnitude);
            return distance;
        }

        #region Bark
        private static void BuildBark(Vector3[] positions, List<int>[] neighbors, List<List<int>> bark, int maxLevel,
            Skeleton skeleton, int[] weldElement)
        {
            // Height range of each island. The island with the lowest vertex is the first trunk.
            var islandLow = new float[bark.Count];
            var islandHigh = new float[bark.Count];
            int first = 0;
            for (int island = 0; island < bark.Count; island++)
            {
                islandLow[island] = float.MaxValue;
                islandHigh[island] = float.MinValue;
                foreach (int v in bark[island])
                {
                    islandLow[island] = Mathf.Min(islandLow[island], positions[v].y);
                    islandHigh[island] = Mathf.Max(islandHigh[island], positions[v].y);
                }
                if (islandLow[island] < islandLow[first]) first = island;
            }

            // Other trunks: tall islands that stand on the ground, for meshes with more than one tree or stem.
            float ground = Mathf.Max(islandLow[first], 0) + TrunkGroundTolerance;
            float tallest = 0;
            for (int island = 0; island < bark.Count; island++)
            {
                if (islandLow[island] <= ground)
                {
                    tallest = Mathf.Max(tallest, islandHigh[island] - islandLow[island]);
                }
            }
            var trunks = new List<int> { first };
            for (int island = 0; island < bark.Count; island++)
            {
                if (island != first && islandLow[island] <= ground &&
                    islandHigh[island] - islandLow[island] >= TrunkMinHeightShare * tallest)
                {
                    trunks.Add(island);
                }
            }
            float minBranch = Mathf.Max(MinBranchShare * tallest, 0.05f);

            // Each trunk starts at its vertices near its lowest point.
            var placed = new bool[bark.Count];
            var placedVertices = new List<int>();
            foreach (int trunk in trunks)
            {
                float height = islandHigh[trunk] - islandLow[trunk];
                var trunkBase = new List<int>();
                foreach (int v in bark[trunk])
                {
                    if (positions[v].y < islandLow[trunk] + Mathf.Max(0.02f * height, 0.02f))
                    {
                        trunkBase.Add(v);
                    }
                }
                Segment(positions, neighbors, bark[trunk], trunkBase, -1, minBranch, maxLevel, skeleton, weldElement);
                placed[trunk] = true;
                placedVertices.AddRange(bark[trunk]);
            }

            // Other islands, nearest first (Prim's order), each on the element of the nearest placed bark vertex.
            for (int round = trunks.Count; round < bark.Count; round++)
            {
                var grid = new PointGrid(positions, placedVertices);
                int best = -1, bestVertex = -1, bestPlaced = -1;
                float bestDistance = float.MaxValue;
                for (int island = 0; island < bark.Count; island++)
                {
                    if (placed[island]) continue;
                    foreach (int v in bark[island])
                    {
                        int nearest = grid.Nearest(positions[v]);
                        float distance = (positions[nearest] - positions[v]).sqrMagnitude;
                        if (distance < bestDistance) { bestDistance = distance; best = island; bestVertex = v; bestPlaced = nearest; }
                    }
                }
                placed[best] = true;
                Segment(positions, neighbors, bark[best], new List<int> { bestVertex }, weldElement[bestPlaced], minBranch,
                    maxLevel, skeleton, weldElement);
                placedVertices.AddRange(bark[best]);
            }
        }

        // Splits one bark island into elements with a level-set skeleton of the geodesic distance from its base.
        private static void Segment(Vector3[] positions, List<int>[] neighbors, List<int> island, List<int> start,
            int parentElement, float minBranch, int maxLevel, Skeleton skeleton, int[] weldElement)
        {
            var distance = new Dictionary<int, float>(island.Count);
            Geodesic(positions, neighbors, start, distance);
            float far = 0;
            foreach (float d in distance.Values) far = Mathf.Max(far, d);
            float band = Mathf.Clamp(far * BandShare, MinBand, MaxBand);

            // Components of each band, linked to the component of the band below that they touch.
            var bandOf = new Dictionary<int, int>(island.Count);
            foreach (int v in island) bandOf[v] = distance.TryGetValue(v, out float d) ? Mathf.FloorToInt(d / band) : 0;
            var component = new Dictionary<int, int>(island.Count);
            var components = new List<List<int>>();
            var order = new List<int>(island);
            order.Sort((a, b) => bandOf[a].CompareTo(bandOf[b]));
            foreach (int v in order)
            {
                if (component.ContainsKey(v)) continue;
                var members = new List<int>();
                var stack = new Stack<int>();
                stack.Push(v);
                component[v] = components.Count;
                while (stack.Count > 0)
                {
                    int current = stack.Pop();
                    members.Add(current);
                    if (neighbors[current] == null) continue;
                    foreach (int next in neighbors[current])
                    {
                        if (component.ContainsKey(next) || !bandOf.TryGetValue(next, out int nextBand) || nextBand != bandOf[v]) continue;
                        component[next] = components.Count;
                        stack.Push(next);
                    }
                }
                components.Add(members);
            }

            // Parent component: in the highest lower band that the component touches, the one that the most edges
            // reach. An edge longer than a band can skip bands, so the parent band is not always the band below.
            int componentCount = components.Count;
            var parent = new int[componentCount];
            var children = new List<int>[componentCount];
            for (int c = 0; c < componentCount; c++)
            {
                parent[c] = -1;
                int myBand = bandOf[components[c][0]];
                int parentBand = -1;
                var votes = new Dictionary<int, int>();
                foreach (int v in components[c])
                {
                    if (neighbors[v] == null) continue;
                    foreach (int next in neighbors[v])
                    {
                        if (!component.TryGetValue(next, out int other)) continue;
                        int nextBand = bandOf[next];
                        if (nextBand >= myBand || nextBand < parentBand) continue;
                        if (nextBand > parentBand)
                        {
                            parentBand = nextBand;
                            votes.Clear();
                        }
                        votes.TryGetValue(other, out int n);
                        votes[other] = n + 1;
                    }
                }
                int bestVotes = 0;
                foreach (KeyValuePair<int, int> vote in votes)
                    if (vote.Value > bestVotes) { bestVotes = vote.Value; parent[c] = vote.Key; }
                if (parent[c] >= 0) (children[parent[c]] ??= new List<int>()).Add(c);
            }

            // Subtree sizes decide which child continues the branch: the one with the most vertices above it.
            var size = new int[componentCount];
            for (int c = componentCount - 1; c >= 0; c--)
            {
                size[c] += components[c].Count;
                if (parent[c] >= 0) size[parent[c]] += size[c];
            }

            // Walk the component tree. A chain is one element; the largest child continues it, others start chains.
            var chainOf = new int[componentCount];
            var chains = new List<List<int>>();
            var chainParent = new List<int>();
            for (int c = 0; c < componentCount; c++)
            {
                if (parent[c] >= 0) continue;
                chainOf[c] = chains.Count;
                chains.Add(new List<int> { c });
                chainParent.Add(-1);
                var queue = new Queue<int>();
                queue.Enqueue(c);
                while (queue.Count > 0)
                {
                    int current = queue.Dequeue();
                    if (children[current] == null) continue;
                    int main = -1;
                    foreach (int child in children[current])
                        if (main < 0 || size[child] > size[main]) main = child;
                    foreach (int child in children[current])
                    {
                        if (child == main)
                        {
                            chainOf[child] = chainOf[current];
                            chains[chainOf[current]].Add(child);
                        }
                        else
                        {
                            chainOf[child] = chains.Count;
                            chains.Add(new List<int> { child });
                            chainParent.Add(chainOf[current]);
                        }
                        queue.Enqueue(child);
                    }
                }
            }

            // Short or small chains join their parent chain.
            var chainElement = new int[chains.Count];
            for (int chain = 0; chain < chains.Count; chain++)
            {
                List<int> parts = chains[chain];
                Vector3 pivot = Center(positions, components[parts[0]]);
                Vector3 tip = Center(positions, components[parts[parts.Count - 1]]);
                int vertices = 0;
                foreach (int part in parts) vertices += components[part].Count;
                int owner = chainParent[chain] >= 0 ? chainElement[chainParent[chain]] : parentElement;
                bool keep = owner < 0 || ((tip - pivot).magnitude >= minBranch && vertices >= MinBranchVertices &&
                                          skeleton.Elements[owner].Level < maxLevel);
                if (!keep)
                {
                    chainElement[chain] = owner;
                    continue;
                }
                Vector3 axis = tip - pivot;
                // A root element points straight up from its base over the height of its chain, so the trunk bends
                // over its height even where the chain continues into a leaning branch.
                if (owner < 0) axis = Vector3.up * Mathf.Max(axis.y, 0.01f);
                chainElement[chain] = skeleton.Elements.Count;
                skeleton.Elements.Add(new Element
                {
                    Pivot = pivot,
                    Axis = axis.sqrMagnitude > 1e-8f ? axis.normalized : Vector3.up,
                    Length = Mathf.Max(axis.magnitude, 0.01f),
                    Parent = owner < 0 ? skeleton.Elements.Count : owner,
                    Level = owner < 0 ? 0 : skeleton.Elements[owner].Level + 1
                });
            }
            for (int c = 0; c < componentCount; c++)
                foreach (int v in components[c]) weldElement[v] = chainElement[chainOf[c]];
        }

        // Dijkstra over the welded edges from the start vertices.
        private static void Geodesic(Vector3[] positions, List<int>[] neighbors, List<int> start, Dictionary<int, float> distance)
        {
            var queue = new SortedSet<(float, int)>();
            foreach (int v in start)
            {
                distance[v] = 0;
                queue.Add((0, v));
            }
            while (queue.Count > 0)
            {
                (float d, int v) = queue.Min;
                queue.Remove(queue.Min);
                if (d > distance[v] || neighbors[v] == null) continue;
                foreach (int next in neighbors[v])
                {
                    float nd = d + (positions[next] - positions[v]).magnitude;
                    if (distance.TryGetValue(next, out float old) && old <= nd) continue;
                    if (distance.ContainsKey(next)) queue.Remove((old, next));
                    distance[next] = nd;
                    queue.Add((nd, next));
                }
            }
        }
        #endregion

        #region Leaves
        // Each leaf island is an element on the bark element nearest to it. Its pivot is its vertex nearest to that bark.
        private static void AttachLeaves(Vector3[] positions, List<List<int>> leaves, List<List<int>> bark,
            float minLeafLength, int maxLevel, Skeleton skeleton, int[] weldElement)
        {
            var barkVertices = new List<int>();
            foreach (List<int> island in bark) barkVertices.AddRange(island);
            var grid = new PointGrid(positions, barkVertices);
            foreach (List<int> island in leaves)
            {
                int pivotVertex = -1, barkVertex = -1;
                float best = float.MaxValue;
                foreach (int v in island)
                {
                    int nearest = grid.Nearest(positions[v]);
                    float distance = (positions[nearest] - positions[v]).sqrMagnitude;
                    if (distance < best) { best = distance; pivotVertex = v; barkVertex = nearest; }
                }
                AddLeaf(positions, island, pivotVertex, weldElement[barkVertex], minLeafLength, maxLevel, skeleton,
                    weldElement);
            }
        }

        // Plants without bark, joinFloatingLeaves: the islands in the order of their pivot height above the base. An island
        // whose pivot is near the base height is a root. Another island joins an island before it with a vertex near its
        // pivot: the lowest level wins (a petal hangs on its stem, not on the next petal), then the nearest vertex. Else
        // it is a root.
        private static void AddJoinedLeaves(Vector3[] positions, List<List<int>> leaves, Vector3 basePoint, float height,
            float minLeafLength, int maxLevel, Skeleton skeleton, int[] weldElement)
        {
            float joinDistance = Mathf.Max(JoinDistanceMinimum, height * JoinDistanceShare);
            var pivots = new int[leaves.Count];
            var order = new int[leaves.Count];
            for (int i = 0; i < leaves.Count; i++)
            {
                pivots[i] = NearestVertex(positions, leaves[i], basePoint);
                order[i] = i;
            }
            System.Array.Sort(order, (a, b) => positions[pivots[a]].y.CompareTo(positions[pivots[b]].y));

            var placed = new List<int>();
            foreach (int index in order)
            {
                List<int> island = leaves[index];
                Vector3 pivot = positions[pivots[index]];
                int owner = pivot.y - basePoint.y > joinDistance ? FindOwner(positions, placed, pivot, joinDistance,
                    skeleton, weldElement) : -1;
                AddLeaf(positions, island, pivots[index], owner, minLeafLength, maxLevel, skeleton, weldElement);
                placed.AddRange(island);
            }
        }

        // The element of the placed vertex within the distance of the pivot with the lowest level, then the nearest.
        // -1 when no placed vertex is near.
        private static int FindOwner(Vector3[] positions, List<int> placed, Vector3 pivot, float distance,
            Skeleton skeleton, int[] weldElement)
        {
            int owner = -1;
            int ownerLevel = int.MaxValue;
            float ownerDistance = float.MaxValue;
            foreach (int v in placed)
            {
                float vertexDistance = (positions[v] - pivot).magnitude;
                if (vertexDistance > distance) continue;

                int level = skeleton.Elements[weldElement[v]].Level;
                if (level < ownerLevel || (level == ownerLevel && vertexDistance < ownerDistance))
                {
                    owner = weldElement[v];
                    ownerLevel = level;
                    ownerDistance = vertexDistance;
                }
            }
            return owner;
        }

        private static int NearestVertex(Vector3[] positions, List<int> vertices, Vector3 point)
        {
            int nearest = vertices[0];
            foreach (int v in vertices)
            {
                if ((positions[v] - point).sqrMagnitude < (positions[nearest] - point).sqrMagnitude)
                {
                    nearest = v;
                }
            }
            return nearest;
        }

        // One leaf island as an element on the owner element (a root when the owner is -1), with its pivot at the pivot
        // vertex. Below the deepest level (maxLevel), or when it is shorter than minLeafLength, the island joins the
        // owner.
        private static void AddLeaf(Vector3[] positions, List<int> island, int pivotVertex, int owner,
            float minLeafLength, int maxLevel, Skeleton skeleton, int[] weldElement)
        {
            Vector3 pivot = positions[pivotVertex];
            Vector3 far = pivot;
            foreach (int v in island)
                if ((positions[v] - pivot).sqrMagnitude > (far - pivot).sqrMagnitude) far = positions[v];
            if (owner >= 0 && (skeleton.Elements[owner].Level >= maxLevel || (far - pivot).magnitude < minLeafLength))
            {
                foreach (int v in island) weldElement[v] = owner;
                return;
            }
            Vector3 axis = Center(positions, island) - pivot;
            int element = skeleton.Elements.Count;
            skeleton.Elements.Add(new Element
            {
                Pivot = pivot,
                Axis = axis.sqrMagnitude > 1e-8f ? axis.normalized : Vector3.up,
                Length = Mathf.Max((far - pivot).magnitude, 0.01f),
                Parent = owner >= 0 ? owner : element,
                Level = owner >= 0 ? skeleton.Elements[owner].Level + 1 : 0,
                IsLeaf = true
            });
            foreach (int v in island) weldElement[v] = element;
        }
        #endregion

        #region Helpers
        private static int[] Weld(Vector3[] positions, bool[] isLeaf)
        {
            var weld = new int[positions.Length];
            var cells = new Dictionary<(Vector3Int, bool), int>(positions.Length);
            for (int i = 0; i < positions.Length; i++)
            {
                var key = (Vector3Int.RoundToInt(positions[i] / WeldDistance), isLeaf[i]);
                if (!cells.TryGetValue(key, out int first)) cells[key] = first = i;
                weld[i] = first;
            }
            return weld;
        }

        private static int Find(int[] parent, int x)
        {
            while (parent[x] != x)
            {
                parent[x] = parent[parent[x]];
                x = parent[x];
            }
            return x;
        }

        private static void Union(int[] parent, int a, int b)
        {
            a = Find(parent, a);
            b = Find(parent, b);
            if (a != b) parent[b] = a;
        }

        private static Vector3 Center(Vector3[] positions, List<int> vertices)
        {
            Vector3 sum = Vector3.zero;
            foreach (int v in vertices) sum += positions[v];
            return sum / Mathf.Max(vertices.Count, 1);
        }

        // The bool form of the stage 3 bakes: every submesh is bark unless it is marked as leaves.
        private static SubmeshKind[] ToKinds(Mesh mesh, IReadOnlyList<bool> isLeafSubmesh)
        {
            var kinds = new SubmeshKind[mesh.subMeshCount];
            for (int submesh = 0; submesh < kinds.Length; submesh++)
            {
                bool leaf = submesh < isLeafSubmesh.Count && isLeafSubmesh[submesh];
                kinds[submesh] = leaf ? SubmeshKind.Leaf : SubmeshKind.Bark;
            }
            return kinds;
        }

        private static SubmeshKind KindOf(IReadOnlyList<SubmeshKind> submeshKinds, int submesh)
        {
            return submesh < submeshKinds.Count ? submeshKinds[submesh] : SubmeshKind.Ignore;
        }

        // The kind of each vertex: bark, leaf or ignore. A vertex in more than one submesh takes the kind of the last one
        // that is not ignored. The vertices of mixed submeshes take the kind of their island (LeafFacing).
        private static SubmeshKind[] VertexKinds(Mesh mesh, IReadOnlyList<SubmeshKind> submeshKinds, Vector3[] positions)
        {
            var kinds = new SubmeshKind[mesh.vertexCount];
            bool mixed = false;
            for (int submesh = 0; submesh < mesh.subMeshCount; submesh++)
            {
                SubmeshKind kind = KindOf(submeshKinds, submesh);
                if (kind == SubmeshKind.Ignore) continue;
                mixed |= kind == SubmeshKind.Mixed;
                foreach (int v in mesh.GetTriangles(submesh))
                {
                    kinds[v] = kind;
                }
            }
            if (mixed) ResolveMixed(mesh, submeshKinds, positions, kinds);
            return kinds;
        }

        // Sorts the islands of the mixed submeshes into leaves (open sheets that face one way) and bark.
        private static void ResolveMixed(Mesh mesh, IReadOnlyList<SubmeshKind> submeshKinds, Vector3[] positions,
            SubmeshKind[] kinds)
        {
            int count = positions.Length;
            int[] weld = Weld(positions, new bool[count]);
            var islandParent = new int[count];
            for (int i = 0; i < count; i++) islandParent[i] = i;
            var triangles = new List<int[]>();
            for (int submesh = 0; submesh < mesh.subMeshCount; submesh++)
            {
                if (KindOf(submeshKinds, submesh) != SubmeshKind.Mixed) continue;
                int[] list = mesh.GetTriangles(submesh);
                triangles.Add(list);
                for (int t = 0; t < list.Length; t += 3)
                {
                    Union(islandParent, weld[list[t]], weld[list[t + 1]]);
                    Union(islandParent, weld[list[t]], weld[list[t + 2]]);
                }
            }

            // Area and area weighted normal sum of each island.
            var area = new Dictionary<int, float>();
            var facing = new Dictionary<int, Vector3>();
            foreach (int[] list in triangles)
            {
                for (int t = 0; t < list.Length; t += 3)
                {
                    int island = Find(islandParent, weld[list[t]]);
                    Vector3 cross = Vector3.Cross(positions[list[t + 1]] - positions[list[t]], positions[list[t + 2]] - positions[list[t]]);
                    area.TryGetValue(island, out float a);
                    area[island] = a + cross.magnitude * 0.5f;
                    facing.TryGetValue(island, out Vector3 f);
                    facing[island] = f + cross * 0.5f;
                }
            }
            for (int i = 0; i < count; i++)
            {
                if (kinds[i] != SubmeshKind.Mixed) continue;
                int island = Find(islandParent, weld[i]);
                bool leaf = area.TryGetValue(island, out float a) && a > 0 && facing[island].magnitude >= LeafFacing * a;
                kinds[i] = leaf ? SubmeshKind.Leaf : SubmeshKind.Bark;
            }
        }

        private static List<int> Select(SubmeshKind[] kinds, SubmeshKind kind)
        {
            var points = new List<int>();
            for (int i = 0; i < kinds.Length; i++)
            {
                if (kinds[i] == kind) points.Add(i);
            }
            return points;
        }

        private static Bounds UsedBounds(Vector3[] positions, bool[] used)
        {
            var bounds = new Bounds();
            bool any = false;
            for (int i = 0; i < positions.Length; i++)
            {
                if (!used[i]) continue;
                if (any)
                {
                    bounds.Encapsulate(positions[i]);
                }
                else
                {
                    bounds = new Bounds(positions[i], Vector3.zero);
                    any = true;
                }
            }
            return bounds;
        }

        // Nearest point search on a uniform grid.
        private sealed class PointGrid
        {
            private readonly Vector3[] _positions;
            private readonly Dictionary<Vector3Int, List<int>> _cells = new Dictionary<Vector3Int, List<int>>();
            private readonly float _cell;
            private readonly int _maxRing;

            public bool IsEmpty => _cells.Count == 0;

            public PointGrid(Vector3[] positions, List<int> points)
            {
                _positions = positions;
                if (points.Count == 0) return;
                var bounds = new Bounds(positions[points[0]], Vector3.zero);
                foreach (int p in points) bounds.Encapsulate(positions[p]);
                _cell = Mathf.Max(bounds.size.magnitude / Mathf.Max(Mathf.Pow(points.Count, 1f / 3f), 1), 0.01f);
                _maxRing = Mathf.CeilToInt(bounds.size.magnitude / _cell) + 1;
                foreach (int p in points)
                {
                    Vector3Int key = Key(positions[p]);
                    if (!_cells.TryGetValue(key, out List<int> list)) _cells[key] = list = new List<int>();
                    list.Add(p);
                }
            }

            public int Nearest(Vector3 point)
            {
                if (IsEmpty) return -1;
                Vector3Int center = Key(point);
                int best = -1;
                float bestDistance = float.MaxValue;
                for (int ring = 0; ring <= _maxRing; ring++)
                {
                    // Points in later rings are at least (ring - 1) cells away.
                    if (best >= 0 && (ring - 1) * _cell > Mathf.Sqrt(bestDistance)) break;
                    for (int x = -ring; x <= ring; x++)
                    for (int y = -ring; y <= ring; y++)
                    for (int z = -ring; z <= ring; z++)
                    {
                        if (Mathf.Max(Mathf.Abs(x), Mathf.Max(Mathf.Abs(y), Mathf.Abs(z))) != ring) continue;
                        if (!_cells.TryGetValue(center + new Vector3Int(x, y, z), out List<int> list)) continue;
                        foreach (int p in list)
                        {
                            float distance = (_positions[p] - point).sqrMagnitude;
                            if (distance < bestDistance) { bestDistance = distance; best = p; }
                        }
                    }
                }
                return best;
            }

            private Vector3Int Key(Vector3 point)
            {
                return Vector3Int.FloorToInt(point / _cell);
            }
        }
        #endregion
    }
}
