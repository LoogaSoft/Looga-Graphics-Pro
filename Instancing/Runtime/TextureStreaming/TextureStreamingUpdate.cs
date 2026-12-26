using System;
using System.Collections.Generic;
using UnityEngine;

namespace LoogaSoft.Instancing
{
    /// <summary>
    /// One texture streaming update: the wanted mip of each texture of the Looga instance draws. The work can continue over
    /// several frames, as in Unreal (r.Streaming.FramesForFullUpdate).
    /// </summary>
    internal sealed class TextureStreamingUpdate
    {
        // Longest time that a prototype waits for its virtual geometry data. Then it uses the world cells.
        private const double VirtualGeometryWaitLimit = 2.0;

        // CPU sections of an update.
        private static readonly Unity.Profiling.ProfilerMarker PlacementsMarker = new("Looga.Texture Streaming Placements");
        private static readonly Unity.Profiling.ProfilerMarker DistancesMarker = new("Looga.Texture Streaming Distances");
        private static readonly Unity.Profiling.ProfilerMarker PartsMarker = new("Looga.Texture Streaming Parts");

        private readonly List<TextureStreaming.View> _views = new();
        private readonly List<InstanceRenderer> _renderers = new();
        private readonly HashSet<InstanceRenderer> _alive = new();
        private readonly HashSet<Texture2D> _kept = new();
        private Dictionary<Texture2D, int> _wanted;
        // The distances of the current prototype to the views.
        private float[] _distances = Array.Empty<float>();
        private float[] _placementDistances = Array.Empty<float>();
        private UvDensityTable _table;
        private float _assumedScale;
        private int _bias;
        private bool _includeNonStreamed;
        private bool _virtualGeometry;
        private double _now;
        private int _nextRenderer;
        private int _nextPrototype;

        /// <summary>True from <see cref="Begin"/> until <see cref="End"/>.</summary>
        internal bool IsRunning { get; private set; }
        internal IReadOnlyList<TextureStreaming.View> Views => _views;
        /// <summary>The textures of parts that wait for their distance. Their old mip is not a new wish of a draw.</summary>
        internal HashSet<Texture2D> Kept => _kept;
        /// <summary>A prototype waited for its nearest distance.</summary>
        internal bool Waiting { get; private set; }
        /// <summary>Prototype parts without a UV density.</summary>
        internal int PartsWithoutDensity { get; private set; }

        /// <summary>Starts an update. A running update stops without a result.</summary>
        /// <param name="wanted">Receives each texture with its wanted mip. The method clears it first.</param>
        internal void Begin(IReadOnlyList<TextureStreaming.View> views, TextureStreamingSettings settings,
            bool includeNonStreamed, double now, Dictionary<Texture2D, int> wanted)
        {
            End();
            _table = settings ? settings.Densities : null;
            _assumedScale = settings ? settings.AssumedMaxScale : 1.5f;
            _bias = settings ? settings.MipBias : -1;
            _includeNonStreamed = includeNonStreamed;
            _now = now;
            _wanted = wanted;
            _wanted.Clear();
            _kept.Clear();
            Waiting = false;
            PartsWithoutDensity = 0;
            _nextRenderer = 0;
            _nextPrototype = 0;
            _views.Clear();
            _views.AddRange(views);
            if (_distances.Length < _views.Count)
            {
                _distances = new float[_views.Count];
                _placementDistances = new float[_views.Count];
            }
            // A camera that virtual geometry does not draw needs the coarser levels of all plants.
            _virtualGeometry = TextureStreaming.UseNearestInstances;
            foreach (TextureStreaming.View view in _views)
            {
                _virtualGeometry &= view.VirtualGeometry;
            }
            // The list of the live renderers can change before the update ends.
            _renderers.AddRange(InstanceOcclusion.Renderers);
            IsRunning = true;
        }

        /// <summary>Continues the update for about the given time. At least one step runs.</summary>
        /// <returns>True when the wanted mips are complete.</returns>
        internal bool Continue(double milliseconds)
        {
            double end = Time.realtimeSinceStartupAsDouble + milliseconds * 0.001;
            while (_nextRenderer < _renderers.Count)
            {
                InstanceRenderer renderer = _renderers[_nextRenderer];
                // The renderer can end or change between two frames of the update.
                bool live = renderer != null && !renderer.IsDisposed;
                if (live) _alive.Add(renderer);
                if (!live || !renderer.RenderingEnabled || _nextPrototype >= renderer.PrototypeCount)
                {
                    _nextRenderer++;
                    _nextPrototype = 0;
                    continue;
                }
                AddPrototype(renderer, _nextPrototype++);
                if (Time.realtimeSinceStartupAsDouble >= end) return false;
            }
            return true;
        }

        /// <summary>Forgets the renderers of the update. The results stay until the next start.</summary>
        internal void End()
        {
            if (IsRunning && _nextRenderer == _renderers.Count) TextureStreamingDistances.Prune(_alive);
            IsRunning = false;
            _renderers.Clear();
            _alive.Clear();
        }

        #region Wanted Mips
        private void AddPrototype(InstanceRenderer renderer, int index)
        {
            InstancePrototype prototype = renderer.GetPrototype(index);
            if (prototype == null) return;

            TextureStreamingDistances.Placements placements;
            using (PlacementsMarker.Auto())
            {
                placements = TextureStreamingDistances.Get(renderer, index, prototype, _assumedScale);
            }
            if (placements.IsEmpty) return;

            if (_virtualGeometry && renderer.DrawnByVirtualGeometry(index))
            {
                AddVirtualParts(renderer, index, prototype, placements);
                return;
            }
            // The world cells are much nearer than the plants, so they would load all textures of a new cell in full
            // size, and the keep time would hold them.
            if (_virtualGeometry && renderer.WaitsForVirtualGeometry(index, _now, VirtualGeometryWaitLimit))
            {
                Waiting = true;
                foreach (InstancePrototype.Part part in prototype.Parts)
                {
                    KeepRequests(part);
                }
                return;
            }

            using (DistancesMarker.Auto())
            {
                for (int v = 0; v < _views.Count; v++)
                {
                    _distances[v] = TextureStreamingDistances.Nearest(placements, _views[v].Position);
                }
            }
            using var marker = PartsMarker.Auto();
            foreach (InstancePrototype.Part part in prototype.Parts)
            {
                AddPart(prototype, part, placements.MinScale, placements.MaxScale, false);
            }
        }

        // Adds the wanted mips of a prototype that virtual geometry draws. Only the LOD0 parts draw, at all distances.
        private void AddVirtualParts(InstanceRenderer renderer, int index, InstancePrototype prototype,
            in TextureStreamingDistances.Placements placements)
        {
            // Both distances can be too small and not too large, so the larger one is nearer to the truth.
            using (DistancesMarker.Auto())
            {
                for (int v = 0; v < _views.Count; v++)
                {
                    _placementDistances[v] =
                        TextureStreamingDistances.NearestAtScaleOne(placements, _views[v].Position, prototype.LocalBounds);
                }
            }
            using var marker = PartsMarker.Auto();
            for (int source = 0; source < prototype.Parts.Length; source++)
            {
                ref readonly InstancePrototype.Part part = ref prototype.Parts[source];
                if (part.Lod != 0 || part.MeshLevel != 0) continue;

                bool waiting = false;
                for (int v = 0; v < _views.Count; v++)
                {
                    InstanceNearestState state =
                        renderer.GetNearest(index, source, _views[v].Position, out float distance);
                    waiting |= state == InstanceNearestState.Waiting;
                    _distances[v] = Mathf.Max(distance, _placementDistances[v]);
                }
                if (waiting)
                {
                    Waiting = true;
                    KeepRequests(part);
                    continue;
                }
                // The distances are for the instance scale 1.
                AddPart(prototype, part, 1f, 1f, true);
            }
        }

        // The textures of a part without a new distance keep their mip.
        private void KeepRequests(in InstancePrototype.Part part)
        {
            foreach (var (texture, _) in TextureStreaming.GetMaterialTextures(part.Material))
            {
                if (!texture || !TextureStreaming.TryGetRequest(texture, out int mip)) continue;
                if (_wanted.TryGetValue(texture, out int current) && mip >= current) continue;

                _wanted[texture] = mip;
                _kept.Add(texture);
            }
        }

        // Adds the wanted mips of the textures of one part for the distances of the views.
        private void AddPart(InstancePrototype prototype, in InstancePrototype.Part part, float minScale, float maxScale,
            bool nearest)
        {
            (Texture2D Texture, float Tile)[] textures = TextureStreaming.GetMaterialTextures(part.Material);
            if (textures.Length == 0) return;

            float density = MeshUvDensity.Resolve(part.Mesh, part.Submesh, 0, _table, out UvDensitySource source);
            if (source == UvDensitySource.Measured) TextureStreaming.Record(part.Mesh, _table);
            if (!(density > 0f)) PartsWithoutDensity++;
            Vector3 partScale = part.Local.lossyScale;
            float scale = Mathf.Max(Mathf.Max(Mathf.Abs(partScale.x), Mathf.Abs(partScale.y)), Mathf.Abs(partScale.z)) *
                Mathf.Max(maxScale, 0.0001f);
            foreach (var (texture, tile) in textures)
            {
                if (!texture || (!texture.streamingMipmaps && !_includeNonStreamed)) continue;

                int best = int.MaxValue;
                float bestDistance = 0f;
                for (int v = 0; v < _views.Count; v++)
                {
                    TextureStreaming.View view = _views[v];
                    float distance = Mathf.Max(_distances[v],
                        TextureStreaming.LodStartDistance(prototype, part.Lod, minScale, view));
                    int mip = density > 0f
                        ? TextureStreaming.WantedMip(Mathf.Max(texture.width, texture.height), texture.mipmapCount,
                            density * scale / tile, distance, view, _bias)
                        : 0;
                    if (mip < best)
                    {
                        best = mip;
                        bestDistance = distance;
                    }
                }
                // After the clamp of the wanted mip, so that near textures get smaller too.
                best = Mathf.Min(best + TextureStreaming.QualityMipBias, texture.mipmapCount - 1);
                // A Unity Renderer can use the texture too. A request overrides Unity's own level, so keep the finer one.
                // Unity reports -1 when no Renderer calculated a level.
                if (texture.streamingMipmaps && texture.calculatedMipmapLevel >= 0)
                {
                    best = Mathf.Min(best, texture.calculatedMipmapLevel);
                }
                if (_wanted.TryGetValue(texture, out int current) && best >= current) continue;

                _wanted[texture] = best;
                _kept.Remove(texture);
                if (TextureStreaming.Reasons != null)
                {
                    TextureStreaming.Reasons[texture] = new TextureMipReason(best, density, scale, bestDistance, part.Lod,
                        tile, part.Mesh ? part.Mesh.name : "", part.Material.name, nearest);
                }
            }
        }
        #endregion
    }
}
