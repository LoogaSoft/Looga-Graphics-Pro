using System;
using System.Collections.Generic;
using System.Runtime.InteropServices;
using Unity.Jobs;
using UnityEngine;

namespace LoogaSoft.Instancing
{
    /// <summary>
    /// The calculation of a texture streaming update: the distances of the placements and the wanted mip of each texture. It
    /// can run on a worker thread, as in Unreal (FRenderAssetStreamingMipCalcTask).
    /// </summary>
    /// <remarks>
    /// The main thread adds the parts, starts the calculation and reads the results after it. <see cref="Calculate"/> uses only
    /// copied numbers and data that never changes. It must not read Unity objects.
    /// </remarks>
    internal sealed class TextureStreamingCalculation
    {
        /// <summary>The values of a texture that decide its mip.</summary>
        internal struct TextureValues
        {
            internal Texture2D Texture;
            internal bool Streams;
            internal int Size;
            internal int MipCount;
            // The level that Unity calculated for its Renderers. -1 = no Renderer uses the texture.
            internal int UnityMip;
        }

        /// <summary>A prototype part with its density. It owns the uses that come after it.</summary>
        internal struct Part
        {
            internal InstancePrototype Prototype;
            internal int Lod;
            internal float MinScale;
            internal float Density;
            internal float Scale;
            // The first distance in the list of the nearest instances (one for each view), or -1.
            internal int Nearest;
            // Only for the diagnostics. The calculation does not read them.
            internal Mesh Mesh;
            internal Material Material;
        }

        /// <summary>The use of a texture by a part.</summary>
        private struct Use
        {
            internal int Texture;
            // -1 = the texture keeps the mip in KeptMip.
            internal int Part;
            internal int Placements;
            internal float Tile;
            internal int KeptMip;
        }

        private struct PlacementSet
        {
            internal TextureStreamingDistances.Placements Boxes;
            internal Bounds Local;
            // The distances are for the instance scale 1.
            internal bool ScaleOne;
        }

        /// <summary>The wanted mip of a texture and what decided it.</summary>
        internal struct Result
        {
            // int.MaxValue = no use gave a mip.
            internal int Mip;
            // The mip is the old one of a part that waits for its distance.
            internal bool Kept;
            // The use that decided the mip. -1 = none, or a kept mip.
            internal int Use;
            internal float Distance;
        }

        private struct Job : IJob
        {
            public GCHandle Calculation;

            public void Execute()
            {
                ((TextureStreamingCalculation)Calculation.Target).Calculate();
            }
        }

        private static readonly Unity.Profiling.ProfilerMarker CalculateMarker = new("Looga.Texture Streaming Calculate");

        private readonly List<TextureStreaming.View> _views = new();
        private readonly List<TextureValues> _textures = new();
        private readonly Dictionary<Texture2D, int> _textureIndices = new();
        private readonly List<PlacementSet> _placements = new();
        private readonly List<Part> _parts = new();
        private readonly List<float> _nearest = new();
        private readonly List<Use> _uses = new();
        private readonly List<Result> _results = new();
        private float[] _distances = Array.Empty<float>();
        private int _bias;
        private int _qualityBias;
        private GCHandle _self;
        private JobHandle _handle;

        /// <summary>True from <see cref="Schedule"/> until <see cref="Complete"/>.</summary>
        internal bool IsScheduled { get; private set; }
        /// <summary>True when <see cref="Complete"/> does not wait.</summary>
        internal bool IsReady => _handle.IsCompleted;
        internal int TextureCount => _textures.Count;

        #region Input
        /// <summary>Starts a new input for these views.</summary>
        internal void Begin(IReadOnlyList<TextureStreaming.View> views, int bias, int qualityBias)
        {
            Clear();
            _views.AddRange(views);
            if (_distances.Length < _views.Count) _distances = new float[_views.Count];
            _bias = bias;
            _qualityBias = qualityBias;
        }

        /// <summary>Waits for the worker thread and forgets the input and the results.</summary>
        internal void Clear()
        {
            Complete();
            _views.Clear();
            _textures.Clear();
            _textureIndices.Clear();
            _placements.Clear();
            _parts.Clear();
            _nearest.Clear();
            _uses.Clear();
            _results.Clear();
        }

        /// <summary>Adds a texture, or finds it. Its values come from the first call.</summary>
        internal int AddTexture(Texture2D texture)
        {
            if (_textureIndices.TryGetValue(texture, out int index)) return index;

            index = _textures.Count;
            _textures.Add(new TextureValues
            {
                Texture = texture,
                Streams = texture.streamingMipmaps,
                Size = Mathf.Max(texture.width, texture.height),
                MipCount = texture.mipmapCount,
                UnityMip = texture.streamingMipmaps ? texture.calculatedMipmapLevel : -1
            });
            _textureIndices.Add(texture, index);
            return index;
        }

        internal TextureValues GetTexture(int index)
        {
            return _textures[index];
        }

        /// <summary>Adds the placement boxes of the parts that follow.</summary>
        /// <param name="scaleOne">True: the distances are for the instance scale 1.</param>
        internal void AddPlacements(in TextureStreamingDistances.Placements boxes, Bounds local, bool scaleOne)
        {
            _placements.Add(new PlacementSet { Boxes = boxes, Local = local, ScaleOne = scaleOne });
        }

        internal void AddPart(in Part part)
        {
            _parts.Add(part);
        }

        /// <summary>Adds the distance of the nearest instance for the next view of a part.</summary>
        /// <returns>The index of the distance.</returns>
        internal int AddNearest(float distance)
        {
            _nearest.Add(distance);
            return _nearest.Count - 1;
        }

        /// <summary>Adds a texture to the last part.</summary>
        internal void AddUse(int texture, float tile)
        {
            _uses.Add(new Use { Texture = texture, Part = _parts.Count - 1, Placements = _placements.Count - 1, Tile = tile });
        }

        /// <summary>Keeps the mip of a texture whose part waits for its distance.</summary>
        internal void AddKept(int texture, int mip)
        {
            _uses.Add(new Use { Texture = texture, Part = -1, KeptMip = mip });
        }
        #endregion

        #region Calculation
        /// <summary>Starts the calculation on a worker thread.</summary>
        internal void Schedule()
        {
            _self = GCHandle.Alloc(this);
            _handle = new Job { Calculation = _self }.Schedule();
            IsScheduled = true;
            // The worker starts now and not at the next synchronization.
            JobHandle.ScheduleBatchedJobs();
        }

        /// <summary>Waits for the calculation on the worker thread, if there is one.</summary>
        internal void Complete()
        {
            if (!IsScheduled) return;

            _handle.Complete();
            _self.Free();
            IsScheduled = false;
        }

        /// <summary>Calculates the wanted mips on the calling thread.</summary>
        internal void Calculate()
        {
            using var marker = CalculateMarker.Auto();
            for (int i = 0; i < _textures.Count; i++)
            {
                _results.Add(new Result { Mip = int.MaxValue, Use = -1 });
            }
            int placements = -1;
            for (int i = 0; i < _uses.Count; i++)
            {
                Use use = _uses[i];
                if (use.Part < 0)
                {
                    if (use.KeptMip < _results[use.Texture].Mip)
                    {
                        _results[use.Texture] = new Result { Mip = use.KeptMip, Kept = true, Use = -1 };
                    }
                    continue;
                }
                if (use.Placements != placements)
                {
                    placements = use.Placements;
                    MeasureDistances(_placements[placements]);
                }
                int mip = WantedMip(use, out float distance);
                if (mip >= _results[use.Texture].Mip) continue;

                _results[use.Texture] = new Result { Mip = mip, Use = i, Distance = distance };
            }
        }

        private void MeasureDistances(in PlacementSet set)
        {
            for (int v = 0; v < _views.Count; v++)
            {
                _distances[v] = set.ScaleOne
                    ? TextureStreamingDistances.NearestAtScaleOne(set.Boxes, _views[v].Position, set.Local)
                    : TextureStreamingDistances.Nearest(set.Boxes, _views[v].Position);
            }
        }

        // The finest mip that the views need for one use of a texture.
        private int WantedMip(in Use use, out float bestDistance)
        {
            Part part = _parts[use.Part];
            TextureValues texture = _textures[use.Texture];
            int best = int.MaxValue;
            bestDistance = 0f;
            for (int v = 0; v < _views.Count; v++)
            {
                TextureStreaming.View view = _views[v];
                // Both distances can be too small and not too large, so the larger one is nearer to the truth.
                float distance = part.Nearest >= 0 ? Mathf.Max(_nearest[part.Nearest + v], _distances[v]) : _distances[v];
                distance = Mathf.Max(distance,
                    TextureStreaming.LodStartDistance(part.Prototype, part.Lod, part.MinScale, view));
                int mip = part.Density > 0f
                    ? TextureStreaming.WantedMip(texture.Size, texture.MipCount, part.Density * part.Scale / use.Tile, distance,
                        view, _bias)
                    : 0;
                if (mip < best)
                {
                    best = mip;
                    bestDistance = distance;
                }
            }
            // After the clamp of the wanted mip, so that near textures get smaller too.
            best = Mathf.Min(best + _qualityBias, texture.MipCount - 1);
            // A Unity Renderer can use the texture too. A request overrides Unity's own level, so keep the finer one.
            return texture.UnityMip >= 0 ? Mathf.Min(best, texture.UnityMip) : best;
        }
        #endregion

        #region Results
        internal Result GetResult(int texture)
        {
            return _results[texture];
        }

        /// <summary>Diagnostics: the part that decided the mip of a result.</summary>
        internal TextureMipReason GetReason(in Result result)
        {
            Use use = _uses[result.Use];
            Part part = _parts[use.Part];
            return new TextureMipReason(result.Mip, part.Density, part.Scale, result.Distance, part.Lod, use.Tile,
                part.Mesh ? part.Mesh.name : "", part.Material ? part.Material.name : "", part.Nearest >= 0);
        }
        #endregion
    }
}
