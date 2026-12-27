using System.Collections.Generic;
using UnityEngine;
using UnityEngine.Rendering;

namespace LoogaSoft.Shadows
{
    // What another user of the tracked renderers reads (Looga Sun Rays).
    public sealed partial class LoogaShadowRendererSource
    {
        /// <summary>A tracked renderer that casts a shadow now.</summary>
        internal struct Caster
        {
            public MeshRenderer Renderer;
            public Mesh Mesh;
            public Matrix4x4 Matrix;
            public List<Material> Materials;
            public int FirstSubmesh;
            public int SubmeshCount;
        }

        // The entries that moved less than RestSeconds ago.
        private readonly List<Entry> _movers = new();

        /// <summary>Changes when a renderer comes, goes, starts to move, stops or has another mesh, material or shadow mode.</summary>
        internal int CasterVersion { get; private set; }

        /// <summary>
        /// Lists the renderers that cast a shadow. A renderer that the source took over counts with its own shadow mode. movers:
        /// true = only the ones that move now, false = only the others.
        /// </summary>
        internal void GetCasters(List<Caster> casters, bool movers)
        {
            casters.Clear();
            foreach (Entry entry in movers ? _movers : _entries)
            {
                if (entry.Moves != movers || !entry.Renderer || !entry.WasDrawn || !entry.Mesh || entry.Mode == ShadowCastingMode.Off)
                    continue;

                GetSubMeshes(entry, out int first, out int count);
                casters.Add(new Caster
                {
                    Renderer = entry.Renderer,
                    Mesh = entry.Mesh,
                    Matrix = entry.Matrix,
                    Materials = entry.Materials,
                    FirstSubmesh = first,
                    SubmeshCount = Mathf.Min(count, entry.Mesh.subMeshCount - first)
                });
            }
        }

        /// <summary>
        /// True when a renderer can cast a shadow and the source does not have it, for example an object that a script made after
        /// the scene load.
        /// </summary>
        internal static bool IsOther(LoogaShadowRendererSource source, MeshRenderer renderer)
        {
            return renderer.shadowCastingMode != ShadowCastingMode.Off && !renderer.forceRenderingOff &&
                (source == null || !source._indices.ContainsKey(renderer)) && !IsInPreviewScene(renderer);
        }

        private void AddMover(Entry entry)
        {
            if (entry.Moves)
                return;

            entry.Moves = true;
            _movers.Add(entry);
            CasterVersion++;
        }

        private void RemoveRestingMovers(double now)
        {
            for (int index = _movers.Count - 1; index >= 0; index--)
            {
                Entry entry = _movers[index];
                if (entry.Renderer != null && now - entry.LastMoveTime < RestSeconds)
                    continue;

                entry.Moves = false;
                _movers.RemoveAt(index);
                CasterVersion++;
            }
        }
    }
}
