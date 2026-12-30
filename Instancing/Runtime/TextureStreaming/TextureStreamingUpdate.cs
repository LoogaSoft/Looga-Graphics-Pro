using System.Collections.Generic;
using UnityEngine;

namespace LoogaSoft.Instancing
{
    /// <summary>
    /// One texture streaming update: the wanted mip of each texture of the Looga instance draws. The main thread reads the draws
    /// over several frames, as in Unreal (r.Streaming.FramesForFullUpdate). A worker thread then calculates the mips.
    /// </summary>
    internal sealed class TextureStreamingUpdate
    {
        // Longest time that a prototype waits for its virtual geometry data. Then it uses the world cells.
        private const double VirtualGeometryWaitLimit = 2.0;

        // CPU sections of an update.
        private static readonly Unity.Profiling.ProfilerMarker PlacementsMarker = new("Looga.Texture Streaming Placements");
        private static readonly Unity.Profiling.ProfilerMarker PartsMarker = new("Looga.Texture Streaming Parts");

        private readonly List<TextureStreaming.View> _views = new();
        private readonly List<InstanceRenderer> _renderers = new();
        private readonly HashSet<InstanceRenderer> _alive = new();
        private readonly HashSet<Texture2D> _kept = new();
        private readonly TextureStreamingCalculation _calculation = new();
        private Dictionary<Texture2D, int> _wanted;
        private UvDensityTable _table;
        private float _assumedScale;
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
            _calculation.Begin(_views, settings ? settings.MipBias : -1, TextureStreaming.QualityMipBias);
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

        /// <summary>
        /// Continues the update for about the given time. At least one step runs. The calculation on the worker thread ends in a
        /// later frame.
        /// </summary>
        /// <param name="wait">True: the calculation runs now, on this thread.</param>
        /// <returns>True when the wanted mips are complete.</returns>
        internal bool Continue(double milliseconds, bool wait)
        {
            if (!_calculation.IsScheduled)
            {
                if (!Gather(milliseconds)) return false;
                if (!wait)
                {
                    _calculation.Schedule();
                    return false;
                }
                _calculation.Calculate();
            }
            else if (!wait && !_calculation.IsReady)
            {
                return false;
            }
            _calculation.Complete();
            TakeResults();
            return true;
        }

        // Reads the draws of the renderers. True when it read all of them.
        private bool Gather(double milliseconds)
        {
            double end = Time.realtimeSinceStartupAsDouble + milliseconds * 0.001;
            if (_nextRenderer == 0 && _nextPrototype == 0) TextureStreamingDistances.Prepare(_renderers);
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

        private void TakeResults()
        {
            for (int index = 0; index < _calculation.TextureCount; index++)
            {
                TextureStreamingCalculation.Result result = _calculation.GetResult(index);
                if (result.Mip == int.MaxValue) continue;

                Texture2D texture = _calculation.GetTexture(index).Texture;
                _wanted[texture] = result.Mip;
                if (result.Kept) _kept.Add(texture);
                if (TextureStreaming.Reasons != null && result.Use >= 0)
                {
                    TextureStreaming.Reasons[texture] = _calculation.GetReason(result);
                }
            }
        }

        /// <summary>Forgets the renderers of the update. The results stay until the next start.</summary>
        internal void End()
        {
            _calculation.Clear();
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

            using var marker = PartsMarker.Auto();
            _calculation.AddPlacements(placements, prototype.LocalBounds, false);
            foreach (InstancePrototype.Part part in prototype.Parts)
            {
                AddPart(prototype, part, placements.MinScale, placements.MaxScale, -1);
            }
        }

        // Adds the wanted mips of a prototype that virtual geometry draws. Only the LOD0 parts draw, at all distances.
        private void AddVirtualParts(InstanceRenderer renderer, int index, InstancePrototype prototype,
            in TextureStreamingDistances.Placements placements)
        {
            using var marker = PartsMarker.Auto();
            _calculation.AddPlacements(placements, prototype.LocalBounds, true);
            for (int source = 0; source < prototype.Parts.Length; source++)
            {
                ref readonly InstancePrototype.Part part = ref prototype.Parts[source];
                if (part.Lod != 0 || part.MeshLevel != 0) continue;

                bool waiting = false;
                int nearest = -1;
                for (int v = 0; v < _views.Count; v++)
                {
                    InstanceNearestState state =
                        renderer.GetNearest(index, source, _views[v].Position, out float distance);
                    waiting |= state == InstanceNearestState.Waiting;
                    int added = _calculation.AddNearest(distance);
                    if (v == 0) nearest = added;
                }
                if (waiting)
                {
                    Waiting = true;
                    KeepRequests(part);
                    continue;
                }
                // The distances are for the instance scale 1.
                AddPart(prototype, part, 1f, 1f, nearest);
            }
        }

        // The textures of a part without a new distance keep their mip.
        private void KeepRequests(in InstancePrototype.Part part)
        {
            foreach (var (texture, _) in TextureStreaming.GetMaterialTextures(part.Material))
            {
                if (!texture || !TextureStreaming.TryGetRequest(texture, out int mip)) continue;

                _calculation.AddKept(_calculation.AddTexture(texture), mip);
            }
        }

        // Adds the textures of one part. nearest: the first distance of its nearest instances, or -1.
        private void AddPart(InstancePrototype prototype, in InstancePrototype.Part part, float minScale, float maxScale,
            int nearest)
        {
            (Texture2D Texture, float Tile)[] textures = TextureStreaming.GetMaterialTextures(part.Material);
            if (textures.Length == 0) return;

            float density = MeshUvDensity.Resolve(part.Mesh, part.Submesh, 0, _table, out UvDensitySource source);
            if (source == UvDensitySource.Measured) TextureStreaming.Record(part.Mesh, _table);
            if (!(density > 0f)) PartsWithoutDensity++;
            Vector3 partScale = part.Local.lossyScale;
            float scale = Mathf.Max(Mathf.Max(Mathf.Abs(partScale.x), Mathf.Abs(partScale.y)), Mathf.Abs(partScale.z)) *
                Mathf.Max(maxScale, 0.0001f);
            _calculation.AddPart(new TextureStreamingCalculation.Part
            {
                Prototype = prototype, Lod = part.Lod, MinScale = minScale, Density = density, Scale = scale, Nearest = nearest,
                Mesh = part.Mesh, Material = part.Material
            });
            foreach (var (texture, tile) in textures)
            {
                if (!texture) continue;

                int index = _calculation.AddTexture(texture);
                if (_calculation.GetTexture(index).Streams || _includeNonStreamed) _calculation.AddUse(index, tile);
            }
        }
        #endregion
    }
}
